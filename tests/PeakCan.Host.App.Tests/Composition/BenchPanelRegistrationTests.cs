using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Composition;

/// <summary>
/// 台架面板组合根（Task 18）：面板服务族全部 singleton——hub 的订阅集、
/// 调度器的状态与布局 store 必须在所有消费方之间共享同一实例。
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public class BenchPanelRegistrationTests
{
    [Fact]
    public void Bench_Services_Are_Registered_As_Singletons()
    {
        using var host = new AppHostBuilder().Build();
        var sp = host.Services;

        sp.GetRequiredService<BenchFrameHub>().Should().BeSameAs(sp.GetRequiredService<BenchFrameHub>());
        sp.GetRequiredService<BenchPanelStore>().Should().BeSameAs(sp.GetRequiredService<BenchPanelStore>());
        sp.GetRequiredService<BenchCyclicScheduler>().Should().BeSameAs(sp.GetRequiredService<BenchCyclicScheduler>());
        sp.GetRequiredService<BenchPanelViewModel>().Should().BeSameAs(sp.GetRequiredService<BenchPanelViewModel>());
    }

    [Fact]
    public void Panel_Vm_Exposes_The_Toolbar_Commands_Bound_By_The_View()
    {
        using var host = new AppHostBuilder().Build();
        var vm = host.Services.GetRequiredService<BenchPanelViewModel>();

        // XAML 绑定是运行期解析：漏生成命令不会编译失败，只会让按钮静默无效。
        vm.AddSignalsCommand.Should().NotBeNull();
        vm.SendOnceCommand.Should().NotBeNull();
        vm.StartCommand.Should().NotBeNull();
        vm.StopCommand.Should().NotBeNull();
        vm.StopAllGroupsCommand.Should().NotBeNull();
    }
}
