using FluentAssertions;
using PeakCan.Host.App.Services.Measurement;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

public class GlobalMeasurementCoordinatorTests
{
    [Fact]
    public void State_Is_Stopped_When_No_Participant_Is_Active()
    {
        var c = new GlobalMeasurementCoordinator([new FakeParticipant("a")], null, null);
        c.State.Should().Be(MeasurementState.Stopped);
    }

    [Fact]
    public void State_Becomes_Running_When_Any_Participant_Becomes_Active()
    {
        var p = new FakeParticipant("a");
        var c = new GlobalMeasurementCoordinator([p], null, null);
        var raised = 0;
        c.StateChanged += (_, _) => raised++;

        p.SetActive(true);

        c.State.Should().Be(MeasurementState.Running,
            "协调器必须订阅参与者的 ActiveChanged 刷新状态，不靠轮询（子 spec §11.8）");
        raised.Should().BeGreaterThan(0);
    }

    [Fact]
    public void ActiveParticipantNames_List_Only_Active_Ones_In_StopOrder()
    {
        var a = new FakeParticipant("later", stopOrder: 5);
        var b = new FakeParticipant("earlier", stopOrder: 1);
        var c = new GlobalMeasurementCoordinator([a, b], null, null);
        a.SetActive(true);
        b.SetActive(true);

        c.ActiveParticipantNames.Should().Equal(["earlier", "later"],
            "在跑任务按停止顺序列出，用户才知道 Stop 会先动谁");
    }

    [Fact]
    public async Task MeasurementParticipant_Reports_PartiallyStopped_When_It_Has_Residual()
    {
        var p = new MeasurementParticipant(
            "acquisition.can", "CAN 采集", stopOrder: 4,
            isActive: () => true,
            stop: _ => Task.CompletedTask,
            hasResidualAfterStop: true);

        var outcome = await p.StopAsync(CancellationToken.None);

        outcome.Status.Should().Be(StopStatus.PartiallyStopped,
            "有残余的领域不得报「已停止」——CAN 门关了但硬件仍连接");
    }

    [Fact]
    public async Task MeasurementParticipant_Reports_Failed_When_Stop_Throws()
    {
        var p = new MeasurementParticipant(
            "x", "X", stopOrder: 1,
            isActive: () => true,
            stop: _ => throw new InvalidOperationException("boom"));

        var outcome = await p.StopAsync(CancellationToken.None);

        outcome.Status.Should().Be(StopStatus.Failed);
        outcome.Detail.Should().Contain("boom", "失败原因必须带给用户，不得吞掉");
    }

    // ---- M3：Faulted 不得被参与者状态变化悄悄抹掉 ----

    [Fact]
    public async Task Faulted_Survives_A_Participant_Going_Active()
    {
        // 故障态是「用户必须看到的」：Start 抛过异常、Stop 有失败项。
        // 若任何参与者一翻转就 RecomputeState，Faulted 会被盖成 Running/Stopped，
        // 用户永远不知道出过故障。
        var boom = new FakeParticipant("boom");
        boom.StartBehavior = () => throw new InvalidOperationException("爆炸");
        var other = new FakeParticipant("other");
        // 不参与 Start（返回 null），保持 inactive——否则 StartAsync 里就被置为
        // active 了，后面的 SetActive(true) 变成 no-op，不触发 ActiveChanged，
        // 这条用例就测不到「翻转时抹掉故障态」。
        other.StartBehavior = () => Task.FromResult<StartOutcome?>(null);
        var c = new GlobalMeasurementCoordinator([boom, other], null, null);

        await c.StartAsync(CancellationToken.None);
        c.State.Should().Be(MeasurementState.Faulted, "前置条件：启动抛异常进了故障态");
        other.IsActive.Should().BeFalse("前置条件：other 此时不活动");

        other.SetActive(true);

        c.State.Should().Be(MeasurementState.Faulted,
            "参与者状态变化不得抹掉故障态（M3）");
    }

    [Fact]
    public async Task Faulted_Survives_A_Participant_Going_Inactive()
    {
        var boom = new FakeParticipant("boom");
        boom.StartBehavior = () => throw new InvalidOperationException("爆炸");
        var other = new FakeParticipant("other");
        other.SetActive(true);
        var c = new GlobalMeasurementCoordinator([boom, other], null, null);

        await c.StartAsync(CancellationToken.None);
        c.State.Should().Be(MeasurementState.Faulted);

        other.SetActive(false);

        c.State.Should().Be(MeasurementState.Faulted,
            "参与者停了也不得抹掉故障态（M3）");
    }

    [Fact]
    public async Task Faulted_Is_Cleared_By_The_Next_Successful_Start()
    {
        // 故障态必须有出口，否则一旦出错就永久卡住。
        // 出口是「用户主动再按一次 Start」——成功则清故障。
        var boom = new FakeParticipant("boom");
        boom.StartBehavior = () => throw new InvalidOperationException("爆炸");
        var c = new GlobalMeasurementCoordinator([boom], null, null);
        await c.StartAsync(CancellationToken.None);
        c.State.Should().Be(MeasurementState.Faulted);

        boom.StartBehavior = null;   // 这次成功
        await c.StartAsync(CancellationToken.None);

        c.State.Should().Be(MeasurementState.Running,
            "下一次成功的 Start 必须清掉故障态，否则用户被永久卡在「有任务失败」");
    }

    [Fact]
    public async Task ClearFault_Restores_The_Derived_State()
    {
        // 显式清除入口：用户看到「有任务失败」后手动确认过。
        var boom = new FakeParticipant("boom");
        boom.StartBehavior = () => throw new InvalidOperationException("爆炸");
        var c = new GlobalMeasurementCoordinator([boom], null, null);
        await c.StartAsync(CancellationToken.None);
        c.State.Should().Be(MeasurementState.Faulted);

        c.ClearFault();

        c.State.Should().Be(MeasurementState.Stopped,
            "清除故障后回到由参与者真值推导的状态");
    }

    [Fact]
    public void ClearFault_Is_A_NoOp_When_Not_Faulted()
    {
        var p = new FakeParticipant("a");
        p.SetActive(true);
        var c = new GlobalMeasurementCoordinator([p], null, null);

        c.ClearFault();

        c.State.Should().Be(MeasurementState.Running, "非故障态下清除不得改状态");
    }
}
