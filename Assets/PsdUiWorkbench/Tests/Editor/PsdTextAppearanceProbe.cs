using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEditor.SceneManagement;
using TMPro;
using UnityEngine;

namespace PsdUiWorkbench.Tests
{
    // 只修改隔离截图实例；不修改导出默认值、源材质或字库。
    public static class PsdTextAppearanceProbe
    {
        public static string Capture(string name, float weight = 0.35f, float strokeScale = 1,
            float faceEdge = 1, float outlineEdge = 1, float offsetX = 0, float offsetY = 0, bool maskColors = false)
        {
            string path = PsdStrokeVisualDiagnosis.Folder + name + ".png";
            if (path.Contains("..") || string.IsNullOrWhiteSpace(name))
                throw new ArgumentException("历史截图名称不能跳出原有说明目录。", nameof(name));
            File.WriteAllBytes(path, RenderLegacy(weight, strokeScale, faceEdge, outlineEdge, offsetX, offsetY, maskColors));
            return path;
        }

        internal static byte[] RenderLegacy(float weight = 0.35f, float strokeScale = 1,
            float faceEdge = 1, float outlineEdge = 1, float offsetX = 0, float offsetY = 0, bool maskColors = false)
        {
            var copies = new Dictionary<Material, Material>();
            try
            {
                return PsdTmpCandidateExport.Render("Assets/PsdUiWorkbench/Exports/战斗-主菜单界面_单字形共享材质.prefab",
                    1080, 2400, (root, _) =>
                    {
                        if (maskColors)
                        {
                            foreach (var obj in root.scene.GetRootGameObjects())
                                if (obj.TryGetComponent<Camera>(out var camera)) camera.backgroundColor = Color.black;
                            foreach (var image in root.GetComponentsInChildren<UnityEngine.UI.Image>(true)) image.enabled = false;
                        }
                        foreach (var text in root.GetComponentsInChildren<TextMeshProUGUI>(true))
                        {
                            if (text.name == "Placeholder") continue;
                            var original = text.fontSharedMaterial;
                            if (!copies.TryGetValue(original, out var copy))
                            {
                                copy = new Material(original);
                                copies.Add(original, copy);
                                copy.SetFloat("_WeightBold", weight);
                                copy.SetFloat("_OutlineWidth", original.GetFloat("_OutlineWidth") * strokeScale);
                                copy.SetFloat("_PsdFaceEdge", faceEdge);
                                copy.SetFloat("_PsdOutlineEdge", outlineEdge);
                                if (maskColors)
                                {
                                    copy.SetColor("_FaceColor", Color.red);
                                    copy.SetColor("_OutlineColor", Color.green);
                                }
                            }
                            text.fontSharedMaterial = copy;
                            text.rectTransform.anchoredPosition += new Vector2(offsetX, offsetY);
                            text.UpdateMeshPadding();
                            text.ForceMeshUpdate(true, true);
                        }
                    });
            }
            finally
            {
                foreach (var copy in copies.Values) UnityEngine.Object.DestroyImmediate(copy);
            }
        }

        [Serializable]
        private sealed class Sample
        {
            public string mode, png, pngSha256;
            public float[] baselines;
        }

        [Serializable]
        private sealed class LayerReport
        {
            public string source, sourceSha256, sourceMetaSha256, prefab, prefabSha256, prefabMetaSha256, node, variant, unity;
            public string sourceText, tmpText, fontPath, fontSha256, shader, adjustment, strokePosition;
            public string[] sourceFonts;
            public int layerId, width, height;
            public float fontSize, sourceFontSize, strokePixels, weight, characterSpacing, lineSpacing;
            public float[] sourceBaselines;
            public Sample face, effects;
        }

        public static string CaptureLayer(string psdPath, int layerId, string prefabPath, string nodePath,
            string outputDir, string variant = "baseline", float? weight = null, float? characterSpacing = null,
            float? strokeScale = null)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("请在 Edit Mode 采集文字还原基准。");
            int adjustments = (weight.HasValue ? 1 : 0) + (characterSpacing.HasValue ? 1 : 0) + (strokeScale.HasValue ? 1 : 0);
            if (adjustments > 1 || weight is float w && (!float.IsFinite(w) || w < 0 || w > 1) ||
                characterSpacing is float spacing && !float.IsFinite(spacing) ||
                strokeScale is float stroke && (!float.IsFinite(stroke) || stroke <= 0))
                throw new ArgumentException("对照每次只允许一个有效的字重、字距或描边参数。");
            if (string.IsNullOrEmpty(variant) || variant.Any(ch => !(ch is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
                throw new ArgumentException("对照名称只能包含小写字母、数字和连字符。", nameof(variant));
            if ((variant == "baseline") != (adjustments == 0))
                throw new ArgumentException("baseline 不允许覆盖参数，其他对照必须指定一个改变项。");
            if (string.IsNullOrWhiteSpace(nodePath) || nodePath.Split('/').Any(string.IsNullOrWhiteSpace))
                throw new ArgumentException("需要从 Prefab 根节点开始的 TMP 相对路径。", nameof(nodePath));
            var output = CalibrationPath(outputDir);
            string prefix = $"{layerId}-{variant}";
            string facePath = Path.Combine(output, prefix + "-face.png");
            string effectsPath = Path.Combine(output, prefix + "-effects.png");
            string reportPath = Path.Combine(output, prefix + ".json");
            if (new[] { facePath, effectsPath, reportPath }.Any(File.Exists))
                throw new IOException("拒绝覆盖已有 TMP 校准证据。");

            var guid = AssetDatabase.AssetPathToGUID(psdPath);
            var document = new UnityPsdDocumentSource().Load(guid).Document;
            if (document?.Find(layerId) == null) throw new ArgumentException("PSD 未导入或目标图层 ID 不存在。");
            string psd = Path.GetFullPath(psdPath), prefab = Path.GetFullPath(prefabPath);
            var report = new LayerReport
            {
                source = psd, sourceSha256 = Hash(psd), sourceMetaSha256 = Hash(psd + ".meta"),
                prefab = prefab, prefabSha256 = Hash(prefab), prefabMetaSha256 = Hash(prefab + ".meta"),
                layerId = layerId, node = nodePath, variant = variant, unity = Application.unityVersion,
                width = document.Width, height = document.Height, adjustment = weight.HasValue ? "weight" :
                    characterSpacing.HasValue ? "characterSpacing" : strokeScale.HasValue ? "strokeScale" : "none"
            };
            PsdTextMetadataResult psdText;
            using (var stream = File.OpenRead(psd)) psdText = new PsdTextMetadataReader().Read(stream);
            if (!psdText.Sources.TryGetValue(layerId, out var source))
                throw new InvalidOperationException(psdText.RejectedLayers.TryGetValue(layerId, out string rejection)
                    ? rejection : "原稿没有可复核的文本元数据。");
            report.sourceText = source.Text;
            report.sourceFonts = source.Spans.Select(span => span.Style.FontKey).Distinct().OrderBy(key => key, StringComparer.Ordinal).ToArray();
            report.sourceFontSize = source.Spans[0].Style.FontSize;
            report.strokePixels = source.Spans[0].Style.StrokePixels;
            report.strokePosition = source.Spans[0].Style.StrokePosition.ToString();
            int lineCount = source.Text.Count(ch => ch == '\n') + 1;
            report.sourceBaselines = lineCount == 1 || source.BaselineStep.HasValue
                ? Enumerable.Range(0, lineCount).Select(i => source.BaselineY + i * (source.BaselineStep ?? 0)).ToArray()
                : Array.Empty<float>();
            int scenes = EditorSceneManager.previewSceneCount;
            var activeScene = EditorSceneManager.GetActiveScene();
            var activeTarget = RenderTexture.active;

            (Sample sample, byte[] png) Take(string mode, string path)
            {
                Material copy = null;
                TextMeshProUGUI target = null;
                var sample = new Sample { mode = mode, png = Path.GetFileName(path) };
                try
                {
                    byte[] png = PsdTmpCandidateExport.Render(prefabPath, report.width, report.height, (root, _) =>
                    {
                        Transform selected = root.transform;
                        foreach (var segment in nodePath.Split('/'))
                        {
                            var children = selected.Cast<Transform>().Where(item => item.name == segment).Take(2).ToArray();
                            if (children.Length != 1) throw new InvalidOperationException("TMP 路径不存在或不唯一：" + nodePath);
                            selected = children[0];
                        }
                        target = selected.GetComponent<TextMeshProUGUI>();
                        if (target == null || target.font == null || target.fontSharedMaterial == null)
                            throw new InvalidOperationException("路径没有可渲染的 TMP、字体或材质：" + nodePath);
                        if (target.font.atlasPopulationMode != AtlasPopulationMode.Static)
                            throw new InvalidOperationException("探针不刷新共享动态字库；请先生成静态文字资产。");
                        if (target.richText && target.text.Contains('<'))
                            throw new InvalidOperationException("富文本标签可能改变覆盖颜色，不能用此探针验收。");
                        foreach (var graphic in root.GetComponentsInChildren<UnityEngine.UI.Graphic>(true))
                            if (graphic != target) graphic.enabled = false;
                        // 只隔离显示；不重排、不改 CanvasGroup 透明度或源 TMP。
                        for (var item = target.transform; item != null; item = item.parent) item.gameObject.SetActive(true);
                        target.enabled = true;
                        var original = target.fontSharedMaterial;
                        if (!original.HasProperty("_WeightBold") || !original.HasProperty("_OutlineWidth"))
                            throw new InvalidOperationException("取样只支持可读取字重与描边的 TMP SDF 材质。");
                        copy = new Material(original);
                        if (weight.HasValue) copy.SetFloat("_WeightBold", weight.Value);
                        if (characterSpacing.HasValue) target.characterSpacing = characterSpacing.Value;
                        if (strokeScale.HasValue) copy.SetFloat("_OutlineWidth", original.GetFloat("_OutlineWidth") * strokeScale.Value);
                        if (mode == "face")
                        {
                            copy.DisableKeyword("OUTLINE_ON"); copy.DisableKeyword("UNDERLAY_ON"); copy.DisableKeyword("UNDERLAY_INNER");
                            copy.DisableKeyword("GLOW_ON"); copy.DisableKeyword("BEVEL_ON");
                            copy.SetFloat("_OutlineWidth", 0);
                        }
                        else if (copy.HasProperty("_OutlineColor"))
                            copy.SetColor("_OutlineColor", WhiteCoverage(copy.GetColor("_OutlineColor")));
                        copy.SetColor("_FaceColor", WhiteCoverage(copy.GetColor("_FaceColor")));
                        target.color = WhiteCoverage(target.color);
                        target.fontSharedMaterial = copy;
                        target.UpdateMeshPadding();
                        if (mode != "face") return;
                        report.tmpText = target.text.Replace("\r\n", "\n").Replace('\r', '\n');
                        report.shader = original.shader.name;
                        report.weight = copy.GetFloat("_WeightBold");
                        report.fontSize = target.fontSize;
                        report.characterSpacing = target.characterSpacing;
                        report.lineSpacing = target.lineSpacing;
                        using var serialized = new SerializedObject(target.font);
                        var sourceGuid = serialized.FindProperty("m_SourceFontFileGUID")?.stringValue;
                        var font = string.IsNullOrEmpty(sourceGuid) ? "" : AssetDatabase.GUIDToAssetPath(sourceGuid);
                        if (!string.IsNullOrEmpty(font) && File.Exists(font))
                        {
                            report.fontPath = Path.GetFullPath(font);
                            report.fontSha256 = Hash(report.fontPath);
                        }
                    }, camera =>
                    {
                        var info = target.textInfo;
                        if (info.characterCount == 0) throw new InvalidOperationException("隔离 TMP 未生成任何字符。");
                        sample.baselines = info.lineInfo.Take(info.lineCount).Select(line =>
                        {
                            var point = target.transform.TransformPoint(new Vector3(0, line.baseline, 0));
                            return report.height - camera.WorldToScreenPoint(point).y;
                        }).ToArray();
                    }, coverage: true);
                    sample.pngSha256 = Digest(png);
                    return (sample, png);
                }
                finally
                {
                    if (copy != null) UnityEngine.Object.DestroyImmediate(copy);
                }
            }

            var face = Take("face", facePath);
            var effects = Take("effects", effectsPath);
            if (report.sourceSha256 != Hash(psd) || report.sourceMetaSha256 != Hash(psd + ".meta") ||
                report.prefabSha256 != Hash(prefab) || report.prefabMetaSha256 != Hash(prefab + ".meta") ||
                !string.IsNullOrEmpty(report.fontPath) && report.fontSha256 != Hash(report.fontPath) ||
                scenes != EditorSceneManager.previewSceneCount || activeScene != EditorSceneManager.GetActiveScene() ||
                activeTarget != RenderTexture.active)
                throw new InvalidOperationException("资产或 Unity 现场发生变化，拒绝发布本次对照证据。");
            report.face = face.sample;
            report.effects = effects.sample;
            Directory.CreateDirectory(output);
            WriteNew(facePath, face.png);
            WriteNew(effectsPath, effects.png);
            WriteNew(reportPath, System.Text.Encoding.UTF8.GetBytes(JsonUtility.ToJson(report, true)));
            return reportPath;
        }

        private static Color WhiteCoverage(Color color) => new Color(1, 1, 1, color.a);

        private static string CalibrationPath(string path)
        {
            string root = Path.Combine(Path.GetTempPath(), "PsdUiWorkbenchTextCalibration") + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(path);
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || full.Length <= root.Length)
                throw new ArgumentException("对照产物必须位于临时校准目录的子目录内。", nameof(path));
            return full;
        }

        private static string Hash(string path) => Digest(File.ReadAllBytes(path));
        private static string Digest(byte[] data)
        {
            using var sha = SHA256.Create();
            return string.Concat(sha.ComputeHash(data).Select(value => value.ToString("x2", CultureInfo.InvariantCulture)));
        }

        private static void WriteNew(string path, byte[] bytes)
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            stream.Write(bytes, 0, bytes.Length);
        }
    }
}
