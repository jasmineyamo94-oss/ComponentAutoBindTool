namespace PsdUiWorkbench.Core
{
    public interface IPsdNodeNameRepository
    {
        PsdNodeNameState Load(string assetGuid);
        void Save(string assetGuid, PsdNodeNameState state);
    }

    // 可选的编辑器事务能力。只在命名成功落盘后的同一撤销组中登记会话状态。
    public interface IPsdNodeNameUndoRepository : IPsdNodeNameRepository
    {
        void SaveWithRelatedUndo(string assetGuid, PsdNodeNameState state, System.Action registerRelatedUndo);
    }
}
