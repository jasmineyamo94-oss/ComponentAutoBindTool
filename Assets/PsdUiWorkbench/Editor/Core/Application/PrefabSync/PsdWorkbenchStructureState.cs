using System;
using System.Collections.Generic;

namespace PsdUiWorkbench.Core
{
    /// <summary>只保存工作台结构覆盖；原始 PSD 节点及其内容不在此处改写。</summary>
    [Serializable]
    public sealed class PsdWorkbenchStructureState
    {
        public string RawStamp = "";
        public List<PsdWorkbenchStructureGroup> Groups = new List<PsdWorkbenchStructureGroup>();
        public List<PsdWorkbenchStructurePlacement> Placements = new List<PsdWorkbenchStructurePlacement>();
        public List<PsdWorkbenchStructureReceipt> Receipts = new List<PsdWorkbenchStructureReceipt>();
    }

    /// <summary>独立于 PSD 图层身份的工作台容器；Key 是 GUID，Id 是保留范围外的负数。</summary>
    [Serializable]
    public sealed class PsdWorkbenchStructureGroup
    {
        public string Key = "";
        public string Name = "";
        public string PrefabGuid = "";
        public long FileId;
        public int Id;
    }

    /// <summary>Order 使用 PSD 从上到下的顺序；HasParent 为 false 时表示文档根。</summary>
    [Serializable]
    public sealed class PsdWorkbenchStructurePlacement
    {
        public int Id;
        public int ParentId;
        public int Order;
        public bool HasParent;
    }

    /// <summary>记录已明确接收的 Prefab 层级，不替代字段同步基线。</summary>
    [Serializable]
    public sealed class PsdWorkbenchStructureReceipt
    {
        public string PrefabGuid = "";
        public string HierarchyStamp = "";
        public string WorkbenchStamp = "";
        public int[] LayerIds = Array.Empty<int>();
        public int[] ParentLayerIds = Array.Empty<int>();
        public int[] OrderLayerIds = Array.Empty<int>();
        public bool ScopedFields;
    }
}
