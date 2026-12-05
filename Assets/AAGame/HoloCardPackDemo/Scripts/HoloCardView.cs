using UnityEngine;

namespace HoloCardPackDemo
{
    public sealed class HoloCardView : MonoBehaviour
    {
        private static readonly int CardMode = Shader.PropertyToID("_CardMode");
        private static readonly int CardIndex = Shader.PropertyToID("_CardIndex");
        private static readonly int Focus = Shader.PropertyToID("_Focus");

        private Mesh _mesh;
        private MeshRenderer _renderer;
        private MaterialPropertyBlock _properties;

        public void Initialize(Material material, int index)
        {
            if (_renderer == null)
            {
                var surface = new GameObject("卡面", typeof(MeshFilter), typeof(MeshRenderer));
                surface.transform.SetParent(transform, false);
                _mesh = BuildMesh();
                surface.GetComponent<MeshFilter>().sharedMesh = _mesh;
                _renderer = surface.GetComponent<MeshRenderer>();
                _renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                _renderer.receiveShadows = false;
                _properties = new MaterialPropertyBlock();
            }

            _renderer.sharedMaterial = material;
            _properties.SetFloat(CardMode, 1f);
            _properties.SetFloat(CardIndex, Mathf.Clamp(index, 0, 4));
            SetFocus(new Vector2(0.5f, 0.5f), 0f);
        }

        public void SetFocus(Vector2 uv, float amount)
        {
            amount = Mathf.Clamp01(amount);
            uv.x = Mathf.Clamp01(uv.x);
            uv.y = Mathf.Clamp01(uv.y);
            Vector2 tilt = (uv - new Vector2(0.5f, 0.5f)) * amount;
            _renderer.transform.localRotation = Quaternion.Euler(-36f * tilt.y, 40f * tilt.x, 0f);
            _properties.SetVector(Focus, new Vector4(uv.x, uv.y, amount, 0f));
            _renderer.SetPropertyBlock(_properties);
        }

        private static Mesh BuildMesh()
        {
            const int cornerSegments = 6;
            const int count = (cornerSegments + 1) * 4;
            const float halfWidth = 0.5f;
            const float halfHeight = 0.7f;
            const float radius = 0.047f;
            const float halfDepth = 0.008f;

            // 正面、背面和切边各自保留顶点，避免三角形内插时混用表面类型。
            var vertices = new Vector3[4 * count + 2];
            var uv = new Vector2[vertices.Length];
            var surfaceType = new Vector2[vertices.Length];
            var indices = new int[count * 12];
            int frontCenter = vertices.Length - 2;
            int backCenter = vertices.Length - 1;
            vertices[frontCenter] = new Vector3(0f, 0f, -halfDepth);
            vertices[backCenter] = new Vector3(0f, 0f, halfDepth);
            uv[frontCenter] = uv[backCenter] = new Vector2(0.5f, 0.5f);
            surfaceType[backCenter] = Vector2.right;

            for (int i = 0; i < count; i++)
            {
                int corner = i / (cornerSegments + 1);
                int step = i % (cornerSegments + 1);
                float angle = (corner + (float)step / cornerSegments) * Mathf.PI * 0.5f;
                float centerX = corner == 0 || corner == 3 ? halfWidth - radius : radius - halfWidth;
                float centerY = corner < 2 ? halfHeight - radius : radius - halfHeight;
                float x = centerX + radius * Mathf.Cos(angle);
                float y = centerY + radius * Mathf.Sin(angle);
                Vector2 localUv = new Vector2(x + halfWidth, (y + halfHeight) / (2f * halfHeight));

                vertices[i] = vertices[2 * count + i] = new Vector3(x, y, -halfDepth);
                vertices[count + i] = vertices[3 * count + i] = new Vector3(x, y, halfDepth);
                uv[i] = uv[count + i] = uv[2 * count + i] = uv[3 * count + i] = localUv;
                surfaceType[count + i] = Vector2.right;
                surfaceType[2 * count + i] = surfaceType[3 * count + i] = new Vector2(2f, 0f);

                int next = (i + 1) % count;
                int offset = i * 12;
                indices[offset] = frontCenter;
                indices[offset + 1] = next;
                indices[offset + 2] = i;
                indices[offset + 3] = backCenter;
                indices[offset + 4] = count + i;
                indices[offset + 5] = count + next;
                indices[offset + 6] = 2 * count + i;
                indices[offset + 7] = 2 * count + next;
                indices[offset + 8] = 3 * count + next;
                indices[offset + 9] = 2 * count + i;
                indices[offset + 10] = 3 * count + next;
                indices[offset + 11] = 3 * count + i;
            }

            var mesh = new Mesh { name = "圆角镭射卡" };
            mesh.vertices = vertices;
            mesh.uv = uv;
            mesh.uv2 = surfaceType;
            mesh.triangles = indices;
            mesh.RecalculateBounds();
            mesh.UploadMeshData(true);
            return mesh;
        }

        private void OnDestroy()
        {
            if (_mesh != null)
            {
                Destroy(_mesh);
            }
        }
    }
}
