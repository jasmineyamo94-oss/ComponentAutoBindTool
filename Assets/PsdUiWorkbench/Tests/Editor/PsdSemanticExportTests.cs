using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using PsdUiWorkbench.Presentation;
using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdSemanticExportTests
    {
        private string _folder;
        private Sprite _sprite;
        private Func<IReadOnlyDictionary<string, string>> _provider;
        private Func<IReadOnlyDictionary<string, string>> _validationProvider;
        private int _previewScenes;
        private byte[] _spriteBytes;
        private byte[] _spriteMeta;

        [SetUp]
        public void SetUp()
        {
            _provider = (Func<IReadOnlyDictionary<string, string>>)typeof(PsdComponentPrefixRules)
                .GetField("_provider", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            _validationProvider = (Func<IReadOnlyDictionary<string, string>>)typeof(PsdComponentPrefixRules)
                .GetField("_validationProvider", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            PsdComponentPrefixRules.Clear();
            _previewScenes = EditorSceneManager.previewSceneCount;
            _folder = "Assets/PsdUiWorkbench/Tests/SemanticExport_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", _folder.Substring(_folder.LastIndexOf('/') + 1));
            var texture = new Texture2D(4, 4);
            texture.SetPixels(Enumerable.Repeat(Color.white, 16).ToArray());
            texture.Apply();
            AssetDatabase.CreateAsset(texture, _folder + "/Sprite.asset");
            _sprite = Sprite.Create(texture, new Rect(0, 0, 4, 4), new Vector2(0.5f, 0.5f));
            AssetDatabase.AddObjectToAsset(_sprite, texture);
            AssetDatabase.SaveAssetIfDirty(texture);
            _spriteBytes = File.ReadAllBytes(_folder + "/Sprite.asset");
            _spriteMeta = File.ReadAllBytes(_folder + "/Sprite.asset.meta");
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                Assert.That(EditorSceneManager.previewSceneCount, Is.EqualTo(_previewScenes));
                Assert.That(File.ReadAllBytes(_folder + "/Sprite.asset"), Is.EqualTo(_spriteBytes));
                Assert.That(File.ReadAllBytes(_folder + "/Sprite.asset.meta"), Is.EqualTo(_spriteMeta));
            }
            finally
            {
                AssetDatabase.DeleteAsset(_folder);
                if (_provider == null) PsdComponentPrefixRules.Clear();
                else PsdComponentPrefixRules.Register(_provider, _validationProvider);
            }
        }

        private static PsdNode Layer(int id, string name, PsdLayerKind kind = PsdLayerKind.NonText)
            => new PsdNode(id, null, name, false, true, true, false, "sprite" + id,
                new PixelRect(0, 0, 100, 40), id, kind);

        private static PsdDocumentSnapshot Document(params PsdNode[] nodes)
            => new PsdDocumentSnapshot("semantic-export", 200, 200, nodes);

        private static PsdNodeNameState Legacy(PsdNodeUsageKind kind, int id = 1)
            => new PsdNodeNameState(usages: new Dictionary<int, PsdNodeUsage>
            {
                [id] = new PsdNodeUsage(kind, kind != PsdNodeUsageKind.Ordinary,
                    kind == PsdNodeUsageKind.Button ? (int?)999 : null)
            });

        private void Register(string tmpPrefix)
            => PsdComponentPrefixRules.Register(() => new Dictionary<string, string>
            {
                ["Button"] = "Btn", ["Image"] = "Img", ["TmpText"] = tmpPrefix
            });

        [Test]
        public void PlannerIgnoresLegacyMissingTargetsAndNonDrawableUsageRecords()
        {
            var document = Document(Layer(1, "Btn_Start"),
                new PsdNode(2, null, "Empty", true, false, true, false, "", new PixelRect(), 2));
            var state = new PsdNodeNameState(usages: new Dictionary<int, PsdNodeUsage>
            {
                [1] = new PsdNodeUsage(PsdNodeUsageKind.Button, true, 999),
                [2] = new PsdNodeUsage(PsdNodeUsageKind.TmpText),
                [404] = new PsdNodeUsage(PsdNodeUsageKind.Button)
            });
            var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(), names: state);
            Assert.That(plan.Nodes, Has.Count.EqualTo(1));
            Assert.That(plan.Nodes[0].Name, Is.EqualTo("Btn_Start"));
            Assert.That(plan.Nodes[0].Usage, Is.Null);
            Assert.That(plan.ButtonHitTargets, Is.Empty);
            Assert.That(PsdPrefabManifest.HashPlan(plan), Is.EqualTo(PsdPrefabManifest.HashPlan(
                PsdPrefabPlanner.Build(document, new PsdVisibilityState()))));
            Assert.That(state.Usages, Has.Count.EqualTo(3), "导出不删除原用途数据。");
        }

        [Test]
        public void ButtonAndImageNamesExportUnchangedWithoutButtonAndNeverOverwriteExistingAssets()
        {
            var document = Document(Layer(1, "Btn_Start"), Layer(2, "Img_Icon"));
            var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState(), names: Legacy(PsdNodeUsageKind.Button));
            string requested = _folder + "/Visual.prefab";
            var result = PsdPrefabExporter.Export(plan, requested, _ => _sprite);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath);
            Assert.That(prefab.GetComponentsInChildren<UnityEngine.UI.Button>(true), Is.Empty);
            Assert.That(prefab.GetComponentsInChildren<UnityEngine.UI.Image>(true).Select(i => i.name),
                Is.EquivalentTo(new[] { "Btn_Start", "Img_Icon" }));
            Assert.That(prefab.GetComponentsInChildren<UnityEngine.UI.Image>(true).All(i => !i.raycastTarget), Is.True);
            Assert.That(result.Artifact.Manifest, Is.Null);
            Assert.That(result.Artifact.FileHash, Is.EqualTo(Hash(result.AssetPath)));
            byte[] original = File.ReadAllBytes(requested);
            byte[] meta = File.ReadAllBytes(requested + ".meta");
            var second = PsdPrefabExporter.Export(plan, requested, _ => _sprite);
            Assert.That(second.AssetPath, Is.Not.EqualTo(requested));
            Assert.That(File.ReadAllBytes(requested), Is.EqualTo(original));
            Assert.That(File.ReadAllBytes(requested + ".meta"), Is.EqualTo(meta));
            Assert.That(document.Find(1).Name, Is.EqualTo("Btn_Start"));
        }

        [Test]
        public void ManualFrameworkNamesExportWithoutAddingTheirNamedComponents()
        {
            RegisterFullRules();
            var plan = PsdPrefabPlanner.Build(Document(Layer(1, "Rtf_Img_GoldIcon"), Layer(2, "CGroup_Slots")),
                new PsdVisibilityState());
            var result = PsdPrefabExporter.Export(plan, _folder + "/ManualNames.prefab", _ => _sprite);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath);
            Assert.That(prefab.GetComponentsInChildren<UnityEngine.UI.Image>(true).Select(image => image.name),
                Is.EquivalentTo(new[] { "Rtf_Img_GoldIcon", "CGroup_Slots" }));
            Assert.That(prefab.GetComponentsInChildren<CanvasGroup>(true), Is.Empty,
                "允许命名不代表自动添加对应组件。");
            Assert.That(prefab.GetComponentsInChildren<UnityEngine.UI.Button>(true), Is.Empty);
        }

        [TestCase("Rtf_Title")]
        [TestCase("Rtf_TMTxt_Title")]
        public void NonPureTmpManualPrefixesStayOnTheirOriginalContainer(string name)
        {
            RegisterFullRules();
            var result = ExportText(name);
            var text = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath)
                .GetComponentsInChildren<TextMeshProUGUI>(true).Single();
            Assert.That(text.name, Is.EqualTo("Text"));
            Assert.That(text.transform.parent.name, Is.EqualTo(name),
                "不为迎合绑定前缀移动或复制真实组件，之后由用户手动扫描验证。");
        }

        private static void RegisterFullRules()
        {
            PsdComponentPrefixRules.Register(() => new Dictionary<string, string>
            {
                ["Button"] = "Btn", ["Image"] = "Img", ["TmpText"] = "TMTxt"
            }, () => new Dictionary<string, string>
            {
                ["Rtf"] = "Rtf", ["Img"] = "Img", ["TMTxt"] = "TMTxt", ["CGroup"] = "CGroup", ["Btn"] = "Btn"
            });
        }

        [TestCase("throw")]
        [TestCase("invalid")]
        [TestCase("duplicate")]
        public void BrokenOptionalPrefixConfigurationDoesNotBlockVisualExport(string failure)
        {
            RegisterBrokenProvider(failure);
            var plan = PsdPrefabPlanner.Build(Document(Layer(1, "Btn_Start")),
                new PsdVisibilityState(), names: Legacy(PsdNodeUsageKind.Button));
            var result = PsdTmpPrefabExporter.Export(plan, new Dictionary<int, PsdTextSource>(),
                new Dictionary<string, TMP_FontAsset>(), null, _folder + "/BrokenRules.prefab", _ => _sprite);
            Assert.That(PsdComponentPrefixRules.LastError, Does.Contain("组件前缀规则不可用"));
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath);
            Assert.That(prefab.GetComponentsInChildren<UnityEngine.UI.Image>(true).Single().name, Is.EqualTo("Btn_Start"));
            Assert.That(prefab.GetComponentsInChildren<UnityEngine.UI.Button>(true), Is.Empty);
        }

        [TestCase("throw")]
        [TestCase("invalid")]
        [TestCase("duplicate")]
        public void BrokenOptionalPrefixConfigurationKeepsTmpContainerAndDefaultTextChildNames(string failure)
        {
            RegisterBrokenProvider(failure);
            var result = ExportText("TMTxt_Title");
            var text = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath)
                .GetComponentsInChildren<TextMeshProUGUI>(true).Single();
            Assert.That(text.name, Is.EqualTo("Text"));
            Assert.That(text.transform.parent.name, Is.EqualTo("TMTxt_Title"));
            Assert.That(PsdComponentPrefixRules.LastError, Does.Contain("组件前缀规则不可用"));
        }

        private static void RegisterBrokenProvider(string failure)
        {
            PsdComponentPrefixRules.Register(() =>
            {
                if (failure == "throw") throw new InvalidOperationException("Button 存在 Btn 与 Action 两条映射。");
                return failure == "invalid"
                    ? new Dictionary<string, string> { ["TmpText"] = "I-" }
                    : new Dictionary<string, string> { ["Button"] = "Same", ["TmpText"] = "Same" };
            });
        }

        [TestCase(PsdNodeUsageKind.Ordinary)]
        [TestCase(PsdNodeUsageKind.Button)]
        [TestCase(PsdNodeUsageKind.Image)]
        [TestCase(PsdNodeUsageKind.TmpText)]
        public void SupportedTextAlwaysBecomesTmpRegardlessOfLegacyUsage(PsdNodeUsageKind kind)
        {
            var result = ExportText("Title", Legacy(kind));
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath);
            Assert.That(result.TextComponents, Is.EqualTo(1));
            Assert.That(result.ImageCount, Is.Zero);
            Assert.That(prefab.GetComponentsInChildren<UnityEngine.UI.Button>(true), Is.Empty);
            Assert.That(prefab.GetComponentsInChildren<UnityEngine.UI.Image>(true), Is.Empty);
            var text = prefab.GetComponentsInChildren<TextMeshProUGUI>(true).Single();
            Assert.That(text.name, Is.EqualTo("Text"));
            Assert.That(text.transform.parent.name, Is.EqualTo("Title"));
            Assert.That(text.transform.parent.GetComponent<TextMeshProUGUI>(), Is.Null);
            Assert.That(result.Artifact.Manifest, Is.Null);
        }

        [TestCase(false, PsdTextAlignment.Left, "TMTxt_Title")]
        [TestCase(true, PsdTextAlignment.Center, "Title")]
        public void FormalTextLayerKeepsItsRectAndMatchesWrappedTextAfterReloadAndEditing(bool png, PsdTextAlignment alignment, string name)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("TMP 排版需要真实图形设备。");
            RegisterFullRules();
            var font = TMP_Settings.defaultFontAsset;
            var style = new PsdTextStyle("FixtureFont", 24, false, 5, new PsdTextColor(1, 1, 1, 1), 1.5f, new PsdTextColor(0, 0, 0, 0.8f));
            var source = new PsdTextSource(1, "Ag", 44.25f, 25.5f, alignment,
                new[] { new PsdTextSourceSpan(0, 2, style) });
            string pngPath = _folder + "/Source.png";
            File.WriteAllBytes(pngPath, _sprite.texture.EncodeToPNG());
            AssetDatabase.ImportAsset(pngPath, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(pngPath);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.SaveAndReimport();
            var pngSprite = AssetDatabase.LoadAssetAtPath<Sprite>(pngPath);
            var image = new PsdNode(2, png ? (int?)3 : null, "Backdrop", false, true, true, false, "image", new PixelRect(0, 0, 4, 4), 3);
            var nodes = new List<PsdNode> { Layer(1, name, PsdLayerKind.Text), image };
            if (png) nodes.Add(new PsdNode(3, null, "Content", true, false, true, false, "", default, 2));
            var document = new PsdDocumentSnapshot(AssetDatabase.AssetPathToGUID(pngPath), 200, 200, nodes);
            var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState());
            var texts = new Dictionary<int, PsdTextSource> { [1] = source };
            var fonts = new Dictionary<string, TMP_FontAsset> { ["FixtureFont"] = font };
            var old = PsdTmpPrefabExporter.Export(plan, texts, fonts, null, _folder + "/Wrapped.prefab", _ => _sprite);
            using var assets = new PsdGeneratedTextAssets(new PsdGeneratedTextAssetFolders(_folder + "/Fonts", _folder + "/Materials"));
            var images = png ? new PsdImageExportOptions
            {
                ImageRoot = _folder + "/Images",
                CommonRoot = _folder + "/Images/Common",
                DocumentFolder = "Fixture",
                Deduplicate = false,
                NodeSettings = new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
                {
                    [2] = new PsdImageNodeSettings("ui_icon_backdrop")
                })
            } : null;
            var actual = PsdTmpPrefabExporter.ExportWithGeneratedTextAssets(plan, texts, fonts, null, _folder + "/Single.prefab",
                id => id == "image" ? pngSprite : _sprite, PsdTmpRenderingMode.OuterOutline, null, images, null, null, assets, true);
            assets.Complete();
            var manifest = actual.Artifact.Manifest.Entries.Single(entry => entry.LayerId == 1);
            var oldRoot = PrefabUtility.LoadPrefabContents(old.AssetPath);
            var newRoot = PrefabUtility.LoadPrefabContents(actual.AssetPath);
            try
            {
                var wrapped = oldRoot.GetComponentInChildren<TextMeshProUGUI>(true);
                var direct = newRoot.GetComponentInChildren<TextMeshProUGUI>(true);
                var oldRect = (RectTransform)wrapped.transform.parent;
                Assert.That(direct.name, Is.EqualTo(name));
                var content = (RectTransform)newRoot.transform.Find("Content");
                Assert.That(content, Is.Not.Null);
                Assert.That(newRoot.transform.childCount, Is.EqualTo(1));
                Assert.That(direct.transform.parent, Is.SameAs(content));
                Assert.That(content.anchorMin, Is.EqualTo(Vector2.zero));
                Assert.That(content.anchorMax, Is.EqualTo(Vector2.one));
                Assert.That(content.offsetMin, Is.EqualTo(Vector2.zero));
                Assert.That(content.offsetMax, Is.EqualTo(Vector2.zero));
                Assert.That(direct.rectTransform.anchoredPosition, Is.EqualTo(oldRect.anchoredPosition));
                Assert.That(direct.rectTransform.sizeDelta, Is.EqualTo(oldRect.sizeDelta));
                Assert.That(direct.transform.GetSiblingIndex(), Is.EqualTo(oldRect.GetSiblingIndex()));
                Assert.That(direct.transform.GetSiblingIndex(), Is.EqualTo(manifest.ContainerIndices.Last()));
                Assert.That(manifest.ContainerIndices, Has.Count.EqualTo(2));
                Assert.That(manifest.ContainerIndices.Take(1), Is.EqualTo(actual.Artifact.Manifest.ContentContainerIndices));
                var oldCanvas = oldRoot.GetComponent<Canvas>();
                var newCanvas = newRoot.GetComponent<Canvas>();
                oldCanvas.enabled = newCanvas.enabled = false;
                var oldCanvasRect = (RectTransform)oldRoot.transform;
                var newCanvasRect = (RectTransform)newRoot.transform;
                Assert.That(newCanvasRect.localScale, Is.EqualTo(Vector3.one));
                foreach (var size in new[] { new Vector2(200, 200), new Vector2(375, 200), new Vector2(200, 355) })
                {
                    oldCanvasRect.sizeDelta = newCanvasRect.sizeDelta = size;
                    var oldCorners = new Vector3[4];
                    var newCorners = new Vector3[4];
                    oldRect.GetWorldCorners(oldCorners);
                    direct.rectTransform.GetWorldCorners(newCorners);
                    for (int i = 0; i < oldCorners.Length; i++)
                        Assert.That(Vector3.Distance(oldCorners[i], newCorners[i]), Is.LessThan(0.001f), size.ToString());
                }
                var backdrop = newRoot.GetComponentInChildren<UnityEngine.UI.Image>(true);
                if (png)
                {
                    var nativeGroup = backdrop.transform.parent;
                    Assert.That(nativeGroup.name, Is.EqualTo("Content"));
                    Assert.That(nativeGroup.parent, Is.SameAs(content), "同名原生 PSD 分组不能被当成画布容器。");
                    var saved = actual.Artifact.Manifest.Entries.ToDictionary(entry => entry.LayerId, entry => entry.ContainerIndices.ToArray());
                    var asset = AssetDatabase.LoadAssetAtPath<GameObject>(actual.AssetPath);
                    Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset.transform.Find("Content").gameObject,
                        out string prefabGuid, out long contentId), Is.True);
                    var byId = PsdPrefabSyncSnapshotReader.CaptureExport(plan, actual.AssetPath, saved, contentId).ToDictionary(entry => entry.LayerId);
                    Assert.That(byId[3].Prefab.ParentId, Is.Zero);
                    Assert.That(byId[2].Prefab.ParentId, Is.EqualTo(3), "真实 Content 是 PSD 图层组，不是导出包装。");
                    var version = new PsdPrefabSyncVersion { PrefabGuid = prefabGuid, ContentFileId = contentId };
                    Assert.That(PsdPrefabSyncSnapshotReader.Suggest(document, plan, actual.AssetPath, version)
                        .Single(entry => entry.LayerId == 3).FileId, Is.EqualTo(byId[3].FileId));
                }
                string spritePath = AssetDatabase.GetAssetPath(backdrop.sprite);
                if (png) Assert.That(spritePath, Does.StartWith(images.ImageRoot + "/"));
                else Assert.That(spritePath, Is.EqualTo(pngPath));
                Assert.That(direct.fontSharedMaterial.GetFloat("_OutlineWidth"), Is.GreaterThan(0));
                Assert.That(direct.fontSharedMaterial.GetFloat("_OutlineWidth"), Is.EqualTo(wrapped.fontSharedMaterial.GetFloat("_OutlineWidth")).Within(0.0001f));
                foreach (var value in new[] { "Ag", "jQW", "I" })
                {
                    wrapped.text = direct.text = value;
                    wrapped.ForceMeshUpdate(true, true);
                    direct.ForceMeshUpdate(true, true);
                    Assert.That(direct.textInfo.characterCount, Is.EqualTo(value.Length));
                    Assert.That(direct.fontSharedMaterial.shader, Is.EqualTo(wrapped.fontSharedMaterial.shader));
                    for (int i = 0; i < value.Length; i++)
                    {
                        var a = wrapped.textInfo.characterInfo[i];
                        var b = direct.textInfo.characterInfo[i];
                        Vector3 offset = wrapped.rectTransform.anchoredPosition;
                        Assert.That(Vector3.Distance(a.bottomLeft + offset, b.bottomLeft), Is.LessThan(0.001f), value);
                        Assert.That(Vector3.Distance(a.topRight + offset, b.topRight), Is.LessThan(0.001f), value);
                        Assert.That(b.baseLine, Is.EqualTo(a.baseLine + offset.y).Within(0.001f), value);
                    }
                }
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(newRoot);
                PrefabUtility.UnloadPrefabContents(oldRoot);
            }
        }

        [TestCase("label", "label_Title", "Title", "label_Title")]
        [TestCase("TMTxt", "TMTxt_Title", "Title", "TMTxt_Title")]
        [TestCase("Label", "Label_Title", "Title", "Label_Title")]
        [TestCase("Label", "TMTxt_Title", "TMTxt_Title", "Text")]
        [TestCase("Label", "Unknown_Title", "Unknown_Title", "Text")]
        [TestCase("Label", "Label_Unknown_Title", "Label_Unknown_Title", "Text")]
        [TestCase("Label", "Btn_Title", "Btn_Title", "Text")]
        [TestCase("Label", "Img_Title", "Img_Title", "Text")]
        public void OnlyActualTmpPrefixNamesTheRealChildWithoutMovingTheComponent(string tmpPrefix, string name,
            string containerName, string childName)
        {
            Register(tmpPrefix);
            var result = ExportText(name);
            var text = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath)
                .GetComponentsInChildren<TextMeshProUGUI>(true).Single();
            Assert.That(text.name, Is.EqualTo(childName));
            Assert.That(text.transform.parent.name, Is.EqualTo(containerName));
            Assert.That(text.transform.parent.GetComponent<TextMeshProUGUI>(), Is.Null);
            Assert.That(text.transform.parent.parent.name, Is.EqualTo("Content"));
        }

        [TestCase(PsdNodeUsageKind.Button)]
        [TestCase(PsdNodeUsageKind.Image)]
        [TestCase(PsdNodeUsageKind.TmpText)]
        public void RejectedTextRemainsInvisibleAndDoesNotBecomeAButtonOrFallbackImage(PsdNodeUsageKind kind)
        {
            var plan = PsdPrefabPlanner.Build(Document(Layer(1, "Btn_Title", PsdLayerKind.Text)),
                new PsdVisibilityState(), names: Legacy(kind));
            var result = PsdTmpPrefabExporter.Export(plan, new Dictionary<int, PsdTextSource>(),
                new Dictionary<string, TMP_FontAsset>(), null, _folder + "/Rejected.prefab", _ => _sprite,
                rejectedLayers: new Dictionary<int, string> { [1] = "不支持的源效果" });
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath);
            Assert.That(result.TextComponents, Is.Zero);
            Assert.That(result.ImageCount, Is.Zero);
            Assert.That(result.SkippedTextLayers[1], Is.EqualTo("不支持的源效果"));
            Assert.That(prefab.GetComponentsInChildren<UnityEngine.UI.Graphic>(true), Is.Empty);
            Assert.That(prefab.GetComponentsInChildren<UnityEngine.UI.Button>(true), Is.Empty);
            Assert.That(prefab.transform.GetChild(0).GetChild(0).name, Is.EqualTo("Btn_Title"));
        }

        [Test]
        public void LegacyTmpUsageWithoutTextSourceLeavesOrdinaryImageInsteadOfBlockingExport()
        {
            var plan = PsdPrefabPlanner.Build(Document(Layer(1, "TMTxt_Title")),
                new PsdVisibilityState(), names: Legacy(PsdNodeUsageKind.TmpText));
            var result = PsdTmpPrefabExporter.Export(plan, new Dictionary<int, PsdTextSource>(),
                new Dictionary<string, TMP_FontAsset>(), null, _folder + "/NoText.prefab", _ => _sprite);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath);
            Assert.That(result.ImageCount, Is.EqualTo(1));
            Assert.That(prefab.GetComponentsInChildren<TextMeshProUGUI>(true), Is.Empty);
            Assert.That(prefab.GetComponentsInChildren<UnityEngine.UI.Image>(true).Single().name, Is.EqualTo("TMTxt_Title"));
        }

        [Test]
        public void ArtifactContextDoesNotRequireUsageManifestOrPlan()
        {
            var expected = new PsdPrefabArtifact("Assets/Result.prefab", null, "hash");
            var context = new PsdPrefabExportContext("Result", "asset", _ => throw new InvalidOperationException(),
                () => true, exportArtifact: _ => expected);
            Assert.That(context.ExportArtifact("Assets/Requested.prefab"), Is.SameAs(expected));
            Assert.That(context.ExportPrefab("Assets/Requested.prefab"), Is.EqualTo(expected.AssetPath));
        }

        private PsdTmpPrefabExportResult ExportText(string name, PsdNodeNameState names = null)
        {
            if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null) Assert.Ignore("TMP 排版需要真实图形设备。");
            var font = TMP_Settings.defaultFontAsset;
            Assert.That(font, Is.Not.Null);
            Assert.That(EditorUtility.IsPersistent(font), Is.True);
            byte[] fontBytes = File.ReadAllBytes(AssetDatabase.GetAssetPath(font));
            string materialJson = EditorJsonUtility.ToJson(font.material);
            var style = new PsdTextStyle("FixtureFont", 24, false, 0, new PsdTextColor(1, 1, 1, 1), 0, new PsdTextColor());
            var source = new PsdTextSource(1, "A", 10, 25, PsdTextAlignment.Left,
                new[] { new PsdTextSourceSpan(0, 1, style) });
            var plan = PsdPrefabPlanner.Build(Document(Layer(1, name, PsdLayerKind.Text)), new PsdVisibilityState(), names: names);
            var result = PsdTmpPrefabExporter.Export(plan, new Dictionary<int, PsdTextSource> { [1] = source },
                new Dictionary<string, TMP_FontAsset> { ["FixtureFont"] = font }, null,
                _folder + "/Text.prefab", _ => _sprite);
            Assert.That(File.ReadAllBytes(AssetDatabase.GetAssetPath(font)), Is.EqualTo(fontBytes));
            Assert.That(EditorJsonUtility.ToJson(font.material), Is.EqualTo(materialJson));
            return result;
        }

        private static string Hash(string path)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(path))).Replace("-", "");
        }
    }
}
