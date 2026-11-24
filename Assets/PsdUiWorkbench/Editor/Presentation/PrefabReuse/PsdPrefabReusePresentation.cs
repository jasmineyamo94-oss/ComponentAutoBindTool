using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;

namespace PsdUiWorkbench.Presentation
{
    internal static class PsdPrefabReusePresentation
    {
        internal const string PreviewHint = "当前PSD原图；导出时按源替换，引用根沿用源预制体名称，内部原设置不作为覆写";

        internal static string Path(PsdSession session, int id)
        {
            var segments = new Stack<string>();
            var visited = new HashSet<int>();
            var node = session.Document?.Find(id);
            while (node != null && visited.Add(node.Id))
            {
                segments.Push(session.GetNodeName(node.Id));
                node = node.ParentId.HasValue ? session.Document.Find(node.ParentId.Value) : null;
            }
            return segments.Count == 0 ? "失效节点 ID：" + id :
                session.GetDocumentRootName() + "/" + string.Join("/", segments);
        }

        internal static bool Contains(PsdDocumentSnapshot document, int root, int id)
        {
            var node = document.Find(id);
            var visited = new HashSet<int>();
            while (node != null && visited.Add(node.Id))
            {
                if (node.Id == root) return true;
                node = node.ParentId.HasValue ? document.Find(node.ParentId.Value) : null;
            }
            return false;
        }

        internal static string UnavailableReason(PsdSession session, IEnumerable<int> ids, bool source)
        {
            if (session?.Document == null) return "当前没有 PSD 文档。";
            var selected = ids.Distinct().ToArray();
            if (selected.Length == 0) return "请先选择分组。";
            var state = session.CapturePrefabReuse();
            var export = session.CaptureExport();
            foreach (int id in selected)
            {
                var node = session.Document.Find(id);
                if (node == null || !node.IsGroup) return "仅支持真实分组，不能设置普通图层或文档根。";
                if (node.Flatten) return "Flatten 分组不能参与复用，请先在 Importer 中取消合并。";
                for (var parent = node.ParentId; parent.HasValue; parent = session.Document.Find(parent.Value)?.ParentId)
                    if (session.Document.Find(parent.Value)?.Flatten == true)
                        return "位于 Flatten 分组内部，不能独立参与复用。";
                if (!export.Allows(session.Document, id)) return "所选分组已设为不导出，或被上级排除。";
                if (source && !session.Document.DrawNodes.Any(child =>
                    Contains(session.Document, id, child.Id) && export.Allows(session.Document, child.Id)))
                    return "分组没有可用的独立导出内容，请先检查 Importer。";
                if (!source)
                {
                    var bounds = session.Document.GetBounds(id);
                    if (!bounds.IsValid) bounds = node.Bounds;
                    if (!bounds.IsValid) return "引用分组没有有效的原始矩形，无法确定导出位置。";
                }
                if (source && state.References.ContainsKey(id)) return "此分组已是引用，请先解除引用再设为源。";
                if (!source && state.Sources.ContainsKey(id)) return "复用源不能同时成为引用，请先取消复用源。";
                foreach (int root in state.Sources.Keys.Concat(state.References.Keys).Where(root => root != id))
                    if (Contains(session.Document, root, id) || Contains(session.Document, id, root))
                        return "复用根不能重叠或嵌套，请先解除相关关系。";
            }
            if (selected.Any(id => selected.Any(other => id != other && Contains(session.Document, id, other))))
                return "所选分组互相嵌套，无法批量设为引用。";
            return null;
        }

        internal static PsdPrefabReuseSource[] AvailableSources(PsdSession session, int[] ids)
        {
            if (UnavailableReason(session, ids, false) != null) return Array.Empty<PsdPrefabReuseSource>();
            var state = session.CapturePrefabReuse();
            return state.Sources.Values.OrderBy(source => source.Key).Where(source =>
            {
                var references = state.References.ToDictionary(pair => pair.Key, pair => pair.Value);
                foreach (int id in ids) references[id] = source.NodeId;
                try
                {
                    PsdPrefabReuseRules.Validate(session.Document, session.CaptureExport(),
                        new PsdPrefabReuseState(state.Sources.Values, references, state.NextKey));
                    return true;
                }
                catch (InvalidOperationException) { return false; }
            }).ToArray();
        }
    }
}
