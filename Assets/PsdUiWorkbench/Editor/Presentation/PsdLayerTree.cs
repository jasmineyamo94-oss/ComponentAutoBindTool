using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine.UIElements;
using UnityEngine;

namespace PsdUiWorkbench.Presentation
{
    public sealed class PsdNamingSuggestion
    {
        public int LayerId { get; }
        public string Name { get; }
        public string Reason { get; }
        public bool NeedsReview { get; }
        public bool CanApply { get; }
        public string ConfidenceLabel { get; }
        public bool HasRegularNameOption { get; }
        public bool CanApplyRegularName { get; }
        public PsdNamingSuggestion(int layerId, string name, string reason, bool needsReview, bool canApply,
            string confidenceLabel = null, bool hasRegularNameOption = false, bool canApplyRegularName = false)
        {
            LayerId = layerId; Name = name; Reason = reason; NeedsReview = needsReview; CanApply = canApply;
            ConfidenceLabel = confidenceLabel;
            HasRegularNameOption = hasRegularNameOption;
            CanApplyRegularName = canApplyRegularName;
        }
    }

    [UxmlElement]
    public sealed partial class PsdLayerTree : MultiColumnTreeView
    {
        private const int NoTreeItemId = -1;
        private PsdSession _session;
        private string _documentName;
        private int _documentRootId;
        private int? _canvasAliasId;
        private int _reservedLayerTreeId = NoTreeItemId;
        private readonly Dictionary<int, PsdNamingSuggestion> _suggestions = new Dictionary<int, PsdNamingSuggestion>();
        private readonly Dictionary<int, List<PsdNamingSuggestion>> _subtreeSuggestions = new Dictionary<int, List<PsdNamingSuggestion>>();
        private bool _canDiscard = true;
        private int _namingVersion;
        private static readonly Texture2D NamePinIcon =
            EditorGUIUtility.Load("Icons/SceneTemplate/pinned.png") as Texture2D;
        private IVisualElementScheduledItem _namingRefresh;
        private IVisualElementScheduledItem _pendingNavigation;
        public event Action<int> NamingSuggestionRequested;
        public event Action<int> NamingApplyRequested;
        public event Action<int> NamingRegularApplyRequested;
        public event Action<int> NamingDiscardRequested;
        public event Action<int> NamingApplySubtreeRequested;
        public event Action<int> NamingDiscardSubtreeRequested;
        public event Action NamingApplyAllRequested;
        public event Action NamingDiscardAllRequested;
        public int DocumentRootId => _documentRootId;
        internal IEnumerable<int> SelectedNodeIds => selectedIds.Select(FromTreeId);
        public event Action<int?, bool> VisibilityChanged;
        public event Action<IReadOnlyList<int>, bool> NodesVisibilityChanged;
        public event Action<IReadOnlyList<int>, bool> NodesExportChanged;
        public event Action<IReadOnlyList<int>, bool> ImagePlaceholdersChanged;
        public event Action<int, bool> ScrollListChanged;
        public event Action<IReadOnlyList<int>, bool> AiNamingRequested;
        public event Action<IReadOnlyList<int>> NamesResetRequested;
        public event Action<IReadOnlyList<int>, bool> NamesPinnedChanged;
        public event Action<IReadOnlyList<int>> RenameRequested;
        public event Action<IReadOnlyList<int>> ImageSettingsRequested;
        public event Action<IReadOnlyList<int>> UsageEditRequested;
        public event Action<IReadOnlyList<int>> UsagesClearRequested;

        public PsdLayerTree()
        {
            showAlternatingRowBackgrounds = AlternatingRowBackground.All;
            showBorder = true;
            fixedItemHeight = 22;
            selectionType = SelectionType.Multiple;
            columns.Add(new Column
            {
                name = "layerName", title = "Layers", stretchable = true, minWidth = 160,
                makeHeader = CreateNamingHeader,
                makeCell = () =>
                {
                    var row = new VisualElement();
                    row.AddToClassList("layer-name-cell");
                    row.Add(CreateVisibilityToggle());
                    var icon = new Image { name = "icon", pickingMode = PickingMode.Ignore };
                    icon.AddToClassList("layer-folder-icon");
                    row.Add(icon);
                    var kind = new Label { name = "kind", pickingMode = PickingMode.Ignore };
                    kind.AddToClassList("layer-kind-icon");
                    row.Add(kind);
                    row.Add(new Label { name = "name", pickingMode = PickingMode.Ignore });
                    row.Add(CreateNamePinButton());
                    row.Add(CreateSuggestionButton("namingSuggestion", "layer-naming-suggestion", id => NamingSuggestionRequested?.Invoke(id)));
                    row.Add(CreateSuggestionButton("applyNamingSuggestion", "layer-naming-action", id => NamingApplyRequested?.Invoke(id)));
                    row.Add(CreateSuggestionButton("applyRegularNamingSuggestion", "layer-naming-action", id => NamingRegularApplyRequested?.Invoke(id)));
                    row.Add(CreateSuggestionButton("discardNamingSuggestion", "layer-naming-action", id => NamingDiscardRequested?.Invoke(id)));
                    row.Add(CreateSuggestionButton("applySubtreeNamingSuggestions", "layer-naming-action", id => NamingApplySubtreeRequested?.Invoke(id)));
                    row.Add(CreateSuggestionButton("discardSubtreeNamingSuggestions", "layer-naming-action", id => NamingDiscardSubtreeRequested?.Invoke(id)));
                    row.Add(CreateSuggestionButton("pendingNamingBadge", "layer-naming-action", NavigateToPendingDescendants));
                    var badge = new Label("不导出") { name = "exportBadge" };
                    badge.AddToClassList("layer-export-badge");
                    badge.style.display = DisplayStyle.None;
                    row.Add(badge);
                    var annotationBadge = new Label { name = "annotationBadge", pickingMode = PickingMode.Ignore };
                    annotationBadge.AddToClassList("layer-annotation-badge");
                    row.Add(annotationBadge);
                    row.Add(CreatePrefabReuseBadge());
                    row.RegisterCallback<PointerDownEvent>(evt =>
                    {
                        if (evt.button != 1 || !(row.userData is int id)) return;
                        Focus();
                        if (id == _documentRootId || !selectedIds.Contains(ToTreeId(id))) SelectNodeIds(new[] { id });
                        evt.StopPropagation();
                    }, TrickleDown.TrickleDown);
                    row.AddManipulator(new ContextualMenuManipulator(evt =>
                    {
                        if (!(row.userData is int id)) return;
                        PopulateNodeMenu(evt.menu, id);
                        evt.StopPropagation();
                    }));
                    return row;
                },
                bindCell = (element, index) =>
                {
                    var node = GetItemDataForIndex<PsdNode>(index);
                    int id = node?.Id ?? _documentRootId;
                    var toggle = element.Q<Toggle>("visibility");
                    element.userData = id;
                    BindNavigationHighlight(element, id);
                    toggle.userData = id;
                    toggle.showMixedValue = false;
                    toggle.SetValueWithoutNotify(id == _documentRootId ? _session.DocumentVisible : _session.IsNodeEnabled(id));
                    toggle.SetEnabled(id == _documentRootId || _session.CanToggle(id));
                    toggle.tooltip = Describe(id);
                    element.Q<Label>("name").text = node != null ? _session.GetNodeName(id) : PsdCanvasContentProjection.ContentName;
                    var icon = element.Q<Image>("icon");
                    icon.image = node?.IsGroup == true ? EditorGUIUtility.IconContent("Folder Icon").image : null;
                    icon.style.display = node?.IsGroup == true ? DisplayStyle.Flex : DisplayStyle.None;
                    var kind = element.Q<Label>("kind");
                    kind.text = node?.SourceKind == PsdLayerKind.Text ? "T" : node?.SourceKind == PsdLayerKind.NonText ? "▧" : "?";
                    kind.style.display = node == null || node.IsGroup ? DisplayStyle.None : DisplayStyle.Flex;
                    bool visible = node == null ? _session.DocumentVisible : _session.IsEffectivelyVisible(id);
                    element.EnableInClassList("layer-hidden", !visible);
                    element.tooltip = (node == null ? "PSD 画布\nPSD 文件：" + _documentName :
                        $"{_session.GetNodeName(id)}\nPSD 原名：{node.Name}\n图层 ID：{id}\n源类型：{KindName(node.SourceKind)}") + "\n" + Describe(id);
                    if (node != null && _session.IsWorkbenchGroup(id))
                        element.tooltip = $"{_session.GetNodeName(id)}\nWorkbench 设计分组，不是源 PSD 图层。\n" + Describe(id);
                    if (node != null && _session.CapturePrefabReuse().IsReplacedDescendant(_session.Document, id))
                        element.tooltip += "\n" + PsdPrefabReusePresentation.PreviewHint;
                    BindPrefabReuseBadge(element.Q<Button>("prefabReuseBadge"), node?.Id);
                    BindExportBadge(element.Q<Label>("exportBadge"), node);
                    BindAnnotationBadge(element.Q<Label>("annotationBadge"), node);
                    BindNamePin(element, node?.Id);
                    BindNamingSuggestion(element, id);
                },
                unbindCell = (element, _) =>
                {
                    element.userData = null;
                    BindNavigationHighlight(element, null);
                    element.Q<Toggle>("visibility").userData = null;
                    element.Q<Toggle>("visibility").tooltip = null;
                    element.Q<Toggle>("visibility").SetValueWithoutNotify(false);
                    element.Q<Toggle>("visibility").SetEnabled(false);
                    element.Q<Image>("icon").image = null;
                    element.Q<Image>("icon").style.display = DisplayStyle.None;
                    element.Q<Label>("kind").text = "";
                    element.Q<Label>("kind").style.display = DisplayStyle.None;
                    BindNamePin(element, null);
                    BindExportBadge(element.Q<Label>("exportBadge"), null);
                    BindAnnotationBadge(element.Q<Label>("annotationBadge"), null);
                    BindNamingSuggestion(element, null);
                    BindPrefabReuseBadge(element.Q<Button>("prefabReuseBadge"), null);
                    element.Q<Label>("name").text = "";
                    element.RemoveFromClassList("layer-hidden");
                    element.tooltip = null;
                }
            });
            columns.primaryColumnName = "layerName";
            RegisterCallback<KeyDownEvent>(OnKeyDown, TrickleDown.TrickleDown);
            itemExpandedChanged += _ => QueueNamingRefresh();
            RegisterCallback<DetachFromPanelEvent>(evt =>
            {
                if (evt.target == this)
                {
                    InvalidateDeferredNamingActions();
                    InvalidatePrefabReuseUi();
                    InvalidateNodeNavigation();
                }
            });
        }

        private void BindExportBadge(Label badge, PsdNode node)
        {
            bool own = node != null && !_session.IsNodeExportEnabled(node.Id);
            var ancestor = node != null ? _session.GetExportExcludedAncestor(node.Id) : null;
            bool placeholder = node != null && _session.IsImagePlaceholder(node.Id) && !own && !ancestor.HasValue;
            bool scrollList = node != null && _session.IsScrollList(node.Id) && _session.CanSetScrollList(node.Id);
            badge.text = scrollList ? "滚动列表" : placeholder ? "占位" : "不导出";
            badge.style.display = own || ancestor.HasValue || placeholder || scrollList ? DisplayStyle.Flex : DisplayStyle.None;
            badge.EnableInClassList("layer-export-inherited", !own && ancestor.HasValue);
            badge.tooltip = scrollList ? "此节点导出为 Scroll View，直接子节点放入 Viewport/Content。再次选择右键菜单的「滚动列表」可取消。" :
                placeholder ? "保留空 Image，不导出图片；不影响 Workbench 预览显示。" :
                own ? "此节点不导出；不影响 Workbench 预览显示。" : ancestor.HasValue ?
                    "受上级分组排除：" + _session.GetNodeName(ancestor.Value) + "；保留自身导出设置。" : null;
        }
        private void BindAnnotationBadge(Label badge, PsdNode node)
        {
            bool hasDescription = node != null && !string.IsNullOrEmpty(_session.GetNodeAnnotation(node.Id));
            badge.EnableInClassList("layer-annotation-hidden", !hasDescription);
            badge.tooltip = hasDescription ? "此节点有描述；选中节点可在 AI 命名侧栏查看和修改。" : null;
        }

        private Button CreateNamePinButton()
        {
            var button = CreateSuggestionButton("namePin", "layer-name-pin", id =>
            {
                if (_session?.Document?.Find(id) != null && _session.IsNodeNamePinned(id))
                    NamesPinnedChanged?.Invoke(new[] { id }, false);
            });
            if (NamePinIcon != null)
                button.Add(new Image { image = NamePinIcon, pickingMode = PickingMode.Ignore });
            return button;
        }

        private void BindNamePin(VisualElement element, int? id)
        {
            bool pinned = id.HasValue && _session?.Document?.Find(id.Value) != null &&
                _session.IsNodeNamePinned(id.Value);
            BindNamingButton(element, "namePin", id, pinned, true, NamePinIcon != null ? "" : "钉",
                "此节点名称已固定，仅阻止 AI 改名，不继承给子节点；点击解除固定。固定或解除会停止正在进行的 AI 分析。");
        }

        private Button CreateSuggestionButton(string elementName, string className, Action<int> clicked)
        {
            var button = new Button { name = elementName, focusable = false, displayTooltipWhenElided = false };
            button.AddToClassList(className);
            button.AddToClassList("layer-naming-hidden");
            button.RegisterCallback<PointerDownEvent>(evt => { if (evt.button == 0) evt.StopPropagation(); });
            button.RegisterCallback<PointerUpEvent>(evt => { if (evt.button == 0) evt.StopPropagation(); });
            button.clicked += () => { if (button.userData is int id) clicked(id); };
            return button;
        }

        private VisualElement CreateNamingHeader()
        {
            var header = new VisualElement { name = "layersHeader" };
            header.AddToClassList("layer-naming-header");
            var title = new Label("Layers");
            title.AddToClassList("layer-naming-header-title");
            header.Add(title);
            header.Add(CreateHeaderButton("applyAllNamingSuggestions", "[全部应用]",
                "应用整份 PSD 的全部待处理命名建议，保留各草稿最终名字；任一无效则整批不应用。",
                () => NamingApplyAllRequested?.Invoke()));
            header.Add(CreateHeaderButton("discardAllNamingSuggestions", "[全部丢弃]",
                "丢弃整份 PSD 的全部待处理命名建议，不修改已保存名称。",
                () => NamingDiscardAllRequested?.Invoke()));
            RefreshNamingHeader(header);
            return header;
        }

        private Button CreateHeaderButton(string elementName, string text, string tooltip, Action clicked)
        {
            var button = new Button(clicked) { name = elementName, text = text, tooltip = tooltip, focusable = false };
            button.AddToClassList("layer-naming-action");
            button.RegisterCallback<PointerDownEvent>(evt => { if (evt.button == 0) evt.StopPropagation(); });
            button.RegisterCallback<PointerUpEvent>(evt => { if (evt.button == 0) evt.StopPropagation(); });
            return button;
        }

        private void RefreshNamingHeader(VisualElement header)
        {
            bool hasSuggestions = _suggestions.Count > 0;
            var apply = header.Q<Button>("applyAllNamingSuggestions");
            var discard = header.Q<Button>("discardAllNamingSuggestions");
            apply?.EnableInClassList("layer-naming-hidden", !hasSuggestions);
            discard?.EnableInClassList("layer-naming-hidden", !hasSuggestions);
            apply?.SetEnabled(hasSuggestions && _suggestions.Values.All(CanApplyNaming));
            discard?.SetEnabled(hasSuggestions && _canDiscard);
        }

        private bool CanApplyNaming(PsdNamingSuggestion suggestion) =>
            suggestion.CanApply && _session?.CanPinNodeName(suggestion.LayerId) == true &&
            !_session.IsNodeNamePinned(suggestion.LayerId);

        private static void BindNamingButton(VisualElement element, string name, int? id, bool shown,
            bool enabled, string text, string tooltip)
        {
            var button = element.Q<Button>(name);
            button.userData = shown ? id : null;
            button.text = shown ? text : "";
            button.tooltip = shown ? tooltip : null;
            button.EnableInClassList("layer-naming-hidden", !shown);
            button.SetEnabled(shown && enabled);
        }

        private void BindNamingSuggestion(VisualElement element, int? id)
        {
            PsdNamingSuggestion suggestion = null;
            if (id.HasValue) _suggestions.TryGetValue(id.Value, out suggestion);
            bool shown = suggestion != null;
            BindNamingButton(element, "namingSuggestion", id, shown, true,
                "[建议:" + suggestion?.Name + "]",
                shown ? (suggestion.NeedsReview ? "【需复核】\n" : "") + suggestion.Name + "\n" + suggestion.Reason : null);
            element.Q<Button>("namingSuggestion").EnableInClassList("layer-naming-review", shown && suggestion.NeedsReview);
            BindNamingButton(element, "applyNamingSuggestion", id, shown, shown && CanApplyNaming(suggestion),
                "[应用]", "仅应用此节点的命名建议，保留草稿最终名字，不改变树多选；其他建议保留。");
            BindNamingButton(element, "applyRegularNamingSuggestion", id, shown && suggestion.HasRegularNameOption,
                shown && suggestion.CanApplyRegularName && _session?.IsNodeNamePinned(suggestion.LayerId) != true, "[常规]",
                "仅应用常规名：剥除草稿中全部完整合法组件前缀，保存语义后缀；失败时保持原草稿。");
            BindNamingButton(element, "discardNamingSuggestion", id, shown, _canDiscard,
                "[丢弃]", "仅丢弃此节点的待处理命名建议，不修改已保存名称。");
            List<PsdNamingSuggestion> scope = null;
            if (id.HasValue) _subtreeSuggestions.TryGetValue(id.Value, out scope);
            int descendantCount = scope?.Count(item => item.LayerId != id) ?? 0;
            bool showSubtree = shown && id != _documentRootId && descendantCount > 0;
            BindNamingButton(element, "applySubtreeNamingSuggestions", id, showSubtree,
                showSubtree && scope.All(CanApplyNaming), "[应用子树]",
                "应用此节点及全部后代的待处理命名建议（包括折叠节点），保留各草稿最终名字；任一无效则整批不应用。");
            BindNamingButton(element, "discardSubtreeNamingSuggestions", id, showSubtree, _canDiscard,
                "[丢弃子树]", "丢弃此节点及全部后代的待处理命名建议（包括折叠节点），不修改已保存名称。");
            BindNamingButton(element, "pendingNamingBadge", id,
                id.HasValue && descendantCount > 0 && !IsExpanded(ToTreeId(id.Value)), true, "待审 " + descendantCount,
                $"展开有待处理建议的分支，选中并定位第一条后代建议，打开详情；共 {descendantCount} 条后代建议（不含自身），不应用或丢弃。");
        }

        private void InvalidateDeferredNamingActions()
        {
            _namingVersion++;
            _namingRefresh?.Pause();
            _pendingNavigation?.Pause();
        }

        private void RefreshNamingRows()
        {
            foreach (var toggle in this.Query<Toggle>("visibility").ToList())
                BindNamingSuggestion(toggle.parent, toggle.userData is int id ? id : (int?)null);
        }

        private void QueueNamingRefresh()
        {
            _namingRefresh?.Pause();
            int version = _namingVersion;
            _namingRefresh = schedule.Execute(() =>
            {
                if (version == _namingVersion && panel != null) RefreshNamingRows();
            });
        }

        private void NavigateToPendingDescendants(int id)
        {
            if (_session?.Document == null || !_subtreeSuggestions.TryGetValue(id, out var scope)) return;
            var descendants = scope.Where(item => item.LayerId != id).Select(item => item.LayerId).ToArray();
            if (descendants.Length == 0) return;
            var document = _session.Document;
            int version = _namingVersion;
            _pendingNavigation?.Pause();
            var branches = new HashSet<int> { id };
            ExpandItem(ToTreeId(id));
            foreach (int descendant in descendants)
            {
                var path = new Stack<int>();
                var node = document.Find(descendant);
                while (node?.ParentId is int parent && branches.Add(parent))
                {
                    path.Push(parent);
                    node = document.Find(parent);
                }
                foreach (int branch in path) ExpandItem(ToTreeId(branch));
            }
            _pendingNavigation = schedule.Execute(() =>
            {
                if (version != _namingVersion || panel == null || _session.Document != document) return;
                var ordered = descendants.Where(candidate => _suggestions.ContainsKey(candidate) && NodeIndex(candidate) >= 0)
                    .OrderBy(NodeIndex).ToArray();
                if (ordered.Length == 0) return;
                int first = ordered[0];
                SelectNodeIds(new[] { first });
                if (version != _namingVersion || _session.Document != document) return;
                ScrollToNode(first);
                NamingSuggestionRequested?.Invoke(first);
            });
        }

        private void CacheNamingSubtrees()
        {
            _subtreeSuggestions.Clear();
            _subtreeSuggestions[_documentRootId] = _suggestions.Values.ToList();
            foreach (var suggestion in _suggestions.Values)
            {
                var node = _session?.Document?.Find(suggestion.LayerId);
                var visited = new HashSet<int>();
                while (node != null && visited.Add(node.Id))
                {
                    if (!_subtreeSuggestions.TryGetValue(node.Id, out var scope))
                        _subtreeSuggestions[node.Id] = scope = new List<PsdNamingSuggestion>();
                    scope.Add(suggestion);
                    node = node.ParentId.HasValue ? _session.Document.Find(node.ParentId.Value) : null;
                }
            }
        }

        public void SetNamingSuggestions(IEnumerable<PsdNamingSuggestion> suggestions, bool canDiscard = true)
        {
            InvalidateDeferredNamingActions();
            _suggestions.Clear();
            _canDiscard = canDiscard;
            foreach (var suggestion in suggestions ?? Enumerable.Empty<PsdNamingSuggestion>())
                if (suggestion != null) _suggestions[suggestion.LayerId] = suggestion;
            CacheNamingSubtrees();
            foreach (var header in this.Query<VisualElement>("layersHeader").ToList()) RefreshNamingHeader(header);
            RefreshNamingRows();
        }


        private void PopulateNodeMenu(DropdownMenu menu, int id)
        {
            if (_session?.Document == null) return;
            PopulateNamingScopeMenu(menu, id);
            if (id == _documentRootId)
            {
                AppendNodeAction(menu, "设为激活", () => VisibilityChanged?.Invoke(null, true),
                    _session.DocumentVisible ? DropdownMenuAction.Status.Disabled : DropdownMenuAction.Status.Normal);
                AppendNodeAction(menu, "设为不激活", () => VisibilityChanged?.Invoke(null, false),
                    !_session.DocumentVisible ? DropdownMenuAction.Status.Disabled : DropdownMenuAction.Status.Normal);
                AppendNodeAction(menu, "AI 命名/分析所选子树", () => AiNamingRequested?.Invoke(new[] { id }, true),
                    AiNamingRequested != null ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
                AppendNodeAction(menu, "图片资源/命名与九宫格设置…", () => ImageSettingsRequested?.Invoke(new[] { id }),
                    ImageSettingsRequested != null ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
                PopulateNamePinMenu(menu, _session.Document.Nodes.Select(node => node.Id).ToArray(), id);
                menu.AppendSeparator();
                menu.AppendAction("文档根不参与图层导出设置", _ => { }, DropdownMenuAction.Status.Disabled);
                return;
            }
            if (_session.Document.Find(id) == null) return;
            if (!selectedIds.Contains(ToTreeId(id))) SelectNodeIds(new[] { id });
            var selected = SelectedNodeIds.Where(candidate => _session.Document.Find(candidate) != null).ToArray();
            var visibleIds = selected.Where(_session.CanToggle).ToArray();
            var exportIds = selected.Where(_session.CanToggleExport).ToArray();
            AppendNodeAction(menu, "设为激活", () => NodesVisibilityChanged?.Invoke(visibleIds, true),
                visibleIds.Any(candidate => !_session.IsNodeEnabled(candidate)) ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            AppendNodeAction(menu, "设为不激活", () => NodesVisibilityChanged?.Invoke(visibleIds, false),
                visibleIds.Any(_session.IsNodeEnabled) ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            menu.AppendSeparator();
            AppendNodeAction(menu, "设为导出", () => NodesExportChanged?.Invoke(exportIds, true),
                exportIds.Any(candidate => !_session.IsNodeExportEnabled(candidate)) ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            AppendNodeAction(menu, "设为不导出", () => NodesExportChanged?.Invoke(exportIds, false),
                exportIds.Any(_session.IsNodeExportEnabled) ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            var placeholders = selected.Where(candidate => _session.CanSetImagePlaceholder(candidate) &&
                !_session.IsImagePlaceholder(candidate)).ToArray();
            var marked = selected.Where(_session.IsImagePlaceholder).ToArray();
            AppendNodeAction(menu, "仅保留 Image 占位", () => ImagePlaceholdersChanged?.Invoke(placeholders, true),
                placeholders.Length > 0 ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            AppendNodeAction(menu, "取消 Image 占位", () => ImagePlaceholdersChanged?.Invoke(marked, false),
                marked.Length > 0 ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            if (selected.Length == 1 && (_session.IsScrollList(id) || _session.CanSetScrollList(id)))
            {
                bool enabled = _session.IsScrollList(id);
                AppendNodeAction(menu, "滚动列表", () => ScrollListChanged?.Invoke(id, !enabled),
                    enabled ? DropdownMenuAction.Status.Checked : DropdownMenuAction.Status.Normal);
            }
            menu.AppendSeparator();
            AppendNodeAction(menu, selected.Length > 1 ? "批量重命名…" : "重命名…", () => RenameRequested?.Invoke(selected),
                RenameRequested != null && selected.Length > 0 ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            AppendNodeAction(menu, "AI 命名/分析所选节点", () => AiNamingRequested?.Invoke(selected, false),
                AiNamingRequested != null ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            AppendNodeAction(menu, "AI 命名/分析所选子树", () => AiNamingRequested?.Invoke(selected, true),
                AiNamingRequested != null ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            AppendNodeAction(menu, "图片资源/命名与九宫格设置…", () => ImageSettingsRequested?.Invoke(selected),
                ImageSettingsRequested != null ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            var names = _session.CaptureNames();
            AppendNodeAction(menu, "恢复 PSD 原名", () => NamesResetRequested?.Invoke(selected),
                NamesResetRequested != null && selected.Any(candidate => names.Overrides.ContainsKey(candidate)) ?
                    DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            PopulateNamePinMenu(menu, selected, id);
            PopulatePrefabReuseMenu(menu, id, selected);
            if (exportIds.Length == selected.Length) return;
            menu.AppendSeparator();
            string reason = exportIds.Length > 0 ? $"仅处理 {exportIds.Length} 个有独立导出内容的节点" :
                _session.GetMergedAncestor(id).HasValue ? "已合并到组，请操作对应分组" : "没有独立导入内容，请先在 Importer 中设置";
            menu.AppendAction(reason, _ => { }, DropdownMenuAction.Status.Disabled);
        }

        private void AppendNodeAction(DropdownMenu menu, string label, Action action, DropdownMenuAction.Status status)
        {
            var session = _session;
            var document = session.Document;
            long context = session.ContextVersion;
            int version = _namingVersion;
            menu.AppendAction(label, _ =>
            {
                if (_session != session || session.Document != document || session.ContextVersion != context ||
                    _namingVersion != version) return;
                action();
            }, status);
        }

        private void PopulateNamePinMenu(DropdownMenu menu, int[] selected, int id)
        {
            var document = _session.Document;
            var roots = new HashSet<int>(selected);
            bool documentScope = id == _documentRootId;
            var subtree = document.Nodes.Where(node =>
            {
                if (documentScope) return true;
                var visited = new HashSet<int>();
                while (node != null && visited.Add(node.Id))
                {
                    if (roots.Contains(node.Id)) return true;
                    node = node.ParentId.HasValue ? document.Find(node.ParentId.Value) : null;
                }
                return false;
            }).Select(node => node.Id).Distinct().ToArray();
            var names = _session.CaptureNames();
            void Append(string label, int[] ids, bool pinned)
            {
                var scope = ids.Where(candidate => pinned ? _session.CanPinNodeName(candidate) : names.IsPinned(candidate))
                    .Distinct().ToArray();
                bool enabled = NamesPinnedChanged != null && scope.Any(candidate => names.IsPinned(candidate) != pinned);
                AppendNodeAction(menu, label, () => NamesPinnedChanged?.Invoke(scope, pinned),
                    enabled ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            }
            menu.AppendSeparator();
            Append("固定名称", selected, true);
            Append("取消固定名称", selected, false);
            bool multipleRoots = !documentScope && roots.Count > 1;
            Append(multipleRoots ? "固定所选子树名称" : "固定此子树名称", subtree, true);
            Append(multipleRoots ? "取消固定所选子树名称" : "取消固定此子树名称", subtree, false);
        }

        private void PopulateNamingScopeMenu(DropdownMenu menu, int id)
        {
            if (!_subtreeSuggestions.TryGetValue(id, out var scope) || scope.Count == 0) return;
            int version = _namingVersion;
            var document = _session.Document;
            long context = _session.ContextVersion;
            void Invoke(bool apply)
            {
                if (version != _namingVersion || _session?.Document != document || _session.ContextVersion != context) return;
                if (!_subtreeSuggestions.TryGetValue(id, out var current) || current.Count == 0 ||
                    (apply ? !current.All(CanApplyNaming) : !_canDiscard)) return;
                if (id == _documentRootId)
                {
                    if (apply) NamingApplyAllRequested?.Invoke();
                    else NamingDiscardAllRequested?.Invoke();
                }
                else if (apply) NamingApplySubtreeRequested?.Invoke(id);
                else NamingDiscardSubtreeRequested?.Invoke(id);
            }
            menu.AppendAction("AI 命名建议/应用此子树", _ => Invoke(true),
                scope.All(CanApplyNaming) ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            menu.AppendAction("AI 命名建议/丢弃此子树", _ => Invoke(false),
                _canDiscard ? DropdownMenuAction.Status.Normal : DropdownMenuAction.Status.Disabled);
            menu.AppendSeparator();
        }

        private void OnKeyDown(KeyDownEvent evt)
        {
            if (evt.keyCode != KeyCode.F2 || evt.altKey || evt.ctrlKey || evt.commandKey || evt.shiftKey ||
                RenameRequested == null || _session?.Document == null) return;
            for (var target = evt.target as VisualElement; target != null && target != this; target = target.parent)
                if (target is TextField || target is TextElement text && text.selection.isSelectable) return;
            var selected = SelectedNodeIds.ToArray();
            if (selected.Length != 1 || selected[0] == _documentRootId || _session.Document.Find(selected[0]) == null) return;
            RenameRequested.Invoke(selected);
            evt.StopPropagation();
            evt.PreventDefault();
        }

        private static string KindName(PsdLayerKind kind) => kind == PsdLayerKind.Text ? "文本（预览仍为 Sprite）" :
            kind == PsdLayerKind.Group ? "分组" : kind == PsdLayerKind.NonText ? "非文本（图像、形状等未细分）" : "未知，请查看窗口状态提示";

        private Toggle CreateVisibilityToggle()
        {
            var toggle = new Toggle { name = "visibility", focusable = false };
            toggle.AddToClassList("layer-visibility");
            toggle.RegisterCallback<PointerDownEvent>(evt => evt.StopPropagation());
            toggle.RegisterCallback<PointerUpEvent>(evt => evt.StopPropagation());
            toggle.RegisterValueChangedCallback(evt =>
            {
                if (!(toggle.userData is int id)) return;
                VisibilityChanged?.Invoke(id == _documentRootId ? (int?)null : id, evt.newValue);
                evt.StopPropagation();
            });
            return toggle;
        }

        private string Describe(int id)
        {
            if (id == _documentRootId) return "预览显示：只切换 Workbench 画布，保留子节点勾选，不影响 PSD 或 Prefab。";
            if (!_session.CanToggle(id))
            {
                var merged = _session.GetMergedAncestor(id);
                return merged.HasValue ? "已合并到组：" + _session.GetNodeName(merged.Value) + "；没有独立 Sprite。" : "未导入：没有可显示的独立 Sprite。";
            }
            return _session.IsHiddenByAncestor(id) ? "预览显示：受父级隐藏；仍可修改自身勾选，父级显示后生效。" :
                "预览显示：只切换 Workbench 中的显示，不影响导出、PSD 或 Prefab。";
        }

        // UI Toolkit 用 -1 表示无父级；Workbench 的图层仍保留原始 ID。
        private int ToTreeId(int id) => id == _canvasAliasId ? _documentRootId : id == NoTreeItemId ? _reservedLayerTreeId : id;
        private int FromTreeId(int id) => id == _reservedLayerTreeId ? NoTreeItemId : id;
        private int NodeIndex(int id) => viewController.GetIndexForId(ToTreeId(id));
        internal void SelectNodeIds(IEnumerable<int> ids) => SetSelectionById(ids.Select(ToTreeId));
        internal void ScrollToNode(int id) => ScrollToItemById(ToTreeId(id));

        public void SetDocument(PsdSession session, string documentName, int? canvasAliasId = null)
        {
            InvalidatePrefabReuseUi();
            InvalidateNodeNavigation();
            _session = session;
            _documentName = documentName;
            SetNamingSuggestions(null);
            _canvasAliasId = canvasAliasId;
            var document = session.Document;
            _navigationDocument = document;
            _reservedLayerTreeId = NoTreeItemId;
            if (document == null)
            {
                SetRootItems(new List<TreeViewItemData<PsdNode>>());
                Rebuild();
                return;
            }
            _documentRootId = int.MinValue;
            while (_documentRootId == NoTreeItemId || document.Find(_documentRootId) != null) _documentRootId++;
            if (document.Find(NoTreeItemId) != null)
            {
                _reservedLayerTreeId = int.MaxValue;
                while (_reservedLayerTreeId == _documentRootId || document.Find(_reservedLayerTreeId) != null)
                    _reservedLayerTreeId--;
            }
            var children = document.Nodes.ToLookup(node => node.ParentId);
            List<TreeViewItemData<PsdNode>> Build(IEnumerable<PsdNode> nodes)
            {
                return nodes.Select(node => new TreeViewItemData<PsdNode>(ToTreeId(node.Id), node, Build(children[node.Id]))).ToList();
            }
            SetRootItems(new List<TreeViewItemData<PsdNode>>
            {
                new TreeViewItemData<PsdNode>(_documentRootId, null, Build(PsdCanvasContentProjection.DisplayRoots(document, _canvasAliasId)))
            });
            Rebuild();
            ExpandItem(_documentRootId);
        }
    }
}
