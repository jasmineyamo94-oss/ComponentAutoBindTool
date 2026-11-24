using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageReuseAnalysisTests
    {
        private string _root;

        [SetUp]
        public void SetUp()
        {
            _root = "Assets/PsdUiWorkbench/Tests/ReuseAnalysis_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(_root));
        }

        [TearDown]
        public void TearDown()
        {
            PsdImageExportFaults.Inject = null;
            AssetDatabase.DeleteAsset(_root);
        }

        private string PathOf(string name) => _root + "/" + name + ".png";

        private void WritePng(string name, byte red, int width = 4, int height = 4)
        {
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, false, true);
            try
            {
                texture.SetPixels32(Enumerable.Repeat(new Color32(red, 81, 97, 255), width * height).ToArray());
                texture.Apply();
                File.WriteAllBytes(PathOf(name), texture.EncodeToPNG());
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
        }

        private Sprite Source(string name, byte red, int width = 4, int height = 4)
        {
            WritePng(name, red, width, height);
            string path = PathOf(name);
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.isReadable = false;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Sprite>(path);
        }

        private Sprite[] SourceSlices(byte[] reds)
        {
            int width = reds.Length * 4;
            var texture = new Texture2D(width, 4, TextureFormat.RGBA32, false, true);
            string path = PathOf("slices");
            try
            {
                var colors = new Color32[width * 4];
                for (int y = 0; y < 4; y++)
                for (int x = 0; x < width; x++) colors[y * width + x] = new Color32(reds[x / 4], 81, 97, 255);
                texture.SetPixels32(colors);
                texture.Apply();
                File.WriteAllBytes(path, texture.EncodeToPNG());
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.npotScale = TextureImporterNPOTScale.None;
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.isReadable = true;
            importer.SaveAndReimport();
            var imported = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            var sprites = new Sprite[reds.Length];
            try
            {
                for (int i = 0; i < sprites.Length; i++)
                    sprites[i] = Sprite.Create(imported, new Rect(i * 4, 0, 4, 4), new Vector2(0.5f, 0.5f),
                        100, 0, SpriteMeshType.FullRect);
                return sprites;
            }
            catch
            {
                foreach (var sprite in sprites) if (sprite != null) UnityEngine.Object.DestroyImmediate(sprite);
                throw;
            }
        }

        private PsdPrefabPlan Plan(Sprite primary, int count = 2)
        {
            string path = AssetDatabase.GetAssetPath(primary);
            if (string.IsNullOrEmpty(path)) path = AssetDatabase.GetAssetPath(primary.texture);
            return PsdPrefabPlanner.Build(new PsdDocumentSnapshot(
                AssetDatabase.AssetPathToGUID(path), 100, 100,
                Enumerable.Range(1, count).Select(id => new PsdNode(id, null, "EnergyIcon" + id,
                    false, true, true, false, id.ToString(), new PixelRect(id * 10, 7, 4, 4), id - 1)).ToArray()),
                new PsdVisibilityState());
        }

        private PsdImageExportOptions Options(int count = 2)
        {
            return new PsdImageExportOptions
            {
                ImageRoot = _root + "/NeverCreated/Images", CommonRoot = _root + "/NeverCreated/Common",
                DocumentFolder = "document",
                NodeSettings = new PsdImageExportState(Enumerable.Range(1, count).Select(id =>
                    new KeyValuePair<int, PsdImageNodeSettings>(id, new PsdImageNodeSettings("ui_icon_energy" + id))))
            };
        }

        private static void SetNode(PsdImageExportOptions options, int id, PsdImageNodeSettings settings)
        {
            var values = options.NodeSettings.Nodes.ToDictionary(pair => pair.Key, pair => pair.Value);
            values[id] = settings;
            options.NodeSettings = new PsdImageExportState(values);
        }

        private Dictionary<string, byte[]> Files() => Directory.GetFiles(_root, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.ReadAllBytes);

        private void AssertUnchanged(Dictionary<string, byte[]> before, PsdImageExportOptions options)
        {
            var after = Files();
            Assert.That(after.Keys, Is.EquivalentTo(before.Keys), "分析不能新增资产、索引、锁或日志");
            foreach (var pair in before) Assert.That(after[pair.Key], Is.EqualTo(pair.Value), pair.Key);
            Assert.That(Directory.Exists(options.ImageRoot), Is.False);
            Assert.That(Directory.Exists(options.CommonRoot), Is.False);
        }

        [Test]
        public void VerifiedManualCommonPngWinsOverSamePsdDefaultWithoutWritingSettings()
        {
            var first = Source("first", 47);
            var second = Source("second", 47);
            AssetDatabase.CreateFolder(_root, "Shared");
            var fixtureSource = Source("fixture", 48);
            var options = Options();
            options.CommonRoot = _root + "/Shared";
            using (var fixture = PsdImageExportSession.Prepare(Plan(fixtureSource, 1), _ => fixtureSource, options))
            {
                Assert.That(AssetDatabase.CopyAsset(fixture.Assets[1].AssetPath, options.CommonRoot + "/reusable.png"), Is.True);
            }
            var common = AssetDatabase.LoadAssetAtPath<Sprite>(options.CommonRoot + "/reusable.png");
            Assert.That(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(common, out string guid, out long _), Is.True);
            using var analysis = PsdImageReuseAnalysisSession.Analyze(Plan(first), options, id => id == "1" ? first : second);
            Assert.That(analysis.ReviewPlan.Groups.Single().RecommendedSourceId, Is.EqualTo(1));
            Assert.That(analysis.GetCandidates(2).Single().Similarity.SuggestReuse, Is.True);
            var draft = new PsdImageReviewDraft();
            draft.Bind(analysis.ReviewPlan, options, analysis.ReviewPlan.Images.Keys.SelectMany(analysis.GetCandidates));
            Assert.That(draft.SpecialOf(2)?.SourceAssetGuid, Is.EqualTo(guid));
            Assert.That(draft.Confirm(options).Get(2).VisualReuse?.SourceAssetGuid, Is.EqualTo(guid));
            Assert.That(options.NodeSettings.Nodes.Values.All(value => value.VisualReuse == null), Is.True);
        }

        [Test]
        public void CrossNameSuggestionsUseOriginalPngWithoutWritingAssets()
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options();
            var before = Files();
            PsdImageExportFaults.Inject = (boundary, path) => Assert.Fail("分析触发了写入边界：" + boundary);
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first), options, id => id == "1" ? first : second))
            {
                Assert.That(session.ReviewPlan.Comparison(1, 2).IsCandidate, Is.True);
                Assert.That(session.ReviewPlan.Comparison(1, 2).PerceptualMeanAbsoluteError, Is.EqualTo(1d / 1020).Within(0.0000001));
                Assert.That(session.ReviewPlan.Groups.Any(group => group.MemberIds.Contains(1) && group.MemberIds.Contains(2)), Is.True);
                Assert.That(session.ReviewPlan.TargetIds, Is.EquivalentTo(new[] { 1, 2 }));
                session.Revalidate(options);
            }
            AssertUnchanged(before, options);
        }

        [TestCase(16, 6144L)]
        [TestCase(32, 30720L)]
        public void LargerFingerprintPoliciesCompareActualSizeAndChargeAdditionalMetadata(int size, long additionalBytes)
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options();
            var before = Files();
            long baseline;
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first), options, id => id == "1" ? first : second))
                baseline = session.RetainedMetadataBytes;
            options.SimilarityFingerprintSize = size;
            options.SimilarityThreshold = 0;
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first), options, id => id == "1" ? first : second))
            {
                var result = session.ReviewPlan.Comparison(1, 2);
                Assert.That(result.PerceptualMeanAbsoluteError, Is.EqualTo(1d / 1020).Within(0.0000001));
                Assert.That(result.FingerprintSize, Is.EqualTo(size));
                Assert.That(result.Threshold, Is.Zero);
                Assert.That(result.SuggestReuse, Is.False);
                Assert.That(session.ReviewPlan.Groups, Is.Empty);
                Assert.That(session.RetainedMetadataBytes - baseline, Is.EqualTo(additionalBytes));
                session.Revalidate(options);
            }
            long retained = PsdImageExportSession.MaximumRetainedPixelBytes - baseline;
            Assert.Throws<InvalidOperationException>(() => PsdImageReuseAnalysisSession.Analyze(
                Plan(first), options, id => id == "1" ? first : second, otherRetainedBytes: retained));
            AssertUnchanged(before, options);
        }

        [TestCase(float.NaN, 8)]
        [TestCase(float.PositiveInfinity, 8)]
        [TestCase(-0.01f, 8)]
        [TestCase(1.01f, 8)]
        [TestCase(0.04f, 0)]
        [TestCase(0.04f, 2)]
        [TestCase(0.04f, 12)]
        [TestCase(0.04f, 64)]
        public void InvalidSimilarityPolicyIsRejectedBeforeResolvingAnyImages(float threshold, int size)
        {
            var source = Source("first", 47);
            var options = Options();
            options.SimilarityThreshold = threshold;
            options.SimilarityFingerprintSize = size;
            var before = Files();
            Assert.Throws<ArgumentOutOfRangeException>(() => PsdImageReuseAnalysisSession.Analyze(
                Plan(source), options, _ => throw new InvalidOperationException("非法策略不能开始解码")));
            AssertUnchanged(before, options);
        }

        [Test]
        public void StrictThresholdRebuildsSameNameDefaultAsSeparateWithoutPersistingOldSuggestion()
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options();
            SetNode(options, 2, new PsdImageNodeSettings("ui_icon_energy1"));
            var draft = new PsdImageReviewDraft();
            var before = Files();
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first), options, id => id == "1" ? first : second))
            {
                Assert.That(session.ReviewPlan.Groups.Single().DefaultAction, Is.EqualTo(PsdImageReuseReviewAction.Reuse));
                draft.Bind(session.ReviewPlan, options);
                Assert.That(draft.SourceOf(2), Is.EqualTo(1));
            }
            options.SimilarityThreshold = 0;
            draft.ResetUnconfirmedSuggestions(options);
            Assert.That(draft.AnalysisDependencies, Is.Empty);
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first), options, id => id == "1" ? first : second,
                draftReferences: draft.AnalysisDependencies))
            {
                Assert.That(session.ReviewPlan.Comparison(1, 2).SuggestReuse, Is.False);
                Assert.That(session.ReviewPlan.Groups.Single().DefaultAction, Is.EqualTo(PsdImageReuseReviewAction.Separate));
                draft.Bind(session.ReviewPlan, options);
                Assert.That(draft.SourceOf(1), Is.Null);
                Assert.That(draft.SourceOf(2), Is.Null);
                Assert.That(draft.HasUnresolvedRelationships, Is.False);
                Assert.That(options.NodeSettings.Get(2).VisualReuse, Is.Null);
            }
            AssertUnchanged(before, options);
        }

        [Test]
        public void ManualDraftDependencySurvivesPolicyChangeWithoutExpandingExportTargets()
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options(3);
            var draft = new PsdImageReviewDraft();
            var before = Files();
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first, 3), options,
                id => id == "1" ? first : second, new[] { 1, 2 }))
            {
                draft.Bind(session.ReviewPlan, options);
                Assert.That(draft.SetSource(2, 1), Is.True);
            }
            options.SimilarityThreshold = 0;
            options.SimilarityFingerprintSize = 32;
            draft.ResetUnconfirmedSuggestions(options);
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first, 3), options,
                id => id == "1" ? first : id == "2" ? second : throw new InvalidOperationException("无关节点不应读取"),
                new[] { 2 }, draftReferences: draft.AnalysisDependencies))
            {
                Assert.That(session.ReviewPlan.Images.Keys, Is.EquivalentTo(new[] { 1, 2 }));
                Assert.That(session.ReviewPlan.TargetIds, Is.EqualTo(new[] { 2 }));
                Assert.That(session.ReviewPlan.Comparison(1, 2).SuggestReuse, Is.False);
                draft.Bind(session.ReviewPlan, options);
                Assert.That(draft.SourceOf(2), Is.EqualTo(1));
                Assert.That(draft.HasUnresolvedRelationships, Is.False);
                Assert.That(draft.Confirm(options).Get(2).VisualReuse.SourceId, Is.EqualTo(1));
                Assert.That(options.NodeSettings.Get(2).VisualReuse, Is.Null);
                session.Revalidate(options);
            }
            AssertUnchanged(before, options);
        }

        [Test]
        public void AnalysisReadsExternalPngBytesInsteadOfStaleImportedPixels()
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            WritePng("first", 129);
            var options = Options();
            var before = Files();
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first), options, id => id == "1" ? first : second))
            {
                var expected = new PsdImagePixels(4, 4,
                    Enumerable.Range(0, 16).SelectMany(_ => new byte[] { 129, 81, 97, 255 }).ToArray());
                Assert.That(session.ReviewPlan.Images[1].Fingerprint, Is.EqualTo(PsdImageFingerprint.Compute(expected, default, false)));
                Assert.That(session.ReviewPlan.Comparison(1, 2).IsCandidate, Is.False);
                Assert.That(session.ReviewPlan.Groups, Is.Empty);
            }
            AssertUnchanged(before, options);
        }

        [Test]
        public void IdenticalPixelsStillProduceSuggestionsRequiringReview()
        {
            var first = Source("first", 47);
            var second = Source("second", 47);
            var options = Options();
            var before = Files();
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first), options, id => id == "1" ? first : second))
            {
                Assert.That(session.ReviewPlan.Comparison(1, 2).PerceptualMeanAbsoluteError, Is.Zero);
                Assert.That(session.ReviewPlan.Comparison(1, 2).SuggestReuse, Is.True);
                Assert.That(session.ReviewPlan.Groups.Single().MemberIds, Is.EquivalentTo(new[] { 1, 2 }));
                Assert.That(options.NodeSettings.Get(2).VisualReuse, Is.Null, "分析建议不能代替人工确认");
            }
            AssertUnchanged(before, options);
        }

        [Test]
        public void IncompatibleOriginalSizesAreNotComparedAsCandidates()
        {
            var first = Source("first", 47);
            var second = Source("second", 48, 4, 8);
            var options = Options();
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first), options, id => id == "1" ? first : second))
            {
                Assert.That(session.ReviewPlan.Images[1].Compatible(session.ReviewPlan.Images[2]), Is.False);
                Assert.That(session.ReviewPlan.Comparison(1, 2), Is.Null);
                Assert.That(session.ReviewPlan.Groups, Is.Empty);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void CancelBeforeOrAfterDecodeLeavesNoFiles(bool afterDecode)
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options();
            var before = Files();
            Assert.Throws<OperationCanceledException>(() => PsdImageReuseAnalysisSession.Analyze(Plan(first), options,
                id => id == "1" ? first : second, cancel: (message, progress) => !afterDecode || progress >= 0.35f));
            AssertUnchanged(before, options);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ExternalSourceOrTargetPixelChangesInvalidateWithoutReimport(bool sourceChanged)
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options();
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first), options, id => id == "1" ? first : second))
            {
                WritePng(sourceChanged ? "first" : "second", 129);
                var before = Files();
                Assert.Throws<InvalidOperationException>(() => session.Revalidate(options));
                Assert.Throws<InvalidOperationException>(() => session.Revalidate(options), "校验失败的会话不能再次应用");
                AssertUnchanged(before, options);
            }
        }

        [Test]
        public void RawFileSignatureIsRecheckedEvenWhenLengthAndTimestampMatch()
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options();
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first), options, id => id == "1" ? first : second))
            {
                string path = PathOf("second");
                DateTime stamp = File.GetLastWriteTimeUtc(path);
                byte[] bytes = File.ReadAllBytes(path);
                bytes[bytes.Length - 1] ^= 1;
                File.WriteAllBytes(path, bytes);
                File.SetLastWriteTimeUtc(path, stamp);
                var before = Files();
                Assert.Throws<InvalidOperationException>(() => session.Revalidate(options));
                AssertUnchanged(before, options);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ImporterOrMetaChangesInvalidateEvenWhenPngPixelsDoNotChange(bool changeMeta)
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options();
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first), options, id => id == "1" ? first : second))
            {
                if (changeMeta) File.AppendAllText(PathOf("second") + ".meta", "\n");
                else
                {
                    var importer = (TextureImporter)AssetImporter.GetAtPath(PathOf("second"));
                    importer.sRGBTexture = !importer.sRGBTexture;
                }
                var before = Files();
                Assert.Throws<InvalidOperationException>(() => session.Revalidate(options));
                AssertUnchanged(before, options);
            }
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        [TestCase(5)]
        [TestCase(6)]
        [TestCase(7)]
        [TestCase(8)]
        [TestCase(9)]
        [TestCase(10)]
        [TestCase(11)]
        [TestCase(12)]
        public void EntireOptionsSnapshotMustMatchAtApply(int changedSetting)
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options();
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first), options, id => id == "1" ? first : second))
            {
                var current = options.Snapshot();
                switch (changedSetting)
                {
                    case 0: current.UsePng = false; break;
                    case 1: current.Deduplicate = false; break;
                    case 2: current.AutoNineSlice = true; break;
                    case 3: current.AllowUnverifiedEffects = true; break;
                    case 4: current.ImageRoot += "Changed"; break;
                    case 5: current.CommonRoot += "Changed"; break;
                    case 6: current.DocumentFolder += "Changed"; break;
                    case 7: current.ReadOnlyCommonRoots = new[] { _root + "/External" }; break;
                    case 8: current.PromoteManagedResources = false; break;
                    case 9: SetNode(current, 2, new PsdImageNodeSettings("ui_icon_energy2", PsdImageNineSliceMode.Manual, new PsdImageBorder(1, 1, 1, 1))); break;
                    case 10: SetNode(current, 999, new PsdImageNodeSettings("ui_icon_outside")); break;
                    case 11: current.SimilarityThreshold = 0; break;
                    case 12: current.SimilarityFingerprintSize = 16; break;
                }
                var before = Files();
                Assert.Throws<InvalidOperationException>(() => session.Revalidate(current));
                AssertUnchanged(before, options);
            }
        }

        [Test]
        public void SnapshotReturnedToCallerCannotMutateFrozenOptions()
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options();
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first), options, id => id == "1" ? first : second))
            {
                session.Snapshot.AutoNineSlice = true;
                var current = options.Snapshot();
                current.AutoNineSlice = true;
                Assert.Throws<InvalidOperationException>(() => session.Revalidate(current));
            }
        }

        [Test]
        public void UnrelatedOutOfScopeImagesAreNeverResolvedOrRead()
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options(3);
            var before = Files();
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first, 3), options,
                id => id == "1" ? first : id == "2" ? second : throw new InvalidOperationException("无关节点不应读取"), new[] { 1, 2 }))
            {
                Assert.That(session.ReviewPlan.Images.Keys, Is.EquivalentTo(new[] { 1, 2 }));
                session.Revalidate(options);
            }
            AssertUnchanged(before, options);
        }

        [Test]
        public void SameNameMembersOutsideSelectionAreIncludedButNotMadeTargets()
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options(3);
            SetNode(options, 3, new PsdImageNodeSettings("UI_ICON_ENERGY1"));
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first, 3), options,
                id => id == "1" ? first : id == "3" ? second : throw new InvalidOperationException("无关节点不应读取"), new[] { 1 }))
            {
                Assert.That(session.ReviewPlan.Images.Keys, Is.EquivalentTo(new[] { 1, 3 }));
                Assert.That(session.ReviewPlan.TargetIds, Is.EqualTo(new[] { 1 }));
                Assert.That(session.ReviewPlan.Comparison(1, 3).IsCandidate, Is.True);
            }
        }

        [Test]
        public void ExistingSourceDependencyDoesNotExpandTargetIdsOrAddCrossNameSuggestions()
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var third = Source("third", 49);
            var options = Options(3);
            string sourceFingerprint = PsdImageFingerprint.Compute(new PsdImagePixels(4, 4,
                Enumerable.Repeat(new byte[] { 47, 81, 97, 255 }, 16).SelectMany(pixel => pixel).ToArray()), default, false);
            string targetFingerprint = PsdImageFingerprint.Compute(new PsdImagePixels(4, 4,
                Enumerable.Repeat(new byte[] { 48, 81, 97, 255 }, 16).SelectMany(pixel => pixel).ToArray()), default, false);
            SetNode(options, 2, new PsdImageNodeSettings("ui_icon_energy2", visualReuse:
                new PsdImageVisualReuse(1, sourceFingerprint, targetFingerprint)));
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first, 3), options,
                id => id == "1" ? first : id == "2" ? second : third, new[] { 2, 3 }))
            {
                Assert.That(session.ReviewPlan.Images.Keys, Is.EquivalentTo(new[] { 1, 2, 3 }));
                Assert.That(session.ReviewPlan.TargetIds, Is.EquivalentTo(new[] { 2, 3 }));
                Assert.That(session.ReviewPlan.Comparison(1, 2), Is.Not.Null);
                Assert.That(session.ReviewPlan.Comparison(2, 3).IsCandidate, Is.True);
                Assert.That(session.ReviewPlan.Comparison(1, 3), Is.Null, "范围外依赖不参与无关系的跨名发现");
                session.Revalidate(options);
            }
        }

        [Test]
        public void ExistingIncomingDependencyIsIncludedForSafeRelationshipReview()
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options(3);
            SetNode(options, 3, new PsdImageNodeSettings("ui_icon_energy3", visualReuse:
                new PsdImageVisualReuse(1, new string('a', 64), new string('b', 64))));
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first, 3), options,
                id => id == "1" ? first : id == "3" ? second : throw new InvalidOperationException("无关节点不应读取"), new[] { 1 }))
            {
                Assert.That(session.ReviewPlan.Images.Keys, Is.EquivalentTo(new[] { 1, 3 }));
                Assert.That(session.ReviewPlan.TargetIds, Is.EqualTo(new[] { 1 }));
                Assert.That(session.ReviewPlan.Groups.Any(group => group.MemberIds.Contains(3)), Is.True);
            }
        }

        [Test]
        public void ReviewRejectsConflictingBordersForOneSharedLocalSpriteBeforeSaving()
        {
            var sprites = new[] { Source("square", 47, 16, 16), Source("wide", 47, 32, 16), Source("tall", 47, 16, 32) };
            var options = Options(sprites.Length);
            var plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(AssetDatabase.AssetPathToGUID(PathOf("square")),
                200, 200, sprites.Select((sprite, index) => new PsdNode(index + 1, null, "Panel" + index, false,
                    true, true, false, index.ToString(), new PixelRect(0, 0, sprite.rect.width, sprite.rect.height), index))),
                new PsdVisibilityState());
            using var analysis = PsdImageReuseAnalysisSession.Analyze(plan, options, id => sprites[int.Parse(id)]);
            var wide = analysis.GetCandidates(2).Single(candidate => candidate.Reuse.SourceId == 1);
            var tall = analysis.GetCandidates(3).Single(candidate => candidate.Reuse.SourceId == 1);
            Assert.That(wide.Reuse.ReuseBorder, Is.Not.EqualTo(tall.Reuse.ReuseBorder));
            var draft = new PsdImageReviewDraft();
            draft.Bind(analysis.ReviewPlan, options, analysis.ReviewPlan.Images.Keys.SelectMany(analysis.GetCandidates));
            Assert.That(draft.SetSpecial(wide), Is.True);
            Assert.That(draft.SetSpecial(tall), Is.False);
            Assert.That(draft.CandidateSelectionIssue(tall), Does.Contain("不同的九宫格 Border"));
            var saved = draft.Confirm(options);
            Assert.That(saved.Get(2).VisualReuse, Is.EqualTo(wide.Reuse));
            Assert.That(saved.Get(3).VisualReuse, Is.Null);
        }

        [Test]
        public void ParentTextureBudgetAndFullSourcePngAreCountedBeforeDecode()
        {
            var first = Source("first", 47, 64, 64);
            var options = Options();
            var plan = Plan(first);
            var before = Files();
            long retained = PsdImageExportSession.MaximumRetainedPixelBytes - 10000;
            Assert.Throws<InvalidOperationException>(() => PsdImageDecodeService.Read(plan, plan.Nodes.First(node => node.IsImage),
                options, _ => first, retained));
            Assert.Throws<InvalidOperationException>(() => PsdImageReuseAnalysisSession.Analyze(plan, options,
                _ => first, new[] { 1 }, otherRetainedBytes: retained));
            AssertUnchanged(before, options);
        }

        [Test]
        public void RevalidationRejectsAChangedParentDocumentAndCannotBeReused()
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options();
            bool current = true;
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first), options,
                id => id == "1" ? first : second, isCurrent: () => current))
            {
                current = false;
                Assert.Throws<OperationCanceledException>(() => session.Revalidate(options));
                current = true;
                Assert.Throws<InvalidOperationException>(() => session.Revalidate(options));
            }
        }

        [Test]
        public void TooManyComparisonsFailClosedInsteadOfReturningPartialSuggestions()
        {
            var sources = SourceSlices(Enumerable.Range(1, 143).Select(value => (byte)value).ToArray());
            try
            {
                var options = Options(sources.Length);
                var before = Files();
                Assert.Throws<InvalidOperationException>(() => PsdImageReuseAnalysisSession.Analyze(
                    Plan(sources[0], sources.Length), options, id => sources[int.Parse(id) - 1]));
                AssertUnchanged(before, options);
            }
            finally { foreach (var sprite in sources) UnityEngine.Object.DestroyImmediate(sprite); }
        }

        [TestCase(64)]
        [TestCase(300)]
        public void HundredsOfIdenticalImagesRemainReviewableWithinTheFingerprintComparisonLimit(int count)
        {
            var source = Source("first", 47);
            var options = Options(count);
            var before = Files();
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(source, count), options, _ => source))
            {
                Assert.That(session.ReviewPlan.Groups.Single().MemberIds.Count, Is.EqualTo(count));
                Assert.That(session.ReviewPlan.Comparison(1, count).PerceptualMeanAbsoluteError, Is.Zero);
                Assert.That(options.NodeSettings.Get(count).VisualReuse, Is.Null);
                session.Revalidate(options);
            }
            AssertUnchanged(before, options);
        }

        [Test]
        public void HundredsOfImagesCompareCachedFingerprintsWithoutRepeatedPairDecoding()
        {
            const int count = 300;
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options(count);
            var before = Files();
            int reads = 0;
            Func<string, Sprite> resolve = id =>
            {
                if (++reads > count * 2)
                    throw new InvalidOperationException("成员不应为每一对节点反复解码。");
                return int.Parse(id) <= count / 2 ? first : second;
            };
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first, count), options, resolve))
            {
                Assert.That(reads, Is.EqualTo(count), "首次分析每张图只解析一次，不为每对重新解码");
                Assert.That(session.ReviewPlan.Groups.Single().MemberIds.Count, Is.EqualTo(count));
                Assert.That(session.ReviewPlan.Comparison(150, 300).SuggestReuse, Is.True);
                Assert.That(session.ReviewPlan.Comparison(2, 151).PerceptualMeanAbsoluteError, Is.EqualTo(1d / 1020).Within(0.0000001));
                session.Revalidate(options);
                Assert.That(reads, Is.EqualTo(count * 2), "来源复核仍需逐张重新读取");
            }
            AssertUnchanged(before, options);
        }

        [Test]
        public void ExcessiveMappedRelationshipsFailBeforeReturningAnyReviewPlan()
        {
            const int count = 640;
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options(count);
            var before = Files();
            Assert.Throws<InvalidOperationException>(() => PsdImageReuseAnalysisSession.Analyze(Plan(first, count),
                options, id => int.Parse(id) <= count / 2 ? first : second));
            AssertUnchanged(before, options);
        }

        [Test]
        public void RetainedRelationshipMetadataIsIncludedInRevalidationBudget()
        {
            var first = Source("first", 47);
            var second = Source("second", 48);
            var options = Options();
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(first), options, id => id == "1" ? first : second))
            {
                long retained = PsdImageExportSession.MaximumRetainedPixelBytes - session.RetainedMetadataBytes + 1;
                var before = Files();
                Assert.Throws<InvalidOperationException>(() => session.Revalidate(options, retained));
                AssertUnchanged(before, options);
            }
        }

        [Test]
        public void MissingHistoricalSourceRemainsVisibleWithoutReadingUnrelatedImages()
        {
            var source = Source("first", 47);
            var options = Options(3);
            SetNode(options, 1, new PsdImageNodeSettings("ui_icon_energy1", visualReuse:
                new PsdImageVisualReuse(999, new string('a', 64), new string('b', 64))));
            using (var session = PsdImageReuseAnalysisSession.Analyze(Plan(source, 3), options,
                id => id == "1" ? source : throw new InvalidOperationException("无关节点不应读取"), new[] { 1 }))
            {
                Assert.That(session.ReviewPlan.Images.Keys, Is.EqualTo(new[] { 1 }));
                Assert.That(session.ReviewPlan.Groups.SelectMany(group => group.MemberIds), Does.Contain(1));
                Assert.That(session.ReviewPlan.TargetIds, Is.EqualTo(new[] { 1 }));
            }
        }
    }
}
