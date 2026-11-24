using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    public sealed class PsdPrefabReuseRepository : IPsdPrefabReuseRepository, IDisposable
    {
        public const string ConfigFolder = "Assets/PsdUiWorkbench/Configs/PrefabReuse";
        private readonly Action<PsdPrefabReuseConfig> _saveAsset;
        private readonly Dictionary<string, PsdPrefabReuseState> _observed = new Dictionary<string, PsdPrefabReuseState>();
        private readonly Dictionary<string, byte[]> _observedDisk = new Dictionary<string, byte[]>();
        private readonly Dictionary<string, byte[]> _observedMeta = new Dictionary<string, byte[]>();
        private readonly Dictionary<string, string> _observedAssetGuids = new Dictionary<string, string>();
        private string _activeGuid;
        private bool _disposed;
        public event Action Changed;

        private sealed class Journal
        {
            public string Guid;
            public string OwnedAssetGuid;
            public PsdPrefabReuseUndoRecord Record;
            public bool Present;
            public PsdPrefabReuseState State;
            public byte[] Disk;
            public byte[] Meta;
            public long LastUsed;
        }

        // 撤销记录不从属于窗口/仓储实例，关闭再打开窗口后仍能重放当前编辑器的撤销栈。
        private static readonly Dictionary<string, Journal> _journals = new Dictionary<string, Journal>();
        private static event Action<string> ConfigurationRestored;
        private const int RetainedInactiveDocuments = 64;
        private static readonly HashSet<PsdPrefabReuseRepository> _liveRepositories = new HashSet<PsdPrefabReuseRepository>();
        private static long _lastUsed;

        static PsdPrefabReuseRepository()
        {
            Undo.undoRedoPerformed += OnUndoRedo;
            AssemblyReloadEvents.beforeAssemblyReload += ReleaseUndoRecords;
            EditorApplication.quitting += ReleaseUndoRecords;
        }
        public PsdPrefabReuseRepository() : this(config => AssetDatabase.SaveAssetIfDirty(config)) { }
        internal PsdPrefabReuseRepository(Action<PsdPrefabReuseConfig> saveAsset)
        {
            _saveAsset = saveAsset ?? throw new ArgumentNullException(nameof(saveAsset));
            ConfigurationRestored += OnConfigurationRestored;
            _liveRepositories.Add(this);
        }

        private static string NormalizeGuid(string assetGuid)
        {
            if (!System.Guid.TryParseExact(assetGuid, "N", out var guid))
                throw new ArgumentException("PSD GUID 必须是 32 位十六进制字符串。", nameof(assetGuid));
            return guid.ToString("N");
        }

        public static string GetConfigPath(string assetGuid) => ConfigFolder + "/" + NormalizeGuid(assetGuid) + ".asset";

        private static PsdPrefabReuseConfig Find(string assetGuid)
        {
            string path = GetConfigPath(assetGuid);
            var config = AssetDatabase.LoadAssetAtPath<PsdPrefabReuseConfig>(path);
            if (config == null)
            {
                if (Occupied(path)) throw new IOException("复用配置路径已被其他资源占用：" + path);
                return null;
            }
            if (!string.Equals(config.AssetGuid, assetGuid, StringComparison.Ordinal))
                throw new InvalidOperationException("复用配置的 PSD GUID 与文件名不一致。");
            return config;
        }

        public PsdPrefabReuseState Load(string assetGuid)
        {
            ThrowIfDisposed();
            string guid = NormalizeGuid(assetGuid);
            var config = Find(guid);
            var state = config?.Read() ?? new PsdPrefabReuseState();
            Observe(guid, state, config);
            _activeGuid = guid;
            TouchJournal(guid);
            TrimUndoRecords();
            return state;
        }

        public void Save(string assetGuid, PsdPrefabReuseState state)
        {
            ThrowIfDisposed();
            if (state == null) throw new ArgumentNullException(nameof(state));
            PsdPrefabReuseRules.ValidateState(state);
            string guid = NormalizeGuid(assetGuid);
            string path = GetConfigPath(guid);
            var config = Find(guid);
            bool existed = config != null;
            var before = config != null ? config.Read() : new PsdPrefabReuseState();
            RequireUnchangedObservation(guid, before, config);
            if (before.Equals(state)) return;
            if (config != null && EditorUtility.IsDirty(config))
                throw new IOException("复用配置包含用户尚未保存的编辑，不能覆盖；请先处理这些编辑并重新加载。");
            byte[] beforeDisk = ReadBytes(path);
            byte[] beforeMeta = ReadBytes(path + ".meta");
            bool created = false;
            try
            {
                if (config == null)
                {
                    config = Create(guid, before);
                    created = true;
                }
                Persist(config, guid, before, state, _saveAsset);
            }
            catch
            {
                if (created && AssetDatabase.LoadAssetAtPath<PsdPrefabReuseConfig>(path) == config) AssetDatabase.DeleteAsset(path);
                throw;
            }

            // 保存失败不写撤销栈。每个批次仅登记一个快照，资产存在性也包含在该快照内。
            var journal = GetJournal(guid, existed, before, AssetDatabase.AssetPathToGUID(path), beforeDisk, beforeMeta);
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            const string undoName = "PSD 工作台预制体复用";
            try
            {
                journal.Record.Write(existed, before);
                Undo.SetCurrentGroupName(undoName);
                Undo.RegisterCompleteObjectUndo(journal.Record, undoName);
                journal.Record.Write(true, state);
                Undo.CollapseUndoOperations(group);
                journal.Present = true;
                journal.State = state;
                journal.OwnedAssetGuid = AssetDatabase.AssetPathToGUID(path);
                journal.Disk = File.ReadAllBytes(path);
                journal.Meta = ReadBytes(path + ".meta");
                journal.LastUsed = ++_lastUsed;
                Observe(guid, state, config);
                _activeGuid = guid;
            }
            finally { Undo.IncrementCurrentGroup(); }
            TrimUndoRecords();
        }

        private static Journal GetJournal(string guid, bool existed, PsdPrefabReuseState before, string ownedAssetGuid,
            byte[] beforeDisk, byte[] beforeMeta)
        {
            if (!_journals.TryGetValue(guid, out var journal))
            {
                var record = ScriptableObject.CreateInstance<PsdPrefabReuseUndoRecord>();
                record.hideFlags = HideFlags.HideAndDontSave;
                record.name = "PSD 复用配置撤销快照";
                journal = new Journal { Guid = guid, Record = record };
                _journals.Add(guid, journal);
            }
            else if (journal.Present != existed || !journal.State.Equals(before) ||
                !string.Equals(journal.OwnedAssetGuid, ownedAssetGuid, StringComparison.Ordinal) ||
                !SameBytes(journal.Disk, beforeDisk) || !SameBytes(journal.Meta, beforeMeta))
            {
                // 显式重载外部修改后可以继续编辑，但旧基线的撤销不能跨过外部写入边界。
                Undo.ClearUndo(journal.Record);
            }
            journal.Present = existed;
            journal.State = before;
            journal.OwnedAssetGuid = ownedAssetGuid;
            return journal;
        }

        private void Observe(string guid, PsdPrefabReuseState state, PsdPrefabReuseConfig config)
        {
            string path = GetConfigPath(guid);
            _observed[guid] = state;
            _observedAssetGuids[guid] = config != null ? AssetDatabase.AssetPathToGUID(path) : null;
            _observedDisk[guid] = config != null ? ReadBytes(path) : null;
            _observedMeta[guid] = config != null ? ReadBytes(path + ".meta") : null;
        }

        private bool MatchesDiskObservation(string guid, PsdPrefabReuseConfig config)
        {
            string path = GetConfigPath(guid);
            return _observedAssetGuids.TryGetValue(guid, out var assetGuid) &&
                string.Equals(assetGuid, config != null ? AssetDatabase.AssetPathToGUID(path) : null, StringComparison.Ordinal) &&
                SameBytes(_observedDisk[guid], ReadBytes(path)) && SameBytes(_observedMeta[guid], ReadBytes(path + ".meta"));
        }

        private void RequireUnchangedObservation(string guid, PsdPrefabReuseState before, PsdPrefabReuseConfig config)
        {
            if (_observed.TryGetValue(guid, out var expected) && (!expected.Equals(before) || !MatchesDiskObservation(guid, config)))
                throw new IOException("复用配置已被外部修改或替换，请重新加载后再编辑。");
        }

        private static byte[] ReadBytes(string path) => File.Exists(path) ? File.ReadAllBytes(path) : null;
        private static bool SameBytes(byte[] left, byte[] right)
            => left == null ? right == null : right != null && left.SequenceEqual(right);

        private static void TouchJournal(string guid)
        {
            if (_journals.TryGetValue(guid, out var journal)) journal.LastUsed = ++_lastUsed;
        }

        private static void TrimUndoRecords()
        {
            var active = new HashSet<string>(_liveRepositories.Where(repository => !repository._disposed)
                .Select(repository => repository._activeGuid).Where(guid => guid != null));
            // 当前活动文档不淘汰；关闭窗口后仅保留最近 64 个文档，以免隐藏快照长期无界增长。
            foreach (var journal in _journals.Values.Where(item => !active.Contains(item.Guid))
                .OrderByDescending(item => item.LastUsed).Skip(RetainedInactiveDocuments).ToArray())
                ReleaseUndoRecord(journal);
        }

        private static void ReleaseUndoRecord(Journal journal)
        {
            _journals.Remove(journal.Guid);
            if (journal.Record == null) return;
            Undo.ClearUndo(journal.Record);
            UnityEngine.Object.DestroyImmediate(journal.Record);
        }

        private static void ReleaseUndoRecords()
        {
            // 关系已同步保存，跨脚本域重载可从资产恢复；首版撤销历史不跨域重载。
            // 只清理本模块快照，绝不清空编辑器全局撤销栈或其他工具的撤销对象。
            foreach (var journal in _journals.Values.ToArray()) ReleaseUndoRecord(journal);
        }

        private static PsdPrefabReuseConfig Create(string guid, PsdPrefabReuseState state)
        {
            string path = GetConfigPath(guid);
            EnsureFolder(ConfigFolder);
            if (Occupied(path)) throw new IOException("复用配置路径已被占用：" + path);
            var config = ScriptableObject.CreateInstance<PsdPrefabReuseConfig>();
            config.Write(guid, state);
            try
            {
                AssetDatabase.CreateAsset(config, path);
                if (AssetDatabase.LoadAssetAtPath<PsdPrefabReuseConfig>(path) != config)
                    throw new IOException("无法创建复用配置：" + path);
                return config;
            }
            catch
            {
                if (AssetDatabase.LoadAssetAtPath<PsdPrefabReuseConfig>(path) == config) AssetDatabase.DeleteAsset(path);
                if (config != null && !EditorUtility.IsPersistent(config)) UnityEngine.Object.DestroyImmediate(config);
                throw;
            }
        }

        private static void Persist(PsdPrefabReuseConfig config, string guid, PsdPrefabReuseState before,
            PsdPrefabReuseState after, Action<PsdPrefabReuseConfig> saveAsset)
        {
            string path = AssetDatabase.GetAssetPath(config);
            bool dirty = EditorUtility.IsDirty(config);
            byte[] disk = File.ReadAllBytes(path);
            try
            {
                if (new FileInfo(path).IsReadOnly || !AssetDatabase.IsOpenForEdit(path, out string reason, StatusQueryOptions.ForceUpdate))
                    throw new IOException("复用配置不可写：" + path);
                config.Write(guid, after);
                EditorUtility.SetDirty(config);
                saveAsset(config);
                if (EditorUtility.IsDirty(config)) throw new IOException("复用配置未成功保存：" + path);
            }
            catch
            {
                config.Write(guid, before);
                if (dirty) EditorUtility.SetDirty(config);
                else EditorUtility.ClearDirty(config);
                if (File.Exists(path) && !File.ReadAllBytes(path).SequenceEqual(disk)) File.WriteAllBytes(path, disk);
                throw;
            }
        }

        private static void OnUndoRedo()
        {
            foreach (var journal in _journals.Values.ToArray())
            {
                if (journal.Record == null) continue;
                var state = journal.Record.Read();
                bool exists = journal.Record.Exists;
                if (exists == journal.Present && state.Equals(journal.State)) continue;
                try
                {
                    RestoreJournal(journal, exists, state);
                    ConfigurationRestored?.Invoke(journal.Guid);
                }
                catch (Exception exception)
                {
                    journal.Record.Write(journal.Present, journal.State);
                    Debug.LogError("复用配置撤销/重做失败；未覆盖其他资源：" + exception.Message);
                }
            }
        }

        private static void RestoreJournal(Journal journal, bool exists, PsdPrefabReuseState state)
        {
            string path = GetConfigPath(journal.Guid);
            var config = Find(journal.Guid);
            if (journal.Present)
            {
                if (config == null || !string.Equals(AssetDatabase.AssetPathToGUID(path), journal.OwnedAssetGuid, StringComparison.Ordinal) ||
                    EditorUtility.IsDirty(config) || !config.Read().Equals(journal.State) || !File.Exists(path) || journal.Disk == null ||
                    !File.ReadAllBytes(path).SequenceEqual(journal.Disk) || !SameBytes(ReadBytes(path + ".meta"), journal.Meta))
                    throw new IOException("配置已被外部删除、替换或修改，无法安全重放撤销。");
            }
            else if (config != null) throw new IOException("配置路径已被新资源占用，无法安全重做。");
            if (!exists)
            {
                if (config != null && !AssetDatabase.DeleteAsset(path)) throw new IOException("无法撤销复用配置资产创建。");
            }
            else
            {
                bool created = config == null;
                if (created) config = Create(journal.Guid, journal.State);
                try { Persist(config, journal.Guid, journal.State, state, asset => AssetDatabase.SaveAssetIfDirty(asset)); }
                catch
                {
                    if (created && AssetDatabase.LoadAssetAtPath<PsdPrefabReuseConfig>(path) == config) AssetDatabase.DeleteAsset(path);
                    throw;
                }
                journal.OwnedAssetGuid = AssetDatabase.AssetPathToGUID(path);
            }
            journal.Present = exists;
            journal.State = state;
            journal.Disk = exists ? File.ReadAllBytes(path) : null;
            journal.Meta = exists ? ReadBytes(path + ".meta") : null;
            journal.LastUsed = ++_lastUsed;
        }

        private void OnConfigurationRestored(string guid)
        {
            if (!_observed.TryGetValue(guid, out var before)) return;
            var config = Find(guid);
            var state = config?.Read() ?? new PsdPrefabReuseState();
            Observe(guid, state, config);
            if (before.Equals(state)) return;
            Changed?.Invoke();
        }

        public void Flush()
        {
            ThrowIfDisposed();
            // Save 与 Undo/Redo 均同步定向落盘，没有待刷写事务。
            // 不借 Flush 提交用户或其他工具对已加载配置对象的脏修改，更不调用全局 SaveAssets。
        }

        private static bool Occupied(string path)
            => File.Exists(path) || Directory.Exists(path) || File.Exists(path + ".meta") || Directory.Exists(path + ".meta") ||
               !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets));

        private static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return;
            if (Occupied(path)) throw new IOException("复用配置目录被其他文件或未导入目录占用：" + path);
            string parent = Path.GetDirectoryName(path)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(parent)) throw new IOException("无法创建复用配置目录：" + path);
            EnsureFolder(parent);
            if (string.IsNullOrEmpty(AssetDatabase.CreateFolder(parent, Path.GetFileName(path))))
                throw new IOException("无法创建复用配置目录：" + path);
        }

        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PsdPrefabReuseRepository));
        }

        public void Dispose()
        {
            if (_disposed) return;
            ConfigurationRestored -= OnConfigurationRestored;
            try { Flush(); }
            finally
            {
                _disposed = true;
                _liveRepositories.Remove(this);
                TrimUndoRecords();
            }
        }
    }
}
