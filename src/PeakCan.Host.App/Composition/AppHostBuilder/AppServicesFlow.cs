using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.J1939;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Bench;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.App.ViewModels.Xcp;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Devices;
using PeakCan.HIL.Core.Path;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Infrastructure.Composition;
using PeakCan.Host.Infrastructure.Peak;
using PeakCan.Host.Infrastructure.Zlg;
using Polly;
using PeakCan.Host.Core.Path;

namespace PeakCan.Host.App.Composition;

public partial class AppHostBuilder
{
    // Flow C: App services (v1.2.11 PATCH Item 5/6 + v1.2.12 PATCH Items 5/11 + v1.6.5 PATCH Item 1 + v1.6.6 PATCH Item 1 + v1.6.10 PATCH Item 2 + v1.7.0 MINOR Item 1 + v0.5.0 + v1.4.0 MINOR + v1.5.1 PATCH Item 2 + v2.0.6 PATCH Bug-2 + earlier).
    // Extracted from Build() verbatim per W11 D5.

    /// <summary>
    /// Register the App-layer services (Trace, Send, Dbc, Path, Script, Statistics, Record, Replay, CyclicSend, CyclicDbcSend, DbcSend).
    /// Extracted from Build() body as a private helper (W11 R3 mitigation).
    /// </summary>
    private void RegisterAppServices(IServiceCollection services)
    {
        // P0-2/P0-3: secondary-window lifecycle host — DI singleton so
        // AppShellViewModel + SendViewModel share one cache (Multi-frame
        // opens a single window from either entry).
        services.AddSingleton<WindowStateStore>();
        services.AddSingleton<WindowHostService>(sp =>
            new WindowHostService(sp.GetRequiredService<WindowStateStore>()));
        // P1-1: device providers — one per supported CAN-box family (PEAK + ZLG).
        // 显式绑定 PeakChannelEnumerator：不能让它解析到复合枚举器，
        // 否则 ZLG 通道会被算进 PEAK 设备，只插 ZLG 时界面仍默认选 PEAK。
        services.AddSingleton<ICanDeviceProvider>(sp => new PeakCanDeviceProvider(
            sp.GetRequiredService<PeakChannelEnumerator>(),
            sp.GetRequiredService<ILogger<PeakCanDeviceProvider>>()));
        // 显式绑定具体 ZlgChannelEnumerator：ZlgCanDeviceProvider 只需要 ZLG 自己的通道，
        // 不能解析复合枚举器（否则会把 PEAK 通道也列进 ZLG 设备）。
        services.AddSingleton<ICanDeviceProvider>(sp => new ZlgCanDeviceProvider(
            sp.GetRequiredService<ZlgChannelEnumerator>(),
            sp.GetRequiredService<ILogger<ZlgCanDeviceProvider>>()));
        // v1.2.12 PATCH Item 11: TraceService now takes an ILogger<TraceService>
        // so its OnError path is observable in Release builds (Debug.WriteLine
        // was previously stripped). Production DI resolves the logger from
        // the host's LoggingServiceCollection; NullLogger fallback exists
        // for tests that do not assert on log output.
        services.AddSingleton<TraceService>(sp =>
            new TraceService(
                // 2c：扇出中枢取代单 VM——只认 VM 会让第二实例收不到帧（§3.2 第 1 条）。
                sp.GetRequiredService<PeakCan.Host.App.Services.Trace.TraceInstanceHub>(),
                sp.GetRequiredService<ILogger<TraceService>>()));
        // TraceService is a BackgroundService; its 50ms drain loop lives in
        // ExecuteAsync and only fires when the host starts it. Without this
        // AddHostedService line, frames pile up in the bounded channel and
        // TotalFrameCount stays 0 even though fan-out delivers them. Same
        // bug pattern as the IHost.StartAsync miss in App.xaml.cs.
        services.AddHostedService(sp => sp.GetRequiredService<TraceService>());
        // v1.6.5 PATCH Item 1: token-bucket send-rate-limit decorator.
        // Register CoreSendService (raw, exempt from rate-limit) and a
        // SendService factory that wraps it with RateLimitedSendService.
        // UI callers (CanApi, SendViewModel, DbcSendViewModel,
        // CyclicSendService, CyclicDbcSendService) resolve SendService
        // via C# polymorphism and receive the decorator; Replay +
        // IsoTp resolve CoreSendService directly (see below).
        // 总 spec §6.3 / §2.3：全局写闸门。Stop 执行期间关闭它，
        // SendService 的两条重载据此拒绝新写请求。必须是单例——
        // 协调器关的那个闸门，必须就是发送路径看的那个。
        services.AddSingleton<PeakCan.Host.App.Services.Measurement.WriteGate>();
        // 闸门装在 CoreSendService（最底层）：Replay 与 IsoTp 直接解析它、
        // 绕过 RateLimitedSendService 装饰器，正是 §2.3 点名的写入入口。
        // 装在上层会让这两个入口绕过闸门。
        services.AddSingleton<CoreSendService>(sp => new CoreSendService(
            sp.GetRequiredService<ILogger<PeakCan.Host.App.Services.SendService>>(),
            sp.GetRequiredService<PeakCan.Host.App.Services.Measurement.WriteGate>()));
        services.AddSingleton<SendService>(sp => new RateLimitedSendService(
            inner: sp.GetRequiredService<CoreSendService>(),
            maxFramesPerSecond: sp.GetRequiredService<IConfiguration>()
                .GetValue<int>("Send:MaxFramesPerSecond"),
            logger: sp.GetRequiredService<ILogger<RateLimitedSendService>>()));
        // v1.6.6 PATCH Item 1: DBC size + message-count caps, opt-in via
        // appsettings.json:Dbc section. DbcOptions.Unlimited when both
        // caps are 0 or absent — back-compat baseline preserved.
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>().GetSection("Dbc");
            return new DbcOptions(
                MaxFileSizeBytes: config.GetValue<long>("MaxFileSizeBytes"),
                MaxMessageCount: config.GetValue<int>("MaxMessageCount"));
        });
        services.AddSingleton<DbcService>(sp =>
            new DbcService(
                sp.GetRequiredService<ILogger<DbcService>>(),
                sp.GetRequiredService<DbcOptions>()));
        // v1.6.10 PATCH Item 2: opt-in extension of v1.6.4 PATCH hardcoded
        // allowlist — config-driven via Path:AllowedRoots:[] in appsettings.json.
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>().GetSection("Path");
            var allowedRoots = config.GetSection("AllowedRoots").Get<string[]>()
                ?? new[] { PathNormalizer.LocalAppDataPeakCanRoot };
            return new PathOptions(allowedRoots);
        });
        // v1.7.0 MINOR Item 1: V8 isolate resource caps for the script
        // engine. Bound from appsettings.json:Script section — see
        // ScriptEngineOptions for default values (64 MB heap, 16 MiB
        // new, 48 MiB old). Mirrors DbcOptions factory-closure pattern.
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>().GetSection("Script");
            return new PeakCan.Host.App.Services.Scripting.ScriptEngineOptions(
                MaxHeapSizeMB: config.GetValue<int?>("MaxHeapSizeMB") ?? 64,
                MaxNewSpaceSizeMB: config.GetValue<int?>("MaxNewSpaceSizeMB") ?? 16,
                MaxOldSpaceSizeMB: config.GetValue<int?>("MaxOldSpaceSizeMB") ?? 48);
        });
        services.AddSingleton<StatisticsService>();
        // StatisticsService is a BackgroundService; its 1Hz snapshot loop
        // needs IHostedService registration too. Without this, Stats view
        // never refreshes — matches TraceService bug pattern.
        services.AddHostedService(sp => sp.GetRequiredService<StatisticsService>());
        // v0.5.0: frame recording (ASC/CSV) and cyclic send.
        services.AddSingleton<RecordService>();
        // v1.2.12 PATCH Item 5: RecordService is a BackgroundService; its
        // writer thread + 1Hz flush need IHostedService registration.
        // Without this, ExecuteAsync never starts and frames never reach disk.
        services.AddHostedService(sp => sp.GetRequiredService<RecordService>());
        services.AddSingleton<CyclicSendService>();
        // 3b：全局测量协调器。参与者清单的唯一来源是 MeasurementParticipantFactory，
        // 集中在一处才有一条测试能钉住「漏掉一个领域」。
        //
        // 依赖分散在 4 个 flow 文件里注册（J1939/Flash/Xcp/Bench/Session 都不在本方法），
        // 但这不构成顺序问题：DI 容器在全部 flow 跑完后才 Build()，而这里所有
        // GetRequiredService 都在工厂闭包里，延迟到解析时才执行。
        services.AddSingleton<GlobalMeasurementCoordinator>(sp =>
        {
            var deps = new MeasurementParticipantDependencies(
                sp.GetRequiredService<ChannelRouter>(),
                sp.GetRequiredService<RecordService>(),
                sp.GetRequiredService<RecordViewModel>(),
                sp.GetRequiredService<XcpAcquisitionPanelViewModel>(),
                sp.GetRequiredService<ReplayViewModel>(),
                sp.GetRequiredService<BenchPanelViewModel>(),
                sp.GetRequiredService<CyclicSendService>(),
                sp.GetRequiredService<SendViewModel>(),
                sp.GetRequiredService<CyclicDbcSendService>(),
                sp.GetRequiredService<DbcSendViewModel>(),
                sp.GetRequiredService<J1939CyclicSendService>(),
                sp.GetRequiredService<MultiFrameSendViewModel>(),
                sp.GetRequiredService<TransmitViewModel>(),
                sp.GetRequiredService<ScriptEngine>(),
                sp.GetRequiredService<ScriptViewModel>(),
                sp.GetRequiredService<HilViewModel>(),
                sp.GetRequiredService<SessionPanelViewModel>(),
                sp.GetRequiredService<FlashPanelViewModel>(),
                // 「是否在采集」要看连接：门默认开，但没有已连接通道时帧不会到。
                // SendService.ActiveChannel 在连接成功时被 coordinator 设置、断开时清空。
                () => sp.GetRequiredService<SendService>().ActiveChannel is not null);

            return new GlobalMeasurementCoordinator(
                MeasurementParticipantFactory.Build(deps),
                sp.GetRequiredService<PeakCan.Host.App.Services.Trace.IMessageBoxPrompt>(),
                // owner 取主窗口：协调器不持有 Window 引用，延迟到弹框时才取。
                () => System.Windows.Application.Current?.MainWindow,
                // §6.3：Stop 执行期间关闭它，拒绝新的写请求。
                sp.GetRequiredService<PeakCan.Host.App.Services.Measurement.WriteGate>());
        });
        // v1.2.11 PATCH Item 3: register cyclic service as its interface
        // so SendViewModel can be tested with a fake via ICyclicSendService.
        services.AddSingleton<ICyclicSendService>(sp =>
            sp.GetRequiredService<CyclicSendService>());
        // v1.2.11 PATCH Item 5: named-frame library persistence.
        services.AddSingleton<SendFrameLibrary>();

        // v1.4.0 MINOR Replay: ReplayFrameSinkAdapter wraps SendService so
        // replay frames traverse the same outbound path as the SendView
        // (the adapter's XML doc explains why SendService and not
        // ChannelRouter — ChannelRouter is receive-only fan-out).
        // v1.6.5 PATCH Item 1: REPLAY IS EXEMPT from rate-limit —
        // timeline-driven playback must honor ASC timestamps; gating
        // it would scramble the timeline. Inject CoreSendService (raw)
        // instead of letting DI auto-resolve SendService (which would
        // be the RateLimitedSendService decorator).
        // Register the concrete type first so the IReplayFrameSink factory
        // and any direct IReplayService consumer share the same instance.
        services.AddSingleton<ReplayFrameSinkAdapter>(sp =>
            new ReplayFrameSinkAdapter(sp.GetRequiredService<CoreSendService>()));
        services.AddSingleton<IReplayFrameSink>(sp =>
            sp.GetRequiredService<ReplayFrameSinkAdapter>());
        // D3-R1: clock abstraction for replay — WallClockReplayClock uses
        // real DateTime.UtcNow + Timer + Task.Delay. Tests inject a fake.
        services.AddSingleton<IReplayClock, WallClockReplayClock>();
        services.AddSingleton<IReplayService, ReplayService>();
        // Task 6 (工作区 staged 恢复): 每次 Replay staging 都要一个独立的
        // IReplayService 实例；复用 live 单例会覆盖正在播放/已加载的状态。
        services.AddSingleton<Func<IReplayService>>(sp =>
            () => ActivatorUtilities.CreateInstance<ReplayService>(sp));
        // Task 6 (工作区恢复宿主): 内容哈希器 + 恢复宿主的生产接线。宿主内部
        // staging 只写隔离 registry/DBC/Replay 服务，Commit 走零加载 swap。
        // ReplayViewModel 的 staging 工厂在宿主解析时回设（??= 保留测试预置值）。
        services.AddSingleton<PeakCan.Host.App.Workspace.Recovery.IWorkspaceContentHasher,
            PeakCan.Host.App.Workspace.Recovery.Sha256WorkspaceContentHasher>();
        services.AddSingleton<PeakCan.Host.App.Workspace.Recovery.IWorkspaceRecoveryHost>(sp =>
        {
            var replay = sp.GetRequiredService<ReplayViewModel>();
            replay.StagingServiceFactory ??= sp.GetRequiredService<Func<IReplayService>>();
            return new PeakCan.Host.App.Workspace.Recovery.WorkspaceRecoveryHost(
                sp.GetRequiredService<PeakCan.Host.App.Services.Trace.ITraceSessionService>(),
                replay,
                sp.GetRequiredService<PeakCan.Host.App.Services.Trace.TraceSessionLibrary>(),
                sp.GetRequiredService<PeakCan.Host.App.Workspace.Recovery.IWorkspaceContentHasher>(),
                sp.GetRequiredService<PeakCan.Host.App.ViewModels.Uds.UdsLogAnalysisViewModel>());
        });
        // v1.4.0 MINOR Send DBC: stateless DbcEncodeService singleton
        // shared by DbcSendViewModel.
        services.AddSingleton<DbcEncodeService>();

        // v1.5.1 PATCH Item 2 (Periodic DBC send): independent service
        // per Decision 7 — does NOT share code with CyclicSendService.
        // Register concrete type first so the IReplayService-style
        // "interface and concrete resolve to same instance" pattern is
        // preserved.
        services.AddSingleton<CyclicDbcSendService>();
        services.AddSingleton<ICyclicDbcSendService>(sp =>
            sp.GetRequiredService<CyclicDbcSendService>());
        // v2.0.6 PATCH Bug-2: DbcSendViewModel must be registered as a
        // singleton so SendViewModel.DbcSend resolves to a real instance
        // in production (its ctor param defaults to null and DI never
        // wired it up). Without this, SendView.xaml's
        // DataContext="{Binding DbcSend}" evaluates to null, the DBC
        // sub-panel's ComboBox / DataGrid / Send button all bind to
        // nothing, and "DBC mode" appears empty even after a successful
        // DBC load. Dependencies (DbcEncodeService, SendService,
        // DbcService, ICyclicDbcSendService) are registered above.
        services.AddSingleton<DbcSendViewModel>(sp =>
        {
            var sendSvc = sp.GetRequiredService<PeakCan.Host.App.Services.SendService>();
            Func<long>? rejectedCountProvider = sendSvc is PeakCan.Host.App.Services.RateLimitedSendService rateLimited
                ? () => rateLimited.RejectedFrameCount
                : null;
            return new DbcSendViewModel(
                sp.GetRequiredService<DbcEncodeService>(),
                sendSvc,
                sp.GetRequiredService<DbcService>(),
                sp.GetRequiredService<ICyclicDbcSendService>(),
                // v3.1.0 MINOR: real ILogger<> (W1 silent-log fix).
                sp.GetRequiredService<ILogger<DbcSendViewModel>>(),
                rateLimitRejectedCountProvider: rejectedCountProvider);
        });

        // v3.53.1 PATCH P1a: API Key secure storage via Windows Credential Manager
        // (DPAPI-encrypted; NEVER plaintext appsettings.json per v3.52.0 hard-boundary).
        // Sprint 17 §3.3: wrap WCM as the primary store in a ChainedCredentialStore so
        // the WPF path also sees file/env credentials (WCM → env var → ~/.hil/credentials).
        services.AddSingleton<PeakCan.HIL.Core.Analysis.ICredentialStore>(sp =>
        {
            var winStore = new PeakCan.Host.App.Services.CredentialStore.WindowsCredentialManagerStore(
                sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<
                    PeakCan.Host.App.Services.CredentialStore.WindowsCredentialManagerStore>>());
            return new PeakCan.Host.Infrastructure.HIL.Analysis.ChainedCredentialStore(
                winStore, new PeakCan.Host.Infrastructure.HIL.Analysis.SimpleCredentialStore());
        });
        // "LlmClient" HttpClient — shared by Chat provider + HIL analysis.
        services.AddHttpClient("LlmClient", (sp, client) =>
        {
            var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PeakCan.HIL.Core.Analysis.LlmOptions>>().Value;
            client.Timeout = TimeSpan.FromSeconds(opts.TimeoutSeconds * 5);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("peakcan-host/3.61.0");
        })
        .AddPolicyHandler(LlmAnalysisComposition.GetRetryPolicy());
        // Sprint 19 Inc 8: HIL test failure analysis service (headless/CLI sibling).
        // P1-1（2026-09-06）：公共切片 LlmAnalysisComposition 单源（typed client +
        // retry 策略唯一源）。LlmOptions 绑定在 AppHostBuilder.cs:130（传 configuration
        // 会重复绑定，故此处不传）。ICredentialStore 上方已注册 Chained（WCM 优先），
        // 扩展内 TryAdd 兜底跳过。
        services.AddLlmAnalysis();
        // AI Chat: OpenAiCompatibleChatProvider, supports multi-vendor.
        services.AddSingleton<PeakCan.HIL.Core.Analysis.Chat.IChatProvider>(sp =>
        {
            var factory = sp.GetRequiredService<System.Net.Http.IHttpClientFactory>();
            var http = factory.CreateClient("LlmClient");
            var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<PeakCan.HIL.Core.Analysis.LlmOptions>>().Value;
            var creds = sp.GetRequiredService<PeakCan.HIL.Core.Analysis.ICredentialStore>();
            var logger = sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PeakCan.HIL.Core.Analysis.Chat.OpenAiCompatibleChatProvider>>();
            return new PeakCan.HIL.Core.Analysis.Chat.OpenAiCompatibleChatProvider(
                http, opts, creds, "PeakCan/deepseek/default", logger);
        });
    }
}

