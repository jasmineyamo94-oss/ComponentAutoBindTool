using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Presentation;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageVisualReuseWindowTests
    {
        private string _folder, _firstPath, _secondPath, _guid;
        private PsdImageExportWindow _parent;
        private readonly List<PsdImageReuseReviewWindow> _reviews = new List<PsdImageReuseReviewWindow>();
        private Sprite _first, _second;
        private bool _current;
        private PsdImageExportOptions _globalsBefore;
        private PsdPrefabPlan _plan;

        [SetUp]
        public void Setup()
        {
            _globalsBefore = PsdImageExportSettings.instance.Capture(Guid.NewGuid().ToString("N"));
            _folder = "Assets/__PsdVisualReuse_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets", Path.GetFileName(_folder));
            _firstPath = _folder + "/source.png";
            _secondPath = _folder + "/target.png";
            WritePng(_firstPath, 4, 4, 100);
            WritePng(_secondPath, 4, 4, 101);
            _first = ImportSprite(_firstPath);
            _second = ImportSprite(_secondPath);
            _guid = AssetDatabase.AssetPathToGUID(_firstPath);
            _current = true;
        }

        [TearDown]
        public void Cleanup()
        {
            foreach (var review in _reviews) if (review != null) review.Close();
            _reviews.Clear();
            if (_parent != null) { Undo.ClearUndo(_parent); _parent.Close(); }
            try
            {
                if (!string.IsNullOrEmpty(_guid))
                {
                    var path = PsdImageSettingsRepository.GetConfigPath(_guid);
                    var config = AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(path);
                    if (config != null) Undo.ClearUndo(config);
                    AssetDatabase.DeleteAsset(path);
                }
                if (!string.IsNullOrEmpty(_folder)) AssetDatabase.DeleteAsset(_folder);
            }
            finally { PsdImageExportSettings.instance.Store(_globalsBefore); }
        }

        private static void WritePng(string path, int width, int height, byte red)
        {
            var texture = new Texture2D(width, height, TextureFormat.RGBA32, false, true);
            try
            {
                var colors = Enumerable.Repeat(new Color32(red, 80, 60, 255), width * height).ToArray();
                texture.SetPixels32(colors);
                texture.Apply();
                File.WriteAllBytes(path, texture.EncodeToPNG());
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
        }

        private static Sprite ImportSprite(string path)
        {
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            var importer = (TextureImporter)AssetImporter.GetAtPath(path);
            importer.textureType = TextureImporterType.Sprite;
            importer.spriteImportMode = SpriteImportMode.Single;
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.mipmapEnabled = false;
            importer.SaveAndReimport();
            return AssetDatabase.LoadAssetAtPath<Sprite>(path);
        }

        private void Open(bool hiddenSameName = false, bool usePng = true, bool deduplicate = true, bool secondGroup = false,
            Action<PsdImageExportOptions> export = null, Action<IReadOnlyList<int>, int> locate = null, bool incompatible = false)
        {
            var nodes = new[]
            {
                new PsdNode(1, null, "EnergyIcon", false, true, true, false, "first", new PixelRect(0, 0, 4, 4), 0),
                new PsdNode(2, null, "EnergyIcon", false, true, true, false, "second", new PixelRect(8, 0, 4, 4), 1),
                new PsdNode(3, null, "Hidden", false, true, true, false, "second", new PixelRect(16, 0, 4, 4), 2),
                new PsdNode(4, null, "Other", false, true, true, false, "first", new PixelRect(20, 0, 4, 4), 3)
            };
            var plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(_guid, 32, 16, nodes), new PsdVisibilityState());
            _plan = plan;
            var options = new PsdImageExportOptions { UsePng = usePng, Deduplicate = deduplicate,
                ImageRoot = _folder + "/Images", CommonRoot = _folder + "/Common", DocumentFolder = "Review",
                NodeSettings = new PsdImageExportState(new[]
                {
                    new KeyValuePair<int, PsdImageNodeSettings>(1, new PsdImageNodeSettings("ui_icon_energy", PsdImageNineSliceMode.Disabled)),
                    new KeyValuePair<int, PsdImageNodeSettings>(2, new PsdImageNodeSettings("ui_icon_energy",
                        incompatible ? PsdImageNineSliceMode.Manual : PsdImageNineSliceMode.Disabled,
                        incompatible ? new PsdImageBorder(1, 0, 0, 0) : default)),
                    new KeyValuePair<int, PsdImageNodeSettings>(3, new PsdImageNodeSettings(hiddenSameName ? "ui_icon_energy" : "ui_icon_hidden",
                        secondGroup ? PsdImageNineSliceMode.Manual : PsdImageNineSliceMode.Disabled, secondGroup ? new PsdImageBorder(1, 1, 1, 1) : default)),
                    new KeyValuePair<int, PsdImageNodeSettings>(4, new PsdImageNodeSettings(secondGroup ? "ui_icon_hidden" : "ui_icon_other",
                        secondGroup ? PsdImageNineSliceMode.Manual : PsdImageNineSliceMode.Disabled, secondGroup ? new PsdImageBorder(1, 1, 1, 1) : default))
                }) };
            _parent = PsdImageExportWindow.OpenForSelection(plan, options, export ?? (_ => Assert.Fail("复核不得导出")),
                () => _current, id => id == "first" ? _first : _second, secondGroup ? new[] { 1, 2, 3, 4 } : new[] { 1, 2 },
                locateNodes: locate);
            _parent.CreateGUI();
        }

        [Test]
        public void FullReuseAppearsAfterSeparatingAndClickRestoresSharedGroup()
        {
            Open();
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            var root = _parent.rootVisualElement;
            var button = root.Q<Button>("reuseGroup_1");
            Assert.That(button.ClassListContains("image-export-hidden"), Is.True, "无需重复合并默认已共用的组。");
            Assert.That(_parent.SeparateGroup(1), Is.True, _parent.Error);
            Assert.That(button.ClassListContains("image-export-hidden"), Is.False);
            using (var click = NavigationSubmitEvent.GetPooled())
            {
                click.target = button;
                button.SendEvent(click);
            }
            Assert.That(root.Q<DropdownField>("reviewSource_2").value, Is.EqualTo("引用 ID 1"));
            Assert.That(button.ClassListContains("image-export-hidden"), Is.True);
            Assert.That(_parent.Error, Is.Empty);
        }

        [Test]
        public void FullReuseIsHiddenForIncompatibleGroupAndExplainsWhy()
        {
            Open(incompatible: true);
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            var root = _parent.rootVisualElement;
            Assert.That(_parent.ReviewPlan.Groups.Single().MemberIds.Count, Is.EqualTo(2));
            Assert.That(root.Q<Button>("reuseGroup_1").ClassListContains("image-export-hidden"), Is.True);
            Assert.That(root.Q<Label>("reuseGroupReason_1").text, Does.Contain("九宫格"));
        }

        [Test]
        public void LocatingReferenceTargetsTheirOwnNodeAndAllUsersFollowOnlyCurrentDraftRelationships()
        {
            IReadOnlyList<int> located = null;
            int primary = 0;
            Open(locate: (ids, current) => { located = ids; primary = current; });
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            var before = _parent.CaptureOptions().NodeSettings;
            Assert.That(_parent.LocateImageNodes(2), Is.True, _parent.Error);
            Assert.That(located, Is.EqualTo(new[] { 2 }), "引用卡片不能总是跳回复用源");
            Assert.That(primary, Is.EqualTo(2));
            Assert.That(_parent.LocateImageNodes(1, true), Is.True, _parent.Error);
            Assert.That(located, Is.EquivalentTo(new[] { 1, 2 }), "未复用的同像素节点3/4不应被算作使用者");
            Assert.That(_parent.SetReviewSource(2, null), Is.True, _parent.Error);
            Assert.That(_parent.LocateImageNodes(1, true), Is.True, _parent.Error);
            Assert.That(located, Is.EqualTo(new[] { 1 }));
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before), "定位与候选操作均不能提前确认");
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
        }

        [Test]
        public void LocationRejectsStaleDocumentOrUnknownCardWithoutCallingAnotherWorkbench()
        {
            int calls = 0;
            Open(locate: (_, __) => calls++);
            Assert.That(_parent.LocateImageNodes(3), Is.False, "未显示且未纳入闭包的节点不能伪装成卡片定位");
            _current = false;
            Assert.That(_parent.LocateImageNodes(1), Is.False);
            Assert.That(calls, Is.Zero);
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
        }

        [Test]
        public void ChangingSimilarityThresholdRebuildsDefaultsWithoutSavingOrRetainingAnOldAutomaticReuse()
        {
            Open();
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.ReviewPlan.Groups.Single().DefaultAction, Is.EqualTo(PsdImageReuseReviewAction.Reuse));
            var settings = _parent.OpenExportSettings();
            settings.CreateGUI();
            var threshold = settings.rootVisualElement.Q<FloatField>("similarityThreshold");
            Assert.That(threshold, Is.Not.Null, "MAE 阈值应可在现有导出设置中调整");
            threshold.value = 0.0005f;
            Assert.That(settings.Apply(), Is.True, settings.Error);
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.ReviewPlan.Groups.Single().DefaultAction, Is.EqualTo(PsdImageReuseReviewAction.Separate));
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).VisualReuse, Is.Null);
            Assert.That(_parent.SaveSettings(), Is.False, "旧自动预选必须刷新，分开后的同名图片仍需改名");
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator InlineCardsShowOriginalsAndConfirmDefaultsWithSingleExport()
        {
            int exports = 0;
            Open(export: options =>
            {
                Assert.That(options.NodeSettings.Get(1).VisualReuse, Is.Null);
                Assert.That(options.NodeSettings.Get(2).VisualReuse.SourceId, Is.EqualTo(1));
                exports++;
            });
            _parent.position = new Rect(80, 80, 800, 700);
            for (int frame = 0; frame < 60 && (_parent.PreviewTextureCount == 0 || !_parent.ReviewReady); frame++) yield return null;
            Assert.That(_parent.PreviewTextureCount, Is.GreaterThan(0), "无需点击预览即可看到图片");
            Assert.That(_parent.ReviewReady, Is.True, "打开后自动分析并展示本页建议：" + _parent.Error);
            var target = _parent.rootVisualElement.Q<Image>("original_2").image as Texture2D;
            Assert.That(target, Is.Not.Null);
            Assert.That(target.GetPixels32()[0].r, Is.EqualTo(101), "相似组必须显示目标原图而不是源替身");
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).VisualReuse, Is.Null, "展示建议不确认复用");
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
            Assert.That(_parent.Submit(), Is.True, _parent.Error);
            Assert.That(exports, Is.EqualTo(1));
            Assert.That(_parent.ReuseReviewWindow, Is.Null, "不再弹出第二道复用审核窗口");
        }

        [UnityEngine.TestTools.UnityTest]
        public System.Collections.IEnumerator CompactGroupsShareARowAndResizingPreservesExplicitSeparation()
        {
            Open(secondGroup: true);
            _parent.position = new Rect(80, 80, 1040, 650);
            for (int frame = 0; frame < 60 && (!_parent.ReviewReady || _parent.PreviewTextureCount < 4); frame++) yield return null;
            var first = _parent.rootVisualElement.Q("node_1");
            var third = _parent.rootVisualElement.Q("node_3");
            Assert.That(first.worldBound.width, Is.InRange(219, 221));
            Assert.That(_parent.rootVisualElement.Q<Image>("original_1").worldBound.width, Is.InRange(87, 89));
            Assert.That(Math.Abs(first.worldBound.y - third.worldBound.y), Is.LessThan(2), "两个双图组不应各占整行");
            Assert.That(_parent.SetReviewSource(2, null), Is.True, _parent.Error);
            _parent.position = new Rect(80, 80, 620, 650);
            yield return null;
            yield return null;
            Assert.That(first.worldBound.xMax, Is.LessThanOrEqualTo(_parent.rootVisualElement.worldBound.xMax));
            Assert.That(_parent.SaveSettings(), Is.False, "窗口变窄不能把明确独立项重新吸收；同名独立项仍需改名");
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
        }

        [Test]
        public void EnlargingOriginalIsReadOnlyAndParentCloseReleasesTheWindow()
        {
            int exports = 0;
            Open(export: _ => exports++);
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            var before = _parent.CaptureOptions().NodeSettings;
            var preview = _parent.OpenLargePreview(2);
            Assert.That(preview, Is.Not.Null, _parent.Error);
            try
            {
                Assert.That(preview.OriginalWidth, Is.EqualTo(4));
                Assert.That(preview.OriginalHeight, Is.EqualTo(4));
                Assert.That(preview.PreviewTextureCount, Is.EqualTo(1));
                Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
                Assert.That(exports, Is.Zero);
                Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
                _parent.Close();
                Assert.That(preview.PreviewTextureCount, Is.Zero);
            }
            finally
            {
                if (preview != null) preview.Close();
            }
        }

        [Test]
        public void CrossNameReuseAndCancellationPreserveLogicalResourceNames()
        {
            Open();
            _parent.rootVisualElement.Q<TextField>("resourceName_2").value = "ui_icon_target";
            var review = Review();
            Assert.That(review.ReviewPlan.Groups.Any(group => group.MemberIds.Contains(1) && group.MemberIds.Contains(2)), Is.True);
            Assert.That(review.ChooseSource(1), Is.True, review.Error);
            Assert.That(review.Apply(), Is.True, review.Error);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).ResourceName, Is.EqualTo("ui_icon_target"));
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).VisualReuse.SourceId, Is.EqualTo(1));
            Assert.That(_parent.CancelVisualReuse(2), Is.True, _parent.Error);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).ResourceName, Is.EqualTo("ui_icon_target"));
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).VisualReuse, Is.Null);
        }

        [Test]
        public void TransparentNoiseSuggestionRemainsLocalUntilExplicitBatchConfirmation()
        {
            WriteTransparentNoise(_firstPath, 10);
            WriteTransparentNoise(_secondPath, 200);
            _first = ImportSprite(_firstPath);
            _second = ImportSprite(_secondPath);
            Open();
            var before = _parent.CaptureOptions().NodeSettings;
            var review = Review();
            Assert.That(review.ReviewPlan.Groups.Single().DefaultAction, Is.EqualTo(PsdImageReuseReviewAction.Reuse));
            int alternateSource = review.ReviewPlan.Groups.Single().RecommendedSourceId == 1 ? 2 : 1;
            Assert.That(review.ChooseSource(alternateSource), Is.True, review.Error);
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            review.SeparateAll();
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            review.UseDefaultSuggestions();
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            Assert.That(review.Apply(), Is.True, review.Error);
            var settings = _parent.CaptureOptions().NodeSettings;
            Assert.That(new[] { settings.Get(1).VisualReuse, settings.Get(2).VisualReuse }.Count(reuse => reuse != null), Is.EqualTo(1));
        }

        private static void WriteTransparentNoise(string path, byte red)
        {
            var texture = new Texture2D(4, 4, TextureFormat.RGBA32, false, true);
            try
            {
                texture.SetPixels32(Enumerable.Repeat(new Color32(red, 80, 60, 0), 16).ToArray());
                texture.Apply();
                File.WriteAllBytes(path, texture.EncodeToPNG());
            }
            finally { UnityEngine.Object.DestroyImmediate(texture); }
        }

        [Test]
        public void ReopenedReviewCanSeparateAndRenameToClearExistingReuse()
        {
            Open();
            var review = Review();
            Assert.That(review.ChooseSource(1), Is.True, review.Error);
            Assert.That(review.Apply(), Is.True, review.Error);
            review.Close();
            review = Review();
            var before = _parent.CaptureOptions().NodeSettings;
            review.SeparateAll();
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            review.UseDefaultSuggestions();
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            Assert.That(review.SeparateGroup(), Is.True, review.Error);
            Assert.That(review.Apply(), Is.False, "分开同名不同像素必须先独立命名");
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            review.rootVisualElement.Q<TextField>("reuseResourceName_2").value = "ui_icon_independent";
            Assert.That(review.Apply(), Is.True, review.Error);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).VisualReuse, Is.Null);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).ResourceName, Is.EqualTo("ui_icon_independent"));
        }

        [Test]
        public void HistoricalReuseFromAnotherSourceIsDisplayedAndCanBeClearedIndependently()
        {
            Open(hiddenSameName: true);
            var options = _parent.CaptureOptions();
            options.NodeSettings = new PsdImageExportState(options.NodeSettings.Nodes.Select(pair =>
                new KeyValuePair<int, PsdImageNodeSettings>(pair.Key,
                    new PsdImageNodeSettings(pair.Value.ResourceName, pair.Value.NineSliceMode, pair.Value.Border,
                        pair.Key == 2 ? new PsdImageVisualReuse(1, Fingerprint(100), Fingerprint(101)) :
                        pair.Key == 3 ? new PsdImageVisualReuse(4, Fingerprint(100), Fingerprint(101)) : pair.Value.VisualReuse))));
            using (var repository = new PsdImageSettingsRepository()) repository.SaveOptions(_guid, options);
            _parent.Close();
            _parent = PsdImageExportWindow.OpenForSelection(_plan, options, _ => Assert.Fail("复核不得导出"),
                () => _current, id => id == "first" ? _first : _second, new[] { 1, 2 });
            _parent.CreateGUI();
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).VisualReuse.SourceId, Is.EqualTo(1));
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(3).VisualReuse.SourceId, Is.EqualTo(4));
            var review = Review();
            var decision = review.rootVisualElement.Q<DropdownField>("reuseTarget_3");
            Assert.That(decision, Is.Not.Null);
            Assert.That(decision.value, Is.EqualTo("保留复用源 ID 4"));
            Assert.That(review.rootVisualElement.Q<DropdownField>("reuseTarget_2").value, Is.EqualTo("复用当前源 ID 1"));
            decision.value = "独立导出";
            review.rootVisualElement.Q<TextField>("reuseResourceName_3").value = "ui_icon_independent";
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(3).VisualReuse.SourceId, Is.EqualTo(4));
            Assert.That(review.Apply(), Is.True, review.Error);
            var applied = _parent.CaptureOptions().NodeSettings;
            Assert.That(applied.Get(3).VisualReuse, Is.Null);
            Assert.That(applied.Get(3).ResourceName, Is.EqualTo("ui_icon_independent"));
            Assert.That(applied.Get(2).VisualReuse.SourceId, Is.EqualTo(1));
        }

        [Test]
        public void IncompatibleCurrentSourceCanRemainIndependentWhileCompatibleSubsetReuses()
        {
            WritePng(_firstPath, 8, 8, 100);
            _first = ImportSprite(_firstPath);
            Open(hiddenSameName: true);
            var review = Review();
            Assert.That(review.SetTargetReuse(1, false), Is.True, review.Error);
            Assert.That(review.ChooseSource(2), Is.True, review.Error);
            review.rootVisualElement.Q<TextField>("reuseResourceName_1").value = "ui_icon_large";
            Assert.That(review.Apply(), Is.True, review.Error);
            var applied = _parent.CaptureOptions().NodeSettings;
            Assert.That(applied.Get(1).VisualReuse, Is.Null);
            Assert.That(applied.Get(1).ResourceName, Is.EqualTo("ui_icon_large"));
            Assert.That(applied.Get(2).VisualReuse, Is.Null);
            Assert.That(applied.Get(3).VisualReuse.SourceId, Is.EqualTo(2));
            Assert.That(_parent.rootVisualElement.Q<TextField>("resourceName_1"), Is.Not.Null);
            Assert.That(_parent.rootVisualElement.Q<TextField>("resourceName_2"), Is.Not.Null);
            Assert.That(_parent.rootVisualElement.Q<TextField>("resourceName_3"), Is.Null);
            Assert.That(_parent.rootVisualElement.Q<TextField>("resourceName_4"), Is.Null);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ChangedPixelsInOneGroupPreventEveryGroupFromApplying(bool changeSource)
        {
            Open(secondGroup: true);
            var before = _parent.CaptureOptions().NodeSettings;
            var review = Review();
            Assert.That(review.ChooseSource(1), Is.True, review.Error);
            Assert.That(_parent.OpenImageReuseReview("ui_icon_hidden"), Is.SameAs(review));
            Assert.That(review.ChooseSource(4), Is.True, review.Error);
            WritePng(changeSource ? _firstPath : _secondPath, 4, 4, 105);
            Assert.That(review.Apply(), Is.False);
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
        }

        [Test]
        public void FirstSubmitBeforeAnalysisOnlyDisplaysInlineDecisionsThenConfirmsOnce()
        {
            int exports = 0;
            Open(export: _ => exports++);
            var files = Directory.GetFiles(_folder, "*.png", SearchOption.AllDirectories);
            Assert.That(_parent.Submit(), Is.False);
            Assert.That(_parent.Stage, Is.EqualTo(PsdImageExportStage.AwaitingReview), _parent.Error);
            Assert.That(_parent.ReuseReviewWindow, Is.Null);
            Assert.That(_parent.rootVisualElement.Q("imageGroup_1"), Is.Not.Null);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).VisualReuse, Is.Null);
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
            Assert.That(Directory.GetFiles(_folder, "*.png", SearchOption.AllDirectories), Is.EquivalentTo(files));
            Assert.That(exports, Is.Zero);
            Assert.That(_parent.Submit(), Is.True, _parent.Error);
            Assert.That(_parent.Stage, Is.EqualTo(PsdImageExportStage.Completed), _parent.Error);
            Assert.That(_parent.Submit(), Is.False);
            Assert.That(exports, Is.EqualTo(1));
            using (var repository = new PsdImageSettingsRepository())
                Assert.That(repository.Load(_guid).Get(2).VisualReuse.SourceId, Is.EqualTo(1));
        }

        [Test]
        public void ClosingUnconfirmedInlineReviewDoesNotSaveAndReopeningCanRetry()
        {
            int exports = 0;
            Open(export: _ => exports++);
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.ChooseGroupSource(2), Is.True, _parent.Error);
            _parent.Close();
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
            Assert.That(exports, Is.Zero);
            Open(export: _ => exports++);
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.Submit(), Is.True, _parent.Error);
            Assert.That(exports, Is.EqualTo(1));
        }

        [Test]
        public void ChangedSourcePreventsInlineConfirmationWithoutSavingOrExporting()
        {
            int exports = 0;
            Open(export: _ => exports++);
            var before = _parent.CaptureOptions().NodeSettings;
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            WritePng(_firstPath, 4, 4, 102);
            Assert.That(_parent.Submit(), Is.False);
            Assert.That(exports, Is.Zero);
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
        }

        [Test]
        public void CancelledExportCallbackCanBeReanalyzedAndRetriedWithoutDuplicateExport()
        {
            int attempts = 0;
            Open(export: _ =>
            {
                attempts++;
                if (attempts == 1) throw new OperationCanceledException("测试取消导出");
            });
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.Submit(), Is.False);
            Assert.That(_parent.Stage, Is.EqualTo(PsdImageExportStage.Editing), _parent.Error);
            Assert.That(attempts, Is.EqualTo(1));
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.Submit(), Is.True, _parent.Error);
            Assert.That(_parent.Submit(), Is.False);
            Assert.That(attempts, Is.EqualTo(2));
        }

        [Test]
        public void InlineConfirmationExportsOnePngWhileKeepingIndependentNodeLayout()
        {
            int exports = 0;
            Open(export: options =>
            {
                exports++;
                using (var session = PsdImageExportSession.Prepare(_plan,
                    id => id == "first" ? _first : _second, options, new[] { 1, 2 }))
                {
                    Assert.That(session.Assets[1].AssetPath, Is.EqualTo(session.Assets[2].AssetPath));
                    session.Complete();
                }
            });
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.ChooseGroupSource(1), Is.True, _parent.Error);
            Assert.That(_parent.Submit(), Is.True, _parent.Error);
            Assert.That(exports, Is.EqualTo(1));
            Assert.That(Directory.GetFiles(_folder + "/Images", "*.png", SearchOption.AllDirectories).Length +
                Directory.GetFiles(_folder + "/Common", "*.png", SearchOption.AllDirectories).Length, Is.EqualTo(1));
            Assert.That(_plan.Nodes.Single(node => node.Id == 1).Bounds.X, Is.EqualTo(0));
            Assert.That(_plan.Nodes.Single(node => node.Id == 2).Bounds.X, Is.EqualTo(8));
        }

        [Test]
        public void IdenticalPixelsSeparatedAndRenamedInMainWindowExportTwoPngs()
        {
            WritePng(_secondPath, 4, 4, 100);
            _second = ImportSprite(_secondPath);
            int exports = 0;
            Open(export: options =>
            {
                exports++;
                Assert.That(options.NodeSettings.Get(1).VisualReuse, Is.Null);
                Assert.That(options.NodeSettings.Get(2).VisualReuse, Is.Null);
                using (var session = PsdImageExportSession.Prepare(_plan,
                    id => id == "first" ? _first : _second, options, new[] { 1, 2 }))
                {
                    Assert.That(session.Assets[1].AssetPath, Is.Not.EqualTo(session.Assets[2].AssetPath),
                        "同像素独立审核并命名后不能静默共用 PNG");
                    session.Complete();
                }
            });
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.SeparateGroup(1), Is.True, _parent.Error);
            Assert.That(_parent.Submit(), Is.False, "同像素也必须阻止独立资源同名冲突");
            Assert.That(exports, Is.Zero);
            _parent.rootVisualElement.Q<TextField>("resourceName_2").value = "ui_icon_independent";
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).VisualReuse, Is.Null);
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.Submit(), Is.True, _parent.Error);
            Assert.That(exports, Is.EqualTo(1));
            Assert.That(new[] { _folder + "/Images", _folder + "/Common" }.Where(Directory.Exists)
                .Sum(folder => Directory.GetFiles(folder, "*.png", SearchOption.AllDirectories).Length), Is.EqualTo(2));
        }

        [Test]
        public void InlineNineSliceCancelDoesNotChangeDraftAndApplyInvalidatesAnalysis()
        {
            Open();
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            var before = _parent.CaptureOptions().NodeSettings;
            var plan = _parent.ReviewPlan;
            var editor = _parent.OpenNineSliceEditor(2);
            Assert.That(editor, Is.Not.Null, _parent.Error);
            Assert.That(editor.SetBorder(new PsdImageBorder(1, 1, 1, 1)), Is.True);
            editor.Cancel();
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            Assert.That(_parent.ReviewPlan, Is.SameAs(plan));
            editor = _parent.OpenNineSliceEditor(2);
            Assert.That(editor.SetBorder(new PsdImageBorder(1, 0, 0, 1)), Is.True);
            Assert.That(editor.Apply(), Is.True, editor.Error);
            Assert.That(_parent.ReviewPlan, Is.Null);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).Border, Is.EqualTo(new PsdImageBorder(1, 0, 0, 1)));
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).NineSliceMode, Is.EqualTo(PsdImageNineSliceMode.Manual));
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).ResourceName, Is.EqualTo("ui_icon_energy"));
            Assert.That(_parent.rootVisualElement.Q<PsdImageNineSliceEditor>(), Is.Null);
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
        }

        [Test]
        public void EditorRejectsChangedSourceBeforeWritingAnyBorder()
        {
            Open();
            var before = _parent.CaptureOptions().NodeSettings;
            var editor = _parent.OpenNineSliceEditor(2);
            Assert.That(editor, Is.Not.Null, _parent.Error);
            Assert.That(editor.SetBorder(new PsdImageBorder(1, 1, 1, 1)), Is.True);
            WritePng(_secondPath, 4, 4, 112);
            Assert.That(editor.Apply(), Is.False);
            Assert.That(editor.Error, Does.Contain("变化"));
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            editor.Cancel();
        }

        [Test]
        public void SwitchingEditorCancelsPendingLinesAndRestoreInheritedOnlyChangesCurrentNode()
        {
            Open();
            var before = _parent.CaptureOptions().NodeSettings;
            var first = _parent.OpenNineSliceEditor(1);
            Assert.That(first.SetBorder(new PsdImageBorder(1, 1, 1, 1)), Is.True);
            var second = _parent.OpenNineSliceEditor(2);
            Assert.That(second, Is.Not.Null, _parent.Error);
            Assert.That(first.PreviewTextureCount, Is.Zero);
            Assert.That(first.Apply(), Is.False);
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            Assert.That(second.RestoreInherited(), Is.True, second.Error);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(1), Is.EqualTo(before.Get(1)));
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).NineSliceMode, Is.EqualTo(PsdImageNineSliceMode.Inherit));
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).Border, Is.EqualTo(default(PsdImageBorder)));
            Assert.That(_parent.rootVisualElement.Q("borderSummary_2").ClassListContains("image-export-hidden"), Is.True,
                "恢复继承后不再常驻显示默认九宫格参数");
        }

        [Test]
        public void ChangingGroupSourcePreservesExplicitIndependentMemberAndItsName()
        {
            Open(hiddenSameName: true);
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.CancelVisualReuse(3), Is.True, _parent.Error);
            Assert.That(_parent.ChooseGroupSource(2), Is.True, _parent.Error);
            _parent.rootVisualElement.Q<TextField>("resourceName_3").value = "ui_icon_independent";
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.SaveSettings(), Is.True, _parent.Error);
            var state = _parent.CaptureOptions().NodeSettings;
            Assert.That(state.Get(1).VisualReuse.SourceId, Is.EqualTo(2));
            Assert.That(state.Get(2).VisualReuse, Is.Null);
            Assert.That(state.Get(3).VisualReuse, Is.Null);
            Assert.That(state.Get(3).ResourceName, Is.EqualTo("ui_icon_independent"));
            Assert.That(state.Get(1).ResourceName, Is.EqualTo("ui_icon_energy"));
        }

        [Test]
        public void InlineGroupSupportsTwoSourcesAndPerItemReferences()
        {
            Open(secondGroup: true);
            _parent.ApplyModeToSelection(PsdImageNineSliceMode.Disabled);
            _parent.rootVisualElement.Q<TextField>("resourceName_3").value = "ui_icon_alternate";
            _parent.rootVisualElement.Q<TextField>("resourceName_4").value = "ui_icon_target";
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.ReviewPlan.Groups, Has.Count.EqualTo(1));
            Assert.That(_parent.SeparateGroup(1), Is.True, _parent.Error);
            Assert.That(_parent.SetReviewSource(2, 1), Is.True, _parent.Error);
            Assert.That(_parent.SetReviewSource(4, 3), Is.True, _parent.Error);
            Assert.That(_parent.SetReviewSource(3, 1), Is.False, "不得形成 4→3→1 引用链");
            Assert.That(_parent.SaveSettings(), Is.True, _parent.Error);
            var state = _parent.CaptureOptions().NodeSettings;
            Assert.That(state.Get(1).VisualReuse, Is.Null);
            Assert.That(state.Get(3).VisualReuse, Is.Null);
            Assert.That(state.Get(2).VisualReuse.SourceId, Is.EqualTo(1));
            Assert.That(state.Get(4).VisualReuse.SourceId, Is.EqualTo(3));
            Assert.That(state.Get(4).ResourceName, Is.EqualTo("ui_icon_target"));
        }

        [Test]
        public void NameChangeRebuildsRelatedClosureAndShowsPreviouslyHiddenConflict()
        {
            Open();
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.rootVisualElement.Q("node_3"), Is.Null);
            _parent.rootVisualElement.Q<TextField>("resourceName_2").value = "ui_icon_hidden";
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.ReviewPlan.Groups.Any(group => group.MemberIds.Contains(2) && group.MemberIds.Contains(3)), Is.True);
            Assert.That(_parent.rootVisualElement.Q("node_3"), Is.Not.Null);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(3).ResourceName, Is.EqualTo("ui_icon_hidden"));
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RenamingDraftSourceOutsideExportTargetsPreservesGroupAndReferences(bool submit)
        {
            int exports = 0;
            Open(hiddenSameName: true, export: options =>
            {
                exports++;
                using (var session = PsdImageExportSession.Prepare(_plan,
                    id => id == "first" ? _first : _second, options, new[] { 1, 2 }))
                {
                    Assert.That(session.Assets.Keys, Is.EquivalentTo(new[] { 1, 2 }), "审核来源不能扩大导出范围");
                    Assert.That(session.Assets[1].AssetPath, Is.EqualTo(session.Assets[2].AssetPath));
                    Assert.That(Path.GetFileNameWithoutExtension(session.Assets[1].AssetPath), Is.EqualTo("ui_icon_shared_renamed"));
                    session.Complete();
                }
            });
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.ChooseGroupSource(3), Is.True, _parent.Error);
            _parent.rootVisualElement.Q<TextField>("resourceName_3").value = "ui_icon_shared_renamed";
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.ReviewPlan.TargetIds, Is.EquivalentTo(new[] { 1, 2 }));
            Assert.That(_parent.ReviewPlan.Groups.Single().MemberIds, Is.EquivalentTo(new[] { 1, 2, 3 }));
            Assert.That(_parent.ReviewPlan.Comparison(1, 3), Is.Not.Null);
            var group = _parent.rootVisualElement.Q("imageGroup_1");
            foreach (int id in new[] { 1, 2, 3 }) Assert.That(group.Q("node_" + id), Is.Not.Null);
            foreach (int id in new[] { 1, 2 })
            {
                var source = _parent.rootVisualElement.Q<DropdownField>("reviewSource_" + id);
                Assert.That(source.choices, Does.Contain("引用 ID 3"));
                Assert.That(source.value, Is.EqualTo("引用 ID 3"));
                Assert.That(_parent.CaptureOptions().NodeSettings.Get(id).VisualReuse, Is.Null, "尚未确认不能写入 VisualReuse");
            }
            Assert.That(submit ? _parent.Submit() : _parent.SaveSettings(), Is.True, _parent.Error);
            var confirmed = _parent.CaptureOptions().NodeSettings;
            Assert.That(confirmed.Get(1).VisualReuse.SourceId, Is.EqualTo(3));
            Assert.That(confirmed.Get(2).VisualReuse.SourceId, Is.EqualTo(3));
            Assert.That(confirmed.Get(3).VisualReuse, Is.Null);
            Assert.That(confirmed.Get(3).ResourceName, Is.EqualTo("ui_icon_shared_renamed"));
            Assert.That(exports, Is.EqualTo(submit ? 1 : 0));
        }

        [Test]
        public void SavingConfirmsOneCurrentDecisionSetWithoutExportingOrMutatingEarlierSnapshot()
        {
            Open();
            var before = _parent.CaptureOptions();
            Assert.That(_parent.PrepareInlineReview(), Is.True, _parent.Error);
            Assert.That(_parent.SaveSettings(), Is.True, _parent.Error);
            Assert.That(before.NodeSettings.Get(2).VisualReuse, Is.Null);
            using (var repository = new PsdImageSettingsRepository())
            {
                var saved = repository.Load(_guid);
                Assert.That(saved.Get(1).VisualReuse, Is.Null);
                Assert.That(saved.Get(2).VisualReuse.SourceId, Is.EqualTo(1));
            }
            Assert.That(_parent.Stage, Is.EqualTo(PsdImageExportStage.Editing));
            Assert.That(_parent.ReuseReviewWindow, Is.Null);
        }

        [Test]
        public void DefaultSuggestionsConfirmEveryGroupInOneExplicitApply()
        {
            Open(secondGroup: true);
            var before = _parent.CaptureOptions().NodeSettings;
            var review = Review();
            Assert.That(review.ReviewPlan.Groups.Count, Is.EqualTo(2));
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            Assert.That(review.Apply(), Is.True, review.Error);
            var applied = _parent.CaptureOptions().NodeSettings;
            foreach (var group in review.ReviewPlan.Groups)
            {
                Assert.That(group.RecommendedSourceId.HasValue, Is.True);
                Assert.That(applied.Get(group.RecommendedSourceId.Value).VisualReuse, Is.Null);
                foreach (int id in group.MemberIds.Where(id => id != group.RecommendedSourceId))
                    Assert.That(applied.Get(id).VisualReuse.SourceId, Is.EqualTo(group.RecommendedSourceId));
            }
        }

        private PsdImageReuseReviewWindow Review()
        {
            var review = _parent.OpenImageReuseReview("ui_icon_energy");
            Assert.That(review, Is.Not.Null, _parent.Error);
            _reviews.Add(review);
            review.CreateGUI();
            return review;
        }

        [Test]
        public void NearIdenticalImagesRequireExplicitConfirmationAndPreviewSourcePixels()
        {
            Open();
            var before = _parent.CaptureOptions().NodeSettings;
            var hidden = before.Get(3);
            var review = Review();
            Assert.That(_parent.OpenImageReuseReview(), Is.SameAs(review));
            Assert.That(review.PreviewTextureCount, Is.EqualTo(2), review.Error);
            Assert.That(review.ReviewPlan.Groups.Single().DefaultAction, Is.EqualTo(PsdImageReuseReviewAction.Reuse));
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before), "预选建议不得修改父草稿");
            Assert.That(review.Apply(), Is.True, review.Error);
            var options = _parent.CaptureOptions();
            var reuse = options.NodeSettings.Get(2).VisualReuse;
            Assert.That(reuse.SourceId, Is.EqualTo(1));
            Assert.That(reuse.SourceFingerprint, Is.Not.EqualTo(reuse.TargetFingerprint));
            Assert.That(reuse.SourceFingerprint, Is.EqualTo(Fingerprint(100)));
            Assert.That(reuse.TargetFingerprint, Is.EqualTo(Fingerprint(101)));
            Assert.That(options.NodeSettings.Get(1).VisualReuse, Is.Null);
            Assert.That(options.NodeSettings.Get(3), Is.EqualTo(hidden));
            Assert.That(_parent.Preview(2), Is.True, _parent.Error);
            var image = _parent.rootVisualElement.Q("previewCards").Q<Image>();
            Assert.That(((Texture2D)image.image).GetPixels32()[0].r, Is.EqualTo(100));
            Assert.That(_parent.rootVisualElement.Q<Label>("previewDiagnostic").text, Does.Contain("不显示目标原图"));
            Assert.That(_parent.rootVisualElement.Q<Label>("visualReuse_2").text, Does.Contain("ID 1"));
        }

        private static string Fingerprint(byte red)
        {
            var rgba = new byte[4 * 4 * 4];
            for (int index = 0; index < rgba.Length; index += 4)
            { rgba[index] = red; rgba[index + 1] = 80; rgba[index + 2] = 60; rgba[index + 3] = 255; }
            return PsdImageFingerprint.Compute(new PsdImagePixels(4, 4, rgba), default, false);
        }

        [Test]
        public void ClosingWithoutConfirmationLeavesDraftUntouched()
        {
            Open();
            var before = _parent.CaptureOptions().NodeSettings;
            var review = Review();
            Assert.That(review.ChooseSource(1), Is.True, review.Error);
            review.Close();
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            Assert.That(review.PreviewTextureCount, Is.Zero);
        }

        [Test]
        public void CancelReuseRestoresTargetOriginalPreviewAndInvalidatesReview()
        {
            Open();
            var review = Review();
            Assert.That(review.ChooseSource(1), Is.True, review.Error);
            Assert.That(review.Apply(), Is.True, review.Error);
            Assert.That(_parent.CancelVisualReuse(2), Is.True, _parent.Error);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).VisualReuse, Is.Null);
            Assert.That(review.Apply(), Is.False);
            Assert.That(_parent.Preview(2), Is.True, _parent.Error);
            var image = _parent.rootVisualElement.Q("previewCards").Q<Image>();
            Assert.That(((Texture2D)image.image).GetPixels32()[0].r, Is.EqualTo(101));
        }

        [Test]
        public void HiddenSameNameMemberParticipatesWithoutDroppingItsDraft()
        {
            Open(hiddenSameName: true);
            var review = Review();
            Assert.That(review.PreviewTextureCount, Is.EqualTo(2));
            Assert.That(review.ChooseSource(1), Is.True, review.Error);
            review.rootVisualElement.Q<DropdownField>("reuseComparisonTarget").value = "3";
            Assert.That(review.PreviewTextureCount, Is.EqualTo(2), "切换目标不得保留整组三张预览纹理");
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(3).VisualReuse, Is.Null);
            Assert.That(review.Apply(), Is.True, review.Error);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(3).VisualReuse.SourceId, Is.EqualTo(1));
            Assert.That(_parent.rootVisualElement.Q<TextField>("resourceName_3"), Is.Null);
        }

        [Test]
        public void DifferentOriginalSizesCannotBeConfirmed()
        {
            WritePng(_secondPath, 5, 4, 101);
            _second = ImportSprite(_secondPath);
            Open();
            var review = Review();
            Assert.That(review.ChooseSource(1), Is.False);
            Assert.That(review.Error, Does.Contain("尺寸"));
            Assert.That(review.Apply(), Is.False);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).VisualReuse, Is.Null);
        }

        [Test]
        public void DifferentBordersCannotBeConfirmed()
        {
            Open();
            var editor = _parent.OpenNineSliceEditor(1);
            Assert.That(editor, Is.Not.Null, _parent.Error);
            Assert.That(editor.SetBorder(new PsdImageBorder(1, 0, 0, 0)), Is.True);
            Assert.That(editor.Apply(), Is.True, editor.Error);
            var review = Review();
            Assert.That(review.ChooseSource(1), Is.False);
            Assert.That(review.Error, Does.Contain("Border"));
            Assert.That(review.Apply(), Is.False);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void LateApplyRejectsStaleDocumentOrClosedParent(bool closeParent)
        {
            Open();
            var review = Review();
            Assert.That(review.ChooseSource(1), Is.True, review.Error);
            if (closeParent) _parent.Close(); else _current = false;
            Assert.That(review.Apply(), Is.False);
            Assert.That(review.Error, Does.Contain("过期"));
        }

        [Test]
        public void ParentPixelEditInvalidatesOldReviewEvenWhenRestored()
        {
            Open();
            var review = Review();
            Assert.That(review.ChooseSource(1), Is.True, review.Error);
            _parent.ShowSelection(new[] { 2 });
            _parent.ApplyModeToSelection(PsdImageNineSliceMode.Manual);
            _parent.ApplyModeToSelection(PsdImageNineSliceMode.Disabled);
            Assert.That(review.Apply(), Is.False);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).VisualReuse, Is.Null);
        }

        [Test]
        public void ParentNameMembershipEditRejectsOldReview()
        {
            Open();
            var review = Review();
            Assert.That(review.ChooseSource(1), Is.True, review.Error);
            _parent.rootVisualElement.Q<TextField>("resourceName_2").value = "ui_icon_other";
            Assert.That(review.Apply(), Is.False);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).ResourceName, Is.EqualTo("ui_icon_other"));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void ExternalPixelChangesRejectConfirmationWithoutChangingDraft(bool changeSource)
        {
            Open();
            var before = _parent.CaptureOptions().NodeSettings;
            var review = Review();
            Assert.That(review.ChooseSource(1), Is.True, review.Error);
            WritePng(changeSource ? _firstPath : _secondPath, 4, 4, 102);
            Assert.That(review.Apply(), Is.False);
            Assert.That(review.Error, Does.Contain("变化"));
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            Assert.That(review.PreviewTextureCount, Is.Zero);
        }

        [Test]
        public void ReferencedNodeCannotBecomeSourceOfAChain()
        {
            Open();
            var review = Review();
            Assert.That(review.ChooseSource(1), Is.True, review.Error);
            Assert.That(review.Apply(), Is.True, review.Error);
            review.Close();
            review = Review();
            Assert.That(review.ChooseSource(2), Is.False);
            Assert.That(review.Error, Does.Contain("引用链"));
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(1).VisualReuse, Is.Null);
        }

        [Test]
        public void ExplicitlyClearedHistoricalTargetCanBecomeANewIndependentSource()
        {
            Open();
            var review = Review();
            Assert.That(review.ChooseSource(1), Is.True, review.Error);
            Assert.That(review.Apply(), Is.True, review.Error);
            review.Close();
            review = Review();
            Assert.That(review.SeparateGroup(), Is.True, review.Error);
            Assert.That(review.ChooseSource(2), Is.True, review.Error);
            Assert.That(review.Apply(), Is.True, review.Error);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).VisualReuse, Is.Null);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(1).VisualReuse.SourceId, Is.EqualTo(2));
        }

        [TestCase(false, true)]
        [TestCase(true, false)]
        public void ReviewRequiresIndependentPngAndImageReuse(bool usePng, bool deduplicate)
        {
            Open(usePng: usePng, deduplicate: deduplicate);
            Assert.That(_parent.OpenImageReuseReview(), Is.Null);
            Assert.That(_parent.Error, Does.Contain("PNG"));
        }

        [Test]
        public void MultipleGroupsApplyAtomicallyOnlyAfterEveryConflictIsResolved()
        {
            Open(secondGroup: true);
            var before = _parent.CaptureOptions().NodeSettings;
            var review = Review();
            Assert.That(_parent.OpenImageReuseReview("ui_icon_hidden"), Is.SameAs(review));
            Assert.That(review.SeparateGroup(), Is.True, review.Error);
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            Assert.That(_parent.OpenImageReuseReview("ui_icon_energy"), Is.SameAs(review));
            Assert.That(review.ChooseSource(1), Is.True, review.Error);
            Assert.That(review.Apply(), Is.False, "主动分开第二组后，同名独立导出冲突必须阻止整个批次");
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            Assert.That(_parent.OpenImageReuseReview("ui_icon_hidden"), Is.SameAs(review));
            Assert.That(review.ChooseSource(4), Is.True, review.Error);
            Assert.That(review.Apply(), Is.True, review.Error);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(3).VisualReuse.SourceId, Is.EqualTo(4));
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).VisualReuse.SourceId, Is.EqualTo(1));
        }

        [Test]
        public void UndoInvalidatesPendingReview()
        {
            Open();
            var review = Review();
            Assert.That(review.ChooseSource(1), Is.True, review.Error);
            try
            {
                Undo.RegisterCompleteObjectUndo(_parent, "测试同名复核失效");
                _parent.name = "TemporaryUndoReview";
                Undo.FlushUndoRecordObjects();
                Undo.PerformUndo();
                Assert.That(review.Apply(), Is.False);
                Assert.That(review.Error, Does.Contain("过期"));
            }
            finally { Undo.ClearUndo(_parent); }
        }

        [Test]
        public void BackgroundSwitchDoesNotConfirmOrAlterPixels()
        {
            Open();
            var before = _parent.CaptureOptions().NodeSettings;
            var review = Review();
            var image = review.rootVisualElement.Q<Image>("reuseOriginal_1");
            var texture = image.image;
            review.rootVisualElement.Q<Toggle>("reuseLightBackground").value = true;
            Assert.That(image.image, Is.SameAs(texture));
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            Assert.That(review.ChooseSource(2), Is.True, review.Error);
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            Assert.That(review.ChooseSource(1), Is.True, review.Error);
            Assert.That(_parent.CaptureOptions().NodeSettings, Is.EqualTo(before));
            Assert.That(review.Apply(), Is.True, review.Error);
            Assert.That(_parent.CaptureOptions().NodeSettings.Get(2).VisualReuse.SourceId, Is.EqualTo(1));
        }

        [Test]
        public void DifferentProcessedSizesCannotBeConfirmed()
        {
            WritePng(_firstPath, 8, 8, 100);
            WritePng(_secondPath, 8, 8, 101);
            _first = ImportSprite(_firstPath);
            _second = ImportSprite(_secondPath);
            Open();
            _parent.ShowSelection(new[] { 1 });
            _parent.ApplyModeToSelection(PsdImageNineSliceMode.Automatic);
            var review = Review();
            Assert.That(review.ChooseSource(1), Is.False);
            Assert.That(review.Error, Does.Contain("处理后尺寸"));
            Assert.That(review.Apply(), Is.False);
        }
    }
}
