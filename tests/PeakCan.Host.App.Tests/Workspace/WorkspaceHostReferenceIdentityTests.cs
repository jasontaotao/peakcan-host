using FluentAssertions;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceHostReferenceIdentityTests
{
    [Fact]
    public void Detach_Then_Reattach_Keeps_Same_View_And_Vm_Instances()
    {
        var host = new InMemoryWorkspaceDockHost();
        var view = new object();
        var vm = new object();
        host.Attach("trace-a", view, vm);

        host.Detach("trace-a");
        host.Reattach("trace-a");

        host.GetView("trace-a").Should().BeSameAs(view);
        host.GetViewModel("trace-a").Should().BeSameAs(vm);
    }

    [Fact]
    public void Attach_Same_Id_Twice_Throws()
    {
        var host = new InMemoryWorkspaceDockHost();
        host.Attach("trace-a", new object(), new object());

        var act = () => host.Attach("trace-a", new object(), new object());

        act.Should().Throw<InvalidOperationException>().WithMessage("*trace-a*");
    }

    [Fact]
    public void Detach_Unknown_Id_Throws()
    {
        var host = new InMemoryWorkspaceDockHost();
        var act = () => host.Detach("nope");
        act.Should().Throw<InvalidOperationException>().WithMessage("*nope*");
    }
}
