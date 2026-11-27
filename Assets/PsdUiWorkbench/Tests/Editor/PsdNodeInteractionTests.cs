using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using PsdUiWorkbench.AiNaming;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using PsdUiWorkbench.Presentation;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdNodeInteractionTests
    {
        private static PsdNode Layer(int id, int? parent = null, bool group = false)
            => new PsdNode(id, parent, group ? "分组" : "节点" + id, group, true, true, false,
                group ? "" : "sprite" + id, group ? default : new PixelRect(10, 20, 30, 40), id);

        [Test]
        public void BatchActivationAndExportAreSeparateUndoStepsAndPersistTogether()
        {
            string guid = System.Guid.NewGuid().ToString("N");
            string path = PsdVisibilityRepository.GetConfigPath(guid);
            var repository = new PsdVisibilityRepository();
            try
            {
                var document = new PsdDocumentSnapshot(guid, 100, 200, new[] { Layer(1, group: true), Layer(2, 1), Layer(3, 1) });
                var session = new PsdSession(repository);
                session.Refresh(document);
                repository.Changed += session.RestoreVisibility;
                session.SelectMany(new[] { 2, 3 });
                session.SetNodesVisible(new[] { 2, 3, 2 }, false);
                Undo.FlushUndoRecordObjects();
                session.SetNodesExportable(new[] { 2, 3, 3 }, false);
                Undo.FlushUndoRecordObjects();
                Assert.That(session.ExportableDrawNodeCount, Is.Zero);
                Undo.PerformUndo();
                Assert.That(session.ExportableDrawNodeCount, Is.EqualTo(2), "一次撤销恢复整批导出设置。");
                Assert.That(session.CaptureVisibility().HiddenLayerIds, Is.EqualTo(new[] { 2, 3 }));
                Undo.PerformUndo();
                Assert.That(session.CaptureVisibility().HiddenLayerIds, Is.Empty, "下一次撤销恢复整批激活设置。");
                Assert.That(session.SelectedIds, Is.EqualTo(new[] { 2, 3 }));
                Undo.PerformRedo();
                Undo.PerformRedo();
                repository.Flush();
                var reopened = new PsdSession(repository);
                reopened.Refresh(document);
                Assert.That(reopened.CaptureVisibility().HiddenLayerIds, Is.EqualTo(new[] { 2, 3 }));
                Assert.That(reopened.CaptureExport().ExcludedLayerIds, Is.EqualTo(new[] { 2, 3 }));
                reopened.ResetVisibility();
                Assert.That(reopened.CaptureExport().ExcludedLayerIds, Is.EqualTo(new[] { 2, 3 }));
                Assert.That(reopened.CaptureVisibility().HiddenLayerIds, Is.Empty);
            }
            finally
            {
                repository.Dispose();
                var config = AssetDatabase.LoadAssetAtPath<PsdVisibilityConfig>(path);
                if (config != null) Undo.ClearUndo(config);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [UnityTest]
        public IEnumerator ScrollListMenuMarksOnlyTheGroupAndLeavesItsLogicalChildrenInPlace()
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdVisibilityRepository.GetConfigPath(guid);
            var window = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
            try
            {
                window.ShowUtility();
                window.position = new Rect(100, 100, 900, 550);
                yield return null;
                var session = window.Session;
                var document = new PsdDocumentSnapshot(guid, 200, 300,
                    new[] { Layer(1, group: true), Layer(2, 1), Layer(3, 1) });
                session.Refresh(document);
                var tree = window.rootVisualElement.Q<PsdLayerTree>();
                tree.SetDocument(session, "滚动标记测试");
                tree.ExpandAll();
                yield return WaitForRows(tree, 1, 2, 3);

                Assert.That(OpenMenu(tree, 2).MenuItems().OfType<DropdownMenuAction>().Any(action => action.name == "滚动列表"), Is.False);
                Execute(OpenMenu(tree, 1), "滚动列表");
                yield return WaitForRows(tree, 1, 2, 3);
                Assert.That(Row(tree, 1).Q<Label>("exportBadge").text, Is.EqualTo("滚动列表"));
                Assert.That(Row(tree, 1).Q<Label>("exportBadge").resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                Assert.That(session.IsScrollList(1), Is.True);
                Assert.That(session.IsScrollList(2), Is.False);
                Assert.That(session.Document.Find(2).ParentId, Is.EqualTo(1));
                var marked = OpenMenu(tree, 1);
                Assert.That(marked.MenuItems().OfType<DropdownMenuAction>().Single(action => action.name == "滚动列表").status,
                    Is.EqualTo(DropdownMenuAction.Status.Checked));
                Execute(marked, "滚动列表");
                yield return WaitForRows(tree, 1);
                Assert.That(session.IsScrollList(1), Is.False);
                Assert.That(Row(tree, 1).Q<Label>("exportBadge").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
            }
            finally
            {
                window.Close();
                var config = AssetDatabase.LoadMainAssetAtPath(path);
                if (config != null) { Undo.ClearUndo(config); AssetDatabase.DeleteAsset(path); }
            }
        }

        [UnityTest]
        public IEnumerator RightClickBatchAndInheritedBadgesSurviveVirtualization()
        {
            var window = ScriptableObject.CreateInstance<TreeHostWindow>();
            window.minSize = new Vector2(400, 300);
            window.ShowUtility();
            window.position = new Rect(300, 200, 400, 300);
            yield return null;
            try
            {
                window.rootVisualElement.Clear();
                window.rootVisualElement.styleSheets.Add(AssetDatabase.LoadAssetAtPath<StyleSheet>(
                    "Assets/PsdUiWorkbench/Editor/Presentation/PsdWorkbenchWindow.uss"));
                var session = new PsdSession();
                session.Refresh(new PsdDocumentSnapshot("memory", 100, 200,
                    new[] { Layer(1, group: true), Layer(2, 1), Layer(3, 1) }.Concat(Enumerable.Range(4, 70).Select(id => Layer(id)))));
                var tree = new PsdLayerTree();
                tree.style.width = 320;
                tree.style.height = 180;
                tree.style.flexBasis = 180;
                tree.style.flexGrow = 0;
                tree.style.flexShrink = 0;
                window.rootVisualElement.Add(tree);
                tree.SetDocument(session, "内存测试");
                tree.NodesVisibilityChanged += (ids, visible) => { session.SetNodesVisible(ids, visible); tree.RefreshItems(); };
                tree.NodesExportChanged += (ids, exportable) => { session.SetNodesExportable(ids, exportable); tree.RefreshItems(); };
                tree.ExpandAll();
                yield return WaitForRows(tree, 2, 3, 4);
                ClickRow(tree, 2);
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 2 }), "单击应选择对应节点。");
                ClickRow(tree, 4, EventModifiers.Shift);
                Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 2, 3, 4 }), "Shift 应连续选择。");
                ClickRow(tree, 3, EventModifiers.Control);
                Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 2, 4 }), "Ctrl 应取消单个选择。");
                tree.SetSelectionById(new[] { 2, 3 });
                Execute(OpenMenu(tree, 2), "设为不激活");
                Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 2, 3 }), "右键已选节点不得丢弃多选。");
                Assert.That(session.IsNodeEnabled(2) || session.IsNodeEnabled(3), Is.False);
                Execute(OpenMenu(tree, 2), "设为不导出");
                Assert.That(session.CaptureExport().ExcludedLayerIds, Is.EqualTo(new[] { 2, 3 }));
                yield return null;
                session.SetNodeAnnotation(2, "组内武器按钮");
                tree.RefreshItems();
                yield return null;
                Assert.That(Row(tree, 2).Q<Label>("annotationBadge").resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                var annotation = Row(tree, 2).Q<Label>("annotationBadge");
                Assert.That(annotation.text, Is.Empty, "批注应显示气泡图形，不再依赖小字号汉字。");
                Assert.That(annotation.resolvedStyle.backgroundImage.vectorImage, Is.Not.Null);
                Assert.That(Row(tree, 3).Q<Label>("annotationBadge").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(Row(tree, 2).Q<Label>("exportBadge").resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                session.SetNodeExportable(1, false);
                session.SetNodeExportable(3, true);
                tree.RefreshItems();
                yield return null;
                var inherited = Row(tree, 3).Q<Label>("exportBadge");
                Assert.That(inherited.ClassListContains("layer-export-inherited"), Is.True);
                Assert.That(inherited.tooltip, Does.Contain("分组"));
                session.SetNodeExportable(1, true);
                tree.RefreshItems();
                tree.ScrollToItemById(73);
                yield return null;
                tree.ScrollToItemById(2);
                yield return null;
                tree.ScrollToItemById(3);
                yield return WaitForRows(tree, 2, 3);
                Assert.That(Row(tree, 2).Q<Label>("exportBadge").resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                Assert.That(Row(tree, 3).Q<Label>("exportBadge").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(Row(tree, 2).Q<Label>("annotationBadge").resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                Assert.That(Row(tree, 3).Q<Label>("annotationBadge").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                session.SetNodeAnnotation(2, "");
                tree.RefreshItems();
                yield return null;
                Assert.That(Row(tree, 2).Q<Label>("annotationBadge").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(Row(tree, 3).Q<Label>("exportBadge").ClassListContains("layer-export-inherited"), Is.False);
                tree.ScrollToItemById(4);
                yield return WaitForRows(tree, 4);
                Execute(OpenMenu(tree, 4), "设为不导出");
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 4 }), "右键未选节点应切换到该节点。");
                Assert.That(session.IsNodeExportEnabled(3), Is.True);
                Assert.That(session.IsNodeExportEnabled(4), Is.False);
            }
            finally { window.Close(); }
        }
        [UnityTest]
        public IEnumerator NamingChipsKeepSelectionAndStableIdsAcrossVirtualizationAndClearRecycledData()
        {
            var window = ScriptableObject.CreateInstance<TreeHostWindow>();
            try
            {
                window.ShowUtility();
                window.position = new Rect(200, 180, 660, 400);
                window.rootVisualElement.styleSheets.Add(AssetDatabase.LoadAssetAtPath<StyleSheet>(
                    "Assets/PsdUiWorkbench/Editor/Presentation/PsdWorkbenchWindow.uss"));
                var session = new PsdSession();
                session.Refresh(new PsdDocumentSnapshot("memory", 100, 200,
                    Enumerable.Range(1, 80).Select(id => Layer(id))));
                var tree = new PsdLayerTree();
                tree.style.width = 620;
                tree.style.height = 180;
                tree.style.flexBasis = 180;
                tree.style.flexGrow = 0;
                tree.style.flexShrink = 0;
                window.rootVisualElement.Add(tree);
                tree.SetDocument(session, "命名测试");
                const string longName = "VeryLongSemanticSuggestionThatMustBeEllipsizedWithoutLosingTheTooltip";
                var suggestions = new[]
                {
                    new PsdNamingSuggestion(1, longName, "中文复核理由", true, true, "低", true, true),
                    new PsdNamingSuggestion(2, "Second", "第二节点", false, true, "中", true, true),
                    new PsdNamingSuggestion(79, "FarAway", "虚拟行", false, false, "高")
                };
                yield return WaitForRows(tree, 1, 2, 3);
                Assert.That(tree.Q<Button>("applyAllNamingSuggestions").resolvedStyle.display, Is.EqualTo(DisplayStyle.None),
                    "没有建议时不应留下表头操作按钮占位。");
                Assert.That(tree.Q<Button>("discardAllNamingSuggestions").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                tree.SetNamingSuggestions(suggestions);
                int? requested = null, applied = null, regularApplied = null, discarded = null;
                tree.NamingSuggestionRequested += id => requested = id;
                tree.NamingApplyRequested += id => applied = id;
                tree.NamingRegularApplyRequested += id => regularApplied = id;
                tree.NamingDiscardRequested += id => discarded = id;
                yield return WaitForRows(tree, 1, 2, 3);
                Assert.That(tree.Q<Button>("applyAllNamingSuggestions").resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                Assert.That(tree.Q<Button>("discardAllNamingSuggestions").resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                tree.SetSelectionById(new[] { 2, 3 });
                var chip = Row(tree, 1).Q<Button>("namingSuggestion");
                Assert.That(chip.text, Is.EqualTo("[建议:" + longName + "]"));
                Assert.That(chip.tooltip, Does.Contain(longName).And.Contain("需复核").And.Contain("中文复核理由"));
                Assert.That(Row(tree, 1).Q<Label>("namingConfidence"), Is.Null, "树不应创建置信度徽标。");
                Assert.That(Row(tree, 1).Q<Button>("applyNamingSuggestion").enabledSelf, Is.True,
                    "低置信度复核提示不能阻止用户应用。");
                Assert.That(chip.resolvedStyle.textOverflow, Is.EqualTo(TextOverflow.Ellipsis));
                Assert.That(chip.layout.width, Is.LessThan(longName.Length * 8));
                ClickElement(chip);
                Assert.That(requested, Is.EqualTo(1));
                Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 2, 3 }), "点详情 chip 不得改变多选。");
                ClickElement(Row(tree, 1).Q<Button>("applyNamingSuggestion"));
                Assert.That(applied, Is.EqualTo(1));
                Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 2, 3 }), "单项应用不得改变多选。");
                ClickElement(Row(tree, 1).Q<Button>("applyRegularNamingSuggestion"));
                Assert.That(regularApplied, Is.EqualTo(1));
                ClickElement(Row(tree, 1).Q<Button>("discardNamingSuggestion"));
                Assert.That(discarded, Is.EqualTo(1));
                Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 2, 3 }));
                Assert.That(session.CaptureVisibility().HiddenLayerIds, Is.Empty);
                Assert.That(session.CaptureExport().ExcludedLayerIds, Is.Empty);
                var menu = OpenMenu(tree, 2);
                Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 2, 3 }));
                Assert.That(menu.MenuItems().OfType<DropdownMenuAction>().Any(action => action.name.Contains("用途")), Is.False);
                Assert.That(Row(tree, 1).Q<Label>("usageBadge"), Is.Null);
                tree.ScrollToItemById(79);
                yield return WaitForRows(tree, 79);
                Assert.That(Row(tree, 79).Q<Button>("namingSuggestion").userData, Is.EqualTo(79));
                Assert.That(Row(tree, 79).Q<Button>("applyNamingSuggestion").enabledSelf, Is.False);
                Assert.That(Row(tree, 79).Q<Label>("namingConfidence"), Is.Null);
                Assert.That(Row(tree, 79).Q<Button>("applyRegularNamingSuggestion").ClassListContains("layer-naming-hidden"), Is.True);
                Assert.That(Row(tree, 79).Q<Button>("discardNamingSuggestion").enabledSelf, Is.True);
                tree.ScrollToItemById(2);
                yield return WaitForRows(tree, 2);
                Assert.That(Row(tree, 2).Q<Button>("namingSuggestion").text, Is.EqualTo("[建议:Second]"));
                Assert.That(Row(tree, 2).Q<Button>("applyRegularNamingSuggestion").userData, Is.EqualTo(2));

                // 显式模拟回收：旧按钮回调只读当前 stableId，解绑后不能保留任何建议数据。
                var column = tree.columns["layerName"];
                var recycled = column.makeCell();
                window.rootVisualElement.Add(recycled);
                int secondIndex = Enumerable.Range(0, session.Document.Nodes.Count + 1).Single(index => tree.GetIdForIndex(index) == 2);
                int thirdIndex = Enumerable.Range(0, session.Document.Nodes.Count + 1).Single(index => tree.GetIdForIndex(index) == 3);
                column.bindCell(recycled, secondIndex);
                var recycledApply = recycled.Q<Button>("applyNamingSuggestion");
                Assert.That(recycledApply.userData, Is.EqualTo(2));
                Assert.That(recycled.Q<Button>("applyRegularNamingSuggestion").userData, Is.EqualTo(2));
                column.unbindCell(recycled, secondIndex);
                Assert.That(recycled.userData, Is.Null);
                Assert.That(recycled.Q<Toggle>("visibility").userData, Is.Null);
                Assert.That(recycled.Q<Button>("namingSuggestion").userData, Is.Null);
                Assert.That(recycled.Q<Button>("namingSuggestion").tooltip, Is.Empty);
                Assert.That(recycledApply.userData, Is.Null);
                Assert.That(recycledApply.text, Is.Empty);
                foreach (var button in recycled.Query<Button>().ToList())
                {
                    Assert.That(button.userData, Is.Null, button.name);
                    Assert.That(button.text, Is.Empty, button.name);
                    Assert.That(button.tooltip, Is.Empty, button.name);
                    Assert.That(button.enabledSelf, Is.False, button.name);
                    Assert.That(button.ClassListContains("layer-naming-hidden"), Is.True, button.name);
                    using (var submit = NavigationSubmitEvent.GetPooled()) { submit.target = button; button.SendEvent(submit); }
                }
                Assert.That(applied, Is.EqualTo(1));
                Assert.That(regularApplied, Is.EqualTo(1));
                Assert.That(discarded, Is.EqualTo(1));
                column.bindCell(recycled, thirdIndex);
                Assert.That(recycled.Q<Button>("namingSuggestion").ClassListContains("layer-naming-hidden"), Is.True);
                Assert.That(recycled.Q<Button>("namingSuggestion").ClassListContains("layer-naming-review"), Is.False);
                Assert.That(recycled.Q<Label>("namingConfidence"), Is.Null);
                Assert.That(recycled.Q<Button>("applyRegularNamingSuggestion").userData, Is.Null);
                column.unbindCell(recycled, thirdIndex);
                recycled.RemoveFromHierarchy();
                tree.SetNamingSuggestions(null);
                yield return null;
                Assert.That(Row(tree, 2).Q<Button>("namingSuggestion").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(tree.Q<Button>("applyAllNamingSuggestions").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(tree.Q<Button>("discardAllNamingSuggestions").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(Row(tree, 2).Q<Button>("namingSuggestion").userData, Is.Null);
                Assert.That(Row(tree, 2).Q<Label>("namingConfidence"), Is.Null);
                tree.SetNamingSuggestions(new[] { new PsdNamingSuggestion(2, "PlainName", "普通语义命名", false, true) });
                yield return null;
                Assert.That(Row(tree, 2).Q<Button>("namingSuggestion").text, Is.EqualTo("[建议:PlainName]"));
                Assert.That(tree.Q<Button>("applyAllNamingSuggestions").resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                Assert.That(tree.Q<Button>("discardAllNamingSuggestions").resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                Assert.That(Row(tree, 2).Q<Button>("applyRegularNamingSuggestion").ClassListContains("layer-naming-hidden"), Is.True);
                Assert.That(Row(tree, 2).Q<Button>("applyRegularNamingSuggestion").tooltip, Is.Empty);
            }
            finally { window.Close(); }
        }

        [UnityTest]
        public IEnumerator SubtreeActionsIncludeCollapsedPendingDescendantsAndResetAcrossRows()
        {
            var window = ScriptableObject.CreateInstance<TreeHostWindow>();
            try
            {
                window.ShowUtility();
                window.position = new Rect(200, 180, 1000, 400);
                window.rootVisualElement.styleSheets.Add(AssetDatabase.LoadAssetAtPath<StyleSheet>(
                    "Assets/PsdUiWorkbench/Editor/Presentation/PsdWorkbenchWindow.uss"));
                var session = new PsdSession();
                session.Refresh(new PsdDocumentSnapshot("memory", 100, 200,
                    new[] { Layer(1, group: true), Layer(2, 1, true), Layer(3, 2), Layer(4) }
                        .Concat(Enumerable.Range(5, 76).Select(id => Layer(id, 2)))));
                var tree = new PsdLayerTree();
                tree.style.height = 220;
                window.rootVisualElement.Add(tree);
                tree.SetDocument(session, "子树测试");
                tree.ExpandItem(1);
                tree.CollapseItem(2);
                var invalid = new[]
                {
                    new PsdNamingSuggestion(2, "", "无效草稿仍是待处理建议", true, false),
                    new PsdNamingSuggestion(79, "FarAway", "折叠后代", false, true),
                    new PsdNamingSuggestion(4, "Outside", "范围之外", false, true)
                };
                tree.SetNamingSuggestions(invalid);
                yield return WaitForRows(tree, tree.DocumentRootId, 1, 2, 4);
                Assert.That(tree.Query<Toggle>("visibility").ToList().Any(toggle => Equals(toggle.userData, 79)), Is.False);
                Assert.That(Row(tree, 1).Q<Button>("namingSuggestion").ClassListContains("layer-naming-hidden"), Is.True);
                Assert.That(Row(tree, 1).Q<Button>("applySubtreeNamingSuggestions").ClassListContains("layer-naming-hidden"), Is.True,
                    "自身无建议的祖先不能沿层级重复显示子树操作。");
                Assert.That(Row(tree, 1).Q<Button>("applySubtreeNamingSuggestions").enabledSelf, Is.False,
                    "自身或任一后代无效不得只应用合法项。");
                Assert.That(Row(tree, 2).Q<Button>("namingSuggestion").ClassListContains("layer-naming-hidden"), Is.False,
                    "空名草稿不得从pending操作中消失。");
                Assert.That(Row(tree, 2).Q<Button>("applySubtreeNamingSuggestions").ClassListContains("layer-naming-hidden"), Is.False);
                Assert.That(Row(tree, 2).Q<Button>("applySubtreeNamingSuggestions").enabledSelf, Is.False);
                Assert.That(Row(tree, tree.DocumentRootId).Q<Button>("applySubtreeNamingSuggestions").userData, Is.Null);
                Assert.That(Row(tree, tree.DocumentRootId).Q<Button>("discardSubtreeNamingSuggestions").ClassListContains("layer-naming-hidden"), Is.True);
                var invalidMenu = OpenMenu(tree, 1);
                Assert.That(invalidMenu.MenuItems().OfType<DropdownMenuAction>()
                    .Single(action => action.name == "AI 命名建议/应用此子树").status,
                    Is.EqualTo(DropdownMenuAction.Status.Disabled));
                Assert.That(invalidMenu.MenuItems().OfType<DropdownMenuAction>()
                    .Single(action => action.name == "AI 命名建议/丢弃此子树").status,
                    Is.EqualTo(DropdownMenuAction.Status.Normal));
                Assert.That(Row(tree, 4).Q<Button>("applySubtreeNamingSuggestions").ClassListContains("layer-naming-hidden"), Is.True);
                Assert.That(tree.Q<Button>("applyAllNamingSuggestions").enabledSelf, Is.False);
                tree.SetNamingSuggestions(invalid, canDiscard: false);
                Assert.That(Row(tree, 1).Q<Button>("discardSubtreeNamingSuggestions").enabledSelf, Is.False);
                Assert.That(Row(tree, 2).Q<Button>("discardNamingSuggestion").enabledSelf, Is.False);
                Assert.That(tree.Q<Button>("discardAllNamingSuggestions").enabledSelf, Is.False);
                var busyMenu = OpenMenu(tree, 2);
                Assert.That(busyMenu.MenuItems().OfType<DropdownMenuAction>()
                    .Single(action => action.name == "AI 命名建议/丢弃此子树").status,
                    Is.EqualTo(DropdownMenuAction.Status.Disabled));

                tree.SetNamingSuggestions(new[]
                {
                    new PsdNamingSuggestion(2, "Group", "", false, true),
                    invalid[1], invalid[2]
                });
                yield return null;
                tree.SetSelectionById(new[] { 4 });
                int? applied = null, discarded = null;
                int allApplied = 0, allDiscarded = 0;
                tree.NamingApplySubtreeRequested += id => applied = id;
                tree.NamingDiscardSubtreeRequested += id => discarded = id;
                tree.NamingApplyAllRequested += () => allApplied++;
                tree.NamingDiscardAllRequested += () => allDiscarded++;
                ExecuteNamingScope(tree, 1, "AI 命名建议/应用此子树");
                Assert.That(applied, Is.EqualTo(1));
                ClickElement(Row(tree, 2).Q<Button>("discardSubtreeNamingSuggestions"));
                Assert.That(discarded, Is.EqualTo(2));
                tree.SetSelectionById(new[] { 1, 4 });
                ExecuteNamingScope(tree, 2, "AI 命名建议/应用此子树");
                Assert.That(applied, Is.EqualTo(2), "右键作用域不能扩大到树的多选节点。");
                Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 1, 4 }));
                tree.SetSelectionById(new[] { 4 });
                ExecuteNamingScope(tree, tree.DocumentRootId, "AI 命名建议/应用此子树");
                Assert.That(applied, Is.EqualTo(2), "虚拟根不能发出真实节点子树事件。");
                ExecuteNamingScope(tree, tree.DocumentRootId, "AI 命名建议/丢弃此子树");
                Assert.That(discarded, Is.EqualTo(2));
                Assert.That(allApplied, Is.EqualTo(1));
                Assert.That(allDiscarded, Is.EqualTo(1));
                var header = tree.Q("layersHeader");
                var applyAll = header.Q<Button>("applyAllNamingSuggestions");
                var discardAll = header.Q<Button>("discardAllNamingSuggestions");
                Assert.That(header.Q<Label>().text, Is.EqualTo("Layers"));
                Assert.That(applyAll.worldBound.center.y, Is.EqualTo(discardAll.worldBound.center.y).Within(1));
                Assert.That(applyAll.worldBound.center.y, Is.EqualTo(header.Q<Label>().worldBound.center.y).Within(1));
                ClickElement(applyAll);
                ClickElement(discardAll);
                Assert.That(allApplied, Is.EqualTo(2));
                Assert.That(allDiscarded, Is.EqualTo(2));
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 4 }));
                Assert.That(session.CaptureVisibility().HiddenLayerIds, Is.Empty);
                Assert.That(session.CaptureExport().ExcludedLayerIds, Is.Empty);
                tree.SetNamingSuggestions(new[] { invalid[1], invalid[2] });
                Assert.That(Row(tree, 2).Q<Button>("applySubtreeNamingSuggestions").userData, Is.Null,
                    "移除自身建议后，即使后代仍待处理也不能保留常驻子树操作。");
                Assert.That(Row(tree, 2).Q<Button>("discardSubtreeNamingSuggestions").enabledSelf, Is.False);

                var column = tree.columns["layerName"];
                var recycled = column.makeCell();
                int parentIndex = Enumerable.Range(0, 4).Single(index => tree.GetIdForIndex(index) == 2);
                int leafIndex = Enumerable.Range(0, 4).Single(index => tree.GetIdForIndex(index) == 4);
                column.bindCell(recycled, parentIndex);
                Assert.That(recycled.Q<Button>("pendingNamingBadge").userData, Is.EqualTo(2));
                column.unbindCell(recycled, parentIndex);
                foreach (var button in recycled.Query<Button>().ToList())
                {
                    Assert.That(button.userData, Is.Null, button.name);
                    Assert.That(button.text, Is.Empty, button.name);
                    Assert.That(button.tooltip, Is.Empty, button.name);
                    Assert.That(button.enabledSelf, Is.False, button.name);
                    Assert.That(button.ClassListContains("layer-naming-hidden"), Is.True, button.name);
                }
                column.bindCell(recycled, leafIndex);
                foreach (string name in new[] { "applySubtreeNamingSuggestions", "discardSubtreeNamingSuggestions", "pendingNamingBadge" })
                {
                    var button = recycled.Q<Button>(name);
                    Assert.That(button.userData, Is.Null);
                    Assert.That(button.enabledSelf, Is.False);
                    Assert.That(button.tooltip, Is.Empty);
                    Assert.That(button.ClassListContains("layer-naming-hidden"), Is.True);
                }
                column.unbindCell(recycled, leafIndex);
            }
            finally { window.Close(); }
        }

        [UnityTest]
        public IEnumerator PendingBadgeCountsStrictDescendantsAndNavigatesOnlyRelatedBranchesInVisualOrder()
        {
            var window = ScriptableObject.CreateInstance<TreeHostWindow>();
            try
            {
                window.ShowUtility();
                window.position = new Rect(200, 180, 1000, 500);
                window.rootVisualElement.styleSheets.Add(AssetDatabase.LoadAssetAtPath<StyleSheet>(
                    "Assets/PsdUiWorkbench/Editor/Presentation/PsdWorkbenchWindow.uss"));
                var session = new PsdSession();
                session.Refresh(new PsdDocumentSnapshot("memory", 100, 200, new[]
                {
                    Layer(1, group: true), Layer(2, 1, true), Layer(3, 2),
                    Layer(4, 1, true), Layer(5, 4), Layer(6, 1, true), Layer(9, 6, true), Layer(7, 9), Layer(8)
                }));
                var tree = new PsdLayerTree();
                tree.style.height = 320;
                window.rootVisualElement.Add(tree);
                tree.SetDocument(session, "待审定位测试");
                tree.CollapseItem(1);
                tree.CollapseItem(2);
                tree.CollapseItem(4);
                tree.CollapseItem(6);
                tree.CollapseItem(9);
                var suggestions = new List<PsdNamingSuggestion>
                {
                    new PsdNamingSuggestion(7, "Last", "反向输入顺序", false, true),
                    new PsdNamingSuggestion(3, "", "无效且需复核也计数", true, false),
                    new PsdNamingSuggestion(2, "StaleGroup", "过期建议仍待审", false, false),
                    new PsdNamingSuggestion(1, "Own", "自身不计入徽标", false, false),
                    new PsdNamingSuggestion(8, "Outside", "", false, true)
                };
                tree.SetNamingSuggestions(suggestions, canDiscard: false);
                int? requested = null;
                int commands = 0;
                tree.NamingSuggestionRequested += id => requested = id;
                tree.NamingApplyRequested += _ => commands++;
                tree.NamingDiscardRequested += _ => commands++;
                tree.NamingApplySubtreeRequested += _ => commands++;
                tree.NamingDiscardSubtreeRequested += _ => commands++;
                tree.NamingApplyAllRequested += () => commands++;
                tree.NamingDiscardAllRequested += () => commands++;
                yield return WaitForRows(tree, 1, 8);
                var badge = Row(tree, 1).Q<Button>("pendingNamingBadge");
                Assert.That(badge.text, Is.EqualTo("待审 3"));
                Assert.That(badge.tooltip, Does.Contain("选中").And.Contain("定位").And.Contain("3").And.Contain("不含自身"));
                Assert.That(badge.enabledSelf, Is.True, "过期或busy仅禁用应用/丢弃，不能禁止查看待审建议。");
                tree.SetSelectionById(new[] { 8 });
                ClickElement(badge);
                yield return WaitForRows(tree, 2, 3, 4, 6, 9, 7);
                Assert.That(tree.IsExpanded(1), Is.True);
                Assert.That(tree.IsExpanded(2), Is.True);
                Assert.That(tree.IsExpanded(6), Is.True);
                Assert.That(tree.IsExpanded(9), Is.True, "三层折叠路径必须从外到内展开到原本不可见的孙级分组。");
                Assert.That(tree.IsExpanded(4), Is.False, "无建议的兄弟分支不能展开。");
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 2 }), "以树的视觉顺序定位，不采用建议列表顺序。");
                Assert.That(requested, Is.EqualTo(2));
                Assert.That(Row(tree, 1).Q<Button>("pendingNamingBadge").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(Row(tree, 1).Q<Button>("pendingNamingBadge").userData, Is.Null);
                Assert.That(Row(tree, 2).Q<Button>("applySubtreeNamingSuggestions").ClassListContains("layer-naming-hidden"), Is.False);
                Assert.That(commands, Is.Zero, "定位不能执行应用或丢弃。");
                Assert.That(session.CaptureNames().Overrides, Is.Empty);
                Assert.That(session.CaptureVisibility().HiddenLayerIds, Is.Empty);
                Assert.That(session.CaptureExport().ExcludedLayerIds, Is.Empty);

                tree.CollapseItem(2);
                yield return WaitForRows(tree, 2);
                Assert.That(Row(tree, 2).Q<Button>("pendingNamingBadge").text, Is.EqualTo("待审 1"));
                suggestions.RemoveAll(item => item.LayerId == 3);
                tree.SetNamingSuggestions(suggestions);
                Assert.That(Row(tree, 2).Q<Button>("pendingNamingBadge").userData, Is.Null);
                Assert.That(Row(tree, 2).Q<Button>("applySubtreeNamingSuggestions").userData, Is.Null,
                    "只剩自身时不应出现子树操作。");
                tree.CollapseItem(1);
                yield return WaitForRows(tree, 1);
                Assert.That(Row(tree, 1).Q<Button>("pendingNamingBadge").text, Is.EqualTo("待审 2"));
                suggestions.RemoveAll(item => item.LayerId == 2);
                tree.SetNamingSuggestions(suggestions);
                Assert.That(Row(tree, 1).Q<Button>("pendingNamingBadge").text, Is.EqualTo("待审 1"));
                suggestions.RemoveAll(item => item.LayerId == 7);
                tree.SetNamingSuggestions(suggestions);
                Assert.That(Row(tree, 1).Q<Button>("pendingNamingBadge").userData, Is.Null);
                Assert.That(Row(tree, 1).Q<Button>("pendingNamingBadge").text, Is.Empty);
                yield return null;
                Assert.That(Row(tree, 1).Q<Button>("pendingNamingBadge").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                tree.CollapseItem(tree.DocumentRootId);
                yield return WaitForRows(tree, tree.DocumentRootId);
                Assert.That(Row(tree, tree.DocumentRootId).Q<Button>("pendingNamingBadge").text, Is.EqualTo("待审 2"),
                    "虚拟根的后代包括所有真实节点，不能漏掉无效自身草稿。");
                Assert.That(Row(tree, tree.DocumentRootId).Q<Button>("applySubtreeNamingSuggestions").userData, Is.Null);
                ClickElement(Row(tree, tree.DocumentRootId).Q<Button>("pendingNamingBadge"));
                yield return WaitForRows(tree, 1, 8);
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 1 }));
                Assert.That(tree.IsExpanded(1), Is.False, "仅自身有建议的分组不需要展开无建议后代。");
                Assert.That(requested, Is.EqualTo(1));
            }
            finally { window.Close(); }
        }

        [UnityTest]
        public IEnumerator OldPendingNavigationAndMenusCannotConsumeReplacementSuggestionsOrDocuments()
        {
            var window = ScriptableObject.CreateInstance<TreeHostWindow>();
            try
            {
                window.ShowUtility();
                window.position = new Rect(200, 180, 1000, 400);
                window.rootVisualElement.styleSheets.Add(AssetDatabase.LoadAssetAtPath<StyleSheet>(
                    "Assets/PsdUiWorkbench/Editor/Presentation/PsdWorkbenchWindow.uss"));
                var session = new PsdSession();
                var nodes = new[] { Layer(1, group: true), Layer(2, 1), Layer(3, 1), Layer(4) };
                session.Refresh(new PsdDocumentSnapshot("first", 100, 200, nodes));
                var tree = new PsdLayerTree();
                tree.style.height = 240;
                window.rootVisualElement.Add(tree);
                tree.SetDocument(session, "旧文档");
                tree.CollapseItem(1);
                tree.SetNamingSuggestions(new[] { new PsdNamingSuggestion(2, "Old", "", false, true) });
                int requests = 0, applies = 0, discards = 0;
                tree.NamingSuggestionRequested += _ => requests++;
                tree.NamingApplySubtreeRequested += _ => applies++;
                tree.NamingDiscardSubtreeRequested += _ => discards++;
                tree.NamingApplyAllRequested += () => applies++;
                tree.NamingDiscardAllRequested += () => discards++;
                yield return WaitForRows(tree, 1, 4);
                var oldScopeMenu = OpenMenu(tree, 1);
                var oldRootMenu = OpenMenu(tree, tree.DocumentRootId);
                ClickElement(Row(tree, 1).Q<Button>("pendingNamingBadge"));
                tree.SetNamingSuggestions(new[] { new PsdNamingSuggestion(3, "Replacement", "", false, true) });
                tree.SetSelectionById(new[] { 4 });
                Execute(oldScopeMenu, "AI 命名建议/应用此子树");
                Execute(oldScopeMenu, "AI 命名建议/丢弃此子树");
                Execute(oldRootMenu, "AI 命名建议/应用此子树");
                Execute(oldRootMenu, "AI 命名建议/丢弃此子树");
                yield return null;
                yield return null;
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 4 }));
                Assert.That(requests, Is.Zero);
                Assert.That(applies, Is.Zero);
                Assert.That(discards, Is.Zero);

                tree.CollapseItem(1);
                yield return WaitForRows(tree, 1, 4);
                var priorDocumentMenu = OpenMenu(tree, 1);
                ClickElement(Row(tree, 1).Q<Button>("pendingNamingBadge"));
                session.Refresh(new PsdDocumentSnapshot("second", 100, 200, nodes));
                tree.SetDocument(session, "同ID新文档");
                tree.SetNamingSuggestions(new[] { new PsdNamingSuggestion(3, "NewDocument", "", false, true) });
                tree.SetSelectionById(new[] { 4 });
                Execute(priorDocumentMenu, "AI 命名建议/应用此子树");
                Execute(priorDocumentMenu, "AI 命名建议/丢弃此子树");
                yield return WaitForRows(tree, 1, 4);
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 4 }));
                Assert.That(requests, Is.Zero);
                Assert.That(applies, Is.Zero);
                Assert.That(discards, Is.Zero);

                tree.CollapseItem(1);
                yield return WaitForRows(tree, 1, 4);
                ClickElement(Row(tree, 1).Q<Button>("pendingNamingBadge"));
                tree.RemoveFromHierarchy();
                window.rootVisualElement.Add(tree);
                tree.SetSelectionById(new[] { 4 });
                yield return WaitForRows(tree, 1, 3, 4);
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 4 }));
                Assert.That(requests, Is.Zero, "移除/重新挂载不能恢复旧定位回调。");
                tree.CollapseItem(1);
                yield return WaitForRows(tree, 1, 4);
                ClickElement(Row(tree, 1).Q<Button>("pendingNamingBadge"));
                yield return WaitForRows(tree, 3);
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 3 }));
                Assert.That(requests, Is.EqualTo(1), "当前文档的新定位仍可正常工作。");
            }
            finally { window.Close(); }
        }

        private sealed class NamingClient : IPsdAiNamingClient
        {
            public IEnumerator Analyze(PsdAiNamingSnapshot snapshot, PsdAiRequestSettings settings,
                Action<IReadOnlyList<PsdAiSuggestion>> completed)
            {
                completed(snapshot.NodeKeys.Select((key, index) =>
                    new PsdAiSuggestion(key, "Draft" + index, "本地测试建议", false, "Image", PsdAiConfidence.High)).ToArray());
                return Array.Empty<object>().GetEnumerator();
            }
            public void Dispose() { }
        }

        private sealed class NamingPreview : IPsdAiPreviewProvider
        {
            public PsdAiPreviewResult Capture(PsdDocumentSnapshot document, IReadOnlyList<int> targets,
                PsdVisibilityState visibility, Func<string, Sprite> resolve)
                => new PsdAiPreviewResult(Array.Empty<PsdAiImage>(), Array.Empty<int>());
        }

        [UnityTest]
        public IEnumerator WindowNamingClicksSaveAndConsumeExactScopesWithoutChangingSelectionOrVisibility()
        {
            string guid = Guid.NewGuid().ToString("N");
            string namePath = PsdNodeNameRepository.GetConfigPath(guid);
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu;
            settings.Model = "glm-4.6v";
            settings.UseComponentPrefixes = true;
            settings.SuggestComponentUsages = false;
            settings.AutoPinAfterApply = false;
            var window = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
            try
            {
                window.ShowUtility();
                window.position = new Rect(100, 100, 1150, 650);
                yield return null;
                var tree = window.rootVisualElement.Q<PsdLayerTree>();
                var session = window.Session;
                session.Refresh(new PsdDocumentSnapshot(guid, 100, 200,
                    new[] { Layer(1, group: true), Layer(2, 1), Layer(3, 1), Layer(4) }));
                tree.SetDocument(session, "窗口点击集成测试");
                var visibility = session.CaptureVisibility();
                var export = session.CaptureExport();
                var windowType = typeof(PsdWorkbenchWindow);
                var refresh = (Action)Delegate.CreateDelegate(typeof(Action), window,
                    windowType.GetMethod("RefreshNamingSuggestions", BindingFlags.Instance | BindingFlags.NonPublic));
                window.AiNaming.Changed -= refresh;
                window.AiNaming.Dispose();
                var prefixes = new Dictionary<string, string> { ["Image"] = "Art", ["Button"] = "Action" };
                var controller = new PsdAiNamingController(session, _ => null, settings, new NamingClient(),
                    new NamingPreview(), () => prefixes, validationPrefixesProvider: () => prefixes);
                windowType.GetField("_aiController", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(window, controller);
                windowType.GetField("_assetGuid", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(window, guid);
                var panelField = windowType.GetField("_aiPanel", BindingFlags.Instance | BindingFlags.NonPublic);
                var oldPanel = (PsdAiNamingPanel)panelField.GetValue(window);
                var panelHost = oldPanel.parent;
                oldPanel.DraftChanged -= refresh;
                oldPanel.Dispose();
                oldPanel.RemoveFromHierarchy();
                var panel = new PsdAiNamingPanel(session, controller, () => session.SelectedIds,
                    () => window.DocumentRootSelected);
                panel.DraftChanged += refresh;
                panelHost.Add(panel);
                panelField.SetValue(window, panel);
                controller.Changed += refresh;
                tree.ExpandItem(1);
                yield return WaitForRows(tree, 1, 2, 3, 4);
                tree.SetSelectionById(new[] { 4 });

                int phase = 0;
                IEnumerator Suggest()
                {
                    controller.Start(new[] { 2, 3, 4 }, false);
                    double deadline = EditorApplication.timeSinceStartup + 5;
                    while (controller.IsBusy && EditorApplication.timeSinceStartup < deadline) yield return null;
                    Assert.That(controller.IsBusy, Is.False, controller.Error);
                    Assert.That(controller.Rows.Count(row => row.HasSuggestion), Is.EqualTo(3), controller.Error);
                    phase++;
                    foreach (var row in controller.Rows) row.SuggestedName = "Art_Action_Review" + phase + row.LayerId;
                    Assert.That(controller.CanApplyAll, Is.True, controller.Error);
                    yield return null;
                    yield return null;
                }
                void AssertBusinessState()
                {
                    Assert.That(tree.selectedIds, Is.EqualTo(new[] { 4 }));
                    Assert.That(session.SelectedIds, Is.EqualTo(new[] { 4 }));
                    Assert.That(window.DocumentRootSelected, Is.False);
                    Assert.That(session.CaptureVisibility().HiddenLayerIds, Is.EqualTo(visibility.HiddenLayerIds));
                    Assert.That(session.CaptureExport().ExcludedLayerIds, Is.EqualTo(export.ExcludedLayerIds));
                    Assert.That(session.DocumentVisible, Is.EqualTo(visibility.DocumentVisible));
                    Assert.That(session.GetNodeUsage(2), Is.Null);
                }

                yield return Suggest();
                var namesBeforeNavigation = session.CaptureNames();
                tree.CollapseItem(1);
                yield return WaitForRows(tree, 1, 4);
                Assert.That(Row(tree, 1).Q<Button>("pendingNamingBadge").text, Is.EqualTo("待审 2"));
                ClickElement(Row(tree, 1).Q<Button>("pendingNamingBadge"));
                yield return WaitForRows(tree, 2, 3, 4);
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 2 }));
                Assert.That(session.SelectedIds, Is.EqualTo(new[] { 2 }));
                Assert.That(panel.Q<VisualElement>("nodeDetails").userData, Is.EqualTo(2),
                    "待审定位必须打开目标后代的真实详情。");
                Assert.That(panel.Q<VisualElement>("nodeDetails").ClassListContains("ai-hidden"), Is.False);
                Assert.That(session.CaptureNames(), Is.EqualTo(namesBeforeNavigation));
                Assert.That(AssetDatabase.LoadMainAssetAtPath(namePath), Is.Null, "定位不能保存命名配置。");
                Assert.That(controller.Rows.Count(row => row.HasSuggestion), Is.EqualTo(3));
                tree.SetSelectionById(new[] { 4 });
                AssertBusinessState();
                Assert.That(Row(tree, 2).Q<Button>("applyRegularNamingSuggestion").enabledSelf, Is.True);
                ClickElement(Row(tree, 2).Q<Button>("applyRegularNamingSuggestion"));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Review12"), controller.Error);
                Assert.That(controller.Rows.Select(row => row.LayerId), Is.EquivalentTo(new[] { 3, 4 }));
                tree.CollapseItem(1);
                yield return WaitForRows(tree, 1, 4);
                Assert.That(Row(tree, 1).Q<Button>("pendingNamingBadge").text, Is.EqualTo("待审 1"),
                    "应用一项后，折叠祖先的计数必须立即减少。");
                tree.ExpandItem(1);
                yield return WaitForRows(tree, 3, 4);
                var discardChild = Row(tree, 3).Q<Button>("discardNamingSuggestion");
                Assert.That(discardChild.userData, Is.EqualTo(3));
                Assert.That(discardChild.enabledInHierarchy, Is.True,
                    $"丢弃按钮不可用：{controller.Status} / {controller.Error} / CanDiscard={controller.CanDiscard}");
                Assert.That(discardChild.worldBound.width, Is.GreaterThan(0));
                var picked = tree.panel.Pick(discardChild.worldBound.center);
                Assert.That(picked == discardChild || discardChild.Contains(picked), Is.True,
                    $"丢弃按钮不能被预览区遮挡：按钮 {discardChild.worldBound}，树 {tree.worldBound}");
                ClickElement(discardChild);
                Assert.That(session.GetNodeName(3), Is.EqualTo("节点3"));
                Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 4 }));
                tree.CollapseItem(1);
                yield return WaitForRows(tree, 1, 4);
                Assert.That(Row(tree, 1).Q<Button>("pendingNamingBadge").userData, Is.Null,
                    "丢弃最后一条后代建议后不保留空徽标。");
                ClickElement(Row(tree, 4).Q<Button>("applyNamingSuggestion"));
                Assert.That(session.GetNodeName(4), Is.EqualTo("Art_Action_Review14"));
                Assert.That(controller.Rows, Is.Empty);
                AssertBusinessState();

                yield return Suggest();
                controller.Rows.Single(row => row.LayerId == 3).SuggestedName = "";
                Assert.That(tree.Q<Button>("applyAllNamingSuggestions").enabledSelf, Is.False);
                Assert.That(Row(tree, 1).Q<Button>("applySubtreeNamingSuggestions").enabledSelf, Is.False);
                Assert.That(controller.Rows.Count(row => row.HasSuggestion), Is.EqualTo(3));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Review12"));
                controller.Rows.Single(row => row.LayerId == 3).SuggestedName = "Art_Action_Review23";
                tree.CollapseItem(1);
                yield return WaitForRows(tree, 1, 4);
                Assert.That(tree.Query<Toggle>("visibility").ToList().Any(toggle => Equals(toggle.userData, 2)), Is.False);
                ExecuteNamingScope(tree, 1, "AI 命名建议/应用此子树");
                Assert.That(session.GetNodeName(2), Is.EqualTo("Art_Action_Review22"));
                Assert.That(session.GetNodeName(3), Is.EqualTo("Art_Action_Review23"));
                Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 4 }));
                Assert.That(session.GetNodeName(4), Is.EqualTo("Art_Action_Review14"));
                AssertBusinessState();

                yield return Suggest();
                ExecuteNamingScope(tree, 1, "AI 命名建议/丢弃此子树");
                Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 4 }));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Art_Action_Review22"));
                ExecuteNamingScope(tree, tree.DocumentRootId, "AI 命名建议/应用此子树");
                Assert.That(controller.Rows, Is.Empty);
                Assert.That(session.GetNodeName(4), Is.EqualTo("Art_Action_Review34"),
                    "虚拟根应走全量应用，不能把虚拟ID交给真节点subtree。");
                AssertBusinessState();

                yield return Suggest();
                ExecuteNamingScope(tree, tree.DocumentRootId, "AI 命名建议/丢弃此子树");
                Assert.That(controller.Rows, Is.Empty);
                Assert.That(session.GetNodeName(4), Is.EqualTo("Art_Action_Review34"));
                AssertBusinessState();

                yield return Suggest();
                ClickElement(tree.Q<Button>("applyAllNamingSuggestions"));
                Assert.That(controller.Rows, Is.Empty);
                yield return null;
                Assert.That(tree.Q<Button>("applyAllNamingSuggestions").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(tree.Q<Button>("discardAllNamingSuggestions").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Art_Action_Review52"));
                Assert.That(session.GetNodeName(3), Is.EqualTo("Art_Action_Review53"));
                Assert.That(session.GetNodeName(4), Is.EqualTo("Art_Action_Review54"));
                AssertBusinessState();

                yield return Suggest();
                ClickElement(tree.Q<Button>("discardAllNamingSuggestions"));
                Assert.That(controller.Rows, Is.Empty);
                yield return null;
                Assert.That(tree.Q<Button>("applyAllNamingSuggestions").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(tree.Q<Button>("discardAllNamingSuggestions").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Art_Action_Review52"));
                Assert.That(session.GetNodeName(3), Is.EqualTo("Art_Action_Review53"));
                Assert.That(session.GetNodeName(4), Is.EqualTo("Art_Action_Review54"));
                AssertBusinessState();

                yield return Suggest();
                Assert.That(session.SetNodeNames(new Dictionary<int, string> { [1] = "外部改名使建议过期" }), Is.True);
                Assert.That(controller.IsStale, Is.True);
                tree.CollapseItem(1);
                yield return WaitForRows(tree, 1, 4);
                Assert.That(Row(tree, 1).Q<Button>("pendingNamingBadge").text, Is.EqualTo("待审 2"),
                    "真实控制器的stale建议仍计入待审后代。");
                var staleMenu = OpenMenu(tree, 1);
                Assert.That(staleMenu.MenuItems().OfType<DropdownMenuAction>()
                    .Single(action => action.name == "AI 命名建议/应用此子树").status,
                    Is.EqualTo(DropdownMenuAction.Status.Disabled));
                Assert.That(staleMenu.MenuItems().OfType<DropdownMenuAction>()
                    .Single(action => action.name == "AI 命名建议/丢弃此子树").status,
                    Is.EqualTo(DropdownMenuAction.Status.Normal));
                tree.SetSelectionById(new[] { 4 });
                Execute(staleMenu, "AI 命名建议/丢弃此子树");
                Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 4 }));
                Assert.That(Row(tree, 1).Q<Button>("pendingNamingBadge").userData, Is.Null);
                ExecuteNamingScope(tree, tree.DocumentRootId, "AI 命名建议/丢弃此子树");
                Assert.That(controller.Rows, Is.Empty);
                AssertBusinessState();
            }
            finally
            {
                window.Close();
                UnityEngine.Object.DestroyImmediate(settings);
                var config = AssetDatabase.LoadMainAssetAtPath(namePath);
                if (config != null) Undo.ClearUndo(config);
                AssetDatabase.DeleteAsset(namePath);
            }
        }

        [UnityTest]
        public IEnumerator WindowNamePinCommandsAreOwnOnlyAtomicUndoableAndRespectExportWithoutChangingSelection()
        {
            string guid = Guid.NewGuid().ToString("N");
            var window = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
            try
            {
                window.ShowUtility();
                window.position = new Rect(100, 100, 1100, 650);
                yield return null;
                typeof(PsdWorkbenchWindow).GetField("_assetGuid", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(window, guid);
                var session = window.Session;
                var nodes = new[] { Layer(1, group: true), Layer(2, 1), Layer(3, 1), Layer(4),
                    new PsdNode(5, 1, "未导入节点", false, false, false, false, "", default, 5) };
                session.Refresh(new PsdDocumentSnapshot(guid, 100, 200, nodes));
                var tree = window.rootVisualElement.Q<PsdLayerTree>();
                tree.SetDocument(session, "固定名称测试");
                tree.ExpandAll();
                session.SetNodeVisible(2, false);
                session.SetNodeExportable(3, false);
                var visibility = session.CaptureVisibility();
                var export = session.CaptureExport();
                var kinds = session.Document.Nodes.Select(node => node.SourceKind).ToArray();
                yield return WaitForRows(tree, 1, 2, 3, 4, 5);
                tree.SetSelectionById(new[] { 1 });
                Undo.IncrementCurrentGroup();
                Execute(OpenMenu(tree, 1), "固定名称");
                Undo.FlushUndoRecordObjects();
                Undo.IncrementCurrentGroup();
                yield return null;
                Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 1 }));
                Assert.That(Row(tree, 1).Q<Button>("namePin").resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                Assert.That(Row(tree, 2).Q<Button>("namePin").resolvedStyle.display, Is.EqualTo(DisplayStyle.None),
                    "固定分组不继承给子节点。");
                Undo.PerformUndo();
                yield return null;
                Assert.That(session.CaptureNames().PinnedIds, Is.Empty);
                Assert.That(Row(tree, 1).Q<Button>("namePin").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Undo.PerformRedo();
                yield return null;
                Assert.That(session.IsNodeNamePinned(1), Is.True);
                Assert.That(Row(tree, 1).Q<Button>("namePin").resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                tree.SetSelectionById(new[] { 2, 4 });
                var pin = Row(tree, 1).Q<Button>("namePin");
                Assert.That(pin.tooltip, Does.Contain("停止").And.Contain("不继承"));
                Assert.That(pin.worldBound.width, Is.EqualTo(18).Within(1));
                ClickElement(pin);
                Assert.That(session.CaptureNames().PinnedIds, Is.Empty);
                Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 2, 4 }));
                Assert.That(session.SelectedIds, Is.EquivalentTo(new[] { 2, 4 }));

                tree.SetSelectionById(new[] { 2, 4 });
                Execute(OpenMenu(tree, 2), "固定名称");
                Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 2, 4 }));
                Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 2, 4 }));
                var mixedMenu = OpenMenu(tree, 1);
                tree.SetSelectionById(new[] { 2, 4 });
                Assert.That(mixedMenu.MenuItems().OfType<DropdownMenuAction>()
                    .Single(action => action.name == "取消固定此子树名称").status, Is.EqualTo(DropdownMenuAction.Status.Normal));
                Undo.FlushUndoRecordObjects();
                Undo.IncrementCurrentGroup();
                Execute(mixedMenu, "固定此子树名称");
                Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 1, 2, 4, 5 }),
                    "子树包括隐藏和未独立导入的布局节点，但不包括排除导出的节点。");
                Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 2, 4 }), "命令不能改动菜单打开后的选择。");
                Undo.FlushUndoRecordObjects();
                Undo.IncrementCurrentGroup();
                Undo.PerformUndo();
                yield return null;
                Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 2, 4 }),
                    "一次 Undo 必须撤销整个子树固定批次，保留先前的混合固定状态。");
                Undo.PerformRedo();
                yield return null;
                Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 1, 2, 4, 5 }));
                var unpinSubtree = OpenMenu(tree, 1);
                tree.SetSelectionById(new[] { 2, 4 });
                Execute(unpinSubtree, "取消固定此子树名称");
                Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 4 }),
                    "子树操作不应扩大到所选的其它根。");
                Execute(OpenMenu(tree, tree.DocumentRootId), "固定此子树名称");
                Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 1, 2, 4, 5 }));
                Assert.That(session.IsNodeNamePinned(tree.DocumentRootId), Is.False);
                yield return null;
                Assert.That(Row(tree, tree.DocumentRootId).Q<Button>("namePin").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(window.DocumentRootSelected, Is.True);
                Assert.That(session.SelectedIds, Is.Empty);
                Execute(OpenMenu(tree, tree.DocumentRootId), "取消固定名称");
                Assert.That(session.CaptureNames().PinnedIds, Is.Empty);
                Assert.That(window.DocumentRootSelected, Is.True);
                Assert.That(session.CaptureVisibility().HiddenLayerIds, Is.EqualTo(visibility.HiddenLayerIds));
                Assert.That(session.DocumentVisible, Is.EqualTo(visibility.DocumentVisible));
                Assert.That(session.CaptureExport().ExcludedLayerIds, Is.EqualTo(export.ExcludedLayerIds));
                Assert.That(session.Document.Nodes.Select(node => node.SourceKind), Is.EqualTo(kinds));
                Assert.That(session.CaptureNames().Overrides, Is.Empty);
            }
            finally
            {
                window.Close();
                foreach (string path in new[] { PsdNodeNameRepository.GetConfigPath(guid), PsdVisibilityRepository.GetConfigPath(guid) })
                {
                    var config = AssetDatabase.LoadMainAssetAtPath(path);
                    if (config != null) Undo.ClearUndo(config);
                    AssetDatabase.DeleteAsset(path);
                }
            }
        }

        [UnityTest]
        public IEnumerator MultiRootPinMenusSnapshotEligibleSubtreeUnionDeduplicateAndUndoAsOneBatch()
        {
            string guid = Guid.NewGuid().ToString("N");
            var window = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
            try
            {
                window.ShowUtility();
                window.position = new Rect(100, 100, 1100, 650);
                yield return null;
                typeof(PsdWorkbenchWindow).GetField("_assetGuid", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(window, guid);
                var session = window.Session;
                var nodes = new[] { Layer(1, group: true), Layer(2, 1), Layer(3, 1, group: true), Layer(4, 3),
                    Layer(5, group: true), Layer(6, 5),
                    new PsdNode(7, 5, "未独立导入布局", false, false, false, false, "", default, 7), Layer(8) };
                session.Refresh(new PsdDocumentSnapshot(guid, 100, 200, nodes));
                session.SetNodesExportable(new[] { 3, 6 }, false);
                var tree = window.rootVisualElement.Q<PsdLayerTree>();
                tree.SetDocument(session, "多根子树固定");
                tree.ExpandAll();
                int[] payload = null;
                int commands = 0;
                tree.NamesPinnedChanged += (ids, _) => { payload = ids.ToArray(); commands++; };
                yield return WaitForRows(tree, 1, 2, 3, 4, 5, 6, 7, 8);
                tree.SetSelectionById(new[] { 1, 5 });
                var menu = OpenMenu(tree, 1);
                Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 1, 5 }), "右键已选根必须保留另一个根。");
                Assert.That(menu.MenuItems().OfType<DropdownMenuAction>().Select(action => action.name),
                    Does.Contain("固定所选子树名称").And.Contain("取消固定所选子树名称"));
                tree.SetSelectionById(new[] { 8 });
                Undo.FlushUndoRecordObjects();
                Undo.IncrementCurrentGroup();
                Execute(menu, "固定所选子树名称");
                Undo.FlushUndoRecordObjects();
                Undo.IncrementCurrentGroup();
                Assert.That(commands, Is.EqualTo(1));
                Assert.That(payload, Is.EquivalentTo(new[] { 1, 2, 5, 7 }),
                    "两个根的后代取并集，排除自身不导出、祖先不导出的节点，保留未独立导入的布局节点。");
                Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(payload));
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 8 }), "执行菜单不得读取或改写打开后的选择。");
                Assert.That(session.SelectedIds, Is.EqualTo(new[] { 8 }));
                yield return null;
                Assert.That(Row(tree, 4).Q<Button>("namePin").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(Row(tree, 7).Q<Button>("namePin").resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                Undo.PerformUndo();
                yield return null;
                Assert.That(session.CaptureNames().PinnedIds, Is.Empty, "一次 Undo 撤销两个根的完整固定批次。");
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 8 }));
                Assert.That(session.SelectedIds, Is.EqualTo(new[] { 8 }));
                Undo.PerformRedo();
                yield return null;
                Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 1, 2, 5, 7 }));
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 8 }));
                Assert.That(session.SelectedIds, Is.EqualTo(new[] { 8 }));
                tree.SetSelectionById(new[] { 1, 5 });
                var unpin = OpenMenu(tree, 5);
                tree.SetSelectionById(new[] { 8 });
                Execute(unpin, "取消固定所选子树名称");
                Assert.That(session.CaptureNames().PinnedIds, Is.Empty);
                Assert.That(payload, Is.EquivalentTo(new[] { 1, 2, 5, 7 }));
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 8 }));
                tree.SetSelectionById(new[] { 1, 2, 5 });
                var overlapping = OpenMenu(tree, 2);
                tree.SetSelectionById(new[] { 8 });
                Execute(overlapping, "固定所选子树名称");
                Assert.That(commands, Is.EqualTo(3));
                Assert.That(payload, Is.EquivalentTo(new[] { 1, 2, 5, 7 }));
                Assert.That(payload.Length, Is.EqualTo(payload.Distinct().Count()), "重叠根只能在命令中出现一次。");
                Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 1, 2, 5, 7 }));
                Assert.That(session.IsNodeNamePinned(8), Is.False, "子树并集不能扩大到未选根。");
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 8 }));
                Assert.That(session.SelectedIds, Is.EqualTo(new[] { 8 }));
            }
            finally
            {
                window.Close();
                foreach (string path in new[] { PsdNodeNameRepository.GetConfigPath(guid), PsdVisibilityRepository.GetConfigPath(guid) })
                {
                    var config = AssetDatabase.LoadMainAssetAtPath(path);
                    if (config != null) Undo.ClearUndo(config);
                    AssetDatabase.DeleteAsset(path);
                }
            }
        }

        [UnityTest]
        public IEnumerator ExcludedPinMenusDisableNewPinsButCanRemoveInactiveRawPinsAndHideTheirIcons()
        {
            var host = ScriptableObject.CreateInstance<TreeHostWindow>();
            try
            {
                host.ShowUtility();
                host.position = new Rect(100, 100, 900, 450);
                host.rootVisualElement.styleSheets.Add(AssetDatabase.LoadAssetAtPath<StyleSheet>(
                    "Assets/PsdUiWorkbench/Editor/Presentation/PsdWorkbenchWindow.uss"));
                var session = new PsdSession();
                session.Refresh(new PsdDocumentSnapshot("inactive-pin-menu", 100, 200,
                    new[] { Layer(1, group: true), Layer(2, 1), Layer(3, 1), Layer(4) }));
                session.SetNodesNamePinned(new[] { 1, 2, 3, 4 }, true);
                session.SetNodesExportable(new[] { 1, 4 }, false);
                var tree = new PsdLayerTree();
                host.rootVisualElement.Add(tree);
                tree.SetDocument(session, "暂停固定");
                tree.NamesPinnedChanged += (ids, pinned) => { session.SetNodesNamePinned(ids, pinned); tree.RefreshItems(); };
                tree.ExpandAll();
                tree.SetNamingSuggestions(new[] { new PsdNamingSuggestion(2, "UnsafeExcludedDraft", "", false, true) });
                yield return WaitForRows(tree, tree.DocumentRootId, 1, 2, 3, 4);
                foreach (int id in new[] { 1, 2, 3, 4 })
                {
                    Assert.That(session.CaptureNames().IsPinned(id), Is.True);
                    Assert.That(session.IsNodeNamePinned(id), Is.False);
                    Assert.That(Row(tree, id).Q<Button>("namePin").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                    Assert.That(Row(tree, id).Q<Button>("namePin").userData, Is.Null);
                }
                Assert.That(Row(tree, 2).Q<Button>("applyNamingSuggestion").enabledSelf, Is.False,
                    "没有有效固定的排除节点也不能应用遗留 AI 建议。");
                var allExcluded = OpenMenu(tree, tree.DocumentRootId);
                foreach (string label in new[] { "固定名称", "固定此子树名称" })
                    Assert.That(allExcluded.MenuItems().OfType<DropdownMenuAction>().Single(action => action.name == label).status,
                        Is.EqualTo(DropdownMenuAction.Status.Disabled));
                Assert.That(allExcluded.MenuItems().OfType<DropdownMenuAction>()
                    .Single(action => action.name == "取消固定此子树名称").status, Is.EqualTo(DropdownMenuAction.Status.Normal));
                tree.SetSelectionById(new[] { 1, 2 });
                var excluded = OpenMenu(tree, 2);
                foreach (string label in new[] { "固定名称", "固定所选子树名称" })
                    Assert.That(excluded.MenuItems().OfType<DropdownMenuAction>().Single(action => action.name == label).status,
                        Is.EqualTo(DropdownMenuAction.Status.Disabled));
                Assert.That(excluded.MenuItems().OfType<DropdownMenuAction>()
                    .Single(action => action.name == "取消固定名称").status, Is.EqualTo(DropdownMenuAction.Status.Normal));
                Execute(excluded, "取消固定所选子树名称");
                Assert.That(session.CaptureNames().PinnedIds, Is.EqualTo(new[] { 4 }),
                    "明确取消必须能清除被排除父节点下的历史 raw pin，且不波及其它根。");
                Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 1, 2 }));
                session.SetNodesExportable(new[] { 1, 4 }, true);
                tree.RefreshItems();
                yield return null;
                Assert.That(Row(tree, 2).Q<Button>("namePin").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                Assert.That(Row(tree, 4).Q<Button>("namePin").resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex),
                    "未明确取消的历史固定应在恢复导出后重新显示。");
                session.SetNodeExportable(4, false);
                tree.RefreshItems();
                yield return null;
                Execute(OpenMenu(tree, 4), "取消固定名称");
                Assert.That(session.CaptureNames().PinnedIds, Is.Empty);
            }
            finally { host.Close(); }
        }

        [UnityTest]
        public IEnumerator PinChipsResetAcrossVirtualizationAndOldMenusCannotMutateNewContextsOrDocuments()
        {
            var host = ScriptableObject.CreateInstance<TreeHostWindow>();
            try
            {
                host.ShowUtility();
                host.position = new Rect(100, 100, 900, 350);
                host.rootVisualElement.styleSheets.Add(AssetDatabase.LoadAssetAtPath<StyleSheet>(
                    "Assets/PsdUiWorkbench/Editor/Presentation/PsdWorkbenchWindow.uss"));
                var session = new PsdSession();
                var nodes = new[] { Layer(1, group: true), Layer(2, 1), Layer(3, 1) }
                    .Concat(Enumerable.Range(4, 70).Select(id => Layer(id))).ToArray();
                session.Refresh(new PsdDocumentSnapshot("pin-first", 100, 200, nodes));
                session.SetNodesNamePinned(new[] { 1, 2 }, true);
                var tree = new PsdLayerTree();
                tree.style.height = 180;
                tree.style.flexBasis = 180;
                tree.style.flexGrow = 0;
                tree.style.flexShrink = 0;
                host.rootVisualElement.Add(tree);
                tree.SetDocument(session, "固定虚拟化");
                tree.NamesPinnedChanged += (ids, pinned) => { session.SetNodesNamePinned(ids, pinned); tree.RefreshItems(); };
                int activations = 0, exports = 0, renames = 0, requests = 0;
                tree.NodesVisibilityChanged += (_, __) => activations++;
                tree.NodesExportChanged += (_, __) => exports++;
                tree.RenameRequested += _ => renames++;
                tree.AiNamingRequested += (_, __) => requests++;
                tree.ExpandAll();
                tree.SetNamingSuggestions(new[] { new PsdNamingSuggestion(2, "FixedDraft", "", false, true),
                    new PsdNamingSuggestion(3, "EditableDraft", "", false, true) });
                yield return WaitForRows(tree, 1, 2, 3);
                Assert.That(Row(tree, 2).Q<Button>("applyNamingSuggestion").enabledSelf, Is.False);
                Assert.That(Row(tree, 3).Q<Button>("applyNamingSuggestion").enabledSelf, Is.True);
                Assert.That(Row(tree, 2).Q<Button>("namePin").userData, Is.EqualTo(2));
                var oldMenu = OpenMenu(tree, 3);
                session.SetNodeAnnotation(3, "改变上下文");
                Execute(oldMenu, "固定名称");
                Assert.That(session.IsNodeNamePinned(3), Is.False, "同文档不同上下文的旧菜单也必须失效。");
                tree.ScrollToItemById(73);
                yield return WaitForRows(tree, 73);
                Assert.That(Row(tree, 73).Q<Button>("namePin").userData, Is.Null);
                Assert.That(Row(tree, 73).Q<Button>("namePin").tooltip, Is.Empty);
                tree.ScrollToItemById(2);
                yield return WaitForRows(tree, 2, 3);
                Assert.That(Row(tree, 2).Q<Button>("namePin").userData, Is.EqualTo(2));
                var column = tree.columns["layerName"];
                var recycled = column.makeCell();
                host.rootVisualElement.Add(recycled);
                int index = Enumerable.Range(0, nodes.Length + 1).Single(value => tree.GetIdForIndex(value) == 2);
                column.bindCell(recycled, index);
                column.unbindCell(recycled, index);
                var pin = recycled.Q<Button>("namePin");
                Assert.That(pin.userData, Is.Null);
                Assert.That(pin.text, Is.Empty);
                Assert.That(pin.tooltip, Is.Empty);
                Assert.That(pin.enabledSelf, Is.False);
                Assert.That(pin.ClassListContains("layer-naming-hidden"), Is.True);
                using (var submit = NavigationSubmitEvent.GetPooled()) { submit.target = pin; pin.SendEvent(submit); }
                Assert.That(session.IsNodeNamePinned(2), Is.True);
                recycled.RemoveFromHierarchy();
                var previousDocument = OpenMenu(tree, 2);
                session.Refresh(new PsdDocumentSnapshot("pin-second", 100, 200, nodes));
                tree.SetDocument(session, "同ID新文档");
                Execute(previousDocument, "取消固定名称");
                Execute(previousDocument, "设为不激活");
                Execute(previousDocument, "设为不导出");
                Execute(previousDocument, "重命名…");
                Execute(previousDocument, "AI 命名/分析所选节点");
                Assert.That(session.CaptureNames().PinnedIds, Is.Empty);
                Assert.That(activations + exports + renames + requests, Is.Zero,
                    "旧菜单的既有命令也不能跨文档误操作。");
            }
            finally { host.Close(); }
        }

        private static void ClickElement(VisualElement element)
        {
            var input = new Event { type = EventType.MouseDown, button = 0, clickCount = 1, mousePosition = element.worldBound.center };
            using (var down = PointerDownEvent.GetPooled(input)) element.SendEvent(down);
            input.type = EventType.MouseUp;
            using (var up = PointerUpEvent.GetPooled(input)) element.SendEvent(up);
        }


        public sealed class TreeHostWindow : EditorWindow
        {
            public void CreateGUI()
            {
                rootVisualElement.style.flexGrow = 1;
            }
        }

        private static IEnumerator WaitForRows(PsdLayerTree tree, params int[] ids)
        {
            double deadline = EditorApplication.timeSinceStartup + 5;
            while (!ids.All(id => tree.Query<Toggle>("visibility").ToList().Any(toggle => toggle.userData is int value && value == id)) &&
                EditorApplication.timeSinceStartup < deadline)
            {
                tree.MarkDirtyRepaint();
                EditorApplication.QueuePlayerLoopUpdate();
                yield return null;
            }
            // 可见行已创建不代表世界坐标已完成；鼠标事件必须等布局稳定。
            yield return null;
            yield return null;
            Assert.That(ids.All(id => tree.Query<Toggle>("visibility").ToList().Any(toggle => toggle.userData is int value && value == id)),
                Is.True, $"节点行在布局后仍未进入可视区域：布局 {tree.layout}，已附加 {tree.panel != null}，当前行 " +
                    string.Join(",", tree.Query<Toggle>().ToList().Select(toggle => $"{toggle.name}:{toggle.userData}")));
        }

        private static VisualElement Row(PsdLayerTree tree, int id)
            => tree.Query<Toggle>("visibility").ToList().First(toggle => toggle.userData is int value && value == id).parent;

        private static void ClickRow(PsdLayerTree tree, int id, EventModifiers modifiers = EventModifiers.None)
        {
            var row = Row(tree, id);
            var input = new Event { type = EventType.MouseDown, button = 0, clickCount = 1, mousePosition = row.worldBound.center, modifiers = modifiers };
            using (var down = PointerDownEvent.GetPooled(input)) row.SendEvent(down);
            input.type = EventType.MouseUp;
            using (var up = PointerUpEvent.GetPooled(input)) row.SendEvent(up);
        }

        private static DropdownMenu OpenMenu(PsdLayerTree tree, int id)
        {
            var row = Row(tree, id);
            DropdownMenu menu = null;
            EventCallback<ContextualMenuPopulateEvent> capture = evt =>
            {
                menu = new DropdownMenu();
                menu.MenuItems().AddRange(evt.menu.MenuItems());
                evt.menu.ClearItems();
            };
            row.RegisterCallback(capture);
            try
            {
                using (var down = PointerDownEvent.GetPooled(new Event { type = EventType.MouseDown, button = 1, clickCount = 1, mousePosition = row.worldBound.center }))
                    row.SendEvent(down);
                using (var up = PointerUpEvent.GetPooled(new Event { type = EventType.MouseUp, button = 1, clickCount = 1, mousePosition = row.worldBound.center }))
                    row.SendEvent(up);
                Assert.That(menu, Is.Not.Null, "鼠标右键必须实际触发节点菜单。");
                menu.PrepareForDisplay(null);
                return menu;
            }
            finally { row.UnregisterCallback(capture); }
        }

        private static void ExecuteNamingScope(PsdLayerTree tree, int id, string name)
        {
            var selected = tree.selectedIds.ToArray();
            var menu = OpenMenu(tree, id);
            // 菜单打开本身遵循右键选择规则；命令必须只操作右键节点，不扩大到当前多选。
            tree.SetSelectionById(selected);
            Execute(menu, name);
        }

        private static void Execute(DropdownMenu menu, string name)
        {
            var action = menu.MenuItems().OfType<DropdownMenuAction>().Single(item => item.name == name);
            Assert.That(action.status & DropdownMenuAction.Status.Disabled, Is.EqualTo(DropdownMenuAction.Status.None));
            action.Execute();
        }
    }
}
