using System.IO;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.SecOc;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Composition;

public partial class AppHostBuilder
{
    // Flow E: ViewModels batch 2 (v3.0 MINOR Task 7 + v3.2.0 MINOR + v3.5.0 MINOR + v3.6.0 MINOR + v3.6.4 PATCH + v3.7.0 MINOR + v3.10.0 MINOR + v3.11.0 MINOR + v0.8.0 + v3.0.8 + v1.2.12 PATCH Item 6 + earlier).
    // Extracted from Build() verbatim per W11 D5.

    /// <summary>
    /// Register ViewModels batch 2 (TraceViewer + TraceViewModel + SendViewModel + DbcViewModel + SignalChartViewModel + SignalViewModel + StatsViewModel + ScriptViewModel + supporting services).
    /// Extracted from Build() body as a private helper (W11 R3 mitigation).
    /// </summary>
    private void RegisterViewModelsBatch2(IServiceCollection services)
    {
        // === Range A: TraceViewer section (lines 120-223 original) ===

        // v3.0 MINOR Task 7: Trace Viewer (non-modal inspection window —
        // see docs/superpowers/specs/2026-07-03-trace-viewer-design.md).
        // ITraceViewerService follows the IReplayService precedent — singleton
        // so the ReplayTimeline + loaded ASC state is shared across consumers.
        // TraceViewerViewModel is transient (v3.x 会话状态剥离 Task 3): session
        // state moved to the singleton ITraceSessionService, so each window open
        // resolves a fresh instance while sources / watch list / filters survive
        // via the service. TraceViewerView itself is NOT registered with DI: WPF
        // Window ctor requires STA, and the AppShell shell already owns a
        // cached lazy field (_traceViewerView) matching the ShowReplayCommand
        // precedent — see AppShellViewModel.ShowTraceViewer for the resolve
        // path (resolves TraceViewerViewModel from DI on first show, news
        // a TraceViewerView with it).
        // v3.2.0 MINOR: TraceViewerViewModel is now backed by ITraceSessionRegistry
        // instead of a single ITraceViewerService. The per-load
        // TraceViewerService instances live inside the registry (created on
        // LoadAsync, disposed on UnloadAsync). Palette (Tableau-10) is wired
        // before the registry so the registry ctor can resolve colors.
        // ITraceViewerService is no longer registered as a singleton — the
        // registry owns its service instances.
        services.AddSingleton<PeakCan.Host.App.Services.Trace.ITracePalette,
                                       PeakCan.Host.App.Services.Trace.TableauPalette>();
        // v3.10.0 MINOR T4 (H5): bind ReplayOptions from configuration.
        // Mirrors DbcOptions / PathOptions / ScriptEngineOptions factory-closure
        // pattern so the operator can dial the ASC parser size cap via
        // appsettings.json:Replay:MaxFileSizeBytes without a recompile. When
        // the section is absent the 200 MB default (ReplayOptions.DefaultMaxFileSizeBytes)
        // is preserved, so legacy operators see no observable change.
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var maxBytes = config.GetValue<long?>("Replay:MaxFileSizeBytes")
                ?? ReplayOptions.DefaultMaxFileSizeBytes;
            return new ReplayOptions(MaxFileSizeBytes: maxBytes);
        });
        // v3.10.0 MINOR T4 (H5): inject the configured ReplayOptions into
        // the registry so each per-load TraceViewerService receives the
        // operator's appsettings.json override. Pre-fix, the registry's
        // 2-arg ctor used ReplayOptions.Default internally and the DI
        // binding above was silently discarded — configurability goal unmet.
        //
        // v3.52.1 PATCH T1 D1: concrete-first dual forward. The concrete
        // TraceSessionRegistry is registered as the singleton anchor;
        // ITraceSessionRegistry forwards to it. Both keys resolve to the
        // same singleton instance — no double-allocation.
        services.AddSingleton<PeakCan.Host.App.Services.Trace.TraceSessionRegistry>(sp =>
            new PeakCan.Host.App.Services.Trace.TraceSessionRegistry(
                sp.GetRequiredService<PeakCan.Host.App.Services.Trace.ITracePalette>(),
                sp.GetRequiredService<ILoggerFactory>(),
                sp.GetRequiredService<ReplayOptions>()));
        services.AddSingleton<PeakCan.Host.App.Services.Trace.ITraceSessionRegistry>(sp =>
            sp.GetRequiredService<PeakCan.Host.App.Services.Trace.TraceSessionRegistry>());
        // v3.x (会话状态剥离 Task 2): Trace 会话级状态（watch 列表 / 分组 /
        // master / 全局过滤）+ 打开会话的唯一归属。Singleton——AppShellViewModel
        // 与 TraceViewerViewModel（Task 3 透传）共享同一会话状态。VM 的
        // transient 化在 Task 3 做，本 task 只注册 service。
        services.AddSingleton<PeakCan.Host.App.Services.Trace.ITraceSessionService,
            PeakCan.Host.App.Services.Trace.TraceSessionService>();
        // TraceViewerViewModel requires ILogger<T> + DbcService + ITraceSessionRegistry.
        // DbcService is registered above (singleton, AddSingleton with factory);
        // the logger is auto-wired by Microsoft.Extensions.Hosting.
        // v3.x (会话状态剥离 Task 3): TraceViewerViewModel 改为 transient（窗口级
        // 生命周期）。会话级状态已由 ITraceSessionService（singleton）承载，VM 只
        // 转发属性——窗口关闭时 VM 由 TraceViewerView.Closed dispose 释放，重开窗口
        // 由 DI 工厂新建实例。窗口级状态（scrubber / chart / 聊天 / 锚点）随窗口
        // 销毁，不再依赖 Reset() 手工清理。
        // Task 12 (J1939 L2): offline reassembly service backing the Trace
        // Viewer "J1939 重组" panel. Stateless per-call Reassemble → singleton;
        // resolved into the transient TraceViewerViewModel ctor below.
        services.AddSingleton<PeakCan.Host.App.Services.J1939.J1939ReassemblyService>();
        services.AddTransient<TraceViewerViewModel>();
        // v3.5.0 MINOR: persists Trace Viewer multi-trace sessions to .tmtrace
        // bundle files. Consumed by TraceViewerViewModel.SaveSessionAsync /
        // OpenSessionAsync commands.
        services.AddSingleton<PeakCan.Host.App.Services.Trace.TraceSessionLibrary>();
        // v3.11.0 MINOR T2 (H7): shared BuildSnapshot logic for Trace +
        // Replay VMs. Both VMs delegate the scalar envelope + content-hash
        // computation to this helper; VM-specific Sources / Playback /
        // Viewports stay on the caller. Singleton because it owns no
        // state (only a hasher reference + a logger).
        services.AddSingleton<PeakCan.Host.App.Services.Trace.TraceSessionSnapshotBuilder>();
        // v3.6.4 PATCH: hash-based .asc relocation. IAscContentHasher
        // computes SHA-256 of an .asc's contents (stored alongside the
        // path in the bundle); IAscLocator walks user-known directories
        // when the recorded path is missing and recovers the file via
        // hash match. The search-dir list lives at
        // %APPDATA%/PeakCan.Host/asc-search-dirs.json (a future MINOR
        // can add a Settings UI; this PATCH keeps the surface minimal).
        services.AddSingleton<PeakCan.Host.Core.Services.IAscContentHasher,
                                       PeakCan.Host.Core.Services.Sha256AscContentHasher>();
        services.AddSingleton<PeakCan.Host.Core.Services.IAscLocator,
                                       PeakCan.Host.Core.Services.FileSystemAscLocator>();
        // v3.6.0 MINOR T3: most-recently-used list backing the AppShell
        // File ▸ Open Recent menu. Singleton so AppShell and any future
        // consumer (e.g. keyboard shortcut handler) observe the same
        // ordering. Persists to %APPDATA%/PeakCan.Host/recent-sessions.json
        // via internal DefaultPath (mirrors TraceSessionLibrary pattern).
        services.AddSingleton<PeakCan.Host.App.Services.Trace.RecentSessionsService>();

        // v3.6.0 MINOR T2: auto-save + auto-restore prompt. Wired into
        // App.OnExit (flush) and App.OnStartup (prompt) so users get
        // their session back across app restarts without manual Save.
        services.AddSingleton<
            PeakCan.Host.App.Services.Trace.TraceSessionAutoSaver>();
        // v3.7.0 MINOR Chunk 3: Replay auto-save + restore-prompt. Shares
        // the same IAutoSavePrefsStore / IMessageBoxPrompt singletons as
        // Trace (one opt-out flag for both tabs).
        services.AddSingleton<
            PeakCan.Host.App.Services.Trace.ReplaySessionAutoSaver>();
        services.AddSingleton<
            PeakCan.Host.App.Services.Trace.IReplayViewModelProvider,
            PeakCan.Host.App.Services.Trace.ServiceProviderReplayViewModelProvider>();
        services.AddSingleton<
            PeakCan.Host.App.Services.Trace.IAutoSavePrefsStore>(sp =>
            new PeakCan.Host.App.Services.Trace.FileAutoSavePrefsStore(
                Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "PeakCan.Host", "auto-save-prefs.json"),
                sp.GetRequiredService<ILogger<PeakCan.Host.App.Services.Trace.FileAutoSavePrefsStore>>()));
        services.AddSingleton<
            PeakCan.Host.App.Services.Trace.IMessageBoxPrompt,
            PeakCan.Host.App.Services.Trace.WpfMessageBoxPrompt>();

        // === Range B: TraceViewModel + SendViewModel + DbcViewModel + SignalChartViewModel + SignalViewModel + StatsViewModel + ScriptViewModel ===

        // 2026-09-06 P1-2（Bind 模式清零）：TraceViewModel 改 ctor 注入 DbcService
        // （参数less 重载保留给测试）。显式工厂确保解析到带 DBC 的单例。
        // 2026-09-16 SecOC plan：工厂内赋徽章 resolver（joiner 未注册时保持
        // null → 全"离线不验"，零回归；joiner 单例在 AppHostBuilder 注册）。
        services.AddSingleton(sp =>
        {
            var vm = new TraceViewModel(sp.GetRequiredService<DbcService>());
            if (sp.GetService<SecOcBadgeJoiner>() is { } joiner)
                vm.SecOcBadgeResolver = joiner.Join;
            // 2c：主实例必须进扇出中枢，否则它一个帧都收不到（TraceService 只认 hub）。
            sp.GetRequiredService<PeakCan.Host.App.Services.Trace.TraceInstanceHub>().Register(vm);
            return vm;
        });

        // 2c §3.2：Trace 多实例的扇出中枢与按实例造 VM 的工厂。
        // hub 无 VM 依赖，不会与上面那条形成构造环。
        services.AddSingleton(sp => new PeakCan.Host.App.Services.Trace.TraceInstanceHub(
            sp.GetRequiredService<ILogger<PeakCan.Host.App.Services.Trace.TraceInstanceHub>>()));
        services.AddSingleton(sp => new PeakCan.Host.App.Services.Trace.TraceInstanceFactory(
            sp.GetRequiredService<DbcService>(),
            sp.GetService<SecOcBadgeJoiner>(),
            sp.GetRequiredService<PeakCan.Host.App.Services.Trace.TraceInstanceHub>(),
            sp.GetRequiredService<TraceViewModel>()));
        // A4 orphan PATCH (v3.0.8): SendViewModel needs a
        // Func<long> that returns the current rate-limit rejected
        // frame count. Resolved by pattern-matching the registered
        // SendService against RateLimitedSendService. The null branch
        // is defensive-only — current DI always wraps the SendService
        // in a RateLimitedSendService decorator (line 175-180 below
        // registers a factory that always returns the decorator, even
        // when MaxFramesPerSecond=0 the decorator instance is still
        // constructed and its RejectedFrameCount stays at 0). The
        // pattern-match is future-proofing against a DI refactor that
        // might bypass the decorator for callers that opt out of rate
        // limiting.
        // Task 19: J1939 send panel (spec §8.2)。CyclicSendService 走 Core 的
        // ITimerFactory（CyclicTimerFactory，CoreInfrastructureFlow 已注册）；VM 与
        // 服务均 singleton——运行状态跨 tab 切换保持（同 NodeSetupViewModel 先例）。
        services.AddSingleton<PeakCan.Host.App.Services.J1939.J1939CyclicSendService>();
        services.AddSingleton<J1939SendViewModel>();
        services.AddSingleton<SendViewModel>(sp =>
        {
            var sendSvc = sp.GetRequiredService<PeakCan.Host.App.Services.SendService>();
            Func<long>? rejectedCountProvider = sendSvc is PeakCan.Host.App.Services.RateLimitedSendService rateLimited
                ? () => rateLimited.RejectedFrameCount
                : null;
            return new SendViewModel(
                sendSvc,
                sp.GetRequiredService<ILogger<SendViewModel>>(),
                sp.GetRequiredService<ICyclicSendService>(),
                sp.GetService<SendFrameLibrary>(),
                dbcSend: sp.GetRequiredService<DbcSendViewModel>(),
                multiFrameVm: sp.GetRequiredService<MultiFrameSendViewModel>(),
                rateLimitRejectedCountProvider: rejectedCountProvider,
                // P0-3: shared secondary-window host (DI singleton — same
                // instance as AppShellViewModel so Multi-frame is one window).
                windowHost: sp.GetRequiredService<WindowHostService>(),
                // Task 19: J1939 send sub-panel (DI auto-resolves the VM +
                // its J1939CyclicSendService dependency).
                j1939Send: sp.GetRequiredService<J1939SendViewModel>());
        });
        // v1.2.12 PATCH Item 6: also register as IHostedService so the
        // host disposes it on shutdown (same rationale as RecordViewModel).
        services.AddHostedService(sp => sp.GetRequiredService<SendViewModel>());
        services.AddSingleton<DbcViewModel>();
        // 二期：33ms 实时刷新 Timer 持有在 VM 内，注册为 hosted service 让宿主退出时 Dispose。
        services.AddHostedService(sp => sp.GetRequiredService<DbcViewModel>());
        // v0.8.0: signal chart VM must be registered before SignalViewModel
        // (SignalViewModel depends on it via constructor injection).
        services.AddSingleton<SignalChartViewModel>();
        services.AddSingleton<SignalViewModel>();
        // v1.2.12 PATCH Item 6: also register as IHostedService so the
        // host disposes the System.Threading.Timer drain on shutdown.
        // Without this, the timer's strong ref to the VM keeps the VM
        // alive across STA-WPF xunit fixtures and after shell teardown.
        services.AddHostedService(sp => sp.GetRequiredService<SignalViewModel>());
        services.AddSingleton<StatsViewModel>();
        services.AddSingleton<ScriptViewModel>();
        // Task 18: Nodes tab 宿主 VM（singleton——运行状态跨 tab 切换保持，spec §10.2）。
        // 依赖 NodeHostService / NodeConfigLibrary / DbcService / IFileDialogService，
        // 均已在 Flow C / AppHostBuilder.Build 注册。
    }
}

