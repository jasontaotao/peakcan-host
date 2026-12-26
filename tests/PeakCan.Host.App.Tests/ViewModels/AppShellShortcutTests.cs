using System.Collections.ObjectModel;
using System.IO;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.ViewModels;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Modules;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Services;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// P1 全局快捷键的**作用域**契约：页面动作只在目标页面激活时生效。
/// <para>
/// 这里只验证"命令层"的行为——按键到命令的映射是 XAML 声明，
/// 由 <see cref="Views.AppShellShortcutLayoutTests"/> 用结构断言覆盖。
/// 两层分开测的理由：键位表改错和门控写错是两类事故，混在一起失败信息会互相掩盖。
/// </para>
/// <para>
/// 与 <see cref="TraceFilterBuilderTests"/> 一样走 MTA 直驱，不构造 WPF 控件。
/// 加入 <see cref="WpfAppTestCollection"/> 是因为本类与 AppShellViewModelTests
/// 共用同一套构造路径，避免与那批 STA 用例并发抢 WPF 单例。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public class AppShellShortcutTests
{
    private static CanFrame Frame(uint id)
        => new(new CanId(id, FrameFormat.Standard),
               new byte[] { 0x01 },
               FrameFlags.None,
               ChannelId.None,
               Timestamp.FromMicroseconds(1_000_000UL));

    /// <summary>
    /// 2c §9.1#22：活动实例为 trace#2 时，Ctrl+P/L/E 必须作用在 trace#2 上。
    /// </summary>
    [Fact]
    public void Shortcuts_Target_The_Active_Trace_Instance()
    {
        var primary = new TraceViewModel();
        var second = new TraceViewModel();
        primary.AppendBatchCore(new[] { Frame(0x100) });
        second.AppendBatchCore(new[] { Frame(0x200), Frame(0x300) });
        var vm = AppShellViewModelTests.NewVm(traceVm: primary);

        vm.SetActiveTraceInstance("trace#2", second);
        vm.SelectedMainTabIndex = 1;   // 停在非追踪页也不该切断实例分派
        vm.ClearTraceFramesCommand.CanExecute(null).Should().BeTrue();
        vm.ClearTraceFramesCommand.Execute(null);

        second.Entries.Should().BeEmpty("快捷键作用于活动实例 trace#2");
        primary.Entries.Should().HaveCount(1, "非活动实例不得被清空");

        vm.ToggleTracePauseCommand.Execute(null);
        second.IsPaused.Should().BeTrue();
        primary.IsPaused.Should().BeFalse();
    }

    /// <summary>
    /// 壳上报「没有活动的 Trace 视图」后，快捷键必须完全失效——**不得**回退到主实例。
    /// 回退会让用户在 Signal 页按 Ctrl+L 时静默清掉后台 Trace 的缓冲。
    /// </summary>
    [Fact]
    public void Reported_Null_Disables_Trace_Shortcuts_Even_On_The_Trace_Tab()
    {
        var primary = new TraceViewModel();
        primary.AppendBatchCore(new[] { Frame(0x100) });
        var vm = AppShellViewModelTests.NewVm(traceVm: primary);

        vm.SetActiveTraceInstance(null, null);
        vm.SelectedMainTabIndex = 0;   // 停在追踪页也不行——权威是壳的上报

        vm.ClearTraceFramesCommand.CanExecute(null).Should().BeFalse("壳明确说了没有活动实例");
        vm.ClearTraceFramesCommand.Execute(null);
        primary.Entries.Should().HaveCount(1, "不得回退到主实例");
    }

    /// <summary>壳还没上报过时（无停靠宿主场景）保持旧的标签索引门控。</summary>
    [Fact]
    public void Before_Any_Report_The_Tab_Gate_Still_Applies()
    {
        var primary = new TraceViewModel();
        primary.AppendBatchCore(new[] { Frame(0x100) });
        var vm = AppShellViewModelTests.NewVm(traceVm: primary);

        vm.SelectedMainTabIndex = 1;
        vm.ClearTraceFramesCommand.CanExecute(null).Should().BeFalse("不在追踪页");

        vm.SelectedMainTabIndex = 0;
        vm.ClearTraceFramesCommand.CanExecute(null).Should().BeTrue();
        vm.ClearTraceFramesCommand.Execute(null);
        primary.Entries.Should().BeEmpty("无壳场景走主实例");
    }

    [Fact]
    public void Clear_Trace_Frames_Is_Gated_To_Trace_Tab()
    {
        var trace = new TraceViewModel();
        trace.AppendBatchCore(new[] { Frame(0x100), Frame(0x200) });
        var vm = AppShellViewModelTests.NewVm(traceVm: trace);

        // 非追踪页：既不响应，也不能被"强行执行"绕过（命令体内还有一道守卫）。
        vm.SelectedMainTabIndex = 1;
        vm.ClearTraceFramesCommand.CanExecute(null).Should().BeFalse();
        vm.ClearTraceFramesCommand.Execute(null);
        trace.Entries.Should().HaveCount(2, "在 DBC 页按快捷键不得清掉追踪缓冲");

        vm.SelectedMainTabIndex = 0;
        vm.ClearTraceFramesCommand.CanExecute(null).Should().BeTrue();
        vm.ClearTraceFramesCommand.Execute(null);
        trace.Entries.Should().BeEmpty();
    }

    [Fact]
    public void Clear_Trace_Frames_Requires_Non_Empty_Buffer()
    {
        var vm = AppShellViewModelTests.NewVm(traceVm: new TraceViewModel());

        vm.SelectedMainTabIndex = 0;
        vm.ClearTraceFramesCommand.CanExecute(null)
            .Should().BeFalse("空表本来就没有可清的内容，按键不应有反应");
    }

    [Fact]
    public void Toggle_Trace_Pause_RoundTrips_And_Is_Gated_To_Trace_Tab()
    {
        var trace = new TraceViewModel();
        var vm = AppShellViewModelTests.NewVm(traceVm: trace);

        vm.SelectedMainTabIndex = 1;
        vm.ToggleTracePauseCommand.CanExecute(null).Should().BeFalse();
        vm.ToggleTracePauseCommand.Execute(null);
        trace.IsPaused.Should().BeFalse();

        vm.SelectedMainTabIndex = 0;
        vm.ToggleTracePauseCommand.CanExecute(null).Should().BeTrue();
        vm.ToggleTracePauseCommand.Execute(null);
        trace.IsPaused.Should().BeTrue();
        vm.ToggleTracePauseCommand.Execute(null);
        trace.IsPaused.Should().BeFalse();
    }

    [Fact]
    public void Export_Trace_Csv_Requires_Frames()
    {
        // 只测 CanExecute：Execute 会弹 SaveFileDialog（模态），测试里绝不能触发。
        var trace = new TraceViewModel();
        var vm = AppShellViewModelTests.NewVm(traceVm: trace);
        vm.SelectedMainTabIndex = 0;

        vm.ExportTraceCsvCommand.CanExecute(null).Should().BeFalse();

        trace.AppendBatchCore(new[] { Frame(0x100) });
        vm.ExportTraceCsvCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void Export_Trace_Csv_Follows_Visible_Rows_Not_The_Buffer()
    {
        // 命令导出的是**可见行**（EntriesView），所以判据也必须看可见行：
        // 过滤把表格清空后再按 Ctrl+E，不该弹出一个没东西可导的保存框。
        var trace = new TraceViewModel();
        trace.AppendBatchCore(new[] { Frame(0x100) });
        var vm = AppShellViewModelTests.NewVm(traceVm: trace);
        vm.SelectedMainTabIndex = 0;

        trace.IdListText = "0x7FF";   // 缓冲区仍有 1 帧，但被过滤掉
        trace.Entries.Should().HaveCount(1);
        trace.EntriesView.Count.Should().Be(0);

        vm.ExportTraceCsvCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void Replay_Shortcuts_Are_Gated_To_Replay_Tab()
    {
        var vm = AppShellViewModelTests.NewVm();
        var router = InstallReplayRouter(vm);

        vm.SelectedMainTabIndex = 0;
        router.Resolve("replay.prev", vm.CurrentCommandContext).CanExecute.Should().BeFalse();
        router.Resolve("replay.next", vm.CurrentCommandContext).CanExecute.Should().BeFalse();
        router.Resolve("replay.bookmark", vm.CurrentCommandContext).CanExecute.Should().BeFalse();

        // 回放页激活但没加载文件时同样不生效（委托给 ReplayViewModel 自己的 CanExecute）。
        vm.SelectedMainTabIndex = 2;
        router.Resolve("replay.prev", vm.CurrentCommandContext).CanExecute.Should().BeFalse();
        router.Resolve("replay.next", vm.CurrentCommandContext).CanExecute.Should().BeFalse();
    }

    private static ShellCommandRouter InstallReplayRouter(AppShellViewModel vm)
    {
        var domains = AppShellViewModelTests.DomainsOf(vm);
        using var services = new ServiceCollection()
            .AddSingleton(domains.Replay)
            .AddSingleton(domains.Script)
            .BuildServiceProvider();
        IFeatureModule[] modules = [new ReplayFeatureModule(), new ScriptFeatureModule()];
        var context = new FeatureModuleBindingContext
        {
            Services = services,
            LegacyShell = vm,
            Presenter = Substitute.For<IViewPresenter>(),
        };
        var commands = modules.SelectMany(module => module.Bind(context).Commands).ToList();
        var router = new ShellCommandRouter(commands);
        vm.SetCommandRouter(router);
        return router;
    }

    [Fact]
    public void ReplayThenLogAnalysis_CtrlB_DoesNotActOnBackgroundReplay()
    {
        var vm = AppShellViewModelTests.NewVm();
        var router = InstallReplayRouter(vm);
        vm.SelectedMainTabIndex = AppShellViewModel.ReplayTabIndex;
        AppShellViewModelTests.DomainsOf(vm).Replay.IsLoaded = true;
        vm.SetActivePageView("uds.logAnalysis", "日志分析");

        router.Resolve("replay.bookmark", vm.CurrentCommandContext).CanExecute.Should().BeFalse(
            "焦点在日志分析时不得操作后台回放书签");
    }

    [Fact]
    public void Recording_Panel_Shortcut_Requests_A_Toggle_From_The_Shell()
    {
        var vm = AppShellViewModelTests.NewVm();
        var requests = 0;
        vm.ToggleRecordingPanelRequested += () => requests++;
        vm.IsRecordingPanelOpen.Should().BeFalse("镜像默认关闭");

        // 6b：命令只发意图，由壳读控制器状态执行；VM 测试没有壳，
        // 属性不得被命令自己翻转（否则会与控制器形成第二份可见性真值）。
        vm.ToggleRecordingPanelCommand.Execute(null);
        requests.Should().Be(1);
        vm.IsRecordingPanelOpen.Should().BeFalse("命令不得直接改镜像");

        vm.SyncRecordingPanelOpen(true);
        vm.IsRecordingPanelOpen.Should().BeTrue("镜像只由壳回写");
    }

    [Fact]
    public void Recording_Mirror_Always_Notifies_So_A_Failed_Toggle_Resets_The_Control()
    {
        var vm = AppShellViewModelTests.NewVm();
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        // 镜像值本来就是 false；切换失败时壳仍回写 false。OneWay 绑定
        // 只在通知到达时才会把 ToggleButton/MenuItem 的本地翻转拉回真值。
        vm.SyncRecordingPanelOpen(false, forceNotify: true);

        changed.Should().Contain(nameof(AppShellViewModel.IsRecordingPanelOpen),
            "值相同也必须通知，否则失败的切换会让控件停留在错误的勾选态");
    }

    [Fact]
    public void Tab_Index_Constants_Match_The_Actual_Main_Tabs_Order()
    {
        // 常量与 ctor 里 MainTabs 的构造顺序必须同步：只读 Header，不碰 TabSpec.View，
        // 因此不需要 STA。这条兜住"在 DBC 与回放之间插一个 tab"导致的
        // "菜单写 Ctrl+1 是追踪、按键切到别的页"。
        var vm = AppShellViewModelTests.NewVm();

        vm.MainTabs[AppShellViewModel.TraceTabIndex].Header.Should().Be("追踪");
        vm.MainTabs[AppShellViewModel.DbcTabIndex].Header.Should().Be("DBC");
        vm.MainTabs[AppShellViewModel.ReplayTabIndex].Header.Should().Be("回放");
        vm.MainTabs[AppShellViewModel.ScriptTabIndex].Header.Should().Be("脚本");
        // XCP 是可选追加项：未注入时索引 4 不存在，这本身也是 ShowXcp 的门控前提。
        vm.MainTabs.Count.Should().Be(AppShellViewModel.XcpTabIndex);
    }

    [Fact]
    public void ShowScript_Navigates_To_Script_Tab_And_ShowXcp_Is_Unavailable_Without_Xcp()
    {
        var vm = AppShellViewModelTests.NewVm();

        vm.ShowScriptCommand.Execute(null);
        vm.SelectedMainTabIndex.Should().Be(3, "脚本 tab 一直是第 4 项，此前没有任何菜单/快捷键入口");

        vm.ShowXcpCommand.CanExecute(null).Should().BeFalse("NewVm 不注入 XcpViewModel，MainTabs 只有 4 项");
        vm.ShowXcpCommand.Execute(null);
        vm.SelectedMainTabIndex.Should().Be(3);
    }

    [Fact]
    public void ShowScript_Activates_Even_When_The_Index_Already_Points_At_Script()
    {
        var vm = AppShellViewModelTests.NewVm();
        vm.SelectedMainTabIndex = AppShellViewModel.ScriptTabIndex;
        string? activated = null;
        vm.ViewActivatedForTest += id => activated = id;

        // 索引同值不会发 PropertyChanged；第 7 批要求显式发视图意图。
        vm.ShowScriptCommand.Execute(null);

        activated.Should().Be("script",
            "脚本是 Floating 视图，不能只靠索引变化触发激活");
    }

    [Fact]
    public void Script_Hotkeys_Do_Not_Act_On_The_Background_Script_When_Another_Page_Is_Active()
    {
        var (vm, scriptDialog, _) = NewVmWithScriptDialog();
        vm.SelectedMainTabIndex = AppShellViewModel.ScriptTabIndex;
        vm.SetActivePageView("hil");

        vm.SaveScriptAsCommand.Execute(null);

        scriptDialog.DidNotReceiveWithAnyArgs()
            .ShowSaveDialog(default!, default, default);
        vm.StatusMessage.Should().Contain("脚本页",
            "活动页不是脚本时不得操作后台脚本，且必须给出提示");
    }

    // ---- Ctrl+S 分流 / Ctrl+Shift+S ----
    //
    // 脚本 VM 用**独立的**对话框替身：AppShell 自己也有一份 IFileDialogService（保存会话），
    // 共用替身就分不清是"脚本保存"还是"会话保存"发起的调用。

    private static (AppShellViewModel Shell, ScriptViewModel Script,
                    IFileDialogService ScriptDialog, IFileDialogService ShellDialog)
        NewVmWithScript()
    {
        var scriptDialog = Substitute.For<IFileDialogService>();
        var shellDialog = Substitute.For<IFileDialogService>();
        var script = new ScriptViewModel(
            NullLogger<ScriptViewModel>.Instance,
            new ScriptEngine(NullLogger<ScriptEngine>.Instance, null, null, null),
            scriptDialog);
        return (AppShellViewModelTests.NewVm(scriptVm: script, shellDialogs: shellDialog),
                script,
                scriptDialog,
                shellDialog);
    }

    private static (AppShellViewModel Shell, IFileDialogService ScriptDialog, IFileDialogService ShellDialog)
        NewVmWithScriptDialog()
    {
        var (shell, _, scriptDialog, shellDialog) = NewVmWithScript();
        return (shell, scriptDialog, shellDialog);
    }

    [Fact]
    public void CtrlS_Saves_The_Script_When_The_Script_Tab_Is_Active()
    {
        var (vm, scriptDialog, shellDialog) = NewVmWithScriptDialog();
        vm.SelectedMainTabIndex = AppShellViewModel.ScriptTabIndex;

        vm.SaveCurrentCommand.Execute(null);

        // 没有绑定路径 → 脚本保存先问文件名（同步调用，Execute 返回前已经发生）。
        scriptDialog.Received(1)
            .ShowSaveDialog(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>());
        shellDialog.DidNotReceiveWithAnyArgs()
            .ShowSaveDialog(default!, default, default);
    }

    [Fact]
    public async Task CtrlS_OnTraceObservationPage_PromptsWorkspaceAndSavesWorkspace()
    {
        var shellDialog = Substitute.For<IFileDialogService>();
        var prompt = Substitute.For<PeakCan.Host.App.Services.Trace.IMessageBoxPrompt>();
        prompt.ShowInformationAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<System.Windows.Window?>())
            .Returns(System.Windows.MessageBoxResult.OK);
        var (_, script, scriptDialog, _) = NewVmWithScript();
        var vm2 = AppShellViewModelTests.NewVm(scriptVm: script,
            shellDialogs: shellDialog, prompt: prompt);
        vm2.SelectedMainTabIndex = AppShellViewModel.TraceTabIndex;

        await vm2.SaveCurrentCommand.ExecuteAsync(null);

        scriptDialog.DidNotReceiveWithAnyArgs()
            .ShowSaveDialog(default!, default, default);
        await prompt.Received(1).ShowInformationAsync(
            "保存工作区",
            Arg.Is<string>(msg => msg.Contains("没有可保存的文档")),
            Arg.Any<System.Windows.Window?>());
        shellDialog.Received(1).ShowSaveDialog(
            Arg.Is<string>(f => f.Contains("pcworkspace")),
            Arg.Any<string?>(),
            Arg.Any<string?>());
    }

    [Fact]
    public void CtrlS_OnFocusedTraceViewerWithoutOpenView_ReportsReason()
    {
        var (vm, scriptDialog, shellDialog) = NewVmWithScriptDialog();
        vm.SetActivePageView("traceviewer", "追踪查看器", "traceviewer");

        vm.SaveCurrentCommand.Execute(null);

        scriptDialog.DidNotReceiveWithAnyArgs()
            .ShowSaveDialog(default!, default, default);
        shellDialog.DidNotReceiveWithAnyArgs()
            .ShowSaveDialog(default!, default, default);
        vm.StatusMessage.Should().Contain("追踪查看器");
    }

    [Fact]
    public void SaveMenuHeader_ShowsActualTarget()
    {
        var (vm, _, _, _) = NewVmWithScript();
        vm.SelectedMainTabIndex = AppShellViewModel.TraceTabIndex;
        vm.SetWorkspacePath("/tmp/bench.pcworkspace.json");

        vm.SaveMenuHeader.Should().Contain("bench.pcworkspace.json");

        vm.SetActivePageView("replay", "回放", "replay");
        vm.SaveMenuHeader.Should().Contain("回放");
    }

    [Fact]
    public async Task SaveMenuHeader_Refreshes_When_Focused_Document_Path_Changes()
    {
        var (vm, script, scriptDialog, _) = NewVmWithScript();
        var scriptPath = Path.Combine(Path.GetTempPath(), $"save-menu-{Guid.NewGuid():N}.js");
        try
        {
            scriptDialog.ShowSaveDialog(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(scriptPath);
            vm.SelectedMainTabIndex = AppShellViewModel.ScriptTabIndex;
            await script.SaveAsCommand.ExecuteAsync(null);
            script.CurrentFilePath.Should().Be(scriptPath);

            vm.SaveMenuHeader.Should().Contain(
                Path.GetFileName(scriptPath), "脚本绑定路径后菜单应立即显示实际文件名");

            vm.SetActivePageView("replay", "回放", "replay");
            AppShellViewModelTests.DomainsOf(vm).Replay.LoadedFilePath = Path.Combine(Path.GetTempPath(), "replay-run.asc");
            vm.SaveMenuHeader.Should().Contain(
                "replay-run.asc", "回放加载文件后菜单应立即显示实际文件名");
        }
        finally
        {
            if (File.Exists(scriptPath)) File.Delete(scriptPath);
        }
    }

    [Fact]
    public void ActiveSourceText_Refreshes_When_Active_Replay_Or_Uds_Document_Changes()
    {
        var logAnalysis = NewLogAnalysisForTests();
        var udsVm = AppShellViewModelTests.NewUdsVmForTests(logAnalysis);
        var vm = AppShellViewModelTests.NewVm(udsVm: udsVm);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.SetActiveViewInstance("replay", PeakCan.Host.App.Workspace.Context.ViewDataSource.Replay, "回放", null);
        AppShellViewModelTests.DomainsOf(vm).Replay.LoadedFilePath = Path.Combine(Path.GetTempPath(), "first-run.asc");
        vm.ActiveSourceText.Should().Contain("first-run.asc");
        raised.Should().Contain(nameof(AppShellViewModel.ActiveSourceText));

        vm.SetActiveViewInstance(
            "uds.logAnalysis",
            PeakCan.Host.App.Workspace.Context.ViewDataSource.OfflineReadOnly,
            "日志分析",
            null);
        logAnalysis.FilePath = Path.Combine(Path.GetTempPath(), "run-18.asc");
        logAnalysis.ChannelText = "2";
        vm.ActiveSourceText.Should().Contain("run-18.asc").And.Contain("2");
        vm.ActiveSourceText.Should().Contain("离线只读");
    }

    private static PeakCan.Host.App.ViewModels.Uds.UdsLogAnalysisViewModel NewLogAnalysisForTests()
        => new(
            Substitute.For<IUdsOfflineTraceLoader>(),
            new PeakCan.Host.Core.Analysis.Uds.UdsOfflineAnalyzer(),
            AppShellViewModelTests.NewAiConversationVm(),
            Substitute.For<IFileDialogService>(),
            Substitute.For<IUdsExportPrompt>(),
            new PeakCan.Host.Core.Uds.Database.DidDatabase(userJsonPath: null),
            new PeakCan.Host.Core.Uds.Database.RoutineDatabase(userJsonPath: null),
            new PeakCan.Host.App.ViewModels.Uds.OdxImportViewModel(
                Substitute.For<IOdxImportService>()));

    [Fact]
    public void CtrlShiftS_Outside_The_Script_Tab_Only_Explains_Itself()
    {
        var (vm, scriptDialog, _) = NewVmWithScriptDialog();
        vm.SelectedMainTabIndex = AppShellViewModel.TraceTabIndex;

        vm.SaveScriptAsCommand.Execute(null);

        scriptDialog.DidNotReceiveWithAnyArgs()
            .ShowSaveDialog(default!, default, default);
        vm.StatusMessage.Should().Contain("脚本页", "键按了不能全无反应，否则用户以为程序卡了");
    }

    [Fact]
    public void CtrlShiftS_On_The_Script_Tab_Asks_For_A_Target()
    {
        var (vm, scriptDialog, _) = NewVmWithScriptDialog();
        vm.SelectedMainTabIndex = AppShellViewModel.ScriptTabIndex;

        vm.SaveScriptAsCommand.Execute(null);

        scriptDialog.Received(1)
            .ShowSaveDialog(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>());
    }

    // ---- Ctrl+N 新建脚本 ----

    [Fact]
    public void CtrlN_On_The_Script_Tab_Clears_The_Script()
    {
        var (vm, script, _, _) = NewVmWithScript();
        vm.SelectedMainTabIndex = AppShellViewModel.ScriptTabIndex;
        script.ScriptText = "log('old');";

        vm.NewScriptCommand.Execute(null);

        script.ScriptText.Should().BeEmpty();
    }

    [Fact]
    public void CtrlN_Outside_The_Script_Tab_Only_Explains_Itself()
    {
        // 键被窗口级 KeyBinding 吞了，什么都不做等于"按了没反应"。
        var (vm, script, _, _) = NewVmWithScript();
        vm.SelectedMainTabIndex = AppShellViewModel.TraceTabIndex;
        script.ScriptText = "log('old');";

        vm.NewScriptCommand.Execute(null);

        script.ScriptText.Should().Be("log('old');");
        vm.StatusMessage.Should().Contain("脚本页");
    }

    // ---- 迁移前行为特征：Ctrl+S 分派矩阵 ----

    [Fact]
    public void CtrlS_OnScriptFocus_SavesScript()
    {
        var (vm, scriptDialog, shellDialog) = NewVmWithScriptDialog();
        vm.SetActivePageView("script", "脚本", "script");

        vm.SaveCurrentCommand.Execute(null);

        scriptDialog.Received(1)
            .ShowSaveDialog(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>());
        shellDialog.DidNotReceiveWithAnyArgs()
            .ShowSaveDialog(default!, default, default);
    }

    [Fact]
    public async Task CtrlS_OnReplayFocus_SavesReplaySession()
    {
        var replayDialog = Substitute.For<IFileDialogService>();
        var replayVm = new ReplayViewModel(
            Substitute.For<IReplayService>(),
            replayDialog,
            Substitute.For<IAscContentHasher>(),
            Substitute.For<IAscLocator>(),
            new TraceSessionLibrary(
                Path.Combine(Path.GetTempPath(), $"tmtrace-{Guid.NewGuid():N}.tmtrace"),
                NullLogger<TraceSessionLibrary>.Instance),
            new RecentSessionsService(
                NullLogger<RecentSessionsService>.Instance,
                Path.Combine(Path.GetTempPath(), $"recent-{Guid.NewGuid():N}.json")));
        var shellDialog = Substitute.For<IFileDialogService>();
        var vm = AppShellViewModelTests.NewVm(replayVm: replayVm, shellDialogs: shellDialog);
        vm.SetActivePageView("replay", "回放", "replay");

        await vm.SaveCurrentCommand.ExecuteAsync(null);

        replayDialog.Received(1)
            .ShowSaveDialog(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>());
        shellDialog.DidNotReceiveWithAnyArgs()
            .ShowSaveDialog(default!, default, default);
    }

    [Fact]
    public async Task CtrlS_OnTraceViewerFocus_SavesTraceSession()
    {
        var shellDialog = Substitute.For<IFileDialogService>();
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var vm = AppShellViewModelTests.NewVm(
            shellDialogs: shellDialog,
            traceViewerFactory: () => new TraceViewerViewModel(
                session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance,
                new TraceSessionLibrary(
                    Path.Combine(Path.GetTempPath(), $"tmtrace-{Guid.NewGuid():N}.tmtrace"),
                    NullLogger<TraceSessionLibrary>.Instance)));
        vm.CreateTraceViewerViewModel();
        vm.UpdateTraceViewerState(ViewInstanceState.Visible);
        vm.SetActivePageView("traceviewer", "追踪查看器", "traceviewer");

        await vm.SaveCurrentCommand.ExecuteAsync(null);

        shellDialog.Received(1)
            .ShowSaveDialog(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>());
    }

    [Fact]
    public async Task CtrlS_OnObservationPage_SavesWorkspace()
    {
        var shellDialog = Substitute.For<IFileDialogService>();
        var prompt = Substitute.For<PeakCan.Host.App.Services.Trace.IMessageBoxPrompt>();
        prompt.ShowInformationAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<System.Windows.Window?>())
            .Returns(System.Windows.MessageBoxResult.OK);
        var vm = AppShellViewModelTests.NewVm(shellDialogs: shellDialog, prompt: prompt);
        vm.SetActivePageView("trace", "追踪", "trace");

        await vm.SaveCurrentCommand.ExecuteAsync(null);

        await prompt.Received(1).ShowInformationAsync(
            "保存工作区",
            Arg.Is<string>(msg => msg.Contains("没有可保存的文档")),
            Arg.Any<System.Windows.Window?>());
        shellDialog.Received(1).ShowSaveDialog(
            Arg.Is<string>(filter => filter.Contains("pcworkspace")),
            Arg.Any<string?>(),
            Arg.Any<string?>());
    }

    [Fact]
    public void CtrlS_NoFocusedView_ReportsNoSavableTarget()
    {
        var (vm, scriptDialog, shellDialog) = NewVmWithScriptDialog();
        vm.SetActivePageView(null);

        vm.SaveCurrentCommand.Execute(null);

        scriptDialog.DidNotReceiveWithAnyArgs()
            .ShowSaveDialog(default!, default, default);
        shellDialog.DidNotReceiveWithAnyArgs()
            .ShowSaveDialog(default!, default, default);
        vm.StatusMessage.Should().Contain("没有可保存的对象");
    }

    [Fact]
    public async Task CtrlS_DispatchesByFocusedView()
    {
        var (vm, scriptDialog, shellDialog) = NewVmWithScriptDialog();
        var router = InstallReplayRouter(vm);
        vm.SetActivePageView("script", "脚本", "script");

        await vm.SaveCurrentCommand.ExecuteAsync(null);

        scriptDialog.Received(1)
            .ShowSaveDialog(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>());
        shellDialog.DidNotReceiveWithAnyArgs()
            .ShowSaveDialog(default!, default, default);
        vm.SaveMenuHeader.Should().Be(
            router.Resolve("file.save", vm.CurrentCommandContext).Title,
            "菜单标题与命令解析必须共享同一 Resolution");
    }

    [Fact]
    public void ScriptEditorShortcutForwarding_Preserved()
    {
        var html = ScriptEditorHtml.Build("");
        html.Should().MatchRegex("type\\s*:\\s*e\\.shiftKey\\s*\\?\\s*'saveAs'\\s*:\\s*'save'");
    }

    [Fact]
    public void TraceMultiInstance_ExportHitsFocusedInstance()
    {
        var primary = new TraceViewModel();
        var second = new TraceViewModel();
        second.AppendBatchCore(new[] { Frame(0x200) });
        var vm = AppShellViewModelTests.NewVm(traceVm: primary);

        vm.SetActiveTraceInstance("trace#2", second);
        vm.ExportTraceCsvCommand.CanExecute(null).Should().BeTrue();

        vm.SetActiveTraceInstance("trace", primary);
        vm.ExportTraceCsvCommand.CanExecute(null).Should().BeFalse(
            "导出判据必须看聚焦实例；主实例为空时不得被后台有帧实例抬成可用");
    }
}
