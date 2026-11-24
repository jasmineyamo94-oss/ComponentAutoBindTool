using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using PsdUiWorkbench.Core;

namespace PsdWorkbenchAutoBind.Editor
{
    [FilePath("Library/PsdWorkbenchAutoBind/Preview.asset", FilePathAttribute.Location.ProjectFolder)]
    internal sealed class PsdWorkbenchAutoBindState : ScriptableSingleton<PsdWorkbenchAutoBindState>
    {
        [SerializeField] internal bool CreateScripts;
        [SerializeField] internal string BaseName = "Window";
        [SerializeField] internal string ScriptRoot = "Assets/AAGame/Scripts/UI";
        [SerializeField] internal string Namespace = "";
        [SerializeField] internal bool UseArgs = true;
        [SerializeField] internal string PrefabPath = "Assets/Window.prefab";
        [SerializeField] internal string PreviewPath = "";
        [SerializeField] internal string PreviewHash = "";
        [SerializeField] internal string Message = "";
        [SerializeField] internal bool PathDefaultsInitialized;
        [SerializeField] internal bool PrefabPathIsCustom;
        [SerializeField] internal bool ScriptRootIsCustom;

        internal void SelectPrefab(string path)
        {
            string normalized = (path ?? "").Replace('\\', '/');
            PrefabPath = normalized;
            ClearPreview();
        }
        [NonSerialized] internal string ConfigurationError;

        internal void ApplySharedFrameworkSettings(string prefabRoot, string scriptRoot, Func<string> readNamespace, bool hasPending)
        {
            if (!CreateScripts || hasPending) return;
            ScriptRoot = scriptRoot;
            ScriptRootIsCustom = false;
            Namespace = "";
            ConfigurationError = null;
            try
            {
                Namespace = readNamespace() ?? "";
            }
            catch (Exception exception)
            {
                ConfigurationError = "无法读取 UI 模板全局配置：" + exception.Message;
            }
            if (HasPreview || (PrefabPathIsCustom && File.Exists(PrefabPath))) return;
            PrefabPathIsCustom = false;
            PathDefaultsInitialized = true;
            try
            {
                string basis = PsdAutoBindExportValidation.ValidateBaseName(BaseName);
                PrefabPath = prefabRoot.TrimEnd('/', '\\') + "/" + basis + "View.prefab";
            }
            catch (ArgumentException)
            {
                PrefabPath = "";
            }
        }

        internal void ValidateFrameworkSettings()
        {
            if (!string.IsNullOrEmpty(ConfigurationError)) throw new InvalidOperationException(ConfigurationError);
            PsdAutoBindExportValidation.ValidateBaseName(BaseName);
            PsdAutoBindExportValidation.ValidateNamespace(Namespace);
            PsdAutoBindExportValidation.ValidateScriptRoot(ScriptRoot);
        }

        internal string[] FrameworkOutputPaths()
        {
            string basis = PsdAutoBindExportValidation.ValidateBaseName(BaseName);
            string directory = PsdAutoBindExportValidation.ValidateScriptRoot(ScriptRoot) + "/" + basis + "/";
            return new[]
            {
                directory + basis + "View.cs",
                directory + basis + "Presenter.cs",
                UseArgs ? directory + basis + "Args.cs" : null,
                directory + basis + "Routes.cs",
                directory + basis + "View.BindComponents.cs",
                PrefabPath
            };
        }

        internal bool ApplyTemplatePaths(string prefabRoot, string scriptRoot, bool force = false)
        {
            if (HasPreview || File.Exists(PrefabPath)) return false;
            string previousPrefab = PrefabPath;
            string previousScripts = ScriptRoot;
            bool initialized = PathDefaultsInitialized;
            string fileName = BaseName + (CreateScripts ? "View" : "") + ".prefab";
            if (!PathDefaultsInitialized)
            {
                string folder = Path.GetDirectoryName(PrefabPath ?? "")?.Replace('\\', '/');
                bool legacyDefault = PrefabPath == "Assets/" + BaseName + ".prefab" ||
                    PrefabPath == "Assets/" + BaseName + "View.prefab";
                PrefabPathIsCustom = !string.IsNullOrEmpty(PrefabPath) && !legacyDefault &&
                    !string.Equals(folder, prefabRoot, StringComparison.Ordinal);
                ScriptRootIsCustom = !string.IsNullOrEmpty(ScriptRoot) &&
                    ScriptRoot != "Assets/AAGame/Scripts/UI" && ScriptRoot != scriptRoot;
                PathDefaultsInitialized = true;
            }
            if (force) PrefabPathIsCustom = ScriptRootIsCustom = false;
            if (!PrefabPathIsCustom) PrefabPath = prefabRoot.TrimEnd('/', '\\') + "/" + fileName;
            if (!ScriptRootIsCustom) ScriptRoot = scriptRoot;
            return !initialized || force || previousPrefab != PrefabPath || previousScripts != ScriptRoot;
        }

        internal bool HasPreview => !string.IsNullOrEmpty(PreviewPath) && !string.IsNullOrEmpty(PreviewHash);

        internal void Store()
        {
            Save(true);
        }

        internal void ClearPreview()
        {
            PreviewPath = "";
            PreviewHash = "";
        }
    }
}
