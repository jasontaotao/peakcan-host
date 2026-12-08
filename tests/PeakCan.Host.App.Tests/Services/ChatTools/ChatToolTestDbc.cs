using PeakCan.HIL.Core.Dbc;
using DbcValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.Services.ChatTools;

/// <summary>
/// Builds a small in-memory DBC for chat-tool tests. One message (0x182
/// "BMS_Status") with three signals so find_related_signals /
/// get_dbc_signal / get_dbc_message have realistic data to query.
/// </summary>
internal static class ChatToolTestDbc
{
    public const string BmsCanIdHex = "0x182";
    public const uint BmsCanId = 0x182u;

    public static DbcDocument BuildBmsStatusDbc()
    {
        var sigFault = new Signal("BmsFaultState", 0, 4, ByteOrder.LittleEndian, DbcValueType.Unsigned, 1, 0, 0, 15, "", Array.Empty<string>());
        var sigVoltage = new Signal("BatteryVoltage", 4, 16, ByteOrder.LittleEndian, DbcValueType.Unsigned, 0.1, 0, 0, 15, "V", Array.Empty<string>());
        var sigStatus = new Signal("BmsStatus", 20, 4, ByteOrder.LittleEndian, DbcValueType.Unsigned, 1, 0, 0, 15, "", Array.Empty<string>());
        var msg = new Message(BmsCanId, "BMS_Status", 8, "BMS",
            new List<Signal> { sigFault, sigVoltage, sigStatus }, false, null);
        return new DbcDocument(
            "1",
            Array.Empty<Node>(),
            new List<Message> { msg },
            new Dictionary<uint, Message> { [BmsCanId] = msg },
            new Dictionary<string, ValueTable>(),
            "");
    }

    /// <summary>
    /// 标准 0x100 与扩展 0x80000100 同数值 ID、且都含同名信号 <c>Foo</c>。
    /// 工具层键 <c>0x100.Foo</c> 因此无法唯一确定报文——必须靠报文名
    /// （或键里的 IDE 位）区分。用真实解析器构造，保证键约定与生产一致。
    /// </summary>
    public static DbcDocument BuildDualFormatDbc()
    {
        return DbcParser.Parse("""
VERSION ""
BO_ 256 StdMsg: 8 ECU
 SG_ Foo : 0|8@1+ (1,0) [0|255] "" ECU
BO_ 2147483904 ExtMsg: 8 ECU
 SG_ Foo : 0|8@1+ (1,0) [0|255] "" ECU
""").Value!;
    }

    /// <summary>带 VAL_ 值表的 8 位状态信号，用于 enum_label 测试。</summary>
    public static DbcDocument BuildEnumDbc()
    {
        var sig = new Signal("BmsState", 0, 8, ByteOrder.LittleEndian, DbcValueType.Unsigned,
            1, 0, 0, 255, "", Array.Empty<string>(), ValueTableName: "BmsStateTable");
        var msg = new Message(BmsCanId, "BMS_Enum", 8, "BMS",
            new List<Signal> { sig }, false, null);
        var table = new ValueTable("BmsStateTable", new Dictionary<long, string> { [1] = "On" });
        return new DbcDocument(
            "1",
            Array.Empty<Node>(),
            new List<Message> { msg },
            new Dictionary<uint, Message> { [BmsCanId] = msg },
            new Dictionary<string, ValueTable> { ["BmsStateTable"] = table },
            "");
    }

    /// <summary>factor=NaN 的信号，用于 non_finite_value 测试。</summary>
    public static DbcDocument BuildNanFactorDbc()
    {
        var sig = new Signal("NanSignal", 0, 8, ByteOrder.LittleEndian, DbcValueType.Unsigned,
            double.NaN, 0.0, 0, 0, "", Array.Empty<string>());
        var msg = new Message(BmsCanId, "BMS_Nan", 8, "BMS",
            new List<Signal> { sig }, false, null);
        return new DbcDocument(
            "1",
            Array.Empty<Node>(),
            new List<Message> { msg },
            new Dictionary<uint, Message> { [BmsCanId] = msg },
            new Dictionary<string, ValueTable>(),
            "");
    }

    /// <summary>65 位信号（SignalDecoder 会抛异常），用于 invalid_signal_definition 测试。</summary>
    public static DbcDocument BuildWideSignalDbc()
    {
        var sig = new Signal("TooWide", 0, 65, ByteOrder.LittleEndian, DbcValueType.Unsigned,
            1, 0, 0, 0, "", Array.Empty<string>());
        var msg = new Message(BmsCanId, "BMS_Wide", 8, "BMS",
            new List<Signal> { sig }, false, null);
        return new DbcDocument(
            "1",
            Array.Empty<Node>(),
            new List<Message> { msg },
            new Dictionary<uint, Message> { [BmsCanId] = msg },
            new Dictionary<string, ValueTable>(),
            "");
    }
}
