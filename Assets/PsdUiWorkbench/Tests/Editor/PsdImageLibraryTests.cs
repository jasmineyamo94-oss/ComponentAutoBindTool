using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageLibraryTests
    {
        private string _root;
        [DllImport("kernel32.dll", EntryPoint = "CreateSymbolicLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.I1)]
        private static extern bool CreateDirectoryLink(string link, string target, int flags);
        [SetUp] public void SetUp()
        {
            _root = "Assets/PsdUiWorkbench/Tests/ImageLibrary_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(_root));
        }
        [TearDown] public void TearDown()
        {
            PsdImageExportFaults.Inject = null;
            AssetDatabase.DeleteAsset(_root);
            foreach (var item in PsdImageRecovery.ListPending().Where(item => item.AssetPaths.Any(path => path.StartsWith(_root + "/"))))
                PsdImageRecovery.TryRollback(item.Id, out _);
        }
        private Sprite Source(string name, byte red = 47)
        {
            string path = _root + "/" + name + ".png";
            var texture = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            try
            {
                texture.SetPixels32(Enumerable.Repeat(new Color32(red, 81, 97, 255), 16).ToArray());
                texture.Apply(); File.WriteAllBytes(path, texture.EncodeToPNG());
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Sprite>(path);
        }
        private PsdPrefabPlan Plan(Sprite source, params string[] names)
        {
            return PsdPrefabPlanner.Build(new PsdDocumentSnapshot(AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(source)), 40, 40,
                names.Select((name, i) => new PsdNode(i + 1, null, name, false, true, true, false, (i + 1).ToString(),
                    new PixelRect(i * 5, 0, 4, 4), i))), new PsdVisibilityState());
        }

        private PsdPrefabPlan PlanWithRoot(Sprite source, string rootName, int count = 1)
        {
            return PsdPrefabPlanner.Build(new PsdDocumentSnapshot(AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(source)), 40, 40,
                Enumerable.Range(1, count).Select(id => new PsdNode(id, null, "Image" + id, false, true, true, false,
                    id.ToString(), new PixelRect(id * 5, 0, 4, 4), id))), new PsdVisibilityState(),
                names: new PsdNodeNameState(rootNameOverride: rootName));
        }

        [Test]
        public void LegacyIndependentPngKeepsManualBorderAndOriginalIdentityOnReexport()
        {
            var source = Source("manual_border");
            var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_deco_title_ornament"));
            var plan = Plan(source, "TitleOrnament");
            string path, guid;
            long fileId;
            using (var initial = PsdImageExportSession.Prepare(plan, _ => source, options))
            {
                path = initial.Assets[1].AssetPath;
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(initial.Assets[1].Sprite, out guid, out fileId), Is.True);
                initial.Complete();
            }
            string indexPath = options.ImageRoot + "/" + PsdImageStorage.IndexName;
            string legacy = File.ReadAllText(indexPath);
            legacy = System.Text.RegularExpressions.Regex.Replace(legacy, ",\\s*\"SourcePixelsFingerprint\"\\s*:\\s*\"[^\"]*\"", "");
            File.WriteAllText(indexPath, legacy);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            var settings = new TextureImporterSettings();
            importer.ReadTextureSettings(settings);
            var border = new Vector4(1, 0, 1, 0);
            var property = typeof(TextureImporterSettings).GetProperty("spriteBorder");
            var field = typeof(TextureImporterSettings).GetField("spriteBorder");
            if (property != null) property.SetValue(settings, border);
            else if (field != null) field.SetValue(settings, border);
            else
            {
                typeof(TextureImporter).GetProperty("spriteBorder").SetValue(importer, border);
                importer.ReadTextureSettings(settings);
            }
            importer.SetTextureSettings(settings);
            importer.SaveAndReimport();
            byte[] png = File.ReadAllBytes(path), meta = File.ReadAllBytes(path + ".meta");
            using (var next = PsdImageExportSession.Prepare(plan, _ => source, options))
            {
                Assert.That(next.Assets[1].AssetPath, Is.EqualTo(path));
                Assert.That(next.Assets[1].IsSliced, Is.True);
                Assert.That(next.Assets[1].Sprite.border, Is.EqualTo(border));
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(next.Assets[1].Sprite, out string actualGuid, out long actualId), Is.True);
                Assert.That((actualGuid, actualId), Is.EqualTo((guid, fileId)));
                Assert.That(File.ReadAllText(indexPath), Is.EqualTo(legacy), "尚未提交时不能更新图片索引。");
                next.Complete();
            }
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(png));
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(meta));
            Assert.That(PsdImageLibrary.FindRegisteredSprite(options, plan.AssetGuid, 1), Is.Not.Null);
            using (var repeat = PsdImageExportSession.Prepare(plan, _ => source, options))
            {
                Assert.That(repeat.Assets[1].IsSliced, Is.True, "已采纳边界在再次导出时仍优先。");
                repeat.Complete();
            }
            var output = PsdPrefabExporter.Export(plan, _root + "/window.prefab", _ => source, options);
            var image = AssetDatabase.LoadAssetAtPath<GameObject>(output.AssetPath).GetComponentInChildren<UnityEngine.UI.Image>(true);
            Assert.That(image.type, Is.EqualTo(UnityEngine.UI.Image.Type.Sliced));
            Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(image.sprite, out string prefabGuid, out long prefabId), Is.True);
            Assert.That((prefabGuid, prefabId), Is.EqualTo((guid, fileId)));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(png));
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(meta));
        }

        [Test]
        public void RegisteredSourceUpdateRequiresFreshChoiceAndPublishesWithoutReplacingTheOldPng()
        {
            string source = _root + "/source.bytes";
            void Write(byte title, byte other)
            {
                PsdImagePixelSourceFixture.Layer Layer(int id, byte red) => new PsdImagePixelSourceFixture.Layer
                {
                    Id = id, Width = 4, Height = 4,
                    Rgba = Enumerable.Range(0, 16).SelectMany(i => new byte[] { (byte)(red + i), 81, 97, 255 }).ToArray()
                };
                File.WriteAllBytes(source, PsdImagePixelSourceFixture.Build(new[] { Layer(1, title), Layer(2, other) }));
                AssetDatabase.ImportAsset(source, ImportAssetOptions.ForceSynchronousImport);
            }
            Write(40, 80);
            string assetGuid = AssetDatabase.AssetPathToGUID(source);
            var plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(assetGuid, 8, 8,
                new[] { new PsdNode(1, null, "TitleOrnament", false, true, true, false, "one", new PixelRect(0, 0, 4, 4), 0) }),
                new PsdVisibilityState());
            var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_deco_title_ornament", PsdImageNineSliceMode.Manual,
                new PsdImageBorder(1, 0, 1, 0)));
            IReadOnlyList<PsdRegisteredImageReview> Preview() => PsdImageExportSession.PreviewRegisteredImages(plan, options, null, node =>
            {
                using var decoder = new PsdImagePixelSource(assetGuid);
                var pixels = decoder.Read(node, null);
                return (PsdImageFingerprint.ComputeSourcePixels(pixels), pixels.Width, pixels.Height, "");
            });
            void Choose(PsdRegisteredImageReview review, PsdRegisteredImageAction action)
                => options.RegisteredImageChoices = new Dictionary<int, PsdRegisteredImageChoice>
                    { [1] = new PsdRegisteredImageChoice(review.Proof, action) };
            string path;
            using (var first = PsdImageExportSession.Prepare(plan, null, options))
            { path = first.Assets[1].AssetPath; first.Complete(); }
            byte[] oldPng = File.ReadAllBytes(path), oldMeta = File.ReadAllBytes(path + ".meta");
            string indexPath = options.ImageRoot + "/" + PsdImageStorage.IndexName;
            byte[] oldIndex = File.ReadAllBytes(indexPath);
            Write(40, 120);
            Assert.That(Preview(), Is.Empty, "只有其他 PSD 层变化不能触发源图提示。");
            Write(50, 120);
            var firstChange = Preview().Single();
            Assert.That(firstChange.State, Is.EqualTo(PsdRegisteredImageState.SourceChanged));
            Assert.Throws<InvalidOperationException>(() => PsdImageExportSession.Prepare(plan, null, options));
            Choose(firstChange, PsdRegisteredImageAction.KeepExisting);
            using (var cancelled = PsdImageExportSession.Prepare(plan, null, options))
                Assert.That(cancelled.Assets[1].AssetPath, Is.EqualTo(path));
            Assert.That(File.ReadAllBytes(indexPath), Is.EqualTo(oldIndex));
            using (var kept = PsdImageExportSession.Prepare(plan, null, options))
            { Assert.That(kept.Assets[1].AssetPath, Is.EqualTo(path)); kept.Complete(); }
            options.RegisteredImageChoices = null;
            Assert.That(Preview().Single().State, Is.EqualTo(PsdRegisteredImageState.UseBorder));
            Write(60, 120);
            var nextChange = Preview().Single();
            Assert.That(nextChange.State, Is.EqualTo(PsdRegisteredImageState.SourceChanged));
            Choose(firstChange, PsdRegisteredImageAction.PublishNew);
            Assert.Throws<InvalidOperationException>(() => PsdImageExportSession.Prepare(plan, null, options));
            Choose(nextChange, PsdRegisteredImageAction.PublishNew);
            string abortedPath;
            using (var aborted = PsdImageExportSession.Prepare(plan, null, options))
            {
                abortedPath = aborted.Assets[1].AssetPath;
                File.AppendAllText(path + ".meta", "\n# 外部修改\n");
                var exception = Assert.Throws<InvalidOperationException>(aborted.Complete);
                Assert.That(exception.Message, Does.Contain("旧图片或导入设置已变化"));
            }
            Assert.That(File.Exists(abortedPath), Is.False);
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.Not.EqualTo(oldMeta), "回滚不能还原或删除外部修改。");
            File.WriteAllBytes(path + ".meta", oldMeta);
            Choose(Preview().Single(), PsdRegisteredImageAction.PublishNew);
            string newPath;
            using (var published = PsdImageExportSession.Prepare(plan, null, options))
            {
                newPath = published.Assets[1].AssetPath;
                Assert.That(newPath, Does.EndWith("_v2.png"));
                Assert.That(published.Assets[1].Border, Is.EqualTo(new PsdImageBorder(1, 0, 1, 0)));
                published.Complete();
            }
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(oldPng));
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(oldMeta));
            Assert.That(File.ReadAllBytes(newPath), Is.Not.EqualTo(oldPng));
            options.RegisteredImageChoices = null;
            using (var repeat = PsdImageExportSession.Prepare(plan, null, options))
            { Assert.That(repeat.Assets[1].AssetPath, Is.EqualTo(newPath)); repeat.Complete(); }
            Assert.That(Directory.GetFiles(options.ImageRoot, "*.png", SearchOption.AllDirectories), Has.Length.EqualTo(2));
        }

        [TestCase("旧边界过大")]
        [TestCase("零边界新版")]
        [TestCase("旧压缩图补基线")]
        public void RegisteredImageHandlesLegacyCompressionAndRepeatExport(string scenario)
        {
            bool shrink = scenario == "旧边界过大", legacy = scenario == "旧压缩图补基线";
            string source = _root + "/source.bytes";
            PsdPrefabPlan Write(int width, bool repeatX, int red)
            {
                var layer = new PsdImagePixelSourceFixture.Layer
                {
                    Id = 1, Width = width, Height = 8,
                    Rgba = Enumerable.Range(0, width * 8).SelectMany(i =>
                    {
                        int x = i % width, y = i / width;
                        return new byte[] { (byte)(red + (repeatX && x >= 1 && x <= 6 ? 1 : x)), (byte)(70 + y), 97, 255 };
                    }).ToArray()
                };
                File.WriteAllBytes(source, PsdImagePixelSourceFixture.Build(new[] { layer }));
                AssetDatabase.ImportAsset(source, ImportAssetOptions.ForceSynchronousImport);
                return PsdPrefabPlanner.Build(new PsdDocumentSnapshot(AssetDatabase.AssetPathToGUID(source), 8, 8,
                    new[] { new PsdNode(1, null, "TitleOrnament", false, true, true, false, "one", new PixelRect(0, 0, width, 8), 0) }),
                    new PsdVisibilityState());
            }
            var plan = Write(8, legacy, 20);
            var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_deco_title_ornament",
                shrink ? PsdImageNineSliceMode.Manual : PsdImageNineSliceMode.Automatic, new PsdImageBorder(1, 0, 1, 0)));
            string oldPath, index = options.ImageRoot + "/" + PsdImageStorage.IndexName;
            using (var initial = PsdImageExportSession.Prepare(plan, null, options))
            {
                oldPath = initial.Assets[1].AssetPath;
                Assert.That(initial.Assets[1].IsSliced, Is.EqualTo(shrink || legacy));
                if (legacy) Assert.That(initial.Assets[1].Sprite.rect.width, Is.LessThan(8));
                initial.Complete();
            }
            if (legacy)
            {
                string text = File.ReadAllText(index);
                string legacyIndex = System.Text.RegularExpressions.Regex.Replace(text, ",\\s*\"SourcePixelsFingerprint\"\\s*:\\s*\"[^\"]*\"", "");
                File.WriteAllText(index, legacyIndex);
                using var establishBaseline = PsdImageExportSession.Prepare(plan, null, options);
                Assert.That(establishBaseline.Assets[1].AssetPath, Is.EqualTo(oldPath));
                establishBaseline.Complete();
                Assert.That(PsdImageStorage.LoadIndex(index).Assets.Single().SourcePixelsFingerprint, Is.Not.Empty);
            }
            byte[] oldPng = File.ReadAllBytes(oldPath);
            plan = Write(shrink ? 2 : 8, !shrink, 40);
            var change = PsdImageExportSession.PreviewRegisteredImages(plan, options, null, node =>
            {
                var original = PsdImageDecodeService.Read(plan, node, options, null, 0,
                    () => PsdImageExportSession.ReadRegisteredLibrary(plan, options)).Original;
                return (PsdImageFingerprint.ComputeSourcePixels(original), original.Width, original.Height, "");
            }).Single();
            Assert.That(change.State, Is.EqualTo(PsdRegisteredImageState.SourceChanged));
            Assert.That(change.CanKeepBorder, Is.EqualTo(!shrink));
            options.RegisteredImageChoices = new Dictionary<int, PsdRegisteredImageChoice>
                { [1] = new PsdRegisteredImageChoice(change.Proof, PsdRegisteredImageAction.PublishNew) };
            string newPath;
            using (var published = PsdImageExportSession.Prepare(plan, null, options))
            {
                newPath = published.Assets[1].AssetPath;
                Assert.That(newPath, Does.EndWith("_v2.png"));
                Assert.That(published.Assets[1].IsSliced, Is.EqualTo(legacy));
                published.Complete();
            }
            options.RegisteredImageChoices = null;
            using (var repeat = PsdImageExportSession.Prepare(plan, null, options))
            {
                Assert.That(repeat.Assets[1].AssetPath, Is.EqualTo(newPath));
                Assert.That(repeat.Assets[1].IsSliced, Is.EqualTo(legacy));
                repeat.Complete();
            }
            Assert.That(File.ReadAllBytes(oldPath), Is.EqualTo(oldPng));
        }

        [Test]
        public void PrefabMigrationReusesManagedPngInPlaceAndLookupRejectsDisputedEvidence()
        {
            var source = Source("migration_source");
            var options = Options();
            options.DocumentFolder = "";
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            var originalPlan = PlanWithRoot(source, "OldView");
            string path;
            Sprite registered;
            using (var initial = PsdImageExportSession.Prepare(originalPlan, _ => source, options))
            {
                path = initial.Assets[1].AssetPath;
                registered = initial.Assets[1].Sprite;
                initial.Complete();
            }
            byte[] png = File.ReadAllBytes(path), meta = File.ReadAllBytes(path + ".meta");
            Assert.That(PsdImageLibrary.FindRegisteredSprite(options, originalPlan.AssetGuid, 1), Is.EqualTo(registered));
            using (var migration = PsdImageExportSession.PrepareForPrefabMigration(
                PlanWithRoot(source, "NewView"), _ => source, options, new[] { 1 }))
            {
                Assert.That(migration.Assets.Keys, Is.EquivalentTo(new[] { 1 }));
                Assert.That(migration.Assets[1].Sprite, Is.EqualTo(registered));
                Assert.That(migration.Assets[1].AssetPath, Is.EqualTo(path));
                migration.Complete();
            }
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(png));
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(meta));
            Assert.That(Directory.Exists(options.ImageRoot + "/NewView"), Is.False);
            string indexPath = options.ImageRoot + "/" + PsdImageStorage.IndexName;
            var index = PsdImageStorage.LoadIndex(indexPath);
            index.Assets.Add(index.Assets.Single());
            File.WriteAllText(indexPath, JsonUtility.ToJson(index));
            byte[] disputed = File.ReadAllBytes(indexPath);
            Assert.That(PsdImageLibrary.FindRegisteredSprite(options, originalPlan.AssetGuid, 1), Is.Null);
            Assert.That(File.ReadAllBytes(indexPath), Is.EqualTo(disputed));
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(meta));
        }

        [Test]
        public void PrefabMigrationRejectsImplicitModeAndInexactScopeBeforeWriting()
        {
            var source = Source("migration_scope");
            var plan = PlanWithRoot(source, "ScopeView");
            var options = Options();
            options.UsePng = false;
            Assert.Throws<InvalidOperationException>(() =>
                PsdImageExportSession.PrepareForPrefabMigration(plan, _ => source, options, new[] { 1 }));
            options.UsePng = true;
            Assert.Throws<ArgumentNullException>(() =>
                PsdImageExportSession.PrepareForPrefabMigration(plan, _ => source, options, null));
            foreach (var scope in new[] { Array.Empty<int>(), new[] { 1, 1 }, new[] { 1, 999 } })
                Assert.Throws<InvalidOperationException>(() =>
                    PsdImageExportSession.PrepareForPrefabMigration(plan, _ => source, options, scope));
            Assert.That(Directory.Exists(options.ImageRoot), Is.False);
        }

        [Test]
        public void PrefabMigrationDecodesUnselectedReuseSourceWithoutExportingItOrPromotingPng()
        {
            var source = Source("migration_dependency");
            var options = Options();
            var plan = Plan(source, "Image1", "Image2");
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            string path;
            using (var initial = PsdImageExportSession.Prepare(plan, _ => source, options, new[] { 1 }))
            {
                path = initial.Assets[1].AssetPath;
                initial.Complete();
            }
            byte[] png = File.ReadAllBytes(path), meta = File.ReadAllBytes(path + ".meta");
            options.NodeSettings = ConfirmedNames();
            options.PromoteManagedResources = true;
            options.Deduplicate = true;
            var decoded = new List<string>();
            using (var migration = PsdImageExportSession.PrepareForPrefabMigration(plan,
                id => { decoded.Add(id); return source; }, options, new[] { 2 }))
            {
                Assert.That(decoded, Does.Contain("1").And.Contain("2"));
                Assert.That(migration.Assets.Keys, Is.EquivalentTo(new[] { 2 }));
                Assert.That(migration.Assets[2].AssetPath, Is.EqualTo(path));
                migration.Complete();
            }
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(png));
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(meta));
            Assert.That(PsdImageLibrary.FindRegisteredSprite(options, plan.AssetGuid, 2),
                Is.EqualTo(AssetDatabase.LoadAssetAtPath<Sprite>(path)));
        }

        [Test]
        public void RootDirectoryRenameMovesOnlySelectedIndependentSpriteAndKeepsPrefabReference()
        {
            var source = Source("source");
            var options = Options();
            options.DocumentFolder = "";
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"), new PsdImageNodeSettings("ui_icon_favorite"));
            string original, untouched;
            string guid;
            long fileId;
            string prefabPath = _root + "/consumer.prefab";
            using (var initial = PsdImageExportSession.Prepare(PlanWithRoot(source, "OldView", 2), _ => source, options))
            {
                original = initial.Assets[1].AssetPath;
                untouched = initial.Assets[2].AssetPath;
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(initial.Assets[1].Sprite, out guid, out fileId), Is.True);
                initial.Complete();
                var consumer = new GameObject("Consumer", typeof(RectTransform), typeof(UnityEngine.UI.Image));
                try
                {
                    consumer.GetComponent<UnityEngine.UI.Image>().sprite = initial.Assets[1].Sprite;
                    Assert.That(PrefabUtility.SaveAsPrefabAsset(consumer, prefabPath), Is.Not.Null);
                }
                finally { UnityEngine.Object.DestroyImmediate(consumer); }
            }
            string manual = options.ImageRoot + "/OldView/manual.png";
            Assert.That(AssetDatabase.CopyAsset(original, manual), Is.True);
            string destination = options.ImageRoot + "/RenamedView/ui_icon_star.png";
            var renamed = PlanWithRoot(source, "RenamedView", 2);
            string indexPath = options.ImageRoot + "/.psd-image-index.json";
            byte[] before = File.ReadAllBytes(indexPath);
            string Fingerprint(PsdPrefabNode node) => PsdImageDecodeService.Read(renamed, node, options, _ => source).Fingerprint;
            var moves = PsdImageExportSession.PreviewDocumentMoves(renamed, options, new[] { 1 }, Fingerprint);
            Assert.That(moves, Is.EqualTo(new[] { (original, destination) }));
            Assert.That(File.ReadAllBytes(indexPath), Is.EqualTo(before));
            Assert.That(AssetDatabase.GUIDToAssetPath(guid), Is.EqualTo(original));
            Assert.That(Directory.Exists(options.ImageRoot + "/RenamedView"), Is.False);
            using (var updated = PsdImageExportSession.Prepare(renamed, _ => source, options, new[] { 1 }))
            {
                Assert.That(updated.Assets[1].AssetPath, Is.EqualTo(destination));
                updated.Complete();
            }
            Assert.That(AssetDatabase.GUIDToAssetPath(guid), Is.EqualTo(destination));
            var reference = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath).GetComponent<UnityEngine.UI.Image>().sprite;
            Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(reference, out string afterGuid, out long afterId), Is.True);
            Assert.That((afterGuid, afterId), Is.EqualTo((guid, fileId)));
            Assert.That(File.Exists(original), Is.False);
            Assert.That(File.Exists(untouched), Is.True);
            Assert.That(File.Exists(manual), Is.True);
            Assert.That(File.ReadAllText(options.ImageRoot + "/.psd-image-index.json"), Does.Contain(destination).And.Not.Contain(original));
            using var repeated = PsdImageExportSession.Prepare(renamed, _ => source, options, new[] { 1 });
            Assert.That(repeated.Assets[1].AssetPath, Is.EqualTo(destination));
            repeated.Complete();
        }

        [TestCase("occupied")]
        [TestCase("commit failure")]
        [TestCase("explicit folder")]
        public void RootDirectoryMigrationHonorsCollisionRollbackAndManualFolder(string scenario)
        {
            var source = Source("source");
            var options = Options();
            options.DocumentFolder = "";
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            string oldPath, guid;
            using (var initial = PsdImageExportSession.Prepare(PlanWithRoot(source, "OldView"), _ => source, options))
            {
                oldPath = initial.Assets[1].AssetPath;
                guid = AssetDatabase.AssetPathToGUID(oldPath);
                initial.Complete();
            }
            var next = PlanWithRoot(source, "NewView");
            string destination = options.ImageRoot + "/NewView/ui_icon_star.png";
            string indexPath = options.ImageRoot + "/.psd-image-index.json";
            byte[] index = File.ReadAllBytes(indexPath), oldPng = File.ReadAllBytes(oldPath), oldMeta = File.ReadAllBytes(oldPath + ".meta");
            if (scenario == "occupied")
            {
                AssetDatabase.CreateFolder(options.ImageRoot, "NewView");
                Assert.That(AssetDatabase.CopyAsset(oldPath, destination), Is.True);
                string conflict = AssetDatabase.AssetPathToGUID(destination);
                Assert.That(Assert.Throws<InvalidOperationException>(() => PsdImageExportSession.PreviewDocumentMoves(next, options,
                    null, node => PsdImageDecodeService.Read(next, node, options, _ => source).Fingerprint)).Message, Does.Contain("目标已占用"));
                Assert.That(Assert.Throws<InvalidOperationException>(() => PsdImageExportSession.Prepare(next, _ => source, options)).Message,
                    Does.Contain("目标已占用"));
                Assert.That(AssetDatabase.AssetPathToGUID(destination), Is.EqualTo(conflict));
            }
            else if (scenario == "commit failure")
            {
                using (var pending = PsdImageExportSession.Prepare(next, _ => source, options))
                {
                    Assert.That(AssetDatabase.GUIDToAssetPath(guid), Is.EqualTo(destination));
                    PsdImageExportFaults.Inject = (boundary, _) =>
                    {
                        if (boundary == "索引原子替换前") throw new IOException("迁移后的提交失败");
                    };
                    try { Assert.Throws<IOException>(() => pending.Complete()); }
                    finally { PsdImageExportFaults.Inject = null; }
                }
                Assert.That(File.Exists(destination), Is.False);
                Assert.That(File.Exists(destination + ".meta"), Is.False);
            }
            else
            {
                options.DocumentFolder = "OldView";
                Assert.That(PsdImageExportSession.PreviewDocumentMoves(next, options, null,
                    _ => throw new Exception("显式目录不需预览迁移")), Is.Empty);
                using var stable = PsdImageExportSession.Prepare(next, _ => source, options);
                Assert.That(stable.Assets[1].AssetPath, Is.EqualTo(oldPath));
                stable.Complete();
                Assert.That(File.Exists(destination), Is.False);
            }
            Assert.That(AssetDatabase.GUIDToAssetPath(guid), Is.EqualTo(oldPath));
            Assert.That(File.ReadAllBytes(oldPath), Is.EqualTo(oldPng));
            Assert.That(File.ReadAllBytes(oldPath + ".meta"), Is.EqualTo(oldMeta));
            if (scenario != "explicit folder") Assert.That(File.ReadAllBytes(indexPath), Is.EqualTo(index));
        }

        private PsdImageExportOptions Options() => new PsdImageExportOptions
        {
            ImageRoot = _root + "/Images", CommonRoot = _root + "/Common", DocumentFolder = "document"
        };
        private static PsdImageExportState Names(params PsdImageNodeSettings[] settings) => new PsdImageExportState(
            settings.Select((value, i) => new KeyValuePair<int, PsdImageNodeSettings>(i + 1, value)));

        private static PsdImageExportState ConfirmedNames(string name = "ui_icon_star")
        {
            var pixels = new PsdImagePixels(4, 4,
                Enumerable.Repeat(new byte[] { 47, 81, 97, 255 }, 16).SelectMany(pixel => pixel).ToArray());
            string fingerprint = PsdImageFingerprint.Compute(pixels, default, false);
            return Names(new PsdImageNodeSettings(name), new PsdImageNodeSettings(name,
                visualReuse: new PsdImageVisualReuse(1, fingerprint, fingerprint)));
        }

        [Test] public void SamePixelsDifferentPngEncodingStillExportIndependentSpritesWithoutConfirmation()
        {
            var source = Source("source"); var copy = Source("copy");
            // 即使解码像素完全一致，编码差异与 SHA 都不能代替人工确认。
            using (var stream = File.Open(AssetDatabase.GetAssetPath(copy), FileMode.Append)) stream.WriteByte(0);
            AssetDatabase.ImportAsset(AssetDatabase.GetAssetPath(copy), ImportAssetOptions.ForceSynchronousImport);
            var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"), new PsdImageNodeSettings("ui_icon_favorite"));
            using (var session = PsdImageExportSession.Prepare(Plan(source, "one", "two"), id => id == "1" ? source : copy, options))
            {
                Assert.That(session.Assets[1].Sprite, Is.Not.SameAs(session.Assets[2].Sprite));
                Assert.That(session.Assets[1].AssetPath, Is.EqualTo(options.ImageRoot + "/document/ui_icon_star.png"));
                Assert.That(session.Assets[2].AssetPath, Is.EqualTo(options.ImageRoot + "/document/ui_icon_favorite.png"));
                session.Complete();
            }
            Assert.That(Directory.GetFiles(options.ImageRoot, "*.png", SearchOption.AllDirectories), Has.Length.EqualTo(2));
        }
        [Test] public void SameNameDifferentPixelsRejectsWithoutLeavingPng()
        {
            var source = Source("source"); var other = Source("other", 99); var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"), new PsdImageNodeSettings("ui_icon_star"));
            var error = Assert.Throws<InvalidOperationException>(() => PsdImageExportSession.Prepare(Plan(source, "one", "two"), id => id == "1" ? source : other, options));
            Assert.That(error.Message, Does.Contain("ID 1").And.Contain("ID 2").And.Contain("16/16"));
            Assert.That(Directory.Exists(options.ImageRoot) ? Directory.GetFiles(options.ImageRoot, "*.png", SearchOption.AllDirectories).Length : 0, Is.Zero);
        }
        [TestCase(true)]
        [TestCase(false)]
        public void SameNamedIndependentNodesRequireReviewEvenWhenPixelsMatch(bool deduplicate)
        {
            var source = Source("source"); var options = Options(); options.Deduplicate = deduplicate;
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"), new PsdImageNodeSettings("ui_icon_star"));
            var error = Assert.Throws<InvalidOperationException>(() =>
                PsdImageExportSession.Prepare(Plan(source, "one", "two"), _ => source, options));
            Assert.That(error.Message, Does.Contain("未经确认").And.Contain("ID 1").And.Contain("ID 2"));
            Assert.That(Directory.GetFiles(options.ImageRoot, "*.png", SearchOption.AllDirectories), Is.Empty);
        }

        [Test]
        public void OccupiedOutputPathCannotShareIdenticalPixelsWithADifferentDocument()
        {
            var first = Source("first"); var second = Source("second"); var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            string path;
            using (var initial = PsdImageExportSession.Prepare(Plan(first, "one"), _ => first, options))
            {
                path = initial.Assets[1].AssetPath;
                initial.Complete();
            }
            var before = new[] { path, path + ".meta", options.ImageRoot + "/.psd-image-index.json" }
                .ToDictionary(value => value, File.ReadAllBytes);
            var error = Assert.Throws<InvalidOperationException>(() =>
                PsdImageExportSession.Prepare(Plan(second, "one"), _ => second, options));
            Assert.That(error.Message, Does.Contain("独立源").And.Contain("禁止覆盖"));
            foreach (var pair in before) Assert.That(File.ReadAllBytes(pair.Key), Is.EqualTo(pair.Value), pair.Key);
            Assert.That(Directory.GetFiles(options.ImageRoot, "*.png", SearchOption.AllDirectories), Has.Length.EqualTo(1));
        }

        [Test]
        public void UnindexedIdenticalOutputRequiresRecoveryOrRenameRatherThanAutomaticAdoption()
        {
            var source = Source("source"); var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            string path;
            using (var initial = PsdImageExportSession.Prepare(Plan(source, "one"), _ => source, options))
            {
                path = initial.Assets[1].AssetPath;
                initial.Complete();
            }
            File.Delete(options.ImageRoot + "/.psd-image-index.json");
            byte[] before = File.ReadAllBytes(path), metadata = File.ReadAllBytes(path + ".meta");
            Assert.Throws<InvalidOperationException>(() =>
                PsdImageExportSession.Prepare(Plan(source, "one"), _ => source, options));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(before));
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(metadata));
            Assert.That(File.Exists(options.ImageRoot + "/.psd-image-index.json"), Is.False);
        }

        [Test]
        public void SamePixelsWithDifferentBordersExplainWhyOneSpriteCannotBeReused()
        {
            var source = Source("source"); var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star", PsdImageNineSliceMode.Manual, new PsdImageBorder(1, 1, 1, 1)),
                new PsdImageNodeSettings("ui_icon_star", PsdImageNineSliceMode.Disabled));
            var error = Assert.Throws<InvalidOperationException>(() =>
                PsdImageExportSession.Prepare(Plan(source, "one", "two"), _ => source, options));
            Assert.That(error.Message, Does.Contain("像素相同").And.Contain("Border").And.Contain("ID 1").And.Contain("ID 2"));
        }
        [Test]
        public void ExistingManagedMatchesCannotBypassAnUnconfirmedSameNameConflict()
        {
            var source = Source("source"); var other = Source("other", 99); var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"), new PsdImageNodeSettings("ui_icon_favorite"));
            string firstPath, secondPath;
            using (var initial = PsdImageExportSession.Prepare(Plan(source, "one", "two"),
                id => id == "1" ? source : other, options))
            {
                firstPath = initial.Assets[1].AssetPath;
                secondPath = initial.Assets[2].AssetPath;
                initial.Complete();
            }
            var before = new[] { firstPath, firstPath + ".meta", secondPath, secondPath + ".meta",
                options.ImageRoot + "/.psd-image-index.json" }.ToDictionary(path => path, File.ReadAllBytes);
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"), new PsdImageNodeSettings("ui_icon_star"));
            Assert.Throws<InvalidOperationException>(() => PsdImageExportSession.Prepare(
                Plan(source, "one", "two"), id => id == "1" ? source : other, options));
            foreach (var pair in before) Assert.That(File.ReadAllBytes(pair.Key), Is.EqualTo(pair.Value), pair.Key);
        }

        [Test] public void DifferentBordersNeverMergeAndActualImageIdsLimitReads()
        {
            var source = Source("source"); var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_bg_first", PsdImageNineSliceMode.Manual, new PsdImageBorder(1, 1, 1, 1)),
                new PsdImageNodeSettings("ui_bg_second", PsdImageNineSliceMode.Disabled));
            using (var session = PsdImageExportSession.Prepare(Plan(source, "one", "two"), _ => source, options))
            {
                Assert.That(session.Assets[1].AssetPath, Is.Not.EqualTo(session.Assets[2].AssetPath));
                Assert.That(session.Assets[1].Sprite.border, Is.EqualTo(new Vector4(1, 1, 1, 1)));
                session.Complete();
            }
            using (var session = PsdImageExportSession.Prepare(Plan(source, "one", "two"), id => id == "1" ? source : throw new Exception("不应读取"), options, new[] { 1 }))
            { Assert.That(session.Assets.Keys, Is.EquivalentTo(new[] { 1 })); session.Complete(); }
        }
        [Test] public void CrossDocumentEqualPixelsRemainIndependentAndRepeatExportsKeepTheirOwnGuid()
        {
            var first = Source("first"); var second = Source("second"); var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            string guid; string original;
            using (var session = PsdImageExportSession.Prepare(Plan(first, "star"), _ => first, options))
            { original = session.Assets[1].AssetPath; guid = AssetDatabase.AssetPathToGUID(original); session.Complete(); }
            using (var session = PsdImageExportSession.Prepare(Plan(first, "star"), _ => first, options))
            { Assert.That(session.Assets[1].AssetPath, Is.EqualTo(original)); session.Complete(); }
            options.DocumentFolder = "second";
            using (var session = PsdImageExportSession.Prepare(Plan(second, "star"), _ => second, options))
            {
                Assert.That(session.Assets[1].AssetPath, Is.EqualTo(options.ImageRoot + "/second/ui_icon_star.png"));
                Assert.That(AssetDatabase.AssetPathToGUID(session.Assets[1].AssetPath), Is.Not.EqualTo(guid));
                session.Complete();
            }
            Assert.That(AssetDatabase.GUIDToAssetPath(guid), Is.EqualTo(original));
            string secondGuid = AssetDatabase.AssetPathToGUID(options.ImageRoot + "/second/ui_icon_star.png");
            using (var repeated = PsdImageExportSession.Prepare(Plan(second, "star"), _ => second, options))
            {
                Assert.That(AssetDatabase.AssetPathToGUID(repeated.Assets[1].AssetPath), Is.EqualTo(secondGuid));
                repeated.Complete();
            }
        }
        [Test] public void ExistingPublicMatchDoesNotReplaceAnUnconfirmedIndependentSource()
        {
            var first = Source("first"); var second = Source("second"); var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            string exclusivePath;
            using (var session = PsdImageExportSession.Prepare(Plan(first, "star"), _ => first, options))
            { exclusivePath = session.Assets[1].AssetPath; session.Complete(); }
            string exclusiveGuid = AssetDatabase.AssetPathToGUID(exclusivePath);
            var publicOptions = Options();
            publicOptions.ImageRoot = _root + "/PublicBuilder";
            publicOptions.NodeSettings = ConfirmedNames("ui_icon_shared");
            string sharedPath;
            using (var session = PsdImageExportSession.Prepare(Plan(first, "one", "two"), _ => first, publicOptions))
            { sharedPath = session.Assets[1].AssetPath; session.Complete(); }
            byte[] sharedMeta = File.ReadAllBytes(sharedPath + ".meta");
            options.DocumentFolder = "second";
            using (var session = PsdImageExportSession.Prepare(Plan(second, "star"), _ => second, options))
            {
                Assert.That(session.Assets[1].AssetPath, Is.EqualTo(options.ImageRoot + "/second/ui_icon_star.png"));
                Assert.That(session.Assets[1].AssetPath, Is.Not.EqualTo(sharedPath));
                session.Complete();
            }
            Assert.That(AssetDatabase.GUIDToAssetPath(exclusiveGuid), Is.EqualTo(exclusivePath));
            Assert.That(File.ReadAllBytes(sharedPath + ".meta"), Is.EqualTo(sharedMeta));
            Assert.That(Directory.GetFiles(options.CommonRoot, "*.png"), Has.Length.EqualTo(1));
        }
        [Test] public void FailureAfterConfirmedGroupPromotionRestoresExclusiveGuidAndCommittedIndex()
        {
            var first = Source("first"); var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            string original;
            using (var session = PsdImageExportSession.Prepare(Plan(first, "star"), _ => first, options))
            { original = session.Assets[1].AssetPath; session.Complete(); }
            string guid = AssetDatabase.AssetPathToGUID(original);
            byte[] index = File.ReadAllBytes(options.ImageRoot + "/.psd-image-index.json");
            options.NodeSettings = ConfirmedNames();
            PsdImageExportFaults.Inject = (boundary, _) =>
            { if (boundary == "图片已移动") throw new IOException("移动后故障"); };
            Assert.Throws<IOException>(() => PsdImageExportSession.Prepare(Plan(first, "one", "two"), _ => first, options));
            Assert.That(AssetDatabase.GUIDToAssetPath(guid), Is.EqualTo(original));
            Assert.That(File.ReadAllBytes(options.ImageRoot + "/.psd-image-index.json"), Is.EqualTo(index));
        }
        [Test] public void UncommittedPromotionCannotBeAdoptedByContentAloneAndCanBeRecovered()
        {
            var first = Source("first"); var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            string original;
            using (var initial = PsdImageExportSession.Prepare(Plan(first, "star"), _ => first, options))
            { original = initial.Assets[1].AssetPath; initial.Complete(); }
            string guid = AssetDatabase.AssetPathToGUID(original);
            options.NodeSettings = ConfirmedNames();
            string promoted; byte[] bytes;
            using (var interrupted = PsdImageExportSession.Prepare(Plan(first, "one", "two"), _ => first, options))
            {
                promoted = interrupted.Assets[1].AssetPath;
                Assert.That(promoted, Is.EqualTo(options.CommonRoot + "/ui_icon_star.png"));
                bytes = File.ReadAllBytes(promoted);
                // 模拟移动成功但未提交索引的崩溃日志，保留产物供后续事务接纳。
                File.AppendAllText(promoted, "阻止自动清理");
            }
            File.WriteAllBytes(promoted, bytes);
            var pending = PsdImageRecovery.ListPending().Single(item => item.AssetPaths.Contains(promoted));
            byte[] index = File.ReadAllBytes(options.ImageRoot + "/.psd-image-index.json");
            byte[] meta = File.ReadAllBytes(promoted + ".meta");
            Assert.Throws<InvalidOperationException>(() =>
                PsdImageExportSession.Prepare(Plan(first, "one", "two"), _ => first, options));
            Assert.That(File.ReadAllBytes(promoted), Is.EqualTo(bytes));
            Assert.That(File.ReadAllBytes(promoted + ".meta"), Is.EqualTo(meta));
            Assert.That(File.ReadAllBytes(options.ImageRoot + "/.psd-image-index.json"), Is.EqualTo(index));
            Assert.That(PsdImageRecovery.TryRollback(pending.Id, out _), Is.True);
            Assert.That(AssetDatabase.GUIDToAssetPath(guid), Is.EqualTo(original));
            Assert.That(File.ReadAllBytes(original), Is.EqualTo(bytes));
        }
        [TestCase(false)]
        [TestCase(true)]
        public void UnapprovedPendingPublicPngIsNotScannedOrAdoptedAndRecoveryRemainsIndependent(bool movePending)
        {
            var source = Source("source"); var other = Source("other", 99);
            var firstOptions = Options(); firstOptions.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            var secondOptions = Options();
            secondOptions.ImageRoot = _root + "/SecondImages"; secondOptions.CommonRoot = _root + "/SecondCommon";
            secondOptions.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_favorite"));
            string committed;
            using (var initial = PsdImageExportSession.Prepare(Plan(other, "one"), _ => other, secondOptions))
            { committed = initial.Assets[1].AssetPath; initial.Complete(); }
            byte[] committedBytes = File.ReadAllBytes(committed); byte[] committedMeta = File.ReadAllBytes(committed + ".meta");
            string committedGuid = AssetDatabase.AssetPathToGUID(committed);
            byte[] index = File.ReadAllBytes(secondOptions.ImageRoot + "/.psd-image-index.json");
            string pendingPath; byte[] pendingBytes;
            using (var interrupted = PsdImageExportSession.Prepare(Plan(source, "one"), _ => source, firstOptions))
            {
                pendingPath = interrupted.Assets[1].AssetPath; pendingBytes = File.ReadAllBytes(pendingPath);
                // 留下可恢复但尚未提交的真实 PNG，不能由另一份索引借只读搜索接纳。
                File.AppendAllText(pendingPath, "阻止自动清理");
            }
            File.WriteAllBytes(pendingPath, pendingBytes);
            var pending = PsdImageRecovery.ListPending().Single(item => item.AssetPaths.Contains(pendingPath));
            if (movePending)
            {
                string movedPath = firstOptions.ImageRoot + "/moved.png";
                Assert.That(AssetDatabase.MoveAsset(pendingPath, movedPath), Is.Empty);
                pendingPath = movedPath;
            }
            secondOptions.ReadOnlyCommonRoots = new[] { firstOptions.ImageRoot };
            secondOptions.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            using (var independent = PsdImageExportSession.Prepare(Plan(source, "one"), _ => source, secondOptions))
                Assert.That(independent.Assets[1].AssetPath, Is.Not.EqualTo(pendingPath));
            Assert.That(File.Exists(pendingPath), Is.True);
            Assert.That(PsdImageRecovery.ListPending().Any(item => item.Id == pending.Id), Is.True);
            Assert.That(PsdImageRecovery.TryRollback(pending.Id, out _), Is.True);
            Assert.That(File.Exists(pendingPath), Is.EqualTo(movePending), "外部移动的产物必须保留，原路径产物仍应正常回滚。");
            Assert.That(AssetDatabase.GUIDToAssetPath(committedGuid), Is.EqualTo(committed));
            Assert.That(File.ReadAllBytes(committed), Is.EqualTo(committedBytes));
            Assert.That(File.ReadAllBytes(committed + ".meta"), Is.EqualTo(committedMeta));
            Assert.That(File.ReadAllBytes(secondOptions.ImageRoot + "/.psd-image-index.json"), Is.EqualTo(index));
        }

        [Test] public void ForeignIndexCommittedPngIsNotSharedWithoutAnExplicitSourceIdentity()
        {
            var source = Source("source"); var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            string committed;
            using (var initial = PsdImageExportSession.Prepare(Plan(source, "one"), _ => source, options))
            {
                committed = initial.Assets[1].AssetPath;
                PsdImageExportFaults.Inject = (boundary, _) =>
                { if (boundary == "索引已提交") throw new IOException("保留已提交日志"); };
                initial.Complete();
            }
            PsdImageExportFaults.Inject = null;
            var pending = PsdImageRecovery.ListPending().Single(item => item.AssetPaths.Contains(committed));
            var secondOptions = Options();
            secondOptions.ImageRoot = _root + "/SecondImages"; secondOptions.CommonRoot = _root + "/SecondCommon";
            secondOptions.ReadOnlyCommonRoots = new[] { options.ImageRoot };
            secondOptions.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_favorite"));
            using (var adopter = PsdImageExportSession.Prepare(Plan(source, "one"), _ => source, secondOptions))
            {
                Assert.That(adopter.Assets[1].AssetPath, Is.Not.EqualTo(committed));
                Assert.That(adopter.Assets[1].AssetPath, Is.EqualTo(secondOptions.ImageRoot + "/document/ui_icon_favorite.png"));
                adopter.Complete();
            }
            Assert.That(PsdImageRecovery.ListPending().Any(item => item.Id == pending.Id), Is.True,
                "只读复用检查不能擅自清除其他索引的恢复日志。");
            Assert.That(PsdImageRecovery.TryRollback(pending.Id, out _), Is.True);
            Assert.That(File.Exists(committed), Is.True);
        }
        [Test] public void ExternallyChangedCommonAssetIsPreservedAndIndependentOutputDoesNotReuseIt()
        {
            var source = Source("source"); var options = Options(); options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            using (var session = PsdImageExportSession.Prepare(Plan(source, "star", "star"), _ => source,
                new PsdImageExportOptions { ImageRoot = options.ImageRoot, CommonRoot = options.CommonRoot, DocumentFolder = "document",
                    NodeSettings = ConfirmedNames() })) session.Complete();
            string common = options.CommonRoot + "/ui_icon_star.png"; byte[] meta = File.ReadAllBytes(common + ".meta");
            var other = Source("other", 99); File.WriteAllBytes(common, File.ReadAllBytes(AssetDatabase.GetAssetPath(other)));
            AssetDatabase.ImportAsset(common, ImportAssetOptions.ForceSynchronousImport);
            byte[] changed = File.ReadAllBytes(common);
            using (var session = PsdImageExportSession.Prepare(Plan(source, "star"), _ => source, options))
            {
                Assert.That(session.Assets[1].AssetPath, Is.Not.EqualTo(common));
                session.Complete();
            }
            Assert.That(File.ReadAllBytes(common), Is.EqualTo(changed));
            Assert.That(File.ReadAllBytes(common + ".meta"), Is.EqualTo(meta));
        }
        [Test] public void SwizzledCommonSpriteIsNeverReusedOrReconfigured()
        {
            var source = Source("source"); var options = Options();
            options.NodeSettings = ConfirmedNames();
            string common;
            using (var initial = PsdImageExportSession.Prepare(Plan(source, "one", "two"), _ => source, options))
            {
                common = initial.Assets[1].AssetPath;
                var created = (TextureImporter)AssetImporter.GetAtPath(common);
                Assert.That(created.swizzleR, Is.EqualTo(TextureImporterSwizzle.R));
                Assert.That(created.swizzleG, Is.EqualTo(TextureImporterSwizzle.G));
                Assert.That(created.swizzleB, Is.EqualTo(TextureImporterSwizzle.B));
                Assert.That(created.swizzleA, Is.EqualTo(TextureImporterSwizzle.A));
                initial.Complete();
            }
            var importer = (TextureImporter)AssetImporter.GetAtPath(common);
            importer.swizzleR = TextureImporterSwizzle.G;
            importer.SaveAndReimport();
            byte[] bytes = File.ReadAllBytes(common); byte[] meta = File.ReadAllBytes(common + ".meta");
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_favorite"));
            using (var session = PsdImageExportSession.Prepare(Plan(source, "one"), _ => source, options))
            {
                Assert.That(session.Assets[1].AssetPath, Is.Not.EqualTo(common));
                session.Complete();
            }
            Assert.That(File.ReadAllBytes(common), Is.EqualTo(bytes));
            Assert.That(File.ReadAllBytes(common + ".meta"), Is.EqualTo(meta));
            Assert.That(((TextureImporter)AssetImporter.GetAtPath(common)).swizzleR, Is.EqualTo(TextureImporterSwizzle.G));
        }
        [TestCase("内容")]
        [TestCase("移动")]
        [TestCase("切片")]
        public void EveryReadPngIsFrozenUntilCommitAndExternalChangesSurviveRollback(string change)
        {
            var first = Source("first"); var second = Source("second", 99); var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"), new PsdImageNodeSettings("ui_icon_favorite"));
            string secondPath = AssetDatabase.GetAssetPath(second);
            string secondGuid = AssetDatabase.AssetPathToGUID(secondPath);
            string changedPath = secondPath;
            string[] outputs; byte[] changedBytes; byte[] changedMeta;
            using (var session = PsdImageExportSession.Prepare(Plan(first, "one", "two"), id => id == "1" ? first : second, options))
            {
                outputs = session.Assets.Values.Select(asset => asset.AssetPath).ToArray();
                if (change == "内容") File.AppendAllText(secondPath, "第二份源文件在准备后变化");
                else if (change == "移动")
                {
                    changedPath = _root + "/moved.png";
                    Assert.That(AssetDatabase.MoveAsset(secondPath, changedPath), Is.Empty);
                }
                else
                {
                    var importer = (TextureImporter)AssetImporter.GetAtPath(secondPath);
                    importer.spriteImportMode = SpriteImportMode.Multiple;
                    importer.SaveAndReimport();
                }
                changedBytes = File.ReadAllBytes(changedPath); changedMeta = File.ReadAllBytes(changedPath + ".meta");
                Assert.Throws<InvalidOperationException>(() => session.Complete());
            }
            Assert.That(outputs.All(path => !File.Exists(path)), Is.True);
            Assert.That(File.Exists(options.ImageRoot + "/.psd-image-index.json"), Is.False);
            Assert.That(AssetDatabase.GUIDToAssetPath(secondGuid), Is.EqualTo(changedPath));
            Assert.That(File.ReadAllBytes(changedPath), Is.EqualTo(changedBytes));
            Assert.That(File.ReadAllBytes(changedPath + ".meta"), Is.EqualTo(changedMeta));
        }
        [Test] public void CancellationRollsBackNewAssets()
        {
            var source = Source("source"); var options = Options(); options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            Assert.Throws<OperationCanceledException>(() => PsdImageExportSession.Prepare(Plan(source, "star"), _ => source, options, cancel: (_, progress) => progress > 0));
            Assert.That(Directory.Exists(options.ImageRoot) ? Directory.GetFiles(options.ImageRoot, "*.png", SearchOption.AllDirectories).Length : 0, Is.Zero);
        }
        [Test] public void UnknownProfessionalNameStopsBeforeCreatingAnOutput()
        {
            var source = Source("source");
            var error = Assert.Throws<InvalidOperationException>(() =>
                PsdImageExportSession.Prepare(Plan(source, "图层 1"), _ => source, Options()));
            Assert.That(error.Message, Does.Contain("待命名"));
            Assert.That(Directory.Exists(Options().ImageRoot) ?
                Directory.GetFiles(Options().ImageRoot, "*.png", SearchOption.AllDirectories).Length : 0, Is.Zero);
        }
        [Test] public void IdenticalContentPreservesEachIndependentProfessionalNameAndIdempotentResource()
        {
            var source = Source("source"); var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"), new PsdImageNodeSettings("ui_icon_favorite"));
            var plan = Plan(source, "one", "two");
            string firstName = options.NodeSettings.Get(1).ResourceName;
            string secondName = options.NodeSettings.Get(2).ResourceName;
            string firstPath, secondPath;
            using (var session = PsdImageExportSession.Prepare(plan, _ => source, options))
            {
                Assert.That(session.Assets[1].ResourceName, Is.EqualTo(firstName));
                Assert.That(session.Assets[2].ResourceName, Is.EqualTo(secondName));
                firstPath = session.Assets[1].AssetPath;
                secondPath = session.Assets[2].AssetPath;
                Assert.That(secondPath, Is.Not.EqualTo(firstPath));
                session.Complete();
            }
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_favorite"), new PsdImageNodeSettings("ui_icon_rating"));
            using (var session = PsdImageExportSession.Prepare(plan, _ => source, options))
            {
                Assert.That(session.Assets[1].ResourceName, Is.EqualTo(firstName));
                Assert.That(session.Assets[2].ResourceName, Is.EqualTo(secondName));
                Assert.That(session.Assets[1].AssetPath, Is.EqualTo(firstPath));
                Assert.That(session.Assets[2].AssetPath, Is.EqualTo(secondPath));
                session.Complete();
            }
        }
        [Test] public void UnapprovedReadOnlyMatchIsNotScannedOrSharedAndItsImporterIsPreserved()
        {
            var source = Source("source"); var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            string existing;
            using (var session = PsdImageExportSession.Prepare(Plan(source, "one"), _ => source, options))
            { existing = session.Assets[1].AssetPath; session.Complete(); }
            byte[] metadata = File.ReadAllBytes(existing + ".meta");
            var second = Options(); second.ImageRoot = _root + "/SecondImages";
            second.CommonRoot = _root + "/SecondCommon"; second.ReadOnlyCommonRoots = new[] { options.ImageRoot };
            second.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_favorite"));
            using (var held = new FileStream(existing, FileMode.Open, FileAccess.Read, FileShare.None))
            using (var session = PsdImageExportSession.Prepare(Plan(source, "one"), _ => source, second))
            {
                Assert.That(session.Assets[1].AssetPath, Is.Not.EqualTo(existing));
                session.Complete();
            }
            Assert.That(File.ReadAllBytes(existing + ".meta"), Is.EqualTo(metadata));
            Assert.That(Directory.GetFiles(second.ImageRoot, "*.png", SearchOption.AllDirectories), Has.Length.EqualTo(1));
        }
        [Test] public void IncompatibleSearchSpriteIsSkippedRatherThanReconfigured()
        {
            var source = Source("source"); var options = Options();
            options.ReadOnlyCommonRoots = new[] { _root };
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            var importer = (TextureImporter)AssetImporter.GetAtPath(AssetDatabase.GetAssetPath(source));
            importer.spritePixelsPerUnit = 123; importer.SaveAndReimport();
            byte[] metadata = File.ReadAllBytes(AssetDatabase.GetAssetPath(source) + ".meta");
            using (var session = PsdImageExportSession.Prepare(Plan(source, "one"), _ => source, options))
            {
                Assert.That(session.Assets[1].AssetPath, Is.Not.EqualTo(AssetDatabase.GetAssetPath(source)));
                Assert.That(session.Assets[1].Sprite.pixelsPerUnit, Is.EqualTo(100));
                session.Complete();
            }
            Assert.That(File.ReadAllBytes(AssetDatabase.GetAssetPath(source) + ".meta"), Is.EqualTo(metadata));
        }
        [Test] public void ExternallyChangedManagedExclusiveIsNeverPromotedOrOverwritten()
        {
            var first = Source("first"); var second = Source("second"); var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            string existing;
            using (var session = PsdImageExportSession.Prepare(Plan(first, "one"), _ => first, options))
            { existing = session.Assets[1].AssetPath; session.Complete(); }
            var importer = (TextureImporter)AssetImporter.GetAtPath(existing);
            importer.spritePixelsPerUnit = 123; importer.SaveAndReimport();
            byte[] metadata = File.ReadAllBytes(existing + ".meta");
            string guid = AssetDatabase.AssetPathToGUID(existing);
            options.DocumentFolder = "second";
            using (var session = PsdImageExportSession.Prepare(Plan(second, "one"), _ => second, options))
            { Assert.That(session.Assets[1].AssetPath, Is.Not.EqualTo(existing)); session.Complete(); }
            Assert.That(AssetDatabase.GUIDToAssetPath(guid), Is.EqualTo(existing));
            Assert.That(File.ReadAllBytes(existing + ".meta"), Is.EqualTo(metadata));
        }
        [Test] public void ChangedSelectedCommonIsRejectedAtCommitWithoutRollingBackTheCommonAsset()
        {
            var source = Source("source"); var options = Options();
            options.NodeSettings = ConfirmedNames();
            string common;
            using (var initial = PsdImageExportSession.Prepare(Plan(source, "one", "two"), _ => source, options))
            { common = initial.Assets[1].AssetPath; initial.Complete(); }
            byte[] index = File.ReadAllBytes(options.ImageRoot + "/.psd-image-index.json");
            byte[] changed;
            using (var session = PsdImageExportSession.Prepare(Plan(source, "one"), _ => source, options))
            {
                var importer = (TextureImporter)AssetImporter.GetAtPath(common);
                importer.spritePixelsPerUnit = 123; importer.SaveAndReimport();
                changed = File.ReadAllBytes(common + ".meta");
                Assert.Throws<InvalidOperationException>(() => session.Complete());
            }
            Assert.That(File.ReadAllBytes(common + ".meta"), Is.EqualTo(changed));
            Assert.That(File.ReadAllBytes(options.ImageRoot + "/.psd-image-index.json"), Is.EqualTo(index));
        }
        [Test] public void OversizedLayerStopsBeforeResolvingOrWritingOutputImages()
        {
            var source = Source("source"); var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_bg_large"));
            var plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(
                AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(source)), 8192, 8192,
                new[] { new PsdNode(1, null, "Large", false, true, true, false, "one", new PixelRect(0, 0, 8192, 8192), 0) }),
                new PsdVisibilityState());
            var error = Assert.Throws<InvalidOperationException>(() => PsdImageExportSession.Prepare(plan,
                _ => throw new Exception("超预算图层不能进入解码"), options));
            Assert.That(error.Message, Does.Contain("预算"));
            Assert.That(Directory.Exists(options.ImageRoot), Is.False);
        }
        [Test] public void UnapprovedPublicDirectoriesAreNotScannedButWritePathsStillRejectReparsePoints()
        {
            if (Application.platform != RuntimePlatform.WindowsEditor) Assert.Ignore("此真实磁盘边界用例需要 Windows。");
            var source = Source("source");
            string search = _root + "/Search";
            AssetDatabase.CreateFolder(_root, "Search");
            string outside = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Library", "ImageLibraryOutside_" + Guid.NewGuid().ToString("N"));
            string link = Path.Combine(Path.GetFullPath(search), "Linked");
            Directory.CreateDirectory(outside);
            try
            {
                if (!CreateDirectoryLink(link, outside, 3))
                    Assert.Ignore("当前账户无创建目录符号链接权限：" + Marshal.GetLastWin32Error());
                var options = Options(); options.ReadOnlyCommonRoots = new[] { search };
                options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
                using (var independent = PsdImageExportSession.Prepare(Plan(source, "one"), _ => source, options))
                {
                    Assert.That(independent.Assets[1].AssetPath, Is.EqualTo(options.ImageRoot + "/document/ui_icon_star.png"));
                    independent.Complete();
                }
                Assert.That(Directory.GetFileSystemEntries(outside), Is.Empty);
                options.ImageRoot = search + "/Linked/Images";
                var error = Assert.Throws<InvalidOperationException>(() =>
                    PsdImageExportSession.Prepare(Plan(source, "one"), _ => source, options));
                Assert.That(error.Message, Does.Contain("重解析"));
                Assert.That(Directory.GetFileSystemEntries(outside), Is.Empty);
            }
            finally
            {
                if (Directory.Exists(link)) Directory.Delete(link);
                Directory.Delete(outside, true);
            }
        }
        [Test] public void EmptyActualImageSelectionNeverResolvesOrWritesImages()
        {
            var source = Source("source");
            using (var session = PsdImageExportSession.Prepare(Plan(source, "图层 1"),
                _ => throw new Exception("不应读取未导出的图片"), Options(), Array.Empty<int>()))
            { Assert.That(session.Assets, Is.Empty); session.Complete(); }
            Assert.That(Directory.Exists(Options().ImageRoot) ?
                Directory.GetFiles(Options().ImageRoot, "*.png", SearchOption.AllDirectories).Length : 0, Is.Zero);
        }
        [Test] public void EmptyDocumentFolderUsesDefaultViewRootName()
        {
            var source = Source("source"); var options = Options(); options.DocumentFolder = "";
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_star"));
            using (var session = PsdImageExportSession.Prepare(Plan(source, "star"), _ => source, options))
            {
                Assert.That(session.Assets[1].AssetPath, Is.EqualTo(options.ImageRoot + "/UIRoot/ui_icon_star.png"));
                session.Complete();
            }
        }
        private PsdImageReuseCandidate ChooseAsset(PsdPrefabPlan plan, Sprite input, PsdImageExportOptions options,
            string expectedPath, bool saveChoice = true)
        {
            using var analysis = PsdImageReuseAnalysisSession.Analyze(plan, options, _ => input);
            var candidate = analysis.GetCandidates(1).Single(value => value.SourcePath == expectedPath);
            Assert.That(candidate.Similarity.SuggestReuse, Is.True);
            if (saveChoice)
            {
                var draft = new PsdImageReviewDraft();
                draft.Bind(analysis.ReviewPlan, options, analysis.GetCandidates(1));
                Assert.That(draft.SetSpecial(candidate), Is.True);
                analysis.Revalidate(options);
                options.NodeSettings = draft.Confirm(options);
            }
            return candidate;
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ReviewedForeignImageCanMoveWithoutBreakingTheOriginalPrefabOrReexport(bool promote)
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var optionsA = Options();
            optionsA.DocumentFolder = "screen_a";
            optionsA.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_shared"));
            var planA = Plan(first, "ScreenA");
            var prefabA = PsdPrefabExporter.Export(planA, _root + "/ScreenA.prefab", _ => first, optionsA);
            var original = AssetDatabase.LoadAssetAtPath<GameObject>(prefabA.AssetPath)
                .GetComponentInChildren<UnityEngine.UI.Image>(true).sprite;
            string oldPath = AssetDatabase.GetAssetPath(original);
            Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(original, out string guid, out long fileId), Is.True);
            byte[] png = File.ReadAllBytes(oldPath);
            byte[] prefabBytes = File.ReadAllBytes(prefabA.AssetPath);

            var optionsB = Options();
            optionsB.DocumentFolder = "screen_b";
            optionsB.PromoteManagedResources = promote;
            optionsB.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_other_name"));
            var planB = Plan(second, "ScreenB");
            var choice = ChooseAsset(planB, second, optionsB, oldPath);
            Assert.That(choice.Similarity.PerceptualMeanAbsoluteError, Is.GreaterThan(0));
            var finalPath = promote ? optionsA.CommonRoot + "/ui_icon_shared.png" : oldPath;
            Assert.That(choice.PromotionPath, Is.EqualTo(promote ? finalPath : ""));
            Assert.That(AssetDatabase.GUIDToAssetPath(guid), Is.EqualTo(oldPath), "仅审核或保存选择不允许移动");

            var prefabB = PsdPrefabExporter.Export(planB, _root + "/ScreenB.prefab", _ => second, optionsB);
            foreach (string prefabPath in new[] { prefabA.AssetPath, prefabB.AssetPath })
            {
                var sprite = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath)
                    .GetComponentInChildren<UnityEngine.UI.Image>(true).sprite;
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string actualGuid, out long actualId), Is.True);
                Assert.That(actualGuid, Is.EqualTo(guid));
                Assert.That(actualId, Is.EqualTo(fileId));
                Assert.That(AssetDatabase.GetAssetPath(sprite), Is.EqualTo(finalPath));
            }
            Assert.That(File.ReadAllBytes(finalPath), Is.EqualTo(png));
            Assert.That(File.ReadAllBytes(prefabA.AssetPath), Is.EqualTo(prefabBytes));
            using (var repeat = PsdImageExportSession.Prepare(planA, _ => first, optionsA))
            {
                Assert.That(repeat.Assets[1].AssetPath, Is.EqualTo(finalPath));
                repeat.Complete();
            }
            using (var repeat = PsdImageExportSession.Prepare(planB, _ => second, optionsB))
            {
                Assert.That(repeat.Assets[1].AssetPath, Is.EqualTo(finalPath), "自有移动不能使 B 已确认的引用失效");
                repeat.Complete();
            }
            Assert.That(Directory.GetFiles(_root, "ui_icon*.png", SearchOption.AllDirectories)
                .Select(path => path.Replace('\\', '/')), Is.EquivalentTo(new[] { finalPath }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ForeignPromotionConflictOrFailureLeavesPriorAssetAndIndexIntact(bool conflict)
        {
            var first = Source("first");
            var second = Source("second", 48);
            var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_shared"));
            string originalPath;
            using (var a = PsdImageExportSession.Prepare(Plan(first, "First"), _ => first, options))
            {
                originalPath = a.Assets[1].AssetPath;
                a.Complete();
            }
            string guid = AssetDatabase.AssetPathToGUID(originalPath);
            string index = options.ImageRoot + "/.psd-image-index.json";
            byte[] beforeIndex = File.ReadAllBytes(index);
            var planB = Plan(second, "Other");
            options.DocumentFolder = "screen_b";
            var choice = ChooseAsset(planB, second, options, originalPath);
            if (conflict)
            {
                AssetDatabase.CreateFolder(_root, "Common");
                Assert.That(AssetDatabase.CopyAsset(AssetDatabase.GetAssetPath(second), choice.PromotionPath), Is.True);
            }
            else PsdImageExportFaults.Inject = (boundary, _) =>
            {
                if (boundary == "索引原子替换前") throw new IOException("模拟资产移动后提交失败");
            };
            try
            {
                Assert.Catch<Exception>(() =>
                {
                    using var b = PsdImageExportSession.Prepare(planB, _ => second, options);
                    b.Complete();
                });
            }
            finally { PsdImageExportFaults.Inject = null; }
            Assert.That(AssetDatabase.GUIDToAssetPath(guid), Is.EqualTo(originalPath));
            Assert.That(File.ReadAllBytes(index), Is.EqualTo(beforeIndex));
            Assert.That(File.Exists(choice.PromotionPath), Is.EqualTo(conflict));
            Assert.That(Directory.Exists(options.ImageRoot + "/screen_b"), Is.False);
        }

        [Test]
        public void ManuallyPlacedCommonPngCanBeRecommendedAndReusedDespiteDifferentPixels()
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_candidate"));
            string template;
            using (var fixture = PsdImageExportSession.Prepare(Plan(first, "Fixture"), _ => first, options))
            {
                template = fixture.Assets[1].AssetPath;
                fixture.Complete();
            }
            AssetDatabase.CreateFolder(_root, "Common");
            string manual = options.CommonRoot + "/artist_provided.png";
            Assert.That(AssetDatabase.CopyAsset(template, manual), Is.True);
            Assert.That(AssetDatabase.DeleteAsset(template), Is.True);
            byte[] before = File.ReadAllBytes(manual + ".meta");
            var plan = Plan(second, "Target");
            var choice = ChooseAsset(plan, second, options, manual);
            Assert.That(choice.Similarity.PerceptualMeanAbsoluteError, Is.GreaterThan(0));
            Assert.That(choice.PromotionPath, Is.Empty);
            using (var session = PsdImageExportSession.Prepare(plan, _ => second, options))
            {
                Assert.That(session.Assets[1].AssetPath, Is.EqualTo(manual));
                session.Complete();
            }
            Assert.That(File.ReadAllBytes(manual + ".meta"), Is.EqualTo(before));
            Assert.That(File.Exists(template), Is.False);
        }

        [Test]
        public void ChangedPublicSourceInvalidatesConfirmationInsteadOfWritingANewAsset()
        {
            var original = Source("original");
            var target = Source("target");
            var options = Options();
            options.NodeSettings = Names(new PsdImageNodeSettings("ui_icon_shared"));
            string generated;
            using (var seed = PsdImageExportSession.Prepare(Plan(original, "Owner"), _ => original, options))
            {
                generated = seed.Assets[1].AssetPath;
                seed.Complete();
            }
            AssetDatabase.CreateFolder(_root, "Common");
            string common = options.CommonRoot + "/edited.png";
            Assert.That(AssetDatabase.CopyAsset(generated, common), Is.True);
            options.DocumentFolder = "target_document";
            var plan = Plan(target, "Target");
            ChooseAsset(plan, target, options, common);
            byte[] changed = File.ReadAllBytes(AssetDatabase.GetAssetPath(Source("changed", 50)));
            File.WriteAllBytes(common, changed);
            AssetDatabase.ImportAsset(common, ImportAssetOptions.ForceSynchronousImport);
            using (var reread = PsdImageReuseAnalysisSession.Analyze(plan, options, _ => target))
            {
                var draft = new PsdImageReviewDraft();
                draft.Bind(reread.ReviewPlan, options, reread.GetCandidates(1));
                Assert.That(draft.IsBlocked(1), Is.True);
                Assert.That(draft.ClearSpecial(1), Is.True);
                Assert.That(draft.Confirm(options).Get(1).VisualReuse, Is.Null);
            }
            Assert.Throws<InvalidOperationException>(() => PsdImageExportSession.Prepare(plan, _ => target, options));
            Assert.That(File.ReadAllBytes(common), Is.EqualTo(changed));
            Assert.That(Directory.Exists(options.ImageRoot + "/target_document"), Is.False);
        }

        [Test]
        public void RealBackpackButtonsExportAsTwoCommonSpritesAfterExplicitBorderUpgrade()
        {
            const int giveUp = 3789, revive = 3793, unlock = 3822;
            var ids = new[] { giveUp, revive, unlock };
            string psd = _root + "/backpack.psd";
            Assert.That(AssetDatabase.CopyAsset("Assets/Psd/战斗-背包1.psd", psd), Is.True);
            var reader = new UnityPsdDocumentSource();
            string documentGuid = AssetDatabase.AssetPathToGUID(psd);
            var loaded = reader.Load(documentGuid);
            Assert.That(loaded.Document, Is.Not.Null, loaded.Diagnostic);
            var doc = loaded.Document;
            var plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(documentGuid, doc.Width, doc.Height, ids.Select(id =>
            {
                var layer = doc.Find(id);
                return new PsdNode(id, null, "Button" + id, false, true, true, false, layer.SpriteId,
                    layer.Bounds, layer.Order, PsdLayerKind.NonText);
            })), new PsdVisibilityState());
            var options = Options();
            options.DocumentFolder = "backpack";
            options.NodeSettings = new PsdImageExportState(ids.ToDictionary(id => id,
                id => new PsdImageNodeSettings("ui_bg_button_" + id)));
            var redOwner = SeedButtonCommon("ui_btn_evacuate");
            SeedButtonCommon("ui_btn_challenge");
            string red = options.CommonRoot + "/ui_btn_evacuate.png", blue = options.CommonRoot + "/ui_btn_challenge.png";
            byte[] redBytes = File.ReadAllBytes(red);
            var savedRed = AssetDatabase.LoadAssetAtPath<Sprite>(red);
            Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(savedRed, out string guid, out long localId), Is.True);
            PsdImageVisualReuse upgrade;
            using (var before = PsdImageReuseAnalysisSession.Analyze(plan, options, reader.Resolve))
            {
                Assert.That(before.GetCandidates(giveUp).Single(value => value.SourcePath == blue)
                    .Similarity.PerceptualMeanAbsoluteError, Is.Zero);
                Assert.That(before.GetCandidates(revive).Single(value => value.SourcePath == red)
                    .Similarity.PerceptualMeanAbsoluteError, Is.Zero);
                var candidate = before.GetCandidates(unlock).Single(value => value.SourcePath == red);
                Assert.That(candidate.RequiresBorderUpgrade, Is.True);
                Assert.That(candidate.Similarity.SuggestReuse, Is.True);
                var preview = before.ReadCandidatePreview(candidate);
                Assert.That(preview.Replacement.Width, Is.EqualTo(531));
                Assert.That(preview.Replacement.Height, Is.EqualTo(121));
                upgrade = candidate.Reuse;
                var local = before.GetCandidates(unlock).Single(value => !value.Reuse.IsAsset && value.Reuse.SourceId == revive);
                var subsetOptions = options.Snapshot();
                subsetOptions.NodeSettings = new PsdImageExportState(options.NodeSettings.Nodes.ToDictionary(pair => pair.Key,
                    pair => pair.Key == unlock ? new PsdImageNodeSettings(pair.Value.ResourceName, visualReuse: local.Reuse) : pair.Value));
                using var subset = PsdImageReuseAnalysisSession.Analyze(plan, subsetOptions, reader.Resolve, new[] { revive });
                var draft = new PsdImageReviewDraft();
                draft.Bind(subset.ReviewPlan, subsetOptions, subset.ReviewPlan.Images.Keys.SelectMany(subset.GetCandidates));
                Assert.That(subset.ReviewPlan.TargetIds, Is.EqualTo(new[] { revive }));
                Assert.That(draft.IsBlocked(unlock), Is.False, "范围外仍在闭包内的消费者必须验证已有关系");
                Assert.That(draft.SpecialOf(unlock), Is.EqualTo(local.Reuse));
            }
            string indexPath = options.ImageRoot + "/.psd-image-index.json";
            byte[] oldMeta = File.ReadAllBytes(red + ".meta"), oldIndex = File.ReadAllBytes(indexPath);
            PsdImageExportFaults.Inject = (boundary, _) =>
            {
                if (boundary == "公共 Border 已写入待记账") throw new IOException("模拟写盘后记账前中断");
            };
            try { Assert.Throws<IOException>(() => PsdImageExportSession.EnableCommonBorder(options, upgrade)); }
            finally { PsdImageExportFaults.Inject = null; }
            Assert.That(File.ReadAllBytes(red), Is.EqualTo(redBytes));
            Assert.That(File.ReadAllBytes(red + ".meta"), Is.EqualTo(oldMeta));
            Assert.That(File.ReadAllBytes(indexPath), Is.EqualTo(oldIndex));
            Assert.That(PsdImageRecovery.ListPending().Any(item => item.AssetPaths.Contains(red)), Is.False);
            PsdImageExportSession.EnableCommonBorder(options, upgrade);
            Assert.That(File.ReadAllBytes(red), Is.EqualTo(redBytes));
            Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(AssetDatabase.LoadAssetAtPath<Sprite>(red),
                out string movedGuid, out long movedFileId), Is.True);
            Assert.That((movedGuid, movedFileId), Is.EqualTo((guid, localId)));
            using (var owner = PsdImageExportSession.Prepare(redOwner.Plan, _ => redOwner.Sprite, redOwner.Options))
            {
                Assert.That(owner.Assets[1].AssetPath, Is.EqualTo(red));
                Assert.That(owner.Assets[1].IsSliced, Is.False, "旧普通图消费方式不改变");
                owner.Complete();
            }
            using (var after = PsdImageReuseAnalysisSession.Analyze(plan, options, reader.Resolve))
            {
                var draft = new PsdImageReviewDraft();
                draft.Bind(after.ReviewPlan, options, ids.SelectMany(after.GetCandidates));
                foreach (int id in ids)
                {
                    var candidate = after.GetCandidates(id).Single(value => value.SourcePath == (id == giveUp ? blue : red));
                    Assert.That(candidate.RequiresBorderUpgrade, Is.False);
                    Assert.That(draft.SetSpecial(candidate), Is.True);
                }
                options.NodeSettings = draft.Confirm(options);
            }
            string configPath = PsdImageSettingsRepository.GetConfigPath(documentGuid);
            try
            {
                using (var repo = new PsdImageSettingsRepository()) repo.Save(documentGuid, options.NodeSettings);
                AssetDatabase.ImportAsset(configPath, ImportAssetOptions.ForceSynchronousImport);
                using (var reopened = new PsdImageSettingsRepository()) options.NodeSettings = reopened.Load(documentGuid);
                Assert.That(options.NodeSettings.Get(unlock).VisualReuse.IsSlicedReuse, Is.True);
                using var reopenedReview = PsdImageReuseAnalysisSession.Analyze(plan, options, reader.Resolve);
                var reopenedDraft = new PsdImageReviewDraft();
                reopenedDraft.Bind(reopenedReview.ReviewPlan, options, ids.SelectMany(reopenedReview.GetCandidates));
                Assert.That(reopenedDraft.HasUnresolvedRelationships, Is.False);
            }
            finally
            {
                var config = AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(configPath);
                if (config != null) Undo.ClearUndo(config);
                AssetDatabase.DeleteAsset(configPath);
            }
            using (var png = PsdImageExportSession.Prepare(plan, reader.Resolve, options))
            {
                Assert.That(png.Assets.Values.Select(value => value.AssetPath).Distinct(), Is.EquivalentTo(new[] { red, blue }));
                png.Complete();
            }
            var export = PsdPrefabExporter.Export(plan, _root + "/Backpack.prefab", reader.Resolve, options);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(export.AssetPath);
            foreach (var node in plan.Nodes)
            {
                var image = prefab.transform.Find("Content/" + node.Name).GetComponent<UnityEngine.UI.Image>();
                Assert.That(image.rectTransform.sizeDelta, Is.EqualTo(new Vector2(node.Bounds.Width, node.Bounds.Height)));
                Assert.That(image.rectTransform.anchoredPosition, Is.EqualTo(new Vector2(node.LocalX, node.LocalY)));
                Assert.That(AssetDatabase.GetAssetPath(image.sprite), Is.EqualTo(node.Id == giveUp ? blue : red));
                Assert.That(image.type, Is.EqualTo(node.Id == unlock ? UnityEngine.UI.Image.Type.Sliced : UnityEngine.UI.Image.Type.Simple));
                if (node.Id == unlock)
                {
                    Assert.That(image.sprite.border.x, Is.GreaterThan(0));
                    Assert.That(image.sprite.border.z, Is.GreaterThan(0));
                    AssertUnityRenderPreservesFixedEdges(image);
                }
            }
            Assert.That(Directory.Exists(options.ImageRoot + "/backpack"), Is.False);
        }

        private static void AssertUnityRenderPreservesFixedEdges(UnityEngine.UI.Image exported)
        {
            int wideWidth = (int)exported.rectTransform.sizeDelta.x, height = (int)exported.rectTransform.sizeDelta.y;
            int sourceWidth = (int)exported.sprite.rect.width;
            var scene = EditorSceneManager.NewPreviewScene();
            var previous = RenderTexture.active;
            RenderTexture target = null;
            Texture2D readback = null;
            try
            {
                var root = new GameObject("临时九宫格验收画布", typeof(RectTransform), typeof(Canvas));
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root, scene);
                var canvas = root.GetComponent<Canvas>();
                canvas.renderMode = RenderMode.WorldSpace;
                ((RectTransform)root.transform).sizeDelta = new Vector2(wideWidth, height);
                var child = new GameObject("按钮底图", typeof(RectTransform), typeof(UnityEngine.UI.Image));
                child.transform.SetParent(root.transform, false);
                var image = child.GetComponent<UnityEngine.UI.Image>();
                image.sprite = exported.sprite;
                image.rectTransform.pivot = new Vector2(0, 0.5f);
                image.rectTransform.anchoredPosition = new Vector2(-wideWidth / 2f, 0);
                target = new RenderTexture(wideWidth, height, 24, RenderTextureFormat.ARGB32);
                target.Create();
                readback = new Texture2D(wideWidth, height, TextureFormat.RGBA32, false);
                var cameraObject = new GameObject("临时九宫格验收相机", typeof(Camera));
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(cameraObject, scene);
                var camera = cameraObject.GetComponent<Camera>();
                camera.enabled = false;
                camera.scene = scene;
                camera.orthographic = true;
                camera.orthographicSize = height / 2f;
                camera.transform.position = new Vector3(0, 0, -10);
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.clear;
                camera.targetTexture = target;
                canvas.worldCamera = camera;

                var original = Render(sourceWidth, UnityEngine.UI.Image.Type.Simple);
                var sliced = Render(wideWidth, exported.type);
                Assert.That(sliced.Count(pixel => pixel.a > 128), Is.GreaterThan(wideWidth * height / 2));
                double sum = 0;
                int samples = 0;
                int left = (int)image.sprite.border.x - 1, right = (int)image.sprite.border.z - 1;
                for (int y = 0; y < height; y++)
                {
                    for (int x = 1; x < left; x++) Compare(y * wideWidth + x, y * wideWidth + x);
                    for (int offset = 2; offset <= right; offset++)
                        Compare(y * wideWidth + sourceWidth - offset, y * wideWidth + wideWidth - offset);
                }
                Assert.That(samples, Is.GreaterThan(height * 2));
                Assert.That(sum / samples, Is.LessThan(1), "左右固定边应保持源图在相同物理像素处的实际渲染");

                Color32[] Render(int width, UnityEngine.UI.Image.Type type)
                {
                    image.type = type;
                    image.rectTransform.sizeDelta = new Vector2(width, height);
                    Canvas.ForceUpdateCanvases();
                    camera.Render();
                    RenderTexture.active = target;
                    readback.ReadPixels(new Rect(0, 0, wideWidth, height), 0, 0);
                    readback.Apply();
                    return readback.GetPixels32();
                }
                void Compare(int source, int result)
                {
                    var a = original[source]; var b = sliced[result];
                    sum += Math.Abs(a.r - b.r) + Math.Abs(a.g - b.g) + Math.Abs(a.b - b.b) + Math.Abs(a.a - b.a);
                    samples += 4;
                }
            }
            finally
            {
                RenderTexture.active = previous;
                EditorSceneManager.ClosePreviewScene(scene);
                if (readback != null) UnityEngine.Object.DestroyImmediate(readback);
                if (target != null) UnityEngine.Object.DestroyImmediate(target);
            }
        }

        private (PsdPrefabPlan Plan, Sprite Sprite, PsdImageExportOptions Options) SeedButtonCommon(string name)
        {
            string path = _root + "/" + name + ".png";
            Assert.That(AssetDatabase.CopyAsset("Assets/AAGame/UI/Images/Common/" + name + ".png", path), Is.True);
            var sprite = AssetDatabase.LoadAssetAtPath<Sprite>(path);
            var plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(AssetDatabase.AssetPathToGUID(path), 800, 300,
                Enumerable.Range(1, 2).Select(id => new PsdNode(id, null, "Seed" + id, false, true, true, false,
                    id.ToString(), new PixelRect(0, 0, sprite.rect.width, sprite.rect.height), id))), new PsdVisibilityState());
            var options = Options();
            string fingerprint = PsdImageDecodeService.Read(plan, plan.Nodes[0], options, _ => sprite).Fingerprint;
            options.NodeSettings = Names(new PsdImageNodeSettings(name),
                new PsdImageNodeSettings(name, visualReuse: new PsdImageVisualReuse(1, fingerprint, fingerprint)));
            using var export = PsdImageExportSession.Prepare(plan, _ => sprite, options);
            export.Complete();
            return (plan, sprite, options);
        }

        [Test] public void RejectsTraversalBeforeWritingAssets()
        {
            var source = Source("source"); var options = Options(); options.ImageRoot = "Assets/../Outside";
            Assert.Throws<InvalidOperationException>(() => PsdImageExportSession.Prepare(Plan(source, "star"), _ => source, options));
        }
    }
}
