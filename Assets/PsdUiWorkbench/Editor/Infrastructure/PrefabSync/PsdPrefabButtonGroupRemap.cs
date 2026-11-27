using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;
using TMPro;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;

namespace PsdUiWorkbench.Infrastructure
{
    // 按已保存的对象身份和组件引用识别结构，不监听 Editor 操作，也不按名称改配。
    internal static class PsdPrefabButtonGroupRemap
    {
        internal sealed class Suggestion
        {
            internal readonly int Group, Background;
            internal readonly long Container, OldBackground, Recommended;
            internal readonly IReadOnlyList<int> Members;
            internal readonly IReadOnlyDictionary<long, string> Choices;
            internal readonly string Reason;

            internal Suggestion(int group, int background, long container, long oldBackground, int[] members,
                IDictionary<long, string> choices, long recommended, string reason)
            {
                Group = group; Background = background; Container = container; OldBackground = oldBackground;
                Members = Array.AsReadOnly(members);
                Choices = new System.Collections.ObjectModel.ReadOnlyDictionary<long, string>(choices);
                Recommended = recommended; Reason = reason;
            }
        }

        internal sealed class Preview
        {
            internal readonly Suggestion Choice;
            internal readonly long Target;
            internal readonly PrefabSyncReadResult Rows;
            internal readonly PsdPrefabSyncVersion Version;
            internal readonly IReadOnlyList<PsdSyncDifference> Differences;

            internal Preview(Suggestion choice, long target, PrefabSyncReadResult rows, PsdPrefabSyncVersion version,
                IReadOnlyList<PsdSyncDifference> differences)
            {
                Choice = choice; Target = target; Rows = rows; Version = version; Differences = differences;
            }
        }

        internal static IReadOnlyList<Suggestion> Find(PsdPrefabSyncVersion version, PrefabSyncReadResult read,
            PsdDocumentSnapshot effective, PsdPrefabPlan plan, PsdImageExportOptions managedImageOptions = null)
        {
            if (version == null || effective == null || read == null || plan == null ||
                !string.Equals(version.PrefabGuid, read.Snapshot.Guid, StringComparison.OrdinalIgnoreCase))
                return Array.Empty<Suggestion>();
            var snapshot = read.Snapshot;
            var byFile = read.Where(row => row.FileId != 0).ToDictionary(row => row.FileId);
            var fileLayers = byFile.ToDictionary(pair => pair.Key, pair => pair.Value.LayerId);
            var rawChildren = read.Where(row => row.Psd != null).ToLookup(row => row.Psd.ParentId);
            var plannedChildren = read.Where(row => row.Workbench != null).ToLookup(row => row.Workbench.ParentId);
            var replaced = PsdPrefabSyncSnapshotReader.ReplacedLayers(plan);
            var aliases = version.ImageParentGroups.ToDictionary(rule => rule.GroupLayerId);
            var aliasedMembers = aliases.Values.SelectMany(rule => rule.ChildLayerIds.Append(rule.HostLayerId)).ToHashSet();
            var proposals = new List<Suggestion>();
            UnityPsdDocumentSource source = null;
            PsdImageExportState imageSettings = null;
            bool settingsValid = true;

            (string Guid, long File) ExpectedSprite(PsdNode layer)
            {
                if (imageSettings == null && settingsValid)
                {
                    try
                    {
                        var asset = AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(PsdImageSettingsRepository.GetConfigPath(effective.AssetGuid));
                        settingsValid = asset == null || !EditorUtility.IsDirty(asset);
                        imageSettings = settingsValid ? asset?.Read() ?? new PsdImageExportState() : null;
                    }
                    catch (InvalidOperationException) { settingsValid = false; }
                }
                if (!settingsValid) return default;
                var seen = new HashSet<int>();
                while (layer != null && seen.Add(layer.Id))
                {
                    var reuse = imageSettings.Get(layer.Id).VisualReuse;
                    if (reuse == null)
                    {
                        if (source == null)
                        {
                            source = new UnityPsdDocumentSource();
                            source.Load(effective.AssetGuid);
                        }
                        return Identity(source.Resolve(layer.SpriteId));
                    }
                    if (reuse.IsAsset) return (reuse.SourceAssetGuid, reuse.SourceAssetFileId);
                    layer = effective.Find(reuse.SourceId);
                }
                return default;
            }

            foreach (var row in read)
            {
                if (row.FileId != 0 || row.Psd == null || row.Workbench == null || replaced.Contains(row.LayerId) ||
                    effective.Find(row.LayerId) is not { IsGroup: true, Flatten: false }) continue;
                var members = plannedChildren[row.LayerId].Select(child => child.LayerId).ToArray();
                if (members.Length < 2 || !members.ToHashSet().SetEquals(rawChildren[row.LayerId].Select(child => child.LayerId)) ||
                    members.Any(id => replaced.Contains(id) || effective.Find(id) is not { IsGroup: false, Flatten: false })) continue;
                aliases.TryGetValue(row.LayerId, out var alias);
                if (alias != null && !members.ToHashSet().SetEquals(alias.ChildLayerIds.Append(alias.HostLayerId)) ||
                    alias == null && members.Any(aliasedMembers.Contains)) continue;

                // 有旧规则时，仍然配对的成员才是共同父级的证据；旧背景对象本身可以被重新用作这个父级。
                var peers = members.Where(id => alias?.HostLayerId != id).ToArray();
                var targets = peers.Select(id => snapshot.Find(read.ByLayer[id].FileId)).ToArray();
                if (targets.Any(target => !IsLeaf(target))) continue;
                var container = targets[0].parent;
                if (container == null || targets.Any(target => target.parent != container) || !IsButtonContainer(container, out var button)) continue;
                long containerFile = snapshot.FileId(container);
                if (containerFile == 0 || !snapshot.InContent(containerFile) ||
                    byFile.TryGetValue(containerFile, out var owner) && owner.LayerId != alias?.HostLayerId) continue;
                var parent = PsdPrefabSyncSnapshotReader.PrefabValues(container, fileLayers, snapshot).ParentId;
                if (parent == int.MinValue || !SameCanvasParent(read, parent, row.Psd.ParentId) ||
                    !SameCanvasParent(read, parent, row.Workbench.ParentId)) continue;
                int background;
                if (alias != null)
                {
                    background = alias.HostLayerId;
                    // 原对象消失时走失效配对流程；只是换父级的原 Image 不需要重新配对。
                    if (read.ByLayer[background].FileId != alias.HostFileId || alias.ChildLayerIds.Select((id, i) =>
                        read.ByLayer[id].FileId != alias.ChildFileIds[i]).Any(changed => changed)) continue;
                    var oldTarget = snapshot.Find(alias.HostFileId);
                    if (oldTarget == null || oldTarget != container && (!IsImageLeaf(oldTarget) || oldTarget.parent != container)) continue;
                }
                else
                {
                    var linked = snapshot.FileId(button.targetGraphic == null ? null : button.targetGraphic.transform);
                    if (!byFile.TryGetValue(linked, out var linkedRow) || !members.Contains(linkedRow.LayerId) ||
                        !IsImageLeaf(snapshot.Find(linked))) continue;
                    background = linkedRow.LayerId;
                }
                if (effective.Find(background).SourceKind == PsdLayerKind.Text) continue;
                long oldBackground = read.ByLayer[background].FileId;
                var oldImage = snapshot.Find(oldBackground);
                var choices = new Dictionary<long, string>();
                long recommended = 0;
                string reason = null;
                var linkedImage = button.targetGraphic as Image;
                if (IsImageLeaf(oldImage) && oldImage.parent == container)
                {
                    // 纯重挂：不转移已经有效的图片配对。
                    if (linkedImage != null && linkedImage.transform == oldImage)
                    {
                        choices.Add(oldBackground, PathOf(oldImage));
                        recommended = oldBackground;
                    }
                    else reason = "按钮的 Target Graphic 未指向原背景，不改配已有图层。";
                }
                else
                {
                    var expected = ExpectedSprite(effective.Find(background));
                    var managedPng = settingsValid ? Identity(PsdImageLibrary.FindRegisteredSprite(
                        managedImageOptions ?? PsdImageExportSettings.instance.CaptureGlobal(), effective.AssetGuid, background)) : default;
                    long linkedFile = snapshot.FileId(linkedImage == null ? null : linkedImage.transform);
                    if (linkedFile != 0 && byFile.ContainsKey(linkedFile))
                        reason = "按钮引用的背景已被其他图层配对。";
                    else
                    {
                        foreach (Transform child in container)
                        {
                            long file = snapshot.FileId(child);
                            if (file == 0 || byFile.ContainsKey(file) || !IsImageLeaf(child)) continue;
                            var sprite = child.GetComponent<Image>().sprite;
                            if (sprite == null) continue;
                            var identity = Identity(sprite);
                            if ((expected.File != 0 || managedPng.File != 0) && identity != expected && identity != managedPng) continue;
                            choices.Add(file, PathOf(child));
                        }
                        if ((expected.File != 0 || managedPng.File != 0) && choices.ContainsKey(linkedFile)) recommended = linkedFile;
                        else if (choices.Count == 0) reason = "没有未占用且可核实的背景 Image，保留原差异。";
                        else reason = "不能自动确定背景对应关系，请在右树明确选择。";
                    }
                }
                proposals.Add(new Suggestion(row.LayerId, background, containerFile, oldBackground, members, choices, recommended, reason));
            }
            // 至少有两个源组指向同一容器时，没有唯一结构意图，不生成可提交选项。
            return proposals.GroupBy(item => item.Container).Where(group => group.Count() == 1).Select(group => group.First()).ToArray();
        }

        private static bool SameCanvasParent(PrefabSyncReadResult read, int a, int b)
        {
            if (a == b) return true;
            if (a != 0 && b != 0 || read.Snapshot.ContentFileId == 0) return false;
            int alias = a == 0 ? b : a;
            return alias < 0 && read.ByLayer.TryGetValue(alias, out var row) && row.Psd == null &&
                row.FileId == read.Snapshot.ContentFileId;
        }

        internal static Preview Build(Suggestion suggestion, long target, PsdPrefabSyncVersion version,
            PrefabSyncReadResult read, PsdDocumentSnapshot raw, PsdDocumentSnapshot effective,
            PsdPrefabPlan plan, PsdWorkbenchStructureState structure)
        {
            if (suggestion == null || !suggestion.Choices.ContainsKey(target))
                throw new InvalidOperationException("请选择一个可核实的背景节点。");
            read.EnsureEntriesUnchanged();
            read.Snapshot.EnsureUnchanged();
            var result = JsonUtility.FromJson<PsdPrefabSyncVersion>(JsonUtility.ToJson(version));
            var before = result.Entries.ToDictionary(row => row.LayerId);
            PsdSyncEntry Match(int id) => before.TryGetValue(id, out var row)
                ? PsdPrefabSyncRepository.CloneEntry(row) : new PsdSyncEntry { LayerId = id, BaselineFields = 0 };
            var group = Match(suggestion.Group);
            if (group.FileId != 0) throw new InvalidOperationException("PSD 分组已经配对，请重新读取。");
            var background = Match(suggestion.Background);
            if (background.FileId != suggestion.OldBackground || result.Entries.Any(row =>
                row.LayerId != suggestion.Background && (row.FileId == target || row.FileId == suggestion.Container)))
                throw new InvalidOperationException("配对已被其他图层占用，请重新读取。");
            group.FileId = suggestion.Container;
            background.FileId = target;
            before[suggestion.Group] = group;
            before[suggestion.Background] = background;
            result.Entries = before.Values.OrderBy(row => row.LayerId).ToList();
            result.ImageParentGroups.RemoveAll(rule => rule.GroupLayerId == suggestion.Group);
            var projected = (PrefabSyncReadResult)PsdPrefabSyncSnapshotReader.Read(raw, plan, read.Snapshot.Path,
                PsdPrefabSyncSnapshotReader.IncludeWorkbenchGroups(result, structure), version.ObjectsAtExport, version.ContentFileId);
            if (projected.Snapshot.Identities != read.Snapshot.Identities || !projected.Snapshot.Bytes.SequenceEqual(read.Snapshot.Bytes))
                throw new InvalidOperationException("Prefab 已改变，请重新读取。");

            foreach (int id in suggestion.Members.Append(suggestion.Group))
            {
                var current = projected.ByLayer[id];
                if (current.Psd == null || current.Workbench == null || current.Prefab == null ||
                    (id != suggestion.Group && current.Prefab.ParentId != suggestion.Group))
                    throw new InvalidOperationException("重读时未能验证按钮或它的原有成员。");
                if (!before.TryGetValue(id, out var previous))
                    throw new InvalidOperationException("原有成员未登记，请先修复失效配对。");

                // 只推进预览中确认的结构。等价失败的顺序或父级仍作为独立差异；不抹除可视字段旧基线。
                var fields = id == suggestion.Group
                    ? new[] { PsdSyncField.Presence, PsdSyncField.Parent, PsdSyncField.Order }
                    : new[] { PsdSyncField.Parent, PsdSyncField.Order };
                foreach (var field in fields)
                {
                    if (field == PsdSyncField.Parent && (!SameCanvasParent(projected, current.Psd.ParentId, current.Prefab.ParentId) ||
                        current.Workbench.ParentId != current.Prefab.ParentId) ||
                        field == PsdSyncField.Order && (current.Psd.Order != current.Prefab.Order || current.Workbench.Order != current.Prefab.Order))
                        continue;
                    previous = PsdPrefabSyncPlanner.Advance(previous, current, field);
                }
                // 分组两侧名称不同是这次明确预览的对应关系；不是把 Unity 命名写回 PSD。
                if (id == suggestion.Group || id == suggestion.Background && target != suggestion.OldBackground &&
                    previous.Prefab != null && previous.Psd?.Name == current.Psd.Name && previous.Workbench?.Name == current.Workbench.Name)
                {
                    previous.Psd.Name = current.Psd.Name;
                    previous.Workbench.Name = current.Workbench.Name;
                    previous.Prefab.Name = current.Prefab.Name;
                    previous.BaselineFields |= 1 << (int)PsdSyncField.Name;
                }
                before[id] = previous;
            }
            result.Entries = result.Entries.Select(row => before[row.LayerId]).ToList();
            var differences = PsdPrefabSyncSnapshotReader.CompareWithStructure(result, projected, structure,
                PsdPrefabSyncSnapshotReader.ReadHierarchy(projected), effective);
            return new Preview(suggestion, target, projected, result, differences);
        }

        internal static bool IsButtonContainer(Transform target, out Button button)
        {
            button = target == null ? null : target.GetComponent<Button>();
            return button != null && button.GetType() == typeof(Button) && IsSafeRect(target) &&
                target.GetComponents<Component>().Length == 2;
        }

        private static bool IsImageLeaf(Transform target) => IsLeaf(target) && target.GetComponent<Image>() != null;

        private static bool IsLeaf(Transform target)
        {
            if (!IsSafeRect(target) || target.childCount != 0) return false;
            var components = target.GetComponents<Component>();
            if (target.GetComponent<CanvasRenderer>() == null) return false;
            if (components.Length == 3) return components.Any(component =>
                component != null && (component.GetType() == typeof(Image) || component.GetType() == typeof(TextMeshProUGUI)));
            var text = target.GetComponent<TextMeshProUGUI>();
            return components.Length == 4 && text != null && components.Any(PsdPrefabSyncSnapshotReader.IsTextVisualModifier) &&
                components.All(component => component == target || component == text || component is CanvasRenderer ||
                    PsdPrefabSyncSnapshotReader.IsTextVisualModifier(component));
        }

        private static bool IsSafeRect(Transform target) => target is RectTransform rect && rect.drivenByObject == null &&
            rect.localRotation == Quaternion.identity && rect.localScale == Vector3.one && rect.localPosition.z == 0 &&
            !PrefabUtility.IsPartOfPrefabInstance(target.gameObject) && target.parent is RectTransform &&
            !target.parent.GetComponents<Behaviour>().Any(component => component is ILayoutController && component.enabled);

        private static (string Guid, long File) Identity(Sprite sprite)
            => sprite != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string guid, out long file)
                ? (guid, file) : default;

        private static string PathOf(Transform target)
        {
            var parts = new Stack<string>();
            for (var cursor = target; cursor != null; cursor = cursor.parent) parts.Push(cursor.name);
            return string.Join("/", parts);
        }
    }
}
