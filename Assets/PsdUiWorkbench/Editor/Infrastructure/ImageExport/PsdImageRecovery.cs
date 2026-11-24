using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    public sealed class PsdImageRecoveryItem
    {
        public string Id { get; internal set; }
        public string Diagnostic { get; internal set; }
        public IReadOnlyList<string> AssetPaths { get; internal set; }
    }

    public static class PsdImageRecovery
    {
        public static IReadOnlyList<PsdImageRecoveryItem> ListPending()
        {
            if (!Directory.Exists(PsdImageStorage.RecoveryRoot)) return Array.Empty<PsdImageRecoveryItem>();
            var result = new List<PsdImageRecoveryItem>();
            foreach (string path in Directory.GetFiles(PsdImageStorage.RecoveryRoot, "*.json"))
            {
                string id = Path.GetFileNameWithoutExtension(path);
                if (!System.Guid.TryParseExact(id, "N", out _)) continue;
                try
                {
                    var journal = PsdImageJournal.Open(id);
                    result.Add(new PsdImageRecoveryItem { Id = id, Diagnostic = journal.Data.Diagnostic,
                        AssetPaths = journal.Data.Operations.Select(op => op.Path).ToArray() });
                }
                catch (Exception exception)
                {
                    result.Add(new PsdImageRecoveryItem { Id = id, Diagnostic = "恢复日志不可读，未执行删除：" + exception.Message,
                        AssetPaths = Array.Empty<string>() });
                }
            }
            return result;
        }

        internal static void EnsureCanReuse(string path, string indexPath, string ownTransactionId = null)
        {
            PsdImageStorage.AssetPath(path);
            PsdImageStorage.AssetPath(indexPath);
            if (!Directory.Exists(PsdImageStorage.RecoveryRoot)) return;
            string guid = AssetDatabase.AssetPathToGUID(path);
            // 只枚举恢复日志，不扫描 Assets 或其他索引；跨索引不能接纳仍可能被原事务回滚的产物。
            foreach (string journalPath in Directory.GetFiles(PsdImageStorage.RecoveryRoot, "*.json"))
            {
                string id = Path.GetFileNameWithoutExtension(journalPath);
                if (!System.Guid.TryParseExact(id, "N", out _)) continue;
                PsdImageJournal journal;
                try { journal = PsdImageJournal.Open(id); }
                catch (FileNotFoundException) { continue; }
                catch (Exception exception)
                { throw new InvalidOperationException("图片恢复日志不可核验，请先恢复或检查未完成事务：" + id, exception); }
                if (id == ownTransactionId) continue;
                if (!journal.Data.Operations.Any(operation =>
                    string.Equals(operation.Path, path, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(operation.OriginalPath, path, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(guid) && operation.Guid == guid))) continue;
                try { if (journal.HasCommittedIndex()) continue; }
                catch (Exception exception)
                { throw new InvalidOperationException("图片原事务的提交状态不可核验，请先恢复：" + path, exception); }
                throw new InvalidOperationException("图片属于未提交事务，请先恢复后再复用：" + path);
            }
        }

        public static bool TryRollback(string id, out string diagnostic)
        {
            try
            {
                var journal = PsdImageJournal.Open(id);
                string root = string.IsNullOrEmpty(journal.Data.IndexPath) ? "" :
                    Path.GetDirectoryName(journal.Data.IndexPath).Replace('\\', '/');
                if (string.IsNullOrEmpty(root) || !Directory.Exists(PsdImageStorage.FullPath(root)))
                    return journal.Rollback(out diagnostic);
                using var indexLock = new FileStream(PsdImageStorage.FullPath(root + "/.psd-image-index.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return journal.Rollback(out diagnostic);
            }
            catch (Exception exception) { diagnostic = "恢复未完成：" + exception.Message; return false; }
        }
    }

    [Serializable] internal sealed class PsdImageJournalData
    {
        public int Version = 1;
        public string Id = "";
        public string IndexPath = "";
        public string Diagnostic = "待提交的图片事务，可重试安全回滚。";
        public List<PsdImageJournalOperation> Operations = new List<PsdImageJournalOperation>();
    }
    [Serializable] internal sealed class PsdImageJournalOperation
    {
        public string Kind = "";
        public string Path = "";
        public string OriginalPath = "";
        public string Signature = "";
        public string Guid = "";
        public string ImportSignature = "";
        public long FileId;
        public string OriginalSignature = "";
        public string OriginalImportSignature = "";
        public string ImporterSnapshot = "";
        public string PixelFileHash = "";
        public string ExpectedBorderImportSignature = "";
        public bool Materialized;
    }

    internal sealed class PsdImageJournal
    {
        internal PsdImageJournalData Data { get; }
        private string JournalPath => PsdImageStorage.RecoveryFile(Data.Id);
        internal PsdImageJournal(string indexPath = "")
        {
            Data = new PsdImageJournalData { Id = System.Guid.NewGuid().ToString("N"), IndexPath = indexPath };
            Save();
        }
        private PsdImageJournal(PsdImageJournalData data) { Data = data; }
        internal static PsdImageJournal Open(string id)
        {
            if (!System.Guid.TryParseExact(id, "N", out _)) throw new InvalidOperationException("无效的恢复事务标识。");
            var data = JsonUtility.FromJson<PsdImageJournalData>(File.ReadAllText(PsdImageStorage.RecoveryFile(id)));
            if (data == null || data.Version != 1 || data.Id != id || data.Operations == null)
                throw new InvalidOperationException("恢复日志格式无效。");
            if (data.Operations.Any(operation => operation == null))
                throw new InvalidOperationException("恢复日志包含空操作。");
            foreach (var operation in data.Operations)
            {
                PsdImageStorage.AssetPath(operation.Path);
                if (operation.Kind == "移动") PsdImageStorage.AssetPath(operation.OriginalPath);
                else if (operation.Kind != "新建" && operation.Kind != "边界")
                    throw new InvalidOperationException("恢复操作类型无效。");
                if (operation.Kind == "新建" && !string.IsNullOrEmpty(operation.Guid)) operation.Materialized = true;
            }
            if (!string.IsNullOrEmpty(data.IndexPath)) PsdImageStorage.AssetPath(data.IndexPath);
            return new PsdImageJournal(data);
        }
        internal PsdImageJournalOperation BeforeCreate(string path)
        {
            string full = PsdImageStorage.FullPath(path);
            PsdImageStorage.AssetPath(path + ".meta");
            if (File.Exists(full) || File.Exists(full + ".meta") || Directory.Exists(full) || Directory.Exists(full + ".meta") ||
                !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets)))
                throw new InvalidOperationException("不能覆盖现有图片或元数据：" + path);
            var operation = new PsdImageJournalOperation { Kind = "新建", Path = path };
            Data.Operations.Add(operation); Save(); return operation;
        }
        internal PsdImageJournalOperation BeforeMove(string from, string to)
        {
            PsdImageStorage.AssetPath(from);
            string full = PsdImageStorage.FullPath(to);
            PsdImageStorage.AssetPath(to + ".meta");
            if (File.Exists(full) || File.Exists(full + ".meta") || Directory.Exists(full) || Directory.Exists(full + ".meta"))
                throw new InvalidOperationException("公共图片目标已占用：" + to);
            var operation = new PsdImageJournalOperation { Kind = "移动", Path = to, OriginalPath = from,
                Signature = PsdImageStorage.Signature(from), Guid = AssetDatabase.AssetPathToGUID(from),
                ImportSignature = PsdImageStorage.ImportSignature(from) };
            var sprite = AssetDatabase.LoadAllAssetsAtPath(from).OfType<Sprite>().SingleOrDefault();
            if (sprite == null || !AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string guid, out long fileId) ||
                guid != operation.Guid)
                throw new IOException("移动前无法冻结受管 Sprite 身份：" + from);
            operation.FileId = fileId;
            Data.Operations.Add(operation); Save(); return operation;
        }
        internal PsdImageJournalOperation BeforeBorder(string path, Sprite sprite)
        {
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string guid, out long fileId))
                throw new IOException("无法冻结公共图片身份：" + path);
            var importer = AssetImporter.GetAtPath(path);
            if (importer == null) throw new IOException("公共图片导入器不可用：" + path);
            var operation = new PsdImageJournalOperation
            {
                Kind = "边界", Path = path, Guid = guid, FileId = fileId,
                Signature = PsdImageStorage.Signature(path), ImportSignature = PsdImageStorage.ImportSignature(path),
                OriginalSignature = PsdImageStorage.Signature(path),
                OriginalImportSignature = PsdImageStorage.ImportSignature(path),
                ImporterSnapshot = EditorJsonUtility.ToJson(importer),
                PixelFileHash = PsdImageStorage.FileHash(PsdImageStorage.FullPath(path))
            };
            Data.Operations.Add(operation); Save(); return operation;
        }
        internal void MarkCreated(PsdImageJournalOperation operation)
        {
            operation.Materialized = true;
            Save();
        }
        internal void Stamp(PsdImageJournalOperation operation)
        {
            operation.Signature = PsdImageStorage.Signature(operation.Path);
            operation.Guid = AssetDatabase.AssetPathToGUID(operation.Path);
            operation.ImportSignature = PsdImageStorage.ImportSignature(operation.Path);
            operation.Materialized = true;
            Save();
        }
        internal void ExpectBorder(PsdImageJournalOperation operation, string expectedImportSignature)
        {
            operation.ExpectedBorderImportSignature = expectedImportSignature;
            Save();
        }
        internal void ExpectFile(PsdImageJournalOperation operation, byte[] bytes)
        {
            operation.Signature = PsdImageStorage.Hash(bytes) + ":"; Save();
        }
        internal void Save()
        {
            Directory.CreateDirectory(PsdImageStorage.RecoveryRoot);
            PsdImageStorage.AtomicText(JournalPath, JsonUtility.ToJson(Data, true));
        }
        internal void Forget()
        {
            if (File.Exists(JournalPath)) File.Delete(JournalPath);
        }
        internal bool HasCommittedIndex()
        {
            if (string.IsNullOrEmpty(Data.IndexPath)) return false;
            string signature = IndexSignature();
            var index = PsdImageStorage.LoadIndex(Data.IndexPath);
            ValidateIndex(signature);
            return index.TransactionId == Data.Id || index.CommittedTransactions.Contains(Data.Id);
        }
        internal bool Rollback(out string diagnostic)
        {
            string indexSignature = IndexSignature();
            var index = string.IsNullOrEmpty(Data.IndexPath) ? null : PsdImageStorage.LoadIndex(Data.IndexPath);
            ValidateIndex(indexSignature);
            // 保留已提交事务的历史决定，防止较新的提交覆盖事务标识后误回滚旧事务。
            if (index != null && (index.TransactionId == Data.Id || index.CommittedTransactions.Contains(Data.Id)))
            { Forget(); diagnostic = "图片事务已提交，无需回滚。"; return true; }
            var failures = new List<string>();
            for (int i = Data.Operations.Count - 1; i >= 0; i--)
            {
                var op = Data.Operations[i];
                try
                {
                    ValidateIndex(indexSignature);
                    // 较新的事务可能接纳了旧事务尚未提交的 PNG；已有有效引用时不再拥有删除或移回权。
                    if (IsCommittedReference(index, op))
                    { ValidateIndex(indexSignature); Data.Operations.RemoveAt(i); Save(); continue; }
                    string full = PsdImageStorage.FullPath(op.Path);
                    if (op.Kind == "移动")
                    {
                        PsdImageStorage.AssetPath(op.OriginalPath);
                        if (!File.Exists(full) && !File.Exists(full + ".meta") && !Directory.Exists(full) &&
                            IdentityMatches(op, op.OriginalPath) &&
                            PsdImageStorage.Signature(op.OriginalPath) == op.Signature &&
                            PsdImageStorage.ImportSignature(op.OriginalPath) == op.ImportSignature)
                        { Data.Operations.RemoveAt(i); Save(); continue; }
                    }
                    if (op.Kind == "边界" && PsdImageStorage.Signature(op.Path) == op.OriginalSignature &&
                        PsdImageStorage.ImportSignature(op.Path) == op.OriginalImportSignature && IdentityMatches(op, op.Path))
                    { Data.Operations.RemoveAt(i); Save(); continue; }
                    if (!File.Exists(full) && !File.Exists(full + ".meta") && !Directory.Exists(full))
                    { Data.Operations.RemoveAt(i); Save(); continue; }
                    if (op.Kind == "新建" && !op.Materialized)
                        throw new InvalidOperationException("文件未完成自有写入登记，禁止删除：" + op.Path);
                    // 未记账的新 Border 只有在预先落盘的整份导入器签名与 PNG 原字节、身份均匹配时才允许撤销。
                    bool knownBorderChange = op.Kind == "边界" && !op.Materialized &&
                        !string.IsNullOrEmpty(op.ExpectedBorderImportSignature) && File.Exists(full) &&
                        PsdImageStorage.FileHash(full) == op.PixelFileHash &&
                        PsdImageStorage.ImportSignature(op.Path) == op.ExpectedBorderImportSignature && IdentityMatches(op, op.Path);
                    if (!knownBorderChange && (string.IsNullOrEmpty(op.Signature) || PsdImageStorage.Signature(op.Path) != op.Signature ||
                        (!string.IsNullOrEmpty(op.ImportSignature) && PsdImageStorage.ImportSignature(op.Path) != op.ImportSignature) ||
                        (!string.IsNullOrEmpty(op.Guid) && AssetDatabase.AssetPathToGUID(op.Path) != op.Guid)))
                        throw new InvalidOperationException("文件或导入设置已外部变化，保留：" + op.Path);
                    if (!IdentityMatches(op, op.Path))
                        throw new InvalidOperationException("Sprite 的 GUID 或 fileID 已变化，保留：" + op.Path);
                    if (op.Kind == "移动")
                    {
                        string original = PsdImageStorage.FullPath(op.OriginalPath);
                        if (File.Exists(original) || File.Exists(original + ".meta") || Directory.Exists(original))
                            throw new InvalidOperationException("原位置被占用，保留移动产物：" + op.Path);
                        PsdImageStorage.EnsureFolder(Path.GetDirectoryName(op.OriginalPath).Replace('\\', '/'));
                        ValidateIndex(indexSignature);
                        string error = AssetDatabase.MoveAsset(op.Path, op.OriginalPath);
                        if (!string.IsNullOrEmpty(error)) throw new IOException(error);
                        if (!IdentityMatches(op, op.OriginalPath) ||
                            PsdImageStorage.Signature(op.OriginalPath) != op.Signature ||
                            PsdImageStorage.ImportSignature(op.OriginalPath) != op.ImportSignature ||
                            File.Exists(full) || File.Exists(full + ".meta"))
                            throw new IOException("移回后物理身份或元数据不一致，请检查恢复日志：" + op.OriginalPath);
                    }
                    else if (op.Kind == "边界")
                    {
                        if (PsdImageStorage.FileHash(full) != op.PixelFileHash)
                            throw new IOException("公共图片 PNG 已变化，禁止恢复导入器：" + op.Path);
                        ValidateIndex(indexSignature);
                        PsdImageImport.RestoreImporter(op.Path, op.ImporterSnapshot);
                        if (!IdentityMatches(op, op.Path) || PsdImageStorage.Signature(op.Path) != op.OriginalSignature ||
                            PsdImageStorage.ImportSignature(op.Path) != op.OriginalImportSignature)
                            throw new IOException("公共图片导入器恢复后签名不一致，请检查：" + op.Path);
                    }
                    else
                    {
                        ValidateIndex(indexSignature);
                        if (string.IsNullOrEmpty(op.Guid) && !File.Exists(full + ".meta"))
                            File.Delete(full);
                        else if (!AssetDatabase.DeleteAsset(op.Path))
                            throw new IOException("无法删除签名仍匹配的自有图片：" + op.Path);
                    }
                    Data.Operations.RemoveAt(i); Save();
                }
                catch (Exception exception) { failures.Add(exception.Message); }
            }
            if (failures.Count == 0) { Forget(); diagnostic = "图片暂存资源已安全回滚。"; return true; }
            diagnostic = "部分图片资源保留，需检查后重试：" + string.Join("；", failures);
            Data.Diagnostic = diagnostic; Save(); return false;
        }
        private static bool IdentityMatches(PsdImageJournalOperation operation, string path)
        {
            if (string.IsNullOrEmpty(operation.Guid)) return true;
            if (AssetDatabase.AssetPathToGUID(path) != operation.Guid) return false;
            return operation.FileId == 0 || AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().Any(sprite =>
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string guid, out long fileId) &&
                guid == operation.Guid && fileId == operation.FileId);
        }
        private string IndexSignature()
        {
            if (string.IsNullOrEmpty(Data.IndexPath)) return "";
            string full = PsdImageStorage.FullPath(Data.IndexPath);
            if (Directory.Exists(full)) throw new InvalidOperationException("图片索引位置被目录占用：" + Data.IndexPath);
            return File.Exists(full) ? PsdImageStorage.FileHash(full) : "";
        }

        private void ValidateIndex(string signature)
        {
            if (IndexSignature() != signature)
                throw new InvalidOperationException("恢复期间图片索引已外部变化，保留待恢复资源。");
        }

        private static bool IsCommittedReference(PsdImageLibraryIndex index, PsdImageJournalOperation operation)
        {
            if (index == null || string.IsNullOrEmpty(index.TransactionId)) return false;
            var entries = index.Assets.Where(entry =>
                string.Equals(entry.Path, operation.Path, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (entries.Length == 0) return false;
            string guid = AssetDatabase.AssetPathToGUID(operation.Path);
            string signature = PsdImageStorage.Signature(operation.Path);
            string importSignature = PsdImageStorage.ImportSignature(operation.Path);
            return AssetDatabase.LoadAllAssetsAtPath(operation.Path).OfType<Sprite>().Any(sprite =>
                AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string spriteGuid, out long fileId) &&
                spriteGuid == guid && entries.Any(entry => entry.Guid == guid && entry.FileId == fileId &&
                    entry.Signature == signature && entry.ImportSignature == importSignature));
        }
    }
}
