using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PsdUiWorkbench.Core;
using TMPro;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using UnityEngine.TextCore;

namespace PsdUiWorkbench.Infrastructure
{
    // 仅在正式新导出时使用。不持久化原稿像素，不参与运行时排版。
    internal sealed class PsdTmpKerningEvidence : IDisposable
    {
        private const int MaxTrials = 16;
        private const int MaxLines = 32;
        private const long MaxSourceBytes = 64L * 1024 * 1024;
        private readonly string _path;
        private readonly IReadOnlyDictionary<int, PsdTextSource> _imported;
        private FileStream _sourceLock;
        private PsdTextMetadataResult _disk;
        private PsdLocalImageDecoder _decoder;
        private bool _sourceUnavailable;
        private int _trials;

        internal PsdTmpKerningEvidence(string path, IReadOnlyDictionary<int, PsdTextSource> imported)
        {
            _path = path;
            _imported = imported;
        }

        internal bool TryAdjust(PsdPrefabNode node, PsdTextLayoutPlan plan, TextMeshProUGUI text, int canvasWidth, int canvasHeight)
        {
            // 明确未开启时不会反向强开。AutoKerning=true 本身不是明确的 Photoshop 度量模式。
            if (!text.fontFeatures.Contains(OTL_FeatureTag.kern) || plan.FontSubstituted ||
                !plan.BaselineStep.HasValue || _sourceUnavailable || _trials >= MaxTrials ||
                SystemInfo.graphicsDeviceType == GraphicsDeviceType.Null ||
                !_imported.TryGetValue(node.Id, out var imported) || text.text != imported.Text ||
                imported.Text.Length > 4096 || imported.Spans.Any(s => !s.Style.UseKerning || s.Style.Color.A != 1))
                return false;

            float step = plan.BaselineStep.Value;
            var visibleLines = imported.Text.Split('\n').Select(line => !string.IsNullOrWhiteSpace(line)).ToArray();
            if (visibleLines.Length > MaxLines || visibleLines.Count(visible => visible) < 2 || step < 4)
                return false;

            if (!EnsureSource() || !_disk.Sources.TryGetValue(node.Id, out var source) || !SameSource(imported, source))
                return false;

            var otherFeatures = text.fontFeatures.Where(tag => tag != OTL_FeatureTag.kern).ToList();
            bool preferOff;
            try
            {
                if (!_decoder.TryReadTextAlpha(node.Id, out var face, out var alpha) || face.Left < 0 || face.Top < 0 ||
                    face.Right > canvasWidth || face.Bottom > canvasHeight ||
                    !TryWidths(face, visibleLines, source.BaselineY, step, (x, y) => alpha[y * face.Width + x] >= 128,
                        false, out var reference))
                    return false;

                int pad = Mathf.CeilToInt(Mathf.Min(256, text.fontSize * 2 + 8));
                var crop = new PsdLocalImageRect(face.Left - pad, face.Top - pad, face.Width + 2 * pad, face.Height + 2 * pad);
                int maxSize = SystemInfo.maxTextureSize;
                if (crop.Width > maxSize || crop.Height > maxSize || (long)crop.Width * crop.Height > PsdLocalImageRect.TextEvidenceMaxPixels)
                    return false;

                _trials++;
                if (!TrySample(node.Bounds, source, text, otherFeatures, crop, visibleLines, step, out var withKern, out var withoutKern))
                    return false;
                preferOff = PreferWithoutKerning(reference, withKern, withoutKern);
            }
            catch (Exception e) when (IsUnavailable(e))
            {
                return false;
            }
            if (!preferOff) return false;

            text.fontFeatures = otherFeatures;
            text.ForceMeshUpdate(true, true);
            if (plan.Alignment == PsdTextAlignment.Left)
            {
                var position = text.rectTransform.anchoredPosition;
                text.rectTransform.anchoredPosition = new Vector2(plan.BaselineX - text.textInfo.characterInfo[0].origin, position.y);
                text.ForceMeshUpdate(true, true);
            }
            return true;
        }

        internal static bool PreferWithoutKerning(int[] reference, int[] withKern, int[] withoutKern)
        {
            if (reference.Length < 2 || withKern.Length != reference.Length || withoutKern.Length != reference.Length)
                return false;
            for (int i = 0; i < reference.Length; i++)
            {
                double tolerance = Math.Max(2, reference[i] * 0.01);
                int onError = Math.Abs(withKern[i] - reference[i]);
                int offError = Math.Abs(withoutKern[i] - reference[i]);
                if (offError > tolerance || onError <= tolerance || onError - offError < tolerance)
                    return false;
            }
            return true;
        }

        private bool EnsureSource()
        {
            if (_decoder != null) return true;
            try
            {
                // 同一份磁盘快照同时提供文字元数据和参考字面；读取时不允许写入或替换 PSD。
                _sourceLock = File.OpenRead(_path);
                // 解码器保留文档的压缩通道；可选校准不应为超大文档额外加载整份数据。
                if (_sourceLock.Length <= MaxSourceBytes)
                    _disk = new PsdTextMetadataReader().Read(_sourceLock);
                if (_disk?.Sources.Count > 0)
                {
                    _decoder = new PsdLocalImageDecoder(_path);
                    return true;
                }
            }
            catch (Exception e) when (IsUnavailable(e)) { }
            _sourceUnavailable = true;
            Dispose();
            return false;
        }

        private static bool SameSource(PsdTextSource imported, PsdTextSource source)
        {
            if (imported.Text != source.Text || imported.Alignment != source.Alignment ||
                imported.BaselineX != source.BaselineX || imported.BaselineY != source.BaselineY ||
                imported.BaselineStep != source.BaselineStep || imported.ReferenceWidth != source.ReferenceWidth ||
                imported.Spans.Count != source.Spans.Count)
                return false;
            for (int i = 0; i < imported.Spans.Count; i++)
            {
                var left = imported.Spans[i]; var right = source.Spans[i];
                var a = left.Style; var b = right.Style;
                if (left.Start != right.Start || left.Length != right.Length || a.FontKey != b.FontKey ||
                    a.FontSize != b.FontSize || a.UseKerning != b.UseKerning || a.Tracking != b.Tracking ||
                    a.FauxBold != b.FauxBold || !a.Color.Equals(b.Color) || a.StrokePixels != b.StrokePixels ||
                    a.StrokePosition != b.StrokePosition || !a.StrokeColor.Equals(b.StrokeColor))
                    return false;
            }
            return true;
        }

        private static bool TryWidths(PsdLocalImageRect rect, bool[] visibleLines, float baselineY, float step,
            Func<int, int, bool> hasInk, bool checkClipping, out int[] widths)
        {
            widths = null;
            var left = Enumerable.Repeat(rect.Width, visibleLines.Length).ToArray();
            var right = new int[visibleLines.Length];
            int previousLine = -1;
            double firstBand = baselineY - step * 0.8;
            for (int y = 0; y < rect.Height; y++)
            {
                int rowLeft = rect.Width;
                int rowRight = 0;
                for (int x = 0; x < rect.Width; x++)
                {
                    if (!hasInk(x, y)) continue;
                    rowLeft = Math.Min(rowLeft, x);
                    rowRight = x + 1;
                }
                if (rowRight == 0)
                {
                    previousLine = -1;
                    continue;
                }
                int line = (int)Math.Floor((rect.Top + y + 0.5 - firstBand) / step);
                if (line < 0 || line >= visibleLines.Length || !visibleLines[line] ||
                    (previousLine >= 0 && line != previousLine) ||
                    (checkClipping && (rowLeft == 0 || rowRight == rect.Width || y == 0 || y == rect.Height - 1)))
                    return false;
                previousLine = line;
                left[line] = Math.Min(left[line], rowLeft);
                right[line] = Math.Max(right[line], rowRight);
            }
            var measured = new List<int>();
            for (int i = 0; i < visibleLines.Length; i++)
            {
                if (!visibleLines[i]) continue;
                if (right[i] <= left[i]) return false;
                measured.Add(right[i] - left[i]);
            }
            widths = measured.ToArray();
            return true;
        }

        private static bool TrySample(PixelRect node, PsdTextSource source, TextMeshProUGUI text,
            List<OTL_FeatureTag> otherFeatures, PsdLocalImageRect crop, bool[] visibleLines, float step,
            out int[] withKern, out int[] withoutKern)
        {
            withKern = withoutKern = null;
            var scene = EditorSceneManager.NewPreviewScene();
            var previousTarget = RenderTexture.active;
            RenderTexture target = null;
            Texture2D readback = null;
            Material material = null;
            try
            {
                target = new RenderTexture(crop.Width, crop.Height, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                if (!target.Create()) return false;
                readback = new Texture2D(crop.Width, crop.Height, TextureFormat.RGBA32, false, true);
                var cameraObject = new GameObject("文字字距预览相机", typeof(Camera));
                SceneManager.MoveGameObjectToScene(cameraObject, scene);
                var camera = cameraObject.GetComponent<Camera>();
                camera.scene = scene;
                camera.targetTexture = target;
                camera.orthographic = true;
                camera.orthographicSize = crop.Height / 2f;
                camera.transform.position = new Vector3(0, 0, -10);
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.black;
                camera.allowHDR = false;
                camera.allowMSAA = false;
                var canvasObject = new GameObject("文字字距预览画布", typeof(RectTransform), typeof(Canvas));
                SceneManager.MoveGameObjectToScene(canvasObject, scene);
                var canvas = canvasObject.GetComponent<Canvas>();
                // 1 世界单位对应 1 像素；只更新预览 TMP，不触发共享 Editor 的全局 Canvas 刷新。
                canvas.renderMode = RenderMode.WorldSpace;
                canvas.worldCamera = camera;
                ((RectTransform)canvas.transform).sizeDelta = new Vector2(crop.Width, crop.Height);
                canvas.scaleFactor = 1;
                var sample = UnityEngine.Object.Instantiate(text, canvas.transform, false);
                sample.rectTransform.anchorMin = sample.rectTransform.anchorMax = new Vector2(0.5f, 0.5f);
                var layerCenter = new Vector2(node.X + node.Width / 2 - crop.Left - crop.Width / 2f,
                    crop.Top + crop.Height / 2f - node.Y - node.Height / 2);
                var center = layerCenter + text.rectTransform.anchoredPosition;
                sample.rectTransform.anchoredPosition = center;
                material = new Material(text.fontSharedMaterial);
                if (!material.HasProperty("_FaceColor") || !material.HasProperty("_OutlineWidth")) return false;
                foreach (string keyword in new[] { "OUTLINE_ON", "UNDERLAY_ON", "UNDERLAY_INNER", "GLOW_ON", "BEVEL_ON" })
                    material.DisableKeyword(keyword);
                material.SetFloat("_OutlineWidth", 0);
                material.SetColor("_FaceColor", Color.white);
                sample.fontSharedMaterial = material;
                sample.color = Color.white;
                sample.UpdateMeshPadding();
                var originalFeatures = new List<OTL_FeatureTag>(text.fontFeatures);
                return Measure(originalFeatures, out withKern) && Measure(otherFeatures, out withoutKern);

                bool Measure(List<OTL_FeatureTag> features, out int[] widths)
                {
                    widths = null;
                    sample.fontFeatures = features;
                    sample.rectTransform.anchoredPosition = center;
                    sample.ForceMeshUpdate(true, true);
                    var layout = sample.textInfo;
                    if (layout.characterCount == 0 || layout.characterInfo.Take(layout.characterCount)
                        .Any(c => c.isVisible && (c.fontAsset != text.font || c.isUsingAlternateTypeface)))
                        return false;
                    if (source.Alignment == PsdTextAlignment.Left)
                    {
                        sample.rectTransform.anchoredPosition = new Vector2(source.BaselineX - crop.Left - crop.Width / 2f -
                            layout.characterInfo[0].origin, center.y);
                        sample.ForceMeshUpdate(true, true);
                    }
                    // 确认比较的是相同的有效行及基线，而不是裁出了另一行或调整了行距。
                    var present = new bool[visibleLines.Length];
                    for (int i = 0; i < layout.characterCount; i++)
                    {
                        var character = layout.characterInfo[i];
                        if (!character.isVisible) continue;
                        int line = character.lineNumber;
                        if (line >= present.Length || !visibleLines[line]) return false;
                        if (present[line]) continue;
                        var point = sample.transform.TransformPoint(new Vector3(0, character.baseLine, 0));
                        float y = crop.Bottom - camera.WorldToScreenPoint(point).y;
                        if (Math.Abs(y - (source.BaselineY + line * step)) > 0.25f) return false;
                        present[line] = true;
                    }
                    if (!present.SequenceEqual(visibleLines)) return false;
                    camera.Render();
                    RenderTexture.active = target;
                    readback.ReadPixels(new Rect(0, 0, crop.Width, crop.Height), 0, 0, false);
                    var colors = readback.GetPixels32();
                    // 在线性黑底上读取白字覆盖率，不依赖渲染管线写入 Alpha 的行为。
                    return TryWidths(crop, visibleLines, source.BaselineY, step,
                        (x, y) => colors[(crop.Height - 1 - y) * crop.Width + x].r >= 128, true, out widths);
                }
            }
            finally
            {
                RenderTexture.active = previousTarget;
                EditorSceneManager.ClosePreviewScene(scene);
                if (material != null) UnityEngine.Object.DestroyImmediate(material);
                if (readback != null) UnityEngine.Object.DestroyImmediate(readback);
                if (target != null)
                {
                    target.Release();
                    UnityEngine.Object.DestroyImmediate(target);
                }
            }
        }

        private static bool IsUnavailable(Exception error) => error is IOException || error is InvalidDataException ||
            error is UnauthorizedAccessException || error is ArgumentException || error is InvalidOperationException ||
            error is NotSupportedException || error is OverflowException || error is UnityException;

        public void Dispose()
        {
            try { _decoder?.Dispose(); }
            finally { _sourceLock?.Dispose(); }
            _decoder = null;
            _sourceLock = null;
        }
    }
}
