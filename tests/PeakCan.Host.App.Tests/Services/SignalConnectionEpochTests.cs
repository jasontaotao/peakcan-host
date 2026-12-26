using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using DbcValueType = PeakCan.HIL.Core.Dbc.ValueType;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

public sealed class SignalConnectionEpochTests
{
    public SignalConnectionEpochTests() => LeakedApplicationReset.CleanupLeakedApplication();

    private static DbcDocument DocWithOneSignal()
    {
        var sig = new Signal(
            Name: "S1", StartBit: 0, Length: 8,
            Order: ByteOrder.LittleEndian,
            ValueType: DbcValueType.Unsigned,
            Factor: 1.0, Offset: 0.0,
            Min: 0, Max: 255, Unit: "u", Receivers: Array.Empty<string>());
        var msg = new Message(
            Id: 0x100, Name: "M1", Dlc: 8, Sender: "n1",
            Signals: new[] { sig },
            IsMultiplexed: false, MultiplexorSignalIndex: null);
        return new DbcDocument(
            Version: "",
            Nodes: Array.Empty<Node>(),
            Messages: new[] { msg },
            MessagesById: new Dictionary<uint, Message> { [0x100] = msg },
            ValueTables: new Dictionary<string, ValueTable>());
    }

    private static CanFrame Frame(byte value = 0x42)
        => new(
            new CanId(0x100, FrameFormat.Standard),
            new byte[] { value },
            FrameFlags.None,
            new ChannelId(0x51),
            Timestamp.FromMicroseconds(0));

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(20);
        condition().Should().BeTrue("condition should become true before timeout");
    }

    [Fact]
    public void LiveFrameSlot_StaleEpochPublish_IsDropped()
    {
        var slot = new LiveFrameSlot();
        var channel = new ChannelId(0x51);
        slot.SetTarget(channel, 0x100);
        var oldEpoch = slot.Epoch;
        slot.ClearAndAdvanceEpoch();
        slot.SetTarget(channel, 0x100);

        slot.Publish(channel, 0x100, new byte[] { 0x11 }, oldEpoch);

        slot.TryRead(channel, 0x100, out _).Should().BeFalse("旧 epoch 载荷不得写入新连接轮次");
        slot.Publish(channel, 0x100, new byte[] { 0x22 });
        slot.TryRead(channel, 0x100, out var payload).Should().BeTrue();
        payload.Data.Span[0].Should().Be(0x22);
    }

    [Fact]
    public async Task ConnectSnapshot_AfterFramesDoesNotClearReceivedFrames()
    {
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(DocWithOneSignal());
        var sigVm = new SignalViewModel();
        var traceVm = new TraceViewModel();
        var channels = new ConnectedChannelsSource();
        var svc = new DbcDecodeBackgroundService(
            dbc, sigVm, traceVm, new LiveFrameSlot(),
            NullLogger<DbcDecodeBackgroundService>.Instance, channels);

        using var cts = new CancellationTokenSource();
        await svc.StartAsync(cts.Token);
        try
        {
            // 连接开始发布空快照，随后通道就绪发布连接快照；帧在握手期间先到。
            channels.Publish(new[]
            {
                new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "CAN1"),
            });
            svc.OnFrame(Frame());
            await WaitUntilAsync(() => sigVm.Latest.Count == 1);

            channels.Publish(new[]
            {
                new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "CAN1"),
            });
            await Task.Delay(80);
            sigVm.Latest.Should().ContainSingle("连接完成快照不得清掉握手期间已解码的帧");
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
            svc.Dispose();
        }
    }

    [Fact]
    public async Task Disconnect_ClearsSignalLatestAndChart()
    {
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(DocWithOneSignal());
        var chart = new SignalChartViewModel();
        var sigVm = new SignalViewModel(chart);
        var traceVm = new TraceViewModel();
        var channels = new ConnectedChannelsSource();
        channels.Publish(new[]
        {
            new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "CAN1"),
        });
        var slot = new LiveFrameSlot();
        var svc = new DbcDecodeBackgroundService(
            dbc, sigVm, traceVm, slot, NullLogger<DbcDecodeBackgroundService>.Instance, channels);

        using var cts = new CancellationTokenSource();
        await svc.StartAsync(cts.Token);
        try
        {
            svc.OnFrame(Frame());
            await WaitUntilAsync(() => sigVm.Latest.Count == 1);
            sigVm.HandlePlotCheckboxClick(sigVm.Latest[0], true);
            chart.SignalCount.Should().Be(1);

            channels.Publish(Array.Empty<HilViewModel.ConnectedChannel>());

            sigVm.Latest.Should().BeEmpty("断开连接必须清掉上一轮实时值");
            sigVm.FilteredSignals.Should().BeEmpty();
            chart.SignalCount.Should().Be(0, "图表不得复用上一轮连接的数据");
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
            svc.Dispose();
        }
    }

    [Fact]
    public async Task Reconnect_QueuedOldFrame_IsIgnored()
    {
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(DocWithOneSignal());
        var sigVm = new SignalViewModel();
        var traceVm = new TraceViewModel();
        var channels = new ConnectedChannelsSource();
        channels.Publish(new[]
        {
            new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "CAN1"),
        });
        var svc = new DbcDecodeBackgroundService(
            dbc, sigVm, traceVm, new LiveFrameSlot(),
            NullLogger<DbcDecodeBackgroundService>.Instance, channels);

        // 入队在旧 epoch，随后连接快照变化并清空，再启动 worker：旧帧不得回填。
        svc.OnFrame(Frame());
        channels.Publish(Array.Empty<HilViewModel.ConnectedChannel>());

        using var cts = new CancellationTokenSource();
        await svc.StartAsync(cts.Token);
        try
        {
            await Task.Delay(150);
            sigVm.Latest.Should().BeEmpty("旧 epoch 的队列帧在重连后必须被丢弃");
        }
        finally
        {
            await svc.StopAsync(CancellationToken.None);
            svc.Dispose();
        }
    }
}
