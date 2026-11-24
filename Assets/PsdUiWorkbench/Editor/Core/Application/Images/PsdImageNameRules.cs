using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace PsdUiWorkbench.Core
{
    public static class PsdImageNameRules
    {
        private static readonly Regex ResourcePattern = new Regex(
            @"\Aui_(bg|panel|icon|frame|btn|mask|deco)_([a-z][a-z0-9]*(?:_[a-z0-9]+)*)\z", RegexOptions.CultureInvariant);
        private static readonly Regex HashToken = new Regex(@"\A(?:[0-9a-f]{8,}|hash[0-9a-f]*)\z", RegexOptions.CultureInvariant);
        private static readonly HashSet<string> BindingPrefixes = new HashSet<string>(StringComparer.Ordinal)
        {
            "img", "image", "btn", "button", "txt", "text", "tmp", "rawimage", "rt", "rect", "go", "obj",
            "rtf", "rimg", "tmtxt", "cgroup"
        };
        private static readonly HashSet<string> NonSemantic = new HashSet<string>(StringComparer.Ordinal)
        {
            "ui", "img", "image", "layer", "copy", "default", "untitled", "unnamed", "sprite",
            "bg", "background", "panel", "icon", "frame", "btn", "button", "mask", "deco", "decoration",
            "normal", "selected", "pressed", "disabled", "hover", "active", "inactive", "on", "off"
        };
        private static readonly Dictionary<string, string> Types = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["bg"] = "bg", ["background"] = "bg", ["panel"] = "panel", ["icon"] = "icon",
            ["frame"] = "frame", ["btn"] = "btn", ["button"] = "btn", ["mask"] = "mask",
            ["deco"] = "deco", ["decoration"] = "deco"
        };

        public static bool Validate(string name, out string error)
        {
            var match = ResourcePattern.Match(name ?? "");
            if (!match.Success)
            {
                error = "资源名须为全小写英文数字下划线：ui_类型_英文语义，可追加状态和变体；不能包含路径或扩展名。";
                return false;
            }
            string[] words = match.Groups[2].Value.Split('_');
            if (words.Any(word => HashToken.IsMatch(word)))
            {
                error = "资源名不能以哈希或自动编号伪装为已审核的英文语义。";
                return false;
            }
            if (!words.Any(IsSemantic))
            {
                error = "资源名缺少可靠的英文语义，不能仅使用默认图层名、类型、状态或数字。";
                return false;
            }
            error = "";
            return true;
        }

        public static string Suggest(string nodeName, string parentName = "")
        {
            if (Validate(nodeName, out _)) return nodeName;
            nodeName = StripBindingPrefixes(nodeName);
            if (Validate(nodeName, out _)) return nodeName;
            // 已有资源格式但未通过审核的名称不作自动修补，避免掩盖路径、哈希和默认语义。
            if (string.IsNullOrWhiteSpace(nodeName) || nodeName.StartsWith("ui_", StringComparison.OrdinalIgnoreCase)) return "";
            if (!TryWords(nodeName, out var words)) return "";
            string type = ExtractTypeAndSemantic(words, out string semantic);
            if (semantic.Length == 0 && type.Length != 0 && TryWords(parentName, out var parentWords))
                ExtractTypeAndSemantic(parentWords, out semantic);
            if (semantic.Length == 0) return "";
            // 无显式类型线索时使用中性的装饰资源类型，不根据业务词推断组件或技能图标。
            string candidate = "ui_" + (type.Length == 0 ? "deco" : type) + "_" + semantic;
            return Validate(candidate, out _) ? candidate : "";
        }

        private static bool TryWords(string value, out List<string> words)
        {
            words = new List<string>();
            value = StripBindingPrefixes(value);
            if (string.IsNullOrWhiteSpace(value) || !Regex.IsMatch(value, @"\A[A-Za-z0-9_\s-]+\z", RegexOptions.CultureInvariant))
                return false;
            string split = Regex.Replace(value, @"([A-Z]+)([A-Z][a-z])", "$1_$2");
            split = Regex.Replace(split, @"([a-z0-9])([A-Z])", "$1_$2");
            words.AddRange(Regex.Split(split.ToLowerInvariant(), @"[_\s-]+").Where(word => word.Length != 0));
            while (words.Count != 0 && BindingPrefixes.Contains(words[0])) words.RemoveAt(0);
            return words.Count != 0 && !words.Any(word => HashToken.IsMatch(word));
        }

        private static string StripBindingPrefixes(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            // 原始前缀可能包含多个 PascalCase 词，必须在拆词前按完整前缀剥离。
            var prefixes = new HashSet<string>(BindingPrefixes, StringComparer.OrdinalIgnoreCase);
            foreach (string prefix in PsdComponentPrefixRules.GetValidationPrefixes().Values)
                prefixes.Add(prefix);
            string[] ordered = prefixes.OrderByDescending(prefix => prefix.Length)
                .ThenBy(prefix => prefix, StringComparer.Ordinal).ToArray();
            value = value.Trim();
            bool removed;
            do
            {
                removed = false;
                foreach (string prefix in ordered)
                {
                    if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    if (value.Length != prefix.Length)
                    {
                        char next = value[prefix.Length];
                        bool separator = next == '_' || next == '-' || char.IsWhiteSpace(next);
                        char previous = value[prefix.Length - 1];
                        bool previousIsLowerOrDigit = previous >= 'a' && previous <= 'z' ||
                            previous >= '0' && previous <= '9';
                        bool nextStartsPascalWord = prefix.Length + 1 < value.Length &&
                            value[prefix.Length + 1] >= 'a' && value[prefix.Length + 1] <= 'z';
                        // 大写词内部不算边界：GOLD/TEXTURE 不能被 GO/TEXT 截断。
                        bool pascalBoundary = next >= 'A' && next <= 'Z' &&
                            (previousIsLowerOrDigit || nextStartsPascalWord);
                        if (!separator && !pascalBoundary) continue;
                    }
                    value = value.Substring(prefix.Length).TrimStart('_', '-', ' ', '\t', '\r', '\n');
                    removed = true;
                    break;
                }
            } while (removed && value.Length != 0);
            return value;
        }

        private static string ExtractTypeAndSemantic(List<string> words, out string semantic)
        {
            string type = "";
            var semantics = new List<string>();
            foreach (string word in words)
            {
                if (Types.TryGetValue(word, out string found)) type = found;
                else semantics.Add(word);
            }
            semantic = semantics.Any(IsSemantic) ? string.Join("_", semantics) : "";
            return type;
        }

        private static bool IsSemantic(string word)
        {
            return word.Length != 0 && word[0] >= 'a' && word[0] <= 'z' &&
                !NonSemantic.Contains(word) && !HashToken.IsMatch(word);
        }
    }
}
