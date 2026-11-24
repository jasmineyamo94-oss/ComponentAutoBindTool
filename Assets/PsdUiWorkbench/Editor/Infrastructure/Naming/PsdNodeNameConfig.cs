using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    public sealed class PsdNodeNameConfig : ScriptableObject
    {
        [Serializable]
        private struct Entry
        {
            public int Id;
            public string Name;
        }

        [Serializable]
        private struct UsageEntry
        {
            public int Id;
            public PsdNodeUsageKind Kind;
            public bool ExposeToCode;
            public bool HasHitTarget;
            public int HitTargetLayerId;
            public PsdNodeUsageSource Source;
        }

        [SerializeField] private string _assetGuid;
        [SerializeField] private string _rootName;
        [SerializeField] private List<Entry> _overrides = new List<Entry>();
        [SerializeField] private List<UsageEntry> _usages = new List<UsageEntry>();
        [SerializeField] private List<int> _pinnedIds = new List<int>();
        public string AssetGuid => _assetGuid;

        public PsdNodeNameState Read()
        {
            var names = new Dictionary<int, string>();
            foreach (var entry in _overrides)
            {
                if (!PsdNodeNaming.IsValid(entry.Name) || names.ContainsKey(entry.Id))
                    throw new InvalidOperationException("命名配置包含无效名称或重复节点 ID。");
                names.Add(entry.Id, entry.Name);
            }
            if (!string.IsNullOrEmpty(_rootName) && !PsdNodeNaming.IsValidRoot(_rootName))
                throw new InvalidOperationException("文档根名称无效。");
            var usages = new Dictionary<int, PsdNodeUsage>();
            // 旧用途作为不透明兼容数据保留，未知枚举不再阻止纯命名读取和保存。
            foreach (var entry in _usages ?? new List<UsageEntry>())
            {
                var usage = new PsdNodeUsage(entry.Kind, entry.ExposeToCode,
                    entry.HasHitTarget ? (int?)entry.HitTargetLayerId : null, entry.Source);
                if (usages.ContainsKey(entry.Id))
                    throw new InvalidOperationException("旧用途配置包含重复节点 ID。");
                usages.Add(entry.Id, usage);
            }
            return new PsdNodeNameState(names, _rootName, usages, _pinnedIds);
        }

        internal void Write(string assetGuid, PsdNodeNameState state)
        {
            _assetGuid = assetGuid;
            _rootName = state.RootNameOverride;
            _overrides = state.Overrides.OrderBy(p => p.Key).Select(p => new Entry { Id = p.Key, Name = p.Value }).ToList();
            _usages = state.Usages.OrderBy(p => p.Key).Select(p => new UsageEntry
            {
                Id = p.Key,
                Kind = p.Value.Kind,
                ExposeToCode = p.Value.ExposeToCode,
                HasHitTarget = p.Value.HitTargetLayerId.HasValue,
                HitTargetLayerId = p.Value.HitTargetLayerId.GetValueOrDefault(),
                Source = p.Value.Source
            }).ToList();
            _pinnedIds = state.PinnedIds.OrderBy(id => id).ToList();
        }
    }
}
