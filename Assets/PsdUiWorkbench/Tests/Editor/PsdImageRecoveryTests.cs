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
    public sealed class PsdImageRecoveryTests
    {
        private string _root;
        [SetUp] public void SetUp()
        {
            _root = "Assets/PsdUiWorkbench/Tests/ImageRecovery_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(_root));
        }
        [TearDown] public void TearDown()
        {
            PsdImageExportFaults.Inject = null;
            AssetDatabase.DeleteAsset(_root);
            foreach (var item in PsdImageRecovery.ListPending().Where(item => item.AssetPaths.Any(path => path.StartsWith(_root + "/"))))
                PsdImageRecovery.TryRollback(item.Id, out _);
        }
        private PsdImageExportSession Prepare()
        {
            string path = _root + "/source.png";
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try { texture.SetPixels32(Enumerable.Repeat(new Color32(1, 2, 3, 255), 4).ToArray()); texture.Apply(); File.WriteAllBytes(path, texture.EncodeToPNG()); }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path); importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single; importer.SaveAndReimport();
            var plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(AssetDatabase.AssetPathToGUID(path), 2, 2,
                new[] { new PsdNode(1, null, "Star", false, true, true, false, "one", new PixelRect(0, 0, 2, 2), 0) }), new PsdVisibilityState());
            return PsdImageExportSession.Prepare(plan, _ => AssetDatabase.LoadAssetAtPath<Sprite>(path), new PsdImageExportOptions
            {
                ImageRoot = _root + "/Images", CommonRoot = _root + "/Common", DocumentFolder = "document",
                NodeSettings = new PsdImageExportState(new[] { new KeyValuePair<int, PsdImageNodeSettings>(1, new PsdImageNodeSettings("ui_icon_star")) })
            });
        }
        [Test] public void FailureAfterRealPngImportRollsBackWithoutCommittingIndex()
        {
            PsdImageExportFaults.Inject = (boundary, _) => { if (boundary == "图片已导入") throw new IOException("注入真实存储故障"); };
            Assert.Throws<IOException>(() => Prepare());
            Assert.That(Directory.GetFiles(_root, "*.png", SearchOption.AllDirectories), Has.Length.EqualTo(1));
            Assert.That(File.Exists(_root + "/Images/.psd-image-index.json"), Is.False);
        }
        [Test] public void DisposePreservesExternallyChangedOutputAndRecoveryCanRetryAfterRestoration()
        {
            var session = Prepare(); string path = session.Assets[1].AssetPath;
            byte[] original = File.ReadAllBytes(path); File.AppendAllText(path, "外部修改");
            session.Dispose();
            Assert.That(File.Exists(path), Is.True, "不能删除外部改过的产物。");
            var pending = PsdImageRecovery.ListPending().Single(item => item.AssetPaths.Contains(path));
            Assert.That(PsdImageRecovery.TryRollback(pending.Id, out _), Is.False);
            File.WriteAllBytes(path, original);
            Assert.That(PsdImageRecovery.TryRollback(pending.Id, out _), Is.True);
            Assert.That(File.Exists(path), Is.False);
        }
        [TestCase("索引提交前")]
        [TestCase("索引原子替换前")]
        public void FailureBeforeAtomicIndexReplacementLeavesNoCommittedIndex(string faultBoundary)
        {
            using (var session = Prepare())
            {
                PsdImageExportFaults.Inject = (boundary, _) => { if (boundary == faultBoundary) throw new IOException("索引故障"); };
                Assert.Throws<IOException>(() => session.Complete());
            }
            Assert.That(File.Exists(_root + "/Images/.psd-image-index.json"), Is.False);
            Assert.That(Directory.GetFiles(_root, "*.png", SearchOption.AllDirectories), Has.Length.EqualTo(1));
            Assert.That(Directory.GetFiles(_root, "*.pending", SearchOption.AllDirectories), Is.Empty);
        }
        [Test] public void FailureAfterDiskWriteBeforeImportDeletesOnlyTheRecordedFile()
        {
            PsdImageExportFaults.Inject = (boundary, _) =>
            { if (boundary == "图片已写入") throw new IOException("导入前磁盘故障"); };
            Assert.Throws<IOException>(() => Prepare());
            Assert.That(Directory.GetFiles(_root, "*.png", SearchOption.AllDirectories), Has.Length.EqualTo(1));
            Assert.That(PsdImageRecovery.ListPending().Any(item => item.AssetPaths.Any(path => path.StartsWith(_root + "/"))), Is.False);
        }
        [Test] public void WriteRaceDoesNotDeleteAnIdenticalFileCreatedBySomeoneElse()
        {
            string foreignPath = null; byte[] foreignBytes = null;
            PsdImageExportFaults.Inject = (boundary, path) =>
            {
                if (boundary != "图片写入前") return;
                foreignPath = path; foreignBytes = File.ReadAllBytes(_root + "/source.png");
                File.WriteAllBytes(path, foreignBytes);
            };
            Assert.Throws<IOException>(() => Prepare());
            Assert.That(File.ReadAllBytes(foreignPath), Is.EqualTo(foreignBytes));
            var pending = PsdImageRecovery.ListPending().Single(item => item.AssetPaths.Contains(foreignPath));
            Assert.That(PsdImageRecovery.TryRollback(pending.Id, out _), Is.False);
        }
        [Test] public void FailureAfterInitialImportCanRollbackGeneratedMetadata()
        {
            PsdImageExportFaults.Inject = (boundary, _) =>
            { if (boundary == "图片首次导入") throw new IOException("初次导入后故障"); };
            Assert.Throws<IOException>(() => Prepare());
            Assert.That(Directory.GetFiles(_root, "*.png", SearchOption.AllDirectories), Has.Length.EqualTo(1));
        }
        [Test] public void PostCommitFailureReturnsCommittedAssetsAndOlderJournalCannotRollbackANewerCommit()
        {
            string path;
            using (var session = Prepare())
            {
                path = session.Assets[1].AssetPath;
                PsdImageExportFaults.Inject = (boundary, _) =>
                { if (boundary == "索引已提交") throw new IOException("提交决定之后中断"); };
                session.Complete();
                Assert.That(File.Exists(_root + "/Images/.psd-image-index.json"), Is.True);
                Assert.That(session.Summary, Does.Contain("已提交"));
                Assert.That(File.Exists(path), Is.True);
            }
            var pending = PsdImageRecovery.ListPending().Single(item => item.AssetPaths.Contains(path));
            PsdImageExportFaults.Inject = null;
            using (var session = Prepare()) session.Complete();
            Assert.That(PsdImageRecovery.TryRollback(pending.Id, out _), Is.True);
            Assert.That(File.Exists(path), Is.True);
        }
        [Test] public void UncommittedUnindexedPngRequiresRecoveryBeforeLaterExportCanUseItsName()
        {
            string path; byte[] original;
            using (var first = Prepare())
            {
                path = first.Assets[1].AssetPath;
                original = File.ReadAllBytes(path);
                // 模拟崩溃留下未决事务：暂时阻止 Dispose 清理，再还原日志登记的产物。
                File.AppendAllText(path, "阻止自动清理");
            }
            File.WriteAllBytes(path, original);
            var pending = PsdImageRecovery.ListPending().Single(item => item.AssetPaths.Contains(path));
            string guid = AssetDatabase.AssetPathToGUID(path);
            byte[] meta = File.ReadAllBytes(path + ".meta");
            var exception = Assert.Throws<InvalidOperationException>(() => Prepare());
            Assert.That(exception.Message, Does.Contain("独立源"));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(original), "未登记资源不能按内容相同被接管");
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(meta));
            Assert.That(AssetDatabase.GUIDToAssetPath(guid), Is.EqualTo(path));
            Assert.That(PsdImageRecovery.TryRollback(pending.Id, out _), Is.True);
            Assert.That(File.Exists(path), Is.False);
            Assert.That(File.Exists(path + ".meta"), Is.False);
            Assert.That(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets), Is.Empty);
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            using (var second = Prepare())
            {
                Assert.That(second.Assets[1].AssetPath, Is.EqualTo(path));
                second.Complete();
            }
            Assert.That(File.Exists(path), Is.True);
            Assert.That(File.Exists(_root + "/Images/.psd-image-index.json"), Is.True);
            Assert.That(PsdImageRecovery.ListPending().Any(item => item.Id == pending.Id), Is.False);
        }
        [Test] public void ExternalImporterChangeIsPreservedByRollback()
        {
            var session = Prepare(); string path = session.Assets[1].AssetPath;
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.spritePixelsPerUnit = 123; importer.SaveAndReimport();
            byte[] changed = File.ReadAllBytes(path + ".meta");
            session.Dispose();
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(changed));
            var pending = PsdImageRecovery.ListPending().Single(item => item.AssetPaths.Contains(path));
            Assert.That(PsdImageRecovery.TryRollback(pending.Id, out _), Is.False);
        }
        [Test] public void ChangedSourceCannotBeCommittedWithoutAnExternalWindowGuard()
        {
            string output;
            using (var session = Prepare())
            {
                output = session.Assets[1].AssetPath;
                File.AppendAllText(_root + "/source.png", "导出期间源文件变化");
                Assert.Throws<InvalidOperationException>(() => session.Complete());
            }
            Assert.That(File.Exists(output), Is.False);
            Assert.That(File.Exists(_root + "/Images/.psd-image-index.json"), Is.False);
        }
        [Test] public void MovedSourceCannotBeCommittedEvenWhenItsGuidWasPreserved()
        {
            string output;
            using (var session = Prepare())
            {
                output = session.Assets[1].AssetPath;
                Assert.That(AssetDatabase.MoveAsset(_root + "/source.png", _root + "/moved.png"), Is.Empty);
                Assert.Throws<InvalidOperationException>(() => session.Complete());
            }
            Assert.That(File.Exists(output), Is.False);
        }
        [Test] public void PublicRecoveryCannotDeleteAnActiveSessionsOutputs()
        {
            using (var session = Prepare())
            {
                string output = session.Assets[1].AssetPath;
                var pending = PsdImageRecovery.ListPending().Single(item => item.AssetPaths.Contains(output));
                Assert.That(PsdImageRecovery.TryRollback(pending.Id, out _), Is.False);
                Assert.That(File.Exists(output), Is.True);
                session.Complete();
            }
        }
        [Test] public void CommitAfterPrepareRejectsAnExternallyChangedIndexAndKeepsIt()
        {
            using (var session = Prepare())
            {
                string index = _root + "/Images/.psd-image-index.json";
                File.WriteAllText(index, "外部写入不能被提交覆盖");
                Assert.Throws<InvalidOperationException>(() => session.Complete());
                Assert.That(File.ReadAllText(index), Is.EqualTo("外部写入不能被提交覆盖"));
            }
        }
        [Test] public void RecoveryIdentifierCannotTraverseOutsideRecoveryDirectory()
        {
            Assert.That(PsdImageRecovery.TryRollback("../another", out string diagnostic), Is.False);
            Assert.That(diagnostic, Does.Contain("恢复未完成"));
        }
    }
}
