using System.Diagnostics;
using PeakCan.HIL.Core.HIL;
using PeakCan.HIL.Core;
namespace PeakCan.Host.Core.HIL.StepExecutor;

/// <summary>
/// Executes SendFrame steps. Returns Passed when frame is sent successfully, Failed otherwise.
/// </summary>
internal sealed class SendFrameStepExecutor : IMeasuredStepExecutor
{
    public TestCaseStepKind Kind => TestCaseStepKind.SendFrame;

    public Task<StepResult> ExecuteAsync(TestCaseStep step, Contracts.IAssertionContext ctx, CancellationToken ct)
        => ExecuteMeasuredAsync(step, ctx, null, ct);

    public async Task<StepResult> ExecuteMeasuredAsync(TestCaseStep step, Contracts.IAssertionContext ctx,
        Action<HilStepTraffic>? capture, CancellationToken ct)
    {
        var p = (SendFrameStep)step.Parameters;
        try
        {
            var flags = p.Fd ? FrameFlags.Fd : FrameFlags.None;
            // Phase B2: counter/checksum 预处理（单次发送：不递增 counter，仅重算 checksum）
            var payload = p.AutoCounter is null && p.AutoChecksum is null
                ? p.Data
                : FrameAutoConfigProcessor.ApplyOneShot(p.Data, p.AutoCounter, p.AutoChecksum);
            // ChannelId 由 ctx 内填：SendFrameAsync(channelName, ...) 重载会把 frame.Channel
            // 设为该通道的物理 ChannelId（避免 executor cast ctx 到 MultiChannelAssertionContext）。
            // channelName null = 默认/唯一通道（单通道零回归）。
            var frame = new CanFrame(p.Id, payload, flags, default, default);
            var start = capture is null ? 0 : Stopwatch.GetTimestamp();
            var result = await ctx.SendFrameAsync(p.TargetChannel, frame, ct);
            if (result.IsSuccess && capture is not null)
                capture(new(p.Id.Raw, p.Id.IsExtended, Stopwatch.GetElapsedTime(start).Ticks / 10));

            return new StepResult(0, step.Kind, step.Label,
                result.IsSuccess ? StepStatus.Passed : StepStatus.Failed,
                result.IsSuccess ? "Frame sent" : (result.Error?.Message ?? "SendFrame failed (no error detail)"),
                null, null, 0, Channel: p.TargetChannel);
        }
        catch (Exception ex)
        {
            return new StepResult(0, step.Kind, step.Label, StepStatus.Failed,
                $"Send failed: {ex.Message}", null, null, 0);
        }
    }
}
