using System;
using System.Collections.Generic;
using System.Linq;

namespace PsdUiWorkbench.Core
{
    public sealed partial class PsdSession
    {
        private readonly IPsdPrefabReuseRepository _prefabReuseRepository;
        private PsdPrefabReuseState _prefabReuse = new PsdPrefabReuseState();

        public PsdPrefabReuseState CapturePrefabReuse() => _prefabReuse;

        public void RestorePrefabReuse()
        {
            var state = Document == null ? new PsdPrefabReuseState() :
                (_prefabReuseRepository != null ? _prefabReuseRepository.Load(Document.AssetGuid) : _prefabReuse)
                ?? new PsdPrefabReuseState();
            if (_prefabReuse.Equals(state)) return;
            _prefabReuse = state;
            NotifyContextChanged();
        }

        public bool SetPrefabReuseSource(int id, string prefabName, out string error)
        {
            error = null;
            if (Document == null) return ReuseError("尚未打开 PSD 文档。", out error);
            try
            {
                PsdPrefabReuseRules.RequireUsableRoot(Document, CaptureExport(), id);
                if (_prefabReuse.References.ContainsKey(id)) return ReuseError("引用根不能同时设为复用源，请先解除引用。", out error);
                var sources = _prefabReuse.Sources.ToDictionary(pair => pair.Key, pair => pair.Value);
                int nextKey = _prefabReuse.NextKey;
                int key;
                if (sources.TryGetValue(id, out var previous)) key = previous.Key;
                else
                {
                    if (nextKey == int.MaxValue) return ReuseError("复用标识已用尽，无法新增复用源。", out error);
                    key = nextKey++;
                }
                sources[id] = new PsdPrefabReuseSource(id, key, prefabName);
                var candidate = new PsdPrefabReuseState(sources.Values, _prefabReuse.References, nextKey);
                PsdPrefabReuseRules.Validate(Document, CaptureExport(), candidate);
                return PersistPrefabReuse(candidate, out error);
            }
            catch (InvalidOperationException exception) { return ReuseError(exception.Message, out error); }
        }

        public bool SetPrefabReuseReferences(IEnumerable<int> ids, int sourceId, out string error)
        {
            error = null;
            if (Document == null) return ReuseError("尚未打开 PSD 文档。", out error);
            if (ids == null) return ReuseError("请选择要引用复用源的分组。", out error);
            var targets = ids.Distinct().ToArray();
            if (targets.Length == 0) return ReuseError("请选择要引用复用源的分组。", out error);
            if (!_prefabReuse.Sources.ContainsKey(sourceId)) return ReuseError("请选择同一 PSD 中已有的复用源。", out error);
            try
            {
                var export = CaptureExport();
                PsdPrefabReuseRules.RequireUsableRoot(Document, export, sourceId);
                var references = _prefabReuse.References.ToDictionary(pair => pair.Key, pair => pair.Value);
                foreach (int id in targets)
                {
                    PsdPrefabReuseRules.RequireReferenceRoot(Document, export, id);
                    if (_prefabReuse.Sources.ContainsKey(id)) return ReuseError("复用源不能同时成为引用根，也不能引用自身。", out error);
                    references[id] = sourceId;
                }
                var candidate = new PsdPrefabReuseState(_prefabReuse.Sources.Values, references, _prefabReuse.NextKey);
                PsdPrefabReuseRules.Validate(Document, export, candidate);
                return PersistPrefabReuse(candidate, out error);
            }
            catch (InvalidOperationException exception) { return ReuseError(exception.Message, out error); }
        }

        public bool ClearPrefabReuse(IEnumerable<int> ids, out string error)
        {
            error = null;
            if (Document == null) return ReuseError("尚未打开 PSD 文档。", out error);
            if (ids == null) return ReuseError("请选择要解除的复用关系。", out error);
            var targets = new HashSet<int>(ids);
            var sources = _prefabReuse.Sources.Values.Where(source => !targets.Contains(source.NodeId));
            var references = _prefabReuse.References.Where(pair => !targets.Contains(pair.Key) && !targets.Contains(pair.Value))
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            // 清理不得重新校验已经消失、被合并或排除的旧节点，否则失效关系将无法解除。
            return PersistPrefabReuse(new PsdPrefabReuseState(sources, references, _prefabReuse.NextKey), out error);
        }

        private bool PersistPrefabReuse(PsdPrefabReuseState candidate, out string error)
        {
            error = null;
            if (_prefabReuse.Equals(candidate)) return false;
            try { _prefabReuseRepository?.Save(Document.AssetGuid, candidate); }
            catch (Exception) { return ReuseError("复用配置保存失败，未应用任何更改；请检查配置路径与写入权限。", out error); }
            _prefabReuse = candidate;
            NotifyContextChanged();
            return true;
        }

        private static bool ReuseError(string message, out string error)
        {
            error = message;
            return false;
        }
    }
}
