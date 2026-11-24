using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.AiNaming;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdAiControllerTests
    {
        private PsdAiNamingSettings _settings;

        [OneTimeSetUp]
        public void CreateTestSettings()
        {
            _settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            _settings.Provider = PsdAiProvider.Zhipu;
            _settings.Model = "glm-4.6v";
            _settings.SuggestComponentUsages = false;
            _settings.AutoPinAfterApply = false; // 旧回归保留重复分析/纯名称 no-op 的原测试目标。
        }

        [OneTimeTearDown]
        public void DisposeTestSettings() => UnityEngine.Object.DestroyImmediate(_settings);

        private sealed class Client : IPsdAiNamingClient
        {
            public PsdAiNamingSnapshot Snapshot;
            public PsdAiRequestSettings Settings;
            public Action<IReadOnlyList<PsdAiSuggestion>> Callback;
            public bool Release;
            public int Disposals;
            public IEnumerator Analyze(PsdAiNamingSnapshot snapshot, PsdAiRequestSettings settings, Action<IReadOnlyList<PsdAiSuggestion>> completed)
            {
                Snapshot = snapshot; Settings = settings; Callback = completed;
                while (!Release) yield return null;
                completed(snapshot.NodeKeys.Select((k, i) => new PsdAiSuggestion(k, "Result" + i, "测试建议", false)).ToArray());
            }
            public void Dispose() { Disposals++; }
        }
        private sealed class ImmediateClient : IPsdAiNamingClient
        {
            public int Disposals;
            public IEnumerator Analyze(PsdAiNamingSnapshot snapshot, PsdAiRequestSettings settings, Action<IReadOnlyList<PsdAiSuggestion>> completed)
            {
                completed(snapshot.NodeKeys.Select(k => new PsdAiSuggestion(k, "Confirm", "同步完成", false)).ToArray());
                return Array.Empty<object>().GetEnumerator();
            }
            public void Dispose() { Disposals++; }
        }
        private sealed class Preview : IPsdAiPreviewProvider
        {
            private readonly int[] _previewLayers;
            public int Captures;
            public Preview(params int[] previewLayers) { _previewLayers = previewLayers; }
            public PsdAiPreviewResult Capture(PsdDocumentSnapshot document, IReadOnlyList<int> targets, PsdVisibilityState visibility, Func<string, Sprite> resolve)
            {
                Captures++;
                return new PsdAiPreviewResult(Array.Empty<PsdAiImage>(), _previewLayers);
            }
        }
        private sealed class IncrementalPreview : IPsdAiIncrementalPreviewProvider
        {
            public int Steps, Disposals, SynchronousCaptures;
            public PsdAiPreviewResult Capture(PsdDocumentSnapshot document, IReadOnlyList<int> targets, PsdVisibilityState visibility, Func<string, Sprite> resolve)
            {
                SynchronousCaptures++;
                throw new InvalidOperationException("不应调用同步路径。");
            }
            public IEnumerator CaptureIncrementally(PsdDocumentSnapshot document, IReadOnlyList<int> targets,
                PsdVisibilityState visibility, Func<string, Sprite> resolve, Action<PsdAiPreviewResult> completed)
            {
                try
                {
                    foreach (int ignored in targets) { Steps++; yield return null; }
                    completed(new PsdAiPreviewResult(Array.Empty<PsdAiImage>(), Array.Empty<int>()));
                }
                finally { Disposals++; }
            }
        }
        private sealed class MissingCredentialsClient : IPsdAiNamingClient, IPsdAiNamingPreflight
        {
            public int CredentialChecks;
            public bool HasCredentials { get { CredentialChecks++; return false; } }
            public int Disposals;
            public IEnumerator Analyze(PsdAiNamingSnapshot snapshot, PsdAiRequestSettings settings, Action<IReadOnlyList<PsdAiSuggestion>> completed)
                => throw new InvalidOperationException("缺凭据时不应调用。");
            public void Dispose() { Disposals++; }
        }
        private sealed class Repository : IPsdNodeNameRepository
        {
            public int Saves;
            public bool Fail;
            public PsdNodeNameState Load(string guid) => new PsdNodeNameState();
            public void Save(string guid, PsdNodeNameState state)
            {
                if (Fail) throw new IOException("模拟失败");
                Saves++;
            }
        }
        private static PsdNode Node(int id, int? parent = null, bool group = false) =>
            new PsdNode(id, parent, "Original" + id, group, false, true, false, "", new PixelRect(0, 0, 20, 20), id);
        private static PsdSession Session(Repository repository = null, params PsdNode[] nodes)
        {
            var session = new PsdSession(nameRepository: repository);
            session.Refresh(new PsdDocumentSnapshot("fake", 100, 100, nodes.Length == 0 ? new[] { Node(1), Node(2) } : nodes));
            return session;
        }
        private static IEnumerator WaitFor(Func<bool> condition)
        {
            for (int i = 0; i < 100 && !condition(); i++) yield return null;
            Assert.That(condition(), Is.True, "编辑器帧推进未完成。");
        }
        private static PsdAiNamingSettings PinSettings()
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu;
            settings.Model = "glm-4.6v";
            return settings; // 专用固定测试保持生产默认值，不显式开启自动固定。
        }

        [Test]
        public void PinnedParentRemainsReadonlyButItsUnpinnedDescendantIsAnalyzed()
        {
            var session = Session(null, Node(1, null, true), Node(2, 1), Node(3));
            session.SetNodesNamePinned(new[] { 1 }, true);
            var client = new SuggestionClient(new PsdAiSuggestion("n2", "Icon", "子节点", false));
            var settings = PinSettings();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview()))
                {
                    controller.Start(new[] { 1 }, true);
                    Assert.That(client.Snapshot.NodeKeys, Is.EqualTo(new[] { "n2" }));
                    Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 2 }));
                    Assert.That(controller.ApplyAll(), Is.True, controller.Error);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
                    Assert.That(session.GetNodeName(2), Is.EqualTo("Icon"));
                    Assert.That(session.IsNodeNamePinned(2), Is.True);
                    Assert.That(session.IsNodeNamePinned(3), Is.False);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [TestCase(5, true)]
        [TestCase(4, false)]
        public void FixedNodesAreFilteredBeforeTheSixtyTargetLimit(int pinCount, bool accepted)
        {
            var session = Session(null, Enumerable.Range(1, 65).Select(id => Node(id)).ToArray());
            session.SetNodesNamePinned(Enumerable.Range(1, pinCount), true);
            var client = new SuggestionClient();
            var preview = new Preview();
            var settings = PinSettings();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, preview))
                {
                    controller.StartWholeDocument();
                    Assert.That(preview.Captures, Is.EqualTo(accepted ? 1 : 0));
                    if (accepted)
                    {
                        Assert.That(client.Snapshot.NodeKeys, Is.EqualTo(
                            Enumerable.Range(6, 60).Select(id => "n" + id)));
                        Assert.That(controller.Rows.Count, Is.EqualTo(60));
                    }
                    else
                    {
                        Assert.That(client.Snapshot, Is.Null);
                        Assert.That(controller.Error, Does.Contain("60"));
                    }
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [Test]
        public void FixedAndExcludedScopeSkipsRulesCredentialsPreviewAndClient()
        {
            var session = Session(null, Node(1),
                new PsdNode(2, null, "Excluded", false, true, true, false, "sprite2",
                    new PixelRect(0, 0, 20, 20), 2));
            session.SetNodesNamePinned(new[] { 1 }, true);
            session.SetNodeExportable(2, false);
            var client = new MissingCredentialsClient();
            var preview = new Preview();
            int rulesCalls = 0;
            var settings = PinSettings();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, preview,
                    () => { rulesCalls++; return Prefixes(); }))
                {
                    controller.StartWholeDocument();
                    Assert.That(controller.IsBusy, Is.False);
                    Assert.That(controller.Rows, Is.Empty);
                    Assert.That(controller.Error, Does.Contain("固定"));
                    Assert.That(rulesCalls + client.CredentialChecks + preview.Captures, Is.Zero);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [TestCase("node")]
        [TestCase("selected")]
        [TestCase("all")]
        [TestCase("subtree")]
        [TestCase("regular")]
        public void DefaultAutoPinIsPartOfEverySuccessfulAtomicApply(string mode)
        {
            var repository = new Repository();
            var session = Session(repository, Node(10, null, true), Node(1, 10), Node(2, 10), Node(3));
            var settings = PinSettings();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings,
                    new ImmediateClient(), new Preview(), Prefixes, validationPrefixesProvider: ValidationPrefixes))
                {
                    controller.Start(new[] { 1, 2 }, false);
                    controller.Rows.Single(row => row.LayerId == 2).SuggestedName = "Cancel";
                    if (mode == "regular")
                    {
                        controller.Rows.Single(row => row.LayerId == 1).SuggestedName = "Art_Confirm";
                        settings.UseComponentPrefixes = true;
                    }
                    controller.SetSelection(true);
                    long version = session.ContextVersion, pinsVersion = session.NamePinsVersion;
                    var observed = new List<string>();
                    session.ContextChanged += () => observed.Add(
                        session.GetNodeName(1) + ":" + session.IsNodeNamePinned(1) + ":" + session.IsNodeNamePinned(2));
                    bool applied = mode == "node" ? controller.ApplyNode(1) :
                        mode == "selected" ? controller.ApplySelected() :
                        mode == "all" ? controller.ApplyAll() :
                        mode == "subtree" ? controller.ApplySubtree(10) : controller.ApplyRegularName(1);
                    bool includesSecond = mode == "selected" || mode == "all" || mode == "subtree";
                    Assert.That(applied, Is.True, controller.Error);
                    Assert.That(repository.Saves, Is.EqualTo(1));
                    Assert.That(observed, Is.EqualTo(new[] { "Confirm:True:" + includesSecond }));
                    Assert.That(session.ContextVersion, Is.EqualTo(version + 1));
                    Assert.That(session.NamePinsVersion, Is.EqualTo(pinsVersion), "名称和固定同改不是纯固定事件。");
                    Assert.That(session.IsNodeNamePinned(10) || session.IsNodeNamePinned(3), Is.False);
                    Assert.That(controller.IsStale, Is.False);
                    Assert.That(controller.Rows.All(row => row.CanApply), Is.True);
                    if (!includesSecond)
                    {
                        Assert.That(controller.Rows.Single().LayerId, Is.EqualTo(2));
                        Assert.That(controller.ApplyNode(2), Is.True, controller.Error);
                        Assert.That(session.IsNodeNamePinned(2), Is.True);
                    }
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void FailedAutoPinApplyKeepsDraftWhetherNameChangesOrAlreadyMatches(bool unchangedName)
        {
            var repository = new Repository();
            var session = Session(repository);
            var settings = PinSettings();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings,
                    new ImmediateClient(), new Preview()))
                {
                    controller.Start(new[] { 1 }, false);
                    var row = controller.Rows.Single();
                    row.SuggestedName = unchangedName ? "Original1" : "Confirm";
                    long version = session.ContextVersion, pinsVersion = session.NamePinsVersion;
                    repository.Fail = true;
                    Assert.That(controller.ApplyNode(1), Is.False);
                    Assert.That(controller.Rows.Single(), Is.SameAs(row));
                    Assert.That(row.CanApply, Is.True);
                    Assert.That(session.IsNodeNamePinned(1), Is.False);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
                    Assert.That(session.ContextVersion, Is.EqualTo(version));
                    Assert.That(session.NamePinsVersion, Is.EqualTo(pinsVersion));
                    repository.Fail = false;
                    Assert.That(controller.ApplyNode(1), Is.True, controller.Error);
                    Assert.That(repository.Saves, Is.EqualTo(1));
                    Assert.That(session.GetNodeName(1), Is.EqualTo(unchangedName ? "Original1" : "Confirm"));
                    Assert.That(session.IsNodeNamePinned(1), Is.True);
                    Assert.That(session.NamePinsVersion, Is.EqualTo(pinsVersion + (unchangedName ? 1 : 0)));
                    Assert.That(controller.Rows, Is.Empty);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void AutoPinPreferenceIsReadAtApplyWithoutInvalidatingExistingDrafts(bool pinOnApply)
        {
            var session = Session();
            var settings = PinSettings();
            try
            {
                settings.AutoPinAfterApply = !pinOnApply;
                using (var controller = new PsdAiNamingController(session, _ => null, settings,
                    new ImmediateClient(), new Preview()))
                {
                    controller.Start(new[] { 1 }, false);
                    settings.AutoPinAfterApply = pinOnApply;
                    Assert.That(controller.CanApplyAll, Is.True);
                    Assert.That(controller.ApplyAll(), Is.True, controller.Error);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Confirm"));
                    Assert.That(session.IsNodeNamePinned(1), Is.EqualTo(pinOnApply));
                    controller.Start(new[] { 1 }, false);
                    Assert.That(controller.Rows.Count, Is.EqualTo(pinOnApply ? 0 : 1));
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [Test]
        public void ManualPinAndUnpinKeepOtherDraftsAndNeverReviveRemovedRows()
        {
            var session = Session(null, Node(1), Node(2), Node(3));
            var settings = PinSettings();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings,
                    new ImmediateClient(), new Preview()))
                {
                    controller.StartWholeDocument();
                    var removed = controller.Rows.Single(row => row.LayerId == 1);
                    var retained = controller.Rows.Single(row => row.LayerId == 2);
                    retained.SuggestedName = "Cancel";
                    retained.Selected = true;
                    controller.Rows.Single(row => row.LayerId == 3).SuggestedName = "Other";
                    Assert.That(session.SetNodesNamePinned(new[] { 1 }, true), Is.True);
                    Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 2, 3 }));
                    Assert.That(controller.Rows[0], Is.SameAs(retained));
                    Assert.That(retained.Selected && retained.CanApply && controller.CanApplyAll, Is.True);
                    int notifications = 0;
                    controller.Changed += () => notifications++;
                    removed.SuggestedName = "Detached";
                    Assert.That(notifications, Is.Zero, "已移除行必须解绑 Changed。");
                    Assert.That(session.SetNodesNamePinned(new[] { 1 }, false), Is.True);
                    Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 2, 3 }));
                    Assert.That(controller.IsStale, Is.False);
                    Assert.That(controller.ApplyNode(2), Is.True, controller.Error);
                    Assert.That(controller.Rows.Single().CanApply, Is.True);
                    Assert.That(controller.DiscardNode(3), Is.True);
                    Assert.That(session.IsNodeNamePinned(1) || session.IsNodeNamePinned(3), Is.False);
                    Assert.That(session.IsNodeNamePinned(2), Is.True);
                    controller.Start(new[] { 1 }, false);
                    Assert.That(controller.Rows.Single().LayerId, Is.EqualTo(1), "仅新分析能为解除固定节点重新生成建议。");
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PinningAlreadyStaleDraftRemovesItWithoutRevalidatingOtherDrafts(bool onlyFixedRow)
        {
            var session = onlyFixedRow ? Session(null, Node(1)) : Session();
            var settings = PinSettings();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings,
                    new ImmediateClient(), new Preview()))
                {
                    controller.StartWholeDocument();
                    session.SetDocumentVisible(false);
                    session.SetNodesNamePinned(new[] { 1 }, true);
                    Assert.That(controller.Rows.Select(row => row.LayerId),
                        Is.EqualTo(onlyFixedRow ? Array.Empty<int>() : new[] { 2 }));
                    session.SetNodesNamePinned(new[] { 1 }, false);
                    Assert.That(controller.IsStale, Is.True);
                    Assert.That(controller.Rows.Any(row => row.CanApply), Is.False);
                    Assert.That(controller.ApplyAll(), Is.False);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [UnityTest]
        public IEnumerator PinWhileBusyCancelsAndLateCallbackCannotRestoreSuggestions()
        {
            var session = Session();
            var client = new Client();
            var settings = PinSettings();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview()))
                {
                    controller.StartWholeDocument();
                    yield return WaitFor(() => client.Callback != null);
                    var callback = client.Callback;
                    session.SetNodesNamePinned(new[] { 1 }, true);
                    Assert.That(controller.IsBusy, Is.False);
                    Assert.That(client.Disposals, Is.EqualTo(1));
                    Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 2 }));
                    callback(new[] { new PsdAiSuggestion("n1", "Late", "迟到", false),
                        new PsdAiSuggestion("n2", "LateTwo", "迟到", false) });
                    Assert.That(controller.Rows.Any(row => row.HasSuggestion || row.CanApply), Is.False);
                    Assert.That(controller.ApplyAll(), Is.False);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
                    session.SetNodesNamePinned(new[] { 1 }, false);
                    Assert.That(controller.IsStale, Is.True);
                    Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 2 }));
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [UnityTest]
        public IEnumerator NodeActivationWhileBusyCancelsAndLateCallbackCannotRestoreSuggestions()
        {
            var session = Session(null,
                new PsdNode(1, null, "Original", false, true, true, false, "sprite", new PixelRect(0, 0, 20, 20), 1));
            var client = new Client();
            using var controller = new PsdAiNamingController(session, _ => null, _settings, client, new Preview());
            controller.StartWholeDocument();
            yield return WaitFor(() => client.Callback != null);
            var callback = client.Callback;
            session.SetNodeVisible(1, false);
            Assert.That(session.IsNodeEnabled(1), Is.False);
            Assert.That(controller.IsBusy, Is.False);
            Assert.That(controller.IsStale, Is.True);
            callback(new[] { new PsdAiSuggestion("n1", "Late", "迟到", false) });
            Assert.That(controller.Rows.Any(row => row.HasSuggestion || row.CanApply), Is.False);
            Assert.That(controller.ApplyNode(1), Is.False);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ReentrantActivationKeepsDraftsOnlyIfExportRangeDoesNotChange(bool changeExport)
        {
            var session = Session(null,
                new PsdNode(1, null, "First", false, true, true, false, "sprite1", new PixelRect(0, 0, 20, 20), 1),
                new PsdNode(2, null, "Second", false, true, true, false, "sprite2", new PixelRect(0, 0, 20, 20), 2));
            bool reentered = false;
            session.ContextChanged += () =>
            {
                if (reentered || session.IsNodeEnabled(1)) return;
                reentered = true;
                if (changeExport) session.SetNodeExportable(2, false);
                else session.SetNodeVisible(2, false);
            };
            using var controller = new PsdAiNamingController(session, _ => null, _settings, new ImmediateClient(), new Preview());
            controller.StartWholeDocument();
            Assert.That(controller.CanApplyAll, Is.True);
            session.SetNodeVisible(1, false);
            Assert.That(reentered, Is.True);
            Assert.That(session.IsEffectivelyExported(2), Is.EqualTo(!changeExport));
            Assert.That(controller.IsStale, Is.EqualTo(changeExport));
            Assert.That(controller.CanApplyAll, Is.EqualTo(!changeExport));
        }

        [UnityTest]
        public IEnumerator PinDuringIncrementalPreviewStopsPreparationBeforeClient()
        {
            var session = Session();
            var client = new Client();
            var preview = new IncrementalPreview();
            var settings = PinSettings();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, preview))
                {
                    controller.StartWholeDocument();
                    yield return WaitFor(() => preview.Steps > 0);
                    session.SetNodesNamePinned(new[] { 1 }, true);
                    int steps = preview.Steps;
                    yield return null;
                    Assert.That(controller.IsBusy, Is.False);
                    Assert.That(preview.Disposals, Is.EqualTo(1));
                    Assert.That(preview.Steps, Is.EqualTo(steps));
                    Assert.That(client.Callback, Is.Null);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [Test]
        public void PinFromReentrantRulesProviderAbortsCapturedScopeBeforePreview()
        {
            var session = Session();
            var client = new SuggestionClient();
            var preview = new Preview();
            var settings = PinSettings();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, preview,
                    () => { session.SetNodesNamePinned(new[] { 1 }, true); return Prefixes(); }))
                {
                    controller.StartWholeDocument();
                    Assert.That(client.Snapshot, Is.Null);
                    Assert.That(preview.Captures, Is.Zero);
                    Assert.That(controller.IsBusy, Is.False);
                    controller.StartWholeDocument();
                    Assert.That(client.Snapshot.NodeKeys, Is.EqualTo(new[] { "n2" }));
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [Test]
        public void ModelCannotReturnSuggestionForReadonlyPinnedContextNode()
        {
            var session = Session();
            session.SetNodesNamePinned(new[] { 1 }, true);
            var client = new SuggestionClient(new PsdAiSuggestion("n1", "Forbidden", "越界", false),
                new PsdAiSuggestion("n2", "Allowed", "正常", false));
            var settings = PinSettings();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview()))
                {
                    controller.StartWholeDocument();
                    Assert.That(client.Snapshot.NodeKeys, Is.EqualTo(new[] { "n2" }));
                    Assert.That(controller.Error, Is.Not.Empty);
                    Assert.That(controller.Rows.Any(row => row.HasSuggestion || row.CanApply), Is.False);
                    Assert.That(controller.ApplyAll(), Is.False);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
                    Assert.That(session.GetNodeName(2), Is.EqualTo("Original2"));
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [Test]
        public void ReentrantExternalPinDuringOwnApplyStalesOthersAndPurgesFixedDrafts()
        {
            var session = Session(null, Node(1), Node(2), Node(3));
            bool armed = false, reentered = false;
            session.ContextChanged += () =>
            {
                if (!armed || reentered) return;
                reentered = true;
                session.SetNodesNamePinned(new[] { 2 }, true);
            };
            var settings = PinSettings();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings,
                    new ImmediateClient(), new Preview()))
                {
                    controller.StartWholeDocument();
                    armed = true;
                    Assert.That(controller.ApplyNode(1), Is.True, controller.Error);
                    Assert.That(session.IsNodeNamePinned(1) && session.IsNodeNamePinned(2), Is.True);
                    Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 3 }));
                    Assert.That(controller.IsStale, Is.True);
                    Assert.That(controller.Rows.Single().CanApply, Is.False);
                    session.SetNodesNamePinned(new[] { 2 }, false);
                    Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 3 }));
                    Assert.That(controller.ApplyNode(3), Is.False);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [Test]
        public void ExternalContextChangeFromPurePinNotificationCannotBeRebasedAway()
        {
            var session = Session();
            var settings = PinSettings();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings,
                    new ImmediateClient(), new Preview()))
                {
                    controller.StartWholeDocument();
                    bool reentered = false;
                    controller.Changed += () =>
                    {
                        if (reentered) return;
                        reentered = true;
                        session.SetDocumentVisible(false);
                    };
                    session.SetNodesNamePinned(new[] { 1 }, true);
                    Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 2 }));
                    Assert.That(controller.IsStale, Is.True);
                    Assert.That(controller.CanApplyAll, Is.False);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [Test]
        public void PurePinUndoPreservesOtherDraftsAndAiApplyUndoRestoresOnlyItsDraft()
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdNodeNameRepository.GetConfigPath(guid);
            var repository = new PsdNodeNameRepository();
            var session = new PsdSession(nameRepository: repository);
            session.Refresh(new PsdDocumentSnapshot(guid, 100, 100, new[] { Node(1), Node(2), Node(3) }));
            repository.Changed += session.RestoreNames;
            var settings = PinSettings();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings,
                    new ImmediateClient(), new Preview()))
                {
                    controller.StartWholeDocument();
                    var retained = controller.Rows.Single(row => row.LayerId == 2);
                    retained.SuggestedName = "Cancel";
                    retained.Selected = true;
                    long pinsVersion = session.NamePinsVersion;
                    Undo.IncrementCurrentGroup();
                    Assert.That(session.SetNodesNamePinned(new[] { 1 }, true), Is.True);
                    Undo.FlushUndoRecordObjects();
                    Undo.IncrementCurrentGroup();
                    Undo.PerformUndo();
                    Assert.That(session.IsNodeNamePinned(1), Is.False);
                    Assert.That(session.NamePinsVersion, Is.EqualTo(pinsVersion + 2));
                    Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 2, 3 }));
                    Assert.That(retained.Selected && retained.CanApply, Is.True);
                    Assert.That(controller.IsStale, Is.False);
                    Undo.PerformRedo();
                    Assert.That(session.IsNodeNamePinned(1), Is.True);
                    Assert.That(session.NamePinsVersion, Is.EqualTo(pinsVersion + 3));
                    Assert.That(controller.Rows[0], Is.SameAs(retained));
                    Assert.That(retained.Selected && retained.CanApply, Is.True);
                    Undo.IncrementCurrentGroup();
                    Assert.That(controller.ApplyNode(2), Is.True, controller.Error);
                    Undo.FlushUndoRecordObjects();
                    Undo.IncrementCurrentGroup();
                    Assert.That(session.GetNodeName(2), Is.EqualTo("Cancel"));
                    Assert.That(session.IsNodeNamePinned(2), Is.True);
                    Assert.That(controller.Rows.Single().CanApply, Is.True);
                    Undo.PerformUndo();
                    Assert.That(session.GetNodeName(2), Is.EqualTo("Original2"));
                    Assert.That(session.IsNodeNamePinned(2), Is.False);
                    Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 2, 3 }));
                    Assert.That(controller.IsStale, Is.False);
                    Assert.That(controller.Rows[0], Is.SameAs(retained));
                    Assert.That(retained.SuggestedName, Is.EqualTo("Cancel"));
                    Assert.That(retained.Selected && retained.CanApply && controller.Rows[1].CanApply, Is.True);
                    Undo.PerformRedo();
                    Assert.That(session.GetNodeName(2), Is.EqualTo("Cancel"));
                    Assert.That(session.IsNodeNamePinned(2), Is.True);
                    Assert.That(controller.Rows.Single().LayerId, Is.EqualTo(3));
                    Assert.That(controller.Rows.Single().CanApply, Is.True);
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(settings);
                repository.Changed -= session.RestoreNames;
                repository.Dispose();
                var config = AssetDatabase.LoadMainAssetAtPath(path);
                if (config != null) Undo.ClearUndo(config);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void ReanalysisDoesNotReviveItsPreviousDraftButSavedNamesStillUndo()
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdNodeNameRepository.GetConfigPath(guid);
            using var repository = new PsdNodeNameRepository();
            var session = new PsdSession(nameRepository: repository);
            session.Refresh(new PsdDocumentSnapshot(guid, 100, 100, new[] { Node(1), Node(2) }));
            repository.Changed += session.RestoreNames;
            try
            {
                using var controller = new PsdAiNamingController(session, _ => null, _settings,
                    new ImmediateClient(), new Preview());
                controller.StartWholeDocument();
                var originalDraft = controller.Rows.Single(row => row.LayerId == 1);
                originalDraft.SuggestedName = "OldDraft";
                Assert.That(controller.ApplyNode(1), Is.True);

                controller.StartWholeDocument();
                var latestDraft = controller.Rows.Single(row => row.LayerId == 1);
                latestDraft.SuggestedName = "NewDraft";
                Undo.PerformUndo();

                Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"), "重新分析不能抹掉已经保存的名称撤销记录。");
                Assert.That(controller.Rows.Any(row => ReferenceEquals(row, originalDraft)), Is.False);
                Assert.That(latestDraft.SuggestedName, Is.EqualTo("NewDraft"));
                Assert.That(latestDraft.CanApply, Is.False);
                Assert.That(controller.IsStale, Is.True);
            }
            finally
            {
                repository.Changed -= session.RestoreNames;
                var config = AssetDatabase.LoadMainAssetAtPath(path);
                if (config != null) Undo.ClearUndo(config);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void ContextChangeBeforeFirstAnalysisKeepsIdleControllerNonStale()
        {
            var session = Session();
            using (var controller = new PsdAiNamingController(session, _ => null, settings: _settings, client: new Client(), previewProvider: new Preview()))
            {
                session.SetDocumentVisible(false);
                Assert.That(controller.IsStale, Is.False);
                Assert.That(controller.IsBusy, Is.False);
                Assert.That(controller.Rows, Is.Empty);
                Assert.That(controller.Error, Is.Empty);
            }
        }

        [Test]
        public void DisposeWithoutEverStartingReleasesClientExactlyOnce()
        {
            var client = new Client();
            var controller = new PsdAiNamingController(Session(), _ => null, settings: _settings, client: client, previewProvider: new Preview());
            controller.Dispose();
            controller.Dispose();
            Assert.That(client.Disposals, Is.EqualTo(1));
        }

        [Test]
        public void MissingCredentialsFailBeforePreviewAndIdleDisposeReleasesClient()
        {
            var client = new MissingCredentialsClient(); var preview = new IncrementalPreview();
            var controller = new PsdAiNamingController(Session(), _ => null, settings: _settings, client: client, previewProvider: preview);
            controller.Start(new[] { 1 }, false);
            Assert.That(controller.IsBusy, Is.False);
            Assert.That(controller.Error, Does.Contain("API Key"));
            Assert.That(preview.Steps + preview.SynchronousCaptures, Is.Zero);
            controller.Dispose();
            Assert.That(client.Disposals, Is.EqualTo(1));
            controller.Dispose();
            Assert.That(client.Disposals, Is.EqualTo(1));
        }

        [UnityTest]
        public IEnumerator PreviewAdvancesByFramesAndCancellationDisposesItBeforeNetwork()
        {
            var client = new Client(); var preview = new IncrementalPreview();
            using (var controller = new PsdAiNamingController(Session(null, Enumerable.Range(1, 60).Select(id => Node(id)).ToArray()),
                _ => null, settings: _settings, client: client, previewProvider: preview))
            {
                controller.Start(Enumerable.Range(1, 60).ToArray(), false);
                Assert.That(controller.IsBusy, Is.True);
                Assert.That(preview.Steps, Is.Zero);
                yield return WaitFor(() => preview.Steps > 0);
                Assert.That(preview.Steps, Is.LessThan(60));
                controller.Cancel();
                int steps = preview.Steps;
                yield return null;
                Assert.That(preview.Steps, Is.EqualTo(steps));
                Assert.That(preview.Disposals, Is.EqualTo(1));
                Assert.That(preview.SynchronousCaptures, Is.Zero);
                Assert.That(client.Callback, Is.Null);
            }
        }

        [UnityTest]
        public IEnumerator IncrementalPreviewFinishesBeforeAnalysisAndKeepsSettingsSnapshot()
        {
            var client = new Client(); var preview = new IncrementalPreview();
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v"; settings.SuggestComponentUsages = false;
            try
            {
                settings.Rules = "预览启动前规则";
                using (var controller = new PsdAiNamingController(Session(), _ => null, settings, client, preview))
                {
                    controller.Start(new[] { 1, 2 }, false);
                    settings.Rules = "预览期间修改规则";
                    Assert.That(client.Callback, Is.Null);
                    yield return WaitFor(() => client.Callback != null);
                    Assert.That(preview.Steps, Is.EqualTo(2));
                    Assert.That(preview.Disposals, Is.EqualTo(1));
                    Assert.That(client.Settings.Rules, Is.EqualTo("预览启动前规则"));
                    client.Release = true;
                    yield return WaitFor(() => !controller.IsBusy);
                    Assert.That(controller.Rows.All(row => row.CanApply), Is.True);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [UnityTest]
        public IEnumerator ContextChangeCancelsPendingPreviewBeforeClientStarts()
        {
            var session = Session(); var client = new Client(); var preview = new IncrementalPreview();
            using (var controller = new PsdAiNamingController(session, _ => null, settings: _settings, client: client, previewProvider: preview))
            {
                controller.Start(new[] { 1, 2 }, false);
                yield return WaitFor(() => preview.Steps > 0);
                session.SetDocumentVisible(false);
                Assert.That(controller.IsStale, Is.True);
                Assert.That(controller.IsBusy, Is.False);
                Assert.That(preview.Disposals, Is.EqualTo(1));
                yield return null;
                Assert.That(client.Callback, Is.Null);
            }
        }

        [UnityTest]
        public IEnumerator BusyStartDoesNotReplaceOrCancelCurrentRequest()
        {
            var client = new Client();
            using (var controller = new PsdAiNamingController(Session(), _ => null, settings: _settings, client: client, previewProvider: new Preview()))
            {
                controller.Start(new[] { 1 }, false);
                yield return WaitFor(() => client.Callback != null);
                var callback = client.Callback;
                controller.Start(new[] { 2 }, false);
                Assert.That(controller.IsBusy, Is.True);
                Assert.That(controller.Rows.Single().LayerId, Is.EqualTo(1));
                Assert.That(client.Callback, Is.SameAs(callback));
                Assert.That(client.Disposals, Is.Zero);
                client.Release = true;
                yield return WaitFor(() => !controller.IsBusy);
                Assert.That(controller.Rows.Single().LayerId, Is.EqualTo(1));
            }
        }

        [UnityTest]
        public IEnumerator CompletionObserversSeeIdleStateAndNoFurtherFrameNotifications()
        {
            var client = new Client { Release = true };
            using (var controller = new PsdAiNamingController(Session(), _ => null, settings: _settings, client: client, previewProvider: new Preview()))
            {
                var completedStates = new List<bool>();
                int notifications = 0;
                controller.Changed += () =>
                {
                    notifications++;
                    if (controller.Rows.Any(row => row.CanApply)) completedStates.Add(controller.IsBusy);
                };
                controller.Start(new[] { 1 }, false);
                yield return WaitFor(() => !controller.IsBusy);
                Assert.That(completedStates, Is.Not.Empty);
                Assert.That(completedStates.All(busy => !busy), Is.True, "结果完成通知必须在解除 busy 后触发。");
                int finishedNotifications = notifications;
                yield return null;
                yield return null;
                Assert.That(notifications, Is.EqualTo(finishedNotifications));
                Assert.That(client.Disposals, Is.EqualTo(1));
                Assert.That(controller.IsBusy, Is.False);
            }
        }

        [Test]
        public void SynchronousCompletionDoesNotRemainBusyOrLoseResult()
        {
            var client = new ImmediateClient();
            using (var controller = new PsdAiNamingController(Session(), _ => null, settings: _settings, client: client, previewProvider: new Preview()))
            {
                bool? completedBusy = null;
                controller.Changed += () =>
                {
                    if (controller.Rows.Any(row => row.CanApply)) completedBusy = controller.IsBusy;
                };
                controller.Start(new[] { 1 }, false);
                Assert.That(controller.IsBusy, Is.False);
                Assert.That(controller.Rows.Single().CanApply, Is.True);
                Assert.That(client.Disposals, Is.EqualTo(1));
                Assert.That(completedBusy, Is.EqualTo(false));
            }
        }

        [UnityTest]
        public IEnumerator SelectionDoesNotInvalidateAndNoPreviewForcesReview()
        {
            var session = Session(); var client = new Client();
            using (var controller = new PsdAiNamingController(session, _ => null, settings: _settings, client: client, previewProvider: new Preview()))
            {
                controller.Start(new[] { 1, 2 }, false);
                yield return WaitFor(() => client.Callback != null);
                session.Select(2);
                Assert.That(controller.IsStale, Is.False);
                client.Release = true;
                yield return WaitFor(() => !controller.IsBusy);
                Assert.That(controller.Rows.All(r => r.NeedsReview && r.CanApply && !r.Selected), Is.True);
                Assert.That(client.Disposals, Is.EqualTo(1));
            }
        }

        [UnityTest]
        public IEnumerator CancelAndContextMutationRejectLateCallbacks()
        {
            var session = Session(); var client = new Client();
            using (var controller = new PsdAiNamingController(session, _ => null, settings: _settings, client: client, previewProvider: new Preview()))
            {
                controller.Start(new[] { 1 }, false);
                yield return WaitFor(() => client.Callback != null);
                var old = client.Callback;
                controller.Cancel();
                old(new[] { new PsdAiSuggestion("n1", "Late", "迟到", false) });
                Assert.That(controller.Rows.Any(r => r.CanApply), Is.False);
                controller.Start(new[] { 1 }, false);
                client.Callback = null;
                yield return WaitFor(() => client.Callback != null);
                old = client.Callback;
                session.SetDocumentVisible(false);
                Assert.That(controller.IsBusy, Is.False);
                Assert.That(controller.IsStale, Is.True);
                old(new[] { new PsdAiSuggestion("n1", "Late", "迟到", false) });
                Assert.That(controller.ApplySelected(), Is.False);
            }
        }

        [UnityTest]
        public IEnumerator ScopeDeduplicatesSubtreesWithoutFilteringUnimportedNodesAndSnapshotsSettings()
        {
            var session = Session(null, Node(1, group: true), Node(2, 1), Node(3, 1));
            var client = new Client(); var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v"; settings.SuggestComponentUsages = false;
            try
            {
                settings.Rules = "启动规则";
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview()))
                {
                    controller.Start(new[] { 1, 2, 1 }, true);
                    settings.Rules = "修改后规则";
                    yield return WaitFor(() => client.Callback != null);
                    Assert.That(controller.Rows.Select(r => r.LayerId), Is.EquivalentTo(new[] { 1, 2, 3 }));
                    Assert.That(client.Snapshot.NodeKeys.Distinct().Count(), Is.EqualTo(3));
                    Assert.That(client.Settings.Rules, Is.EqualTo("启动规则"));
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [Test]
        public void TooManyAndVirtualRootFailBeforeClientStarts()
        {
            var session = Session(null, Enumerable.Range(1, 61).Select(id => Node(id)).ToArray());
            var client = new Client();
            using (var controller = new PsdAiNamingController(session, _ => null, settings: _settings, client: client, previewProvider: new Preview()))
            {
                controller.Start(Enumerable.Range(1, 61).ToArray(), false);
                Assert.That(controller.IsBusy, Is.False);
                Assert.That(controller.Error, Is.Not.Empty);
                controller.Start(new[] { -999 }, true);
                Assert.That(controller.Error, Is.Not.Empty);
                Assert.That(client.Callback, Is.Null);
            }
        }

        [UnityTest]
        public IEnumerator MissingSuggestionCannotBeAppliedEvenWhenEdited()
        {
            var client = new Client();
            using (var controller = new PsdAiNamingController(Session(), _ => null, settings: _settings, client: client, previewProvider: new Preview()))
            {
                controller.Start(new[] { 1, 2 }, false);
                yield return WaitFor(() => client.Callback != null);
                client.Callback(new[] { new PsdAiSuggestion("n1", "Confirm", "确认", false) });
                controller.Rows.Single(r => r.LayerId == 2).SuggestedName = "Manual";
                Assert.That(controller.Rows.Single(r => r.LayerId == 2).CanApply, Is.False);
                Assert.That(controller.Rows.Single(r => r.LayerId == 1).CanApply, Is.True);
            }
        }

        [Test]
        public void SuccessfulApplyKeepsOtherDraftsAndRebasesThemWithoutStaleNotifications()
        {
            var repository = new Repository();
            var session = Session(repository);
            using (var controller = new PsdAiNamingController(session, _ => null,
                settings: _settings, client: new ImmediateClient(), previewProvider: new Preview()))
            {
                controller.Start(new[] { 1, 2 }, false);
                Assert.That(controller.ApplySelected(), Is.False);
                Assert.That(controller.Error, Is.Not.Empty);
                controller.Rows[0].Selected = true;
                var notifiedRowCounts = new List<int>();
                var notifiedStaleStates = new List<bool>();
                controller.Changed += () =>
                {
                    notifiedRowCounts.Add(controller.Rows.Count);
                    notifiedStaleStates.Add(controller.IsStale);
                };

                Assert.That(controller.ApplySelected(), Is.True);
                Assert.That(notifiedRowCounts, Is.EqualTo(new[] { 1 }),
                    "自身保存只能发布已移除当前项、其余仍有效的建议快照。");
                Assert.That(notifiedStaleStates, Is.EqualTo(new[] { false }));
                Assert.That(controller.Rows.Single().LayerId, Is.EqualTo(2));
                Assert.That(controller.IsStale, Is.False);
                Assert.That(controller.Error, Is.Empty);
                Assert.That(repository.Saves, Is.EqualTo(1));
                Assert.That(session.GetNodeName(1), Is.EqualTo("Confirm"));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Original2"));
                Assert.That(session.Document.Find(1).Name, Is.EqualTo("Original1"));
                Assert.That(controller.ApplySelected(), Is.False);
                Assert.That(repository.Saves, Is.EqualTo(1));

                controller.Start(new[] { 2 }, false);
                Assert.That(controller.Rows.Single().LayerId, Is.EqualTo(2));
                Assert.That(controller.Rows.Single().CanApply, Is.True);
                Assert.That(controller.IsBusy, Is.False);
                Assert.That(controller.IsStale, Is.False);
                Assert.That(controller.Error, Is.Empty);
            }
        }

        [Test]
        public void RegularNameUsesFrozenFullPrefixSequenceWithoutEditingDraftOrOtherSuggestions()
        {
            var repository = new Repository();
            var session = Session(repository, Node(1, null, true), Node(2, 1));
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v";
            var prefixes = ValidationPrefixes();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings,
                    new ImmediateClient(), new Preview(), Prefixes, validationPrefixesProvider: () => prefixes))
                {
                    controller.Start(new[] { 1, 2 }, false);
                    var row = controller.Rows.Single(r => r.LayerId == 1);
                    var child = controller.Rows.Single(r => r.LayerId == 2);
                    row.SuggestedName = "Rtf_Art_GoldIcon";
                    child.SuggestedName = "Cancel";
                    Assert.That(row.ComponentKind, Is.Null, "常规选项不依赖 AI 角色。");
                    Assert.That(controller.HasRegularNameOption(1), Is.False);
                    Assert.That(controller.CanApplyRegularName(1), Is.False);
                    Assert.That(controller.ApplyRegularName(1), Is.False);
                    Assert.That(row.SuggestedName, Is.EqualTo("Rtf_Art_GoldIcon"));
                    settings.UseComponentPrefixes = true;
                    prefixes.Clear();
                    Assert.That(controller.HasRegularNameOption(1), Is.True);
                    Assert.That(controller.CanApplyRegularName(1), Is.True);
                    var observedDrafts = new List<string>();
                    controller.Changed += () => observedDrafts.Add(row.SuggestedName);

                    Assert.That(controller.ApplyRegularName(1), Is.True, controller.Error);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("GoldIcon"));
                    Assert.That(row.SuggestedName, Is.EqualTo("Rtf_Art_GoldIcon"));
                    Assert.That(observedDrafts, Is.EqualTo(new[] { "Rtf_Art_GoldIcon" }));
                    Assert.That(repository.Saves, Is.EqualTo(1));
                    Assert.That(controller.Rows.Single(), Is.SameAs(child));
                    Assert.That(child.SuggestedName, Is.EqualTo("Cancel"));
                    Assert.That(child.Path, Is.EqualTo("GoldIcon/Original2"));
                    Assert.That(child.CanApply, Is.True);
                    Assert.That(controller.IsStale, Is.False);
                    Assert.That(session.CaptureNames().Usages, Is.Empty);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [TestCase("Confirm", false)]
        [TestCase("Unknown_Confirm", false)]
        [TestCase("Rtf_Unknown_Confirm", false)]
        [TestCase("Unknown_Art_Confirm", false)]
        [TestCase("Rtf__Confirm", false)]
        [TestCase("Rtf_", false)]
        [TestCase("Rtf_confirm", true)]
        [TestCase("Rtf_Confirm-Now", true)]
        public void RegularNameNeverStripsUnknownOrIncompletePrefixesOrAppliesInvalidSemanticNames(string draft, bool hasOption)
        {
            var repository = new Repository(); var session = Session(repository);
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v";
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings,
                    new ImmediateClient(), new Preview(), Prefixes, validationPrefixesProvider: ValidationPrefixes))
                {
                    controller.Start(new[] { 1 }, false);
                    controller.Rows.Single().SuggestedName = draft;
                    settings.UseComponentPrefixes = true;
                    Assert.That(controller.HasRegularNameOption(1), Is.EqualTo(hasOption));
                    Assert.That(controller.CanApplyRegularName(1), Is.False);
                    Assert.That(controller.HasRegularNameOption(999), Is.False);
                    Assert.That(controller.ApplyRegularName(1), Is.False);
                    Assert.That(controller.ApplyRegularName(999), Is.False);
                    Assert.That(controller.Rows.Single().SuggestedName, Is.EqualTo(draft));
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
                    Assert.That(repository.Saves, Is.Zero);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RegularNameFailureKeepsOriginalDraftAndPendingSuggestions(bool siblingConflict)
        {
            var repository = new Repository();
            var sibling = new PsdNode(2, null, "Confirm", false, false, true, false, "", new PixelRect(0, 0, 20, 20), 2);
            var session = Session(repository, Node(1), siblingConflict ? sibling : Node(2));
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v";
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings,
                    new ImmediateClient(), new Preview(), Prefixes, validationPrefixesProvider: ValidationPrefixes))
                {
                    controller.Start(new[] { 1, 2 }, false);
                    var row = controller.Rows.Single(r => r.LayerId == 1);
                    row.SuggestedName = "Rtf_Art_Confirm";
                    settings.UseComponentPrefixes = true;
                    repository.Fail = !siblingConflict;
                    long version = session.ContextVersion;
                    var observedDrafts = new List<string>();
                    controller.Changed += () => observedDrafts.Add(row.SuggestedName);

                    Assert.That(controller.ApplyRegularName(1), Is.False);
                    Assert.That(controller.Rows.Count, Is.EqualTo(2));
                    Assert.That(row.SuggestedName, Is.EqualTo("Rtf_Art_Confirm"));
                    Assert.That(observedDrafts, Is.EqualTo(new[] { "Rtf_Art_Confirm" }));
                    Assert.That(row.HasSuggestion && row.CanApply, Is.True);
                    Assert.That(controller.CanApplyRegularName(1), Is.True);
                    Assert.That(session.ContextVersion, Is.EqualTo(version));
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
                    Assert.That(repository.Saves, Is.Zero);
                    Assert.That(session.CaptureNames().PinnedIds, Is.Empty);
                    Assert.That(controller.IsStale, Is.False);

                    repository.Fail = false;
                    row.SuggestedName = "Rtf_Art_Cancel";
                    Assert.That(controller.ApplyRegularName(1), Is.True, controller.Error);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Cancel"));
                    Assert.That(session.IsNodeNamePinned(1), Is.True);
                    Assert.That(repository.Saves, Is.EqualTo(1));
                    Assert.That(controller.Rows.Single().LayerId, Is.EqualTo(2));
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [Test]
        public void ApplyAllIncludesUnselectedInvalidDraftsAndIsAtomicAcrossValidationConflictAndSaveFailure()
        {
            var repository = new Repository(); var session = Session(repository, Node(1), Node(2), Node(3));
            var client = new SuggestionClient(
                new PsdAiSuggestion("n1", "Confirm", "确认", false),
                new PsdAiSuggestion("n2", "Cancel", "取消", false));
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, client,
                new Preview(), Prefixes, validationPrefixesProvider: ValidationPrefixes))
            {
                controller.Start(new[] { 1, 2, 3 }, false);
                var first = controller.Rows.Single(row => row.LayerId == 1);
                var second = controller.Rows.Single(row => row.LayerId == 2);
                var missing = controller.Rows.Single(row => row.LayerId == 3);
                first.SuggestedName = "Rtf_Art_Confirm";
                second.SuggestedName = "";
                first.Selected = true;
                Assert.That(second.HasSuggestion, Is.True, "清空草稿不等于丢弃建议。");
                Assert.That(missing.HasSuggestion, Is.False);
                Assert.That(controller.CanApplyAll, Is.False);
                Assert.That(controller.CanDiscard, Is.True);
                Assert.That(controller.ApplyAll(), Is.False);
                Assert.That(controller.Rows.Count, Is.EqualTo(3));
                Assert.That(repository.Saves, Is.Zero);

                second.SuggestedName = "Rtf_Art_Confirm";
                Assert.That(controller.CanApplyAll, Is.True);
                Assert.That(controller.ApplyAll(), Is.False, "同级重名不得只消费其中一个建议。");
                second.SuggestedName = "BusinessRef_Cancel";
                repository.Fail = true;
                Assert.That(controller.ApplyAll(), Is.False);
                Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Original2"));
                Assert.That(controller.Rows.Count, Is.EqualTo(3));
                Assert.That(controller.Rows.Count(row => row.HasSuggestion), Is.EqualTo(2));
                Assert.That(first.Selected, Is.True);
                Assert.That(second.Selected, Is.False);
                Assert.That(controller.IsStale, Is.False);
                Assert.That(repository.Saves, Is.Zero);

                repository.Fail = false;
                Assert.That(controller.ApplyAll(), Is.True, controller.Error);
                Assert.That(session.GetNodeName(1), Is.EqualTo("Rtf_Art_Confirm"));
                Assert.That(session.GetNodeName(2), Is.EqualTo("BusinessRef_Cancel"));
                Assert.That(session.GetNodeName(3), Is.EqualTo("Original3"));
                Assert.That(repository.Saves, Is.EqualTo(1));
                Assert.That(controller.Rows.Single(), Is.SameAs(missing));
                Assert.That(controller.CanApplyAll, Is.False);
                Assert.That(controller.CanDiscard, Is.False);
                Assert.That(controller.ApplyAll(), Is.False);
                Assert.That(session.CaptureNames().Usages, Is.Empty);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ApplySubtreeIncludesRootAndDeepPendingButNotMissingResultsOrOutsideSuggestions(bool rootHasSuggestion)
        {
            var repository = new Repository();
            var session = Session(repository, Node(1, null, true), Node(2, 1, true), Node(3, 2), Node(4), Node(5, 1));
            var suggestions = new List<PsdAiSuggestion>
            {
                new PsdAiSuggestion("n2", "Container", "容器", false),
                new PsdAiSuggestion("n3", "Icon", "图标", false),
                new PsdAiSuggestion("n4", "Outside", "范围外", false)
            };
            if (rootHasSuggestion) suggestions.Add(new PsdAiSuggestion("n1", "Panel", "根", false));
            using (var controller = new PsdAiNamingController(session, _ => null, _settings,
                new SuggestionClient(suggestions.ToArray()), new Preview(), Prefixes, validationPrefixesProvider: ValidationPrefixes))
            {
                controller.Start(new[] { 1, 2, 3, 4, 5 }, false);
                var child = controller.Rows.Single(row => row.LayerId == 3);
                var outside = controller.Rows.Single(row => row.LayerId == 4);
                outside.Selected = true;
                child.SuggestedName = "";
                Assert.That(controller.GetSubtreeSuggestionIds(1), Is.EqualTo(rootHasSuggestion ? new[] { 1, 2, 3 } : new[] { 2, 3 }));
                Assert.That(controller.GetSubtreeSuggestionIds(2), Is.EqualTo(new[] { 2, 3 }));
                Assert.That(controller.GetSubtreeSuggestionIds(3), Is.EqualTo(new[] { 3 }));
                Assert.That(controller.GetSubtreeSuggestionIds(5), Is.Empty);
                Assert.That(controller.GetSubtreeSuggestionIds(999), Is.Empty);
                Assert.That(controller.ApplySubtree(999), Is.False);
                Assert.That(controller.ApplySubtree(1), Is.False, "子树不能静默漏过空草稿。");
                Assert.That(repository.Saves, Is.Zero);
                child.SuggestedName = "Art_Icon";
                if (rootHasSuggestion)
                {
                    var root = controller.Rows.Single(row => row.LayerId == 1);
                    root.SuggestedName = "";
                    Assert.That(controller.ApplySubtree(1), Is.False, "子树自身的无效建议同样必须阻止整批。");
                    Assert.That(repository.Saves, Is.Zero);
                    root.SuggestedName = "Panel";
                }
                repository.Fail = true;
                Assert.That(controller.ApplySubtree(1), Is.False);
                Assert.That(controller.Rows.Count(row => row.HasSuggestion), Is.EqualTo(rootHasSuggestion ? 4 : 3));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Original2"));
                Assert.That(session.GetNodeName(3), Is.EqualTo("Original3"));
                repository.Fail = false;

                Assert.That(controller.ApplySubtree(1), Is.True, controller.Error);
                Assert.That(session.GetNodeName(1), Is.EqualTo(rootHasSuggestion ? "Panel" : "Original1"));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Container"));
                Assert.That(session.GetNodeName(3), Is.EqualTo("Art_Icon"));
                Assert.That(session.GetNodeName(4), Is.EqualTo("Original4"));
                Assert.That(session.GetNodeName(5), Is.EqualTo("Original5"));
                Assert.That(repository.Saves, Is.EqualTo(1));
                Assert.That(controller.Rows.Single(row => row.HasSuggestion), Is.SameAs(outside));
                Assert.That(outside.Selected && outside.CanApply, Is.True);
                Assert.That(outside.SuggestedName, Is.EqualTo("Outside"));
                Assert.That(controller.CanApplyAll, Is.True);
                Assert.That(controller.IsStale, Is.False);
                Assert.That(controller.ApplySubtree(1), Is.False);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void NodeAndSubtreeDiscardOnlyRemovePendingCacheAndNeverRestoreOtherStaleSuggestions(bool stale)
        {
            var repository = new Repository();
            var session = Session(repository, Node(1, null, true), Node(2, 1, true), Node(3, 2), Node(4), Node(5, 1));
            var client = new SuggestionClient(
                new PsdAiSuggestion("n2", "Container", "容器", false),
                new PsdAiSuggestion("n3", "Icon", "图标", false),
                new PsdAiSuggestion("n4", "Outside", "范围外", false));
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, client, new Preview()))
            {
                controller.Start(new[] { 1, 2, 3, 4, 5 }, false);
                var outside = controller.Rows.Single(row => row.LayerId == 4);
                outside.Selected = true;
                controller.Rows.Single(row => row.LayerId == 2).SuggestedName = "";
                if (stale) session.SetDocumentVisible(false);
                long version = session.ContextVersion;
                Assert.That(controller.CanDiscard, Is.True);
                Assert.That(controller.DiscardNode(1), Is.False, "无建议的父节点不能当作单项删除。");
                Assert.That(controller.DiscardNode(999), Is.False);
                Assert.That(controller.DiscardSubtree(999), Is.False);
                Assert.That(controller.DiscardSubtree(5), Is.False);
                Assert.That(controller.DiscardNode(3), Is.True);
                Assert.That(controller.GetSubtreeSuggestionIds(1), Is.EqualTo(new[] { 2 }));
                Assert.That(controller.DiscardSubtree(1), Is.True, "无自身建议的父节点仍须丢弃深层 pending。");
                Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 1, 4, 5 }));
                Assert.That(controller.Rows.Single(row => row.HasSuggestion), Is.SameAs(outside));
                Assert.That(outside.SuggestedName, Is.EqualTo("Outside"));
                Assert.That(outside.CanApply, Is.EqualTo(!stale));
                Assert.That(outside.Selected, Is.EqualTo(!stale));
                Assert.That(controller.CanApplyAll, Is.EqualTo(!stale));
                Assert.That(controller.IsStale, Is.EqualTo(stale));
                Assert.That(controller.DiscardSubtree(4), Is.True, "Core子树API包含作为根的单节点本身。");
                Assert.That(controller.IsStale, Is.EqualTo(stale));
                Assert.That(controller.CanDiscard, Is.False);
                Assert.That(controller.DiscardNode(4), Is.False);
                Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 1, 5 }));
                Assert.That(session.ContextVersion, Is.EqualTo(version));
                Assert.That(repository.Saves, Is.Zero);
                Assert.That(session.GetNodeName(2), Is.EqualTo("Original2"));
                Assert.That(session.GetNodeName(3), Is.EqualTo("Original3"));
                Assert.That(session.GetNodeName(4), Is.EqualTo("Original4"));
                controller.Discard();
                Assert.That(controller.Rows, Is.Empty);
                Assert.That(controller.IsStale, Is.False, "旧全量Discard保留清空审核会话的兼容语义。");
            }
        }

        [Test]
        public void MissingResultPlaceholderCannotBecomePendingByEditingItsText()
        {
            var repository = new Repository(); var session = Session(repository);
            using (var controller = new PsdAiNamingController(session, _ => null, _settings,
                new SuggestionClient(), new Preview(), Prefixes, validationPrefixesProvider: ValidationPrefixes))
            {
                controller.Start(new[] { 1 }, false);
                controller.Rows.Single().SuggestedName = "Rtf_Confirm";
                Assert.That(controller.Rows.Single().HasSuggestion, Is.False);
                Assert.That(controller.GetSubtreeSuggestionIds(1), Is.Empty);
                Assert.That(controller.CanApplyAll, Is.False);
                Assert.That(controller.CanDiscard, Is.False);
                Assert.That(controller.ApplyAll(), Is.False);
                Assert.That(controller.ApplySubtree(1), Is.False);
                Assert.That(controller.ApplyRegularName(1), Is.False);
                Assert.That(controller.DiscardNode(1), Is.False);
                Assert.That(repository.Saves, Is.Zero);
                Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
            }
        }

        [UnityTest]
        public IEnumerator NewReviewActionsRejectBusyAndStaleApplyButAllowStaleDiscard()
        {
            var repository = new Repository(); var session = Session(repository); var client = new Client();
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, client,
                new Preview(), Prefixes, validationPrefixesProvider: ValidationPrefixes))
            {
                Assert.That(controller.CanApplyAll, Is.False);
                Assert.That(controller.CanDiscard, Is.False);
                controller.Start(new[] { 1, 2 }, false);
                yield return WaitFor(() => client.Callback != null);
                Assert.That(controller.IsBusy, Is.True);
                Assert.That(controller.CanApplyAll, Is.False);
                Assert.That(controller.CanDiscard, Is.False);
                Assert.That(controller.ApplyAll(), Is.False);
                Assert.That(controller.ApplySubtree(1), Is.False);
                Assert.That(controller.ApplyRegularName(1), Is.False);
                Assert.That(controller.DiscardNode(1), Is.False);
                Assert.That(controller.DiscardSubtree(1), Is.False);
                controller.Discard();
                Assert.That(controller.Rows.Count, Is.EqualTo(2));
                Assert.That(controller.IsBusy, Is.True);
                client.Callback(new[]
                {
                    new PsdAiSuggestion("n1", "Confirm", "确认", false),
                    new PsdAiSuggestion("n2", "Cancel", "取消", false)
                });
                Assert.That(controller.CanApplyAll, Is.True);
                Assert.That(controller.CanDiscard, Is.True);
                session.SetDocumentVisible(false);
                Assert.That(controller.IsStale, Is.True);
                Assert.That(controller.Rows.All(row => row.HasSuggestion), Is.True);
                Assert.That(controller.GetSubtreeSuggestionIds(1), Is.EqualTo(new[] { 1 }));
                Assert.That(controller.CanApplyAll, Is.False);
                Assert.That(controller.CanDiscard, Is.True);
                Assert.That(controller.ApplyAll(), Is.False);
                Assert.That(controller.ApplySubtree(1), Is.False);
                Assert.That(controller.ApplyRegularName(1), Is.False);
                Assert.That(controller.DiscardNode(1), Is.True);
                Assert.That(controller.Rows.Single().LayerId, Is.EqualTo(2));
                Assert.That(controller.Rows.Single().CanApply, Is.False);
                Assert.That(controller.IsStale, Is.True);
                Assert.That(repository.Saves, Is.Zero);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void NewApplyActionsPreserveReentrantContextInvalidationAndRejectNestedReviewActions(bool regular)
        {
            var repository = new Repository();
            var session = Session(repository, Node(1, null, true), Node(2, 1), Node(3));
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v";
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings,
                    new ImmediateClient(), new Preview(), Prefixes, validationPrefixesProvider: ValidationPrefixes))
                {
                    controller.Start(new[] { 1, 2, 3 }, false);
                    controller.Rows.Single(row => row.LayerId == 1).SuggestedName = "Action_Panel";
                    controller.Rows.Single(row => row.LayerId == 2).SuggestedName = "Art_Icon";
                    settings.UseComponentPrefixes = true;
                    bool reentered = false;
                    session.ContextChanged += () =>
                    {
                        if (reentered) return;
                        reentered = true;
                        Assert.That(controller.CanApplyAll, Is.False);
                        Assert.That(controller.CanDiscard, Is.False);
                        Assert.That(controller.ApplyAll(), Is.False);
                        Assert.That(controller.ApplyRegularName(3), Is.False);
                        Assert.That(controller.DiscardNode(3), Is.False);
                        Assert.That(controller.DiscardSubtree(3), Is.False);
                        controller.Discard();
                        session.SetDocumentVisible(false);
                    };

                    Assert.That(regular ? controller.ApplyRegularName(1) : controller.ApplySubtree(1), Is.True);
                    Assert.That(reentered, Is.True);
                    Assert.That(repository.Saves, Is.EqualTo(1));
                    Assert.That(session.GetNodeName(1), Is.EqualTo(regular ? "Panel" : "Action_Panel"));
                    Assert.That(session.GetNodeName(2), Is.EqualTo(regular ? "Original2" : "Art_Icon"));
                    Assert.That(session.GetNodeName(3), Is.EqualTo("Original3"));
                    Assert.That(controller.Rows.Count(row => row.HasSuggestion), Is.EqualTo(regular ? 2 : 1));
                    Assert.That(controller.IsStale, Is.True);
                    Assert.That(controller.Rows.All(row => !row.CanApply), Is.True);
                    Assert.That(controller.CanApplyAll, Is.False);
                    Assert.That(controller.CanDiscard, Is.True);
                    Assert.That(controller.DiscardNode(3), Is.True);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [Test]
        public void ApplyingUnchangedNameConsumesSuggestionWithoutSavingOrReportingFailure()
        {
            var repository = new Repository();
            var session = Session(repository);
            using (var controller = new PsdAiNamingController(session, _ => null,
                settings: _settings, client: new ImmediateClient(), previewProvider: new Preview()))
            {
                controller.Start(new[] { 1 }, false);
                var row = controller.Rows.Single();
                row.SuggestedName = "Original1";
                row.Selected = true;

                Assert.That(controller.ApplyNode(1), Is.True);
                Assert.That(controller.Rows, Is.Empty);
                Assert.That(controller.IsStale, Is.False);
                Assert.That(controller.Error, Is.Empty);
                Assert.That(repository.Saves, Is.Zero);
                Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
            }
        }

        [Test]
        public void ApplyDoesNotSuppressUnrelatedReentrantContextChanges()
        {
            var session = Session();
            using (var controller = new PsdAiNamingController(session, _ => null,
                settings: _settings, client: new ImmediateClient(), previewProvider: new Preview()))
            {
                controller.Start(new[] { 1 }, false);
                controller.SetSelection(true);
                bool sawExternalInvalidation = false;
                controller.Changed += () => sawExternalInvalidation |= controller.IsStale;
                session.ContextChanged += () =>
                {
                    if (session.DocumentVisible) session.SetDocumentVisible(false);
                };

                Assert.That(controller.ApplySelected(), Is.True);
                Assert.That(session.DocumentVisible, Is.False);
                Assert.That(sawExternalInvalidation, Is.True,
                    "只允许延后自身命名保存的通知，外部重入的上下文变更仍必须失效。");
                Assert.That(controller.Rows, Is.Empty);
                Assert.That(controller.IsStale, Is.False);
            }
        }

        [TestCase("selected")]
        [TestCase("all")]
        [TestCase("subtree")]
        public void SuccessfulBatchRemainsOnePersistentUndoStepWithoutRevivingSuggestions(string mode)
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdNodeNameRepository.GetConfigPath(guid);
            var repository = new PsdNodeNameRepository();
            var document = new PsdDocumentSnapshot(guid, 100, 100, new[] { Node(10, null, true), Node(1, 10), Node(2, 10) });
            var session = new PsdSession(nameRepository: repository);
            session.Refresh(document);
            repository.Changed += session.RestoreNames;
            var settings = PinSettings();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null,
                    settings: settings, client: new ImmediateClient(), previewProvider: new Preview()))
                {
                    controller.Start(new[] { 1, 2 }, false);
                    controller.Rows[1].SuggestedName = "Cancel";
                    if (mode == "selected") controller.SetSelection(true);
                    Undo.IncrementCurrentGroup();
                    Assert.That(mode == "selected" ? controller.ApplySelected() :
                        mode == "all" ? controller.ApplyAll() : controller.ApplySubtree(10), Is.True);
                    Undo.FlushUndoRecordObjects();
                    Undo.IncrementCurrentGroup();
                    Assert.That(controller.Rows, Is.Empty);
                    Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 1, 2 }));

                    Undo.PerformUndo();
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
                    Assert.That(session.GetNodeName(2), Is.EqualTo("Original2"));
                    Assert.That(session.GetNodeUsage(1), Is.Null);
                    Assert.That(session.CaptureNames().PinnedIds, Is.Empty);
                    Assert.That(controller.Rows, Is.Empty);
                    Assert.That(controller.IsStale, Is.False);
                    Assert.That(controller.Error, Is.Empty);
                    var undone = new PsdSession(nameRepository: repository);
                    undone.Refresh(document);
                    Assert.That(undone.GetNodeName(1), Is.EqualTo("Original1"));
                    Assert.That(undone.GetNodeName(2), Is.EqualTo("Original2"));
                    Assert.That(undone.GetNodeUsage(1), Is.Null);
                    Assert.That(undone.CaptureNames().PinnedIds, Is.Empty);

                    Undo.PerformRedo();
                    repository.Flush();
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Confirm"));
                    Assert.That(session.GetNodeName(2), Is.EqualTo("Cancel"));
                    Assert.That(session.GetNodeUsage(1), Is.Null, "纯命名不能额外创建用途。");
                    Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 1, 2 }));
                    Assert.That(controller.Rows, Is.Empty);
                    Assert.That(controller.IsStale, Is.False);
                    Assert.That(controller.Error, Is.Empty);
                    using (var reopenedRepository = new PsdNodeNameRepository())
                    {
                        var reopened = new PsdSession(nameRepository: reopenedRepository);
                        reopened.Refresh(document);
                        Assert.That(reopened.GetNodeName(1), Is.EqualTo("Confirm"));
                        Assert.That(reopened.GetNodeName(2), Is.EqualTo("Cancel"));
                        Assert.That(reopened.GetNodeUsage(1), Is.Null);
                        Assert.That(reopened.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 1, 2 }));
                    }
                    Assert.That(document.Find(1).Name, Is.EqualTo("Original1"));
                    Assert.That(document.Find(2).Name, Is.EqualTo("Original2"));
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(settings);
                repository.Changed -= session.RestoreNames;
                repository.Dispose();
                var config = AssetDatabase.LoadMainAssetAtPath(path);
                if (config != null) Undo.ClearUndo(config);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [Test]
        public void RegularNamePersistsSemanticSuffixAndRestoresDraftInOneUndoStep()
        {
            string guid = Guid.NewGuid().ToString("N");
            string path = PsdNodeNameRepository.GetConfigPath(guid);
            var repository = new PsdNodeNameRepository();
            var document = new PsdDocumentSnapshot(guid, 100, 100, new[] { Node(1) });
            var session = new PsdSession(nameRepository: repository);
            session.Refresh(document);
            repository.Changed += session.RestoreNames;
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v";
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings,
                    new ImmediateClient(), new Preview(), Prefixes, validationPrefixesProvider: ValidationPrefixes))
                {
                    controller.Start(new[] { 1 }, false);
                    var row = controller.Rows.Single();
                    row.SuggestedName = "Rtf_Art_Confirm";
                    settings.UseComponentPrefixes = true;
                    Undo.IncrementCurrentGroup();
                    Assert.That(controller.ApplyRegularName(1), Is.True, controller.Error);
                    Undo.FlushUndoRecordObjects();
                    Undo.IncrementCurrentGroup();
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Confirm"));
                    Assert.That(session.IsNodeNamePinned(1), Is.True);
                    Assert.That(controller.Rows, Is.Empty);

                    Undo.PerformUndo();
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
                    Assert.That(session.IsNodeNamePinned(1), Is.False);
                    Assert.That(controller.Rows.Single(), Is.SameAs(row));
                    Assert.That(row.SuggestedName, Is.EqualTo("Rtf_Art_Confirm"));
                    Assert.That(controller.CanApplyAll && controller.CanApplyRegularName(1) && controller.CanDiscard, Is.True);
                    Undo.PerformRedo();
                    repository.Flush();
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Confirm"));
                    Assert.That(session.IsNodeNamePinned(1), Is.True);
                    Assert.That(row.SuggestedName, Is.EqualTo("Rtf_Art_Confirm"));
                    Assert.That(controller.Rows, Is.Empty);
                    Assert.That(session.GetNodeUsage(1), Is.Null);
                    using (var reopenedRepository = new PsdNodeNameRepository())
                    {
                        var reopened = new PsdSession(nameRepository: reopenedRepository);
                        reopened.Refresh(document);
                        Assert.That(reopened.GetNodeName(1), Is.EqualTo("Confirm"));
                        Assert.That(reopened.IsNodeNamePinned(1), Is.True);
                    }
                    Assert.That(document.Find(1).Name, Is.EqualTo("Original1"));
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(settings);
                repository.Changed -= session.RestoreNames;
                repository.Dispose();
                var config = AssetDatabase.LoadMainAssetAtPath(path);
                if (config != null) Undo.ClearUndo(config);
                AssetDatabase.DeleteAsset(path);
            }
        }

        [UnityTest]
        public IEnumerator WholeBatchUsesSingleSaveAndPersistenceFailureLeavesAllNamesUntouched()
        {
            var repository = new Repository(); var session = Session(repository); var client = new Client { Release = true };
            using (var controller = new PsdAiNamingController(session, _ => null, settings: _settings, client: client, previewProvider: new Preview()))
            {
                controller.Start(new[] { 1, 2 }, false);
                yield return WaitFor(() => !controller.IsBusy);
                controller.SetSelection(true);
                repository.Fail = true;
                Assert.That(controller.ApplySelected(), Is.False);
                Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Original2"));
                Assert.That(controller.Rows.Count, Is.EqualTo(2));
                Assert.That(controller.Rows.All(row => row.Selected && row.CanApply), Is.True);
                Assert.That(controller.Rows.Select(row => row.SuggestedName), Is.EqualTo(new[] { "Result0", "Result1" }));
                Assert.That(controller.IsStale, Is.False);
                Assert.That(controller.Error, Is.Not.Empty);
                repository.Fail = false;
                Assert.That(controller.ApplySelected(), Is.True);
                Assert.That(repository.Saves, Is.EqualTo(1));
                Assert.That(session.Document.Find(1).Name, Is.EqualTo("Original1"));
                Assert.That(controller.Rows, Is.Empty);
                Assert.That(controller.IsStale, Is.False);
                Assert.That(controller.Error, Is.Empty);
            }
        }

        [UnityTest]
        public IEnumerator SiblingCollisionRejectsWholeBatchAndEditedInvalidNameIsRejected()
        {
            var repository = new Repository(); var session = Session(repository); var client = new Client { Release = true };
            using (var controller = new PsdAiNamingController(session, _ => null, settings: _settings, client: client, previewProvider: new Preview()))
            {
                controller.Start(new[] { 1, 2 }, false);
                yield return WaitFor(() => !controller.IsBusy);
                controller.Rows[0].SuggestedName = "Same";
                controller.Rows[1].SuggestedName = "Same";
                controller.SetSelection(true);
                Assert.That(controller.ApplySelected(), Is.False);
                Assert.That(repository.Saves, Is.Zero);
                Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Original2"));
                Assert.That(controller.Rows.Count, Is.EqualTo(2));
                Assert.That(controller.Rows.All(row => row.Selected && row.CanApply && row.SuggestedName == "Same"), Is.True);
                Assert.That(controller.IsStale, Is.False);
                Assert.That(controller.Error, Is.Not.Empty);
                controller.Rows[0].SuggestedName = "btn_Invalid";
                controller.Rows[1].SuggestedName = "Other";
                Assert.That(controller.ApplySelected(), Is.False);
                Assert.That(repository.Saves, Is.Zero);
                Assert.That(controller.Rows.Count, Is.EqualTo(2));
                Assert.That(controller.Rows.All(row => row.Selected), Is.True);
                Assert.That(controller.Rows.Select(row => row.SuggestedName), Is.EqualTo(new[] { "btn_Invalid", "Other" }));
                Assert.That(controller.IsStale, Is.False);
            }
        }

        [UnityTest]
        public IEnumerator ExactSixtyIsAllowedAndSelectionOnlyDoesNotIncludeChildren()
        {
            var nodes = Enumerable.Range(1, 60).Select(id => Node(id)).ToArray();
            var client = new Client();
            using (var controller = new PsdAiNamingController(Session(null, nodes), _ => null, settings: _settings, client: client, previewProvider: new Preview()))
            {
                controller.Start(Enumerable.Range(1, 60).ToArray(), false);
                yield return WaitFor(() => client.Callback != null);
                Assert.That(controller.Rows.Count, Is.EqualTo(60));
            }
            client = new Client();
            using (var controller = new PsdAiNamingController(Session(null, Node(1, group: true), Node(2, 1)), _ => null, settings: _settings, client: client, previewProvider: new Preview()))
            {
                controller.Start(new[] { 1 }, false);
                yield return WaitFor(() => client.Callback != null);
                Assert.That(controller.Rows.Select(r => r.LayerId), Is.EqualTo(new[] { 1 }));
            }
        }

        [UnityTest]
        public IEnumerator CrossBranchDuplicatesWarnWithoutBlockingApplication()
        {
            var session = Session(null, Node(1, group: true), Node(2, 1), Node(3, group: true), Node(4, 3));
            var client = new Client();
            using (var controller = new PsdAiNamingController(session, _ => null, settings: _settings, client: client, previewProvider: new Preview()))
            {
                controller.Start(new[] { 2, 4 }, false);
                yield return WaitFor(() => client.Callback != null);
                client.Callback(new[]
                {
                    new PsdAiSuggestion("n2", "Confirm", "确认", false),
                    new PsdAiSuggestion("n4", "Confirm", "确认", false)
                });
                Assert.That(controller.Rows.All(r => r.CanApply && r.NeedsReview), Is.True);
                Assert.That(controller.Rows.All(r => r.Reason.Contains("跨分支")), Is.True);
                controller.SetSelection(true);
                Assert.That(controller.ApplySelected(), Is.True);
            }
        }

        [UnityTest]
        public IEnumerator DisposeReleasesRequestAndRejectsCallback()
        {
            var client = new Client(); var controller = new PsdAiNamingController(Session(), _ => null, settings: _settings, client: client, previewProvider: new Preview());
            controller.Start(new[] { 1 }, false);
            yield return WaitFor(() => client.Callback != null);
            var callback = client.Callback;
            controller.Dispose();
            callback(new[] { new PsdAiSuggestion("n1", "Late", "迟到", false) });
            Assert.That(controller.IsBusy, Is.False);
            Assert.That(client.Disposals, Is.EqualTo(1));
            Assert.That(controller.Rows.Any(r => r.CanApply), Is.False);
        }
        [UnityTest]
        public IEnumerator WholeDocumentSkipsExcludedSubtreesAndIncludesSavedAncestorDescriptions()
        {
            var nodes = new[]
            {
                new PsdNode(1, null, "Weapons", true, false, true, false, "", new PixelRect(0, 0, 40, 40), 0),
                new PsdNode(2, 1, "Magazine", false, true, true, false, "sprite2", new PixelRect(0, 0, 20, 20), 1),
                new PsdNode(3, 1, "Unused", false, true, true, false, "sprite3", new PixelRect(20, 0, 20, 20), 2),
                new PsdNode(4, null, "Footer", false, true, true, false, "sprite4", new PixelRect(0, 40, 20, 20), 3)
            };
            var session = Session(null, nodes);
            session.SetNodeAnnotation(1, "这是武器栏");
            session.SetNodeAnnotation(2, "当前弹匣");
            session.SetNodeAnnotation(3, "机密：不导出");
            session.SetNodeExportable(3, false);
            var client = new Client();
            using (var controller = new PsdAiNamingController(session, _ => null,
                settings: _settings, client: client, previewProvider: new Preview()))
            {
                controller.StartWholeDocument();
                yield return WaitFor(() => client.Callback != null);
                Assert.That(controller.Rows.Select(r => r.LayerId), Is.EqualTo(new[] { 1, 2, 4 }));
                Assert.That(client.Snapshot.NodeKeys, Is.EqualTo(new[] { "n1", "n2", "n4" }));
                Assert.That(client.Snapshot.ContextJson, Does.Contain("这是武器栏"));
                Assert.That(client.Snapshot.ContextJson, Does.Contain("当前弹匣"));
                Assert.That(client.Snapshot.ContextJson, Does.Contain("ancestorDescriptions"));
                Assert.That(client.Snapshot.ContextJson, Does.Not.Contain("机密：不导出"));
                session.SetNodeAnnotation(1, "换一条说明");
                Assert.That(controller.IsStale, Is.True);
                Assert.That(controller.IsBusy, Is.False);
                Assert.That(controller.ApplySelected(), Is.False);
            }
        }

        [Test]
        public void AllExcludedStopsBeforeRequestAndCompletedResultsCanBeDiscardedWithoutSaving()
        {
            var node = new PsdNode(1, null, "Inventory", false, true, true, false, "sprite",
                new PixelRect(0, 0, 20, 20), 0);
            var session = Session(null, node);
            session.SetNodeExportable(1, false);
            var client = new Client();
            using (var controller = new PsdAiNamingController(session, _ => null,
                settings: _settings, client: client, previewProvider: new Preview()))
            {
                controller.StartWholeDocument();
                Assert.That(controller.IsBusy, Is.False);
                Assert.That(controller.Rows, Is.Empty);
                Assert.That(client.Callback, Is.Null);
                Assert.That(controller.Error, Does.Contain("可导出").And.Contain("不会发送"));
                session.SetNodeExportable(1, true);
                controller.StartWholeDocument();
                Assert.That(controller.Rows, Has.Count.EqualTo(1));
                Assert.That(controller.IsBusy, Is.True);
                controller.Cancel();
            }
            using (var controller = new PsdAiNamingController(session, _ => null,
                settings: _settings, client: new ImmediateClient(), previewProvider: new Preview()))
            {
                controller.StartWholeDocument();
                Assert.That(controller.Rows, Has.Count.EqualTo(1));
                controller.SetSelection(true);
                controller.Discard();
                Assert.That(controller.Rows, Is.Empty);
                Assert.That(controller.IsStale, Is.False);
                Assert.That(controller.ApplySelected(), Is.False);
                Assert.That(session.GetNodeName(1), Is.EqualTo("Inventory"));
            }
        }

        private sealed class SuggestionClient : IPsdAiNamingClient
        {
            private readonly IReadOnlyList<PsdAiSuggestion> _suggestions;
            public PsdAiNamingSnapshot Snapshot;
            public PsdAiRequestSettings Settings;
            public SuggestionClient(params PsdAiSuggestion[] suggestions) { _suggestions = suggestions; }
            public IEnumerator Analyze(PsdAiNamingSnapshot snapshot, PsdAiRequestSettings settings,
                Action<IReadOnlyList<PsdAiSuggestion>> completed)
            {
                Snapshot = snapshot; Settings = settings;
                completed(_suggestions);
                return Array.Empty<object>().GetEnumerator();
            }
            public void Dispose() { }
        }
        private static Dictionary<string, string> Prefixes() => new Dictionary<string, string>
        {
            ["Button"] = "Action", ["Image"] = "Art", ["TmpText"] = "Label"
        };

        [Test]
        public void ApplyNodeUsesIdInsteadOfLegacySelectionAndKeepsOtherReviewedDrafts()
        {
            var repository = new Repository(); var session = Session(repository);
            var client = new SuggestionClient(
                new PsdAiSuggestion("n1", "Confirm", "确认入口", false),
                new PsdAiSuggestion("n2", "Cancel", "取消入口", true));
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, client, new Preview()))
            {
                controller.Start(new[] { 1, 2 }, false);
                var remaining = controller.Rows.Single(row => row.LayerId == 2);
                remaining.SuggestedName = "Dismiss";
                remaining.Selected = true;
                Assert.That(controller.ApplyNode(1), Is.True, controller.Error);
                Assert.That(controller.Rows.Single(), Is.SameAs(remaining));
                Assert.That(remaining.SuggestedName, Is.EqualTo("Dismiss"));
                Assert.That(remaining.Reason, Is.EqualTo("取消入口"));
                Assert.That(remaining.NeedsReview, Is.True);
                Assert.That(remaining.Selected && remaining.CanApply, Is.True);
                Assert.That(session.GetNodeName(2), Is.EqualTo("Original2"));
                Assert.That(controller.ApplyNode(2), Is.True, controller.Error);
                Assert.That(session.GetNodeName(2), Is.EqualTo("Dismiss"));
                Assert.That(repository.Saves, Is.EqualTo(2));
            }
        }

        [Test]
        public void ApplyingParentRebasesRemainingPathWithoutChangingDraftOrInvalidatingIt()
        {
            var session = Session(null, Node(1, group: true), Node(2, 1));
            var client = new SuggestionClient(
                new PsdAiSuggestion("n1", "Header", "页头", false),
                new PsdAiSuggestion("n2", "Title", "标题", false));
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, client, new Preview()))
            {
                controller.Start(new[] { 1, 2 }, false);
                Assert.That(controller.ApplyNode(1), Is.True);
                var row = controller.Rows.Single();
                Assert.That(row.Path, Is.EqualTo("Header/Original2"));
                Assert.That(row.CurrentName, Is.EqualTo("Original2"));
                Assert.That(row.SuggestedName, Is.EqualTo("Title"));
                Assert.That(row.CanApply && !controller.IsStale, Is.True);
                Assert.That(controller.ApplyNode(2), Is.True);
            }
        }

        [Test]
        public void EditingDraftNotifiesObserversButDoesNotPersistBeforeApply()
        {
            var repository = new Repository(); var session = Session(repository);
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, new ImmediateClient(), new Preview()))
            {
                controller.Start(new[] { 1 }, false);
                var seenNames = new List<string>();
                controller.Changed += () => seenNames.Add(controller.Rows.Single().SuggestedName);
                controller.Rows.Single().SuggestedName = "Edited";
                Assert.That(seenNames, Is.EqualTo(new[] { "Edited" }));
                Assert.That(repository.Saves, Is.Zero);
                Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
            }
        }

        [Test]
        public void BatchWithMissingIdOrSiblingConflictIsAtomicAndCanBeRetried()
        {
            var repository = new Repository(); var session = Session(repository);
            var client = new SuggestionClient(
                new PsdAiSuggestion("n1", "Confirm", "确认", false),
                new PsdAiSuggestion("n2", "Cancel", "取消", false));
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, client, new Preview()))
            {
                controller.Start(new[] { 1, 2 }, false);
                Assert.That(controller.ApplyNodes(new[] { 1, 999 }), Is.False);
                Assert.That(repository.Saves, Is.Zero);
                controller.Rows[1].SuggestedName = "Confirm";
                Assert.That(controller.ApplyNodes(new[] { 1, 2 }), Is.False);
                Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Original2"));
                Assert.That(repository.Saves, Is.Zero);
                Assert.That(controller.Rows.All(row => row.CanApply), Is.True);
                controller.Rows[1].SuggestedName = "Cancel";
                Assert.That(controller.ApplyNodes(new[] { 1, 1, 2 }), Is.True, controller.Error);
                Assert.That(repository.Saves, Is.EqualTo(1));
                Assert.That(controller.Rows, Is.Empty);
            }
        }

        [Test]
        public void BatchCanConsumeUnchangedAndChangedNamesTogetherWithoutExtraSave()
        {
            var repository = new Repository(); var session = Session(repository);
            var client = new SuggestionClient(
                new PsdAiSuggestion("n1", "Original1", "已有名字合理", false),
                new PsdAiSuggestion("n2", "Cancel", "取消", false));
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, client, new Preview()))
            {
                controller.Start(new[] { 1, 2 }, false);
                Assert.That(controller.ApplyNodes(new[] { 1, 2 }), Is.True, controller.Error);
                Assert.That(repository.Saves, Is.EqualTo(1));
                Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Cancel"));
                Assert.That(controller.Rows, Is.Empty);
            }
        }

        [Test]
        public void ExternalMutationAfterOwnApplyStillInvalidatesRemainingSuggestions()
        {
            var session = Session();
            var client = new SuggestionClient(
                new PsdAiSuggestion("n1", "Confirm", "确认", false),
                new PsdAiSuggestion("n2", "Cancel", "取消", false));
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, client, new Preview()))
            {
                controller.Start(new[] { 1, 2 }, false);
                Assert.That(controller.ApplyNode(1), Is.True);
                session.SetNodeNames(new Dictionary<int, string> { [1] = "External" });
                Assert.That(controller.IsStale, Is.True);
                Assert.That(controller.Rows.Single().CanApply, Is.False);
                Assert.That(controller.ApplyNode(2), Is.False);
                Assert.That(session.GetNodeName(2), Is.EqualTo("Original2"));
            }
        }

        [Test]
        public void ReentrantExternalChangeDuringApplyKeepsRemainingSuggestionsStale()
        {
            var session = Session();
            var client = new SuggestionClient(
                new PsdAiSuggestion("n1", "Confirm", "确认", false),
                new PsdAiSuggestion("n2", "Cancel", "取消", false));
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, client, new Preview()))
            {
                controller.Start(new[] { 1, 2 }, false);
                session.ContextChanged += () =>
                {
                    if (session.DocumentVisible) session.SetDocumentVisible(false);
                };
                Assert.That(controller.ApplyNode(1), Is.True);
                Assert.That(controller.Rows.Single().LayerId, Is.EqualTo(2));
                Assert.That(controller.Rows.Single().CanApply, Is.False);
                Assert.That(controller.IsStale, Is.True);
                Assert.That(controller.ApplyNode(2), Is.False);
            }
        }

        [Test]
        public void NamingNeverReadsOrReplacesLegacyUsageAndDoesNotRequireButtonBackground()
        {
            var repository = new Repository(); var session = Session(repository);
            var confirmed = new PsdNodeUsage(PsdNodeUsageKind.Image, true);
            session.SetNodesUsage(new[] { 1 }, confirmed);
            repository.Saves = 0;
            var client = new SuggestionClient(new PsdAiSuggestion("n1", "Confirm", "确认", false,
                PsdNodeUsageKind.Button, true, null, "旧协议字段不再使用"));
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, client, new Preview()))
            {
                controller.Start(new[] { 1 }, false);
                Assert.That(client.Snapshot.ContextJson, Does.Not.Contain("confirmedUsage"));
                Assert.That(client.Snapshot.ContextJson, Does.Not.Contain("hitTargetCandidates"));
                Assert.That(client.Snapshot.HitTargetCandidates, Is.Empty);
                Assert.That(controller.Rows.Single().CanApply, Is.True);
                Assert.That(controller.ApplyNode(1), Is.True, controller.Error);
                Assert.That(session.GetNodeUsage(1), Is.EqualTo(confirmed));
                Assert.That(repository.Saves, Is.EqualTo(1));
            }
        }

        [TestCase("Action_Art_Old", "Action_Art_Confirm")]
        [TestCase("Unknown_Art_Old", "Confirm")]
        [TestCase("Art_Old", "Art_Confirm")]
        public void OrdinaryModePreservesOnlyWholeKnownPrefixSequence(string original, string expected)
        {
            var node = new PsdNode(1, null, original, false, false, true, false, "", new PixelRect(0, 0, 20, 20), 0);
            var session = Session(null, node);
            using (var controller = new PsdAiNamingController(session, _ => null, _settings,
                new ImmediateClient(), new Preview(), Prefixes))
            {
                controller.Start(new[] { 1 }, false);
                Assert.That(controller.Rows.Single().SuggestedName, Is.EqualTo(expected));
                Assert.That(controller.Rows.Single().Confidence, Is.Null);
                Assert.That(controller.Rows.Single().ComponentKind, Is.Null);
                Assert.That(controller.ApplyNode(1), Is.True, controller.Error);
                Assert.That(session.GetNodeName(1), Is.EqualTo(expected));
            }
        }

        private static Dictionary<string, string> ValidationPrefixes()
        {
            var result = Prefixes();
            result["RectTransform"] = "Rtf";
            result["ProjectComponent"] = "BusinessRef";
            return result;
        }

        [TestCase("Rtf_GoldIcon")]
        [TestCase("BusinessRef_GoldIcon")]
        [TestCase("Rtf_Art_GoldIcon")]
        public void ManualFullFrameworkPrefixOverridesImageRoleAndSingleApplyPreservesOtherDraft(string manualName)
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v"; settings.UseComponentPrefixes = true;
            var repository = new Repository(); var session = Session(repository);
            var client = new SuggestionClient(
                new PsdAiSuggestion("n1", "GoldIcon", "图标业务访问待复核", true, "Image", PsdAiConfidence.Low),
                new PsdAiSuggestion("n2", "Cancel", "取消", false, "Button", PsdAiConfidence.High));
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview(1, 2),
                    Prefixes, validationPrefixesProvider: ValidationPrefixes))
                {
                    controller.Start(new[] { 1, 2 }, false);
                    var row = controller.Rows.Single(item => item.LayerId == 1);
                    var other = controller.Rows.Single(item => item.LayerId == 2);
                    other.SuggestedName = "BusinessRef_Dismiss";
                    row.SuggestedName = manualName;
                    Assert.That(row.ComponentKind, Is.EqualTo("Image"));
                    Assert.That(row.NeedsReview, Is.True);
                    Assert.That(row.NameValidationError, Is.Empty);
                    Assert.That(row.CanApply, Is.True);
                    Assert.That(repository.Saves, Is.Zero);
                    Assert.That(controller.ApplyNode(1), Is.True, controller.Error);
                    Assert.That(session.GetNodeName(1), Is.EqualTo(manualName));
                    Assert.That(session.GetNodeName(2), Is.EqualTo("Original2"));
                    Assert.That(repository.Saves, Is.EqualTo(1));
                    Assert.That(session.CaptureNames().Usages, Is.Empty);
                    Assert.That(controller.IsStale, Is.False);
                    Assert.That(controller.Rows.Single(), Is.SameAs(other));
                    Assert.That(other.SuggestedName, Is.EqualTo("BusinessRef_Dismiss"));
                    Assert.That(other.CanApply, Is.True);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [TestCase("")]
        [TestCase("Unknown_GoldIcon")]
        [TestCase("Rtf_Unknown_GoldIcon")]
        [TestCase("Rtf__GoldIcon")]
        [TestCase("Rtf_")]
        [TestCase("Rtf_goldIcon")]
        [TestCase("Rtf_Gold-Icon")]
        public void InvalidManualNameCannotSaveAndDiagnosticClearsAfterCorrectionOrInvalidation(string invalidName)
        {
            var repository = new Repository(); var session = Session(repository);
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, new ImmediateClient(),
                new Preview(), Prefixes, validationPrefixesProvider: ValidationPrefixes))
            {
                controller.Start(new[] { 1 }, false);
                var row = controller.Rows.Single();
                Assert.That(row.NameValidationError, Is.Empty);
                row.SuggestedName = invalidName;
                Assert.That(row.NameValidationError, Is.Not.Empty);
                Assert.That(row.CanApply, Is.False);
                Assert.That(controller.ApplyNode(1), Is.False);
                Assert.That(repository.Saves, Is.Zero);
                row.SuggestedName = "Rtf_GoldIcon";
                Assert.That(row.CanApply, Is.True);
                Assert.That(row.NameValidationError, Is.Empty);
                row.SuggestedName = invalidName;
                controller.Cancel();
                Assert.That(row.NameValidationError, Is.Empty, "不再可用的建议不显示局部名称错误。");
            }
        }

        [TestCase("Rtf_Old", "Rtf_Confirm")]
        [TestCase("Rtf_Art_Old", "Rtf_Art_Confirm")]
        [TestCase("BusinessRef_Old", "BusinessRef_Confirm")]
        public void OrdinaryModePreservesFullFrameworkPrefixesDespiteBrokenAiRoleProvider(string original, string expected)
        {
            var node = new PsdNode(1, null, original, false, false, true, false, "", new PixelRect(0, 0, 20, 20), 0);
            var session = Session(null, node);
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, new ImmediateClient(),
                new Preview(), () => throw new InvalidOperationException("AI 角色歧义"),
                validationPrefixesProvider: ValidationPrefixes))
            {
                controller.Start(new[] { 1 }, false);
                var row = controller.Rows.Single();
                Assert.That(controller.Error, Is.Empty);
                Assert.That(row.SuggestedName, Is.EqualTo(expected));
                Assert.That(row.NameValidationError, Is.Empty);
                Assert.That(row.CanApply, Is.True);
                Assert.That(controller.ApplyNode(1), Is.True, controller.Error);
                Assert.That(session.GetNodeName(1), Is.EqualTo(expected));
            }
        }

        [Test]
        public void DefaultControllerUsesCompleteRegistryWhileNoBridgeStillAllowsOnlyPlainNames()
        {
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
            var provider = (Func<IReadOnlyDictionary<string, string>>)typeof(PsdComponentPrefixRules)
                .GetField("_provider", flags).GetValue(null);
            var validationProvider = (Func<IReadOnlyDictionary<string, string>>)typeof(PsdComponentPrefixRules)
                .GetField("_validationProvider", flags).GetValue(null);
            try
            {
                PsdComponentPrefixRules.Register(Prefixes, ValidationPrefixes);
                var node = new PsdNode(1, null, "Rtf_Old", false, false, true, false, "", new PixelRect(0, 0, 20, 20), 0);
                var session = Session(null, node);
                using (var controller = new PsdAiNamingController(session, _ => null, _settings, new ImmediateClient(), new Preview()))
                {
                    controller.Start(new[] { 1 }, false);
                    var row = controller.Rows.Single();
                    Assert.That(row.SuggestedName, Is.EqualTo("Rtf_Confirm"));
                    row.SuggestedName = "Rtf_Art_GoldIcon";
                    Assert.That(controller.ApplyNode(1), Is.True, controller.Error);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Rtf_Art_GoldIcon"));
                }
                PsdComponentPrefixRules.Clear();
                using (var controller = new PsdAiNamingController(Session(), _ => null, _settings, new ImmediateClient(), new Preview()))
                {
                    controller.Start(new[] { 1 }, false);
                    var row = controller.Rows.Single();
                    Assert.That(row.CanApply, Is.True);
                    row.SuggestedName = "Rtf_GoldIcon";
                    Assert.That(row.CanApply, Is.False);
                    row.SuggestedName = "GoldIcon";
                    Assert.That(controller.ApplyNode(1), Is.True, controller.Error);
                }
            }
            finally
            {
                if (provider == null) PsdComponentPrefixRules.Clear();
                else PsdComponentPrefixRules.Register(provider, validationProvider);
            }
        }

        [UnityTest]
        public IEnumerator CompleteNameValidationFreezesBeforePreviewAndRemainsFrozenThroughManualApply()
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v"; settings.UseComponentPrefixes = true;
            var prefixes = Prefixes(); var validation = ValidationPrefixes();
            var client = new Client(); var session = Session();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client,
                    new IncrementalPreview(), () => prefixes, validationPrefixesProvider: () => validation))
                {
                    controller.Start(new[] { 1 }, false);
                    prefixes["Image"] = "Changed";
                    validation.Clear();
                    validation["NewRef"] = "NewRef";
                    yield return WaitFor(() => client.Callback != null);
                    client.Callback(new[] { new PsdAiSuggestion("n1", "GoldIcon", "图标", false, "Image") });
                    var row = controller.Rows.Single();
                    Assert.That(row.SuggestedName, Is.EqualTo("Art_GoldIcon"));
                    row.SuggestedName = "NewRef_GoldIcon";
                    Assert.That(row.CanApply, Is.False);
                    row.SuggestedName = "Rtf_Art_GoldIcon";
                    Assert.That(row.NameValidationError, Is.Empty);
                    Assert.That(controller.ApplyNode(1), Is.True, controller.Error);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Rtf_Art_GoldIcon"));
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [TestCase("None", "Confirm")]
        [TestCase("Button", "Action_Confirm")]
        [TestCase("Image", "Art_Confirm")]
        [TestCase("TmpText", "Label_Confirm")]
        public void PrefixModeUsesActualRuleForTemporaryRoleAndPersistsOnlyFullName(string role, string expected)
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v"; settings.UseComponentPrefixes = true;
            try
            {
                var session = Session();
                var client = new SuggestionClient(new PsdAiSuggestion("n1", "Confirm", "确认语义", false, role));
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview(), Prefixes))
                {
                    controller.Start(new[] { 1 }, false);
                    var row = controller.Rows.Single();
                    Assert.That(row.SuggestedName, Is.EqualTo(expected));
                    Assert.That(row.ComponentKind, Is.EqualTo(role));
                    Assert.That(row.Confidence, Is.EqualTo(PsdAiConfidence.Medium), "五参客户端替身保留兼容的中置信度。");
                    Assert.That(row.CanApply, Is.True, "临时 Button 角色不要求点击背景。");
                    Assert.That(controller.ApplyNode(1), Is.True, controller.Error);
                    Assert.That(session.GetNodeName(1), Is.EqualTo(expected));
                    Assert.That(session.CaptureNames().Usages, Is.Empty);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [TestCase("None", "Confirm")]
        [TestCase("Button", "Action_Confirm")]
        [TestCase("Image", "Art_Confirm")]
        [TestCase("TmpText", "Label_Confirm")]
        public void LowConfidenceKeepsModelRoleAndPrefixUntilExplicitApplyAndDoesNotPersistUsage(string role, string expected)
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v"; settings.UseComponentPrefixes = true;
            settings.AutoPinAfterApply = false;
            var repository = new Repository();
            var unchangedSemantic = new PsdNode(1, null, "Confirm", false, false, true, false, "", new PixelRect(0, 0, 20, 20), 0);
            var session = Session(repository, unchangedSemantic, Node(2));
            var client = new SuggestionClient(
                new PsdAiSuggestion("n1", "Confirm", "布局支持业务访问，但用途仍有歧义", false, role, PsdAiConfidence.Low),
                new PsdAiSuggestion("n2", "Cancel", "静态说明，无需访问", false, "None", PsdAiConfidence.High));
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview(1, 2), Prefixes))
                {
                    controller.Start(new[] { 1, 2 }, false);
                    var row = controller.Rows.Single(item => item.LayerId == 1);
                    var other = controller.Rows.Single(item => item.LayerId == 2);
                    Assert.That(row.SuggestedName, Is.EqualTo(expected));
                    Assert.That(row.ComponentKind, Is.EqualTo(role));
                    Assert.That(row.Confidence, Is.EqualTo(PsdAiConfidence.Low));
                    Assert.That(row.NeedsReview && row.CanApply && !row.Selected, Is.True);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Confirm"), "低置信不能触发自动应用。");
                    Assert.That(repository.Saves, Is.Zero);
                    Assert.That(controller.ApplyNode(1), Is.True, controller.Error);
                    Assert.That(session.GetNodeName(1), Is.EqualTo(expected));
                    Assert.That(repository.Saves, Is.EqualTo(role == "None" ? 0 : 1));
                    Assert.That(session.CaptureNames().Usages, Is.Empty, "置信度与临时角色不能写入用途配置。");
                    Assert.That(controller.Rows.Single(), Is.SameAs(other));
                    Assert.That(other.SuggestedName, Is.EqualTo("Cancel"));
                    Assert.That(other.Confidence, Is.EqualTo(PsdAiConfidence.High));
                    Assert.That(other.CanApply, Is.True);
                    Assert.That(other.NeedsReview, Is.False);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [UnityTest]
        public IEnumerator PrefixModeAndMappingFreezeBeforePreviewAndStayFrozenUntilApply()
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v"; settings.UseComponentPrefixes = true;
            settings.BusinessContext = "请求启动前的业务背景";
            var prefixes = Prefixes(); var client = new Client(); var preview = new IncrementalPreview();
            try
            {
                var session = Session();
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, preview, () => prefixes))
                {
                    controller.Start(new[] { 1 }, false);
                    prefixes["Button"] = "Changed";
                    settings.UseComponentPrefixes = false;
                    settings.BusinessContext = "请求启动后的新背景";
                    yield return WaitFor(() => client.Callback != null);
                    Assert.That(client.Settings.UseComponentPrefixes, Is.True);
                    Assert.That(client.Settings.ComponentPrefixes["Button"], Is.EqualTo("Action"));
                    string body = System.Text.Encoding.UTF8.GetString(PsdAiProtocol.BuildBody(client.Snapshot, client.Settings));
                    Assert.That(body, Does.Contain("请求启动前的业务背景"));
                    Assert.That(body, Does.Not.Contain("请求启动后的新背景"));
                    client.Callback(new[] { new PsdAiSuggestion("n1", "Confirm", "确认", false, "Button") });
                    Assert.That(controller.Rows.Single().SuggestedName, Is.EqualTo("Action_Confirm"));
                    Assert.That(controller.ApplyNode(1), Is.True, controller.Error);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Action_Confirm"));
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [UnityTest]
        public IEnumerator OrdinaryModeAlsoFreezesItsExistingPrefixMapping()
        {
            var node = new PsdNode(1, null, "Action_Art_Old", false, false, true, false, "", new PixelRect(0, 0, 20, 20), 0);
            var session = Session(null, node); var prefixes = Prefixes(); var client = new Client();
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, client, new Preview(), () => prefixes))
            {
                controller.Start(new[] { 1 }, false);
                prefixes.Clear();
                yield return WaitFor(() => client.Callback != null);
                client.Callback(new[] { new PsdAiSuggestion("n1", "Confirm", "确认", false) });
                Assert.That(controller.Rows.Single().SuggestedName, Is.EqualTo("Action_Art_Confirm"));
                Assert.That(controller.ApplyNode(1), Is.True, controller.Error);
            }
        }

        [TestCase(null)]
        [TestCase("Toggle")]
        [TestCase("Ordinary")]
        [TestCase("button")]
        [TestCase("UnityEngine.UI.Button")]
        public void MissingOrUnknownTemporaryRoleRejectsWholePrefixRound(string role)
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v"; settings.UseComponentPrefixes = true;
            var client = new SuggestionClient(
                new PsdAiSuggestion("n1", "Confirm", "确认", false, "Button"),
                new PsdAiSuggestion("n2", "Cancel", "取消", false, role));
            try
            {
                using (var controller = new PsdAiNamingController(Session(), _ => null, settings, client, new Preview(), Prefixes))
                {
                    controller.Start(new[] { 1, 2 }, false);
                    Assert.That(controller.IsBusy, Is.False);
                    Assert.That(controller.Rows.All(row => !row.CanApply), Is.True);
                    Assert.That(controller.Error, Is.Not.Empty);
                    Assert.That(controller.ApplyNodes(new[] { 1, 2 }), Is.False);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [TestCase(null)]
        [TestCase((PsdAiConfidence)99)]
        public void MissingOrUnknownConfidenceRejectsWholePrefixRound(PsdAiConfidence? confidence)
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v"; settings.UseComponentPrefixes = true;
            var client = new SuggestionClient(
                new PsdAiSuggestion("n1", "Confirm", "确认", false, "Button"),
                new PsdAiSuggestion("n2", "Cancel", "取消", false, "Image", confidence));
            try
            {
                using (var controller = new PsdAiNamingController(Session(), _ => null, settings, client, new Preview(), Prefixes))
                {
                    controller.Start(new[] { 1, 2 }, false);
                    Assert.That(controller.Rows.All(row => !row.CanApply), Is.True);
                    Assert.That(controller.Error, Is.Not.Empty);
                    Assert.That(controller.ApplyNodes(new[] { 1, 2 }), Is.False);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [Test]
        public void MissingPrefixRuleRejectsRoundInsteadOfInventingDefaultPrefix()
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v"; settings.UseComponentPrefixes = true;
            var client = new SuggestionClient(new PsdAiSuggestion("n1", "Confirm", "确认", false, "Button"));
            try
            {
                using (var controller = new PsdAiNamingController(Session(), _ => null, settings, client, new Preview(),
                    () => new Dictionary<string, string> { ["Image"] = "Art" }))
                {
                    controller.Start(new[] { 1 }, false);
                    Assert.That(controller.Rows.Single().CanApply, Is.False);
                    Assert.That(controller.Error, Is.Not.Empty);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [UnityTest]
        public IEnumerator CancelledPrefixRequestCannotPublishIntoLaterOrdinaryRound()
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v"; settings.UseComponentPrefixes = true;
            var session = Session(); var client = new Client();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview(), Prefixes))
                {
                    controller.Start(new[] { 1 }, false);
                    yield return WaitFor(() => client.Callback != null);
                    var old = client.Callback;
                    controller.Cancel();
                    old(new[] { new PsdAiSuggestion("n1", "Confirm", "迟到前缀建议", false, "Button") });
                    Assert.That(controller.Rows.Single().CanApply, Is.False);
                    settings.UseComponentPrefixes = false;
                    client.Callback = null;
                    controller.Start(new[] { 2 }, false);
                    yield return WaitFor(() => client.Callback != null);
                    old(new[] { new PsdAiSuggestion("n1", "Confirm", "上一代回调", false, "Button") });
                    Assert.That(controller.IsBusy, Is.True);
                    client.Callback(new[] { new PsdAiSuggestion("n2", "Cancel", "当前普通命名", false) });
                    Assert.That(controller.Rows.Single().SuggestedName, Is.EqualTo("Cancel"));
                    Assert.That(controller.ApplyNode(2), Is.True, controller.Error);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Original1"));
                    Assert.That(session.GetNodeName(2), Is.EqualTo("Cancel"));
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [TestCase("")]
        [TestCase("组件前缀映射读取失败。")]
        public void MissingMapOrProviderFailureRejectsPrefixModeBeforePreviewOrRequest(string error)
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu; settings.Model = "glm-4.6v"; settings.UseComponentPrefixes = true;
            var client = new Client(); var preview = new IncrementalPreview();
            try
            {
                using (var controller = new PsdAiNamingController(Session(), _ => null, settings, client, preview,
                    () => new Dictionary<string, string>(), () => error))
                {
                    controller.Start(new[] { 1 }, false);
                    Assert.That(controller.IsBusy, Is.False);
                    Assert.That(controller.Error, Does.Contain(string.IsNullOrEmpty(error) ? "未配置有效组件命名前缀" : error));
                    Assert.That(client.Callback, Is.Null);
                    Assert.That(preview.Steps + preview.SynchronousCaptures, Is.Zero);
                    Assert.That(controller.Rows, Is.Empty);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [UnityTest]
        public IEnumerator OrdinaryProviderFailurePreservesUnknownPrefixAndFrozenWarningButStillNamesOtherNodes()
        {
            var node = new PsdNode(1, null, "Custom_Old", false, false, true, false, "", new PixelRect(0, 0, 20, 20), 0);
            var session = Session(null, node, Node(2)); var client = new Client();
            string error = "组件前缀映射读取失败。";
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, client, new Preview(),
                () => new Dictionary<string, string>(), () => error))
            {
                controller.Start(new[] { 1, 2 }, false);
                error = "";
                yield return WaitFor(() => client.Callback != null);
                client.Callback(new[]
                {
                    new PsdAiSuggestion("n1", "Confirm", "确认", false),
                    new PsdAiSuggestion("n2", "Cancel", "取消", false)
                });
                var protectedRow = controller.Rows.Single(row => row.LayerId == 1);
                Assert.That(protectedRow.SuggestedName, Is.EqualTo("Custom_Old"));
                Assert.That(protectedRow.NeedsReview, Is.True);
                Assert.That(protectedRow.Reason, Does.Contain("映射读取失败"));
                Assert.That(protectedRow.Reason, Does.Contain("已保留原名"));
                Assert.That(controller.ApplyNode(1), Is.False);
                Assert.That(controller.ApplyNode(2), Is.True, controller.Error);
                Assert.That(session.GetNodeName(1), Is.EqualTo("Custom_Old"));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Cancel"));
                Assert.That(controller.Rows.Single(), Is.SameAs(protectedRow));
            }
        }

        [Test]
        public void MissingPrefixProviderPreservesExistingUnderscoreNameButAllowsPlainSemanticNode()
        {
            var node = new PsdNode(1, null, "Btn_Old", false, false, true, false, "", new PixelRect(0, 0, 20, 20), 0);
            var session = Session(null, node, Node(2));
            var client = new SuggestionClient(
                new PsdAiSuggestion("n1", "Confirm", "确认", false),
                new PsdAiSuggestion("n2", "Cancel", "取消", false));
            using (var controller = new PsdAiNamingController(session, _ => null, _settings, client, new Preview(),
                () => new Dictionary<string, string>()))
            {
                controller.Start(new[] { 1, 2 }, false);
                var protectedRow = controller.Rows.Single(row => row.LayerId == 1);
                Assert.That(protectedRow.SuggestedName, Is.EqualTo("Btn_Old"));
                Assert.That(protectedRow.NeedsReview, Is.True);
                Assert.That(protectedRow.Reason, Does.Contain("规则不可用"));
                Assert.That(controller.ApplyNode(1), Is.False);
                Assert.That(controller.ApplyNode(2), Is.True, controller.Error);
                Assert.That(session.GetNodeName(1), Is.EqualTo("Btn_Old"));
                Assert.That(session.GetNodeName(2), Is.EqualTo("Cancel"));
            }
        }


    }
}
