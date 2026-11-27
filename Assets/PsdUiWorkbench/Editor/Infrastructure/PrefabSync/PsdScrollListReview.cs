using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEngine;
using UnityEngine.UI;

namespace PsdUiWorkbench.Infrastructure
{
    // 正式生成凭据与只读审核集中于此；不改写快照中的父级、局部坐标或 Patcher 的写入条件。
    internal static class PsdScrollListReview
    {
        internal static List<PsdSyncScrollList> Capture(PsdPrefabPlan plan, PrefabSyncReadResult read)
        {
            var result = new List<PsdSyncScrollList>();
            var business = read.Where(row => row.FileId != 0).Select(row => row.FileId).ToHashSet();
            var replaced = PsdPrefabSyncSnapshotReader.ReplacedLayers(plan);
            foreach (var node in plan.Nodes.Where(node => node.IsScrollList))
            {
                if (!read.ByLayer.TryGetValue(node.Id, out var row) || row.FileId == 0)
                {
                    if (!replaced.Contains(node.Id)) throw new InvalidOperationException("正式滚动列表缺少持久身份。");
                    continue; // 复用内部没有主 Prefab 的稳定 fileID，不猜测或阻断原有导出。
                }
                var root = read.Snapshot.Find(row.FileId);
                var scroll = root == null ? null : root.GetComponent<ScrollRect>();
                if (scroll == null || scroll.viewport == null || scroll.content == null ||
                    scroll.viewport.parent != root || scroll.content.parent != scroll.viewport)
                    throw new InvalidOperationException("正式滚动列表缺少已核实的 viewport/content 引用。");
                var children = plan.Nodes.Where(child => child.ParentId == node.Id).OrderBy(child => child.SiblingIndex).ToArray();
                if (children.Any(child => read.ByLayer.TryGetValue(child.Id, out var pair) && pair.FileId != 0 &&
                        read.Snapshot.Find(pair.FileId)?.parent != scroll.content))
                    throw new InvalidOperationException("正式滚动列表的业务子节点不在已核实的 Content 中。");
                var wrappers = new List<long>();
                void Visit(Transform target)
                {
                    long id = read.Snapshot.FileId(target);
                    if (business.Contains(id)) return;
                    if (id == 0) throw new InvalidOperationException("正式滚动列表包装缺少持久身份。");
                    wrappers.Add(id);
                    if (target == scroll.content) return; // Content 的后代都是业务，不把未配对的嵌套实例登记成包装。
                    foreach (Transform child in target) Visit(child);
                }
                foreach (Transform child in root) Visit(child);
                var rule = new PsdSyncScrollList
                {
                    GroupLayerId = node.Id, RootFileId = row.FileId,
                    ViewportFileId = read.Snapshot.FileId(scroll.viewport), ContentFileId = read.Snapshot.FileId(scroll.content),
                    ChildLayerIds = children.Select(child => child.Id).ToArray(),
                    ChildFileIds = children.Select(child => read.ByLayer.TryGetValue(child.Id, out var pair) ? pair.FileId : 0).ToArray(),
                    WrapperFileIds = wrappers.OrderBy(id => id).ToArray()
                };
                rule.ChildPositions = rule.ChildFileIds.Select(id => read.Snapshot.Find(id) is RectTransform rect
                    ? rect.anchoredPosition : Vector2.zero).ToArray();
                rule.ChildLayoutStamps = rule.ChildFileIds.Select(id => ChildLayout(read.Snapshot.Find(id) as RectTransform)).ToArray();
                rule.TemplateStamp = TemplateStamp(rule, read.Snapshot);
                if (rule.ViewportFileId == 0 || rule.ContentFileId == 0 || string.IsNullOrEmpty(rule.TemplateStamp))
                    throw new InvalidOperationException("不能核实正式滚动列表模板。");
                result.Add(rule);
            }
            read.Snapshot.EnsureUnchanged();
            return result;
        }

        private static bool HasReceipt(PsdSyncScrollList rule, PsdPrefabSyncVersion version, PrefabSyncReadResult read)
        {
            if (rule == null || rule.WrapperFileIds == null || string.IsNullOrEmpty(rule.TemplateStamp) ||
                !string.Equals(version.PrefabGuid, read.Snapshot.Guid, StringComparison.OrdinalIgnoreCase) ||
                !read.ByLayer.TryGetValue(rule.GroupLayerId, out var row) || row.FileId != rule.RootFileId)
                return false;
            var history = (version.ObjectsAtExport ?? new List<PsdSyncPrefabObject>()).Where(item => item != null)
                .ToLookup(item => item.FileId, item => item.HierarchyPath);
            string rootPath = history[rule.RootFileId].Count() == 1 ? history[rule.RootFileId].First() : null;
            var business = read.Where(item => item.FileId != 0).Select(item => item.FileId).ToHashSet();
            return !string.IsNullOrEmpty(rootPath) && rule.WrapperFileIds.All(id => !business.Contains(id) &&
                history[id].Count() == 1 && history[id].First()?.StartsWith(rootPath + "/", StringComparison.Ordinal) == true);
        }

        private static bool ReferencesMatch(PsdSyncScrollList rule, PrefabSyncAssetSnapshot snapshot)
        {
            var root = snapshot.Find(rule.RootFileId);
            var scroll = root == null ? null : root.GetComponent<ScrollRect>();
            return scroll != null && scroll.viewport != null && scroll.content != null &&
                snapshot.FileId(scroll.viewport) == rule.ViewportFileId && snapshot.FileId(scroll.content) == rule.ContentFileId &&
                scroll.viewport.parent == root && scroll.content.parent == scroll.viewport;
        }

        internal static IReadOnlyCollection<long> WrapperIds(PsdPrefabSyncVersion version, IReadOnlyList<PsdSyncEntry> rows)
        {
            if (version?.ScrollListGroups == null || version.ScrollListGroups.Count == 0 ||
                !(rows is PrefabSyncReadResult read)) return Array.Empty<long>();
            read.EnsureEntriesUnchanged();
            read.Snapshot.EnsureUnchanged();
            return version.ScrollListGroups.Where(rule => HasReceipt(rule, version, read))
                .SelectMany(rule => rule.WrapperFileIds.Where(id =>
                    read.Snapshot.Find(id) == null || read.Snapshot.Find(rule.RootFileId) is Transform root &&
                    read.Snapshot.Find(id).IsChildOf(root))).Distinct().ToArray();
        }

        internal static IEnumerable<PsdSyncDifference> StructureDifferences(PsdPrefabSyncVersion version, IReadOnlyList<PsdSyncEntry> rows)
        {
            if (!(rows is PrefabSyncReadResult read)) yield break;
            if (read.ScrollListLayerIds.Count == 0 && (version.ScrollListGroups?.Count ?? 0) == 0 &&
                (version.ScrollListInputOnlyLayerIds?.Length ?? 0) == 0) yield break;
            read.EnsureEntriesUnchanged();
            read.Snapshot.EnsureUnchanged();
            var rules = (version.ScrollListGroups ?? new List<PsdSyncScrollList>()).ToDictionary(rule => rule.GroupLayerId);
            var inputOnly = (version.ScrollListInputOnlyLayerIds ?? Array.Empty<int>()).ToHashSet();
            foreach (int id in read.ScrollListLayerIds.Union(rules.Keys).Union(inputOnly).OrderBy(id => id))
            {
                bool marked = read.ScrollListLayerIds.Contains(id);
                bool registered = rules.TryGetValue(id, out var rule);
                bool valid = registered && HasReceipt(rule, version, read) && ReferencesMatch(rule, read.Snapshot);
                if (!registered && marked && inputOnly.Contains(id) &&
                    read.ByLayer.TryGetValue(id, out var nested) && nested.FileId == 0) continue;
                if (registered && marked && valid) continue;
                yield return new PsdSyncDifference
                {
                    LayerId = id, Field = PsdSyncField.ScrollList,
                    Status = !registered || valid ? PsdSyncStatus.SourceOnly : marked ? PsdSyncStatus.PrefabOnly : PsdSyncStatus.Conflict,
                    Baseline = registered ? "正式生成的滚动列表" : "未登记滚动列表",
                    Psd = "不含滚动标记", Workbench = marked ? "滚动列表" : "普通分组",
                    Prefab = registered ? valid ? "已核实的滚动列表引用" : "无法核实位置：滚动列表的 Viewport 或 Content 引用已变化或缺失"
                        : "未核实，不能自动登记",
                    CanApply = false
                };
            }
        }

        // 正式导出把业务节点放进 scroll.content 时保留其画布中心；因此旧索引可复用当时的
        // Workbench 几何，而不是把改过编码的 anchoredPosition 当成历史画布位置。
        internal static IReadOnlyList<PsdSyncDifference> ReviewPositions(PsdPrefabSyncVersion version, PrefabSyncReadResult read,
            IReadOnlyList<PsdSyncDifference> differences)
        {
            var history = version.Entries.ToDictionary(row => row.LayerId);
            var rules = (version.ScrollListGroups ?? new List<PsdSyncScrollList>())
                .Where(rule => HasReceipt(rule, version, read)).ToDictionary(rule => rule.GroupLayerId);
            PsdSyncScrollList Owner(IReadOnlyDictionary<int, PsdSyncEntry> rows, int layer)
            {
                var seen = new HashSet<int>();
                while (layer != 0 && rows.TryGetValue(layer, out var row) && seen.Add(layer))
                {
                    if (rules.TryGetValue(row.Workbench?.ParentId ?? 0, out var rule))
                    {
                        if (rule.ChildLayerIds == null || rule.ChildFileIds?.Length != rule.ChildLayerIds.Length) return null;
                        int index = Array.IndexOf(rule.ChildLayerIds, layer);
                        return index >= 0 && row.FileId != 0 && rule.ChildFileIds[index] == row.FileId ? rule : null;
                    }
                    layer = row.Workbench?.ParentId ?? 0;
                }
                return null;
            }

            var subjects = new Dictionary<int, (PsdSyncEntry Now, PsdSyncEntry Before, PsdSyncScrollList Owner)>();
            var targets = new HashSet<Transform>();
            foreach (var diff in differences)
            {
                if (diff.Field != PsdSyncField.Position || diff.Status == PsdSyncStatus.Unmapped ||
                    !read.ByLayer.TryGetValue(diff.LayerId, out var row) || row.Prefab == null || row.Workbench == null) continue;
                var target = read.Snapshot.Find(row.FileId);
                if (target == null || !history.TryGetValue(row.LayerId, out var old) || old.FileId != row.FileId || old.Prefab == null ||
                    (old.BaselineFields & (1 << (int)PsdSyncField.Position)) == 0) continue;
                var owner = Owner(history, row.LayerId) ?? Owner(read.ByLayer, row.LayerId);
                if (owner == null && !rules.ContainsKey(row.LayerId) &&
                    ((row.Prefab.HasPosition && diff.Status != PsdSyncStatus.PrefabOnly) ||
                     row.Prefab.ParentId != row.Workbench.ParentId || old.Prefab?.HasPosition != true)) continue;
                subjects.Add(row.LayerId, (row, old, owner));
                targets.Add(target);
                for (var ancestor = target.parent; ancestor != null && ancestor != read.Snapshot.Root; ancestor = ancestor.parent)
                    targets.Add(ancestor);
            }
            if (subjects.Count == 0) return differences;
            var centers = PsdPrefabCanvasPositionReader.Read(read.Snapshot.Root as RectTransform, read.CanvasSize, targets);
            return differences.Select(diff =>
            {
                if (diff.Field != PsdSyncField.Position || !subjects.TryGetValue(diff.LayerId, out var pair)) return diff;
                var (row, old, owner) = pair;
                bool ordinaryPosition = owner == null && !rules.ContainsKey(row.LayerId) && row.Prefab.HasPosition;
                var target = read.Snapshot.Find(row.FileId);
                if (owner != null && !ReferencesMatch(owner, read.Snapshot))
                    return ReadOnly(diff, PsdSyncStatus.Consistent); // 只在对应滚动列表根提供引用诊断。
                if (!centers.TryGetValue(target, out var current) ||
                    !CanvasCenter(history, old.LayerId, entry => entry.Psd, out var beforePsd) ||
                    !CanvasCenter(history, old.LayerId, entry => entry.Workbench, out var beforeWorkbench) ||
                    !CanvasCenter(read.ByLayer, row.LayerId, entry => entry.Psd, out var psd) ||
                    !CanvasCenter(read.ByLayer, row.LayerId, entry => entry.Workbench, out var workbench) ||
                    !BeforePrefab(old.LayerId, out var beforePrefab))
                {
                    if (ordinaryPosition) return diff; // 只补取确认凭据，不改变普通位置原有的比较口径。
                    diff.Prefab = "无法核实位置：缺少可用的画布几何或历史基线";
                    return ReadOnly(diff, PsdSyncStatus.Unbased);
                }

                Vector2 psdDelta = psd - beforePsd, workbenchDelta = workbench - beforeWorkbench, prefabDelta = current - beforePrefab;
                // 只扣除仍是同一设计父级且实体确实还在其下面的整体平移。
                int parentId = old.Workbench.ParentId;
                if (parentId != 0 && parentId == row.Workbench.ParentId &&
                    read.ByLayer.TryGetValue(parentId, out var parent) &&
                    read.Snapshot.Find(parent.FileId) is Transform parentTarget && target.IsChildOf(parentTarget) &&
                    centers.TryGetValue(parentTarget, out var currentParent) && BeforePrefab(parentId, out var beforeParent) &&
                    Near(prefabDelta, currentParent - beforeParent))
                    prefabDelta = Vector2.zero;
                if (parentId != 0 && parentId == row.Workbench.ParentId &&
                    CanvasCenter(history, parentId, entry => entry.Workbench, out var oldWorkbenchParent) &&
                    CanvasCenter(read.ByLayer, parentId, entry => entry.Workbench, out var workbenchParent) &&
                    Near(workbenchDelta, workbenchParent - oldWorkbenchParent))
                    workbenchDelta = Vector2.zero;
                int rawParent = old.Psd.ParentId;
                if (rawParent != 0 && rawParent == row.Psd.ParentId &&
                    CanvasCenter(history, rawParent, entry => entry.Psd, out var oldRawParent) &&
                    CanvasCenter(read.ByLayer, rawParent, entry => entry.Psd, out var rawParentCenter) &&
                    Near(psdDelta, rawParentCenter - oldRawParent))
                    psdDelta = Vector2.zero;

                // 三方变化方向沿用既有比较器。归一化仅作用于审核副本，不使局部写入获得授权。
                var previous = PsdPrefabSyncRepository.CloneEntry(old);
                var currentEntry = PsdPrefabSyncRepository.CloneEntry(row);
                Set(previous.Psd, beforePsd);
                Set(previous.Workbench, beforeWorkbench);
                Set(previous.Prefab, beforePrefab);
                Set(currentEntry.Psd, Near(psdDelta, Vector2.zero) ? beforePsd : psd);
                Set(currentEntry.Workbench, Near(workbenchDelta, Vector2.zero) ? beforeWorkbench : workbench);
                bool targetMoved = !Near(prefabDelta, Vector2.zero);
                var targetValue = targetMoved ? current : beforePrefab;
                var sourceValue = PsdPrefabSyncSnapshotReader.LocalPosition(currentEntry.Workbench);
                var rawValue = PsdPrefabSyncSnapshotReader.LocalPosition(currentEntry.Psd);
                if (targetMoved && Near(current, sourceValue) && !Near(sourceValue, beforePrefab)) targetValue = sourceValue;
                else if (targetMoved && Near(current, rawValue) && !Near(rawValue, beforePrefab)) targetValue = rawValue;
                Set(currentEntry.Prefab, targetValue);
                var normalized = PsdPrefabSyncPlanner.Compare(new[] { previous }, new[] { currentEntry })
                    .Single(item => item.Field == PsdSyncField.Position);
                normalized.Psd = CanvasLabel(psd);
                normalized.Workbench = CanvasLabel(workbench);
                normalized.Prefab = normalized.Status == PsdSyncStatus.PrefabOnly
                    ? CanvasLabel(beforePrefab) + " → " + CanvasLabel(current) : CanvasLabel(current);
                if (normalized.Status == PsdSyncStatus.PrefabOnly && (!ordinaryPosition || diff.Status == normalized.Status) &&
                    !normalized.HasSourceConflict &&
                    string.Equals(version.PrefabGuid, read.Snapshot.Guid, StringComparison.OrdinalIgnoreCase) &&
                    read.Snapshot.InContent(row.FileId))
                {
                    var observed = new PsdKeptPrefabPosition
                    {
                        LayerId = row.LayerId, FileId = row.FileId, ContentFileId = read.Snapshot.ContentFileId,
                        PsdParentId = row.Psd.ParentId, WorkbenchParentId = row.Workbench.ParentId,
                        PrefabParentFileId = read.Snapshot.FileId(target.parent), CanvasSize = read.CanvasSize,
                        PsdCenter = psd, WorkbenchCenter = workbench, PrefabCenter = current
                    };
                    if (observed.IsValid) read.KeepPositionCandidates.Add(row.LayerId, observed);
                }
                if (ordinaryPosition) return diff;
                if (owner == null && diff.CanApply && diff.Status == normalized.Status &&
                    read.PositionFramesMatch(row)) return diff;
                return ReadOnly(normalized, normalized.Status);
            }).ToArray();

            bool BeforePrefab(int id, out Vector2 position)
                => Owner(history, id) != null
                    ? CanvasCenter(history, id, entry => entry.Workbench, out position)
                    : CanvasCenter(history, id, entry => entry.Prefab, out position);
        }

        private static bool CanvasCenter(IReadOnlyDictionary<int, PsdSyncEntry> entries, int id,
            Func<PsdSyncEntry, PsdSyncValues> column, out Vector2 result)
        {
            result = Vector2.zero;
            var visited = new HashSet<int>();
            while (id != 0)
            {
                if (!visited.Add(id) || !entries.TryGetValue(id, out var row)) return false;
                var values = column(row);
                if (values?.HasPosition != true) return false;
                result += PsdPrefabSyncSnapshotReader.LocalPosition(values);
                id = values.ParentId;
            }
            return PsdPrefabSyncSnapshotReader.Finite(result.x) && PsdPrefabSyncSnapshotReader.Finite(result.y);
        }

        private static void Set(PsdSyncValues values, Vector2 point)
        {
            values.HasPosition = true;
            values.X = point.x;
            values.Y = point.y;
        }

        private static bool Near(Vector2 left, Vector2 right) => (left - right).sqrMagnitude <= 0.000001f;
        private static string CanvasLabel(Vector2 position) => FormattableString.Invariant($"画布：({position.x:0.###}, {position.y:0.###})");

        private static PsdSyncDifference ReadOnly(PsdSyncDifference difference, PsdSyncStatus status)
        {
            difference.Status = status;
            difference.CanApply = false;
            difference.Proposed = null;
            difference.ApplyValues = null;
            return difference;
        }

        [Serializable]
        private sealed class TemplateState
        {
            public long Viewport, Content, HorizontalScrollbar, VerticalScrollbar;
            public bool Horizontal, Vertical;
            public List<RectState> Rects = new List<RectState>();
        }

        [Serializable]
        private sealed class RectState
        {
            public long Id, Parent, Handle, TargetGraphic;
            public int Order;
            public string Name, Components;
            public Vector2 AnchorMin, AnchorMax, Pivot, Size, Position;
            public Vector3 Scale;
            public Quaternion Rotation;
            public float Z;
        }

        private static string ChildLayout(RectTransform rect)
            => rect == null ? null : JsonUtility.ToJson(new RectState
            {
                AnchorMin = rect.anchorMin, AnchorMax = rect.anchorMax, Pivot = rect.pivot, Size = rect.sizeDelta,
                Scale = rect.localScale, Rotation = rect.localRotation, Z = rect.anchoredPosition3D.z
            });

        private static string TemplateStamp(PsdSyncScrollList rule, PrefabSyncAssetSnapshot snapshot)
        {
            var root = snapshot.Find(rule.RootFileId);
            var scroll = root == null ? null : root.GetComponent<ScrollRect>();
            if (scroll == null || scroll.viewport == null || scroll.content == null ||
                snapshot.FileId(scroll.viewport) != rule.ViewportFileId || snapshot.FileId(scroll.content) != rule.ContentFileId ||
                scroll.viewport.parent != root || scroll.content.parent != scroll.viewport || rule.WrapperFileIds == null ||
                !rule.WrapperFileIds.Contains(rule.ViewportFileId) || !rule.WrapperFileIds.Contains(rule.ContentFileId)) return null;
            var state = new TemplateState
            {
                Viewport = rule.ViewportFileId, Content = rule.ContentFileId,
                HorizontalScrollbar = snapshot.FileId(scroll.horizontalScrollbar == null ? null : scroll.horizontalScrollbar.transform),
                VerticalScrollbar = snapshot.FileId(scroll.verticalScrollbar == null ? null : scroll.verticalScrollbar.transform),
                Horizontal = scroll.horizontal, Vertical = scroll.vertical
            };
            foreach (long id in new[] { rule.RootFileId }.Concat(rule.WrapperFileIds.OrderBy(value => value)))
            {
                if (snapshot.Find(id) is not RectTransform rect || id != rule.RootFileId && !rect.IsChildOf(root)) return null;
                if (id == rule.RootFileId)
                {
                    state.Rects.Add(new RectState
                    {
                        Id = id,
                        Components = string.Join("|", rect.GetComponents<Component>().Select(component => component == null ? "missing" : component.GetType().FullName))
                    });
                    continue; // 原始分组自身的名称、顺序和矩形仍由普通业务字段审核。
                }
                var bar = rect.GetComponent<Scrollbar>();
                state.Rects.Add(new RectState
                {
                    Id = id, Parent = snapshot.FileId(rect.parent), Order = rect.GetSiblingIndex(), Name = rect.name,
                    Components = string.Join("|", rect.GetComponents<Component>().Select(component => component == null ? "missing" : component.GetType().FullName)),
                    AnchorMin = rect.anchorMin, AnchorMax = rect.anchorMax, Pivot = rect.pivot, Size = rect.sizeDelta,
                    Position = rect.anchoredPosition, Scale = rect.localScale, Rotation = rect.localRotation, Z = rect.anchoredPosition3D.z,
                    Handle = snapshot.FileId(bar == null ? null : bar.handleRect),
                    TargetGraphic = snapshot.FileId(bar?.targetGraphic == null ? null : bar.targetGraphic.transform)
                });
            }
            return JsonUtility.ToJson(state);
        }
    }
}
