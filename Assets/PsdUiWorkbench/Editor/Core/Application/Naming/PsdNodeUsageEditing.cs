using System.Collections.Generic;
using System.Linq;

namespace PsdUiWorkbench.Core
{
    internal static class PsdNodeUsageEditing
    {
        // 仅保留旧调用方的数据写入兼容，不再推导或校验组件装配和按钮命中目标。
        internal static bool TrySet(PsdDocumentSnapshot document, PsdNodeNameState current,
            IReadOnlyDictionary<int, PsdNodeUsage> replacements, out PsdNodeNameState candidate)
        {
            candidate = null;
            if (document == null) return false;
            var values = current.Usages.ToDictionary(pair => pair.Key, pair => pair.Value);
            if (replacements != null)
            {
                foreach (var pair in replacements)
                {
                    if (document.Find(pair.Key) == null || pair.Value != null && !pair.Value.IsValid) return false;
                    if (pair.Value == null) values.Remove(pair.Key);
                    else values[pair.Key] = pair.Value;
                }
            }
            candidate = new PsdNodeNameState(current.Overrides, current.RootNameOverride, values, current.PinnedIds);
            return true;
        }

    }
}
