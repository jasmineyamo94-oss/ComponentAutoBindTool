using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Presentation
{
    public sealed class PsdImageCardPreviewCache : IDisposable
    {
        public const int ThumbnailEdge = 144;
        public const long MaximumRetainedBytes = 8L * 1024 * 1024;
        private const long EntryOverhead = 4096;
        private readonly Dictionary<int, Entry> _entries = new Dictionary<int, Entry>();
        private readonly int _maximumEntries;
        private readonly int _thumbnailEdge;
        private long _clock;
        private bool _disposed;

        private sealed class Entry
        {
            internal string Key;
            internal Texture2D Texture;
            internal long Bytes;
            internal long LastUsed;
        }

        public int TextureCount => _entries.Count;
        public long RetainedBytes { get; private set; }

        public PsdImageCardPreviewCache(int maximumEntries = 48, int thumbnailEdge = ThumbnailEdge)
        {
            if (maximumEntries < 1 || maximumEntries > 128) throw new ArgumentOutOfRangeException(nameof(maximumEntries));
            if (thumbnailEdge < 1 || thumbnailEdge > 512) throw new ArgumentOutOfRangeException(nameof(thumbnailEdge));
            _maximumEntries = maximumEntries;
            _thumbnailEdge = thumbnailEdge;
        }

        public Texture2D GetOrLoad(PsdPrefabPlan plan, PsdPrefabNode node, PsdImageExportOptions options,
            Func<string, Sprite> resolveSprite, long otherRetainedBytes = 0)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PsdImageCardPreviewCache));
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (node == null) throw new ArgumentNullException(nameof(node));
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (otherRetainedBytes < 0 || otherRetainedBytes > PsdImageExportSession.MaximumRetainedPixelBytes ||
                otherRetainedBytes + RetainedBytes > PsdImageExportSession.MaximumRetainedPixelBytes)
                throw new InvalidOperationException("图片预览已超出共享内存预算。");
            var sprite = resolveSprite?.Invoke(node.SpriteId);
            string key = SourceKey(plan, node, options, sprite);
            if (_entries.TryGetValue(node.Id, out var existing))
            {
                if (existing.Key == key && existing.Texture != null)
                {
                    existing.LastUsed = ++_clock;
                    return existing.Texture;
                }
                Remove(node.Id);
            }
            long reservation = checked((long)_thumbnailEdge * _thumbnailEdge * 12 + EntryOverhead);
            while (_entries.Count >= _maximumEntries || RetainedBytes + reservation > MaximumRetainedBytes)
                RemoveOldest();
            var rawOptions = options.Snapshot();
            rawOptions.AutoNineSlice = false;
            rawOptions.NodeSettings = new PsdImageExportState(new[]
            {
                new KeyValuePair<int, PsdImageNodeSettings>(node.Id,
                    new PsdImageNodeSettings(nineSliceMode: PsdImageNineSliceMode.Disabled))
            });
            var decoded = PsdImageDecodeService.Read(plan, node, rawOptions, _ => sprite,
                checked(otherRetainedBytes + RetainedBytes + reservation));
            // 卡片始终显示目标自身原图；九宫格与 VisualReuse 都不能替换审核证据。
            var original = decoded.Original;
            if (SourceKey(plan, node, options, sprite) != key)
                throw new InvalidOperationException("预览读取期间来源图片发生变化，请重新加载。");
            double ratio = Math.Min(1d, (double)_thumbnailEdge / Math.Max(original.Width, original.Height));
            int width = Math.Max(1, (int)Math.Round(original.Width * ratio));
            int height = Math.Max(1, (int)Math.Round(original.Height * ratio));
            var rgba = new byte[checked(width * height * 4)];
            for (int y = 0; y < height; y++)
            {
                int sy = Math.Min(original.Height - 1, (int)((y + 0.5d) * original.Height / height));
                for (int x = 0; x < width; x++)
                {
                    int sx = Math.Min(original.Width - 1, (int)((x + 0.5d) * original.Width / width));
                    Buffer.BlockCopy(original.Rgba, (sy * original.Width + sx) * 4, rgba, (y * width + x) * 4, 4);
                }
            }
            Texture2D texture = null;
            try
            {
                texture = new Texture2D(width, height, TextureFormat.RGBA32, false)
                {
                    name = "图片审核缩略图",
                    hideFlags = HideFlags.HideAndDontSave,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                };
                texture.LoadRawTextureData(rgba);
                texture.Apply(false, false);
                long bytes = checked((long)width * height * 8 + EntryOverhead);
                _entries.Add(node.Id, new Entry { Key = key, Texture = texture, Bytes = bytes, LastUsed = ++_clock });
                RetainedBytes = checked(RetainedBytes + bytes);
                return texture;
            }
            catch
            {
                if (texture != null) UnityEngine.Object.DestroyImmediate(texture);
                throw;
            }
        }

        private static string SourceKey(PsdPrefabPlan plan, PsdPrefabNode node, PsdImageExportOptions options, Sprite sprite)
        {
            string path = AssetDatabase.GUIDToAssetPath(plan.AssetGuid);
            string extension = Path.GetExtension(path);
            if (!extension.Equals(".psd", StringComparison.OrdinalIgnoreCase) &&
                !extension.Equals(".psb", StringComparison.OrdinalIgnoreCase) && sprite != null)
                path = AssetDatabase.GetAssetPath(sprite);
            if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/", StringComparison.Ordinal))
                throw new InvalidOperationException("图片预览来源必须位于 Assets 内。");
            string full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Application.dataPath), path));
            var info = new FileInfo(full);
            if (!info.Exists) throw new FileNotFoundException("图片预览来源已不存在。", path);
            var rect = sprite == null ? default : sprite.rect;
            return string.Join("|", plan.AssetGuid, path, info.Length.ToString(CultureInfo.InvariantCulture),
                info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture), node.Id.ToString(CultureInfo.InvariantCulture),
                node.Bounds.X.ToString("R", CultureInfo.InvariantCulture), node.Bounds.Y.ToString("R", CultureInfo.InvariantCulture),
                node.Bounds.Width.ToString("R", CultureInfo.InvariantCulture), node.Bounds.Height.ToString("R", CultureInfo.InvariantCulture),
                rect.x.ToString("R", CultureInfo.InvariantCulture), rect.y.ToString("R", CultureInfo.InvariantCulture),
                rect.width.ToString("R", CultureInfo.InvariantCulture), rect.height.ToString("R", CultureInfo.InvariantCulture),
                options.AllowUnverifiedEffects ? "1" : "0");
        }

        private void RemoveOldest()
        {
            int id = 0;
            long oldest = long.MaxValue;
            foreach (var pair in _entries)
                if (pair.Value.LastUsed < oldest) { id = pair.Key; oldest = pair.Value.LastUsed; }
            if (_entries.Count == 0) throw new InvalidOperationException("缩略图缓存无法满足内存预算。");
            Remove(id);
        }

        private void Remove(int id)
        {
            if (!_entries.TryGetValue(id, out var entry)) return;
            _entries.Remove(id);
            RetainedBytes -= entry.Bytes;
            if (entry.Texture != null) UnityEngine.Object.DestroyImmediate(entry.Texture);
        }

        public void Clear()
        {
            foreach (var entry in _entries.Values)
                if (entry.Texture != null) UnityEngine.Object.DestroyImmediate(entry.Texture);
            _entries.Clear();
            RetainedBytes = 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            Clear();
            _disposed = true;
        }
    }
}
