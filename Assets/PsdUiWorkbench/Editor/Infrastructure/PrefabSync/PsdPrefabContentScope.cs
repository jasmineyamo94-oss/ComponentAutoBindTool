using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    // 这里只验证调用方已经确认的内容容器，不通过名称或当前几何猜测身份。
    internal static class PsdPrefabContentScope
    {
        private const float GeometryTolerance = 0.001f;

        // 不要求激活，也不要求仍使用导出时的名称、锚点、位置或尺寸。
        internal static RectTransform Find(Transform root, Transform candidate)
        {
            if (root == null || candidate == null || candidate == root ||
                !(candidate is RectTransform rect) || candidate.parent != root)
                return null;

            int matches = 0;
            for (int i = 0; i < root.childCount; i++)
                if (root.GetChild(i) == candidate) matches++;
            return matches == 1 ? rect : null;
        }

        // 此门禁只授权读取几何，不授权改写容器或将其重新认作规范的导出容器。
        internal static bool IsSafeContainer(Transform target, Transform root)
        {
            var rect = Find(root, target);
            if (rect == null || !(root is RectTransform) ||
                PrefabUtility.IsPartOfPrefabInstance(rect.gameObject) || rect.drivenByObject != null ||
                !rect.localRotation.Equals(Quaternion.identity) || !rect.localScale.Equals(Vector3.one) ||
                rect.localPosition.z != 0 || !Finite(rect.localPosition))
                return false;

            int groups = 0;
            foreach (var component in rect.GetComponents<Component>())
            {
                // 丢失脚本也不能视作安全组件；CanvasGroup 仅影响显示，不控制布局。
                if (component == null) return false;
                if (component == rect) continue;
                if (component is CanvasGroup && ++groups == 1) continue;
                return false;
            }

            // 父级布局会驱动此直属子级；即便尚未刷新 drivenByObject 也不能放行。
            foreach (var component in root.GetComponents<Component>())
            {
                if (component == null) return false;
                if (component is UnityEngine.UI.ILayoutController && component is Behaviour behaviour && behaviour.enabled)
                    return false;
            }
            return true;
        }

        // 根的实际矩形必须已经可靠；不强刷 Canvas，不改 sizeDelta，也不读取 CanvasScaler 代替实际尺寸。
        // 这是独立的几何读取器，容器身份与组件门禁仍由调用方通过前两个方法检查。
        internal static bool TryCanvasRect(Transform target, Transform coordinateRoot, Vector2 referenceSize, out Rect value)
        {
            value = default;
            if (!(target is RectTransform rect) || !(coordinateRoot is RectTransform root) ||
                !target.IsChildOf(coordinateRoot) || !Finite(referenceSize) ||
                referenceSize.x <= 0 || referenceSize.y <= 0)
                return false;

            Rect rootBounds = root.rect;
            if (!Finite(rootBounds.position) || !Finite(rootBounds.size) ||
                !Near(rootBounds.width, referenceSize.x) || !Near(rootBounds.height, referenceSize.y))
                return false;

            // 不可逆根变换无法提供有效坐标；必须拒绝，而不是使用退化的逆矩阵制造结果。
            float determinant = root.localToWorldMatrix.determinant;
            if (!Finite(determinant) || determinant == 0) return false;

            var corners = new Vector3[4];
            rect.GetWorldCorners(corners);
            Vector2 center = rootBounds.center;
            for (int i = 0; i < corners.Length; i++)
            {
                if (!Finite(corners[i])) return false;
                Vector3 local = root.InverseTransformPoint(corners[i]);
                if (!Finite(local) || !Near(local.z, 0)) return false;
                corners[i] = new Vector3(local.x - center.x, local.y - center.y, 0);
                if (!Finite(corners[i])) return false;
            }

            // GetWorldCorners 顺序为左下、左上、右上、右下。不能把旋转或反射后的包围盒冒充原矩形。
            if (!Near(corners[0].x, corners[1].x) || !Near(corners[1].y, corners[2].y) ||
                !Near(corners[2].x, corners[3].x) || !Near(corners[3].y, corners[0].y))
                return false;

            float width = corners[3].x - corners[0].x;
            float height = corners[1].y - corners[0].y;
            if (!Finite(width) || !Finite(height) || width <= 0 || height <= 0) return false;

            value = new Rect(corners[0].x, corners[0].y, width, height);
            return true;
        }

        // 假设已识别的 Content 恢复为整张参考画布，仅演算其后代；不把 Content 当前尺寸变化重复归给孩子。
        // 子级仍使用各自当前参数，因此孩子自己的 anchoredPosition 改动不会被此假设掩盖。
        internal static bool TryCenterWithFullCanvasContent(Transform target, RectTransform content,
            Vector2 referenceSize, out Vector2 center)
        {
            center = Vector2.zero;
            if (target == null || content == null || !Finite(referenceSize) ||
                referenceSize.x <= 0 || referenceSize.y <= 0 ||
                !IsSafeContainer(content, content.parent))
                return false;

            var path = new Stack<RectTransform>();
            for (var cursor = target; cursor != content; cursor = cursor.parent)
            {
                if (!(cursor is RectTransform rect) || !CanProjectChild(rect)) return false;
                path.Push(rect);
            }

            var projected = new Rect(-referenceSize * 0.5f, referenceSize);
            while (path.Count > 0)
            {
                var rect = path.Pop();
                Vector2 span = rect.anchorMax - rect.anchorMin;
                Vector2 size = Vector2.Scale(projected.size, span) + rect.sizeDelta;
                Vector2 anchor = rect.anchorMin + Vector2.Scale(span, rect.pivot);
                Vector2 pivot = projected.position + Vector2.Scale(projected.size, anchor) + rect.anchoredPosition;
                Vector2 minimum = pivot - Vector2.Scale(size, rect.pivot);
                if (!Finite(size) || size.x < 0 || size.y < 0 || !Finite(pivot) || !Finite(minimum))
                    return false;
                projected = new Rect(minimum, size);
            }

            if (!Finite(projected.center)) return false;
            center = projected.center;
            return true;
        }

        private static bool CanProjectChild(RectTransform rect)
        {
            if (rect.drivenByObject != null || PrefabUtility.IsPartOfPrefabInstance(rect.gameObject) ||
                !rect.localRotation.Equals(Quaternion.identity) || !rect.localScale.Equals(Vector3.one) ||
                rect.localPosition.z != 0 || !Finite(rect.localPosition) ||
                !Finite(rect.anchorMin) || !Finite(rect.anchorMax) || !Finite(rect.pivot) ||
                !Finite(rect.sizeDelta) || !Finite(rect.anchoredPosition))
                return false;

            // Image、TMP、Button 等不控制自身矩形的组件不受影响；缺失脚本和自布局控制器不能可靠推演。
            foreach (var component in rect.GetComponents<Component>())
                if (component == null || component is UnityEngine.UI.ILayoutSelfController) return false;

            if (rect.parent == null) return false;
            foreach (var component in rect.parent.GetComponents<Component>())
            {
                if (component == null) return false;
                if (component is UnityEngine.UI.ILayoutController &&
                    !(component is UnityEngine.UI.ILayoutSelfController) &&
                    component is Behaviour behaviour && behaviour.enabled)
                    return false;
            }
            return true;
        }

        private static bool Near(float left, float right)
            => Finite(left) && Finite(right) && Mathf.Abs(left - right) <= GeometryTolerance;

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
        private static bool Finite(Vector2 value) => Finite(value.x) && Finite(value.y);
        private static bool Finite(Vector3 value) => Finite(value.x) && Finite(value.y) && Finite(value.z);
    }
}
