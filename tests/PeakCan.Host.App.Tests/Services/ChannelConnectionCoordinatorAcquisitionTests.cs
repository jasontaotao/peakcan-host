using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core;
using PeakCan.Host.Infrastructure.Channel;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

/// <summary>
/// batch 3 Task 3：重连成功后自动打开采集门（子 spec §11.5 恢复触发点之二）。
/// 门关着时读循环照常跑、帧照常到，只是被应用层挡掉——没有任何异常可抓，
/// 所以必须有测试钉住「连接成功就开门、连接失败不开门」。
/// </summary>
public class ChannelConnectionCoordinatorAcquisitionTests
{
    // 最小 fake：连接成功。照抄 SecOc 测试里的 FakeCanChannel（那里是 private，跨类不可复用）。
    // FrameReceived / ReadLoopError 声明但从不触发，必须 pragma 抑制 CS0067——
    // 本仓库 TreatWarningsAsErrors=true。
    private sealed class FakeCanChannel : ICanChannel
    {
        public ChannelId Id { get; }
        public bool IsConnected { get; private set; }
#pragma warning disable CS0067
        public event Action<CanFrame>? FrameReceived;
#pragma warning disable CS0067
        public event Action<ReadLoopError>? ReadLoopError;
#pragma warning restore CS0067
#pragma warning restore CS0067

        public FakeCanChannel(ChannelId id) => Id = id;

        public Task<Result<Unit>> ConnectAsync(BaudRate baud, bool fd, CancellationToken ct = default)
        {
            IsConnected = true;
            return Task.FromResult(Result<Unit>.Ok(default));
        }

        public Task DisconnectAsync(CancellationToken ct = default)
        {
            IsConnected = false;
            return Task.CompletedTask;
        }

        public ValueTask<Result<Unit>> WriteAsync(CanFrame frame, CancellationToken ct = default)
            => ValueTask.FromResult(Result<Unit>.Ok(default));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // 连接必然失败的 fake：用于负向用例（全失败时不得开门）。
    private sealed class FailingCanChannel : ICanChannel
    {
        public ChannelId Id { get; }
        public bool IsConnected => false;
#pragma warning disable CS0067
        public event Action<CanFrame>? FrameReceived;
#pragma warning disable CS0067
        public event Action<ReadLoopError>? ReadLoopError;
#pragma warning restore CS0067
#pragma warning restore CS0067

        public FailingCanChannel(ChannelId id) => Id = id;

        public Task<Result<Unit>> ConnectAsync(BaudRate baud, bool fd, CancellationToken ct = default)
            => Task.FromResult(Result<Unit>.Fail(ErrorCode.HardwareNotAvailable, "test: connect refused"));

        public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;

        public ValueTask<Result<Unit>> WriteAsync(CanFrame frame, CancellationToken ct = default)
            => ValueTask.FromResult(Result<Unit>.Fail(ErrorCode.HardwareNotAvailable, "test: not connected"));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static (ChannelConnectionCoordinator, ChannelRouter, IChannelFactory) NewCoordinator()
    {
        var router = new ChannelRouter(NullLogger<ChannelRouter>.Instance);
        var factory = Substitute.For<IChannelFactory>();
        factory.Create(Arg.Any<ChannelId>()).Returns(_ => new FakeCanChannel(ChannelId.None));
        var coordinator = new ChannelConnectionCoordinator(
            factory, router, new SendService(NullLogger<SendService>.Instance));
        return (coordinator, router, factory);
    }

    private static ConnectionConfig SingleChannelConfig() => new(
        new ChannelInfo(0x51, "PCAN_USBBUS1"), BaudRate.CanFd1Mbps, IsFd: true);

    [Fact]
    public async Task Reconnect_Reopens_Acquisition_Gate()
    {
        // 场景：用户按过全局 Stop（门已关），随后断开再连接。
        // 门若不自动打开，Trace 会永久冻结——没有异常，只有「表格不再动」。
        var (coordinator, router, _) = NewCoordinator();
        router.CloseAcquisition();
        router.IsAcquisitionOpen.Should().BeFalse();

        await coordinator.ConnectAllAsync([SingleChannelConfig()]);

        router.IsAcquisitionOpen.Should().BeTrue(
            "重连是三个恢复触发点之一（子 spec §11.5）；漏了它，Stop 之后 Trace 永久冻结");
    }

    [Fact]
    public async Task Failed_Connect_Does_Not_Open_Acquisition_Gate()
    {
        // 连接全失败时不该开门：门开着会让 Trace 以为有数据在流，
        // 而实际上一帧都不会到。用户看到「采集中」却什么都没有。
        var (coordinator, router, factory) = NewCoordinator();
        factory.Create(Arg.Any<ChannelId>()).Returns(_ => new FailingCanChannel(ChannelId.None));
        router.CloseAcquisition();

        await coordinator.ConnectAllAsync([SingleChannelConfig()]);

        router.IsAcquisitionOpen.Should().BeFalse(
            "一路都没连上，开门只会让 UI 显示「采集中」而实际无数据");
    }
}
