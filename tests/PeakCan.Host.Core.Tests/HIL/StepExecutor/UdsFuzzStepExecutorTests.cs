using FluentAssertions;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.Host.Core.HIL.StepExecutor;
using PeakCan.Host.Core.Tests.HIL.Fakes;
using PeakCan.Host.Core.Uds;
using Xunit;

namespace PeakCan.Host.Core.Tests.HIL.StepExecutor;

/// <summary>
/// Phase 3 — UdsFuzzStepExecutor 测试（Part 3）：
///   - 全正响应 → Passed（Iterations 次都发）
///   - 全 NRC 响应 → Passed（可接受），Message 含 NRC 分布
///   - 传输异常/超时 → Failed（定位到迭代 + payload hex）
///   - Seed 可复现（相同 Seed → 相同 payload 序列）
///   - 各策略的变异长度/形状
/// </summary>
public class UdsFuzzStepExecutorTests
{
    private static UdsSessionResolver Resolver(IUdsSession session)
        => new(new Dictionary<string, IUdsSession>(StringComparer.Ordinal), () => session);

    private static TestCaseStep CreateStep(
        byte serviceId = 0x22, byte[]? baseData = null, UdsFuzzStrategy strategy = UdsFuzzStrategy.RandomBytes,
        int iterations = 4, int? seed = 42)
        => TestCaseStep.Create(new UdsFuzzStep(serviceId, baseData, strategy, iterations, seed));

    /// <summary>记录每次 SendRequestAsync 的 payload，并按索引决定抛出（null=正响应）。</summary>
    private sealed class RecordingUdsSession : IUdsSession
    {
        private readonly Func<int, Exception?> _outcome;
        public List<byte[]?> Payloads { get; } = new();
        public List<byte> ServiceIds { get; } = new();

        public RecordingUdsSession(Func<int, Exception?>? outcome = null)
            => _outcome = outcome ?? (_ => null);

        public Task SendRequestAsync(byte serviceId, byte[]? data, CancellationToken ct)
        {
            Payloads.Add(data);
            ServiceIds.Add(serviceId);
            var ex = _outcome(Payloads.Count - 1);
            return ex is null ? Task.CompletedTask : Task.FromException(ex);
        }

        public Task<IReadOnlyList<DtcInfo>> ReadDtcInformation(byte statusMask, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<byte[]> ReadDataByIdentifierAsync(ushort did, CancellationToken ct) => throw new NotSupportedException();
        public Task WriteDataByIdentifierAsync(ushort did, byte[] data, CancellationToken ct) => throw new NotSupportedException();
        public Task<DiagnosticSessionResponse> DiagnosticSessionControlAsync(byte sessionType, CancellationToken ct) => throw new NotSupportedException();
        public Task ClearDiagnosticInformationAsync(uint groupOfDtc, CancellationToken ct) => throw new NotSupportedException();
        public Task<byte[]> RoutineControlAsync(byte routineControlType, ushort routineId, byte[]? data, CancellationToken ct) => throw new NotSupportedException();
        public Task<byte[]> RequestSeedAsync(byte level, CancellationToken ct) => throw new NotSupportedException();
        public Task<byte[]> SecurityAccessAsync(byte level, CancellationToken ct) => throw new NotSupportedException();
        public Task<byte> EcuResetAsync(byte resetType, CancellationToken ct) => throw new NotSupportedException();
        public Task TesterPresentAsync(bool suppressPosResponse, CancellationToken ct) => throw new NotSupportedException();
        public Task<byte[]> IOControlAsync(ushort did, byte controlType, byte[]? data, byte controlEnableMask = 0xFF, CancellationToken ct = default)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task ExecuteAsync_AllPositiveResponses_Passes_And_SendsIterations()
    {
        var session = new RecordingUdsSession();
        var executor = new UdsFuzzStepExecutor(Resolver(session));
        var step = CreateStep(iterations: 5);

        var result = await executor.ExecuteAsync(step, null!, default);

        result.Status.Should().Be(StepStatus.Passed);
        session.Payloads.Should().HaveCount(5);
        session.ServiceIds.Should().OnlyContain(s => s == 0x22);
        result.Message.Should().Contain("5 iterations");
    }

    [Fact]
    public async Task ExecuteAsync_AllNrcResponses_Accepted_AndReportsDistribution()
    {
        var session = new RecordingUdsSession(_ => new UdsNrcException(0x22, 0x31));
        var executor = new UdsFuzzStepExecutor(Resolver(session));

        var result = await executor.ExecuteAsync(CreateStep(iterations: 3), null!, default);

        result.Status.Should().Be(StepStatus.Passed, "NRC 是明确响应，模糊测试应接受");
        result.Message.Should().Contain("0x31×3");
    }

    [Fact]
    public async Task ExecuteAsync_TransportError_Fails_WithIterationAndPayload()
    {
        // 第 3 次迭代（index 2）无响应 → Failed，并定位到 iteration 3 + payload hex
        var session = new RecordingUdsSession(i =>
            i == 2 ? new UdsSessionTransportException("timeout") : null);
        var executor = new UdsFuzzStepExecutor(Resolver(session));

        var result = await executor.ExecuteAsync(CreateStep(iterations: 5), null!, default);

        result.Status.Should().Be(StepStatus.Failed);
        result.Message.Should().Contain("iteration 3/5");
        result.Message.Should().Contain("payload=");
    }

    [Fact]
    public async Task ExecuteAsync_SeedIsReproducible()
    {
        var s1 = new RecordingUdsSession();
        var s2 = new RecordingUdsSession();
        var step = CreateStep(baseData: new byte[] { 0xF1, 0x90 }, strategy: UdsFuzzStrategy.BitFlip,
            iterations: 6, seed: 1234);

        await new UdsFuzzStepExecutor(Resolver(s1)).ExecuteAsync(step, null!, default);
        await new UdsFuzzStepExecutor(Resolver(s2)).ExecuteAsync(step, null!, default);

        s1.Payloads.Should().HaveCount(s2.Payloads.Count);
        for (int i = 0; i < s1.Payloads.Count; i++)
            s1.Payloads[i].Should().Equal(s2.Payloads[i], $"相同 Seed 必须产出相同 payload 序列（index {i}）");
    }

    [Fact]
    public async Task ExecuteAsync_Truncate_NeverExceedsBaseLength()
    {
        var session = new RecordingUdsSession();
        var executor = new UdsFuzzStepExecutor(Resolver(session));
        var baseData = new byte[] { 0x01, 0x02, 0x03, 0x04, 0x05 };

        var result = await executor.ExecuteAsync(
            CreateStep(baseData: baseData, strategy: UdsFuzzStrategy.Truncate, iterations: 10), null!, default);

        result.Status.Should().Be(StepStatus.Passed);
        session.Payloads.Should().OnlyContain(p => p == null || p.Length < baseData.Length);
    }

    [Fact]
    public async Task ExecuteAsync_Extend_AlwaysLongerThanBase()
    {
        var session = new RecordingUdsSession();
        var executor = new UdsFuzzStepExecutor(Resolver(session));
        var baseData = new byte[] { 0x01, 0x02 };

        await executor.ExecuteAsync(
            CreateStep(baseData: baseData, strategy: UdsFuzzStrategy.Extend, iterations: 8), null!, default);

        session.Payloads.Should().OnlyContain(p => p != null && p.Length > baseData.Length);
    }

    [Fact]
    public async Task ExecuteAsync_NonPositiveIterations_Fails_WithoutSending()
    {
        // 与 hil-core UdsFuzzStepValidator（Iterations<1 → High）一致：不静默钳到 1
        var session = new RecordingUdsSession();
        var executor = new UdsFuzzStepExecutor(Resolver(session));

        var result = await executor.ExecuteAsync(CreateStep(iterations: 0), null!, default);

        result.Status.Should().Be(StepStatus.Failed);
        result.Message.Should().Contain("Iterations");
        session.Payloads.Should().BeEmpty();
    }
}
