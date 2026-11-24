using System;
using System.Collections.Generic;
using System.Linq;

namespace PsdUiWorkbench.Core
{
    public static class PsdPrefabReuseRules
    {
        public static bool IsValidPrefabName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 100 || !IsLetter(name[0]) && name[0] != '_') return false;
            foreach (char c in name)
                if (!IsLetter(c) && (c < '0' || c > '9') && c != '_') return false;
            string upper = name.ToUpperInvariant();
            if (upper == "CON" || upper == "PRN" || upper == "AUX" || upper == "NUL") return false;
            return !(upper.Length == 4 && (upper.StartsWith("COM", StringComparison.Ordinal) || upper.StartsWith("LPT", StringComparison.Ordinal)) && upper[3] >= '1' && upper[3] <= '9');
        }

        private static bool IsLetter(char c) => c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z';

        // 无文档的配置边界也能拒绝损坏数据，但不删除重导入后暂时失效的节点记录。
        public static void ValidateState(PsdPrefabReuseState state)
        {
            if (state == null) throw new InvalidOperationException("预制体复用配置不能为空。");
            if (state.NextKey <= 0) throw new InvalidOperationException("复用标识分配器无效。");
            var keys = new HashSet<int>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in state.Sources.Values)
            {
                if (source.Key <= 0 || source.Key >= state.NextKey || !keys.Add(source.Key))
                    throw new InvalidOperationException("复用源标识无效、重复或超过分配范围。");
                if (!IsValidPrefabName(source.PrefabName) || !names.Add(source.PrefabName))
                    throw new InvalidOperationException("预制体名称须为安全英文标识符，不能使用 Windows 保留名，且忽略大小写后不能重复。");
                if (state.References.ContainsKey(source.NodeId))
                    throw new InvalidOperationException("复用源不能同时是引用根，首版不支持引用链。");
            }
            foreach (var pair in state.References)
            {
                if (pair.Key == pair.Value) throw new InvalidOperationException("节点不能引用自身。");
                if (!state.Sources.ContainsKey(pair.Value)) throw new InvalidOperationException("引用必须指向同一配置中的复用源，不能形成引用链或循环。");
            }
        }

        public static void Validate(PsdDocumentSnapshot document, PsdExportState exportState, PsdPrefabReuseState state)
        {
            if (state == null) return;
            ValidateState(state);
            if (state.Sources.Count == 0 && state.References.Count == 0) return;
            if (document == null) throw new InvalidOperationException("尚未打开 PSD 文档，无法验证复用关系。");
            exportState = exportState ?? new PsdExportState();
            var roots = new HashSet<int>(state.Sources.Keys.Concat(state.References.Keys));
            foreach (int id in roots)
            {
                var node = document.Find(id);
                for (var parent = node?.ParentId; parent.HasValue; parent = document.Find(parent.Value)?.ParentId)
                    if (roots.Contains(parent.Value)) throw new InvalidOperationException("复用源与引用根不能重叠或嵌套，请先解除已有关系。");
            }
            var requiredSources = new HashSet<int>();
            foreach (var pair in state.References)
            {
                if (!exportState.Allows(document, pair.Key)) continue;
                RequireReferenceRoot(document, exportState, pair.Key);
                requiredSources.Add(pair.Value);
            }
            foreach (var source in state.Sources.Values)
                if (HasUsableContent(document, exportState, source.NodeId)) requiredSources.Add(source.NodeId);
            foreach (int id in requiredSources) RequireUsableRoot(document, exportState, id);
        }

        internal static void RequireUsableRoot(PsdDocumentSnapshot document, PsdExportState exportState, int id)
        {
            RequireGroup(document, id);
            if (!exportState.Allows(document, id)) throw new InvalidOperationException("复用源或引用根已被排除导出，请先恢复导出。");
            if (!HasUsableContent(document, exportState, id))
                throw new InvalidOperationException("复用分组没有可用的导出内容，不能创建或使用预制体复用关系。");
        }

        internal static void RequireReferenceRoot(PsdDocumentSnapshot document, PsdExportState exportState, int id)
        {
            RequireGroup(document, id);
            if (!exportState.Allows(document, id)) throw new InvalidOperationException("引用根已被排除导出，请先恢复导出。");
            // 原后代的导出选择不参与替换；定位使用未剪裁的 PSD 原始边界。
            if (!document.GetBounds(id).IsValid && !document.Find(id).Bounds.IsValid)
                throw new InvalidOperationException("引用分组没有可用的原始矩形，无法确定替换位置。");
        }

        private static bool HasUsableContent(PsdDocumentSnapshot document, PsdExportState exportState, int id)
            => exportState.Allows(document, id) && document.DrawNodes.Any(node =>
                exportState.Allows(document, node.Id) && IsWithin(document, node.Id, id));

        private static void RequireGroup(PsdDocumentSnapshot document, int id)
        {
            var node = document?.Find(id);
            if (node == null) throw new InvalidOperationException("复用源或引用根已不存在，请清理失效关系。");
            if (!node.IsGroup || node.Flatten) throw new InvalidOperationException("预制体复用仅支持真实且未合并的 PSD 分组。");
            for (var parent = node.ParentId; parent.HasValue; parent = document.Find(parent.Value)?.ParentId)
                if (document.Find(parent.Value).Flatten)
                    throw new InvalidOperationException("合并分组内部不能设为复用源或引用根。");
        }

        internal static bool IsWithin(PsdDocumentSnapshot document, int id, int ancestor)
        {
            for (var node = document?.Find(id); node != null; node = node.ParentId.HasValue ? document.Find(node.ParentId.Value) : null)
                if (node.Id == ancestor) return true;
            return false;
        }
    }
}
