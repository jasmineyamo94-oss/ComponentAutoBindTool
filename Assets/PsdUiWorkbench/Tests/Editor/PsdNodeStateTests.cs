using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdNodeStateTests
    {
        private sealed class Repository : IPsdVisibilityRepository, IPsdExportRepository
        {
            private readonly Dictionary<string, PsdVisibilityState> _visibility = new Dictionary<string, PsdVisibilityState>();
            private readonly Dictionary<string, PsdExportState> _export = new Dictionary<string, PsdExportState>();
            public PsdVisibilityState Load(string guid) => _visibility.TryGetValue(guid, out var state) ? state : new PsdVisibilityState();
            public void Save(string guid, PsdVisibilityState state) => _visibility[guid] = state;
            public PsdExportState LoadExport(string guid) => _export.TryGetValue(guid, out var state) ? state : new PsdExportState();
            public void SaveExport(string guid, PsdExportState state) => _export[guid] = state;
        }

        private static PsdNode Layer(int id, int? parent = null, bool group = false, bool flatten = false, bool imported = true, string name = "同名", int order = 0)
            => new PsdNode(id, parent, name, group, imported, true, flatten, group && !flatten ? "" : "sprite" + id,
                group && !flatten ? default : new PixelRect(10, 20, 30, 40), order);
        private static PsdDocumentSnapshot Document(params PsdNode[] nodes) => new PsdDocumentSnapshot("asset", 100, 200, nodes);

        [Test]
        public void ScrollListPersistsByStableIdAndCanBeRemovedAfterItsGroupDisappears()
        {
            var repository = new Repository();
            var document = Document(Layer(1, group: true), Layer(2, 1, order: 1), Layer(3, order: 2));
            var session = new PsdSession(repository);
            session.Refresh(document);
            session.SetScrollLists(new[] { 1, 1, 2, 999 }, true);
            Assert.That(repository.LoadExport("asset").ScrollListLayerIds, Is.EqualTo(new[] { 1 }));
            session.Refresh(new PsdDocumentSnapshot("other", 100, 200, document.Nodes));
            Assert.That(session.IsScrollList(1), Is.False);
            session.Refresh(Document(Layer(1, group: true, name: "重命名"), Layer(2, 1, order: 1), Layer(3, order: 2)));
            Assert.That(PsdPrefabPlanner.Build(session.Document, session.CaptureVisibility(), session.CaptureExport())
                .Nodes.Single(n => n.Id == 1).IsScrollList, Is.True);
            session.Refresh(Document(Layer(3)));
            Assert.That(session.IsScrollList(1), Is.True);
            Assert.That(session.CanSetScrollList(1), Is.False);
            session.SetScrollLists(new[] { 1 }, false);
            var reloaded = new PsdSession(repository);
            reloaded.Refresh(document);
            Assert.That(reloaded.IsScrollList(1), Is.False);
        }

        [Test]
        public void ScrollListChangesPreserveOtherSettingsAndInvalidateContextOnlyWhenChanged()
        {
            var repository = new Repository();
            var session = new PsdSession(repository);
            session.Refresh(Document(Layer(1, group: true), Layer(2, 1, order: 1), Layer(3, order: 2)));
            session.SetImagePlaceholders(new[] { 2 }, true);
            session.SetNodeExportable(3, false);
            session.SetNodeVisible(2, false);
            session.SetNodeNames(new Dictionary<int, string> { [1] = "CustomGroup" }, true);
            session.SetNodeAnnotation(1, "保留批注");
            session.Select(2);
            var names = session.CaptureNames();
            var annotations = session.CaptureAnnotations();
            long version = session.ContextVersion;
            long activation = session.NodeActivationVersion;
            session.SetScrollLists(new[] { 1 }, true);
            Assert.That(session.ContextVersion, Is.EqualTo(version + 1));
            Assert.That(session.NodeActivationVersion, Is.EqualTo(activation));
            session.SetScrollLists(new[] { 1, 2, 999 }, true);
            Assert.That(session.ContextVersion, Is.EqualTo(version + 1), "重复及无效设置不改变导出输入。");
            Assert.That(session.CaptureNames(), Is.SameAs(names));
            Assert.That(session.CaptureAnnotations(), Is.SameAs(annotations));
            Assert.That(session.SelectedId, Is.EqualTo(2));
            Assert.That(session.CaptureVisibility().HiddenLayerIds, Is.EqualTo(new[] { 2 }));
            Assert.That(session.CaptureExport().ExcludedLayerIds, Is.EqualTo(new[] { 3 }));
            Assert.That(session.CaptureExport().ImagePlaceholderLayerIds, Is.EqualTo(new[] { 2 }));
            session.SetImagePlaceholders(new[] { 2 }, false);
            session.SetNodeExportable(3, true);
            session.ResetVisibility();
            Assert.That(repository.LoadExport("asset").ScrollListLayerIds, Is.EqualTo(new[] { 1 }));
            version = session.ContextVersion;
            repository.SaveExport("asset", new PsdExportState());
            session.RestoreVisibility();
            Assert.That(session.IsScrollList(1), Is.False);
            Assert.That(session.ContextVersion, Is.EqualTo(version + 1));
            session.RestoreVisibility();
            Assert.That(session.ContextVersion, Is.EqualTo(version + 1));
        }

        [Test]
        public void ScrollListOnlyAcceptsRealExportableNonRasterizedGroups()
        {
            var session = new PsdSession();
            session.SetScrollLists(new[] { 1 }, true);
            session.Refresh(Document(
                Layer(1, group: true, imported: false), Layer(2, 1, order: 1),
                Layer(3, group: true, order: 2),
                Layer(4, group: true, flatten: true, order: 3), Layer(5, 4, group: true, order: 4), Layer(6, 5, order: 5),
                new PsdNode(7, null, "栅格组", true, true, true, false, "raster", new PixelRect(0, 0, 20, 20), 6),
                Layer(8, group: true, order: 7), Layer(12, 8, order: 8),
                Layer(9, group: true, order: 9), Layer(10, 9, order: 10),
                Layer(-1, group: true, order: 11), Layer(11, -1, order: 12)));
            session.SetNodeExportable(9, false);
            session.SetNodeExportable(12, false);
            Assert.That(session.CanSetScrollList(8), Is.False, "排除所有后代的空分组不能标记。");
            session.SetScrollLists(new[] { -1, 1, 2, 3, 4, 5, 7, 8, 9, 999 }, true);
            Assert.That(session.CaptureExport().ScrollListLayerIds, Is.EqualTo(new[] { 1 }));
            var plan = PsdPrefabPlanner.Build(session.Document, session.CaptureVisibility(),
                new PsdExportState(new[] { 9, 12 }, scrollListLayerIds: new[] { -1, 1, 2, 3, 4, 5, 7, 8, 9, 999 }));
            Assert.That(plan.Nodes.Where(n => n.IsScrollList).Select(n => n.Id), Is.EqualTo(new[] { 1 }));
            session.SetNodeExportable(1, false);
            Assert.That(session.CanSetScrollList(1), Is.False);
            Assert.That(session.IsScrollList(1), Is.True);
            session.SetScrollLists(new[] { 1 }, false);
            Assert.That(session.CaptureExport().ScrollListLayerIds, Is.Empty);
        }

        [Test]
        public void ScrollListPlanAndHashTrackOnlyEffectiveMarksWithoutMovingTheBusinessTree()
        {
            var document = Document(Layer(1, group: true), Layer(2, 1, group: true, order: 1),
                Layer(3, 2, order: 2), Layer(4, 1, order: 3), Layer(5, order: 4));
            var visibility = new PsdVisibilityState();
            var baseline = PsdPrefabPlanner.Build(document, visibility);
            var marked = PsdPrefabPlanner.Build(document, visibility,
                new PsdExportState(scrollListLayerIds: new[] { 1, 999 }));
            Assert.That(marked.Nodes.Where(n => n.IsScrollList).Select(n => n.Id), Is.EqualTo(new[] { 1 }));
            Assert.That(marked.Nodes.Select(n => new { n.Id, n.ParentId, n.SiblingIndex, n.LocalX, n.LocalY, n.Bounds }),
                Is.EqualTo(baseline.Nodes.Select(n => new { n.Id, n.ParentId, n.SiblingIndex, n.LocalX, n.LocalY, n.Bounds })));
            Assert.That(PsdPrefabManifest.HashPlan(marked), Is.Not.EqualTo(PsdPrefabManifest.HashPlan(baseline)));
            var ignored = PsdPrefabPlanner.Build(document, visibility,
                new PsdExportState(scrollListLayerIds: new[] { 3, 999 }));
            Assert.That(PsdPrefabManifest.HashPlan(ignored), Is.EqualTo(PsdPrefabManifest.HashPlan(baseline)));
            var excluded = PsdPrefabPlanner.Build(document, visibility, new PsdExportState(new[] { 1 }));
            var excludedMarked = PsdPrefabPlanner.Build(document, visibility,
                new PsdExportState(new[] { 1 }, scrollListLayerIds: new[] { 1 }));
            Assert.That(PsdPrefabManifest.HashPlan(excludedMarked), Is.EqualTo(PsdPrefabManifest.HashPlan(excluded)));
            var nested = PsdPrefabPlanner.Build(document, visibility, new PsdExportState(scrollListLayerIds: new[] { 2 }));
            Assert.That(PsdPrefabManifest.HashPlan(nested), Is.Not.EqualTo(PsdPrefabManifest.HashPlan(marked)));
        }

        [Test]
        public void ScrollListSurvivesCanvasAliasProjectionButVirtualGroupsCannotBeMarked()
        {
            var raw = Document(Layer(1, group: true), Layer(2, 1, order: 1));
            var structure = PsdWorkbenchStructurePlanner.Adopt(raw, null, System.Guid.NewGuid().ToString("N"), 1,
                "自定义画布", null, null, new[] { 1 }, null, 0).State;
            int aliasId = structure.Groups.Single().Id;
            var session = new PsdSession();
            session.Refresh(raw, structure);
            Assert.That(session.StructureProblem, Is.Null);
            Assert.That(session.IsWorkbenchGroup(aliasId), Is.True);
            Assert.That(session.CanSetScrollList(aliasId), Is.False);
            session.SetScrollLists(new[] { aliasId, 1 }, true);
            var plan = PsdPrefabPlanner.Build(session.Document, session.CaptureVisibility(), session.CaptureExport());
            var projected = PsdCanvasContentProjection.ForExport(plan, aliasId);
            Assert.That(projected.Nodes.Select(n => n.Id), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(projected.Nodes.Single(n => n.Id == 1).IsScrollList, Is.True);
            Assert.That(projected.Nodes.Single(n => n.Id == 1).ParentId, Is.Null);
            Assert.That(projected.Nodes.Single(n => n.Id == 2).ParentId, Is.EqualTo(1));
            var unmarked = PsdCanvasContentProjection.ForExport(
                PsdPrefabPlanner.Build(session.Document, session.CaptureVisibility()), aliasId);
            Assert.That(PsdPrefabManifest.HashPlan(projected), Is.Not.EqualTo(PsdPrefabManifest.HashPlan(unmarked)));
        }

        [Test]
        public void ScrollListReuseSourceIsAllowedButReferenceRootAndReplacedDescendantsAreIgnored()
        {
            var session = new PsdSession();
            session.Refresh(Document(Layer(1, group: true), Layer(2, 1, order: 1),
                Layer(3, group: true, order: 2), Layer(4, 3, group: true, order: 3), Layer(5, 4, order: 4)));
            session.SetScrollLists(new[] { 1, 3, 4 }, true);
            Assert.That(session.SetPrefabReuseSource(1, "ReusablePart", out _), Is.True);
            Assert.That(session.SetPrefabReuseReferences(new[] { 3 }, 1, out _), Is.True);
            Assert.That(session.CanSetScrollList(1), Is.True);
            Assert.That(session.CanSetScrollList(3), Is.False);
            Assert.That(session.CanSetScrollList(4), Is.False);
            var plan = PsdPrefabPlanner.Build(session.Document, session.CaptureVisibility(), session.CaptureExport(),
                prefabReuse: session.CapturePrefabReuse());
            Assert.That(plan.Nodes.Where(n => n.IsScrollList).Select(n => n.Id), Is.EqualTo(new[] { 1 }));
            Assert.That(plan.Nodes.Select(n => n.Id), Has.No.Member(4));
            var sourceOnly = PsdPrefabPlanner.Build(session.Document, session.CaptureVisibility(),
                new PsdExportState(scrollListLayerIds: new[] { 1 }), prefabReuse: session.CapturePrefabReuse());
            Assert.That(PsdPrefabManifest.HashPlan(plan), Is.EqualTo(PsdPrefabManifest.HashPlan(sourceOnly)));
            session.SetScrollLists(new[] { 3, 4 }, false);
            Assert.That(session.CaptureExport().ScrollListLayerIds, Is.EqualTo(new[] { 1 }));
        }

        [Test]
        public void ScrollListRepositoryPersistsIndependentChangesAndRemovalWithoutTouchingUserConfigs()
        {
            string guid = System.Guid.NewGuid().ToString("N");
            string path = PsdVisibilityRepository.GetConfigPath(guid);
            try
            {
                var document = new PsdDocumentSnapshot(guid, 100, 200,
                    new[] { Layer(1, group: true), Layer(2, 1, order: 1), Layer(3, order: 2) });
                using (var repository = new PsdVisibilityRepository())
                {
                    var session = new PsdSession(repository);
                    session.Refresh(document);
                    session.SetImagePlaceholders(new[] { 2 }, true);
                    session.SetNodeExportable(3, false);
                    session.SetNodeVisible(2, false);
                    session.SetScrollLists(new[] { 1 }, true);
                    repository.Flush();
                }
                using (var repository = new PsdVisibilityRepository())
                {
                    var reopened = new PsdSession(repository);
                    reopened.Refresh(document);
                    Assert.That(reopened.IsScrollList(1), Is.True);
                    Assert.That(reopened.IsImagePlaceholder(2), Is.True);
                    Assert.That(reopened.IsNodeExportEnabled(3), Is.False);
                    Assert.That(reopened.IsNodeEnabled(2), Is.False);
                    reopened.SetScrollLists(new[] { 1 }, false);
                    repository.Flush();
                    Assert.That(repository.LoadExport(guid).ScrollListLayerIds, Is.Empty);
                    Assert.That(repository.LoadExport(guid).ImagePlaceholderLayerIds, Is.EqualTo(new[] { 2 }));
                    Assert.That(repository.LoadExport(guid).ExcludedLayerIds, Is.EqualTo(new[] { 3 }));
                    Assert.That(repository.Load(guid).HiddenLayerIds, Is.EqualTo(new[] { 2 }));
                }
            }
            finally
            {
                var config = AssetDatabase.LoadAssetAtPath<PsdVisibilityConfig>(path);
                if (config != null) Undo.ClearUndo(config);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void ImagePlaceholdersPersistByLayerIdAndDoNotOverrideExportExclusion()
        {
            var repository = new Repository();
            var session = new PsdSession(repository);
            var first = Document(Layer(1, group: true), Layer(2, 1, order: 1), Layer(3, order: 2));
            session.Refresh(first);
            session.SetImagePlaceholders(new[] { 1, 2, 999 }, true);
            Assert.That(repository.LoadExport("asset").ImagePlaceholderLayerIds, Is.EqualTo(new[] { 2 }));
            Assert.That(session.VisibleDrawNodes.Select(n => n.Id), Does.Contain(2));
            session.SetNodeExportable(1, false);
            var excluded = PsdPrefabPlanner.Build(first, session.CaptureVisibility(), session.CaptureExport());
            Assert.That(excluded.Nodes.Select(n => n.Id), Has.No.Member(2));
            session.Refresh(new PsdDocumentSnapshot("other", 100, 200, first.Nodes));
            Assert.That(session.IsImagePlaceholder(2), Is.False);
            session.Refresh(Document(Layer(1, group: true), Layer(2, 1, name: "改名", order: 1), Layer(3, order: 2)));
            session.SetNodeExportable(1, true);
            var restored = PsdPrefabPlanner.Build(session.Document, session.CaptureVisibility(), session.CaptureExport());
            Assert.That(restored.Nodes.Single(n => n.Id == 2).IsImagePlaceholder, Is.True);
            session.SetImagePlaceholders(new[] { 2 }, false);
            var regular = PsdPrefabPlanner.Build(session.Document, session.CaptureVisibility(), session.CaptureExport());
            Assert.That(regular.Nodes.Single(n => n.Id == 2).RequiresSprite, Is.True);
            Assert.That(PsdPrefabManifest.HashPlan(regular), Is.Not.EqualTo(PsdPrefabManifest.HashPlan(restored)));
        }

        [Test]
        public void GroupExportGatePreservesChildChoicesWithoutHidingPreview()
        {
            var session = new PsdSession();
            session.Refresh(Document(Layer(1, group: true), Layer(2, 1, order: 1), Layer(3, 1, order: 2)));
            session.SelectMany(new[] { 2, 3 }, 3);
            session.SetNodeExportable(2, false);
            var frozen = session.CaptureExport();
            session.SetNodeExportable(1, false);
            Assert.That(session.ExportableDrawNodeCount, Is.Zero);
            Assert.That(session.GetExportExcludedAncestor(3), Is.EqualTo(1));
            Assert.That(session.IsNodeExportEnabled(3), Is.True);
            Assert.That(session.VisibleDrawNodes.Count, Is.EqualTo(2), "不导出不能隐藏预览。");
            session.SetNodeExportable(2, true);
            session.SetNodeExportable(3, false);
            session.SetNodeExportable(1, true);
            Assert.That(session.IsEffectivelyExported(2), Is.True);
            Assert.That(session.IsEffectivelyExported(3), Is.False);
            Assert.That(session.ExportableDrawNodeCount, Is.EqualTo(1));
            Assert.That(session.SelectedIds, Is.EqualTo(new[] { 2, 3 }));
            Assert.That(session.SelectedId, Is.EqualTo(3));
            Assert.That(frozen.ExcludedLayerIds, Is.EqualTo(new[] { 2 }), "导出快照不能随编辑状态改变。");
        }

        [Test]
        public void ActivationAndResetDoNotChangeExportExclusions()
        {
            var session = new PsdSession();
            session.Refresh(Document(Layer(1), Layer(2, order: 1)));
            session.SetNodeExportable(2, false);
            session.SetNodesVisible(new[] { 1, 2 }, false);
            session.SetDocumentVisible(false);
            var plan = PsdPrefabPlanner.Build(session.Document, session.CaptureVisibility(), session.CaptureExport());
            Assert.That(plan.Nodes.Single().Id, Is.EqualTo(1));
            Assert.That(plan.Nodes.Single().ActiveSelf, Is.False, "不激活但允许导出的节点应保留。");
            Assert.That(plan.ContentActive, Is.False);
            session.ResetVisibility();
            Assert.That(session.IsNodeEnabled(1) && session.IsNodeEnabled(2), Is.True);
            Assert.That(session.IsNodeExportEnabled(2), Is.False, "重置显示不得恢复导出。");
            Assert.That(session.ExportableDrawNodeCount, Is.EqualTo(1));
        }

        [Test]
        public void BatchEditsIgnoreInvalidUnimportedAndMergedChildren()
        {
            var repository = new Repository();
            var session = new PsdSession(repository);
            session.Refresh(Document(Layer(1, group: true, flatten: true), Layer(2, 1, order: 1),
                Layer(3, imported: false, order: 2), Layer(4, order: 3)));
            session.SetNodesVisible(new[] { 2, 3, 999 }, false);
            session.SetNodesExportable(new[] { 2, 3, 999 }, false);
            Assert.That(session.CaptureVisibility().HiddenLayerIds, Is.Empty);
            Assert.That(session.CaptureExport().ExcludedLayerIds, Is.Empty);
            session.SetNodesVisible(new[] { 1, 4, 4, 2, 3, 999 }, false);
            session.SetNodesExportable(new[] { 1, 4, 4, 2, 3, 999 }, false);
            session.SetNodesExportable(new[] { 1, 4 }, false);
            Assert.That(repository.Load("asset").HiddenLayerIds, Is.EqualTo(new[] { 1, 4 }));
            Assert.That(repository.LoadExport("asset").ExcludedLayerIds, Is.EqualTo(new[] { 1, 4 }));
            Assert.That(session.IsNodeExportEnabled(2), Is.True);
            Assert.That(session.ExportableDrawNodeCount, Is.Zero);
        }

        [Test]
        public void SelectionAndExclusionsFollowStableIdsAcrossReimport()
        {
            var session = new PsdSession(new Repository());
            session.Refresh(Document(Layer(1), Layer(2, order: 1), Layer(3, order: 2)));
            session.SelectMany(new[] { 2, 3, 2, 999 }, 3);
            session.SetNodeExportable(2, false);
            session.Refresh(Document(Layer(3, name: "改名", order: 0), Layer(2, order: 1), Layer(1, order: 2)));
            Assert.That(session.SelectedIds, Is.EqualTo(new[] { 2, 3 }));
            Assert.That(session.SelectedId, Is.EqualTo(3));
            session.Refresh(Document(Layer(1), Layer(2, order: 1)));
            Assert.That(session.SelectedIds, Is.EqualTo(new[] { 2 }));
            Assert.That(session.SelectedId, Is.EqualTo(2));
            session.Refresh(Document(Layer(1)));
            Assert.That(session.SelectedIds, Is.Empty);
            Assert.That(session.SelectedId, Is.Null);
            session.Refresh(Document(Layer(2, name: "恢复")));
            Assert.That(session.IsEffectivelyExported(2), Is.False, "暂时消失的 ID 再出现时应恢复排除状态。");
        }

        [Test]
        public void DifferentDocumentsKeepIndependentEditsButDoNotShareSelection()
        {
            var session = new PsdSession(new Repository());
            var first = Document(Layer(1), Layer(2, order: 1));
            session.Refresh(first);
            session.SelectMany(new[] { 1, 2 });
            session.SetNodeExportable(2, false);
            session.SetNodeVisible(1, false);
            session.Refresh(new PsdDocumentSnapshot("other", 100, 200, first.Nodes));
            Assert.That(session.SelectedIds, Is.Empty);
            Assert.That(session.IsEffectivelyExported(2), Is.True);
            Assert.That(session.IsNodeEnabled(1), Is.True);
            session.Refresh(first);
            Assert.That(session.IsEffectivelyExported(2), Is.False);
            Assert.That(session.IsNodeEnabled(1), Is.False);
            Assert.That(session.SelectedIds, Is.Empty);
        }
    }
}
