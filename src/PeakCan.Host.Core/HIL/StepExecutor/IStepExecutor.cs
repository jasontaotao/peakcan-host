using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.HIL.Core.HIL;

namespace PeakCan.Host.Core.HIL.StepExecutor;

/// <summary>
/// Step executor strategy interface. Each StepKind maps to one implementation.
/// Executors never throw on assertion failure — they return StepResult.Fail.
/// Cancellation (OperationCanceledException) propagates normally.
/// </summary>
public interface IStepExecutor
{
    TestCaseStepKind Kind { get; }

    Task<StepResult> ExecuteAsync(TestCaseStep step, IAssertionContext ctx, CancellationToken ct);
}

// 计时回调仅属于当前叶步骤。并发套件不在共享执行器上存放运行状态。
internal interface IMeasuredStepExecutor : IStepExecutor
{
    Task<StepResult> ExecuteMeasuredAsync(TestCaseStep step, IAssertionContext ctx,
        Action<HilStepTraffic>? capture, CancellationToken ct);
}
