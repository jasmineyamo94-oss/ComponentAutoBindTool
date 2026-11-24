using System;

namespace ComponentAutoBindTool.Core
{
    // 仅声明编辑器生成路径契约；不参与运行时绑定，不向派生宿主隐式传播。
    [AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
    public sealed class AutoBindCodeBesideHostAttribute : Attribute
    {
    }
}
