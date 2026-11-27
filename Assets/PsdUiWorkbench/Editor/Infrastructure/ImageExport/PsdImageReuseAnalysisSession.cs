using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    // 分析会话只保留描述、比较指标和来源签名，不持有整批像素、纹理或任何索引事务。
    public sealed class PsdImageReuseAnalysisSession : IDisposable
    {
        public const int MaximumComparisons = 10000;
        public const int MaximumComparisonRelationships = 100000;
        private const long NodeMetadataBytes = 2048;
        private const long RelationshipMetadataBytes = 256;
        private const long MetricMetadataBytes = 2048;
        private const int MaximumSlicedPairs = 1024;
        private const long MaximumSlicedPixelWork = 32L * 1024 * 1024;
        private readonly Dictionary<int, List<PsdImageReuseCandidate>> _buildingCandidates =
            new Dictionary<int, List<PsdImageReuseCandidate>>();
        private readonly Dictionary<int, IReadOnlyList<PsdImageReuseCandidate>> _candidates =
            new Dictionary<int, IReadOnlyList<PsdImageReuseCandidate>>();
        private readonly Dictionary<string, string> _candidateAssetSignatures =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private int _slicedPairs;
        private long _slicedPixelWork;
        private string _catalogIndexProof;
        private PsdPrefabPlan _plan;
        private PsdImageExportOptions _snapshot;
        private Func<string, Sprite> _resolveSprite;
        private Func<bool> _isCurrent;
        private Func<string, float, bool> _cancel;
        private PsdPrefabNode[] _nodes;
        private readonly Dictionary<string, FrozenSource> _sources = new Dictionary<string, FrozenSource>(StringComparer.Ordinal);
        private readonly Dictionary<int, SourceBinding> _bindings = new Dictionary<int, SourceBinding>();
        private readonly Dictionary<int, PsdImageReviewImage> _images = new Dictionary<int, PsdImageReviewImage>();
        private readonly Dictionary<int, (string Hash, int Width, int Height, string ExportFingerprint)> _sourcePixels = new();
        private Func<PsdImageLibrary> _registeredImages;
        private readonly Dictionary<int, IReadOnlyList<PsdImageRenderIssue>> _blockedImages = new();
        private readonly Dictionary<int, PsdSolidColorFill> _solidFills = new();
        private bool _partialReview;
        private readonly Dictionary<string, float[]> _perceptualFingerprints = new Dictionary<string, float[]>(StringComparer.Ordinal);
        private string _similarityPolicyKey;
        private long PerceptualFingerprintBytes => checked((long)_snapshot.SimilarityFingerprintSize *
            _snapshot.SimilarityFingerprintSize * 4L * sizeof(float));
        private bool _disposed;
        private bool _invalid;
        private float _progress;
        private long _retainedMetadataBytes;
        private PsdImageReuseReviewDecision[] _draftReferences = Array.Empty<PsdImageReuseReviewDecision>();
        private readonly HashSet<long> _draftComparisonPairs = new HashSet<long>();

        private sealed class FrozenSource
        {
            internal string Guid, Path, Signature, ImportSignature;
            internal long Length, WriteTicks;
        }

        private sealed class SourceBinding
        {
            internal string Path;
            internal bool HasSprite;
            internal Rect Rect;
        }

        public PsdImageReuseReviewPlan ReviewPlan { get; private set; }
        internal IReadOnlyDictionary<int, IReadOnlyList<PsdImageRenderIssue>> BlockedImages => _blockedImages;
        internal IReadOnlyDictionary<int, PsdSolidColorFill> SolidFills => _solidFills;
        internal bool TryGetSourcePixels(int id, out (string Hash, int Width, int Height, string ExportFingerprint) pixels) =>
            _sourcePixels.TryGetValue(id, out pixels);
        // Dispose 后仍允许查看 ReviewPlan，因此预算保守保留，直到调用方释放会话/计划引用。
        public long RetainedMetadataBytes => _retainedMetadataBytes;
        // Options 可变，不能把内部冻结副本暴露给 UI 修改。
        public PsdImageExportOptions Snapshot => _snapshot.Snapshot();

        public IReadOnlyList<PsdImageReuseCandidate> GetCandidates(int id) =>
            _candidates.TryGetValue(id, out var candidates) ? candidates : Array.Empty<PsdImageReuseCandidate>();

        private PsdImageReuseAnalysisSession() { }

        public static PsdImageReuseAnalysisSession Analyze(PsdPrefabPlan plan, PsdImageExportOptions options,
            Func<string, Sprite> resolveSprite, IEnumerable<int> imageIds = null, Func<bool> isCurrent = null,
            Func<string, float, bool> cancel = null, long otherRetainedBytes = 0,
            IEnumerable<PsdImageReuseReviewDecision> draftReferences = null, bool partialReview = false)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (options == null) throw new ArgumentNullException(nameof(options));
            var session = new PsdImageReuseAnalysisSession
            {
                _plan = plan, _snapshot = options.Snapshot(), _resolveSprite = resolveSprite,
                _isCurrent = isCurrent, _cancel = cancel,
                _partialReview = partialReview,
                _draftReferences = (draftReferences ?? Enumerable.Empty<PsdImageReuseReviewDecision>())
                    .Where(reference => reference != null && reference.SourceId.HasValue).ToArray()
            };
            if (partialReview)
            {
                PsdImageLibrary library = null;
                session._registeredImages = () => library ??= PsdImageExportSession.ReadRegisteredLibrary(plan, session._snapshot);
            }
            try
            {
                session.AnalyzeCore(imageIds, otherRetainedBytes);
                return session;
            }
            catch { session.Dispose(); throw; }
        }

        private void AnalyzeCore(IEnumerable<int> imageIds, long retainedBytes)
        {
            PsdImageSimilarityEvaluator.ValidateSettings(_snapshot.SimilarityThreshold, _snapshot.SimilarityFingerprintSize);
            _similarityPolicyKey = PsdImageSimilarityEvaluator.PolicyVersion + ":" +
                _snapshot.SimilarityFingerprintSize.ToString(CultureInfo.InvariantCulture) + ":" +
                _snapshot.SimilarityThreshold.ToString("R", CultureInfo.InvariantCulture);
            CheckRetainedBudget(retainedBytes);
            if (!_snapshot.UsePng || (!_snapshot.Deduplicate && !_partialReview))
                throw new InvalidOperationException("图片复用复核需要启用 PNG 导出和图片去重。");
            Checkpoint("准备图片相似度分析", 0);
            var all = _plan.Nodes.Where(node => node.RequiresSprite).ToDictionary(node => node.Id);
            var targets = imageIds == null ? new HashSet<int>(all.Keys) : new HashSet<int>(imageIds);
            if (targets.Any(id => !all.ContainsKey(id)))
                throw new InvalidOperationException("复核范围包含不存在的图片节点，请重新生成计划。");
            foreach (var reference in _draftReferences)
                _draftComparisonPairs.Add(ComparisonPair(reference.NodeId, reference.SourceId.Value));
            var names = all.Values.ToDictionary(node => node.Id, NameOf);
            _nodes = (_snapshot.Deduplicate ? IncludeRelated(all, names, targets) : targets.Select(id => all[id]))
                .OrderBy(node => node.Id).ToArray();
            if (_nodes.Length > 0) FreezeSource(AssetDatabase.GUIDToAssetPath(_plan.AssetGuid));
            if (_partialReview && _nodes.Length > 0)
            {
                using var source = new PsdImagePixelSource(_plan.AssetGuid, _snapshot.AllowUnverifiedEffects);
                foreach (var node in _nodes)
                {
                    Checkpoint("检查 PSD 图层：" + node.Name, 0.04f);
                    try
                    {
                        var issues = source.Inspect(node, _snapshot.SolidFillPolicy, out var fill);
                        if (issues.Count > 0) _blockedImages.Add(node.Id, issues);
                        else if (fill.HasValue) _solidFills.Add(node.Id, fill.Value);
                    }
                    catch (InvalidOperationException exception) { Block(node, exception); }
                }
                _nodes = _nodes.Where(node => !_blockedImages.ContainsKey(node.Id) && !_solidFills.ContainsKey(node.Id)).ToArray();
                targets.ExceptWith(_blockedImages.Keys);
                targets.ExceptWith(_solidFills.Keys);
            }
            _retainedMetadataBytes = checked((long)_nodes.Length * NodeMetadataBytes +
                (long)_draftReferences.Length * RelationshipMetadataBytes);
            long decodeRetained = checked(retainedBytes + _retainedMetadataBytes);
            CheckRetainedBudget(decodeRetained);
            for (int i = 0; i < _nodes.Length; i++)
            {
                var node = _nodes[i];
                Checkpoint("读取复核图片：" + node.Name, 0.05f + 0.25f * i / _nodes.Length);
                try { _images.Add(node.Id, ReadDescription(node, names[node.Id], decodeRetained)); }
                catch (InvalidOperationException exception) when (_partialReview) { Block(node, exception); }
                decodeRetained = checked(retainedBytes + _retainedMetadataBytes);
                CheckRetainedBudget(decodeRetained);
            }
            if (_partialReview && _blockedImages.Count > 0)
            {
                _nodes = _nodes.Where(node => !_blockedImages.ContainsKey(node.Id)).ToArray();
                targets.ExceptWith(_blockedImages.Keys);
            }
            if (!_snapshot.Deduplicate)
            {
                ValidateSources(true);
                return;
            }
            // 只按输出兼容性分桶，不存在精确类或逐字节重复判定路径。
            var buckets = _images.Values.GroupBy(CompatibilityKey)
                .Select(bucket => bucket.OrderBy(image => image.Id).ToArray()).ToArray();
            int relationshipCount = 0, examined = 0;
            var metricKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var bucket in buckets)
            for (int i = 0; i < bucket.Length; i++)
            for (int j = i + 1; j < bucket.Length; j++)
            {
                if (++examined % 1024 == 0) Checkpoint("预检图片比较预算", 0.3f);
                var first = bucket[i];
                var second = bucket[j];
                if (!ShouldCompare(first.Id, second.Id, names, targets)) continue;
                if (++relationshipCount > MaximumComparisonRelationships)
                    throw new InvalidOperationException("图片相似度关系超过 100000 项元数据上限，请缩小复核范围；未应用任何建议。");
                if (metricKeys.Add(MetricKey(first, second)) && metricKeys.Count > MaximumComparisons)
                    throw new InvalidOperationException("图片感知指纹比较超过 10000 对内容上限，请缩小复核范围；未应用任何建议。");
            }
            _retainedMetadataBytes = checked(_retainedMetadataBytes + (long)relationshipCount * RelationshipMetadataBytes +
                (long)metricKeys.Count * MetricMetadataBytes);
            CheckRetainedBudget(checked(retainedBytes + _retainedMetadataBytes));
            var comparisons = new List<PsdImageReviewComparison>(relationshipCount);
            var metrics = new Dictionary<string, PsdImageSimilarityResult>(StringComparer.Ordinal);
            foreach (var bucket in buckets)
            for (int i = 0; i < bucket.Length; i++)
            for (int j = i + 1; j < bucket.Length; j++)
            {
                var first = bucket[i];
                var second = bucket[j];
                if (!ShouldCompare(first.Id, second.Id, names, targets)) continue;
                if (comparisons.Count % 256 == 0)
                    Checkpoint("比较图片感知指纹", 0.35f + 0.6f * comparisons.Count / Math.Max(1, relationshipCount));
                string key = MetricKey(first, second);
                if (!metrics.TryGetValue(key, out var metric))
                {
                    metric = PsdImageSimilarityEvaluator.EvaluateFingerprints(
                        _perceptualFingerprints[FingerprintKey(first.Fingerprint)],
                        _perceptualFingerprints[FingerprintKey(second.Fingerprint)],
                        _snapshot.SimilarityThreshold, _snapshot.SimilarityFingerprintSize);
                    metrics.Add(key, metric);
                }
                comparisons.Add(new PsdImageReviewComparison(first.Id, second.Id, metric));
            }
            AnalyzeAdditionalCandidates(targets, names, retainedBytes, relationshipCount);
            Checkpoint("完成图片相似度分析", 0.98f);
            ValidateSources(true);
            ReviewPlan = PsdImageReuseReviewPlanner.Build(_images.Values, comparisons, _snapshot, targets.OrderBy(id => id), _draftReferences);
            Checkpoint("图片复核已就绪", 1);
            ValidateSources(true);
        }

        private void Block(PsdPrefabNode node, InvalidOperationException exception)
        {
            var path = new Stack<string>();
            for (var current = node; current != null; current = current.ParentId.HasValue
                ? _plan.Nodes.FirstOrDefault(parent => parent.Id == current.ParentId.Value) : null)
                path.Push(current.Name);
            _blockedImages[node.Id] = Array.AsReadOnly(new[] {
                new PsdImageRenderIssue(node.Id, string.Join(" / ", path), exception.Message)
            });
        }

        private IEnumerable<PsdPrefabNode> IncludeRelated(Dictionary<int, PsdPrefabNode> all,
            Dictionary<int, string> names, HashSet<int> targets)
        {
            var included = new HashSet<int>(targets);
            foreach (var reference in _draftReferences)
            {
                if (all.ContainsKey(reference.NodeId)) included.Add(reference.NodeId);
                if (all.ContainsKey(reference.SourceId.Value)) included.Add(reference.SourceId.Value);
            }
            var byName = names.Where(pair => !string.IsNullOrEmpty(pair.Value))
                .GroupBy(pair => pair.Value, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.Select(pair => pair.Key).ToArray(), StringComparer.OrdinalIgnoreCase);
            bool changed;
            do
            {
                changed = false;
                foreach (int id in included.ToArray())
                {
                    if (byName.TryGetValue(names[id], out var sameName))
                        foreach (int other in sameName) changed |= included.Add(other);
                    var reuse = _snapshot.NodeSettings.Get(id).VisualReuse;
                    if (reuse != null && !reuse.IsAsset && all.ContainsKey(reuse.SourceId)) changed |= included.Add(reuse.SourceId);
                }
                // 反向依赖也必须展示，不能把正在被组外节点引用的源改成引用链。
                foreach (var pair in _snapshot.NodeSettings.Nodes)
                    if (all.ContainsKey(pair.Key) && pair.Value.VisualReuse != null && !pair.Value.VisualReuse.IsAsset &&
                        included.Contains(pair.Value.VisualReuse.SourceId))
                        changed |= included.Add(pair.Key);
            } while (changed);
            return included.Select(id => all[id]);
        }

        private bool ShouldCompare(int first, int second, Dictionary<int, string> names, HashSet<int> targets) =>
            (targets.Contains(first) && targets.Contains(second)) ||
            (!string.IsNullOrEmpty(names[first]) && string.Equals(names[first], names[second], StringComparison.OrdinalIgnoreCase)) ||
            _snapshot.NodeSettings.Get(first).VisualReuse?.SourceId == second ||
            _snapshot.NodeSettings.Get(second).VisualReuse?.SourceId == first ||
            _draftComparisonPairs.Contains(ComparisonPair(first, second));

        private static long ComparisonPair(int first, int second) => ((long)Math.Min(first, second) << 32) | (uint)Math.Max(first, second);

        private static string CompatibilityKey(PsdImageReviewImage image) =>
            $"{image.Width}:{image.Height}:{image.ExportWidth}:{image.ExportHeight}:{image.Border}:{image.IsSliced}";

        private void AnalyzeAdditionalCandidates(HashSet<int> targets, Dictionary<int, string> names,
            long retainedBytes, int existingRelationships)
        {
            if (targets.Count == 0) return;
            _catalogIndexProof = IndexProof();
            var catalog = PsdImageCommonCatalog.Discover(_snapshot, _plan.AssetGuid);
            bool HasHistory(int id) => _snapshot.NodeSettings.Get(id).VisualReuse?.IsSpecial == true;
            var targetNodes = _nodes.Where(node => targets.Contains(node.Id) || HasHistory(node.Id)).ToArray();
            long attempts = existingRelationships;
            void Step()
            {
                if (++attempts > MaximumComparisonRelationships)
                    throw new InvalidOperationException("公共和局部图片候选关系超过比较预算，请缩小审核范围。");
            }
            long Retained(long more = 0) => checked(retainedBytes + _retainedMetadataBytes + more);

            foreach (var entry in catalog)
            {
                Checkpoint("读取已有图片候选：" + Path.GetFileName(entry.Path), 0.95f);
                try { PsdImageRecovery.EnsureCanReuse(entry.Path, PsdImageCommonCatalog.IndexPath(_snapshot)); }
                catch (InvalidOperationException) { continue; } // 待恢复产物不作为候选。
                var source = PsdImageCommonCatalog.Read(entry.Path, Retained());
                bool isPublicSource = PsdImageCommonCatalog.IsPublicPath(_snapshot, entry.Path);
                if (source == null || (!isPublicSource &&
                    !PsdImageCommonCatalog.IsIndexedSource(entry.Managed, source))) continue;
                var sourceFp = PsdImageSimilarityEvaluator.ComputePerceptualFingerprint(source.Pixels, _snapshot.SimilarityFingerprintSize);
                string promotion = PsdImageCommonCatalog.PromotionPath(_snapshot, entry.Managed, source);
                bool canUpgrade = source.Border.IsZero && PsdImageStorage.IsInside(source.Path, _snapshot.CommonRoot) &&
                    !PsdImageCommonCatalog.IsReadOnlyPath(_snapshot, source.Path) &&
                    PsdImageCommonCatalog.IsWritableAsset(source.Path) &&
                    PsdImageCommonCatalog.IsIndexedSource(entry.Managed, source) && entry.Managed.Owned;
                foreach (var node in targetNodes)
                {
                    var history = _snapshot.NodeSettings.Get(node.Id).VisualReuse;
                    // 验证闭包中的旧消费者，但不向导出范围外的节点推荐新来源。
                    if (!targets.Contains(node.Id) && (history?.IsAsset != true ||
                        history.SourceAssetGuid != source.Guid || history.SourceAssetFileId != source.FileId)) continue;
                    Step();
                    var target = _images[node.Id];
                    var score = Compare(sourceFp, FingerprintOf(target));
                    PsdImageBorder? border = null;
                    bool requiresUpgrade = false;
                    if (source.Pixels.Width == target.ExportWidth && source.Pixels.Height == target.ExportHeight &&
                        (!target.IsSliced || target.Border.Equals(source.Border)))
                    {
                        if (!score.IsCandidate) continue;
                    }
                    else
                    {
                        if (!CanTrySlice(node.Id, source.Pixels.Width, source.Pixels.Height, target, score)) continue;
                        CountSliceWork(target);
                        var original = ReadVerified(node, Retained(source.Pixels.Rgba.LongLength));
                        if (!TrySlice(source.Pixels, original.Original, source.Border, Retained(original.RetainedBytes),
                            out var matchBorder, out score)) continue;
                        border = matchBorder;
                        requiresUpgrade = source.Border.IsZero;
                    }
                    var reuse = new PsdImageVisualReuse(source.Guid, source.FileId, source.Fingerprint,
                        target.Fingerprint, source.Signature, border);
                    AddCandidate(new PsdImageReuseCandidate(node.Id, reuse, score, Path.GetFileNameWithoutExtension(source.Path),
                        source.Path, promotion, requiresUpgrade, canUpgrade, isPublicSource), retainedBytes);
                    _candidateAssetSignatures[source.Path] = source.Signature;
                }
            }

            foreach (var node in targetNodes)
            {
                var target = _images[node.Id];
                if (!SliceAllowed(node.Id)) continue;
                PsdDecodedImage decodedTarget = null;
                foreach (var sourceNode in _nodes)
                {
                    // 比较原图，来源是否仍独立由审核草稿实时检查；解除引用后不需要重跑像素分析。
                    if (sourceNode.Id == node.Id || !ShouldCompare(node.Id, sourceNode.Id, names, targets)) continue;
                    var history = _snapshot.NodeSettings.Get(node.Id).VisualReuse;
                    if (!targets.Contains(node.Id) && (history?.IsSlicedReuse != true || history.IsAsset ||
                        history.SourceId != sourceNode.Id)) continue;
                    var source = _images[sourceNode.Id];
                    if (source.Compatible(target) || !SliceAllowed(sourceNode.Id) ||
                        (source.ExportWidth == target.Width && source.ExportHeight == target.Height)) continue;
                    Step();
                    if (!CanTrySlice(node.Id, source.ExportWidth, source.ExportHeight, target,
                        Compare(FingerprintOf(source), FingerprintOf(target)))) continue;
                    CountSliceWork(target);
                    Checkpoint("验证九宫格复用：" + node.Name, 0.97f);
                    decodedTarget ??= ReadVerified(node, Retained());
                    var decodedSource = ReadVerified(sourceNode, Retained(decodedTarget.RetainedBytes));
                    var verifiedBorder = history?.IsSlicedReuse == true && !history.IsAsset &&
                        history.SourceId == sourceNode.Id && (decodedSource.Result.Border.IsZero ||
                            decodedSource.Result.Border.Equals(history.ReuseBorder)) ? history.ReuseBorder : decodedSource.Result.Border;
                    if (!TrySlice(decodedSource.Result.Pixels, decodedTarget.Original, verifiedBorder,
                        Retained(decodedTarget.RetainedBytes + (ReferenceEquals(decodedSource.Original, decodedSource.Result.Pixels)
                            ? 0 : decodedSource.Original.Rgba.LongLength)), out var border, out var score)) continue;
                    var reuse = new PsdImageVisualReuse(sourceNode.Id, source.Fingerprint, target.Fingerprint, border);
                    AddCandidate(new PsdImageReuseCandidate(node.Id, reuse, score, sourceNode.Name, "", "", false), retainedBytes);
                }
            }

            foreach (var pair in _buildingCandidates)
                _candidates.Add(pair.Key, Array.AsReadOnly(pair.Value
                    .OrderByDescending(candidate => candidate.Similarity.SuggestReuse)
                    .ThenBy(candidate => candidate.Similarity.PerceptualMeanAbsoluteError)
                    .ThenBy(candidate => candidate.Similarity.MaximumBlockMeanAbsoluteError)
                    .ThenByDescending(candidate => candidate.IsPublicSource)
                    .ThenBy(candidate => candidate.SourcePath, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(candidate => candidate.Reuse.SourceId).ToArray()));
            _buildingCandidates.Clear();
            ValidateCandidateAssets();
        }

        private float[] FingerprintOf(PsdImageReviewImage image) => _perceptualFingerprints[FingerprintKey(image.Fingerprint)];

        private PsdImageSimilarityResult Compare(float[] source, float[] target) =>
            PsdImageSimilarityEvaluator.EvaluateFingerprints(source, target,
                _snapshot.SimilarityThreshold, _snapshot.SimilarityFingerprintSize);

        private bool SliceAllowed(int id) => _snapshot.NodeSettings.Get(id).NineSliceMode != PsdImageNineSliceMode.Disabled;

        private bool CanTrySlice(int targetId, int width, int height, PsdImageReviewImage target,
            PsdImageSimilarityResult coarse) =>
            SliceAllowed(targetId) && (width != target.Width || height != target.Height) &&
            coarse.PerceptualMeanAbsoluteError <= Math.Min(1, _snapshot.SimilarityThreshold *
                PsdImageSimilarityEvaluator.BlockGridSize);

        private void CountSliceWork(PsdImageReviewImage target)
        {
            _slicedPixelWork = checked(_slicedPixelWork + (long)target.Width * target.Height);
            if (++_slicedPairs > MaximumSlicedPairs || _slicedPixelWork > MaximumSlicedPixelWork)
                throw new InvalidOperationException("九宫格匹配超过像素或试算数量预算，请按子树缩小审核范围。");
        }

        private bool TrySlice(PsdImagePixels source, PsdImagePixels target, PsdImageBorder sourceBorder, long retained,
            out PsdImageBorder border, out PsdImageSimilarityResult similarity)
        {
            CheckRetainedBudget(checked(retained + source.Rgba.LongLength * 3 + target.Rgba.LongLength * 4));
            return PsdImageNineSliceReuseMatcher.TryMatch(source, target, sourceBorder,
                _snapshot.SimilarityThreshold, _snapshot.SimilarityFingerprintSize, out border, out similarity);
        }

        private void AddCandidate(PsdImageReuseCandidate candidate, long retainedBytes)
        {
            _retainedMetadataBytes = checked(_retainedMetadataBytes + NodeMetadataBytes + MetricMetadataBytes);
            CheckRetainedBudget(checked(retainedBytes + _retainedMetadataBytes));
            if (!_buildingCandidates.TryGetValue(candidate.TargetId, out var list))
                _buildingCandidates.Add(candidate.TargetId, list = new List<PsdImageReuseCandidate>());
            list.Add(candidate);
        }

        public (PsdImagePixels Original, PsdImagePixels Replacement) ReadCandidatePreview(
            PsdImageReuseCandidate candidate, long otherRetainedBytes = 0)
        {
            EnsureActive();
            if (candidate == null || !GetCandidates(candidate.TargetId).Contains(candidate))
                throw new InvalidOperationException("图片候选不属于当前分析，请重新审核。");
            if (_isCurrent != null && !_isCurrent()) throw new OperationCanceledException("父窗口或文档已变化。");
            long retained = checked(otherRetainedBytes + _retainedMetadataBytes);
            var original = ReadVerified(_nodes.First(node => node.Id == candidate.TargetId), retained);
            retained = checked(retained + original.RetainedBytes);
            var reuse = candidate.Reuse;
            PsdImagePixels source;
            PsdImageBorder actualBorder;
            if (reuse.IsAsset)
            {
                ValidateCandidateAssets();
                var asset = PsdImageCommonCatalog.Read(candidate.SourcePath, retained);
                if (asset == null || asset.Guid != reuse.SourceAssetGuid || asset.FileId != reuse.SourceAssetFileId ||
                    asset.Fingerprint != reuse.SourceFingerprint || asset.Signature != reuse.SourceSignature)
                    throw new InvalidOperationException("公共图片或导入设置已变化，请重新审核。");
                source = asset.Pixels;
                actualBorder = asset.Border;
            }
            else
            {
                var decoded = ReadVerified(_nodes.First(node => node.Id == reuse.SourceId), retained);
                source = decoded.Result.Pixels;
                actualBorder = decoded.Result.Border;
            }
            PsdImagePixels replacement = source;
            if (reuse.IsSlicedReuse || original.Result.IsSliced)
            {
                CheckRetainedBudget(checked(retained + source.Rgba.LongLength + original.Original.Rgba.LongLength * 2));
                var border = reuse.IsSlicedReuse ? reuse.ReuseBorder : actualBorder;
                var result = new PsdImageNineSliceResult(source, border, true, "", (long)source.Width * source.Height);
                replacement = PsdImageNineSliceProcessor.Restore(result, original.Original.Width, original.Original.Height);
            }
            return (original.Original, replacement);
        }

        private string IndexProof()
        {
            string path = PsdImageStorage.FullPath(PsdImageCommonCatalog.IndexPath(_snapshot));
            return File.Exists(path) ? PsdImageStorage.FileHash(path) : "";
        }

        private void ValidateCandidateAssets()
        {
            if (_catalogIndexProof == null) return;
            if (IndexProof() != _catalogIndexProof)
                throw new InvalidOperationException("图片索引已变化，请重新分析公共图片与迁移路径。");
            foreach (var pair in _candidateAssetSignatures)
                if (PsdImageCommonCatalog.Signature(pair.Key) != pair.Value)
                    throw new InvalidOperationException("已有图片候选或导入设置已变化，请重新分析：" + pair.Key);
        }

        private string NameOf(PsdPrefabNode node)
        {
            string name = _snapshot.NodeSettings.Get(node.Id).ResourceName;
            if (!string.IsNullOrWhiteSpace(name)) return name;
            string parent = node.ParentId.HasValue ? _plan.Nodes.FirstOrDefault(other => other.Id == node.ParentId.Value)?.Name : "";
            return PsdImageNameRules.Suggest(node.Name, parent ?? "");
        }

        private PsdImageReviewImage ReadDescription(PsdPrefabNode node, string name, long retainedBytes)
        {
            var image = ReadFrozen(node, checked(retainedBytes + PerceptualFingerprintBytes));
            var description = image.Describe(node.Id, node.Name, name);
            if (_partialReview)
            {
                string hash = ReferenceEquals(image.Original, image.Result.Pixels) && !image.Result.IsSliced
                    ? image.Fingerprint : PsdImageFingerprint.ComputeSourcePixels(image.Original);
                _sourcePixels[node.Id] = (hash, image.Original.Width, image.Original.Height, image.Fingerprint);
                _retainedMetadataBytes = checked(_retainedMetadataBytes + 384);
            }
            string key = FingerprintKey(description.Fingerprint);
            if (!_perceptualFingerprints.ContainsKey(key))
            {
                // SHA 仅作内容缓存键；策略版本和参数一并隔离，每个关系仍须经过感知 MAE 和人工审核。
                _perceptualFingerprints.Add(key,
                    PsdImageSimilarityEvaluator.ComputePerceptualFingerprint(image.Result.Pixels, _snapshot.SimilarityFingerprintSize));
                _retainedMetadataBytes = checked(_retainedMetadataBytes + PerceptualFingerprintBytes);
            }
            return description;
        }

        private string FingerprintKey(string fingerprint) => _similarityPolicyKey + ":" + fingerprint;

        private string MetricKey(PsdImageReviewImage first, PsdImageReviewImage second) =>
            _similarityPolicyKey + ":" + (string.CompareOrdinal(first.Fingerprint, second.Fingerprint) <= 0
                ? first.Fingerprint + ":" + second.Fingerprint
                : second.Fingerprint + ":" + first.Fingerprint);

        private PsdDecodedImage ReadFrozen(PsdPrefabNode node, long retainedBytes)
        {
            ValidateSources(false);
            Sprite sprite = _resolveSprite?.Invoke(node.SpriteId);
            string path = PsdImageDecodeService.ReadPath(_plan, sprite);
            FreezeSource(path);
            var binding = new SourceBinding { Path = path, HasSprite = sprite != null, Rect = sprite != null ? sprite.rect : default };
            if (_bindings.TryGetValue(node.Id, out var previous))
            {
                if (previous.Path != binding.Path || previous.HasSprite != binding.HasSprite || !previous.Rect.Equals(binding.Rect))
                    throw new InvalidOperationException("图片来源或 Sprite 切片已变化，请重新分析。");
            }
            else _bindings.Add(node.Id, binding);
            // 同一次解析出的 Sprite 同时用于冻结与读取，避免 resolver 在两次调用间切换来源。
            var result = PsdImageDecodeService.Read(_plan, node, _snapshot, _ => sprite, retainedBytes, _registeredImages);
            ValidateSources(false);
            return result;
        }

        private PsdDecodedImage ReadVerified(PsdPrefabNode node, long retainedBytes)
        {
            var image = ReadFrozen(node, retainedBytes);
            var previous = _images[node.Id];
            if (!previous.EqualsImage(image.Describe(node.Id, node.Name, previous.ResourceName)))
                throw new InvalidOperationException("图片像素指纹、尺寸或 Border 已变化，请重新分析。");
            return image;
        }

        public void Revalidate(PsdImageExportOptions currentOptions, long otherRetainedBytes = 0)
        {
            EnsureActive();
            try
            {
                CheckRetainedBudget(otherRetainedBytes);
                long decodeRetained = checked(otherRetainedBytes + _retainedMetadataBytes);
                CheckRetainedBudget(decodeRetained);
                _progress = 0;
                if (!SameOptions(_snapshot, currentOptions))
                    throw new InvalidOperationException("父草稿或图片设置已变化，请重新打开复核。");
                Checkpoint("重新校验图片来源", 0);
                ValidateSources(true);
                foreach (var node in _nodes)
                {
                    Checkpoint("重新校验图片：" + node.Name, 0);
                    RevalidateImage(node, decodeRetained);
                }
                Checkpoint("图片新鲜度校验完成", 1);
                ValidateSources(true);
                ValidateCandidateAssets();
                if (!SameOptions(_snapshot, currentOptions))
                    throw new InvalidOperationException("图片设置在校验期间发生变化，请重新分析。");
            }
            catch { _invalid = true; throw; }
        }

        private void RevalidateImage(PsdPrefabNode node, long retainedBytes) => ReadVerified(node, retainedBytes);

        private static bool SameOptions(PsdImageExportOptions first, PsdImageExportOptions second) => second != null &&
            first.UsePng == second.UsePng && first.ImageRoot == second.ImageRoot && first.CommonRoot == second.CommonRoot &&
            first.DocumentFolder == second.DocumentFolder && first.Deduplicate == second.Deduplicate &&
            first.PromoteManagedResources == second.PromoteManagedResources && first.AutoNineSlice == second.AutoNineSlice &&
            first.AllowUnverifiedEffects == second.AllowUnverifiedEffects && first.SolidFillPolicy == second.SolidFillPolicy &&
            first.SimilarityThreshold == second.SimilarityThreshold &&
            first.SimilarityFingerprintSize == second.SimilarityFingerprintSize &&
            first.ReadOnlyCommonRoots.SequenceEqual(second.ReadOnlyCommonRoots ?? Array.Empty<string>()) &&
            first.NodeSettings.Equals(second.NodeSettings ?? new PsdImageExportState());

        private void FreezeSource(string path)
        {
            path = PsdImageStorage.AssetPath(path);
            if (_sources.ContainsKey(path)) return;
            string guid = AssetDatabase.AssetPathToGUID(path);
            if (string.IsNullOrEmpty(guid) || AssetDatabase.GUIDToAssetPath(guid) != path)
                throw new InvalidOperationException("图片来源 GUID 已失效，请重新分析。");
            string signature = PsdImageStorage.Signature(path);
            if (string.IsNullOrEmpty(signature)) throw new InvalidOperationException("图片原文件不存在：" + path);
            var file = new FileInfo(PsdImageStorage.FullPath(path));
            _sources.Add(path, new FrozenSource
            {
                Guid = guid, Path = path, Signature = signature, ImportSignature = PsdImageStorage.ImportSignature(path),
                Length = file.Length, WriteTicks = file.LastWriteTimeUtc.Ticks
            });
        }

        private void ValidateSources(bool full)
        {
            foreach (var source in _sources.Values)
            {
                var file = new FileInfo(PsdImageStorage.FullPath(source.Path));
                if (AssetDatabase.GUIDToAssetPath(source.Guid) != source.Path ||
                    AssetDatabase.AssetPathToGUID(source.Path) != source.Guid || !file.Exists ||
                    file.Length != source.Length || file.LastWriteTimeUtc.Ticks != source.WriteTicks ||
                    (full && (PsdImageStorage.Signature(source.Path) != source.Signature ||
                        PsdImageStorage.ImportSignature(source.Path) != source.ImportSignature)))
                    throw new InvalidOperationException("源 PSD 或 PNG 文件、元数据或导入设置已变化，请重新分析。");
            }
        }

        private static void CheckRetainedBudget(long retainedBytes)
        {
            if (retainedBytes < 0 || retainedBytes > PsdImageExportSession.MaximumRetainedPixelBytes)
                throw new InvalidOperationException("复核元数据与父窗口保留数据超过总 128 MiB 内存预算。");
        }

        private void Checkpoint(string message, float progress)
        {
            EnsureActive();
            _progress = Math.Max(_progress, progress);
            ValidateSources(false);
            if (_isCurrent != null && !_isCurrent()) throw new OperationCanceledException("父窗口或文档已变化，图片分析已取消。");
            if (_cancel != null && _cancel(message, _progress)) throw new OperationCanceledException("图片分析已取消，未写入任何资源。");
            ValidateSources(false);
        }

        private void EnsureActive()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PsdImageReuseAnalysisSession));
            if (_invalid) throw new InvalidOperationException("复核会话已失效，请重新分析。");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _resolveSprite = null;
            _isCurrent = null;
            _cancel = null;
            _sources.Clear();
            _bindings.Clear();
            _sourcePixels.Clear();
            _perceptualFingerprints.Clear();
            _draftReferences = Array.Empty<PsdImageReuseReviewDecision>();
            _draftComparisonPairs.Clear();
            _buildingCandidates.Clear();
            _candidates.Clear();
            _candidateAssetSignatures.Clear();
        }
    }
}
