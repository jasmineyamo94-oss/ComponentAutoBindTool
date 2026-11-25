using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdPrefabReuseExportTests
    {
        private string _folder;
        private Sprite _sprite;

        [SetUp]
        public void SetUp()
        {
            _folder = "Assets/PsdUiWorkbench/Tests/ReuseExport_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(_folder));
            var texture = new Texture2D(16, 16);
            AssetDatabase.CreateAsset(texture, _folder + "/Sprites.asset");
            _sprite = Sprite.Create(texture, new Rect(0, 0, 16, 16), Vector2.one * 0.5f);
            AssetDatabase.AddObjectToAsset(_sprite, texture);
            AssetDatabase.SaveAssetIfDirty(texture);
        }

        [TearDown]
        public void TearDown() => AssetDatabase.DeleteAsset(_folder);

        private static PsdNode Group(int id, string name, int order) =>
            new PsdNode(id, null, name, true, false, true, false, "", new PixelRect(), order);
        private static PsdNode Image(int id, int parent, string name, PixelRect bounds, int order) =>
            new PsdNode(id, parent, name, false, true, true, false, "sprite" + id, bounds, order);
        private static PsdDocumentSnapshot Document() => new PsdDocumentSnapshot("reuse-export", 300, 100, new[]
        {
            Group(10, "Source", 0), Image(11, 10, "SourceText", new PixelRect(10, 10, 40, 20), 1),
            Group(20, "ReferenceA", 2), Image(21, 20, "DiscardedA", new PixelRect(110, 10, 80, 30), 3),
            Group(30, "ReferenceB", 4), Image(31, 30, "DiscardedB", new PixelRect(210, 10, 40, 20), 5)
        });
        private static PsdPrefabReuseState Reuse() => new PsdPrefabReuseState(
            new[] { new PsdPrefabReuseSource(10, 1, "Slot") }, new Dictionary<int, int> { { 20, 10 }, { 30, 10 } }, 2);
        private static PsdPrefabPlan Plan(PsdExportState export = null) => PsdPrefabPlanner.Build(Document(),
            new PsdVisibilityState(true, new[] { 30 }), export, prefabReuse: Reuse());

        [Test]
        public void PlannerPrunesReferenceContentAfterMeasuringOriginalPlacement()
        {
            var plan = Plan();
            Assert.That(plan.Nodes.Select(n => n.Id), Is.EquivalentTo(new[] { 10, 11, 20, 30 }));
            Assert.That(plan.Nodes.Single(n => n.Id == 20).Bounds, Is.EqualTo(new PixelRect(110, 10, 80, 30)));
            Assert.That(plan.Nodes.Single(n => n.Id == 20).LocalX, Is.Zero);
            Assert.That(plan.Nodes.Single(n => n.Id == 30).LocalX, Is.EqualTo(80));
            Assert.That(plan.Nodes.Single(n => n.Id == 30).ActiveSelf, Is.False);
            Assert.That(plan.ImageCount, Is.EqualTo(1));
        }

        [Test]
        public void UnmarkedExportKeepsAllOriginalContentAndDoesNotCreateParts()
        {
            var plan = PsdPrefabPlanner.Build(Document(), new PsdVisibilityState(true));
            var result = PsdPrefabExporter.Export(plan, _folder + "/Plain.prefab", _ => _sprite);
            Assert.That(result.ImageCount, Is.EqualTo(3));
            Assert.That(result.NodeCount, Is.EqualTo(6));
            Assert.That(Directory.GetDirectories(_folder, "* Parts"), Is.Empty);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath).transform.Find("Content/ReferenceA/DiscardedA"), Is.Not.Null);
        }

        [Test]
        public void ActiveReferenceToExcludedSourceFailsBeforeCreatingAssets()
        {
            Assert.Throws<InvalidOperationException>(() => Plan(new PsdExportState(new[] { 10 })));
            Assert.That(Directory.GetFiles(_folder, "*.prefab", SearchOption.AllDirectories), Is.Empty);
        }

        [Test]
        public void HiddenSourceDoesNotMakeItsReferencesInactive()
        {
            var plan = PsdPrefabPlanner.Build(Document(), new PsdVisibilityState(true, new[] { 10 }), prefabReuse: Reuse());
            var result = PsdPrefabExporter.Export(plan, _folder + "/Hidden.prefab", _ => _sprite);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath);
            Assert.That(prefab.transform.Find("Content/Source").gameObject.activeSelf, Is.False);
            var reference = prefab.transform.Find("Content").GetChild(1);
            Assert.That(reference.name, Is.EqualTo("Slot"));
            Assert.That(reference.gameObject.activeSelf, Is.True);
            Assert.That(reference.Find("SourceText").gameObject.activeSelf, Is.True);
        }

        [Test]
        public void ReferenceWithoutOriginalRectangleFailsInsteadOfSilentlyDisappearing()
        {
            var original = Document();
            var document = new PsdDocumentSnapshot(original.AssetGuid, original.Width, original.Height,
                original.Nodes.Where(n => n.Id != 21));
            Assert.Throws<InvalidOperationException>(() => PsdPrefabPlanner.Build(document, new PsdVisibilityState(true), prefabReuse: Reuse()));
        }

        [Test]
        public void ReferenceWhoseChildrenAreExcludedStillUsesKnownOriginalRectangle()
        {
            var plan = Plan(new PsdExportState(new[] { 21 }));
            Assert.That(plan.Nodes.Single(n => n.Id == 20).Bounds, Is.EqualTo(new PixelRect(110, 10, 80, 30)));
            Assert.That(plan.Nodes.Single(n => n.Id == 20).LocalX, Is.Zero);
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(true, true)]
        public void ReferenceAndItsAncestorKeepFullOriginalBoundsWhenAnyOriginalChildIsExcluded(bool excludeLeft, bool excludeRight)
        {
            var document = new PsdDocumentSnapshot("reuse-export", 300, 100, new[]
            {
                Group(10, "Source", 0), Image(11, 10, "SourceIcon", new PixelRect(10, 10, 40, 20), 1),
                Group(5, "ReferenceParent", 2),
                new PsdNode(20, 5, "Reference", true, false, true, false, "", new PixelRect(), 3),
                Image(21, 20, "Left", new PixelRect(110, 10, 20, 20), 4),
                Image(22, 20, "Right", new PixelRect(170, 10, 20, 20), 5)
            });
            var excluded = new List<int>();
            if (excludeLeft) excluded.Add(21);
            if (excludeRight) excluded.Add(22);
            var reuse = new PsdPrefabReuseState(new[] { new PsdPrefabReuseSource(10, 1, "Slot") },
                new Dictionary<int, int> { { 20, 10 } }, 2);
            var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(true), new PsdExportState(excluded), prefabReuse: reuse);
            var reference = plan.Nodes.Single(n => n.Id == 20);
            var parent = plan.Nodes.Single(n => n.Id == 5);
            Assert.That(reference.Bounds, Is.EqualTo(new PixelRect(110, 10, 80, 20)));
            Assert.That(parent.Bounds, Is.EqualTo(new PixelRect(110, 10, 80, 20)));
            Assert.That(reference.LocalX, Is.Zero);
            Assert.That(parent.LocalX, Is.Zero);
            Assert.That(reference.LocalX + parent.LocalX + document.Width / 2f, Is.EqualTo(150));
        }

        [Test]
        public void ImageExportInstantiatesOnePartAtEverySlotWithoutStretchingOrDuplicateContent()
        {
            var resolved = new List<string>();
            var result = PsdPrefabExporter.Export(Plan(), _folder + "/Window.prefab", id => { resolved.Add(id); return _sprite; });
            Assert.That(resolved, Is.EqualTo(new[] { "sprite11" }));
            var loaded = PrefabUtility.LoadPrefabContents(result.AssetPath);
            try
            {
                var content = loaded.transform.Find("Content");
                var slots = new[] { content.GetChild(2), content.GetChild(1), content.GetChild(0) };
                Assert.That(slots.Select(slot => slot.name), Is.EqualTo(new[] { "Source", "Slot", "Slot" }));
                string part = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(slots[0].gameObject);
                Assert.That(part, Is.EqualTo(_folder + "/Window Parts/Slot.prefab"));
                Assert.That(slots.All(s => PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(s.gameObject) == part), Is.True);
                Assert.That(slots.All(s => ((RectTransform)s).sizeDelta == new Vector2(40, 20)), Is.True);
                Assert.That(slots.All(s => s.localScale == Vector3.one), Is.True);
                Assert.That(slots[1].GetSiblingIndex(), Is.EqualTo(1));
                Assert.That(((RectTransform)slots[1]).anchoredPosition, Is.EqualTo(new Vector2(0, 25)));
                Assert.That(slots[2].gameObject.activeSelf, Is.False);
                Assert.That(loaded.GetComponentsInChildren<UnityEngine.UI.Image>(true).Length, Is.EqualTo(3));
                Assert.That(loaded.GetComponentsInChildren<Canvas>(true).Length, Is.EqualTo(1));
                Assert.That(slots.All(s => s.Find("SourceText") != null && s.Find("DiscardedA") == null), Is.True);
                Assert.That(result.ImageCount, Is.EqualTo(3));
                Assert.That(result.NodeCount, Is.EqualTo(6));
                Assert.That(result.Diagnostic, Does.Contain("尺寸"));
                Assert.That(result.Artifact.AssetPath, Is.EqualTo(result.AssetPath));
            }
            finally { PrefabUtility.UnloadPrefabContents(loaded); }
        }

        [TestCase(10)]
        [TestCase(11)]
        public void ExcludedReferencesDoNotRequireOrExportExcludedSourceContent(int excludedSourceOrChild)
        {
            var original = Document();
            var document = new PsdDocumentSnapshot(original.AssetGuid, original.Width, original.Height,
                original.Nodes.Concat(new[] { Group(40, "Unrelated", 6), Image(41, 40, "Icon", new PixelRect(0, 0, 10, 10), 7) }));
            var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(true),
                new PsdExportState(new[] { excludedSourceOrChild, 20, 30 }), prefabReuse: Reuse());
            var result = PsdPrefabExporter.Export(plan, _folder + "/Excluded.prefab", _ => _sprite);
            Assert.That(result.ImageCount, Is.EqualTo(1));
            Assert.That(Directory.GetDirectories(_folder, "* Parts"), Is.Empty);
        }

        [Test]
        public void ExistingMainAndPartDirectoryAreNeverOverwritten()
        {
            var first = PsdPrefabExporter.Export(Plan(), _folder + "/Window.prefab", _ => _sprite);
            string firstText = File.ReadAllText(first.AssetPath);
            string firstPart = _folder + "/Window Parts/Slot.prefab";
            string partText = File.ReadAllText(firstPart);
            var second = PsdPrefabExporter.Export(Plan(), first.AssetPath, _ => _sprite);
            Assert.That(second.AssetPath, Is.Not.EqualTo(first.AssetPath));
            Assert.That(File.ReadAllText(first.AssetPath), Is.EqualTo(firstText));
            Assert.That(File.ReadAllText(firstPart), Is.EqualTo(partText));
            Assert.That(Directory.GetFiles(_folder, "*.prefab", SearchOption.AllDirectories).Length, Is.EqualTo(4));
        }

        [Test]
        public void ExistingPartsDirectorySelectsANewMainNameAndKeepsMatchingPartsName()
        {
            AssetDatabase.CreateFolder(_folder, "Window Parts");
            var result = PsdPrefabExporter.Export(Plan(), _folder + "/Window.prefab", _ => _sprite);
            Assert.That(result.AssetPath, Is.Not.EqualTo(_folder + "/Window.prefab"));
            Assert.That(AssetDatabase.IsValidFolder(_folder + "/Window Parts"), Is.True);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(Path.ChangeExtension(result.AssetPath, null) + " Parts/Slot.prefab"), Is.Not.Null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TmpAssemblyUsesConvertedSourceAndSharesItsFontAndMaterial(bool formal)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("TMP 构建需要真实图形设备。");
            var font = TMP_Settings.defaultFontAsset;
            Assert.That(font, Is.Not.Null);
            var style = new PsdTextStyle("Known", 18, false, 0, new PsdTextColor(1, 1, 1, 1), 0, new PsdTextColor(0, 0, 0, 1));
            var text = new PsdTextSource(11, "A", 10, 25, PsdTextAlignment.Left,
                new[] { new PsdTextSourceSpan(0, 1, style) });
            var sources = new Dictionary<int, PsdTextSource> { { 11, text } };
            var fonts = new Dictionary<string, TMP_FontAsset> { { "Known", font } };
            using var assets = new PsdGeneratedTextAssets(new PsdGeneratedTextAssetFolders(_folder + "/Fonts", _folder + "/Materials"));
            string path = _folder + "/Text.prefab";
            var result = formal
                ? PsdTmpPrefabExporter.ExportWithGeneratedTextAssets(Plan(), sources, fonts, null, path, _ => _sprite,
                    PsdTmpRenderingMode.OuterOutline, null, null, null, null, assets, true)
                : PsdTmpPrefabExporter.Export(Plan(), sources, fonts, null, path, _ => _sprite);
            assets.Complete();
            var loaded = PrefabUtility.LoadPrefabContents(result.AssetPath);
            try
            {
                var texts = loaded.GetComponentsInChildren<TextMeshProUGUI>(true);
                Assert.That(texts.Length, Is.EqualTo(3));
                Assert.That(texts.All(t => t.font == texts[0].font && t.fontSharedMaterial == texts[0].fontSharedMaterial), Is.True);
                Assert.That(loaded.GetComponentsInChildren<UnityEngine.UI.Image>(true), Is.Empty);
                Assert.That(result.TextLayers, Is.EqualTo(3));
                Assert.That(result.TextComponents, Is.EqualTo(3));
                Assert.That(result.ImageCount, Is.Zero);
                var host = loaded.transform.Find("Content");
                Assert.That(host, Is.Not.Null);
                if (formal) Assert.That(((RectTransform)host).anchorMax, Is.EqualTo(Vector2.one));
                Assert.That(host.GetChild(0).name, Is.EqualTo("Slot"));
                Assert.That(host.GetChild(0).gameObject.activeSelf, Is.False);
                Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(_folder + "/Text Parts/Slot.prefab").GetComponentsInChildren<Canvas>(true), Is.Empty);
            }
            finally { PrefabUtility.UnloadPrefabContents(loaded); }
        }

        [Test]
        public void TmpFailureRollsBackOnlyNewAssetsAndPreservesExistingMaterialFolder()
        {
            AssetDatabase.CreateFolder(_folder, "Broken Materials");
            var font = TMP_Settings.defaultFontAsset;
            var style = new PsdTextStyle("Known", 18, false, 0, new PsdTextColor(1, 1, 1, 1), 0, new PsdTextColor(0, 0, 0, 1));
            var text = new PsdTextSource(11, "A", 10, 25, PsdTextAlignment.Left, new[] { new PsdTextSourceSpan(0, 1, style) });
            Assert.Throws<IOException>(() => PsdTmpPrefabExporter.Export(Plan(), new Dictionary<int, PsdTextSource> { { 11, text } },
                new Dictionary<string, TMP_FontAsset> { { "Known", font } }, null, _folder + "/Broken.prefab", _ => _sprite));
            Assert.That(File.Exists(_folder + "/Broken.prefab"), Is.False);
            Assert.That(AssetDatabase.IsValidFolder(_folder + "/Broken Parts"), Is.False);
            Assert.That(AssetDatabase.IsValidFolder(_folder + "/Broken Materials"), Is.True);
            Assert.That(AssetDatabase.LoadAssetAtPath<Texture2D>(_folder + "/Sprites.asset"), Is.Not.Null);
        }

        [Test]
        public void RejectedSourceTextCannotProduceEmptyReusablePartAndAllNewAssetsRollBack()
        {
            Assert.Throws<InvalidOperationException>(() => PsdTmpPrefabExporter.Export(Plan(),
                new Dictionary<int, PsdTextSource>(), new Dictionary<string, TMP_FontAsset>(), null,
                _folder + "/Rejected.prefab", _ => _sprite, rejectedLayers: new Dictionary<int, string> { { 11, "不支持的文本" } }));
            Assert.That(Directory.GetFiles(_folder, "*.prefab", SearchOption.AllDirectories), Is.Empty);
            Assert.That(Directory.GetDirectories(_folder, "Rejected*"), Is.Empty);
            Assert.That(AssetDatabase.LoadAssetAtPath<Texture2D>(_folder + "/Sprites.asset"), Is.Not.Null);
        }
    }
}
