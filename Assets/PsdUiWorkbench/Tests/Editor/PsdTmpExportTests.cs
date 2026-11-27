using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using PsdUiWorkbench.TextRuntime;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.TextCore.LowLevel;
using TextCoreLookupFlags = UnityEngine.TextCore.LowLevel.FontFeatureLookupFlags;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdTmpExportTests
    {
        private static PsdTextStyle Style(string font) => new PsdTextStyle(font, 30, true, 100, new PsdTextColor(0.3f, 0.4f, 0.5f, 1), 3, new PsdTextColor(0, 0, 0, 0.8f));

        [Test]
        public void PlannerPreservesFractionalBaselineAndNormalizesMixedFont()
        {
            var known = Style("Known"); var missing = Style("Missing");
            var source = new PsdTextSource(7, "1/2", 125.25f, 223.75f, PsdTextAlignment.Center,
                new[] {new PsdTextSourceSpan(0, 1, known), new PsdTextSourceSpan(1, 1, missing), new PsdTextSourceSpan(2, 1, known)});
            var plan = PsdTextLayoutPlanner.Build(source, new PixelRect(100, 200, 100, 40), new HashSet<string> {"Known"});
            Assert.That(plan.BaselineX, Is.EqualTo(-24.75f));
            Assert.That(plan.BaselineY, Is.EqualTo(-3.75f));
            Assert.That(plan.Runs.Select(r => r.Text), Is.EqualTo(new[] { "1/2" }));
            Assert.That(plan.Runs.Single().IsPlaceholder, Is.False);
            Assert.That(plan.Runs.Single().Style.FontKey, Is.EqualTo("Known"));
            Assert.That(plan.Runs.Single().Style.FontSize, Is.EqualTo(30));
            Assert.That(plan.Runs.Single().Style.StrokePixels, Is.EqualTo(3));
            Assert.That(source.Spans[1].Style.FontKey, Is.EqualTo("Missing"));
            Assert.That(source.Spans[1].Style.FontSize, Is.EqualTo(30));
        }

        [Test]
        public void SourceRejectsGapsOverlapsAndSplitSurrogates()
        {
            Assert.Throws<ArgumentException>(() => new PsdTextSource(1, "AB", 0, 0, PsdTextAlignment.Left, new[] {new PsdTextSourceSpan(1, 1, Style("Known"))}));
            Assert.Throws<ArgumentException>(() => new PsdTextSource(1, "A😀B", 0, 0, PsdTextAlignment.Left,
                new[] {new PsdTextSourceSpan(0, 2, Style("Known")), new PsdTextSourceSpan(2, 2, Style("Known"))}));
            Assert.Throws<ArgumentException>(() => new PsdTextSource(1, "A\rB", 0, 0, PsdTextAlignment.Left, new[] {new PsdTextSourceSpan(0, 3, Style("Known"))}));
        }

        [Test]
        public void MulticolorTextKeepsLiteralTmpTagsAndEscapeSequences()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("TMP 排版需要真实图形设备。");
            var font = TMP_Settings.defaultFontAsset;
            var root = new GameObject("Colors", typeof(RectTransform), typeof(Canvas));
            try
            {
                const string raw = @"A<b>\n\u003Csize=200>\U0000003Cbr></b></noparse><br>B";
                var bounds = new PixelRect(0, 0, 400, 100);
                var white = new PsdTextStyle("Known", 30, false, 0, PsdTextColor.White, 0, PsdTextColor.White);
                var green = new PsdTextStyle("Known", 30, false, 0, new PsdTextColor(0, 1, 0, 1), 0, PsdTextColor.White);
                var source = new PsdTextSource(7, raw, 0, 30, PsdTextAlignment.Left,
                    new[] { new PsdTextSourceSpan(0, 1, white), new PsdTextSourceSpan(1, raw.Length - 1, green) });
                var plan = PsdTextLayoutPlanner.Build(source, bounds, new HashSet<string> { "Known" });
                Assert.That(plan.Runs.Single().Text, Is.EqualTo(raw));
                var rect = (RectTransform)root.transform;
                rect.sizeDelta = new Vector2(bounds.Width, bounds.Height);
                var text = PsdTmpTextBuilder.Build(rect, plan, _ => font, (_, _, _) => font.material).Single();
                var characters = text.textInfo.characterInfo.Take(text.textInfo.characterCount).ToArray();
                Assert.That(new string(characters.Select(c => c.character).ToArray()), Is.EqualTo(raw));
                Assert.That(characters[0].color, Is.EqualTo(new Color32(255, 255, 255, 255)));
                Assert.That(characters.Skip(1).All(c => c.color.Equals(new Color32(0, 255, 0, 255))), Is.True);
            }
            finally { UnityEngine.Object.DestroyImmediate(root); }
        }

        [Test]
        public void BuffDescriptionExportsOneEditableColoredTmpWithSameFontMissingGlyph()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("TMP 排版需要真实图形设备。");
            const string original = "Assets/Psd/战斗-buff界面.psd";
            const int id = 1978;
            string folder = "Assets/PsdUiWorkbench/Tests/TmpDescription_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            string copy = folder + "/Description.psd";
            try
            {
                File.Copy(original, copy);
                AssetDatabase.ImportAsset(copy, ImportAssetOptions.ForceSynchronousImport);
                AssetDatabase.SetImporterOverride<WorkbenchPsdImporter>(copy);
                var importer = (WorkbenchPsdImporter)AssetImporter.GetAtPath(copy);
                importer.textureType = TextureImporterType.Sprite;
                importer.spriteImportMode = SpriteImportMode.Multiple;
                importer.useMosaicMode = true;
                importer.SaveAndReimport();
                string guid = AssetDatabase.AssetPathToGUID(copy);
                var document = new UnityPsdDocumentSource().Load(guid).Document;
                var keep = new HashSet<int>();
                for (var node = document.Find(id); node != null; node = node.ParentId is int parent ? document.Find(parent) : null)
                    keep.Add(node.Id);
                var names = new PsdNodeNameState(new Dictionary<int, string> { [id] = "TMTxt_DescriptionText" });
                var result = PsdTextPrefabExport.ExportWithGeneratedTextAssets(guid, new PsdVisibilityState(), folder + "/Description.prefab",
                    PsdTmpRenderingMode.OuterOutline, new PsdExportState(document.Nodes.Where(node => !keep.Contains(node.Id)).Select(node => node.Id)),
                    names, new PsdPrefabReuseState(), null, null, null,
                    new PsdGeneratedTextAssetFolders(folder + "/Fonts", folder + "/Materials"), true);
                Assert.That(result.SkippedTextLayers, Is.Zero, result.Diagnostic);
                Assert.That(result.Diagnostic, Does.Contain("TMTxt_DescriptionText").And.Contain("U+3002"));
                Assert.That(result.TextComponents, Is.EqualTo(1));
                Assert.That(result.ImageCount, Is.Zero, "文字不能回退到 Sprite。");

                var root = PrefabUtility.LoadPrefabContents(result.AssetPath);
                try
                {
                    var text = root.GetComponentsInChildren<TextMeshProUGUI>(true).Single();
                    Assert.That(text.name, Is.EqualTo("TMTxt_DescriptionText"));
                    Assert.That(text.richText, Is.True);
                    Assert.That(text.text, Does.Contain("。"));
                    Assert.That(text.font.name, Does.Contain("Toxia").IgnoreCase);
                    Assert.That(text.font.characterLookupTable[0x3002].glyphIndex,
                        Is.EqualTo(text.font.characterLookupTable['?'].glyphIndex));
                    Assert.That(text.font.fallbackFontAssetTable, Is.Null.Or.Empty);
                    text.ForceMeshUpdate(true, true);
                    var chars = text.textInfo.characterInfo.Take(text.textInfo.characterCount).ToArray();
                    Assert.That(new string(chars.Select(c => c.character).ToArray()),
                        Is.EqualTo("Throw a Molotov \nexplodes on impa\ndealing fire dam\nand creating a f\nzone。"));
                    Assert.That(chars.Where(c => c.isVisible).All(c => c.fontAsset == text.font), Is.True);
                    int highlight = Array.FindIndex(chars, c => c.character == 'f');
                    Assert.That(chars[highlight].color, Is.EqualTo(new Color32(248, 58, 12, 255)));
                    Assert.That(chars[0].color, Is.EqualTo(new Color32(17, 32, 37, 255)));
                    Assert.That(text.textInfo.lineCount, Is.EqualTo(5));
                }
                finally { PrefabUtility.UnloadPrefabContents(root); }
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void NativeBuffArcExportsAndRebuildsEditableMeshAfterPrefabReadback(bool exportPng)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("TMP 排版需要真实图形设备。");
            const string original = "Assets/Psd/战斗-buff界面.psd";
            const string parent = "Assets/PsdUiWorkbench/Tests";
            const int layerId = 1563;
            string leaf = "TmpArc_" + Guid.NewGuid().ToString("N");
            string folder = parent + "/" + leaf;
            AssetDatabase.CreateFolder(parent, leaf);
            string copy = folder + "/Arc.psd";
            try
            {
                File.Copy(original, copy);
                AssetDatabase.ImportAsset(copy, ImportAssetOptions.ForceSynchronousImport);
                AssetDatabase.SetImporterOverride<WorkbenchPsdImporter>(copy);
                var importer = (WorkbenchPsdImporter)AssetImporter.GetAtPath(copy);
                importer.textureType = TextureImporterType.Sprite;
                importer.spriteImportMode = SpriteImportMode.Multiple;
                importer.useMosaicMode = true;
                importer.SaveAndReimport();
                string guid = AssetDatabase.AssetPathToGUID(copy);
                var doc = new UnityPsdDocumentSource().Load(guid).Document;
                var image = doc.DrawNodes.First(n => n.SourceKind == PsdLayerKind.NonText && !n.IsGroup);
                var keep = new HashSet<int>();
                foreach (int id in new[] { layerId, image.Id })
                    for (var n = doc.Find(id); n != null; n = n.ParentId is int pid ? doc.Find(pid) : null) keep.Add(n.Id);
                Assert.That(keep, Does.Contain(layerId));
                var names = new PsdNodeNameState(new Dictionary<int, string> { [layerId] = "ArcLabel" });
                var images = exportPng ? new PsdImageExportOptions
                {
                    ImageRoot = folder + "/Images", CommonRoot = folder + "/Common", DocumentFolder = "Fixture",
                    // 原稿另有调整层；此用例仅验证图片路径与 TMP 独立，不用该图验证 PNG 合成。
                    AllowUnverifiedEffects = true,
                    NodeSettings = new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
                        { [image.Id] = new PsdImageNodeSettings("ui_bg_arc_fixture") })
                } : null;
                var result = PsdTextPrefabExport.ExportWithGeneratedTextAssets(guid, new PsdVisibilityState(), folder + "/Arc.prefab",
                    PsdTmpRenderingMode.OuterOutline, new PsdExportState(doc.Nodes.Where(n => !keep.Contains(n.Id)).Select(n => n.Id)),
                    names, new PsdPrefabReuseState(), images,
                    null, null, new PsdGeneratedTextAssetFolders(folder + "/Fonts", folder + "/Materials"), true);
                Assert.That(result.SkippedTextLayers, Is.Zero, result.Diagnostic);
                Assert.That(result.ImageCount, Is.EqualTo(1), "普通图片仍导出，文字不能兜底为图片。");
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath);
                var sprite = prefab.GetComponentsInChildren<UnityEngine.UI.Image>(true).Single().sprite;
                Assert.That(AssetDatabase.GetAssetPath(sprite), Does.EndWith(exportPng ? ".png" : ".psd"));
                var preview = EditorSceneManager.NewPreviewScene();
                try
                {
                    var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, preview);
                    var label = instance.GetComponentsInChildren<TextMeshProUGUI>(true).Single();
                    var arc = label.GetComponent<PsdTmpArc>();
                    Assert.That(arc, Is.Not.Null, result.Diagnostic);
                    Assert.That(label.text, Is.EqualTo("Molotov IV"));
                    Assert.That(label.rectTransform.localRotation, Is.EqualTo(Quaternion.identity));
                    Assert.That(label.rectTransform.localScale, Is.EqualTo(Vector3.one));
                    Assert.That(label.fontSharedMaterial.shader.name, Is.EqualTo(PsdTmpOuterStroke.UserShaderName));
                    for (Transform t = label.transform; t != null; t = t.parent) t.gameObject.SetActive(true);
                    Vector3[] Vertices()
                    {
                        label.ForceMeshUpdate(true, true);
                        return label.mesh.vertices;
                    }
                    var curved = Vertices();
                    Assert.That(curved, Is.EqualTo(Vertices()), "反复重建不能累积变形。");
                    arc.enabled = false;
                    var flat = Vertices();
                    Assert.That(curved.Zip(flat, Vector3.Distance).Max(), Is.GreaterThan(1));
                    arc.enabled = true;
                    Assert.That(Vertices(), Is.EqualTo(curved), "重新启用须恢复原弧形。");
                    label.text = "Molotov";
                    Canvas.ForceUpdateCanvases();
                    var edited = label.mesh.vertices;
                    Assert.That(label.textInfo.characterCount, Is.EqualTo(7));
                    arc.enabled = false;
                    var editedFlat = Vertices();
                    Assert.That(edited.Zip(editedFlat, Vector3.Distance).Max(), Is.GreaterThan(1), "改字应在同一 TMP 上重算弧形。");
                }
                finally { EditorSceneManager.ClosePreviewScene(preview); }
                Assert.That(File.ReadAllBytes(copy), Is.EqualTo(File.ReadAllBytes(original)));
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }

        [Test]
        public void RealBackpackPsdExportsTextOnTheLayerAndKeepsMixedPrefixCompatible()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("TMP 排版需要真实图形设备。");
            const string guid = "e50fcc91117196040b1e1ed08ca0eaf5";
            const string parent = "Assets/PsdUiWorkbench/Tests";
            string leaf = "TmpBackpack_" + Guid.NewGuid().ToString("N");
            string folder = parent + "/" + leaf;
            var document = new UnityPsdDocumentSource().Load(guid).Document;
            Assert.That(document?.Find(3525), Is.Not.Null, "背包 PSD 必须保留用于回归的标题图层。");
            var names = new PsdNodeNameState(new Dictionary<int, string>
            {
                [3525] = "TMTxt_Title",
                [3291] = "TMTxt_Tf_Value",
                [3286] = "CloseHint"
            });
            var visibility = new PsdVisibilityState(false, new[] { 3286 });
            var plan = PsdPrefabPlanner.Build(document, visibility, new PsdExportState(), names);
            AssetDatabase.CreateFolder(parent, leaf);
            try
            {
                var result = PsdTextPrefabExport.ExportWithGeneratedTextAssets(guid, visibility, folder + "/Backpack.prefab",
                    PsdTmpRenderingMode.OuterOutline, new PsdExportState(), names, new PsdPrefabReuseState(), null, null, null,
                    new PsdGeneratedTextAssetFolders(folder + "/Fonts", folder + "/Materials"), true);
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath);
                var content = (RectTransform)prefab.transform.Find("Content");
                Assert.That(content, Is.Not.Null);
                Assert.That(prefab.transform.childCount, Is.EqualTo(1));
                Assert.That(prefab.activeSelf, Is.True);
                Assert.That(content.gameObject.activeSelf, Is.False);
                Assert.That(content.anchorMin, Is.EqualTo(Vector2.zero));
                Assert.That(content.anchorMax, Is.EqualTo(Vector2.one));
                Assert.That(content.offsetMin, Is.EqualTo(Vector2.zero));
                Assert.That(content.offsetMax, Is.EqualTo(Vector2.zero));
                Assert.That(result.Artifact.Manifest.ContentContainerIndices, Is.EqualTo(new[] { 0 }));
                Assert.That(prefab.GetComponent<UnityEngine.UI.CanvasScaler>().referenceResolution, Is.EqualTo(new Vector2(plan.Width, plan.Height)));
                Transform FindLayer(int id)
                {
                    Transform current = prefab.transform;
                    var entry = result.Artifact.Manifest.Entries.Single(item => item.LayerId == id);
                    foreach (int index in entry.ContainerIndices) current = current.GetChild(index);
                    return current;
                }
                foreach (int id in new[] { 3525, 3286 })
                {
                    var layer = (RectTransform)FindLayer(id);
                    var node = plan.Nodes.Single(item => item.Id == id);
                    var text = layer.GetComponent<TextMeshProUGUI>();
                    Assert.That(text, Is.Not.Null, node.Name + " 应直接挂 TMP。");
                    Assert.That(layer.name, Is.EqualTo(node.Name));
                    Assert.That(layer.childCount, Is.Zero);
                    Assert.That(layer.gameObject.activeSelf, Is.EqualTo(node.ActiveSelf));
                    Assert.That(layer.sizeDelta, Is.EqualTo(new Vector2(node.Bounds.Width, node.Bounds.Height)));
                    Assert.That(Vector2.Distance(layer.anchoredPosition, new Vector2(node.LocalX, node.LocalY)), Is.LessThan(0.0001f));
                    Assert.That(EditorUtility.IsPersistent(text.font), Is.True);
                    Assert.That(EditorUtility.IsPersistent(text.fontSharedMaterial), Is.True);
                }
                var mixed = FindLayer(3291);
                Assert.That(mixed.name, Is.EqualTo("TMTxt_Tf_Value"));
                Assert.That(mixed.GetComponent<TextMeshProUGUI>(), Is.Null);
                Assert.That(mixed.GetComponentsInChildren<TextMeshProUGUI>(true), Has.Length.EqualTo(1));
                var preview = EditorSceneManager.NewPreviewScene();
                try
                {
                    var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, preview);
                    var title = instance.GetComponentsInChildren<TextMeshProUGUI>(true).Single(value => value.name == "TMTxt_Title");
                    var close = instance.GetComponentsInChildren<TextMeshProUGUI>(true).Single(value => value.name == "CloseHint");
                    Assert.That(title.gameObject.activeInHierarchy, Is.False);
                    instance.transform.Find("Content").gameObject.SetActive(true);
                    Assert.That(title.gameObject.activeInHierarchy, Is.True);
                    Assert.That(close.gameObject.activeSelf, Is.False);
                }
                finally { EditorSceneManager.ClosePreviewScene(preview); }
                // 读回独立实例，防止测试误用导出过程留在内存中的字对查找表。
                string savedFontPath = AssetDatabase.GetAssetPath(FindLayer(3525).GetComponent<TextMeshProUGUI>().font);
                string readbackPath = folder + "/KerningReadback.asset";
                Assert.That(AssetDatabase.CopyAsset(savedFontPath, readbackPath), Is.True);
                var readback = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(readbackPath);
                Assert.That(readback, Is.Not.Null);
                const float fontSize = 34, spacing = 5.5f;
                var pair = MeasurePair(readback, "AV", fontSize, spacing);
                // TOXIA 源字体的 AV 调整量为 -90 / 1000 em。
                Assert.That(pair.kerningEffect, Is.EqualTo(-90f * fontSize / 1000).Within(0.001f),
                    "导出和读回均须保留 AV 原有的字偶距数值");
                Assert.That(pair.spacingEffect, Is.EqualTo(fontSize * spacing / 100).Within(0.001f),
                    "开启 kern 时仍应应用字符间距");
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }

        private static (float kerningEffect, float spacingEffect) MeasurePair(TMP_FontAsset font, string pair,
            float fontSize, float spacing)
        {
            var preview = EditorSceneManager.NewPreviewScene();
            Material material = null;
            GameObject root = null;
            try
            {
                root = new GameObject("字距回归", typeof(RectTransform), typeof(Canvas));
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root, preview);
                root.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
                var node = new GameObject("字对", typeof(RectTransform), typeof(TextMeshProUGUI));
                node.SetActive(false);
                node.transform.SetParent(root.transform, false);
                ((RectTransform)node.transform).sizeDelta = new Vector2(512, 96);
                var text = node.GetComponent<TextMeshProUGUI>();
                material = new Material(font.material);
                text.fontSharedMaterial = material;
                text.font = font;
                text.text = pair;
                text.fontSize = fontSize;
                text.enableAutoSizing = false;
                text.textWrappingMode = TextWrappingModes.NoWrap;
                text.alignment = TextAlignmentOptions.BaselineLeft;
                node.SetActive(true);

                float Measure(bool kerning, float characterSpacing)
                {
                    text.fontFeatures = kerning
                        ? new List<UnityEngine.TextCore.OTL_FeatureTag> { UnityEngine.TextCore.OTL_FeatureTag.kern }
                        : new List<UnityEngine.TextCore.OTL_FeatureTag>();
                    text.characterSpacing = characterSpacing;
                    text.ForceMeshUpdate(true, true);
                    var characters = text.textInfo.characterInfo;
                    Assert.That(text.textInfo.characterCount, Is.EqualTo(2));
                    Assert.That(characters[0].fontAsset, Is.EqualTo(font));
                    Assert.That(characters[1].fontAsset, Is.EqualTo(font));
                    return characters[1].origin - characters[0].origin;
                }

                float unkerned = Measure(false, 0), kerned = Measure(true, 0);
                return (kerned - unkerned, Measure(true, spacing) - kerned);
            }
            finally
            {
                if (root != null) UnityEngine.Object.DestroyImmediate(root);
                if (material != null) UnityEngine.Object.DestroyImmediate(material);
                EditorSceneManager.ClosePreviewScene(preview);
            }
        }

        [Test]
        public void ImportedKerningRepairsSpacingOnlyForRecordsWithUnknownFlags()
        {
            const string sourcePath = "Assets/AAGame/UI/Fonts/Toxia_FRE.ttf";
            var source = AssetDatabase.LoadAssetAtPath<Font>(sourcePath);
            Assert.That(source, Is.Not.Null, sourcePath);
            var font = TMP_FontAsset.CreateFontAsset(source, 96, 24, GlyphRenderMode.SDFAA, 512, 512,
                AtlasPopulationMode.Dynamic, false);
            Assert.That(font, Is.Not.Null);
            try
            {
                Assert.That(font.TryAddCharacters("AV", out string missing, false), Is.True, missing);
                font.atlasPopulationMode = AtlasPopulationMode.Static;
                uint a = font.characterLookupTable['A'].glyphIndex;
                uint v = font.characterLookupTable['V'].glyphIndex;
                const TextCoreLookupFlags unknown = (TextCoreLookupFlags)0x40000000;
                const TextCoreLookupFlags ignoreSpacing = TextCoreLookupFlags.IgnoreSpacingAdjustments;
                const float fontSize = 34, spacing = 5.5f, adjustment = -9;
                GlyphPairAdjustmentRecord Pair(uint first, uint second, TextCoreLookupFlags flags) =>
                    new GlyphPairAdjustmentRecord(new GlyphAdjustmentRecord(first, new GlyphValueRecord { xAdvance = adjustment }),
                        new GlyphAdjustmentRecord(second, default)) { featureLookupFlags = flags };
                font.fontFeatureTable.glyphPairAdjustmentRecords = new List<GlyphPairAdjustmentRecord>
                {
                    Pair(a, v, unknown | ignoreSpacing),
                    Pair(v, a, ignoreSpacing)
                };
                font.ReadFontAssetDefinition();
                var before = MeasurePair(font, "AV", fontSize, spacing);
                Assert.That(before.kerningEffect, Is.LessThan(-0.1f));
                Assert.That(before.spacingEffect, Is.Zero.Within(0.001f));

                Assert.That(PsdTextPrefabExport.RepairImportedKerningSpacing(font), Is.EqualTo(1));
                var corrected = MeasurePair(font, "AV", fontSize, spacing);
                var intentional = MeasurePair(font, "VA", fontSize, spacing);
                Assert.That(corrected.kerningEffect, Is.EqualTo(before.kerningEffect).Within(0.001f));
                Assert.That(corrected.spacingEffect, Is.EqualTo(fontSize * spacing / 100).Within(0.001f));
                Assert.That(intentional.kerningEffect, Is.EqualTo(before.kerningEffect).Within(0.001f));
                Assert.That(intentional.spacingEffect, Is.Zero.Within(0.001f), "不能清除合法的字距抑制标记");
                Assert.That(PsdTextPrefabExport.RepairImportedKerningSpacing(font), Is.Zero, "重复处理不能再次修改字库");
            }
            finally
            {
                var material = font.material;
                var atlases = font.atlasTextures;
                UnityEngine.Object.DestroyImmediate(font);
                UnityEngine.Object.DestroyImmediate(material);
                foreach (var atlas in atlases) UnityEngine.Object.DestroyImmediate(atlas);
            }
        }

        [TestCase(656, 656, 637, 637, 655, 655, true, TestName = "MultilineKerning_FollowsSavedOriginal")]
        [TestCase(638, 638, 637, 637, 655, 655, false, TestName = "MultilineKerning_KeepsKernForRecomposedSource")]
        [TestCase(656, 638, 637, 637, 655, 655, false, TestName = "MultilineKerning_DoesNotSwitchWhenLinesDisagree")]
        [TestCase(656, 656, 654, 654, 655, 655, false, TestName = "MultilineKerning_DoesNotSwitchWhenBothAreClose")]
        [TestCase(656, 656, 626, 626, 640, 640, false, TestName = "MultilineKerning_DoesNotSwitchWhenNeitherFits")]
        public void MultilineKerningRequiresOneChoiceToFitEveryLine(int a, int b, int onA, int onB, int offA, int offB, bool expected)
        {
            Assert.That(PsdTmpKerningEvidence.PreferWithoutKerning(new[] { a, b }, new[] { onA, onB }, new[] { offA, offB }),
                Is.EqualTo(expected));
        }

        [Test]
        public void MultilineExportChoosesKerningFromSavedGlyphsAndLeavesSubstitutedTextAlone()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("字面测量需要真实图形设备。");
            const string source = "Assets/Psd/战斗-紧急撤离 - 副本.psd";
            const string parent = "Assets/PsdUiWorkbench/Tests";
            string leaf = "TmpMultilineKerning_" + Guid.NewGuid().ToString("N");
            string folder = parent + "/" + leaf;
            string psd = folder + "/Original.psd";
            var sourceBytes = File.ReadAllBytes(source);
            AssetDatabase.CreateFolder(parent, leaf);
            try
            {
                File.Copy(source, psd);
                AssetDatabase.ImportAsset(psd, ImportAssetOptions.ForceSynchronousImport);
                AssetDatabase.SetImporterOverride<WorkbenchPsdImporter>(psd);
                var importer = (WorkbenchPsdImporter)AssetImporter.GetAtPath(psd);
                importer.textureType = TextureImporterType.Sprite;
                importer.spriteImportMode = SpriteImportMode.Multiple;
                importer.useMosaicMode = true;
                using (var settings = new SerializedObject(importer))
                {
                    settings.FindProperty("m_ImportHiddenLayers").boolValue = true;
                    settings.ApplyModifiedPropertiesWithoutUndo();
                }
                importer.SaveAndReimport();
                string guid = AssetDatabase.AssetPathToGUID(psd);
                var loaded = new UnityPsdDocumentSource().Load(guid);
                Assert.That(loaded.Document, Is.Not.Null, loaded.Diagnostic);
                var names = new PsdNodeNameState(new Dictionary<int, string> { [1585] = "Notice", [1612] = "Quit" });
                var keep = new HashSet<int>();
                foreach (int id in new[] { 1585, 1612 })
                    for (var node = loaded.Document.Find(id); node != null;
                        node = node.ParentId.HasValue ? loaded.Document.Find(node.ParentId.Value) : null)
                        keep.Add(node.Id);
                var exportState = new PsdExportState(loaded.Document.Nodes.Where(n => !keep.Contains(n.Id)).Select(n => n.Id));
                var result = PsdTextPrefabExport.ExportWithGeneratedTextAssets(guid, new PsdVisibilityState(),
                    folder + "/Result.prefab", PsdTmpRenderingMode.OuterOutline, exportState, names, new PsdPrefabReuseState(),
                    null, null, null, new PsdGeneratedTextAssetFolders(folder + "/Fonts", folder + "/Materials"), true);
                Assert.That(result.TextComponents, Is.EqualTo(2), result.Diagnostic);
                Assert.That(AssetDatabase.CopyAsset(result.AssetPath, folder + "/Readback.prefab"), Is.True);
                var readback = AssetDatabase.LoadAssetAtPath<GameObject>(folder + "/Readback.prefab");
                var texts = readback.GetComponentsInChildren<TextMeshProUGUI>(true);
                const UnityEngine.TextCore.OTL_FeatureTag kern = UnityEngine.TextCore.OTL_FeatureTag.kern;
                var notice = texts.Single(t => t.name == "Notice");
                var quit = texts.Single(t => t.name == "Quit");
                Assert.That(notice.text, Is.EqualTo("Battery fully charged Emergency Em\nBattery fully charged Emergency Em\n"));
                Assert.That(notice.fontSize, Is.EqualTo(34));
                Assert.That(notice.characterSpacing, Is.EqualTo(5.5f));
                Assert.That(notice.fontFeatures.Contains(kern), Is.False, "原稿两行均为 656 px，不能选择 637 px 的度量字偶距。");
                Assert.That(quit.text, Does.EndWith("quit the game？"));
                Assert.That(quit.font.characterLookupTable[0xFF1F].glyphIndex,
                    Is.EqualTo(quit.font.characterLookupTable['?'].glyphIndex));
                Assert.That(quit.fontFeatures.Contains(kern), Is.True, "非原字形不参与像素字偶距对照。");
                Assert.That(File.ReadAllBytes(source), Is.EqualTo(sourceBytes));
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }

        [Test]
        public void EmergencyEvacuationExportsAllTextWithoutChangingTheSource()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("TMP 排版需要真实图形设备。");
            const string source = "Assets/Psd/战斗-紧急撤离.psd";
            const string parent = "Assets/PsdUiWorkbench/Tests";
            string leaf = "TmpEvacuation_" + Guid.NewGuid().ToString("N");
            string folder = parent + "/" + leaf;
            string copy = folder + "/Evacuation.psd";
            var names = new PsdNodeNameState(new Dictionary<int, string>
            {
                [1426] = "TMTxt_EmergencyEvacTitle", [1585] = "TMTxt_EvacuateNotice",
                [1611] = "TMTxt_PromptTitle", [1612] = "TMTxt_QuitConfirmMessage"
            });
            AssetDatabase.CreateFolder(parent, leaf);
            try
            {
                Assert.That(AssetDatabase.CopyAsset(source, copy), Is.True);
                Assert.That(AssetImporter.GetAtPath(copy), Is.InstanceOf<WorkbenchPsdImporter>());
                byte[] input = File.ReadAllBytes(copy);
                string guid = AssetDatabase.AssetPathToGUID(copy);
                var document = new UnityPsdDocumentSource().Load(guid).Document;
                var result = PsdTextPrefabExport.ExportWithGeneratedTextAssets(guid, new PsdVisibilityState(),
                    folder + "/Evacuation.prefab", PsdTmpRenderingMode.OuterOutline, new PsdExportState(), names,
                    new PsdPrefabReuseState(), null, null, null, new PsdGeneratedTextAssetFolders(folder + "/Fonts", folder + "/Materials"), true);
                Assert.That(result.SkippedTextLayers, Is.Zero, result.Diagnostic);
                Assert.That(result.TextComponents, Is.EqualTo(9), result.Diagnostic);
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath);
                var texts = prefab.GetComponentsInChildren<TextMeshProUGUI>(true);
                TextMeshProUGUI Text(string name) => texts.Single(text => text.name == name);
                Assert.That(Text("TMTxt_EmergencyEvacTitle").text, Is.EqualTo("Emergency Evac"));
                Assert.That(Text("TMTxt_PromptTitle").text, Is.EqualTo("Prompt"));
                var confirm = Text("TMTxt_QuitConfirmMessage");
                Assert.That(confirm.text, Is.EqualTo("Are you sure you want to \nquit the game？"));
                Assert.That(confirm.font.characterLookupTable[0xFF1F].glyphIndex,
                    Is.EqualTo(confirm.font.characterLookupTable['?'].glyphIndex));
                Assert.That(Text("TMTxt_EvacuateNotice").text, Is.EqualTo("Battery fully charged Emergency Em\nBattery fully charged Emergency Em\n"));
                var scene = EditorSceneManager.NewPreviewScene();
                try
                {
                    var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefab, scene);
                    var components = instance.GetComponentsInChildren<TextMeshProUGUI>(true);
                    foreach (var sample in new[] { (Id: 1426, Name: "TMTxt_EmergencyEvacTitle", Y: 717.93365f, Step: 0f),
                        (Id: 1585, Name: "TMTxt_EvacuateNotice", Y: 1265.3357f, Step: 43.2f),
                        (Id: 1611, Name: "TMTxt_PromptTitle", Y: 717.93365f, Step: 0f),
                        (Id: 1612, Name: "TMTxt_QuitConfirmMessage", Y: 1003.3357f, Step: 55.2f) })
                    {
                        var tmp = components.Single(item => item.name == sample.Name);
                        Transform layer = instance.transform;
                        foreach (int childIndex in result.Artifact.Manifest.Entries.Single(e => e.LayerId == sample.Id).ContainerIndices)
                            layer = layer.GetChild(childIndex);
                        tmp.ForceMeshUpdate(true, true);
                        Assert.That(tmp.textInfo.characterCount, Is.GreaterThan(0), sample.Name);
                        float y = tmp.textInfo.characterInfo[0].baseLine;
                        var actual = layer.InverseTransformPoint(tmp.transform.TransformPoint(new Vector3(0, y, 0)));
                        var bounds = document.Find(sample.Id).Bounds;
                        Assert.That(actual.y, Is.EqualTo(bounds.Y + bounds.Height / 2 - sample.Y).Within(0.05f), sample.Name);
                        if (sample.Step <= 0) continue;
                        Assert.That(tmp.textInfo.lineCount, Is.GreaterThanOrEqualTo(2), sample.Name);
                        Assert.That(tmp.textInfo.lineInfo[0].baseline - tmp.textInfo.lineInfo[1].baseline,
                            Is.EqualTo(sample.Step).Within(0.05f), sample.Name);
                    }
                }
                finally { EditorSceneManager.ClosePreviewScene(scene); }
                Assert.That(result.Diagnostic, Does.Contain("U+FF1F").And.Contain("U+003F"));
                Assert.That(File.ReadAllBytes(copy), Is.EqualTo(input));
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }

        [Test]
        public void CandidateReloadPreservesLayoutVisibilityReferencesWithoutPlaceholders()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("候选字体构建需要真实图形设备。");
            string folder = "Assets/PsdUiWorkbench/Tests/TmpExport_" + Guid.NewGuid().ToString("N");
            var activeScene = EditorSceneManager.GetActiveScene();
            int previews = EditorSceneManager.previewSceneCount;
            var source = new UnityPsdDocumentSource();
            string guid = AssetDatabase.AssetPathToGUID(PsdTmpCandidateExport.SourcePath);
            var document = source.Load(guid).Document;
            int hiddenParent = document.Find(1091).ParentId.Value;
            var visibility = new PsdVisibilityState(false, new[] {hiddenParent});
            var plan = PsdPrefabPlanner.Build(document, visibility);
            string defaultMaterial = EditorJsonUtility.ToJson(TMP_Settings.defaultFontAsset.material);
            float defaultBoldSpacing = TMP_Settings.defaultFontAsset.boldSpacing;
            try
            {
                var report = PsdTmpCandidateExport.Export(folder, visibility);
                Assert.That(report.textLayers, Is.EqualTo(17)); Assert.That(report.images, Is.EqualTo(32));
                Assert.That(report.textComponents, Is.EqualTo(17)); Assert.That(report.placeholders, Is.Zero);
                Assert.That(report.sourceUnchanged && report.metaUnchanged && report.defaultFontUnchanged && report.visibilityUnchanged, Is.True);
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(report.prefabPath);
                Assert.That(prefab.activeSelf, Is.True); Assert.That(prefab.transform.localScale, Is.EqualTo(Vector3.one));
                var content = prefab.transform.GetChild(0);
                Assert.That(content.gameObject.activeSelf, Is.False);
                var transforms = new Dictionary<int, RectTransform>();
                foreach (var node in plan.Nodes)
                {
                    Transform parent = node.ParentId.HasValue ? transforms[node.ParentId.Value] : content;
                    var rect = (RectTransform)parent.GetChild(node.SiblingIndex); transforms.Add(node.Id, rect);
                    Assert.That(rect.gameObject.activeSelf, Is.EqualTo(node.ActiveSelf));
                    Assert.That(rect.anchoredPosition.x, Is.EqualTo(node.LocalX).Within(0.0001f));
                    Assert.That(rect.anchoredPosition.y, Is.EqualTo(node.LocalY).Within(0.0001f));
                    Assert.That(rect.sizeDelta, Is.EqualTo(new Vector2(node.Bounds.Width, node.Bounds.Height)));
                }
                Assert.That(transforms[1091].gameObject.activeSelf, Is.True);
                Assert.That(transforms[hiddenParent].gameObject.activeSelf, Is.False);
                Assert.That(transforms.ContainsKey(947), Is.False);
                var texts = prefab.GetComponentsInChildren<TextMeshProUGUI>(true);
                Assert.That(texts.Length, Is.EqualTo(17));
                foreach (var text in texts)
                {
                    Assert.That(EditorUtility.IsPersistent(text.font), Is.True); Assert.That(EditorUtility.IsPersistent(text.fontSharedMaterial), Is.True);
                    Assert.That(text.fontSharedMaterial.mainTexture, Is.Not.Null); Assert.That(text.enableAutoSizing, Is.False); Assert.That(text.raycastTarget, Is.False);
                    Assert.That(text.richText, Is.False);
                    Assert.That(text.name, Is.Not.EqualTo("Placeholder"));
                    Assert.That(text.fontSharedMaterial.GetFloat("_OutlineWidth"), Is.GreaterThan(0));
                    int layerId = transforms.Single(pair => pair.Value == text.transform.parent).Key;
                    float tracking = PsdTmpCandidateExport.ReadSources()[layerId].Spans[0].Style.Tracking;
                    Assert.That(text.characterSpacing + text.font.boldSpacing, Is.EqualTo(tracking / 10 + 2.5f).Within(0.0001f));
                }
                var candidateFont = AssetDatabase.LoadAssetAtPath<TMP_FontAsset>(report.fontPath);
                Assert.That(candidateFont.atlasPopulationMode, Is.EqualTo(AtlasPopulationMode.Static));
                Assert.That(candidateFont.sourceFontFile, Is.Null);
                Assert.That(prefab.GetComponentsInChildren<MonoBehaviour>(true).Any(c => c != null && c.GetType().Namespace?.StartsWith("PsdUiWorkbench") == true), Is.False);
                Assert.That(EditorJsonUtility.ToJson(TMP_Settings.defaultFontAsset.material), Is.EqualTo(defaultMaterial));
                Assert.That(TMP_Settings.defaultFontAsset.boldSpacing, Is.EqualTo(defaultBoldSpacing));
                Assert.That(EditorSceneManager.GetActiveScene(), Is.EqualTo(activeScene));
                Assert.That(EditorSceneManager.previewSceneCount, Is.EqualTo(previews));
                Assert.That(CenterOriginDifference(transforms[937].GetComponentInChildren<TextMeshProUGUI>(true),
                    PsdTextLayoutPlanner.Build(PsdTmpCandidateExport.ReadSources()[937], document.Find(937).Bounds, new HashSet<string> {"TOXIA"})), Is.EqualTo(0).Within(0.0001f),
                    "居中宽度应与 TMP 原生排版一致，不应将末尾额外 Tracking 也计入宽度。");

                // 材质目录碰撞时必须保留原目录，不能因失败清理而删除已有内容。
                string collision = report.outputFolder + "/Collision.prefab";
                string existing = report.outputFolder + "/Collision Materials";
                AssetDatabase.CreateFolder(report.outputFolder, "Collision Materials");
                Assert.Throws<System.IO.IOException>(() => PsdTmpPrefabExporter.Export(plan, PsdTmpCandidateExport.ReadSources(),
                    new Dictionary<string, TMP_FontAsset> {{"TOXIA", candidateFont}}, TMP_Settings.defaultFontAsset, collision, source.Resolve));
                Assert.That(AssetDatabase.IsValidFolder(existing), Is.True);
                Assert.That(System.IO.File.Exists(collision), Is.False);
                var second = PsdTmpPrefabExporter.Export(plan, PsdTmpCandidateExport.ReadSources(), new Dictionary<string, TMP_FontAsset> {{"TOXIA", candidateFont}},
                    TMP_Settings.defaultFontAsset, report.prefabPath, source.Resolve);
                Assert.That(second.AssetPath, Is.Not.EqualTo(report.prefabPath));
                Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(report.prefabPath), Is.Not.Null);
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }

        [Test]
        public void GeneratedTextAssetsStayFlatAndRepeatedExportsPreserveExistingReferences()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("SDF 字库构建需要真实图形设备。");
            string folder = "Assets/PsdUiWorkbench/Tests/SharedText_" + Guid.NewGuid().ToString("N");
            var folders = new PsdGeneratedTextAssetFolders(folder + "/Fonts/Generated", folder + "/Materials/Generated");
            string guid = AssetDatabase.AssetPathToGUID("Assets/Psd/战斗-主菜单界面.psd");
            var document = new UnityPsdDocumentSource().Load(guid).Document;
            int sourceId = document.Find(1091).ParentId.Value;
            var reuse = new PsdPrefabReuseState(new[] { new PsdPrefabReuseSource(sourceId, 1, "TitlePart") }, nextKey: 2);
            try
            {
                var first = ExportGenerated(guid, folder + "/Views/First.prefab", folders, reuse: reuse);
                var firstTexts = AssetDatabase.LoadAssetAtPath<GameObject>(first.AssetPath).GetComponentsInChildren<TextMeshProUGUI>(true);
                Assert.That(firstTexts.Length, Is.EqualTo(17));
                Assert.That(firstTexts.Select(text => text.fontSharedMaterial).Distinct().Count(), Is.EqualTo(9),
                    "平铺不能改变现有材质复用阈值。");
                foreach (var text in firstTexts)
                {
                    Assert.That(Path.GetDirectoryName(AssetDatabase.GetAssetPath(text.font)).Replace('\\', '/'), Is.EqualTo(folders.Fonts));
                    Assert.That(Path.GetDirectoryName(AssetDatabase.GetAssetPath(text.fontSharedMaterial)).Replace('\\', '/'), Is.EqualTo(folders.Materials));
                    Assert.That(AssetDatabase.GetAssetPath(text.font.atlasTexture), Is.EqualTo(AssetDatabase.GetAssetPath(text.font)));
                    Assert.That(AssetDatabase.GetAssetPath(text.font.material), Is.EqualTo(AssetDatabase.GetAssetPath(text.font)));
                    Assert.That(Path.GetFileName(AssetDatabase.GetAssetPath(text.font)), Does.Not.Contain("First"));
                    Assert.That(Path.GetFileName(AssetDatabase.GetAssetPath(text.fontSharedMaterial)), Does.Not.Contain("First"));
                }
                string partPath = folder + "/Views/First Parts/TitlePart.prefab";
                var part = AssetDatabase.LoadAssetAtPath<GameObject>(partPath);
                Assert.That(part, Is.Not.Null);
                var childTexts = part.GetComponentsInChildren<TextMeshProUGUI>(true);
                Assert.That(childTexts, Is.Not.Empty, "复用子 Prefab 应保留真实文字。");
                foreach (var text in childTexts)
                    Assert.That(firstTexts.Any(instance => instance.font == text.font &&
                        instance.fontSharedMaterial == text.fontSharedMaterial &&
                        AssetDatabase.GetAssetPath(PrefabUtility.GetCorrespondingObjectFromSource(instance)) == partPath), Is.True);
                var originalFiles = Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                    .ToDictionary(path => path, File.ReadAllBytes);
                var originalFonts = firstTexts.Select(text => text.font).Distinct().ToArray();
                var originalMaterials = firstTexts.Select(text => text.fontSharedMaterial).Distinct().ToArray();
                // 未导入的孤立 .meta 也必须占位，不能只依赖 AssetDatabase 唯一路径。
                string blocked = Path.ChangeExtension(AssetDatabase.GetAssetPath(originalFonts[0]), null) + " 1.asset.meta";
                string blockedMeta = "fileFormatVersion: 2\nguid: " + Guid.NewGuid().ToString("N") + "\n";
                File.WriteAllText(blocked, blockedMeta);
                var second = ExportGenerated(guid, folder + "/Views/First.prefab", folders, requireExactPath: false, reuse: reuse);
                Assert.That(second.AssetPath, Is.Not.EqualTo(first.AssetPath));
                var secondTexts = AssetDatabase.LoadAssetAtPath<GameObject>(second.AssetPath).GetComponentsInChildren<TextMeshProUGUI>(true);
                Assert.That(secondTexts.Length, Is.EqualTo(17));
                Assert.That(secondTexts.Select(text => text.font).Intersect(originalFonts), Is.Empty);
                Assert.That(secondTexts.Select(text => text.fontSharedMaterial).Intersect(originalMaterials), Is.Empty);
                foreach (var pair in originalFiles) Assert.That(File.ReadAllBytes(pair.Key), Is.EqualTo(pair.Value), pair.Key);
                Assert.That(File.ReadAllText(blocked), Is.EqualTo(blockedMeta));
                Assert.That(Directory.GetDirectories(folders.Fonts), Is.Empty);
                Assert.That(Directory.GetDirectories(folders.Materials), Is.Empty);
                Assert.That(Directory.GetFiles(folder + "/Views", "*", SearchOption.AllDirectories)
                    .All(path => path.EndsWith(".prefab") || path.EndsWith(".meta")), Is.True);
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }

        [Test]
        public void GeneratedTextAssetsCreateNoSharedDirectoriesWhenNoTmpIsExported()
        {
            const string sourcePath = "Assets/Psd/战斗-主菜单界面.psd";
            string guid = AssetDatabase.AssetPathToGUID(sourcePath);
            var metadata = AssetDatabase.LoadAllAssetsAtPath(sourcePath).OfType<PsdTextMetadataAsset>().Single().Read();
            var excluded = new PsdExportState(metadata.Sources.Keys.Concat(metadata.RejectedLayers.Keys));
            string folder = "Assets/PsdUiWorkbench/Tests/NoSharedText_" + Guid.NewGuid().ToString("N");
            var folders = new PsdGeneratedTextAssetFolders(folder + "/Shared/Fonts", folder + "/Shared/Materials");
            try
            {
                var result = ExportGenerated(guid, folder + "/Images.prefab", folders, excluded);
                Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath)
                    .GetComponentsInChildren<TextMeshProUGUI>(true), Is.Empty);
                Assert.That(Directory.Exists(folder + "/Shared"), Is.False);
                Assert.That(File.Exists(folder + "/Shared.meta"), Is.False);
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void GeneratedTextAssetsRollBackOnlyOwnedFilesOnFailureOrCancellation(bool cancel)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("SDF 字库构建需要真实图形设备。");
            string folder = "Assets/PsdUiWorkbench/Tests/SharedRollback_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            AssetDatabase.CreateFolder(folder, "Fonts");
            AssetDatabase.CreateFolder(folder, "Materials");
            var folders = new PsdGeneratedTextAssetFolders(folder + "/Fonts", folder + "/Materials");
            string guid = AssetDatabase.AssetPathToGUID("Assets/Psd/战斗-主菜单界面（LevelMenuView）.psd");
            try
            {
                AssetDatabase.CreateAsset(new Material(TMP_Settings.defaultFontAsset.material), folders.Fonts + "/Keep.mat");
                AssetDatabase.CreateAsset(new Material(TMP_Settings.defaultFontAsset.material), folders.Materials + "/Keep.mat");
                var existing = Directory.GetFiles(folder, "*", SearchOption.AllDirectories)
                    .ToDictionary(path => path, File.ReadAllBytes);
                Func<string, float, bool> fault = (_, __) =>
                {
                    if (!Directory.GetFiles(folders.Materials, "*.mat").Any(path => Path.GetFileName(path) != "Keep.mat")) return false;
                    if (cancel) return true;
                    throw new IOException("测试：共享材质写入后失败");
                };
                if (cancel) Assert.Throws<OperationCanceledException>(() => ExportGenerated(guid, folder + "/Failed.prefab", folders, cancel: fault));
                else Assert.Throws<IOException>(() => ExportGenerated(guid, folder + "/Failed.prefab", folders, cancel: fault));
                Assert.That(File.Exists(folder + "/Failed.prefab"), Is.False);
                Assert.That(File.Exists(folder + "/Failed.prefab.meta"), Is.False);
                Assert.That(AssetDatabase.IsValidFolder(folders.Fonts), Is.True);
                Assert.That(AssetDatabase.IsValidFolder(folders.Materials), Is.True);
                Assert.That(Directory.GetFiles(folder, "*", SearchOption.AllDirectories), Is.EquivalentTo(existing.Keys));
                foreach (var pair in existing) Assert.That(File.ReadAllBytes(pair.Key), Is.EqualTo(pair.Value), pair.Key);
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExactGeneratedOutputRejectsOccupiedPrefabOrPartsBeforeCreatingTextAssets(bool parts)
        {
            string folder = "Assets/PsdUiWorkbench/Tests/ExactSharedText_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            string guid = AssetDatabase.AssetPathToGUID("Assets/Psd/战斗-主菜单界面.psd");
            var document = new UnityPsdDocumentSource().Load(guid).Document;
            int sourceId = document.Find(1091).ParentId.Value;
            var reuse = parts ? new PsdPrefabReuseState(new[] { new PsdPrefabReuseSource(sourceId, 1, "TextGroup") }, nextKey: 2) : new PsdPrefabReuseState();
            string occupied = folder + (parts ? "/Exact Parts" : "/Exact.prefab");
            var folders = new PsdGeneratedTextAssetFolders(folder + "/Shared/Fonts", folder + "/Shared/Materials");
            string occupiedMeta = "fileFormatVersion: 2\nguid: " + Guid.NewGuid().ToString("N") + "\n";
            try
            {
                if (parts) AssetDatabase.CreateFolder(folder, "Exact Parts");
                else File.WriteAllText(occupied + ".meta", occupiedMeta);
                Assert.Throws<IOException>(() => PsdTextPrefabExport.ExportWithGeneratedTextAssets(guid,
                    new PsdVisibilityState(), folder + "/Exact.prefab", PsdTmpRenderingMode.OuterOutline,
                    null, null, reuse, null, null, null, folders, true));
                Assert.That(Directory.Exists(folder + "/Shared"), Is.False);
                Assert.That(File.Exists(folder + "/Exact.prefab"), Is.False);
                if (parts) Assert.That(AssetDatabase.IsValidFolder(occupied), Is.True);
                else Assert.That(File.ReadAllText(occupied + ".meta"), Is.EqualTo(occupiedMeta));
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }

        [Test]
        public void GeneratedTextAssetsRemoveTheirNewEmptyDirectoriesAfterCancellation()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("SDF 字库构建需要真实图形设备。");
            string folder = "Assets/PsdUiWorkbench/Tests/SharedEmptyRollback_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            var folders = new PsdGeneratedTextAssetFolders(folder + "/Shared/Fonts", folder + "/Shared/Materials");
            string guid = AssetDatabase.AssetPathToGUID("Assets/Psd/战斗-主菜单界面.psd");
            try
            {
                Assert.Throws<OperationCanceledException>(() => ExportGenerated(guid, folder + "/Output/Cancelled.prefab",
                    folders, cancel: (_, __) => Directory.Exists(folders.Fonts) &&
                        Directory.GetFiles(folders.Fonts, "*.asset").Length > 0));
                Assert.That(Directory.Exists(folder + "/Shared"), Is.False);
                Assert.That(File.Exists(folder + "/Shared.meta"), Is.False);
                Assert.That(Directory.Exists(folder + "/Output"), Is.False);
                Assert.That(AssetDatabase.IsValidFolder(folder), Is.True, "不能删除本次导出前已有的空目录。");
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }

        [Test]
        public void GeneratedMetricCopiesStayWithFontsAndDoNotMutateTheProvidedFont()
        {
            string folder = "Assets/PsdUiWorkbench/Tests/SharedMetrics_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            try
            {
                var plan = FixedImagePlan(folder, out var sprite);
                var font = UnityEngine.Object.Instantiate(TMP_Settings.defaultFontAsset);
                font.name = "Fixture Font";
                font.atlasPopulationMode = AtlasPopulationMode.Static;
                font.normalStyle = 1; font.boldStyle = 7;
                AssetDatabase.CreateAsset(font, folder + "/Source.asset");
                AssetDatabase.SaveAssetIfDirty(font);
                byte[] original = File.ReadAllBytes(folder + "/Source.asset");
                var text = new PsdTextSource(1, "A", 4, 7, PsdTextAlignment.Left,
                    new[] { new PsdTextSourceSpan(0, 1, new PsdTextStyle("Known", 30, false, 0,
                        PsdTextColor.White, 0, PsdTextColor.White)) });
                var folders = new PsdGeneratedTextAssetFolders(folder + "/Fonts", folder + "/Materials");
                using var assets = new PsdGeneratedTextAssets(folders);
                var result = PsdTmpPrefabExporter.ExportWithGeneratedTextAssets(plan,
                    new Dictionary<int, PsdTextSource> { { 1, text } },
                    new Dictionary<string, TMP_FontAsset> { { "Known", font } }, null, folder + "/Metrics.prefab",
                    _ => sprite, PsdTmpRenderingMode.OuterOutline, null, null, null, null, assets, true);
                assets.Complete();
                var saved = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath).GetComponentInChildren<TextMeshProUGUI>(true);
                Assert.That(saved.font, Is.Not.EqualTo(font));
                Assert.That(Path.GetDirectoryName(AssetDatabase.GetAssetPath(saved.font)).Replace('\\', '/'), Is.EqualTo(folders.Fonts));
                Assert.That(Path.GetDirectoryName(AssetDatabase.GetAssetPath(saved.fontSharedMaterial)).Replace('\\', '/'), Is.EqualTo(folders.Materials));
                Assert.That(saved.font.normalStyle, Is.Zero);
                Assert.That(saved.font.boldStyle, Is.Zero);
                Assert.That(saved.font.atlasTexture, Is.EqualTo(font.atlasTexture));
                Assert.That(font.normalStyle, Is.EqualTo(1));
                Assert.That(font.boldStyle, Is.EqualTo(7));
                Assert.That(File.ReadAllBytes(folder + "/Source.asset"), Is.EqualTo(original));
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }

        [Test]
        public void ExportedTmpDisablesRaycastsAndNamesMaterialsFromSavedStyle()
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("TMP 排版需要真实图形设备。");
            string folder = "Assets/PsdUiWorkbench/Tests/TmpStyles_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            try
            {
                var font = UnityEngine.Object.Instantiate(TMP_Settings.defaultFontAsset);
                font.atlasPopulationMode = AtlasPopulationMode.Static;
                font.normalStyle = font.boldStyle = 0;
                AssetDatabase.CreateAsset(font, folder + "/Fixture Font.asset");
                var samples = new[]
                {
                    (Name: "Plain", Text: "A", Width: 0f, Position: PsdTextStrokePosition.None, Face: PsdTextColor.White),
                    (Name: "Outer", Text: "B", Width: 2f, Position: PsdTextStrokePosition.Outside, Face: PsdTextColor.White),
                    (Name: "Near", Text: "C", Width: 2.01f, Position: PsdTextStrokePosition.Outside, Face: PsdTextColor.White),
                    (Name: "Keep_Child", Text: "D", Width: 2f, Position: PsdTextStrokePosition.Center,
                        Face: new PsdTextColor(1, 1, 1, 0.8f))
                };
                var plan = FixedImagePlan(folder, out var sprite, samples.Select((sample, i) =>
                    new PsdNode(i + 1, null, sample.Name, false, true, true, false, "one",
                        new PixelRect(4, 5 + i * 40, 80, 30), i)).ToArray());
                var sources = samples.Select((sample, i) => new PsdTextSource(i + 1, sample.Text, 4, 24 + i * 40,
                    PsdTextAlignment.Left, new[] { new PsdTextSourceSpan(0, 1, new PsdTextStyle("Known", 30, false, 0,
                        sample.Face, sample.Width, new PsdTextColor(0, 0, 0, 0.8f), strokePosition: sample.Position)) }))
                    .ToDictionary(source => source.LayerId);
                using var assets = new PsdGeneratedTextAssets(new PsdGeneratedTextAssetFolders(folder + "/Fonts", folder + "/Materials"));
                var result = PsdTmpPrefabExporter.ExportWithGeneratedTextAssets(plan, sources,
                    new Dictionary<string, TMP_FontAsset> { ["Known"] = font }, null, folder + "/Styles.prefab",
                    _ => sprite, PsdTmpRenderingMode.OuterOutline, null, null, null, null, assets, true);
                assets.Complete();

                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath);
                var texts = prefab.GetComponentsInChildren<TextMeshProUGUI>(true).ToDictionary(text => text.text);
                Assert.That(texts.Count, Is.EqualTo(samples.Length), result.Diagnostic);
                Assert.That(texts["A"].name, Is.EqualTo("Plain"));
                Assert.That(texts["D"].transform.parent.name, Is.EqualTo("Keep_Child"));
                Assert.That(texts.Values.All(text => !text.raycastTarget), Is.True);

                var plain = texts["A"].fontSharedMaterial;
                var outer = texts["B"].fontSharedMaterial;
                var centered = texts["D"].fontSharedMaterial;
                Assert.That(texts["C"].fontSharedMaterial, Is.EqualTo(outer), "近似描边仍应共享同一份材质。");
                Assert.That(new[] { plain, outer, centered }.Distinct().Count(), Is.EqualTo(3));
                Assert.That(plain.name, Does.Contain(" - Off T0 W0_0.35 - "));
                Assert.That(outer.name, Does.Contain(" - Out T").And.Contain(" S000000CC "));
                Assert.That(centered.name, Does.Contain(" - Ctr T").And.Contain(" FFFFFFFCC "));
                foreach (var material in new[] { plain, outer, centered })
                {
                    string thickness = material.GetFloat("_OutlineWidth").ToString("R", CultureInfo.InvariantCulture);
                    Assert.That(material.name, Does.StartWith(font.name.Split(' ')[0] + " ").And.Contain(" T" + thickness + " "));
                    Assert.That(Path.GetFileNameWithoutExtension(AssetDatabase.GetAssetPath(material)), Is.EqualTo(material.name));
                }
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }

        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(true, true)]
        public void ScrollListTmpReadbackKeepsConversionManifestAndNestedReuse(bool formal, bool reuse)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("TMP 排版需要真实图形设备。");
            string folder = "Assets/PsdUiWorkbench/Tests/ScrollListTmp_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            GameObject root = null;
            var referenceScene = EditorSceneManager.NewPreviewScene();
            try
            {
                var font = UnityEngine.Object.Instantiate(TMP_Settings.defaultFontAsset);
                font.atlasPopulationMode = AtlasPopulationMode.Static;
                font.normalStyle = font.boldStyle = 0;
                AssetDatabase.CreateAsset(font, folder + "/Fixture Font.asset");
                var document = PsdPrefabTests.ScrollListDocument();
                var reuseState = reuse
                    ? new PsdPrefabReuseState(new[] { new PsdPrefabReuseSource(11, 1, "TextPart") }, nextKey: 2)
                    : new PsdPrefabReuseState();
                var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(true, new[] { 13 }),
                    new PsdExportState(scrollListLayerIds: new[] { 10 }), prefabReuse: reuseState);
                var source = new PsdTextSource(12, "A", 100.5f, 118.5f, PsdTextAlignment.Left,
                    new[] { new PsdTextSourceSpan(0, 1, new PsdTextStyle("Known", 30, false, 0,
                        PsdTextColor.White, 0, PsdTextColor.White)) });
                var sources = new Dictionary<int, PsdTextSource> { [12] = source };
                var fonts = new Dictionary<string, TMP_FontAsset> { ["Known"] = font };
                var sprite = AssetDatabase.GetBuiltinExtraResource<Sprite>("UI/Skin/UISprite.psd");
                PsdTmpPrefabExportResult result;
                if (formal)
                {
                    using var assets = new PsdGeneratedTextAssets(
                        new PsdGeneratedTextAssetFolders(folder + "/Fonts", folder + "/Materials"));
                    result = PsdTmpPrefabExporter.ExportWithGeneratedTextAssets(plan, sources, fonts, null,
                        folder + "/View.prefab", _ => sprite, PsdTmpRenderingMode.OuterOutline,
                        null, null, null, null, assets, true);
                    assets.Complete();
                }
                else
                    result = PsdTmpPrefabExporter.Export(plan, sources, fonts, null, folder + "/View.prefab", _ => sprite);
                root = PrefabUtility.LoadPrefabContents(result.AssetPath);
                PsdPrefabTests.PrepareScrollListReadback(root, plan);
                var scroll = root.GetComponentsInChildren<UnityEngine.UI.ScrollRect>(true).Single();
                Assert.That(scroll.name, Is.EqualTo("OriginalList"));
                Assert.That(scroll.transform.parent.name, Is.EqualTo("Content"));
                Assert.That(scroll.content.childCount, Is.EqualTo(2));
                Assert.That(scroll.content.Cast<Transform>().Select(child => child.name),
                    Is.EqualTo(plan.Nodes.Where(node => node.ParentId == 10).Select(node => node.Name)));
                var reference = PsdPrefabTests.CreateScrollListReference(referenceScene, ((RectTransform)scroll.transform).sizeDelta);
                PsdPrefabTests.AssertScrollListTemplate(scroll, reference.GetComponent<UnityEngine.UI.ScrollRect>());
                var text = root.GetComponentsInChildren<TextMeshProUGUI>(true).Single();
                Assert.That(text.text, Is.EqualTo("A"));
                Assert.That(text.font, Is.EqualTo(font));
                Assert.That(text.raycastTarget, Is.False);
                Assert.That(text.transform.IsChildOf(scroll.content), Is.True);
                var label = root.GetComponentsInChildren<RectTransform>(true).Single(rect => rect.name == "BusinessLabel");
                Assert.That(label.GetComponent<UnityEngine.UI.Image>(), Is.Null, "文字不能回退为图片或在装配时丢失。");
                if (formal) Assert.That(text.transform, Is.EqualTo(label), "正式 TMP 仍应直接挂在原图层。");
                foreach (var node in plan.Nodes)
                {
                    var rect = root.GetComponentsInChildren<RectTransform>(true).Single(candidate => candidate.name == node.Name);
                    Assert.That(rect.gameObject.activeSelf, Is.EqualTo(node.ActiveSelf), node.Name);
                    PsdPrefabTests.AssertScrollListPosition(root.transform, rect, node.Bounds, plan.Width, plan.Height);
                }
                Assert.That(root.GetComponentsInChildren<UnityEngine.UI.LayoutGroup>(true), Is.Empty);
                Assert.That(root.GetComponentsInChildren<UnityEngine.UI.ContentSizeFitter>(true), Is.Empty);
                if (reuse)
                {
                    var part = scroll.content.Find("BusinessGroup");
                    Assert.That(PrefabUtility.IsPartOfPrefabInstance(part.gameObject), Is.True);
                    Assert.That(PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(part.gameObject),
                        Is.EqualTo(folder + "/View Parts/TextPart.prefab"));
                    Assert.That(((RectTransform)part).anchorMin, Is.EqualTo(Vector2.up));
                    Assert.That(((RectTransform)part).anchorMax, Is.EqualTo(Vector2.up));
                }
                if (formal)
                {
                    var manifest = result.Artifact.Manifest;
                    Assert.That(manifest, Is.Not.Null);
                    var listEntry = manifest.Entries.Single(entry => entry.LayerId == 10);
                    Assert.That(PsdPrefabExporter.ResolveContainer(root.transform, listEntry.ContainerIndices), Is.EqualTo(scroll.transform));
                    if (reuse)
                        Assert.That(manifest.Entries.Any(entry => entry.LayerId == 11 || entry.LayerId == 12), Is.False,
                            "嵌套子 Prefab 不能作为主 Prefab 的可写对象登记。");
                    else
                    {
                        var textEntry = manifest.Entries.Single(entry => entry.LayerId == 12);
                        Assert.That(PsdPrefabExporter.ResolveContainer(root.transform, textEntry.ContainerIndices), Is.EqualTo(label));
                        Assert.That(label.parent.parent, Is.EqualTo(scroll.content));
                    }
                }
            }
            finally
            {
                if (root != null) PrefabUtility.UnloadPrefabContents(root);
                EditorSceneManager.ClosePreviewScene(referenceScene);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void ExactGeneratedOutputRechecksAfterPngPrepareAndRollsBackItsImages()
        {
            string folder = "Assets/PsdUiWorkbench/Tests/SharedPngRace_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            var previous = PsdImageExportFaults.Inject;
            string generatedPng = null;
            string occupiedMeta = "fileFormatVersion: 2\nguid: " + Guid.NewGuid().ToString("N") + "\n";
            try
            {
                var plan = FixedImagePlan(folder, out var sprite);
                var folders = new PsdGeneratedTextAssetFolders(folder + "/Fonts", folder + "/Materials");
                PsdImageExportFaults.Inject = (boundary, path) =>
                {
                    if (boundary != "图片已导入") return;
                    generatedPng = path;
                    File.WriteAllText(folder + "/Exact.prefab.meta", occupiedMeta);
                };
                using var assets = new PsdGeneratedTextAssets(folders);
                Assert.Throws<IOException>(() => PsdTmpPrefabExporter.ExportWithGeneratedTextAssets(plan,
                    new Dictionary<int, PsdTextSource>(), new Dictionary<string, TMP_FontAsset>(), null,
                    folder + "/Exact.prefab", _ => sprite, PsdTmpRenderingMode.OuterOutline, null,
                    new PsdImageExportOptions { ImageRoot = folder + "/Images", CommonRoot = folder + "/Common", DocumentFolder = "Fixture" },
                    null, null, assets, true));
                Assert.That(generatedPng, Is.Not.Null, "碰撞必须发生在真实 PNG prepare 写入后。");
                Assert.That(File.Exists(generatedPng), Is.False);
                Assert.That(File.Exists(generatedPng + ".meta"), Is.False);
                Assert.That(File.ReadAllText(folder + "/Exact.prefab.meta"), Is.EqualTo(occupiedMeta));
                Assert.That(Directory.GetFiles(folder, "*.prefab", SearchOption.AllDirectories), Is.Empty);
                Assert.That(Directory.Exists(folders.Fonts), Is.False);
                Assert.That(Directory.Exists(folders.Materials), Is.False);
            }
            finally
            {
                PsdImageExportFaults.Inject = previous;
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void GeneratedTextAssetsDoNotReplaceUnimportedFolderOrOrphanedMetadata(bool metadataOnly)
        {
            string folder = "Assets/PsdUiWorkbench/Tests/SharedOccupied_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            var folders = new PsdGeneratedTextAssetFolders(folder + "/Fonts", folder + "/Materials");
            string guid = AssetDatabase.AssetPathToGUID("Assets/Psd/战斗-主菜单界面.psd");
            string meta = "fileFormatVersion: 2\nguid: " + Guid.NewGuid().ToString("N") + "\n";
            try
            {
                if (metadataOnly) File.WriteAllText(folders.Fonts + ".meta", meta);
                else
                {
                    Directory.CreateDirectory(folders.Fonts);
                    File.WriteAllText(folders.Fonts + "/Keep.txt", "existing");
                }
                Assert.Throws<IOException>(() => ExportGenerated(guid, folder + "/Blocked.prefab", folders));
                if (metadataOnly) Assert.That(File.ReadAllText(folders.Fonts + ".meta"), Is.EqualTo(meta));
                else Assert.That(File.ReadAllText(folders.Fonts + "/Keep.txt"), Is.EqualTo("existing"));
                Assert.That(Directory.Exists(folders.Materials), Is.False);
                Assert.That(File.Exists(folder + "/Blocked.prefab"), Is.False);
            }
            finally { AssetDatabase.DeleteAsset(folder); }
        }

        private static PsdPrefabPlan FixedImagePlan(string folder, out Sprite sprite, PsdNode[] nodes = null)
        {
            string path = folder + "/Source.png";
            var texture = new Texture2D(3, 2, TextureFormat.RGBA32, false);
            try
            {
                texture.SetPixels(Enumerable.Repeat(Color.white, 6).ToArray());
                texture.Apply(false, false);
                File.WriteAllBytes(path, texture.EncodeToPNG());
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.mipmapEnabled = false;
            importer.npotScale = TextureImporterNPOTScale.None;
            importer.SaveAndReimport();
            sprite = AssetDatabase.LoadAssetAtPath<Sprite>(path);
            var document = new PsdDocumentSnapshot(AssetDatabase.AssetPathToGUID(path), 100, 100,
                nodes ?? new[] { new PsdNode(1, null, "SkillBackground", false, true, true, false, "one", new PixelRect(4, 5, 3, 2), 0) });
            return PsdPrefabPlanner.Build(document, new PsdVisibilityState());
        }

        private static PsdTextPrefabExportResult ExportGenerated(string guid, string path,
            PsdGeneratedTextAssetFolders folders, PsdExportState export = null,
            Func<string, float, bool> cancel = null, bool requireExactPath = true, PsdPrefabReuseState reuse = null)
            => PsdTextPrefabExport.ExportWithGeneratedTextAssets(guid, new PsdVisibilityState(), path,
                PsdTmpRenderingMode.OuterOutline, export, null, reuse ?? new PsdPrefabReuseState(), null, null, cancel,
                folders, requireExactPath);

        private static float CenterOriginDifference(TextMeshProUGUI saved, PsdTextLayoutPlan plan)
        {
            var scene = EditorSceneManager.NewPreviewScene();
            GameObject root = null;
            try
            {
                root = new GameObject("居中基准", typeof(RectTransform));
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(root, scene);
                root.AddComponent<Canvas>().renderMode = RenderMode.WorldSpace;
                root.transform.localScale = Vector3.one;
                var go = new GameObject("原生 TMP", typeof(RectTransform)); go.transform.SetParent(root.transform, false);
                var text = go.AddComponent<TextMeshProUGUI>();
                text.font = saved.font; text.fontSharedMaterial = saved.fontSharedMaterial; text.text = saved.text;
                text.fontSize = saved.fontSize; text.fontStyle = saved.fontStyle; text.characterSpacing = saved.characterSpacing;
                text.fontFeatures = new List<UnityEngine.TextCore.OTL_FeatureTag>();
                text.textWrappingMode = TextWrappingModes.NoWrap; text.overflowMode = TextOverflowModes.Overflow; text.enableAutoSizing = false;
                text.rectTransform.sizeDelta = saved.rectTransform.sizeDelta;
                text.alignment = TextAlignmentOptions.Baseline; text.ForceMeshUpdate(true, true);
                float expected = text.textInfo.characterInfo[0].origin + plan.BaselineX;
                text.alignment = saved.alignment; text.ForceMeshUpdate(true, true);
                return text.textInfo.characterInfo[0].origin + saved.rectTransform.anchoredPosition.x - expected;
            }
            finally { if (root != null) UnityEngine.Object.DestroyImmediate(root); EditorSceneManager.ClosePreviewScene(scene); }
        }
    }
}
