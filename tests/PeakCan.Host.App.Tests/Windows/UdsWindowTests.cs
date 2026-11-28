using System.Reflection;
using System.Windows;
using FluentAssertions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.MultiFrame;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.Rows;
using PeakCan.Host.App.Windows;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Services;
using PeakCan.Host.Core.Uds;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.IsoTp;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.Core;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.Host.Core.HIL;

namespace PeakCan.Host.App.Tests.Windows;

/// <summary>
/// v3.11.3 PATCH: pins the ShowUdsCommand contract — the UDS surface
/// opens as a separate cached <see cref="UdsWindow"/> (not the in-place
/// <c>UdsView</c> UserControl used by v1.1.0 – v3.11.2). Mirrors the
/// ShowTraceViewer STA test pattern in <c>AppShellViewModelTests</c>.
/// STA-bound (Window ctor requires STA) — joined to
/// <see cref="WpfAppTestCollection"/> so it doesn't race on the WPF
/// Application singleton.
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public class UdsWindowTests
{
    /// <summary>
    /// Hand-rolled <see cref="DbcService"/> stub. The shell only navigates
    /// into the UDS window; it never loads a DBC. Stub keeps the test
    /// hermetic (no real DBC file required).
    /// </summary>
    private sealed class FakeDbcService : DbcService
    {
        public FakeDbcService() : base(NullLogger<DbcService>.Instance) { }
        public override System.Threading.Tasks.Task LoadAsync(string path, System.Threading.CancellationToken ct = default)
            => System.Threading.Tasks.Task.CompletedTask;
    }

    /// <summary>
    /// Build a real <see cref="AppShellViewModel"/> with the same
    /// dependency surface the production DI uses. Mirrors
    /// <c>AppShellViewModelTests.NewVm</c> but is kept private here so
    /// the test file is self-contained (no internal visibility on the
    /// existing helper).
    /// </summary>
    private static AppShellViewModel NewVm()
    {
        var isoTp = new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { });
        var udsClient = new UdsClient(isoTp);
        var recentTemp = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"recent-uds-{System.Guid.NewGuid():N}.json");
        return new AppShellViewModel(
            new ChannelRouter(),
            NullLogger<AppShellViewModel>.Instance,
            new TraceViewModel(),
            new SendService(NullLogger<SendService>.Instance),
            new FakeChannelProbe(),
            new FakeChannelFactory(),
            new DbcViewModel(new FakeDbcService(),
                             new SignalViewModel(),
                             NullLogger<DbcViewModel>.Instance),
            new SendViewModel(new SendService(NullLogger<SendService>.Instance), NullLogger<SendViewModel>.Instance, new SendViewModelTests.FakeCyclicSendService(), null),
            new SignalViewModel(),
            new StatsViewModel(),
            new ScriptViewModel(NullLogger<ScriptViewModel>.Instance,
                                new ScriptEngine(NullLogger<ScriptEngine>.Instance, null, null, null)),
            new UdsViewModel(
                new SessionPanelViewModel(udsClient, NullLogger<SessionPanelViewModel>.Instance),
                new DidPanelViewModel(udsClient, new DidDatabase(NullLogger<DidDatabase>.Instance)),
                new RoutinePanelViewModel(udsClient, new RoutineDatabase(NullLogger<RoutineDatabase>.Instance)),
                new DtcPanelViewModel(udsClient)),
            // v3.50.1 PATCH-A: RecordViewModel arg restored.
            new RecordViewModel(new RecordService(NullLogger<RecordService>.Instance), NullLogger<RecordViewModel>.Instance),
            new ReplayViewModel(
                NSubstitute.Substitute.For<IReplayService>(),
                NSubstitute.Substitute.For<IFileDialogService>(),
                NSubstitute.Substitute.For<IAscContentHasher>(),
                NSubstitute.Substitute.For<IAscLocator>(),
                new TraceSessionLibrary(System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"uds-tmtrace-{System.Guid.NewGuid():N}.tmtrace"), NullLogger<TraceSessionLibrary>.Instance),
                new RecentSessionsService(NullLogger<RecentSessionsService>.Instance, recentTemp)),
            new MultiFrameSendViewModel(new SequenceSendService(new SendService(NullLogger<SendService>.Instance))),
            NSubstitute.Substitute.For<ITraceSessionService>(),
            () => NSubstitute.Substitute.For<TraceViewerViewModel>(),
            new RecentSessionsService(NullLogger<RecentSessionsService>.Instance, recentTemp),
            NSubstitute.Substitute.For<IFileDialogService>(),
            NSubstitute.Substitute.For<PeakCan.Host.App.Services.Trace.IMessageBoxPrompt>(),
            // Phase 4: HilViewModel ctor arg
            new HilViewModel(Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance, Substitute.For<IFileDialogService>(), Substitute.For<IHilAnalysisService>(), Substitute.For<IHilReportService>()),
            new EcuScriptEditorViewModel(Substitute.For<IFileDialogService>(), Substitute.For<IMessageBoxPrompt>(), NullLogger<EcuScriptEditorViewModel>.Instance));
    }

    /// <summary>
    /// Hand-rolled <see cref="PeakCan.Host.Core.IChannelFactory"/> stub. The production
    /// <see cref="AppShellViewModelTests"/> class declares the same shape
    /// as <c>private sealed class</c> — not visible here. Mirrored locally
    /// (duplication is the smaller cost vs the visibility surface change
    /// of promoting it to <c>internal</c> just for this PATCH).
    /// </summary>
    private sealed class FakeChannelFactory : PeakCan.Host.Core.IChannelFactory
    {
        public ICanChannel Create(ChannelId id) => new FakeCanChannel(id);
    }

    private sealed class FakeCanChannel : ICanChannel
    {
        public ChannelId Id { get; }
        public bool IsConnected { get; private set; } = true;
#pragma warning disable CS0067
        public event Action<CanFrame>? FrameReceived;
        // v3.16.9.4 PATCH: ICanChannel gained ReadLoopError event — unused
        // in this test fake, but must exist to satisfy the interface.
#pragma warning disable CS0067
        public event Action<ReadLoopError>? ReadLoopError;
#pragma warning restore CS0067
#pragma warning restore CS0067
        public FakeCanChannel(ChannelId id) { Id = id; }
        public Task<Result<Unit>> ConnectAsync(BaudRate baud, bool fd, CancellationToken ct = default)
            => Task.FromResult(Result<Unit>.Ok(default));
        public async Task DisconnectAsync(CancellationToken ct = default)
        {
            await Task.Yield();
            IsConnected = false;
        }
        public ValueTask<Result<Unit>> WriteAsync(CanFrame frame, CancellationToken ct = default)
            => ValueTask.FromResult(Result<Unit>.Ok(default));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// Hand-rolled <see cref="PeakCan.Host.Core.IChannelProbe"/> stub. Same shape as
    /// the <c>FakeChannelProbe</c> nested in <c>AppShellViewModelTests</c>
    /// (line 82); duplicated locally because the existing one is
    /// <c>private</c>.
    /// </summary>
    private sealed class FakeChannelProbe : PeakCan.Host.Core.IChannelProbe
    {
        public PeakCan.Host.Core.ProbeResult Probe(ushort handle)
            => new(true, $"fake probe ok 0x{handle:X2}");
    }

    /// <summary>
    /// Run <paramref name="body"/> on an STA thread because the tests
    /// construct a WPF <see cref="UdsWindow"/> via <c>ShowUdsCommand</c>.
    /// xunit defaults to MTA, which throws on every <c>FrameworkElement</c>
    /// ctor. Tokenized windows resolve <c>{StaticResource}</c> from a fresh
    /// Application with the production Colors.xaml merged, created on the
    /// STA thread via <see cref="LeakedApplicationReset.RunWithTokenResources(Action)"/>.
    /// </summary>
    private static void RunSta(Action body)
    {
        if (System.Threading.Thread.CurrentThread.GetApartmentState() == System.Threading.ApartmentState.STA)
        {
            LeakedApplicationReset.RunWithTokenResources(body);
            return;
        }
        Exception? caught = null;
        var thread = new System.Threading.Thread(() =>
        {
            try { LeakedApplicationReset.RunWithTokenResources(body); }
            catch (Exception ex) { caught = ex; }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        // The STA body creates a WPF Application whose static singleton
        // survives Shutdown() + thread exit — clean around the thread.
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30));
        LeakedApplicationReset.CleanupLeakedApplication();
        if (thread.IsAlive)
        {
            throw new TimeoutException("STA thread did not complete within 30 s — likely a WPF dispatcher deadlock");
        }
        if (caught is not null) throw caught;
    }

    [Fact]
    public void ShowUdsCommand_Opens_Cached_UdsWindow()
    {
        // v3.11.3 PATCH: ShowUdsCommand opens a UdsWindow (Window) rather
        // than swapping CurrentView to a UdsView (UserControl). Cache reuse
        // mirrors ShowTraceViewer: a second click returns the same instance
        // so window position + SelectedDid + tab selections survive menu
        // round-trips.
        RunSta(() =>
        {
            var vm = NewVm();
            vm.ShowUdsCommand.Execute(null);

            var first = (UdsWindow?)vm.WindowHost.GetCached(WindowKey.Uds);
            first.Should().NotBeNull(
                "first ShowUdsCommand must cache a UdsWindow via WindowHostService");

            vm.ShowUdsCommand.Execute(null);

            var second = (UdsWindow?)vm.WindowHost.GetCached(WindowKey.Uds);
            second.Should().BeSameAs(first,
                "second ShowUdsCommand must reuse the cached UdsWindow — WindowHostService contract");

            // v3.11.3 PATCH: UdsWindow is no longer the in-place CurrentView
            // — it lives in its own Window. CurrentView must remain null
            // (the AppShell does not host a Uds tab any more).
            vm.CurrentView.Should().BeNull(
                "CurrentView is the in-place tab surface; UDS is now a Window, not a tab");
        });
    }

    // ---- window/singleton lifecycle (v3.49.x PATCH plan-uds-window-lifecycle T3) ----
    //
    // The panel VMs are DI singletons (AppHostBuilder.cs:261-288). UdsWindow must
    // NOT Dispose them — a one-shot gate would permanently freeze Flash after the first
    // close. A real close calls StopForWindowClose (window-scoped halt, leaves the
    // singleton reusable). Closed is the real close event; Unloaded only detaches the
    // log (theme changes re-template the visual tree without closing the window).
    // Prefer driving OnWindowClosed when the test means "the window closed"; Unloaded
    // semantics are pinned separately by Unloaded_Does_Not_Stop_TesterPresent.

    [Fact]
    public void Closing_UdsWindow_Leaves_Flash_Panel_Reusable_For_Next_Window_Instance()
    {
        RunSta(() =>
        {
            var vm = NewVm();
            // Baseline: fresh singletons are idle and startable.
            vm.UdsViewModelField().Flash.StartCommand.CanExecute(null).Should().BeTrue(
                "fresh singletons are reusable — establishes the baseline we must preserve");

            vm.ShowUdsCommand.Execute(null);
            var first = (UdsWindow?)vm.WindowHost.GetCached(WindowKey.Uds);
            first.Should().NotBeNull();

            first!.OnWindowClosed();

            // After the close halt the singleton VM's Flash must STILL be startable — the old
            // Dispose() wired into Unloaded set a one-shot _disposed flag that made this
            // CanExecute permanently false. StopForWindowClose removes that gate.
            vm.UdsViewModelField().Flash.StartCommand.CanExecute(null).Should().BeTrue(
                "Closed must call StopForWindowClose (not Dispose) so Flash survives window close/reopen");
            vm.UdsViewModelField().Session.TesterPresentActive.Should().BeFalse(
                "Closed stops the TesterPresent loop and reflects it in the flag");
        });
    }

    // ---- P1 防事故：刷写中关窗拦截的**接线**（判定本体见 UdsCloseGuardTests）----

    /// <summary>
    /// 触发真实的 <see cref="Window.Closing"/> 处理器。WPF 的 Closing 不是 RoutedEvent，
    /// 没法 RaiseEvent；这里直接反射调私有处理器——要钉的正是"接线还在"，
    /// 所以不能只测 ShouldCancelClose。
    /// </summary>
    private static void InvokeClosing(UdsWindow win, System.ComponentModel.CancelEventArgs args)
    {
        // 按签名取：Window 自带 protected OnClosing(CancelEventArgs)，只按名字会
        // 报 AmbiguousMatchException。
        var method = typeof(UdsWindow).GetMethod(
            "OnClosing",
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            types: new[] { typeof(object), typeof(System.ComponentModel.CancelEventArgs) },
            modifiers: null);
        method.Should().NotBeNull("UdsWindow.OnClosing 被删掉/改了签名就等于关窗拦截失效");
        method!.Invoke(win, new object?[] { win, args });
    }

    [Fact]
    public void Closing_During_Flash_Is_Cancelled_When_User_Declines()
    {
        RunSta(() =>
        {
            var vm = NewVm();
            vm.ShowUdsCommand.Execute(null);
            var win = (UdsWindow?)vm.WindowHost.GetCached(WindowKey.Uds);
            win.Should().NotBeNull();

            var prompt = Substitute.For<IMessageBoxPrompt>();
            prompt.Confirm(default!, default!, default).ReturnsForAnyArgs(false);
            win!.Prompt = prompt;
            vm.UdsViewModelField().Flash.IsFlashing = true;

            var args = new System.ComponentModel.CancelEventArgs();
            InvokeClosing(win, args);

            args.Cancel.Should().BeTrue("刷写中用户选「否」，窗口必须关不掉");
            prompt.Received(1).Confirm(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>());
        });
    }

    [Fact]
    public void Closing_During_Flash_Is_Allowed_When_User_Confirms()
    {
        RunSta(() =>
        {
            var vm = NewVm();
            vm.ShowUdsCommand.Execute(null);
            var win = (UdsWindow?)vm.WindowHost.GetCached(WindowKey.Uds);
            var prompt = Substitute.For<IMessageBoxPrompt>();
            prompt.Confirm(default!, default!, default).ReturnsForAnyArgs(true);
            win!.Prompt = prompt;
            vm.UdsViewModelField().Flash.IsFlashing = true;

            var args = new System.ComponentModel.CancelEventArgs();
            InvokeClosing(win, args);

            args.Cancel.Should().BeFalse();
        });
    }

    [Fact]
    public void Closing_When_Idle_Does_Not_Prompt()
    {
        RunSta(() =>
        {
            var vm = NewVm();
            vm.ShowUdsCommand.Execute(null);
            var win = (UdsWindow?)vm.WindowHost.GetCached(WindowKey.Uds);
            var prompt = Substitute.For<IMessageBoxPrompt>();
            win!.Prompt = prompt;

            var args = new System.ComponentModel.CancelEventArgs();
            InvokeClosing(win, args);

            args.Cancel.Should().BeFalse();
            prompt.DidNotReceiveWithAnyArgs().Confirm(default!, default!, default);
        });
    }

    [Fact]
    public void Real_Close_During_Flash_Is_Prevented_When_User_Declines()
    {
        // 走真正的 Window.Close()：这样连构造函数里的 `Closing += OnClosing`
        // 一起盖住——只反射调私有处理器的话，删掉那句订阅测试仍然全绿。
        RunSta(() =>
        {
            var vm = NewVm();
            var shell = new AppShell { DataContext = vm };
            Application.Current!.MainWindow = shell;
            shell.Show();

            vm.ShowUdsCommand.Execute(null);
            var win = (UdsWindow?)vm.WindowHost.GetCached(WindowKey.Uds);
            win.Should().NotBeNull();

            var prompt = Substitute.For<IMessageBoxPrompt>();
            prompt.Confirm(default!, default!, default).ReturnsForAnyArgs(false);
            win!.Prompt = prompt;
            vm.UdsViewModelField().Flash.IsFlashing = true;
            win.Show();

            win.Close();

            win.IsVisible.Should().BeTrue("用户选「否」，真实的关窗必须被取消");

            // 收尾：解除刷写状态再关一次，别把窗口留给后面的测试。
            vm.UdsViewModelField().Flash.IsFlashing = false;
            win.Close();
            shell.Close();
        });
    }

    [Fact]
    public void Closing_During_App_Shutdown_Skips_The_Confirmation()
    {
        // 主窗口正在关 → 本窗口是被级联关掉的：这时点「否」也保不住刷写
        // （App.OnExit 会取消它），所以不该弹一个假选择。
        RunSta(() =>
        {
            var vm = NewVm();
            var shell = new AppShell { DataContext = vm };
            Application.Current!.MainWindow = shell;
            shell.Show();

            vm.ShowUdsCommand.Execute(null);
            var win = (UdsWindow?)vm.WindowHost.GetCached(WindowKey.Uds);
            var prompt = Substitute.For<IMessageBoxPrompt>();
            prompt.Confirm(default!, default!, default).ReturnsForAnyArgs(false);
            win!.Prompt = prompt;
            vm.UdsViewModelField().Flash.IsFlashing = true;

            shell.IsClosing = true;
            var args = new System.ComponentModel.CancelEventArgs();
            InvokeClosing(win, args);

            args.Cancel.Should().BeFalse("退出级联里不该给用户一个救不回刷写的「否」");
            prompt.DidNotReceiveWithAnyArgs().Confirm(default!, default!, default);

            shell.IsClosing = false;
            vm.UdsViewModelField().Flash.IsFlashing = false;
            win.Close();
            shell.Close();
        });
    }

    [Fact]
    public void Unloaded_Does_Not_Stop_TesterPresent()
    {
        // Unloaded 不是关窗语义；它只应解绑日志，不能停 TesterPresent。
        RunSta(() =>
        {
            var vm = NewVm();
            var shell = new AppShell { DataContext = vm };
            Application.Current!.MainWindow = shell;
            shell.Show();

            vm.ShowUdsCommand.Execute(null);
            var win = (UdsWindow?)vm.WindowHost.GetCached(WindowKey.Uds);
            win.Should().NotBeNull();
            win!.Show();

            vm.UdsViewModelField().Session.TesterPresentActive = true;
            win.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));

            vm.UdsViewModelField().Session.TesterPresentActive.Should()
                .BeTrue("Unloaded 不是关窗，不得停止在途工作");

            vm.UdsViewModelField().Session.TesterPresentActive = false;
            win.Close();
            shell.Close();
        });
    }

    [Fact]
    public void Real_Close_Stops_TesterPresent()
    {
        // 走真正的 Window.Close()，覆盖构造函数里的 Closed += 接线。
        RunSta(() =>
        {
            var vm = NewVm();
            var shell = new AppShell { DataContext = vm };
            Application.Current!.MainWindow = shell;
            shell.Show();

            vm.ShowUdsCommand.Execute(null);
            var win = (UdsWindow?)vm.WindowHost.GetCached(WindowKey.Uds);
            win.Should().NotBeNull();
            win!.Show();

            vm.UdsViewModelField().Session.TesterPresentActive = true;
            win.Close();

            vm.UdsViewModelField().Session.TesterPresentActive.Should()
                .BeFalse("真正关窗必须停止 TesterPresent");
            shell.Close();
        });
    }

    [Fact]
    public void Reopen_UdsWindow_Reuse_Keeps_Flash_Startable()
    {
        RunSta(() =>
        {
            var vm = NewVm();
            vm.ShowUdsCommand.Execute(null);
            var first = (UdsWindow?)vm.WindowHost.GetCached(WindowKey.Uds);
            first.Should().NotBeNull();
            first!.OnWindowUnloaded();

            // Mirrors a real close: WindowHostService's Closed handler clears the
            // cache, so the next Show rebuilds (new window, same singleton VM).
            first.Close();

            vm.ShowUdsCommand.Execute(null);
            var second = (UdsWindow?)vm.WindowHost.GetCached(WindowKey.Uds);
            second.Should().NotBeSameAs(first, "a close clears the cache so the next Show rebuilds");
            vm.UdsViewModelField().Flash.StartCommand.CanExecute(null).Should().BeTrue(
                "the reopened window binds the SAME reusable singleton — Flash must be startable");
        });
    }

    // ---- Task 13: 关窗必须取消在途 DTC 读取（spec 3.7）----
    //
    // DtcPanelViewModel 是 sealed，不能 NSubstitute；用 VM 上的 internal 测试钩子
    // 证明 OnWindowClosed 真的调到了 StopForWindowClose。删掉那句接线 → 本用例变红。
    // （关窗后的取消语义由 DtcLifecycleSemanticsTests 覆盖，本用例只钉「接线 + 保留数据」。）

    [Fact]
    public void Window_Closed_Invokes_Dtc_StopForWindowClose_And_Keeps_Data()
    {
        RunSta(() =>
        {
            var vm = NewVm();
            vm.ShowUdsCommand.Execute(null);
            var win = (UdsWindow?)vm.WindowHost.GetCached(WindowKey.Uds);
            win.Should().NotBeNull();

            var dtc = vm.UdsViewModelField().Dtc;
            var stopped = false;
            dtc.OnStopForWindowCloseForTest = () => stopped = true;
            dtc.Dtcs.Add(new DtcRow { Code = 0x123456, Status = 0x01, Description = "kept" });

            win!.OnWindowClosed();

            stopped.Should().BeTrue(
                "UdsWindow.OnWindowClosed 必须调用 Dtc.StopForWindowClose（spec 3.7）");
            dtc.Dtcs.Should().ContainSingle(
                "关窗只取消在途操作，不丢弃已显示数据，供重开查看");
        });
    }
}

// Test-only reflection helper for the v3.49.x PATCH window-lifecycle tests. Kept at
// namespace scope (not inside the test class) so it reads as a small focused utility,
// mirroring the RunSta helper above it. The UDS singleton field is private on
// AppShellViewModel; reflection reads it once per assertion instead of widening the
// production API surface just for the tests.
internal static class UdsWindowTestExtensions
{
    public static UdsViewModel UdsViewModelField(this AppShellViewModel shell)
        => (UdsViewModel)typeof(AppShellViewModel)
            .GetField("_udsViewModel", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(shell)!;
}
