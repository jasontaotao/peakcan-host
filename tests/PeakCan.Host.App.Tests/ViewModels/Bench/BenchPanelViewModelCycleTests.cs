using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.ViewModels.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Bench;

/// <summary>计划快照 / 启动确认 / 停止 / 反馈刷新（Task 16）。</summary>
public sealed class BenchPanelViewModelCycleTests
{
    [Fact]
    public void BuildPlan_Contains_Only_Armed_Ctrl_Cards()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;

        var plan = h.Vm.BuildPlan();

        plan.Should().NotBeNull();
        plan!.Targets.Should().HaveCount(1);
        plan.Targets[0].ArmedValues.Keys.Should().Equal("SOC");
    }

    [Fact]
    public void BuildPlan_Skips_Stopped_Groups()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Vm.Groups[0].IsStopped = true;

        h.Vm.BuildPlan()!.Targets.Should().BeEmpty();
    }

    [Fact]
    public void BuildPlan_Returns_Null_Without_Active_Channel()
    {
        using var h = new BenchPanelHarness();
        h.SendService.ActiveChannel = null;
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;

        h.Vm.BuildPlan().Should().BeNull();
    }

    [Fact]
    public async Task Start_Without_Armed_Cards_Is_Refused()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        (await h.Vm.StartAsync(owner: null)).Should().BeFalse();
        h.Vm.StatusText.Should().Contain("武装");
        h.Timers.CreatedCyclicTimers.Should().BeEmpty();
    }

    [Fact]
    public async Task Start_Without_Active_Channel_Is_Refused()
    {
        using var h = new BenchPanelHarness();
        h.SendService.ActiveChannel = null;
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;

        (await h.Vm.StartAsync(owner: null)).Should().BeFalse();
        h.Vm.StatusText.Should().Contain("无活动通道");
        h.Timers.CreatedCyclicTimers.Should().BeEmpty();
    }

    [Fact]
    public async Task Start_Confirmed_Sends_Confirmation_And_Runs_Scheduler()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Vm.Groups[0].Cards[1].IsArmed = true;

        var ok = await h.Vm.StartAsync(owner: null);

        ok.Should().BeTrue();
        h.Prompt.LastMessage.Should().Contain("BMS_Status");
        h.Timers.CreatedCyclicTimers.Should().HaveCount(1);
        h.Scheduler.Status.IsRunning.Should().BeTrue();
    }

    [Fact]
    public async Task Start_Cancelled_Does_Not_Start()
    {
        using var h = new BenchPanelHarness();
        h.Prompt.Result = MessageBoxResult.No;
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;

        (await h.Vm.StartAsync(owner: null)).Should().BeFalse();
        h.Timers.CreatedCyclicTimers.Should().BeEmpty();
        h.Scheduler.Status.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task Start_While_Confirmation_Is_Pending_Is_Refused()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Prompt.Gate = new TaskCompletionSource<MessageBoxResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var first = h.Vm.StartAsync(owner: null);
        var second = await h.Vm.StartAsync(owner: null);
        h.Prompt.Gate.SetResult(MessageBoxResult.Yes);

        second.Should().BeFalse("确认框未关闭前不得重复启动");
        (await first).Should().BeTrue();
        h.Timers.CreatedCyclicTimers.Should().HaveCount(1);
        h.Prompt.ShowCount.Should().Be(1);
    }

    [Fact]
    public async Task StopAllGroups_Marks_All_Stopped_And_Stops_Running()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();

        h.Vm.StopAllGroups();

        h.Vm.Groups[0].IsStopped.Should().BeTrue();
        h.Scheduler.Status.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task StopAllGroups_Persists_Stopped_Groups()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();

        h.Vm.StopAllGroups();

        var saved = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, h.LayoutPath).Load();
        saved.StoppedGroups.Should().Contain("BMS_Status");
        h.Vm.BuildPlan()!.Targets.Should().BeEmpty("停发的组不得留在计划里");
    }

    [Fact]
    public void RefreshFeedback_Decodes_Hub_Snapshot_And_Marks_Stale()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Mon);
        h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });   // SOC=100 raw → 10.0 (factor 0.1)

        h.Vm.RefreshFeedback();

        var card = h.Vm.Groups[0].Cards[0];
        card.FeedbackValue.Should().BeApproximately(10.0, 0.001);

        // 默认 GenMsgCycleTimeMs 缺省 → 阈值 3000ms；推进 5s 后必须标停更。
        h.Advance(5000);
        h.Vm.RefreshFeedback();

        card.FeedbackText.Should().Contain("未收到");
    }

    [Fact]
    public async Task PollSchedulerStatus_Mirrors_Group_Errors()
    {
        using var h = new BenchPanelHarness();
        // Fault 未武装 → 没有基线帧时调度器记录「缺少基线帧」。
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();

        h.Timers.CreatedCyclicTimers.Single().Fire();
        h.Vm.PollSchedulerStatus();

        h.Vm.Groups[0].Error.Should().Contain("缺少基线帧");
        h.Vm.Groups[0].StatusText.Should().Be("编码失败");
    }

    [Fact]
    public async Task Editing_Value_Clears_Group_Error()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        var card = h.Vm.Groups[0].Cards[0];
        card.IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();
        h.Timers.CreatedCyclicTimers.Single().Fire();
        h.Vm.PollSchedulerStatus();
        h.Vm.Groups[0].Error.Should().NotBeNull("前提：先制造粘性错误");

        card.Value = 42;
        h.Vm.PollSchedulerStatus();

        h.Vm.Groups[0].Error.Should().BeNull("用户改值后粘性错误必须被清掉");
    }

    [Fact]
    public async Task Resuming_Group_Clears_Error_And_Refreshes_Plan()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();
        h.Timers.CreatedCyclicTimers.Single().Fire();
        h.Vm.PollSchedulerStatus();
        h.Vm.Groups[0].Error.Should().NotBeNull("前提：先制造粘性错误");

        h.Vm.Groups[0].IsStopped = true;
        h.Vm.Groups[0].IsStopped = false;
        h.Vm.PollSchedulerStatus();

        h.Vm.Groups[0].Error.Should().BeNull("恢复该组会清掉粘性错误");
        h.Vm.PlanSnapshot!.Targets.Should().ContainSingle("恢复后计划快照必须包含该组");
    }

    [Fact]
    public void Branch_Change_Persists_And_Refreshes_Plan()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A3u, "MuxA") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Vm.RefreshPlan();
        var group = h.Vm.Groups[0];
        group.Branch.Should().Be((ushort)1, "缺省取最小 mux 值");

        group.Branch = 3;

        h.Vm.PlanSnapshot!.Targets[0].Branch.Should().Be((ushort)3, "分支变化必须刷新计划快照");
        var saved = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, h.LayoutPath).Load();
        saved.MuxBranches.Should().ContainKey("BMS_Mux").WhoseValue.Should().Be((ushort)3);
    }

    [Fact]
    public void Collapse_Change_Is_Persisted()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        h.Vm.Groups[0].IsCollapsed = true;

        var saved = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, h.LayoutPath).Load();
        saved.CollapsedGroups.Should().Contain("BMS_Status");
    }

    [Fact]
    public async Task Remove_Armed_Card_Stops_Further_Sends()
    {
        using var h = new BenchPanelHarness();
        // mux 分支 1 只有一张已武装卡：不需要基线帧就能成功发送，删除后必须立即静默。
        h.Vm.AddSignals(new[] { (0x3A3u, "MuxA") }, BenchCardRole.Ctrl);
        var card = h.Vm.Groups[0].Cards[0];
        card.IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();

        h.Vm.Remove(card);
        h.Timers.CreatedCyclicTimers.Single().Fire();

        h.SendService.Sent.Should().BeEmpty("删除武装卡后计划快照必须立刻清空");
    }

    [Fact]
    public async Task Start_With_Only_Mismatched_Armed_Cards_Is_Refused()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        var card = h.Vm.Groups[0].Cards[0];
        card.IsArmed = true;
        // DBC 重载后信号丢失：卡仍武装（ArmedCount>0）但已失配，计划里不应有它。
        card.SetMismatch("原 0x3A1");
        h.Vm.RefreshPlan();

        (await h.Vm.StartAsync(owner: null)).Should().BeFalse();
        h.Vm.StatusText.Should().Contain("武装");
        h.Timers.CreatedCyclicTimers.Should().BeEmpty();
    }

    [Fact]
    public void RefreshFeedback_Uses_150ms_Floor_For_Fast_Cycles()
    {
        // 10ms 周期 → 3×周期 = 30ms，但下限 150ms 必须生效。
        using var h = new BenchPanelHarness(BenchPanelHarness.Doc(
            BenchPanelHarness.StatusMessage(cycleMs: 10u), BenchPanelHarness.MuxMessage()));
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Mon);
        h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });
        var card = h.Vm.Groups[0].Cards[0];

        h.Vm.RefreshFeedback();
        h.Advance(100);
        h.Vm.RefreshFeedback();

        card.FeedbackText.Should().NotContain("未收到", "150ms 下限：10ms 周期不得在 30ms 就判停更");

        h.Advance(100);
        h.Vm.RefreshFeedback();

        card.FeedbackText.Should().Contain("未收到");
    }

    [Fact]
    public async Task PollSchedulerStatus_Keeps_StoppedAll_Text()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();

        h.Vm.StopAllGroups();
        h.Vm.PollSchedulerStatus();

        h.Vm.StatusText.Should().Be("已全部停发", "轮询不得把用户主动全部停发的文案覆盖成通用「已停止」");
    }
}
