using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Analysis.ViewModels;
using Xunit;
using DbcValueType = PeakCan.HIL.Core.Dbc.ValueType;
using DbcSignal = PeakCan.HIL.Core.Dbc.Signal;
using DbcMessage = PeakCan.HIL.Core.Dbc.Message;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class SignalIdentityFormatTests
{
    public SignalIdentityFormatTests() => LeakedApplicationReset.CleanupLeakedApplication();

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
    public void SignalRowKey_StandardAndExtendedSameId_StayDistinct()
    {
        var std = new SignalRowKey(new ChannelId(0x51), "M1", "Speed", false);
        var ext = new SignalRowKey(new ChannelId(0x51), "M1", "Speed", true);
        std.Should().NotBe(ext);
    }

    [Fact]
    public void SignalViewModel_SameIdStandardAndExtended_ProduceTwoRows()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1");
        var channel = new ChannelId(0x51);
        vm.ApplyFrame(new CanFrame(
            new CanId(0x100, FrameFormat.Standard), new byte[] { 0x10 },
            FrameFlags.None, channel, Timestamp.FromMicroseconds(1)), msg);
        vm.DrainPendingForTest();
        vm.ApplyFrame(new CanFrame(
            new CanId(0x100, FrameFormat.Extended), new byte[] { 0x20 },
            FrameFlags.None, channel, Timestamp.FromMicroseconds(2)), msg);
        vm.DrainPendingForTest();

        vm.Latest.Should().HaveCount(2);
        vm.Latest.Select(e => e.Key).Should().OnlyHaveUniqueItems();
        vm.Latest.Select(e => e.Key.IsExtended).Should().BeEquivalentTo(new bool?[] { false, true });
    }

    [Fact]
    public void WatchedSignalKey_StandardAndExtendedSameId_StayDistinct()
    {
        var std = new WatchedSignalKey("src", new ChannelId(0x51), "0x100", "Speed", false);
        var ext = new WatchedSignalKey("src", new ChannelId(0x51), "0x100", "Speed", true);
        std.Should().NotBe(ext);
    }

    [Fact]
    public void LegacyNullFormat_DoesNotMatchKnownFormat()
    {
        var legacy = new SignalRowKey(new ChannelId(0x51), "M1", "Speed");
        var known = new SignalRowKey(new ChannelId(0x51), "M1", "Speed", false);
        legacy.Should().NotBe(known);

        var legacyWatch = new WatchedSignalKey("src", new ChannelId(0x51), "0x100", "Speed");
        var knownWatch = new WatchedSignalKey("src", new ChannelId(0x51), "0x100", "Speed", false);
        legacyWatch.Should().NotBe(knownWatch);
    }

    [Fact]
    public void WatchRowMatcher_UsesStoredRowFormat_WhenDbcUnavailable()
    {
        var std = new WatchedSignalRow("0x100", "StdMsg", "Speed", "") { IsExtended = false };
        var ext = new WatchedSignalRow("0x100", "ExtMsg", "Speed", "") { IsExtended = true };
        var rows = new List<WatchedSignalRow> { std, ext };

        WatchRowMatcher.Find(rows, "0x80000100.Speed", null, null).Row.Should().BeSameAs(
            ext, "行自身已带格式身份时，不依赖 DBC 也能按扩展键精确命中");
        WatchRowMatcher.Find(rows, "0x100.Speed", "StdMsg", null).Row.Should().BeSameAs(std);
    }
}
