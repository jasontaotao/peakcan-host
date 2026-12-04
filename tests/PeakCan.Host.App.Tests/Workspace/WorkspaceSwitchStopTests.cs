using FluentAssertions;
using NSubstitute;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 工作区切换前的停止契约（9a Task 14 终审修复）：唯一实现是全局测量协调器的
/// 参与者清单；取消/失败/部分停止都必须中止切换，且不再弹第二个确认框。
/// </summary>
public sealed class WorkspaceSwitchStopTests
{
    private static (AppShellViewModel Vm, GlobalMeasurementCoordinator Measurement)
        NewVm(params IMeasurementParticipant[] participants)
    {
        var measurement = new GlobalMeasurementCoordinator(participants, null, null);
        return (AppShellViewModelTests.NewVm(measurementCoordinator: measurement), measurement);
    }

    [Fact]
    public async Task Stop_Uses_Every_Participant_And_Succeeds_When_All_Stopped()
    {
        var first = new FakeParticipant("send.cyclic", "裸帧周期发送");
        var second = new FakeParticipant("replay", "回放");
        var third = new FakeParticipant("uds.testerpresent", "TesterPresent 保活");
        var (vm, _) = NewVm(first, second, third);

        await vm.StopAllForWorkspaceSwitchAsync(CancellationToken.None);

        first.StopCalls.Should().Be(1);
        second.StopCalls.Should().Be(1);
        third.StopCalls.Should().Be(1,
            "参与者清单包含 DBC/J1939、回放、TesterPresent、HIL 试运行等全部领域");
    }

    [Fact]
    public async Task Stop_Does_Not_Show_A_Second_Confirmation_Dialog()
    {
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.ShowAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<System.Windows.Window?>())
            .Returns(System.Windows.MessageBoxResult.No);
        var participant = new FakeParticipant("send.cyclic", "裸帧周期发送");
        var measurement = new GlobalMeasurementCoordinator([participant], prompt, null);
        var vm = AppShellViewModelTests.NewVm(measurementCoordinator: measurement);

        await vm.StopAllForWorkspaceSwitchAsync(CancellationToken.None);

        participant.StopCalls.Should().Be(1);
        _ = prompt.DidNotReceiveWithAnyArgs().ShowAsync(default!, default!, default);
    }

    [Theory]
    [InlineData(StopStatus.Failed)]
    [InlineData(StopStatus.PartiallyStopped)]
    public async Task Stop_Aborts_On_Failed_Or_PartiallyStopped(StopStatus status)
    {
        var participant = new FakeParticipant("hil.run", "HIL 运行") { Status = status };
        var (vm, _) = NewVm(participant);

        var act = () => vm.StopAllForWorkspaceSwitchAsync(CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Message.Should().Contain("HIL 运行");
        thrown.Which.Message.Should().Contain("停止当前任务未完成");
        participant.StopCalls.Should().Be(1);
    }

    [Fact]
    public async Task Stop_Aborts_When_Token_Already_Cancelled_Without_Stopping()
    {
        var participant = new FakeParticipant("script", "脚本");
        var (vm, _) = NewVm(participant);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => vm.StopAllForWorkspaceSwitchAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        participant.StopCalls.Should().Be(0);
    }

    [Fact]
    public async Task Stop_Rejected_While_Measurement_Is_Busy()
    {
        // StartAsync 卡在参与者上，使协调器保持 Busy；切换必须拒绝而不是并发 Stop。
        var gate = new TaskCompletionSource<StartOutcome?>();
        var participant = new FakeParticipant("script", "脚本") { StartGate = gate };
        var (vm, measurement) = NewVm(participant);
        var starting = measurement.StartAsync(CancellationToken.None);
        try
        {
            var act = () => vm.StopAllForWorkspaceSwitchAsync(CancellationToken.None);

            var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
            thrown.Which.Message.Should().Contain("全局测量操作正在进行");
            participant.StopCalls.Should().Be(0);
        }
        finally
        {
            gate.SetResult(null);
            await starting;
        }
    }

    private sealed class FakeParticipant(string id, string name) : IMeasurementParticipant
    {
        public string ParticipantId { get; } = id;

        public string DisplayName { get; } = name;

        public int StopOrder => 1;

        public bool IsActive { get; private set; } = true;

        public bool HasResidualAfterStop => false;

        public string? StopConfirmation => null;

        public StopStatus Status { get; init; } = StopStatus.Stopped;

        public TaskCompletionSource<StartOutcome?>? StartGate { get; init; }

        public int StopCalls { get; private set; }

        public event EventHandler? ActiveChanged;

        public Task<StopOutcome> StopAsync(CancellationToken ct)
        {
            StopCalls++;
            IsActive = false;
            ActiveChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(new StopOutcome(
                ParticipantId, DisplayName, Status,
                Status == StopStatus.Stopped ? null : "任务仍在收尾"));
        }

        public Task<StartOutcome?> StartAsync(CancellationToken ct)
            => StartGate?.Task ?? Task.FromResult<StartOutcome?>(null);
    }
}
