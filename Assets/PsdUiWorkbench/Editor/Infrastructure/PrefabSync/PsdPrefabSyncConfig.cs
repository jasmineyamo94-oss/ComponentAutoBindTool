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
        public List<PsdSyncScrollList> ScrollListGroups = new List<PsdSyncScrollList>();
        // 正式导出中位于复用资产内部的标记，只记输入，不授予主 Prefab 模板身份。
        public int[] ScrollListInputOnlyLayerIds;
        [SerializeField] internal List<PsdKeptPrefabPosition> KeptPrefabPositions = new List<PsdKeptPrefabPosition>();
    }

    // 只记录用户已审核的几何，不进入导出计划或逐字段基线。
    [Serializable]
    internal sealed class PsdKeptPrefabPosition
    {
        public int LayerId, PsdParentId, WorkbenchParentId;
        public long FileId, PrefabParentFileId, ContentFileId;
        public Vector2 CanvasSize, PsdCenter, WorkbenchCenter, PrefabCenter;

        internal bool IsValid => LayerId != 0 && FileId != 0 && PrefabParentFileId != 0 &&
            CanvasSize.x > 0 && CanvasSize.y > 0 &&
            Finite(CanvasSize) && Finite(PsdCenter) && Finite(WorkbenchCenter) && Finite(PrefabCenter);

        internal bool Matches(PsdKeptPrefabPosition other) => other != null &&
            LayerId == other.LayerId && FileId == other.FileId && ContentFileId == other.ContentFileId &&
            PsdParentId == other.PsdParentId && WorkbenchParentId == other.WorkbenchParentId &&
            PrefabParentFileId == other.PrefabParentFileId && CanvasSize.Equals(other.CanvasSize) &&
            Near(PsdCenter, other.PsdCenter) && Near(WorkbenchCenter, other.WorkbenchCenter) &&
            Near(PrefabCenter, other.PrefabCenter);

        private static bool Finite(Vector2 value)
            => PsdPrefabSyncSnapshotReader.Finite(value.x) && PsdPrefabSyncSnapshotReader.Finite(value.y);

        private static bool Near(Vector2 left, Vector2 right) => (left - right).sqrMagnitude <= 0.000001f;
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
    public sealed class PsdSyncScrollList
    {
        public int GroupLayerId;
        public long RootFileId, ViewportFileId, ContentFileId;
        public int[] ChildLayerIds;
        public long[] ChildFileIds;
        public Vector2[] ChildPositions;
        public string[] ChildLayoutStamps;
        public long[] WrapperFileIds;
        public string TemplateStamp;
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
