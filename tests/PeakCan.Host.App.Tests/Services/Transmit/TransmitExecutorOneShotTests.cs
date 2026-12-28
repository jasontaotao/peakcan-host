using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services.Transmit;

namespace PeakCan.Host.App.Tests.Services.Transmit;

public sealed class TransmitExecutorOneShotTests
{
    [Fact]
    public async Task Send_Once_Raw_Uses_Row_Channel()
    {
        var send = new RecordingSend();
        var exec = TestExecutor.Create(send);
        var row = new TransmitRow { Channel = new ChannelId(2) };

        var result = await exec.SendOnceAsync([row], TransmitRunMode.Concurrent, 0, 1);

        result.SentCount.Should().Be(1);
        send.Sent.Single().Channel.Should().Be(new ChannelId(2));
    }

    [Fact]
    public async Task Send_Once_With_Unavailable_Channel_Fails_And_Does_Not_Fallback()
    {
        var send = new RecordingSend { ChannelAvailable = false };
        var exec = TestExecutor.Create(send);
        var row = new TransmitRow { Channel = new ChannelId(9) };

        var result = await exec.SendOnceAsync([row], TransmitRunMode.Concurrent, 0, 1);

        result.SentCount.Should().Be(0);
        result.FailureCount.Should().Be(1);
        send.Sent.Should().BeEmpty();
        row.LastError.Should().Contain("通道不可用");
    }

    [Fact]
    public async Task Invalid_Raw_Data_Fails_Only_That_Row()
    {
        var send = new RecordingSend();
        var exec = TestExecutor.Create(send);
        var bad = new TransmitRow { DataHex = "XYZ" };
        var good = new TransmitRow { DataHex = "AA" };

        var result = await exec.SendOnceAsync([bad, good], TransmitRunMode.Sequential, 0, 1);

        result.SentCount.Should().Be(1);
        result.FailureCount.Should().Be(1);
        bad.LastError.Should().NotBeNull();
    }

    [Fact]
    public async Task Single_Row_With_No_Bus_Ack_Is_Not_Reported_As_Success()
    {
        var exec = TestExecutor.Create(new FaultAfterSubmitSend());
        var row = new TransmitRow { DataHex = "DEADBEEF", Channel = new ChannelId(2) };

        var result = await exec.SendOnceAsync(
            [row], TransmitRunMode.Concurrent, 0, 1);

        result.SentCount.Should().Be(0);
        result.FailureCount.Should().Be(1);
        row.LastError.Should().Contain("ACK 错误");
    }

    [Fact]
    public async Task Raw_NonFd_Over_8_Bytes_Is_Rejected()
    {
        var exec = TestExecutor.Create(new RecordingSend());
        var row = new TransmitRow { IsFd = false, DataHex = "001122334455667788" };

        var result = await exec.SendOnceAsync([row], TransmitRunMode.Concurrent, 0, 1);

        result.FailureCount.Should().Be(1);
        row.LastError.Should().Contain("8");
    }

    [Fact]
    public async Task Duplicate_Tp_Keys_Are_Rejected()
    {
        var exec = TestExecutor.Create(new RecordingSend());
        var a = TestExecutor.J1939Row(0x0200, sa: 0xF4, da: 0xFF, TpMode.Bam);
        var b = TestExecutor.J1939Row(0x0200, sa: 0xF4, da: 0xFF, TpMode.Bam);

        var result = await exec.SendOnceAsync([a, b], TransmitRunMode.Concurrent, 0, 1);

        result.FailureCount.Should().Be(1);
        (a.LastError ?? b.LastError).Should().Contain("重复");
    }

    [Fact]
    public async Task Iterations_Repeat_Whole_Set()
    {
        var send = new RecordingSend();
        var exec = TestExecutor.Create(send);
        var row = new TransmitRow { DataHex = "AA" };

        var result = await exec.SendOnceAsync([row], TransmitRunMode.Sequential, 0, 3);

        result.SentCount.Should().Be(3);
        result.IterationsCompleted.Should().Be(3);
    }
}
