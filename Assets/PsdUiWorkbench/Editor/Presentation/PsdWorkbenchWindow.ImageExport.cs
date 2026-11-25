using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using UnityEditor;
using UnityEngine;

namespace PsdUiWorkbench.Presentation
{
    public sealed partial class PsdWorkbenchWindow
    {
        private bool _imageExportActive;

        private void AddImageExportMenu(GenericMenu menu, Func<bool> isCurrent)
        {
            AddPrefabExportSourceMenu(menu, "", isCurrent);
            AddPrefabExportSourceMenu(menu, "另存为副本/", isCurrent, saveCopy: true);
            AddLinkedPrefabRename(menu, isCurrent);
            menu.AddItem(new GUIContent("图片资源/设置、命名与仅导出 PNG…"), false,
                () => OpenPrefabExportSource(true, isCurrent, imagesOnly: true));
            menu.AddItem(new GUIContent("图片资源/检查未完成事务…"), false, ShowImageRecoveryMenu);
        }

        private void AddLinkedPrefabRename(GenericMenu menu, Func<bool> isCurrent)
        {
            var config = PsdPrefabSyncRepository.Load(_assetGuid);
            string prefabGuid;
            try { prefabGuid = config.PrimaryPrefabGuid; }
            finally { DestroyImmediate(config); }
            if (string.IsNullOrEmpty(prefabGuid)) return;
            string sourcePath = AssetDatabase.GUIDToAssetPath(prefabGuid);
            if (!IsExistingPrefab(sourcePath)) return;
            string name = _session.GetDocumentRootName();
            var asset = AssetDatabase.LoadAssetAtPath<GameObject>(sourcePath);
            if (asset.name == name && System.IO.Path.GetFileNameWithoutExtension(sourcePath) == name) return;
            menu.AddItem(new GUIContent("同步已关联 Prefab 的名称…"), false, () =>
            {
                bool Current()
                {
                    if (!isCurrent()) return false;
                    var latest = PsdPrefabSyncRepository.Load(_assetGuid);
                    try { return string.Equals(latest.PrimaryPrefabGuid, prefabGuid, StringComparison.OrdinalIgnoreCase); }
                    finally { DestroyImmediate(latest); }
                }
                try
                {
                    if (!Current()) throw new InvalidOperationException("导出上下文已变化，请重新打开导出菜单。");
                    string target = PsdPrefabShellRename.PreviewPath(prefabGuid, name);
                    if (!EditorUtility.DisplayDialog("同步 Prefab 外壳名称",
                        $"原路径：{sourcePath}\n目标路径：{target}\n根对象：{asset.name} → {name}\n只同步名称，不重新生成 UI 或修改 PSD。",
                        "同步名称", "取消")) return;
                    string result = PsdPrefabShellRename.Apply(prefabGuid, name, Current, target);
                    _prefabSyncStamp = null;
                    RefreshPrefabSyncStatus();
                    _status.text = "已同步 Prefab 外壳名称：" + result;
                    SetExportFeedback("已同步 Prefab 名称", result);
                }
                catch (Exception exception) { _status.text = "未能同步 Prefab 名称：" + exception.Message; }
            });
        }

        private void AddPrefabExportSourceMenu(GenericMenu menu, string prefix, Func<bool> isCurrent,
            IPsdPrefabExportExtension extension = null, bool saveCopy = false)
        {
            menu.AddItem(new GUIContent(prefix + "独立 PNG（正式导出）"), false,
                () => OpenPrefabExportSourceWithIntent(true, isCurrent, extension, false, saveCopy));
            menu.AddItem(new GUIContent(prefix + "直接引用 PSD Sprite（快速调试）"), false,
                () => OpenPrefabExportSourceWithIntent(false, isCurrent, extension, false, saveCopy));
        }

        private void OpenPrefabExportSource(bool usePng, Func<bool> isCurrent,
            IPsdPrefabExportExtension extension = null, bool imagesOnly = false)
            => OpenPrefabExportSourceWithIntent(usePng, isCurrent, extension, imagesOnly, false);

        private void OpenPrefabExportSourceWithIntent(bool usePng, Func<bool> isCurrent,
            IPsdPrefabExportExtension extension, bool imagesOnly, bool saveCopy)
        {
            try
            {
                SetExportFeedback(null);
                if (!isCurrent()) throw new InvalidOperationException("导出菜单已过期，请重新打开导出入口。");
                if (!CanExport) throw new InvalidOperationException("编辑器当前不可导出，请稍后重试。");
                if (!imagesOnly && extension == null && _attachWindowScripts?.value == true)
                    extension = PsdPrefabExportExtensions.WindowScriptAttachment ??
                        throw new InvalidOperationException("窗口脚本挂载扩展不可用；请启用扩展，或取消勾选后导出。");
                if (!imagesOnly && !saveCopy && UsesWorkbenchDestination(extension))
                {
                    var settings = PsdImageExportSettings.instance;
                    var requested = usePng ? settings.Capture(_assetGuid) : null;
                    if (requested != null) requested.UsePng = true;
                    if (TryReviewExistingPrefab(() => GetSuggestedPrefabPath(settings.PrefabRoot), requested,
                        PsdTmpRenderingMode.OuterOutline, extension != null)) return;
                }
                if (usePng)
                {
                    OpenImageExportSettingsForIntent(PsdTmpRenderingMode.OuterOutline, imagesOnly, null, extension, saveCopy);
                    return;
                }
                // 快速调试只读取已保存的 Prefab 根目录，不读取或写入图片审核设置。
                var context = !saveCopy && extension == null ? CreatePrefabExportContext(PsdTmpRenderingMode.OuterOutline)
                    : CreateExportContext(PsdTmpRenderingMode.OuterOutline, null, extension, saveCopy);
                if (extension != null) OpenExportExtension(extension, context);
                else ChoosePrefabPath(context, saveCopy);
            }
            catch (Exception exception) { _status.text = "无法导出：" + exception.Message; }
        }

        public void OpenImageExportSettings(PsdTmpRenderingMode renderingMode = PsdTmpRenderingMode.OuterOutline,
            bool imagesOnly = false, IReadOnlyList<int> scope = null, IPsdPrefabExportExtension extension = null)
            => OpenImageExportSettingsForIntent(renderingMode, imagesOnly, scope, extension, false);

        private void OpenImageExportSettingsForIntent(PsdTmpRenderingMode renderingMode, bool imagesOnly,
            IReadOnlyList<int> scope, IPsdPrefabExportExtension extension, bool saveCopy)
        {
            if (!CanExport) return;
            try
            {
                var current = CaptureImageExportCurrent(false);
                var exportScope = scope?.ToArray();
                var plan = PsdPrefabPlanner.Build(_session.Document, _session.CaptureVisibility(), _session.CaptureExport(),
                    _session.CaptureNames(), prefabReuse: _session.CapturePrefabReuse());
                var imageIds = ScopeImageIds(plan, exportScope);
                // Capture 返回独立草稿；菜单来源优先于已保存的来源，不在此持久化。
                var options = PsdImageExportSettings.instance.Capture(_assetGuid);
                options.UsePng = true;
                bool ReviewInstead(PsdImageExportOptions accepted) =>
                    !imagesOnly && !saveCopy && UsesWorkbenchDestination(extension) &&
                    TryReviewExistingPrefab(() => GetSuggestedPrefabPath(accepted.PrefabRoot), accepted, renderingMode, extension != null);
                PsdImageExportWindow.OpenForSelection(plan, options, accepted =>
                {
                    if (!current()) throw new InvalidOperationException("PSD 或节点配置已变化，请重新打开图片资源设置。");
                    if (imagesOnly)
                    {
                        ExportPngImages(accepted, exportScope);
                        return;
                    }
                    var context = CreateExportContext(renderingMode, accepted, extension, saveCopy);
                    if (extension != null)
                    {
                        context.EnsureCurrent();
                        extension.Open(context);
                    }
                    else ChooseImagePrefabPath(context);
                }, current, _source.Resolve, imageIds, selectedIds: null, locateNodes: (ids, primary) =>
                {
                    if (!current()) throw new InvalidOperationException("PSD 文档或节点配置已变化，请重新打开图片审核。");
                    if (!LocateImageLayers(ids, primary))
                        throw new InvalidOperationException("目标图层已不存在或当前工作台不可用，未改变选择。");
                }, reviewInstead: ReviewInstead, reviewMessage: () => _exportFeedback == "无改动，未写入" ? _status.text : null);
            }
            catch (Exception exception) { _status.text = "无法打开图片资源设置：" + exception.Message; }
        }

        public bool LocateImageLayers(IReadOnlyList<int> ids, int? primaryId = null)
        {
            if (_tree == null || _session?.Document == null || ids == null || ids.Count == 0) return false;
            var targets = ids.Distinct().ToArray();
            if (targets.Any(id => _session.Document.Find(id) == null)) return false;
            if (!_tree.RevealNodes(targets, primaryId)) return false;
            SelectLayers(targets, primaryId);
            Show();
            Focus();
            FocusSelected();
            // 首次打开的延迟适配和窗口布局完成后，再聚焦一次；后续选择不得被旧请求覆盖。
            var session = _session;
            var document = session.Document;
            var preview = _preview;
            var navigationPanel = preview?.panel;
            long context = session.ContextVersion;
            int? primary = session.SelectedId;
            var selection = session.SelectedIds.ToArray();
            preview?.schedule.Execute(() =>
            {
                if (this != null && _session == session && session.Document == document &&
                    session.ContextVersion == context && _preview == preview &&
                    navigationPanel != null && preview.panel == navigationPanel &&
                    session.SelectedId == primary && session.SelectedIds.SequenceEqual(selection))
                    FocusSelected();
            });
            return true;
        }

        private void ChooseImagePrefabPath(PsdPrefabExportContext context)
        {
            context.EnsureCurrent();
            if (!CanExport) throw new InvalidOperationException("编辑器当前不可导出，请稍后重试。");
            context.ExportPrefab(PsdPrefabExportDestination.GetPrefabPath(context.SuggestedPrefabDirectory, context.SuggestedName));
        }

        public string ExportPngImages(PsdImageExportOptions options, IReadOnlyList<int> scope = null)
        {
            if (!CanExport) throw new InvalidOperationException("当前不能导出图片，请等待导入或已有任务结束。");
            if (options == null || !options.UsePng) throw new InvalidOperationException("仅导出图片需要选择 PNG 散图模式。");
            var current = CaptureImageExportCurrent(true);
            var source = new UnityPsdDocumentSource();
            var loaded = source.Load(_assetGuid);
            if (loaded.Document == null) throw new InvalidOperationException(loaded.Diagnostic);
            var plan = PsdPrefabPlanner.Build(PsdWorkbenchStructurePlanner.Project(loaded.Document, ActiveStructure), _session.CaptureVisibility(), _session.CaptureExport(),
                _session.CaptureNames(), prefabReuse: _session.CapturePrefabReuse());
            var ids = ScopeImageIds(plan, scope);
            if (ids.Count == 0) throw new InvalidOperationException("所选范围没有独立图片；文字、不导出和预制体引用内容均不生成散图。");
            string summary = RunImageExport(cancel =>
            {
                using var images = PsdImageExportSession.Prepare(plan, source.Resolve, options.Snapshot(), ids, current, cancel);
                images.Complete();
                return images.Summary;
            });
            _status.text = "PNG 散图导出完成。\n" + summary;
            return summary;
        }

        public PsdPrefabExportResult ExportPrefabTo(string assetPath, PsdImageExportOptions imageOptions)
        {
            if (!CanExport) throw new InvalidOperationException("当前不能导出，请等待导入或已有任务结束。");
            var current = CaptureImageExportCurrent(true);
            var source = new UnityPsdDocumentSource();
            var loaded = source.Load(_assetGuid);
            if (loaded.Document == null) throw new InvalidOperationException(loaded.Diagnostic);
            var plan = PsdPrefabPlanner.Build(PsdWorkbenchStructurePlanner.Project(loaded.Document, ActiveStructure), _session.CaptureVisibility(), _session.CaptureExport(),
                _session.CaptureNames(), prefabReuse: _session.CapturePrefabReuse());
            var result = RunImageExport(cancel => PsdPrefabExporter.Export(plan, assetPath, source.Resolve,
                imageOptions, current, cancel));
            _status.text = $"已导出 {result.AssetPath} · {result.ImageCount} 个 Image。\n" + result.Diagnostic;
            return result;
        }

        private IReadOnlyList<int> ScopeImageIds(PsdPrefabPlan plan, IReadOnlyList<int> roots)
        {
            var imageIds = PsdTextPrefabExport.GetImageLayerIds(plan);
            if (roots == null || roots.Count == 0 || (_tree != null && roots.Contains(_tree.DocumentRootId))) return imageIds;
            var selected = new HashSet<int>(roots);
            bool Included(int id)
            {
                for (var node = _session.Document.Find(id); node != null;
                    node = node.ParentId.HasValue ? _session.Document.Find(node.ParentId.Value) : null)
                    if (selected.Contains(node.Id)) return true;
                return false;
            }
            return imageIds.Where(Included).ToArray();
        }

        private Func<bool> CaptureImageExportCurrent(bool trackSettings)
        {
            var session = _session;
            var document = session.Document;
            long version = session.ContextVersion;
            long windowVersion = _exportContextVersion;
            string guid = _assetGuid;
            string path = AssetDatabase.GUIDToAssetPath(guid);
            string dependency = string.IsNullOrEmpty(path) ? "" : AssetDatabase.GetAssetDependencyHash(path).ToString();
            var settings = trackSettings ? PsdImageExportSettings.instance.Capture(guid) : null;
            return () =>
            {
                if (this == null || _session != session || session.Document != document || session.ContextVersion != version ||
                    _exportContextVersion != windowVersion || _assetGuid != guid || _refreshQueued ||
                    StructureProblem != null || !HasCurrentStructureFile() ||
                    EditorApplication.isCompiling || AssetDatabase.GUIDToAssetPath(guid) != path ||
                    (!string.IsNullOrEmpty(path) && AssetDatabase.GetAssetDependencyHash(path).ToString() != dependency)) return false;
                try { return settings == null || SameImageSettings(settings, PsdImageExportSettings.instance.Capture(guid)); }
                catch (Exception) { return false; }
            };
        }

        private static bool SameImageSettings(PsdImageExportOptions a, PsdImageExportOptions b)
            => a.UsePng == b.UsePng && a.ImageRoot == b.ImageRoot && a.CommonRoot == b.CommonRoot &&
               a.DocumentFolder == b.DocumentFolder && a.Deduplicate == b.Deduplicate &&
               a.PromoteManagedResources == b.PromoteManagedResources && a.AutoNineSlice == b.AutoNineSlice &&
               a.SimilarityThreshold == b.SimilarityThreshold && a.SimilarityFingerprintSize == b.SimilarityFingerprintSize &&
               a.AllowUnverifiedEffects == b.AllowUnverifiedEffects && a.NodeSettings.Equals(b.NodeSettings) &&
               a.ReadOnlyCommonRoots.SequenceEqual(b.ReadOnlyCommonRoots);

        private T RunImageExport<T>(Func<Func<string, float, bool>, T> run)
        {
            if (_imageExportActive) throw new InvalidOperationException("图片导出正在进行，请勿重复提交。");
            _imageExportActive = true;
            try
            {
                return run((message, progress) => EditorUtility.DisplayCancelableProgressBar(
                    "PSD 本地图片导出", message, Mathf.Clamp01(progress)));
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                _imageExportActive = false;
                UpdateExportAvailability();
            }
        }

        private void ShowImageRecoveryMenu()
        {
            var pending = PsdImageRecovery.ListPending();
            if (pending.Count == 0) { _status.text = "没有需要恢复的图片导出事务。"; return; }
            var menu = new GenericMenu();
            foreach (var item in pending)
            {
                var captured = item;
                menu.AddItem(new GUIContent(captured.Id, captured.Diagnostic), false, () =>
                {
                    string description = captured.Diagnostic + "\n\n" + string.Join("\n", captured.AssetPaths) +
                        "\n\n仅回滚仍符合工具所有权和签名的产物；外部修改会保留并报告。";
                    if (!EditorUtility.DisplayDialog("安全回滚图片导出", description, "检查并回滚", "取消")) return;
                    PsdImageRecovery.TryRollback(captured.Id, out string diagnostic);
                    _status.text = diagnostic;
                });
            }
            menu.ShowAsContext();
        }
    }
}
