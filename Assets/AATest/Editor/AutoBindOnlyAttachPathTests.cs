using System;
using System.IO;
using ComponentAutoBindTool.Editor;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace ComponentAutoBindTool.Tests
{
    public sealed class AutoBindOnlyAttachPathTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void ExplicitHostAlwaysReplacesTheAdjacentPlaceholderRegardlessOfGlobalOutput(bool followGlobal)
        {
            var settings = ScriptableObject.CreateInstance<AutoBindGlobalSetting>();
            var root = new GameObject("显式相邻路径契约");
            try
            {
                var host = root.AddComponent<AutoBindBesideHost>();
                var tool = root.GetComponent<Core.ComponentAutoBindTool>();
                tool.m_targetScript = host;
                using var data = new SerializedObject(settings);
                data.FindProperty("_useGlobalDefaultSavePath").boolValue = followGlobal;
                data.FindProperty("_codePath").stringValue = "Assets/DeliberatelyDifferentGlobalOutput";
                data.ApplyModifiedPropertiesWithoutUndo();
                var input = new AutoBindBuildInput(tool, settings, Array.Empty<Core.ComponentAutoBindTool.BindData>());
                string expected = Path.GetFullPath("Assets/AATest/Fixtures/AutoBindBesideHost.BindComponents.cs");
                Assert.That(Path.GetFullPath(input.OutputPath), Is.EqualTo(expected));
                Assert.That(input.CodePath, Is.EqualTo("Assets/AATest/Fixtures"));
                Assert.That(Path.GetFullPath(AutoBindPathUtility.GetResolvedCodePath(settings, tool)),
                    Is.EqualTo(Path.GetDirectoryName(expected)));
                string pending = AutoBindCodeGenerator.BuildPendingCode(typeof(AutoBindBesideHost).Namespace, nameof(AutoBindBesideHost));
                Assert.That(pending, Does.Contain(".IsAutoBound => false").And.Contain("AutoBind pending:"));
                string formal = AutoBindCodeGenerator.BuildCode(input);
                Assert.That(formal, Does.Not.Contain("AutoBind pending:").And.Contain(".IsAutoBound => _view != null"));
                Assert.That(AutoBindCodeGenerator.BuildCode(new AutoBindBuildInput(tool, settings,
                    Array.Empty<Core.ComponentAutoBindTool.BindData>())), Is.EqualTo(formal));
                Assert.That(File.Exists(input.OutputPath), Is.False, "文本准备测试不得写生成产物。");
            }
            finally { Object.DestroyImmediate(root); Object.DestroyImmediate(settings); }
        }

        [Test]
        public void CodeDirectoryContractDoesNotLeakThroughInheritance()
        {
            Assert.That(typeof(AutoBindBesideHost).IsDefined(typeof(Core.AutoBindCodeBesideHostAttribute), false), Is.True);
            Assert.That(typeof(AutoBindBesideHostDerived).IsDefined(typeof(Core.AutoBindCodeBesideHostAttribute), true), Is.False);
            var usage = (AttributeUsageAttribute)Attribute.GetCustomAttribute(typeof(Core.AutoBindCodeBesideHostAttribute), typeof(AttributeUsageAttribute));
            Assert.That(usage.Inherited, Is.False);
        }
    }
}
