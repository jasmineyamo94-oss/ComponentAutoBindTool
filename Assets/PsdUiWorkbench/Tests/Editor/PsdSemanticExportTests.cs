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
