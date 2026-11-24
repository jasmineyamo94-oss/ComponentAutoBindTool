using System;
using ComponentAutoBindTool.Editor;
using PsdUiWorkbench.Core;
using PsdUiWorkbench.Presentation;

namespace PsdWorkbenchAutoBind.Editor
{
    public static class PsdScriptOnlyAttachPipeline
    {
        public static string Status => AutoBindExistingPrefabService.Status;
        public static string Root => AutoBindExistingPrefabService.Root;

        public static void Start(AutoBindExistingPrefabRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            request.Mode = AutoBindExistingPrefabMode.OnlyAttach;
            AutoBindExistingPrefabService.Start(request);
        }

        internal static void ExportAndBegin(PsdPrefabExportContext context, AutoBindExistingPrefabRequest request,
            Action<PsdPrefabArtifact> onExported = null, Action<AutoBindExistingPrefabRequest> begin = null)
        {
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (request == null) throw new ArgumentNullException(nameof(request));
            request.Mode = AutoBindExistingPrefabMode.OnlyAttach;
            AutoBindExistingPrefabService.ValidatePreparation(request);
            var artifact = context.ExportArtifact(request.PrefabPath);
            if (artifact == null) throw new InvalidOperationException("视觉导出没有返回产物。");
            request.PrefabPath = artifact.AssetPath;
            // 先交付视觉产物；后续脚本失败可直接对同一文件重试，不重新导出。
            onExported?.Invoke(artifact);
            (begin ?? Start)(request);
        }
    }
}
