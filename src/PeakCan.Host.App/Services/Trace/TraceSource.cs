using System.ComponentModel;
using ScottPlot;

namespace PeakCan.Host.App.Services.Trace;

/// <summary>
/// v3.2.0 MINOR: metadata for a single loaded trace in a multi-trace
/// overlay session. The registry owns the underlying
/// <see cref="PeakCan.Host.Core.Replay.ITraceViewerService"/> for
/// each <see cref="TraceSource"/>; consumers should not hold direct
/// references to the service — go through the registry.
/// <para>
/// v3.4.3 PATCH: <see cref="CanIdFilter"/> is a mutable per-source
/// filter string with manual <see cref="INotifyPropertyChanged"/>.
/// The other five fields stay init-only to preserve v3.2.0-v3.4.2
/// back-compat at the LoadAsync construction site. Pure Core-style
/// design: no <c>CommunityToolkit.Mvvm</c> dependency in this file —
/// callers must subscribe to <see cref="PropertyChanged"/> directly.
/// </para>
/// </summary>
public sealed class TraceSource : INotifyPropertyChanged
{
    public string SourceId { get; }
    public PeakCan.Host.Analysis.Dbc.ChannelDbcBindings ChannelDbcs { get; } = new();
    public string Path { get; }
    // 仅在文件保持只读锁、指纹与解析结果已一起核验时设置。
    internal string? VerifiedSha256 { get; set; }
    public LineStyle StrokeStyle { get; }

    /// <summary>
    /// v3.6.0 MINOR T1.B: DisplayName is restored from a saved bundle
    /// when the bundle's value differs from the filename-only default
    /// that the registry stamps on LoadAsync. Internal setter so the
    /// VM can rewrite; public read surface unchanged.
    /// </summary>
    public string DisplayName { get; internal set; }

    /// <summary>
    /// v3.6.0 MINOR T1.B: Color is restored from a saved bundle when
    /// the bundle carries non-zero ARGB bytes. Internal setter so the
    /// VM can overwrite the registry's palette color; public read
    /// surface unchanged.
    /// </summary>
    public Color Color { get; internal set; }

    private string _canIdFilter = "";

    /// <summary>
    /// v3.4.3 PATCH: per-source comma-separated CAN ID allow-list
    /// (decimal or 0x-hex, case-insensitive). Empty = inherit the
    /// Trace Viewer's global filter. Non-empty = override the global
    /// for this source. Parsed by <c>CanIdFilterParser</c> at the VM
    /// layer, not here — invalid tokens are silently skipped at parse
    /// time. Implements <see cref="INotifyPropertyChanged"/> on this
    /// property only.
    /// </summary>
    public string CanIdFilter
    {
        get => _canIdFilter;
        set
        {
            if (_canIdFilter == value) return;
            _canIdFilter = value ?? "";
            PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(nameof(CanIdFilter)));
        }
    }

    private DateTime? _wallClockOrigin;

    /// <summary>
    /// v3.18.0 PATCH (Trace Viewer Enhancements): wall-clock origin
    /// parsed from the ASC `date` header line. Null means "no header
    /// parsed yet" (default) or "no `date` line in the file" — the
    /// X-axis formatter in TraceChartViewModel falls back to elapsed
    /// time when this is null. Public setter (not internal) so
    /// `TraceViewerService` in `PeakCan.HIL.Core` can write the value
    /// after ASC parse; the only legitimate consumer is the parser
    /// hand-off in Task 6b. The INPC notification fires on every
    /// change so the chart rebinds when a bundle reload sets the
    /// value asynchronously.
    /// </summary>
    public DateTime? WallClockOrigin
    {
        get => _wallClockOrigin;
        set
        {
            if (_wallClockOrigin == value) return;
            _wallClockOrigin = value;
            PropertyChanged?.Invoke(this,
                new PropertyChangedEventArgs(nameof(WallClockOrigin)));
        }
    }

    /// <summary>
    /// 该 trace 的加载代数（spec §10.1 的 trace 内容版本）。
    /// <para>
    /// 进入 NM 报告缓存 key：同一 source 重新加载成内容不同的 trace 时必须重算。
    /// 取「加载代数」而非「对全部帧做哈希」——后者成本随帧数线性增长，而
    /// <see cref="TraceSessionRegistry.LoadAsync"/> 每次分配新 sourceId，
    /// 同一 sourceId 重载今天不会发生；该字段是让那种情况一旦出现就自动失效的保险。
    /// </para>
    /// <para>
    /// 默认 0 = 「未记录代数」。既有构造点不传该参数时保持编译，语义上也正确
    /// （测试里手工构造的 source 没有真实加载过程）。
    /// </para>
    /// </summary>
    public int LoadVersion { get; }

    // Explicit ctor preserves the v3.2.0 positional call-site shape:
    //   new TraceSource("a", "traceA", "C:/a.asc", Colors.Blue, LineStyle.Solid)
    public TraceSource(
        string sourceId,
        string displayName,
        string path,
        Color color,
        LineStyle strokeStyle,
        int loadVersion = 0)
    {
        SourceId = sourceId ?? throw new ArgumentNullException(nameof(sourceId));
        DisplayName = displayName ?? throw new ArgumentNullException(nameof(displayName));
        Path = path ?? throw new ArgumentNullException(nameof(path));
        Color = color;
        StrokeStyle = strokeStyle;
        LoadVersion = loadVersion;
        ChannelDbcs.Changed += _ => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ChannelDbcs)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
