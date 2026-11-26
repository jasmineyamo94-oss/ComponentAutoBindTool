using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using PsdUiWorkbench.Core;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdPrefabSyncPlannerTests
    {
        private const string StructurePrefab = "f08df80bef294b21a06d10a45301ab40";

        private static PsdDocumentSnapshot StructureFixture(bool upstreamChanged = false)
        {
            PsdNode Layer(int id, int? parent, string name, bool group = false) =>
                new PsdNode(id, parent, name, group, true, true, false, group ? "" : "sprite-" + id,
                    group ? default : new PixelRect(id, id * 2, 6, 9), id);
            return new PsdDocumentSnapshot("structure-fixture", 100, 200, new[]
            {
                Layer(1, null, "HangingBoard"), Layer(2, 127, "Emergency"), Layer(3, 127, "Power"),
                Layer(127, null, "组 127", true), Layer(140, upstreamChanged ? 127 : null, "Unselected")
            });
        }

        [Test]
        public void StructureCombinesContentAndEntirePsdGroupWithoutChangingNativeNodes()
        {
            var raw = StructureFixture();
            var result = PsdWorkbenchStructurePlanner.Adopt(raw, null, StructurePrefab, 800, "Content",
                null, null, new[] { 2, 3, 1 }, 127, 0);
            var alias = result.State.Groups.Single();
            Assert.That(alias.Id, Is.Negative);
            Assert.That(result.Document.Find(127).ParentId, Is.EqualTo(alias.Id));
            Assert.That(result.Document.Find(1).ParentId, Is.EqualTo(alias.Id));
            Assert.That(result.Document.Find(140).ParentId, Is.Null);
            Assert.That(raw.Find(127).ParentId, Is.Null);
            foreach (int id in new[] { 2, 3 })
            {
                Assert.That(result.Document.Find(id).ParentId, Is.EqualTo(127));
                Assert.That(result.Document.Find(id).SpriteId, Is.EqualTo(raw.Find(id).SpriteId));
                Assert.That(result.Document.Find(id).Bounds, Is.EqualTo(raw.Find(id).Bounds));
            }
            var plan = PsdPrefabPlanner.Build(result.Document, new PsdVisibilityState());
            Assert.That(plan.Nodes.Select(node => node.Id), Is.EqualTo(new[] { alias.Id, 127, 3, 2, 1, 140 }));
            Assert.That(plan.Nodes.Where(node => node.IsImage).Select(node => node.Id),
                Is.EqualTo(result.Document.DrawNodes.Select(node => node.Id)));
            Assert.That(result.DrawingOrderChanged, Is.True);
            var reopened = PsdWorkbenchStructurePlanner.Project(raw, result.State);
            Assert.That(reopened.Nodes.Select(node => (node.Id, node.ParentId)), Is.EqualTo(result.Document.Nodes.Select(node => (node.Id, node.ParentId))));
        }

        [Test]
        public void StructureRejectsPartialCombinationCycleAndChangedNativeHierarchy()
        {
            var raw = StructureFixture();
            Assert.Throws<InvalidOperationException>(() => PsdWorkbenchStructurePlanner.Adopt(raw, null, StructurePrefab, 800,
                "Content", null, null, new[] { 2, 1 }, 127, 0));
            Assert.Throws<InvalidOperationException>(() => PsdWorkbenchStructurePlanner.Adopt(raw, null, StructurePrefab, 800,
                "Content", 127, null, new[] { 2, 3 }, 127, 0));
            var accepted = PsdWorkbenchStructurePlanner.Adopt(raw, null, StructurePrefab, 800,
                "Content", null, null, new[] { 2, 3, 1 }, 127, 0);
            Assert.Throws<InvalidOperationException>(() => PsdWorkbenchStructurePlanner.Project(StructureFixture(true), accepted.State));
            Assert.That(raw.Find(127).ParentId, Is.Null);
        }

        [Test]
        public void StructureSingleReorderUsesRequestedInsertionAndInvalidatesPreviousShape()
        {
            var raw = StructureFixture();
            var previous = PsdWorkbenchStructurePlanner.CaptureAcceptedShape(raw, new[] { 3 });
            var reordered = PsdWorkbenchStructurePlanner.Adopt(raw, null, StructurePrefab, 500, "组 127",
                null, 127, new[] { 3 }, null, 1);
            Assert.That(reordered.Document.Find(3).ParentId, Is.EqualTo(127));
            var children = PsdPrefabPlanner.Build(reordered.Document, new PsdVisibilityState()).Nodes
                .Where(node => node.ParentId == 127).Select(node => node.Id);
            Assert.That(children, Is.EqualTo(new[] { 2, 3 }));
            Assert.That(PsdWorkbenchStructurePlanner.CaptureAcceptedShape(reordered.Document, new[] { 3 }), Is.Not.EqualTo(previous));
        }

        private static PsdDocumentSnapshot BatchFixture()
        {
            return new PsdDocumentSnapshot("batch-fixture", 100, 100, Enumerable.Range(1, 5)
                .Select(id => new PsdNode(id, null, "Layer " + id, false, true, true, false,
                    "sprite-" + id, new PixelRect(id, id, 2, 2), id)).ToArray());
        }

        private static PsdWorkbenchStructureOperation BatchOperation(long fileId, int[] members,
            int?[] preceding = null, bool parentOnly = false) =>
            new PsdWorkbenchStructureOperation(fileId, "Container " + fileId, null, null, false,
                members.Select(id => (int?)id).ToArray(), preceding ?? Array.Empty<int?>(),
                members, null, parentOnly);

        [Test]
        public void StructureBatchReplaysTwoContainersIndependentlyOfClickOrder()
        {
            var raw = BatchFixture();
            var first = BatchOperation(900, new[] { 5, 4 }, parentOnly: true);
            var second = BatchOperation(800, new[] { 3, 2 }, new int?[] { null }, true);
            var a = PsdWorkbenchStructureBatch.Preview(raw, null, StructurePrefab, "hierarchy", new[] { first, second });
            var b = PsdWorkbenchStructureBatch.Preview(raw, null, StructurePrefab, "hierarchy", new[] { second, first });
            Assert.That(a.Document.Nodes.Select(n => (n.Id, n.ParentId, n.Order)),
                Is.EqualTo(b.Document.Nodes.Select(n => (n.Id, n.ParentId, n.Order))));
            Assert.That(a.Document.DrawNodes.Select(n => n.Id), Is.EqualTo(new[] { 5, 4, 3, 2, 1 }));
            Assert.That(a.DrawingOrderChanged, Is.False);
            Assert.That(raw.Nodes.All(n => !n.ParentId.HasValue), Is.True);
            var aliases = a.State.Groups.ToDictionary(g => g.FileId, g => g.Id);
            var receipt = a.State.Receipts.Single();
            Assert.That(receipt.ScopedFields, Is.True);
            Assert.That(receipt.ParentLayerIds, Is.EquivalentTo(new[] { 5, 4, 3, 2, aliases[900], aliases[800] }));
            Assert.That(receipt.OrderLayerIds, Is.EquivalentTo(receipt.ParentLayerIds));
            Assert.That(receipt.LayerIds, Is.EqualTo(receipt.ParentLayerIds.Union(receipt.OrderLayerIds).OrderBy(id => id)));
            CollectionAssert.DoesNotContain(receipt.LayerIds, 1);
            Assert.That(receipt.WorkbenchStamp,
                Is.EqualTo(PsdWorkbenchStructurePlanner.CaptureAcceptedShape(a.Document, receipt.LayerIds)));
        }

        [Test]
        public void StructureBatchPreservesNative127AndAcknowledgesItsInternalDecision()
        {
            var raw = StructureFixture();
            var op = new PsdWorkbenchStructureOperation(800, "Content", null, null, false,
                new int?[] { 2, 3, 1 }, Array.Empty<int?>(), new[] { 2, 3, 1 }, 127);
            var result = PsdWorkbenchStructureBatch.Preview(raw, null, StructurePrefab, "hierarchy", new[] { op });
            int alias = result.State.Groups.Single().Id;
            Assert.That(result.Document.Find(127).ParentId, Is.EqualTo(alias));
            Assert.That(result.Document.Find(2).ParentId, Is.EqualTo(127));
            Assert.That(result.Document.Find(3).ParentId, Is.EqualTo(127));
            Assert.That(result.State.Receipts.Single().ParentLayerIds, Is.EquivalentTo(new[] { 1, 2, 3, 127, alias }));
            Assert.That(result.State.Receipts.Single().OrderLayerIds, Is.EquivalentTo(new[] { 1, 2, 3, 127, alias }));
            Assert.That(result.State.Receipts.Single().LayerIds.Distinct().Count(),
                Is.EqualTo(result.State.Receipts.Single().LayerIds.Length));
        }

        [Test]
        public void FullStretchCanPreserveCompleteNativeGroupWithoutChangingDesignLayout()
        {
            var raw = StructureFixture();
            int?[] children = { 3, 2, 1 };
            var op = new PsdWorkbenchStructureOperation(800, "Content", null, null, false,
                children, Array.Empty<int?>(), new[] { 3, 2, 1 }, 127, false, Array.Empty<int?>(), true);
            var result = PsdWorkbenchStructureBatch.Preview(raw, null, StructurePrefab, "hierarchy", new[] { op });
            Assert.That(result.Document.Find(127).ParentId, Is.EqualTo(result.State.Groups.Single().Id));
            Assert.That(result.Document.Find(2).ParentId, Is.EqualTo(127));
            Assert.That(result.Document.Find(140).ParentId, Is.Null, "右树未包含的画布兄弟必须留在组外原位。");
            Assert.That(result.Document.DrawNodes.Select(node => node.Id), Is.EqualTo(new[] { 140, 3, 2, 1 }));
            var visible = new PsdVisibilityState();
            var before = PsdPrefabPlanner.Build(raw, visible);
            var after = PsdPrefabPlanner.Build(result.Document, visible);
            PsdWorkbenchStructureBatch.EnsureEquivalentExportLayout(before, after);
            var hidden = PsdPrefabPlanner.Build(result.Document, new PsdVisibilityState(true, new[] { 127 }));
            Assert.Throws<InvalidOperationException>(() => PsdWorkbenchStructureBatch.EnsureEquivalentExportLayout(before, hidden));
        }

        [Test]
        public void FullStretchRejectsPartialMembersAndDrawingOrderChanges()
        {
            var raw = StructureFixture();
            int?[] children = { 1, 3, 2 };
            PsdWorkbenchStructureOperation Operation(params int[] members) =>
                new PsdWorkbenchStructureOperation(800, "Content", null, null, false,
                    children, new int?[] { 140 }, members, 127, false, Array.Empty<int?>(), true);
            Assert.Throws<InvalidOperationException>(() => PsdWorkbenchStructureBatch.Preview(raw, null,
                StructurePrefab, "hierarchy", new[] { Operation(3, 2) }));
            Assert.Throws<InvalidOperationException>(() => PsdWorkbenchStructureBatch.Preview(raw, null,
                StructurePrefab, "hierarchy", new[] { Operation(1, 3, 2) }));
        }

        [Test]
        public void MixedDraftRetainsExactNameButRequiresReviewOfUnchangedPositionInMovedFrame()
        {
            var raw = StructureFixture();
            var op = new PsdWorkbenchStructureOperation(800, "Content", null, null, false,
                new int?[] { 3, 2, 1 }, new int?[] { 140 }, new[] { 3, 2, 1 }, 127);
            var merged = PsdWorkbenchStructureBatch.Preview(raw, null, StructurePrefab, "hierarchy", new[] { op });
            var visibility = new PsdVisibilityState();
            var before = PsdPrefabPlanner.Build(raw, visibility).Nodes.ToDictionary(node => node.Id);
            var after = PsdPrefabPlanner.Build(merged.Document, visibility).Nodes.ToDictionary(node => node.Id);
            Assert.That(before[2].ParentId, Is.EqualTo(after[2].ParentId), "只有祖先换了父级。");
            Assert.That(before[2].LocalX, Is.EqualTo(after[2].LocalX));
            var baseline = Entry();
            var current = Entry("Renamed", "Renamed", "Title");
            foreach (var entry in new[] { baseline, current })
            {
                entry.LayerId = 2;
                entry.Psd.ParentId = entry.Workbench.ParentId = entry.Prefab.ParentId = 127;
            }
            current.Psd.X = current.Workbench.X = 8;
            var name = Row(baseline, current, PsdSyncField.Name);
            var position = Row(baseline, current, PsdSyncField.Position);
            Assert.That(name.CanApply && position.CanApply, Is.True);
            var stagedName = new PsdPrefabSyncReviewDraft(current, name, false, before);
            var stagedPosition = new PsdPrefabSyncReviewDraft(current, position, false, before);
            Assert.That(stagedName.ReviewAgainst(new PsdPrefabSyncReviewDraft(current, name, false, after)), Is.Null);
            Assert.That(stagedPosition.ReviewAgainst(new PsdPrefabSyncReviewDraft(current, position, false, after)), Does.Contain("位置基准"));
            current.FileId++;
            Assert.That(stagedName.ReviewAgainst(new PsdPrefabSyncReviewDraft(current, name, false, after)), Does.Contain("配对"));
        }

        [Test]
        public void StructureBatchRejectsDuplicateTargetsMembersAndAncestorOverlap()
        {
            var raw = StructureFixture();
            var first = BatchOperation(800, new[] { 1 });
            Assert.Throws<InvalidOperationException>(() => PsdWorkbenchStructureBatch.Preview(raw, null,
                StructurePrefab, "hierarchy", new[] { first, BatchOperation(800, new[] { 140 }) }));
            Assert.Throws<InvalidOperationException>(() => PsdWorkbenchStructureBatch.Preview(raw, null,
                StructurePrefab, "hierarchy", new[] { first, BatchOperation(900, new[] { 1 }) }));
            Assert.Throws<InvalidOperationException>(() => PsdWorkbenchStructureBatch.Preview(raw, null,
                StructurePrefab, "hierarchy", new[] { BatchOperation(800, new[] { 127 }), BatchOperation(900, new[] { 2 }) }));
            var pairedTarget = new PsdWorkbenchStructureOperation(500, "127", null, 127, false,
                new int?[] { 3, 2 }, Array.Empty<int?>(), new[] { 3 }, null);
            Assert.Throws<InvalidOperationException>(() => PsdWorkbenchStructureBatch.Preview(raw, null,
                StructurePrefab, "hierarchy", new[] { pairedTarget, BatchOperation(900, new[] { 2 }) }));
            Assert.That(raw.Find(2).ParentId, Is.EqualTo(127));
        }

        [Test]
        public void StructureBatchParentOnlyRejectsRelativeReorderAndNonContiguousAggregation()
        {
            var raw = BatchFixture();
            Assert.Throws<InvalidOperationException>(() => PsdWorkbenchStructureBatch.Preview(raw, null,
                StructurePrefab, "hierarchy", new[] { BatchOperation(800, new[] { 4, 5 }, parentOnly: true) }));
            Assert.Throws<InvalidOperationException>(() => PsdWorkbenchStructureBatch.Preview(raw, null,
                StructurePrefab, "hierarchy", new[] { BatchOperation(800, new[] { 5, 3 }, parentOnly: true) }));
            Assert.Throws<InvalidOperationException>(() => PsdWorkbenchStructureBatch.Preview(raw, null,
                StructurePrefab, "hierarchy", new[] { BatchOperation(800, new[] { 3, 2 }, parentOnly: true) }));
            Assert.Throws<InvalidOperationException>(() => PsdWorkbenchStructureBatch.Preview(raw, null,
                StructurePrefab, "hierarchy", new[] { BatchOperation(800, new[] { 5, 5 }, parentOnly: true) }));
        }

        [Test]
        public void StructureBatchDoesNotAcknowledgeUnmatchedPairedSiblingOrder()
        {
            var raw = StructureFixture();
            var op = new PsdWorkbenchStructureOperation(500, "127", null, 127, false,
                new int?[] { 2, 1, 3 }, Array.Empty<int?>(), new[] { 3 }, null);
            var result = PsdWorkbenchStructureBatch.Preview(raw, null, StructurePrefab, "hierarchy", new[] { op });
            var receipt = result.State.Receipts.Single();
            Assert.That(receipt.ParentLayerIds, Is.EquivalentTo(new[] { 3, 127 }));
            Assert.That(receipt.OrderLayerIds, Is.Empty);
        }

        [Test]
        public void StructureBatchLeavesOrderOpenWhenPrefabHasAnUnpairedSibling()
        {
            var raw = BatchFixture();
            var operation = new PsdWorkbenchStructureOperation(800, "Content", null, null, false,
                new int?[] { null, 5 }, Array.Empty<int?>(), new[] { 5 }, null);
            var result = PsdWorkbenchStructureBatch.Preview(raw, null, StructurePrefab, "hierarchy", new[] { operation });
            Assert.That(result.Document.Find(5).ParentId, Is.EqualTo(result.State.Groups.Single().Id));
            CollectionAssert.Contains(result.State.Receipts.Single().ParentLayerIds, 5);
            CollectionAssert.DoesNotContain(result.State.Receipts.Single().OrderLayerIds, 5);
        }

        [Test]
        public void StructureBatchDoesNotResignInvalidOrderReceiptInLaterBatch()
        {
            var raw = BatchFixture();
            var initial = PsdWorkbenchStructureBatch.Preview(raw, null, StructurePrefab, "hierarchy",
                new[] { BatchOperation(800, new[] { 5, 4 }, parentOnly: true) });
            var old = initial.State.Receipts.Single();
            old.OrderLayerIds = old.OrderLayerIds.Concat(new[] { 1 }).ToArray();
            old.LayerIds = old.ParentLayerIds.Union(old.OrderLayerIds).OrderBy(id => id).ToArray();
            old.WorkbenchStamp = PsdWorkbenchStructurePlanner.CaptureAcceptedShape(initial.Document, old.LayerIds);
            var second = PsdWorkbenchStructureBatch.Preview(raw, initial.State, StructurePrefab, "hierarchy",
                new[] { BatchOperation(900, new[] { 1, 3 }, new int?[] { null }) });
            Assert.That(second.State.Receipts.Any(r => r.OrderLayerIds.Contains(5)), Is.False);
            CollectionAssert.Contains(initial.State.Receipts.Single().OrderLayerIds, 5);
            CollectionAssert.DoesNotContain(second.State.Receipts.Single().ParentLayerIds, 5);
        }

        [Test]
        public void StructureBatchRetainsValidLegacyReceiptWithoutWideningNewScope()
        {
            var raw = BatchFixture();
            var state = new PsdWorkbenchStructureState();
            state.Receipts.Add(new PsdWorkbenchStructureReceipt
            {
                PrefabGuid = StructurePrefab, HierarchyStamp = "hierarchy", LayerIds = new[] { 5 },
                WorkbenchStamp = PsdWorkbenchStructurePlanner.CaptureAcceptedShape(raw, new[] { 5 })
            });
            var result = PsdWorkbenchStructureBatch.Preview(raw, state, StructurePrefab, "hierarchy",
                new[] { BatchOperation(800, new[] { 2, 1 }, new int?[] { 5, 4, 3 }, true) });
            var scoped = result.State.Receipts.Single();
            Assert.That(scoped.ScopedFields, Is.True);
            CollectionAssert.Contains(scoped.ParentLayerIds, 5);
            CollectionAssert.Contains(scoped.OrderLayerIds, 5);
            CollectionAssert.DoesNotContain(scoped.LayerIds, 3, "旧记录只携带仍有效的范围，不应污染同级未处理图层。");
            Assert.That(state.Groups, Is.Empty);
            Assert.That(state.Receipts.Count, Is.EqualTo(1));
        }

        [Test]
        public void PsdChangeIsNotHiddenByUnchangedWorkbenchOverride()
        {
            var baseline = Entry("Raw", "Override", "Override");
            var current = Entry("Changed", "Override", "Override");
            var row = Row(baseline, current, PsdSyncField.Name);
            Assert.That(row.Status, Is.EqualTo(PsdSyncStatus.SourceOnly));
            Assert.That(row.Proposed, Is.EqualTo("Changed"));
            Assert.That(row.ApplyValues.Name, Is.EqualTo("Changed"));
            Assert.That(row.CanApply, Is.True);
        }

        [Test]
        public void PrefabOnlyChangeIsNotOfferedForAutomaticOverwrite()
        {
            var row = Row(Entry(), Entry("Title", "Title", "Manual"), PsdSyncField.Name);
            Assert.That(row.Status, Is.EqualTo(PsdSyncStatus.PrefabOnly));
            Assert.That(row.CanApply, Is.False);
        }

        [Test]
        public void MatchingChangesAreConsistentButDifferentTargetChangesRequireExplicitSourceChoice()
        {
            var same = Row(Entry(), Entry("New", "New", "New"), PsdSyncField.Name);
            Assert.That(same.Status, Is.EqualTo(PsdSyncStatus.Consistent));
            Assert.That(same.CanApply, Is.False);
            var conflict = Row(Entry(), Entry("New", "New", "Manual"), PsdSyncField.Name);
            Assert.That(conflict.Status, Is.EqualTo(PsdSyncStatus.Conflict));
            Assert.That(conflict.HasSourceConflict, Is.False);
            Assert.That(conflict.CanApply, Is.True);
        }

        [Test]
        public void TwoChangedSourceColumnsCannotBeSilentlyResolved()
        {
            var row = Row(Entry(), Entry("PsdEdit", "WorkbenchEdit", "Title"), PsdSyncField.Name);
            Assert.That(row.Status, Is.EqualTo(PsdSyncStatus.Conflict));
            Assert.That(row.HasSourceConflict, Is.True);
            Assert.That(row.CanApply, Is.False);
            Assert.That(row.Proposed, Is.Null);
        }

        [TestCase(false, true, true)]
        [TestCase(true, false, true)]
        [TestCase(true, true, false)]
        [TestCase(false, false, true)]
        public void IndependentVisibilityDoesNotEnterReview(bool psd, bool workbench, bool prefab)
        {
            var baseline = Entry();
            var current = Entry();
            current.Psd.Visible = psd;
            current.Workbench.Visible = workbench;
            current.Prefab.Visible = prefab;
            var rows = PsdPrefabSyncPlanner.Compare(new[] { baseline }, new[] { current });
            Assert.That(rows.Any(row => row.Field == PsdSyncField.Visibility), Is.False);
            Assert.That(rows.All(row => row.Status == PsdSyncStatus.Consistent && !row.CanApply), Is.True);
            current.Prefab.ParentId = 27;
            Assert.That(Row(baseline, current, PsdSyncField.Parent).Status, Is.EqualTo(PsdSyncStatus.PrefabOnly));
            current.Workbench = null;
            Assert.That(Row(baseline, current, PsdSyncField.Presence).Status, Is.Not.EqualTo(PsdSyncStatus.Consistent));
        }

        [Test]
        public void UnbasedMappingOffersOnlyExplicitCandidateAndDoesNotInventChangeHistory()
        {
            var association = new PsdSyncEntry { LayerId = 10, FileId = 100, BaselineFields = 0 };
            var current = Entry("Raw", "Configured", "Manual");
            var row = Row(association, current, PsdSyncField.Name);
            Assert.That(row.Status, Is.EqualTo(PsdSyncStatus.Unbased));
            Assert.That(row.Baseline, Is.Null);
            Assert.That(row.Proposed, Is.EqualTo("Configured"));
            Assert.That(row.CanApply, Is.True);
            Assert.That(row.HasSourceConflict, Is.False);
            Assert.Throws<InvalidOperationException>(() => PsdPrefabSyncPlanner.Advance(association, current, PsdSyncField.Name));
            current.Prefab.Name = "Configured";
            var advanced = PsdPrefabSyncPlanner.Advance(association, current, PsdSyncField.Name);
            Assert.That(Row(advanced, current, PsdSyncField.Name).Status, Is.EqualTo(PsdSyncStatus.Consistent));
            Assert.That(Row(advanced, current, PsdSyncField.Parent).Status, Is.EqualTo(PsdSyncStatus.Unbased));
        }

        [Test]
        public void NewlyObservedLayerHasNoImplicitBaselineEvenWhenValuesAreEqual()
        {
            Assert.That(Row(null, Entry(), PsdSyncField.Name).Status, Is.EqualTo(PsdSyncStatus.Unbased));
            var current = Entry();
            var advanced = PsdPrefabSyncPlanner.Advance(null, current, PsdSyncField.Name);
            Assert.That(Row(advanced, current, PsdSyncField.Name).Status, Is.EqualTo(PsdSyncStatus.Consistent));
            Assert.That(Row(advanced, current, PsdSyncField.Presence).Status, Is.EqualTo(PsdSyncStatus.Unbased));
        }

        [TestCase(0)]
        [TestCase(101)]
        public void MissingOrReplacedFileIdentityNeverProducesWritableRows(long fileId)
        {
            var current = Entry("New", "New", "Title");
            current.FileId = fileId;
            var rows = PsdPrefabSyncPlanner.Compare(new[] { Entry() }, new[] { current });
            Assert.That(rows.All(row => row.Status == PsdSyncStatus.Unmapped && !row.CanApply), Is.True);
        }

        [Test]
        public void NonZeroSignedFileIdentityCanBeAppliedAndAdvanced()
        {
            var before = Entry();
            var current = Entry("New", "New", "Title");
            before.FileId = current.FileId = -123;
            Assert.That(Row(before, current, PsdSyncField.Name).CanApply, Is.True);
            current.Prefab.Name = "New";
            var verified = PsdPrefabSyncPlanner.Advance(before, current, PsdSyncField.Name);
            Assert.That(verified.FileId, Is.EqualTo(-123));
            Assert.That(Row(verified, current, PsdSyncField.Name).Status, Is.EqualTo(PsdSyncStatus.Consistent));
        }

        [Test]
        public void ExportDifferencesAtBaselineAndKnownExcludedLayersAreNotNewChanges()
        {
            var exported = Entry("PSD", "Workbench", "GeneratedContainer");
            exported.Prefab.HasPosition = false;
            var excluded = new PsdSyncEntry { LayerId = 11, Psd = new PsdSyncValues { Name = "Disabled" } };
            var rows = new[] { exported, excluded };
            Assert.That(PsdPrefabSyncPlanner.Compare(rows, rows).All(row => row.Status == PsdSyncStatus.Consistent), Is.True);
            var now = new PsdSyncEntry { LayerId = 11, Psd = new PsdSyncValues { Name = "Changed" } };
            Assert.That(Row(excluded, now, PsdSyncField.Name).Status, Is.EqualTo(PsdSyncStatus.Unmapped));
            Assert.That(Row(excluded, now, PsdSyncField.Name).CanApply, Is.False);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void DuplicateLayerOrFileIdentityNeverSilentlyPairs(bool duplicateLayer)
        {
            var first = Entry();
            var second = Entry();
            second.LayerId = duplicateLayer ? 10 : 20;
            second.FileId = duplicateLayer ? 200 : 100;
            var rows = PsdPrefabSyncPlanner.Compare(null, new[] { first, second });
            Assert.That(rows.All(row => row.Status == PsdSyncStatus.Unmapped && !row.CanApply), Is.True);
        }

        [Test]
        public void AmbiguousBaselineAndMissingCurrentEntryAreNotGuessed()
        {
            var first = Entry();
            var duplicate = Entry();
            duplicate.FileId = 200;
            Assert.That(PsdPrefabSyncPlanner.Compare(new[] { first, duplicate }, new[] { Entry() })
                .All(row => row.Status == PsdSyncStatus.Unmapped), Is.True);
            Assert.That(PsdPrefabSyncPlanner.Compare(new[] { first }, null)
                .All(row => row.Status == PsdSyncStatus.Unmapped), Is.True);
        }

        [Test]
        public void SourceAndPrefabDeletionArePresenceDifferencesNotPatchRequests()
        {
            var sourceDeleted = Entry();
            sourceDeleted.Psd = sourceDeleted.Workbench = null;
            var sourceRow = Row(Entry(), sourceDeleted, PsdSyncField.Presence);
            Assert.That(sourceRow.Status, Is.EqualTo(PsdSyncStatus.SourceOnly));
            Assert.That(sourceRow.CanApply, Is.False);
            Assert.That(Row(Entry(), sourceDeleted, PsdSyncField.Name).CanApply, Is.False);
            var targetDeleted = Entry();
            targetDeleted.Prefab = null;
            Assert.That(Row(Entry(), targetDeleted, PsdSyncField.Presence).Status, Is.EqualTo(PsdSyncStatus.PrefabOnly));
            Assert.Throws<InvalidOperationException>(() => PsdPrefabSyncPlanner.Advance(Entry(), targetDeleted, PsdSyncField.Presence));
        }

        [Test]
        public void AllAbsentIsDistinctFromMissingBaselineAndCanConfirmDeletionOnly()
        {
            var absent = new PsdSyncEntry { LayerId = 10, FileId = 100 };
            var advanced = PsdPrefabSyncPlanner.Advance(Entry(), absent, PsdSyncField.Presence);
            Assert.That(Row(advanced, absent, PsdSyncField.Presence).Status, Is.EqualTo(PsdSyncStatus.Consistent));
            Assert.That(Row(advanced, absent, PsdSyncField.Name).Status, Is.EqualTo(PsdSyncStatus.Unbased));
            Assert.That(Row(null, absent, PsdSyncField.Presence).Status, Is.EqualTo(PsdSyncStatus.Unbased));
        }

        [Test]
        public void AdvanceRetainsUnreviewedDifferencesAndDoesNotMutateEitherInput()
        {
            var baseline = Entry();
            var verified = Entry("New", "New", "New");
            verified.Workbench.Order++;
            var advanced = PsdPrefabSyncPlanner.Advance(baseline, verified, PsdSyncField.Name);
            Assert.That(Row(advanced, verified, PsdSyncField.Name).Status, Is.EqualTo(PsdSyncStatus.Consistent));
            Assert.That(Row(advanced, verified, PsdSyncField.Order).Status, Is.EqualTo(PsdSyncStatus.SourceOnly));
            advanced.Psd.Name = "Other";
            Assert.That(Row(baseline, verified, PsdSyncField.Name).Baseline, Does.Contain("Title"));
            Assert.That(verified.Psd.Name, Is.EqualTo("New"));
        }

        [Test]
        public void AcceptedPsdEditRemainsConsistentAcrossRepeatedReviewsDespiteWorkbenchOverride()
        {
            var baseline = Entry("Raw", "Override", "Override");
            var verified = Entry("Changed", "Override", "Changed");
            var advanced = PsdPrefabSyncPlanner.Advance(baseline, verified, PsdSyncField.Name);
            var reviewedAgain = PsdPrefabSyncPlanner.Advance(advanced, verified, PsdSyncField.Name);
            Assert.That(Row(reviewedAgain, verified, PsdSyncField.Name).Status, Is.EqualTo(PsdSyncStatus.Consistent));
            verified.Workbench.Name = "NewOverride";
            Assert.That(Row(reviewedAgain, verified, PsdSyncField.Name).Proposed, Is.EqualTo("NewOverride"));
        }

        [Test]
        public void AdvanceRejectsUnresolvedSourceDisagreementEvenIfOneSourceMatchesTarget()
        {
            Assert.Throws<InvalidOperationException>(() => PsdPrefabSyncPlanner.Advance(
                Entry(), Entry("Psd", "Workbench", "Workbench"), PsdSyncField.Name));
        }

        [Test]
        public void PositionRequiresKnownBaselineAndUnchangedParent()
        {
            var culture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                var current = Entry();
                current.Psd.X = current.Workbench.X = current.Prefab.X = 1.25f;
                current.Psd.Y = current.Workbench.Y = current.Prefab.Y = -2.5f;
                Assert.That(Row(null, current, PsdSyncField.Position).Psd, Is.EqualTo("1.25, -2.5"));
                var advanced = PsdPrefabSyncPlanner.Advance(null, current, PsdSyncField.Position);
                Assert.That(Row(null, current, PsdSyncField.Position).CanApply, Is.False);
                Assert.That(Row(advanced, current, PsdSyncField.Position).Status, Is.EqualTo(PsdSyncStatus.Consistent));
                current.Workbench.X = 5;
                Assert.That(Row(advanced, current, PsdSyncField.Position).CanApply, Is.True);
                current.Workbench.ParentId = 42;
                Assert.That(Row(advanced, current, PsdSyncField.Position).CanApply, Is.False);
                current.Workbench.ParentId = 0;
                Assert.Throws<InvalidOperationException>(() => PsdPrefabSyncPlanner.Advance(advanced, current, PsdSyncField.Position));
                current.Psd.HasPosition = false;
                Assert.That(Row(advanced, current, PsdSyncField.Position).CanApply, Is.False);
                Assert.Throws<InvalidOperationException>(() => PsdPrefabSyncPlanner.Advance(advanced, current, PsdSyncField.Position));
            }
            finally { CultureInfo.CurrentCulture = culture; }
        }

        [TestCase(float.NaN)]
        [TestCase(float.PositiveInfinity)]
        public void NonFinitePositionIsNotEvidenceOfEquivalence(float coordinate)
        {
            var current = Entry();
            current.Psd.X = current.Workbench.X = current.Prefab.X = coordinate;
            Assert.That(Row(null, current, PsdSyncField.Position).CanApply, Is.False);
            Assert.Throws<InvalidOperationException>(() => PsdPrefabSyncPlanner.Advance(null, current, PsdSyncField.Position));
        }

        [TestCase(PsdSyncField.Parent)]
        [TestCase(PsdSyncField.Order)]
        public void StructuralChangesAreReviewOnly(PsdSyncField field)
        {
            var current = Entry();
            current.Workbench.ParentId = 77;
            current.Workbench.Order = 3;
            var row = Row(Entry(), current, field);
            Assert.That(row.Status, Is.EqualTo(PsdSyncStatus.SourceOnly));
            Assert.That(row.CanApply, Is.False);
        }

        [Test]
        public void KnownUnityPrefixIsPreservedButManualOrConfiguredPrefixChangesAreNotHidden()
        {
            WithRules(() =>
            {
                var baseline = Entry("Title", "Title", "Label_Title");
                var row = Row(baseline, Entry("New", "New", "Label_Title"), PsdSyncField.Name);
                Assert.That(row.Proposed, Is.EqualTo("Label_New"));
                Assert.That(row.Status, Is.EqualTo(PsdSyncStatus.SourceOnly));
                var manual = Row(baseline, Entry("Title", "Title", "Picture_Title"), PsdSyncField.Name);
                Assert.That(manual.Status, Is.EqualTo(PsdSyncStatus.PrefabOnly));
                Assert.That(manual.Proposed, Is.EqualTo("Label_Title"));
                var configured = Row(Entry("Title", "Label_Title", "Label_Title"),
                    Entry("Title", "Picture_Title", "Label_Title"), PsdSyncField.Name);
                Assert.That(configured.Status, Is.EqualTo(PsdSyncStatus.SourceOnly));
                Assert.That(configured.Proposed, Is.EqualTo("Picture_Title"));
            });
        }

        [Test]
        public void SourceSemanticAgreementDoesNotDiscardConfiguredPrefixesOrAcceptUnknownPrefixes()
        {
            WithRules(() =>
            {
                var baseline = Entry("Title", "Label_Title", "Label_Title");
                var agreed = Row(baseline, Entry("New", "Label_New", "Label_Title"), PsdSyncField.Name);
                Assert.That(agreed.HasSourceConflict, Is.False);
                Assert.That(agreed.Proposed, Is.EqualTo("Label_New"));
                var different = Row(baseline, Entry("Picture_New", "Label_New", "Label_Title"), PsdSyncField.Name);
                Assert.That(different.HasSourceConflict, Is.True);
                Assert.That(different.CanApply, Is.False);
                var unknown = Row(Entry("Title", "Title", "Unknown_Title"),
                    Entry("New", "New", "Unknown_Title"), PsdSyncField.Name);
                Assert.That(unknown.Proposed, Is.EqualTo("New"));
            });
        }

        private static void WithRules(Action action)
        {
            // 沿用注册表既有测试的清理方式，还原动态提供器而不是冻结当前映射污染 Editor。
            var oldProvider = (Func<IReadOnlyDictionary<string, string>>)typeof(PsdComponentPrefixRules)
                .GetField("_provider", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var oldValidationProvider = (Func<IReadOnlyDictionary<string, string>>)typeof(PsdComponentPrefixRules)
                .GetField("_validationProvider", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var rules = new Dictionary<string, string> { ["TmpText"] = "Label", ["Image"] = "Picture" };
            try
            {
                PsdComponentPrefixRules.Register(() => rules);
                action();
            }
            finally
            {
                if (oldProvider == null) PsdComponentPrefixRules.Clear();
                else PsdComponentPrefixRules.Register(oldProvider, oldValidationProvider);
            }
        }

        private static PsdSyncEntry Entry(string psd = "Title", string workbench = "Title", string prefab = "Title")
        {
            return new PsdSyncEntry
            {
                LayerId = 10, FileId = 100,
                Psd = Values(psd), Workbench = Values(workbench), Prefab = Values(prefab)
            };
        }

        private static PsdSyncValues Values(string name)
        {
            return new PsdSyncValues { Name = name, Visible = true, HasPosition = true, X = 1, Y = 2, ParentId = 0, Order = 0 };
        }

        private static PsdSyncDifference Row(PsdSyncEntry baseline, PsdSyncEntry current, PsdSyncField field)
        {
            return PsdPrefabSyncPlanner.Compare(baseline == null ? null : new[] { baseline }, new[] { current })
                .Single(row => row.LayerId == current.LayerId && row.Field == field);
        }
    }
}
