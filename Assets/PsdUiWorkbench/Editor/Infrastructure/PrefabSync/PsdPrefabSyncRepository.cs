using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    public static class PsdPrefabSyncRepository
    {
        public const string ConfigFolder = "Assets/PsdUiWorkbench/Configs/PrefabSync";
        private static readonly ConditionalWeakTable<PsdPrefabSyncConfig, ConfigStamp> Stamps =
            new ConditionalWeakTable<PsdPrefabSyncConfig, ConfigStamp>();

        private sealed class ConfigStamp
        {
            internal string Path, Json;
            internal byte[] Bytes, Meta;
        }

        internal static bool IsLivePrefab(string guid, out string path)
        {
            path = string.IsNullOrEmpty(guid) ? null : AssetDatabase.GUIDToAssetPath(guid);
            return !string.IsNullOrEmpty(path) && path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(path) && string.Equals(guid,
                    AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets), StringComparison.OrdinalIgnoreCase) &&
                AssetDatabase.LoadAssetAtPath<GameObject>(path) != null;
        }

        // 将确认时的旧主身份与配置版本绑定；只有本次显式重建才能消费。
        internal sealed class PrimaryRebuild
        {
            private readonly ConfigStamp _stamp;
            private readonly PsdPrefabSyncVersion _previous;
            internal string PsdGuid { get; }
            internal string MissingGuid { get; }

            private PrimaryRebuild(ConfigStamp stamp, string psdGuid, string missingGuid, PsdPrefabSyncVersion previous)
            {
                _stamp = stamp; PsdGuid = psdGuid; MissingGuid = missingGuid; _previous = previous;
            }

            internal static PrimaryRebuild Capture(string psdGuid, string missingGuid)
            {
                RequireGuid(missingGuid);
                var config = Load(psdGuid);
                try
                {
                    if (!string.Equals(config.PrimaryPrefabGuid, missingGuid, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("主关联已变化，未重新生成。");
                    if (!Stamps.TryGetValue(config, out var stamp))
                        throw new InvalidOperationException("无法核实主关联配置快照。");
                    var rebuild = new PrimaryRebuild(stamp, psdGuid, missingGuid,
                        config.Versions.SingleOrDefault(version =>
                            string.Equals(version.PrefabGuid, missingGuid, StringComparison.OrdinalIgnoreCase)));
                    rebuild.RequireCurrent();
                    return rebuild;
                }
                finally { UnityEngine.Object.DestroyImmediate(config); }
            }

            internal void RequireCurrent()
            {
                var stored = AssetDatabase.LoadAssetAtPath<PsdPrefabSyncConfig>(_stamp.Path);
                if (stored == null || EditorUtility.IsDirty(stored) || CanonicalJson(stored) != _stamp.Json ||
                    !SameBytes(_stamp.Bytes, _stamp.Path) || !SameBytes(_stamp.Meta, _stamp.Path + ".meta"))
                    throw new InvalidOperationException("主关联或历史记录已变化，请重新确认重建。");
                bool live = IsLivePrefab(MissingGuid, out string formerPath);
                if (File.Exists(formerPath))
                {
                    string current = AssetDatabase.AssetPathToGUID(formerPath, AssetPathToGUIDOptions.OnlyExistingAssets);
                    if (live || string.IsNullOrEmpty(current) || string.Equals(current, MissingGuid, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("原主 Prefab 已恢复或尚未完成导入，不再允许重建。");
                }
            }

            internal PsdWorkbenchStructureGroup FindCanvasAlias(PsdWorkbenchStructureState structure, PsdDocumentSnapshot effective)
                => PsdPrefabSyncSnapshotReader.ResolveMissingCanvasAlias(_previous, structure, effective);

            internal string GetBuildPath(PsdPrefabPlan plan, string target)
            {
                RequireCurrent();
                PsdGeneratedTextAssets.RequireExactOutput(plan, target);
                // 同一 Editor 会话内，Unity 在已删除路径上保存时可能复用旧 GUID。先在无历史的路径生成。
                string parent = Path.GetDirectoryName(target).Replace('\\', '/');
                string staging = parent + "/PsdRebuild-" + Guid.NewGuid().ToString("N").Substring(0, 16) + "/" + Path.GetFileName(target);
                PsdGeneratedTextAssets.RequireExactOutput(plan, staging);
                return staging;
            }

            internal PsdPrefabArtifact Publish(PsdPrefabPlan plan, PsdPrefabArtifact artifact, string target)
            {
                RequireCurrent();
                PsdGeneratedTextAssets.RequireExactOutput(plan, target);
                var original = PrefabSyncAssetSnapshot.Capture(artifact.AssetPath);
                string stagingFolder = Path.GetDirectoryName(original.Path).Replace('\\', '/');
                string targetFolder = Path.GetDirectoryName(target).Replace('\\', '/');
                string stagingFolderGuid = AssetDatabase.AssetPathToGUID(stagingFolder, AssetPathToGUIDOptions.OnlyExistingAssets);
                if (string.Equals(original.Guid, MissingGuid, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(Hash(original.Bytes), artifact.FileHash, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(Path.GetDirectoryName(stagingFolder).Replace('\\', '/'), targetFolder, StringComparison.Ordinal) ||
                    !Path.GetFileName(stagingFolder).StartsWith("PsdRebuild-", StringComparison.Ordinal) ||
                    Path.GetFileName(original.Path) != Path.GetFileName(target) || string.IsNullOrEmpty(stagingFolderGuid))
                    throw new InvalidOperationException("未能核实生成产物的身份；没有移动任何文件。");
                string stagedParts = Path.ChangeExtension(original.Path, null) + " Parts";
                string targetParts = Path.ChangeExtension(target, null) + " Parts";
                string partsGuid = AssetDatabase.IsValidFolder(stagedParts)
                    ? AssetDatabase.AssetPathToGUID(stagedParts, AssetPathToGUIDOptions.OnlyExistingAssets) : null;
                if (PsdGeneratedTextAssets.Occupied(stagedParts) && string.IsNullOrEmpty(partsGuid))
                    throw new IOException("不能核实生成的 Parts 目录。");
                try
                {
                    if (partsGuid != null) MoveNewAsset(stagedParts, targetParts, partsGuid);
                    RequireCurrent();
                    original.EnsureUnchanged();
                    MoveNewAsset(original.Path, target, original.Guid);
                    var published = PrefabSyncAssetSnapshot.Capture(target);
                    if (published.Guid != original.Guid || published.Identities != original.Identities ||
                        !published.Bytes.SequenceEqual(original.Bytes) || !published.Meta.SequenceEqual(original.Meta))
                        throw new IOException("移动后 Prefab 文件或持久对象身份不一致。");
                    // 移动时保持文件名和所有序列化字节；仅清理本事务的、已空的目录。
                    if (AssetDatabase.AssetPathToGUID(stagingFolder, AssetPathToGUIDOptions.OnlyExistingAssets) == stagingFolderGuid &&
                        Directory.Exists(stagingFolder) && !Directory.EnumerateFileSystemEntries(stagingFolder).Any())
                        AssetDatabase.DeleteAsset(stagingFolder);
                    return new PsdPrefabArtifact(target, artifact.Manifest, artifact.FileHash);
                }
                catch (Exception exception)
                {
                    // 仅当主文件未移动时，才把本次拥有的 Parts 放回暂存位置。保留已生成资产以便明确处理。
                    string current = AssetDatabase.GUIDToAssetPath(original.Guid);
                    if (partsGuid != null && AssetDatabase.GUIDToAssetPath(partsGuid) == targetParts && current == original.Path)
                    {
                        try { MoveNewAsset(targetParts, stagedParts, partsGuid); }
                        catch (Exception rollback)
                        {
                            throw new IOException("发布失败，Parts 未能放回；请检查：" + current + " 与 " + targetParts,
                                new AggregateException(exception, rollback));
                        }
                    }
                    throw new IOException("发布未通过校验，已生成的文件位置：" + current + "\n" + exception.Message, exception);
                }
            }

            private static void MoveNewAsset(string from, string to, string guid)
            {
                if (PsdGeneratedTextAssets.Occupied(to) ||
                    AssetDatabase.AssetPathToGUID(from, AssetPathToGUIDOptions.OnlyExistingAssets) != guid)
                    throw new IOException("源身份变化或目标已占用，不覆盖：" + to);
                string message = AssetDatabase.MoveAsset(from, to);
                if (!string.IsNullOrEmpty(message) || AssetDatabase.GUIDToAssetPath(guid) != to)
                    throw new IOException("无法移动本次生成的资产：" + message);
            }
        }

        public static string GetConfigPath(string psdGuid)
        {
            RequireGuid(psdGuid);
            return ConfigFolder + "/" + psdGuid.ToLowerInvariant() + ".asset";
        }

        public static PsdPrefabSyncConfig Load(string psdGuid)
        {
            string path = GetConfigPath(psdGuid);
            var stored = AssetDatabase.LoadAssetAtPath<PsdPrefabSyncConfig>(path);
            if (stored == null && (File.Exists(path) || File.Exists(path + ".meta")))
                throw new IOException("同步配置路径被其他资产占用：" + path);
            if (stored != null)
            {
                Validate(stored);
                if (!string.Equals(stored.PsdGuid, psdGuid, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("同步配置中的 PSD GUID 与文件路径不一致。");
            }
            var clone = ScriptableObject.CreateInstance<PsdPrefabSyncConfig>();
            if (stored != null) JsonUtility.FromJsonOverwrite(CanonicalJson(stored), clone);
            else clone.PsdGuid = psdGuid;
            clone.hideFlags = HideFlags.HideAndDontSave;
            Stamps.Add(clone, Stamp(path, stored));
            return clone;
        }

        public static void Save(PsdPrefabSyncConfig config)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            string path = GetConfigPath(config.PsdGuid);
            Validate(config);
            EnsureFolder(ConfigFolder);
            var stored = AssetDatabase.LoadAssetAtPath<PsdPrefabSyncConfig>(path);
            bool exists = stored != null;
            if (!exists && (File.Exists(path) || File.Exists(path + ".meta") || Directory.Exists(path)))
                throw new IOException("同步配置路径已被占用：" + path);
            if (exists && EditorUtility.IsDirty(stored))
                throw new InvalidOperationException("同步配置存在未保存更改，不能覆盖。");
            if (Stamps.TryGetValue(config, out var stamp))
            {
                if (stamp.Path != path || stamp.Json != (exists ? CanonicalJson(stored) : null) ||
                    !SameBytes(stamp.Bytes, path) || !SameBytes(stamp.Meta, path + ".meta"))
                    throw new InvalidOperationException("同步配置在读取后已经改变，请重新加载。");
            }
            else if (exists)
                throw new InvalidOperationException("覆盖现有配置前必须使用 Load 取得独立审核副本。");
            byte[] bytes = exists ? File.ReadAllBytes(path) : null;
            byte[] meta = exists ? File.ReadAllBytes(path + ".meta") : null;
            string before = exists ? CanonicalJson(stored) : null;
            string after = CanonicalJson(config);
            bool created = false;
            try
            {
                if (!exists)
                {
                    stored = ScriptableObject.CreateInstance<PsdPrefabSyncConfig>();
                    JsonUtility.FromJsonOverwrite(after, stored);
                    created = true;
                    AssetDatabase.CreateAsset(stored, path);
                }
                else JsonUtility.FromJsonOverwrite(after, stored);
                EditorUtility.SetDirty(stored);
                AssetDatabase.SaveAssetIfDirty(stored);
                if (!File.Exists(path) || CanonicalJson(stored) != after)
                    throw new IOException("同步配置保存校验失败。");
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                var reloaded = AssetDatabase.LoadAssetAtPath<PsdPrefabSyncConfig>(path);
                if (reloaded == null || CanonicalJson(reloaded) != after)
                    throw new IOException("同步配置保存重读校验失败。");
                stored = reloaded;
                Stamps.Remove(config);
                Stamps.Add(config, Stamp(path, stored));
            }
            catch
            {
                if (exists)
                {
                    JsonUtility.FromJsonOverwrite(before, stored);
                    EditorUtility.ClearDirty(stored);
                    File.WriteAllBytes(path, bytes);
                    File.WriteAllBytes(path + ".meta", meta);
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                }
                else if (created) AssetDatabase.DeleteAsset(path);
                else if (stored != null) UnityEngine.Object.DestroyImmediate(stored);
                throw;
            }
        }

        internal static void CommitButtonGroupRemap(string psdGuid, PsdPrefabButtonGroupRemap.Preview preview,
            PsdDocumentSnapshot raw, PsdDocumentSnapshot effective, PsdPrefabPlan plan,
            PsdWorkbenchStructureState structure, Func<bool> isCurrent)
        {
            if (preview == null || raw?.AssetGuid != psdGuid || isCurrent == null || !isCurrent())
                throw new InvalidOperationException("改配草稿已过期，请重新读取。");
            var config = Load(psdGuid);
            try
            {
                var index = config.Versions.FindIndex(version => version.PrefabGuid == preview.Version.PrefabGuid);
                if (index < 0) throw new InvalidOperationException("关联版本已改变，未保存改配。");
                var version = config.Versions[index];
                var before = (PrefabSyncReadResult)PsdPrefabSyncSnapshotReader.Read(raw, plan, preview.Rows.Snapshot.Path,
                    PsdPrefabSyncSnapshotReader.IncludeWorkbenchGroups(version, structure), version.ObjectsAtExport, version.ContentFileId);
                var choice = PsdPrefabButtonGroupRemap.Find(version, before, effective, plan)
                    .SingleOrDefault(item => item.Group == preview.Choice.Group && item.Container == preview.Choice.Container);
                var checkedPreview = PsdPrefabButtonGroupRemap.Build(choice, preview.Target, version, before, raw, effective, plan, structure);
                if (JsonUtility.ToJson(checkedPreview.Version) != JsonUtility.ToJson(preview.Version) ||
                    !preview.Rows.Snapshot.Bytes.SequenceEqual(checkedPreview.Rows.Snapshot.Bytes) || !isCurrent())
                    throw new InvalidOperationException("背景、成员或配置在预览后已改变，未保存改配。");
                config.Versions[index] = checkedPreview.Version;
                Save(config);
            }
            finally { UnityEngine.Object.DestroyImmediate(config); }
        }

        internal static void KeepPrefabPosition(PsdDocumentSnapshot raw, PsdDocumentSnapshot effective, PsdPrefabPlan plan,
            PsdWorkbenchStructureState structure, string prefabGuid, PsdKeptPrefabPosition expected, Func<bool> isCurrent)
        {
            const string stale = "位置、配对或审核上下文已改变，未保存记录，请重新读取。";
            if (raw == null || effective?.AssetGuid != raw.AssetGuid || plan?.AssetGuid != raw.AssetGuid ||
                expected?.IsValid != true || isCurrent == null || !isCurrent())
                throw new InvalidOperationException(stale);
            var config = Load(raw.AssetGuid);
            try
            {
                var version = config.Versions.SingleOrDefault(item =>
                    string.Equals(item.PrefabGuid, prefabGuid, StringComparison.OrdinalIgnoreCase));
                string path = version == null ? "" : AssetDatabase.GUIDToAssetPath(version.PrefabGuid);
                if (string.IsNullOrEmpty(path)) throw new InvalidOperationException(stale);
                var read = (PrefabSyncReadResult)PsdPrefabSyncSnapshotReader.Read(raw, plan, path,
                    PsdPrefabSyncSnapshotReader.IncludeWorkbenchGroups(version, structure), version.ObjectsAtExport, version.ContentFileId);
                var differences = PsdPrefabSyncSnapshotReader.CompareWithStructure(version, read, structure,
                    PsdPrefabSyncSnapshotReader.ReadHierarchy(read), effective);
                if (!differences.Any(diff => diff.LayerId == expected.LayerId && diff.Field == PsdSyncField.Position &&
                        diff.Status == PsdSyncStatus.PrefabOnly) ||
                    !read.KeepPositionCandidates.TryGetValue(expected.LayerId, out var verified) || !verified.Matches(expected))
                    throw new InvalidOperationException(stale);
                if (!isCurrent()) throw new InvalidOperationException(stale);
                read.Snapshot.EnsureUnchanged();
                version.KeptPrefabPositions ??= new List<PsdKeptPrefabPosition>();
                version.KeptPrefabPositions.RemoveAll(item => item.LayerId == verified.LayerId);
                version.KeptPrefabPositions.Add(verified);
                Save(config);
            }
            finally { UnityEngine.Object.DestroyImmediate(config); }
        }

        public static void Register(string psdGuid, string prefabGuid, IReadOnlyList<PsdSyncEntry> entries,
            IReadOnlyList<PsdSyncPrefabObject> objectsAtExport = null)
        {
            RequireGuid(prefabGuid);
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            var config = Load(psdGuid);
            try
            {
                if (config.Versions.Any(v => string.Equals(v.PrefabGuid, prefabGuid, StringComparison.OrdinalIgnoreCase)))
                    return; // 正式重导出也不能悄悄重置用户已经确认的基线。
                if (string.IsNullOrEmpty(config.PrimaryPrefabGuid)) config.PrimaryPrefabGuid = prefabGuid;
                var version = new PsdPrefabSyncVersion { PrefabGuid = prefabGuid };
                version.Entries = entries.Select(CloneEntry).ToList();
                version.ObjectsAtExport = objectsAtExport?.ToList() ?? new List<PsdSyncPrefabObject>();
                config.Versions.Add(version);
                Save(config);
            }
            finally { UnityEngine.Object.DestroyImmediate(config); }
        }

        // 只用于已通过精确路径新建门禁的正式导出；不能用于把现有 Prefab 的状态当作基线。
        public static void RegisterNewExport(PsdDocumentSnapshot document, PsdPrefabPlan plan,
            PsdPrefabArtifact artifact, string inputStamp, PsdWorkbenchStructureState structure = null)
            => RegisterExport(document, plan, artifact, inputStamp, structure, null, null);

        internal static void RegisterRebuiltPrimary(PrimaryRebuild rebuild, PsdDocumentSnapshot document, PsdPrefabPlan plan,
            PsdPrefabArtifact artifact, string inputStamp, PsdWorkbenchStructureState structure, int? projectedAliasId)
            => RegisterExport(document, plan, artifact, inputStamp, structure,
                rebuild ?? throw new ArgumentNullException(nameof(rebuild)), projectedAliasId);

        private static void RegisterExport(PsdDocumentSnapshot document, PsdPrefabPlan plan, PsdPrefabArtifact artifact,
            string inputStamp, PsdWorkbenchStructureState structure, PrimaryRebuild rebuild, int? projectedAliasId)
        {
            if (document == null || plan == null || artifact?.Manifest == null)
                throw new ArgumentException("需要完整的新建导出产物和清单。");
            if (rebuild != null)
            {
                if (!string.Equals(rebuild.PsdGuid, document.AssetGuid, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("重建请求与导出文档不一致。");
                rebuild.RequireCurrent();
            }
            if (!string.Equals(artifact.Manifest.SnapshotHash, PsdPrefabManifest.HashPlan(plan), StringComparison.Ordinal))
                throw new InvalidOperationException("正式导出的节点计划已变化。");
            var paths = artifact.Manifest.Entries.ToDictionary(entry => entry.LayerId, entry => entry.ContainerIndices.ToArray());
            var materialized = PrefabSyncAssetSnapshot.Capture(artifact.AssetPath);
            long contentId = 0;
            if (artifact.Manifest.ContentContainerIndices != null)
            {
                var content = PrefabSyncAssetSnapshot.Project(materialized.Root, artifact.Manifest.ContentContainerIndices);
                contentId = materialized.FileId(content);
                if (contentId == 0 || !PsdPrefabContentScope.IsSafeContainer(content, materialized.Root) ||
                    !PsdPrefabSyncSnapshotReader.IsLogicalRootStretch(content, materialized.Root))
                    throw new InvalidOperationException("正式导出缺少已核实的画布容器。");
            }
            string aliasKey = "";
            if (projectedAliasId.HasValue)
            {
                var alias = rebuild?.FindCanvasAlias(structure, PsdWorkbenchStructurePlanner.Project(document, structure));
                if (alias == null || alias.Id != projectedAliasId || contentId == 0 || plan.Nodes.Any(node =>
                        node.Id == projectedAliasId || node.ParentId == projectedAliasId))
                    throw new InvalidOperationException("重建后的 Content 与原画布分组身份不一致，未设为主 Prefab。");
                aliasKey = alias.Key;
            }
            var mapping = PsdPrefabSyncSnapshotReader.CaptureExport(plan, artifact.AssetPath, paths, contentId);
            var read = (PrefabSyncReadResult)PsdPrefabSyncSnapshotReader.Read(document, plan, artifact.AssetPath, mapping,
                contentFileId: contentId);
            var snapshot = read.Snapshot;
            if (!read.Any(entry => entry.FileId != 0) || read.Any(entry => entry.FileId != 0 && entry.Prefab == null) ||
                !string.Equals(artifact.FileHash, Hash(snapshot.Bytes), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("导出产物或对象身份在登记前已变化。");
            var config = Load(document.AssetGuid);
            try
            {
                var existing = config.Versions.FindIndex(version =>
                    string.Equals(version.PrefabGuid, snapshot.Guid, StringComparison.OrdinalIgnoreCase));
                if (rebuild != null && (existing >= 0 || string.Equals(rebuild.MissingGuid, snapshot.Guid, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("重建产物没有全新的 GUID，保留原历史。");
                if (existing >= 0)
                {
                    var old = config.Versions[existing];
                    var former = old.Entries.Where(entry => entry.FileId != 0).Select(entry => entry.FileId).ToArray();
                    if (former.Length == 0 || former.Any(snapshot.Paths.ContainsKey) ||
                        old.ObjectsAtExport.Any(entry => entry != null && snapshot.Paths.ContainsKey(entry.FileId)))
                        throw new InvalidOperationException("同一 Prefab 仍有可用历史记录，未重置已登记基线。");
                }
                var entries = read.Select(CloneEntry).ToList();
                var localGroups = (structure?.Groups ?? new List<PsdWorkbenchStructureGroup>()).ToDictionary(group => group.Id);
                var localEntries = entries.Where(entry => entry.Psd == null && entry.Workbench != null).ToArray();
                if (localEntries.Any(entry => !localGroups.ContainsKey(entry.LayerId)))
                    throw new InvalidOperationException("导出清单包含身份未核实的工作台分组。");
                foreach (var entry in entries)
                    if (entry.FileId == 0 && entry.Psd != null && entry.Workbench == null && entry.Prefab == null)
                        entry.BaselineFields = -1; // 已核实该 PSD 图层本次没有导出，不是待配对。
                var version = new PsdPrefabSyncVersion
                {
                    PrefabGuid = snapshot.Guid, Entries = entries,
                    ContentFileId = contentId, CanvasAliasGroupKey = aliasKey,
                    ObjectsAtExport = PsdPrefabSyncSnapshotReader.PrefabObjects(read).ToList(),
                    WorkbenchGroups = localEntries.Select(entry => new PsdSyncWorkbenchGroup
                    {
                        LocalId = entry.LayerId, Key = localGroups[entry.LayerId].Key
                    }).ToList(),
                    ExportInputStamp = inputStamp, ExportArtifactHash = artifact.FileHash,
                    ExportDependencyHash = AssetDatabase.GetAssetDependencyHash(artifact.AssetPath).ToString(),
                    ScrollListGroups = PsdScrollListReview.Capture(plan, read),
                    ScrollListInputOnlyLayerIds = plan.Nodes.Where(node => node.IsScrollList &&
                        PsdPrefabSyncSnapshotReader.ReplacedLayers(plan).Contains(node.Id) &&
                        read.ByLayer[node.Id].FileId == 0).Select(node => node.Id).ToArray()
                };
                if (existing < 0) config.Versions.Add(version);
                else config.Versions[existing] = version;
                if (rebuild != null)
                {
                    rebuild.RequireCurrent();
                    config.PrimaryPrefabGuid = snapshot.Guid;
                }
                else if (!IsLivePrefab(config.PrimaryPrefabGuid, out _))
                    config.PrimaryPrefabGuid = snapshot.Guid;
                snapshot.EnsureUnchanged();
                Save(config);
            }
            finally { UnityEngine.Object.DestroyImmediate(config); }
        }

        public static bool IsUnchangedExport(PsdDocumentSnapshot document, PsdPrefabPlan plan, string path, string inputStamp,
            PsdPrefabSyncVersion version, PsdWorkbenchStructureState structure = null)
        {
            if (version == null || string.IsNullOrEmpty(inputStamp) || version.ExportInputStamp != inputStamp ||
                string.IsNullOrEmpty(version.ExportArtifactHash) || string.IsNullOrEmpty(version.ExportDependencyHash) ||
                version.ExportDependencyHash != AssetDatabase.GetAssetDependencyHash(path).ToString())
                return false;
            var mappings = PsdPrefabSyncSnapshotReader.IncludeWorkbenchGroups(version, structure);
            var read = (PrefabSyncReadResult)PsdPrefabSyncSnapshotReader.Read(document, plan, path, mappings,
                version.ObjectsAtExport, version.ContentFileId);
            if (!string.Equals(version.PrefabGuid, read.Snapshot.Guid, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(version.ExportArtifactHash, Hash(read.Snapshot.Bytes), StringComparison.OrdinalIgnoreCase) ||
                !read.Any(entry => entry.Prefab != null) || read.Any(entry => entry.FileId != 0 && entry.Prefab == null))
                return false;
            var replaced = PsdPrefabSyncSnapshotReader.ReplacedLayers(plan);
            var localGroups = (structure?.Groups ?? new List<PsdWorkbenchStructureGroup>()).Select(group => group.Id).ToHashSet();
            return PsdScrollListReview.StructureDifferences(version, read).Any() == false &&
                PsdPrefabSyncPlanner.Compare(mappings, read).All(row => row.Status == PsdSyncStatus.Consistent ||
                       localGroups.Contains(row.LayerId) ||
                       (row.Status == PsdSyncStatus.Unmapped && replaced.Contains(row.LayerId))) &&
                PsdPrefabSyncSnapshotReader.PrefabOnlyTopology(read, version.ObjectsAtExport).Count == 0;
        }

        private static string Hash(byte[] bytes)
        {
            using var sha = System.Security.Cryptography.SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "");
        }

        internal static PsdSyncEntry CloneEntry(PsdSyncEntry entry)
        {
            if (entry == null) return null;
            return new PsdSyncEntry
            {
                LayerId = entry.LayerId, FileId = entry.FileId, BaselineFields = entry.BaselineFields,
                PsdPreferredFields = entry.PsdPreferredFields, Psd = CloneValues(entry.Psd),
                Workbench = CloneValues(entry.Workbench), Prefab = CloneValues(entry.Prefab),
                PresentColumns = entry.PresentColumns
            };
        }

        private static PsdSyncValues CloneValues(PsdSyncValues value) => value == null ? null : new PsdSyncValues
        {
            Name = value.Name ?? string.Empty, Visible = value.Visible, HasPosition = value.HasPosition,
            X = value.X, Y = value.Y, ParentId = value.ParentId, Order = value.Order
        };

        [Serializable]
        private sealed class ConfigData
        {
            public string PsdGuid, PrimaryPrefabGuid, OriginalStem, ManagedStem;
            public List<PsdPrefabSyncVersion> Versions;
        }

        // Unity 会物化内联 null 类；持久比较明确按 PresentColumns，而不是依赖空对象的 JSON 形状。
        private static string CanonicalJson(PsdPrefabSyncConfig config)
        {
            var data = new ConfigData
            {
                PsdGuid = config.PsdGuid ?? string.Empty, PrimaryPrefabGuid = config.PrimaryPrefabGuid ?? string.Empty,
                OriginalStem = config.OriginalStem ?? string.Empty, ManagedStem = config.ManagedStem ?? string.Empty,
                Versions = new List<PsdPrefabSyncVersion>()
            };
            foreach (var version in config.Versions)
            {
                var copy = new PsdPrefabSyncVersion
                {
                    PrefabGuid = version.PrefabGuid, ExportInputStamp = version.ExportInputStamp ?? "",
                    ContentFileId = version.ContentFileId,
                    CanvasAliasGroupKey = version.CanvasAliasGroupKey ?? "",
                    ExportArtifactHash = version.ExportArtifactHash ?? "", ExportDependencyHash = version.ExportDependencyHash ?? ""
                };
                if (version.ObjectsAtExport != null) copy.ObjectsAtExport.AddRange(version.ObjectsAtExport);
                if (version.WorkbenchGroups != null) copy.WorkbenchGroups.AddRange(version.WorkbenchGroups);
                if (version.ImageParentGroups != null) copy.ImageParentGroups.AddRange(version.ImageParentGroups);
                if (version.ScrollListGroups != null) copy.ScrollListGroups.AddRange(version.ScrollListGroups);
                copy.ScrollListInputOnlyLayerIds = version.ScrollListInputOnlyLayerIds ?? Array.Empty<int>();
                if (version.KeptPrefabPositions != null) copy.KeptPrefabPositions.AddRange(version.KeptPrefabPositions);
                foreach (var entry in version.Entries)
                {
                    var cloned = CloneEntry(entry);
                    cloned.PsdData = CloneValues(entry.Psd) ?? new PsdSyncValues { Name = string.Empty };
                    cloned.WorkbenchData = CloneValues(entry.Workbench) ?? new PsdSyncValues { Name = string.Empty };
                    cloned.PrefabData = CloneValues(entry.Prefab) ?? new PsdSyncValues { Name = string.Empty };
                    copy.Entries.Add(cloned);
                }
                data.Versions.Add(copy);
            }
            return JsonUtility.ToJson(data);
        }

        private static void Validate(PsdPrefabSyncConfig config)
        {
            if (!string.IsNullOrEmpty(config.PrimaryPrefabGuid)) RequireGuid(config.PrimaryPrefabGuid);
            if (config.Versions == null) throw new ArgumentException("同步版本列表不能为 null。");
            var versions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var version in config.Versions)
            {
                if (version == null) throw new ArgumentException("同步版本不能为 null。");
                RequireGuid(version.PrefabGuid);
                if (!versions.Add(version.PrefabGuid) || version.Entries == null)
                    throw new ArgumentException("同步版本重复或缺少映射。");
                if (!string.IsNullOrEmpty(version.CanvasAliasGroupKey) && (version.ContentFileId == 0 ||
                    !Guid.TryParseExact(version.CanvasAliasGroupKey, "N", out var canvasKey) || canvasKey == Guid.Empty))
                    throw new ArgumentException("重建时登记的画布分组身份无效。");
                var ids = new HashSet<int>();
                var files = new HashSet<long>();
                foreach (var entry in version.Entries)
                    if (entry == null || !ids.Add(entry.LayerId) ||
                        (entry.FileId != 0 && !files.Add(entry.FileId)))
                        throw new ArgumentException("图层映射重复或无效。");
                var kept = new HashSet<int>();
                foreach (var position in version.KeptPrefabPositions ?? Enumerable.Empty<PsdKeptPrefabPosition>())
                    if (position?.IsValid != true || !kept.Add(position.LayerId))
                        throw new ArgumentException("已确认的 Prefab 位置记录无效或重复。");
                var localIds = new HashSet<int>();
                var localKeys = new HashSet<Guid>();
                foreach (var group in version.WorkbenchGroups ?? Enumerable.Empty<PsdSyncWorkbenchGroup>())
                    if (group == null || group.LocalId >= 0 || group.LocalId == int.MinValue || !localIds.Add(group.LocalId) ||
                        !ids.Contains(group.LocalId) || !Guid.TryParseExact(group.Key, "N", out var key) || key == Guid.Empty || !localKeys.Add(key))
                        throw new ArgumentException("已导出的 Workbench 分组身份无效或重复。");
                var aliases = new HashSet<int>();
                var members = new HashSet<int>();
                var matchedFiles = new HashSet<long>();
                foreach (var alias in version.ImageParentGroups ?? Enumerable.Empty<PsdSyncImageParentGroup>())
                {
                    if (alias == null || alias.GroupLayerId <= 0 || !aliases.Add(alias.GroupLayerId) ||
                        alias.HostLayerId <= 0 || !members.Add(alias.HostLayerId) ||
                        alias.HostFileId == 0 || !matchedFiles.Add(alias.HostFileId) ||
                        alias.ChildLayerIds == null || alias.ChildLayerIds.Length == 0 ||
                        alias.ChildFileIds == null || alias.ChildFileIds.Length != alias.ChildLayerIds.Length ||
                        alias.ChildLayerIds.Any(id => id <= 0 || !members.Add(id)) ||
                        alias.ChildFileIds.Any(id => id == 0 || !matchedFiles.Add(id)))
                        throw new ArgumentException("PSD 图层组与 Prefab 图片父节点的配对无效或重复。");
                }
                if (aliases.Overlaps(members)) throw new ArgumentException("图片父节点分组规则不能嵌套。");
                var scrollRoots = new HashSet<int>();
                var scrollWrappers = new HashSet<long>();
                foreach (var scroll in version.ScrollListGroups ?? Enumerable.Empty<PsdSyncScrollList>())
                {
                    if (scroll == null || !scrollRoots.Add(scroll.GroupLayerId) || scroll.RootFileId == 0 ||
                        !version.Entries.Any(entry => entry.LayerId == scroll.GroupLayerId) ||
                        scroll.ViewportFileId == 0 || scroll.ContentFileId == 0 || scroll.ViewportFileId == scroll.ContentFileId ||
                        scroll.ChildLayerIds == null || scroll.ChildFileIds == null || scroll.ChildLayerIds.Length != scroll.ChildFileIds.Length ||
                        scroll.ChildLayerIds.Distinct().Count() != scroll.ChildLayerIds.Length ||
                        scroll.ChildFileIds.Where(id => id != 0).Distinct().Count() != scroll.ChildFileIds.Count(id => id != 0) ||
                        scroll.ChildPositions == null || scroll.ChildPositions.Length != scroll.ChildLayerIds.Length ||
                        scroll.ChildLayoutStamps == null || scroll.ChildLayoutStamps.Length != scroll.ChildLayerIds.Length ||
                        scroll.WrapperFileIds == null || !scroll.WrapperFileIds.Contains(scroll.ViewportFileId) ||
                        !scroll.WrapperFileIds.Contains(scroll.ContentFileId) ||
                        scroll.WrapperFileIds.Any(id => id == 0 || !scrollWrappers.Add(id)) ||
                        string.IsNullOrEmpty(scroll.TemplateStamp))
                        throw new ArgumentException("正式滚动列表的持久身份无效或重复。");
                }
                var inputOnly = version.ScrollListInputOnlyLayerIds ?? Array.Empty<int>();
                if (inputOnly.Distinct().Count() != inputOnly.Length || inputOnly.Any(id => scrollRoots.Contains(id) ||
                    !version.Entries.Any(entry => entry.LayerId == id)))
                    throw new ArgumentException("嵌套滚动标记的输入基线无效。");
            }
        }

        private static ConfigStamp Stamp(string path, PsdPrefabSyncConfig stored) => new ConfigStamp
        {
            Path = path, Json = stored != null ? CanonicalJson(stored) : null,
            Bytes = File.Exists(path) ? File.ReadAllBytes(path) : null,
            Meta = File.Exists(path + ".meta") ? File.ReadAllBytes(path + ".meta") : null
        };

        private static bool SameBytes(byte[] expected, string path)
            => expected == null ? !File.Exists(path) : File.Exists(path) && expected.SequenceEqual(File.ReadAllBytes(path));

        private static void RequireGuid(string guid)
        {
            if (guid == null || !Regex.IsMatch(guid, "\\A[0-9a-fA-F]{32}\\z"))
                throw new ArgumentException("需要有效的 Unity GUID。", nameof(guid));
        }

        private static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return;
            string parent = Path.GetDirectoryName(path).Replace('\\', '/');
            EnsureFolder(parent);
            string guid = AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
            if (string.IsNullOrEmpty(guid)) throw new IOException("无法创建同步配置目录：" + path);
        }
    }
}
