using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using NUnit.Framework;
using PsdUiWorkbench.AiNaming;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using PsdUiWorkbench.Presentation;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdAiPanelTests
    {
        private PsdAiNamingSettings _settings;

        [OneTimeSetUp]
        public void CreateTestSettings()
        {
            _settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            _settings.Provider = PsdAiProvider.Zhipu;
            _settings.Model = "glm-4.6v";
            _settings.UseComponentPrefixes = false;
            _settings.AutoPinAfterApply = false;
        }

        [OneTimeTearDown]
        public void DisposeTestSettings() => UnityEngine.Object.DestroyImmediate(_settings);

        public sealed class PanelHost : EditorWindow { }
        private sealed class Client : IPsdAiNamingClient
        {
            public bool Release;
            public int Calls;
            public Func<string, int, PsdAiSuggestion> Suggestion;
            public IEnumerator Analyze(PsdAiNamingSnapshot snapshot, PsdAiRequestSettings settings, Action<IReadOnlyList<PsdAiSuggestion>> completed)
            {
                Calls++;
                while (!Release) yield return null;
                completed(snapshot.NodeKeys.Select((key, i) =>
                    Suggestion?.Invoke(key, i) ?? new PsdAiSuggestion(key, "Name" + i, "中文理由", false)).ToArray());
            }
            public void Dispose() { }
        }
        private sealed class Preview : IPsdAiPreviewProvider
        {
            public PsdAiPreviewResult Capture(PsdDocumentSnapshot document, IReadOnlyList<int> targets, PsdVisibilityState visibility, Func<string, Sprite> resolve)
                => new PsdAiPreviewResult(Array.Empty<PsdAiImage>(), Array.Empty<int>());
        }
        private sealed class Repository : IPsdNodeNameRepository
        {
            public int Saves;
            public PsdNodeNameState Load(string guid) => new PsdNodeNameState();
            public void Save(string guid, PsdNodeNameState state) { Saves++; }
        }
        private static PsdSession Session(Repository repository = null)
        {
            var session = new PsdSession(nameRepository: repository);
            session.Refresh(new PsdDocumentSnapshot("fake", 100, 100, new[] {
                new PsdNode(1, null, "Group", true, false, true, false, "", new PixelRect(0, 0, 20, 20), 0),
                new PsdNode(2, 1, "Child", false, false, true, false, "", new PixelRect(0, 0, 20, 20), 1) }));
            return session;
        }
        private static void Click(PsdAiNamingPanel panel, string name)
        {
            var button = panel.Q<Button>(name);
            button.Focus();
            using (var submit = NavigationSubmitEvent.GetPooled())
            {
                submit.target = button;
                button.SendEvent(submit);
            }
        }

        [UnityTest]
        public IEnumerator SettingsButtonOpensReusesAndReopensOwnedWindowWithoutSendingRequests()
        {
            var existing = Resources.FindObjectsOfTypeAll<PsdAiNamingSettingsWindow>()
                .Select(window => window.GetInstanceID()).ToHashSet();
            var client = new Client();
            var session = Session();
            var host = ScriptableObject.CreateInstance<PanelHost>();
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, client, new Preview()))
            using (var panel = new PsdAiNamingPanel(session, controller, () => new[] { 1 }))
            {
                PsdAiNamingSettingsWindow[] Owned() => Resources.FindObjectsOfTypeAll<PsdAiNamingSettingsWindow>()
                    .Where(window => !existing.Contains(window.GetInstanceID())).ToArray();
                void PressSettings()
                {
                    var button = panel.Q<Button>("openSettings");
                    Assert.That(button.enabledInHierarchy, Is.True);
                    var input = new Event
                    {
                        type = EventType.MouseDown, button = 0, clickCount = 1,
                        mousePosition = button.worldBound.center
                    };
                    using (var down = PointerDownEvent.GetPooled(input))
                    {
                        down.target = button;
                        button.SendEvent(down);
                    }
                    input.type = EventType.MouseUp;
                    using (var up = PointerUpEvent.GetPooled(input))
                    {
                        up.target = button;
                        button.SendEvent(up);
                    }
                }
                try
                {
                    host.position = new Rect(100, 100, 500, 700);
                    host.rootVisualElement.Add(panel);
                    host.ShowUtility();
                    yield return null;
                    PressSettings();
                    yield return null;
                    Assert.That(Owned(), Has.Length.EqualTo(1), "鼠标点击必须打开独立设置窗口。");
                    var first = Owned().Single();
                    Assert.That(first.titleContent.text, Is.EqualTo("AI 设置"));
                    Assert.That(first.rootVisualElement.childCount, Is.GreaterThan(0));
                    PressSettings();
                    yield return null;
                    Assert.That(Owned().Single(), Is.SameAs(first), "重复点击应聚焦同一窗口。");
                    first.Close();
                    yield return null;
                    Assert.That(Owned(), Is.Empty);
                    PressSettings();
                    yield return null;
                    Assert.That(Owned(), Has.Length.EqualTo(1), "关闭设置后应能重新打开。");
                    panel.Dispose();
                    yield return null;
                    Assert.That(Owned(), Is.Empty, "面板销毁必须关闭自己打开的设置窗口。");
                    Assert.That(client.Calls, Is.Zero);
                }
                finally
                {
                    panel.Dispose();
                    foreach (var window in Owned()) window.Close();
                    host.Close();
                }
            }
        }

        [UnityTest]
        public IEnumerator InvalidSavedModelExplainsProblemWithoutDisablingSelectedNodeOrSendingRequest()
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu;
            settings.Model = "glm-5.3-flash";
            settings.ReasoningEffort = PsdAiReasoningEffort.None;
            var session = Session();
            var client = new Client();
            using (var controller = new PsdAiNamingController(session, _ => null, settings: settings,
                client: client, previewProvider: new Preview()))
            using (var panel = new PsdAiNamingPanel(session, controller, () => new[] { 1 }))
            {
                var host = ScriptableObject.CreateInstance<PanelHost>();
                try
                {
                    host.rootVisualElement.Add(panel);
                    host.ShowUtility();
                    yield return null;
                    Assert.That(panel.Q<Button>("analyzeSelection").enabledSelf, Is.True);
                    Assert.That(panel.Q<Button>("analyzeSubtree").enabledSelf, Is.True);
                    Assert.That(panel.Q<Label>("modelIssue").text, Does.Contain("不支持关闭思考"));
                    Click(panel, "analyzeSelection");
                    Assert.That(controller.IsBusy, Is.False);
                    Assert.That(controller.Error, Does.Contain("不支持关闭思考"));
                    Assert.That(client.Calls, Is.Zero, "不兼容的模型设置不能发送请求。");
                    settings.ReasoningEffort = PsdAiReasoningEffort.Low;
                    panel.Refresh();
                    yield return null;
                    Assert.That(panel.Q<Label>("modelIssue").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                    Click(panel, "analyzeSelection");
                    Assert.That(controller.IsBusy, Is.True);
                    controller.Cancel();
                }
                finally
                {
                    host.Close();
                    UnityEngine.Object.DestroyImmediate(settings);
                }
            }
        }

        [UnityTest]
        public IEnumerator SelectedDocumentRootAnalyzesAllLayersThroughSubtreeButton()
        {
            var session = Session(); var client = new Client(); bool rootSelected = true;
            using (var controller = new PsdAiNamingController(session, _ => null, settings: _settings,
                client: client, previewProvider: new Preview()))
            using (var panel = new PsdAiNamingPanel(session, controller, () => Array.Empty<int>(), () => rootSelected))
            {
                var host = ScriptableObject.CreateInstance<PanelHost>();
                try
                {
                    host.rootVisualElement.Add(panel);
                    host.ShowUtility();
                    yield return null;
                    Assert.That(panel.Q<Button>("analyzeAll"), Is.Null);
                    Assert.That(panel.Q<Button>("analyzeSelection").enabledSelf, Is.False);
                    Assert.That(panel.Q<Button>("analyzeSubtree").enabledSelf, Is.True);
                    Click(panel, "analyzeSubtree");
                    Assert.That(controller.Rows.Select(row => row.LayerId), Is.EquivalentTo(new[] { 1, 2 }));
                    controller.Cancel();
                    rootSelected = false;
                    panel.RefreshSelection();
                    Assert.That(panel.Q<Button>("analyzeSubtree").enabledSelf, Is.False);
                }
                finally { host.Close(); }
            }
        }

        [UnityTest]
        public IEnumerator SelectionControlsScopeAndDisposeDoesNotOwnController()
        {
            var session = Session(); var client = new Client();
            IReadOnlyList<int> selected = Array.Empty<int>();
            using (var controller = new PsdAiNamingController(session, _ => null, settings: _settings,
                client: client, previewProvider: new Preview()))
            {
                var panel = new PsdAiNamingPanel(session, controller, () => selected);
                var host = ScriptableObject.CreateInstance<PanelHost>();
                try
                {
                    host.position = new Rect(100, 100, 420, 800);
                    host.rootVisualElement.Add(panel);
                    host.ShowUtility();
                    yield return null;
                    yield return null;
                    Assert.That(panel.Q<Button>("analyzeSelection").enabledSelf, Is.False);
                    selected = new[] { 1 }; panel.RefreshSelection();
                    Assert.That(panel.Q<Button>("analyzeSubtree").enabledSelf, Is.True);
                    Click(panel, "analyzeSelection");
                    Assert.That(controller.Rows.Select(r => r.LayerId), Is.EqualTo(new[] { 1 }));
                    Click(panel, "cancel");
                    Assert.That(controller.IsBusy, Is.False);
                    Click(panel, "analyzeSubtree");
                    Assert.That(controller.Rows.Select(r => r.LayerId), Is.EquivalentTo(new[] { 1, 2 }));
                    int closes = 0; panel.CloseRequested += () => closes++;
                    Click(panel, "close"); Assert.That(closes, Is.EqualTo(1));
                    panel.Dispose();
                    Assert.That(controller.IsBusy, Is.True, "面板不能释放或取消 Window 管理的控制器。");
                    Click(panel, "close"); Click(panel, "cancel");
                    Assert.That(closes, Is.EqualTo(1));
                    Assert.That(controller.IsBusy, Is.True);
                    controller.Cancel();
                }
                finally { panel.Dispose(); host.Close(); }
            }
        }

        [UnityTest]
        public IEnumerator PrimaryNodeDetailsEditOnlyCurrentDraftAndApplyOnlyItself()
        {
            var repository = new Repository(); var session = Session(repository);
            IReadOnlyList<int> selected = new[] { 1, 2 };
            session.SelectMany(selected, 1);
            using (var controller = new PsdAiNamingController(session, _ => null, _settings,
                new Client { Release = true }, new Preview()))
            using (var panel = new PsdAiNamingPanel(session, controller, () => selected))
            {
                var host = ScriptableObject.CreateInstance<PanelHost>();
                try
                {
                    host.position = new Rect(100, 100, 420, 800);
                    host.rootVisualElement.Add(panel); host.ShowUtility();
                    yield return null;
                    Assert.That(panel.Q<ListView>(), Is.Null, "右侧不能再有整批审核列表。");
                    Assert.That(panel.Q<Button>("apply"), Is.Null, "旧批量应用控件必须移出布局。");
                    Assert.That(panel.Q<Button>("discard"), Is.Null, "旧批量丢弃控件必须移出布局。");
                    Assert.That(panel.Q<VisualElement>("resultsToolbar"), Is.Null, "不能留下占空间的空工具栏。");
                    Assert.That(panel.Q<VisualElement>("nodeDetails").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                    Assert.That(panel.Q<VisualElement>("nodeDetails").layout.height, Is.Zero);
                    controller.Start(selected, false);
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    yield return null;
                    Assert.That(controller.IsBusy, Is.False);
                    Assert.That(panel.Q<VisualElement>("nodeDetails").userData, Is.EqualTo(1));
                    Assert.That(panel.Q<Label>("originalName").text, Does.Contain("Group"));
                    Assert.That(panel.Q<Label>("currentName").text, Does.Contain("Group"));
                    Assert.That(panel.Q<Label>("reason").text, Does.Contain("中文理由"));
                    int drafts = 0; panel.DraftChanged += () => drafts++;
                    panel.Q<TextField>("suggestedName").value = "FirstDraft";
                    Assert.That(drafts, Is.EqualTo(1));
                    Assert.That(controller.Rows.Single(row => row.LayerId == 1).SuggestedName, Is.EqualTo("FirstDraft"));
                    Assert.That(repository.Saves, Is.Zero);
                    panel.ShowNodeDetails(2);
                    panel.Q<TextField>("suggestedName").value = "SecondDraft";
                    Assert.That(controller.Rows.Single(row => row.LayerId == 1).SuggestedName, Is.EqualTo("FirstDraft"));
                    Assert.That(session.SelectedIds, Is.EqualTo(selected), "查看 chip 对应详情不得改变树多选。");
                    Click(panel, "applyNode");
                    yield return null;
                    Assert.That(repository.Saves, Is.EqualTo(1));
                    Assert.That(session.GetNodeName(2), Is.EqualTo("SecondDraft"));
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Group"));
                    Assert.That(controller.Rows.Single().LayerId, Is.EqualTo(1));
                    Assert.That(controller.Rows.Single().SuggestedName, Is.EqualTo("FirstDraft"));
                    Assert.That(controller.IsStale, Is.False);
                    Assert.That(panel.Q<VisualElement>("nodeDetails").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                    selected = new[] { 1 };
                    panel.RefreshSelection();
                    Assert.That(panel.Q<TextField>("suggestedName").value, Is.EqualTo("FirstDraft"));
                    Assert.That(controller.ApplyNodes(new[] { 1 }), Is.True);
                    yield return null;
                    Assert.That(controller.Rows, Is.Empty);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("FirstDraft"));
                    Assert.That(panel.Q<VisualElement>("nodeDetails").userData, Is.Null);
                    panel.Dispose();
                    panel.Q<TextField>("suggestedName").value = "Detached";
                    Assert.That(repository.Saves, Is.EqualTo(2));
                }
                finally { host.Close(); }
            }
        }

        [UnityTest]
        public IEnumerator ExplicitControllerApplyIgnoresLegacyRowCheckboxesAndDiscardClearsDetails()
        {
            var session = Session();
            IReadOnlyList<int> selected = new[] { 1 };
            using (var controller = new PsdAiNamingController(session, _ => null, _settings,
                new Client { Release = true }, new Preview()))
            using (var panel = new PsdAiNamingPanel(session, controller, () => selected))
            {
                var host = ScriptableObject.CreateInstance<PanelHost>();
                try
                {
                    host.rootVisualElement.Add(panel); host.ShowUtility();
                    controller.Start(new[] { 1, 2 }, false);
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    controller.Rows.Single(row => row.LayerId == 1).Selected = false;
                    controller.Rows.Single(row => row.LayerId == 2).Selected = true;
                    panel.Refresh();
                    Assert.That(controller.ApplyNodes(selected), Is.True);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Name0"));
                    Assert.That(session.GetNodeName(2), Is.EqualTo("Child"));
                    Assert.That(controller.Rows.Single().LayerId, Is.EqualTo(2));
                    Assert.That(controller.IsStale, Is.False);
                    selected = new[] { 2 };
                    panel.RefreshSelection();
                    Assert.That(controller.Rows.Single().CanApply, Is.True);
                    controller.Discard();
                    yield return null;
                    Assert.That(controller.Rows, Is.Empty);
                    Assert.That(session.GetNodeName(2), Is.EqualTo("Child"));
                    Assert.That(panel.Q<VisualElement>("nodeDetails").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                }
                finally { host.Close(); }
            }
        }

        [Test]
        public void ImportPreviewProtectsExistingNamesAndDoesNotPersist()
        {
            var repository = new Repository(); var session = Session(repository);
            session.SetNodeNames(new Dictionary<int, string> { [1] = "WorkbenchName" });
            int saves = repository.Saves;
            var preview = PsdAiLegacyMigration.BuildNameImport(session, "{\"layers\":[{\"id\":1,\"name\":\"OldGroup\"},{\"id\":2,\"name\":\"OldChild\"}]}");
            Assert.That(preview.Changes.ContainsKey(1), Is.False);
            Assert.That(preview.Changes.ContainsKey(2), Is.True);
            Assert.That(repository.Saves, Is.EqualTo(saves));
            Assert.That(session.GetNodeName(2), Is.EqualTo("Child"));
        }
        [UnityTest]
        public IEnumerator SelectedNodeDescriptionCanBeSavedReplacedAndClearedAndReviewCanBeDiscarded()
        {
            var session = Session();
            IReadOnlyList<int> selected = new[] { 1 };
            using (var controller = new PsdAiNamingController(session, _ => null, settings: _settings,
                client: new Client { Release = true }, previewProvider: new Preview()))
            using (var panel = new PsdAiNamingPanel(session, controller, () => selected))
            {
                var host = ScriptableObject.CreateInstance<PanelHost>();
                try
                {
                    host.position = new Rect(100, 100, 420, 800);
                    host.rootVisualElement.Add(panel);
                    host.ShowUtility();
                    yield return null;
                    panel.RefreshSelection();
                    var input = panel.Q<TextField>("annotationInput");
                    input.value = "背包左侧装备槽";
                    Assert.That(session.GetNodeAnnotation(1), Is.Empty, "编辑但未保存的描述不能进入状态。");
                    Click(panel, "saveAnnotation");
                    Assert.That(session.GetNodeAnnotation(1), Is.EqualTo("背包左侧装备槽"));
                    selected = new[] { 2 };
                    panel.RefreshSelection();
                    Assert.That(input.value, Is.Empty);
                    input.value = "消耗品";
                    Click(panel, "saveAnnotation");
                    selected = new[] { 1 };
                    panel.RefreshSelection();
                    Assert.That(input.value, Is.EqualTo("背包左侧装备槽"));
                    Click(panel, "analyzeSelection");
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(controller.Rows, Has.Count.EqualTo(1));
                    controller.Discard();
                    yield return null;
                    Assert.That(controller.Rows, Is.Empty);
                    Assert.That(panel.Q<VisualElement>("nodeDetails").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                    Click(panel, "clearAnnotation");
                    Assert.That(session.GetNodeAnnotation(1), Is.Empty);
                    selected = new[] { 1, 2 };
                    panel.RefreshSelection();
                    yield return null;
                    Assert.That(panel.Q<VisualElement>("annotationEditor").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                    Assert.That(session.GetNodeAnnotation(2), Is.EqualTo("消耗品"));
                }
                finally { host.Close(); }
            }
        }

        [UnityTest]
        public IEnumerator ConfidenceDetailsFollowSelectionAndLowReviewRemainsManuallyApplicable()
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu;
            settings.Model = "glm-4.6v";
            settings.UseComponentPrefixes = true;
            settings.AutoPinAfterApply = false;
            var prefixes = new Dictionary<string, string>
            {
                ["Button"] = "Btn", ["Image"] = "Img", ["TmpText"] = "TMTxt"
            };
            var repository = new Repository();
            var session = Session(repository);
            IReadOnlyList<int> selected = new[] { 1 };
            session.SelectMany(selected, 1);
            var client = new Client
            {
                Release = true,
                Suggestion = (key, i) => new PsdAiSuggestion(key, "Name" + i, "业务候选待确认", false,
                    i == 0 ? "Button" : "Image", i == 0 ? PsdAiConfidence.Low : PsdAiConfidence.High)
            };
            var host = ScriptableObject.CreateInstance<PanelHost>();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview(),
                    prefixRulesProvider: () => prefixes))
                using (var panel = new PsdAiNamingPanel(session, controller, () => selected))
                {
                    host.position = new Rect(100, 100, 500, 900);
                    host.rootVisualElement.Add(panel);
                    host.ShowUtility();
                    yield return null;
                    controller.Start(new[] { 1, 2 }, false);
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(controller.Rows, Has.Count.EqualTo(2));
                    var low = controller.Rows.Single(row => row.LayerId == 1);
                    Assert.That(low.Confidence, Is.EqualTo(PsdAiConfidence.Low));
                    Assert.That(panel.Q<Label>("uploadNotice").text, Does.Contain("业务判断上下文").And.Contain("密钥或敏感信息"));
                    Assert.That(low.NeedsReview, Is.True);
                    Assert.That(low.ComponentKind, Is.EqualTo("Button"));
                    Assert.That(low.SuggestedName, Is.EqualTo("Btn_Name0"));
                    Assert.That(low.CanApply, Is.True);
                    var confidence = panel.Q<Label>("businessConfidence");
                    Assert.That(confidence.text, Is.EqualTo("业务判断置信度：低（模型自评）"));
                    Assert.That(confidence.tooltip, Does.Contain("不是实测准确率"));
                    Assert.That(panel.Q<Label>("reason").text, Does.Contain("需复核"));
                    Assert.That(panel.Q<Button>("applyNode").enabledSelf, Is.True);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Group"));
                    Assert.That(repository.Saves, Is.Zero);
                    selected = new[] { 2 };
                    session.SelectMany(selected, 2);
                    panel.RefreshSelection();
                    Assert.That(confidence.text, Is.EqualTo("业务判断置信度：高（模型自评）"));
                    panel.ShowNodeDetails(1);
                    Assert.That(confidence.text, Is.EqualTo("业务判断置信度：低（模型自评）"));
                    selected = new[] { 1 };
                    session.SelectMany(selected, 1);
                    panel.RefreshSelection();
                    panel.Q<TextField>("suggestedName").value = "Btn_PlayerChoice";
                    Assert.That(low.Confidence, Is.EqualTo(PsdAiConfidence.Low));
                    Assert.That(low.ComponentKind, Is.EqualTo("Button"));
                    Click(panel, "applyNode");
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Btn_PlayerChoice"));
                    Assert.That(repository.Saves, Is.EqualTo(1));
                    Assert.That(controller.Rows.Single().LayerId, Is.EqualTo(2));
                    Assert.That(controller.Rows.Single().Confidence, Is.EqualTo(PsdAiConfidence.High));
                    Assert.That(confidence.text, Is.Empty);
                    Assert.That(confidence.ClassListContains("ai-hidden"), Is.True);
                    Assert.That(panel.Q<VisualElement>("nodeDetails").userData, Is.Null);
                    client.Suggestion = (key, i) => new PsdAiSuggestion(key, "Name" + i, "模型仍有不确定性", false,
                        i == 0 ? "Button" : "Image", PsdAiConfidence.Medium);
                    controller.Start(new[] { 1, 2 }, false);
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(confidence.text, Is.EqualTo("业务判断置信度：中（模型自评）"));
                    Assert.That(panel.Q<Button>("applyNode").enabledSelf, Is.True);
                    var existingSettings = Resources.FindObjectsOfTypeAll<PsdAiNamingSettingsWindow>()
                        .Select(window => window.GetInstanceID()).ToHashSet();
                    Click(panel, "openSettings");
                    yield return null;
                    yield return null;
                    var settingsWindow = Resources.FindObjectsOfTypeAll<PsdAiNamingSettingsWindow>()
                        .Single(window => !existingSettings.Contains(window.GetInstanceID()));
                    settingsWindow.rootVisualElement.Q<TextField>("businessContext").value = "变更后的业务背景";
                    Assert.That(controller.IsStale, Is.True, "修改业务背景后旧建议必须失效。");
                    Assert.That(controller.Rows, Has.Count.EqualTo(2), "失效保留建议，不能自动应用或丢弃。");
                    Assert.That(panel.Q<Button>("applyNode").enabledSelf, Is.False);
                    Assert.That(panel.Q<Label>("status").text, Does.Contain("重新分析"));
                    settingsWindow.Close();
                    controller.Discard();
                    Assert.That(confidence.text, Is.Empty);
                    Assert.That(confidence.ClassListContains("ai-hidden"), Is.True);
                    settings.UseComponentPrefixes = false;
                    client.Suggestion = null;
                    controller.Start(new[] { 1 }, false);
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(controller.Rows.Single().Confidence, Is.Null, "普通命名没有业务判断置信度。");
                    Assert.That(panel.Q<TextField>("suggestedName").value, Is.EqualTo("Btn_Name0"),
                        "普通命名沿用节点已有前缀，不因隐藏置信度而剥离。");
                    Assert.That(confidence.text, Is.Empty);
                    Assert.That(confidence.ClassListContains("ai-hidden"), Is.True);
                    panel.Dispose();
                    Assert.That(confidence.text, Is.Empty);
                }
            }
            finally
            {
                host.Close();
                UnityEngine.Object.DestroyImmediate(settings);
            }
        }

        [UnityTest]
        public IEnumerator TreeAndDetailShareDraftWhileSingleApplyKeepsOtherChipsAndControllerFinishesPending()
        {
            var repository = new Repository();
            var session = Session(repository);
            using (var controller = new PsdAiNamingController(session, _ => null, _settings,
                new Client { Release = true }, new Preview()))
            {
                var host = ScriptableObject.CreateInstance<PanelHost>();
                var tree = new PsdLayerTree();
                tree.style.width = 600;
                tree.style.height = 240;
                tree.style.flexBasis = 240;
                tree.style.flexGrow = 0;
                tree.style.flexShrink = 0;
                tree.SetDocument(session, "联动");
                using (var panel = new PsdAiNamingPanel(session, controller,
                    () => tree.selectedIds.Where(id => session.Document.Find(id) != null).ToArray()))
                {
                    void SyncSuggestions() => tree.SetNamingSuggestions(controller.Rows.Select(row =>
                        new PsdNamingSuggestion(row.LayerId, row.SuggestedName, row.Reason, row.NeedsReview,
                            row.CanApply && !controller.IsBusy && !controller.IsStale)));
                    controller.Changed += SyncSuggestions;
                    panel.DraftChanged += SyncSuggestions;
                    tree.NamingSuggestionRequested += panel.ShowNodeDetails;
                    tree.NamingApplyRequested += id => controller.ApplyNode(id);
                    tree.selectionChanged += values =>
                    {
                        var ids = values.OfType<PsdNode>().Select(node => node.Id).ToArray();
                        session.SelectMany(ids, ids.Length > 0 ? ids.Last() : (int?)null);
                        panel.RefreshSelection();
                    };
                    session.ContextChanged += tree.RefreshItems;
                    try
                    {
                        host.position = new Rect(100, 100, 680, 900);
                        host.rootVisualElement.styleSheets.Add(AssetDatabase.LoadAssetAtPath<StyleSheet>(
                            "Assets/PsdUiWorkbench/Editor/Presentation/PsdWorkbenchWindow.uss"));
                        host.rootVisualElement.Add(tree); host.rootVisualElement.Add(panel); host.ShowUtility();
                        tree.ExpandAll();
                        tree.SetSelectionById(new[] { 1, 2 });
                        controller.Start(new[] { 1, 2 }, false);
                        for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                        yield return null;
                        yield return null;
                        VisualElement Row(int id) => tree.Query<Toggle>("visibility").ToList()
                            .Single(toggle => toggle.userData is int value && value == id).parent;
                        Assert.That(panel.Q<VisualElement>("nodeDetails").userData, Is.EqualTo(2));
                        var chip = Row(1).Q<Button>("namingSuggestion");
                        Assert.That(Row(1).Q<Label>("namingConfidence"), Is.Null);
                        Assert.That(panel.Q<Label>("businessConfidence").ClassListContains("ai-hidden"), Is.True);
                        using (var submit = NavigationSubmitEvent.GetPooled()) { submit.target = chip; chip.SendEvent(submit); }
                        Assert.That(panel.Q<VisualElement>("nodeDetails").userData, Is.EqualTo(1));
                        Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 1, 2 }));
                        panel.Q<TextField>("suggestedName").value = "SharedDraft";
                        Assert.That(Row(1).Q<Button>("namingSuggestion").text, Is.EqualTo("[建议:SharedDraft]"));
                        Assert.That(session.GetNodeName(1), Is.EqualTo("Group"));
                        Assert.That(repository.Saves, Is.Zero);
                        var apply = Row(1).Q<Button>("applyNamingSuggestion");
                        using (var submit = NavigationSubmitEvent.GetPooled()) { submit.target = apply; apply.SendEvent(submit); }
                        yield return null;
                        Assert.That(session.GetNodeName(1), Is.EqualTo("SharedDraft"));
                        Assert.That(controller.Rows.Single().LayerId, Is.EqualTo(2));
                        Assert.That(controller.IsStale, Is.False);
                        Assert.That(Row(1).Q<Button>("namingSuggestion").resolvedStyle.display, Is.EqualTo(DisplayStyle.None));
                        Assert.That(Row(2).Q<Button>("namingSuggestion").resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                        Assert.That(tree.selectedIds, Is.EquivalentTo(new[] { 1, 2 }));
                        Assert.That(controller.ApplyNodes(controller.Rows.Select(row => row.LayerId).ToArray()), Is.True);
                        yield return null;
                        Assert.That(controller.Rows, Is.Empty);
                        Assert.That(session.GetNodeName(2), Is.EqualTo("Name1"));
                        Assert.That(repository.Saves, Is.EqualTo(2));
                        controller.Start(new[] { 1, 2 }, false);
                        for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                        controller.Discard();
                        yield return null;
                        Assert.That(tree.Query<Button>("namingSuggestion").ToList().All(button => button.userData == null), Is.True);
                        Assert.That(repository.Saves, Is.EqualTo(2));
                    }
                    finally
                    {
                        session.ContextChanged -= tree.RefreshItems;
                        controller.Changed -= SyncSuggestions;
                        panel.DraftChanged -= SyncSuggestions;
                        host.Close();
                    }
                }
            }
        }

        [UnityTest]
        public IEnumerator SubtreeNodeApplyRegularAndDiscardEachUndoOnlyThatNodesReview([Values(false, true)] bool toggleActivation)
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdNodeNameRepository.GetConfigPath(guid);
            string visibilityPath = PsdVisibilityRepository.GetConfigPath(guid);
            using var visibilityRepository = new PsdVisibilityRepository();
            using var repository = new PsdNodeNameRepository();
            var session = new PsdSession(visibilityRepository: visibilityRepository, nameRepository: repository);
            session.Refresh(new PsdDocumentSnapshot(guid, 100, 100, new[]
            {
                new PsdNode(1, null, "Group", true, false, true, false, "", new PixelRect(0, 0, 20, 20), 0),
                new PsdNode(2, 1, "Child", false, true, true, false, "sprite", new PixelRect(0, 0, 20, 20), 1)
            }));
            repository.Changed += session.RestoreNames;
            visibilityRepository.Changed += session.RestoreVisibility;
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu;
            settings.Model = "glm-4.6v";
            settings.UseComponentPrefixes = true;
            settings.AutoPinAfterApply = true;
            var prefixes = new Dictionary<string, string>
            {
                ["Button"] = "Btn", ["Image"] = "Img", ["TmpText"] = "TMTxt"
            };
            var client = new Client
            {
                Release = true,
                Suggestion = (key, i) => new PsdAiSuggestion(key, "Result" + i, "测试建议", false,
                    "Image", PsdAiConfidence.Low)
            };
            var host = ScriptableObject.CreateInstance<PanelHost>();
            var tree = new PsdLayerTree();
            try
            {
                using var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview(),
                    prefixRulesProvider: () => prefixes);
                void Sync() => tree.SetNamingSuggestions(controller.Rows.Where(row => row.HasSuggestion).Select(row =>
                    new PsdNamingSuggestion(row.LayerId, row.SuggestedName, row.Reason, row.NeedsReview,
                        row.CanApply && !controller.IsBusy && !controller.IsStale,
                        hasRegularNameOption: controller.HasRegularNameOption(row.LayerId),
                        canApplyRegularName: controller.CanApplyRegularName(row.LayerId))), controller.CanDiscard);
                controller.Changed += Sync;
                session.ContextChanged += tree.RefreshItems;
                tree.NamingApplyRequested += id => controller.ApplyNode(id);
                tree.NamingRegularApplyRequested += id => controller.ApplyRegularName(id);
                tree.NamingDiscardRequested += id => controller.DiscardNode(id);
                tree.VisibilityChanged += (id, visible) => session.SetNodeVisible(id.Value, visible);
                tree.style.height = 240;
                tree.SetDocument(session, "子树撤销");
                host.position = new Rect(100, 100, 760, 400);
                host.rootVisualElement.styleSheets.Add(AssetDatabase.LoadAssetAtPath<StyleSheet>(
                    "Assets/PsdUiWorkbench/Editor/Presentation/PsdWorkbenchWindow.uss"));
                host.rootVisualElement.Add(tree);
                host.ShowUtility();
                tree.ExpandAll();
                controller.Start(new[] { 1 }, true);
                for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                var target = controller.Rows.Single(row => row.LayerId == 2);
                var other = controller.Rows.Single(row => row.LayerId == 1);
                target.SuggestedName = "Img_ChildDraft";
                other.SuggestedName = "Img_KeepDraft";
                other.Selected = true;
                VisualElement Row(int id) => tree.Query<Toggle>("visibility").ToList()
                    .Single(toggle => toggle.userData is int value && value == id).parent;
                void AssertActions(int id)
                {
                    foreach (string button in new[] { "applyNamingSuggestion", "applyRegularNamingSuggestion", "discardNamingSuggestion" })
                        Assert.That(Row(id).Q<Button>(button).enabledInHierarchy, Is.True, button);
                }
                if (toggleActivation)
                {
                    yield return null;
                    yield return null;
                    var toggle = Row(2).Q<Toggle>("visibility");
                    Assert.That(toggle.enabledInHierarchy && toggle.value, Is.True);
                    toggle.value = false;
                    Assert.That(session.IsNodeEnabled(2), Is.False, "复选框必须确实切换节点状态。");
                    Assert.That(session.IsEffectivelyExported(2), Is.True, "不激活不等于排除导出。");
                    Assert.That(controller.IsStale, Is.False, "分析完成后，纯激活切换不应使本批建议失效。");
                    AssertActions(1);
                    AssertActions(2);
                    Undo.FlushUndoRecordObjects();
                    Undo.IncrementCurrentGroup();
                    Undo.PerformUndo();
                    Assert.That(session.IsNodeEnabled(2), Is.True);
                    AssertActions(1);
                    AssertActions(2);
                    Undo.PerformRedo();
                    Assert.That(session.IsNodeEnabled(2), Is.False);
                    AssertActions(1);
                    AssertActions(2);
                }
                foreach (var step in new[]
                {
                    (Button: "applyNamingSuggestion", Name: "Img_ChildDraft", Pin: true),
                    (Button: "applyRegularNamingSuggestion", Name: "ChildDraft", Pin: true),
                    (Button: "discardNamingSuggestion", Name: "Child", Pin: false)
                })
                {
                    yield return null;
                    yield return null;
                    AssertActions(1);
                    AssertActions(2);
                    byte[] before = File.Exists(path) ? File.ReadAllBytes(path) : null;
                    var button = Row(2).Q<Button>(step.Button);
                    using (var submit = NavigationSubmitEvent.GetPooled()) { submit.target = button; button.SendEvent(submit); }
                    Assert.That(session.GetNodeName(2), Is.EqualTo(step.Name));
                    Assert.That(session.IsNodeNamePinned(2), Is.EqualTo(step.Pin));
                    Assert.That(controller.Rows.Single(), Is.SameAs(other));
                    Undo.FlushUndoRecordObjects();
                    Undo.PerformUndo();
                    yield return null;
                    yield return null;
                    Assert.That(session.GetNodeName(2), Is.EqualTo("Child"));
                    Assert.That(session.IsNodeNamePinned(2), Is.False);
                    Assert.That(controller.Rows.Single(row => row.LayerId == 2), Is.SameAs(target));
                    Assert.That(Row(2).Q<Button>("namingSuggestion").text, Is.EqualTo("[建议:Img_ChildDraft]"));
                    Assert.That(Row(1).Q<Button>("namingSuggestion").text, Is.EqualTo("[建议:Img_KeepDraft]"));
                    Assert.That(other.Selected, Is.True);
                    AssertActions(1);
                    AssertActions(2);
                    Undo.PerformRedo();
                    yield return null;
                    yield return null;
                    Assert.That(session.GetNodeName(2), Is.EqualTo(step.Name));
                    Assert.That(session.IsNodeNamePinned(2), Is.EqualTo(step.Pin));
                    Assert.That(controller.Rows.Single(), Is.SameAs(other));
                    AssertActions(1);
                    if (!step.Pin)
                        Assert.That(File.Exists(path) ? File.ReadAllBytes(path) : null, Is.EqualTo(before), "丢弃不写命名资产。");
                    Undo.PerformUndo();
                }
                Assert.That(client.Calls, Is.EqualTo(1), "撤销和重做不得重新请求 AI。");
            }
            finally
            {
                session.ContextChanged -= tree.RefreshItems;
                repository.Changed -= session.RestoreNames;
                visibilityRepository.Changed -= session.RestoreVisibility;
                host.Close();
                UnityEngine.Object.DestroyImmediate(settings);
                var config = AssetDatabase.LoadMainAssetAtPath(path);
                if (config != null) Undo.ClearUndo(config);
                AssetDatabase.DeleteAsset(path);
                visibilityRepository.Flush();
                var visibilityConfig = AssetDatabase.LoadMainAssetAtPath(visibilityPath);
                if (visibilityConfig != null) Undo.ClearUndo(visibilityConfig);
                AssetDatabase.DeleteAsset(visibilityPath);
            }
        }

        [UnityTest]
        public IEnumerator ManualFrameworkPrefixesValidateImmediatelyWithoutChangingAiRoleOrAddingUsage()
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu;
            settings.Model = "glm-4.6v";
            settings.UseComponentPrefixes = true;
            settings.AutoPinAfterApply = false;
            var prefixes = new Dictionary<string, string>
            {
                ["Button"] = "Btn", ["Image"] = "Img", ["TmpText"] = "TMTxt"
            };
            var validationPrefixes = new Dictionary<string, string>
            {
                ["Btn"] = "Btn", ["Img"] = "Img", ["TMTxt"] = "TMTxt", ["Rtf"] = "Rtf"
            };
            var repository = new Repository();
            var session = Session(repository);
            IReadOnlyList<int> selected = new[] { 1 };
            session.SelectMany(selected, 1);
            var client = new Client
            {
                Release = true,
                Suggestion = (key, i) => new PsdAiSuggestion(key, "GoldIcon", "图片用途需人工复核", true,
                    "Image", PsdAiConfidence.Low)
            };
            var host = ScriptableObject.CreateInstance<PanelHost>();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview(),
                    prefixRulesProvider: () => prefixes, validationPrefixesProvider: () => validationPrefixes))
                using (var panel = new PsdAiNamingPanel(session, controller, () => selected))
                {
                    host.position = new Rect(100, 100, 500, 900);
                    host.rootVisualElement.Add(panel);
                    host.ShowUtility();
                    yield return null;
                    controller.Start(new[] { 1, 2 }, false);
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(controller.IsBusy, Is.False);
                    Assert.That(controller.Rows, Has.Count.EqualTo(2));
                    var row = controller.Rows.Single(item => item.LayerId == 1);
                    var input = panel.Q<TextField>("suggestedName");
                    var error = panel.Q<Label>("nameValidation");
                    Assert.That(error.parent.IndexOf(error), Is.EqualTo(input.parent.IndexOf(input) + 1));
                    Assert.That(row.ComponentKind, Is.EqualTo("Image"));
                    Assert.That(row.NeedsReview, Is.True);
                    Assert.That(row.Confidence, Is.EqualTo(PsdAiConfidence.Low));
                    Assert.That(input.value, Is.EqualTo("Img_GoldIcon"));
                    Assert.That(error.text, Is.Empty);
                    Assert.That(error.ClassListContains("ai-hidden"), Is.True);
                    Assert.That(panel.Q<Button>("applyNode").enabledInHierarchy, Is.True);

                    validationPrefixes.Clear();
                    foreach (string valid in new[] { "GoldIcon", "Rtf_GoldIcon", "Rtf_Img_GoldIcon" })
                    {
                        input.value = valid;
                        Assert.That(error.text, Is.Empty, valid);
                        Assert.That(error.ClassListContains("ai-hidden"), Is.True, valid);
                        Assert.That(panel.Q<Button>("applyNode").enabledInHierarchy, Is.True,
                            "手工名称必须使用分析时冻结的完整前缀表：" + valid);
                    }
                    foreach (string invalid in new[] { "", "Unknown_GoldIcon", "Rtf_Unknown_GoldIcon",
                        "Rtf__GoldIcon", "Rtf_", "Rtf_goldIcon", "goldIcon", new string('A', 129) })
                    {
                        input.value = invalid;
                        Assert.That(error.text, Is.EqualTo(row.NameValidationError).And.Not.Empty, invalid);
                        Assert.That(error.ClassListContains("ai-hidden"), Is.False, invalid);
                        Assert.That(panel.Q<Button>("applyNode").enabledInHierarchy, Is.False, invalid);
                    }
                    Assert.That(repository.Saves, Is.Zero, "编辑草稿不能保存或生成用途。");
                    Assert.That(session.GetNodeUsage(1), Is.Null);
                    Assert.That(session.GetNodeUsage(2), Is.Null);

                    selected = new[] { 2 };
                    session.SelectMany(selected, 2);
                    panel.RefreshSelection();
                    Assert.That(error.text, Is.Empty, "切换节点不能留下上一条手工名称的错误。");
                    Assert.That(error.ClassListContains("ai-hidden"), Is.True);
                    selected = Array.Empty<int>();
                    panel.RefreshSelection();
                    Assert.That(error.text, Is.Empty, "空明细必须清除错误。");
                    Assert.That(panel.Q<VisualElement>("nodeDetails").userData, Is.Null);
                    selected = new[] { 1 };
                    session.SelectMany(selected, 1);
                    panel.RefreshSelection();
                    Assert.That(error.text, Is.Not.Empty, "返回原节点应重新显示该草稿自己的错误。");
                    input.value = "Rtf_GoldIcon";
                    Assert.That(row.ComponentKind, Is.EqualTo("Image"), "手动名称不能修改 AI 的有限角色分类。");
                    Assert.That(row.Confidence, Is.EqualTo(PsdAiConfidence.Low));
                    Assert.That(controller.IsStale, Is.False);
                    Click(panel, "applyNode");
                    yield return null;
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Rtf_GoldIcon"));
                    Assert.That(session.GetNodeName(2), Is.EqualTo("Child"));
                    Assert.That(repository.Saves, Is.EqualTo(1));
                    Assert.That(session.CaptureNames().Usages, Is.Empty, "应用名称不能创建组件用途或绑定配置。");
                    Assert.That(controller.Rows.Single().LayerId, Is.EqualTo(2));
                    Assert.That(error.text, Is.Empty);
                    Assert.That(error.ClassListContains("ai-hidden"), Is.True);
                    Assert.That(panel.Q<VisualElement>("nodeDetails").userData, Is.Null);
                    panel.ShowNodeDetails(2);
                    input.value = "Unknown_GoldIcon";
                    Assert.That(error.text, Is.Not.Empty);
                    controller.Discard();
                    Assert.That(error.text, Is.Empty, "丢弃建议必须清除名称错误。");
                    Assert.That(error.ClassListContains("ai-hidden"), Is.True);
                    Assert.That(repository.Saves, Is.EqualTo(1));

                    settings.UseComponentPrefixes = false;
                    validationPrefixes["Rtf"] = "Rtf";
                    validationPrefixes["Img"] = "Img";
                    client.Suggestion = null;
                    controller.Start(new[] { 1 }, false);
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(controller.IsBusy, Is.False);
                    panel.ShowNodeDetails(1);
                    Assert.That(input.value, Is.EqualTo("Rtf_Name0"), "普通命名应保留完整表里的已有框架前缀。");
                    Assert.That(error.text, Is.Empty);
                    Assert.That(error.ClassListContains("ai-hidden"), Is.True);
                    Assert.That(panel.Q<Button>("applyNode").enabledInHierarchy, Is.True);
                    input.value = "Rtf_Img_GoldIcon";
                    Assert.That(error.text, Is.Empty, "普通命名也允许手动填写组合框架前缀。");
                    Assert.That(panel.Q<Button>("applyNode").enabledInHierarchy, Is.True);
                    input.value = "Rtf_Bad_GoldIcon";
                    Assert.That(error.text, Is.Not.Empty);
                    panel.Dispose();
                    Assert.That(error.text, Is.Empty);
                    Assert.That(error.ClassListContains("ai-hidden"), Is.True);
                }
            }
            finally
            {
                host.Close();
                UnityEngine.Object.DestroyImmediate(settings);
            }
        }

        [UnityTest]
        public IEnumerator PrefixOptionDefaultsOffAndMissingProviderIsExplainedWithoutSaving()
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v";
            var providerField = typeof(PsdComponentPrefixRules).GetField("_provider",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var savedProvider = (Func<IReadOnlyDictionary<string, string>>)providerField.GetValue(null);
            var validationProviderField = typeof(PsdComponentPrefixRules).GetField("_validationProvider",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var savedValidationProvider = (Func<IReadOnlyDictionary<string, string>>)validationProviderField.GetValue(null);
            PsdComponentPrefixRules.Clear();
            try
            {
                Assert.That(settings.UseComponentPrefixes, Is.False);
                var session = Session();
                var client = new Client { Release = true };
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview()))
                using (var panel = new PsdAiNamingPanel(session, controller, () => new[] { 1 }))
                {
                    var host = ScriptableObject.CreateInstance<PanelHost>();
                    try
                    {
                        host.rootVisualElement.Add(panel); host.ShowUtility();
                        yield return null;
                        var toggle = panel.Q<Toggle>("useComponentPrefixes");
                        Assert.That(toggle.value, Is.False);
                        Assert.That(toggle.enabledSelf, Is.False);
                        Assert.That(panel.Q<Label>("prefixIssue").text, Does.Contain("未接入"));
                        Assert.That(panel.Q<Label>("prefixIssue").resolvedStyle.display, Is.EqualTo(DisplayStyle.Flex));
                        Assert.That(panel.Q<Toggle>("suggestComponentUsages"), Is.Null);
                        Assert.That(panel.Q<DropdownField>("usageKind"), Is.Null);
                        Assert.That(panel.Q<Toggle>("exposeToCode"), Is.Null);
                        Assert.That(panel.Q<DropdownField>("hitTargetLayerId"), Is.Null);
                        PsdComponentPrefixRules.Register(() => new Dictionary<string, string>
                        {
                            ["Button"] = "Btn", ["Image"] = "Img", ["TmpText"] = "TMTxt"
                        });
                        panel.Refresh();
                        Assert.That(toggle.enabledSelf, Is.True);
                        int draftChanges = 0;
                        panel.DraftChanged += () => draftChanges++;
                        toggle.value = true;
                        Assert.That(settings.Snapshot().UseComponentPrefixes, Is.True);
                        Assert.That(draftChanges, Is.EqualTo(1), "前缀选项变更必须通知树刷新常规按钮。");
                        Assert.That(controller.Rows, Is.Empty);
                        toggle.value = false;
                        Assert.That(draftChanges, Is.EqualTo(2));
                        Assert.That(client.Calls, Is.Zero, "切换前缀选项不得自动重新分析。");
                        PsdComponentPrefixRules.Register(() => throw new InvalidOperationException("模拟规则冲突"));
                        Assert.DoesNotThrow(panel.Refresh);
                        Assert.That(toggle.enabledSelf, Is.False);
                        Assert.That(panel.Q<Label>("prefixIssue").text, Does.Contain(PsdComponentPrefixRules.LastError).And.Contain("可继续使用纯语义命名"));
                        Assert.That(settings.UseComponentPrefixes, Is.False);
                        Click(panel, "analyzeSelection");
                        for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                        Assert.That(client.Calls, Is.EqualTo(1), "前缀规则错误不能阻止普通语义分析。");
                        Assert.That(controller.Error, Does.Contain(PsdComponentPrefixRules.LastValidationError));
                        Assert.That(controller.Rows, Has.Count.EqualTo(1));
                        Assert.That(controller.Rows.Single().SuggestedName, Is.EqualTo("Name0"));
                        Assert.That(controller.Rows.Single().CanApply, Is.True);
                    }
                    finally { host.Close(); }
                }
            }
            finally
            {
                if (savedProvider == null) PsdComponentPrefixRules.Clear();
                else PsdComponentPrefixRules.Register(savedProvider, savedValidationProvider);
                UnityEngine.Object.DestroyImmediate(settings);
            }
        }

        [UnityTest]
        public IEnumerator AutoPinPreferenceChangesWhileBusyAndDuringReviewWithoutRequestingOrInvalidatingAndUsesCurrentValue()
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu;
            settings.Model = "glm-4.6v";
            var repository = new Repository();
            var session = Session(repository);
            int[] selected = { 1 };
            session.SelectMany(selected, 1);
            var client = new Client();
            var host = ScriptableObject.CreateInstance<PanelHost>();
            using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview()))
            using (var panel = new PsdAiNamingPanel(session, controller, () => selected))
            {
                try
                {
                    host.position = new Rect(100, 100, 520, 900);
                    host.rootVisualElement.Add(panel);
                    host.ShowUtility();
                    yield return null;
                    yield return null;
                    var toggle = panel.Q<Toggle>("autoPinAfterApply");
                    Assert.That(toggle.value, Is.True);
                    void PressToggle()
                    {
                        var input = new Event { type = EventType.MouseDown, button = 0, clickCount = 1,
                            mousePosition = toggle.worldBound.center };
                        using (var down = PointerDownEvent.GetPooled(input)) toggle.SendEvent(down);
                        input.type = EventType.MouseUp;
                        using (var up = PointerUpEvent.GetPooled(input)) toggle.SendEvent(up);
                    }
                    controller.Start(new[] { 1, 2 }, false);
                    yield return null;
                    Assert.That(toggle.enabledInHierarchy, Is.True, "纯流程偏好在请求期间也可修改。");
                    Undo.IncrementCurrentGroup();
                    PressToggle();
                    Assert.That(settings.AutoPinAfterApply, Is.False);
                    Assert.That(controller.IsBusy, Is.True, "切换流程偏好不能取消分析。");
                    Undo.FlushUndoRecordObjects();
                    Undo.IncrementCurrentGroup();
                    Undo.PerformUndo();
                    yield return null;
                    Assert.That(toggle.value, Is.True);
                    Undo.PerformRedo();
                    yield return null;
                    Assert.That(toggle.value, Is.False);
                    client.Release = true;
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(controller.Rows, Has.Count.EqualTo(2));
                    var second = controller.Rows.Single(row => row.LayerId == 2);
                    PressToggle();
                    Assert.That(settings.AutoPinAfterApply, Is.True);
                    Assert.That(controller.IsStale, Is.False);
                    Assert.That(controller.Rows.Single(row => row.LayerId == 2), Is.SameAs(second));
                    Click(panel, "applyNode");
                    Assert.That(session.IsNodeNamePinned(1), Is.True, "应用时读取当前开关，而不是分析时的值。");
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Name0"));
                    selected = new[] { 2 };
                    session.SelectMany(selected, 2);
                    panel.RefreshSelection();
                    PressToggle();
                    Assert.That(settings.AutoPinAfterApply, Is.False);
                    Assert.That(controller.IsStale, Is.False);
                    Click(panel, "applyNode");
                    Assert.That(session.GetNodeName(2), Is.EqualTo("Name1"));
                    Assert.That(session.IsNodeNamePinned(2), Is.False);
                    Assert.That(repository.Saves, Is.EqualTo(2));
                    Assert.That(client.Calls, Is.EqualTo(1), "偏好、Undo 和应用均不能自行发送请求。");
                    panel.Dispose();
                    toggle.value = true;
                    Assert.That(settings.AutoPinAfterApply, Is.False, "销毁面板必须解除开关回调。");
                }
                finally
                {
                    host.Close();
                    Undo.ClearUndo(settings);
                    UnityEngine.Object.DestroyImmediate(settings);
                }
            }
        }

        [UnityTest]
        public IEnumerator PinningCurrentReviewRemovesOnlyItsDetailsAndUnpinDoesNotResurrectOrApplyOldDraft()
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu;
            settings.Model = "glm-4.6v";
            var repository = new Repository();
            var session = Session(repository);
            int[] selected = { 1 };
            session.SelectMany(selected, 1);
            var host = ScriptableObject.CreateInstance<PanelHost>();
            using (var controller = new PsdAiNamingController(session, _ => null, settings,
                new Client { Release = true }, new Preview()))
            using (var panel = new PsdAiNamingPanel(session, controller, () => selected))
            {
                try
                {
                    host.rootVisualElement.Add(panel);
                    host.ShowUtility();
                    yield return null;
                    controller.Start(new[] { 1, 2 }, false);
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    var second = controller.Rows.Single(row => row.LayerId == 2);
                    Assert.That(panel.Q<Button>("applyNode").enabledSelf, Is.True);
                    session.SetNodesNamePinned(new[] { 1 }, true);
                    Assert.That(controller.Rows.Single(), Is.SameAs(second));
                    Assert.That(controller.IsStale, Is.False);
                    Assert.That(panel.Q<VisualElement>("nodeDetails").userData, Is.Null);
                    Assert.That(panel.Q<Button>("applyNode").enabledSelf, Is.False);
                    Click(panel, "applyNode");
                    Assert.That(controller.ApplyNode(1), Is.False);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Group"));
                    Assert.That(repository.Saves, Is.EqualTo(1), "固定保存一次，旧应用按钮不能另存名称。");
                    session.SetNodesNamePinned(new[] { 1 }, false);
                    Assert.That(controller.Rows.Single(), Is.SameAs(second));
                    Assert.That(panel.Q<Button>("applyNode").enabledSelf, Is.False);
                    selected = new[] { 2 };
                    session.SelectMany(selected, 2);
                    panel.RefreshSelection();
                    Assert.That(panel.Q<Button>("applyNode").enabledSelf, Is.True);
                    Click(panel, "applyNode");
                    Assert.That(session.GetNodeName(2), Is.EqualTo("Name1"));
                    Assert.That(session.IsNodeNamePinned(2), Is.True);
                    Assert.That(session.IsNodeNamePinned(1), Is.False);
                }
                finally
                {
                    host.Close();
                    UnityEngine.Object.DestroyImmediate(settings);
                }
            }
        }

    }
}
