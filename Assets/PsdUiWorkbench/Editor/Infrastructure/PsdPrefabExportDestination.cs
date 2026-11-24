using System;
using System.IO;
using System.Linq;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    public static class PsdPrefabExportDestination
    {
        public static string NormalizeRoot(string path)
        {
            string normalized = NormalizeRootPath(path);
            AssertFolder(normalized);
            return normalized;
        }

        // 撤销基线只校验路径格式；磁盘位置可能在保存后变化，落盘导出时另行预检。
        internal static string NormalizeRootPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("请填写 Prefab 根目录。");
            string candidate = path.Trim().Replace('\\', '/').TrimEnd('/');
            if (candidate.Split('/').Any(part => part == "." || part == ".."))
                throw new ArgumentException("Prefab 根目录不能包含相对跳转。");

            if (Path.IsPathRooted(candidate))
            {
                if (Path.DirectorySeparatorChar == '\\' && !candidate.StartsWith("//", StringComparison.Ordinal) &&
                    (candidate.Length < 3 || candidate[1] != ':' || candidate[2] != '/'))
                    throw new ArgumentException("请输入完整绝对路径，或以 Assets 开头的工程相对路径。");
                string full = Path.GetFullPath(candidate).Replace('\\', '/');
                string assets = Path.GetFullPath(Application.dataPath).Replace('\\', '/').TrimEnd('/');
                var comparison = Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!full.Equals(assets, comparison) && !full.StartsWith(assets + "/", comparison))
                    throw new ArgumentException("Prefab 根目录必须位于当前工程的 Assets 内。");
                candidate = "Assets" + full.Substring(assets.Length);
            }

            if (candidate != "Assets" && !candidate.StartsWith("Assets/", StringComparison.Ordinal))
                throw new ArgumentException("Prefab 根目录必须位于当前工程的 Assets 内。");
            foreach (string part in candidate.Split('/')) AssertLeaf(part, "Prefab 根目录");
            return candidate;
        }

        public static string GetDirectory(string root, string interfaceName)
        {
            AssertLeaf(interfaceName, "工作台根节点名");
            string path = NormalizeRoot(root) + "/" + interfaceName;
            if (Overlaps(path, PsdGeneratedTextAssetFolders.DefaultFonts) ||
                Overlaps(path, PsdGeneratedTextAssetFolders.DefaultMaterials))
                throw new ArgumentException("界面 Prefab 目录不能与生成字库或材质目录重叠：" + path);
            AssertFolder(path);
            return path;
        }

        private static bool Overlaps(string first, string second) =>
            PsdImageStorage.IsInside(first, second) || PsdImageStorage.IsInside(second, first);

        public static string GetPrefabPath(string directory, string baseName)
        {
            AssertLeaf(baseName, "Prefab 文件名");
            return NormalizeRoot(directory) + "/" + baseName + ".prefab";
        }

        private static void AssertFolder(string path)
        {
            string full;
            try { full = PsdImageStorage.FullPath(path); }
            catch (InvalidOperationException exception)
            {
                throw new ArgumentException("Prefab 目录必须位于物理 Assets 内，不能经过链接或重解析点：" + path, exception);
            }
            for (string current = full; !Directory.Exists(current); current = Path.GetDirectoryName(current))
            {
                if (File.Exists(current) || File.Exists(current + ".meta") || Directory.Exists(current + ".meta"))
                    throw new IOException("Prefab 目录已被文件或孤立的 .meta 占用：" + path);
                if (string.IsNullOrEmpty(Path.GetDirectoryName(current)))
                    throw new IOException("找不到 Prefab 目录的有效父路径：" + path);
            }
        }

        private static void AssertLeaf(string name, string label)
        {
            if (string.IsNullOrWhiteSpace(name) || name.Trim() != name ||
                name.StartsWith(".", StringComparison.Ordinal) || name.EndsWith(".", StringComparison.Ordinal) ||
                name.EndsWith("~", StringComparison.Ordinal) || name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) ||
                name.Any(char.IsControl) ||
                name.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0 || IsReservedName(name))
                throw new ArgumentException(label + "必须是单个合法名称：" + name);
        }

        private static bool IsReservedName(string name)
        {
            string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
            return stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" ||
                stem == "CONIN$" || stem == "CONOUT$" || (stem.Length == 4 &&
                    (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                    "123456789¹²³".IndexOf(stem[3]) >= 0);
        }
    }
}
