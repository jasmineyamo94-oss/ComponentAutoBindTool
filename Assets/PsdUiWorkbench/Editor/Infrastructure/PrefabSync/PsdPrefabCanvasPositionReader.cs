using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace PsdUiWorkbench.Infrastructure
{
    // 只读几何：只为需要官方布局计算的比较创建隔离副本，不实例化 Prefab 或执行项目脚本。
    internal static class PsdPrefabCanvasPositionReader
    {
        internal static Dictionary<Transform, Vector2> Read(RectTransform root, Vector2 canvas,
            IEnumerable<Transform> targets)
        {
            var wanted = targets.OfType<RectTransform>().Distinct().ToArray();
            var result = new Dictionary<Transform, Vector2>();
            if (root == null || (root.rect.size - canvas).sqrMagnitude > 0.000001f) return result;
            var useLayout = new List<RectTransform>();
            foreach (var target in wanted)
            {
                if (!TryPath(target, root, out bool layout)) continue;
                if (layout) useLayout.Add(target);
                else if (PsdPrefabContentScope.TryCanvasRect(target, root, canvas, out var rect)) result[target] = rect.center;
            }
            if (useLayout.Count == 0) return result;

            var scene = EditorSceneManager.NewPreviewScene();
            try
            {
                var copies = new Dictionary<RectTransform, RectTransform>();
                var order = new List<RectTransform>();
                var controllers = new List<RectTransform>();
                var scrolls = new List<ScrollRect>();
                RectTransform Copy(RectTransform original, RectTransform parent)
                {
                    var go = new GameObject(original.name, typeof(RectTransform));
                    go.SetActive(false);
                    SceneManager.MoveGameObjectToScene(go, scene);
                    var rect = (RectTransform)go.transform;
                    rect.SetParent(parent, false);
                    rect.anchorMin = original.anchorMin;
                    rect.anchorMax = original.anchorMax;
                    rect.pivot = original.pivot;
                    rect.sizeDelta = parent == null ? canvas : original.sizeDelta;
                    rect.anchoredPosition3D = parent == null ? Vector3.zero : original.anchoredPosition3D;
                    rect.localScale = parent == null ? Vector3.one : original.localScale;
                    rect.localRotation = parent == null ? Quaternion.identity : original.localRotation;
                    copies.Add(original, rect);
                    order.Add(original);
                    foreach (Transform child in original)
                        if (child is RectTransform childRect) Copy(childRect, rect);
                    if (parent != null) go.SetActive(original.gameObject.activeSelf);
                    return rect;
                }

                var replica = Copy(root, null);
                foreach (var original in order)
                {
                    var replicaRect = copies[original];
                    foreach (var component in original.GetComponents<Behaviour>())
                    {
                        if (component == null || !component.enabled) continue;
                        if (component is ScrollRect scroll && scroll.GetType() == typeof(ScrollRect))
                        {
                            if (!ValidScroll(scroll)) continue;
                            var copy = replicaRect.gameObject.AddComponent<ScrollRect>();
                            copy.viewport = copies[scroll.viewport];
                            copy.content = copies[scroll.content];
                            copy.horizontal = scroll.horizontal;
                            copy.vertical = scroll.vertical;
                            copy.movementType = scroll.movementType;
                            copy.horizontalScrollbarVisibility = scroll.horizontalScrollbarVisibility;
                            copy.verticalScrollbarVisibility = scroll.verticalScrollbarVisibility;
                            copy.horizontalScrollbarSpacing = scroll.horizontalScrollbarSpacing;
                            copy.verticalScrollbarSpacing = scroll.verticalScrollbarSpacing;
                            copy.horizontalScrollbar = CopyBar(scroll.horizontalScrollbar);
                            copy.verticalScrollbar = CopyBar(scroll.verticalScrollbar);
                            scrolls.Add(copy);
                            controllers.Add(replicaRect);
                        }
                        else if (StandardLayout(component))
                        {
                            var copy = replicaRect.gameObject.AddComponent(component.GetType());
                            EditorUtility.CopySerialized(component, copy);
                            if (component is ILayoutController) controllers.Add(replicaRect);
                        }
                    }
                }
                Scrollbar CopyBar(Scrollbar original)
                {
                    if (original == null || original.transform is not RectTransform rect || !copies.TryGetValue(rect, out var copy)) return null;
                    return copy.GetComponent<Scrollbar>() ?? copy.gameObject.AddComponent<Scrollbar>();
                }

                // 调用 Unity 的布局实现，只使用保存的初始值，不模拟滚动、用户手势或播放帧。
                replica.gameObject.SetActive(true);
                foreach (var controller in controllers.Distinct())
                    if (controller.gameObject.activeInHierarchy) LayoutRebuilder.ForceRebuildLayoutImmediate(controller);
                foreach (var scroll in scrolls)
                    if (scroll.isActiveAndEnabled) scroll.Rebuild(CanvasUpdate.PostLayout);
                foreach (var target in useLayout)
                    if (copies.TryGetValue(target, out var copy) && copy.gameObject.activeInHierarchy &&
                        PsdPrefabContentScope.TryCanvasRect(copy, replica, canvas, out var rect)) result[target] = rect.center;
            }
            finally { EditorSceneManager.ClosePreviewScene(scene); }
            return result;
        }

        private static bool ValidScroll(ScrollRect scroll) => scroll.viewport != null && scroll.content != null &&
            scroll.viewport.parent == scroll.transform && scroll.content.parent == scroll.viewport &&
            (scroll.horizontalScrollbar == null || scroll.horizontalScrollbar.transform.IsChildOf(scroll.transform)) &&
            (scroll.verticalScrollbar == null || scroll.verticalScrollbar.transform.IsChildOf(scroll.transform));

        private static bool StandardLayout(Behaviour behaviour)
        {
            var type = behaviour.GetType();
            return type == typeof(HorizontalLayoutGroup) || type == typeof(VerticalLayoutGroup) || type == typeof(GridLayoutGroup) ||
                type == typeof(LayoutElement) || type == typeof(ContentSizeFitter) || type == typeof(AspectRatioFitter);
        }

        private static bool TryPath(RectTransform target, RectTransform root, out bool layout)
        {
            layout = false;
            for (Transform cursor = target; cursor != null; cursor = cursor.parent)
            {
                if (cursor is not RectTransform || cursor != root && PrefabUtility.IsPartOfPrefabInstance(cursor.gameObject)) return false;
                foreach (var component in cursor.GetComponents<Component>())
                {
                    if (component == null) return false;
                    if (component is not Behaviour behaviour || !behaviour.enabled) continue;
                    if (behaviour is Animator || behaviour is Animation) return false;
                    if (behaviour is ScrollRect scroll && scroll.GetType() == typeof(ScrollRect))
                    {
                        if (cursor == target) continue; // ScrollRect 只驱动下面的视口、内容和滚动条。
                        if (!ValidScroll(scroll) || !target.IsChildOf(scroll.content)) return false;
                        layout = true;
                    }
                    else if (behaviour is ILayoutController)
                    {
                        if (!StandardLayout(behaviour)) return false;
                        // 如果尺寸依赖其他节点的自定义/图形输入，不能在未复制该输入时制造可比较的位置。
                        if (behaviour is HorizontalOrVerticalLayoutGroup group && (group.childControlWidth || group.childControlHeight) &&
                            DrivenChildrenHaveUncopiedInputs(group)) return false;
                        if (behaviour is ContentSizeFitter && cursor.GetComponents<Component>().Any(other =>
                            other is ILayoutElement && other is Behaviour input && input.enabled && !StandardLayout(input))) return false;
                        layout = true;
                    }
                }
                if (cursor == root) return true;
            }
            return false;
        }

        private static bool DrivenChildrenHaveUncopiedInputs(HorizontalOrVerticalLayoutGroup group)
        {
            foreach (Transform child in group.transform)
                if (child.gameObject.activeSelf && child.GetComponents<Component>().Any(component => component == null ||
                    component is ILayoutElement && component is Behaviour behaviour && behaviour.enabled && !StandardLayout(behaviour)))
                    return true;
            return false;
        }
    }
}
