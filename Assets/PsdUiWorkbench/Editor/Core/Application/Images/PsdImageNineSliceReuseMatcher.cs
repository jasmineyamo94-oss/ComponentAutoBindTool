using System;
using System.Collections.Generic;

namespace PsdUiWorkbench.Core
{
    /// <summary>
    /// 只提出可复核的九宫格复用，不压缩、不改写图片或已有 Sprite Border。
    /// 边界来自重复带及两端对齐；抽样只负责排序，接受必须经过真实还原、感知评分及全像素结构检查。
    /// </summary>
    public static class PsdImageNineSliceReuseMatcher
    {
        // 限制单次分析成本；超过预算宁可不推荐，不降采样后冒充通过全分辨率校验。
        private const long MaximumInputPixels = 8L * 1024 * 1024;
        private const long MaximumTargetPixels = 4L * 1024 * 1024;
        private const int MaximumAxisCandidates = 20;
        private const int MaximumFullRenders = 4;
        private const int MaximumBands = 3;
        private const double LineTolerance = 3.0 / 255;

        public static bool TryMatch(PsdImagePixels source, PsdImagePixels target, PsdImageBorder sourceBorder,
            float threshold, int fingerprintSize, out PsdImageBorder border, out PsdImageSimilarityResult similarity)
        {
            if (source == null) throw new ArgumentNullException(nameof(source));
            if (target == null) throw new ArgumentNullException(nameof(target));
            PsdImageSimilarityEvaluator.ValidateSettings(threshold, fingerprintSize);
            border = default;
            similarity = Rejected("未找到可验证的九宫格复用边界。", threshold, fingerprintSize);
            if (source.Width == target.Width && source.Height == target.Height)
            {
                similarity = Rejected("尺寸未变化，应使用普通图片相似度流程。", threshold, fingerprintSize);
                return false;
            }
            long sourceCount = (long)source.Width * source.Height;
            long targetCount = (long)target.Width * target.Height;
            if (sourceCount + targetCount > MaximumInputPixels || targetCount > MaximumTargetPixels)
            {
                similarity = Rejected("九宫格分析超出全像素校验预算，未进行推测性复用。", threshold, fingerprintSize);
                return false;
            }
            if (!HasVisiblePixels(source) || !HasVisiblePixels(target))
            {
                similarity = Rejected("全透明图片不能作为九宫格复用依据。", threshold, fingerprintSize);
                return false;
            }

            // 已发布的非零边界只有这一种解释；不匹配时绝不尝试修改或另猜边界。
            if (!sourceBorder.IsZero)
            {
                if (!ValidBorder(sourceBorder, source, target))
                {
                    similarity = Rejected("已有九宫格边界没有为源图和目标保留正尺寸中心。", threshold, fingerprintSize);
                    return false;
                }
                if (!Evaluate(source, target, sourceBorder, threshold, fingerprintSize, out similarity)) return false;
                border = sourceBorder;
                return true;
            }

            var horizontal = BandCandidates(source, target, true);
            var vertical = BandCandidates(source, target, false);
            horizontal = RefineWithAlignment(source, target, true, horizontal, vertical);
            vertical = RefineWithAlignment(source, target, false, vertical, horizontal);
            var ranked = new List<RankedBorder>(MaximumFullRenders);
            foreach (var x in horizontal)
            foreach (var y in vertical)
            {
                var candidate = new PsdImageBorder(x.Before, y.Before, x.After, y.After);
                if (candidate.IsZero || !ValidBorder(candidate, source, target)) continue;
                double score = SampleError(source, target, candidate);
                int index = 0;
                // 同分维持生成顺序，不使用名字、路径、哈希随机顺序或素材尺寸先验。
                while (index < ranked.Count && ranked[index].Error <= score) index++;
                if (index >= MaximumFullRenders) continue;
                ranked.Insert(index, new RankedBorder(candidate, score));
                if (ranked.Count > MaximumFullRenders) ranked.RemoveAt(MaximumFullRenders);
            }
            foreach (var candidate in ranked)
            {
                if (Evaluate(source, target, candidate.Border, threshold, fingerprintSize, out var result))
                {
                    border = candidate.Border;
                    similarity = result;
                    return true;
                }
                // 失败时也保留同一评分器的真实指标，方便审阅，而不是把抽样误差当 MAE。
                if (!similarity.Compatible || result.PerceptualMeanAbsoluteError < similarity.PerceptualMeanAbsoluteError)
                    similarity = result;
            }
            return false;
        }

        private static bool Evaluate(PsdImagePixels source, PsdImagePixels target, PsdImageBorder border,
            float threshold, int fingerprintSize, out PsdImageSimilarityResult similarity)
        {
            var sliced = new PsdImageNineSliceResult(source, border, true, "九宫格复用验证。",
                (long)source.Width * source.Height);
            var replacement = PsdImageNineSliceProcessor.Restore(sliced, target.Width, target.Height);
            // 比较的是同一目标几何下的两张普通图片，不能拿源尺寸或压缩图的指纹代替。
            similarity = PsdImageSimilarityEvaluator.Evaluate(
                new PsdImageNineSliceResult(replacement, default, false, "", (long)target.Width * target.Height),
                new PsdImageNineSliceResult(target, default, false, "", (long)target.Width * target.Height),
                threshold, fingerprintSize);
            string failure = StructuralFailure(replacement, target, border, threshold);
            if (failure.Length == 0 && similarity.IsCandidate && similarity.SuggestReuse) return true;
            string reason = failure.Length == 0 ? "九宫格还原未通过整体或指纹分块评分。" : failure;
            similarity = new PsdImageSimilarityResult(similarity.Compatible, false, false,
                similarity.PerceptualMeanAbsoluteError, similarity.Threshold, similarity.FingerprintSize,
                reason + " " + similarity.Summary, similarity.MaximumBlockMeanAbsoluteError, similarity.BlockThreshold);
            return false;
        }

        private static string StructuralFailure(PsdImagePixels actual, PsdImagePixels expected,
            PsdImageBorder border, float threshold)
        {
            var zoneErrors = new double[9];
            var zoneCounts = new long[9];
            double total = 0;
            // 局部保护块只是误差检测粒度，并不是边界宽度或素材尺寸假设。
            // 保守限制可见峰值和成组差异，避免小图标、装饰和轮廓被全图平均值掩盖。
            double peakLimit = Math.Max(4.0 / 255, Math.Min(0.16, threshold * 4));
            double localLimit = Math.Max(2.0 / 255, Math.Min(0.08, threshold * 2));
            double zoneLimit = Math.Min(0.08, threshold * PsdImageSimilarityEvaluator.BlockThresholdMultiplier);
            for (int tileY = 0; tileY < expected.Height; tileY += 4)
            for (int tileX = 0; tileX < expected.Width; tileX += 4)
            {
                int changed = 0;
                for (int y = tileY; y < Math.Min(tileY + 4, expected.Height); y++)
                for (int x = tileX; x < Math.Min(tileX + 4, expected.Width); x++)
                {
                    int offset = (y * expected.Width + x) * 4;
                    var first = ReadPixel(actual.Rgba, offset);
                    var second = ReadPixel(expected.Rgba, offset);
                    double maximum = first.MaximumDifference(second);
                    if (maximum > peakLimit) return "九宫格还原存在显著局部颜色或 Alpha 差异，拒绝复用。";
                    if (maximum > localLimit && ++changed >= 2)
                        return "九宫格还原存在成组局部差异，可能损坏图标、装饰或边缘。";
                    byte a = actual.Rgba[offset + 3], b = expected.Rgba[offset + 3];
                    if ((a <= 1 && b >= 32) || (b <= 1 && a >= 32))
                        return "九宫格还原改变了可见 Alpha 轮廓。";
                    double error = first.TotalDifference(second) / 4;
                    int zone = Zone(y, expected.Height, border.Bottom, border.Top) * 3 +
                        Zone(x, expected.Width, border.Left, border.Right);
                    zoneErrors[zone] += error;
                    zoneCounts[zone]++;
                    total += error;
                }
            }
            if (total / ((long)expected.Width * expected.Height) > threshold)
                return "九宫格还原的全分辨率预乘 Alpha MAE 超出阈值。";
            for (int zone = 0; zone < 9; zone++)
                if (zoneCounts[zone] > 0 && zoneErrors[zone] / zoneCounts[zone] > zoneLimit)
                    return "九宫格还原的角、边或中心区域超出结构阈值。";
            return "";
        }

        private static int Zone(int coordinate, int length, int before, int after) =>
            coordinate < before ? 0 : coordinate >= length - after ? 2 : 1;

        private static List<AxisBorder> BandCandidates(PsdImagePixels source, PsdImagePixels target, bool horizontal)
        {
            var result = new List<AxisBorder>();
            int sourceLength = horizontal ? source.Width : source.Height;
            int targetLength = horizontal ? target.Width : target.Height;
            if (sourceLength == targetLength)
            {
                result.Add(default);
                return result;
            }
            var first = LongestBands(source, horizontal);
            var second = LongestBands(target, horizontal);
            foreach (var a in first)
            foreach (var b in second)
            {
                int afterA = sourceLength - a.Start - a.Length;
                int afterB = targetLength - b.Start - b.Length;
                // 两图独立检测后固定端一致，是最有力的边界依据；允许一个采样保护像素的差别。
                if (Math.Abs(a.Start - b.Start) > 1 || Math.Abs(afterA - afterB) > 1) continue;
                AddGuarded(result, Math.Max(a.Start, b.Start), Math.Max(afterA, afterB), sourceLength, targetLength);
                AddGuarded(result, Math.Min(a.Start, b.Start), Math.Min(afterA, afterB), sourceLength, targetLength);
            }
            foreach (var a in first)
                AddGuarded(result, a.Start, sourceLength - a.Start - a.Length, sourceLength, targetLength);
            foreach (var b in second)
                AddGuarded(result, b.Start, targetLength - b.Start - b.Length, sourceLength, targetLength);
            return result;
        }

        private static List<Band> LongestBands(PsdImagePixels image, bool horizontal)
        {
            var result = new List<Band>(MaximumBands);
            int length = horizontal ? image.Width : image.Height;
            int start = 0;
            for (int index = 1; index <= length; index++)
            {
                // 同时与前一条及带首比较，防止缓慢渐变累积成虚假的大块可拉伸区。
                if (index < length && LinesClose(image, horizontal, index - 1, index) &&
                    (index - start <= 1 || LinesClose(image, horizontal, start, index))) continue;
                int count = index - start;
                if (count >= 2)
                {
                    int insert = 0;
                    while (insert < result.Count && result[insert].Length >= count) insert++;
                    if (insert < MaximumBands)
                    {
                        result.Insert(insert, new Band(start, count));
                        if (result.Count > MaximumBands) result.RemoveAt(MaximumBands);
                    }
                }
                start = index;
            }
            return result;
        }

        private static bool LinesClose(PsdImagePixels image, bool horizontal, int first, int second)
        {
            int count = horizontal ? image.Height : image.Width;
            for (int index = 0; index < count; index++)
            {
                int a = horizontal ? (index * image.Width + first) * 4 : (first * image.Width + index) * 4;
                int b = horizontal ? (index * image.Width + second) * 4 : (second * image.Width + index) * 4;
                if (ReadPixel(image.Rgba, a).MaximumDifference(ReadPixel(image.Rgba, b)) > LineTolerance) return false;
            }
            return true;
        }

        private static List<AxisBorder> RefineWithAlignment(PsdImagePixels source, PsdImagePixels target,
            bool horizontal, List<AxisBorder> seeds, List<AxisBorder> orthogonal)
        {
            int sourceLength = horizontal ? source.Width : source.Height;
            int targetLength = horizontal ? target.Width : target.Height;
            if (sourceLength == targetLength) return seeds;
            var result = new List<AxisBorder>();
            int minimum = Math.Min(sourceLength, targetLength);
            int sourceOther = horizontal ? source.Height : source.Width;
            int targetOther = horizontal ? target.Height : target.Width;
            int attempts = Math.Max(1, Math.Min(2, orthogonal.Count));
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                var other = orthogonal.Count == 0 ? default : orthogonal[attempt];
                if ((long)other.Before + other.After >= Math.Min(sourceOther, targetOther)) continue;
                var samples = SamplePositions(targetOther, other.Before, other.After, 32);
                int prefix = 0, suffix = 0;
                while (prefix < minimum && AlignedLineClose(source, target, horizontal, prefix, prefix, other, samples)) prefix++;
                while (suffix < minimum && AlignedLineClose(source, target, horizontal,
                    sourceLength - 1 - suffix, targetLength - 1 - suffix, other, samples)) suffix++;
                if (prefix + suffix < minimum)
                {
                    // 非重复中心：从左右各自的首次不对齐处取独立边界，不能强制对称。
                    AddRefined(result, prefix, suffix, sourceLength, targetLength);
                }
                else
                {
                    // 平坦中心使两端的匹配带重叠：由另一端首次分叉反推真实固定端。
                    // 因而任意尺寸的外侧图案均可保留，而不是写死某个像素宽度。
                    AddRefined(result, minimum - suffix, minimum - prefix, sourceLength, targetLength);
                }
            }
            if (sourceOther != targetOther)
            {
                // 双轴变化且没有长平坦带时，用仍处于固定角区的同端行列提供方向性证据。
                // 各证据仅产生候选；错误的角区假设不能绕过后续全像素校验。
                foreach (var evidence in FixedEdgeEvidence(source, target, horizontal))
                    AddRefined(result, evidence.Before, evidence.After, sourceLength, targetLength);
            }
            foreach (var seed in seeds) AddAxis(result, seed.Before, seed.After, sourceLength, targetLength);
            return result;
        }

        private static List<AxisBorder> FixedEdgeEvidence(PsdImagePixels source, PsdImagePixels target, bool horizontal)
        {
            int sourceLength = horizontal ? source.Width : source.Height;
            int targetLength = horizontal ? target.Width : target.Height;
            int sourceOther = horizontal ? source.Height : source.Width;
            int targetOther = horizontal ? target.Height : target.Width;
            int minimum = Math.Min(sourceLength, targetLength);
            var frequencies = new Dictionary<long, int>();
            // 每条同端行列最多扫两遍；总读取量受输入像素预算限制，不做边界穷举渲染。
            for (int index = 0; index < Math.Min(sourceOther, targetOther); index++)
            for (int end = 0; end < 2; end++)
            {
                int sourceLine = end == 0 ? index : sourceOther - index - 1;
                int targetLine = end == 0 ? index : targetOther - index - 1;
                int prefix = 0, suffix = 0;
                while (prefix < minimum && FixedPixelsClose(source, target, horizontal,
                    prefix, sourceLine, prefix, targetLine)) prefix++;
                while (suffix < minimum && FixedPixelsClose(source, target, horizontal,
                    sourceLength - suffix - 1, sourceLine, targetLength - suffix - 1, targetLine)) suffix++;
                int before = prefix + suffix < minimum ? prefix : minimum - suffix;
                int after = prefix + suffix < minimum ? suffix : minimum - prefix;
                // 全部一致的空白或平坦行列没有定位固定端的能力，不能凭票数淹没真正的角区证据。
                if (before + after == 0 || before + after >= minimum) continue;
                long key = ((long)before << 32) | (uint)after;
                frequencies.TryGetValue(key, out int count);
                frequencies[key] = count + 1;
            }
            var ranked = new List<KeyValuePair<long, int>>(frequencies);
            ranked.Sort((a, b) =>
            {
                int count = b.Value.CompareTo(a.Value);
                return count != 0 ? count : a.Key.CompareTo(b.Key);
            });
            var result = new List<AxisBorder>(2);
            for (int index = 0; index < Math.Min(2, ranked.Count); index++)
            {
                long key = ranked[index].Key;
                result.Add(new AxisBorder((int)(key >> 32), (int)(key & uint.MaxValue)));
            }
            return result;
        }

        private static bool FixedPixelsClose(PsdImagePixels source, PsdImagePixels target, bool horizontal,
            int sourceAxis, int sourceOther, int targetAxis, int targetOther)
        {
            int a = horizontal ? (sourceOther * source.Width + sourceAxis) * 4 : (sourceAxis * source.Width + sourceOther) * 4;
            int b = horizontal ? (targetOther * target.Width + targetAxis) * 4 : (targetAxis * target.Width + targetOther) * 4;
            return ReadPixel(source.Rgba, a).MaximumDifference(ReadPixel(target.Rgba, b)) <= LineTolerance;
        }

        private static bool AlignedLineClose(PsdImagePixels source, PsdImagePixels target, bool horizontal,
            int sourceLine, int targetLine, AxisBorder other, List<int> samples)
        {
            int sourceOther = horizontal ? source.Height : source.Width;
            int targetOther = horizontal ? target.Height : target.Width;
            foreach (int index in samples)
            {
                double mapped = Coordinate(index, sourceOther, targetOther, other.Before, other.After);
                var a = horizontal ? SamplePixel(source, sourceLine, mapped) : SamplePixel(source, mapped, sourceLine);
                int offset = horizontal ? (index * target.Width + targetLine) * 4 : (targetLine * target.Width + index) * 4;
                if (a.MaximumDifference(ReadPixel(target.Rgba, offset)) > LineTolerance) return false;
            }
            return true;
        }

        private static void AddRefined(List<AxisBorder> result, int before, int after, int source, int target)
        {
            AddGuarded(result, before, after, source, target);
            // 一像素的抗锯齿或插值过渡可能改变首次分叉；两端分别细化，不能仅做对称缩进。
            AddAxis(result, before - 1, after, source, target);
            AddAxis(result, before, after - 1, source, target);
            AddAxis(result, before + 1, after, source, target);
            AddAxis(result, before, after + 1, source, target);
        }

        private static void AddGuarded(List<AxisBorder> result, int before, int after, int source, int target)
        {
            AddAxis(result, before, after, source, target);
            // 重复带内保留采样保护像素；实际能否还原仍由 Restore 决定。
            AddAxis(result, before + 1, after + 1, source, target);
            if (before == 0 && after == 0)
            {
                AddAxis(result, 1, 0, source, target);
                AddAxis(result, 0, 1, source, target);
            }
        }

        private static void AddAxis(List<AxisBorder> result, int before, int after, int source, int target)
        {
            if (before < 0 || after < 0 || (long)before + after >= Math.Min(source, target)) return;
            foreach (var existing in result)
                if (existing.Before == before && existing.After == after) return;
            if (result.Count < MaximumAxisCandidates) result.Add(new AxisBorder(before, after));
        }

        private static double SampleError(PsdImagePixels source, PsdImagePixels target, PsdImageBorder border)
        {
            var xs = SamplePositions(target.Width, border.Left, border.Right, 17);
            var ys = SamplePositions(target.Height, border.Bottom, border.Top, 17);
            double sum = 0, maximum = 0;
            foreach (int y in ys)
            foreach (int x in xs)
            {
                double sx = Coordinate(x, source.Width, target.Width, border.Left, border.Right);
                double sy = Coordinate(y, source.Height, target.Height, border.Bottom, border.Top);
                var a = SamplePixel(source, sx, sy);
                var b = ReadPixel(target.Rgba, (y * target.Width + x) * 4);
                maximum = Math.Max(maximum, a.MaximumDifference(b));
                sum += a.TotalDifference(b) / 4;
            }
            return maximum + sum / (xs.Count * ys.Count);
        }

        private static List<int> SamplePositions(int length, int before, int after, int grid)
        {
            var result = new List<int>(grid + 12);
            for (int i = 0; i < grid; i++) AddPosition(result, (int)((long)i * (length - 1) / (grid - 1)), length);
            // 显式覆盖四角、固定边和中心接缝，避免均匀抽样漏掉窄小固定区。
            for (int offset = -1; offset <= 1; offset++)
            {
                AddPosition(result, before + offset, length);
                AddPosition(result, length - after + offset, length);
                AddPosition(result, offset + 1, length);
                AddPosition(result, length - 2 + offset, length);
            }
            result.Sort();
            return result;
        }

        private static void AddPosition(List<int> positions, int position, int length)
        {
            if (position >= 0 && position < length && !positions.Contains(position)) positions.Add(position);
        }

        // 排序抽样复刻真实还原的坐标和逐通道舍入规则；最终接受仍必须调用公共 Restore。
        private static double Coordinate(int index, int source, int target, int before, int after)
        {
            double coordinate;
            if (index < before) coordinate = index;
            else if (index >= target - after) coordinate = source - (target - index);
            else if (source == target) coordinate = index;
            else coordinate = before + (index - before + 0.5) * (source - before - after) /
                (target - before - after) - 0.5;
            return Math.Max(0, Math.Min(source - 1, coordinate));
        }

        private static Pixel SamplePixel(PsdImagePixels image, double x, double y)
        {
            int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
            int x1 = Math.Min(image.Width - 1, x0 + 1), y1 = Math.Min(image.Height - 1, y0 + 1);
            double fx = x - x0, fy = y - y0;
            int a = (y0 * image.Width + x0) * 4, b = (y0 * image.Width + x1) * 4;
            int c = (y1 * image.Width + x0) * 4, d = (y1 * image.Width + x1) * 4;
            byte red = SampleChannel(image.Rgba, a, b, c, d, 0, fx, fy);
            byte green = SampleChannel(image.Rgba, a, b, c, d, 1, fx, fy);
            byte blue = SampleChannel(image.Rgba, a, b, c, d, 2, fx, fy);
            byte alpha = SampleChannel(image.Rgba, a, b, c, d, 3, fx, fy);
            return new Pixel(red, green, blue, alpha);
        }

        private static byte SampleChannel(byte[] rgba, int a, int b, int c, int d, int channel, double fx, double fy)
        {
            double lower = rgba[a + channel] + (rgba[b + channel] - rgba[a + channel]) * fx;
            double upper = rgba[c + channel] + (rgba[d + channel] - rgba[c + channel]) * fx;
            return (byte)Math.Floor(lower + (upper - lower) * fy + 0.5);
        }

        private static Pixel ReadPixel(byte[] rgba, int offset) =>
            new Pixel(rgba[offset], rgba[offset + 1], rgba[offset + 2], rgba[offset + 3]);

        private static bool HasVisiblePixels(PsdImagePixels pixels)
        {
            for (int offset = 3; offset < pixels.Rgba.Length; offset += 4)
                if (pixels.Rgba[offset] != 0) return true;
            return false;
        }

        private static bool ValidBorder(PsdImageBorder border, PsdImagePixels source, PsdImagePixels target) =>
            border.Left >= 0 && border.Right >= 0 && border.Bottom >= 0 && border.Top >= 0 &&
            (long)border.Left + border.Right < Math.Min(source.Width, target.Width) &&
            (long)border.Bottom + border.Top < Math.Min(source.Height, target.Height);

        private static PsdImageSimilarityResult Rejected(string reason, float threshold, int fingerprintSize) =>
            new PsdImageSimilarityResult(false, false, false, 0, threshold, fingerprintSize, reason);

        private readonly struct AxisBorder
        {
            public readonly int Before;
            public readonly int After;
            public AxisBorder(int before, int after) { Before = before; After = after; }
        }

        private readonly struct Band
        {
            public readonly int Start;
            public readonly int Length;
            public Band(int start, int length) { Start = start; Length = length; }
        }

        private readonly struct RankedBorder
        {
            public readonly PsdImageBorder Border;
            public readonly double Error;
            public RankedBorder(PsdImageBorder border, double error) { Border = border; Error = error; }
        }

        private readonly struct Pixel
        {
            private readonly double _red;
            private readonly double _green;
            private readonly double _blue;
            private readonly double _alpha;

            public Pixel(byte red, byte green, byte blue, byte alpha)
            {
                _alpha = alpha / 255.0;
                _red = red / 255.0 * _alpha;
                _green = green / 255.0 * _alpha;
                _blue = blue / 255.0 * _alpha;
            }

            public double MaximumDifference(Pixel other) => Math.Max(Math.Max(Math.Abs(_red - other._red),
                Math.Abs(_green - other._green)), Math.Max(Math.Abs(_blue - other._blue), Math.Abs(_alpha - other._alpha)));

            public double TotalDifference(Pixel other) => Math.Abs(_red - other._red) + Math.Abs(_green - other._green) +
                Math.Abs(_blue - other._blue) + Math.Abs(_alpha - other._alpha);
        }
    }
}
