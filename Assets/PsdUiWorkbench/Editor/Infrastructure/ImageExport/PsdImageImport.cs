using System;
using System.IO;
using System.Linq;
using System.Reflection;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEditor.U2D.Sprites;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    // 普通复用只读；Border 修改只能由独立且有恢复日志的显式事务调用。
    internal static class PsdImageImport
    {
        private static readonly string[] Platforms =
        {
            "Standalone", "Android", "iPhone", "WebGL", "Windows Store Apps", "PS4", "PS5",
            "XboxOne", "GameCoreXboxOne", "GameCoreXboxSeries", "Nintendo Switch", "tvOS", "VisionOS"
        };

        internal static byte[] Encode(PsdImagePixels pixels)
        {
            var texture = new Texture2D(pixels.Width, pixels.Height, TextureFormat.RGBA32, false);
            try
            {
                texture.LoadRawTextureData(pixels.Rgba); texture.Apply(false, false);
                return texture.EncodeToPNG();
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
        }

        internal static PsdImagePixels Read(string path)
        {
            string full = PsdImageStorage.FullPath(path);
            if (!string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("精确复用只接受无损 PNG：" + path);
            CheckPngBudget(full);
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            try
            {
                if (!texture.LoadImage(File.ReadAllBytes(full), false)) throw new IOException("无法解码 PNG：" + path);
                var colors = texture.GetPixels32();
                var rgba = new byte[checked(colors.Length * 4)];
                for (int i = 0; i < colors.Length; i++)
                {
                    rgba[i * 4] = colors[i].r; rgba[i * 4 + 1] = colors[i].g;
                    rgba[i * 4 + 2] = colors[i].b; rgba[i * 4 + 3] = colors[i].a;
                }
                return new PsdImagePixels(texture.width, texture.height, rgba);
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
        }

        private static void CheckPngBudget(string full)
        {
            using var stream = File.OpenRead(full);
            var header = new byte[24];
            int read = 0;
            while (read < header.Length)
            {
                int count = stream.Read(header, read, header.Length - read);
                if (count == 0) throw new IOException("PNG 文件头不完整：" + full);
                read += count;
            }
            if (!header.Take(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
                header[8] != 0 || header[9] != 0 || header[10] != 0 || header[11] != 13 ||
                header[12] != 73 || header[13] != 72 || header[14] != 68 || header[15] != 82)
                throw new IOException("PNG 文件头无效：" + full);
            uint width = (uint)header[16] << 24 | (uint)header[17] << 16 | (uint)header[18] << 8 | header[19];
            uint height = (uint)header[20] << 24 | (uint)header[21] << 16 | (uint)header[22] << 8 | header[23];
            if (width == 0 || height == 0 || width > 16384 || height > 16384 ||
                (long)width * height * 4 > PsdImageExportSession.MaximumSingleImagePixelBytes ||
                stream.Length > PsdImageExportSession.MaximumSingleImagePixelBytes * 2 + 1024 * 1024)
                throw new IOException("公共 PNG 超过单图像素或文件预算，已跳过：" + full);
        }

        internal static Sprite ConfigureNew(string path, PsdImageNineSliceResult result, string expectedFileHash, Action imported)
        {
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            if (PsdImageStorage.FileHash(PsdImageStorage.FullPath(path)) != expectedFileHash)
                throw new IOException("初次导入期间 PNG 被外部修改，已停止配置：" + path);
            imported();
            if (!(AssetImporter.GetAtPath(path) is TextureImporter importer))
                throw new InvalidOperationException("PNG 导入器不可用：" + path);
            RequireEditingCapabilities(importer);
            importer.textureType = TextureImporterType.Sprite;
            importer.textureShape = TextureImporterShape.Texture2D;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.spritePixelsPerUnit = 100;
            importer.filterMode = FilterMode.Bilinear;
            importer.wrapMode = TextureWrapMode.Clamp;
            importer.sRGBTexture = true;
            importer.mipmapEnabled = false;
            importer.streamingMipmaps = false;
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.crunchedCompression = false;
            importer.maxTextureSize = 16384;
            importer.npotScale = TextureImporterNPOTScale.None;
            importer.alphaSource = TextureImporterAlphaSource.FromInput;
            importer.alphaIsTransparency = true;
            importer.swizzleR = TextureImporterSwizzle.R;
            importer.swizzleG = TextureImporterSwizzle.G;
            importer.swizzleB = TextureImporterSwizzle.B;
            importer.swizzleA = TextureImporterSwizzle.A;
            importer.isReadable = false;
            importer.spritePackingTag = "";
            foreach (string platform in Platforms)
                if (importer.GetPlatformTextureSettings(platform).overridden) importer.ClearPlatformTextureSettings(platform);
            var defaults = importer.GetDefaultPlatformTextureSettings();
            defaults.format = TextureImporterFormat.RGBA32;
            defaults.textureCompression = TextureImporterCompression.Uncompressed;
            defaults.crunchedCompression = false;
            defaults.maxTextureSize = 16384;
            importer.SetPlatformTextureSettings(defaults);
            var settings = new TextureImporterSettings();
            importer.ReadTextureSettings(settings);
            settings.spriteAlignment = (int)SpriteAlignment.Center;
            settings.spritePivot = new Vector2(0.5f, 0.5f);
            settings.spriteMeshType = SpriteMeshType.FullRect;
            settings.spriteExtrude = 0;
            SetBorder(importer, settings, result.Border);
            importer.SetTextureSettings(settings);
            importer.SaveAndReimport();
            if (!TryCompatible(path, result.Pixels, out Sprite sprite, out PsdImageBorder border) || !border.Equals(result.Border))
                throw new InvalidOperationException("图片导入结果不满足标准 Single Sprite 语义：" + path);
            return sprite;
        }

        internal static void ConfigureBorder(string path, PsdImagePixels pixels, PsdImageBorder border,
            Action beforeWrite, Action<string> recordExpectedImport, Action imported)
        {
            if (border.IsZero || (long)border.Left + border.Right >= pixels.Width ||
                (long)border.Bottom + border.Top >= pixels.Height)
                throw new InvalidOperationException("公共图片的九宫格边界必须保留有效中心区域。");
            if (!(AssetImporter.GetAtPath(path) is TextureImporter importer))
                throw new InvalidOperationException("公共 PNG 的 Sprite 导入器不可用：" + path);
            RequireEditingCapabilities(importer, false);
            var settings = new TextureImporterSettings();
            importer.ReadTextureSettings(settings);
            beforeWrite();
            SetBorder(importer, settings, border);
            importer.SetTextureSettings(settings);
            string expectedImportSignature = PsdImageStorage.ImportSignature(path);
            // 写盘前持久化预期状态，编辑器中断也能区别自有改动与外部改动。
            recordExpectedImport(expectedImportSignature);
            importer.SaveAndReimport();
            PsdImageExportFaults.Hit("公共 Border 已写入待记账", path);
            if (PsdImageStorage.ImportSignature(path) != expectedImportSignature)
                throw new IOException("公共 Border 导入期间其他导入设置发生变化，已保留供安全恢复：" + path);
            imported();
            if (!TryCompatible(path, pixels, out _, out var actual) || !actual.Equals(border))
                throw new IOException("公共图片 Border 导入后核验失败：" + path);
        }

        internal static void RestoreImporter(string path, string snapshot)
        {
            if (!(AssetImporter.GetAtPath(path) is TextureImporter importer) || string.IsNullOrEmpty(snapshot))
                throw new InvalidOperationException("缺少可恢复的公共图片导入器快照：" + path);
            RequireEditingCapabilities(importer, false);
            EditorJsonUtility.FromJsonOverwrite(snapshot, importer);
            // 导入器 JSON 反序列化不会清除原生 Sprite Border；升级前的边界已核验为零。
            var settings = new TextureImporterSettings();
            importer.ReadTextureSettings(settings);
            SetBorder(importer, settings, default);
            importer.SetTextureSettings(settings);
            importer.SaveAndReimport();
        }

        private static void RequireEditingCapabilities(TextureImporter importer, bool requirePivot = true)
        {
            var factories = new SpriteDataProviderFactories();
            factories.Init();
            var provider = factories.GetSpriteEditorDataProviderFromObject(importer);
            if (provider == null) throw new NotSupportedException("当前 PNG 导入器不提供正式 Sprite 编辑能力，已停止导出。");
            provider.InitSpriteEditorDataProvider();
            var editor = provider.GetDataProvider<ISpriteFrameEditCapability>();
            if (editor == null) throw new NotSupportedException("当前 PNG 导入器不支持 Sprite 帧编辑能力检查，已停止导出。");
            var capabilities = editor.GetEditCapability();
            if (!capabilities.HasCapability(EEditCapability.EditBorder) ||
                (requirePivot && !capabilities.HasCapability(EEditCapability.EditPivot)))
                throw new NotSupportedException("当前 PNG 导入器不允许所需的 Sprite 边界或中心轴点编辑，已停止导出。");
        }

        // 仅使用 Unity 的公开导入 API；旧版本没有边界能力时明确失败，不操作 .meta。
        private static void SetBorder(TextureImporter importer, TextureImporterSettings settings, PsdImageBorder border)
        {
            var value = new Vector4(border.Left, border.Bottom, border.Right, border.Top);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public;
            var property = typeof(TextureImporterSettings).GetProperty("spriteBorder", flags);
            if (property != null && property.CanWrite && property.PropertyType == typeof(Vector4))
            { property.SetValue(settings, value, null); return; }
            var field = typeof(TextureImporterSettings).GetField("spriteBorder", flags);
            if (field != null && field.FieldType == typeof(Vector4)) { field.SetValue(settings, value); return; }
            var importerProperty = typeof(TextureImporter).GetProperty("spriteBorder", flags);
            if (importerProperty != null && importerProperty.CanWrite && importerProperty.PropertyType == typeof(Vector4))
            {
                importerProperty.SetValue(importer, value, null);
                importer.ReadTextureSettings(settings);
                settings.spriteAlignment = (int)SpriteAlignment.Center;
                settings.spritePivot = new Vector2(0.5f, 0.5f);
                settings.spriteMeshType = SpriteMeshType.FullRect;
                settings.spriteExtrude = 0;
                return;
            }
            throw new NotSupportedException("当前 Unity 缺少正式的 Sprite Border 导入 API，已停止图片导出。");
        }

        internal static bool TryCompatible(string path, PsdImagePixels pixels, out Sprite sprite, out PsdImageBorder border)
        {
            sprite = null; border = default;
            PsdImageStorage.AssetPath(path);
            if (!(AssetImporter.GetAtPath(path) is TextureImporter importer) ||
                importer.textureType != TextureImporterType.Sprite || importer.textureShape != TextureImporterShape.Texture2D ||
                importer.spriteImportMode != SpriteImportMode.Single || importer.spritePixelsPerUnit != 100 ||
                importer.filterMode != FilterMode.Bilinear || importer.wrapModeU != TextureWrapMode.Clamp ||
                importer.wrapModeV != TextureWrapMode.Clamp || importer.wrapModeW != TextureWrapMode.Clamp ||
                !importer.sRGBTexture || importer.mipmapEnabled || importer.streamingMipmaps || importer.isReadable ||
                importer.textureCompression != TextureImporterCompression.Uncompressed || importer.crunchedCompression ||
                importer.npotScale != TextureImporterNPOTScale.None || !importer.alphaIsTransparency ||
                importer.alphaSource != TextureImporterAlphaSource.FromInput ||
                importer.swizzleR != TextureImporterSwizzle.R || importer.swizzleG != TextureImporterSwizzle.G ||
                importer.swizzleB != TextureImporterSwizzle.B || importer.swizzleA != TextureImporterSwizzle.A ||
                !string.IsNullOrEmpty(importer.spritePackingTag) || importer.maxTextureSize < Math.Max(pixels.Width, pixels.Height) ||
                Platforms.Any(platform => importer.GetPlatformTextureSettings(platform).overridden)) return false;
            var defaults = importer.GetDefaultPlatformTextureSettings();
            if ((defaults.format != TextureImporterFormat.Automatic && defaults.format != TextureImporterFormat.RGBA32) ||
                defaults.textureCompression != TextureImporterCompression.Uncompressed || defaults.crunchedCompression ||
                defaults.maxTextureSize < Math.Max(pixels.Width, pixels.Height)) return false;
            var settings = new TextureImporterSettings(); importer.ReadTextureSettings(settings);
            if (settings.spriteAlignment != (int)SpriteAlignment.Center || settings.spritePivot != new Vector2(0.5f, 0.5f) ||
                settings.spriteMeshType != SpriteMeshType.FullRect || settings.spriteExtrude != 0) return false;
            var sprites = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().ToArray();
            if (sprites.Length != 1) return false;
            sprite = sprites[0];
            if (sprite.texture == null || sprite.texture.width != pixels.Width || sprite.texture.height != pixels.Height ||
                sprite.rect != new Rect(0, 0, pixels.Width, pixels.Height) ||
                sprite.pivot != new Vector2(pixels.Width * 0.5f, pixels.Height * 0.5f) || sprite.pixelsPerUnit != 100) return false;
            if (sprite.texture.isReadable || sprite.texture.mipmapCount != 1 || sprite.texture.filterMode != FilterMode.Bilinear ||
                sprite.texture.wrapModeU != TextureWrapMode.Clamp || sprite.texture.wrapModeV != TextureWrapMode.Clamp ||
                sprite.texture.wrapModeW != TextureWrapMode.Clamp) return false;
            Vector4 value = sprite.border;
            if (value.x != Mathf.Round(value.x) || value.y != Mathf.Round(value.y) ||
                value.z != Mathf.Round(value.z) || value.w != Mathf.Round(value.w)) return false;
            border = new PsdImageBorder((int)value.x, (int)value.y, (int)value.z, (int)value.w);
            return true;
        }

        internal static bool Equal(PsdImagePixels left, PsdImagePixels right) => left.Width == right.Width &&
            left.Height == right.Height && left.Rgba.SequenceEqual(right.Rgba);
    }
}
