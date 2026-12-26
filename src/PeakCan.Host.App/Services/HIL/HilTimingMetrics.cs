using PeakCan.HIL.Core.HIL;

namespace PeakCan.Host.App.Services.HilHistory;

/// <summary>离线报告与桌面复盘使用相同的单位、差值和时钟提示。</summary>
public sealed record HilTimingMetrics(string Label, string Duration, string Send, string Response,
    string Wait, string Maximum, string Count)
{
    internal static string Summary(HilTimingAnalysis analysis)
    {
        var findings = new List<string>();
        if (analysis.SendIncreased) findings.Add("发送调用变慢");
        if (analysis.WaitIncreased) findings.Add("发送返回后等待变长");
        var gaps = analysis.Messages.Count(m => m.Increased);
        if (gaps > 0) findings.Add($"{gaps} 组报文最大间隔增长");
        return analysis.ReferenceIssue is { } issue ? $"仅显示本轮 · {issue}" :
            findings.Count > 0 ? string.Join("  ·  ", findings) : "当前证据未显示超过阈值的分项增幅";
    }

    internal static string DescribeClocks(HilTimingWindow current, HilTimingWindow? prior, bool same)
    {
        var timing = new[] { current, prior }.OfType<HilTimingWindow>().ToArray();
        var text = current.Step.Kind switch
        {
            TestCaseStepKind.AssertResponseTime or TestCaseStepKind.SendFrame when timing.Any(w => w.SendUs is null)
                => "未记录有效的发送调用耗时，不能从接收间隔推算。",
            TestCaseStepKind.AssertResponseTime when timing.Any(w => w.ResponseUs is null)
                => "响应帧缺失或不唯一，无法核对相应回调时间。",
            TestCaseStepKind.AssertResponseTime or TestCaseStepKind.SendFrame when prior is not null && !same
                => "两轮请求或报文标识不一致，不比较调用耗时。",
            TestCaseStepKind.AssertResponseTime when timing.Any(w => w.ResponseUs < w.SendUs)
                => "响应回调早于发送返回，两者有重叠，不计算该轮返回后等待。",
            TestCaseStepKind.AssertResponseTime => "调用至响应包含发送、主机调度与解码时间，不能与发送耗时相加。",
            TestCaseStepKind.SendFrame => "发送调用计时到接口返回，无法据此确定真实上总线时刻。",
            _ => "此步骤没有独立的发送与响应计时。"
        };
        return text + (timing.Any(w => w.Bounds.FromFirstFrame) ? " 部分窗口从步骤内首帧起算。" : "");
    }

    internal static string Time(long? us) => us is { } t ? $"{t / 1000m:0.###}" : "—";
    private static string Delta(long? a, long? b) => a - b is { } d ? $"{d / 1000m:+0.###;-0.###;0}" : "—";

    internal static IReadOnlyList<HilTimingMetrics> Rows(HilTimingAnalysis analysis, HilTimingMessage? message)
    {
        var a = analysis.Current;
        var b = analysis.Reference;
        var same = analysis.SameRequest;
        static HilTimingMetrics Row(HilTimingWindow w, HilIntervalStats? stats) =>
            new(w.Label, Time(w.Step.ElapsedMs * 1000L), Time(w.SendUs), Time(w.ResponseUs), Time(w.WaitUs),
                Time(stats?.MaxUs), $"{stats?.Frames.Length ?? 0}");
        var rows = new List<HilTimingMetrics> { Row(a, message?.Current) };
        if (b is not null)
        {
            rows.Add(Row(b, message?.Reference));
            rows.Add(new("本轮 − 对照", Delta(a.Step.ElapsedMs * 1000L, b.Step.ElapsedMs * 1000L),
                same ? Delta(a.SendUs, b.SendUs) : "—", same ? Delta(a.ResponseUs, b.ResponseUs) : "—",
                same ? Delta(a.WaitUs, b.WaitUs) : "—", Delta(message?.Current.MaxUs, message?.Reference.MaxUs), "—"));
        }
        return rows;
    }
}
