using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImagePixelSourceTests
    {
        private string _root;
        [SetUp] public void SetUp()
        {
            _root = "Assets/PsdUiWorkbench/Tests/ImagePixels_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(_root));
        }
        [TearDown] public void TearDown() => AssetDatabase.DeleteAsset(_root);

        [Test]
        public void ReadsOriginalPngBytesWithoutChangingUnreadableCompressedImporter()
        {
            string path = _root + "/source.png";
            var expected = new[] { new Color32(12, 34, 56, 0), new Color32(79, 81, 117, 128), new Color32(1, 2, 3, 255) };
            var texture = new Texture2D(3, 1, TextureFormat.RGBA32, false);
            try { texture.SetPixels32(expected); texture.Apply(); File.WriteAllBytes(path, texture.EncodeToPNG()); }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.isReadable = false;
            importer.textureCompression = TextureImporterCompression.Compressed;
            importer.SaveAndReimport();
            byte[] metadata = File.ReadAllBytes(path + ".meta");
            byte[] original = File.ReadAllBytes(path);
            var snapshot = new PsdDocumentSnapshot(AssetDatabase.AssetPathToGUID(path), 3, 1,
                new[] { new PsdNode(1, null, "Icon", false, true, true, false, "one", new PixelRect(0, 0, 3, 1), 0) });
            var node = PsdPrefabPlanner.Build(snapshot, new PsdVisibilityState()).Nodes.Single();
            using (var source = new PsdImagePixelSource(snapshot.AssetGuid))
            {
                var pixels = source.Read(node, AssetDatabase.LoadAssetAtPath<Sprite>(path));
                Assert.That(pixels.Width, Is.EqualTo(3));
                Assert.That(pixels.Rgba, Is.EqualTo(expected.SelectMany(c => new[] { c.r, c.g, c.b, c.a }).ToArray()));
            }
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(metadata));
        }

        [Test]
        public void SamePngAtDifferentUiPositionsKeepsOriginalPixelsIncludingPreviewWithoutSprite()
        {
            var expected = new byte[] { 1, 2, 3, 255, 4, 5, 6, 0, 7, 8, 9, 128,
                10, 11, 12, 255, 13, 14, 15, 255, 16, 17, 18, 255 };
            string path = WritePng(3, 2, expected);
            var sprite = AssetDatabase.LoadAssetAtPath<Sprite>(path);
            var atOrigin = Node(path, 1, new PixelRect(0, 0, 3, 2));
            var moved = Node(path, 2, new PixelRect(4, 5, 3, 2));
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path)))
            {
                Assert.That(source.Read(atOrigin, sprite).Rgba, Is.EqualTo(expected));
                Assert.That(source.Read(moved, sprite).Rgba, Is.EqualTo(expected));
                var preview = source.Read(moved, null);
                Assert.That(preview.Width, Is.EqualTo(3));
                Assert.That(preview.Height, Is.EqualTo(2));
                Assert.That(preview.Rgba, Is.EqualTo(expected));
            }
        }

        [Test]
        public void ResolverSpritesFromDifferentPngFilesDoNotSharePixels()
        {
            string first = WritePng(1, 1, new byte[] { 10, 20, 30, 255 });
            string second = WritePng(1, 1, new byte[] { 80, 90, 100, 128 });
            var node = Node(first, 1, new PixelRect(4, 5, 1, 1));
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(first)))
            {
                Assert.That(source.Read(node, AssetDatabase.LoadAssetAtPath<Sprite>(first)).Rgba,
                    Is.EqualTo(new byte[] { 10, 20, 30, 255 }));
                Assert.That(source.Read(node, AssetDatabase.LoadAssetAtPath<Sprite>(second)).Rgba,
                    Is.EqualTo(new byte[] { 80, 90, 100, 128 }));
                Assert.That(source.Read(node, null).Rgba, Is.EqualTo(new byte[] { 10, 20, 30, 255 }));
            }
        }

        [Test]
        public void PngCacheRetainsOnlyLatestFileAndReleasesItOnDispose()
        {
            string first = WritePng(1, 1, new byte[] { 10, 20, 30, 255 });
            string second = WritePng(2, 1, new byte[] { 40, 50, 60, 255, 70, 80, 90, 128 });
            var node = Node(first, 1, new PixelRect(4, 5, 1, 1));
            var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(first));
            try
            {
                Assert.That(source.CachedPngBytes, Is.Zero);
                source.Read(node, AssetDatabase.LoadAssetAtPath<Sprite>(first));
                Assert.That(source.CachedPngBytes, Is.EqualTo(4));
                source.Read(node, AssetDatabase.LoadAssetAtPath<Sprite>(second));
                Assert.That(source.CachedPngBytes, Is.EqualTo(8));
                Assert.That(source.Read(node, null).Rgba, Is.EqualTo(new byte[] { 10, 20, 30, 255 }));
                Assert.That(source.CachedPngBytes, Is.EqualTo(4));
            }
            finally { source.Dispose(); }
            Assert.That(source.CachedPngBytes, Is.Zero);
        }

        [Test]
        public void ScaledImportedSpriteRectMapsBackToOriginalPngWithoutResampling()
        {
            // 左半与右半使用独立固定真值，导入缩小一半后仍须取回右半的原始 32×32 像素。
            var original = new byte[64 * 32 * 4];
            for (int y = 0; y < 32; y++)
            for (int x = 0; x < 64; x++)
            {
                int p = (y * 64 + x) * 4;
                original[p] = x < 32 ? (byte)1 : (byte)41;
                original[p + 1] = x < 32 ? (byte)2 : (byte)42;
                original[p + 2] = x < 32 ? (byte)3 : (byte)43;
                original[p + 3] = 255;
            }
            string path = WritePng(64, 32, original);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.maxTextureSize = 32;
            importer.SaveAndReimport();
            var imported = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            Assert.That(imported.width, Is.EqualTo(32), "测试资产必须实际经过导入缩小。");
            var slice = Sprite.Create(imported, new Rect(imported.width / 2f, 0, imported.width / 2f, imported.height),
                Vector2.zero);
            try
            {
                using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path)))
                {
                    var result = source.Read(Node(path, 1, new PixelRect(4, 5, 1, 2)), slice);
                    Assert.That(result.Width, Is.EqualTo(32));
                    Assert.That(result.Height, Is.EqualTo(32));
                    Assert.That(result.Rgba, Is.EqualTo(Enumerable.Repeat(new byte[] { 41, 42, 43, 255 }, 32 * 32)
                        .SelectMany(pixel => pixel).ToArray()));
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(slice); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReadsStableLayerIdAndPreservesTransparentRgbWithoutChangingOriginal(bool psb)
        {
            var target = new PsdImagePixelSourceFixture.Layer
            {
                Id = 745, Width = 2, Height = 2,
                Rgba = new byte[] { 10, 20, 30, 0, 40, 50, 60, 128, 70, 80, 90, 255, 100, 110, 120, 64 }
            };
            string path = WritePsd(new[] { new PsdImagePixelSourceFixture.Layer { Id = 8 }, target }, psb: psb);
            byte[] original = File.ReadAllBytes(path);
            byte[] metadata = File.ReadAllBytes(path + ".meta");
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path)))
            {
                var result = source.Read(Node(path, 745, new PixelRect(0, 0, 2, 2)), null);
                Assert.That(result.Rgba, Is.EqualTo(new byte[]
                { 70, 80, 90, 255, 100, 110, 120, 64, 10, 20, 30, 0, 40, 50, 60, 128 }));
                Assert.That(source.Diagnostics, Is.Empty);
                Assert.Throws<InvalidOperationException>(() => source.Read(Node(path, 999, new PixelRect(0, 0, 1, 1)), null));
            }
            Assert.That(File.ReadAllBytes(path), Is.EqualTo(original));
            Assert.That(File.ReadAllBytes(path + ".meta"), Is.EqualTo(metadata));
        }

        [Test]
        public void CropsAndPadsToOriginalPlanRectangleWithoutMovingPixels()
        {
            string path = WritePsd(new[] { new PsdImagePixelSourceFixture.Layer
            {
                Id = 21, Left = 2, Top = 1, Width = 2,
                Rgba = new byte[] { 1, 2, 3, 255, 4, 5, 6, 255 }
            } });
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path)))
            {
                var padded = source.Read(Node(path, 21, new PixelRect(1, 0, 4, 3)), null);
                Assert.That(padded.Width, Is.EqualTo(4));
                Assert.That(padded.Height, Is.EqualTo(3));
                var expected = new byte[4 * 3 * 4];
                Array.Copy(new byte[] { 1, 2, 3, 255, 4, 5, 6, 255 }, 0, expected, 20, 8);
                Assert.That(padded.Rgba, Is.EqualTo(expected));
                Assert.That(source.Read(Node(path, 21, new PixelRect(3, 1, 1, 1)), null).Rgba,
                    Is.EqualTo(new byte[] { 4, 5, 6, 255 }));
            }
        }

        [Test]
        public void AppliesRasterMaskAndOpacityOnlyOnce()
        {
            string path = WritePsd(new[] { new PsdImagePixelSourceFixture.Layer
            {
                Id = 31, Left = 2, Top = 1, Width = 2, Opacity = 128,
                Rgba = new byte[] { 7, 8, 9, 128, 10, 11, 12, 255 },
                Mask = new byte[] { 128 }, MaskLeft = 2, MaskTop = 1, MaskDefault = 0
            } });
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path)))
                Assert.That(source.Read(Node(path, 31, new PixelRect(2, 1, 2, 1)), null).Rgba,
                    Is.EqualTo(new byte[] { 7, 8, 9, 32, 10, 11, 12, 0 }));
        }

        [TestCase(0, 2, 1, 64)]
        [TestCase(1, 0, 0, 64)]
        [TestCase(2, 2, 1, 255)]
        [TestCase(4, 2, 1, 191)]
        public void SupportsBasicRasterMaskPositionDisableAndInversion(int flags, int left, int top, int expectedAlpha)
        {
            string path = WritePsd(new[] { new PsdImagePixelSourceFixture.Layer
            {
                Id = 32, Left = 2, Top = 1, Mask = new byte[] { 64 },
                MaskLeft = left, MaskTop = top, MaskFlags = (byte)flags
            } });
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path)))
                Assert.That(source.Read(Node(path, 32, new PixelRect(2, 1, 1, 1)), null).Rgba,
                    Is.EqualTo(new byte[] { 11, 22, 33, (byte)expectedAlpha }));
        }

        [Test]
        public void IncludesAncestorRasterMaskWithoutApplyingItTwiceForMergedGroup()
        {
            string path = WritePsd(new[]
            {
                new PsdImagePixelSourceFixture.Layer { Id = 1, Divider = 3 },
                new PsdImagePixelSourceFixture.Layer { Id = 33, Left = 2, Top = 1 },
                new PsdImagePixelSourceFixture.Layer
                { Id = 34, Divider = 1, Mask = new byte[] { 64 }, MaskLeft = 2, MaskTop = 1 }
            });
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path)))
            {
                var rect = new PixelRect(2, 1, 1, 1);
                Assert.That(source.Read(Node(path, 33, rect), null).Rgba, Is.EqualTo(new byte[] { 11, 22, 33, 64 }));
                Assert.That(source.Read(Node(path, 34, rect), null).Rgba, Is.EqualTo(new byte[] { 11, 22, 33, 64 }));
            }
        }

        [Test]
        public void AppliesFillAndLayerOpacityOnceWithoutChangingRgb()
        {
            string path = WritePsd(new[] { new PsdImagePixelSourceFixture.Layer
                { Id = 35, Opacity = 128, ExtraTag = "iOpa", ExtraData = new byte[] { 128 } } });
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path)))
                Assert.That(source.Read(Node(path, 35, new PixelRect(0, 0, 1, 1)), null).Rgba,
                    Is.EqualTo(new byte[] { 11, 22, 33, 64 }));
        }

        [TestCase("lfx2")]
        [TestCase("lrFX")]
        [TestCase("vmsk")]
        [TestCase("curv")]
        [TestCase("FXid")]
        public void StrictModeRejectsUnverifiedRenderingAndExplicitOverrideReportsIt(string tag)
        {
            string path = WritePsd(new[] { new PsdImagePixelSourceFixture.Layer { Id = 42, ExtraTag = tag } });
            var node = Node(path, 42, new PixelRect(0, 0, 1, 1));
            using (var strict = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path)))
            {
                var error = Assert.Throws<InvalidOperationException>(() => strict.Read(node, null));
                Assert.That(error.Message, Does.Contain("42"));
            }
            using (var allowed = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path), true))
            {
                Assert.That(allowed.Read(node, null).Rgba, Is.EqualTo(new byte[] { 11, 22, 33, 255 }));
                Assert.That(allowed.Diagnostics.Any(d => d.Contains("42")), Is.True);
                int count = allowed.Diagnostics.Count;
                allowed.Read(node, null);
                Assert.That(allowed.Diagnostics.Count, Is.EqualTo(count));
            }
        }

        [Test]
        public void StrictModeChecksAncestorEffectsAndAdjustmentDependencies()
        {
            string path = WritePsd(new[]
            {
                new PsdImagePixelSourceFixture.Layer { Id = 1, Divider = 3 },
                new PsdImagePixelSourceFixture.Layer { Id = 52 },
                new PsdImagePixelSourceFixture.Layer { Id = 53, ExtraTag = "curv" },
                new PsdImagePixelSourceFixture.Layer { Id = 54, Divider = 1, ExtraTag = "lfx2" }
            });
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path)))
            {
                var error = Assert.Throws<InvalidOperationException>(() =>
                    source.Read(Node(path, 52, new PixelRect(0, 0, 1, 1)), null));
                Assert.That(error.Message, Does.Contain("53"));
                Assert.That(error.Message, Does.Contain("54"));
            }
        }

        [TestCase("mul ", false)]
        [TestCase("norm", true)]
        public void StrictModeRejectsBlendAndClippingDependencies(string blend, bool clipped)
        {
            string path = WritePsd(new[] { new PsdImagePixelSourceFixture.Layer
                { Id = 61, Blend = blend, Clipped = clipped } });
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path)))
            {
                var error = Assert.Throws<InvalidOperationException>(() =>
                    source.Read(Node(path, 61, new PixelRect(0, 0, 1, 1)), null));
                Assert.That(error.Message, Does.Contain("61"));
            }
        }

        [Test]
        public void MergedNormalGroupAppliesGroupOpacityAfterCompositing()
        {
            string path = WritePsd(new[]
            {
                new PsdImagePixelSourceFixture.Layer { Id = 1, Divider = 3 },
                new PsdImagePixelSourceFixture.Layer { Id = 71, Rgba = new byte[] { 255, 0, 0, 255 } },
                new PsdImagePixelSourceFixture.Layer { Id = 72, Rgba = new byte[] { 0, 0, 255, 128 } },
                new PsdImagePixelSourceFixture.Layer { Id = 73, Divider = 1, Opacity = 128 }
            });
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path)))
                Assert.That(source.Read(Node(path, 73, new PixelRect(0, 0, 1, 1)), null).Rgba,
                    Is.EqualTo(new byte[] { 127, 0, 128, 128 }));
        }

        [Test]
        public void AncestorMaskWithMultipleContributorsRequiresMergedGroupOrExplicitReview()
        {
            string path = WritePsd(new[]
            {
                new PsdImagePixelSourceFixture.Layer { Id = 1, Divider = 3 },
                new PsdImagePixelSourceFixture.Layer { Id = 74 },
                new PsdImagePixelSourceFixture.Layer { Id = 75 },
                new PsdImagePixelSourceFixture.Layer { Id = 76, Divider = 1, Mask = new byte[] { 64 } }
            });
            var rect = new PixelRect(0, 0, 1, 1);
            using (var strict = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path)))
            {
                Assert.That(Assert.Throws<InvalidOperationException>(() => strict.Read(Node(path, 74, rect), null)).Message,
                    Does.Contain("76"));
                Assert.That(strict.Read(Node(path, 76, rect), null).Rgba, Is.EqualTo(new byte[] { 11, 22, 33, 64 }));
            }
            using (var allowed = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path), true))
            {
                Assert.That(allowed.Read(Node(path, 74, rect), null).Rgba, Is.EqualTo(new byte[] { 11, 22, 33, 64 }));
                Assert.That(allowed.Diagnostics.Any(d => d.Contains("76")), Is.True);
            }
        }

        [Test]
        public void NeverTreatsSixteenBitChannelsAsEightBitEvenWithOverride()
        {
            string path = WritePsd(new[] { new PsdImagePixelSourceFixture.Layer { Id = 81 } }, depth: 16);
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path), true))
            {
                var error = Assert.Throws<InvalidOperationException>(() =>
                    source.Read(Node(path, 81, new PixelRect(0, 0, 1, 1)), null));
                Assert.That(error.Message, Does.Contain("16"));
            }
        }

        [TestCase(1)]
        [TestCase(9)]
        public void UnverifiedOverrideDoesNotEnableUnsupportedColorModes(int colorMode)
        {
            string path = WritePsd(new[] { new PsdImagePixelSourceFixture.Layer { Id = 83 } }, colorMode: colorMode);
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path), true))
                Assert.Throws<InvalidOperationException>(() => source.Read(Node(path, 83, new PixelRect(0, 0, 1, 1)), null));
        }

        [Test]
        public void UnverifiedEmbeddedIccRequiresExplicitReview()
        {
            string path = WritePsd(new[] { new PsdImagePixelSourceFixture.Layer { Id = 82 } }, icc: true);
            var node = Node(path, 82, new PixelRect(0, 0, 1, 1));
            using (var strict = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path)))
                Assert.That(Assert.Throws<InvalidOperationException>(() => strict.Read(node, null)).Message, Does.Contain("ICC"));
            using (var allowed = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path), true))
            {
                Assert.That(allowed.Read(node, null).Rgba, Is.EqualTo(new byte[] { 11, 22, 33, 255 }));
                Assert.That(allowed.Diagnostics.Any(d => d.Contains("ICC")), Is.True);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void VerifiedSrgbIccCanDecodeStrictlyWithoutChangingRgbOrAlpha(bool legacy)
        {
            byte[] rgba = { 11, 22, 33, 127 };
            string path = WritePsd(new[] { new PsdImagePixelSourceFixture.Layer { Id = 95, Rgba = rgba } },
                iccProfile: PsdIccProfileFixture.Build(legacy));
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path)))
            {
                Assert.That(source.Read(Node(path, 95, new PixelRect(0, 0, 1, 1)), null).Rgba, Is.EqualTo(rgba));
                Assert.That(source.Diagnostics.Any(message => message.Contains("sRGB")), Is.True);
                Assert.That(source.Diagnostics.Any(message => message.Contains("显式允许")), Is.False);
            }
        }

        [Test]
        public void VerifiedSrgbDoesNotBypassUnverifiedLayerEffects()
        {
            string path = WritePsd(new[] { new PsdImagePixelSourceFixture.Layer { Id = 96, ExtraTag = "lfx2" } },
                iccProfile: PsdIccProfileFixture.Build());
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path)))
            {
                var error = Assert.Throws<InvalidOperationException>(() =>
                    source.Read(Node(path, 96, new PixelRect(0, 0, 1, 1)), null));
                Assert.That(error.Message, Does.Contain("图层样式"));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SolidShapeDoesNotBlockLowerPixelsAndPrefabDoesNotNeedSpriteOrPng(bool rounded)
        {
            string path = WritePsd(new[]
            {
                new PsdImagePixelSourceFixture.Layer { Id = 10 },
                PsdImagePixelSourceFixture.SolidRectangle(11, rounded)
            });
            string guid = AssetDatabase.AssetPathToGUID(path);
            var node = new PsdNode(11, null, "测试填充", false, true, true, false, "shape", new PixelRect(0, 0, 8, 8), 0);
            var plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(guid, 8, 8, new[] { node }), new PsdVisibilityState());
            using (var source = new PsdImagePixelSource(guid))
                Assert.That(source.Read(Node(path, 10, new PixelRect(0, 0, 1, 1)), null).Rgba,
                    Is.EqualTo(new byte[] { 11, 22, 33, 255 }));

            var options = new PsdImageExportOptions { ImageRoot = _root + "/Images", CommonRoot = _root + "/Images/Common" };
            if (rounded)
            {
                var exception = Assert.Throws<InvalidOperationException>(() =>
                    PsdPrefabExporter.Export(plan, _root + "/Shape.prefab", _ => null, options));
                Assert.That(exception.Message, Does.Contain("Rounded").And.Contain("简化为直角"));
                Assert.That(File.Exists(_root + "/Shape.prefab"), Is.False);
                options.SolidFillPolicy = PsdSolidFillPolicy.SimplifyRoundedRectangles;
            }
            var result = PsdPrefabExporter.Export(plan, _root + "/Shape.prefab", _ => null, options);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(result.AssetPath);
            var image = prefab.GetComponentsInChildren<UnityEngine.UI.Image>(true).Single();
            Assert.That(image.sprite, Is.Null);
            Assert.That((Color32)image.color, Is.EqualTo(new Color32(32, 128, 224, 128)));
            Assert.That(image.rectTransform.sizeDelta, Is.EqualTo(new Vector2(6, 5)));
            Assert.That(image.rectTransform.anchoredPosition, Is.EqualTo(new Vector2(0, 0.5f)));
            Assert.That(Directory.Exists(options.ImageRoot), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void UnsupportedFillStaysLocalAndDoesNotSimplify(bool disabledMask)
        {
            var fill = PsdImagePixelSourceFixture.SolidRectangle(12);
            if (disabledMask) fill.Tags.Single(tag => tag.Key == "vmsk").Data[7] = 4;
            else fill.ExtraTag = "GdFl";
            string path = WritePsd(new[] { new PsdImagePixelSourceFixture.Layer { Id = 10 }, fill });
            using var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path));
            Assert.That(source.Read(Node(path, 10, new PixelRect(0, 0, 1, 1)), null).Rgba,
                Is.EqualTo(new byte[] { 11, 22, 33, 255 }));
            var issues = source.Inspect(Node(path, 12, new PixelRect(0, 0, 8, 8)),
                PsdSolidFillPolicy.SimplifyRoundedRectangles, out var native);
            Assert.That(native.HasValue, Is.False);
            Assert.That(issues.Select(issue => issue.LayerId), Is.EqualTo(new[] { 12 }));
            Assert.That(issues.Any(issue => issue.CanSimplifyRoundCorners), Is.False);
        }

        [Test]
        public void RejectsOversizedPngHeaderBeforeImageDecodeEvenForSmallUiRectangle()
        {
            // 故意只提供图片头：应在检查 IHDR 时拒绝，而不是交给纹理解码器分配巨幅图片。
            byte[] header = { 137,80,78,71,13,10,26,10, 0,0,0,13, 73,72,68,82,
                0,0,32,0, 0,0,16,0, 8,6,0,0,0, 0,0,0,0 };
            string path = WriteRawSource(header);
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path), true))
                Assert.That(Assert.Throws<InvalidOperationException>(() =>
                    source.Read(Node(path, 92, new PixelRect(0, 0, 1, 1)), null)).Message, Does.Contain("64 MiB"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RejectsOversizedActualPsdLayerOrMaskBeforeDecompression(bool oversizedMask)
        {
            var layer = new PsdImagePixelSourceFixture.Layer { Id = 93, Mask = oversizedMask ? new byte[] { 255 } : null };
            byte[] bytes = PsdImagePixelSourceFixture.Build(new[] { layer });
            // 最小 PSD 的首图层矩形起于 44；含五个通道时，其蒙版矩形起于 112。
            // 仅扩大声明尺寸，保留极小的负载，证明拒绝发生在任何补零分配或通道解压之前。
            int bottomOffset = oversizedMask ? 120 : 52;
            int rightOffset = oversizedMask ? 124 : 56;
            bytes[bottomOffset] = 0; bytes[bottomOffset + 1] = 0;
            bytes[bottomOffset + 2] = 16; bytes[bottomOffset + 3] = 0;
            bytes[rightOffset] = 0; bytes[rightOffset + 1] = 0;
            bytes[rightOffset + 2] = 32; bytes[rightOffset + 3] = 0;
            string path = WriteRawSource(bytes);
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path), true))
                Assert.That(Assert.Throws<InvalidOperationException>(() =>
                    source.Read(Node(path, 93, new PixelRect(0, 0, 1, 1)), null)).Message, Does.Contain("64 MiB"));
        }

        [Test]
        public void RejectsOversizedPsdOutputBeforeAllocatingPadding()
        {
            string path = WritePsd(new[] { new PsdImagePixelSourceFixture.Layer { Id = 94 } });
            using (var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path), true))
                Assert.That(Assert.Throws<InvalidOperationException>(() =>
                    source.Read(Node(path, 94, new PixelRect(0, 0, 8192, 4096)), null)).Message, Does.Contain("64 MiB"));
        }

        [Test]
        public void DisposedSourceCannotDecodeAgain()
        {
            string path = WritePsd(new[] { new PsdImagePixelSourceFixture.Layer { Id = 91 } });
            var source = new PsdImagePixelSource(AssetDatabase.AssetPathToGUID(path));
            var node = Node(path, 91, new PixelRect(0, 0, 1, 1));
            source.Read(node, null);
            source.Dispose();
            source.Dispose();
            Assert.Throws<ObjectDisposedException>(() => source.Read(node, null));
        }

        private string WriteRawSource(byte[] bytes)
        {
            string path = _root + "/" + Guid.NewGuid().ToString("N") + ".bytes";
            File.WriteAllBytes(path, bytes);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            return path;
        }

        private string WritePng(int width, int height, byte[] rgba)
        {
            string path = _root + "/" + Guid.NewGuid().ToString("N") + ".png";
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, false);
            try { texture.LoadRawTextureData(rgba); texture.Apply(); File.WriteAllBytes(path, texture.EncodeToPNG()); }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.isReadable = false;
            importer.textureCompression = TextureImporterCompression.Compressed;
            importer.SaveAndReimport();
            return path;
        }

        private string WritePsd(PsdImagePixelSourceFixture.Layer[] layers, int depth = 8, bool psb = false, bool icc = false,
            int colorMode = 3, byte[] iccProfile = null)
        {
            // 用二进制资产承载真实 PSD/PSB 字节，避免测试触发旧 PSD 导入器的预览烘焙。
            string path = _root + "/" + Guid.NewGuid().ToString("N") + ".bytes";
            File.WriteAllBytes(path, PsdImagePixelSourceFixture.Build(layers, depth, psb, icc, colorMode, iccProfile));
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            return path;
        }

        private static PsdPrefabNode Node(string path, int id, PixelRect bounds)
        {
            var snapshot = new PsdDocumentSnapshot(AssetDatabase.AssetPathToGUID(path), 8, 8,
                new[] { new PsdNode(id, null, "Icon", false, true, true, false, "one", bounds, 0) });
            return PsdPrefabPlanner.Build(snapshot, new PsdVisibilityState()).Nodes.Single();
        }
    }
}
