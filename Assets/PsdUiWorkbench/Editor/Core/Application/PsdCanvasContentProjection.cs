using System;
using System.Collections.Generic;
using System.Linq;

namespace PsdUiWorkbench.Core
{
    /// <summary>将已核实的工作台容器投影为画布边界；不按名称推断身份。</summary>
    public static class PsdCanvasContentProjection
    {
        public const string ContentName = "Content";

        public static IEnumerable<PsdNode> DisplayRoots(PsdDocumentSnapshot document, int? canvasAliasId)
        {
            var children = document.Nodes.ToLookup(node => node.ParentId);
            foreach (var node in children[null])
            {
                if (node.Id != canvasAliasId)
                {
                    yield return node;
                    continue;
                }
                foreach (var child in children[node.Id]) yield return child;
            }
        }

        public static PsdPrefabPlan ForExport(PsdPrefabPlan plan, int? canvasAliasId)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (!canvasAliasId.HasValue) return plan;
            var alias = plan.Nodes.SingleOrDefault(node => node.Id == canvasAliasId);
            if (alias == null) return plan;
            if (alias.Id >= 0 || alias.ParentId.HasValue || alias.IsImage || alias.IsScrollList ||
                plan.PrefabReuse.Sources.ContainsKey(alias.Id) || plan.PrefabReuse.References.ContainsKey(alias.Id))
                throw new InvalidOperationException("内容容器不再是独立的画布分组，不能合并导出。");
            if (!alias.ActiveSelf && plan.ContentActive && plan.Nodes.Any(node => node.Id != alias.Id && !node.ParentId.HasValue))
                throw new InvalidOperationException("内容容器与画布其他分支的显隐不同，请先核对显隐再导出。");

            var canvas = new PixelRect(0, 0, plan.Width, plan.Height);
            var original = plan.Nodes.ToDictionary(node => node.Id);
            var layers = new List<PsdNode>();
            var nodes = new List<PsdPrefabNode>();
            int rootIndex = 0;
            foreach (var old in plan.Nodes)
            {
                if (old.Id == alias.Id) continue;
                int? parent = old.ParentId == alias.Id ? null : old.ParentId;
                var layer = new PsdNode(old.Id, parent, old.Name, !old.IsImage, true, old.ActiveSelf,
                    false, old.SpriteId, old.Bounds, layers.Count);
                layers.Add(layer);
                nodes.Add(parent.HasValue ? old : new PsdPrefabNode(layer, old.Bounds, canvas, rootIndex++, old.IsImage, old.ActiveSelf,
                    imagePlaceholder: old.IsImagePlaceholder, scrollList: old.IsScrollList));
            }
            var document = new PsdDocumentSnapshot(plan.AssetGuid, plan.Width, plan.Height, layers);
            return new PsdPrefabPlan(document, plan.ContentActive && alias.ActiveSelf, nodes, plan.Skipped.ToList(),
                new PsdNodeNameState(rootNameOverride: plan.RootName), prefabReuse: plan.PrefabReuse);
        }
    }
}
