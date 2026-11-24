using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using ComponentAutoBindTool.Editor;
using ComponentAutoBindTool.ViewCore;
using PsdUiWorkbench.Presentation;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using PsdWorkbenchAutoBind.Editor;
using TMPro;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using VContainer;
using Object = UnityEngine.Object;

namespace PsdWorkbenchAutoBind.Tests
{
    // 只在调用 Start 后运行；跨重载观察任务，不退出 Editor，不保存或切换用户场景。
    [InitializeOnLoad]
    public static class PsdWorkbenchAutoBindRealPsdVerification
    {
        public const string SessionKey = "PsdWorkbenchAutoBind.RealPsdVerification.";
        public const string SourcePath = "Assets/Psd/战斗-主菜单界面.psd";
        private const string Basis = "RealPsdMainMenu";

        public static string Status => SessionState.GetString(SessionKey + "Status", "Idle");
        public static string Message => SessionState.GetString(SessionKey + "Message", "尚未启动真实 PSD 验证。");
        public static string Root => SessionState.GetString(SessionKey + "Root", "");

        static PsdWorkbenchAutoBindRealPsdVerification()
        {
            EditorApplication.update += Tick;
            CompilationPipeline.compilationStarted += _ => ObserveCompilation();
        }

        [MenuItem("Tools/UI/验证/真实 PSD 桥接跨编译（临时产物）")]
        public static void Start()
        {
            if (SessionState.GetBool(SessionKey + "Running", false)) throw new InvalidOperationException("真实 PSD 验证已在运行。");
            if (AutoBindExistingPrefabService.HasPending) throw new InvalidOperationException("请先完成或取消已有 AutoBind 接入任务。");
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("请在空闲的普通编辑状态启动真实 PSD 验证。");
            if (EditorUtility.scriptCompilationFailed) throw new InvalidOperationException("请先修复项目编译错误。");
            if (PrefabStageUtility.GetCurrentPrefabStage() != null) throw new InvalidOperationException("请先关闭 Prefab 编辑模式。");
            if (!File.Exists(SourcePath)) throw new FileNotFoundException("真实 PSD 不存在：" + SourcePath);
            SessionState.SetString(SessionKey + "Root", "Assets/AATest/PsdBridgeVerification/R" + Guid.NewGuid().ToString("N"));
            SessionState.SetString(SessionKey + "Status", "Running");
            SessionState.SetString(SessionKey + "Message", "等待纯名称视觉导出、仅挂载编译，以及显式人工接管绑定验证。");
            SessionState.SetString(SessionKey + "Deadline", DateTime.UtcNow.AddMinutes(15).Ticks.ToString());
            SessionState.SetBool(SessionKey + "Started", false);
            SessionState.SetBool(SessionKey + "HostCompilationObserved", false);
            SessionState.SetBool(SessionKey + "FinalCompilationObserved", false);
            SessionState.SetBool(SessionKey + "ManualGenerated", false);
            SessionState.SetBool(SessionKey + "Running", true);
        }

        private static void Tick()
        {
            if (!SessionState.GetBool(SessionKey + "Running", false) || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            try
            {
                Require(DateTime.UtcNow.Ticks <= long.Parse(SessionState.GetString(SessionKey + "Deadline", "0")), "真实 PSD 验证超时。");
                Require(!EditorUtility.scriptCompilationFailed, "验证脚本编译失败，请查看 Console；不会继续修改临时 Prefab。");
                if (!SessionState.GetBool(SessionKey + "Started", false)) { Prepare(); return; }
                if (AutoBindExistingPrefabService.IsBusy)
                {
                    SessionState.SetString(SessionKey + "Message", "等待 " + AutoBindExistingPrefabService.Phase + "：" + AutoBindExistingPrefabService.Message);
                    return;
                }
                Require(AutoBindExistingPrefabService.Phase == "Completed", "正式接入失败：" + AutoBindExistingPrefabService.Message);
                if (!SessionState.GetBool(SessionKey + "ManualGenerated", false)) { VerifyPendingAndGenerate(); return; }
                var audit = ReadAudit();
                var compiledHost = AssetDatabase.LoadAssetAtPath<GameObject>(audit.PrefabPath)?.GetComponent<ViewBase>();
                if (compiledHost == null || compiledHost.GetType().GetNestedType("UIView")?.GetFields().Length != 3) return;
                Verify();
                SessionState.SetBool(SessionKey + "Running", false);
                SessionState.SetString(SessionKey + "Status", "Passed");
                SessionState.SetString(SessionKey + "Message", "真实 PSD 已通过：" + SessionState.GetInt(SessionKey + "TmpCount", 0) +
                    " 个 TMP／" + SessionState.GetInt(SessionKey + "MaterialCount", 0) +
                    " 份材质与视觉不变量保留；缺 Button 仍可挂载且保持待绑定，显式补组件后正式生成的三类引用及窗口生命周期通过。源配置仅做只读哈希快照；临时产物由调用者按 Root 清理。");
                Debug.Log("PSD_WORKBENCH_AUTOBIND_REAL_PSD_PASS: " + Root);
            }
            catch (Exception exception) { Fail(exception); }
        }

        private static void Prepare()
        {
            string path = Root + "/Prefabs/" + Basis + "View.prefab";
            string sourceHash = PsdPrefabBindingPreview.FileHash(SourcePath);
            string sourceMetaHash = PsdPrefabBindingPreview.FileHash(SourcePath + ".meta");
            string guid = AssetDatabase.AssetPathToGUID(SourcePath);
            var loaded = new UnityPsdDocumentSource().Load(guid);
            Require(loaded.Document != null, "无法加载验证 PSD。");
            var document = loaded.Document;
            var metadata = AssetDatabase.LoadAllAssetsAtPath(SourcePath).OfType<PsdTextMetadataAsset>().Single();
            var cache = metadata.Read();
            var drawIds = new HashSet<int>(document.DrawNodes.Select(n => n.Id));
            var textIds = cache.Sources.Keys.Where(drawIds.Contains).ToArray();
            Require(textIds.Length > 0, "真实 PSD 没有独立可导出的文本缓存。");
            int textId = textIds.FirstOrDefault(id => document.Find(id).Name == "Energy Level");
            if (!textIds.Contains(textId)) textId = textIds[0];
            var imageIds = document.DrawNodes.Where(n => !cache.Sources.ContainsKey(n.Id) && !cache.RejectedLayers.ContainsKey(n.Id))
                .Select(n => n.Id).Take(2).ToArray();
            Require(imageIds.Length == 2, "真实 PSD 至少需要两个非文本 Sprite 来验证 Button 与 Image。");
            // 只传入隔离的命名快照，不读取用途，不调用 Repository 保存或写用户源配置。
            var prefixes = PsdWorkbenchAutoBindRegistration.ReadPrefixes(PsdPrefabBindingPreview.ReadKeyMap());
            var overrides = document.Nodes.ToDictionary(n => n.Id, n => "Layer" + n.Id.ToString().Replace("-", "Negative"));
            overrides[textId] = prefixes["TmpText"] + "_VerificationTitle";
            overrides[imageIds[0]] = prefixes["Button"] + "_VerificationAction";
            overrides[imageIds[1]] = prefixes["Image"] + "_VerificationIcon";
            var names = new PsdNodeNameState(overrides, "VerificationRoot");
            var visibility = new PsdVisibilityState();
            var export = new PsdExportState();
            var plan = PsdPrefabPlanner.Build(document, visibility, export, names);
            PsdTextPrefabExportResult result = null;
            var context = new PsdPrefabExportContext(plan.RootName, guid, _ => throw new InvalidOperationException("必须走正式视觉导出。"),
                () => PsdPrefabBindingPreview.FileHash(SourcePath) == sourceHash, plan,
                output => (result = PsdTextPrefabExport.Export(guid, visibility, output, PsdTmpRenderingMode.OuterOutline, export, names)).Artifact);
            PsdPrefabArtifact artifact = null;
            AutoBindExistingPrefabRequest request = null;
            var protectedFiles = CaptureProtectedFiles();
            PsdScriptOnlyAttachPipeline.ExportAndBegin(context, new AutoBindExistingPrefabRequest
            {
                BaseName = Basis, Namespace = "PsdBridgeVerification." + Path.GetFileName(Root),
                ScriptRoot = Root + "/Scripts", PrefabPath = path, UseArgs = true
            }, output => artifact = output, prepared => request = prepared);
            Require(artifact.AssetPath == path, "正式导出返回了备用路径。");
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            Require(prefab != null && result.TextComponents > 0, "正式视觉导出没有实际 TMP。");
            Require(prefab.GetComponentsInChildren<UnityEngine.UI.Button>(true).Length == 0, "标准视觉导出不得补 Button。");
            var textNode = prefab.GetComponentsInChildren<TextMeshProUGUI>(true).Single(t => t.name == overrides[textId]).transform;
            var imageNode = prefab.GetComponentsInChildren<UnityEngine.UI.Image>(true).Single(t => t.name == overrides[imageIds[1]]).transform;
            var buttonNode = prefab.GetComponentsInChildren<UnityEngine.UI.Image>(true).Single(t => t.name == overrides[imageIds[0]]).transform;
            var before = Capture(prefab);
            SessionState.SetInt(SessionKey + "TmpCount", before.TmpCount);
            SessionState.SetInt(SessionKey + "MaterialCount", before.MaterialReferences.Length);
            var audit = new BindingAudit
            {
                SourcePath = SourcePath, SourceHash = sourceHash, SourceMetaHash = sourceMetaHash, SourceGuid = guid,
                PrefabPath = path, PrefabGuid = AssetDatabase.AssetPathToGUID(path), PrefabHashBefore = artifact.FileHash,
                PrefabMetaHash = PsdPrefabBindingPreview.FileHash(path + ".meta"),
                Namespace = "PsdBridgeVerification." + Path.GetFileName(Root),
                TextField = PsdPrefabBindingPreview.FieldName(textNode.name),
                ImageField = PsdPrefabBindingPreview.FieldName(imageNode.name),
                ButtonField = PsdPrefabBindingPreview.FieldName(buttonNode.name),
                TextIndices = Indices(prefab.transform, textNode), ImageIndices = Indices(prefab.transform, imageNode),
                ButtonIndices = Indices(prefab.transform, buttonNode), ProtectedFiles = protectedFiles,
                ExportedTextComponents = result.TextComponents, MaterialCount = before.MaterialReferences.Length,
                SkippedTextLayers = result.SkippedTextLayers, ExportDiagnostic = result.Diagnostic,
                TextSelectionReason = "隔离命名快照定位实际 TMP，桥接无用途映射。"
            };
            File.WriteAllText(Root + "/VisualBefore.json", JsonUtility.ToJson(before, true));
            File.WriteAllText(Root + "/BindingAudit.json", JsonUtility.ToJson(audit, true));
            SessionState.SetString(SessionKey + "PrefabPath", path);
            SessionState.SetString(SessionKey + "Message", "标准导出零 Button，等待完整待绑定脚本编译并仅挂载。");
            AssertOriginalBytes(audit);
            SessionState.SetBool(SessionKey + "Started", true);
            PsdScriptOnlyAttachPipeline.Start(request);
            AssertOriginalBytes(audit);
            Require(AutoBindExistingPrefabService.Phase == "HostCompilation", "未建立仅挂载编译阶段。");
        }

        private static int[] Indices(Transform root, Transform node)
        {
            var indices = new List<int>();
            while (node != root)
            {
                Require(node != null, "验证组件不在目标根节点中。");
                indices.Insert(0, node.GetSiblingIndex());
                node = node.parent;
            }
            return indices.ToArray();
        }

        private static AssetHash[] CaptureProtectedFiles()
        {
            var paths = Directory.Exists("Assets/PsdUiWorkbench/Configs")
                ? Directory.GetFiles("Assets/PsdUiWorkbench/Configs", "*", SearchOption.AllDirectories).ToList()
                : new List<string>();
            foreach (string query in new[] { "t:AutoBindGlobalSetting", "t:AutoBindKeyMapSetting" })
                foreach (string guid in AssetDatabase.FindAssets(query))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    paths.Add(path);
                    if (File.Exists(path + ".meta")) paths.Add(path + ".meta");
                }
            return paths.Distinct().OrderBy(path => path, StringComparer.Ordinal)
                .Select(path => new AssetHash { Path = path, Hash = PsdPrefabBindingPreview.FileHash(path) }).ToArray();
        }

        private static AutoBindGlobalSetting ManualSettings()
        {
            var ids = AssetDatabase.FindAssets("t:AutoBindGlobalSetting");
            Require(ids.Length == 1, "项目必须有且仅有一份 AutoBind 全局配置。");
            var settings = Object.Instantiate(AssetDatabase.LoadAssetAtPath<AutoBindGlobalSetting>(AssetDatabase.GUIDToAssetPath(ids[0])));
            using var data = new SerializedObject(settings);
            data.FindProperty("_useGlobalDefaultSavePath").boolValue = false;
            data.FindProperty("_codePath").stringValue = Root + "/DeliberatelyDifferentGlobalOutput";
            data.ApplyModifiedPropertiesWithoutUndo();
            return settings;
        }

        private static void VerifyPendingAndGenerate()
        {
            var audit = ReadAudit();
            AssertSource(audit);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(audit.PrefabPath);
            var before = JsonUtility.FromJson<VisualSnapshot>(File.ReadAllText(Root + "/VisualBefore.json"));
            Require(prefab.GetComponentsInChildren<UnityEngine.UI.Button>(true).Length == 0, "仅挂载擅自补充了 Button。");
            Compare(before, Capture(prefab), audit, false);
            var host = prefab.GetComponent<ViewBase>();
            var tool = prefab.GetComponent<global::ComponentAutoBindTool.Core.ComponentAutoBindTool>();
            Require(host != null && tool != null && tool.m_targetScript == host, "仅挂载未指定正确的 AutoBind 目标。");
            Require(tool.BindDatas.Count == 0 && tool.m_BindComs.Count == 0 && !((IAutoBindHost)host).IsAutoBound,
                "仅挂载不得扫描、保存真实绑定或把空 UIView 当成成功。");
            Require(host.GetType().GetNestedType("UIView")?.GetFields().Length == 0, "占位 UIView 不得包含真实字段。");
            Require(host.GetType().GetField("_view", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(host) == null,
                "占位不能缓存已绑定 UIView。");
            bool pendingRejected = false;
            try { ((IAutoBindHost)host).EnsureAutoBind(prefab); }
            catch (InvalidOperationException error)
            {
                pendingRejected = error.Message.Contains("待绑定");
            }
            Require(pendingRejected && !((IAutoBindHost)host).IsAutoBound, "占位运行期必须拒绝开窗并明确报告待绑定。");
            string bindingPath = Root + "/Scripts/" + Basis + "/" + Basis + "View.BindComponents.cs";
            Require(File.ReadAllText(bindingPath).Contains("// AutoBind pending:"), "没有框架生成的待绑定占位。");

            // 以下仅属于显式验证：模拟用户补组件，再调用与 Inspector 相同的正式入口。
            var settings = ManualSettings();
            GameObject contents = PrefabUtility.LoadPrefabContents(audit.PrefabPath);
            try
            {
                var target = contents.GetComponent<global::ComponentAutoBindTool.Core.ComponentAutoBindTool>();
                var map = PsdPrefabBindingPreview.ReadKeyMap();
                var missing = AutoBindBuildPipeline.RescanAndValidate(target, settings, map);
                Require(!missing.Succeeded && target.BindDatas.Count == 0, "未补 Button 的正式扫描应失败且不保存部分数据。");
                var buttonNode = PsdPrefabBindingPreview.ResolveIndices(contents.transform, audit.ButtonIndices);
                var button = buttonNode.gameObject.AddComponent<UnityEngine.UI.Button>();
                button.targetGraphic = buttonNode.GetComponent<UnityEngine.UI.Image>();
                button.transition = UnityEngine.UI.Selectable.Transition.None;
                button.navigation = new UnityEngine.UI.Navigation { mode = UnityEngine.UI.Navigation.Mode.None };
                var scan = AutoBindBuildPipeline.RescanAndValidate(target, settings, map);
                Require(scan.Succeeded, scan.ValidationResult.BuildReport());
                SessionState.SetBool(SessionKey + "ManualGenerated", true);
                var generated = AutoBindBuildPipeline.GenerateCode(target, settings, map);
                Require(generated.Succeeded, generated.ValidationResult.BuildReport());
                Require(Path.GetFullPath(generated.GeneratedFilePath) == Path.GetFullPath(bindingPath),
                    "正式生成没有覆盖占位的同一路径，可能造成 UIView 重声明。");
                Require(!File.ReadAllText(bindingPath).Contains("// AutoBind pending:"), "正式生成没有替换待绑定占位。");
                Require(!Directory.Exists(Root + "/DeliberatelyDifferentGlobalOutput"), "显式宿主路径不应写入不同的全局输出目录。");
                PrefabUtility.SaveAsPrefabAsset(contents, audit.PrefabPath, out bool saved);
                Require(saved, "人工绑定后的临时 Prefab 保存失败。");
                SessionState.SetString(SessionKey + "Message", "人工补 Button 并通过正式 Rescan / Generate，等待第二轮编译。");
                CompilationPipeline.RequestScriptCompilation();
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contents);
                Object.DestroyImmediate(settings);
            }
            AssertSource(audit);
        }

        private static void VerifyRepeatGeneration(BindingAudit audit)
        {
            var settings = ManualSettings();
            var root = PrefabUtility.LoadPrefabContents(audit.PrefabPath);
            try
            {
                var report = AutoBindBuildPipeline.GenerateCode(root.GetComponent<global::ComponentAutoBindTool.Core.ComponentAutoBindTool>(),
                    settings, PsdPrefabBindingPreview.ReadKeyMap());
                Require(report.Succeeded, report.ValidationResult.BuildReport());
                Require(!report.CodeFileUpdated && Path.GetFullPath(report.GeneratedFilePath) ==
                    Path.GetFullPath(Root + "/Scripts/" + Basis + "/" + Basis + "View.BindComponents.cs"),
                    "重载后再次生成应保持同一路径和确定性源码。");
            }
            finally { PrefabUtility.UnloadPrefabContents(root); Object.DestroyImmediate(settings); }
        }

        private static void ObserveCompilation()
        {
            if (!SessionState.GetBool(SessionKey + "Running", false) || !SessionState.GetBool(SessionKey + "Started", false)) return;
            string phase = SessionState.GetBool(SessionKey + "ManualGenerated", false)
                ? "FinalCompilation" : AutoBindExistingPrefabService.Phase;
            if (phase != "HostCompilation" && phase != "FinalCompilation") return;
            try
            {
                if (phase == "HostCompilation") AssertOriginalBytes(ReadAudit());
                else AssertSource(ReadAudit());
                SessionState.SetBool(SessionKey + phase + "Observed", true);
            }
            catch (Exception exception) { Fail(exception); }
        }

        private static void AssertOriginalBytes(BindingAudit audit)
        {
            Require(PsdPrefabBindingPreview.FileHash(audit.PrefabPath) == audit.PrefabHashBefore, "正式最终提交前视觉 Prefab 字节已变化。");
            Require(PsdPrefabBindingPreview.FileHash(audit.PrefabPath + ".meta") == audit.PrefabMetaHash, "正式最终提交前视觉 Prefab 元数据已变化。");
            AssertSource(audit);
        }

        private static void AssertSource(BindingAudit audit)
        {
            Require(PsdPrefabBindingPreview.FileHash(SourcePath) == audit.SourceHash &&
                PsdPrefabBindingPreview.FileHash(SourcePath + ".meta") == audit.SourceMetaHash &&
                AssetDatabase.AssetPathToGUID(SourcePath) == audit.SourceGuid, "源 PSD、源元数据或源 GUID 被修改。");
            foreach (var file in audit.ProtectedFiles ?? Array.Empty<AssetHash>())
                Require(File.Exists(file.Path) && PsdPrefabBindingPreview.FileHash(file.Path) == file.Hash, "源配置被修改：" + file.Path);
        }

        private static void Verify()
        {
            var audit = ReadAudit();
            var before = JsonUtility.FromJson<VisualSnapshot>(File.ReadAllText(Root + "/VisualBefore.json"));
            Require(SessionState.GetBool(SessionKey + "HostCompilationObserved", false) &&
                SessionState.GetBool(SessionKey + "FinalCompilationObserved", false), "未观察到两轮真实脚本编译。");
            AssertSource(audit);
            Require(AssetDatabase.AssetPathToGUID(audit.PrefabPath) == audit.PrefabGuid, "视觉 Prefab GUID 改变。");
            Require(PsdPrefabBindingPreview.FileHash(audit.PrefabPath + ".meta") == audit.PrefabMetaHash, "视觉 Prefab 元数据改变。");
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(audit.PrefabPath);
            Require(prefab != null, "最终 Prefab 丢失。");
            Compare(before, Capture(prefab), audit);
            var host = prefab.GetComponent<ViewBase>();
            Require(host != null && host.GetType().FullName == audit.Namespace + "." + Basis + "View", "没有挂载生成的完整窗口宿主。");
            Require(prefab.GetComponentsInChildren<UnityEngine.UI.Button>(true).Length == before.ButtonCount + 1, "人工接管应只新增一个真实 Button。");
            var tool = prefab.GetComponent<global::ComponentAutoBindTool.Core.ComponentAutoBindTool>();
            Require(tool != null && tool.m_BindComs.Count == 3 && tool.BindDatas.Count == 3, "正式绑定应包含三个用户配置的真实组件。");
            AssertSerializedReferences(tool, prefab.transform, audit);
            string scripts = Root + "/Scripts/" + Basis;
            Require(Directory.GetFiles(scripts, "*.cs").Length == 5, "未生成 View、Presenter、Routes、Args 与正式 BindComponents 五份脚本。");
            Require(File.ReadAllText(scripts + "/" + Basis + "View.BindComponents.cs").Contains(audit.TextField), "正式生成产物缺少实际 TMP 绑定。");
            VerifyRepeatGeneration(audit);
            VerifyLifecycle(prefab, audit);
            File.WriteAllText(Root + "/VerificationResult.json", JsonUtility.ToJson(new VerificationResult
            {
                Status = "Passed", PrefabGuid = audit.PrefabGuid, TmpCount = before.TmpCount,
                MaterialCount = before.MaterialReferences.Length, NodeCount = before.Nodes.Count,
                BindingCount = 3,
                Message = "纯名称视觉导出、缺 Button 仅挂载、待绑定占位、人工补组件并正式生成、两轮真实编译及窗口生命周期通过。"
            }, true));
        }

        private static void AssertSerializedReferences(global::ComponentAutoBindTool.Core.ComponentAutoBindTool tool, Transform root, BindingAudit audit)
        {
            var text = PsdPrefabBindingPreview.ResolveIndices(root, audit.TextIndices).GetComponent<TextMeshProUGUI>();
            var image = PsdPrefabBindingPreview.ResolveIndices(root, audit.ImageIndices).GetComponent<UnityEngine.UI.Image>();
            Require(text != null && image != null, "实际绑定组件已丢失。");
            Require(tool.GetBindComponent<TextMeshProUGUI>(0, audit.TextField) == text, "TMP 序列化引用不是审核选择的原始实际 Text。");
            Require(tool.GetBindComponent<UnityEngine.UI.Image>(0, audit.ImageField) == image, "Image 序列化引用偏离原视觉节点。");
            var button = PsdPrefabBindingPreview.ResolveIndices(root, audit.ButtonIndices).GetComponent<UnityEngine.UI.Button>();
            Require(button != null && tool.GetBindComponent<UnityEngine.UI.Button>(0, audit.ButtonField) == button, "Button 序列化引用错误。");
            Require(button.targetGraphic == button.GetComponent<UnityEngine.UI.Image>() &&
                button.onClick.GetPersistentEventCount() == 0, "人工补充 Button 的目标或业务事件不正确。");
        }

        private static void VerifyLifecycle(GameObject prefab, BindingAudit audit)
        {
            var hostType = prefab.GetComponent<ViewBase>().GetType();
            var routeType = hostType.Assembly.GetType(audit.Namespace + "." + Basis + "Routes", true);
            var argsType = hostType.Assembly.GetType(audit.Namespace + "." + Basis + "Args", true);
            var presenterType = hostType.Assembly.GetType(audit.Namespace + "." + Basis + "Presenter", true);
            var route = (ViewRoute)routeType.GetField("Main").GetValue(null);
            var args = (IViewArgs)Activator.CreateInstance(argsType);
            Require(route.ArgsType == argsType, "生成 Routes 与 Args 契约不一致。");
            Scene preview = EditorSceneManager.NewPreviewScene();
            try
            {
                var parent = new GameObject("真实 PSD 验证挂载根", typeof(RectTransform));
                SceneManager.MoveGameObjectToScene(parent, preview);
                using var scope = new ContainerBuilder().Build();
                var resources = new VerificationResources(prefab, parent.transform);
                using var manager = new ViewManager(scope, resources, resources);
                WindowEntry opened = null;
                int openCount = 0, closeCount = 0;
                manager.OnViewOpened += context => { opened = context as WindowEntry; openCount++; };
                manager.OnViewClosed += _ => closeCount++;
                int id = ((IViewRouteManager)manager).ShowView(route, args);
                Require(id > 0 && opened != null && opened.State == WindowState.OpenAndActive, "真实 ViewManager 未正常开窗。");
                Require(opened.Presenter != null && opened.Presenter.GetType() == presenterType, "没有解析正式生成 Presenter。");
                var instanceHost = opened.ViewHost;
                var instancePresenter = opened.Presenter;
                ((IAutoBindHost)instanceHost).EnsureAutoBind(instanceHost.gameObject);
                Require(((IAutoBindHost)instanceHost).IsAutoBound, "运行期正式 EnsureAutoBind 失败。");
                AssertSerializedReferences(instanceHost.GetComponent<global::ComponentAutoBindTool.Core.ComponentAutoBindTool>(), instanceHost.transform, audit);
                var view = hostType.GetField("_view", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(instanceHost);
                Require(view != null, "EnsureAutoBind 未创建真实 UIView。");
                Require((TextMeshProUGUI)view.GetType().GetField(audit.TextField).GetValue(view) ==
                    PsdPrefabBindingPreview.ResolveIndices(instanceHost.transform, audit.TextIndices).GetComponent<TextMeshProUGUI>(), "生成 UIView 未引用原 TMP 组件。");
                Require((UnityEngine.UI.Image)view.GetType().GetField(audit.ImageField).GetValue(view) ==
                    PsdPrefabBindingPreview.ResolveIndices(instanceHost.transform, audit.ImageIndices).GetComponent<UnityEngine.UI.Image>(), "生成 UIView 未引用原 Image 组件。");
                Require((UnityEngine.UI.Button)view.GetType().GetField(audit.ButtonField).GetValue(view) ==
                    PsdPrefabBindingPreview.ResolveIndices(instanceHost.transform, audit.ButtonIndices).GetComponent<UnityEngine.UI.Button>(), "生成 UIView 未引用实际 Button。");
                var actualButton = PsdPrefabBindingPreview.ResolveIndices(instanceHost.transform, audit.ButtonIndices).GetComponent<UnityEngine.UI.Button>();
                int clicks = 0;
                UnityEngine.Events.UnityAction listener = () => clicks++;
                actualButton.onClick.AddListener(listener);
                var pointer = new UnityEngine.EventSystems.PointerEventData(null)
                    { button = UnityEngine.EventSystems.PointerEventData.InputButton.Left };
                actualButton.OnPointerClick(pointer);
                Require(clicks == 1, "实际 Button 未触发点击。");
                actualButton.interactable = false;
                actualButton.OnPointerClick(pointer);
                Require(clicks == 1, "禁用交互后 Button 仍触发点击。");
                actualButton.interactable = true;
                actualButton.onClick.RemoveListener(listener);
                Require(manager.CloseView(id) && closeCount == 1 && opened.State == WindowState.Cached, "真实 Presenter 会话关闭或缓存失败。");
                int reopened = ((IViewRouteManager)manager).ShowView(route, args);
                Require(reopened == id && openCount == 2 && opened.ViewHost == instanceHost && opened.Presenter == instancePresenter &&
                    opened.State == WindowState.OpenAndActive, "缓存重开没有复用正式宿主与 Presenter。");
                manager.CloseAllViews(true);
                Require(manager.TotalInstanceCount == 0 && resources.Released == 1 && closeCount == 2, "最终关闭销毁或实例释放不正确。");
            }
            finally { EditorSceneManager.ClosePreviewScene(preview); }
        }

        private static VisualSnapshot Capture(GameObject root)
        {
            var snapshot = new VisualSnapshot();
            CaptureNode(root.transform, Array.Empty<int>(), snapshot.Nodes);
            var texts = root.GetComponentsInChildren<TMP_Text>(true);
            var materials = texts.Select(text => text.fontSharedMaterial).Where(material => material != null).Distinct().ToArray();
            snapshot.TmpCount = texts.Length;
            snapshot.ButtonCount = root.GetComponentsInChildren<UnityEngine.UI.Button>(true).Length;
            snapshot.MaterialReferences = materials.Select(ReferenceId).OrderBy(value => value, StringComparer.Ordinal).ToArray();
            snapshot.MaterialFiles = materials.Select(AssetDatabase.GetAssetPath).Distinct().OrderBy(path => path, StringComparer.Ordinal)
                .Select(path => new AssetHash { Path = path, Hash = PsdPrefabBindingPreview.FileHash(path) }).ToArray();
            return snapshot;
        }

        private static void CaptureNode(Transform node, int[] indices, List<NodeVisual> nodes)
        {
            var rect = node as RectTransform;
            nodes.Add(new NodeVisual
            {
                ChildIndices = indices, Name = node.name, ChildCount = node.childCount, ActiveSelf = node.gameObject.activeSelf,
                LocalPosition = node.localPosition, LocalRotation = node.localRotation, LocalScale = node.localScale,
                HasRect = rect != null, AnchorMin = rect != null ? rect.anchorMin : default,
                AnchorMax = rect != null ? rect.anchorMax : default, Pivot = rect != null ? rect.pivot : default,
                SizeDelta = rect != null ? rect.sizeDelta : default, AnchoredPosition = rect != null ? rect.anchoredPosition : default,
                ComponentTypes = node.GetComponents<Component>().Select(component => component == null ? "<缺失脚本>" : component.GetType().FullName).ToArray(),
                Texts = node.GetComponents<TMP_Text>().Select(text => new TextVisual
                {
                    Text = text.text, Font = ReferenceId(text.font), Materials = new[] { ReferenceId(text.fontSharedMaterial) },
                    FontSize = text.fontSize, CharacterSpacing = text.characterSpacing, LineSpacing = text.lineSpacing,
                    WordSpacing = text.wordSpacing, Color = text.color, FontStyle = (int)text.fontStyle,
                    Alignment = (int)text.alignment, RichText = text.richText, AutoSizing = text.enableAutoSizing,
                    Overflow = (int)text.overflowMode, Wrapping = (int)text.textWrappingMode
                }).ToArray(),
                Images = node.GetComponents<UnityEngine.UI.Image>().Select(image => new ImageVisual
                {
                    Sprite = ReferenceId(image.sprite), Material = SerializedMaterialId(image), Color = image.color,
                    Type = (int)image.type, PreserveAspect = image.preserveAspect, RaycastTarget = image.raycastTarget,
                    FillAmount = image.fillAmount, FillMethod = (int)image.fillMethod, FillOrigin = image.fillOrigin,
                    FillClockwise = image.fillClockwise, FillCenter = image.fillCenter
                }).ToArray()
            });
            for (int i = 0; i < node.childCount; i++) CaptureNode(node.GetChild(i), indices.Concat(new[] { i }).ToArray(), nodes);
        }

        private static void Compare(VisualSnapshot before, VisualSnapshot after, BindingAudit audit, bool manualButton = true)
        {
            Require(before.Nodes.Count == after.Nodes.Count, "最终 Prefab 增删了视觉节点。");
            Require(after.TmpCount == before.TmpCount && after.MaterialReferences.Length == before.MaterialReferences.Length &&
                before.MaterialReferences.SequenceEqual(after.MaterialReferences), "当前用户设置下正式导出的 TMP 数量或材质引用集合改变。");
            Require(JsonUtility.ToJson(new AssetHashes { Items = before.MaterialFiles }) == JsonUtility.ToJson(new AssetHashes { Items = after.MaterialFiles }), "材质所在资产文件内容或路径改变。");
            for (int i = 0; i < before.Nodes.Count; i++)
            {
                var original = before.Nodes[i];
                var current = after.Nodes[i];
                string key = string.Join("/", original.ChildIndices);
                Require(original.ChildIndices.SequenceEqual(current.ChildIndices) && original.ChildCount == current.ChildCount, "节点层级或位置索引改变：" + key);
                Require(current.Name == original.Name, "仅挂载及人工生成均不得改名：" + key + "，" + original.Name + " → " + current.Name);
                Require(original.ActiveSelf == current.ActiveSelf && original.HasRect == current.HasRect &&
                    Near(original.LocalPosition, current.LocalPosition) && Near(original.LocalScale, current.LocalScale) &&
                    Quaternion.Angle(original.LocalRotation, current.LocalRotation) < 0.001f &&
                    Near(original.AnchorMin, current.AnchorMin) && Near(original.AnchorMax, current.AnchorMax) &&
                    Near(original.Pivot, current.Pivot) && Near(original.SizeDelta, current.SizeDelta) &&
                    Near(original.AnchoredPosition, current.AnchoredPosition), "节点几何、锚点或激活状态改变：" + key);
                if (original.ChildIndices.Length > 0)
                {
                    var expectedTypes = original.ComponentTypes;
                    if (manualButton && original.ChildIndices.SequenceEqual(audit.ButtonIndices))
                        expectedTypes = expectedTypes.Concat(new[] { typeof(UnityEngine.UI.Button).FullName }).ToArray();
                    Require(expectedTypes.SequenceEqual(current.ComponentTypes), "出现人工 Button 以外的子节点组件变化：" + key);
                }
                else
                {
                    var expectedTypes = original.ComponentTypes.Concat(new[]
                    {
                        typeof(global::ComponentAutoBindTool.Core.ComponentAutoBindTool).FullName,
                        audit.Namespace + "." + Basis + "View"
                    }).OrderBy(type => type, StringComparer.Ordinal);
                    Require(expectedTypes.SequenceEqual(current.ComponentTypes.OrderBy(type => type, StringComparer.Ordinal)),
                        "视觉根节点只能新增 View 与 AutoBind。");
                }
                Require(JsonUtility.ToJson(new TextVisuals { Items = original.Texts }) == JsonUtility.ToJson(new TextVisuals { Items = current.Texts }), "文本值、材质引用、字体引用或文本设置改变：" + key);
                Require(JsonUtility.ToJson(new ImageVisuals { Items = original.Images }) == JsonUtility.ToJson(new ImageVisuals { Items = current.Images }), "Image 的 Sprite、材质或视觉设置改变：" + key);
            }
        }

        private static string ReferenceId(Object asset)
        {
            if (asset == null) return "";
            Require(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out string guid, out long localId), "视觉引用不是持久化资产：" + asset.name);
            return guid + ":" + localId;
        }

        private static string SerializedMaterialId(UnityEngine.UI.Image image)
        {
            // Graphic.material 的 getter 会返回运行期默认材质，比较实际持久化槽位而非该临时回退对象。
            using var serialized = new SerializedObject(image);
            return ReferenceId(serialized.FindProperty("m_Material").objectReferenceValue);
        }

        private static bool Near(Vector3 a, Vector3 b) => (a - b).sqrMagnitude < 0.00000001f;
        private static bool Near(Vector2 a, Vector2 b) => (a - b).sqrMagnitude < 0.00000001f;
        private static BindingAudit ReadAudit() => JsonUtility.FromJson<BindingAudit>(File.ReadAllText(Root + "/BindingAudit.json"));

        private static void Fail(Exception exception)
        {
            SessionState.SetBool(SessionKey + "Running", false);
            SessionState.SetString(SessionKey + "Status", "Failed");
            SessionState.SetString(SessionKey + "Message", exception.ToString());
            Debug.LogException(exception);
        }

        private static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        [Serializable]
        private sealed class BindingAudit
        {
            public string SourcePath, SourceHash, SourceMetaHash, SourceGuid;
            public string PrefabPath, PrefabGuid, PrefabHashBefore, PrefabMetaHash, Namespace, ImageField;
            public string TextField, ButtonField, TextSelectionReason, ExportDiagnostic;
            public int ExportedTextComponents, MaterialCount, SkippedTextLayers;
            public int[] TextIndices, ImageIndices, ButtonIndices;
            public AssetHash[] ProtectedFiles;
        }


        [Serializable]
        private sealed class VisualSnapshot
        {
            public int TmpCount, ButtonCount;
            public string[] MaterialReferences;
            public AssetHash[] MaterialFiles;
            public List<NodeVisual> Nodes = new List<NodeVisual>();
        }

        [Serializable]
        private sealed class NodeVisual
        {
            public int[] ChildIndices;
            public string Name;
            public int ChildCount;
            public bool ActiveSelf, HasRect;
            public Vector3 LocalPosition, LocalScale;
            public Quaternion LocalRotation;
            public Vector2 AnchorMin, AnchorMax, Pivot, SizeDelta, AnchoredPosition;
            public string[] ComponentTypes;
            public TextVisual[] Texts;
            public ImageVisual[] Images;
        }

        [Serializable]
        private sealed class TextVisual
        {
            public string Text, Font;
            public string[] Materials;
            public float FontSize, CharacterSpacing, LineSpacing, WordSpacing;
            public Color Color;
            public int FontStyle, Alignment, Overflow, Wrapping;
            public bool RichText, AutoSizing;
        }

        [Serializable]
        private sealed class ImageVisual
        {
            public string Sprite, Material;
            public Color Color;
            public int Type, FillMethod, FillOrigin;
            public bool PreserveAspect, RaycastTarget, FillClockwise, FillCenter;
            public float FillAmount;
        }

        [Serializable] private sealed class AssetHash { public string Path, Hash; }
        [Serializable] private sealed class AssetHashes { public AssetHash[] Items; }
        [Serializable] private sealed class TextVisuals { public TextVisual[] Items; }
        [Serializable] private sealed class ImageVisuals { public ImageVisual[] Items; }
        [Serializable]
        private sealed class VerificationResult
        {
            public string Status, Message, PrefabGuid;
            public int TmpCount, MaterialCount, NodeCount, BindingCount;
        }

        private sealed class VerificationResources : IViewPrefabHelper, IViewRootHelper
        {
            private readonly GameObject _prefab;
            private readonly Transform _parent;
            internal int Released;
            internal VerificationResources(GameObject prefab, Transform parent) { _prefab = prefab; _parent = parent; }
            public GameObject GetViewPrefab(string name) => _prefab;
            public Transform GetViewRoot(string name, UILayer layer = UILayer.Normal) => _parent;
            public void ReleaseViewInstance(string name, GameObject instance) { Released++; Object.DestroyImmediate(instance); }
        }
    }
}
