using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageReviewDraftTests
    {
        private static PsdImageExportOptions Options(int count = 4) => new PsdImageExportOptions
        {
            NodeSettings = new PsdImageExportState(Enumerable.Range(1, count).Select(id =>
                new KeyValuePair<int, PsdImageNodeSettings>(id, new PsdImageNodeSettings("ui_icon_item_" + id,
                    PsdImageNineSliceMode.Manual, new PsdImageBorder(1, 1, 1, 1)))))
        };

        private static PsdImageReuseReviewPlan Plan(PsdImageExportOptions options, char fingerprint = 'a')
        {
            var ids = options.NodeSettings.Nodes.Keys.OrderBy(id => id).ToArray();
            var images = ids.Select(id => new PsdImageReviewImage(id, "Icon", options.NodeSettings.Get(id).ResourceName,
                8, 8, 8, 8, new PsdImageBorder(1, 1, 1, 1), true, new string(fingerprint, 64))).ToArray();
            var pixels = new PsdImagePixels(1, 1, new byte[] { 20, 30, 40, 255 });
            var fingerprintValues = PsdImageSimilarityEvaluator.ComputePerceptualFingerprint(pixels, options.SimilarityFingerprintSize);
            var comparison = PsdImageSimilarityEvaluator.EvaluateFingerprints(fingerprintValues, fingerprintValues,
                options.SimilarityThreshold, options.SimilarityFingerprintSize);
            var pairs = ids.SelectMany((first, index) => ids.Skip(index + 1).Select(second =>
                new PsdImageReviewComparison(first, second, comparison)));
            return PsdImageReuseReviewPlanner.Build(images, pairs, options, ids);
        }

        private static PsdImageReuseCandidate AssetCandidate(PsdImageReuseReviewPlan plan, int id, string name,
            bool isPublic = true, PsdImageBorder? border = null, bool upgrade = false, bool localDifference = false,
            string promotion = "")
        {
            var first = new float[8 * 8 * 4];
            var second = (float[])first.Clone();
            if (localDifference) second[0] = 1;
            var score = PsdImageSimilarityEvaluator.EvaluateFingerprints(first, second, 0.02f, 8);
            var reuse = new PsdImageVisualReuse(new string(name[0], 32), 21300000, new string('f', 64),
                plan.Images[id].Fingerprint, "file|import", border);
            return new PsdImageReuseCandidate(id, reuse, score, name, "Assets/Images/" + name + ".png",
                promotion, upgrade, isPublicSource: isPublic);
        }

        [Test]
        public void OverallMatchAloneDoesNotMakeCommonAnAutomaticChoice()
        {
            var options = Options(2);
            var plan = Plan(options);
            var publicCandidate = AssetCandidate(plan, 2, "a", localDifference: true);
            var foreign = AssetCandidate(plan, 2, "b", isPublic: false, promotion: "Assets/Shared/b.png");
            var draft = new PsdImageReviewDraft();
            Assert.That(publicCandidate.Similarity.IsCandidate, Is.True);
            Assert.That(publicCandidate.Similarity.SuggestReuse, Is.False);
            draft.Bind(plan, options, new[] { publicCandidate, foreign });
            Assert.That(draft.Confirm(options).Get(2).VisualReuse?.SourceId, Is.EqualTo(1));
        }

        [Test]
        public void DirectCommonTakesPriorityOverSliceAndSliceRequiresExplicitConfirmation()
        {
            var options = Options(2);
            var plan = Plan(options);
            var sliced = AssetCandidate(plan, 2, "a", border: new PsdImageBorder(1, 0, 1, 0));
            var direct = AssetCandidate(plan, 2, "b");
            var previewOnly = AssetCandidate(plan, 2, "c", border: new PsdImageBorder(1, 0, 1, 0), upgrade: true);
            var draft = new PsdImageReviewDraft();
            draft.Bind(plan, options, new[] { sliced, direct, previewOnly });
            Assert.That(draft.Confirm(options).Get(2).VisualReuse, Is.EqualTo(direct.Reuse));
            draft.Bind(plan, options, new[] { previewOnly });
            Assert.That(draft.DefaultCandidateOf(2), Is.Null);
            draft.Bind(plan, options, new[] { previewOnly, sliced });
            Assert.That(draft.DefaultCandidateOf(2), Is.SameAs(sliced));
            Assert.That(draft.Confirm(options).Get(2).VisualReuse, Is.Null);
            Assert.That(draft.SetSpecial(sliced), Is.True);
            draft.ResetUnconfirmedSuggestions(options);
            draft.Bind(plan, options, new[] { sliced, direct });
            Assert.That(draft.Confirm(options).Get(2).VisualReuse, Is.EqualTo(sliced.Reuse));
        }

        [Test]
        public void SavedAndManualSourcesCanBeSwitchedWithoutAllowingAReferenceChain()
        {
            var options = Options(2);
            var plan = Plan(options);
            var sourceCommon = AssetCandidate(plan, 1, "a");
            var targetCommon = AssetCandidate(plan, 2, "a");
            SetSavedSource(1, sourceCommon.Reuse);
            var alternate = AssetCandidate(plan, 2, "b", isPublic: false);
            var localReuse = new PsdImageVisualReuse(1, plan.Images[1].Fingerprint, plan.Images[2].Fingerprint,
                new PsdImageBorder(1, 0, 1, 0));
            var local = new PsdImageReuseCandidate(2, localReuse, targetCommon.Similarity, "Unlock", "", "", false);
            var all = new[] { sourceCommon, targetCommon, alternate, local };
            var draft = new PsdImageReviewDraft();
            draft.Bind(plan, options, all);
            Assert.That(draft.CandidateSelectionIssue(local), Does.Contain("Unlock 正在引用"));
            Assert.That(draft.SetSpecial(local), Is.False);
            Assert.That(draft.SpecialOf(2), Is.EqualTo(targetCommon.Reuse));
            Assert.That(draft.SetSpecial(alternate), Is.True);
            draft.Bind(plan, options, all);
            Assert.That(draft.SpecialOf(2), Is.EqualTo(alternate.Reuse));
            Assert.That(draft.ClearSpecial(1), Is.True);
            Assert.That(draft.CandidateSelectionIssue(local), Is.Empty);
            Assert.That(draft.SetSpecial(local), Is.True);
            Assert.That(draft.SetSpecial(targetCommon), Is.True);
            Assert.That(draft.Confirm(options).Get(1).VisualReuse, Is.Null);
            Assert.That(draft.Confirm(options).Get(2).VisualReuse, Is.EqualTo(targetCommon.Reuse));

            void SetSavedSource(int id, PsdImageVisualReuse reuse)
            {
                options.NodeSettings = new PsdImageExportState(options.NodeSettings.Nodes.Select(pair =>
                    new KeyValuePair<int, PsdImageNodeSettings>(pair.Key, pair.Key != id ? pair.Value :
                        new PsdImageNodeSettings(pair.Value.ResourceName, pair.Value.NineSliceMode, pair.Value.Border, reuse))));
            }
        }

        [Test]
        public void DefaultProposalIsLocalUntilConfirmationAndKeepsNamesAndManualBorder()
        {
            var options = Options();
            var before = options.NodeSettings;
            var draft = new PsdImageReviewDraft();
            draft.Bind(Plan(options), options);
            Assert.That(options.NodeSettings, Is.SameAs(before));
            Assert.That(options.NodeSettings.Get(2).VisualReuse, Is.Null);
            var confirmed = draft.Confirm(options);
            Assert.That(confirmed.Get(2).VisualReuse.SourceId, Is.EqualTo(1));
            Assert.That(confirmed.Get(2).ResourceName, Is.EqualTo("ui_icon_item_2"));
            Assert.That(confirmed.Get(2).Border, Is.EqualTo(new PsdImageBorder(1, 1, 1, 1)));
            Assert.That(options.NodeSettings.Get(2).VisualReuse, Is.Null);
        }

        [Test]
        public void StricterPolicyDropsUnconfirmedReuseBeforeBuildingAnalysisDependencies()
        {
            var options = Options(2);
            var images = Enumerable.Range(1, 2).Select(id => new PsdImageReviewImage(id, "Icon",
                options.NodeSettings.Get(id).ResourceName, 8, 8, 8, 8, new PsdImageBorder(1, 1, 1, 1),
                true, new string((char)('a' + id), 64))).ToArray();
            var first = new PsdImagePixels(1, 1, new byte[] { 20, 30, 40, 255 });
            var second = new PsdImagePixels(1, 1, new byte[] { 21, 30, 40, 255 });
            var draft = new PsdImageReviewDraft();
            Func<PsdImageReuseReviewPlan> analyze = () => PsdImageReuseReviewPlanner.Build(images,
                new[] { new PsdImageReviewComparison(1, 2, PsdImageSimilarityEvaluator.EvaluateFingerprints(
                    PsdImageSimilarityEvaluator.ComputePerceptualFingerprint(first),
                    PsdImageSimilarityEvaluator.ComputePerceptualFingerprint(second),
                    options.SimilarityThreshold, options.SimilarityFingerprintSize)) }, options, new[] { 1, 2 },
                draft.AnalysisDependencies);
            draft.Bind(analyze(), options);
            Assert.That(draft.SourceOf(2), Is.EqualTo(1));
            options.SimilarityThreshold = 0;
            draft.ResetUnconfirmedSuggestions(options);
            Assert.That(draft.Plan, Is.Null);
            Assert.That(draft.AnalysisDependencies, Is.Empty, "旧自动建议不能强行成为新策略的显式依赖");
            Assert.That(draft.SourceOf(2), Is.Null);
            draft.Bind(analyze(), options);
            Assert.That(draft.Plan.Groups, Is.Empty);
            Assert.That(draft.Confirm(options).Get(2).VisualReuse, Is.Null);
            Assert.That(options.NodeSettings.Get(2).VisualReuse, Is.Null);
        }

        [Test]
        public void PolicyResetKeepsManualSourceIndependenceNamesAndBorderAcrossReanalysis()
        {
            var options = Options(3);
            var initial = Plan(options);
            var draft = new PsdImageReviewDraft();
            draft.Bind(initial, options);
            Assert.That(draft.SetSource(3, null), Is.True);
            Assert.That(draft.ChooseGroupSource(2), Is.True);
            options.NodeSettings = new PsdImageExportState(options.NodeSettings.Nodes.Select(pair =>
                new KeyValuePair<int, PsdImageNodeSettings>(pair.Key, pair.Key != 3 ? pair.Value :
                    new PsdImageNodeSettings("ui_icon_manual", PsdImageNineSliceMode.Manual, new PsdImageBorder(2, 1, 1, 1)))));
            options.SimilarityThreshold = 0;
            options.SimilarityFingerprintSize = 16;
            draft.ResetUnconfirmedSuggestions(options);
            Assert.That(draft.AnalysisDependencies.Select(item => item.NodeId), Is.EqualTo(new[] { 1 }));
            Assert.That(draft.SourceOf(1), Is.EqualTo(2));
            var strict = PsdImageReuseReviewPlanner.Build(initial.Images.Values,
                Array.Empty<PsdImageReviewComparison>(), options, new[] { 1, 2, 3 }, draft.AnalysisDependencies);
            draft.Bind(strict, options);
            Assert.That(draft.Confirm(options).Get(1).VisualReuse.SourceId, Is.EqualTo(2));
            options.SimilarityThreshold = 0.04f;
            draft.ResetUnconfirmedSuggestions(options);
            draft.Bind(Plan(options), options);
            var confirmed = draft.Confirm(options);
            Assert.That(confirmed.Get(1).VisualReuse.SourceId, Is.EqualTo(2));
            Assert.That(confirmed.Get(2).VisualReuse, Is.Null);
            Assert.That(confirmed.Get(3).VisualReuse, Is.Null);
            Assert.That(confirmed.Get(3).ResourceName, Is.EqualTo("ui_icon_manual"));
            Assert.That(confirmed.Get(3).Border, Is.EqualTo(new PsdImageBorder(2, 1, 1, 1)));
            Assert.That(confirmed.Get(3).NineSliceMode, Is.EqualTo(PsdImageNineSliceMode.Manual));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PolicyResetKeepsManualRelationshipRootIndependentWhenNewDefaultChanges(bool savedRelationship)
        {
            var options = Options(3);
            var pixels = Enumerable.Range(1, 3).ToDictionary(id => id, id => new PsdImagePixels(16, 16,
                Enumerable.Range(0, 256).SelectMany(index => new byte[]
                {
                    (byte)(id == 1 ? 100 : id == 2 ? (index % 2 == 0 ? 0 : 200) : (index % 2 == 0 ? 50 : 150)),
                    30, 40, 255
                }).ToArray()));
            var images = pixels.Select(pair => new PsdImageReviewImage(pair.Key, "Icon",
                options.NodeSettings.Get(pair.Key).ResourceName, 16, 16, 16, 16, new PsdImageBorder(1, 1, 1, 1),
                true, PsdImageFingerprint.Compute(pair.Value, new PsdImageBorder(1, 1, 1, 1), true))).ToArray();
            var draft = new PsdImageReviewDraft();
            Func<PsdImageReuseReviewPlan> analyze = () =>
            {
                var fingerprints = pixels.ToDictionary(pair => pair.Key,
                    pair => PsdImageSimilarityEvaluator.ComputePerceptualFingerprint(pair.Value, options.SimilarityFingerprintSize));
                var pairs = Enumerable.Range(1, 3).SelectMany(first => Enumerable.Range(first + 1, 3 - first)
                    .Select(second => new PsdImageReviewComparison(first, second,
                        PsdImageSimilarityEvaluator.EvaluateFingerprints(fingerprints[first], fingerprints[second],
                            options.SimilarityThreshold, options.SimilarityFingerprintSize))));
                return PsdImageReuseReviewPlanner.Build(images, pairs, options, new[] { 1, 2, 3 }, draft.AnalysisDependencies);
            };
            var initial = analyze();
            Assert.That(initial.Groups.Single().RecommendedSourceId, Is.EqualTo(1));
            draft.Bind(initial, options);
            Assert.That(draft.SetSource(2, 1), Is.True);
            if (savedRelationship)
            {
                Assert.That(draft.SetSource(3, null), Is.True);
                options.NodeSettings = draft.Confirm(options);
                draft = new PsdImageReviewDraft();
                draft.Bind(initial, options);
            }
            options.SimilarityFingerprintSize = 16;
            options.SimilarityThreshold = 0.06f;
            draft.ResetUnconfirmedSuggestions(options);
            var changed = analyze();
            Assert.That(changed.Groups.Single().RecommendedSourceId, Is.EqualTo(3));
            draft.Bind(changed, options);
            Assert.That(draft.SourceOf(1), Is.Null, "人工引用的独立根不能被新默认推荐吞并");
            Assert.That(draft.SourceOf(2), Is.EqualTo(1));
            Assert.That(draft.HasUnresolvedRelationships, Is.False);
            var confirmed = draft.Confirm(options);
            Assert.That(confirmed.Get(1).VisualReuse, Is.Null);
            Assert.That(confirmed.Get(2).VisualReuse.SourceId, Is.EqualTo(1));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FreshDraftPreservesSavedSourceAgainstNewDefaultWithoutHidingSavedChains(bool savedChain)
        {
            var options = Options(3);
            options.SimilarityFingerprintSize = 16;
            options.SimilarityThreshold = 0.015f;
            var pixels = new[] { 20, 40, 30 }.Select(red => new PsdImagePixels(8, 8,
                Enumerable.Range(0, 64).SelectMany(_ => new byte[] { (byte)red, 30, 40, 255 }).ToArray())).ToArray();
            var border = new PsdImageBorder(1, 1, 1, 1);
            var images = pixels.Select((value, index) => new PsdImageReviewImage(index + 1, "Icon",
                options.NodeSettings.Get(index + 1).ResourceName, 8, 8, 8, 8, border, true,
                PsdImageFingerprint.Compute(value, border, true))).ToArray();
            options.NodeSettings = new PsdImageExportState(options.NodeSettings.Nodes.Select(pair =>
                new KeyValuePair<int, PsdImageNodeSettings>(pair.Key, new PsdImageNodeSettings(pair.Value.ResourceName,
                    pair.Value.NineSliceMode, pair.Value.Border, pair.Key == 2
                        ? new PsdImageVisualReuse(1, images[0].Fingerprint, images[1].Fingerprint)
                        : pair.Key == 1 && savedChain ? new PsdImageVisualReuse(3, images[2].Fingerprint, images[0].Fingerprint) : null))));
            var fingerprints = pixels.Select(value => PsdImageSimilarityEvaluator.ComputePerceptualFingerprint(value, 16)).ToArray();
            var comparisons = Enumerable.Range(0, 3).SelectMany(first => Enumerable.Range(first + 1, 2 - first)
                .Select(second => new PsdImageReviewComparison(first + 1, second + 1,
                    PsdImageSimilarityEvaluator.EvaluateFingerprints(fingerprints[first], fingerprints[second], 0.015f, 16))));
            var plan = PsdImageReuseReviewPlanner.Build(images, comparisons, options, new[] { 1, 2, 3 });
            Assert.That(plan.Groups.Single().RecommendedSourceId, Is.EqualTo(3));
            var draft = new PsdImageReviewDraft();
            draft.Bind(plan, options);
            Assert.That(draft.SourceOf(2), Is.EqualTo(1));
            if (savedChain)
            {
                Assert.That(draft.SourceOf(1), Is.EqualTo(3));
                Assert.That(draft.IsBlocked(2), Is.True, "历史非法引用链不能通过来源预置被掩盖");
                Assert.Throws<InvalidOperationException>(() => draft.Confirm(options));
            }
            else
            {
                Assert.That(draft.SourceOf(1), Is.Null);
                Assert.That(draft.HasUnresolvedRelationships, Is.False);
                Assert.That(draft.Confirm(options).Get(2).VisualReuse, Is.EqualTo(options.NodeSettings.Get(2).VisualReuse));
            }
        }

        [Test]
        public void PolicyResetPreservesSavedManualRelationshipEvenWithoutAnyNewRecommendation()
        {
            var options = Options(2);
            var draft = new PsdImageReviewDraft();
            var initial = Plan(options);
            draft.Bind(initial, options);
            options.NodeSettings = draft.Confirm(options);
            draft = new PsdImageReviewDraft();
            draft.Bind(initial, options);
            options.SimilarityThreshold = 0;
            options.SimilarityFingerprintSize = 32;
            draft.ResetUnconfirmedSuggestions(options);
            Assert.That(draft.AnalysisDependencies.Single().SourceId, Is.EqualTo(1));
            var strict = PsdImageReuseReviewPlanner.Build(initial.Images.Values,
                Array.Empty<PsdImageReviewComparison>(), options, new[] { 1, 2 }, draft.AnalysisDependencies);
            Assert.That(strict.Groups.Single().RecommendedSourceId, Is.Null);
            draft.Bind(strict, options);
            Assert.That(draft.HasUnresolvedRelationships, Is.False);
            var confirmed = draft.Confirm(options);
            Assert.That(confirmed.Get(2).VisualReuse, Is.EqualTo(options.NodeSettings.Get(2).VisualReuse));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PolicyResetDoesNotEraseSavedRelationshipInvalidation(bool changeBorder)
        {
            var options = Options(2);
            var draft = new PsdImageReviewDraft();
            var initial = Plan(options);
            draft.Bind(initial, options);
            options.NodeSettings = draft.Confirm(options);
            var images = initial.Images.Values.Select(image => image.Id != 2 ? image :
                new PsdImageReviewImage(image.Id, image.Name, image.ResourceName, 8, 8, 8, 8,
                    changeBorder ? new PsdImageBorder(2, 1, 1, 1) : image.Border, true,
                    changeBorder ? image.Fingerprint : new string('b', 64))).ToArray();
            var changed = PsdImageReuseReviewPlanner.Build(images, Array.Empty<PsdImageReviewComparison>(), options, new[] { 1, 2 });
            draft.Bind(changed, options);
            Assert.That(draft.IsBlocked(2), Is.True);
            options.SimilarityThreshold = 0;
            draft.ResetUnconfirmedSuggestions(options);
            Assert.That(draft.IsBlocked(2), Is.True);
            draft.Bind(changed, options);
            Assert.Throws<InvalidOperationException>(() => draft.Confirm(options));
        }

        [Test]
        public void ChangingSourceDoesNotReabsorbExplicitlyIndependentMemberAfterReanalysis()
        {
            var options = Options();
            var draft = new PsdImageReviewDraft();
            draft.Bind(Plan(options), options);
            Assert.That(draft.SetSource(3, null), Is.True);
            Assert.That(draft.ChooseGroupSource(2), Is.True);
            draft.Bind(Plan(options), options);
            var confirmed = draft.Confirm(options);
            Assert.That(confirmed.Get(3).VisualReuse, Is.Null);
            Assert.That(confirmed.Get(2).VisualReuse, Is.Null);
            Assert.That(confirmed.Get(1).VisualReuse.SourceId, Is.EqualTo(2));
            Assert.That(confirmed.Get(4).VisualReuse.SourceId, Is.EqualTo(2));
        }

        [Test]
        public void ExplicitIndependenceSurvivesGroupDisappearingAndReappearing()
        {
            var options = Options(2);
            var initial = Plan(options);
            var draft = new PsdImageReviewDraft();
            draft.Bind(initial, options);
            Assert.That(draft.SeparateGroup(1), Is.True);
            var images = initial.Images.Values.Select(image => image.Id == 2
                ? new PsdImageReviewImage(image.Id, image.Name, image.ResourceName, 8, 8, 8, 8,
                    new PsdImageBorder(2, 1, 1, 1), true, new string('b', 64)) : image).ToArray();
            var disappeared = PsdImageReuseReviewPlanner.Build(images,
                Array.Empty<PsdImageReviewComparison>(), options, new[] { 1, 2 });
            Assert.That(disappeared.Groups, Is.Empty);
            draft.Bind(disappeared, options);
            draft.Bind(initial, options);
            var confirmed = draft.Confirm(options);
            Assert.That(confirmed.Get(1).VisualReuse, Is.Null);
            Assert.That(confirmed.Get(2).VisualReuse, Is.Null, "边界恢复不能重新吞回用户已分开的节点");
        }

        [Test]
        public void NewlyIncludedMembersNeverReferenceAnExistingReferenceByDefault()
        {
            var initial = Options(2);
            var draft = new PsdImageReviewDraft();
            draft.Bind(Plan(initial), initial);
            Assert.That(draft.ChooseGroupSource(2), Is.True);
            var expanded = Options(4);
            draft.Bind(Plan(expanded), expanded);
            var confirmed = draft.Confirm(expanded);
            Assert.That(confirmed.Get(1).VisualReuse.SourceId, Is.EqualTo(2));
            Assert.That(confirmed.Get(2).VisualReuse, Is.Null);
            Assert.That(confirmed.Get(3).VisualReuse, Is.Null);
            Assert.That(confirmed.Get(4).VisualReuse, Is.Null);
        }

        [Test]
        public void GroupCanHaveTwoIndependentSourcesAndRejectsReferenceChains()
        {
            var options = Options();
            var draft = new PsdImageReviewDraft();
            draft.Bind(Plan(options), options);
            Assert.That(draft.SeparateGroup(1), Is.True);
            Assert.That(draft.SetSource(2, 1), Is.True);
            Assert.That(draft.SetSource(4, 3), Is.True);
            Assert.That(draft.SetSource(3, 1), Is.False, "被引用的来源不能成为引用链中间节点");
            Assert.That(draft.SetSource(1, 2), Is.False);
            var confirmed = draft.Confirm(options);
            Assert.That(confirmed.Get(2).VisualReuse.SourceId, Is.EqualTo(1));
            Assert.That(confirmed.Get(4).VisualReuse.SourceId, Is.EqualTo(3));
            Assert.That(confirmed.Get(1).VisualReuse, Is.Null);
            Assert.That(confirmed.Get(3).VisualReuse, Is.Null);
        }

        [Test]
        public void FingerprintChangeBlocksOldDecisionsUntilExplicitlyReviewed()
        {
            var options = Options(2);
            var draft = new PsdImageReviewDraft();
            draft.Bind(Plan(options), options);
            draft.Bind(Plan(options, 'b'), options);
            Assert.That(draft.IsBlocked(2), Is.True);
            Assert.Throws<InvalidOperationException>(() => draft.Confirm(options));
            Assert.That(draft.SetSource(2, 1), Is.True);
            var confirmed = draft.Confirm(options);
            Assert.That(confirmed.Get(2).VisualReuse.SourceFingerprint, Is.EqualTo(new string('b', 64)));
        }

        [Test]
        public void StalePersistedFingerprintsCannotBeSilentlyReplacedByDefaultSuggestion()
        {
            var options = Options(2);
            options.NodeSettings = new PsdImageExportState(options.NodeSettings.Nodes.Select(pair =>
                new KeyValuePair<int, PsdImageNodeSettings>(pair.Key, pair.Key == 1 ? pair.Value :
                    new PsdImageNodeSettings(pair.Value.ResourceName, pair.Value.NineSliceMode, pair.Value.Border,
                        new PsdImageVisualReuse(1, new string('c', 64), new string('c', 64))))));
            var draft = new PsdImageReviewDraft();
            draft.Bind(Plan(options), options);
            Assert.That(draft.IsBlocked(2), Is.True);
            Assert.Throws<InvalidOperationException>(() => draft.Confirm(options));
            Assert.That(draft.SetSource(2, null), Is.True);
            draft.Bind(Plan(options), options);
            Assert.That(draft.Confirm(options).Get(2).VisualReuse, Is.Null);
        }
    }
}
