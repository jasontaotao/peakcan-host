using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

public class DbcFrameFactoryTests
{
    private static Message Msg(uint id, byte dlc) => new(
        Id: id, Name: "M", Dlc: dlc, Sender: "ECU",
        Signals: Array.Empty<Signal>(), IsMultiplexed: false, MultiplexorSignalIndex: null);

    [Fact]
    public void Standard_Id_Produces_Standard_Format()
    {
        var frame = DbcFrameFactory.Create(Msg(0x3A1, 8), new byte[8]);

        frame.Id.Raw.Should().Be(0x3A1u);
        frame.Id.IsExtended.Should().BeFalse();
    }

    [Fact]
    public void Bit31_Id_Produces_Extended_Format_And_Strips_The_Bit()
    {
        var frame = DbcFrameFactory.Create(Msg(0x80000100u, 8), new byte[8]);

        frame.Id.Raw.Should().Be(0x100u);
        frame.Id.IsExtended.Should().BeTrue();
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(9, true)]
    [InlineData(12, true)]
    [InlineData(64, true)]
    public void Dlc_Above_8_Sets_Fd_Flag(byte dlc, bool expectFd)
    {
        var frame = DbcFrameFactory.Create(Msg(0x3A1, dlc), new byte[dlc]);

        frame.IsFd.Should().Be(expectFd);
    }

    [Fact]
    public void Channel_Is_Passed_Through()
    {
        var channel = new ChannelId(0x51);

        DbcFrameFactory.Create(Msg(0x3A1, 8), new byte[8], channel).Channel.Should().Be(channel);
    }

    [Fact]
    public void Dlc_Above_64_Throws_Instead_Of_Silently_Truncating()
    {
        var act = () => DbcFrameFactory.Create(Msg(0x3A1, 65), new byte[65]);

        act.Should().Throw<ArgumentException>().WithMessage("*DLC*");
    }

    [Fact]
    public void Payload_Longer_Than_Dlc_Throws()
    {
        var act = () => DbcFrameFactory.Create(Msg(0x3A1, 8), new byte[9]);

        act.Should().Throw<ArgumentException>().WithMessage("*payload*");
    }
}
