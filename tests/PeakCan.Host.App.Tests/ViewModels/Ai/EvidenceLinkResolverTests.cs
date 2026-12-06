using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.Odx;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Ai;

/// <summary>
/// 4e-3 子 spec §5：证据链接的路由。
/// <list type="bullet">
///   <item>NM 在 Anchor 判空之前分流；</item>
///   <item>Uds 只回跳离线事务，**绝不**拿去定位实时 Trace（坐标巧合会选中无关帧）；</item>
///   <item>unresolved → StaleSource 且不写选中。</item>
/// </list>
/// </summary>
public sealed class EvidenceLinkResolverTests
{
    private const string TraceSourceId = "ses-001";

    // CA1861：常量数组字面量不能直接作为实参（TreatWarningsAsErrors）。
    private static readonly string[] TraceInstanceIds = { "trace" };

    // ---- Trace rig ----

    private sealed class TraceRig : IDisposable
    {
        public WorkspaceContext Context { get; } = new();
        public TraceViewModel Trace { get; } = new();
        public List<string> Activated { get; } = new();
        public EvidenceLocator Locator { get; }

        public TraceRig()
        {
            Locator = new EvidenceLocator(
                Context,
                id => string.Equals(id, "trace", StringComparison.Ordinal) ? Trace : null,
                () => TraceInstanceIds,
                () => "trace",
                new SignalViewModel(),
                id => { Activated.Add(id); return true; });
        }

        public void Append(uint id, ushort channel, ulong micros)
            => Trace.AppendBatchCore(new[]
            {
                new CanFrame(new CanId(id, FrameFormat.Standard), new byte[] { 0x01 },
                    FrameFlags.None, new ChannelId(channel), Timestamp.FromMicroseconds(micros)),
            });

        public void Dispose() => Locator.Dispose();
    }

    // ---- NM host fakes ----

    private sealed class FakeNmHost : ITraceViewHost, INmPanelNavigator
    {
        public bool SelectResult { get; set; } = true;
        public string? SelectMessage { get; set; }
        public NmSelected? Selected { get; private set; }

        bool INmPanelNavigator.TrySelectEvent(NmSelected selected, out string? message)
        {
            Selected = selected;
            message = SelectMessage;
            return SelectResult;
        }

        public double AnchorTimestampSeconds => double.NaN;
        public double BlueAnchorTimestampSeconds => double.NaN;
        public void PlotSignal(WatchedSignalRow row) { }
        public void UnplotSignal(WatchedSignalRow row) { }
        public void RefreshFrameCounts() { }
        public IReadOnlyList<ReplayFrame> J1939VirtualFrames => Array.Empty<ReplayFrame>();
        public bool HasJ1939Reassembly => false;
        public void RefreshAtAnchor(double timestampSeconds) { }
        public void RefreshAtAnchorBlue(double timestampSeconds) { }
        public double MasterCurrentTimestamp => 0;
        public IReadOnlyList<(double XMin, double XMax)> CaptureChartViewports()
            => Array.Empty<(double, double)>();
    }

    private sealed class FakeAccessor(ITraceViewHost? host) : ITraceViewHostAccessor
    {
        public ITraceViewHost? CurrentTraceViewHost { get; set; } = host;
    }

    // ---- UDS VM ----

    private sealed class StubLoader(ReplayFrame[] frames) : IUdsOfflineTraceLoader
    {
        public Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
            => Task.FromResult(new UdsOfflineTraceLoadResult(frames, "ASC", UdsOfflineFixtures.FingerprintA));
    }

    private sealed class NoopDialogs : IFileDialogService
    {
        public string? ShowOpenDialog(string filter) => null;
        public string? ShowSaveDialog(string filter, string? defaultExt, string? initialDirectory) => null;
    }

    private sealed class NoopExport : IUdsExportPrompt
    {
        public string? ChooseSavePath(out bool isCsv) { isCsv = false; return null; }
        public bool ConfirmOverwrite(string path) => true;
        public UdsExportChoice AskRedaction() => UdsExportChoice.Cancel;
    }

    private sealed class NoopOdxService : IOdxImportService
    {
        public Task<OdxImportResult> ImportAsync(string path, CancellationToken ct = default)
            => Task.FromResult(OdxImportResult.Ok(0, 0, 0, Array.Empty<string>()));
    }

    private sealed class FakePresenter : IViewPresenter
    {
        public bool Result { get; set; } = true;
        public List<string> Presented { get; } = new();

        public bool TryPresent(string viewTypeId)
        {
            Presented.Add(viewTypeId);
            return Result;
        }
    }

    private static ReplayFrame Frame(uint id, params byte[] data)
        => new(0, id, (byte)data.Length, data, FrameFlags.None, IsExtended: false,
            Channel: 1, IsTransmit: null);

    private static async Task<UdsLogAnalysisViewModel> NewUdsVmAsync(
        string path = "report.asc", bool withPresenter = true)
    {
        var vm = new UdsLogAnalysisViewModel(
            new StubLoader(new[]
            {
                Frame(0x7E0, 0x02, 0x10, 0x01),
                Frame(0x7E8, 0x06, 0x50, 0x01, 0x00, 0x32, 0x01, 0xF4),
            }),
            new UdsOfflineAnalyzer(),
            AppShellViewModelTests.NewAiConversationVm(),
            new NoopDialogs(), new NoopExport(),
            new DidDatabase(userJsonPath: null), new RoutineDatabase(userJsonPath: null),
            new OdxImportViewModel(new NoopOdxService()))
        {
            Presenter = withPresenter ? new FakePresenter() : null,
            ChannelText = "1",
            FilePath = path,
        };
        await vm.AnalyzeAsync();
        return vm;
    }

    private static HandoffEvidence TraceEvidence(EvidenceRef anchor)
        => HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Trace, TraceSourceId, null, anchor.ChannelHandle,
            new TimeRange(anchor.TimestampMicroseconds, anchor.TimestampMicroseconds),
            new TraceSelected(anchor.FrameIdRaw ?? 0, anchor.FrameIsExtended ?? false,
                anchor.TimestampMicroseconds, null, null),
            Array.Empty<ResourceRef>(), anchor);

    private static EvidenceRef TraceAnchor(uint id, ushort channel, ulong micros)
        => new(TraceSourceId, channel, micros, "trace",
            FrameIdRaw: id, FrameIsExtended: false);

    private static HandoffEvidence NmEvidence(string sourceId = "nm-src")
        => HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Nm, sourceId, null, null,
            new TimeRange(2_500_000UL, 2_500_000UL),
            new NmSelected(2.5, "burst_observed", "ECU_A", 0),
            Array.Empty<ResourceRef>(), anchor: null);

    private static HandoffEvidence UdsEvidence(UdsLogAnalysisViewModel vm, int index)
        => HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Uds, vm.Report!.SourceId, null, null, null,
            new UdsSelected(index, 0x10, "SessionControl", "Positive", null),
            Array.Empty<ResourceRef>(),
            // Anchor 是「报告里那一帧」的事实记录：resolver 不用它定位，
            // 但 Anchor 为空会在路由前被判成 TargetGone（§5.2 第 2 步）。
            new EvidenceRef(vm.Report.SourceId, 1, 0UL, "uds.offline",
                FrameIdRaw: 0x7E8, FrameIsExtended: false, Origin: EvidenceOrigin.Uds));

    // ---- Trace ----

    [Fact]
    public async Task A_Hit_Routes_To_The_Workspace_Trace_Row()
    {
        using var rig = new TraceRig();
        rig.Append(0x7E8, 0x51, 5_000_000UL);
        var resolver = new EvidenceLinkResolver(
            rig.Context, rig.Locator, new FakeAccessor(null), await NewUdsVmAsync());

        var result = resolver.Resolve(TraceEvidence(TraceAnchor(0x7E8, 0x51, 5_000_000UL)));

        result.Outcome.Should().Be(LinkOutcome.Located);
        result.Message.Should().BeNull("成功且无副作用时不打扰用户");
        rig.Trace.SelectedEntry.Should().NotBeNull();
    }

    [Fact]
    public async Task A_Missing_Frame_Is_TargetGone_With_The_Locator_Message()
    {
        using var rig = new TraceRig();
        var resolver = new EvidenceLinkResolver(
            rig.Context, rig.Locator, new FakeAccessor(null), await NewUdsVmAsync());

        var result = resolver.Resolve(TraceEvidence(TraceAnchor(0x7E8, 0x51, 5_000_000UL)));

        result.Outcome.Should().Be(LinkOutcome.TargetGone);
        result.Message.Should().Contain("尚未出现");
    }

    [Fact]
    public async Task An_Unresolved_Source_Is_StaleSource_And_Writes_No_Selection()
    {
        using var rig = new TraceRig();
        rig.Append(0x7E8, 0x51, 5_000_000UL);
        rig.Context.MarkUnresolved(TraceSourceId);
        var resolver = new EvidenceLinkResolver(
            rig.Context, rig.Locator, new FakeAccessor(null), await NewUdsVmAsync());

        var result = resolver.Resolve(TraceEvidence(TraceAnchor(0x7E8, 0x51, 5_000_000UL)));

        result.Outcome.Should().Be(LinkOutcome.StaleSource);
        result.Message.Should().Contain("已卸载");
        rig.Trace.SelectedEntry.Should().BeNull("失效源不定位——帧可能早已被同号新数据复用");
    }

    // ---- UDS ----

    [Fact]
    public async Task Uds_Routes_To_The_Offline_Transaction_And_Never_To_The_Trace()
    {
        using var rig = new TraceRig();
        var uds = await NewUdsVmAsync();
        var index = uds.Report!.Transactions[0].Index;
        var resolver = new EvidenceLinkResolver(
            rig.Context, rig.Locator, new FakeAccessor(null), uds);

        var result = resolver.Resolve(UdsEvidence(uds, index));

        result.Outcome.Should().Be(LinkOutcome.Located);
        result.Message.Should().Contain("离线报告");
        uds.SelectedTransaction.Should().NotBeNull();
        rig.Activated.Should().BeEmpty("UDS 分支不做帧定位——坐标巧合会选中无关帧");
        rig.Trace.SelectedEntry.Should().BeNull();
    }

    [Fact]
    public async Task Uds_With_A_Stale_Transaction_Index_Is_TargetGone()
    {
        var uds = await NewUdsVmAsync();
        var resolver = new EvidenceLinkResolver(
            new WorkspaceContext(), CreateDetachedLocator(), new FakeAccessor(null), uds);

        var result = resolver.Resolve(UdsEvidence(uds, index: 999));

        result.Outcome.Should().Be(LinkOutcome.TargetGone);
        result.Message.Should().Contain("无法回到该离线报告的事务");
    }

    [Fact]
    public async Task Uds_With_A_Different_Report_Is_TargetGone()
    {
        var uds = await NewUdsVmAsync(path: "current.asc");
        var resolver = new EvidenceLinkResolver(
            new WorkspaceContext(), CreateDetachedLocator(), new FakeAccessor(null), uds);
        var index = uds.Report!.Transactions[0].Index;

        var stale = HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Uds, "another.asc", null, null, null,
            new UdsSelected(index, 0x10, "SessionControl", "Positive", null),
            Array.Empty<ResourceRef>(),
            new EvidenceRef("another.asc", 1, 0UL, "uds.offline",
                FrameIdRaw: 0x7E8, FrameIsExtended: false, Origin: EvidenceOrigin.Uds));

        var result = resolver.Resolve(stale);

        result.Outcome.Should().Be(LinkOutcome.TargetGone,
            "报告已换，序号只在原报告内有意义");
    }

    [Fact]
    public async Task A_Uds_Evidence_Without_An_Anchor_Is_TargetGone_Not_A_Crash()
    {
        var uds = await NewUdsVmAsync();
        var resolver = new EvidenceLinkResolver(
            new WorkspaceContext(), CreateDetachedLocator(), new FakeAccessor(null), uds);

        var evidence = HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Uds, "some.asc", null, null, null,
            new UdsSelected(1, 0x10, "SessionControl", "None", null),
            Array.Empty<ResourceRef>(), anchor: null);

        var result = resolver.Resolve(evidence);

        result.Outcome.Should().Be(LinkOutcome.TargetGone);
        result.Message.Should().Contain("没有可定位的帧坐标");
    }

    [Fact]
    public async Task A_Stale_Source_Wins_Over_A_Missing_Anchor()
    {
        // 4e-4 §3.1：UDS 无响应帧时 Anchor=null；旧报告被换掉时仍应报
        // 「来源已卸载」，而不是「没有可定位的帧坐标」。
        var uds = await NewUdsVmAsync();
        var context = new WorkspaceContext();
        context.MarkUnresolved("some.asc");
        var resolver = new EvidenceLinkResolver(
            context, CreateDetachedLocator(), new FakeAccessor(null), uds);

        var evidence = HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Uds, "some.asc", null, null, null,
            new UdsSelected(1, 0x10, "SessionControl", "None", null),
            Array.Empty<ResourceRef>(), anchor: null);

        var result = resolver.Resolve(evidence);

        result.Outcome.Should().Be(LinkOutcome.StaleSource);
        result.Message.Should().Contain("来源已卸载");
    }

    // ---- NM ----

    [Fact]
    public async Task Nm_Without_A_Host_Is_NoHost()
    {
        var resolver = new EvidenceLinkResolver(
            new WorkspaceContext(), CreateDetachedLocator(), new FakeAccessor(null),
            await NewUdsVmAsync());

        var result = resolver.Resolve(NmEvidence());

        result.Outcome.Should().Be(LinkOutcome.NoHost);
        result.Message.Should().Contain("NM 面板不在当前窗口");
    }

    [Fact]
    public async Task Nm_Evidence_With_An_Unresolved_Source_Still_Routes_To_The_Host()
    {
        // NM 的 SourceId 是 TraceViewer registry 的 GUID；即便该源被标失效，
        // 也必须先分流到 NM（它不靠 unresolved 决定落点）。
        var context = new WorkspaceContext();
        context.MarkUnresolved(NmEvidence().SourceId);
        var resolver = new EvidenceLinkResolver(
            context, CreateDetachedLocator(), new FakeAccessor(new FakeNmHost()),
            await NewUdsVmAsync());

        var result = resolver.Resolve(NmEvidence());

        result.Outcome.Should().Be(LinkOutcome.Located);
    }

    [Fact]
    public async Task Nm_With_A_Host_Selects_The_Event()
    {
        var host = new FakeNmHost();
        var resolver = new EvidenceLinkResolver(
            new WorkspaceContext(), CreateDetachedLocator(), new FakeAccessor(host),
            await NewUdsVmAsync());

        var result = resolver.Resolve(NmEvidence());

        result.Outcome.Should().Be(LinkOutcome.Located);
        host.Selected.Should().Be(new NmSelected(2.5, "burst_observed", "ECU_A", 0));
    }

    [Fact]
    public async Task Nm_Success_Can_Carry_A_Side_Effect_Message()
    {
        var host = new FakeNmHost { SelectMessage = "为定位该事件，已清除事件筛选" };
        var resolver = new EvidenceLinkResolver(
            new WorkspaceContext(), CreateDetachedLocator(), new FakeAccessor(host),
            await NewUdsVmAsync());

        var result = resolver.Resolve(NmEvidence());

        result.Outcome.Should().Be(LinkOutcome.Located);
        result.Message.Should().Contain("已清除事件筛选",
            "清筛选是显式副作用，必须告知用户");
    }

    [Fact]
    public async Task Nm_Routes_Before_The_Anchor_Null_Check()
    {
        // NM 证据的 Anchor 恒为 null；若判空在 NM 分流之前，NM 会被误杀。
        var host = new FakeNmHost();
        var resolver = new EvidenceLinkResolver(
            new WorkspaceContext(), CreateDetachedLocator(), new FakeAccessor(host),
            await NewUdsVmAsync());

        var result = resolver.Resolve(NmEvidence());

        host.Selected.Should().NotBeNull("NM 证据在 Anchor 判空之前就必须被分流");
        result.Outcome.Should().NotBe(LinkOutcome.TargetGone);
    }

    [Fact]
    public async Task Nm_Host_Miss_Is_TargetGone()
    {
        var host = new FakeNmHost { SelectResult = false, SelectMessage = "该事件已不在当前 NM 分析结果中" };
        var resolver = new EvidenceLinkResolver(
            new WorkspaceContext(), CreateDetachedLocator(), new FakeAccessor(host),
            await NewUdsVmAsync());

        var result = resolver.Resolve(NmEvidence());

        result.Outcome.Should().Be(LinkOutcome.TargetGone);
        result.Message.Should().Contain("已不在当前 NM 分析结果中");
    }

    private static EvidenceLocator CreateDetachedLocator()
        => new(new WorkspaceContext(), _ => null, () => Array.Empty<string>(), () => null,
            new SignalViewModel());

    // ---- OpenEvidence：调用方的状态契约 ----

    private static AiConversationViewModel AddEvidenceMessage(
        AiConversationViewModel ai, HandoffEvidence evidence)
    {
        ai.ChatMessages.Add(new ChatMessageViewModel("assistant", "x")
        {
            Evidence = new[] { evidence },
        });
        return ai;
    }

    [Fact]
    public async Task OpenEvidence_Writes_The_Side_Effect_Message_On_Success()
    {
        using var rig = new TraceRig();
        var uds = await NewUdsVmAsync();
        var ai = AppShellViewModelTests.NewAiConversationVm();
        ai.LinkResolver = new EvidenceLinkResolver(
            rig.Context, rig.Locator, new FakeAccessor(null), uds);

        var index = uds.Report!.Transactions[0].Index;
        var evidence = UdsEvidence(uds, index);
        AddEvidenceMessage(ai, evidence);

        ai.OpenEvidenceCommand.Execute(evidence.EvidenceId);

        ai.StatusMessage.Should().Contain("离线报告",
            "成功但有副作用（回跳事务）时也要让用户知道落点");
    }

    [Fact]
    public async Task OpenEvidence_Writes_The_Failure_Message()
    {
        using var rig = new TraceRig();
        var uds = await NewUdsVmAsync();
        var ai = AppShellViewModelTests.NewAiConversationVm();
        ai.LinkResolver = new EvidenceLinkResolver(
            rig.Context, rig.Locator, new FakeAccessor(null), uds);

        var evidence = TraceEvidence(TraceAnchor(0x7E8, 0x51, 5_000_000UL));
        AddEvidenceMessage(ai, evidence);

        ai.OpenEvidenceCommand.Execute(evidence.EvidenceId);

        ai.StatusMessage.Should().Contain("尚未出现");
    }

    [Fact]
    public async Task OpenEvidence_Success_Without_A_Message_Does_Not_Clear_The_Status()
    {
        using var rig = new TraceRig();
        rig.Append(0x7E8, 0x51, 5_000_000UL);
        var uds = await NewUdsVmAsync();
        var ai = AppShellViewModelTests.NewAiConversationVm();
        ai.LinkResolver = new EvidenceLinkResolver(
            rig.Context, rig.Locator, new FakeAccessor(null), uds);
        ai.StatusMessage = "上一条错误信息";

        var evidence = TraceEvidence(TraceAnchor(0x7E8, 0x51, 5_000_000UL));
        AddEvidenceMessage(ai, evidence);

        ai.OpenEvidenceCommand.Execute(evidence.EvidenceId);

        ai.StatusMessage.Should().Be("上一条错误信息",
            "成功且无提示时写空串会顺手抹掉用户还没看到的信息");
    }
}
