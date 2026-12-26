using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.Analysis.ViewModels;

/// <summary>
/// v3.15.0 MINOR: a signal the user has explicitly added to the Trace
/// Viewer's watch list. Default empty (the watch list is opt-in per
/// user intent — not the v3.14.3 "show every DBC signal" behavior).
/// <para>
/// One <see cref="WatchedSignalRow"/> represents one user intent:
/// "show me <c>CanIdHex / SignalName</c> on <c>SourceId</c> (or all
/// sources if <see cref="SourceId"/> is null)". The row carries a
/// stable <see cref="WatchId"/> for removal + persistence; the
/// inherited INPC fields (IsPlotted, FrameCount, LatestValue) drive
/// the per-row chart state and per-frame stats columns.
/// </para>
/// <para>
/// Reuses the v3.14.3 <see cref="TraceSignalRow"/> INPC fields
/// (IsPlotted, FrameCount, LatestValue). The <see cref="SourceId"/>
/// field is new — null means "all sources" (default opt-in behavior);
/// non-null pins the watch entry to a specific source.
/// </para>
/// </summary>
public sealed partial class WatchedSignalRow : ObservableObject
{
    /// <summary>Stable identity for remove-by-WatchId + .tmtrace
    /// round-trip. Generated once at construction.</summary>
    public string WatchId { get; }

    /// <summary>报文行的 SignalName 哨兵：DBC 信号名不允许 "*"，不会撞名。</summary>
    public const string MessageSignalSentinel = "*";

    /// <summary>报文行在监视列表「信号」列的显示文案。</summary>
    public const string MessageDisplayName = "整条报文";

    /// <summary>行类型；报文行只画接收点，不参与信号解码。</summary>
    public WatchRowKind Kind { get; init; } = WatchRowKind.Signal;

    public bool IsMessage => Kind == WatchRowKind.Message;

    public string CanIdHex { get; init; }
    public string MessageName { get; init; }
    public string SignalName { get; init; }
    private readonly string _savedUnit = "";
    public string Unit { get => Signal?.Unit ?? _savedUnit; init => _savedUnit = value; }

    /// <summary>Null = "all sources" (cross-source watch). Non-null =
    /// pinned to one specific loaded source.</summary>
    public string? SourceId { get; init; }

    /// <summary>通道身份；null = 旧 .tmtrace 或尚未加载帧时的「全部通道聚合」。</summary>
    public ChannelId? Channel { get; init; }

    /// <summary>通道显示标签（离线固定 ch{Handle}；聚合旧行为「全部通道」）。</summary>
    public string ChannelLabel => Channel?.ToString() ?? "全部通道";

    /// <summary>聚合旧行跨多通道时的提示；单通道或无帧时为空。</summary>
    [ObservableProperty]
    private string _channelHint = "";

    /// <summary>帧格式；null = 旧 .tmtrace/未知格式，不得与已知标准/扩展互相匹配。</summary>
    public bool? IsExtended { get; init; }

    /// <summary>判重/行匹配用的强类型身份。</summary>
    public WatchedSignalKey Key => new(SourceId, Channel, CanIdHex, SignalName, IsExtended);

    /// <summary>True when the chart series has been added to
    /// ChartViewModel.Series; false after the user unchecks Plot.
    /// TogglePlotCommand flips this; PlotSignalFromTableRow /
    /// UnplotSignalFromTableRow read it to decide chart-side action.
    /// </summary>
    [ObservableProperty]
    private bool _isPlotted = true;


    /// <summary>Frame count for this signal across the watched source(s).
    /// RefreshFrameCounts updates this in place when ASC loads arrive.
    /// 0 for signals whose CAN ID has no frames in any watched source.</summary>
    [ObservableProperty]
    private int _frameCount;


    // === v3.50.5 PATCH: string-formatted columns for XAML binding ===
    // Sister pattern of DeltaValue computed property: prefer DBC VAL_ table

    /// <summary>True for the single placeholder row shown when the
    /// watch list is empty. Placeholder rows are not interactive —
    /// they're a UX hint, not a real watch entry.</summary>
    [ObservableProperty]
    private bool _isPlaceholder;

    public WatchedSignalRow(
        string canIdHex,
        string messageName,
        string signalName,
        string unit,
        string? sourceId = null,
        bool isPlotted = true,
        int frameCount = 0,
        double latestValue = double.NaN,
        bool isPlaceholder = false,
        WatchRowKind kind = WatchRowKind.Signal,
        ChannelId? channelId = null,
        bool? isExtended = null)
    {
        WatchId = Guid.NewGuid().ToString("N");
        CanIdHex = canIdHex;
        MessageName = messageName;
        SignalName = signalName;
        Unit = unit;
        SourceId = sourceId;
        _isPlotted = isPlotted;
        _frameCount = frameCount;
        _latestValue = latestValue;
        _isPlaceholder = isPlaceholder;
        Kind = kind;
        Channel = channelId;
        IsExtended = isExtended;
    }

    /// <summary>v3.15.0 MINOR: lookup key for chart-side operations.
    /// Matches <see cref="TraceChartSeries.SignalKey"/> format
    /// ("{idHex}.{signalName}"). Source-pinned watches append
    /// ".{sourceId}" so two watches of the same signal on different
    /// sources get distinct chart series.</summary>
    public string SignalKey
        => SourceId is null
            ? $"{CanIdHex}.{SignalName}"
            : $"{CanIdHex}.{SignalName}.{SourceId}";
}
