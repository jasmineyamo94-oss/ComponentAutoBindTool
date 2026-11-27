using System;
using System.IO;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    public sealed class PsdDecodedImage
    {
        public PsdImagePixels Original { get; }
        public PsdImageNineSliceResult Result { get; }
        public string Fingerprint { get; }

        internal PsdDecodedImage(PsdImagePixels original, PsdImageNineSliceResult result)
        {
            Original = original;
            Result = result;
            Fingerprint = PsdImageFingerprint.Compute(result.Pixels, result.Border, result.IsSliced);
        }

        public PsdImageReviewImage Describe(int id, string name, string resourceName) => new PsdImageReviewImage(
            id, name, resourceName, Original.Width, Original.Height, Result.Pixels.Width, Result.Pixels.Height,
            Result.Border, Result.IsSliced, Fingerprint);

        internal long RetainedBytes => checked(Original.Rgba.LongLength +
            (ReferenceEquals(Original, Result.Pixels) ? 0 : Result.Pixels.Rgba.LongLength));
    }

    // 只从 PSD/PNG 原文件解码；Sprite 仅提供文件路径和切片坐标，不读取导入后的像素。
    public static class PsdImageDecodeService
    {
        private const long SingleBudget = PsdImageExportSession.MaximumSingleImagePixelBytes;
        private const long TotalBudget = PsdImageExportSession.MaximumRetainedPixelBytes;

        public static PsdDecodedImage Read(PsdPrefabPlan plan, PsdPrefabNode node, PsdImageExportOptions options,
            Func<string, Sprite> resolveSprite, long retainedBytes = 0)
            => Read(plan, node, options, resolveSprite, retainedBytes, null);

        internal static PsdDecodedImage Read(PsdPrefabPlan plan, PsdPrefabNode node, PsdImageExportOptions options,
            Func<string, Sprite> resolveSprite, long retainedBytes, Func<PsdImageLibrary> registeredImages)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (node == null) throw new ArgumentNullException(nameof(node));
            var sprite = resolveSprite?.Invoke(node.SpriteId);
            CheckReadBudget(plan, node, sprite, retainedBytes);
            PsdImagePixels pixels;
            using (var source = new PsdImagePixelSource(plan.AssetGuid, options.AllowUnverifiedEffects))
                pixels = source.Read(node, sprite);
            CheckPixelBudget(pixels.Rgba.LongLength, retainedBytes, 0);
            var settings = (options.NodeSettings ?? new PsdImageExportState()).Get(node.Id);
            return new PsdDecodedImage(pixels, Process(pixels, settings, options.AutoNineSlice, node.Id, registeredImages));
        }

        public static PsdImageNineSliceResult Process(PsdImagePixels pixels, PsdImageNodeSettings settings, bool autoNineSlice)
        {
            if (settings == null) throw new ArgumentNullException(nameof(settings));
            return PsdImageNineSliceProcessor.Process(pixels, settings.NineSliceMode, autoNineSlice, settings.Border);
        }

        internal static PsdImageNineSliceResult Process(PsdImagePixels pixels, PsdImageNodeSettings settings,
            bool autoNineSlice, int id, Func<PsdImageLibrary> registeredImages)
        {
            // 源图缩小后，旧边界交给已有图片审核处理；未登记图片及显式复用仍严格验证。
            if (settings.VisualReuse == null && settings.NineSliceMode == PsdImageNineSliceMode.Manual &&
                !PsdImageLibrary.BorderFits(settings.Border, pixels.Width, pixels.Height) &&
                registeredImages?.Invoke().MayUseRegisteredBorder(id, pixels) == true)
                return new PsdImageNineSliceResult(pixels, default, false, "", (long)pixels.Width * pixels.Height);
            return Process(pixels, settings, autoNineSlice);
        }

        public static void CheckReadBudget(PsdPrefabPlan plan, PsdPrefabNode node, Sprite sprite, long retainedBytes)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (node == null) throw new ArgumentNullException(nameof(node));
            if (retainedBytes < 0 || retainedBytes > TotalBudget) throw BudgetExceeded();
            double widthEstimate = Math.Ceiling(node.Bounds.Width), heightEstimate = Math.Ceiling(node.Bounds.Height);
            if (double.IsNaN(widthEstimate) || double.IsNaN(heightEstimate) ||
                widthEstimate <= 0 || heightEstimate <= 0 || widthEstimate > 16384 || heightEstimate > 16384)
                throw BudgetExceeded();
            long pixels = checked((long)widthEstimate * (long)heightEstimate * 4);
            string path = ReadPath(plan, sprite);
            long sourceBytes;
            using (var stream = File.OpenRead(PsdImageStorage.FullPath(path)))
            {
                var header = new byte[24];
                int read = stream.Read(header, 0, header.Length);
                if (read >= 24 && IsPng(header))
                {
                    if (BigEndian(header, 8) != 13 || header[12] != 'I' || header[13] != 'H' ||
                        header[14] != 'D' || header[15] != 'R')
                        throw new InvalidOperationException("PNG 必须以有效的 IHDR 尺寸头开始，不能绕过解码预算。");
                    long width = BigEndian(header, 16), height = BigEndian(header, 20);
                    if (width <= 0 || height <= 0 || width > 16384 || height > 16384) throw BudgetExceeded();
                    if (stream.Length > SingleBudget) throw BudgetExceeded();
                    // 切片也要解码整张来源 PNG，不能仅按节点矩形计费。
                    pixels = Math.Max(pixels, checked(width * height * 4));
                    sourceBytes = stream.Length;
                }
                else if (read >= 4 && IsPsd(header))
                {
                    // PSD 解析保留原始压缩通道；额外预留一份读取/解析副本。
                    sourceBytes = checked(stream.Length * 2);
                }
                else throw new InvalidOperationException("仅支持直接读取 PSD、PSB 或 PNG 原文件。");
            }
            CheckPixelBudget(pixels, retainedBytes, sourceBytes);
        }

        internal static string ReadPath(PsdPrefabPlan plan, Sprite sprite)
        {
            string path = PsdImageStorage.AssetPath(AssetDatabase.GUIDToAssetPath(plan.AssetGuid));
            using (var stream = File.OpenRead(PsdImageStorage.FullPath(path)))
            {
                var header = new byte[4];
                if (stream.Read(header, 0, header.Length) == header.Length && IsPsd(header)) return path;
            }
            if (sprite == null) return path;
            path = AssetDatabase.GetAssetPath(sprite);
            if (string.IsNullOrEmpty(path))
            {
                if (sprite.packed) throw new InvalidOperationException("无法定位 Sprite 原文件，不能读取 Atlas 代替。");
                path = AssetDatabase.GetAssetPath(sprite.texture);
            }
            if (string.IsNullOrEmpty(path))
                throw new InvalidOperationException("Sprite 没有可读取的 PNG 原文件，不能使用其压缩纹理代替。");
            return PsdImageStorage.AssetPath(path);
        }

        private static void CheckPixelBudget(long pixels, long retainedBytes, long sourceBytes)
        {
            // 保守覆盖 PNG 缓存、纹理 CPU/GPU 副本、RGBA 构造 Clone、九宫格压缩与还原临时数组。
            // retainedBytes 包含父窗口纹理以及配对比较时仍在使用的另一张原图/处理图。
            if (pixels <= 0 || pixels > SingleBudget || retainedBytes < 0 || sourceBytes < 0 ||
                checked(retainedBytes + pixels * 12 + sourceBytes) > TotalBudget) throw BudgetExceeded();
        }

        private static bool IsPng(byte[] bytes) => bytes[0] == 137 && bytes[1] == 'P' && bytes[2] == 'N' && bytes[3] == 'G' &&
            bytes[4] == 13 && bytes[5] == 10 && bytes[6] == 26 && bytes[7] == 10;
        private static bool IsPsd(byte[] bytes) => bytes[0] == '8' && bytes[1] == 'B' && bytes[2] == 'P' && bytes[3] == 'S';
        private static long BigEndian(byte[] bytes, int offset) => ((long)bytes[offset] << 24) |
            ((long)bytes[offset + 1] << 16) | ((long)bytes[offset + 2] << 8) | bytes[offset + 3];
        private static InvalidOperationException BudgetExceeded() => new InvalidOperationException(
            "图片复核超过单图 64 MiB / 总 128 MiB 内存预算，请缩小复核范围或来源图片。");
    }
}
