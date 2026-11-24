namespace PsdUiWorkbench.Core
{
    public interface IPsdPrefabReuseRepository
    {
        PsdPrefabReuseState Load(string assetGuid);
        void Save(string assetGuid, PsdPrefabReuseState state);
    }
}
