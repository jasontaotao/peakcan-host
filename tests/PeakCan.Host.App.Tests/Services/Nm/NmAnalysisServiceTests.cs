using FluentAssertions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services.Nm;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.Core.Analysis.Nm;
using PeakCan.Host.Core.Replay;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Nm;

/// <summary>
/// NM 分析从 transient 的 TraceViewerViewModel 抽成 singleton 服务后，
/// 它必须仍能独立工作（不依赖任何窗口），且缓存与 profile 选择是**会话级**状态。
/// <para>
/// 为什么必须抽：<c>TraceChatToolContext</c> 是 singleton，AI 视图独立打开时
/// 没有 TraceViewer 窗口。若 NM 分析还挂在 transient VM 上，singleton 会钉住
/// 一个已关闭窗口的实例（泄漏 + 状态错乱）。
/// </para>
/// </summary>
public class NmAnalysisServiceTests
{
    private static (NmAnalysisService Service, ITraceSessionRegistry Registry, ITraceSessionService Session)
        Build()
    {
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var session = Substitute.For<ITraceSessionService>();
        var dbc = Substitute.For<DbcService>(
            Microsoft.Extensions.Logging.Abstractions.NullLogger<DbcService>.Instance);
        return (new NmAnalysisService(new PeakCan.Host.App.Services.Trace.SessionSourcesAdapter(registry, session), dbc), registry, session);
    }

    [Fact]
    public async Task No_Loaded_Source_Throws_A_Clear_Error()
    {
        var (service, _, _) = Build();

        var act = () => service.GetSnapshotAsync(new NmToolQuery(), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*trace source*");
    }

    [Fact]
    public async Task Unknown_SourceId_Throws_Instead_Of_Returning_Empty()
    {
        var (service, registry, _) = Build();
        registry.GetService("nope").Returns((ITraceViewerService?)null);

        var act = () => service.GetSnapshotAsync(
            new NmToolQuery(SourceId: "nope"), CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*nope*");
    }

    [Fact]
    public void Cache_Invalidation_Is_A_Service_Level_Operation()
    {
        var (service, _, _) = Build();
        var key = new NmCacheKey(
            "s", null, 0, 1, "full", 0, 0, "p", "v");

        service.StoreReport(key, MakeReport(isPartial: false));
        service.TryGetCachedReport(key, out _).Should().BeTrue();

        service.InvalidateCache();

        service.TryGetCachedReport(key, out _).Should().BeFalse(
            "profile 文件变化/DBC 更换后，旧报告必须整体失效");
    }

    [Fact]
    public void Partial_Reports_Never_Enter_The_Cache()
    {
        var (service, _, _) = Build();
        var key = new NmCacheKey("s", null, 0, 1, "full", 0, 0, "p", "v");

        service.StoreReport(key, MakeReport(isPartial: true));

        service.TryGetCachedReport(key, out _).Should().BeFalse(
            "取消/超时产生的 partial 结果只属于本次请求（spec §9.4）");
    }

    [Fact]
    public void Profile_Selection_Is_Service_State_Not_Window_State()
    {
        var (service, _, _) = Build();

        service.NmProfileOptOut = true;
        service.NmExplicitProfilePath = null;

        service.NmProfileOptOut.Should().BeTrue(
            "用户选了「未选择企标」是会话级决定，关窗重开不该丢");
    }

    [Fact]
    public void EnsureSingleChannel_Rejects_Ambiguous_MultiChannel()
    {
        var frames = new[]
        {
            Frame(channel: 1), Frame(channel: 2),
        };

        var act = () => NmAnalysisService.EnsureSingleChannel(frames, channel: null);

        act.Should().Throw<InvalidOperationException>().WithMessage("*channel*");
    }

    [Fact]
    public void EnsureSingleChannel_Allows_Explicit_Or_Single_Channel()
    {
        var frames = new[] { Frame(channel: 1), Frame(channel: 2) };

        var explicitAct = () => NmAnalysisService.EnsureSingleChannel(frames, channel: 1);
        var singleAct = () => NmAnalysisService.EnsureSingleChannel(
            new[] { Frame(channel: 3) }, channel: null);

        explicitAct.Should().NotThrow();
        singleAct.Should().NotThrow();
    }

    [Fact]
    public void GetChannels_ReturnsDistinctChannelsInAscendingOrder()
    {
        var (service, registry, _) = Build();
        var viewer = Substitute.For<ITraceViewerService>();
        viewer.LoadedFrames.Returns(new[] { Frame(1), Frame(0), Frame(1) });
        registry.GetService("src").Returns(viewer);

        service.GetChannels("src").Should().Equal((ushort)0, (ushort)1);
    }

    [Fact]
    public void GetChannels_NoSource_ReturnsEmpty()
    {
        var (service, _, _) = Build();

        service.GetChannels().Should().BeEmpty("没有 source 时列不出通道，也不得猜测");
    }

    [Fact]
    public void GetChannels_NoSourceId_FallsBackToMaster()
    {
        var (service, registry, session) = Build();
        session.MasterSourceId.Returns("master");
        var viewer = Substitute.For<ITraceViewerService>();
        viewer.LoadedFrames.Returns(new[] { Frame(3) });
        registry.GetService("master").Returns(viewer);

        service.GetChannels().Should().Equal((ushort)3);
    }

    private static ReplayFrame Frame(ushort channel)
        => new(0, 0x100, 8, Array.Empty<byte>(), PeakCan.HIL.Core.FrameFlags.None, Channel: channel);

    private static NmReport MakeReport(bool isPartial)
        => new(
            new NmWindow(0, 1, "full"), "s", null,
            Array.Empty<NmEpisode>(),
            Array.Empty<NmMessageReport>(),
            Array.Empty<NmNodeReport>(),
            Array.Empty<NmEvent>(),
            Array.Empty<NmFinding>(),
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<NmCapabilityState>(),
            Array.Empty<NmInputMissing>(),
            Array.Empty<NmTruncation>(),
            EngineVersion: "v",
            IsPartial: isPartial);
}
