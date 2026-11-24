using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageExportTests
    {
        private string _folder;

        [SetUp]
        public void SetUp()
        {
            _folder = "Assets/PsdUiWorkbench/Tests/PngExport_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(_folder));
        }

        [TearDown]
        public void TearDown()
        {
            AssetDatabase.DeleteAsset(_folder);
        }

        private Sprite Source(string name)
        {
            var texture = new Texture2D(3, 2, TextureFormat.RGBA32, false);
            string path = _folder + "/" + name + ".png";
            try
            {
                texture.SetPixels32(new[]
                {
                    new Color32(255, 0, 0, 255), new Color32(0, 255, 0, 128), new Color32(20, 30, 40, 0),
                    new Color32(0, 0, 255, 255), new Color32(80, 90, 100, 64), new Color32(255, 255, 255, 255)
                });
                texture.Apply(false, false);
                File.WriteAllBytes(path, texture.EncodeToPNG());
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.alphaIsTransparency = false;
            importer.mipmapEnabled = false;
            importer.npotScale = TextureImporterNPOTScale.None;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Sprite>(path);
        }

        [Test]
        public void UnconfirmedIdenticalImagesExportIndependentPngsAndKeepIndependentLayout()
        {
            var first = Source("first");
            var second = Source("second");
            var document = new PsdDocumentSnapshot(AssetDatabase.AssetPathToGUID(_folder + "/first.png"), 100, 100,
                new[]
                {
                    new PsdNode(1, null, "SkillBackground", false, true, true, false, "one", new PixelRect(1, 2, 3, 2), 0),
                    new PsdNode(2, null, "SkillBackground", false, true, true, false, "two", new PixelRect(20, 30, 3, 2), 1)
                });
            var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState());
            var options = new PsdImageExportOptions
            {
                ImageRoot = _folder + "/Images",
                CommonRoot = _folder + "/Common",
                DocumentFolder = "skill_menu",
                NodeSettings = new PsdImageExportState(new[]
                {
                    new System.Collections.Generic.KeyValuePair<int, PsdImageNodeSettings>(1, new PsdImageNodeSettings("ui_bg_skill")),
                    new System.Collections.Generic.KeyValuePair<int, PsdImageNodeSettings>(2, new PsdImageNodeSettings("ui_bg_skill_copy"))
                })
            };
            var result = PsdPrefabExporter.Export(plan, _folder + "/window.prefab", id => id == "one" ? first : second, options);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath);
            var images = prefab.GetComponentsInChildren<UnityEngine.UI.Image>(true);
            Assert.That(images, Has.Length.EqualTo(2));
            Assert.That(images[0].sprite, Is.Not.SameAs(images[1].sprite), "不同独立源未确认时不得因像素相同共用。");
            Assert.That(images.Select(image => AssetDatabase.GetAssetPath(image.sprite)), Is.EquivalentTo(new[]
            {
                _folder + "/Images/skill_menu/ui_bg_skill.png", _folder + "/Images/skill_menu/ui_bg_skill_copy.png"
            }));
            Assert.That(images.Select(image => image.rectTransform.anchoredPosition).Distinct().Count(), Is.EqualTo(2));
            Assert.That(Directory.GetFiles(options.ImageRoot, "*.png", SearchOption.AllDirectories), Has.Length.EqualTo(2));
            Assert.That(Directory.Exists(options.CommonRoot) ? Directory.GetFiles(options.CommonRoot, "*.png", SearchOption.AllDirectories).Length : 0, Is.Zero);
            Assert.That(AssetDatabase.GetAssetPath(first), Is.EqualTo(_folder + "/first.png"));
        }

        private PsdPrefabPlan SinglePlan(Sprite sprite, string rootName = null)
        {
            var document = new PsdDocumentSnapshot(AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(sprite)), 100, 100,
                new[] { new PsdNode(1, null, "SkillBackground", false, true, true, false, "one", new PixelRect(4, 5, 3, 2), 0) });
            return PsdPrefabPlanner.Build(document, new PsdVisibilityState(),
                names: new PsdNodeNameState(rootNameOverride: rootName));
        }

        private PsdImageExportOptions ImageOptions() => new PsdImageExportOptions
        {
            ImageRoot = _folder + "/Images", CommonRoot = _folder + "/Common", DocumentFolder = "skill_menu"
        };

        [TestCase(null, "LevelMenuView")]
        [TestCase("", "LevelMenuView")]
        [TestCase("CustomImages", "CustomImages")]
        public void ImageDirectoryUsesViewRootUnlessExplicitlyOverridden(string folder, string expectedFolder)
        {
            var source = Source("directory");
            var options = ImageOptions();
            options.DocumentFolder = folder;
            var plan = SinglePlan(source, "LevelMenuView");
            string path;
            string guid;
            using (var session = PsdImageExportSession.Prepare(plan, _ => source, options))
            {
                path = session.Assets[1].AssetPath;
                Assert.That(path, Is.EqualTo(options.ImageRoot + "/" + expectedFolder + "/ui_bg_skill.png"));
                guid = AssetDatabase.AssetPathToGUID(path);
                session.Complete();
            }
            using (var repeat = PsdImageExportSession.Prepare(plan, _ => source, options))
            {
                Assert.That(repeat.Assets[1].AssetPath, Is.EqualTo(path));
                Assert.That(AssetDatabase.AssetPathToGUID(path), Is.EqualTo(guid));
                repeat.Complete();
            }
            Assert.That(Directory.Exists(options.ImageRoot + "/" + plan.AssetGuid), Is.False);
        }

        [TestCase("../escape")]
        [TestCase("Nested/View")]
        [TestCase(" Leading")]
        [TestCase("Trailing.")]
        [TestCase("Bad:View")]
        public void InvalidDefaultViewDirectoryIsRejectedBeforeWriting(string rootName)
        {
            var source = Source("directory");
            var options = ImageOptions();
            options.DocumentFolder = "";
            var plan = SinglePlan(source, rootName);
            Assert.Throws<InvalidOperationException>(() =>
            {
                using var rejected = PsdImageExportSession.Prepare(plan, _ => source, options);
            });
            Assert.That(Directory.Exists(options.ImageRoot), Is.False);
            Assert.That(Directory.Exists(options.CommonRoot), Is.False);
        }

        [Test]
        public void CompatibilityModeKeepsSourceSpriteAndDoesNotCreateImageLibrary()
        {
            var source = Source("original");
            var options = ImageOptions();
            options.UsePng = false;
            var result = PsdPrefabExporter.Export(SinglePlan(source), _folder + "/legacy.prefab", _ => source, options);
            var image = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath).GetComponentInChildren<UnityEngine.UI.Image>();
            Assert.That(image.sprite, Is.SameAs(source));
            Assert.That(Directory.Exists(options.ImageRoot), Is.False);
            Assert.That(image.type, Is.EqualTo(UnityEngine.UI.Image.Type.Simple));
        }

        [Test]
        public void InvalidPrefabDestinationRollsBackPreparedPngAssets()
        {
            var source = Source("original");
            var options = ImageOptions();
            byte[] before = File.ReadAllBytes(AssetDatabase.GetAssetPath(source));
            Assert.Throws<ArgumentException>(() => PsdPrefabExporter.Export(SinglePlan(source),
                "../outside.prefab", _ => source, options));
            Assert.That(Directory.Exists(options.ImageRoot)
                ? Directory.GetFiles(options.ImageRoot, "*.png", SearchOption.AllDirectories).Length : 0, Is.Zero);
            Assert.That(File.ReadAllBytes(AssetDatabase.GetAssetPath(source)), Is.EqualTo(before));
        }

        [Test]
        public void ExportedUiTransparencyKeepsOriginalRgbaAndSupportsStableReuse()
        {
            var source = Source("transparent");
            var plan = SinglePlan(source);
            var options = ImageOptions();
            string sourcePath = AssetDatabase.GetAssetPath(source);
            byte[] original = File.ReadAllBytes(sourcePath);
            byte[] sourceMeta = File.ReadAllBytes(sourcePath + ".meta");
            string path;
            string guid;
            long fileId;
            using (var session = PsdImageExportSession.Prepare(plan, _ => source, options))
            {
                path = session.Assets[1].AssetPath;
                var importer = (TextureImporter)AssetImporter.GetAtPath(path);
                Assert.That(importer.alphaIsTransparency, Is.True,
                    "导出的UI纹理必须正确显示透明区域，而不是显示其隐藏RGB。");
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(session.Assets[1].Sprite,
                    out guid, out fileId), Is.True);
                session.Complete();
            }
            var decoded = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
            try
            {
                Assert.That(decoded.LoadImage(File.ReadAllBytes(path), false), Is.True);
                Assert.That(decoded.GetPixels32(), Is.EqualTo(new[]
                {
                    new Color32(255, 0, 0, 255), new Color32(0, 255, 0, 128), new Color32(20, 30, 40, 0),
                    new Color32(0, 0, 255, 255), new Color32(80, 90, 100, 64), new Color32(255, 255, 255, 255)
                }), "透明显示处理不能改写PNG中的原始RGBA，包括透明像素下的RGB。");
            }
            finally { UnityEngine.Object.DestroyImmediate(decoded); }
            byte[] png = File.ReadAllBytes(path);
            byte[] metadata = File.ReadAllBytes(path + ".meta");
            using (var repeat = PsdImageExportSession.Prepare(plan, _ => source, options))
            {
                Assert.That(repeat.Assets[1].AssetPath, Is.EqualTo(path));
                Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(repeat.Assets[1].Sprite,
                    out string repeatedGuid, out long repeatedFileId), Is.True);
                Assert.That(repeatedGuid, Is.EqualTo(guid));
                Assert.That(repeatedFileId, Is.EqualTo(fileId));
                repeat.Complete();
            }
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(png));
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(metadata));
            Assert.That(File.ReadAllBytes(sourcePath), Is.EqualTo(original));
            Assert.That(File.ReadAllBytes(sourcePath + ".meta"), Is.EqualTo(sourceMeta));
        }

        [Test]
        public void ManagedUiWithTransparencyDisabledIsRejectedWithoutSilentlyReimportingIt()
        {
            var source = Source("transparent");
            var plan = SinglePlan(source);
            var options = ImageOptions();
            string path;
            using (var session = PsdImageExportSession.Prepare(plan, _ => source, options))
            {
                path = session.Assets[1].AssetPath;
                session.Complete();
            }
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.alphaIsTransparency = false;
            importer.SaveAndReimport();
            byte[] metadata = File.ReadAllBytes(path + ".meta");
            byte[] png = File.ReadAllBytes(path);
            byte[] index = File.ReadAllBytes(options.ImageRoot + "/.psd-image-index.json");
            Assert.Throws<InvalidOperationException>(() =>
            {
                using var rejected = PsdImageExportSession.Prepare(plan, _ => source, options);
            });
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(metadata));
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(png));
            Assert.That(File.ReadAllBytes(options.ImageRoot + "/.psd-image-index.json"), Is.EqualTo(index));
        }

        [Test]
        public void RepeatedExportsReusePngWithoutRewritingPreviousPrefab()
        {
            var source = Source("original");
            var options = ImageOptions();
            var plan = SinglePlan(source);
            var first = PsdPrefabExporter.Export(plan, _folder + "/window.prefab", _ => source, options);
            byte[] prefabBytes = File.ReadAllBytes(first.AssetPath);
            var firstSprite = AssetDatabase.LoadAssetAtPath<GameObject>(first.AssetPath)
                .GetComponentInChildren<UnityEngine.UI.Image>().sprite;
            string pngPath = AssetDatabase.GetAssetPath(firstSprite);
            var modified = File.GetLastWriteTimeUtc(pngPath);
            var second = PsdPrefabExporter.Export(plan, _folder + "/window.prefab", _ => source, options);
            Assert.That(second.AssetPath, Is.Not.EqualTo(first.AssetPath));
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(second.AssetPath)
                .GetComponentInChildren<UnityEngine.UI.Image>().sprite, Is.SameAs(firstSprite));
            Assert.That(File.ReadAllBytes(first.AssetPath), Is.EqualTo(prefabBytes));
            Assert.That(File.GetLastWriteTimeUtc(pngPath), Is.EqualTo(modified));
        }

        [Test]
        public void TmpPipelineSharesPngThroughNestedPrefabsAndKeepsSlicedLayout()
        {
            var source = Source("slot");
            var document = new PsdDocumentSnapshot(AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(source)), 100, 100,
                new[]
                {
                    new PsdNode(1, null, "SkillSlot", true, false, true, false, "", default, 0),
                    new PsdNode(2, 1, "SkillBackground", false, true, true, false, "one", new PixelRect(4, 5, 3, 2), 1),
                    new PsdNode(3, null, "CopySlot", true, false, true, false, "", default, 2),
                    new PsdNode(4, 3, "DiscardedImage", false, true, true, false, "discarded", new PixelRect(30, 40, 3, 2), 3)
                });
            var reuse = new PsdPrefabReuseState(new[] { new PsdPrefabReuseSource(1, 1, "SkillSlot") },
                new System.Collections.Generic.Dictionary<int, int> { [3] = 1 }, 2);
            var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(), prefabReuse: reuse);
            var options = ImageOptions();
            options.NodeSettings = new PsdImageExportState(new[]
            {
                new System.Collections.Generic.KeyValuePair<int, PsdImageNodeSettings>(2,
                    new PsdImageNodeSettings("ui_bg_skill", PsdImageNineSliceMode.Manual, new PsdImageBorder(1, 0, 1, 0)))
            });
            var result = PsdTmpPrefabExporter.Export(plan, new System.Collections.Generic.Dictionary<int, PsdTextSource>(),
                new System.Collections.Generic.Dictionary<string, TMPro.TMP_FontAsset>(), null, _folder + "/slots.prefab",
                id => id == "one" ? source : throw new InvalidOperationException("引用内部不应提取。"), imageOptions: options);
            var images = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath)
                .GetComponentsInChildren<UnityEngine.UI.Image>(true);
            Assert.That(images, Has.Length.EqualTo(2));
            Assert.That(images[0].sprite, Is.SameAs(images[1].sprite));
            Assert.That(AssetDatabase.GetAssetPath(images[0].sprite), Does.EndWith("/ui_bg_skill.png"));
            Assert.That(images.All(image => image.type == UnityEngine.UI.Image.Type.Sliced), Is.True);
            Assert.That(images.All(image => image.rectTransform.sizeDelta == new Vector2(3, 2)), Is.True);
            Assert.That(images.Select(image => PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(image.gameObject))
                .Distinct().Count(), Is.EqualTo(1));
            Assert.That(images.All(image => PrefabUtility.IsPartOfPrefabInstance(image.gameObject)), Is.True);
        }
    }
}
