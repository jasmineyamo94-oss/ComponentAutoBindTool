using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using PsdUiWorkbench.Core;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    public static class PsdPrefabSyncPatcher
    {
        // 独立于字段补丁：调用方只能从原审核快照取得候选，不能构造任意拓扑操作。
        internal sealed class GroupPlan
        {
            private readonly PrefabSyncReadResult _read;
            private readonly GroupCandidate _candidate;
            private readonly Dictionary<string, string> _initial;
            public int LayerId => _candidate.LayerId;
            public string Name => _candidate.Name;
            public long ParentFileId => _candidate.ParentFileId;
            public IReadOnlyList<long> Members { get; }

            private GroupPlan(PrefabSyncReadResult read, GroupCandidate candidate, Dictionary<string, string> initial)
            {
                _read = read;
                _candidate = candidate;
                _initial = initial;
                Members = Array.AsReadOnly(candidate.Members.ToArray());
            }

            internal static IReadOnlyList<GroupPlan> Build(IReadOnlyList<PsdSyncEntry> current,
                PsdDocumentSnapshot raw, PsdPrefabPlan plan)
            {
                if (raw == null) throw new ArgumentNullException(nameof(raw));
                if (plan == null) throw new ArgumentNullException(nameof(plan));
                if (raw.AssetGuid != plan.AssetGuid) throw new ArgumentException("原 PSD 与有效计划不属于同一文档。");
                var read = RequireGroupReview(current);
                var fresh = RefreshGroupReview(read);
                var candidates = GroupCandidates(read, raw, plan, fresh);
                if (candidates.Count == 0) return Array.Empty<GroupPlan>();
                var initial = SerializedState(fresh.Root);
                fresh.EnsureUnchanged();
                return Array.AsReadOnly(candidates.Select(candidate => new GroupPlan(read, candidate, initial)).ToArray());
            }

            internal void Execute(IReadOnlyList<PsdSyncEntry> current, Func<bool> isCurrent, Action<long> afterVerified)
            {
                if (!ReferenceEquals(current, _read))
                    throw new InvalidOperationException("分组候选只能用于产生它的原审核快照。");
                ApplyGroupCore(_read, _candidate, _initial, isCurrent, afterVerified);
            }
        }

        internal static IReadOnlyList<GroupPlan> PlanGroups(IReadOnlyList<PsdSyncEntry> current,
            PsdDocumentSnapshot raw, PsdPrefabPlan plan) => GroupPlan.Build(current, raw, plan);

        internal static void ApplyGroup(IReadOnlyList<PsdSyncEntry> current, GroupPlan group,
            Func<bool> isCurrent, Action<long> afterVerified)
        {
            if (group == null) throw new ArgumentNullException(nameof(group));
            if (isCurrent == null) throw new ArgumentNullException(nameof(isCurrent));
            if (afterVerified == null) throw new ArgumentNullException(nameof(afterVerified));
            group.Execute(current, isCurrent, afterVerified);
        }

        private sealed class GroupCandidate
        {
            internal readonly int LayerId;
            internal readonly string Name;
            internal readonly long ParentFileId;
            internal readonly long[] Members;
            internal readonly Vector2 Size;
            internal GroupCandidate(int layerId, string name, long parentFileId, long[] members, Vector2 size)
            {
                LayerId = layerId; Name = name; ParentFileId = parentFileId; Members = members; Size = size;
            }
        }

        private static PrefabSyncReadResult RequireGroupReview(IReadOnlyList<PsdSyncEntry> current)
        {
            if (current == null) throw new ArgumentNullException(nameof(current));
            if (!(current is PrefabSyncReadResult read))
                throw new InvalidOperationException("分组必须使用读取器的原始审核快照。");
            read.EnsureEntriesUnchanged();
            read.Snapshot.EnsureUnchanged();
            return read;
        }

        private static PrefabSyncAssetSnapshot RefreshGroupReview(PrefabSyncReadResult read)
        {
            RequireGroupReview(read);
            var fresh = PrefabSyncAssetSnapshot.Capture(read.Snapshot.Path);
            EnsureIdentity(read.Snapshot, fresh);
            fresh.LegacyContentFileId = read.Snapshot.LegacyContentFileId;
            fresh.ContentFileId = read.Snapshot.ContentFileId;
            var files = read.Where(entry => entry.FileId != 0).ToDictionary(entry => entry.FileId, entry => entry.LayerId);
            foreach (var entry in read.Where(entry => entry.FileId != 0))
            {
                var target = fresh.Find(entry.FileId);
                var value = target == null ? null : PsdPrefabSyncSnapshotReader.PrefabValues(target, files, fresh);
                if (JsonUtility.ToJson(value) != JsonUtility.ToJson(entry.Prefab))
                    throw new InvalidOperationException("分组审核的属性或配对已改变，请重新读取。");
            }
            return fresh;
        }

        private static List<GroupCandidate> GroupCandidates(PrefabSyncReadResult read, PsdDocumentSnapshot raw,
            PsdPrefabPlan plan, PrefabSyncAssetSnapshot snapshot)
        {
            var result = new List<GroupCandidate>();
            if (!plan.ContentActive || PrefabUtility.GetPrefabAssetType(snapshot.Root.gameObject) != PrefabAssetType.Regular ||
                snapshot.Root.GetComponentsInChildren<Transform>(true).Any(target =>
                    PrefabUtility.IsPartOfPrefabInstance(target.gameObject) ||
                    target.GetComponent<Animator>() != null || target.GetComponent<Animation>() != null)) return result;
            var entries = read.ToDictionary(entry => entry.LayerId);
            var nodes = plan.Nodes.ToDictionary(node => node.Id);
            var replaced = PsdPrefabSyncSnapshotReader.ReplacedLayers(plan);
            bool Active(PsdPrefabNode node)
            {
                var visited = new HashSet<int>();
                while (node != null)
                {
                    if (!visited.Add(node.Id) || !node.ActiveSelf || replaced.Contains(node.Id)) return false;
                    if (!node.ParentId.HasValue) return true;
                    if (!nodes.TryGetValue(node.ParentId.Value, out node)) return false;
                }
                return false;
            }
            bool Reviewed(PsdPrefabNode node)
            {
                if (!entries.TryGetValue(node.Id, out var entry) || entry.Workbench == null) return false;
                var value = entry.Workbench;
                return value.Name == node.Name && value.Visible == node.ActiveSelf && value.HasPosition &&
                    value.X == node.LocalX && value.Y == node.LocalY && value.ParentId == (node.ParentId ?? 0) &&
                    value.Order == node.SiblingIndex;
            }
            foreach (var node in plan.Nodes)
            {
                var source = raw.Find(node.Id);
                if (!OriginalGroup(source) || node.IsImage ||
                    (source.ParentId != node.ParentId && !(source.ParentId == null && node.ParentId.HasValue &&
                        node.ParentId.Value < 0 && raw.Find(node.ParentId.Value) == null)) ||
                    !Active(node) || !Reviewed(node) ||
                    !entries.TryGetValue(node.Id, out var row) || row.FileId != 0 || row.Prefab != null ||
                    row.Psd == null || row.Psd.Name != source.Name || row.Psd.ParentId != (source.ParentId ?? 0) ||
                    row.Psd.Visible != source.IsVisible || string.IsNullOrWhiteSpace(node.Name) || node.Name.Contains("/") ||
                    plan.Nodes.Count(sibling => sibling.ParentId == node.ParentId && Semantic(sibling.Name) == Semantic(node.Name)) != 1 ||
                    raw.Nodes.Count(sibling => sibling.IsGroup && sibling.ParentId == source.ParentId &&
                        Semantic(sibling.Name) == Semantic(source.Name)) != 1)
                    continue;
                if (node.ParentId.HasValue && (!nodes.TryGetValue(node.ParentId.Value, out var plannedParent) ||
                    !Reviewed(plannedParent))) continue;
                var members = plan.Nodes.Where(child => child.ParentId == node.Id).OrderBy(child => child.SiblingIndex).ToArray();
                if (members.Length == 0 || members.Select(child => child.SiblingIndex).Where((index, order) => index != order).Any())
                    continue;
                var targets = new List<Transform>();
                foreach (var member in members)
                {
                    if (!Reviewed(member) || replaced.Contains(member.Id) || raw.Find(member.Id)?.IsGroup == true ||
                        plan.Nodes.Any(child => child.ParentId == member.Id) ||
                        !entries.TryGetValue(member.Id, out var paired) || paired.FileId == 0 || paired.Prefab == null)
                        break;
                    var target = snapshot.Find(paired.FileId);
                    if (!snapshot.InContent(paired.FileId) || !SafeGroupLeaf(target)) break;
                    targets.Add(target);
                }
                if (targets.Count != members.Length) continue;
                var parent = targets[0].parent;
                if (parent == null || targets.Any(target => target.parent != parent) ||
                    !SafeGroupParent(parent, node, raw, nodes, entries, replaced, snapshot) ||
                    parent.Cast<Transform>().Any(child => Semantic(child.name) == Semantic(node.Name))) continue;
                int start = targets[0].GetSiblingIndex();
                if (targets.Where((target, index) => target.GetSiblingIndex() != start + index).Any()) continue;
                var size = ((RectTransform)parent).rect.size;
                if (!PsdPrefabSyncSnapshotReader.Finite(size.x) || !PsdPrefabSyncSnapshotReader.Finite(size.y) ||
                    size.x <= 0 || size.y <= 0) continue;
                result.Add(new GroupCandidate(node.Id, node.Name, snapshot.FileId(parent),
                    targets.Select(snapshot.FileId).ToArray(), size));
            }
            snapshot.EnsureUnchanged();
            return result;
        }
        private static bool OriginalGroup(PsdNode node)
            => node != null && node.IsGroup && !node.Flatten &&
                (node.SourceKind == PsdLayerKind.Group || node.SourceKind == PsdLayerKind.Unknown);


        private static bool SafeGroupLeaf(Transform target)
            => target != null && target.childCount == 0 && PsdPrefabSyncSnapshotReader.CanPosition(target) &&
                target.GetComponents<Component>().All(component => component != null &&
                    (component.GetType() == typeof(RectTransform) || component.GetType() == typeof(UnityEngine.UI.Image) ||
                     component.GetType() == typeof(TMPro.TextMeshProUGUI) || component.GetType() == typeof(CanvasRenderer) ||
                     PsdPrefabSyncSnapshotReader.IsTextVisualModifier(component)));

        private static bool SafeGroupParent(Transform parent, PsdPrefabNode group, PsdDocumentSnapshot raw,
            IReadOnlyDictionary<int, PsdPrefabNode> nodes, IReadOnlyDictionary<int, PsdSyncEntry> entries,
            HashSet<int> replaced, PrefabSyncAssetSnapshot snapshot)
        {
            if (!(parent is RectTransform rect) || snapshot.FileId(parent) == 0 || !rect.pivot.Equals(Vector2.one * 0.5f) ||
                rect.drivenByObject != null || !rect.localRotation.Equals(Quaternion.identity) || !rect.localScale.Equals(Vector3.one))
                return false;
            for (var ancestor = parent; ancestor != null; ancestor = ancestor.parent)
                if (ancestor.GetComponents<Component>().Any(component => component == null ||
                    component is UnityEngine.UI.ILayoutController) || PrefabUtility.IsPartOfPrefabInstance(ancestor.gameObject))
                    return false;
            if (group.ParentId.HasValue)
            {
                int id = group.ParentId.Value;
                var source = raw.Find(id);
                if (!entries.TryGetValue(id, out var entry) || entry.FileId != snapshot.FileId(parent) || entry.Prefab == null ||
                    !nodes.TryGetValue(id, out var planned) || planned.IsImage || !planned.ActiveSelf || replaced.Contains(id))
                    return false;
                // 已接收的 Workbench 逻辑根只可为原 PSD 顶层补一个别名，不放宽其他来源父级。
                if (source == null)
                    return id < 0 && entry.Psd == null && !planned.ParentId.HasValue &&
                        raw.Find(group.Id)?.ParentId == null && LogicalRootStretch(parent, snapshot.Root);
                return OriginalGroup(source) && parent.GetComponents<Component>().Length == 1 &&
                    PsdPrefabSyncSnapshotReader.CanPosition(parent);
            }
            if (parent == snapshot.Root) return true;
            // 阶段一已有的逻辑根：严格按持久身份和几何验证，不按 Content 等名称猜测。
            return entries.Values.All(entry => entry.FileId != snapshot.FileId(parent)) && LogicalRootStretch(parent, snapshot.Root);
        }
        private static bool LogicalRootStretch(Transform parent, Transform root)
            => parent != null && parent.gameObject.activeSelf && PsdPrefabSyncSnapshotReader.IsLogicalRootStretch(parent, root);


        private static void ApplyGroupCore(PrefabSyncReadResult read, GroupCandidate group,
            Dictionary<string, string> initial, Func<bool> isCurrent, Action<long> afterVerified)
        {
            CheckStage(read.Snapshot.Path);
            CheckCurrent(isCurrent);
            var fresh = RefreshGroupReview(read);
            var before = read.Snapshot;
            string prefabPath = before.Path;
            if (!SameState(initial, SerializedState(fresh.Root)))
                throw new InvalidOperationException("分组预览后的 Prefab 序列化状态已改变。");
            var identities = GroupIdentities(fresh, before.Paths.Keys);
            var expectedPaths = GroupPaths(before, group, out var groupPath);
            GameObject contents = null;
            bool attemptedSave = false;
            byte[] written = null;
            try
            {
                contents = PrefabUtility.LoadPrefabContents(prefabPath);
                if (!SameState(initial, SerializedState(contents.transform)))
                    throw new InvalidOperationException("加载 Prefab 改变了审核状态，未保存分组。");
                var originals = before.Paths.ToDictionary(pair => pair.Key,
                    pair => PrefabSyncAssetSnapshot.Project(contents.transform, pair.Value));
                var stable = originals.ToDictionary(pair => pair.Value, pair => PathKey(before.Paths[pair.Key]));
                var unchanged = SerializedState(contents.transform, stable, true);
                var parent = originals[group.ParentFileId];
                if (!(parent is RectTransform parentRect) || parentRect.drivenByObject != null ||
                    group.Members.Any(id => !SafeGroupLeaf(originals[id]) || originals[id].parent != parent))
                    throw new InvalidOperationException("加载后的分组父级或成员受到布局驱动，未保存分组。");
                var container = CreateGroupInContents(parent, group.Name);
                container.gameObject.layer = parent.gameObject.layer;
                container.anchorMin = container.anchorMax = container.pivot = Vector2.one * 0.5f;
                container.anchoredPosition3D = Vector3.zero;
                container.localRotation = Quaternion.identity;
                container.localScale = Vector3.one;
                container.sizeDelta = group.Size;
                container.SetSiblingIndex(groupPath[groupPath.Length - 1]);
                foreach (long id in group.Members) originals[id].SetParent(container, false);
                stable.Add(container, "new-group");
                EnsureGroupTopology(contents.transform, originals, expectedPaths, container, groupPath);
                var expected = SerializedState(contents.transform, stable, true);
                var existing = expected.Where(pair => !pair.Key.StartsWith("new-group:", StringComparison.Ordinal))
                    .ToDictionary(pair => pair.Key, pair => pair.Value);
                if (!SameState(unchanged, existing) || expected.Count != unchanged.Count + 2)
                    throw new InvalidOperationException("分组改变了已有对象、组件、位置或非拓扑属性，已拒绝保存。");
                CheckStage(prefabPath);
                CheckCurrent(isCurrent);
                read.EnsureEntriesUnchanged();
                before.EnsureUnchanged();
                attemptedSave = true;
                var saved = PrefabUtility.SaveAsPrefabAsset(contents, prefabPath, out bool success);
                written = File.Exists(prefabPath) ? File.ReadAllBytes(prefabPath) : null;
                if (!success || saved == null) throw new IOException("Prefab 分组保存失败。");
                PrefabUtility.UnloadPrefabContents(contents);
                contents = null;
                var verified = PrefabSyncAssetSnapshot.Capture(prefabPath);
                if (before.Guid != verified.Guid || !before.Meta.SequenceEqual(verified.Meta) ||
                    verified.Paths.Count != before.Paths.Count + 1 ||
                    !SameState(identities, GroupIdentities(verified, before.Paths.Keys)))
                    throw new InvalidOperationException("分组保存改变了已有对象或组件的持久身份。");
                var actual = before.Paths.ToDictionary(pair => pair.Key, pair => verified.Find(pair.Key));
                var newGroup = PrefabSyncAssetSnapshot.Project(verified.Root, groupPath);
                long newFileId = verified.FileId(newGroup);
                if (newFileId == 0 || before.Paths.ContainsKey(newFileId) || newGroup.name != group.Name ||
                    !newGroup.gameObject.activeSelf || newGroup.GetComponents<Component>().Length != 1 ||
                    !(newGroup is RectTransform newRect) || !PsdPrefabSyncSnapshotReader.CanPosition(newGroup) ||
                    newRect.anchoredPosition3D != Vector3.zero || newRect.sizeDelta != group.Size)
                    throw new InvalidOperationException("新增分组未通过透明居中容器验证。");
                EnsureGroupTopology(verified.Root, actual, expectedPaths, newGroup, groupPath);
                stable = actual.ToDictionary(pair => pair.Value, pair => PathKey(before.Paths[pair.Key]));
                stable.Add(newGroup, "new-group");
                if (!SameState(expected, SerializedState(verified.Root, stable, true)))
                    throw new InvalidOperationException("分组保存重读改变了序列化属性或内部/外部引用。");
                verified.EnsureUnchanged();
                read.EnsureEntriesUnchanged();
                CheckStage(prefabPath);
                CheckCurrent(isCurrent);
                afterVerified(newFileId);
            }
            catch (Exception failure)
            {
                if (contents != null)
                {
                    PrefabUtility.UnloadPrefabContents(contents);
                    contents = null;
                }
                if (attemptedSave)
                {
                    try
                    {
                        if (written != null && (!File.Exists(prefabPath) || !written.SequenceEqual(File.ReadAllBytes(prefabPath))))
                            throw new IOException("保存后 Prefab 被外部修改，不能覆盖他人写入；需要人工恢复。");
                        if (!File.Exists(prefabPath + ".meta") || !before.Meta.SequenceEqual(File.ReadAllBytes(prefabPath + ".meta")))
                            throw new IOException("Prefab meta 被外部修改，停止自动回滚。");
                        File.WriteAllBytes(prefabPath, before.Bytes);
                        AssetDatabase.ImportAsset(prefabPath, ImportAssetOptions.ForceUpdate);
                        before.EnsureUnchanged();
                    }
                    catch (Exception rollback)
                    {
                        throw new AggregateException("Prefab 分组失败且回滚未完成。", failure, rollback);
                    }
                }
                throw;
            }
            finally
            {
                if (contents != null) PrefabUtility.UnloadPrefabContents(contents);
            }
        }
        private static RectTransform CreateGroupInContents(Transform parent, string name)
        {
            GameObject created = null;
            try
            {
                created = new GameObject(name, typeof(RectTransform));
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(created, parent.gameObject.scene);
                created.transform.SetParent(parent, false);
                return (RectTransform)created.transform;
            }
            catch
            {
                // 尚未挂入隔离 Prefab 场景时失败也不能遗留到用户当前场景。
                if (created != null) UnityEngine.Object.DestroyImmediate(created);
                throw;
            }
        }


        private static string PathKey(IEnumerable<int> path) => string.Concat(path.Select(index => "/" + index));

        private static Dictionary<long, int[]> GroupPaths(PrefabSyncAssetSnapshot before, GroupCandidate group, out int[] groupPath)
        {
            var parent = before.Paths[group.ParentFileId];
            int start = before.Paths[group.Members[0]][parent.Length];
            groupPath = parent.Concat(new[] { start }).ToArray();
            var result = new Dictionary<long, int[]>();
            foreach (var pair in before.Paths)
            {
                var path = pair.Value.ToArray();
                if (path.Length > parent.Length && path.Take(parent.Length).SequenceEqual(parent))
                {
                    int index = path[parent.Length];
                    if (index >= start && index < start + group.Members.Length)
                    {
                        if (!group.Members.Contains(pair.Key) || path.Length != parent.Length + 1)
                            throw new InvalidOperationException("候选成员不是受支持的连续叶子。");
                        path = parent.Concat(new[] { start, index - start }).ToArray();
                    }
                    else if (index >= start + group.Members.Length) path[parent.Length] -= group.Members.Length - 1;
                }
                result.Add(pair.Key, path);
            }
            return result;
        }

        private static void EnsureGroupTopology(Transform root, IReadOnlyDictionary<long, Transform> originals,
            IReadOnlyDictionary<long, int[]> expectedPaths, Transform group, int[] groupPath)
        {
            if (root.GetComponentsInChildren<Transform>(true).Length != originals.Count + 1 ||
                group == null || PrefabSyncAssetSnapshot.Project(root, groupPath) != group ||
                originals.Any(pair => pair.Value == null ||
                    PrefabSyncAssetSnapshot.Project(root, expectedPaths[pair.Key]) != pair.Value))
                throw new InvalidOperationException("分组拓扑不符合唯一预期：只允许插入一个容器并原序移动原成员。");
        }

        private static Dictionary<string, string> GroupIdentities(PrefabSyncAssetSnapshot snapshot, IEnumerable<long> ids)
        {
            var result = new Dictionary<string, string>();
            foreach (long id in ids)
            {
                var target = snapshot.Find(id);
                if (target == null) throw new InvalidOperationException("原 Prefab 对象身份丢失。");
                var objects = new List<UnityEngine.Object> { target.gameObject };
                objects.AddRange(target.GetComponents<Component>());
                for (int index = 0; index < objects.Count; index++)
                {
                    var value = objects[index];
                    if (value == null || !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(value, out string guid, out long fileId) ||
                        guid != snapshot.Guid || fileId == 0)
                        throw new InvalidOperationException("无法核实原 Prefab 对象或组件的持久身份。");
                    result.Add(id + ":" + index, guid + ":" + fileId + ":" + value.GetType().AssemblyQualifiedName);
                }
            }
            return result;
        }

        public static void Apply(string prefabPath, IReadOnlyList<PsdSyncEntry> current,
            IReadOnlyList<PsdSyncDifference> selected, Func<bool> isCurrent, Action afterVerified)
        {
            if (current == null) throw new ArgumentNullException(nameof(current));
            if (selected == null) throw new ArgumentNullException(nameof(selected));
            if (isCurrent == null) throw new ArgumentNullException(nameof(isCurrent));
            if (afterVerified == null) throw new ArgumentNullException(nameof(afterVerified));
            if (!(current is PrefabSyncReadResult read) || read.Snapshot.Path != prefabPath)
                throw new InvalidOperationException("必须使用读取器的当前审核快照，不能复制或复用其他 Prefab 的列表。");
            read.EnsureEntriesUnchanged();
            if (selected.Count == 0) return;
            CheckStage(prefabPath);
            CheckCurrent(isCurrent);
            var before = read.Snapshot;
            before.EnsureUnchanged();
            var entries = current.ToDictionary(e => e.LayerId);
            var fresh = PrefabSyncAssetSnapshot.Capture(prefabPath);
            EnsureIdentity(before, fresh);
            fresh.LegacyContentFileId = before.LegacyContentFileId;
            fresh.ContentFileId = before.ContentFileId;
            var files = entries.Values.Where(e => e.FileId != 0).ToDictionary(e => e.FileId, e => e.LayerId);
            foreach (var entry in entries.Values.Where(e => e.FileId != 0))
            {
                var target = fresh.Find(entry.FileId);
                var value = target == null ? null : PsdPrefabSyncSnapshotReader.PrefabValues(target, files, fresh);
                if (JsonUtility.ToJson(value) != JsonUtility.ToJson(entry.Prefab))
                    throw new InvalidOperationException("审核对象的属性或配对已经改变，请重新读取。");
            }
            var keys = new HashSet<string>();
            var changes = new List<Change>();
            foreach (var difference in selected)
            {
                if (difference == null || !difference.CanApply ||
                    !keys.Add(difference.LayerId + ":" + difference.Field) ||
                    !entries.TryGetValue(difference.LayerId, out var entry) || entry.FileId == 0 || entry.Prefab == null)
                    throw new InvalidOperationException("包含重复、未配对或不允许应用的字段。");
                if (!fresh.InContent(entry.FileId))
                    throw new InvalidOperationException("目标不在已登记的画布内容范围内，未写入 Prefab。");
                if (difference.Field != PsdSyncField.Name && difference.Field != PsdSyncField.Position)
                    throw new InvalidOperationException("字段应用只支持名称和位置；Prefab 激活状态由 Prefab 自己维护。");
                var source = difference.ApplyValues;
                if (source == null || (!SameField(source, entry.Psd, difference.Field) &&
                    !SameField(source, entry.Workbench, difference.Field)))
                    throw new InvalidOperationException("应用来源必须明确指向当前 PSD 或工作台的有效字段。");
                if (difference.Field == PsdSyncField.Name && (difference.Proposed == null ||
                    Semantic(difference.Proposed) != Semantic(source.Name)))
                    throw new InvalidOperationException("完整 Prefab 名与明确采用的源语义不一致。");
                var targetTransform = fresh.Find(entry.FileId);
                if (difference.Field == PsdSyncField.Position &&
                    targetTransform != null && targetTransform.childCount > 0 && targetTransform.GetComponent<UnityEngine.UI.Image>() != null)
                    throw new InvalidOperationException("图片父节点的位置会影响子节点，不能逐字段写入。");
                if (difference.Field == PsdSyncField.Position && (!source.HasPosition ||
                    !PsdPrefabSyncSnapshotReader.Finite(source.X) || !PsdPrefabSyncSnapshotReader.Finite(source.Y) ||
                    source.ParentId != entry.Prefab.ParentId || !read.PositionFramesMatch(entry, fresh)))
                    throw new InvalidOperationException("位置写入要求稳定配对、同父级且 PSD、Workbench、Prefab 共用同一中心坐标原点。");
                changes.Add(new Change
                {
                    FileId = entry.FileId, Field = difference.Field, Name = difference.Proposed,
                    X = source.X, Y = source.Y
                });
            }

            SaveVerifiedPrefab(before, fresh, isCurrent, (root, initial) =>
            {
                var allowed = new Dictionary<string, HashSet<PsdSyncField>>();
                foreach (var change in changes)
                {
                    Transform target = PrefabSyncAssetSnapshot.Project(root, before.Paths[change.FileId]);
                    if (target == null) throw new InvalidOperationException("Prefab 层级投影失效。");
                    string path = string.Concat(before.Paths[change.FileId].Select(i => "/" + i));
                    string objectKey = path + ":go";
                    if (change.Field == PsdSyncField.Position)
                    {
                        var components = target.GetComponents<Component>();
                        int index = Array.IndexOf(components, target);
                        objectKey = path + ":component:" + index + ":" + target.GetType().AssemblyQualifiedName;
                    }
                    if (!allowed.TryGetValue(objectKey, out var fields))
                        allowed.Add(objectKey, fields = new HashSet<PsdSyncField>());
                    fields.Add(change.Field);
                    if (change.Field == PsdSyncField.Name) target.name = change.Name;
                    else
                    {
                        if (!PsdPrefabSyncSnapshotReader.CanPosition(target))
                            throw new InvalidOperationException("位置只支持未受布局驱动的中心锚点、中心轴心、无旋转缩放节点。");
                        ((RectTransform)target).anchoredPosition = new Vector2(change.X, change.Y);
                    }
                }
                var expected = SerializedState(root);
                if (initial.Count != expected.Count) throw new InvalidOperationException("应用意外修改了 Prefab 结构。");
                foreach (var pair in initial)
                {
                    if (!expected.TryGetValue(pair.Key, out var value))
                        throw new InvalidOperationException("应用意外删除了对象或组件。");
                    allowed.TryGetValue(pair.Key, out var fields);
                    if (MaskSelected(pair.Value, fields) != MaskSelected(value, fields))
                        throw new InvalidOperationException("应用触发了未选中的序列化属性变化，已拒绝保存。");
                }
                return expected;
            }, verified =>
            {
                // 同时核实已选字段，不能把完整序列化比对当作可应用性的替代品。
                foreach (var change in changes)
                {
                    var target = verified.Find(change.FileId);
                    if (target == null || (change.Field == PsdSyncField.Name && target.name != change.Name) ||
                        (change.Field == PsdSyncField.Position && (!PsdPrefabSyncSnapshotReader.CanPosition(target) ||
                        ((RectTransform)target).anchoredPosition != new Vector2(change.X, change.Y))))
                        throw new InvalidOperationException("已选字段未通过保存后校验。");
                }
                verified.EnsureUnchanged();
                CheckCurrent(isCurrent); // 调用者此时仅冻结 PSD、工作台、配置；Prefab 由本事务冻结。
                afterVerified(); // 基线持久化失败必须抛错，Prefab 随之恢复原字节。
            });
        }

        internal readonly struct SpriteReferenceChange
        {
            internal readonly long NodeId, ImageId;
            internal readonly Sprite Original, Replacement;

            internal SpriteReferenceChange(long nodeId, long imageId, Sprite original, Sprite replacement)
            {
                NodeId = nodeId; ImageId = imageId; Original = original; Replacement = replacement;
            }
        }

        internal static void CheckSpriteWriteTarget(PrefabSyncAssetSnapshot snapshot)
        {
            CheckStage(snapshot.Path);
            snapshot.EnsureUnchanged();
            if (PrefabUtility.GetPrefabAssetType(snapshot.Root.gameObject) != PrefabAssetType.Regular ||
                !AssetDatabase.IsOpenForEdit(snapshot.Path) || (File.GetAttributes(snapshot.Path) & FileAttributes.ReadOnly) != 0)
                throw new InvalidOperationException("主 Prefab 必须是可写的普通 Prefab，不支持变体、模型或锁定资产。");
        }

        internal static UnityEngine.UI.Image DirectImage(Transform node)
        {
            if (node == null || PrefabUtility.IsPartOfPrefabInstance(node.gameObject)) return null;
            var images = node.GetComponents<UnityEngine.UI.Image>();
            return images.Length == 1 && images[0].GetType() == typeof(UnityEngine.UI.Image) ? images[0] : null;
        }

        internal static void ApplySpriteReferences(PrefabSyncAssetSnapshot before, IReadOnlyList<SpriteReferenceChange> changes,
            Func<bool> isCurrent)
        {
            if (changes.Count == 0) return;
            CheckCurrent(isCurrent);
            CheckSpriteWriteTarget(before);
            var fresh = PrefabSyncAssetSnapshot.Capture(before.Path);
            fresh.ContentFileId = before.ContentFileId;
            fresh.LegacyContentFileId = before.LegacyContentFileId;
            EnsureIdentity(before, fresh);
            var selected = new HashSet<long>();
            foreach (var item in changes)
            {
                var image = DirectImage(fresh.Find(item.NodeId));
                if (!selected.Add(item.NodeId) || !fresh.InContent(item.NodeId) || image == null ||
                    !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(image, out string owner, out long id) ||
                    owner != fresh.Guid || id != item.ImageId || image.sprite != item.Original ||
                    item.Original == null || item.Replacement == null || item.Replacement == item.Original ||
                    !EditorUtility.IsPersistent(item.Replacement) ||
                    !AssetDatabase.GetAssetPath(item.Replacement).EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("图片配对、Sprite 或组件身份已变化，未切换主 Prefab。");
            }
            SaveVerifiedPrefab(before, fresh, isCurrent, (root, initial) =>
            {
                var allowed = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in changes)
                {
                    var path = before.Paths[item.NodeId];
                    var node = PrefabSyncAssetSnapshot.Project(root, path);
                    var image = DirectImage(node);
                    if (image == null || image.sprite != item.Original)
                        throw new InvalidOperationException("加载 Prefab 后已有图片引用变化。");
                    int component = Array.IndexOf(node.GetComponents<Component>(), image);
                    allowed.Add(string.Concat(path.Select(i => "/" + i)) + ":component:" + component + ":" + image.GetType().AssemblyQualifiedName);
                    using var serialized = new SerializedObject(image);
                    using var property = serialized.FindProperty("m_Sprite");
                    if (property == null || property.propertyType != SerializedPropertyType.ObjectReference)
                        throw new InvalidOperationException("当前 Unity 无法验证 Image Sprite 序列化字段。");
                    property.objectReferenceValue = item.Replacement;
                    serialized.ApplyModifiedPropertiesWithoutUndo();
                    if (image.sprite != item.Replacement)
                        throw new InvalidOperationException("目标 Image 未接受新的 Sprite。");
                }
                var expected = SerializedState(root);
                if (initial.Count != expected.Count || initial.Any(pair =>
                    !expected.TryGetValue(pair.Key, out var value) || (allowed.Contains(pair.Key)
                        ? WithoutSprite(pair.Value) != WithoutSprite(value) : pair.Value != value)))
                    throw new InvalidOperationException("切换图片触发其他序列化变化，已拒绝保存。");
                return expected;
            }, verified =>
            {
                foreach (var item in changes)
                    if (DirectImage(verified.Find(item.NodeId))?.sprite != item.Replacement)
                        throw new InvalidOperationException("保存重读未能核实新 Sprite 引用。");
            });
        }

        private static string WithoutSprite(string json)
        {
            using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
            var content = JObject.Load(reader);
            if (content.Properties().Single().Value is not JObject image || !image.Remove("m_Sprite"))
                throw new InvalidOperationException("带物理引用的审核快照缺少 Image.m_Sprite。");
            return content.ToString(Formatting.None);
        }

        private static void SaveVerifiedPrefab(PrefabSyncAssetSnapshot before, PrefabSyncAssetSnapshot fresh, Func<bool> isCurrent,
            Func<Transform, Dictionary<string, string>, Dictionary<string, string>> change,
            Action<PrefabSyncAssetSnapshot> verify)
        {
            string prefabPath = before.Path;
            GameObject contents = null;
            bool attemptedSave = false;
            byte[] written = null;
            try
            {
                var initial = SerializedState(fresh.Root);
                contents = PrefabUtility.LoadPrefabContents(prefabPath);
                if (!SameState(initial, SerializedState(contents.transform)))
                    throw new InvalidOperationException("加载 Prefab 时改变了序列化状态（例如编辑器生命周期回调），未保存任何字段。");
                var expected = change(contents.transform, initial);
                CheckStage(prefabPath);
                CheckCurrent(isCurrent);
                before.EnsureUnchanged();
                attemptedSave = true;
                var saved = PrefabUtility.SaveAsPrefabAsset(contents, prefabPath, out bool success);
                written = File.Exists(prefabPath) ? File.ReadAllBytes(prefabPath) : null;
                if (!success || saved == null) throw new IOException("Prefab 保存失败。");
                PrefabUtility.UnloadPrefabContents(contents);
                contents = null;
                var verified = PrefabSyncAssetSnapshot.Capture(prefabPath);
                if (!before.Meta.SequenceEqual(verified.Meta) || before.Guid != verified.Guid)
                    throw new InvalidOperationException("保存改变了 Prefab 身份。");
                EnsureIdentity(before, verified);
                if (!SameState(expected, SerializedState(verified.Root)))
                    throw new InvalidOperationException("保存重读与预期不一致，包含未选中属性或对象引用变化。");
                verified.EnsureUnchanged();
                CheckCurrent(isCurrent);
                verify(verified);
            }
            catch (Exception failure)
            {
                if (contents != null)
                {
                    PrefabUtility.UnloadPrefabContents(contents);
                    contents = null;
                }
                if (attemptedSave)
                {
                    try
                    {
                        if (!File.Exists(prefabPath))
                            throw new IOException("保存后找不到 Prefab，不能确认文件所有权。");
                        var onDisk = File.ReadAllBytes(prefabPath);
                        if (!before.Bytes.SequenceEqual(onDisk) && (written == null || !written.SequenceEqual(onDisk)))
                            throw new IOException("无法确认 Prefab 写入所有权，不能覆盖当前文件；需要人工恢复。");
                        if (!File.Exists(prefabPath + ".meta") || !before.Meta.SequenceEqual(File.ReadAllBytes(prefabPath + ".meta")))
                            throw new IOException("Prefab meta 被外部修改，停止自动回滚。");
                        if (!before.Bytes.SequenceEqual(onDisk))
                        {
                            File.WriteAllBytes(prefabPath, before.Bytes);
                            AssetDatabase.ImportAsset(prefabPath, ImportAssetOptions.ForceUpdate);
                        }
                        before.EnsureUnchanged();
                    }
                    catch (Exception rollback)
                    {
                        throw new AggregateException("Prefab 应用失败且回滚未完成。", failure, rollback);
                    }
                }
                throw;
            }
            finally
            {
                if (contents != null) PrefabUtility.UnloadPrefabContents(contents);
            }
        }

        private static bool SameState(Dictionary<string, string> expected, Dictionary<string, string> actual)
            => actual.Count == expected.Count && expected.All(item =>
                actual.TryGetValue(item.Key, out var value) && item.Value == value);

        private sealed class Change
        {
            internal long FileId;
            internal PsdSyncField Field;
            internal string Name;
            internal float X, Y;
        }

        private static bool SameField(PsdSyncValues a, PsdSyncValues b, PsdSyncField field)
        {
            if (a == null || b == null) return false;
            if (field == PsdSyncField.Name) return a.Name == b.Name;
            return a.HasPosition && b.HasPosition && a.X == b.X && a.Y == b.Y && a.ParentId == b.ParentId;
        }

        private static string Semantic(string value)
            => PsdComponentPrefixRules.TrySplitName(value, out _, out var semantic) ? semantic : value;

        private static void CheckCurrent(Func<bool> isCurrent)
        {
            if (!isCurrent()) throw new InvalidOperationException("PSD、工作台或审核配置已改变，请重新审核。");
        }

        private static void CheckStage(string path)
        {
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && stage.assetPath == path)
                throw new InvalidOperationException("目标 Prefab 正在 PrefabStage 中打开，请关闭后再应用审核。");
        }

        private static void EnsureIdentity(PrefabSyncAssetSnapshot before, PrefabSyncAssetSnapshot after)
        {
            if (before.Guid != after.Guid || before.Paths.Count != after.Paths.Count || before.Paths.Any(pair =>
                !after.Paths.TryGetValue(pair.Key, out var path) || !pair.Value.SequenceEqual(path)))
                throw new InvalidOperationException("Prefab 对象 fileID 或结构已改变。");
            if (before.Identities != after.Identities)
                throw new InvalidOperationException("Prefab 组件的持久身份已改变。");
        }

        internal static string PersistentIdentities(Transform root)
        {
            var identities = new List<string>();
            void Walk(Transform target, string path)
            {
                var objects = new List<UnityEngine.Object> { target.gameObject };
                objects.AddRange(target.GetComponents<Component>());
                for (int i = 0; i < objects.Count; i++)
                {
                    var value = objects[i];
                    if (value == null) identities.Add(path + ":" + i + ":missing");
                    else if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(value, out string guid, out long id))
                        identities.Add(path + ":" + i + ":" + guid + ":" + id);
                    else throw new InvalidOperationException("无法确定 Prefab 对象的持久身份。");
                }
                for (int i = 0; i < target.childCount; i++) Walk(target.GetChild(i), path + "/" + i);
            }
            Walk(root, "");
            return string.Join("\n", identities);
        }


        private static string MaskSelected(string json, HashSet<PsdSyncField> fields)
        {
            if (fields == null) return json;
            if (fields.Contains(PsdSyncField.Name))
                json = Regex.Replace(json, "\"m_Name\"\\s*:\\s*\"(?:\\\\.|[^\"\\\\])*\"", "\"m_Name\":\"<selected>\"");
            if (fields.Contains(PsdSyncField.Position))
            {
                foreach (string property in new[] { "m_AnchoredPosition", "m_LocalPosition" })
                    json = Regex.Replace(json, "\"" + property + "\"\\s*:\\s*\\{[^{}]*\\}", match =>
                        Regex.Replace(match.Value, "\"[xy]\"\\s*:\\s*[-+0-9.eE]+", axis =>
                            axis.Value.Substring(0, axis.Value.IndexOf(':') + 1) + "\"<selected>\""));
            }
            return json;
        }

        // 对全部对象/组件做序列化比较，包括未配对节点、材质、事件和其他未选属性。
        // 内部引用以结构路径标识，外部引用以 GUID/fileID 标识，不比较临时实例 ID。
        private static Dictionary<string, string> SerializedState(Transform root,
            IReadOnlyDictionary<Transform, string> stablePaths = null, bool ignoreTransformTopology = false)
        {
            var objects = new Dictionary<UnityEngine.Object, string>();
            void Walk(Transform target, string path)
            {
                if (stablePaths != null)
                {
                    if (!stablePaths.TryGetValue(target, out path))
                        throw new InvalidOperationException("序列化验证出现未审核的层级对象。");
                }
                objects.Add(target.gameObject, path + ":go");
                var components = target.GetComponents<Component>();
                for (int i = 0; i < components.Length; i++)
                {
                    if (components[i] == null) throw new InvalidOperationException("Prefab 有丢失脚本，不能安全逐字段写入。");
                    objects.Add(components[i], path + ":component:" + i + ":" + components[i].GetType().AssemblyQualifiedName);
                }
                for (int i = 0; i < target.childCount; i++) Walk(target.GetChild(i), path + "/" + i);
            }
            Walk(root, "");
            string Reference(UnityEngine.Object value)
            {
                if (value == null) return "null";
                if (objects.TryGetValue(value, out var key)) return "local:" + key;
                if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(value, out string guid, out long id))
                    return "asset:" + guid + ":" + id;
                throw new InvalidOperationException("Prefab 包含无法核实的外部场景引用。");
            }
            var state = new Dictionary<string, string>();
            foreach (var pair in objects)
            {
                using var jsonReader = new JsonTextReader(new StringReader(EditorJsonUtility.ToJson(pair.Key)))
                    { DateParseHandling = DateParseHandling.None };
                var json = JObject.Load(jsonReader);
                var body = json.Properties().Single().Value;
                using var serialized = new SerializedObject(pair.Key);
                using var property = serialized.GetIterator();
                while (property.Next(true))
                {
                    if (property.propertyType != SerializedPropertyType.ObjectReference) continue;
                    // EditorJson 对预览场景内的有效引用写 instanceID=0，对持久资源则写 GUID/fileID。
                    // 直接读实际对象，仅以统一结构键重写比较资料，不改资源本身。
                    string path = property.propertyPath.Replace(".Array.data[", "[");
                    var token = body.SelectToken(path);
                    if (token == null) continue; // 脚本等隐式身份另做组件校验。
                    var referenced = property.objectReferenceValue;
                    if (referenced == null && (property.objectReferenceInstanceIDValue != 0 ||
                        token is JObject obj && obj["fileID"]?.Value<long>() is long fileId && fileId != 0))
                        throw new InvalidOperationException("Prefab 含有无法解析的对象引用：" + property.propertyPath);
                    token.Replace(new JValue(Reference(referenced)));
                }
                if (ignoreTransformTopology && pair.Key is Transform && body is JObject transformBody)
                {
                    // 仅拓扑事务忽略这三个属性；其合法变化另以旧 fileID 的精确索引路径验证。
                    transformBody.Remove("m_Father");
                    transformBody.Remove("m_Children");
                    transformBody.Remove("m_RootOrder");
                }
                state.Add(pair.Value, json.ToString(Formatting.None));
            }
            return state;
        }
    }
}
