using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdNodeNamePinTests
    {
        private static PsdNode Layer(int id, string name, int? parent = null, bool group = false,
            bool imported = true)
            => new PsdNode(id, parent, name, group, imported, true, false,
                group ? "" : "sprite" + id, new PixelRect(0, 0, 30, 40), id);

        private static PsdDocumentSnapshot Document(string guid, params PsdNode[] nodes)
            => new PsdDocumentSnapshot(guid, 100, 200, nodes.Length == 0 ? new[]
            {
                Layer(1, "Panel", group: true), Layer(2, "Title", 1),
                Layer(3, "NotImported", 1, imported: false), Layer(4, "Outside")
            } : nodes);

        private static void DeleteConfig(string guid)
        {
            string path = PsdNodeNameRepository.GetConfigPath(guid);
            var config = AssetDatabase.LoadAssetAtPath<PsdNodeNameConfig>(path);
            if (config != null) Undo.ClearUndo(config);
            AssetDatabase.DeleteAsset(path);
        }

        [Test]
        public void ApplyingNamesPinsExactlyTheBatchAndSameNameCanStillBePinned()
        {
            var session = new PsdSession();
            session.Refresh(Document("asset"));
            long context = session.ContextVersion;
            Assert.That(session.SetNodeNames(new Dictionary<int, string> { [1] = "Menu" }, true), Is.True);
            Assert.That(session.GetNodeName(1), Is.EqualTo("Menu"));
            Assert.That(session.IsNodeNamePinned(1), Is.True);
            Assert.That(session.IsNodeNamePinned(2), Is.False, "父节点固定不能继承到子节点。");
            Assert.That(session.ContextVersion, Is.EqualTo(context + 1));
            Assert.That(session.NamePinsVersion, Is.Zero, "改名和固定同批发生不是纯固定变化。");
            Assert.That(session.SetNodeNames(new Dictionary<int, string> { [2] = "Title" }, true), Is.True);
            Assert.That(session.IsNodeNamePinned(2), Is.True);
            Assert.That(session.NamePinsVersion, Is.EqualTo(1));
            Assert.That(session.SetNodeNames(new Dictionary<int, string> { [2] = "Title" }, true), Is.False);
            Assert.That(session.ContextVersion, Is.EqualTo(context + 2));
        }

        [Test]
        public void ManualPinBatchValidatesEveryIdAndDoesNotChangeHierarchyVisibilityExportOrSelection()
        {
            string guid = Guid.NewGuid().ToString("N");
            int saves = 0;
            using var repository = new PsdNodeNameRepository(config =>
            {
                saves++;
                AssetDatabase.SaveAssetIfDirty(config);
            });
            try
            {
                var session = new PsdSession(nameRepository: repository);
                session.Refresh(Document(guid));
                session.SelectMany(new[] { 1, 4 }, 4);
                session.SetNodeVisible(1, false);
                session.SetNodeExportable(4, false);
                var visibility = session.CaptureVisibility();
                long context = session.ContextVersion;
                int events = 0;
                session.ContextChanged += () =>
                {
                    events++;
                    Assert.That(session.NamePinsVersion, Is.EqualTo(events));
                    Assert.That(session.ContextVersion, Is.EqualTo(context + events));
                };
                Assert.That(session.SetNodesNamePinned(new[] { 1, 1, 3 }, true), Is.True);
                Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 1, 3 }));
                Assert.That(session.IsNodeNamePinned(2), Is.False);
                Assert.That(session.IsNodeNamePinned(3), Is.True, "未独立导入但未排除导出的布局节点仍可手动固定。");
                Assert.That(session.SetNodesNamePinned(new[] { 1, 3 }, true), Is.False);
                var beforeInvalid = session.CaptureNames();
                Assert.That(session.SetNodesNamePinned(new[] { 2, 999 }, true), Is.False);
                Assert.That(session.SetNodesNamePinned(new[] { 1, 999 }, false), Is.False);
                Assert.That(session.SetNodesNamePinned(new[] { 0 }, true), Is.False, "虚拟根不是可持久化节点。");
                Assert.That(session.SetNodesNamePinned(null, true), Is.False);
                Assert.That(session.SetNodesNamePinned(Array.Empty<int>(), true), Is.False);
                Assert.That(session.CaptureNames(), Is.SameAs(beforeInvalid));
                Assert.That(saves, Is.EqualTo(1));
                Assert.That(events, Is.EqualTo(1));
                Assert.That(session.SetNodesNamePinned(new[] { 1, 1 }, false), Is.True);
                Assert.That(session.CaptureNames().PinnedIds, Is.EqualTo(new[] { 3 }));
                Assert.That(saves, Is.EqualTo(2));
                Assert.That(events, Is.EqualTo(2));
                Assert.That(session.CaptureVisibility().DocumentVisible, Is.EqualTo(visibility.DocumentVisible));
                Assert.That(session.CaptureVisibility().HiddenLayerIds, Is.EqualTo(visibility.HiddenLayerIds));
                Assert.That(session.IsNodeExportEnabled(4), Is.False);
                Assert.That(session.SelectedIds, Is.EqualTo(new[] { 1, 4 }));
                Assert.That(session.SelectedId, Is.EqualTo(4));
                Assert.That(session.GetNodeName(1), Is.EqualTo("Panel"));
            }
            finally { DeleteConfig(guid); }
        }

        [Test]
        public void InvalidOrCollidingNameBatchNeverPinsAnyOfTheValidNodes()
        {
            var session = new PsdSession();
            session.Refresh(Document("asset"));
            Assert.That(session.SetNodesNamePinned(new[] { 3 }, true), Is.True);
            var before = session.CaptureNames();
            long context = session.ContextVersion;
            long pins = session.NamePinsVersion;
            Assert.That(session.SetNodeNames(new Dictionary<int, string> { [1] = "Menu", [999] = "Unknown" }, true), Is.False);
            Assert.That(session.SetNodeNames(new Dictionary<int, string> { [1] = "Menu", [2] = "A/B" }, true), Is.False);
            Assert.That(session.SetNodeNames(new Dictionary<int, string> { [1] = "Outside", [2] = "Changed" }, true), Is.False);
            Assert.That(session.SetNodeNames(null, true), Is.False);
            Assert.That(session.CaptureNames(), Is.SameAs(before));
            Assert.That(session.ContextVersion, Is.EqualTo(context));
            Assert.That(session.NamePinsVersion, Is.EqualTo(pins));
        }

        [Test]
        public void PinSnapshotsAreFrozenSetsAndEqualSetsDoNotCreateAnotherSave()
        {
            string guid = Guid.NewGuid().ToString("N");
            int saves = 0;
            using var repository = new PsdNodeNameRepository(config =>
            {
                saves++;
                AssetDatabase.SaveAssetIfDirty(config);
            });
            try
            {
                var input = new List<int> { 3, 1, 3 };
                var state = new PsdNodeNameState(pinnedIds: input);
                repository.Save(guid, state);
                input.Clear();
                Assert.Throws<NotSupportedException>(() => ((ICollection<int>)state.PinnedIds).Add(4));
                var session = new PsdSession(nameRepository: repository);
                session.Refresh(Document(guid));
                Assert.That(session.IsNodeNamePinned(1), Is.True);
                Assert.That(session.IsNodeNamePinned(3), Is.True);
                Assert.That(session.IsNodeNamePinned(4), Is.False);
                var equivalent = new PsdNodeNameState(pinnedIds: new[] { 1, 3 });
                repository.Save(guid, equivalent);
                Assert.That(saves, Is.EqualTo(1));
                Assert.That(equivalent.GetHashCode(), Is.EqualTo(state.GetHashCode()));
                Assert.That(session.SetNodesNamePinned(new[] { 1 }, false), Is.True);
                Assert.That(state.IsPinned(1), Is.True, "后来会话写入不能改变捕获的旧状态。");
                Assert.That(repository.Load(guid).PinnedIds, Is.EqualTo(new[] { 3 }));
            }
            finally { DeleteConfig(guid); }
        }

        [Test]
        public void NameAndPinSaveUndoRedoAndReopenAreOneSnapshot()
        {
            string guid = Guid.NewGuid().ToString("N");
            using var repository = new PsdNodeNameRepository();
            try
            {
                var session = new PsdSession(nameRepository: repository);
                session.Refresh(Document(guid));
                repository.Changed += session.RestoreNames;
                long context = session.ContextVersion;
                Assert.That(session.SetNodeNames(new Dictionary<int, string> { [1] = "Menu", [2] = "Caption" }, true), Is.True);
                var applied = session.CaptureNames();
                Assert.That(applied.PinnedIds, Is.EquivalentTo(new[] { 1, 2 }));
                Undo.PerformUndo();
                Assert.That(session.GetNodeName(1), Is.EqualTo("Panel"));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Title"));
                Assert.That(session.CaptureNames().PinnedIds, Is.Empty);
                Assert.That(session.ContextVersion, Is.EqualTo(context + 2));
                Assert.That(session.NamePinsVersion, Is.Zero);
                Undo.PerformRedo();
                Assert.That(session.CaptureNames(), Is.EqualTo(applied));
                Assert.That(session.ContextVersion, Is.EqualTo(context + 3));
                Assert.That(session.NamePinsVersion, Is.Zero);
                AssetDatabase.ImportAsset(PsdNodeNameRepository.GetConfigPath(guid), ImportAssetOptions.ForceUpdate);
                using var reopenedRepository = new PsdNodeNameRepository();
                var reopened = new PsdSession(nameRepository: reopenedRepository);
                reopened.Refresh(Document(guid));
                Assert.That(reopened.GetNodeName(2), Is.EqualTo("Caption"));
                Assert.That(reopened.IsNodeNamePinned(1), Is.True);
                Assert.That(reopened.IsNodeNamePinned(2), Is.True);
                Assert.That(reopened.NamePinsVersion, Is.Zero, "加载文档不能被误认为纯固定事件。");
            }
            finally { DeleteConfig(guid); }
        }

        [Test]
        public void PinOnlyUndoRedoPublishesMonotonicPinVersionsAndDoesNotChangeNames()
        {
            string guid = Guid.NewGuid().ToString("N");
            using var repository = new PsdNodeNameRepository();
            try
            {
                var session = new PsdSession(nameRepository: repository);
                session.Refresh(Document(guid));
                repository.Changed += session.RestoreNames;
                Assert.That(session.SetNodeNames(new Dictionary<int, string> { [2] = "Caption" }), Is.True);
                long context = session.ContextVersion;
                var observedPins = new List<long>();
                session.ContextChanged += () => observedPins.Add(session.NamePinsVersion);
                Assert.That(session.SetNodeNames(new Dictionary<int, string> { [2] = "Caption" }, true), Is.True);
                Assert.That(session.NamePinsVersion, Is.EqualTo(1));
                Undo.PerformUndo();
                Assert.That(session.GetNodeName(2), Is.EqualTo("Caption"));
                Assert.That(session.IsNodeNamePinned(2), Is.False);
                Undo.PerformRedo();
                Assert.That(session.GetNodeName(2), Is.EqualTo("Caption"));
                Assert.That(session.IsNodeNamePinned(2), Is.True);
                Assert.That(session.ContextVersion, Is.EqualTo(context + 3));
                Assert.That(observedPins, Is.EqualTo(new long[] { 1, 2, 3 }));
            }
            finally { DeleteConfig(guid); }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void FailedNameAndPinSavePreservesDiskStateVersionsAndUnrelatedUndo(bool failAfterWrite, bool sameName)
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdNodeNameRepository.GetConfigPath(guid);
            using var repository = new PsdNodeNameRepository();
            var unrelated = ScriptableObject.CreateInstance<PsdNodeNameConfig>();
            try
            {
                var initial = new PsdNodeNameState(new Dictionary<int, string> { [4] = "Stored" }, "BattleMenu",
                    new Dictionary<int, PsdNodeUsage> { [2] = new PsdNodeUsage(PsdNodeUsageKind.Image) }, new[] { 3 });
                repository.Save(guid, initial);
                byte[] disk = File.ReadAllBytes(path);
                Undo.IncrementCurrentGroup();
                Undo.RegisterCompleteObjectUndo(unrelated, "保留无关撤销");
                unrelated.name = "UnrelatedChanged";
                Undo.IncrementCurrentGroup();
                using (var failing = new PsdNodeNameRepository(config =>
                {
                    if (failAfterWrite) AssetDatabase.SaveAssetIfDirty(config);
                    throw new IOException("模拟固定保存失败。");
                }))
                {
                    var session = new PsdSession(nameRepository: failing);
                    session.Refresh(Document(guid));
                    var snapshot = session.CaptureNames();
                    long context = session.ContextVersion;
                    long pins = session.NamePinsVersion;
                    int events = 0;
                    session.ContextChanged += () => events++;
                    Assert.That(session.SetNodeNames(new Dictionary<int, string>
                    {
                        [2] = sameName ? "Title" : "Caption"
                    }, true), Is.False);
                    Assert.That(session.SetNodesNamePinned(new[] { 1, 3 }, true), Is.False);
                    Assert.That(session.CaptureNames(), Is.SameAs(snapshot));
                    Assert.That(session.IsNodeNamePinned(2), Is.False);
                    Assert.That(session.ContextVersion, Is.EqualTo(context));
                    Assert.That(session.NamePinsVersion, Is.EqualTo(pins));
                    Assert.That(events, Is.Zero);
                    Assert.That(failing.Load(guid), Is.EqualTo(initial));
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(disk));
                }
                Undo.PerformUndo();
                Assert.That(unrelated.name, Is.Not.EqualTo("UnrelatedChanged"));
                Assert.That(repository.Load(guid), Is.EqualTo(initial));
            }
            finally
            {
                DeleteConfig(guid);
                Undo.ClearUndo(unrelated);
                UnityEngine.Object.DestroyImmediate(unrelated);
            }
        }

        [Test]
        public void FirstPinSaveFailureLeavesNoAssetAndRetryCanPinAnUnchangedName()
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdNodeNameRepository.GetConfigPath(guid);
            try
            {
                using (var failing = new PsdNodeNameRepository(config =>
                {
                    AssetDatabase.SaveAssetIfDirty(config);
                    throw new IOException("模拟首次固定保存失败。");
                }))
                {
                    var session = new PsdSession(nameRepository: failing);
                    session.Refresh(Document(guid));
                    long context = session.ContextVersion;
                    Assert.That(session.SetNodeNames(new Dictionary<int, string> { [2] = "Title" }, true), Is.False);
                    Assert.That(session.CaptureNames().PinnedIds, Is.Empty);
                    Assert.That(session.ContextVersion, Is.EqualTo(context));
                    Assert.That(session.NamePinsVersion, Is.Zero);
                    Assert.That(File.Exists(path) || File.Exists(path + ".meta"), Is.False);
                }
                using var repository = new PsdNodeNameRepository();
                var retry = new PsdSession(nameRepository: repository);
                retry.Refresh(Document(guid));
                Assert.That(retry.SetNodeNames(new Dictionary<int, string> { [2] = "Title" }, true), Is.True);
                Assert.That(repository.Load(guid).IsPinned(2), Is.True);
                Assert.That(repository.Load(guid).Overrides, Is.Empty);
            }
            finally { DeleteConfig(guid); }
        }

        [Test]
        public void ReimportAndReopenPreserveOrphanPinsByGuidAndStableIdWithoutInferringFromNames()
        {
            string guid = Guid.NewGuid().ToString("N");
            string otherGuid = Guid.NewGuid().ToString("N");
            using var repository = new PsdNodeNameRepository();
            try
            {
                var session = new PsdSession(nameRepository: repository);
                session.Refresh(Document(guid));
                Assert.That(session.SetNodesNamePinned(new[] { 2, 3 }, true), Is.True);
                Assert.That(session.SetNodeNames(new Dictionary<int, string> { [2] = "Caption" }), Is.True);
                long pins = session.NamePinsVersion;
                var missing = Document(guid, Layer(1, "Panel", group: true), Layer(4, "Outside"),
                    Layer(6, "Caption", 1));
                session.Refresh(missing);
                Assert.That(session.IsNodeNamePinned(2), Is.False, "不存在的节点不能成为会话操作目标。");
                Assert.That(session.CaptureNames().IsPinned(2), Is.True, "消失 ID 必须保存在配置快照内。");
                Assert.That(session.SetNodesNamePinned(new[] { 2, 4 }, false), Is.False);
                Assert.That(session.SetNodeNames(new Dictionary<int, string> { [4] = "Renamed" }), Is.True);
                using (var reopenedRepository = new PsdNodeNameRepository())
                {
                    var reopened = new PsdSession(nameRepository: reopenedRepository);
                    reopened.Refresh(missing);
                    Assert.That(reopened.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 2, 3 }));
                    reopened.Refresh(Document(guid, Layer(1, "Panel", group: true), Layer(2, "NewPsdName", 1),
                        Layer(6, "Caption", 1)));
                    Assert.That(reopened.GetNodeName(2), Is.EqualTo("Caption"));
                    Assert.That(reopened.IsNodeNamePinned(2), Is.True);
                    Assert.That(reopened.IsNodeNamePinned(6), Is.False);
                    Assert.That(reopened.NamePinsVersion, Is.Zero);
                }
                session.Refresh(Document(otherGuid));
                Assert.That(session.CaptureNames().PinnedIds, Is.Empty);
                Assert.That(session.NamePinsVersion, Is.EqualTo(pins));
                session.Refresh(Document(guid));
                Assert.That(session.IsNodeNamePinned(2), Is.True);
                Assert.That(session.GetNodeName(2), Is.EqualTo("Caption"));
                Assert.That(session.NamePinsVersion, Is.EqualTo(pins));
            }
            finally
            {
                DeleteConfig(guid);
                DeleteConfig(otherGuid);
            }
        }

        [Test]
        public void RestoreClassifiesOnlyPinChangesAndRefreshNeverAdvancesPinVersion()
        {
            string guid = Guid.NewGuid().ToString("N");
            string otherGuid = Guid.NewGuid().ToString("N");
            using var repository = new PsdNodeNameRepository();
            try
            {
                var session = new PsdSession(nameRepository: repository);
                session.Refresh(Document(guid));
                long context = session.ContextVersion;
                int events = 0;
                session.ContextChanged += () => events++;
                repository.Save(guid, new PsdNodeNameState(pinnedIds: new[] { 1 }));
                session.RestoreNames();
                Assert.That(session.NamePinsVersion, Is.EqualTo(1));
                repository.Save(guid, new PsdNodeNameState(rootNameOverride: "Menu", pinnedIds: new[] { 2 }));
                session.RestoreNames();
                Assert.That(session.NamePinsVersion, Is.EqualTo(1), "根名称与固定同变不是纯固定事件。");
                repository.Save(guid, new PsdNodeNameState(new Dictionary<int, string> { [2] = "Caption" },
                    "Menu", pinnedIds: new[] { 3 }));
                session.RestoreNames();
                Assert.That(session.NamePinsVersion, Is.EqualTo(1), "名称与固定同变不是纯固定事件。");
                var legacy = new Dictionary<int, PsdNodeUsage>
                {
                    [2] = new PsdNodeUsage((PsdNodeUsageKind)99, true, 999, (PsdNodeUsageSource)99)
                };
                repository.Save(guid, new PsdNodeNameState(session.CaptureNames().Overrides, "Menu", legacy, new[] { 4 }));
                session.RestoreNames();
                Assert.That(session.NamePinsVersion, Is.EqualTo(1), "兼容用途与固定同变不是纯固定事件。");
                repository.Save(guid, new PsdNodeNameState(session.CaptureNames().Overrides, "Menu", legacy, new[] { 1, 4 }));
                session.RestoreNames();
                Assert.That(session.NamePinsVersion, Is.EqualTo(2));
                session.RestoreNames();
                Assert.That(events, Is.EqualTo(5));
                Assert.That(session.ContextVersion, Is.EqualTo(context + 5));
                repository.Save(otherGuid, new PsdNodeNameState(session.CaptureNames().Overrides, "Menu", legacy, new[] { 2 }));
                session.Refresh(Document(otherGuid));
                Assert.That(session.CaptureNames().PinnedIds, Is.EqualTo(new[] { 2 }));
                Assert.That(session.NamePinsVersion, Is.EqualTo(2));
                Assert.That(session.ContextVersion, Is.EqualTo(context + 6));
                Assert.That(events, Is.EqualTo(6));
            }
            finally
            {
                DeleteConfig(guid);
                DeleteConfig(otherGuid);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LegacyAssetWithoutPinsOrWithNullPinsDoesNotInferFixedNames(bool explicitNull)
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdNodeNameRepository.GetConfigPath(guid);
            using var repository = new PsdNodeNameRepository();
            try
            {
                repository.Save(guid, new PsdNodeNameState(new Dictionary<int, string> { [2] = "Btn_Close" }));
                var config = AssetDatabase.LoadAssetAtPath<PsdNodeNameConfig>(path);
                string json = "{\"_assetGuid\":\"" + guid +
                    "\",\"_rootName\":\"BattleMenu\",\"_overrides\":[{\"Id\":2,\"Name\":\"Btn_Close\"}]" +
                    (explicitNull ? ",\"_pinnedIds\":null" : "") + "}";
                JsonUtility.FromJsonOverwrite(json, config);
                Assert.That(config.Read().PinnedIds, Is.Empty);
                EditorUtility.SetDirty(config);
                AssetDatabase.SaveAssetIfDirty(config);
                if (!explicitNull)
                {
                    // 删除真实序列化字段模拟功能引入前的资产，而不是只依赖新对象默认值。
                    string yaml = File.ReadAllText(path);
                    File.WriteAllLines(path, yaml.Split('\n').Where(line => !line.TrimStart().StartsWith("_pinnedIds:", StringComparison.Ordinal)));
                }
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                using var reopenedRepository = new PsdNodeNameRepository();
                var session = new PsdSession(nameRepository: reopenedRepository);
                session.Refresh(Document(guid));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Btn_Close"));
                Assert.That(session.GetDocumentRootName(), Is.EqualTo("BattleMenu"));
                Assert.That(session.CaptureNames().PinnedIds, Is.Empty);
                Assert.That(session.SetNodeNames(new Dictionary<int, string> { [4] = "Manual" }), Is.True);
                Assert.That(reopenedRepository.Load(guid).PinnedIds, Is.Empty, "保存旧名称不能自动迁移为固定。");
                Assert.That(reopenedRepository.Load(guid).Overrides[2], Is.EqualTo("Btn_Close"));
            }
            finally { DeleteConfig(guid); }
        }
    }
}
