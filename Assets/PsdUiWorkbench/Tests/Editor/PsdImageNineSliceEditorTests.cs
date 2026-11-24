using System;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Presentation;
using UnityEngine;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageNineSliceEditorTests
    {
        [Test]
        public void WideImageMappingUsesItsLetterboxedRectAndBottomOrigin()
        {
            var rect = PsdImageNineSliceEditGeometry.Fit(80, 40, 10, 20, 400, 300);
            Assert.That(rect.X, Is.EqualTo(10));
            Assert.That(rect.Y, Is.EqualTo(70));
            Assert.That(rect.Width, Is.EqualTo(400));
            Assert.That(rect.Height, Is.EqualTo(200));
            Assert.That(PsdImageNineSliceEditGeometry.PixelX(110, rect, 80), Is.EqualTo(20));
            Assert.That(PsdImageNineSliceEditGeometry.PixelY(120, rect, 40), Is.EqualTo(30));
            Assert.That(PsdImageNineSliceEditGeometry.DisplayX(20, rect, 80), Is.EqualTo(110));
            Assert.That(PsdImageNineSliceEditGeometry.DisplayY(30, rect, 40), Is.EqualTo(120));
            var border = new PsdImageBorder(5, 5, 5, 5);
            var top = PsdImageNineSliceEditGeometry.MoveLine(border, 80, 40,
                PsdImageNineSliceEdge.Top, 110, 120, rect);
            var bottom = PsdImageNineSliceEditGeometry.MoveLine(border, 80, 40,
                PsdImageNineSliceEdge.Bottom, 110, 120, rect);
            Assert.That(top.Top, Is.EqualTo(10));
            Assert.That(bottom.Bottom, Is.EqualTo(30));
        }

        [Test]
        public void TallImageMappingIncludesHorizontalLetterboxAndRoundsToWholePixels()
        {
            var rect = PsdImageNineSliceEditGeometry.Fit(40, 80, 10, 20, 400, 200);
            Assert.That(rect.X, Is.EqualTo(160));
            Assert.That(rect.Y, Is.EqualTo(20));
            Assert.That(rect.Width, Is.EqualTo(100));
            Assert.That(rect.Height, Is.EqualTo(200));
            Assert.That(PsdImageNineSliceEditGeometry.PixelX(211.4, rect, 40), Is.EqualTo(21));
            Assert.That(PsdImageNineSliceEditGeometry.PixelY(71.4, rect, 80), Is.EqualTo(59));
            Assert.That(PsdImageNineSliceEditGeometry.PixelX(-500, rect, 40), Is.Zero);
            Assert.That(PsdImageNineSliceEditGeometry.PixelY(-500, rect, 80), Is.EqualTo(80));
        }

        [TestCase(PsdImageNineSliceEdge.Left, 1000, 50, 6, 2, 3, 1)]
        [TestCase(PsdImageNineSliceEdge.Right, -1000, 50, 2, 2, 7, 1)]
        [TestCase(PsdImageNineSliceEdge.Bottom, 50, -1000, 2, 4, 3, 1)]
        [TestCase(PsdImageNineSliceEdge.Top, 50, 1000, 2, 2, 3, 3)]
        [TestCase(PsdImageNineSliceEdge.Left, -1000, 50, 0, 2, 3, 1)]
        [TestCase(PsdImageNineSliceEdge.Right, 1000, 50, 2, 2, 0, 1)]
        [TestCase(PsdImageNineSliceEdge.Bottom, 50, 1000, 2, 0, 3, 1)]
        [TestCase(PsdImageNineSliceEdge.Top, 50, -1000, 2, 2, 3, 0)]
        public void DraggingClampsAtOppositeLineAndImageEdges(PsdImageNineSliceEdge edge,
            double x, double y, int left, int bottom, int right, int top)
        {
            var rect = PsdImageNineSliceEditGeometry.Fit(10, 6, 0, 0, 100, 60);
            var result = PsdImageNineSliceEditGeometry.MoveLine(new PsdImageBorder(2, 2, 3, 1),
                10, 6, edge, x, y, rect);
            Assert.That(result, Is.EqualTo(new PsdImageBorder(left, bottom, right, top)));
            Assert.That(PsdImageNineSliceEditGeometry.IsValid(result, 10, 6), Is.True);
        }

        [Test]
        public void TinyImageIsEnlargedAndStillKeepsOneCenterPixel()
        {
            var rect = PsdImageNineSliceEditGeometry.Fit(2, 1, 14, 14, 272, 272);
            Assert.That(rect.Width, Is.EqualTo(272));
            Assert.That(rect.Height, Is.EqualTo(136));
            Assert.That(rect.Y, Is.EqualTo(82));
            var result = PsdImageNineSliceEditGeometry.MoveLine(default, 2, 1,
                PsdImageNineSliceEdge.Left, 999, 999, rect);
            result = PsdImageNineSliceEditGeometry.MoveLine(result, 2, 1,
                PsdImageNineSliceEdge.Top, 999, 999, rect);
            Assert.That(result, Is.EqualTo(new PsdImageBorder(1, 0, 0, 0)));
        }

        [Test]
        public void CancelDoesNotSubmitPendingBorderOrChangeOriginalPixels()
        {
            var pixels = Pixels(20, 12);
            byte[] original = (byte[])pixels.Rgba.Clone();
            var settings = new PsdImageNodeSettings("Frame", PsdImageNineSliceMode.Manual, new PsdImageBorder(1, 2, 3, 4));
            int applied = 0;
            int cancelled = 0;
            using (var editor = new PsdImageNineSliceEditor(pixels, settings, false,
                (mode, border) => applied++, () => cancelled++))
            {
                Assert.That(editor.SetBorder(new PsdImageBorder(4, 3, 2, 1)), Is.True);
                editor.Cancel();
                editor.Cancel();
                Assert.That(editor.Apply(), Is.False);
                Assert.That(editor.RestoreInherited(), Is.False);
                Assert.That(applied, Is.Zero);
                Assert.That(cancelled, Is.EqualTo(1));
                Assert.That(settings.Border, Is.EqualTo(new PsdImageBorder(1, 2, 3, 4)));
                Assert.That(pixels.Rgba, Is.EqualTo(original));
            }
        }

        [Test]
        public void ApplyingCommitsManualOnceWithoutCroppingPixelsAndCanDisposeInsideCallback()
        {
            var pixels = Pixels(20, 12);
            byte[] original = (byte[])pixels.Rgba.Clone();
            var settings = new PsdImageNodeSettings("Frame");
            int commits = 0;
            PsdImageNodeSettings result = settings;
            PsdImageNineSliceEditor editor = null;
            editor = new PsdImageNineSliceEditor(pixels, settings, false, (mode, border) =>
            {
                commits++;
                result = new PsdImageNodeSettings(settings.ResourceName, mode, border);
                editor.Dispose();
            }, () => Assert.Fail("应用不应触发取消。"));
            try
            {
                var pending = new PsdImageBorder(2, 3, 4, 1);
                Assert.That(editor.SetBorder(pending), Is.True);
                Assert.That(result, Is.SameAs(settings));
                Assert.That(editor.Apply(), Is.True);
                Assert.That(editor.Apply(), Is.False);
                Assert.That(commits, Is.EqualTo(1));
                Assert.That(result.NineSliceMode, Is.EqualTo(PsdImageNineSliceMode.Manual));
                Assert.That(result.Border, Is.EqualTo(pending));
                Assert.That(pixels.Width, Is.EqualTo(20));
                Assert.That(pixels.Height, Is.EqualTo(12));
                Assert.That(pixels.Rgba, Is.EqualTo(original));
                Assert.That(editor.PreviewTextureCount, Is.Zero);
                Assert.That(editor.RetainedBytes, Is.Zero);
            }
            finally
            {
                editor.Dispose();
            }
        }

        [Test]
        public void ExistingManualBorderCanBeAppliedWithoutReplacingItWithInitialGuides()
        {
            var existing = new PsdImageBorder(1, 2, 3, 4);
            var committed = default(PsdImageBorder);
            using (var editor = new PsdImageNineSliceEditor(Pixels(20, 12),
                new PsdImageNodeSettings("Frame", PsdImageNineSliceMode.Manual, existing), false,
                (mode, border) => committed = border, () => { }))
            {
                Assert.That(editor.Apply(), Is.True);
                Assert.That(committed, Is.EqualTo(existing));
            }
        }

        [Test]
        public void RestoreInheritedSubmitsDefaultNotOldManualOrPendingBorder()
        {
            var settings = new PsdImageNodeSettings("Frame", PsdImageNineSliceMode.Manual, new PsdImageBorder(1, 2, 3, 4));
            var result = settings;
            using (var editor = new PsdImageNineSliceEditor(Pixels(20, 12), settings, true,
                (mode, border) => result = new PsdImageNodeSettings("Frame", mode, border), () => { }))
            {
                Assert.That(editor.SetBorder(new PsdImageBorder(4, 3, 2, 1)), Is.True);
                Assert.That(editor.RestoreInherited(), Is.True);
                Assert.That(result.NineSliceMode, Is.EqualTo(PsdImageNineSliceMode.Inherit));
                Assert.That(result.Border, Is.EqualTo(default(PsdImageBorder)));
                Assert.That(settings.Border, Is.EqualTo(new PsdImageBorder(1, 2, 3, 4)));
                Assert.That(editor.Apply(), Is.False);
            }
        }

        [Test]
        public void InvalidBorderIsRejectedUntilCorrectedAndThenCanApply()
        {
            int applied = 0;
            using (var editor = new PsdImageNineSliceEditor(Pixels(20, 12), new PsdImageNodeSettings(), false,
                (mode, border) => applied++, () => { }))
            {
                var before = editor.PendingBorder;
                Assert.That(editor.SetBorder(new PsdImageBorder(15, 0, 5, 0)), Is.False);
                Assert.That(editor.PendingBorder, Is.EqualTo(before));
                Assert.That(editor.Error, Is.Not.Empty);
                Assert.That(editor.Apply(), Is.False);
                Assert.That(applied, Is.Zero);
                Assert.That(editor.SetBorder(new PsdImageBorder(0, 7, 0, 5)), Is.False);
                Assert.That(editor.Apply(), Is.False);
                Assert.That(editor.SetBorder(new PsdImageBorder(2, 3, 4, 1)), Is.True);
                Assert.That(editor.Error, Is.Empty);
                Assert.That(editor.Apply(), Is.True);
                Assert.That(applied, Is.EqualTo(1));
            }
        }

        [Test]
        public void FailedParentApplyKeepsErrorAndRemainsEditableForRetry()
        {
            bool reject = true;
            var committed = default(PsdImageBorder);
            using (var editor = new PsdImageNineSliceEditor(Pixels(20, 12), new PsdImageNodeSettings(), false,
                (mode, border) =>
                {
                    if (reject) throw new InvalidOperationException("父草稿已变更，请重试。");
                    committed = border;
                }, () => { }))
            {
                Assert.That(editor.Apply(), Is.False);
                Assert.That(editor.Error, Is.EqualTo("父草稿已变更，请重试。"));
                Assert.That(editor.SetBorder(new PsdImageBorder(1, 2, 3, 4)), Is.True);
                reject = false;
                Assert.That(editor.Apply(), Is.True);
                Assert.That(committed, Is.EqualTo(new PsdImageBorder(1, 2, 3, 4)));
            }
        }

        [TestCase(PsdImageNineSliceMode.Inherit)]
        [TestCase(PsdImageNineSliceMode.Disabled)]
        [TestCase(PsdImageNineSliceMode.Automatic)]
        public void NonManualInitialLinesAreOnlyPendingAndPreviewAccountsForOriginalAndGpu(PsdImageNineSliceMode mode)
        {
            var pixels = Pixels(20, 12);
            var settings = new PsdImageNodeSettings("Frame", mode);
            int applied = 0;
            using (var editor = new PsdImageNineSliceEditor(pixels, settings, true,
                (submittedMode, border) => applied++, () => { }))
            {
                Assert.That(PsdImageNineSliceEditGeometry.IsValid(editor.PendingBorder, 20, 12), Is.True);
                Assert.That(editor.PendingBorder.IsZero, Is.False);
                Assert.That(applied, Is.Zero);
                var texture = (Texture2D)editor.Q<Image>("nineSliceOriginal").image;
                Assert.That(texture.width, Is.EqualTo(20));
                Assert.That(texture.height, Is.EqualTo(12));
                Assert.That(texture.isReadable, Is.False);
                Assert.That(editor.RetainedBytes, Is.EqualTo(1920));
                Assert.That(settings.NineSliceMode, Is.EqualTo(mode));
                Assert.That(settings.Border, Is.EqualTo(default(PsdImageBorder)));
            }
            Assert.That(pixels.Rgba.Length, Is.EqualTo(960));
        }

        private static PsdImagePixels Pixels(int width, int height)
        {
            var rgba = new byte[width * height * 4];
            for (int i = 0; i < rgba.Length; i++) rgba[i] = (byte)(i % 251);
            return new PsdImagePixels(width, height, rgba);
        }
    }
}
