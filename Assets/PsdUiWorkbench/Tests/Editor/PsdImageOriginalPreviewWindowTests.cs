using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using PsdUiWorkbench.Presentation;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageOriginalPreviewWindowTests
    {
        private readonly List<PsdImageOriginalPreviewWindow> _windows = new List<PsdImageOriginalPreviewWindow>();

        [TearDown]
        public void Cleanup()
        {
            foreach (var window in _windows)
                if (window != null) window.Close();
            _windows.Clear();
        }

        [TestCase(513, 129)]
        [TestCase(129, 513)]
        [TestCase(3, 2)]
        public void PreviewKeepsOriginalDimensionsAndDoesNotChangeInput(int width, int height)
        {
            var pixels = Pixels(width, height);
            var before = (byte[])pixels.Rgba.Clone();
            var window = Open(pixels);
            var texture = Texture(window);

            Assert.That(pixels.Rgba, Is.EqualTo(before));
            Assert.That(window.OriginalWidth, Is.EqualTo(width));
            Assert.That(window.OriginalHeight, Is.EqualTo(height));
            Assert.That(texture.width, Is.EqualTo(width));
            Assert.That(texture.height, Is.EqualTo(height));
            Assert.That(texture.filterMode, Is.EqualTo(FilterMode.Point));
            Assert.That(texture.mipmapCount, Is.EqualTo(1));
            Assert.That(texture.isReadable, Is.False, "上传后不得保留纹理 CPU 像素副本。");
            Assert.That(window.PreviewTextureCount, Is.EqualTo(1));
            long gpuBytes = (long)width * height * 4;
            Assert.That(window.RetainedBytes, Is.InRange(gpuBytes, gpuBytes + 4096));

            window.Close();
            Assert.That(pixels.Rgba, Is.EqualTo(before));
        }

        [UnityTest]
        public IEnumerator CloseReleasesGpuBeforeCallingParentAndAllowsReentrantCloseOnlyOnce()
        {
            int calls = 0;
            PsdImageOriginalPreviewWindow window = null;
            Texture2D texture = null;
            window = Open(Pixels(16, 9), onClose: () =>
            {
                calls++;
                Assert.That(window.PreviewTextureCount, Is.Zero);
                Assert.That(window.RetainedBytes, Is.Zero);
                Assert.That(texture == null, Is.True, "父回调执行前必须释放 GPU 纹理。");
                window.Close();
            });
            texture = Texture(window);

            window.Close();
            yield return null;
            yield return null;

            Assert.That(calls, Is.EqualTo(1));
            Assert.That(window == null, Is.True);
            Assert.That(texture == null, Is.True);
        }

        [UnityTest]
        public IEnumerator ExpiredSourceClosesWindowAndReleasesItsTexture()
        {
            bool current = true;
            int calls = 0;
            var window = Open(Pixels(7, 19), () => current, () => calls++);
            var texture = Texture(window);
            current = false;

            double deadline = EditorApplication.timeSinceStartup + 2;
            while (window != null && EditorApplication.timeSinceStartup < deadline) yield return null;

            Assert.That(window == null, Is.True, "来源失效后不能留下旧预览窗口。");
            Assert.That(texture == null, Is.True);
            Assert.That(window.PreviewTextureCount, Is.Zero);
            Assert.That(window.RetainedBytes, Is.Zero);
            Assert.That(calls, Is.EqualTo(1));
            yield return null;
            Assert.That(calls, Is.EqualTo(1));
        }

        [Test]
        public void IndependentWindowsDoNotAlterImageConfigurationOrEachOthersTextures()
        {
            var before = ConfigFiles();
            var loadedConfigs = Resources.FindObjectsOfTypeAll<PsdImageSettingsConfig>().Cast<UnityEngine.Object>()
                .Concat(Resources.FindObjectsOfTypeAll<PsdImageExportSettings>()).ToArray();
            var json = loadedConfigs.ToDictionary(config => config, config => EditorJsonUtility.ToJson(config));
            var dirty = loadedConfigs.ToDictionary(config => config, EditorUtility.GetDirtyCount);
            var first = Open(Pixels(13, 4));
            var second = Open(Pixels(4, 17));
            var firstTexture = Texture(first);
            var secondTexture = Texture(second);

            first.Close();
            Assert.That(firstTexture == null, Is.True);
            Assert.That(secondTexture != null, Is.True);
            Assert.That(second.PreviewTextureCount, Is.EqualTo(1));
            Assert.That(second.OriginalWidth, Is.EqualTo(4));
            Assert.That(second.OriginalHeight, Is.EqualTo(17));
            second.Close();

            var after = ConfigFiles();
            Assert.That(after.Keys, Is.EquivalentTo(before.Keys));
            foreach (var file in before) Assert.That(after[file.Key], Is.EqualTo(file.Value), file.Key);
            foreach (var config in loadedConfigs)
            {
                Assert.That(EditorJsonUtility.ToJson(config), Is.EqualTo(json[config]));
                Assert.That(EditorUtility.GetDirtyCount(config), Is.EqualTo(dirty[config]));
            }
        }

        [Test]
        public void InvalidInputDoesNotLeaveHalfOpenedWindows()
        {
            var before = Resources.FindObjectsOfTypeAll<PsdImageOriginalPreviewWindow>()
                .Select(window => window.GetInstanceID()).ToArray();
            Assert.Throws<ArgumentNullException>(() => PsdImageOriginalPreviewWindow.Open("empty", null, () => true));
            Assert.Throws<ArgumentNullException>(() => PsdImageOriginalPreviewWindow.Open("missing source", Pixels(2, 2), null));
            Assert.Throws<InvalidOperationException>(() => PsdImageOriginalPreviewWindow.Open("expired", Pixels(2, 2), () => false));
            Assert.That(Resources.FindObjectsOfTypeAll<PsdImageOriginalPreviewWindow>()
                .Select(window => window.GetInstanceID()), Is.EquivalentTo(before));
        }

        private PsdImageOriginalPreviewWindow Open(PsdImagePixels pixels, Func<bool> isCurrent = null, Action onClose = null)
        {
            var window = PsdImageOriginalPreviewWindow.Open("原图测试", pixels, isCurrent ?? (() => true), onClose);
            _windows.Add(window);
            window.CreateGUI();
            return window;
        }

        private static Texture2D Texture(PsdImageOriginalPreviewWindow window)
        {
            var image = window.rootVisualElement.Q<Image>("originalPreviewImage");
            Assert.That(image, Is.Not.Null);
            var texture = image.image as Texture2D;
            Assert.That(texture, Is.Not.Null);
            return texture;
        }

        private static PsdImagePixels Pixels(int width, int height)
        {
            var rgba = new byte[width * height * 4];
            for (int i = 0; i < rgba.Length; i++) rgba[i] = (byte)(i * 37 + 19);
            return new PsdImagePixels(width, height, rgba);
        }

        private static Dictionary<string, byte[]> ConfigFiles()
        {
            var paths = new List<string>();
            if (File.Exists(PsdImageExportSettings.SettingsPath)) paths.Add(PsdImageExportSettings.SettingsPath);
            if (Directory.Exists(PsdImageSettingsRepository.ConfigFolder))
                paths.AddRange(Directory.GetFiles(PsdImageSettingsRepository.ConfigFolder, "*", SearchOption.AllDirectories));
            return paths.ToDictionary(path => path, File.ReadAllBytes);
        }
    }
}
