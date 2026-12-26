namespace PeakCan.Host.Core.HIL.Regression;

internal static class HilCiText
{
    internal static string Reason(string code) => code switch
    {
        "newFailures" => "新增失败超限",
        "stillFailing" => "持续失败超限",
        "slower" => "性能退化超限",
        "review" => "待核对项超限",
        "inputsChanged" => "输入变化",
        "noComparableResults" => "无可比较结果",
        "intermittent" => "偶发失败超限",
        "failureRate" => "失败率超限",
        "worsened" => "失败率上升项超限",
        _ => code
    };

    internal static string RelativeToBaseline(HilCiSample? sample)
    {
        if (sample is null) return "未匹配";
        return sample.Kind switch
        {
            HilRegressionKind.NewFailure => "新增失败",
            HilRegressionKind.StillFailing => "持续失败",
            HilRegressionKind.Slower => "性能退化",
            HilRegressionKind.Fixed => "已修复",
            HilRegressionKind.Changed => "条件变化",
            HilRegressionKind.Unmatched => "不可比较",
            _ => "通过"
        };
    }

    internal static string Describe(HilCiSample? sample)
    {
        if (sample is null) return "—";
        var label = sample.Signal switch
        {
            HilCiSignal.Intermittent => "偶发失败",
            HilCiSignal.Failure => "失败",
            HilCiSignal.Sustained => "持续退化",
            HilCiSignal.Slower => "性能退化",
            HilCiSignal.Spike => "耗时波动",
            HilCiSignal.Review => "待核对",
            _ => "通过"
        };
        if (sample.Signal == HilCiSignal.Review)
            return sample.Issue switch
            {
                HilStabilityIssue.Ambiguous => "定位重复或无效",
                HilStabilityIssue.ChangedExpectation => "期望值变化",
                HilStabilityIssue.MissingOrSkipped => "缺失或跳过",
                HilStabilityIssue.Hidden => "字段已隐藏",
                HilStabilityIssue.ZeroBaseline => "基线耗时为 0",
                _ => label
            };
        if (sample.Active) label += $" {(sample.Timing ? sample.SlowerRuns : sample.Failed)}/{sample.Executed}";
        return label;
    }

    internal static string Trend(HilCiTrend trend) => trend switch
    {
        HilCiTrend.New => "新增",
        HilCiTrend.Returned => "复现",
        HilCiTrend.Changed => "类型变化",
        HilCiTrend.Ongoing => "持续",
        HilCiTrend.Observed => "本次观察",
        HilCiTrend.Recovered => "恢复",
        _ => "待核对"
    };
}
