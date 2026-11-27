using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Linq;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Presentation
{
    public enum PsdImageExportStage
    {
        Editing,
        Analyzing,
        AwaitingReview,
        Validating,
        Exporting,
        Completed
    }

    public sealed class PsdImageExportWindow : EditorWindow
    {
        private const string LayoutPath = "Assets/PsdUiWorkbench/Editor/Presentation/ImageExport/PsdImageExportWindow.uxml";
        private const string PreviewMetricsName = "reusePreviewMetrics";
        private const float CompactCardWidth = 220;
        private const float ExpandedCardWidth = 460;
        private sealed class Row
        {
            public PsdPrefabNode Node;
            public VisualElement Root;
            public Image Original;
            public TextField Name;
            public Label Error, Reuse, Border, PreviewError;
            public Button CancelReuse, MakeSource;
            public DropdownField Source;
            public List<int?> SourceIds;
            public Foldout Candidates;
            public VisualElement RegisteredImage;
            public bool PreviewFailed;
            public bool RenderSkipped;
        }

        private bool _hasImageSource;
        private PsdPrefabPlan _plan;
        private PsdImageExportOptions _options;
        private Action<PsdImageExportOptions> _export;
        private Func<PsdImageExportOptions, bool> _reviewInstead;
        private Func<string> _reviewMessage;
        private bool _messageIsError;
        private Func<bool> _isCurrent;
        private Func<string, Sprite> _resolveSprite;
        private Action<IReadOnlyList<int>, int> _locateNodes;
        private HashSet<int> _imageIds;
        private HashSet<int> _selectedIds;
        private readonly Dictionary<int, Row> _rows = new Dictionary<int, Row>();
        private readonly Dictionary<int, PsdRegisteredImageChoice> _registeredChoices = new();
        private readonly Dictionary<VisualElement, IReadOnlyList<int>> _groupFrames = new Dictionary<VisualElement, IReadOnlyList<int>>();
        private readonly List<(PsdImageReuseReviewGroup Group, Button Button, Label Reason)> _groupActions = new();
        private readonly HashSet<int> _initializedNames = new HashSet<int>();
        private readonly List<Texture2D> _textures = new List<Texture2D>();
        private PsdImageSettingsRepository _repository;
        private readonly PsdImageCardPreviewCache _cardCache = new PsdImageCardPreviewCache();
        private PsdImageReviewDraft _review = new PsdImageReviewDraft();
        private PsdImageReuseAnalysisSession _analysis;
        private PsdImageNineSliceEditor _nineSliceEditor;
        private Row _nineSliceRow;
        private PsdImageOriginalPreviewWindow _largePreview;
        private IVisualElementScheduledItem _analysisSchedule, _previewSchedule;
        private bool _analysisDisplayed, _loadingThumbnails;
        private bool _resumeAnalysisAfterSettings;
        private long _editorSourceRetainedBytes;
        private long RetainedBytes => _cardCache.RetainedBytes + (_analysis?.RetainedMetadataBytes ?? 0) +
            (_nineSliceEditor?.RetainedBytes ?? 0) + (_largePreview?.RetainedBytes ?? 0) + _editorSourceRetainedBytes + _review.RetainedBytes +
            _textures.Where(texture => texture != null).Sum(texture => (long)texture.width * texture.height * 8);
        private PsdImagePixelSource _pixelSource;
        private bool NeedsImageAnalysis => _options != null && _options.UsePng &&
            (_options.Deduplicate || _hasImageSource);
        private EventCallback<GeometryChangedEvent> _previewGeometry;
        private PsdImageExportOptionsWindow _settingsWindow;
        private int _settingsVersion;
        private PsdImageReuseReviewWindow _reuseWindow;
        private int _reuseVersion;
        private bool _closed, _submitting, _submitted, _saving, _guiReady;
        private bool _analyzing, _awaitingReview;
        private string _error = "";
        public string Error => _error;
        public int PreviewTextureCount => _textures.Count + _cardCache.TextureCount +
            (_nineSliceEditor?.PreviewTextureCount ?? 0) + (_largePreview?.PreviewTextureCount ?? 0);
        public PsdImageReuseReviewPlan ReviewPlan => _analysis?.ReviewPlan;
        public bool ReviewReady => _options != null && (!_options.UsePng || !_options.Deduplicate ||
            (_analysis != null && _analysisDisplayed));
        public PsdImageExportStage Stage { get; private set; } = PsdImageExportStage.Editing;
        public PsdImageReuseReviewWindow ReuseReviewWindow => _reuseWindow;

        public static void Open(PsdPrefabPlan plan, PsdImageExportOptions options,
            Action<PsdImageExportOptions> export, Func<bool> isCurrent,
            Func<string, Sprite> resolveSprite = null, IEnumerable<int> imageIds = null,
            IEnumerable<int> selectedIds = null, Action<IReadOnlyList<int>, int> locateNodes = null)
            => OpenForSelection(plan, options, export, isCurrent, resolveSprite, imageIds, selectedIds, locateNodes);

        public static PsdImageExportWindow OpenForSelection(PsdPrefabPlan plan, PsdImageExportOptions options,
            Action<PsdImageExportOptions> export, Func<bool> isCurrent,
            Func<string, Sprite> resolveSprite = null, IEnumerable<int> imageIds = null,
            IEnumerable<int> selectedIds = null, Action<IReadOnlyList<int>, int> locateNodes = null)
            => OpenForSelection(plan, options, export, isCurrent, resolveSprite, imageIds, selectedIds, locateNodes, null);

        internal static PsdImageExportWindow OpenForSelection(PsdPrefabPlan plan, PsdImageExportOptions options,
            Action<PsdImageExportOptions> export, Func<bool> isCurrent, Func<string, Sprite> resolveSprite,
            IEnumerable<int> imageIds, IEnumerable<int> selectedIds, Action<IReadOnlyList<int>, int> locateNodes,
            Func<PsdImageExportOptions, bool> reviewInstead, Func<string> reviewMessage = null)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (options == null) throw new ArgumentNullException(nameof(options));
            var window = CreateInstance<PsdImageExportWindow>();
            try
            {
                window._plan = plan;
                window._hasImageSource = !string.IsNullOrEmpty(AssetDatabase.GUIDToAssetPath(plan.AssetGuid));
                window._options = options.Snapshot();
                window._export = export;
                window._reviewInstead = reviewInstead;
                window._reviewMessage = reviewMessage;
                window._isCurrent = isCurrent;
                window._resolveSprite = resolveSprite;
                window._locateNodes = locateNodes;
                var validIds = new HashSet<int>(plan.Nodes.Where(node => node.IsImage).Select(node => node.Id));
                window._imageIds = imageIds == null ? null : new HashSet<int>(imageIds.Where(validIds.Contains));
                window._selectedIds = selectedIds == null ? null : new HashSet<int>(selectedIds);
                window._repository = new PsdImageSettingsRepository();
                var saved = window._repository.Load(plan.AssetGuid).Nodes.ToDictionary(pair => pair.Key, pair => pair.Value);
                foreach (var pair in window._options.NodeSettings.Nodes) saved[pair.Key] = pair.Value;
                window._options.NodeSettings = new PsdImageExportState(saved);
                window._repository.Changed += window.OnRepositoryChanged;
                Undo.undoRedoPerformed += window.OnUndoRedo;
                EditorApplication.update += window.RefreshAvailability;
                window.titleContent = new GUIContent("图片资源审核");
                window.minSize = new Vector2(360, 400);
                window.Show();
                return window;
            }
            catch
            {
                window.Close();
                throw;
            }
        }

        public void CreateGUI()
        {
            if (_plan == null || _closed) return;
            _guiReady = false;
            InvalidateImageReuseReview();
            CloseNineSliceEditor();
            CloseLargePreview();
            _previewSchedule?.Pause();
            _rows.Clear();
            _groupFrames.Clear();
            _groupActions.Clear();
            ClearPreview();
            rootVisualElement.Clear();
            var layout = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(LayoutPath);
            if (layout == null)
            {
                ShowError("无法加载图片审核窗口布局。请检查资源导入状态。");
                rootVisualElement.Add(new Label(_error));
                return;
            }
            layout.CloneTree(rootVisualElement);
            rootVisualElement.Q<Button>("openExportSettings").clicked += () => OpenExportSettings();
            var simplify = rootVisualElement.Q<Toggle>("simplifyRoundedShapes");
            simplify.SetValueWithoutNotify(_options.SolidFillPolicy == PsdSolidFillPolicy.SimplifyRoundedRectangles);
            simplify.RegisterValueChangedCallback(evt =>
            {
                if (!CanAct() || _options.SolidFillPolicy == PsdSolidFillPolicy.Disabled) return;
                _options.SolidFillPolicy = evt.newValue
                    ? PsdSolidFillPolicy.SimplifyRoundedRectangles : PsdSolidFillPolicy.Rectangles;
                InvalidateExportSettings();
                CloseNineSliceEditor();
                InvalidateImageReuseReview();
                ClearThumbnails();
                ScheduleAnalysis(0);
            });
            rootVisualElement.Q<Button>("refreshImageReview").clicked += () => PrepareInlineReview();
            rootVisualElement.Q<Button>("saveSettings").clicked += () => SaveSettings();
            rootVisualElement.Q<Button>("submitExport").clicked += () => Submit();
            rootVisualElement.Q<Button>("closeWindow").clicked += Close;
            var nodes = _plan.Nodes.Where(node => node.IsImage && (_imageIds == null || _imageIds.Contains(node.Id))).ToList();
            foreach (var node in nodes) AddRow(node);
            rootVisualElement.Q<Label>("reviewSummary").text = $"审核 {nodes.Count} 个实际图片图层；定位选中项不改变导出范围。保存即确认本页决定。";
            RefreshSourceMode();
            ValidateNames();
            _guiReady = true;
            ShowError(_error, _messageIsError);
            var scroll = rootVisualElement.Q<ScrollView>("settingsScroll");
            scroll.verticalScroller.valueChanged += _ => ScheduleThumbnails();
            scroll.horizontalScroller.valueChanged += _ => ScheduleThumbnails();
            scroll.RegisterCallback<GeometryChangedEvent>(_ => { UpdateCardLayout(); ScheduleThumbnails(); });
            ScheduleThumbnails();
            ScheduleAnalysis(0);
            RefreshAvailability();
        }

        private void AddRow(PsdPrefabNode node)
        {
            var settings = _options.NodeSettings.Get(node.Id);
            string parent = node.ParentId.HasValue ? _plan.Nodes.FirstOrDefault(item => item.Id == node.ParentId.Value)?.Name : "";
            string resourceName = settings.ResourceName;
            if (string.IsNullOrEmpty(resourceName) && !_initializedNames.Contains(node.Id))
                resourceName = PsdImageNameRules.Suggest(node.Name, parent ?? "");
            _initializedNames.Add(node.Id);
            SetNode(node.Id, new PsdImageNodeSettings(resourceName, settings.NineSliceMode, settings.Border, settings.VisualReuse));
            var row = new Row { Node = node, Root = new VisualElement() };
            row.Root.AddToClassList("image-export-row");
            row.Root.name = "node_" + node.Id;
            row.Root.EnableInClassList("image-export-selected", _selectedIds != null && _selectedIds.Contains(node.Id));
            var label = new Label($"{node.Name}  ·  ID {node.Id}  ·  {node.Bounds.Width} × {node.Bounds.Height}");
            label.tooltip = label.text;
            label.AddToClassList("image-export-row-title");
            row.Root.Add(label);
            row.Reuse = new Label { name = "visualReuse_" + node.Id };
            row.Reuse.AddToClassList("image-export-badge");
            row.Root.Add(row.Reuse);
            row.Original = new Image { name = "original_" + node.Id, scaleMode = ScaleMode.ScaleToFit };
            row.Original.AddToClassList("image-export-original");
            row.Root.Add(row.Original);
            row.RegisteredImage = new VisualElement { name = "registeredImage_" + node.Id };
            row.Root.Add(row.RegisteredImage);
            row.PreviewError = new Label { name = "previewError_" + node.Id };
            row.PreviewError.AddToClassList("image-export-error");
            row.Root.Add(row.PreviewError);
            row.Name = new TextField("资源名") { name = "resourceName_" + node.Id, value = resourceName };
            row.Name.AddToClassList("image-export-name");
            row.Name.RegisterValueChangedCallback(evt =>
            {
                var before = _options.NodeSettings.Get(node.Id);
                SetNode(node.Id, new PsdImageNodeSettings(evt.newValue, before.NineSliceMode, before.Border, before.VisualReuse));
                InvalidateImageReuseReview();
                ValidateNames();
                ScheduleAnalysis();
            });
            row.Root.Add(row.Name);
            row.Source = new DropdownField("来源") { name = "reviewSource_" + node.Id };
            row.Source.AddToClassList("image-export-name");
            row.Source.RegisterValueChangedCallback(_ =>
            {
                int index = row.Source.index;
                if (row.Source.value == "保留特殊来源（见候选）") return;
                if (row.SourceIds != null && index >= 0 && index < row.SourceIds.Count)
                    SetReviewSource(node.Id, row.SourceIds[index]);
            });
            row.Root.Add(row.Source);
            var actions = new VisualElement();
            actions.AddToClassList("image-export-line");
            row.MakeSource = new Button(() => ChooseGroupSource(node.Id)) { text = "设源", name = "makeSource_" + node.Id, tooltip = "以此图为源，保留已明确独立的图片。" };
            actions.Add(row.MakeSource);
            row.CancelReuse = new Button(() => CancelVisualReuse(node.Id)) { text = "独立", name = "cancelReuse_" + node.Id, tooltip = "保留自身像素；更换源时不自动加入复用。" };
            actions.Add(row.CancelReuse);
            actions.Add(new Button(() => OpenLargePreview(node.Id)) { text = "放大", name = "enlarge_" + node.Id, tooltip = "只读放大此节点的原图，不替换成复用源。" });
            actions.Add(new Button(() => OpenNineSliceEditor(node.Id)) { text = "九宫格", name = "editNineSlice_" + node.Id });
            var locate = new Button(() => LocateImageNodes(node.Id))
            {
                name = "locate_" + node.Id,
                text = "定位",
                tooltip = _locateNodes == null ? "此入口未连接 PSD 工作台，无法定位图层。" :
                    "定位当前节点并高亮；右键可定位全部使用同一源图的节点。"
            };
            locate.SetEnabled(_locateNodes != null);
            locate.AddManipulator(new ContextualMenuManipulator(evt =>
            {
                evt.menu.AppendAction("定位本节点", _ => LocateImageNodes(node.Id),
                    _locateNodes == null ? DropdownMenuAction.Status.Disabled : DropdownMenuAction.Status.Normal);
                evt.menu.AppendAction("定位全部使用节点", _ => LocateImageNodes(node.Id, true),
                    _locateNodes == null ? DropdownMenuAction.Status.Disabled : DropdownMenuAction.Status.Normal);
                evt.StopPropagation();
            }));
            actions.Add(locate);
            row.Root.Add(actions);
            row.Border = new Label { name = "borderSummary_" + node.Id };
            row.Border.AddToClassList("image-export-note");
            row.Root.Add(row.Border);
            row.Error = new Label { name = "nameError_" + node.Id };
            row.Error.AddToClassList("image-export-error");
            row.Root.Add(row.Error);
            row.Candidates = new Foldout { text = "复用来源", value = false, name = "reuseCandidates_" + node.Id };
            row.Candidates.AddToClassList("image-reuse-candidates");
            row.Root.Add(row.Candidates);
            _rows.Add(node.Id, row);
            RefreshReuse(row);
            rootVisualElement.Q("nodeRows").Add(row.Root);
        }

        private void SetNode(int id, PsdImageNodeSettings settings)
        {
            var nodes = _options.NodeSettings.Nodes.ToDictionary(pair => pair.Key, pair => pair.Value);
            nodes[id] = settings;
            _options.NodeSettings = new PsdImageExportState(nodes);
        }

        private void ScheduleAnalysis(int delay = 300)
        {
            _analysisSchedule?.Pause();
            if (_closed || !_guiReady || _submitted || _saving || _submitting || _analyzing) return;
            if (_settingsWindow != null) { _resumeAnalysisAfterSettings = true; return; }
            rootVisualElement.Q<Label>("analysisStatus").text = NeedsImageAnalysis
                ? "待检查图层；其他图片仍可预览。" : "当前模式不进行图片复用。";
            if (NeedsImageAnalysis && _nineSliceEditor == null)
                _analysisSchedule = rootVisualElement.schedule.Execute(() => PrepareInlineReview()).StartingIn(delay);
        }

        public bool PrepareInlineReview()
        {
            if (!CanAct()) return false;
            _analysisSchedule?.Pause();
            if (!NeedsImageAnalysis)
            {
                _analysisDisplayed = true;
                return true;
            }
            if (_nineSliceEditor != null) { ShowError("请先应用或取消当前九宫格编辑。"); return false; }
            _analysis?.Dispose();
            _review.InvalidateAnalysis();
            _analysis = null;
            RefreshGroupActions();
            try
            {
                var before = CaptureOptions();
                _analysis = AnalyzeImages(before);
                if (!before.Deduplicate)
                {
                    RenderSourceIssues();
                    _analysisDisplayed = true;
                    rootVisualElement.Q<Label>("analysisStatus").text = "已检查图层 · 未开启图片复用";
                    ShowError("");
                    return true;
                }
                foreach (int id in _analysis.ReviewPlan.Groups.SelectMany(group => group.MemberIds).Distinct()
                    .Where(id => !_rows.ContainsKey(id)).ToArray())
                {
                    var node = _plan.Nodes.FirstOrDefault(item => item.Id == id && item.IsImage);
                    if (node != null) AddRow(node);
                }
                // 新同名闭包可能带来首次显示的默认名；先冻结最终草稿，再绑定唯一分析快照。
                if (!before.NodeSettings.Equals(_options.NodeSettings))
                {
                    _analysis.Dispose();
                    _analysis = null;
                    _analysis = AnalyzeImages(CaptureOptions());
                }
                _review.Bind(_analysis.ReviewPlan, CaptureOptions(),
                    _analysis.ReviewPlan.Images.Keys.SelectMany(id => _analysis.GetCandidates(id)));
                if (RetainedBytes > PsdImageExportSession.MaximumRetainedPixelBytes)
                    throw new InvalidOperationException("审核草稿和分析元数据超过总 128 MiB 内存预算。");
                RenderGroups();
                RenderSourceIssues();
                _analysisDisplayed = true;
                Stage = PsdImageExportStage.Editing;
                int additional = _analysis.ReviewPlan.TargetIds.Sum(id => _analysis.GetCandidates(id).Count);
                rootVisualElement.Q<Label>("analysisStatus").text = _review.HasUnresolvedRelationships
                    ? "旧复用关系已失效：请重新指定来源或保持独立，不能沿用旧关系。"
                    : $"相似组 {_analysis.ReviewPlan.Groups.Count} · 其他候选 {additional} · 保存确认已选来源，九宫格待确认项除外";
                ScheduleThumbnails();
                ShowError("");
                return true;
            }
            catch (Exception exception)
            {
                _analysis?.Dispose();
                _review.InvalidateAnalysis();
                _analysis = null;
                _analysisDisplayed = false;
                RefreshGroupActions();
                rootVisualElement.Q<Label>("analysisStatus").text = "相似分析未完成，可修正后重新分析。";
                ShowError("图片复用分析未完成：" + exception.Message);
                return false;
            }
            finally { RefreshAvailability(); }
        }

        private void RenderSourceIssues()
        {
            var panel = rootVisualElement.Q("renderBlockers");
            if (panel == null) return;
            panel.Clear();
            var blocked = _analysis?.BlockedImages.Where(pair => _imageIds == null || _imageIds.Contains(pair.Key)).ToArray();
            if (blocked?.Length > 0)
            {
                var header = new Label($"{blocked.Length} 张图片暂不能导出；可继续审核其他图片。");
                header.AddToClassList("image-export-error");
                panel.Add(header);
                foreach (var group in blocked.SelectMany(pair => pair.Value.Select(issue => (Target: pair.Key, Issue: issue)))
                    .GroupBy(item => (item.Issue.LayerId, item.Issue.LayerPath)))
                {
                    var line = new VisualElement();
                    line.AddToClassList("image-export-line");
                    string id = group.Key.LayerId.HasValue ? $"（图层 ID {group.Key.LayerId}）" : "";
                    var message = new Label($"{group.Key.LayerPath}{id} · 影响 {group.Select(item => item.Target).Distinct().Count()} 张\n" +
                        string.Join("\n", group.Select(item => item.Issue.Reason).Distinct()));
                    message.AddToClassList("image-export-status");
                    line.Add(message);
                    if (group.Key.LayerId is int layerId)
                    {
                        var button = new Button(() => LocateBlockingLayer(layerId)) { name = "locateBlocker_" + layerId, text = "定位" };
                        button.SetEnabled(_locateNodes != null);
                        line.Add(button);
                    }
                    panel.Add(line);
                }
            }
            bool hasRound = _options.UsePng && _options.SolidFillPolicy != PsdSolidFillPolicy.Disabled &&
                (_analysis?.SolidFills.Values.Any(fill => fill.Rounded) == true ||
                    blocked?.SelectMany(pair => pair.Value).Any(issue => issue.CanSimplifyRoundCorners) == true);
            rootVisualElement.Q<Toggle>("simplifyRoundedShapes").EnableInClassList("image-export-hidden", !hasRound);
            foreach (var row in _rows.Values)
            {
                PsdSolidColorFill fill = default;
                bool solid = _analysis?.SolidFills.TryGetValue(row.Node.Id, out fill) == true;
                IReadOnlyList<PsdImageRenderIssue> issues = null;
                bool blockedRow = _analysis?.BlockedImages.TryGetValue(row.Node.Id, out issues) == true;
                if (solid || blockedRow || row.RenderSkipped)
                {
                    row.Original.image = null;
                    row.PreviewFailed = false;
                    row.PreviewError.text = blockedRow
                        ? "渲染受阻：" + string.Join("、", issues.Select(issue => issue.LayerPath).Distinct()) + "。详见审核顶部。"
                        : "";
                }
                row.RenderSkipped = solid || blockedRow;
                row.Original.style.backgroundColor = solid ? new StyleColor((Color)fill.Color) : new StyleColor(StyleKeyword.Null);
                row.Name.SetEnabled(!solid);
                row.Root.Q<Button>("enlarge_" + row.Node.Id).SetEnabled(!row.RenderSkipped);
                row.Root.Q<Button>("editNineSlice_" + row.Node.Id).SetEnabled(!row.RenderSkipped);
                RefreshReuse(row);
            }
            ValidateNames();
            ScheduleThumbnails();
        }

        private void LocateBlockingLayer(int id)
        {
            if (!CanAct() || _locateNodes == null) return;
            try { _locateNodes(Array.AsReadOnly(new[] { id }), id); }
            catch (Exception exception) { ShowError("无法在工作台定位此源图层：" + exception.Message); }
        }

        private void RenderGroups()
        {
            var container = rootVisualElement.Q("nodeRows");
            // 重排时只移动卡片，输入字段和草稿保持同一实例。
            foreach (var row in _rows.Values) row.Root.RemoveFromHierarchy();
            container.Clear();
            _groupFrames.Clear();
            _groupActions.Clear();
            var grouped = new HashSet<int>();
            int index = 0;
            container.AddToClassList("image-export-grid");
            foreach (var group in _analysis.ReviewPlan.Groups)
            {
                index++;
                var frame = new VisualElement { name = "imageGroup_" + index };
                frame.AddToClassList("image-export-group");
                _groupFrames.Add(frame, group.MemberIds);
                var actions = new VisualElement();
                actions.AddToClassList("image-export-line");
                var caption = new Label($"相似组 I{index} · {group.MemberIds.Count} 张" +
                    (group.DefaultAction == PsdImageReuseReviewAction.Separate ? " · 默认分开" : "")) { tooltip = group.Summary };
                caption.AddToClassList("image-export-group-title");
                actions.Add(caption);
                int member = group.MemberIds[0];
                Label reason = null;
                if (group.MemberIds.Count > 1)
                {
                    var reuse = new Button(() =>
                    {
                        if (!CanAct() || _analysis == null) return;
                        var available = _review.FullReuseAvailability(group);
                        if (available.SourceId.HasValue) ChooseGroupSource(available.SourceId.Value, true);
                        else RefreshGroupActions();
                    }) { text = "全复用", name = "reuseGroup_" + index, tooltip = "合并组内可复用的图片，保留已有的公共图和特殊九宫格引用。" };
                    reason = new Label { name = "reuseGroupReason_" + index };
                    reason.AddToClassList("image-export-note");
                    _groupActions.Add((group, reuse, reason));
                    actions.Add(reuse);
                }
                actions.Add(new Button(() => SeparateGroup(member)) { text = "分开", name = "separateGroup_" + index });
                frame.Add(actions);
                if (reason != null) frame.Add(reason);
                var cards = new VisualElement();
                cards.AddToClassList("image-export-grid");
                frame.Add(cards);
                foreach (int id in group.MemberIds)
                {
                    // 闭包中的组外依赖也必须可审核，但不改变原有导出范围。
                    if (!_rows.TryGetValue(id, out var row))
                    {
                        var node = _plan.Nodes.FirstOrDefault(item => item.Id == id && item.IsImage);
                        if (node == null) continue;
                        AddRow(node);
                        row = _rows[id];
                    }
                    grouped.Add(id);
                    row.Root.RemoveFromHierarchy();
                    cards.Add(row.Root);
                }
                container.Add(frame);
            }
            foreach (var row in _rows.Values.Where(row => !grouped.Contains(row.Node.Id))) container.Add(row.Root);
            UpdateCardLayout();
            foreach (var row in _rows.Values) RefreshReuse(row);
            ValidateNames();
        }

        private void RefreshGroupActions()
        {
            foreach (var (group, button, reason) in _groupActions)
            {
                var available = _analysis == null
                    ? (SourceId: (int?)null, Issue: "") : _review.FullReuseAvailability(group);
                button.EnableInClassList("image-export-hidden", !available.SourceId.HasValue);
                reason.text = available.Issue;
                reason.EnableInClassList("image-export-hidden", string.IsNullOrEmpty(reason.text));
            }
        }

        private void UpdateCardLayout()
        {
            var scroll = rootVisualElement.Q<ScrollView>("settingsScroll");
            float available = scroll?.contentViewport.resolvedStyle.width ?? 0;
            if (float.IsNaN(available) || float.IsInfinity(available) || available <= 0) return;
            foreach (var pair in _groupFrames)
            {
                float desired = 14;
                foreach (int id in pair.Value)
                    desired += (_nineSliceRow != null && _nineSliceRow.Node.Id == id ? ExpandedCardWidth : CompactCardWidth) + 6;
                pair.Key.style.width = Mathf.Min(available - 6, desired);
            }
        }

        public PsdImageOriginalPreviewWindow OpenLargePreview(int nodeId)
        {
            if (!CanAct()) return null;
            if (!_rows.TryGetValue(nodeId, out var row)) { ShowError("此节点不在当前图片审核范围内。"); return null; }
            CloseLargePreview();
            ClearPreview();
            try
            {
                var options = CaptureOptions();
                var raw = options.Snapshot();
                raw.AutoNineSlice = false;
                raw.NodeSettings = new PsdImageExportState(new[]
                {
                    new KeyValuePair<int, PsdImageNodeSettings>(nodeId,
                        new PsdImageNodeSettings(nineSliceMode: PsdImageNineSliceMode.Disabled))
                });
                var sprite = _resolveSprite?.Invoke(row.Node.SpriteId);
                PsdImageDecodeService.CheckReadBudget(_plan, row.Node, sprite, RetainedBytes);
                string stamp = EditorSourceStamp(row.Node, sprite);
                var decoded = PsdImageDecodeService.Read(_plan, row.Node, raw, _ => sprite, RetainedBytes);
                if (EditorSourceStamp(row.Node, sprite) != stamp)
                    throw new InvalidOperationException("读取期间图片来源已变化，请重新放大查看。");
                var original = decoded.Original;
                if (checked(RetainedBytes + original.Rgba.LongLength * 3 + 4096) > PsdImageExportSession.MaximumRetainedPixelBytes)
                    throw new InvalidOperationException("放大预览超过总 128 MiB 内存预算。");
                decoded = null;
                _largePreview = PsdImageOriginalPreviewWindow.Open(row.Node.Name, original,
                    () => HasCurrentContext(), () => _largePreview = null);
                ShowError("");
                return _largePreview;
            }
            catch (Exception exception)
            {
                CloseLargePreview();
                ShowError("无法放大原图：" + exception.Message);
                return null;
            }
        }

        private void CloseLargePreview()
        {
            var preview = _largePreview;
            _largePreview = null;
            if (preview != null) preview.Close();
        }

        public bool SetReviewSource(int nodeId, int? sourceId)
        {
            if (!CanAct() || _analysis == null) return false;
            if (!_review.SetSource(nodeId, sourceId))
            {
                ShowError("来源不兼容或将形成引用链；请先将引用者分开，再选择独立来源。");
                foreach (var row in _rows.Values) RefreshReuse(row);
                return false;
            }
            ClearPreview();
            foreach (var row in _rows.Values) RefreshReuse(row);
            ValidateNames();
            ShowError("");
            return true;
        }

        public bool ChooseGroupSource(int nodeId, bool includeIndependent = false)
        {
            if (!CanAct() || _analysis == null) return false;
            if (!_review.ChooseGroupSource(nodeId, includeIndependent))
            {
                ShowError(_review.ChooseGroupSourceIssue(nodeId, includeIndependent) + " 没有应用任何修改。");
                return false;
            }
            ClearPreview();
            foreach (var row in _rows.Values) RefreshReuse(row);
            ValidateNames();
            ShowError("");
            return true;
        }

        public bool SeparateGroup(int memberId)
        {
            if (!CanAct() || _analysis == null || !_review.SeparateGroup(memberId)) return false;
            ClearPreview();
            foreach (var row in _rows.Values) RefreshReuse(row);
            ValidateNames();
            ShowError("");
            return true;
        }

        public bool SelectReuseCandidate(PsdImageReuseCandidate candidate)
        {
            if (!CanAct() || _analysis == null || candidate == null) return false;
            string issue = _review.CandidateSelectionIssue(candidate);
            if (issue.Length != 0)
            {
                ShowError(issue);
                return false;
            }
            // 先读取并复核实际还原结果；尺寸变化绝不通过整组应用隐式确认。
            if (!PreviewReuseCandidate(candidate)) return false;
            if (candidate.Reuse.IsSlicedReuse && !EditorUtility.DisplayDialog("确认九宫格尺寸适配",
                $"仅为 {candidate.TargetId} 采用 {candidate.SourceName}。\n使用 Border {candidate.Reuse.ReuseBorder} 还原到目标原始尺寸；目标位置与布局不变。请检查原图与替代预览中的边缘、文字及内部元素位移。\n此决定不加入整组应用，保存/导出时才生效。",
                "确认此节点采用", "取消")) return false;
            if (!candidate.Reuse.IsSlicedReuse && !candidate.Similarity.SuggestReuse &&
                !EditorUtility.DisplayDialog("确认局部差异", "整体相似，但局部分块差异较大，默认独立。请对照预览确认是否仍采用此图。",
                    "采用此来源", "保持独立")) return false;
            if (!_review.SetSpecial(candidate))
            {
                ShowError(_review.CandidateSelectionIssue(candidate));
                return false;
            }
            foreach (var row in _rows.Values) RefreshReuse(row);
            ValidateNames();
            ShowError("");
            return true;
        }

        public bool PreviewReuseCandidate(PsdImageReuseCandidate candidate)
        {
            if (!CanAct() || _analysis == null || candidate == null) return false;
            ClearPreview();
            CloseNineSliceEditor();
            try
            {
                var pixels = _analysis.ReadCandidatePreview(candidate,
                    RetainedBytes - _analysis.RetainedMetadataBytes + (_reuseWindow?.RetainedPixelBytes ?? 0));
                long pendingBytes = checked(pixels.Original.Rgba.LongLength + pixels.Replacement.Rgba.LongLength);
                AddPreview("目标原图", pixels.Original, pendingBytes);
                AddPreview("替代结果 · 目标原始几何", pixels.Replacement, pendingBytes);
                rootVisualElement.Q("previewCards").AddToClassList("image-export-preview-pair");
                string issue = _review.CandidateSelectionIssue(candidate);
                string location = candidate.Reuse.IsAsset ? candidate.SourcePath : $"当前 PSD · 源图层 ID {candidate.Reuse.SourceId}";
                var diagnostic = rootVisualElement.Q<Label>("previewDiagnostic");
                var score = candidate.Similarity;
                var metrics = new Label(FormattableString.Invariant(
                    $"匹配分 {(1 - score.PerceptualMeanAbsoluteError) * 100:F2}%\n整体 MAE {score.PerceptualMeanAbsoluteError:F8} · 阈值 {score.Threshold:G6}\n最大分块 MAE {score.MaximumBlockMeanAbsoluteError:F8} · 上限 {score.BlockThreshold:G6}"))
                    { name = PreviewMetricsName };
                metrics.AddToClassList("image-reuse-preview-metrics");
                diagnostic.parent.Insert(diagnostic.parent.IndexOf(diagnostic), metrics);
                diagnostic.text = $"来源：{CandidateTitle(candidate)}\n{location}\n{CandidateFlags(candidate)}\n" +
                    $"感知指纹 {score.FingerprintSize}×{score.FingerprintSize} · 分块 {PsdImageSimilarityEvaluator.BlockGridSize}×{PsdImageSimilarityEvaluator.BlockGridSize}" +
                    (issue.Length == 0 ? "" : "\n" + issue);
                RevealPreview();
                ShowError("");
                return true;
            }
            catch (Exception exception)
            {
                ClearPreview();
                ShowError("候选预览已阻止：" + exception.Message + "；请重新分析或清除旧关系。");
                return false;
            }
        }

        private bool EnableCandidateBorder(PsdImageReuseCandidate candidate)
        {
            if (!CanAct() || _analysis == null || candidate == null || !candidate.CanUpgradeBorder) return false;
            if (!PreviewReuseCandidate(candidate)) return false;
            if (!EditorUtility.DisplayDialog("单独确认公共 Sprite Border 修改",
                $"将修改公共资源的导入 Border，而不只是当前节点草稿：\n{candidate.SourcePath}\nBorder {candidate.Reuse.ReuseBorder}\n" +
                "仅允许未变化、已提交且位于可写 Common 的受管资源；只读和非受管图不能升级。此操作不自动选择候选，需重新审核。",
                "启用公共 Border", "取消")) return false;
            try
            {
                PsdImageExportSession.EnableCommonBorder(CaptureOptions(), candidate.Reuse);
                ClearPreview();
                InvalidateImageReuseReview();
                ClearThumbnails();
                return PrepareInlineReview();
            }
            catch (Exception exception)
            {
                InvalidateImageReuseReview();
                ScheduleAnalysis(0);
                ShowError("公共 Border 未启用：" + exception.Message);
                return false;
            }
        }

        private string CandidateOrigin(PsdImageReuseCandidate candidate)
        {
            if (!candidate.Reuse.IsAsset) return "当前 PSD";
            var roots = new[] { _options.CommonRoot }.Concat(_options.ReadOnlyCommonRoots ?? Array.Empty<string>());
            string root = candidate.IsPublicSource ? roots.FirstOrDefault(path => !string.IsNullOrEmpty(path) &&
                candidate.SourcePath.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)) : null;
            return Path.GetFileName(root ?? Path.GetDirectoryName(candidate.SourcePath)) ?? "外部资源";
        }

        private string CandidateTitle(PsdImageReuseCandidate candidate) => $"{CandidateOrigin(candidate)} / {candidate.SourceName}";

        private static string CandidateFlags(PsdImageReuseCandidate candidate)
        {
            string flags = candidate.Reuse.IsSlicedReuse ? $"九宫格尺寸适配 · Border {candidate.Reuse.ReuseBorder} · 逐项确认" : "原尺寸共用";
            flags += candidate.Similarity.SuggestReuse ? " · 建议复用" : " · 局部差异较大，默认分开";
            if (candidate.RequiresBorderUpgrade)
                flags += candidate.CanUpgradeBorder ? " · 仅预览，需独立启用 Border" : " · 仅预览，当前不能修改源图 Border";
            if (!string.IsNullOrEmpty(candidate.PromotionPath))
                flags += "\n确认并导出后迁移至：" + candidate.PromotionPath + "（保持资源 GUID）";
            else if (candidate.Reuse.IsAsset) flags += " · 原位引用";
            return flags;
        }

        private void RefreshCandidates(Row row, PsdImageVisualReuse selected, bool showSwitchHint)
        {
            row.Candidates.Clear();
            var candidates = _analysis?.GetCandidates(row.Node.Id) ?? Array.Empty<PsdImageReuseCandidate>();
            row.Candidates.EnableInClassList("image-export-hidden", candidates.Count == 0 && selected == null && !_review.IsBlocked(row.Node.Id));
            if (_review.IsBlocked(row.Node.Id))
            {
                var warning = new Label("旧关系缺失、像素/Border 或签名已变化。已阻止保存，请重新选择候选或点击“独立”清除。");
                warning.AddToClassList("image-export-warning");
                row.Candidates.Add(warning);
                row.Candidates.value = true;
            }
            if (selected != null && !candidates.Any(candidate => candidate.Reuse.Equals(selected)))
                row.Candidates.Add(new Label("已保存的来源当前无法验证，请重新分析或设为独立。"));
            var suggestion = _analysis != null ? _review.DefaultCandidateOf(row.Node.Id) : null;
            bool hasRecommendedSwitch = false;
            foreach (var candidate in candidates.OrderByDescending(item => item.Reuse.Equals(selected) || item == suggestion))
            {
                bool current = candidate.Reuse.Equals(selected);
                string issue = _review.CandidateSelectionIssue(candidate);
                bool pending = !current && candidate == suggestion && issue.Length == 0;
                bool switching = !current && !pending && issue.Length == 0;
                hasRecommendedSwitch |= switching && candidate.Similarity.SuggestReuse;
                var card = new VisualElement();
                card.AddToClassList("image-reuse-candidate");
                card.EnableInClassList("image-reuse-candidate-selected", current);
                card.EnableInClassList("image-reuse-candidate-pending", pending || switching);
                string title = CandidateTitle(candidate);
                var titleLabel = new Label(title) { tooltip = title };
                titleLabel.AddToClassList("image-reuse-candidate-title");
                card.Add(titleLabel);
                var tags = new List<string>();
                if (current) tags.Add(candidate == suggestion ? "默认" : "已选");
                if (pending) tags.Add("待确认");
                if (candidate.Reuse.IsSlicedReuse) tags.Add("九宫格");
                if (candidate.RequiresBorderUpgrade) tags.Add("仅预览");
                else if (!candidate.Similarity.SuggestReuse) tags.Add("局部差异");
                if (candidate.PromotionPath.Length != 0) tags.Add("导出时移至 " +
                    Path.GetFileName(Path.GetDirectoryName(candidate.PromotionPath)));
                if (tags.Count != 0) card.Add(new Label(string.Join(" · ", tags)));
                if (!current && issue.Length != 0) card.Add(new Label(issue));
                var actions = new VisualElement();
                actions.AddToClassList("image-export-line");
                actions.Add(new Button(() => PreviewReuseCandidate(candidate)) { text = "预览" });
                if (!current || _review.IsBlocked(row.Node.Id))
                {
                    var choose = new Button(() => SelectReuseCandidate(candidate)) { text = pending ? "确认" : "切换" };
                    choose.SetEnabled(issue.Length == 0);
                    choose.EnableInClassList("image-reuse-confirm-action", pending || switching);
                    actions.Add(choose);
                }
                if (candidate.CanUpgradeBorder)
                    actions.Add(new Button(() => EnableCandidateBorder(candidate)) { text = "启用 Border…" });
                card.Add(actions);
                row.Candidates.Add(card);
            }
            bool highlightSwitch = showSwitchHint && hasRecommendedSwitch;
            row.Candidates.text = highlightSwitch ? "复用来源 · 可手动切换" : "复用来源";
            row.Candidates.EnableInClassList("image-reuse-switch-available", highlightSwitch);
        }

        public PsdImageNineSliceEditor OpenNineSliceEditor(int nodeId)
        {
            if (!CanAct()) return null;
            if (!_rows.TryGetValue(nodeId, out var row)) { ShowError("此节点不在当前图片审核范围内。"); return null; }
            CloseNineSliceEditor();
            _analysisSchedule?.Pause();
            ClearPreview();
            try
            {
                var options = CaptureOptions();
                // 解码器预检覆盖单图、压缩原文件及临时副本；编辑器只持有本张 Original。
                var raw = options.Snapshot();
                raw.AutoNineSlice = false;
                raw.NodeSettings = new PsdImageExportState(new[]
                {
                    new KeyValuePair<int, PsdImageNodeSettings>(nodeId,
                        new PsdImageNodeSettings(nineSliceMode: PsdImageNineSliceMode.Disabled))
                });
                var sprite = _resolveSprite?.Invoke(row.Node.SpriteId);
                PsdImageDecodeService.CheckReadBudget(_plan, row.Node, sprite, RetainedBytes);
                string sourceStamp = EditorSourceStamp(row.Node, sprite);
                _editorSourceRetainedBytes = checked(sourceStamp.Length * 2L + 1024);
                var decoded = PsdImageDecodeService.Read(_plan, row.Node, raw, _ => sprite, RetainedBytes);
                if (EditorSourceStamp(row.Node, sprite) != sourceStamp)
                    throw new InvalidOperationException("读取期间图片来源已变化，请重新打开九宫格编辑。");
                var original = decoded.Original;
                long pixels = original.Rgba.LongLength;
                if (pixels > PsdImageExportSession.MaximumSingleImagePixelBytes ||
                    checked(RetainedBytes + pixels * 3) > PsdImageExportSession.MaximumRetainedPixelBytes)
                    throw new InvalidOperationException("九宫格编辑超过单图 64 MiB / 总 128 MiB 内存预算。");
                decoded = null;
                _nineSliceEditor = new PsdImageNineSliceEditor(original, options.NodeSettings.Get(nodeId), options.AutoNineSlice,
                    (mode, border) =>
                    {
                        if (!CanAct()) throw new InvalidOperationException(_error);
                        var currentSprite = _resolveSprite?.Invoke(row.Node.SpriteId);
                        if (EditorSourceStamp(row.Node, currentSprite) != sourceStamp)
                            throw new InvalidOperationException("图片来源、切片或导入设置已变化，请取消后重新打开九宫格编辑。");
                        if (mode == PsdImageNineSliceMode.Manual &&
                            ((long)border.Left + border.Right >= original.Width || (long)border.Bottom + border.Top >= original.Height))
                            throw new InvalidOperationException("手动 Border 必须为原图保留至少一个中心像素。");
                        var before = _options.NodeSettings.Get(nodeId);
                        SetNode(nodeId, new PsdImageNodeSettings(before.ResourceName, mode, border, before.VisualReuse));
                        CloseNineSliceEditor();
                        ClearPreview();
                        InvalidateImageReuseReview();
                        RefreshReuse(row);
                        ScheduleAnalysis(0);
                    }, () =>
                    {
                        CloseNineSliceEditor();
                        if (_analysis == null) ScheduleAnalysis();
                    });
                if (RetainedBytes > PsdImageExportSession.MaximumRetainedPixelBytes)
                    throw new InvalidOperationException("九宫格编辑超过总 128 MiB 内存预算。");
                _nineSliceEditor.AddToClassList("image-export-editor");
                _nineSliceRow = row;
                row.Root.AddToClassList("image-export-editing");
                UpdateCardLayout();
                row.Original.AddToClassList("image-export-hidden");
                var editor = _nineSliceEditor;
                EventCallback<GeometryChangedEvent> reveal = null;
                reveal = evt =>
                {
                    if (evt.target != editor) return;
                    editor.UnregisterCallback(reveal);
                    rootVisualElement.schedule.Execute(() =>
                    {
                        if (_nineSliceEditor == editor && editor.panel != null)
                            rootVisualElement.Q<ScrollView>("settingsScroll").ScrollTo(editor);
                    });
                };
                editor.RegisterCallback(reveal);
                row.Root.Insert(row.Root.IndexOf(row.Original) + 1, editor);
                ShowError("");
                return _nineSliceEditor;
            }
            catch (Exception exception)
            {
                CloseNineSliceEditor();
                ShowError("无法编辑九宫格：" + exception.Message);
                return null;
            }
        }

        private void CloseNineSliceEditor()
        {
            var editor = _nineSliceEditor;
            _nineSliceEditor = null;
            _editorSourceRetainedBytes = 0;
            _nineSliceRow?.Original.RemoveFromClassList("image-export-hidden");
            _nineSliceRow?.Root.RemoveFromClassList("image-export-editing");
            _nineSliceRow = null;
            UpdateCardLayout();
            if (editor == null) return;
            editor.RemoveFromHierarchy();
            editor.Dispose();
        }

        private string EditorSourceStamp(PsdPrefabNode node, Sprite sprite)
        {
            string document = AssetDatabase.GUIDToAssetPath(_plan.AssetGuid);
            string image = sprite == null ? "" : AssetDatabase.GetAssetPath(sprite);
            if (sprite != null && string.IsNullOrEmpty(image)) image = AssetDatabase.GetAssetPath(sprite.texture);
            var rect = sprite == null ? default : sprite.rect;
            return SourceFileStamp(document) + "|" + (string.IsNullOrEmpty(image) || image == document ? "" : SourceFileStamp(image)) +
                "|" + node.Id + "|" + string.Join(",", new[] { rect.x, rect.y, rect.width, rect.height }
                    .Select(value => value.ToString("R", CultureInfo.InvariantCulture)));
        }

        private static string SourceFileStamp(string path)
        {
            string guid = AssetDatabase.AssetPathToGUID(path);
            if (string.IsNullOrEmpty(guid) || AssetDatabase.GUIDToAssetPath(guid) != path)
                throw new InvalidOperationException("图片来源 GUID 或路径已失效。");
            string HashFile(string file)
            {
                // 元数据也不能通过重解析点绕过原文件来源约束。
                for (string current = Path.GetFullPath(file); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidOperationException("图片来源不能经过符号链接或重解析路径。");
                using var sha = SHA256.Create();
                using var stream = File.OpenRead(file);
                return Convert.ToBase64String(sha.ComputeHash(stream));
            }
            var importer = AssetImporter.GetAtPath(path);
            string importJson = importer == null ? "" : EditorJsonUtility.ToJson(importer);
            using var hash = SHA256.Create();
            string importHash = Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(importJson)));
            return path + ":" + guid + ":" + HashFile(path) + ":" +
                (File.Exists(path + ".meta") ? HashFile(path + ".meta") : "") + ":" + importHash;
        }

        private void ScheduleThumbnails()
        {
            if (_closed || !_guiReady || _loadingThumbnails) return;
            _previewSchedule?.Pause();
            _previewSchedule = rootVisualElement.schedule.Execute(LoadVisibleThumbnails);
        }

        private void LoadVisibleThumbnails()
        {
            if (_closed || !_guiReady || !HasCurrentContext() || _analyzing) return;
            var scroll = rootVisualElement.Q<ScrollView>("settingsScroll");
            Rect viewport = scroll.contentViewport.worldBound;
            if (viewport.width <= 0 || viewport.height <= 0) return;
            _loadingThumbnails = true;
            bool more = false;
            int loaded = 0, visibleCount = 0;
            try
            {
                var options = CaptureOptions();
                foreach (var row in _rows.Values)
                {
                    bool visible = row.Original.worldBound.Overlaps(viewport);
                    if (!visible) { row.Original.image = null; continue; }
                    // 单个超大视区也不能使 48 项 LRU 在同一批可见卡片之间无限驱逐。
                    if (++visibleCount > 48) { row.Original.image = null; continue; }
                    if (row.RenderSkipped || row.Original.image != null || row.PreviewFailed) continue;
                    if (loaded >= 2) { more = true; continue; }
                    try
                    {
                        row.Original.image = _cardCache.GetOrLoad(_plan, row.Node, options, _resolveSprite,
                            RetainedBytes - _cardCache.RetainedBytes);
                    }
                    catch (Exception exception)
                    {
                        row.PreviewFailed = true;
                        row.PreviewError.text = "原图预览失败：" + exception.Message;
                    }
                    loaded++;
                }
            }
            finally { _loadingThumbnails = false; }
            if (more) _previewSchedule = rootVisualElement.schedule.Execute(LoadVisibleThumbnails).StartingIn(16);
        }

        private void ClearThumbnails()
        {
            _previewSchedule?.Pause();
            foreach (var row in _rows.Values) { row.Original.image = null; row.PreviewFailed = false; row.PreviewError.text = ""; }
            _cardCache.Clear();
            ScheduleThumbnails();
        }

        private void RefreshSourceMode()
        {
            var summary = rootVisualElement.Q<Label>("exportSettingsSummary");
            if (summary != null)
                summary.text = _options.UsePng
                    ? "PNG · 自动九宫格：" + (_options.AutoNineSlice ? "开启" : "关闭")
                    : "直接引用 PSD Sprite（快速调试） · 不生成 PNG";
            if (!_options.UsePng || _options.SolidFillPolicy == PsdSolidFillPolicy.Disabled)
                rootVisualElement.Q<Toggle>("simplifyRoundedShapes")?.AddToClassList("image-export-hidden");
        }

        public bool LocateImageNodes(int nodeId, bool allUsers = false)
        {
            if (!CanAct()) return false;
            if (_locateNodes == null) { ShowError("此入口未连接 PSD 工作台，无法定位图层。"); return false; }
            if (!_rows.ContainsKey(nodeId)) { ShowError("此节点不在当前图片审核范围内。"); return false; }
            try
            {
                int[] ids = { nodeId };
                if (allUsers && _options.UsePng && _options.Deduplicate)
                {
                    if (!ReviewReady) throw new InvalidOperationException("请等待当前复用分析完成后，再定位全部使用节点。");
                    if (_review.IsBlocked(nodeId)) throw new InvalidOperationException("复用关系已失效，请先定位本节点或重新指定来源。");
                    var reviewed = new HashSet<int>(_analysis?.ReviewPlan.Images.Keys ?? Enumerable.Empty<int>());
                    string RootOf(int id)
                    {
                        var special = reviewed.Contains(id) ? _review.SpecialOf(id) : _options.NodeSettings.Get(id).VisualReuse;
                        // 外部资源的 file ID 不是 PSD 节点 ID，不能拿它定位本 PSD 的同号节点。
                        if (special != null && special.IsAsset)
                            return "asset:" + special.SourceAssetGuid + ":" + special.SourceAssetFileId;
                        int source = reviewed.Contains(id) ? _review.SourceOf(id) ?? special?.SourceId ?? id : special?.SourceId ?? id;
                        return "node:" + source;
                    }
                    string sourceKey = RootOf(nodeId);
                    ids = _plan.Nodes.Where(node => node.IsImage && !_review.IsBlocked(node.Id) && RootOf(node.Id) == sourceKey)
                        .Select(node => node.Id).Distinct().ToArray();
                }
                _locateNodes(Array.AsReadOnly(ids), nodeId);
                ShowError("");
                return true;
            }
            catch (Exception exception)
            {
                ShowError("定位失败：" + exception.Message);
                return false;
            }
        }

        public PsdImageExportOptionsWindow OpenExportSettings()
        {
            if (!CanAct()) return null;
            if (_settingsWindow != null)
            {
                _settingsWindow.Focus();
                return _settingsWindow;
            }
            _analysisSchedule?.Pause();
            if (_analysis == null) _resumeAnalysisAfterSettings = true;
            int version = _settingsVersion;
            Func<bool> current = () => version == _settingsVersion && _guiReady &&
                !_submitting && !_submitted && !_saving && HasCurrentContext();
            _settingsWindow = PsdImageExportOptionsWindow.Open(CaptureOptions(), globals =>
            {
                if (!current()) throw new InvalidOperationException("父窗口设置已变化，请重新打开导出设置。");
                // 只替换全局选项，保留子窗口打开后继续编辑的所有节点草稿。
                var latest = CaptureOptions();
                if (latest.SimilarityThreshold != globals.SimilarityThreshold ||
                    latest.SimilarityFingerprintSize != globals.SimilarityFingerprintSize)
                    _review.ResetUnconfirmedSuggestions(latest);
                var merged = globals.Snapshot();
                merged.NodeSettings = latest.NodeSettings;
                _options = merged;
                _settingsVersion++;
                CloseNineSliceEditor();
                ClearPreview();
                ClearThumbnails();
                RefreshSourceMode();
                ValidateNames();
                InvalidateImageReuseReview();
                if (!NeedsImageAnalysis) RenderSourceIssues();
                ScheduleAnalysis();
                foreach (var row in _rows.Values) RefreshReuse(row);
                ShowError("");
            }, current, _plan.RootName);
            return _settingsWindow;
        }

        private void InvalidateExportSettings()
        {
            _settingsVersion++;
            if (_settingsWindow != null) _settingsWindow.Close();
            _settingsWindow = null;
        }

        public PsdImageReuseReviewWindow OpenImageReuseReview(string resourceName = null)
        {
            if (_reuseWindow != null && !_reuseWindow.IsApplied)
            {
                if (resourceName != null && !_reuseWindow.SelectResource(resourceName))
                {
                    ShowError("没有对应的图片复用候选组。");
                    return null;
                }
                _reuseWindow.Focus();
                return _reuseWindow;
            }
            if (!CanAct()) return null;
            var options = CaptureOptions();
            if (!options.UsePng || !options.Deduplicate)
            {
                ShowError("图片复用审核要求开启独立 PNG 和感知去重。");
                return null;
            }
            InvalidateImageReuseReview();
            PsdImageReuseAnalysisSession analysis = null;
            try
            {
                analysis = AnalyzeImages(options);
                if (analysis.ReviewPlan.Groups.Count == 0)
                    throw new InvalidOperationException("没有需要人工审核的感知匹配或命名冲突，可正常独立导出。");
                var window = ShowReuseReview(analysis, resourceName, false);
                analysis = null;
                return window;
            }
            catch (Exception exception) { ShowError("无法分析图片复用：" + exception.Message); return null; }
            finally { analysis?.Dispose(); }
        }

        private PsdImageReuseAnalysisSession AnalyzeImages(PsdImageExportOptions options)
        {
            _analyzing = true;
            Stage = PsdImageExportStage.Analyzing;
            int version = _reuseVersion;
            RefreshAvailability();
            try
            {
                return PsdImageReuseAnalysisSession.Analyze(_plan, options, _resolveSprite, _imageIds,
                    () => version == _reuseVersion && HasCurrentContext(),
                    (message, progress) => EditorUtility.DisplayCancelableProgressBar("PSD 图片复用分析", message, progress),
                    RetainedBytes, _review.AnalysisDependencies, partialReview: true);
            }
            finally
            {
                _analyzing = false;
                Stage = PsdImageExportStage.Editing;
                EditorUtility.ClearProgressBar();
            }
        }

        private PsdImageReuseReviewWindow ShowReuseReview(PsdImageReuseAnalysisSession analysis, string resourceName, bool continueExport)
        {
            int version = _reuseVersion;
            _reuseWindow = PsdImageReuseReviewWindow.Open(_plan, analysis, resourceName, _resolveSprite,
                () => version == _reuseVersion && _guiReady && !_saving && !_submitting && !_submitted && HasCurrentContext(),
                CaptureOptions, state => ApplyReviewedState(state, continueExport),
                () => RetainedBytes,
                continueExport, () =>
                {
                    if (version != _reuseVersion) return;
                    _reuseWindow = null;
                    _awaitingReview = false;
                    Stage = PsdImageExportStage.Editing;
                    RefreshAvailability();
                });
            _awaitingReview = continueExport;
            if (continueExport) Stage = PsdImageExportStage.AwaitingReview;
            RefreshAvailability();
            return _reuseWindow;
        }

        private void ApplyReviewedState(PsdImageExportState state, bool continueExport)
        {
            if (!HasCurrentContext() || _saving || _submitting || _submitted)
                throw new InvalidOperationException("父草稿或文档已过期，不能应用审核。");
            var latest = CaptureOptions();
            latest.NodeSettings = state;
            _options = latest;
            _review = new PsdImageReviewDraft();
            _analysis?.Dispose();
            _analysis = null;
            _analysisDisplayed = false;
            foreach (var row in _rows.Values)
            {
                row.Name.SetValueWithoutNotify(state.Get(row.Node.Id).ResourceName);
                RefreshReuse(row);
            }
            _awaitingReview = false;
            Stage = PsdImageExportStage.Editing;
            ClearPreview();
            ValidateNames();
            ShowError("");
            if (continueExport) CommitExport();
            else { ScheduleAnalysis(); RefreshAvailability(); }
        }

        public bool CancelVisualReuse(int nodeId)
        {
            if (!CanAct()) return false;
            if (_review.ClearSpecial(nodeId) || (_analysis != null && _review.SetSource(nodeId, null)))
            {
                ClearPreview();
                if (_analysis == null)
                {
                    var before = _options.NodeSettings.Get(nodeId);
                    SetNode(nodeId, new PsdImageNodeSettings(before.ResourceName, before.NineSliceMode, before.Border));
                    ScheduleAnalysis(0);
                }
                foreach (var item in _rows.Values) RefreshReuse(item);
                ValidateNames();
                ShowError("");
                return true;
            }
            var settings = _options.NodeSettings.Get(nodeId);
            if (settings.VisualReuse == null) return false;
            SetNode(nodeId, new PsdImageNodeSettings(settings.ResourceName, settings.NineSliceMode, settings.Border));
            _review = new PsdImageReviewDraft();
            InvalidateImageReuseReview();
            if (_rows.TryGetValue(nodeId, out var row)) RefreshReuse(row);
            ClearPreview();
            ScheduleAnalysis();
            return true;
        }

        private void RefreshReuse(Row row)
        {
            int id = row.Node.Id;
            var settings = _options.NodeSettings.Get(id);
            PsdSolidColorFill fill = default;
            if (_analysis?.SolidFills.TryGetValue(id, out fill) == true)
            {
                row.Reuse.text = fill.Rounded ? "纯色 Image · 圆角已简化 · 无 Sprite" : "纯色 Image · 无 Sprite";
                row.Reuse.tooltip = $"按 PSD 矢量边界绘制：{fill.Bounds.Width:F2} × {fill.Bounds.Height:F2} px；当前色块仅用于显示颜色。";
                foreach (var control in new VisualElement[] { row.Source, row.MakeSource, row.CancelReuse, row.Candidates, row.Border })
                    control.AddToClassList("image-export-hidden");
                return;
            }
            var groups = _analysis?.ReviewPlan?.Groups;
            var group = groups?.FirstOrDefault(item => item.MemberIds.Contains(id));
            int number = group == null ? 0 : groups.ToList().IndexOf(group) + 1;
            var special = _review.SpecialOf(id) ?? (_analysis == null ? settings.VisualReuse : null);
            if (special != null && !special.IsAsset && !special.IsSlicedReuse) special = null;
            int? source = special == null ? (_analysis != null ? _review.SourceOf(id) : settings.VisualReuse?.SourceId) : null;
            var candidates = _analysis?.GetCandidates(id);
            var current = special == null ? null : candidates?.FirstOrDefault(candidate => candidate.Reuse.Equals(special));
            var suggestion = _analysis != null ? _review.DefaultCandidateOf(id) : null;
            bool pending = special == null && suggestion != null && !_review.IsBlocked(id) &&
                _review.CandidateSelectionIssue(suggestion).Length == 0;
            bool isSource = group != null && group.MemberIds.Any(member => _review.SourceOf(member) == id);
            bool reused = source.HasValue || special != null;
            row.Reuse.text = (number == 0 ? "" : $"I{number} · ") +
                (_review.IsBlocked(id) ? "旧关系失效 · 请重新决定" :
                    current != null ? (current == suggestion ? "默认 · " : "当前 · ") + CandidateTitle(current) :
                    pending ? "待确认：九宫格复用\n" + CandidateTitle(suggestion) :
                    special != null ? (special.IsAsset ? "引 → 外部资源" : $"引 → ID {special.SourceId} · 九宫格") :
                    source.HasValue ? $"引 → ID {source.Value}" : isSource ? "源" : "独立");
            row.Reuse.tooltip = current != null ? CandidateTitle(current) :
                pending ? CandidateTitle(suggestion) + "，未确认则保持独立。" :
                group?.Summary ?? "每张卡片始终显示自己的原始像素，复用不改变节点布局。";
            row.Root.EnableInClassList("image-export-source", isSource);
            row.Root.EnableInClassList("image-export-reference", reused);
            row.Root.EnableInClassList("image-export-independent", !reused && !isSource);
            row.Root.EnableInClassList("image-export-stale", _review.IsBlocked(id));
            row.Root.EnableInClassList("image-export-pending", pending);
            row.Name.EnableInClassList("image-export-hidden", reused && !_review.IsBlocked(id));
            row.CancelReuse.EnableInClassList("image-export-hidden", !reused && !pending && settings.VisualReuse == null && !_review.IsBlocked(id));
            row.MakeSource.EnableInClassList("image-export-hidden", group == null);
            row.Source.EnableInClassList("image-export-hidden", group == null);
            row.Border.EnableInClassList("image-export-hidden", settings.NineSliceMode == PsdImageNineSliceMode.Inherit);
            row.Border.text = settings.NineSliceMode == PsdImageNineSliceMode.Manual ? "已设九宫格" :
                settings.NineSliceMode == PsdImageNineSliceMode.Disabled ? "九宫格已关闭" :
                settings.NineSliceMode == PsdImageNineSliceMode.Automatic ? "自动九宫格" : "";
            row.Border.tooltip = settings.NineSliceMode == PsdImageNineSliceMode.Manual
                ? $"手动 Border {settings.Border} · 仅拉伸，不裁像素" : "九宫格：" +
                    (settings.NineSliceMode == PsdImageNineSliceMode.Inherit ? "继承全局" :
                    settings.NineSliceMode == PsdImageNineSliceMode.Disabled ? "关闭" : "自动");
            if (group != null)
            {
                row.SourceIds = new List<int?> { null };
                row.SourceIds.AddRange(group.MemberIds.Where(member => member != id &&
                    _analysis.ReviewPlan.Images[id].Compatible(_analysis.ReviewPlan.Images[member])).Select(member => (int?)member));
                if (source.HasValue && !row.SourceIds.Contains(source)) row.SourceIds.Add(source);
                row.Source.choices = row.SourceIds.Select(member => member.HasValue ? $"引用 ID {member.Value}" : "独立导出").ToList();
                int selected = row.SourceIds.IndexOf(source);
                row.Source.SetValueWithoutNotify(row.Source.choices[Math.Max(0, selected)]);
                if (special != null)
                {
                    row.Source.choices.Add("保留特殊来源（见候选）");
                    row.Source.SetValueWithoutNotify("保留特殊来源（见候选）");
                }
                row.Source.tooltip = source.HasValue
                    ? _analysis.ReviewPlan.Comparison(id, source.Value)?.Summary ?? "来源必须兼容原始尺寸、处理后尺寸及 Border；保存时完整复核。"
                    : "逐项选择可兼容的独立来源，不允许引用链。";
            }
            RefreshCandidates(row, special, !reused && !pending && !_review.IsBlocked(id));
        }

        private void InvalidateImageReuseReview()
        {
            ClearPreview();
            _awaitingReview = false;
            if (Stage == PsdImageExportStage.AwaitingReview) Stage = PsdImageExportStage.Editing;
            _reuseVersion++;
            if (_reuseWindow != null) _reuseWindow.Invalidate();
            _reuseWindow = null;
            _analysisSchedule?.Pause();
            _analysis?.Dispose();
            _review.InvalidateAnalysis();
            _analysis = null;
            _analysisDisplayed = false;
            RefreshGroupActions();
            var status = rootVisualElement.Q<Label>("analysisStatus");
            if (status != null) status.text = "草稿已变化，旧分析失效，正在等待重新分析。";
        }

        private bool ValidateNames()
        {
            RefreshGroupActions();
            bool valid = true;
            foreach (var row in _rows.Values)
            {
                if (_analysis?.SolidFills.ContainsKey(row.Node.Id) == true || _analysis?.BlockedImages.ContainsKey(row.Node.Id) == true)
                {
                    row.Error.text = "";
                    continue;
                }
                bool reused = _analysis != null && (_review.SourceOf(row.Node.Id).HasValue ||
                    _review.SpecialOf(row.Node.Id) != null) && !_review.IsBlocked(row.Node.Id);
                bool accepted = reused || PsdImageNameRules.Validate(row.Name.value, out _);
                string reason = "";
                if (!accepted) PsdImageNameRules.Validate(row.Name.value, out reason);
                bool needsSourceName = _analysis?.ReviewPlan?.Groups.Any(group => group.MemberIds.Any(
                    member => _review.SourceOf(member) == row.Node.Id)) == true;
                row.Error.text = _options.UsePng && !accepted
                    ? (needsSourceName ? "建议复用，源图待命名。" : string.IsNullOrEmpty(row.Name.value) ? "未知，待命名。" : reason)
                    : "";
                if (!accepted) valid = false;
            }
            return !_options.UsePng || valid;
        }

        public void ShowSelection(IEnumerable<int> selectedIds)
        {
            _selectedIds = new HashSet<int>(selectedIds ?? Enumerable.Empty<int>());
            foreach (var row in _rows.Values)
                row.Root.EnableInClassList("image-export-selected", _selectedIds.Contains(row.Node.Id));
            var first = _rows.Values.FirstOrDefault(row => _selectedIds.Contains(row.Node.Id));
            if (first != null) rootVisualElement.Q<ScrollView>("settingsScroll")?.ScrollTo(first.Root);
            ScheduleThumbnails();
        }

        public void ApplyModeToSelection(PsdImageNineSliceMode mode)
        {
            if (!Enum.IsDefined(typeof(PsdImageNineSliceMode), mode)) throw new ArgumentOutOfRangeException(nameof(mode));
            if (!CanAct()) return;
            foreach (var row in _rows.Values.Where(row => _selectedIds == null || _selectedIds.Contains(row.Node.Id)))
            {
                var before = _options.NodeSettings.Get(row.Node.Id);
                SetNode(row.Node.Id, new PsdImageNodeSettings(before.ResourceName, mode, before.Border, before.VisualReuse));
                RefreshReuse(row);
            }
            CloseNineSliceEditor();
            InvalidateImageReuseReview();
            ClearPreview();
            ScheduleAnalysis();
        }

        public PsdImageExportOptions CaptureOptions()
        {
            if (_options == null) throw new InvalidOperationException("图片设置窗口尚未初始化。");
            return _options.Snapshot();
        }

        public bool SaveSettings() => ConfirmAndSave(false);

        public bool Submit() => ConfirmAndSave(true);

        private bool CommitExport() => ConfirmAndSave(true);

        private bool ConfirmAndSave(bool export)
        {
            if (!CanAct()) return false;
            if (export && _export == null) { ShowError("此入口仅用于保存节点设置，不执行导出。"); return false; }
            if (_nineSliceEditor != null)
            {
                ShowError("请先应用或取消当前九宫格编辑，再确认保存。");
                return false;
            }
            var options = CaptureOptions();
            try
            {
                options.PrefabRoot = PsdPrefabExportDestination.NormalizeRoot(options.PrefabRoot);
                if (export && RedirectToPrefabReview(options)) return false;
                if (options.UsePng) ValidatePaths(options);
            }
            catch (Exception exception) { ShowError(exception.Message); return false; }
            if (NeedsImageAnalysis && (_analysis == null || !_analysisDisplayed))
            {
                if (!PrepareInlineReview()) return false;
                if (options.Deduplicate)
                {
                    Stage = PsdImageExportStage.AwaitingReview;
                    ShowError("相似分析已展示在本页，请检查源 / 引 / 独立后再次点击保存或导出。尚未保存。");
                    return false;
                }
            }
            if (export && _analysis?.BlockedImages.Keys.Any(id => _imageIds == null || _imageIds.Contains(id)) == true)
            {
                ShowError("未导出：请先处理上方列出的阻塞图层。已保留其他图片的审核草稿。");
                return false;
            }
            if (!ValidateNames()) { ShowError("请先为独立图片和复用源填写合法的英文资源名。"); return false; }
            InvalidateExportSettings();
            _submitting = true;
            Stage = PsdImageExportStage.Validating;
            bool persisted = false;
            try
            {
                var frozen = options.Snapshot();
                if (frozen.UsePng && frozen.Deduplicate)
                {
                    _analysis.Revalidate(options, RetainedBytes - _analysis.RetainedMetadataBytes);
                    frozen.NodeSettings = _review.Confirm(options);
                }
                else if (frozen.UsePng && frozen.NodeSettings.Nodes.Any(pair => pair.Value.VisualReuse != null &&
                    (_imageIds == null || _imageIds.Contains(pair.Key)) && _analysis?.SolidFills.ContainsKey(pair.Key) != true &&
                    _plan.Nodes.Any(node => node.IsImage && node.Id == pair.Key)))
                    throw new InvalidOperationException("当前导出范围存在旧视觉复用关系；请开启感知去重重新审核，或取消关系。");
                if (!HasCurrentContext()) throw new InvalidOperationException("当前 PSD 文档已过期。");
                if (export && frozen.UsePng && _hasImageSource && !ConfirmRegisteredImages(frozen)) return false;
                if (export && !ConfirmDocumentMoves(frozen)) return false;
                if (!HasCurrentContext()) throw new InvalidOperationException("PSD 文档在确认迁移期间已变化，请重新审核。");
                if (export && RedirectToPrefabReview(frozen)) return false;
                _saving = true;
                try
                {
                    _repository.SaveOptions(_plan.AssetGuid, frozen, HasCurrentContext);
                    _options = frozen.Snapshot();
                    _options.RegisteredImageChoices = null;
                    persisted = true;
                }
                finally { _saving = false; }
                if (export)
                {
                    Stage = PsdImageExportStage.Exporting;
                    _export(frozen);
                    _submitted = true;
                    Stage = PsdImageExportStage.Completed;
                }
                ShowError("");
                return true;
            }
            catch (Exception exception)
            {
                ShowError((export ? "导出未完成：" : "保存失败，未应用本次设置：") + exception.Message);
                return false;
            }
            finally
            {
                _submitting = false;
                if (!_submitted) Stage = PsdImageExportStage.Editing;
                if (persisted)
                {
                    InvalidateImageReuseReview();
                    if (!_submitted) ScheduleAnalysis();
                }
                RefreshAvailability();
            }
        }

        private bool RedirectToPrefabReview(PsdImageExportOptions options)
        {
            if (_reviewInstead?.Invoke(options) != true) return false;
            ShowError(_reviewMessage?.Invoke() ?? "已转到 Prefab 差异审核；本次未保存图片设置或生成资源。", false);
            return true;
        }

        private bool ConfirmRegisteredImages(PsdImageExportOptions options)
        {
            var imageIds = _plan.Nodes.Where(node => node.RequiresSprite && (_imageIds == null || _imageIds.Contains(node.Id)) &&
                _analysis?.SolidFills.ContainsKey(node.Id) != true).Select(node => node.Id);
            PsdImageLibrary library = null;
            var results = PsdImageExportSession.PreviewRegisteredImages(_plan, options, imageIds, node =>
            {
                if (_analysis?.TryGetSourcePixels(node.Id, out var pixels) == true) return pixels;
                var decoded = PsdImageDecodeService.Read(_plan, node, options, _resolveSprite, RetainedBytes,
                    () => library ??= PsdImageExportSession.ReadRegisteredLibrary(_plan, options));
                var original = decoded.Original;
                return (PsdImageFingerprint.ComputeSourcePixels(original), original.Width, original.Height, decoded.Fingerprint);
            });
            foreach (var row in _rows.Values) row.RegisteredImage.Clear();
            var confirmed = new Dictionary<int, PsdRegisteredImageChoice>();
            var unresolved = new List<PsdRegisteredImageReview>();
            foreach (var review in results)
            {
                bool hasChoice = _registeredChoices.TryGetValue(review.Id, out var choice) && choice.Proof == review.Proof;
                if (review.State == PsdRegisteredImageState.SourceChanged && hasChoice) confirmed.Add(review.Id, choice);
                else if (review.State != PsdRegisteredImageState.UseBorder) unresolved.Add(review);
                if (!_rows.TryGetValue(review.Id, out var row)) continue;
                var panel = row.RegisteredImage;
                var message = new Label(review.Message) { tooltip = review.Path };
                message.AddToClassList(review.State == PsdRegisteredImageState.UseBorder ? "image-export-note" : "image-export-error");
                message.style.whiteSpace = WhiteSpace.Normal;
                panel.Add(message);
                if (review.State != PsdRegisteredImageState.SourceChanged) continue;
                panel.Add(new Label("现有 PNG（上方是当前 PSD 图层）"));
                var oldImage = new Image { sprite = AssetDatabase.LoadAssetAtPath<Sprite>(review.Path), scaleMode = ScaleMode.ScaleToFit };
                oldImage.style.height = 56;
                panel.Add(oldImage);
                var state = new Label(hasChoice ? ChoiceLabel(choice.Action) : "尚未选择");
                panel.Add(state);
                void Choose(PsdRegisteredImageAction action)
                {
                    _registeredChoices[review.Id] = new PsdRegisteredImageChoice(review.Proof, action);
                    state.text = ChoiceLabel(action);
                }
                panel.Add(new Button(() => Choose(PsdRegisteredImageAction.KeepExisting))
                    { text = "继续使用现有图片", name = "keepRegisteredImage_" + review.Id });
                panel.Add(new Button(() => Choose(PsdRegisteredImageAction.PublishNew))
                    { text = review.CanKeepBorder ? "按 PSD 生成新版" : "生成新版（旧边界不适用）", name = "publishRegisteredImage_" + review.Id });
            }
            options.RegisteredImageChoices = confirmed;
            if (unresolved.Count == 0) return true;
            foreach (var review in unresolved)
                if (_rows.TryGetValue(review.Id, out var row))
                {
                    rootVisualElement.Q<ScrollView>("settingsScroll")?.ScrollTo(row.Root);
                    break;
                }
            ShowError($"{unresolved.Count} 张已有图片需要处理。请检查对应卡片；未写入任何图片。");
            return false;
        }

        private static string ChoiceLabel(PsdRegisteredImageAction action) => action == PsdRegisteredImageAction.KeepExisting
            ? "待应用：继续使用现有图片" : "待应用：按 PSD 生成新版";

        private bool ConfirmDocumentMoves(PsdImageExportOptions options)
        {
            var ids = _analysis == null || _analysis.SolidFills.Count == 0 ? _imageIds : _plan.Nodes
                .Where(node => node.IsImage && (_imageIds == null || _imageIds.Contains(node.Id)) &&
                    !_analysis.SolidFills.ContainsKey(node.Id)).Select(node => node.Id).ToHashSet();
            var moves = PsdImageExportSession.PreviewDocumentMoves(_plan, options, ids, node =>
                _analysis?.ReviewPlan?.Images.TryGetValue(node.Id, out var image) == true
                    ? image.Fingerprint
                    : PsdImageDecodeService.Read(_plan, node, options, _resolveSprite, RetainedBytes).Fingerprint);
            if (moves.Count == 0) return true;
            const int shown = 12;
            string list = string.Join("\n", moves.Take(shown).Select(move =>
                $"{Path.GetFileName(move.From)}：{Path.GetFileName(Path.GetDirectoryName(move.From))} → {Path.GetFileName(Path.GetDirectoryName(move.To))}"));
            if (moves.Count > shown) list += $"\n另有 {moves.Count - shown} 项";
            return EditorUtility.DisplayDialog("图片目录跟随根节点",
                $"本次导出预计移动 {moves.Count} 张独立图片（保留 GUID，不覆盖已有资源）。\n\n{list}",
                "保存并导出", "取消");
        }

        internal static void ValidatePaths(PsdImageExportOptions options)
        {
            ValidateAssetFolder(options.ImageRoot, "图片根目录");
            ValidateAssetFolder(options.CommonRoot, "公共目录");
            foreach (string path in options.ReadOnlyCommonRoots ?? Array.Empty<string>()) ValidateAssetFolder(path, "只读搜索目录");
            string folder = options.DocumentFolder ?? "";
            if (folder.Length != 0 && (folder == "." || folder == ".." || folder.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0 || folder.Trim() != folder))
                throw new ArgumentException("文档目录必须是单个合法子目录名，不能包含路径或首尾空白。");
        }

        private static void ValidateAssetFolder(string path, string label)
        {
            if (string.IsNullOrWhiteSpace(path) || path != path.Trim() || path.Contains('\\') ||
                (path != "Assets" && !path.StartsWith("Assets/", StringComparison.Ordinal)) ||
                path.Split('/').Any(part => part.Length == 0 || part == "." || part == ".." || part.IndexOfAny(new[] { ':', '*', '?', '"', '<', '>', '|' }) >= 0))
                throw new ArgumentException(label + "必须是 Assets 内的规范目录，不能包含跳转、反斜杠或非法字符。");
        }

        private bool HasCurrentContext()
        {
            if (_closed || _plan == null || EditorApplication.isCompiling) return false;
            try { return _isCurrent == null || _isCurrent(); }
            catch { return false; }
        }

        private bool CanAct()
        {
            if (_closed) { ShowError("窗口已关闭。"); return false; }
            if (EditorApplication.isCompiling) { ShowError("正在编译，请等待编译完成后重新打开设置。"); return false; }
            if (!_guiReady) { ShowError("图片审核界面尚未就绪，请重新打开窗口。"); return false; }
            if (!HasCurrentContext()) { ShowError("当前 PSD 文档已过期，请重新打开图片设置。"); return false; }
            if (_submitting || _submitted || _saving || _analyzing || _awaitingReview)
            { ShowError("正在处理、等待审核或已经提交，请勿重复操作。"); return false; }
            return true;
        }

        private void RefreshAvailability()
        {
            bool available = !_submitting && !_submitted && !_saving && !_analyzing && !_awaitingReview && HasCurrentContext();
            if (available && _resumeAnalysisAfterSettings && _settingsWindow == null)
            {
                _resumeAnalysisAfterSettings = false;
                ScheduleAnalysis();
            }
            rootVisualElement.Q<Button>("saveSettings")?.SetEnabled(available);
            rootVisualElement.Q<Button>("submitExport")?.SetEnabled(available && _export != null);
            rootVisualElement.Q<Button>("openExportSettings")?.SetEnabled(available);
            rootVisualElement.Q<Button>("refreshImageReview")?.SetEnabled(available && NeedsImageAnalysis);
            rootVisualElement.Q<ScrollView>("settingsScroll")?.SetEnabled(available);
            if ((!HasCurrentContext() || _submitted) && _reuseWindow != null) InvalidateImageReuseReview();
            if (!available && _settingsWindow != null) InvalidateExportSettings();
        }

        private void ShowError(string message, bool isError = true)
        {
            _error = message ?? "";
            _messageIsError = isError;
            var label = rootVisualElement.Q<Label>("windowError");
            if (label == null) return;
            label.text = _error;
            label.EnableInClassList("image-export-error", isError && !string.IsNullOrEmpty(_error));
        }

        public bool Preview(int nodeId)
        {
            if (!CanAct()) return false;
            if (!_rows.TryGetValue(nodeId, out var row)) { ShowError("此节点不在当前图片审核范围内。"); return false; }
            ClearPreview();
            CloseNineSliceEditor();
            try
            {
                var options = CaptureOptions();
                var reuse = options.NodeSettings.Get(nodeId).VisualReuse;
                var special = _review.SpecialOf(nodeId) ?? (_analysis == null ? reuse : null);
                if (special != null && (special.IsAsset || special.IsSlicedReuse))
                {
                    if (!options.UsePng || !options.Deduplicate)
                        throw new InvalidOperationException("视觉复用要求独立 PNG 和感知去重。");
                    if (_analysis == null && !PrepareInlineReview()) return false;
                    if (_review.IsBlocked(nodeId)) throw new InvalidOperationException("旧复用关系已失效，请重新选择或清除。");
                    var candidate = _analysis.GetCandidates(nodeId).FirstOrDefault(item => item.Reuse.Equals(special));
                    if (candidate == null) throw new InvalidOperationException("已保存来源不在当前有效候选中，请重新分析或清除。");
                    return PreviewReuseCandidate(candidate);
                }
                if (reuse != null)
                {
                    if (!options.UsePng || !options.Deduplicate) throw new InvalidOperationException("视觉复用要求独立 PNG 和感知去重。");
                    var source = _plan.Nodes.FirstOrDefault(node => node.Id == reuse.SourceId && node.IsImage);
                    if (source == null || source.Id == nodeId || options.NodeSettings.Get(source.Id).VisualReuse != null)
                        throw new InvalidOperationException("复用源无效或形成引用链，请取消复用并重新复核。");
                    var targetImage = PsdImageReuseReviewWindow.ReadImage(_plan, row.Node, options, _resolveSprite, RetainedBytes + (_reuseWindow?.RetainedPixelBytes ?? 0));
                    var targetInfo = targetImage.Describe(nodeId, row.Node.Name, options.NodeSettings.Get(nodeId).ResourceName);
                    targetImage = null;
                    var sourceImage = PsdImageReuseReviewWindow.ReadImage(_plan, source, options, _resolveSprite, RetainedBytes + (_reuseWindow?.RetainedPixelBytes ?? 0) + 4096);
                    if (!targetInfo.Compatible(sourceImage.Describe(source.Id, source.Name, options.NodeSettings.Get(source.Id).ResourceName)) ||
                        targetInfo.Fingerprint != reuse.TargetFingerprint || sourceImage.Fingerprint != reuse.SourceFingerprint)
                        throw new InvalidOperationException("复用图片的像素或尺寸/Border 已变化，请取消复用并重新复核。");
                    AddPreview($"替代结果 · 源 ID {source.Id} · 最终 PNG", sourceImage.Result.Pixels);
                    rootVisualElement.Q<Label>("previewDiagnostic").text =
                        $"{row.Node.Name}（ID {nodeId}）复用源 {source.Name}（ID {source.Id}）的最终图片。仅共用 PNG，不修改 PSD、位置或尺寸；这里不显示目标原图。";
                    ShowError("");
                    RevealPreview();
                    return true;
                }
                PsdImagePixels original;
                if (options.UsePng)
                {
                    PsdImageReuseReviewWindow.CheckReadBudget(_plan, row.Node, _resolveSprite?.Invoke(row.Node.SpriteId),
                        RetainedBytes + (_reuseWindow?.RetainedPixelBytes ?? 0));
                    _pixelSource = new PsdImagePixelSource(_plan.AssetGuid, options.AllowUnverifiedEffects);
                    original = _pixelSource.Read(row.Node, _resolveSprite?.Invoke(row.Node.SpriteId));
                }
                else
                {
                    var sprite = _resolveSprite?.Invoke(row.Node.SpriteId);
                    if (sprite == null) throw new InvalidOperationException("PSD Sprite 预览缺少可用 Sprite。");
                    long bytes = checked((long)sprite.texture.width * sprite.texture.height * 4);
                    if (bytes > PsdImageExportSession.MaximumSingleImagePixelBytes ||
                        checked(RetainedBytes + bytes * 12) > PsdImageExportSession.MaximumRetainedPixelBytes)
                        throw new InvalidOperationException("预览超过单图 64 MiB / 总 128 MiB 内存预算。");
                    original = ReadSprite(sprite);
                }
                var settings = options.NodeSettings.Get(nodeId);
                var result = PsdImageNineSliceProcessor.Process(original, settings.NineSliceMode, options.AutoNineSlice, settings.Border);
                bool compressed = result.Pixels.Width <= original.Width && result.Pixels.Height <= original.Height &&
                    (result.Pixels.Width < original.Width || result.Pixels.Height < original.Height);
                if (compressed)
                {
                    AddPreview("原尺寸图片", original);
                    AddPreview("压缩 PNG", result.Pixels);
                    AddPreview("原尺寸还原", PsdImageNineSliceProcessor.Restore(result, original.Width, original.Height));
                }
                else AddPreview("图片预览", original);
                string comparison = compressed
                    ? "以下是同一节点的原尺寸、压缩 PNG 与原尺寸还原对比，不是三个节点或三份导出产物。"
                    : settings.NineSliceMode == PsdImageNineSliceMode.Manual && !result.Border.IsZero
                        ? "仅设置手动 Border，未裁剪或缩小 PNG；只显示一张原尺寸图片。"
                        : "图片尺寸未压缩，只显示一张图片。";
                string diagnostics = _pixelSource == null ? "" : string.Join("\n", _pixelSource.Diagnostics);
                rootVisualElement.Q<Label>("previewDiagnostic").text = $"{row.Node.Name}：{result.Diagnostic}\n{comparison}\n{diagnostics}";
                ShowError("");
                RevealPreview();
                return true;
            }
            catch (Exception exception) { ClearPreview(); ShowError("预览失败：" + exception.Message); return false; }
            finally { _pixelSource?.Dispose(); _pixelSource = null; }
        }

        private void RevealPreview()
        {
            rootVisualElement.Q<Foldout>("previewDetails").value = true;
            var cards = rootVisualElement.Q("previewCards");
            Action reveal = () =>
            {
                if (!_closed && cards.panel != null && _textures.Count > 0)
                    rootVisualElement.Q<ScrollView>("settingsScroll").ScrollTo(cards);
            };
            _previewGeometry = _ =>
            {
                cards.UnregisterCallback(_previewGeometry);
                _previewGeometry = null;
                cards.schedule.Execute(reveal);
            };
            cards.RegisterCallback(_previewGeometry);
            cards.schedule.Execute(reveal);
        }

        private static PsdImagePixels ReadSprite(Sprite sprite)
        {
            var rect = sprite.rect;
            int width = Mathf.RoundToInt(rect.width), height = Mathf.RoundToInt(rect.height);
            var target = RenderTexture.GetTemporary(sprite.texture.width, sprite.texture.height, 0, RenderTextureFormat.ARGB32);
            var previous = RenderTexture.active;
            Texture2D texture = null;
            try
            {
                Graphics.Blit(sprite.texture, target);
                RenderTexture.active = target;
                texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
                texture.ReadPixels(rect, 0, 0);
                texture.Apply();
                return new PsdImagePixels(width, height, texture.GetRawTextureData());
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(target);
                if (texture != null) DestroyImmediate(texture);
            }
        }

        private void AddPreview(string title, PsdImagePixels pixels, long pendingBytes = 0)
        {
            if (checked(RetainedBytes + pendingBytes + pixels.Rgba.LongLength * 2) > PsdImageExportSession.MaximumRetainedPixelBytes)
                throw new InvalidOperationException("预览超过总 128 MiB 内存预算。");
            var texture = new Texture2D(pixels.Width, pixels.Height, TextureFormat.RGBA32, false)
            { name = "图片审核预览", hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point };
            _textures.Add(texture);
            texture.LoadRawTextureData(pixels.Rgba);
            texture.Apply();
            var card = new VisualElement();
            card.AddToClassList("image-export-preview-card");
            card.Add(new Label($"{title}：{pixels.Width} × {pixels.Height}"));
            var image = new Image { image = texture, scaleMode = ScaleMode.ScaleToFit };
            image.AddToClassList("image-export-preview-image");
            card.Add(image);
            rootVisualElement.Q("previewCards").Add(card);
        }

        private void ClearPreview()
        {
            _pixelSource?.Dispose();
            _pixelSource = null;
            var cards = rootVisualElement.Q("previewCards");
            if (_previewGeometry != null) cards?.UnregisterCallback(_previewGeometry);
            _previewGeometry = null;
            cards?.Clear();
            cards?.RemoveFromClassList("image-export-preview-pair");
            rootVisualElement.Q<Label>(PreviewMetricsName)?.RemoveFromHierarchy();
            var diagnostic = rootVisualElement.Q<Label>("previewDiagnostic");
            if (diagnostic != null) diagnostic.text = "尚未读取像素。预览只保留当前节点，修改九宫格或来源设置后请重新预览。";
            foreach (var texture in _textures) if (texture != null) DestroyImmediate(texture);
            _textures.Clear();
        }

        private void OnRepositoryChanged()
        {
            if (_saving || _closed) return;
            ReloadSettings();
        }

        private void OnUndoRedo()
        {
            if (!_saving && !_closed) ReloadSettings();
        }

        private void ReloadSettings()
        {
            if (_plan == null || _repository == null) return;
            InvalidateExportSettings();
            InvalidateImageReuseReview();
            try
            {
                CloseNineSliceEditor();
                CloseLargePreview();
                _review = new PsdImageReviewDraft();
                _cardCache.Clear();
                _initializedNames.Clear();
                _options = PsdImageExportSettings.instance.Capture(_plan.AssetGuid);
                _repository.Load(_plan.AssetGuid);
                _rows.Clear();
                CreateGUI();
            }
            catch (Exception exception) { ShowError("无法刷新图片设置：" + exception.Message); }
        }

        private void OnProjectChange()
        {
            if (_closed || !_guiReady || _submitted || _saving || _submitting || _analyzing) return;
            CloseLargePreview();
            foreach (var row in _rows.Values) { row.Original.image = null; row.PreviewFailed = false; row.PreviewError.text = ""; }
            InvalidateImageReuseReview();
            ScheduleThumbnails();
            ScheduleAnalysis();
        }

        private void OnDisable()
        {
            _closed = true;
            InvalidateExportSettings();
            InvalidateImageReuseReview();
            CloseLargePreview();
            _review = new PsdImageReviewDraft();
            _previewSchedule?.Pause();
            CloseNineSliceEditor();
            _cardCache.Dispose();
            EditorApplication.update -= RefreshAvailability;
            Undo.undoRedoPerformed -= OnUndoRedo;
            ClearPreview();
            if (_repository != null)
            {
                _repository.Changed -= OnRepositoryChanged;
                _repository.Dispose();
                _repository = null;
            }
        }
    }
}
