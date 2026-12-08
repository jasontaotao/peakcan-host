using System.Collections.ObjectModel;
using FluentAssertions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services.Nm;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core.Replay;
using PeakCan.HIL.Core.Dbc;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.ChatTools;

/// <summary>
/// 单例 <see cref="TraceChatToolContext"/> 的契约（子 spec §2.2）。
/// <para>
/// 关键约束：**工具始终可用**。监视列表在会话服务里，集合操作不依赖窗口；
/// 窗口级副作用（画图/锚点刷新）通过可选 <see cref="ITraceViewHost"/> 承接，
/// 无宿主时降级而不是让工具失败。
/// </para>
/// </summary>
public class TraceChatToolContextTests
{
    private static (TraceChatToolContext Ctx, ITraceSessionService Session,
        ITraceSessionRegistry Registry, NmAnalysisService Nm) Build()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DbcService>.Instance);
        var nm = new NmAnalysisService(new PeakCan.Host.App.Services.Trace.SessionSourcesAdapter(registry, session), dbc);
        return (new TraceChatToolContext(session, registry, dbc, nm), session, registry, nm);
    }

    private static WatchedSignalRow Row(string signal = "Voltage")
        => new("0x100", "BMS", signal, "V", null, true, 1, 12.5);

    private static TraceSource Source(string id)
        => new(id, id, $@"C:\{id}.asc", new ScottPlot.Color(), new ScottPlot.LineStyle());

    // ---- 无宿主时的降级 ----

    [Fact]
    public void AddWatchedSignals_Without_Host_Still_Mutates_The_Session_List()
    {
        var (ctx, session, _, _) = Build();
        var row = Row();

        ctx.AddWatchedSignals([row]);

        session.WatchedSignals.Should().ContainSingle("监视列表是会话级状态，与窗口无关");
        ctx.AnchorTimestampSeconds.Should().Be(double.NaN);
        ctx.BlueAnchorTimestampSeconds.Should().Be(double.NaN);
    }

    [Fact]
    public void RemoveWatchedSignal_Without_Host_Still_Removes()
    {
        var (ctx, session, _, _) = Build();
        var row = Row();
        session.WatchedSignals.Add(row);

        var result = ctx.RemoveWatchedSignal("0x100.Voltage");

        result.Outcome.Should().Be(WatchMutationOutcome.Applied);
        session.WatchedSignals.Should().BeEmpty();
    }

    [Fact]
    public void GetFrames_Without_Host_Returns_Raw_Frames()
    {
        var (ctx, _, registry, _) = Build();
        var frames = new[] { new ReplayFrame(0, 0x100, 8, [], PeakCan.HIL.Core.FrameFlags.None, Channel: 1) };
        registry.GetFrames("s1").Returns(frames);

        ctx.GetFrames("s1").Should().BeEquivalentTo(frames);
        ctx.CurrentTraceViewHost.Should().BeNull();
    }

    // ---- 有宿主时的窗口级副作用 ----

    [Fact]
    public void AddWatchedSignals_With_Host_Plots_And_Refreshes()
    {
        var (ctx, _, _, _) = Build();
        var host = Substitute.For<ITraceViewHost>();
        host.AnchorTimestampSeconds.Returns(5.0);
        host.BlueAnchorTimestampSeconds.Returns(7.0);
        ctx.AttachTraceViewHost(host);
        var row = Row();

        ctx.AddWatchedSignals([row]);

        host.Received(1).PlotSignal(row);
        host.Received(1).RefreshFrameCounts();
        host.Received(1).RefreshAtAnchor(5.0);
        host.Received(1).RefreshAtAnchorBlue(7.0);
    }

    [Fact]
    public void RemoveWatchedSignal_With_Host_Unplots_The_Removed_Row()
    {
        var (ctx, session, _, _) = Build();
        var host = Substitute.For<ITraceViewHost>();
        ctx.AttachTraceViewHost(host);
        var row = Row();
        session.WatchedSignals.Add(row);

        ctx.RemoveWatchedSignal("0x100.Voltage");

        // 只删行不撤曲线，用户看到「列表里没了但图上还在」。
        host.Received(1).UnplotSignal(row);
    }

    [Fact]
    public void GetFrames_Merges_J1939_Virtual_Frames()
    {
        var (ctx, _, registry, _) = Build();
        var raw = new[] { new ReplayFrame(0, 0x100, 8, [], PeakCan.HIL.Core.FrameFlags.None, Channel: 1) };
        var virtualFrames = new[] { new ReplayFrame(0, 0x18F, 8, [], PeakCan.HIL.Core.FrameFlags.None, Channel: 1) };
        registry.GetFrames("s1").Returns(raw);
        var host = Substitute.For<ITraceViewHost>();
        host.J1939VirtualFrames.Returns(virtualFrames);
        host.HasJ1939Reassembly.Returns(true);
        ctx.AttachTraceViewHost(host);

        var frames = ctx.GetFrames("s1");

        frames.Should().HaveCount(2, "多帧报文的完整载荷只存在于虚拟帧，不并入则 AI 工具零命中");
        frames.Should().Contain(virtualFrames[0]);
    }

    [Fact]
    public void HasJ1939Reassembly_Is_False_Without_Host()
    {
        var (ctx, _, _, _) = Build();

        ctx.HasJ1939Reassembly.Should().BeFalse(
            "无窗口即无虚拟帧是事实，不能假装能查到");
    }

    // ---- 宿主注册/注销 ----

    [Fact]
    public void Detach_Only_Clears_When_Still_The_Attached_Host()
    {
        var (ctx, _, _, _) = Build();
        var first = Substitute.For<ITraceViewHost>();
        var second = Substitute.For<ITraceViewHost>();

        ctx.AttachTraceViewHost(first);
        ctx.AttachTraceViewHost(second);
        // 旧窗口晚到的 Detach 不得把新窗口的宿主抹掉。
        ctx.DetachTraceViewHost(first);

        ctx.CurrentTraceViewHost.Should().BeSameAs(second,
            "关旧窗→开新窗→旧窗 Dispose 晚到的时序下，新宿主不能凭空消失");

        ctx.DetachTraceViewHost(second);
        ctx.CurrentTraceViewHost.Should().BeNull();
    }

    // ---- 会话级成员 ----

    [Fact]
    public void Group_Operations_Work_Without_Host()
    {
        var (ctx, _, _, _) = Build();

        var id = ctx.CreateGroup("组1", ["0x100.Voltage"]);

        ctx.SignalGroups.Should().ContainSingle(g => g.Id == id);
        ctx.AddToGroup(id, ["0x100.Current"]).Should().Be(1);
        ctx.RemoveFromGroup(id, ["0x100.Voltage"]).Should().Be(1);
        ctx.SetGroupNotes(id, "备注");
        ctx.SignalGroups.Single(g => g.Id == id).Notes.Should().Be("备注");
    }

    [Fact]
    public void GetDbcInfo_Without_Dbc_Returns_Zero_Counts()
    {
        var (ctx, _, _, _) = Build();

        var info = ctx.GetDbcInfo();

        info.MessageCount.Should().Be(0);
        info.SignalCount.Should().Be(0);
        info.SourcePath.Should().BeNull();
    }

    [Fact]
    public void Seek_Without_Host_But_With_Master_Source_Still_Works()
    {
        var (ctx, session, registry, _) = Build();
        session.MasterSourceId.Returns("s1");
        registry.Sources.Returns([Source("s1")]);
        var service = Substitute.For<ITraceViewerService>();
        registry.GetService("s1").Returns(service);

        ctx.Seek(3.5).Should().BeTrue("_masterService 只是 registry 的缓存，不需要窗口");
        service.Received(1).Seek(3.5);
    }

    [Fact]
    public void Seek_Without_Any_Source_Returns_False()
    {
        var (ctx, _, _, _) = Build();

        ctx.Seek(1.0).Should().BeFalse();
    }

    [Fact]
    public void GetTraceInfo_Reads_Master_From_Registry_Without_Host()
    {
        var (ctx, session, registry, _) = Build();
        session.MasterSourceId.Returns("s1");
        registry.Sources.Returns([Source("s1")]);
        var service = Substitute.For<ITraceViewerService>();
        service.TotalDuration.Returns(120.0);
        service.CurrentTimestamp.Returns(42.0);
        registry.GetService("s1").Returns(service);

        var info = ctx.GetTraceInfo();

        info.TotalDuration.Should().Be(120.0);
        info.CurrentTimestamp.Should().Be(42.0);
    }
}
