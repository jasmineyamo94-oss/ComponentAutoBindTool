using System;
using System.Collections.Generic;
using System.Linq;

namespace PsdUiWorkbench.Core
{
    /// <summary>Prefab 序列均为从底到顶；null 表示尚未配对的右树节点。</summary>
    public sealed class PsdWorkbenchStructureOperation
    {
        public long TargetFileId { get; }
        public string Name { get; }
        public int? ParentId { get; }
        public int? ExistingGroupId { get; }
        public bool RootTarget { get; }
        public IReadOnlyList<int?> ChildLayers { get; }
        public IReadOnlyList<int?> PrecedingSiblings { get; }
        public IReadOnlyList<int?> FollowingSiblings { get; }
        public IReadOnlyList<int> Members { get; }
        public int? PreserveGroupId { get; }
        public bool ParentOnly { get; }
        internal bool RequireEquivalentLayout { get; }

        public PsdWorkbenchStructureOperation(long targetFileId, string name, int? parentId,
            int? existingGroupId, bool rootTarget, IReadOnlyList<int?> childLayers,
            IReadOnlyList<int?> precedingSiblings, IReadOnlyList<int> members, int? preserveGroupId,
            bool parentOnly = false, IReadOnlyList<int?> followingSiblings = null)
            : this(targetFileId, name, parentId, existingGroupId, rootTarget, childLayers, precedingSiblings,
                members, preserveGroupId, parentOnly, followingSiblings, false)
        {
        }

        internal PsdWorkbenchStructureOperation(long targetFileId, string name, int? parentId,
            int? existingGroupId, bool rootTarget, IReadOnlyList<int?> childLayers,
            IReadOnlyList<int?> precedingSiblings, IReadOnlyList<int> members, int? preserveGroupId,
            bool parentOnly, IReadOnlyList<int?> followingSiblings, bool requireEquivalentLayout)
        {
            TargetFileId = targetFileId;
            Name = name;
            ParentId = parentId;
            ExistingGroupId = existingGroupId;
            RootTarget = rootTarget;
            ChildLayers = Array.AsReadOnly((childLayers ?? throw new ArgumentNullException(nameof(childLayers))).ToArray());
            PrecedingSiblings = Array.AsReadOnly((precedingSiblings ?? throw new ArgumentNullException(nameof(precedingSiblings))).ToArray());
            FollowingSiblings = followingSiblings == null ? null : Array.AsReadOnly(followingSiblings.ToArray());
            Members = Array.AsReadOnly((members ?? throw new ArgumentNullException(nameof(members))).ToArray());
            PreserveGroupId = preserveGroupId;
            ParentOnly = parentOnly;
            RequireEquivalentLayout = requireEquivalentLayout;
        }
    }

    /// <summary>始终从传入基线重放；不保存、不访问 Unity，也不修改输入对象。</summary>
    public static class PsdWorkbenchStructureBatch
    {
        public static PsdWorkbenchStructurePreview Preview(PsdDocumentSnapshot raw,
            PsdWorkbenchStructureState state, string prefabGuid, string hierarchyStamp,
            IReadOnlyList<PsdWorkbenchStructureOperation> operations)
            => Preview(raw, state, prefabGuid, hierarchyStamp, operations, null);

        internal static PsdWorkbenchStructurePreview Preview(PsdDocumentSnapshot raw,
            PsdWorkbenchStructureState state, string prefabGuid, string hierarchyStamp,
            IReadOnlyList<PsdWorkbenchStructureOperation> operations, Func<PsdWorkbenchStructureReceipt, bool> canCarryReceipt)
        {
            if (operations == null) throw new ArgumentNullException(nameof(operations));
            if (operations.Count == 0) throw Invalid("结构批次不能为空。");
            string guid = (prefabGuid ?? "").Trim().ToLowerInvariant();
            var baseline = PsdWorkbenchStructurePlanner.Project(raw, state);
            Validate(baseline, state, guid, operations);
            // Prefab 兄弟位置证据优先，文件 ID 提供稳定消歧；不使用用户点击次序。
            var ordered = operations.OrderBy(op => ParentPath(baseline, op.ParentId), StringComparer.Ordinal)
                .ThenBy(op => op.PrecedingSiblings.Count).ThenBy(op => op.TargetFileId)
                .ThenBy(op => op.ExistingGroupId).ToArray();
            var completed = new List<(PsdWorkbenchStructureOperation Operation, int? Target)>();
            var current = baseline;
            var next = state;
            foreach (var op in ordered)
            {
                var accepted = new HashSet<int>(op.Members);
                if (op.PreserveGroupId.HasValue) accepted.Add(op.PreserveGroupId.Value);
                bool intoExisting = op.RootTarget || op.ExistingGroupId.HasValue;
                int? anchorParent = intoExisting ? op.ExistingGroupId : op.ParentId;
                var preceding = intoExisting
                    ? op.ChildLayers.Take(FirstMember(op)).ToArray()
                    : op.PrecedingSiblings.ToArray();
                var siblings = Children(current, anchorParent).Where(id => !accepted.Contains(id)).ToList();
                var anchors = new HashSet<int>(preceding.Where(id => id.HasValue && !accepted.Contains(id.Value))
                    .Select(id => id.Value));
                if (!intoExisting)
                    foreach (var previous in completed)
                        if (!previous.Operation.RootTarget && !previous.Operation.ExistingGroupId.HasValue &&
                            previous.Operation.ParentId == anchorParent && previous.Target.HasValue &&
                            previous.Operation.PrecedingSiblings.Count < op.PrecedingSiblings.Count)
                            anchors.Add(previous.Target.Value);
                // 重新读取当前有效树中的 anchor 位置，不能沿用上一轮预览的数值 insertion。
                int insertion = 0;
                for (int i = 0; i < siblings.Count; i++)
                    if (anchors.Contains(siblings[i])) insertion = i + 1;
                if (op.ParentOnly && (op.FollowingSiblings != null || preceding.Any(id => !id.HasValue)))
                {
                    // 没有进入导出计划的图层不在 Prefab 锚中。优先保留原连续区间，同时核对实际可见的前后锚。
                    var original = Children(current, anchorParent);
                    int first = original.FindIndex(accepted.Contains);
                    if (first < 0 || insertion > first || !original.Skip(first).Take(accepted.Count).SequenceEqual(op.Members) ||
                        (op.FollowingSiblings != null && op.FollowingSiblings.Where(id => id.HasValue).Select(id => siblings.IndexOf(id.Value))
                            .Any(position => position >= 0 && position < first)))
                        throw Invalid("无法在不改变相对顺序的情况下放置此容器，请审核结构。");
                    insertion = first;
                }
                if (op.RequireEquivalentLayout && !intoExisting)
                {
                    // 右树没有不导出的兄弟。保留源侧成员块的起点，避免把容器插到这些兄弟前面。
                    int first = Children(current, anchorParent).FindIndex(accepted.Contains);
                    if (first < 0 || insertion > first || (op.FollowingSiblings ?? Array.Empty<int?>())
                        .Where(id => id.HasValue).Select(id => siblings.IndexOf(id.Value))
                        .Any(index => index >= 0 && index < first))
                        throw Invalid("全拉伸容器在两侧的同级位置不相容，不能保留画布绘制顺序。");
                    insertion = first;
                }
                var preview = PsdWorkbenchStructurePlanner.Adopt(raw, next, guid,
                    op.RootTarget ? 0 : op.TargetFileId, op.Name, op.ParentId, op.ExistingGroupId,
                    op.Members, op.PreserveGroupId, insertion);
                if (op.ParentOnly)
                {
                    if (!current.DrawNodes.Select(n => n.Id).SequenceEqual(preview.Document.DrawNodes.Select(n => n.Id)))
                        throw Invalid("快捷接收不能改变画布绘制顺序，请使用高级结构接收。");
                    var selected = new HashSet<int>(op.Members);
                    if (!current.Nodes.Reverse().Where(n => selected.Contains(n.Id)).Select(n => n.Id).SequenceEqual(op.Members))
                        throw Invalid("快捷接收不能重排原有成员的相对顺序。");
                }
                if (op.RequireEquivalentLayout &&
                    !current.DrawNodes.Select(n => n.Id).SequenceEqual(preview.Document.DrawNodes.Select(n => n.Id)))
                    throw Invalid("采纳全拉伸容器会改变绘制顺序，不能仅接收分组关系。");
                next = preview.State;
                current = preview.Document;
                completed.Add((op, Target(next, guid, op)));
            }

            var parents = new HashSet<int>();
            var orders = new HashSet<int>();
            foreach (var item in completed)
            {
                var op = item.Operation;
                parents.UnionWith(op.Members);
                if (item.Target.HasValue) parents.Add(item.Target.Value);
                if (op.PreserveGroupId.HasValue) parents.Add(op.PreserveGroupId.Value);
                var expected = CollapsePreserved(baseline, op);
                var actual = Children(current, item.Target);
                bool matches = op.ChildLayers.All(id => id.HasValue) && actual.SequenceEqual(expected);
                if (matches)
                {
                    orders.UnionWith(op.Members.Where(id => !op.PreserveGroupId.HasValue ||
                        baseline.Find(id)?.ParentId != op.PreserveGroupId));
                    if (op.PreserveGroupId.HasValue) orders.Add(op.PreserveGroupId.Value);
                }
                // Preserve 是明确保留组内结构的决定，不把其子项冒充为已经搬到普通容器。
                if (op.PreserveGroupId.HasValue)
                    orders.UnionWith(op.Members.Where(id => baseline.Find(id)?.ParentId == op.PreserveGroupId));
                if (item.Target.HasValue && !op.ExistingGroupId.HasValue && !op.RootTarget &&
                    PlacementMatches(current, completed, item)) orders.Add(item.Target.Value);
            }
            // 旧记录只有基线和最终形状均仍有效才保留；不借本批次重签未覆盖的 Order。
            foreach (var receipt in next.Receipts.Where(receipt => string.Equals(receipt.PrefabGuid, guid, StringComparison.OrdinalIgnoreCase) &&
                receipt.HierarchyStamp == hierarchyStamp && receipt.LayerIds != null &&
                (canCarryReceipt == null || canCarryReceipt(receipt)) &&
                receipt.WorkbenchStamp == PsdWorkbenchStructurePlanner.CaptureAcceptedShape(baseline, receipt.LayerIds) &&
                receipt.WorkbenchStamp == PsdWorkbenchStructurePlanner.CaptureAcceptedShape(current, receipt.LayerIds)))
            {
                parents.UnionWith(receipt.ScopedFields ? receipt.ParentLayerIds : receipt.LayerIds);
                orders.UnionWith(receipt.ScopedFields ? receipt.OrderLayerIds : receipt.LayerIds);
            }
            next.Receipts.RemoveAll(receipt => string.Equals(receipt.PrefabGuid, guid, StringComparison.OrdinalIgnoreCase));
            int[] ids = parents.Union(orders).OrderBy(id => id).ToArray();
            next.Receipts.Add(new PsdWorkbenchStructureReceipt
            {
                PrefabGuid = guid, HierarchyStamp = hierarchyStamp ?? "", ScopedFields = true,
                ParentLayerIds = parents.OrderBy(id => id).ToArray(),
                OrderLayerIds = orders.OrderBy(id => id).ToArray(), LayerIds = ids,
                WorkbenchStamp = PsdWorkbenchStructurePlanner.CaptureAcceptedShape(current, ids)
            });
            return new PsdWorkbenchStructurePreview(next, current,
                !baseline.DrawNodes.Select(n => n.Id).SequenceEqual(current.DrawNodes.Select(n => n.Id)));
        }

        internal static void EnsureEquivalentExportLayout(PsdPrefabPlan before, PsdPrefabPlan after)
        {
            // 允许换父级后局部坐标重算；校验的是设计画布坐标和合成后的显隐。
            (int, PixelRect, double, double, bool)[] DrawSignature(PsdPrefabPlan plan)
            {
                var frames = new Dictionary<int, (double X, double Y, bool Visible)>();
                var signature = new List<(int, PixelRect, double, double, bool)>();
                foreach (var node in plan.Nodes)
                {
                    var parent = node.ParentId.HasValue ? frames[node.ParentId.Value] : (0d, 0d, plan.ContentActive);
                    var frame = (X: parent.Item1 + node.LocalX, Y: parent.Item2 + node.LocalY, Visible: parent.Item3 && node.ActiveSelf);
                    frames.Add(node.Id, frame);
                    if (node.IsImage || plan.PrefabReuse.References.ContainsKey(node.Id))
                        signature.Add((node.Id, node.Bounds, frame.X, frame.Y, frame.Visible));
                }
                return signature.ToArray();
            }
            if (!DrawSignature(before).SequenceEqual(DrawSignature(after)))
                throw Invalid("采纳全拉伸容器会改变可导出内容、画布位置、显隐或绘制顺序；未接受结构。");
        }

        private static void Validate(PsdDocumentSnapshot document, PsdWorkbenchStructureState state,
            string guid, IReadOnlyList<PsdWorkbenchStructureOperation> operations)
        {
            var targets = new HashSet<string>(StringComparer.Ordinal);
            var targetFiles = new HashSet<long>();
            var occupied = new HashSet<int>();
            foreach (var op in operations)
            {
                if (op == null) throw Invalid("结构批次包含空操作。");
                string key = op.RootTarget ? "root" : op.ExistingGroupId.HasValue ? "id:" + op.ExistingGroupId : "file:" + op.TargetFileId;
                if (!targets.Add(key) || (!op.RootTarget && !targetFiles.Add(op.TargetFileId)))
                    throw Invalid("同一批次不能重复接收同一目标。");
                if (op.RootTarget && (op.ExistingGroupId.HasValue || op.ParentId.HasValue))
                    throw Invalid("文档根目标不能指定父级或既有分组。");
                if (op.ExistingGroupId.HasValue && document.Find(op.ExistingGroupId.Value)?.ParentId != op.ParentId)
                    throw Invalid("目标分组自身换了父级，请先接收该移动。");
                if (!op.RootTarget && !op.ExistingGroupId.HasValue && op.TargetFileId == 0)
                    throw Invalid("普通容器必须有有效的 Prefab FileId。");
                if (op.Members.Count == 0 || op.Members.Distinct().Count() != op.Members.Count)
                    throw Invalid("接收成员为空或包含重复节点。");
                var mapped = op.ChildLayers.Where(id => id.HasValue).Select(id => id.Value).ToArray();
                if (mapped.Distinct().Count() != mapped.Length || op.Members.Any(id => !mapped.Contains(id)) ||
                    !mapped.Where(id => op.Members.Contains(id)).SequenceEqual(op.Members))
                    throw Invalid("成员必须遵循右树中已配对直接子项的顺序。");
                if (op.RequireEquivalentLayout && (op.RootTarget || op.ParentId.HasValue ||
                    op.ChildLayers.Any(id => !id.HasValue) || !mapped.SequenceEqual(op.Members)))
                    throw Invalid("全拉伸容器只接收根下具有完整稳定配对的成员，不能部分采纳。");
                if (op.ParentOnly && (op.RootTarget || op.ExistingGroupId.HasValue || op.PreserveGroupId.HasValue ||
                    op.ChildLayers.Any(id => !id.HasValue) || !mapped.SequenceEqual(op.Members)))
                    throw Invalid("快捷接收仅支持完整挂入新普通容器，不支持高级重排或保留组合。");
                var roots = new HashSet<int>(op.Members);
                int? target = Target(state, guid, op);
                if (target.HasValue) roots.Add(target.Value);
                if (op.PreserveGroupId.HasValue) roots.Add(op.PreserveGroupId.Value);
                var affected = new HashSet<int>();
                foreach (int id in roots)
                {
                    if (document.Find(id) == null) throw Invalid("结构批次包含未知图层。");
                    foreach (var node in document.Nodes)
                        if (node.Id == id || IsAncestor(document, id, node.Id)) affected.Add(node.Id);
                }
                if (affected.Overlaps(occupied)) throw Invalid("批次目标与移动子树存在重复、父子或成员重叠。");
                occupied.UnionWith(affected);
            }
            if (operations.Any(op => op.ParentId.HasValue && occupied.Contains(op.ParentId.Value)))
                throw Invalid("本批次移动了另一项的目标上级，请分开审核或先处理上级。");
        }

        private static int FirstMember(PsdWorkbenchStructureOperation op)
        {
            for (int i = 0; i < op.ChildLayers.Count; i++)
                if (op.ChildLayers[i].HasValue && op.Members.Contains(op.ChildLayers[i].Value)) return i;
            throw Invalid("右树缺少所选成员。");
        }

        private static List<int> CollapsePreserved(PsdDocumentSnapshot baseline, PsdWorkbenchStructureOperation op)
        {
            var result = new List<int>();
            foreach (int? mapped in op.ChildLayers)
            {
                if (!mapped.HasValue) continue;
                int id = mapped.Value;
                if (op.PreserveGroupId.HasValue && op.Members.Contains(id) && baseline.Find(id)?.ParentId == op.PreserveGroupId)
                    id = op.PreserveGroupId.Value;
                if (!result.Contains(id)) result.Add(id);
            }
            return result;
        }

        private static bool PlacementMatches(PsdDocumentSnapshot document,
            List<(PsdWorkbenchStructureOperation Operation, int? Target)> completed,
            (PsdWorkbenchStructureOperation Operation, int? Target) item)
        {
            var siblings = Children(document, item.Operation.ParentId);
            int index = siblings.IndexOf(item.Target.Value);
            var precedingIds = item.Operation.PrecedingSiblings.Where(id => id.HasValue).Select(id => id.Value).ToArray();
            if (precedingIds.Any(id => document.Find(id) == null || document.Find(id).ParentId != item.Operation.ParentId))
                return false;
            var known = new HashSet<int>(precedingIds);
            if (!siblings.Take(index).Where(known.Contains).SequenceEqual(precedingIds)) return false;
            int unresolved = item.Operation.PrecedingSiblings.Count(id => !id.HasValue);
            int resolved = completed.Count(other => other.Target.HasValue && other.Target != item.Target &&
                !other.Operation.RootTarget && !other.Operation.ExistingGroupId.HasValue &&
                other.Operation.ParentId == item.Operation.ParentId &&
                other.Operation.PrecedingSiblings.Count < item.Operation.PrecedingSiblings.Count &&
                !known.Contains(other.Target.Value));
            if (!item.Operation.ParentOnly && unresolved > resolved) return false;
            return completed.Where(other => other.Target.HasValue && other.Target != item.Target &&
                    other.Operation.ParentId == item.Operation.ParentId && !other.Operation.ExistingGroupId.HasValue && !other.Operation.RootTarget)
                .All(other => (other.Operation.PrecedingSiblings.Count < item.Operation.PrecedingSiblings.Count) ==
                              (siblings.IndexOf(other.Target.Value) < index));
        }

        private static List<int> Children(PsdDocumentSnapshot document, int? parent) =>
            document.Nodes.Reverse().Where(n => n.ParentId == parent).Select(n => n.Id).ToList();

        private static int? Target(PsdWorkbenchStructureState state, string guid, PsdWorkbenchStructureOperation op) =>
            op.RootTarget ? null : op.ExistingGroupId ?? state?.Groups?.FirstOrDefault(group =>
                string.Equals(group.PrefabGuid, guid, StringComparison.OrdinalIgnoreCase) && group.FileId == op.TargetFileId)?.Id;

        private static bool IsAncestor(PsdDocumentSnapshot document, int ancestor, int id)
        {
            for (var node = document.Find(id); node?.ParentId != null; node = document.Find(node.ParentId.Value))
                if (node.ParentId.Value == ancestor) return true;
            return false;
        }

        private static string ParentPath(PsdDocumentSnapshot document, int? id)
        {
            var parts = new Stack<string>();
            for (var node = id.HasValue ? document.Find(id.Value) : null; node != null;
                node = node.ParentId.HasValue ? document.Find(node.ParentId.Value) : null)
                parts.Push(node.Id.ToString("D11", System.Globalization.CultureInfo.InvariantCulture));
            return string.Join("/", parts);
        }

        private static InvalidOperationException Invalid(string message) => new InvalidOperationException(message);
    }
}
