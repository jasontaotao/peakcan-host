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
