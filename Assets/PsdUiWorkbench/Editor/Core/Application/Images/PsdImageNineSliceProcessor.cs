using System;

namespace PsdUiWorkbench.Core
{
    public static class PsdImageNineSliceProcessor
    {
        public static PsdImageNineSliceResult Process(PsdImagePixels pixels, PsdImageNineSliceMode mode,
            bool autoEnabled, PsdImageBorder border = default)
        {
            if (pixels == null) throw new ArgumentNullException(nameof(pixels));
            switch (mode)
            {
                case PsdImageNineSliceMode.Disabled:
                    return Simple(pixels, "九宫格已关闭，保留原始像素。");
                case PsdImageNineSliceMode.Inherit:
                    if (!autoEnabled) return Simple(pixels, "未启用自动九宫格，保留原始像素。");
                    break;
                case PsdImageNineSliceMode.Automatic:
                    break;
                case PsdImageNineSliceMode.Manual:
                    ValidateBorder(border, pixels.Width, pixels.Height, "手动九宫格");
                    if (border.IsZero) return Simple(pixels, "手动边界全为零，保留普通图片。");
                    // 手动边界只指定拉伸方式，不授权删除中心中的图案或渐变。
                    return new PsdImageNineSliceResult(pixels, border, true,
                        "手动九宫格保留完整 PNG 和全部原始像素。", (long)pixels.Width * pixels.Height);
                default:
                    throw new ArgumentOutOfRangeException(nameof(mode), "未知的九宫格模式。");
            }

            var horizontal = FindRepeatedBand(pixels, true);
            var vertical = FindRepeatedBand(pixels, false);
            if (horizontal.Removed == 0 && vertical.Removed == 0)
                return Simple(pixels, "未找到足够长的严格重复行列，保留普通图片。");

            int width = pixels.Width - horizontal.Removed;
            int height = pixels.Height - vertical.Removed;
            var rgba = new byte[checked(width * height * 4)];
            for (int y = 0; y < height; y++)
            {
                int originalY = vertical.SourceIndex(y);
                for (int x = 0; x < width; x++)
                {
                    int source = (originalY * pixels.Width + horizontal.SourceIndex(x)) * 4;
                    int target = (y * width + x) * 4;
                    Buffer.BlockCopy(pixels.Rgba, source, rgba, target, 4);
                }
            }

            var compact = new PsdImagePixels(width, height, rgba);
            var detectedBorder = new PsdImageBorder(horizontal.Before, vertical.Before,
                horizontal.After, vertical.After);
            var result = new PsdImageNineSliceResult(compact, detectedBorder, true,
                "仅压缩逐字节相同的行列，已保留双线性采样保护像素并通过原尺寸还原校验。",
                (long)pixels.Width * pixels.Height);
            // 以真实双线性采样还原后逐字节比较，透明 RGB 同样不能有任何损失。
            var restored = Restore(result, pixels.Width, pixels.Height);
            if (result.ExportedPixelCount >= result.OriginalPixelCount || !EqualBytes(pixels.Rgba, restored.Rgba))
                return Simple(pixels, "九宫格不能节省像素或未能精确还原，已退回原始普通图片。");
            return result;
        }

        public static PsdImagePixels Restore(PsdImageNineSliceResult result, int width, int height)
        {
            if (result == null) throw new ArgumentNullException(nameof(result));
            if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
                throw new ArgumentOutOfRangeException(nameof(width), "还原尺寸必须在 1 到 16384 之间。");
            var pixels = result.Pixels;
            if (!result.IsSliced)
            {
                if (!result.Border.IsZero)
                    throw new ArgumentException("普通图片不能包含九宫格边界。", nameof(result));
                if (width != pixels.Width || height != pixels.Height)
                    throw new ArgumentException("普通图片没有可还原的拉伸区域，尺寸必须与原图一致。", nameof(result));
                return new PsdImagePixels(width, height, pixels.Rgba);
            }

            ValidateBorder(result.Border, pixels.Width, pixels.Height, "源图片");
            ValidateBorder(result.Border, width, height, "还原图片");
            var xSamples = BuildSamples(pixels.Width, width, result.Border.Left, result.Border.Right);
            var ySamples = BuildSamples(pixels.Height, height, result.Border.Bottom, result.Border.Top);
            var rgba = new byte[checked(width * height * 4)];
            for (int y = 0; y < height; y++)
            {
                var sy = ySamples[y];
                for (int x = 0; x < width; x++)
                {
                    var sx = xSamples[x];
                    int lowerLeft = (sy.First * pixels.Width + sx.First) * 4;
                    int lowerRight = (sy.First * pixels.Width + sx.Second) * 4;
                    int upperLeft = (sy.Second * pixels.Width + sx.First) * 4;
                    int upperRight = (sy.Second * pixels.Width + sx.Second) * 4;
                    int target = (y * width + x) * 4;
                    for (int channel = 0; channel < 4; channel++)
                    {
                        double lower = pixels.Rgba[lowerLeft + channel] +
                            (pixels.Rgba[lowerRight + channel] - pixels.Rgba[lowerLeft + channel]) * sx.Weight;
                        double upper = pixels.Rgba[upperLeft + channel] +
                            (pixels.Rgba[upperRight + channel] - pixels.Rgba[upperLeft + channel]) * sx.Weight;
                        rgba[target + channel] = (byte)Math.Floor(lower + (upper - lower) * sy.Weight + 0.5);
                    }
                }
            }
            return new PsdImagePixels(width, height, rgba);
        }

        private static PsdImageNineSliceResult Simple(PsdImagePixels pixels, string diagnostic)
        {
            return new PsdImageNineSliceResult(pixels, default, false, diagnostic, (long)pixels.Width * pixels.Height);
        }

        private static void ValidateBorder(PsdImageBorder border, int width, int height, string label)
        {
            // 使用长整数相加，防止极大手动边界溢出后误判为合法。
            if (border.Left < 0 || border.Bottom < 0 || border.Right < 0 || border.Top < 0 ||
                (long)border.Left + border.Right >= width || (long)border.Bottom + border.Top >= height)
                throw new ArgumentException(label + "边界必须为非负整数，且必须保留正尺寸中心。", nameof(border));
        }

        private static RepeatedBand FindRepeatedBand(PsdImagePixels pixels, bool horizontal)
        {
            int length = horizontal ? pixels.Width : pixels.Height;
            int bestStart = 0;
            int bestLength = 0;
            int start = 0;
            for (int index = 1; index <= length; index++)
            {
                if (index != length && EqualLines(pixels, horizontal, index - 1, index)) continue;
                int count = index - start;
                if (count > bestLength)
                {
                    bestStart = start;
                    bestLength = count;
                }
                start = index;
            }
            // 每条压缩轴至少保留：左侧保护像素、两个中心纹素、右侧保护像素。
            return bestLength > 4 ? new RepeatedBand(bestStart, bestLength, length) : default;
        }

        private static bool EqualLines(PsdImagePixels pixels, bool horizontal, int first, int second)
        {
            int count = horizontal ? pixels.Height : pixels.Width;
            for (int index = 0; index < count; index++)
            {
                int a = horizontal ? (index * pixels.Width + first) * 4 : (first * pixels.Width + index) * 4;
                int b = horizontal ? (index * pixels.Width + second) * 4 : (second * pixels.Width + index) * 4;
                for (int channel = 0; channel < 4; channel++)
                    if (pixels.Rgba[a + channel] != pixels.Rgba[b + channel]) return false;
            }
            return true;
        }

        private static bool EqualBytes(byte[] first, byte[] second)
        {
            if (first.Length != second.Length) return false;
            for (int index = 0; index < first.Length; index++)
                if (first[index] != second[index]) return false;
            return true;
        }

        private static Sample[] BuildSamples(int sourceSize, int targetSize, int before, int after)
        {
            var samples = new Sample[targetSize];
            int sourceCenter = sourceSize - before - after;
            int targetCenter = targetSize - before - after;
            for (int index = 0; index < targetSize; index++)
            {
                double coordinate;
                if (index < before) coordinate = index;
                else if (index >= targetSize - after) coordinate = sourceSize - (targetSize - index);
                else if (sourceCenter == targetCenter) coordinate = index;
                else coordinate = before + (index - before + 0.5) * sourceCenter / targetCenter - 0.5;
                coordinate = Math.Max(0, Math.Min(sourceSize - 1, coordinate));
                int first = (int)Math.Floor(coordinate);
                samples[index] = new Sample(first, Math.Min(sourceSize - 1, first + 1), coordinate - first);
            }
            return samples;
        }

        private readonly struct RepeatedBand
        {
            public readonly int Before;
            public readonly int After;
            public readonly int Removed;
            private readonly int _gapStart;

            public RepeatedBand(int start, int count, int length)
            {
                Before = start + 1;
                After = length - start - count + 1;
                Removed = count - 4;
                _gapStart = start + 2;
            }

            public int SourceIndex(int index) => Removed != 0 && index >= _gapStart ? index + Removed : index;
        }

        private readonly struct Sample
        {
            public readonly int First;
            public readonly int Second;
            public readonly double Weight;

            public Sample(int first, int second, double weight)
            {
                First = first;
                Second = second;
                Weight = weight;
            }
        }
    }
}
