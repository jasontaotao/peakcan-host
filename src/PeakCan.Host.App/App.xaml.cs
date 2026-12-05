using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.App.Workspace.Layout;
using Serilog;
using SerilogLogger = Serilog.ILogger;

namespace PeakCan.Host.App;

/// <summary>
/// WPF application bootstrap. Builds the DI host in <see cref="OnStartup"/>,
/// stores the <see cref="IServiceProvider"/> on a static for ad-hoc resolution,
/// installs global exception handlers, and shows the <see cref="AppShell"/>
/// window with the <see cref="AppShellViewModel"/> resolved from DI.
/// <para>
/// We intentionally do <i>not</i> set <c>StartupUri</c> in <c>App.xaml</c>:
/// the shell's <c>DataContext</c> must come from the DI container so that
/// its constructor (ChannelRouter, ILogger, …) is invoked.
/// </para>
/// <para>
/// <b>Global exception handling:</b> every unhandled exception from the
/// .NET threadpool (<c>AppDomain.CurrentDomain.UnhandledException</c>),
/// the WPF dispatcher (<c>DispatcherUnhandledException</c>), and
/// unobserved task failures (<c>TaskScheduler.UnobservedTaskException</c>)
/// is logged at error / critical level through Serilog. The dispatcher
/// exception is intentionally <i>not</i> marked handled — a UI exception
/// has already corrupted the dispatcher loop, so a controlled crash with
/// a log line is safer than continuing in an undefined state.
/// </para>
/// <para>
/// <b>Host lifecycle:</b> the <see cref="IHost"/> is stored as
/// <see cref="_host"/> and disposed in <see cref="OnExit"/>. The previous
/// implementation leaked the host (local variable in OnStartup) so
/// hosted services like <c>SinkWiringService</c> never had
/// <c>StopAsync</c> called on application exit.
/// </para>
/// </summary>
public partial class App : Application
{
    /// <summary>
    /// Process-wide DI service provider, set during <see cref="OnStartup"/>.
    /// Exposed for view-model code that needs ad-hoc resolution (rare —
    /// prefer constructor injection). Never null after startup.
    /// </summary>
    public static IServiceProvider Services { get; private set; } = null!;

    /// <summary>
    /// The composition root <see cref="IHost"/>. Stored so <see cref="OnExit"/>
    /// can call <c>StopAsync</c> + <c>Dispose</c> to gracefully shut down
    /// hosted services. Was previously a local variable in OnStartup,
    /// which meant the host (and every BackgroundService inside it) was
    /// never disposed on application exit.
    /// </summary>
    private IHost? _host;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // v1.2.9: register the legacy code-page encoding provider
        // (GBK/CP936, CP932, CP949, etc.) before any DBC load
        // attempt. .NET Core / .NET 5+ only ships UTF-8/16/32 by
        // default; the DbcService.ReadDbcTextAsync helper falls
        // back to the system OEM code page on UTF-8 decode
        // failure, which throws NotSupportedException if the
        // provider isn't registered. Registration is idempotent
        // and process-global; safe to call here before DI
        // container construction.
        System.Text.Encoding.RegisterProvider(
            System.Text.CodePagesEncodingProvider.Instance);
        // Install the global handlers BEFORE we touch the DI host, so
        // any failure during host construction is captured. The static
        // method is also exposed for test verification of the
        // subscription side-effect. The dispatcher handler is an
        // instance event on Application, so it is registered here
        // (not in the static helper).
        InstallStaticGlobalExceptionHandlers();
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        _host = new AppHostBuilder().Build();
        // v1.2.12: OnStartup is now async void so we can await
        // IHost.StartAsync without blocking the WPF STA thread. The
        // previous sync-over-async (GetAwaiter().GetResult()) was a
        // latent STA deadlock: any future hosted service that captures
        // the WPF Dispatcher SynchronizationContext in StartAsync
        // would have posted back to the UI thread we were blocking.
        // ConfigureAwait(false) ensures the continuation (including
        // _shell.Show()) runs on the threadpool, not back on STA.
        // BackgroundService.StartAsync itself awaits ExecuteAsync on
        // the threadpool without capturing the WPF SynchronizationContext,
        // so the STA UI thread is never posted back to during StartAsync.
        try
        {
            await _host.StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Failure path: the previous implementation rethrew, which
            // crashed the process inside OnStartup with no chance to log
            // through the WPF dispatcher. We now log via Serilog and
            // call Shutdown(1) so the application exits cleanly with a
            // non-zero exit code and the failure is visible in the log.
            Log.Logger.Fatal(ex, "IHost.StartAsync threw during OnStartup");
            Shutdown(1);
            return;
        }
        Services = _host.Services;
        // _shell.Show() runs on the threadpool after the await, so we
        // must Dispatcher.Invoke Show to guarantee the window is created
        // on the WPF STA thread. Without this, Show() would throw on
        // .NET 10: "The calling thread must be STA".
        //
        // P2-6 review r1: resolve AppShell through the DI factory
        // (WindowAndHostedServicesFlow) instead of `new AppShell { DataContext
        // = ... }`. The factory injects WindowStateStore (P0-5, previously
        // latent — always null here) and LayoutStateStore (P2-6), and fires
        // their LoadAsync once at startup. DataContext comes from the factory
        // (resolved AppShellViewModel), so XAML bindings still resolve.
        var shell = Services.GetRequiredService<AppShell>();
        // v3.6.0 MINOR T2: resolve the auto-saver + session service up
        // front so the post-Show dispatcher block can chain the restore
        // prompt. v3.x (会话状态剥离 Task 4): auto-restore 改拿
        // ITraceSessionService —— VM 已 transient，不再作为恢复目标。
        var autoSaver = Services.GetRequiredService<TraceSessionAutoSaver>();
        var traceSession = Services.GetRequiredService<ITraceSessionService>();
        // v3.7.0 MINOR Chunk 3: chain a second restore prompt for the
        // Replay tab. Each prompt is independent — user can say Yes to
        // one and No to the other. Worst case: 2 MessageBoxes in a row
        // on app start (annoying but correct).
        var replaySaver = Services.GetRequiredService<ReplaySessionAutoSaver>();
        var replayVm = Services.GetRequiredService<ReplayViewModel>();
        _ = Dispatcher.InvokeAsync(async () =>
        {
            // v3.9.1 PATCH Bug #1: explicitly assign Application.Current.MainWindow
            // BEFORE shell.Show() so non-modal secondary windows (Trace Viewer,
            // Multi-frame send, etc.) resolve a non-null owner for cascade-close.
            // WPF's default fallback is "first shown Window", which would
            // otherwise be Trace Viewer if it was opened earlier — fragile and
            // was the root cause of Trace Viewer surviving AppShell close.
            Application.Current.MainWindow = shell;
            shell.Show();

            // 9c Task 9/17：Show 之后才跑启动续体（资源选择提示需要 owner 窗口）。
            // 具体分流抽到 RunStartupRecoveryAsync，测试可驱动真实决策路径。
            await RunStartupRecoveryAsync(
                shell.WorkspaceStartupOutcome,
                () => shell.CompleteStartupRestoreAsync(),
                ct => autoSaver.ApplyAutoSnapshotAsync(traceSession, ct),
                ct => replaySaver.ApplyAutoSnapshotAsync(replayVm, ct),
                Log.Logger).ConfigureAwait(true);
        });
    }

    /// <summary>
    /// 启动文档已被工作区接受（含 Partial）时，旧的 Trace/Replay AutoSaver 必须
    /// 跳过：它们恢复的是另一套快照真相，会在工作区恢复之后覆盖视图状态。
    /// Failed/None 没有可用文档，继续旧 AutoSaver 路径。
    /// </summary>
    internal static bool ShouldSkipStartupAutoSavers(WorkspaceStartupOutcome outcome)
        => outcome == WorkspaceStartupOutcome.Applied;

    /// <summary>
    /// Show 之后的启动恢复分流（9c Task 17 / Ruling P31）。
    /// <para>
    /// <b>Applied（含 Partial）：</b>只执行 <paramref name="completeStartup"/> 完成
    /// 启动续体，两条旧 AutoSaver 委托都不得调用——文档已被工作区接受，旧快照
    /// 真相不得覆盖视图状态。
    /// <b>Failed/None：</b>没有可用工作区文档，按 NormalStartup 调用两条 AutoSaver。
    /// </para>
    /// <para>
    /// 这是 <see cref="OnStartup"/> dispatcher 块实际调用的生产 seam；测试直接驱动
    /// 它，删除 skip 分支会让 Applied 用例变红。异常按既有语义只记 warning，
    /// 不阻断启动。
    /// </para>
    /// </summary>
    internal static async Task RunStartupRecoveryAsync(
        WorkspaceStartupOutcome outcome,
        Func<Task<WorkspaceStartupCompletion>> completeStartup,
        Func<CancellationToken, Task<RestoreOutcome>> traceRestore,
        Func<CancellationToken, Task<RestoreOutcome>> replayRestore,
        SerilogLogger logger)
    {
        ArgumentNullException.ThrowIfNull(completeStartup);
        ArgumentNullException.ThrowIfNull(traceRestore);
        ArgumentNullException.ThrowIfNull(replayRestore);
        ArgumentNullException.ThrowIfNull(logger);

        if (ShouldSkipStartupAutoSavers(outcome))
        {
            try
            {
                var completion = await completeStartup().ConfigureAwait(true);
                if (!completion.Complete)
                {
                    // 可预期失败已由协调器收敛为 completion；这里只留诊断日志。
                    logger.Warning(
                        "Workspace startup finished partially: {Message}",
                        completion.Message);
                }
            }
            catch (Exception ex)
            {
                // 逃出来的是意外异常，必须留日志并继续使用当前已恢复的布局。
                logger.Warning(ex, "Workspace startup completion failed");
            }

            return; // 文档存在（Partial 也算）时跳过两条旧 AutoSaver
        }

        try
        {
            await traceRestore(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            logger.Warning(ex, "Auto-restore prompt failed");
        }

        try
        {
            await replayRestore(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            logger.Warning(ex, "Replay auto-restore prompt failed");
        }
    }

    /// <summary>
    /// 真实 <see cref="OnExit"/> 完成信号（测试接缝）。任务在进入 shutdown
    /// 序列前赋值，测试 await 它后才断言收尾顺序——证明真实 OnExit 被走到，
    /// 而不是绕过它的替身。
    /// </summary>
    internal Task? ShutdownCompletionForTest { get; private set; }

    /// <summary>测试接缝：注入带事件日志的 IHost 替身（不启动真实 10s 超时）。</summary>
    internal void SetHostForTest(IHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        Services = host.Services;
    }

    /// <summary>测试接缝：真实调用 <see cref="OnExit"/>（不是替身路径）。</summary>
    internal void InvokeOnExitForTest(ExitEventArgs e) => OnExit(e);

    protected override async void OnExit(ExitEventArgs e)
    {
        ShutdownCompletionForTest = RunShutdownCoreAsync(e);
        await ShutdownCompletionForTest;
    }

    /// <summary>
    /// 现有 OnExit 主体的提取：auto-save → flash 等待 → dispose host → base.OnExit。
    /// 拆成 Task 只是为了让测试能 await 真实完成；生产语义不变。
    /// </summary>
    private async Task RunShutdownCoreAsync(ExitEventArgs e)
    {
        // Graceful shutdown: stop the IHost first so hosted services
        // (SinkWiringService, DbcDecodeBackgroundService) dispose
        // cleanly, then dispose the host to release the service
        // provider. v1.2.12: OnExit is now async void (matching
        // OnStartup) so we can await StopAsync without blocking the
        // WPF STA thread. ConfigureAwait(false) keeps the continuation
        // off the dispatcher. Cap the wait at 10s so a mid-decode
        // 64-byte FD frame or a long ChannelRouter sink teardown has
        // time to finish; the OS reaps the process if shutdown still
        // hangs. OnExit is the only call site where we tolerate
        // exceptions during teardown — the process is exiting anyway.
        // v3.6.2 PATCH: the auto-save pre-flush + host-stop sequence
        // is extracted into <see cref="RunShutdownAsync"/> for unit
        // testability. The dispose in the finally remains here so the
        // caller still owns host lifetime.
        try
        {
            if (_host is not null)
            {
                try
                {
                    await RunShutdownAsync(
                        _host,
                        sp => sp.GetService<TraceSessionAutoSaver>(),
                        sp => sp.GetService<ReplaySessionAutoSaver>(),
                        TimeSpan.FromSeconds(5),
                        TimeSpan.FromSeconds(5),
                        TimeSpan.FromSeconds(10),
                        Log.Logger).ConfigureAwait(false);

                    // MEDIUM-1 (native-handle governance): RunShutdownAsync has now triggered
                    // IHost.StopAsync → IHostApplicationLifetime.ApplicationStopping. If a flash
                    // run is in flight, its linked token cancels it and the run's finally tears
                    // the secondary stack down in the strict Detach→Client→IsoTp→DllKey order
                    // (DllKey.Dispose frees the native OEM-DLL handle). AWAIT that teardown BEFORE
                    // disposing the host — otherwise _host.Dispose() can race the finally and the
                    // OS reclaims the handle ungracefully. null-safe: a no-flash shutdown skips.
                    // Cap at 5s so a genuinely hung UDS call (ECU not responding) can't freeze exit.
                    var flash = _host.Services.GetService<FlashPanelViewModel>();
                    if (flash?.CurrentRunTask is { } flashTask)
                    {
                        await Task.WhenAny(flashTask, Task.Delay(TimeSpan.FromSeconds(5)))
                            .ConfigureAwait(false);
                    }
                }
                finally
                {
                    // Dispose 失败不能阻止 base.OnExit：WPF 的 Exit 事件必须照常触发，
                    // 否则应用可能停在半退出状态。失败只记录，不重抛。
                    var host = _host;
                    _host = null;
                    Services = null!;
                    try
                    {
                        host.Dispose();
                    }
                    catch (Exception ex)
                    {
                        Log.Logger.Error(ex, "IHost.Dispose threw during OnExit");
                    }
                }
            }
        }
        finally
        {
            // base.OnExit raises the Exit event and asserts dispatcher affinity. The
            // shutdown awaits above use ConfigureAwait(false), so the continuation can
            // be on the threadpool — marshal the base call back to the UI dispatcher.
            // 放在 finally：无论停 host / dispose 是否失败，Exit 事件都必须触发。
            if (Dispatcher.CheckAccess())
                InvokeBaseOnExit(e);
            else
                await Dispatcher.InvokeAsync(() => InvokeBaseOnExit(e));
        }
    }

    private void InvokeBaseOnExit(ExitEventArgs e) => base.OnExit(e);

    /// <summary>
    /// v3.6.2 PATCH: extracted shutdown sequence so the auto-save /
    /// host-stop ordering can be unit-tested without spinning up the
    /// full WPF host. <paramref name="autoSaverResolver"/> is
    /// injectable so tests can return a stub <see cref="TraceSessionAutoSaver"/>
    /// without a real <see cref="IServiceProvider"/>. <paramref name="logger"/>
    /// is explicit so the static <see cref="Log.Logger"/> lookup is
    /// never invoked from the test path. Both timeouts are explicit so
    /// the test can pass zero / near-zero durations.
    /// <para>
    /// <b>v3.7.0 MINOR Chunk 3:</b> signature extended with
    /// <paramref name="replayAutoSaverResolver"/> and
    /// <paramref name="replayAutoSaveTimeout"/>. The Trace auto-save
    /// runs first, then the Replay auto-save, then the host stops. The
    /// <see cref="AutoSavePrefs"/> file is shared (one opt-out flag for
    /// both tabs).
    /// </para>
    /// <para>
    /// <b>Ordering contract:</b> both auto-savers run to completion (or
    /// time out) BEFORE <see cref="IHost.StopAsync"/> is called. The
    /// auto-savers resolve their VMs through their own DI providers; if
    /// <c>StopAsync</c> ran first the service provider would be
    /// disposed and the resolvers would return null, silently
    /// skipping the saves.
    /// </para>
    /// <para>
    /// <b>Exception contract:</b> exceptions during auto-save are
    /// caught and logged at Warning (auto-save must never crash
    /// shutdown); exceptions during <c>StopAsync</c> are caught and
    /// logged at Error (host teardown failures are tolerated on the
    /// exit path). The method does NOT dispose the host — that is the
    /// caller's responsibility.
    /// </para>
    /// </summary>
    internal static async Task RunShutdownAsync(
        IHost host,
        Func<IServiceProvider, TraceSessionAutoSaver?> autoSaverResolver,
        Func<IServiceProvider, ReplaySessionAutoSaver?> replayAutoSaverResolver,
        TimeSpan autoSaveTimeout,
        TimeSpan replayAutoSaveTimeout,
        TimeSpan hostStopTimeout,
        SerilogLogger logger)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(autoSaverResolver);
        ArgumentNullException.ThrowIfNull(replayAutoSaverResolver);
        ArgumentNullException.ThrowIfNull(logger);

        // Pre-flush: best-effort auto-save BEFORE host teardown so we
        // never lose the user's current session. Cap so we don't blow
        // the shutdown budget if the disk is slow.
        // v3.7.0 Chunk 3: Trace first, then Replay.
        try
        {
            var autoSaver = autoSaverResolver(host.Services);
            if (autoSaver is not null)
            {
                using var cts = new CancellationTokenSource(autoSaveTimeout);
                await autoSaver.TrySaveAutoSnapshotAsync(cts.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.Warning(ex, "Trace auto-save failed during OnExit");
        }

        try
        {
            var replaySaver = replayAutoSaverResolver(host.Services);
            if (replaySaver is not null)
            {
                using var cts = new CancellationTokenSource(replayAutoSaveTimeout);
                await replaySaver.TrySaveAutoSnapshotAsync(cts.Token)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            logger.Warning(ex, "Replay auto-save failed during OnExit");
        }

        // Host stop: graceful teardown of hosted services. We call
        // the IHostedService StopAsync(CancellationToken) overload
        // directly (instead of the IHost.StopAsync(TimeSpan) DIM)
        // so unit tests can substitute IHost without worrying about
        // default-interface-method dispatch. The CancellationToken
        // cancellation is enforced by a linked CTS — the same
        // shape the DIM uses internally — so behavior is preserved.
        using var stopCts = new CancellationTokenSource(hostStopTimeout);
        try
        {
            await host.StopAsync(stopCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.Error(ex, "IHost.StopAsync threw during OnExit");
        }
    }

    /// <summary>
    /// Wire up the static global exception handlers (AppDomain +
    /// TaskScheduler). The dispatcher handler is registered in
    /// <see cref="OnStartup"/> because it is an instance event.
    /// Public for test seam — production callers should let
    /// <see cref="OnStartup"/> invoke it. Idempotent (uses a static
    /// guard) so a unit test can re-invoke without doubling the
    /// subscription.
    /// </summary>
    internal static void InstallStaticGlobalExceptionHandlers()
    {
        if (_handlersInstalled) return;
        _handlersInstalled = true;
        AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }
    private static bool _handlersInstalled;

    private static void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception;
        Log.Logger.Error(ex,
            "AppDomain.CurrentDomain.UnhandledException (terminating={Terminating})",
            e.IsTerminating);
    }

    private static void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log.Logger.Error(e.Exception,
            "DispatcherUnhandledException on thread {Thread}",
            System.Threading.Thread.CurrentThread.Name ?? "<unnamed>");
        // Do not mark Handled: the dispatcher loop is already in an
        // undefined state. Let WPF terminate the process — the log
        // gives us the diagnostic info the user previously had no
        // way to obtain.
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        Log.Logger.Error(e.Exception, "UnobservedTaskException");
        // Mark observed so the process does not crash; the log line
        // is the diagnostic surface.
        e.SetObserved();
    }
}
