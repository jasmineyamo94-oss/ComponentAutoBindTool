using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    // 仅拥有本次新建的 Parts 目录；主 Prefab、材质和字库仍由各自导出层负责回滚。
    internal sealed class PsdPrefabReuseAssembler : IDisposable
    {
        private string _folder;
        private bool _complete;
        public string Diagnostic { get; private set; } = "";

        public void Assemble(GameObject root, PsdPrefabPlan plan, string output)
        {
            if (plan.PrefabReuse.Sources.Count == 0) return;
            var transforms = Map(root, plan);
            var sources = plan.PrefabReuse.Sources.Values.Where(s => transforms.ContainsKey(s.NodeId)).OrderBy(s => s.Key).ToArray();
            foreach (var source in sources)
            {
                var original = transforms[source.NodeId];
                if (!original.GetComponentsInChildren<UnityEngine.UI.Image>(true).Any(image => image.sprite != null) &&
                    original.GetComponentsInChildren<TMPro.TextMeshProUGUI>(true).Length == 0)
                    throw new InvalidOperationException($"复用源没有实际可导出的图像或文本（ID {source.NodeId}），已停止导出。");
            }
            if (sources.Length == 0) return;
            string requested = Path.ChangeExtension(output, null) + " Parts";
            if (Directory.Exists(requested) || File.Exists(requested) || File.Exists(requested + ".meta"))
                throw new IOException("复用子预制体目录已被占用，已停止导出。");
            string parent = Path.GetDirectoryName(requested).Replace('\\', '/');
            string guid = AssetDatabase.CreateFolder(parent, Path.GetFileName(requested));
            if (string.IsNullOrEmpty(guid)) throw new IOException("无法创建复用子预制体目录。");
            _folder = AssetDatabase.GUIDToAssetPath(guid);
            if (!string.Equals(_folder, requested, StringComparison.Ordinal))
                throw new IOException("复用子预制体目录发生冲突，已停止导出。");
            var diagnostics = new List<string>();
            foreach (var source in sources)
            {
                var original = transforms[source.NodeId];
                GameObject isolated = null;
                GameObject asset;
                string path = _folder + "/" + source.PrefabName + ".prefab";
                if (File.Exists(path) || File.Exists(path + ".meta") || AssetDatabase.LoadMainAssetAtPath(path) != null)
                    throw new IOException("复用子预制体路径已存在，已停止导出。");
                try
                {
                    // 始终留在导出的隔离场景，不能让临时克隆污染用户当前场景。
                    isolated = UnityEngine.Object.Instantiate(original.gameObject, original.parent, false);
                    isolated.SetActive(false);
                    isolated.name = source.PrefabName;
                    var rect = (RectTransform)isolated.transform;
                    rect.SetParent(null, false);
                    rect.anchorMin = rect.anchorMax = rect.pivot = new Vector2(0.5f, 0.5f);
                    rect.anchoredPosition3D = Vector3.zero;
                    rect.localScale = Vector3.one;
                    rect.localRotation = Quaternion.identity;
                    isolated.SetActive(true);
                    asset = PrefabUtility.SaveAsPrefabAsset(isolated, path, out bool saved);
                    if (!saved || asset == null) throw new IOException("复用子预制体保存失败：" + path);
                }
                finally
                {
                    if (isolated != null) UnityEngine.Object.DestroyImmediate(isolated);
                }
                var slots = new[] { source.NodeId }.Concat(plan.PrefabReuse.References
                    .Where(p => p.Value == source.NodeId && transforms.ContainsKey(p.Key)).Select(p => p.Key)).ToArray();
                foreach (int id in slots)
                {
                    var slot = transforms[id];
                    var sourceSize = ((RectTransform)asset.transform).sizeDelta;
                    if ((slot.sizeDelta - sourceSize).sqrMagnitude > 0.000001f)
                        diagnostics.Add($"复用尺寸不一致（ID {id}，源 ID {source.NodeId}）：位置取引用，尺寸取源 {sourceSize.x} × {sourceSize.y}，不拉伸。");
                    int sibling = slot.GetSiblingIndex();
                    var instance = (GameObject)PrefabUtility.InstantiatePrefab(asset, slot.parent);
                    if (instance == null) throw new IOException("复用子预制体实例化失败。");
                    var rect = (RectTransform)instance.transform;
                    rect.anchorMin = slot.anchorMin;
                    rect.anchorMax = slot.anchorMax;
                    rect.pivot = slot.pivot;
                    rect.anchoredPosition3D = slot.anchoredPosition3D;
                    rect.localScale = Vector3.one;
                    rect.localRotation = Quaternion.identity;
                    instance.name = id == source.NodeId ? slot.name : asset.name;
                    instance.SetActive(slot.gameObject.activeSelf);
                    UnityEngine.Object.DestroyImmediate(slot.gameObject);
                    rect.SetSiblingIndex(sibling);
                    transforms[id] = rect;
                    PrefabUtility.RecordPrefabInstancePropertyModifications(rect);
                    PrefabUtility.RecordPrefabInstancePropertyModifications(instance);
                }
            }
            Diagnostic = string.Join("\n", diagnostics);
        }

        public void Complete() => _complete = true;

        public void Dispose()
        {
            if (!_complete && _folder != null) AssetDatabase.DeleteAsset(_folder);
        }

        internal static int InstanceCount(PsdPrefabPlan plan, int id)
        {
            var nodes = plan.Nodes.ToDictionary(n => n.Id);
            for (int? current = id; current.HasValue && nodes.TryGetValue(current.Value, out var node); current = node.ParentId)
                if (plan.PrefabReuse.Sources.ContainsKey(current.Value))
                    return 1 + plan.PrefabReuse.References.Count(p => p.Value == current.Value && nodes.ContainsKey(p.Key));
            return 1;
        }

        private static Dictionary<int, RectTransform> Map(GameObject root, PsdPrefabPlan plan)
        {
            var transforms = new Dictionary<int, RectTransform>();
            var content = root.transform.GetChild(0);
            foreach (var node in plan.Nodes)
            {
                Transform parent = node.ParentId.HasValue ? transforms[node.ParentId.Value] : content;
                transforms.Add(node.Id, (RectTransform)parent.GetChild(node.SiblingIndex));
            }
            return transforms;
        }
    }
}
