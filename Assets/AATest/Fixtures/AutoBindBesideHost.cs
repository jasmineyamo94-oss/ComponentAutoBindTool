using ComponentAutoBindTool.Core;
using ComponentAutoBindTool.ViewCore;
using VContainer;

namespace ComponentAutoBindTool.Tests
{
    [AutoBindCodeBesideHost]
    public partial class AutoBindBesideHost : ViewBase
    {
        public override void ConfigureWindow(IContainerBuilder builder) { }
    }

    public sealed class AutoBindBesideHostDerived : AutoBindBesideHost { }
}
