using System;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Presentation
{
    public sealed class PsdImageNineSliceEditor : VisualElement, IDisposable
    {
        private const string StylePath = "Assets/PsdUiWorkbench/Editor/Presentation/ImageExport/PsdImageNineSliceEditor.uss";
        private const float HandleHalfWidth = 7;
        private const float CanvasInset = 14;
        private PsdImagePixels _pixels;
        private Texture2D _texture;
        private Action<PsdImageNineSliceMode, PsdImageBorder> _onApply;
        private Action _onCancel;
        private readonly VisualElement _canvas;
        private readonly VisualElement _backdrop;
        private readonly Image _image;
        private readonly Label _values;
        private readonly Label _errorLabel;
        private readonly Button _applyButton;
        private readonly Button _cancelButton;
        private readonly Button _inheritButton;
        private readonly VisualElement[] _handles = new VisualElement[4];
        private readonly SliceLineManipulator[] _manipulators = new SliceLineManipulator[4];
        private PsdImageNineSliceDisplayRect _displayRect;
        private bool _disposed;
        private bool _completed;
        private bool _submitting;
        private bool _invalidInput;

        public PsdImageBorder PendingBorder { get; private set; }
        public string Error { get; private set; } = "";
        public int PreviewTextureCount => _texture == null ? 0 : 1;

        // 原图只借用、不复制；纹理上传后释放 CPU 副本，GPU 不带 mipmap。
        public long RetainedBytes => (_pixels?.Rgba.LongLength ?? 0) +
            (_texture == null ? 0 : (long)_texture.width * _texture.height * 4 * (_texture.isReadable ? 2 : 1));

        public PsdImageNineSliceEditor(PsdImagePixels pixels, PsdImageNodeSettings settings, bool autoNineSlice,
            Action<PsdImageNineSliceMode, PsdImageBorder> onApply, Action onCancel)
        {
            _pixels = pixels ?? throw new ArgumentNullException(nameof(pixels));
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            _onApply = onApply ?? throw new ArgumentNullException(nameof(onApply));
            _onCancel = onCancel ?? throw new ArgumentNullException(nameof(onCancel));
            name = "nineSliceEditor";
            AddToClassList("nine-slice-editor");
            var sheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(StylePath);
            if (sheet != null) styleSheets.Add(sheet);

            var title = new Label("在原图上调整九宫格") { name = "nineSliceTitle" };
            title.AddToClassList("nine-slice-editor__title");
            Add(title);
            var note = new Label("拖动青色左右线、黄色上下线；吸附整数像素，中心至少保留 1 像素。仅改变拉伸边界，不裁剪或压缩原图。" +
                (settings.NineSliceMode == PsdImageNineSliceMode.Manual ? "" :
                    $" 当前为{ModeName(settings.NineSliceMode)}（全局自动九宫格{(autoNineSlice ? "开启" : "关闭")}），显示的初始线尚未写入设置。"));
            note.AddToClassList("nine-slice-editor__note");
            Add(note);

            _canvas = new VisualElement { name = "nineSliceCanvas" };
            _canvas.AddToClassList("nine-slice-editor__canvas");
            Add(_canvas);
            _backdrop = new VisualElement { pickingMode = PickingMode.Ignore };
            _backdrop.AddToClassList("nine-slice-editor__backdrop");
            var lightHalf = new VisualElement { pickingMode = PickingMode.Ignore };
            lightHalf.AddToClassList("nine-slice-editor__light-half");
            _backdrop.Add(lightHalf);
            _canvas.Add(_backdrop);
            _image = new Image { name = "nineSliceOriginal", pickingMode = PickingMode.Ignore, scaleMode = ScaleMode.StretchToFill };
            _image.AddToClassList("nine-slice-editor__image");
            _canvas.Add(_image);
            AddHandle(PsdImageNineSliceEdge.Left, "左边界");
            AddHandle(PsdImageNineSliceEdge.Right, "右边界");
            AddHandle(PsdImageNineSliceEdge.Bottom, "下边界");
            AddHandle(PsdImageNineSliceEdge.Top, "上边界");

            _values = new Label { name = "nineSliceValues" };
            _values.AddToClassList("nine-slice-editor__values");
            Add(_values);
            _errorLabel = new Label { name = "nineSliceError" };
            _errorLabel.AddToClassList("nine-slice-editor__error");
            Add(_errorLabel);
            var actions = new VisualElement();
            actions.AddToClassList("nine-slice-editor__actions");
            _applyButton = AddButton(actions, "nineSliceApply", "应用九宫格", OnApplyClicked);
            _cancelButton = AddButton(actions, "nineSliceCancel", "取消", Cancel);
            _inheritButton = AddButton(actions, "nineSliceRestoreInherited", "恢复继承", OnInheritClicked);
            Add(actions);

            PendingBorder = settings.NineSliceMode == PsdImageNineSliceMode.Manual ? settings.Border :
                new PsdImageBorder((pixels.Width - 1) / 3, (pixels.Height - 1) / 3,
                    (pixels.Width - 1) / 3, (pixels.Height - 1) / 3);
            if (!PsdImageNineSliceEditGeometry.IsValid(PendingBorder, pixels.Width, pixels.Height))
            {
                _invalidInput = true;
                ShowError("已有手动边界超出原图，请拖线修正后再应用。");
            }
            UpdateValues();
            _canvas.RegisterCallback<GeometryChangedEvent>(OnCanvasGeometryChanged);
            RegisterCallback<DetachFromPanelEvent>(OnDetached);
            try
            {
                _texture = new Texture2D(pixels.Width, pixels.Height, TextureFormat.RGBA32, false)
                {
                    name = "PSD 九宫格原图预览",
                    hideFlags = HideFlags.HideAndDontSave,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                };
                _texture.LoadRawTextureData(pixels.Rgba);
                _texture.Apply(false, true);
                _image.image = _texture;
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public bool SetBorder(PsdImageBorder border)
        {
            if (_disposed || _completed || _submitting) return false;
            if (!PsdImageNineSliceEditGeometry.IsValid(border, _pixels.Width, _pixels.Height))
            {
                _invalidInput = true;
                ShowError("边界无效：左右之和必须小于原图宽度，上下之和必须小于原图高度。请修正后再应用。");
                return false;
            }
            PendingBorder = border;
            _invalidInput = false;
            ShowError("");
            UpdateValues();
            LayoutHandles();
            return true;
        }

        public bool Apply()
        {
            if (_disposed || _completed || _submitting) return false;
            if (_invalidInput || !PsdImageNineSliceEditGeometry.IsValid(PendingBorder, _pixels.Width, _pixels.Height))
            {
                ShowError("请先修正无效边界，再应用九宫格。");
                return false;
            }
            return Submit(PsdImageNineSliceMode.Manual, PendingBorder);
        }

        public bool RestoreInherited() => Submit(PsdImageNineSliceMode.Inherit, default);

        public void Cancel()
        {
            if (_disposed || _completed || _submitting) return;
            _submitting = true;
            ReleasePointers();
            try
            {
                _onCancel();
                _completed = true;
                if (!_disposed) SetEnabled(false);
            }
            catch (Exception exception)
            {
                if (!_disposed) ShowError(exception.Message);
            }
            finally
            {
                _submitting = false;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ReleasePointers();
            UnregisterCallback<DetachFromPanelEvent>(OnDetached);
            _canvas.UnregisterCallback<GeometryChangedEvent>(OnCanvasGeometryChanged);
            for (int i = 0; i < _handles.Length; i++)
                if (_handles[i] != null && _manipulators[i] != null) _handles[i].RemoveManipulator(_manipulators[i]);
            _applyButton.clicked -= OnApplyClicked;
            _cancelButton.clicked -= Cancel;
            _inheritButton.clicked -= OnInheritClicked;
            _image.image = null;
            if (_texture != null) UnityEngine.Object.DestroyImmediate(_texture);
            _texture = null;
            _pixels = null;
            _onApply = null;
            _onCancel = null;
        }

        private bool Submit(PsdImageNineSliceMode mode, PsdImageBorder border)
        {
            if (_disposed || _completed || _submitting) return false;
            _submitting = true;
            ReleasePointers();
            try
            {
                _onApply(mode, border);
                _completed = true;
                if (!_disposed)
                {
                    ShowError("");
                    SetEnabled(false);
                }
                return true;
            }
            catch (Exception exception)
            {
                if (!_disposed) ShowError(exception.Message);
                return false;
            }
            finally
            {
                _submitting = false;
            }
        }

        private static string ModeName(PsdImageNineSliceMode mode) => mode == PsdImageNineSliceMode.Inherit ? "继承" :
            mode == PsdImageNineSliceMode.Disabled ? "关闭" : "自动";

        private static Button AddButton(VisualElement parent, string buttonName, string text, Action action)
        {
            var button = new Button(action) { name = buttonName, text = text };
            button.AddToClassList("nine-slice-editor__button");
            parent.Add(button);
            return button;
        }

        private void AddHandle(PsdImageNineSliceEdge edge, string label)
        {
            bool vertical = edge == PsdImageNineSliceEdge.Left || edge == PsdImageNineSliceEdge.Right;
            string orientation = vertical ? "vertical" : "horizontal";
            var handle = new VisualElement { name = "nineSlice" + edge, tooltip = label };
            handle.AddToClassList("nine-slice-editor__handle");
            handle.AddToClassList("nine-slice-editor__handle--" + orientation);
            var line = new VisualElement { pickingMode = PickingMode.Ignore };
            line.AddToClassList("nine-slice-editor__line");
            line.AddToClassList("nine-slice-editor__line--" + orientation);
            handle.Add(line);
            var manipulator = new SliceLineManipulator(this, edge);
            handle.AddManipulator(manipulator);
            _handles[(int)edge] = handle;
            _manipulators[(int)edge] = manipulator;
            _canvas.Add(handle);
        }

        private void OnApplyClicked() => Apply();
        private void OnInheritClicked() => RestoreInherited();

        private void OnCanvasGeometryChanged(GeometryChangedEvent evt)
        {
            if (_disposed) return;
            var rect = _canvas.contentRect;
            _displayRect = PsdImageNineSliceEditGeometry.Fit(_pixels.Width, _pixels.Height,
                rect.x + CanvasInset, rect.y + CanvasInset, rect.width - CanvasInset * 2, rect.height - CanvasInset * 2);
            if (_displayRect.Width <= 0 || _displayRect.Height <= 0) return;
            SetRect(_image, _displayRect.X, _displayRect.Y, _displayRect.Width, _displayRect.Height);
            SetRect(_backdrop, _displayRect.X, _displayRect.Y, _displayRect.Width, _displayRect.Height);
            LayoutHandles();
        }

        private void LayoutHandles()
        {
            if (_disposed || _displayRect.Width <= 0 || _displayRect.Height <= 0) return;
            var border = PendingBorder;
            SetVertical(PsdImageNineSliceEdge.Left, border.Left);
            SetVertical(PsdImageNineSliceEdge.Right, _pixels.Width - border.Right);
            SetHorizontal(PsdImageNineSliceEdge.Bottom, border.Bottom);
            SetHorizontal(PsdImageNineSliceEdge.Top, _pixels.Height - border.Top);
        }

        private void SetVertical(PsdImageNineSliceEdge edge, int pixelX)
        {
            double x = PsdImageNineSliceEditGeometry.DisplayX(Mathf.Clamp(pixelX, 0, _pixels.Width), _displayRect, _pixels.Width);
            var handle = _handles[(int)edge];
            handle.style.left = (float)x - HandleHalfWidth;
            handle.style.top = (float)_displayRect.Y;
            handle.style.height = (float)_displayRect.Height;
        }

        private void SetHorizontal(PsdImageNineSliceEdge edge, int pixelY)
        {
            double y = PsdImageNineSliceEditGeometry.DisplayY(Mathf.Clamp(pixelY, 0, _pixels.Height), _displayRect, _pixels.Height);
            var handle = _handles[(int)edge];
            handle.style.left = (float)_displayRect.X;
            handle.style.top = (float)y - HandleHalfWidth;
            handle.style.width = (float)_displayRect.Width;
        }

        private static void SetRect(VisualElement element, double x, double y, double width, double height)
        {
            element.style.left = (float)x;
            element.style.top = (float)y;
            element.style.width = (float)width;
            element.style.height = (float)height;
        }

        private void DragLine(PsdImageNineSliceEdge edge, Vector2 worldPosition)
        {
            if (_disposed || _completed || _submitting || _displayRect.Width <= 0 || _displayRect.Height <= 0) return;
            Vector2 local = _canvas.WorldToLocal(worldPosition);
            SetBorder(PsdImageNineSliceEditGeometry.MoveLine(PendingBorder, _pixels.Width, _pixels.Height,
                edge, local.x, local.y, _displayRect));
        }

        private void UpdateValues()
        {
            var border = PendingBorder;
            _values.text = $"原图 {_pixels.Width} × {_pixels.Height} px  |  左 {border.Left}  右 {border.Right}  上 {border.Top}  下 {border.Bottom} px";
        }

        private void ShowError(string error)
        {
            Error = error ?? "";
            _errorLabel.text = Error;
            _errorLabel.EnableInClassList("nine-slice-editor__error--visible", Error.Length > 0);
        }

        private void ReleasePointers()
        {
            foreach (var manipulator in _manipulators) manipulator?.Release();
        }

        private void OnDetached(DetachFromPanelEvent evt)
        {
            if (evt.target == this) Dispose();
        }

        private sealed class SliceLineManipulator : PointerManipulator
        {
            private readonly PsdImageNineSliceEditor _owner;
            private readonly PsdImageNineSliceEdge _edge;
            private int _pointerId = -1;

            public SliceLineManipulator(PsdImageNineSliceEditor owner, PsdImageNineSliceEdge edge)
            {
                _owner = owner;
                _edge = edge;
                activators.Add(new ManipulatorActivationFilter { button = MouseButton.LeftMouse });
            }

            protected override void RegisterCallbacksOnTarget()
            {
                target.RegisterCallback<PointerDownEvent>(OnDown);
                target.RegisterCallback<PointerMoveEvent>(OnMove);
                target.RegisterCallback<PointerUpEvent>(OnUp);
                target.RegisterCallback<PointerCancelEvent>(OnCancel);
                target.RegisterCallback<PointerCaptureOutEvent>(OnCaptureOut);
            }

            protected override void UnregisterCallbacksFromTarget()
            {
                Release();
                target.UnregisterCallback<PointerDownEvent>(OnDown);
                target.UnregisterCallback<PointerMoveEvent>(OnMove);
                target.UnregisterCallback<PointerUpEvent>(OnUp);
                target.UnregisterCallback<PointerCancelEvent>(OnCancel);
                target.UnregisterCallback<PointerCaptureOutEvent>(OnCaptureOut);
            }

            private void OnDown(PointerDownEvent evt)
            {
                if (_pointerId >= 0 || !CanStartManipulation(evt) || _owner._disposed || _owner._completed || _owner._submitting) return;
                _pointerId = evt.pointerId;
                target.CapturePointer(_pointerId);
                target.AddToClassList("nine-slice-editor__handle--dragging");
                target.BringToFront();
                _owner.DragLine(_edge, evt.position);
                evt.StopPropagation();
            }

            private void OnMove(PointerMoveEvent evt)
            {
                if (evt.pointerId != _pointerId || !target.HasPointerCapture(_pointerId)) return;
                _owner.DragLine(_edge, evt.position);
                evt.StopPropagation();
            }

            private void OnUp(PointerUpEvent evt)
            {
                if (evt.pointerId != _pointerId || !CanStopManipulation(evt)) return;
                _owner.DragLine(_edge, evt.position);
                Release();
                evt.StopPropagation();
            }

            private void OnCancel(PointerCancelEvent evt)
            {
                if (evt.pointerId != _pointerId) return;
                Release();
                evt.StopPropagation();
            }

            private void OnCaptureOut(PointerCaptureOutEvent evt)
            {
                if (evt.pointerId != _pointerId) return;
                _pointerId = -1;
                target.RemoveFromClassList("nine-slice-editor__handle--dragging");
            }

            public void Release()
            {
                int pointer = _pointerId;
                _pointerId = -1;
                if (target == null) return;
                if (pointer >= 0 && target.HasPointerCapture(pointer)) target.ReleasePointer(pointer);
                target.RemoveFromClassList("nine-slice-editor__handle--dragging");
            }
        }
    }
}
