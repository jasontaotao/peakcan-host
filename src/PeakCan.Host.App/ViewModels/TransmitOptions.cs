using PeakCan.HIL.Core.J1939;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services.Transmit;

namespace PeakCan.Host.App.ViewModels;

public sealed record KindOption(string Label, TransmitRowKind Kind);

public sealed record TpModeOption(string Label, TpMode Mode);

public sealed record RunModeOption(string Label, TransmitRunMode Mode);

/// <summary>
/// 视图下拉框的选项表。用带中文标签的选项对象而不是裸枚举，
/// 避免界面出现 Raw/Bam/Concurrent 这类内部名字。
/// </summary>
public static class TransmitOptions
{
    public static IReadOnlyList<KindOption> Kinds { get; } =
    [
        new("原始帧", TransmitRowKind.Raw),
        new("DBC 消息", TransmitRowKind.Dbc),
        new("J1939", TransmitRowKind.J1939),
    ];

    public static IReadOnlyList<TpModeOption> TpModes { get; } =
    [
        new("单帧", TpMode.Single),
        new("BAM", TpMode.Bam),
        new("RTS-CTS", TpMode.RtsCts),
    ];

    public static IReadOnlyList<RunModeOption> RunModes { get; } =
    [
        new("并发", TransmitRunMode.Concurrent),
        new("顺序", TransmitRunMode.Sequential),
    ];
}
