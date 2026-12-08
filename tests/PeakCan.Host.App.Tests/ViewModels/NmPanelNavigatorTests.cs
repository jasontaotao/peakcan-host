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
/// 4e-3 子 spec §5.3：NM 面板的「回到某条事件」实现。
/// <list type="bullet">
///   <item>命中被筛选隐藏 → 清筛选并给出副作用提示；</item>
///   <item>超过事件表 500 条上限 → 明确失败，不静默选中不可见行；</item>
///   <item>报告未生成 / 事件已不在 → 明确失败。</item>
/// </list>
/// </summary>
public class NmPanelNavigatorTests
{
    private static NmProfile Profile()
        => new(NmProfileSource.None, Array.Empty<NmMessageDef>(), new NmTimings(),
            Array.Empty<NmNodeDef>(), Array.Empty<NmConfigConflict>(), Array.Empty<string>(),
            new NmProvenance());

    private static NmEvent Event(double t, string type)
        => new(t, type, "ECU_A", "0x500", "detail", 0, "measured");

    private static NmReport Report(params NmEvent[] events)
        => new(new NmWindow(0, 10, "full"), "src", null,
            Array.Empty<NmEpisode>(), Array.Empty<NmMessageReport>(), Array.Empty<NmNodeReport>(),
            events, Array.Empty<NmFinding>(), Array.Empty<string>(), Array.Empty<string>(),
            Array.Empty<NmCapabilityState>(), Array.Empty<NmInputMissing>(),
            Array.Empty<NmTruncation>());

    private static AiConversationViewModel BuildAi(
        ITraceSessionService session, ITraceSessionRegistry registry, DbcService dbc)
    {
        var nm = new PeakCan.Host.Analysis.Nm.NmAnalysisService(new PeakCan.Host.App.Services.Trace.SessionSourcesAdapter(registry, session), dbc);
        var ctx = new TraceChatToolContext(session, registry, dbc, nm);
        return new AiConversationViewModel(ctx, ctx, NullLogger<AiConversationViewModel>.Instance);
    }

    private static TraceViewerViewModel NewVm()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(new List<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var ai = BuildAi(session, registry, dbc);
        return new TraceViewerViewModel(session, registry, dbc,
            NullLogger<TraceViewerViewModel>.Instance,
            new TraceSessionLibrary(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nmnav-{Guid.NewGuid():N}.tmtrace"),
                NullLogger<TraceSessionLibrary>.Instance),
            aiConversation: ai);
    }

    private static void Apply(TraceViewerViewModel vm, NmReport report)
        => vm.ApplyNmReport(new NmToolSnapshot(
            "src", 1, null, null, Profile(), report, Array.Empty<ReplayFrame>()));

    [Fact]
    public void A_Filtered_Event_Is_Revealed_By_Clearing_The_Filter()
    {
        var vm = NewVm();
        Apply(vm, Report(
            Event(2.5, "burst_observed"),
            Event(3.5, "sender_silent")));
        vm.NmSelectedEventTypeFilter = "空档";   // 只留 sender_silent，目标被隐藏
        vm.NmEventRows.Should().NotContain(r => r.Type == "burst_observed");

        var ok = ((INmPanelNavigator)vm).TrySelectEvent(
            new NmSelected(2.5, "burst_observed", "ECU_A", 0), out var message);

        ok.Should().BeTrue();
        message.Should().Contain("已清除事件筛选",
            "清筛选是显式副作用，不能静默丢掉用户的筛选上下文");
        vm.NmSelectedEvent.Should().NotBeNull();
        vm.NmSelectedEvent!.Type.Should().Be("burst_observed");
        vm.NmSelectedEventTypeFilter.Should().Be(NmEventFilters.All,
            "清除后的筛选状态必须回到「全部」");
        vm.RightPanelSelectedIndex.Should().Be(TraceViewerViewModel.NmPanelTabIndex);
    }

    [Fact]
    public void A_Stale_Event_Fails_With_A_Reason()
    {
        var vm = NewVm();
        Apply(vm, Report(Event(2.5, "burst_observed")));

        var ok = ((INmPanelNavigator)vm).TrySelectEvent(
            new NmSelected(9.9, "burst_observed", "ECU_A", 0), out var message);

        ok.Should().BeFalse("报告重新分析后事件已不在，不能选近似行");
        message.Should().Contain("已不在当前 NM 分析结果中");
    }

    [Fact]
    public void Without_A_Report_The_Navigator_Says_So()
    {
        var vm = NewVm();

        var ok = ((INmPanelNavigator)vm).TrySelectEvent(
            new NmSelected(2.5, "burst_observed", "ECU_A", 0), out var message);

        ok.Should().BeFalse();
        message.Should().Contain("没有 NM 分析结果");
    }

    [Fact]
    public void An_Event_Beyond_The_500_Row_Cap_Fails_Explicitly()
    {
        var vm = NewVm();
        // 600 条事件，目标在 550s（排序后超出前 500 条）。
        Apply(vm, Report(Enumerable.Range(0, 600)
            .Select(i => Event(i, i == 550 ? "burst_observed" : "sender_silent"))
            .ToArray()));
        vm.NmEventRows.Should().HaveCount(500, "事件表硬上限");

        var ok = ((INmPanelNavigator)vm).TrySelectEvent(
            new NmSelected(550, "burst_observed", "ECU_A", 0), out var message);

        ok.Should().BeFalse("选中一个看不见的行等于什么都没发生");
        message.Should().Contain("500 条上限");
    }

    [Fact]
    public void A_Filter_Is_Not_Cleared_When_Clearing_Cannot_Reveal_The_Row()
    {
        // 审查 MEDIUM：目标在 500 条上限之外时，清筛选也显示不了它——
        // 白丢用户的筛选上下文与「显式副作用」约定相反。
        var vm = NewVm();
        Apply(vm, Report(Enumerable.Range(0, 600)
            .Select(i => Event(i, i == 550 ? "burst_observed" : "sender_silent"))
            .ToArray()));
        vm.NmSelectedEventTypeFilter = "空档";   // 用户当前的筛选
        vm.NmSelectedEventTypeFilter.Should().Be("空档");

        var ok = ((INmPanelNavigator)vm).TrySelectEvent(
            new NmSelected(550, "burst_observed", "ECU_A", 0), out var message);

        ok.Should().BeFalse();
        vm.NmSelectedEventTypeFilter.Should().Be("空档",
            "清筛选也无法让目标出现时，不得丢掉用户的筛选状态");
        message.Should().Contain("当前筛选未被清除");
    }
}
