using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    // 仅保存工作台结构覆盖，不持有 PSD、Prefab 或场景对象引用。
    public sealed class PsdWorkbenchStructureConfig : ScriptableObject
    {
        [SerializeField] private string _psdGuid;
        [SerializeField] private string _stateJson;

        public string PsdGuid => _psdGuid;
        internal string StateJson => _stateJson;

        internal void Write(string psdGuid, string stateJson)
        {
            _psdGuid = psdGuid;
            _stateJson = stateJson;
        }
    }
}
