using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    internal sealed class PsdGeneratedTextAssetFolders
    {
        internal const string DefaultFonts = "Assets/AAGame/UI/Fonts/Generated";
        internal const string DefaultMaterials = "Assets/AAGame/UI/Materials/Generated";
        internal string Fonts { get; }
        internal string Materials { get; }

        internal PsdGeneratedTextAssetFolders(string fonts, string materials)
        {
            Fonts = PsdImageStorage.AssetPath(fonts);
            Materials = PsdImageStorage.AssetPath(materials);
        }
    }

    // 只记录本次实际创建且能以 GUID 确认归属的资产；共享目录永不整体回滚。
    internal sealed class PsdGeneratedTextAssets : IDisposable
    {
        private readonly PsdGeneratedTextAssetFolders _folders;
        private readonly List<(string Path, string Guid)> _assets = new List<(string, string)>();
        private readonly List<(string Path, string Guid)> _directories = new List<(string, string)>();
        private bool _complete;

        internal PsdGeneratedTextAssets(PsdGeneratedTextAssetFolders folders = null)
        {
            _folders = folders ?? new PsdGeneratedTextAssetFolders(
                PsdGeneratedTextAssetFolders.DefaultFonts, PsdGeneratedTextAssetFolders.DefaultMaterials);
        }

        internal string FontPath(string name) => UniquePath(_folders.Fonts, name, ".asset");
        internal string MaterialPath(string name) => UniquePath(_folders.Materials, name, ".mat");

        private string UniquePath(string folder, string name, string extension)
        {
            EnsureFolder(folder);
            string safe = new string(name.Select(c => c == '/' || c == '\\' ||
                Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray()).Trim(' ', '.');
            if (string.IsNullOrEmpty(safe)) safe = "TMP";
            string stem = folder + "/" + safe;
            string path = stem + extension;
            for (int suffix = 1; Occupied(path); suffix++) path = stem + " " + suffix + extension;
            return path;
        }

        internal static bool Occupied(string path)
        {
            string full = PsdImageStorage.FullPath(path);
            return File.Exists(full) || Directory.Exists(full) || File.Exists(full + ".meta") ||
                Directory.Exists(full + ".meta") || AssetDatabase.IsValidFolder(path) ||
                AssetDatabase.LoadMainAssetAtPath(path) != null ||
                !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets));
        }

        internal void EnsureFolder(string path)
        {
            path = PsdImageStorage.AssetPath(path);
            string full = PsdImageStorage.FullPath(path);
            if (AssetDatabase.IsValidFolder(path) && Directory.Exists(full) && !File.Exists(full)) return;
            if (Occupied(path)) throw new IOException("导出目录已被未导入目录、文件或元数据占用：" + path);
            if (path == "Assets") throw new IOException("项目 Assets 目录不可用。");
            string parent = path.Substring(0, path.LastIndexOf('/'));
            EnsureFolder(parent);
            // 紧贴创建 API 重查，防止静默重命名或覆盖既有路径。
            if (Occupied(path)) throw new IOException("导出目录已被占用：" + path);
            string guid = AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
            string created = AssetDatabase.GUIDToAssetPath(guid);
            if (!string.IsNullOrEmpty(guid) && !string.IsNullOrEmpty(created)) _directories.Add((created, guid));
            if (string.IsNullOrEmpty(guid) || created != path || !AssetDatabase.IsValidFolder(path))
                throw new IOException("无法创建导出目录：" + path);
        }

        internal void CreateAsset(UnityEngine.Object asset, string path)
        {
            if (asset == null) throw new ArgumentNullException(nameof(asset));
            PsdImageStorage.AssetPath(path);
            if (Occupied(path)) throw new IOException("导出资产路径已被占用：" + path);
            try { AssetDatabase.CreateAsset(asset, path); }
            finally
            {
                // CreateAsset 可能写入后抛出；仅认领确实指向传入对象的结果。
                if (AssetDatabase.LoadMainAssetAtPath(path) == asset)
                {
                    string guid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
                    if (!string.IsNullOrEmpty(guid)) _assets.Add((path, guid));
                }
            }
            if (AssetDatabase.LoadMainAssetAtPath(path) != asset)
                throw new IOException("导出资产创建失败：" + path);
        }

        internal static void RequireExactOutput(PsdUiWorkbench.Core.PsdPrefabPlan plan, string path)
        {
            PsdImageStorage.AssetPath(path);
            if (!path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("请选择 Assets 内的 .prefab 路径。", nameof(path));
            bool parts = plan.Nodes.Any(node => plan.PrefabReuse.Sources.ContainsKey(node.Id));
            // 首次导出的父目录可能还不存在。此时先检查磁盘与索引；建目录后会再次校验 Unity 的输出路径。
            string parent = Path.GetDirectoryName(path).Replace('\\', '/');
            if (Occupied(path) || (parts && Occupied(Path.ChangeExtension(path, null) + " Parts")) ||
                (AssetDatabase.IsValidFolder(parent) &&
                    !string.Equals(PsdPrefabExporter.SelectOutputPath(plan, path), path, StringComparison.Ordinal)))
                throw new IOException("确认的 Prefab 或 Parts 路径已被占用，请重新选择导出路径：" + path);
        }

        internal static void CheckCurrent(Func<bool> isCurrent, Func<string, float, bool> cancel)
        {
            if ((isCurrent != null && !isCurrent()) || (cancel != null && cancel("正在导出 TMP 文本资产", 0)))
                throw new OperationCanceledException("TMP 导出已取消或工作台状态已变化。");
        }

        internal void Complete() => _complete = true;

        public void Dispose()
        {
            if (_complete) return;
            foreach (var entry in _assets.AsEnumerable().Reverse()) Rollback(entry, false);
            foreach (var entry in _directories.AsEnumerable().Reverse()) Rollback(entry, true);
        }

        private static void Rollback((string Path, string Guid) entry, bool directory)
        {
            try
            {
                string path = entry.Path;
                string full = PsdImageStorage.FullPath(path);
                PsdImageStorage.AssetPath(path + ".meta");
                if (!string.Equals(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets),
                    entry.Guid, StringComparison.Ordinal))
                {
                    if (File.Exists(full) || Directory.Exists(full) || File.Exists(full + ".meta"))
                        Debug.LogWarning("导出回滚保留了无法确认归属的路径：" + path);
                    return;
                }
                if (directory && (!Directory.Exists(full) || Directory.EnumerateFileSystemEntries(full).Any())) return;
                if (!AssetDatabase.DeleteAsset(path))
                    Debug.LogWarning("导出回滚无法删除本次创建的资产：" + path);
            }
            catch (Exception exception)
            {
                // 不掩盖原导出错误，也不尝试对无法确认的路径做后备删除。
                Debug.LogWarning("导出回滚保留了未能清理的路径：" + entry.Path + "；" + exception.Message);
            }
        }
    }
}
