using System.Globalization;
using System.Net;
using System.Text.Json;
using PeakCan.Host.Core.HIL.Regression;
using PeakCan.Host.Infrastructure.HIL;

namespace PeakCan.Host.Cli;

internal static class HilCiDiagnosisReport
{
    private const string JsonName = "diagnosis.json";
    private const string HtmlName = "diagnosis.html";

    private const string ZipName = "diagnosis.zip";

    internal static void CheckPaths(string directory, string gate, bool evidence)
    {
        if (Directory.Exists(gate) || File.Exists(directory) ||
            Path.TrimEndingDirectorySeparator(directory).Equals(gate, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Invalid regression report or diagnosis directory.");
        string[] outputs = evidence ? [JsonName, HtmlName, ZipName] : [JsonName, HtmlName];
        foreach (var name in outputs)
        {
            var path = Path.Combine(directory, name);
            if (path.Equals(gate, StringComparison.OrdinalIgnoreCase) || Path.Exists(path))
                throw new IOException($"Diagnosis output already occupied: {path}");
        }
    }

    internal static void Write(string directory, HilCiDiagnosis report, HilCiEvidence? evidence)
    {
        HilAtomicFile.Write(Path.Combine(directory, JsonName), json =>
        {
            JsonSerializer.Serialize(json, report, HilCiDiagnosisFile.Options);
            HilAtomicFile.Write(Path.Combine(directory, HtmlName), html =>
            {
                if (evidence is null)
                {
                    using var writer = new StreamWriter(html, leaveOpen: true);
                    WriteHtml(writer, report, null);
                    return;
                }
                using var buffer = new MemoryStream();
                using (var writer = new StreamWriter(buffer, leaveOpen: true)) WriteHtml(writer, report, evidence);
                var page = buffer.ToArray();
                html.Write(page);
                html.Flush();
                HilAtomicFile.Write(Path.Combine(directory, ZipName), zip => evidence.Write(zip, page), overwrite: false, default);
            }, overwrite: false, default);
        }, overwrite: false, default);
    }

    private static string Encode(string text) => WebUtility.HtmlEncode(text);

    private static void WriteHtml(TextWriter writer, HilCiDiagnosis report, HilCiEvidence? evidence)
    {
        var target = report.Periods[^1];
        var counts = target.Summary;
        writer.Write(Header);
        writer.Write($"""
            <header><div><small>PEAKCAN · HIL / CI</small><h1>回归诊断</h1></div>
            <strong class="{(report.Passed ? "ok" : "bad")}">准入{(report.Passed ? "通过" : "未通过")}</strong></header>
            <p>基线 {Encode(Version(report.BaselineVersion))} · {report.BaselineRunIds.Length} 轮
            &nbsp; → &nbsp; 目标 {Encode(Version(target.Version))} · {target.Rounds} 轮</p>
            """);
        if (!report.Passed)
            writer.Write($"<p class=warn>拦截原因　{Encode(string.Join("、", report.BlockedBy.Select(HilCiText.Reason)))}</p>");
        if (report.InputsChanged)
            writer.Write("<p class=warn>基线与目标输入不同。准入统计沿用现行策略，耗时超阈项需核对输入变化。</p>");
        writer.Write($"""
            <dl><div><dt>新增失败</dt><dd>{counts.NewFailures}</dd></div>
            <div><dt>持续失败</dt><dd>{counts.StillFailing}</dd></div>
            <div><dt>偶发失败</dt><dd>{target.Intermittent}</dd></div>
            <div><dt>性能退化</dt><dd>{counts.Slower}</dd></div>
            <div><dt>待核对</dt><dd>{counts.Review}</dd></div></dl>
            <p>准入计数相对基线。偶发失败可能同时计入新增或持续失败。耗时增长须同时达到 {report.Policy.MinMs} ms 和 {report.Policy.MinPercent}%。</p>
            """);

        if (evidence is not null)
        {
            var hits = report.Findings.SelectMany(f => f.Hits.Select(h => evidence.Find(f, h.Round))).ToArray();
            var description = $"命中 {hits.Length} 次，含报文 {hits.Count(h => h.Frames.Length > 0)} 次，" +
                $"有对照 {hits.Count(h => h.Reference is not null)} 次 · " +
                (evidence.Payloads ? "允许附原始 HEX，分享前请复核" : "HEX 已隐藏");
            writer.Write($"<p>在 HIL → 历史 → 导入 CI 诊断中打开 diagnosis.zip。{description}。</p>");
            Console.WriteLine($"Evidence: {ZipName} ({description})");
        }
        if (report.Periods.Length > 1)
        {
            writer.Write("""
                <h2>跨批次趋势</h2><p>按同一份基线和本次阈值重新计算。最后一行为本次目标。</p>
                <div class=table><table><thead><tr><th>版本</th><th>完成时间 UTC</th><th>轮数</th><th>新增失败</th>
                <th>持续失败</th><th>偶发失败</th><th>失败率上升</th><th>性能退化</th><th>耗时波动</th><th>待核对</th></tr></thead><tbody>
                """);
            foreach (var period in report.Periods)
            {
                var summary = period.Summary;
                writer.Write($"""
                    <tr><th scope=row>{Encode(Version(period.Version))}</th>
                    <td>{period.CompletedUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}</td>
                    <td>{period.Rounds}</td><td>{summary.NewFailures}</td><td>{summary.StillFailing}</td>
                    <td>{period.Intermittent}</td><td>{period.Worsened}</td><td>{summary.Slower}</td>
                    <td>{period.Spikes}</td><td>{summary.Review}</td></tr>
                    """);
            }
            writer.Write("</tbody></table></div>");
        }

        writer.Write("<h2>本批排查清单</h2>");
        if (report.Findings.Length == 0)
            writer.Write("<p>本次没有发现需要排查的异常、待核对项或上批恢复项。</p>");
        else
        {
            var hasHistory = report.Periods.Length > 1;
            var guidance = hasHistory ? "趋势与上一批比较。复现表示上批正常，更早批次出现过同类异常。" :
                "本次未提供历史目标。添加历史快照可区分新增、持续和恢复。";
            writer.Write($"<p>{guidance}命中比例按实际执行轮数计算。</p><p>");
            foreach (var (trend, count) in report.Trends.OrderBy(pair => pair.Key))
                writer.Write($"<span>{HilCiText.Trend(trend)} {count}</span> ");
            writer.Write("</p><div class=table><table><thead><tr><th>用例与步骤</th><th>相对基线</th>");
            if (hasHistory) writer.Write("<th>趋势</th><th>上批</th>");
            writer.Write("<th>本批</th><th>本批命中轮次与耗时</th></tr></thead><tbody>");
            foreach (var finding in report.Findings)
            {
                writer.Write($"<tr><th scope=row>{Encode(finding.CaseId)}<br><small>{Encode(Location(finding.Step))}</small></th>");
                writer.Write($"<td>{Baseline(finding.Current)}</td>");
                if (hasHistory) writer.Write($"<td>{HilCiText.Trend(finding.Trend)}</td><td>{Describe(finding.Previous)}</td>");
                writer.Write($"<td>{Describe(finding.Current)}</td><td>");
                var hits = finding.Hits;
                if (hits.Length == 0) writer.Write("—");
                else
                {
                    var worst = hits.MaxBy(h => h.ElapsedMs)!;
                    if (hits.Length > 1) writer.Write($"<details><summary>共 {hits.Length} 轮，可展开查看<br>{Hit(worst)}</summary>");
                    writer.Write(string.Join("<br>", hits.Select(Hit)));
                    if (hits.Length > 1) writer.Write("</details>");
                }
                writer.Write("</td></tr>");
            }
            writer.Write("</tbody></table></div>");
        }
        writer.Write("""
            <footer>仅根据快照的状态和耗时分析。无法确认具体超时原因或接收间隔变化。请在桌面端核对原始记录。
            <br>表中增量相对基线 P50，失败耗时不参与增幅计算。完整数据见同目录 diagnosis.json。</footer></main></html>
            """);
    }

    private static string Version(string value) => string.IsNullOrWhiteSpace(value) ? "未标注" : value;

    private static string Hit(HilCiHit hit) => $"第 {hit.Round} 轮" +
        (hit.ElapsedMs is { } elapsed ? $" · {elapsed} ms" : "") +
        (hit.DeltaMs is { } delta ? $" (+{delta} ms)" : "");

    private static string Location(HilStepPosition? step) => step is { } s
        ? $"{s.Path ?? s.Index.ToString(CultureInfo.InvariantCulture)} · {s.Label ?? s.Kind.ToString()}" +
            (s.Iteration is { } n ? $" · 迭代 {n}" : "") +
            (s.Channel is { } channel ? $" · {channel}" : "") + (s.Port is { } port ? $" · {port}" : "")
        : "用例级结果";

    private static string Baseline(HilCiSample? sample) =>
        HilCiText.RelativeToBaseline(sample) + (sample?.BaselineP50Ms is { } p50 ? $"<br><small>P50 {p50} ms</small>" : "");

    private static string Describe(HilCiSample? sample) =>
        HilCiText.Describe(sample) + (sample?.Worsened == true ? "<br>失败率上升" : "") +
        (sample?.P50Ms is { } p50 ? $"<br><small>P50 {p50} ms</small>" : "");

    private const string Header = """
        <!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'">
        <title>PeakCan · HIL 回归诊断</title><style>
        body{margin:0;background:#f3f6fa;color:#183048;font:15px/1.65 system-ui,"Microsoft YaHei",sans-serif;font-variant-numeric:tabular-nums}
        main{max-width:1160px;margin:auto;padding:clamp(16px,4vw,48px)}header,dl{display:flex;align-items:center;gap:12px;flex-wrap:wrap}
        header{justify-content:space-between;border-top:4px solid #007b7d;padding-top:20px}h1,dd{margin:0;font-size:30px;font-weight:700}
        h2{font-size:20px;margin:30px 0 8px}strong,span,dl div,.table,.warn{border-radius:8px}strong,span{display:inline-block;padding:5px 12px}
        .ok{color:#085f51;background:#d6f4ed}.bad,.warn{color:#922522;background:#ffebe5}.warn{padding:12px}
        p,small,footer{color:#465f76}dl div,.table{background:white;border:1px solid #dce5ed}dl div{flex:1 1 118px;padding:14px 18px}
        span{background:#dfeaf5;margin-bottom:4px}.table{overflow:auto}table{width:100%;border-collapse:collapse;text-align:left;font-size:14px}
        th,td{padding:12px;vertical-align:top;border-bottom:1px solid #e0e8ef;min-width:5em}thead{background:#e9f0f6}
        tbody th{min-width:9em;max-width:22em;overflow-wrap:anywhere}tbody tr:hover{background:#f1f9fa}
        summary{cursor:pointer;color:#07656a}footer{margin-top:24px;font-size:13px}
        p{overflow-wrap:anywhere}details{min-width:12em}td small{white-space:nowrap}
        @media print{main{padding:0}body{background:white}tr{break-inside:avoid}.table{overflow:visible}th,td{min-width:0;padding:4px}}
        </style><main>
        """;
}
