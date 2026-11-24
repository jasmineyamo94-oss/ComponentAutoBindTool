using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageVisualReuseSettingsTests
    {
        private const string SourceFingerprint = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        private const string TargetFingerprint = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
        private const string OtherFingerprint = "1111111111111111111111111111111111111111111111111111111111111111";
        private const int SourceId = 1002, TargetId = 1014, HiddenId = 9001;

        private static PsdImageVisualReuse Reuse() => new PsdImageVisualReuse(SourceId, SourceFingerprint, TargetFingerprint);

        private static PsdImageExportState State(PsdImageVisualReuse reuse, bool hiddenReuse = true) =>
            new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
            {
                [SourceId] = new PsdImageNodeSettings("EnergyIcon", PsdImageNineSliceMode.Disabled),
                [TargetId] = new PsdImageNodeSettings("EnergyIcon", PsdImageNineSliceMode.Manual,
                    new PsdImageBorder(1, 2, 3, 4), reuse),
                // 不在当前视图中的配置也必须随整份状态无损保存。
                [HiddenId] = new PsdImageNodeSettings("HiddenEnergyIcon", PsdImageNineSliceMode.Disabled,
                    default, hiddenReuse ? new PsdImageVisualReuse(SourceId, SourceFingerprint, OtherFingerprint) : null)
            });

        private static PsdImageExportState ReplaceTarget(PsdImageExportState state, PsdImageNodeSettings target)
        {
            var nodes = new Dictionary<int, PsdImageNodeSettings>();
            foreach (var pair in state.Nodes) nodes.Add(pair.Key, pair.Key == TargetId ? target : pair.Value);
            return new PsdImageExportState(nodes);
        }

        private static void Delete(string guid)
        {
            string path = PsdImageSettingsRepository.GetConfigPath(guid);
            var config = AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(path);
            if (config != null) Undo.ClearUndo(config);
            AssetDatabase.DeleteAsset(path);
        }

        private static PsdImageExportState ReimportAndLoad(string guid)
        {
            AssetDatabase.ImportAsset(PsdImageSettingsRepository.GetConfigPath(guid), ImportAssetOptions.ForceUpdate);
            using (var repository = new PsdImageSettingsRepository()) return repository.Load(guid);
        }

        [Test]
        public void StateValueIdentityIncludesSourceAndBothFingerprints()
        {
            var original = State(Reuse());
            var equivalent = State(new PsdImageVisualReuse(SourceId,
                SourceFingerprint.ToUpperInvariant(), TargetFingerprint.ToUpperInvariant()));
            var states = new HashSet<PsdImageExportState> { original, equivalent, State(null),
                State(new PsdImageVisualReuse(SourceId + 1, SourceFingerprint, TargetFingerprint)),
                State(new PsdImageVisualReuse(SourceId, OtherFingerprint, TargetFingerprint)),
                State(new PsdImageVisualReuse(SourceId, SourceFingerprint, OtherFingerprint)) };

            Assert.That(equivalent, Is.EqualTo(original));
            Assert.That(equivalent.GetHashCode(), Is.EqualTo(original.GetHashCode()));
            Assert.That(states.Count, Is.EqualTo(5), "复用来源或任一确认指纹变化，必须被视为不同设置。");
        }

        private static IEnumerable<TestCaseData> InvalidFingerprints()
        {
            yield return new TestCaseData((string)null).SetName("NullFingerprintIsRejected");
            yield return new TestCaseData("").SetName("EmptyFingerprintIsRejected");
            yield return new TestCaseData(new string('a', 63)).SetName("ShortFingerprintIsRejected");
            yield return new TestCaseData(new string('a', 65)).SetName("LongFingerprintIsRejected");
            yield return new TestCaseData(new string('g', 64)).SetName("NonHexFingerprintIsRejected");
            yield return new TestCaseData(new string('\uff11', 64)).SetName("UnicodeDigitsAreRejected");
            yield return new TestCaseData(" " + SourceFingerprint.Substring(1)).SetName("LeadingSpaceIsRejected");
            yield return new TestCaseData(SourceFingerprint.Substring(0, 63) + "\n").SetName("TrailingNewlineIsRejected");
        }

        [TestCaseSource(nameof(InvalidFingerprints))]
        public void InvalidFingerprintCannotBecomeAReusableSetting(string invalid)
        {
            var sourceError = Assert.Catch<ArgumentException>(() =>
                new PsdImageVisualReuse(SourceId, invalid, TargetFingerprint));
            var targetError = Assert.Catch<ArgumentException>(() =>
                new PsdImageVisualReuse(SourceId, SourceFingerprint, invalid));
            Assert.That(sourceError.ParamName, Is.EqualTo("sourceFingerprint"));
            Assert.That(targetError.ParamName, Is.EqualTo("targetFingerprint"));
        }

        [Test]
        public void ExplicitReuseAloneSavesUndoesRedoesAndReopensWithoutChangingOtherSettings()
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdImageSettingsRepository.GetConfigPath(guid);
            var globals = PsdImageExportSettings.instance.CaptureGlobal();
            bool globalExisted = File.Exists(PsdImageExportSettings.SettingsPath);
            byte[] globalDisk = globalExisted ? File.ReadAllBytes(PsdImageExportSettings.SettingsPath) : null;
            var before = State(null);
            var after = State(Reuse());
            try
            {
                using (var repository = new PsdImageSettingsRepository())
                {
                    repository.Save(guid, before);
                    byte[] beforeDisk = File.ReadAllBytes(path);
                    repository.Save(guid, after);
                    byte[] afterDisk = File.ReadAllBytes(path);
                    Assert.That(repository.Load(guid), Is.EqualTo(after));
                    Assert.That(afterDisk, Is.Not.EqualTo(beforeDisk));

                    Undo.PerformUndo();
                    Assert.That(repository.Load(guid), Is.EqualTo(before));
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(beforeDisk));
                    Undo.PerformRedo();
                    Assert.That(repository.Load(guid), Is.EqualTo(after));
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(afterDisk));
                }
                Assert.That(ReimportAndLoad(guid), Is.EqualTo(after));
                Assert.That(PsdImageExportSettings.Same(PsdImageExportSettings.instance.CaptureGlobal(), globals), Is.True);
                Assert.That(File.Exists(PsdImageExportSettings.SettingsPath), Is.EqualTo(globalExisted));
                if (globalExisted) Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(globalDisk));
            }
            finally { Delete(guid); }
        }

        [Test]
        public void ClearingReusePreservesLayoutNamesAndHiddenNodesThroughUndoRedoAndReopen()
        {
            string guid = Guid.NewGuid().ToString("N");
            var enabled = State(Reuse());
            var cleared = State(null);
            try
            {
                using (var repository = new PsdImageSettingsRepository())
                {
                    repository.Save(guid, enabled);
                    var loaded = repository.Load(guid);
                    var target = loaded.Get(TargetId);
                    // 旧三参数构造同时是显式清除复用的入口，不能丢掉其他节点。
                    repository.Save(guid, ReplaceTarget(loaded, new PsdImageNodeSettings(
                        target.ResourceName, target.NineSliceMode, target.Border)));
                    Assert.That(repository.Load(guid), Is.EqualTo(cleared));
                    Undo.PerformUndo();
                    Assert.That(repository.Load(guid), Is.EqualTo(enabled));
                    Undo.PerformRedo();
                    Assert.That(repository.Load(guid), Is.EqualTo(cleared));
                }
                var reopened = ReimportAndLoad(guid);
                Assert.That(reopened, Is.EqualTo(cleared));
                Assert.That(reopened.Get(TargetId).VisualReuse, Is.Null);
                Assert.That(reopened.Get(HiddenId).VisualReuse, Is.EqualTo(enabled.Get(HiddenId).VisualReuse));
            }
            finally { Delete(guid); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FailureAfterDiskWriteRestoresReuseAndLeavesNoPartialAsset(bool existing)
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdImageSettingsRepository.GetConfigPath(guid);
            var before = existing ? State(Reuse()) : new PsdImageExportState();
            var after = State(new PsdImageVisualReuse(SourceId, OtherFingerprint, TargetFingerprint));
            try
            {
                if (existing)
                {
                    using (var seed = new PsdImageSettingsRepository()) seed.Save(guid, before);
                }
                byte[] disk = existing ? File.ReadAllBytes(path) : null;
                byte[] meta = existing ? File.ReadAllBytes(path + ".meta") : null;
                using (var failing = new PsdImageSettingsRepository(config =>
                {
                    AssetDatabase.SaveAssetIfDirty(config);
                    throw new IOException("模拟视觉复用写盘后失败");
                }))
                {
                    int notifications = 0;
                    failing.Changed += () => notifications++;
                    Assert.Throws<IOException>(() => failing.Save(guid, after));
                    Assert.That(failing.Load(guid), Is.EqualTo(before));
                    Assert.That(notifications, Is.Zero);
                    Assert.That(File.Exists(path), Is.EqualTo(existing));
                    Assert.That(File.Exists(path + ".meta"), Is.EqualTo(existing));
                    if (existing)
                    {
                        Assert.That(File.ReadAllBytes(path), Is.EqualTo(disk));
                        Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(meta));
                    }
                }
                if (existing) Assert.That(ReimportAndLoad(guid), Is.EqualTo(before));
                else
                {
                    using (var reopened = new PsdImageSettingsRepository())
                        Assert.That(reopened.Load(guid).Nodes, Is.Empty);
                }
            }
            finally { Delete(guid); }
        }

        [Test]
        public void LegacyJsonWithoutReuseFieldsCanBeLoadedAndEdited()
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdImageSettingsRepository.GetConfigPath(guid);
            var legacy = State(null, false);
            var target = legacy.Get(TargetId);
            var edited = ReplaceTarget(legacy, new PsdImageNodeSettings("EnergyIconRenamed",
                target.NineSliceMode, target.Border));
            var config = UnityEngine.ScriptableObject.CreateInstance<PsdImageSettingsConfig>();
            try
            {
                // 旧输入完全省略视觉复用字段，由 Unity 序列化入口恢复默认值。
                string json = "{\"_assetGuid\":\"" + guid + "\",\"_nodes\":[" +
                    "{\"Id\":1002,\"ResourceName\":\"EnergyIcon\",\"Mode\":1,\"Left\":0,\"Bottom\":0,\"Right\":0,\"Top\":0}," +
                    "{\"Id\":1014,\"ResourceName\":\"EnergyIcon\",\"Mode\":3,\"Left\":1,\"Bottom\":2,\"Right\":3,\"Top\":4}," +
                    "{\"Id\":9001,\"ResourceName\":\"HiddenEnergyIcon\",\"Mode\":1,\"Left\":0,\"Bottom\":0,\"Right\":0,\"Top\":0}]}";
                UnityEngine.JsonUtility.FromJsonOverwrite(json, config);
                Assert.That(config.Read(), Is.EqualTo(legacy));
                AssetDatabase.CreateAsset(config, path);
                AssetDatabase.SaveAssetIfDirty(config);
                Assert.That(ReimportAndLoad(guid), Is.EqualTo(legacy));
                using (var repository = new PsdImageSettingsRepository())
                {
                    repository.Load(guid);
                    repository.Save(guid, edited);
                }
                Assert.That(ReimportAndLoad(guid), Is.EqualTo(edited));
            }
            finally
            {
                Delete(guid);
                if (config != null && !EditorUtility.IsPersistent(config)) UnityEngine.Object.DestroyImmediate(config);
            }
        }

        private static void CorruptTargetFingerprint(string guid, bool source, bool hasReuse)
        {
            var config = AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(PsdImageSettingsRepository.GetConfigPath(guid));
            var serialized = new SerializedObject(config);
            var entries = serialized.FindProperty("_nodes");
            for (int index = 0; index < entries.arraySize; index++)
            {
                var entry = entries.GetArrayElementAtIndex(index);
                if (entry.FindPropertyRelative("Id").intValue != TargetId) continue;
                entry.FindPropertyRelative("HasVisualReuse").boolValue = hasReuse;
                entry.FindPropertyRelative(source ? "ReuseSourceFingerprint" : "ReuseTargetFingerprint").stringValue = "损坏指纹";
                serialized.ApplyModifiedPropertiesWithoutUndo();
                AssetDatabase.SaveAssetIfDirty(config);
                return;
            }
            Assert.Fail("测试夹具缺少目标节点。");
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CorruptMarkedRecordFailsClearlyAndCannotBeSilentlyOverwritten(bool source)
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdImageSettingsRepository.GetConfigPath(guid);
            try
            {
                using (var seed = new PsdImageSettingsRepository()) seed.Save(guid, State(Reuse()));
                CorruptTargetFingerprint(guid, source, true);
                byte[] corruptedDisk = File.ReadAllBytes(path);
                using (var repository = new PsdImageSettingsRepository())
                {
                    var error = Assert.Throws<InvalidOperationException>(() => repository.Load(guid));
                    Assert.That(error.Message, Does.Contain(TargetId.ToString()));
                    Assert.That(error.InnerException, Is.InstanceOf<ArgumentException>());
                    Assert.Throws<InvalidOperationException>(() => repository.Save(guid, State(null)));
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(corruptedDisk));
                }
            }
            finally { Delete(guid); }
        }

        [Test]
        public void UnmarkedResidualFingerprintsNeverOptIntoReuse()
        {
            string guid = Guid.NewGuid().ToString("N");
            try
            {
                using (var seed = new PsdImageSettingsRepository()) seed.Save(guid, State(Reuse()));
                CorruptTargetFingerprint(guid, true, false);
                Assert.That(ReimportAndLoad(guid), Is.EqualTo(State(null)));
                using (var repository = new PsdImageSettingsRepository())
                {
                    var before = repository.Load(guid);
                    var target = before.Get(TargetId);
                    var renamed = ReplaceTarget(before, new PsdImageNodeSettings("RenamedEnergyIcon",
                        target.NineSliceMode, target.Border));
                    repository.Save(guid, renamed);
                    Assert.That(repository.Load(guid), Is.EqualTo(renamed));
                }
                Assert.That(ReimportAndLoad(guid).Get(TargetId).VisualReuse, Is.Null);
            }
            finally { Delete(guid); }
        }
    }
}
