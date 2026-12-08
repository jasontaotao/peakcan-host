using System.Collections.ObjectModel;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.Core.Analysis.Nm;
using PeakCan.Host.Core.Replay;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// 4e-3 子 spec §4.2：NM 面板的两个 AI 入口。
/// <list type="bullet">
///   <item>解读选中事件 → 构造真实 <see cref="NmSelected"/> 快照；</item>
///   <item>总结整份报告 → 纯文本预填，**不构造快照**，并清掉上一次暂存。</item>
/// </list>
/// </summary>
public class NmHandoffTests
{
    private static NmProfile Profile()
        => new(NmProfileSource.None, Array.Empty<NmMessageDef>(), new NmTimings(),
            Array.Empty<NmNodeDef>(), Array.Empty<NmConfigConflict>(), Array.Empty<string>(),
            new NmProvenance());

    private static NmReport Report(double t = 2.5)
        => new(new NmWindow(0, 10, "full"), "src", null,
            Array.Empty<NmEpisode>(), Array.Empty<NmMessageReport>(), Array.Empty<NmNodeReport>(),
            new[] { new NmEvent(t, "burst_observed", "ECU_A", "0x500", "3 帧短间隔", 0, "measured") },
            Array.Empty<NmFinding>(), Array.Empty<string>(), Array.Empty<string>(),
            Array.Empty<NmCapabilityState>(), Array.Empty<NmInputMissing>(),
            Array.Empty<NmTruncation>());

    private static AiConversationViewModel BuildAi(
        ITraceSessionService session, ITraceSessionRegistry registry, DbcService dbc)
    {
        var nm = new PeakCan.Host.Analysis.Nm.NmAnalysisService(new PeakCan.Host.App.Services.Trace.SessionSourcesAdapter(registry, session), dbc);
        var ctx = new TraceChatToolContext(session, registry, dbc, nm);
        return new AiConversationViewModel(ctx, ctx, NullLogger<AiConversationViewModel>.Instance);
    }

    private static (TraceViewerViewModel Vm, AiConversationViewModel Ai) NewVm()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(new List<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var ai = BuildAi(session, registry, dbc);
        var vm = new TraceViewerViewModel(session, registry, dbc,
            NullLogger<TraceViewerViewModel>.Instance,
            new TraceSessionLibrary(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nmh-{Guid.NewGuid():N}.tmtrace"),
                NullLogger<TraceSessionLibrary>.Instance),
            aiConversation: ai);
        return (vm, ai);
    }

    private static void ApplyReport(TraceViewerViewModel vm, NmReport report, string? dbcPath = null,
        string? dbcHash = null)
        => vm.ApplyNmReport(new NmToolSnapshot(
            "src", 1, dbcPath, dbcHash, Profile(), report, Array.Empty<ReplayFrame>()));

    [Fact]
    public void Interpret_Event_Builds_A_Real_NmSelected_Snapshot()
    {
        var (vm, ai) = NewVm();
        ApplyReport(vm, Report(t: 2.5), dbcPath: @"C:\db\ecu.dbc", dbcHash: "sha256:aa");
        vm.NmSelectedEvent = vm.NmEventRows[0];

        vm.InterpretNmEventInAiCommand.Execute(null);

        ai.HasPendingHandoff.Should().BeTrue("解读事件必须暂存快照，发送时挂到 user 消息上");
        var evidence = ai.PendingHandoffForTest!;
        var selected = evidence.Selected.Should().BeOfType<NmSelected>().Subject;
        selected.T.Should().Be(2.5);
        selected.Type.Should().Be("burst_observed");
        selected.Subject.Should().Be("ECU_A");
        selected.EpisodeIndex.Should().Be(0);
        evidence.Origin.Should().Be(HandoffOrigin.Nm);
        evidence.SourceId.Should().Be("src");
        evidence.ResourceFingerprint.Should().Be("sha256:aa");
        evidence.Resources.Should().ContainSingle().Which.Path.Should().Be(@"C:\db\ecu.dbc");
        evidence.Anchor.Should().BeNull("NM 没有帧坐标");
        ai.ChatMessages.Should().BeEmpty("只预填，不自动发送");
        vm.RightPanelSelectedIndex.Should().Be(TraceViewerViewModel.ChatPanelTabIndex,
            "NM 面板在窗口内，切到 AI 页就足够");
    }

    [Fact]
    public void Interpret_Event_Without_A_Report_Snapshot_Falls_Back_To_Plain_Text()
    {
        // 没有报告快照（理论上 CanExecute 挡住，但命令可被直接调用）：
        // 预填文本，不构造假证据。
        var (vm, ai) = NewVm();
        vm.NmSelectedEvent = new NmEventRowVm(
            2.5, "2.500", "burst_observed", "ECU_A", "d", "measured", 0, "0x500");

        vm.InterpretNmEventInAiCommand.Execute(null);

        ai.HasPendingHandoff.Should().BeFalse("没有真实报告就不该伪造 NM 快照");
        ai.ChatInput.Should().Contain("时间: 2.500");
    }

    [Fact]
    public void Summarize_Drops_Any_Previous_Pending_Evidence()
    {
        var (vm, ai) = NewVm();
        ApplyReport(vm, Report());
        vm.NmSelectedEvent = vm.NmEventRows[0];
        vm.InterpretNmEventInAiCommand.Execute(null);
        ai.HasPendingHandoff.Should().BeTrue("前置条件：先有一次事件解读");

        vm.SummarizeNmInAiCommand.Execute(null);

        ai.HasPendingHandoff.Should().BeFalse(
            "总结是另起一个问题，不该挂上一条无关的事件快照");
        ai.ChatInput.Should().Contain("请总结这次 NM");
        ai.ChatMessages.Should().BeEmpty("只预填，不自动发送");
        vm.RightPanelSelectedIndex.Should().Be(TraceViewerViewModel.ChatPanelTabIndex);
    }
}
