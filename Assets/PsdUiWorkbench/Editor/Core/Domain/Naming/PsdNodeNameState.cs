using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace PsdUiWorkbench.Core
{
    // 名称覆盖属于工作台配置，不修改 PSD 源节点；消失的稳定 ID 也保留在快照中。
    public sealed class PsdNodeNameState : IEquatable<PsdNodeNameState>
    {
        public const string DefaultRootName = "UIRoot";
        private readonly HashSet<int> _pinnedIds;
        public string RootNameOverride { get; }
        public string RootName => RootNameOverride ?? DefaultRootName;
        public IReadOnlyDictionary<int, string> Overrides { get; }
        public IReadOnlyDictionary<int, PsdNodeUsage> Usages { get; }
        public IReadOnlyCollection<int> PinnedIds { get; }

        public PsdNodeNameState(IReadOnlyDictionary<int, string> overrides = null, string rootNameOverride = null,
            IReadOnlyDictionary<int, PsdNodeUsage> usages = null, IEnumerable<int> pinnedIds = null)
        {
            RootNameOverride = string.IsNullOrEmpty(rootNameOverride) ? null : rootNameOverride;
            var copy = new Dictionary<int, string>();
            if (overrides != null)
                foreach (var pair in overrides) copy.Add(pair.Key, pair.Value);
            Overrides = new ReadOnlyDictionary<int, string>(copy);
            var usageCopy = new Dictionary<int, PsdNodeUsage>();
            if (usages != null)
                foreach (var pair in usages) usageCopy.Add(pair.Key, pair.Value);
            Usages = new ReadOnlyDictionary<int, PsdNodeUsage>(usageCopy);
            _pinnedIds = pinnedIds != null ? new HashSet<int>(pinnedIds) : new HashSet<int>();
            PinnedIds = new ReadOnlyCollection<int>(new List<int>(_pinnedIds));
        }

        public string Resolve(PsdNode node)
        {
            if (node == null) throw new ArgumentNullException(nameof(node));
            return Overrides.TryGetValue(node.Id, out string name) ? name : node.Name;
        }

        public PsdNodeUsage GetUsage(int id) => Usages.TryGetValue(id, out var usage) ? usage : null;
        public bool IsPinned(int id) => _pinnedIds.Contains(id);

        public bool Equals(PsdNodeNameState other)
            => HasSameNamesAndUsages(other) && _pinnedIds.SetEquals(other._pinnedIds);

        internal bool HasSameNamesAndUsages(PsdNodeNameState other)
        {
            if (other == null || !string.Equals(RootName, other.RootName, StringComparison.Ordinal) ||
                Overrides.Count != other.Overrides.Count || Usages.Count != other.Usages.Count) return false;
            foreach (var pair in Overrides)
                if (!other.Overrides.TryGetValue(pair.Key, out string value) ||
                    !string.Equals(pair.Value, value, StringComparison.Ordinal)) return false;
            foreach (var pair in Usages)
                if (!other.Usages.TryGetValue(pair.Key, out var usage) || !Equals(pair.Value, usage)) return false;
            return true;
        }

        public override bool Equals(object obj) => obj is PsdNodeNameState other && Equals(other);

        public override int GetHashCode()
        {
            int hash = StringComparer.Ordinal.GetHashCode(RootName);
            foreach (var pair in Overrides)
                hash ^= unchecked(pair.Key * 397) ^ (pair.Value == null ? 0 : StringComparer.Ordinal.GetHashCode(pair.Value));
            foreach (var pair in Usages)
                hash ^= unchecked(pair.Key * 7919) ^ (pair.Value?.GetHashCode() ?? 0);
            foreach (int id in _pinnedIds)
                hash ^= unchecked(id * 104729 + 486187739);
            return hash;
        }
    }
}
