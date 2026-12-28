using System.Globalization;
using System.Net;
using System.Text;
using PeakCan.HIL.Core.HIL;

namespace PeakCan.Host.App.Services.HilHistory;

/// <summary>静态分享页只依赖证据快照，不引用运行目录、外部样式、脚本或网络资源。</summary>
internal static partial class HilEvidenceReport
{
    private const string Header = """
        <!doctype html><html lang="zh-CN"><head><meta charset="utf-8">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>HIL 故障分析报告</title><style>
        body{background:#f3f6f9;color:#1c3448;margin:0;font:15px/1.65 "Segoe UI","Microsoft YaHei",sans-serif;font-variant-numeric:tabular-nums}
        main{max-width:1024px;margin:auto;padding:24px}header,section{padding:24px;margin:0 0 16px;border-radius:10px;background:white;overflow-wrap:anywhere}
        header{background:#18364e;color:white;border-top:5px solid #42aca5}h1,h2,p{margin:0 0 10px}h1{font-size:26px}h2{font-size:19px}
        small{color:#bce9e6;letter-spacing:.08em}table{width:100%;border-collapse:collapse;text-align:left;margin:12px 0;font-size:14px}
        th,td{border-bottom:1px solid #dce5ed;padding:7px}th{background:#edf3f7}tr.on{background:#fff1d5}code{white-space:pre-wrap;word-break:break-all}
        strong{color:#aa3d15}b{color:#0967a7}svg{width:100%;font:12px sans-serif;fill:#435569}div{overflow-x:auto}footer{color:#526679}
        @media print{body{background:white}header,section{padding:12px;border:1px solid #d0dee7}header,small{color:#172e40}h2,tr,svg{break-inside:avoid}h2{break-after:avoid}}
        </style></head><body><main><header><small>PEAKCAN HOST　/　HIL</small><h1>故障分析报告</h1>
        """;

    internal static byte[] Render(HilEvidenceDocument document, HilRunDetail detail, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(detail);
        var data = document.Session;
        var run = data.Run;
        var cases = run.Cases ?? detail.Cases;
        var injectCount = cases.Count(c =>
            c.Steps.Any(s => s.Kind == TestCaseStepKind.InjectFault));
        var html = new StringBuilder(Header);
        html.Append(CultureInfo.InvariantCulture, $"<p>{H(run.Suite)}　·　{H(run.Mode)}　·　{run.CompletedUtc.ToUniversalTime():yyyy-MM-dd HH:mm:ss.fff} UTC</p>")
            .Append(CultureInfo.InvariantCulture, $"共 {run.TotalCases} 个用例　通过 {run.PassedCases}　失败 {run.FailedCases}　跳过 {run.SkippedCases}　耗时 {run.ElapsedMs} ms")
            .Append(run.Cancelled ? "　运行已取消" : "").Append("</header><section><h2>运行配置</h2>");
        if (run.BaselineUtc is { } baseline)
            html.Append(CultureInfo.InvariantCulture, $"<p>上次通过　{baseline.ToUniversalTime():yyyy-MM-dd HH:mm:ss.fff} UTC</p>");
        if (run.Settings is { } settings)
        {
            static string State(bool on) => on ? "开启" : "关闭";
            html.Append(CultureInfo.InvariantCulture, $"<p>用例报文记录 {State(settings.CaptureCaseLogs)}</p>");
            foreach (var bus in settings.Channels)
            {
                html.Append(CultureInfo.InvariantCulture, $"<p>{H(bus.Name)} → {H(bus.Handle)}　{bus.Protocol}　{H(bus.BaudRate)}</p>");
            }
        }
        else html.Append("<p>该条历史未记录通道配置。</p>");
        html.Append(CultureInfo.InvariantCulture, $"<p>含故障注入用例 {injectCount} 个</p>");
        html.Append(data.Payloads ? "<strong>包含原始报文 HEX，分享前请复核。</strong>" : "报文 HEX 已隐藏。")
            .Append("用例文本与测量值仍可能包含敏感信息。</section>");
        AppendInjectionCases(html, cases, ct);
        if (data.Wave is { } wave) AppendWave(html, wave, document.Result!, data);
        else html.Append("<section>未附波形，仅记录失败项及关联报文。</section>");

        for (var i = 0; i < data.Failures.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var item = data.Failures[i];
            var selected = data.SelectedFailure == i;
            html.Append(CultureInfo.InvariantCulture, $"<section><h2>#{i + 1}　{H(item.CaseName)}　{(selected ? "· 选中项" : "")}</h2>")
                .Append(CultureInfo.InvariantCulture, $"<p>用例 {H(item.CaseId)}　<strong>{H(item.Failed?.Message ?? item.Reason)}</strong></p>");
            if (item.Failed is { } step)
            {
                html.Append(CultureInfo.InvariantCulture, $"<p>{H(step.Label ?? step.Kind.ToString())}　路径 {H(step.Path ?? step.Index.ToString(CultureInfo.InvariantCulture))}")
                    .Append(step.Iteration is { } n ? $"　迭代 {n}" : "")
                    .Append(CultureInfo.InvariantCulture, $"　{H(step.Channel)}　{H(step.Port)}</p>");
                if (item.Boundary is { } span)
                    html.Append(CultureInfo.InvariantCulture, $"<p>接收边界 {Ms(span.StartUs)} 至 {Ms(span.EndUs)} ms{(span.FromFirstFrame ? "（步骤内首帧起）" : "")}</p>");
                html.Append("<table><tr><th>运行</th><th>期望值</th><th>实际值</th><th>步骤耗时</th></tr>");
                AppendStep(html, "本次失败", step);
                if (item.Previous is { } previous) AppendStep(html, "上次通过", previous);
                html.Append("</table>");
                if (item.Issue is not null) html.Append(CultureInfo.InvariantCulture, $"<p>不可比较 · {H(item.Issue)}</p>");
                AppendFrames(html, step, selected ? data.SelectedFrame : null);
            }
            html.Append("<p>硬件模式仅改变主机发送或接收路径，不等同于篡改 ECU 的物理接收。</p>");
            html.Append("</section>");
            if (html.Length > 8 * 1024 * 1024) throw new System.IO.InvalidDataException("HTML 报告过大。");
        }
        html.Append("<footer>离线报告 · 时间零点为选中帧。包内校验值用于检查文件完整性，不能证明来源。</footer></main></body></html>");
        return Encoding.UTF8.GetBytes(html.ToString());
    }

    private static void AppendInjectionCases(StringBuilder html, HilReviewCase[] cases, CancellationToken ct)
    {
        var injected = cases.Where(c =>
            c.Steps.Any(s => s.Kind == TestCaseStepKind.InjectFault)).ToArray();
        if (injected.Length == 0) return;
        html.Append("<section><h2>故障注入用例</h2>");
        foreach (var test in injected)
        {
            ct.ThrowIfCancellationRequested();
            html.Append(CultureInfo.InvariantCulture, $"<h3>{H(test.Name)}　用例 {H(test.Id)}</h3>")
                .Append("<div><table><tr><th>步骤</th><th>状态</th><th>方向</th><th>目标通道</th><th>故障类型</th></tr>");
            foreach (var step in test.Steps.Where(s => s.Kind == TestCaseStepKind.InjectFault))
            {
                var action = step.FaultAction;
                var type = action?.Type.ToString() ?? "—";
                var direction = action?.Direction.ToString() ?? "—";
                var channel = action?.TargetChannel ?? step.Channel ?? "默认通道";
                if (channel == "<default>") channel = "默认通道";
                var state = step.Status switch
                {
                    StepStatus.Passed => "已执行",
                    StepStatus.Skipped => "未执行",
                    StepStatus.Failed => "执行失败",
                    _ => "—"
                };
                html.Append(CultureInfo.InvariantCulture, $"<tr><td>{H(step.Label ?? step.Path ?? step.Index.ToString(CultureInfo.InvariantCulture))}</td>")
                    .Append(CultureInfo.InvariantCulture, $"<td>{state}</td>")
                    .Append(CultureInfo.InvariantCulture, $"<td>{H(direction)}</td><td>{H(channel)}</td><td>{H(type)}</td></tr>");
            }
            html.Append("</table></div>")
                .Append("<p>硬件模式仅改变主机发送或接收路径，不等同于篡改 ECU 的物理接收。</p></section>");
        }
    }

    private static void AppendStep(StringBuilder html, string title, HilReviewStep step) =>
        html.Append(CultureInfo.InvariantCulture, $"<tr><td>{title}</td><td>{H(step.Expected)}</td><td>{H(step.Actual)}</td><td>{step.ElapsedMs} ms</td></tr>");

    private static void AppendFrames(StringBuilder html, HilReviewStep step, int? selected)
    {
        if (step.FramesExcluded) html.Append("<p>已排除端口不匹配的报文。</p>");
        if (step.Frames.Length == 0) { html.Append("<p>无关联帧。</p>"); return; }
        html.Append("<div><table><tr><th>#</th><th>通道时钟</th><th>端口</th><th>CAN ID</th><th>标志</th><th>HEX</th></tr>");
        for (var j = 0; j < step.Frames.Length; j++)
        {
            var f = step.Frames[j];
            html.Append(j == selected ? "<tr class=on>" : "<tr>")
                .Append(CultureInfo.InvariantCulture, $"<td>{f.Number}</td><td>{H(f.Time)}</td><td>{f.Port}</td><td>{f.Identifier}</td>")
                .Append(CultureInfo.InvariantCulture, $"<td>{H(f.Flags)}</td><td><code>{H(f.Hex)}</code></td></tr>");
        }
        html.Append("</table></div>");
    }

    private static void AppendWave(StringBuilder html, HilEvidenceWave wave, HilWaveResult result, HilEvidenceSession data)
    {
        var alignment = wave.Alignment.Caption();
        var frame = data.Failures[data.SelectedFailure].Failed!.Frames[data.SelectedFrame!.Value];
        html.Append(CultureInfo.InvariantCulture, $"<section><h2>波形对比　{H(wave.Signal)} {H(wave.Unit)}</h2>")
            .Append(CultureInfo.InvariantCulture, $"<p>失败项 #{data.SelectedFailure + 1}　·　第 {frame.Number} 帧　·　{frame.Port}　{frame.Identifier}</p>")
            .Append(CultureInfo.InvariantCulture, $"<p>{alignment}对齐　·　手动偏移 {Ms(wave.OffsetUs)} ms　·　通过曲线总偏移 {Ms(result.BaselineShiftUs)} ms　·　容差 {wave.Tolerance:G6}　·　")
            .Append(result.MaxDelta is { } max ? $"最大绝对差 {max:G6}　·　超差 {result.Differences.Count} 处" : "没有重叠的有效样本")
            .Append("</p><strong>失败</strong>　<b>通过</b>　阴影表示超差区间，横轴为相对选中帧的时间（ms）。");
        AppendPlot(html, result);
        AppendIntervals(html, result, wave.Focus, "失败", "通过");
        html.Append("</section>");
    }

    private static void AppendIntervals(StringBuilder html, HilWaveResult result, int focus, string current, string reference)
    {
        if (result.Differences.Count > 0)
        {
            html.Append(CultureInfo.InvariantCulture, $"<div><table><tr><th>#</th><th>起止 (ms)</th><th>{current}起点值</th><th>{reference}起点值</th><th>峰值差</th></tr>");
            for (var i = 0; i < result.Differences.Count; i++)
            {
                if (i >= 100 && i != focus) continue;
                var d = result.Differences[i];
                html.Append(focus == i ? "<tr class=on>" : "<tr>")
                    .Append(CultureInfo.InvariantCulture, $"<td>{i + 1}</td><td>{Ms(d.StartUs)} 至 {Ms(d.EndUs)}</td>")
                    .Append(CultureInfo.InvariantCulture, $"<td>{result.Failed.ValueAt(d.StartUs):G6}</td><td>{result.Passed.ValueAt(d.StartUs):G6}</td><td>{d.Peak:G6}</td></tr>");
            }
            html.Append("</table></div>");
            if (result.Differences.Count > 100) html.Append("<p>表格只列前 100 处和当前选中项。导入 ZIP 可逐项查看。</p>");
        }
    }

    private static void AppendPlot(StringBuilder html, HilWaveResult result, bool fromStart = false)
    {
        var a = result.Failed;
        var b = result.Passed;
        var left = fromStart ? 0L : Math.Min(a.First, b.First);
        var right = Math.Max(a.Last, b.Last);
        var values = a.Points.Concat(b.Points).Select(p => p.Value).Where(double.IsFinite);
        var low = values.Min();
        var high = values.Max();
        int X(long us) => 70 + (int)Math.Round(800d * (us - left) / Math.Max(1L, right - left));
        int Y(double value) => high == low ? 98 : 174 - (int)Math.Round(152 * ((value - low) / (high - low)));
        html.Append("<svg viewBox='0 0 940 218' role='img' aria-label='两轮信号波形对比'>")
            .Append("<rect x='70' y='14' width='800' height='168' fill='#f3f6f9'/>");
        var end = -1;
        foreach (var d in result.Differences)
        {
            var start = Math.Max(end, X(d.StartUs));
            var stop = Math.Max(X(d.StartUs) + 1, X(d.EndUs));
            if (stop <= start) continue;
            html.Append(CultureInfo.InvariantCulture, $"<rect x='{start}' y='14' width='{stop - start}' height='168' fill='#fbd8b9'/>");
            end = stop;
        }
        html.Append(CultureInfo.InvariantCulture, $"<text x='2' y='26'>{high:G5}</text><text x='2' y='176'>{low:G5}</text>")
            .Append(CultureInfo.InvariantCulture, $"<text x='70' y='204'>{Ms(left)}</text><text x='870' y='204' text-anchor='end'>{Ms(right)}</text>")
            .Append(CultureInfo.InvariantCulture, $"<path d='M{X(0)} 14V182' stroke='#718597' stroke-dasharray='4 4'/>");
        if (X(0) is > 150 and < 790)
            html.Append(CultureInfo.InvariantCulture, $"<text x='{X(0)}' y='204' text-anchor='middle'>0</text>");
        Curve(a, "#aa3d15", "");
        Curve(b, "#0967a7", "stroke-dasharray='7 4'");
        html.Append("</svg>");

        void Curve(HilWaveSeries series, string color, string dash)
        {
            html.Append(CultureInfo.InvariantCulture, $"<path fill='none' stroke='{color}' {dash} stroke-width='2' stroke-linecap='round' d='");
            var valid = false;
            for (var i = 0; i < series.Points.Count; i++)
            {
                var x = X(series.Time(i));
                var value = series.Points[i].Value;
                if (valid) html.Append(CultureInfo.InvariantCulture, $"H{x}");
                if (double.IsFinite(value)) html.Append(valid ? $"V{Y(value)}" : $"M{x} {Y(value)}h0");
                valid = double.IsFinite(value);
            }
            html.Append("'/>");
        }
    }

    private static string H(string? value) => WebUtility.HtmlEncode(value ?? "—");
    private static string Ms(long us) => (us / 1000m).ToString("0.###", CultureInfo.InvariantCulture);
}
