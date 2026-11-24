using System;
using System.IO;
using System.Linq;
using ComponentAutoBindTool.Editor;
using ComponentAutoBindTool.ViewCore;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;
using VContainer;
using Object = UnityEngine.Object;

namespace ComponentAutoBindTool.Tests
{
    // 可在当前 Editor 主动启动；只使用临时目录和预览场景，不退出 Editor、不保存用户场景。
    [InitializeOnLoad]
    public static class AutoBindExistingPrefabVerification
    {
        public const string SessionKey = "AutoBind.ExistingPrefabVerification.";
        static AutoBindExistingPrefabVerification()
        {
            EditorApplication.update += Tick;
            CompilationPipeline.compilationStarted += _ => ObserveCompilation();
        }

        public static void Start() => StartAtCase(0);
        public static void RunRecoveryOnly() => StartAtCase(2);

        private static void StartAtCase(int firstCase)
        {
            if (SessionState.GetBool(SessionKey + "Running", false)) throw new InvalidOperationException("接入验证已在运行。");
            if (AutoBindExistingPrefabService.HasPending || AutoBindViewTemplateCreation.instance.HasPending || AutoBindViewTemplateDeletion.instance.IsBusy)
                throw new InvalidOperationException("已有模板任务，请先结束任务再验证。");
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("请在普通空闲编辑状态启动验证。");
            SessionState.SetString(SessionKey + "Root", "Assets/AATest/ExistingPrefabVerification/" + (firstCase == 2 ? "RecoveryR" : "R") + Guid.NewGuid().ToString("N"));
            SessionState.SetString(SessionKey + "Status", "Running");
            SessionState.SetString(SessionKey + "Message", firstCase == 2 ? "等待单独验证 Presenter 写入失败后的骨架恢复与跨编译接入。" : "等待 Args、EmptyViewArgs 与 Presenter 写入失败恢复三种跨编译验证。");
            SessionState.SetInt(SessionKey + "Case", firstCase);
            SessionState.SetInt(SessionKey + "FirstCase", firstCase);
            SessionState.SetBool(SessionKey + "Started", false);
            SessionState.SetBool(SessionKey + "RecoveryRestored", false);
            SessionState.SetBool(SessionKey + "Running", true);
            SessionState.SetString(SessionKey + "Deadline", DateTime.UtcNow.AddMinutes(18).Ticks.ToString());
        }

        private static void ObserveCompilation()
        {
            if (!SessionState.GetBool(SessionKey + "Running", false) || !SessionState.GetBool(SessionKey + "Started", false)) return;
            string phase = AutoBindExistingPrefabService.Phase;
            if (phase != "HostCompilation" && phase != "FinalCompilation") return;
            try
            {
                AssertOriginalBytes();
                SessionState.SetBool(SessionKey + phase + "Observed", true);
            }
            catch (Exception error) { Fail(error); }
        }

        private static void Tick()
        {
            if (!SessionState.GetBool(SessionKey + "Running", false) || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            try
            {
                if (DateTime.UtcNow.Ticks > long.Parse(SessionState.GetString(SessionKey + "Deadline", "0")))
                    throw new TimeoutException("已有 Prefab 两轮真实编译验证超时。");
                int index = SessionState.GetInt(SessionKey + "Case", 0);
                if (!SessionState.GetBool(SessionKey + "Started", false)) { Prepare(index); return; }
                if (AutoBindExistingPrefabService.IsBusy) return;
                Require(AutoBindExistingPrefabService.Phase == "Completed", "接入未成功：" + AutoBindExistingPrefabService.Message);
                Verify(index);
                if (index < 2)
                {
                    SessionState.SetInt(SessionKey + "Case", index + 1);
                    SessionState.SetBool(SessionKey + "Started", false);
                    return;
                }
                SessionState.SetBool(SessionKey + "Running", false);
                SessionState.SetString(SessionKey + "Status", "Passed");
                SessionState.SetString(SessionKey + "Message", (SessionState.GetInt(SessionKey + "FirstCase", 0) == 2 ? "恢复单独用例通过：" : "三种用例均通过：Args/EmptyViewArgs、") + "完整 View 写出但 Presenter 缺失时恢复骨架并重试、原 Prefab 编译前 hash 不变、GUID/视觉、EnsureAutoBind、WindowEntry/Presenter、路由开关窗及缓存重开。临时产物由调用者按 Root 清理。");
                Debug.Log("AUTO_BIND_EXISTING_PREFAB_VERIFICATION_PASS: " + SessionState.GetString(SessionKey + "Root", ""));
            }
            catch (Exception error) { Fail(error); }
        }

        private static void Prepare(int index)
        {
            string rootPath = SessionState.GetString(SessionKey + "Root", "");
            string basis = "AttachCase" + index;
            string prefabFolder = rootPath + "/Prefabs";
            Directory.CreateDirectory(prefabFolder);
            string path = prefabFolder + "/" + basis + "View.prefab";
            Scene preview = EditorSceneManager.NewPreviewScene();
            try
            {
                var root = new GameObject("原始视觉根", typeof(RectTransform), typeof(Canvas), typeof(GraphicRaycaster));
                SceneManager.MoveGameObjectToScene(root, preview);
                root.GetComponent<Canvas>().renderMode = RenderMode.ScreenSpaceOverlay;
                root.GetComponent<Canvas>().sortingOrder = 23;
                var button = new GameObject("原始按钮", typeof(RectTransform), typeof(Image), typeof(Button));
                button.transform.SetParent(root.transform, false);
                ((RectTransform)button.transform).anchoredPosition = new Vector2(31, -47);
                button.GetComponent<Image>().color = new Color(0.2f, 0.4f, 0.6f, 0.8f);
                var decoration = new GameObject("原始装饰", typeof(RectTransform), typeof(Image));
                decoration.transform.SetParent(root.transform, false);
                decoration.GetComponent<Image>().color = Color.magenta;
                Require(PrefabUtility.SaveAsPrefabAsset(root, path) != null, "无法准备原始视觉 Prefab。");
            }
            finally { EditorSceneManager.ClosePreviewScene(preview); }
            SessionState.SetString(SessionKey + "PrefabPath", path);
            SessionState.SetString(SessionKey + "RootName", AssetDatabase.LoadAssetAtPath<GameObject>(path).name);
            SessionState.SetString(SessionKey + "PrefabHash", AutoBindExistingPrefabTask.Hash(path));
            SessionState.SetString(SessionKey + "MetaHash", AutoBindExistingPrefabTask.Hash(path + ".meta"));
            SessionState.SetString(SessionKey + "Guid", AssetDatabase.AssetPathToGUID(path));
            SessionState.SetBool(SessionKey + "HostCompilationObserved", false);
            SessionState.SetBool(SessionKey + "FinalCompilationObserved", false);
            SessionState.SetBool(SessionKey + "Started", true);
            var request = new AutoBindExistingPrefabRequest
            {
                BaseName = basis, Namespace = "ExistingPrefabVerification." + Path.GetFileName(rootPath),
                ScriptRoot = rootPath + "/Scripts", PrefabPath = path, UseArgs = index != 1,
                Renames = { new AutoBindPrefabNodeRename { ChildIndices = new[] { 0 }, Name = "Btn_Confirm" } }
            };
            AutoBindExistingPrefabService.Validate(request);
            AssertOriginalBytes();
            if (index == 2) SimulatePresenterWriteFailureAndRetry(request);
            else AutoBindExistingPrefabService.Begin(request);
            AssertOriginalBytes();
            Require(AutoBindExistingPrefabService.Phase == "HostCompilation", "第一轮状态未建立：" + AutoBindExistingPrefabService.Message);
        }

        private static void SimulatePresenterWriteFailureAndRetry(AutoBindExistingPrefabRequest request)
        {
            var definition = AutoBindViewTemplateDefinition.Create(request.BaseName, Path.GetDirectoryName(request.PrefabPath), request.ScriptRoot, request.Namespace, request.UseArgs);
            string backup = "Library/ComponentAutoBindTool/ExistingPrefabBackups/Recovery" + Guid.NewGuid().ToString("N");
            var job = AutoBindExistingPrefabTask.instance;
            string previousState = EditorJsonUtility.ToJson(job);
            const string statePath = "Library/ComponentAutoBindTool/ExistingPrefabTask.asset";
            byte[] previousDiskState = File.Exists(statePath) ? File.ReadAllBytes(statePath) : null;
            bool succeeded = false;
            AssetDatabase.DisallowAutoRefresh();
            try
            {
                Directory.CreateDirectory(backup);
                File.Copy(request.PrefabPath, backup + "/Original.prefab");
                File.Copy(request.PrefabPath + ".meta", backup + "/Original.prefab.meta");
                Directory.CreateDirectory(definition.ScriptDirectory);
                // 只构造完整 View 已写出而 Presenter 尚未写出的中间状态，不导入这份临时不可编译源码。
                File.WriteAllText(definition.ViewPath, definition.ViewSource(true));
                var data = new SerializedObject(job);
                data.FindProperty("_phase").enumValueIndex = (int)AutoBindExistingPrefabPhase.Failed;
                data.FindProperty("_resumePhase").enumValueIndex = (int)AutoBindExistingPrefabPhase.HostCompilation;
                data.FindProperty("_message").stringValue = "验证构造：完整 View 已写出，Presenter 写入失败，等待正式重试。";
                data.FindProperty("_reloaded").boolValue = false;
                data.FindProperty("_compilationFinished").boolValue = false;
                data.FindProperty("_assemblyVersionBeforeCompilation").stringValue = "";
                data.FindProperty("_errors").arraySize = 0;
                var recipe = data.FindProperty("_definition");
                recipe.FindPropertyRelative("BaseName").stringValue = definition.BaseName;
                recipe.FindPropertyRelative("Namespace").stringValue = definition.Namespace;
                recipe.FindPropertyRelative("ScriptDirectory").stringValue = definition.ScriptDirectory;
                recipe.FindPropertyRelative("PrefabPath").stringValue = definition.PrefabPath;
                recipe.FindPropertyRelative("WithoutArgs").boolValue = definition.WithoutArgs;
                var input = data.FindProperty("_request");
                input.FindPropertyRelative("BaseName").stringValue = request.BaseName;
                input.FindPropertyRelative("Namespace").stringValue = request.Namespace;
                input.FindPropertyRelative("ScriptRoot").stringValue = request.ScriptRoot;
                input.FindPropertyRelative("PrefabPath").stringValue = request.PrefabPath;
                input.FindPropertyRelative("UseArgs").boolValue = request.UseArgs;
                var renames = input.FindPropertyRelative("Renames");
                renames.arraySize = request.Renames.Count;
                for (int i = 0; i < request.Renames.Count; i++)
                {
                    var rename = renames.GetArrayElementAtIndex(i);
                    rename.FindPropertyRelative("Name").stringValue = request.Renames[i].Name;
                    var indices = rename.FindPropertyRelative("ChildIndices");
                    indices.arraySize = request.Renames[i].ChildIndices.Length;
                    for (int j = 0; j < indices.arraySize; j++) indices.GetArrayElementAtIndex(j).intValue = request.Renames[i].ChildIndices[j];
                }
                data.FindProperty("_prefabHash").stringValue = AutoBindExistingPrefabTask.Hash(request.PrefabPath);
                data.FindProperty("_metaHash").stringValue = AutoBindExistingPrefabTask.Hash(request.PrefabPath + ".meta");
                data.FindProperty("_guid").stringValue = AssetDatabase.AssetPathToGUID(request.PrefabPath);
                data.FindProperty("_backupDirectory").stringValue = backup;
                var files = data.FindProperty("_files");
                files.arraySize = 1;
                var file = files.GetArrayElementAtIndex(0);
                file.FindPropertyRelative("Path").stringValue = definition.ViewPath;
                file.FindPropertyRelative("Hash").stringValue = AutoBindExistingPrefabTask.Hash(definition.ViewPath);
                file.FindPropertyRelative("MetaHash").stringValue = "";
                data.ApplyModifiedPropertiesWithoutUndo();
                var check = new SerializedObject(job);
                Require(AutoBindExistingPrefabService.Phase == "Failed" && AutoBindExistingPrefabService.HasPending &&
                    check.FindProperty("_resumePhase").enumValueIndex == (int)AutoBindExistingPrefabPhase.HostCompilation, "恢复任务阶段注入失败。");
                Require(job.Definition.FullViewName == definition.FullViewName && job.Definition.ViewPath == definition.ViewPath &&
                    job.Definition.PrefabPath == definition.PrefabPath && job.Definition.UseArgs == request.UseArgs, "恢复任务 Definition 注入失败。");
                var checkedInput = check.FindProperty("_request");
                Require(checkedInput.FindPropertyRelative("BaseName").stringValue == request.BaseName &&
                    checkedInput.FindPropertyRelative("Namespace").stringValue == request.Namespace &&
                    checkedInput.FindPropertyRelative("ScriptRoot").stringValue == request.ScriptRoot &&
                    checkedInput.FindPropertyRelative("PrefabPath").stringValue == request.PrefabPath &&
                    checkedInput.FindPropertyRelative("UseArgs").boolValue == request.UseArgs, "恢复任务 Request 注入失败。");
                var checkedRename = checkedInput.FindPropertyRelative("Renames").GetArrayElementAtIndex(0);
                Require(checkedRename.FindPropertyRelative("Name").stringValue == "Btn_Confirm" &&
                    checkedRename.FindPropertyRelative("ChildIndices").GetArrayElementAtIndex(0).intValue == 0 &&
                    check.FindProperty("_files").GetArrayElementAtIndex(0).FindPropertyRelative("Hash").stringValue == AutoBindExistingPrefabTask.Hash(definition.ViewPath),
                    "恢复任务索引或自有文件哈希注入失败。");
                Require(File.Exists(definition.ViewPath) && !File.Exists(definition.PresenterPath), "未形成待恢复的 Presenter 写入失败状态。");
                AutoBindExistingPrefabService.Retry();
                Require(AutoBindExistingPrefabService.Phase == "HostCompilation", "重试未恢复第一轮编译：" + AutoBindExistingPrefabService.Message);
                Require(File.ReadAllText(definition.ViewPath) == definition.ViewSource(false), "重试未将完整 View 恢复为独立可编译骨架。");
                Require(File.ReadAllText(definition.RoutesPath) == definition.RoutesSource(), "重试未恢复 Routes。");
                Require(File.ReadAllText(definition.ArgsPath) == definition.ArgsSource(), "重试未恢复 Args。");
                Require(!File.Exists(definition.PresenterPath), "恢复骨架时意外提前写出 Presenter。");
                SessionState.SetBool(SessionKey + "RecoveryRestored", true);
                succeeded = true;
            }
            finally
            {
                try
                {
                    if (!succeeded)
                    {
                        // 本用例路径在预检时全部不存在；失败时先移除本用例脚本，绝不让临时完整 View 进入编译。
                        foreach (string path in definition.OutputPaths.Where(path => path != definition.PrefabPath))
                        {
                            if (File.Exists(path)) File.Delete(path);
                            if (File.Exists(path + ".meta")) File.Delete(path + ".meta");
                        }
                        if (Directory.Exists(definition.ScriptDirectory) && !Directory.EnumerateFileSystemEntries(definition.ScriptDirectory).Any())
                            Directory.Delete(definition.ScriptDirectory);
                        EditorJsonUtility.FromJsonOverwrite(previousState, job);
                        if (previousDiskState == null) { if (File.Exists(statePath)) File.Delete(statePath); }
                        else File.WriteAllBytes(statePath, previousDiskState);
                    }
                }
                finally { AssetDatabase.AllowAutoRefresh(); }
            }
        }

        private static void AssertOriginalBytes()
        {
            string path = SessionState.GetString(SessionKey + "PrefabPath", "");
            Require(AutoBindExistingPrefabTask.Hash(path) == SessionState.GetString(SessionKey + "PrefabHash", ""), "最终提交前已改变原始 Prefab 字节。");
            Require(AutoBindExistingPrefabTask.Hash(path + ".meta") == SessionState.GetString(SessionKey + "MetaHash", ""), "最终提交前已改变原始 Prefab 元数据。");
        }

        private static void Verify(int index)
        {
            bool useArgs = index != 1;
            if (index == 2) Require(SessionState.GetBool(SessionKey + "RecoveryRestored", false), "没有经过完整 View 缺 Presenter 的恢复路径。");
            string path = SessionState.GetString(SessionKey + "PrefabPath", "");
            Require(SessionState.GetBool(SessionKey + "HostCompilationObserved", false), "没有观察到第一轮真实编译。");
            Require(SessionState.GetBool(SessionKey + "FinalCompilationObserved", false), "没有观察到第二轮真实编译。");
            Require(AssetDatabase.AssetPathToGUID(path) == SessionState.GetString(SessionKey + "Guid", ""), "原 Prefab GUID 改变。");
            Require(AutoBindExistingPrefabTask.Hash(path + ".meta") == SessionState.GetString(SessionKey + "MetaHash", ""), "原 Prefab 元数据字节改变。");
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            Require(prefab != null && prefab.name == SessionState.GetString(SessionKey + "RootName", ""), "原始根节点被改名或丢失。");
            Require(prefab.GetComponents<Canvas>().Length == 1 && prefab.GetComponent<Canvas>().sortingOrder == 23, "已有 Canvas 未复用或设置改变。");
            Require(prefab.transform.childCount == 2 && prefab.transform.GetChild(1).name == "原始装饰", "装饰节点被绑定、改名或层级改变。");
            var button = prefab.transform.GetChild(0);
            Require(button.name == "Btn_Confirm" && ((RectTransform)button).anchoredPosition == new Vector2(31, -47), "精确索引改名破坏了按钮几何数据。");
            Require(button.GetComponent<Image>().color == new Color(0.2f, 0.4f, 0.6f, 0.8f), "按钮颜色改变。");
            Require(prefab.transform.GetChild(1).GetComponent<Image>().color == Color.magenta, "装饰视觉改变。");
            var definition = AutoBindExistingPrefabTask.instance.Definition;
            Require(Directory.GetFiles(definition.ScriptDirectory, "*.cs").Length == (useArgs ? 5 : 4), "生成脚本数量不符。");
            Require(File.ReadAllText(definition.BindingPath).Contains("btnConfirm"), "未正式生成按钮绑定。");
            Require(!File.ReadAllText(definition.BindingPath).Contains("img"), "装饰 Image 被默认全选绑定。");
            var type = prefab.GetComponent<ViewBase>().GetType();
            string prefix = definition.Namespace + ".";
            var route = (ViewRoute)type.Assembly.GetType(prefix + definition.RoutesName).GetField("Main").GetValue(null);
            IViewArgs args = useArgs ? (IViewArgs)Activator.CreateInstance(type.Assembly.GetType(prefix + definition.ArgsName)) : EmptyViewArgs.Instance;
            Require(route.ArgsType == args.GetType(), "生成路由的参数类型不符。");
            Require(useArgs || !File.Exists(definition.ArgsPath), "无 Args 模式仍创建了 Args 文件。");
            Scene preview = EditorSceneManager.NewPreviewScene();
            try
            {
                var parent = new GameObject("验证挂载根", typeof(RectTransform));
                SceneManager.MoveGameObjectToScene(parent, preview);
                using var scope = new ContainerBuilder().Build();
                var resources = new Resources(prefab, parent.transform);
                using var manager = new ViewManager(scope, resources, resources);
                WindowEntry opened = null;
                int closes = 0;
                manager.OnViewOpened += context => opened = context as WindowEntry;
                manager.OnViewClosed += _ => closes++;
                int id = ((IViewRouteManager)manager).ShowView(route, args);
                Require(id > 0 && opened != null && opened.Presenter != null, "ViewManager 未创建真实 WindowEntry/Presenter。");
                Require(opened.State == WindowState.OpenAndActive, "开窗未进入活动状态。");
                var host = opened.ViewHost;
                ((IAutoBindHost)host).EnsureAutoBind(host.gameObject);
                Require(((IAutoBindHost)host).IsAutoBound, "运行期 EnsureAutoBind 失败。");
                var view = type.GetField("_view", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(host);
                var bound = (Button)view.GetType().GetField("btnConfirm").GetValue(view);
                Require(bound != null && bound.transform == host.transform.GetChild(0), "生成绑定引用未指向同一视觉按钮。");
                Require(manager.CloseView(id) && closes == 1 && opened.State == WindowState.Cached, "关闭窗口未正常完成会话并缓存。");
                int reopened = ((IViewRouteManager)manager).ShowView(route, args);
                Require(reopened == id && opened.ViewHost == host, "缓存重开丢失原宿主。");
                manager.CloseAllViews(true);
                Require(manager.TotalInstanceCount == 0 && resources.Released == 1, "最终销毁未释放窗口实例。");
            }
            finally { EditorSceneManager.ClosePreviewScene(preview); }
        }

        private static void Fail(Exception error)
        {
            SessionState.SetBool(SessionKey + "Running", false);
            SessionState.SetString(SessionKey + "Status", "Failed");
            SessionState.SetString(SessionKey + "Message", error.ToString());
            Debug.LogException(error);
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        private sealed class Resources : IViewPrefabHelper, IViewRootHelper
        {
            private readonly GameObject _prefab;
            private readonly Transform _parent;
            internal int Released;
            internal Resources(GameObject prefab, Transform parent) { _prefab = prefab; _parent = parent; }
            public GameObject GetViewPrefab(string name) => _prefab;
            public Transform GetViewRoot(string name, UILayer layer = UILayer.Normal) => _parent;
            public void ReleaseViewInstance(string name, GameObject instance) { Released++; Object.DestroyImmediate(instance); }
        }
    }
}
