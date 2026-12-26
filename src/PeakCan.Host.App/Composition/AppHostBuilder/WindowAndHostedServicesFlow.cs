using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Modules;
using PeakCan.Host.App.Workspace.Recovery;

namespace PeakCan.Host.App.Composition;

public partial class AppHostBuilder
{
    // Flow G: Window + hosted services (Task 13 + earlier).
    // AppShell STA factory + SinkWiringService hosted service.
    // Extracted from Build() verbatim per W11 D5.

    /// <summary>
    /// Register Window + hosted services (AppShell + SinkWiringService).
    /// Extracted from Build() body as a private helper (W11 R3 mitigation).
    /// </summary>
    private void RegisterWindowAndHostedServices(IServiceCollection services)
    {
        // 9a（Task 14）：视图状态 codec 目录。工作区运行时用它捕获/恢复各视图的
        // 会话状态；9a 没有生产 codec，注册空目录让壳与协调器共用同一实例。
        services.AddSingleton<WorkspaceViewStateCodecRegistry>();

        // 壳编排所需的领域 VM 集合：与 AppShellViewModel 共用同一批 DI 单例。
        // 壳、控制器与测试目录通过它访问领域状态，不再从 AppShellViewModel 透传投影。
        services.AddSingleton(sp => new ShellDomainViewModels(
            sp.GetRequiredService<TraceViewModel>(),
            sp.GetRequiredService<DbcViewModel>(),
            sp.GetRequiredService<ReplayViewModel>(),
            sp.GetRequiredService<ScriptViewModel>(),
            sp.GetRequiredService<TransmitViewModel>(),
            sp.GetRequiredService<SignalViewModel>(),
            sp.GetRequiredService<StatsViewModel>(),
            sp.GetRequiredService<HilViewModel>(),
            sp.GetRequiredService<EcuScriptEditorViewModel>(),
            sp.GetRequiredService<PeakCan.Host.App.ViewModels.Bench.BenchPanelViewModel>(),
            sp.GetRequiredService<PeakCan.Host.App.ViewModels.Xcp.XcpViewModel>()));

        // Phase 1A：两阶段模块目录。元数据在 Shell 之前收集，运行时绑定在 Shell 构造后完成。
        services.AddSingleton<IFeatureModule, RemainingViewsFeatureModule>();
        services.AddSingleton<IFeatureModule, ReplayFeatureModule>();
        services.AddSingleton<IFeatureModule, ScriptFeatureModule>();
        services.AddSingleton<IFeatureModule, UdsFeatureModule>();
        services.AddSingleton<IFeatureModule, RecordFeatureModule>();
        services.AddSingleton<ShellModuleMetadataCatalog>(sp =>
            ShellModuleMetadataCatalog.Build(sp.GetServices<IFeatureModule>(), sp));

        // 9c Task 9：进程级恢复门闩单例。启动解析成功即关门，后续由 Task 17
        // 接到旧 AutoSaver 与用户 Open 上；壳与协调器必须拿到同一个实例。
        services.AddSingleton<WorkspaceRestoreGate>();
        // 9c Task 17：接口转发必须指向同一个具体单例；AutoSaver 构造注入
        // IWorkspaceRestoreGate，用户 Open 侧（AppShellViewModel）也用接口。
        services.AddSingleton<IWorkspaceRestoreGate>(sp =>
            sp.GetRequiredService<WorkspaceRestoreGate>());

        // Windows: AppShell is a WPF Window whose ctor requires an STA thread
        // (xunit's MTA threadpool cannot instantiate it). Register via a
        // factory that the host resolves on demand; production callers must
        // resolve AppShell from the STA thread (App.OnStartup qualifies).
        // The factory wires the VM via DataContext so XAML bindings resolve.
        //
        // P2-6 review r1: this factory is the SINGLE AppShell registration —
        // App.OnStartup resolves AppShell through it (not `new AppShell`),
        // so both persistence stores are injected in production.
        services.AddSingleton<AppShell>(sp =>
        {
            var windowStateStore = sp.GetRequiredService<WindowStateStore>();
            var layoutStore = sp.GetRequiredService<LayoutStateStore>();
            // P0-5/P2-6: fire-and-forget load of persisted geometry + layout.
            // Both LoadAsync methods have a synchronous body (they read the
            // file and return a completed Task), so _state is populated
            // before the shell's SourceInitialized → ApplyStoredState /
            // RestoreLayout runs. Fires once per host because AppShell and
            // both stores are singletons.
            _ = windowStateStore.LoadAsync(CancellationToken.None);
            _ = layoutStore.LoadAsync(CancellationToken.None);
            // 4e-3：UDS 离线页的「在 AI 中解读」直投单例对话 VM；证据链接的
            // 「回到事务」需要一个可失败的呈现契约——presenter 的生产实现就是
            // 本窗口。它不能进 UdsLogAnalysisViewModel 的 ctor（AppShell 工厂要
            // 解析该 VM，ctor 注入会形成构造循环），所以在构造后回设。
            var udsLogAnalysis = sp.GetRequiredService<
                PeakCan.Host.App.ViewModels.Uds.UdsLogAnalysisViewModel>();
            // 9a（Task 14）：生产组合根必须注入工作区运行时。漏注入没有编译错，
            // 只会让壳静默回退旧 layout.json——旧路径不保存资源/视图状态，是数据丢失。
            var workspaceStore = new WorkspaceStore(new WorkspaceFileStore());
            var workspacePaths = WorkspacePaths.Default;
            var workspaceRecent = new WorkspaceRecentStore(workspacePaths.Recent);
            workspaceRecent.Load();
            // 9c Task 9：门闩由容器持有，壳与协调器共用同一实例。
            var workspaceRestoreGate = sp.GetRequiredService<WorkspaceRestoreGate>();
            var shell = new AppShell
            {
                DataContext = sp.GetRequiredService<AppShellViewModel>(),
                // 壳编排领域 VM 集合：漏注入会在停靠壳初始化时显式抛错，不静默退化。
                DomainServices = sp.GetRequiredService<ShellDomainViewModels>(),
                // P0-5: window-geometry persistence for the main shell.
                WindowStateStore = windowStateStore,
                // P2-6: legacy layout persistence. 工作区路径不读取；保留注入只为
                // legacy 回退路径（测试/设计器）仍能用旧文件。
                LayoutStateStore = layoutStore,
                // 9a §5.3：浮动窗恢复按各显示器 WorkArea 夹取。漏注入没有编译错，
                // 显示器断开后恢复的窗口会停在屏幕外——组合根显式注入并配接线断言。
                WorkspaceScreenGeometry = new PeakCan.Host.App.Workspace.Wpf.WpfWorkspaceScreenGeometry(),
                // P1 防事故：退出时若正在刷写要弹确认。注入 DI 单例，
                // 与 AppShellViewModel（断开确认）和 UDS 视图（关窗确认）用同一条通道。
                Prompt = sp.GetRequiredService<
                    PeakCan.Host.App.Services.Trace.IMessageBoxPrompt>(),
                // 2c：Trace 多实例的两件依赖。缺任何一个，工作区目录会退化成
                // PrimaryOnly 工厂——「新建追踪」在状态栏报「trace#2 加载失败」，
                // 恢复出来的 trace#2 同样打不开。两个属性在 AppShell 里是可空的，
                // 漏注入不会有编译错，只会在运行时静默退化，因此必须在这里显式接上。
                TraceInstanceFactory = sp.GetRequiredService<
                    PeakCan.Host.App.Services.Trace.TraceInstanceFactory>(),
                TraceInstanceHub = sp.GetRequiredService<
                    PeakCan.Host.App.Services.Trace.TraceInstanceHub>(),
                // 9b：Trace 源集合变化必须能把工作区标脏；漏注入时关闭保存不会提示，
                // 新加载的源会丢失。与 TraceInstanceHub 同款显式接线。
                TraceSessionRegistry = sp.GetRequiredService<
                    PeakCan.Host.App.Services.Trace.ITraceSessionRegistry>(),
                // 3b：全局测量协调器。漏了它按钮永远置灰，且没有任何编译错——
                // 与 2c 的 TraceInstanceFactory 同款陷阱，所以这里显式接上并配一条断言。
                MeasurementCoordinator = sp.GetRequiredService<
                    PeakCan.Host.App.Services.Measurement.GlobalMeasurementCoordinator>(),
                // 4e-1：单例 AI 对话 VM + 工具上下文。漏注入时目录里不会有 ai 视图
                // （Build 的可选参数为 null），而菜单项仍然存在——用户点菜单什么也不会
                // 发生，且没有任何报错。与 TraceInstanceFactory 同款静默退化陷阱。
                AiConversationViewModel = sp.GetRequiredService<AiConversationViewModel>(),
                DataSources = sp.GetRequiredService<
                    PeakCan.Host.Core.DataSources.IDataSourceRegistry>(),
                ProjectResources = sp.GetRequiredService<
                    PeakCan.Host.Core.Resources.IProjectResources>(),
                ChatToolContext = sp.GetRequiredService<
                    PeakCan.Host.App.Services.ChatTools.TraceChatToolContext>(),
                UdsLogAnalysis = udsLogAnalysis,
                // 9d：发布器的 warning 必须进生产日志，否则「选中不可发布」只能靠猜。
                // GetRequiredService 取不到会在启动时直接抛错，不做静默兜底。
                OfflineEvidenceLogger = sp.GetRequiredService<
                    Microsoft.Extensions.Logging.ILogger<
                        PeakCan.Host.App.Workspace.Context.UdsOfflineSelectionPublisher>>(),
            };
            // 9c Task 13 / Ruling P21：codec 必须在 shell 构造之后（provider 捕获壳、
            // 按需解析当前 VM）、WorkspaceRuntime 赋值之前注册——协调器首次保存/恢复
            // 前目录必须就绪。registry 是 DI 单例，必须与协调器共用同一实例。
            var viewStateCodecs = sp.GetRequiredService<WorkspaceViewStateCodecRegistry>();
            viewStateCodecs.Register("traceviewer", new TraceViewerWorkspaceCodec(
                () => (shell.DataContext as AppShellViewModel)?.TraceViewer,
                // Finding 1：恢复 warning 必须进生产日志；漏注入会让 Apply
                // 丢弃 report 时用户与诊断日志都看不到。
                sp.GetRequiredService<
                    Microsoft.Extensions.Logging.ILogger<TraceViewerWorkspaceCodec>>()));
            viewStateCodecs.Register("uds.logAnalysis", new UdsLogAnalysisWorkspaceCodec(
                () => (shell.DataContext as AppShellViewModel)?.Uds?.LogAnalysis,
                sp.GetRequiredService<
                    Microsoft.Extensions.Logging.ILogger<UdsLogAnalysisWorkspaceCodec>>()));
            var metadata = sp.GetRequiredService<ShellModuleMetadataCatalog>();
            var modules = sp.GetServices<IFeatureModule>().ToList();
            var runtime = ShellModuleRuntime.Build(metadata, modules, new FeatureModuleBindingContext
            {
                Services = sp,
                LegacyShell = shell.DataContext as AppShellViewModel,
                Presenter = shell,
            });
            shell.ModuleRuntime = runtime;
            // 9a：工作区运行时（协调器/导入/MRU/浮窗恢复的唯一入口）。
            shell.WorkspaceRuntime = new WorkspaceRuntimeServices(
                workspaceStore,
                workspacePaths,
                workspaceRecent,
                viewStateCodecs,
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<WorkspaceCoordinator>>(),
                // 9b：恢复宿主必须是 DI 单例（AppServicesFlow 已注册）；在这里
                // new 第二个会让 ReplayViewModel.StagingServiceFactory 未接线。
                // 资源选择提示是生产 WPF 实现：缺失/变化资源必须由用户显式决策，
                // 绝不静默自动选择。测试壳不注入该项时协调器按取消处理。
                RecoveryHost: sp.GetRequiredService<
                    PeakCan.Host.App.Workspace.Recovery.IWorkspaceRecoveryHost>(),
                ChoicePrompt:
                    new PeakCan.Host.App.Views.Workspace.WpfWorkspaceResourceChoicePrompt(),
                ContentHasher: sp.GetRequiredService<
                    PeakCan.Host.App.Workspace.Recovery.IWorkspaceContentHasher>(),
                RestoreGate: workspaceRestoreGate);
            // 呈现契约回设：UDS 事务回跳的成败依赖它（R3 重要 I3）。
            udsLogAnalysis.Presenter = shell;
            var shellVm = (AppShellViewModel)shell.DataContext;
            sp.GetRequiredService<HilViewModel>().TraceNavigator = new HilTraceNavigator(
                sp.GetRequiredService<PeakCan.Host.App.Services.Trace.TraceSessionRegistry>(),
                sp.GetRequiredService<PeakCan.Host.Analysis.Dbc.DbcService>(),
                () => ((IViewPresenter)shell).TryPresent("traceviewer") ? shellVm.TraceViewer : null,
                () => shellVm.TraceViewer?.IsLoading == true,
                sp.GetRequiredService<PeakCan.Host.Core.Replay.ReplayOptions>());
            return shell;
        });

        // Task 13: hosted service that wires the App-layer sinks
        // (TraceService + BusStatisticsCollector) into ChannelRouter at
        // host startup. Closes the Task 12 gap where the two were
        // registered as singletons but never connected.
        //
        // P0 (flashing feature 2026-07-21): the IsoTpSinkAdapter is the
        // receive-wiring for the UDS stack. IsoTpLayer is already a singleton
        // (registered earlier in Build), so the adapter wraps that same
        // instance — the diagnostic UdsClient (and, later, the flashing
        // pipeline's UdsClient) all share one IsoTpLayer per CAN-ID pair.
        // DI resolves IsoTpLayer into the adapter's ctor automatically; the
        // order here does not matter for resolution but mirrors the
        // attach order in SinkWiringService.StartAsync for readability.
        services.AddSingleton<IsoTpSinkAdapter>();
        services.AddHostedService<SinkWiringService>();
    }
}
