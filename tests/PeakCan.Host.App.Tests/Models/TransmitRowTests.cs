using FluentAssertions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models;
// ImplicitUsings 带进 System.ValueType，与 DBC 的 ValueType 同名冲突（仓库既有约定用别名）。
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.Models;

public sealed class TransmitRowTests
{
    // Signal 是位置记录，不支持对象初始化器；Message 同理。
    private static Message EngineStatus() => new(
        0x18FF0000u, "EngineStatus", 8, "ECU",
        new[]
        {
            new Signal("Rpm", 0, 16, ByteOrder.LittleEndian, ValueType.Unsigned,
                       1, 0, 0, 8000, "rpm", Array.Empty<string>()),
        },
        false, null);

    [Fact]
    public void New_Row_Defaults_To_Raw_0x100_Deadbeef_No_Period()
    {
        var row = new TransmitRow();
        row.Kind.Should().Be(TransmitRowKind.Raw);
        row.RawId.Should().Be(0x100u);
        row.DataHex.Should().Be("DEADBEEF");
        row.PeriodMs.Should().Be(0);
        row.Channel.Should().BeNull();
    }

    [Fact]
    public void Switching_Kind_Clears_Other_Kinds_Fields_But_Keeps_Common()
    {
        var row = new TransmitRow { Channel = null, PeriodMs = 100, DataHex = "0102" };
        row.Kind = TransmitRowKind.J1939;
        row.DataHex.Should().BeEmpty();
        row.PgnHex.Should().Be("0x0200");
        row.PeriodMs.Should().Be(100); // 通用字段保留
    }

    [Fact]
    public void SetDbcMessage_Rebuilds_Signals_With_Metadata()
    {
        var message = EngineStatus();
        var row = new TransmitRow { Kind = TransmitRowKind.Dbc };
        row.SetDbcMessage(message);
        row.DbcMessageName.Should().Be(message.Name);
        row.SignalValues.Should().HaveCount(message.Signals.Count);
        row.SignalValues[0].DisplayName.Should().Contain("bit").And.Contain("rpm");
        row.SignalValues[0].Signal.Should().NotBeNull();
    }

    [Fact]
    public void SetDbcMessage_Null_Clears_Signals_And_Name()
    {
        var row = new TransmitRow { Kind = TransmitRowKind.Dbc };
        row.SetDbcMessage(EngineStatus());
        row.SetDbcMessage(null);
        row.SignalValues.Should().BeEmpty();
        row.DbcMessageName.Should().BeNull();
    }
}
