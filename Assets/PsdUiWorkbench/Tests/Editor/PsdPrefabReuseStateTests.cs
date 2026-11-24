using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdPrefabReuseStateTests
    {
        private sealed class Repository : IPsdPrefabReuseRepository
        {
            public readonly Dictionary<string, PsdPrefabReuseState> States = new Dictionary<string, PsdPrefabReuseState>();
            public int Saves;
            public bool Fail;
            public PsdPrefabReuseState Load(string guid) => States.TryGetValue(guid, out var state) ? state : new PsdPrefabReuseState();
            public void Save(string guid, PsdPrefabReuseState state)
            {
                if (Fail) throw new InvalidOperationException("模拟保存失败");
                Saves++;
                States[guid] = state;
            }
        }

        private static PsdNode Group(int id, int? parent = null, bool flatten = false)
            => new PsdNode(id, parent, "相同名称", true, true, true, flatten, "", default, id);
        private static PsdNode Image(int id, int parent)
            => new PsdNode(id, parent, "图标", false, true, true, false, "sprite" + id, new PixelRect(0, 0, 10, 20), id);
        private static PsdDocumentSnapshot Document(string guid = "first")
            => new PsdDocumentSnapshot(guid, 100, 100, new[] { Group(1), Image(2, 1), Group(3), Image(4, 3), Group(5, 3), Image(6, 5), Group(7), Image(8, 7) });

        [Test]
        public void SnapshotsAreDefensiveAndResolveOnlyExactRoots()
        {
            var sources = new List<PsdPrefabReuseSource> { new PsdPrefabReuseSource(1, 3, "Card") };
            var references = new Dictionary<int, int> { [3] = 1 };
            var state = new PsdPrefabReuseState(sources, references, 4);
            sources.Clear(); references.Clear();
            Assert.That(state.GetSource(3).Key, Is.EqualTo(3));
            Assert.That(state.GetSource(2), Is.Null);
            Assert.That(state.IsReplacedDescendant(Document(), 4), Is.True);
            Assert.That(state.IsReplacedDescendant(Document(), 3), Is.False);
            var equivalent = new PsdPrefabReuseState(new[] { new PsdPrefabReuseSource(1, 3, "Card") }, new Dictionary<int, int> { [3] = 1 }, 4);
            Assert.That(state, Is.EqualTo(equivalent));
            Assert.That(state.GetHashCode(), Is.EqualTo(equivalent.GetHashCode()));
            Assert.That(state, Is.Not.EqualTo(new PsdPrefabReuseState(equivalent.Sources.Values, equivalent.References, 5)));
        }

        [Test]
        public void BatchRejectsMixedAndOverlappingRootsWithoutPublishingAnything()
        {
            var repository = new Repository();
            var session = new PsdSession(prefabReuseRepository: repository);
            session.Refresh(Document());
            Assert.That(session.SetPrefabReuseSource(1, "Card", out _), Is.True);
            long version = session.ContextVersion;
            var before = session.CapturePrefabReuse();
            Assert.That(session.SetPrefabReuseReferences(new[] { 3, 999 }, 1, out var mixed), Is.False);
            Assert.That(mixed, Is.Not.Empty);
            Assert.That(session.SetPrefabReuseReferences(new[] { 3, 5 }, 1, out _), Is.False);
            Assert.That(session.SetPrefabReuseReferences(new[] { 1, 3 }, 1, out _), Is.False);
            Assert.That(session.CapturePrefabReuse(), Is.SameAs(before));
            Assert.That(session.ContextVersion, Is.EqualTo(version));
            Assert.That(repository.Saves, Is.EqualTo(1));
            Assert.That(session.SetPrefabReuseReferences(new[] { 3, 7 }, 1, out _), Is.True);
            Assert.That(repository.Saves, Is.EqualTo(2));
        }

        [Test]
        public void FailedSavePreservesVersionAndAllOtherSessionEdits()
        {
            var repository = new Repository();
            var session = new PsdSession(prefabReuseRepository: repository);
            session.Refresh(Document());
            session.SetNodeNames(new Dictionary<int, string> { [1] = "Manual" }, true);
            session.SetNodeAnnotation(1, "说明");
            session.SetNodeVisible(1, false);
            session.SetNodeExportable(7, false);
            var names = session.CaptureNames();
            var annotations = session.CaptureAnnotations();
            var visibility = session.CaptureVisibility();
            long version = session.ContextVersion;
            repository.Fail = true;
            Assert.That(session.SetPrefabReuseSource(1, "Card", out var error), Is.False);
            Assert.That(error, Is.Not.Empty);
            Assert.That(session.CapturePrefabReuse().Sources, Is.Empty);
            Assert.That(session.ContextVersion, Is.EqualTo(version));
            repository.Fail = false;
            Assert.That(session.SetPrefabReuseSource(1, "Card", out _), Is.True);
            Assert.That(session.CaptureNames(), Is.SameAs(names));
            Assert.That(session.CaptureAnnotations(), Is.SameAs(annotations));
            Assert.That(session.CaptureVisibility().HiddenLayerIds, Is.EqualTo(visibility.HiddenLayerIds));
            Assert.That(session.IsNodeExportEnabled(7), Is.False);
        }

        [Test]
        public void StableKeysSurviveRenameAndDeletionAndStaleRelationshipsSurviveReimport()
        {
            var session = new PsdSession();
            session.Refresh(Document());
            Assert.That(session.SetPrefabReuseSource(1, "Card", out _), Is.True);
            Assert.That(session.SetPrefabReuseReferences(new[] { 3 }, 1, out _), Is.True);
            Assert.That(session.SetPrefabReuseSource(1, "RenamedCard", out _), Is.True);
            Assert.That(session.CapturePrefabReuse().Sources[1].Key, Is.EqualTo(1));
            session.Refresh(new PsdDocumentSnapshot("first", 100, 100, new[] { Group(7), Image(8, 7) }));
            Assert.That(session.CapturePrefabReuse().References[3], Is.EqualTo(1));
            Assert.That(session.ClearPrefabReuse(new[] { 1 }, out _), Is.True);
            Assert.That(session.CapturePrefabReuse().References, Is.Empty);
            Assert.That(session.SetPrefabReuseSource(7, "Card", out _), Is.True);
            Assert.That(session.CapturePrefabReuse().Sources[7].Key, Is.EqualTo(2));
            session.Refresh(Document("second"));
            Assert.That(session.CapturePrefabReuse().Sources, Is.Empty);
        }

        [TestCase("../Card")]
        [TestCase("Card.prefab")]
        [TestCase("CON")]
        [TestCase("lpt1")]
        [TestCase("卡片")]
        [TestCase("")]
        public void UnsafeAssetNamesAreRejected(string name)
        {
            var session = new PsdSession(); session.Refresh(Document());
            Assert.That(session.SetPrefabReuseSource(1, name, out _), Is.False);
        }

        [Test]
        public void NameUniquenessIsWindowsCaseInsensitiveAndExcludedTargetsCannotBeAdded()
        {
            var session = new PsdSession(); session.Refresh(Document());
            Assert.That(session.SetPrefabReuseSource(1, "Card", out _), Is.True);
            Assert.That(session.SetPrefabReuseSource(3, "card", out _), Is.False);
            session.SetNodeExportable(7, false);
            Assert.That(session.SetPrefabReuseReferences(new[] { 7 }, 1, out _), Is.False);
            Assert.That(session.SetPrefabReuseSource(7, "Other", out _), Is.False);
        }

        [Test]
        public void ExportValidationRequiresOnlyActiveSourcesAndNeverRepairsStaleRecords()
        {
            var state = new PsdPrefabReuseState(new[] { new PsdPrefabReuseSource(1, 1, "Card") }, new Dictionary<int, int> { [3] = 1 }, 2);
            var missingSource = new PsdDocumentSnapshot("first", 100, 100, new[] { Group(3), Image(4, 3) });
            Assert.Throws<InvalidOperationException>(() => PsdPrefabReuseRules.Validate(missingSource, new PsdExportState(), state));
            PsdPrefabReuseRules.Validate(missingSource, new PsdExportState(new[] { 3 }), state);
            Assert.That(state.Sources.ContainsKey(1), Is.True);
            Assert.That(state.References.ContainsKey(3), Is.True);
            Assert.Throws<InvalidOperationException>(() => PsdPrefabReuseRules.Validate(Document(), new PsdExportState(new[] { 1 }), state));
        }

        [Test]
        public void SourceWithAllMembersExcludedCanPauseUntilAnActiveReferenceNeedsIt()
        {
            var state = new PsdPrefabReuseState(new[] { new PsdPrefabReuseSource(1, 1, "Card") },
                new Dictionary<int, int> { [3] = 1 }, 2);
            PsdPrefabReuseRules.Validate(Document(), new PsdExportState(new[] { 2, 3 }), state);
            Assert.Throws<InvalidOperationException>(() =>
                PsdPrefabReuseRules.Validate(Document(), new PsdExportState(new[] { 2 }), state));
        }

        [Test]
        public void FlattenAncestorsAndRootOverlapCannotBeIntroduced()
        {
            var session = new PsdSession();
            session.Refresh(new PsdDocumentSnapshot("first", 100, 100,
                new[] { Group(1, flatten: true), Group(3, 1), Image(4, 3), Group(7), Image(8, 7) }));
            Assert.That(session.SetPrefabReuseSource(3, "Card", out _), Is.False);
            Assert.That(session.SetPrefabReuseSource(7, "Other", out _), Is.True);
            Assert.That(session.SetPrefabReuseReferences(new[] { 3 }, 7, out _), Is.False);
            session.Refresh(Document());
            Assert.That(session.SetPrefabReuseSource(3, "Card", out _), Is.True);
            Assert.That(session.SetPrefabReuseSource(5, "Nested", out _), Is.False);
        }

        [Test]
        public void ReferenceMayReplaceExcludedOriginalContentsButNeedsOriginalPlacement()
        {
            var session = new PsdSession();
            session.Refresh(Document());
            session.SetNodeExportable(4, false);
            session.SetNodeExportable(5, false);
            Assert.That(session.SetPrefabReuseSource(1, "Card", out _), Is.True);
            Assert.That(session.SetPrefabReuseReferences(new[] { 3 }, 1, out _), Is.True);
            PsdPrefabReuseRules.Validate(Document(), session.CaptureExport(), session.CapturePrefabReuse());
            var empty = new PsdDocumentSnapshot("first", 100, 100,
                new[] { Group(1), Image(2, 1), Group(3) });
            Assert.Throws<InvalidOperationException>(() =>
                PsdPrefabReuseRules.Validate(empty, new PsdExportState(), session.CapturePrefabReuse()));
        }
    }
}
