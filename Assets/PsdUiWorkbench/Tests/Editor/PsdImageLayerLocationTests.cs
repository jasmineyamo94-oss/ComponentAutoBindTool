using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Presentation;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageLayerLocationTests
    {
        [UnityTest]
        public IEnumerator LocatingCollapsedImageLayersFramesTheCanvasWithoutChangingDocumentConfiguration()
        {
            string stateKey = "PsdUiWorkbench:" + Application.dataPath;
            string previousAsset = SessionState.GetString(stateKey + ":asset", "");
            var window = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
            int[] previousSelection = null;
            int? previousPrimary = null;
            bool previousRoot = false;
            try
            {
                window.ShowUtility();
                yield return null;
                window.OpenAsset("Assets/Psd/战斗-主菜单界面.psd");
                var session = window.Session;
                previousSelection = session.SelectedIds.ToArray();
                previousPrimary = session.SelectedId;
                previousRoot = window.DocumentRootSelected;
                var document = session.Document;
                var images = document.DrawNodes.Where(node => !node.IsGroup &&
                    node.SourceKind != PsdLayerKind.Text && node.ParentId.HasValue && node.Bounds.IsValid).Take(2).ToArray();
                Assert.That(images, Has.Length.EqualTo(2));
                var tree = window.rootVisualElement.Q<PsdLayerTree>("layers");
                var preview = window.rootVisualElement.Q<PsdPreview>();
                tree.CollapseAll();
                var visibility = session.CaptureVisibility();
                var export = session.CaptureExport();
                var names = session.CaptureNames();
                var reuse = session.CapturePrefabReuse();
                long version = session.ContextVersion;
                int[] ids = images.Select(node => node.Id).ToArray();
                Assert.That(window.LocateImageLayers(ids, ids[0]), Is.True);
                yield return null;
                yield return null;
                Assert.That(tree.selectedIds, Is.EquivalentTo(ids));
                Assert.That(session.SelectedIds, Is.EquivalentTo(ids));
                Assert.That(session.SelectedId, Is.EqualTo(ids[0]));
                Assert.That(tree.LocatedNodeIds, Is.EquivalentTo(ids));
                var bounds = PixelRect.Union(document.GetBounds(ids[0]), document.GetBounds(ids[1]));
                var canvas = preview.Children().First();
                var center = new Vector2(bounds.X + bounds.Width * 0.5f, bounds.Y + bounds.Height * 0.5f);
                var actual = preview.WorldToLocal(canvas.LocalToWorld(center));
                Assert.That(Vector2.Distance(actual, preview.contentRect.center), Is.LessThan(2f), "定位应聚焦画布，而不只是选择树节点");
                Assert.That(session.ContextVersion, Is.EqualTo(version));
                Assert.That(session.CaptureVisibility().HiddenLayerIds, Is.EqualTo(visibility.HiddenLayerIds));
                Assert.That(session.CaptureVisibility().DocumentVisible, Is.EqualTo(visibility.DocumentVisible));
                Assert.That(session.CaptureExport().ExcludedLayerIds, Is.EqualTo(export.ExcludedLayerIds));
                Assert.That(session.CaptureNames(), Is.EqualTo(names));
                Assert.That(session.CapturePrefabReuse(), Is.EqualTo(reuse));
                Assert.That(window.LocateImageLayers(new[] { ids[0], int.MaxValue }), Is.False);
                Assert.That(session.SelectedIds, Is.EquivalentTo(ids), "不存在的节点不能造成部分选择或跳到错误图层");
                Assert.That(window.LocateImageLayers(new[] { ids[1] }), Is.True);
                window.SelectLayers(new[] { ids[0] }, ids[0]);
                Assert.That(window.FocusSelected(), Is.True);
                yield return null;
                yield return null;
                var latestBounds = document.GetBounds(ids[0]);
                var latestCenter = new Vector2(latestBounds.X + latestBounds.Width * 0.5f,
                    latestBounds.Y + latestBounds.Height * 0.5f);
                var latestActual = preview.WorldToLocal(canvas.LocalToWorld(latestCenter));
                Assert.That(session.SelectedIds, Is.EqualTo(new[] { ids[0] }));
                Assert.That(Vector2.Distance(latestActual, preview.contentRect.center), Is.LessThan(2f),
                    "旧定位的延迟聚焦不能覆盖用户后续选择。");
            }
            finally
            {
                if (window != null)
                {
                    if (previousSelection != null)
                    {
                        if (previousRoot) window.SelectDocumentRoot();
                        else window.SelectLayers(previousSelection, previousPrimary);
                    }
                    window.Close();
                }
                SessionState.SetString(stateKey + ":asset", previousAsset);
            }
        }
    }
}
