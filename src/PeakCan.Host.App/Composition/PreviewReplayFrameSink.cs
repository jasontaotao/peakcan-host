using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Composition;

/// <summary>
/// 预览回放的默认 sink：丢弃所有回放帧，绝不触达硬件发送路径。
/// 真正的总线输出经显式 ReplayOutputSession 串行派发。
/// </summary>
public sealed class PreviewReplayFrameSink : IReplayFrameSink
{
    public ValueTask SendFrameAsync(ReplayFrame frame, CancellationToken ct = default)
        => ValueTask.CompletedTask;
}
