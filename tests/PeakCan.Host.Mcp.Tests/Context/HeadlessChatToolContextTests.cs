using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.Analysis.J1939;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.J1939;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.Nm;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.Context;

public sealed class HeadlessChatToolContextTests
{
    private static HeadlessChatToolContext NewContext()
    {
        var store = new HeadlessTraceStore();
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        return new HeadlessChatToolContext(store, dbc, new NmAnalysisService(store, dbc));
    }

    [Fact]
    public void UnsupportedMembers_ThrowNotSupported()
    {
        using var ctx = NewContext();
        Assert.Throws<NotSupportedException>(() => ctx.Seek(1.0));
        Assert.Throws<NotSupportedException>(() => ctx.CreateGroup("g", null));
    }

    [Fact]
    public void Anchors_AreNaN()
    {
        using var ctx = NewContext();
        double.IsNaN(ctx.AnchorTimestampSeconds).Should().BeTrue();
        double.IsNaN(ctx.BlueAnchorTimestampSeconds).Should().BeTrue();
    }

    [Fact]
    public void Compose_AppendsReassembledMultiFrameSignal()
    {
        // 复用 J1939ReassemblyServiceTests 的 BAM 构造方式：49 字节、7 包、PGN 0xEC00/0xEB00。
        var payload = Enumerable.Range(0, 49).Select(i => (byte)(i + 1)).ToArray();
        var frames = new List<ReplayFrame>();
        var cmId = J1939Id.Compose(6, 0x00EC00, 0x01, 0xFF);
        var dtId = J1939Id.Compose(6, 0x00EB00, 0x01, 0xFF);
        frames.Add(new ReplayFrame(1.0, cmId, 8,
            TpCmMessage.Bam((ushort)payload.Length, 7, 0x00FEF1).Encode(), FrameFlags.None, true));
        for (var i = 0; i < 7; i++)
        {
            var take = Math.Min(7, payload.Length - i * 7);
            var chunk = payload.Skip(i * 7).Take(take).ToArray();
            frames.Add(new ReplayFrame(1.01 + i * 0.01, dtId, 8,
                new TpDtMessage((byte)(i + 1), chunk).Encode(), FrameFlags.None, true));
        }

        var composed = SessionFrameComposer.Compose(frames, new J1939ReassemblyService());
        composed.Count.Should().BeGreaterThan(frames.Count);
    }

    [Fact]
    public void Compose_NoTpFrames_ReturnsRawFramesUnchanged()
    {
        var raw = new List<ReplayFrame>
        {
            new(0.1, 0x100, 8, new byte[8], FrameFlags.None),
            new(0.2, 0x200, 8, new byte[8], FrameFlags.None),
        };
        SessionFrameComposer.Compose(raw, new J1939ReassemblyService()).Should().Equal(raw);
    }
}
