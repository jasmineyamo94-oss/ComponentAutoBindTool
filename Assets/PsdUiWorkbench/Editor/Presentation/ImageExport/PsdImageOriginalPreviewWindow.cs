using System;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Presentation
{
    public sealed class PsdImageOriginalPreviewWindow : EditorWindow
    {
        private const string StylePath = "Assets/PsdUiWorkbench/Editor/Presentation/ImageExport/PsdImageOriginalPreviewWindow.uss";
        private Texture2D _texture;
        private Image _image;
        private Func<bool> _isCurrent;
        private Action _onClose;
        private bool _closed;
        private bool _closing;

        public int OriginalWidth { get; private set; }
        public int OriginalHeight { get; private set; }
        public int PreviewTextureCount => _texture == null ? 0 : 1;

        // 仅计 GPU RGBA32 和少量窗口元数据；不持有原始像素或纹理 CPU 副本。
        public long RetainedBytes => _closed ? 0 :
            (_texture == null ? 0 : (long)OriginalWidth * OriginalHeight * 4) +
            256 + (long)(titleContent.text?.Length ?? 0) * 2;

        public static PsdImageOriginalPreviewWindow Open(string nodeName, PsdImagePixels original,
            Func<bool> isCurrent, Action onClose = null)
        {
            if (original == null) throw new ArgumentNullException(nameof(original));
            if (isCurrent == null) throw new ArgumentNullException(nameof(isCurrent));
            if (!isCurrent()) throw new InvalidOperationException("原图已过期，请重新打开预览。");

            var window = CreateInstance<PsdImageOriginalPreviewWindow>();
            try
            {
                window._isCurrent = isCurrent;
                window._onClose = onClose;
                window.OriginalWidth = original.Width;
                window.OriginalHeight = original.Height;
                window.titleContent = new GUIContent(string.IsNullOrEmpty(nodeName) ? "原图" : "原图 · " + nodeName);
                window.minSize = new Vector2(320, 320);
                window.position = new Rect(100, 100, 440, 460);
                window._texture = new Texture2D(original.Width, original.Height, TextureFormat.RGBA32, false);
                window._texture.hideFlags = HideFlags.HideAndDontSave;
                window._texture.filterMode = FilterMode.Point;
                window._texture.wrapMode = TextureWrapMode.Clamp;
                window._texture.LoadRawTextureData(original.Rgba);
                window._texture.Apply(false, true);
                window.Show();
                return window;
            }
            catch
            {
                try
                {
                    window.Release();
                }
                finally
                {
                    if (window != null)
                    {
                        window.Close();
                        if (window != null) DestroyImmediate(window);
                    }
                }
                throw;
            }
        }

        public void CreateGUI()
        {
            if (_closed || _texture == null) return;
            var root = rootVisualElement;
            root.Clear();
            root.AddToClassList("original-preview-root");
            var sheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(StylePath);
            if (sheet != null && !root.styleSheets.Contains(sheet)) root.styleSheets.Add(sheet);

            var viewport = new VisualElement { name = "originalPreviewViewport" };
            viewport.AddToClassList("original-preview-viewport");
            _image = new Image
            {
                name = "originalPreviewImage",
                image = _texture,
                scaleMode = ScaleMode.ScaleToFit,
                pickingMode = PickingMode.Ignore
            };
            _image.AddToClassList("original-preview-image");
            viewport.Add(_image);
            root.Add(viewport);

            var footer = new VisualElement();
            footer.AddToClassList("original-preview-footer");
            var size = new Label($"原始尺寸 {OriginalWidth} × {OriginalHeight} px") { name = "originalPreviewSize" };
            size.AddToClassList("original-preview-size");
            footer.Add(size);
            var close = new Button(Close) { name = "originalPreviewClose", text = "关闭" };
            close.AddToClassList("original-preview-close");
            footer.Add(close);
            root.Add(footer);
        }

        private void OnEnable()
        {
            EditorApplication.update -= OnEditorUpdate;
            EditorApplication.update += OnEditorUpdate;
        }

        private void OnEditorUpdate()
        {
            if (_closed)
            {
                Close();
                return;
            }
            bool current;
            try
            {
                current = _texture != null && _isCurrent != null && _isCurrent();
            }
            catch
            {
                current = false;
            }
            if (!current) Close();
        }

        public new void Close()
        {
            if (_closed || _closing) return;
            _closing = true;
            try { base.Close(); }
            finally { _closing = false; }
        }

        private void OnDisable() => Release();

        private void Release()
        {
            EditorApplication.update -= OnEditorUpdate;
            if (_closed) return;
            _closed = true;
            _isCurrent = null;
            if (_image != null) _image.image = null;
            _image = null;
            if (_texture != null) DestroyImmediate(_texture);
            _texture = null;
            var callback = _onClose;
            _onClose = null;
            callback?.Invoke();
        }
    }
}
