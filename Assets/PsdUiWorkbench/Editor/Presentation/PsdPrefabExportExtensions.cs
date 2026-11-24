using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;

namespace PsdUiWorkbench.Presentation
{
    public sealed class PsdPrefabExportContext
    {
        private readonly Func<string, string> _exportPrefab;
        private readonly Func<bool> _isCurrent;
        private readonly Func<string, PsdPrefabArtifact> _exportArtifact;
        public PsdPrefabPlan Plan { get; }
        private bool _exporting;

        public string SuggestedName { get; }
        public string SuggestedPrefabDirectory { get; }
        public string AssetGuid { get; }

        public PsdPrefabExportContext(string suggestedName, string assetGuid,
            Func<string, string> exportPrefab, Func<bool> isCurrent,
            PsdPrefabPlan plan = null, Func<string, PsdPrefabArtifact> exportArtifact = null)
            : this(suggestedName, assetGuid, exportPrefab, isCurrent, plan, exportArtifact, null)
        {
        }

        internal PsdPrefabExportContext(string suggestedName, string assetGuid, Func<string, string> exportPrefab,
            Func<bool> isCurrent, PsdPrefabPlan plan, Func<string, PsdPrefabArtifact> exportArtifact, string suggestedPrefabDirectory)
        {
            if (string.IsNullOrWhiteSpace(suggestedName)) throw new ArgumentException("建议名称不能为空。", nameof(suggestedName));
            if (string.IsNullOrWhiteSpace(assetGuid)) throw new ArgumentException("PSD 资源 GUID 不能为空。", nameof(assetGuid));
            SuggestedName = suggestedName;
            SuggestedPrefabDirectory = suggestedPrefabDirectory;
            AssetGuid = assetGuid;
            _exportPrefab = exportPrefab ?? throw new ArgumentNullException(nameof(exportPrefab), "正式导出回调不能为空。");
            _isCurrent = isCurrent ?? throw new ArgumentNullException(nameof(isCurrent), "上下文有效性检查不能为空。");
            Plan = plan;
            _exportArtifact = exportArtifact;
        }

        public string ExportPrefab(string assetPath)
        {
            if (_exportArtifact != null) return ExportArtifact(assetPath).AssetPath;
            EnsureCurrent();
            if (_exporting) throw new InvalidOperationException("正在导出，请勿重复提交。");
            if (string.IsNullOrWhiteSpace(assetPath)) throw new ArgumentException("Prefab 导出路径不能为空。", nameof(assetPath));
            _exporting = true;
            try
            {
                // 只公布正式导出流程最终返回的路径，不把请求路径当作成功结果。
                string result = _exportPrefab(assetPath);
                EnsureCurrent();
                if (string.IsNullOrWhiteSpace(result)) throw new InvalidOperationException("正式导出未返回成功的 Prefab 路径。");
                return result;
            }
            finally { _exporting = false; }
        }

        public PsdPrefabArtifact ExportArtifact(string assetPath)
        {
            EnsureCurrent();
            if (_exportArtifact == null)
                throw new InvalidOperationException("当前导出上下文没有正式产物回调，请从 Workbench 重新打开。");
            if (_exporting) throw new InvalidOperationException("正在导出，请勿重复提交。");
            if (string.IsNullOrWhiteSpace(assetPath)) throw new ArgumentException("Prefab 导出路径不能为空。", nameof(assetPath));
            _exporting = true;
            try
            {
                var artifact = _exportArtifact(assetPath);
                EnsureCurrent();
                if (artifact == null || string.IsNullOrWhiteSpace(artifact.AssetPath) || string.IsNullOrWhiteSpace(artifact.FileHash))
                    throw new InvalidOperationException("正式导出未返回有效的 Prefab 产物。");
                return artifact;
            }
            finally { _exporting = false; }
        }

        internal void EnsureCurrent()
        {
            if (!_isCurrent()) throw new InvalidOperationException("导出上下文已过期：工作台已关闭、文档已切换或内容已变更，请重新打开导出入口。");
        }
    }

    public interface IPsdPrefabExportExtension
    {
        string Label { get; }
        void Open(PsdPrefabExportContext context);
    }

    public interface IPsdPrefabBindingNamePreviewProvider
    {
        IReadOnlyDictionary<int, string> PreviewNames(PsdPrefabPlan plan);
    }

    public static class PsdPrefabExportExtensions
    {
        private static readonly Dictionary<string, IPsdPrefabExportExtension> Extensions =
            new Dictionary<string, IPsdPrefabExportExtension>(StringComparer.Ordinal);
        private static IPsdPrefabBindingNamePreviewProvider _previewProvider;
        internal static IPsdPrefabExportExtension WindowScriptAttachment { get; private set; }

        public static void RegisterWindowScriptAttachment(IPsdPrefabExportExtension extension)
        {
            if (extension == null) throw new ArgumentNullException(nameof(extension));
            if (WindowScriptAttachment != null && !ReferenceEquals(WindowScriptAttachment, extension))
                throw new InvalidOperationException("已注册窗口脚本挂载扩展。");
            WindowScriptAttachment = extension;
        }

        public static void UnregisterWindowScriptAttachment(IPsdPrefabExportExtension extension)
        {
            if (ReferenceEquals(WindowScriptAttachment, extension)) WindowScriptAttachment = null;
        }

        public static void RegisterPreviewProvider(IPsdPrefabBindingNamePreviewProvider provider) =>
            _previewProvider = provider ?? throw new ArgumentNullException(nameof(provider));

        public static void UnregisterPreviewProvider(IPsdPrefabBindingNamePreviewProvider provider)
        {
            if (ReferenceEquals(_previewProvider, provider)) _previewProvider = null;
        }

        public static IReadOnlyDictionary<int, string> PreviewNames(PsdPrefabPlan plan)
        {
            if (plan == null) throw new ArgumentNullException(nameof(plan));
            return _previewProvider?.PreviewNames(plan) ?? plan.Nodes.ToDictionary(n => n.Id, n => n.Name);
        }


        public static void Register(string id, IPsdPrefabExportExtension extension)
        {
            if (string.IsNullOrWhiteSpace(id)) throw new ArgumentException("导出扩展标识不能为空。", nameof(id));
            if (extension == null) throw new ArgumentNullException(nameof(extension), "导出扩展不能为空。");
            if (string.IsNullOrWhiteSpace(extension.Label)) throw new ArgumentException("导出扩展名称不能为空。", nameof(extension));
            Extensions[id] = extension;
        }

        public static void Unregister(string id)
        {
            if (!string.IsNullOrEmpty(id)) Extensions.Remove(id);
        }

        internal static IPsdPrefabExportExtension[] Snapshot() => Extensions.OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Value).ToArray();
    }
}
