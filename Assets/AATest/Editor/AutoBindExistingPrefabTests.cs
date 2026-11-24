using System;
using System.IO;
using System.Linq;
using ComponentAutoBindTool.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace ComponentAutoBindTool.Tests
{
    public sealed class AutoBindExistingPrefabTests
    {
        private const string StatePath = "Library/ComponentAutoBindTool/ExistingPrefabTask.asset";
        private string _root;
        private string _state;
        private byte[] _persistedState;
        private AutoBindExistingPrefabTask _job;

        [SetUp]
        public void SetUp()
        {
            _job = null;
            if (AutoBindExistingPrefabService.HasPending || AutoBindViewTemplateCreation.instance.HasPending || AutoBindViewTemplateDeletion.instance.IsBusy)
                Assert.Ignore("已有真实任务，不改变其状态。");
            _job = AutoBindExistingPrefabTask.instance;
            _state = EditorJsonUtility.ToJson(_job);
            _persistedState = File.Exists(StatePath) ? File.ReadAllBytes(StatePath) : null;
            _root = "Assets/AATest/ExistingPrefabTests/R" + Guid.NewGuid().ToString("N");
            AssetDatabase.DisallowAutoRefresh();
            Directory.CreateDirectory(_root);
        }

        [TearDown]
        public void TearDown()
        {
            if (_job == null) return;
            EditorJsonUtility.FromJsonOverwrite(_state, _job);
            if (_persistedState == null) { if (File.Exists(StatePath)) File.Delete(StatePath); }
            else File.WriteAllBytes(StatePath, _persistedState);
            FileUtil.DeleteFileOrDirectory(_root);
            FileUtil.DeleteFileOrDirectory(_root + ".meta");
            AssetDatabase.AllowAutoRefresh();
        }

        private AutoBindExistingPrefabRequest CreateRequest()
        {
            var root = new GameObject("原始窗口", typeof(RectTransform), typeof(Canvas));
            try
            {
                root.GetComponent<Canvas>().sortingOrder = 17;
                var child = new GameObject("原始按钮", typeof(RectTransform), typeof(Image), typeof(Button));
                child.transform.SetParent(root.transform, false);
                child.GetComponent<Image>().color = new Color(0.2f, 0.3f, 0.4f, 0.5f);
                PrefabUtility.SaveAsPrefabAsset(root, _root + "/InventoryView.prefab");
            }
            finally { Object.DestroyImmediate(root); }
            return new AutoBindExistingPrefabRequest
            {
                BaseName = "Inventory", Namespace = "ExistingPrefabTests.R" + Guid.NewGuid().ToString("N"),
                ScriptRoot = _root + "/Scripts", PrefabPath = _root + "/InventoryView.prefab",
                Renames = { new AutoBindPrefabNodeRename { ChildIndices = new[] { 0 }, Name = "Btn_Confirm" } }
            };
        }

        [Test]
        public void PreparationCanRunBeforeVisualExistsWithoutCreatingAssetsOrTask()
        {
            var request = new AutoBindExistingPrefabRequest
            {
                BaseName = "Inventory", Namespace = "PreparationTests",
                ScriptRoot = _root + "/Scripts", PrefabPath = _root + "/InventoryView.prefab"
            };
            AutoBindExistingPrefabService.ValidatePreparation(request);
            Assert.That(Directory.GetFiles(_root, "*", SearchOption.AllDirectories), Is.Empty);
            Assert.That(Directory.Exists(request.ScriptRoot), Is.False);
            Assert.That(AutoBindExistingPrefabService.HasPending, Is.False);
            Assert.Throws<ArgumentException>(() => AutoBindExistingPrefabService.Validate(request));
            Assert.That(File.Exists(request.PrefabPath), Is.False);
        }

        [Test]
        public void PreparationRejectsPrefabStageBeforeAnyTargetAssetIsWritten()
        {
            if (UnityEditor.SceneManagement.PrefabStageUtility.GetCurrentPrefabStage() != null)
                Assert.Ignore("保留用户正在编辑的 Prefab。");
            var source = CreateRequest();
            var request = new AutoBindExistingPrefabRequest
            {
                BaseName = "OtherInventory", Namespace = "PreparationTests",
                ScriptRoot = _root + "/OtherScripts", PrefabPath = _root + "/OtherInventoryView.prefab"
            };
            string hash = AutoBindExistingPrefabTask.Hash(source.PrefabPath);
            try
            {
                UnityEditor.SceneManagement.PrefabStageUtility.OpenPrefab(source.PrefabPath);
                var error = Assert.Throws<InvalidOperationException>(() => AutoBindExistingPrefabService.ValidatePreparation(request));
                Assert.That(error.Message, Does.Contain("Prefab"));
                Assert.That(File.Exists(request.PrefabPath), Is.False);
                Assert.That(Directory.Exists(request.ScriptRoot), Is.False);
                Assert.That(AutoBindExistingPrefabTask.Hash(source.PrefabPath), Is.EqualTo(hash));
                Assert.That(AutoBindExistingPrefabService.HasPending, Is.False);
            }
            finally { UnityEditor.SceneManagement.StageUtility.GoToMainStage(); }
        }

        [Test]
        public void PreparationProtectsCompanionMetaBeforeVisualExists()
        {
            var request = new AutoBindExistingPrefabRequest
            {
                BaseName = "Inventory", Namespace = "PreparationTests",
                ScriptRoot = _root + "/Scripts", PrefabPath = _root + "/InventoryView.prefab"
            };
            string directory = request.ScriptRoot + "/Inventory";
            Directory.CreateDirectory(directory);
            string path = directory + "/InventoryPresenter.cs.meta";
            File.WriteAllText(path, "existing metadata");
            Assert.Throws<IOException>(() => AutoBindExistingPrefabService.ValidatePreparation(request));
            Assert.That(File.ReadAllText(path), Is.EqualTo("existing metadata"));
            Assert.That(File.Exists(request.PrefabPath), Is.False);
            Assert.That(Directory.GetFiles(directory), Has.Length.EqualTo(1));
        }

        [Test]
        public void ValidPreviewUsesActualPrefabComponentsWithoutWritingOrRenamingOriginal()
        {
            var request = CreateRequest();
            string hash = AutoBindExistingPrefabTask.Hash(request.PrefabPath);
            string meta = AutoBindExistingPrefabTask.Hash(request.PrefabPath + ".meta");
            string rootName = AssetDatabase.LoadAssetAtPath<GameObject>(request.PrefabPath).name;
            Assert.DoesNotThrow(() => AutoBindExistingPrefabService.Validate(request));
            Assert.That(AutoBindExistingPrefabTask.Hash(request.PrefabPath), Is.EqualTo(hash));
            Assert.That(AutoBindExistingPrefabTask.Hash(request.PrefabPath + ".meta"), Is.EqualTo(meta));
            Assert.That(Directory.Exists(request.ScriptRoot), Is.False);
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(request.PrefabPath);
            Assert.That(prefab.name, Is.EqualTo(rootName));
            Assert.That(prefab.transform.GetChild(0).name, Is.EqualTo("原始按钮"));
            Assert.That(prefab.GetComponent<Core.ComponentAutoBindTool>(), Is.Null);
        }

        [TestCase("class")]
        [TestCase("../Escape")]
        [TestCase("InventoryView")]
        public void InvalidBeginDoesNotWriteAnyScriptOrChangePrefab(string basis)
        {
            var request = CreateRequest();
            request.BaseName = basis;
            string hash = AutoBindExistingPrefabTask.Hash(request.PrefabPath);
            Assert.Throws<ArgumentException>(() => AutoBindExistingPrefabService.Begin(request));
            Assert.That(Directory.Exists(request.ScriptRoot), Is.False);
            Assert.That(AutoBindExistingPrefabTask.Hash(request.PrefabPath), Is.EqualTo(hash));
            Assert.That(AutoBindExistingPrefabService.HasPending, Is.False);
        }

        [TestCase("Unknown_Button")]
        [TestCase("Txt_Button")]
        [TestCase("Btn_Bad-Name")]
        public void InvalidPrefixMissingComponentOrSuffixIsReportedBeforeWrites(string name)
        {
            var request = CreateRequest();
            request.Renames[0].Name = name;
            Assert.Throws<ArgumentException>(() => AutoBindExistingPrefabService.Begin(request));
            Assert.That(Directory.Exists(request.ScriptRoot), Is.False);
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(request.PrefabPath).transform.GetChild(0).name, Is.EqualTo("原始按钮"));
        }

        [Test]
        public void ChildIndicesAreExactAndDuplicateOrRootRenamesAreRejected()
        {
            var request = CreateRequest();
            request.Renames[0].ChildIndices = new[] { 1 };
            Assert.Throws<ArgumentException>(() => AutoBindExistingPrefabService.Validate(request));
            request.Renames[0].ChildIndices = Array.Empty<int>();
            Assert.Throws<ArgumentException>(() => AutoBindExistingPrefabService.Validate(request));
            request.Renames[0].ChildIndices = new[] { 0 };
            request.Renames.Add(new AutoBindPrefabNodeRename { ChildIndices = new[] { 0 }, Name = "Img_Other" });
            Assert.Throws<ArgumentException>(() => AutoBindExistingPrefabService.Validate(request));
            Assert.That(Directory.Exists(request.ScriptRoot), Is.False);
        }

        [Test]
        public void ScriptAndOrphanMetaCollisionsNeverOverwriteExistingFiles()
        {
            var request = CreateRequest();
            string folder = request.ScriptRoot + "/Inventory";
            Directory.CreateDirectory(folder);
            string conflict = folder + "/InventoryRoutes.cs.meta";
            File.WriteAllText(conflict, "已有元数据");
            Assert.Throws<IOException>(() => AutoBindExistingPrefabService.Begin(request));
            Assert.That(File.ReadAllText(conflict), Is.EqualTo("已有元数据"));
            Assert.That(Directory.GetFiles(folder).Length, Is.EqualTo(1));
        }

        [Test]
        public void CompilerErrorStopsWaitingStateWithoutNeedingDomainReload()
        {
            SetPhase(AutoBindExistingPrefabPhase.HostCompilation);
            _job.CompilationStarted();
            _job.AssemblyFinished(new[] { new CompilerMessage { type = CompilerMessageType.Error, file = "External.cs", line = 9, message = "测试编译失败" } });
            _job.CompilationFinished();
            Assert.That(AutoBindExistingPrefabService.Phase, Is.EqualTo("Failed"));
            Assert.That(AutoBindExistingPrefabService.Message, Does.Contain("External.cs:9").And.Contain("测试编译失败"));
            Assert.That(AutoBindExistingPrefabService.IsBusy, Is.False);
            Assert.That(AutoBindExistingPrefabService.HasPending, Is.True);
        }

        [Test]
        public void SuccessfulCompilationCanRecognizeHostWithoutReloadNotification()
        {
            Type host = typeof(global::ComponentAutoBindTool.Tests.AssemblyHosts.AssemblyWindowHost);
            Assert.That(AutoBindExistingPrefabTask.IsCompiledPhaseReady(host, null, null, AutoBindExistingPrefabPhase.HostCompilation, null), Is.True);
            Assert.That(AutoBindExistingPrefabTask.IsCompiledPhaseReady(null, null, null, AutoBindExistingPrefabPhase.HostCompilation, null), Is.False);
            Assert.That(AutoBindExistingPrefabTask.IsCompiledPhaseReady(host, null, null, AutoBindExistingPrefabPhase.HostCompilation,
                host.Assembly.ManifestModule.ModuleVersionId.ToString()), Is.True);
        }

        [Test]
        public void FinalCompilationRejectsSkeletonOldModuleAndMismatchedPresenterArgs()
        {
            Type skeleton = typeof(global::ComponentAutoBindTool.Tests.AssemblyHosts.AssemblyWindowHost);
            Assert.That(AutoBindExistingPrefabTask.IsCompiledPhaseReady(skeleton, null, null, AutoBindExistingPrefabPhase.FinalCompilation, null), Is.False);
            Type host = typeof(global::ComponentAutoBindTool.AutoBindTest);
            Type presenter = typeof(global::ComponentAutoBindTool.Example.AutoBindTestPresenter);
            Type args = typeof(global::ComponentAutoBindTool.Example.LabOpenArgs);
            string currentVersion = host.Assembly.ManifestModule.ModuleVersionId.ToString();
            Assert.That(AutoBindExistingPrefabTask.IsCompiledPhaseReady(host, presenter, args, AutoBindExistingPrefabPhase.FinalCompilation, currentVersion), Is.False);
            Assert.That(AutoBindExistingPrefabTask.IsCompiledPhaseReady(host, presenter, args, AutoBindExistingPrefabPhase.FinalCompilation, "旧轮模块"), Is.True);
            Assert.That(AutoBindExistingPrefabTask.IsCompiledPhaseReady(host, null, args, AutoBindExistingPrefabPhase.FinalCompilation, "旧轮模块"), Is.False);
            Assert.That(AutoBindExistingPrefabTask.IsCompiledPhaseReady(host, presenter, typeof(global::ComponentAutoBindTool.ViewCore.EmptyViewArgs),
                AutoBindExistingPrefabPhase.FinalCompilation, "旧轮模块"), Is.False);
        }

        [Test]
        public void ExternalPrefabHashChangeStopsBeforeUsingStableIndices()
        {
            var request = CreateRequest();
            var definition = AutoBindViewTemplateDefinition.Create(request.BaseName, _root, request.ScriptRoot, request.Namespace);
            var data = new SerializedObject(_job);
            data.FindProperty("_prefabHash").stringValue = AutoBindExistingPrefabTask.Hash(request.PrefabPath);
            data.FindProperty("_metaHash").stringValue = AutoBindExistingPrefabTask.Hash(request.PrefabPath + ".meta");
            data.FindProperty("_guid").stringValue = AssetDatabase.AssetPathToGUID(request.PrefabPath);
            data.FindProperty("_definition").FindPropertyRelative("BaseName").stringValue = definition.BaseName;
            data.FindProperty("_definition").FindPropertyRelative("Namespace").stringValue = definition.Namespace;
            data.FindProperty("_definition").FindPropertyRelative("ScriptDirectory").stringValue = definition.ScriptDirectory;
            data.FindProperty("_definition").FindPropertyRelative("PrefabPath").stringValue = definition.PrefabPath;
            data.ApplyModifiedPropertiesWithoutUndo();
            File.AppendAllText(request.PrefabPath, "\n# 外部视觉改动\n");
            string external = AutoBindExistingPrefabTask.Hash(request.PrefabPath);
            SetPhase(AutoBindExistingPrefabPhase.HostCompilation);
            _job.Reloaded();
            _job.Tick();
            Assert.That(AutoBindExistingPrefabService.Phase, Is.EqualTo("Failed"));
            Assert.That(AutoBindExistingPrefabService.Message, Does.Contain("外部修改"));
            AutoBindExistingPrefabService.Retry();
            Assert.That(AutoBindExistingPrefabService.Phase, Is.EqualTo("Failed"));
            Assert.That(AutoBindExistingPrefabService.Message, Does.Contain("外部修改"));
            AutoBindExistingPrefabService.Cancel();
            Assert.That(AutoBindExistingPrefabTask.Hash(request.PrefabPath), Is.EqualTo(external));
            Assert.That(Directory.Exists(request.ScriptRoot), Is.False);
        }

        [Test]
        public void CancelWithOneUserModifiedScriptPreservesTheEntireOwnedGroupAndVisuals()
        {
            var request = CreateRequest();
            string originalHash = AutoBindExistingPrefabTask.Hash(request.PrefabPath);
            string metaHash = AutoBindExistingPrefabTask.Hash(request.PrefabPath + ".meta");
            string safe = _root + "/Safe.cs.txt";
            string changed = _root + "/Changed.cs.txt";
            string external = _root + "/External.cs.txt";
            File.WriteAllText(safe, "本任务创建");
            File.WriteAllText(changed, "本任务创建");
            File.WriteAllText(external, "已有文件，不能删除");
            var data = new SerializedObject(_job);
            var files = data.FindProperty("_files");
            files.arraySize = 2;
            for (int i = 0; i < 2; i++)
            {
                string path = i == 0 ? safe : changed;
                var file = files.GetArrayElementAtIndex(i);
                file.FindPropertyRelative("Path").stringValue = path;
                file.FindPropertyRelative("Hash").stringValue = AutoBindExistingPrefabTask.Hash(path);
                file.FindPropertyRelative("MetaHash").stringValue = null;
            }
            data.ApplyModifiedPropertiesWithoutUndo();
            File.AppendAllText(changed, "，用户已改");
            SetPhase(AutoBindExistingPrefabPhase.Failed);
            AutoBindExistingPrefabService.Cancel();
            Assert.That(AutoBindExistingPrefabService.Phase, Is.EqualTo("Cancelled"));
            Assert.That(File.ReadAllText(safe), Is.EqualTo("本任务创建"));
            Assert.That(File.ReadAllText(changed), Does.Contain("用户已改"));
            Assert.That(File.ReadAllText(external), Is.EqualTo("已有文件，不能删除"));
            Assert.That(AutoBindExistingPrefabTask.Hash(request.PrefabPath), Is.EqualTo(originalHash));
            Assert.That(AutoBindExistingPrefabTask.Hash(request.PrefabPath + ".meta"), Is.EqualTo(metaHash));
            Assert.That(AutoBindExistingPrefabService.Message, Does.Contain("整组保留"));
            Assert.That(new SerializedObject(_job).FindProperty("_files").arraySize, Is.EqualTo(2));
        }

        [Test]
        public void CancelWithoutUserChangesDeletesOnlyOwnedGroupAndKeepsExternalFiles()
        {
            var request = CreateRequest();
            string original = AutoBindExistingPrefabTask.Hash(request.PrefabPath);
            string owned = _root + "/Owned.cs.txt";
            string external = _root + "/External.cs.txt";
            File.WriteAllText(owned, "本任务创建");
            File.WriteAllText(external, "已有文件");
            SetOwnedFiles(owned);
            SetPhase(AutoBindExistingPrefabPhase.Failed);
            AutoBindExistingPrefabService.Cancel();
            Assert.That(File.Exists(owned), Is.False);
            Assert.That(File.ReadAllText(external), Is.EqualTo("已有文件"));
            Assert.That(AutoBindExistingPrefabTask.Hash(request.PrefabPath), Is.EqualTo(original));
        }

        [Test]
        public void MissingTmpReferenceIsRejectedUsingActualPrefabBindingBeforeAnyScriptIsWritten()
        {
            var request = CreateRequest();
            var prefab = PrefabUtility.LoadPrefabContents(request.PrefabPath);
            try
            {
                var text = new GameObject("原始文字", typeof(RectTransform), typeof(TMPro.TextMeshProUGUI));
                text.transform.SetParent(prefab.transform, false);
                PrefabUtility.SaveAsPrefabAsset(prefab, request.PrefabPath);
            }
            finally { PrefabUtility.UnloadPrefabContents(prefab); }
            request.Renames.Clear();
            request.Renames.Add(new AutoBindPrefabNodeRename { ChildIndices = new[] { 1 }, Name = "TMTxt_Title" });
            request.ScriptRoot = "Assets/AATest/Fixtures/AssemblyHosts/NotWritten" + Guid.NewGuid().ToString("N");
            string original = AutoBindExistingPrefabTask.Hash(request.PrefabPath);
            var error = Assert.Throws<ArgumentException>(() => AutoBindExistingPrefabService.Begin(request));
            Assert.That(error.Message, Does.Contain("Unity.TextMeshPro").And.Contain("缺少"));
            Assert.That(Directory.Exists(request.ScriptRoot), Is.False);
            Assert.That(AutoBindExistingPrefabTask.Hash(request.PrefabPath), Is.EqualTo(original));
        }

        [Test]
        public void DefaultAssemblyAutoReferencesAllowTmpButInvisibleTypesAreRejected()
        {
            string script = _root + "/UnusedView.cs";
            Assert.DoesNotThrow(() => AutoBindViewTemplateDefinition.ValidateBindingTypes(script, new[] { typeof(TMPro.TextMeshProUGUI) }));
            var error = Assert.Throws<ArgumentException>(() => AutoBindViewTemplateDefinition.ValidateBindingTypes(script, new[] { typeof(InvisibleComponent) }));
            Assert.That(error.Message, Does.Contain("不可被生成代码公开引用"));
        }

        [TestCase("Btn_MissingButton")]
        [TestCase("Unknown_Bad-Name")]
        public void OnlyAttachIgnoresNodeNamingMissingComponentsAndLegacyRenames(string name)
        {
            var request = CreateRequest();
            var contents = PrefabUtility.LoadPrefabContents(request.PrefabPath);
            try
            {
                var child = contents.transform.GetChild(0);
                if (contents.GetComponent<GraphicRaycaster>() == null) contents.AddComponent<GraphicRaycaster>();
                child.name = name;
                Object.DestroyImmediate(child.GetComponent<Button>());
                PrefabUtility.SaveAsPrefabAsset(contents, request.PrefabPath);
            }
            finally { PrefabUtility.UnloadPrefabContents(contents); }
            request.Renames[0].ChildIndices = new[] { 999 };
            request.Renames[0].Name = "非法/旧用途改名";
            string hash = AutoBindExistingPrefabTask.Hash(request.PrefabPath);
            Assert.That(request.Mode, Is.EqualTo(AutoBindExistingPrefabMode.Auto));
            Assert.Throws<ArgumentException>(() => AutoBindExistingPrefabService.Validate(request));
            request.Mode = AutoBindExistingPrefabMode.OnlyAttach;
            Assert.DoesNotThrow(() => AutoBindExistingPrefabService.Validate(request));
            Assert.That(AutoBindExistingPrefabTask.Hash(request.PrefabPath), Is.EqualTo(hash));
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(request.PrefabPath).GetComponentsInChildren<Button>(true), Is.Empty);
            Assert.That(Directory.Exists(request.ScriptRoot), Is.False);
            Assert.That(AutoBindExistingPrefabService.HasPending, Is.False);
        }

        [TestCase(true)]
        [TestCase(false)]
        public void OnlyAttachInitialBatchIsCompleteAndOwnsExactlyOnePendingBindingDeclaration(bool args)
        {
            var request = CreateRequest();
            request.Mode = AutoBindExistingPrefabMode.OnlyAttach;
            request.UseArgs = args;
            // 与 Begin 使用同一请求克隆方式；不通过 EditorJsonUtility 伪造单例的嵌套字段。
            request = JsonUtility.FromJson<AutoBindExistingPrefabRequest>(JsonUtility.ToJson(request));
            Assert.That(request.Mode, Is.EqualTo(AutoBindExistingPrefabMode.OnlyAttach));
            Assert.That(request.UseArgs, Is.EqualTo(args));
            var definition = AutoBindViewTemplateDefinition.Create(request.BaseName, _root, request.ScriptRoot, request.Namespace, request.UseArgs);
            var sources = AutoBindExistingPrefabTask.BuildInitialSources(definition, request.Mode)
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            Assert.That(sources.Count, Is.EqualTo(args ? 5 : 4));
            Assert.That(sources[definition.ViewPath], Does.Contain("RegisterWindow<").And.Contain("AutoBindCodeBesideHost"));
            Assert.That(sources[definition.ViewPath], Does.Not.Contain("class UIView").And.Not.Contain("private UIView _view"));
            Assert.That(sources[definition.PresenterPath], Does.Contain("WindowPresenterBase<"));
            string pending = sources[definition.BindingPath];
            Assert.That(pending, Does.Contain("// AutoBind pending:").And.Contain(".IsAutoBound => false"));
            Assert.That(pending, Does.Contain("待绑定").And.Contain("throw new global::System.InvalidOperationException"));
            Assert.That(pending, Does.Not.Contain("GetBindComponent").And.Not.Contain("_view =").And.Not.Contain("GetGeneratedUIView"));
            Assert.That(pending.Split(new[] { "class UIView" }, StringSplitOptions.None).Length, Is.EqualTo(2));
            Assert.That(pending.Split(new[] { "private UIView _view" }, StringSplitOptions.None).Length, Is.EqualTo(2));
            Assert.That(Directory.Exists(request.ScriptRoot), Is.False);
        }

        [Test]
        public void OriginalAutomaticTemplateDoesNotAcquireOnlyAttachPathOrPendingBehavior()
        {
            var definition = AutoBindViewTemplateDefinition.Create("Inventory", _root, _root + "/Scripts", "Auto.Compatible");
            Assert.That(definition.ViewSource(false), Does.Not.Contain("AutoBindCodeBesideHost").And.Not.Contain("RegisterWindow<"));
            Assert.That(definition.ViewSource(true), Does.Contain("RegisterWindow<").And.Not.Contain("AutoBindCodeBesideHost"));
            Assert.That(new AutoBindExistingPrefabRequest().Mode, Is.EqualTo(AutoBindExistingPrefabMode.Auto));
            var initial = AutoBindExistingPrefabTask.BuildInitialSources(definition, AutoBindExistingPrefabMode.Auto)
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            Assert.That(initial.Count, Is.EqualTo(3));
            Assert.That(initial.ContainsKey(definition.BindingPath), Is.False);
            Assert.That(initial.ContainsKey(definition.PresenterPath), Is.False);
        }

        [Test]
        public void OnlyAttachExplainsMissingRootVisualPrerequisitesInsteadOfAddingThem()
        {
            var request = CreateRequest();
            string hash = AutoBindExistingPrefabTask.Hash(request.PrefabPath);
            Assert.DoesNotThrow(() => AutoBindExistingPrefabService.Validate(request));
            request.Mode = AutoBindExistingPrefabMode.OnlyAttach;
            var error = Assert.Throws<ArgumentException>(() => AutoBindExistingPrefabService.Validate(request));
            Assert.That(error.Message, Does.Contain("GraphicRaycaster").And.Contain("不会自动补充"));
            Assert.That(AutoBindExistingPrefabTask.Hash(request.PrefabPath), Is.EqualTo(hash));
            Assert.That(AssetDatabase.LoadAssetAtPath<GameObject>(request.PrefabPath).GetComponent<GraphicRaycaster>(), Is.Null);
            Assert.That(Directory.Exists(request.ScriptRoot), Is.False);
        }

        private sealed class InvisibleComponent : MonoBehaviour { }

        private void SetOwnedFiles(params string[] paths)
        {
            var data = new SerializedObject(_job);
            var files = data.FindProperty("_files");
            files.arraySize = paths.Length;
            for (int i = 0; i < paths.Length; i++)
            {
                var file = files.GetArrayElementAtIndex(i);
                file.FindPropertyRelative("Path").stringValue = paths[i];
                file.FindPropertyRelative("Hash").stringValue = AutoBindExistingPrefabTask.Hash(paths[i]);
                file.FindPropertyRelative("MetaHash").stringValue = File.Exists(paths[i] + ".meta") ? AutoBindExistingPrefabTask.Hash(paths[i] + ".meta") : "";
            }
            data.ApplyModifiedPropertiesWithoutUndo();
        }

        [Test]
        public void PendingAttachBlocksOriginalTemplateAndDeletionEntrypoints()
        {
            SetPhase(AutoBindExistingPrefabPhase.Failed);
            Assert.That(AutoBindViewTemplateCreation.BlockReason(), Does.Contain("Prefab 接入任务"));
            Assert.That(AutoBindViewTemplateDeletion.BlockReason(), Does.Contain("Prefab 接入任务"));
        }

        private void SetPhase(AutoBindExistingPrefabPhase phase)
        {
            var data = new SerializedObject(_job);
            data.FindProperty("_phase").enumValueIndex = (int)phase;
            data.FindProperty("_resumePhase").enumValueIndex = (int)AutoBindExistingPrefabPhase.HostCompilation;
            data.FindProperty("_reloaded").boolValue = false;
            data.ApplyModifiedPropertiesWithoutUndo();
        }
    }
}
