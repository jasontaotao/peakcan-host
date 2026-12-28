using PeakCan.HIL.Core.HIL.Contracts;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.HIL.Core;

namespace PeakCan.Host.Core.Tests.Fakes;

/// <summary>
/// Fake implementation of IFaultInjectionContext + IAssertionContext for testing executors.
/// </summary>
public sealed class FakeIFaultInjectionContext : IAssertionContext, IFaultInjectionContext
{
    // IAssertionContext (minimal stub)
    public IDisposable SubscribeDecodedFrames(Action<DecodedFrame> onFrame) => throw new NotImplementedException();
    public double? GetSignalValue(string signalName, int maxAgeMs = 5000) => null;
    public double CurrentTimestamp => 0;
    public System.Collections.Generic.IReadOnlyList<PeakCan.Host.Core.HIL.Contracts.DecodedFrame> GetRecentDecodedFrames() => Array.Empty<PeakCan.Host.Core.HIL.Contracts.DecodedFrame>();
    public ValueTask<Result<Unit>> SendFrameAsync(CanFrame frame, CancellationToken ct) => throw new NotImplementedException();

    // IFaultInjectionContext
    public List<FaultRule> AddedFaults { get; } = new();
    public List<(FaultRule Rule, string? ChannelName)> AddedFaultCalls { get; } = new();
    public List<(FaultRule Rule, string? ChannelName)> AddedReceiveFaultCalls { get; } = new();
    // 同一 FaultId 可登记多个句柄（Both 方向的发送/接收各一个）
    public Dictionary<string, List<IDisposable>> TaggedFaults { get; } = new();
    public int ClearAllCallCount { get; private set; }
    public List<string> ClearedFaultIds { get; } = new();

    public List<FaultRule> AddedReceiveFaults { get; } = new();

    public IDisposable AddFault(FaultRule fault, string? channelName = null)
    {
        AddedFaults.Add(fault);
        AddedFaultCalls.Add((fault, channelName));
        return new FakeFaultHandle(() => AddedFaults.Remove(fault));
    }

    public IDisposable AddReceiveFault(FaultRule fault, string? channelName = null)
    {
        AddedReceiveFaults.Add(fault);
        AddedReceiveFaultCalls.Add((fault, channelName));
        return new FakeFaultHandle(() => AddedReceiveFaults.Remove(fault));
    }

    public void TagFault(string faultId, IDisposable handle)
    {
        if (!TaggedFaults.TryGetValue(faultId, out var list))
            TaggedFaults[faultId] = list = new List<IDisposable>();
        list.Add(handle);
    }

    public void ClearFaults(string? faultId = null)
    {
        if (faultId is null) ClearAllCallCount++;
        else ClearedFaultIds.Add(faultId);
    }

    private sealed class FakeFaultHandle : IDisposable
    {
        private readonly Action _remove;
        public FakeFaultHandle(Action remove) => _remove = remove;
        public void Dispose() => _remove();
    }
}
