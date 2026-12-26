using PeakCan.HIL.Core.HIL;

namespace PeakCan.Host.Core.HIL.Regression;

internal enum HilRoundState { Passed, Failed, Skipped, NotExecuted, MissingCase, MissingStep, Ambiguous, StepFailure }

// 统计和逐轮复核共用样本判定。没有执行的步骤不能以零耗时混入统计。
internal readonly record struct HilStabilitySample(HilRoundState State, HilRegressionStep? Step = null)
{
    internal bool Executed => State is HilRoundState.Passed or HilRoundState.Failed;

    internal static HilStabilitySample ForCase(HilRegressionCase? test, bool ambiguous, bool missingCase)
    {
        if (ambiguous) return new(HilRoundState.Ambiguous);
        if (test is null) return new(HilRoundState.MissingCase);
        if (!missingCase && test.Steps.Any(s => s.Status == StepStatus.Failed)) return new(HilRoundState.StepFailure);
        if (!test.Passed) return new(HilRoundState.Failed);
        return new(test.Steps.Any(s => s.Status == StepStatus.Passed) ? HilRoundState.Passed : HilRoundState.NotExecuted);
    }

    internal static HilStabilitySample ForStep(HilRegressionStep[] matches) => matches.Length switch
    {
        0 => new(HilRoundState.MissingStep),
        1 => new(matches[0].Status switch
        {
            StepStatus.Skipped => HilRoundState.Skipped,
            StepStatus.Passed => HilRoundState.Passed,
            _ => HilRoundState.Failed
        }, matches[0]),
        _ => new(HilRoundState.Ambiguous)
    };
}

internal sealed record HilStabilityRound(HilRegressionSnapshot Run, int Number, bool IsBaseline,
    HilStabilitySample Sample, bool Slower);
