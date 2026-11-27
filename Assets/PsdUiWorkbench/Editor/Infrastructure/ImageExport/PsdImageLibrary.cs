using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    internal enum PsdRegisteredImageState { UseBorder, SourceChanged, Blocked }

    internal sealed class PsdRegisteredImageReview
    {
        internal int Id { get; }
        internal PsdRegisteredImageState State { get; }
        internal string Path { get; }
        internal string Message { get; }
        internal string Proof { get; }
        internal bool CanKeepBorder { get; }

        internal PsdRegisteredImageReview(int id, PsdRegisteredImageState state, string path, string message,
            string proof = "", bool canKeepBorder = true)
        { Id = id; State = state; Path = path; Message = message; Proof = proof; CanKeepBorder = canKeepBorder; }
    }

    internal sealed class PsdImageRequest
    {
        internal PsdPrefabNode Node;
        internal string Name;
        internal int SourceId;
        internal string Fingerprint;
        internal PsdImageNineSliceResult Result;
        internal PsdImageVisualReuse Choice;
        internal bool? RenderSliced;
        internal string SimpleSourceFingerprint;
        internal string SourcePixelsFingerprint;
        internal int SourceWidth, SourceHeight;
        internal PsdImagePixels VersionPixels;
        internal string GroupKey => Choice?.IsAsset == true
            ? "asset:" + Choice.SourceAssetGuid + ":" + Choice.SourceAssetFileId
            : "local:" + SourceId;
    }

    // 索引记录已确认源的受管产物；使用前重新核验实际像素、导入语义及所有权。
    internal sealed class PsdImageLibrary
    {
        private readonly PsdImageExportOptions _options;
        private readonly string _document;
        private readonly string _documentRoot;
        private readonly PsdImageLibraryIndex _index;
        private readonly string _indexPath;
        private readonly Action<string, float> _checkpoint;
        private readonly HashSet<int> _localReferenceSources;
        private readonly HashSet<string> _reservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private string _ownTransactionId;
        private long _decodedBytes;
        private long _retainedBytes;
        private readonly Dictionary<string, Candidate> _chosen = new Dictionary<string, Candidate>(StringComparer.OrdinalIgnoreCase);
        private readonly List<(string Path, string Guid, string Signature, string ImportSignature)> _versionSources =
            new List<(string, string, string, string)>();
        internal int Created { get; private set; }
        internal int Reused { get; private set; }
        internal int Promoted { get; private set; }
        internal int Relocated { get; private set; }

        private sealed class Candidate
        {
            internal string Path;
            internal string Guid;
            internal long FileId;
            internal Sprite Sprite;
            internal PsdImagePixels Pixels;
            internal PsdImageBorder Border;
            internal string Fingerprint;
            internal string Signature;
            internal string ImportSignature;
            internal bool Sliced;
        }

        internal PsdImageLibrary(PsdImageExportOptions options, string document, string documentRoot,
            PsdImageLibraryIndex index, Action<string, float> checkpoint)
        {
            _options = options; _document = document; _documentRoot = documentRoot; _index = index; _checkpoint = checkpoint;
            _indexPath = PsdImageStorage.AssetPath(options.ImageRoot + "/" + PsdImageStorage.IndexName);
            _localReferenceSources = new HashSet<int>(options.NodeSettings.Nodes.Values
                .Select(setting => setting.VisualReuse).Where(choice => choice != null && !choice.IsAsset)
                .Select(choice => choice.SourceId));
        }

        // 只读证据入口：成员关系、物理身份和签名缺一不可，不根据名称或像素猜测归属。
        internal static Sprite FindRegisteredSprite(PsdImageExportOptions options, string documentGuid, int layerId)
        {
            if (options == null || string.IsNullOrEmpty(documentGuid)) return null;
            try
            {
                options = options.Snapshot();
                string indexPath = PsdImageCommonCatalog.IndexPath(options);
                string indexSignature = PsdImageStorage.Signature(indexPath);
                var index = PsdImageStorage.LoadIndex(indexPath);
                var matches = index.Assets.Where(entry => entry.Sources.Any(source =>
                    source.Document == documentGuid && source.Layer == layerId)).ToArray();
                if (matches.Length != 1 || matches[0].Sources.Count(source =>
                    source.Document == documentGuid && source.Layer == layerId) != 1) return null;
                var entry = matches[0];
                if (string.IsNullOrEmpty(entry.Guid) || entry.FileId == 0 ||
                    index.Assets.Count(value => value.Guid == entry.Guid && value.FileId == entry.FileId) != 1 ||
                    index.Assets.Count(value => string.Equals(value.Path, entry.Path, StringComparison.OrdinalIgnoreCase)) != 1 ||
                    AssetDatabase.GUIDToAssetPath(entry.Guid) != entry.Path) return null;
                var library = new PsdImageLibrary(options, documentGuid, options.ImageRoot, index, null);
                if (!library.IsInScope(entry.Path)) return null;
                var candidate = library.ReadCandidate(entry.Path, null);
                if (!VerifiedEntry(entry, candidate) || indexSignature != PsdImageStorage.Signature(indexPath)) return null;
                return candidate.Sprite;
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException ||
                exception is ArgumentException || exception is InvalidOperationException || exception is UnityException)
            { return null; }
        }

        private static bool VerifiedEntry(PsdImageManagedEntry entry, Candidate candidate) =>
            entry != null && candidate != null && entry.Path == candidate.Path && entry.Guid == candidate.Guid &&
            entry.FileId == candidate.FileId && entry.Signature == candidate.Signature &&
            entry.ImportSignature == candidate.ImportSignature && entry.Fingerprint == candidate.Fingerprint &&
            entry.IsSliced == candidate.Sliced;

        internal void ValidateNames(IReadOnlyList<PsdImageRequest> requests)
        {
            var names = new Dictionary<string, PsdImageRequest>(StringComparer.OrdinalIgnoreCase);
            foreach (var request in requests)
            {
                if (request.Choice?.IsAsset == true) continue;
                if (names.TryGetValue(request.Name, out var first) && first.GroupKey != request.GroupKey)
                {
                    throw new InvalidOperationException("同名图片属于未经确认的不同独立源：" + request.Name + "；节点 " +
                        first.Node.Name + "（ID " + first.Node.Id + "）与 " + request.Node.Name + "（ID " +
                        request.Node.Id + "）；" + DescribeDifference(first.Result, request.Result) +
                        "。请打开图片复核确认共用，或使用不同资源名；不会自动合并或覆盖。");
                }
                names[request.Name] = request;
                _reservedNames.Add(request.Name);
            }
        }

        internal void RetainDecodedPixels(long bytes) { _decodedBytes = bytes; _retainedBytes = bytes; }

        private Candidate ResolveConfirmedAsset(IReadOnlyList<PsdImageRequest> requests, out PsdImageManagedEntry entry)
        {
            var first = requests[0].Choice;
            string path = AssetDatabase.GUIDToAssetPath(first.SourceAssetGuid);
            if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("已确认的公共图片 GUID 已失效，请重新复核。");
            path = PsdImageStorage.AssetPath(path);
            entry = _index.Assets.SingleOrDefault(value =>
                value.Guid == first.SourceAssetGuid && value.FileId == first.SourceAssetFileId);
            bool isPublic = PsdImageCommonCatalog.IsPublicPath(_options, path);
            if (!isPublic && (entry == null || string.IsNullOrEmpty(entry.CanonicalSourceDocument) ||
                entry.CanonicalSourceDocument == _document || !PsdImageStorage.IsInside(path, _options.ImageRoot)))
                throw new InvalidOperationException("已确认图片不在允许的公共目录或已提交受管索引内：" + path);
            var candidate = ReadCandidate(path, null);
            if (candidate == null || candidate.Guid != first.SourceAssetGuid || candidate.FileId != first.SourceAssetFileId)
                throw new InvalidOperationException("已确认的公共 Sprite 身份或导入语义已变化，请重新复核：" + path);
            if (!isPublic && (entry.Path != path || entry.Signature != candidate.Signature ||
                entry.ImportSignature != candidate.ImportSignature || entry.Fingerprint != candidate.Fingerprint))
                throw new InvalidOperationException("其他文档的受管图片已变化，不能沿用旧索引确认：" + path);
            foreach (var request in requests)
            {
                var choice = request.Choice;
                if (choice.SourceAssetGuid != candidate.Guid || choice.SourceAssetFileId != candidate.FileId ||
                    choice.SourceFingerprint != candidate.Fingerprint ||
                    choice.SourceSignature != candidate.Signature + "|" + candidate.ImportSignature ||
                    choice.TargetFingerprint != request.Fingerprint)
                    throw new InvalidOperationException("公共图片复用确认已失效：源、目标或导入设置已变化，请重新复核：" + path);
                if (choice.IsSlicedReuse)
                {
                    PsdImageVisualReuseResolver.ValidateSliced(candidate.Pixels, candidate.Border, choice.ReuseBorder,
                        (int)Math.Ceiling(request.Node.Bounds.Width), (int)Math.Ceiling(request.Node.Bounds.Height));
                    if (!candidate.Border.Equals(choice.ReuseBorder))
                        throw new InvalidOperationException("公共图片尚未启用所选 Border；请先执行独立的公共 Border 升级。");
                    request.RenderSliced = true;
                }
                else
                {
                    if (candidate.Pixels.Width != request.Result.Pixels.Width ||
                        candidate.Pixels.Height != request.Result.Pixels.Height ||
                        (request.Result.IsSliced && !candidate.Border.Equals(request.Result.Border)))
                        throw new InvalidOperationException("已确认公共图片的尺寸或九宫格渲染契约不兼容：" + path);
                    request.RenderSliced = request.Result.IsSliced;
                }
                // 这是先前人工批准的替换，不重新要求目标与源像素相等。
                request.Result = new PsdImageNineSliceResult(candidate.Pixels, candidate.Border, candidate.Sliced, "",
                    request.Result.OriginalPixelCount);
                request.Fingerprint = candidate.Fingerprint;
            }
            if (entry == null)
            {
                entry = Entry(candidate, Path.GetFileNameWithoutExtension(path), false, isPublic);
                _index.Assets.Add(entry);
            }
            return candidate;
        }

        internal PsdImageAsset EnableCommonBorder(PsdImageVisualReuse choice, PsdImageJournal journal)
        {
            _ownTransactionId = journal.Data.Id;
            if (choice == null || !choice.IsAsset || !choice.IsSlicedReuse)
                throw new InvalidOperationException("公共 Border 升级需要已确认的 Sprite 九宫格候选。");
            string path = AssetDatabase.GUIDToAssetPath(choice.SourceAssetGuid);
            if (string.IsNullOrEmpty(path) || !PsdImageStorage.IsInside(path, _options.CommonRoot) ||
                PsdImageCommonCatalog.IsReadOnlyPath(_options, path))
                throw new InvalidOperationException("仅允许显式升级可写 Common 内的受管图片。");
            var entry = _index.Assets.SingleOrDefault(value =>
                value.Guid == choice.SourceAssetGuid && value.FileId == choice.SourceAssetFileId);
            var before = ReadCandidate(path, null);
            if (entry == null || before == null || !IsOwned(entry, before) || !PsdImageCommonCatalog.IsWritableAsset(before.Path) ||
                before.Guid != choice.SourceAssetGuid || before.FileId != choice.SourceAssetFileId ||
                before.Fingerprint != choice.SourceFingerprint ||
                choice.SourceSignature != before.Signature + "|" + before.ImportSignature)
                throw new InvalidOperationException("公共图片未受管或已变化，不能升级 Border：" + path);
            if (!before.Border.IsZero)
                throw new InvalidOperationException("公共 Sprite 已有 Border，不能覆盖已发布的九宫格契约。");
            PsdImageVisualReuseResolver.ValidateSliced(before.Pixels, before.Border, choice.ReuseBorder,
                before.Pixels.Width, before.Pixels.Height);
            _checkpoint("准备显式公共 Border 升级", 0.35f);
            var operation = journal.BeforeBorder(path, before.Sprite);
            PsdImageExportFaults.Hit("公共 Border 修改前", path);
            if (!IsOwned(entry, before) || !SamePhysical(before, ReadCandidate(path, null)))
                throw new InvalidOperationException("公共 Border 修改边界处图片已变化：" + path);
            PsdImageImport.ConfigureBorder(path, before.Pixels, choice.ReuseBorder, () =>
            {
                _checkpoint("核验公共 Border 写入边界", 0.65f);
                if (!PsdImageCommonCatalog.IsWritableAsset(path) || !IsOwned(entry, before))
                    throw new InvalidOperationException("公共 Border 写入前图片或导入器已变化：" + path);
            }, expected => journal.ExpectBorder(operation, expected), () =>
            {
                if (PsdImageStorage.FileHash(PsdImageStorage.FullPath(path)) != operation.PixelFileHash ||
                    AssetDatabase.AssetPathToGUID(path) != before.Guid)
                    throw new IOException("Border 导入期间 PNG 或 GUID 已变化，保留供安全恢复：" + path);
                journal.Stamp(operation);
            });
            var after = ReadCandidate(path, null);
            if (after == null || before.Guid != after.Guid || before.FileId != after.FileId ||
                !PsdImageImport.Equal(before.Pixels, after.Pixels) || !after.Border.Equals(choice.ReuseBorder))
                throw new IOException("Border 升级改变了 PNG、GUID 或 fileID，已停止提交：" + path);
            entry.CanonicalSimpleFingerprint = before.Fingerprint;
            RefreshEntry(entry, after);
            _chosen[Identity(after)] = after;
            _retainedBytes = after.Pixels.Rgba.LongLength;
            PsdImageExportFaults.Hit("公共 Border 已修改", path);
            _checkpoint("公共 Border 升级待提交", 0.95f);
            return new PsdImageAsset(after.Sprite, path, entry.Name, true, after.Border);
        }

        // 只处理本 PSD 的独立产物；公共图、显式复用和迁移继续走原有的严格规则。
        private bool IsRegisteredIndependent(PsdImageManagedEntry entry, int id) =>
            !entry.Superseded && !entry.Common && entry.CanonicalSourceDocument == _document && entry.CanonicalSourceId == id &&
            IsInScope(entry.Path) && !PsdImageCommonCatalog.IsPublicPath(_options, entry.Path) &&
            entry.Sources.Count == 1 && entry.Sources[0].Document == _document && entry.Sources[0].Layer == id;

        internal bool HasRegisteredIndependent(int id) => _index.Assets.Any(entry => IsRegisteredIndependent(entry, id));

        internal PsdRegisteredImageReview ReviewRegistered(int id, string sourcePixels, int width, int height, string outputFingerprint = null) =>
            InspectRegistered(id, sourcePixels, width, height, outputFingerprint, out _, out _, out _);

        private PsdRegisteredImageReview InspectRegistered(int id, string sourcePixels, int width, int height, string outputFingerprint,
            out PsdImageManagedEntry entry, out Candidate candidate, out string publishedPixels)
        {
            entry = null; candidate = null; publishedPixels = "";
            if (string.IsNullOrEmpty(sourcePixels)) return null;
            var entries = _index.Assets.Where(item => IsRegisteredIndependent(item, id)).Take(2).ToArray();
            if (entries.Length == 0) return null;
            entry = entries[0];
            string path = entry.Path;
            PsdRegisteredImageReview Block(string reason) =>
                new PsdRegisteredImageReview(id, PsdRegisteredImageState.Blocked, path, reason);
            if (entries.Length != 1 || string.IsNullOrEmpty(entry.Guid) || entry.FileId == 0 ||
                _index.Assets.Count(item => item.Guid == entries[0].Guid && item.FileId == entries[0].FileId) != 1 ||
                _index.Assets.Count(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)) != 1)
                return Block("已有图片的归属或 Sprite 身份不唯一，不能自动复用。");
            string currentPath = AssetDatabase.GUIDToAssetPath(entry.Guid);
            if (currentPath != path)
            {
                if (!TargetOccupied(path) && (string.IsNullOrEmpty(currentPath) || IsInScope(currentPath))) return null;
                return Block("目标路径或 Sprite GUID 已变化，原文件未改动。");
            }
            string signature = PsdImageStorage.Signature(path);
            string pngProof = (entry.Signature ?? "").Split(':')[0];
            if (string.IsNullOrEmpty(pngProof) || signature.Split(':')[0] != pngProof)
                return Block("已有 PNG 文件已被外部改写；这不是 PSD 源图更新。");
            candidate = ReadCandidate(path, null);
            if (candidate == null || candidate.Guid != entry.Guid || candidate.FileId != entry.FileId)
                return Block("已有图片不是兼容的完整 Single Sprite，或 Sprite fileID 已变化。");
            if (!BorderFits(candidate.Border, candidate.Pixels.Width, candidate.Pixels.Height))
                return Block("已有 Sprite 的九宫格边界无效。");
            // 旧普通图的原指纹不含 Border；只有经核实保留完整原图的记录才能补写基线。
            publishedPixels = !string.IsNullOrEmpty(entry.SourcePixelsFingerprint) ? entry.SourcePixelsFingerprint :
                !entry.IsSliced ? entry.Fingerprint : entry.CanonicalSimpleFingerprint;
            if (string.IsNullOrEmpty(publishedPixels) && sourcePixels == PsdImageFingerprint.ComputeSourcePixels(candidate.Pixels))
                publishedPixels = sourcePixels;
            // 历史压缩产物匹配时，只以本次成功导出的原图建立基线，不反推之前重复区域长度。
            if (string.IsNullOrEmpty(publishedPixels))
            {
                if (string.IsNullOrEmpty(outputFingerprint) || outputFingerprint != entry.Fingerprint)
                    return Block("旧九宫格没有 PSD 原图基线，且无法核实当前导出与历史产物一致。请检查旧九宫格设置与原稿。");
                publishedPixels = sourcePixels;
            }
            bool borderCustomized = entry.PreferExistingBorder || candidate.Fingerprint != entry.Fingerprint;
            if (sourcePixels == publishedPixels || sourcePixels == entry.KeptForSourcePixelsFingerprint)
                return borderCustomized || sourcePixels != publishedPixels || !string.IsNullOrEmpty(entry.KeptForSourcePixelsFingerprint)
                    ? new PsdRegisteredImageReview(id, PsdRegisteredImageState.UseBorder, path,
                        sourcePixels != publishedPixels ? "已确认继续使用现有图片。" :
                        $"沿用现有 Sprite 边界：{candidate.Border}。")
                    : null;
            string proof = _document + "|" + id + "|" + sourcePixels + "|" + publishedPixels + "|" + entry.Guid + "|" +
                entry.FileId + "|" + path + "|" + candidate.Signature + "|" + candidate.ImportSignature;
            return new PsdRegisteredImageReview(id, PsdRegisteredImageState.SourceChanged, path,
                "PSD 源图像素或尺寸已变化。请选择保留现有图，或生成新版（不覆盖）。",
                proof, BorderFits(candidate.Border, width, height));
        }

        internal static bool BorderFits(PsdImageBorder border, int width, int height) =>
            width > 0 && height > 0 && border.Left >= 0 && border.Right >= 0 && border.Bottom >= 0 && border.Top >= 0 &&
            (long)border.Left + border.Right < width && (long)border.Bottom + border.Top < height;

        internal bool MayUseRegisteredBorder(int id, PsdImagePixels pixels) =>
            !_localReferenceSources.Contains(id) && ReviewRegistered(id, PsdImageFingerprint.ComputeSourcePixels(pixels),
                pixels.Width, pixels.Height) != null;

        internal bool TryGetReviewAction(PsdRegisteredImageReview review, out PsdRegisteredImageAction action)
        {
            action = default;
            if (review.State != PsdRegisteredImageState.SourceChanged || _options.RegisteredImageChoices == null ||
                !_options.RegisteredImageChoices.TryGetValue(review.Id, out var choice) ||
                choice == null || choice.Proof != review.Proof ||
                (choice.Action != PsdRegisteredImageAction.KeepExisting && choice.Action != PsdRegisteredImageAction.PublishNew))
                return false;
            action = choice.Action;
            return true;
        }

        private static bool TargetOccupied(string path)
        {
            string full = PsdImageStorage.FullPath(path);
            return File.Exists(full) || File.Exists(full + ".meta") || Directory.Exists(full) || Directory.Exists(full + ".meta");
        }

        private string NextVersionName(string name)
        {
            for (int version = 2; version <= 999; version++)
            {
                string next = name + "_v" + version.ToString(System.Globalization.CultureInfo.InvariantCulture);
                string path = _documentRoot + "/" + next + ".png";
                if (!_reservedNames.Contains(next) && !TargetOccupied(path) &&
                    !_index.Assets.Any(item => string.Equals(item.Path, path, StringComparison.OrdinalIgnoreCase)))
                {
                    _reservedNames.Add(next);
                    return next;
                }
            }
            throw new InvalidOperationException("图片历史版本过多，请指定新的资源名：" + name);
        }

        private Candidate FindManaged(PsdImageRequest request, out PsdImageManagedEntry entry)
        {
            entry = null;
            foreach (var managed in _index.Assets)
            {
                if (managed.Superseded) continue;
                string path = string.IsNullOrEmpty(managed.Guid) ? managed.Path : AssetDatabase.GUIDToAssetPath(managed.Guid);
                if (!IsInScope(path) || !BelongsToSource(managed, request)) continue;
                if (managed.Fingerprint != request.Fingerprint && managed.CanonicalSimpleFingerprint != request.Fingerprint)
                {
                    if (!string.IsNullOrEmpty(request.SimpleSourceFingerprint) &&
                        managed.Fingerprint == request.SimpleSourceFingerprint)
                        throw new InvalidOperationException("已发布源图尚未启用所选 Border；普通导出不会改动或复制它，请先在 Common 中显式升级 Border。");
                    continue;
                }
                var candidate = ReadCandidate(path, managed.IsSliced);
                if (candidate == null || !MatchesManaged(candidate, managed, request)) continue;
                entry = managed;
                return candidate;
            }
            return null;
        }

        private bool BelongsToSource(PsdImageManagedEntry entry, PsdImageRequest request)
        {
            if (entry == null || entry.Superseded) return false;
            if (!string.IsNullOrEmpty(entry.CanonicalSourceDocument))
                return entry.CanonicalSourceDocument == _document && entry.CanonicalSourceId == request.SourceId;
            // 旧索引不能仅凭消费者当前独立状态推断归属，只接受仍有明确确认且来源未变的关系。
            return entry.Sources.Any(source =>
            {
                var choice = _options.NodeSettings.Get(source.Layer).VisualReuse;
                return source.Document == _document && choice != null && !choice.IsAsset && choice.SourceId == request.SourceId &&
                    choice.SourceFingerprint == request.Fingerprint;
            }) && entry.Sources.All(source => source.Document == _document &&
                _options.NodeSettings.Get(source.Layer).VisualReuse?.IsAsset != true &&
                (_options.NodeSettings.Get(source.Layer).VisualReuse?.SourceId ?? source.Layer) == request.SourceId);
        }

        private string DocumentMoveTarget(PsdImageManagedEntry entry, string currentPath)
        {
            if (entry == null || !entry.Owned || entry.Common || entry.Superseded || entry.PreferExistingBorder ||
                !string.IsNullOrEmpty(entry.KeptForSourcePixelsFingerprint) || !string.IsNullOrWhiteSpace(_options.DocumentFolder) ||
                entry.CanonicalSourceDocument != _document || _localReferenceSources.Contains(entry.CanonicalSourceId) ||
                entry.Sources.Count != 1 || entry.Sources[0].Document != _document ||
                entry.Sources[0].Layer != entry.CanonicalSourceId ||
                !string.Equals(entry.Path, currentPath, StringComparison.Ordinal) ||
                !PsdImageStorage.IsInside(currentPath, _options.ImageRoot) ||
                PsdImageCommonCatalog.IsPublicPath(_options, currentPath) ||
                !PsdImageNameRules.Validate(entry.Name, out _) || Path.GetFileName(currentPath) != entry.Name + ".png")
                return null;
            // 只处理导出器生成的「图片根目录 / 界面名 / PNG」布局，不接管手工嵌套目录。
            string parent = currentPath.Substring(0, currentPath.LastIndexOf('/'));
            int separator = parent.LastIndexOf('/');
            if (separator < 0 || !string.Equals(parent.Substring(0, separator), _options.ImageRoot, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(parent, _documentRoot, StringComparison.OrdinalIgnoreCase)) return null;
            string target = _documentRoot + "/" + entry.Name + ".png";
            return PsdImageCommonCatalog.IsPublicPath(_options, target) ? null : PsdImageStorage.AssetPath(target);
        }

        internal IReadOnlyList<(string From, string To)> PreviewDocumentMoves(IReadOnlyDictionary<int, PsdPrefabNode> nodes,
            Func<PsdPrefabNode, string> fingerprint)
        {
            var moves = new List<(string From, string To)>();
            foreach (var entries in _index.Assets.Where(entry => nodes.ContainsKey(entry.CanonicalSourceId) &&
                entry.CanonicalSourceDocument == _document).GroupBy(entry => entry.CanonicalSourceId))
            {
                int id = entries.Key;
                if (_options.NodeSettings.Get(id).VisualReuse != null ||
                    !entries.Any(entry => DocumentMoveTarget(entry, entry.Path) != null)) continue;
                string expected = fingerprint(nodes[id]);
                // 先匹配规范源与本次输出，再遵循导出的索引查找顺序。
                foreach (var entry in entries.Where(entry => entry.Fingerprint == expected ||
                    entry.CanonicalSimpleFingerprint == expected))
                {
                    if (string.IsNullOrEmpty(entry.Guid)) continue;
                    string current = AssetDatabase.GUIDToAssetPath(entry.Guid);
                    if (!IsInScope(current)) continue;
                    var sprite = AssetDatabase.LoadAssetAtPath<Sprite>(current);
                    if (sprite == null || !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string guid, out long fileId) ||
                        guid != entry.Guid || fileId != entry.FileId ||
                        PsdImageStorage.Signature(current) != entry.Signature ||
                        PsdImageStorage.ImportSignature(current) != entry.ImportSignature) continue;
                    string target = DocumentMoveTarget(entry, current);
                    if (target != null && PsdImageCommonCatalog.IsWritableAsset(current))
                    {
                        ValidateDocumentMoveDestination(target);
                        moves.Add((current, target));
                    }
                    break;
                }
            }
            if (moves.Select(move => move.To).Distinct(StringComparer.OrdinalIgnoreCase).Count() != moves.Count)
                throw new InvalidOperationException("多张受管图片将迁移到同一目标，不能覆盖，请先调整图片目录或资源。");
            return moves;
        }

        private static void ValidateDocumentMoveDestination(string path)
        {
            string full = PsdImageStorage.FullPath(path);
            string meta = PsdImageStorage.FullPath(path + ".meta");
            if (File.Exists(full) || Directory.Exists(full) || File.Exists(meta) || Directory.Exists(meta) ||
                !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets)))
                throw new InvalidOperationException("图片目录跟随失败，目标已占用，不会覆盖：" + path);
        }

        private Candidate MoveManaged(PsdImageManagedEntry entry, Candidate candidate, string target,
            PsdImageJournal journal, bool promote)
        {
            if (!promote) ValidateDocumentMoveDestination(target);
            string folder = target.Substring(0, target.LastIndexOf('/'));
            PsdImageStorage.EnsureFolder(folder);
            _checkpoint(promote ? "提升受管公共图片" : "迁移当前界面的独立图片", 0.65f);
            string originalPath = candidate.Path;
            if (!IsOwned(entry, candidate)) throw new InvalidOperationException("受管图片已外部变化，不能移动：" + originalPath);
            var operation = journal.BeforeMove(originalPath, target);
            PsdImageExportFaults.Hit("图片移动前", originalPath);
            _checkpoint("核验受管图片移动边界", 0.66f);
            if (!IsOwned(entry, candidate) || !PsdImageCommonCatalog.IsWritableAsset(originalPath))
                throw new InvalidOperationException("移动边界处受管图片已外部变化，已停止移动：" + originalPath);
            if (!promote) ValidateDocumentMoveDestination(target);
            string error = AssetDatabase.MoveAsset(originalPath, target);
            if (!string.IsNullOrEmpty(error)) throw new IOException("移动受管图片失败：" + error);
            var moved = ReadCandidate(target, null);
            if (moved == null || !SamePhysical(candidate, moved) ||
                File.Exists(PsdImageStorage.FullPath(originalPath)) ||
                File.Exists(PsdImageStorage.FullPath(originalPath) + ".meta"))
                throw new IOException("移动后图片物理身份、像素或元数据不一致：" + target);
            journal.Stamp(operation);
            PsdImageExportFaults.Hit("图片已移动", target);
            return moved;
        }

        internal PsdImageAsset Resolve(IReadOnlyList<PsdImageRequest> requests, PsdImageJournal journal, bool prefabMigration = false)
        {
            PsdImageManagedEntry replaced = null;
            var request = requests[0];
            _ownTransactionId = journal.Data.Id;
            var explicitChoices = requests.Where(item => item.Choice?.IsAsset == true).ToArray();
            Candidate candidate;
            PsdImageManagedEntry entry;
            bool foreignConfirmed = explicitChoices.Length > 0;
            if (foreignConfirmed)
            {
                candidate = ResolveConfirmedAsset(explicitChoices, out entry);
            }
            else
            {
                candidate = null; entry = null;
                if (!prefabMigration && requests.Count == 1 && request.Choice == null)
                {
                    var review = InspectRegistered(request.SourceId, request.SourcePixelsFingerprint, request.SourceWidth,
                        request.SourceHeight, request.Fingerprint, out var registered, out var existing, out string published);
                    if (review?.State == PsdRegisteredImageState.Blocked)
                        throw new InvalidOperationException(review.Message + " " + review.Path);
                    if (review?.State == PsdRegisteredImageState.SourceChanged && !TryGetReviewAction(review, out _))
                        throw new InvalidOperationException($"图层「{request.Node.Name}」（ID {request.Node.Id}）：{review.Message}");
                    if (review?.State == PsdRegisteredImageState.SourceChanged &&
                        TryGetReviewAction(review, out var action) && action == PsdRegisteredImageAction.PublishNew)
                    {
                        replaced = registered;
                        _versionSources.Add((existing.Path, existing.Guid, existing.Signature, existing.ImportSignature));
                        request.Name = NextVersionName(request.Name);
                        var pixels = request.VersionPixels ?? throw new InvalidOperationException("未核实新版的源像素。");
                        var border = review.CanKeepBorder ? existing.Border : default;
                        request.Result = new PsdImageNineSliceResult(pixels, border, !border.IsZero, "", (long)pixels.Width * pixels.Height);
                        request.Fingerprint = PsdImageFingerprint.Compute(pixels, border, !border.IsZero);
                        request.RenderSliced = !border.IsZero;
                    }
                    else if (review != null)
                    {
                        candidate = existing; entry = registered;
                        entry.PreferExistingBorder |= candidate.Fingerprint != entry.Fingerprint;
                        entry.SourcePixelsFingerprint = published;
                        entry.KeptForSourcePixelsFingerprint = request.SourcePixelsFingerprint == published ? "" : request.SourcePixelsFingerprint;
                        request.RenderSliced = existing.Sliced;
                    }
                }
                if (candidate == null && replaced == null) candidate = FindManaged(request, out entry);
            }
            bool common = _options.Deduplicate && requests.Count > 1;
            if (candidate != null)
            {
                if (prefabMigration && (!VerifiedEntry(entry, candidate) ||
                    _index.Assets.Count(value => value.Guid == candidate.Guid && value.FileId == candidate.FileId) != 1 ||
                    _index.Assets.Count(value => string.Equals(value.Path, candidate.Path, StringComparison.OrdinalIgnoreCase)) != 1))
                    throw new InvalidOperationException("迁移复用图片的索引证据不唯一或已失效：" + candidate.Path);
                Reused++;
                bool owned = entry != null && IsOwned(entry, candidate);
                if (!prefabMigration && owned && PsdImageCommonCatalog.IsWritableAsset(candidate.Path) && !entry.Common && _options.PromoteManagedResources &&
                    (common || (foreignConfirmed && entry.CanonicalSourceDocument != _document)) &&
                    !PsdImageCommonCatalog.IsPublicPath(_options, candidate.Path) &&
                    !PsdImageCommonCatalog.IsReadOnlyPath(_options, _options.CommonRoot + "/" + entry.Name + ".png"))
                {
                    string target = _options.CommonRoot + "/" + entry.Name + ".png";
                    if (!PsdImageNameRules.Validate(entry.Name, out _))
                        throw new InvalidOperationException("受管图片名称无效，不能改变规范名称或提升：" + entry.Name);
                    candidate = MoveManaged(entry, candidate, target, journal, promote: true);
                    entry.Common = true;
                    Promoted++;
                }
                else if (!prefabMigration && owned && !entry.PreferExistingBorder &&
                    string.IsNullOrEmpty(entry.KeptForSourcePixelsFingerprint) && requests.Count == 1 && request.Choice == null)
                {
                    string target = DocumentMoveTarget(entry, candidate.Path);
                    if (target != null && PsdImageCommonCatalog.IsWritableAsset(candidate.Path))
                    {
                        candidate = MoveManaged(entry, candidate, target, journal, promote: false);
                        Relocated++;
                    }
                }
                // 外部修改过的资源即便仍可只读复用，也永久放弃本次的移动所有权。
                entry.Owned = owned;
                RefreshEntry(entry, candidate);
            }
            else
            {
                string folder = common ? _options.CommonRoot : _documentRoot;
                string target = folder + "/" + request.Name + ".png";
                PsdImageStorage.AssetPath(target);
                if (TargetOccupied(target))
                {
                    // 未登记来源的文件不能通过字节相等取得复用授权，保留原文件并要求复核/改名。
                    entry = _index.Assets.FirstOrDefault(value => string.Equals(value.Path, target, StringComparison.OrdinalIgnoreCase));
                    if (!BelongsToSource(entry, request))
                        throw new InvalidOperationException("目标图片已存在，但不属于当前已确认的独立源；请复核或改名，禁止覆盖：" + target);
                    candidate = ReadCandidate(target, entry == null ? (bool?)null : entry.IsSliced);
                    if (candidate == null || !MatchesManaged(candidate, entry, request))
                        throw new InvalidOperationException("目标图片已存在且不兼容，禁止覆盖：" + target);
                    if (prefabMigration && (!VerifiedEntry(entry, candidate) ||
                        _index.Assets.Count(value => value.Guid == candidate.Guid && value.FileId == candidate.FileId) != 1 ||
                        _index.Assets.Count(value => string.Equals(value.Path, candidate.Path, StringComparison.OrdinalIgnoreCase)) != 1))
                        throw new InvalidOperationException("迁移复用图片的索引证据不唯一或已失效：" + target);
                    entry.Owned = IsOwned(entry, candidate);
                    RefreshEntry(entry, candidate);
                    Reused++;
                }
                else
                {
                    PsdImageStorage.EnsureFolder(folder);
                    byte[] png = PsdImageImport.Encode(request.Result.Pixels);
                    var operation = journal.BeforeCreate(target);
                    journal.ExpectFile(operation, png);
                    _checkpoint("写入独立 PNG 图片", 0.65f);
                    PsdImageExportFaults.Hit("图片写入前", target);
                    using (var stream = new FileStream(PsdImageStorage.FullPath(target), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        journal.MarkCreated(operation);
                        stream.Write(png, 0, png.Length); stream.Flush(true);
                    }
                    PsdImageExportFaults.Hit("图片已写入", target);
                    if (PsdImageStorage.Signature(target) != operation.Signature)
                        throw new IOException("新建 PNG 或元数据已外部变化，已停止导入：" + target);
                    PsdImageImport.ConfigureNew(target, request.Result, PsdImageStorage.Hash(png), () =>
                    {
                        journal.Stamp(operation);
                        PsdImageExportFaults.Hit("图片首次导入", target);
                        if (PsdImageStorage.Signature(target) != operation.Signature)
                            throw new IOException("初次导入后图片或元数据已外部变化，已停止配置：" + target);
                    });
                    if (PsdImageStorage.FileHash(PsdImageStorage.FullPath(target)) != PsdImageStorage.Hash(png))
                        throw new IOException("导入期间 PNG 被外部修改，已保留供安全恢复：" + target);
                    journal.Stamp(operation);
                    PsdImageExportFaults.Hit("图片已导入", target);
                    candidate = ReadCandidate(target, request.Result.IsSliced);
                    if (candidate == null || !Matches(candidate, request)) throw new IOException("导入后图片像素或设置不一致：" + target);
                    entry = Entry(candidate, request.Name, true, common);
                    entry.CanonicalSimpleFingerprint = request.SimpleSourceFingerprint ?? "";
                    if (replaced != null)
                    {
                        replaced.Superseded = true;
                        entry.PreferExistingBorder = true;
                    }
                    if (!prefabMigration && requests.Count == 1 && request.Choice == null)
                        entry.SourcePixelsFingerprint = request.SourcePixelsFingerprint;
                    _index.Assets.Add(entry); Created++;
                }
            }
            if (request.Choice?.IsAsset != true && string.IsNullOrEmpty(entry.CanonicalSourceDocument))
            {
                entry.CanonicalSourceDocument = _document;
                entry.CanonicalSourceId = request.SourceId;
            }
            if (!prefabMigration && requests.Count == 1 && request.Choice == null &&
                string.IsNullOrEmpty(entry.SourcePixelsFingerprint) &&
                (!entry.IsSliced && entry.Fingerprint == request.SourcePixelsFingerprint ||
                 entry.CanonicalSimpleFingerprint == request.SourcePixelsFingerprint || entry.Fingerprint == request.Fingerprint))
                entry.SourcePixelsFingerprint = request.SourcePixelsFingerprint;
            foreach (int id in requests.Select(item => item.Node.Id).Distinct())
            {
                foreach (var previous in _index.Assets.Where(value => value != entry))
                    previous.Sources.RemoveAll(source => source.Document == _document && source.Layer == id);
                if (!entry.Sources.Any(source => source.Document == _document && source.Layer == id))
                    entry.Sources.Add(new PsdImageSourceEntry { Document = _document, Layer = id });
            }
            PsdImageRecovery.EnsureCanReuse(candidate.Path, _indexPath, _ownTransactionId);
            if (_chosen.TryGetValue(Identity(candidate), out var frozen) && !SamePhysical(frozen, candidate))
                throw new InvalidOperationException("同一 Sprite 在图片事务期间变化，禁止重新接纳：" + candidate.Path);
            _chosen[Identity(candidate)] = candidate;
            _retainedBytes = checked(_decodedBytes + _chosen.Values.Sum(value => value.Pixels.Rgba.LongLength));
            // 不用目标近似图覆盖候选像素快照；提交必须再次核验用户实际批准的源图。
            return new PsdImageAsset(candidate.Sprite, candidate.Path, entry.Name,
                request.RenderSliced ?? request.Result.IsSliced, candidate.Border);
        }

        internal void ValidateForCommit(IEnumerable<PsdImageAsset> assets)
        {
            foreach (var previous in _versionSources)
            {
                PsdImageRecovery.EnsureCanReuse(previous.Path, _indexPath, _ownTransactionId);
                if (AssetDatabase.GUIDToAssetPath(previous.Guid) != previous.Path ||
                    PsdImageStorage.Signature(previous.Path) != previous.Signature ||
                    PsdImageStorage.ImportSignature(previous.Path) != previous.ImportSignature)
                    throw new InvalidOperationException("生成新版前确认的旧图片或导入设置已变化，请重新审核：" + previous.Path);
            }
            foreach (var asset in assets.GroupBy(value => value.AssetPath, StringComparer.OrdinalIgnoreCase).Select(group => group.First()))
            {
                PsdImageRecovery.EnsureCanReuse(asset.AssetPath, _indexPath, _ownTransactionId);
                if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset.Sprite, out string guid, out long fileId))
                    throw new InvalidOperationException("待提交图片 Sprite 已失效：" + asset.AssetPath);
                var entry = _index.Assets.SingleOrDefault(value => value.Guid == guid && value.FileId == fileId);
                if (entry == null || !string.Equals(entry.Path, asset.AssetPath, StringComparison.Ordinal) ||
                    AssetDatabase.GUIDToAssetPath(guid) != entry.Path ||
                    entry.Signature != PsdImageStorage.Signature(asset.AssetPath) ||
                    entry.ImportSignature != PsdImageStorage.ImportSignature(asset.AssetPath))
                    throw new InvalidOperationException("待提交图片或导入设置已外部变化，已停止提交：" + asset.AssetPath);
                var current = ReadCandidate(asset.AssetPath, null);
                if (current == null || current.Fingerprint != entry.Fingerprint || !current.Border.Equals(asset.Border) ||
                    !_chosen.TryGetValue(Identity(current), out var expected) || !SamePhysical(expected, current))
                    throw new InvalidOperationException("待提交图片的实际像素或标准导入语义已不兼容：" + asset.AssetPath);
            }
        }

        internal void ReleasePixels() => _chosen.Clear();

        private Candidate ReadCandidate(string path, bool? sliced)
        {
            PsdImageStorage.AssetPath(path);
            string signature = PsdImageStorage.Signature(path);
            if (string.IsNullOrEmpty(signature)) return null;
            PsdImageRecovery.EnsureCanReuse(path, _indexPath, _ownTransactionId);
            try
            {
                var source = PsdImageCommonCatalog.Read(path, _retainedBytes);
                if (source == null) return null;
                bool isSliced = !source.Border.IsZero;
                var result = new Candidate { Path = path, Guid = source.Guid, FileId = source.FileId,
                    Sprite = source.Sprite, Pixels = source.Pixels, Border = source.Border, Sliced = isSliced,
                    Signature = signature, ImportSignature = PsdImageStorage.ImportSignature(path),
                    Fingerprint = source.Fingerprint };
                if (signature != PsdImageStorage.Signature(path)) throw new IOException("核验期间图片被外部修改：" + path);
                return result;
            }
            catch (Exception exception) when (exception is IOException || exception is ArgumentException || exception is UnityException)
            { return null; }
        }

        private static bool Matches(Candidate candidate, PsdImageRequest request) => candidate.Fingerprint == request.Fingerprint &&
            candidate.Sliced == request.Result.IsSliced && candidate.Border.Equals(request.Result.Border) &&
            PsdImageImport.Equal(candidate.Pixels, request.Result.Pixels);

        private static string Identity(Candidate candidate) => candidate.Guid + ":" + candidate.FileId;

        private static bool SamePhysical(Candidate expected, Candidate actual) =>
            expected != null && actual != null && expected.Guid == actual.Guid && expected.FileId == actual.FileId &&
            expected.Signature == actual.Signature && expected.ImportSignature == actual.ImportSignature &&
            expected.Fingerprint == actual.Fingerprint && expected.Border.Equals(actual.Border) &&
            PsdImageImport.Equal(expected.Pixels, actual.Pixels);

        private static bool MatchesManaged(Candidate candidate, PsdImageManagedEntry entry, PsdImageRequest request)
        {
            if (Matches(candidate, request)) return true;
            return entry != null && !request.Result.IsSliced && !candidate.Border.IsZero &&
                entry.CanonicalSimpleFingerprint == request.Fingerprint &&
                PsdImageImport.Equal(candidate.Pixels, request.Result.Pixels) &&
                candidate.Guid == entry.Guid && candidate.FileId == entry.FileId &&
                candidate.Signature == entry.Signature && candidate.ImportSignature == entry.ImportSignature;
        }

        private static string DescribeDifference(PsdImageNineSliceResult left, PsdImageNineSliceResult right)
        {
            var differences = new List<string>();
            if (left.Pixels.Width != right.Pixels.Width || left.Pixels.Height != right.Pixels.Height)
                differences.Add("尺寸不同（" + left.Pixels.Width + "×" + left.Pixels.Height + " 与 " +
                    right.Pixels.Width + "×" + right.Pixels.Height + "）");
            else
            {
                int differing = 0, visible = 0;
                var a = left.Pixels.Rgba;
                var b = right.Pixels.Rgba;
                for (int offset = 0; offset < a.Length; offset += 4)
                {
                    if (a[offset] == b[offset] && a[offset + 1] == b[offset + 1] &&
                        a[offset + 2] == b[offset + 2] && a[offset + 3] == b[offset + 3]) continue;
                    differing++;
                    if (a[offset + 3] > 0 || b[offset + 3] > 0) visible++;
                }
                differences.Add(differing == 0 ? "像素相同" : "RGBA 像素不同（" + differing + "/" + a.Length / 4 +
                    "，其中可见区域 " + visible + "）");
            }
            if (!left.Border.Equals(right.Border))
                differences.Add("Border 不同（" + left.Border + " 与 " + right.Border + "）");
            if (left.IsSliced != right.IsSliced)
                differences.Add("渲染模式不同（" + (left.IsSliced ? "Sliced" : "Simple") + " 与 " +
                    (right.IsSliced ? "Sliced" : "Simple") + "）");
            return string.Join("；", differences);
        }

        private bool IsInScope(string path) => PsdImageStorage.IsInside(path, _options.ImageRoot) ||
            PsdImageStorage.IsInside(path, _options.CommonRoot) ||
            _options.ReadOnlyCommonRoots.Any(root => PsdImageStorage.IsInside(path, root));

        private bool IsOwned(PsdImageManagedEntry entry, Candidate candidate) => entry.Owned &&
            (PsdImageStorage.IsInside(candidate.Path, _options.ImageRoot) || PsdImageStorage.IsInside(candidate.Path, _options.CommonRoot)) &&
            !_options.ReadOnlyCommonRoots.Any(root => PsdImageStorage.IsInside(candidate.Path, root)) &&
            entry.Signature == PsdImageStorage.Signature(candidate.Path) && entry.ImportSignature == PsdImageStorage.ImportSignature(candidate.Path) &&
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(candidate.Sprite, out string guid, out long fileId) && guid == entry.Guid && fileId == entry.FileId;


        private PsdImageManagedEntry Entry(Candidate candidate, string name, bool owned, bool common)
        {
            var entry = new PsdImageManagedEntry { Path = candidate.Path, Name = name, Owned = owned,
                Common = common || PsdImageStorage.IsInside(candidate.Path, _options.CommonRoot) };
            RefreshEntry(entry, candidate); return entry;
        }

        private static void RefreshEntry(PsdImageManagedEntry entry, Candidate candidate)
        {
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(candidate.Sprite, out string guid, out long fileId))
                throw new IOException("无法取得图片 GUID 与 fileID：" + candidate.Path);
            entry.Guid = guid; entry.FileId = fileId; entry.Path = candidate.Path;
            entry.Fingerprint = candidate.Fingerprint; entry.Signature = candidate.Signature;
            entry.ImportSignature = candidate.ImportSignature; entry.IsSliced = candidate.Sliced;
        }
    }
}
