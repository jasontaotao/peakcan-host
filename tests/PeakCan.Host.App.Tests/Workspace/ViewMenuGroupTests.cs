using FluentAssertions;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class ViewMenuGroupTests
{
    private static ViewDescriptor Descriptor(
        string id, int order = 0, string? group = null)
        => new(id, $"标题-{id}", "main",
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => throw new InvalidOperationException("菜单派生不得调用工厂"),
            MenuOrder: order, MenuGroup: group);

    [Fact]
    public void MenuGroups_Use_Fixed_Group_Order_And_Sort_Within_Group()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(Descriptor("b", order: 20, group: "实时测量"));
        registry.Register(Descriptor("a", order: 10, group: "实时测量"));
        registry.Register(Descriptor("c", order: 5, group: "自动化"));

        var groups = registry.MenuGroups();

        groups.Select(g => g.Title).Should().Equal("实时测量", "自动化");
        groups[0].Views.Select(v => v.ViewTypeId).Should().Equal("a", "b");
        groups[1].Views.Select(v => v.ViewTypeId).Should().Equal("c");
    }

    [Fact]
    public void MenuGroups_Put_Unlabeled_And_Unknown_Group_Views_In_Other_Last()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(Descriptor("a", order: 10, group: "实时测量"));
        registry.Register(Descriptor("b", order: 5));
        registry.Register(Descriptor("c", order: 1, group: "拼错的组名"));

        var groups = registry.MenuGroups();

        groups.Select(g => g.Title).Should().Equal("实时测量", WorkspaceViewRegistry.OtherMenuGroupTitle);
        groups[^1].Views.Select(v => v.ViewTypeId).Should().Equal("c", "b");
    }

    [Fact]
    public void MenuGroups_Do_Not_Invoke_Factories()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(Descriptor("a", group: "实时测量"));

        var act = () => registry.MenuGroups();

        act.Should().NotThrow("菜单派生是纯查询，工厂只能在用户打开视图时调用");
    }
}
