using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    public sealed class PsdImageSettingsRepository : IDisposable
    {
        public const string ConfigFolder = "Assets/PsdUiWorkbench/Configs/Images";
        private readonly Dictionary<PsdImageSettingsConfig, PsdImageExportState> _observed =
            new Dictionary<PsdImageSettingsConfig, PsdImageExportState>();
        private readonly Action<PsdImageSettingsConfig> _saveAsset;
        private readonly Dictionary<string, string> _diskSignatures = new Dictionary<string, string>();
        private string _globalDiskSignature;
        private PsdImageExportOptions _globalsAtOpen;
        private bool _disposed;

        // 全局与节点共用一个撤销持久化入口，不能由各窗口分别写盘。
        private static readonly Dictionary<PsdImageSettingsConfig, PsdImageExportState> UndoStates =
            new Dictionary<PsdImageSettingsConfig, PsdImageExportState>();
        private static readonly Dictionary<PsdImageSettingsConfig, Action<PsdImageSettingsConfig>> UndoSavers =
            new Dictionary<PsdImageSettingsConfig, Action<PsdImageSettingsConfig>>();
        private static readonly Dictionary<int, UndoScope> UndoScopes = new Dictionary<int, UndoScope>();
        private static readonly HashSet<PsdImageSettingsRepository> Repositories = new HashSet<PsdImageSettingsRepository>();
        private static PsdImageExportSettings _undoSettings;
        private static PsdImageExportOptions _persistedGlobals;
        private static string _persistedGlobalSignature;
        private const string GlobalProofKey = "PsdUiWorkbench.ImageSettings.VerifiedGlobalPersistence";
        private const string UndoSessionKey = "PsdUiWorkbench.ImageSettings.UndoPersistence.v1";
        private static readonly Dictionary<string, NodeBaseline> NodeBaselines = new Dictionary<string, NodeBaseline>();
        private static bool _undoSessionRestored;
        private static string _undoSessionSerialized;

        [Serializable]
        private sealed class UndoSession
        {
            public string Globals, GlobalSignature;
            public List<UndoRoute> Routes = new List<UndoRoute>();
            public List<NodeBaseline> Nodes = new List<NodeBaseline>();
        }

        [Serializable]
        private sealed class UndoRoute
        {
            public int Group;
            public string Name, Path, ConfigGuid;
            public bool Globals;
        }

        [Serializable]
        private sealed class NodeBaseline
        {
            public string Path, ConfigGuid, DocumentGuid, Json, Signature;
        }
        public event Action Changed;

        public PsdImageSettingsRepository() : this(config => AssetDatabase.SaveAssetIfDirty(config)) { }
        // 仅替换磁盘保存边界，便于验证写入后故障仍完整恢复。
        internal PsdImageSettingsRepository(Action<PsdImageSettingsConfig> saveAsset)
        {
            _saveAsset = saveAsset ?? throw new ArgumentNullException(nameof(saveAsset));
            RefreshGlobalSignature();
            Repositories.Add(this);
        }

        private static string NormalizeGuid(string guid)
        {
            if (!Guid.TryParseExact(guid, "N", out var parsed))
                throw new ArgumentException("PSD GUID 必须是 32 位十六进制字符串。", nameof(guid));
            return parsed.ToString("N");
        }
        public static string GetConfigPath(string guid) => ConfigFolder + "/" + NormalizeGuid(guid) + ".asset";

        private PsdImageSettingsConfig Find(string guid)
        {
            string path = GetConfigPath(guid);
            var config = AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(path);
            if (config == null)
            {
                if (Occupied(path)) throw new IOException("图片配置路径已被其他资源占用：" + path);
                return null;
            }
            if (config.AssetGuid != guid) throw new InvalidOperationException("图片配置的 PSD GUID 与文件名不一致。");
            if (!_observed.ContainsKey(config)) _observed.Add(config, config.Read());
            if (!UndoStates.ContainsKey(config))
            {
                UndoStates.Add(config, config.Read());
                UndoSavers.Add(config, _saveAsset);
            }
            return config;
        }

        public PsdImageExportState Load(string guid)
        {
            ThrowIfDisposed();
            guid = NormalizeGuid(guid);
            var state = Find(guid)?.Read() ?? new PsdImageExportState();
            string path = GetConfigPath(guid);
            if (!_diskSignatures.ContainsKey(path)) _diskSignatures.Add(path, Signature(path));
            return state;
        }

        public void Save(string guid, PsdImageExportState state) => SaveCore(guid, state, null);

        // 窗口将全局设置与节点设置作为同一事务保存，并共享一次撤销。
        public void SaveOptions(string guid, PsdImageExportOptions options, Func<bool> isCurrent = null)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            var frozen = options.Snapshot();
            PsdImageSimilarityEvaluator.ValidateSettings(frozen.SimilarityThreshold, frozen.SimilarityFingerprintSize);
            frozen.PrefabRoot = PsdPrefabExportDestination.NormalizeRoot(frozen.PrefabRoot);
            SaveCore(guid, frozen.NodeSettings, frozen, isCurrent);
        }

        private void SaveCore(string guid, PsdImageExportState state, PsdImageExportOptions options, Func<bool> isCurrent = null)
        {
            ThrowIfDisposed();
            if (state == null) throw new ArgumentNullException(nameof(state));
            guid = NormalizeGuid(guid);
            string path = GetConfigPath(guid);
            EnsureCurrent(isCurrent);
            if (_diskSignatures.TryGetValue(path, out var signature) && signature != Signature(path))
                throw new IOException("图片配置已被其他窗口或外部程序修改，请重新打开设置。");
            var config = Find(guid);
            if (config != null && EditorUtility.IsDirty(config))
                throw new IOException("图片配置存在未保存修改，请先处理后再保存。");
            var before = config != null ? config.Read() : new PsdImageExportState();
            var settings = options != null ? PsdImageExportSettings.instance : null;
            var globalsBefore = settings != null ? settings.CaptureGlobal() : null;
            if (settings != null && (_globalDiskSignature != Signature(PsdImageExportSettings.SettingsPath) ||
                !PsdImageExportSettings.Same(_globalsAtOpen, globalsBefore)))
                throw new IOException("图片全局设置已被修改，请重新打开设置。");
            if (settings != null && EditorUtility.IsDirty(settings) && !TryClearUnchangedGlobalDirty(settings))
                throw new IOException("图片全局设置存在未保存修改，请先处理。");
            bool nodesChanged = !before.Equals(state);
            bool globalsChanged = settings != null && !PsdImageExportSettings.Same(globalsBefore, options);
            if (!nodesChanged && !globalsChanged) return;
            if (globalsChanged && (Directory.Exists(PsdImageExportSettings.SettingsPath) ||
                (File.Exists(PsdImageExportSettings.SettingsPath) && new FileInfo(PsdImageExportSettings.SettingsPath).IsReadOnly)))
                throw new IOException("图片全局设置不可写。");
            bool created = false, globalAttempted = false;
            byte[] disk = config != null ? File.ReadAllBytes(path) : null;
            bool globalExisted = File.Exists(PsdImageExportSettings.SettingsPath);
            byte[] globalDisk = globalExisted ? File.ReadAllBytes(PsdImageExportSettings.SettingsPath) : null;
            string savedSignature = null, savedGlobalSignature = null;
            try
            {
                if (nodesChanged && config == null)
                {
                    EnsureFolder(ConfigFolder);
                    if (Occupied(path)) throw new IOException("图片配置路径已被占用：" + path);
                    config = ScriptableObject.CreateInstance<PsdImageSettingsConfig>();
                    config.Write(guid, before);
                    AssetDatabase.CreateAsset(config, path);
                    created = AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(path) == config;
                    if (!created) throw new IOException("无法创建图片配置：" + path);
                }
                if (nodesChanged) Persist(config, guid, before, state);
                EnsureCurrent(isCurrent);
                if (globalsChanged)
                {
                    if (_globalDiskSignature != Signature(PsdImageExportSettings.SettingsPath) ||
                        !PsdImageExportSettings.Same(globalsBefore, settings.CaptureGlobal()))
                        throw new IOException("图片全局设置在保存期间被修改，本次操作已取消。");
                    globalAttempted = true;
                    settings.Persist(options);
                }
                EnsureCurrent(isCurrent);
                savedSignature = Signature(path);
                if (settings != null) savedGlobalSignature = Signature(PsdImageExportSettings.SettingsPath);
            }
            catch
            {
                try
                {
                    if (globalAttempted)
                    {
                        settings.Write(globalsBefore);
                        EditorUtility.ClearDirty(settings);
                        if (globalExisted && (!File.Exists(PsdImageExportSettings.SettingsPath) ||
                            !File.ReadAllBytes(PsdImageExportSettings.SettingsPath).SequenceEqual(globalDisk)))
                            File.WriteAllBytes(PsdImageExportSettings.SettingsPath, globalDisk);
                        else if (!globalExisted && File.Exists(PsdImageExportSettings.SettingsPath))
                            File.Delete(PsdImageExportSettings.SettingsPath);
                    }
                }
                finally
                {
                    if (created && AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(path) == config)
                    {
                        _observed.Remove(config);
                        if (!AssetDatabase.DeleteAsset(path)) throw new IOException("无法回滚新建图片配置：" + path);
                    }
                    else if (config != null && nodesChanged)
                    {
                        config.Write(guid, before);
                        EditorUtility.ClearDirty(config);
                        if (disk != null && (!File.Exists(path) || !File.ReadAllBytes(path).SequenceEqual(disk)))
                            File.WriteAllBytes(path, disk);
                        if (!EditorUtility.IsPersistent(config)) UnityEngine.Object.DestroyImmediate(config);
                    }
                }
                throw;
            }

            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            const string undoName = "PSD 图片导出设置";
            try
            {
                Undo.SetCurrentGroupName(undoName);
                if (nodesChanged)
                {
                    config.Write(guid, before);
                    Undo.RegisterCompleteObjectUndo(config, undoName);
                    config.Write(guid, state);
                    EditorUtility.ClearDirty(config);
                    _observed[config] = state;
                    UndoStates[config] = state;
                    UndoSavers[config] = _saveAsset;
                }
                if (globalsChanged)
                {
                    settings.Write(globalsBefore);
                    Undo.RegisterCompleteObjectUndo(settings, undoName);
                    settings.Write(options);
                    EditorUtility.ClearDirty(settings);
                    AcceptGlobals(settings);
                }
                Undo.CollapseUndoOperations(group);
                RegisterUndo(group, undoName, nodesChanged ? config : null, globalsChanged);
            }
            finally { Undo.IncrementCurrentGroup(); }
            _diskSignatures[path] = savedSignature;
            if (settings != null)
            {
                _globalDiskSignature = savedGlobalSignature;
                _globalsAtOpen = options;
            }
            NotifyChanged();
        }

        private void Persist(PsdImageSettingsConfig config, string guid, PsdImageExportState before, PsdImageExportState after)
        {
            Persist(config, guid, before, after, _saveAsset);
        }

        private static void Persist(PsdImageSettingsConfig config, string guid, PsdImageExportState before,
            PsdImageExportState after, Action<PsdImageSettingsConfig> saveAsset)
        {
            string path = AssetDatabase.GetAssetPath(config);
            bool dirty = EditorUtility.IsDirty(config);
            byte[] disk = File.ReadAllBytes(path);
            try
            {
                if (new FileInfo(path).IsReadOnly || !AssetDatabase.IsOpenForEdit(path, out string reason, StatusQueryOptions.ForceUpdate))
                    throw new IOException("图片配置不可写：" + path);
                config.Write(guid, after);
                EditorUtility.SetDirty(config);
                saveAsset(config);
                if (EditorUtility.IsDirty(config)) throw new IOException("图片配置未成功保存：" + path);
            }
            catch
            {
                config.Write(guid, before);
                if (dirty) EditorUtility.SetDirty(config); else EditorUtility.ClearDirty(config);
                if (!File.Exists(path) || !File.ReadAllBytes(path).SequenceEqual(disk)) File.WriteAllBytes(path, disk);
                throw;
            }
        }

        internal static void AttachUndo(PsdImageExportSettings settings)
        {
            if (_undoSettings == settings) return;
            Undo.undoRedoEvent -= OnUndoRedo;
            _undoSettings = settings;
            RestoreUndoSession();
            if (_persistedGlobals == null)
            {
                _persistedGlobals = settings.CaptureGlobal();
                string signature = Signature(PsdImageExportSettings.SettingsPath);
                string proof = SessionState.GetString(GlobalProofKey, "");
                _persistedGlobalSignature = MatchesGlobalProof(_persistedGlobals, signature, proof) ? signature : null;
            }
            Undo.undoRedoEvent += OnUndoRedo;
        }

        internal static void DetachUndo(PsdImageExportSettings settings)
        {
            if (_undoSettings != settings) return;
            Undo.undoRedoEvent -= OnUndoRedo;
            _undoSettings = null;
        }

        internal static void AcceptGlobals(PsdImageExportSettings settings, string verifiedSignature = null)
        {
            AttachUndo(settings);
            string signature = verifiedSignature ?? Signature(PsdImageExportSettings.SettingsPath);
            _persistedGlobals = settings.CaptureGlobal();
            _persistedGlobalSignature = signature;
            SessionState.SetString(GlobalProofKey, GlobalProof(_persistedGlobals, signature));
            SaveUndoSession();
        }

        // 旧 proof 未覆盖 Prefab 目录；只有该字段仍为默认值时才允许兼容。
        private static bool MatchesGlobalProof(PsdImageExportOptions options, string diskSignature, string proof)
            => proof == GlobalProof(options, diskSignature) ||
               (options.PrefabRoot == PsdImageExportOptions.DefaultPrefabRoot &&
                proof == GlobalProof(options, diskSignature, false));

        private static string GlobalProof(PsdImageExportOptions options, string diskSignature, bool includePrefabRoot = true)
        {
            using (var hash = SHA256.Create())
                return Convert.ToBase64String(hash.ComputeHash(SerializeGlobals(options, includePrefabRoot))) + "|" + diskSignature;
        }

        private static byte[] SerializeGlobals(PsdImageExportOptions options, bool includePrefabRoot = true)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(options.UsePng);
                WriteGlobalString(writer, options.ImageRoot);
                WriteGlobalString(writer, options.CommonRoot);
                var roots = options.ReadOnlyCommonRoots ?? Array.Empty<string>();
                writer.Write(roots.Length);
                foreach (string root in roots) WriteGlobalString(writer, root);
                WriteGlobalString(writer, options.DocumentFolder);
                writer.Write(options.Deduplicate);
                writer.Write(options.SimilarityThreshold);
                writer.Write(options.SimilarityFingerprintSize);
                writer.Write(options.PromoteManagedResources);
                writer.Write(options.AutoNineSlice);
                writer.Write(options.AllowUnverifiedEffects);
                if (includePrefabRoot) WriteGlobalString(writer, options.PrefabRoot);
                writer.Flush();
                return stream.ToArray();
            }
        }

        private static PsdImageExportOptions DeserializeGlobals(string serialized)
        {
            using (var stream = new MemoryStream(Convert.FromBase64String(serialized)))
            using (var reader = new BinaryReader(stream))
            {
                var options = new PsdImageExportOptions
                {
                    UsePng = reader.ReadBoolean(), ImageRoot = ReadGlobalString(reader),
                    CommonRoot = ReadGlobalString(reader)
                };
                int count = reader.ReadInt32();
                if (count < 0 || count > stream.Length) throw new InvalidDataException("全局撤销基线目录数量无效。");
                options.ReadOnlyCommonRoots = new string[count];
                for (int i = 0; i < count; i++) options.ReadOnlyCommonRoots[i] = ReadGlobalString(reader);
                options.DocumentFolder = ReadGlobalString(reader);
                options.Deduplicate = reader.ReadBoolean();
                options.SimilarityThreshold = reader.ReadSingle();
                options.SimilarityFingerprintSize = reader.ReadInt32();
                options.PromoteManagedResources = reader.ReadBoolean();
                options.AutoNineSlice = reader.ReadBoolean();
                options.AllowUnverifiedEffects = reader.ReadBoolean();
                // 旧版本基线在效果字段处结束；只有确实无剩余字节时才使用新字段默认值。
                if (stream.Position < stream.Length) options.PrefabRoot = ReadGlobalString(reader);
                options.PrefabRoot = PsdPrefabExportDestination.NormalizeRootPath(options.PrefabRoot);
                PsdImageSimilarityEvaluator.ValidateSettings(options.SimilarityThreshold, options.SimilarityFingerprintSize);
                if (stream.Position != stream.Length) throw new InvalidDataException("全局撤销基线包含未知内容。");
                return options;
            }
        }

        private static string ReadGlobalString(BinaryReader reader) => reader.ReadBoolean() ? reader.ReadString() : null;

        private static void SaveUndoSession()
        {
            var session = new UndoSession
            {
                Globals = _persistedGlobals != null && _persistedGlobalSignature != null
                    ? Convert.ToBase64String(SerializeGlobals(_persistedGlobals)) : null,
                GlobalSignature = _persistedGlobalSignature,
                Nodes = NodeBaselines.Values.ToList(),
                Routes = UndoScopes.Select(pair => new UndoRoute
                {
                    Group = pair.Key, Name = pair.Value.Name, Globals = pair.Value.Globals,
                    Path = pair.Value.Path, ConfigGuid = pair.Value.ConfigGuid
                }).ToList()
            };
            _undoSessionSerialized = JsonUtility.ToJson(session);
            SessionState.SetString(UndoSessionKey, _undoSessionSerialized);
        }

        private static void RememberNode(PsdImageSettingsConfig config)
        {
            string path = AssetDatabase.GetAssetPath(config);
            NodeBaselines[path] = new NodeBaseline
            {
                Path = path, ConfigGuid = AssetDatabase.AssetPathToGUID(path), DocumentGuid = config.AssetGuid,
                Json = EditorJsonUtility.ToJson(config), Signature = Signature(path)
            };
        }

        private static void RestoreUndoSession()
        {
            string serialized = SessionState.GetString(UndoSessionKey, "");
            if (_undoSessionRestored && serialized == _undoSessionSerialized) return;
            _undoSessionRestored = true;
            _undoSessionSerialized = serialized;
            UndoScopes.Clear();
            NodeBaselines.Clear();
            UndoStates.Clear();
            UndoSavers.Clear();
            _persistedGlobals = null;
            _persistedGlobalSignature = null;
            if (serialized.Length == 0) return;
            try
            {
                var session = JsonUtility.FromJson<UndoSession>(serialized);
                if (session == null) return;
                if (!string.IsNullOrEmpty(session.Globals))
                {
                    var globals = DeserializeGlobals(session.Globals);
                    if (MatchesGlobalProof(globals, session.GlobalSignature, SessionState.GetString(GlobalProofKey, "")))
                    {
                        _persistedGlobals = globals;
                        _persistedGlobalSignature = session.GlobalSignature;
                    }
                }
                foreach (var node in session.Nodes ?? new List<NodeBaseline>())
                {
                    if (node.Path != GetConfigPath(node.DocumentGuid) ||
                        AssetDatabase.AssetPathToGUID(node.Path) != node.ConfigGuid) continue;
                    var config = AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(node.Path);
                    if (config == null || config.AssetGuid != node.DocumentGuid) continue;
                    var temporary = ScriptableObject.CreateInstance<PsdImageSettingsConfig>();
                    try
                    {
                        EditorJsonUtility.FromJsonOverwrite(node.Json, temporary);
                        if (temporary.AssetGuid != node.DocumentGuid) continue;
                        UndoStates[config] = temporary.Read();
                        UndoSavers[config] = AssetDatabase.SaveAssetIfDirty;
                        NodeBaselines[node.Path] = node;
                    }
                    finally { UnityEngine.Object.DestroyImmediate(temporary); }
                }
                foreach (var route in session.Routes ?? new List<UndoRoute>())
                {
                    PsdImageSettingsConfig config = null;
                    if (!string.IsNullOrEmpty(route.Path))
                    {
                        if (!NodeBaselines.TryGetValue(route.Path, out var node) || node.ConfigGuid != route.ConfigGuid) continue;
                        config = AssetDatabase.LoadAssetAtPath<PsdImageSettingsConfig>(route.Path);
                        if (config == null) continue;
                    }
                    if (route.Globals && _persistedGlobalSignature == null) continue;
                    if (config == null && !route.Globals) continue;
                    UndoScopes[route.Group] = new UndoScope
                    {
                        Name = route.Name, Config = config, Globals = route.Globals,
                        Path = route.Path, ConfigGuid = route.ConfigGuid
                    };
                }
            }
            catch (Exception exception)
            {
                // 不能用重载后的 dirty 对象补建可信基线，损坏记录只允许失败关闭。
                Debug.LogWarning("无法恢复 PSD 图片设置撤销持久化记录：" + exception.Message);
            }
        }

        private static void WriteGlobalString(BinaryWriter writer, string value)
        {
            writer.Write(value != null);
            if (value != null) writer.Write(value);
        }

        // 作用域清理不仅要恢复文件和对象，还必须原样恢复原先的可信基线，不能把未保存值提升为已保存。
        internal static Action CaptureGlobalBaselineRestorer(PsdImageExportSettings settings)
        {
            AttachUndo(settings);
            var globals = _persistedGlobals?.Snapshot();
            string signature = _persistedGlobalSignature;
            string proof = SessionState.GetString(GlobalProofKey, "");
            string session = SessionState.GetString(UndoSessionKey, "");
            var routes = UndoScopes.ToArray();
            var nodes = NodeBaselines.ToArray();
            return () =>
            {
                AttachUndo(settings);
                _persistedGlobals = globals?.Snapshot();
                _persistedGlobalSignature = signature;
                SessionState.SetString(GlobalProofKey, proof);
                SessionState.SetString(UndoSessionKey, session);
                _undoSessionSerialized = session;
                UndoScopes.Clear();
                foreach (var route in routes) UndoScopes[route.Key] = route.Value;
                NodeBaselines.Clear();
                foreach (var node in nodes) NodeBaselines[node.Key] = node.Value;
            };
        }

        internal static bool TryClearUnchangedGlobalDirty(PsdImageExportSettings settings)
        {
            if (!EditorUtility.IsDirty(settings)) return true;
            if (_undoSettings != settings) return false;
            if (_persistedGlobalSignature == null && SessionState.GetString(GlobalProofKey, "").Length == 0)
            {
                string signature = Signature(PsdImageExportSettings.SettingsPath);
                if (settings.MatchesSerializedDisk() && signature == Signature(PsdImageExportSettings.SettingsPath))
                    AcceptGlobals(settings, signature);
            }
            // Undo 在回调结束后仍可能重新标脏；只有内容及磁盘均匹配成功保存的基线才可清理。
            if (_undoSettings != settings || _persistedGlobals == null || _persistedGlobalSignature == null ||
                !PsdImageExportSettings.Same(_persistedGlobals, settings.CaptureGlobal()) ||
                _persistedGlobalSignature != Signature(PsdImageExportSettings.SettingsPath)) return false;
            EditorUtility.ClearDirty(settings);
            return true;
        }

        private sealed class UndoScope
        {
            internal string Name, Path, ConfigGuid;
            internal PsdImageSettingsConfig Config;
            internal bool Globals;
        }

        internal static void RegisterUndo(int group, string name, PsdImageSettingsConfig config, bool globals)
        {
            string path = config != null ? AssetDatabase.GetAssetPath(config) : null;
            UndoScopes[group] = new UndoScope
            {
                Name = name, Config = config, Globals = globals, Path = path,
                ConfigGuid = path != null ? AssetDatabase.AssetPathToGUID(path) : null
            };
            if (config != null) RememberNode(config);
            SaveUndoSession();
        }

        private sealed class UndoChange
        {
            internal PsdImageSettingsConfig Config;
            internal PsdImageExportState Before, After;
            internal string Path;
            internal byte[] Disk;
        }

        private static void OnUndoRedo(in UndoRedoInfo info)
        {
            if (_undoSettings == null || !UndoScopes.TryGetValue(info.undoGroup, out var scope) || scope.Name != info.undoName) return;
            var changes = new List<UndoChange>();
            foreach (var pair in UndoStates.ToArray())
            {
                if (pair.Key == null)
                {
                    UndoStates.Remove(pair.Key);
                    UndoSavers.Remove(pair.Key);
                    continue;
                }
                if (pair.Key != scope.Config) continue;
                var after = pair.Key.Read();
                if (!pair.Value.Equals(after))
                    changes.Add(new UndoChange { Config = pair.Key, Before = pair.Value, After = after,
                        Path = AssetDatabase.GetAssetPath(pair.Key) });
            }
            var globalsAfter = _undoSettings.CaptureGlobal();
            bool globalsChanged = scope.Globals && !PsdImageExportSettings.Same(_persistedGlobals, globalsAfter);
            if (changes.Count == 0 && !globalsChanged)
            {
                if (scope.Globals) TryClearUnchangedGlobalDirty(_undoSettings);
                return;
            }
            bool globalExisted = false, globalCaptured = false;
            byte[] globalDisk = null;
            try
            {
                // 恢复路由不等于允许覆盖重载期间的外部写入；先核验整个事务，之后才可写第一份文件。
                if (!string.IsNullOrEmpty(scope.Path) && (scope.Config == null ||
                    AssetDatabase.GetAssetPath(scope.Config) != scope.Path ||
                    AssetDatabase.AssetPathToGUID(scope.Path) != scope.ConfigGuid))
                    throw new IOException("图片配置身份已改变，不能持久化撤销。");
                foreach (var change in changes)
                    if (NodeBaselines.TryGetValue(change.Path, out var baseline) &&
                        (baseline.ConfigGuid != AssetDatabase.AssetPathToGUID(change.Path) ||
                         baseline.Signature != Signature(change.Path)))
                        throw new IOException("图片配置已被外部修改，不能持久化撤销：" + change.Path);
                if (globalsChanged && (_persistedGlobalSignature == null ||
                    _persistedGlobalSignature != Signature(PsdImageExportSettings.SettingsPath)))
                    throw new IOException("图片全局设置已被外部修改，不能持久化撤销。");
                // 在第一次写盘前保留所有文件，任何后续失败都必须恢复整个撤销组。
                foreach (var change in changes) change.Disk = File.ReadAllBytes(change.Path);
                if (globalsChanged)
                {
                    globalExisted = File.Exists(PsdImageExportSettings.SettingsPath);
                    globalDisk = globalExisted ? File.ReadAllBytes(PsdImageExportSettings.SettingsPath) : null;
                    globalCaptured = true;
                }
                foreach (var change in changes)
                    Persist(change.Config, change.Config.AssetGuid, change.Before, change.After,
                        UndoSavers[change.Config]);
                if (globalsChanged)
                {
                    // Undo 已先改内存；恢复比较基线后再保存，才能识别 Unity 静默拒写。
                    _undoSettings.Write(_persistedGlobals);
                    _undoSettings.Persist(globalsAfter);
                }
            }
            catch (Exception exception)
            {
                var failures = new List<Exception> { exception };
                foreach (var change in changes)
                {
                    change.Config.Write(change.Config.AssetGuid, change.Before);
                    EditorUtility.ClearDirty(change.Config);
                    try
                    {
                        if (change.Disk != null) RestoreDisk(change.Path, true, change.Disk);
                    }
                    catch (Exception rollback)
                    {
                        EditorUtility.SetDirty(change.Config);
                        failures.Add(rollback);
                    }
                }
                if (globalsChanged)
                {
                    _undoSettings.Write(_persistedGlobals);
                    EditorUtility.ClearDirty(_undoSettings);
                    try
                    {
                        if (globalCaptured) RestoreDisk(PsdImageExportSettings.SettingsPath, globalExisted, globalDisk);
                    }
                    catch (Exception rollback)
                    {
                        EditorUtility.SetDirty(_undoSettings);
                        failures.Add(rollback);
                    }
                }
                if (failures.Count == 1)
                    Debug.LogError("PSD 图片设置撤销/重做未生效，已恢复原状态。恢复可写后请先执行相反操作，再重试原操作。原因：" + exception);
                else
                    Debug.LogError("PSD 图片设置撤销/重做失败，且回滚未完整完成；请停止编辑并检查文件权限及磁盘状态：" +
                        new AggregateException(failures));
                // 新旧 Undo 回调的顺序不由窗口控制，回滚后主动刷新，避免窗口保留撤销中间态。
                foreach (var repository in Repositories.ToArray())
                    if (globalsChanged || changes.Any(change => repository._observed.ContainsKey(change.Config)))
                        repository.NotifyChanged();
                return;
            }
            foreach (var change in changes)
            {
                UndoStates[change.Config] = change.After;
                RememberNode(change.Config);
            }
            if (globalsChanged) AcceptGlobals(_undoSettings);
            else SaveUndoSession();
            foreach (var repository in Repositories.ToArray())
            {
                bool changed = globalsChanged;
                foreach (var change in changes)
                {
                    if (!repository._observed.ContainsKey(change.Config)) continue;
                    repository._observed[change.Config] = change.After;
                    repository._diskSignatures[change.Path] = Signature(change.Path);
                    changed = true;
                }
                if (globalsChanged) repository.RefreshGlobalSignature();
                if (changed) repository.NotifyChanged();
            }
        }

        private static void RestoreDisk(string path, bool existed, byte[] disk)
        {
            if (existed)
            {
                if (!File.Exists(path) || !File.ReadAllBytes(path).SequenceEqual(disk)) File.WriteAllBytes(path, disk);
            }
            else if (File.Exists(path)) File.Delete(path);
        }

        private static void EnsureCurrent(Func<bool> isCurrent)
        {
            if (isCurrent != null && !isCurrent()) throw new InvalidOperationException("当前 PSD 文档已过期，请重新打开图片设置。");
        }

        private static string Signature(string path)
        {
            using (var hash = SHA256.Create())
            {
                string data = File.Exists(path) ? Convert.ToBase64String(hash.ComputeHash(File.ReadAllBytes(path))) : "不存在";
                string meta = File.Exists(path + ".meta") ? Convert.ToBase64String(hash.ComputeHash(File.ReadAllBytes(path + ".meta"))) : "";
                return data + ":" + meta;
            }
        }

        private void RefreshGlobalSignature()
        {
            _globalDiskSignature = Signature(PsdImageExportSettings.SettingsPath);
            _globalsAtOpen = PsdImageExportSettings.instance.CaptureGlobal();
        }

        private void NotifyChanged()
        {
            foreach (Action observer in Changed?.GetInvocationList() ?? Array.Empty<Delegate>())
            {
                try { observer(); }
                catch (Exception exception) { Debug.LogError("图片设置已保存，但刷新监听器失败：" + exception.Message); }
            }
        }

        private static bool Occupied(string path) => File.Exists(path) || Directory.Exists(path) ||
            File.Exists(path + ".meta") || !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets));
        private static void EnsureFolder(string path)
        {
            if (AssetDatabase.IsValidFolder(path)) return;
            if (Occupied(path)) throw new IOException("图片配置目录被其他文件或未导入目录占用：" + path);
            string parent = Path.GetDirectoryName(path)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(parent)) throw new IOException("无法创建图片配置目录：" + path);
            EnsureFolder(parent);
            if (string.IsNullOrEmpty(AssetDatabase.CreateFolder(parent, Path.GetFileName(path))))
                throw new IOException("无法创建图片配置目录：" + path);
        }
        private void ThrowIfDisposed()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(PsdImageSettingsRepository));
        }
        public void Dispose()
        {
            if (_disposed) return;
            Repositories.Remove(this);
            _observed.Clear();
            _disposed = true;
        }
    }
}
