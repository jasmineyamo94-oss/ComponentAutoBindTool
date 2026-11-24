using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.AiNaming;
using PsdUiWorkbench.Core;
using UnityEngine;
using UnityEngine.TestTools;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdAiNamePinningTests
    {
        [Serializable]
        private sealed class Context
        {
            public Node[] nodes;
        }

        [Serializable]
        private sealed class Node
        {
            public string nodeKey;
            public string currentName;
            public bool namePinned;
        }

        private sealed class Repository : IPsdNodeNameRepository
        {
            private PsdNodeNameState _state = new PsdNodeNameState();
            public PsdNodeNameState Load(string guid) => _state;
            public void Save(string guid, PsdNodeNameState state) => _state = state;
        }

        private sealed class Client : IPsdAiNamingClient
        {
            public readonly List<PsdAiNamingSnapshot> Requests = new List<PsdAiNamingSnapshot>();
            public IEnumerator Analyze(PsdAiNamingSnapshot snapshot, PsdAiRequestSettings settings,
                Action<IReadOnlyList<PsdAiSuggestion>> completed)
            {
                Requests.Add(snapshot);
                yield return null;
                completed(snapshot.NodeKeys.Select((key, index) =>
                    new PsdAiSuggestion(key, "Confirmed" + index, "测试建议", false)).ToArray());
            }
            public void Dispose() { }
        }

        private sealed class Preview : IPsdAiPreviewProvider
        {
            public PsdAiPreviewResult Capture(PsdDocumentSnapshot document, IReadOnlyList<int> targets,
                PsdVisibilityState visibility, Func<string, Sprite> resolve)
                => new PsdAiPreviewResult(Array.Empty<PsdAiImage>(), targets);
        }

        [UnityTest]
        public IEnumerator AppliedNamesAreSkippedByLaterWholeDocumentAnalysisAfterSessionReopens()
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu;
            settings.Model = "glm-4.6v";
            var repository = new Repository();
            var document = new PsdDocumentSnapshot("pin-default-test", 100, 100, new[]
            {
                new PsdNode(1, null, "First", false, true, true, false, "first", new PixelRect(0, 0, 20, 20), 0),
                new PsdNode(2, null, "Second", false, true, true, false, "second", new PixelRect(30, 0, 20, 20), 1)
            });
            var client = new Client();
            try
            {
                var session = new PsdSession(nameRepository: repository);
                session.Refresh(document);
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview()))
                {
                    controller.Start(new[] { 1 }, false);
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(controller.ApplyNode(1), Is.True, controller.Error);
                    Assert.That(session.GetNodeName(1), Is.EqualTo("Confirmed0"));
                }
                var reopened = new PsdSession(nameRepository: repository);
                reopened.Refresh(document);
                using (var controller = new PsdAiNamingController(reopened, _ => null, settings, client, new Preview()))
                {
                    controller.StartWholeDocument();
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(client.Requests, Has.Count.EqualTo(2));
                    Assert.That(client.Requests[1].NodeKeys, Is.EqualTo(new[] { "n2" }),
                        "已确认的第一个节点应固定；整图分析只发送尚未确认的命名目标。");
                    var context = JsonUtility.FromJson<Context>(client.Requests[1].ContextJson);
                    var pinnedContext = context.nodes.Single(node => node.nodeKey == "n1");
                    Assert.That(pinnedContext.namePinned, Is.True, "固定节点仍以只读上下文提供给模型。");
                    Assert.That(pinnedContext.currentName, Is.EqualTo("Confirmed0"));
                    Assert.That(reopened.GetNodeName(1), Is.EqualTo("Confirmed0"));
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [UnityTest]
        public IEnumerator ExcludedSubtreesAndLeavesAreAbsentFromNamingTargetsAndModelContext()
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu;
            settings.Model = "glm-4.6v";
            var session = new PsdSession();
            session.Refresh(new PsdDocumentSnapshot("pin-export-ai", 100, 100, new[]
            {
                new PsdNode(1, null, "ExcludedGroup", true, false, true, false, "", new PixelRect(), 0),
                new PsdNode(2, 1, "ExcludedChild", false, true, true, false, "child", new PixelRect(0, 0, 20, 20), 1),
                new PsdNode(3, null, "Eligible", false, true, true, false, "eligible", new PixelRect(30, 0, 20, 20), 2),
                new PsdNode(4, null, "ExcludedLeaf", false, true, true, false, "excluded", new PixelRect(60, 0, 20, 20), 3)
            }));
            session.SetNodesNamePinned(new[] { 2 }, true);
            session.SetNodeExportable(1, false);
            session.SetNodeExportable(4, false);
            var client = new Client();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview()))
                {
                    controller.Start(new[] { 1 }, true);
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(client.Requests, Is.Empty, "整棵排除子树不应启动模型请求。");
                    controller.StartWholeDocument();
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(client.Requests, Has.Count.EqualTo(1));
                    Assert.That(client.Requests[0].NodeKeys, Is.EqualTo(new[] { "n3" }));
                    var context = JsonUtility.FromJson<Context>(client.Requests[0].ContextJson);
                    Assert.That(context.nodes.Any(node =>
                        node.nodeKey == "n1" || node.nodeKey == "n2" || node.nodeKey == "n4"), Is.False,
                        "自身或祖先排除的节点也不应进入模型文字及层级上下文。");
                    Assert.That(controller.ApplyNode(3), Is.True, controller.Error);
                    Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 2, 3 }));
                    Assert.That(session.IsNodeNamePinned(2), Is.False,
                        "历史固定记录在父组不导出时仍不生效。");
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }
    }
}
