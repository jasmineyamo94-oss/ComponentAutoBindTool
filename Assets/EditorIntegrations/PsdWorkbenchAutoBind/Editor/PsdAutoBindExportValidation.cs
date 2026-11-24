using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor.Compilation;
using UnityEngine;

namespace PsdWorkbenchAutoBind.Editor
{
    internal static class PsdAutoBindExportValidation
    {
        internal static string NormalizeAssetsPath(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException("输出路径不能为空。");
            string input = value.Trim().Replace('\\', '/');
            if (!Path.IsPathRooted(input) && input != "Assets" && !input.StartsWith("Assets/", StringComparison.Ordinal))
                throw new ArgumentException("路径必须是 Assets 相对路径或项目 Assets 内的绝对路径。");
            string full = Path.GetFullPath(input).Replace('\\', '/').TrimEnd('/');
            string assets = Path.GetFullPath(Application.dataPath).Replace('\\', '/').TrimEnd('/');
            if (!full.Equals(assets, StringComparison.OrdinalIgnoreCase) &&
                !full.StartsWith(assets + "/", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("输出路径必须位于当前项目的 Assets 内。");
            for (var directory = new DirectoryInfo(Path.GetDirectoryName(full) ?? full); directory != null; directory = directory.Parent)
            {
                if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("输出路径不能经过链接或重解析目录。");
                if (File.Exists(directory.FullName)) throw new ArgumentException("路径中的目录节点是文件：" + directory.FullName);
                if (directory.FullName.Replace('\\', '/').TrimEnd('/').Equals(assets, StringComparison.OrdinalIgnoreCase)) break;
            }
            return "Assets" + full.Substring(assets.Length);
        }

        internal static string ValidateBaseName(string value)
        {
            string name = (value ?? "").Trim();
            if (!PsdPrefabBindingPreview.IsIdentifier(name))
                throw new ArgumentException("基础名须为合法英文 C# 标识符，不能以数字开头或使用关键字。");
            if (name.EndsWith("View", StringComparison.Ordinal))
                throw new ArgumentException("基础名不能包含 View 后缀，例如填写 Inventory。");
            if (Regex.IsMatch(name, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$", RegexOptions.IgnoreCase))
                throw new ArgumentException("基础名不能使用系统保留文件夹名称。");
            return name;
        }

        internal static string ValidateNamespace(string value)
        {
            string ns = (value ?? "").Trim();
            if (ns.Length > 0 && ns.Split('.').Any(part => !PsdPrefabBindingPreview.IsIdentifier(part)))
                throw new ArgumentException("命名空间无效，请使用以点分隔的合法英文 C# 标识符，或留空。");
            return ns;
        }

        internal static string ValidateScriptRoot(string value)
        {
            string root = NormalizeAssetsPath(value).TrimEnd('/');
            if (File.Exists(root)) throw new ArgumentException("脚本根目录不能是文件。");
            if (Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException("脚本根目录不能是链接目录。");
            if (root.Split('/').Any(part => part.Equals("Editor", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("脚本必须位于运行时目录，不能放在 Editor 文件夹中。");
            return root;
        }

        internal static string ValidatePrefabPath(string path, string baseName, bool createScripts, bool mustBeNew)
        {
            string result = NormalizeAssetsPath(path);
            if (!result.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("视觉输出必须是 .prefab 文件。");
            if (createScripts && Path.GetFileName(result) != ValidateBaseName(baseName) + "View.prefab")
                throw new ArgumentException("框架模式输出文件必须精确命名为 " + baseName + "View.prefab，不使用数字备用名。");
            if (mustBeNew) AssertNew(result);
            return result;
        }

        internal static void ValidateNewScripts(string baseName, string nameSpace, string scriptRoot, bool useArgs)
        {
            string name = ValidateBaseName(baseName);
            string ns = ValidateNamespace(nameSpace);
            string root = ValidateScriptRoot(scriptRoot);
            string directory = root + "/" + name;
            if (File.Exists(directory)) throw new IOException("脚本目录位置已被文件占用：" + directory);
            var suffixes = new List<string> { "View", "Presenter", "Routes" };
            if (useArgs) suffixes.Add("Args");
            foreach (string suffix in suffixes)
            {
                string typeName = string.IsNullOrEmpty(ns) ? name + suffix : ns + "." + name + suffix;
                foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                    if (assembly.GetType(typeName, false) != null) throw new InvalidOperationException("类型已存在：" + typeName);
                AssertNew(directory + "/" + name + suffix + ".cs");
            }
            AssertNew(directory + "/" + name + "View.BindComponents.cs");
            ValidateAssembly(directory + "/" + name + "View.cs");
            PsdPrefabBindingPreview.ReadKeyMap();
        }

        private static void ValidateAssembly(string scriptPath)
        {
            string assemblyName = Path.GetFileNameWithoutExtension(CompilationPipeline.GetAssemblyNameFromScriptPath(scriptPath));
            var assembly = CompilationPipeline.GetAssemblies(AssembliesType.Player).FirstOrDefault(item => item.name == assemblyName);
            var references = new HashSet<string>(StringComparer.Ordinal);
            if (assembly != null)
                foreach (var reference in assembly.assemblyReferences) references.Add(reference.name);
            else
            {
                string path = CompilationPipeline.GetAssemblyDefinitionFilePathFromScriptPath(scriptPath);
                if (string.IsNullOrEmpty(path) || !File.Exists(path))
                    throw new ArgumentException("无法定位目标运行时程序集，请检查 ScriptRoot 和 asmdef 配置。");
                var definition = JsonUtility.FromJson<AssemblyDefinition>(File.ReadAllText(path));
                if (definition.includePlatforms?.SequenceEqual(new[] { "Editor" }) == true ||
                    definition.excludePlatforms?.Contains("Editor") == true)
                    throw new ArgumentException("目标程序集必须支持运行时和 Editor 宿主挂载。");
                foreach (string reference in definition.references ?? Array.Empty<string>())
                {
                    if (!reference.StartsWith("GUID:", StringComparison.Ordinal)) references.Add(reference);
                    else
                    {
                        string referenced = CompilationPipeline.GetAssemblyDefinitionFilePathFromAssemblyReference(reference);
                        if (!string.IsNullOrEmpty(referenced) && File.Exists(referenced))
                            references.Add(JsonUtility.FromJson<AssemblyDefinition>(File.ReadAllText(referenced)).name);
                    }
                }
            }
            foreach (string required in new[] { "ComponentAutoBindTool.Core", "ComponentAutoBindTool.ViewCore", "VContainer" })
                if (!references.Contains(required)) throw new ArgumentException("目标程序集缺少引用：" + required);
        }

        private static void AssertNew(string path)
        {
            if (File.Exists(path) || Directory.Exists(path) || File.Exists(path + ".meta"))
                throw new IOException("目标已存在，不会覆盖或另选数字备用名：" + path);
        }

        [Serializable]
        private sealed class AssemblyDefinition
        {
            public string name;
            public string[] references;
            public string[] includePlatforms;
            public string[] excludePlatforms;
        }
    }
}
