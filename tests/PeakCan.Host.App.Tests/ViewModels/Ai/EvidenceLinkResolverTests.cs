using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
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

        public TraceRig(UdsLogAnalysisViewModel? uds = null)
        {
            Locator = new EvidenceLocator(
                Context,
                id => string.Equals(id, "trace", StringComparison.Ordinal) ? Trace : null,
                () => TraceInstanceIds,
                () => "trace",
                new SignalViewModel(),
                id => { Activated.Add(id); return true; },
                uds);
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
    {
        var tx = vm.Report!.Transactions[0];
        var coordinate = UdsOfflineEvidence.CoordinateOf(vm.Report, tx)!.Value;
        return HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Uds, vm.Report.SourceId, vm.Report.SourceId, null, null,
            new UdsSelected(index, 0x10, "SessionControl", "Positive", null),
            Array.Empty<ResourceRef>(),
            // Anchor 是定位器的输入：坐标来自报告里的事务 0，序号由参数指定，
            // 这样「旧序号」用例能命中序号一致性校验而不是坐标不匹配。
            new EvidenceRef(vm.Report.SourceId, coordinate.ChannelHandle,
                coordinate.TimestampMicroseconds, UdsOfflineEvidence.ViewInstanceId,
                FrameIdRaw: coordinate.FrameIdRaw, FrameIsExtended: coordinate.IsExtended,
                Origin: EvidenceOrigin.UdsOffline, TransactionIndex: index));
    }

    // ---- Trace ----

    [Fact]
    public void A_Hit_Routes_To_The_Workspace_Trace_Row()
    {
        using var rig = new TraceRig();
        rig.Append(0x7E8, 0x51, 5_000_000UL);
        var resolver = new EvidenceLinkResolver(
            rig.Context, rig.Locator, new FakeAccessor(null));

        var result = resolver.Resolve(TraceEvidence(TraceAnchor(0x7E8, 0x51, 5_000_000UL)));

        result.Outcome.Should().Be(LinkOutcome.Located);
        result.Message.Should().BeNull("成功且无副作用时不打扰用户");
        rig.Trace.SelectedEntry.Should().NotBeNull();
    }

    [Fact]
    public void A_Missing_Frame_Is_TargetGone_With_The_Locator_Message()
    {
        using var rig = new TraceRig();
        var resolver = new EvidenceLinkResolver(
            rig.Context, rig.Locator, new FakeAccessor(null));

        var result = resolver.Resolve(TraceEvidence(TraceAnchor(0x7E8, 0x51, 5_000_000UL)));

        result.Outcome.Should().Be(LinkOutcome.TargetGone);
        result.Message.Should().Contain("尚未出现");
    }

    [Fact]
    public void An_Unresolved_Source_Is_StaleSource_And_Writes_No_Selection()
    {
        using var rig = new TraceRig();
        rig.Append(0x7E8, 0x51, 5_000_000UL);
        rig.Context.MarkUnresolved(TraceSourceId);
        var resolver = new EvidenceLinkResolver(
            rig.Context, rig.Locator, new FakeAccessor(null));

        var result = resolver.Resolve(TraceEvidence(TraceAnchor(0x7E8, 0x51, 5_000_000UL)));

        result.Outcome.Should().Be(LinkOutcome.StaleSource);
        result.Message.Should().Contain("已卸载");
        rig.Trace.SelectedEntry.Should().BeNull("失效源不定位——帧可能早已被同号新数据复用");
    }

    // ---- UDS ----

    [Fact]
    public async Task Uds_Routes_To_The_Offline_Transaction_And_Never_To_The_Trace()
    {
        var uds = await NewUdsVmAsync();
        using var rig = new TraceRig(uds);
        var index = uds.Report!.Transactions[0].Index;
        var resolver = new EvidenceLinkResolver(
            rig.Context, rig.Locator, new FakeAccessor(null));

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
            new WorkspaceContext(), UdsLocator(uds), new FakeAccessor(null));

        var result = resolver.Resolve(UdsEvidence(uds, index: 999));

        result.Outcome.Should().Be(LinkOutcome.TargetGone);
        result.Message.Should().Contain("证据序号与当前报告不一致");
        uds.SelectedTransaction.Should().BeNull("序号对不上时不得按近似行选中");
    }

    [Fact]
    public async Task Uds_With_A_Different_Report_Is_TargetGone()
    {
        var uds = await NewUdsVmAsync(path: "current.asc");
        var resolver = new EvidenceLinkResolver(
            new WorkspaceContext(), UdsLocator(uds), new FakeAccessor(null));
        var index = uds.Report!.Transactions[0].Index;

        // 另一个合法指纹：报告已换，序号只在原报告内有意义。
        var stale = HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Uds, UdsOfflineFixtures.FingerprintB, null, null, null,
            new UdsSelected(index, 0x10, "SessionControl", "Positive", null),
            Array.Empty<ResourceRef>(),
            new EvidenceRef(UdsOfflineFixtures.FingerprintB, 1, 0UL,
                UdsOfflineEvidence.ViewInstanceId,
                FrameIdRaw: 0x7E8, FrameIsExtended: false,
                Origin: EvidenceOrigin.UdsOffline, TransactionIndex: index));

        var result = resolver.Resolve(stale);

        result.Outcome.Should().Be(LinkOutcome.TargetGone,
            "报告已换，序号只在原报告内有意义");
        result.Message.Should().Contain("报告与证据来源不一致");
    }

    [Fact]
    public async Task A_Uds_Evidence_Without_An_Anchor_Is_TargetGone_Not_A_Crash()
    {
        var uds = await NewUdsVmAsync();
        var resolver = new EvidenceLinkResolver(
            new WorkspaceContext(), UdsLocator(uds), new FakeAccessor(null));

        var evidence = HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Uds, "some.asc", null, null, null,
            new UdsSelected(1, 0x10, "SessionControl", "None", null),
            Array.Empty<ResourceRef>(), anchor: null);

        var result = resolver.Resolve(evidence);

        result.Outcome.Should().Be(LinkOutcome.TargetGone);
        result.Message.Should().Be("该 AI 证据没有可定位的结论帧（离线报告只锚最终响应）");
    }

    [Fact]
    public async Task A_Stale_Source_Wins_Over_A_Missing_Anchor()
    {
        // 4e-4 §3.1：UDS 无响应帧时 Anchor=null；旧报告被换掉时仍应报
        // 「来源已卸载」，而不是「没有可定位的结论帧」。
        var uds = await NewUdsVmAsync();
        var context = new WorkspaceContext();
        context.MarkUnresolved("some.asc");
        var resolver = new EvidenceLinkResolver(
            context, UdsLocator(uds), new FakeAccessor(null));

        var evidence = HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Uds, "some.asc", null, null, null,
            new UdsSelected(1, 0x10, "SessionControl", "None", null),
            Array.Empty<ResourceRef>(), anchor: null);

        var result = resolver.Resolve(evidence);

        result.Outcome.Should().Be(LinkOutcome.StaleSource);
        result.Message.Should().Contain("来源已卸载");
    }

    [Fact]
    public async Task AI_Link_Without_Anchor_Fails_Explicitly()
    {
        var uds = await NewUdsVmAsync();
        var resolver = new EvidenceLinkResolver(
            new WorkspaceContext(), UdsLocator(uds), new FakeAccessor(null));
        var evidence = HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Uds, uds.Report!.SourceId, uds.Report.SourceId, null, null,
            new UdsSelected(1, 0x10, "SessionControl", "None", null),
            Array.Empty<ResourceRef>(), anchor: null);

        var result = resolver.Resolve(evidence);

        result.Outcome.Should().Be(LinkOutcome.TargetGone);
        result.Message.Should().Be("该 AI 证据没有可定位的结论帧（离线报告只锚最终响应）");
        uds.SelectedTransaction.Should().BeNull();
    }

    [Fact]
    public async Task AI_Link_Rejects_Old_Index_When_Coordinates_Differ()
    {
        var uds = await NewUdsVmAsync();                 // 一份报告，事务 #1
        var tx = uds.Report!.Transactions[0];
        var anchor = UdsOfflineEvidence.CoordinateOf(uds.Report, tx)!.Value
            with { FrameIdRaw = 0x123 };                 // 同源、同序号，坐标不同
        var evidence = HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Uds, uds.Report.SourceId, uds.Report.SourceId, null, null,
            new UdsSelected(tx.Index, 0x10, "SessionControl", "Positive", null),
            Array.Empty<ResourceRef>(),
            new EvidenceRef(uds.Report.SourceId, anchor.ChannelHandle, anchor.TimestampMicroseconds,
                UdsOfflineEvidence.ViewInstanceId,
                FrameIdRaw: anchor.FrameIdRaw, FrameIsExtended: anchor.IsExtended,
                Origin: EvidenceOrigin.UdsOffline, TransactionIndex: tx.Index));

        var result = new EvidenceLinkResolver(
            new WorkspaceContext(), UdsLocator(uds), new FakeAccessor(null)).Resolve(evidence);

        result.Outcome.Should().Be(LinkOutcome.TargetGone, "坐标不一致时不得按旧序号猜一行");
        uds.SelectedTransaction.Should().BeNull();
    }

    [Fact]
    public async Task AI_Link_Updates_Shared_Evidence_Without_Republish_Loop()
    {
        var uds = await NewUdsVmAsync();
        var context = new WorkspaceContext();
        using var locator = new EvidenceLocator(context, _ => null, () => Array.Empty<string>(),
            () => null, new SignalViewModel(), udsOffline: uds);
        using var publisher = new UdsOfflineSelectionPublisher(
            context, uds, NullLogger<UdsOfflineSelectionPublisher>.Instance);
        var tx = uds.Report!.Transactions[0];
        var coordinate = UdsOfflineEvidence.CoordinateOf(uds.Report, tx)!.Value;
        var evidence = HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Uds, uds.Report.SourceId, uds.Report.SourceId, null, null,
            new UdsSelected(tx.Index, 0x10, "SessionControl", "Positive", null),
            Array.Empty<ResourceRef>(),
            new EvidenceRef(uds.Report.SourceId, coordinate.ChannelHandle, coordinate.TimestampMicroseconds,
                UdsOfflineEvidence.ViewInstanceId,
                FrameIdRaw: coordinate.FrameIdRaw, FrameIsExtended: coordinate.IsExtended,
                Origin: EvidenceOrigin.UdsOffline, TransactionIndex: tx.Index));
        var broadcasts = 0;
        context.SelectedEvidenceChanged += _ => broadcasts++;
        var anchorBefore = evidence.Anchor;

        var result = new EvidenceLinkResolver(context, locator, new FakeAccessor(null)).Resolve(evidence);

        result.Outcome.Should().Be(LinkOutcome.Located);
        context.SelectedEvidence!.Origin.Should().Be(EvidenceOrigin.UdsOffline,
            "用户已跳到该事务，共享上下文应跟随");
        context.SelectedEvidence.TransactionIndex.Should().Be(tx.Index);
        broadcasts.Should().Be(1, "回跳只产生一次新发布，不得回环");
        evidence.Anchor.Should().BeSameAs(anchorBefore, "AI 快照不可变，定位不得替换证据对象");
    }

    // ---- NM ----

    [Fact]
    public void Nm_Without_A_Host_Is_NoHost()
    {
        var resolver = new EvidenceLinkResolver(
            new WorkspaceContext(), CreateDetachedLocator(), new FakeAccessor(null));

        var result = resolver.Resolve(NmEvidence());

        result.Outcome.Should().Be(LinkOutcome.NoHost);
        result.Message.Should().Contain("NM 面板不在当前窗口");
    }

    [Fact]
    public void Nm_Evidence_With_An_Unresolved_Source_Still_Routes_To_The_Host()
    {
        // NM 的 SourceId 是 TraceViewer registry 的 GUID；即便该源被标失效，
        // 也必须先分流到 NM（它不靠 unresolved 决定落点）。
        var context = new WorkspaceContext();
        context.MarkUnresolved(NmEvidence().SourceId);
        var resolver = new EvidenceLinkResolver(
            context, CreateDetachedLocator(), new FakeAccessor(new FakeNmHost()));

        var result = resolver.Resolve(NmEvidence());

        result.Outcome.Should().Be(LinkOutcome.Located);
    }

    [Fact]
    public void Nm_With_A_Host_Selects_The_Event()
    {
        var host = new FakeNmHost();
        var resolver = new EvidenceLinkResolver(
            new WorkspaceContext(), CreateDetachedLocator(), new FakeAccessor(host));

        var result = resolver.Resolve(NmEvidence());

        result.Outcome.Should().Be(LinkOutcome.Located);
        host.Selected.Should().Be(new NmSelected(2.5, "burst_observed", "ECU_A", 0));
    }

    [Fact]
    public void Nm_Success_Can_Carry_A_Side_Effect_Message()
    {
        var host = new FakeNmHost { SelectMessage = "为定位该事件，已清除事件筛选" };
        var resolver = new EvidenceLinkResolver(
            new WorkspaceContext(), CreateDetachedLocator(), new FakeAccessor(host));

        var result = resolver.Resolve(NmEvidence());

        result.Outcome.Should().Be(LinkOutcome.Located);
        result.Message.Should().Contain("已清除事件筛选",
            "清筛选是显式副作用，必须告知用户");
    }

    [Fact]
    public void Nm_Routes_Before_The_Anchor_Null_Check()
    {
        // NM 证据的 Anchor 恒为 null；若判空在 NM 分流之前，NM 会被误杀。
        var host = new FakeNmHost();
        var resolver = new EvidenceLinkResolver(
            new WorkspaceContext(), CreateDetachedLocator(), new FakeAccessor(host));

        var result = resolver.Resolve(NmEvidence());

        host.Selected.Should().NotBeNull("NM 证据在 Anchor 判空之前就必须被分流");
        result.Outcome.Should().NotBe(LinkOutcome.TargetGone);
    }

    [Fact]
    public void Nm_Host_Miss_Is_TargetGone()
    {
        var host = new FakeNmHost { SelectResult = false, SelectMessage = "该事件已不在当前 NM 分析结果中" };
        var resolver = new EvidenceLinkResolver(
            new WorkspaceContext(), CreateDetachedLocator(), new FakeAccessor(host));

        var result = resolver.Resolve(NmEvidence());

        result.Outcome.Should().Be(LinkOutcome.TargetGone);
        result.Message.Should().Contain("已不在当前 NM 分析结果中");
    }

    private static EvidenceLocator CreateDetachedLocator()
        => new(new WorkspaceContext(), _ => null, () => Array.Empty<string>(), () => null,
            new SignalViewModel());

    /// <summary>没有 Trace 实例、只挂离线 VM 的定位器（UDS 回跳不需要 Trace）。</summary>
    private static EvidenceLocator UdsLocator(UdsLogAnalysisViewModel uds)
        => new(new WorkspaceContext(), _ => null, () => Array.Empty<string>(), () => null,
            new SignalViewModel(), udsOffline: uds);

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
        var uds = await NewUdsVmAsync();
        using var rig = new TraceRig(uds);
        var ai = AppShellViewModelTests.NewAiConversationVm();
        ai.LinkResolver = new EvidenceLinkResolver(
            rig.Context, rig.Locator, new FakeAccessor(null));

        var index = uds.Report!.Transactions[0].Index;
        var evidence = UdsEvidence(uds, index);
        AddEvidenceMessage(ai, evidence);

        ai.OpenEvidenceCommand.Execute(evidence.EvidenceId);

        ai.StatusMessage.Should().Contain("离线报告",
            "成功但有副作用（回跳事务）时也要让用户知道落点");
    }

    [Fact]
    public void OpenEvidence_Writes_The_Failure_Message()
    {
        using var rig = new TraceRig();
        var ai = AppShellViewModelTests.NewAiConversationVm();
        ai.LinkResolver = new EvidenceLinkResolver(
            rig.Context, rig.Locator, new FakeAccessor(null));

        var evidence = TraceEvidence(TraceAnchor(0x7E8, 0x51, 5_000_000UL));
        AddEvidenceMessage(ai, evidence);

        ai.OpenEvidenceCommand.Execute(evidence.EvidenceId);

        ai.StatusMessage.Should().Contain("尚未出现");
    }

    [Fact]
    public void OpenEvidence_Success_Without_A_Message_Does_Not_Clear_The_Status()
    {
        using var rig = new TraceRig();
        rig.Append(0x7E8, 0x51, 5_000_000UL);
        var ai = AppShellViewModelTests.NewAiConversationVm();
        ai.LinkResolver = new EvidenceLinkResolver(
            rig.Context, rig.Locator, new FakeAccessor(null));
        ai.StatusMessage = "上一条错误信息";

        var evidence = TraceEvidence(TraceAnchor(0x7E8, 0x51, 5_000_000UL));
        AddEvidenceMessage(ai, evidence);

        ai.OpenEvidenceCommand.Execute(evidence.EvidenceId);

        ai.StatusMessage.Should().Be("上一条错误信息",
            "成功且无提示时写空串会顺手抹掉用户还没看到的信息");
    }
}
