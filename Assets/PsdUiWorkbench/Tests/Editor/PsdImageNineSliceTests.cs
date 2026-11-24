using System;
using NUnit.Framework;
using PsdUiWorkbench.Core;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageNineSliceTests
    {
        [Test]
        public void SolidImageKeepsTwoStretchTexelsAndOneGuardOnEachSide()
        {
            var source = Pixels(12, 10, (x, y) => new byte[] { 12, 34, 56, 78 });
            var result = Automatic(source);
            Assert.That(result.IsSliced, Is.True);
            Assert.That(result.Pixels.Width, Is.EqualTo(4));
            Assert.That(result.Pixels.Height, Is.EqualTo(4));
            Assert.That(result.Border, Is.EqualTo(new PsdImageBorder(1, 1, 1, 1)));
            AssertRestored(source, result);
        }

        [Test]
        public void AsymmetricFramePreservesCornersAndExactOriginalLayout()
        {
            var source = Pixels(17, 15, (x, y) =>
            {
                int column = x < 2 ? x : x >= 14 ? x - 11 : 2;
                int row = y < 1 ? y : y >= 13 ? y - 11 : 1;
                return new byte[] { (byte)(column * 31), (byte)(row * 47), (byte)(column * 13 + row * 7), 255 };
            });
            var result = Automatic(source);
            Assert.That(result.IsSliced, Is.True);
            Assert.That(result.Border, Is.EqualTo(new PsdImageBorder(3, 2, 4, 3)));
            Assert.That(result.Pixels.Width, Is.EqualTo(9));
            Assert.That(result.Pixels.Height, Is.EqualTo(7));
            AssertRestored(source, result);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void RepeatingBandCanCompressOnlyOneAxis(bool horizontal)
        {
            var source = Pixels(12, 12, (x, y) => new byte[] { (byte)(horizontal ? y * 19 : x * 19), 25, 66, 255 });
            var result = Automatic(source);
            Assert.That(result.Pixels.Width, Is.EqualTo(horizontal ? 4 : 12));
            Assert.That(result.Pixels.Height, Is.EqualTo(horizontal ? 12 : 4));
            Assert.That(result.Border, Is.EqualTo(horizontal ? new PsdImageBorder(1, 0, 1, 0) : new PsdImageBorder(0, 1, 0, 1)));
            AssertRestored(source, result);
        }

        [Test]
        public void OnePixelWideSourceCanStillCompressVertically()
        {
            var source = Pixels(1, 10, (x, y) => new byte[] { 4, 5, 6, 255 });
            var result = Automatic(source);
            Assert.That(result.Pixels.Width, Is.EqualTo(1));
            Assert.That(result.Pixels.Height, Is.EqualTo(4));
            AssertRestored(source, result);
        }

        [Test]
        public void ComplexGradientIsNeverApproximated()
        {
            var source = Pixels(20, 18, (x, y) => new byte[] { (byte)(x * 9), (byte)(y * 11), (byte)(x + y), 255 });
            AssertSimpleUnchanged(source, Automatic(source));
        }

        [Test]
        public void TransparentRgbDifferencesAreNotDiscardedByDetection()
        {
            var source = Pixels(12, 12, (x, y) => new byte[] { (byte)x, (byte)y, 0, 0 });
            AssertSimpleUnchanged(source, Automatic(source));
        }

        [Test]
        public void ShortRunCannotRemoveBilinearGuardsToClaimSavings()
        {
            var source = Pixels(4, 4, (x, y) => new byte[] { 10, 10, 10, 255 });
            AssertSimpleUnchanged(source, Automatic(source));
        }

        [Test]
        public void InternalRepeatedBandPreservesBothUnequalSidesAndBilinearEdges()
        {
            var source = Pixels(15, 7, (x, y) => new byte[]
                { (byte)(x < 3 ? x * 29 : x < 11 ? 100 : 110 + x), (byte)(y * 23), 45, 255 });
            var result = Automatic(source);
            Assert.That(result.Border, Is.EqualTo(new PsdImageBorder(4, 0, 5, 0)));
            Assert.That(result.Pixels.Width, Is.EqualTo(11));
            Assert.That(result.Pixels.Height, Is.EqualTo(7));
            AssertRestored(source, result);
        }

        [Test]
        public void ALocallyRepeatedRegionIsNotEnoughToRemoveWholeColumns()
        {
            var source = Pixels(13, 11, (x, y) => new byte[]
                { (byte)(y == 5 ? x : 50), (byte)y, (byte)(x == 6 ? y : 60), 255 });
            AssertSimpleUnchanged(source, Automatic(source));
        }

        [Test]
        public void ManualBorderRetainsAllPixelsAndAsymmetricLayoutDimensions()
        {
            var source = Pixels(13, 11, (x, y) => new byte[] { (byte)x, (byte)y, 99, 255 });
            var border = new PsdImageBorder(2, 1, 4, 3);
            var result = PsdImageNineSliceProcessor.Process(source, PsdImageNineSliceMode.Manual, false, border);
            Assert.That(result.IsSliced, Is.True);
            Assert.That(result.Border, Is.EqualTo(border));
            Assert.That(result.Pixels.Width, Is.EqualTo(13));
            Assert.That(result.Pixels.Height, Is.EqualTo(11));
            Assert.That(result.Pixels.Rgba, Is.EqualTo(source.Rgba));
            AssertRestored(source, result);
        }

        [Test]
        public void ManualBordersMustLeaveAPositiveCenterAndCannotOverflow()
        {
            var source = Pixels(8, 7, (x, y) => new byte[] { 1, 2, 3, 255 });
            Assert.Throws<ArgumentException>(() => PsdImageNineSliceProcessor.Process(source,
                PsdImageNineSliceMode.Manual, true, new PsdImageBorder(5, 0, 3, 0)));
            Assert.Throws<ArgumentException>(() => PsdImageNineSliceProcessor.Process(source,
                PsdImageNineSliceMode.Manual, true, new PsdImageBorder(0, 4, 0, 3)));
            Assert.Throws<ArgumentException>(() => PsdImageNineSliceProcessor.Process(source,
                PsdImageNineSliceMode.Manual, true, new PsdImageBorder(int.MaxValue, 0, int.MaxValue, 0)));
            Assert.Throws<ArgumentOutOfRangeException>(() => new PsdImageBorder(-1, 0, 0, 0));
        }

        [Test]
        public void ZeroManualBorderAndDisabledOrUninheritedAutomaticRemainSimple()
        {
            var source = Pixels(12, 12, (x, y) => new byte[] { 1, 2, 3, 255 });
            AssertSimpleUnchanged(source, PsdImageNineSliceProcessor.Process(source, PsdImageNineSliceMode.Manual, true));
            AssertSimpleUnchanged(source, PsdImageNineSliceProcessor.Process(source, PsdImageNineSliceMode.Disabled, true));
            AssertSimpleUnchanged(source, PsdImageNineSliceProcessor.Process(source, PsdImageNineSliceMode.Inherit, false));
            Assert.That(PsdImageNineSliceProcessor.Process(source, PsdImageNineSliceMode.Inherit, true).IsSliced, Is.True);
            Assert.That(PsdImageNineSliceProcessor.Process(source, PsdImageNineSliceMode.Automatic, false).IsSliced, Is.True);
        }

        [Test]
        public void RestoreRejectsAnImpossibleLayoutInsteadOfDroppingBorders()
        {
            var source = Pixels(12, 10, (x, y) => new byte[] { 1, 2, 3, 255 });
            Assert.Throws<ArgumentException>(() => PsdImageNineSliceProcessor.Restore(Automatic(source), 2, 10));
            Assert.Throws<ArgumentNullException>(() => PsdImageNineSliceProcessor.Process(null, PsdImageNineSliceMode.Automatic, true));
        }

        [Test]
        public void ARepeatedBandAtTheEdgeStillKeepsItsSamplingGuards()
        {
            var source = Pixels(11, 3, (x, y) => new byte[]
                { (byte)(x < 8 ? 40 : x * 13), (byte)(y * 31), 90, 255 });
            var result = Automatic(source);
            Assert.That(result.Border, Is.EqualTo(new PsdImageBorder(1, 0, 4, 0)));
            Assert.That(result.Pixels.Width, Is.EqualTo(7));
            AssertRestored(source, result);
        }

        [Test]
        public void RetainedGuardsKeepTheExpandedBandConstantNextToUnequalBorders()
        {
            var source = Pixels(10, 1, (x, y) => new byte[]
                { (byte)(x == 0 ? 0 : x == 9 ? 240 : 120), 0, 0, 255 });
            var result = Automatic(source);
            Assert.That(result.Border, Is.EqualTo(new PsdImageBorder(2, 0, 2, 0)));
            var expanded = PsdImageNineSliceProcessor.Restore(result, 20, 1);
            for (int x = 0; x < 20; x++)
                Assert.That(expanded.Rgba[x * 4], Is.EqualTo(x == 0 ? 0 : x == 19 ? 240 : 120));
            AssertRestored(source, result);
        }

        [Test]
        public void SeparateRepeatedBandsCannotBeJoinedAcrossADifferentPixel()
        {
            var source = Pixels(9, 5, (x, y) => new byte[]
                { (byte)(x == 4 ? 200 : 10), (byte)(y * 29), 20, 255 });
            AssertSimpleUnchanged(source, Automatic(source));
        }

        [Test]
        public void AutomaticCompressionPreservesTransparentRgbAndDoesNotMutateTheSource()
        {
            var source = Pixels(13, 9, (x, y) => new byte[]
                { (byte)(x < 2 ? x : x < 11 ? 30 : x), (byte)(y * 17), 77, 0 });
            var original = (byte[])source.Rgba.Clone();
            var result = Automatic(source);
            Assert.That(result.IsSliced, Is.True);
            Assert.That(result.Pixels.Width, Is.LessThan(source.Width));
            Assert.That(source.Rgba, Is.EqualTo(original));
            AssertRestored(source, result);
        }

        [Test]
        public void ManualBorderNeverCompressesANonuniformCenter()
        {
            var source = Pixels(16, 12, (x, y) => new byte[]
                { (byte)(x * 11 + y), (byte)(x + y * 17), (byte)((x ^ y) * 9), 128 });
            var result = PsdImageNineSliceProcessor.Process(source, PsdImageNineSliceMode.Manual,
                true, new PsdImageBorder(1, 2, 3, 4));
            Assert.That(result.IsSliced, Is.True);
            Assert.That(result.Pixels.Rgba, Is.EqualTo(source.Rgba));
            Assert.That(result.ExportedPixelCount, Is.EqualTo(result.OriginalPixelCount));
            AssertRestored(source, result);
        }

        [Test]
        public void RestoreUsesBilinearSamplingRatherThanNearestNeighborForManualCenters()
        {
            var source = Pixels(4, 1, (x, y) => new byte[] { (byte)(x * 60), 0, 0, 255 });
            var result = PsdImageNineSliceProcessor.Process(source, PsdImageNineSliceMode.Manual,
                false, new PsdImageBorder(1, 0, 1, 0));
            var restored = PsdImageNineSliceProcessor.Restore(result, 6, 1);
            Assert.That(restored.Rgba, Is.EqualTo(new byte[]
            {
                0, 0, 0, 255, 45, 0, 0, 255, 75, 0, 0, 255,
                105, 0, 0, 255, 135, 0, 0, 255, 180, 0, 0, 255
            }));
        }

        [Test]
        public void InvalidModesAndRestoreDimensionsProduceVisibleErrors()
        {
            var source = Pixels(8, 7, (x, y) => new byte[] { 1, 2, 3, 255 });
            Assert.Throws<ArgumentOutOfRangeException>(() => PsdImageNineSliceProcessor.Process(
                source, (PsdImageNineSliceMode)99, true));
            Assert.Throws<ArgumentNullException>(() => PsdImageNineSliceProcessor.Restore(null, 8, 7));
            Assert.Throws<ArgumentOutOfRangeException>(() => PsdImageNineSliceProcessor.Restore(Automatic(source), 0, 7));
            Assert.Throws<ArgumentOutOfRangeException>(() => PsdImageNineSliceProcessor.Restore(Automatic(source), 8, 16385));
            var invalid = new PsdImageNineSliceResult(source, new PsdImageBorder(4, 0, 4, 0),
                true, "", 56);
            Assert.Throws<ArgumentException>(() => PsdImageNineSliceProcessor.Restore(invalid, 8, 7));
            var simple = PsdImageNineSliceProcessor.Process(source, PsdImageNineSliceMode.Disabled, true);
            Assert.Throws<ArgumentException>(() => PsdImageNineSliceProcessor.Restore(simple, 9, 7));
        }

        [TestCase(32, 14)]
        [TestCase(15, 38)]
        [TestCase(33, 37)]
        [TestCase(11, 10)]
        public void ReuseInfersStretchableAxesAndPreservesAsymmetricFrame(int targetWidth, int targetHeight)
        {
            // 用独立的坐标规则生成两幅图，不能以被测还原器同时生成预期。
            byte[] Pixel(int x, int y, int width, int height)
            {
                int edgeX = x < 3 ? x : x >= width - 2 ? 5 - (width - x) : 2;
                int edgeY = y < 2 ? y : y >= height - 3 ? 6 - (height - y) : 1;
                return new[] { (byte)(edgeX * 29 + 20), (byte)(edgeY * 21 + 50), (byte)(edgeX * 12 + edgeY * 8), (byte)255 };
            }
            var source = Pixels(15, 14, (x, y) => Pixel(x, y, 15, 14));
            var target = Pixels(targetWidth, targetHeight, (x, y) => Pixel(x, y, targetWidth, targetHeight));
            Assert.That(PsdImageNineSliceReuseMatcher.TryMatch(source, target, default, 0.04f, 8,
                out var border, out var similarity), Is.True);
            Assert.That(similarity.SuggestReuse, Is.True);
            var replacement = PsdImageNineSliceProcessor.Restore(new PsdImageNineSliceResult(source, border, true, "",
                source.Width * source.Height), targetWidth, targetHeight);
            Assert.That(replacement.Rgba, Is.EqualTo(target.Rgba));
        }

        [Test]
        public void ReuseRejectsAChangedCornerEvenWhenTheOverallShapeAndMostPixelsAgree()
        {
            var source = Pixels(16, 14, (x, y) => new byte[] { 125, 32, 42, 255 });
            var target = Pixels(35, 21, (x, y) => x < 3 && y < 3
                ? new byte[] { 5, 230, 230, 255 } : new byte[] { 125, 32, 42, 255 });
            Assert.That(PsdImageNineSliceReuseMatcher.TryMatch(source, target, new PsdImageBorder(3, 3, 3, 3),
                0.04f, 8, out _, out _), Is.False);
        }

        private static PsdImageNineSliceResult Automatic(PsdImagePixels source)
        {
            return PsdImageNineSliceProcessor.Process(source, PsdImageNineSliceMode.Automatic, true);
        }

        private static void AssertSimpleUnchanged(PsdImagePixels source, PsdImageNineSliceResult result)
        {
            Assert.That(result.IsSliced, Is.False);
            Assert.That(result.Border.IsZero, Is.True);
            Assert.That(result.Pixels.Width, Is.EqualTo(source.Width));
            Assert.That(result.Pixels.Height, Is.EqualTo(source.Height));
            Assert.That(result.Pixels.Rgba, Is.EqualTo(source.Rgba));
        }

        private static void AssertRestored(PsdImagePixels source, PsdImageNineSliceResult result)
        {
            var restored = PsdImageNineSliceProcessor.Restore(result, source.Width, source.Height);
            Assert.That(restored.Rgba, Is.EqualTo(source.Rgba));
            Assert.That(result.OriginalPixelCount, Is.EqualTo((long)source.Width * source.Height));
        }

        private static PsdImagePixels Pixels(int width, int height, Func<int, int, byte[]> pixel)
        {
            var rgba = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                Array.Copy(pixel(x, y), 0, rgba, (y * width + x) * 4, 4);
            return new PsdImagePixels(width, height, rgba);
        }
    }
}
