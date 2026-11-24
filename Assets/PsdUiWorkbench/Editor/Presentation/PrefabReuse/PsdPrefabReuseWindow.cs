using System;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Presentation
{
    public sealed class PsdPrefabReuseWindow : EditorWindow
    {
        private enum Mode { Source, Reference, Details, Clear }
        private Mode _mode;
        private PsdSession _session;
        private PsdDocumentSnapshot _document;
        private long _version;
        private int[] _ids;
        private Func<bool> _ownerCurrent;
        private Action<int> _navigate;
        private Action _changed;
        private PsdPrefabReuseSource[] _sources;
        private TextField _prefabName;
        private DropdownField _sourceChoice;
        private Label _error;
        private Button _apply;
        private bool _invalidated, _submitting, _closed;
        public string Error { get; private set; }

        internal static PsdPrefabReuseWindow OpenSource(PsdSession session, int id, Func<bool> current,
            Action<int> navigate, Action changed)
            => Open(session, new[] { id }, Mode.Source, current, navigate, changed);
        internal static PsdPrefabReuseWindow OpenReferences(PsdSession session, int[] ids, Func<bool> current,
            Action<int> navigate, Action changed)
            => Open(session, ids, Mode.Reference, current, navigate, changed);
        internal static PsdPrefabReuseWindow OpenDetails(PsdSession session, int id, Func<bool> current,
            Action<int> navigate, Action changed)
            => Open(session, new[] { id }, Mode.Details, current, navigate, changed);
        internal static PsdPrefabReuseWindow OpenClear(PsdSession session, int[] ids, Func<bool> current,
            Action<int> navigate, Action changed)
            => Open(session, ids, Mode.Clear, current, navigate, changed);

        private static PsdPrefabReuseWindow Open(PsdSession session, int[] ids, Mode mode, Func<bool> current,
            Action<int> navigate, Action changed)
        {
            var window = CreateInstance<PsdPrefabReuseWindow>();
            window._session = session;
            window._document = session.Document;
            window._version = session.ContextVersion;
            window._ids = ids.ToArray();
            window._mode = mode;
            window._ownerCurrent = current;
            window._navigate = navigate;
            window._changed = changed;
            session.ContextChanged += window.OnContextChanged;
            window.titleContent = new GUIContent(mode == Mode.Clear ? "确认解除复用" : "预制体复用");
            window.minSize = new Vector2(420, 260);
            window.position = new Rect(260, 220, 540, 360);
            window.ShowUtility();
            return window;
        }

        public void CreateGUI()
        {
            string pendingName = _prefabName?.value;
            int pendingChoice = _sourceChoice?.index ?? 0;
            rootVisualElement.UnregisterCallback<KeyDownEvent>(OnKeyDown, TrickleDown.TrickleDown);
            rootVisualElement.Clear();
            var layout = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(
                "Assets/PsdUiWorkbench/Editor/Presentation/PrefabReuse/PsdPrefabReuseWindow.uxml");
            layout.CloneTree(rootVisualElement);
            _error = rootVisualElement.Q<Label>("reuseError");
            _apply = rootVisualElement.Q<Button>("applyReuse");
            _apply.clicked += () => Submit();
            var cancel = rootVisualElement.Q<Button>("cancelReuse");
            cancel.clicked += Close;
            rootVisualElement.RegisterCallback<KeyDownEvent>(OnKeyDown, TrickleDown.TrickleDown);
            rootVisualElement.Q<Label>("reuseHint").text = PsdPrefabReusePresentation.PreviewHint + "。不修改 PSD；不合并引用内部属性。";
            var rows = rootVisualElement.Q<ScrollView>("reuseRows");
            _prefabName = null;
            _sourceChoice = null;
            if (_session?.Document == null || _ids == null)
            {
                Invalidate();
                return;
            }
            var state = _session.CapturePrefabReuse();
            if (_mode == Mode.Reference)
            {
                rows.Add(new Label($"一次设置 {_ids.Length} 个引用根；整批保存、一次撤销。"));
                foreach (int id in _ids) AddPath(rows, id);
                _sources = PsdPrefabReusePresentation.AvailableSources(_session, _ids);
                _sourceChoice = new DropdownField("复用源", _sources.Select(source =>
                    $"P{source.Key} · {source.PrefabName} · {PsdPrefabReusePresentation.Path(_session, source.NodeId)}").ToList(),
                    _sources.Length == 0 ? -1 : Math.Min(Math.Max(pendingChoice, 0), _sources.Length - 1)) { name = "reuseSource" };
                rows.Add(_sourceChoice);
                _apply.text = "应用引用";
                if (_sources.Length == 0) ShowError("没有可用复用源，请先设置允许导出且不重叠的源分组。");
                _apply.SetEnabled(_sources.Length > 0);
            }
            else if (_mode == Mode.Clear)
            {
                int count = state.References.Count(pair => _ids.Contains(pair.Key) || _ids.Contains(pair.Value));
                var warning = new Label($"将取消所选复用关系，并同时解除 {count} 个引用。原节点名称、显隐、排除及内部设置保持不变。此操作可撤销。");
                warning.AddToClassList("reuse-warning");
                rows.Add(warning);
                foreach (int id in _ids) AddPath(rows, id);
                _apply.text = "确认解除全部关系";
            }
            else
            {
                int id = _ids[0];
                var source = state.GetSource(id);
                AddPath(rows, id);
                _prefabName = new TextField("Prefab 资产名")
                {
                    name = "prefabName", value = pendingName ?? source?.PrefabName ?? DefaultPrefabName(id, state),
                    tooltip = "安全英文标识符；同一 PSD 内不区分大小写且唯一，不改节点名称。"
                };
                rows.Add(_prefabName);
                _apply.text = source == null ? "创建复用源" : "保存资产名";
                if (source != null)
                {
                    var references = state.References.Where(pair => pair.Value == source.NodeId).OrderBy(pair => pair.Key).ToArray();
                    rows.Add(new Label($"源 P{source.Key} · {references.Length} 个引用"));
                    AddLocate(rows, source.NodeId, "源");
                    foreach (var reference in references) AddLocate(rows, reference.Key, "引用");
                    string reason = PsdPrefabReusePresentation.UnavailableReason(_session, new[] { source.NodeId }, true);
                    if (reason != null) ShowError("当前源失效：" + reason + " 配置保留；有效引用导出前必须修复或明确解除关系。");
                    var clear = new Button(() =>
                    {
                        if (!Current()) return;
                        _mode = Mode.Clear;
                        CreateGUI();
                    }) { name = "clearReuseSource", text = "取消复用源…" };
                    rows.Add(clear);
                }
            }
            if (!Current()) Invalidate();
            else if (_mode == Mode.Clear)
                cancel.schedule.Execute(() => { if (Current()) cancel.Focus(); });
        }

        private string DefaultPrefabName(int id, PsdPrefabReuseState state)
        {
            bool Available(string name) => !state.Sources.Values.Any(source => source.NodeId != id &&
                string.Equals(source.PrefabName, name, StringComparison.OrdinalIgnoreCase));
            string current = _session.GetNodeName(id);
            if (PsdPrefabReuseRules.IsValidPrefabName(current) && Available(current)) return current;
            string prefix = "Part" + state.NextKey;
            string candidate = prefix;
            int suffix = 1;
            while (!Available(candidate)) candidate = prefix + "_" + suffix++;
            return candidate;
        }

        private void AddPath(VisualElement parent, int id)
        {
            string path = PsdPrefabReusePresentation.Path(_session, id);
            var label = new Label(path) { tooltip = path + "\n图层 ID：" + id };
            label.AddToClassList("reuse-path");
            parent.Add(label);
        }

        private void AddLocate(VisualElement parent, int id, string role)
        {
            string path = PsdPrefabReusePresentation.Path(_session, id);
            var button = new Button(() => { if (Current()) _navigate?.Invoke(id); })
            {
                name = "locateReuse_" + id, text = role + " · " + path, tooltip = "展开祖先并定位：" + path
            };
            button.AddToClassList("reuse-locate");
            button.SetEnabled(_document.Find(id) != null);
            parent.Add(button);
        }

        private bool Current() => !_closed && !_invalidated && _session != null &&
            ReferenceEquals(_session.Document, _document) && _session.ContextVersion == _version &&
            (_ownerCurrent?.Invoke() ?? true);

        private void OnContextChanged()
        {
            if (!_submitting && !Current()) Invalidate();
        }

        private void Invalidate()
        {
            _invalidated = true;
            ShowError("文档或版本已改变，旧窗口不能提交或定位。请关闭后从当前节点重新打开。");
            _apply?.SetEnabled(false);
            _prefabName?.SetEnabled(false);
            _sourceChoice?.SetEnabled(false);
            foreach (var button in rootVisualElement.Query<Button>(className: "reuse-locate").ToList()) button.SetEnabled(false);
        }

        private void ShowError(string message)
        {
            Error = message;
            if (_error == null) return;
            _error.text = message ?? "";
            _error.EnableInClassList("reuse-error-visible", !string.IsNullOrEmpty(message));
        }

        public bool Submit()
        {
            if (!Current()) { Invalidate(); return false; }
            if (_mode == Mode.Reference && (_sourceChoice == null || _sourceChoice.index < 0 || _sourceChoice.index >= _sources.Length))
            {
                ShowError("请先选择一个有效复用源。");
                return false;
            }
            _submitting = true;
            try
            {
                string error;
                bool saved;
                if (_mode == Mode.Clear) saved = _session.ClearPrefabReuse(_ids, out error);
                else if (_mode == Mode.Reference)
                    saved = _session.SetPrefabReuseReferences(_ids, _sources[_sourceChoice.index].NodeId, out error);
                else saved = _session.SetPrefabReuseSource(_ids[0], _prefabName?.value, out error);
                if (!saved && !string.IsNullOrEmpty(error))
                {
                    ShowError(error);
                    return false;
                }
                _changed?.Invoke();
                Close();
                return true;
            }
            catch (Exception exception)
            {
                ShowError("保存复用关系失败：" + exception.Message);
                return false;
            }
            finally { _submitting = false; }
        }

        private void OnKeyDown(KeyDownEvent evt)
        {
            if (evt.keyCode != KeyCode.Escape) return;
            Close();
            evt.StopPropagation();
        }

        private void OnDisable()
        {
            _closed = true;
            if (_session != null) _session.ContextChanged -= OnContextChanged;
            _ownerCurrent = null;
            _navigate = null;
            _changed = null;
        }
    }
}
