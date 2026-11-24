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
    public sealed class PsdImageVisualReuseExportTests
    {
        private string _root;

        [SetUp]
        public void SetUp()
        {
            _root = "Assets/PsdUiWorkbench/Tests/VisualReuse_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(_root));
        }

        [TearDown]
        public void TearDown()
        {
            PsdImageExportFaults.Inject = null;
            AssetDatabase.DeleteAsset(_root);
            foreach (var item in PsdImageRecovery.ListPending().Where(item => item.AssetPaths.Any(path => path.StartsWith(_root + "/"))))
                PsdImageRecovery.TryRollback(item.Id, out _);
        }

        private static PsdImagePixels Pixels(byte red)
        {
            return new PsdImagePixels(4, 4, Enumerable.Range(0, 16).SelectMany(_ => new byte[] { red, 81, 97, 255 }).ToArray());
        }

        private Sprite Source(string name, byte red)
        {
            string path = _root + "/" + name + ".png";
            var texture = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            try
            {
                texture.LoadRawTextureData(Pixels(red).Rgba);
                texture.Apply();
                File.WriteAllBytes(path, texture.EncodeToPNG());
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Sprite>(path);
        }

        private PsdPrefabPlan Plan(Sprite source)
        {
            return PsdPrefabPlanner.Build(new PsdDocumentSnapshot(
                AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(source)), 40, 40,
                new[]
                {
                    new PsdNode(1, null, "EnergyIcon", false, true, true, false, "1", new PixelRect(3, 7, 4, 4), 0),
                    new PsdNode(2, null, "EnergyIcon", false, true, true, false, "2", new PixelRect(25, 17, 4, 4), 1)
                }), new PsdVisibilityState());
        }

        private PsdImageExportOptions Options(PsdImageVisualReuse reuse)
        {
            return new PsdImageExportOptions
            {
                ImageRoot = _root + "/Images",
                CommonRoot = _root + "/Common",
                DocumentFolder = "document",
                NodeSettings = new PsdImageExportState(new[]
                {
                    new KeyValuePair<int, PsdImageNodeSettings>(1, new PsdImageNodeSettings("ui_icon_energy")),
                    new KeyValuePair<int, PsdImageNodeSettings>(2, new PsdImageNodeSettings("ui_icon_energy", visualReuse: reuse))
                })
            };
        }

        [Test]
        public void ConfirmedVisualReuseExportsOneCommonPngFromChosenSourceAndKeepsOriginals()
        {
            var first = Source("first", 47);
            var second = Source("second", 49);
            var paths = new[] { AssetDatabase.GetAssetPath(first), AssetDatabase.GetAssetPath(second) };
            var before = paths.Concat(paths.Select(path => path + ".meta")).ToDictionary(path => path, File.ReadAllBytes);
            var reuse = new PsdImageVisualReuse(1,
                PsdImageFingerprint.Compute(Pixels(47), default, false),
                PsdImageFingerprint.Compute(Pixels(49), default, false));
            var options = Options(reuse);
            using (var session = PsdImageExportSession.Prepare(Plan(first), id => id == "1" ? first : second, options))
            {
                Assert.That(session.Assets[2].Sprite, Is.SameAs(session.Assets[1].Sprite));
                Assert.That(session.Assets[2].AssetPath, Is.EqualTo(options.CommonRoot + "/ui_icon_energy.png"));
                session.Complete();
            }
            Assert.That(Directory.GetFiles(options.ImageRoot, "*.png", SearchOption.AllDirectories).Length +
                Directory.GetFiles(options.CommonRoot, "*.png", SearchOption.AllDirectories).Length, Is.EqualTo(1));
            var output = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                Assert.That(output.LoadImage(File.ReadAllBytes(options.CommonRoot + "/ui_icon_energy.png")), Is.True);
                Assert.That(output.GetPixels32(), Is.All.EqualTo(new Color32(47, 81, 97, 255)));
            }
            finally { UnityEngine.Object.DestroyImmediate(output); }
            foreach (var pair in before) Assert.That(File.ReadAllBytes(pair.Key), Is.EqualTo(pair.Value), pair.Key);
        }

        private static PsdImageVisualReuse Choice(int sourceId = 1) => new PsdImageVisualReuse(sourceId,
            PsdImageFingerprint.Compute(Pixels(47), default, false),
            PsdImageFingerprint.Compute(Pixels(49), default, false));

        [TestCase("")]
        [TestCase("invalid/name")]
        public void ConfirmedReferenceUsesSourceNameWithoutRequiringAnIndependentTargetName(string targetName)
        {
            var first = Source("first", 47);
            var second = Source("second", 49);
            var plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(
                AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(first)), 40, 40, new[]
                {
                    new PsdNode(1, null, "EnergyIcon", false, true, true, false, "1", new PixelRect(3, 7, 4, 4), 0),
                    new PsdNode(2, null, "", false, true, true, false, "2", new PixelRect(25, 17, 4, 4), 1)
                }), new PsdVisibilityState());
            var options = Options(Choice());
            options.NodeSettings = new PsdImageExportState(new[]
            {
                new KeyValuePair<int, PsdImageNodeSettings>(1, new PsdImageNodeSettings("ui_icon_energy")),
                new KeyValuePair<int, PsdImageNodeSettings>(2, new PsdImageNodeSettings(targetName, visualReuse: Choice()))
            });
            using (var session = PsdImageExportSession.Prepare(plan, id => id == "1" ? first : second, options, new[] { 2 }))
            {
                Assert.That(session.Assets.Keys, Is.EquivalentTo(new[] { 2 }));
                Assert.That(session.Assets[2].ResourceName, Is.EqualTo("ui_icon_energy"));
                session.Complete();
            }
            Assert.That(options.NodeSettings.Get(2).ResourceName, Is.EqualTo(targetName), "休眠的目标逻辑名不应被源名覆盖");
            Assert.That(Directory.GetFiles(options.ImageRoot, "*.png", SearchOption.AllDirectories), Has.Length.EqualTo(1));
        }

        [TestCase(47)]
        [TestCase(49)]
        public void DirectExportWithoutConfirmationKeepsSameOrSimilarPixelsIndependent(byte targetRed)
        {
            var first = Source("first", 47);
            var second = Source("second", targetRed);
            var options = Options(null);
            options.NodeSettings = new PsdImageExportState(new[]
            {
                new KeyValuePair<int, PsdImageNodeSettings>(1, new PsdImageNodeSettings("ui_icon_energy")),
                new KeyValuePair<int, PsdImageNodeSettings>(2, new PsdImageNodeSettings("ui_icon_energy_alt"))
            });
            using (var session = PsdImageExportSession.Prepare(Plan(first), id => id == "1" ? first : second, options))
            {
                Assert.That(session.Assets[1].AssetPath, Is.Not.EqualTo(session.Assets[2].AssetPath));
                Assert.That(session.Assets[2].ResourceName, Is.EqualTo("ui_icon_energy_alt"));
                session.Complete();
            }
            Assert.That(Directory.GetFiles(options.ImageRoot, "*.png", SearchOption.AllDirectories), Has.Length.EqualTo(2));
        }

        [Test]
        public void ConfirmedGroupDoesNotAbsorbAnUnconfirmedIdenticalThirdNode()
        {
            var first = Source("first", 47);
            var second = Source("second", 49);
            var plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(
                AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(first)), 40, 40,
                Enumerable.Range(1, 3).Select(id => new PsdNode(id, null, "EnergyIcon" + id, false, true, true,
                    false, id.ToString(), new PixelRect(id * 7, 5, 4, 4), id - 1))), new PsdVisibilityState());
            var options = Options(Choice());
            options.NodeSettings = new PsdImageExportState(options.NodeSettings.Nodes.Concat(new[]
            {
                new KeyValuePair<int, PsdImageNodeSettings>(3, new PsdImageNodeSettings("ui_icon_energy_alt"))
            }));
            using (var session = PsdImageExportSession.Prepare(plan, id => id == "2" ? second : first, options))
            {
                Assert.That(session.Assets[1].AssetPath, Is.EqualTo(session.Assets[2].AssetPath));
                Assert.That(session.Assets[3].AssetPath, Is.Not.EqualTo(session.Assets[1].AssetPath));
                session.Complete();
            }
            Assert.That(Directory.GetFiles(options.CommonRoot, "*.png"), Has.Length.EqualTo(1));
            Assert.That(Directory.GetFiles(options.ImageRoot, "*.png", SearchOption.AllDirectories), Has.Length.EqualTo(1));
        }

        [Test]
        public void SeparatingPreviouslyConfirmedEqualPixelsPreservesOldAssetAndExportsIndependentResources()
        {
            var first = Source("first", 47);
            var second = Source("second", 47);
            string fingerprint = PsdImageFingerprint.Compute(Pixels(47), default, false);
            var options = Options(new PsdImageVisualReuse(1, fingerprint, fingerprint));
            string common;
            using (var initial = PsdImageExportSession.Prepare(Plan(first), id => id == "1" ? first : second, options))
            {
                common = initial.Assets[1].AssetPath;
                initial.Complete();
            }
            byte[] before = File.ReadAllBytes(common), metadata = File.ReadAllBytes(common + ".meta");
            string guid = AssetDatabase.AssetPathToGUID(common);
            options.NodeSettings = new PsdImageExportState(new[]
            {
                new KeyValuePair<int, PsdImageNodeSettings>(1, new PsdImageNodeSettings("ui_icon_energy")),
                new KeyValuePair<int, PsdImageNodeSettings>(2, new PsdImageNodeSettings("ui_icon_energy_alt"))
            });
            using (var separated = PsdImageExportSession.Prepare(Plan(first), id => id == "1" ? first : second, options))
            {
                Assert.That(separated.Assets[1].AssetPath, Is.Not.EqualTo(separated.Assets[2].AssetPath));
                separated.Complete();
            }
            Assert.That(AssetDatabase.GUIDToAssetPath(guid), Is.EqualTo(common));
            Assert.That(File.ReadAllBytes(common), Is.EqualTo(before));
            Assert.That(File.ReadAllBytes(common + ".meta"), Is.EqualTo(metadata));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ChangingEitherOriginalAfterConfirmationRejectsBeforeWriting(bool changeSource)
        {
            var first = Source("first", 47);
            var second = Source("second", 49);
            var options = Options(Choice());
            if (changeSource) first = Source("first", 91);
            else second = Source("second", 91);
            var error = Assert.Throws<InvalidOperationException>(() =>
                PsdImageExportSession.Prepare(Plan(first), id => id == "1" ? first : second, options));
            Assert.That(error.Message, Does.Contain("失效"));
            Assert.That(Directory.Exists(options.ImageRoot), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void LegacyIndexRequiresExplicitConfirmationBeforeRecordingCanonicalSource(bool keepConfirmation)
        {
            var first = Source("first", 47);
            var second = Source("second", 47);
            string fingerprint = PsdImageFingerprint.Compute(Pixels(47), default, false);
            var options = Options(new PsdImageVisualReuse(1, fingerprint, fingerprint));
            var plan = Plan(first);
            string path;
            using (var initial = PsdImageExportSession.Prepare(plan,
                id => id == "1" ? first : second, options, new[] { 2 }))
            {
                path = initial.Assets[2].AssetPath;
                initial.Complete();
            }
            string indexPath = options.ImageRoot + "/.psd-image-index.json";
            string legacy = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(indexPath),
                "\"CanonicalSourceDocument\"\\s*:\\s*\"[^\"]*\"\\s*,", "");
            legacy = System.Text.RegularExpressions.Regex.Replace(legacy,
                "\"CanonicalSourceId\"\\s*:\\s*-?\\d+\\s*,", "");
            File.WriteAllText(indexPath, legacy);
            byte[] bytes = File.ReadAllBytes(path), meta = File.ReadAllBytes(path + ".meta");
            string guid = AssetDatabase.AssetPathToGUID(path);
            if (keepConfirmation)
            {
                using (var repeated = PsdImageExportSession.Prepare(plan,
                    id => id == "1" ? first : second, options, new[] { 2 }))
                {
                    Assert.That(repeated.Assets[2].AssetPath, Is.EqualTo(path));
                    repeated.Complete();
                }
                Assert.That(File.ReadAllText(indexPath), Does.Contain("\"CanonicalSourceDocument\""));
            }
            else
            {
                options = Options(null);
                var error = Assert.Throws<InvalidOperationException>(() => PsdImageExportSession.Prepare(plan,
                    id => id == "1" ? first : second, options, new[] { 2 }));
                Assert.That(error.Message, Does.Contain("独立源"));
                Assert.That(File.ReadAllText(indexPath), Is.EqualTo(legacy));
            }
            Assert.That(AssetDatabase.AssetPathToGUID(path), Is.EqualTo(guid));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(bytes));
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(meta));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TargetOnlyExportKeepsCanonicalSourceAfterSeparatingItsConsumer(bool detachedTargetFirst)
        {
            var first = Source("first", 47);
            var second = Source("second", 49);
            var plan = Plan(first);
            var options = Options(Choice());
            string originalPath;
            using (var initial = PsdImageExportSession.Prepare(plan,
                id => id == "1" ? first : second, options, new[] { 2 }))
            {
                originalPath = initial.Assets[2].AssetPath;
                initial.Complete();
            }
            string guid = AssetDatabase.AssetPathToGUID(originalPath);
            byte[] bytes = File.ReadAllBytes(originalPath), meta = File.ReadAllBytes(originalPath + ".meta");
            options.NodeSettings = new PsdImageExportState(new[]
            {
                new KeyValuePair<int, PsdImageNodeSettings>(1, new PsdImageNodeSettings("ui_icon_energy")),
                new KeyValuePair<int, PsdImageNodeSettings>(2, new PsdImageNodeSettings("ui_icon_energy_alt"))
            });
            Action exportDetachedTarget = () =>
            {
                using (var detached = PsdImageExportSession.Prepare(plan,
                    id => id == "1" ? first : second, options, new[] { 2 }))
                {
                    Assert.That(detached.Assets[2].AssetPath, Is.Not.EqualTo(originalPath));
                    detached.Complete();
                }
            };
            if (detachedTargetFirst) exportDetachedTarget();
            using (var source = PsdImageExportSession.Prepare(plan,
                id => id == "1" ? first : second, options, new[] { 1 }))
            {
                Assert.That(source.Assets[1].AssetPath, Is.EqualTo(originalPath));
                source.Complete();
            }
            if (!detachedTargetFirst) exportDetachedTarget();
            Assert.That(AssetDatabase.AssetPathToGUID(originalPath), Is.EqualTo(guid));
            Assert.That(File.ReadAllBytes(originalPath), Is.EqualTo(bytes));
            Assert.That(File.ReadAllBytes(originalPath + ".meta"), Is.EqualTo(meta));
        }

        [Test]
        public void SourceOutsideSelectionIsReadWithoutAddingAnUnrequestedTarget()
        {
            var first = Source("first", 47);
            var second = Source("second", 49);
            var options = Options(Choice());
            using (var session = PsdImageExportSession.Prepare(Plan(first),
                id => id == "1" ? first : second, options, new[] { 2 }))
            {
                Assert.That(session.Assets.Keys, Is.EquivalentTo(new[] { 2 }));
                var output = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                try
                {
                    output.LoadImage(File.ReadAllBytes(session.Assets[2].AssetPath));
                    Assert.That(output.GetPixels32(), Is.All.EqualTo(new Color32(47, 81, 97, 255)));
                }
                finally { UnityEngine.Object.DestroyImmediate(output); }
                session.Complete();
            }
            Assert.That(Directory.GetFiles(options.ImageRoot, "*.png", SearchOption.AllDirectories), Has.Length.EqualTo(1));
            string preparedPath = options.ImageRoot + "/document/ui_icon_energy.png";
            string guid = AssetDatabase.AssetPathToGUID(preparedPath);
            byte[] bytes = File.ReadAllBytes(preparedPath), metadata = File.ReadAllBytes(preparedPath + ".meta");
            DateTime written = File.GetLastWriteTimeUtc(preparedPath);
            using (var repeatedTarget = PsdImageExportSession.Prepare(Plan(first),
                id => id == "1" ? first : second, options, new[] { 2 }))
            {
                Assert.That(repeatedTarget.Assets.Keys, Is.EquivalentTo(new[] { 2 }));
                Assert.That(repeatedTarget.Assets[2].AssetPath, Is.EqualTo(preparedPath));
                Assert.That(AssetDatabase.AssetPathToGUID(repeatedTarget.Assets[2].AssetPath), Is.EqualTo(guid));
                repeatedTarget.Complete();
            }
            Assert.That(File.ReadAllBytes(preparedPath), Is.EqualTo(bytes));
            Assert.That(File.ReadAllBytes(preparedPath + ".meta"), Is.EqualTo(metadata));
            Assert.That(File.GetLastWriteTimeUtc(preparedPath), Is.EqualTo(written));
            using (var repeated = PsdImageExportSession.Prepare(Plan(first),
                id => id == "1" ? first : throw new InvalidOperationException("独立源导出无需读取目标"), options, new[] { 1 }))
            {
                Assert.That(repeated.Assets[1].AssetPath, Is.EqualTo(preparedPath));
                Assert.That(AssetDatabase.AssetPathToGUID(repeated.Assets[1].AssetPath), Is.EqualTo(guid));
                repeated.Complete();
            }
        }

        [Test]
        public void MatchingConfirmationFingerprintsCannotBypassDifferentBorderSemantics()
        {
            var first = Source("first", 47);
            var second = Source("second", 49);
            var border = new PsdImageBorder(1, 1, 1, 1);
            var choice = new PsdImageVisualReuse(1,
                PsdImageFingerprint.Compute(Pixels(47), default, false),
                PsdImageFingerprint.Compute(Pixels(49), border, true));
            var options = Options(choice);
            options.NodeSettings = new PsdImageExportState(new[]
            {
                new KeyValuePair<int, PsdImageNodeSettings>(1, options.NodeSettings.Get(1)),
                new KeyValuePair<int, PsdImageNodeSettings>(2, new PsdImageNodeSettings(
                    "ui_icon_energy", PsdImageNineSliceMode.Manual, border, choice))
            });
            var error = Assert.Throws<InvalidOperationException>(() =>
                PsdImageExportSession.Prepare(Plan(first), id => id == "1" ? first : second, options));
            Assert.That(error.Message, Does.Contain("Border"));
            Assert.That(Directory.Exists(options.ImageRoot), Is.False);
        }

        [TestCase(2, "自身")]
        [TestCase(9001, "不存在")]
        public void SelfOrMissingSourceNeverFallsBackToAnUnconfirmedImage(int sourceId, string reason)
        {
            var first = Source("first", 47);
            var second = Source("second", 49);
            var options = Options(Choice(sourceId));
            var error = Assert.Throws<InvalidOperationException>(() =>
                PsdImageExportSession.Prepare(Plan(first), id => id == "1" ? first : second, options));
            Assert.That(error.Message, Does.Contain(reason));
            Assert.That(Directory.Exists(options.ImageRoot), Is.False);
        }

        [Test]
        public void CycleOrChainIsRejectedWithoutWriting()
        {
            var first = Source("first", 47);
            var second = Source("second", 49);
            var options = Options(Choice());
            options.NodeSettings = new PsdImageExportState(new[]
            {
                new KeyValuePair<int, PsdImageNodeSettings>(1, new PsdImageNodeSettings(
                    "ui_icon_energy", visualReuse: new PsdImageVisualReuse(2, Choice().TargetFingerprint, Choice().SourceFingerprint))),
                new KeyValuePair<int, PsdImageNodeSettings>(2, options.NodeSettings.Get(2))
            });
            var error = Assert.Throws<InvalidOperationException>(() =>
                PsdImageExportSession.Prepare(Plan(first), id => id == "1" ? first : second, options));
            Assert.That(error.Message, Does.Contain("链式").Or.Contain("循环"));
            Assert.That(Directory.Exists(options.ImageRoot), Is.False);
        }

        [Test]
        public void TurningOffDeduplicationDoesNotSilentlyIgnoreConfirmedReuse()
        {
            var first = Source("first", 47);
            var second = Source("second", 49);
            var options = Options(Choice());
            options.Deduplicate = false;
            var error = Assert.Throws<InvalidOperationException>(() =>
                PsdImageExportSession.Prepare(Plan(first), id => id == "1" ? first : second, options));
            Assert.That(error.Message, Does.Contain("开启图片去重"));
            Assert.That(Directory.Exists(options.ImageRoot), Is.False);
        }

        [Test]
        public void FailureAfterImportRollsBackOnlyTheConfirmedOutput()
        {
            var first = Source("first", 47);
            var second = Source("second", 49);
            var before = Directory.GetFiles(_root, "*.png").ToDictionary(path => path, File.ReadAllBytes);
            var options = Options(Choice());
            PsdImageExportFaults.Inject = (boundary, _) =>
            {
                if (boundary == "图片已导入") throw new IOException("人工确认复用后的导入故障");
            };
            Assert.Throws<IOException>(() =>
                PsdImageExportSession.Prepare(Plan(first), id => id == "1" ? first : second, options));
            Assert.That(Directory.GetFiles(_root, "*.png", SearchOption.AllDirectories), Is.EquivalentTo(before.Keys));
            foreach (var pair in before) Assert.That(File.ReadAllBytes(pair.Key), Is.EqualTo(pair.Value));
            Assert.That(File.Exists(options.ImageRoot + "/.psd-image-index.json"), Is.False);
        }
    }
}
