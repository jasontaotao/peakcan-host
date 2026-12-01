using FluentAssertions;
using PeakCan.Host.App.Services.Measurement;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

public class GlobalMeasurementCoordinatorStartTests
{
    [Fact]
    public async Task Start_Runs_Xcp_Before_Record()
    {
        // §6.2 原文：先 XCP 采集、后记录。
        var trace = new List<string>();
        var xcp = new FakeParticipant("xcp.acquisition", stopOrder: 3);
        xcp.StartBehavior = () => { trace.Add("xcp"); return Task.FromResult<StartOutcome?>(
            new StartOutcome("xcp.acquisition", "XCP 采集", true, null)); };
        var rec = new FakeParticipant("record", stopOrder: 5);
        rec.StartBehavior = () => { trace.Add("record"); return Task.FromResult<StartOutcome?>(
            new StartOutcome("record", "记录", true, null)); };

        var c = new GlobalMeasurementCoordinator([xcp, rec], null, null);
        await c.StartAsync(CancellationToken.None);

        trace.Should().Equal(["xcp", "record"]);
    }

    [Fact]
    public async Task Start_Skips_Participants_That_Return_Null()
    {
        var noop = new FakeParticipant("noop");
        noop.StartBehavior = () => Task.FromResult<StartOutcome?>(null);
        var c = new GlobalMeasurementCoordinator([noop], null, null);

        var report = await c.StartAsync(CancellationToken.None);

        report.Outcomes.Should().BeEmpty("不参与 Start 的领域不产生 StartOutcome（§11.7）");
    }

    [Fact]
    public async Task Start_Reports_Refused_Participants()
    {
        var refused = new FakeParticipant("x");
        refused.StartBehavior = () => Task.FromResult<StartOutcome?>(
            new StartOutcome("x", "X", false, "采集配置无效"));
        var c = new GlobalMeasurementCoordinator([refused], null, null);

        var report = await c.StartAsync(CancellationToken.None);

        report.Outcomes.Single().Succeeded.Should().BeFalse();
        report.Summary.Should().Contain("采集配置无效");
    }

    [Fact]
    public async Task Start_Continues_After_A_Participant_Throws()
    {
        var bad = new FakeParticipant("bad");
        bad.StartBehavior = () => throw new InvalidOperationException("boom");
        var after = new FakeParticipant("after");
        var c = new GlobalMeasurementCoordinator([bad, after], null, null);

        var report = await c.StartAsync(CancellationToken.None);

        after.StartCalls.Should().Be(1, "一个领域启动抛异常不得让其余领域漏启动");
        report.Outcomes.Should().Contain(o => o.ParticipantId == "bad" && !o.Succeeded);
    }

    [Fact]
    public async Task Refused_Participant_Does_Not_Fault_The_State()
    {
        // 「该领域没配置所以没启动」不是故障。用户只做 CAN、没配 A2L 时
        // 不该每次按全局 Start 都看到「有任务失败」。
        var refused = new FakeParticipant("x");
        refused.StartBehavior = () => Task.FromResult<StartOutcome?>(
            new StartOutcome("x", "X", false, "未配置"));
        var c = new GlobalMeasurementCoordinator([refused], null, null);

        await c.StartAsync(CancellationToken.None);

        c.State.Should().NotBe(MeasurementState.Faulted,
            "未配置不是故障；报 Faulted 会让用户以为出错了");
    }

    [Fact]
    public async Task Thrown_Start_Keeps_Faulted_State()
    {
        // 故障态必须留住：若 finally 里紧跟 RecomputeState，它会用参与者真值
        // 把 Faulted 盖成 Stopped/Running，用户根本看不到「有任务失败」。
        var boom = new FakeParticipant("boom");
        boom.StartBehavior = () => throw new InvalidOperationException("爆炸");
        var c = new GlobalMeasurementCoordinator([boom], null, null);

        await c.StartAsync(CancellationToken.None);

        c.State.Should().Be(MeasurementState.Faulted,
            "启动抛异常是故障，状态不得被参与者真值覆盖掉");
    }

    [Fact]
    public async Task Stop_Is_Rejected_While_Start_Is_Running()
    {
        // 两个 AsyncRelayCommand 各自只阻止自身重入，挡不住 Start 未完成时按 Stop。
        // 那会让 Stop 关掉门、Start 的后续再打开——用户看到「Stop 之后还在采集」。
        var gate = new TaskCompletionSource();
        var slow = new FakeParticipant("slow");
        slow.StartBehavior = async () => { await gate.Task; return null; };
        var victim = new FakeParticipant("victim");
        victim.SetActive(true);

        var c = new GlobalMeasurementCoordinator([slow, victim], null, null);

        var startTask = c.StartAsync(CancellationToken.None);
        await Task.Delay(20);   // 让 Start 进入并卡在 slow 上

        var stopReport = await c.StopAsync(null, CancellationToken.None);

        stopReport.IsEmpty.Should().BeTrue("Start 正在跑时 Stop 必须被拒绝");
        victim.StopCalls.Should().Be(0, "被拒绝的 Stop 不得产生任何副作用");

        gate.SetResult();
        await startTask;
    }

    [Fact]
    public async Task State_Ends_Running_After_A_Successful_Start()
    {
        var p = new FakeParticipant("a");
        var c = new GlobalMeasurementCoordinator([p], null, null);

        await c.StartAsync(CancellationToken.None);

        c.State.Should().Be(MeasurementState.Running);
    }
}
