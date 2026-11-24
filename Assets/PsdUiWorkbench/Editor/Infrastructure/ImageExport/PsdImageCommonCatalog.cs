using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    // 资产目录只负责发现、读取和核验。近似度评分和实际移动分别由审核和导出负责。
    internal static class PsdImageCommonCatalog
    {
        private const int MaximumCatalogPaths = 10000;

        internal static string IndexPath(PsdImageExportOptions options) =>
            PsdImageStorage.AssetPath(options.ImageRoot + "/" + PsdImageStorage.IndexName);

        internal static bool IsPublicPath(PsdImageExportOptions options, string path) =>
            PsdImageStorage.IsInside(path, options.CommonRoot) || IsReadOnlyPath(options, path);

        internal static bool IsReadOnlyPath(PsdImageExportOptions options, string path) =>
            (options.ReadOnlyCommonRoots ?? Array.Empty<string>()).Any(root => PsdImageStorage.IsInside(path, root));

        internal static bool IsWritableAsset(string path)
        {
            string file = PsdImageStorage.FullPath(path);
            return File.Exists(file) && (File.GetAttributes(file) & FileAttributes.ReadOnly) == 0 &&
                File.Exists(file + ".meta") && (File.GetAttributes(file + ".meta") & FileAttributes.ReadOnly) == 0;
        }

        internal sealed class Entry
        {
            internal string Path;
            internal PsdImageManagedEntry Managed;
        }

        internal static Entry[] Discover(PsdImageExportOptions options, string document)
        {
            var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            var roots = new[] { options.CommonRoot }.Concat(options.ReadOnlyCommonRoots ?? Array.Empty<string>())
                .Select(PsdImageStorage.AssetPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (roots.Any(root => root.Equals("Assets", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("公共图片搜索目录不能是整个 Assets，请选择更小的公共目录。");
            foreach (string root in roots)
            {
                if (!AssetDatabase.IsValidFolder(root)) continue;
                foreach (string guid in AssetDatabase.FindAssets("t:Texture2D", new[] { root }))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    if (!IsPng(path) || !PsdImageStorage.IsInside(path, root)) continue;
                    Add(path).Managed = null;
                }
            }
            var index = PsdImageStorage.LoadIndex(IndexPath(options));
            foreach (var item in index.Assets)
            {
                if (!IsPng(item.Path) || string.IsNullOrEmpty(item.Guid) || item.FileId == 0) continue;
                if (IsPublicPath(options, item.Path))
                {
                    if (entries.TryGetValue(item.Path, out var publicEntry)) publicEntry.Managed = item;
                    continue;
                }
                if (!PsdImageStorage.IsInside(item.Path, options.ImageRoot) ||
                    string.IsNullOrEmpty(item.CanonicalSourceDocument) || item.CanonicalSourceDocument == document ||
                    AssetDatabase.GUIDToAssetPath(item.Guid) != item.Path) continue;
                Add(item.Path).Managed = item;
            }
            return entries.Values.OrderBy(item => item.Path, StringComparer.OrdinalIgnoreCase).ToArray();

            Entry Add(string path)
            {
                path = PsdImageStorage.AssetPath(path);
                if (entries.TryGetValue(path, out var existing)) return existing;
                if (entries.Count >= MaximumCatalogPaths)
                    throw new InvalidOperationException("公共与已导出图片候选超过 10000 项，请缩小图片目录或审核范围。");
                var entry = new Entry { Path = path };
                entries.Add(path, entry);
                return entry;
            }
        }

        internal static string Signature(string path) =>
            PsdImageStorage.Signature(path) + "|" + PsdImageStorage.ImportSignature(path);

        internal static bool IsIndexedSource(PsdImageManagedEntry entry, PsdCommonImageSource source) =>
            entry != null && entry.Path == source.Path && entry.Guid == source.Guid && entry.FileId == source.FileId &&
            entry.Fingerprint == source.Fingerprint && source.Signature == entry.Signature + "|" + entry.ImportSignature;

        internal static string PromotionPath(PsdImageExportOptions options, PsdImageManagedEntry entry, PsdCommonImageSource source)
        {
            if (!options.PromoteManagedResources || IsPublicPath(options, source.Path) ||
                !IsIndexedSource(entry, source) || !entry.Owned || entry.Common ||
                !PsdImageStorage.IsInside(source.Path, options.ImageRoot) ||
                !IsWritableAsset(source.Path) || !PsdImageNameRules.Validate(entry.Name, out _)) return "";
            string target = PsdImageStorage.AssetPath(options.CommonRoot + "/" + entry.Name + ".png");
            return IsReadOnlyPath(options, target) ? "" : target;
        }

        internal static PsdCommonImageSource Read(string path) => Read(path, 0);

        internal static PsdCommonImageSource Read(string path, long retainedBytes)
        {
            path = PsdImageStorage.AssetPath(path);
            if (!IsPng(path) || !(AssetImporter.GetAtPath(path) is TextureImporter importer) ||
                importer.textureType != TextureImporterType.Sprite || importer.spriteImportMode != SpriteImportMode.Single ||
                !File.Exists(PsdImageStorage.FullPath(path))) return null;
            long bytes = PixelBytes(path);
            if (retainedBytes < 0 || checked(retainedBytes + bytes * 6) > PsdImageExportSession.MaximumRetainedPixelBytes)
                throw new InvalidOperationException("读取公共 Sprite 超过图片审核内存预算，请缩小审核范围。");
            string before = Signature(path);
            var pixels = PsdImageImport.Read(path);
            if (!PsdImageImport.TryCompatible(path, pixels, out Sprite sprite, out var border) ||
                !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string guid, out long fileId) ||
                AssetDatabase.GUIDToAssetPath(guid) != path ||
                (long)border.Left + border.Right >= pixels.Width || (long)border.Bottom + border.Top >= pixels.Height) return null;
            if (before != Signature(path)) throw new IOException("公共图片读取期间发生变化，请重新审核：" + path);
            return new PsdCommonImageSource(path, guid, fileId, sprite, pixels, border, before);
        }

        private static long PixelBytes(string path)
        {
            using var stream = File.OpenRead(PsdImageStorage.FullPath(path));
            var header = new byte[24];
            int offset = 0;
            while (offset < header.Length)
            {
                int read = stream.Read(header, offset, header.Length - offset);
                if (read == 0) throw new IOException("公共 PNG 缺少尺寸头：" + path);
                offset += read;
            }
            uint width = UIntAt(16), height = UIntAt(20);
            if (width == 0 || height == 0 || width > 16384 || height > 16384 ||
                (long)width * height * 4 > PsdImageExportSession.MaximumSingleImagePixelBytes)
                throw new InvalidOperationException("公共 PNG 超过图片审核单图内存或尺寸预算：" + path);
            return (long)width * height * 4;

            uint UIntAt(int i) => (uint)header[i] << 24 | (uint)header[i + 1] << 16 | (uint)header[i + 2] << 8 | header[i + 3];
        }

        private static bool IsPng(string path) => !string.IsNullOrEmpty(path) && path.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
    }

    internal sealed class PsdCommonImageSource
    {
        internal string Path { get; }
        internal string Guid { get; }
        internal long FileId { get; }
        internal Sprite Sprite { get; }
        internal PsdImagePixels Pixels { get; }
        internal PsdImageBorder Border { get; }
        internal string Fingerprint { get; }
        internal string Signature { get; }

        internal PsdCommonImageSource(string path, string guid, long fileId, Sprite sprite,
            PsdImagePixels pixels, PsdImageBorder border, string signature)
        {
            Path = path; Guid = guid; FileId = fileId; Sprite = sprite; Pixels = pixels; Border = border; Signature = signature;
            Fingerprint = PsdImageFingerprint.Compute(pixels, border, !border.IsZero);
        }
    }
}
