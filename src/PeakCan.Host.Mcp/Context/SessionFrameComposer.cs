using PeakCan.Host.Analysis.J1939;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.Mcp.Context;

public static class SessionFrameComposer
{
    /// <summary>
    /// 原始帧 + J1939 虚拟帧。无 TP.CM/TP.DT 时原样返回，不复制列表。
    /// </summary>
    public static IReadOnlyList<ReplayFrame> Compose(
        IReadOnlyList<ReplayFrame> raw,
        J1939ReassemblyService reassembly)
    {
        if (raw.Count == 0) return raw;
        var virtualFrames = J1939VirtualFrameMerger.ToVirtualFrames(reassembly.Reassemble(raw));
        return virtualFrames.Count == 0 ? raw : raw.Concat(virtualFrames).ToArray();
    }
}
