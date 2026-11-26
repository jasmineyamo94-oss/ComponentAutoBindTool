using System;
using System.Collections.Generic;
using PsdUiWorkbench.Core;
using UnityEngine;

namespace PsdUiWorkbench.Infrastructure
{
    [Serializable]
    public sealed class PsdPrefabSyncVersion
    {
        public string PrefabGuid;
        // 未登记为 0；只存持久身份，几何变化不使配对失效。
        public long ContentFileId;
        // 重建时经旧主关联身份核实并投影到新 Content 的 Workbench 分组；空值沿用旧识别。
        public string CanvasAliasGroupKey;
        // 可选：只有正式新建并重读核实的产物才记录导出证据。
        public string ExportInputStamp;
        public string ExportArtifactHash;
        public string ExportDependencyHash;
        public List<PsdSyncEntry> Entries = new List<PsdSyncEntry>();
        public List<PsdSyncPrefabObject> ObjectsAtExport = new List<PsdSyncPrefabObject>();
        public List<PsdSyncWorkbenchGroup> WorkbenchGroups = new List<PsdSyncWorkbenchGroup>();
        public List<PsdSyncImageParentGroup> ImageParentGroups = new List<PsdSyncImageParentGroup>();
    }

    [Serializable]
    public sealed class PsdSyncWorkbenchGroup
    {
        public string Key;
        public int LocalId;
    }

    [Serializable]
    public sealed class PsdSyncImageParentGroup
    {
        public int GroupLayerId;
        public int HostLayerId;
        public long HostFileId;
        public int[] ChildLayerIds;
        public long[] ChildFileIds;
    }

    [Serializable]
    public sealed class PsdSyncPrefabObject
    {
        public long FileId;
        public string HierarchyPath;
    }

    // 仅编辑器的关联和逐字段基线，不参与运行时或绑定生成。
    public sealed class PsdPrefabSyncConfig : ScriptableObject
    {
        public string PsdGuid, PrimaryPrefabGuid, OriginalStem, ManagedStem;
        public List<PsdPrefabSyncVersion> Versions = new List<PsdPrefabSyncVersion>();
    }
}
