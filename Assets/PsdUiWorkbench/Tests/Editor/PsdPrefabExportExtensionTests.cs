using System;
using System.Reflection;
using NUnit.Framework;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Infrastructure;
using PsdUiWorkbench.Presentation;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdPrefabExportExtensionTests
    {
        private static PsdPrefabExportContext CaptureWindowContext(PsdWorkbenchWindow owner, string guid)
        {
            var serialized = new SerializedObject(owner);
            serialized.FindProperty("_assetGuid").stringValue = guid;
            serialized.ApplyModifiedPropertiesWithoutUndo();
            owner.Session.Refresh(new PsdDocumentSnapshot(guid, 100, 100, new[]
            {
                new PsdNode(1, null, "Preview", false, true, true, false, "sprite",
                    new PixelRect(10, 10, 20, 20), 0, PsdLayerKind.NonText)
            }));
            const BindingFlags nonPublic = BindingFlags.NonPublic;
            var sourceStamp = typeof(PsdWorkbenchWindow).GetMethod("ReadStructureFileStamp", BindingFlags.Static | nonPublic)
                .Invoke(null, new object[] { guid });
            typeof(PsdWorkbenchWindow).GetField("_structureFileStamp", BindingFlags.Instance | nonPublic)
                .SetValue(owner, sourceStamp);
            // 工厂不是扩展公共契约；此处只借它取得真实窗口捕获的版本与身份检查。
            return (PsdPrefabExportContext)typeof(PsdWorkbenchWindow)
                .GetMethod("CreatePrefabExportContext", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(owner, new object[] { PsdTmpRenderingMode.OuterOutline });
        }

        [Test]
        public void WorkbenchSuggestsTheCurrentViewFolderAndRejectsExportsOutsideIt()
        {
            var owner = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
            try
            {
                var context = CaptureWindowContext(owner, Guid.NewGuid().ToString("N"));
                string expected = PsdImageExportSettings.instance.PrefabRoot.TrimEnd('/') + "/" + context.Plan.RootName;
                Assert.That(context.SuggestedPrefabDirectory, Is.EqualTo(expected));
                var failure = Assert.Throws<ArgumentException>(() => context.ExportPrefab("Assets/WrongFolder/View.prefab"));
                Assert.That(failure.Message, Does.Contain(expected));
            }
            finally { UnityEngine.Object.DestroyImmediate(owner); }
        }

        [Test]
        public void AbsoluteProjectPrefabDirectoryHasTheSamePreviewAndDoesNotCreateFolders()
        {
            string leaf = "PsdDestination_" + Guid.NewGuid().ToString("N");
            string absolute = System.IO.Path.Combine(Application.dataPath, leaf);
            string directory = PsdPrefabExportDestination.GetDirectory(absolute, "LevelMenuView");
            Assert.That(PsdPrefabExportDestination.GetPrefabPath(directory, "LevelMenuView"),
                Is.EqualTo("Assets/" + leaf + "/LevelMenuView/LevelMenuView.prefab"));
            Assert.That(System.IO.Directory.Exists(absolute), Is.False);
        }

        [TestCase("Assets/../Assets/Views", "LevelMenuView")]
        [TestCase("Assets/CON.txt/Views", "LevelMenuView")]
        [TestCase("Packages/Views", "LevelMenuView")]
        [TestCase("Assets/Views", "../LevelMenuView")]
        [TestCase("Assets/Views", "LevelMenuView.")]
        public void InvalidDestinationCannotEscapeThePhysicalViewFolder(string root, string viewName)
        {
            Assert.Throws<ArgumentException>(() => PsdPrefabExportDestination.GetDirectory(root, viewName));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void ChosenScriptAttachmentDoesNotSilentlyFallBackToVisualOnlyIfProviderIsRemoved(bool usePng)
        {
            var owner = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
            var provider = (IPsdPrefabExportExtension)typeof(PsdPrefabExportExtensions)
                .GetProperty("WindowScriptAttachment", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            try
            {
                owner.CreateGUI();
                CaptureWindowContext(owner, Guid.NewGuid().ToString("N"));
                owner.rootVisualElement.Q<Toggle>("attachWindowScripts").SetValueWithoutNotify(true);
                PsdPrefabExportExtensions.UnregisterWindowScriptAttachment(provider);

                typeof(PsdWorkbenchWindow).GetMethod("OpenPrefabExportSource", BindingFlags.Instance | BindingFlags.NonPublic)
                    .Invoke(owner, new object[] { usePng, (Func<bool>)(() => true), null, false });

                Assert.That(owner.Status, Does.Contain("窗口脚本挂载扩展不可用"));
            }
            finally
            {
                if (provider != null) PsdPrefabExportExtensions.RegisterWindowScriptAttachment(provider);
                UnityEngine.Object.DestroyImmediate(owner);
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void RealWindowContextRejectsDocumentSwitchOrReload(bool sameDocument)
        {
            var owner = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
            try
            {
                string guid = Guid.NewGuid().ToString("N");
                var context = CaptureWindowContext(owner, guid);
                Assert.Throws<ArgumentException>(() => context.ExportPrefab(""),
                    "初始上下文身份有效；暂时不可导出与身份过期必须分开判断。");
                string nextGuid = sameDocument ? guid : Guid.NewGuid().ToString("N");
                owner.Session.Refresh(new PsdDocumentSnapshot(nextGuid, 100, 100, new PsdNode[0]));

                var failure = Assert.Throws<InvalidOperationException>(() => context.ExportPrefab("Assets/Unused.prefab"));
                Assert.That(failure.Message, Does.Contain("上下文已过期"),
                    "必须由真实窗口身份或会话版本守卫拦截，而不是进入正式导出后因空文档失败。");
            }
            finally { UnityEngine.Object.DestroyImmediate(owner); }
        }

        [Test]
        public void RealWindowContextRemainsInvalidAfterTheOwnerIsDestroyedAndRecreated()
        {
            string guid = Guid.NewGuid().ToString("N");
            var owner = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
            PsdWorkbenchWindow reopened = null;
            try
            {
                var context = CaptureWindowContext(owner, guid);
                Assert.Throws<ArgumentException>(() => context.ExportPrefab(""));
                UnityEngine.Object.DestroyImmediate(owner);
                reopened = ScriptableObject.CreateInstance<PsdWorkbenchWindow>();
                CaptureWindowContext(reopened, guid);

                var failure = Assert.Throws<InvalidOperationException>(() => context.ExportPrefab("Assets/Unused.prefab"));
                Assert.That(failure.Message, Does.Contain("上下文已过期"),
                    "重新打开相同 PSD 的窗口不能使旧窗口交出的上下文恢复有效。");
            }
            finally
            {
                if (owner != null) UnityEngine.Object.DestroyImmediate(owner);
                if (reopened != null) UnityEngine.Object.DestroyImmediate(reopened);
            }
        }

        [Test]
        public void ExportReturnsOnlyTheFinalPipelinePath()
        {
            const string requested = "Assets/Exports/Window.prefab";
            const string final = "Assets/Exports/Window 1.prefab";
            string received = null;
            var context = new PsdPrefabExportContext("Window", "source-guid", path =>
            {
                received = path;
                return final;
            }, () => true);

            Assert.That(context.ExportPrefab(requested), Is.EqualTo(final));
            Assert.That(received, Is.EqualTo(requested));
        }

        [Test]
        public void StaleContextRejectsBeforeInvokingThePipeline()
        {
            bool current = true;
            int calls = 0;
            var context = new PsdPrefabExportContext("Window", "original-guid", path =>
            {
                ++calls;
                return path;
            }, () => current);

            current = false;
            Assert.Throws<InvalidOperationException>(() => context.ExportPrefab("Assets/Other.prefab"));
            Assert.That(calls, Is.Zero, "过期上下文不得调用可能操作另一份 PSD 的导出流程。");
        }

        [Test]
        public void ContextInvalidatedDuringExportDoesNotPublishACompletedPath()
        {
            bool current = true;
            var context = new PsdPrefabExportContext("Window", "source-guid", path =>
            {
                current = false;
                return path;
            }, () => current);

            Assert.Throws<InvalidOperationException>(() => context.ExportPrefab("Assets/Window.prefab"));
        }

        [Test]
        public void FailedPipelinePreservesItsExceptionAndAllowsAnExplicitRetry()
        {
            var failure = new InvalidOperationException("正式导出失败");
            int calls = 0;
            var context = new PsdPrefabExportContext("Window", "source-guid", path =>
            {
                if (++calls == 1) throw failure;
                return "Assets/Completed.prefab";
            }, () => true);

            Assert.That(Assert.Throws<InvalidOperationException>(() => context.ExportPrefab("Assets/Window.prefab")),
                Is.SameAs(failure));
            Assert.That(context.ExportPrefab("Assets/Window.prefab"), Is.EqualTo("Assets/Completed.prefab"));
            Assert.That(calls, Is.EqualTo(2));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase(" ")]
        public void PipelineWithoutAFinalPathIsNotReportedAsSuccess(string finalPath)
        {
            var context = new PsdPrefabExportContext("Window", "source-guid", path => finalPath, () => true);
            Assert.Throws<InvalidOperationException>(() => context.ExportPrefab("Assets/Window.prefab"));
        }

        [Test]
        public void ReentrantSubmissionDoesNotInvokeThePipelineTwice()
        {
            int calls = 0;
            PsdPrefabExportContext context = null;
            context = new PsdPrefabExportContext("Window", "source-guid", path =>
            {
                ++calls;
                Assert.Throws<InvalidOperationException>(() => context.ExportPrefab("Assets/Nested.prefab"));
                return path;
            }, () => true);

            Assert.That(context.ExportPrefab("Assets/Window.prefab"), Is.EqualTo("Assets/Window.prefab"));
            Assert.That(calls, Is.EqualTo(1));
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase(" ")]
        public void MissingRequestedPathDoesNotInvokeThePipeline(string path)
        {
            int calls = 0;
            var context = new PsdPrefabExportContext("Window", "source-guid", requested =>
            {
                ++calls;
                return requested;
            }, () => true);

            Assert.Throws<ArgumentException>(() => context.ExportPrefab(path));
            Assert.That(calls, Is.Zero);
        }
    }
}
