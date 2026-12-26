using PeakCan.Host.App.Services.HilHistory;

namespace PeakCan.Host.App.ViewModels;

/// <summary>超差从一侧变化时开始，另一侧可能沿用更早的样本。两个链接分别保留自己的 ASC 时刻。</summary>
public sealed class HilWaveEvidence
{
    internal HilWaveEvidence(HilWaveResult result, long startUs, string unit)
    {
        var a = result.Failed;
        var b = result.Passed;
        var failed = a.Points[a.AtOrBefore(startUs)];
        var passed = b.Points[b.AtOrBefore(startUs)];
        FailedUs = failed.Us;
        PassedUs = passed.Us;
        Values = $"超差起点 {startUs / 1000.0:0.###} ms   ·   失败 {failed.Value:G6}   ·   通过 {passed.Value:G6}" +
            $"   ·   失败 − 通过 {failed.Value - passed.Value:G6} {unit}";
        var left = StepsAt(a, startUs);
        var right = StepsAt(b, startUs);
        StepText = left == right ? left : $"失败 {left}  /  通过 {right}";
    }

    public string SourceTimes => $"失败帧 {FailedUs / 1000.0:0.###} ms  ·  通过帧 {PassedUs / 1000.0:0.###} ms";

    internal long FailedUs { get; }
    internal long PassedUs { get; }
    public string FailedText => $"定位失败 ASC · {FailedUs / 1000.0:0.###} ms";
    public string PassedText => $"定位通过 ASC · {PassedUs / 1000.0:0.###} ms";
    public string Values { get; }
    public string StepText { get; }

    private static string StepsAt(HilWaveSeries series, long chartTime)
    {
        var time = chartTime - series.ShiftUs;
        // 连续步骤可能共用同一帧。并列列出候选，不能从一个时间点推断唯一原因。
        var hits = series.Steps.Where(s => s.StartUs <= time && time <= s.EndUs).ToArray();
        return hits.Length switch
        {
            0 => "该时刻无已核验步骤",
            1 => hits[0].Title,
            _ => $"{hits.Length} 个步骤共用边界 · " + string.Join(" / ", hits.Take(3).Select(s => s.Title))
        };
    }
}
