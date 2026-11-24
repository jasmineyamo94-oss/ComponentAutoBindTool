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
    public sealed class PsdAiPrefabReuseTests
    {
        private sealed class Client : IPsdAiNamingClient
        {
            public readonly List<PsdAiNamingSnapshot> Requests = new List<PsdAiNamingSnapshot>();
            public IEnumerator Analyze(PsdAiNamingSnapshot snapshot, PsdAiRequestSettings settings,
                Action<IReadOnlyList<PsdAiSuggestion>> completed)
            {
                Requests.Add(snapshot);
                yield return null;
                completed(snapshot.NodeKeys.Select((key, index) =>
                    new PsdAiSuggestion(key, "Reviewed" + index, "测试建议", false)).ToArray());
            }
            public void Dispose() { }
        }
        private sealed class Preview : IPsdAiExportAwarePreviewProvider
        {
            public PsdExportState Export { get; private set; }
            public PsdAiPreviewResult Capture(PsdDocumentSnapshot document, IReadOnlyList<int> targets,
                PsdVisibilityState visibility, Func<string, Sprite> resolve)
                => new PsdAiPreviewResult(Array.Empty<PsdAiImage>(), targets);
            public IEnumerator CaptureIncrementally(PsdDocumentSnapshot document, IReadOnlyList<int> targets,
                PsdVisibilityState visibility, Func<string, Sprite> resolve, Action<PsdAiPreviewResult> completed)
                => CaptureIncrementally(document, targets, visibility, new PsdExportState(), resolve, completed);
            public IEnumerator CaptureIncrementally(PsdDocumentSnapshot document, IReadOnlyList<int> targets,
                PsdVisibilityState visibility, PsdExportState export, Func<string, Sprite> resolve,
                Action<PsdAiPreviewResult> completed)
            {
                Export = export;
                yield return null;
                completed(new PsdAiPreviewResult(Array.Empty<PsdAiImage>(), targets));
            }
        }
        [Serializable] private sealed class Context { public Node[] nodes; }
        [Serializable] private sealed class Node
        {
            public string nodeKey, prefabReuseRole, prefabReuseSourceKey;
        }
        private static PsdSession Session(int copyChildren = 1)
        {
            var nodes = new List<PsdNode>
            {
                new PsdNode(1, null, "SourceSlot", true, false, true, false, "", new PixelRect(), 0),
                new PsdNode(2, 1, "SourceIcon", false, true, true, false, "source", new PixelRect(0, 0, 20, 20), 1),
                new PsdNode(3, null, "CopySlot", true, false, true, false, "", new PixelRect(), 2)
            };
            for (int i = 0; i < copyChildren; i++)
                nodes.Add(new PsdNode(4 + i, 3, "Original" + i, false, true, true, false, "copy" + i,
                    new PixelRect(30, i, 20, 20), 3 + i));
            var session = new PsdSession();
            session.Refresh(new PsdDocumentSnapshot("reuse-ai", 200, 200, nodes));
            return session;
        }
        private static PsdAiNamingSettings Settings()
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu;
            settings.Model = "glm-4.6v";
            return settings;
        }
        [UnityTest]
        public IEnumerator WholeDocumentSkipsEntireReferenceSubtreeBeforeTargetLimitAndKeepsSource()
        {
            var session = Session(70);
            Assert.That(session.SetPrefabReuseSource(1, "SkillSlot", out string error), Is.True, error);
            Assert.That(session.SetPrefabReuseReferences(new[] { 3 }, 1, out error), Is.True, error);
            var settings = Settings();
            var client = new Client();
            var preview = new Preview();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, preview))
                {
                    controller.StartWholeDocument();
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(client.Requests, Has.Count.EqualTo(1), controller.Error);
                    Assert.That(client.Requests[0].NodeKeys, Is.EqualTo(new[] { "n1", "n2" }));
                    var context = JsonUtility.FromJson<Context>(client.Requests[0].ContextJson);
                    Assert.That(context.nodes.Select(node => node.nodeKey), Is.EqualTo(new[] { "n1", "n2" }));
                    Assert.That(context.nodes.Single(node => node.nodeKey == "n1").prefabReuseRole, Is.EqualTo("source"));
                    Assert.That(preview.Export.Allows(session.Document, 1), Is.True);
                    Assert.That(preview.Export.Allows(session.Document, 2), Is.True);
                    Assert.That(preview.Export.Allows(session.Document, 3), Is.False,
                        "AI 图片预览也必须按排除节点的规则屏蔽引用根。");
                    Assert.That(preview.Export.Allows(session.Document, 4), Is.False);
                    Assert.That(session.CaptureExport().ExcludedLayerIds, Is.Empty, "跳过分析不能伪造用户排除状态。");
                    Assert.That(session.CaptureNames().PinnedIds, Is.Empty, "跳过内部不能偷偷固定原名称。");
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }
        [UnityTest]
        public IEnumerator AddingReferenceInvalidatesOldResultsAndRemovingItRestoresOriginalAnalysisScope()
        {
            var session = Session();
            var settings = Settings();
            var client = new Client();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview()))
                {
                    controller.StartWholeDocument();
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(controller.Rows.Any(row => row.LayerId == 4), Is.True);
                    Assert.That(session.SetPrefabReuseSource(1, "SkillSlot", out string error), Is.True, error);
                    Assert.That(session.SetPrefabReuseReferences(new[] { 3 }, 1, out error), Is.True, error);
                    Assert.That(controller.IsStale, Is.True);
                    Assert.That(controller.Rows.Any(row => row.LayerId == 4), Is.False);
                    Assert.That(controller.Rows.Any(row => row.LayerId == 3), Is.False);
                    Assert.That(controller.ApplyNode(3), Is.False);
                    Assert.That(session.GetNodeName(3), Is.EqualTo("CopySlot"));
                    Assert.That(controller.ApplyNode(4), Is.False);
                    Assert.That(session.GetNodeName(4), Is.EqualTo("Original0"));
                    Assert.That(session.ClearPrefabReuse(new[] { 3 }, out error), Is.True, error);
                    controller.Start(new[] { 3 }, true);
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(client.Requests.Last().NodeKeys, Is.EqualTo(new[] { "n3", "n4" }));
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [UnityTest]
        public IEnumerator ExplicitReferenceSelectionMakesNoRequestButMixedSelectionStillAnalyzesSource()
        {
            var session = Session();
            Assert.That(session.SetPrefabReuseSource(1, "SkillSlot", out string error), Is.True, error);
            Assert.That(session.SetPrefabReuseReferences(new[] { 3 }, 1, out error), Is.True, error);
            var settings = Settings();
            var client = new Client();
            var preview = new Preview();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, preview))
                {
                    foreach (bool descendants in new[] { false, true })
                    {
                        controller.Start(new[] { 3 }, descendants);
                        for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                        Assert.That(client.Requests, Is.Empty, "单选引用根或分析引用子树都不应调用模型。");
                        Assert.That(controller.Rows, Is.Empty);
                        Assert.That(preview.Export, Is.Null, "无目标时也不应开始生成图片预览。");
                    }
                    controller.Start(new[] { 4 }, false);
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(client.Requests, Is.Empty, "直接选中引用内部节点同样跳过。");
                    controller.Start(new[] { 1, 3 }, true);
                    for (int i = 0; i < 100 && controller.IsBusy; i++) yield return null;
                    Assert.That(client.Requests, Has.Count.EqualTo(1), controller.Error);
                    Assert.That(client.Requests[0].NodeKeys, Is.EqualTo(new[] { "n1", "n2" }));
                    Assert.That(session.CaptureExport().ExcludedLayerIds, Is.Empty);
                    Assert.That(session.CapturePrefabReuse().References[3], Is.EqualTo(1));
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }
    }
}
