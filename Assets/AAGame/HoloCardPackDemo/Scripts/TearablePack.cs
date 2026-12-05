using UnityEngine;
using UnityEngine.Rendering;

namespace HoloCardPackDemo
{
    public sealed class TearablePack : MonoBehaviour
    {
        private const float Width = 2.25f;
        private const float Height = 3.1f;
        private const int Columns = 64;
        private const int BeamCount = 9;
        private const int BeamSteps = 12;
        private const int SparkCount = 18;

        private Surface _body;
        private Surface _strip;
        private Surface _mouth;
        private Surface _light;
        private float _progress;
        private float _pull;
        private float _release;
        private int _direction = 1;
        private bool _releasing;
        private float _seamSeed;

        public void Initialize(Material packMaterial)
        {
            if (_body != null)
                return;

            // 上下两片共享相同的横向采样点和 UV，封袋状态下图案连续。
            _body = CreateSurface("袋身", packMaterial, Columns, 4);
            _strip = CreateSurface("封条", packMaterial, Columns, 2);
            _mouth = CreateSurface("裂口铝箔", packMaterial, Columns, 2);
            _light = CreateLight(packMaterial);
            SetSolidColor(_mouth);
            SetSolidColor(_light);
            _seamSeed = Random.value * 20f;
            UpdateWrapper();
            _mouth.Renderer.enabled = false;
            _light.Renderer.enabled = false;
        }

        public void SetTear(float progress, int direction, float pull)
        {
            if (_body == null)
                return;

            progress = Mathf.Clamp01(progress);
            direction = direction >= 0 ? 1 : -1;
            pull = Mathf.Clamp(pull, -1f, 1f);
            if (!_releasing && progress == _progress && direction == _direction && pull == _pull)
                return;

            if (_releasing)
            {
                _body.ResetPose();
                _mouth.ResetPose();
                _strip.ResetPose();
                _seamSeed = Random.value * 20f;
            }

            _progress = progress;
            _pull = pull;
            _direction = direction;
            _release = 0f;
            _releasing = false;
            _body.Renderer.enabled = true;
            _strip.Renderer.enabled = true;
            _mouth.Renderer.enabled = progress > 0f;
            _light.Renderer.enabled = progress > 0f;
            UpdateWrapper();
        }

        public void SetRelease(float t, int direction)
        {
            if (_body == null)
                return;

            direction = direction >= 0 ? 1 : -1;
            if (!_releasing)
            {
                SetTear(1f, direction, _pull);
                _releasing = true;
            }

            _release = Mathf.Clamp01(t);
            float flight = 1f - (1f - _release) * (1f - _release);
            _strip.Transform.localPosition = new Vector3(direction * 3.7f * flight,
                flight * 5f - _release * _release * 1.9f, -flight * 0.9f);
            _strip.Transform.localRotation = Quaternion.Euler(flight * 75f, flight * direction * 85f,
                -direction * flight * 105f);
            float drop = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.10f, 0.94f, _release));
            _body.Transform.localPosition = new Vector3(-direction * drop * 0.25f, -drop * 8f, 0f);
            _body.Transform.localRotation = Quaternion.Euler(0f, 0f, direction * drop * 15f);
            _mouth.Transform.SetLocalPositionAndRotation(_body.Transform.localPosition, _body.Transform.localRotation);
            bool visible = t < 1f;
            _body.Renderer.enabled = visible;
            _mouth.Renderer.enabled = visible;
            _strip.Renderer.enabled = visible;
            _light.Renderer.enabled = visible;
        }

        private void Update()
        {
            if (_light != null && _light.Renderer.enabled)
                UpdateLight(Time.time);
        }

        private float Seam(float u)
        {
            float wave = Mathf.Sin(u * 7f + _seamSeed) * 0.009f;
            float grain = Mathf.PerlinNoise(u * 29f + _seamSeed, 3.2f) - 0.5f;
            return 0.84f + wave + grain * 0.029f;
        }

        private static Vector3 FoilPoint(float u, float v)
        {
            float x = (u - 0.5f) * Width;
            float y = (v - 0.5f) * Height;
            float seal = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(Mathf.Min(v, 1f - v) * 11f));
            float bulge = Mathf.Sin(u * Mathf.PI) * seal;
            return new Vector3(x * (1f - 0.015f * seal), y, -0.115f * bulge);
        }

        private void UpdateWrapper()
        {
            float tip = _direction > 0 ? _progress : 1f - _progress;
            for (int column = 0; column <= Columns; column++)
            {
                float u = (float)column / Columns;
                float seam = Seam(u);
                float tornLength = Mathf.Max(0f, (tip - u) * _direction * Width);
                float opening = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(tornLength / 0.30f));
                float tooth = (column % 2 == 0 ? 0.0038f : 0f);
                Vector3 lip = FoilPoint(u, seam);
                Vector3 openingOffset = new Vector3(0f, -opening * 0.065f, -opening * 0.052f);

                SetBodyPoint(column, 0, u, tooth, Vector3.zero);
                SetBodyPoint(column, 1, u, 0.072f, Vector3.zero);
                SetBodyPoint(column, 2, u, 0.48f, Vector3.zero);
                SetBodyPoint(column, 3, u, seam - 0.075f, openingOffset * 0.22f);
                SetBodyPoint(column, 4, u, seam, openingOffset);

                // 裂口薄边位于袋身前方。位移为零时三行重合，尚未撕到的部分不可见。
                _mouth.Set(column, 0, lip + openingOffset + Vector3.back * 0.002f, Vector2.zero,
                    new Color32(242, 242, 250, 255));
                _mouth.Set(column, 1, lip + openingOffset + new Vector3(0f, 0.015f, -0.003f) * opening,
                    Vector2.zero, new Color32(97, 131, 168, 255));
                _mouth.Set(column, 2, lip + Vector3.forward * opening * 0.03f, Vector2.zero,
                    new Color32(21, 22, 54, 255));

                // 从当下的裂尖沿弧长卷起；卷边以前的箔面与袋身保持原位置。
                float radius = Mathf.Lerp(0.60f, 0.34f, _progress);
                float angle = tornLength / radius;
                float raised = radius * (1f - Mathf.Cos(angle));
                Vector3 curl = new Vector3(_direction * (tornLength - radius * Mathf.Sin(angle)),
                    raised * 0.74f + tornLength * (0.10f + _pull * 0.13f),
                    -raised * 0.90f - tornLength * 0.05f);
                float shade = 0.80f + 0.20f * Mathf.Cos(angle - 0.16f);
                Color tint = new Color(shade, shade, Mathf.Min(1f, shade + 0.018f), 1f);
                SetStripPoint(column, 0, u, seam, curl, tint);
                SetStripPoint(column, 1, u, 0.932f, curl, tint);
                SetStripPoint(column, 2, u, 1f - tooth, curl, tint);
            }
            _body.Upload();
            _strip.Upload();
            _mouth.Upload();
        }

        private void SetBodyPoint(int column, int row, float u, float v, Vector3 offset)
        {
            _body.Set(column, row, FoilPoint(u, v) + offset, new Vector2(u, v), Color.white);
        }

        private void SetStripPoint(int column, int row, float u, float v, Vector3 curl, Color tint)
        {
            _strip.Set(column, row, FoilPoint(u, v) + curl, new Vector2(u, v), tint);
        }

        private void UpdateLight(float time)
        {
            float tail = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.16f, 0.88f, _release));
            float intensity = 1f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.42f, 0.92f, _release));
            for (int i = 0; i < BeamCount; i++)
            {
                float u = (i + 0.5f) / BeamCount;
                float along = _direction > 0 ? u : 1f - u;
                float opened = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01((_progress - along) * 11f));
                Color tint = Color.HSVToRGB(Mathf.Repeat(0.86f - u * 0.80f, 1f), 0.54f, 1f);
                Vector3 origin = FoilPoint(u, Seam(u)) + new Vector3(0f, -0.04f, 0.07f);
                for (int step = 0; step <= BeamSteps; step++)
                {
                    float s = (float)step / BeamSteps;
                    float path = Mathf.Lerp(tail, 1f, s);
                    float reach = (1.15f + 0.45f * Mathf.Sin(i * 4.27f)) * opened;
                    Vector3 center = origin + new Vector3(
                        ((u - 0.5f) * 1.12f + Mathf.Sin(time * 1.7f + path * 5f + i) * 0.18f) * path * path,
                        path * (reach + _release * 5f), path * 0.12f);
                    float half = 0.071f * (1f - s) * opened * (1f - tail);
                    tint.a = opened * intensity * (1f - s) * 0.82f;
                    int first = (i * (BeamSteps + 1) + step) * 2;
                    _light.Set(first, center - Vector3.right * half, Vector2.zero, tint);
                    _light.Set(first + 1, center + Vector3.right * half, Vector2.zero, tint);
                }
            }

            int sparkStart = BeamCount * (BeamSteps + 1) * 2;
            for (int i = 0; i < SparkCount; i++)
            {
                float u = Mathf.Repeat(i * 0.618034f + 0.07f, 1f);
                float along = _direction > 0 ? u : 1f - u;
                float age = Mathf.Repeat(time * 0.82f + i * 0.41f, 1f);
                float density = Mathf.Clamp01((_progress - along) * 12f) * intensity;
                float pulse = Mathf.Sin(Mathf.PI * age) * density;
                float size = (i % 4 == 0 ? 0.047f : 0.025f) * pulse;
                Vector3 center = FoilPoint(u, Seam(u)) + new Vector3(
                    (u - 0.5f) * age * 0.8f + Mathf.Sin(age * 6f + i) * 0.055f,
                    age * (1.60f + u * 0.54f) + _release * 3f, 0.03f);
                Color color = Color.Lerp(Color.HSVToRGB(u, 0.40f, 1f), Color.white, 0.55f);
                color.a = pulse;
                int first = sparkStart + i * 4;
                _light.Set(first, center + Vector3.up * size, Vector2.zero, color);
                _light.Set(first + 1, center + Vector3.left * size * 0.51f, Vector2.zero, color);
                _light.Set(first + 2, center + Vector3.right * size * 0.51f, Vector2.zero, color);
                _light.Set(first + 3, center + Vector3.down * size, Vector2.zero, color);
            }
            _light.Upload();
        }

        private Surface CreateSurface(string label, Material material, int columns, int rows)
        {
            int[] indices = new int[columns * rows * 6];
            int cursor = 0;
            for (int row = 0; row < rows; row++)
            {
                for (int col = 0; col < columns; col++)
                {
                    int first = row * (columns + 1) + col;
                    AddQuad(indices, ref cursor, first, first + 1, first + columns + 1, first + columns + 2);
                }
            }
            return new Surface(transform, label, material, (columns + 1) * (rows + 1), columns + 1, indices);
        }

        private Surface CreateLight(Material material)
        {
            int[] indices = new int[(BeamCount * BeamSteps + SparkCount) * 6];
            int cursor = 0;
            for (int beam = 0; beam < BeamCount; beam++)
            {
                for (int step = 0; step < BeamSteps; step++)
                {
                    int first = (beam * (BeamSteps + 1) + step) * 2;
                    AddQuad(indices, ref cursor, first, first + 1, first + 2, first + 3);
                }
            }
            int sparkStart = BeamCount * (BeamSteps + 1) * 2;
            for (int spark = 0; spark < SparkCount; spark++)
            {
                int first = sparkStart + spark * 4;
                AddQuad(indices, ref cursor, first, first + 1, first + 2, first + 3);
            }
            return new Surface(transform, "裂口流光", material, sparkStart + SparkCount * 4, 0, indices);
        }

        private static void AddQuad(int[] indices, ref int cursor, int a, int b, int c, int d)
        {
            indices[cursor++] = a;
            indices[cursor++] = c;
            indices[cursor++] = b;
            indices[cursor++] = b;
            indices[cursor++] = c;
            indices[cursor++] = d;
        }

        private static void SetSolidColor(Surface surface)
        {
            MaterialPropertyBlock properties = new MaterialPropertyBlock();
            properties.SetFloat("_SolidColor", 1f);
            surface.Renderer.SetPropertyBlock(properties);
        }

        private void OnDestroy()
        {
            _body?.Dispose();
            _strip?.Dispose();
            _mouth?.Dispose();
            _light?.Dispose();
        }

        private sealed class Surface
        {
            public readonly Transform Transform;
            public readonly MeshRenderer Renderer;

            private readonly Mesh _mesh;
            private readonly Vector3[] _vertices;
            private readonly Vector2[] _uv;
            private readonly Color32[] _colors;
            private readonly int _stride;

            public Surface(Transform parent, string label, Material material, int count, int stride, int[] indices)
            {
                GameObject child = new GameObject(label);
                Transform = child.transform;
                Transform.SetParent(parent, false);
                child.layer = parent.gameObject.layer;
                Renderer = child.AddComponent<MeshRenderer>();
                Renderer.sharedMaterial = material;
                Renderer.shadowCastingMode = ShadowCastingMode.Off;
                Renderer.receiveShadows = false;
                Renderer.lightProbeUsage = LightProbeUsage.Off;
                Renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
                _stride = stride;
                _vertices = new Vector3[count];
                _uv = new Vector2[count];
                _colors = new Color32[count];
                _mesh = new Mesh { name = label };
                _mesh.MarkDynamic();
                _mesh.vertices = _vertices;
                Vector3[] normals = new Vector3[count];
                for (int i = 0; i < count; i++)
                    normals[i] = Vector3.back;
                _mesh.normals = normals;
                _mesh.SetIndices(indices, MeshTopology.Triangles, 0, false);
                _mesh.bounds = new Bounds(Vector3.up * 2f, new Vector3(9f, 14f, 4f));
                child.AddComponent<MeshFilter>().sharedMesh = _mesh;
            }

            public void Set(int column, int row, Vector3 vertex, Vector2 uv, Color32 color)
            {
                Set(row * _stride + column, vertex, uv, color);
            }

            public void Set(int index, Vector3 vertex, Vector2 uv, Color32 color)
            {
                _vertices[index] = vertex;
                _uv[index] = uv;
                _colors[index] = color;
            }

            public void Upload()
            {
                _mesh.vertices = _vertices;
                _mesh.uv = _uv;
                _mesh.colors32 = _colors;
            }

            public void ResetPose()
            {
                Transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
            }

            public void Dispose()
            {
                Object.Destroy(_mesh);
                if (Transform != null)
                    Object.Destroy(Transform.gameObject);
            }
        }
    }
}
