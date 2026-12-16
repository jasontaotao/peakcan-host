using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.HIL.Core.HIL;

namespace PeakCan.Host.Core.HIL.StepExecutor;

/// <summary>
/// Executes UdsFuzz steps (Part 3, diagnostic fuzzing): 对同一服务变异重放 Iterations 次。
/// 每次迭代按 <see cref="UdsFuzzStrategy"/> 从 BaseData 变异出 payload，经
/// IUdsSession.SendRequestAsync（同 AssertNrcStep 的 ISO-TP 通道）发出。
/// 判定：每次迭代收到明确响应（正响应或 UdsNrcException）= 可接受；
/// 任何 UdsSessionException（传输异常/超时）= Failed（ECU 无响应，疑似挂死），
/// 并记录第几次迭代与 payload hex。
/// </summary>
internal sealed class UdsFuzzStepExecutor : IStepExecutor
{
    private readonly IUdsSessionResolver _resolver;

    public UdsFuzzStepExecutor(IUdsSessionResolver resolver) => _resolver = resolver;

    public TestCaseStepKind Kind => TestCaseStepKind.UdsFuzz;

    public async Task<StepResult> ExecuteAsync(TestCaseStep step, IAssertionContext ctx, CancellationToken ct)
    {
        var p = (UdsFuzzStep)step.Parameters;
        // 与 hil-core UdsFuzzStepValidator（Iterations < 1 → High）一致：非法迭代数不静默钳到 1
        if (p.Iterations < 1)
            return new StepResult(0, step.Kind, step.Label, StepStatus.Failed,
                $"Invalid UdsFuzz Iterations={p.Iterations} (must be >= 1)", null, null, 0,
                Channel: p.TargetChannel);

        var session = _resolver.Resolve(p.TargetChannel);
        var iterations = p.Iterations;
        var rng = p.Seed is { } seed ? new Random(seed) : new Random();

        var nrcCounts = new Dictionary<byte, int>();
        for (int i = 0; i < iterations; i++)
        {
            ct.ThrowIfCancellationRequested();
            var payload = Mutate(p.BaseData, p.Strategy, rng);
            try
            {
                await session.SendRequestAsync(p.ServiceId, payload.Length == 0 ? null : payload, ct);
            }
            catch (UdsNrcException nrc)
            {
                // NRC 是明确响应（可接受），记录分布
                nrcCounts[nrc.Nrc] = nrcCounts.GetValueOrDefault(nrc.Nrc) + 1;
            }
            catch (UdsSessionException ex)
            {
                // 传输异常/超时：ECU 无响应，疑似挂死 → 失败并定位到迭代 + payload
                return new StepResult(0, step.Kind, step.Label, StepStatus.Failed,
                    $"Fuzz iteration {i + 1}/{iterations} no response: {ex.Message} " +
                    $"payload={Convert.ToHexString(payload)}",
                    $"iteration {i + 1} timeout/transport error", "response or NRC", 0,
                    Channel: p.TargetChannel);
            }
        }

        var nrcSummary = string.Join(", ",
            nrcCounts.OrderBy(kv => kv.Key).Select(kv => $"0x{kv.Key:X2}×{kv.Value}"));
        var message = $"Fuzz {iterations} iterations accepted (positive/NRC); " +
                      $"NRC: {(nrcSummary.Length > 0 ? nrcSummary : "none")}";
        if (p.OutputVar is { } varName && ctx is IStepVariableStore store)
            store.Variables[varName] = nrcSummary;

        return new StepResult(0, step.Kind, step.Label, StepStatus.Passed,
            message, nrcSummary, null, 0, Channel: p.TargetChannel);
    }

    /// <summary>按策略从 base 变异出一条 payload（确定性由 rng 决定）。</summary>
    internal static byte[] Mutate(byte[]? baseData, UdsFuzzStrategy strategy, Random rng)
    {
        var baseLen = baseData?.Length ?? 0;
        switch (strategy)
        {
            case UdsFuzzStrategy.RandomBytes:
            {
                var len = Math.Max(1, baseLen);
                var buf = new byte[len];
                rng.NextBytes(buf);
                return buf;
            }
            case UdsFuzzStrategy.BitFlip:
            {
                if (baseLen == 0)
                {
                    var one = new byte[1];
                    rng.NextBytes(one);
                    return one;
                }
                var buf = (byte[])baseData!.Clone();
                var idx = rng.Next(buf.Length);
                buf[idx] ^= (byte)(1 << rng.Next(8));
                return buf;
            }
            case UdsFuzzStrategy.Truncate:
            {
                var len = baseLen == 0 ? 0 : rng.Next(0, baseLen);
                return baseLen == 0 ? Array.Empty<byte>() : baseData![..len];
            }
            case UdsFuzzStrategy.Extend:
            {
                var extra = rng.Next(1, 9);
                var extraBytes = new byte[extra];
                rng.NextBytes(extraBytes);
                var buf = new byte[baseLen + extra];
                if (baseLen > 0) Array.Copy(baseData!, 0, buf, 0, baseLen);
                Array.Copy(extraBytes, 0, buf, baseLen, extra);
                return buf;
            }
            default:
                return baseData ?? Array.Empty<byte>();
        }
    }
}
