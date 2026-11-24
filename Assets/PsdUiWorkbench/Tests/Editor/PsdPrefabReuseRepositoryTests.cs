using System;
using System.IO;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using System.Text.RegularExpressions;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdPrefabReuseRepositoryTests
    {
        private static PsdPrefabReuseState State(int count = 1)
            => new PsdPrefabReuseState(new[] { new PsdPrefabReuseSource(10, 1, "Card") },
                count > 1 ? new System.Collections.Generic.Dictionary<int, int> { [20] = 10, [30] = 10 } : null, 2);

        private static void Delete(string guid)
        {
            string path = PsdPrefabReuseRepository.GetConfigPath(guid);
            AssetDatabase.DeleteAsset(path);
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + ".meta")) File.Delete(path + ".meta");
        }

        [Test]
        public void ReadAndNoOpSaveDoNotCreateAssetsAndReopenPreservesRelations()
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdPrefabReuseRepository.GetConfigPath(guid);
            try
            {
                using (var repository = new PsdPrefabReuseRepository())
                {
                    Assert.That(repository.Load(guid).Sources, Is.Empty);
                    repository.Save(guid, new PsdPrefabReuseState());
                    Assert.That(File.Exists(path), Is.False);
                    Assert.That(File.Exists(path + ".meta"), Is.False);
                    repository.Save(guid, State(2));
                }
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                using (var reopened = new PsdPrefabReuseRepository()) Assert.That(reopened.Load(guid), Is.EqualTo(State(2)));
            }
            finally { Undo.ClearAll(); Delete(guid); }
        }

        [Test]
        public void FirstCreationAndBatchEachHaveOneUndoAndRedoRestoresAssetAndRelationships()
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdPrefabReuseRepository.GetConfigPath(guid);
            try
            {
                using (var repository = new PsdPrefabReuseRepository())
                {
                    int changes = 0;
                    repository.Changed += () => changes++;
                    repository.Save(guid, State());
                    Assert.That(File.Exists(path), Is.True);
                    Undo.PerformUndo();
                    Assert.That(File.Exists(path), Is.False, "首次创建的配置资产也必须可撤销。");
                    Assert.That(repository.Load(guid).Sources, Is.Empty);
                    Undo.PerformRedo();
                    Assert.That(repository.Load(guid), Is.EqualTo(State()));
                    repository.Save(guid, State(2));
                    Undo.PerformUndo();
                    Assert.That(repository.Load(guid), Is.EqualTo(State()));
                    Undo.PerformRedo();
                    Assert.That(repository.Load(guid).References.Count, Is.EqualTo(2));
                    Assert.That(changes, Is.EqualTo(4));
                }
            }
            finally { Undo.ClearAll(); Delete(guid); }
        }

        [Test]
        public void SavingFailureRestoresExistingFileAndFailedCreationLeavesNoAsset()
        {
            string guid = Guid.NewGuid().ToString("N");
            string fresh = Guid.NewGuid().ToString("N");
            string path = PsdPrefabReuseRepository.GetConfigPath(guid);
            try
            {
                using (var repository = new PsdPrefabReuseRepository()) repository.Save(guid, State());
                byte[] disk = File.ReadAllBytes(path);
                using (var failing = new PsdPrefabReuseRepository(config =>
                {
                    AssetDatabase.SaveAssetIfDirty(config);
                    throw new IOException("模拟写入后失败");
                }))
                {
                    Assert.Throws<IOException>(() => failing.Save(guid, State(2)));
                    Assert.That(failing.Load(guid), Is.EqualTo(State()));
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(disk));
                    Assert.Throws<IOException>(() => failing.Save(fresh, State()));
                    Assert.That(File.Exists(PsdPrefabReuseRepository.GetConfigPath(fresh)), Is.False);
                    Assert.That(File.Exists(PsdPrefabReuseRepository.GetConfigPath(fresh) + ".meta"), Is.False);
                }
            }
            finally { Undo.ClearAll(); Delete(guid); Delete(fresh); }
        }

        [Test]
        public void ReopenedRepositoryStillReceivesUndoForCreatedConfiguration()
        {
            string guid = Guid.NewGuid().ToString("N");
            try
            {
                using (var repository = new PsdPrefabReuseRepository()) repository.Save(guid, State());
                using (var reopened = new PsdPrefabReuseRepository())
                {
                    reopened.Load(guid);
                    int changes = 0; reopened.Changed += () => changes++;
                    Undo.PerformUndo();
                    Assert.That(reopened.Load(guid).Sources, Is.Empty);
                    Undo.PerformRedo();
                    Assert.That(reopened.Load(guid), Is.EqualTo(State()));
                    Assert.That(changes, Is.EqualTo(2));
                }
            }
            finally { Undo.ClearAll(); Delete(guid); }
        }

        [TestCase("../outside")]
        [TestCase("ABC")]
        [TestCase("00000000000000000000000000000000/child")]
        public void GuidPathsCannotEscapeConfigurationFolder(string guid)
        {
            Assert.Throws<ArgumentException>(() => PsdPrefabReuseRepository.GetConfigPath(guid));
        }

        [Test]
        public void OrphanMetaAndForeignAssetsAreNeverOverwritten()
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdPrefabReuseRepository.GetConfigPath(guid);
            try
            {
                using (var repository = new PsdPrefabReuseRepository())
                {
                    // 先用独立临时配置保证测试所需父目录存在，不依赖测试顺序。
                    string seed = Guid.NewGuid().ToString("N");
                    try { repository.Save(seed, State()); }
                    finally { Delete(seed); }
                    File.WriteAllText(path + ".meta", "orphan-meta");
                    Assert.Throws<IOException>(() => repository.Save(guid, State()));
                    Assert.That(File.ReadAllText(path + ".meta"), Is.EqualTo("orphan-meta"));
                    File.Delete(path + ".meta");
                    var foreign = ScriptableObject.CreateInstance<PsdNodeNameConfig>();
                    AssetDatabase.CreateAsset(foreign, path);
                    Assert.Throws<IOException>(() => repository.Save(guid, State()));
                    Assert.That(AssetDatabase.LoadMainAssetAtPath(path), Is.SameAs(foreign));
                }
            }
            finally { Undo.ClearAll(); Delete(guid); }
        }

        [Test]
        public void UndoAndRedoNeverDeleteOrOverwriteExternallyChangedPaths()
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdPrefabReuseRepository.GetConfigPath(guid);
            try
            {
                using (var repository = new PsdPrefabReuseRepository())
                {
                    repository.Save(guid, State());
                    int changes = 0; repository.Changed += () => changes++;
                    File.AppendAllText(path, "\n# external-user-edit\n");
                    byte[] external = File.ReadAllBytes(path);
                    LogAssert.Expect(LogType.Error, new Regex("复用配置撤销/重做失败"));
                    Undo.PerformUndo();
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(external));
                    Assert.That(changes, Is.Zero);
                    Assert.Throws<IOException>(() => repository.Save(guid, State(2)));
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(external));
                }
                Undo.ClearAll();
                Delete(guid);
                using (var repository = new PsdPrefabReuseRepository())
                {
                    repository.Save(guid, State());
                    Undo.PerformUndo();
                    var foreign = ScriptableObject.CreateInstance<PsdNodeNameConfig>();
                    AssetDatabase.CreateAsset(foreign, path);
                    byte[] external = File.ReadAllBytes(path);
                    LogAssert.Expect(LogType.Error, new Regex("复用配置撤销/重做失败"));
                    Undo.PerformRedo();
                    Assert.That(AssetDatabase.LoadMainAssetAtPath(path), Is.SameAs(foreign));
                    Assert.That(File.ReadAllBytes(path), Is.EqualTo(external));
                }
            }
            finally { Undo.ClearAll(); Delete(guid); }
        }

        [Test]
        public void SavingReuseDoesNotSaveUnrelatedDirtyAssets()
        {
            string guid = Guid.NewGuid().ToString("N");
            string otherGuid = Guid.NewGuid().ToString("N");
            string otherPath = PsdPrefabReuseRepository.GetConfigPath(otherGuid);
            try
            {
                using (var repository = new PsdPrefabReuseRepository())
                {
                    repository.Save(otherGuid, State());
                    var other = AssetDatabase.LoadAssetAtPath<PsdPrefabReuseConfig>(otherPath);
                    byte[] before = File.ReadAllBytes(otherPath);
                    other.Write(otherGuid, State(2));
                    EditorUtility.SetDirty(other);
                    repository.Save(guid, State());
                    Assert.That(EditorUtility.IsDirty(other), Is.True);
                    Assert.That(File.ReadAllBytes(otherPath), Is.EqualTo(before));
                    // 测试自行恢复其脏对象，不让 Dispose 的定向 Flush 保存测试模拟数据。
                    other.Write(otherGuid, State());
                    EditorUtility.ClearDirty(other);
                }
            }
            finally { Undo.ClearAll(); Delete(guid); Delete(otherGuid); }
        }

        [Test]
        public void ReopenedWriterCannotOverwriteUnsavedUserEdits()
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdPrefabReuseRepository.GetConfigPath(guid);
            try
            {
                using (var repository = new PsdPrefabReuseRepository()) repository.Save(guid, State());
                var config = AssetDatabase.LoadAssetAtPath<PsdPrefabReuseConfig>(path);
                byte[] disk = File.ReadAllBytes(path);
                config.Write(guid, State(2));
                EditorUtility.SetDirty(config);
                using (var reopened = new PsdPrefabReuseRepository())
                    Assert.Throws<IOException>(() => reopened.Save(guid, State()));
                Assert.That(config.Read(), Is.EqualTo(State(2)));
                Assert.That(EditorUtility.IsDirty(config), Is.True);
                Assert.That(File.ReadAllBytes(path), Is.EqualTo(disk));
                config.Write(guid, State());
                EditorUtility.ClearDirty(config);
            }
            finally { Undo.ClearAll(); Delete(guid); }
        }
    }
}
