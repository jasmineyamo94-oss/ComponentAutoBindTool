using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Presentation;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdLayerNavigationTests
    {
        private const string HighlightClass = "layer-navigation-highlight";

        private static PsdNode Node(int id, int? parent = null, bool group = false)
            => new PsdNode(id, parent, "导航节点" + id, group, true, true, false,
                group ? "" : "sprite" + id, group ? default : new PixelRect(0, 0, 20, 20), id,
                group ? PsdLayerKind.Group : PsdLayerKind.NonText);

        private static PsdDocumentSnapshot Document(string guid = "navigation")
            => new PsdDocumentSnapshot(guid, 200, 200,
                new[] { Node(1, group: true), Node(2, 1, true), Node(3, 2, true), Node(4, 3),
                    Node(5, group: true), Node(6, 5) }
                    .Concat(Enumerable.Range(10, 100).Select(id => Node(id))));

        private sealed class DocumentSource : IPsdDocumentSource
        {
            private readonly PsdDocumentSnapshot _document;
            public DocumentSource(PsdDocumentSnapshot document) { _document = document; }
            public PsdLoadResult Load(string assetGuid) => new PsdLoadResult(_document, "内存导航文档");
        }

        public sealed class Host : EditorWindow { }

        private sealed class Fixture : IDisposable
        {
            public readonly Host Window;
            public readonly PsdSession Session;
            public readonly PsdLayerTree Tree;

            public Fixture()
            {
                Window = ScriptableObject.CreateInstance<Host>();
                Window.ShowUtility();
                Window.position = new Rect(200, 150, 700, 420);
                Window.rootVisualElement.styleSheets.Add(AssetDatabase.LoadAssetAtPath<StyleSheet>(
                    "Assets/PsdUiWorkbench/Editor/Presentation/PsdWorkbenchWindow.uss"));
                Session = new PsdSession();
                Session.Load(new DocumentSource(Document()), "navigation");
                Tree = new PsdLayerTree();
                Tree.style.height = 240;
                Tree.style.flexShrink = 0;
                Window.rootVisualElement.Add(Tree);
                Tree.SetDocument(Session, "导航测试");
                Tree.selectionChanged += values =>
                {
                    var ids = values.OfType<PsdNode>().Select(node => node.Id).ToArray();
                    Session.SelectMany(ids, ids.Length > 0 ? (int?)ids[ids.Length - 1] : null);
                };
            }

            public void Dispose() { Window.Close(); }
        }

        [UnityTest]
        public IEnumerator RevealExpandsEveryAncestorAndSelectsExactTargetsWithPrimaryWithoutChangingFlags()
        {
            using (var fixture = new Fixture())
            {
                var tree = fixture.Tree;
                var session = fixture.Session;
                session.SetNodeVisible(1, false);
                session.SetNodesExportable(new[] { 3, 6 }, false);
                session.SetDocumentVisible(false);
                var visibility = session.CaptureVisibility();
                var export = session.CaptureExport();
                long context = session.ContextVersion;
                tree.CollapseAll();
                yield return null;

                Assert.That(tree.RevealNodes(new[] { 4, 6, 100 }, 4), Is.True);
                foreach (int ancestor in new[] { tree.DocumentRootId, 1, 2, 3, 5 })
                    Assert.That(tree.IsExpanded(ancestor), Is.True, "必须展开全部目标的祖先。");
                Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 4, 6, 100 }));
                Assert.That(session.SelectedIds, Is.EquivalentTo(new[] { 4, 6, 100 }));
                Assert.That(session.SelectedId, Is.EqualTo(4));
                Assert.That(tree.LocatedNodeIds, Is.EqualTo(new[] { 4, 6, 100 }));
                yield return Visible(tree, 4);
                var row = Row(tree, 4);
                Assert.That(row.ClassListContains(HighlightClass), Is.True);
                Assert.That(row.ClassListContains("layer-hidden"), Is.True);
                Assert.That(row.Q<Label>("name").resolvedStyle.opacity, Is.EqualTo(1f));
                Assert.That(session.CaptureVisibility().DocumentVisible, Is.EqualTo(visibility.DocumentVisible));
                Assert.That(session.CaptureVisibility().HiddenLayerIds, Is.EqualTo(visibility.HiddenLayerIds));
                Assert.That(session.CaptureExport().ExcludedLayerIds, Is.EqualTo(export.ExcludedLayerIds));
                Assert.That(session.ContextVersion, Is.EqualTo(context));
            }
        }

        [UnityTest]
        public IEnumerator InvalidRequestsAreAtomicAndDoNotReplaceExistingSelectionOrHighlight()
        {
            using (var fixture = new Fixture())
            {
                var tree = fixture.Tree;
                Assert.That(tree.RevealNodes(new[] { 4 }), Is.True);
                tree.CollapseAll();
                var snapshot = tree.LocatedNodeIds;
                var selection = tree.selectedIds.ToArray();
                Assert.That(tree.RevealNodes(null), Is.False);
                Assert.That(tree.RevealNodes(new int[0]), Is.False);
                Assert.That(tree.RevealNodes(new[] { 6, 9999 }), Is.False);
                Assert.That(tree.RevealNodes(new[] { 6 }, 4), Is.False);
                Assert.That(tree.RevealNodes(new[] { tree.DocumentRootId }), Is.False);
                Assert.That(tree.selectedIds, Is.EqualTo(selection));
                Assert.That(tree.LocatedNodeIds, Is.SameAs(snapshot));
                Assert.That(tree.IsExpanded(tree.DocumentRootId), Is.False);
                yield return null;
            }
        }

        [UnityTest]
        public IEnumerator FirstTargetIsDefaultPrimaryAndNewNavigationReplacesOldSnapshot()
        {
            using (var fixture = new Fixture())
            {
                var tree = fixture.Tree;
                Assert.That(tree.RevealNodes(new[] { 4, 4 }), Is.True);
                var previous = tree.LocatedNodeIds;
                Assert.That(tree.RevealNodes(new[] { 6, 100, 6 }), Is.True);
                Assert.That(tree.LocatedNodeIds, Is.EqualTo(new[] { 6, 100 }));
                Assert.That(previous, Is.EqualTo(new[] { 4 }), "已返回的只读快照不随下一次定位变化。");
                Assert.That(fixture.Session.SelectedId, Is.EqualTo(6));
                yield return Visible(tree, 6);
                Assert.That(Row(tree, 6).ClassListContains(HighlightClass), Is.True);
                Assert.That(tree.Query<VisualElement>(className: HighlightClass).ToList()
                    .All(element => element.userData is int id && tree.LocatedNodeIds.Contains(id)), Is.True);
                Assert.That(tree.RevealNodes(new[] { 4 }, highlight: false), Is.True);
                Assert.That(tree.LocatedNodeIds, Is.Empty);
                Assert.That(tree.Query<VisualElement>(className: HighlightClass).ToList(), Is.Empty);
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 4 }));
            }
        }

        [UnityTest]
        public IEnumerator OldExpiryCannotClearNewHighlightAndExpiryKeepsNormalSelection()
        {
            using (var fixture = new Fixture())
            {
                var tree = fixture.Tree;
                Assert.That(tree.RevealNodes(new[] { 4 }), Is.True);
                yield return Delay(0.9);
                Assert.That(tree.RevealNodes(new[] { 6 }), Is.True);
                yield return Visible(tree, 6);
                yield return Delay(0.75);
                Assert.That(tree.LocatedNodeIds, Is.EqualTo(new[] { 6 }));
                Assert.That(Row(tree, 6).ClassListContains(HighlightClass), Is.True);
                yield return Until(() => tree.LocatedNodeIds.Count == 0, "高亮应在约 1.5 秒后移除。");
                Assert.That(tree.Query<VisualElement>(className: HighlightClass).ToList(), Is.Empty);
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 6 }));
                Assert.That(fixture.Session.SelectedId, Is.EqualTo(6));
            }
        }

        [UnityTest]
        public IEnumerator RecycledNameCellsNeverCarryAnotherNodesHighlight()
        {
            using (var fixture = new Fixture())
            {
                var tree = fixture.Tree;
                Assert.That(tree.RevealNodes(new[] { 4 }), Is.True);
                yield return Visible(tree, 4);
                var column = tree.columns["layerName"];
                var cell = column.makeCell();
                int targetIndex = tree.viewController.GetIndexForId(4);
                int otherIndex = tree.viewController.GetIndexForId(100);
                column.bindCell(cell, targetIndex);
                Assert.That(cell.ClassListContains(HighlightClass), Is.True);
                column.unbindCell(cell, targetIndex);
                Assert.That(cell.ClassListContains(HighlightClass), Is.False);
                Assert.That(cell.userData, Is.Null);
                column.bindCell(cell, otherIndex);
                Assert.That(cell.ClassListContains(HighlightClass), Is.False);
                column.unbindCell(cell, otherIndex);
                tree.ScrollToItemById(100);
                yield return Visible(tree, 100);
                Assert.That(Row(tree, 100).ClassListContains(HighlightClass), Is.False);
                Assert.That(tree.Query<VisualElement>(className: HighlightClass).ToList()
                    .All(element => element.userData is int id && tree.LocatedNodeIds.Contains(id)), Is.True);
                Assert.That(tree.RevealNodes(new[] { 4 }), Is.True);
                yield return Visible(tree, 4);
                Assert.That(Row(tree, 4).ClassListContains(HighlightClass), Is.True);
            }
        }

        [UnityTest]
        public IEnumerator ReplacedDocumentRejectsOldTreeAndSetDocumentCancelsDeferredScroll()
        {
            using (var fixture = new Fixture())
            {
                var tree = fixture.Tree;
                tree.ExpandAll();
                yield return Visible(tree, 4);
                Assert.That(tree.RevealNodes(new[] { 100 }), Is.True);
                var selected = tree.selectedIds.ToArray();
                fixture.Session.Load(new DocumentSource(Document("replacement")), "replacement");
                Assert.That(tree.RevealNodes(new[] { 6 }), Is.False, "未重新绑定的旧树不得定位新文档同号节点。");
                Assert.That(tree.selectedIds, Is.EqualTo(selected));
                tree.SetDocument(fixture.Session, "新文档");
                Assert.That(tree.LocatedNodeIds, Is.Empty);
                tree.ExpandAll();
                tree.SetSelectionById(new[] { 4 });
                tree.ScrollToItemById(4);
                yield return Visible(tree, 4);
                yield return Delay(0.1);
                Assert.That(IsVisible(tree, 4), Is.True);
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 4 }));
                Assert.That(tree.Query<VisualElement>(className: HighlightClass).ToList(), Is.Empty);
            }
        }

        [UnityTest]
        public IEnumerator ContextChangeCancelsSecondScrollEvenWhenDocumentInstanceIsUnchanged()
        {
            using (var fixture = new Fixture())
            {
                var tree = fixture.Tree;
                tree.ExpandAll();
                yield return Visible(tree, 4);
                Assert.That(tree.RevealNodes(new[] { 100 }), Is.True);
                fixture.Session.SetNodeAnnotation(4, "使当前上下文过期");
                tree.ScrollToItemById(4);
                yield return Visible(tree, 4);
                yield return Delay(0.1);
                Assert.That(IsVisible(tree, 4), Is.True);
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 100 }));
            }
        }

        [UnityTest]
        public IEnumerator DetachClearsHighlightAndCancelsDeferredScrollAfterReattach()
        {
            using (var fixture = new Fixture())
            {
                var tree = fixture.Tree;
                tree.ExpandAll();
                yield return Visible(tree, 4);
                Assert.That(tree.RevealNodes(new[] { 100 }), Is.True);
                tree.RemoveFromHierarchy();
                Assert.That(tree.LocatedNodeIds, Is.Empty);
                Assert.That(tree.Query<VisualElement>(className: HighlightClass).ToList(), Is.Empty);
                Assert.That(tree.RevealNodes(new[] { 6 }), Is.False);
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 100 }));
                fixture.Window.rootVisualElement.Add(tree);
                tree.ScrollToItemById(4);
                yield return Visible(tree, 4);
                yield return Delay(0.1);
                Assert.That(IsVisible(tree, 4), Is.True);
                Assert.That(tree.selectedIds, Is.EqualTo(new[] { 100 }));
                Assert.That(tree.RevealNodes(new[] { 6 }), Is.True);
                yield return Visible(tree, 6);
            }
        }

        private static VisualElement Row(PsdLayerTree tree, int id)
            => tree.Query<Toggle>("visibility").ToList()
                .FirstOrDefault(toggle => Equals(toggle.userData, id))?.parent;

        private static bool IsVisible(PsdLayerTree tree, int id)
        {
            var row = Row(tree, id);
            var viewport = tree.Q<ScrollView>()?.contentViewport;
            return row != null && viewport != null && row.worldBound.height > 0 &&
                row.worldBound.yMin >= viewport.worldBound.yMin - 1f &&
                row.worldBound.yMax <= viewport.worldBound.yMax + 1f;
        }

        private static IEnumerator Visible(PsdLayerTree tree, int id)
        {
            yield return Until(() => IsVisible(tree, id), "节点未滚动到视口：" + id);
            yield return null;
            Assert.That(IsVisible(tree, id), Is.True);
        }

        private static IEnumerator Until(Func<bool> predicate, string message)
        {
            double deadline = EditorApplication.timeSinceStartup + 5;
            while (!predicate() && EditorApplication.timeSinceStartup < deadline)
            {
                EditorApplication.QueuePlayerLoopUpdate();
                yield return null;
            }
            Assert.That(predicate(), Is.True, message);
        }

        private static IEnumerator Delay(double seconds)
        {
            double deadline = EditorApplication.timeSinceStartup + seconds;
            while (EditorApplication.timeSinceStartup < deadline)
            {
                EditorApplication.QueuePlayerLoopUpdate();
                yield return null;
            }
        }
    }
}
