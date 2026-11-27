using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.TextRuntime;
using UnityEditor;
using UnityEngine;

[assembly: InternalsVisibleTo("PsdUiWorkbench.Presentation")]

namespace PsdUiWorkbench.Infrastructure
{
    public static class PsdPrefabSyncSnapshotReader
    {
        public static bool HasLostAllPairs(IReadOnlyList<PsdSyncEntry> entries)
            => entries.Any(entry => entry.FileId != 0) && !entries.Any(entry => entry.Prefab != null);

        public static IReadOnlyList<PsdSyncEntry> IncludeWorkbenchGroups(PsdPrefabSyncVersion version,
            PsdWorkbenchStructureState structure)
        {
            var groups = structure?.Groups ?? new List<PsdWorkbenchStructureGroup>();
            var archived = (version.WorkbenchGroups ?? new List<PsdSyncWorkbenchGroup>()).ToDictionary(item => item.LocalId);
            var entries = version.Entries.Where(entry => !archived.TryGetValue(entry.LayerId, out var group) ||
                groups.Any(active => active.Id == group.LocalId && active.Key == group.Key)).ToList();
            foreach (var group in groups.Where(group => string.Equals(group.PrefabGuid, version.PrefabGuid, StringComparison.OrdinalIgnoreCase)))
                if (entries.All(entry => entry.LayerId != group.Id && entry.FileId != group.FileId))
                    entries.Add(new PsdSyncEntry { LayerId = group.Id, FileId = group.FileId, BaselineFields = 0 });
            return entries;
        }

        public static string CaptureStructureIdentity(HierarchyNode root, PsdPrefabSyncVersion version)
        {
            var value = new System.Text.StringBuilder();
            void AppendNode(HierarchyNode node)
            {
                value.Append(node.FileId).Append(':').Append(node.SafeForStructure ? 1 : 0)
                    .Append(':').Append(node.Children.Count).Append(';');
                foreach (var child in node.Children) AppendNode(child);
            }
            AppendNode(root);
            foreach (var pair in version.Entries.OrderBy(row => row.LayerId))
                value.Append(pair.LayerId).Append(':').Append(pair.FileId).Append(';');
            using var sha = System.Security.Cryptography.SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(value.ToString())));
        }

        // 不改变旧结构签名；额外检查收据覆盖的设计分组仍有受支持的 Prefab 容器。
        internal static bool CanUseStructureReceipt(HierarchyNode hierarchy, PsdWorkbenchStructureState structure,
            PsdWorkbenchStructureReceipt receipt)
        {
            if (structure == null || receipt.LayerIds == null) return false;
            var targets = structure.Groups.Where(group => receipt.LayerIds.Contains(group.Id) &&
                string.Equals(group.PrefabGuid, receipt.PrefabGuid, StringComparison.OrdinalIgnoreCase))
                .Select(group => group.FileId).ToHashSet();
            if (targets.Count == 0) return true;
            void Visit(HierarchyNode node)
            {
                if ((node.SafeForStructure && node.IsPlainRect) || node.IsLogicalRootStretch)
                    targets.Remove(node.FileId);
                foreach (var child in node.Children) Visit(child);
            }
            Visit(hierarchy);
            return targets.Count == 0;
        }

        public static IReadOnlyList<PsdSyncDifference> CompareWithStructure(PsdPrefabSyncVersion version,
            IReadOnlyList<PsdSyncEntry> rows, PsdWorkbenchStructureState structure, HierarchyNode hierarchy, PsdDocumentSnapshot effective)
        {
            var baseline = structure == null ? version.Entries : IncludeWorkbenchGroups(version, structure);
            var differences = PsdPrefabSyncPlanner.Compare(baseline, rows);
            var read = rows as PrefabSyncReadResult;
            var imageGroups = read != null ? MatchImageParentGroups(read, version, effective)
                : new Dictionary<int, PsdSyncImageParentGroup>();
            var siblingMatches = read != null && hierarchy != null ? new PairedSiblingSequences(read, hierarchy, imageGroups) : null;
            if (read != null)
            {
                differences = ReviewPositionFrames(read, differences, siblingMatches, version, imageGroups);
                differences = ReviewImageParentStructure(read, differences, siblingMatches, imageGroups);
                if (siblingMatches != null)
                    differences = ReviewPartialSiblingOrders(read, differences, siblingMatches, baseline, version.ImageParentGroups, imageGroups);
                // 旧背景对象被改成了按钮容器时，任何图层字段都不能继续通过旧身份写到它上面。
                var repurposed = (version.ImageParentGroups ?? Enumerable.Empty<PsdSyncImageParentGroup>()).Where(rule =>
                    read.ByLayer.TryGetValue(rule.HostLayerId, out var row) && row.FileId == rule.HostFileId &&
                    read.Snapshot.Find(row.FileId) is Transform host && host.GetComponent<UnityEngine.UI.Image>() == null)
                    .Select(rule => rule.HostLayerId).ToHashSet();
                foreach (var diff in differences)
                    if (repurposed.Contains(diff.LayerId)) diff.CanApply = false;
                if (read.Snapshot.ContentFileId != 0)
                {
                    differences = ReviewContentPositions(read, differences, baseline);
                    differences = differences.Where(diff =>
                    {
                        if (!read.ByLayer.TryGetValue(diff.LayerId, out var entry)) return true;
                        if (entry.FileId == read.Snapshot.ContentFileId && entry.Psd == null) return false;
                        if (!read.Snapshot.InContent(entry.FileId)) diff.CanApply = false;
                        return true;
                    }).ToArray();
                }
            }
            if (read != null)
            {
                read.KeepPositionCandidates.Clear();
                read.SetReviewedWrapperIds(version.ObjectsAtExport, PsdScrollListReview.WrapperIds(version, rows));
                differences = PsdScrollListReview.ReviewPositions(version, read, differences);
            }
            if (read != null && version.KeptPrefabPositions?.Count > 0)
            {
                var confirmed = version.KeptPrefabPositions.ToDictionary(item => item.LayerId);
                differences = differences.Where(diff => diff.Field != PsdSyncField.Position ||
                    diff.Status != PsdSyncStatus.PrefabOnly ||
                    !read.KeepPositionCandidates.TryGetValue(diff.LayerId, out var observed) ||
                    !confirmed.TryGetValue(diff.LayerId, out var receipt) || !receipt.Matches(observed)).ToArray();
            }
            if (structure == null) return differences.Concat(PsdScrollListReview.StructureDifferences(version, rows)).ToArray();
            var stamp = CaptureStructureIdentity(hierarchy, version);
            var inScope = structure.Receipts.Where(receipt =>
                string.Equals(receipt.PrefabGuid, version.PrefabGuid, StringComparison.OrdinalIgnoreCase) &&
                CanUseStructureReceipt(hierarchy, structure, receipt) &&
                receipt.WorkbenchStamp == PsdWorkbenchStructurePlanner.CaptureAcceptedShape(effective, receipt.LayerIds)).ToArray();
            var accepted = inScope.Where(receipt => receipt.HierarchyStamp == stamp).ToArray();
            var acceptedParents = accepted.SelectMany(receipt => receipt.ScopedFields
                ? receipt.ParentLayerIds : receipt.LayerIds).ToHashSet();
            var acceptedOrders = accepted.SelectMany(receipt => receipt.ScopedFields
                ? receipt.OrderLayerIds : receipt.LayerIds).ToHashSet();
            // Prefab 新增分组会改变全树签名。旧收据不重签；仅重新核实明确确认过且完整配对的同级顺序。
            if (siblingMatches != null)
                foreach (int id in inScope.Where(receipt => receipt.ScopedFields && receipt.HierarchyStamp != stamp)
                    .SelectMany(receipt => receipt.OrderLayerIds).Distinct())
                    if (read.ByLayer.TryGetValue(id, out var pair) && pair.Workbench != null &&
                        siblingMatches.Children(pair.Workbench.ParentId)?.Any(child => child.LayerId == id) == true)
                        acceptedOrders.Add(id);
            var designGroups = structure.Groups.Select(group => group.Id).ToHashSet();
            var pairedGroups = rows.Where(row => designGroups.Contains(row.LayerId) &&
                row.Workbench != null && row.Prefab != null).ToDictionary(row => row.LayerId);
            return differences.Where(row =>
            {
                if ((row.Field == PsdSyncField.Parent && acceptedParents.Contains(row.LayerId)) ||
                    (row.Field == PsdSyncField.Order && acceptedOrders.Contains(row.LayerId)))
                    return false;
                if (!pairedGroups.TryGetValue(row.LayerId, out var group)) return true;
                // 本地分组没有原始 PSD 列；不能将空源列视为冲突，也不能掩盖后续的结构或字段改动。
                return row.Field switch
                {
                    PsdSyncField.Presence => false,
                    PsdSyncField.Name => group.Workbench.Name != group.Prefab.Name,
                    PsdSyncField.Position => false, // 设计分组矩形由子图层推导，不沿用 Prefab 容器的矩形。
                    PsdSyncField.Parent => group.Workbench.ParentId != group.Prefab.ParentId,
                    PsdSyncField.Order => group.Workbench.Order != group.Prefab.Order,
                    _ => true
                };
            }).Concat(PsdScrollListReview.StructureDifferences(version, rows)).ToArray();
        }

        // 只认正式登记且当前引用与脚手架签名仍一致的模板；不包含业务节点或后来增加的对象。
        public static IReadOnlyCollection<long> ScrollListWrapperIds(PsdPrefabSyncVersion version, IReadOnlyList<PsdSyncEntry> rows)
            => PsdScrollListReview.WrapperIds(version, rows);

        private static IReadOnlyList<PsdSyncDifference> ReviewContentPositions(PrefabSyncReadResult read,
            IReadOnlyList<PsdSyncDifference> differences, IReadOnlyList<PsdSyncEntry> baseline)
        {
            var history = baseline.ToLookup(entry => entry.LayerId);
            return differences.Where(diff =>
            {
                if (diff.Field != PsdSyncField.Position || diff.Status == PsdSyncStatus.Unmapped ||
                    !read.ByLayer.TryGetValue(diff.LayerId, out var entry) ||
                    !read.TryContentPositions(entry, out var psd, out var workbench, out var prefab)) return true;
                if (Near(psd, prefab) && Near(workbench, prefab)) return false;
                if (read.PositionFramesMatch(entry)) return true;
                if (diff.Status is PsdSyncStatus.Consistent or PsdSyncStatus.Unbased)
                {
                    var old = history[diff.LayerId].Take(2).ToArray();
                    diff.Status = Near(workbench, psd) && old.Length == 1 &&
                        (old[0].BaselineFields & (1 << (int)PsdSyncField.Position)) != 0 &&
                        SameLocal(old[0].Psd, entry.Psd) && SameLocal(old[0].Workbench, entry.Workbench)
                            ? PsdSyncStatus.PrefabOnly : PsdSyncStatus.Unbased;
                }
                diff.Psd = CanvasPosition(psd);
                diff.Workbench = CanvasPosition(workbench);
                diff.Prefab = CanvasPosition(prefab);
                diff.CanApply = false;
                diff.Proposed = null;
                diff.ApplyValues = null;
                return true;
            }).ToArray();
        }

        private static bool SameLocal(PsdSyncValues a, PsdSyncValues b)
            => a?.HasPosition == true && b?.HasPosition == true && a.ParentId == b.ParentId &&
                Near(LocalPosition(a), LocalPosition(b));

        private static bool Near(Vector2 a, Vector2 b) => (a - b).sqrMagnitude <= 0.000001f;

        public static string CanvasContentIssue(IReadOnlyList<PsdSyncEntry> entries)
        {
            if (!(entries is PrefabSyncReadResult read) || read.Snapshot.ContentFileId == 0) return null;
            var snapshot = read.Snapshot;
            var content = snapshot.Find(snapshot.ContentFileId);
            if (PsdPrefabContentScope.Find(snapshot.Root, content) == null)
                return "画布容器已缺失或不再直属界面外壳";
            if (!PsdPrefabContentScope.IsSafeContainer(content, snapshot.Root) ||
                !PsdPrefabContentScope.TryCanvasRect(content, snapshot.Root, read.CanvasSize, out var rect))
                return "画布容器布局待核对";
            var parts = new List<string>();
            if (!Near(rect.center, Vector2.zero))
                parts.Add("位置变化：" + CanvasPosition(rect.center));
            if (!Near(rect.size, read.CanvasSize))
                parts.Add("尺寸变化：" + CanvasPosition(rect.size));
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }

        private static IReadOnlyList<PsdSyncDifference> ReviewPositionFrames(PrefabSyncReadResult read,
            IReadOnlyList<PsdSyncDifference> differences, PairedSiblingSequences siblings, PsdPrefabSyncVersion version,
            IReadOnlyDictionary<int, PsdSyncImageParentGroup> imageGroups)
        {
            var imageMembers = imageGroups.Values.SelectMany(group => new[] { group.HostLayerId }.Concat(group.ChildLayerIds)).ToHashSet();
            var hadHistory = version.ObjectsAtExport?.Count > 0;
            var historicalIds = hadHistory ? version.ObjectsAtExport.Where(item => item != null).Select(item => item.FileId).ToHashSet() : null;
            var mapped = hadHistory ? version.Entries.ToLookup(entry => entry.LayerId) : null;
            bool SameCanvas(PsdSyncEntry pair)
            {
                if (!read.TryPositionOrigins(pair, out var s, out var w, out var p)) return false;
                var target = p + LocalPosition(pair.Prefab);
                return target.Equals(s + LocalPosition(pair.Psd)) && target.Equals(w + LocalPosition(pair.Workbench));
            }
            bool IsEquivalentNewGroup(PsdSyncEntry pair)
            {
                if (siblings == null || !hadHistory || historicalIds.Contains(pair.FileId) || pair.Psd == null ||
                    pair.Workbench.ParentId != pair.Prefab.ParentId || pair.Workbench.Order != pair.Prefab.Order ||
                    !siblings.IsPlainCenteredGroup(pair.FileId)) return false;
                var registrations = mapped[pair.LayerId];
                if (registrations.Count() != 1) return false;
                var registered = registrations.First();
                if (registered.FileId != pair.FileId ||
                    (registered.BaselineFields & (1 << (int)PsdSyncField.Position)) != 0) return false;
                var members = siblings.Children(pair.LayerId);
                return members != null && members.Count > 0 && members.All(member =>
                    siblings.IsSafeLeaf(member.FileId) && SameCanvas(member));
            }
            return differences.Where(diff =>
            {
                if (diff.Field != PsdSyncField.Position || diff.Status == PsdSyncStatus.Unmapped ||
                    !read.ByLayer.TryGetValue(diff.LayerId, out var entry) || entry.Prefab == null || entry.Workbench == null)
                    return true;
                if (IsEquivalentNewGroup(entry)) return false;
                bool imageMember = imageMembers.Contains(entry.LayerId);
                if (!read.TryPositionOrigins(entry, out var psd, out var workbench, out var prefab, compareDifferentParents: imageMember))
                {
                    diff.CanApply = false;
                    return true;
                }
                if (!imageMember && psd.Equals(prefab) && workbench.Equals(prefab)) return true;
                diff.CanApply = false;
                var p = prefab + LocalPosition(entry.Prefab);
                var w = workbench + LocalPosition(entry.Workbench);
                var s = psd + LocalPosition(entry.Psd);
                // 父子关系仍须单独审核；位置仅在同一画布下经证实重合时不再报告。
                if (p.Equals(w) && p.Equals(s)) return false;
                if (diff.Status == PsdSyncStatus.Consistent)
                {
                    if (p.Equals(w)) return true;
                    // 局部数值相等却未在同一位置；旧局部基线不足以判断是哪侧移动。
                    diff.Status = PsdSyncStatus.Unbased;
                }
                diff.Workbench = CanvasPosition(w);
                diff.Prefab = CanvasPosition(p);
                diff.Psd = CanvasPosition(s);
                diff.Proposed = null;
                return true;
            }).ToArray();
        }

        // 图片与组是不同对象。只认可版本配置明确登记、且当前成员逐个按 fileID 和真实顺序匹配的表示。
        private static Dictionary<int, PsdSyncImageParentGroup> MatchImageParentGroups(PrefabSyncReadResult read,
            PsdPrefabSyncVersion version, PsdDocumentSnapshot effective)
        {
            var result = new Dictionary<int, PsdSyncImageParentGroup>();
            if (effective == null) return result;
            var wbChildren = read.Where(row => row.Workbench != null).ToLookup(row => row.Workbench.ParentId);
            var rawChildren = read.Where(row => row.Psd != null).ToLookup(row => row.Psd.ParentId);
            foreach (var rule in version.ImageParentGroups ?? Enumerable.Empty<PsdSyncImageParentGroup>())
            {
                if (rule == null || rule.ChildLayerIds == null || rule.ChildLayerIds.Length == 0 ||
                    rule.ChildFileIds == null || rule.ChildFileIds.Length != rule.ChildLayerIds.Length ||
                    !read.ByLayer.TryGetValue(rule.GroupLayerId, out var group) || group.FileId != 0 ||
                    group.Psd == null || group.Workbench == null ||
                    effective.Find(rule.GroupLayerId) is not { IsGroup: true, Flatten: false } ||
                    !read.ByLayer.TryGetValue(rule.HostLayerId, out var host) || host.FileId != rule.HostFileId ||
                    host.Prefab == null || host.Workbench == null || group.Workbench.ParentId != host.Prefab.ParentId)
                    continue;
                var ordered = new[] { rule.HostLayerId }.Concat(rule.ChildLayerIds).ToArray();
                if (!wbChildren[rule.GroupLayerId].OrderBy(row => row.Workbench.Order).Select(row => row.LayerId).SequenceEqual(ordered) ||
                    !rawChildren[rule.GroupLayerId].OrderBy(row => row.Psd.Order).Select(row => row.LayerId).SequenceEqual(ordered) ||
                    ordered.Any(id => effective.Find(id) is not { IsGroup: false, Flatten: false })) continue;
                var image = read.Snapshot.Find(host.FileId);
                if (!IsImageParent(image) || image.childCount != rule.ChildLayerIds.Length ||
                    PrefabUtility.IsPartOfPrefabInstance(image.gameObject)) continue;
                bool ValidChild(int id, int index)
                {
                    var child = read.ByLayer[id];
                    var target = image.GetChild(index);
                    return child.FileId != 0 && child.FileId == rule.ChildFileIds[index] && child.Prefab?.ParentId == host.LayerId &&
                        target.childCount == 0 && CanPosition(target) && IsSafeVisual(target) &&
                        read.Snapshot.FileId(target) == child.FileId;
                }
                if (rule.ChildLayerIds.Select(ValidChild).All(ok => ok))
                    result.Add(rule.GroupLayerId, rule);
            }
            return result;
        }

        private static bool IsSafeVisual(Transform target)
            => !PrefabUtility.IsPartOfPrefabInstance(target.gameObject) && target.GetComponents<Component>().All(component =>
                component is RectTransform || component is CanvasRenderer || component != null &&
                (component.GetType() == typeof(UnityEngine.UI.Image) || component.GetType() == typeof(TMPro.TextMeshProUGUI)) ||
                IsTextVisualModifier(component));

        // 只识别同节点的已知文字网格修饰器；不接受其他脚本或放宽布局/嵌套限制。
        internal static bool IsTextVisualModifier(Component component) =>
            component is PsdTmpArc && component.GetComponent<TMPro.TextMeshProUGUI>()?.GetType() == typeof(TMPro.TextMeshProUGUI) &&
            component.GetComponent<UnityEngine.UI.Image>() == null;

        internal static bool IsImageParent(Transform target) => target != null && target.childCount != 0 && CanPosition(target) &&
            target.GetComponents<Component>().Length == 3 && target.GetComponent<CanvasRenderer>() != null &&
            target.GetComponent<UnityEngine.UI.Image>()?.GetType() == typeof(UnityEngine.UI.Image);

        private static IReadOnlyList<PsdSyncDifference> ReviewImageParentStructure(PrefabSyncReadResult read,
            IReadOnlyList<PsdSyncDifference> differences, PairedSiblingSequences siblings,
            IReadOnlyDictionary<int, PsdSyncImageParentGroup> groups)
        {
            if (groups.Count == 0) return differences;
            var hosts = groups.Values.ToDictionary(group => group.HostLayerId);
            var children = groups.Values.SelectMany(group => group.ChildLayerIds).ToHashSet();
            bool RawOrderMatches(IReadOnlyList<PsdSyncEntry> planned)
            {
                if (planned.Count == 0 || planned.Any(row => row.Psd == null)) return false;
                int rawParent = planned[0].Psd.ParentId;
                return planned.All(row => row.Psd.ParentId == rawParent) &&
                    planned.Select(row => row.LayerId).SequenceEqual(planned.OrderBy(row => row.Psd.Order).Select(row => row.LayerId));
            }
            var outerOrders = groups.Keys.Select(groupId => read.ByLayer[groupId].Workbench.ParentId).Distinct()
                .Select(parentId => siblings?.Children(parentId)).Where(planned => planned != null && RawOrderMatches(planned))
                .SelectMany(planned => planned).Select(row => row.LayerId).ToHashSet();
            return differences.Where(diff =>
            {
                if (groups.TryGetValue(diff.LayerId, out var group))
                    return !outerOrders.Contains(group.GroupLayerId);
                if (diff.Status == PsdSyncStatus.Unmapped) return true;
                bool isHost = hosts.TryGetValue(diff.LayerId, out var host);
                if (diff.Field == PsdSyncField.Parent && (isHost || children.Contains(diff.LayerId))) return false;
                if (diff.Field == PsdSyncField.Order && (children.Contains(diff.LayerId) || outerOrders.Contains(diff.LayerId) ||
                    isHost && outerOrders.Contains(host.GroupLayerId))) return false;
                return true;
            }).ToArray();
        }

        // 整组结构不能核实，不等于已知兄弟彼此也发生了重排。这里只审核，不放宽结构收据或采纳条件。
        private static IReadOnlyList<PsdSyncDifference> ReviewPartialSiblingOrders(PrefabSyncReadResult read,
            IReadOnlyList<PsdSyncDifference> differences, PairedSiblingSequences siblings, IReadOnlyList<PsdSyncEntry> baseline,
            IReadOnlyList<PsdSyncImageParentGroup> registeredGroups, IReadOnlyDictionary<int, PsdSyncImageParentGroup> aliases)
        {
            if (registeredGroups == null || registeredGroups.Count == 0) return differences;
            var partitions = registeredGroups.Where(rule => rule != null).Select(rule =>
                    read.ByLayer.TryGetValue(rule.GroupLayerId, out var group) ? group : null)
                .Where(group => group?.Psd != null && group.Workbench != null)
                .Select(group => (Planned: group.Workbench.ParentId, Raw: group.Psd.ParentId)).Distinct();
            var orderRows = differences.Where(diff => diff.Field == PsdSyncField.Order && diff.Status != PsdSyncStatus.Unmapped)
                .ToDictionary(diff => diff.LayerId);
            var verifiedAliases = new HashSet<int>();
            var omittedOrders = new HashSet<int>();
            var changedParents = differences.Where(diff => diff.Field == PsdSyncField.Parent &&
                diff.Status != PsdSyncStatus.Consistent && diff.Status != PsdSyncStatus.Unmapped).Select(diff => diff.LayerId).ToHashSet();
            foreach (var rule in registeredGroups)
            {
                if (rule == null || aliases.ContainsKey(rule.GroupLayerId) || !changedParents.Contains(rule.HostLayerId) ||
                    !read.ByLayer.TryGetValue(rule.GroupLayerId, out var group) || group.Workbench == null ||
                    !read.ByLayer.TryGetValue(rule.HostLayerId, out var host) || host.FileId != rule.HostFileId ||
                    host.Workbench?.ParentId != rule.GroupLayerId || host.Prefab?.ParentId != group.Workbench.ParentId ||
                    host.Workbench.ParentId == host.Prefab.ParentId) continue;
                // 组内与组外的索引属于不同父级，已有父级差异说明，不能再把索引差当成重排。
                omittedOrders.Add(host.LayerId);
            }
            var previous = baseline.ToLookup(row => row.LayerId);
            const int orderBit = 1 << (int)PsdSyncField.Order;
            PsdSyncEntry Old(PsdSyncEntry row)
            {
                var candidates = previous[row.LayerId];
                if (candidates.Count() != 1) return null;
                var old = candidates.First();
                return old.FileId == row.FileId && (old.BaselineFields & orderBit) != 0 ? old : null;
            }
            foreach (var (plannedParent, rawParent) in partitions)
            {
                if (!siblings.TryGetParent(plannedParent, out var parent) || siblings.Children(plannedParent) != null) continue;
                if (plannedParent == 0 ? rawParent != 0 :
                    read.ByLayer[plannedParent].Psd != null && rawParent != plannedParent) continue;
                var anchors = siblings.PlannedChildren(plannedParent)
                    .Where(row => row.Psd?.ParentId == rawParent)
                    .Select(row => (Source: row, Target: aliases.TryGetValue(row.LayerId, out var alias)
                        ? read.ByLayer[alias.HostLayerId] : row))
                    .Where(pair => pair.Target.Prefab?.ParentId == plannedParent && pair.Target.FileId != 0 &&
                        orderRows.ContainsKey(pair.Target.LayerId) &&
                        pair.Target.Prefab.Order >= 0 && pair.Target.Prefab.Order < parent.Children.Count &&
                        parent.Children[pair.Target.Prefab.Order].FileId == pair.Target.FileId)
                    .OrderBy(pair => pair.Source.Workbench.Order).ToArray();
                if (anchors.Length < 2) continue;
                var states = new PsdSyncStatus[anchors.Length];
                var sourceConflicts = new bool[anchors.Length];
                Array.Fill(states, PsdSyncStatus.Consistent);
                bool allAgree = anchors.Zip(anchors.Skip(1), (a, b) =>
                    a.Source.Psd.Order < b.Source.Psd.Order && a.Target.Prefab.Order < b.Target.Prefab.Order).All(inOrder => inOrder);
                if (!allAgree)
                {
                    var old = anchors.Select(pair =>
                    {
                        var source = Old(pair.Source);
                        var target = pair.Source == pair.Target ? source : Old(pair.Target);
                        return (Psd: source?.Psd, Workbench: source?.Workbench, Prefab: target?.Prefab);
                    }).ToArray();
                    for (int a = 0; a < anchors.Length - 1; a++)
                    {
                        for (int b = a + 1; b < anchors.Length; b++)
                        {
                            int psd = anchors[a].Source.Psd.Order.CompareTo(anchors[b].Source.Psd.Order);
                            int prefab = anchors[a].Target.Prefab.Order.CompareTo(anchors[b].Target.Prefab.Order);
                            if (psd < 0 && prefab < 0) continue;
                            int oldPsd = SiblingOrder(old[a].Psd, old[b].Psd);
                            int oldWorkbench = SiblingOrder(old[a].Workbench, old[b].Workbench);
                            int oldPrefab = SiblingOrder(old[a].Prefab, old[b].Prefab);
                            var status = ReviewSiblingOrder(psd, prefab, oldPsd, oldWorkbench, oldPrefab, out bool sourceConflict);
                            states[a] = MergeOrderStatus(states[a], status);
                            states[b] = MergeOrderStatus(states[b], status);
                            sourceConflicts[a] |= sourceConflict;
                            sourceConflicts[b] |= sourceConflict;
                        }
                    }
                }
                for (int i = 0; i < anchors.Length; i++)
                {
                    var (source, target) = anchors[i];
                    var diff = orderRows[target.LayerId];
                    if (source != target) verifiedAliases.Add(source.LayerId);
                    if (states[i] == PsdSyncStatus.Consistent)
                    {
                        omittedOrders.Add(target.LayerId);
                        continue;
                    }
                    diff.Status = states[i];
                    diff.HasSourceConflict = sourceConflicts[i];
                    diff.Proposed = null;
                    diff.ApplyValues = null;
                    diff.CanApply = false;
                    if (source != target)
                    {
                        diff.Psd = source.Psd.Order.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        diff.Workbench = source.Workbench.Order.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        diff.Baseline = null; // 宿主的旧组内序号不是外层分组基线。
                    }
                }
            }
            return differences.Where(diff => !verifiedAliases.Contains(diff.LayerId) &&
                (diff.Field != PsdSyncField.Order || !omittedOrders.Contains(diff.LayerId))).ToArray();
        }

        private static int SiblingOrder(PsdSyncValues a, PsdSyncValues b)
            => a != null && b != null && a.ParentId == b.ParentId ? a.Order.CompareTo(b.Order) : 0;

        private static PsdSyncStatus ReviewSiblingOrder(int psd, int prefab, int oldPsd, int oldWorkbench, int oldPrefab,
            out bool sourceConflict)
        {
            sourceConflict = false;
            if (oldPsd == 0 || oldWorkbench == 0 || oldPrefab == 0) return PsdSyncStatus.Unbased;
            bool psdChanged = psd != oldPsd;
            bool workbenchChanged = oldWorkbench > 0; // 当前以 Workbench 的前后关系作为参照（-1）。
            bool prefabChanged = prefab != oldPrefab;
            sourceConflict = psdChanged && workbenchChanged && psd > 0;
            if (sourceConflict) return PsdSyncStatus.Conflict;
            int source = psdChanged && !workbenchChanged ? psd : -1;
            if (source == prefab || !(psdChanged || workbenchChanged || prefabChanged)) return PsdSyncStatus.Consistent;
            if ((psdChanged || workbenchChanged) && prefabChanged) return PsdSyncStatus.Conflict;
            return prefabChanged ? PsdSyncStatus.PrefabOnly : PsdSyncStatus.SourceOnly;
        }

        private static PsdSyncStatus MergeOrderStatus(PsdSyncStatus a, PsdSyncStatus b)
        {
            if (a == PsdSyncStatus.Consistent) return b;
            if (b == PsdSyncStatus.Consistent || a == b) return a;
            if (a == PsdSyncStatus.Conflict || b == PsdSyncStatus.Conflict) return PsdSyncStatus.Conflict;
            return PsdSyncStatus.Unbased;
        }

        // 只认实际父子关系和完整的已配对同级序列。部分配对或未知容器不能证明一致。
        private sealed class PairedSiblingSequences
        {
            private readonly PrefabSyncReadResult _read;
            private readonly HierarchyNode _root;
            private readonly Dictionary<long, HierarchyNode> _byFile = new Dictionary<long, HierarchyNode>();
            private readonly ILookup<int, PsdSyncEntry> _byPlannedParent;
            private readonly IReadOnlyDictionary<int, PsdSyncImageParentGroup> _imageGroups;
            private readonly Dictionary<int, IReadOnlyList<PsdSyncEntry>> _matched = new Dictionary<int, IReadOnlyList<PsdSyncEntry>>();

            internal PairedSiblingSequences(PrefabSyncReadResult read, HierarchyNode root,
                IReadOnlyDictionary<int, PsdSyncImageParentGroup> imageGroups)
            {
                _read = read;
                _root = root;
                _imageGroups = imageGroups;
                _byPlannedParent = read.Where(row => row.Workbench != null).ToLookup(row => row.Workbench.ParentId);
                void Visit(HierarchyNode node)
                {
                    if (node.FileId != 0) _byFile.Add(node.FileId, node);
                    foreach (var child in node.Children) Visit(child);
                }
                Visit(root);
            }

            internal bool IsPlainCenteredGroup(long fileId)
                => _byFile.TryGetValue(fileId, out var node) && node.IsPlainRect && node.SafeForStructure;

            internal bool IsSafeLeaf(long fileId)
                => _byFile.TryGetValue(fileId, out var node) && node.Children.Count == 0 && node.SafeForStructure;

            internal IReadOnlyList<PsdSyncEntry> Children(int parentId)
            {
                if (_matched.TryGetValue(parentId, out var cached)) return cached;
                return _matched[parentId] = Match(parentId);
            }

            internal IEnumerable<PsdSyncEntry> PlannedChildren(int parentId) => _byPlannedParent[parentId];

            internal bool TryGetParent(int parentId, out HierarchyNode parent)
            {
                parent = _root;
                if (parentId == 0)
                    return !(_read.Snapshot.LegacyContentFileId is long legacy && legacy != 0) ||
                        _byFile.TryGetValue(legacy, out parent);
                return _read.ByLayer.TryGetValue(parentId, out var row) && row.Workbench != null && row.Prefab != null &&
                    row.Workbench.ParentId == row.Prefab.ParentId && _byFile.TryGetValue(row.FileId, out parent) &&
                    (parent.IsPlainRect && parent.SafeForStructure || parent.IsLogicalRootStretch);
            }

            private IReadOnlyList<PsdSyncEntry> Match(int parentId)
            {
                if (!TryGetParent(parentId, out var parent)) return null;
                var planned = PlannedChildren(parentId).OrderBy(row => row.Workbench.Order).ToArray();
                return planned.Length == parent.Children.Count && planned.Select((row, index) =>
                {
                    var pair = _imageGroups.TryGetValue(row.LayerId, out var alias) ? _read.ByLayer[alias.HostLayerId] : row;
                    return row.Workbench.Order == index && pair.Prefab?.ParentId == parentId && pair.Prefab.Order == index &&
                        pair.FileId != 0 && pair.FileId == parent.Children[index].FileId;
                }).All(matches => matches)
                    ? planned : null;
            }
        }

        internal static bool PositionFramesMatch(IReadOnlyList<PsdSyncEntry> rows, PsdSyncEntry entry)
            => rows is PrefabSyncReadResult read && read.PositionFramesMatch(entry);

        internal static Vector2 LocalPosition(PsdSyncValues value) => new Vector2(value.X, value.Y);
        private static string CanvasPosition(Vector2 value) => string.Format(System.Globalization.CultureInfo.InvariantCulture,
            "画布：{0:R}, {1:R}", value.x, value.y);

        public static IReadOnlyList<PsdSyncEntry> Read(PsdDocumentSnapshot document, PsdPrefabPlan plan,
            string prefabPath, IReadOnlyList<PsdSyncEntry> mapping, IReadOnlyList<PsdSyncPrefabObject> history = null,
            long contentFileId = 0)
        {
            if (document == null) throw new ArgumentNullException(nameof(document));
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (mapping == null) throw new ArgumentNullException(nameof(mapping));
            if (document.AssetGuid != plan.AssetGuid) throw new ArgumentException("文档与导出计划不属于同一 PSD。");
            var snapshot = PrefabSyncAssetSnapshot.Capture(prefabPath);
            var map = UniqueMapping(mapping);
            var plans = plan.Nodes.ToDictionary(n => n.Id);
            var fileLayers = map.Values.Where(e => e.FileId != 0).ToDictionary(e => e.FileId, e => e.LayerId);
            snapshot.ContentFileId = contentFileId;
            if (contentFileId != 0)
                snapshot.LegacyContentFileId = contentFileId;
            else if (history != null)
                snapshot.LegacyContentFileId = snapshot.FileId(FindLegacyContent(snapshot, fileLayers.Keys, history));
            var rawOrder = document.Nodes.Reverse().GroupBy(n => n.ParentId)
                .SelectMany(group => group.Select((node, index) => new { node.Id, Index = index }))
                .ToDictionary(item => item.Id, item => item.Index);
            var entries = new List<PsdSyncEntry>();
            foreach (int id in document.Nodes.Select(n => n.Id).Concat(plans.Keys).Concat(map.Keys).Distinct().OrderBy(id => id))
            {
                map.TryGetValue(id, out var registered);
                plans.TryGetValue(id, out var planned);
                long fileId = registered?.FileId ?? 0;
                Transform target = snapshot.Find(fileId);
                entries.Add(new PsdSyncEntry
                {
                    LayerId = id, FileId = fileId,
                    BaselineFields = registered?.BaselineFields ?? 0,
                    PsdPreferredFields = registered?.PsdPreferredFields ?? 0,
                    Psd = RawValues(document, document.Find(id), rawOrder),
                    Workbench = planned == null ? null : PlanValues(planned),
                    Prefab = target == null ? null : PrefabValues(target, fileLayers, snapshot)
                });
            }
            snapshot.EnsureUnchanged();
            return new PrefabSyncReadResult(entries, snapshot, new Vector2(plan.Width, plan.Height),
                plan.Nodes.Where(node => node.IsScrollList).Select(node => node.Id));
        }

        public static IReadOnlyList<PsdSyncEntry> Suggest(PsdDocumentSnapshot document, PsdPrefabPlan plan, string prefabPath,
            PsdPrefabSyncVersion version = null)
        {
            if (document == null) throw new ArgumentNullException(nameof(document));
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            var snapshot = PrefabSyncAssetSnapshot.Capture(prefabPath);
            var mapping = new List<PsdSyncEntry>();
            var resolved = new Dictionary<int, Transform>();
            var history = (IReadOnlyList<PsdSyncPrefabObject>)version?.ObjectsAtExport ?? Array.Empty<PsdSyncPrefabObject>();
            long contentId = version?.ContentFileId ?? 0;
            Transform plannedRoot = contentId != 0
                ? PsdPrefabContentScope.Find(snapshot.Root, snapshot.Find(contentId))
                : FindLegacyContent(snapshot, version?.Entries.Select(entry => entry.FileId) ?? Enumerable.Empty<long>(), history) ?? snapshot.Root;
            var groups = plan.Nodes.GroupBy(n => n.ParentId).ToArray();
            var pending = new HashSet<int>(plan.Nodes.Select(n => n.Id));
            // 只有逐级唯一、同语义名且顺序一致的结构路径才提出建议；不做全局同名搜索。
            while (pending.Count > 0)
            {
                bool advanced = false;
                foreach (var node in plan.Nodes.Where(n => pending.Contains(n.Id)).ToArray())
                {
                    if (node.ParentId.HasValue && pending.Contains(node.ParentId.Value)) continue;
                    Transform parent = node.ParentId.HasValue
                        ? (resolved.TryGetValue(node.ParentId.Value, out var ancestor) ? ancestor : null) : plannedRoot;
                    Transform match = null;
                    if (contentId != 0 && plannedRoot != null && node.Id < 0 && !node.ParentId.HasValue &&
                        version.Entries.Any(entry => entry.LayerId == node.Id && entry.FileId == contentId))
                        match = plannedRoot;
                    string name = Semantic(node.Name);
                    bool uniquePlan = groups.Single(g => g.Key == node.ParentId).Count(n => Semantic(n.Name) == name) == 1;
                    if (match == null && parent != null && uniquePlan)
                    {
                        var candidates = parent.Cast<Transform>().Where(t => Semantic(t.name) == name).ToArray();
                        if (candidates.Length == 1 && candidates[0].GetSiblingIndex() == node.SiblingIndex)
                            match = candidates[0];
                    }
                    long file = match == null ? 0 : snapshot.FileId(match);
                    if (file != 0) resolved[node.Id] = match;
                    mapping.Add(new PsdSyncEntry { LayerId = node.Id, FileId = file, BaselineFields = 0 });
                    pending.Remove(node.Id);
                    advanced = true;
                }
                if (!advanced) throw new InvalidOperationException("导出计划层级无效。");
            }
            return Read(document, plan, prefabPath, mapping, history, contentId);
        }

        public static IReadOnlyList<PsdSyncEntry> CaptureExport(PsdPrefabPlan plan, string prefabPath,
            IReadOnlyDictionary<int, int[]> objectPaths, long contentFileId = 0)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            if (objectPaths == null) throw new ArgumentNullException(nameof(objectPaths));
            var snapshot = PrefabSyncAssetSnapshot.Capture(prefabPath);
            snapshot.ContentFileId = contentFileId;
            if (contentFileId != 0) snapshot.LegacyContentFileId = contentFileId;
            var mapping = new List<PsdSyncEntry>();
            var replaced = ReplacedLayers(plan);
            foreach (var node in plan.Nodes)
            {
                if (!objectPaths.TryGetValue(node.Id, out var path) || path == null)
                {
                    // 复用源的原对象会被嵌套实例替换；缺失正式路径时保持未配对，绝不按名字补猜。
                    if (replaced.Contains(node.Id)) continue;
                    throw new InvalidOperationException("正式导出缺少图层对象路径：" + node.Id);
                }
                Transform target = PrefabSyncAssetSnapshot.Project(snapshot.Root, path);
                if (contentFileId != 0 && target != null)
                {
                    var wrapper = snapshot.Find(contentFileId);
                    if (wrapper == null || target == wrapper || !target.IsChildOf(wrapper))
                        throw new InvalidOperationException("正式图层超出了登记的画布容器。");
                }
                long file = target == null ? 0 : snapshot.FileId(target);
                if (file == 0)
                {
                    if (replaced.Contains(node.Id)) continue;
                    throw new InvalidOperationException("正式导出对象缺少当前 Prefab 的持久 fileID：" + node.Id);
                }
                mapping.Add(new PsdSyncEntry { LayerId = node.Id, FileId = file });
            }
            UniqueMapping(mapping);
            var fileLayers = mapping.ToDictionary(e => e.FileId, e => e.LayerId);
            foreach (var entry in mapping)
            {
                var node = plan.Nodes.Single(n => n.Id == entry.LayerId);
                entry.Workbench = PlanValues(node);
                // 正式导出调用者在登记前补入真实 PSD 原值；这里不能把计划值伪装成原始 PSD。
                entry.Psd = null;
                entry.Prefab = PrefabValues(snapshot.Find(entry.FileId), fileLayers, snapshot);
            }
            snapshot.EnsureUnchanged();
            return new PrefabSyncReadResult(mapping, snapshot, new Vector2(plan.Width, plan.Height),
                plan.Nodes.Where(node => node.IsScrollList).Select(node => node.Id));
        }

        internal static HashSet<int> ReplacedLayers(PsdPrefabPlan plan)
        {
            var replaced = new HashSet<int>();
            if (plan.PrefabReuse.Sources.Count == 0 && plan.PrefabReuse.References.Count == 0) return replaced;
            // 计划按父先子后的顺序排列；嵌套实例自己及其后代没有主 Prefab 可写对象。
            foreach (var node in plan.Nodes)
                if (plan.PrefabReuse.Sources.ContainsKey(node.Id) || plan.PrefabReuse.References.ContainsKey(node.Id) ||
                    (node.ParentId.HasValue && replaced.Contains(node.ParentId.Value)))
                    replaced.Add(node.Id);
            return replaced;
        }

        internal static PsdSyncValues PrefabValues(Transform target, IReadOnlyDictionary<long, int> fileLayers,
            PrefabSyncAssetSnapshot snapshot)
        {
            int parent = 0;
            if (target.parent != null && target.parent != snapshot.Root &&
                !fileLayers.TryGetValue(snapshot.FileId(target.parent), out parent))
            {
                // 审核有历史时仅认可已验证的旧容器；无历史的底层旧快照调用保留原坐标约定。
                bool legacy = snapshot.LegacyContentFileId.HasValue
                    ? snapshot.LegacyContentFileId.Value != 0 && snapshot.FileId(target.parent) == snapshot.LegacyContentFileId.Value
                    : target.parent.parent == snapshot.Root && target.parent.name == "Content" &&
                      snapshot.Root.Cast<Transform>().Count(t => t.name == "Content") == 1;
                parent = legacy ? 0 : int.MinValue;
            }
            if (snapshot.ContentFileId != 0)
            {
                var content = PsdPrefabContentScope.Find(snapshot.Root, snapshot.Find(snapshot.ContentFileId));
                if (content == null || target != content && !target.IsChildOf(content)) parent = int.MinValue;
            }
            bool position = CanPosition(target);
            var rect = target as RectTransform;
            return new PsdSyncValues
            {
                Name = target.name, Visible = target.gameObject.activeSelf,
                HasPosition = position, X = position ? rect.anchoredPosition.x : 0, Y = position ? rect.anchoredPosition.y : 0,
                ParentId = parent, Order = target.GetSiblingIndex()
            };
        }

        private static Transform FindLegacyContent(PrefabSyncAssetSnapshot snapshot, IEnumerable<long> paired,
            IReadOnlyList<PsdSyncPrefabObject> history)
        {
            var children = snapshot.Root.Cast<Transform>().Where(child => child.name == "Content").ToArray();
            if (children.Length != 1 || !IsCanonicalContent(children[0], snapshot.Root)) return null;
            var child = children[0];
            long id = snapshot.FileId(child);
            if (id == 0 || paired.Contains(id)) return null;
            var recorded = history.Where(item => item != null && item.FileId == id).Take(2).ToArray();
            return recorded.Length == 1 && SameBelowShell(recorded[0].HierarchyPath, snapshot.Root.name + "/" + child.name) ? child : null;
        }

        internal static bool SameBelowShell(string left, string right)
        {
            if (left == null || right == null) return false;
            int a = left.IndexOf('/'), b = right.IndexOf('/');
            return a < 0 || b < 0 ? a == b :
                string.Equals(left.Substring(a), right.Substring(b), StringComparison.Ordinal);
        }

        public static int? ResolveWorkbenchCanvasAlias(string prefabGuid, long contentId,
            PsdWorkbenchStructureState structure, PsdDocumentSnapshot document, string rebuiltAliasKey = null)
        {
            if (structure == null || document == null || string.IsNullOrEmpty(prefabGuid)) return null;
            var path = AssetDatabase.GUIDToAssetPath(prefabGuid);
            if (string.IsNullOrEmpty(path) || !File.Exists(path) || structure.Groups.Count == 0 ||
                !string.Equals(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets),
                    prefabGuid, StringComparison.OrdinalIgnoreCase)) return null;
            var snapshot = PrefabSyncAssetSnapshot.Capture(path);
            if (!string.IsNullOrEmpty(rebuiltAliasKey))
            {
                if (contentId == 0 || PsdPrefabContentScope.Find(snapshot.Root, snapshot.Find(contentId)) == null) return null;
                var projected = structure.Groups.Where(group => group != null && group.Key == rebuiltAliasKey &&
                    IsCanvasAliasShape(document, group.Id)).Take(2).ToArray();
                return projected.Length == 1 ? projected[0].Id : (int?)null;
            }
            var candidates = structure.Groups.Where(group => group != null &&
                string.Equals(group.PrefabGuid, prefabGuid, StringComparison.OrdinalIgnoreCase) &&
                document.Find(group.Id) is { IsGroup: true, ParentId: null } &&
                (contentId == 0 ? group.Name == PsdCanvasContentProjection.ContentName : group.FileId == contentId))
                .Where(group => contentId == 0 ?
                    (IsLogicalRootStretch(snapshot.Find(group.FileId), snapshot.Root) ||
                    IsCanonicalContent(snapshot.Find(group.FileId), snapshot.Root)) :
                    PsdPrefabContentScope.Find(snapshot.Root, snapshot.Find(group.FileId)) != null).Take(2).ToArray();
            return candidates.Length == 1 ? candidates[0].Id : (int?)null;
        }

        // 缺失主资产不读磁盘，也不按 Content 名称推断。使用正式登记的容器身份与工作台结构的唯一交集。
        internal static PsdWorkbenchStructureGroup ResolveMissingCanvasAlias(PsdPrefabSyncVersion previous,
            PsdWorkbenchStructureState structure, PsdDocumentSnapshot effective)
        {
            if (previous == null || previous.ContentFileId == 0 || structure == null || effective == null) return null;
            var candidates = structure.Groups.Where(group => group != null && IsCanvasAliasShape(effective, group.Id) &&
                (!string.IsNullOrEmpty(previous.CanvasAliasGroupKey)
                    ? group.Key == previous.CanvasAliasGroupKey
                    : group.FileId == previous.ContentFileId &&
                      string.Equals(group.PrefabGuid, previous.PrefabGuid, StringComparison.OrdinalIgnoreCase)))
                .Take(2).ToArray();
            return candidates.Length == 1 ? candidates[0] : null;
        }

        private static bool IsCanvasAliasShape(PsdDocumentSnapshot document, int id)
            => id < 0 && document.Find(id) is { IsGroup: true, ParentId: null, Flatten: false };

        private static bool IsCanonicalContent(Transform target, Transform root)
            => target != null && target.parent == root && target.name == "Content" && target is RectTransform rect &&
                target.GetComponents<Component>().Length == 1 && CanPosition(target) && rect.anchoredPosition == Vector2.zero &&
                root.TryGetComponent<Canvas>(out _) && root.TryGetComponent<UnityEngine.UI.CanvasScaler>(out var scaler) &&
                rect.sizeDelta == scaler.referenceResolution && root.Cast<Transform>().Count(child => child.name == "Content") == 1;

        internal static bool CanPosition(Transform transform)
        {
            var rect = transform as RectTransform;
            if (rect == null || !(rect.parent is RectTransform) || rect.drivenByObject != null ||
                rect.anchorMin != Vector2.one * 0.5f || rect.anchorMax != Vector2.one * 0.5f ||
                rect.pivot != Vector2.one * 0.5f || rect.localRotation != Quaternion.identity ||
                rect.localScale != Vector3.one || rect.anchoredPosition3D.z != 0 ||
                !Finite(rect.anchoredPosition.x) || !Finite(rect.anchoredPosition.y)) return false;
            var group = rect.parent.GetComponent<UnityEngine.UI.LayoutGroup>();
            if (group != null && group.enabled) return false;
            var fitter = rect.GetComponent<UnityEngine.UI.ContentSizeFitter>();
            var aspect = rect.GetComponent<UnityEngine.UI.AspectRatioFitter>();
            return (fitter == null || !fitter.enabled) && (aspect == null || !aspect.enabled);
        }

        internal static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);

        internal static bool IsLogicalRootStretch(Transform target, Transform root)
        {
            return PsdPrefabContentScope.IsSafeContainer(target, root) && root is RectTransform &&
                target is RectTransform rect && rect.anchorMin.Equals(Vector2.zero) && rect.anchorMax.Equals(Vector2.one) &&
                rect.offsetMin.Equals(Vector2.zero) && rect.offsetMax.Equals(Vector2.zero) &&
                rect.pivot.Equals(Vector2.one * 0.5f);
        }

        internal static bool TryPrefabPositionOrigin(Transform target, Transform root, Vector2 canvasSize, out Vector2 origin)
        {
            origin = Vector2.zero;
            if (target == null || !CanPosition(target) || !(root is RectTransform rootRect) ||
                !rootRect.pivot.Equals(Vector2.one * 0.5f) || !rootRect.rect.size.Equals(canvasSize))
                return false;
            for (var cursor = target.parent; cursor != root; cursor = cursor.parent)
            {
                if (cursor == null || PrefabUtility.IsPartOfPrefabInstance(cursor.gameObject)) return false;
                if (IsLogicalRootStretch(cursor, root)) continue;
                if (!CanPosition(cursor)) return false;
                origin += ((RectTransform)cursor).anchoredPosition;
            }
            return Finite(origin.x) && Finite(origin.y);
        }

        private static PsdSyncValues PlanValues(PsdPrefabNode node) => new PsdSyncValues
        {
            Name = node.Name, Visible = node.ActiveSelf, HasPosition = Finite(node.LocalX) && Finite(node.LocalY),
            X = node.LocalX, Y = node.LocalY, ParentId = node.ParentId ?? 0, Order = node.SiblingIndex
        };

        private static PsdSyncValues RawValues(PsdDocumentSnapshot document, PsdNode node, IDictionary<int, int> order)
        {
            if (node == null) return null;
            var bounds = document.GetBounds(node.Id);
            if (!bounds.IsValid) bounds = node.Bounds;
            var parent = node.ParentId.HasValue ? document.GetBounds(node.ParentId.Value)
                : new PixelRect(0, 0, document.Width, document.Height);
            if (!parent.IsValid && node.ParentId.HasValue) parent = document.Find(node.ParentId.Value).Bounds;
            float x = bounds.X + bounds.Width / 2 - parent.X - parent.Width / 2;
            float y = parent.Y + parent.Height / 2 - bounds.Y - bounds.Height / 2;
            return new PsdSyncValues
            {
                Name = node.Name, Visible = node.IsVisible, HasPosition = bounds.IsValid && parent.IsValid && Finite(x) && Finite(y),
                X = x, Y = y, ParentId = node.ParentId ?? 0, Order = order[node.Id]
            };
        }

        private static Dictionary<int, PsdSyncEntry> UniqueMapping(IEnumerable<PsdSyncEntry> mapping)
        {
            var result = new Dictionary<int, PsdSyncEntry>();
            var files = new HashSet<long>();
            foreach (var entry in mapping)
            {
                if (entry == null || result.ContainsKey(entry.LayerId) ||
                    (entry.FileId != 0 && !files.Add(entry.FileId))) throw new ArgumentException("图层或 fileID 配对重复。");
                result.Add(entry.LayerId, entry);
            }
            return result;
        }

        public sealed class HierarchyNode
        {
            public string Name { get; }
            public long FileId { get; }
            public IReadOnlyList<HierarchyNode> Children { get; }
            public string Path { get; }
            public bool IsPlainRect { get; }
            public bool IsExportContent { get; }
            public bool HasCanonicalTextOffset { get; }
            public bool SafeForStructure { get; }
            internal bool IsStretched { get; }
            internal bool IsLogicalRootStretch { get; }

            internal HierarchyNode(string name, long fileId, string path, bool plainRect,
                bool exportContent, bool canonicalTextOffset, bool safeForStructure, bool stretched,
                bool logicalRootStretch, HierarchyNode[] children)
            {
                Name = name;
                FileId = fileId;
                Path = path;
                IsPlainRect = plainRect;
                IsExportContent = exportContent;
                HasCanonicalTextOffset = canonicalTextOffset;
                SafeForStructure = safeForStructure;
                IsStretched = stretched;
                IsLogicalRootStretch = logicalRootStretch;
                Children = Array.AsReadOnly(children);
            }
        }

        public static HierarchyNode ReadHierarchy(IReadOnlyList<PsdSyncEntry> entries)
        {
            if (!(entries is PrefabSyncReadResult read))
                throw new ArgumentException("需要读取器的原始审核快照。", nameof(entries));
            var snapshot = read.Snapshot;
            HierarchyNode Build(Transform target, string parentPath)
            {
                string path = parentPath == null ? target.name : parentPath + "/" + target.name;
                var components = target.GetComponents<Component>();
                bool rectOnly = target is RectTransform && components.Length == 1;
                var text = target.GetComponent<TMPro.TextMeshProUGUI>();
                bool textOnly = target.childCount == 0 && text != null &&
                    (components.Length == 3 || components.Length == 4 && components.Any(IsTextVisualModifier)) &&
                    components.All(component => component == target || component == text || component is CanvasRenderer || IsTextVisualModifier(component)) &&
                    target.GetComponent<CanvasRenderer>() != null && text.margin == Vector4.zero &&
                    (text.alignment == TMPro.TextAlignmentOptions.BaselineLeft || text.alignment == TMPro.TextAlignmentOptions.Baseline);
                bool centered = CanPosition(target);
                var rect = target as RectTransform;
                bool textOffset = textOnly && centered &&
                    rect.sizeDelta == ((RectTransform)target.parent).sizeDelta;
                bool content = IsCanonicalContent(target, snapshot.Root);
                bool nested = PrefabUtility.IsPartOfPrefabInstance(target.gameObject);
                bool safe = centered && !nested &&
                    components.All(component => component is RectTransform || component is TMPro.TextMeshProUGUI ||
                        component is UnityEngine.UI.Image || component is CanvasRenderer || IsTextVisualModifier(component));
                bool stretched = rect != null && !rect.anchorMin.Equals(rect.anchorMax);
                bool logicalStretch = IsLogicalRootStretch(target, snapshot.Root);
                return new HierarchyNode(target.name, snapshot.FileId(target), path, rectOnly, content, textOffset, safe, stretched, logicalStretch,
                    target.Cast<Transform>().Select(child => Build(child, path)).ToArray());
            }
            var root = Build(snapshot.Root, null);
            snapshot.EnsureUnchanged();
            return root;
        }

        public static IReadOnlyList<PsdSyncPrefabObject> PrefabObjects(IReadOnlyList<PsdSyncEntry> entries)
        {
            if (!(entries is PrefabSyncReadResult read))
                throw new ArgumentException("需要读取器的原始审核快照。", nameof(entries));
            read.Snapshot.EnsureUnchanged();
            return read.Snapshot.Paths.Select(pair =>
            {
                Transform target = read.Snapshot.Find(pair.Key);
                var names = new Stack<string>();
                for (var cursor = target; cursor != null; cursor = cursor.parent) names.Push(cursor.name);
                return new PsdSyncPrefabObject { FileId = pair.Key, HierarchyPath = string.Join("/", names) };
            }).ToArray();
        }

        public static IReadOnlyList<string> PrefabOnlyTopology(IReadOnlyList<PsdSyncEntry> entries,
            IReadOnlyList<PsdSyncPrefabObject> baseline)
        {
            if (baseline == null || baseline.Count == 0) return Array.Empty<string>();
            var paired = entries.Where(entry => entry.FileId != 0).Select(entry => entry.FileId).ToHashSet();
            var current = PrefabObjects(entries);
            var knownIds = baseline.Select(item => item.FileId).ToHashSet();
            var currentIds = current.Select(item => item.FileId).ToHashSet();
            var reviewedWrappers = (entries as PrefabSyncReadResult)?.ReviewedWrapperIds(baseline);
            var snapshot = (entries as PrefabSyncReadResult)?.Snapshot;
            long contentId = snapshot?.ContentFileId ?? 0;
            string historicalRoot = baseline.FirstOrDefault(item => item.FileId == contentId)?.HierarchyPath;
            bool InContent(long id, string path, bool live)
            {
                if (contentId == 0) return true;
                if (id == contentId) return false;
                if (live) return snapshot.Find(contentId) is Transform owner && snapshot.Find(id) is Transform target && target.IsChildOf(owner);
                return historicalRoot != null && path?.StartsWith(historicalRoot + "/", StringComparison.Ordinal) == true;
            }
            return current.Where(item => InContent(item.FileId, item.HierarchyPath, true) &&
                    !knownIds.Contains(item.FileId) && !paired.Contains(item.FileId))
                .Select(item => $"新增 · {item.HierarchyPath} · fileID {item.FileId}")
                .Concat(baseline.Where(item => InContent(item.FileId, item.HierarchyPath, false) &&
                        !currentIds.Contains(item.FileId) && !paired.Contains(item.FileId) && reviewedWrappers?.Contains(item.FileId) != true)
                    .Select(item => $"删除 · {item.HierarchyPath} · fileID {item.FileId}")).ToArray();
        }

        private static string Semantic(string name)
            => PsdComponentPrefixRules.TrySplitName(name, out _, out var semantic) ? semantic : name;
    }

    // 审核列表携带读取时的磁盘版本；调用方复制成普通列表后必须重新读取，不能绕过版本门禁。
    internal sealed class PrefabSyncReadResult : ReadOnlyCollection<PsdSyncEntry>
    {
        internal readonly PrefabSyncAssetSnapshot Snapshot;
        internal readonly IReadOnlyDictionary<int, PsdSyncEntry> ByLayer;
        private readonly Vector2 _canvasSize;
        internal Vector2 CanvasSize => _canvasSize;
        internal readonly HashSet<int> ScrollListLayerIds;
        internal readonly Dictionary<int, PsdKeptPrefabPosition> KeepPositionCandidates = new();
        private IReadOnlyList<PsdSyncPrefabObject> _reviewedHistory;
        private IReadOnlyCollection<long> _reviewedWrapperIds;

        // 共享同一次只读审核的模板分类；没有走审核的严格资产检查仍看到完整物理拓扑。
        internal void SetReviewedWrapperIds(IReadOnlyList<PsdSyncPrefabObject> history, IReadOnlyCollection<long> ids)
        {
            _reviewedHistory = history;
            _reviewedWrapperIds = ids;
        }

        internal IReadOnlyCollection<long> ReviewedWrapperIds(IReadOnlyList<PsdSyncPrefabObject> history)
            => ReferenceEquals(history, _reviewedHistory) ? _reviewedWrapperIds : null;

        private readonly string _entriesJson;
        internal PrefabSyncReadResult(IList<PsdSyncEntry> entries, PrefabSyncAssetSnapshot snapshot, Vector2 canvasSize,
            IEnumerable<int> scrollListLayerIds = null) : base(entries)
        {
            Snapshot = snapshot;
            ByLayer = entries.ToDictionary(entry => entry.LayerId);
            _canvasSize = canvasSize;
            ScrollListLayerIds = new HashSet<int>(scrollListLayerIds ?? Enumerable.Empty<int>());
            _entriesJson = string.Join("\n", entries.Select(JsonUtility.ToJson));
        }

        private static bool Known(PsdSyncValues value)
            => value != null && value.HasPosition && PsdPrefabSyncSnapshotReader.Finite(value.X) &&
                PsdPrefabSyncSnapshotReader.Finite(value.Y);

        private bool TrySourceOrigin(PsdSyncValues values, bool raw, out Vector2 result)
        {
            result = Vector2.zero;
            if (!Known(values)) return false;
            var seen = new HashSet<int>();
            for (int id = values.ParentId; id != 0;)
            {
                if (!seen.Add(id) || !ByLayer.TryGetValue(id, out var parent)) return false;
                var parentValues = raw ? parent.Psd : parent.Workbench;
                if (!Known(parentValues)) return false;
                result += PsdPrefabSyncSnapshotReader.LocalPosition(parentValues);
                id = parentValues.ParentId;
            }
            return PsdPrefabSyncSnapshotReader.Finite(result.x) && PsdPrefabSyncSnapshotReader.Finite(result.y);
        }

        internal bool TryContentPositions(PsdSyncEntry entry, out Vector2 psd, out Vector2 workbench, out Vector2 prefab)
        {
            psd = workbench = prefab = Vector2.zero;
            if (entry?.Prefab == null || entry.Workbench?.ParentId != entry.Prefab.ParentId ||
                entry.Prefab.ParentId == int.MinValue) return false;
            var content = PsdPrefabContentScope.Find(Snapshot.Root, Snapshot.Find(Snapshot.ContentFileId));
            if (!PsdPrefabContentScope.IsSafeContainer(content, Snapshot.Root) ||
                !PsdPrefabContentScope.TryCanvasRect(content, Snapshot.Root, _canvasSize, out _) ||
                !TrySourceOrigin(entry.Psd, true, out var s) ||
                !TrySourceOrigin(entry.Workbench, false, out var w) ||
                !PsdPrefabContentScope.TryCenterWithFullCanvasContent(Snapshot.Find(entry.FileId), content, _canvasSize, out prefab))
                return false;
            psd = s + PsdPrefabSyncSnapshotReader.LocalPosition(entry.Psd);
            workbench = w + PsdPrefabSyncSnapshotReader.LocalPosition(entry.Workbench);
            return true;
        }

        internal bool TryPositionOrigins(PsdSyncEntry entry, out Vector2 psd, out Vector2 workbench, out Vector2 prefab,
            PrefabSyncAssetSnapshot fresh = null, bool compareDifferentParents = false)
        {
            psd = workbench = prefab = Vector2.zero;
            var snapshot = fresh ?? Snapshot;
            return entry != null && Known(entry.Prefab) && Known(entry.Workbench) &&
                (compareDifferentParents || entry.Workbench.ParentId == entry.Prefab.ParentId) && entry.Prefab.ParentId != int.MinValue &&
                TrySourceOrigin(entry.Psd, true, out psd) && TrySourceOrigin(entry.Workbench, false, out workbench) &&
                PsdPrefabSyncSnapshotReader.TryPrefabPositionOrigin(snapshot.Find(entry.FileId), snapshot.Root, _canvasSize, out prefab);
        }

        internal bool PositionFramesMatch(PsdSyncEntry entry, PrefabSyncAssetSnapshot fresh = null)
            => TryPositionOrigins(entry, out var psd, out var workbench, out var prefab, fresh) &&
                entry.Psd.ParentId == entry.Prefab.ParentId &&
                psd.Equals(prefab) && workbench.Equals(prefab);
        internal void EnsureEntriesUnchanged()
        {
            if (_entriesJson != string.Join("\n", this.Select(JsonUtility.ToJson)))
                throw new InvalidOperationException("审核快照内容已被修改，请重新读取。");
        }
    }

    internal sealed class PrefabSyncAssetSnapshot
    {
        internal string Path, Guid, Identities;
        internal byte[] Bytes, Meta;
        internal Transform Root;
        internal long? LegacyContentFileId;
        internal long ContentFileId;
        internal bool InContent(long fileId)
        {
            if (ContentFileId == 0) return true;
            var content = PsdPrefabContentScope.Find(Root, Find(ContentFileId));
            var target = Find(fileId);
            return content != null && target != null && target != content && target.IsChildOf(content);
        }
        internal readonly Dictionary<long, int[]> Paths = new Dictionary<long, int[]>();
        private readonly Dictionary<Transform, long> _ids = new Dictionary<Transform, long>();

        internal static PrefabSyncAssetSnapshot Capture(string path)
        {
            if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/", StringComparison.Ordinal) ||
                path.Contains("..") || !path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) || !File.Exists(path))
                throw new ArgumentException("需要项目内已保存的 Prefab 路径。", nameof(path));
            var snapshot = new PrefabSyncAssetSnapshot
            {
                Path = path, Guid = AssetDatabase.AssetPathToGUID(path), Bytes = File.ReadAllBytes(path),
                Meta = File.ReadAllBytes(path + ".meta")
            };
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (prefab == null || string.IsNullOrEmpty(snapshot.Guid)) throw new IOException("无法读取 Prefab：" + path);
            snapshot.Root = prefab.transform;
            void Walk(Transform current, int[] indices)
            {
                if (EditorUtility.IsDirty(current.gameObject) || current.GetComponents<Component>().Any(c => c != null && EditorUtility.IsDirty(c)))
                    throw new InvalidOperationException("Prefab 持久资产有未保存修改，请先处理后再审核。");
                if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(current.gameObject, out string guid, out long id) &&
                    guid == snapshot.Guid && id != 0)
                {
                    if (snapshot.Paths.ContainsKey(id)) throw new InvalidOperationException("Prefab 包含重复的对象身份。");
                    snapshot.Paths.Add(id, indices);
                    snapshot._ids.Add(current, id);
                }
                for (int i = 0; i < current.childCount; i++) Walk(current.GetChild(i), indices.Concat(new[] { i }).ToArray());
            }
            Walk(snapshot.Root, Array.Empty<int>());
            snapshot.Identities = PsdPrefabSyncPatcher.PersistentIdentities(snapshot.Root);
            snapshot.EnsureUnchanged();
            return snapshot;
        }

        internal long FileId(Transform transform)
            => transform != null && _ids.TryGetValue(transform, out long id) ? id : 0;
        internal Transform Find(long fileId)
            => fileId != 0 && Paths.TryGetValue(fileId, out var path) ? Project(Root, path) : null;
        internal void EnsureUnchanged()
        {
            if (!File.Exists(Path) || !File.Exists(Path + ".meta") || AssetDatabase.AssetPathToGUID(Path) != Guid ||
                !Bytes.SequenceEqual(File.ReadAllBytes(Path)) || !Meta.SequenceEqual(File.ReadAllBytes(Path + ".meta")))
                throw new InvalidOperationException("Prefab 或其身份在审核后已改变，请重新读取。");
        }
        internal static Transform Project(Transform root, IReadOnlyList<int> path)
        {
            Transform current = root;
            foreach (int index in path)
            {
                if (current == null || index < 0 || index >= current.childCount) return null;
                current = current.GetChild(index);
            }
            return current;
        }
    }
}
