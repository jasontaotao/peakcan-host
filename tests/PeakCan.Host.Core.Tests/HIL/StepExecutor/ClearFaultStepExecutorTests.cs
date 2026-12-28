using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.HIL.Core.HIL.Contracts;
using PeakCan.HIL.Core.HIL.StepExecutor;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.Host.Core.Tests.Fakes;
using PeakCan.Host.Core.HIL.StepExecutor;

namespace PeakCan.Host.Core.Tests.HIL.StepExecutor;

public class ClearFaultStepExecutorTests
{
    private static readonly string[] ExpectedIds = { "f1" };

    [Fact]
    public async Task ClearFault_clears_by_FaultId()
    {
        var fakeCtx = new FakeIFaultInjectionContext();
        var executor = new ClearFaultStepExecutor();
        var step = TestCaseStep.Create(new ClearFaultStep(FaultId: "fault1"));

        var result = await executor.ExecuteAsync(step, fakeCtx, CancellationToken.None);

        Assert.Equal(StepStatus.Passed, result.Status);
        Assert.Single(fakeCtx.ClearedFaultIds);
        Assert.Equal("fault1", fakeCtx.ClearedFaultIds[0]);
    }

    [Fact]
    public async Task ClearFault_clears_all_when_FaultId_null()
    {
        var fakeCtx = new FakeIFaultInjectionContext();
        var executor = new ClearFaultStepExecutor();
        var step = TestCaseStep.Create(new ClearFaultStep(FaultId: null));

        var result = await executor.ExecuteAsync(step, fakeCtx, CancellationToken.None);

        Assert.Equal(StepStatus.Passed, result.Status);
        Assert.Equal(1, fakeCtx.ClearAllCallCount);
    }

    [Fact]
    public async Task ClearFault_with_FaultId_calls_ClearFaults_once()
    {
        var fakeCtx = new FakeIFaultInjectionContext();
        var executor = new ClearFaultStepExecutor();
        var step = TestCaseStep.Create(new ClearFaultStep(FaultId: "f1"));

        var result = await executor.ExecuteAsync(step, fakeCtx, CancellationToken.None);

        Assert.Equal(StepStatus.Passed, result.Status);
        Assert.Equal(ExpectedIds, fakeCtx.ClearedFaultIds);
        Assert.Equal(0, fakeCtx.ClearAllCallCount);
    }

    [Fact]
    public async Task ClearFault_returns_Failed_when_context_throws()
    {
        var fakeCtx = new ThrowingFaultContext();
        var executor = new ClearFaultStepExecutor();
        var step = TestCaseStep.Create(new ClearFaultStep(FaultId: "f1"));

        var result = await executor.ExecuteAsync(step, fakeCtx, CancellationToken.None);

        Assert.Equal(StepStatus.Failed, result.Status);
        Assert.Contains("injector unavailable", result.Message);
    }

    private sealed class ThrowingFaultContext : IAssertionContext, IFaultInjectionContext
    {
        public IDisposable AddFault(FaultRule fault, string? channelName = null) => throw new NotSupportedException();
        public IDisposable AddReceiveFault(FaultRule fault, string? channelName = null) => throw new NotSupportedException();
        public void TagFault(string faultId, IDisposable handle) { }
        public void ClearFaults(string? faultId = null) => throw new InvalidOperationException("injector unavailable");
        public IDisposable SubscribeDecodedFrames(Action<DecodedFrame> onFrame) => throw new NotSupportedException();
        public double? GetSignalValue(string signalName, int maxAgeMs = 5000) => null;
        public double CurrentTimestamp => 0;
        public ValueTask<Result<Unit>> SendFrameAsync(CanFrame frame, CancellationToken ct) => throw new NotSupportedException();
        public IReadOnlyList<DecodedFrame> GetRecentDecodedFrames() => Array.Empty<DecodedFrame>();
    }
}
