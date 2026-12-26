using Microsoft.Extensions.DependencyInjection;
using PeakCan.Host.App.Services.HilPanel;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Bench;
using PeakCan.Host.App.ViewModels.Xcp;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Views.Bench;
using PeakCan.Host.App.Views.Xcp;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using PeakCan.Host.Core.Resources;

namespace PeakCan.Host.App.Workspace.Modules;

/// <summary>
/// 其余基础视图（trace/dbc/signal/stats/send/traceviewer/hil/ecu/bench/xcp/ai）的模块声明。
/// 工厂全部从 DI 解析同一批单例 VM；TraceViewer 仍经壳的按需创建/释放生命周期。
/// </summary>
public sealed class RemainingViewsFeatureModule : IFeatureModule
{
    public FeatureModuleMetadata DescribeMetadata(IServiceProvider services)
        => new(
            "views.remaining",
            "基础视图",
            BuildViews(services),
            Array.Empty<MeasurementTaskDescriptor>(),
            Array.Empty<ResourceKind>());

    public FeatureModuleBinding Bind(FeatureModuleBindingContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var services = context.Services;
        var traceFactory = services.GetRequiredService<TraceInstanceFactory>();
        var dbc = services.GetRequiredService<DbcViewModel>();
        var signal = services.GetRequiredService<SignalViewModel>();
        var stats = services.GetRequiredService<StatsViewModel>();
        var send = services.GetRequiredService<TransmitViewModel>();
        var hil = services.GetRequiredService<HilViewModel>();
        var ecu = services.GetRequiredService<EcuScriptEditorViewModel>();
        var hilState = services.GetService(typeof(HilPanelStateStore)) as HilPanelStateStore;
        var shell = context.LegacyShell;

        var factories = new Dictionary<string, Func<string, ViewInstance>>(StringComparer.Ordinal)
        {
            ["trace"] = instanceId =>
            {
                var vm = traceFactory.Create(instanceId);
                return new ViewInstance(new TraceView { DataContext = vm }, vm);
            },
            ["dbc"] = _ => new ViewInstance(new DbcView { DataContext = dbc }, dbc),
            ["hil"] = _ => new ViewInstance(
                new HilView { DataContext = hil, PanelStateStore = hilState }, hil),
            ["ecu.editor"] = _ => new ViewInstance(
                new EcuScriptEditorView { DataContext = ecu }, ecu),
            ["traceviewer"] = _ =>
            {
                var vm = shell?.CreateTraceViewerViewModel()
                    ?? throw new InvalidOperationException("traceviewer 需要 AppShellViewModel 管理生命周期");
                try
                {
                    return new ViewInstance(new TraceViewerView(vm), vm);
                }
                catch
                {
                    shell!.DisposeCurrentTraceViewer();
                    throw;
                }
            },
            ["send"] = _ => new ViewInstance(new TransmitView { DataContext = send }, send),
            ["signal.data"] = _ => new ViewInstance(new SignalDataView { DataContext = signal }, signal),
            ["signal.graphics"] = _ => new ViewInstance(
                new SignalGraphicsView { DataContext = signal }, signal),
            ["stats"] = _ => new ViewInstance(new StatsView { DataContext = stats }, stats),
        };

        if (services.GetService(typeof(BenchPanelViewModel)) is BenchPanelViewModel bench)
        {
            factories["bench"] = _ => new ViewInstance(
                new BenchPanelView { DataContext = bench }, bench);
        }

        if (services.GetService(typeof(XcpViewModel)) is XcpViewModel xcp)
        {
            factories["xcp.realtime"] = _ => new ViewInstance(
                new XcpView { DataContext = xcp }, xcp);
        }

        if (services.GetService(typeof(AiConversationViewModel)) is AiConversationViewModel ai)
        {
            factories["ai"] = _ => new ViewInstance(new AiChatView { DataContext = ai }, ai);
        }

        return new FeatureModuleBinding(
            factories,
            Array.Empty<ShellCommandDescriptor>(),
            Array.Empty<ViewStateCodecBinding>(),
            Array.Empty<ViewClosePolicyBinding>());
    }

    private static IReadOnlyList<ViewMetadata> BuildViews(IServiceProvider services)
    {
        var views = new List<ViewMetadata>
        {
            new("trace", "追踪", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Online | ViewCapability.ReadOnly,
                ViewInstancePolicy.Multiple, DefaultPlacement.Docked,
                MenuOrder: 10, MenuGroup: "实时测量", ShortcutText: "Ctrl+1"),
            new("dbc", "DBC", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Offline | ViewCapability.ReadOnly,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                MenuOrder: 20, MenuGroup: "离线分析", ShortcutText: "Ctrl+2"),
            new("hil", "HIL 测试", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Online | ViewCapability.Write,
                ViewInstancePolicy.Single, DefaultPlacement.Floating,
                MenuOrder: 46, MenuGroup: "自动化"),
            new("ecu.editor", "ECU 脚本编辑器", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Offline | ViewCapability.ReadOnly,
                ViewInstancePolicy.Single, DefaultPlacement.Floating,
                MenuOrder: 47, MenuGroup: "自动化"),
            new("traceviewer", "追踪查看器", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Offline | ViewCapability.ReadOnly,
                ViewInstancePolicy.Single, DefaultPlacement.Floating,
                MenuOrder: 48, MenuGroup: "离线分析"),
            new("send", "发送", WorkspaceDockLayoutBuilder.RightCategory,
                ViewCapability.Online | ViewCapability.Write,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                MenuOrder: 50, MenuGroup: "发送与台架", ShortcutText: "Ctrl+Shift+1"),
            new("signal.data", "信号数据", WorkspaceDockLayoutBuilder.RightCategory,
                ViewCapability.Offline | ViewCapability.ReadOnly,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                MenuOrder: 60, MenuGroup: "实时测量"),
            new("signal.graphics", "信号曲线", WorkspaceDockLayoutBuilder.RightCategory,
                ViewCapability.Offline | ViewCapability.ReadOnly,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                MenuOrder: 65, MenuGroup: "实时测量"),
            new("stats", "统计", WorkspaceDockLayoutBuilder.RightCategory,
                ViewCapability.Offline | ViewCapability.ReadOnly,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                MenuOrder: 70, MenuGroup: "实时测量", ShortcutText: "Ctrl+Shift+3"),
        };

        if (HasService<BenchPanelViewModel>(services))
        {
            views.Add(new ViewMetadata(
                "bench", "台架", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Online | ViewCapability.Write,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                MenuOrder: 55, MenuGroup: "发送与台架"));
        }

        if (HasService<XcpViewModel>(services))
        {
            views.Add(new ViewMetadata(
                "xcp.realtime", "XCP", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Online | ViewCapability.Write,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                MenuOrder: 45, MenuGroup: "诊断与标定", ShortcutText: "Ctrl+5"));
        }

        if (HasService<AiConversationViewModel>(services))
        {
            views.Add(new ViewMetadata(
                "ai", "AI 分析", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.ReadOnly,
                ViewInstancePolicy.Single, DefaultPlacement.Hidden,
                MenuOrder: 90, MenuGroup: "离线分析"));
        }

        return views;
    }

    private static bool HasService<T>(IServiceProvider services)
    {
        if (services.GetService(typeof(IServiceProviderIsService)) is IServiceProviderIsService isService)
            return isService.IsService(typeof(T));

        return services.GetService(typeof(T)) is not null;
    }
}
