using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using PsdUiWorkbench.Core;
using TMPro;
using UnityEngine;
using UnityEngine.TextCore;

namespace PsdUiWorkbench.Infrastructure
{
    public static class PsdTmpTextBuilder
    {
        // 当前真实 PSD 对照得到的候选起点，不宣称是 Photoshop 伪粗体的通用参数。
        public const float CandidateBoldAdvance = 2.5f;

        // 换行保留在 TMP 内容中，但不需要进入字体图集。
        internal static string GlyphText(string text) => text.Replace("\n", "");

        public static IReadOnlyList<TextMeshProUGUI> Build(RectTransform root, PsdTextLayoutPlan plan,
            Func<PsdTextRunPlan, TMP_FontAsset> resolveFont, Func<PsdTextRunPlan, TMP_FontAsset, float, Material> resolveMaterial,
            bool matchSourceAdvance = false, bool useComponentFillRgb = false, bool useSourceWidthEvidence = true)
        {
            if (root == null || plan == null || resolveFont == null || resolveMaterial == null) throw new ArgumentNullException();
            if (plan.Runs.Count != 1 || plan.Runs[0].IsPlaceholder)
                throw new InvalidOperationException("每个文本层必须使用一个完整文本段，不允许占位或拆分 TMP。");
            float? referenceWidth = useSourceWidthEvidence ? plan.ReferenceWidth : null;
            var texts = new List<TextMeshProUGUI>();
            var measurementMaterials = new List<Material>();
            float advance = 0;
            try
            {
                foreach (var run in plan.Runs)
                {
                    var font = resolveFont(run);
                    if (font == null) throw new InvalidOperationException("没有可用的 TMP 字体。");
                    if (!font.HasCharacters(GlyphText(run.Text), out uint[] missing, false, false))
                        throw new InvalidOperationException("候选字库缺少本次导出所需字形：" + string.Join(",", missing.Select(c => c.ToString("X"))));
                    var go = new GameObject(run.IsPlaceholder ? "Placeholder" : "Text", typeof(RectTransform));
                    go.SetActive(false);
                    go.transform.SetParent(root, false);
                    var text = go.AddComponent<TextMeshProUGUI>(); texts.Add(text);
                    var measurementMaterial = new Material(font.material); measurementMaterials.Add(measurementMaterial);
                    // 先给同图集的独立材质，再赋字体；字体 setter 会立即读取并初始化材质。
                    text.fontSharedMaterial = measurementMaterial; text.font = font;
                    text.richText = run.ColorSpans.Count != 0;
                    if (text.richText) text.parseCtrlCharacters = false;
                    text.text = text.richText ? BuildColoredText(run) : run.Text;
                    text.fontSize = run.Style.FontSize; text.fontStyle = run.Style.FauxBold ? FontStyles.Bold : FontStyles.Normal;
                    // 补偿共享字库自身的 boldSpacing，不修改 Font Asset。
                    text.characterSpacing = run.Style.Tracking / 10 + (run.Style.FauxBold ? CandidateBoldAdvance - font.boldSpacing : 0);
                    text.fontFeatures = run.Style.UseKerning ? new List<OTL_FeatureTag> { OTL_FeatureTag.kern } : new List<OTL_FeatureTag>();
                    text.enableAutoSizing = false; text.textWrappingMode = TextWrappingModes.NoWrap; text.overflowMode = TextOverflowModes.Overflow;
                    text.alignment = TextAlignmentOptions.BaselineLeft; text.extraPadding = true; text.raycastTarget = false;
                    text.color = Color.white;
                    var rect = text.rectTransform;
                    rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
                    rect.sizeDelta = root.sizeDelta; rect.localScale = Vector3.one; rect.localRotation = Quaternion.identity;
                    go.SetActive(true);
                    text.ForceMeshUpdate(true, true);
                    if (text.textInfo.characterCount == 0) throw new InvalidOperationException("TMP 没有生成文字段。");
                    var characters = text.textInfo.characterInfo.Take(text.textInfo.characterCount).ToArray();
                    var visible = characters.Where(c => c.isVisible).ToArray();
                    float scale = (visible.Length > 0 ? visible[0] : characters[0]).scale;
                    if (scale <= 0 || characters.Any(c => c.character != '\n' && c.fontAsset != font) ||
                        visible.Any(c => Mathf.Abs(c.scale - scale) > 0.00001f))
                        throw new InvalidOperationException("候选段存在回退字体或不同字形缩放，不能共用同一描边材质。");
                    text.fontSharedMaterial = resolveMaterial(run, font, scale);
                    if (text.fontSharedMaterial == null) throw new InvalidOperationException("文字材质无法解析。");
                    if (useComponentFillRgb)
                        text.color = new Color(run.Style.Color.R, run.Style.Color.G, run.Style.Color.B, 1);
                    text.UpdateMeshPadding(); text.ForceMeshUpdate(true, true);
                    var first = text.textInfo.characterInfo[0]; var last = text.textInfo.characterInfo[text.textInfo.characterCount - 1];
                    rect.anchoredPosition = new Vector2(advance - first.origin, -first.baseLine);
                    advance += last.xAdvance - first.origin;
                }
                // AutoKerning 不是 TMP kern 的等价模式；只比较两个离散排版方案，
                // 以源排版框宽度校验，不修改 Tracking、字号、字重或字形缩放。
                if (referenceWidth is float reference && plan.Runs.All(r => !r.IsPlaceholder) && plan.Runs.Any(r => r.Style.UseKerning))
                {
                    float unkerned = 0;
                    foreach (var text in texts)
                    {
                        text.fontFeatures = new List<OTL_FeatureTag>(); text.ForceMeshUpdate(true, true);
                        var info = text.textInfo;
                        unkerned += info.characterInfo[info.characterCount - 1].xAdvance - info.characterInfo[0].origin;
                    }
                    bool useUnkerned = Mathf.Abs(unkerned - reference) + Mathf.Max(0.5f, reference * 0.005f) < Mathf.Abs(advance - reference);
                    advance = 0;
                    for (int i = 0; i < texts.Count; i++)
                    {
                        var text = texts[i];
                        if (!useUnkerned && plan.Runs[i].Style.UseKerning)
                        {
                            text.fontFeatures = new List<OTL_FeatureTag> { OTL_FeatureTag.kern };
                            text.ForceMeshUpdate(true, true);
                        }
                        var first = text.textInfo.characterInfo[0];
                        var last = text.textInfo.characterInfo[text.textInfo.characterCount - 1];
                        text.rectTransform.anchoredPosition = new Vector2(advance - first.origin, -first.baseLine);
                        advance += last.xAdvance - first.origin;
                    }
                }
                if (matchSourceAdvance && referenceWidth is float advanceReference && plan.Runs.Count == 1 &&
                    !plan.Runs[0].IsPlaceholder && plan.Runs[0].Style.FauxBold &&
                    PsdTextAdvanceCorrection.TryGetSpacingDelta(advanceReference, advance, texts[0].fontSize,
                        texts[0].textInfo.characterCount, out float spacingDelta))
                {
                    var text = texts[0];
                    text.characterSpacing += spacingDelta;
                    text.ForceMeshUpdate(true, true);
                    var first = text.textInfo.characterInfo[0];
                    var last = text.textInfo.characterInfo[text.textInfo.characterCount - 1];
                    text.rectTransform.anchoredPosition = new Vector2(-first.origin, -first.baseLine);
                    advance = last.xAdvance - first.origin;
                }
                var result = texts[0];
                // 使用 TMP 原生居中，运行时改字后也能围绕同一源基线锚点重新排版。
                result.alignment = plan.Alignment == PsdTextAlignment.Center
                    ? TextAlignmentOptions.Baseline : TextAlignmentOptions.BaselineLeft;
                result.ForceMeshUpdate(true, true);
                if (plan.BaselineStep is float step && result.textInfo.lineCount > 1)
                {
                    // TMP 行距以百分之一 em 表示。先测默认基线间距，再叠加 PSD 的差值。
                    var lines = result.textInfo.lineInfo;
                    float currentStep = lines[0].baseline - lines[1].baseline;
                    float em = result.fontSize * 0.01f * (result.isOrthographic ? 1 : 0.1f);
                    if (!float.IsFinite(currentStep) || currentStep <= 0 || em <= 0)
                        throw new InvalidOperationException("无法测量多行文字的基线间距。");
                    result.lineSpacing += (step - currentStep) / em;
                    result.ForceMeshUpdate(true, true);
                }
                var origin = result.textInfo.characterInfo[0];
                result.rectTransform.anchoredPosition = new Vector2(
                    plan.Alignment == PsdTextAlignment.Center ? plan.BaselineX : plan.BaselineX - origin.origin,
                    plan.BaselineY - origin.baseLine);
                result.ForceMeshUpdate(true, true);
                return texts.AsReadOnly();
            }
            catch
            {
                foreach (var text in texts) if (text != null) UnityEngine.Object.DestroyImmediate(text.gameObject);
                throw;
            }
            finally
            {
                foreach (var material in measurementMaterials) UnityEngine.Object.DestroyImmediate(material);
            }
        }

        private static string BuildColoredText(PsdTextRunPlan run)
        {
            var result = new StringBuilder(run.Text.Length);
            foreach (var span in run.ColorSpans)
            {
                var color = span.Color;
                result.Append("<color=#").Append(ColorUtility.ToHtmlStringRGB(new Color(color.R, color.G, color.B))).Append('>');
                for (int i = span.Start; i < span.Start + span.Length; i++)
                {
                    // TMP 会先解码 \u / \U；把原反斜杠编码为单个字符，避免再次解释后续字面文本。
                    if (run.Text[i] == '\\') result.Append(@"\u005C");
                    else if (run.Text[i] == '<') result.Append("<noparse><</noparse>");
                    else result.Append(run.Text[i]);
                }
                result.Append("</color>");
            }
            return result.ToString();
        }

        // 将旧子节点的字形坐标折算到图层矩形；不移动图层，也不修改共享字库或材质。
        internal static TextMeshProUGUI TryMoveToLayer(RectTransform layer, TextMeshProUGUI child)
        {
            if (layer.childCount != 1 || child.transform.parent != layer || child.rectTransform.sizeDelta != layer.sizeDelta ||
                child.margin != Vector4.zero || child.font.atlasPopulationMode != AtlasPopulationMode.Static ||
                child.textInfo.lineCount == 0 || child.textInfo.characterCount == 0 ||
                (child.alignment != TextAlignmentOptions.BaselineLeft && child.alignment != TextAlignmentOptions.Baseline))
                return null;

            var offset = child.rectTransform.anchoredPosition;
            var first = child.textInfo.characterInfo[0];
            var direct = layer.gameObject.AddComponent<TextMeshProUGUI>();
            bool verified = false;
            try
            {
                UnityEditor.EditorUtility.CopySerialized(child, direct);
                direct.raycastTarget = false;
                direct.alignment = child.alignment == TextAlignmentOptions.Baseline
                    ? TextAlignmentOptions.Capline : TextAlignmentOptions.CaplineLeft;
                direct.UpdateMeshPadding();
                direct.ForceMeshUpdate(true, true);
                if (direct.textInfo.characterCount != child.textInfo.characterCount) return null;
                var atZero = direct.textInfo.characterInfo[0];
                float x = first.origin + offset.x - atZero.origin;
                float y = first.baseLine + offset.y - atZero.baseLine;
                if (float.IsNaN(x) || float.IsInfinity(x) || float.IsNaN(y) || float.IsInfinity(y)) return null;
                // 等量横向反边距保持排版宽度；TMP 的 Capline 以同字体字号的固定高度为基准，
                // 可用上下同值边距移动基线（Baseline 模式本身不读取上下边距）。
                direct.margin = new Vector4(x, y, -x, y);
                direct.ForceMeshUpdate(true, true);
                if (direct.textInfo.lineCount != child.textInfo.lineCount ||
                    direct.textInfo.characterCount != child.textInfo.characterCount) return null;
                const float epsilon = 0.001f;
                for (int i = 0; i < direct.textInfo.characterCount; i++)
                {
                    var before = child.textInfo.characterInfo[i];
                    var after = direct.textInfo.characterInfo[i];
                    if (before.fontAsset != after.fontAsset || before.isVisible != after.isVisible ||
                        Mathf.Abs(before.baseLine + offset.y - after.baseLine) > epsilon ||
                        Mathf.Abs(before.origin + offset.x - after.origin) > epsilon ||
                        Vector3.Distance(before.bottomLeft + (Vector3)offset, after.bottomLeft) > epsilon ||
                        Vector3.Distance(before.topRight + (Vector3)offset, after.topRight) > epsilon)
                        return null;
                }

                UnityEngine.Object.DestroyImmediate(child.gameObject);
                verified = true;
                return direct;
            }
            finally
            {
                if (!verified)
                {
                    UnityEngine.Object.DestroyImmediate(direct);
                    UnityEngine.Object.DestroyImmediate(layer.GetComponent<CanvasRenderer>());
                }
            }
        }
    }
}
