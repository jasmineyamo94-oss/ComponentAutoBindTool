using System;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using PsdUiWorkbench.Presentation;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageExportWindowTests
    {
        private string _guid;
        private PsdImageExportWindow _window;
        private PsdImageExportOptions _globalsBefore;

        [SetUp]
        public void CaptureGlobals()
            => _globalsBefore = PsdImageExportSettings.instance.Capture(Guid.NewGuid().ToString("N"));

        private PsdPrefabPlan Plan()
        {
            _guid = Guid.NewGuid().ToString("N");
            var nodes = new[]
            {
                new PsdNode(1, null, "未知语义", false, true, true, false, "sprite1", new PixelRect(0, 0, 4, 4), 0),
                new PsdNode(2, null, "MoonIcon", false, true, true, false, "sprite2", new PixelRect(0, 0, 4, 4), 1)
            };
            return PsdPrefabPlanner.Build(new PsdDocumentSnapshot(_guid, 16, 16, nodes), new PsdVisibilityState());
        }
        private void Open(PsdPrefabPlan plan, Action<PsdImageExportOptions> export, Func<bool> current = null,
            PsdImageExportOptions options = null, int[] ids = null, int[] selectedIds = null)
        {
            // 本夹具不提供可解码文件，感知审核由真实 PNG 集成夹具覆盖。
            var draft = (options ?? new PsdImageExportOptions()).Snapshot();
            draft.Deduplicate = false;
            _window = PsdImageExportWindow.OpenForSelection(plan, draft, export,
                current ?? (() => true), null, ids, selectedIds);
            _window.CreateGUI();
        }

        private PsdImageExportOptionsWindow Settings()
        {
            var settings = _window.OpenExportSettings();
            Assert.That(settings, Is.Not.Null, _window.Error);
            settings.CreateGUI();
            return settings;
        }
        [TearDown]
        public void Cleanup()
        {
            if (_window != null) _window.Close();
            try
            {
                if (_guid == null) return;
                var config = AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(PsdImageSettingsRepository.GetConfigPath(_guid));
                if (config != null) Undo.ClearUndo(config);
                AssetDatabase.DeleteAsset(PsdImageSettingsRepository.GetConfigPath(_guid));
            }
            finally { PsdImageExportSettings.instance.Store(_globalsBefore); }
        }

        [Test]
        public void ChangedRegisteredPsdImagesAreListedOnTheirCardsBeforeAnyWrite()
        {
            string folder = "Assets/PsdUiWorkbench/Tests/RegisteredReview_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", System.IO.Path.GetFileName(folder));
            string path = folder + "/source.bytes";
            void Write(byte red)
            {
                System.IO.File.WriteAllBytes(path, PsdImagePixelSourceFixture.Build(new[]
                {
                    new PsdImagePixelSourceFixture.Layer { Id = 1, Rgba = new byte[] { red, 22, 33, 255 } },
                    new PsdImagePixelSourceFixture.Layer { Id = 2, Rgba = new byte[] { 11, red, 33, 255 } }
                }));
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
            }
            try
            {
                Write(11);
                _guid = AssetDatabase.AssetPathToGUID(path);
                var plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(_guid, 8, 8, new[]
                {
                    new PsdNode(1, null, "ui_icon_sun", false, true, true, false, "one", new PixelRect(0, 0, 1, 1), 0),
                    new PsdNode(2, null, "ui_icon_moon", false, true, true, false, "two", new PixelRect(0, 0, 1, 1), 1)
                }), new PsdVisibilityState());
                var options = new PsdImageExportOptions
                    { ImageRoot = folder + "/Images", CommonRoot = folder + "/Common", Deduplicate = false };
                using (var initial = PsdImageExportSession.Prepare(plan, null, options)) initial.Complete();
                string indexPath = options.ImageRoot + "/.psd-image-index.json";
                byte[] before = System.IO.File.ReadAllBytes(indexPath);
                Write(50);
                _window = PsdImageExportWindow.OpenForSelection(plan, options, _ => Assert.Fail("未经选择不得导出"), () => true);
                _window.CreateGUI();
                Assert.That(_window.PrepareInlineReview(), Is.True, _window.Error);
                Assert.That(_window.Submit(), Is.False);
                Assert.That(_window.Error, Does.Contain("2 张"));
                foreach (int id in new[] { 1, 2 })
                {
                    var card = _window.rootVisualElement.Q("registeredImage_" + id);
                    Assert.That(card.Q<Button>("keepRegisteredImage_" + id), Is.Not.Null);
                    Assert.That(card.Q<Button>("publishRegisteredImage_" + id), Is.Not.Null);
                }
                Assert.That(System.IO.File.ReadAllBytes(indexPath), Is.EqualTo(before));
                Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
            }
            finally
            {
                if (_window != null) _window.Close();
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void UnchangedPrefabRedirectShowsNoWriteWithoutSavingImageDraft()
        {
            var plan = Plan();
            int redirects = 0;
            var open = typeof(PsdImageExportWindow).GetMethod("OpenForSelection",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            _window = (PsdImageExportWindow)open.Invoke(null, new object[]
            {
                plan, new PsdImageExportOptions { Deduplicate = false },
                (Action<PsdImageExportOptions>)(_ => Assert.Fail("没有改动时不应导出")),
                (Func<bool>)(() => true), null, null, null, null,
                (Func<PsdImageExportOptions, bool>)(_ => { redirects++; return true; }),
                (Func<string>)(() => "无改动，未写入")
            });
            _window.CreateGUI();
            Assert.That(_window.Submit(), Is.False);
            Assert.That(redirects, Is.EqualTo(1));
            Assert.That(_window.rootVisualElement.Q<Label>("windowError").text, Is.EqualTo("无改动，未写入"));
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
        }

        [Test]
        public void UnknownAndInvalidNamesStayVisibleAndCannotExport()
        {
            int exports = 0;
            Open(Plan(), _ => exports++);
            var input = _window.rootVisualElement.Q<TextField>("resourceName_1");
            Assert.That(input.value, Is.Empty);
            Assert.That(_window.Submit(), Is.False);
            input.value = "_Button_中文";
            Assert.That(_window.Submit(), Is.False);
            Assert.That(_window.rootVisualElement.Q<Label>("nameError_1").text, Is.Not.Empty);
            Assert.That(exports, Is.Zero);
        }

        [Test]
        public void SuggestedEnglishNameLivesInDraftAndUserEditSurvivesInterfaceRebuild()
        {
            var plan = Plan();
            var original = new PsdImageExportOptions();
            Open(plan, null, options: original);
            Assert.That(_window.rootVisualElement.Q<TextField>("resourceName_2").value, Is.EqualTo("ui_icon_moon"));
            Assert.That(original.NodeSettings.Nodes, Is.Empty);
            _window.rootVisualElement.Q<TextField>("resourceName_2").value = "ui_icon_custom";
            _window.ShowSelection(new[] { 2 });
            _window.CreateGUI();
            Assert.That(_window.CaptureOptions().NodeSettings.Get(2).ResourceName, Is.EqualTo("ui_icon_custom"));
            Assert.That(_window.rootVisualElement.Q("node_2").ClassListContains("image-export-selected"), Is.True);
            Assert.That(original.NodeSettings.Nodes, Is.Empty);
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
        }

        [Test]
        public void ImageReviewDoesNotDecodeNameOrRecommendPlaceholderEvenWithIdenticalPixels()
        {
            string folder = "Assets/PsdUiWorkbench/Tests/PlaceholderReview_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", System.IO.Path.GetFileName(folder));
            try
            {
                string path = folder + "/source.bytes";
                System.IO.File.WriteAllBytes(path, PsdImagePixelSourceFixture.Build(new[]
                {
                    new PsdImagePixelSourceFixture.Layer { Id = 1 },
                    new PsdImagePixelSourceFixture.Layer { Id = 2 }
                }));
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                _guid = AssetDatabase.AssetPathToGUID(path);
                var plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(_guid, 8, 8, new[]
                {
                    new PsdNode(1, null, "待换图", false, true, true, false, "one", new PixelRect(0, 0, 1, 1), 0),
                    new PsdNode(2, null, "MoonIcon", false, true, true, false, "two", new PixelRect(0, 0, 1, 1), 1)
                }), new PsdVisibilityState(), new PsdExportState(imagePlaceholderLayerIds: new[] { 1 }));
                int exports = 0;
                _window = PsdImageExportWindow.OpenForSelection(plan,
                    new PsdImageExportOptions { ImageRoot = folder + "/Images", CommonRoot = folder + "/Images/Common" },
                    _ => exports++, () => true, imageIds: PsdTextPrefabExport.GetImageLayerIds(plan));
                _window.CreateGUI();
                Assert.That(_window.PrepareInlineReview(), Is.True, _window.Error);
                Assert.That(_window.ReviewPlan.Images.Keys, Is.EquivalentTo(new[] { 2 }));
                Assert.That(_window.ReviewPlan.Groups, Is.Empty);
                Assert.That(_window.rootVisualElement.Q("node_1"), Is.Null);
                Assert.That(_window.Submit(), Is.True, _window.Error);
                Assert.That(exports, Is.EqualTo(1));
            }
            finally
            {
                if (_window != null) _window.Close();
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReviewPointsToActualAdjustmentAndContinuesReviewingReadableImages(bool deduplicate)
        {
            string folder = "Assets/PsdUiWorkbench/Tests/RenderReview_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", System.IO.Path.GetFileName(folder));
            string path = folder + "/source.bytes";
            try
            {
                System.IO.File.WriteAllBytes(path, PsdImagePixelSourceFixture.Build(new[]
                {
                    new PsdImagePixelSourceFixture.Layer { Id = 1, Divider = 3 },
                    new PsdImagePixelSourceFixture.Layer { Id = 10 },
                    new PsdImagePixelSourceFixture.Layer { Id = 20 },
                    new PsdImagePixelSourceFixture.Layer { Id = 30, Name = "Curves", ExtraTag = "curv" },
                    new PsdImagePixelSourceFixture.Layer { Id = 2, Divider = 1, Name = "Artwork" },
                    new PsdImagePixelSourceFixture.Layer { Id = 40 },
                    PsdImagePixelSourceFixture.SolidRectangle(50, true)
                }));
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                _guid = AssetDatabase.AssetPathToGUID(path);
                var plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(_guid, 8, 8,
                    new[] { 10, 20, 40, 50 }.Select((id, i) => new PsdNode(id, null, $"Icon{id}", false, true,
                        true, false, id.ToString(), id == 50 ? new PixelRect(0, 0, 8, 8) : new PixelRect(0, 0, 1, 1), i))),
                    new PsdVisibilityState());
                int located = 0;
                var options = new PsdImageExportOptions
                {
                    Deduplicate = deduplicate, SolidFillPolicy = PsdSolidFillPolicy.Rectangles,
                    ImageRoot = folder + "/Images", CommonRoot = folder + "/Images/Common"
                };
                _window = PsdImageExportWindow.OpenForSelection(plan, options, _ => Assert.Fail("不允许提交缺图的 Prefab"),
                    () => true, locateNodes: (_, id) => located = id);
                _window.CreateGUI();
                Assert.That(_window.PrepareInlineReview(), Is.True, _window.Error);
                var root = _window.rootVisualElement;
                var blockers = root.Q("renderBlockers");
                Assert.That(blockers.Query<Label>().ToList().Count(label =>
                    label.text.Contains("Artwork / Curves") && label.text.Contains("影响 2 张")), Is.EqualTo(1));
                var locate = blockers.Q<Button>("locateBlocker_30");
                Assert.That(locate, Is.Not.Null);
                using (var click = NavigationSubmitEvent.GetPooled())
                {
                    click.target = locate;
                    locate.SendEvent(click);
                }
                Assert.That(located, Is.EqualTo(30));
                Assert.That(_window.Preview(40), Is.True, _window.Error);
                var toggle = root.Q<Toggle>("simplifyRoundedShapes");
                Assert.That(toggle.value, Is.False);
                Assert.That(blockers.Q<Button>("locateBlocker_50"), Is.Not.Null);
                toggle.value = true;
                Assert.That(_window.PrepareInlineReview(), Is.True, _window.Error);
                Assert.That(root.Q<Label>("visualReuse_50").text, Does.Contain("无 Sprite"));
                Assert.That(blockers.Q<Button>("locateBlocker_50"), Is.Null);
                Assert.That(blockers.Q<Button>("locateBlocker_30"), Is.Not.Null);
                Assert.That(_window.Submit(), Is.False);
                Assert.That(_window.Error, Does.Contain("阻塞图层"));
            }
            finally
            {
                if (_window != null) _window.Close();
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void StaleAndClosedWindowsRejectSubmission()
        {
            bool current = true;
            Open(Plan(), _ => Assert.Fail("过期窗口不得导出"), () => current);
            current = false;
            Assert.That(_window.Submit(), Is.False);
            Assert.That(_window.Error, Does.Contain("过期"));
            _window.Close();
            Assert.That(_window.Submit(), Is.False);
            Assert.That(_window.PreviewTextureCount, Is.Zero);
        }

        [Test]
        public void CompatibilityModeAcceptsUnnamedAndRejectsReentrantOrRepeatedSubmission()
        {
            int exports = 0;
            var options = new PsdImageExportOptions();
            Open(Plan(), frozen =>
            {
                exports++;
                Assert.That(frozen.UsePng, Is.False);
                Assert.That(_window.Submit(), Is.False);
                frozen.ReadOnlyCommonRoots = new[] { "changed" };
            }, options: options);
            var settings = Settings();
            settings.rootVisualElement.Q<DropdownField>("sourceMode").index = 1;
            Assert.That(settings.Apply(), Is.True, settings.Error);
            Assert.That(_window.Submit(), Is.True, _window.Error);
            Assert.That(_window.Submit(), Is.False);
            Assert.That(exports, Is.EqualTo(1));
            Assert.That(options.UsePng, Is.True);
            Assert.That(options.ReadOnlyCommonRoots, Is.Empty);
        }

        [Test]
        public void SelectionSavePreservesHiddenNodesAndDoesNotExport()
        {
            var plan = Plan();
            var options = PsdImageExportSettings.instance.Capture(_guid);
            options.NodeSettings = new PsdImageExportState(new[]
            {
                new System.Collections.Generic.KeyValuePair<int, PsdImageNodeSettings>(2,
                    new PsdImageNodeSettings("ui_icon_star", PsdImageNineSliceMode.Disabled))
            });
            Open(plan, _ => Assert.Fail("保存设置不得导出"), options: options, ids: new[] { 1 });
            Assert.That(_window.rootVisualElement.Q<TextField>("resourceName_2"), Is.Null);
            _window.rootVisualElement.Q<TextField>("resourceName_1").value = "ui_icon_moon";
            Assert.That(_window.SaveSettings(), Is.True, _window.Error);
            using (var repository = new PsdImageSettingsRepository())
            {
                var state = repository.Load(_guid);
                Assert.That(state.Get(1).ResourceName, Is.EqualTo("ui_icon_moon"));
                Assert.That(state.Get(2).ResourceName, Is.EqualTo("ui_icon_star"));
            }
        }

        [Test]
        public void ManualBorderSurvivesNameAndModeEditsWithoutPermanentParameterControls()
        {
            var options = new PsdImageExportOptions
            {
                NodeSettings = new PsdImageExportState(new[]
                {
                    new System.Collections.Generic.KeyValuePair<int, PsdImageNodeSettings>(1,
                        new PsdImageNodeSettings("ui_icon_manual", PsdImageNineSliceMode.Manual, new PsdImageBorder(2, 0, 0, 0)))
                })
            };
            Open(Plan(), null, options: options);
            _window.ShowSelection(new[] { 1 });
            _window.ApplyModeToSelection(PsdImageNineSliceMode.Disabled);
            _window.rootVisualElement.Q<TextField>("resourceName_1").value = "ui_icon_renamed";
            _window.ApplyModeToSelection(PsdImageNineSliceMode.Manual);
            var snapshot = _window.CaptureOptions();
            Assert.That(snapshot.NodeSettings.Get(1).Border.Left, Is.EqualTo(2));
            Assert.That(snapshot.NodeSettings.Get(1).ResourceName, Is.EqualTo("ui_icon_renamed"));
            Assert.That(snapshot.NodeSettings.Get(1).NineSliceMode, Is.EqualTo(PsdImageNineSliceMode.Manual));
            Assert.That(snapshot.NodeSettings.Get(2).NineSliceMode, Is.EqualTo(PsdImageNineSliceMode.Inherit));
            Assert.That(_window.rootVisualElement.Q("nineSliceMode_1"), Is.Null);
            Assert.That(_window.rootVisualElement.Q("borderLeft_1"), Is.Null);
            Assert.That(_window.rootVisualElement.Q("applyBatchMode"), Is.Null);
        }

        [Test]
        public void SelectionEntryAndBatchModeDoNotChangeUnselectedOrUnknownIds()
        {
            Open(Plan(), null, ids: new[] { 1, 2, 999 }, selectedIds: new[] { 2 });
            Assert.That(_window.rootVisualElement.Q<TextField>("resourceName_999"), Is.Null);
            _window.ApplyModeToSelection(PsdImageNineSliceMode.Disabled);
            Assert.That(_window.CaptureOptions().NodeSettings.Get(1).NineSliceMode, Is.EqualTo(PsdImageNineSliceMode.Inherit));
            Assert.That(_window.CaptureOptions().NodeSettings.Get(2).NineSliceMode, Is.EqualTo(PsdImageNineSliceMode.Disabled));
            _window.ShowSelection(new[] { 1 });
            _window.ApplyModeToSelection(PsdImageNineSliceMode.Manual);
            Assert.That(_window.CaptureOptions().NodeSettings.Get(1).NineSliceMode, Is.EqualTo(PsdImageNineSliceMode.Manual));
            Assert.That(_window.CaptureOptions().NodeSettings.Get(2).NineSliceMode, Is.EqualTo(PsdImageNineSliceMode.Disabled));
        }

        [Test]
        public void SaveOnlyEntryMergesStoredHiddenNodesEvenWhenCallerOmitsThem()
        {
            var plan = Plan();
            using (var repository = new PsdImageSettingsRepository())
                repository.Save(_guid, new PsdImageExportState(new[]
                {
                    new System.Collections.Generic.KeyValuePair<int, PsdImageNodeSettings>(2,
                        new PsdImageNodeSettings("ui_icon_star", PsdImageNineSliceMode.Manual, new PsdImageBorder(1, 1, 1, 1)))
                }));
            Open(plan, null, options: PsdImageExportSettings.instance.Capture(_guid), ids: new[] { 1 });
            _window.rootVisualElement.Q<TextField>("resourceName_1").value = "ui_icon_reviewed";
            Assert.That(_window.SaveSettings(), Is.True, _window.Error);
            Assert.That(_window.Submit(), Is.False);
            using (var repository = new PsdImageSettingsRepository())
            {
                var saved = repository.Load(_guid);
                Assert.That(saved.Get(1).ResourceName, Is.EqualTo("ui_icon_reviewed"));
                Assert.That(saved.Get(2).ResourceName, Is.EqualTo("ui_icon_star"));
                Assert.That(saved.Get(2).Border, Is.EqualTo(new PsdImageBorder(1, 1, 1, 1)));
            }
        }

        [Test]
        public void ReopenedWindowReflectsUndoRedoWithoutReadingPixels()
        {
            var plan = Plan();
            var global = PsdImageExportSettings.instance.Capture(_guid);
            Open(plan, null, options: global);
            _window.rootVisualElement.Q<TextField>("resourceName_1").value = "ui_icon_star";
            Assert.That(_window.SaveSettings(), Is.True, _window.Error);
            _window.rootVisualElement.Q<TextField>("resourceName_1").value = "ui_icon_moon";
            Assert.That(_window.SaveSettings(), Is.True, _window.Error);
            _window.Close();
            Open(plan, null, options: PsdImageExportSettings.instance.Capture(_guid));
            Undo.PerformUndo();
            Assert.That(_window.rootVisualElement.Q<TextField>("resourceName_1").value, Is.EqualTo("ui_icon_star"));
            Undo.PerformRedo();
            Assert.That(_window.rootVisualElement.Q<TextField>("resourceName_1").value, Is.EqualTo("ui_icon_moon"));
            Assert.That(_window.PreviewTextureCount, Is.Zero);
        }

        [Test]
        public void StaleDocumentCannotSaveConfigurationOrDecodePreview()
        {
            bool current = true;
            Open(Plan(), null, () => current);
            _window.rootVisualElement.Q<TextField>("resourceName_1").value = "ui_icon_star";
            current = false;
            Assert.That(_window.SaveSettings(), Is.False);
            Assert.That(_window.Preview(1), Is.False);
            Assert.That(_window.PreviewTextureCount, Is.Zero);
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
        }

        [Test]
        public void SubmissionPersistsBeforeCallbackAndCancelledExportCanReopenAndRetry()
        {
            var plan = Plan();
            int attempts = 0;
            Action<PsdImageExportOptions> export = frozen =>
            {
                attempts++;
                var saved = PsdImageExportSettings.instance.Capture(_guid);
                Assert.That(saved.NodeSettings.Get(1).ResourceName, Is.EqualTo("ui_icon_star"));
                Assert.That(saved.NodeSettings.Get(2).ResourceName, Is.EqualTo("ui_icon_moon"));
                Assert.That(saved.AllowUnverifiedEffects, Is.True);
                Assert.That(saved.UsePng, Is.True);
                frozen.ReadOnlyCommonRoots = new[] { "不应泄漏到窗口" };
                if (attempts == 1) throw new OperationCanceledException("模拟用户取消");
            };
            Open(plan, export, options: new PsdImageExportOptions { Deduplicate = false });
            var nameInput = _window.rootVisualElement.Q<TextField>("resourceName_1");
            nameInput.value = "ui_icon_star";
            _window.rootVisualElement.Q<TextField>("resourceName_2").value = "ui_icon_moon";
            var settings = Settings();
            settings.rootVisualElement.Q<Toggle>("allowUnverifiedEffects").value = true;
            Assert.That(settings.Apply(), Is.True, settings.Error);
            Assert.That(_window.Submit(), Is.False);
            Assert.That(_window.Error, Does.Contain("模拟用户取消"));
            Assert.That(_window.rootVisualElement.Q<TextField>("resourceName_1"), Is.SameAs(nameInput));
            Assert.That(_window.CaptureOptions().ReadOnlyCommonRoots, Is.Empty);
            _window.Close();
            Open(plan, export, options: PsdImageExportSettings.instance.Capture(_guid));
            Assert.That(_window.rootVisualElement.Q<TextField>("resourceName_1").value, Is.EqualTo("ui_icon_star"));
            Assert.That(_window.Submit(), Is.True, _window.Error);
            Assert.That(_window.Submit(), Is.False);
            Assert.That(attempts, Is.EqualTo(2));
        }

        [Test]
        public void SubmissionSaveFailureLeavesNewerConfigurationAndNeverCallsExport()
        {
            var plan = Plan();
            int exports = 0;
            Open(plan, _ => exports++, options: new PsdImageExportOptions { Deduplicate = false });
            _window.rootVisualElement.Q<TextField>("resourceName_1").value = "ui_icon_star";
            _window.rootVisualElement.Q<TextField>("resourceName_2").value = "ui_icon_moon";
            using (var external = new PsdImageSettingsRepository())
            {
                var newer = new PsdImageExportState(new[]
                {
                    new System.Collections.Generic.KeyValuePair<int, PsdImageNodeSettings>(1,
                        new PsdImageNodeSettings("ui_icon_heart"))
                });
                external.Save(_guid, newer);
                Assert.That(_window.Submit(), Is.False);
                Assert.That(exports, Is.Zero);
                Assert.That(external.Load(_guid), Is.EqualTo(newer));
                Assert.That(PsdImageExportSettings.instance.Capture(_guid).AllowUnverifiedEffects,
                    Is.EqualTo(_globalsBefore.AllowUnverifiedEffects));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PngPreviewUsesTheSameOriginalFileAndSliceAsExport(bool otherFile)
        {
            string folder = "Assets/PsdUiWorkbench/Tests/ImagePreview_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", System.IO.Path.GetFileName(folder));
            Sprite slice = null;
            try
            {
                void WritePng(string path, byte offset)
                {
                    var texture = new Texture2D(4, 2, TextureFormat.RGBA32, false);
                    try
                    {
                        texture.SetPixels32(Enumerable.Range(0, 8).Select(i => new Color32((byte)(offset + i), 54, 120, 127)).ToArray());
                        texture.Apply();
                        System.IO.File.WriteAllBytes(path, texture.EncodeToPNG());
                    }
                    finally { UnityEngine.Object.DestroyImmediate(texture); }
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                }
                WritePng(folder + "/first.png", 20);
                WritePng(folder + "/second.png", 90);
                _guid = AssetDatabase.AssetPathToGUID(folder + "/first.png");
                string imagePath = folder + (otherFile ? "/second.png" : "/first.png");
                slice = Sprite.Create(AssetDatabase.LoadAssetAtPath<Texture2D>(imagePath),
                    new Rect(1, 0, 2, 1), new Vector2(0.5f, 0.5f), 100);
                var document = new PsdDocumentSnapshot(_guid, 200, 200, new[]
                {
                    new PsdNode(1, null, "SkillIcon", false, true, true, false, "slice", new PixelRect(100, 120, 2, 1), 0)
                });
                var plan = PsdPrefabPlanner.Build(document, new PsdVisibilityState());
                _window = PsdImageExportWindow.OpenForSelection(plan, new PsdImageExportOptions(), null,
                    () => true, _ => slice);
                _window.CreateGUI();
                Assert.That(_window.Preview(1), Is.True, _window.Error);
                var images = _window.rootVisualElement.Q("previewCards").Query<Image>().ToList();
                Assert.That(images, Has.Count.EqualTo(1));
                foreach (var image in images)
                {
                    var texture = (Texture2D)image.image;
                    Assert.That(texture.width, Is.EqualTo(2));
                    Assert.That(texture.height, Is.EqualTo(1));
                    Assert.That(texture.GetPixels32()[0], Is.EqualTo(new Color32((byte)(otherFile ? 91 : 21), 54, 120, 127)));
                }
                _window.Close();
                Assert.That(_window.PreviewTextureCount, Is.Zero);
            }
            finally
            {
                if (_window != null) _window.Close();
                if (slice != null) UnityEngine.Object.DestroyImmediate(slice);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [TestCase(PsdImageNineSliceMode.Inherit, true, 1)]
        [TestCase(PsdImageNineSliceMode.Disabled, true, 1)]
        [TestCase(PsdImageNineSliceMode.Automatic, false, 1)]
        [TestCase(PsdImageNineSliceMode.Manual, false, 1)]
        [TestCase(PsdImageNineSliceMode.Automatic, true, 3)]
        public void PreviewOnlyShowsComparisonForActualPixelCompression(PsdImageNineSliceMode mode, bool repeated, int count)
        {
            string folder = "Assets/PsdUiWorkbench/Tests/ImagePreview_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", System.IO.Path.GetFileName(folder));
            var original = new Texture2D(117, 118, TextureFormat.RGBA32, false);
            Sprite sprite = null;
            try
            {
                original.SetPixels32(Enumerable.Range(0, 117 * 118).Select(i => repeated
                    ? new Color32(20, 54, 120, 255)
                    : new Color32((byte)(i % 117), (byte)(i / 117), 120, 255)).ToArray());
                original.Apply();
                string path = folder + "/preview.png";
                System.IO.File.WriteAllBytes(path, original.EncodeToPNG());
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                _guid = AssetDatabase.AssetPathToGUID(path);
                sprite = Sprite.Create(AssetDatabase.LoadAssetAtPath<Texture2D>(path),
                    new Rect(0, 0, 117, 118), new Vector2(0.5f, 0.5f), 100);
                var plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(_guid, 117, 118, new[]
                {
                    new PsdNode(1, null, "SkillIcon", false, true, true, false, "preview", new PixelRect(0, 0, 117, 118), 0)
                }), new PsdVisibilityState());
                var options = new PsdImageExportOptions
                {
                    NodeSettings = new PsdImageExportState(new[]
                    {
                        new System.Collections.Generic.KeyValuePair<int, PsdImageNodeSettings>(1,
                            new PsdImageNodeSettings("ui_icon_skill", mode, mode == PsdImageNineSliceMode.Manual
                                ? new PsdImageBorder(1, 0, 0, 1) : default))
                    })
                };
                _window = PsdImageExportWindow.OpenForSelection(plan, options, null, () => true, _ => sprite);
                _window.CreateGUI();
                Assert.That(_window.Preview(1), Is.True, _window.Error);
                var images = _window.rootVisualElement.Q("previewCards").Query<Image>().ToList();
                Assert.That(images, Has.Count.EqualTo(count));
                Assert.That(_window.PreviewTextureCount, Is.EqualTo(count));
                Assert.That(images[0].image.width, Is.EqualTo(117));
                Assert.That(images[0].image.height, Is.EqualTo(118));
                string diagnostic = _window.rootVisualElement.Q<Label>("previewDiagnostic").text;
                if (count == 3)
                {
                    Assert.That(images[1].image.width, Is.EqualTo(4));
                    Assert.That(images[1].image.height, Is.EqualTo(4));
                    Assert.That(images[2].image.width, Is.EqualTo(117));
                    Assert.That(images[2].image.height, Is.EqualTo(118));
                    Assert.That(((Texture2D)images[2].image).GetPixels32(), Is.EqualTo(((Texture2D)images[0].image).GetPixels32()));
                    Assert.That(diagnostic, Does.Contain("同一节点"));
                    Assert.That(diagnostic, Does.Contain("不是三个节点"));
                }
                else if (mode == PsdImageNineSliceMode.Manual)
                    Assert.That(diagnostic, Does.Contain("仅设置手动 Border，未裁剪"));
                else if (mode == PsdImageNineSliceMode.Automatic)
                    Assert.That(diagnostic, Does.Contain("未找到"));
                Assert.That(_window.Preview(1), Is.True, _window.Error);
                Assert.That(_window.PreviewTextureCount, Is.EqualTo(count), "重复预览应释放旧缓存");
                var editor = _window.OpenNineSliceEditor(1);
                Assert.That(editor, Is.Not.Null, _window.Error);
                Assert.That(editor.SetBorder(new PsdImageBorder(1, 1, 0, 1)), Is.True);
                Assert.That(editor.Apply(), Is.True, editor.Error);
                Assert.That(_window.rootVisualElement.Q("previewCards").Query<Image>().ToList(), Is.Empty,
                    "编辑九宫格应释放旧处理详情，而不是依赖主卡片缩略图的纹理数量");
            }
            finally
            {
                if (_window != null) _window.Close();
                if (sprite != null) UnityEngine.Object.DestroyImmediate(sprite);
                UnityEngine.Object.DestroyImmediate(original);
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void CommonCandidateShowsShortSourceAndKeepsComparisonDetailsBelowImages()
        {
            string folderName = "ImageReviewPreview_" + Guid.NewGuid().ToString("N");
            string folder = "Assets/PsdUiWorkbench/Tests/" + folderName;
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", folderName);
            try
            {
                const int size = 8;
                string png = folder + "/target.png";
                var texture = new Texture2D(size, size, TextureFormat.RGBA32, false);
                try
                {
                    texture.SetPixels32(Enumerable.Repeat(new Color32(104, 23, 30, 255), size * size).ToArray());
                    texture.Apply();
                    System.IO.File.WriteAllBytes(png, texture.EncodeToPNG());
                }
                finally { UnityEngine.Object.DestroyImmediate(texture); }
                AssetDatabase.ImportAsset(png, ImportAssetOptions.ForceSynchronousImport);
                var importer = (TextureImporter)AssetImporter.GetAtPath(png);
                importer.textureType = TextureImporterType.Sprite;
                importer.spriteImportMode = SpriteImportMode.Single;
                importer.SaveAndReimport();
                var sprite = AssetDatabase.LoadAssetAtPath<Sprite>(png);
                _guid = AssetDatabase.AssetPathToGUID(png);
                var plan = PsdPrefabPlanner.Build(new PsdDocumentSnapshot(_guid, size, size, new[]
                {
                    new PsdNode(1, null, "ReviveButton", false, true, true, false, "1",
                        new PixelRect(0, 0, size, size), 0)
                }), new PsdVisibilityState());
                var options = new PsdImageExportOptions
                {
                    DocumentFolder = "Target",
                    ImageRoot = folder + "/Generated",
                    CommonRoot = folder + "/Common",
                    NodeSettings = new PsdImageExportState(new[]
                    {
                        new System.Collections.Generic.KeyValuePair<int, PsdImageNodeSettings>(1,
                            new PsdImageNodeSettings("ui_bg_revive"))
                    })
                };
                AssetDatabase.CreateFolder(folder, "Common");
                string common = options.CommonRoot + "/ui_btn_evacuate.png";
                using (var fixture = PsdImageExportSession.Prepare(plan, _ => sprite, options))
                    Assert.That(AssetDatabase.CopyAsset(fixture.Assets[1].AssetPath, common), Is.True);
                _window = PsdImageExportWindow.OpenForSelection(plan, options, null, () => true, _ => sprite);
                _window.CreateGUI();
                Assert.That(_window.PrepareInlineReview(), Is.True, _window.Error);
                var root = _window.rootVisualElement;
                Assert.That(root.Q("node_1").Query<Label>().ToList().Any(label => label.text.Contains("默认 · Common / ui_btn_evacuate")));
                var candidates = root.Q<Foldout>("reuseCandidates_1");
                Assert.That(candidates.Query<Label>().ToList().Any(label => label.text.Contains(folder)), Is.False);
                candidates.value = true;
                var preview = candidates.Query<Button>().ToList().Single(button => button.text == "预览");
                using (var click = NavigationSubmitEvent.GetPooled())
                {
                    click.target = preview;
                    preview.SendEvent(click);
                }
                var cards = root.Q("previewCards");
                var metrics = root.Q<Label>("reusePreviewMetrics");
                var detail = root.Q<Label>("previewDiagnostic");
                Assert.That(cards.Query<Image>().ToList(), Has.Count.EqualTo(2), _window.Error);
                Assert.That(cards.parent, Is.SameAs(detail.parent));
                Assert.That(metrics.parent, Is.SameAs(cards.parent));
                Assert.That(cards.parent.IndexOf(metrics), Is.EqualTo(cards.parent.IndexOf(cards) + 1));
                Assert.That(detail.parent.IndexOf(detail), Is.GreaterThan(cards.parent.IndexOf(metrics)));
                Assert.That(metrics.text, Does.Contain("匹配分 100.00%").And.Contain("整体 MAE 0.00000000")
                    .And.Contain("最大分块 MAE 0.00000000").And.Contain("阈值").And.Contain("上限"));
                Assert.That(detail.text, Does.Contain(common));
                Assert.That(_window.SaveSettings(), Is.True, _window.Error);
                _window.Close();
                // 打开窗口传入的草稿会覆盖同 ID 的已保存项，此处重新读取已确认的 Common 关系。
                options.NodeSettings = PsdImageExportSettings.instance.Capture(_guid).NodeSettings;
                _window = PsdImageExportWindow.OpenForSelection(plan, options, null, () => true, _ => sprite);
                _window.CreateGUI();
                Assert.That(_window.PrepareInlineReview(), Is.True, _window.Error);
                Assert.That(_window.ReviewPlan.Groups.Single().MemberIds, Is.EqualTo(new[] { 1 }));
                Assert.That(_window.rootVisualElement.Q("imageGroup_1").Q<Button>("reuseGroup_1"), Is.Null);
                Assert.That(_window.CaptureOptions().NodeSettings.Get(1).VisualReuse?.IsAsset, Is.True);
            }
            finally
            {
                if (_window != null) _window.Close();
                AssetDatabase.DeleteAsset(folder);
            }
        }

        [Test]
        public void SettingsOpeningEditingAndCancelDoNotPersistOrChangeParent()
        {
            Open(Plan(), null);
            var before = _window.CaptureOptions();
            string path = PsdImageExportSettings.SettingsPath;
            byte[] disk = System.IO.File.Exists(path) ? System.IO.File.ReadAllBytes(path) : null;
            foreach (string name in new[] { "sourceMode", "prefabRoot", "imageRoot", "commonRoot", "readOnlyCommonRoots",
                "documentFolder", "deduplicate", "promoteManagedResources", "autoNineSlice", "allowUnverifiedEffects" })
                Assert.That(_window.rootVisualElement.Q(name), Is.Null, "主审核页不应保留全局控件：" + name);
            var settings = Settings();
            Assert.That(_window.OpenExportSettings(), Is.SameAs(settings));
            settings.rootVisualElement.Q<DropdownField>("sourceMode").index = 1;
            settings.rootVisualElement.Q<TextField>("imageRoot").value = "Assets/Cancelled_" + Guid.NewGuid().ToString("N");
            string cancelledRoot = "Assets/CancelledPrefabs_" + Guid.NewGuid().ToString("N");
            settings.rootVisualElement.Q<TextField>("prefabRoot").value = cancelledRoot;
            settings.rootVisualElement.Q<Toggle>("autoNineSlice").value = !before.AutoNineSlice;
            settings.CreateGUI();
            Assert.That(settings.rootVisualElement.Q<TextField>("prefabRoot").value, Is.EqualTo(cancelledRoot));
            Assert.That(_window.CaptureOptions().UsePng, Is.EqualTo(before.UsePng));
            settings.Close();
            Assert.That(settings.Apply(), Is.False);
            Assert.That(_window.CaptureOptions().ImageRoot, Is.EqualTo(before.ImageRoot));
            Assert.That(_window.CaptureOptions().AutoNineSlice, Is.EqualTo(before.AutoNineSlice));
            Assert.That(_window.CaptureOptions().PrefabRoot, Is.EqualTo(before.PrefabRoot));
            Assert.That(System.IO.Directory.Exists(cancelledRoot), Is.False);
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
            Assert.That(System.IO.File.Exists(path), Is.EqualTo(disk != null));
            if (disk != null) Assert.That(System.IO.File.ReadAllBytes(path), Is.EqualTo(disk));
            Assert.That(_window.PreviewTextureCount, Is.Zero);
        }

        [Test]
        public void SettingsApplyMergesLatestNodeDraftAndOnlyChangesItsOwnParent()
        {
            var plan = Plan();
            Open(plan, null, options: new PsdImageExportOptions
            {
                NodeSettings = new PsdImageExportState(new[]
                {
                    new System.Collections.Generic.KeyValuePair<int, PsdImageNodeSettings>(1,
                        new PsdImageNodeSettings("ui_icon_manual", PsdImageNineSliceMode.Manual, new PsdImageBorder(2, 0, 0, 0)))
                })
            });
            string globalPath = PsdImageExportSettings.SettingsPath;
            byte[] globalDisk = System.IO.File.Exists(globalPath) ? System.IO.File.ReadAllBytes(globalPath) : null;
            string imageRoot = "Assets/ApplyDraft_" + Guid.NewGuid().ToString("N");
            string prefabRoot = "Assets/ApplyPrefabDraft_" + Guid.NewGuid().ToString("N");
            var other = PsdImageExportWindow.OpenForSelection(plan, new PsdImageExportOptions(), null, () => true);
            try
            {
                other.CreateGUI();
                var otherSettings = other.OpenExportSettings();
                otherSettings.CreateGUI();
                var settings = Settings();
                Assert.That(settings, Is.Not.SameAs(otherSettings));
                settings.rootVisualElement.Q<DropdownField>("sourceMode").index = 1;
                settings.rootVisualElement.Q<Toggle>("autoNineSlice").value = true;
                settings.rootVisualElement.Q<Toggle>("allowUnverifiedEffects").value = true;
                settings.rootVisualElement.Q<TextField>("imageRoot").value = imageRoot;
                settings.rootVisualElement.Q<TextField>("prefabRoot").value = prefabRoot;
                settings.rootVisualElement.Q<TextField>("commonRoot").value = imageRoot + "/Common";
                settings.rootVisualElement.Q<TextField>("documentFolder").value = "Document_" + Guid.NewGuid().ToString("N");
                settings.rootVisualElement.Q<TextField>("readOnlyCommonRoots").value = imageRoot + "/ReadOnlyA\n" + imageRoot + "/ReadOnlyB";
                settings.rootVisualElement.Q<Toggle>("deduplicate").value = false;
                settings.rootVisualElement.Q<Toggle>("promoteManagedResources").value = false;
                _window.rootVisualElement.Q<TextField>("resourceName_1").value = "ui_icon_latest";
                _window.ShowSelection(new[] { 1 });
                Assert.That(settings.Apply(), Is.True, settings.Error);
                var applied = _window.CaptureOptions();
                Assert.That(applied.UsePng, Is.False);
                Assert.That(applied.AutoNineSlice, Is.True);
                Assert.That(applied.AllowUnverifiedEffects, Is.True);
                Assert.That(applied.ImageRoot, Is.EqualTo(imageRoot));
                Assert.That(applied.PrefabRoot, Is.EqualTo(prefabRoot));
                Assert.That(applied.CommonRoot, Is.EqualTo(imageRoot + "/Common"));
                Assert.That(applied.DocumentFolder, Does.StartWith("Document_"));
                Assert.That(applied.ReadOnlyCommonRoots, Is.EqualTo(new[] { imageRoot + "/ReadOnlyA", imageRoot + "/ReadOnlyB" }));
                Assert.That(applied.Deduplicate, Is.False);
                Assert.That(applied.PromoteManagedResources, Is.False);
                Assert.That(applied.NodeSettings.Get(1).ResourceName, Is.EqualTo("ui_icon_latest"));
                Assert.That(applied.NodeSettings.Get(1).NineSliceMode, Is.EqualTo(PsdImageNineSliceMode.Manual));
                Assert.That(applied.NodeSettings.Get(1).Border.Left, Is.EqualTo(2));
                Assert.That(_window.rootVisualElement.Q("node_1").ClassListContains("image-export-selected"), Is.True);
                Assert.That(_window.rootVisualElement.Q("node_2").ClassListContains("image-export-selected"), Is.False);
                Assert.That(_window.rootVisualElement.Q<Label>("nameError_2").text, Is.Empty);
                Assert.That(other.CaptureOptions().UsePng, Is.True);
                Assert.That(other.CaptureOptions().AutoNineSlice, Is.False);
                Assert.That(other.OpenExportSettings(), Is.SameAs(otherSettings));
                Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
                var globals = PsdImageExportSettings.instance.Capture(_guid);
                Assert.That(globals.UsePng, Is.EqualTo(_globalsBefore.UsePng));
                Assert.That(globals.AutoNineSlice, Is.EqualTo(_globalsBefore.AutoNineSlice));
                Assert.That(globals.AllowUnverifiedEffects, Is.EqualTo(_globalsBefore.AllowUnverifiedEffects));
                Assert.That(globals.ImageRoot, Is.EqualTo(_globalsBefore.ImageRoot));
                Assert.That(globals.PrefabRoot, Is.EqualTo(_globalsBefore.PrefabRoot));
                Assert.That(System.IO.Directory.Exists(prefabRoot), Is.False);
                Assert.That(System.IO.File.Exists(globalPath), Is.EqualTo(globalDisk != null));
                if (globalDisk != null) Assert.That(System.IO.File.ReadAllBytes(globalPath), Is.EqualTo(globalDisk));
                var reopened = Settings();
                Assert.That(reopened.rootVisualElement.Q<DropdownField>("sourceMode").index, Is.EqualTo(1));
                Assert.That(reopened.rootVisualElement.Q<TextField>("prefabRoot").value, Is.EqualTo(prefabRoot));
            }
            finally { other.Close(); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PrefabDestinationPreviewUsesWorkbenchRootAndStaysAvailableInBothSourceModes(bool png)
        {
            var plan = Plan();
            Open(plan, null);
            var settings = Settings();
            settings.rootVisualElement.Q<DropdownField>("sourceMode").index = png ? 0 : 1;
            string root = "Assets/PreviewPrefabs_" + Guid.NewGuid().ToString("N");
            settings.rootVisualElement.Q<TextField>("prefabRoot").value =
                System.IO.Path.Combine(Application.dataPath, System.IO.Path.GetFileName(root)) + System.IO.Path.DirectorySeparatorChar;
            var field = settings.rootVisualElement.Q<TextField>("prefabRoot");
            Assert.That(field.parent, Is.Not.SameAs(settings.rootVisualElement.Q("pngSettings")));
            Assert.That(field.ClassListContains("image-export-hidden"), Is.False);
            Assert.That(settings.rootVisualElement.Q<Label>("prefabPathPreview").text,
                Does.EndWith(root + "/" + plan.RootName + "/" + plan.RootName + ".prefab"));
            Assert.That(settings.Apply(), Is.True, settings.Error);
            Assert.That(_window.CaptureOptions().PrefabRoot, Is.EqualTo(root));
            Assert.That(_window.CaptureOptions().UsePng, Is.EqualTo(png));
            Assert.That(System.IO.Directory.Exists(root), Is.False);
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
        }

        [TestCase("../outside")]
        [TestCase("Assets/../outside")]
        [TestCase("Assets/Bad:Name")]
        [TestCase("Assets/CON")]
        [TestCase("Assets/Trailing.")]
        public void InvalidPrefabRootRejectsApplyInBothSourceModes(string root)
        {
            Open(Plan(), null);
            var before = _window.CaptureOptions();
            var settings = Settings();
            settings.rootVisualElement.Q<TextField>("prefabRoot").value = root;
            Assert.That(settings.rootVisualElement.Q<Label>("prefabPathPreview").text, Does.Contain("无效"));
            Assert.That(settings.Apply(), Is.False);
            settings.rootVisualElement.Q<DropdownField>("sourceMode").index = 1;
            Assert.That(settings.Apply(), Is.False);
            Assert.That(_window.CaptureOptions().PrefabRoot, Is.EqualTo(before.PrefabRoot));
            Assert.That(_window.CaptureOptions().UsePng, Is.EqualTo(before.UsePng));
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
        }

        [TestCase("imageRoot", "../outside")]
        [TestCase("commonRoot", "Assets/../outside")]
        [TestCase("readOnlyCommonRoots", "Assets/Good\noutside")]
        [TestCase("documentFolder", "nested/folder")]
        public void SettingsInvalidPathsDoNotApply(string field, string value)
        {
            Open(Plan(), null);
            var before = _window.CaptureOptions();
            var settings = Settings();
            settings.rootVisualElement.Q<TextField>(field).value = value;
            settings.rootVisualElement.Q<Toggle>("autoNineSlice").value = !before.AutoNineSlice;
            Assert.That(settings.Apply(), Is.False);
            Assert.That(settings.Error, Does.Contain("未应用"));
            Assert.That(_window.CaptureOptions().AutoNineSlice, Is.EqualTo(before.AutoNineSlice));
            Assert.That(_window.CaptureOptions().ImageRoot, Is.EqualTo(before.ImageRoot));
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
            settings.rootVisualElement.Q<DropdownField>("sourceMode").index = 1;
            Assert.That(settings.Apply(), Is.True, "兼容模式不要求 PNG 路径：" + settings.Error);
            Assert.That(_window.CaptureOptions().UsePng, Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SettingsRejectApplyAfterParentClosedOrDocumentExpired(bool close)
        {
            bool current = true;
            Open(Plan(), null, () => current);
            var settings = Settings();
            settings.rootVisualElement.Q<Toggle>("autoNineSlice").value = true;
            if (close) _window.Close();
            else current = false;
            Assert.That(settings.Apply(), Is.False);
            Assert.That(_window.CaptureOptions().AutoNineSlice, Is.False);
            Assert.That(AssetDatabase.LoadMainAssetAtPath(PsdImageSettingsRepository.GetConfigPath(_guid)), Is.Null);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SettingsSaveAndSubmitKeepSingleUndoTransactionAndInvalidateOldChildren(bool submit)
        {
            var plan = Plan();
            var options = _globalsBefore.Snapshot();
            options.Deduplicate = false;
            Open(plan, _ => { }, options: options);
            _window.rootVisualElement.Q<TextField>("resourceName_1").value = "ui_icon_before";
            _window.rootVisualElement.Q<TextField>("resourceName_2").value = "ui_icon_other";
            Assert.That(_window.SaveSettings(), Is.True, _window.Error);
            var settings = Settings();
            settings.rootVisualElement.Q<Toggle>("autoNineSlice").value = !_globalsBefore.AutoNineSlice;
            string prefabRoot = "Assets/SavedPrefabs_" + Guid.NewGuid().ToString("N");
            settings.rootVisualElement.Q<TextField>("prefabRoot").value = prefabRoot;
            Assert.That(settings.Apply(), Is.True, settings.Error);
            _window.rootVisualElement.Q<TextField>("resourceName_1").value = "ui_icon_after";
            var obsolete = Settings();
            Assert.That(submit ? _window.Submit() : _window.SaveSettings(), Is.True, _window.Error);
            Assert.That(obsolete.Apply(), Is.False);
            Assert.That(PsdImageExportSettings.instance.PrefabRoot, Is.EqualTo(prefabRoot));
            Assert.That(System.IO.Directory.Exists(prefabRoot), Is.False);
            if (submit)
            {
                Assert.That(_window.OpenExportSettings(), Is.Null);
                _window.Close();
                Open(plan, null, options: PsdImageExportSettings.instance.Capture(_guid));
            }
            var beforeUndo = Settings();
            Undo.PerformUndo();
            Assert.That(beforeUndo.Apply(), Is.False);
            var undone = _window.CaptureOptions();
            Assert.That(undone.NodeSettings.Get(1).ResourceName, Is.EqualTo("ui_icon_before"));
            Assert.That(undone.AutoNineSlice, Is.EqualTo(_globalsBefore.AutoNineSlice));
            Assert.That(undone.PrefabRoot, Is.EqualTo(_globalsBefore.PrefabRoot));
            Assert.That(PsdImageExportSettings.instance.PrefabRoot, Is.EqualTo(_globalsBefore.PrefabRoot));
            var beforeRedo = Settings();
            Undo.PerformRedo();
            Assert.That(beforeRedo.Apply(), Is.False);
            var redone = _window.CaptureOptions();
            Assert.That(redone.NodeSettings.Get(1).ResourceName, Is.EqualTo("ui_icon_after"));
            Assert.That(redone.AutoNineSlice, Is.EqualTo(!_globalsBefore.AutoNineSlice));
            Assert.That(redone.PrefabRoot, Is.EqualTo(prefabRoot));
            Assert.That(PsdImageExportSettings.instance.PrefabRoot, Is.EqualTo(prefabRoot));
            Assert.That(_window.PreviewTextureCount, Is.Zero);
        }
    }
}
