using System.Diagnostics;
using System.Globalization;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.HIL.Core.HIL;
using PeakCan.HIL.Core;

namespace PeakCan.Host.Core.HIL.StepExecutor;

/// <summary>
/// Executes AssertResponseTime steps. Sends request frame, measures wall-clock until response frame arrives.
/// B.5: MaxMs is now string (supports ${name} interpolation).
/// </summary>
internal sealed class AssertResponseTimeStepExecutor : IMeasuredStepExecutor
{
    public TestCaseStepKind Kind => TestCaseStepKind.AssertResponseTime;

    public Task<StepResult> ExecuteAsync(TestCaseStep step, IAssertionContext ctx, CancellationToken ct)
        => ExecuteMeasuredAsync(step, ctx, null, ct);

    public async Task<StepResult> ExecuteMeasuredAsync(TestCaseStep step, IAssertionContext ctx,
        Action<HilStepTraffic>? capture, CancellationToken ct)
    {
        var p = (AssertResponseTimeStep)step.Parameters;
        var maxMs = int.Parse(p.MaxMs, CultureInfo.InvariantCulture);

        // 关键：先订阅再发送，避免 ECU 快响应（<1ms）在订阅注册前到达导致丢帧
        var tcs = new TaskCompletionSource<(CanFrame Frame, long Observed)>();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        using var sub = ctx.SubscribeDecodedFrames(frame =>
        {
            if (frame.Frame.Id.Raw == p.RespId.Raw)
                tcs.TrySetResult((frame.Frame, capture is null ? 0 : Stopwatch.GetTimestamp()));
        });

        // ⚠️ 计时器必须在 SendFrameAsync 之前启动，否则发送延迟不被计入
        // 同时 cts.CancelAfter 与 Stopwatch 同步启动，确保超时判断与测量一致
        var sw = System.Diagnostics.Stopwatch.StartNew();
        cts.CancelAfter(maxMs);

        using var registration = cts.Token.Register(() => tcs.TrySetCanceled());

        // Send request frame（订阅已就绪 + 计时器已启动后才发送）
        // BUG-003 fix: use cts.Token (with per-step timeout) instead of external ct
        var request = new CanFrame(p.ReqId, ReadOnlyMemory<byte>.Empty, FrameFlags.None, default, default);
        var start = capture is null ? 0 : Stopwatch.GetTimestamp();
        var sendResult = await ctx.SendFrameAsync(request, cts.Token);
        var returned = capture is null ? 0 : Stopwatch.GetTimestamp();
        if (!sendResult.IsSuccess)
            return new StepResult(0, step.Kind, step.Label, StepStatus.Failed,
                $"Failed to send request: {sendResult.Error?.Message}", null, null, 0);

        try
        {
            var (response, observed) = await tcs.Task.ConfigureAwait(false);
            sw.Stop();
            if (capture is not null)
            {
                // 沿用原有断言，只有发送之后命中预期帧格式的回调才作为耗时证据。
                HilResponseStamp? stamp = observed >= start && response.Id.IsExtended == p.RespId.IsExtended &&
                    (response.Flags & (FrameFlags.ErrFrame | FrameFlags.Rtr)) == 0
                    ? new(p.ReqId.Raw, p.ReqId.IsExtended, Stopwatch.GetElapsedTime(start, observed).Ticks / 10,
                        response.Channel.Handle, response.Timestamp.TotalMicroseconds) : null;
                capture(new(p.RespId.Raw, p.RespId.IsExtended, Stopwatch.GetElapsedTime(start, returned).Ticks / 10, stamp));
            }
            bool withinTime = sw.ElapsedMilliseconds <= maxMs;
            return new StepResult(0, step.Kind, step.Label,
                withinTime ? StepStatus.Passed : StepStatus.Failed,
                withinTime ? $"Response in {sw.ElapsedMilliseconds}ms"
                           : $"Response too slow: {sw.ElapsedMilliseconds}ms > {maxMs}ms",
                sw.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture), $"<= {maxMs}ms", 0);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return new StepResult(0, step.Kind, step.Label, StepStatus.Failed,
                $"No response from 0x{p.RespId.Raw:X} within {maxMs}ms",
                null, $"<= {maxMs}ms", 0);
        }
    }
}
