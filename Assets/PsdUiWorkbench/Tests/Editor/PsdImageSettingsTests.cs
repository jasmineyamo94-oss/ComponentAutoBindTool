using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageSettingsTests
    {
        private static PsdImageExportState State(string name) => new PsdImageExportState(
            new Dictionary<int, PsdImageNodeSettings> { [7] = new PsdImageNodeSettings(name,
                PsdImageNineSliceMode.Manual, new PsdImageBorder(1, 2, 3, 4)) });

        private static void Delete(string guid)
        {
            var config = AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(PsdImageSettingsRepository.GetConfigPath(guid));
            if (config != null) Undo.ClearUndo(config);
            AssetDatabase.DeleteAsset(PsdImageSettingsRepository.GetConfigPath(guid));
        }

        private sealed class GlobalSettingsScope : IDisposable
        {
            internal readonly PsdImageExportSettings Settings = PsdImageExportSettings.instance;
            internal readonly PsdImageExportOptions Before;
            private readonly bool _existed;
            private readonly bool _dirty;
            private readonly byte[] _disk;
            private readonly FileAttributes _attributes;
            private readonly Action _restoreBaseline;

            internal GlobalSettingsScope()
            {
                Before = Settings.CaptureGlobal();
                _dirty = EditorUtility.IsDirty(Settings);
                _existed = File.Exists(PsdImageExportSettings.SettingsPath);
                _restoreBaseline = PsdImageSettingsRepository.CaptureGlobalBaselineRestorer(Settings);
                if (_existed)
                {
                    _disk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                    _attributes = File.GetAttributes(PsdImageExportSettings.SettingsPath);
                }
            }

            internal void EnsureSaved()
            {
                MakeWritable();
                Settings.Persist(Before);
                PsdImageSettingsRepository.AcceptGlobals(Settings);
            }

            private static void MakeWritable()
            {
                string path = PsdImageExportSettings.SettingsPath;
                if (File.Exists(path)) File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
            }

            public void Dispose()
            {
                // 不用 Store 清理，避免添加新的撤销记录，并精确恢复用户原文件及权限。
                Undo.ClearUndo(Settings);
                Settings.Write(Before);
                if (_dirty) EditorUtility.SetDirty(Settings); else EditorUtility.ClearDirty(Settings);
                MakeWritable();
                if (_existed)
                {
                    File.WriteAllBytes(PsdImageExportSettings.SettingsPath, _disk);
                    File.SetAttributes(PsdImageExportSettings.SettingsPath, _attributes);
                }
                else if (File.Exists(PsdImageExportSettings.SettingsPath)) File.Delete(PsdImageExportSettings.SettingsPath);
                _restoreBaseline();
            }
        }

        [Test]
        public void ReadDoesNotCreateAndReopenUsesGuidRatherThanDocumentName()
        {
            string first = Guid.NewGuid().ToString("N"), second = Guid.NewGuid().ToString("N");
            try
            {
                using (var repository = new PsdImageSettingsRepository())
                {
                    Assert.That(repository.Load(first).Nodes, Is.Empty);
                    repository.Save(first, new PsdImageExportState());
                    Assert.That(File.Exists(PsdImageSettingsRepository.GetConfigPath(first)), Is.False);
                    repository.Save(first.ToUpperInvariant(), State("ui_icon_star"));
                }
                using (var reopened = new PsdImageSettingsRepository())
                {
                    Assert.That(reopened.Load(first), Is.EqualTo(State("ui_icon_star")));
                    Assert.That(reopened.Load(second).Nodes, Is.Empty);
                }
            }
            finally { Delete(first); Delete(second); }
        }

        [Test]
        public void BatchSaveHasOneUndoAndRedoAndReopenedObserverPersistsThem()
        {
            string guid = Guid.NewGuid().ToString("N");
            try
            {
                using (var repository = new PsdImageSettingsRepository()) repository.Save(guid, State("ui_icon_star"));
                using (var reopened = new PsdImageSettingsRepository())
                {
                    reopened.Load(guid);
                    reopened.Save(guid, State("ui_icon_moon"));
                    Undo.PerformUndo();
                    Assert.That(reopened.Load(guid), Is.EqualTo(State("ui_icon_star")));
                    Undo.PerformRedo();
                    Assert.That(reopened.Load(guid), Is.EqualTo(State("ui_icon_moon")));
                }
                using (var reopened = new PsdImageSettingsRepository())
                    Assert.That(reopened.Load(guid).Get(7).Border, Is.EqualTo(new PsdImageBorder(1, 2, 3, 4)));
            }
            finally { Delete(guid); }
        }

        [Test]
        public void WriteThenFailRestoresDiskMemoryAndLeavesNoNewAsset()
        {
            string guid = Guid.NewGuid().ToString("N"), fresh = Guid.NewGuid().ToString("N");
            try
            {
                using (var repository = new PsdImageSettingsRepository()) repository.Save(guid, State("ui_icon_star"));
                byte[] before = File.ReadAllBytes(PsdImageSettingsRepository.GetConfigPath(guid));
                using (var failing = new PsdImageSettingsRepository(config =>
                {
                    AssetDatabase.SaveAssetIfDirty(config);
                    throw new IOException("模拟写盘后失败");
                }))
                {
                    Assert.Throws<IOException>(() => failing.Save(guid, State("ui_icon_moon")));
                    Assert.That(failing.Load(guid), Is.EqualTo(State("ui_icon_star")));
                    Assert.That(File.ReadAllBytes(PsdImageSettingsRepository.GetConfigPath(guid)), Is.EqualTo(before));
                    Assert.Throws<IOException>(() => failing.Save(fresh, State("ui_icon_star")));
                    Assert.That(File.Exists(PsdImageSettingsRepository.GetConfigPath(fresh)), Is.False);
                    Assert.That(File.Exists(PsdImageSettingsRepository.GetConfigPath(fresh) + ".meta"), Is.False);
                }
            }
            finally { Delete(guid); Delete(fresh); }
        }

        [Test]
        public void StaleRepositoryCannotOverwriteNewerConfiguration()
        {
            string guid = Guid.NewGuid().ToString("N");
            try
            {
                using (var first = new PsdImageSettingsRepository())
                using (var second = new PsdImageSettingsRepository())
                {
                    first.Load(guid);
                    second.Save(guid, State("ui_icon_star"));
                    Assert.Throws<IOException>(() => first.Save(guid, State("ui_icon_moon")));
                    Assert.That(second.Load(guid), Is.EqualTo(State("ui_icon_star")));
                }
            }
            finally { Delete(guid); }
        }

        [Test]
        public void ContextFailureAfterBothWritesRestoresGlobalsNodesAndDiskTogether()
        {
            string guid = Guid.NewGuid().ToString("N");
            try
            {
                using (var seed = new PsdImageSettingsRepository()) seed.Save(guid, State("ui_icon_star"));
                var before = PsdImageExportSettings.instance.Capture(guid);
                bool globalExisted = File.Exists(PsdImageExportSettings.SettingsPath);
                byte[] globalDisk = globalExisted ? File.ReadAllBytes(PsdImageExportSettings.SettingsPath) : null;
                byte[] nodeDisk = File.ReadAllBytes(PsdImageSettingsRepository.GetConfigPath(guid));
                using (var repository = new PsdImageSettingsRepository())
                {
                    repository.Load(guid);
                    var after = before.Snapshot();
                    after.ImageRoot += "/Transaction";
                    after.PrefabRoot = "Assets/TransactionPrefabs_" + Guid.NewGuid().ToString("N");
                    after.AllowUnverifiedEffects = !before.AllowUnverifiedEffects;
                    after.NodeSettings = State("ui_icon_moon");
                    int checks = 0, notifications = 0;
                    repository.Changed += () => notifications++;
                    Assert.Throws<InvalidOperationException>(() => repository.SaveOptions(guid, after, () => ++checks < 3));
                    Assert.That(repository.Load(guid), Is.EqualTo(State("ui_icon_star")));
                    var restored = PsdImageExportSettings.instance.Capture(guid);
                    Assert.That(restored.ImageRoot, Is.EqualTo(before.ImageRoot));
                    Assert.That(restored.AllowUnverifiedEffects, Is.EqualTo(before.AllowUnverifiedEffects));
                    Assert.That(restored.PrefabRoot, Is.EqualTo(before.PrefabRoot));
                    Assert.That(File.ReadAllBytes(PsdImageSettingsRepository.GetConfigPath(guid)), Is.EqualTo(nodeDisk));
                    Assert.That(File.Exists(PsdImageExportSettings.SettingsPath), Is.EqualTo(globalExisted));
                    if (globalExisted) Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(globalDisk));
                    Assert.That(notifications, Is.Zero);
                }
            }
            finally { Delete(guid); }
        }

        [Test]
        public void SavedUndoRedoAndUnchangedRestoreAllowLaterContextFailureToRollBack()
        {
            string guid = Guid.NewGuid().ToString("N");
            using (var globals = new GlobalSettingsScope())
            {
                try
                {
                    globals.EnsureSaved();
                    using (var previous = new PsdImageSettingsRepository())
                    {
                        previous.Save(guid, State("ui_icon_star"));
                        var saved = globals.Before.Snapshot();
                        saved.AllowUnverifiedEffects = !saved.AllowUnverifiedEffects;
                        saved.NodeSettings = State("ui_icon_moon");
                        previous.SaveOptions(guid, saved);
                        Undo.PerformUndo();
                        Undo.PerformRedo();
                        globals.Settings.Store(globals.Before);
                    }
                    string globalPath = PsdImageExportSettings.SettingsPath;
                    byte[] globalDisk = File.ReadAllBytes(globalPath);
                    byte[] nodeDisk = File.ReadAllBytes(PsdImageSettingsRepository.GetConfigPath(guid));
                    var attributes = File.GetAttributes(globalPath);
                    try
                    {
                        // 模拟 Unity 在撤销回调之后重新标脏；无变化恢复只能核验，不能再次写盘。
                        EditorUtility.SetDirty(globals.Settings);
                        File.SetAttributes(globalPath, attributes | FileAttributes.ReadOnly);
                        globals.Settings.Store(globals.Before);
                        Assert.That(EditorUtility.IsDirty(globals.Settings), Is.False);
                        Assert.That(File.ReadAllBytes(globalPath), Is.EqualTo(globalDisk));
                    }
                    finally { File.SetAttributes(globalPath, attributes); }

                    // 即使标脏晚于无变化恢复，新仓库也只能清理已证实与磁盘相同的标记。
                    EditorUtility.SetDirty(globals.Settings);
                    using (var repository = new PsdImageSettingsRepository())
                    {
                        var after = globals.Before.Snapshot();
                        after.ImageRoot += "/ContextAfterUndo";
                        after.AllowUnverifiedEffects = !after.AllowUnverifiedEffects;
                        after.NodeSettings = State("ui_icon_comet");
                        int checks = 0, notifications = 0;
                        repository.Changed += () => notifications++;
                        Assert.Throws<InvalidOperationException>(() => repository.SaveOptions(guid, after, () => ++checks < 3));
                        Assert.That(checks, Is.EqualTo(3), "必须在两份设置写盘后的上下文检查失败，而非被残留标记提前阻止。");
                        Assert.That(PsdImageExportSettings.Same(globals.Settings.CaptureGlobal(), globals.Before), Is.True);
                        Assert.That(repository.Load(guid), Is.EqualTo(State("ui_icon_moon")));
                        Assert.That(File.ReadAllBytes(globalPath), Is.EqualTo(globalDisk));
                        Assert.That(File.ReadAllBytes(PsdImageSettingsRepository.GetConfigPath(guid)), Is.EqualTo(nodeDisk));
                        Assert.That(EditorUtility.IsDirty(globals.Settings), Is.False);
                        Assert.That(notifications, Is.Zero);
                    }
                }
                finally { Delete(guid); }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void DirtyGlobalReconciliationPreservesUnsavedValuesAndExternalChanges(bool externalChange)
        {
            string guid = Guid.NewGuid().ToString("N");
            using (var globals = new GlobalSettingsScope())
            {
                try
                {
                    globals.EnsureSaved();
                    var current = globals.Before.Snapshot();
                    if (externalChange) File.AppendAllText(PsdImageExportSettings.SettingsPath, "\n");
                    else
                    {
                        current.ImageRoot += "/Unsaved";
                        globals.Settings.Write(current);
                    }
                    EditorUtility.SetDirty(globals.Settings);
                    byte[] disk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                    globals.Settings.Store(current);
                    Assert.That(EditorUtility.IsDirty(globals.Settings), Is.True);
                    using (var repository = new PsdImageSettingsRepository())
                    {
                        var after = current.Snapshot();
                        after.NodeSettings = State("ui_icon_star");
                        var error = Assert.Throws<IOException>(() => repository.SaveOptions(guid, after));
                        Assert.That(error.Message, Does.Contain("存在未保存修改"));
                    }
                    Assert.That(PsdImageExportSettings.Same(globals.Settings.CaptureGlobal(), current), Is.True);
                    Assert.That(EditorUtility.IsDirty(globals.Settings), Is.True);
                    Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(disk));
                    Assert.That(File.Exists(PsdImageSettingsRepository.GetConfigPath(guid)), Is.False);
                }
                finally { Delete(guid); }
            }
        }

        [Test]
        public void ScopedGlobalSaveRestoresOriginalDirtyFlagAndVerifiedBaseline()
        {
            using (var globals = new GlobalSettingsScope())
            {
                globals.EnsureSaved();
                byte[] disk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                EditorUtility.SetDirty(globals.Settings);
                using (var nested = new GlobalSettingsScope())
                {
                    nested.EnsureSaved();
                    var changed = nested.Before.Snapshot();
                    changed.AutoNineSlice = !changed.AutoNineSlice;
                    nested.Settings.Store(changed);
                }
                Assert.That(EditorUtility.IsDirty(globals.Settings), Is.True, "作用域必须原样恢复原标记，而不是把原值当成新保存值。");
                Assert.That(PsdImageExportSettings.Same(globals.Settings.CaptureGlobal(), globals.Before), Is.True);
                Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(disk));
                globals.Settings.Store(globals.Before);
                Assert.That(EditorUtility.IsDirty(globals.Settings), Is.False, "原成功基线也必须恢复，才可安全识别残留标记。");
                Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(disk));
            }
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void VerifiedGlobalBaselineSurvivesReattachWithoutAcceptingUnsavedOrExternalChanges(int change)
        {
            using (var globals = new GlobalSettingsScope())
            {
                globals.EnsureSaved();
                var current = globals.Before.Snapshot();
                current.AllowUnverifiedEffects = !current.AllowUnverifiedEffects;
                globals.Settings.Store(current);
                Undo.PerformUndo();
                Undo.PerformRedo();
                if (change == 1)
                {
                    current.Deduplicate = !current.Deduplicate;
                    globals.Settings.Write(current);
                }
                else if (change == 2) File.AppendAllText(PsdImageExportSettings.SettingsPath, "\n");
                EditorUtility.SetDirty(globals.Settings);
                byte[] disk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                // 使用 OnDisable/OnEnable 的真实重建入口，静态基线已被清空，必须从会话证据重新核验。
                PsdImageSettingsRepository.DetachUndo(globals.Settings);
                PsdImageSettingsRepository.AttachUndo(globals.Settings);
                globals.Settings.Store(current);
                Assert.That(EditorUtility.IsDirty(globals.Settings), Is.EqualTo(change != 0));
                Assert.That(PsdImageExportSettings.Same(globals.Settings.CaptureGlobal(), current), Is.True);
                Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(disk));
            }
        }

        [Test]
        public void SerializedGlobalDiskVerificationDistinguishesDirtyFlagFromDifferentContent()
        {
            using (var globals = new GlobalSettingsScope())
            {
                globals.EnsureSaved();
                EditorUtility.SetDirty(globals.Settings);
                Assert.That(globals.Settings.MatchesSerializedDisk(), Is.True);
                var unsaved = globals.Before.Snapshot();
                unsaved.AutoNineSlice = !unsaved.AutoNineSlice;
                globals.Settings.Write(unsaved);
                Assert.That(globals.Settings.MatchesSerializedDisk(), Is.False);
                globals.Settings.Write(globals.Before);
                File.AppendAllText(PsdImageExportSettings.SettingsPath, "\n");
                Assert.That(globals.Settings.MatchesSerializedDisk(), Is.False);
                Assert.That(EditorUtility.IsDirty(globals.Settings), Is.True);
            }
        }

        [TestCase(false, false, TestName = "ReadOnlyConfigUndoRestoresWholeTransactionAndCanRetry")]
        [TestCase(true, false, TestName = "ReadOnlyConfigRedoRestoresWholeTransactionAndCanRetry")]
        [TestCase(false, true, TestName = "ReadOnlyGlobalUndoRestoresWholeTransactionAndCanRetry")]
        [TestCase(true, true, TestName = "ReadOnlyGlobalRedoRestoresWholeTransactionAndCanRetry")]
        public void ReadOnlyUndoRedoFailureRestoresWholeTransactionAndCanRetry(bool redo, bool globalsReadOnly)
        {
            string guid = Guid.NewGuid().ToString("N");
            string nodePath = PsdImageSettingsRepository.GetConfigPath(guid);
            using (var globals = new GlobalSettingsScope())
            {
                try
                {
                    globals.EnsureSaved();
                    using (var repository = new PsdImageSettingsRepository())
                    {
                        repository.Save(guid, State("ui_icon_star"));
                        var before = globals.Settings.CaptureGlobal();
                        byte[] beforeNodeDisk = File.ReadAllBytes(nodePath);
                        byte[] beforeGlobalDisk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                        var after = before.Snapshot();
                        after.Deduplicate = !before.Deduplicate;
                        after.NodeSettings = State("ui_icon_moon");
                        repository.SaveOptions(guid, after);
                        byte[] afterNodeDisk = File.ReadAllBytes(nodePath);
                        byte[] afterGlobalDisk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                        if (redo) Undo.PerformUndo();
                        var expected = redo ? before : after;
                        byte[] nodeDisk = redo ? beforeNodeDisk : afterNodeDisk;
                        byte[] globalDisk = redo ? beforeGlobalDisk : afterGlobalDisk;
                        string readOnlyPath = globalsReadOnly ? PsdImageExportSettings.SettingsPath : nodePath;
                        var attributes = File.GetAttributes(readOnlyPath);
                        int notifications = 0;
                        repository.Changed += () => notifications++;
                        try
                        {
                            File.SetAttributes(readOnlyPath, attributes | FileAttributes.ReadOnly);
                            LogAssert.Expect(LogType.Error, new Regex("PSD 图片设置撤销/重做未生效，已恢复原状态。"));
                            if (redo) Undo.PerformRedo(); else Undo.PerformUndo();
                            Assert.That(PsdImageExportSettings.Same(globals.Settings.CaptureGlobal(), expected), Is.True);
                            Assert.That(repository.Load(guid), Is.EqualTo(redo ? State("ui_icon_star") : State("ui_icon_moon")));
                            Assert.That(File.ReadAllBytes(nodePath), Is.EqualTo(nodeDisk));
                            Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(globalDisk));
                            Assert.That(EditorUtility.IsDirty(globals.Settings), Is.False);
                            Assert.That(EditorUtility.IsDirty(AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(nodePath)), Is.False);
                            Assert.That(notifications, Is.EqualTo(1), "失败也必须通知窗口重新读取回滚后的状态。");
                        }
                        finally { File.SetAttributes(readOnlyPath, attributes); }

                        // Unity 已移动撤销游标；先回到相反方向，再重试，不能补偿其他工具的撤销栈。
                        if (redo) Undo.PerformUndo(); else Undo.PerformRedo();
                        Assert.That(notifications, Is.EqualTo(1));
                        if (redo) Undo.PerformRedo(); else Undo.PerformUndo();
                        Assert.That(PsdImageExportSettings.Same(globals.Settings.CaptureGlobal(), redo ? after : before), Is.True);
                        Assert.That(repository.Load(guid), Is.EqualTo(redo ? State("ui_icon_moon") : State("ui_icon_star")));
                        Assert.That(File.ReadAllBytes(nodePath), Is.EqualTo(redo ? afterNodeDisk : beforeNodeDisk));
                        Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(redo ? afterGlobalDisk : beforeGlobalDisk));
                        Assert.That(notifications, Is.EqualTo(2));
                    }
                }
                finally { Delete(guid); }
            }
        }

        [Test]
        public void StandaloneGlobalStoreUndoAndRedoPersistWithoutRepository()
        {
            using (var globals = new GlobalSettingsScope())
            {
                globals.EnsureSaved();
                byte[] beforeDisk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                var after = globals.Before.Snapshot();
                after.AutoNineSlice = !after.AutoNineSlice;
                globals.Settings.Store(after);
                byte[] afterDisk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                Undo.PerformUndo();
                Assert.That(PsdImageExportSettings.Same(globals.Settings.CaptureGlobal(), globals.Before), Is.True);
                Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(beforeDisk));
                Undo.PerformRedo();
                Assert.That(PsdImageExportSettings.Same(globals.Settings.CaptureGlobal(), after), Is.True);
                Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(afterDisk));
            }
        }

        [Test]
        public void MultipleRepositoriesPersistEachUndoOnceWithoutWritingAnotherDocument()
        {
            string guid = Guid.NewGuid().ToString("N"), other = Guid.NewGuid().ToString("N");
            using (var globals = new GlobalSettingsScope())
            {
                try
                {
                    globals.EnsureSaved();
                    using (var seed = new PsdImageSettingsRepository())
                    {
                        seed.Save(guid, State("ui_icon_star"));
                        seed.Save(other, State("ui_icon_sun"));
                    }
                    var writes = new List<string>();
                    Action<PsdImageSettingsConfig> save = config =>
                    {
                        writes.Add(AssetDatabase.GetAssetPath(config));
                        AssetDatabase.SaveAssetIfDirty(config);
                    };
                    using (var first = new PsdImageSettingsRepository(save))
                    using (var second = new PsdImageSettingsRepository(save))
                    using (var unrelated = new PsdImageSettingsRepository(save))
                    {
                        first.Load(guid);
                        second.Load(guid);
                        unrelated.Load(other);
                        using (var external = new PsdImageSettingsRepository()) external.Save(other, State("ui_icon_comet"));
                        byte[] otherDisk = File.ReadAllBytes(PsdImageSettingsRepository.GetConfigPath(other));
                        var after = globals.Before.Snapshot();
                        after.AllowUnverifiedEffects = !after.AllowUnverifiedEffects;
                        after.NodeSettings = State("ui_icon_moon");
                        second.SaveOptions(guid, after);
                        int firstNotifications = 0, secondNotifications = 0, unrelatedNotifications = 0;
                        first.Changed += () => firstNotifications++;
                        second.Changed += () => secondNotifications++;
                        unrelated.Changed += () => unrelatedNotifications++;
                        writes.Clear();
                        var otherConfig = AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(PsdImageSettingsRepository.GetConfigPath(other));
                        otherConfig.Write(other, State("ui_icon_unsaved"));
                        EditorUtility.SetDirty(otherConfig);
                        Undo.PerformUndo();
                        Assert.That(writes, Is.EqualTo(new[] { PsdImageSettingsRepository.GetConfigPath(guid) }));
                        Assert.That(first.Load(guid), Is.EqualTo(State("ui_icon_star")));
                        Assert.That(PsdImageExportSettings.Same(globals.Settings.CaptureGlobal(), globals.Before), Is.True);
                        writes.Clear();
                        Undo.PerformRedo();
                        Assert.That(writes, Is.EqualTo(new[] { PsdImageSettingsRepository.GetConfigPath(guid) }));
                        Assert.That(second.Load(guid), Is.EqualTo(State("ui_icon_moon")));
                        Assert.That(PsdImageExportSettings.Same(globals.Settings.CaptureGlobal(), after), Is.True);
                        Assert.That(unrelated.Load(other), Is.EqualTo(State("ui_icon_unsaved")));
                        Assert.That(EditorUtility.IsDirty(otherConfig), Is.True, "其他文档的未保存编辑不能被当前撤销写盘。");
                        Assert.That(File.ReadAllBytes(PsdImageSettingsRepository.GetConfigPath(other)), Is.EqualTo(otherDisk));
                        Assert.That(firstNotifications, Is.EqualTo(2));
                        Assert.That(secondNotifications, Is.EqualTo(2));
                        Assert.That(unrelatedNotifications, Is.EqualTo(2), "全局设置变化只刷新其他文档，不能写入其节点配置。");
                    }
                }
                finally { Delete(guid); Delete(other); }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PrefabRootIsNormalizedAndUndoRedoPersistsWithOrWithoutNodes(bool saveWithNodes)
        {
            string guid = Guid.NewGuid().ToString("N");
            string root = "Assets/PrefabDestination_" + Guid.NewGuid().ToString("N");
            using (var globals = new GlobalSettingsScope())
            {
                try
                {
                    globals.EnsureSaved();
                    byte[] beforeDisk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                    var draft = globals.Before.Snapshot();
                    draft.PrefabRoot = Path.Combine(Application.dataPath, Path.GetFileName(root)) + Path.DirectorySeparatorChar;
                    if (saveWithNodes)
                    {
                        draft.NodeSettings = State("ui_icon_destination");
                        using (var repository = new PsdImageSettingsRepository()) repository.SaveOptions(guid, draft);
                    }
                    else globals.Settings.Store(draft);
                    byte[] afterDisk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                    Assert.That(globals.Settings.PrefabRoot, Is.EqualTo(root));
                    Assert.That(globals.Settings.Capture(guid).PrefabRoot, Is.EqualTo(root));
                    Assert.That(Directory.Exists(root), Is.False, "保存路径设置不创建导出目录。");
                    Undo.PerformUndo();
                    Assert.That(globals.Settings.PrefabRoot, Is.EqualTo(globals.Before.PrefabRoot));
                    Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(beforeDisk));
                    if (saveWithNodes)
                        using (var reopened = new PsdImageSettingsRepository()) Assert.That(reopened.Load(guid).Nodes, Is.Empty);
                    Undo.PerformRedo();
                    Assert.That(globals.Settings.PrefabRoot, Is.EqualTo(root));
                    Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(afterDisk));
                    if (saveWithNodes)
                        using (var reopened = new PsdImageSettingsRepository())
                            Assert.That(reopened.Load(guid).Get(7).ResourceName, Is.EqualTo("ui_icon_destination"));
                }
                finally { Delete(guid); }
            }
        }

        [TestCase("../outside")]
        [TestCase("Assets/../outside")]
        [TestCase("Assets/Bad:Name")]
        [TestCase("Assets/CON")]
        [TestCase("Assets/Trailing.")]
        public void InvalidPrefabRootCannotPartiallySaveEvenInCompatibilityMode(string root)
        {
            string guid = Guid.NewGuid().ToString("N");
            using (var globals = new GlobalSettingsScope())
            {
                try
                {
                    globals.EnsureSaved();
                    byte[] disk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                    var draft = globals.Before.Snapshot();
                    draft.UsePng = false;
                    draft.PrefabRoot = root;
                    draft.NodeSettings = State("ui_icon_rejected");
                    using (var repository = new PsdImageSettingsRepository())
                    {
                        Assert.That(() => globals.Settings.Store(draft), Throws.Exception);
                        Assert.That(() => repository.SaveOptions(guid, draft), Throws.Exception);
                        Assert.That(repository.Load(guid).Nodes, Is.Empty);
                    }
                    Assert.That(PsdImageExportSettings.Same(globals.Settings.CaptureGlobal(), globals.Before), Is.True);
                    Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(disk));
                    Assert.That(File.Exists(PsdImageSettingsRepository.GetConfigPath(guid)), Is.False);
                }
                finally { Delete(guid); }
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SimilarityPolicySurvivesSavingReopeningAndUndoRedo(bool saveWithNodes)
        {
            string guid = Guid.NewGuid().ToString("N");
            using (var globals = new GlobalSettingsScope())
            {
                try
                {
                    globals.EnsureSaved();
                    var before = globals.Before.Snapshot();
                    before.SimilarityThreshold = 0.02f;
                    before.SimilarityFingerprintSize = 4;
                    globals.Settings.Store(before);
                    byte[] beforeDisk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                    var after = before.Snapshot();
                    after.SimilarityThreshold = 0.08f;
                    after.SimilarityFingerprintSize = 32;
                    if (saveWithNodes)
                    {
                        after.NodeSettings = State("ui_icon_policy");
                        using (var repository = new PsdImageSettingsRepository()) repository.SaveOptions(guid, after);
                    }
                    else globals.Settings.Store(after);
                    byte[] afterDisk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                    Assert.That(afterDisk, Is.Not.EqualTo(beforeDisk));
                    AssertPolicyBehavior(globals.Settings.Capture(guid), true, 32);
                    Assert.That(globals.Settings.MatchesSerializedDisk(), Is.True);

                    Undo.PerformUndo();
                    AssertPolicyBehavior(globals.Settings.Capture(guid), false, 4);
                    Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(beforeDisk));
                    if (saveWithNodes)
                        using (var reopened = new PsdImageSettingsRepository()) Assert.That(reopened.Load(guid).Nodes, Is.Empty);
                    Undo.PerformRedo();
                    AssertPolicyBehavior(globals.Settings.Capture(guid), true, 32);
                    Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(afterDisk));
                    Assert.That(globals.Settings.MatchesSerializedDisk(), Is.True);
                    if (saveWithNodes)
                        using (var reopened = new PsdImageSettingsRepository())
                            Assert.That(reopened.Load(guid).Get(7).ResourceName, Is.EqualTo("ui_icon_policy"));
                }
                finally { Delete(guid); }
            }
        }

        private static void AssertPolicyBehavior(PsdImageExportOptions options, bool expectedReuse, int expectedSize)
        {
            var first = new float[options.SimilarityFingerprintSize * options.SimilarityFingerprintSize * 4];
            var second = new float[first.Length];
            for (int i = 0; i < second.Length; i++) second[i] = 0.05f;
            var result = PsdImageSimilarityEvaluator.EvaluateFingerprints(
                first, second, options.SimilarityThreshold, options.SimilarityFingerprintSize);
            Assert.That(result.SuggestReuse, Is.EqualTo(expectedReuse));
            Assert.That(result.FingerprintSize, Is.EqualTo(expectedSize));
        }

        [TestCase(float.NaN, 8)]
        [TestCase(float.PositiveInfinity, 8)]
        [TestCase(-0.1f, 8)]
        [TestCase(1.1f, 8)]
        [TestCase(0.04f, 2)]
        [TestCase(0.04f, 0)]
        public void InvalidSimilarityPolicyCannotPartiallySaveEvenInCompatibilityMode(float threshold, int size)
        {
            string guid = Guid.NewGuid().ToString("N");
            using (var globals = new GlobalSettingsScope())
            {
                try
                {
                    globals.EnsureSaved();
                    using (var repository = new PsdImageSettingsRepository())
                    {
                        repository.Save(guid, State("ui_icon_before"));
                        var before = globals.Settings.CaptureGlobal();
                        byte[] globalDisk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                        byte[] nodeDisk = File.ReadAllBytes(PsdImageSettingsRepository.GetConfigPath(guid));
                        var invalid = before.Snapshot();
                        invalid.UsePng = false;
                        invalid.Deduplicate = false;
                        invalid.SimilarityThreshold = threshold;
                        invalid.SimilarityFingerprintSize = size;
                        invalid.NodeSettings = State("ui_icon_rejected");
                        Assert.Throws<ArgumentOutOfRangeException>(() => globals.Settings.Store(invalid));
                        Assert.Throws<ArgumentOutOfRangeException>(() => globals.Settings.Persist(invalid));
                        Assert.Throws<ArgumentOutOfRangeException>(() => globals.Settings.Write(invalid));
                        Assert.Throws<ArgumentOutOfRangeException>(() => repository.SaveOptions(guid, invalid));
                        Assert.That(PsdImageExportSettings.Same(globals.Settings.CaptureGlobal(), before), Is.True);
                        Assert.That(repository.Load(guid).Get(7).ResourceName, Is.EqualTo("ui_icon_before"));
                        Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(globalDisk));
                        Assert.That(File.ReadAllBytes(PsdImageSettingsRepository.GetConfigPath(guid)), Is.EqualTo(nodeDisk));
                    }
                }
                finally { Delete(guid); }
            }
        }

        [Test]
        public void AThresholdOnlyExternalSaveInvalidatesAnOpenRepository()
        {
            string guid = Guid.NewGuid().ToString("N");
            using (var globals = new GlobalSettingsScope())
            {
                try
                {
                    globals.EnsureSaved();
                    using (var stale = new PsdImageSettingsRepository())
                    {
                        var updated = globals.Before.Snapshot();
                        updated.SimilarityThreshold = updated.SimilarityThreshold == 0 ? 0.04f : 0;
                        globals.Settings.Store(updated);
                        byte[] disk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                        var old = globals.Before.Snapshot();
                        old.NodeSettings = State("ui_icon_stale");
                        Assert.Throws<IOException>(() => stale.SaveOptions(guid, old));
                        Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(disk));
                        Assert.That(stale.Load(guid).Nodes, Is.Empty);
                        Assert.That(File.Exists(PsdImageSettingsRepository.GetConfigPath(guid)), Is.False);
                    }
                }
                finally { Delete(guid); }
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void SerializedLegacySettingsUseDefaultsButExplicitZeroRemainsStrict(bool omitPolicy)
        {
            using (var globals = new GlobalSettingsScope())
            {
                string temporary = Path.Combine(Path.GetTempPath(), "PsdImageLegacy_" + Guid.NewGuid().ToString("N") + ".asset");
                UnityEngine.Object[] loaded = null;
                try
                {
                    var options = globals.Before.Snapshot();
                    options.SimilarityThreshold = 0;
                    options.SimilarityFingerprintSize = 32;
                    options.PrefabRoot = "Assets/LegacyCustomPrefabs";
                    globals.Settings.Write(options);
                    UnityEditorInternal.InternalEditorUtility.SaveToSerializedFileAndForget(
                        new UnityEngine.Object[] { globals.Settings }, temporary, true);
                    File.WriteAllText(temporary, Regex.Replace(File.ReadAllText(temporary),
                        @"(?m)^  _prefabRoot:[^\r\n]*\r?\n", ""));
                    if (omitPolicy)
                        File.WriteAllText(temporary, Regex.Replace(File.ReadAllText(temporary),
                            @"(?m)^  _similarity(?:Threshold|FingerprintSize):[^\r\n]*\r?\n", ""));
                    LogAssert.Expect(LogType.Error,
                        "ScriptableSingleton already exists. Did you query the singleton in a constructor?");
                    loaded = UnityEditorInternal.InternalEditorUtility.LoadSerializedFileAndForget(temporary);
                    var restored = ((PsdImageExportSettings)loaded[0]).CaptureGlobal();
                    var first = new float[restored.SimilarityFingerprintSize * restored.SimilarityFingerprintSize * 4];
                    var second = new float[first.Length];
                    for (int i = 0; i < second.Length; i++) second[i] = 0.03f;
                    var comparison = PsdImageSimilarityEvaluator.EvaluateFingerprints(
                        first, second, restored.SimilarityThreshold, restored.SimilarityFingerprintSize);
                    Assert.That(comparison.SuggestReuse, Is.EqualTo(omitPolicy),
                        "缺字段的旧配置保留默认建议；显式零阈值不能被误迁移成默认值。");
                    Assert.That(comparison.FingerprintSize, Is.EqualTo(omitPolicy ? 8 : 32));
                    Assert.That(((PsdImageExportSettings)loaded[0]).PrefabRoot,
                        Is.EqualTo(PsdImageExportOptions.DefaultPrefabRoot), "旧全局配置缺字段时必须使用新的默认 Prefab 根目录。");
                    Assert.That(comparison.Threshold, Is.EqualTo(omitPolicy ? 0.04f : 0));
                }
                finally
                {
                    if (loaded != null)
                        foreach (var item in loaded) if (item != null) UnityEngine.Object.DestroyImmediate(item);
                    PsdImageSettingsRepository.AttachUndo(globals.Settings);
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
            }
        }

        [Serializable]
        private sealed class GlobalSessionFixture
        {
            public string Globals, GlobalSignature;
            public GlobalRouteFixture[] Routes;
        }

        [Serializable]
        private sealed class GlobalRouteFixture
        {
            public int Group;
            public string Name, Path, ConfigGuid;
            public bool Globals;
        }

        // 固定旧格式的字段顺序，不能调用生产序列化器来生成兼容性输入。
        private static byte[] GlobalBaselineFixture(PsdImageExportOptions options, bool includePrefabRoot)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                void WriteString(string value)
                {
                    writer.Write(value != null);
                    if (value != null) writer.Write(value);
                }
                writer.Write(options.UsePng);
                WriteString(options.ImageRoot);
                WriteString(options.CommonRoot);
                var roots = options.ReadOnlyCommonRoots ?? Array.Empty<string>();
                writer.Write(roots.Length);
                foreach (string root in roots) WriteString(root);
                WriteString(options.DocumentFolder);
                writer.Write(options.Deduplicate);
                writer.Write(options.SimilarityThreshold);
                writer.Write(options.SimilarityFingerprintSize);
                writer.Write(options.PromoteManagedResources);
                writer.Write(options.AutoNineSlice);
                writer.Write(options.AllowUnverifiedEffects);
                if (includePrefabRoot) WriteString(options.PrefabRoot);
                writer.Flush();
                return stream.ToArray();
            }
        }

        [TestCase(true, true, false, true)]
        [TestCase(true, false, false, true)]
        [TestCase(false, true, false, true)]
        [TestCase(false, false, false, true)]
        [TestCase(false, true, true, false)]
        [TestCase(false, false, true, true)]
        public void GlobalProofCompatibilityNeverTrustsAnUncoveredCustomPrefabRoot(
            bool legacyPayload, bool legacyProof, bool customRoot, bool trusted)
        {
            using (var globals = new GlobalSettingsScope())
            {
                globals.EnsureSaved();
                var options = globals.Before.Snapshot();
                options.PrefabRoot = customRoot
                    ? "Assets/ProofPrefabs_" + Guid.NewGuid().ToString("N")
                    : PsdImageExportOptions.DefaultPrefabRoot;
                globals.Settings.Persist(options);
                PsdImageSettingsRepository.AcceptGlobals(globals.Settings);
                var session = JsonUtility.FromJson<GlobalSessionFixture>(SessionState.GetString(ReloadUndoSessionKey, ""));
                session.Globals = Convert.ToBase64String(GlobalBaselineFixture(options, !legacyPayload));
                using (var hash = SHA256.Create())
                    SessionState.SetString(ReloadGlobalProofKey,
                        Convert.ToBase64String(hash.ComputeHash(GlobalBaselineFixture(options, !legacyProof))) +
                        "|" + session.GlobalSignature);
                SessionState.SetString(ReloadUndoSessionKey, JsonUtility.ToJson(session));
                PsdImageSettingsRepository.DetachUndo(globals.Settings);
                PsdImageSettingsRepository.AttachUndo(globals.Settings);
                byte[] disk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                EditorUtility.SetDirty(globals.Settings);
                Assert.That(PsdImageSettingsRepository.TryClearUnchangedGlobalDirty(globals.Settings), Is.EqualTo(trusted));
                Assert.That(EditorUtility.IsDirty(globals.Settings), Is.EqualTo(!trusted));
                Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(disk));
            }
        }

        [Test]
        public void LegacyGlobalBaselineRestoresUndoAndRedoPersistenceAtDefaultPrefabRoot()
        {
            using (var globals = new GlobalSettingsScope())
            {
                globals.EnsureSaved();
                var before = globals.Before.Snapshot();
                before.PrefabRoot = PsdImageExportOptions.DefaultPrefabRoot;
                globals.Settings.Store(before);
                var after = before.Snapshot();
                after.AutoNineSlice = !before.AutoNineSlice;
                globals.Settings.Store(after);
                byte[] disk = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                var session = JsonUtility.FromJson<GlobalSessionFixture>(SessionState.GetString(ReloadUndoSessionKey, ""));
                byte[] legacy = GlobalBaselineFixture(after, false);
                session.Globals = Convert.ToBase64String(legacy);
                using (var hash = SHA256.Create())
                    SessionState.SetString(ReloadGlobalProofKey,
                        Convert.ToBase64String(hash.ComputeHash(legacy)) + "|" + session.GlobalSignature);
                SessionState.SetString(ReloadUndoSessionKey, JsonUtility.ToJson(session));
                PsdImageSettingsRepository.DetachUndo(globals.Settings);
                PsdImageSettingsRepository.AttachUndo(globals.Settings);
                Undo.PerformUndo();
                Assert.That(globals.Settings.PrefabRoot, Is.EqualTo(PsdImageExportOptions.DefaultPrefabRoot));
                Assert.That(globals.Settings.CaptureGlobal().AutoNineSlice, Is.EqualTo(before.AutoNineSlice));
                Assert.That(globals.Settings.MatchesSerializedDisk(), Is.True);
                Undo.PerformRedo();
                Assert.That(globals.Settings.CaptureGlobal().AutoNineSlice, Is.EqualTo(after.AutoNineSlice));
                Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(disk));
            }
        }

        private const string ReloadTestKey = "PsdUiWorkbench.Tests.PolicyUndoReload";
        private const string ReloadUndoSessionKey = "PsdUiWorkbench.ImageSettings.UndoPersistence.v1";
        private const string ReloadGlobalProofKey = "PsdUiWorkbench.ImageSettings.VerifiedGlobalPersistence";

        [Serializable]
        private sealed class ReloadBackup
        {
            public string DocumentGuid, OtherGuid, GlobalsJson, Proof, UndoSession;
            public bool Existed, Dirty;
            public int Attributes;
        }

        [UnityTest]
        [Explicit("真实重编译会销毁外层保护作用域，必须单独运行并从编辑器外备份 ProjectSettings。")]
        public IEnumerator PolicyUndoSurvivesAssemblyReload()
        {
            string directory = SessionState.GetString(ReloadTestKey, "");
            if (directory.Length == 0)
            {
                directory = Path.Combine(Path.GetTempPath(), "PsdImageUndoReload_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(directory);
                var settings = PsdImageExportSettings.instance;
                var backup = new ReloadBackup
                {
                    DocumentGuid = Guid.NewGuid().ToString("N"), OtherGuid = Guid.NewGuid().ToString("N"),
                    GlobalsJson = EditorJsonUtility.ToJson(settings), Dirty = EditorUtility.IsDirty(settings),
                    Existed = File.Exists(PsdImageExportSettings.SettingsPath),
                    Proof = SessionState.GetString(ReloadGlobalProofKey, ""),
                    UndoSession = SessionState.GetString(ReloadUndoSessionKey, "")
                };
                if (backup.Existed)
                {
                    backup.Attributes = (int)File.GetAttributes(PsdImageExportSettings.SettingsPath);
                    File.Copy(PsdImageExportSettings.SettingsPath, Path.Combine(directory, "original.asset"));
                    File.SetAttributes(Path.Combine(directory, "original.asset"), FileAttributes.Normal);
                    File.SetAttributes(PsdImageExportSettings.SettingsPath,
                        (FileAttributes)backup.Attributes & ~FileAttributes.ReadOnly);
                }
                File.WriteAllText(Path.Combine(directory, "backup.json"), JsonUtility.ToJson(backup));
                SessionState.SetString(ReloadTestKey, directory);
                try
                {
                    var before = settings.CaptureGlobal();
                    before.SimilarityThreshold = 0.02f;
                    before.SimilarityFingerprintSize = 4;
                    settings.Persist(before);
                    PsdImageSettingsRepository.AcceptGlobals(settings);
                    using (var repository = new PsdImageSettingsRepository())
                    {
                        repository.Save(backup.DocumentGuid, State("ui_icon_before_reload"));
                        repository.Save(backup.OtherGuid, State("ui_icon_other"));
                    }
                    File.Copy(PsdImageExportSettings.SettingsPath, Path.Combine(directory, "before.asset"));
                    File.Copy(PsdImageSettingsRepository.GetConfigPath(backup.DocumentGuid), Path.Combine(directory, "beforeNode.asset"));
                    var after = before.Snapshot();
                    after.SimilarityThreshold = 0.08f;
                    after.SimilarityFingerprintSize = 32;
                    after.NodeSettings = State("ui_icon_after_reload");
                    using (var repository = new PsdImageSettingsRepository()) repository.SaveOptions(backup.DocumentGuid, after);
                    File.Copy(PsdImageExportSettings.SettingsPath, Path.Combine(directory, "after.asset"));
                    File.Copy(PsdImageSettingsRepository.GetConfigPath(backup.DocumentGuid), Path.Combine(directory, "afterNode.asset"));

                    // 同名但不同组的其它工具撤销不能被本工具接管。
                    var other = AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(PsdImageSettingsRepository.GetConfigPath(backup.OtherGuid));
                    Undo.IncrementCurrentGroup();
                    Undo.RegisterCompleteObjectUndo(other, "PSD 图片导出设置");
                    other.Write(backup.OtherGuid, State("ui_icon_other_unsaved"));
                    EditorUtility.ClearDirty(other);
                    Undo.IncrementCurrentGroup();

                    // 热重载保留未保存对象，但恢复的可信基线必须仍为上次实际保存的事务。
                    var dirty = after.Snapshot();
                    dirty.SimilarityThreshold = 0.9f;
                    dirty.SimilarityFingerprintSize = 16;
                    settings.Write(dirty);
                    EditorUtility.SetDirty(settings);
                    var config = AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(PsdImageSettingsRepository.GetConfigPath(backup.DocumentGuid));
                    config.Write(backup.DocumentGuid, State("ui_icon_unsaved"));
                    EditorUtility.SetDirty(config);
                    UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation();
                }
                catch
                {
                    RestoreReloadBackup(directory);
                    throw;
                }
            }

            yield return new RecompileScripts();
            // UnityTest 重载仅恢复状态机 PC，不恢复 yield 前的局部变量。
            directory = SessionState.GetString(ReloadTestKey, "");

            try
            {
                var backup = JsonUtility.FromJson<ReloadBackup>(File.ReadAllText(Path.Combine(directory, "backup.json")));
                var settings = PsdImageExportSettings.instance;
                string nodePath = PsdImageSettingsRepository.GetConfigPath(backup.DocumentGuid);
                var config = AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(nodePath);
                Assert.That(settings.CaptureGlobal().SimilarityThreshold, Is.EqualTo(0.9f));
                Assert.That(config.Read().Get(7).ResourceName, Is.EqualTo("ui_icon_unsaved"));
                Undo.PerformUndo();
                Assert.That(settings.CaptureGlobal().SimilarityThreshold, Is.EqualTo(0.9f),
                    "同名其它撤销组不得写入或清除当前工具的未保存修改。");
                Assert.That(config.Read().Get(7).ResourceName, Is.EqualTo("ui_icon_unsaved"));
                Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath),
                    Is.EqualTo(File.ReadAllBytes(Path.Combine(directory, "after.asset"))));
                Assert.That(File.ReadAllBytes(nodePath), Is.EqualTo(File.ReadAllBytes(Path.Combine(directory, "afterNode.asset"))));

                Undo.PerformUndo();
                AssertPolicyBehavior(settings.Capture(backup.DocumentGuid), false, 4);
                Assert.That(config.Read().Get(7).ResourceName, Is.EqualTo("ui_icon_before_reload"));
                Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath),
                    Is.EqualTo(File.ReadAllBytes(Path.Combine(directory, "before.asset"))));
                Assert.That(File.ReadAllBytes(nodePath), Is.EqualTo(File.ReadAllBytes(Path.Combine(directory, "beforeNode.asset"))));
                Undo.PerformRedo();
                AssertPolicyBehavior(settings.Capture(backup.DocumentGuid), true, 32);
                Assert.That(config.Read().Get(7).ResourceName, Is.EqualTo("ui_icon_after_reload"));
                Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath),
                    Is.EqualTo(File.ReadAllBytes(Path.Combine(directory, "after.asset"))));
                Assert.That(File.ReadAllBytes(nodePath), Is.EqualTo(File.ReadAllBytes(Path.Combine(directory, "afterNode.asset"))));

                // 已恢复的会话也不能覆盖外部改写，且另一半事务必须保持原磁盘字节。
                File.AppendAllText(nodePath, "\n");
                byte[] external = File.ReadAllBytes(nodePath);
                LogAssert.Expect(LogType.Error, new Regex("PSD 图片设置撤销/重做未生效，已恢复原状态。"));
                Undo.PerformUndo();
                Assert.That(File.ReadAllBytes(nodePath), Is.EqualTo(external));
                Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath),
                    Is.EqualTo(File.ReadAllBytes(Path.Combine(directory, "after.asset"))));
                AssertPolicyBehavior(settings.Capture(backup.DocumentGuid), true, 32);
                Assert.That(config.Read().Get(7).ResourceName, Is.EqualTo("ui_icon_after_reload"));
                File.WriteAllBytes(nodePath, File.ReadAllBytes(Path.Combine(directory, "afterNode.asset")));
                Undo.PerformRedo();
                File.AppendAllText(PsdImageExportSettings.SettingsPath, "\n");
                byte[] externalGlobals = File.ReadAllBytes(PsdImageExportSettings.SettingsPath);
                LogAssert.Expect(LogType.Error, new Regex("PSD 图片设置撤销/重做未生效，已恢复原状态。"));
                Undo.PerformUndo();
                Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(externalGlobals));
                Assert.That(File.ReadAllBytes(nodePath), Is.EqualTo(File.ReadAllBytes(Path.Combine(directory, "afterNode.asset"))));
                AssertPolicyBehavior(settings.Capture(backup.DocumentGuid), true, 32);
                Assert.That(config.Read().Get(7).ResourceName, Is.EqualTo("ui_icon_after_reload"));
            }
            finally { RestoreReloadBackup(directory); }
        }

        private static void RestoreReloadBackup(string directory)
        {
            var backup = JsonUtility.FromJson<ReloadBackup>(File.ReadAllText(Path.Combine(directory, "backup.json")));
            var settings = PsdImageExportSettings.instance;
            Undo.ClearUndo(settings);
            Delete(backup.DocumentGuid);
            Delete(backup.OtherGuid);
            EditorJsonUtility.FromJsonOverwrite(backup.GlobalsJson, settings);
            if (backup.Dirty) EditorUtility.SetDirty(settings); else EditorUtility.ClearDirty(settings);
            if (File.Exists(PsdImageExportSettings.SettingsPath))
                File.SetAttributes(PsdImageExportSettings.SettingsPath,
                    File.GetAttributes(PsdImageExportSettings.SettingsPath) & ~FileAttributes.ReadOnly);
            if (backup.Existed)
            {
                File.WriteAllBytes(PsdImageExportSettings.SettingsPath, File.ReadAllBytes(Path.Combine(directory, "original.asset")));
                File.SetAttributes(PsdImageExportSettings.SettingsPath, (FileAttributes)backup.Attributes);
            }
            else if (File.Exists(PsdImageExportSettings.SettingsPath)) File.Delete(PsdImageExportSettings.SettingsPath);
            SessionState.SetString(ReloadGlobalProofKey, backup.Proof);
            SessionState.SetString(ReloadUndoSessionKey, backup.UndoSession);
            PsdImageSettingsRepository.DetachUndo(settings);
            PsdImageSettingsRepository.AttachUndo(settings);
            SessionState.EraseString(ReloadTestKey);
            Directory.Delete(directory, true);
        }

        [TestCase("../outside")]
        [TestCase("invalid")]
        public void InvalidGuidCannotEscapeConfigurationFolder(string guid)
            => Assert.Throws<ArgumentException>(() => PsdImageSettingsRepository.GetConfigPath(guid));
    }
}
