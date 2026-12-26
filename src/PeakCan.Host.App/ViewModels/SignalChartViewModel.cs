using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Legends;
using OxyPlot.Series;
using PeakCan.HIL.Core;

namespace PeakCan.Host.App.ViewModels;

/// <summary>实时曲线样本对应的来源帧身份，用于从曲线点返回原始帧。</summary>
public sealed record SignalSampleFrame(
    ChannelId Channel,
    uint FrameIdRaw,
    bool FrameIsExtended,
    ulong TimestampMicroseconds,
    string Message,
    string Signal);

/// <summary>
/// Backing view model for the real-time signal chart embedded in the
/// Signal tab. Manages per-signal <see cref="LineSeries"/> instances,
/// buffers incoming decoded samples, and drains them at 30 Hz via
/// a <see cref="DispatcherTimer"/>. Redraw rate depends on series count.
/// <para>
/// 每条勾选的信号保留首尾和最多两次跳变，变化更频繁时保留首尾和峰谷。
/// 采集线程只写入固定大小的缓冲，UI 定时取走快照，单次最多重绘一次。
/// </para>
/// <para>
/// <b>Time axis:</b> the first sample defines <c>t = 0</c>. All
/// subsequent timestamps are plotted as seconds-since-first-sample.
/// The X axis auto-scrolls to a rolling <see cref="WindowSeconds"/>
/// window.
/// </para>
/// <para>
/// <b>Threading:</b> sample ingestion is thread-safe. Series management,
/// frame navigation and the <see cref="DispatcherTimer"/> run on the UI thread.
/// In test contexts (no <c>Application</c>) the timer is not started;
/// tests call <see cref="DrainBufferForTest"/> directly.
/// </para>
/// <para>
/// <b>No <c>IDisposable</c>:</b> DI singleton that lives for the
/// whole app lifetime; same pattern as
/// <see cref="StatsViewModel"/> and <see cref="SignalViewModel"/>.
/// </para>
/// </summary>
public sealed partial class SignalChartViewModel : ObservableObject
{
    /// <summary>Per-signal statistics for the charted window.</summary>
    public sealed record SignalStatistics(
        SignalRowKey Key,
        string DisplayName,
        double Min,
        double Max,
        double Average,
        int SampleCount);

    /// <summary>Rolling window width in seconds.</summary>
    internal const double WindowSeconds = 30.0;

    /// <summary>Render timer interval in milliseconds (~30 Hz).</summary>
    internal const int RenderIntervalMs = 33;

    /// <summary>Hard cap on points per signal series.</summary>
    internal const int MaxPointsPerSeries = 10_000;

    /// <summary>Tableau 10 color palette for distinct signal lines.</summary>
    private static readonly OxyColor[] Palette =
    {
        OxyColor.FromRgb(0x1F, 0x77, 0xB4),  // blue
        OxyColor.FromRgb(0xFF, 0x7F, 0x0E),  // orange
        OxyColor.FromRgb(0x2C, 0xA0, 0x2C),  // green
        OxyColor.FromRgb(0xD6, 0x27, 0x28),  // red
        OxyColor.FromRgb(0x94, 0x67, 0xBD),  // purple
        OxyColor.FromRgb(0x8C, 0x56, 0x4B),  // brown
        OxyColor.FromRgb(0xE3, 0x77, 0xC2),  // pink
        OxyColor.FromRgb(0x7F, 0x7F, 0x7F),  // gray
        OxyColor.FromRgb(0xBC, 0xBD, 0x22),  // olive
        OxyColor.FromRgb(0x17, 0xBE, 0xCF),  // cyan
    };

    // Per-signal bookkeeping. Key = (Channel, Message, Signal).
    private readonly Dictionary<SignalRowKey, LineSeries> _seriesByKey = new();
    private readonly Dictionary<SignalRowKey, string> _displayNames = new();
    // 与 LineSeries.Points 平行：每个点对应的来源帧身份（旧样本可为 null）。
    private readonly Dictionary<SignalRowKey, List<SignalSampleFrame?>> _framesByKey = new();
    private int _nextColorSlot;

    /// <summary>
    /// Wall-clock offset: the <see cref="Timestamp.TotalMicroseconds"/>
    /// of the first sample. All subsequent X values are relative to
    /// this anchor. Null before the first sample arrives.
    /// </summary>
    private ulong? _t0;

    private DispatcherTimer? _renderTimer;
    private readonly LinearAxis _timeAxis;

    /// <summary>OxyPlot model bound to the chart in SignalGraphicsView.xaml.</summary>
    public PlotModel PlotModel { get; }

    /// <summary>
    /// Whether any signals are currently being charted. Exposed for
    /// test assertions and potential UI state binding.
    /// </summary>
    public bool HasSignals => _seriesByKey.Count > 0;

    /// <summary>Number of signals currently being charted.</summary>
    public int SignalCount => _seriesByKey.Count;

    public SignalChartViewModel()
    {
        PlotModel = new PlotModel
        {
            DefaultFont = "Microsoft YaHei UI",
            PlotAreaBorderColor = OxyColor.FromRgb(0xCC, 0xCC, 0xCC),
        };
        PlotModel.Legends.Add(new Legend
        {
            LegendPlacement = LegendPlacement.Outside,
            LegendPosition = LegendPosition.TopLeft,
            LegendOrientation = LegendOrientation.Horizontal,
            LegendFontSize = 12,
        });

        // X axis: relative seconds from first sample.
        var gridColor = OxyColor.FromArgb(45, 0x65, 0x77, 0x90);
        _timeAxis = new LinearAxis
        {
            Position = AxisPosition.Bottom,
            Minimum = 0,
            Maximum = WindowSeconds,
            MajorStep = 5,
            Title = "相对时间 (s)",
            MajorGridlineStyle = LineStyle.Solid,
            MajorGridlineColor = gridColor,
        };
        PlotModel.Axes.Add(_timeAxis);

        // Y axis: auto-range per signal value.
        PlotModel.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Left,
            Title = "物理值",
            MinimumPadding = 0.06,
            MaximumPadding = 0.06,
            MajorGridlineStyle = LineStyle.Solid,
            MajorGridlineColor = gridColor,
        });
    }


    // === Flow A methods moved to SignalChartViewModel/SeriesManagementFlow.cs (W21 Task 1) ===


    // === Flow C methods moved to SignalChartViewModel/StatisticsExportFlow.cs (W21 Task 3) ===

    // === Flow B methods moved to SignalChartViewModel/FrameIngestFlow.cs (W21 Task 2) ===
}
