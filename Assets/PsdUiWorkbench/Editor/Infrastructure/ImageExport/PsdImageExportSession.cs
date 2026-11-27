using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    public sealed class PsdImageAsset
    {
        public Sprite Sprite { get; }
        public string AssetPath { get; }
        public string ResourceName { get; }
        public bool IsSliced { get; }
        public PsdImageBorder Border { get; }

        internal PsdImageAsset(Sprite sprite, string path, string name, bool sliced, PsdImageBorder border)
        { Sprite = sprite; AssetPath = path; ResourceName = name; IsSliced = sliced; Border = border; }
    }

    // Prepare 只暂存资源；Complete 的原子索引替换是唯一提交决定点。
    public sealed class PsdImageExportSession : IDisposable
    {
        public const long MaximumSingleImagePixelBytes = 64L * 1024 * 1024;
        public const long MaximumRetainedPixelBytes = 128L * 1024 * 1024;
        private readonly Dictionary<int, PsdImageAsset> _assets = new Dictionary<int, PsdImageAsset>();
        private readonly Dictionary<int, PsdSolidColorFill> _solidFills = new Dictionary<int, PsdSolidColorFill>();
        private readonly List<string> _diagnostics = new List<string>();
        private Func<bool> _isCurrent;
        private Func<string, float, bool> _cancel;
        private FileStream _indexLock;
        private PsdImageJournal _journal;
        private PsdImageLibrary _library;
        private PsdImageLibraryIndex _index;
        private string _indexPath;
        private string _initialIndexHash;
        private readonly Dictionary<string, FrozenSource> _sources = new Dictionary<string, FrozenSource>(StringComparer.Ordinal);
        private sealed class FrozenSource
        {
            internal string Guid;
            internal string Path;
            internal string Signature;
            internal string ImportSignature;
            internal long Length;
            internal long WriteTicks;
        }
        private bool _complete;
        private bool _disposed;
        private float _progress;
        public IReadOnlyDictionary<int, PsdImageAsset> Assets { get; }
        internal IReadOnlyDictionary<int, PsdSolidColorFill> SolidFills => _solidFills;
        public string Summary { get; private set; } = "没有需要导出的图片。";

        private PsdImageExportSession() { Assets = new ReadOnlyDictionary<int, PsdImageAsset>(_assets); }

        public static PsdImageExportSession Prepare(PsdPrefabPlan plan, Func<string, Sprite> resolveSprite,
            PsdImageExportOptions options, IEnumerable<int> imageIds = null, Func<bool> isCurrent = null,
            Func<string, float, bool> cancel = null)
            => PrepareInternal(plan, resolveSprite, options, imageIds, isCurrent, cancel, false);

        internal static PsdImageExportSession PrepareForPrefab(PsdPrefabPlan plan, Func<string, Sprite> resolveSprite,
            PsdImageExportOptions options, IEnumerable<int> imageIds = null, Func<bool> isCurrent = null,
            Func<string, float, bool> cancel = null)
            => PrepareInternal(plan, resolveSprite, options, imageIds, isCurrent, cancel, false, true);

        internal static PsdImageExportSession PrepareForPrefabMigration(PsdPrefabPlan plan, Func<string, Sprite> resolveSprite,
            PsdImageExportOptions options, IEnumerable<int> imageIds, Func<bool> isCurrent = null,
            Func<string, float, bool> cancel = null)
            => PrepareInternal(plan, resolveSprite, options, imageIds, isCurrent, cancel, true);

        private static PsdImageExportSession PrepareInternal(PsdPrefabPlan plan, Func<string, Sprite> resolveSprite,
            PsdImageExportOptions options, IEnumerable<int> imageIds, Func<bool> isCurrent,
            Func<string, float, bool> cancel, bool prefabMigration, bool prefabOutput = false)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (prefabMigration)
            {
                if (!options.UsePng) throw new InvalidOperationException("Prefab 迁移必须显式使用 PNG 模式。");
                if (imageIds == null) throw new ArgumentNullException(nameof(imageIds));
                var scope = imageIds.ToArray();
                var available = new HashSet<int>(plan.Nodes.Where(node => node.RequiresSprite).Select(node => node.Id));
                if (scope.Length == 0 || scope.Distinct().Count() != scope.Length || scope.Any(id => !available.Contains(id)))
                    throw new InvalidOperationException("Prefab 迁移必须指定非空、无重复且全部有效的图片范围。");
                imageIds = scope;
            }
            var session = new PsdImageExportSession { _isCurrent = isCurrent, _cancel = cancel };
            try
            {
                var snapshot = options.Snapshot();
                if (!prefabOutput) snapshot.SolidFillPolicy = PsdSolidFillPolicy.Disabled;
                else if (snapshot.SolidFillPolicy == PsdSolidFillPolicy.Disabled)
                    snapshot.SolidFillPolicy = PsdSolidFillPolicy.Rectangles;
                session.PrepareCore(plan, resolveSprite, snapshot, imageIds, prefabMigration);
                return session;
            }
            catch { session.Dispose(); throw; }
        }

        public static IReadOnlyList<(string From, string To)> PreviewDocumentMoves(PsdPrefabPlan plan,
            PsdImageExportOptions options, IEnumerable<int> imageIds, Func<PsdPrefabNode, string> fingerprint)
        {
            if (!options.UsePng || !string.IsNullOrWhiteSpace(options.DocumentFolder))
                return Array.Empty<(string From, string To)>();
            var selected = imageIds == null ? null : new HashSet<int>(imageIds);
            var nodes = plan.Nodes.Where(node => node.RequiresSprite && (selected == null || selected.Contains(node.Id)) &&
                options.RegisteredImageChoices?.ContainsKey(node.Id) != true).ToDictionary(node => node.Id);
            if (nodes.Count == 0) return Array.Empty<(string From, string To)>();
            var index = PsdImageStorage.LoadIndex(PsdImageCommonCatalog.IndexPath(options));
            var library = new PsdImageLibrary(options, plan.AssetGuid, DocumentRoot(plan, options), index, null);
            return library.PreviewDocumentMoves(nodes, fingerprint);
        }

        internal static IReadOnlyList<PsdRegisteredImageReview> PreviewRegisteredImages(PsdPrefabPlan plan,
            PsdImageExportOptions options, IEnumerable<int> imageIds,
            Func<PsdPrefabNode, (string Hash, int Width, int Height, string ExportFingerprint)> source)
        {
            if (!options.UsePng) return Array.Empty<PsdRegisteredImageReview>();
            var ids = imageIds == null ? null : new HashSet<int>(imageIds);
            var nodes = plan.Nodes.Where(node => node.RequiresSprite && (ids == null || ids.Contains(node.Id))).ToArray();
            var referenced = nodes.Select(node => options.NodeSettings.Get(node.Id).VisualReuse)
                .Where(choice => choice != null && !choice.IsAsset).Select(choice => choice.SourceId).ToHashSet();
            var library = ReadRegisteredLibrary(plan, options);
            var reviews = new List<PsdRegisteredImageReview>();
            foreach (var node in nodes)
            {
                if (referenced.Contains(node.Id) || options.NodeSettings.Get(node.Id).VisualReuse != null ||
                    !library.HasRegisteredIndependent(node.Id)) continue;
                var image = source(node);
                var review = library.ReviewRegistered(node.Id, image.Hash, image.Width, image.Height, image.ExportFingerprint);
                if (review != null) reviews.Add(review);
            }
            return reviews.AsReadOnly();
        }

        internal static PsdImageLibrary ReadRegisteredLibrary(PsdPrefabPlan plan, PsdImageExportOptions options)
            => new PsdImageLibrary(options, plan.AssetGuid, DocumentRoot(plan, options),
                PsdImageStorage.LoadIndex(PsdImageCommonCatalog.IndexPath(options)), null);

        private static string DocumentRoot(PsdPrefabPlan plan, PsdImageExportOptions options)
        {
            string documentFolder = string.IsNullOrWhiteSpace(options.DocumentFolder) ? plan.RootName : options.DocumentFolder;
            if (string.IsNullOrWhiteSpace(documentFolder) || documentFolder.Trim() != documentFolder ||
                documentFolder.IndexOfAny(new[] { '/', '\\' }) >= 0)
                throw new InvalidOperationException("图片子目录必须是单个合法名称，请修正根节点名或显式指定子目录，不能包含路径或首尾空白。");
            return PsdImageStorage.AssetPath(options.ImageRoot + "/" + documentFolder);
        }

        // 独立事务：普通导出和普通复用永远不会隐式修改已发布 Sprite 的 Border。
        public static void EnableCommonBorder(PsdImageExportOptions options, PsdImageVisualReuse choice)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (choice == null) throw new ArgumentNullException(nameof(choice));
            options = options.Snapshot();
            PsdImageStorage.AssetPath(options.ImageRoot);
            PsdImageStorage.AssetPath(options.CommonRoot);
            foreach (string root in options.ReadOnlyCommonRoots) PsdImageStorage.AssetPath(root);
            if (!AssetDatabase.IsValidFolder(options.ImageRoot))
                throw new InvalidOperationException("图片受管目录不存在，不能升级公共 Border。");
            using var session = new PsdImageExportSession();
            session._indexPath = PsdImageCommonCatalog.IndexPath(options);
            session._indexLock = new FileStream(PsdImageStorage.FullPath(options.ImageRoot + "/.psd-image-index.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            session._initialIndexHash = session.IndexHash();
            session._index = PsdImageStorage.LoadIndex(session._indexPath);
            session._library = new PsdImageLibrary(options, "", options.CommonRoot, session._index, session.Checkpoint);
            session._journal = new PsdImageJournal(session._indexPath);
            var asset = session._library.EnableCommonBorder(choice, session._journal);
            session._assets.Add(0, asset);
            session.Complete();
        }

        private void PrepareCore(PsdPrefabPlan plan, Func<string, Sprite> resolveSprite,
            PsdImageExportOptions options, IEnumerable<int> imageIds, bool prefabMigration)
        {
            var selected = imageIds == null ? null : new HashSet<int>(imageIds);
            var nodes = plan.Nodes.Where(node => node.RequiresSprite && (selected == null || selected.Contains(node.Id))).ToArray();
            if (nodes.Length == 0) { Checkpoint("准备图片导出", 0); return; }
            var primarySource = FreezeSource(plan.AssetGuid);
            Checkpoint("准备图片导出", 0);
            if (!options.UsePng)
            {
                foreach (var node in nodes)
                {
                    Sprite original = resolveSprite?.Invoke(node.SpriteId);
                    if (original == null) throw new InvalidOperationException("原始 Sprite 不可用：" + node.Name);
                    Vector4 value = original.border;
                    _assets.Add(node.Id, new PsdImageAsset(original, AssetDatabase.GetAssetPath(original), original.name,
                        value != Vector4.zero, new PsdImageBorder((int)value.x, (int)value.y, (int)value.z, (int)value.w)));
                }
                Summary = "已保持原始 Sprite 导出方式，未写入图片资源。";
                return;
            }
            using var source = new PsdImagePixelSource(plan.AssetGuid, options.AllowUnverifiedEffects);
            if (options.SolidFillPolicy != PsdSolidFillPolicy.Disabled)
            {
                foreach (var node in nodes)
                {
                    Checkpoint("检查 PSD 图层：" + node.Name, 0.02f);
                    var issues = source.Inspect(node, options.SolidFillPolicy, out var fill);
                    if (issues.Count != 0)
                        throw new InvalidOperationException($"不能导出「{node.Name}」（ID {node.Id}）：\n" + string.Join("\n", issues));
                    if (fill.HasValue) _solidFills.Add(node.Id, fill.Value);
                }
                nodes = nodes.Where(node => !_solidFills.ContainsKey(node.Id)).ToArray();
                if (nodes.Length == 0)
                {
                    Summary = SolidFillsSummary();
                    return;
                }
            }
            PsdImageStorage.AssetPath(options.ImageRoot);
            PsdImageStorage.AssetPath(options.CommonRoot);
            foreach (string root in options.ReadOnlyCommonRoots) PsdImageStorage.AssetPath(root);
            string documentRoot = DocumentRoot(plan, options);
            _indexPath = PsdImageStorage.AssetPath(options.ImageRoot + "/" + PsdImageStorage.IndexName);
            var requests = new List<PsdImageRequest>();
            var byId = plan.Nodes.ToDictionary(node => node.Id);
            var decodeNodes = PsdImageVisualReuseResolver.IncludeSources(nodes, plan.Nodes, options);
            if (options.SolidFillPolicy != PsdSolidFillPolicy.Disabled)
            {
                var targetIds = new HashSet<int>(nodes.Select(node => node.Id));
                foreach (var related in decodeNodes.Where(node => !targetIds.Contains(node.Id)))
                {
                    var issues = source.Inspect(related, options.SolidFillPolicy, out var fill);
                    if (issues.Count != 0)
                        throw new InvalidOperationException($"不能复用「{related.Name}」（ID {related.Id}）：\n" + string.Join("\n", issues));
                    if (fill.HasValue)
                        throw new InvalidOperationException($"复用源「{related.Name}」（ID {related.Id}）已改为无 Sprite 的纯色 Image，请清除或更换 PNG 复用关系。");
                }
            }
            // 命名先于解码和写入，未知语义不能偷偷改为哈希或图层编号。
            foreach (var node in decodeNodes)
            {
                var settings = options.NodeSettings.Get(node.Id);
                string parentName = node.ParentId.HasValue && byId.TryGetValue(node.ParentId.Value, out var parent) ? parent.Name : "";
                string name = string.IsNullOrWhiteSpace(settings.ResourceName) ? PsdImageNameRules.Suggest(node.Name, parentName) : settings.ResourceName;
                if (settings.VisualReuse == null)
                {
                    if (string.IsNullOrEmpty(name)) throw new InvalidOperationException("图片待命名，请填写专业资源名：" + node.Name);
                    if (!PsdImageNameRules.Validate(name, out string error)) throw new InvalidOperationException("图片资源名无效：" + name + "；" + error);
                }
                requests.Add(new PsdImageRequest { Node = node, Name = name,
                    SourceId = settings.VisualReuse?.IsAsset == true ? node.Id : settings.VisualReuse?.SourceId ?? node.Id });
            }
            long retainedBytes = 0;
            bool sourceIsPsd = IsPsdSource(primarySource.Path);
            PsdImageLibrary previewLibrary = null;
            Func<PsdImageLibrary> registeredImages = prefabMigration ? null : () => previewLibrary ??= ReadRegisteredLibrary(plan, options);
            for (int i = 0; i < requests.Count; i++)
            {
                var request = requests[i];
                Checkpoint("独立解码图片：" + request.Name, 0.05f + 0.25f * i / requests.Count);
                var settings = options.NodeSettings.Get(request.Node.Id);
                double estimatedBytes = Math.Ceiling(request.Node.Bounds.Width) * Math.Ceiling(request.Node.Bounds.Height) * 4d;
                if (estimatedBytes > MaximumSingleImagePixelBytes || estimatedBytes + retainedBytes > MaximumRetainedPixelBytes)
                    throw PixelBudgetExceeded();
                Sprite original = resolveSprite?.Invoke(request.Node.SpriteId);
                // PSD 始终读取原文档；只有 PNG 分支才读取解析到的 Sprite 原文件。
                if (!sourceIsPsd && original != null) FreezePngSource(original);
                var pixels = source.Read(request.Node, original);
                if (pixels.Rgba.LongLength > MaximumSingleImagePixelBytes ||
                    pixels.Rgba.LongLength + retainedBytes > MaximumRetainedPixelBytes) throw PixelBudgetExceeded();
                request.Result = PsdImageDecodeService.Process(pixels, settings, options.AutoNineSlice, request.Node.Id, registeredImages);
                request.Fingerprint = PsdImageFingerprint.Compute(request.Result.Pixels, request.Result.Border, request.Result.IsSliced);
                if (!prefabMigration && settings.VisualReuse == null)
                {
                    request.SourcePixelsFingerprint = ReferenceEquals(pixels, request.Result.Pixels) && !request.Result.IsSliced
                        ? request.Fingerprint : PsdImageFingerprint.ComputeSourcePixels(pixels);
                    request.SourceWidth = pixels.Width;
                    request.SourceHeight = pixels.Height;
                    if (options.RegisteredImageChoices?.TryGetValue(request.Node.Id, out var choice) == true &&
                        choice?.Action == PsdRegisteredImageAction.PublishNew)
                    {
                        request.VersionPixels = pixels;
                        if (!ReferenceEquals(pixels, request.Result.Pixels))
                            retainedBytes = checked(retainedBytes + pixels.Rgba.LongLength);
                    }
                }
                retainedBytes = checked(retainedBytes + request.Result.Pixels.Rgba.LongLength);
                if (retainedBytes > MaximumRetainedPixelBytes) throw PixelBudgetExceeded();
                if (!string.IsNullOrEmpty(request.Result.Diagnostic)) _diagnostics.Add(request.Name + "：" + request.Result.Diagnostic);
            }
            _diagnostics.AddRange(source.Diagnostics);
            ValidateSource(true);
            requests = PsdImageVisualReuseResolver.Apply(requests, nodes.Select(node => node.Id), options, _diagnostics);
            long requiredBytes = requests.GroupBy(request => request.GroupKey)
                .Sum(group => Math.Max(group.First().Result.Pixels.Rgba.LongLength, group.First().VersionPixels?.Rgba.LongLength ?? 0));
            Checkpoint("图片磁盘预检", 0.32f);
            PsdImageStorage.Preflight(new[] { options.ImageRoot, options.CommonRoot, documentRoot }, requiredBytes);
            PsdImageStorage.EnsureFolder(options.ImageRoot);
            // 文件共享锁只覆盖本地索引事务；退出进程后由操作系统释放，不需要清理锁文件。
            _indexLock = new FileStream(PsdImageStorage.FullPath(options.ImageRoot + "/.psd-image-index.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            _initialIndexHash = IndexHash();
            _index = PsdImageStorage.LoadIndex(_indexPath);
            _library = new PsdImageLibrary(options, plan.AssetGuid, documentRoot, _index, Checkpoint);
            _library.ValidateNames(requests);
            _library.RetainDecodedPixels(retainedBytes);
            var groups = new List<List<PsdImageRequest>>();
            var sources = new Dictionary<string, List<PsdImageRequest>>(StringComparer.Ordinal);
            foreach (var request in requests)
            {
                // 只有人工确认的独立源身份才能共用资源，SHA 不参与资源分组。
                if (sources.TryGetValue(request.GroupKey, out var group))
                    group.Add(request);
                else
                {
                    var next = new List<PsdImageRequest> { request }; groups.Add(next);
                    sources.Add(request.GroupKey, next);
                }
            }
            if (!prefabMigration)
            {
                var unresolved = new List<string>();
                foreach (var group in groups)
                {
                    var request = group[0];
                    if (group.Count != 1 || request.Choice != null) continue;
                    var review = _library.ReviewRegistered(request.SourceId, request.SourcePixelsFingerprint,
                        request.SourceWidth, request.SourceHeight, request.Fingerprint);
                    if (review?.State == PsdRegisteredImageState.Blocked ||
                        review?.State == PsdRegisteredImageState.SourceChanged && !_library.TryGetReviewAction(review, out _))
                        unresolved.Add($"「{request.Node.Name}」（ID {request.Node.Id}）：{review.Message}");
                }
                if (unresolved.Count > 0)
                    throw new InvalidOperationException("已有图片需要复核；未写入新图片：\n" + string.Join("\n", unresolved));
            }
            _journal = new PsdImageJournal(_indexPath);
            foreach (var group in groups)
            {
                Checkpoint("准备图片资源：" + group[0].Name, 0.55f);
                var asset = _library.Resolve(group, _journal, prefabMigration);
                foreach (var request in group)
                    _assets.Add(request.Node.Id, new PsdImageAsset(asset.Sprite, asset.AssetPath, asset.ResourceName,
                        request.RenderSliced ?? request.Result.IsSliced, asset.Border));
            }
            Checkpoint("图片资源准备完成", 0.95f);
            Summary = $"图片 {nodes.Length} 项；新建 {_library.Created} 项，复用 {_library.Reused} 项，提升公共资源 {_library.Promoted} 项。";
            if (_library.Relocated > 0) Summary += $" 随根节点迁移独立图片 {_library.Relocated} 项。";
            if (_solidFills.Count > 0) Summary += "\n" + SolidFillsSummary();
            if (_diagnostics.Count > 0) Summary += "\n" + string.Join("\n", _diagnostics.Distinct());
        }

        private string SolidFillsSummary()
        {
            int rounded = _solidFills.Values.Count(fill => fill.Rounded);
            return $"纯色 Image {_solidFills.Count} 项（不生成 PNG）。" +
                (rounded == 0 ? "" : $"其中 {rounded} 个圆角矩形已按本次确认简化为直角。");
        }

        public void Complete()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PsdImageExportSession));
            if (_complete) return;
            Checkpoint("提交图片资源索引", 0.99f);
            ValidateSource(true);
            if (_journal == null) { _complete = true; return; }
            if (IndexHash() != _initialIndexHash) throw new InvalidOperationException("图片索引已被外部修改，禁止覆盖提交。");
            _library.ValidateForCommit(_assets.Values);
            var pendingTransactions = new HashSet<string>(PsdImageRecovery.ListPending().Select(item => item.Id), StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(_index.TransactionId) && pendingTransactions.Contains(_index.TransactionId) &&
                !_index.CommittedTransactions.Contains(_index.TransactionId)) _index.CommittedTransactions.Add(_index.TransactionId);
            _index.CommittedTransactions.RemoveAll(id => !pendingTransactions.Contains(id));
            _index.TransactionId = _journal.Data.Id;
            if (!_index.CommittedTransactions.Contains(_journal.Data.Id)) _index.CommittedTransactions.Add(_journal.Data.Id);
            PsdImageExportFaults.Hit("索引提交前", _indexPath);
            // 故障回调和外部写入同样不能越过最后一次乐观并发核验。
            if (IndexHash() != _initialIndexHash) throw new InvalidOperationException("图片索引在提交前发生变化，禁止覆盖。");
            _library.ValidateForCommit(_assets.Values);
            PsdImageStorage.AtomicText(PsdImageStorage.FullPath(_indexPath), JsonUtility.ToJson(_index, true), () =>
            {
                PsdImageExportFaults.Hit("索引原子替换前", _indexPath);
                Checkpoint("原子提交图片索引", 0.99f);
                ValidateSource(true);
                if (IndexHash() != _initialIndexHash) throw new InvalidOperationException("图片索引在原子替换前发生变化，禁止覆盖。");
                _library.ValidateForCommit(_assets.Values);
            });
            _complete = true;
            _library.ReleasePixels();
            try
            {
                PsdImageExportFaults.Hit("索引已提交", _indexPath);
                _journal.Forget();
            }
            catch (Exception exception)
            {
                string diagnostic = "图片事务已提交，图片与索引已生效；恢复日志清理未完成，可在恢复入口重试：" + exception.Message;
                Summary += "\n" + diagnostic;
                Debug.LogWarning(diagnostic);
            }
        }

        private string IndexHash()
        {
            string path = PsdImageStorage.FullPath(_indexPath);
            return File.Exists(path) ? PsdImageStorage.FileHash(path) : "";
        }

        private FrozenSource FreezeSource(string guid)
        {
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("源 PSD 或 PNG 的 GUID 已失效，无法开始图片事务。");
            path = PsdImageStorage.AssetPath(path);
            if (_sources.TryGetValue(guid, out var existing)) return existing;
            var source = new FrozenSource
            {
                Guid = guid, Path = path, Signature = PsdImageStorage.Signature(path),
                ImportSignature = PsdImageStorage.ImportSignature(path)
            };
            if (string.IsNullOrEmpty(source.Signature)) throw new InvalidOperationException("源 PSD 或 PNG 文件不存在：" + path);
            var file = new FileInfo(PsdImageStorage.FullPath(path));
            source.Length = file.Length;
            source.WriteTicks = file.LastWriteTimeUtc.Ticks;
            _sources.Add(guid, source);
            return source;
        }

        private void FreezePngSource(Sprite original)
        {
            string path = AssetDatabase.GetAssetPath(original);
            if (string.IsNullOrEmpty(path)) path = AssetDatabase.GetAssetPath(original.texture);
            if (string.IsNullOrEmpty(path))
                throw new InvalidOperationException("Sprite 没有可冻结的 PNG 原文件，不能使用其压缩纹理代替。");
            PsdImageStorage.AssetPath(path);
            var source = FreezeSource(AssetDatabase.AssetPathToGUID(path));
            if (!string.Equals(source.Path, path, StringComparison.Ordinal))
                throw new InvalidOperationException("PNG 原文件在图片事务期间被移动，请重新生成导出计划。");
        }

        private static bool IsPsdSource(string path)
        {
            using var stream = File.OpenRead(PsdImageStorage.FullPath(path));
            return stream.ReadByte() == '8' && stream.ReadByte() == 'B' &&
                stream.ReadByte() == 'P' && stream.ReadByte() == 'S';
        }

        private void ValidateSource(bool full = false)
        {
            foreach (var source in _sources.Values)
            {
                var file = new FileInfo(PsdImageStorage.FullPath(source.Path));
                if (AssetDatabase.GUIDToAssetPath(source.Guid) != source.Path ||
                    AssetDatabase.AssetPathToGUID(source.Path) != source.Guid ||
                    !file.Exists || file.Length != source.Length || file.LastWriteTimeUtc.Ticks != source.WriteTicks ||
                    (full && (PsdImageStorage.Signature(source.Path) != source.Signature ||
                        PsdImageStorage.ImportSignature(source.Path) != source.ImportSignature)))
                    throw new InvalidOperationException("源 PSD 或 PNG 在图片事务期间被修改或移动，请重新生成导出计划。");
            }
        }

        private static InvalidOperationException PixelBudgetExceeded() => new InvalidOperationException(
            "图片像素预算超限：单图最多 64 MiB，批次保留像素最多 128 MiB。请按子树分批导出，或拆分超大图片。");

        private void Checkpoint(string message, float progress)
        {
            _progress = Math.Max(_progress, progress);
            ValidateSource();
            if (_isCurrent != null && !_isCurrent()) throw new OperationCanceledException("PSD 或图片配置已变化，图片导出已取消。");
            if (_cancel != null && _cancel(message, _progress)) throw new OperationCanceledException("图片导出已取消。");
            ValidateSource();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (!_complete && _journal != null)
                {
                    try
                    {
                        if (!_journal.Rollback(out string diagnostic))
                        { Summary += "\n" + diagnostic; Debug.LogWarning(diagnostic); }
                    }
                    catch (Exception exception)
                    {
                        Summary += "\n图片事务保留，需安全恢复：" + exception.Message;
                        Debug.LogWarning("图片事务保留，需通过图片事务恢复入口检查：" + exception.Message);
                    }
                }
            }
            finally
            {
                _library?.ReleasePixels();
                _indexLock?.Dispose(); _indexLock = null;
            }
        }
    }
}
