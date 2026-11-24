using System;
using System.Collections;
using System.Collections.Generic;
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
    public sealed class PsdAiVisualContextTests
    {
        [Serializable] private sealed class ContextData { public string[] targets; public NodeData[] nodes; }
        [Serializable] private sealed class AnnotationData { public string nodeKey, description; }
        [Serializable] private sealed class NodeData
        {
            public int layerId;
            public string visualComponentHint, nodeKey, parentKey, currentName, path, text, description;
            public bool textSupported, namePinned;
            public AnnotationData[] ancestorDescriptions;
        }
        private sealed class Client : IPsdAiNamingClient
        {
            public PsdAiNamingSnapshot Snapshot;
            public IEnumerator Analyze(PsdAiNamingSnapshot snapshot, PsdAiRequestSettings settings,
                Action<IReadOnlyList<PsdAiSuggestion>> completed)
            {
                Snapshot = snapshot;
                yield return null;
            }
            public void Dispose() { }
        }
        private sealed class Preview : IPsdAiPreviewProvider
        {
            public PsdAiPreviewResult Capture(PsdDocumentSnapshot document, IReadOnlyList<int> targets,
                PsdVisibilityState visibility, Func<string, Sprite> resolve)
                => new PsdAiPreviewResult(Array.Empty<PsdAiImage>(), Array.Empty<int>());
        }
        private static PsdNode Layer(int id, int? parent = null, bool group = false,
            bool imported = true, bool merged = false, PsdLayerKind kind = PsdLayerKind.NonText)
            => new PsdNode(id, parent, "Layer" + id, group, imported, true, merged,
                imported && (!group || merged) ? "sprite" + id : "", new PixelRect(0, 0, 20, 20), id, kind);
        private static PsdAiNamingSettings Settings()
        {
            var settings = ScriptableObject.CreateInstance<PsdAiNamingSettings>();
            settings.Provider = PsdAiProvider.Zhipu;
            settings.Model = "glm-4.6v";
            return settings;
        }
        private static IEnumerator Captured(Client client)
        {
            for (int i = 0; i < 100 && client.Snapshot == null; i++) yield return null;
            Assert.That(client.Snapshot, Is.Not.Null);
        }

        [UnityTest]
        public IEnumerator FixedNodesKeepNamesDescriptionsAndHierarchyAsReadonlyExportableContext()
        {
            var session = new PsdSession();
            session.Refresh(new PsdDocumentSnapshot("missing-pinned-context-source", 100, 100, new[]
            {
                Layer(1, group: true, imported: false, kind: PsdLayerKind.Group),
                Layer(2, 1, kind: PsdLayerKind.Text), Layer(3, 1), Layer(4), Layer(5)
            }));
            session.SetNodeNames(new Dictionary<int, string> { [1] = "Panel", [2] = "Caption" });
            session.SetNodeAnnotation(1, "父容器的业务背景");
            session.SetNodeAnnotation(2, "固定文字的业务背景");
            session.SetNodeAnnotation(5, "无关非目标背景");
            session.SetNodesNamePinned(new[] { 1, 2, 4 }, true);
            session.SetNodeExportable(4, false);
            var settings = Settings();
            var client = new Client();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview()))
                {
                    controller.Start(new[] { 1 }, true);
                    yield return Captured(client);
                    var context = JsonUtility.FromJson<ContextData>(client.Snapshot.ContextJson);
                    var nodes = context.nodes.ToDictionary(node => node.layerId);
                    Assert.That(context.targets, Is.EqualTo(new[] { "n3" }));
                    Assert.That(client.Snapshot.NodeKeys, Is.EqualTo(new[] { "n3" }));
                    Assert.That(nodes[1].namePinned && nodes[2].namePinned, Is.True);
                    Assert.That(nodes[3].namePinned, Is.False, "父节点固定不继承给子节点。");
                    Assert.That(nodes[1].currentName, Is.EqualTo("Panel"));
                    Assert.That(nodes[1].description, Is.EqualTo("父容器的业务背景"));
                    Assert.That(nodes[2].currentName, Is.EqualTo("Caption"));
                    Assert.That(nodes[2].parentKey, Is.EqualTo("n1"));
                    Assert.That(nodes[2].path, Is.EqualTo("Panel/Caption"));
                    Assert.That(nodes[2].description, Is.EqualTo("固定文字的业务背景"));
                    Assert.That(nodes[2].ancestorDescriptions.Single().description, Is.EqualTo("父容器的业务背景"));
                    Assert.That(nodes[3].ancestorDescriptions.Single().nodeKey, Is.EqualTo("n1"));
                    Assert.That(nodes[5].description, Is.Empty, "非目标且未固定节点的描述仍按原有最小上下文规则处理。");
                    Assert.That(nodes.ContainsKey(4), Is.False, "固定不绕过导出排除。");
                    Assert.That(controller.Rows.Select(row => row.LayerId), Is.EqualTo(new[] { 3 }));
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [UnityTest]
        public IEnumerator VisualHintsSeparateContainersImagesUnknownTextAndNonExportedLayers()
        {
            var session = new PsdSession();
            session.Refresh(new PsdDocumentSnapshot("missing-context-source", 100, 100, new[]
            {
                Layer(1, group: true, imported: false, kind: PsdLayerKind.Group),
                Layer(2, 1), Layer(3, 1, kind: PsdLayerKind.Text),
                Layer(4, 1, group: true, merged: true, kind: PsdLayerKind.Group),
                Layer(5, 4), Layer(6, imported: false),
                Layer(7, group: true, imported: false, kind: PsdLayerKind.Group), Layer(8, 1)
            }));
            session.SetNodeExportable(8, false);
            var settings = Settings(); var client = new Client();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview()))
                {
                    controller.Start(new[] { 1, 2, 3, 4, 5, 6, 7 }, false);
                    yield return Captured(client);
                    var nodes = JsonUtility.FromJson<ContextData>(client.Snapshot.ContextJson).nodes.ToDictionary(n => n.layerId);
                    Assert.That(nodes[1].visualComponentHint, Is.EqualTo("Container"));
                    Assert.That(nodes[2].visualComponentHint, Is.EqualTo("Image"));
                    Assert.That(nodes[3].visualComponentHint, Is.EqualTo("UnknownText"));
                    Assert.That(nodes[4].visualComponentHint, Is.EqualTo("Image"), "合并分组实际导出一张图，不是空容器。");
                    foreach (int id in new[] { 5, 6, 7 })
                        Assert.That(nodes[id].visualComponentHint, Is.EqualTo("NotExported"));
                    Assert.That(nodes.ContainsKey(8), Is.False);
                    Assert.That(session.CaptureNames().Overrides, Is.Empty);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }

        [UnityTest]
        public IEnumerator RealPsdSupportedAmmoTextIsHintedAsTmpWithoutPersistingNames()
        {
            string guid = AssetDatabase.AssetPathToGUID("Assets/Psd/战斗-主菜单界面.psd");
            var source = new UnityPsdDocumentSource().Load(guid);
            Assert.That(source.Document, Is.Not.Null, source.Diagnostic);
            var text = source.Document.DrawNodes.Single(n => n.Name == "1/10" && n.SourceKind == PsdLayerKind.Text);
            var image = source.Document.DrawNodes.First(n => n.SourceKind == PsdLayerKind.NonText);
            var session = new PsdSession(); session.Refresh(source.Document);
            session.SetNodesNamePinned(new[] { text.Id }, true);
            var settings = Settings(); var client = new Client();
            try
            {
                using (var controller = new PsdAiNamingController(session, _ => null, settings, client, new Preview()))
                {
                    controller.Start(new[] { text.Id, image.Id }, false);
                    yield return Captured(client);
                    var nodes = JsonUtility.FromJson<ContextData>(client.Snapshot.ContextJson).nodes.ToDictionary(n => n.layerId);
                    Assert.That(nodes[text.Id].textSupported, Is.True);
                    Assert.That(client.Snapshot.NodeKeys, Is.EqualTo(new[] { "n" + image.Id }));
                    Assert.That(nodes[text.Id].namePinned, Is.True);
                    Assert.That(nodes[text.Id].text, Is.EqualTo("1/10"), "固定文字仍作为只读业务上下文提供。");
                    Assert.That(nodes[text.Id].visualComponentHint, Is.EqualTo("TmpText"));
                    Assert.That(nodes[image.Id].visualComponentHint, Is.EqualTo("Image"));
                    Assert.That(client.Snapshot.ContextJson, Does.Not.Contain("confirmedUsage"));
                    Assert.That(session.CaptureNames().Overrides, Is.Empty);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(settings); }
        }
    }
}
