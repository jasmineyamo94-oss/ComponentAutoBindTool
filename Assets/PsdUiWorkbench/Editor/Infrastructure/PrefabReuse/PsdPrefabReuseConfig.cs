using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    [Serializable]
    internal sealed class PsdPrefabReuseData
    {
        [Serializable]
        private struct SourceEntry
        {
            public int Id;
            public int Key;
            public string Name;
        }
        [Serializable]
        private struct ReferenceEntry
        {
            public int Id;
            public int SourceId;
        }
        [SerializeField] private List<SourceEntry> _sources = new List<SourceEntry>();
        [SerializeField] private List<ReferenceEntry> _references = new List<ReferenceEntry>();
        [SerializeField] private int _nextKey = 1;

        public PsdPrefabReuseState Read()
        {
            var sources = new List<PsdPrefabReuseSource>();
            var ids = new HashSet<int>();
            foreach (var entry in _sources ?? new List<SourceEntry>())
            {
                if (!ids.Add(entry.Id)) throw new InvalidOperationException("复用配置包含重复的源节点 ID。");
                sources.Add(new PsdPrefabReuseSource(entry.Id, entry.Key, entry.Name));
            }
            var references = new Dictionary<int, int>();
            foreach (var entry in _references ?? new List<ReferenceEntry>())
            {
                if (references.ContainsKey(entry.Id)) throw new InvalidOperationException("复用配置包含重复的引用节点 ID。");
                references.Add(entry.Id, entry.SourceId);
            }
            var state = new PsdPrefabReuseState(sources, references, _nextKey);
            PsdPrefabReuseRules.ValidateState(state);
            return state;
        }

        public static PsdPrefabReuseData From(PsdPrefabReuseState state)
            => new PsdPrefabReuseData
            {
                _sources = state.Sources.Values.OrderBy(source => source.NodeId).Select(source => new SourceEntry
                    { Id = source.NodeId, Key = source.Key, Name = source.PrefabName }).ToList(),
                _references = state.References.OrderBy(pair => pair.Key).Select(pair => new ReferenceEntry
                    { Id = pair.Key, SourceId = pair.Value }).ToList(),
                _nextKey = state.NextKey
            };
    }

    public sealed class PsdPrefabReuseConfig : ScriptableObject
    {
        [SerializeField] private string _assetGuid;
        [SerializeField] private PsdPrefabReuseData _data = new PsdPrefabReuseData();
        public string AssetGuid => _assetGuid;
        public PsdPrefabReuseState Read() => (_data ?? new PsdPrefabReuseData()).Read();

        internal void Write(string assetGuid, PsdPrefabReuseState state)
        {
            _assetGuid = assetGuid;
            _data = PsdPrefabReuseData.From(state);
        }
    }

    // 独立的内存撤销载体使首次创建也能原子删除/重建资产，不依赖持久资产销毁的编辑器差异。
    internal sealed class PsdPrefabReuseUndoRecord : ScriptableObject
    {
        [SerializeField] private bool _exists;
        [SerializeField] private PsdPrefabReuseData _data = new PsdPrefabReuseData();
        public bool Exists => _exists;
        public PsdPrefabReuseState Read() => _data.Read();
        public void Write(bool exists, PsdPrefabReuseState state)
        {
            _exists = exists;
            _data = PsdPrefabReuseData.From(state);
        }
    }
}
