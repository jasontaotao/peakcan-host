using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.HIL.Core.HIL.Contracts;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.Host.Core.HIL.Setup;
using PeakCan.Host.Core.HIL.StepExecutor;
using PeakCan.Host.Core.Tests.HIL.Fakes;
using Xunit;

namespace PeakCan.Host.Core.Tests.HIL;

/// <summary>
/// 用例级故障隔离：每个用例开始前与结束后都必须清理故障规则，
/// 清理失败必须中止整个 run（防止上一用例故障泄漏到下一用例）。
/// </summary>
public class TestSuiteEngineFaultIsolationTests
{
    private static readonly string[] ExpectedEvents =
        { "clear", "reset", "clear", "clear", "reset", "clear" };

    private static TestSuite TwoCases()
    {
        TestCase Make(string name) => new(
            Id: $"case_{name}", Name: name, Description: "",
            PreConditions: null, Steps: new[] { TestCaseStep.Create(new CommentStep("doc")) },
            PostConditions: null, Tags: Array.Empty<string>(), TimeoutMs: 0, CaseFixtureKeys: null);
        return new TestSuite("S", new[] { Make("a"), Make("b") },
            Array.Empty<string>(), Array.Empty<string>(), new TestSuiteConfig(), 0);
    }

    [Fact]
    public async Task Two_Cases_Clear_Faults_At_Start_And_End_Of_Each_Case()
    {
        var ctx = new RecordingFaultContext();
        var engine = new TestSuiteEngine(new FakeFixtureResolver(), Array.Empty<IStepExecutor>());
        await engine.ExecuteAsync(TwoCases(), ctx, new TestSuiteConfig());
        Assert.Equal(4, ctx.ClearAllCalls);
    }

    [Fact]
    public async Task End_Of_Case_Cleanup_Throws_Fails_Case_And_Aborts_Run()
    {
        // 第 2 次 ClearFaults(null) = 第一用例结束清理
        var ctx = new RecordingFaultContext(throwOnCall: 2);
        var engine = new TestSuiteEngine(new FakeFixtureResolver(), Array.Empty<IStepExecutor>());

        var result = await engine.ExecuteAsync(TwoCases(), ctx, new TestSuiteConfig());

        var only = Assert.Single(result.CaseResults);
        Assert.False(only.Passed);
        Assert.Contains("Fault cleanup failed; aborting run", only.FailureReason);
        Assert.Equal(0, result.PassedCases);
        Assert.Equal(1, result.FailedCases);
        Assert.Equal(1, result.SkippedCases);
        Assert.Equal(2, ctx.ClearAllCalls);
    }

    [Fact]
    public async Task Start_Of_Case_Cleanup_Throws_Fails_Case_And_Aborts_Run()
    {
        var ctx = new RecordingFaultContext(throwOnCall: 1);
        var engine = new TestSuiteEngine(new FakeFixtureResolver(), Array.Empty<IStepExecutor>());

        var result = await engine.ExecuteAsync(TwoCases(), ctx, new TestSuiteConfig());

        var only = Assert.Single(result.CaseResults);
        Assert.False(only.Passed);
        Assert.Contains("Fault cleanup failed", only.FailureReason);
        Assert.Equal(1, result.FailedCases);
        Assert.Equal(1, result.SkippedCases);
    }

    [Fact]
    public async Task Clear_Faults_Runs_Before_ResetPerCase()
    {
        var ctx = new OrderRecordingFaultContext();
        var engine = new TestSuiteEngine(new FakeFixtureResolver(), Array.Empty<IStepExecutor>());

        await engine.ExecuteAsync(TwoCases(), ctx, new TestSuiteConfig());

        // 每个用例：ClearFaults(开始) → ResetPerCase → ClearFaults(结束)
        Assert.Equal(ExpectedEvents, ctx.Events);
    }

    [Fact]
    public async Task Cancellation_During_Case_Still_Cleans_Faults()
    {
        using var cts = new CancellationTokenSource();
        var ctx = new RecordingFaultContext();
        var executor = new CancelExecutor(cts);
        var engine = new TestSuiteEngine(new FakeFixtureResolver(), new IStepExecutor[] { executor });
        var suite = new TestSuite("S",
            new[]
            {
                new TestCase(
                    Id: "case_cancel", Name: "cancel", Description: "",
                    PreConditions: null,
                    Steps: new[] { TestCaseStep.Create(new DelayStep("1")) },
                    PostConditions: null, Tags: Array.Empty<string>(), TimeoutMs: 0, CaseFixtureKeys: null),
            },
            Array.Empty<string>(), Array.Empty<string>(), new TestSuiteConfig(), 0);

        await engine.ExecuteAsync(suite, ctx, new TestSuiteConfig(), externalCt: cts.Token);

        // 开始 1 次 + 结束 1 次（取消/异常也必须走 finally 清理）
        Assert.Equal(2, ctx.ClearAllCalls);
    }

    [Fact]
    public async Task Skipped_Steps_Still_Clean_Faults_At_Case_End()
    {
        // 失败步骤 + StopCaseOnFailure：后续兄弟被标记 Skipped，用例结束仍需清理故障。
        var ctx = new RecordingFaultContext();
        var engine = new TestSuiteEngine(new FakeFixtureResolver(), new IStepExecutor[] { new FailingExecutor() });
        var config = new TestSuiteConfig(FailurePolicy.StopCaseOnFailure);
        var suite = new TestSuite("S",
            new[]
            {
                new TestCase(
                    Id: "case_skip", Name: "skip", Description: "",
                    PreConditions: null,
                    Steps: new[] { TestCaseStep.Create(new DelayStep("1")), TestCaseStep.Create(new DelayStep("2")) },
                    PostConditions: null, Tags: Array.Empty<string>(), TimeoutMs: 0, CaseFixtureKeys: null),
            },
            Array.Empty<string>(), Array.Empty<string>(), config, 0);

        var result = await engine.ExecuteAsync(suite, ctx, config);

        Assert.Contains(result.CaseResults[0].StepResults, s => s.Status == StepStatus.Skipped);
        // 开始 1 次 + 结束 1 次（步骤被跳过也走 finally 清理）
        Assert.Equal(2, ctx.ClearAllCalls);
    }

    private sealed class RecordingFaultContext : IAssertionContext, IFaultInjectionContext
    {
        private readonly int? _throwOnCall;
        public int ClearAllCalls { get; private set; }

        public RecordingFaultContext(int? throwOnCall = null) => _throwOnCall = throwOnCall;

        public IDisposable AddFault(FaultRule fault, string? channelName = null) => new NoopHandle();
        public IDisposable AddReceiveFault(FaultRule fault, string? channelName = null) => new NoopHandle();
        public void TagFault(string faultId, IDisposable handle) { }

        public void ClearFaults(string? faultId = null)
        {
            ClearAllCalls++;
            if (_throwOnCall is not null && ClearAllCalls == _throwOnCall)
                throw new InvalidOperationException("injector unavailable");
        }

        public IDisposable SubscribeDecodedFrames(Action<DecodedFrame> onFrame) => throw new NotSupportedException();
        public double? GetSignalValue(string signalName, int maxAgeMs = 5000) => null;
        public double CurrentTimestamp => 0;
        public ValueTask<Result<Unit>> SendFrameAsync(CanFrame frame, CancellationToken ct) => throw new NotSupportedException();
        public IReadOnlyList<DecodedFrame> GetRecentDecodedFrames() => Array.Empty<DecodedFrame>();
    }

    private sealed class OrderRecordingFaultContext : IAssertionContext, IFaultInjectionContext, IPerCaseReset
    {
        public List<string> Events { get; } = new();
        public IDisposable AddFault(FaultRule fault, string? channelName = null) => new NoopHandle();
        public IDisposable AddReceiveFault(FaultRule fault, string? channelName = null) => new NoopHandle();
        public void TagFault(string faultId, IDisposable handle) { }
        public void ClearFaults(string? faultId = null) => Events.Add("clear");
        public void ResetPerCase() => Events.Add("reset");
        public IDisposable SubscribeDecodedFrames(Action<DecodedFrame> onFrame) => throw new NotSupportedException();
        public double? GetSignalValue(string signalName, int maxAgeMs = 5000) => null;
        public double CurrentTimestamp => 0;
        public ValueTask<Result<Unit>> SendFrameAsync(CanFrame frame, CancellationToken ct) => throw new NotSupportedException();
        public IReadOnlyList<DecodedFrame> GetRecentDecodedFrames() => Array.Empty<DecodedFrame>();
    }

    private sealed class NoopHandle : IDisposable
    {
        public void Dispose() { }
    }

    private sealed class CancelExecutor : IStepExecutor
    {
        private readonly CancellationTokenSource _cts;
        public CancelExecutor(CancellationTokenSource cts) => _cts = cts;
        public TestCaseStepKind Kind => TestCaseStepKind.Delay;
        public Task<StepResult> ExecuteAsync(TestCaseStep step, IAssertionContext ctx, CancellationToken ct)
        {
            _cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new StepResult(0, step.Kind, step.Label, StepStatus.Passed, "ok", null, null, 0));
        }
    }

    private sealed class FailingExecutor : IStepExecutor
    {
        public TestCaseStepKind Kind => TestCaseStepKind.Delay;
        public Task<StepResult> ExecuteAsync(TestCaseStep step, IAssertionContext ctx, CancellationToken ct)
            => Task.FromResult(new StepResult(0, step.Kind, step.Label, StepStatus.Failed, "boom", null, null, 0));
    }
}
