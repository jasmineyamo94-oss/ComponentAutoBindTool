using System;
using System.Globalization;

namespace PsdUiWorkbench.Core
{
    public static class PsdImageSimilarityEvaluator
    {
        public const string PolicyVersion = "psd-image-similarity-v4-blocks";
        public const int FingerprintSize = 8;
        public const float Threshold = 0.04f;
        public const int BlockGridSize = 4;
        public const double BlockThresholdMultiplier = 2;

        public static void ValidateSettings(float threshold, int fingerprintSize)
        {
            if (float.IsNaN(threshold) || float.IsInfinity(threshold) || threshold < 0 || threshold > 1)
                throw new ArgumentOutOfRangeException(nameof(threshold), "MAE 阈值必须为 0 到 1 的有限数值。");
            if (fingerprintSize != 4 && fingerprintSize != 8 && fingerprintSize != 16 && fingerprintSize != 32)
                throw new ArgumentOutOfRangeException(nameof(fingerprintSize), "感知指纹尺寸只支持 4×4、8×8、16×16 或 32×32。");
        }

        public static PsdImageSimilarityResult Evaluate(PsdImageNineSliceResult first, PsdImageNineSliceResult second,
            float threshold = Threshold, int fingerprintSize = FingerprintSize)
        {
            ValidateSettings(threshold, fingerprintSize);
            if (first == null) throw new ArgumentNullException(nameof(first));
            if (second == null) throw new ArgumentNullException(nameof(second));
            if (first.Pixels.Width != second.Pixels.Width || first.Pixels.Height != second.Pixels.Height ||
                !first.Border.Equals(second.Border) || first.IsSliced != second.IsSliced)
                return new PsdImageSimilarityResult(false, false, false, 0, threshold, fingerprintSize,
                    string.Format(CultureInfo.InvariantCulture,
                        "处理后尺寸、九宫格边界或渲染方式不同，不能复用。感知指纹 {0}×{0}；阈值 {1:G6}。",
                        fingerprintSize, threshold));
            return EvaluateFingerprints(ComputePerceptualFingerprint(first.Pixels, fingerprintSize),
                ComputePerceptualFingerprint(second.Pixels, fingerprintSize), threshold, fingerprintSize);
        }

        public static PsdImageSimilarityResult EvaluateFingerprints(float[] first, float[] second,
            float threshold = Threshold, int fingerprintSize = FingerprintSize)
        {
            ValidateSettings(threshold, fingerprintSize);
            if (first == null) throw new ArgumentNullException(nameof(first));
            if (second == null) throw new ArgumentNullException(nameof(second));
            if (first.Length != fingerprintSize * fingerprintSize * 4 || second.Length != first.Length)
                throw new ArgumentException($"感知指纹必须为 {fingerprintSize}×{fingerprintSize} RGBA 通道。");
            double sum = 0;
            for (int i = 0; i < first.Length; i++)
            {
                if (float.IsNaN(first[i]) || float.IsInfinity(first[i]) || first[i] < 0 || first[i] > 1 ||
                    float.IsNaN(second[i]) || float.IsInfinity(second[i]) || second[i] < 0 || second[i] > 1)
                    throw new ArgumentException("感知指纹通道必须为 0 到 1 的有限数值。");
                sum += Math.Abs((double)first[i] - second[i]);
            }
            double mean = sum / first.Length;
            int blockSize = fingerprintSize / BlockGridSize;
            double maximumBlockMean = 0;
            // 分块只复用已缓存的预乘 Alpha 指纹，不额外解码或保留原始图片。
            for (int blockY = 0; blockY < BlockGridSize; blockY++)
            for (int blockX = 0; blockX < BlockGridSize; blockX++)
            {
                double blockSum = 0;
                for (int y = blockY * blockSize; y < (blockY + 1) * blockSize; y++)
                for (int x = blockX * blockSize; x < (blockX + 1) * blockSize; x++)
                {
                    int offset = (y * fingerprintSize + x) * 4;
                    for (int channel = 0; channel < 4; channel++)
                        blockSum += Math.Abs((double)first[offset + channel] - second[offset + channel]);
                }
                maximumBlockMean = Math.Max(maximumBlockMean, blockSum / (blockSize * blockSize * 4));
            }
            double blockThreshold = Math.Min(1, threshold * BlockThresholdMultiplier);
            bool candidate = mean <= threshold;
            bool suggestReuse = candidate && maximumBlockMean <= blockThreshold;
            string recommendation = !candidate ? "整体差异超出候选阈值，默认独立。" :
                suggestReuse ? "建议复用，仍需人工确认。" :
                "整体相似但局部分块差异较大，默认分开导出，可人工改判。";
            string summary = string.Format(CultureInfo.InvariantCulture,
                "{0} 感知指纹 {1}×{1}；MAE {2:F8}；阈值 {3:G6}；{4}×{4} 最大分块 MAE {5:F8}；分块上限 {6:G6}。",
                recommendation, fingerprintSize, mean, threshold, BlockGridSize, maximumBlockMean, blockThreshold);
            return new PsdImageSimilarityResult(true, candidate, suggestReuse, mean, threshold, fingerprintSize, summary,
                maximumBlockMean, blockThreshold);
        }

        public static float[] ComputePerceptualFingerprint(PsdImagePixels pixels, int size = FingerprintSize)
        {
            if (pixels == null) throw new ArgumentNullException(nameof(pixels));
            if (size <= 0 || size > 32) throw new ArgumentOutOfRangeException(nameof(size), "感知指纹边长必须为 1 到 32，不能按原图尺寸分配指纹。");
            byte[] source = pixels.Rgba;
            int minX = pixels.Width, minY = pixels.Height, maxX = -1, maxY = -1;
            for (int y = 0; y < pixels.Height; y++)
                for (int x = 0; x < pixels.Width; x++)
                    if (source[(y * pixels.Width + x) * 4 + 3] > 0)
                    {
                        minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                        minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                    }
            var result = new float[checked(size * size * 4)];
            if (maxX < 0) return result;
            int width = maxX - minX + 1, height = maxY - minY + 1;
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float sx = (x + 0.5f) * width / size - 0.5f;
                    float sy = (y + 0.5f) * height / size - 0.5f;
                    int x0 = Math.Max(0, Math.Min(width - 1, (int)Math.Floor(sx)));
                    int y0 = Math.Max(0, Math.Min(height - 1, (int)Math.Floor(sy)));
                    int x1 = Math.Min(x0 + 1, width - 1), y1 = Math.Min(y0 + 1, height - 1);
                    float fx = Math.Max(0, sx - x0), fy = Math.Max(0, sy - y0);
                    int i00 = ((minY + y0) * pixels.Width + minX + x0) * 4;
                    int i10 = ((minY + y0) * pixels.Width + minX + x1) * 4;
                    int i01 = ((minY + y1) * pixels.Width + minX + x0) * 4;
                    int i11 = ((minY + y1) * pixels.Width + minX + x1) * 4;
                    float a00 = source[i00 + 3] / 255f, a10 = source[i10 + 3] / 255f;
                    float a01 = source[i01 + 3] / 255f, a11 = source[i11 + 3] / 255f;
                    float alpha = (a00 * (1 - fx) + a10 * fx) * (1 - fy) + (a01 * (1 - fx) + a11 * fx) * fy;
                    if (alpha <= 0.001f) continue;
                    int output = (y * size + x) * 4;
                    for (int channel = 0; channel < 3; channel++)
                    {
                        float premultiplied = (source[i00 + channel] / 255f * a00 * (1 - fx) + source[i10 + channel] / 255f * a10 * fx) * (1 - fy) +
                            (source[i01 + channel] / 255f * a01 * (1 - fx) + source[i11 + channel] / 255f * a11 * fx) * fy;
                        result[output + channel] = Math.Max(0, Math.Min(1, premultiplied / alpha)) * alpha;
                    }
                    result[output + 3] = alpha;
                }
            return result;
        }
    }
}
