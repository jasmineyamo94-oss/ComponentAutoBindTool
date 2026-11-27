using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using TMPro;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdTextAppearanceTests
    {
        [Test]
        public void AppearanceProbeMatchesBaselineAndDoesNotModifySharedMaterials()
        {
            const string path = "Assets/PsdUiWorkbench/Exports/战斗-主菜单界面_单字形共享材质.prefab";
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            var materials = prefab.GetComponentsInChildren<TextMeshProUGUI>(true).Select(t => t.fontSharedMaterial).Distinct().ToArray();
            var before = materials.Select(m => EditorJsonUtility.ToJson(m)).ToArray();
            int scenes = EditorSceneManager.previewSceneCount;
            byte[] baseline = PsdTmpCandidateExport.Render(path, 1080, 2400, null);
            byte[] actual = PsdTextAppearanceProbe.RenderLegacy();
            byte[] thinner = PsdTextAppearanceProbe.RenderLegacy(strokeScale: 0.9f);
            Assert.That(actual, Is.EqualTo(baseline), "无参数探针必须与真实导出渲染一致。");
            Assert.That(thinner, Is.Not.EqualTo(baseline), "负面对照应实际改变截图，不能验证空白输出。");
            Assert.That(materials.Select(m => EditorJsonUtility.ToJson(m)).ToArray(), Is.EqualTo(before));
            Assert.That(EditorSceneManager.previewSceneCount, Is.EqualTo(scenes));
        }

        [Test]
        public void LayerProbeSeparatesStrokeFromFaceAndDoesNotMoveTextOrWriteAssets()
        {
            string psd = AssetDatabase.GUIDToAssetPath("2b1fadee9bdd67148851626cbf364ec7");
            const string prefabPath = "Assets/AAGame/Prefabs/Views/EmergencyEvacuationView/EmergencyEvacuationView.prefab";
            const string nodePath = "Content/EmergencyEvacPanel/TMTxt_Challenge";
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            var text = prefab == null ? null : prefab.transform.Find(nodePath)?.GetComponent<TextMeshProUGUI>();
            if (string.IsNullOrEmpty(psd) || text == null) Assert.Ignore("需要项目的紧急撤离 PSD 与已导出的 Challenge 样本。");
            if (SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null) Assert.Ignore("隔离渲染需要图形设备。");
            string folder = Path.Combine(Path.GetTempPath(), "PsdUiWorkbenchTextCalibration", "test-" + Guid.NewGuid().ToString("N"));
            byte[] beforePrefab = File.ReadAllBytes(prefabPath);
            byte[] beforeSource = File.ReadAllBytes(psd);
            string beforeMaterial = EditorJsonUtility.ToJson(text.fontSharedMaterial);
            int scenes = EditorSceneManager.previewSceneCount;
            try
            {
                string first = PsdTextAppearanceProbe.CaptureLayer(psd, 1574, prefabPath, nodePath, folder);
                string second = PsdTextAppearanceProbe.CaptureLayer(psd, 1574, prefabPath, nodePath, folder,
                    variant: "stroke-control", strokeScale: 0.5f);
                var reference = JsonUtility.FromJson<CaptureReport>(File.ReadAllText(first));
                var control = JsonUtility.FromJson<CaptureReport>(File.ReadAllText(second));
                byte[] Pixels(CaptureSample sample) => File.ReadAllBytes(Path.Combine(folder, sample.png));
                Assert.That(Pixels(reference.face), Is.EqualTo(Pixels(control.face)), "单独减描边不得改变字面。");
                Assert.That(Pixels(reference.effects), Is.Not.EqualTo(Pixels(control.effects)), "单独减描边必需改变效果轮廓。");
                Assert.That(control.face.baselines, Is.EqualTo(reference.face.baselines));
                Assert.That(control.effects.baselines, Is.EqualTo(reference.effects.baselines));
                Assert.Throws<IOException>(() => PsdTextAppearanceProbe.CaptureLayer(psd, 1574, prefabPath, nodePath, folder));
                Assert.That(File.ReadAllBytes(prefabPath), Is.EqualTo(beforePrefab));
                Assert.That(File.ReadAllBytes(psd), Is.EqualTo(beforeSource));
                Assert.That(EditorJsonUtility.ToJson(text.fontSharedMaterial), Is.EqualTo(beforeMaterial));
                Assert.That(EditorSceneManager.previewSceneCount, Is.EqualTo(scenes));
            }
            finally
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
        }

        [Serializable]
        private sealed class CaptureReport
        {
            public CaptureSample face = null, effects = null;
        }

        [Serializable]
        private sealed class CaptureSample
        {
            public string png = null;
            public float[] baselines = null;
        }
    }
}
