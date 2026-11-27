using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PsdUiWorkbench.Infrastructure
{
    // 只装配本次导出的隔离视觉树，不读取或迁移历史 Prefab。
    internal static class PsdScrollListTemplate
    {
        internal static void Assemble(PsdPrefabPlan plan, IReadOnlyDictionary<int, RectTransform> transforms)
        {
            foreach (var node in plan.Nodes.Where(node => node.IsScrollList))
                Assemble(transforms[node.Id]);
        }

        private static void Assemble(RectTransform root)
        {
            if (!EditorSceneManager.IsPreviewScene(root.gameObject.scene) || root.gameObject.activeInHierarchy)
                throw new InvalidOperationException("滚动列表只能装配到未激活的导出预览场景。");
            var children = Enumerable.Range(0, root.childCount).Select(root.GetChild).ToArray();
            Vector2 size = root.sizeDelta;
            var previousFactory = UnityEngine.UI.DefaultControls.factory;
            using var factory = new ExportFactory(root);
            try
            {
                // 由官方工厂直接使用原分组作为根，不复制组件或业务子树。
                UnityEngine.UI.DefaultControls.factory = factory;
                UnityEngine.UI.DefaultControls.CreateScrollView(new UnityEngine.UI.DefaultControls.Resources
                {
                    standard = Builtin("UISprite"),
                    background = Builtin("Background"),
                    mask = Builtin("UIMask")
                });
            }
            finally
            {
                UnityEngine.UI.DefaultControls.factory = previousFactory;
                root.sizeDelta = size;
            }
            var scroll = root.GetComponent<UnityEngine.UI.ScrollRect>();
            // 官方 AutoHideAndExpandViewport 会在首次布局缩小 viewport；先完成其布局再补偿子节点坐标。
            // 不激活 Canvas，不触发屏幕分辨率驱动，也不手算滚动条占位。
            scroll.SetLayoutHorizontal();
            scroll.SetLayoutVertical();
            scroll.Rebuild(UnityEngine.UI.CanvasUpdate.PostLayout);
            foreach (var child in children)
            {
                Vector3 position = child.position;
                child.SetParent(scroll.content, true);
                // 固定到 content 左上角，首次运行时自动隐藏滚动条也不会横移原始业务子树。
                var rect = (RectTransform)child;
                rect.anchorMin = rect.anchorMax = Vector2.up;
                rect.position = position;
            }
            factory.Complete();
        }

        private static Sprite Builtin(string name)
        {
            var sprite = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/" + name + ".psd");
            if (sprite == null) throw new InvalidOperationException("缺少官方 uGUI 内置 Sprite：" + name);
            return sprite;
        }

        private sealed class ExportFactory : UnityEngine.UI.DefaultControls.IFactoryControls, IDisposable
        {
            private readonly RectTransform _root;
            private readonly List<GameObject> _created = new List<GameObject>();
            private bool _rootUsed;
            private bool _complete;

            internal ExportFactory(RectTransform root) => _root = root;

            public GameObject CreateGameObject(string name, params Type[] components)
            {
                GameObject go;
                if (!_rootUsed)
                {
                    _rootUsed = true;
                    go = _root.gameObject;
                }
                else
                {
                    // 先隔离空对象再添加会执行 OnEnable 的 UI 组件；失败时也清理尚未挂接的对象。
                    go = new GameObject(name, typeof(RectTransform));
                    _created.Add(go);
                    go.SetActive(false);
                    SceneManager.MoveGameObjectToScene(go, _root.gameObject.scene);
                    go.transform.SetParent(_root, false);
                }
                foreach (var component in components)
                    if (go.GetComponent(component) == null) go.AddComponent(component);
                if (go != _root.gameObject) go.SetActive(true);
                return go;
            }

            internal void Complete() => _complete = true;

            public void Dispose()
            {
                if (_complete) return;
                foreach (var go in _created)
                    if (go != null) UnityEngine.Object.DestroyImmediate(go);
            }
        }
    }
}
