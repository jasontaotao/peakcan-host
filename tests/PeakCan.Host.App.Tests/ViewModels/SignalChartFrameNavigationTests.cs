using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using Xunit;
using DbcValueType = PeakCan.HIL.Core.Dbc.ValueType;
using DbcSignal = PeakCan.HIL.Core.Dbc.Signal;
using DbcMessage = PeakCan.HIL.Core.Dbc.Message;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class SignalChartFrameNavigationTests
{
    public SignalChartFrameNavigationTests() => LeakedApplicationReset.CleanupLeakedApplication();

    private static DbcMessage Msg(uint id, string name)
    {
        var sig = new DbcSignal(
            Name: "Speed", StartBit: 0, Length: 8,
            Order: ByteOrder.LittleEndian, ValueType: DbcValueType.Unsigned,
            Factor: 1.0, Offset: 0.0, Min: 0, Max: 255, Unit: "",
            Receivers: Array.Empty<string>());
        return new DbcMessage(
            Id: id, Name: name, Dlc: 8, Sender: "n", Signals: new[] { sig },
            IsMultiplexed: false, MultiplexorSignalIndex: null);
    }

    [Fact]
    public void ChartPoint_ReturnsToContributingFrame()
    {
        var chart = new SignalChartViewModel();
        var vm = new SignalViewModel(chart);
        var msg = Msg(0x100, "M1");
        var key = new SignalRowKey(new ChannelId(0x51), "M1", "Speed", false);
        chart.AddSignal(key, "Speed (ch81)");
        var channel = new ChannelId(0x51);

        vm.ApplyFrame(new CanFrame(
            new CanId(0x101, FrameFormat.Standard), new byte[] { 0x10 },
            FrameFlags.None, channel, Timestamp.FromMicroseconds(1_000_000)), msg);
        vm.DrainPendingForTest();
        chart.DrainBufferForTest();
        vm.ApplyFrame(new CanFrame(
            new CanId(0x102, FrameFormat.Standard), new byte[] { 0x20 },
            FrameFlags.None, channel, Timestamp.FromMicroseconds(2_000_000)), msg);
        vm.DrainPendingForTest();
        chart.DrainBufferForTest();

        SignalSampleFrame? captured = null;
        vm.ChartFrameLocateRequested += frame => captured = frame;
        vm.RequestLocateChartPoint(1.0).Should().BeTrue();

        captured.Should().NotBeNull();
        captured!.FrameIdRaw.Should().Be(0x102);
        captured.Channel.Should().Be(channel);
        captured.TimestampMicroseconds.Should().Be(2_000_000);
        captured.Message.Should().Be("M1");
        captured.Signal.Should().Be("Speed");
        vm.SelectedSignalKey.Should().Be(key);
    }

    [Fact]
    public void ChartPoint_NoFrameIdentity_ReturnsFalse()
    {
        var chart = new SignalChartViewModel();
        var vm = new SignalViewModel(chart);
        var key = new SignalRowKey(new ChannelId(0x51), "M1", "Speed", false);
        chart.AddSignal(key, "Speed");
        chart.AppendSample(key, 1.0, 1_000_000);
        chart.DrainBufferForTest();

        vm.RequestLocateChartPoint(0.0).Should().BeFalse("无帧身份的旧样本不能伪造定位");
    }
}
