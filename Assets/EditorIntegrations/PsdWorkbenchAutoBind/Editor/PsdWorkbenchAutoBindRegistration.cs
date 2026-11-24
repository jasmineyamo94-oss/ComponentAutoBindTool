using System;
using System.Collections.Generic;
using System.Linq;
using ComponentAutoBindTool.Core;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Presentation;
using TMPro;
using UnityEditor;

namespace PsdWorkbenchAutoBind.Editor
{
    [InitializeOnLoad]
    internal static class PsdWorkbenchAutoBindRegistration
    {
        private static readonly ExportExtension WindowScriptAttachment = new ExportExtension();

        static PsdWorkbenchAutoBindRegistration()
        {
            PsdPrefabExportExtensions.RegisterWindowScriptAttachment(WindowScriptAttachment);
            PsdComponentPrefixRules.Register(() => ReadPrefixes(PsdPrefabBindingPreview.ReadKeyMap()),
                () => ReadValidationPrefixes(PsdPrefabBindingPreview.ReadKeyMap()));
            AssemblyReloadEvents.beforeAssemblyReload += Unregister;
        }

        internal static IReadOnlyDictionary<string, string> ReadPrefixes(AutoBindKeyMapSetting setting)
        {
            if (setting == null) throw new InvalidOperationException("缺少唯一的 AutoBind 组件映射配置。");
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            Add("Button", typeof(UnityEngine.UI.Button));
            Add("Image", typeof(UnityEngine.UI.Image));
            Add("TmpText", typeof(TextMeshProUGUI));
            return result;

            void Add(string kind, Type type)
            {
                var matches = setting.GetAllComponentKeyMaps().Where(pair => pair.Value == type.FullName ||
                    pair.Value == type.Name || pair.Value == type.AssemblyQualifiedName).ToArray();
                if (matches.Length != 1)
                    throw new InvalidOperationException("AutoBind 组件映射必须为 " + kind + " 提供唯一前缀，当前找到 " + matches.Length + " 项。");
                string prefix = matches[0].Key;
                if (string.IsNullOrWhiteSpace(prefix) || prefix.Contains("_") || prefix.Any(char.IsWhiteSpace))
                    throw new InvalidOperationException("AutoBind 组件前缀无效：" + prefix);
                result.Add(kind, prefix);
            }
        }

        internal static IReadOnlyDictionary<string, string> ReadValidationPrefixes(AutoBindKeyMapSetting setting)
        {
            if (setting == null) throw new InvalidOperationException("缺少唯一的 AutoBind 组件映射配置。");
            // 命名合法性只需要配置的前缀，不依赖 AI 角色、类型别名或组件能否在此节点绑定。
            return setting.GetAllComponentKeyMaps().ToDictionary(pair => pair.Key, pair => pair.Key, StringComparer.Ordinal);
        }

        private static void Unregister()
        {
            PsdPrefabExportExtensions.UnregisterWindowScriptAttachment(WindowScriptAttachment);
            PsdComponentPrefixRules.Clear();
        }

        private sealed class ExportExtension : IPsdPrefabExportExtension
        {
            public string Label => "生成并挂载窗口脚本";
            public void Open(PsdPrefabExportContext context) => PsdWorkbenchAutoBindWindow.Open(context);
        }
    }
}
