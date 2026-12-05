using UnityEngine;

namespace HoloCardPackDemo
{
    [DisallowMultipleComponent]
    public sealed class HoloCardPackDemo : MonoBehaviour
    {
        private enum Stage { Sealed, FinishingTear, Dealing, Spread }

        [SerializeField] private Camera _camera;
        [SerializeField] private Material _packMaterial;
        [SerializeField] private Material _cardMaterial;

        private const int CardCount = 5;
        private const float PackWidth = 2.25f;
        private const float PackHeight = 3.1f;
        private const float DealDuration = 1.45f;
        private const float DealDelay = 0.075f;
        private const float AutoFinishThreshold = 0.55f;
        private readonly HoloCardView[] _cards = new HoloCardView[CardCount];
        private readonly float[] _focus = new float[CardCount];
        private readonly Vector2[] _cardUv = new Vector2[CardCount];
        private TearablePack _pack;
        private Transform _backdrop;
        private Renderer _backdropRenderer;
        private Material _backdropMaterial;
        private MaterialPropertyBlock _backdropProperties;
        private static readonly int ShadowEllipse = Shader.PropertyToID("_ShadowEllipse");
        private Stage _stage;
        private float _elapsed;
        private float _progress;
        private float _pressProgress;
        private float _pull;
        private float _pressWidth;
        private float _packScale;
        private float _touchHold;
        private int _direction;
        private int _fingerId = -1;
        private int _selected = -1;
        private bool _pressed;
        private bool _moved;
        private bool _touchInput;
        private Vector2 _pressPoint;
        private Vector2 _pointer;
        private Vector2 _viewSize;
        private GUIStyle _hintStyle;
        private GUIStyle _buttonStyle;
        private Font _font;
        private bool _hasChinese;

        private void Awake()
        {
            if (!_camera || !_packMaterial || !_cardMaterial)
            {
                Debug.LogError("开包演示缺少场景相机或材质引用。", this);
                enabled = false;
                return;
            }

            _pack = MakeChild("Foil pouch").AddComponent<TearablePack>();
            _pack.Initialize(_packMaterial);
            for (int i = 0; i < CardCount; i++)
            {
                _cards[i] = MakeChild($"Card {i + 1:00}").AddComponent<HoloCardView>();
                _cards[i].Initialize(_cardMaterial, i);
            }

            var backdrop = GameObject.CreatePrimitive(PrimitiveType.Quad);
            backdrop.name = "Paper backdrop";
            _backdrop = backdrop.transform;
            _backdrop.SetParent(transform, false);
            Destroy(backdrop.GetComponent<Collider>());
            _backdropRenderer = backdrop.GetComponent<MeshRenderer>();
            // 先画纸面，使半透明的彩带始终与纸面颜色混合。
            _backdropMaterial = new Material(_packMaterial) { renderQueue = (int)UnityEngine.Rendering.RenderQueue.Background };
            _backdropRenderer.sharedMaterial = _backdropMaterial;
            _backdropProperties = new MaterialPropertyBlock();
            _backdropProperties.SetFloat("_BackdropMode", 1f);
            // 字体由系统提供；没有中文字形的平台显示英文操作提示。
            _font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "PingFang SC", "Noto Sans CJK SC", "Droid Sans Fallback", "Arial" }, 28);
            _hasChinese = _font && _font.HasCharacter('撕');
            UpdateLayout();
            ResetPack();
        }

        private GameObject MakeChild(string childName)
        {
            var child = new GameObject(childName);
            child.transform.SetParent(transform, false);
            return child;
        }

        private void ResetPack()
        {
            _stage = Stage.Sealed;
            _elapsed = _progress = _pull = _touchHold = 0f;
            _pressed = false;
            _selected = _fingerId = -1;
            _direction = 1;
            _pack.gameObject.SetActive(true);
            _pack.SetTear(0f, _direction, 0f);
            PosePack();
            for (int i = 0; i < CardCount; i++)
            {
                _focus[i] = 0f;
                _cardUv[i] = new Vector2(0.5f, 0.5f);
                _cards[i].SetFocus(_cardUv[i], 0f);
                _cards[i].gameObject.SetActive(false);
            }
            SetShadow(1f);
        }

        private void Update()
        {
            UpdateLayout();
            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.05f);
            _elapsed += dt;
            ReadPointer();
            if (Input.GetKeyDown(KeyCode.Space) || Input.GetKeyDown(KeyCode.Return))
            {
                if (_stage == Stage.Spread) ResetPack();
                else if (_stage == Stage.Sealed) FinishTear();
            }

            switch (_stage)
            {
                case Stage.Sealed:
                    if (!_pressed) _pull = Mathf.MoveTowards(_pull, 0f, 3f * dt);
                    PosePack();
                    break;
                case Stage.FinishingTear:
                    _progress = Mathf.MoveTowards(_progress, 1f, dt * 2.8f);
                    PosePack();
                    if (_progress >= 1f) Deal();
                    break;
                case Stage.Dealing:
                    AnimateDeal();
                    break;
                case Stage.Spread:
                    UpdateSpread(dt);
                    break;
            }
        }

        private void UpdateLayout()
        {
            float distance = -_camera.transform.position.z;
            float height = 2f * distance * Mathf.Tan(0.5f * _camera.fieldOfView * Mathf.Deg2Rad);
            Vector2 size = new Vector2(_camera.aspect * height, height);
            if ((size - _viewSize).sqrMagnitude < 0.000001f) return;
            _viewSize = size;
            _packScale = Mathf.Min(size.y * 0.61f / PackHeight, size.x * 0.70f / PackWidth);
            const float depth = 4f;
            _backdrop.localPosition = Vector3.forward * depth;
            float cover = (distance + depth) / distance;
            _backdrop.localScale = new Vector3(size.x * cover, size.y * cover, 1f);
            SetShadow(_stage == Stage.Spread ? 0f : 1f);
        }

        private void SetShadow(float weight)
        {
            float width = PackWidth * _packScale / _viewSize.x;
            float floor = 0.52f - 0.57f * PackHeight * _packScale / _viewSize.y;
            _backdropProperties.SetVector(ShadowEllipse, new Vector4(0.5f, floor, width * 0.46f * weight, 0.017f * weight));
            _backdropRenderer.SetPropertyBlock(_backdropProperties);
        }

        private void PosePack()
        {
            float motion = Mathf.Sin(_elapsed * 1.8f);
            _pack.transform.localPosition = new Vector3(0f, _viewSize.y * 0.02f + motion * 0.025f * _packScale, 0f);
            _pack.transform.localScale = Vector3.one * _packScale;
            _pack.transform.localRotation = Quaternion.Euler(1.6f * motion - _pull * 5f,
                Mathf.Sin(_elapsed * 1.05f) * 5f, motion * 1.3f - _direction * Mathf.Abs(_pull) * 3f);
            _pack.SetTear(_progress, _direction, _pull);
        }

        private void ReadPointer()
        {
            if (Input.touchCount > 0 || _fingerId >= 0)
            {
                _touchInput = true;
                for (int i = 0; i < Input.touchCount; i++)
                {
                    Touch touch = Input.GetTouch(i);
                    if (touch.phase == TouchPhase.Began && _fingerId < 0) _fingerId = touch.fingerId;
                    if (touch.fingerId != _fingerId) continue;
                    _pointer = touch.position;
                    switch (touch.phase)
                    {
                        case TouchPhase.Began: BeginPress(_pointer); break;
                        case TouchPhase.Moved: DragTo(_pointer); break;
                        case TouchPhase.Ended: EndPress(_pointer); _fingerId = -1; break;
                        case TouchPhase.Canceled: _pressed = false; _fingerId = -1; break;
                    }
                    return;
                }
                _pressed = false;
                _fingerId = -1;
                return;
            }

            // 触摸平台也可能产生模拟鼠标；抬指后一帧不应立即变成鼠标悬停。
            if (_touchInput && !Input.GetMouseButtonDown(0) && (new Vector2(Input.mousePosition.x, Input.mousePosition.y) - _pointer).sqrMagnitude < 1f) return;
            if (_touchInput && Application.isMobilePlatform && !Input.GetMouseButtonDown(0)) return;
            _touchInput = false;
            _pointer = Input.mousePosition;
            if (Input.GetMouseButtonDown(0)) BeginPress(_pointer);
            if (Input.GetMouseButton(0)) DragTo(_pointer);
            if (Input.GetMouseButtonUp(0)) EndPress(_pointer);
        }

        private Vector3 OnPlane(Vector2 screen, float z)
        {
            return _camera.ScreenToWorldPoint(new Vector3(screen.x, screen.y, z - _camera.transform.position.z));
        }

        private void BeginPress(Vector2 point)
        {
            if (_stage == Stage.Spread)
            {
                _pressed = IsReplayPoint(point);
                return;
            }
            if (_stage != Stage.Sealed) return;
            Vector3 local = _pack.transform.InverseTransformPoint(OnPlane(point, 0f));
            if (Mathf.Abs(local.x) > PackWidth * 0.53f || Mathf.Abs(local.y) > PackHeight * 0.52f) return;
            _pressed = true;
            _moved = false;
            _pressPoint = point;
            _pressProgress = _progress;
            _pressWidth = Mathf.Max(1f, PackWidth * _packScale * _camera.pixelWidth / _viewSize.x);
        }

        private void DragTo(Vector2 point)
        {
            if (!_pressed || _stage != Stage.Sealed) return;
            Vector2 delta = (point - _pressPoint) / _pressWidth;
            if (delta.sqrMagnitude > 0.0009f) _moved = true;
            _pull = Mathf.Clamp(delta.y * 2f, -1f, 1f);
            if (Mathf.Abs(delta.x) < 0.03f) return;
            if (_progress <= 0f) _direction = delta.x < 0f ? -1 : 1;
            float travel = _pressProgress > 0f ? Mathf.Abs(delta.x) : delta.x * _direction;
            _progress = Mathf.Clamp01(Mathf.Max(_progress, _pressProgress + travel / 0.85f));
            if (_progress >= 1f) FinishTear();
        }

        private void EndPress(Vector2 point)
        {
            if (!_pressed) return;
            if (_stage == Stage.Spread)
            {
                _pressed = false;
                if (IsReplayPoint(point)) ResetPack();
                return;
            }
            DragTo(point);
            _pressed = false;
            if (_stage == Stage.Sealed && (!_moved || _progress > AutoFinishThreshold)) FinishTear();
        }

        private void FinishTear()
        {
            _pressed = false;
            _stage = Stage.FinishingTear;
        }

        private void Deal()
        {
            _stage = Stage.Dealing;
            _elapsed = 0f;
            for (int i = 0; i < CardCount; i++) PoseFlight(i, 0f);
        }

        private void AnimateDeal()
        {
            float release = Mathf.Clamp01(_elapsed / 0.82f);
            _pack.SetRelease(release, _direction);
            SetShadow(1f - release);
            if (release >= 1f) _pack.gameObject.SetActive(false);
            for (int i = 0; i < CardCount; i++)
            {
                float t = Mathf.Clamp01((_elapsed - i * DealDelay) / DealDuration);
                _cards[i].gameObject.SetActive(t > 0f);
                PoseFlight(i, t);
            }
            if (_elapsed >= DealDuration + (CardCount - 1) * DealDelay) _stage = Stage.Spread;
        }

        // 横屏单排、窄屏两排，都以可见宽高计算，给检查卡面时的抬升预留空间。
        private void RestPose(int index, out Vector3 position, out float scale, out float roll)
        {
            bool compact = _camera.aspect < 1.1f;
            int count = compact ? (index < 3 ? 3 : 2) : CardCount;
            int slot = compact && index >= 3 ? index - 3 : index;
            scale = Mathf.Min(_viewSize.x / (count == 5 ? 5.7f : 3.76f), _viewSize.y * (compact ? 0.24f : 0.36f));
            float across = slot - (count - 1) * 0.5f;
            float y = _viewSize.y * 0.025f;
            if (compact) y += (index < 3 ? 0.82f : -0.82f) * scale;
            position = new Vector3(across * scale * 1.055f, y - Mathf.Abs(across) * 0.028f * scale, 0.02f * Mathf.Abs(across));
            roll = -across * 2.2f;
        }

        private void PoseFlight(int index, float t)
        {
            RestPose(index, out Vector3 rest, out float scale, out float roll);
            Transform card = _cards[index].transform;
            float circle = Mathf.Sin(Mathf.PI * t);
            float settle = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.25f, 0.94f, t));
            float phase = (t * 1.05f + index / (float)CardCount) * Mathf.PI * 2f;
            Vector3 spiral = new Vector3(
                Mathf.Cos(phase) * Mathf.Min(_viewSize.x * 0.30f, _viewSize.y * 0.43f) * circle,
                Mathf.Sin(phase) * circle * _viewSize.y * 0.13f + Mathf.Sin(Mathf.PI * Mathf.Sqrt(t)) * _viewSize.y * 0.26f,
                Mathf.Lerp(0.22f, -0.52f, circle) + Mathf.Sin(phase) * circle * 0.25f);
            card.localPosition = Vector3.LerpUnclamped(spiral, rest, settle);
            card.localScale = Vector3.one * Mathf.Lerp(Mathf.Min(_packScale * 1.7f, scale), scale, settle);
            card.localRotation = Quaternion.Euler(11f * circle, Mathf.Sin(phase) * 34f * circle, roll * settle + Mathf.Cos(phase) * 24f * circle);
        }

        private void UpdateSpread(float dt)
        {
            bool checkHit = !_touchInput || _fingerId >= 0;
            if (checkHit)
            {
                _selected = -1;
                for (int i = 0; i < CardCount; i++)
                {
                    RestPose(i, out Vector3 pos, out float scale, out float roll);
                    Vector3 local = Quaternion.Euler(0f, 0f, -roll) * (OnPlane(_pointer, pos.z) - pos) / scale;
                    Vector2 uv = new Vector2(local.x + 0.5f, local.y / 1.4f + 0.5f);
                    if (uv.x < 0f || uv.x > 1f || uv.y < 0f || uv.y > 1f) continue;
                    _selected = i;
                    _cardUv[i] = uv;
                    _touchHold = 1.1f;
                    break;
                }
            }
            else if ((_touchHold -= dt) <= 0f) _selected = -1;

            for (int i = 0; i < CardCount; i++)
            {
                RestPose(i, out Vector3 pos, out float scale, out float roll);
                float amount = Mathf.Lerp(_focus[i], i == _selected ? 1f : 0f, 1f - Mathf.Exp(-dt * 13f));
                _focus[i] = amount;
                pos += new Vector3(0f, 0.09f * scale, -0.52f) * amount;
                Transform card = _cards[i].transform;
                card.localPosition = pos;
                card.localRotation = Quaternion.Euler(0f, 0f, roll * (1f - amount));
                card.localScale = Vector3.one * (scale * (1f + amount * 0.14f));
                _cards[i].SetFocus(_cardUv[i], amount);
            }
        }

        private void OnApplicationFocus(bool hasFocus)
        {
            if (hasFocus) return;
            _pressed = false;
            _fingerId = -1;
        }

        private float UiScale => Mathf.Clamp(Mathf.Min(_camera.pixelWidth / 480f, _camera.pixelHeight / 680f), 0.75f, 2.4f);

        private Rect ReplayRect()
        {
            float scale = UiScale;
            float height = _camera.pixelHeight;
            float bottom = height - Mathf.Max(height * 0.055f, Screen.safeArea.yMin + 12f * scale);
            return new Rect(_camera.pixelWidth * 0.5f - 64f * scale, bottom - 40f * scale, 128f * scale, 40f * scale);
        }

        private bool IsReplayPoint(Vector2 point)
        {
            return ReplayRect().Contains(new Vector2(point.x, _camera.pixelHeight - point.y));
        }

        private void OnGUI()
        {
            if (!enabled || _stage == Stage.Dealing || _stage == Stage.FinishingTear) return;
            if (_hintStyle == null)
            {
                _hintStyle = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.MiddleCenter, font = _font };
                _hintStyle.normal.textColor = new Color(0.27f, 0.26f, 0.31f);
                _buttonStyle = new GUIStyle(_hintStyle) { fontStyle = FontStyle.Bold };
                _buttonStyle.normal.textColor = Color.white;
            }
            float uiScale = UiScale;
            _hintStyle.fontSize = Mathf.RoundToInt(16f * uiScale);
            _buttonStyle.fontSize = _hintStyle.fontSize;
            Rect button = ReplayRect();
            if (_stage == Stage.Sealed)
            {
                string hint = _progress > 0f
                    ? (_hasChinese ? "继续横向拖动，撕开封条" : "Keep dragging to finish the tear")
                    : (_hasChinese ? "向左或向右拖动，撕开卡包" : "Drag left or right to tear open");
                GUI.Label(new Rect(0f, button.y, _camera.pixelWidth, button.height), hint, _hintStyle);
            }
            else
            {
                GUI.DrawTexture(button, Texture2D.whiteTexture, ScaleMode.StretchToFill, true, 0f,
                    new Color(0.19f, 0.18f, 0.23f), 0f, 20f * uiScale);
                GUI.Label(button, _hasChinese ? "再开一包" : "Open another", _buttonStyle);
            }
        }

        private void OnDestroy()
        {
            if (_backdropMaterial) Destroy(_backdropMaterial);
            if (_font) Destroy(_font);
        }
    }
}
