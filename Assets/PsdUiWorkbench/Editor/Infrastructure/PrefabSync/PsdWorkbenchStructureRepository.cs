using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    public sealed class PsdWorkbenchStructureRepository : IDisposable
    {
        public const string ConfigFolder = "Assets/PsdUiWorkbench/Configs/Structure";
        private readonly Dictionary<string, Observation> _observed = new Dictionary<string, Observation>(StringComparer.Ordinal);
        private readonly Action<PsdWorkbenchStructureConfig> _saveAsset;
        private bool _disposed;
        private bool _writing;

        // Save 的调用方已经持有新状态；仅已落盘的 Undo/Redo 重载发出此事件。
        public event Action<string> Changed;

        private sealed class Observation
        {
            internal PsdWorkbenchStructureConfig Config;
            internal string Json;
            internal byte[] Bytes, Meta;
        }

        public PsdWorkbenchStructureRepository() : this(config => AssetDatabase.SaveAssetIfDirty(config)) { }

        // 故障注入仅替换当前目标资产的保存边界，绝不全局 SaveAssets。
        internal PsdWorkbenchStructureRepository(Action<PsdWorkbenchStructureConfig> saveAsset)
        {
            _saveAsset = saveAsset ?? throw new ArgumentNullException(nameof(saveAsset));
            Undo.undoRedoPerformed += OnUndoRedo;
        }

        public static string GetConfigPath(string psdGuid)
        {
            return ConfigFolder + "/" + NormalizeGuid(psdGuid) + ".asset";
        }

        public PsdWorkbenchStructureState Load(string psdGuid)
        {
            ThrowIfUnavailable();
            string guid = NormalizeGuid(psdGuid);
            string path = GetConfigPath(guid);
            RequireSafeParents(path);
            var config = Find(path, guid);
            if (config != null)
            {
                // 新实例和重新打开均从磁盘重读，不能把缓存中的旧内容当成当前基线。
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                config = Find(path, guid);
                if (config == null) throw new IOException("工作台结构配置在重读时消失：" + path);
            }
            var observation = Capture(path, config);
            _observed[guid] = observation;
            return ReadState(observation.Json);
        }

        public void Save(string psdGuid, PsdWorkbenchStructureState before, PsdWorkbenchStructureState next, Func<bool> isCurrent = null)
        {
            ThrowIfUnavailable();
            string guid = NormalizeGuid(psdGuid);
            string path = GetConfigPath(guid);
            string beforeJson = CanonicalJson(before);
            string nextJson = CanonicalJson(next);
            if (!_observed.TryGetValue(guid, out var observed))
                throw new InvalidOperationException("保存结构配置前必须先通过本仓储 Load 读取基线。");
            if (observed.Json != beforeJson)
                throw new InvalidOperationException("工作台结构的 expected state 已过期，请重新加载。");
            RequireUnchanged(path, guid, observed, false);
            RequireCurrent(isCurrent);
            if (beforeJson == nextJson) return;

            _writing = true;
            Observation committed;
            try { committed = Persist(path, guid, observed, nextJson, isCurrent); }
            finally { _writing = false; }
            _observed[guid] = committed;

            // 磁盘事务已经提交；Undo 登记失败不得反过来报告为写入失败。
            // 首次创建的 Undo 恢复空状态并保留配置资产，不删除资产或其 GUID。
            RegisterUndo(committed.Config, guid, beforeJson, nextJson);
        }

        private Observation Persist(string path, string guid, Observation before, string nextJson, Func<bool> isCurrent)
        {
            RequireUnchanged(path, guid, before, true);
            RequireCurrent(isCurrent);
            var folders = new List<string>();
            var config = before.Config;
            bool creating = config == null;
            bool touched = false;
            bool diskTouched = false;
            try
            {
                if (creating)
                {
                    EnsureFolder(ConfigFolder, folders);
                    RequireUnchanged(path, guid, before, true);
                    config = ScriptableObject.CreateInstance<PsdWorkbenchStructureConfig>();
                    config.Write(guid, nextJson);
                    // CreateAsset 本身写盘，因此也必须在该调用之前核对上下文。
                    RequireCurrent(isCurrent);
                    if (Occupied(path)) throw new IOException("工作台结构配置路径已被占用：" + path);
                    touched = true;
                    diskTouched = true;
                    AssetDatabase.CreateAsset(config, path);
                    if (AssetDatabase.LoadAssetAtPath<PsdWorkbenchStructureConfig>(path) != config)
                        throw new IOException("工作台结构配置创建失败：" + path);
                }
                else
                {
                    RequireWritable(path);
                    RequireUnchanged(path, guid, before, true);
                    RequireCurrent(isCurrent);
                    touched = true;
                    config.Write(guid, nextJson);
                }

                var writeBaseline = creating ? Capture(path, config) : before;
                EditorUtility.SetDirty(config);
                // 最后一次实际保存前复核；此后不再调用可能过期或抛错的上下文回调。
                RequireCurrent(isCurrent);
                RequireUnchanged(path, guid, writeBaseline, true);
                diskTouched = true;
                _saveAsset(config);
                if (EditorUtility.IsDirty(config) || !File.Exists(path) || !File.Exists(path + ".meta"))
                    throw new IOException("工作台结构配置未成功保存：" + path);
                if (!creating && !SameBytes(before.Meta, path + ".meta"))
                    throw new IOException("工作台结构配置的 .meta 在保存期间发生变化。");
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                var reloaded = Find(path, guid);
                if (reloaded == null || ReadJson(reloaded) != nextJson)
                    throw new IOException("工作台结构配置保存重读校验失败：" + path);
                return Capture(path, reloaded);
            }
            catch (Exception failure)
            {
                try
                {
                    if (diskTouched) Restore(path, guid, before, config, creating);
                    else if (touched)
                    {
                        config.Write(guid, before.Json);
                        EditorUtility.ClearDirty(config);
                    }
                    else if (config != null && !EditorUtility.IsPersistent(config)) UnityEngine.Object.DestroyImmediate(config);
                    RemoveCreatedFolders(folders);
                }
                catch (Exception recovery)
                {
                    throw new AggregateException("结构配置写入失败，且恢复未完成；请保留现场并重新加载。", failure, recovery);
                }
                throw;
            }
        }

        private static void Restore(string path, string guid, Observation before, PsdWorkbenchStructureConfig config, bool creating)
        {
            if (creating)
            {
                // 仅删除本次创建的同一对象，遇到路径被换成别的资产时不扩大恢复范围。
                var current = AssetDatabase.LoadMainAssetAtPath(path);
                if (current != null && current != config)
                    throw new IOException("结构配置路径已被其他资产替换，不能自动删除：" + path);
                if (current == config)
                {
                    if (!AssetDatabase.DeleteAsset(path)) throw new IOException("无法清理本次新建结构配置：" + path);
                }
                else if (File.Exists(path) || File.Exists(path + ".meta"))
                    throw new IOException("无法确认新建结构配置残留的归属：" + path);
                if (config != null && !EditorUtility.IsPersistent(config)) UnityEngine.Object.DestroyImmediate(config);
                return;
            }

            var stored = AssetDatabase.LoadMainAssetAtPath(path);
            if (stored != null && stored != config)
                throw new IOException("结构配置路径已被其他资产替换，不能自动恢复：" + path);
            File.WriteAllBytes(path, before.Bytes);
            RestoreBytes(path + ".meta", before.Meta);
            if (config != null)
            {
                config.Write(guid, before.Json);
                EditorUtility.ClearDirty(config);
            }
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            if (!SameBytes(before.Bytes, path) || !SameBytes(before.Meta, path + ".meta"))
                throw new IOException("结构配置原始字节恢复校验失败：" + path);
        }

        private void RegisterUndo(PsdWorkbenchStructureConfig config, string guid, string beforeJson, string nextJson)
        {
            bool groupStarted = false;
            try
            {
                Undo.IncrementCurrentGroup();
                groupStarted = true;
                int group = Undo.GetCurrentGroup();
                const string label = "PSD 工作台结构同步";
                config.Write(guid, beforeJson);
                Undo.SetCurrentGroupName(label);
                Undo.RegisterCompleteObjectUndo(config, label);
                config.Write(guid, nextJson);
                Undo.CollapseUndoOperations(group);
            }
            catch (Exception exception)
            {
                Debug.LogWarning("结构配置已保存，但未能登记撤销状态：" + exception.Message);
            }
            finally
            {
                config.Write(guid, nextJson);
                EditorUtility.ClearDirty(config);
                if (groupStarted)
                {
                    try { Undo.IncrementCurrentGroup(); }
                    catch (Exception exception) { Debug.LogWarning("结构配置已保存，但未能结束撤销分组：" + exception.Message); }
                }
            }
        }

        private void OnUndoRedo()
        {
            if (_disposed || _writing) return;
            foreach (var pair in _observed.ToArray())
            {
                string guid = pair.Key;
                var before = pair.Value;
                if (before.Config == null) continue;
                string path = GetConfigPath(guid);
                bool diskReloaded = false;
                try
                {
                    string nextJson = ReadJson(before.Config);
                    if (nextJson == before.Json) continue;
                    if (!SameBytes(before.Bytes, path) || !SameBytes(before.Meta, path + ".meta"))
                    {
                        // 另一工作台实例可能已经处理同一次 Unity Undo；重读并认领结果，
                        // 绝不能再用旧字节覆盖它或任何外部更新。
                        EditorUtility.ClearDirty(before.Config);
                        AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                        var reloaded = Find(path, guid);
                        if (reloaded == null) throw new IOException("Undo/Redo 期间结构配置消失。");
                        var current = Capture(path, reloaded);
                        _observed[guid] = current;
                        diskReloaded = true;
                        if (current.Json != nextJson)
                            throw new InvalidOperationException("Undo/Redo 遇到外部结构配置变更，已重读磁盘且未覆盖。");
                        NotifyChanged(guid);
                        continue;
                    }
                    _writing = true;
                    try
                    {
                        // 仅回写本实例打开过、且本次 Undo 真正改变的目标资产。
                        _observed[guid] = Persist(path, guid, before, nextJson, null);
                    }
                    finally { _writing = false; }
                    NotifyChanged(guid);
                }
                catch (Exception exception)
                {
                    // Undo 栈由 Unity 持有，失败不清空全局栈，也不发出成功通知。
                    if (!diskReloaded && before.Config != null)
                    {
                        before.Config.Write(guid, before.Json);
                        EditorUtility.ClearDirty(before.Config);
                    }
                    Debug.LogError("结构配置 Undo/Redo 未能落盘，请重新加载配置：" + exception);
                }
            }
        }

        private void NotifyChanged(string guid)
        {
            var handlers = Changed;
            if (handlers == null) return;
            foreach (Action<string> handler in handlers.GetInvocationList())
            {
                try { handler(guid); }
                catch (Exception exception) { Debug.LogException(exception); }
            }
        }

        private static PsdWorkbenchStructureConfig Find(string path, string guid)
        {
            var main = AssetDatabase.LoadMainAssetAtPath(path);
            if (main == null)
            {
                if (Occupied(path)) throw new IOException("工作台结构配置路径被其他文件或未导入资产占用：" + path);
                return null;
            }
            var config = main as PsdWorkbenchStructureConfig;
            if (config == null || AssetDatabase.LoadAllAssetsAtPath(path).Length != 1)
                throw new IOException("工作台结构配置路径被其他资产占用：" + path);
            if (!string.Equals(config.PsdGuid, guid, StringComparison.OrdinalIgnoreCase))
                throw new IOException("工作台结构配置中的 PSD GUID 与路径不一致。");
            if (EditorUtility.IsDirty(config))
                throw new InvalidOperationException("工作台结构配置存在未保存更改，不能读取或覆盖。");
            if (!File.Exists(path) || !File.Exists(path + ".meta"))
                throw new IOException("工作台结构配置或 .meta 缺失：" + path);
            ReadJson(config);
            return config;
        }

        private static Observation Capture(string path, PsdWorkbenchStructureConfig config)
        {
            return new Observation
            {
                Config = config,
                Json = config == null ? CanonicalJson(new PsdWorkbenchStructureState()) : ReadJson(config),
                Bytes = File.Exists(path) ? File.ReadAllBytes(path) : null,
                Meta = File.Exists(path + ".meta") ? File.ReadAllBytes(path + ".meta") : null
            };
        }

        private static void RequireUnchanged(string path, string guid, Observation expected, bool allowUndoMemory)
        {
            RequireSafeParents(path);
            if (!SameBytes(expected.Bytes, path) || !SameBytes(expected.Meta, path + ".meta"))
                throw new InvalidOperationException("工作台结构配置在读取后已被外部修改，请重新加载。");
            if (expected.Config == null)
            {
                if (Occupied(path)) throw new IOException("工作台结构配置路径已被占用：" + path);
                return;
            }
            if (AssetDatabase.LoadMainAssetAtPath(path) != expected.Config ||
                AssetDatabase.GetAssetPath(expected.Config) != path ||
                !string.Equals(expected.Config.PsdGuid, guid, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("工作台结构配置的资产身份已经变化，请重新加载。");
            if (!allowUndoMemory && (EditorUtility.IsDirty(expected.Config) || ReadJson(expected.Config) != expected.Json))
                throw new InvalidOperationException("工作台结构配置存在未提交更改，请重新加载。");
        }

        private static string ReadJson(PsdWorkbenchStructureConfig config) => CanonicalJson(ReadState(config.StateJson));

        private static PsdWorkbenchStructureState ReadState(string json)
        {
            if (string.IsNullOrEmpty(json)) return new PsdWorkbenchStructureState
            {
                RawStamp = string.Empty,
                Groups = new List<PsdWorkbenchStructureGroup>(),
                Placements = new List<PsdWorkbenchStructurePlacement>()
            };
            string trimmed = json.Trim();
            if (!trimmed.StartsWith("{", StringComparison.Ordinal) || !trimmed.EndsWith("}", StringComparison.Ordinal))
                throw new InvalidOperationException("工作台结构配置状态不是有效 JSON 对象。");
            var state = JsonUtility.FromJson<PsdWorkbenchStructureState>(json);
            if (state == null) throw new InvalidOperationException("工作台结构配置状态为空。");
            Normalize(state);
            return state;
        }

        private static string CanonicalJson(PsdWorkbenchStructureState state)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            if ((state.Groups != null && state.Groups.Any(group => group == null)) ||
                (state.Placements != null && state.Placements.Any(placement => placement == null)) ||
                (state.Receipts != null && state.Receipts.Any(receipt => receipt == null)))
                throw new ArgumentException("工作台结构配置不能包含空组或空放置项。");
            ValidateReceipts(state.Receipts);
            // 先深复制，规范化绝不修改调用方的 before/next。
            var copy = JsonUtility.FromJson<PsdWorkbenchStructureState>(JsonUtility.ToJson(state));
            Normalize(copy);
            return JsonUtility.ToJson(copy);
        }

        private static void Normalize(PsdWorkbenchStructureState state)
        {
            state.RawStamp = state.RawStamp ?? string.Empty;
            state.Groups = state.Groups ?? new List<PsdWorkbenchStructureGroup>();
            state.Placements = state.Placements ?? new List<PsdWorkbenchStructurePlacement>();
            state.Receipts = state.Receipts ?? new List<PsdWorkbenchStructureReceipt>();
            ValidateReceipts(state.Receipts);
            if (state.Groups.Any(group => group == null) || state.Placements.Any(placement => placement == null))
                throw new ArgumentException("工作台结构配置不能包含空组或空放置项。");
            foreach (var group in state.Groups)
            {
                group.Key = group.Key ?? string.Empty;
                group.Name = group.Name ?? string.Empty;
                group.PrefabGuid = group.PrefabGuid ?? string.Empty;
            }
        }

        private static void ValidateReceipts(IReadOnlyList<PsdWorkbenchStructureReceipt> receipts)
        {
            if (receipts == null) return;
            var receiptGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var receipt in receipts)
            {
                if (receipt == null || !Guid.TryParseExact(receipt.PrefabGuid, "N", out _) ||
                    !receiptGuids.Add(receipt.PrefabGuid) || string.IsNullOrEmpty(receipt.HierarchyStamp) ||
                    string.IsNullOrEmpty(receipt.WorkbenchStamp) || receipt.LayerIds == null ||
                    receipt.LayerIds.Distinct().Count() != receipt.LayerIds.Length)
                    throw new ArgumentException("工作台已审核层级的记录无效或重复。");
                // 旧记录未声明字段范围，保留 LayerIds 同时认可 Parent/Order 的历史含义。
                if (!receipt.ScopedFields) continue;
                if (receipt.ParentLayerIds == null || receipt.OrderLayerIds == null ||
                    receipt.ParentLayerIds.Distinct().Count() != receipt.ParentLayerIds.Length ||
                    receipt.OrderLayerIds.Distinct().Count() != receipt.OrderLayerIds.Length ||
                    !receipt.ParentLayerIds.Concat(receipt.OrderLayerIds).ToHashSet().SetEquals(receipt.LayerIds))
                    throw new ArgumentException("工作台已审核层级的字段范围无效或与图层集合不一致。");
            }
        }

        private static string NormalizeGuid(string guid)
        {
            if (guid == null || !Guid.TryParseExact(guid, "N", out _))
                throw new ArgumentException("PSD GUID 必须是 32 位十六进制字符串。", nameof(guid));
            return guid.ToLowerInvariant();
        }

        private static void RequireCurrent(Func<bool> isCurrent)
        {
            if (isCurrent != null && !isCurrent()) throw new OperationCanceledException("工作台上下文已经变化，结构配置未提交。");
        }

        private static bool SameBytes(byte[] expected, string path)
            => expected == null ? !File.Exists(path) : File.Exists(path) && expected.SequenceEqual(File.ReadAllBytes(path));

        private static bool Occupied(string path)
            => File.Exists(path) || Directory.Exists(path) || File.Exists(path + ".meta") || Directory.Exists(path + ".meta") ||
               !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets));

        private static void RequireWritable(string path)
        {
            if (new FileInfo(path).IsReadOnly || new FileInfo(path + ".meta").IsReadOnly ||
                !AssetDatabase.IsOpenForEdit(path, out string reason, StatusQueryOptions.ForceUpdate))
                throw new IOException("工作台结构配置不可写：" + path);
        }

        private static void RequireSafeParents(string path)
        {
            string current = path;
            while (!string.IsNullOrEmpty(current))
            {
                if ((File.Exists(current) || Directory.Exists(current)) &&
                    (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("工作台结构配置不能经过符号链接或重解析路径：" + current);
                current = Path.GetDirectoryName(current)?.Replace('\\', '/');
            }
        }

        private static void EnsureFolder(string path, List<string> created)
        {
            if (AssetDatabase.IsValidFolder(path)) return;
            if (Occupied(path)) throw new IOException("工作台结构配置目录被占用：" + path);
            string parent = Path.GetDirectoryName(path)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(parent)) throw new IOException("无法创建工作台结构配置目录：" + path);
            EnsureFolder(parent, created);
            if (string.IsNullOrEmpty(AssetDatabase.CreateFolder(parent, Path.GetFileName(path))))
                throw new IOException("无法创建工作台结构配置目录：" + path);
            created.Add(path);
        }

        private static void RemoveCreatedFolders(List<string> folders)
        {
            for (int index = folders.Count - 1; index >= 0; index--)
            {
                string path = folders[index];
                if (!Directory.Exists(path) || Directory.EnumerateFileSystemEntries(path).Any()) continue;
                if (!AssetDatabase.DeleteAsset(path)) throw new IOException("无法清理本次新建的空配置目录：" + path);
            }
        }

        private static void RestoreBytes(string path, byte[] bytes)
        {
            if (bytes == null) { if (File.Exists(path)) File.Delete(path); }
            else File.WriteAllBytes(path, bytes);
        }

        private void ThrowIfUnavailable()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PsdWorkbenchStructureRepository));
            if (_writing) throw new InvalidOperationException("工作台结构配置正在保存，不能重入。");
        }

        public void Dispose()
        {
            if (_disposed) return;
            Undo.undoRedoPerformed -= OnUndoRedo;
            _observed.Clear();
            _disposed = true;
            // 释放仓储绝不隐式保存；只有明确 Save 和本仓储的 Undo/Redo 可以写盘。
        }
    }
}
