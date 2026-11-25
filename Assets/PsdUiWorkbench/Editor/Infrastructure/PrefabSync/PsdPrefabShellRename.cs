using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    // 使用 Unity 的 Prefab 资产改名；Unity 同步文件名和根对象名，不重建层级。
    internal static class PsdPrefabShellRename
    {
        private static bool _applying;
        private static Snapshot _preview;
        private static string _previewTarget;

        internal static string PreviewPath(string prefabGuid, string interfaceName)
        {
            if (_applying) throw new InvalidOperationException("Prefab 外壳改名事务正在执行，不能重新预览。");
            _preview = null;
            _previewTarget = null;
            string source = Resolve(prefabGuid);
            string target = Destination(source, interfaceName);
            var snapshot = Capture(source, prefabGuid);
            CheckDestination(source, target);
            _preview = snapshot;
            _previewTarget = target;
            return target;
        }

        // expectedPath 是最近一次预览的目标路径；使用后消耗预览，取消或失败必须重新预览。
        internal static string Apply(string prefabGuid, string interfaceName, Func<bool> isCurrent, string expectedPath = null)
        {
            if (isCurrent == null) throw new ArgumentNullException(nameof(isCurrent));
            if (_applying) throw new InvalidOperationException("Prefab 外壳改名事务正在执行，不能重入。");
            _applying = true;
            var preview = _preview;
            string previewTarget = _previewTarget;
            _preview = null;
            _previewTarget = null;
            Snapshot before = null;
            byte[] written = null;
            string target = null;
            bool ownsWrite = false;
            try
            {
                CheckCurrent(isCurrent);
                string source = Resolve(prefabGuid);
                target = Destination(source, interfaceName);
                if (expectedPath != null && !string.Equals(expectedPath, target, StringComparison.Ordinal))
                    throw new InvalidOperationException("Prefab 路径已在预览后改变，请重新预览。");
                if (expectedPath != null)
                {
                    if (preview == null || previewTarget != target ||
                        !string.Equals(preview.Guid, prefabGuid, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("Prefab 预览已失效，请重新预览后再确认。");
                    Verify(preview, source, preview.Bytes, preview.RootName);
                }
                before = Capture(source, prefabGuid);
                CheckDestination(source, target);
                // 先以只读快照守卫强制重读，避免把外部磁盘修改当作旧的导入缓存覆盖掉。
                Import(source);
                Verify(before, source, before.Bytes, before.RootName);
                written = before.Bytes;
                CheckCurrent(isCurrent);
                Verify(before, source, before.Bytes, before.RootName);
                CheckDestination(source, target);
                if (source != target)
                {
                    // 同目录的 RenameAsset 会同步普通 Prefab 的根名。先在旧路径保存新根名会被导入器还原。
                    ownsWrite = true;
                    try
                    {
                        string error = AssetDatabase.RenameAsset(source, interfaceName);
                        if (!string.IsNullOrEmpty(error)) throw new IOException("Prefab 改名失败：" + error);
                    }
                    finally
                    {
                        string observed = AssetDatabase.GUIDToAssetPath(prefabGuid);
                        if (observed == target && File.Exists(PsdImageStorage.FullPath(target)))
                            written = File.ReadAllBytes(PsdImageStorage.FullPath(target));
                    }
                }
                Verify(before, target, written, interfaceName);
                CheckCurrent(isCurrent);
                Verify(before, target, written, interfaceName);
                return target;
            }
            catch (Exception failure)
            {
                if (ownsWrite && before != null)
                {
                    try { Rollback(before, target, written, interfaceName); }
                    catch (Exception rollback)
                    {
                        throw new AggregateException("Prefab 改名失败，且安全回滚未完成。已停止覆盖，请核对原路径：" +
                            before.Path + "；目标路径：" + target + "；GUID：" + before.Guid + "。", failure, rollback);
                    }
                }
                throw;
            }
            finally { _applying = false; }
        }

        private static string Resolve(string guid)
        {
            if (!System.Guid.TryParseExact(guid, "N", out _))
                throw new ArgumentException("必须提供明确链接的 Prefab GUID。", nameof(guid));
            string path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/", StringComparison.Ordinal) ||
                !path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(AssetDatabase.AssetPathToGUID(path), guid, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("链接的 Prefab 不存在或不在 Assets 内。");
            PsdImageStorage.FullPath(path);
            PsdImageStorage.FullPath(path + ".meta");
            return path;
        }

        private static string Destination(string source, string name)
        {
            string directory = source.Substring(0, source.LastIndexOf('/'));
            string target = PsdPrefabExportDestination.GetPrefabPath(directory, name);
            PsdImageStorage.FullPath(target);
            PsdImageStorage.FullPath(target + ".meta");
            return target;
        }

        private static void CheckDestination(string source, string target)
        {
            if (source == target) return;
            if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("不支持仅大小写不同的 Prefab 改名，请使用明确不同的名称。");
            string full = PsdImageStorage.FullPath(target);
            string directory = Path.GetDirectoryName(full);
            string leaf = Path.GetFileName(full);
            if (Directory.EnumerateFileSystemEntries(directory).Any(entry =>
                    string.Equals(Path.GetFileName(entry), leaf, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(entry), leaf + ".meta", StringComparison.OrdinalIgnoreCase)) ||
                !string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(target)))
                throw new IOException("目标 Prefab 或 .meta 已被占用：" + target);
            string error = AssetDatabase.ValidateMoveAsset(source, target);
            if (!string.IsNullOrEmpty(error)) throw new IOException("不能移动 Prefab：" + error);
        }

        private static void CheckCurrent(Func<bool> isCurrent)
        {
            if (!isCurrent()) throw new OperationCanceledException("工作台状态已改变或操作已取消，请重新预览。");
        }

        private static void CheckEditor(string path)
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("编辑器正在编译、导入或切换运行状态，不能修改 Prefab。");
            // 同时覆盖当前及仍加载的嵌套/返回栈 Stage；保守地要求关闭全部 Prefab Stage。
            if (PrefabStageUtility.GetCurrentPrefabStage() != null ||
                Resources.FindObjectsOfTypeAll<GameObject>().Any(go => go.scene.IsValid() && PrefabStageUtility.GetPrefabStage(go) != null))
                throw new InvalidOperationException("请关闭所有 PrefabStage 后再修改 Prefab 外壳。");
            if (!AssetDatabase.IsOpenForEdit(path, StatusQueryOptions.ForceUpdate) ||
                !AssetDatabase.IsOpenForEdit(path + ".meta", StatusQueryOptions.ForceUpdate))
                throw new IOException("Prefab 或 .meta 不可编辑，请先处理版本控制锁定。");
            foreach (string asset in new[] { path, path + ".meta" })
                if (!File.Exists(PsdImageStorage.FullPath(asset)) ||
                    (File.GetAttributes(PsdImageStorage.FullPath(asset)) & FileAttributes.ReadOnly) != 0)
                    throw new IOException("Prefab 或 .meta 不存在或为只读：" + asset);
        }

        private sealed class Snapshot
        {
            internal string Path, Guid, RootName, State, Identities;
            internal long RootId;
            internal byte[] Bytes, Meta;
        }

        private static Snapshot Capture(string path, string guid)
        {
            CheckEditor(path);
            if (Resolve(guid) != path) throw new InvalidOperationException("Prefab 路径已改变，请重新预览。");
            var result = new Snapshot { Path = path, Guid = guid,
                Bytes = File.ReadAllBytes(PsdImageStorage.FullPath(path)),
                Meta = File.ReadAllBytes(PsdImageStorage.FullPath(path + ".meta")) };
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (root == null || PrefabUtility.GetPrefabAssetType(root) != PrefabAssetType.Regular)
                throw new InvalidOperationException("只支持已保存的普通 Prefab，不支持变体、模型或丢失的资产。");
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(root, out string rootGuid, out long rootId) ||
                !string.Equals(rootGuid, guid, StringComparison.OrdinalIgnoreCase) || rootId == 0)
                throw new InvalidOperationException("不能确定 Prefab 根对象的持久身份。");
            if (AssetDatabase.LoadAllAssetsAtPath(path).Any(value => value != null && EditorUtility.IsDirty(value)))
                throw new InvalidOperationException("Prefab 有未保存修改，请先保存或放弃修改。");
            result.RootId = rootId;
            result.RootName = root.name;
            result.State = State(root);
            result.Identities = PsdPrefabSyncPatcher.PersistentIdentities(root.transform);
            EnsureBytes(path, guid, result.Bytes, result.Meta);
            return result;
        }

        private static string State(GameObject root, bool persistent = true)
        {
            var rows = new List<string>();
            var local = new Dictionary<UnityEngine.Object, string>();
            void Index(Transform node, string key)
            {
                local.Add(node.gameObject, key + ":go");
                var components = node.GetComponents<Component>();
                for (int i = 0; i < components.Length; i++)
                {
                    if (components[i] == null) throw new InvalidOperationException("Prefab 存在丢失脚本，不能安全改名。");
                    local.Add(components[i], key + ":c" + i);
                }
                for (int i = 0; i < node.childCount; i++) Index(node.GetChild(i), key + "/" + i);
            }
            Index(root.transform, "root");
            void Record(UnityEngine.Object value, string key)
            {
                if (value == null || persistent && EditorUtility.IsDirty(value))
                    throw new InvalidOperationException("Prefab 有丢失脚本或未保存修改，不能安全改名。");
                string Identity(UnityEngine.Object obj)
                {
                    if (obj == null) return "null";
                    if (local.TryGetValue(obj, out string localKey)) return "local:" + localKey;
                    if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(obj, out string guid, out long id) || id == 0)
                        throw new InvalidOperationException("Prefab 包含无法核实的对象身份或场景引用。");
                    return guid + ":" + id.ToString(CultureInfo.InvariantCulture);
                }
                var json = JObject.Parse(EditorJsonUtility.ToJson(value));
                var body = json.Properties().Single().Value;
                using (var serialized = new SerializedObject(value))
                using (var property = serialized.GetIterator())
                    while (property.Next(true))
                    {
                        if (property.propertyType != SerializedPropertyType.ObjectReference) continue;
                        var token = body.SelectToken(property.propertyPath.Replace(".Array.data[", "["));
                        if (token == null) continue;
                        var referenced = property.objectReferenceValue;
                        if (referenced == null && (property.objectReferenceInstanceIDValue != 0 ||
                            token is JObject obj && obj["fileID"]?.Value<long>() is long fileId && fileId != 0))
                            throw new InvalidOperationException("Prefab 包含无法解析的引用：" + property.propertyPath);
                        token.Replace(new JValue(Identity(referenced)));
                    }
                if (value == root && body is JObject rootBody) rootBody.Remove("m_Name");
                rows.Add(key + ":" + value.GetType().AssemblyQualifiedName + ":" + json.ToString(Formatting.None));
            }
            void Walk(Transform node, string key)
            {
                Record(node.gameObject, key + ":go");
                var components = node.GetComponents<Component>();
                for (int i = 0; i < components.Length; i++) Record(components[i], key + ":c" + i);
                for (int i = 0; i < node.childCount; i++) Walk(node.GetChild(i), key + "/" + i);
            }
            Walk(root.transform, "root");
            return string.Join("\n", rows);
        }


        private static void EnsureBytes(string path, string guid, byte[] bytes, byte[] meta)
        {
            if (Resolve(guid) != path || !bytes.SequenceEqual(File.ReadAllBytes(PsdImageStorage.FullPath(path))) ||
                !meta.SequenceEqual(File.ReadAllBytes(PsdImageStorage.FullPath(path + ".meta"))))
                throw new InvalidOperationException("Prefab 或 .meta 已被其他操作修改，已拒绝覆盖。");
        }

        private static void Verify(Snapshot before, string path, byte[] bytes, string rootName)
        {
            EnsureBytes(path, before.Guid, bytes, before.Meta);
            var after = Capture(path, before.Guid);
            if (after.RootId != before.RootId || after.RootName != rootName ||
                after.State != before.State || after.Identities != before.Identities)
                throw new InvalidOperationException("Prefab 根身份、节点、结构、组件或引用出现未授权变化。");
            EnsureBytes(path, before.Guid, bytes, before.Meta);
        }

        private static void Import(string path) => AssetDatabase.ImportAsset(path,
            ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);

        private static void Replace(string path, byte[] expected, byte[] replacement)
        {
            string full = PsdImageStorage.FullPath(path);
            string temporary = full + ".psd-shell-" + System.Guid.NewGuid().ToString("N") + "~";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                { stream.Write(replacement, 0, replacement.Length); stream.Flush(true); }
                if (!expected.SequenceEqual(File.ReadAllBytes(full)))
                    throw new InvalidOperationException("Prefab 在写入前已改变，已拒绝覆盖。");
                File.Replace(temporary, full, null);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static void Rollback(Snapshot before, string target, byte[] written, string writtenRootName)
        {
            if (written == null) throw new InvalidOperationException("无法确认本事务保存的磁盘版本，不能安全回滚。");
            string current = Resolve(before.Guid);
            if (current != before.Path && current != target)
                throw new InvalidOperationException("Prefab 已移至其他位置，不能安全回滚。");
            CheckEditor(current);
            EnsureBytes(current, before.Guid, written, before.Meta);
            // 保存/导入回调也可能写资产。只承认符合本事务改名意图的版本，不能吞掉别人的写入。
            var observed = Capture(current, before.Guid);
            if (observed.RootId != before.RootId || observed.Identities != before.Identities ||
                observed.State != before.State || observed.RootName != writtenRootName && observed.RootName != before.RootName)
                throw new InvalidOperationException("Prefab 存在不能归属于本事务的变化，已拒绝自动回滚。");
            if (current != before.Path)
            {
                CheckDestination(current, before.Path);
                string error = AssetDatabase.RenameAsset(current, Path.GetFileNameWithoutExtension(before.Path));
                if (!string.IsNullOrEmpty(error)) throw new IOException("Prefab 路径回滚失败：" + error);
                current = before.Path;
                var moved = Capture(current, before.Guid);
                if (!moved.Meta.SequenceEqual(before.Meta) ||
                    moved.RootId != before.RootId || moved.Identities != before.Identities ||
                    moved.State != before.State || moved.RootName != before.RootName)
                    throw new InvalidOperationException("路径回滚回调改变了 Prefab，已拒绝覆盖后续内容。");
                written = moved.Bytes;
            }
            if (!written.SequenceEqual(before.Bytes)) Replace(current, written, before.Bytes);
            Import(current);
            Verify(before, before.Path, before.Bytes, before.RootName);
        }
    }
}
