using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace PsdUiWorkbench.Core
{
    public sealed class PsdPrefabReuseSource : IEquatable<PsdPrefabReuseSource>
    {
        public int NodeId { get; }
        public int Key { get; }
        public string PrefabName { get; }

        public PsdPrefabReuseSource(int nodeId, int key, string prefabName)
        {
            NodeId = nodeId;
            Key = key;
            PrefabName = prefabName;
        }

        public bool Equals(PsdPrefabReuseSource other) => other != null && NodeId == other.NodeId && Key == other.Key &&
            string.Equals(PrefabName, other.PrefabName, StringComparison.Ordinal);
        public override bool Equals(object obj) => Equals(obj as PsdPrefabReuseSource);
        public override int GetHashCode() => unchecked((NodeId * 397 ^ Key) * 397 ^ (PrefabName == null ? 0 : StringComparer.Ordinal.GetHashCode(PrefabName)));
    }

    // 保留重导入后消失的 ID；仅用户明确解除关系时删除，不依赖图层名称关联。
    public sealed class PsdPrefabReuseState : IEquatable<PsdPrefabReuseState>
    {
        public IReadOnlyDictionary<int, PsdPrefabReuseSource> Sources { get; }
        public IReadOnlyDictionary<int, int> References { get; }
        public int NextKey { get; }

        public PsdPrefabReuseState(IEnumerable<PsdPrefabReuseSource> sources = null,
            IReadOnlyDictionary<int, int> references = null, int nextKey = 1)
        {
            var sourceCopy = new Dictionary<int, PsdPrefabReuseSource>();
            foreach (var source in sources ?? Enumerable.Empty<PsdPrefabReuseSource>())
            {
                if (source == null) throw new ArgumentException("复用源记录不能为空。", nameof(sources));
                sourceCopy.Add(source.NodeId, source);
            }
            var referenceCopy = new Dictionary<int, int>();
            if (references != null)
                foreach (var pair in references) referenceCopy.Add(pair.Key, pair.Value);
            Sources = new ReadOnlyDictionary<int, PsdPrefabReuseSource>(sourceCopy);
            References = new ReadOnlyDictionary<int, int>(referenceCopy);
            NextKey = nextKey;
        }

        public PsdPrefabReuseSource GetSource(int nodeId)
        {
            if (Sources.TryGetValue(nodeId, out var source)) return source;
            return References.TryGetValue(nodeId, out int sourceId) && Sources.TryGetValue(sourceId, out source) ? source : null;
        }

        public bool IsReplacedDescendant(PsdDocumentSnapshot document, int nodeId)
        {
            var node = document?.Find(nodeId);
            for (var parent = node?.ParentId; parent.HasValue; parent = document.Find(parent.Value)?.ParentId)
                if (References.ContainsKey(parent.Value)) return true;
            return false;
        }

        public bool Equals(PsdPrefabReuseState other)
        {
            if (other == null || NextKey != other.NextKey || Sources.Count != other.Sources.Count || References.Count != other.References.Count) return false;
            foreach (var pair in Sources)
                if (!other.Sources.TryGetValue(pair.Key, out var source) || !pair.Value.Equals(source)) return false;
            foreach (var pair in References)
                if (!other.References.TryGetValue(pair.Key, out int id) || id != pair.Value) return false;
            return true;
        }
        public override bool Equals(object obj) => Equals(obj as PsdPrefabReuseState);
        public override int GetHashCode()
        {
            int hash = NextKey;
            foreach (var pair in Sources) hash ^= pair.Value.GetHashCode();
            foreach (var pair in References) hash ^= unchecked(pair.Key * 7919 ^ pair.Value * 397);
            return hash;
        }
    }
}
