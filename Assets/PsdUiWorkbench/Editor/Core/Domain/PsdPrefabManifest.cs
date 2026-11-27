using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace PsdUiWorkbench.Core
{
    public sealed class PsdPrefabManifestEntry
    {
        public int LayerId { get; }
        public string SemanticName { get; }
        public PsdNodeUsage Usage { get; }
        public IReadOnlyList<int> ContainerIndices { get; }
        public IReadOnlyList<int> ComponentIndices { get; }
        public PsdPrefabManifestEntry(int layerId, string semanticName, PsdNodeUsage usage,
            IEnumerable<int> containerIndices, IEnumerable<int> componentIndices = null)
        {
            LayerId = layerId; SemanticName = semanticName; Usage = usage;
            ContainerIndices = Array.AsReadOnly(containerIndices.ToArray());
            ComponentIndices = componentIndices == null ? null : Array.AsReadOnly(componentIndices.ToArray());
        }
    }

    public sealed class PsdPrefabManifest
    {
        public string SnapshotHash { get; }
        public IReadOnlyList<PsdPrefabManifestEntry> Entries { get; }
        public IReadOnlyList<int> ContentContainerIndices { get; }
        public PsdPrefabManifest(PsdPrefabPlan plan, IEnumerable<PsdPrefabManifestEntry> entries,
            IEnumerable<int> contentContainerIndices = null)
            : this(HashPlan(plan), entries, contentContainerIndices) { }

        public PsdPrefabManifest(string snapshotHash, IEnumerable<PsdPrefabManifestEntry> entries,
            IEnumerable<int> contentContainerIndices = null)
        {
            if (string.IsNullOrWhiteSpace(snapshotHash)) throw new ArgumentException("导出快照哈希不能为空。", nameof(snapshotHash));
            SnapshotHash = snapshotHash;
            Entries = Array.AsReadOnly((entries ?? throw new ArgumentNullException(nameof(entries))).ToArray());
            // 旧清单没有内容作用域；不能把缺失路径误解为 Prefab 根节点。
            ContentContainerIndices = contentContainerIndices == null ? null : Array.AsReadOnly(contentContainerIndices.ToArray());
        }
        public static string HashPlan(PsdPrefabPlan plan)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            // 长度前缀防止名称中的分隔符导致快照碰撞。
            var text = new StringBuilder();
            void Add(object value) { string s = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? ""; text.Append(s.Length).Append(':').Append(s); }
            Add(plan.AssetGuid); Add(plan.RootName); Add(plan.Width); Add(plan.Height); Add(plan.ContentActive);
            foreach (var n in plan.Nodes)
            {
                Add(n.Id); Add(n.ParentId); Add(n.Name); Add(n.SpriteId); Add(n.SiblingIndex); Add(n.ActiveSelf);
                Add(n.Bounds.X); Add(n.Bounds.Y); Add(n.Bounds.Width); Add(n.Bounds.Height);
            }
            foreach (var n in plan.Nodes.Where(node => node.IsImagePlaceholder))
            {
                Add("image-placeholder");
                Add(n.Id);
            }
            foreach (var n in plan.Nodes.Where(node => node.IsScrollList))
            {
                Add("scroll-list");
                Add(n.Id);
            }
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString()))).Replace("-", "");
        }
    }

    public sealed class PsdPrefabArtifact
    {
        public string AssetPath { get; }
        public PsdPrefabManifest Manifest { get; }
        public string FileHash { get; }
        public PsdPrefabArtifact(string assetPath, PsdPrefabManifest manifest, string fileHash)
        {
            AssetPath = assetPath ?? throw new ArgumentNullException(nameof(assetPath));
            // 旧调用方仍可携带清单，新导出只提供标准视觉 Prefab 与文件哈希。
            Manifest = manifest;
            FileHash = fileHash ?? throw new ArgumentNullException(nameof(fileHash));
        }
    }
}
