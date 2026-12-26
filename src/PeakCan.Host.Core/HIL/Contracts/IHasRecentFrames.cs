using PeakCan.HIL.Core;
namespace PeakCan.Host.Core.HIL.Contracts;

/// <summary>
/// Implemented by assertion contexts that maintain a recent-frames ring buffer.
/// Used by TestSuiteEngine to capture FramesAroundFailure on step failure.
/// </summary>
public interface IHasRecentFrames
{
    /// <summary>Snapshot of the ring buffer (copy). Thread-safe.</summary>
    IReadOnlyList<CanFrame> GetRecentFrames();

    /// <summary>Single-channel implementations share one buffer. Multi-channel contexts route by logical name.</summary>
    IReadOnlyList<CanFrame> GetRecentFrames(string? channelName) => GetRecentFrames();
}
