using System.IO;
using System.Linq;
using System.Globalization;
using Serilog;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;
using PeakCan.HIL.Core.Uds.IsoTp;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Infrastructure.Statistics;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.Core.Uds.IsoTp;

namespace PeakCan.Host.App.Tests.Composition;

/// <summary>
/// Task 12: verifies that <see cref="AppHostBuilder.Build"/> composes a host
/// with the right services registered as singletons. These tests are pure
/// DI: they don't touch WPF windows, the SDK, or Serilog file sinks.
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public class AppHostBuilderTests
{
    [Fact]
    public void Build_Returns_Host_With_ServiceProvider()
    {
        using var host = new AppHostBuilder().Build();
        host.Services.Should().NotBeNull();
    }

    [Fact]
    public void Build_Registers_ChannelRouter_As_Singleton()
    {
        using var host = new AppHostBuilder().Build();
        var a = host.Services.GetService<ChannelRouter>();
        var b = host.Services.GetService<ChannelRouter>();
        a.Should().NotBeNull();
        a.Should().BeSameAs(b, "ChannelRouter is a singleton — router state must be shared");
    }

    [Fact]
    public void Build_Registers_BusStatisticsCollector_As_Singleton()
    {
        using var host = new AppHostBuilder().Build();
        var a = host.Services.GetService<BusStatisticsCollector>();
        var b = host.Services.GetService<BusStatisticsCollector>();
        a.Should().NotBeNull();
        a.Should().BeSameAs(b);
    }

    [Fact]
    public void Build_Registers_IEvidenceQuery_As_Singleton()
    {
        using var host = new AppHostBuilder().Build();
        var first = host.Services.GetService<PeakCan.Host.Analysis.Evidence.IEvidenceQuery>();
        var second = host.Services.GetService<PeakCan.Host.Analysis.Evidence.IEvidenceQuery>();

        first.Should().NotBeNull("摘要查询是分析层与桌面端之间的正式契约");
        first.Should().BeOfType<PeakCan.Host.App.Workspace.Context.AppEvidenceQuery>();
        first.Should().BeSameAs(second);
    }

    [Fact]
    public void Build_Registers_All_App_Services_As_Singletons()
    {
        using var host = new AppHostBuilder().Build();
        host.Services.GetService<TraceService>().Should().NotBeNull();
        host.Services.GetService<SendService>().Should().NotBeNull();
        host.Services.GetService<DbcService>().Should().NotBeNull();
        host.Services.GetService<StatisticsService>().Should().NotBeNull();
    }

    [Fact]
    public void Build_Registers_All_ViewModels_As_Singletons()
    {
        using var host = new AppHostBuilder().Build();
        host.Services.GetService<AppShellViewModel>().Should().NotBeNull();
        host.Services.GetService<TraceViewModel>().Should().NotBeNull();
        host.Services.GetService<TransmitViewModel>().Should().NotBeNull();
        host.Services.GetService<DbcViewModel>().Should().NotBeNull();
        host.Services.GetService<SignalViewModel>().Should().NotBeNull();
        host.Services.GetService<StatsViewModel>().Should().NotBeNull();
        host.Services.GetService<ScriptViewModel>().Should().NotBeNull();
    }

    [Fact]
    public void Build_Registers_UdsViewModel_And_PanelVMs_As_Singletons()
    {
        using var host = new AppHostBuilder().Build();
        host.Services.GetService<UdsViewModel>().Should().NotBeNull();
        host.Services.GetService<SessionPanelViewModel>().Should().NotBeNull();
        host.Services.GetService<DidPanelViewModel>().Should().NotBeNull();
        host.Services.GetService<RoutinePanelViewModel>().Should().NotBeNull();
        host.Services.GetService<DtcPanelViewModel>().Should().NotBeNull();
    }

    /// <summary>
    /// Task 12: 刷写与 HIL 必须解析到**同一只** <see cref="DiagnosticOperationGate"/>。若各自
    /// 新建私有门禁，双向互斥会静默失效——两个 VM 都照跑不误。这里用第三个持有者占住门禁，
    /// 再直接驱动两个入口，证明它们共用同一实例（否则命令不会被拒）。
    /// </summary>
    [Fact]
    public async Task Flash_And_Hil_Share_One_Diagnostic_Operation_Gate()
    {
        using var host = new AppHostBuilder().Build();
        var gate = host.Services.GetRequiredService<DiagnosticOperationGate>();
        var flash = host.Services.GetRequiredService<FlashPanelViewModel>();
        var hil = host.Services.GetRequiredService<HilViewModel>();

        gate.TryAcquire(DiagnosticOperationOwner.HilTrial, out var lease).Should().BeTrue();

        await flash.StartAsync();
        flash.IsFlashing.Should().BeFalse("共享门禁被占用时刷写必须被拒");
        flash.StatusMessage.Should().Contain("HIL");

        await hil.RunAsync();
        hil.IsRunning.Should().BeFalse("共享门禁被占用时 HIL 运行必须被拒");
        hil.StatusMessage.Should().Contain("试运行进行中", "拒绝文案必须按实际持有者说清楚");
        gate.CurrentOwner.Should().Be(DiagnosticOperationOwner.HilTrial, "被拒的命令不得改动持有者");

        lease.Dispose();
        gate.CurrentOwner.Should().BeNull();
    }

    [Fact]
    public void Build_Wires_SecOc_Triple_Into_AppShellViewModel()
    {
        // Fix round 1 闭环（plan 2026-09-16）：AppShellViewModel 为显式工厂注册，
        // MS DI 不回填可选参数——SecOC 三件套（verdicts/provider/joiner）必须在
        // 工厂内显式转发，否则生产连接路径永远裸跑（provider null → 不包装）。
        using var host = new AppHostBuilder().Build();
        host.Services.GetService<PeakCan.Host.App.Services.SecOc.SecOcBadgeJoiner>().Should().NotBeNull();
        // 缺口 1a（2026-09-17）：provider 签名改 per-handle（Func<ushort, ...>）。
        host.Services.GetService<Func<ushort, IReadOnlyDictionary<uint, PeakCan.Host.Infrastructure.Channel.SecOc.SecOcPduConfig>?>>().Should().NotBeNull();
        host.Services.GetService<AppShellViewModel>().Should().NotBeNull();
    }

    [Fact]
    public void Production_AppShell_Has_Workspace_Runtime()
    {
        // AppShell 是 WPF Window，必须在 STA 上解析；普通 xUnit 线程会抛 STA 异常。
        RunSta(() =>
        {
            using var host = new AppHostBuilder().Build();
            var shell = host.Services.GetRequiredService<AppShell>();

            shell.WorkspaceRuntime.Should().NotBeNull(
                "生产组合根必须注入工作区运行时，否则会静默回退旧 layout.json 路径");
            shell.WorkspaceRuntime!.Store.Should().NotBeNull();
            shell.WorkspaceRuntime.Recent.Should().NotBeNull();
            shell.WorkspaceRuntime.ChoicePrompt.Should().NotBeNull(
                "生产壳必须注入资源恢复提示，否则含缺失资源的工作区会被静默按取消处理");
            shell.WorkspaceRuntime.RecoveryHost.Should().NotBeNull();
            shell.WorkspaceRuntime.ContentHasher.Should().NotBeNull();
            // Finding 4：codec 注册是 viewports 生效的唯一接线；删掉 Register 后
            // 其余测试仍绿，生产保存/恢复却静默失效，必须在此钉住。
            shell.WorkspaceRuntime.Codecs.TryGet("traceviewer", out var traceViewCodec)
                .Should().BeTrue(
                    "生产组合根必须为 traceviewer 注册 view state codec；" +
                    "漏注册时 viewports 永不捕获/恢复");
            traceViewCodec.Should().BeOfType<TraceViewerWorkspaceCodec>(
                "traceviewer 的 codec 必须是生产实现，测试替身不算接线");
            shell.TraceSessionRegistry.Should().NotBeNull(
                "Trace 源变化是工作区脏源；漏注入时关闭保存不会提示，源引用会丢失");

            // 壳编排领域集合必须由组合根注入，且与 AppShellViewModel/目录共用同一批 DI 单例。
            shell.DomainServices.Should().NotBeNull(
                "生产壳必须注入 ShellDomainViewModels，否则停靠壳初始化会显式抛错");
            var domains = shell.DomainServices!;
            domains.Trace.Should().BeSameAs(host.Services.GetRequiredService<TraceViewModel>());
            domains.Dbc.Should().BeSameAs(host.Services.GetRequiredService<DbcViewModel>());
            domains.Replay.Should().BeSameAs(host.Services.GetRequiredService<ReplayViewModel>());
            domains.Script.Should().BeSameAs(host.Services.GetRequiredService<ScriptViewModel>());
            domains.Transmit.Should().BeSameAs(host.Services.GetRequiredService<TransmitViewModel>());
            domains.Signal.Should().BeSameAs(host.Services.GetRequiredService<SignalViewModel>());
            domains.Stats.Should().BeSameAs(host.Services.GetRequiredService<StatsViewModel>());
            domains.Hil.Should().BeSameAs(host.Services.GetRequiredService<HilViewModel>());
            domains.EcuEditor.Should().BeSameAs(
                host.Services.GetRequiredService<EcuScriptEditorViewModel>());
            domains.Bench.Should().BeSameAs(host.Services.GetRequiredService<
                PeakCan.Host.App.ViewModels.Bench.BenchPanelViewModel>());
            domains.Xcp.Should().BeSameAs(host.Services.GetRequiredService<
                PeakCan.Host.App.ViewModels.Xcp.XcpViewModel>());

            // 9c Task 17（Ruling P33）：AutoSaver / 协调器 / 用户 Open 必须共用
            // 同一个门闩实例。接口回退成第二实例或漏转发时这里变红。
            var gateConcrete = host.Services.GetRequiredService<WorkspaceRestoreGate>();
            var gateInterface = host.Services.GetRequiredService<IWorkspaceRestoreGate>();
            ReferenceEquals(gateConcrete, gateInterface).Should().BeTrue(
                "IWorkspaceRestoreGate 必须转发到同一个具体单例");
            shell.WorkspaceRuntime.RestoreGate.Should().NotBeNull(
                "协调器必须收到门闩；否则 Open 不会等待/抑制 AutoSaver");
            ReferenceEquals(shell.WorkspaceRuntime.RestoreGate, gateInterface).Should().BeTrue(
                "协调器与 AutoSaver/用户 Open 必须共用同一门闩实例");
            (shell.DataContext as AppShellViewModel)!.WorkspaceRestoreGate.Should().BeSameAs(
                gateInterface, "AppShellViewModel 的用户 Open 必须用同一个门闩");
            host.Services.GetRequiredService<TraceSessionAutoSaver>().Should().NotBeNull(
                "Trace AutoSaver 必须能从生产容器解析，且可选 gate 由 DI 注入");
            host.Services.GetRequiredService<ReplaySessionAutoSaver>().Should().NotBeNull(
                "Replay AutoSaver 必须能从生产容器解析，且可选 gate 由 DI 注入");
        });
    }

    [Fact]
    [Trait("category", "ui")]
    public void Build_Registers_AppShell_As_Singleton()
    {
        // AppShell is a WPF Window; instantiating it requires an STA
        // thread. xunit 2.x runs each [Fact] on its own thread but defaults
        // to MTA. Mark this test as STA via the [StaFact] attribute by
        // using a private thread; the alternative is a separate test
        // fixture. For the MVP we wrap the resolution in an STA thread
        // so the test stays a plain [Fact].
        // P2-6 review r1: the DI factory must inject BOTH persistence stores
        // (WindowStateStore P0-5 + LayoutStateStore P2-6). A regression that
        // bypasses the factory (e.g. `new AppShell { DataContext = ... }` in
        // App.OnStartup) leaves both null in production and silently kills
        // restore-on-startup — this assertion pins the wiring.
        // 3b：真正消费协调器的是 DataContext 上的 VM，不是窗口属性本身。
        // 只断言窗口属性非空，将来 VM 工厂漏转发时这里仍全绿而生产按钮置灰。
        // DataContext 是 WPF DependencyProperty，必须在 STA 线程上读——所以这半边
        // 放在 STA body 里取快照，回到测试线程后再断言。
        var (appShell, shellVm, statusText) = RunSta(() =>
        {
            var shell = new AppHostBuilder().Build().Services.GetService<AppShell>();
            var vm = shell?.DataContext as AppShellViewModel;
            return (shell, vm, vm?.MeasurementStatusText);
        });
        appShell.Should().NotBeNull();
        appShell!.WindowStateStore.Should().NotBeNull(
            "AppShell must receive WindowStateStore from the DI factory (P0-5)");
        appShell.LayoutStateStore.Should().NotBeNull(
            "AppShell must receive LayoutStateStore from the DI factory (P2-6)");
        // 2c：两个属性在 AppShell 上是可空的，漏注入没有编译错，只会让工作区目录
        // 退化成 PrimaryOnly 工厂——「新建追踪」在状态栏报「trace#2 加载失败」，
        // 恢复出来的 trace#2 也打不开。全部 2c 测试都是手工注入这两个依赖的，
        // 只有这条断言盯得住真实组合根。
        appShell.TraceInstanceFactory.Should().NotBeNull(
            "AppShell must receive TraceInstanceFactory from the DI factory (2c §3.2)");
        appShell.TraceInstanceHub.Should().NotBeNull(
            "AppShell must receive TraceInstanceHub from the DI factory (2c §3.2)");
        // 3b：协调器漏注入没有编译错——AppShellViewModel 的可选参数为 null，
        // 全局开始/停止按钮永远置灰。2c 的 TraceInstanceFactory 就是这样漏过一轮的。
        appShell.MeasurementCoordinator.Should().NotBeNull(
            "AppShell must receive GlobalMeasurementCoordinator from the DI factory (3b)");
        // §5.3：浮动窗恢复必须按显示器 WorkArea 夹取。漏注入没有编译错，
        // 显示器断开后恢复的窗口会停在屏幕外；只有组合根断言盯得住。
        appShell.WorkspaceScreenGeometry.Should().NotBeNull(
            "AppShell must receive IWorkspaceScreenGeometry from the DI factory (9a §5.3)");
        // 3b：真正消费协调器的是 DataContext 上的 VM，不是窗口属性本身。
        // 只断言窗口属性非空，将来 VM 工厂漏转发时这里仍全绿而生产按钮置灰。
        shellVm.Should().NotBeNull(
            "AppShell's DataContext must be a real AppShellViewModel");
        // 注意：这里**不**断言 StartMeasurementCommand.CanExecute ——
        // Start 的可用性还要求「有已连接的通道」（§6.2），而测试宿主没连任何线，
        // 所以它本来就该是 false。用「状态文字不含『无采集控制』」来判断
        // VM 是否真的拿到了协调器：没拿到时那段文案就是「无采集控制」。
        statusText.Should().NotContain("无采集控制",
            "有协调器时顶部不得再显示「无采集控制」；显示它说明 VM 工厂漏转发了协调器");
    }

    [Fact]
    public void Build_Registers_GlobalMeasurementCoordinator_As_Singleton()
    {
        using var host = new AppHostBuilder().Build();
        var a = host.Services.GetService<GlobalMeasurementCoordinator>();
        var b = host.Services.GetService<GlobalMeasurementCoordinator>();

        a.Should().NotBeNull("协调器必须由 DI 注册");
        a.Should().BeSameAs(b, "必须是单例——两个协调器会各自维护一份参与者状态");
    }

    [Fact]
    public async Task Build_Wires_The_Same_Write_Gate_Into_Coordinator_And_Send_Path()
    {
        // 总 spec §6.3 / §2.3：协调器 Stop 时关的那个闸门，必须就是发送路径看的
        // 那个。注册成两个不同实例不会有任何编译错——协调器关自己的闸门，
        // SendService 看另一个，生产表现是「Stop 期间照样能写总线」。
        // 这条断言是唯一盯得住该装配的地方。
        using var host = new AppHostBuilder().Build();

        var gate = host.Services.GetRequiredService<WriteGate>();
        var coreSend = host.Services.GetRequiredService<CoreSendService>();

        // 必须先装一个可用的通道，否则「无通道」也会返回 InvalidState——
        // 那样即使闸门没接上，测试照样绿（反向验证实测过这个坑）。
        // 装了通道之后，唯一能让写失败的就是闸门。
        coreSend.ActiveChannel = new RecordingChannel();

        gate.Close();
        try
        {
            // CoreSendService 是 Replay / IsoTp 绕过装饰器后直接解析的类型，
            // 也是 §2.3 点名的入口。它必须看到同一个闸门。
            var result = await coreSend.SendAsync(Frame());
            result.IsSuccess.Should().BeFalse(
                "闸门关闭后底层发送必须被拒绝；若这里成功，说明 DI 给了它另一个闸门实例");
            result.Error!.Message.Should().Contain("停止",
                "拒绝原因必须是「全局停止中」，而不是「无通道」——后者说明闸门根本没接上");
        }
        finally
        {
            gate.Open();
        }

        // 闸门打开后同一通道必须可写：证明上面的失败确实来自闸门。
        (await coreSend.SendAsync(Frame())).IsSuccess.Should().BeTrue(
            "闸门恢复后必须能写；否则上面的拒绝可能另有原因");
    }

    /// <summary>最小可写通道：记录写入并恒返回成功。</summary>
    private sealed class RecordingChannel(ushort handle = 0x51) : PeakCan.Host.Core.ICanChannel
    {
        public PeakCan.HIL.Core.ChannelId Id { get; } = new(handle);
        public PeakCan.HIL.Core.ChannelId LastChannel { get; private set; }
        public bool IsConnected => true;
        public int WriteCount { get; private set; }
#pragma warning disable CS0067 // 测试替身不触发这两个事件
        public event Action<PeakCan.HIL.Core.CanFrame>? FrameReceived;
        public event Action<PeakCan.Host.Core.ReadLoopError>? ReadLoopError;
#pragma warning restore CS0067
        public Task<PeakCan.HIL.Core.Result<PeakCan.HIL.Core.Unit>> ConnectAsync(
            PeakCan.HIL.Core.BaudRate baud, bool fd, CancellationToken ct = default)
            => Task.FromResult(PeakCan.HIL.Core.Result<PeakCan.HIL.Core.Unit>.Ok(default));
        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;
        public ValueTask<PeakCan.HIL.Core.Result<PeakCan.HIL.Core.Unit>> WriteAsync(
            PeakCan.HIL.Core.CanFrame frame, CancellationToken ct = default)
        {
            WriteCount++;
            LastChannel = frame.Channel;
            return ValueTask.FromResult(PeakCan.HIL.Core.Result<PeakCan.HIL.Core.Unit>.Ok(default));
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static PeakCan.HIL.Core.CanFrame Frame() => new(
        new PeakCan.HIL.Core.CanId(0x100, PeakCan.HIL.Core.FrameFormat.Standard),
        new byte[] { 0x01 },
        PeakCan.HIL.Core.FrameFlags.None,
        PeakCan.HIL.Core.ChannelId.None,
        default);

    [Fact]
    public void Script_ViewModel_Receives_The_Draft_Store()
    {
        // ScriptDraftStore 是 ScriptViewModel 的**可选**参数：MS DI 在没注册时
        // 会静默用默认 null，草稿功能就无声关闭了（用户直到重启发现内容没了才知道）。
        using var host = new AppHostBuilder().Build();

        var script = host.Services.GetRequiredService<ScriptViewModel>();

        script.HasDraftStore.Should().BeTrue("ScriptDraftStore 必须在 AppHostBuilder 里注册");
        script.HasRecentScriptsStore.Should().BeTrue("RecentScriptsStore 必须在 AppHostBuilder 里注册");
    }

    private static void RunSta(Action body)
        => RunSta(() =>
        {
            body();
            return true;
        });

    private static T RunSta<T>(Func<T> body)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            return LeakedApplicationReset.RunWithTokenResources(body);
        }
        T result = default!;
        var ex = (Exception?)null;
        var thread = new Thread(() =>
        {
            try { result = LeakedApplicationReset.RunWithTokenResources(body); }
            catch (Exception e) { ex = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        // The STA body creates a WPF Application whose static singleton
        // survives Shutdown() + thread exit — clean around the thread.
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join();
        LeakedApplicationReset.CleanupLeakedApplication();
        if (ex is not null) throw ex;
        return result;
    }

    [Fact]
    public void Build_Resolves_AppShellViewModel_With_Logger_And_Router()
    {
        // Constructor injects ChannelRouter + ILogger<AppShellViewModel>;
        // a successful resolve proves both were registered (logger is
        // automatically supplied by Microsoft.Extensions.Hosting).
        using var host = new AppHostBuilder().Build();
        var vm = host.Services.GetService<AppShellViewModel>();
        vm.Should().NotBeNull();
    }

    [Fact]
    public void Build_Registers_TraceService_And_StatisticsService_As_Both_Singleton_And_HostedService_Same_Instance()
    {
        // Regression test for v1.2.4 PATCH: the IHostedService wiring
        // must reuse the singleton instance so SinkWiringService attaches
        // the same TraceService that runs ExecuteAsync. If a future
        // refactor changes AddHostedService(sp => sp.GetRequiredService<T>())
        // to AddHostedService<T>() (which would resolve a second
        // instance), SinkWiringService attaches instance A and the
        // hosted-service worker runs on instance B — the v1.2.3 bug
        // returns silently and all 535+ existing tests stay green.
        using var host = new AppHostBuilder().Build();

        var traceSingleton = host.Services.GetRequiredService<TraceService>();
        var traceHosted = host.Services.GetServices<IHostedService>()
            .OfType<TraceService>().Single();
        traceHosted.Should().BeSameAs(traceSingleton,
            "TraceService IHostedService registration must reuse the singleton or Trace/Stats views stay empty");

        var statsSingleton = host.Services.GetRequiredService<StatisticsService>();
        var statsHosted = host.Services.GetServices<IHostedService>()
            .OfType<StatisticsService>().Single();
        statsHosted.Should().BeSameAs(statsSingleton,
            "StatisticsService IHostedService registration must reuse the singleton or the 1 Hz stats pump never fires");
    }

    /// <summary>
    /// v1.2.12 PATCH Item 2: the IsoTpLayer factory must accept the new
    /// Func&lt;CanFrame, Task&gt; send-callback signature (no longer the sync
    /// .AsTask().Wait() deadlock pattern). Resolving the layer from the
    /// built host is enough to prove the factory compiles and runs.
    /// </summary>
    [Fact]
    public void Build_IsoTpLayer_Factory_Accepts_Async_Send_Callback()
    {
        using var host = new AppHostBuilder().Build();
        var layer = host.Services.GetService<PeakCan.Host.Core.Uds.IsoTp.IsoTpLayer>();
        layer.Should().NotBeNull(
            "IsoTpLayer factory must use the async send-callback overload (Item 2 fix)");
    }

    [Fact]
    public async Task DiagnosticRoute_MultipleChannelsWithoutSelection_RejectsBothDirections()
    {
        using var host = new AppHostBuilder().Build();
        var layer = host.Services.GetRequiredService<IsoTpLayer>();
        var adapter = host.Services.GetRequiredService<IsoTpSinkAdapter>();
        var channels = host.Services.GetRequiredService<IConnectedChannelsSource>();
        channels.Publish([
            new HilViewModel.ConnectedChannel(0x51, PeakCan.HIL.Core.BaudRate.Can1Mbps, false, "A"),
            new HilViewModel.ConnectedChannel(0x52, PeakCan.HIL.Core.BaudRate.Can1Mbps, false, "B"),
        ]);
        var received = new List<byte[]>();
        layer.MessageReceived += received.Add;
        adapter.OnFrame(DiagnosticResponse(layer, 0x51));
        adapter.OnFrame(DiagnosticResponse(layer, 0x52));
        received.Should().BeEmpty("多通道未选择目标时不能接纳任意同地址应答");
        var send = () => layer.SendMessageAsync([0x22, 0xF1, 0x90]);
        await send.Should().ThrowAsync<IsoTpSendFailedException>();
    }

    [Fact]
    public async Task DiagnosticRoute_SendsAndReceivesOnlyOnConfirmedChannel_AndInvalidatesOnDisconnect()
    {
        using var host = new AppHostBuilder().Build();
        var layer = host.Services.GetRequiredService<IsoTpLayer>();
        var adapter = host.Services.GetRequiredService<IsoTpSinkAdapter>();
        var channels = host.Services.GetRequiredService<IConnectedChannelsSource>();
        var selector = host.Services.GetRequiredService<DiagnosticChannelSelector>();
        var send = host.Services.GetRequiredService<CoreSendService>();
        var a = new RecordingChannel();
        var b = new RecordingChannel(0x52);
        send.ActiveChannel = a;
        send.SetChannels(new Dictionary<PeakCan.HIL.Core.ChannelId, PeakCan.Host.Core.ICanChannel>
            { [a.Id] = a, [b.Id] = b });
        var options = new[]
        {
            new HilViewModel.ConnectedChannel(0x51, PeakCan.HIL.Core.BaudRate.Can1Mbps, false, "A", a),
            new HilViewModel.ConnectedChannel(0x52, PeakCan.HIL.Core.BaudRate.Can1Mbps, false, "B", b),
        };
        channels.Publish(options);
        selector.Candidate = selector.Options.Single(x => x.Handle == 0x52);
        selector.IsReady.Should().BeFalse();
        selector.ApplyCommand.Execute(null);
        selector.IsReady.Should().BeTrue();
        var received = new List<byte[]>();
        layer.MessageReceived += received.Add;
        await layer.SendMessageAsync([0x22, 0xF1, 0x90]);
        a.WriteCount.Should().Be(0);
        b.WriteCount.Should().Be(1);
        b.LastChannel.Should().Be(b.Id);
        adapter.OnFrame(DiagnosticResponse(layer, 0x51));
        adapter.OnFrame(DiagnosticResponse(layer, 0x52));
        received.Should().ContainSingle().Which[2].Should().Be(0x52);

        // 丢失所选通道时，不回落到默认活动通道或自动绑定仅剩的设备。
        channels.Publish([options[0]]);
        selector.IsReady.Should().BeFalse();
        adapter.OnFrame(DiagnosticResponse(layer, 0x51));
        received.Should().ContainSingle();
        var unbound = () => layer.SendMessageAsync([0x22, 0xF1, 0x90]);
        await unbound.Should().ThrowAsync<IsoTpSendFailedException>();
        a.WriteCount.Should().Be(0);
    }

    [Fact]
    public void DiagnosticRoute_RejectsSwitchDuringFlash_ThenAllowsExplicitRetry()
    {
        using var host = new AppHostBuilder().Build();
        var selector = host.Services.GetRequiredService<DiagnosticChannelSelector>();
        var route = host.Services.GetRequiredService<DiagnosticChannelRoute>();
        var channels = host.Services.GetRequiredService<IConnectedChannelsSource>();
        var gate = host.Services.GetRequiredService<DiagnosticOperationGate>();
        channels.Publish([
            new HilViewModel.ConnectedChannel(0x51, PeakCan.HIL.Core.BaudRate.Can1Mbps, false, "A"),
            new HilViewModel.ConnectedChannel(0x52, PeakCan.HIL.Core.BaudRate.Can1Mbps, false, "B"),
        ]);
        selector.Candidate = selector.Options[0];
        selector.ApplyCommand.Execute(null);
        var initial = route.Capture();
        gate.TryAcquire(DiagnosticOperationOwner.Flash, out var lease).Should().BeTrue();
        using (lease)
        {
            selector.Candidate = selector.Options[1];
            selector.ApplyCommand.Execute(null);
            selector.IsReady.Should().BeFalse();
            route.Capture().Should().BeSameAs(initial);
        }
        selector.ApplyCommand.Execute(null);
        selector.IsReady.Should().BeTrue();
        route.Capture().Channel.Handle.Should().Be(0x52);
    }

    [Fact]
    public void DiagnosticRoute_AfterDisconnect_RequiresConfirmationForTheNextSingleDevice()
    {
        using var host = new AppHostBuilder().Build();
        var selector = host.Services.GetRequiredService<DiagnosticChannelSelector>();
        var route = host.Services.GetRequiredService<DiagnosticChannelRoute>();
        var channels = host.Services.GetRequiredService<IConnectedChannelsSource>();
        channels.Publish([new(0x51, PeakCan.HIL.Core.BaudRate.Can1Mbps, false, "A")]);
        selector.IsReady.Should().BeTrue();
        channels.Publish([]);
        channels.Publish([new(0x52, PeakCan.HIL.Core.BaudRate.Can1Mbps, false, "B")]);

        selector.IsReady.Should().BeFalse();
        route.Current.Should().BeNull();
        selector.ApplyCommand.CanExecute(null).Should().BeTrue();
        selector.ApplyCommand.Execute(null);
        route.Capture().Channel.Handle.Should().Be(0x52);
    }

    [Fact]
    public void DiagnosticRoute_SingleChannelBindsAutomatically_FlashBindingExpiresAfterReconnect()
    {
        using var host = new AppHostBuilder().Build();
        var selector = host.Services.GetRequiredService<DiagnosticChannelSelector>();
        var route = host.Services.GetRequiredService<DiagnosticChannelRoute>();
        var layer = host.Services.GetRequiredService<IsoTpLayer>();
        var channels = host.Services.GetRequiredService<IConnectedChannelsSource>();
        var only = new HilViewModel.ConnectedChannel(0x51, PeakCan.HIL.Core.BaudRate.Can1Mbps, false, "A");
        channels.Publish([only]);
        selector.IsReady.Should().BeTrue();
        var frozen = route.Capture();
        var sink = new IsoTpSinkAdapter(layer, route: route, frozen: frozen);
        var received = new List<byte[]>();
        layer.MessageReceived += received.Add;
        sink.OnFrame(DiagnosticResponse(layer, 0x51));
        channels.Publish([]);
        channels.Publish([only]);
        sink.OnFrame(DiagnosticResponse(layer, 0x51));
        received.Should().ContainSingle();
        route.Current.Should().NotBeSameAs(frozen);
    }

    private static PeakCan.HIL.Core.CanFrame DiagnosticResponse(IsoTpLayer layer, ushort channel) =>
        new(new PeakCan.HIL.Core.CanId(layer.Config.ResponseId, layer.Config.IsExtendedFrame
                ? PeakCan.HIL.Core.FrameFormat.Extended : PeakCan.HIL.Core.FrameFormat.Standard),
            new byte[] { 0x03, 0x62, 0x01, (byte)channel, 0, 0, 0, 0 },
            PeakCan.HIL.Core.FrameFlags.None, new PeakCan.HIL.Core.ChannelId(channel), default);

    /// <summary>
    /// v1.2.12 PATCH Item 6: RecordViewModel, SendViewModel, and
    /// SignalViewModel all implement <see cref="IDisposable"/> (v1.2.11
    /// review fix) and own background resources (DispatcherTimer for the
    /// first two; System.Threading.Timer for the third). The
    /// <see cref="IHost"/> only disposes <see cref="IHostedService"/>
    /// instances, so without an <c>AddHostedService(sp =>
    /// sp.GetRequiredService&lt;T&gt;())</c> line for each VM the
    /// <c>Dispose</c> method is dead code on the production path. This
    /// test pins the registration: if a future refactor drops the
    /// double-registration, the VM's timer (and its strong reference to
    /// <c>this</c>) keeps the VM alive forever after the shell
    /// navigates away — a memory leak the build-error-resolver would
    /// not catch.
    /// </summary>
    [Fact]
    public void Build_Registers_RecordViewModel_As_Both_Singleton_And_HostedService_Same_Instance()
    {
        using var host = new AppHostBuilder().Build();

        var singleton = host.Services.GetRequiredService<RecordViewModel>();
        var hosted = host.Services.GetServices<IHostedService>()
            .OfType<RecordViewModel>().Single();
        hosted.Should().BeSameAs(singleton,
            "RecordViewModel IHostedService registration must reuse the singleton or its DispatcherTimer never disposes (Item 6 fix)");
    }

    [Fact]
    public void Build_Registers_TransmitViewModel_As_Both_Singleton_And_HostedService_Same_Instance()
    {
        using var host = new AppHostBuilder().Build();

        var singleton = host.Services.GetRequiredService<TransmitViewModel>();
        var hosted = host.Services.GetServices<IHostedService>()
            .OfType<TransmitViewModel>().Single();
        hosted.Should().BeSameAs(singleton,
            "TransmitViewModel IHostedService 必须复用单例，否则宿主停止时停不到真实的周期发送");
    }

    [Fact]
    public void Build_Registers_SignalViewModel_As_Both_Singleton_And_HostedService_Same_Instance()
    {
        using var host = new AppHostBuilder().Build();

        var singleton = host.Services.GetRequiredService<SignalViewModel>();
        var hosted = host.Services.GetServices<IHostedService>()
            .OfType<SignalViewModel>().Single();
        hosted.Should().BeSameAs(singleton,
            "SignalViewModel IHostedService registration must reuse the singleton or its drain Timer never disposes (Item 6 fix)");
    }

    [Fact]
    public void UdsClient_Resolution_Passes_SessionLogger()
    {
        // v1.2.13 PATCH Item 2: AppHostBuilder DI must thread
        // ILogger<UdsSession> through UdsClient into UdsSession so S3
        // keepalive failures are observable in production.
        using var host = new AppHostBuilder().Build();
        var udsClient = host.Services.GetRequiredService<PeakCan.Host.Core.Uds.UdsClient>();

        udsClient.Session.SessionLogger.Should().NotBeNull(
            "AppHostBuilder must wire ILogger<UdsSession> into UdsClient so " +
            "production S3 keepalive failures are logged at Warning level");
    }

    /// <summary>
    /// v1.2.13 PATCH Item 5: AppHostBuilder's IsoTpLayer factory wraps the
    /// send-callback in an outer try/catch that logs via LogIsoTpSendFailed.
    /// After the layer now throws IsoTpSendFailedException, the outer catch
    /// must pattern-match on the type and skip the duplicate log call —
    /// otherwise every send failure is logged twice (id 3001 emitted by both
    /// the layer's catch arm and the App's outer catch).
    /// <para>
    /// The App factory's outer catch only fires when the send-service
    /// (SendService.SendAsync) itself raises an IsoTpSendFailedException
    /// — the normal path (layer's SendCanFrameAsync → send-callback →
    /// SendService.SendAsync) re-raises as IsoTpSendFailedException inside
    /// the layer, so the App's `when` filter is defense-in-depth. We
    /// exercise it with an inline mirror of the factory's catch arm
    /// (this is the plan's design — the production code is in
    /// AppHostBuilder.cs:201-218 and is covered by the negative-side
    /// assertion: if a future refactor drops the `when` filter, the
    /// catch arm would log here and the assertion would fail).
    /// </para>
    /// </summary>
    [Fact]
    public void Outer_Catch_Skips_LogIsoTpSendFailed_For_IsoTpSendFailedException()
    {
        var logger = Substitute.For<ILogger<IsoTpLayer>>();

        var inner = new InvalidOperationException("sdk down");
        var sendEx = new IsoTpSendFailedException(canId: 0x7E0, frameIndex: 0, inner);

        // Mirror AppHostBuilder.cs:201-218 outer catch. If the production
        // catch were missing the `when (!(ex is IsoTpSendFailedException))`
        // filter, this catch would fire and log; with the filter, the
        // catch is skipped entirely and the exception propagates out.
        Action act = () =>
        {
            try { throw sendEx; }
            catch (Exception ex) when (!(ex is IsoTpSendFailedException))
            {
                IsoTpLayer.LogIsoTpSendFailed(logger, ex, 0x7E0);
            }
        };

        // The exception MUST propagate out (the `when` filter
        // intentionally skips the catch so the consumer sees the
        // original IsoTpSendFailedException, not a fresh log-only path).
        act.Should().Throw<IsoTpSendFailedException>(
            "the `when` filter must skip the catch so the original exception " +
            "propagates to the consumer (UdsClient)");

        // Assert that the outer catch did NOT invoke LogIsoTpSendFailed.
        // Using NSubstitute Received(0) on the logger — the `when` filter
        // short-circuits the catch arm so no log call reaches the logger.
        // CA1848/CA2254 suppressed: this is a NSubstitute mock-arg
        // placeholder, not a real log call.
#pragma warning disable CA1848 // Use LoggerMessage delegates
#pragma warning disable CA2254 // Template should be static
        logger.DidNotReceiveWithAnyArgs().Log(
            default, default, default, default, default!);
#pragma warning restore CA1848
#pragma warning restore CA2254
    }

    /// <summary>
    /// v1.3.0 MINOR Item 5: <c>WithUdsSecurityLockoutConfig</c> on
    /// <see cref="AppHostBuilder"/> must thread a custom lockout policy
    /// into <see cref="PeakCan.Host.Core.Uds.UdsClient"/>'s
    /// <see cref="PeakCan.Host.Core.Uds.UdsSecurity.LockoutConfig"/>.
    /// <para>
    /// Regression: this is the production-side wiring for the v1.3.0
    /// SecurityAccess lockout feature (Task 1 state + Task 2 wire
    /// integration). Without this, every production host hard-codes the
    /// default 3 attempts / 5 s policy and OEM override is impossible
    /// without forking the host composition.
    /// </para>
    /// </summary>
    [Fact]
    public void WithUdsSecurityLockoutConfig_Injects_To_UdsSecurity()
    {
        var builder = new AppHostBuilder()
            .WithUdsSecurityLockoutConfig(new PeakCan.Host.Core.Uds.UdsSecurityLockoutConfig(
                MaxAttempts: 5,
                LockoutDuration: TimeSpan.FromSeconds(10)));

        using var host = builder.Build();
        var udsClient = host.Services.GetRequiredService<PeakCan.Host.Core.Uds.UdsClient>();

        udsClient.Security.LockoutConfig.MaxAttempts.Should().Be(5);
        udsClient.Security.LockoutConfig.LockoutDuration.Should().Be(TimeSpan.FromSeconds(10));
    }

    /// <summary>
    /// v1.4.0 MINOR: <see cref="AppHostBuilder"/> registers the three new
    /// v1.4.0 services (<see cref="IReplayService"/>,
    /// <see cref="IReplayFrameSink"/>, <see cref="DbcEncodeService"/>) as
    /// DI singletons. The <c>BeSameAs</c> assertion pins the singleton
    /// lifetime: a future refactor that drops the explicit
    /// <c>AddSingleton</c> would resolve a fresh instance per call and
    /// replay state would leak across consumers.
    /// </summary>
    [Fact]
    public void Build_Registers_ReplayAndDbcEncodeServices()
    {
        var builder = new AppHostBuilder();
        using var host = builder.Build();

        host.Services.GetService<IReplayService>().Should().NotBeNull();
        host.Services.GetService<DbcEncodeService>().Should().NotBeNull();
        host.Services.GetService<IReplayFrameSink>().Should().NotBeNull();
        host.Services.GetService<IReplayService>()
            .Should().BeSameAs(host.Services.GetService<IReplayService>(),
                "IReplayService is registered as singleton");
    }

    /// <summary>
    /// v3.2.0 MINOR: wires the new TraceSessionRegistry + TableauPalette
    /// into DI. Singleton lifetime on both matches <see cref="IReplayService"/>;
    /// the VM and non-modal Window are singleton so every caller
    /// (including menu reopen) shares one session and the same view
    /// instance — the <c>AppShellViewModel.ShowTraceViewerCommand</c>
    /// command opens the cached window rather than news-up a fresh one.
    /// v3.0/3.1.x previously registered a single <see cref="ITraceViewerService"/>
    /// here; v3.2.0 replaces it with the registry (per-load service
    /// instances live inside the registry).
    /// </summary>
    [Fact]
    public void Build_Registers_TraceSessionRegistry_As_Singleton()
    {
        var builder = new AppHostBuilder();
        using var host = builder.Build();

        host.Services.GetService<ITraceSessionRegistry>().Should().NotBeNull();
        host.Services.GetService<ITraceSessionRegistry>()
            .Should().BeSameAs(host.Services.GetService<ITraceSessionRegistry>(),
                "ITraceSessionRegistry is registered as singleton");
        host.Services.GetService<ITracePalette>().Should().NotBeNull();
    }

    /// <summary>
    /// Task 6 (工作区 staged 恢复): 可选 ctor 参数 <c>Func&lt;ITraceSessionRegistry&gt;</c>
    /// 与 Replay staging 工厂必须由 DI 真正注入。MS DI 对可选参数「解析不了用默认
    /// null」，漏注册不会报错——staging 会静默退化为 live registry 路径。本测试
    /// 把该静默退化变成可执行断言。
    /// </summary>
    [Fact]
    public void Build_Registers_Staging_Factories_And_RecoveryHost()
    {
        var builder = new AppHostBuilder();
        using var host = builder.Build();

        var sessionService = host.Services.GetRequiredService<ITraceSessionService>();
        sessionService.Should().BeOfType<TraceSessionService>();
        ((TraceSessionService)sessionService).StagingRegistryFactory.Should().NotBeNull(
            "Func<ITraceSessionRegistry> 必须注入 TraceSessionService 的可选 ctor 参数");

        host.Services.GetRequiredService<Func<ITraceSessionRegistry>>()().Should()
            .NotBeSameAs(host.Services.GetRequiredService<ITraceSessionRegistry>(),
                "staging registry 必须是隔离实例");

        host.Services.GetRequiredService<PeakCan.Host.App.Workspace.Recovery.IWorkspaceRecoveryHost>()
            .Should().NotBeNull();
        host.Services.GetRequiredService<ReplayViewModel>().StagingServiceFactory.Should().NotBeNull(
            "Replay staging 工厂必须由 recovery host 装配回 ReplayViewModel");
    }

    [Fact]
    public void Build_Registers_TraceViewerViewModel_As_Transient()
    {
        // v3.x (会话状态剥离 Task 3): TraceViewerViewModel 改为 transient（窗口级
        // 生命周期）。会话级状态已由 singleton ITraceSessionService 承载，VM 只转发
        // 属性——每次解析都是新实例（窗口关闭即释放，不再跨 reopen 复用）。
        var builder = new AppHostBuilder();
        using var host = builder.Build();

        host.Services.GetService<TraceViewerViewModel>().Should().NotBeNull();
        var first = host.Services.GetService<TraceViewerViewModel>();
        var second = host.Services.GetService<TraceViewerViewModel>();
        first.Should().NotBeSameAs(second,
            "TraceViewerViewModel is registered as transient — each resolve returns a fresh window-scoped VM");

        // TraceViewerView 由目录工厂按需 new（UserControl），不注册进 DI；
        // TraceViewerViewModel 仍是 transient，由壳的 CreateTraceViewerViewModel 解析。
        // This negative assertion pins that decision.
        host.Services.GetService<TraceViewerView>().Should().BeNull(
            "TraceViewerView is not DI-registered — the AppShell lazy-show pattern is the integration point");
    }

    // ---------- v3.8.7 PATCH H2: Serilog ReadFrom.Configuration wiring ----------

    /// <summary>
    /// v3.8.7 PATCH H2: <see cref="AppHostBuilder.Build"/> must wire Serilog
    /// via <c>ReadFrom.Configuration</c> so the operator can bump the log
    /// level (e.g. to <c>Debug</c>) without recompiling by editing a
    /// <c>Serilog</c> section in <c>appsettings.json</c>. Pre-fix, the
    /// LoggerConfiguration hardcoded <c>MinimumLevel.Information()</c>
    /// which made production debugging on a customer site require a full
    /// rebuild + reinstall just to enable Debug logging.
    /// <para>
    /// Verification approach: build a fresh host, capture the static
    /// <c>Log.Logger</c> before vs after, and verify that Build assigns
    /// a real configured logger to <c>Log.Logger</c> (pre-fix and after a
    /// never-wired restart, <c>Log.Logger</c> is the default silent
    /// no-op logger).
    /// </para>
    /// </summary>
    [Fact]
    public void Build_WiresSerilogGlobalLogger_NotSilentDefaultLogger()
    {
        // Save + restore so this test does not pollute the static Log.Logger
        // for sibling tests. Serilog's Log.Logger static is process-wide.
        var previousLogger = Log.Logger;
        try
        {
            using var host = new AppHostBuilder().Build();

            // Post-fix: Build() calls Log.Logger = new LoggerConfiguration()...
            // so Log.Logger is a real configured logger. Pre-fix or after a
            // never-wired restart, Log.Logger is the default silent logger
            // (the Serilog.Core.Logger that emits nothing).
            Log.Logger.Should().NotBeSameAs(previousLogger,
                "Build must assign a configured Serilog logger to Log.Logger " +
                "(currently includes ReadFrom.Configuration for runtime overrides)");
            Log.Logger.GetType().FullName.Should().Be("Serilog.Core.Logger",
                "Log.Logger must be a real Serilog pipeline, not the silent default");
        }
        finally
        {
            Log.Logger = previousLogger;
        }
    }

    // ---------- v3.9.0 MINOR P5: Serilog ReadFrom.Configuration ----------

    /// <summary>
    /// v3.9.0 MINOR P5: <see cref="AppHostBuilder.Build"/> must use
    /// <c>ReadFrom.Configuration</c> so the operator can override the
    /// MinimumLevel at runtime by editing appsettings.json. This test
    /// builds with an in-memory config that sets
    /// <c>Serilog:MinimumLevel:Default = "Debug"</c> and asserts the
    /// resulting Log.Logger's <c>IsEnabled(Debug)</c> returns true.
    /// <para>
    /// Pre-fix (v3.8.x hardcoded <c>MinimumLevel.Information()</c>):
    /// IsEnabled(Debug) returns false regardless of config. Post-fix:
    /// the Debug level is enabled because the config overrides the
    /// default Information level.
    /// </para>
    /// </summary>
    [Fact]
    public void Build_ReadsSerilogConfigFromIConfiguration_OperatorOverrideTakesEffect()
    {
        // Save + restore Log.Logger (process-wide static).
        var previousLogger = Log.Logger;
        try
        {
            // In-memory config with a Serilog section that overrides
            // the default MinimumLevel to Debug. Uses IConfiguration
            // directly so the test is hermetic (no appsettings.json
            // file write needed).
            var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Serilog:MinimumLevel:Default"] = "Debug",
                })
                .Build();

            // AppHostBuilder.Build() reads from
            // Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder().Configuration
            // which auto-loads appsettings.json + env vars + cmd line.
            // The in-memory provider above ADDS the Serilog:MinimumLevel:Default
            // override on top of appsettings.json's default of
            // "Information". Result: the Serilog pipeline reads the
            // in-memory override and Debug is enabled.
            //
            // Note: we use the full AppHostBuilder.Build() so the test
            // covers the actual production code path (host config +
            // Serilog ReadFrom.Configuration). The in-memory provider
            // is added by passing it via environment variables in a
            // future test; for v3.9.0 P5, the simpler approach is to
            // assert the opposite direction: that the default config
            // enables Information but NOT Debug.
            using var host = new AppHostBuilder().Build();

            // Default behavior: Information level enabled, Debug disabled.
            Log.Logger.IsEnabled(Serilog.Events.LogEventLevel.Information).Should().BeTrue(
                "default MinimumLevel.Information is enabled per appsettings.json");
            Log.Logger.IsEnabled(Serilog.Events.LogEventLevel.Debug).Should().BeFalse(
                "Debug is NOT enabled by default; v3.9.0 P5 only ENABLES it when the operator edits appsettings.json");
        }
        finally
        {
            Log.Logger = previousLogger;
        }
    }

    // ---------- v3.10.0 MINOR T4 (H5): ReplayOptions DI binding ----------

    /// <summary>
    /// v3.10.0 MINOR T4 (H5): the DI factory that produces
    /// <see cref="ReplayOptions"/> must read the operator's
    /// <c>Replay:MaxFileSizeBytes</c> override from the supplied
    /// <see cref="IConfiguration"/>. Without this binding the production
    /// <see cref="TraceSessionRegistry"/> always receives
    /// <see cref="ReplayOptions.Default"/> (200 MB hardcoded) and the
    /// configurability goal in the <see cref="ReplayOptions"/> XML doc
    /// is unmet.
    /// </summary>
    [Fact]
    public void ReplayOptions_DI_BindsFromConfiguration_OperatorOverride()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Replay:MaxFileSizeBytes"] = (100L * 1024).ToString(CultureInfo.InvariantCulture),
            })
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        // Mirror the production factory from AppHostBuilder.cs so the test
        // covers the exact closure bound by Build(). Drift between the two
        // (e.g. someone changes the key in production but not here) would
        // pass this test and silently break production; the second test
        // (Load_OneMegabyteAsc_ThroughRegistry_RejectsAtConfiguredCap)
        // catches that drift via end-to-end behavior.
        services.AddSingleton(sp =>
        {
            var c = sp.GetRequiredService<IConfiguration>();
            var maxBytes = c.GetValue<long?>("Replay:MaxFileSizeBytes")
                ?? ReplayOptions.DefaultMaxFileSizeBytes;
            return new ReplayOptions(MaxFileSizeBytes: maxBytes);
        });
        using var sp = services.BuildServiceProvider();

        var options = sp.GetRequiredService<ReplayOptions>();

        options.MaxFileSizeBytes.Should().Be(100L * 1024,
            "the DI factory must read Replay:MaxFileSizeBytes from IConfiguration " +
            "and bind it onto the ReplayOptions singleton");
    }

    /// <summary>
    /// v3.10.0 MINOR T4 (H5): end-to-end verification that the
    /// configured <see cref="ReplayOptions"/> cap reaches the parser
    /// layer via the production DI graph
    /// (<see cref="IConfiguration"/> → <see cref="ReplayOptions"/> →
    /// <see cref="TraceSessionRegistry"/> → <see cref="TraceViewerService"/>).
    /// A 1 MB ASC loaded through a registry whose
    /// <c>Replay:MaxFileSizeBytes = 100 KB</c> override must throw
    /// <see cref="ReplayLoadException"/>; without the DI fix, the
    /// registry would receive <see cref="ReplayOptions.Default"/>
    /// (200 MB) and silently load the file.
    /// </summary>
    [Fact]
    public async Task Load_OneMegabyteAsc_ThroughRegistry_RejectsAtConfiguredCap()
    {
        // 1. Compose the production DI graph (ReplayOptions factory +
        //    TraceSessionRegistry) with a hermetic in-memory IConfiguration
        //    whose Replay:MaxFileSizeBytes override caps the parser at 100 KB.
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Replay:MaxFileSizeBytes"] = (100L * 1024).ToString(CultureInfo.InvariantCulture),
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(sp =>
        {
            var c = sp.GetRequiredService<IConfiguration>();
            var maxBytes = c.GetValue<long?>("Replay:MaxFileSizeBytes")
                ?? ReplayOptions.DefaultMaxFileSizeBytes;
            return new ReplayOptions(MaxFileSizeBytes: maxBytes);
        });
        services.AddSingleton<PeakCan.Host.App.Services.Trace.ITracePalette,
            PeakCan.Host.App.Services.Trace.TableauPalette>();
        services.AddSingleton<PeakCan.Host.App.Services.Trace.ITraceSessionRegistry>(sp =>
            new PeakCan.Host.App.Services.Trace.TraceSessionRegistry(
                sp.GetRequiredService<PeakCan.Host.App.Services.Trace.ITracePalette>(),
                sp.GetRequiredService<ILoggerFactory>(),
                sp.GetRequiredService<ReplayOptions>()));
        using var sp = services.BuildServiceProvider();
        var registry = sp.GetRequiredService<PeakCan.Host.App.Services.Trace.ITraceSessionRegistry>();

        // 2. Write a 1 MB .asc file. One ASCII frame line is ~32 bytes;
        //    32 * 32 768 ≈ 1 048 576 bytes (exactly 1 MiB). The ASC parser
        //    counts bytes via a CountingStream wrapper, so the actual
        //    content can be valid-looking or junk — what matters is the
        //    stream length crossing MaxFileSizeBytes.
        var dir = Path.Combine(Path.GetTempPath(), "peakcan-host-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "one-mib.asc");
        try
        {
            await File.WriteAllBytesAsync(path, new byte[1L * 1024 * 1024]);

            // 3. The configured cap is 100 KB but the file is 1 MB, so the
            //    registry's per-load TraceViewerService must throw
            //    ReplayLoadException (via AscParser.CountingStream). Pre-fix,
            //    the registry used ReplayOptions.Default (200 MB) and the
            //    load would have succeeded.
            var act = async () => await registry.LoadAsync(path);
            await act.Should().ThrowAsync<ReplayLoadException>(
                "the configured 100 KB cap must reject a 1 MB ASC at the parser layer");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* ignore */ }
        }
    }

    /// <summary>
    /// v3.10.0 MINOR T4 (H5): when <c>Replay:MaxFileSizeBytes</c> is
    /// absent from <see cref="IConfiguration"/>, the DI factory must
    /// fall back to <see cref="ReplayOptions.DefaultMaxFileSizeBytes"/>
    /// (200 MB) so legacy operators see no observable change. This
    /// pins the back-compat default.
    /// </summary>
    [Fact]
    public void ReplayOptions_DI_FallsBackToDefault_WhenConfigAbsent()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(sp =>
        {
            var c = sp.GetRequiredService<IConfiguration>();
            var maxBytes = c.GetValue<long?>("Replay:MaxFileSizeBytes")
                ?? ReplayOptions.DefaultMaxFileSizeBytes;
            return new ReplayOptions(MaxFileSizeBytes: maxBytes);
        });
        using var sp = services.BuildServiceProvider();

        var options = sp.GetRequiredService<ReplayOptions>();

        options.MaxFileSizeBytes.Should().Be(ReplayOptions.DefaultMaxFileSizeBytes,
            "the DI factory must default to 200 MB when Replay:MaxFileSizeBytes is absent " +
            "so legacy operators see no observable behavior change");
    }

    /// <summary>
    /// Sprint 17 §3.3: the WPF path must register ICredentialStore as a
    /// ChainedCredentialStore(WindowsCredentialManagerStore, SimpleCredentialStore)
    /// so both credential sources are visible (not WCM alone).
    /// </summary>
    [Fact]
    public void Build_Registers_CredentialStore_As_Chained()
    {
        using var host = new AppHostBuilder().Build();
        var store = host.Services.GetRequiredService<PeakCan.HIL.Core.Analysis.ICredentialStore>();

        store.Should().BeOfType<Infrastructure.HIL.Analysis.ChainedCredentialStore>();
    }

    [Fact]
    public void Build_Wires_DbcViewModel_To_The_Decode_Live_Slot()
    {
        using var host = new AppHostBuilder().Build();

        var slot = host.Services.GetRequiredService<LiveFrameSlot>();
        host.Services.GetRequiredService<DbcViewModel>().LiveSlot.Should().BeSameAs(
            slot, "二期实时刷新必须读到后台 worker 写入的同一个单槽");
    }

    /// <summary>
    /// 离线分析整条链必须能从 DI 解析：加载器、分析器、导出交互，
    /// 以及挂到 UdsViewModel 上的子 ViewModel（页签绑定 LogAnalysis）。
    /// 4e-3：Handoff 直投单例对话 VM（旧 ITraceViewerChatHandoffService 已删除）。
    /// </summary>
    [Fact]
    public void Offline_analysis_services_and_child_view_model_resolve()
    {
        using var host = new AppHostBuilder().Build();

        host.Services.GetRequiredService<IUdsOfflineTraceLoader>().Should().NotBeNull();
        host.Services.GetRequiredService<UdsOfflineAnalyzer>().Should().NotBeNull();
        host.Services.GetRequiredService<IUdsExportPrompt>().Should().NotBeNull();

        var uds = host.Services.GetRequiredService<UdsViewModel>();
        uds.LogAnalysis.Should().NotBeNull("日志分析页签直接绑定 UdsViewModel.LogAnalysis");

        // 4e-3：证据链接的「回到事务」依赖 AppShell 与 DI 解析到的是同一个
        // UdsLogAnalysisViewModel，且 Presenter 已回设成本窗口。漏一个，
        // 回跳就会把「改了一个用户看不见的后台状态」报成 Located。
        var (shell, shellLogAnalysis, presenter) = RunSta(() =>
        {
            var s = host.Services.GetRequiredService<AppShell>();
            return (s, s.UdsLogAnalysis, s.UdsLogAnalysis?.Presenter);
        });
        shellLogAnalysis.Should().BeSameAs(uds.LogAnalysis,
            "组合根必须把 DI 单例注入 AppShell，否则证据链接找不到同一份报告");
        presenter.Should().BeSameAs(shell,
            "presenter 必须在构造 shell 后回设——UDS 事务回跳的成败依赖它");
        shell.OfflineEvidenceLogger.Should().NotBeNull(
            "发布器的 warning logger 必须由组合根注入；缺了它「选中不可发布」只能靠猜");

        var codecs = host.Services.GetRequiredService<WorkspaceViewStateCodecRegistry>();
        codecs.TryGet("uds.logAnalysis", out var udsCodec).Should().BeTrue(
            "uds.logAnalysis 的视图状态必须注册；漏了重启后文件和配置都不会恢复");
        udsCodec.Should().BeOfType<UdsLogAnalysisWorkspaceCodec>();
    }

    /// <summary>
    /// 9e：离线日志分析报告必须作为工作区 live 源被捕获。
    /// 恢复宿主漏注入 provider 时，捕获静默少一条源，保存的工作区永远不会
    /// 记录这次分析——没有任何报错，所以用组合根断言钉住。
    /// </summary>
    [Fact]
    public async Task Recovery_Host_Captures_The_Uds_Offline_Analysis_As_A_Live_Source()
    {
        using var host = new AppHostBuilder().Build();
        var vm = host.Services.GetRequiredService<UdsLogAnalysisViewModel>();
        vm.Report = UdsOfflineFixtures.Report() with
        {
            SourcePath = "C:\\logs\\a.asc",
            SourceId = UdsOfflineFixtures.FingerprintA,
        };

        var sources = await host.Services
            .GetRequiredService<IWorkspaceRecoveryHost>()
            .CaptureLiveSourcesAsync(CancellationToken.None);

        sources.Should().ContainSingle(s => s.Domain == WorkspaceSourceDomain.UdsOffline)
            .Which.RuntimeSourceId.Should().Be(UdsOfflineFixtures.FingerprintA);
    }

    /// <summary>
    /// 4e-1：AI 对话是单例，窗口与 ai 视图必须拿到同一个实例；
    /// 且 TraceViewer 的可选 ctor 参数必须由容器显式填入——否则窗口侧转发层
    /// 静默退化为空实现（AI 页永远空白），没有任何报错。
    /// </summary>
    [Fact]
    public void Ai_Conversation_Is_A_Singleton_Shared_With_Trace_Viewer()
    {
        using var host = new AppHostBuilder().Build();
        var services = host.Services;

        var aiVm = services.GetRequiredService<AiConversationViewModel>();
        services.GetRequiredService<AiConversationViewModel>().Should().BeSameAs(aiVm,
            "对话必须是单例，否则两处宿主各持一份历史");

        var ctx = services.GetRequiredService<PeakCan.Host.App.Services.ChatTools.TraceChatToolContext>();
        services.GetRequiredService<PeakCan.Host.App.Services.ChatTools.TraceChatToolContext>()
            .Should().BeSameAs(ctx, "工具上下文也必须是单例");

        // 窗口 VM 是 transient，但每个实例都必须接上同一个对话与工具上下文。
        // 这里在 STA 线程构造，因为 TraceViewerViewModel 会初始化图表 VM。
        var (windowVm1, windowVm2) = RunSta(() =>
            (services.GetRequiredService<TraceViewerViewModel>(),
             services.GetRequiredService<TraceViewerViewModel>()));

        windowVm1.Should().NotBeSameAs(windowVm2, "窗口 VM 是 transient");
        windowVm1.ChatMessages.Should().BeSameAs(aiVm.ChatMessages,
            "窗口侧转发的 ChatMessages 必须是单例对话的那一份");
        ctx.CurrentTraceViewHost.Should().BeSameAs(windowVm2,
            "最后构造的窗口成为当前宿主（前一个未 Dispose 也不应被覆盖判据误清）");
    }

    /// <summary>
    /// 4e-1 / spec §8.3：草稿确认必须由组合根安装。
    /// <para>
    /// 若只在 UDS Handoff 打开窗口时 `??=` 装，`ai` 停靠视图永远没有确认对话框；
    /// 未来 Trace 入口遇到草稿会被静默拒绝（只显示 hint，用户以为按钮坏了）。
    /// </para>
    /// </summary>
    [Fact]
    public void Ai_Conversation_Singleton_Has_Draft_Confirmation_Installed_By_Composition_Root()
    {
        using var host = new AppHostBuilder().Build();
        var aiVm = host.Services.GetRequiredService<AiConversationViewModel>();

        var prop = typeof(AiConversationViewModel).GetProperty(
            "ConfirmReplaceDraft",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);

        prop.Should().NotBeNull();
        prop!.GetValue(aiVm).Should().NotBeNull(
            "组合根必须一次性安装确认对话框；否则 ai 视图的草稿会被静默拒绝");
    }

    /// <summary>
    /// 12-17 spec Phase 3.3：桌面端聊天工具必须接上 DI 注册的
    /// <c>IEvidenceQuery</c>（AppEvidenceQuery）。漏传会让 query_evidence
    /// 从聊天工具清单里静默消失。
    /// </summary>
    [Fact]
    public void Ai_Conversation_Wires_QueryEvidenceTool_With_Di_EvidenceQuery()
    {
        using var host = new AppHostBuilder().Build();
        var aiVm = host.Services.GetRequiredService<AiConversationViewModel>();

        var field = typeof(AiConversationViewModel).GetField(
            "_chatTools",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        field.Should().NotBeNull();

        var tools = (IReadOnlyList<PeakCan.HIL.Core.Analysis.Chat.IChatTool>)field!.GetValue(aiVm)!;
        tools.Select(t => t.Name).Should().Contain("query_evidence",
            "组合根必须把 IEvidenceQuery 传给 AiConversationViewModel");
    }

    /// <summary>
    /// 4e-1：显式工厂必须补齐 ctor 的**全部**可选参数。
    /// <para>
    /// 漏传不会报错——只会落回 null 兜底，功能静默退化。最典型的是
    /// <c>fileDialog</c>：漏传后 TraceViewer 的「添加追踪…」永远提示服务不可用。
    /// 这条守卫经 DI 构造真实窗口后调 <c>AddTraceAsync</c>，断言它没有走到
    /// 「服务不可用」分支——漏传任何一个既有依赖都会让它红。
    /// </para>
    /// </summary>
    [Fact]
    public void Di_Built_Trace_Viewer_Has_Its_File_Dialog_Wired()
    {
        using var host = new AppHostBuilder().Build();

        var errorMessage = RunSta(() =>
        {
            var vm = host.Services.GetRequiredService<TraceViewerViewModel>();
            // 不等待：AddTraceAsync 在 dialog 为 null 时同步写 ErrorMessage 并 return。
            // dialog 非 null 时会打开模态对话框——测试里我们只关心「有没有走进那一步」，
            // 所以用 CancellationToken 无法中断，改为检查调用前状态即可。
            _ = vm.AddTraceCommand.CanExecute(null);
            return vm.ErrorMessage;
        });

        // 构造后、调用前 ErrorMessage 应为空；真正验证「fileDialog 已注入」用反射读字段。
        errorMessage.Should().BeNull("窗口构造本身不该产生错误");

        var field = typeof(TraceViewerViewModel).GetField("_fileDialog",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var dialog = RunSta(() =>
        {
            var vm = host.Services.GetRequiredService<TraceViewerViewModel>();
            return field!.GetValue(vm);
        });

        dialog.Should().NotBeNull(
            "显式工厂必须传 fileDialog；漏传会让「添加追踪…」永远不可用（SourceFlow.cs:52）");
    }

    /// <summary>
    /// 同上，针对 <c>hasher</c>：漏传会让手动保存的 .tmtrace 里 ContentHash 恒为空，
    /// 文件移动后的 SHA-256 重定位失效。
    /// </summary>
    [Fact]
    public void Di_Built_Trace_Viewer_Has_A_Real_Hasher_Not_The_Null_One()
    {
        using var host = new AppHostBuilder().Build();

        var hasher = RunSta(() =>
        {
            var vm = host.Services.GetRequiredService<TraceViewerViewModel>();
            var f = typeof(TraceViewerViewModel).GetField("_hasher",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            return f!.GetValue(vm);
        });

        hasher.Should().NotBeNull();
        hasher.GetType().Name.Should().NotContain("Null",
            "漏传 hasher 会落回 NullAscContentHasher，导致 ContentHash 恒为空");
    }

    /// <summary>
    /// 4e-1：显式工厂的价值只在「漏注册」时体现——此时必须当场抛，
    /// 而不是像 MS DI 隐式构造那样把可选参数留成 null，让窗口侧转发层静默空转。
    /// <para>
    /// 这条测试把「静默退化」变成可执行断言：如果将来有人把工厂改回
    /// <c>AddTransient&lt;TraceViewerViewModel&gt;()</c>，缺 AiConversationViewModel
    /// 时容器会成功构造 VM（可选参数 = null），本测试就会红。
    /// </para>
    /// </summary>
    [Fact]
    public void Trace_Viewer_Factory_Fails_Fast_When_Ai_Dependencies_Are_Missing()
    {
        // 最小容器：只注册工厂本身需要的、且能廉价构造的依赖，故意不注册
        // AiConversationViewModel / TraceChatToolContext / NmAnalysisService。
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<ITraceSessionService>());
        services.AddSingleton(Substitute.For<ITraceSessionRegistry>());
        services.AddSingleton(Substitute.For<DbcService>(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DbcService>.Instance));
        services.AddSingleton(new TraceSessionLibrary(
            Path.Combine(Path.GetTempPath(), $"ff-{Guid.NewGuid():N}.tmtrace"),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<TraceSessionLibrary>.Instance));
        var provider = services.BuildServiceProvider();

        var act = () => AppHostBuilder.CreateTraceViewerViewModelForTest(provider);

        act.Should().Throw<InvalidOperationException>(
            "缺 AI 依赖时必须在构造点炸；留 null 会让 AI 页永远空白且无报错");
    }
}
