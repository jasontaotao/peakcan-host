using System.IO;
using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.Tests.Services.Bench;
using PeakCan.Host.App.ViewModels.Bench;
using Xunit;
// ImplicitUsings 带进 System.ValueType，与 DBC 的 ValueType 同名冲突。
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.ViewModels.Bench;

/// <summary>最终修复轮的 VM 行为：不可发送卡、陈旧分支、通道竞态、反馈初值、
/// 卡片级错误、重置提示、报文级预检、发送一次禁用、解码越界、关窗清武装。</summary>
public sealed class BenchPanelFinalFixTests
{
    private static Signal Sig(
        string name, ushort startBit, byte length,
        double factor = 1, double min = 0, double max = 255)
        => new(name, startBit, length, ByteOrder.LittleEndian, ValueType.Unsigned,
               factor, 0, min, max, "", Array.Empty<string>());

    private static Message Msg(string name, params Signal[] signals)
        => new(0x3A1u, name, 8, "ECU", signals, false, null);

    private static string TempLayoutPath()
        => Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");

    // ---- 2b 武装但不可发送的卡 ----

    [Fact]
    public void BuildPlan_Skips_Armed_Cards_That_Are_Not_Sendable()
    {
        using var h = new BenchPanelHarness(BenchPanelHarness.Doc(
            Msg("BMS_Status", Sig("Good", 0, 8), Sig("Bad", 8, 8, min: 0, max: 0))));
        h.Vm.AddSignals(new[] { (0x3A1u, "Good"), (0x3A1u, "Bad") }, BenchCardRole.Ctrl);

        var bad = h.Vm.Groups[0].Cards.Single(c => c.SignalName == "Bad");
        var good = h.Vm.Groups[0].Cards.Single(c => c.SignalName == "Good");
        bad.IsSendable.Should().BeFalse("前提：[0|0] 信号不可发送");
        // 武装开关保持可操作（UI 侧不得禁用），用户才能把重载后失效的卡关掉。
        bad.IsArmed = true;
        bad.IsArmed.Should().BeTrue("武装开关必须仍可关闭不可发送的卡");
        good.IsArmed = true;

        var plan = h.Vm.BuildPlan();

        plan!.Targets.Should().ContainSingle();
        plan.Targets[0].ArmedValues.Keys.Should().Equal("Good");
    }

    // ---- 2c 初始加载的陈旧 mux 分支 ----

    [Fact]
    public void Initial_Load_Falls_Back_From_Stale_Saved_Mux_Branch()
    {
        var path = TempLayoutPath();
        new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, path).Save(
            BenchPanelLayout.Empty with
            {
                Cards = new[] { new BenchPanelCard(BenchCardRole.Ctrl, "BMS_Mux", "MuxA", 0x3A3u) },
                MuxBranches = new Dictionary<string, ushort> { ["BMS_Mux"] = 2 },
            });

        using var h = new BenchPanelHarness(layoutPath: path);

        var group = h.Vm.Groups.Single();
        group.Branch.Should().Be((ushort)1, "存档分支 2 不在当前选项里，必须回退第一个");
        group.DefinitionChanged.Should().BeTrue("分支被迫回退要进启动确认清单");
    }

    // ---- 2d 运行中改周期 ----

    [Fact]
    public async Task Period_Change_While_Running_ReArms_Without_Second_Start()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();
        var timer = h.Timers.CreatedCyclicTimers.Single();

        h.Vm.PeriodMs = 250;

        h.Timers.CreatedCyclicTimers.Should().ContainSingle("改周期不得起第二块 timer");
        timer.ChangeCount.Should().Be(1);
        timer.Period.Should().Be(TimeSpan.FromMilliseconds(250));
        h.Scheduler.Status.IsRunning.Should().BeTrue();
    }

    // ---- 2e 确认框期间通道变化 ----

    [Fact]
    public async Task Channel_Change_During_Confirmation_Refuses_Start()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Prompt.Gate = new TaskCompletionSource<MessageBoxResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var pending = h.Vm.StartAsync(null);
        h.SendService.ActiveChannel = new StubChannel(new ChannelId(0x52));
        h.Prompt.Gate.SetResult(MessageBoxResult.Yes);

        (await pending).Should().BeFalse();
        h.Vm.StatusText.Should().Contain("通道");
        h.Timers.CreatedCyclicTimers.Should().BeEmpty("旧通道的计划不得起表");
    }

    // ---- 2f 空计划单次发送 ----

    [Fact]
    public async Task SendOnce_With_No_Armed_Cards_Says_No_Sendable_Messages()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        await h.Vm.SendOnceCommand.ExecuteAsync(null);

        h.Vm.StatusText.Should().Contain("没有可发送的报文");
        h.Vm.StatusIsError.Should().BeTrue();
        h.SendService.Sent.Should().BeEmpty();
    }

    // ---- 3a 新卡初值来自最近反馈 ----

    [Fact]
    public void AddSignals_Seeds_Initial_Value_From_Latest_Feedback()
    {
        using var h = new BenchPanelHarness();
        // SOC raw=100 × factor 0.1 → 10.0
        h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });

        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        h.Vm.Groups[0].Cards[0].Value.Should().BeApproximately(10.0, 0.001);
    }

    // ---- 3b 卡片级错误归属 ----

    [Fact]
    public async Task Encode_Error_With_SignalName_Lands_On_The_Owning_Card()
    {
        var encoder = new RecordingEncoder((m, _) =>
            throw new DbcSignalValueOutOfRangeException(m.Name, "SOC", 999, 0, 6553.5));
        using var h = new BenchPanelHarness(encoder: encoder);
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        var soc = h.Vm.Groups[0].Cards.Single(c => c.SignalName == "SOC");
        var fault = h.Vm.Groups[0].Cards.Single(c => c.SignalName == "Fault");
        soc.IsArmed = true;
        fault.IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();

        h.Timers.CreatedCyclicTimers.Single().Fire();
        h.Vm.PollSchedulerStatus();

        soc.Error.Should().Contain("outside");
        fault.Error.Should().BeNull("错误只归到异常点名的信号");
        h.Vm.Groups[0].Error.Should().NotBeNull("组头仍保留整条原因");
    }

    // ---- 3c 损坏布局的重置提示 ----

    [Fact]
    public void Corrupt_Layout_Shows_A_Reset_Status_Line()
    {
        var path = TempLayoutPath();
        File.WriteAllText(path, "{ not json");

        using var h = new BenchPanelHarness(layoutPath: path);

        h.Vm.StatusText.Should().Be("布局文件损坏，已重置");
        h.Vm.StatusDisplay.Should().Contain("布局文件损坏，已重置");
    }

    // ---- 3d 报文级不可发送预检 ----

    [Fact]
    public void Message_With_Unencodable_Signal_And_NonZero_Baseline_Is_Blocked()
    {
        using var h = new BenchPanelHarness(BenchPanelHarness.Doc(
            Msg("BMS_Status", Sig("Good", 0, 8), Sig("Bad", 8, 8, min: 0, max: 0))));
        h.Vm.AddSignals(new[] { (0x3A1u, "Good"), (0x3A1u, "Bad") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards.Single(c => c.SignalName == "Good").IsArmed = true;
        // 基线里 Bad = 5（非 0）
        h.PushBaseline(new byte[] { 0, 5, 0, 0, 0, 0, 0, 0 });

        var plan = h.Vm.BuildPlan();

        plan!.Targets.Should().BeEmpty("整报文不可发送，必须排除出计划，避免每拍重试");
        h.Vm.Groups[0].BlockedReason.Should()
            .Be("报文含未声明范围信号 Bad（基线值 5≠0），本面板无法发送");
    }

    [Fact]
    public void Unencodable_Signal_With_Zero_Baseline_Does_Not_Block_The_Message()
    {
        using var h = new BenchPanelHarness(BenchPanelHarness.Doc(
            Msg("BMS_Status", Sig("Good", 0, 8), Sig("Bad", 8, 8, min: 0, max: 0))));
        h.Vm.AddSignals(new[] { (0x3A1u, "Good"), (0x3A1u, "Bad") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards.Single(c => c.SignalName == "Good").IsArmed = true;
        h.PushBaseline(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0 });

        var plan = h.Vm.BuildPlan();

        plan!.Targets.Should().ContainSingle("基线 0 仍可编码，交给常规路径");
        h.Vm.Groups[0].BlockedReason.Should().BeNull();
    }

    [Fact]
    public async Task Late_NonZero_Baseline_Blocks_The_Message_Without_Per_Tick_Retries()
    {
        using var h = new BenchPanelHarness(BenchPanelHarness.Doc(
            Msg("BMS_Status", Sig("Good", 0, 8), Sig("Bad", 8, 8, min: 0, max: 0))));
        h.Vm.AddSignals(new[] { (0x3A1u, "Good"), (0x3A1u, "Bad") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards.Single(c => c.SignalName == "Good").IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();

        // 启动时没有基线：本拍因缺基线被拒绝（不是阻塞判定），组错误可预期。
        h.Timers.CreatedCyclicTimers.Single().Fire();
        h.SendService.Sent.Should().BeEmpty();
        h.Vm.Groups[0].BlockedReason.Should().BeNull("没有基线时不能预判报文不可发送");

        // 基线晚到且 Bad=5：200ms 轮询必须发现并重建计划。
        h.PushBaseline(new byte[] { 0, 5, 0, 0, 0, 0, 0, 0 });
        h.Vm.PollSchedulerStatus();

        h.Vm.Groups[0].BlockedReason.Should().Contain("未声明范围信号 Bad");
        h.Vm.PlanSnapshot!.Targets.Should().BeEmpty("阻塞组必须从计划快照移除");

        // 清掉旧错误：阻塞后再拍一次不得发送，也不得重新写入组错误。
        h.Scheduler.ClearGroupError("BMS_Status");
        h.Timers.CreatedCyclicTimers.Single().Fire();
        h.SendService.Sent.Should().BeEmpty();
        h.Vm.PollSchedulerStatus();
        h.Vm.Groups[0].Error.Should().BeNull("阻塞后 tick 不再重试");
    }

    // ---- 3e 周期中禁用发送一次 ----

    [Fact]
    public async Task SendOnce_Is_Disabled_While_A_Cycle_Runs()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();

        h.Vm.CanSendOnce.Should().BeFalse();
        h.Vm.SendOnceCommand.CanExecute(null).Should().BeFalse();
        h.Vm.SendOnceTooltip.Should().Contain("周期发送中");

        h.Vm.StopCommand.Execute(null);

        h.Vm.CanSendOnce.Should().BeTrue();
        h.Vm.SendOnceCommand.CanExecute(null).Should().BeTrue();
    }

    // ---- 3f Slider 步进 ----

    [Fact]
    public void Slider_Tick_Follows_Positive_Factor()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Ctrl, "M", "S", Sig("S", 0, 16, factor: 0.5, min: 0, max: 100),
            null, feedback: 1);

        card.ControlKind.Should().Be(BenchControlKind.Slider);
        card.SliderTickFrequency.Should().Be(0.5);
        card.IsSliderSnapToTick.Should().BeTrue();
    }

    [Fact]
    public void Slider_Tick_Is_Disabled_For_Non_Positive_Factor()
    {
        var negative = new BenchCardViewModel(
            BenchCardRole.Ctrl, "M", "S", Sig("S", 0, 16, factor: -0.5, min: 0, max: 100),
            null, feedback: 1);

        negative.SliderTickFrequency.Should().Be(0);
        negative.IsSliderSnapToTick.Should().BeFalse();
    }

    // ---- 3g 解码越界显示 — ----

    [Fact]
    public void Undecodable_Frame_Hides_Feedback_Instead_Of_Showing_Stale_Value()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Mon);
        h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });
        h.Vm.RefreshFeedback();
        var card = h.Vm.Groups[0].Cards[0];
        card.FeedbackValue.Should().BeApproximately(10.0, 0.001, "前提：先有一帧可解码的值");

        // 1 字节帧：SOC 占 0|16，信号位超出载荷 → 无法解码。
        h.PushBaseline(new byte[] { 0x64 });
        h.Vm.RefreshFeedback();

        card.FeedbackIsUndecodable.Should().BeTrue();
        card.FeedbackValue.Should().BeNull();
        card.FeedbackValueText.Should().Be("—");
        card.FeedbackText.Should().Be("—");
    }

    // ---- 4a 关窗清武装 ----

    [Fact]
    public async Task Closing_Window_Clears_Arm_On_Every_Card()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Vm.Groups[0].Cards[1].IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();

        h.Vm.OnWindowClosed();

        h.Vm.Groups[0].Cards.Should().OnlyContain(c => !c.IsArmed);
        h.Vm.CanStart.Should().BeFalse("重开面板必须重新武装");
        h.Scheduler.Status.IsRunning.Should().BeFalse();

        (await h.Vm.StartAsync(owner: null)).Should().BeFalse("关窗后不得沿用旧武装直接启动");
    }

    [Fact]
    public async Task StopAllGroupsAsync_Waits_For_The_InFlight_Tick()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards.Single().IsArmed = true;
        // 未武装信号要从最近一帧 ECU 数据回填；没有基线帧时调度器会跳过整条报文。
        h.PushBaseline(new byte[] { 0, 0, 0, 0, 0, 0, 0, 0 });

        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var sent = 0;
        h.SendService.SendOverride = async _ =>
        {
            Interlocked.Increment(ref sent);
            started.TrySetResult(true);
            await release.Task.ConfigureAwait(false);
            return Result<Unit>.Ok(default);
        };

        (await h.Vm.StartAsync(owner: null)).Should().BeTrue();
        var tick = Task.Run(() => h.Timers.CreatedCyclicTimers.Last().Fire());
        var first = await Task.WhenAny(started.Task, Task.Delay(TimeSpan.FromSeconds(2)));
        first.Should().BeSameAs(started.Task,
            $"targets={h.Vm.PlanSnapshot?.Targets.Count}, sent={h.SendService.Sent.Count}, " +
            $"timerFires={h.Timers.CreatedCyclicTimers.Last().FireCount}, running={h.Scheduler.Status.IsRunning}");

        var stop = h.Vm.StopAllGroupsAsync();
        stop.IsCompleted.Should().BeFalse(
            "在途 tick 还在 SendAsync 里，全局 Stop 不得提前报已停止");

        // 视图 200ms 轮询会在等待窗口内跑：调度器已停，但批量停止尚未收尾。
        // 此时不得解锁 Start，也不得把 IsRunning 翻成 false。
        h.Vm.PollSchedulerStatus();
        h.Vm.IsRunning.Should().BeTrue("Stop 等待期间状态仍属于「停止中」");
        h.Vm.CanStart.Should().BeFalse("Stop 未收尾前不得重新启动");
        h.Vm.CanSendOnce.Should().BeFalse("Stop 未收尾前不得发送一次");

        release.TrySetResult(true);
        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        await tick.WaitAsync(TimeSpan.FromSeconds(5));

        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Vm.IsRunning.Should().BeFalse();

        // 已排队但未执行的 tick 在 Stop 后不得再发帧。
        var sentAfterStop = Volatile.Read(ref sent);
        var timer = h.Timers.CreatedCyclicTimers.Last();
        timer.TickCallback(timer.State);
        Volatile.Read(ref sent).Should().Be(sentAfterStop,
            "Stop 返回后不得再有新帧");
    }

    [Fact]
    public void Closing_Window_Locks_Every_Graphically_Unlocked_Card_Without_Losing_Value()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        var card = h.Vm.Groups[0].Cards.Single();
        card.Value = 42;
        card.IsGraphicallyUnlocked = true;

        h.Vm.OnWindowClosed();

        card.IsGraphicallyUnlocked.Should().BeFalse(
            "关闭视图必须锁回图形编辑态，不能留一个「看起来关了、其实还能拖」的窗口");
        card.Value.Should().Be(42, "锁回只清解锁态，不得丢卡片值");
    }

    // ---- 5 交付前收紧：武装口径 / 空白红条 / Factor=0 预检 ----

    [Fact]
    public void ArmedCount_Counts_Only_Sendable_Non_Mismatched_Ctrl_Cards()
    {
        using var h = new BenchPanelHarness(BenchPanelHarness.Doc(
            Msg("BMS_Status", Sig("Good", 0, 8), Sig("Bad", 8, 8, min: 0, max: 0))));
        h.Vm.AddSignals(new[] { (0x3A1u, "Good"), (0x3A1u, "Bad") }, BenchCardRole.Ctrl);
        var group = h.Vm.Groups[0];
        var good = group.Cards.Single(c => c.SignalName == "Good");
        var bad = group.Cards.Single(c => c.SignalName == "Bad");
        good.IsArmed = true;
        bad.IsArmed = true;

        group.ArmedCount.Should().Be(1, "不进入计划的武装卡不能被算作「武装卡」");

        good.SetMismatch("原 0x3A1");
        group.ArmedCount.Should().Be(0, "失配卡同样不进入计划");
    }

    [Fact]
    public async Task Group_Pill_Does_Not_Claim_Running_When_Armed_Cards_Become_Invalid()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        var group = h.Vm.Groups[0];
        var card = group.Cards[0];
        card.IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();
        h.Vm.PollSchedulerStatus();
        group.StatusText.Should().Be("周期中");

        // DBC 重载后信号消失：卡失配、离开计划，组头不得再声称自己在发。
        card.SetMismatch("原 0x3A1");
        h.Vm.RefreshPlan();
        h.Vm.PollSchedulerStatus();

        group.StatusText.Should().Be("无武装卡", "胶囊优先级：无武装卡 高于 周期中（spec §5.2）");
    }

    [Fact]
    public void Zero_Armed_Group_Is_Not_Blocked_For_Unencodable_Signal()
    {
        using var h = new BenchPanelHarness(BenchPanelHarness.Doc(
            Msg("BMS_Status", Sig("Good", 0, 8), Sig("Bad", 8, 8, min: 0, max: 0))));
        h.Vm.AddSignals(new[] { (0x3A1u, "Good"), (0x3A1u, "Bad") }, BenchCardRole.Ctrl);
        h.PushBaseline(new byte[] { 0, 5, 0, 0, 0, 0, 0, 0 });

        h.Vm.BuildPlan();

        h.Vm.Groups[0].BlockedReason.Should().BeNull(
            "没有武装卡时还没到「报文不可发送」这一步，红字只会误导");
    }

    [Fact]
    public void Factor_Zero_Signal_Blocks_The_Message_Even_With_Zero_Baseline()
    {
        using var h = new BenchPanelHarness(BenchPanelHarness.Doc(
            Msg("BMS_Status", Sig("Good", 0, 8), Sig("Bad", 8, 8, factor: 0))));
        h.Vm.AddSignals(new[] { (0x3A1u, "Good"), (0x3A1u, "Bad") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards.Single(c => c.SignalName == "Good").IsArmed = true;
        h.PushBaseline(new byte[8]);

        var plan = h.Vm.BuildPlan();

        plan!.Targets.Should().BeEmpty(
            "编码器只要在值字典里看到 Factor=0 信号就抛异常（回填必然把它放进去）");
        h.Vm.Groups[0].BlockedReason.Should().Contain("Factor=0").And.Contain("Bad");
    }

    [Fact]
    public async Task Start_With_A_Blocked_Message_Explains_Why()
    {
        using var h = new BenchPanelHarness(BenchPanelHarness.Doc(
            Msg("BMS_Status", Sig("Good", 0, 8), Sig("Bad", 8, 8, min: 0, max: 0))));
        h.Vm.AddSignals(new[] { (0x3A1u, "Good") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards.Single().IsArmed = true;
        h.PushBaseline(new byte[] { 0, 5, 0, 0, 0, 0, 0, 0 });

        (await h.Vm.StartAsync(null)).Should().BeFalse();

        h.Vm.StatusText.Should().Contain("未声明范围信号 Bad",
            "有武装卡却起不了表时，必须说明是报文级阻塞，而不是「没有已武装的控制卡」");
        h.Timers.CreatedCyclicTimers.Should().BeEmpty();
    }

    [Fact]
    public void Start_Tooltip_Distinguishes_Armed_But_Unsendable_Cards()
    {
        using var h = new BenchPanelHarness(BenchPanelHarness.Doc(
            Msg("BMS_Status", Sig("Bad", 8, 8, min: 0, max: 0))));
        h.Vm.AddSignals(new[] { (0x3A1u, "Bad") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards.Single().IsArmed = true;

        h.Vm.CanStart.Should().BeFalse();
        h.Vm.StartTooltip.Should().Contain("均不可发送",
            "卡是武装的、只是不可发送，不能说「没有已武装的控制卡」");
    }

    [Fact]
    public async Task SendOnce_On_A_Blocked_Message_Explains_Why()
    {
        using var h = new BenchPanelHarness(BenchPanelHarness.Doc(
            Msg("BMS_Status", Sig("Good", 0, 8), Sig("Bad", 8, 8, min: 0, max: 0))));
        h.Vm.AddSignals(new[] { (0x3A1u, "Good") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards.Single().IsArmed = true;
        h.PushBaseline(new byte[] { 0, 5, 0, 0, 0, 0, 0, 0 });

        await h.Vm.SendOnceCommand.ExecuteAsync(null);

        h.Vm.StatusText.Should().Contain("未声明范围信号 Bad",
            "单次发送与启动必须给出同一套阻塞原因");
        h.SendService.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Blocked_Group_Pill_Says_Not_Sendable_While_Running()
    {
        using var h = new BenchPanelHarness(BenchPanelHarness.Doc(
            Msg("BMS_Status", Sig("Good", 0, 8), Sig("Bad", 8, 8, min: 0, max: 0)),
            new Message(0x3A2u, "BMS_Fine", 8, "ECU", new[] { Sig("Val", 0, 8) }, false, null)));
        h.Vm.AddSignals(new[] { (0x3A1u, "Good"), (0x3A2u, "Val") }, BenchCardRole.Ctrl);
        var blocked = h.Vm.Groups.Single(g => g.MessageName == "BMS_Status");
        var fine = h.Vm.Groups.Single(g => g.MessageName == "BMS_Fine");
        foreach (var card in blocked.Cards.Concat(fine.Cards)) card.IsArmed = true;
        h.PushBaseline("BMS_Status", new byte[] { 0, 5, 0, 0, 0, 0, 0, 0 });

        (await h.Vm.StartAsync(null)).Should().BeTrue();
        h.Vm.PollSchedulerStatus();

        blocked.BlockedReason.Should().NotBeNull();
        blocked.StatusText.Should().Be("不可发送", "被阻塞的组根本没在发，不得显示周期中");
        fine.StatusText.Should().Be("周期中");
    }

    [Fact]
    public void Muxor_With_Zero_Range_And_NonZero_Branch_Blocks_The_Message()
    {
        var mux = new Message(0x3A3u, "BMS_Mux", 8, "ECU", new[]
        {
            new Signal("Mode", 0, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
                       1, 0, 0, 0, "", Array.Empty<string>(), IsMultiplexor: true),
            new Signal("MuxA", 8, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
                       1, 0, 0, 255, "", Array.Empty<string>(),
                       IsMultiplexed: true, MultiplexValue: (ushort?)1),
        }, true, 0);
        using var h = new BenchPanelHarness(BenchPanelHarness.Doc(mux));
        h.Vm.AddSignals(new[] { (0x3A3u, "MuxA") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards.Single().IsArmed = true;

        var plan = h.Vm.BuildPlan();

        plan!.Targets.Should().BeEmpty("muxor 每拍都被写入分支值 1，[0|0] 范围必然越界");
        h.Vm.Groups[0].BlockedReason.Should().Contain("Mode").And.Contain("分支值 1");
    }

    [Fact]
    public void Monitor_Only_Group_Shows_Monitor_Pill_Regardless_Of_Stopped_State()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Mon);
        var group = h.Vm.Groups[0];

        group.HasCtrlCards.Should().BeFalse();
        h.Vm.PollSchedulerStatus();
        group.StatusText.Should().Be("仅监视");

        // 持久化的停发态不得把纯监视组变成「已停发」——组头没有按钮可以恢复它。
        group.IsStopped = true;
        h.Vm.PollSchedulerStatus();
        group.StatusText.Should().Be("仅监视");
    }

    [Fact]
    public void Control_Group_With_No_Armed_Cards_Still_Shows_No_Armed_Card_Pill()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        var group = h.Vm.Groups[0];

        group.HasCtrlCards.Should().BeTrue();
        h.Vm.PollSchedulerStatus();

        group.StatusText.Should().Be("无武装卡");
    }

    [Fact]
    public void HasCtrlCards_Notifies_When_A_Control_Card_Is_Added()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Mon);
        var group = h.Vm.Groups[0];
        var raised = new List<string?>();
        group.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        h.Vm.AddSignals(new[] { (0x3A1u, "Fault") }, BenchCardRole.Ctrl);

        group.HasCtrlCards.Should().BeTrue();
        raised.Should().Contain(nameof(BenchGroupViewModel.HasCtrlCards));
    }

    [Fact]
    public void HasCtrlCards_Notifies_When_The_Last_Control_Card_Is_Removed()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Mon);
        h.Vm.AddSignals(new[] { (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        var group = h.Vm.Groups[0];
        var ctrl = group.Cards.Single(c => c.Role == BenchCardRole.Ctrl);
        group.HasCtrlCards.Should().BeTrue("前置条件");

        var raised = new List<string?>();
        group.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        h.Vm.Remove(ctrl);

        // 隐藏「停发/恢复」按钮最关键的是删除方向：只测添加方向时，
        // 把通知错留在添加路径也照样绿。
        group.HasCtrlCards.Should().BeFalse();
        raised.Should().Contain(nameof(BenchGroupViewModel.HasCtrlCards),
            "删掉最后一张控制卡后组头必须重新评估停发按钮的可见性");
    }

    [Fact]
    public async Task Removing_The_Last_Control_Card_Clears_The_Sticky_Group_Error()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Mon);
        h.Vm.AddSignals(new[] { (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        var group = h.Vm.Groups[0];
        var ctrl = group.Cards.Single(c => c.Role == BenchCardRole.Ctrl);

        // 走真实路径制造粘性组错误：武装后启动、不推基线帧就 tick，调度器记「缺少基线帧」。
        ctrl.IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();
        h.Timers.CreatedCyclicTimers.Single().Fire();
        h.Vm.PollSchedulerStatus();
        group.Error.Should().NotBeNull("前置条件：控制组确实读到了粘性错误");

        h.Vm.Remove(ctrl);
        h.Vm.PollSchedulerStatus();

        // 变成纯监视组后胶囊恒为「仅监视」，但组头的红色 Error 文本仍独立绑定——
        // 若不清掉，同一组头会同时显示「仅监视」和一条红色错误，且再没有入口清除它
        // （纯监视卡不可编辑，停发/恢复按钮又被隐藏）。
        group.HasCtrlCards.Should().BeFalse("前置条件：组里只剩监视卡");
        group.Error.Should().BeNull(
            "纯监视组不会发送，残留的组错误既无意义也无从清除");
        group.StatusText.Should().Be("仅监视");
    }

    [Fact]
    public async Task StopAllGroups_Leaves_Monitor_Only_Groups_Untouched()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Mon);
        h.Vm.AddSignals(new[] { (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards.Single(c => c.Role == BenchCardRole.Ctrl).IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();
        var group = h.Vm.Groups[0];
        group.HasCtrlCards.Should().BeTrue("前置条件");

        // 删掉控制卡后该组只剩监视卡：它本来就不发送，停发对它是无意义的脏状态，
        // 而且按钮已隐藏，用户无法恢复。
        h.Vm.Remove(group.Cards.Single(c => c.Role == BenchCardRole.Ctrl));
        group.HasCtrlCards.Should().BeFalse("前置条件");

        h.Vm.StopAllGroups();

        group.IsStopped.Should().BeFalse(
            "「全部停发」不应把纯监视组写成停发：没有发送可停，也没有按钮可恢复");

        var saved = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, h.LayoutPath).Load();
        saved.StoppedGroups.Should().NotContain("BMS_Status",
            "纯监视组的停发态不该被落盘，否则重开面板会还原一个用户从未设置过的状态");
    }

    [Fact]
    public void Muxed_Group_Exposes_The_Controlled_Signal_Name()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A3u, "MuxA") }, BenchCardRole.Ctrl);

        h.Vm.Groups.Single().MuxorName.Should().Be("Mode", "组头要显示 `分支 Mode = [1 ▼]`");
    }

    // ---- 槽位协议：叠加配置在保存/重载/删除后都不丢（phase2 §3.1b）----

    [Fact]
    public void CaptureLayout_Keeps_Overlay_Signals_Across_Save()
    {
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        card.SetOverlaySignals(OverlayFault);

        h.Vm.SaveLayout();   // 任意一次保存

        var saved = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, h.LayoutPath).Load();
        saved.Cards.Single().OverlaySignals.Should().Equal(
            OverlayFault,
            "CaptureLayout 只传 5 个字段会把叠加配置抹掉");
    }

    [Fact]
    public void Overlay_Signal_Missing_After_Reload_Keeps_Slot_And_Notes_It_On_The_Card()
    {
        // 原测试名 Degrades_To_Single_Line 与断言（行数仍为 2）自相矛盾：
        // spec §3.3 修订后的槽位模型是「固定槽位 + 可变定义」，缺定义时槽位保留、
        // 持续写缺口、卡头写明原因——不是降级为单线。
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        card.SetOverlaySignals(OverlayFault);
        card.TrendLineCount.Should().Be(2, "前置条件");

        // 重载一个只剩 SOC 的 DBC。
        h.SetDbc(BenchPanelHarness.Doc(new[]
        {
            (0x3A1u, "BMS_Status", "SOC"),
        }));
        h.Vm.HandleDbcLoaded(h.Dbc.Current!);

        card.TrendLineCount.Should().Be(2, "槽位不删，保留名字以便信号恢复后复位");
        card.TrendSignals[1].Should().BeNull("Fault 已不在 DBC 中，该线写缺口");
        card.OverlayMismatchNote.Should().Contain("Fault")
            .And.Contain("BMS_Status", "spec §3.3 要求卡头提示「叠加信号 X 不在报文 Y 内」");
        h.Vm.RefreshFeedback();
        var span = new BenchTrendSample[card.TrendBuffers[1].Count];
        card.TrendBuffers[1].CopyTo(span);
        span[^1].HasValue.Should().BeFalse("缺失的叠加信号必须持续写缺口");
    }

    [Fact]
    public void Overlay_Mismatch_Note_Clears_When_The_Signal_Comes_Back()
    {
        // 提示不能粘住：信号恢复后卡头必须回到干净状态，否则用户以为一直坏着。
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        card.SetOverlaySignals(OverlayFault);

        h.SetDbc(BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "SOC") }));
        h.Vm.HandleDbcLoaded(h.Dbc.Current!);
        card.OverlayMismatchNote.Should().NotBeNull("前置条件：此刻叠加信号缺失");

        // 恢复原 DBC（Fault 回来了）。
        h.SetDbc(BenchPanelHarness.Doc(BenchPanelHarness.StatusMessage()));
        h.Vm.HandleDbcLoaded(h.Dbc.Current!);

        card.OverlayMismatchNote.Should().BeNull("信号恢复后提示必须清掉");
    }

    [Fact]
    public void Trend_Signal_Units_Track_The_Resolved_Definitions()
    {
        // 图例放不下单位（spec §5.4），叠加线的单位只能靠悬停提示读到。
        // 这条守住 VM 侧：单位必须与 TrendSignalNames 同序同数，
        // 且未解析到定义时是空串（不是 null——控件侧按空串判断要不要加括号）。
        using var h = new BenchPanelHarness();
        var card = h.AddTrendCardWithOverlay("SOC", "Fault");

        card.TrendSignalNames.Should().Equal("SOC", "Fault");
        card.TrendSignalUnits.Should().HaveCount(2, "单位必须与信号名同序同数");
        card.TrendSignalUnits.Should().OnlyContain(u => u != null,
            "未解析到单位时必须是空串，不能是 null");
    }

    [Fact]
    public void Main_Signal_Unit_Survives_When_There_Are_No_Overlays()
    {
        // 最常见的情形：只有主信号的趋势卡。从布局文件重建时 ApplyOverlaySignals
        // 走「空叠加」分支，只调 SetOverlaySignals 就返回，不补 ResolveTrendSignals。
        // SetOverlaySignals 若把索引 0 的单位也重置成 null，主信号单位就永远丢了。
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        card.TrendLineCount.Should().Be(1, "前置条件：只有主信号");

        card.SetOverlaySignals(Array.Empty<string>());

        card.TrendSignalUnits.Should().HaveCount(1);
        card.TrendSignalUnits[0].Should().NotBeNull(
            "空叠加不能把主信号单位清成 null——控件会显示成无单位");
    }

    [Fact]
    public void Trend_Signal_Units_Follow_A_Dbc_Reload_That_Changes_Units()
    {
        // 单位是解码定义的一部分：DBC 重载改了单位，图例提示必须跟着变，
        // 否则用户看到的仍是上一份 DBC 的单位。
        using var h = new BenchPanelHarness();
        var card = h.AddTrendCardWithOverlay("SOC", "Fault");
        card.TrendSignalUnits[0].Should().Be(string.Empty, "前置条件：测试 DBC 未给单位");

        var message = BenchPanelHarness.StatusMessage() with
        {
            Signals = new[]
            {
                BenchPanelHarness.Sig("SOC", 0, 16, factor: 0.1, max: 6553.5) with { Unit = "%" },
                BenchPanelHarness.Sig("Fault", 16, 8) with { Unit = "flag" },
            },
        };
        var doc = BenchPanelHarness.Doc(message);
        h.SetDbc(doc);
        h.Vm.HandleDbcLoaded(doc);

        card.TrendSignalUnits.Should().Equal(UnitReloadExpectation,
            "单位必须随 DBC 重载更新，主信号与叠加线各自取自己的定义");
    }

    [Fact]
    public void Overlay_Mismatch_Note_Is_Null_When_All_Overlays_Resolve()
    {
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        card.SetOverlaySignals(OverlayFault);
        h.Vm.HandleDbcLoaded(h.Dbc.Current!);

        // 前置断言：必须真的解出了定义，否则「note 为 null」可能只是 SetOverlaySignals
        // 把它置空后没人再写——这条测试就白测了。
        card.TrendSignals[1].Should().NotBeNull("前置条件：加载路径必须解出叠加线定义");
        card.OverlayMismatchNote.Should().BeNull("全部解析得到时不该有提示");
    }

    [Fact]
    public void Overlay_Mismatch_Note_Clears_When_The_Whole_Message_Disappears()
    {
        // Minor-2：报文消失时卡片已显示「报文在 DBC 中已不存在」，
        // 若叠加缺失说明还挂着，就是两条互相矛盾的过期提示。
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        card.SetOverlaySignals(OverlayFault);

        // 先制造叠加缺失（只剩 SOC 的 DBC），让提示出现。
        h.SetDbc(BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "SOC") }));
        h.Vm.HandleDbcLoaded(h.Dbc.Current!);
        card.OverlayMismatchNote.Should().NotBeNull("前置条件：叠加信号此刻缺失");

        // 再让整条报文消失。
        h.SetDbc(BenchPanelHarness.Doc(new[] { (0x3A9u, "Other", "X") }));
        h.Vm.HandleDbcLoaded(h.Dbc.Current!);

        card.OverlayMismatchNote.Should().BeNull(
            "报文都没了，叠加缺失说明已过期；只留「报文已不存在」一条即可");
    }

    [Fact]
    public void Overlay_Mismatch_Note_Clears_When_The_Main_Signal_Disappears()
    {
        // 同一条路径的主信号分支：主信号没了整卡失配，叠加说明同样过期。
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        card.SetOverlaySignals(OverlayFault);

        h.SetDbc(BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "SOC") }));
        h.Vm.HandleDbcLoaded(h.Dbc.Current!);
        card.OverlayMismatchNote.Should().NotBeNull("前置条件：叠加信号此刻缺失");

        // 报文还在，但主信号 SOC 没了、只剩别的信号。
        h.SetDbc(BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "Spare") }));
        h.Vm.HandleDbcLoaded(h.Dbc.Current!);

        card.OverlayMismatchNote.Should().BeNull("主信号已失配，叠加说明不再有意义");
    }

    [Fact]
    public void Remove_Card_Clears_Its_Slot()
    {
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        card.SetOverlaySignals(OverlayFault);

        h.Vm.Remove(card);
        h.Vm.SaveLayout();

        var saved = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, h.LayoutPath).Load();
        saved.Cards.Should().BeEmpty("删掉的卡不得因槽位残留而复活");
    }

    // ---- 终审回归：窗口大小与叠加配置必须落盘（P0-2）----

    [Fact]
    public void Trend_Window_Size_Roundtrips_Through_Layout()
    {
        // P0-2：VM 原本根本没有 TrendWindowMs 属性，CaptureLayout 永远写 null，
        // 用户缩到 2 秒关面板重开就回到 30 秒。
        using var h = new BenchPanelHarness();
        h.AddMonitorCard(BenchControlKind.Trend);

        h.Vm.TrendWindowMs = 5_000;
        h.Vm.SaveLayout();

        var saved = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, h.LayoutPath).Load();
        saved.TrendWindowMs.Should().Be(5_000, "窗口大小必须落盘");

        using var reloaded = new BenchPanelHarness(layoutPath: h.LayoutPath);
        reloaded.Vm.TrendWindowMs.Should().Be(5_000, "重开后必须还原");
    }

    [Fact]
    public void Overlay_Change_Triggers_Save()
    {
        // P0-2 的另一半：SetOverlaySignals 不走 ValueOrArmChanged/ControlKindChanged，
        // 只改叠加不触发任何保存时，用户重启后配置丢失。
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        h.Vm.SaveLayout();   // 先落一次底，排除「从未保存过」的干扰

        card.SetOverlaySignals(OverlayFault);
        h.Vm.NotifyOverlayChanged(card);

        var saved = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, h.LayoutPath).Load();
        saved.Cards.Single().OverlaySignals.Should().Equal(OverlayFault,
            "改叠加后必须立刻落盘");
    }

    [Fact]
    public void Palette_Change_Triggers_Save_And_Survives_Reload()
    {
        using var h = new BenchPanelHarness();
        h.Vm.PaletteName = "InstrumentSoft";
        h.Vm.SaveLayout();

        using var reloaded = new BenchPanelHarness(layoutPath: h.LayoutPath);
        reloaded.Vm.PaletteName.Should().Be("InstrumentSoft");
    }

    [Fact]
    public void Dbc_Reload_Locks_Graphically_Unlocked_Card()
    {
        // P1-18：phase2 起卡片不再被替换实例，模板不会卸载，Unloaded 锁回路径不触发。
        // 重载后控件仍可拖拽就是一次误发机会。
        using var h = new BenchPanelHarness();
        var card = h.AddControlCard();
        card.UserControlKind = BenchControlKind.Gauge;
        card.IsGraphicallyUnlocked = true;

        h.ReloadDbcWithRange(min: 0, max: 200);

        card.IsGraphicallyUnlocked.Should().BeFalse("DBC 重载必须锁回");
    }

    [Fact]
    public void Overlay_Signal_Definition_Change_Clears_That_Line_Only()
    {
        // P1-13：叠加线的 factor 变了，旧样本按旧定义解码，与新定义不可比。
        // 只清该线，主信号的缓冲要留着（它的定义没变）。
        using var h = new BenchPanelHarness();
        // 用 AddTrendCardWithOverlay：它会把叠加线的解码定义解析好，
        // 这样重载时才有「旧定义」可比。
        var card = h.AddTrendCardWithOverlay("SOC", "Fault");
        h.PushBaseline(new byte[] { 0x64, 0x05, 0, 0, 0, 0, 0, 0 });
        h.Vm.RefreshFeedback();

        card.TrendBuffers[0].Count.Should().BeGreaterThan(0, "前置条件：主信号已有样本");
        card.TrendBuffers[1].Count.Should().BeGreaterThan(0, "前置条件：叠加线已有样本");

        // 只改 Fault 的 factor，主信号 SOC 定义不动。
        var message = BenchPanelHarness.StatusMessage() with
        {
            Signals = new[]
            {
                BenchPanelHarness.Sig("SOC", 0, 16, factor: 0.1, max: 6553.5),
                BenchPanelHarness.Sig("Fault", 16, 8, factor: 0.5),
            },
        };
        var doc = BenchPanelHarness.Doc(message);
        h.SetDbc(doc);
        h.Vm.HandleDbcLoaded(doc);   // 这一步做清缓冲
        h.Vm.RefreshFeedback();      // 再采一拍

        // 主信号定义没变：原有样本全保留，加上重载后这一拍，共 2 个。
        card.TrendBuffers[0].Count.Should().Be(2,
            "主信号定义没变，历史缓冲要保留（原有 1 + 重载后 1）");
        // 叠加线定义变了：旧样本被清，只剩重载后这一拍。
        card.TrendBuffers[1].Count.Should().Be(1,
            "叠加线定义变了，旧样本必须清空（只剩重载后新采的这一个）");
    }

    // CA1861：常量数组只创建一次。
    private static readonly string[] OverlayFault = { "Fault" };
    private static readonly string[] UnitReloadExpectation = { "%", "flag" };
}
