using System;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.TextRuntime;
using TMPro;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    public sealed class PsdTmpPrefabExportResult
    {
        public string AssetPath { get; }
        public int TextLayers { get; }
        public int TextComponents { get; }
        public int PlaceholderRuns { get; }
        public int ImageCount { get; }
        public int KerningAdjustedLayers { get; }
        public int AdvanceCorrectedLayers { get; }
        public int FontSubstitutedLayers { get; }
        public IReadOnlyDictionary<int, string> SkippedTextLayers { get; }
        public PsdPrefabArtifact Artifact { get; }
        public string Diagnostic { get; }
        internal PsdTmpPrefabExportResult(string path, int layers, int components, int placeholders, int images,
            int kerningAdjustedLayers, int advanceCorrectedLayers, int fontSubstitutedLayers, IDictionary<int, string> skipped,
            PsdPrefabArtifact artifact, string diagnostic = "")
        {
            AssetPath = path; TextLayers = layers; TextComponents = components; PlaceholderRuns = placeholders; ImageCount = images;
            KerningAdjustedLayers = kerningAdjustedLayers;
            AdvanceCorrectedLayers = advanceCorrectedLayers;
            FontSubstitutedLayers = fontSubstitutedLayers;
            SkippedTextLayers = new ReadOnlyDictionary<int, string>(new Dictionary<int, string>(skipped));
            Artifact = artifact;
            Diagnostic = diagnostic;
        }
    }

    public static class PsdTmpPrefabExporter
    {
        public const float ThicknessReuseThreshold = 0.005f;
        public const float MaxOutlinePixelError = 0.1f;

        public static PsdTmpPrefabExportResult Export(PsdPrefabPlan plan, IReadOnlyDictionary<int, PsdTextSource> textSources,
            IReadOnlyDictionary<string, TMP_FontAsset> fonts, TMP_FontAsset defaultFont, string assetPath, Func<string, Sprite> resolveSprite,
            PsdTmpRenderingMode renderingMode = PsdTmpRenderingMode.OuterOutline,
            IReadOnlyDictionary<int, string> rejectedLayers = null, PsdImageExportOptions imageOptions = null,
            Func<bool> isCurrent = null, Func<string, float, bool> cancel = null)
            => ExportCore(plan, textSources, fonts, defaultFont, assetPath, resolveSprite, renderingMode,
                rejectedLayers, imageOptions, isCurrent, cancel, null, false);

        internal static PsdTmpPrefabExportResult ExportWithGeneratedTextAssets(PsdPrefabPlan plan,
            IReadOnlyDictionary<int, PsdTextSource> textSources, IReadOnlyDictionary<string, TMP_FontAsset> fonts,
            TMP_FontAsset defaultFont, string assetPath, Func<string, Sprite> resolveSprite,
            PsdTmpRenderingMode renderingMode, IReadOnlyDictionary<int, string> rejectedLayers,
            PsdImageExportOptions imageOptions, Func<bool> isCurrent, Func<string, float, bool> cancel,
            PsdGeneratedTextAssets assets, bool requireExactPath)
            => ExportCore(plan, textSources, fonts, defaultFont, assetPath, resolveSprite, renderingMode,
                rejectedLayers, imageOptions, isCurrent, cancel, assets, requireExactPath);

        // 正式入口装配已完成字库生成的排版计划；缺字占位不能作为 PSD 原稿行宽的证据。
        internal static PsdTmpPrefabExportResult ExportPrepared(PsdPrefabPlan plan,
            IReadOnlyDictionary<int, PsdTextLayoutPlan> preparedPlans, IReadOnlyDictionary<string, TMP_FontAsset> fonts,
            string assetPath, Func<string, Sprite> resolveSprite, PsdTmpRenderingMode renderingMode,
            IReadOnlyDictionary<int, string> rejectedLayers, PsdImageExportOptions imageOptions,
            Func<bool> isCurrent, Func<string, float, bool> cancel, PsdGeneratedTextAssets assets, bool requireExactPath,
            PsdTmpKerningEvidence kerningEvidence, ISet<int> layersWithMissingGlyphs)
            => ExportCore(plan, null, fonts, null, assetPath, resolveSprite, renderingMode, rejectedLayers,
                imageOptions, isCurrent, cancel, assets, requireExactPath, preparedPlans, kerningEvidence, layersWithMissingGlyphs);

        private static PsdTmpPrefabExportResult ExportCore(PsdPrefabPlan plan,
            IReadOnlyDictionary<int, PsdTextSource> textSources, IReadOnlyDictionary<string, TMP_FontAsset> fonts,
            TMP_FontAsset defaultFont, string assetPath, Func<string, Sprite> resolveSprite,
            PsdTmpRenderingMode renderingMode, IReadOnlyDictionary<int, string> rejectedLayers,
            PsdImageExportOptions imageOptions, Func<bool> isCurrent, Func<string, float, bool> cancel,
            PsdGeneratedTextAssets assets, bool requireExactPath,
            IReadOnlyDictionary<int, PsdTextLayoutPlan> preparedPlans = null, PsdTmpKerningEvidence kerningEvidence = null,
            ISet<int> layersWithMissingGlyphs = null)
        {
            if (plan == null || (textSources == null && preparedPlans == null) || fonts == null) throw new ArgumentNullException();
            if (!Enum.IsDefined(typeof(PsdTmpRenderingMode), renderingMode)) throw new ArgumentOutOfRangeException(nameof(renderingMode));
            if (fonts.Values.Any(f => f == null || !EditorUtility.IsPersistent(f)))
                throw new InvalidOperationException("保存 Prefab 前必须提供持久化的 TMP 字库。");
            if (renderingMode == PsdTmpRenderingMode.OuterOutline &&
                fonts.Values.Any(f => (f.normalStyle != 0 || f.boldStyle != 0) && f.atlasPopulationMode != AtlasPopulationMode.Static))
                throw new InvalidOperationException("外描边度量副本仅支持静态字库，不能共享动态字库的可写图集。");
            if (assets != null)
            {
                if (requireExactPath) PsdGeneratedTextAssets.RequireExactOutput(plan, assetPath);
                PsdGeneratedTextAssets.CheckCurrent(isCurrent, cancel);
            }
            var available = new HashSet<string>(fonts.Keys);
            var imageIds = new HashSet<int>(plan.Nodes.Where(n => n.RequiresSprite).Select(n => n.Id));
            var skipped = rejectedLayers?.Where(pair => imageIds.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value) ?? new Dictionary<int, string>();
            var textPlans = new Dictionary<int, PsdTextLayoutPlan>();
            var prefixRules = PsdComponentPrefixRules.GetPrefixes();
            foreach (var node in plan.Nodes.Where(n => n.RequiresSprite && !skipped.ContainsKey(n.Id) &&
                (preparedPlans?.ContainsKey(n.Id) ?? textSources.ContainsKey(n.Id))))
            {
                PsdTextLayoutPlan textPlan;
                if (preparedPlans != null) textPlan = preparedPlans[node.Id];
                else
                {
                    var source = textSources[node.Id];
                    if (source.LayerId != node.Id) throw new InvalidOperationException("文本源图层 ID 与导出节点不一致。");
                    if (!PsdTextLayoutPlanner.TryBuild(source, node.Bounds, available, out textPlan, out string reason))
                    {
                        skipped[node.Id] = reason;
                        continue;
                    }
                }
                var run = textPlan.Runs[0];
                if (!fonts[run.Style.FontKey].HasCharacters(PsdTmpTextBuilder.GlyphText(run.Text), out uint[] missing, false, false))
                {
                    skipped[node.Id] = "选定字库缺字：" + string.Join("、", missing.Distinct().Select(c => "U+" + c.ToString("X4")));
                    continue;
                }
                textPlans.Add(node.Id, textPlan);
            }
            using var images = imageOptions != null && imageOptions.UsePng
                ? PsdImageExportSession.PrepareForPrefab(plan, resolveSprite, imageOptions,
                    plan.Nodes.Where(node => node.RequiresSprite && !textPlans.ContainsKey(node.Id) &&
                        !skipped.ContainsKey(node.Id)).Select(node => node.Id), isCurrent, cancel)
                : null;
            string output = null, resources = null;
            GameObject root = null;
            bool complete = false, resourcesCreated = false;
            using var reuse = new PsdPrefabReuseAssembler();
            try
            {
                // TMP 中间资产不能提前抽取子 Prefab，否则文字转换会破坏嵌套链接。
                if (assets != null)
                {
                    PsdGeneratedTextAssets.CheckCurrent(isCurrent, cancel);
                    // PNG prepare 之后重查，不能让已确认的 AutoBind 主路径被静默改名。
                    if (requireExactPath) PsdGeneratedTextAssets.RequireExactOutput(plan, assetPath);
                }
                // 正式导出的 PNG 与 PSD Sprite 来源共享同一个全拉伸内容容器。
                var visual = PsdPrefabExporter.ExportVisual(plan, assetPath, resolveSprite, assembleReuse: false,
                    imageAssets: images?.Assets, stretchContent: assets != null, solidFills: images?.SolidFills);
                output = visual.AssetPath;
                if (requireExactPath && !string.Equals(output, assetPath, StringComparison.Ordinal))
                    throw new IOException("确认的 Prefab 路径已变化，请重新选择导出路径：" + assetPath);
                resources = Path.ChangeExtension(output, null) + " Materials";
                if (assets == null && textPlans.Count > 0)
                {
                    if (AssetDatabase.IsValidFolder(resources) || File.Exists(resources)) throw new IOException("候选材质目录已存在。");
                    string parent = Path.GetDirectoryName(resources).Replace('\\', '/');
                    if (string.IsNullOrEmpty(AssetDatabase.CreateFolder(parent, Path.GetFileName(resources)))) throw new IOException("候选材质目录创建失败。");
                    resourcesCreated = true;
                }
                var renderFonts = new Dictionary<string, TMP_FontAsset>();
                var metricCopies = new Dictionary<TMP_FontAsset, TMP_FontAsset>();
                foreach (string key in textPlans.Values.Select(p => p.Runs[0].Style.FontKey).Distinct())
                {
                    var font = fonts[key];
                    if (renderingMode == PsdTmpRenderingMode.OuterOutline && (font.normalStyle != 0 || font.boldStyle != 0))
                    {
                        if (!metricCopies.TryGetValue(font, out var copy))
                        {
                            // 仅复制度量资产并共享原图集；绝不修改调用方已有字库或材质。
                            copy = UnityEngine.Object.Instantiate(font);
                            try
                            {
                                copy.name = font.name + " Outline Metrics";
                                copy.normalStyle = 0;
                                copy.boldStyle = 0;
                                string metricsPath = assets == null
                                    ? resources + "/Font Metrics " + (metricCopies.Count + 1) + ".asset"
                                    : assets.FontPath(font.name + " Outline Metrics");
                                if (assets == null) AssetDatabase.CreateAsset(copy, metricsPath);
                                else assets.CreateAsset(copy, metricsPath);
                                metricCopies.Add(font, copy);
                            }
                            catch
                            {
                                if (!EditorUtility.IsPersistent(copy))
                                {
                                    copy.material = null;
                                    copy.atlasTextures = Array.Empty<Texture2D>();
                                    UnityEngine.Object.DestroyImmediate(copy);
                                }
                                throw;
                            }
                        }
                        font = copy;
                    }
                    renderFonts.Add(key, font);
                }
                var materials = new MaterialStore(resources, renderingMode, assets);
                root = PrefabUtility.LoadPrefabContents(output);
                root.SetActive(false);
                var canvas = root.GetComponent<Canvas>();
                var scaler = root.GetComponent<UnityEngine.UI.CanvasScaler>();
                canvas.enabled = false; canvas.scaleFactor = 1; scaler.enabled = false;
                var rootRect = root.GetComponent<RectTransform>();
                rootRect.localScale = Vector3.one; rootRect.sizeDelta = new Vector2(plan.Width, plan.Height);
                var layerRoot = PsdPrefabExporter.ResolveContainer(root.transform, visual.ContentContainerIndices);
                // 在刚生成的中间产物里按稳定计划取回节点，不按名称搜索图层。
                var transforms = new Dictionary<int, RectTransform>();
                var planById = plan.Nodes.ToDictionary(node => node.Id);
                foreach (var node in plan.Nodes)
                {
                    Transform p = node.ParentId.HasValue ? transforms[node.ParentId.Value] : layerRoot;
                    transforms.Add(node.Id, (RectTransform)p.GetChild(node.SiblingIndex));
                }
                // 保留层级容器以维持其他节点坐标和显隐，但被拒绝文本不输出任何可视内容。
                foreach (int id in skipped.Keys)
                {
                    var rect = transforms[id];
                    UnityEngine.Object.DestroyImmediate(rect.GetComponent<UnityEngine.UI.Image>());
                    UnityEngine.Object.DestroyImmediate(rect.GetComponent<CanvasRenderer>());
                }
                // TMP 排版需要可用 Canvas；隔离场景中关闭 Canvas 驱动，再临时激活已有节点。
                var activation = root.GetComponentsInChildren<Transform>(true).ToDictionary(t => t.gameObject, t => t.gameObject.activeSelf);
                foreach (var go in activation.Keys) go.SetActive(true);
                int placeholders = 0, kerningAdjusted = 0, advanceCorrected = 0;
                var rasterAdjusted = new List<string>();
                var arcNotices = new List<string>();
                foreach (var pair in textPlans)
                {
                    var rect = transforms[pair.Key];
                    var image = rect.GetComponent<UnityEngine.UI.Image>();
                    if (image == null) throw new InvalidOperationException("目标图层不是原始 Image 节点。");
                    UnityEngine.Object.DestroyImmediate(image);
                    UnityEngine.Object.DestroyImmediate(rect.GetComponent<CanvasRenderer>());
                    IReadOnlyList<TextMeshProUGUI> built;
                    bool useSourceWidthEvidence = layersWithMissingGlyphs?.Contains(pair.Key) != true;
                    try
                    {
                        built = PsdTmpTextBuilder.Build(rect, pair.Value,
                            run => renderFonts[run.Style.FontKey], materials.Resolve,
                            renderingMode != PsdTmpRenderingMode.OuterOutline,
                            useComponentFillRgb: renderingMode == PsdTmpRenderingMode.OuterOutline,
                            useSourceWidthEvidence: useSourceWidthEvidence);
                    }
                    catch (InvalidOperationException exception)
                    {
                        throw new InvalidOperationException($"文本层「{rect.name}」（ID {pair.Key}）：{exception.Message}", exception);
                    }
                    string fullName = rect.name;
                    bool pureTmpName = prefixRules.TryGetValue("TmpText", out string tmpPrefix) &&
                        PsdComponentPrefixRules.TrySplitName(fullName, prefixRules, out var prefixes, out _) &&
                        prefixes.Split('_').All(prefix => string.Equals(prefix, tmpPrefix, StringComparison.Ordinal));
                    // 正式导出只简化语义名或纯 TMP 绑定名；混合、未知前缀及历史候选沿用旧节点。
                    var text = built.Single();
                    if (useSourceWidthEvidence && kerningEvidence != null &&
                        kerningEvidence.TryAdjust(planById[pair.Key], pair.Value, text, plan.Width, plan.Height))
                        rasterAdjusted.Add($"「{rect.name}」");
                    var direct = assets != null && (pureTmpName || fullName.IndexOf('_') < 0)
                        ? PsdTmpTextBuilder.TryMoveToLayer(rect, text) : null;
                    if (direct != null) text = direct;
                    else if (pureTmpName)
                    {
                        PsdComponentPrefixRules.TrySplitName(fullName, prefixRules, out _, out var semantic);
                        rect.name = semantic;
                        text.name = fullName;
                    }
                    var textPlan = pair.Value;
                    string arcNotice = textPlan.ArcNotice;
                    if (textPlan.Arc is { } arc)
                    {
                        var b = arc.Bounds;
                        // 直接挂层与兼容子节点都使用同一 PSD 基线锚点，不修改 RectTransform。
                        float originX = textPlan.BaselineX - (text == direct ? 0f : text.rectTransform.anchoredPosition.x);
                        var component = text.gameObject.AddComponent<PsdTmpArc>();
                        if (!component.Configure(new Rect(b.X, b.Y, b.Width, b.Height), arc.Bend, arc.Rotation, originX,
                            textPlan.Alignment == PsdTextAlignment.Center))
                        {
                            UnityEngine.Object.DestroyImmediate(component);
                            arcNotice = "当前排版无法稳定应用弧形，已保留平直文字。";
                        }
                    }
                    if (!string.IsNullOrEmpty(arcNotice)) arcNotices.Add($"文字层「{fullName}」（ID {pair.Key}）：{arcNotice}");
                    int instances = PsdPrefabReuseAssembler.InstanceCount(plan, pair.Key);
                    placeholders += pair.Value.Runs.Count(r => r.IsPlaceholder) * instances;
                    if (pair.Value.Runs.Any(r => r.Style.UseKerning) && !text.fontFeatures.Contains(UnityEngine.TextCore.OTL_FeatureTag.kern)) kerningAdjusted += instances;
                    if (pair.Value.Runs.Count == 1 && !pair.Value.Runs[0].IsPlaceholder && pair.Value.Runs[0].Style.FauxBold)
                    {
                        float baselineSpacing = pair.Value.Runs[0].Style.Tracking / 10 + PsdTmpTextBuilder.CandidateBoldAdvance - text.font.boldSpacing;
                        if (Mathf.Abs(text.characterSpacing - baselineSpacing) > 0.0001f) advanceCorrected += instances;
                    }
                }
                root.SetActive(false);
                foreach (var pair in activation.Where(p => p.Key != root)) pair.Key.SetActive(pair.Value);
                canvas.enabled = true; scaler.enabled = true;
                rootRect.localScale = Vector3.one;
                PsdScrollListTemplate.Assemble(plan, transforms);
                reuse.Assemble(plan, output, transforms);
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, output, out bool saved);
                if (!saved || prefab == null) throw new IOException("TMP 候选 Prefab 保存失败。");
                prefab.SetActive(true);
                PrefabUtility.SavePrefabAsset(prefab, out bool activated);
                if (!activated) throw new IOException("TMP 候选 Prefab 激活状态保存失败。");
                var syncManifest = assets == null ? null : CaptureSyncManifest(plan, root.transform, layerRoot, transforms);
                var result = new PsdTmpPrefabExportResult(output,
                    textPlans.Keys.Sum(id => PsdPrefabReuseAssembler.InstanceCount(plan, id)),
                    root.GetComponentsInChildren<TextMeshProUGUI>(true).Length, placeholders,
                    root.GetComponentsInChildren<UnityEngine.UI.Image>(true).Length, kerningAdjusted, advanceCorrected,
                    textPlans.Where(p => p.Value.FontSubstituted).Sum(p => PsdPrefabReuseAssembler.InstanceCount(plan, p.Key)),
                    skipped, PsdPrefabArtifactFactory.Create(output, syncManifest), string.Join("\n",
                        new[]
                        {
                            reuse.Diagnostic, images?.Summary,
                            string.Join("\n", arcNotices.Select(notice => "弧形限制 · " + notice)),
                            rasterAdjusted.Count == 0 ? "" : $"依据 PSD 已保存字面关闭多行字偶距：{string.Join("、", rasterAdjusted)}。"
                        }.Where(value => !string.IsNullOrEmpty(value))));
                if (assets != null) PsdGeneratedTextAssets.CheckCurrent(isCurrent, cancel);
                images?.Complete();
                complete = true;
                reuse.Complete();
                return result;
            }
            finally
            {
                if (root != null) PrefabUtility.UnloadPrefabContents(root);
                if (!complete)
                {
                    if (output != null) AssetDatabase.DeleteAsset(output);
                    if (resourcesCreated) AssetDatabase.DeleteAsset(resources);
                }
            }
        }

        private static PsdPrefabManifest CaptureSyncManifest(PsdPrefabPlan plan, Transform root, Transform content,
            IReadOnlyDictionary<int, RectTransform> transforms)
        {
            var entries = new List<PsdPrefabManifestEntry>();
            foreach (var node in plan.Nodes)
            {
                var rect = transforms[node.Id];
                // 复用被装配为嵌套 Prefab 的节点不作为主 Prefab 可写对象登记。
                if (rect == null || !rect.IsChildOf(root) || PrefabUtility.IsPartOfPrefabInstance(rect.gameObject)) continue;
                var path = PsdPrefabExporter.GetContainerIndices(root, rect);
                entries.Add(new PsdPrefabManifestEntry(node.Id, node.Name, node.Usage, path));
            }
            return new PsdPrefabManifest(plan, entries, PsdPrefabExporter.GetContainerIndices(root, content));
        }


        private sealed class MaterialStore
        {
            private readonly string _folder;
            private readonly PsdTmpRenderingMode _renderingMode;
            private readonly Dictionary<string, List<Material>> _materials = new Dictionary<string, List<Material>>();
            private readonly PsdGeneratedTextAssets _assets;
            private int _materialCount;
            public MaterialStore(string folder, PsdTmpRenderingMode renderingMode, PsdGeneratedTextAssets assets)
            { _folder = folder; _renderingMode = renderingMode; _assets = assets; }
            public Material Resolve(PsdTextRunPlan run, TMP_FontAsset font, float scale)
            {
                var style = run.Style;
                bool byPsd = _renderingMode == PsdTmpRenderingMode.OuterOutline;
                bool outside = byPsd && style.StrokePosition == PsdTextStrokePosition.Outside;
                var material = new Material(font.material);
                try
                {
                    if (byPsd && !outside && material.shader.name == PsdTmpOuterStroke.UserShaderName)
                        material.shader = Shader.Find("TextMeshPro/Mobile/Distance Field") ??
                            throw new InvalidOperationException("未找到 TMP 标准 SDF Shader。");
                    if (material.shader.name != "TextMeshPro/Mobile/Distance Field" && material.shader.name != "TextMeshPro/Distance Field" &&
                        material.shader.name != PsdTmpOuterStroke.UserShaderName)
                        throw new InvalidOperationException("候选导出仅支持已验证的 SDF Shader。");
                    foreach (string keyword in new[] {"OUTLINE_ON", "UNDERLAY_ON", "UNDERLAY_INNER", "GLOW_ON", "BEVEL_ON", "RATIOS_OFF"}) material.DisableKeyword(keyword);
                    foreach (string name in new[] {"_OutlineWidth", "_FaceDilate", "_OutlineSoftness", "_UnderlayDilate", "_UnderlaySoftness", "_Sharpness"})
                        if (material.HasProperty(name)) material.SetFloat(name, 0);
                    bool glyphLocalBold = !run.IsPlaceholder && PsdTmpGlyphLocalBold.IsEnabled(_renderingMode, style.FontKey);
                    float normal = run.IsPlaceholder ? 0 : font.normalStyle;
                    float bold = run.IsPlaceholder || glyphLocalBold ? 0 : PsdTmpOuterStroke.DefaultBoldWeight;
                    material.SetFloat("_WeightNormal", normal); material.SetFloat("_WeightBold", bold);
                    // 填充 RGB 交给 TMP 顶点色；PSD 填充 Alpha 仍独立于整段淡出和描边 Alpha。
                    material.SetColor("_FaceColor", byPsd
                        ? new Color(1, 1, 1, style.Color.A) : ColorOf(style.Color));
                    ShaderUtilities.UpdateShaderRatios(material);
                    if (byPsd)
                    {
                        if (outside)
                        {
                            PsdTmpOuterStroke.ConfigureOuterOutline(material, style.StrokePixels, scale, bold);
                            material.SetColor("_OutlineColor", ColorOf(style.StrokeColor));
                        }
                        else if (style.StrokePosition == PsdTextStrokePosition.Center)
                        {
                            ConfigureCenteredOutline(material, style.StrokePixels, scale, Mathf.Max(normal, bold));
                            material.SetColor("_OutlineColor", ColorOf(style.StrokeColor));
                        }
                    }
                    else if (!run.IsPlaceholder)
                    {
                        if (style.StrokePosition == PsdTextStrokePosition.Center)
                            throw new InvalidOperationException("实验描边模式不支持 PSD 居中描边，请使用正式导出入口。");
                        PsdTmpOuterStroke.Configure(material, style.StrokePixels, scale, bold);
                        if (glyphLocalBold) PsdTmpGlyphLocalBold.Configure(material, font);
                        material.SetColor("_OutlineColor", ColorOf(style.StrokeColor));
                    }
                    // 其他属性和关键字严格一致，仅正式外描边模式允许有限的 Thickness 差值。
                    material.name = "PSD TMP Style";
                    bool approximate = outside;
                    float thickness = material.GetFloat("_OutlineWidth");
                    if (approximate) material.SetFloat("_OutlineWidth", 0);
                    string key = font.GetInstanceID() + "|" + EditorJsonUtility.ToJson(material);
                    if (approximate) material.SetFloat("_OutlineWidth", thickness);
                    if (_materials.TryGetValue(key, out var candidates))
                    {
                        Material nearest = null;
                        float nearestDifference = float.PositiveInfinity;
                        foreach (var cached in candidates)
                        {
                            float difference = Mathf.Abs(cached.GetFloat("_OutlineWidth") - thickness);
                            bool reusable = difference == 0 || (approximate &&
                                difference < ThicknessReuseThreshold &&
                                difference * (material.GetFloat("_GradientScale") - 1) * scale <= MaxOutlinePixelError);
                            if (reusable && difference < nearestDifference)
                            {
                                nearest = cached;
                                nearestDifference = difference;
                            }
                        }
                        if (nearest != null)
                        {
                            UnityEngine.Object.DestroyImmediate(material);
                            return nearest;
                        }
                    }
                    // TMP 的预设检索先按字体名称首词搜索材质，再核对图集引用。
                    string prefix = new string(font.name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
                    material.name = $"{prefix} - {DescribeStyle(material)} - {(_materialCount + 1).ToString("D2", CultureInfo.InvariantCulture)}";
                    string path = _assets == null
                        ? AssetDatabase.GenerateUniqueAssetPath(_folder + "/" + material.name + ".mat")
                        : _assets.MaterialPath(material.name);
                    if (_assets == null) AssetDatabase.CreateAsset(material, path);
                    else _assets.CreateAsset(material, path);
                    AssetDatabase.SaveAssetIfDirty(material);
                    if (candidates == null) _materials.Add(key, candidates = new List<Material>());
                    // 保留首次生成的代表值，不平均、不因后续请求而扩大同一簇的范围。
                    candidates.Add(material);
                    _materialCount++;
                    return material;
                }
                catch { if (!EditorUtility.IsPersistent(material)) UnityEngine.Object.DestroyImmediate(material); throw; }
            }

            // 在复用判定之后读取实际保存的 Shader 参数，名称不参与材质比较。
            private static string DescribeStyle(Material material)
            {
                string Number(string property) => material.GetFloat(property).ToString("R", CultureInfo.InvariantCulture);
                string Hex(string property) => ColorUtility.ToHtmlStringRGBA(material.GetColor(property));
                bool enabled = material.IsKeywordEnabled("OUTLINE_ON");
                string mode = !enabled ? "Off" : material.shader.name switch
                {
                    PsdTmpOuterStroke.UserShaderName when material.GetFloat("_OutlineMode") >= 0.5f => "Out",
                    PsdTmpOuterStroke.ShaderName => "OutX",
                    PsdTmpGlyphLocalBold.ShaderName => "OutG",
                    _ => "Ctr"
                };
                string style = $"{mode} T{Number("_OutlineWidth")}";
                if (enabled) style += $" S{Hex("_OutlineColor")}";
                if (!material.GetColor("_FaceColor").Equals(Color.white)) style += $" F{Hex("_FaceColor")}";
                // W 依次记录常规与粗体字重。
                return style + $" W{Number("_WeightNormal")}_{Number("_WeightBold")}";
            }

            private static void ConfigureCenteredOutline(Material material, float pixels, float glyphScale, float maximumWeight)
            {
                float gradient = material.GetFloat("_GradientScale");
                float ratio = material.GetFloat("_ScaleRatioA");
                if (!float.IsFinite(gradient) || gradient <= 1 || !float.IsFinite(glyphScale) || glyphScale <= 0 ||
                    !float.IsFinite(ratio) || ratio <= 0)
                    throw new InvalidOperationException("PSD 居中描边需要可用的 TMP 距离场和字形缩放。");
                // 标准 SDF 将总宽度均分到字面两侧。只接受 RatioA 不变的范围，避免字重边界随描边移动。
                float target = pixels / (2 * gradient * glyphScale);
                float width = target / ratio;
                if (!float.IsFinite(width) || width <= 0 || width > 1 || maximumWeight / 4 + width > 1)
                    throw new InvalidOperationException($"当前字库距离场余量不足以表达 {pixels:G} px 居中描边。");
                material.SetFloat("_OutlineWidth", width);
                material.EnableKeyword("OUTLINE_ON");
                ShaderUtilities.UpdateShaderRatios(material);
                float updatedRatio = material.GetFloat("_ScaleRatioA");
                if (!float.IsFinite(updatedRatio) || Mathf.Abs(updatedRatio - ratio) > 0.0001f ||
                    Mathf.Abs(width * updatedRatio - target) > 0.0001f)
                    throw new InvalidOperationException("TMP 最终描边参数不能保持 PSD 居中边界。");
            }
            private static Color ColorOf(PsdTextColor c) => new Color(c.R, c.G, c.B, c.A);
        }
    }
}
