using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using PeakCan.Host.Infrastructure.HIL;

namespace PeakCan.Host.App.Services.HilHistory;

internal static partial class HilEvidenceReport
{
    internal static void WriteDiagnosis(string path, HilDiagnosisSummary summary, IReadOnlyList<HilDiagnosisItem> items,
        string filter, bool archive, CancellationToken ct)
    {
        HilAtomicFile.Write(path, stream =>
        {
            if (!archive)
            {
                WriteOverview(stream, summary, items, filter, false, ct);
                return;
            }
            using var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
            using (var index = zip.CreateEntry("index.html", CompressionLevel.Fastest).Open())
                WriteOverview(index, summary, items, filter, true, ct);
            for (var i = 0; i < items.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                using var part = zip.CreateEntry(PartName(i), CompressionLevel.Fastest).Open();
                using var writer = new StreamWriter(part, Encoding.UTF8, leaveOpen: true);
                WriteTitle(writer, summary, $"第 {i + 1} 项 · {items[i].Category}");
                WriteItem(writer, items[i], i);
                writer.Write(End);
            }
        }, overwrite: true, ct);
    }

    // 文件名只使用序号，避免套件中的标签、路径或重复用例名进入归档路径。
    private static string PartName(int index) => (index + 1).ToString("D3", CultureInfo.InvariantCulture) + ".html";
    private const string End = "<footer>仅用于复盘，不改变执行结果和 CI 判定。报告不包含原始报文或本机日志路径。</footer></main></body></html>";

    private static void WriteTitle(TextWriter output, HilDiagnosisSummary summary, string label)
    {
        output.Write(Header.Replace("故障分析报告", "批量回归诊断", StringComparison.Ordinal));
        output.Write($"<p>{H(summary.Title)}　·　{H(label)}</p>");
        var runs = summary.Result.Analysis.Target.Runs;
        output.Write($"本批完成时间　{runs[0].CompletedUtc:yyyy-MM-dd HH:mm:ss} 至 {runs[^1].CompletedUtc:yyyy-MM-dd HH:mm:ss} UTC");
        output.Write($"</header><section><h2>核对范围</h2><p>{H(summary.Coverage)}</p><p>{H(summary.Notice)}</p>{H(summary.Rules)}</section>");
    }

    private static void WriteOverview(Stream stream, HilDiagnosisSummary summary, IReadOnlyList<HilDiagnosisItem> items,
        string filter, bool archive, CancellationToken ct)
    {
        using var output = new StreamWriter(stream, Encoding.UTF8, leaveOpen: true);
        WriteTitle(output, summary, $"{filter} · {items.Count} 项");
        if (items.Count == 0) output.Write("<section>当前筛选范围内没有可确认的异常。</section>");
        else
        {
            output.Write("<section><h2>排查顺序</h2><div><table><tr><th>序号</th><th>异常</th><th>用例与步骤</th><th>命中</th><th>影响最大轮次</th><th>影响</th></tr>");
            for (var i = 0; i < items.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = items[i];
                var link = archive ? PartName(i) : $"#issue-{i}";
                output.Write($"<tr><td><a href='{link}'>{i + 1}</a></td><td>{H(item.Category)}</td>");
                output.Write($"<td><a href='{link}'>{H(item.Title)}</a><br>{H(item.Location)}<br>{H(item.Detail)}</td>");
                output.Write($"<td>{H(item.Frequency)}</td><td>{H(item.Round)}</td><td>{H(item.Impact)}</td></tr>");
            }
            output.Write("</table></div></section>");
        }
        if (!archive)
        {
            for (var i = 0; i < items.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                WriteItem(output, items[i], i);
            }
        }
        output.Write(End);
    }

    private static void WriteItem(TextWriter output, HilDiagnosisItem item, int index)
    {
        output.Write($"<section id='issue-{index}'><h2>#{index + 1}　{H(item.Category)}　·　{H(item.Title)}</h2>");
        output.Write($"<p>{H(item.Location)}　·　{H(item.Detail)}　·　命中 {H(item.Frequency)}</p>");
        output.Write($"<p>{H(item.Suggestion)}</p><div><table><tr><th>本批轮次</th><th>对照</th><th>对照值 (ms)</th><th>本轮值 (ms)</th><th>增量 (ms)</th></tr>");
        foreach (var hit in item.Data.Hits)
        {
            var reference = item.Data.Kind switch
            {
                HilFindingKind.Interval => $"{(hit.IsBaseline ? "基线" : "本批")}第 {hit.Reference} 轮",
                HilFindingKind.Sustained => "基线 P50",
                _ => "超时步骤耗时"
            };
            output.Write(hit.Round == item.WorstRound ? "<tr class=on>" : "<tr>");
            output.Write($"<td>第 {hit.Round} 轮</td><td>{reference}</td><td>{HilTimingMetrics.Time(hit.BeforeUs)}</td>");
            output.Write($"<td>{Ms(hit.ValueUs)}</td><td>{HilTimingMetrics.Time(hit.ValueUs - hit.BeforeUs)}</td></tr>");
        }
        output.Write("</table></div></section>");
    }
}
