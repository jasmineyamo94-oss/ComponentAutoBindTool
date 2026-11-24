using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace PsdUiWorkbench.Core
{
    // 前缀由独立集成层提供；工作台不引用任何绑定框架类型。
    public static class PsdComponentPrefixRules
    {
        private static Func<IReadOnlyDictionary<string, string>> _provider;
        private static Func<IReadOnlyDictionary<string, string>> _validationProvider;
        public static string LastError { get; private set; } = string.Empty;
        public static string LastValidationError { get; private set; } = string.Empty;

        public static void Register(Func<IReadOnlyDictionary<string, string>> provider,
            Func<IReadOnlyDictionary<string, string>> validationProvider = null)
        {
            _provider = provider ?? throw new ArgumentNullException(nameof(provider));
            _validationProvider = validationProvider;
            LastError = string.Empty;
            LastValidationError = string.Empty;
        }

        public static void Clear()
        {
            _provider = null;
            _validationProvider = null;
            LastError = string.Empty;
            LastValidationError = string.Empty;
        }

        public static IReadOnlyDictionary<string, string> GetPrefixes()
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            LastError = string.Empty;
            try
            {
                var supplied = _provider?.Invoke();
                var owners = new Dictionary<string, string>(StringComparer.Ordinal);
                if (supplied != null)
                    foreach (var pair in supplied)
                    {
                        if (!IsPrefix(pair.Value))
                            throw new InvalidOperationException($"组件类型 {pair.Key} 的命名前缀“{pair.Value}”无效：必须以英文字母开头，且仅包含英文字母和数字。");
                        if (owners.TryGetValue(pair.Value, out string owner))
                            throw new InvalidOperationException($"组件类型 {owner} 和 {pair.Key} 共用了命名前缀“{pair.Value}”，无法唯一解析。");
                        owners.Add(pair.Value, pair.Key);
                        values.Add(pair.Key, pair.Value);
                    }
            }
            catch (Exception exception)
            {
                // 前缀是可选能力：配置或集成故障只能禁用规则，不能阻断普通命名及视觉导出。
                values.Clear();
                LastError = "组件前缀规则不可用：" + exception.Message;
            }
            return new ReadOnlyDictionary<string, string>(values);
        }

        public static IReadOnlyDictionary<string, string> GetValidationPrefixes()
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            LastValidationError = string.Empty;
            try
            {
                // 旧集成没有独立命名表时仍兼容推荐表；两条诊断路径互不覆盖。
                var supplied = (_validationProvider ?? _provider)?.Invoke();
                var owners = new HashSet<string>(StringComparer.Ordinal);
                if (supplied != null)
                    foreach (var pair in supplied)
                    {
                        if (!IsPrefix(pair.Value))
                            throw new InvalidOperationException($"命名前缀“{pair.Value}”无效：必须以英文字母开头，且仅包含英文字母和数字。");
                        if (_validationProvider == null && !owners.Add(pair.Value))
                            throw new InvalidOperationException($"多个组件类型共用了命名前缀“{pair.Value}”，无法唯一解析。");
                        values[pair.Key] = pair.Value;
                    }
            }
            catch (Exception exception)
            {
                values.Clear();
                LastValidationError = "名称前缀规则不可用：" + exception.Message;
            }
            return new ReadOnlyDictionary<string, string>(values);
        }

        public static bool TrySplitName(string name, out string prefixes, out string semantic)
            => TrySplitName(name, GetValidationPrefixes(), out prefixes, out semantic);

        public static bool TrySplitName(string name, IReadOnlyDictionary<string, string> rules,
            out string prefixes, out string semantic)
        {
            prefixes = string.Empty;
            semantic = name;
            if (string.IsNullOrEmpty(name) || rules == null) return false;
            string[] parts = name.Split('_');
            if (parts.Length < 2 || string.IsNullOrEmpty(parts[parts.Length - 1])) return false;
            var known = new HashSet<string>(rules.Values.Where(IsPrefix), StringComparer.Ordinal);
            // 未知段绝不当作前缀修复，也不只拆出名称中的部分合法段。
            for (int i = 0; i < parts.Length - 1; i++)
                if (!known.Contains(parts[i])) return false;
            prefixes = string.Join("_", parts, 0, parts.Length - 1);
            semantic = parts[parts.Length - 1];
            return true;
        }

        public static string Compose(string semantic, string componentKind)
            => string.Equals(componentKind, "None", StringComparison.Ordinal)
                ? semantic : Compose(semantic, componentKind, GetPrefixes());

        public static string Compose(string semantic, string componentKind, IReadOnlyDictionary<string, string> rules)
        {
            if (string.Equals(componentKind, "None", StringComparison.Ordinal)) return semantic;
            if (componentKind == null || rules == null || !rules.TryGetValue(componentKind, out string prefix))
                throw new InvalidOperationException($"未配置组件类型 {componentKind ?? "（空）"} 的有效命名前缀。");
            if (!IsPrefix(prefix))
                throw new InvalidOperationException($"组件类型 {componentKind} 的命名前缀“{prefix}”无效：必须以英文字母开头，且仅包含英文字母和数字。");
            return prefix + "_" + semantic;
        }

        private static bool IsPrefix(string prefix)
        {
            if (string.IsNullOrEmpty(prefix) || prefix.Length > 128 ||
                !(prefix[0] >= 'A' && prefix[0] <= 'Z' || prefix[0] >= 'a' && prefix[0] <= 'z')) return false;
            return prefix.All(c => c >= 'A' && c <= 'Z' || c >= 'a' && c <= 'z' || c >= '0' && c <= '9');
        }
    }
}
