using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PsdTools;
using PsdTools.Constants;
using PsdTools.Layers;
using PsdTools.Psd;
using PsdUiWorkbench.Core;
using Color32 = UnityEngine.Color32;

namespace PsdUiWorkbench.Infrastructure
{
    internal readonly struct PsdLocalImageRect
    {
        internal const int TextEvidenceMaxPixels = 1024 * 1024;
        internal readonly int Left, Top, Width, Height;
        internal int Right => checked(Left + Width);
        internal int Bottom => checked(Top + Height);
        internal bool Empty => Width <= 0 || Height <= 0;

        internal PsdLocalImageRect(int left, int top, int width, int height)
        { Left = left; Top = top; Width = width; Height = height; }

        internal static PsdLocalImageRect FromPlan(PixelRect rect)
        {
            int left = Integral(rect.X), top = Integral(rect.Y);
            int width = Integral(rect.Width), height = Integral(rect.Height);
            ValidateSize(width, height);
            return new PsdLocalImageRect(left, top, width, height);
        }

        private static int Integral(float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value) || Math.Abs(value) > 100000000 ||
                Math.Abs(value - Math.Round(value)) > 0.001)
                throw new InvalidOperationException("图片原始矩形必须是有效的整数像素坐标，不能静默缩放或移动布局。");
            return (int)Math.Round(value);
        }

        internal static void ValidateSize(int width, int height)
        {
            if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
                throw new InvalidOperationException("图片尺寸必须在 1 到 16384 像素之间。");
            if ((long)width * height * 4 > 64L * 1024 * 1024)
                throw new InvalidOperationException("原始图片、图层、输出或蒙版的 RGBA 像素超过单图 64 MiB 安全预算；请缩小原图或拆分资源，不能靠裁剪小输出后解压超大源图。");
        }

        internal static PsdLocalImageRect Intersect(PsdLocalImageRect a, PsdLocalImageRect b)
        {
            int left = Math.Max(a.Left, b.Left), top = Math.Max(a.Top, b.Top);
            return new PsdLocalImageRect(left, top, Math.Max(0, Math.Min(a.Right, b.Right) - left),
                Math.Max(0, Math.Min(a.Bottom, b.Bottom) - top));
        }

        internal static PsdLocalImageRect Union(PsdLocalImageRect a, PsdLocalImageRect b)
        {
            if (a.Empty) return b;
            if (b.Empty) return a;
            int left = Math.Min(a.Left, b.Left), top = Math.Min(a.Top, b.Top);
            return new PsdLocalImageRect(left, top, checked(Math.Max(a.Right, b.Right) - left),
                checked(Math.Max(a.Bottom, b.Bottom) - top));
        }
    }

    // 仅处理文档内的通道数据，不访问旧导入器，不写 PSD，也不调用 Photoshop 或其他进程。
    internal sealed class PsdLocalImageDecoder : IDisposable
    {
        private PsdImage _image;
        private readonly Dictionary<int, Layer> _layers = new Dictionary<int, Layer>();
        private readonly Dictionary<Layer, PsdLocalImageRect> _bounds = new Dictionary<Layer, PsdLocalImageRect>();
        private readonly HashSet<int> _duplicateIds = new HashSet<int>();
        private readonly PsdIccProfileInfo _iccProfile;

        internal PsdLocalImageDecoder(string path)
        {
            _image = PsdImage.Open(path);
            try
            {
                // 分层导出从不读取整图合并缓存，立即释放它，避免同时保留整图和所有图层。
                if (_image.Document.ImageData != null) _image.Document.ImageData.RawData = null;
                var resources = _image.Document.ImageResources;
                int profileCount = 0;
                byte[] profile = null;
                if (resources != null)
                {
                    foreach (var resource in resources.Resources)
                    {
                        if (resource.Id != 1039) continue;
                        profileCount++;
                        profile = resource.Data;
                    }
                }
                if (profileCount > 1)
                    _iccProfile = new PsdIccProfileInfo(false, "冲突的 ICC", "文档存在多个 ICC 配置，请先修复源文件的色彩配置。");
                else if (profileCount == 1)
                    _iccProfile = PsdIccProfile.Inspect(profile ?? Array.Empty<byte>());
                foreach (var layer in _image)
                {
                    if (!layer.LayerId.HasValue) continue;
                    int id = layer.LayerId.Value;
                    if (_layers.ContainsKey(id)) _duplicateIds.Add(id);
                    else _layers.Add(id, layer);
                }
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        // 字偶距判断只看文字层保存的字面，不使用合成图、裁切后的 Sprite 或图层效果。
        internal bool TryReadTextAlpha(int id, out PsdLocalImageRect rect, out byte[] alpha)
        {
            rect = default;
            alpha = null;
            if (_image == null) throw new ObjectDisposedException(nameof(PsdLocalImageDecoder));
            if (_image.Depth != 8 || _image.ColorMode != ColorMode.RGB || _duplicateIds.Contains(id) ||
                !_layers.TryGetValue(id, out var layer) || layer.IsGroup || !ContainsAny(layer, "TySh") ||
                !HasChannel(layer, ChannelId.TransparencyMask))
                return false;
            // 蒙版、裁切和非满透明度使字形的可见边界不再可靠；不尝试从中反推排版。
            for (var current = layer; current?.Record != null; current = current.Parent)
                if (current.IsClipped || current.Opacity != 255 || FillOpacity(current) != 255 ||
                    (current.Mask != null && !current.Mask.IsDisabled) ||
                    ContainsAny(current, "vmsk", "vsms", "FXid", "FEid", "FMsk", "artb", "artd", "abdd"))
                    return false;

            rect = new PsdLocalImageRect(layer.Left, layer.Top, layer.Width, layer.Height);
            if (rect.Empty || (long)rect.Width * rect.Height > PsdLocalImageRect.TextEvidenceMaxPixels)
                return false;
            try
            {
                alpha = Channel(layer, ChannelId.TransparencyMask, checked(rect.Width * rect.Height), true);
                return true;
            }
            finally { ClearLayerCache(layer); }
        }

        private Layer RequireLayer(int id)
        {
            if (_image == null) throw new ObjectDisposedException(nameof(PsdLocalImageDecoder));
            if (_image.Depth != 8 || _image.ColorMode != ColorMode.RGB)
                throw new InvalidOperationException($"图层 ID {id}：PSD 位深 {_image.Depth}、颜色模式 {_image.ColorMode} 尚未支持；仅支持 8 位 RGB，不能把高位深字节当作 8 位通道。");
            if (_duplicateIds.Contains(id))
                throw new InvalidOperationException($"PSD 中图层 ID {id} 重复，无法可靠匹配原图层。");
            if (!_layers.TryGetValue(id, out var layer))
                throw new InvalidOperationException($"PSD 原文件中找不到稳定图层 ID {id}；不会按名称或顺序猜测替代图层。");
            return layer;
        }

        internal IReadOnlyList<PsdImageRenderIssue> Inspect(int id, PsdSolidFillPolicy policy, bool allowUnverified,
            out PsdSolidColorFill? solidFill)
        {
            var layer = RequireLayer(id);
            solidFill = null;
            if (policy != PsdSolidFillPolicy.Disabled && TrySolidFill(layer, out var fill))
            {
                var nativeIssues = InspectAppearance(layer, true);
                if (nativeIssues.Count == 0)
                {
                    if (!fill.Rounded || policy == PsdSolidFillPolicy.SimplifyRoundedRectangles)
                        solidFill = fill;
                    else
                        Issue(nativeIssues, layer, "纯色圆角矩形。可选择「将纯色圆角矩形简化为直角」；如需保留圆角，请在 PSD 副本中栅格化。", true);
                    return nativeIssues;
                }
            }
            return allowUnverified ? Array.Empty<PsdImageRenderIssue>() : InspectAppearance(layer);
        }

        private List<PsdImageRenderIssue> InspectAppearance(Layer layer, bool nativeFill = false)
        {
            var issues = new List<PsdImageRenderIssue>();
            if (_iccProfile != null && !_iccProfile.IsVerifiedSrgb)
                Issue(issues, null, "未验证的 ICC「" + _iccProfile.Description + "」：" + _iccProfile.Diagnostic);
            if (_image.Document.LayerAndMaskInfo?.GlobalMask?.RawData?.Length > 0)
                Issue(issues, null, "文档含未验证的全局蒙版。");
            if (nativeFill) InspectLayer(layer, issues, true);
            else InspectSubtree(layer, issues);
            for (var ancestor = layer.Parent; ancestor?.Record != null; ancestor = ancestor.Parent)
            {
                InspectLayer(ancestor, issues);
                if (ancestor.Opacity != 255 || FillOpacity(ancestor) != 255)
                    Issue(issues, ancestor, "上级组透明度需要整体隔离合成，不能保证拆分子层后等效；允许复核时仅对当前输出应用一次。");
                if (ancestor.Mask != null && !ancestor.Mask.IsDisabled && (nativeFill || VisibleContributors(ancestor) > 1))
                    Issue(issues, ancestor, "上级组蒙版需要先合成后遮罩，无法保持独立输出的外观。");
            }
            InspectDependencies(layer, issues);
            return issues;
        }

        internal PsdImagePixels Read(int id, PsdLocalImageRect rect, bool allowUnverified, Action<string> report)
        {
            var layer = RequireLayer(id);
            var issues = InspectAppearance(layer);
            if (issues.Count > 0 && !allowUnverified)
                throw new InvalidOperationException("本地严格模式拒绝未验证的渲染内容：\n" + string.Join("\n", issues));
            if (_iccProfile?.IsVerifiedSrgb == true) report("文档 ICC：" + _iccProfile.Diagnostic);
            foreach (var issue in issues)
                report(issue + " 已显式允许原始图层缓存及受支持的透明度/像素蒙版输出，不保证与 Photoshop 等效。");

            try
            {
                byte[] rgba = Render(layer, rect, allowUnverified);
                // 原始通道从未应用图层透明度和像素蒙版；自身在 Render 中只烘焙一次，上级仅在此处理。
                for (var ancestor = layer.Parent; ancestor?.Record != null; ancestor = ancestor.Parent)
                    ApplyAppearance(ancestor, rect, rgba);
                return new PsdImagePixels(rect.Width, rect.Height, rgba);
            }
            finally { _image.ClearDecompressedCaches(); }
        }

        private void InspectSubtree(Layer layer, List<PsdImageRenderIssue> issues)
        {
            InspectLayer(layer, issues);
            if (!layer.IsGroup) return;
            foreach (var child in layer.Children)
                if (child.Visible) InspectSubtree(child, issues);
        }

        private static void InspectLayer(Layer layer, List<PsdImageRenderIssue> issues, bool nativeFill = false)
        {
            string blend = layer.Record?.BlendModeKeyRaw;
            if (blend != "norm" && !(layer.IsGroup && blend == "pass"))
                Issue(issues, layer, $"未支持的混合模式「{blend ?? layer.BlendMode.ToString()}」。");
            if (layer.IsGroup)
            {
                var sectionBlend = layer.TaggedBlocks?.GetSectionDividerBlendMode();
                if (sectionBlend.HasValue && sectionBlend != BlendMode.Normal && sectionBlend != BlendMode.PassThrough)
                    Issue(issues, layer, $"分组节混合模式 {sectionBlend} 未支持。");
                var mode = sectionBlend ?? layer.BlendMode;
                if (mode == BlendMode.PassThrough && (layer.Opacity != 255 || FillOpacity(layer) != 255 ||
                    (layer.Mask != null && !layer.Mask.IsDisabled)))
                    Issue(issues, layer, "穿透组的透明度或蒙版依赖组外背景，当前仅验证普通隔离组合成。");
            }
            if (layer.IsClipped) Issue(issues, layer, "含剪贴关系，需要下方基底图层共同渲染。");
            if (IsAdjustment(layer)) Issue(issues, layer, "真实调整层依赖下方合成内容；请在 PSD 副本中将调整效果与受影响图层一并栅格化，或关闭不需要的调整。");
            if (!nativeFill && IsFill(layer))
                Issue(issues, layer, "当前输出需要栅格化此填充形状；请在 PSD 副本中栅格化该图层。");
            if (ContainsAny(layer, "lfx2", "lmfx", "lrFX"))
                Issue(issues, layer, "含图层样式，当前未验证全部效果、扩边和混合；复核输出保留原始通道，不重建样式。");
            if (ContainsAny(layer, "vstk", "vscg") || (!nativeFill && !IsFill(layer) && ContainsAny(layer, "vmsk", "vsms", "vogk")))
                Issue(issues, layer, "含矢量蒙版或矢量描边，当前未可靠光栅化。");
            if (ContainsAny(layer, "FXid", "FEid", "FMsk", "artb", "artd", "abdd"))
                Issue(issues, layer, "含智能滤镜、滤镜蒙版或画板裁切，当前未可靠渲染。");
            byte[] knockout = layer.TaggedBlocks?.GetData("knko");
            if (knockout != null && Array.Exists(knockout, b => b != 0))
                Issue(issues, layer, "含非默认挖空混合设置。");
            if (!NeutralBlendRanges(layer.Record?.BlendingRangesRaw))
                Issue(issues, layer, "含非默认混合颜色带设置。");
            byte[] fill = layer.TaggedBlocks?.GetData("iOpa");
            if (fill != null && fill.Length != 1)
                Issue(issues, layer, "填充不透明度数据长度未验证。");
            var mask = layer.Mask;
            if (mask != null && !mask.IsDisabled)
            {
                if (mask.Width < 0 || mask.Height < 0)
                    Issue(issues, layer, "像素蒙版矩形无效。");
                if (mask.RawData == null || mask.RawData.Length != 20 ||
                    (mask.Flags & ~(MaskFlags.PositionRelativeToLayer | MaskFlags.MaskDisabled | MaskFlags.InvertMaskOnBlend)) != 0)
                    Issue(issues, layer, "含蒙版密度、羽化、真实蒙版或未验证蒙版参数；复核时只应用基础像素蒙版。");
                if (mask.Width > 0 && mask.Height > 0 && !HasChannel(layer, ChannelId.UserLayerMask))
                    Issue(issues, layer, "像素蒙版缺少通道，复核输出不会猜测其覆盖范围。");
            }
        }

        private static void InspectDependencies(Layer layer, List<PsdImageRenderIssue> issues)
        {
            for (var branch = layer; branch.Parent != null; branch = branch.Parent)
            {
                var siblings = branch.Parent.Children;
                int index = -1;
                for (int i = 0; i < siblings.Count; i++)
                    if (ReferenceEquals(siblings[i], branch)) { index = i; break; }
                // PsdTools 的原文件树按从下到上保存；上方调整层和穿透组可能改变当前图层。
                for (int i = index + 1; i < siblings.Count; i++)
                {
                    var sibling = siblings[i];
                    if (!sibling.Visible) continue;
                    InspectAdjustmentDependency(sibling, issues);
                }
                if (index >= 0 && !branch.IsClipped)
                {
                    for (int i = index + 1; i < siblings.Count && siblings[i].IsClipped; i++)
                        if (siblings[i].Visible)
                            Issue(issues, siblings[i], $"剪贴到下方图层 ID {branch.LayerId}，不能将基底当作无依赖的独立输出。");
                }
            }
        }

        private static void InspectAdjustmentDependency(Layer layer, List<PsdImageRenderIssue> issues)
        {
            if (!layer.IsClipped && IsAdjustment(layer))
                Issue(issues, layer, "上方调整层会改变当前输出的合成外观；请在 PSD 副本中烘焙受影响区域，或关闭不需要的调整。");
            if (!layer.IsGroup) return;
            var mode = layer.TaggedBlocks?.GetSectionDividerBlendMode() ?? layer.BlendMode;
            if (mode != BlendMode.PassThrough) return;
            foreach (var child in layer.Children)
                if (child.Visible) InspectAdjustmentDependency(child, issues);
        }

        private static int VisibleContributors(Layer layer)
        {
            if (!layer.IsGroup) return layer.HasPixels() ? 1 : 0;
            int count = 0;
            foreach (var child in layer.Children)
            {
                if (child.Visible) count += VisibleContributors(child);
                if (count > 1) return 2;
            }
            return count;
        }

        private byte[] Render(Layer layer, PsdLocalImageRect rect, bool allowUnverified)
        {
            PsdLocalImageRect.ValidateSize(rect.Width, rect.Height);
            if (!layer.IsGroup && layer.HasPixels())
                PsdLocalImageRect.ValidateSize(layer.Width, layer.Height);
            var rgba = new byte[checked(rect.Width * rect.Height * 4)];
            if (layer.IsGroup)
            {
                foreach (var child in layer.Children)
                {
                    if (!child.Visible) continue;
                    var childRect = PsdLocalImageRect.Intersect(rect, ContentBounds(child));
                    if (childRect.Empty) continue;
                    // 无缓存的调整层只在显式复核的合并组中跳过，差异已在 InspectSubtree 报告。
                    if (!child.IsGroup && !child.HasPixels() && allowUnverified && IsAdjustment(child)) continue;
                    byte[] childRgba = Render(child, childRect, allowUnverified);
                    Composite(rgba, rect, childRgba, childRect);
                }
            }
            else
            {
                if (!layer.HasPixels())
                    throw new InvalidOperationException($"图层 ID {layer.LayerId}：没有可解码的原始像素缓存，不能使用导入后的 Sprite 代替。");
                try
                {
                    int count = checked(layer.Width * layer.Height);
                    byte[] red = Channel(layer, ChannelId.Channel0, count, true);
                    byte[] green = Channel(layer, ChannelId.Channel1, count, true);
                    byte[] blue = Channel(layer, ChannelId.Channel2, count, true);
                    byte[] alpha = Channel(layer, ChannelId.TransparencyMask, count, false);
                    var intersection = PsdLocalImageRect.Intersect(rect, ContentBounds(layer));
                    for (int y = intersection.Top; y < intersection.Bottom; y++)
                    for (int x = intersection.Left; x < intersection.Right; x++)
                    {
                        int src = (y - layer.Top) * layer.Width + x - layer.Left;
                        int dst = PixelIndex(rect, x, y);
                        rgba[dst] = red[src]; rgba[dst + 1] = green[src]; rgba[dst + 2] = blue[src];
                        rgba[dst + 3] = alpha == null ? (byte)255 : alpha[src];
                    }
                }
                finally { ClearLayerCache(layer); }
            }
            ApplyAppearance(layer, rect, rgba);
            return rgba;
        }

        private PsdLocalImageRect ContentBounds(Layer layer)
        {
            if (_bounds.TryGetValue(layer, out var cached)) return cached;
            var rect = new PsdLocalImageRect(layer.Left, layer.Top, layer.Width, layer.Height);
            if (layer.IsGroup)
            {
                rect = default;
                foreach (var child in layer.Children)
                    if (child.Visible) rect = PsdLocalImageRect.Union(rect, ContentBounds(child));
            }
            _bounds.Add(layer, rect);
            return rect;
        }

        private static void ApplyAppearance(Layer layer, PsdLocalImageRect rect, byte[] rgba)
        {
            var mask = layer.Mask;
            byte[] maskPixels = null;
            bool enabled = mask != null && !mask.IsDisabled;
            if (enabled && mask.Width > 0 && mask.Height > 0 && HasChannel(layer, ChannelId.UserLayerMask))
            {
                PsdLocalImageRect.ValidateSize(mask.Width, mask.Height);
                ValidateEncodedChannel(layer, ChannelId.UserLayerMask, checked(mask.Width * mask.Height));
                maskPixels = layer.GetMaskChannelData();
                if (maskPixels == null || maskPixels.LongLength != (long)mask.Width * mask.Height)
                    throw new InvalidOperationException($"图层 ID {layer.LayerId}：像素蒙版通道长度与矩形不一致。");
            }
            bool canApplyMask = enabled && (maskPixels != null || mask.Width == 0 || mask.Height == 0);
            double opacity = layer.Opacity / 255.0 * FillOpacity(layer) / 255.0;
            if (!canApplyMask && opacity == 1) return;
            int maskLeft = mask?.Left ?? 0, maskTop = mask?.Top ?? 0;
            if (canApplyMask && mask.IsPositionRelativeToLayer)
            { maskLeft = checked(maskLeft + layer.Left); maskTop = checked(maskTop + layer.Top); }
            try
            {
                for (int y = rect.Top; y < rect.Bottom; y++)
                for (int x = rect.Left; x < rect.Right; x++)
                {
                    int p = PixelIndex(rect, x, y) + 3;
                    double factor = opacity;
                    if (canApplyMask)
                    {
                        int mx = x - maskLeft, my = y - maskTop;
                        byte value = mask.DefaultColor;
                        if (maskPixels != null && mx >= 0 && my >= 0 && mx < mask.Width && my < mask.Height)
                            value = maskPixels[my * mask.Width + mx];
                        if ((mask.Flags & MaskFlags.InvertMaskOnBlend) != 0) value = (byte)(255 - value);
                        factor *= value / 255.0;
                    }
                    rgba[p] = (byte)Math.Round(rgba[p] * factor, MidpointRounding.AwayFromZero);
                }
            }
            finally { ClearLayerCache(layer); }
        }

        private static void Composite(byte[] destination, PsdLocalImageRect dstRect, byte[] source, PsdLocalImageRect srcRect)
        {
            for (int y = srcRect.Top; y < srcRect.Bottom; y++)
            for (int x = srcRect.Left; x < srcRect.Right; x++)
            {
                int s = PixelIndex(srcRect, x, y), d = PixelIndex(dstRect, x, y);
                int sa = source[s + 3], da = destination[d + 3];
                if (sa == 0) continue;
                if (da == 0 || sa == 255)
                { Buffer.BlockCopy(source, s, destination, d, 4); continue; }
                int alpha = sa * 255 + da * (255 - sa);
                for (int c = 0; c < 3; c++)
                    destination[d + c] = (byte)((source[s + c] * sa * 255 + destination[d + c] * da * (255 - sa) + alpha / 2) / alpha);
                destination[d + 3] = (byte)((alpha + 127) / 255);
            }
        }

        private static int PixelIndex(PsdLocalImageRect rect, int x, int y) =>
            ((rect.Height - 1 - (y - rect.Top)) * rect.Width + x - rect.Left) * 4;

        private static byte[] Channel(Layer layer, ChannelId id, int count, bool required)
        {
            if (!HasChannel(layer, id))
            {
                if (!required) return null;
                throw new InvalidOperationException($"图层 ID {layer.LayerId}：缺少 RGB 通道 {id}。");
            }
            ValidateEncodedChannel(layer, id, count);
            byte[] pixels = layer.GetChannelData(id);
            if (pixels == null || pixels.Length != count)
                throw new InvalidOperationException($"图层 ID {layer.LayerId}：通道 {id} 长度与 8 位图层矩形不一致。");
            return pixels;
        }

        private static void ValidateEncodedChannel(Layer layer, ChannelId id, int count)
        {
            var channel = layer.Record.ChannelData.Find(c => c.Id == id);
            if (channel.RawData == null || channel.RawData.Length == 0 ||
                (channel.Compression == CompressionType.Raw && channel.RawData.Length != count))
                throw new InvalidOperationException($"图层 ID {layer.LayerId}：原始通道 {id} 缺失或截断，不能用补零像素替代。");
        }

        private static bool HasChannel(Layer layer, ChannelId id) => layer.Record?.ChannelData?.Exists(c => c.Id == id) == true;
        private static byte FillOpacity(Layer layer)
        {
            byte[] data = layer.TaggedBlocks?.GetData("iOpa");
            return data != null && data.Length > 0 ? data[0] : (byte)255;
        }

        private static bool IsFill(Layer layer) => ContainsAny(layer, "SoCo", "GdFl", "PtFl");

        private static bool IsAdjustment(Layer layer) => ContainsAny(layer,
            "brit", "levl", "curv", "expA", "vibA", "hue2", "blnc", "blwh", "phfl",
            "mixr", "clrL", "nvrt", "post", "thrs", "grdm", "selc", "CgEd") ||
            (layer.Kind == LayerKind.Adjustment && !IsFill(layer));

        private bool TrySolidFill(Layer layer, out PsdSolidColorFill result)
        {
            result = default;
            if (layer.IsGroup || layer.Mask is { IsDisabled: false } ||
                ContainsAny(layer, "GdFl", "PtFl", "vstk", "vscg", "TySh", "SoLd", "SoLE", "PlLd") ||
                layer.TaggedBlocks == null)
                return false;
            var blocks = layer.TaggedBlocks;
            var fill = blocks.GetData("SoCo");
            var mask = blocks.GetData("vmsk") ?? blocks.GetData("vsms");
            if (fill == null || fill.Length < 8 || fill.Length > 4096 || ReadInt(fill, 0) != 16 ||
                blocks.Blocks.Count(block => block.Key == "SoCo") != 1 ||
                blocks.Blocks.Count(block => block.Key == "vmsk" || block.Key == "vsms") != 1 ||
                !TryShapeBounds(layer, mask, out var bounds, out bool rounded))
                return false;

            var descriptor = Descriptor.Parse(fill.Skip(4).ToArray());
            var color = descriptor?["Clr "]?.AsDescriptor();
            if (descriptor?.Count != 1 || color?.ClassId != "RGBC" || color.Count != 3 ||
                !TryColorChannel(color, "Rd  ", out byte red) ||
                !TryColorChannel(color, "Grn ", out byte green) ||
                !TryColorChannel(color, "Bl  ", out byte blue))
                return false;
            byte alpha = (byte)Math.Round(layer.Opacity * FillOpacity(layer) / 255d);
            result = new PsdSolidColorFill(new Color32(red, green, blue, alpha), bounds, rounded);
            return true;
        }

        private bool TryShapeBounds(Layer layer, byte[] data, out PixelRect bounds, out bool rounded)
        {
            bounds = default;
            rounded = false;
            // PSD 的像素缓存矩形可能带透明边，实时形状描述也可能留有旧坐标；以实际路径为准。
            if (data == null || data.Length < 8 || data.Length > 8 + 12 * 26 + 2 ||
                ReadInt(data, 0) != 3 || ReadInt(data, 4) != 0)
                return false;
            int length = data.Length;
            // Photoshop 会把 26 字节记录按四字节对齐，尾部的两个零不是路径记录。
            if (length % 4 == 0 && (length - 8) % 26 == 2 && ReadShort(data, length - 2) == 0)
                length -= 2;
            if ((length - 8) % 26 != 0)
                return false;
            int count = 0;
            for (int i = 8; i < length; i += 26)
            {
                int type = ReadShort(data, i);
                if (type == 0)
                {
                    int knots = ReadShort(data, i + 2);
                    // Photoshop 有时在唯一实际路径后写入一个空结束记录。
                    if (knots == 0 && count > 0 && i + 26 == length) continue;
                    if (count != 0 || knots < 4 || knots > 8 ||
                        (ReadShort(data, i + 4) != 0 && ReadShort(data, i + 4) != 1) ||
                        i + (knots + 1) * 26 > length)
                        return false;
                    count = knots;
                    for (int j = 1; j <= count; j++)
                    {
                        int knot = ReadShort(data, i + j * 26);
                        if (knot != 1 && knot != 2) return false;
                    }
                    i += count * 26;
                }
                else if (type != 6 && !(type == 8 && ReadShort(data, i + 2) == 0)) return false;
            }
            var mask = VectorMask.Parse(data);
            if (mask == null || mask.Inverted || mask.Disabled || count == 0 ||
                mask.Paths.Count(path => path.Knots.Count > 0) != 1) return false;
            var points = mask.Paths[0].Knots;
            if (points.Count != count) return false;

            double left = points.Min(p => p.Anchor.X), right = points.Max(p => p.Anchor.X);
            double top = points.Min(p => p.Anchor.Y), bottom = points.Max(p => p.Anchor.Y);
            const double eps = 2d / 16777216;
            bool Near(double a, double b) => Math.Abs(a - b) <= eps;
            bool Between(double a, double b, double c) => c >= Math.Min(a, b) - eps && c <= Math.Max(a, b) + eps;
            if (right - left <= eps || bottom - top <= eps) return false;
            int Sides((double X, double Y) p) => (Near(p.X, left) ? 1 : 0) | (Near(p.X, right) ? 2 : 0) |
                (Near(p.Y, top) ? 4 : 0) | (Near(p.Y, bottom) ? 8 : 0);
            var straight = new HashSet<int>();
            var corners = new HashSet<int>();
            for (int i = 0; i < points.Count; i++)
            {
                var a = points[i];
                var b = points[(i + 1) % points.Count];
                var p = a.Anchor;
                var q = b.Anchor;
                if ((Near(p.X, q.X) && Near(p.Y, q.Y)) ||
                    !Between(p.X, q.X, a.Out.X) || !Between(p.Y, q.Y, a.Out.Y) ||
                    !Between(p.X, q.X, b.In.X) || !Between(p.Y, q.Y, b.In.Y))
                    return false;
                int first = Sides(p), second = Sides(q), shared = first & second;
                if (shared != 0)
                {
                    if (!straight.Add(shared)) return false;
                }
                else if ((first == 1 || first == 2 || first == 4 || first == 8) &&
                    (second == 1 || second == 2 || second == 4 || second == 8) &&
                    ((first | second) & 3) != 0 && ((first | second) & 12) != 0 &&
                    (Sides(a.Out) & first) != 0 && (Sides(b.In) & second) != 0 && corners.Add(first | second))
                    continue;
                else return false;
            }
            rounded = corners.Count != 0;
            if (rounded && (corners.Count != 4 || straight.Count < 2 || !HasRoundedOrigin(layer))) return false;
            if (!rounded && (points.Count != 4 || straight.Count != 4)) return false;

            left *= _image.Width; right *= _image.Width; top *= _image.Height; bottom *= _image.Height;
            if (!rounded)
            {
                // 亚像素直角边会有 Photoshop 抗锯齿，不能自动替换成不抗锯齿的矩形。
                double tolerance = Math.Max(_image.Width, _image.Height) * eps;
                if (new[] { left, right, top, bottom }.Any(edge => Math.Abs(edge - Math.Round(edge)) > tolerance))
                    return false;
                left = Math.Round(left); right = Math.Round(right); top = Math.Round(top); bottom = Math.Round(bottom);
            }
            if (left < layer.Left - 0.01 || top < layer.Top - 0.01 ||
                right > (long)layer.Left + layer.Width + 0.01 || bottom > (long)layer.Top + layer.Height + 0.01)
                return false;
            bounds = new PixelRect((float)left, (float)top, (float)(right - left), (float)(bottom - top));
            return bounds.IsValid;
        }

        private static bool HasRoundedOrigin(Layer layer)
        {
            var data = layer.TaggedBlocks.GetData("vogk");
            if (data == null || data.Length < 8 || data.Length > 4096 || ReadInt(data, 0) != 1 || ReadInt(data, 4) != 16)
                return false;
            try
            {
                var reader = new PsdTextDescriptor(data);
                reader.Number(8);
                var root = reader.Read();
                return root.TryGetValue("keyDescriptorList", out object list) && list is List<object> shapes && shapes.Count == 1 &&
                    shapes[0] is Dictionary<string, object> shape && shape.TryGetValue("keyOriginType", out object type) &&
                    type is double value && value == 2;
            }
            catch (Exception ex) when (ex is InvalidDataException || ex is ArgumentException || ex is OverflowException)
            {
                return false;
            }
        }

        private static bool TryColorChannel(Descriptor color, string key, out byte channel)
        {
            channel = 0;
            if (!(color[key]?.Value is double value) || !double.IsFinite(value) || value < 0 || value > 255)
                return false;
            channel = (byte)Math.Round(value);
            return true;
        }

        private static int ReadShort(byte[] data, int offset) => (data[offset] << 8) | data[offset + 1];
        private static int ReadInt(byte[] data, int offset) => (ReadShort(data, offset) << 16) | ReadShort(data, offset + 2);

        private static bool ContainsAny(Layer layer, params string[] tags)
        {
            foreach (string tag in tags)
                if (layer.TaggedBlocks?.Contains(tag) == true) return true;
            return false;
        }

        private static bool NeutralBlendRanges(byte[] ranges)
        {
            if (ranges == null || ranges.Length == 0) return true;
            if (ranges.Length % 8 != 0) return false;
            for (int i = 0; i < ranges.Length; i++)
                if (ranges[i] != (i % 4 < 2 ? 0 : 255)) return false;
            return true;
        }

        private static void Issue(List<PsdImageRenderIssue> issues, Layer layer, string reason, bool canSimplify = false)
        {
            var names = new Stack<string>();
            for (var current = layer; current?.Record != null; current = current.Parent)
                names.Push(string.IsNullOrWhiteSpace(current.Name) ? "未命名图层" : current.Name);
            string path = names.Count > 0 ? string.Join(" / ", names) : "PSD 文档";
            int? id = layer?.LayerId;
            if (!issues.Any(issue => issue.LayerId == id && issue.LayerPath == path && issue.Reason == reason))
                issues.Add(new PsdImageRenderIssue(id, path, reason, canSimplify));
        }
        private static void ClearLayerCache(Layer layer)
        {
            if (layer.Record?.ChannelData == null) return;
            foreach (var channel in layer.Record.ChannelData) channel.ClearCache();
        }

        public void Dispose()
        {
            if (_image == null) return;
            _image.ReleaseAllData();
            _image = null;
            _layers.Clear();
            _bounds.Clear();
            _duplicateIds.Clear();
        }
    }
}
