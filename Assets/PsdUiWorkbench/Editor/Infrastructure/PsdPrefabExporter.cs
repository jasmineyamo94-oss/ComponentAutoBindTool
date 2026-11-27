using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PsdUiWorkbench.Infrastructure
{
    public sealed class PsdPrefabExportResult
    {
        public string AssetPath { get; }
        public int NodeCount { get; }
        public int ImageCount { get; }
        public string Diagnostic { get; }
        public PsdPrefabArtifact Artifact { get; }
        internal IReadOnlyList<int> ContentContainerIndices { get; }
        internal PsdPrefabExportResult(string path, PsdPrefabPlan plan, GameObject root, string reuseDiagnostic,
            Transform content = null)
        {
            AssetPath = path;
            NodeCount = root.GetComponentsInChildren<Transform>(true).Length - 2;
            ImageCount = root.GetComponentsInChildren<UnityEngine.UI.Image>(true).Length;
            Artifact = PsdPrefabArtifactFactory.Create(path);
            ContentContainerIndices = content == null ? null : PsdPrefabExporter.GetContainerIndices(root.transform, content);
            Diagnostic = string.Join("\n", plan.Skipped.Select(n => $"跳过 {n.Name}（ID {n.Id}）：{n.Reason}")
                .Concat(string.IsNullOrEmpty(reuseDiagnostic) ? Array.Empty<string>() : new[] { reuseDiagnostic }));
        }
    }

    public static class PsdPrefabExporter
    {
        public static PsdPrefabExportResult Export(PsdPrefabPlan plan, string assetPath, Func<string, Sprite> resolveSprite)
            => ExportVisual(plan, assetPath, resolveSprite);

        public static PsdPrefabExportResult Export(PsdPrefabPlan plan, string assetPath, Func<string, Sprite> resolveSprite,
            PsdImageExportOptions imageOptions, Func<bool> isCurrent = null, Func<string, float, bool> cancel = null)
        {
            if (imageOptions == null || !imageOptions.UsePng)
                return ExportVisual(plan, assetPath, resolveSprite);
            using var images = PsdImageExportSession.PrepareForPrefab(plan, resolveSprite, imageOptions,
                isCurrent: isCurrent, cancel: cancel);
            return ExportVisual(plan, assetPath, resolveSprite, imageAssets: images.Assets,
                beforeComplete: images.Complete, imageDiagnostic: images.Summary, solidFills: images.SolidFills);
        }

        internal static PsdPrefabExportResult ExportVisual(PsdPrefabPlan plan, string assetPath, Func<string, Sprite> resolveSprite,
            bool assembleReuse = true, IReadOnlyDictionary<int, PsdImageAsset> imageAssets = null,
            Action beforeComplete = null, string imageDiagnostic = null, bool stretchContent = false,
            IReadOnlyDictionary<int, PsdSolidColorFill> solidFills = null)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (resolveSprite == null) throw new ArgumentNullException(nameof(resolveSprite));
            string projectRoot = Path.GetFullPath("Assets");
            string full = string.IsNullOrWhiteSpace(assetPath) ? "" : Path.GetFullPath(assetPath);
            if (string.IsNullOrWhiteSpace(assetPath) || !assetPath.StartsWith("Assets/", StringComparison.Ordinal) || !full.StartsWith(projectRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(Path.GetExtension(assetPath), ".prefab", StringComparison.OrdinalIgnoreCase) || assetPath.Contains('\\'))
                throw new ArgumentException("请选择 Assets 目录内的 .prefab 路径。", nameof(assetPath));
            var sprites = new Dictionary<int, Sprite>();
            foreach (var node in plan.Nodes.Where(n => n.RequiresSprite))
            {
                if (solidFills != null && solidFills.ContainsKey(node.Id)) continue;
                var sprite = imageAssets != null && imageAssets.TryGetValue(node.Id, out var resource)
                    ? resource.Sprite : resolveSprite(node.SpriteId);
                if (sprite == null || !EditorUtility.IsPersistent(sprite))
                    throw new InvalidOperationException($"无法解析持久化 Sprite：{node.Name}（ID {node.Id}）。");
                sprites.Add(node.Id, sprite);
            }
            string directory = Path.GetDirectoryName(assetPath).Replace('\\', '/');
            EnsureFolder(directory);
            string output = SelectOutputPath(plan, assetPath);
            var scene = EditorSceneManager.NewPreviewScene();
            GameObject root = null;
            bool saved = false;
            using var reuse = new PsdPrefabReuseAssembler();
            try
            {
                root = new GameObject(plan.RootName, typeof(RectTransform));
                root.SetActive(false);
                SceneManager.MoveGameObjectToScene(root, scene);
                var canvas = root.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.pixelPerfect = false;
                var scaler = root.AddComponent<UnityEngine.UI.CanvasScaler>();
                scaler.uiScaleMode = UnityEngine.UI.CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(plan.Width, plan.Height);
                scaler.screenMatchMode = UnityEngine.UI.CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
                scaler.matchWidthOrHeight = 0.5f;
                scaler.referencePixelsPerUnit = 100;
                root.AddComponent<UnityEngine.UI.GraphicRaycaster>();
                var rootRect = (RectTransform)root.transform;
                rootRect.localScale = Vector3.one;
                rootRect.localRotation = Quaternion.identity;
                rootRect.anchorMin = rootRect.anchorMax = rootRect.pivot = new Vector2(0.5f, 0.5f);
                rootRect.sizeDelta = new Vector2(plan.Width, plan.Height);
                rootRect.anchoredPosition = Vector2.zero;
                var layerRoot = CreateContentRoot(rootRect, plan, stretchContent);
                var transforms = new Dictionary<int, RectTransform>();
                foreach (var node in plan.Nodes)
                {
                    Transform parent = node.ParentId.HasValue ? transforms[node.ParentId.Value] : layerRoot;
                    PsdSolidColorFill fill = default;
                    bool solid = solidFills != null && solidFills.TryGetValue(node.Id, out fill);
                    var bounds = solid ? fill.Bounds : node.Bounds;
                    float x = node.LocalX + (bounds.X - node.Bounds.X) + (bounds.Width - node.Bounds.Width) / 2;
                    float y = node.LocalY - (bounds.Y - node.Bounds.Y) - (bounds.Height - node.Bounds.Height) / 2;
                    var rect = NewRect(node.Name, parent, bounds.Width, bounds.Height, x, y);
                    rect.SetSiblingIndex(node.SiblingIndex);
                    transforms.Add(node.Id, rect);
                    if (node.IsImage)
                    {
                        var image = rect.gameObject.AddComponent<UnityEngine.UI.Image>();
                        image.sprite = solid || node.IsImagePlaceholder ? null : sprites[node.Id];
                        image.type = !solid && imageAssets != null && imageAssets.TryGetValue(node.Id, out var resource) &&
                            resource.IsSliced ? UnityEngine.UI.Image.Type.Sliced : UnityEngine.UI.Image.Type.Simple;
                        image.color = solid ? (Color)fill.Color : Color.white;
                        image.preserveAspect = false;
                        image.useSpriteMesh = false;
                        image.raycastTarget = false;
                        if (node.IsImagePlaceholder) image.enabled = false;
                    }
                    rect.gameObject.SetActive(node.ActiveSelf);
                }
                layerRoot.gameObject.SetActive(plan.ContentActive);
                if (assembleReuse)
                {
                    PsdScrollListTemplate.Assemble(plan, transforms);
                    reuse.Assemble(plan, output, transforms);
                }
                var prefab = PrefabUtility.SaveAsPrefabAsset(root, output, out bool success);
                if (!success || prefab == null) throw new IOException("Prefab 保存失败：" + output);
                prefab.SetActive(true);
                PrefabUtility.SavePrefabAsset(prefab, out bool activated);
                if (!activated) throw new IOException("Prefab 根节点激活状态保存失败：" + output);
                var result = new PsdPrefabExportResult(output, plan, root, string.Join("\n",
                    new[] { reuse.Diagnostic, imageDiagnostic }.Where(value => !string.IsNullOrEmpty(value))), layerRoot);
                beforeComplete?.Invoke();
                saved = true;
                reuse.Complete();
                return result;
            }
            finally
            {
                if (root != null) UnityEngine.Object.DestroyImmediate(root);
                EditorSceneManager.ClosePreviewScene(scene);
                if (!saved && (File.Exists(output) || File.Exists(output + ".meta"))) AssetDatabase.DeleteAsset(output);
            }
        }
        internal static string SelectOutputPath(PsdPrefabPlan plan, string assetPath)
        {
            string output = AssetDatabase.GenerateUniqueAssetPath(assetPath);
            bool hasParts = plan.Nodes.Any(n => plan.PrefabReuse.Sources.ContainsKey(n.Id));
            int suffix = 0;
            while (true)
            {
                string parts = Path.ChangeExtension(output, null) + " Parts";
                bool mainOccupied = File.Exists(output) || Directory.Exists(output) || File.Exists(output + ".meta");
                bool partsOccupied = hasParts && (Directory.Exists(parts) || File.Exists(parts) || File.Exists(parts + ".meta") ||
                    AssetDatabase.LoadMainAssetAtPath(parts) != null);
                if (!mainOccupied && !partsOccupied) return output;
                output = AssetDatabase.GenerateUniqueAssetPath(Path.ChangeExtension(assetPath, null) + " " + (++suffix) + ".prefab");
            }
        }
        internal static RectTransform CreateContentRoot(RectTransform shell, PsdPrefabPlan plan, bool fullStretch)
        {
            var content = NewRect(PsdCanvasContentProjection.ContentName, shell, plan.Width, plan.Height, 0, 0);
            if (fullStretch)
            {
                content.anchorMin = Vector2.zero;
                content.anchorMax = Vector2.one;
                content.offsetMin = Vector2.zero;
                content.offsetMax = Vector2.zero;
            }
            content.gameObject.SetActive(plan.ContentActive);
            return content;
        }

        internal static IReadOnlyList<int> GetContainerIndices(Transform root, Transform container)
        {
            if (root == null || container == null || (container != root && !container.IsChildOf(root)))
                throw new InvalidOperationException("内容容器不属于当前 Prefab。");
            var path = new Stack<int>();
            for (Transform cursor = container; cursor != root; cursor = cursor.parent) path.Push(cursor.GetSiblingIndex());
            return Array.AsReadOnly(path.ToArray());
        }

        internal static Transform ResolveContainer(Transform root, IReadOnlyList<int> indices)
        {
            if (root == null || indices == null) throw new InvalidOperationException("缺少内容容器路径。");
            Transform container = root;
            foreach (int index in indices)
            {
                if (index < 0 || index >= container.childCount)
                    throw new InvalidOperationException("内容容器路径与当前 Prefab 不一致。");
                container = container.GetChild(index);
            }
            return container;
        }

        private static RectTransform NewRect(string name, Transform parent, float width, float height, float x, float y)
        {
            var go = new GameObject(name, typeof(RectTransform));
            var rect = (RectTransform)go.transform;
            rect.SetParent(parent, false);
            rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
            rect.sizeDelta = new Vector2(width, height);
            rect.anchoredPosition = new Vector2(x, y);
            rect.localScale = Vector3.one;
            rect.localRotation = Quaternion.identity;
            return rect;
        }
        private static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return;
            string parent = Path.GetDirectoryName(path).Replace('\\', '/');
            EnsureFolder(parent);
            if (string.IsNullOrEmpty(AssetDatabase.CreateFolder(parent, Path.GetFileName(path)))) throw new IOException("无法创建导出目录：" + path);
        }
    }
}
