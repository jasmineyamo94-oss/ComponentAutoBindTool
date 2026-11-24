using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using PsdUiWorkbench.Presentation;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageCardPreviewCacheTests
    {
        private string _root;
        private PsdPrefabPlan _plan;
        private PsdImageExportOptions _options;
        private readonly Dictionary<string, Sprite> _sprites = new Dictionary<string, Sprite>();
        private PsdImageCardPreviewCache _cache;

        [SetUp]
        public void SetUp()
        {
            _root = "Assets/__PsdCardPreview_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(_root));
            _sprites.Clear();
            _sprites.Add("1", Source("first", 19));
            _sprites.Add("2", Source("second", 181));
            _sprites.Add("3", Source("third", 73));
            _plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(
                AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(_sprites["1"])), 240, 64,
                Enumerable.Range(1, 3).Select(id => new PsdNode(id, null, "EnergyIcon", false, true, true, false,
                    id.ToString(), new PixelRect((id - 1) * 80, 0, 64, 32), id - 1))), new PsdVisibilityState());
            _options = new PsdImageExportOptions();
        }

        [TearDown]
        public void TearDown()
        {
            _cache?.Dispose();
            _cache = null;
            AssetDatabase.DeleteAsset(_root);
        }

        private Sprite Source(string name, byte red)
        {
            string path = _root + "/" + name + ".png";
            var texture = new Texture2D(64, 32, TextureFormat.RGBA32, false);
            try
            {
                texture.SetPixels32(Enumerable.Repeat(new Color32(red, 80, 60, 255), 64 * 32).ToArray());
                texture.Apply();
                File.WriteAllBytes(path, texture.EncodeToPNG());
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.mipmapEnabled = false;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Sprite>(path);
        }

        private PsdPrefabNode Node(int id) => _plan.Nodes.Single(node => node.Id == id);
        private Texture2D Load(int id, long otherBytes = 0) => _cache.GetOrLoad(_plan, Node(id), _options,
            key => _sprites[key], otherBytes);

        [Test]
        public void ReuseTargetsAndAutomaticNineSliceStillShowTheirOwnUnmodifiedOriginals()
        {
            _cache = new PsdImageCardPreviewCache(thumbnailEdge: 32);
            _options.AutoNineSlice = true;
            _options.NodeSettings = new PsdImageExportState(new[]
            {
                new KeyValuePair<int, PsdImageNodeSettings>(2, new PsdImageNodeSettings("ui_icon_energy",
                    visualReuse: new PsdImageVisualReuse(1, new string('a', 64), new string('b', 64))))
            });
            var paths = _sprites.Values.Select(AssetDatabase.GetAssetPath).ToArray();
            var before = paths.Concat(paths.Select(path => path + ".meta")).ToDictionary(path => path, File.ReadAllBytes);
            var preview = Load(2);
            Assert.That(preview.width, Is.EqualTo(32));
            Assert.That(preview.height, Is.EqualTo(16));
            Assert.That(preview.GetPixels32(), Is.All.EqualTo(new Color32(181, 80, 60, 255)),
                "复用源与自动九宫格不能替换审核时看到的目标原图");
            foreach (var pair in before) Assert.That(File.ReadAllBytes(pair.Key), Is.EqualTo(pair.Value), pair.Key);
        }

        [Test]
        public void LeastRecentlyUsedPreviewIsDestroyedAndCanBeReloadedWithoutRetainingAllImages()
        {
            _cache = new PsdImageCardPreviewCache(maximumEntries: 2, thumbnailEdge: 32);
            var first = Load(1);
            var second = Load(2);
            Assert.That(Load(1), Is.SameAs(first));
            var third = Load(3);
            Assert.That(second == null, Is.True);
            Assert.That(first == null, Is.False);
            Assert.That(third == null, Is.False);
            Assert.That(_cache.TextureCount, Is.EqualTo(2));
            Assert.That(_cache.RetainedBytes, Is.LessThanOrEqualTo(PsdImageCardPreviewCache.MaximumRetainedBytes));
            Assert.That(Load(2).GetPixels32(), Is.All.EqualTo(new Color32(181, 80, 60, 255)));
            _cache.Clear();
            Assert.That(first == null && third == null, Is.True);
            Assert.That(_cache.RetainedBytes, Is.Zero);
        }

        [Test]
        public void ChangedSourceReplacesItsCachedPreviewInsteadOfShowingStalePixels()
        {
            _cache = new PsdImageCardPreviewCache();
            var old = Load(2);
            _sprites["2"] = Source("second", 211);
            File.SetLastWriteTimeUtc(_root + "/second.png", DateTime.UtcNow.AddSeconds(2));
            var current = Load(2);
            Assert.That(old == null, Is.True);
            Assert.That(current.GetPixels32(), Is.All.EqualTo(new Color32(211, 80, 60, 255)));
            Assert.That(_cache.TextureCount, Is.EqualTo(1));
        }

        [Test]
        public void SharedBudgetRejectsDecodingBeforeAllocatingAnotherPreview()
        {
            _cache = new PsdImageCardPreviewCache();
            Assert.Throws<InvalidOperationException>(() => Load(1, PsdImageExportSession.MaximumRetainedPixelBytes));
            Assert.That(_cache.TextureCount, Is.Zero);
            var texture = Load(1);
            Assert.Throws<InvalidOperationException>(() => Load(1, PsdImageExportSession.MaximumRetainedPixelBytes));
            Assert.That(texture == null, Is.False);
        }
    }
}
