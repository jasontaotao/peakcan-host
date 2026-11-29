using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.Tests.Services.Bench;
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
    public void Branch_Change_Clears_Trend_Buffers()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A3u, "MuxA") }, BenchCardRole.Mon);
        var card = h.Vm.Groups[0].Cards[0];
        card.TrendBuffer.Append(1000, 1.0, true);
        card.TrendBuffer.Count.Should().Be(1, "前置条件");
        var revision = card.TrendRevision;

        h.Vm.Groups[0].Branch = 3;

        card.TrendBuffer.Count.Should().Be(0,
            "spec §5.4 第 4 条：分支切换后旧分支样本与新分支值域不可比，必须清空");
        card.TrendRevision.Should().BeGreaterThan(revision,
            "清空必须推进 Revision，视图才知道要重绘成空曲线");
    }

    [Fact]
    public void Branch_Change_Clears_Only_The_Switched_Groups_Trends()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A3u, "MuxA") }, BenchCardRole.Mon);
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Mon);
        var muxGroup = h.Vm.Groups.Single(g => g.MessageName == "BMS_Mux");
        var otherGroup = h.Vm.Groups.Single(g => g.MessageName == "BMS_Status");
        var muxCard = muxGroup.Cards.Single();
        var otherCard = otherGroup.Cards.Single();
        muxCard.TrendBuffer.Append(1000, 1.0, true);
        otherCard.TrendBuffer.Append(1000, 2.0, true);
        var otherRevision = otherCard.TrendRevision;

        muxGroup.Branch = 3;

        muxCard.TrendBuffer.Count.Should().Be(0, "被切分支的报文必须清空");
        otherCard.TrendBuffer.Count.Should().Be(1,
            "与分支切换无关的报文趋势不得被波及（整表清空会让用户看到无关曲线突然消失）");
        otherCard.TrendRevision.Should().Be(otherRevision,
            "无关报文的缓冲没有变化，Revision 不应推进");
    }

    [Fact]
    public void Dbc_Reload_Branch_Fallback_Clears_That_Groups_Trend()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A3u, "MuxA") }, BenchCardRole.Mon);
        var group = h.Vm.Groups.Single(g => g.MessageName == "BMS_Mux");
        var card = group.Cards.Single(c => c.SignalName == "MuxA");
        group.Branch = 3;
        card.TrendBuffer.Append(1000, 1.0, true);
        card.TrendBuffer.Count.Should().Be(1, "前置条件");
        var revision = card.TrendRevision;

        // 新 DBC 删掉了分支 3：RebindMessage 在 _suppressGroupSync 内回退到首分支，
        // OnGroupPropertyChanged 的守卫会挡掉逐组清理，必须由重载路径显式清。
        var baseMessage = BenchPanelHarness.MuxMessage();
        var reduced = baseMessage with
        {
            Signals = baseMessage.Signals.Where(s => s.Name != "MuxB").ToArray(),
        };
        var doc = BenchPanelHarness.Doc(reduced);
        h.SetDbc(doc);
        h.Vm.HandleDbcLoaded(doc);

        group.Branch.Should().Be((ushort)1, "前置条件：存档分支已不存在，回退首分支");
        card.TrendBuffer.Count.Should().Be(0,
            "spec §5.4 第 4 条：回退分支同样意味着值域不可比，必须清空");
        card.TrendRevision.Should().BeGreaterThan(revision,
            "清空必须推进 Revision，视图才知道要重绘成空曲线");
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

    // ---- Task 10：趋势采样必须覆盖 RefreshFeedback 的全部出口 ----

    [Fact]
    public void No_Dbc_Still_Samples_Gap_For_Trend_Cards()
    {
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });
        h.Vm.RefreshFeedback();                       // 先产生一个有效样本
        var before = card.TrendBuffer.Count;

        h.Dbc.SetCurrentForTests(null!);              // 出口 1：DBC 被卸载
        h.Vm.RefreshFeedback();

        card.TrendBuffer.Count.Should().Be(before + 1,
            "无 DBC 也必须留下缺口样本，否则趋势画不出停更时段");
        LastSample(card).HasValue.Should().BeFalse();
    }

    [Fact]
    public void No_Active_Channel_Samples_Gap()
    {
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });
        h.Vm.RefreshFeedback();
        var before = card.TrendBuffer.Count;

        h.SendService.ActiveChannel = null;           // 出口 2：通道断开
        h.Vm.RefreshFeedback();

        card.TrendBuffer.Count.Should().Be(before + 1);
        LastSample(card).HasValue.Should().BeFalse("无活动通道时值不可信，必须记录缺口");
    }

    [Fact]
    public void Missing_Snapshot_Samples_Gap_For_That_Group()
    {
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        h.PushBaseline(new byte[8]);                  // 先有快照，确保第一拍是有效样本
        h.Vm.RefreshFeedback();
        var before = card.TrendBuffer.Count;

        h.DropFrameSnapshot();                        // 出口 3：报文快照消失
        h.Vm.RefreshFeedback();

        card.TrendBuffer.Count.Should().Be(before + 1);
        LastSample(card).HasValue.Should().BeFalse("快照缺失时段必须记录为缺口");
    }

    [Fact]
    public void Inactive_Mux_Branch_Samples_Gap()
    {
        // 出口 4：mux 分支未激活的卡此刻没有可信数据，必须留缺口样本。
        // 不能只手动 SetBranchActive(false)——RefreshFeedback 会按帧里的 mux 值重新判定。
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A3u, "MuxA") }, BenchCardRole.Mon);
        var card = h.Vm.Groups.SelectMany(g => g.Cards).Single(c => c.SignalName == "MuxA");
        card.UserControlKind = BenchControlKind.Trend;

        h.PushBaseline("BMS_Mux", new byte[] { 1, 0, 0, 0, 0, 0, 0, 0 });  // Mode=1 → MuxA 激活
        h.Vm.RefreshFeedback();
        LastSample(card).HasValue.Should().BeTrue("前提：分支 1 激活时应有有效样本");
        var before = card.TrendBuffer.Count;

        h.PushBaseline("BMS_Mux", new byte[] { 3, 0, 0, 0, 0, 0, 0, 0 });  // Mode=3 → MuxA 未激活
        h.Vm.RefreshFeedback();

        card.TrendBuffer.Count.Should().Be(before + 1);
        LastSample(card).HasValue.Should().BeFalse("分支未激活时段必须记录为缺口");
    }

    [Fact]
    public void Undecodable_Signal_Samples_Gap()
    {
        // 出口 5：载荷只有 1 字节，SOC(0|16) 位越界，无法解码。
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);

        h.PushBaseline(new byte[] { 0x64 });
        h.Vm.RefreshFeedback();

        card.FeedbackIsUndecodable.Should().BeTrue("前提：1 字节载荷装不下 SOC");
        card.TrendBuffer.Count.Should().Be(1);
        LastSample(card).HasValue.Should().BeFalse("不可解码时段必须记录为缺口");
        double.IsNaN(LastSample(card).Value).Should().BeTrue();
    }

    [Fact]
    public void Fresh_Decodable_Sample_Records_Value_And_Notifies_TrendRevision()
    {
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        var notified = new List<string?>();
        card.PropertyChanged += (_, e) => notified.Add(e.PropertyName);
        h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });   // raw 100 → 10.0

        // h.Now 每次读都是「实时时钟 + 偏移」，是计算属性。VM 内部读一次、断言再读一次，
        // 两次之间机器忙时可能差十几毫秒——直接 Be(h.Now) 会间歇性红。
        // 改为在调用前后各取一次，断言采样时刻落在区间内。
        //
        // 局限（如实记录）：本 harness 的 PushBaseline 走 Hub.OnFrame，帧的时间戳取自
        // 真实 Environment.TickCount64，与注入时钟同源；因此这条断言只能证明「采样时刻
        // 就是这一拍」，区分不出「用了注入时钟」还是「直接读系统时钟」。
        // 要真正区分需让 Hub 也接受注入时钟，属 harness 改造，不在本次范围。
        var before = h.Now;
        h.Vm.RefreshFeedback();
        var after = h.Now;

        var sample = LastSample(card);
        sample.HasValue.Should().BeTrue();
        sample.Value.Should().BeApproximately(10.0, 0.001);
        sample.TimestampMs.Should().BeInRange(before, after,
            "采样时刻必须是这一拍的时间，不能是别的时刻");
        notified.Should().Contain(nameof(BenchCardViewModel.TrendRevision),
            "缓冲推进后必须通知视图重绘（Task 4 移交的通知职责）");
    }

    [Fact]
    public void Stale_Frame_Samples_Gap_After_Timeout()
    {
        // spec §5.1：stale 也是「没有可信数据」，否则老值会画成一段有效平线。
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });
        h.Vm.RefreshFeedback();
        LastSample(card).HasValue.Should().BeTrue("前提：新鲜帧应有有效样本");

        h.Advance(5000);                              // 默认阈值 3×1000ms → 已停更
        h.Vm.RefreshFeedback();

        LastSample(card).HasValue.Should().BeFalse("停更时段的采样必须是缺口，不能连成平线");
    }

    [Fact]
    public void NonFinite_Value_Is_Sampled_As_Gap_And_Does_Not_Reset_ToolTip_Age()
    {
        // 曲线把「非有限值」当缺口断线（BenchTrendPlot.cs 的 IsFinite 判定），
        // 采样侧必须用同一判据，否则 ToolTip 会说「最后有效样本 0.00s 前」而曲线是空的。
        using var h = new BenchPanelHarness();
        // factor = ∞ 让解码结果非有限（SignalDecoder 不做 factor 的有限性检查）。
        var doc = BenchPanelHarness.Doc(new[]
        {
            (0x3A1u, "BMS_Status", "SOC"),
        }, factor: double.PositiveInfinity);
        h.SetDbc(doc);
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });

        h.Vm.RefreshFeedback();

        LastSample(card).HasValue.Should().BeFalse(
            "非有限值与曲线判据一致，必须记为缺口，不能画成有效点");
        card.TrendLastValidAgeMs.Should().BeNull(
            "从未有过可绘制样本，ToolTip 不得声称有「最后有效样本」");
    }

    [Fact]
    public void Mon_Card_Without_Trend_Choice_Does_Not_Sample()
    {
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard();                // Mon 默认：EffectiveControlKind == null
        h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });

        h.Vm.RefreshFeedback();

        card.TrendBuffer.Count.Should().Be(0, "非趋势卡不得写入趋势缓冲");
    }

    [Fact]
    public void Mismatched_Trend_Card_Samples_Gap_Not_Value()
    {
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        h.PushBaseline(new byte[8]);
        h.Vm.RefreshFeedback();

        // 让该卡失配（同名信号从 DBC 里消失）
        var doc = BenchPanelHarness.Doc(BenchPanelHarness.StatusMessage() with
        {
            Signals = new[] { BenchPanelHarness.Sig("Fault", 16, 8) },
        });
        h.SetDbc(doc);
        h.Vm.HandleDbcLoaded(doc);
        h.PushBaseline(new byte[8]);
        h.Vm.RefreshFeedback();

        LastSample(card).HasValue.Should().BeFalse(
            "失配卡用旧定义解码的样本不可信，必须记缺口");
    }

    [Fact]
    public void Channel_Switch_Clears_Trend_Buffers()
    {
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        h.PushBaseline(new byte[8]);
        h.Vm.RefreshFeedback();
        card.TrendBuffer.Count.Should().BeGreaterThan(0);

        h.SwitchChannel();

        card.TrendBuffer.Count.Should().Be(0,
            "通道切换后旧总线数据不可信，必须清空（spec §5.4）");
    }

    [Fact]
    public void Channel_Switch_Clears_Buffer_Even_After_Card_Left_Trend_Kind()
    {
        // 卡从趋势切走时缓冲仍留着旧样本；切回趋势前若换了通道，旧总线数据不得复活。
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        h.PushBaseline(new byte[8]);
        h.Vm.RefreshFeedback();
        card.UserControlKind = BenchControlKind.Gauge;
        card.TrendBuffer.Count.Should().BeGreaterThan(0, "前提：切走形态不会立刻丢缓冲");

        h.SwitchChannel();

        card.TrendBuffer.Count.Should().Be(0, "通道切换必须清掉所有卡的旧总线样本");
    }

    [Fact]
    public void Dbc_Reload_On_New_Channel_Still_Clears_Trend_Buffers()
    {
        using var harness = new BenchPanelHarness();
        var card = harness.AddMonitorCard(BenchControlKind.Trend);
        harness.PushBaseline(new byte[8]);
        harness.Vm.RefreshFeedback();
        card.TrendBuffer.Count.Should().BeGreaterThan(0, "前置：已有样本");

        // 模拟「面板关着时切了通道并重载 DBC」：
        // Resubscribe 会把 _lastSubscribedChannel 改成新通道。
        harness.SendService.ActiveChannel = new StubChannel(new ChannelId(0x52));
        harness.Vm.HandleDbcLoaded(harness.Dbc.Current!);

        card.TrendBuffer.Count.Should().Be(0,
            "DBC 重载在另一条通道上，旧总线样本必须清掉（spec §5.4 第 5 条）");
    }

    [Fact]
    public void Sampling_Advances_Latest_Timestamp_Even_When_Stale()
    {
        using var h = new BenchPanelHarness();
        var card = h.AddMonitorCard(BenchControlKind.Trend);
        h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });

        h.Vm.RefreshFeedback();
        var firstLatest = LatestTimestamp(card);

        h.Advance(1000);                              // 时间推进 1s，快照仍在
        h.Vm.RefreshFeedback();
        var secondLatest = LatestTimestamp(card);
        secondLatest.Should().BeGreaterThan(firstLatest,
            "每拍采样必须推进 latest，Task 7 的时间窗锚点依赖它");

        h.Advance(5000);                              // 快照变 stale，仍无新帧
        h.Vm.RefreshFeedback();
        var staleLatest = LatestTimestamp(card);
        staleLatest.Should().BeGreaterThan(secondLatest,
            "停更期间 latest 必须继续推进，否则趋势时间窗停在旧时刻");
        LastSample(card).HasValue.Should().BeFalse("停更样本必须记缺口");

        h.DropFrameSnapshot();                        // 快照也没了
        h.Advance(1000);
        h.Vm.RefreshFeedback();
        LatestTimestamp(card).Should().BeGreaterThan(staleLatest,
            "快照缺失期间 latest 同样必须推进");
    }

    private static BenchTrendSample LastSample(BenchCardViewModel card)
    {
        var samples = new BenchTrendSample[card.TrendBuffer.Count];
        card.TrendBuffer.CopyTo(samples);
        return samples[^1];
    }

    private static long LatestTimestamp(BenchCardViewModel card)
    {
        var samples = new BenchTrendSample[card.TrendBuffer.Count];
        card.TrendBuffer.CopyTo(samples);
        return samples[^1].TimestampMs;
    }

    // ---- 逐信号独立采样（phase2 §4.2）----

    private static BenchTrendSample ReadLast(BenchTrendBuffer buffer)
    {
        var span = new BenchTrendSample[buffer.Count];
        buffer.CopyTo(span);
        return span[^1];
    }

    [Fact]
    public void Main_Signal_Gaps_When_Its_Branch_Is_Inactive_But_Overlay_Still_Samples()
    {
        // spec §4.2 的核心修正：主信号因分支未激活而缺口时，属于激活分支的叠加线仍要采样。
        // MuxMessage：分支 1 激活 MuxA，分支 3 激活 MuxB。
        // 主信号选 MuxA（分支 1），叠加选 MuxB（分支 3）；推送分支 3 → 主信号缺口、叠加线有效。
        using var h = new BenchPanelHarness();
        var card = h.AddTrendCardWithOverlay("MuxA", "MuxB");
        h.PushMuxBaseline(mode: 3);

        h.Vm.RefreshFeedback();

        card.TrendBuffers[0].Count.Should().Be(1);
        card.TrendBuffers[1].Count.Should().Be(1, "叠加线必须也采样，哪怕它写的是缺口");
        var main = ReadLast(card.TrendBuffers[0]);
        var overlay = ReadLast(card.TrendBuffers[1]);
        main.HasValue.Should().BeFalse("MuxA 属于分支 1，当前是分支 3，必须记缺口");
        overlay.HasValue.Should().BeTrue("MuxB 属于激活的分支 3，必须照常采样");
    }

    [Fact]
    public void Overlay_Gaps_When_Its_Own_Branch_Is_Inactive()
    {
        // 反方向：主信号在激活分支上有效，叠加线不在 → 只有叠加线缺口。
        // 这两条合起来才证明「逐线独立判定」而不是「谁的状态传染谁」。
        using var h = new BenchPanelHarness();
        var card = h.AddTrendCardWithOverlay("MuxA", "MuxB");
        h.PushMuxBaseline(mode: 1);

        h.Vm.RefreshFeedback();

        ReadLast(card.TrendBuffers[0]).HasValue.Should().BeTrue("MuxA 属于激活的分支 1");
        ReadLast(card.TrendBuffers[1]).HasValue.Should().BeFalse(
            "MuxB 属于分支 3，未激活，必须记缺口而不是沿用主信号的状态");
    }

    [Fact]
    public void Overlay_Line_Samples_When_Main_Signal_Is_Undecodable()
    {
        // 主信号位越界（不可解码），叠加信号正常：主信号写缺口，叠加线照常采样。
        using var h = new BenchPanelHarness();
        var card = h.AddTrendCardWithOverlay("SOC", "Fault");
        h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });
        card.TrendBuffers[0].Clear();
        card.TrendBuffers[1].Clear();

        // 把主信号改成越界（StartBit 超出 8 字节）再重载。
        h.ReloadDbcWithSignalShift("SOC", startBit: 64);
        h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });
        h.Vm.RefreshFeedback();

        ReadLast(card.TrendBuffers[0]).HasValue.Should().BeFalse("越界的主信号必须记缺口");
        ReadLast(card.TrendBuffers[1]).HasValue.Should().BeTrue("叠加信号不受主信号越界影响");
    }

    [Fact]
    public void Stale_Frame_Makes_All_Lines_Gap()
    {
        using var h = new BenchPanelHarness();
        var card = h.AddTrendCardWithOverlay("SOC", "Fault");
        h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });
        h.Vm.RefreshFeedback();
        card.TrendBuffers[0].Clear();
        card.TrendBuffers[1].Clear();

        h.Advance(10_000);   // 远超停更阈值
        h.Vm.RefreshFeedback();

        ReadLast(card.TrendBuffers[0]).HasValue.Should().BeFalse("停更时全部线都不可信");
        ReadLast(card.TrendBuffers[1]).HasValue.Should().BeFalse();
    }
}
