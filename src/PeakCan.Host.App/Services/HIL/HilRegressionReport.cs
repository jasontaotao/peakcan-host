using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using PeakCan.Host.Core.HIL.Regression;

namespace PeakCan.Host.App.Services.HilHistory;

internal static class HilRegressionReport
{
    internal const string InputWarning = "两次运行的输入指纹不同，差异也可能来自套件、DBC、日志或通道配置。";

    internal static string Render(HilRegressionResult result, string suiteName, string mode, CancellationToken ct)
    {
        var html = new StringBuilder("""
            <!doctype html><html lang="zh-CN"><head><meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>HIL 版本回归差异报告</title><style>
            body{max-width:1160px;margin:auto;padding:28px;color:#193449;background:#f4f7fa;font:15px/1.65 "Segoe UI","Microsoft YaHei",sans-serif;font-variant-numeric:tabular-nums}
            header{background:#18364e;border-top:5px solid #45b4ac;color:#fff;padding:18px 24px;border-radius:8px}
            h1{font-size:23px;margin:0 0 8px}h2{font-size:18px;margin:18px 0 8px}
            table{border-collapse:collapse;width:100%;text-align:left;background:white;font-size:14px}
            th,td{padding:9px;border-bottom:1px solid #dce4eb;overflow-wrap:anywhere}th{background:#e6eef5}
            small{display:block;color:#506578}strong,.bad{color:#a63616}.good{color:#036755}
            div{overflow:auto}tr{break-inside:avoid}footer{margin-top:16px;color:#526679}
            @media print{body{padding:0;background:white}header{color:#18364e;background:white}}
            </style></head><body><header><h1>HIL 版本回归差异报告</h1>
            """);
        html.Append(CultureInfo.InvariantCulture, $"{H(HilEvidenceSession.Safe(suiteName))}　·　{H(mode)}</header>")
            .Append("<h2>对比范围</h2><div><table><tr><th>运行</th><th>软件版本</th><th>完成时间（UTC）</th><th>用例数</th><th>耗时</th><th>输入指纹</th></tr>");
        AddRun("基线", result.Baseline);
        AddRun("目标", result.Target);
        html.Append("</table></div>");
        if (result.ChangedInputs) html.Append("<p><strong>" + InputWarning + "</strong></p>");
        html.Append(CultureInfo.InvariantCulture, $"<h2>{H(result.Summary)}</h2><p>仅在两侧步骤都通过时判断耗时退化，增加至少 {result.MinimumMs} ms 且增幅至少 {result.MinimumPercent}%。")
            .Append("待核对包括条件变化和不可比较项。下表包含全部结果。</p>")
            .Append("<div><table><thead><tr><th>判定</th><th>用例与步骤</th><th>基线</th><th>目标</th><th>耗时变化</th><th>依据</th></tr></thead><tbody>");
        foreach (var row in result.Rows)
        {
            ct.ThrowIfCancellationRequested();
            var style = row.Kind switch
            {
                HilRegressionKind.NewFailure or HilRegressionKind.Slower => "bad",
                HilRegressionKind.Fixed => "good",
                _ => ""
            };
            html.Append(CultureInfo.InvariantCulture, $"<tr><td class='{style}'>{row.Status}</td><td>{H(row.Title)}<small>{H(row.Location)}</small></td>")
                .Append(CultureInfo.InvariantCulture, $"<td>{H(row.Before)}</td><td>{H(row.After)}</td><td>{H(row.Delta)}</td><td>{H(row.Reason)}</td></tr>");
            if (html.Length > 8 * 1024 * 1024) throw new InvalidDataException("报告内容过大，请缩小测试范围。");
        }
        return html.Append("</tbody></table></div><footer>软件版本为人工标注。用例文本和测量值仍可能包含敏感信息，分享前请复核。</footer></body></html>").ToString();

        void AddRun(string label, HilRegressionSnapshot run)
        {
            var version = string.IsNullOrWhiteSpace(run.Version) ? "未标注" : H(run.Version);
            html.Append(CultureInfo.InvariantCulture, $"<tr><td>{label}</td><td>{version}</td><td>{run.CompletedUtc.ToUniversalTime():yyyy-MM-dd HH:mm:ss.fff}</td>")
                .Append(CultureInfo.InvariantCulture, $"<td>{run.Cases.Length}</td><td>{run.ElapsedMs} ms</td><td><code>{H(run.Fingerprint)}</code></td></tr>");
        }
    }

    private static string H(string? text) => WebUtility.HtmlEncode(text ?? "—");
}
