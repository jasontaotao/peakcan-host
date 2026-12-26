using System.Globalization;
using Microsoft.Extensions.Logging;
using ScottPlot;
using PeakCan.Host.Analysis.ViewModels;
using PeakCan.Host.App.Services.Trace;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Analysis;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Analysis;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class TraceViewerViewModel
{
    /// <summary>
    /// v3.14.3 PATCH: build one chart subplot for one (source, signal)
    /// pair — the shared body for <see cref="PlotSignal(TraceChartSeries)"/>
    /// (placeholder replacement path) and <see cref="PlotSignalFromTableRow"/>
    /// (creation path). Returns the populated <see cref="TraceChartSeries"/>,
    /// or null if no matching frames exist in this source.
    /// <para>
    /// Honors the source per-source CanIdFilter override so
    /// the chart matches what the user sees in the signal table
    /// N column (consistent with the pre-v3.14.3 behavior
    /// where BuildChartSeries applied the same per-source
    /// resolution).
    /// </para>
    /// <para>
    /// v3.62.0 MINOR: migrated from OxyPlot (PlotModel + LineSeries +
    /// EnumTrackerLineSeries + LineAnnotation) to ScottPlot 5.x (Plot +
    /// Scatter over IScatterSource + VerticalLine).
    /// </para>
    /// </summary>
    private TraceChartSeries? BuildOneChartSeriesForSource(
        TraceSource source, Signal sig, uint lookupId, string idHex, string sigName,
        bool isExtended, string messageName, ChannelId? channel = null)
    {
        // v3.4.3 PATCH per-source filter override
        var globalAllowed = CanIdListParser.Parse(CanIdFilter).AllowList;
        var perSourceAllowed = CanIdListParser.Parse(source.CanIdFilter).AllowList;
        var effective = perSourceAllowed ?? globalAllowed;

        // Task 13 L3 注入点 2/2：解码路径帧源从 registry 原始帧查询换成 DecodeFrames
        // （原始 ∪ 完整重组虚拟帧，同刻原始帧在前，见 J1939Flow）；ID 过滤/排序语义
        // 不变——虚拟帧 ID 为 Compose 全 29 位，与 bit31 惯例 DBC 的 lookupId
        // （& 0x7FFFFFFF）直接可比。
        // Task 13 review Finding 2（裁定接受并记录）：图序列数据源自 master trace 的
        // 解码域（原始帧 + J1939 虚拟帧）——DecodeFrames 为 master 域，多源会话下
        // 非 master 源的序列也会绘制 master 的帧；单源（主用例）不受影响。
        // 多源按源解码为已知限制，推迟到未来的 per-source 设计，本任务不做重设计。
        // 数值 + 格式都要比：标准 0x100 与扩展 0x100 是两条报文，
        // 只比裸数值会把两种帧混进同一条曲线。
        var frames = DecodeFrames
            .Where(f => (f.Id & 0x7FFFFFFFu) == lookupId && f.IsExtended == isExtended
                        && (channel is not { } ch || f.Channel == ch.Handle)
                        && (effective is null || effective.Contains(f.Id)))
            .OrderBy(f => f.Timestamp)
            .ToList();
        if (frames.Count == 0) return null;

        // v3.62.0 MINOR: Progressive fill — create empty source, start background fill.
        // UI thread returns immediately; ChartFillEngine decodes in background.
        var displayName = BuildChartDisplayName(
            source.DisplayName, idHex, sigName, messageName);
        if (channel is { } ch2) displayName += $" ({ch2})";

        // Create empty ProgressiveScatterSource for background fill
        var progSource = new ProgressiveScatterSource();

        // Compute time range from frames (cheap — just timestamps)
        var xValues = frames.Select(f => f.Timestamp).ToArray();

        // Calculate adaptive gap threshold and start background fill.
        // 键与 series.EffectiveKey 必须完全一致：标准/扩展同数值、多源同信号
        // 都要各自独立，否则第二路填充会覆盖第一路。
        var seriesKey = TraceChartSeries.BuildEffectiveKey(
            source.SourceId, messageName, idHex + "." + sigName, channel);
        double gapThreshold = ChartFillEngine.CalculateGapThreshold(frames);
        var fillRequest = new FillRequest(
            SignalKey: seriesKey,
            Frames: frames,
            Signal: sig,
            Source: progSource,
            GapThreshold: gapThreshold);

        // Store active request so View can wire RefreshCallback
        _activeFillRequests[seriesKey] = fillRequest;

        _fillEngine.Start(seriesKey, fillRequest);

        return new TraceChartSeries(
            SignalKey: idHex + "." + sigName,
            DisplayName: displayName,
            Unit: sig.Unit,
            Color: new Color(source.Color.R, source.Color.G, source.Color.B, source.Color.A),
            Plot: null,  // v3.62.0: View creates and owns the Plot
            XValues: xValues,
            YValues: Array.Empty<double>(),
            MinValue: double.NaN,
            MaxValue: double.NaN,
            IsFocused: false,
            IsCollapsed: false,
            SourceId: source.SourceId,
            IsPlotPending: false,
            Source: source,
            Signal: sig,
            ProgressiveSource: progSource,
            MessageName: messageName,
            Channel: channel);
    }

    /// <summary>
    /// 报文接收点序列：每个帧一个点（X=时间戳，Y=累计接收帧数），不做信号解码。
    /// 曲线单调上升：斜率=发送频率，平台=停发。与信号序列一样走后台渐进填充。
    /// </summary>
    private TraceChartSeries? BuildMessageChartSeriesForSource(
        TraceSource source, uint lookupId, string idHex, bool isExtended, string messageName,
        ChannelId? channel = null)
    {
        var globalAllowed = CanIdListParser.Parse(CanIdFilter).AllowList;
        var perSourceAllowed = CanIdListParser.Parse(source.CanIdFilter).AllowList;
        var effective = perSourceAllowed ?? globalAllowed;

        var frames = DecodeFrames
            .Where(f => (f.Id & 0x7FFFFFFFu) == lookupId && f.IsExtended == isExtended
                        && (channel is not { } ch || f.Channel == ch.Handle)
                        && (effective is null || effective.Contains(f.Id)))
            .OrderBy(f => f.Timestamp)
            .ToList();
        if (frames.Count == 0) return null;

        var progSource = new ProgressiveScatterSource();
        var xValues = frames.Select(f => f.Timestamp).ToArray();
        var displayName = string.IsNullOrEmpty(messageName)
            ? source.DisplayName + "." + idHex
            : source.DisplayName + "." + messageName;
        if (channel is { } ch2) displayName += $" ({ch2})";

        var seriesKey = TraceChartSeries.BuildEffectiveKey(
            source.SourceId, messageName,
            idHex + "." + WatchedSignalRow.MessageSignalSentinel, channel);
        var fillRequest = new FillRequest(
            SignalKey: seriesKey,
            Frames: frames,
            Signal: null,
            Source: progSource,
            GapThreshold: ChartFillEngine.CalculateGapThreshold(frames),
            CumulativeCount: true);
        _activeFillRequests[seriesKey] = fillRequest;
        _fillEngine.Start(seriesKey, fillRequest);

        return new TraceChartSeries(
            SignalKey: idHex + "." + WatchedSignalRow.MessageSignalSentinel,
            DisplayName: displayName,
            Unit: "",
            Color: new Color(source.Color.R, source.Color.G, source.Color.B, source.Color.A),
            Plot: null,  // View creates and owns the Plot
            XValues: xValues,
            YValues: Array.Empty<double>(),
            MinValue: double.NaN,
            MaxValue: double.NaN,
            IsFocused: false,
            IsCollapsed: false,
            SourceId: source.SourceId,
            Source: source,
            Signal: null,
            ProgressiveSource: progSource,
            MessageName: messageName,
            IsMessage: true,
            Channel: channel);
    }

    /// <summary>信号和报文沿用同款细线与实心圆点，分图、叠图只区分曲线颜色。</summary>
    internal static void ConfigureWaveform(ScottPlot.Plottables.Scatter scatter, Color color)
    {
        scatter.LineColor = color;
        scatter.LineWidth = 1.5f;
        scatter.MarkerSize = 6f;
        scatter.MarkerShape = MarkerShape.FilledCircle;
        scatter.MarkerColor = color;
    }

    /// <summary>
    /// v3.62.0 MINOR: Populate a Plot with chart data (Scatter + axes + LabelFormatter).
    /// Called by View code-behind to populate the WpfPlot's internal Plot.
    /// <para>
    /// Task 6 修复：本方法必须幂等。AvalonDock 的 Float/DockAll 会触发
    /// <c>Loaded</c>，<c>TraceViewerView.OnChartPlotLoaded</c> 因此会再次调用这里。
    /// 已为该数据源添加过 Scatter 时不重复添加，也不调用 <c>AutoScale()</c>
    /// （否则会把用户当前缩放重置掉）。
    /// </para>
    /// </summary>
    /// <returns>
    /// 本次是否新增了 Scatter。首次填充返回 <c>true</c>，重复调用返回 <c>false</c>；
    /// 视图据此决定是否挂接“填充完成”回调与初始 Y 轴适配。
    /// </returns>
    public bool PopulatePlot(Plot plot, TraceChartSeries series)
    {
        ArgumentNullException.ThrowIfNull(plot);
        ArgumentNullException.ThrowIfNull(series);
        // 信号序列必须有 Signal；报文接收点序列（IsMessage）故意没有 Signal。
        if (series.Source is null) return false;
        if (series.Signal is null && !series.IsMessage) return false;
        if (series.ProgressiveSource is null)
        {
            // 没有数据源就无法绘图；记录出来，避免图表空白却无人知道原因。
            _logger.LogWarning(
                "PopulatePlot skipped: series {EffectiveKey} has no ProgressiveSource",
                series.EffectiveKey);
            return false;
        }

        // 以数据源对象身份识别“这个 Plot 是否已经为当前 series 画过”。
        // Scatter.Data 就是传入的 IScatterSource，重复 Loaded 时引用相同。
        var existing = plot.GetPlottables()
            .OfType<ScottPlot.Plottables.Scatter>()
            .FirstOrDefault(candidate => ReferenceEquals(candidate.Data, series.ProgressiveSource));

        var added = existing is null;
        var scatter = existing ?? plot.Add.Scatter(series.ProgressiveSource);
        ConfigureWaveform(scatter, series.Color);

        // X-axis LabelFormatter (wall-clock or elapsed)
        var tickGen = plot.Axes.Bottom.TickGenerator;
        var labelFormatterProp = tickGen.GetType().GetProperty("LabelFormatter");
        if (labelFormatterProp != null && labelFormatterProp.PropertyType == typeof(Func<double, string>))
        {
            // 统一时间格式化：与 AI chat system prompt / 工具 *_label 走同一个
            // TraceTimeFormatter，三路完全一致。
            Func<double, string> formatter = x =>
                TraceTimeFormatter.Format(x, series.Source?.WallClockOrigin);
            labelFormatterProp.SetValue(tickGen, formatter);
        }

        // Y 轴初始范围只在首次填充时设置；重挂载保留用户当前缩放。
        // 数据填充完成后 OnCompleted 回调会精确适配。
        // 恢复中的 series 在 PlotReady 之前不得被 AutoScale 改 X（spec §4.5）。
        // 重排导致容器重建时同样不能 AutoScale：用户当前的缩放被抹掉，
        // 改回重排前登记的范围（见 WatchFlow.ReorderSeriesToMatchWatchList）。
        var restoredX = false;
        if (added && !IsViewportRestorePending(series.EffectiveKey))
        {
            if (TryTakeReorderXAxis(series.EffectiveKey, out var range))
            {
                plot.Axes.SetLimitsX(range.Min, range.Max);
                restoredX = true;
            }
            else
            {
                AutoScaleDataPlottablesOnly(plot);
            }
        }

        if (series.IsMessage)
        {
            // 报文车道 Y = 累计接收帧数：0 起步、整数刻度。序列自带已知帧总数，
            // 初始上界直接取 N——渐进填充期间 y=2..k 的点也必须落在视口内；
            // 完成后由完成回调按实际值收紧（TraceViewerView.TryComputeCompletionYRange）。
            plot.Axes.Left.Label.Text = "累计帧数";
            // ScottPlot 默认字体（Segoe UI）不含中文字形，中文标签会渲染成「□□□□」。
            // 按标签字符集自选系统字体，避免轴标题变方框。
            plot.Axes.Left.Label.SetBestFont();
            plot.Axes.Left.TickGenerator = new ScottPlot.TickGenerators.NumericAutomatic
            {
                IntegerTicksOnly = true,
            };
            if (added)
                plot.Axes.SetLimitsY(0, Math.Max(1, series.XValues.Count));
            // 渐进填充完成前 AutoScale 拿不到 X 范围：用帧时间戳设定初始视口。
            if (added && !restoredX && series.XValues.Count > 0)
            {
                var xMin = series.XValues[0];
                var xMax = series.XValues[^1];
                if (xMax > xMin) plot.Axes.SetLimitsX(xMin, xMax);
            }
        }

        return added;
    }

    /// <summary>
    /// 只按「数据」类 plottable 自动缩放，排除锚线（<see cref="ScottPlot.Plottables.VerticalLine"/>）。
    /// <para>
    /// ScottPlot 的 <c>Axes.AutoScale()</c> 会把 VerticalLine 的 X 也算进范围。
    /// 锚点是窗口级状态，跨 trace 保留；换 trace 后旧锚点（例如 350s）会把新 trace
    /// 的图 X 轴拉成 0..350s，真实数据被压成左边一条。实测：数据 0..3 + 锚线 350
    /// → AutoScale 后 X 变成 -17.5..367.5。
    /// </para>
    /// </summary>
    internal static void AutoScaleDataPlottablesOnly(Plot plot)
    {
        var dataPlottables = plot.GetPlottables()
            .Where(p => p is not ScottPlot.Plottables.VerticalLine)
            .ToList();
        if (dataPlottables.Count == 0)
        {
            plot.Axes.AutoScale();
            return;
        }
        plot.Axes.AutoScale(dataPlottables);
    }

    /// <summary>
    /// 曲线标题：<c>源.报文名.信号</c>。
    /// <para>
    /// 报文名给人类看，CAN ID 唯一且稳定——报文名缺失（legacy / 手工构造的
    /// series）时退化成裸 CAN ID，不渲染空占位段。与
    /// <c>NmDisplayName.Of</c> 同一条约定。
    /// </para>
    /// </summary>
    internal static string BuildChartDisplayName(
        string sourceName, string idHex, string signalName, string? messageName)
        => string.IsNullOrEmpty(messageName)
            ? sourceName + "." + idHex + "." + signalName
            : sourceName + "." + messageName + "." + signalName;

    private static string FormatCanIdHex(uint id)
    {
        const uint IdeBit = 0x80000000u;
        return (id & IdeBit) == 0
            ? "0x" + id.ToString("X3", CultureInfo.InvariantCulture)
            : "0x" + id.ToString("X8", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 重新解析时定位报文：优先按 <see cref="TraceChartSeries.MessageName"/>
    /// （标准/扩展同数值时唯一可靠），退化到裸 ID 匹配（旧 series 没有名字）。
    /// </summary>
    private static Message? ResolveMessageForChart(
        DbcDocument dbc, TraceChartSeries series, uint lookupId)
    {
        if (!string.IsNullOrEmpty(series.MessageName))
        {
            var byName = dbc.Messages.FirstOrDefault(m =>
                string.Equals(m.Name, series.MessageName, StringComparison.Ordinal)
                && (m.Id & 0x7FFFFFFFu) == lookupId);
            if (byName is not null) return byName;
        }
        return dbc.Messages.FirstOrDefault(m => (m.Id & 0x7FFFFFFFu) == lookupId);
    }

    public void PlotSignal(TraceChartSeries series)
    {
        ArgumentNullException.ThrowIfNull(series);
        if (!series.IsPlotPending) return;

        var dot = series.SignalKey.IndexOf('.');
        if (dot <= 0) return;
        var idHexStr = series.SignalKey.Substring(0, dot);
        if (!idHexStr.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return;
        if (!uint.TryParse(idHexStr.AsSpan(2),
                           System.Globalization.NumberStyles.HexNumber,
                           null, out var canId)) return;
        var lookupId = canId & 0x7FFFFFFFu;

        var source = _registry.Sources.FirstOrDefault(s => s.SourceId == series.SourceId);
        if (source is null) return;

        var dbc = _dbcService.Current;
        if (dbc is null) return;
        var sig = series.Signal;
        if (sig is null) return;

        var msg = ResolveMessageForChart(dbc, series, lookupId);
        if (msg is null) return;
        var built = BuildOneChartSeriesForSource(
            source, sig, lookupId, idHexStr, series.SignalKey.Substring(dot + 1),
            (msg.Id & 0x80000000u) != 0, msg.Name, series.Channel);
        if (built is null) return;

        var idx = ChartViewModel.Series.IndexOf(series);
        if (idx < 0) return;
        ChartViewModel.Series[idx] = built;
        ChartViewModel.SyncYAxes();
        ChartViewModel.SyncXAxis(built.XValues[0], built.XValues[built.XValues.Count - 1]);
    }
}
