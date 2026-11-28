using PeakCan.Host.Core.Uds;

namespace PeakCan.Host.App.ViewModels.Uds.Rows;

/// <summary>
/// One DTC row. Plain class because DtcPanelVM clears and re-populates
/// the entire collection on each ReadDtcsCommand; per-row INotifyPropertyChanged
/// is not needed.
/// </summary>
public sealed class DtcRow
{
    public uint   Code        { get; init; }
    public byte   Status      { get; init; }
    public string Description { get; init; } = "";

    public string CodeDisplay   => $"0x{Code:X6}";
    public string StatusDisplay => $"0x{Status:X2}";

    /// <summary>状态列展示：中文说明 + 十六进制原值（spec 3.1「中文 + hex」）。</summary>
    public string StatusDisplayWithText => $"{StatusText}（0x{Status:X2}）";

    /// <summary>状态位置位的中文短文本（如「已确认故障、待定故障」），无置位时为「无置位」。</summary>
    public string StatusText => DtcStatusDecoder.ToText(Status);

    /// <summary>逐位明细（0-7 顺序），供 tooltip 展示。</summary>
    public IReadOnlyList<DtcStatusBit> StatusBits => DtcStatusDecoder.Decode(Status);
}
