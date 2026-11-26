using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;
using UnityEditor.SceneManagement;
using UnityEngine.UI;
using Object = UnityEngine.Object;
using Status = PsdUiWorkbench.Infrastructure.PsdPrefabSpriteMigration.Status;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdPrefabSpriteMigrationTests
    {
        private string _root, _path;
        private PsdDocumentSnapshot _document;
        private PsdPrefabPlan _plan;
        private PsdPrefabSyncVersion _version;
        private PsdImageExportOptions _options;
        private Sprite _original, _manual;
        private Func<string, Sprite> _resolve;

        [SetUp]
        public void SetUp()
        {
            _root = "Assets/PsdUiWorkbench/Tests/Temporary_SpriteMigration_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(_root));
            _path = _root + "/Existing.prefab";
            _options = new PsdImageExportOptions { UsePng = false, ImageRoot = _root + "/Images", CommonRoot = _root + "/Images/Common" };
        }

        [TearDown]
        public void TearDown()
        {
            foreach (var pending in PsdImageRecovery.ListPending().Where(item => item.AssetPaths.Any(path => path.StartsWith(_root + "/"))))
                PsdImageRecovery.TryRollback(pending.Id, out _);
            AssetDatabase.DeleteAsset(_root);
        }

        [Test]
        public void ChangesOnlyPairedImageAndPreservesButtonComponentIdentityThenNoOps()
        {
            PrepareFixture();
            var before = PrefabSyncAssetSnapshot.Capture(_path);
            var preview = Inspect();
            CollectionAssert.AreEquivalent(new[] { Status.Eligible, Status.Manual, Status.Blocked }, preview.Rows.Select(row => row.State),
                string.Join("\n", preview.Rows.Select(row => row.Name + ": " + row.Reason)));
            Assert.That(File.ReadAllBytes(_path), Is.EqualTo(before.Bytes));
            Assert.That(Directory.Exists(_options.ImageRoot), Is.False);
            var result = Apply(preview, () => true, 1);
            Assert.That(result.Changed, Is.EqualTo(1));
            var after = PrefabSyncAssetSnapshot.Capture(_path);
            Assert.That(after.Guid, Is.EqualTo(before.Guid));
            Assert.That(after.Identities, Is.EqualTo(before.Identities));
            Assert.That(after.Meta, Is.EqualTo(before.Meta));
            var button = after.Root.Find("Content/Button").GetComponent<Button>();
            var image = button.GetComponent<Image>();
            Assert.That(image.sprite, Is.EqualTo(PsdImageLibrary.FindRegisteredSprite(_options, _document.AssetGuid, 1)));
            Assert.That(image.sprite, Is.Not.EqualTo(_original));
            Assert.That(image.color, Is.EqualTo(new Color(0.5f, 0.75f, 1f, 0.5f)));
            Assert.That(image.raycastTarget, Is.False);
            Assert.That(((RectTransform)image.transform).anchoredPosition, Is.EqualTo(new Vector2(9, -17)));
            Assert.That(button.targetGraphic, Is.EqualTo(image));
            Assert.That(after.Root.Find("Content/Manual").GetComponent<Image>().sprite, Is.EqualTo(_manual));
            Assert.That(after.Root.Find("Content/Unpaired").GetComponent<Image>().sprite, Is.EqualTo(_original));
            Assert.That(Inspect().Rows.Single(row => row.Layer == 1).State, Is.EqualTo(Status.CurrentPng));
            string index = PsdImageCommonCatalog.IndexPath(_options);
            byte[] indexBytes = File.ReadAllBytes(index);
            Assert.That(Apply(Inspect(), () => true).Changed, Is.Zero);
            Assert.That(File.ReadAllBytes(index), Is.EqualTo(indexBytes));
            Assert.That(File.ReadAllBytes(_path), Is.EqualTo(after.Bytes));
            Assert.That(_options.UsePng, Is.False);
        }

        [Test]
        public void SpriteSwapAndStalePreviewStopBeforeCreatingPng()
        {
            PrepareFixture(spriteSwap: true);
            var preview = Inspect();
            Assert.That(preview.Rows.Single(row => row.Layer == 1).State, Is.EqualTo(Status.Blocked));
            Assert.That(preview.Rows.Single(row => row.Layer == 1).Reason, Does.Contain("Sprite Swap"));
            Assert.Throws<InvalidOperationException>(() => Apply(preview, () => true, 1));
            Assert.That(Directory.Exists(_options.ImageRoot), Is.False);

            PrepareFixture();
            preview = Inspect();
            Assert.That(Assert.Throws<InvalidOperationException>(() => Apply(preview, () => false, 1)).Message, Does.Contain("重新预览"));
            Assert.That(Directory.Exists(_options.ImageRoot), Is.False);
            preview.Target.EnsureUnchanged();
        }

        [Test]
        public void PointSampledSourceCannotBeReplacedByBilinearPng()
        {
            PrepareFixture(filter: FilterMode.Point);
            var preview = Inspect();
            var row = preview.Rows.Single(item => item.Layer == 1);
            Assert.That(row.State, Is.EqualTo(Status.Blocked));
            Assert.That(row.Reason, Does.Contain("双线性"));
            Assert.That(Directory.Exists(_options.ImageRoot), Is.False);
            preview.Target.EnsureUnchanged();
        }

        [Test]
        public void FailureAfterIndexCommitKeepsPngAndCanRetryWithoutNewSpriteIdentity()
        {
            PrepareFixture();
            var preview = Inspect();
            string index = PsdImageCommonCatalog.IndexPath(_options);
            var failure = Assert.Throws<InvalidOperationException>(() => Apply(preview, () => !File.Exists(index), 1));
            Assert.That(failure.Message, Does.Contain("PNG 已就绪，Prefab 未切换"));
            preview.Target.EnsureUnchanged();
            var png = PsdImageLibrary.FindRegisteredSprite(_options, _document.AssetGuid, 1);
            Assert.That(png, Is.Not.Null);
            string path = AssetDatabase.GetAssetPath(png);
            byte[] pngMeta = File.ReadAllBytes(path + ".meta");
            var result = Apply(Inspect(), () => true, 1);
            Assert.That(result.Changed, Is.EqualTo(1));
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(pngMeta));
            Assert.That(PsdImageLibrary.FindRegisteredSprite(_options, _document.AssetGuid, 1), Is.EqualTo(png));
        }

        [Test]
        public void PrefabWriteRollsBackIfContextChangesBeforeFinalVerification()
        {
            PrepareFixture();
            var preview = Inspect();
            bool sawPatchedAsset = false;
            bool Current()
            {
                var image = AssetDatabase.LoadAssetAtPath<GameObject>(_path).transform.Find("Content/Button").GetComponent<Image>();
                if (image.sprite != _original) sawPatchedAsset = true;
                return !sawPatchedAsset;
            }
            var failure = Assert.Throws<InvalidOperationException>(() => Apply(preview, Current, 1));
            Assert.That(sawPatchedAsset, Is.True, "确认在保存后、而不是写入前触发回滚。");
            Assert.That(failure.Message, Does.Contain("PNG 已就绪，Prefab 未切换"));
            preview.Target.EnsureUnchanged();
            Assert.That(PrefabSyncAssetSnapshot.Capture(_path).Identities, Is.EqualTo(preview.Target.Identities));
            Assert.That(PsdImageLibrary.FindRegisteredSprite(_options, _document.AssetGuid, 1), Is.Not.Null);
        }

        [Test]
        public void RealPsdCopyReportsDependencyUntilItsLastReferenceIsSwitched()
        {
            const int layerId = 3823;
            string copy = _root + "/Backpack.psd";
            Assert.That(AssetDatabase.CopyAsset("Assets/Psd/战斗-背包1.psd", copy), Is.True);
            var source = new UnityPsdDocumentSource();
            var loaded = source.Load(AssetDatabase.AssetPathToGUID(copy));
            Assert.That(loaded.Document, Is.Not.Null, loaded.Diagnostic);
            _document = loaded.Document;
            var raw = _document.Find(layerId);
            Assert.That(raw, Is.Not.Null);
            _resolve = source.Resolve;
            _original = _resolve(raw.SpriteId);
            _manual = Source("manual", 12);
            var projected = new PsdNode(layerId, null, "EmergencyIcon", false, true, true, false,
                raw.SpriteId, raw.Bounds, raw.Order, PsdLayerKind.NonText);
            _plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(_document.AssetGuid, _document.Width,
                _document.Height, new[] { projected }), new PsdVisibilityState());
            SavePrefab(spriteSwap: false, mappedLayer: layerId, includeUnpaired: true);
            var blocked = Inspect().Rows.Single(item => item.Layer == layerId);
            Assert.That(blocked.State, Is.EqualTo(Status.Blocked));
            Assert.That(blocked.Reason, Does.Contain("Mipmap"));
            // 只调整临时副本的导入器。正式 PSD 与既有 Prefab 都不在测试写入范围内。
            var importer = AssetImporter.GetAtPath(copy);
            using (var serialized = new SerializedObject(importer))
            {
                serialized.FindProperty("m_TextureImporterSettings.m_EnableMipMap").boolValue = false;
                serialized.ApplyModifiedPropertiesWithoutUndo();
            }
            importer.SaveAndReimport();
            byte[] psd = File.ReadAllBytes(copy), meta = File.ReadAllBytes(copy + ".meta");
            _document = source.Load(_document.AssetGuid).Document;
            _original = _resolve(_document.Find(layerId).SpriteId);
            SavePrefab(spriteSwap: false, mappedLayer: layerId, includeUnpaired: true);
            var preview = Inspect();
            var row = preview.Rows.Single(item => item.Layer == layerId);
            Assert.That(row.State, Is.EqualTo(Status.Eligible), row.Reason);
            Assert.That(preview.PsdDependencies, Is.EquivalentTo(new[] { copy }));
            Assert.That(Apply(preview, () => true, layerId).RemainingPsd, Is.EquivalentTo(new[] { copy }));
            SavePrefab(spriteSwap: false, mappedLayer: layerId, includeUnpaired: false);
            Assert.That(Apply(Inspect(), () => true, layerId).RemainingPsd, Is.Empty);
            Assert.That(File.ReadAllBytes(copy), Is.EqualTo(psd));
            Assert.That(File.ReadAllBytes(copy + ".meta"), Is.EqualTo(meta));
        }

        private PsdPrefabSpriteMigration.Preview Inspect() =>
            PsdPrefabSpriteMigration.Inspect(_document, _plan, _version, _path, _options, _resolve);

        private PsdPrefabSpriteMigration.Result Apply(PsdPrefabSpriteMigration.Preview preview, Func<bool> current, params int[] ids) =>
            PsdPrefabSpriteMigration.Apply(preview, ids, Inspect, _plan, _options, _resolve, current);

        private void PrepareFixture(bool spriteSwap = false, FilterMode filter = FilterMode.Bilinear)
        {
            _original = Source("source", 73, filter);
            _manual = Source("manual", 12);
            _resolve = _ => _original;
            _document = new PsdDocumentSnapshot(AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(_original)), 24, 24,
                new[] { Layer(1, "StarIcon"), Layer(2, "IconOther") });
            _plan = PsdPrefabPlanner.Build(_document, new PsdVisibilityState());
            SavePrefab(spriteSwap);
        }

        private static PsdNode Layer(int id, string name) => new PsdNode(id, null, name, false, true, true, false,
            id.ToString(), new PixelRect(0, 0, 8, 8), id, PsdLayerKind.NonText);

        private void SavePrefab(bool spriteSwap, int mappedLayer = 1, bool includeUnpaired = true)
        {
            var scene = EditorSceneManager.NewPreviewScene();
            var root = new GameObject("Existing", typeof(RectTransform));
            try
            {
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root, scene);
                var content = new GameObject("Content", typeof(RectTransform));
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(content, scene);
                content.transform.SetParent(root.transform, false);
                Image Add(string name, Sprite sprite)
                {
                    var image = new GameObject(name, typeof(RectTransform), typeof(Image)).GetComponent<Image>();
                    UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(image.gameObject, scene);
                    image.transform.SetParent(content.transform, false);
                    image.sprite = sprite;
                    return image;
                }
                var target = Add("Button", _original);
                target.color = new Color(0.5f, 0.75f, 1f, 0.5f);
                target.raycastTarget = false;
                target.rectTransform.anchoredPosition = new Vector2(9, -17);
                var button = target.gameObject.AddComponent<Button>();
                button.targetGraphic = target;
                button.transition = spriteSwap ? Selectable.Transition.SpriteSwap : Selectable.Transition.ColorTint;
                if (spriteSwap) button.spriteState = new SpriteState { highlightedSprite = _original };
                Add("Manual", _manual);
                if (includeUnpaired) Add("Unpaired", _original);
                Assert.That(PrefabUtility.SaveAsPrefabAsset(root, _path), Is.Not.Null);
            }
            finally { EditorSceneManager.ClosePreviewScene(scene); }
            var read = PrefabSyncAssetSnapshot.Capture(_path);
            _version = new PsdPrefabSyncVersion { PrefabGuid = read.Guid, ContentFileId = read.FileId(read.Root.Find("Content")) };
            _version.Entries.Add(new PsdSyncEntry { LayerId = mappedLayer, FileId = read.FileId(read.Root.Find("Content/Button")) });
            _version.Entries.Add(new PsdSyncEntry { LayerId = 2, FileId = read.FileId(read.Root.Find("Content/Manual")) });
        }

        private Sprite Source(string name, byte channel, FilterMode filter = FilterMode.Bilinear)
        {
            string path = _root + "/" + name + ".png";
            var pixels = new Texture2D(8, 8, TextureFormat.RGBA32, false);
            try
            {
                pixels.SetPixels32(Enumerable.Repeat(new Color32(channel, 41, 42, 255), 64).ToArray());
                pixels.Apply();
                File.WriteAllBytes(path, pixels.EncodeToPNG());
            }
            finally { Object.DestroyImmediate(pixels); }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.filterMode = filter;
            var settings = new TextureImporterSettings();
            importer.ReadTextureSettings(settings);
            settings.spriteMeshType = SpriteMeshType.FullRect;
            importer.SetTextureSettings(settings);
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Sprite>(path);
        }
    }
}
