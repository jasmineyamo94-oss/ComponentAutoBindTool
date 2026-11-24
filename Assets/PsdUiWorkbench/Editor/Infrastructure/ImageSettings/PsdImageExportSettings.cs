using System;
using System.IO;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    [FilePath(SettingsPath, FilePathAttribute.Location.ProjectFolder)]
    public sealed class PsdImageExportSettings : ScriptableSingleton<PsdImageExportSettings>
    {
        public const string SettingsPath = "ProjectSettings/PsdImageExportSettings.asset";
        [SerializeField] private string _prefabRoot = PsdImageExportOptions.DefaultPrefabRoot;
        public string PrefabRoot => _prefabRoot;
        [SerializeField] private bool _usePng = true;
        [SerializeField] private string _imageRoot = "Assets/AAGame/UI/Images";
        [SerializeField] private string _commonRoot = "Assets/AAGame/UI/Images/Common";
        [SerializeField] private string[] _readOnlyCommonRoots = Array.Empty<string>();
        [SerializeField] private string _documentFolder = "";
        [SerializeField] private bool _deduplicate = true;
        // 字段初始化保证旧资产缺字段时使用默认值；阈值 0 是合法配置，不按值迁移。
        [SerializeField] private float _similarityThreshold = PsdImageSimilarityEvaluator.Threshold;
        [SerializeField] private int _similarityFingerprintSize = PsdImageSimilarityEvaluator.FingerprintSize;
        [SerializeField] private bool _promoteManagedResources = true;
        [SerializeField] private bool _autoNineSlice;
        [SerializeField] private bool _allowUnverifiedEffects;

        private void OnEnable() { PsdImageSettingsRepository.AttachUndo(this); }
        private void OnDisable() { PsdImageSettingsRepository.DetachUndo(this); }

        internal PsdImageExportOptions CaptureGlobal() => new PsdImageExportOptions
        {
            UsePng = _usePng, ImageRoot = _imageRoot, CommonRoot = _commonRoot,
            PrefabRoot = PrefabRoot,
            ReadOnlyCommonRoots = (_readOnlyCommonRoots ?? Array.Empty<string>()).ToArray(),
            DocumentFolder = _documentFolder, Deduplicate = _deduplicate,
            SimilarityThreshold = _similarityThreshold, SimilarityFingerprintSize = _similarityFingerprintSize,
            PromoteManagedResources = _promoteManagedResources, AutoNineSlice = _autoNineSlice,
            AllowUnverifiedEffects = _allowUnverifiedEffects
        };

        public PsdImageExportOptions Capture(string assetGuid)
        {
            var options = CaptureGlobal();
            using (var repository = new PsdImageSettingsRepository()) options.NodeSettings = repository.Load(assetGuid);
            return options;
        }

        internal void Write(PsdImageExportOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            PsdImageSimilarityEvaluator.ValidateSettings(options.SimilarityThreshold, options.SimilarityFingerprintSize);
            _prefabRoot = options.PrefabRoot;
            _usePng = options.UsePng;
            _imageRoot = options.ImageRoot;
            _commonRoot = options.CommonRoot;
            _readOnlyCommonRoots = (options.ReadOnlyCommonRoots ?? Array.Empty<string>()).ToArray();
            _documentFolder = options.DocumentFolder;
            _deduplicate = options.Deduplicate;
            _similarityThreshold = options.SimilarityThreshold;
            _similarityFingerprintSize = options.SimilarityFingerprintSize;
            _promoteManagedResources = options.PromoteManagedResources;
            _autoNineSlice = options.AutoNineSlice;
            _allowUnverifiedEffects = options.AllowUnverifiedEffects;
        }

        internal void Persist(PsdImageExportOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            PsdImageSimilarityEvaluator.ValidateSettings(options.SimilarityThreshold, options.SimilarityFingerprintSize);
            options = options.Snapshot();
            options.PrefabRoot = PsdPrefabExportDestination.NormalizeRootPath(options.PrefabRoot);
            var before = CaptureGlobal();
            bool existed = File.Exists(SettingsPath);
            byte[] disk = existed ? File.ReadAllBytes(SettingsPath) : null;
            try
            {
                if (existed && new FileInfo(SettingsPath).IsReadOnly) throw new IOException("图片全局设置不可写。");
                Write(options);
                Save(true);
                if (!File.Exists(SettingsPath) || (!Same(before, options) && disk != null && File.ReadAllBytes(SettingsPath).SequenceEqual(disk)))
                    throw new IOException("图片全局设置未成功保存。");
                EditorUtility.ClearDirty(this);
            }
            catch
            {
                Write(before);
                if (existed && (!File.Exists(SettingsPath) || !File.ReadAllBytes(SettingsPath).SequenceEqual(disk)))
                    File.WriteAllBytes(SettingsPath, disk);
                else if (!existed && File.Exists(SettingsPath)) File.Delete(SettingsPath);
                EditorUtility.ClearDirty(this);
                throw;
            }
        }

        internal bool MatchesSerializedDisk()
        {
            if (!File.Exists(SettingsPath)) return false;
            byte[] disk = File.ReadAllBytes(SettingsPath);
            bool dirty = EditorUtility.IsDirty(this);
            string temporary = Path.Combine(Path.GetTempPath(), "PsdImageGlobals_" + Guid.NewGuid().ToString("N") + ".asset");
            try
            {
                // 首次恢复没有可信会话记录时，使用与 Save 相同的序列化器核验，不改原设置文件。
                UnityEditorInternal.InternalEditorUtility.SaveToSerializedFileAndForget(new UnityEngine.Object[] { this }, temporary, true);
                return File.Exists(temporary) && File.ReadAllBytes(temporary).SequenceEqual(disk) &&
                    File.Exists(SettingsPath) && File.ReadAllBytes(SettingsPath).SequenceEqual(disk);
            }
            finally
            {
                if (dirty) EditorUtility.SetDirty(this); else EditorUtility.ClearDirty(this);
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        internal static bool Same(PsdImageExportOptions a, PsdImageExportOptions b)
            => a.UsePng == b.UsePng && a.PrefabRoot == b.PrefabRoot &&
               a.ImageRoot == b.ImageRoot && a.CommonRoot == b.CommonRoot &&
               a.DocumentFolder == b.DocumentFolder && a.Deduplicate == b.Deduplicate &&
               a.SimilarityThreshold.Equals(b.SimilarityThreshold) && a.SimilarityFingerprintSize == b.SimilarityFingerprintSize &&
               a.PromoteManagedResources == b.PromoteManagedResources && a.AutoNineSlice == b.AutoNineSlice &&
               a.AllowUnverifiedEffects == b.AllowUnverifiedEffects &&
               (a.ReadOnlyCommonRoots ?? Array.Empty<string>()).SequenceEqual(b.ReadOnlyCommonRoots ?? Array.Empty<string>());

        public void Store(PsdImageExportOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            var frozen = options.Snapshot();
            PsdImageSimilarityEvaluator.ValidateSettings(frozen.SimilarityThreshold, frozen.SimilarityFingerprintSize);
            frozen.PrefabRoot = PsdPrefabExportDestination.NormalizeRoot(frozen.PrefabRoot);
            var before = CaptureGlobal();
            if (Same(before, frozen))
            {
                PsdImageSettingsRepository.TryClearUnchangedGlobalDirty(this);
                return;
            }
            Persist(frozen);
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            try
            {
                Write(before);
                Undo.RegisterCompleteObjectUndo(this, "PSD 图片全局设置");
                Write(frozen);
                Undo.CollapseUndoOperations(group);
                EditorUtility.ClearDirty(this);
                PsdImageSettingsRepository.AcceptGlobals(this);
                PsdImageSettingsRepository.RegisterUndo(group, "PSD 图片全局设置", null, true);
            }
            finally { Undo.IncrementCurrentGroup(); }
        }
    }
}
