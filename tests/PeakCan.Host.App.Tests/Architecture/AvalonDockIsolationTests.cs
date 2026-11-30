using System.Reflection;
using NetArchTest.Rules;

namespace PeakCan.Host.App.Tests.Architecture;

/// <summary>
/// 停靠库隔离守卫（ADR §8.3）：AvalonDock 只能出现在 <c>IWorkspaceDockHost</c>
/// 适配器实现里。替换停靠库时不得波及 ViewModel / 领域层。
/// </summary>
public class AvalonDockIsolationTests
{
    private static readonly Assembly AppAssembly =
        typeof(PeakCan.Host.App.ViewModels.TraceViewModel).Assembly;

    [Fact]
    public void ViewModels_do_not_depend_on_AvalonDock()
    {
        var result = Types.InAssembly(AppAssembly)
            .That().ResideInNamespaceStartingWith("PeakCan.Host.App.ViewModels")
            .ShouldNot().HaveDependencyOn("AvalonDock")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "AvalonDock leaked into ViewModels: " +
            string.Join(", ", result.FailingTypeNames ?? Array.Empty<string>()));
    }

    [Fact]
    public void Services_do_not_depend_on_AvalonDock()
    {
        // ADR §8.3：AvalonDock 只能出现在 Workspace/Wpf 适配器实现里。
        // Services 是业务/编排层，替换停靠库不得波及。
        var result = Types.InAssembly(AppAssembly)
            .That().ResideInNamespaceStartingWith("PeakCan.Host.App.Services")
            .ShouldNot().HaveDependencyOn("AvalonDock")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "AvalonDock leaked into Services: " +
            string.Join(", ", result.FailingTypeNames ?? Array.Empty<string>()));
    }

    [Fact]
    public void Views_do_not_depend_on_AvalonDock()
    {
        // Views 不能直接持有 AvalonDock 类型；停靠可视化由 Workspace/Wpf 适配器承担。
        var result = Types.InAssembly(AppAssembly)
            .That().ResideInNamespaceStartingWith("PeakCan.Host.App.Views")
            .ShouldNot().HaveDependencyOn("AvalonDock")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "AvalonDock leaked into Views: " +
            string.Join(", ", result.FailingTypeNames ?? Array.Empty<string>()));
    }

    [Fact]
    public void Workspace_outside_Wpf_adapter_does_not_depend_on_AvalonDock()
    {
        // Workspace/Docking、Workspace/Layout、Workspace/EntryBaseline 等领域代码也不得依赖。
        // 仅允许 Workspace/Wpf 下的适配器引用 AvalonDock。
        var result = Types.InAssembly(AppAssembly)
            .That().ResideInNamespaceStartingWith("PeakCan.Host.App.Workspace")
            .And().DoNotResideInNamespaceStartingWith("PeakCan.Host.App.Workspace.Wpf")
            .ShouldNot().HaveDependencyOn("AvalonDock")
            .GetResult();

        Assert.True(
            result.IsSuccessful,
            "AvalonDock leaked into Workspace (non-Wpf): " +
            string.Join(", ", result.FailingTypeNames ?? Array.Empty<string>()));
    }

    [Fact]
    public void AvalonDockWorkspaceHost_is_the_AvalonDock_consumer_anchor()
    {
        // 正向锚点：适配器本身必须依赖 AvalonDock，否则下面的禁令可能对空集
        // vacuous pass（例如包被意外移除或依赖检测失效）。
        var anchor = Types.InAssembly(AppAssembly)
            .That().HaveName("AvalonDockWorkspaceHost")
            .Should().HaveDependencyOn("AvalonDock")
            .GetResult();

        Assert.True(
            anchor.IsSuccessful,
            "AvalonDockWorkspaceHost no longer depends on AvalonDock; " +
            "dependency detection or adapter drifted: " +
            string.Join(", ", anchor.FailingTypeNames ?? Array.Empty<string>()));
    }
}
