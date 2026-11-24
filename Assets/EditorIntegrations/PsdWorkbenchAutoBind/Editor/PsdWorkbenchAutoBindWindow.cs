using System;
using System.IO;
using System.Linq;
using ComponentAutoBindTool.Editor;
using PsdUiWorkbench.Presentation;
using UnityEditor;
using UnityEditor.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace PsdWorkbenchAutoBind.Editor
{
    public sealed class PsdWorkbenchAutoBindWindow : EditorWindow
    {
        [NonSerialized] private PsdPrefabExportContext _context;
        [SerializeField] private bool _exportWithScripts;
        private VisualElement _options;
        private HelpBox _previewReport;
        private HelpBox _localMessage;
        private HelpBox _serviceMessage;
        private Button _beginButton;
        private Button _retryButton;
        private Button _cancelButton;
        private string _lastServiceState;
        private TextField _prefabPathField;
        private Button _exportButton;
        private VisualElement _frameworkOptions;
        private VisualElement _visualOptions;
        private HelpBox _formReport;
        private Label _namespaceSummary;
        private readonly TextField[] _outputs = new TextField[6];
        private readonly Label[] _outputNames = new Label[6];
        private bool _renderedCreateScripts;
        private PsdWorkbenchAutoBindState State => PsdWorkbenchAutoBindState.instance;

        [MenuItem("Tools/UI/接入已有Prefab")]
        public static void OpenExistingPrefab()
        {
            var window = GetWindow<PsdWorkbenchAutoBindWindow>("PSD / AutoBind");
            window.minSize = new Vector2(680, 630);
            window._context = null;
            window._exportWithScripts = false;
            window.Show();
            window.CreateGUI();
        }

        public static void Open(PsdPrefabExportContext context)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            var window = GetWindow<PsdWorkbenchAutoBindWindow>("PSD / AutoBind");
            window.minSize = new Vector2(680, 630);
            window._exportWithScripts = true;
            if (AutoBindExistingPrefabService.HasPending)
            {
                window._context = null;
                window.State.Message = "请先完成或取消已有脚本任务，再回工作台重新发起导出；本次未开始。";
            }
            else
            {
                window._context = context;
                var state = window.State;
                state.CreateScripts = true;
                string basis = PsdPrefabBindingPreview.SemanticSuffix(context.SuggestedName, Array.Empty<int>());
                if (basis.EndsWith("View", StringComparison.Ordinal) && basis.Length > 4) basis = basis.Substring(0, basis.Length - 4);
                state.BaseName = basis;
                state.PathDefaultsInitialized = true;
                state.PrefabPathIsCustom = false;
                state.ScriptRootIsCustom = false;
                string directory = context.SuggestedPrefabDirectory ?? AutoBindViewTemplatePaths.PrefabRoot;
                state.PrefabPath = directory.TrimEnd('/') + "/" + basis + "View.prefab";
                state.ScriptRoot = AutoBindViewTemplatePaths.ScriptRoot;
                state.Message = "请确认模板名称和路径。导出后生成并挂载 View 与 AutoBind，正式绑定仍在 Inspector 完成。";
                state.ClearPreview();
            }
            window.State.Store();
            window.Show();
            window.CreateGUI();
        }

        private void OnEnable()
        {
            EditorApplication.update += RefreshServiceStatus;
        }

        private void OnDisable()
        {
            EditorApplication.update -= RefreshServiceStatus;
            // 关闭窗口只保存预览，不取消框架协调器中的编译或装配任务。
            State.Store();
        }

        private void OnFocus()
        {
            if (AutoBindExistingPrefabService.HasPending) return;
            RefreshTemplatePreview();
            RefreshPreviewReport();
            State.Store();
        }

        public void CreateGUI()
        {
            RefreshSharedSettings();
            rootVisualElement.Clear();
            rootVisualElement.AddToClassList("psd-autobind-root");
            LoadStyle();
            var scroll = new ScrollView();
            scroll.AddToClassList("psd-autobind-scroll");
            rootVisualElement.Add(scroll);
            scroll.Add(Title("PSD Workbench / AutoBind"));
            scroll.Add(new HelpBox(_exportWithScripts
                ? "导出视觉 Prefab 后生成并挂载窗口脚本；不补组件、不生成正式绑定。未提交时如遇脚本重载，请回工作台重新发起。"
                : "选择已有视觉 Prefab 后仅挂载窗口脚本，不扫描节点、不改名、不补组件。", HelpBoxMessageType.Info));

            _options = new VisualElement();
            _options.AddToClassList("psd-autobind-section");
            scroll.Add(_options);
            BuildOptions();
            BuildSummary(scroll);
            BuildTaskStatus(scroll);
            _localMessage = new HelpBox(State.Message ?? "", HelpBoxMessageType.Info);
            scroll.Add(_localMessage);
            _lastServiceState = null;
            RefreshServiceStatus();
            RefreshPreviewReport();
            RefreshTemplatePreview();
        }

        private void LoadStyle()
        {
            string scriptPath = AssetDatabase.GetAssetPath(MonoScript.FromScriptableObject(this));
            string directory = Path.GetDirectoryName(scriptPath)?.Replace('\\', '/');
            if (string.IsNullOrEmpty(directory)) return;
            var sheet = AssetDatabase.LoadAssetAtPath<StyleSheet>(directory + "/PsdWorkbenchAutoBind.uss");
            if (sheet != null && !rootVisualElement.styleSheets.Contains(sheet)) rootVisualElement.styleSheets.Add(sheet);
        }

        private void BuildOptions()
        {
            if (!_exportWithScripts)
            {
                _renderedCreateScripts = State.CreateScripts;
                var create = new Toggle("创建完整窗口脚本并仅挂载（待手动绑定）") { name = "createScripts", value = State.CreateScripts };
                create.RegisterValueChangedCallback(evt =>
                {
                    if (_renderedCreateScripts == evt.newValue) return;
                    _renderedCreateScripts = evt.newValue;
                    State.CreateScripts = evt.newValue;
                    if (!evt.newValue && !State.HasPreview && !File.Exists(State.PrefabPath))
                    {
                        State.PrefabPathIsCustom = false;
                        State.PrefabPath = AutoBindViewTemplatePaths.PrefabRoot.TrimEnd('/') + "/" + State.BaseName.Trim() + ".prefab";
                    }
                    RefreshTemplatePreview();
                    State.Store();
                    RefreshPreviewReport();
                });
                _options.Add(create);
            }

            _frameworkOptions = new VisualElement();
            _options.Add(_frameworkOptions);
            _frameworkOptions.Add(Title("创建 UI 界面模板"));
            var description = new Label("输入基础名，其余名称按固定规则生成。包含 View、Presenter、Routes、可选 Args 和待绑定占位；之后在 Inspector 手动重扫并生成正式绑定。");
            description.AddToClassList("psd-autobind-description");
            _frameworkOptions.Add(description);
            var baseName = new TextField("界面基础名") { name = "baseName", value = State.BaseName };
            baseName.RegisterValueChangedCallback(evt =>
            {
                State.BaseName = evt.newValue;
                RefreshTemplatePreview();
                State.Store();
                RefreshPreviewReport();
            });
            _frameworkOptions.Add(baseName);
            var args = new Toggle("使用 Args 传递数据") { name = "useArgs", value = State.UseArgs };
            args.RegisterValueChangedCallback(evt =>
            {
                State.UseArgs = evt.newValue;
                RefreshTemplatePreview();
                State.Store();
                RefreshPreviewReport();
            });
            _frameworkOptions.Add(args);
            _namespaceSummary = new Label { name = "namespaceSummary" };
            _namespaceSummary.AddToClassList("psd-autobind-description");
            _frameworkOptions.Add(_namespaceSummary);
            for (int index = 0; index < _outputs.Length; index++)
            {
                var name = new Label { name = "outputName" + index };
                name.AddToClassList("psd-autobind-file-name");
                _frameworkOptions.Add(name);
                _outputNames[index] = name;
                var field = new TextField { name = "output" + index, isReadOnly = true };
                field.AddToClassList("psd-autobind-output");
                _frameworkOptions.Add(field);
                _outputs[index] = field;
            }

            _visualOptions = new VisualElement();
            _options.Add(_visualOptions);
            _prefabPathField = new TextField("视觉 Prefab 路径") { name = "visualPrefabPath", value = State.PrefabPath };
            _prefabPathField.RegisterValueChangedCallback(evt =>
            {
                if (State.PrefabPath == evt.newValue) return;
                State.SelectPrefab(evt.newValue);
                State.PrefabPathIsCustom = true;
                State.Store();
                RefreshTemplatePreview();
                RefreshPreviewReport();
            });
            _visualOptions.Add(_prefabPathField);
            var visualActions = Actions();
            visualActions.Add(ActionButton("选择保存位置…", ChooseOutput));
            _visualOptions.Add(visualActions);
            var sharedPaths = Actions();
            var settings = ActionButton("路径设置", AutoBindViewTemplatePaths.OpenSettings);
            settings.name = "openSettings";
            sharedPaths.Add(settings);
            _options.Add(sharedPaths);
            _formReport = new HelpBox("", HelpBoxMessageType.Info) { name = "outputStatus" };
            _options.Add(_formReport);
            var exportActions = Actions();
            _exportButton = ActionButton("导出并挂载窗口脚本", ExportVisual);
            _exportButton.name = "exportVisual";
            exportActions.Add(_exportButton);
            _options.Add(exportActions);
            if (_exportWithScripts) return;

            var existing = new ObjectField("接入已有 Prefab") { objectType = typeof(GameObject), allowSceneObjects = false };
            if (File.Exists(State.PrefabPath)) existing.SetValueWithoutNotify(AssetDatabase.LoadAssetAtPath<GameObject>(State.PrefabPath));
            existing.RegisterValueChangedCallback(evt =>
            {
                if (evt.newValue == null) return;
                var prefab = evt.newValue as GameObject;
                string path = AssetDatabase.GetAssetPath(prefab);
                if (prefab == null || !path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                {
                    SetMessage("请选择 .prefab 资产，不接受场景对象或模型。");
                    return;
                }
                State.SelectPrefab(path);
                _context = null;
                State.PrefabPathIsCustom = true;
                State.CreateScripts = true;
                string fileName = Path.GetFileNameWithoutExtension(path);
                State.BaseName = fileName.EndsWith("View", StringComparison.Ordinal) && fileName.Length > 4
                    ? fileName.Substring(0, fileName.Length - 4) : fileName;
                State.Store();
                CreateGUI();
                Run(ReadPreview);
            });
            _options.Add(existing);
            _options.Add(ActionButton("读取已有视觉 Prefab", () => Run(ReadPreview)));
        }

        private void RefreshSharedSettings()
        {
            if (AutoBindExistingPrefabService.HasPending) return;
            if (State.CreateScripts)
                State.ApplySharedFrameworkSettings(_context?.SuggestedPrefabDirectory ?? AutoBindViewTemplatePaths.PrefabRoot,
                    AutoBindViewTemplatePaths.ScriptRoot,
                    () => AutoBindViewTemplatePaths.Namespace, false);
            else
                State.ApplyTemplatePaths(AutoBindViewTemplatePaths.PrefabRoot, AutoBindViewTemplatePaths.ScriptRoot);
        }

        internal void RefreshTemplatePreview()
        {
            RefreshSharedSettings();
            if (_frameworkOptions == null) return;
            _renderedCreateScripts = State.CreateScripts;
            rootVisualElement.Q<Toggle>("createScripts")?.SetValueWithoutNotify(State.CreateScripts);
            _frameworkOptions.EnableInClassList("psd-autobind-hidden", !State.CreateScripts);
            _visualOptions.EnableInClassList("psd-autobind-hidden", State.CreateScripts);
            _prefabPathField.SetValueWithoutNotify(State.PrefabPath);
            _prefabPathField.isReadOnly = false;
            string validation = null;
            if (State.CreateScripts)
            {
                string[] paths = null;
                try { paths = State.FrameworkOutputPaths(); }
                catch (Exception exception) { validation = exception.Message; }
                for (int index = 0; index < _outputs.Length; index++)
                {
                    bool omittedArgs = paths != null && !State.UseArgs && index == 2;
                    _outputNames[index].text = omittedArgs ? "Args 脚本（不生成）"
                        : string.IsNullOrEmpty(paths?[index]) ? "—" : Path.GetFileName(paths[index]);
                    _outputs[index].SetValueWithoutNotify(omittedArgs ? "不生成专属 Args，使用 EmptyViewArgs" : paths?[index] ?? "—");
                }
                _namespaceSummary.text = string.IsNullOrEmpty(State.ConfigurationError)
                    ? "命名空间（全局配置，只读）：" + (string.IsNullOrEmpty(State.Namespace) ? "（空）" : State.Namespace)
                    : State.ConfigurationError;
                try
                {
                    State.ValidateFrameworkSettings();
                    bool newExport = _context != null && !State.HasPreview && !AutoBindExistingPrefabService.HasPending;
                    PsdAutoBindExportValidation.ValidatePrefabPath(State.PrefabPath, State.BaseName, true, newExport);
                    if (newExport)
                        PsdAutoBindExportValidation.ValidateNewScripts(State.BaseName, State.Namespace, State.ScriptRoot, State.UseArgs);
                }
                catch (Exception exception) { validation = validation ?? exception.Message; }
            }
            _formReport.text = validation ?? (State.HasPreview ? "已选择视觉 Prefab；仅挂载脚本，不扫描名称与组件。"
                : _context == null ? "请从 Workbench 重新打开，或选择已有 Prefab。"
                : "预检通过后导出并挂载脚本；不会自动补组件或生成正式绑定。");
            _formReport.messageType = validation == null ? HelpBoxMessageType.Info : HelpBoxMessageType.Error;
            _exportButton.SetEnabled(validation == null && _context != null && !State.HasPreview &&
                !AutoBindExistingPrefabService.HasPending && !EditorApplication.isCompiling &&
                !EditorApplication.isUpdating && !EditorApplication.isPlayingOrWillChangePlaymode);
        }

        private void ChooseOutput()
        {
            if (State.CreateScripts) return;
            string fileName = Path.GetFileNameWithoutExtension(State.PrefabPath);
            string selected = EditorUtility.SaveFilePanelInProject("选择新的视觉 Prefab 路径", fileName, "prefab", "不会覆盖已有文件。", Folder(State.PrefabPath));
            if (string.IsNullOrEmpty(selected)) return;
            State.SelectPrefab(selected);
            State.PrefabPathIsCustom = true;
            State.Store();
            CreateGUI();
        }

        private void ExportVisual()
        {
            Run(() =>
            {
                AssertIdle();
                RefreshTemplatePreview();
                State.ValidateFrameworkSettings();
                if (_context == null) throw new InvalidOperationException("Workbench 导出上下文已失效，请回工作台重新发起导出。");
                string path = PsdAutoBindExportValidation.ValidatePrefabPath(State.PrefabPath, State.BaseName, true, true);
                PsdScriptOnlyAttachPipeline.ExportAndBegin(_context, new AutoBindExistingPrefabRequest
                {
                    BaseName = State.BaseName, Namespace = State.Namespace, ScriptRoot = State.ScriptRoot,
                    PrefabPath = path, UseArgs = State.UseArgs
                }, artifact =>
                {
                    State.PrefabPath = artifact.AssetPath;
                    State.PrefabPathIsCustom = true;
                    State.PreviewPath = artifact.AssetPath;
                    State.PreviewHash = artifact.FileHash;
                    State.Message = "视觉 Prefab 已成功保存；脚本失败也保留此产物，可直接重试挂载。";
                    State.Store();
                    _context = null;
                });
                State.ClearPreview();
                State.Message = "视觉 Prefab 已保留，正在编译窗口脚本；挂载后待用户手动配置组件和生成绑定。";
                State.Store();
                CreateGUI();
            });
        }

        internal void ReadPreview()
        {
            AssertIdle();
            string path = PsdAutoBindExportValidation.ValidatePrefabPath(State.PrefabPath, State.BaseName, State.CreateScripts, false);
            if (!File.Exists(path)) throw new FileNotFoundException("视觉 Prefab 尚不存在，请先成功导出或选择已有 Prefab。");
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(path);
            if (root == null || !PrefabUtility.IsPartOfPrefabAsset(root)) throw new InvalidOperationException("无法读取真实 Prefab 资产。");
            State.PrefabPath = path;
            State.PreviewPath = path;
            State.PreviewHash = PsdPrefabBindingPreview.FileHash(path);
            State.Message = "已读取视觉 Prefab；未扫描任何节点名称或组件。";
            State.Store();
            CreateGUI();
        }

        private void BuildSummary(VisualElement parent)
        {
            var section = new VisualElement();
            section.AddToClassList("psd-autobind-section");
            parent.Add(section);
            section.Add(Title("脚本挂载"));
            _previewReport = new HelpBox("", HelpBoxMessageType.Info);
            section.Add(_previewReport);
            _beginButton = ActionButton("仅挂载已有 Prefab 的窗口脚本", Begin);
            section.Add(_beginButton);
        }

        private AutoBindExistingPrefabRequest PrepareRequest(out int count)
        {
            if (!State.CreateScripts) throw new InvalidOperationException("仅视觉导出模式不会创建框架脚本。");
            RefreshTemplatePreview();
            State.ValidateFrameworkSettings();
            count = 0;
            string path = PsdAutoBindExportValidation.ValidatePrefabPath(State.PrefabPath, State.BaseName, true, false);
            if (!State.HasPreview || State.PreviewPath != path)
                throw new InvalidOperationException("请先读取已有视觉 Prefab。");
            PsdPrefabBindingPreview.AssertUnchanged(path, State.PreviewHash);
            PsdAutoBindExportValidation.ValidateNewScripts(State.BaseName, State.Namespace, State.ScriptRoot, State.UseArgs);
            var request = new AutoBindExistingPrefabRequest
            {
                BaseName = State.BaseName.Trim(),
                Namespace = (State.Namespace ?? "").Trim(),
                ScriptRoot = PsdAutoBindExportValidation.ValidateScriptRoot(State.ScriptRoot),
                PrefabPath = path,
                UseArgs = State.UseArgs,
                Mode = AutoBindExistingPrefabMode.OnlyAttach
            };
            AutoBindExistingPrefabService.Validate(request);
            return request;
        }

        private void RefreshPreviewReport()
        {
            if (_previewReport == null || _beginButton == null) return;
            if (_context != null && !State.HasPreview)
            {
                _previewReport.text = "窗口脚本挂载后仍须手动补齐组件，并在 Inspector 生成正式绑定。";
                _previewReport.messageType = HelpBoxMessageType.Info;
                _beginButton.SetEnabled(false);
                return;
            }
            _beginButton.SetEnabled(false);
            if (AutoBindExistingPrefabService.HasPending)
            {
                _previewReport.text = "已有正式生成任务；请查看下方阶段与编译报告。关闭窗口不会取消任务。";
                _previewReport.messageType = HelpBoxMessageType.Info;
                return;
            }
            try
            {
                var request = PrepareRequest(out int count);
                _previewReport.text = "脚本路径及环境预检通过；挂载完成后仍为待绑定，需用户在 Inspector 手动扫描和生成。";
                _previewReport.messageType = HelpBoxMessageType.Info;
                _beginButton.SetEnabled(_context == null && !EditorApplication.isCompiling && !EditorApplication.isPlayingOrWillChangePlaymode);
            }
            catch (Exception exception)
            {
                _previewReport.text = exception.Message;
                _previewReport.messageType = State.HasPreview && State.CreateScripts ? HelpBoxMessageType.Error : HelpBoxMessageType.Info;
            }
        }

        private void Begin()
        {
            Run(() =>
            {
                AssertIdle();
                var request = PrepareRequest(out int count);
                PsdPrefabBindingPreview.AssertUnchanged(request.PrefabPath, State.PreviewHash);
                PsdScriptOnlyAttachPipeline.Start(request);
                State.ClearPreview();
                State.Message = "已提交仅挂载任务；视觉 Prefab 保留，编译挂载完成后请手动生成绑定。";
                State.Store();
                CreateGUI();
            });
        }

        private void BuildTaskStatus(VisualElement parent)
        {
            var section = new VisualElement();
            section.AddToClassList("psd-autobind-section");
            parent.Add(section);
            section.Add(Title("脚本编译 / 仅挂载 / 待手动绑定"));
            _serviceMessage = new HelpBox("", HelpBoxMessageType.Info);
            section.Add(_serviceMessage);
            var actions = Actions();
            _retryButton = ActionButton("重试脚本任务", () => Run(() =>
            {
                AutoBindExistingPrefabService.Retry();
                CreateGUI();
            }));
            _cancelButton = ActionButton("取消脚本任务（保留视觉）", () => Run(() =>
            {
                AutoBindExistingPrefabService.Cancel();
                State.ClearPreview();
                State.Message = "已取消脚本任务；视觉 Prefab 保留，未修改的自有脚本按服务规则清理。";
                State.Store();
                CreateGUI();
            }));
            actions.Add(_retryButton);
            actions.Add(_cancelButton);
            actions.Add(ActionButton("打开视觉 Prefab", () => OpenAsset(State.PrefabPath)));
            actions.Add(ActionButton("定位脚本产物", OpenScripts));
            section.Add(actions);
        }

        private void RefreshServiceStatus()
        {
            if (_serviceMessage == null) return;
            string signature = AutoBindExistingPrefabService.Phase + "\n" + AutoBindExistingPrefabService.Message + "\n" +
                AutoBindExistingPrefabService.HasPending + "\n" + AutoBindExistingPrefabService.IsBusy + "\n" + EditorApplication.isCompiling;
            if (signature == _lastServiceState) return;
            _lastServiceState = signature;
            _serviceMessage.text = "阶段：" + AutoBindExistingPrefabService.Phase + "\n" + AutoBindExistingPrefabService.Message +
                    (EditorApplication.isCompiling ? "\nUnity 正在编译脚本…" : "");
            bool pending = AutoBindExistingPrefabService.HasPending;
            _serviceMessage.messageType = pending && !AutoBindExistingPrefabService.IsBusy ? HelpBoxMessageType.Warning : HelpBoxMessageType.Info;
            _options?.SetEnabled(!pending);
            _retryButton?.SetEnabled(pending && !AutoBindExistingPrefabService.IsBusy && !EditorApplication.isCompiling);
            _cancelButton?.SetEnabled(pending && !EditorApplication.isCompiling);
            RefreshTemplatePreview();
            RefreshPreviewReport();
        }

        private static void AssertIdle()
        {
            if (AutoBindExistingPrefabService.HasPending) throw new InvalidOperationException("已有 AutoBind 任务，请先重试或取消。");
            if (EditorApplication.isCompiling || EditorApplication.isUpdating) throw new InvalidOperationException("Unity 正在编译或导入，请等待完成。");
            if (EditorApplication.isPlayingOrWillChangePlaymode) throw new InvalidOperationException("请退出播放模式后操作。");
        }

        private void OpenScripts()
        {
            Run(() =>
            {
                string directory = PsdAutoBindExportValidation.ValidateScriptRoot(State.ScriptRoot) + "/" + PsdAutoBindExportValidation.ValidateBaseName(State.BaseName);
                string file = directory + "/" + State.BaseName + "View.cs";
                var asset = AssetDatabase.LoadMainAssetAtPath(file);
                if (asset != null) { EditorGUIUtility.PingObject(asset); AssetDatabase.OpenAsset(asset); }
                else if (Directory.Exists(directory)) EditorUtility.RevealInFinder(Path.GetFullPath(directory));
                else throw new InvalidOperationException("脚本产物尚未创建。");
            });
        }

        private void OpenAsset(string path)
        {
            Run(() =>
            {
                var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (asset == null) throw new InvalidOperationException("视觉 Prefab 尚不存在。");
                EditorGUIUtility.PingObject(asset);
                AssetDatabase.OpenAsset(asset);
            });
        }

        private void Run(Action action)
        {
            try { action(); }
            catch (Exception exception) { SetMessage(exception.Message); }
        }

        private void SetMessage(string message)
        {
            State.Message = message;
            State.Store();
            if (_localMessage != null)
            {
                _localMessage.text = message;
                _localMessage.messageType = HelpBoxMessageType.Warning;
            }
        }

        private static string Folder(string path)
        {
            string directory = Path.GetDirectoryName(path ?? "");
            return string.IsNullOrEmpty(directory) ? "Assets" : directory.Replace('\\', '/');
        }

        private static Label Title(string text)
        {
            var label = new Label(text);
            label.AddToClassList("psd-autobind-title");
            return label;
        }

        private static VisualElement Actions()
        {
            var element = new VisualElement();
            element.AddToClassList("psd-autobind-actions");
            return element;
        }

        private static Button ActionButton(string text, Action clicked)
        {
            return new Button(clicked) { text = text };
        }

    }
}
