using System.Globalization;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.HIL.Core.HIL;
using PeakCan.HIL.Core.HIL.Contracts;

namespace PeakCan.Host.Core.HIL.StepExecutor;

/// <summary>
/// Executes InjectFault steps. Adds a fault rule to the channel via IFaultInjectionContext.
/// Supports Send, Receive, and Both directions.
/// B.5: Probability/DelayMs are now string (supports ${name} interpolation).
/// </summary>
public sealed class InjectFaultStepExecutor : IStepExecutor
{
    public TestCaseStepKind Kind => TestCaseStepKind.InjectFault;

    public Task<StepResult> ExecuteAsync(TestCaseStep step, IAssertionContext ctx, CancellationToken ct)
    {
        var p = step.Parameters as InjectFaultStep;
        var action = p is null ? null : new FaultAction(p.FaultType, p.Direction, p.TargetChannel);
        if (ctx is not IFaultInjectionContext faultCtx)
            return Task.FromResult(new StepResult(0, step.Kind, step.Label, StepStatus.Failed,
                "Context does not support fault injection", null, null, 0) { FaultAction = action });

        if (p is null)
            return Task.FromResult(new StepResult(0, step.Kind, step.Label, StepStatus.Failed,
                "InjectFault step parameters are missing", null, null, 0));
        var probability = double.Parse(p.Probability, CultureInfo.InvariantCulture);
        var delayMs = int.Parse(p.DelayMs, CultureInfo.InvariantCulture);
        var rule = new FaultRule
        {
            Type = p.FaultType,
            TargetCanId = p.CanId.Raw == 0 ? null : p.CanId.Raw,
            Probability = probability,
            DelayMs = delayMs,
            CorruptByteIndices = p.CorruptByteIndices,
            CorruptXorMask = p.CorruptXorMask,
        };

        IDisposable? sendHandle = null;
        IDisposable? recvHandle = null;

        try
        {
            switch (p.Direction)
            {
                case FaultDirection.Send:
                    sendHandle = faultCtx.AddFault(rule, p.TargetChannel);
                    break;
                case FaultDirection.Receive:
                    recvHandle = faultCtx.AddReceiveFault(rule, p.TargetChannel);
                    break;
                case FaultDirection.Both:
                    sendHandle = faultCtx.AddFault(rule, p.TargetChannel);
                    recvHandle = faultCtx.AddReceiveFault(rule, p.TargetChannel);
                    break;
            }

            // Both 方向的发送/接收句柄登记在同一 FaultId 下（多值），一次 ClearFaults(id) 全部释放
            if (p.FaultId is not null)
            {
                if (sendHandle is not null) faultCtx.TagFault(p.FaultId, sendHandle);
                if (recvHandle is not null) faultCtx.TagFault(p.FaultId, recvHandle);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 半注册的句柄必须回滚，避免注入失败后残留不可清理的规则
            sendHandle?.Dispose();
            recvHandle?.Dispose();
            return Task.FromResult(new StepResult(0, step.Kind, step.Label, StepStatus.Failed,
                $"Fault injection failed: {ex.Message}", null, null, 0) { FaultAction = action });
        }

        var channelText = p.TargetChannel ?? "<default>";

        return Task.FromResult(new StepResult(0, step.Kind, step.Label, StepStatus.Passed,
            $"Fault injected: {p.FaultType} ({p.Direction}) on channel '{channelText}'", null, null, 0)
            { FaultAction = action });
    }
}
