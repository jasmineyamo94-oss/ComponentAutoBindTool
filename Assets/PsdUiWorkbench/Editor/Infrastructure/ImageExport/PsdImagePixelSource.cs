using System;
using System.Collections.Generic;
using System.IO;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    public sealed class PsdImageRenderIssue
    {
        public int? LayerId { get; }
        public string LayerPath { get; }
        public string Reason { get; }
        public bool CanSimplifyRoundCorners { get; }

        internal PsdImageRenderIssue(int? layerId, string layerPath, string reason, bool canSimplify = false)
        {
            LayerId = layerId;
            LayerPath = layerPath;
            Reason = reason;
            CanSimplifyRoundCorners = canSimplify;
        }

        public override string ToString() => LayerId.HasValue
            ? $"{LayerPath}（图层 ID {LayerId}）：{Reason}" : $"{LayerPath}：{Reason}";
    }

    public readonly struct PsdSolidColorFill
    {
        public Color32 Color { get; }
        public PixelRect Bounds { get; }
        public bool Rounded { get; }

        internal PsdSolidColorFill(Color32 color, PixelRect bounds, bool rounded)
        {
            Color = color;
            Bounds = bounds;
            Rounded = rounded;
        }
    }

    public sealed class PsdImagePixelSource : IDisposable
    {
        private readonly string _path;
        private readonly bool _allowUnverifiedEffects;
        private readonly List<string> _diagnostics = new List<string>();
        private PsdLocalImageDecoder _decoder;
        private string _cachedPngPath;
        private PngPixels _cachedPng;
        private bool _sourceIsPng;
        private bool _disposed;

        public IReadOnlyList<string> Diagnostics { get; }
        // 仅统计当前保留的单份 PNG 解码缓存，不包含调用者持有的输出；其上限为单图 64 MiB。
        public long CachedPngBytes => _cachedPng == null ? 0 : _cachedPng.Colors.LongLength * 4;

        public PsdImagePixelSource(string assetGuid, bool allowUnverifiedEffects = false)
        {
            if (string.IsNullOrEmpty(assetGuid)) throw new ArgumentException("原图片资产 GUID 不能为空。", nameof(assetGuid));
            _path = AssetDatabase.GUIDToAssetPath(assetGuid);
            if (string.IsNullOrEmpty(_path) || !File.Exists(_path))
                throw new FileNotFoundException("找不到图片原文件，无法独立解码。", _path);
            _allowUnverifiedEffects = allowUnverifiedEffects;
            Diagnostics = _diagnostics.AsReadOnly();
        }

        // 只检查原稿结构；复用同一 PSD 解码器，不解压像素，也不使用导入 Sprite 作为证据。
        public IReadOnlyList<PsdImageRenderIssue> Inspect(PsdPrefabNode node, PsdSolidFillPolicy solidFillPolicy,
            out PsdSolidColorFill? solidFill)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PsdImagePixelSource));
            if (node == null) throw new ArgumentNullException(nameof(node));
            EnsureSourceKind();
            solidFill = null;
            if (_decoder == null) return Array.Empty<PsdImageRenderIssue>();
            return _decoder.Inspect(node.Id, solidFillPolicy, _allowUnverifiedEffects, out solidFill);
        }

        public PsdImagePixels Read(PsdPrefabNode node, Sprite original)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PsdImagePixelSource));
            if (node == null) throw new ArgumentNullException(nameof(node));
            EnsureSourceKind();
            if (_decoder != null)
                return _decoder.Read(node.Id, PsdLocalImageRect.FromPlan(node.Bounds), _allowUnverifiedEffects, Report);

            // PNG 的 UI 布局坐标不是图片内坐标；Sprite 只提供原文件路径和切片元数据，绝不提供像素。
            string path = _path;
            if (original != null)
            {
                path = AssetDatabase.GetAssetPath(original);
                if (string.IsNullOrEmpty(path)) path = AssetDatabase.GetAssetPath(original.texture);
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    throw new InvalidOperationException($"图层 ID {node.Id}：Sprite 没有可读取的 PNG 原文件，不能使用其压缩纹理代替。");
            }
            PngPixels png = GetPng(path);
            if (png.HasIcc)
            {
                string message = $"图层 ID {node.Id}：PNG「{path}」含 ICC 配置，本地解码未执行 ICC 色彩转换，必须复核色差。";
                if (!_allowUnverifiedEffects) throw new InvalidOperationException(message);
                Report(message);
            }
            RectInt rect = PngRect(png, original, path);
            PsdLocalImageRect.ValidateSize(rect.width, rect.height);
            var rgba = new byte[checked(rect.width * rect.height * 4)];
            for (int y = 0; y < rect.height; y++)
            for (int x = 0; x < rect.width; x++)
            {
                var color = png.Colors[(rect.y + y) * png.Width + rect.x + x];
                int p = (y * rect.width + x) * 4;
                rgba[p] = color.r; rgba[p + 1] = color.g; rgba[p + 2] = color.b; rgba[p + 3] = color.a;
            }
            return new PsdImagePixels(rect.width, rect.height, rgba);
        }

        private void EnsureSourceKind()
        {
            if (_decoder != null || _sourceIsPng) return;
            byte[] header = new byte[8];
            using (var stream = File.OpenRead(_path))
            {
                if (stream.Read(header, 0, header.Length) != header.Length)
                    throw new InvalidOperationException("图片原文件不完整，无法解码。");
            }
            if (header[0] == '8' && header[1] == 'B' && header[2] == 'P' && header[3] == 'S')
            {
                _decoder = new PsdLocalImageDecoder(_path);
                return;
            }
            if (!IsPng(header))
                throw new InvalidOperationException("仅支持直接读取 PSD、PSB 或 PNG 原文件；不会回退到 Sprite、截图或外部程序。");
            _sourceIsPng = true;
        }

        private PngPixels GetPng(string path)
        {
            if (_cachedPng != null && string.Equals(_cachedPngPath, path, StringComparison.OrdinalIgnoreCase))
                return _cachedPng;
            // 必须先解除旧图引用，再读取或解码新图；不累计不同文件，A/B/A 可以重新解码。
            _cachedPng = null;
            _cachedPngPath = null;
            byte[] bytes = File.ReadAllBytes(path);
            if (!IsPng(bytes))
                throw new InvalidOperationException($"Sprite 原文件「{path}」不是 PNG；不会从导入后的纹理读取像素。");
            bool hasIcc = InspectPng(bytes);
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false, true) { hideFlags = HideFlags.HideAndDontSave };
            try
            {
                if (!ImageConversion.LoadImage(texture, bytes, false))
                    throw new InvalidOperationException("PNG 原始字节解码失败。");
                PsdLocalImageRect.ValidateSize(texture.width, texture.height);
                var png = new PngPixels(texture.width, texture.height, texture.GetPixels32(), hasIcc);
                _cachedPng = png;
                _cachedPngPath = path;
                return png;
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
        }

        private static RectInt PngRect(PngPixels png, Sprite original, string path)
        {
            if (original == null) return new RectInt(0, 0, png.Width, png.Height);
            // 读取导入纹理尺寸仅用于坐标比例，不能使用 Atlas 的 textureRect 或压缩纹理像素。
            var imported = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (imported == null || imported.width <= 0 || imported.height <= 0)
                throw new InvalidOperationException("无法取得 PNG 原资产的导入尺寸，不能可靠还原 Sprite 切片。");
            Rect rect = original.rect;
            int left = MapPngEdge(rect.xMin, png.Width, imported.width);
            int right = MapPngEdge(rect.xMax, png.Width, imported.width);
            int bottom = MapPngEdge(rect.yMin, png.Height, imported.height);
            int top = MapPngEdge(rect.yMax, png.Height, imported.height);
            if (left < 0 || bottom < 0 || right > png.Width || top > png.Height || right <= left || top <= bottom)
                throw new InvalidOperationException("Sprite 切片超出 PNG 原始范围，无法无损读取。");
            return new RectInt(left, bottom, right - left, top - bottom);
        }

        private static int MapPngEdge(float importedEdge, int sourceSize, int importedSize)
        {
            double edge = (double)importedEdge * sourceSize / importedSize;
            double rounded = Math.Round(edge, MidpointRounding.AwayFromZero);
            if (double.IsNaN(edge) || double.IsInfinity(edge) || Math.Abs(edge - rounded) > 0.01 ||
                rounded < int.MinValue || rounded > int.MaxValue)
                throw new InvalidOperationException("缩放后的 Sprite 切片无法对应原 PNG 的整数像素边界，不能有损缩放或猜测裁剪位置。");
            return (int)rounded;
        }

        private static bool IsPng(byte[] bytes) => bytes.Length >= 8 &&
            bytes[0] == 137 && bytes[1] == 'P' && bytes[2] == 'N' && bytes[3] == 'G' &&
            bytes[4] == 13 && bytes[5] == 10 && bytes[6] == 26 && bytes[7] == 10;

        private static bool InspectPng(byte[] bytes)
        {
            bool hasIcc = false;
            bool hasHeader = false;
            int offset = 8;
            while (offset <= bytes.Length - 12)
            {
                uint length = ((uint)bytes[offset] << 24) | ((uint)bytes[offset + 1] << 16) |
                    ((uint)bytes[offset + 2] << 8) | bytes[offset + 3];
                if (length > int.MaxValue || length > bytes.Length - offset - 12)
                    throw new InvalidOperationException("PNG 数据块长度无效。");
                string type = System.Text.Encoding.ASCII.GetString(bytes, offset + 4, 4);
                if (type == "IHDR")
                {
                    if (length != 13) throw new InvalidOperationException("PNG 图片头无效。");
                    hasHeader = true;
                    int width = ReadInt32(bytes, offset + 8), height = ReadInt32(bytes, offset + 12);
                    PsdLocalImageRect.ValidateSize(width, height);
                    if (bytes[offset + 16] > 8)
                        throw new InvalidOperationException($"PNG 位深为 {bytes[offset + 16]}，当前仅支持不高于 8 位的原始通道，不能静默降位深。");
                }
                else if (type == "iCCP") hasIcc = true;
                offset += checked((int)length + 12);
                if (type == "IEND") break;
            }
            if (!hasHeader) throw new InvalidOperationException("PNG 缺少有效图片头。");
            return hasIcc;
        }

        private static int ReadInt32(byte[] data, int offset) =>
            (data[offset] << 24) | (data[offset + 1] << 16) | (data[offset + 2] << 8) | data[offset + 3];

        private void Report(string message)
        {
            if (!_diagnostics.Contains(message)) _diagnostics.Add(message);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _decoder?.Dispose();
            _decoder = null;
            _cachedPng = null;
            _cachedPngPath = null;
        }

        private sealed class PngPixels
        {
            internal readonly int Width, Height;
            internal readonly Color32[] Colors;
            internal readonly bool HasIcc;
            internal PngPixels(int width, int height, Color32[] colors, bool hasIcc)
            { Width = width; Height = height; Colors = colors; HasIcc = hasIcc; }
        }
    }
}
