using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels.Bench;
using PeakCan.Host.Core.Services;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.Composition;

public partial class AppHostBuilder
{
    // Flow: 台架面板（Bench Panel）。面板自己的服务族放这里，避免
    // AppServicesFlow 继续膨胀（spec 2026-11-27）。
    /// <summary>
    /// 注册台架面板的整条服务链：帧快照 hub → 布局 store → 多报文周期调度器
    /// → singleton VM（AppShell 菜单与 ViewSwitchFlow 共用同一实例）。
    /// </summary>
    private void RegisterBenchPanel(IServiceCollection services)
    {
        // 读回 sink：SinkWiringService 在 host 启动时挂到 ChannelRouter。
        services.AddSingleton<BenchFrameHub>();
        services.AddSingleton(sp => new BenchPanelStore(
            sp.GetRequiredService<ILogger<BenchPanelStore>>()));
        services.AddSingleton(sp => new BenchCyclicScheduler(
            sp.GetRequiredService<ITimerFactory>(),
            sp.GetRequiredService<DbcEncodeService>(),
            sp.GetRequiredService<SendService>(),
            sp.GetRequiredService<BenchFrameHub>(),
            sp.GetRequiredService<ILogger<BenchCyclicScheduler>>()));
        // 面板 VM 的 prompt 是可选依赖：MS DI 的工厂不回填可选参数，必须显式
        // GetService 转发（否则生产环境点「启动」永远不弹确认清单）。
        services.AddSingleton(sp => new BenchPanelViewModel(
            sp.GetRequiredService<DbcService>(),
            sp.GetRequiredService<BenchPanelStore>(),
            sp.GetRequiredService<BenchCyclicScheduler>(),
            sp.GetRequiredService<BenchFrameHub>(),
            sp.GetRequiredService<SendService>(),
            sp.GetRequiredService<ILogger<BenchPanelViewModel>>(),
            sp.GetService<IMessageBoxPrompt>()));
    }
}
