using System;
using NUnit.Framework;
using PsdUiWorkbench.Core;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageSimilarityEvaluatorTests
    {
        [TestCase(0.04f, true)]
        [TestCase(0.04001f, false)]
        public void NormalizedMaeRemainsTheCandidateThresholdForUniformDifferences(float delta, bool expected)
        {
            var a = new float[256];
            var b = new float[256];
            for (int i = 0; i < b.Length; i++) b[i] = delta;
            var result = PsdImageSimilarityEvaluator.EvaluateFingerprints(a, b);
            Assert.That(result.IsCandidate, Is.EqualTo(expected));
            Assert.That(result.SuggestReuse, Is.EqualTo(expected));
            Assert.That(result.PerceptualMeanAbsoluteError, Is.EqualTo(delta).Within(0.000001));
        }

        [Test]
        public void TransparentBordersAndHiddenRgbDoNotChangeTheFingerprintOrOutputPixels()
        {
            var padded = new byte[] { 255, 10, 99, 0, 80, 120, 160, 128, 1, 255, 1, 0 };
            var pixels = new PsdImagePixels(3, 1, padded);
            var first = PsdImageSimilarityEvaluator.ComputePerceptualFingerprint(pixels);
            var second = PsdImageSimilarityEvaluator.ComputePerceptualFingerprint(new PsdImagePixels(1, 1,
                new byte[] { 80, 120, 160, 128 }));
            Assert.That(first, Is.EqualTo(second));
            Assert.That(pixels.Rgba, Is.EqualTo(padded));
            Assert.That(pixels.Width, Is.EqualTo(3));
        }

        [Test]
        public void BilinearSamplingInterpolatesPremultipliedChannelsNotHiddenRgb()
        {
            var pixels = new PsdImagePixels(3, 1, new byte[]
            {
                255, 0, 0, 255, 0, 255, 0, 0, 0, 0, 255, 255
            });
            var fingerprint = PsdImageSimilarityEvaluator.ComputePerceptualFingerprint(pixels, 2);
            Assert.That(fingerprint[0], Is.EqualTo(0.75f).Within(0.000001));
            Assert.That(fingerprint[1], Is.Zero);
            Assert.That(fingerprint[3], Is.EqualTo(0.75f).Within(0.000001));
            Assert.That(fingerprint[6], Is.EqualTo(0.75f).Within(0.000001));
        }

        [Test]
        public void SmallAlphaAndWidespreadRgbDifferencesStillRecommendReuse()
        {
            var result = PsdImageSimilarityEvaluator.Evaluate(
                Image(1, 1, new byte[] { 100, 100, 100, 255 }),
                Image(1, 1, new byte[] { 104, 104, 104, 253 }));
            Assert.That(result.SuggestReuse, Is.True);
            Assert.That(result.PerceptualMeanAbsoluteError, Is.LessThan(0.04));
        }

        [Test]
        public void IdenticalPixelsAreAnOrdinaryMaeMatch()
        {
            var image = Image(1, 1, new byte[] { 10, 20, 30, 255 });
            var result = PsdImageSimilarityEvaluator.Evaluate(image, image);
            Assert.That(result.PerceptualMeanAbsoluteError, Is.Zero);
            Assert.That(result.SuggestReuse, Is.True);
            Assert.That(result.Summary, Does.Contain("人工确认"));
        }

        [Test]
        public void FullyTransparentImagesIgnoreAllHiddenColor()
        {
            var result = PsdImageSimilarityEvaluator.Evaluate(Image(1, 1, new byte[4]),
                Image(1, 1, new byte[] { 255, 128, 64, 0 }));
            Assert.That(result.PerceptualMeanAbsoluteError, Is.Zero);
            Assert.That(result.SuggestReuse, Is.True);
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void ProcessedGeometryMustMatchBeforeComparingFingerprints(int mismatch)
        {
            var first = Image(2, 2, new byte[16]);
            var second = mismatch == 0 ? Image(4, 1, new byte[16]) :
                mismatch == 1 ? Image(2, 2, new byte[16], new PsdImageBorder(1, 0, 0, 0)) :
                Image(2, 2, new byte[16], default, true);
            var result = PsdImageSimilarityEvaluator.Evaluate(first, second);
            Assert.That(result.Compatible, Is.False);
            Assert.That(result.IsCandidate, Is.False);
            Assert.That(result.SuggestReuse, Is.False);
        }

        [Test]
        public void InvalidCachedFingerprintsAreRejected()
        {
            Assert.Throws<ArgumentException>(() => PsdImageSimilarityEvaluator.EvaluateFingerprints(new float[4], new float[4]));
            var invalid = new float[256];
            invalid[0] = float.NaN;
            Assert.Throws<ArgumentException>(() => PsdImageSimilarityEvaluator.EvaluateFingerprints(invalid, new float[256]));
        }

        [TestCase(0)]
        [TestCase(33)]
        public void FingerprintSizeIsBoundedBeforeAllocating(int size)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => PsdImageSimilarityEvaluator.ComputePerceptualFingerprint(
                new PsdImagePixels(1, 1, new byte[4]), size));
        }

        [Test]
        public void TheSameFingerprintChangesRecommendationAcrossConfiguredThresholds()
        {
            var first = new float[256];
            var second = new float[256];
            for (int i = 0; i < second.Length; i++) second[i] = 0.05f;
            Assert.That(PsdImageSimilarityEvaluator.EvaluateFingerprints(first, second, 0.049f).SuggestReuse, Is.False);
            Assert.That(PsdImageSimilarityEvaluator.EvaluateFingerprints(first, second, 0.051f).SuggestReuse, Is.True);
            Assert.That(PsdImageSimilarityEvaluator.EvaluateFingerprints(first, second, 0).SuggestReuse, Is.False);
            Assert.That(PsdImageSimilarityEvaluator.EvaluateFingerprints(first, first, 0).SuggestReuse, Is.True);
        }

        [Test]
        public void AStrictSubPercentThresholdRemainsVisibleInTheRecommendation()
        {
            var first = new float[256];
            var second = new float[256];
            for (int i = 0; i < second.Length; i++) second[i] = 0.0004f;
            var result = PsdImageSimilarityEvaluator.EvaluateFingerprints(first, second, 0.0005f);
            Assert.That(result.SuggestReuse, Is.True);
            Assert.That(result.Summary, Does.Contain("0.0005"));
            Assert.That(result.Threshold, Is.EqualTo(0.0005f));
            Assert.That(PsdImageSimilarityEvaluator.EvaluateFingerprints(first, second, 0.0003f).SuggestReuse, Is.False);
        }

        [TestCase(4)]
        [TestCase(16)]
        [TestCase(32)]
        public void ConfiguredFingerprintSizesEvaluateRealPixelsAndReportTheActualPolicy(int size)
        {
            var first = Image(1, 1, new byte[] { 0, 0, 0, 255 });
            var second = Image(1, 1, new byte[] { 20, 20, 20, 255 });
            var strict = PsdImageSimilarityEvaluator.Evaluate(first, second, 0.05f, size);
            var lenient = PsdImageSimilarityEvaluator.Evaluate(first, second, 0.07f, size);
            Assert.That(strict.SuggestReuse, Is.False);
            Assert.That(lenient.SuggestReuse, Is.True);
            Assert.That(lenient.PerceptualMeanAbsoluteError, Is.EqualTo(60d / 1020).Within(0.00001));
            Assert.That(lenient.FingerprintSize, Is.EqualTo(size));
            Assert.That(lenient.Threshold, Is.EqualTo(0.07f));
            Assert.That(lenient.Summary, Does.Contain($"{size}×{size}"));
            Assert.That(lenient.Summary, Does.Contain("0.07"));
            var fingerprint = PsdImageSimilarityEvaluator.ComputePerceptualFingerprint(first.Pixels, size);
            Assert.That(PsdImageSimilarityEvaluator.EvaluateFingerprints(fingerprint, fingerprint, 0, size).SuggestReuse, Is.True);
            Assert.Throws<ArgumentException>(() => PsdImageSimilarityEvaluator.EvaluateFingerprints(
                new float[size * size * 4 - 1], fingerprint, 0.07f, size));
        }

        [TestCase(float.NaN, 8)]
        [TestCase(float.PositiveInfinity, 8)]
        [TestCase(float.NegativeInfinity, 8)]
        [TestCase(-0.001f, 8)]
        [TestCase(1.001f, 8)]
        [TestCase(0.04f, 0)]
        [TestCase(0.04f, 2)]
        [TestCase(0.04f, 64)]
        public void InvalidPolicyIsRejectedEvenBeforeIncompatibleGeometry(float threshold, int size)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => PsdImageSimilarityEvaluator.Evaluate(
                Image(1, 1, new byte[4]), Image(2, 1, new byte[8]), threshold, size));
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                PsdImageSimilarityEvaluator.EvaluateFingerprints(new float[256], new float[256], threshold, size));
        }

        [Test]
        public void IncompatibleResultsRetainTheRequestedPolicyWithoutSuggestingReuse()
        {
            var result = PsdImageSimilarityEvaluator.Evaluate(
                Image(1, 1, new byte[4]), Image(2, 1, new byte[8]), 1, 16);
            Assert.That(result.Compatible, Is.False);
            Assert.That(result.SuggestReuse, Is.False);
            Assert.That(result.Threshold, Is.EqualTo(1));
            Assert.That(result.FingerprintSize, Is.EqualTo(16));
        }

        [TestCase(4)]
        [TestCase(8)]
        [TestCase(16)]
        [TestCase(32)]
        public void LocalizedSymbolChangeIsReviewableButNotRecommended(int fingerprintSize)
        {
            var first = new byte[16 * 16 * 4];
            for (int p = 3; p < first.Length; p += 4) first[p] = 255;
            var second = (byte[])first.Clone();
            for (int y = 4; y < 8; y++)
            for (int x = 4; x < 8; x++)
            {
                int p = (y * 16 + x) * 4;
                second[p] = 255;
                second[p + 1] = 255;
            }
            var a = Image(16, 16, first);
            var b = Image(16, 16, second);
            var result = PsdImageSimilarityEvaluator.Evaluate(a, b, 0.04f, fingerprintSize);
            Assert.That(result.IsCandidate, Is.True, "共同背景仍可把图片列为待审核候选。");
            Assert.That(result.SuggestReuse, Is.False, "局部符号变化不能被全图平均稀释后默认复用。");
            var cached = PsdImageSimilarityEvaluator.EvaluateFingerprints(
                PsdImageSimilarityEvaluator.ComputePerceptualFingerprint(a.Pixels, fingerprintSize),
                PsdImageSimilarityEvaluator.ComputePerceptualFingerprint(b.Pixels, fingerprintSize),
                0.04f, fingerprintSize);
            Assert.That(cached.IsCandidate, Is.True);
            Assert.That(cached.SuggestReuse, Is.False, "分析会话的缓存指纹路径必须有相同的局部保护。");
        }

        [TestCase(0.08f, true)]
        [TestCase(0.08001f, false)]
        public void EveryBlockHonorsTheInclusiveLocalThreshold(float delta, bool expectedReuse)
        {
            for (int blockY = 0; blockY < 4; blockY++)
            for (int blockX = 0; blockX < 4; blockX++)
            {
                var first = new float[256];
                var second = new float[256];
                for (int y = blockY * 2; y < (blockY + 1) * 2; y++)
                for (int x = blockX * 2; x < (blockX + 1) * 2; x++)
                for (int c = 0; c < 4; c++) second[(y * 8 + x) * 4 + c] = delta;
                var result = PsdImageSimilarityEvaluator.EvaluateFingerprints(first, second);
                Assert.That(result.IsCandidate, Is.True);
                Assert.That(result.SuggestReuse, Is.EqualTo(expectedReuse), $"分块 {blockX},{blockY}");
                Assert.That(result.MaximumBlockMeanAbsoluteError, Is.EqualTo(delta).Within(0.000001));
                Assert.That(result.BlockThreshold, Is.EqualTo(0.08).Within(0.000001));
            }
        }

        [Test]
        public void ConfiguredThresholdAlsoControlsTheLocalDifferenceGuard()
        {
            var first = new float[256];
            var second = new float[256];
            for (int y = 2; y < 4; y++)
            for (int x = 2; x < 4; x++)
            for (int c = 0; c < 4; c++) second[(y * 8 + x) * 4 + c] = 0.06f;
            var strict = PsdImageSimilarityEvaluator.EvaluateFingerprints(first, second, 0.02f);
            var lenient = PsdImageSimilarityEvaluator.EvaluateFingerprints(first, second, 0.04f);
            Assert.That(strict.IsCandidate, Is.True);
            Assert.That(strict.SuggestReuse, Is.False);
            Assert.That(lenient.SuggestReuse, Is.True);
        }

        private static PsdImageNineSliceResult Image(int width, int height, byte[] rgba,
            PsdImageBorder border = default, bool sliced = false) =>
            new PsdImageNineSliceResult(new PsdImagePixels(width, height, rgba), border, sliced, "", (long)width * height);
    }
}
