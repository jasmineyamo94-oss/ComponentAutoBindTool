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
    public sealed class PsdImageExportOptionsWindow : EditorWindow
    {
        private PsdImageExportOptionsView _view;
        private PsdImageExportOptions _snapshot;
        private Action<PsdImageExportOptions> _apply;
        private Func<bool> _isCurrent;
        private string _interfaceName;
        private bool _closed;
        public string Error => _view?.Error ?? "";

        public static PsdImageExportOptionsWindow Open(PsdImageExportOptions snapshot,
            Action<PsdImageExportOptions> apply, Func<bool> isCurrent, string interfaceName = null)
        {
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            if (apply == null) throw new ArgumentNullException(nameof(apply));
            if (isCurrent == null) throw new ArgumentNullException(nameof(isCurrent));
            var window = CreateInstance<PsdImageExportOptionsWindow>();
            window._snapshot = snapshot.Snapshot();
            window._apply = apply;
            window._isCurrent = isCurrent;
            window._interfaceName = interfaceName;
            window.titleContent = new GUIContent("导出设置");
            window.minSize = new Vector2(560, 480);
            window.Show();
            return window;
        }

        public void CreateGUI()
        {
            if (_snapshot == null || _closed) return;
            _view?.Dispose();
            rootVisualElement.Clear();
            _view = new PsdImageExportOptionsView(_snapshot, _apply, _isCurrent, Close, _interfaceName, inline: false);
            rootVisualElement.Add(_view);
        }

        public bool Apply() => !_closed && _view?.Apply() == true;

        private void OnDisable()
        {
            _closed = true;
            _view?.Dispose();
            _apply = null;
            _isCurrent = null;
        }
    }

    internal sealed class PsdImageExportOptionsView : VisualElement, IDisposable
    {
        private const string LayoutPath = "Assets/PsdUiWorkbench/Editor/Presentation/ImageExport/PsdImageExportOptionsWindow.uxml";
        private readonly PsdImageExportOptions _snapshot;
        private readonly Action<PsdImageExportOptions> _apply;
        private readonly Func<bool> _isCurrent;
        private readonly Action _close;
        private readonly string _interfaceName;
        private readonly bool _inline;
        private bool _closed, _guiReady, _applying;
        public string Error { get; private set; } = "";

        internal PsdImageExportOptionsView(PsdImageExportOptions snapshot, Action<PsdImageExportOptions> apply,
            Func<bool> isCurrent, Action close, string interfaceName, bool inline)
        {
            _snapshot = snapshot;
            _apply = apply;
            _isCurrent = isCurrent;
            _close = close;
            _interfaceName = interfaceName;
            _inline = inline;
            style.flexGrow = 1;
            style.minHeight = 0;
            var layout = AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(LayoutPath);
            if (layout == null)
            {
                ShowError("无法加载导出设置布局，请检查资源导入状态。");
                Add(new Label(Error));
                return;
            }
            layout.CloneTree(this);
            if (inline)
            {
                this.Q<Label>("optionsTitle").text = "导出与图片默认值";
                this.Q<Label>("optionsNote").text = "仅保存项目默认值，不会导出文件。单张图片请在图片审核中设置。";
                this.Q<Button>("applySettings").text = "保存默认值";
                this.Q<Button>("cancelSettings").text = "放弃修改";
            }
            var source = this.Q<DropdownField>("sourceMode");
            source.choices = new List<string> { "独立 PNG（正式导出）", "直接引用 PSD Sprite（快速调试）" };
            source.SetValueWithoutNotify(source.choices[_snapshot.UsePng ? 0 : 1]);
            source.RegisterValueChangedCallback(_ =>
            {
                _snapshot.UsePng = source.index == 0;
                RefreshSourceMode();
            });
            BindText("prefabRoot", _snapshot.PrefabRoot, value =>
            {
                _snapshot.PrefabRoot = value;
                RefreshPrefabPathPreview();
            });
            RefreshPrefabPathPreview();
            BindText("imageRoot", _snapshot.ImageRoot, value => _snapshot.ImageRoot = value);
            BindText("commonRoot", _snapshot.CommonRoot, value => _snapshot.CommonRoot = value);
            BindText("documentFolder", _snapshot.DocumentFolder, value => _snapshot.DocumentFolder = value);
            BindText("readOnlyCommonRoots", string.Join("\n", _snapshot.ReadOnlyCommonRoots ?? Array.Empty<string>()),
                value => _snapshot.ReadOnlyCommonRoots = value.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(path => path.Trim()).Where(path => path.Length != 0).ToArray());
            BindToggle("deduplicate", _snapshot.Deduplicate, value =>
            {
                _snapshot.Deduplicate = value;
                RefreshSimilaritySettings();
            });
            var threshold = this.Q<FloatField>("similarityThreshold");
            threshold.SetValueWithoutNotify(_snapshot.SimilarityThreshold);
            threshold.RegisterValueChangedCallback(evt => _snapshot.SimilarityThreshold = evt.newValue);
            var fingerprint = this.Q<DropdownField>("similarityFingerprintSize");
            fingerprint.choices = new List<string> { "4×4", "8×8", "16×16", "32×32" };
            fingerprint.SetValueWithoutNotify($"{_snapshot.SimilarityFingerprintSize}×{_snapshot.SimilarityFingerprintSize}");
            fingerprint.RegisterValueChangedCallback(_ =>
            {
                int index = fingerprint.index;
                if (index >= 0) _snapshot.SimilarityFingerprintSize = new[] { 4, 8, 16, 32 }[index];
            });
            this.Q<Button>("resetSimilaritySettings").clicked += () =>
            {
                _snapshot.SimilarityThreshold = PsdImageSimilarityEvaluator.Threshold;
                _snapshot.SimilarityFingerprintSize = PsdImageSimilarityEvaluator.FingerprintSize;
                threshold.SetValueWithoutNotify(_snapshot.SimilarityThreshold);
                fingerprint.SetValueWithoutNotify("8×8");
            };
            BindToggle("promoteManagedResources", _snapshot.PromoteManagedResources, value => _snapshot.PromoteManagedResources = value);
            BindToggle("autoNineSlice", _snapshot.AutoNineSlice, value => _snapshot.AutoNineSlice = value);
            BindToggle("allowUnverifiedEffects", _snapshot.AllowUnverifiedEffects, value => _snapshot.AllowUnverifiedEffects = value);
            this.Q<Button>("applySettings").clicked += () => Apply();
            this.Q<Button>("cancelSettings").clicked += _close;
            RefreshSourceMode();
            RefreshSimilaritySettings();
            _guiReady = true;
        }

        private void BindText(string name, string value, Action<string> changed)
        {
            var field = this.Q<TextField>(name);
            field.SetValueWithoutNotify(value ?? "");
            field.RegisterValueChangedCallback(evt => changed(evt.newValue));
        }

        private void BindToggle(string name, bool value, Action<bool> changed)
        {
            var field = this.Q<Toggle>(name);
            field.SetValueWithoutNotify(value);
            field.RegisterValueChangedCallback(evt => changed(evt.newValue));
        }

        private void RefreshSimilaritySettings()
        {
            this.Q("similaritySettings").SetEnabled(_snapshot.Deduplicate);
        }

        private void RefreshSourceMode()
        {
            this.Q("pngSettings").EnableInClassList("image-export-hidden", !_snapshot.UsePng);
            this.Q("compatibilityNote").EnableInClassList("image-export-hidden", _snapshot.UsePng);
        }

        private void RefreshPrefabPathPreview()
        {
            var label = this.Q<Label>("prefabPathPreview");
            if (label == null) return;
            try
            {
                string root = PsdPrefabExportDestination.NormalizeRoot(_snapshot.PrefabRoot);
                label.text = string.IsNullOrEmpty(_interfaceName)
                    ? "预计主 Prefab：请在工作台设置根节点名。"
                    : "预计主 Prefab：" + PsdPrefabExportDestination.GetPrefabPath(
                        PsdPrefabExportDestination.GetDirectory(root, _interfaceName), _interfaceName);
            }
            catch (Exception exception) { label.text = "Prefab 路径无效：" + exception.Message; }
        }

        public bool Apply()
        {
            if (_closed || !_guiReady || _applying)
            {
                ShowError("设置窗口已关闭、尚未就绪或正在应用。");
                return false;
            }
            _applying = true;
            try
            {
                if (_isCurrent == null || !_isCurrent())
                {
                    ShowError("父窗口已关闭、文档已过期或设置已刷新，请重新打开导出设置。");
                    if (!_inline) _close();
                    return false;
                }
                var frozen = _snapshot.Snapshot();
                PsdImageSimilarityEvaluator.ValidateSettings(frozen.SimilarityThreshold, frozen.SimilarityFingerprintSize);
                frozen.PrefabRoot = PsdPrefabExportDestination.NormalizeRoot(frozen.PrefabRoot);
                if (!string.IsNullOrEmpty(_interfaceName))
                    PsdPrefabExportDestination.GetPrefabPath(
                        PsdPrefabExportDestination.GetDirectory(frozen.PrefabRoot, _interfaceName), _interfaceName);
                if (frozen.UsePng) PsdImageExportWindow.ValidatePaths(frozen);
                _apply(frozen);
                ShowError("");
                if (_inline) this.Q<Label>("optionsNote").text = "默认值已保存。没有导出文件。";
                else _close();
                return true;
            }
            catch (Exception exception)
            {
                ShowError("未应用导出设置：" + exception.Message);
                return false;
            }
            finally { _applying = false; }
        }

        private void ShowError(string message)
        {
            Error = message ?? "";
            var label = this.Q<Label>("settingsError");
            if (label != null) label.text = Error;
        }

        public void Dispose()
        {
            _closed = true;
            SetEnabled(false);
        }
    }
}
