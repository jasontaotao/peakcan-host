using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Infrastructure.Statistics;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

/// <summary>
/// 2026-12-17 多通道统计修复：连接/断开生命周期必须驱动
/// <see cref="BusStatisticsCollector"/> 的按通道配置与清理，
/// 否则混合波特率分母错、断开旧桶残留、重连累计不清零。
/// </summary>
public class ChannelConnectionCoordinatorStatsTests
{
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

    private sealed class ThrowingRegisterChannel : ICanChannel
    {
        public ChannelId Id { get; }
        public bool IsConnected { get; private set; }

        // RegisterChannel 订阅 FrameReceived 时抛异常，模拟“建桶后注册失败”。
        public event Action<CanFrame>? FrameReceived
        {
            add => throw new InvalidOperationException("test: subscribe failed");
            remove { }
        }

#pragma warning disable CS0067
        public event Action<ReadLoopError>? ReadLoopError;
#pragma warning restore CS0067

        public ThrowingRegisterChannel(ChannelId id) => Id = id;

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

    private static (ChannelConnectionCoordinator Coordinator, BusStatisticsCollector Stats)
        NewCoordinator()
    {
        var router = new ChannelRouter(NullLogger<ChannelRouter>.Instance);
        var stats = new BusStatisticsCollector();
        var factory = Substitute.For<IChannelFactory>();
        factory.Create(Arg.Any<ChannelId>())
            .Returns(ci => new FakeCanChannel(ci.Arg<ChannelId>()));
        var coordinator = new ChannelConnectionCoordinator(
            factory,
            router,
            new SendService(NullLogger<SendService>.Instance),
            busStats: stats);
        return (coordinator, stats);
    }

    private static ConnectionConfig Config(ChannelId channel, BaudRate baud, string name) =>
        new(new ChannelInfo(channel.Handle, name), baud, IsFd: false);

    private static CanFrame MakeFrame(ChannelId channel, byte dlc = 1) =>
        new(
            new CanId(0x100u, FrameFormat.Standard),
            new byte[dlc],
            FrameFlags.None,
            channel,
            default);

    [Fact]
    public async Task ConnectAllAsync_Configures_PerChannel_Bitrate_And_Does_Not_Overwrite_Previous_Channels()
    {
        var slow = new ChannelId(0x51);
        var fast = new ChannelId(0x52);
        var (coordinator, stats) = NewCoordinator();

        await coordinator.ConnectAllAsync(
        [
            Config(slow, BaudRate.Can125kbps, "bus-a"),
            Config(fast, BaudRate.Can1Mbps, "bus-b"),
        ]);
        for (int i = 0; i < 400; i++)
        {
            stats.OnFrame(MakeFrame(slow));
            stats.OnFrame(MakeFrame(fast));
        }

        var snaps = stats.SnapshotChannels();
        snaps.Single(x => x.Channel == slow).Statistics.BusLoadPercent
            .Should().BeApproximately(23.04, 1e-9, "125 kbps 通道分母必须保持 125000");
        snaps.Single(x => x.Channel == fast).Statistics.BusLoadPercent
            .Should().BeApproximately(2.88, 1e-9, "1 Mbps 通道分母必须保持 1000000，不能被后连覆盖");
    }

    [Fact]
    public async Task DisconnectAllAsync_Removes_Channel_Statistics()
    {
        var ch = new ChannelId(0x51);
        var (coordinator, stats) = NewCoordinator();
        await coordinator.ConnectAllAsync([Config(ch, BaudRate.Can500kbps, "bus-a")]);
        stats.OnFrame(MakeFrame(ch));

        await coordinator.DisconnectAllAsync();

        stats.SnapshotChannels().Should().BeEmpty("断开后统计列表不得残留已断开的通道");
    }

    [Fact]
    public async Task Reconnect_Resets_Channel_Statistics_And_Advances_Generation()
    {
        var ch = new ChannelId(0x51);
        var cfg = Config(ch, BaudRate.Can500kbps, "bus-a");
        var (coordinator, stats) = NewCoordinator();
        await coordinator.ConnectAllAsync([cfg]);
        for (int i = 0; i < 5; i++)
        {
            stats.OnFrame(MakeFrame(ch));
        }
        var before = stats.SnapshotChannels().Single();
        before.Statistics.TotalFrames.Should().Be(5);

        await coordinator.DisconnectAllAsync();
        await coordinator.ConnectAllAsync([cfg]);

        var afterConnect = stats.SnapshotChannels().Single();
        afterConnect.Generation.Should().BeGreaterThan(before.Generation);
        afterConnect.Statistics.TotalFrames.Should().Be(0, "重连后累计必须从零开始");

        stats.OnFrame(MakeFrame(ch));
        stats.SnapshotChannels().Single().Statistics.TotalFrames.Should().Be(1);
    }

    [Fact]
    public async Task PerSlotDisconnect_Removes_Channel_Statistics()
    {
        var ch = new ChannelId(0x51);
        var (coordinator, stats) = NewCoordinator();
        await coordinator.ConnectAllAsync([Config(ch, BaudRate.Can500kbps, "bus-a")]);
        stats.OnFrame(MakeFrame(ch));
        var row = coordinator.Connections.Single();

        await row.DisconnectCommand.ExecuteAsync(null);

        stats.SnapshotChannels().Should().BeEmpty("单项断开也必须清掉该通道的统计桶");
    }

    [Fact]
    public async Task Connect_CatchAfterStartChannel_Removes_Statistics_Bucket()
    {
        var ch = new ChannelId(0x51);
        var router = new ChannelRouter(NullLogger<ChannelRouter>.Instance);
        var stats = new BusStatisticsCollector();
        var factory = Substitute.For<IChannelFactory>();
        factory.Create(Arg.Any<ChannelId>()).Returns(_ => new ThrowingRegisterChannel(ch));
        var coordinator = new ChannelConnectionCoordinator(
            factory, router, new SendService(NullLogger<SendService>.Instance), busStats: stats);

        await coordinator.ConnectAllAsync([Config(ch, BaudRate.Can500kbps, "bus-a")]);

        stats.SnapshotChannels().Should().BeEmpty("注册路由失败时不得残留从未连上的幽灵通道");
    }
}
