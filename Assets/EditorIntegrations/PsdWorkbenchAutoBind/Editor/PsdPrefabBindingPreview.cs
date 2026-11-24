using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ComponentAutoBindTool.Core;
using UnityEditor;
using UnityEngine;

namespace PsdWorkbenchAutoBind.Editor
{
    // 仅保留文件保护和索引工具；桥接不再扫描节点或构造绑定建议。
    internal static class PsdPrefabBindingPreview
    {
        private static readonly HashSet<string> Keywords = new HashSet<string>((
            "abstract as base bool break byte case catch char checked class const continue decimal default delegate " +
            "do double else enum event explicit extern false finally fixed float for foreach goto if implicit in int " +
            "interface internal is lock long namespace new null object operator out override params private protected " +
            "public readonly ref return sbyte sealed short sizeof stackalloc static string struct switch this throw " +
            "true try typeof uint ulong unchecked unsafe ushort using virtual void volatile while __arglist __makeref __reftype __refvalue"
        ).Split(' '), StringComparer.Ordinal);

        // 与原命名校验保持一致：只接受 ASCII 标识符，并拒绝 C# 保留关键字。
        internal static bool IsIdentifier(string value) =>
            !string.IsNullOrEmpty(value) && Regex.IsMatch(value, @"^[A-Za-z_][A-Za-z0-9_]*$") && !Keywords.Contains(value);

        internal static AutoBindKeyMapSetting ReadKeyMap()
        {
            var guids = AssetDatabase.FindAssets("t:AutoBindKeyMapSetting");
            if (guids.Length != 1)
                throw new InvalidOperationException("项目必须有且仅有一份 AutoBind 组件映射配置；桥接不会自动创建配置资产。");
            var setting = AssetDatabase.LoadAssetAtPath<AutoBindKeyMapSetting>(AssetDatabase.GUIDToAssetPath(guids[0]));
            if (setting == null) throw new InvalidOperationException("无法读取 AutoBind 组件映射配置。");
            return setting;
        }

        internal static string SemanticSuffix(string value, int[] indices)
        {
            var result = new StringBuilder();
            bool upper = true;
            foreach (char character in value ?? "")
            {
                if (character >= 'a' && character <= 'z' || character >= 'A' && character <= 'Z' || character >= '0' && character <= '9')
                {
                    result.Append(upper ? char.ToUpperInvariant(character) : character);
                    upper = false;
                }
                else upper = true;
            }
            if (result.Length == 0) result.Append("Node" + string.Join("x", indices));
            if (char.IsDigit(result[0])) result.Insert(0, "Node");
            return result.ToString();
        }

        internal static string FieldName(string bindName)
        {
            string value = (bindName ?? "").Replace("_", "");
            return value.Length == 0 ? "" : char.ToLowerInvariant(value[0]) + value.Substring(1);
        }

        internal static Transform ResolveIndices(Transform root, int[] indices)
        {
            if (root == null || indices == null) throw new InvalidOperationException("节点索引无效。");
            Transform current = root;
            foreach (int index in indices)
            {
                if (index < 0 || index >= current.childCount) throw new InvalidOperationException("Prefab 层级已变化。");
                current = current.GetChild(index);
            }
            return current;
        }

        internal static string FileHash(string path)
        {
            if (!File.Exists(path)) throw new FileNotFoundException("文件不存在：" + path);
            using var sha = SHA256.Create();
            return BitConverter.ToString(sha.ComputeHash(File.ReadAllBytes(path))).Replace("-", "");
        }

        internal static void AssertUnchanged(string path, string expectedHash)
        {
            if (string.IsNullOrEmpty(expectedHash) || FileHash(path) != expectedHash)
                throw new InvalidOperationException("Prefab 已被外部修改，请重新选择。不会覆盖原文件。");
        }
    }
}
