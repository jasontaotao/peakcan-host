using FluentAssertions;
using PeakCan.HIL.Core;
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
    public void SetDbcMessage_Replaces_SignalValues_And_Notifies()
    {
        var row = new TransmitRow { Kind = TransmitRowKind.Dbc };
        var before = row.SignalValues;
        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        row.SetDbcMessage(EngineStatus());

        row.SignalValues.Should().ContainSingle();
        row.SignalValues.Should().NotBeSameAs(before,
            "换消息时必须换集合实例：只改旧集合的内容，行详情里的表格可能不重绑，用户要切换行才看到信号");
        raised.Should().Contain(nameof(TransmitRow.SignalValues));
    }

    [Fact]
    public void Tp_Mode_Reports_IsTpRow_For_Channel_Locking()
    {
        var row = new TransmitRow { Kind = TransmitRowKind.J1939 };
        row.IsTpRow.Should().BeFalse();

        var raised = new List<string?>();
        row.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        row.TpMode = PeakCan.HIL.Core.J1939.TpMode.Bam;

        row.IsTpRow.Should().BeTrue();
        raised.Should().Contain(nameof(TransmitRow.IsTpRow), "TP 模式的通道下拉要跟着禁用");
    }

    [Fact]
    public void Switching_To_Tp_Clears_Row_Channel()
    {
        var row = new TransmitRow
        {
            Kind = TransmitRowKind.J1939,
            TpMode = PeakCan.HIL.Core.J1939.TpMode.Single,
            Channel = new ChannelId(3),
        };

        row.TpMode = PeakCan.HIL.Core.J1939.TpMode.Bam;

        row.Channel.Should().BeNull(
            "TP 走活动通道；留着一个被禁用的行通道，用户既改不了也清不掉，发送永远失败");
    }

    [Fact]
    public void Summary_Text_Follows_Row_Kind()
    {
        var row = new TransmitRow { DataHex = "DEADBEEF" };
        row.KindLabel.Should().Be("原始帧");
        row.SummaryId.Should().Be("0x100");
        row.SummaryPayload.Should().Be("DEADBEEF");

        row.Kind = TransmitRowKind.Dbc;
        row.SetDbcMessage(EngineStatus());
        row.SummaryId.Should().Be("0x18FF0000");
        row.SummaryPayload.Should().Contain("EngineStatus");

        row.Kind = TransmitRowKind.J1939;
        row.PgnHex = "0xFEF0";
        row.TpMode = PeakCan.HIL.Core.J1939.TpMode.Bam;
        row.SummaryId.Should().Be("PGN 0xFEF0");
        row.SummaryPayload.Should().Contain("BAM");
    }

    [Fact]
    public void Leaving_J1939_Resets_Tp_Mode_So_Channel_Is_Usable_Again()
    {
        var row = new TransmitRow
        {
            Kind = TransmitRowKind.J1939,
            TpMode = PeakCan.HIL.Core.J1939.TpMode.Bam,
        };

        row.Kind = TransmitRowKind.Raw;

        row.IsTpRow.Should().BeFalse("Raw 行的通道不能因为残留的 TP 模式被永久禁用");
        row.TpMode.Should().Be(PeakCan.HIL.Core.J1939.TpMode.Single);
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
