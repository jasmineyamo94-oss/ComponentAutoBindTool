using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using PsdUiWorkbench.Presentation;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdPrefabReuseInteractionTests
    {
        private static PsdNode Node(int id, int? parent = null, bool group = false, bool flatten = false)
            => new PsdNode(id, parent, "节点" + id, group, true, true, flatten,
                group ? "" : "sprite" + id, group ? default : new PixelRect(0, 0, 20, 20), id,
                group ? PsdLayerKind.Group : PsdLayerKind.NonText);

        private static PsdDocumentSnapshot Document(string guid) => new PsdDocumentSnapshot(guid, 200, 200,
            new[] { Node(1, group: true), Node(2, 1, true), Node(3, 2), Node(4, group: true), Node(5, 4),
                Node(6, group: true), Node(7, 6), Node(8, group: true, flatten: true), Node(9, 8) }
                .Concat(Enumerable.Range(10, 85).Select(id => Node(id))));

        [UnityTest]
        public IEnumerator SourceAndReferenceChipsNavigateAndClearRecycledRows()
        {
            var host = ScriptableObject.CreateInstance<Host>();
            try
            {
                var session = new PsdSession();
                session.Refresh(Document("reuse-ui"));
                Assert.That(session.SetPrefabReuseSource(2, "Card", out var error), Is.True, error);
                Assert.That(session.SetPrefabReuseReferences(new[] { 4, 6 }, 2, out error), Is.True, error);
                var tree = CreateTree(host, session);
                tree.ExpandAll();
                yield return Rows(tree, 1, 2, 3, 4, 5, 6);
                Assert.That(Row(tree, 1).Q<Button>("prefabReuseBadge").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(Row(tree, 3).Q<Button>("prefabReuseBadge").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                var source = Row(tree, 2).Q<Button>("prefabReuseBadge");
                Assert.That(source.text, Is.Empty, "角色使用图标，不再绘制细小的中文标签。");
                Assert.That(source.Q<Label>("prefabReuseKey").text, Is.EqualTo("P1"));
                var sourceIcon = source.Q<VisualElement>("prefabReuseIcon").resolvedStyle.backgroundImage.vectorImage;
                Assert.That(sourceIcon, Is.Not.Null);
                Assert.That(source.tooltip, Does.Contain("节点1/节点2").And.Contain("2"));
                var reference = Row(tree, 4).Q<Button>("prefabReuseBadge");
                Assert.That(reference.Q<Label>("prefabReuseKey").text, Is.EqualTo("P1"));
                var referenceIcon = reference.Q<VisualElement>("prefabReuseIcon").resolvedStyle.backgroundImage.vectorImage;
                Assert.That(referenceIcon, Is.Not.Null.And.Not.SameAs(sourceIcon),
                    "源与引用必须使用不同轮廓，不能只靠颜色区分。");
                Assert.That(Row(tree, 5).tooltip, Does.Contain("当前PSD原图").And.Contain("内部原设置不作为覆写"));
                Click(source);
                yield return null;
                yield return null;
                var details = tree.PrefabReuseWindow;
                Assert.That(details, Is.Not.Null);
                Assert.That(details.rootVisualElement.Query<Button>().ToList().Count(button => button.name.StartsWith("locateReuse_")), Is.EqualTo(3));
                Click(details.rootVisualElement.Q<Button>("locateReuse_6"));
                yield return null;
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 6 }));
                details.Close();
                tree.CollapseItem(1);
                yield return null;
                yield return Rows(tree, 4);
                Click(Row(tree, 4).Q<Button>("prefabReuseBadge"));
                yield return Rows(tree, 2);
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 2 }), "引用点击必须展开源的祖先并定位源。");
                tree.ScrollToItemById(90);
                yield return Rows(tree, 90);
                Assert.That(Row(tree, 90).Q<Button>("prefabReuseBadge").userData, Is.Null);
                tree.ScrollToItemById(4);
                yield return Rows(tree, 4);
                Assert.That(Row(tree, 4).Q<Button>("prefabReuseBadge").Q<Label>("prefabReuseKey").text, Is.EqualTo("P1"));
                var column = tree.columns["layerName"];
                var recycled = column.makeCell();
                int index = tree.viewController.GetIndexForId(4);
                column.bindCell(recycled, index);
                column.unbindCell(recycled, index);
                var badge = recycled.Q<Button>("prefabReuseBadge");
                Assert.That(badge.userData, Is.Null);
                Assert.That(badge.text, Is.Empty);
                Assert.That(badge.Q<Label>("prefabReuseKey").text, Is.Empty);
                Assert.That(badge.tooltip, Is.Empty);
                Assert.That(badge.enabledSelf, Is.False);
                Assert.That(badge.ClassListContains("layer-reuse-source") || badge.ClassListContains("layer-reuse-reference"), Is.False);
                Assert.That(recycled.userData, Is.Null);
            }
            finally { host.Close(); }
        }

        [UnityTest]
        public IEnumerator RightClickBatchChooserPersistsOneUndoAndReopensByIdAfterRename()
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdPrefabReuseRepository.GetConfigPath(guid);
            var repository = new PsdPrefabReuseRepository();
            var host = ScriptableObject.CreateInstance<Host>();
            try
            {
                var session = new PsdSession(prefabReuseRepository: repository);
                session.Refresh(Document(guid));
                session.SetNodeNames(new System.Collections.Generic.Dictionary<int, string> { [2] = "Card" });
                repository.Changed += session.RestorePrefabReuse;
                var tree = CreateTree(host, session);
                tree.ExpandAll();
                yield return Rows(tree, 2, 4, 6);
                Execute(Menu(tree, 2), "预制体复用/设为复用源…");
                yield return null;
                yield return null;
                Click(tree.PrefabReuseWindow.rootVisualElement.Q<Button>("applyReuse"));
                Undo.FlushUndoRecordObjects();
                tree.RefreshItems();
                yield return Rows(tree, 4, 6);
                tree.SetSelectionById(new[] { 4, 6 });
                Execute(Menu(tree, 4), "预制体复用/引用复用源…");
                yield return null;
                yield return null;
                Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 4, 6 }));
                var picker = tree.PrefabReuseWindow;
                picker.rootVisualElement.Q<DropdownField>("reuseSource").index = 0;
                Click(picker.rootVisualElement.Q<Button>("applyReuse"));
                Undo.FlushUndoRecordObjects();
                Assert.That(session.CapturePrefabReuse().References.Keys, Is.EquivalentTo(new[] { 4, 6 }));
                Undo.PerformUndo();
                Assert.That(session.CapturePrefabReuse().References, Is.Empty, "批量引用必须一次撤销。");
                Assert.That(session.CapturePrefabReuse().Sources.ContainsKey(2), Is.True);
                Undo.PerformRedo();
                session.SetNodeNames(new System.Collections.Generic.Dictionary<int, string> { [2] = "RenamedCard" });
                repository.Flush();
                var reopened = new PsdSession(prefabReuseRepository: repository);
                reopened.Refresh(Document(guid));
                Assert.That(reopened.CapturePrefabReuse().References[4], Is.EqualTo(2));
                Assert.That(reopened.CapturePrefabReuse().References[6], Is.EqualTo(2));
                Assert.That(reopened.CapturePrefabReuse().GetSource(4).PrefabName, Is.EqualTo("Card"));
            }
            finally
            {
                host.Close();
                repository.Dispose();
                var asset = AssetDatabase.LoadMainAssetAtPath(path);
                if (asset != null) Undo.ClearUndo(asset);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [UnityTest]
        public IEnumerator ReferencesWithExcludedContentsOrOnlyOriginalBoundsRemainSelectable()
        {
            var host = ScriptableObject.CreateInstance<Host>();
            try
            {
                var session = new PsdSession();
                session.Refresh(new PsdDocumentSnapshot("reference-bounds", 200, 200,
                    Document("reference-bounds").Nodes.Concat(new[]
                    {
                        Node(95, group: true),
                        new PsdNode(96, null, "仅有原矩形", true, true, true, false, "",
                            new PixelRect(40, 60, 30, 30), 96, PsdLayerKind.Group)
                    })));
                Assert.That(session.SetPrefabReuseSource(2, "Card", out var error), Is.True, error);
                session.SetNodesExportable(new[] { 5, 7 }, false);
                var tree = CreateTree(host, session);
                tree.ExpandAll();
                yield return Rows(tree, 4, 6);
                Assert.That(Action(Menu(tree, 4), "预制体复用/设为复用源…").status &
                    DropdownMenuAction.Status.Disabled, Is.Not.Zero, "源仍需有可导出后代。");
                tree.SetSelectionById(new[] { 4, 6 });
                Execute(Menu(tree, 4), "预制体复用/引用复用源…");
                yield return null;
                yield return null;
                var picker = tree.PrefabReuseWindow;
                picker.rootVisualElement.Q<DropdownField>("reuseSource").index = 0;
                Click(picker.rootVisualElement.Q<Button>("applyReuse"));
                Assert.That(session.CapturePrefabReuse().References.Keys, Is.EquivalentTo(new[] { 4, 6 }),
                    "引用内部全部排除时，应使用原始矩形定位并允许整批引用。");
                Assert.That(session.CaptureExport().ExcludedLayerIds, Is.EquivalentTo(new[] { 5, 7 }),
                    "内部排除设置保留，但不作为源的覆写。");
                tree.RefreshItems();
                yield return Rows(tree, 4);
                Assert.That(Row(tree, 4).Q<Button>("prefabReuseBadge").ClassListContains("layer-reuse-invalid"), Is.False);
                tree.ScrollToItemById(96);
                yield return Rows(tree, 95, 96);
                var invalid = Menu(tree, 95);
                Assert.That(Action(invalid, "预制体复用/引用复用源…").status &
                    DropdownMenuAction.Status.Disabled, Is.Not.Zero, "没有有效原矩形的空组不能定位引用。");
                Execute(Menu(tree, 96), "预制体复用/引用复用源…");
                yield return null;
                yield return null;
                picker = tree.PrefabReuseWindow;
                picker.rootVisualElement.Q<DropdownField>("reuseSource").index = 0;
                Click(picker.rootVisualElement.Q<Button>("applyReuse"));
                Assert.That(session.CapturePrefabReuse().References[96], Is.EqualTo(2),
                    "没有后代但有有效原矩形的组仍可引用源。");
            }
            finally { host.Close(); }
        }

        [UnityTest]
        public IEnumerator InvalidGroupsShowReasonsAndOldMenusAndWindowsCannotMutateNewContext()
        {
            var host = ScriptableObject.CreateInstance<Host>();
            try
            {
                var session = new PsdSession();
                session.Refresh(Document("first"));
                session.SetPrefabReuseSource(2, "Card", out _);
                session.SetPrefabReuseReferences(new[] { 4 }, 2, out _);
                var tree = CreateTree(host, session);
                tree.ExpandAll();
                yield return Rows(tree, 2, 3, 4, 8);
                var leaf = Menu(tree, 3);
                Assert.That(Action(leaf, "预制体复用/设为复用源…").status & DropdownMenuAction.Status.Disabled, Is.Not.Zero);
                Assert.That(leaf.MenuItems().OfType<DropdownMenuAction>().Any(action => action.name.Contains("仅支持真实分组")), Is.True);
                var flatten = Menu(tree, 8);
                Assert.That(flatten.MenuItems().OfType<DropdownMenuAction>().Any(action => action.name.Contains("Flatten")), Is.True);
                session.SetNodeExportable(6, false);
                tree.RefreshItems();
                yield return Rows(tree, 6);
                var excluded = Menu(tree, 6);
                Assert.That(excluded.MenuItems().OfType<DropdownMenuAction>().Any(action => action.name.Contains("不导出")), Is.True);
                var old = Menu(tree, 2);
                Execute(old, "预制体复用/取消复用源…");
                yield return null;
                yield return null;
                var confirm = tree.PrefabReuseWindow;
                Assert.That(confirm.rootVisualElement.Q<Button>("cancelReuse").focusable, Is.True);
                Assert.That(session.CapturePrefabReuse().References.ContainsKey(4), Is.True, "打开确认窗口不得直接解除关系。");
                Click(confirm.rootVisualElement.Q<Button>("cancelReuse"));
                Assert.That(session.CapturePrefabReuse().References.ContainsKey(4), Is.True);
                Execute(Menu(tree, 2), "预制体复用/取消复用源…");
                yield return null;
                yield return null;
                Click(tree.PrefabReuseWindow.rootVisualElement.Q<Button>("applyReuse"));
                Assert.That(session.CapturePrefabReuse().Sources, Is.Empty);
                Assert.That(session.CapturePrefabReuse().References, Is.Empty);
                Assert.That(session.GetNodeName(2), Is.EqualTo("节点2"));
                Assert.That(session.IsNodeExportEnabled(6), Is.False, "确认解除关系不得改变原导出设置。");
                session.SetPrefabReuseSource(2, "Card", out _);
                session.SetPrefabReuseReferences(new[] { 4 }, 2, out _);
                tree.RefreshItems();
                yield return Rows(tree, 2);
                Execute(Menu(tree, 2), "预制体复用/查看引用");
                yield return null;
                yield return null;
                var stale = tree.PrefabReuseWindow;
                session.SetNodeNames(new System.Collections.Generic.Dictionary<int, string> { [2] = "Changed" });
                Assert.That(stale.Submit(), Is.False, "版本变化后旧窗口不能提交。");
                session.Refresh(Document("second"));
                tree.SetDocument(session, "新文档");
                Action(old, "预制体复用/取消复用源…").Execute();
                Assert.That(session.CapturePrefabReuse().Sources, Is.Empty);
                Assert.That(session.CapturePrefabReuse().References, Is.Empty);
            }
            finally { host.Close(); }
        }

        private static PsdLayerTree CreateTree(Host host, PsdSession session)
        {
            host.ShowUtility();
            host.position = new Rect(200, 150, 700, 420);
            host.rootVisualElement.styleSheets.Add(AssetDatabase.LoadAssetAtPath<StyleSheet>(
                "Assets/PsdUiWorkbench/Editor/Presentation/PsdWorkbenchWindow.uss"));
            var tree = new PsdLayerTree();
            tree.style.height = 290;
            tree.style.flexShrink = 0;
            host.rootVisualElement.Add(tree);
            tree.SetDocument(session, "复用测试");
            return tree;
        }

        public sealed class Host : EditorWindow { }
        private static IEnumerator Rows(PsdLayerTree tree, params int[] ids)
        {
            double end = EditorApplication.timeSinceStartup + 5;
            while (!ids.All(id => tree.Query<Toggle>("visibility").ToList().Any(toggle => Equals(toggle.userData, id))) &&
                EditorApplication.timeSinceStartup < end)
            {
                EditorApplication.QueuePlayerLoopUpdate();
                yield return null;
            }
            yield return null;
            yield return null;
            Assert.That(ids.All(id => tree.Query<Toggle>("visibility").ToList().Any(toggle => Equals(toggle.userData, id))), Is.True);
        }
        private static VisualElement Row(PsdLayerTree tree, int id)
            => tree.Query<Toggle>("visibility").ToList().First(toggle => Equals(toggle.userData, id)).parent;
        private static void Click(VisualElement element)
        {
            var input = new Event { type = EventType.MouseDown, button = 0, clickCount = 1, mousePosition = element.worldBound.center };
            using (var down = PointerDownEvent.GetPooled(input)) element.SendEvent(down);
            input.type = EventType.MouseUp;
            using (var up = PointerUpEvent.GetPooled(input)) element.SendEvent(up);
        }
        private static DropdownMenu Menu(PsdLayerTree tree, int id)
        {
            var row = Row(tree, id);
            DropdownMenu result = null;
            EventCallback<ContextualMenuPopulateEvent> capture = evt =>
            {
                result = new DropdownMenu();
                result.MenuItems().AddRange(evt.menu.MenuItems());
                evt.menu.ClearItems();
            };
            row.RegisterCallback(capture);
            try
            {
                var input = new Event { type = EventType.MouseDown, button = 1, clickCount = 1, mousePosition = row.worldBound.center };
                using (var down = PointerDownEvent.GetPooled(input)) row.SendEvent(down);
                input.type = EventType.MouseUp;
                using (var up = PointerUpEvent.GetPooled(input)) row.SendEvent(up);
                Assert.That(result, Is.Not.Null);
                result.PrepareForDisplay(null);
                return result;
            }
            finally { row.UnregisterCallback(capture); }
        }
        private static DropdownMenuAction Action(DropdownMenu menu, string name)
            => menu.MenuItems().OfType<DropdownMenuAction>().Single(action => action.name == name);
        private static void Execute(DropdownMenu menu, string name)
        {
            var action = Action(menu, name);
            Assert.That(action.status & DropdownMenuAction.Status.Disabled, Is.EqualTo(DropdownMenuAction.Status.None));
            action.Execute();
        }
    }
}
