using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Presentation
{
    public sealed class PsdImageReuseReviewWindow : EditorWindow
    {
        private const string StylePath = "Assets/PsdUiWorkbench/Editor/Presentation/ImageExport/PsdImageExportWindow.uss";
        private PsdPrefabPlan _plan;
        private PsdImageReuseAnalysisSession _analysis;
        private PsdImageReuseReviewPlan _review;
        private Func<string, Sprite> _resolveSprite;
        private Func<bool> _isCurrent;
        private Func<PsdImageExportOptions> _capture;
        private Action<PsdImageExportState> _apply;
        private Action _cancelled;
        private Func<long> _otherRetainedBytes;
        private readonly Dictionary<int, int?> _decisions = new Dictionary<int, int?>();
        private readonly Dictionary<int, string> _names = new Dictionary<int, string>();
        private readonly Dictionary<string, int> _sources = new Dictionary<string, int>();
        private readonly HashSet<int> _excluded = new HashSet<int>();
        private readonly List<Texture2D> _textures = new List<Texture2D>();
        private readonly HashSet<int> _replaceSpecial = new HashSet<int>();
        private ListView _overview;
        private PsdImageReuseReviewGroup _group;
        private int? _comparisonTarget;
        private bool _closed, _invalid, _applied, _applying;
        private long _textureBytes;
        private string _error = "";
        public string Error => _error;
        public int PreviewTextureCount => _textures.Count;
        public bool IsApplied => _applied;
        public PsdImageReuseReviewPlan ReviewPlan => _review;
        internal long RetainedPixelBytes => _textureBytes + (_analysis?.RetainedMetadataBytes ?? 0);

        internal static PsdImageReuseReviewWindow Open(PsdPrefabPlan plan, PsdImageReuseAnalysisSession analysis,
            string resourceName, Func<string, Sprite> resolveSprite, Func<bool> isCurrent,
            Func<PsdImageExportOptions> capture, Action<PsdImageExportState> apply,
            Func<long> otherRetainedBytes, bool continueExport = false, Action cancelled = null)
        {
            var window = CreateInstance<PsdImageReuseReviewWindow>();
            try
            {
                window._plan = plan;
                window._analysis = analysis;
                window._review = analysis.ReviewPlan;
                window._resolveSprite = resolveSprite;
                window._isCurrent = isCurrent;
                window._capture = capture;
                window._apply = apply;
                window._cancelled = cancelled;
                window._otherRetainedBytes = otherRetainedBytes;
                window.ContinueExport = continueExport;
                window.InitializeChoices(false);
                window._group = window.FindGroup(resourceName) ?? window._review.Groups.FirstOrDefault();
                if (resourceName != null && window.FindGroup(resourceName) == null)
                    throw new InvalidOperationException("没有对应的图片复用候选组。");
                window.titleContent = new GUIContent("图片复用审核");
                window.minSize = new Vector2(680, 580);
                window.Show();
                return window;
            }
            catch
            {
                window.Close();
                throw;
            }
        }

        private bool ContinueExport { get; set; }

        private PsdImageReuseReviewGroup FindGroup(string value) => value == null ? null : _review.Groups.FirstOrDefault(group =>
            group.Key == value || group.MemberIds.Any(id => string.Equals(_review.Images[id].ResourceName, value, StringComparison.OrdinalIgnoreCase)));

        internal bool SelectResource(string resourceName)
        {
            var group = FindGroup(resourceName);
            if (group == null) return false;
            var field = rootVisualElement.Q<DropdownField>("reuseGroup");
            if (field != null) field.value = group.Key;
            else _group = group;
            return true;
        }

        private bool PreservesSpecial(int id)
        {
            var reuse = _analysis.Snapshot.NodeSettings.Get(id).VisualReuse;
            return reuse != null && (reuse.IsAsset || reuse.IsSlicedReuse) && !_replaceSpecial.Contains(id);
        }

        private void InitializeChoices(bool resetExisting)
        {
            foreach (var group in _review.Groups)
            {
                bool hasExisting = group.MemberIds.Any(id => _analysis.Snapshot.NodeSettings.Get(id).VisualReuse != null);
                int source = group.RecommendedSourceId ?? group.MemberIds[0];
                if (PreservesSpecial(source))
                    source = group.MemberIds.Where(id => !PreservesSpecial(id)).DefaultIfEmpty(source).First();
                _sources[group.Key] = source;
                foreach (int id in group.MemberIds)
                {
                    if (!_names.ContainsKey(id)) _names[id] = _review.Images[id].ResourceName;
                    var existing = _analysis.Snapshot.NodeSettings.Get(id).VisualReuse;
                    _decisions[id] = PreservesSpecial(id) ? null :
                        hasExisting && !resetExisting ? existing?.SourceId :
                        group.DefaultAction == PsdImageReuseReviewAction.Reuse && id != source ? source : (int?)null;
                }
                var existingSource = group.MemberIds.Select(id => _decisions[id]).FirstOrDefault(id => id.HasValue);
                if (hasExisting && !resetExisting && existingSource.HasValue && _review.Images.ContainsKey(existingSource.Value))
                    _sources[group.Key] = existingSource.Value;
            }
        }

        public void CreateGUI()
        {
            if (_plan == null || _closed) return;
            ClearTextures();
            rootVisualElement.Clear();
            var sheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(StylePath);
            if (sheet != null && !rootVisualElement.styleSheets.Contains(sheet)) rootVisualElement.styleSheets.Add(sheet);
            var root = new VisualElement();
            root.AddToClassList("image-export-root");
            rootVisualElement.Add(root);
            root.Add(new Label("图片复用审核：建议不等于确认") { name = "reuseTitle" });
            int suggestedReuse = _review.Groups.Count(group => group.DefaultAction == PsdImageReuseReviewAction.Reuse);
            var policy = _analysis.Snapshot;
            var note = new Label($"本批次 {_review.TargetIds.Count} 个导出目标，待审 {_review.Groups.Count} 组，其中建议复用 {suggestedReuse} 组、建议分开 {_review.Groups.Count - suggestedReuse} 组。采用 {policy.SimilarityFingerprintSize}×{policy.SimilarityFingerprintSize} 预乘 Alpha 感知指纹，全图 MAE ≤ {policy.SimilarityThreshold.ToString("G6", System.Globalization.CultureInfo.InvariantCulture)} 且通过 {PsdImageSimilarityEvaluator.BlockGridSize}×{PsdImageSimilarityEvaluator.BlockGridSize} 分块检查才建议复用（分块上限为全图阈值的 {PsdImageSimilarityEvaluator.BlockThresholdMultiplier:G6} 倍，最大 1）；确认后才整体应用。") { name = "reuseSummary" };
            note.text += "\n公共资源及尺寸适配决定保留原选择，不加入本窗口的批量默认操作；请在主卡片逐项预览和选择。";
            note.AddToClassList("image-export-note");
            root.Add(note);
            var bulk = new VisualElement();
            bulk.AddToClassList("image-export-line");
            bulk.AddToClassList("image-reuse-toolbar");
            bulk.Add(new Button(() => UseDefaultSuggestions()) { name = "reuseDefaults", text = "按默认建议全选（含重新复核已有记录）" });
            bulk.Add(new Button(() => SeparateAll()) { name = "reuseSeparateAll", text = "全部分开导出" });
            root.Add(bulk);
            _overview = new ListView
            {
                name = "reuseOverview", itemsSource = _review.Groups.ToList(), fixedItemHeight = 66,
                selectionType = SelectionType.Single,
                makeItem = () =>
                {
                    var button = new Button();
                    button.clicked += () => SelectResource((string)button.userData);
                    return button;
                },
                bindItem = (element, index) =>
                {
                    var group = _review.Groups[index];
                    var button = (Button)element;
                    button.text = OverviewText(group);
                    button.userData = group.Key;
                }
            };
            _overview.AddToClassList("image-reuse-overview");
            root.Add(_overview);
            var groups = new DropdownField("当前候选组", _review.Groups.Select(group => group.Key).ToList(), _group?.Key) { name = "reuseGroup" };
            groups.RegisterValueChangedCallback(evt =>
            {
                _group = _review.Groups.First(group => group.Key == evt.newValue);
                _comparisonTarget = null;
                LoadGroup();
            });
            root.Add(groups);
            var light = new Toggle("浅色对照底（取消为深色；透明 RGB 差异仍可能影响过滤边缘）") { name = "reuseLightBackground" };
            light.RegisterValueChangedCallback(evt => root.EnableInClassList("image-reuse-light", evt.newValue));
            root.Add(light);
            var scroll = new ScrollView { name = "reuseImages" };
            scroll.AddToClassList("image-export-scroll");
            root.Add(scroll);
            var confirmation = new Label { name = "reuseConfirmation" };
            confirmation.AddToClassList("image-export-warning");
            root.Add(confirmation);
            var error = new Label { name = "reuseError" };
            error.AddToClassList("image-export-error");
            root.Add(error);
            var actions = new VisualElement();
            actions.AddToClassList("image-export-actions");
            actions.Add(new Button(() => Apply()) { name = "applyVisualReuse", text = ContinueExport ? "确认应用并继续导出" : "确认全部审核结果（仅草稿）" });
            actions.Add(new Button(Close) { text = "取消，不应用本次选择" });
            root.Add(actions);
            LoadGroup();
        }

        private string OverviewText(PsdImageReuseReviewGroup group)
        {
            string recommended = group.DefaultAction == PsdImageReuseReviewAction.Reuse ? "建议复用" : "建议分开";
            int reuse = group.MemberIds.Count(id => _decisions[id].HasValue || PreservesSpecial(id));
            return $"{group.Key} · {group.MemberIds.Count} 节点 · {recommended} · 当前 {reuse} 项复用\n{group.Summary}";
        }
        private int GroupDecisionIndex()
        {
            var sources = _group.MemberIds.Select(id => _decisions[id]).Where(id => id.HasValue).Distinct().ToArray();
            return sources.Length == 0 ? 0 : sources.Length == 1 && sources[0] == _sources[_group.Key] ? 1 : -1;
        }

        private static string DecisionLabel(int? source, int currentSource) => !source.HasValue ? "独立导出" :
            source.Value == currentSource ? $"复用当前源 ID {source.Value}" : $"保留复用源 ID {source.Value}";


        private void LoadGroup()
        {
            ClearTextures();
            var scroll = rootVisualElement.Q<ScrollView>("reuseImages");
            if (scroll == null || _group == null) return;
            scroll.Clear();
            try
            {
                EnsureCurrent();
                var summary = new Label(_group.Summary) { name = "reuseDifference" };
                summary.AddToClassList("image-export-note");
                scroll.Add(summary);
                int source = _sources[_group.Key];
                var choice = new RadioButtonGroup("本组决策", new List<string> { "分开导出", "复用所选源图（可逐节点排除）" }) { name = "reuseDecision" };
                choice.SetValueWithoutNotify(GroupDecisionIndex());
                choice.RegisterValueChangedCallback(evt => { if (evt.newValue == 0) SeparateGroup(); else ChooseSource(source); });
                scroll.Add(choice);
                var members = new Foldout { text = "源图、节点选择与独立资源命名", value = true };
                scroll.Add(members);
                foreach (int id in _group.MemberIds)
                {
                    var image = _review.Images[id];
                    var row = new VisualElement();
                    row.AddToClassList("image-export-row");
                    string scope = _review.TargetIds.Contains(id) ? "" : " · 本次导出范围外（只审设置，不增加导出目标）";
                    row.Add(new Label($"{image.Name} · ID {id}{scope}"));
                    var name = new TextField("独立资源名") { name = "reuseResourceName_" + id, value = _names[id] };
                    name.RegisterValueChangedCallback(evt => { _names[id] = evt.newValue; UpdateSummary(); });
                    row.Add(name);
                    var choose = new Button(() => ChooseSource(id)) { name = "chooseReuseSource_" + id, text = id == source ? "当前对照源图" : "以此图为准" };
                    row.Add(choose);
                    choose.SetEnabled(!PreservesSpecial(id));
                    int? previousSource = _decisions[id];
                    var decisions = new List<string> { "独立导出" };
                    if (id != source) decisions.Add(DecisionLabel(source, source));
                    if (previousSource.HasValue && previousSource.Value != source)
                        decisions.Add(DecisionLabel(previousSource, source));
                    const string specialLabel = "保留特殊来源（主卡片审核）";
                    if (PreservesSpecial(id)) decisions.Add(specialLabel);
                    var decision = new DropdownField("当前决定", decisions, PreservesSpecial(id) ? specialLabel : DecisionLabel(previousSource, source))
                    { name = "reuseTarget_" + id };
                    decision.RegisterValueChangedCallback(evt =>
                    {
                        if (evt.newValue == specialLabel) return;
                        int? selected = evt.newValue == "独立导出" ? (int?)null :
                            evt.newValue == DecisionLabel(source, source) ? source : previousSource;
                        SetNodeSource(id, selected);
                    });
                    row.Add(decision);
                    row.Add(new Button(() => SetTargetReuse(id, false))
                    { name = "keepIndependent_" + id, text = "固定独立，不参与更换源图时的批量复用" });
                    var existing = _analysis.Snapshot.NodeSettings.Get(id).VisualReuse;
                    if (existing != null)
                    {
                        string origin = existing.IsAsset
                            ? "外部资源 " + AssetDatabase.GUIDToAssetPath(existing.SourceAssetGuid)
                            : "源 ID " + existing.SourceId;
                        row.Add(new Label("已有确认：" + origin + (existing.IsSlicedReuse ? " · 九宫格尺寸适配" : "") +
                            (PreservesSpecial(id) ? "；批量操作保留，修改请回主卡片；可逐项设为独立。" : "；本次确认后应用当前决定。")));
                    }
                    members.Add(row);
                }
                var targetIds = _group.MemberIds.Where(id => id != source).ToList();
                if (!_comparisonTarget.HasValue || !targetIds.Contains(_comparisonTarget.Value)) _comparisonTarget = targetIds.Cast<int?>().FirstOrDefault();
                if (targetIds.Count > 0)
                {
                    var target = new DropdownField("对照目标 ID", targetIds.Select(id => id.ToString()).ToList(), _comparisonTarget.Value.ToString()) { name = "reuseComparisonTarget" };
                    target.RegisterValueChangedCallback(evt => { _comparisonTarget = int.Parse(evt.newValue); LoadGroup(); });
                    scroll.Add(target);
                }
                var previews = new VisualElement { name = "reusePreviewCards" };
                scroll.Add(previews);
                AddImage(source);
                if (_comparisonTarget.HasValue)
                {
                    AddImage(_comparisonTarget.Value);
                    var comparison = _review.Comparison(source, _comparisonTarget.Value);
                    var targetImage = _review.Images[_comparisonTarget.Value];
                    string fallback = !_review.Images[source].Compatible(targetImage)
                        ? "尺寸、Border 或渲染语义不兼容，不能共用。"
                        : "该对尚无感知比较结果，请重新分析；不会根据像素指纹直接判定复用。";
                    var difference = new Label(comparison?.Summary ?? fallback);
                    difference.AddToClassList("image-export-note");
                    previews.Add(difference);
                }
                ShowError("");
            }
            catch (Exception exception) { ClearTextures(); ShowError("复核读取失败：" + exception.Message); }
            UpdateSummary();
        }

        private void AddImage(int id)
        {
            var node = _plan.Nodes.First(item => item.Id == id);
            if (PreservesSpecial(id))
            {
                var reuse = _analysis.Snapshot.NodeSettings.Get(id).VisualReuse;
                var candidate = _analysis.GetCandidates(id).FirstOrDefault(item => item.Reuse.Equals(reuse));
                if (candidate == null) throw new InvalidOperationException($"ID {id} 的已存特殊关系无法验证；请在节点设置中清除或回主卡片重新选择。");
                var preview = _analysis.ReadCandidatePreview(candidate, _textureBytes + OtherBytes());
                var specialCard = new VisualElement();
                specialCard.AddToClassList("image-export-section");
                specialCard.Add(new Label($"保留特殊来源 · {candidate.SourceName}\n{candidate.SourcePath}\n{candidate.Similarity.Summary}"));
                long pending = checked(preview.Original.Rgba.LongLength + preview.Replacement.Rgba.LongLength);
                AddTexturePair(specialCard, "目标原图", "reuseOriginal_" + id, preview.Original, pending);
                AddTexturePair(specialCard, "替代结果（目标原始几何）", "reuseReplacement_" + id, preview.Replacement, pending);
                rootVisualElement.Q("reusePreviewCards").Add(specialCard);
                return;
            }
            var image = PsdImageDecodeService.Read(_plan, node, _analysis.Snapshot, _resolveSprite, RetainedPixelBytes + OtherBytes());
            var previous = _review.Images[id];
            if (!previous.EqualsImage(image.Describe(id, previous.Name, previous.ResourceName)))
                throw new InvalidOperationException("图片像素指纹已变化，请重新分析。");
            var card = new VisualElement();
            card.AddToClassList("image-export-row");
            card.Add(new Label($"{node.Name} · ID {id} · 原始 {image.Original.Width}×{image.Original.Height} · PNG {image.Result.Pixels.Width}×{image.Result.Pixels.Height} · Border {image.Result.Border}"));
            AddTexturePair(card, "原图", "reuseOriginal_" + id, image.Original);
            if (image.Result.Pixels.Width != image.Original.Width || image.Result.Pixels.Height != image.Original.Height)
                card.Add(new Label("已按导出设置执行无损九宫格压缩；差异指标基于最终 PNG，下面为压缩结果。"));
            if (image.Result.IsSliced)
                AddTexturePair(card, "最终 PNG", "reuseProcessed_" + id, image.Result.Pixels);
            rootVisualElement.Q("reusePreviewCards").Add(card);
        }

        private void AddTexturePair(VisualElement card, string title, string name, PsdImagePixels pixels, long pendingBytes = 0)
        {
            long bytes = checked(pixels.Rgba.LongLength * 2);
            if (OtherBytes() + RetainedPixelBytes + pendingBytes + bytes > PsdImageExportSession.MaximumRetainedPixelBytes)
                throw new InvalidOperationException("图片复核超过总 128 MiB 预算，请缩小对照来源。");
            var texture = new Texture2D(pixels.Width, pixels.Height, TextureFormat.RGBA32, false)
            { name = "图片复用审核", hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point };
            _textures.Add(texture);
            _textureBytes += bytes;
            texture.LoadRawTextureData(pixels.Rgba);
            texture.Apply(false, true);
            var pair = new VisualElement();
            pair.AddToClassList("image-export-preview");
            var native = new VisualElement();
            native.Add(new Label(title + " · 原尺寸（1 图像像素 / UI 点）"));
            var original = new Image { image = texture, scaleMode = ScaleMode.ScaleToFit, name = name };
            original.AddToClassList("image-reuse-original");
            native.Add(original);
            pair.Add(native);
            var enlarged = new VisualElement();
            enlarged.Add(new Label("同一图片 · 点采样放大"));
            var zoom = new Image { image = texture, scaleMode = ScaleMode.ScaleToFit };
            zoom.AddToClassList("image-reuse-enlarged");
            enlarged.Add(zoom);
            pair.Add(enlarged);
            card.Add(pair);
        }

        public bool ChooseSource(int id)
        {
            try
            {
                EnsureEditable();
                if (!_group.MemberIds.Contains(id)) throw new InvalidOperationException("只能选择当前组中的源图。");
                if (PreservesSpecial(id)) throw new InvalidOperationException("此节点已有特殊复用，请先逐项设为独立，或回主卡片修改来源。");
                if (_analysis.Snapshot.NodeSettings.Get(id).VisualReuse != null && _decisions[id].HasValue)
                    throw new InvalidOperationException("源节点仍引用其他图片，请先在本次审核中分开；不允许引用链。");
                var source = _review.Images[id];
                if (_group.MemberIds.Any(target => target != id && !PreservesSpecial(target) && !_excluded.Contains(target) && !source.Compatible(_review.Images[target])))
                    throw new InvalidOperationException("原始尺寸、处理后尺寸、Border 和 IsSliced 必须一致；请先将不兼容节点设为分开导出。");
                _sources[_group.Key] = id;
                foreach (int target in _group.MemberIds.Where(target => !PreservesSpecial(target)))
                    _decisions[target] = target == id || _excluded.Contains(target) ? (int?)null : id;
                ShowError("");
                LoadGroup();
                return true;
            }
            catch (Exception exception) { ShowError(exception.Message); return false; }
        }

        public bool SetTargetReuse(int id, bool reuse) => SetNodeSource(id, reuse ? _sources[_group.Key] : (int?)null);

        private bool SetNodeSource(int id, int? source)
        {
            try
            {
                EnsureEditable();
                if (!_group.MemberIds.Contains(id)) throw new InvalidOperationException("只能修改当前组的节点。");
                if (source.HasValue && (source.Value == id || PreservesSpecial(source.Value) || !_review.Images.ContainsKey(source.Value) ||
                    !_review.Images[source.Value].Compatible(_review.Images[id])))
                    throw new InvalidOperationException("不能引用自身；原始尺寸、处理后尺寸、Border 和 IsSliced 必须一致。");
                _replaceSpecial.Add(id);
                _decisions[id] = source;
                if (source.HasValue) _excluded.Remove(id); else _excluded.Add(id);
                UpdateSummary();
                return true;
            }
            catch (Exception exception) { ShowError(exception.Message); return false; }
        }

        public bool SeparateGroup()
        {
            try
            {
                EnsureEditable();
                foreach (int id in _group.MemberIds.Where(id => !PreservesSpecial(id))) _decisions[id] = null;
                _excluded.ExceptWith(_group.MemberIds);
                LoadGroup();
                return true;
            }
            catch (Exception exception) { ShowError(exception.Message); return false; }
        }

        public void UseDefaultSuggestions()
        {
            try { EnsureEditable(); _excluded.Clear(); InitializeChoices(true); LoadGroup(); }
            catch (Exception exception) { ShowError(exception.Message); }
        }

        public void SeparateAll()
        {
            try
            {
                EnsureEditable();
                foreach (int id in _decisions.Keys.Where(id => !PreservesSpecial(id)).ToArray()) _decisions[id] = null;
                _excluded.Clear();
                LoadGroup();
            }
            catch (Exception exception) { ShowError(exception.Message); }
        }

        public bool Apply()
        {
            try
            {
                EnsureEditable();
                _applying = true;
                ClearTextures();
                _analysis.Revalidate(_capture(), OtherBytes());
                var changedNames = _names.Where(pair => pair.Value != _review.Images[pair.Key].ResourceName)
                    .ToDictionary(pair => pair.Key, pair => pair.Value);
                var next = PsdImageReuseReviewPlanner.Apply(_review, _capture(),
                    _decisions.Select(pair => new PsdImageReuseReviewDecision(pair.Key, pair.Value, _replaceSpecial.Contains(pair.Key))),
                    changedNames, _decisions.Keys.Where(PreservesSpecial).SelectMany(id => _analysis.GetCandidates(id)));
                EnsureCurrent();
                _apply(next);
                _applied = true;
                _analysis.Dispose();
                rootVisualElement.Q<Label>("reuseConfirmation").text = ContinueExport
                    ? "审核已确认并交回父窗口；实际导出结果以父窗口状态为准。"
                    : "全部审核结果已应用到父草稿，尚未保存或导出。";
                ShowError("");
                return true;
            }
            catch (Exception exception) { ShowError("未应用图片复用审核：" + exception.Message); return false; }
            finally
            {
                _applying = false;
                EditorUtility.ClearProgressBar();
                RefreshApply();
            }
        }

        private void UpdateSummary()
        {
            _overview?.RefreshItems();
            if (_group != null)
                rootVisualElement.Q<RadioButtonGroup>("reuseDecision")?.SetValueWithoutNotify(GroupDecisionIndex());
            if (_group != null)
                foreach (var pair in _decisions)
                {
                    var field = rootVisualElement.Q<DropdownField>("reuseTarget_" + pair.Key);
                    if (field != null) field.SetValueWithoutNotify(PreservesSpecial(pair.Key) ? "保留特殊来源（主卡片审核）" : DecisionLabel(pair.Value, _sources[_group.Key]));
                }
            int reuse = _decisions.Count(pair => pair.Value.HasValue || PreservesSpecial(pair.Key));
            int cleared = _decisions.Count(pair => !pair.Value.HasValue && !PreservesSpecial(pair.Key) && _analysis.Snapshot.NodeSettings.Get(pair.Key).VisualReuse != null);
            var label = rootVisualElement.Q<Label>("reuseConfirmation");
            if (label != null && !_applied)
                label.text = $"本次选择：{reuse} 项采用源图、{_decisions.Count - reuse} 项保留自身像素，清理 {cleared} 条旧复用。确认才整体应用；分开的同名不同像素必须填写独立资源名。";
            RefreshApply();
        }

        private long OtherBytes() => _otherRetainedBytes?.Invoke() ?? 0;

        private void EnsureCurrent()
        {
            if (_closed || _invalid || _isCurrent == null || !_isCurrent())
                throw new InvalidOperationException("父窗口、草稿或文档已过期，请重新打开图片复用审核。");
        }

        private void EnsureEditable()
        {
            EnsureCurrent();
            if (_applied || _applying) throw new InvalidOperationException("本批次已经应用或正在确认，请重新打开审核。");
        }

        internal void Invalidate()
        {
            _invalid = true;
            ClearTextures();
            _analysis?.Dispose();
            rootVisualElement.Q<ScrollView>("reuseImages")?.SetEnabled(false);
            ShowError("父草稿或文档已过期，此审核已失效，请重新分析。");
            RefreshApply();
        }

        private void RefreshApply() => rootVisualElement.Q<Button>("applyVisualReuse")?.SetEnabled(!_closed && !_invalid && !_applied && !_applying);

        private void ShowError(string message)
        {
            _error = message ?? "";
            var label = rootVisualElement.Q<Label>("reuseError");
            if (label != null) label.text = _error;
        }

        private void ClearTextures()
        {
            rootVisualElement.Q("reusePreviewCards")?.Clear();
            foreach (var texture in _textures) if (texture != null) DestroyImmediate(texture);
            _textures.Clear();
            _textureBytes = 0;
        }

        private void OnDisable()
        {
            _closed = true;
            ClearTextures();
            _analysis?.Dispose();
            if (!_applied && !_applying) _cancelled?.Invoke();
        }

        internal static PsdDecodedImage ReadImage(PsdPrefabPlan plan, PsdPrefabNode node, PsdImageExportOptions options,
            Func<string, Sprite> resolveSprite, long retainedBytes = 0) =>
            PsdImageDecodeService.Read(plan, node, options, resolveSprite, retainedBytes);

        internal static void CheckReadBudget(PsdPrefabPlan plan, PsdPrefabNode node, Sprite sprite, long retainedBytes) =>
            PsdImageDecodeService.CheckReadBudget(plan, node, sprite, retainedBytes);
    }
}
