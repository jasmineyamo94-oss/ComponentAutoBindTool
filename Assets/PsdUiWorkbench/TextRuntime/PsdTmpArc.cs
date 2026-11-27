using System;
using TMPro;
using UnityEngine;

namespace PsdUiWorkbench.TextRuntime
{
    [ExecuteAlways, DisallowMultipleComponent, RequireComponent(typeof(TextMeshProUGUI))]
    [AddComponentMenu("")]
    public sealed class PsdTmpArc : MonoBehaviour
    {
        [SerializeField, HideInInspector] private Rect _bounds;
        [SerializeField, HideInInspector] private float _bend;
        [SerializeField, HideInInspector] private float _rotation;
        [SerializeField, HideInInspector] private float _sourceFontSize;
        [SerializeField, HideInInspector] private float _sourceOriginDelta;
        [SerializeField, HideInInspector] private bool _centered;
        [SerializeField, HideInInspector] private string _sourceText;
        private TextMeshProUGUI _text;
        private Vector3[] _pending;
        private bool _applied;

        // 坐标为相对 PSD 基线锚点的画布单位。originX 是锚点在最终 TMP 的局部 X。
        public bool Configure(Rect bounds, float bend, float rotation, float originX, bool centered)
        {
            _text ??= GetComponent<TextMeshProUGUI>();
            if (!Valid(bounds, bend, rotation) || !float.IsFinite(originX) || _text == null) return false;
            _text.ForceMeshUpdate(true, true);
            if (!LinesSupported(_text.textInfo)) return false;
            var first = _text.textInfo.characterInfo[0];
            _bounds = bounds;
            _bend = bend;
            _rotation = rotation;
            _sourceText = _text.text;
            _sourceFontSize = _text.fontSize;
            _centered = centered;
            _sourceOriginDelta = originX - first.origin;
            _applied = false;
            _text.ForceMeshUpdate(true, true);
            return _applied;
        }

        private void OnEnable()
        {
            _text = GetComponent<TextMeshProUGUI>();
            if (_text == null) return;
            _text.OnPreRenderText += Deform;
            _text.SetVerticesDirty();
        }

        private void OnDisable()
        {
            if (_text == null) return;
            _text.OnPreRenderText -= Deform;
            _text.SetVerticesDirty();
        }

        private static bool Valid(Rect bounds, float bend, float rotation) =>
            float.IsFinite(bounds.xMin) && float.IsFinite(bounds.xMax) && float.IsFinite(bounds.yMin) && float.IsFinite(bounds.yMax) &&
            bounds.width >= 1 && bounds.height > 0 && float.IsFinite(bend) && bend != 0 && Mathf.Abs(bend) <= 30 &&
            float.IsFinite(rotation) && Mathf.Abs(rotation) <= 180;

        private static bool LinesSupported(TMP_TextInfo info) => info != null && info.lineCount == 1 &&
            info.characterCount > 0 && info.characterCount <= 4096;

        private void Deform(TMP_TextInfo info)
        {
            _applied = false;
            if (!Valid(_bounds, _bend, _rotation) || !LinesSupported(info) || _sourceFontSize <= 0) return;
            float scale = _text.fontSize / _sourceFontSize;
            if (!float.IsFinite(scale) || scale <= 0) return;
            var first = info.characterInfo[0];
            float baseline = first.baseLine;
            float origin = first.origin + _sourceOriginDelta * scale;
            float left = _bounds.xMin * scale, width = _bounds.width * scale;
            if (_text.text != _sourceText)
            {
                float advance = info.characterInfo[info.characterCount - 1].xAdvance - first.origin;
                if (!float.IsFinite(advance) || advance < 1) return;
                if (_centered) origin = first.origin + advance / 2;
                else origin = first.origin;
                width = advance;
                left = _centered ? -width / 2 : 0;
            }
            double edge = (_bend > 0 ? _bounds.yMax : _bounds.yMin) * scale;
            double rad = -_rotation * (Math.PI / 180);
            double cos = Math.Cos(rad), sin = Math.Sin(rad), k = _bend / 100d;
            int required = info.characterCount * 4;
            if (_pending == null || _pending.Length < required) _pending = new Vector3[Mathf.NextPowerOfTwo(required)];
            // 先验证整行再一次性提交，异常排版不留下半行变形。
            bool anyVisible = false;
            for (int i = 0; i < info.characterCount; i++)
            {
                var ch = info.characterInfo[i];
                if (!ch.isVisible) continue;
                if (ch.elementType != TMP_TextElementType.Character) return;
                anyVisible = true;
                var vertices = info.meshInfo[ch.materialReferenceIndex].vertices;
                for (int j = 0; j < 4; j++)
                {
                    var v = vertices[ch.vertexIndex + j];
                    if (!TryWarp(v.x - origin, baseline - v.y, left, width, edge, k, out double x, out double y)) return;
                    _pending[i * 4 + j] = new Vector3(origin + (float)(cos * x + sin * y),
                        baseline + (float)(sin * x - cos * y), v.z);
                }
            }
            if (!anyVisible) return;
            for (int i = 0; i < info.characterCount; i++)
            {
                var ch = info.characterInfo[i];
                if (!ch.isVisible) continue;
                var vertices = info.meshInfo[ch.materialReferenceIndex].vertices;
                for (int j = 0; j < 4; j++) vertices[ch.vertexIndex + j] = _pending[i * 4 + j];
            }
            _applied = true;
        }

        private static bool TryWarp(double sx, double sy, double left, double width, double edge, double k, out double x, out double y)
        {
            // 使用 Photoshop 原生正、负弧形对照拟合的整行逆映射；迭代求出 TMP 顶点的正向位置。
            x = sx;
            y = sy;
            double center = left + width / 2, k2 = k * k;
            for (int i = 0; i < 8; i++)
            {
                double u = 2 * (x - center) / width, u2 = u * u;
                double z = 2 * (y - edge);
                double dx = width * u * (0.3707223282 * k2 + 0.6649268571 * k * z / width - 0.3344006144 * k2 * u2 -
                    0.0085611640 * k - 0.0798423517 * k2 * z / width + 0.0023123317 * k * u2);
                double dy = k * width * (0.4019194779 - 0.3655158626 * u2) + k * z * (-0.0002283395 - 0.0546477624 * u2) +
                    k2 * width * (-0.0022159428 - 0.0343705922 * u2);
                x = sx - dx;
                y = sy - dy;
                if (!double.IsFinite(x) || !double.IsFinite(y) || Math.Abs(x - sx) > width || Math.Abs(y - sy) > width) return false;
            }
            return true;
        }
    }
}
