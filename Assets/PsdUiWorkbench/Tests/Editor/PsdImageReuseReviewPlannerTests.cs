using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageReuseReviewPlannerTests
    {
        private static readonly string FirstFingerprint = new string('a', 64);
        private static readonly string SecondFingerprint = new string('b', 64);

        [Test]
        public void SameNameConflictIsReviewableWithoutAnySimilarityAndBuildDoesNotApplyIt()
        {
            var options = new PsdImageExportOptions();
            var first = Describe(1, "ui_icon_energy", FirstFingerprint);
            var second = Describe(2, "UI_ICON_ENERGY", SecondFingerprint);

            var plan = PsdImageReuseReviewPlanner.Build(new[] { first, second },
                Array.Empty<PsdImageReviewComparison>(), options, new[] { 1 });

            Assert.That(plan.Groups.Count, Is.EqualTo(1));
            Assert.That(plan.Groups[0].MemberIds, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(plan.Groups[0].DefaultAction, Is.EqualTo(PsdImageReuseReviewAction.Separate));
            Assert.That(plan.Groups[0].RecommendedSourceId, Is.Null);
            Assert.That(options.NodeSettings.Nodes, Is.Empty);
        }
        [Test]
        public void TransitiveSimilarityDoesNotAuthorizeAnUncomparedSource()
        {
            var images = new[]
            {
                Describe(1, "ui_icon_energy", FirstFingerprint),
                Describe(2, "ui_icon_charge", SecondFingerprint),
                Describe(3, "ui_icon_spark", new string('c', 64)),
                Describe(4, "ui_icon_star", new string('d', 64))
            };
            var plan = PsdImageReuseReviewPlanner.Build(images,
                new[] { Compare(1, 2), Compare(2, 3), Compare(3, 4) }, new PsdImageExportOptions(), new[] { 1, 2, 3, 4 });

            Assert.That(plan.Groups.Count, Is.EqualTo(1));
            Assert.That(plan.Groups[0].MemberIds, Is.EqualTo(new[] { 1, 2, 3, 4 }));
            Assert.That(plan.Groups[0].RecommendedSourceId, Is.Null);
            Assert.That(plan.Groups[0].DefaultAction, Is.EqualTo(PsdImageReuseReviewAction.Separate));
            Assert.That(plan.Comparison(1, 4), Is.Null);
        }

        [Test]
        public void RecommendationUsesDirectMaeMatchesAndIsStableAcrossEnumerationOrder()
        {
            var images = new[]
            {
                Describe(10, "ui_icon_energy", FirstFingerprint),
                Describe(20, "ui_icon_charge", SecondFingerprint),
                Describe(30, "ui_icon_spark", new string('c', 64))
            };
            var pairs = new[] { Compare(10, 20), Compare(20, 30), Compare(10, 30, 255) };
            var options = new PsdImageExportOptions();
            var first = PsdImageReuseReviewPlanner.Build(images, pairs, options, new[] { 30, 10, 20 });
            var reversed = PsdImageReuseReviewPlanner.Build(images.Reverse(), pairs.Reverse(), options, new[] { 20, 10, 30 });

            Assert.That(first.Groups[0].RecommendedSourceId, Is.EqualTo(20),
                "最小 ID 并不能直接严格匹配所有成员，不能借传递相似成为来源。");
            Assert.That(first.Groups[0].DefaultAction, Is.EqualTo(PsdImageReuseReviewAction.Reuse));
            Assert.That(reversed.Groups[0].RecommendedSourceId, Is.EqualTo(20));
            Assert.That(reversed.Groups[0].Key, Is.EqualTo(first.Groups[0].Key));
            Assert.That(reversed.Groups[0].MemberIds, Is.EqualTo(new[] { 10, 20, 30 }));
            Assert.That(first.Comparison(30, 10).SuggestReuse, Is.False);
            Assert.That(options.NodeSettings.Nodes, Is.Empty);
        }

        [Test]
        public void LowestIdIsTheStableSourceWhenEveryMemberDirectlyMatches()
        {
            var plan = PsdImageReuseReviewPlanner.Build(
                new[] { Describe(20, "ui_icon_charge", SecondFingerprint), Describe(10, "ui_icon_energy", FirstFingerprint) },
                new[] { Compare(20, 10) }, new PsdImageExportOptions(), new[] { 20, 10 });

            Assert.That(plan.Groups[0].RecommendedSourceId, Is.EqualTo(10));
        }

        [Test]
        public void CrossNameCandidatesCannotPullNonExportTargetsIntoReview()
        {
            var plan = PsdImageReuseReviewPlanner.Build(
                new[] { Describe(1, "ui_icon_energy", FirstFingerprint), Describe(2, "ui_icon_charge", SecondFingerprint) },
                new[] { Compare(1, 2) }, new PsdImageExportOptions(), new[] { 1 });

            Assert.That(plan.Groups, Is.Empty);
            Assert.That(plan.TargetIds, Is.EqualTo(new[] { 1 }));
        }

        [Test]
        public void IdenticalPixelsRequireMaeComparisonAndExplicitReview()
        {
            var plan = PsdImageReuseReviewPlanner.Build(new[]
            {
                Describe(1, "ui_icon_energy", FirstFingerprint),
                Describe(2, "ui_icon_charge", FirstFingerprint),
                Describe(3, "ui_icon_star", SecondFingerprint)
            }, new[] { Compare(1, 2, 0) }, new PsdImageExportOptions(), new[] { 1, 2, 3 });

            Assert.That(plan.Groups.Count, Is.EqualTo(1));
            Assert.That(plan.Groups[0].MemberIds, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(plan.Groups[0].RecommendedSourceId, Is.EqualTo(1));
            Assert.Throws<InvalidOperationException>(() => PsdImageReuseReviewPlanner.Apply(plan, new PsdImageExportOptions(),
                Array.Empty<PsdImageReuseReviewDecision>()));
        }

        [Test]
        public void EqualIntegrityFingerprintsNeverCreateUncomparedSimilarityEdges()
        {
            var plan = PsdImageReuseReviewPlanner.Build(new[]
            {
                Describe(1, "ui_icon_energy", FirstFingerprint),
                Describe(2, "ui_icon_charge", FirstFingerprint),
                Describe(3, "ui_icon_star", FirstFingerprint)
            }, new[] { Compare(1, 2) }, new PsdImageExportOptions(), new[] { 1, 2, 3 });
            Assert.That(plan.Groups.Count, Is.EqualTo(1));
            Assert.That(plan.Groups[0].MemberIds, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(plan.Comparison(1, 3), Is.Null);
        }

        [Test]
        public void SameNameEqualBytesStillRequireReviewAndExplicitSharedSource()
        {
            var options = new PsdImageExportOptions();
            var plan = PsdImageReuseReviewPlanner.Build(new[]
            {
                Describe(1, "ui_icon_energy", FirstFingerprint),
                Describe(2, "ui_icon_energy", FirstFingerprint)
            }, Array.Empty<PsdImageReviewComparison>(), options, new[] { 1, 2 });
            Assert.That(plan.Groups.Count, Is.EqualTo(1));
            Assert.That(plan.Groups[0].RecommendedSourceId, Is.Null);
            Assert.Throws<InvalidOperationException>(() => PsdImageReuseReviewPlanner.Apply(plan, options,
                new[] { Decide(1), Decide(2) }));
            var after = PsdImageReuseReviewPlanner.Apply(plan, options, new[] { Decide(1), Decide(2, 1) });
            Assert.That(after.Get(2).VisualReuse.SourceId, Is.EqualTo(1));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        [TestCase(4)]
        [TestCase(5)]
        public void ReuseRejectsEveryOriginalAndProcessedGeometryMismatch(int mismatch)
        {
            var first = Describe(1, "ui_icon_energy", FirstFingerprint);
            var second = Describe(2, "ui_icon_energy", FirstFingerprint,
                mismatch == 0 ? 2000 : 1000, mismatch == 1 ? 2 : 1,
                mismatch == 2 ? 500 : 1000, mismatch == 3 ? 2 : 1,
                mismatch == 4 ? new PsdImageBorder(1, 0, 0, 0) : default, mismatch == 5);
            var options = new PsdImageExportOptions();
            var plan = PsdImageReuseReviewPlanner.Build(new[] { first, second },
                new[] { Compare(1, 2) }, options, new[] { 1, 2 });

            Assert.That(first.Compatible(second), Is.False);
            Assert.That(first.EqualsImage(second), Is.False);
            Assert.That(plan.Groups[0].RecommendedSourceId, Is.Null);
            Assert.Throws<InvalidOperationException>(() => PsdImageReuseReviewPlanner.Apply(plan, options,
                new[] { Decide(1), Decide(2, 1) }));
            Assert.That(options.NodeSettings.Nodes, Is.Empty);
        }

        [Test]
        public void ApplyStampsExactFingerprintsWithoutCopyingSourceLogicalNameOrChangingOtherNodes()
        {
            var border = new PsdImageBorder(1, 0, 0, 0);
            var original = new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
            {
                [1] = new PsdImageNodeSettings("ui_icon_energy", PsdImageNineSliceMode.Manual, border),
                [2] = new PsdImageNodeSettings("ui_icon_charge", PsdImageNineSliceMode.Manual, border),
                [9] = new PsdImageNodeSettings("隐藏配置", PsdImageNineSliceMode.Disabled)
            });
            var options = new PsdImageExportOptions { NodeSettings = original };
            var plan = PsdImageReuseReviewPlanner.Build(new[]
            {
                Describe(1, "ui_icon_energy", FirstFingerprint, border: border, sliced: true),
                Describe(2, "ui_icon_charge", SecondFingerprint, border: border, sliced: true)
            }, new[] { Compare(1, 2) }, options, new[] { 1, 2 });

            var after = PsdImageReuseReviewPlanner.Apply(plan, options, new[] { Decide(1), Decide(2, 1) });

            Assert.That(after.Get(2).ResourceName, Is.EqualTo("ui_icon_charge"));
            Assert.That(after.Get(2).NineSliceMode, Is.EqualTo(PsdImageNineSliceMode.Manual));
            Assert.That(after.Get(2).Border, Is.EqualTo(border));
            Assert.That(after.Get(2).VisualReuse.SourceId, Is.EqualTo(1));
            Assert.That(after.Get(2).VisualReuse.SourceFingerprint, Is.EqualTo(FirstFingerprint));
            Assert.That(after.Get(2).VisualReuse.TargetFingerprint, Is.EqualTo(SecondFingerprint));
            Assert.That(after.Get(9), Is.SameAs(original.Get(9)));
            Assert.That(after.Nodes.Count, Is.EqualTo(3));
            Assert.That(options.NodeSettings, Is.SameAs(original));
            Assert.That(original.Get(2).VisualReuse, Is.Null);
        }

        [Test]
        public void SameNameDifferentPixelsRequireReuseOrExplicitNameOverride()
        {
            var options = new PsdImageExportOptions();
            var plan = PsdImageReuseReviewPlanner.Build(
                new[] { Describe(1, "ui_icon_energy", FirstFingerprint), Describe(2, "ui_icon_energy", SecondFingerprint) },
                Array.Empty<PsdImageReviewComparison>(), options, new[] { 1, 2 });
            var independent = new[] { Decide(1), Decide(2) };

            Assert.Throws<InvalidOperationException>(() => PsdImageReuseReviewPlanner.Apply(plan, options, independent));
            var renamed = PsdImageReuseReviewPlanner.Apply(plan, options, independent,
                new Dictionary<int, string> { [2] = "ui_icon_charge" });
            Assert.That(renamed.Get(2).ResourceName, Is.EqualTo("ui_icon_charge"));
            Assert.That(renamed.Get(2).VisualReuse, Is.Null);

            var reused = PsdImageReuseReviewPlanner.Apply(plan, options, new[] { Decide(1), Decide(2, 1) });
            Assert.That(reused.Get(2).VisualReuse.SourceId, Is.EqualTo(1),
                "用户明确确认的同名图片可复用，不要求先通过算法推荐。");
            Assert.That(options.NodeSettings.Nodes, Is.Empty);
        }

        [Test]
        public void ReusedTargetValidatesSourceEffectiveNameButRetainsItsOwnLogicalName()
        {
            var options = new PsdImageExportOptions
            {
                NodeSettings = new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
                {
                    [1] = new PsdImageNodeSettings("ui_icon_energy"),
                    [2] = new PsdImageNodeSettings("未命名图层")
                })
            };
            var plan = PsdImageReuseReviewPlanner.Build(
                new[] { Describe(1, "ui_icon_energy", FirstFingerprint), Describe(2, "未命名图层", SecondFingerprint) },
                new[] { Compare(1, 2) }, options, new[] { 2, 1 });

            var after = PsdImageReuseReviewPlanner.Apply(plan, options, new[] { Decide(1), Decide(2, 1) });

            Assert.That(after.Get(2).ResourceName, Is.EqualTo("未命名图层"));
            Assert.That(after.Get(2).VisualReuse.SourceId, Is.EqualTo(1));
        }

        [Test]
        public void ActualTargetsStillNeedValidNamesWhenNoReviewGroupExists()
        {
            var options = new PsdImageExportOptions();
            var plan = PsdImageReuseReviewPlanner.Build(new[] { Describe(1, "EnergyIcon", FirstFingerprint) },
                Array.Empty<PsdImageReviewComparison>(), options, new[] { 1 });

            Assert.That(plan.Groups, Is.Empty);
            Assert.Throws<InvalidOperationException>(() => PsdImageReuseReviewPlanner.Apply(plan, options,
                Array.Empty<PsdImageReuseReviewDecision>()));
            var after = PsdImageReuseReviewPlanner.Apply(plan, options, Array.Empty<PsdImageReuseReviewDecision>(),
                new Dictionary<int, string> { [1] = "ui_icon_energy" });
            Assert.That(after.Get(1).ResourceName, Is.EqualTo("ui_icon_energy"));
        }

        [Test]
        public void MissingHistoricalSourceIsShownAndCanBeClearedWithoutInventingAnImage()
        {
            var options = new PsdImageExportOptions
            {
                NodeSettings = new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
                {
                    [2] = new PsdImageNodeSettings("ui_icon_charge", visualReuse:
                        new PsdImageVisualReuse(99, FirstFingerprint, SecondFingerprint))
                })
            };
            var plan = PsdImageReuseReviewPlanner.Build(new[] { Describe(2, "ui_icon_charge", SecondFingerprint) },
                Array.Empty<PsdImageReviewComparison>(), options, new[] { 2 });

            Assert.That(plan.Groups.Count, Is.EqualTo(1));
            Assert.That(plan.Groups[0].MemberIds, Is.EqualTo(new[] { 2 }));
            Assert.That(plan.Groups[0].Summary, Does.Contain("99"),
                "来源不存在时，审核界面仍需能够显示该历史来源 ID。");
            Assert.That(plan.Groups[0].RecommendedSourceId, Is.Null);
            var after = PsdImageReuseReviewPlanner.Apply(plan, options, new[] { Decide(2) });
            Assert.That(after.Get(2).VisualReuse, Is.Null);
            Assert.That(after.Get(2).ResourceName, Is.EqualTo("ui_icon_charge"));
            Assert.That(options.NodeSettings.Get(2).VisualReuse.SourceId, Is.EqualTo(99));
        }

        [Test]
        public void HistoricalReuseIsNotSilentlyOverwrittenAndCanBeExplicitlyRefreshed()
        {
            var original = new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
            {
                [1] = new PsdImageNodeSettings("ui_icon_energy"),
                [2] = new PsdImageNodeSettings("ui_icon_charge", visualReuse:
                    new PsdImageVisualReuse(1, new string('c', 64), SecondFingerprint))
            });
            var options = new PsdImageExportOptions { NodeSettings = original };
            var plan = PsdImageReuseReviewPlanner.Build(
                new[] { Describe(1, "ui_icon_energy", FirstFingerprint), Describe(2, "ui_icon_charge", SecondFingerprint) },
                Array.Empty<PsdImageReviewComparison>(), options, new[] { 2 });

            Assert.That(plan.Groups[0].MemberIds, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(plan.Groups[0].DefaultAction, Is.EqualTo(PsdImageReuseReviewAction.Separate));
            var refreshed = PsdImageReuseReviewPlanner.Apply(plan, options, new[] { Decide(1), Decide(2, 1) });
            Assert.That(refreshed.Get(2).VisualReuse.SourceFingerprint, Is.EqualTo(FirstFingerprint));
            Assert.That(original.Get(2).VisualReuse.SourceFingerprint, Is.EqualTo(new string('c', 64)));
        }

        [Test]
        public void ExplicitlyPreservingAValidHistoricalRecordDoesNotChangeIt()
        {
            var original = new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
            {
                [1] = new PsdImageNodeSettings("ui_icon_energy"),
                [2] = new PsdImageNodeSettings("ui_icon_charge", visualReuse:
                    new PsdImageVisualReuse(1, FirstFingerprint, SecondFingerprint))
            });
            var options = new PsdImageExportOptions { NodeSettings = original };
            var plan = PsdImageReuseReviewPlanner.Build(
                new[] { Describe(1, "ui_icon_energy", FirstFingerprint), Describe(2, "ui_icon_charge", SecondFingerprint) },
                Array.Empty<PsdImageReviewComparison>(), options, new[] { 2 });

            Assert.That(PsdImageReuseReviewPlanner.Apply(plan, options, new[] { Decide(1), Decide(2, 1) }),
                Is.EqualTo(original));
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        [TestCase(3)]
        public void MissingDuplicateUnknownAndSelfDecisionsAreRejectedAtomically(int invalidCase)
        {
            var options = new PsdImageExportOptions();
            var original = options.NodeSettings;
            var plan = TwoImagePlan(options);
            var decisions = invalidCase == 0 ? new[] { Decide(1) } :
                invalidCase == 1 ? new[] { Decide(1), Decide(1), Decide(2, 1) } :
                invalidCase == 2 ? new[] { Decide(1), Decide(2, 99) } :
                new[] { Decide(1), Decide(2, 2) };

            Assert.Throws<InvalidOperationException>(() => PsdImageReuseReviewPlanner.Apply(plan, options, decisions));
            Assert.That(options.NodeSettings, Is.SameAs(original));
            Assert.That(original.Nodes, Is.Empty);
        }

        [Test]
        public void DecisionsForUnreviewedNodesAreRejected()
        {
            var options = new PsdImageExportOptions();
            var plan = TwoImagePlan(options);

            Assert.Throws<InvalidOperationException>(() => PsdImageReuseReviewPlanner.Apply(plan, options,
                new[] { Decide(1), Decide(2, 1), Decide(9) }));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ChainsAndCyclesAreRejectedEvenWhenEveryIndividualPairIsCompatible(bool cycle)
        {
            var options = new PsdImageExportOptions();
            var images = new[]
            {
                Describe(1, "ui_icon_energy", FirstFingerprint),
                Describe(2, "ui_icon_charge", SecondFingerprint),
                Describe(3, "ui_icon_star", new string('c', 64))
            };
            var plan = PsdImageReuseReviewPlanner.Build(images,
                new[] { Compare(1, 2), Compare(2, 3) }, options, new[] { 1, 2, 3 });
            var decisions = cycle ? new[] { Decide(1, 2), Decide(2, 1), Decide(3) } :
                new[] { Decide(1), Decide(2, 1), Decide(3, 2) };

            Assert.Throws<InvalidOperationException>(() => PsdImageReuseReviewPlanner.Apply(plan, options, decisions));
            Assert.That(options.NodeSettings.Nodes, Is.Empty);
        }

        [TestCase(0)]
        [TestCase(1)]
        [TestCase(2)]
        public void ConnectedHistoricalReferencesOutsideReviewedGroupsStillFailClosed(int invalidCase)
        {
            var plan = OutsideHistoryPlan();
            var nodes = new Dictionary<int, PsdImageNodeSettings>();
            if (invalidCase == 0)
            {
                nodes[3] = new PsdImageNodeSettings("ui_icon_spark", visualReuse:
                    new PsdImageVisualReuse(4, new string('d', 64), new string('c', 64)));
                nodes[4] = new PsdImageNodeSettings("ui_icon_star", visualReuse:
                    new PsdImageVisualReuse(1, FirstFingerprint, new string('d', 64)));
            }
            else if (invalidCase == 1)
                nodes[99] = new PsdImageNodeSettings("缺失的反向依赖", visualReuse:
                    new PsdImageVisualReuse(1, FirstFingerprint, new string('c', 64)));
            else
                nodes[3] = new PsdImageNodeSettings("ui_icon_spark", visualReuse:
                    new PsdImageVisualReuse(1, new string('d', 64), new string('c', 64)));
            var original = new PsdImageExportState(nodes);
            var options = new PsdImageExportOptions { NodeSettings = original };

            Assert.That(plan.Groups[0].MemberIds, Is.EqualTo(new[] { 1, 2 }));
            Assert.Throws<InvalidOperationException>(() => PsdImageReuseReviewPlanner.Apply(plan, options,
                new[] { Decide(1), Decide(2, 1) }));
            Assert.That(options.NodeSettings, Is.SameAs(original));
        }

        [Test]
        public void ValidHistoricalReferencesOutsideReviewedGroupsArePreserved()
        {
            var plan = OutsideHistoryPlan();
            var original = new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
            {
                [3] = new PsdImageNodeSettings("ui_icon_spark", visualReuse:
                    new PsdImageVisualReuse(4, new string('d', 64), new string('c', 64))),
                [4] = new PsdImageNodeSettings("ui_icon_star")
            });
            var options = new PsdImageExportOptions { NodeSettings = original };

            var after = PsdImageReuseReviewPlanner.Apply(plan, options, new[] { Decide(1), Decide(2, 1) });

            Assert.That(after.Get(3), Is.SameAs(original.Get(3)));
            Assert.That(after.Get(4), Is.SameAs(original.Get(4)));
        }

        [Test]
        public void FailureInLaterGroupDoesNotLeakEarlierSuccessfulDecisionOrNameOverride()
        {
            var original = new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
            {
                [1] = new PsdImageNodeSettings("ui_icon_energy"),
                [2] = new PsdImageNodeSettings("ui_icon_charge")
            });
            var options = new PsdImageExportOptions { NodeSettings = original };
            var plan = PsdImageReuseReviewPlanner.Build(new[]
            {
                Describe(1, "ui_icon_energy", FirstFingerprint),
                Describe(2, "ui_icon_charge", SecondFingerprint),
                Describe(3, "ui_icon_spark", new string('c', 64)),
                Describe(4, "ui_icon_spark", new string('d', 64))
            }, new[] { Compare(1, 2), Compare(3, 4) }, options, new[] { 1, 2, 3, 4 });

            Assert.That(plan.Groups.Count, Is.EqualTo(2));
            Assert.Throws<InvalidOperationException>(() => PsdImageReuseReviewPlanner.Apply(plan, options,
                new[] { Decide(1), Decide(2, 1), Decide(3), Decide(4) },
                new Dictionary<int, string> { [1] = "ui_icon_mana" }));
            Assert.That(options.NodeSettings, Is.SameAs(original));
            Assert.That(original.Get(1).ResourceName, Is.EqualTo("ui_icon_energy"));
            Assert.That(original.Get(2).VisualReuse, Is.Null);
        }

        [Test]
        public void IdenticalHistoricalFingerprintsWithoutMaeComparisonCannotRecommend()
        {
            var options = new PsdImageExportOptions
            {
                NodeSettings = new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
                {
                    [2] = new PsdImageNodeSettings("ui_icon_charge", visualReuse:
                        new PsdImageVisualReuse(1, FirstFingerprint, FirstFingerprint))
                })
            };
            var plan = PsdImageReuseReviewPlanner.Build(
                new[] { Describe(1, "ui_icon_energy", FirstFingerprint), Describe(2, "ui_icon_charge", FirstFingerprint) },
                Array.Empty<PsdImageReviewComparison>(), options, new[] { 1, 2 });

            Assert.That(plan.Groups.Count, Is.EqualTo(1));
            Assert.That(plan.Groups[0].RecommendedSourceId, Is.Null);
            Assert.Throws<InvalidOperationException>(() => PsdImageReuseReviewPlanner.Apply(plan, options,
                Array.Empty<PsdImageReuseReviewDecision>()));
        }

        [Test]
        public void EffectiveNameConflictIncludesActualTargetsOutsideTheReviewGroup()
        {
            var options = new PsdImageExportOptions();
            var plan = PsdImageReuseReviewPlanner.Build(new[]
            {
                Describe(1, "ui_icon_energy", FirstFingerprint),
                Describe(2, "ui_icon_charge", SecondFingerprint),
                Describe(3, "ui_icon_spark", new string('c', 64))
            }, new[] { Compare(1, 2) }, options, new[] { 1, 2, 3 });

            Assert.That(plan.Groups[0].MemberIds, Is.EqualTo(new[] { 1, 2 }));
            Assert.Throws<InvalidOperationException>(() => PsdImageReuseReviewPlanner.Apply(plan, options,
                new[] { Decide(1), Decide(2, 1) }, new Dictionary<int, string> { [1] = "ui_icon_spark" }));
            Assert.That(options.NodeSettings.Nodes, Is.Empty);
        }

        [Test]
        public void ExistingReuseTargetCannotBecomeRecommendedSourceEvenWithLowestId()
        {
            var options = new PsdImageExportOptions
            {
                NodeSettings = new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
                {
                    [1] = new PsdImageNodeSettings("ui_icon_energy", visualReuse:
                        new PsdImageVisualReuse(2, SecondFingerprint, FirstFingerprint))
                })
            };
            var plan = TwoImagePlan(options);

            Assert.That(plan.Groups[0].RecommendedSourceId, Is.EqualTo(2));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void RecommendationRequiresAValidIndependentSourceName(bool hasValidName)
        {
            var plan = PsdImageReuseReviewPlanner.Build(new[]
            {
                Describe(1, "旧名称", FirstFingerprint),
                Describe(2, hasValidName ? "ui_icon_charge" : "另一个旧名称", SecondFingerprint)
            }, new[] { Compare(1, 2) }, new PsdImageExportOptions(), new[] { 1, 2 });

            Assert.That(plan.Groups[0].RecommendedSourceId, Is.EqualTo(hasValidName ? (int?)2 : null));
            Assert.That(plan.Groups[0].DefaultAction, Is.EqualTo(
                hasValidName ? PsdImageReuseReviewAction.Reuse : PsdImageReuseReviewAction.Separate));
        }

        [Test]
        public void GroupWithOnlyExistingReuseTargetsDefaultsToSeparate()
        {
            var options = new PsdImageExportOptions
            {
                NodeSettings = new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
                {
                    [1] = new PsdImageNodeSettings("ui_icon_energy", visualReuse:
                        new PsdImageVisualReuse(2, SecondFingerprint, FirstFingerprint)),
                    [2] = new PsdImageNodeSettings("ui_icon_charge", visualReuse:
                        new PsdImageVisualReuse(1, FirstFingerprint, SecondFingerprint))
                })
            };
            var plan = TwoImagePlan(options);

            Assert.That(plan.Groups[0].RecommendedSourceId, Is.Null);
            Assert.That(plan.Groups[0].DefaultAction, Is.EqualTo(PsdImageReuseReviewAction.Separate));
        }

        [Test]
        public void BetterAggregateDirectErrorWinsBeforeIdAndTiesRemainDeterministic()
        {
            var images = new[]
            {
                Describe(1, "ui_icon_energy", FirstFingerprint, width: 2000, exportWidth: 2000),
                Describe(2, "ui_icon_charge", SecondFingerprint, width: 2000, exportWidth: 2000),
                Describe(3, "ui_icon_spark", new string('c', 64), width: 2000, exportWidth: 2000)
            };
            var pairs = new[] { Compare(1, 2, 2, 2000), Compare(1, 3, 2, 2000), Compare(2, 3, 1, 2000) };
            var options = new PsdImageExportOptions();
            var plan = PsdImageReuseReviewPlanner.Build(images, pairs, options, new[] { 1, 2, 3 });
            var reversed = PsdImageReuseReviewPlanner.Build(images.Reverse(), pairs.Reverse(), options, new[] { 3, 2, 1 });

            Assert.That(plan.Groups[0].RecommendedSourceId, Is.EqualTo(2),
                "来源 2 与 3 的误差同样较低，应先排除误差更大的来源 1，最后以 ID 打平。");
            Assert.That(reversed.Groups[0].RecommendedSourceId, Is.EqualTo(2));
        }

        [Test]
        public void UnrelatedUnavailableHistoricalRecordsArePreservedWithoutImageDescriptions()
        {
            var original = new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
            {
                [99] = new PsdImageNodeSettings("范围外旧名称", PsdImageNineSliceMode.Manual,
                    new PsdImageBorder(2, 3, 4, 5), new PsdImageVisualReuse(100, FirstFingerprint, SecondFingerprint)),
                [77] = new PsdImageNodeSettings("范围外自身引用", visualReuse:
                    new PsdImageVisualReuse(77, FirstFingerprint, FirstFingerprint))
            });
            var options = new PsdImageExportOptions { NodeSettings = original };
            var plan = TwoImagePlan(options);

            var after = PsdImageReuseReviewPlanner.Apply(plan, options, new[] { Decide(1), Decide(2, 1) });

            Assert.That(plan.Images.ContainsKey(99), Is.False);
            Assert.That(plan.Images.ContainsKey(100), Is.False);
            Assert.That(plan.Images.ContainsKey(77), Is.False);
            Assert.That(after.Get(99), Is.SameAs(original.Get(99)));
            Assert.That(after.Get(77), Is.SameAs(original.Get(77)));
            Assert.That(after.Get(2).VisualReuse.SourceId, Is.EqualTo(1));
            Assert.That(after.Nodes.Count, Is.EqualTo(4));
            Assert.That(options.NodeSettings, Is.SameAs(original));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ExplicitNameOverrideIncludesItsHistoricalReferenceClosure(bool selfReference)
        {
            var plan = OutsideHistoryPlan();
            var original = new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
            {
                [3] = new PsdImageNodeSettings("ui_icon_spark", visualReuse:
                    new PsdImageVisualReuse(selfReference ? 3 : 4, FirstFingerprint, new string('c', 64)))
            });
            var options = new PsdImageExportOptions { NodeSettings = original };

            Assert.Throws<InvalidOperationException>(() => PsdImageReuseReviewPlanner.Apply(plan, options,
                new[] { Decide(1), Decide(2, 1) }, new Dictionary<int, string> { [3] = "ui_icon_mana" }));
            Assert.That(options.NodeSettings, Is.SameAs(original));
        }

        [Test]
        public void UnreviewedActualTargetStillBringsItsReferenceClosureIntoValidation()
        {
            var plan = PsdImageReuseReviewPlanner.Build(new[]
            {
                Describe(1, "ui_icon_energy", FirstFingerprint),
                Describe(2, "ui_icon_charge", SecondFingerprint),
                Describe(3, "ui_icon_spark", new string('c', 64)),
                Describe(4, "ui_icon_star", new string('d', 64))
            }, new[] { Compare(1, 2) }, new PsdImageExportOptions(), new[] { 1, 2, 3 });
            var options = new PsdImageExportOptions
            {
                NodeSettings = new PsdImageExportState(new Dictionary<int, PsdImageNodeSettings>
                {
                    [3] = new PsdImageNodeSettings("ui_icon_spark", visualReuse:
                        new PsdImageVisualReuse(4, FirstFingerprint, new string('c', 64)))
                })
            };

            Assert.That(plan.Groups[0].MemberIds, Is.EqualTo(new[] { 1, 2 }));
            Assert.Throws<InvalidOperationException>(() => PsdImageReuseReviewPlanner.Apply(plan, options,
                new[] { Decide(1), Decide(2, 1) }));
        }

        [Test]
        public void LocalDifferenceDefaultsToSeparateButStillAllowsAnExplicitReuseDecision()
        {
            var first = new float[256];
            var second = new float[256];
            for (int y = 2; y < 4; y++)
            for (int x = 2; x < 4; x++)
            for (int c = 0; c < 4; c++) second[(y * 8 + x) * 4 + c] = 0.3f;
            var options = new PsdImageExportOptions();
            var original = options.NodeSettings;
            var plan = PsdImageReuseReviewPlanner.Build(new[]
            {
                Describe(1, "ui_icon_pause", FirstFingerprint),
                Describe(2, "ui_icon_speed", SecondFingerprint)
            }, new[]
            {
                new PsdImageReviewComparison(1, 2,
                    PsdImageSimilarityEvaluator.EvaluateFingerprints(first, second))
            }, options, new[] { 1, 2 });
            Assert.That(plan.Groups, Has.Count.EqualTo(1), "局部保护不能让候选图片从审核窗口消失。");
            Assert.That(plan.Groups[0].DefaultAction, Is.EqualTo(PsdImageReuseReviewAction.Separate));
            Assert.That(plan.Groups[0].RecommendedSourceId, Is.Null);
            var separate = PsdImageReuseReviewPlanner.Apply(plan, options, new[] { Decide(1), Decide(2) });
            Assert.That(separate.Get(1).VisualReuse, Is.Null);
            Assert.That(separate.Get(2).VisualReuse, Is.Null);
            var manual = PsdImageReuseReviewPlanner.Apply(plan, options, new[] { Decide(1), Decide(2, 1) });
            Assert.That(manual.Get(2).VisualReuse.SourceId, Is.EqualTo(1));
            Assert.That(options.NodeSettings, Is.SameAs(original), "评估和审核应用不能直接改写输入配置。");
        }

        private static PsdImageReuseReviewPlan OutsideHistoryPlan() => PsdImageReuseReviewPlanner.Build(new[]
        {
            Describe(1, "ui_icon_energy", FirstFingerprint),
            Describe(2, "ui_icon_charge", SecondFingerprint),
            Describe(3, "ui_icon_spark", new string('c', 64)),
            Describe(4, "ui_icon_star", new string('d', 64))
        }, new[] { Compare(1, 2) }, new PsdImageExportOptions(), new[] { 1, 2 });

        private static PsdImageReuseReviewPlan TwoImagePlan(PsdImageExportOptions options) =>
            PsdImageReuseReviewPlanner.Build(
                new[] { Describe(1, "ui_icon_energy", FirstFingerprint), Describe(2, "ui_icon_charge", SecondFingerprint) },
                new[] { Compare(1, 2) }, options, new[] { 1, 2 });

        private static PsdImageReuseReviewDecision Decide(int id, int? sourceId = null) =>
            new PsdImageReuseReviewDecision(id, sourceId);

        private static PsdImageReviewComparison Compare(int first, int second, int differingPixels = 1, int pixelCount = 1000)
        {
            var a = new float[256];
            var b = new float[256];
            for (int i = 0; i < b.Length; i++) b[i] = differingPixels == 255 ? 0.1f : differingPixels * 0.005f;
            return new PsdImageReviewComparison(first, second, PsdImageSimilarityEvaluator.EvaluateFingerprints(a, b));
        }


        private static PsdImageReviewImage Describe(int id, string name, string fingerprint,
            int width = 1000, int height = 1, int exportWidth = 1000, int exportHeight = 1,
            PsdImageBorder border = default, bool sliced = false) =>
            new PsdImageReviewImage(id, "图片" + id, name, width, height, exportWidth, exportHeight,
                border, sliced, fingerprint);
    }
}
