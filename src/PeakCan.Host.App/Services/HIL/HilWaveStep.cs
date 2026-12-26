using System.Globalization;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL;

namespace PeakCan.Host.App.Services.HilHistory;

/// <summary>时间沿用各自 ASC 的坐标，绘图与取证时再应用整条曲线的平移。</summary>
internal sealed record HilWaveStep(HilReviewStep Step, long StartUs, long EndUs, bool Selected, bool FromFirstFrame)
{
    internal static HilWaveStep[] ForCase(HilReviewCase test, HilReviewStep selected, ushort handle)
    {
        if (test.Log?.Steps is not { Count: > 0 }) return [];
        var list = new List<HilWaveStep>();
        for (var i = 0; i < test.Steps.Length; i++)
        {
            if (ForStep(test, i, handle, ReferenceEquals(test.Steps[i], selected)) is { } step)
                list.Add(step);
        }
        return list.ToArray();
    }

    internal static HilWaveStep? ForStep(HilReviewCase test, int i, ushort? handle = null, bool selected = false)
    {
        if (i < 0 || i >= test.Steps.Length || test.Log is not { Steps: { } times, Channels: { } ports } log ||
            !times.TryGetValue(i, out var t) || t is null || t.StartUs > t.EndUs ||
            (handle is not null && handle != t.Handle) || !ports.ContainsKey(t.Handle)) return null;
        var step = test.Steps[i];
        if (step.Status is not (StepStatus.Passed or StepStatus.Failed) ||
            step.Kind is TestCaseStepKind.If or TestCaseStepKind.Repeat or TestCaseStepKind.Loop ||
            HilReviewStep.ParseHandle(step.Port) is { } port && port != t.Handle) return null;
        var start = HilCaseLog.ElapsedMicroseconds(t.StartUs, log.OriginUs);
        var end = HilCaseLog.ElapsedMicroseconds(t.EndUs, log.OriginUs);
        if (start < long.MinValue || end >= (double)long.MaxValue) return null;
        return new(step, (long)start, (long)end, selected, t.FromFirstFrame);
    }

    // 标签说明实际执行的步骤及其结果，不把任意同通道报文当作诊断响应。
    internal string Event => Step.Kind switch
    {
        _ when IsTimeout(Step) => "超时",
        TestCaseStepKind.SendFrame or TestCaseStepKind.SendSequence => "发送",
        TestCaseStepKind.WaitForFrame or TestCaseStepKind.WaitForSignal =>
            Step.Status == StepStatus.Passed ? "等待命中" : "等待",
        TestCaseStepKind.AssertResponseTime when Step.Actual is not null => "响应",
        TestCaseStepKind.ReadDid or TestCaseStepKind.WriteDid or TestCaseStepKind.RoutineControl or
            TestCaseStepKind.SessionControl or TestCaseStepKind.ClearDtc or TestCaseStepKind.SecurityAccess or
            TestCaseStepKind.ECUReset or TestCaseStepKind.CommunicationControl or TestCaseStepKind.IOControl =>
            Step.Status == StepStatus.Passed ? "响应" : "诊断",
        TestCaseStepKind.Delay => "延时",
        _ when Step.Kind.ToString().StartsWith("Assert", StringComparison.Ordinal) => "断言",
        _ => "步骤"
    };

    internal static bool IsTimeout(HilReviewStep step)
    {
        if (step.Status != StepStatus.Failed || step.Message is not { } message) return false;
        return step.Kind switch
        {
            TestCaseStepKind.WaitForFrame or TestCaseStepKind.WaitForSignal =>
                message.StartsWith("timeout waiting for ", StringComparison.OrdinalIgnoreCase),
            TestCaseStepKind.AssertResponseTime =>
                message.StartsWith("No response from ", StringComparison.OrdinalIgnoreCase),
            TestCaseStepKind.AssertDidValue or TestCaseStepKind.AssertVariable =>
                message.Contains("not available within ", StringComparison.Ordinal),
            _ => message.Contains("UDS response timeout", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("did not reconnect within ", StringComparison.Ordinal)
        };
    }

    internal string Title => $"{Event} {Step.Path ?? Step.Index.ToString(CultureInfo.InvariantCulture)}" +
        (Step.Iteration is { } n ? $" · 迭代 {n}" : "") + $" · {Step.Label ?? Step.Kind.ToString()}";
}
