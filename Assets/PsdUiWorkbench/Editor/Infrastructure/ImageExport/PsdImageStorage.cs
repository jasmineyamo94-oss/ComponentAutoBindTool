using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    // 故障点位于真实的磁盘、导入和移动边界，测试结束应清空回调。
    public static class PsdImageExportFaults
    {
        public static Action<string, string> Inject { get; set; }
        internal static void Hit(string boundary, string path) => Inject?.Invoke(boundary, path);
    }

    internal static class PsdImageStorage
    {
        internal const string IndexName = ".psd-image-index.json";
        internal static string ProjectRoot => Path.GetDirectoryName(Application.dataPath);
        internal static string RecoveryRoot
        {
            get
            {
                string full = Path.Combine(ProjectRoot, "Library", "PsdUiWorkbench", "ImageRecovery");
                RejectReparse(full);
                return full;
            }
        }

        internal static string AssetPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path) || path.IndexOf('\\') >= 0 ||
                path.Split('/').Any(part => part.Length == 0 || part == "." || part == ".." ||
                    part.TrimEnd(' ', '.') != part || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
                !(path == "Assets" || path.StartsWith("Assets/", StringComparison.Ordinal)))
                throw new InvalidOperationException("图片路径必须位于物理 Assets 内，不能包含相对跳转：" + path);
            string full = Path.GetFullPath(Path.Combine(ProjectRoot, path));
            string assets = Path.GetFullPath(Application.dataPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (path != "Assets" && !full.StartsWith(assets, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("图片路径越过 Assets 边界：" + path);
            RejectReparse(full);
            return path;
        }
        internal static string FullPath(string path) => Path.GetFullPath(Path.Combine(ProjectRoot, AssetPath(path)));

        private static void RejectReparse(string full)
        {
            for (string current = full; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                try
                {
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidOperationException("图片存储不能经过符号链接或重解析路径：" + current);
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
            }
        }

        internal static string RecoveryFile(string id)
        {
            if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidOperationException("无效的图片恢复标识。");
            string full = Path.Combine(RecoveryRoot, id + ".json");
            RejectReparse(full);
            return full;
        }

        internal static bool IsInside(string path, string folder) =>
            string.Equals(path, folder, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);

        internal static void Preflight(IEnumerable<string> folders, long requiredBytes)
        {
            foreach (string folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string full = FullPath(folder);
                for (string current = full; !Directory.Exists(current); current = Path.GetDirectoryName(current))
                {
                    if (File.Exists(current)) throw new IOException("图片目录被文件占用：" + folder);
                    if (string.IsNullOrEmpty(Path.GetDirectoryName(current))) throw new IOException("图片目录不可用：" + folder);
                }
                string ancestor = full;
                while (!Directory.Exists(ancestor)) ancestor = Path.GetDirectoryName(ancestor);
                var drive = new DriveInfo(Path.GetPathRoot(full));
                if (drive.IsReady && drive.AvailableFreeSpace < checked(requiredBytes * 2 + 1024 * 1024))
                    throw new IOException("图片导出磁盘空间不足：" + folder);
                string probe = Path.Combine(ancestor, ".psd-image-probe-" + Guid.NewGuid().ToString("N"));
                try
                {
                    using var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    stream.WriteByte(0); stream.Flush(true);
                }
                finally { if (File.Exists(probe)) File.Delete(probe); }
                PsdImageExportFaults.Hit("磁盘预检完成", folder);
            }
        }
        internal static void EnsureFolder(string path)
        {
            if (File.Exists(FullPath(path))) throw new InvalidOperationException("图片目录被文件占用：" + path);
            if (AssetDatabase.IsValidFolder(path)) return;
            if (path == "Assets") throw new IOException("项目物理 Assets 目录不可用。");
            string parent = path.Substring(0, path.LastIndexOf('/'));
            EnsureFolder(parent);
            string guid = AssetDatabase.CreateFolder(parent, Path.GetFileName(path));
            if (string.IsNullOrEmpty(guid) || !AssetDatabase.IsValidFolder(path))
                throw new IOException("创建图片目录失败：" + path);
        }
        internal static string Hash(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }
        internal static string FileHash(string path)
        {
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }
        internal static string Signature(string path)
        {
            string full = FullPath(path);
            AssetPath(path + ".meta");
            if (Directory.Exists(full + ".meta")) throw new InvalidOperationException("图片元数据位置被目录占用：" + path);
            if (!File.Exists(full)) return "";
            return FileHash(full) + ":" + (File.Exists(full + ".meta") ? FileHash(full + ".meta") : "");
        }
        internal static string FileStamp(string path)
        {
            string full = FullPath(path);
            AssetPath(path + ".meta");
            var file = new FileInfo(full);
            if (!file.Exists) return "";
            var meta = new FileInfo(full + ".meta");
            return file.Length + ":" + file.LastWriteTimeUtc.Ticks + ":" +
                (meta.Exists ? meta.Length + ":" + meta.LastWriteTimeUtc.Ticks : "");
        }
        internal static void AtomicText(string path, string text, Action beforeReplace = null)
        {
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".pending";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] bytes = new UTF8Encoding(false).GetBytes(text); stream.Write(bytes, 0, bytes.Length); stream.Flush(true);
                }
                beforeReplace?.Invoke();
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        internal static string ImportSignature(string path)
        {
            var importer = AssetImporter.GetAtPath(path);
            return importer == null ? "" : Hash(Encoding.UTF8.GetBytes(EditorJsonUtility.ToJson(importer)));
        }
        internal static PsdImageLibraryIndex LoadIndex(string path)
        {
            string full = FullPath(path);
            if (Directory.Exists(full)) throw new InvalidOperationException("图片索引位置被目录占用：" + path);
            if (!File.Exists(full)) return new PsdImageLibraryIndex();
            PsdImageLibraryIndex index;
            try { index = JsonUtility.FromJson<PsdImageLibraryIndex>(File.ReadAllText(full)); }
            catch (Exception exception) { throw new InvalidOperationException("图片受管索引损坏，已停止写入：" + path, exception); }
            if (index == null || index.Version != 1 || index.Assets == null || index.SearchCache == null ||
                index.Assets.Any(entry => entry == null || entry.Sources == null || entry.Sources.Any(source => source == null)) ||
                index.SearchCache.Any(entry => entry == null))
                throw new InvalidOperationException("图片受管索引版本或内容无效：" + path);
            if (index.CommittedTransactions == null) index.CommittedTransactions = new List<string>();
            foreach (var entry in index.Assets) AssetPath(entry.Path);
            foreach (var entry in index.SearchCache) AssetPath(entry.Path);
            return index;
        }
    }

    [Serializable] internal sealed class PsdImageLibraryIndex
    {
        public int Version = 1;
        public string TransactionId = "";
        public List<string> CommittedTransactions = new List<string>();
        public List<PsdImageManagedEntry> Assets = new List<PsdImageManagedEntry>();
        public List<PsdImageSearchEntry> SearchCache = new List<PsdImageSearchEntry>();
    }
    [Serializable] internal sealed class PsdImageManagedEntry
    {
        public string Guid = "";
        public long FileId;
        public string Path = "";
        public string Name = "";
        public string Fingerprint = "";
        public string Signature = "";
        public string ImportSignature = "";
        public bool Owned;
        public bool Common;
        public bool IsSliced;
        public string SourcePixelsFingerprint = "";
        public string KeptForSourcePixelsFingerprint = "";
        public bool PreferExistingBorder;
        public bool Superseded;
        // 仅显式 Border 升级可保留规范源原有的 Simple 输出契约。
        public string CanonicalSimpleFingerprint = "";
        // 规范源与消费节点分离；取消某个节点的复用不能改变资源归属。
        public string CanonicalSourceDocument = "";
        public int CanonicalSourceId;
        public List<PsdImageSourceEntry> Sources = new List<PsdImageSourceEntry>();
    }
    [Serializable] internal sealed class PsdImageSourceEntry
    {
        public string Document = "";
        public int Layer;
    }
    [Serializable] internal sealed class PsdImageSearchEntry
    {
        public string Path = "";
        public string Signature = "";
        public string Stamp = "";
        public string ImportSignature = "";
        public string Fingerprint = "";
    }
}
