using System.Globalization;
using System.Text;

namespace PeakCan.Host.App.Services.HilHistory;

internal static partial class HilEvidenceReport
{
    internal static byte[] Render(HilTimingDocument document, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var session = document.Session;
        var analysis = document.Analysis;
        var message = document.Message;
        var run = session.Current.Origin;
        var html = new StringBuilder(Header.Replace("故障分析报告", "步骤耗时分析", StringComparison.Ordinal));
        html.Append(CultureInfo.InvariantCulture, $"<p>{H(run.Suite)}　·　{H(run.Mode)}　·　本轮 {run.CompletedUtc:yyyy-MM-dd HH:mm:ss.fff} UTC")
            .Append(session.Reference is { } priorRun ? $"　·　对照 {priorRun.Origin.CompletedUtc:yyyy-MM-dd HH:mm:ss.fff} UTC" : "")
            .Append(CultureInfo.InvariantCulture, $"</p><p>{H(session.Title)}　·　{H(session.Location)}　·　{session.Current.Step.Kind}</p>")
            .Append(CultureInfo.InvariantCulture, $"<p>{H(HilTimingMetrics.Summary(analysis))}</p></header>")
            .Append("<section><h2>步骤对照（ms）</h2>")
            .Append(CultureInfo.InvariantCulture, $"<p>{H(HilTimingMetrics.DescribeClocks(analysis.Current, analysis.Reference, analysis.SameRequest))}</p>")
            .Append(CultureInfo.InvariantCulture, $"<p>分项增幅阈值　{session.MinMs} ms 且 {session.MinPercent}%　·　最大间隔和帧数仅统计 {H(message?.Key.ToString() ?? "当前报文")}。</p>")
            .Append("<div><table><tr><th>轮次</th><th>步骤耗时</th><th>发送调用</th><th>调用至响应</th><th>返回后等待</th><th>最大间隔</th><th>帧数</th></tr>");
        foreach (var row in HilTimingMetrics.Rows(analysis, message))
            html.Append(CultureInfo.InvariantCulture, $"<tr><td>{H(row.Label)}</td><td>{row.Duration}</td><td>{row.Send}</td><td>{row.Response}</td><td>{row.Wait}</td><td>{row.Maximum}</td><td>{row.Count}</td></tr>");
        html.Append("</table></div>")
            .Append(session.Payloads ? "<strong>含原始 HEX，分享前请复核。</strong>" : "原始 HEX 已隐藏。")
            .Append("步骤名称和信号值仍可能涉及敏感信息。</section>");

        if (session.Wave is { } wave && document.Result is { } result)
        {
            html.Append(CultureInfo.InvariantCulture, $"<section><h2>信号对比　{H(wave.Signal)} {H(wave.Unit)}</h2><p>容差 {wave.Tolerance:G6}　·　")
                .Append(result.MaxDelta is { } peak ? $"最大绝对差 {peak:G6}　·　超差 {result.Differences.Count} 处" : "没有重叠的有效样本")
                .Append(CultureInfo.InvariantCulture, $"</p><strong>{H(session.Current.Label)}</strong>　<b>{H(session.Reference!.Label)}</b>　阴影表示超差区间，横轴从各自的步骤接收起点算起（ms）。");
            AppendPlot(html, result, fromStart: true);
            AppendIntervals(html, result, -1, "本轮", "对照");
            html.Append("</section>");
        }

        ct.ThrowIfCancellationRequested();
        if (message is not null)
        {
            html.Append(CultureInfo.InvariantCulture, $"<section><h2>报文　{message.Key}</h2>");
            AppendTimingFrames(html, analysis.Current, message.Current, true, session.Selection);
            if (analysis.Reference is { } prior)
                AppendTimingFrames(html, prior, message.Reference, false, session.Selection);
            html.Append("</section>");
        }
        else html.Append("<section>步骤内没有新增的有效数据帧。</section>");
        html.Append("<footer>离线报告 · 接收间隔来自设备时钟，发送调用与响应回调来自主机时钟。校验值用于检查完整性，不能证明来源。</footer></main></body></html>");
        return Encoding.UTF8.GetBytes(html.ToString());
    }

    private static void AppendTimingFrames(StringBuilder html, HilTimingWindow window, HilIntervalStats stats,
        bool primary, HilTimingSelection? selection)
    {
        html.Append(CultureInfo.InvariantCulture, $"<h3>{H(window.Label)}　·　端口 0x{window.Bounds.Handle:X}　·　{stats.Frames.Length} 帧</h3>");
        if (stats.Frames.Length == 0) return;
        var selected = selection?.Primary == primary ? selection.Number : -1;
        var peak = stats.Frames.FirstOrDefault(f => f.IntervalUs.HasValue && f.IntervalUs == stats.MaxUs);
        html.Append("<div><table><tr><th>距起点 (ms)</th><th>接收间隔 (ms)</th><th>事件</th><th>原始数据 (HEX)</th></tr>");
        // 长窗口的静态报告优先保留所选帧、响应和最大间隔，ZIP 内保留整个步骤窗口。
        for (var i = 0; i < stats.Frames.Length; i++)
        {
            var frame = stats.Frames[i];
            bool response = ReferenceEquals(frame, window.ResponseFrame);
            bool maximum = ReferenceEquals(frame, peak);
            bool chosen = selected == frame.Frame.Number;
            if (i >= 100 && !response && !maximum && !chosen) continue;
            var note = (response ? "响应回调 " : "") + (maximum ? "最长间隔" : "");
            html.Append(chosen ? "<tr class=on>" : "<tr>")
                .Append(CultureInfo.InvariantCulture, $"<td>{Ms(frame.OffsetUs)}</td><td>{HilTimingMetrics.Time(frame.IntervalUs)}</td><td>{note}</td><td><code>{H(frame.Frame.Hex)}</code></td></tr>");
        }
        html.Append("</table></div>");
        if (stats.Frames.Length > 100) html.Append("<p>列出前 100 帧、选中帧、响应帧及首个最长间隔。完整步骤窗口可通过 ZIP 分享。</p>");
    }
}
