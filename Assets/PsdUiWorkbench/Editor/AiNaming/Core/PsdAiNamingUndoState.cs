using UnityEngine;

namespace PsdUiWorkbench.AiNaming
{
    // Unity 只撤销会话游标。草稿本身由当前控制器持有，不写入 PSD 命名配置。
    internal sealed class PsdAiNamingUndoState : ScriptableObject
    {
        [SerializeField] private int _step;
        internal int Step { get => _step; set => _step = value; }
    }
}
