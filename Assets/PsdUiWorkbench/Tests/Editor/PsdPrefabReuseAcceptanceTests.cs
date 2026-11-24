using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdPrefabReuseAcceptanceTests
    {
        [Test]
        public void MarkedSlotsBecomeLinkedPrefabInstancesWithSourceContentAndIndependentPlacement()
        {
            string folder = "Assets/PsdUiWorkbench/Tests/ReuseAcceptance_" + Guid.NewGuid().ToString("N");
            AssetDatabase.CreateFolder("Assets/PsdUiWorkbench/Tests", Path.GetFileName(folder));
            GameObject loaded = null;
            try
            {
                var texture = new Texture2D(32, 32);
                AssetDatabase.CreateAsset(texture, folder + "/Sprites.asset");
                var sourceSprite = Sprite.Create(texture, new Rect(0, 0, 16, 16), Vector2.one * 0.5f);
                sourceSprite.name = "SourceIcon";
                var originalSprite = Sprite.Create(texture, new Rect(16, 0, 16, 16), Vector2.one * 0.5f);
                originalSprite.name = "ReplacedIcon";
                AssetDatabase.AddObjectToAsset(sourceSprite, texture);
                AssetDatabase.AddObjectToAsset(originalSprite, texture);
                AssetDatabase.SaveAssetIfDirty(texture);
                var document = new PsdDocumentSnapshot("reuse-acceptance", 200, 100, new[]
                {
                    new PsdNode(10, null, "ActiveSkillSlot", true, false, true, false, "", new PixelRect(), 0),
                    new PsdNode(11, 10, "SourceIcon", false, true, true, false, "source", new PixelRect(10, 10, 20, 20), 1),
                    new PsdNode(20, null, "SecondSlot", true, false, true, false, "", new PixelRect(), 2),
                    new PsdNode(21, 20, "OriginalIcon", false, true, true, false, "original", new PixelRect(120, 10, 20, 20), 3)
                });
                var session = new PsdSession();
                session.Refresh(document);
                session.SetNodeVisible(20, false);
                Assert.That(session.SetPrefabReuseSource(10, "ActiveSkillSlot", out string error), Is.True, error);
                Assert.That(session.SetPrefabReuseReferences(new[] { 20 }, 10, out error), Is.True, error);
                var plan = PsdPrefabPlanner.Build(document, session.CaptureVisibility(),
                    session.CaptureExport(), session.CaptureNames(), session.CapturePrefabReuse());
                var result = PsdPrefabExporter.Export(plan, folder + "/Window.prefab",
                    id => id == "source" ? sourceSprite : originalSprite);
                loaded = PrefabUtility.LoadPrefabContents(result.AssetPath);
                var source = loaded.transform.Find("Content").GetChild(1);
                var reference = loaded.transform.Find("Content").GetChild(0);
                Assert.That(source, Is.Not.Null);
                Assert.That(reference, Is.Not.Null);
                Assert.That(reference.name, Is.EqualTo("ActiveSkillSlot"),
                    "引用实例直接沿用源预制体名称，不保留原引用节点名称。");
                string sourcePath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(source.gameObject);
                string referencePath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(reference.gameObject);
                Assert.That(sourcePath, Is.Not.Empty, "源位置也必须是嵌套实例，不能保留普通层级。");
                Assert.That(referencePath, Is.EqualTo(sourcePath));
                Assert.That(sourcePath, Is.Not.EqualTo(result.AssetPath));
                Assert.That(Directory.GetFiles(folder, "*.prefab", SearchOption.AllDirectories), Has.Length.EqualTo(2));
                Assert.That(source.GetComponentsInChildren<UnityEngine.UI.Image>(true).Single().sprite, Is.EqualTo(sourceSprite));
                Assert.That(reference.GetComponentsInChildren<UnityEngine.UI.Image>(true).Single().sprite, Is.EqualTo(sourceSprite));
                Assert.That(reference.Find("OriginalIcon"), Is.Null, "引用原子树不能与实例内容重复输出。");
                Assert.That(((RectTransform)source).anchoredPosition, Is.EqualTo(new Vector2(-80, 30)));
                Assert.That(((RectTransform)reference).anchoredPosition, Is.EqualTo(new Vector2(30, 30)));
                Assert.That(source.gameObject.activeSelf, Is.True);
                Assert.That(reference.gameObject.activeSelf, Is.False);
                Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(sourcePath).GetComponent<Canvas>(), Is.Null,
                    "复用子预制体不应带整窗Canvas。");
                Assert.That(session.GetNodeName(21), Is.EqualTo("OriginalIcon"), "导出替换不能破坏原PSD节点数据。");
            }
            finally
            {
                if (loaded != null) PrefabUtility.UnloadPrefabContents(loaded);
                AssetDatabase.DeleteAsset(folder);
            }
        }
    }
}
