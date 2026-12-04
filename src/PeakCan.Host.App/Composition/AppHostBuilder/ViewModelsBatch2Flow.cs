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
    /// <summary>
    /// TraceViewer 窗口 VM 的显式构造（4e-1）。
    /// <para>
    /// 必须是显式工厂：VM 的 ctor 有多个可选参数，交给 MS DI 隐式构造时
    /// 它「能填就填、填不了留 null」——窗口侧转发层会静默退化为空实现
    /// （AI 页永远空白、工具永远降级），且没有任何报错。
    /// </para>
    /// <para>
    /// <b>每个可选参数都必须在这里显式传</b>：漏一个不会报错，而是落回 ctor 的
    /// null 兜底，功能静默退化。已知的三个真实后果：
    /// <list type="bullet">
    ///   <item><c>fileDialog</c> 漏传 → 「添加追踪…」永远提示服务不可用（SourceFlow.cs:52）。</item>
    ///   <item><c>hasher</c> 漏传 → 手动保存的 .tmtrace 里 ContentHash 恒为 ""，
    ///         文件移动后的 SHA-256 重定位失效（SessionFlow.cs:107）。</item>
    ///   <item><c>aiConversation</c> 漏传 → AI 页空白（本条是 4e-1 新增）。</item>
    /// </list>
    /// </para>
    /// <para>
    /// 用 <c>GetRequiredService</c> 取依赖：漏注册时在这里当场抛，
    /// 而不是等用户点开某个功能才发现。
    /// </para>
    /// </summary>
    /// <summary>测试入口：直接调生产工厂，验证「缺依赖即抛」。</summary>
    internal static TraceViewerViewModel CreateTraceViewerViewModelForTest(IServiceProvider sp)
        => CreateTraceViewerViewModel(sp);

    private static TraceViewerViewModel CreateTraceViewerViewModel(IServiceProvider sp)
        => new(
            sp.GetRequiredService<PeakCan.Host.App.Services.Trace.ITraceSessionService>(),
            sp.GetRequiredService<PeakCan.Host.App.Services.Trace.ITraceSessionRegistry>(),
            sp.GetRequiredService<DbcService>(),
            sp.GetRequiredService<ILogger<TraceViewerViewModel>>(),
            sp.GetRequiredService<PeakCan.Host.App.Services.Trace.TraceSessionLibrary>(),
            // ---- 既有窗口能力（v3.11.4 / v3.6.4 / v3.11.0）----
            // 显式工厂必须把它们带上：不传不会报错，只会静默退化。
            fileDialog: sp.GetRequiredService<PeakCan.HIL.Core.IFileDialogService>(),
            hasher: sp.GetRequiredService<PeakCan.Host.Core.Services.IAscContentHasher>(),
            locator: sp.GetRequiredService<PeakCan.Host.Core.Services.IAscLocator>(),
            builder: sp.GetRequiredService<PeakCan.Host.App.Services.Trace.TraceSessionSnapshotBuilder>(),
            j1939Reassembly: sp.GetRequiredService<PeakCan.Host.App.Services.J1939.J1939ReassemblyService>(),
            // ---- 4e-1：单例对话 / 工具上下文 / NM 分析 ----
            // 窗口级副作用：AI 页绑定与工具宿主都靠这三个实例，漏传即静默失效。
            aiConversation: sp.GetRequiredService<AiConversationViewModel>(),
            chatToolContext: sp.GetRequiredService<PeakCan.Host.App.Services.ChatTools.TraceChatToolContext>(),
            nmAnalysis: sp.GetRequiredService<PeakCan.Host.App.Services.Nm.NmAnalysisService>());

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
        // Task 6 (工作区 staged 恢复): 隔离 staging registry 的工厂。每次调用都
        // 新建独立的 TraceSessionRegistry——staging 期间禁止写入 live registry。
        // TraceSessionService 的可选 ctor 参数消费它；漏注册时 MS DI 会用默认
        // null，此时服务回退到 live registry 的 CreateStagingRegistry（仍是隔离
        // 实例），不会把 staging 写进 live。
        services.AddSingleton<Func<PeakCan.Host.App.Services.Trace.ITraceSessionRegistry>>(sp =>
            () => new PeakCan.Host.App.Services.Trace.TraceSessionRegistry(
                sp.GetRequiredService<PeakCan.Host.App.Services.Trace.ITracePalette>(),
                sp.GetRequiredService<ILoggerFactory>(),
                sp.GetRequiredService<ReplayOptions>()));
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
        // 4e-1：NM 分析抽成单例（AI 对话是单例，不能挂在 transient 窗口 VM 上）。
        // 窗口 VM 与 TraceChatToolContext 共享同一份缓存与 profile 选择。
        services.AddSingleton<PeakCan.Host.App.Services.Nm.NmAnalysisService>();
        // 4e-1：单例工具上下文。对话 VM 用它跑 22 个工具；TraceViewer 窗口把自己
        // 注册成它的宿主（窗口级副作用），关窗后工具降级但集合操作仍可用。
        services.AddSingleton<PeakCan.Host.App.Services.ChatTools.TraceChatToolContext>(sp =>
            new PeakCan.Host.App.Services.ChatTools.TraceChatToolContext(
                sp.GetRequiredService<PeakCan.Host.App.Services.Trace.ITraceSessionService>(),
                sp.GetRequiredService<PeakCan.Host.App.Services.Trace.ITraceSessionRegistry>(),
                sp.GetRequiredService<DbcService>(),
                sp.GetRequiredService<PeakCan.Host.App.Services.Nm.NmAnalysisService>()));
        // 4e-1：单例对话 VM（TraceViewer 的 AI 页与 ai 视图共享）。
        services.AddSingleton<AiConversationViewModel>(sp =>
        {
            var vm = new AiConversationViewModel(
                sp.GetRequiredService<PeakCan.Host.App.Services.ChatTools.TraceChatToolContext>(),
                sp.GetRequiredService<PeakCan.Host.App.Services.ChatTools.TraceChatToolContext>(),
                sp.GetRequiredService<ILogger<AiConversationViewModel>>(),
                chatProvider: sp.GetService<PeakCan.HIL.Core.Analysis.Chat.IChatProvider>(),
                credentialStore: sp.GetService<PeakCan.HIL.Core.Analysis.ICredentialStore>());
            // 草稿确认由组合根一次性安装（子 spec §8.3）。
            // **不能**只在 UDS Handoff 打开窗口时 `??=` 装：那样 `ai` 停靠视图
            // 永远没有确认对话框，未来 Trace 入口遇到草稿会被静默拒绝
            // （只显示 hint，用户以为按钮坏了）。
            vm.ConfirmReplaceDraft = _ => System.Windows.MessageBox.Show(
                "AI 输入框里有未发送的草稿。\n\n要替换为本次分析问题吗？",
                "在 AI 中分析", System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Question)
                == System.Windows.MessageBoxResult.Yes;
            return vm;
        });
        // 显式工厂而不是 `AddTransient<TraceViewerViewModel>()`：
        // 后者的 ctor 有一堆可选参数（aiConversation / chatToolContext / nmAnalysis …），
        // MS DI 会「能填就填、填不了就留 null」——窗口侧转发层会因此静默退化为空实现
        // （AI 页永远空白、工具永远降级），且没有任何报错。这里显式传入，
        // 少一个注册就在启动时炸，而不是等用户点开 AI 页才发现。
        services.AddTransient<TraceViewerViewModel>(CreateTraceViewerViewModel);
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

