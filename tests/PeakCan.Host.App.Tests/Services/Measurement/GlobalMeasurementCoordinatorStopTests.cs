using FluentAssertions;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Services.Trace;
using System.Windows;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

public class GlobalMeasurementCoordinatorStopTests
{
    /// <summary>可控的确认框：记录调用次数与内容，返回预设结果。</summary>
    private sealed class FakePrompt : IMessageBoxPrompt
    {
        public MessageBoxResult Result { get; set; } = MessageBoxResult.Yes;
        public int Calls { get; private set; }
        public string LastMessage { get; private set; } = "";

        public Task<MessageBoxResult> ShowAsync(string title, string message, Window? owner)
        {
            Calls++;
            LastMessage = message;
            return Task.FromResult(Result);
        }

        public Task<MessageBoxResult> ShowInformationAsync(string title, string message, Window? owner)
            => Task.FromResult(MessageBoxResult.OK);

        // 接口第三个成员：同步确认，供 Window.Closing 这类不能 await 的路径用。
        public bool Confirm(string title, string message, Window? owner)
            => Result == MessageBoxResult.Yes;
    }

    private static GlobalMeasurementCoordinator NewCoordinator(
        IEnumerable<IMeasurementParticipant> participants, FakePrompt? prompt = null)
        => new(participants, prompt, null);

    [Fact]
    public async Task Stop_With_Empty_Plan_Returns_Success_Without_Prompt()
    {
        var p = new FakeParticipant("a");
        var prompt = new FakePrompt();
        var c = NewCoordinator([p], prompt);

        var report = await c.StopAsync(null, CancellationToken.None);   // p 不 active，计划为空

        prompt.Calls.Should().Be(0, "空计划直接成功，不弹框（幂等，§11.6）");
        p.StopCalls.Should().Be(0);
        report.IsEmpty.Should().BeTrue();
        c.State.Should().Be(MeasurementState.Stopped);
    }

    [Fact]
    public async Task Partially_Stopped_Participant_Releases_Busy_And_Keeps_Running_State()
    {
        var stillActive = true;
        var p = new MeasurementParticipant(
            "async", "异步任务", stopOrder: 1,
            isActive: () => stillActive,
            stop: _ => Task.CompletedTask,
            recheckActiveAfterStop: true);
        var c = NewCoordinator([p], new FakePrompt());

        var report = await c.StopAsync(null, CancellationToken.None);

        report.Outcomes.Should().ContainSingle().Which.Status
            .Should().Be(StopStatus.PartiallyStopped);
        report.Summary.Should().Contain("部分停止");
        c.IsBusy.Should().BeFalse("部分停止也必须释放 busy");
        c.State.Should().Be(MeasurementState.Running,
            "任务仍在收尾，宏观状态不得谎报 Stopped/Faulted");
    }

    [Fact]
    public async Task Second_Stop_After_A_Real_Stop_Is_Idempotent()
    {
        // M5：原用例名叫 Second_Stop，实际只跑了一次 Stop（计划本来就空），
        // 没验证「重复 Stop」这个 spec 明文要求（§13.2#10）。
        var p = new FakeParticipant("a");
        p.SetActive(true);
        var prompt = new FakePrompt();
        var c = NewCoordinator([p], prompt);

        var first = await c.StopAsync(null, CancellationToken.None);
        var second = await c.StopAsync(null, CancellationToken.None);

        first.Outcomes.Should().ContainSingle("第一次确实停了 1 项");
        second.IsEmpty.Should().BeTrue("第二次计划为空，直接成功");
        prompt.Calls.Should().Be(1, "第二次不弹框（幂等）");
        p.StopCalls.Should().Be(1, "同一个参与者不得被停两次");
    }

    [Fact]
    public async Task Cancelling_The_Confirmation_Leaves_Everything_Running()
    {
        var p = new FakeParticipant("a");
        p.SetActive(true);
        var prompt = new FakePrompt { Result = MessageBoxResult.No };
        var c = NewCoordinator([p], prompt);

        var report = await c.StopAsync(null, CancellationToken.None);

        prompt.Calls.Should().Be(1);
        p.StopCalls.Should().Be(0, "用户取消 → 不调任何 StopAsync，零副作用（§13.2#10）");
        p.IsActive.Should().BeTrue("状态不得改动");
        report.IsEmpty.Should().BeTrue();
        c.State.Should().NotBe(MeasurementState.Stopping,
            "取消后不得停在「停止中」——那是卡死状态");
        c.State.Should().Be(MeasurementState.Running,
            "参与者仍在跑，宏观状态必须如实反映 Running（M5：原用例漏断言）");
    }

    [Fact]
    public async Task Cancelling_The_Confirmation_Says_It_Was_Cancelled_Not_That_Nothing_To_Stop()
    {
        // M1：取消后状态栏原来说「没有需要停止的任务」——实际有任务，只是用户取消了。
        // 用户看到这句会以为按钮坏了（明明在跑却说没任务）。
        var p = new FakeParticipant("a");
        p.SetActive(true);
        var c = NewCoordinator([p], new FakePrompt { Result = MessageBoxResult.No });

        var report = await c.StopAsync(null, CancellationToken.None);

        report.Summary.Should().NotContain("没有需要停止的任务",
            "有任务在跑却被取消，说「没有需要停止的任务」是假话（M1）");
        report.Summary.Should().Contain("取消",
            "必须明说用户取消了停止");
    }

    [Fact]
    public async Task Stop_Executes_Participants_In_StopOrder()
    {
        var late = new FakeParticipant("late", stopOrder: 5);
        var early = new FakeParticipant("early", stopOrder: 1);
        late.SetActive(true);
        early.SetActive(true);

        // 用 ActiveChanged 观察执行顺序不够——直接看汇总里的顺序。
        var c = NewCoordinator([late, early], new FakePrompt());
        var report = await c.StopAsync(null, CancellationToken.None);

        report.Outcomes.Select(o => o.ParticipantId).Should().Equal(["early", "late"],
            "汇总必须按停止顺序，用户才知道先停的谁");
        early.StopCalls.Should().Be(1);
        late.StopCalls.Should().Be(1);
    }

    [Fact]
    public async Task Partial_And_Failed_Are_Reported_Separately_Never_Merged_Into_Stopped()
    {
        var ok = new FakeParticipant("ok");
        var partial = new FakeParticipant("partial", residual: true);
        var bad = new FakeParticipant("bad") { ThrowOnStop = true };
        ok.SetActive(true);
        partial.SetActive(true);
        bad.SetActive(true);
        var c = NewCoordinator([ok, partial, bad], new FakePrompt());

        var report = await c.StopAsync(null, CancellationToken.None);

        report.Outcomes.Single(o => o.ParticipantId == "ok").Status.Should().Be(StopStatus.Stopped);
        report.Outcomes.Single(o => o.ParticipantId == "partial").Status.Should().Be(StopStatus.PartiallyStopped);
        report.Outcomes.Single(o => o.ParticipantId == "bad").Status.Should().Be(StopStatus.Failed);

        report.Summary.Should().Contain("部分停止");
        report.Summary.Should().Contain("失败");
        report.Summary.Should().NotContain("全部已停止",
            "存在部分停止或失败时，不得说「全部已停止」");
    }

    [Fact]
    public async Task Stop_Continues_After_A_Participant_Fails()
    {
        var bad = new FakeParticipant("bad") { ThrowOnStop = true };
        var after = new FakeParticipant("after", stopOrder: 5);
        bad.SetActive(true);
        after.SetActive(true);
        var c = NewCoordinator([bad, after], new FakePrompt());

        await c.StopAsync(null, CancellationToken.None);

        after.StopCalls.Should().Be(1, "一个领域停失败不得让其余领域漏停");
    }

    [Fact]
    public async Task Confirmation_Message_Lists_Tasks_And_Flash_Warning()
    {
        var p = new FakeParticipant("a", confirmation: "刷写进行中，将调用现有安全停止流程");
        p.SetActive(true);
        var prompt = new FakePrompt();
        var c = NewCoordinator([p], prompt);

        await c.StopAsync(null, CancellationToken.None);

        prompt.LastMessage.Should().Contain("a");
        prompt.LastMessage.Should().Contain("刷写进行中");
    }

    [Fact]
    public async Task State_Ends_Stopped_After_A_Successful_Stop()
    {
        var p = new FakeParticipant("a");
        p.SetActive(true);
        var c = NewCoordinator([p], new FakePrompt());

        await c.StopAsync(null, CancellationToken.None);

        c.State.Should().Be(MeasurementState.Stopped);
    }

    // ---- 总 spec §6.3：Stop 期间禁止新的写请求 ----

    [Fact]
    public async Task Stop_Closes_The_Write_Gate_During_Execution_And_Reopens_After()
    {
        var gate = new WriteGate();
        var closedDuringStop = new List<bool>();
        var p = new FakeParticipant("a");
        p.SetActive(true);
        // 参与者的 StopAsync 里观测闸门状态。注意断言的是 IsClosed 而不是
        // AllowsWrite：参与者自己的 StopAsync 正处在 Suspend 豁免窗口内，
        // AllowsWrite 当然为 true。真正要证明的是「闸门已关闭」这个状态——
        // 它使任何不在豁免窗口内的新写请求被拒绝（见 SendServiceTests）。
        p.StopObserver = () => closedDuringStop.Add(gate.IsClosed);
        var c = new GlobalMeasurementCoordinator([p], new FakePrompt(), null, gate);

        await c.StopAsync(null, CancellationToken.None);

        closedDuringStop.Should().Equal([true],
            "Stop 执行期间闸门必须关闭，新写请求被拒绝（§6.3）");
        gate.AllowsWrite.Should().BeTrue("Stop 完成后必须恢复写，否则用户再也发不出帧");
    }

    [Fact]
    public async Task Cancelling_The_Confirmation_Leaves_The_Write_Gate_Open()
    {
        // 用户取消 → 零副作用，闸门不得留在关闭状态。
        var gate = new WriteGate();
        var p = new FakeParticipant("a");
        p.SetActive(true);
        var c = new GlobalMeasurementCoordinator(
            [p], new FakePrompt { Result = MessageBoxResult.No }, null, gate);

        await c.StopAsync(null, CancellationToken.None);

        gate.AllowsWrite.Should().BeTrue("取消 Stop 后不得把用户锁在「不能写」的状态里");
    }

    [Fact]
    public async Task Empty_Stop_Plan_Does_Not_Touch_The_Write_Gate()
    {
        var gate = new WriteGate();
        var c = new GlobalMeasurementCoordinator(
            [new FakeParticipant("a")], new FakePrompt(), null, gate);

        await c.StopAsync(null, CancellationToken.None);

        gate.AllowsWrite.Should().BeTrue("没有要停的任务时不该碰闸门");
    }

    [Fact]
    public async Task Stop_Leaves_The_Write_Gate_Open_Even_When_A_Participant_Fails()
    {
        // 部分失败也不能把闸门永久关死——用户还要继续操作。
        var gate = new WriteGate();
        var bad = new FakeParticipant("bad") { ThrowOnStop = true };
        bad.SetActive(true);
        var c = new GlobalMeasurementCoordinator([bad], new FakePrompt(), null, gate);

        await c.StopAsync(null, CancellationToken.None);

        gate.AllowsWrite.Should().BeTrue("有参与者失败也必须恢复写，否则整机再也发不出帧");
    }
}
