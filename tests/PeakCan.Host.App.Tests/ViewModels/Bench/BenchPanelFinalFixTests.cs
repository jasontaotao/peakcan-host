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
}
