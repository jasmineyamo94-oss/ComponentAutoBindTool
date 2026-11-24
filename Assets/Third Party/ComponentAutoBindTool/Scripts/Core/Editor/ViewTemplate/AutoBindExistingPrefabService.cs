using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using ComponentAutoBindTool.Core;
using ComponentAutoBindTool.ViewCore;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ComponentAutoBindTool.Editor
{
    [Serializable]
    public sealed class AutoBindPrefabNodeRename
    {
        public int[] ChildIndices;
        public string Name;
    }

    public enum AutoBindExistingPrefabMode { Auto, OnlyAttach }

    [Serializable]
    public sealed class AutoBindExistingPrefabRequest
    {
        public string BaseName;
        public string Namespace;
        public string ScriptRoot;
        public string PrefabPath;
        public bool UseArgs = true;
        public AutoBindExistingPrefabMode Mode = AutoBindExistingPrefabMode.Auto;
        public List<AutoBindPrefabNodeRename> Renames = new();
    }

    // 公开状态使用固定英文标识，消息独立提供中文说明，调用方无需解析消息。
    public static class AutoBindExistingPrefabService
    {
        public static string Phase => AutoBindExistingPrefabTask.instance.CurrentPhase.ToString();
        public static string Message => AutoBindExistingPrefabTask.instance.Message;
        public static bool IsBusy => AutoBindExistingPrefabTask.instance.IsBusy;
        public static bool HasPending => AutoBindExistingPrefabTask.instance.HasPending;
        public static string Root => AutoBindExistingPrefabTask.instance.Definition?.PrefabPath ?? "";
        public static string Status => Phase;
        public static void Start(AutoBindExistingPrefabRequest request) => Begin(request);
        public static void ValidatePreparation(AutoBindExistingPrefabRequest request) => AutoBindExistingPrefabTask.ValidatePreparation(request);
        public static void Validate(AutoBindExistingPrefabRequest request) => AutoBindExistingPrefabTask.ValidateRequest(request);
        public static void Begin(AutoBindExistingPrefabRequest request) => AutoBindExistingPrefabTask.instance.Begin(request);
        public static void Retry() => AutoBindExistingPrefabTask.instance.Retry();
        public static void Cancel() => AutoBindExistingPrefabTask.instance.Cancel();
    }

    internal enum AutoBindExistingPrefabPhase { None, HostCompilation, FinalCompilation, Completed, Failed, Cancelled }

    // 只持久化纯数据；每轮重新加载同一原始 Prefab，不保留预览对象或污染场景。
    [FilePath("Library/ComponentAutoBindTool/ExistingPrefabTask.asset", FilePathAttribute.Location.ProjectFolder)]
    internal sealed class AutoBindExistingPrefabTask : ScriptableSingleton<AutoBindExistingPrefabTask>
    {
        [Serializable]
        private sealed class OwnedFile
        {
            public string Path;
            public string Hash;
            public string MetaHash;
        }

        [SerializeField] private AutoBindExistingPrefabPhase _phase;
        [SerializeField] private AutoBindExistingPrefabPhase _resumePhase;
        [SerializeField] private string _message;
        [SerializeField] private AutoBindViewTemplateDefinition _definition;
        [SerializeField] private AutoBindExistingPrefabRequest _request;
        [SerializeField] private string _prefabHash;
        [SerializeField] private string _metaHash;
        [SerializeField] private string _guid;
        [SerializeField] private string _backupDirectory;
        [SerializeField] private List<OwnedFile> _files = new();
        [SerializeField] private List<string> _errors = new();
        [SerializeField] private bool _reloaded;
        [SerializeField] private bool _compilationFinished;
        [SerializeField] private string _assemblyVersionBeforeCompilation;
        private bool _executing;

        internal AutoBindExistingPrefabPhase CurrentPhase => _phase;
        internal bool IsBusy => _phase == AutoBindExistingPrefabPhase.HostCompilation || _phase == AutoBindExistingPrefabPhase.FinalCompilation;
        internal bool HasPending => IsBusy || _phase == AutoBindExistingPrefabPhase.Failed;
        internal string Message => _message ?? "尚未开始已有 Prefab 接入。";
        internal AutoBindViewTemplateDefinition Definition => _definition;

        private static void CheckEnvironment(bool allowCompilationErrors)
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode) throw new InvalidOperationException("请退出 Play Mode 后接入 Prefab。");
            if (EditorApplication.isCompiling || EditorApplication.isUpdating) throw new InvalidOperationException("Unity 正在编译或导入，请稍候。");
            if (PrefabStageUtility.GetCurrentPrefabStage() != null) throw new InvalidOperationException("请关闭 Prefab 编辑模式后接入。");
            if (AutoBindViewTemplateCreation.instance.HasPending || AutoBindViewTemplateDeletion.instance.IsBusy)
                throw new InvalidOperationException("原 UI 模板创建、清除或删除任务尚未结束，请先处理原任务。");
            if (!allowCompilationErrors && EditorUtility.scriptCompilationFailed) throw new InvalidOperationException("项目存在编译错误，请修复后再接入。");
        }

        private static AutoBindViewTemplateDefinition DefinitionFor(AutoBindExistingPrefabRequest request)
        {
            if (request == null) throw new ArgumentException("接入请求不能为空。");
            if (!Enum.IsDefined(typeof(AutoBindExistingPrefabMode), request.Mode))
                throw new ArgumentException("未知的已有 Prefab 接入模式。");
            if (string.IsNullOrWhiteSpace(request.PrefabPath)) throw new ArgumentException("Prefab 路径不能为空。");
            string input = request.PrefabPath.Trim().Replace('\\', '/');
            string folder = AutoBindViewTemplateDefinition.NormalizeFolder(Path.GetDirectoryName(input));
            var definition = AutoBindViewTemplateDefinition.Create(request.BaseName, folder, request.ScriptRoot, request.Namespace, request.UseArgs);
            string path = folder + "/" + Path.GetFileName(input);
            if (!string.Equals(path, definition.PrefabPath, StringComparison.Ordinal))
                throw new ArgumentException("已有 Prefab 必须命名为 " + definition.ViewName + ".prefab。");
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("Prefab 不能是链接或重解析文件。");
            return definition;
        }

        internal static void ValidateRequest(AutoBindExistingPrefabRequest request)
        {
            try { ValidateCore(request); }
            catch (ArgumentException error) { throw new ArgumentException("已有 Prefab 接入校验失败：" + error.Message, error); }
            catch (IOException error) { throw new IOException("已有 Prefab 接入校验失败：" + error.Message, error); }
            catch (Exception error) { throw new InvalidOperationException("已有 Prefab 接入校验失败：" + error.Message, error); }
        }
        // 允许目标 Prefab 尚未导出；复用正式接入前置条件，但不创建任何资源或任务。
        internal static void ValidatePreparation(AutoBindExistingPrefabRequest request)
        {
            if (instance.HasPending) throw new InvalidOperationException("已有 Prefab 接入任务尚未结束，请先完成或取消。");
            CheckEnvironment(false);
            var definition = DefinitionFor(request);
            definition.ValidateExistingPrefabScripts();
            AutoBindViewTemplateCreation.ReadConfiguration();
        }



        private static void ValidateCore(AutoBindExistingPrefabRequest request)
        {
            ValidatePreparation(request);
            var definition = DefinitionFor(request);
            if (!File.Exists(definition.PrefabPath) || !File.Exists(definition.PrefabPath + ".meta") ||
                string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(definition.PrefabPath)))
                throw new ArgumentException("请先成功导出并导入目标 Prefab，再开始接入。");
            AssertPrefabClean(definition.PrefabPath);
            GameObject root = PrefabUtility.LoadPrefabContents(definition.PrefabPath);
            try
            {
                if (PrefabUtility.GetPrefabAssetType(AssetDatabase.LoadAssetAtPath<GameObject>(definition.PrefabPath)) != PrefabAssetType.Regular)
                    throw new ArgumentException("仅支持普通独立 Prefab，不支持模型或 Variant。");
                if (!(root.transform is RectTransform)) throw new ArgumentException("UI Prefab 根节点必须使用 RectTransform。");
                if (request.Mode == AutoBindExistingPrefabMode.OnlyAttach)
                {
                    // 只检查根宿主冲突；不遍历节点命名，不匹配前缀所指向的组件。
                    if (GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(root) > 0 ||
                        root.GetComponent<ViewBase>() != null || root.GetComponent<WidgetViewBase>() != null ||
                        root.GetComponent<Core.ComponentAutoBindTool>() != null)
                        throw new ArgumentException("Prefab 根节点存在缺失脚本、框架宿主或 AutoBind，不会覆盖已有接入。");
                    if (root.GetComponent<Canvas>() == null || root.GetComponent<UnityEngine.UI.GraphicRaycaster>() == null)
                        throw new ArgumentException("仅挂载模式要求视觉根节点已有 Canvas 和 GraphicRaycaster；不会自动补充视觉组件。");
                    return;
                }
                foreach (var child in root.GetComponentsInChildren<Transform>(true))
                {
                    if (GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(child.gameObject) > 0)
                        throw new ArgumentException("Prefab 存在缺失脚本，请先修复：" + child.name);
                    if (child.GetComponent<ViewBase>() != null || child.GetComponent<WidgetViewBase>() != null || child.GetComponent<Core.ComponentAutoBindTool>() != null)
                        throw new ArgumentException("Prefab 已存在框架宿主或 AutoBind，不会覆盖已有接入：" + child.name);
                }
                ApplyRenames(root, request.Renames);
                // 在隔离预览副本上使用正式扫描器，提前报告未知前缀、缺组件及重复字段。
                var tool = root.AddComponent<Core.ComponentAutoBindTool>();
                var map = AutoBindEditorAssetLocator.LoadSingletonAsset<AutoBindKeyMapSetting>();
                var scan = AutoBindHierarchyScanner.CollectBindings(tool, map);
                if (scan.HasErrors) throw new ArgumentException("绑定预览未通过：\n" + string.Join("\n", scan.Errors));
                AutoBindViewTemplateDefinition.ValidateBindingTypes(definition.ViewPath, scan.BindDatas.Select(binding => binding.BindCom.GetType()));
                var fields = new HashSet<string>(StringComparer.Ordinal);
                foreach (var binding in scan.BindDatas)
                {
                    string field = AutoBindFieldNameUtility.BuildFieldName(binding.Name);
                    if (!AutoBindFieldNameUtility.IsValidIdentifier(field) || !fields.Add(field))
                        throw new ArgumentException("绑定字段非法或重复：" + binding.Name + " → " + field);
                }
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
        }

        internal static void ApplyRenames(GameObject root, List<AutoBindPrefabNodeRename> renames)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rename in renames ?? new List<AutoBindPrefabNodeRename>())
            {
                if (rename == null || rename.ChildIndices == null || rename.ChildIndices.Length == 0)
                    throw new ArgumentException("重命名必须指定相对根节点的非空子索引，不能重命名根节点。");
                string key = string.Join("/", rename.ChildIndices);
                if (!seen.Add(key)) throw new ArgumentException("同一节点重复指定重命名：" + key);
                if (string.IsNullOrWhiteSpace(rename.Name) || rename.Name != rename.Name.Trim() || rename.Name.IndexOfAny(new[] { '/', '\\', '\n', '\r' }) >= 0)
                    throw new ArgumentException("绑定节点名称不能为空、包含路径或首尾空格：" + key);
                Transform child = root.transform;
                foreach (int index in rename.ChildIndices)
                {
                    if (index < 0 || index >= child.childCount) throw new ArgumentException("绑定子索引已失效：" + key);
                    child = child.GetChild(index);
                }
                child.name = rename.Name;
            }
        }

        internal void Begin(AutoBindExistingPrefabRequest request)
        {
            ValidateRequest(request);
            _request = JsonUtility.FromJson<AutoBindExistingPrefabRequest>(JsonUtility.ToJson(request));
            _definition = DefinitionFor(_request);
            _files.Clear();
            _resumePhase = AutoBindExistingPrefabPhase.None;
            _prefabHash = Hash(_definition.PrefabPath);
            _metaHash = Hash(_definition.PrefabPath + ".meta");
            _guid = AssetDatabase.AssetPathToGUID(_definition.PrefabPath);
            _backupDirectory = "Library/ComponentAutoBindTool/ExistingPrefabBackups/" + Guid.NewGuid().ToString("N");
            Run(() =>
            {
                Directory.CreateDirectory(_backupDirectory);
                File.Copy(_definition.PrefabPath, _backupDirectory + "/Original.prefab");
                File.Copy(_definition.PrefabPath + ".meta", _backupDirectory + "/Original.prefab.meta");
                if (Hash(_backupDirectory + "/Original.prefab") != _prefabHash || Hash(_backupDirectory + "/Original.prefab.meta") != _metaHash)
                    throw new IOException("原 Prefab 备份校验失败，请取消后重新接入。");
                AssertOriginalUnchanged();
                PrepareCompilation(AutoBindExistingPrefabPhase.HostCompilation, _request.Mode == AutoBindExistingPrefabMode.OnlyAttach
                    ? "等待完整窗口脚本及待绑定占位编译；编译后仅挂载脚本……"
                    : "第 1/2 轮：等待 View 骨架、Routes 与可选 Args 编译……");
                WriteBatch(() =>
                {
                    foreach (var entry in InitialSources()) Write(entry.Key, entry.Value);
                });
                CompilationPipeline.RequestScriptCompilation();
            });
        }

        internal void CompilationStarted()
        {
            if (!IsBusy) return;
            _errors.Clear();
            _compilationFinished = false;
            Persist();
        }

        internal void AssemblyFinished(CompilerMessage[] messages)
        {
            if (!IsBusy) return;
            foreach (var message in messages)
                if (message.type == CompilerMessageType.Error) _errors.Add(message.file + ":" + message.line + " " + message.message);
            Persist();
        }

        internal void CompilationFinished()
        {
            if (!IsBusy) return;
            _compilationFinished = true;
            if (_errors.Count > 0) Fail("编译失败；修复项目错误后点击重试：\n" + string.Join("\n", _errors.Take(8)));
            Persist();
        }

        internal void Reloaded()
        {
            if (!IsBusy) return;
            _reloaded = true;
            Persist();
        }

        internal void Tick()
        {
            if (!IsBusy || _executing || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            if (_compilationFinished && _errors.Count > 0) { Fail("编译失败：\n" + string.Join("\n", _errors.Take(8))); return; }
            if (!_reloaded && !_compilationFinished) return;
            Run(() =>
            {
                CheckEnvironment(false);
                AssertUnchanged();
                // 部分程序集热刷新不会重跑本程序集初始化；编译完成后以真实新类型为准，不只等重载通知。
                if (!PhaseTypesReady(_phase, _assemblyVersionBeforeCompilation)) return;
                if (_request.Mode == AutoBindExistingPrefabMode.OnlyAttach) CompletePrefab();
                else if (_phase == AutoBindExistingPrefabPhase.HostCompilation) GenerateFinalScripts();
                else CompletePrefab();
            });
        }

        private Type HostType()
        {
            var script = AssetDatabase.LoadAssetAtPath<MonoScript>(_definition.ViewPath);
            Type type = script != null ? script.GetClass() : null;
            if (type == null || type.FullName != _definition.FullViewName || !typeof(ViewBase).IsAssignableFrom(type))
                throw new InvalidOperationException("无法加载新 View 类型，请等待成功编译后重试：" + _definition.FullViewName);
            return type;
        }

        private bool PhaseTypesReady(AutoBindExistingPrefabPhase phase, string previousVersion)
        {
            Type host;
            try { host = HostType(); }
            catch (InvalidOperationException) { return false; }
            Type presenter = null;
            Type args = null;
            if (phase == AutoBindExistingPrefabPhase.FinalCompilation || _request.Mode == AutoBindExistingPrefabMode.OnlyAttach)
            {
                presenter = AssetDatabase.LoadAssetAtPath<MonoScript>(_definition.PresenterPath)?.GetClass();
                string expected = string.IsNullOrEmpty(_definition.Namespace) ? _definition.PresenterName : _definition.Namespace + "." + _definition.PresenterName;
                if (presenter?.FullName != expected) return false;
                args = _definition.UseArgs ? AssetDatabase.LoadAssetAtPath<MonoScript>(_definition.ArgsPath)?.GetClass() : typeof(EmptyViewArgs);
            }
            return IsCompiledPhaseReady(host, presenter, args,
                _request.Mode == AutoBindExistingPrefabMode.OnlyAttach ? AutoBindExistingPrefabPhase.FinalCompilation : phase,
                _request.Mode == AutoBindExistingPrefabMode.OnlyAttach ? null : previousVersion);
        }

        internal static bool IsCompiledPhaseReady(Type host, Type presenter, Type args, AutoBindExistingPrefabPhase phase, string previousVersion)
        {
            if (host == null || host.IsAbstract || !typeof(ViewBase).IsAssignableFrom(host)) return false;
            // 骨架的确定性重编译可能保持 MVID 不变，第一轮只要求成功编译后实际宿主可用。
            if (phase == AutoBindExistingPrefabPhase.HostCompilation) return true;
            if (phase != AutoBindExistingPrefabPhase.FinalCompilation) return false;
            // 第二轮必须拒绝第一轮旧模块，防止只加载了骨架便提前保存 Prefab。
            if (!string.IsNullOrEmpty(previousVersion) && host.Assembly.ManifestModule.ModuleVersionId.ToString() == previousVersion) return false;
            Type view = host.GetNestedType("UIView");
            if (view == null || !typeof(IUiViewComponent).IsAssignableFrom(view) || args == null ||
                presenter == null || presenter.IsAbstract || presenter.Assembly != host.Assembly) return false;
            Type basis = presenter.BaseType;
            if (basis == null || !basis.IsGenericType || basis.GetGenericTypeDefinition() != typeof(WindowPresenterBase<,>) ||
                !basis.GetGenericArguments().SequenceEqual(new[] { view, args })) return false;
            Type builder = typeof(ViewBase).GetMethod("ConfigureWindow").GetParameters()[0].ParameterType;
            var configure = host.GetMethod("ConfigureWindow", new[] { builder });
            var ensure = host.GetMethod("EnsureAutoBind", new[] { typeof(GameObject) });
            var cache = host.GetField("_view", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            return configure?.DeclaringType == host && ensure?.DeclaringType == host && cache?.FieldType == view;
        }

        private ViewBase Assemble(GameObject root)
        {
            if (_request.Mode != AutoBindExistingPrefabMode.OnlyAttach) ApplyRenames(root, _request.Renames);
            if (root.GetComponent<ViewBase>() != null || root.GetComponent<Core.ComponentAutoBindTool>() != null)
                throw new InvalidOperationException("原 Prefab 意外存在框架组件，已停止接入。");
            // RequireComponent 复用已有 Canvas 和 Raycaster，不改动其视觉设置。
            var host = (ViewBase)root.AddComponent(HostType());
            root.GetComponent<Core.ComponentAutoBindTool>().m_targetScript = host;
            return host;
        }

        private void GenerateBinding(ViewBase host)
        {
            EnsureAvailable(_definition.BindingPath);
            var settings = Object.Instantiate(AutoBindViewTemplateCreation.ReadConfiguration());
            try
            {
                var data = new SerializedObject(settings);
                data.FindProperty("_useGlobalDefaultSavePath").boolValue = true;
                data.ApplyModifiedPropertiesWithoutUndo();
                var map = AutoBindEditorAssetLocator.LoadSingletonAsset<AutoBindKeyMapSetting>();
                var report = AutoBindBuildPipeline.GenerateCode(host.GetComponent<Core.ComponentAutoBindTool>(), settings, map);
                if (!report.Succeeded) throw new InvalidOperationException(report.ValidationResult.BuildReport());
                Remember(_definition.BindingPath);
            }
            finally { Object.DestroyImmediate(settings); }
        }

        private void GenerateFinalScripts()
        {
            string previousVersion = HostType().Assembly.ManifestModule.ModuleVersionId.ToString();
            GameObject root = PrefabUtility.LoadPrefabContents(_definition.PrefabPath);
            try
            {
                ViewBase host = Assemble(root);
                WriteBatch(() =>
                {
                    AssertUnchanged();
                    GenerateBinding(host);
                    Write(_definition.ViewPath, _definition.ViewSource(true));
                    Write(_definition.PresenterPath, _definition.PresenterSource());
                });
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
            PrepareCompilation(AutoBindExistingPrefabPhase.FinalCompilation, "第 2/2 轮：等待正式绑定代码与 Presenter 编译……", previousVersion);
            CompilationPipeline.RequestScriptCompilation();
        }

        private void CompletePrefab()
        {
            GameObject root = PrefabUtility.LoadPrefabContents(_definition.PrefabPath);
            try
            {
                ViewBase host = Assemble(root);
                if (_request.Mode != AutoBindExistingPrefabMode.OnlyAttach)
                {
                    // 自动模式维持原先正式生成及运行期绑定验证。
                    GenerateBinding(host);
                    ((IAutoBindHost)host).EnsureAutoBind(root);
                    if (!((IAutoBindHost)host).IsAutoBound) throw new InvalidOperationException("最终 View 的 EnsureAutoBind 验证失败。");
                }
                else if (((IAutoBindHost)host).IsAutoBound)
                    throw new InvalidOperationException("仅挂载模式必须保持待绑定状态。");
                AssertUnchanged();
                string committedHash = null;
                try
                {
                    GameObject saved;
                    bool success;
                    try { saved = PrefabUtility.SaveAsPrefabAsset(root, _definition.PrefabPath, out success); }
                    finally { if (File.Exists(_definition.PrefabPath)) committedHash = Hash(_definition.PrefabPath); }
                    if (!success || saved == null) throw new IOException("最终 Prefab 保存失败。");
                    if (Hash(_definition.PrefabPath + ".meta") != _metaHash || AssetDatabase.AssetPathToGUID(_definition.PrefabPath) != _guid)
                        throw new IOException("Prefab 元数据或 GUID 意外改变，已停止完成任务。");
                }
                catch
                {
                    // 仅回滚本次保存写出的字节；绝不删除原 Prefab，也不覆盖未知的外部修改。
                    if (committedHash != null && File.Exists(_definition.PrefabPath) && Hash(_definition.PrefabPath) == committedHash)
                    {
                        File.Copy(_backupDirectory + "/Original.prefab", _definition.PrefabPath, true);
                        AssetDatabase.ImportAsset(_definition.PrefabPath);
                    }
                    throw;
                }
            }
            finally { PrefabUtility.UnloadPrefabContents(root); }
            _phase = AutoBindExistingPrefabPhase.Completed;
            _message = _request.Mode == AutoBindExistingPrefabMode.OnlyAttach
                ? "脚本挂载完成，待手动绑定：已保留原视觉层级和 GUID；请补齐真实组件，再在 AutoBind Inspector 重扫校验并生成正式代码。"
                : "接入完成：已保留原 Prefab GUID、视觉层级和资源，只生成完整窗口脚本与正式绑定；未创建场景实例或资源注册。";
            Persist();
        }

        internal void Retry()
        {
            if (_phase != AutoBindExistingPrefabPhase.Failed) return;
            CheckEnvironment(true);
            Run(() =>
            {
                AssertUnchanged();
                if (_resumePhase != AutoBindExistingPrefabPhase.HostCompilation && _resumePhase != AutoBindExistingPrefabPhase.FinalCompilation)
                    throw new InvalidOperationException("初始化尚未完成，请取消后重新提交。");
                bool restoredInitial = _resumePhase == AutoBindExistingPrefabPhase.HostCompilation;
                if (restoredInitial) RestoreInitialScripts();
                string priorVersion = _assemblyVersionBeforeCompilation;
                bool ready = !restoredInitial && PhaseTypesReady(_resumePhase, priorVersion);
                PrepareCompilation(_resumePhase, "正在重试已有 Prefab 接入……");
                if (!restoredInitial && !EditorUtility.scriptCompilationFailed && ready)
                {
                    _assemblyVersionBeforeCompilation = priorVersion;
                    _reloaded = true;
                }
                else CompilationPipeline.RequestScriptCompilation(RequestScriptCompilationOptions.CleanBuildCache);
                Persist();
            });
        }

        internal void Cancel()
        {
            if (!HasPending) return;
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("请等待编译和导入完成，并退出 Play Mode 后取消。");
            try
            {
                foreach (var file in _files) CheckFile(file);
            }
            catch (IOException error)
            {
                // 自有脚本相互引用，任一文件被改动就保护整组，避免保留的 View 引用被局部删除。
                _phase = AutoBindExistingPrefabPhase.Cancelled;
                _message = "已取消；原 Prefab 和视觉资源保留。脚本组存在用户修改，整组保留，请手动处理：\n" + error.Message;
                Persist();
                return;
            }
            Run(() =>
            {
                WriteBatch(() =>
                {
                    foreach (var file in _files.AsEnumerable().Reverse())
                    {
                        CheckFile(file);
                        // 所有登记项都是本任务创建的新脚本，原 Prefab 和视觉资源从不登记为可删除项。
                        if (!AssetDatabase.DeleteAsset(file.Path))
                        {
                            File.Delete(file.Path);
                            if (File.Exists(file.Path + ".meta")) File.Delete(file.Path + ".meta");
                        }
                    }
                });
                _phase = AutoBindExistingPrefabPhase.Cancelled;
                _message = "已取消；原 Prefab 和全部视觉资源保留。本任务未修改的脚本组已清理。";
                _files.Clear();
                Persist();
            });
        }

        internal void RestoreInitialScripts()
        {
            // 第一轮可能已写入完整 View 却尚未成功写出 Presenter，必须整体恢复可独立编译的骨架。
            foreach (var file in _files) CheckFile(file);
            WriteBatch(() =>
            {
                foreach (var entry in InitialSources()) Write(entry.Key, entry.Value);
            });
        }

        private IEnumerable<KeyValuePair<string, string>> InitialSources() => BuildInitialSources(_definition, _request.Mode);

        // 初始批次是纯文本计划；真实任务和测试共用，避免测试伪造单例的嵌套序列化状态。
        internal static IEnumerable<KeyValuePair<string, string>> BuildInitialSources(
            AutoBindViewTemplateDefinition definition, AutoBindExistingPrefabMode mode)
        {
            bool onlyAttach = mode == AutoBindExistingPrefabMode.OnlyAttach;
            yield return new KeyValuePair<string, string>(definition.ViewPath, definition.ViewSource(onlyAttach, onlyAttach));
            if (onlyAttach)
            {
                yield return new KeyValuePair<string, string>(definition.PresenterPath, definition.PresenterSource());
                yield return new KeyValuePair<string, string>(definition.BindingPath,
                    AutoBindCodeGenerator.BuildPendingCode(definition.Namespace, definition.ViewName));
            }
            yield return new KeyValuePair<string, string>(definition.RoutesPath, definition.RoutesSource());
            if (definition.UseArgs) yield return new KeyValuePair<string, string>(definition.ArgsPath, definition.ArgsSource());
        }

        private void PrepareCompilation(AutoBindExistingPrefabPhase phase, string message, string loadedVersion = null)
        {
            _phase = phase;
            _resumePhase = phase;
            _message = message;
            _reloaded = false;
            _compilationFinished = false;
            if (!string.IsNullOrEmpty(loadedVersion)) _assemblyVersionBeforeCompilation = loadedVersion;
            else
            {
                try { _assemblyVersionBeforeCompilation = HostType().Assembly.ManifestModule.ModuleVersionId.ToString(); }
                catch (InvalidOperationException) { _assemblyVersionBeforeCompilation = null; }
            }
            _errors.Clear();
            Persist();
        }

        private static void AssertPrefabClean(string path)
        {
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (prefab == null) throw new ArgumentException("无法加载目标 Prefab：" + path);
            if (prefab.GetComponentsInChildren<Transform>(true).Any(child => EditorUtility.IsDirty(child.gameObject) ||
                child.GetComponents<Component>().Any(component => component != null && EditorUtility.IsDirty(component))))
                throw new InvalidOperationException("目标 Prefab 存在未保存修改，请先保存或撤销。");
        }

        private void AssertOriginalUnchanged()
        {
            if (!File.Exists(_definition.PrefabPath) || !File.Exists(_definition.PrefabPath + ".meta") ||
                Hash(_definition.PrefabPath) != _prefabHash || Hash(_definition.PrefabPath + ".meta") != _metaHash ||
                AssetDatabase.AssetPathToGUID(_definition.PrefabPath) != _guid)
                throw new IOException("原 Prefab 或元数据已被外部修改或移走，子索引已不可信；不会覆盖，请取消后重新预览。");
            AssertPrefabClean(_definition.PrefabPath);
        }

        private void AssertUnchanged()
        {
            AssertOriginalUnchanged();
            foreach (var file in _files) CheckFile(file);
            foreach (string path in _definition.OutputPaths.Where(path => path != _definition.PrefabPath)) EnsureAvailable(path);
        }

        internal static string Hash(string path)
        {
            using var sha = SHA256.Create();
            return Convert.ToBase64String(sha.ComputeHash(File.ReadAllBytes(path)));
        }

        private static void CheckFile(OwnedFile file)
        {
            if (!File.Exists(file.Path) || Hash(file.Path) != file.Hash ||
                (string.IsNullOrEmpty(file.MetaHash) ? File.Exists(file.Path + ".meta") : !File.Exists(file.Path + ".meta") || Hash(file.Path + ".meta") != file.MetaHash))
                throw new IOException("本任务脚本或元数据已被修改，不会覆盖或删除：" + file.Path);
        }

        private void EnsureAvailable(string path)
        {
            var owned = _files.Find(file => file.Path == path);
            if (owned != null) { CheckFile(owned); return; }
            if (File.Exists(path) || Directory.Exists(path) || File.Exists(path + ".meta"))
                throw new IOException("脚本路径已被外部占用，不会覆盖：" + path);
        }

        private void Remember(string path)
        {
            var file = _files.Find(item => item.Path == path);
            if (file == null) { file = new OwnedFile { Path = path }; _files.Add(file); }
            file.Hash = Hash(path);
            if (string.IsNullOrEmpty(file.MetaHash) && File.Exists(path + ".meta")) file.MetaHash = Hash(path + ".meta");
            Persist();
        }

        private void Write(string path, string source)
        {
            EnsureAvailable(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, source, new UTF8Encoding(false));
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
                Remember(path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
            AssetDatabase.ImportAsset(path);
        }

        private void WriteBatch(Action action)
        {
            AssetDatabase.DisallowAutoRefresh();
            AssetDatabase.StartAssetEditing();
            try { action(); }
            finally
            {
                try
                {
                    AssetDatabase.StopAssetEditing();
                    foreach (var file in _files)
                        if (string.IsNullOrEmpty(file.MetaHash) && File.Exists(file.Path + ".meta")) file.MetaHash = Hash(file.Path + ".meta");
                    Persist();
                }
                finally { AssetDatabase.AllowAutoRefresh(); }
            }
        }

        private void Run(Action action)
        {
            _executing = true;
            try { action(); }
            catch (Exception error) { Fail(error.Message); }
            finally { _executing = false; Persist(); }
        }

        private void Fail(string message) { _phase = AutoBindExistingPrefabPhase.Failed; _message = message; Persist(); }
        private void Persist() => Save(true);
    }

    [InitializeOnLoad]
    internal static class AutoBindExistingPrefabRunner
    {
        static AutoBindExistingPrefabRunner()
        {
            EditorApplication.update += () => AutoBindExistingPrefabTask.instance.Tick();
            if (AutoBindExistingPrefabTask.instance.IsBusy) EditorApplication.delayCall += AutoBindExistingPrefabTask.instance.Reloaded;
            CompilationPipeline.compilationStarted += _ => AutoBindExistingPrefabTask.instance.CompilationStarted();
            CompilationPipeline.assemblyCompilationFinished += (_, messages) => AutoBindExistingPrefabTask.instance.AssemblyFinished(messages);
            CompilationPipeline.compilationFinished += _ => AutoBindExistingPrefabTask.instance.CompilationFinished();
        }
    }
}
