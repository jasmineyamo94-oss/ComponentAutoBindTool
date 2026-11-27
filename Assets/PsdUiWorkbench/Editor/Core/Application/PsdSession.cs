using System;
using System.Collections.Generic;
using System.Linq;

namespace PsdUiWorkbench.Core
{
    public interface IPsdDocumentSource
    {
        PsdLoadResult Load(string assetGuid);
    }
    public sealed class PsdLoadResult
    {
        public PsdDocumentSnapshot Document { get; }
        public string Diagnostic { get; }
        public PsdLoadResult(PsdDocumentSnapshot document, string diagnostic)
        {
            Document = document; Diagnostic = diagnostic;
        }
    }
    public sealed partial class PsdSession
    {
        private readonly IPsdVisibilityRepository _visibilityRepository;
        private readonly IPsdExportRepository _exportRepository;
        private readonly IPsdNodeNameRepository _nameRepository;
        private PsdNodeNameState _names = new PsdNodeNameState();
        private readonly IPsdNodeAnnotationRepository _annotationRepository;
        private PsdNodeAnnotationState _annotations = new PsdNodeAnnotationState();
        private bool _refreshing;
        private readonly HashSet<int> _excluded = new HashSet<int>();
        private readonly HashSet<int> _imagePlaceholders = new HashSet<int>();
        private readonly HashSet<int> _scrollLists = new HashSet<int>();
        private readonly HashSet<int> _exportable = new HashSet<int>();
        private readonly HashSet<int> _hidden = new HashSet<int>();
        private readonly HashSet<int> _controllable = new HashSet<int>();
        private readonly HashSet<int> _visible = new HashSet<int>();
        private IReadOnlyList<PsdNode> _visibleDrawNodes = new PsdNode[0];
        public PsdDocumentSnapshot Document { get; private set; }
        public int? SelectedId { get; private set; }
        public IReadOnlyList<int> SelectedIds { get; private set; } = new int[0];
        public int ExportableDrawNodeCount { get; private set; }
        public bool DocumentVisible { get; private set; } = true;
        public IReadOnlyList<PsdNode> VisibleDrawNodes => _visibleDrawNodes;
        public long ContextVersion { get; private set; }
        // 预览显隐不改变资产生成输入；保留 ContextVersion 给预览、AI 命名等现有消费者。
        internal long PrefabInputVersion { get; private set; }
        public long NamePinsVersion { get; private set; }
        // 只计入节点激活状态变化，不包括整份文档的显隐和导出范围。
        public long NodeActivationVersion { get; private set; }
        public event Action ContextChanged;

        public PsdSession(IPsdVisibilityRepository visibilityRepository = null, IPsdExportRepository exportRepository = null,
            IPsdNodeNameRepository nameRepository = null, IPsdNodeAnnotationRepository annotationRepository = null,
            IPsdPrefabReuseRepository prefabReuseRepository = null)
        {
            _visibilityRepository = visibilityRepository;
            _exportRepository = exportRepository ?? visibilityRepository as IPsdExportRepository;
            _nameRepository = nameRepository;
            _annotationRepository = annotationRepository;
            _prefabReuseRepository = prefabReuseRepository;
        }
        public PsdLoadResult Load(IPsdDocumentSource source, string assetGuid)
        {
            var result = source.Load(assetGuid);
            Refresh(result.Document);
            return result;
        }
        public void Refresh(PsdDocumentSnapshot raw, PsdWorkbenchStructureState structure = null)
        {
            var document = ResolveStructure(raw, structure);
            bool same = Document != null && document != null && Document.AssetGuid == document.AssetGuid;
            // 先读取完整批注快照；读取失败时，文档与已有批注都不切换。
            var annotations = document != null
                ? (_annotationRepository != null ? _annotationRepository.Load(document.AssetGuid) :
                    same ? _annotations : null) ?? new PsdNodeAnnotationState()
                : new PsdNodeAnnotationState();
            var prefabReuse = document != null
                ? (_prefabReuseRepository != null ? _prefabReuseRepository.Load(document.AssetGuid) :
                    same ? _prefabReuse : null) ?? new PsdPrefabReuseState()
                : new PsdPrefabReuseState();
            Document = document;
            _annotations = annotations;
            _prefabReuse = prefabReuse;
            SelectMany(same ? SelectedIds : null, same ? SelectedId : null);
            _controllable.Clear();
            if (document != null)
            {
                foreach (var node in document.DrawNodes)
                    for (PsdNode current = node; current != null; current = current.ParentId.HasValue ? document.Find(current.ParentId.Value) : null)
                        _controllable.Add(current.Id);
            }
            _refreshing = true;
            try
            {
                if (!same)
                {
                    RestoreVisibility();
                    RestoreNames();
                }
                else
                {
                    RebuildVisibility();
                    RebuildExportability();
                }
            }
            finally { _refreshing = false; }
            NotifyContextChanged();
        }
        public void RestoreVisibility()
        {
            var oldHidden = new HashSet<int>(_hidden);
            var oldExcluded = new HashSet<int>(_excluded);
            var oldPlaceholders = new HashSet<int>(_imagePlaceholders);
            var oldScrollLists = new HashSet<int>(_scrollLists);
            bool oldDocumentVisible = DocumentVisible;
            var state = Document != null ? _visibilityRepository?.Load(Document.AssetGuid) : null;
            _hidden.Clear();
            if (state != null) _hidden.UnionWith(state.HiddenLayerIds);
            DocumentVisible = state?.DocumentVisible ?? true;
            var export = Document != null ? _exportRepository?.LoadExport(Document.AssetGuid) : null;
            _excluded.Clear();
            if (export != null) _excluded.UnionWith(export.ExcludedLayerIds);
            _imagePlaceholders.Clear();
            if (export != null) _imagePlaceholders.UnionWith(export.ImagePlaceholderLayerIds);
            _scrollLists.Clear();
            if (export != null) _scrollLists.UnionWith(export.ScrollListLayerIds);
            RebuildExportability();
            RebuildVisibility();
            bool exportChanged = !oldExcluded.SetEquals(_excluded) || !oldPlaceholders.SetEquals(_imagePlaceholders) ||
                !oldScrollLists.SetEquals(_scrollLists);
            bool documentVisibilityChanged = oldDocumentVisible != DocumentVisible;
            if (exportChanged || documentVisibilityChanged || !oldHidden.SetEquals(_hidden))
                NotifyContextChanged(nodeActivationOnly: !exportChanged && !documentVisibilityChanged,
                    previewOnly: !exportChanged);
        }
        public PsdNodeNameState CaptureNames() => _names;
        public string GetDocumentRootName() => _names.RootName;
        public bool SetDocumentRootName(string name)
        {
            if (Document == null || !PsdNodeNaming.IsValidRoot(name)) return false;
            return PersistNames(new PsdNodeNameState(_names.Overrides,
                string.Equals(name, PsdNodeNameState.DefaultRootName, StringComparison.Ordinal) ? null : name,
                _names.Usages, _names.PinnedIds));
        }
        public string GetNodeName(int id)
        {
            var node = Document?.Find(id);
            return node != null ? _names.Resolve(node) : null;
        }
        public PsdNodeUsage GetNodeUsage(int id)
            => Document?.Find(id) != null ? _names.GetUsage(id) : null;
        public bool CanPinNodeName(int id)
        {
            var node = Document?.Find(id);
            if (node == null) return false;
            for (var current = node; current != null;
                current = current.ParentId.HasValue ? Document.Find(current.ParentId.Value) : null)
                if (_excluded.Contains(current.Id)) return false;
            return true;
        }
        public bool IsNodeNamePinned(int id)
            => CanPinNodeName(id) && _names.IsPinned(id);

        public bool SetNodesNamePinned(IEnumerable<int> ids, bool pinned)
        {
            if (Document == null || ids == null) return false;
            var targets = new HashSet<int>(ids);
            if (targets.Any(id => Document.Find(id) == null)) return false;
            var pins = new HashSet<int>(_names.PinnedIds);
            if (pinned) pins.UnionWith(targets.Where(CanPinNodeName));
            else pins.ExceptWith(targets);
            return PersistNames(new PsdNodeNameState(_names.Overrides, _names.RootNameOverride, _names.Usages, pins));
        }

        public bool SetNodeEdits(IReadOnlyDictionary<int, string> names, IReadOnlyDictionary<int, PsdNodeUsage> usages)
        {
            if (Document == null || names == null && usages == null) return false;
            // 旧接口仅兼容保存数据；新命名入口不再经过用途编辑逻辑。
            var named = _names;
            if (names != null && !PsdNodeNaming.TrySet(Document, _names, names, out named)) return false;
            return PsdNodeUsageEditing.TrySet(Document, named, usages, out var candidate) && PersistNames(candidate);
        }

        public bool SetNodesUsage(IEnumerable<int> ids, PsdNodeUsage usage)
        {
            if (ids == null) return false;
            return SetNodeEdits(null, ids.Distinct().ToDictionary(id => id, id => usage));
        }

        public bool ClearNodeUsages(IEnumerable<int> ids) => SetNodesUsage(ids, null);

        public bool SetNodeNames(IReadOnlyDictionary<int, string> names, bool pinAppliedNodes = false)
            => SetNodeNames(names, pinAppliedNodes, null);

        public bool SetNodeNames(IReadOnlyDictionary<int, string> names, bool pinAppliedNodes,
            Action<PsdNodeNameState> registerRelatedUndo)
        {
            // 新命名入口只校验名字，完整保留旧用途和消失节点的数据。
            if (!PsdNodeNaming.TrySet(Document, _names, names, out var candidate)) return false;
            if (pinAppliedNodes)
            {
                var pins = new HashSet<int>(candidate.PinnedIds);
                pins.UnionWith(names.Keys.Where(CanPinNodeName));
                candidate = new PsdNodeNameState(candidate.Overrides, candidate.RootNameOverride, candidate.Usages, pins);
            }
            return PersistNames(candidate, registerRelatedUndo);
        }
        public bool ResetNodeNames(IEnumerable<int> ids)
        {
            return PsdNodeNaming.TryReset(Document, _names, ids, out var candidate) && PersistNames(candidate);
        }
        public void RestoreNames()
        {
            var state = (Document != null ? _nameRepository?.Load(Document.AssetGuid) : null) ?? new PsdNodeNameState();
            if (_names.Equals(state)) return;
            PublishNames(state);
        }
        private bool PersistNames(PsdNodeNameState candidate, Action<PsdNodeNameState> registerRelatedUndo = null)
        {
            if (_names.Equals(candidate)) return false;
            // 外部存储是事务边界：保存成功前不公布任何部分名称、固定、用途或上下文变化。
            try
            {
                if (registerRelatedUndo != null && _nameRepository is IPsdNodeNameUndoRepository undoRepository)
                    undoRepository.SaveWithRelatedUndo(Document.AssetGuid, candidate, () => registerRelatedUndo(candidate));
                else
                    _nameRepository?.Save(Document.AssetGuid, candidate);
            }
            catch (Exception) { return false; }
            PublishNames(candidate);
            return true;
        }
        private void PublishNames(PsdNodeNameState state)
        {
            // 只有独立的固定变化才能供 AI 安全重定基准；文档刷新不属于这种事件。
            bool pinsOnly = _names.HasSameNamesAndUsages(state) && !_names.Equals(state);
            _names = state;
            if (pinsOnly && !_refreshing) NamePinsVersion++;
            NotifyContextChanged();
        }
        public PsdNodeAnnotationState CaptureAnnotations() => _annotations;
        public string GetNodeAnnotation(int id)
            => Document?.Find(id) != null ? _annotations.Get(id) : string.Empty;
        public bool SetNodeAnnotation(int id, string text)
        {
            if (Document?.Find(id) == null || !PsdNodeAnnotationState.TryNormalize(text, out string normalized))
                return false;
            var values = _annotations.Annotations.ToDictionary(pair => pair.Key, pair => pair.Value);
            if (normalized == null) values.Remove(id);
            else values[id] = normalized;
            var candidate = new PsdNodeAnnotationState(values);
            if (_annotations.Equals(candidate)) return false;
            // 保存成功前，内存快照、上下文版本和事件均保持原样。
            try { _annotationRepository?.Save(Document.AssetGuid, candidate); }
            catch (Exception) { return false; }
            _annotations = candidate;
            NotifyContextChanged();
            return true;
        }
        public void RestoreAnnotations()
        {
            var state = Document == null ? new PsdNodeAnnotationState() :
                (_annotationRepository != null ? _annotationRepository.Load(Document.AssetGuid) : _annotations)
                    ?? new PsdNodeAnnotationState();
            if (_annotations.Equals(state)) return;
            _annotations = state;
            NotifyContextChanged();
        }
        private void NotifyContextChanged(bool nodeActivationOnly = false, bool previewOnly = false)
        {
            if (_refreshing) return;
            if (nodeActivationOnly) NodeActivationVersion++;
            if (!previewOnly) PrefabInputVersion++;
            ContextVersion++;
            ContextChanged?.Invoke();
        }
        public bool CanToggle(int id) => _controllable.Contains(id);
        public bool IsNodeEnabled(int id) => !_hidden.Contains(id);
        public PsdVisibilityState CaptureVisibility() => new PsdVisibilityState(DocumentVisible, _hidden);
        public bool IsEffectivelyVisible(int id) => _visible.Contains(id);
        public bool IsHiddenByAncestor(int id)
        {
            if (!DocumentVisible) return true;
            var node = Document?.Find(id);
            for (var p = node?.ParentId; p.HasValue; p = Document.Find(p.Value).ParentId)
                if (_hidden.Contains(p.Value)) return true;
            return false;
        }
        public int? GetMergedAncestor(int id)
        {
            var node = Document?.Find(id);
            for (var p = node?.ParentId; p.HasValue; p = Document.Find(p.Value).ParentId)
            {
                var ancestor = Document.Find(p.Value);
                if (ancestor.Flatten && ancestor.IsImported && !string.IsNullOrEmpty(ancestor.SpriteId)) return p;
            }
            return null;
        }
        public void SetNodeVisible(int id, bool visible) => SetNodesVisible(new[] { id }, visible);
        public void SetNodesVisible(IEnumerable<int> ids, bool visible)
        {
            bool changed = false;
            foreach (int id in (ids ?? Enumerable.Empty<int>()).Distinct().Where(CanToggle))
                changed |= visible ? _hidden.Remove(id) : _hidden.Add(id);
            if (changed) PersistVisibility(nodeActivationOnly: true);
        }

        public bool CanToggleExport(int id) => _controllable.Contains(id);
        public bool IsNodeExportEnabled(int id) => !_excluded.Contains(id);
        public bool IsEffectivelyExported(int id) => _exportable.Contains(id);
        public PsdExportState CaptureExport() => new PsdExportState(_excluded, _imagePlaceholders, _scrollLists);
        public bool IsImagePlaceholder(int id) => _imagePlaceholders.Contains(id);
        public bool CanSetImagePlaceholder(int id) => IsEffectivelyExported(id) &&
            Document.Find(id) is { IsGroup: false } node && node.SourceKind != PsdLayerKind.Text &&
            node.IsImported && node.Bounds.IsValid && !string.IsNullOrEmpty(node.SpriteId) && !GetMergedAncestor(id).HasValue &&
            !CapturePrefabReuse().IsReplacedDescendant(Document, id);

        public void SetImagePlaceholders(IEnumerable<int> ids, bool placeholder)
        {
            var eligible = (ids ?? Enumerable.Empty<int>()).Distinct().Where(id =>
                placeholder ? CanSetImagePlaceholder(id) : _imagePlaceholders.Contains(id)).ToArray();
            var next = new HashSet<int>(_imagePlaceholders);
            if (placeholder) next.UnionWith(eligible);
            else next.ExceptWith(eligible);
            if (next.SetEquals(_imagePlaceholders)) return;
            _exportRepository?.SaveExport(Document.AssetGuid, new PsdExportState(_excluded, next, _scrollLists));
            _imagePlaceholders.Clear();
            _imagePlaceholders.UnionWith(next);
            NotifyContextChanged();
        }
        public bool IsScrollList(int id) => _scrollLists.Contains(id);
        public bool CanSetScrollList(int id)
        {
            var node = Document?.Find(id);
            if (id < 0 || node == null || !node.IsGroup || node.Flatten || !string.IsNullOrEmpty(node.SpriteId) ||
                RawDocument?.Find(id) is not { IsGroup: true, Flatten: false } || IsWorkbenchGroup(id) ||
                GetMergedAncestor(id).HasValue || _prefabReuse.References.ContainsKey(id) ||
                _prefabReuse.IsReplacedDescendant(Document, id)) return false;
            var export = CaptureExport();
            if (!export.Allows(Document, id)) return false;
            // 所有业务后代均被排除时不生成空分组；引用仍会恢复自己的完整定位容器。
            return Document.DrawNodes.Any(draw => export.Allows(Document, draw.Id) &&
                       PsdPrefabReuseRules.IsWithin(Document, draw.Id, id)) ||
                   _prefabReuse.References.Keys.Any(reference => export.Allows(Document, reference) &&
                       PsdPrefabReuseRules.IsWithin(Document, reference, id));
        }

        public void SetScrollLists(IEnumerable<int> ids, bool scrollList)
        {
            if (Document == null) return;
            var eligible = (ids ?? Enumerable.Empty<int>()).Distinct().Where(id =>
                scrollList ? CanSetScrollList(id) : _scrollLists.Contains(id));
            var next = new HashSet<int>(_scrollLists);
            if (scrollList) next.UnionWith(eligible);
            else next.ExceptWith(eligible);
            if (next.SetEquals(_scrollLists)) return;
            _exportRepository?.SaveExport(Document.AssetGuid, new PsdExportState(_excluded, _imagePlaceholders, next));
            _scrollLists.Clear();
            _scrollLists.UnionWith(next);
            NotifyContextChanged();
        }
        public int? GetExportExcludedAncestor(int id)
        {
            var node = Document?.Find(id);
            for (var parent = node?.ParentId; parent.HasValue; parent = Document.Find(parent.Value).ParentId)
                if (_excluded.Contains(parent.Value)) return parent;
            return null;
        }
        public void SetNodeExportable(int id, bool exportable) => SetNodesExportable(new[] { id }, exportable);
        public void SetNodesExportable(IEnumerable<int> ids, bool exportable)
        {
            bool changed = false;
            foreach (int id in (ids ?? Enumerable.Empty<int>()).Distinct().Where(CanToggleExport))
                changed |= exportable ? _excluded.Remove(id) : _excluded.Add(id);
            if (!changed) return;
            _exportRepository?.SaveExport(Document.AssetGuid, CaptureExport());
            RebuildExportability();
            NotifyContextChanged();
        }
        private void RebuildExportability()
        {
            _exportable.Clear();
            var state = CaptureExport();
            foreach (int id in _controllable)
                if (state.Allows(Document, id)) _exportable.Add(id);
            ExportableDrawNodeCount = Document?.DrawNodes.Count(n => _exportable.Contains(n.Id)) ?? 0;
        }
        public void SetDocumentVisible(bool visible)
        {
            if (Document == null || DocumentVisible == visible) return;
            DocumentVisible = visible;
            PersistVisibility();
        }
        public void ResetVisibility()
        {
            if (Document == null || (DocumentVisible && _hidden.Count == 0)) return;
            DocumentVisible = true;
            _hidden.Clear();
            PersistVisibility();
        }
        private void PersistVisibility(bool nodeActivationOnly = false)
        {
            _visibilityRepository?.Save(Document.AssetGuid, new PsdVisibilityState(DocumentVisible, _hidden));
            RebuildVisibility();
            NotifyContextChanged(nodeActivationOnly, previewOnly: true);
        }
        private void RebuildVisibility()
        {
            _visible.Clear();
            foreach (int id in _controllable)
                if (IsNodeEnabled(id) && !IsHiddenByAncestor(id)) _visible.Add(id);
            _visibleDrawNodes = Document == null ? new PsdNode[0] : Document.DrawNodes.Where(n => _visible.Contains(n.Id)).ToArray();
        }
        public PixelRect GetVisibleBounds(int id)
        {
            if (!IsEffectivelyVisible(id)) return default;
            var rect = default(PixelRect);
            foreach (var node in VisibleDrawNodes)
            {
                for (PsdNode current = node; current != null; current = current.ParentId.HasValue ? Document.Find(current.ParentId.Value) : null)
                {
                    if (current.Id != id) continue;
                    rect = PixelRect.Union(rect, node.Bounds);
                    break;
                }
            }
            return rect;
        }
        public void Select(int? id) => SelectMany(id.HasValue ? new[] { id.Value } : null, id);
        public void SelectMany(IEnumerable<int> ids, int? primaryId = null)
        {
            var selected = (ids ?? Enumerable.Empty<int>()).Where(id => Document?.Find(id) != null).Distinct().ToArray();
            SelectedIds = System.Array.AsReadOnly(selected);
            SelectedId = primaryId.HasValue && selected.Contains(primaryId.Value) ? primaryId :
                selected.Length > 0 ? (int?)selected[0] : null;
        }
        public int? HitTest(float x, float y)
        {
            if (Document == null) return null;
            for (int i = VisibleDrawNodes.Count - 1; i >= 0; i--)
                if (VisibleDrawNodes[i].Bounds.Contains(x, y)) return VisibleDrawNodes[i].Id;
            return null;
        }
    }
}
