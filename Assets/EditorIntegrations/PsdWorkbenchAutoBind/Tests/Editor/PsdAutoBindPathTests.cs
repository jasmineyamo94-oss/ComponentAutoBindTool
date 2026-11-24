using System;
using System.IO;
using ComponentAutoBindTool.Editor;
using NUnit.Framework;
using PsdWorkbenchAutoBind.Editor;
using PsdUiWorkbench.Presentation;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace PsdWorkbenchAutoBind.Tests
{
    public sealed class PsdAutoBindPathTests
    {
        private PsdWorkbenchAutoBindState _state;
        private string _snapshot;
        private string _configurationError;
        private PsdWorkbenchAutoBindWindow _window;

        [SetUp]
        public void SetUp()
        {
            _state = PsdWorkbenchAutoBindState.instance;
            _snapshot = EditorJsonUtility.ToJson(_state);
            _configurationError = _state.ConfigurationError;
            _state.ConfigurationError = null;
            _state.BaseName = "LevelMenu";
            _state.CreateScripts = true;
            _state.PrefabPath = "Assets/LevelMenuView.prefab";
            _state.ScriptRoot = "Assets/AAGame/Scripts/UI";
            _state.ClearPreview();
            _state.PathDefaultsInitialized = false;
            _state.PrefabPathIsCustom = false;
            _state.ScriptRootIsCustom = false;
        }

        [TearDown]
        public void TearDown()
        {
            EditorJsonUtility.FromJsonOverwrite(_snapshot, _state);
            _state.ConfigurationError = _configurationError;
            if (_window != null) UnityEngine.Object.DestroyImmediate(_window);
        }

        [TestCase("class")]
        [TestCase("__arglist")]
        [TestCase("1Inventory")]
        [TestCase("Inventory-Menu")]
        [TestCase("界面")]
        public void IdentifierValidationStillRejectsKeywordsAndNonAsciiOrInvalidNames(string name)
        {
            Assert.That(PsdPrefabBindingPreview.IsIdentifier(name), Is.False);
            Assert.Throws<ArgumentException>(() => PsdAutoBindExportValidation.ValidateBaseName(name));
            Assert.Throws<ArgumentException>(() => PsdAutoBindExportValidation.ValidateNamespace("Game." + name));
        }

        [Test]
        public void LegacyDefaultFollowsSharedRootsAndLaterSettingsChanges()
        {
            _state.ApplyTemplatePaths("Assets/Shared/Prefabs", "Assets/Shared/Scripts");
            Assert.That(_state.PrefabPath, Is.EqualTo("Assets/Shared/Prefabs/LevelMenuView.prefab"));
            Assert.That(_state.ScriptRoot, Is.EqualTo("Assets/Shared/Scripts"));
            _state.ApplyTemplatePaths("Assets/New/Prefabs", "Assets/New/Scripts");
            Assert.That(_state.PrefabPath, Is.EqualTo("Assets/New/Prefabs/LevelMenuView.prefab"));
            Assert.That(_state.ScriptRoot, Is.EqualTo("Assets/New/Scripts"));
        }

        [TestCase("Assets/Custom/LevelMenuView.prefab")]
        [TestCase("Assets/MySpecialName.prefab")]
        public void CustomPathsArePreservedUntilExplicitlyReset(string path)
        {
            _state.PrefabPath = path;
            _state.ScriptRoot = "Assets/Custom/Scripts";
            _state.ApplyTemplatePaths("Assets/Shared/Prefabs", "Assets/Shared/Scripts");
            Assert.That(_state.PrefabPath, Is.EqualTo(path));
            Assert.That(_state.ScriptRoot, Is.EqualTo("Assets/Custom/Scripts"));
            _state.ApplyTemplatePaths("Assets/Shared/Prefabs", "Assets/Shared/Scripts", true);
            Assert.That(_state.PrefabPath, Is.EqualTo("Assets/Shared/Prefabs/LevelMenuView.prefab"));
            Assert.That(_state.ScriptRoot, Is.EqualTo("Assets/Shared/Scripts"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void PreviewOrExistingFileIsNeverRelocated(bool preview)
        {
            string temporary = Path.GetTempFileName();
            try
            {
                _state.PrefabPath = preview ? "Assets/Reviewed/LevelMenuView.prefab" : temporary;
                if (preview) { _state.PreviewPath = _state.PrefabPath; _state.PreviewHash = "reviewed"; }
                string original = _state.PrefabPath;
                Assert.That(_state.ApplyTemplatePaths("Assets/Shared/Prefabs", "Assets/Shared/Scripts", true), Is.False);
                Assert.That(_state.PrefabPath, Is.EqualTo(original));
                Assert.That(_state.ScriptRoot, Is.EqualTo("Assets/AAGame/Scripts/UI"));
            }
            finally { File.Delete(temporary); }
        }

        [Test]
        public void VisualOnlyExportUsesTheSameRootWithoutViewSuffix()
        {
            _state.CreateScripts = false;
            _state.PrefabPath = "Assets/LevelMenu.prefab";
            _state.ApplyTemplatePaths("Assets/Shared/Prefabs", "Assets/Shared/Scripts");
            Assert.That(_state.PrefabPath, Is.EqualTo("Assets/Shared/Prefabs/LevelMenu.prefab"));
        }

        [Test]
        public void FrameworkModeReplacesLegacyDraftOverridesWithSharedConfiguration()
        {
            _state.PrefabPath = "Assets/OldDraft/LevelMenuView.prefab";
            _state.PrefabPathIsCustom = true;
            _state.ScriptRoot = "Assets/OldDraft/Scripts";
            _state.ScriptRootIsCustom = true;
            _state.Namespace = "Old.Draft";
            _state.ApplySharedFrameworkSettings("Assets/Shared/Prefabs", "Assets/Shared/Scripts", () => "Shared.UI", false);
            Assert.That(_state.FrameworkOutputPaths()[0], Is.EqualTo("Assets/Shared/Scripts/LevelMenu/LevelMenuView.cs"));
            Assert.That(_state.FrameworkOutputPaths()[5], Is.EqualTo("Assets/Shared/Prefabs/LevelMenuView.prefab"));
            Assert.That(_state.Namespace, Is.EqualTo("Shared.UI"));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void FrameworkSharedSettingsUpdateScriptsButNeverMoveExistingOrReviewedPrefab(bool reviewed)
        {
            string temporary = Path.GetTempFileName();
            try
            {
                _state.PrefabPath = reviewed ? "Assets/Reviewed/LevelMenuView.prefab" : temporary;
                _state.PrefabPathIsCustom = !reviewed;
                if (reviewed)
                {
                    _state.PreviewPath = _state.PrefabPath;
                    _state.PreviewHash = "reviewed";
                }
                string original = _state.PrefabPath;
                _state.ApplySharedFrameworkSettings("Assets/New/Prefabs", "Assets/New/Scripts", () => "New.UI", false);
                Assert.That(_state.PrefabPath, Is.EqualTo(original));
                Assert.That(_state.FrameworkOutputPaths()[0], Is.EqualTo("Assets/New/Scripts/LevelMenu/LevelMenuView.cs"));
                Assert.That(_state.Namespace, Is.EqualTo("New.UI"));
                if (reviewed)
                {
                    Assert.That(_state.PreviewPath, Is.EqualTo(original));
                    Assert.That(_state.PreviewHash, Is.EqualTo("reviewed"));
                }
            }
            finally { File.Delete(temporary); }
        }

        [Test]
        public void DefaultCandidateCollisionDoesNotFreezeThePathWhenBaseNameChanges()
        {
            string candidate = Path.Combine(Path.GetTempPath(), "PsdAutoBind-" + Guid.NewGuid().ToString("N") + "View.prefab");
            File.WriteAllText(candidate, "已有视觉产物");
            try
            {
                _state.PrefabPath = candidate;
                _state.PrefabPathIsCustom = false;
                _state.BaseName = "QuestMenu";
                _state.ApplySharedFrameworkSettings("Assets/Shared/Prefabs", "Assets/Shared/Scripts", () => "Shared.UI", false);
                Assert.That(_state.FrameworkOutputPaths()[5], Is.EqualTo("Assets/Shared/Prefabs/QuestMenuView.prefab"));
                Assert.That(File.ReadAllText(candidate), Is.EqualTo("已有视觉产物"));
            }
            finally { File.Delete(candidate); }
        }

        [Test]
        public void PendingFrameworkRequestDoesNotChangeWhenSharedSettingsChange()
        {
            _state.ScriptRoot = "Assets/Submitted/Scripts";
            _state.Namespace = "Submitted.UI";
            _state.ApplySharedFrameworkSettings("Assets/New/Prefabs", "Assets/New/Scripts", () => "New.UI", true);
            Assert.That(_state.PrefabPath, Is.EqualTo("Assets/LevelMenuView.prefab"));
            Assert.That(_state.FrameworkOutputPaths()[0], Is.EqualTo("Assets/Submitted/Scripts/LevelMenu/LevelMenuView.cs"));
            Assert.That(_state.Namespace, Is.EqualTo("Submitted.UI"));
        }

        [Test]
        public void MissingGlobalConfigurationIsAnErrorRatherThanLegacyOrEmptyNamespaceFallback()
        {
            _state.Namespace = "Old.Draft";
            _state.ApplySharedFrameworkSettings("Assets/Shared/Prefabs", "Assets/Shared/Scripts",
                () => throw new InvalidOperationException("缺少唯一的 AutoBind 全局配置"), false);
            var exception = Assert.Throws<InvalidOperationException>(() => _state.ValidateFrameworkSettings());
            Assert.That(exception.Message, Does.Contain("缺少唯一的 AutoBind 全局配置"));
            Assert.That(_state.Namespace, Is.Not.EqualTo("Old.Draft"));
        }

        [Test]
        public void BaseNameChangesUpdateAllReadOnlyOutputsWithoutRebuildingTheForm()
        {
            CreateForm();
            var basis = _window.rootVisualElement.Q<TextField>("baseName");
            var viewOutput = _window.rootVisualElement.Q<TextField>("output0");
            ChangeFieldValue(basis, "QuestMenu");
            Assert.That(_window.rootVisualElement.Q<TextField>("baseName"), Is.SameAs(basis));
            Assert.That(_window.rootVisualElement.Q<TextField>("output0"), Is.SameAs(viewOutput));
            string scripts = AutoBindViewTemplatePaths.ScriptRoot.TrimEnd('/') + "/QuestMenu/";
            string[] expected =
            {
                scripts + "QuestMenuView.cs", scripts + "QuestMenuPresenter.cs", scripts + "QuestMenuArgs.cs",
                scripts + "QuestMenuRoutes.cs", scripts + "QuestMenuView.BindComponents.cs",
                AutoBindViewTemplatePaths.PrefabRoot.TrimEnd('/') + "/QuestMenuView.prefab"
            };
            for (int index = 0; index < expected.Length; index++)
            {
                var output = _window.rootVisualElement.Q<TextField>("output" + index);
                Assert.That(output.isReadOnly, Is.True);
                Assert.That(output.value, Is.EqualTo(expected[index]));
                Assert.That(_window.rootVisualElement.Q<Label>("outputName" + index).text, Is.EqualTo(Path.GetFileName(expected[index])));
            }
        }

        [Test]
        public void ArgsToggleOmitsItsPathWithoutChangingCreateScriptsMode()
        {
            CreateForm();
            var basis = _window.rootVisualElement.Q<TextField>("baseName");
            var args = _window.rootVisualElement.Q<Toggle>("useArgs");
            ChangeFieldValue(args, false);
            Assert.That(_state.CreateScripts, Is.True);
            Assert.That(_window.rootVisualElement.Q<TextField>("baseName"), Is.SameAs(basis));
            Assert.That(_window.rootVisualElement.Q<TextField>("output2").value, Does.Not.Contain(".cs"));
            Assert.That(_window.rootVisualElement.Q<Label>("outputName2").text, Does.Contain("不生成"));
            ChangeFieldValue(args, true);
            Assert.That(_window.rootVisualElement.Q<TextField>("output2").value,
                Is.EqualTo(AutoBindViewTemplatePaths.ScriptRoot.TrimEnd('/') + "/LevelMenu/LevelMenuArgs.cs"));
        }

        [TestCase("InvalidView")]
        [TestCase("../Invalid")]
        [TestCase("")]
        public void InvalidBaseNameShowsNoOutputPathsAndAnErrorBeforeMissingContext(string name)
        {
            CreateForm();
            ChangeFieldValue(_window.rootVisualElement.Q<TextField>("baseName"), name);
            for (int index = 0; index < 6; index++)
                Assert.That(_window.rootVisualElement.Q<TextField>("output" + index).value, Is.EqualTo("—"));
            var status = _window.rootVisualElement.Q<HelpBox>("outputStatus");
            Assert.That(status.messageType, Is.EqualTo(HelpBoxMessageType.Error));
            Assert.That(status.text, Does.Contain("基础名"));
            Assert.That(_window.rootVisualElement.Q<Button>("exportVisual").enabledSelf, Is.False);
        }

        [Test]
        public void VisualModeKeepsItsEditableCustomPathDespiteMissingNamespaceConfiguration()
        {
            _state.CreateScripts = false;
            _state.PrefabPath = "Assets/VisualOnly/Custom.prefab";
            _state.PrefabPathIsCustom = true;
            _state.PathDefaultsInitialized = true;
            _state.ConfigurationError = "无法读取全局配置";
            CreateForm();
            var path = _window.rootVisualElement.Q<TextField>("visualPrefabPath");
            Assert.That(path.isReadOnly, Is.False);
            ChangeFieldValue(path, "Assets/VisualOnly/Another.prefab");
            Assert.That(_state.PrefabPath, Is.EqualTo("Assets/VisualOnly/Another.prefab"));
            Assert.That(_window.rootVisualElement.Q<HelpBox>("outputStatus").messageType, Is.Not.EqualTo(HelpBoxMessageType.Error));
        }

        [Test]
        public void WorkbenchScriptExportRejectsAnExistingPrefabWithoutOfferingVisualOnlyFallback()
        {
            if (AutoBindExistingPrefabService.HasPending ||
                Resources.FindObjectsOfTypeAll<PsdWorkbenchAutoBindWindow>().Length != 0)
                Assert.Ignore("保留已有 AutoBind 窗口与任务。");
            const string existing = "Assets/AAGame/UI/Prefabs/LevelMenuView.prefab";
            Assert.That(File.Exists(existing), Is.True);
            var before = File.ReadAllBytes(existing);
            int writes = 0;
            PsdWorkbenchAutoBindWindow.Open(new PsdPrefabExportContext("LevelMenuView", "fixture",
                _ => { writes++; return existing; }, () => true));
            _window = Resources.FindObjectsOfTypeAll<PsdWorkbenchAutoBindWindow>()[0];
            _state.PrefabPath = existing;
            _state.PrefabPathIsCustom = true;
            _window.RefreshTemplatePreview();

            var form = _window.rootVisualElement;
            Assert.That(form.Q<Toggle>("createScripts"), Is.Null, "工作台已决定本次生成脚本，确认窗不能改成纯视觉。");
            Assert.That(form.Q<HelpBox>("outputStatus").messageType, Is.EqualTo(HelpBoxMessageType.Error));
            Assert.That(form.Q<HelpBox>("outputStatus").text, Does.Contain("LevelMenuView.prefab"));
            Assert.That(form.Q<Button>("exportVisual").enabledSelf, Is.False);
            Assert.That(writes, Is.Zero);
            Assert.That(File.ReadAllBytes(existing), Is.EqualTo(before));
        }

        [Test]
        public void WorkbenchScriptRenameKeepsTheOriginalViewFolderAndTemplateScriptRoot()
        {
            if (AutoBindExistingPrefabService.HasPending ||
                Resources.FindObjectsOfTypeAll<PsdWorkbenchAutoBindWindow>().Length != 0)
                Assert.Ignore("保留已有 AutoBind 窗口与任务。");
            const string directory = "Assets/AATest/PsdBridgeVerification/PreviewOnly/OriginalView";
            var context = (PsdPrefabExportContext)Activator.CreateInstance(typeof(PsdPrefabExportContext),
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
                new object[] { "OriginalView", "fixture", (Func<string, string>)(_ => throw new InvalidOperationException()),
                    (Func<bool>)(() => true), null, null, directory }, null);
            PsdWorkbenchAutoBindWindow.Open(context);
            _window = Resources.FindObjectsOfTypeAll<PsdWorkbenchAutoBindWindow>()[0];
            var field = _window.rootVisualElement.Q<TextField>("baseName");
            Assert.That(_state.PrefabPath, Is.EqualTo(directory + "/OriginalView.prefab"));

            ChangeFieldValue(field, "RenamedForLayout");

            Assert.That(_state.PrefabPath, Is.EqualTo(directory + "/RenamedForLayoutView.prefab"));
            Assert.That(_state.ScriptRoot, Is.EqualTo(AutoBindViewTemplatePaths.ScriptRoot));
            Assert.That(Directory.Exists(directory), Is.False, "预览或改名不创建目录。");
        }

        [Test]
        public void RefreshSharedPreviewRetainsTheSelectedPrefab()
        {
            _state.PrefabPath = "Assets/Reviewed/LevelMenuView.prefab";
            _state.PreviewPath = _state.PrefabPath;
            _state.PreviewHash = "reviewed";
            CreateForm();
            var baseName = _window.rootVisualElement.Q<TextField>("baseName");
            _state.ScriptRoot = "Assets/OldDraft/Scripts";
            _state.Namespace = "Old.Draft";
            _window.RefreshTemplatePreview();
            Assert.That(_window.rootVisualElement.Q<TextField>("baseName"), Is.SameAs(baseName));
            Assert.That(_window.rootVisualElement.Q<TextField>("output5").value, Is.EqualTo("Assets/Reviewed/LevelMenuView.prefab"));
            Assert.That(_window.rootVisualElement.Q<TextField>("output0").value,
                Is.EqualTo(AutoBindViewTemplatePaths.ScriptRoot.TrimEnd('/') + "/LevelMenu/LevelMenuView.cs"));
            Assert.That(_state.PreviewHash, Is.EqualTo("reviewed"));
        }

        private static void ChangeFieldValue<T>(BaseField<T> field, T value)
        {
            T previous = field.value;
            field.SetValueWithoutNotify(value);
            // 未挂载面板的测试表单不会由 value 自动派发事件，显式经过公开事件边界。
            using (var change = ChangeEvent<T>.GetPooled(previous, value))
            {
                change.target = field;
                field.SendEvent(change);
            }
        }

        private void CreateForm()
        {
            if (AutoBindExistingPrefabService.HasPending) Assert.Ignore("已有框架任务时不修改审阅表单。");
            _state.UseArgs = true;
            _window = ScriptableObject.CreateInstance<PsdWorkbenchAutoBindWindow>();
            _window.ShowUtility();
            _window.CreateGUI();
        }
    }
}
