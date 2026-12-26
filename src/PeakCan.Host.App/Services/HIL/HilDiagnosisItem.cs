using System.Globalization;
using PeakCan.Host.Core.HIL.Regression;

namespace PeakCan.Host.App.Services.HilHistory;

public sealed class HilDiagnosisItem
{
    internal HilDiagnosisItem(HilBatchFinding finding) => Data = finding;
    internal HilBatchFinding Data { get; }

    internal static string Label(HilFindingKind kind) => kind switch
    {
        HilFindingKind.Timeout => "偶发超时",
        HilFindingKind.Sustained => "持续退化",
        _ => "间隔增长"
    };

    public string Category => Label(Data.Kind);
    public string Title => $"{Data.Row.CaseId} · {Step.Label ?? Step.Kind.ToString()}";
    private HilStepPosition Step => Data.Row.Step!.Value;
    public string Location => $"步骤 {Step.Path ?? Step.Index.ToString(CultureInfo.InvariantCulture)}" +
        (Step.Iteration is { } n ? $" · 迭代 {n}" : "") +
        (Step.Channel is { } name ? $" · {name}" : "") +
        (Step.Port is { } port ? $" → {port}" : Data.Handle is { } h ? $" → 0x{h:X}" : "");
    public string Frequency => $"{Data.Hits.Length}/{Data.Samples}";
    public int WorstRound => Data.Worst.Round;
    public string Impact => (Data.Kind == HilFindingKind.Timeout ? "" : "+") +
        HilTimingMetrics.Time(Data.Worst.ImpactUs) + " ms";
    public string Detail => Data.Kind switch
    {
        HilFindingKind.Timeout => $"共失败 {Data.Row.Target.Failed} 次，确认超时 {Data.Hits.Length} 次",
        HilFindingKind.Sustained => $"基线 P50 {HilTimingMetrics.Time(Data.Worst.BeforeUs)} → {HilTimingMetrics.Time(Data.Worst.ValueUs)} ms",
        _ => $"{Data.Message} · {HilTimingMetrics.Time(Data.Worst.BeforeUs)} → {HilTimingMetrics.Time(Data.Worst.ValueUs)} ms"
    };
    public string Round => $"第 {WorstRound} 轮";
    public string Suggestion => Data.Kind switch
    {
        HilFindingKind.Timeout => "查看超时轮的失败原因和关联帧，核对是否收到预期响应。",
        HilFindingKind.Sustained => "选取较早的完整通过轮，检查发送调用与响应等待的增幅。",
        _ => "在耗时分析中查看最长间隔的结束帧，核对相邻数据和信号变化。"
    };
}

internal sealed class HilDiagnosisSummary(HilBatchDiagnosisResult result)
{
    internal HilBatchDiagnosisResult Result => result;
    private HilStabilityResult Analysis => Result.Analysis;
    internal string Title => $"本批 {Version(Analysis.Target)} · {Analysis.Target.Runs.Length} 轮" +
        (Analysis.Baseline is { } b ? $"　基线 {Version(b)} · {b.Runs.Length} 轮" : "");
    internal string Coverage => $"本批明细 {Result.Details}/{Analysis.Target.Runs.Length}   ·   偶发失败核对 {Result.CheckedFailures}/{Result.IntermittentFailures}" +
        $"   ·   通过步骤窗口 {Result.VerifiedWindows}/{Result.PassedSteps}   ·   报文对照 {Result.ComparedGroups} 组次";
    internal string Rules => $"同类按命中比例和最大影响排序。增幅阈值为 {Analysis.Policy.MinMs} ms 且 {Analysis.Policy.MinPercent}%。";
    internal string Notice
    {
        get
        {
            var notes = new List<string>();
            if (Analysis.Baseline is null) notes.Add("未选基线，未判断持续退化");
            else if (Analysis.ChangedInputs) notes.Add("输入指纹不同，跳过跨批对比");
            if (Result.Details < Analysis.Target.Runs.Length || Result.CheckedFailures < Result.IntermittentFailures)
                notes.Add("部分明细缺失或无法核对，不推断超时");
            if (Result.UnreadableLogs > 0) notes.Add("部分 ASC 或步骤边界校验失败");
            else if (Result.VerifiedWindows < Result.PassedSteps) notes.Add("部分步骤缺少接收边界或 ASC，运行前可开启「记录每 case 报文」");
            if (Analysis.Counts.Review > 0) notes.Add($"已排除待核对项 {Analysis.Counts.Review} 个");
            return notes.Count == 0 ? "仅列出已核实的异常。报文间隔增长不代表 ECU 故障。" : string.Join("。", notes) + "。";
        }
    }

    private static string Version(HilRegressionBatch batch) =>
        string.IsNullOrWhiteSpace(batch.Version) ? "未标注版本" : batch.Version;
}
