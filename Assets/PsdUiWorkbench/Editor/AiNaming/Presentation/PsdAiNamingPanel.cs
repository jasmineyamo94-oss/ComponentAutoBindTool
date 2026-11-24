using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.AiNaming
{
    public sealed class PsdAiNamingPanel : VisualElement, IDisposable
    {
        private const string LayoutPath = "Assets/PsdUiWorkbench/Editor/AiNaming/Presentation/PsdAiNamingPanel.uxml";
        private readonly PsdSession _session;
        private readonly PsdAiNamingController _controller;
        private readonly Func<IReadOnlyList<int>> _getSelectedIds;
        private readonly Func<bool> _isDocumentRootSelected;
        private readonly List<Action> _unbind = new List<Action>();
        private PsdAiNamingRow _detailRow;
        private int? _detailOverride;
        private int[] _shownSelection = Array.Empty<int>();
        private bool _shownRoot;
        private int? _shownPrimary;
        private string _shownDocument;
        private PsdAiNamingSettingsWindow _settingsWindow;
        private int? _annotationId;
        private string _annotationGuid;
        private string _shownAnnotation = "";
        private bool _disposed;
        public event Action CloseRequested;
        public event Action NamesApplied;
        public event Action<PsdAiNamingSettings> SettingsChanged;
        public event Action DraftChanged;

        public PsdAiNamingPanel(PsdSession session, PsdAiNamingController controller, Func<IReadOnlyList<int>> getSelectedIds,
            Func<bool> isDocumentRootSelected = null)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _controller = controller ?? throw new ArgumentNullException(nameof(controller));
            _getSelectedIds = getSelectedIds ?? throw new ArgumentNullException(nameof(getSelectedIds));
            _isDocumentRootSelected = isDocumentRootSelected ?? (() => false);
            var layout = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(LayoutPath);
            if (layout == null) throw new InvalidOperationException("AI 命名面板布局缺失。");
            layout.CloneTree(this);
            Click("openSettings", OpenSettings);
            Click("close", () => CloseRequested?.Invoke());
            Click("cancel", () => _controller.Cancel());
            Click("analyzeSelection", () => Start(false));
            Click("analyzeSubtree", () => Start(true));
            var prefixes = this.Q<Toggle>("useComponentPrefixes");
            EventCallback<ChangeEvent<bool>> onPrefixesChanged = e =>
            {
                if (_disposed || _controller.IsBusy || !HasPrefixRules()) return;
                Undo.RecordObject(_controller.Settings, "修改 AI 组件前缀设置");
                _controller.Settings.UseComponentPrefixes = e.newValue;
                EditorUtility.SetDirty(_controller.Settings);
                DraftChanged?.Invoke();
            };
            prefixes.RegisterValueChangedCallback(onPrefixesChanged);
            _unbind.Add(() => prefixes.UnregisterValueChangedCallback(onPrefixesChanged));
            var autoPin = this.Q<Toggle>("autoPinAfterApply");
            EventCallback<ChangeEvent<bool>> onAutoPinChanged = e =>
            {
                if (_disposed) return;
                Undo.RecordObject(_controller.Settings, "修改 AI 应用后自动固定");
                _controller.Settings.AutoPinAfterApply = e.newValue;
                EditorUtility.SetDirty(_controller.Settings);
            };
            autoPin.RegisterValueChangedCallback(onAutoPinChanged);
            _unbind.Add(() => autoPin.UnregisterValueChangedCallback(onAutoPinChanged));
            var suggestedName = this.Q<TextField>("suggestedName");
            EventCallback<ChangeEvent<string>> onSuggestedNameChanged = e =>
            {
                if (_disposed || _detailRow == null || _controller.IsBusy || _controller.IsStale) return;
                _detailRow.SuggestedName = e.newValue;
                DraftChanged?.Invoke();
                RefreshApply();
            };
            suggestedName.RegisterValueChangedCallback(onSuggestedNameChanged);
            _unbind.Add(() => suggestedName.UnregisterValueChangedCallback(onSuggestedNameChanged));
            Click("applyNode", () => Apply(() => _detailRow != null && _controller.ApplyNode(_detailRow.LayerId)));
            var annotation = this.Q<TextField>("annotationInput");
            annotation.maxLength = 2048;
            EventCallback<ChangeEvent<string>> onAnnotationChanged = _ => RefreshAnnotationStatus();
            annotation.RegisterValueChangedCallback(onAnnotationChanged);
            _unbind.Add(() => annotation.UnregisterValueChangedCallback(onAnnotationChanged));
            Click("saveAnnotation", SaveAnnotation);
            Click("clearAnnotation", ClearAnnotation);
            _controller.Changed += Refresh;
            PsdAiModelCatalog.Changed += Refresh;
            Undo.undoRedoPerformed += Refresh;
            Refresh();
        }

        private void Click(string name, Action action)
        {
            Action guarded = () => { if (!_disposed) action(); };
            this.Q<Button>(name).clicked += guarded;
            _unbind.Add(() => this.Q<Button>(name).clicked -= guarded);
        }
        private void Start(bool descendants)
        {
            if (_disposed || _controller.IsBusy) return;
            Safe(() =>
            {
                if (descendants && _isDocumentRootSelected()) _controller.StartWholeDocument();
                else _controller.Start(_getSelectedIds() ?? Array.Empty<int>(), descendants);
            });
        }
        public void RefreshSelection()
        {
            if (_disposed) return;
            var selected = _getSelectedIds() ?? Array.Empty<int>();
            int count = selected.Distinct().Count();
            this.Q<Label>("uploadNotice").text = "分析会上传图片、文字、已保存的相关节点描述、层级及业务判断上下文至 " +
                PsdAiModelCatalog.ProviderName(_controller.Settings.Provider) + "，可能产生费用；请勿在上下文或描述中填写密钥或敏感信息，不会自动应用建议。";
            bool rootSelected = _isDocumentRootSelected();
            if (!_shownSelection.SequenceEqual(selected) || _shownRoot != rootSelected ||
                _shownPrimary != _session.SelectedId || _shownDocument != _session.Document?.AssetGuid)
            {
                _detailOverride = null;
                _shownSelection = selected.ToArray();
                _shownRoot = rootSelected;
                _shownPrimary = _session.SelectedId;
                _shownDocument = _session.Document?.AssetGuid;
            }
            this.Q<Label>("selection").text = rootSelected ? "当前选择：文档根节点（子树包含整份 PSD）" :
                "当前选择：" + count + " 个节点";
            int? id = _detailOverride ?? (!rootSelected && count > 0
                ? selected.Contains(_session.SelectedId ?? int.MinValue) ? _session.SelectedId : selected.Last()
                : (int?)null);
            if (id.HasValue && _session.Document?.Find(id.Value) == null) id = null;
            int? annotationId = !rootSelected && count == 1 && id == selected[0] &&
                _session.Document?.Find(selected[0]) != null ? selected[0] : (int?)null;
            var editor = this.Q<VisualElement>("annotationEditor");
            editor.EnableInClassList("ai-hidden", !annotationId.HasValue);
            this.Q<Label>("annotationStatus").EnableInClassList("ai-hidden", !annotationId.HasValue);
            var annotation = this.Q<TextField>("annotationInput");
            string saved = annotationId.HasValue ? _session.GetNodeAnnotation(annotationId.Value) : "";
            if (_annotationId != annotationId || _annotationGuid != _session.Document?.AssetGuid ||
                (_shownAnnotation != saved && annotation.focusController?.focusedElement != annotation))
            {
                _annotationId = annotationId;
                _annotationGuid = _session.Document?.AssetGuid;
                _shownAnnotation = saved;
                annotation.SetValueWithoutNotify(saved);
            }
            RefreshAnnotationStatus();
            string validation = PsdAiModelCatalog.Validate(_controller.Settings.Provider,
                _controller.Settings.Model, _controller.Settings.ReasoningEffort);
            var modelIssue = this.Q<Label>("modelIssue");
            modelIssue.text = string.IsNullOrEmpty(validation) ? "" :
                "当前模型设置不可用于分析：" + validation + " 请打开「AI 设置」修正；修正前不会发送 AI 请求。";
            modelIssue.EnableInClassList("ai-hidden", string.IsNullOrEmpty(validation));
            bool enabled = _session.Document != null && !_controller.IsBusy;
            this.Q<Button>("analyzeSelection").SetEnabled(enabled && count > 0 && !rootSelected);
            this.Q<Button>("analyzeSubtree").SetEnabled(enabled && (count > 0 || rootSelected &&
                _session.Document.Nodes.Count > 0));
            RefreshDetails(id);
            RefreshApply();
        }
        private void RefreshAnnotationStatus()
        {
            if (!_annotationId.HasValue) return;
            var value = this.Q<TextField>("annotationInput").value ?? "";
            var saved = _session.GetNodeAnnotation(_annotationId.Value) ?? "";
            bool dirty = !string.Equals(value, saved, StringComparison.Ordinal);
            var status = this.Q<Label>("annotationStatus");
            status.text = dirty ? "描述尚未保存；分析仅使用已保存内容。" :
                string.IsNullOrEmpty(saved) ? "此节点暂无描述。" : "描述已保存，分析时作为背景线索。";
            this.Q<Button>("saveAnnotation").SetEnabled(dirty);
            this.Q<Button>("clearAnnotation").SetEnabled(!string.IsNullOrEmpty(saved) || !string.IsNullOrWhiteSpace(value));
        }

        private void SaveAnnotation()
        {
            if (!_annotationId.HasValue || _session.Document?.Find(_annotationId.Value) == null) return;
            int id = _annotationId.Value;
            string value = this.Q<TextField>("annotationInput").value ?? "";
            if (!_session.SetNodeAnnotation(id, value))
            {
                Notice("描述未保存；请检查内容长度或配置文件是否可写。");
                return;
            }
            _shownAnnotation = _session.GetNodeAnnotation(id);
            this.Q<TextField>("annotationInput").SetValueWithoutNotify(_shownAnnotation);
            Notice("");
            RefreshAnnotationStatus();
        }

        private void ClearAnnotation()
        {
            if (!_annotationId.HasValue || _session.Document?.Find(_annotationId.Value) == null) return;
            int id = _annotationId.Value;
            if (!string.IsNullOrEmpty(_session.GetNodeAnnotation(id)) && !_session.SetNodeAnnotation(id, ""))
            {
                Notice("描述未清空；请检查配置文件是否可写。");
                return;
            }
            _shownAnnotation = "";
            this.Q<TextField>("annotationInput").SetValueWithoutNotify("");
            Notice("");
            RefreshAnnotationStatus();
        }

        public void Refresh()
        {
            if (_disposed) return;
            this.Q<Button>("openSettings").SetEnabled(!_disposed);
            this.Q<Button>("cancel").SetEnabled(_controller.IsBusy);
            var prefixes = this.Q<Toggle>("useComponentPrefixes");
            prefixes.SetValueWithoutNotify(_controller.Settings.UseComponentPrefixes);
            bool hasRules = HasPrefixRules();
            prefixes.SetEnabled(!_controller.IsBusy && hasRules);
            this.Q<Toggle>("autoPinAfterApply").SetValueWithoutNotify(_controller.Settings.AutoPinAfterApply);
            var prefixIssue = this.Q<Label>("prefixIssue");
            prefixIssue.text = hasRules ? "" : string.IsNullOrEmpty(PsdComponentPrefixRules.LastError)
                ? "未接入组件前缀规则；当前仅支持纯语义命名。接入 AutoBind KeyMap 后可启用。"
                : PsdComponentPrefixRules.LastError + "\n可继续使用纯语义命名；请修正 KeyMap 后再启用前缀。";
            prefixIssue.EnableInClassList("ai-hidden", hasRules);
            string status = string.Join("\n", new[] { _controller.Status, _controller.Error,
                _controller.IsStale ? "结果已过期，请重新分析。" : "" }.Where(text => !string.IsNullOrWhiteSpace(text)));
            this.Q<Label>("status").text = status;
            this.Q<Label>("status").EnableInClassList("ai-hidden", string.IsNullOrWhiteSpace(status));
            RefreshSelection();
        }
        private void RefreshApply()
        {
            bool editable = !_disposed && !_controller.IsBusy && !_controller.IsStale;
            this.Q<Button>("applyNode").SetEnabled(editable && _detailRow?.CanApply == true &&
                !_session.IsNodeNamePinned(_detailRow.LayerId));
            var nameValidation = this.Q<Label>("nameValidation");
            nameValidation.text = _controller.IsBusy ? "" : _detailRow?.NameValidationError ?? "";
            nameValidation.EnableInClassList("ai-hidden", string.IsNullOrEmpty(nameValidation.text));
        }
        private static bool HasPrefixRules()
        {
            var rules = PsdComponentPrefixRules.GetPrefixes();
            return new[] { "Button", "Image", "TmpText" }.All(kind =>
                rules.TryGetValue(kind, out string value) && !string.IsNullOrWhiteSpace(value));
        }

        public void ShowNodeDetails(int id)
        {
            if (_disposed || _session.Document?.Find(id) == null) return;
            _detailOverride = id;
            RefreshSelection();
        }

        private void RefreshDetails(int? id)
        {
            _detailRow = id.HasValue ? _controller.Rows.FirstOrDefault(row => row.LayerId == id.Value) : null;
            var detail = this.Q<VisualElement>("nodeDetails");
            detail.userData = _detailRow?.LayerId;
            detail.EnableInClassList("ai-hidden", _detailRow == null ||
                _controller.IsBusy && string.IsNullOrEmpty(_detailRow.SuggestedName));
            this.Q<Label>("originalName").text = _detailRow == null ? "" : "PSD 原名：" + _detailRow.OriginalName;
            this.Q<Label>("currentName").text = _detailRow == null ? "" : "当前名称：" + _session.GetNodeName(_detailRow.LayerId);
            var suggestion = this.Q<TextField>("suggestedName");
            suggestion.SetValueWithoutNotify(_detailRow?.SuggestedName ?? "");
            suggestion.SetEnabled(!_controller.IsBusy && !_controller.IsStale && _detailRow != null);
            this.Q<Label>("reason").text = _detailRow == null ? "" :
                (_detailRow.NeedsReview ? "【需复核】" : "") + (!_detailRow.HasPreview ? "【无图片预览】" : "") + _detailRow.Reason;
            var confidence = this.Q<Label>("businessConfidence");
            string confidenceLabel = _detailRow?.Confidence == PsdAiConfidence.High ? "高" :
                _detailRow?.Confidence == PsdAiConfidence.Medium ? "中" :
                _detailRow?.Confidence == PsdAiConfidence.Low ? "低" : null;
            confidence.text = confidenceLabel == null ? "" : "业务判断置信度：" + confidenceLabel + "（模型自评）";
            confidence.EnableInClassList("ai-hidden", confidenceLabel == null);
        }

        private void Apply(Func<bool> apply)
        {
            Safe(() =>
            {
                if (apply())
                {
                    Notice("");
                    NamesApplied?.Invoke();
                }
                Refresh();
            });
        }
        private void OpenSettings()
        {
            if (_disposed) return;
            if (_settingsWindow != null)
            {
                _settingsWindow.Focus();
                return;
            }
            _settingsWindow = PsdAiNamingSettingsWindow.Open(_controller,
                settings =>
                {
                    if (_disposed) return;
                    SettingsChanged?.Invoke(settings);
                    Refresh();
                },
                () => _settingsWindow = null);
        }
        private void Notice(string text)
        {
            var notice = this.Q<Label>("notice");
            notice.text = text;
            notice.EnableInClassList("ai-hidden", string.IsNullOrWhiteSpace(text));
        }
        private void Safe(Action action)
        {
            try { action(); }
            catch (Exception) { Notice("操作未完成。请检查文件格式、设置及当前文档后重试；未显示敏感内容。"); }
        }
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _controller.Changed -= Refresh;
            PsdAiModelCatalog.Changed -= Refresh;
            if (_settingsWindow != null) _settingsWindow.Close();
            _settingsWindow = null;
            Undo.undoRedoPerformed -= Refresh;
            foreach (var unbind in _unbind) unbind();
            _unbind.Clear();
            _detailRow = null;
            _detailOverride = null;
            this.Q<VisualElement>("nodeDetails").userData = null;
            this.Q<Label>("businessConfidence").text = "";
            this.Q<Label>("businessConfidence").AddToClassList("ai-hidden");
            this.Q<Label>("nameValidation").text = "";
            this.Q<Label>("nameValidation").AddToClassList("ai-hidden");
            CloseRequested = null; NamesApplied = null; SettingsChanged = null; DraftChanged = null;
            SetEnabled(false);
        }

    }
}
