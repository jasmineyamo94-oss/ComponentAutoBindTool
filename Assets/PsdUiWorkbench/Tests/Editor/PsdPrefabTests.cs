using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdPrefabTests
    {
        private static PsdNode Layer(int id, int? parent, PixelRect bounds, int order, bool group = false, bool flatten = false, bool imported = true)
            => new PsdNode(id, parent, "同名", group, imported, true, flatten, group && !flatten ? "" : "sprite" + id, bounds, order);
        private static PsdDocumentSnapshot Document(params PsdNode[] nodes) => new PsdDocumentSnapshot("asset", 100, 200, nodes);
        [Test]
        public void PlannerKeepsBoundsAndOwnActivationAcrossHiddenAncestors()
        {
            var document = Document(Layer(1, null, default, 0, group: true),
                Layer(2, 1, default, 1, group: true), Layer(3, 2, new PixelRect(10, 20, 11, 9), 2),
                Layer(4, 1, new PixelRect(40, 50, 20, 20), 3), Layer(5, null, default, 4, imported: false));
            var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(false, new[] {1, 4, 999}));
            var byId = plan.Nodes.ToDictionary(n => n.Id);
            Assert.That(plan.ContentActive, Is.False);
            Assert.That(byId[1].ActiveSelf, Is.False);
            Assert.That(byId[2].ActiveSelf, Is.True);
            Assert.That(byId[3].ActiveSelf, Is.True);
            Assert.That(byId[4].ActiveSelf, Is.False);
            Assert.That(byId[1].Bounds.Width, Is.EqualTo(50));
            Assert.That(byId[1].LocalX, Is.EqualTo(-15));
            Assert.That(byId[1].LocalY, Is.EqualTo(55));
            Assert.That(byId[3].Bounds.Width, Is.EqualTo(11));
            Assert.That(plan.Nodes.Where(n => n.IsImage).Select(n => n.Id), Is.EqualTo(new[] {4, 3}));
            Assert.That(plan.Skipped.Single().Id, Is.EqualTo(5));
            var visible = PsdPrefabPlanner.Build(document, new PsdVisibilityState());
            Assert.That(visible.Nodes.Select(n => n.Bounds), Is.EqualTo(plan.Nodes.Select(n => n.Bounds)));
        }
        [Test]
        public void PlannerHandlesHalfPixelsAndMergedGroupsWithoutDuplicateChildren()
        {
            var document = Document(Layer(1, null, new PixelRect(10, 20, 11, 9), 0, group: true, flatten: true),
                Layer(2, 1, new PixelRect(10, 20, 1, 1), 1));
            var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState());
            Assert.That(plan.Nodes.Count, Is.EqualTo(1));
            Assert.That(plan.Nodes[0].LocalX, Is.EqualTo(-34.5f));
            Assert.That(plan.Nodes[0].LocalY, Is.EqualTo(75.5f));
            Assert.That(plan.Skipped.Single().Reason, Does.Contain("合并"));
            Assert.Throws<InvalidOperationException>(() => PsdPrefabPlanner.Build(Document(Layer(3, null, default, 0, imported: false)), new PsdVisibilityState()));
        }
        [Test]
        public void PlannerRejectsHierarchyThatWouldChangeDrawOrder()
        {
            var document = Document(Layer(1, null, default, 0, group: true), Layer(2, null, new PixelRect(0, 0, 1, 1), 1),
                Layer(3, 1, new PixelRect(0, 0, 1, 1), 2));
            Assert.Throws<InvalidOperationException>(() => PsdPrefabPlanner.Build(document, new PsdVisibilityState()));
        }
        [Test]
        public void CanvasProjectionPreservesSameNamedNativeGroupAndLayerGeometry()
        {
            var document = Document(
                new PsdNode(-1, null, "Content", true, true, true, false, null, default, 0),
                Layer(1, -1, new PixelRect(10, 20, 20, 30), 1),
                new PsdNode(20, null, "Content", true, true, true, false, null, default, 2),
                Layer(21, 20, new PixelRect(80, 160, 10, 10), 3));
            var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState());
            var projected = PsdCanvasContentProjection.ForExport(plan, -1);
            Assert.That(document.Find(1).ParentId, Is.EqualTo(-1));
            Assert.That(projected.Nodes.Select(node => node.Id), Is.EqualTo(new[] { 20, 21, 1 }));
            Assert.That(projected.Nodes.Single(node => node.Id == 21).ParentId, Is.EqualTo(20));
            var lifted = projected.Nodes.Single(node => node.Id == 1);
            Assert.That(lifted.ParentId, Is.Null);
            Assert.That(lifted.LocalX, Is.EqualTo(-30));
            Assert.That(lifted.LocalY, Is.EqualTo(65));
            var differentlyHidden = PsdPrefabPlanner.Build(document, new PsdVisibilityState(true, new[] { -1 }));
            Assert.Throws<InvalidOperationException>(() => PsdCanvasContentProjection.ForExport(differentlyHidden, -1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ImagePlaceholderKeepsProjectedLayoutWithoutResolvingOrWritingImage(bool png)
        {
            string folder = "Assets/PsdUiWorkbench/Tests/Placeholder_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            string guid = Guid.NewGuid().ToString("N");
            string settingsPath = PsdVisibilityRepository.GetConfigPath(guid);
            try
            {
                using (var save = new PsdVisibilityRepository())
                    save.SaveExport(guid, new PsdExportState(imagePlaceholderLayerIds: new[] { 7 }));
                var document = new PsdDocumentSnapshot(guid, 100, 200, new[]
                {
                    new PsdNode(-1, null, "Content", true, true, true, false, null, default, 0),
                    new PsdNode(7, -1, "Img_DynamicIcon", false, true, true, false, "sprite7", new PixelRect(10, 20, 20, 30), 1)
                });
                using var load = new PsdVisibilityRepository();
                var plan = PsdCanvasContentProjection.ForExport(
                    PsdPrefabPlanner.Build(document, new PsdVisibilityState(), load.LoadExport(guid)), -1);
                var options = new PsdImageExportOptions { UsePng = png, ImageRoot = folder + "/Images", CommonRoot = folder + "/Images/Common" };
                var result = PsdPrefabExporter.Export(plan, folder + "/View.prefab", _ =>
                    throw new InvalidOperationException("占位节点不应解析 Sprite。"), options);
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath);
                var image = prefab.GetComponentsInChildren<UnityEngine.UI.Image>(true).Single();
                Assert.That(image.name, Is.EqualTo("Img_DynamicIcon"));
                Assert.That(image.transform.parent.name, Is.EqualTo("Content"));
                Assert.That(image.gameObject.activeSelf, Is.True);
                Assert.That(image.enabled, Is.False);
                Assert.That(image.sprite, Is.Null);
                Assert.That(image.color, Is.EqualTo(Color.white));
                Assert.That(image.raycastTarget, Is.False);
                Assert.That(image.rectTransform.sizeDelta, Is.EqualTo(new Vector2(20, 30)));
                Assert.That(image.rectTransform.anchoredPosition, Is.EqualTo(new Vector2(-30, 65)));
                Assert.That(Directory.Exists(options.ImageRoot), Is.False);
            }
            finally
            {
                var config = AssetDatabase.LoadMainAssetAtPath(settingsPath);
                if (config != null) Undo.ClearUndo(config);
                AssetDatabase.DeleteAsset(settingsPath);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        public void ScrollListExportReadbackMatchesOfficialTemplateAndKeepsBusinessTree(bool nested, bool hidden)
        {
            string folder = "Assets/PsdUiWorkbench/Tests/ScrollList_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            var referenceScene = EditorSceneManager.NewPreviewScene();
            GameObject root = null;
            var previousFactory = UnityEngine.UI.DefaultControls.factory;
            var activeScene = SceneManager.GetActiveScene();
            var previousRoots = activeScene.GetRootGameObjects();
            bool dirty = activeScene.isDirty;
            try
            {
                var document = ScrollListDocument();
                var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(true, hidden ? new[] { 10, 13 } : null),
                    new PsdExportState(scrollListLayerIds: nested ? new[] { 10, 11 } : new[] { 10 }));
                var sprite = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/UISprite.psd");
                var result = PsdPrefabExporter.Export(plan, folder + "/View.prefab", _ => sprite);
                Assert.That(UnityEngine.UI.DefaultControls.factory, Is.SameAs(previousFactory));
                Assert.That(activeScene.GetRootGameObjects(), Is.EquivalentTo(previousRoots));
                Assert.That(activeScene.isDirty, Is.EqualTo(dirty));
                root = PrefabUtility.LoadPrefabContents(result.AssetPath);
                var transforms = plan.Nodes.ToDictionary(node => node.Id,
                    node => root.GetComponentsInChildren<RectTransform>(true).Single(rect => rect.name == node.Name));
                foreach (var node in plan.Nodes)
                    Assert.That(transforms[node.Id].gameObject.activeSelf, Is.EqualTo(node.ActiveSelf), node.Name);
                // 先核对落盘激活状态，再让隐藏组第一次显示。Handle 锚点由 Scrollbar.OnEnable 驱动，不是未激活 Prefab 的存储契约。
                PrepareScrollListReadback(root, plan, showScrollLists: true);
                foreach (var node in plan.Nodes)
                {
                    var rect = transforms[node.Id];
                    AssertScrollListPosition(root.transform, rect, node.Bounds, plan.Width, plan.Height);
                    Transform parent = node.ParentId.HasValue ? transforms[node.ParentId.Value] : root.transform.GetChild(0);
                    if (node.ParentId.HasValue && plan.Nodes.Single(parentNode => parentNode.Id == node.ParentId.Value).IsScrollList)
                        parent = parent.GetComponent<UnityEngine.UI.ScrollRect>().content;
                    Assert.That(rect.parent, Is.EqualTo(parent), node.Name);
                    Assert.That(rect.GetSiblingIndex(), Is.EqualTo(node.SiblingIndex), node.Name);
                    if (node.IsScrollList)
                    {
                        var scroll = rect.GetComponent<UnityEngine.UI.ScrollRect>();
                        var reference = CreateScrollListReference(referenceScene, rect.sizeDelta);
                        AssertScrollListTemplate(scroll, reference.GetComponent<UnityEngine.UI.ScrollRect>());
                        Assert.That(scroll.content.Cast<Transform>().Select(child => child.name),
                            Is.EqualTo(plan.Nodes.Where(child => child.ParentId == node.Id).Select(child => child.Name)));
                    }
                }
                Assert.That(root.GetComponentsInChildren<UnityEngine.UI.ScrollRect>(true).Length, Is.EqualTo(nested ? 2 : 1));
                Assert.That(root.GetComponentsInChildren<UnityEngine.UI.LayoutGroup>(true), Is.Empty);
                Assert.That(root.GetComponentsInChildren<UnityEngine.UI.ContentSizeFitter>(true), Is.Empty);
                Assert.That(root.GetComponentsInChildren<UnityEngine.EventSystems.EventSystem>(true), Is.Empty);
                Assert.That(root.GetComponentsInChildren<UnityEngine.UI.Image>(true).Count(image => image.sprite == sprite),
                    Is.EqualTo(plan.ImageCount + (nested ? 4 : 2)), "只有业务图片及官方滚动条 Handle 使用 UISprite，不能复制业务节点。");
            }
            finally
            {
                if (root != null) PrefabUtility.UnloadPrefabContents(root);
                EditorSceneManager.ClosePreviewScene(referenceScene);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void ScrollListAssemblesBeforeNestedPrefabReuseWithoutDuplicatingBusinessChildren()
        {
            string folder = "Assets/PsdUiWorkbench/Tests/ScrollListReuse_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            GameObject root = null;
            try
            {
                var document = ScrollListDocument();
                var reuse = new PsdPrefabReuseState(new[] { new PsdPrefabReuseSource(11, 1, "BusinessPart") }, nextKey: 2);
                var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(),
                    new PsdExportState(scrollListLayerIds: new[] { 10 }), prefabReuse: reuse);
                var sprite = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/UISprite.psd");
                var result = PsdPrefabExporter.Export(plan, folder + "/View.prefab", _ => sprite);
                root = PrefabUtility.LoadPrefabContents(result.AssetPath);
                PrepareScrollListReadback(root, plan);
                var scroll = root.GetComponentInChildren<UnityEngine.UI.ScrollRect>(true);
                var nested = scroll.content.Find("BusinessGroup");
                Assert.That(nested, Is.Not.Null);
                Assert.That(PrefabUtility.IsPartOfPrefabInstance(nested.gameObject), Is.True);
                Assert.That(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(nested.gameObject),
                    Is.EqualTo(folder + "/View Parts/BusinessPart.prefab"));
                Assert.That(nested.childCount, Is.EqualTo(1));
                Assert.That(scroll.content.childCount, Is.EqualTo(2));
                foreach (var node in plan.Nodes)
                {
                    var rect = root.GetComponentsInChildren<RectTransform>(true).Single(candidate => candidate.name == node.Name);
                    AssertScrollListPosition(root.transform, rect, node.Bounds, plan.Width, plan.Height);
                }
            }
            finally
            {
                if (root != null) PrefabUtility.UnloadPrefabContents(root);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void ScrollListExportFailureCleansPreviewObjectsAndRestoresOfficialFactory()
        {
            string folder = "Assets/PsdUiWorkbench/Tests/ScrollListFailure_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            int previews = EditorSceneManager.previewSceneCount;
            var factory = UnityEngine.UI.DefaultControls.factory;
            var scene = SceneManager.GetActiveScene();
            var roots = scene.GetRootGameObjects();
            bool dirty = scene.isDirty;
            try
            {
                var plan = PsdPrefabPlanner.Build(ScrollListDocument(), new PsdVisibilityState(),
                    new PsdExportState(scrollListLayerIds: new[] { 10 }));
                var sprite = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/UISprite.psd");
                Assert.Throws<IOException>(() => PsdPrefabExporter.ExportVisual(plan, folder + "/View.prefab", _ => sprite,
                    beforeComplete: () => throw new IOException("ScrollList fixture failure")));
                Assert.That(EditorSceneManager.previewSceneCount, Is.EqualTo(previews));
                Assert.That(UnityEngine.UI.DefaultControls.factory, Is.SameAs(factory));
                Assert.That(scene.GetRootGameObjects(), Is.EquivalentTo(roots));
                Assert.That(scene.isDirty, Is.EqualTo(dirty));
                Assert.That(File.Exists(folder + "/View.prefab"), Is.False);
                Assert.That(File.Exists(folder + "/View.prefab.meta"), Is.False);
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }

        internal static PsdDocumentSnapshot ScrollListDocument() => new PsdDocumentSnapshot("scroll-list", 640, 480, new[]
        {
            new PsdNode(10, null, "OriginalList", true, true, true, false, null, default, 0),
            new PsdNode(11, 10, "BusinessGroup", true, true, true, false, null, default, 1),
            new PsdNode(12, 11, "BusinessLabel", false, true, true, false, "label", new PixelRect(100.5f, 90.5f, 80, 40), 2),
            new PsdNode(13, 10, "BusinessIcon", false, true, true, false, "icon", new PixelRect(220.5f, 160.5f, 60, 30), 3),
            new PsdNode(20, null, "Outside", false, true, true, false, "outside", new PixelRect(400, 300, 30, 20), 4)
        });

        internal static void PrepareScrollListReadback(GameObject root, PsdPrefabPlan plan, bool showScrollLists = false)
        {
            root.SetActive(false);
            root.GetComponent<Canvas>().enabled = false;
            root.GetComponent<UnityEngine.UI.CanvasScaler>().enabled = false;
            var rect = (RectTransform)root.transform;
            rect.localScale = Vector3.one;
            rect.sizeDelta = new Vector2(plan.Width, plan.Height);
            var lists = root.GetComponentsInChildren<UnityEngine.UI.ScrollRect>(true);
            if (showScrollLists) foreach (var list in lists) list.gameObject.SetActive(true);
            root.SetActive(true);
            foreach (var scroll in lists)
            {
                scroll.SetLayoutHorizontal();
                scroll.SetLayoutVertical();
                scroll.Rebuild(UnityEngine.UI.CanvasUpdate.PostLayout);
            }
        }

        internal static void AssertScrollListPosition(Transform root, RectTransform rect, PixelRect bounds, int width, int height)
        {
            var corners = new Vector3[4];
            rect.GetWorldCorners(corners);
            Vector3 topLeft = root.InverseTransformPoint(corners[1]);
            Vector3 bottomRight = root.InverseTransformPoint(corners[3]);
            Assert.That(topLeft.x + width / 2f, Is.EqualTo(bounds.X).Within(.01f), rect.name);
            Assert.That(height / 2f - topLeft.y, Is.EqualTo(bounds.Y).Within(.01f), rect.name);
            Assert.That(bottomRight.x - topLeft.x, Is.EqualTo(bounds.Width).Within(.01f), rect.name);
            Assert.That(topLeft.y - bottomRight.y, Is.EqualTo(bounds.Height).Within(.01f), rect.name);
        }

        internal static GameObject CreateScrollListReference(Scene scene, Vector2 size)
        {
            var host = new GameObject("Official ScrollList Reference", typeof(RectTransform));
            host.SetActive(false);
            SceneManager.MoveGameObjectToScene(host, scene);
            var previous = UnityEngine.UI.DefaultControls.factory;
            try
            {
                UnityEngine.UI.DefaultControls.factory = new ScrollListReferenceFactory(host.transform);
                var reference = UnityEngine.UI.DefaultControls.CreateScrollView(new UnityEngine.UI.DefaultControls.Resources
                {
                    standard = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/UISprite.psd"),
                    background = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/Background.psd"),
                    mask = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/UIMask.psd")
                });
                ((RectTransform)reference.transform).sizeDelta = size;
                host.SetActive(true);
                var scroll = reference.GetComponent<UnityEngine.UI.ScrollRect>();
                scroll.SetLayoutHorizontal();
                scroll.SetLayoutVertical();
                scroll.Rebuild(UnityEngine.UI.CanvasUpdate.PostLayout);
                return reference;
            }
            catch
            {
                UnityEngine.Object.DestroyImmediate(host);
                throw;
            }
            finally { UnityEngine.UI.DefaultControls.factory = previous; }
        }

        private sealed class ScrollListReferenceFactory : UnityEngine.UI.DefaultControls.IFactoryControls
        {
            private readonly Transform _host;
            internal ScrollListReferenceFactory(Transform host) => _host = host;
            public GameObject CreateGameObject(string name, params Type[] components)
            {
                var go = new GameObject(name, typeof(RectTransform));
                go.SetActive(false);
                SceneManager.MoveGameObjectToScene(go, _host.gameObject.scene);
                go.transform.SetParent(_host, false);
                foreach (var component in components)
                    if (go.GetComponent(component) == null) go.AddComponent(component);
                go.SetActive(true);
                return go;
            }
        }

        internal static void AssertScrollListTemplate(UnityEngine.UI.ScrollRect actual, UnityEngine.UI.ScrollRect expected)
        {
            Assert.That(actual, Is.Not.Null);
            Assert.That(actual.content.parent, Is.EqualTo(actual.viewport));
            Assert.That(actual.viewport.parent, Is.EqualTo(actual.transform));
            Assert.That(actual.transform.childCount, Is.EqualTo(3), "标记节点本身就是 Scroll View 根。");
            Assert.That(actual.content.sizeDelta.y, Is.EqualTo(300));
            Assert.That(actual.horizontal, Is.EqualTo(expected.horizontal));
            Assert.That(actual.vertical, Is.EqualTo(expected.vertical));
            Assert.That(actual.movementType, Is.EqualTo(expected.movementType));
            Assert.That(actual.elasticity, Is.EqualTo(expected.elasticity));
            Assert.That(actual.inertia, Is.EqualTo(expected.inertia));
            Assert.That(actual.decelerationRate, Is.EqualTo(expected.decelerationRate));
            Assert.That(actual.scrollSensitivity, Is.EqualTo(expected.scrollSensitivity));
            Assert.That(actual.horizontalScrollbarVisibility, Is.EqualTo(expected.horizontalScrollbarVisibility));
            Assert.That(actual.verticalScrollbarVisibility, Is.EqualTo(expected.verticalScrollbarVisibility));
            Assert.That(actual.horizontalScrollbarSpacing, Is.EqualTo(expected.horizontalScrollbarSpacing));
            Assert.That(actual.verticalScrollbarSpacing, Is.EqualTo(expected.verticalScrollbarSpacing));
            Assert.That(actual.horizontalScrollbar.direction, Is.EqualTo(expected.horizontalScrollbar.direction));
            Assert.That(actual.verticalScrollbar.direction, Is.EqualTo(expected.verticalScrollbar.direction));
            Assert.That(actual.viewport.GetComponent<UnityEngine.UI.Mask>().showMaskGraphic, Is.False);
            Assert.That(actual.GetComponentsInChildren<UnityEngine.UI.RectMask2D>(true), Is.Empty);
            foreach (var reference in expected.GetComponentsInChildren<RectTransform>(true))
            {
                string path = AnimationUtility.CalculateTransformPath(reference, expected.transform);
                var rect = path.Length == 0 ? (RectTransform)actual.transform : (RectTransform)actual.transform.Find(path);
                Assert.That(rect, Is.Not.Null, path);
                if (path.Length != 0)
                {
                    Assert.That(rect.anchorMin, Is.EqualTo(reference.anchorMin), path);
                    Assert.That(rect.anchorMax, Is.EqualTo(reference.anchorMax), path);
                    Assert.That(rect.pivot, Is.EqualTo(reference.pivot), path);
                    Assert.That(rect.sizeDelta, Is.EqualTo(reference.sizeDelta), path);
                    Assert.That(rect.anchoredPosition, Is.EqualTo(reference.anchoredPosition), path);
                }
                var image = rect.GetComponent<UnityEngine.UI.Image>();
                var referenceImage = reference.GetComponent<UnityEngine.UI.Image>();
                Assert.That(image != null, Is.EqualTo(referenceImage != null), path);
                if (image == null) continue;
                Assert.That(image.sprite, Is.EqualTo(referenceImage.sprite), path);
                Assert.That(image.sprite, Is.Not.Null, path);
                Assert.That(image.type, Is.EqualTo(referenceImage.type), path);
                Assert.That(image.color, Is.EqualTo(referenceImage.color), path);
                Assert.That(image.raycastTarget, Is.EqualTo(referenceImage.raycastTarget), path);
            }
        }

        private static string Hash(string path)
        {
            if (!File.Exists(path)) return "不存在";
            using var hash = SHA256.Create();
            using var stream = File.OpenRead(path);
            return Convert.ToBase64String(hash.ComputeHash(stream));
        }
        [Test]
        public void BothOfficialAndWorkbenchImportersCanExport()
        {
            string folder = "Assets/PsdUiWorkbench/Tests/PrefabModes_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            string path = folder + "/copy.psd";
            try
            {
                Assert.That(AssetDatabase.CopyAsset("Assets/Psd/战斗-主菜单界面.psd", path), Is.True);
                foreach (bool workbench in new[] {false, true})
                {
                    PsdImporterMigration.Switch(path, workbench);
                    var source = new UnityPsdDocumentSource();
                    var loaded = source.Load(AssetDatabase.AssetPathToGUID(path));
                    Assert.That(loaded.Document, Is.Not.Null, loaded.Diagnostic);
                    var plan = PsdPrefabPlanner.Build(loaded.Document, new PsdVisibilityState());
                    var result = PsdPrefabExporter.Export(plan, folder + "/mode.prefab", source.Resolve);
                    VerifyPrefab(result.AssetPath, plan, source);
                }
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }
        private static void VerifyPrefab(string path, PsdPrefabPlan plan, UnityPsdDocumentSource source)
        {
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            Assert.That(asset.transform.localScale, Is.EqualTo(Vector3.one));
            Assert.That(asset.activeSelf, Is.True);
            var root = PrefabUtility.LoadPrefabContents(path);
            try
            {
                Assert.That(root.GetComponent<Canvas>().renderMode, Is.EqualTo(RenderMode.ScreenSpaceOverlay));
                Assert.That(root.GetComponentsInChildren<Canvas>(true).Length, Is.EqualTo(1));
                Assert.That(root.GetComponent<UnityEngine.UI.GraphicRaycaster>(), Is.Not.Null);
                var scaler = root.GetComponent<UnityEngine.UI.CanvasScaler>();
                Assert.That(scaler.uiScaleMode, Is.EqualTo(UnityEngine.UI.CanvasScaler.ScaleMode.ScaleWithScreenSize));
                Assert.That(scaler.referenceResolution, Is.EqualTo(new Vector2(plan.Width, plan.Height)));
                Assert.That(scaler.matchWidthOrHeight, Is.EqualTo(0.5f));
                Assert.That(scaler.referencePixelsPerUnit, Is.EqualTo(100));
                var content = (RectTransform)root.transform.GetChild(0);
                Assert.That(content.name, Is.EqualTo("Content"));
                Assert.That(content.sizeDelta, Is.EqualTo(new Vector2(plan.Width, plan.Height)));
                Assert.That(content.gameObject.activeSelf, Is.EqualTo(plan.ContentActive));
                var rects = content.GetComponentsInChildren<RectTransform>(true).Skip(1).ToArray();
                Assert.That(rects.Length, Is.EqualTo(plan.Nodes.Count));
                var transforms = new Dictionary<int, RectTransform>();
                var corners = new Vector3[4];
                for (int i = 0; i < plan.Nodes.Count; i++)
                {
                    var node = plan.Nodes[i];
                    var rect = rects[i];
                    transforms.Add(node.Id, rect);
                    Assert.That(rect.name, Is.EqualTo(node.Name));
                    Assert.That(rect.parent, Is.EqualTo(node.ParentId.HasValue ? transforms[node.ParentId.Value] : content));
                    Assert.That(rect.GetSiblingIndex(), Is.EqualTo(node.SiblingIndex));
                    Assert.That(rect.anchorMin, Is.EqualTo(new Vector2(.5f, .5f)));
                    Assert.That(rect.anchorMax, Is.EqualTo(rect.anchorMin));
                    Assert.That(rect.pivot, Is.EqualTo(rect.anchorMin));
                    Assert.That(rect.localScale, Is.EqualTo(Vector3.one));
                    Assert.That(rect.localRotation, Is.EqualTo(Quaternion.identity));
                    Assert.That(rect.gameObject.activeSelf, Is.EqualTo(node.ActiveSelf));
                    rect.GetWorldCorners(corners);
                    Vector3 topLeft = content.InverseTransformPoint(corners[1]);
                    Vector3 bottomRight = content.InverseTransformPoint(corners[3]);
                    Assert.That(topLeft.x + plan.Width / 2f, Is.EqualTo(node.Bounds.X).Within(.01), "横坐标 ID " + node.Id);
                    Assert.That(plan.Height / 2f - topLeft.y, Is.EqualTo(node.Bounds.Y).Within(.01), "纵坐标 ID " + node.Id);
                    Assert.That(bottomRight.x - topLeft.x, Is.EqualTo(node.Bounds.Width).Within(.01));
                    Assert.That(topLeft.y - bottomRight.y, Is.EqualTo(node.Bounds.Height).Within(.01));
                    var image = rect.GetComponent<UnityEngine.UI.Image>();
                    Assert.That(image != null, Is.EqualTo(node.IsImage));
                    if (image == null) continue;
                    Assert.That(image.sprite, Is.EqualTo(source.Resolve(node.SpriteId)));
                    Assert.That(image.type, Is.EqualTo(UnityEngine.UI.Image.Type.Simple));
                    Assert.That(image.preserveAspect || image.useSpriteMesh || image.raycastTarget, Is.False);
                    Assert.That(image.color, Is.EqualTo(Color.white));
                }
                Assert.That(root.GetComponentsInChildren<UnityEngine.UI.Image>(true).Select(i => i.sprite),
                    Is.EqualTo(plan.Nodes.Where(n => n.IsImage).Select(n => source.Resolve(n.SpriteId))));
                Assert.That(root.GetComponentsInChildren<UnityEngine.UI.LayoutGroup>(true), Is.Empty);
                Assert.That(root.GetComponentsInChildren<UnityEngine.UI.Mask>(true), Is.Empty);
                Assert.That(root.GetComponentsInChildren<UnityEngine.EventSystems.EventSystem>(true), Is.Empty);
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
        }
        [UnityTest]
        public IEnumerator BattleExportPreservesLayoutVisibilityReferencesAndSourceAssets()
        {
            const string sourcePath = "Assets/Psd/战斗-主菜单界面.psd";
            string guid = AssetDatabase.AssetPathToGUID(sourcePath);
            var source = new UnityPsdDocumentSource();
            var loaded = source.Load(guid);
            Assert.That(loaded.Document, Is.Not.Null, loaded.Diagnostic);
            string folder = "Assets/PsdUiWorkbench/Tests/Prefab_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            var currentScene = SceneManager.GetActiveScene();
            bool dirty = currentScene.isDirty;
            int sceneCount = EditorSceneManager.previewSceneCount;
            int[] roots = currentScene.GetRootGameObjects().Select(g => g.GetInstanceID()).ToArray();
            string sourceHash = Hash(sourcePath), metaHash = Hash(sourcePath + ".meta");
            string configPath = PsdVisibilityRepository.GetConfigPath(guid);
            string configHash = Hash(configPath);
            string importerJson = EditorJsonUtility.ToJson(AssetImporter.GetAtPath(sourcePath));
            var originalOverride = AssetDatabase.GetImporterOverride(sourcePath);
            try
            {
                var plan = PsdPrefabPlanner.Build(loaded.Document, new PsdVisibilityState(true, new[] {1093, 1091}));
                var result = PsdPrefabExporter.Export(plan, folder + "/battle.prefab", source.Resolve);
                Assert.That(result.ImageCount, Is.EqualTo(loaded.Document.DrawNodes.Count));
                VerifyPrefab(result.AssetPath, plan, source);
                Assert.That(currentScene.isDirty, Is.EqualTo(dirty));
                Assert.That(currentScene.GetRootGameObjects().Select(g => g.GetInstanceID()), Is.EqualTo(roots));
                Assert.That(EditorSceneManager.previewSceneCount, Is.EqualTo(sceneCount));
                string prefabHash = Hash(result.AssetPath);
                var second = PsdPrefabExporter.Export(plan, result.AssetPath, source.Resolve);
                Assert.That(second.AssetPath, Is.Not.EqualTo(result.AssetPath));
                Assert.That(Hash(result.AssetPath), Is.EqualTo(prefabHash));
                Assert.Throws<InvalidOperationException>(() => PsdPrefabExporter.Export(plan, folder + "/missing.prefab", _ => null));
                Assert.That(File.Exists(folder + "/missing.prefab"), Is.False);
                Assert.Throws<ArgumentException>(() => PsdPrefabExporter.Export(plan, "../outside.prefab", source.Resolve));
                Assert.That(EditorSceneManager.previewSceneCount, Is.EqualTo(sceneCount));
                var off = PsdPrefabPlanner.Build(loaded.Document, new PsdVisibilityState(false, new[] {1093}));
                var offResult = PsdPrefabExporter.Export(off, folder + "/off.prefab", source.Resolve);
                VerifyPrefab(offResult.AssetPath, off, source);
                var prefabRoot = PrefabUtility.LoadPrefabContents(offResult.AssetPath);
                try
                {
                    var content = prefabRoot.transform.GetChild(0);
                    Assert.That(content.gameObject.activeSelf, Is.False);
                    content.gameObject.SetActive(true);
                    var all = content.GetComponentsInChildren<RectTransform>(true).Skip(1).ToArray();
                    var group = all[off.Nodes.ToList().FindIndex(n => n.Id == 1093)];
                    var text = all[off.Nodes.ToList().FindIndex(n => n.Id == 1091)];
                    Assert.That(group.gameObject.activeSelf, Is.False);
                    Assert.That(text.gameObject.activeSelf, Is.True);
                    Assert.That(text.gameObject.activeInHierarchy, Is.False);
                    group.gameObject.SetActive(true);
                    Assert.That(text.gameObject.activeInHierarchy, Is.True);
                }
                finally { PrefabUtility.UnloadPrefabContents(prefabRoot); }
                yield return null;
                Assert.That(Hash(sourcePath), Is.EqualTo(sourceHash));
                Assert.That(Hash(sourcePath + ".meta"), Is.EqualTo(metaHash));
                Assert.That(Hash(configPath), Is.EqualTo(configHash));
                Assert.That(EditorJsonUtility.ToJson(AssetImporter.GetAtPath(sourcePath)), Is.EqualTo(importerJson));
                Assert.That(AssetDatabase.GetImporterOverride(sourcePath), Is.EqualTo(originalOverride));
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }
    }
}
