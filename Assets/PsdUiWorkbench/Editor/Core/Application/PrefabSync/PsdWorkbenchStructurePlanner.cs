using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace PsdUiWorkbench.Core
{
    public sealed class PsdWorkbenchStructurePreview
    {
        public PsdWorkbenchStructureState State { get; }
        public PsdDocumentSnapshot Document { get; }
        public bool DrawingOrderChanged { get; }

        internal PsdWorkbenchStructurePreview(PsdWorkbenchStructureState state, PsdDocumentSnapshot document,
            bool drawingOrderChanged)
        {
            State = state;
            Document = document;
            DrawingOrderChanged = drawingOrderChanged;
        }
    }

    /// <summary>仅计算工作台有效树；不访问 Unity、不保存，不改变传入状态及原始文档。</summary>
    public static class PsdWorkbenchStructurePlanner
    {
        private const int Root = int.MinValue;

        public static PsdDocumentSnapshot Project(PsdDocumentSnapshot raw, PsdWorkbenchStructureState state)
        {
            if (raw == null) throw new ArgumentNullException(nameof(raw));
            if (state == null || ((state.Groups == null || state.Groups.Count == 0) &&
                                  (state.Placements == null || state.Placements.Count == 0))) return raw;
            if (state.Groups == null || state.Placements == null)
                throw Invalid("工作台结构列表缺失，无法恢复结构覆盖。");
            if (!string.Equals(state.RawStamp, RawStamp(raw), StringComparison.Ordinal))
                throw Invalid("原始 PSD 层级、顺序或合并设置已变化，旧工作台结构已过期，请重新审核。");

            var nodes = raw.Nodes.ToList();
            var ids = new HashSet<int>(nodes.Select(n => n.Id));
            var keys = new HashSet<Guid>();
            var provenances = new HashSet<string>(StringComparer.Ordinal);
            var groups = new HashSet<int>();
            foreach (var group in state.Groups)
            {
                if (group == null || group.Id >= 0 || group.Id == Root || !ids.Add(group.Id))
                    throw Invalid("工作台容器 ID 无效、重复或与原始 PSD 图层冲突。");
                if (!Guid.TryParse(group.Key, out var key) || key == Guid.Empty || !keys.Add(key))
                    throw Invalid("工作台容器 Key 必须是唯一且非空的 GUID。");
                string provenance = Provenance(group.PrefabGuid, group.FileId);
                if (!provenances.Add(provenance)) throw Invalid("同一 Prefab 容器存在重复的工作台别名。");
                RequireName(group.Name);
                groups.Add(group.Id);
                nodes.Add(Container(group));
            }

            var parents = nodes.ToDictionary(n => n.Id, n => n.ParentId);
            var orders = nodes.ToDictionary(n => n.Id, n => n.Order);
            var placed = new HashSet<int>();
            foreach (var placement in state.Placements)
            {
                if (placement == null || !ids.Contains(placement.Id) || !placed.Add(placement.Id))
                    throw Invalid("工作台结构包含缺失、未知或重复的节点位置。");
                if (placement.Order < 0) throw Invalid("工作台结构顺序不能为负数。");
                parents[placement.Id] = placement.HasParent ? (int?)placement.ParentId : null;
                orders[placement.Id] = placement.Order;
            }
            if (groups.Any(id => !placed.Contains(id))) throw Invalid("工作台容器缺少明确的父级和顺序。");
            var tree = new Tree(nodes, parents, orders);
            ValidateProjection(raw, tree, groups);
            return tree.Document(raw);
        }

        /// <summary>
        /// orderedMembers 是 Unity 从底到顶的直接成员序列。新容器按 parentId/insertionIndex 放置；
        /// 根与既有分组使用 insertionIndex 插入成员块，未接收项保持相对顺序。既有分组自身不移动。
        /// </summary>
        public static PsdWorkbenchStructurePreview Adopt(PsdDocumentSnapshot raw, PsdWorkbenchStructureState state,
            string prefabGuid, long containerFileId, string groupName, int? parentId, int? existingGroupId,
            IReadOnlyList<int> orderedMembers, int? preserveGroupId, int insertionIndex)
        {
            var current = Project(raw, state);
            if (orderedMembers == null || orderedMembers.Count == 0)
                throw Invalid("请明确选择至少一个可以接收的图层或分组。");
            var next = Clone(state);
            next.RawStamp = RawStamp(raw);
            var tree = new Tree(current.Nodes);
            var members = orderedMembers.ToList();
            var unique = new HashSet<int>();
            foreach (int id in members)
            {
                if (!unique.Add(id)) throw Invalid("接收成员包含重复节点。");
                tree.RequireSafe(id);
            }
            // 同时接收祖先与后代会让一次接收隐式拆组，必须明确选择其中一种表达。
            foreach (int id in members)
                for (var parent = tree.Parents[id]; parent.HasValue; parent = tree.Parents[parent.Value])
                    if (unique.Contains(parent.Value)) throw Invalid("不能同时接收一个分组及其后代。");

            if (preserveGroupId.HasValue)
                members = Preserve(raw, tree, members, preserveGroupId.Value);

            bool rootTarget = !existingGroupId.HasValue && containerFileId == 0;
            int? target = null;
            bool placeContainer = false;
            if (rootTarget)
            {
                if (parentId.HasValue) throw Invalid("文档根目标不能指定父级。");
            }
            else if (existingGroupId.HasValue)
            {
                target = existingGroupId.Value;
                tree.RequireGroup(target.Value);
                tree.RequireSafe(target.Value);
            }
            else
            {
                string provenance = Provenance(prefabGuid, containerFileId);
                RequireName(groupName);
                if (parentId.HasValue)
                {
                    tree.RequireGroup(parentId.Value);
                    tree.RequireSafe(parentId.Value);
                }
                var alias = next.Groups.SingleOrDefault(g => Provenance(g.PrefabGuid, g.FileId) == provenance);
                if (alias == null)
                {
                    alias = new PsdWorkbenchStructureGroup
                    {
                        Id = AllocateId(tree.Nodes.Keys),
                        Key = GroupKey(raw.AssetGuid, provenance),
                        Name = groupName,
                        PrefabGuid = NormalizeGuid(prefabGuid),
                        FileId = containerFileId
                    };
                    next.Groups.Add(alias);
                    tree.Add(Container(alias));
                }
                else
                {
                    tree.RequireSafe(alias.Id);
                    alias.Name = groupName;
                    tree.Nodes[alias.Id] = Container(alias);
                }
                target = alias.Id;
                placeContainer = true;
            }

            foreach (int id in members)
            {
                if (target.HasValue && (id == target.Value || tree.IsAncestor(id, target.Value)))
                    throw Invalid("接收成员不能包含目标容器或目标的祖先。");
                if (placeContainer && parentId.HasValue &&
                    (id == parentId.Value || tree.IsAncestor(id, parentId.Value)))
                    throw Invalid("容器父级位于接收成员内部，会形成循环。");
            }
            if (placeContainer && parentId.HasValue &&
                (target.Value == parentId.Value || tree.IsAncestor(target.Value, parentId.Value)))
                throw Invalid("容器不能放入自身或自身的后代。");

            int key = target ?? Root;
            foreach (int id in members) tree.Detach(id);
            var remainingBottom = tree.Children[key].AsEnumerable().Reverse().ToList();
            int insert = Clamp(placeContainer ? remainingBottom.Count : insertionIndex, remainingBottom.Count);
            remainingBottom.InsertRange(insert, members);
            tree.Children[key] = remainingBottom.AsEnumerable().Reverse().ToList();
            foreach (int id in members) tree.Parents[id] = target;
            if (placeContainer) tree.Move(target.Value, parentId, insertionIndex);
            tree.Validate();

            // 完整位置快照保证重放不依赖字典枚举顺序，也不把工作台负 ID 当成原 PSD 图层。
            var document = tree.Document(raw);
            next.Placements = document.Nodes.Select(n => new PsdWorkbenchStructurePlacement
            {
                Id = n.Id, HasParent = n.ParentId.HasValue, ParentId = n.ParentId ?? 0, Order = n.Order
            }).ToList();
            // 使用同一公开入口校验产物，后续持久化重放与预览必须一致。
            document = Project(raw, next);
            bool changed = !current.DrawNodes.Select(n => n.Id).SequenceEqual(document.DrawNodes.Select(n => n.Id));
            return new PsdWorkbenchStructurePreview(next, document, changed);
        }

        public static string CaptureAcceptedShape(PsdDocumentSnapshot document, IEnumerable<int> ids)
        {
            var indices = document.Nodes.Reverse().GroupBy(node => node.ParentId)
                .SelectMany(siblings => siblings.Select((node, index) => (node.Id, Index: index)))
                .ToDictionary(item => item.Id, item => item.Index);
            var value = new StringBuilder();
            foreach (int id in ids.OrderBy(id => id))
            {
                var node = document.Find(id);
                value.Append(id.ToString(CultureInfo.InvariantCulture)).Append(':');
                if (node != null)
                    value.Append(node.ParentId?.ToString(CultureInfo.InvariantCulture) ?? "root").Append(':')
                        .Append(indices[id].ToString(CultureInfo.InvariantCulture));
                value.Append(';');
            }
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(value.ToString())));
        }

        private static List<int> Preserve(PsdDocumentSnapshot raw, Tree tree, List<int> members, int groupId)
        {
            var native = raw.Find(groupId);
            if (native == null || !native.IsGroup) throw Invalid("保留对象必须是真实的原始 PSD 分组。");
            tree.RequireGroup(groupId);
            tree.RequireSafe(groupId);
            if (members.Contains(groupId)) throw Invalid("保留分组不能同时作为显式成员接收。");
            var direct = tree.Children[groupId];
            var selected = new HashSet<int>(members);
            if (direct.Count == 0 || direct.Any(id => !selected.Contains(id)))
                throw Invalid("保留 PSD 分组必须完整包含其全部直接子项，不能只接收部分子组或空组。");
            foreach (int id in members)
                if (tree.IsAncestor(groupId, id) && tree.Parents[id] != groupId)
                    throw Invalid("保留 PSD 分组只能列出全部直接子项，不能混入更深层后代。");
            var result = new List<int>();
            bool inserted = false;
            foreach (int id in members)
            {
                if (tree.Parents[id] == groupId)
                {
                    if (!inserted) { result.Add(groupId); inserted = true; }
                }
                else result.Add(id);
            }
            return result;
        }

        private static void ValidateProjection(PsdDocumentSnapshot raw, Tree tree, HashSet<int> groups)
        {
            var original = new Tree(raw.Nodes);
            foreach (var node in raw.Nodes)
            {
                if (tree.Parents[node.Id] == node.ParentId) continue;
                original.RequireSafe(node.Id);
                tree.RequireSafe(node.Id);
            }
            foreach (int id in groups) tree.RequireSafe(id);
        }

        private static PsdWorkbenchStructureState Clone(PsdWorkbenchStructureState state)
        {
            var copy = new PsdWorkbenchStructureState();
            if (state == null) return copy;
            copy.RawStamp = state.RawStamp;
            if (state.Groups != null)
                foreach (var group in state.Groups)
                    copy.Groups.Add(new PsdWorkbenchStructureGroup
                    {
                        Id = group.Id, Key = group.Key, Name = group.Name,
                        PrefabGuid = group.PrefabGuid, FileId = group.FileId
                    });
            if (state.Placements != null)
                foreach (var placement in state.Placements)
                    copy.Placements.Add(new PsdWorkbenchStructurePlacement
                    {
                        Id = placement.Id, HasParent = placement.HasParent,
                        ParentId = placement.ParentId, Order = placement.Order
                    });
            if (state.Receipts != null)
                foreach (var receipt in state.Receipts)
                {
                    if (receipt == null) throw Invalid("已接收层级记录缺失。");
                    copy.Receipts.Add(new PsdWorkbenchStructureReceipt
                    {
                        PrefabGuid = receipt.PrefabGuid, HierarchyStamp = receipt.HierarchyStamp,
                        WorkbenchStamp = receipt.WorkbenchStamp,
                        LayerIds = receipt.LayerIds == null ? Array.Empty<int>() : (int[])receipt.LayerIds.Clone(),
                        ParentLayerIds = receipt.ParentLayerIds == null ? Array.Empty<int>() : (int[])receipt.ParentLayerIds.Clone(),
                        OrderLayerIds = receipt.OrderLayerIds == null ? Array.Empty<int>() : (int[])receipt.OrderLayerIds.Clone(),
                        ScopedFields = receipt.ScopedFields
                    });
                }
            return copy;
        }

        private static string RawStamp(PsdDocumentSnapshot raw)
        {
            var text = new StringBuilder("PsdWorkbenchStructure:1|");
            text.Append(raw.AssetGuid).Append('|').Append(raw.Nodes.Count.ToString(CultureInfo.InvariantCulture)).Append(';');
            foreach (var node in raw.Nodes)
            {
                text.Append(node.Id.ToString(CultureInfo.InvariantCulture)).Append(',');
                text.Append(node.ParentId.HasValue ? node.ParentId.Value.ToString(CultureInfo.InvariantCulture) : "root");
                text.Append(',').Append(node.Order.ToString(CultureInfo.InvariantCulture));
                text.Append(node.IsGroup ? ",g," : ",l,").Append(node.Flatten ? '1' : '0').Append(';');
            }
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text.ToString()))).Replace("-", "");
        }

        private static string GroupKey(string assetGuid, string provenance)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes("PsdWorkbenchGroup:1|" + assetGuid + "|" + provenance));
                var bytes = new byte[16];
                Array.Copy(hash, bytes, bytes.Length);
                return new Guid(bytes).ToString("N");
            }
        }

        private static string Provenance(string prefabGuid, long fileId)
        {
            if (fileId == 0) throw Invalid("工作台容器必须具有可信且非零的 Prefab file ID。");
            return NormalizeGuid(prefabGuid) + ":" + fileId.ToString(CultureInfo.InvariantCulture);
        }

        private static string NormalizeGuid(string value)
        {
            if (!Guid.TryParse(value, out var guid) || guid == Guid.Empty)
                throw Invalid("工作台容器必须具有可信且非空的 Prefab GUID。");
            return guid.ToString("N");
        }

        private static void RequireName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) throw Invalid("工作台容器名称不能为空。");
        }

        private static int AllocateId(IEnumerable<int> existing)
        {
            var used = new HashSet<int>(existing);
            int candidate = -1;
            while (candidate != Root)
            {
                if (!used.Contains(candidate)) return candidate;
                candidate--;
            }
            throw Invalid("工作台容器的内部负 ID 已耗尽。");
        }

        private static PsdNode Container(PsdWorkbenchStructureGroup group)
            => new PsdNode(group.Id, null, group.Name, true, false, true, false, "", default, 0, PsdLayerKind.Group);

        private static int Clamp(int index, int count) => Math.Max(0, Math.Min(index, count));
        private static InvalidOperationException Invalid(string message) => new InvalidOperationException(message);

        private sealed class Tree
        {
            public readonly Dictionary<int, PsdNode> Nodes;
            public readonly Dictionary<int, int?> Parents;
            public readonly Dictionary<int, List<int>> Children;

            public Tree(IEnumerable<PsdNode> nodes) : this(nodes, null, null) { }

            public Tree(IEnumerable<PsdNode> nodes, Dictionary<int, int?> parents, Dictionary<int, int> orders)
            {
                var list = nodes.ToList();
                Nodes = list.ToDictionary(n => n.Id);
                Parents = parents ?? list.ToDictionary(n => n.Id, n => n.ParentId);
                Children = list.ToDictionary(n => n.Id, n => new List<int>());
                if (Nodes.ContainsKey(Root)) throw Invalid("图层 ID 与文档根保留 ID 冲突。");
                Children.Add(Root, new List<int>());
                Validate();
                foreach (var node in list.OrderBy(n => orders == null ? n.Order : orders[n.Id]))
                    Children[Parents[node.Id] ?? Root].Add(node.Id);
            }

            public void Add(PsdNode node)
            {
                Nodes.Add(node.Id, node);
                Parents.Add(node.Id, null);
                Children.Add(node.Id, new List<int>());
                Children[Root].Add(node.Id);
            }

            public void RequireGroup(int id)
            {
                if (!Nodes.TryGetValue(id, out var node) || !node.IsGroup)
                    throw Invalid("目标或父级必须是已知的真实分组或工作台容器。");
            }

            public void RequireSafe(int id)
            {
                if (!Nodes.ContainsKey(id)) throw Invalid("接收结构包含缺失或未知的图层 ID。");
                for (int? parent = id; parent.HasValue; parent = Parents[parent.Value])
                    if (Nodes[parent.Value].Flatten) throw Invalid("不能接收合并图层或位于 Flatten 分组内部的结构。");
                var pending = new Stack<int>();
                pending.Push(id);
                while (pending.Count > 0)
                {
                    int child = pending.Pop();
                    if (Nodes[child].Flatten) throw Invalid("接收分组包含 Flatten 合并层，不能改变其结构。");
                    foreach (int descendant in Children[child]) pending.Push(descendant);
                }
            }

            public bool IsAncestor(int ancestor, int id)
            {
                for (var parent = Parents[id]; parent.HasValue; parent = Parents[parent.Value])
                    if (parent.Value == ancestor) return true;
                return false;
            }

            public void Detach(int id) => Children[Parents[id] ?? Root].Remove(id);

            public void Move(int id, int? parent, int bottomIndex)
            {
                Detach(id);
                var siblings = Children[parent ?? Root];
                siblings.Insert(siblings.Count - Clamp(bottomIndex, siblings.Count), id);
                Parents[id] = parent;
            }

            public void Validate()
            {
                foreach (int id in Nodes.Keys)
                {
                    var seen = new HashSet<int> { id };
                    for (var parent = Parents[id]; parent.HasValue; parent = Parents[parent.Value])
                    {
                        if (!Nodes.TryGetValue(parent.Value, out var node) || !node.IsGroup || !seen.Add(parent.Value))
                            throw Invalid("工作台结构包含未知父级、非分组父级或循环关系。");
                    }
                }
            }

            public PsdDocumentSnapshot Document(PsdDocumentSnapshot raw)
            {
                // 反向遍历此 DFS 后序，恰好得到 Prefab planner 的从底到顶、父先子后顺序。
                var pending = new Stack<KeyValuePair<int, bool>>();
                for (int i = Children[Root].Count - 1; i >= 0; i--)
                    pending.Push(new KeyValuePair<int, bool>(Children[Root][i], false));
                var result = new List<PsdNode>();
                while (pending.Count > 0)
                {
                    var item = pending.Pop();
                    if (!item.Value)
                    {
                        pending.Push(new KeyValuePair<int, bool>(item.Key, true));
                        var children = Children[item.Key];
                        for (int i = children.Count - 1; i >= 0; i--)
                            pending.Push(new KeyValuePair<int, bool>(children[i], false));
                        continue;
                    }
                    var node = Nodes[item.Key];
                    result.Add(new PsdNode(node.Id, Parents[node.Id], node.Name, node.IsGroup,
                        node.IsImported, node.IsVisible, node.Flatten, node.SpriteId, node.Bounds, result.Count, node.SourceKind));
                }
                if (result.Count != Nodes.Count) throw Invalid("工作台结构存在未连接到文档根的节点。");
                return new PsdDocumentSnapshot(raw.AssetGuid, raw.Width, raw.Height, result);
            }
        }
    }
}
