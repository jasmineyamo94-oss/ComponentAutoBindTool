using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using PsdUiWorkbench.Presentation;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageSimilaritySettingsTests
    {
        private PsdImageExportOptionsWindow _window;
        private bool _diskExisted;
        private byte[] _disk;

        [SetUp]
        public void CaptureDisk()
        {
            _diskExisted = File.Exists(PsdImageExportSettings.SettingsPath);
            _disk = _diskExisted ? File.ReadAllBytes(PsdImageExportSettings.SettingsPath) : null;
        }

        [TearDown]
        public void CloseWithoutSaving()
        {
            if (_window != null) _window.Close();
            Assert.That(File.Exists(PsdImageExportSettings.SettingsPath), Is.EqualTo(_diskExisted));
            if (_diskExisted)
                Assert.That(File.ReadAllBytes(PsdImageExportSettings.SettingsPath), Is.EqualTo(_disk),
                    "设置子窗口只能回传草稿，不能自行持久化。");
        }

        private void Open(PsdImageExportOptions options, Action<PsdImageExportOptions> apply)
        {
            _window = PsdImageExportOptionsWindow.Open(options, apply, () => true);
            _window.CreateGUI();
        }

        private void Click(string name)
        {
            var button = _window.rootVisualElement.Q<Button>(name);
            using (var submit = NavigationSubmitEvent.GetPooled())
            {
                submit.target = button;
                button.SendEvent(submit);
            }
        }

        private static PsdImageSimilarityResult Compare(PsdImageExportOptions options)
        {
            var first = new PsdImageNineSliceResult(new PsdImagePixels(1, 1, new byte[] { 0, 0, 0, 255 }),
                default, false, "", 1);
            var second = new PsdImageNineSliceResult(new PsdImagePixels(1, 1, new byte[] { 20, 20, 20, 255 }),
                default, false, "", 1);
            return PsdImageSimilarityEvaluator.Evaluate(first, second,
                options.SimilarityThreshold, options.SimilarityFingerprintSize);
        }

        [TestCase(0, 4)]
        [TestCase(1, 8)]
        [TestCase(2, 16)]
        [TestCase(3, 32)]
        public void ApplyingThresholdAndAdvancedSizeChangesActualRecommendationsAndReopensTheSamePolicy(int index, int size)
        {
            var original = new PsdImageExportOptions { SimilarityThreshold = 0.01f };
            PsdImageExportOptions applied = null;
            Open(original, value => applied = value);
            _window.rootVisualElement.Q<FloatField>("similarityThreshold").value = 0.1f;
            _window.rootVisualElement.Q<DropdownField>("similarityFingerprintSize").index = index;
            Assert.That(Compare(original).SuggestReuse, Is.False);
            Assert.That(_window.Apply(), Is.True, _window.Error);
            var comparison = Compare(applied);
            Assert.That(comparison.SuggestReuse, Is.True);
            Assert.That(comparison.FingerprintSize, Is.EqualTo(size));
            Assert.That(comparison.Threshold, Is.EqualTo(0.1f));

            Open(applied, _ => Assert.Fail("重新打开不能自行应用。"));
            Assert.That(_window.rootVisualElement.Q<FloatField>("similarityThreshold").value, Is.EqualTo(0.1f));
            Assert.That(_window.rootVisualElement.Q<DropdownField>("similarityFingerprintSize").value,
                Is.EqualTo($"{size}×{size}"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void InvalidThresholdDoesNotApplyAndCanBeCorrectedEvenInCompatibilityMode(bool usePng)
        {
            int applications = 0;
            PsdImageExportOptions applied = null;
            Open(new PsdImageExportOptions { UsePng = usePng, Deduplicate = false }, value =>
            {
                applications++;
                applied = value;
            });
            var threshold = _window.rootVisualElement.Q<FloatField>("similarityThreshold");
            foreach (float invalid in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, -0.01f, 1.01f })
            {
                threshold.value = invalid;
                Assert.That(_window.Apply(), Is.False);
                Assert.That(applications, Is.Zero);
                Assert.That(_window.Error, Is.Not.Empty);
            }
            threshold.value = 0;
            Assert.That(_window.Apply(), Is.True, _window.Error);
            Assert.That(applications, Is.EqualTo(1));
            Assert.That(Compare(applied).SuggestReuse, Is.False, "显式零阈值不能恢复成默认值。");
        }

        [Test]
        public void InvalidIncomingSizeCannotBypassValidationThroughCompatibilityMode()
        {
            int applications = 0;
            Open(new PsdImageExportOptions
            {
                UsePng = false, Deduplicate = false, SimilarityFingerprintSize = 2
            }, _ => applications++);
            Assert.That(_window.Apply(), Is.False);
            Assert.That(applications, Is.Zero);
            Assert.That(_window.Error, Is.Not.Empty);
        }

        [Test]
        public void DisablingDeduplicationDisablesControlsWithoutDiscardingTheChosenPolicy()
        {
            PsdImageExportOptions applied = null;
            Open(new PsdImageExportOptions(), value => applied = value);
            _window.rootVisualElement.Q<FloatField>("similarityThreshold").value = 0.1f;
            _window.rootVisualElement.Q<DropdownField>("similarityFingerprintSize").index = 2;
            var toggle = _window.rootVisualElement.Q<Toggle>("deduplicate");
            toggle.value = false;
            Assert.That(_window.rootVisualElement.Q<FloatField>("similarityThreshold").enabledInHierarchy, Is.False);
            toggle.value = true;
            Assert.That(_window.rootVisualElement.Q<FloatField>("similarityThreshold").enabledInHierarchy, Is.True);
            toggle.value = false;
            Assert.That(_window.Apply(), Is.True, _window.Error);
            Assert.That(applied.Deduplicate, Is.False);
            var comparison = Compare(applied);
            Assert.That(comparison.SuggestReuse, Is.True);
            Assert.That(comparison.FingerprintSize, Is.EqualTo(16));
        }

        [Test]
        public void ResetOnlyRestoresTheTwoSimilarityParametersAndKeepsOtherDraftEdits()
        {
            var original = new PsdImageExportOptions
            {
                SimilarityThreshold = 0.1f, SimilarityFingerprintSize = 32,
                NodeSettings = new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
                {
                    [7] = new PsdImageNodeSettings("ui_icon_manual", PsdImageNineSliceMode.Manual,
                        new PsdImageBorder(1, 2, 3, 4))
                })
            };
            PsdImageExportOptions applied = null;
            Open(original, value => applied = value);
            _window.rootVisualElement.Q<DropdownField>("sourceMode").index = 1;
            _window.rootVisualElement.Q<TextField>("imageRoot").value = "Assets/KeepRoot";
            _window.rootVisualElement.Q<TextField>("commonRoot").value = "Assets/KeepRoot/Common";
            _window.rootVisualElement.Q<TextField>("documentFolder").value = "KeepFolder";
            _window.rootVisualElement.Q<TextField>("readOnlyCommonRoots").value = "Assets/KeepReadOnly";
            _window.rootVisualElement.Q<Toggle>("autoNineSlice").value = true;
            _window.rootVisualElement.Q<Toggle>("allowUnverifiedEffects").value = true;
            _window.rootVisualElement.Q<Toggle>("promoteManagedResources").value = false;
            Click("resetSimilaritySettings");
            Assert.That(_window.rootVisualElement.Q<FloatField>("similarityThreshold").value, Is.EqualTo(0.04f));
            Assert.That(_window.rootVisualElement.Q<DropdownField>("similarityFingerprintSize").value, Is.EqualTo("8×8"));
            Assert.That(Compare(original).SuggestReuse, Is.True);
            Assert.That(_window.Apply(), Is.True, _window.Error);
            var comparison = Compare(applied);
            Assert.That(comparison.SuggestReuse, Is.False);
            Assert.That(comparison.FingerprintSize, Is.EqualTo(8));
            Assert.That(applied.UsePng, Is.False);
            Assert.That(applied.Deduplicate, Is.True);
            Assert.That(applied.ImageRoot, Is.EqualTo("Assets/KeepRoot"));
            Assert.That(applied.CommonRoot, Is.EqualTo("Assets/KeepRoot/Common"));
            Assert.That(applied.DocumentFolder, Is.EqualTo("KeepFolder"));
            Assert.That(applied.ReadOnlyCommonRoots, Is.EqualTo(new[] { "Assets/KeepReadOnly" }));
            Assert.That(applied.AutoNineSlice, Is.True);
            Assert.That(applied.AllowUnverifiedEffects, Is.True);
            Assert.That(applied.PromoteManagedResources, Is.False);
            Assert.That(applied.NodeSettings.Get(7).ResourceName, Is.EqualTo("ui_icon_manual"));
            Assert.That(applied.NodeSettings.Get(7).Border, Is.EqualTo(new PsdImageBorder(1, 2, 3, 4)));
        }

        [Test]
        public void CancelAfterEditingAndResetLeavesTheOriginalRecommendationUnchanged()
        {
            var original = new PsdImageExportOptions { SimilarityThreshold = 0.1f, SimilarityFingerprintSize = 16 };
            int applications = 0;
            Open(original, _ => applications++);
            _window.rootVisualElement.Q<FloatField>("similarityThreshold").value = 0;
            _window.rootVisualElement.Q<DropdownField>("similarityFingerprintSize").index = 3;
            Click("resetSimilaritySettings");
            Click("cancelSettings");
            Assert.That(applications, Is.Zero);
            Assert.That(_window.Apply(), Is.False);
            Assert.That(Compare(original).SuggestReuse, Is.True);
            Open(original, _ => applications++);
            Assert.That(_window.rootVisualElement.Q<FloatField>("similarityThreshold").value, Is.EqualTo(0.1f));
            Assert.That(_window.rootVisualElement.Q<DropdownField>("similarityFingerprintSize").value, Is.EqualTo("16×16"));
        }
    }
}
