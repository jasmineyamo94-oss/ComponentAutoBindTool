using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdTextRejectionTests
    {
        private const string Battle = "Assets/Psd/战斗-主菜单界面.psd";
        private const int SupportedLayer = 42;
        private const int RejectedLayer = 43;

        [TestCase(false, 24, 0, "Hrzn", true)]
        [TestCase(true, -18, 0, "Hrzn", true)]
        [TestCase(false, 18, 3, "Hrzn", false)]
        [TestCase(true, 18, 0, "Vrtc", false)]
        [TestCase(false, 45, 0, "Hrzn", false)]
        public void ArcReadsSignedBendOrKeepsEditableTextWhenUnsupported(bool large, double bend, double perspective,
            string orientation, bool supported)
        {
            using var stream = new MemoryStream(Fixture(large, Array.Empty<byte>(), secondText: ArcText(bend, perspective, orientation)));
            var result = new PsdTextMetadataReader().Read(stream);
            Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Success), result.Diagnostic);
            var text = result.Sources[RejectedLayer];
            Assert.That(text.Text, Is.EqualTo("Arc"));
            var asset = ScriptableObject.CreateInstance<PsdTextMetadataAsset>();
            try
            {
                Initialize(asset, result);
                var cached = asset.Read().Sources[RejectedLayer];
                if (supported)
                {
                    Assert.That(cached.Arc?.Bend, Is.EqualTo(bend));
                    Assert.That(cached.Arc.Rotation, Is.EqualTo(5.73917f).Within(0.0001f));
                    Assert.That(cached.Arc.Bounds.Width, Is.EqualTo(50).Within(0.0001f));
                    Assert.That(cached.ArcNotice, Is.Empty);
                }
                else
                {
                    Assert.That(cached.Arc, Is.Null);
                    Assert.That(cached.ArcNotice, Is.Not.Empty);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(asset); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void NativeReaderIdentifiesUnsupportedEffectWithoutDroppingSupportedText(bool large)
        {
            using var stream = new MemoryStream(Fixture(large));
            var result = new PsdTextMetadataReader().Read(stream);

            Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Partial), result.Diagnostic);
            Assert.That(result.Sources.Keys, Is.EquivalentTo(new[] { SupportedLayer }));
            Assert.That(result.RejectedLayers.Keys, Is.EquivalentTo(new[] { RejectedLayer }));
            Assert.That(result.RejectedLayers[RejectedLayer], Does.Contain("单色外描边"));
            Assert.That(result.Diagnostic, Does.Contain("跳过文本层 43"));
            Assert.That(result.Diagnostic, Does.Not.Contain("Image"));
        }

        [TestCase(0, true, 38.5f)]
        [TestCase(1, true, 38.5f)]
        [TestCase(0, false, 64f)]
        [TestCase(1, false, 64f)]
        public void NativeReaderPreservesUniformMultilineBaselineStep(int leadingType, bool automatic, float expectedStep)
        {
            using var stream = new MemoryStream(Fixture(false, Array.Empty<byte>(),
                secondText: MultilineText(leadingType, leadingType, automatic)));
            var result = new PsdTextMetadataReader().Read(stream);

            Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Success), result.Diagnostic);
            Assert.That(result.Sources.Keys, Is.EquivalentTo(new[] { SupportedLayer, RejectedLayer }));
            var text = result.Sources[RejectedLayer];
            Assert.That(text.Text, Is.EqualTo("A\nB"));
            Assert.That(text.Alignment, Is.EqualTo(PsdTextAlignment.Center));
            Assert.That(text.BaselineStep, Is.EqualTo(expectedStep).Within(0.001f));
        }

        [TestCase(0, 1, 2, "1.75", 0)]
        [TestCase(1, 0, 2, "1.75", 0)]
        [TestCase(2, 2, 2, "1.75", 0)]
        [TestCase(1, 1, 0, "1.75", 0)]
        [TestCase(1, 1, 2, "1.2", 0)]
        [TestCase(1, 1, 2, "1.75", 4)]
        public void NativeReaderRejectsUnknownOrInconsistentMultilineParagraphs(
            int firstType, int secondType, int secondAlignment, string secondAutoLeading, int secondSpaceAfter)
        {
            using var stream = new MemoryStream(Fixture(false, Array.Empty<byte>(),
                secondText: MultilineText(firstType, secondType, true, secondAlignment, secondAutoLeading, secondSpaceAfter)));
            var result = new PsdTextMetadataReader().Read(stream);

            Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Partial), result.Diagnostic);
            Assert.That(result.Sources.Keys, Is.EquivalentTo(new[] { SupportedLayer }));
            Assert.That(result.RejectedLayers.Keys, Is.EquivalentTo(new[] { RejectedLayer }));
            Assert.That(result.RejectedLayers[RejectedLayer], Does.Contain("行距"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void NativeReaderRejectsBrokenContainerInsteadOfReturningLayerRejections(bool large)
        {
            var bytes = Fixture(large);
            using var stream = new MemoryStream(bytes, 0, bytes.Length - 4);
            var result = new PsdTextMetadataReader().Read(stream);

            Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Invalid));
            Assert.That(result.Sources, Is.Empty);
            Assert.That(result.RejectedLayers, Is.Empty);
        }

        [TestCase(false, "lfx2", "OutF", PsdTextStrokePosition.Outside)]
        [TestCase(false, "lfxs", "CtrF", PsdTextStrokePosition.Center)]
        [TestCase(true, "lfx2", "CtrF", PsdTextStrokePosition.Center)]
        [TestCase(true, "lfxs", "OutF", PsdTextStrokePosition.Outside)]
        public void NativeReaderPreservesStrokePositionWidthAndRgba(bool large, string block, string position, PsdTextStrokePosition expected)
        {
            using var stream = new MemoryStream(Fixture(large, StrokeEffects(position), block));
            var result = new PsdTextMetadataReader().Read(stream);

            Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Success), result.Diagnostic);
            Assert.That(result.RejectedLayers, Is.Empty);
            foreach (var span in result.Sources[RejectedLayer].Spans)
            {
                Assert.That(span.Style.StrokePosition, Is.EqualTo(expected));
                Assert.That(span.Style.StrokePixels, Is.EqualTo(6));
                Assert.That(span.Style.StrokeColor, Is.EqualTo(new PsdTextColor(1, 0.5f, 0.25f, 0.4f)));
            }
            Assert.That(result.Sources[SupportedLayer].Spans.All(s => s.Style.StrokePosition == PsdTextStrokePosition.None), Is.True);
        }

        [TestCase(false, true, 6, "CtrF")]
        [TestCase(true, false, 6, "CtrF")]
        [TestCase(false, true, 6, "InsF")]
        [TestCase(true, false, 6, "????")]
        [TestCase(true, true, 0, "CtrF")]
        public void DisabledOrZeroWidthStrokeHasNoPosition(bool masterEnabled, bool enabled, double width, string position)
        {
            using var stream = new MemoryStream(Fixture(false, StrokeEffects(position, width, masterEnabled, enabled)));
            var result = new PsdTextMetadataReader().Read(stream);

            Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Success), result.Diagnostic);
            Assert.That(result.Sources[RejectedLayer].Spans.All(s => s.Style.StrokePixels == 0 &&
                s.Style.StrokePosition == PsdTextStrokePosition.None), Is.True);
        }

        [TestCase("InsF", 1, "FrFX", "内描边")]
        [TestCase("????", 1, "FrFX", "描边位置")]
        [TestCase("CtrF", 2, "FrFX", "多重描边")]
        [TestCase("CtrF", 2, "frameFXMulti", "多重描边")]
        public void UnsupportedStrokeIsIdentifiedInRejectionDictionary(string position, int count, string effectKey, string diagnostic)
        {
            using var stream = new MemoryStream(Fixture(false, StrokeEffects(position, count: count, effectKey: effectKey)));
            var result = new PsdTextMetadataReader().Read(stream);

            Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Partial), result.Diagnostic);
            Assert.That(result.Sources.Keys, Is.EquivalentTo(new[] { SupportedLayer }));
            Assert.That(result.RejectedLayers.Keys, Is.EquivalentTo(new[] { RejectedLayer }));
            Assert.That(result.RejectedLayers[RejectedLayer], Does.Contain(diagnostic));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PhotoshopMultiEffectsBlockRejectsActiveMultiStrokeButHonorsMasterSwitch(bool masterEnabled)
        {
            using var stream = new MemoryStream(Fixture(false,
                StrokeEffects("CtrF", masterEnabled: masterEnabled, count: 2, effectKey: "frameFXMulti"),
                "lmfx", legacyCompanion: true));
            var result = new PsdTextMetadataReader().Read(stream);

            if (masterEnabled)
            {
                Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Partial), result.Diagnostic);
                Assert.That(result.RejectedLayers[RejectedLayer], Does.Contain("多重描边"));
                Assert.That(result.Sources.Keys, Is.EquivalentTo(new[] { SupportedLayer }));
            }
            else
            {
                Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Success), result.Diagnostic);
                Assert.That(result.Sources[RejectedLayer].Spans.All(s => s.Style.StrokePosition == PsdTextStrokePosition.None), Is.True);
            }
        }

        [Test]
        public void LegacyOnlyEffectsCannotSilentlyBecomePlainText()
        {
            using var stream = new MemoryStream(Fixture(false, effectsBlock: "lrFX"));
            var result = new PsdTextMetadataReader().Read(stream);

            Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Partial), result.Diagnostic);
            Assert.That(result.RejectedLayers[RejectedLayer], Does.Contain("lrFX"));
        }

        [TestCase("PGrd", "Nrml", 100, 6, 40)]
        [TestCase("SClr", "Mltp", 100, 6, 40)]
        [TestCase("SClr", "Nrml", 125, 6, 40)]
        [TestCase("SClr", "Nrml", 100, -1, 40)]
        [TestCase("SClr", "Nrml", 100, 6, 101)]
        public void CenterStrokeRetainsExistingCompatibilityGuards(string paint, string blend, double scale, double width, double opacity)
        {
            using var stream = new MemoryStream(Fixture(false, StrokeEffects("CtrF", width, paint: paint, blend: blend, scale: scale, opacity: opacity)));
            var result = new PsdTextMetadataReader().Read(stream);

            Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Partial), result.Diagnostic);
            Assert.That(result.Sources.Keys, Is.EquivalentTo(new[] { SupportedLayer }));
            Assert.That(result.RejectedLayers.Keys, Is.EquivalentTo(new[] { RejectedLayer }));
        }

        [TestCase(PsdTextStrokePosition.None)]
        [TestCase((PsdTextStrokePosition)99)]
        public void PositiveWidthCannotHaveMissingOrUnknownStrokePosition(PsdTextStrokePosition position)
        {
            Assert.Throws<ArgumentException>(() => new PsdTextStyle("Font", 24, false, 0, PsdTextColor.White, 6,
                PsdTextColor.White, strokePosition: position));
        }

        [Test]
        public void PlannerRejectsDifferentStrokePositionsInsteadOfMergingThem()
        {
            var outside = new PsdTextStyle("Font", 24, false, 0, PsdTextColor.White, 6, PsdTextColor.White);
            var center = new PsdTextStyle("Font", 24, false, 0, PsdTextColor.White, 6, PsdTextColor.White,
                strokePosition: PsdTextStrokePosition.Center);
            var source = new PsdTextSource(42, "ab", 0, 0, PsdTextAlignment.Left,
                new[] { new PsdTextSourceSpan(0, 1, outside), new PsdTextSourceSpan(1, 1, center) });

            Assert.That(PsdTextLayoutPlanner.TryBuild(source, new PixelRect(0, 0, 100, 100),
                new HashSet<string> { "Font" }, out var plan, out var reason), Is.False);
            Assert.That(plan, Is.Null);
            Assert.That(reason, Does.Contain("样式差异"));
        }

        [Test]
        public void PlannerRetainsCenterStrokeWhenSubstitutingUnavailableFont()
        {
            var missing = new PsdTextStyle("Missing", 24, false, 0, PsdTextColor.White, 6, PsdTextColor.White,
                strokePosition: PsdTextStrokePosition.Center);
            var available = new PsdTextStyle("Available", 24, false, 0, PsdTextColor.White, 6, PsdTextColor.White,
                strokePosition: PsdTextStrokePosition.Center);
            var source = new PsdTextSource(42, "ab", 0, 0, PsdTextAlignment.Left,
                new[] { new PsdTextSourceSpan(0, 1, missing), new PsdTextSourceSpan(1, 1, available) });
            var plan = PsdTextLayoutPlanner.Build(source, new PixelRect(0, 0, 100, 100), new HashSet<string> { "Available" });

            Assert.That(plan.FontSubstituted, Is.True);
            Assert.That(plan.Runs.Single().Style.FontKey, Is.EqualTo("Available"));
            Assert.That(plan.Runs.Single().Style.StrokePosition, Is.EqualTo(PsdTextStrokePosition.Center));
        }

        [Test]
        public void CacheSerializationRoundTripPreservesRejectionReasonsWithoutParsingDiagnostic()
        {
            using var stream = new MemoryStream(Fixture(false));
            var original = new PsdTextMetadataReader().Read(stream);
            var rejected = original.RejectedLayers.ToDictionary(e => e.Key, e => e.Value);
            rejected.Add(44, "不支持“投影”\n额外原因：混合模式 / 50%");
            var result = new PsdTextMetadataResult(PsdMetadataStatus.Partial, "诊断不包含图层标识或拒绝原因。",
                original.Sources.ToDictionary(e => e.Key, e => e.Value), rejected);
            var cache = ScriptableObject.CreateInstance<PsdTextMetadataAsset>();
            var restored = ScriptableObject.CreateInstance<PsdTextMetadataAsset>();
            try
            {
                Initialize(cache, result);
                EditorJsonUtility.FromJsonOverwrite(EditorJsonUtility.ToJson(cache), restored);
                var actual = restored.Read();

                Assert.That(restored.Version, Is.EqualTo(PsdTextMetadataAsset.CurrentVersion));
                Assert.That(actual.Status, Is.EqualTo(PsdMetadataStatus.Partial), actual.Diagnostic);
                Assert.That(actual.Diagnostic, Is.EqualTo(result.Diagnostic));
                Assert.That(actual.Sources.Keys, Is.EquivalentTo(new[] { SupportedLayer }));
                Assert.That(actual.Sources[SupportedLayer].Text, Is.EqualTo(original.Sources[SupportedLayer].Text));
                Assert.That(actual.RejectedLayers.Keys, Is.EquivalentTo(new[] { RejectedLayer, 44 }));
                Assert.That(actual.RejectedLayers[RejectedLayer], Is.EqualTo(original.RejectedLayers[RejectedLayer]));
                Assert.That(actual.RejectedLayers[44], Is.EqualTo("不支持“投影”\n额外原因：混合模式 / 50%"));
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(restored);
                UnityEngine.Object.DestroyImmediate(cache);
            }
        }

        [Test]
        public void VersionFiveKeepsSupportedSingleLineAndReportsOlderRejectedLayers()
        {
            var style = new PsdTextStyle("TOXIA", 24, false, 0, PsdTextColor.White, 0, PsdTextColor.White);
            var source = new PsdTextSource(SupportedLayer, "Title", 20, 40, PsdTextAlignment.Left,
                new[] { new PsdTextSourceSpan(0, 5, style) });
            var original = new PsdTextMetadataResult(PsdMetadataStatus.Partial, "旧版文本缓存",
                new Dictionary<int, PsdTextSource> { [SupportedLayer] = source },
                new Dictionary<int, string> { [RejectedLayer] = "目前仅支持单行文本。" });
            var cache = ScriptableObject.CreateInstance<PsdTextMetadataAsset>();
            try
            {
                Initialize(cache, original);
                using var serialized = new SerializedObject(cache);
                serialized.FindProperty("_version").intValue = 5;
                serialized.ApplyModifiedPropertiesWithoutUndo();
                var restored = cache.Read();
                Assert.That(restored.Status, Is.EqualTo(PsdMetadataStatus.Partial));
                Assert.That(restored.Sources[SupportedLayer].Text, Is.EqualTo(original.Sources[SupportedLayer].Text));
                Assert.That(restored.Sources[SupportedLayer].BaselineStep, Is.Null);
                Assert.That(restored.RejectedLayers[RejectedLayer], Is.EqualTo(original.RejectedLayers[RejectedLayer]));
                Assert.That(restored.Diagnostic, Does.Contain("重新导入"));
            }
            finally { UnityEngine.Object.DestroyImmediate(cache); }
        }

        [TestCase(3)]
        [TestCase(PsdTextMetadataAsset.CurrentVersion + 1)]
        public void IncompatibleCacheRequiresReimportInsteadOfReturningStaleTextOrRejections(int version)
        {
            using var stream = new MemoryStream(Fixture(false));
            var cache = ScriptableObject.CreateInstance<PsdTextMetadataAsset>();
            try
            {
                Initialize(cache, new PsdTextMetadataReader().Read(stream));
                var serialized = new SerializedObject(cache);
                serialized.FindProperty("_version").intValue = version;
                serialized.ApplyModifiedPropertiesWithoutUndo();
                var result = cache.Read();

                Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Unsupported));
                Assert.That(result.Diagnostic, Does.Contain("重新导入"));
                Assert.That(result.Sources, Is.Empty);
                Assert.That(result.RejectedLayers, Is.Empty);
            }
            finally { UnityEngine.Object.DestroyImmediate(cache); }
        }

        [TestCase("OutF", PsdTextStrokePosition.Outside)]
        [TestCase("CtrF", PsdTextStrokePosition.Center)]
        public void VersionFiveCacheRoundTripPreservesStrokeSemantics(string position, PsdTextStrokePosition expected)
        {
            using var stream = new MemoryStream(Fixture(false, StrokeEffects(position)));
            var cache = ScriptableObject.CreateInstance<PsdTextMetadataAsset>();
            var restored = ScriptableObject.CreateInstance<PsdTextMetadataAsset>();
            try
            {
                Initialize(cache, new PsdTextMetadataReader().Read(stream));
                using (var serialized = new SerializedObject(cache))
                {
                    serialized.FindProperty("_version").intValue = 5;
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                }
                EditorJsonUtility.FromJsonOverwrite(EditorJsonUtility.ToJson(cache), restored);
                var result = restored.Read();

                Assert.That(restored.Version, Is.EqualTo(5));
                Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Success), result.Diagnostic);
                Assert.That(result.Sources[RejectedLayer].Spans.All(s => s.Style.StrokePosition == expected &&
                    s.Style.StrokePixels == 6 && s.Style.StrokeColor.A == 0.4f), Is.True);
                Assert.That(result.Sources[SupportedLayer].Spans.All(s => s.Style.StrokePosition == PsdTextStrokePosition.None), Is.True);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(restored);
                UnityEngine.Object.DestroyImmediate(cache);
            }
        }

        [Test]
        public void VersionFourCacheInfersOutsideForPositiveWidthAndNoneForZeroWidth()
        {
            using var stream = new MemoryStream(Fixture(false, StrokeEffects("OutF")));
            var cache = ScriptableObject.CreateInstance<PsdTextMetadataAsset>();
            try
            {
                Initialize(cache, new PsdTextMetadataReader().Read(stream));
                var serialized = new SerializedObject(cache);
                serialized.FindProperty("_version").intValue = 4;
                ClearStrokePositions(serialized);
                serialized.ApplyModifiedPropertiesWithoutUndo();
                var result = cache.Read();

                Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Success), result.Diagnostic);
                Assert.That(result.Sources[RejectedLayer].Spans.All(s => s.Style.StrokePosition == PsdTextStrokePosition.Outside &&
                    s.Style.StrokePixels == 6), Is.True);
                Assert.That(result.Sources[SupportedLayer].Spans.All(s => s.Style.StrokePosition == PsdTextStrokePosition.None), Is.True);
            }
            finally { UnityEngine.Object.DestroyImmediate(cache); }
        }

        [Test]
        public void VersionFourPartialCacheKeepsOldRejectionUntilExplicitReimport()
        {
            using var stream = new MemoryStream(Fixture(false, StrokeEffects("CtrF")));
            var imported = new PsdTextMetadataReader().Read(stream);
            const string oldReason = "当前仅支持正常混合的单色外描边。";
            var oldResult = new PsdTextMetadataResult(PsdMetadataStatus.Partial, "旧诊断。",
                new Dictionary<int, PsdTextSource> { { SupportedLayer, imported.Sources[SupportedLayer] } },
                new Dictionary<int, string> { { RejectedLayer, oldReason } });
            var cache = ScriptableObject.CreateInstance<PsdTextMetadataAsset>();
            try
            {
                Initialize(cache, oldResult);
                var serialized = new SerializedObject(cache);
                serialized.FindProperty("_version").intValue = 4;
                ClearStrokePositions(serialized);
                serialized.ApplyModifiedPropertiesWithoutUndo();
                var cached = cache.Read();

                Assert.That(cached.Status, Is.EqualTo(PsdMetadataStatus.Partial));
                Assert.That(cached.Sources.Keys, Is.EquivalentTo(new[] { SupportedLayer }));
                Assert.That(cached.RejectedLayers[RejectedLayer], Is.EqualTo(oldReason));
                Assert.That(cached.Diagnostic, Does.Contain("旧诊断。").And.Contain("手动重新导入"));
                Initialize(cache, imported);
                var reimported = cache.Read();
                Assert.That(reimported.Status, Is.EqualTo(PsdMetadataStatus.Success), reimported.Diagnostic);
                Assert.That(reimported.RejectedLayers, Is.Empty);
                Assert.That(reimported.Sources[RejectedLayer].Spans.All(s => s.Style.StrokePosition == PsdTextStrokePosition.Center), Is.True);
            }
            finally { UnityEngine.Object.DestroyImmediate(cache); }
        }

        [TestCase(0)]
        [TestCase(99)]
        public void VersionFiveCacheRejectsPositiveWidthWithInvalidPosition(int position)
        {
            using var stream = new MemoryStream(Fixture(false, StrokeEffects("OutF")));
            var cache = ScriptableObject.CreateInstance<PsdTextMetadataAsset>();
            try
            {
                Initialize(cache, new PsdTextMetadataReader().Read(stream));
                var serialized = new SerializedObject(cache);
                var entries = serialized.FindProperty("_entries");
                for (int i = 0; i < entries.arraySize; i++)
                {
                    var spans = entries.GetArrayElementAtIndex(i).FindPropertyRelative("Spans");
                    for (int j = 0; j < spans.arraySize; j++)
                        spans.GetArrayElementAtIndex(j).FindPropertyRelative("StrokePosition").intValue = position;
                }
                serialized.ApplyModifiedPropertiesWithoutUndo();
                var result = cache.Read();

                Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Invalid));
                Assert.That(result.Sources, Is.Empty);
                Assert.That(result.Diagnostic, Does.Contain("重新导入"));
            }
            finally { UnityEngine.Object.DestroyImmediate(cache); }
        }

        private static void ClearStrokePositions(SerializedObject serialized)
        {
            // v4 没有位置字段，Unity 反序列化时缺省为枚举零值。
            var entries = serialized.FindProperty("_entries");
            for (int i = 0; i < entries.arraySize; i++)
            {
                var spans = entries.GetArrayElementAtIndex(i).FindPropertyRelative("Spans");
                for (int j = 0; j < spans.arraySize; j++)
                    spans.GetArrayElementAtIndex(j).FindPropertyRelative("StrokePosition").intValue = 0;
            }
        }

        [Test]
        public void CacheRejectsPartialStateWithoutIdentifiableRejectedLayers()
        {
            var cache = ScriptableObject.CreateInstance<PsdTextMetadataAsset>();
            try
            {
                Initialize(cache, new PsdTextMetadataResult(PsdMetadataStatus.Partial, "图层 ID 无法关联。"));
                var result = cache.Read();
                Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Invalid));
                Assert.That(result.Sources, Is.Empty);
                Assert.That(result.RejectedLayers, Is.Empty);
            }
            finally { UnityEngine.Object.DestroyImmediate(cache); }
        }

        [TestCase(RejectedLayer, "拒绝原因", true)]
        [TestCase(SupportedLayer, "拒绝原因", false)]
        [TestCase(RejectedLayer, " ", false)]
        public void CacheRejectsAmbiguousOrIncompleteRejectionRecords(int layerId, string reason, bool duplicate)
        {
            using var stream = new MemoryStream(Fixture(false));
            var cache = ScriptableObject.CreateInstance<PsdTextMetadataAsset>();
            try
            {
                Initialize(cache, new PsdTextMetadataReader().Read(stream));
                var serialized = new SerializedObject(cache);
                var entries = serialized.FindProperty("_rejectedLayers");
                entries.arraySize = duplicate ? 2 : 1;
                for (int i = 0; i < entries.arraySize; i++)
                {
                    var entry = entries.GetArrayElementAtIndex(i);
                    entry.FindPropertyRelative("Id").intValue = layerId;
                    entry.FindPropertyRelative("Reason").stringValue = reason;
                }
                serialized.ApplyModifiedPropertiesWithoutUndo();
                var result = cache.Read();

                Assert.That(result.Status, Is.EqualTo(PsdMetadataStatus.Invalid));
                Assert.That(result.Sources, Is.Empty);
                Assert.That(result.RejectedLayers, Is.Empty);
            }
            finally { UnityEngine.Object.DestroyImmediate(cache); }
        }

        private static void Initialize(PsdTextMetadataAsset asset, PsdTextMetadataResult result)
        {
            // 测试跨程序集调用导入器使用的同一缓存初始化入口，不扩大生产 API。
            typeof(PsdTextMetadataAsset).GetMethod("Initialize", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(asset, new object[] { result });
        }

        private static byte[] Fixture(bool large, byte[] layerEffects = null, string effectsBlock = "lfx2",
            bool legacyCompanion = false, byte[] secondText = null)
        {
            var text = secondText == null ? AuditedSingleLineText() : MultilineText(0, 0, true);
            var effects = layerEffects ?? Bytes(s =>
            {
                Number(s, 0); Number(s, 16);
                Descriptor(s, "Lefx", 2);
                Identifier(s, "masterFXSwitch"); Key(s, "bool"); Number(s, 1, 1);
                Identifier(s, "DrSh"); Key(s, "Objc");
                Descriptor(s, "DrSh", 1);
                Identifier(s, "enab"); Key(s, "bool"); Number(s, 1, 1);
            });
            var records = Bytes(s =>
            {
                Number(s, 2, 2);
                for (int i = 0; i < 2; i++)
                {
                    Raw(s, new byte[16]); Number(s, 0, 2);
                    Key(s, "8BIM"); Key(s, "norm"); Raw(s, new byte[] { 255, 0, 0, 0 });
                    var extra = Bytes(e =>
                    {
                        Number(e, 0); Number(e, 0); Raw(e, new byte[4]);
                        Block(e, "TySh", i == 1 && secondText != null ? secondText : text);
                        if (i == 1 && effects.Length != 0) Block(e, effectsBlock, effects);
                        if (i == 1 && legacyCompanion) Block(e, "lrFX", new byte[] { 0, 0, 0, 0 });
                        Block(e, "lyid", Bytes(id => Number(id, SupportedLayer + i)));
                    });
                    Number(s, extra.Length); Raw(s, extra);
                }
            });
            return Bytes(s =>
            {
                Key(s, "8BPS"); Number(s, large ? 2 : 1, 2); Raw(s, new byte[6]);
                Number(s, 3, 2); Number(s, 100); Number(s, 100); Number(s, 8, 2); Number(s, 3, 2);
                Number(s, 0); Number(s, 0);
                var mask = Bytes(m => { Number(m, records.Length, large ? 8 : 4); Raw(m, records); Number(m, 0); });
                Number(s, mask.Length, large ? 8 : 4); Raw(s, mask);
            });
        }

        private static byte[] AuditedSingleLineText()
        {
            // 效果测试继续复用已审计 PSD 的真实 TySh。
            var battle = File.ReadAllBytes(Battle);
            int offset = Find(battle, Encoding.ASCII.GetBytes("8BIMTySh"));
            int size = (battle[offset + 8] << 24) | (battle[offset + 9] << 16) | (battle[offset + 10] << 8) | battle[offset + 11];
            var text = new byte[size];
            Array.Copy(battle, offset + 12, text, 0, size);
            return text;
        }

        private static byte[] MultilineText(int firstType, int secondType, bool automatic,
            int secondAlignment = 2, string secondAutoLeading = "1.75", int secondSpaceAfter = 0)
        {
            string Paragraph(int mode, int alignment, string ratio, int spaceAfter) =>
                $"<< /ParagraphSheet << /DefaultStyleSheet 0 /Properties << /Justification {alignment} " +
                $"/LeadingType {mode} /AutoLeading {ratio} /SpaceAfter {spaceAfter} >> >> >>";

            // 用两个真实的段落记录表达点文本；\r 是 PSD 的段落分隔符。
            string engine = "<< /EngineDict << /Editor << /Text (A\\rB\\r) >> " +
                "/Rendered << /Shapes << /Children [ << /Cookie << /Photoshop << /ShapeType 0 >> >> >> ] >> >> " +
                $"/ParagraphRun << /RunLengthArray [ 2 2 ] /RunArray [ {Paragraph(firstType, 2, "1.75", 0)} " +
                $"{Paragraph(secondType, secondAlignment, secondAutoLeading, secondSpaceAfter)} ] >> " +
                "/StyleRun << /RunLengthArray [ 4 ] /RunArray [ << /StyleSheet << /StyleSheetData << " +
                $"/Font 0 /FontSize 22 /AutoLeading {(automatic ? "true" : "false")} /Leading 64 " +
                "/FillColor << /Type 1 /Values [ 1 1 1 1 ] >> >> >> >> ] >> >> " +
                "/ResourceDict << /FontSet [ << /Name (TOXIA) >> ] >> >>";

            return Bytes(s =>
            {
                Number(s, 1, 2);
                foreach (double value in new double[] { 1, 0, 0, 1, 32, 48 }) Double(s, value);
                Number(s, 50, 2); Number(s, 16); Descriptor(s, "TxLr", 3);
                Identifier(s, "Txt "); Key(s, "TEXT"); Number(s, 3); Raw(s, Encoding.BigEndianUnicode.GetBytes("A\rB"));
                var raw = Encoding.ASCII.GetBytes(engine);
                Identifier(s, "EngineData"); Key(s, "tdta"); Number(s, raw.Length); Raw(s, raw);
                Identifier(s, "bounds"); Key(s, "Objc"); Descriptor(s, "Rctn", 2);
                Unit(s, "Left", "#Pnt", 0); Unit(s, "Rght", "#Pnt", 22);
                Number(s, 1, 2); Number(s, 16); Descriptor(s, "warp", 1);
                Enumeration(s, "warpStyle", "warpNone"); Raw(s, new byte[16]);
            });
        }

        private static byte[] ArcText(double bend, double perspective, string orientation)
        {
            const string engine = "<< /EngineDict << /Editor << /Text (Arc\\r) >> " +
                "/Rendered << /Shapes << /Children [ << /Cookie << /Photoshop << /ShapeType 0 >> >> >> ] >> >> " +
                "/ParagraphRun << /RunLengthArray [ 4 ] /RunArray [ << /ParagraphSheet << /DefaultStyleSheet 0 /Properties << /Justification 2 >> >> >> ] >> " +
                "/StyleRun << /RunLengthArray [ 4 ] /RunArray [ << /StyleSheet << /StyleSheetData << " +
                "/Font 0 /FontSize 22 /FillColor << /Type 1 /Values [ 1 1 1 1 ] >> >> >> >> ] >> >> " +
                "/ResourceDict << /FontSet [ << /Name (TOXIA) >> ] >> >>";
            return Bytes(s =>
            {
                Number(s, 1, 2);
                double a = Math.Sqrt(0.99);
                foreach (double value in new[] { a, 0.1, -0.1, a, 32.0, 48.0 }) Double(s, value);
                Number(s, 50, 2); Number(s, 16); Descriptor(s, "TxLr", 3);
                Identifier(s, "Txt "); Key(s, "TEXT"); Number(s, 3); Raw(s, Encoding.BigEndianUnicode.GetBytes("Arc"));
                var raw = Encoding.ASCII.GetBytes(engine);
                Identifier(s, "EngineData"); Key(s, "tdta"); Number(s, raw.Length); Raw(s, raw);
                Identifier(s, "bounds"); Key(s, "Objc"); Descriptor(s, "Rctn", 4);
                Unit(s, "Left", "#Pnt", -25); Unit(s, "Rght", "#Pnt", 25);
                Unit(s, "Top ", "#Pnt", -18); Unit(s, "Btom", "#Pnt", 4);
                Number(s, 1, 2); Number(s, 16); Descriptor(s, "warp", 5);
                Enumeration(s, "warpStyle", "warpArc"); Enumeration(s, "warpRotate", orientation);
                Scalar(s, "warpValue", bend); Scalar(s, "warpPerspective", perspective); Scalar(s, "warpPerspectiveOther", 0);
                Raw(s, new byte[16]);
            });
        }

        private static byte[] StrokeEffects(string position, double width = 6, bool masterEnabled = true, bool enabled = true,
            int count = 1, string paint = "SClr", string blend = "Nrml", double scale = 100, double opacity = 40, string effectKey = "FrFX")
        {
            return Bytes(s =>
            {
                Number(s, 0); Number(s, 16);
                Descriptor(s, "Lefx", 3);
                Identifier(s, "masterFXSwitch"); Key(s, "bool"); Number(s, masterEnabled ? 1 : 0, 1);
                Unit(s, "Scl ", "#Prc", scale);
                Identifier(s, effectKey); Key(s, count == 1 ? "Objc" : "VlLs");
                if (count != 1) Number(s, count);
                for (int i = 0; i < count; i++)
                {
                    if (count != 1) Key(s, "Objc");
                    Descriptor(s, "FrFX", 8);
                    Identifier(s, "enab"); Key(s, "bool"); Number(s, enabled ? 1 : 0, 1);
                    Enumeration(s, "Styl", position);
                    Enumeration(s, "PntT", paint);
                    Enumeration(s, "Md  ", blend);
                    Unit(s, "Sz  ", "#Pxl", width);
                    Unit(s, "Opct", "#Prc", opacity);
                    Identifier(s, "Clr "); Key(s, "Objc"); Descriptor(s, "RGBC", 3);
                    Scalar(s, "Rd  ", 255); Scalar(s, "Grn ", 127.5); Scalar(s, "Bl  ", 63.75);
                    Identifier(s, "present"); Key(s, "bool"); Number(s, 1, 1);
                }
            });
        }

        private static void Enumeration(Stream stream, string key, string value)
        {
            Identifier(stream, key); Key(stream, "enum"); Identifier(stream, key); Identifier(stream, value);
        }

        private static void Unit(Stream stream, string key, string unit, double value)
        {
            Identifier(stream, key); Key(stream, "UntF"); Key(stream, unit); Double(stream, value);
        }

        private static void Scalar(Stream stream, string key, double value)
        {
            Identifier(stream, key); Key(stream, "doub"); Double(stream, value);
        }

        private static void Double(Stream stream, double value)
        {
            var bytes = BitConverter.GetBytes(value);
            if (BitConverter.IsLittleEndian) Array.Reverse(bytes);
            Raw(stream, bytes);
        }

        private static int Find(byte[] bytes, byte[] target)
        {
            for (int i = 0; i <= bytes.Length - target.Length; i++)
            {
                int j = 0;
                while (j < target.Length && bytes[i + j] == target[j]) j++;
                if (j == target.Length) return i;
            }
            throw new InvalidDataException("验证样本缺少 TySh。");
        }

        private static byte[] Bytes(Action<Stream> write)
        {
            using var stream = new MemoryStream();
            write(stream);
            return stream.ToArray();
        }

        private static void Number(Stream stream, long value, int size = 4)
        {
            for (int i = size - 1; i >= 0; i--) stream.WriteByte((byte)((ulong)value >> (i * 8)));
        }

        private static void Raw(Stream stream, byte[] bytes) => stream.Write(bytes, 0, bytes.Length);
        private static void Key(Stream stream, string key) => Raw(stream, Encoding.ASCII.GetBytes(key));
        private static void Identifier(Stream stream, string value) { Number(stream, value.Length); Key(stream, value); }
        private static void Descriptor(Stream stream, string type, int count) { Number(stream, 0); Identifier(stream, type); Number(stream, count); }

        private static void Block(Stream stream, string key, byte[] payload)
        {
            Key(stream, "8BIM"); Key(stream, key); Number(stream, payload.Length); Raw(stream, payload);
            if (payload.Length % 2 != 0) stream.WriteByte(0);
        }
    }
}
