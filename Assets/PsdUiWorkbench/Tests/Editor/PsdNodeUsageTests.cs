using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdNodeUsageTests
    {
        private sealed class Repository : IPsdNodeNameRepository
        {
            private readonly Dictionary<string, PsdNodeNameState> _states = new Dictionary<string, PsdNodeNameState>();
            public bool FailSave;
            public int Saves;
            public PsdNodeNameState Load(string guid)
                => _states.TryGetValue(guid, out var state) ? state : new PsdNodeNameState();
            public void Save(string guid, PsdNodeNameState state)
            {
                if (FailSave) throw new IOException("模拟名称与用途保存失败。");
                _states[guid] = state;
                Saves++;
            }
        }

        private static PsdNode Layer(int id, string name, int? parent = null, bool group = false,
            bool imported = true, bool flatten = false, PsdLayerKind kind = PsdLayerKind.NonText)
            => new PsdNode(id, parent, name, group, imported, true, flatten,
                group && !flatten ? "" : "sprite" + id, new PixelRect(0, 0, 30, 40), id, kind);

        private static PsdDocumentSnapshot Document(string guid = "asset")
            => new PsdDocumentSnapshot(guid, 100, 200, new[]
            {
                Layer(1, "Panel", group: true), Layer(2, "Background", 1),
                Layer(3, "Title", 1, kind: PsdLayerKind.Text), Layer(4, "Outside"),
                Layer(5, "Nested", 1, group: true), Layer(6, "NestedBackground", 5),
                Layer(7, "NotImported", 1, imported: false), Layer(8, "Merged", group: true, flatten: true),
                Layer(9, "MergedChild", 8)
            });

        private static void DeleteConfig(string guid)
        {
            string path = PsdNodeNameRepository.GetConfigPath(guid);
            var config = AssetDatabase.LoadAssetAtPath<PsdNodeNameConfig>(path);
            if (config != null) Undo.ClearUndo(config);
            AssetDatabase.DeleteAsset(path);
        }

        [Test]
        public void RenamingResettingAndRootNameChangesPreserveConfirmedUsageAndFrozenSnapshot()
        {
            var session = new PsdSession();
            session.Refresh(Document());
            Assert.That(session.SetNodesNamePinned(new[] { 2, 7 }, true), Is.True);
            var usage = new PsdNodeUsage(PsdNodeUsageKind.Image, source: PsdNodeUsageSource.AcceptedAi);
            Assert.That(session.SetNodesUsage(new[] { 2 }, usage), Is.True);
            var frozen = session.CaptureNames();
            Assert.That(session.SetNodeNames(new Dictionary<int, string> { [2] = "ConfirmBackground" }), Is.True);
            Assert.That(session.SetDocumentRootName("BattleMenu"), Is.True);
            Assert.That(session.GetNodeUsage(2), Is.EqualTo(usage));
            Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 2, 7 }));
            Assert.That(session.ResetNodeNames(new[] { 2 }), Is.True);
            Assert.That(session.GetNodeUsage(2), Is.EqualTo(usage));
            Assert.That(session.IsNodeNamePinned(2), Is.True);
            Assert.That(session.GetDocumentRootName(), Is.EqualTo("BattleMenu"));
            Assert.That(session.GetNodeName(2), Is.EqualTo("Background"));
            Assert.That(session.SetNodesUsage(new[] { 2 }, new PsdNodeUsage(PsdNodeUsageKind.Ordinary, false)), Is.True);
            Assert.That(frozen.GetUsage(2), Is.EqualTo(usage));
            Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 2, 7 }));
            Assert.That(session.SetNodeEdits(new Dictionary<int, string> { [2] = "LegacyEdited" },
                new Dictionary<int, PsdNodeUsage> { [2] = usage }), Is.True);
            Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 2, 7 }));
            Assert.That(session.ClearNodeUsages(new[] { 2 }), Is.True);
            Assert.That(session.IsNodeNamePinned(2), Is.True);
        }

        [Test]
        public void UnrelatedOldOrphanOrMissingTargetDoesNotBlockNamesOrIndependentUsageChanges()
        {
            var repository = new Repository();
            var orphan = new PsdNodeUsage(PsdNodeUsageKind.Button, hitTargetLayerId: 888);
            var missingTarget = new PsdNodeUsage(PsdNodeUsageKind.Button, hitTargetLayerId: 999);
            repository.Save("asset", new PsdNodeNameState(usages: new Dictionary<int, PsdNodeUsage>
            {
                [99] = orphan, [1] = missingTarget
            }));
            var session = new PsdSession(nameRepository: repository);
            session.Refresh(Document());
            Assert.That(session.SetNodeNames(new Dictionary<int, string> { [1] = "Renamed" }), Is.True);
            Assert.That(session.SetNodesUsage(new[] { 4 }, new PsdNodeUsage(PsdNodeUsageKind.Image)), Is.True);
            Assert.That(session.CaptureNames().GetUsage(99), Is.EqualTo(orphan));
            Assert.That(session.GetNodeUsage(99), Is.Null);
            Assert.That(session.GetNodeUsage(1), Is.EqualTo(missingTarget));
            Assert.That(session.GetNodeName(1), Is.EqualTo("Renamed"));
        }

        [Test]
        public void FailedSaveKeepsPublishedSnapshotNamesUsageVersionAndEventsUnchanged()
        {
            var repository = new Repository();
            var session = new PsdSession(nameRepository: repository);
            session.Refresh(Document());
            var before = new PsdNodeUsage(PsdNodeUsageKind.Image);
            session.SetNodesUsage(new[] { 2 }, before);
            var snapshot = session.CaptureNames();
            long version = session.ContextVersion;
            int changes = 0;
            session.ContextChanged += () => changes++;
            repository.FailSave = true;
            Assert.That(session.SetNodeEdits(new Dictionary<int, string> { [2] = "After" },
                new Dictionary<int, PsdNodeUsage> { [2] = new PsdNodeUsage(PsdNodeUsageKind.Ordinary, false) }), Is.False);
            Assert.That(session.ClearNodeUsages(new[] { 2 }), Is.False);
            Assert.That(session.CaptureNames(), Is.SameAs(snapshot));
            Assert.That(repository.Load("asset"), Is.SameAs(snapshot));
            Assert.That(session.GetNodeName(2), Is.EqualTo("Background"));
            Assert.That(session.GetNodeUsage(2), Is.EqualTo(before));
            Assert.That(session.ContextVersion, Is.EqualTo(version));
            Assert.That(changes, Is.Zero);
        }

        [Test]
        public void ReimportRetainsOrphansByGuidAndIdWithoutMigratingEqualNames()
        {
            var repository = new Repository();
            var session = new PsdSession(nameRepository: repository);
            session.Refresh(Document());
            var usage = new PsdNodeUsage(PsdNodeUsageKind.Image, source: PsdNodeUsageSource.AcceptedAi);
            session.SetNodeEdits(new Dictionary<int, string> { [2] = "SavedBackground" },
                new Dictionary<int, PsdNodeUsage> { [2] = usage });
            session.Refresh(new PsdDocumentSnapshot("asset", 100, 200, new[] { Layer(42, "Background") }));
            Assert.That(session.CaptureNames().GetUsage(2), Is.EqualTo(usage));
            Assert.That(session.GetNodeUsage(2), Is.Null, "不存在的实际 ID 不能泄漏孤立用途。");
            Assert.That(session.GetNodeUsage(42), Is.Null);
            Assert.That(session.SetNodeNames(new Dictionary<int, string> { [42] = "Renamed" }), Is.True);
            session.Refresh(new PsdDocumentSnapshot("other", 100, 200, new[] { Layer(2, "Background") }));
            Assert.That(session.GetNodeUsage(2), Is.Null, "不同 PSD 的相同 layer ID 不能串用。");
            session.Refresh(new PsdDocumentSnapshot("asset", 100, 200, new[] { Layer(2, "Reimported") }));
            Assert.That(session.GetNodeUsage(2), Is.EqualTo(usage));
            Assert.That(session.GetNodeName(2), Is.EqualTo("SavedBackground"));
        }

        [Test]
        public void UsageSnapshotIsImmutableAndEqualityIncludesEveryUsageAttribute()
        {
            var original = new PsdNodeUsage(PsdNodeUsageKind.Button, true, 2, PsdNodeUsageSource.AcceptedAi);
            var input = new Dictionary<int, PsdNodeUsage> { [1] = original };
            var snapshot = new PsdNodeNameState(usages: input);
            input.Clear();
            Assert.That(snapshot.GetUsage(1), Is.EqualTo(original));
            Assert.Throws<NotSupportedException>(() => ((IDictionary<int, PsdNodeUsage>)snapshot.Usages).Clear());
            var equivalent = new PsdNodeNameState(usages: new Dictionary<int, PsdNodeUsage>
                { [1] = new PsdNodeUsage(PsdNodeUsageKind.Button, true, 2, PsdNodeUsageSource.AcceptedAi) });
            Assert.That(new HashSet<PsdNodeNameState> { snapshot }.Contains(equivalent), Is.True);
            foreach (var changed in new[]
            {
                new PsdNodeUsage(PsdNodeUsageKind.Image),
                new PsdNodeUsage(PsdNodeUsageKind.Button, false, 2, PsdNodeUsageSource.AcceptedAi),
                new PsdNodeUsage(PsdNodeUsageKind.Button, true, 6, PsdNodeUsageSource.AcceptedAi),
                new PsdNodeUsage(PsdNodeUsageKind.Button, true, 2, PsdNodeUsageSource.Manual)
            })
                Assert.That(snapshot.Equals(new PsdNodeNameState(usages: new Dictionary<int, PsdNodeUsage> { [1] = changed })), Is.False);
        }

        [Test]
        public void NameOnlyUndoAndRedoPreserveEveryLegacyRecordIncludingOrphanedNames()
        {
            string guid = Guid.NewGuid().ToString("N");
            using var repository = new PsdNodeNameRepository();
            try
            {
                var usage = new PsdNodeUsage(PsdNodeUsageKind.Button, false, 999, PsdNodeUsageSource.AcceptedAi);
                var initial = new PsdNodeNameState(new Dictionary<int, string> { [404] = "OrphanedName" }, "BattleMenu",
                    new Dictionary<int, PsdNodeUsage> { [1] = usage, [404] = usage });
                repository.Save(guid, initial);
                var session = new PsdSession(nameRepository: repository);
                session.Refresh(Document(guid));
                repository.Changed += session.RestoreNames;
                Assert.That(session.SetNodeNames(new Dictionary<int, string> { [1] = "Btn_Confirm" }), Is.True);
                Assert.That(session.CaptureNames().Usages, Is.EqualTo(initial.Usages));
                Assert.That(session.CaptureNames().Overrides[404], Is.EqualTo("OrphanedName"));
                Undo.PerformUndo();
                Assert.That(session.CaptureNames(), Is.EqualTo(initial));
                Undo.PerformRedo();
                Assert.That(session.GetNodeName(1), Is.EqualTo("Btn_Confirm"));
                Assert.That(session.CaptureNames().Usages, Is.EqualTo(initial.Usages));
                using var reopened = new PsdNodeNameRepository();
                Assert.That(reopened.Load(guid), Is.EqualTo(session.CaptureNames()));
            }
            finally { DeleteConfig(guid); }
        }

        [Test]
        public void RealAssetRoundTripUndoAndRedoRestoreNamesAndUsageAsOneSnapshot()
        {
            string guid = Guid.NewGuid().ToString("N");
            using var repository = new PsdNodeNameRepository();
            try
            {
                var session = new PsdSession(nameRepository: repository);
                session.Refresh(Document(guid));
                repository.Changed += session.RestoreNames;
                var usage = new PsdNodeUsage(PsdNodeUsageKind.Button, false, 6, PsdNodeUsageSource.AcceptedAi);
                Assert.That(session.SetNodeEdits(new Dictionary<int, string> { [1] = "ConfirmPanel" },
                    new Dictionary<int, PsdNodeUsage> { [1] = usage }), Is.True);
                var snapshot = session.CaptureNames();
                repository.Save(guid, snapshot);
                using (var reopened = new PsdNodeNameRepository())
                    Assert.That(reopened.Load(guid), Is.EqualTo(snapshot));
                long version = session.ContextVersion;
                Undo.PerformUndo();
                Assert.That(session.GetNodeName(1), Is.EqualTo("Panel"));
                Assert.That(session.GetNodeUsage(1), Is.Null);
                Assert.That(session.ContextVersion, Is.EqualTo(version + 1));
                Assert.That(repository.Load(guid).Overrides, Is.Empty);
                Assert.That(repository.Load(guid).Usages, Is.Empty);
                Undo.PerformRedo();
                Assert.That(session.GetNodeName(1), Is.EqualTo("ConfirmPanel"));
                Assert.That(session.GetNodeUsage(1), Is.EqualTo(usage));
                Assert.That(session.ContextVersion, Is.EqualTo(version + 2));
                AssetDatabase.ImportAsset(PsdNodeNameRepository.GetConfigPath(guid), ImportAssetOptions.ForceUpdate);
                using (var reopened = new PsdNodeNameRepository())
                    Assert.That(reopened.Load(guid), Is.EqualTo(snapshot));
            }
            finally { DeleteConfig(guid); }
        }

        [Test]
        public void WriteThenFailRollsBackBothPartsOnDiskAndMemoryWithoutConsumingUnrelatedUndo()
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdNodeNameRepository.GetConfigPath(guid);
            using var repository = new PsdNodeNameRepository();
            var unrelated = ScriptableObject.CreateInstance<PsdNodeNameConfig>();
            try
            {
                var before = new PsdNodeNameState(new Dictionary<int, string> { [2] = "Before" }, "BattleMenu",
                    new Dictionary<int, PsdNodeUsage> { [2] = new PsdNodeUsage(PsdNodeUsageKind.Image) });
                repository.Save(guid, before);
                byte[] bytes = File.ReadAllBytes(path);
                Undo.IncrementCurrentGroup();
                Undo.RegisterCompleteObjectUndo(unrelated, "保留无关撤销");
                unrelated.name = "UnrelatedChanged";
                Undo.IncrementCurrentGroup();
                using (var failing = new PsdNodeNameRepository(config =>
                {
                    AssetDatabase.SaveAssetIfDirty(config);
                    throw new IOException("模拟已经写入后失败。");
                }))
                {
                    var session = new PsdSession(nameRepository: failing);
                    session.Refresh(Document(guid));
                    var snapshot = session.CaptureNames();
                    long version = session.ContextVersion;
                    int changes = 0;
                    session.ContextChanged += () => changes++;
                    Assert.That(session.SetNodeEdits(new Dictionary<int, string> { [2] = "After" },
                        new Dictionary<int, PsdNodeUsage> { [2] = new PsdNodeUsage(PsdNodeUsageKind.Ordinary, false) }), Is.False);
                    Assert.That(session.CaptureNames(), Is.SameAs(snapshot));
                    Assert.That(session.ContextVersion, Is.EqualTo(version));
                    Assert.That(changes, Is.Zero);
                    Assert.That(failing.Load(guid), Is.EqualTo(before));
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
                }
                Undo.PerformUndo();
                Assert.That(unrelated.name, Is.Not.EqualTo("UnrelatedChanged"));
                Assert.That(repository.Load(guid), Is.EqualTo(before));
            }
            finally
            {
                DeleteConfig(guid);
                Undo.ClearUndo(unrelated);
                UnityEngine.Object.DestroyImmediate(unrelated);
            }
        }

        [Test]
        public void FirstUsageSaveFailureLeavesNoAssetAndRepositoryRejectsNullLegacyRecordBeforeWriting()
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdNodeNameRepository.GetConfigPath(guid);
            using (var failing = new PsdNodeNameRepository(_ => throw new IOException("首次保存失败。")))
            {
                var session = new PsdSession(nameRepository: failing);
                session.Refresh(Document(guid));
                Assert.That(session.SetNodesUsage(new[] { 2 }, new PsdNodeUsage(PsdNodeUsageKind.Image)), Is.False);
                Assert.That(session.GetNodeUsage(2), Is.Null);
                Assert.That(File.Exists(path) || File.Exists(path + ".meta"), Is.False);
            }
            using var repository = new PsdNodeNameRepository();
            Assert.Throws<ArgumentException>(() => repository.Save(guid,
                new PsdNodeNameState(usages: new Dictionary<int, PsdNodeUsage> { [2] = null })));
            Assert.That(File.Exists(path) || File.Exists(path + ".meta"), Is.False);
        }

        [Test]
        public void UnknownLegacyUsageValuesRoundTripThroughNameOnlySaveWithoutSemanticValidation()
        {
            string guid = Guid.NewGuid().ToString("N");
            using var repository = new PsdNodeNameRepository();
            try
            {
                var unknown = new PsdNodeUsage((PsdNodeUsageKind)99, true, 999, (PsdNodeUsageSource)99);
                var state = new PsdNodeNameState(usages: new Dictionary<int, PsdNodeUsage> { [2] = unknown });
                repository.Save(guid, state);
                var session = new PsdSession(nameRepository: repository);
                session.Refresh(Document(guid));
                Assert.That(session.SetNodeNames(new Dictionary<int, string> { [2] = "Renamed" }), Is.True);
                using var reopened = new PsdNodeNameRepository();
                Assert.That(reopened.Load(guid).GetUsage(2), Is.EqualTo(unknown));
                Assert.That(reopened.Load(guid).Overrides[2], Is.EqualTo("Renamed"));
            }
            finally { DeleteConfig(guid); }
        }

        [Test]
        public void LegacyConfigWithoutUsageFieldLoadsNamesAndHasNoInferredUsage()
        {
            var config = ScriptableObject.CreateInstance<PsdNodeNameConfig>();
            try
            {
                JsonUtility.FromJsonOverwrite("{\"_assetGuid\":\"legacy\",\"_rootName\":\"BattleMenu\",\"_overrides\":[{\"Id\":2,\"Name\":\"Btn_Close\"}]}", config);
                var state = config.Read();
                Assert.That(state.Overrides[2], Is.EqualTo("Btn_Close"));
                Assert.That(state.RootName, Is.EqualTo("BattleMenu"));
                Assert.That(state.Usages, Is.Empty);
                Assert.That(state.GetUsage(2), Is.Null);
            }
            finally { UnityEngine.Object.DestroyImmediate(config); }
        }
    }
}
