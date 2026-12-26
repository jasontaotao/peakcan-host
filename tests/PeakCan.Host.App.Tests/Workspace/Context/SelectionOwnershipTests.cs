using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.TestKit;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

/// <summary>
/// 清空所有权：本地选中变 null 只能清掉自己发布的证据。
/// Trace 与 Signal 共用同一个实时 SourceId——按 SourceId 判所有权会误清对方。
/// </summary>
public sealed class SelectionOwnershipTests
{
    private static TraceEntry Entry(uint id, ulong micros)
        => new()
        {
            Timestamp = Timestamp.FromMicroseconds(micros),
            Channel = new ChannelId(1),
            Id = new CanId(id, FrameFormat.Standard),
            Dlc = 1,
            DataHex = "01",
            Data = new byte[] { 0x01 },
        };

    private static (WorkspaceContext Context, TraceSelectionPublisher Trace,
        SignalSelectionPublisher Signal, TraceViewModel TraceVm, SignalViewModel SignalVm) Rig()
    {
        var context = new WorkspaceContext();
        var traceVm = new TraceViewModel();
        var signalVm = new SignalViewModel();
        signalVm.Latest.Add(new SignalEntry
        {
            Message = "M1", Signal = "S1",
            Channel = new ChannelId(1), TimestampMicroseconds = 1_000_000,
            FrameIdRaw = 0x100, FrameIsExtended = false,
        });
        signalVm.FilteredSignals.Add(signalVm.Latest[0]);

        // 两个发布者共用同一个 provider 实例 → Current 自然相同，
        // 这正是生产事实：Trace 与 Signal 共享一个实时会话 SourceId。
        var provider = new EvidenceSourceIdProvider();
        provider.BeginSession();

        return (context,
            new TraceSelectionPublisher(context, traceVm, provider, "trace"),
            new SignalSelectionPublisher(context, signalVm, provider, "signal.data"),
            traceVm, signalVm);
    }

    [Fact]
    public void Clear_TraceSelection_Does_Not_Clear_Signal_Evidence()
    {
        var (context, trace, signal, traceVm, signalVm) = Rig();
        traceVm.SelectedEntry = Entry(0x100, 1_000_000);
        signalVm.SelectedSignalKey = TestSignalKeys.Key("M1", "S1", channel: 1);

        var signalEvidence = context.SelectedEvidence;
        signalEvidence!.Origin.Should().Be(EvidenceOrigin.Signal, "前提：context 当前持有 Signal 证据");

        traceVm.SelectedEntry = null;

        context.SelectedEvidence.Should().BeSameAs(signalEvidence,
            "Trace 清空不得清掉 Signal 的证据——两者 SourceId 相同，只能按发布实例判所有权");
    }

    [Fact]
    public void Clear_SignalSelection_Does_Not_Clear_Trace_Evidence()
    {
        var (context, trace, signal, traceVm, signalVm) = Rig();
        signalVm.SelectedSignalKey = TestSignalKeys.Key("M1", "S1", channel: 1);
        traceVm.SelectedEntry = Entry(0x100, 1_000_000);

        var traceEvidence = context.SelectedEvidence;
        traceEvidence!.Origin.Should().Be(EvidenceOrigin.Trace, "前提：context 当前持有 Trace 证据");

        signalVm.SelectedSignalKey = null;

        context.SelectedEvidence.Should().BeSameAs(traceEvidence);
    }

    [Fact]
    public void Clear_TraceSelection_Does_Not_Clear_Offline_Evidence()
    {
        var (context, trace, _, traceVm, _) = Rig();
        var offline = new EvidenceRef(
            UdsOfflineFixtures.FingerprintA, 1, 200_000, UdsOfflineEvidence.ViewInstanceId,
            FrameIdRaw: 0x7E8, FrameIsExtended: false,
            Origin: EvidenceOrigin.UdsOffline, TransactionIndex: 1);
        context.PublishUdsEvidence(offline);

        traceVm.SelectedEntry = Entry(0x100, 1_000_000);
        // Trace 的这次发布会把 context 覆盖成 Trace 证据；再发布一次离线证据，
        // 才能建立「清空时当前证据属于别人」的前提——否则清空前后都是 Trace 自己
        // 发布的实例，测不出 owned-clear 是否误清。
        context.PublishUdsEvidence(offline);
        traceVm.SelectedEntry = null;

        context.SelectedEvidence.Should().BeSameAs(offline,
            "实时 Trace 清空不得清掉离线报告的共享证据");
    }

    [Fact]
    public void Adopted_Navigation_Evidence_Is_Clearable_By_Publisher()
    {
        var (context, _, _, traceVm, _) = Rig();
        // 先让 Trace 发布一条有主证据，建立「发布者的 _lastPublished ≠ 当前证据」前提。
        traceVm.SelectedEntry = Entry(0x100, 1_000_000);
        context.SelectedEvidence.Should().NotBeNull();

        // 定位器的 AI 回跳：把导航用的新实例写成当前证据（无主）。
        // ViewInstanceId 指向本发布者所属的实例（Rig 里 Trace 发布者是 "trace"）。
        var navigation = new EvidenceRef(
            "ses-nav", 1, 2_000_000UL, "trace", FrameIdRaw: 0x200, FrameIsExtended: false);
        context.SetCurrentEvidenceWithoutBroadcast(navigation);

        traceVm.SelectedEntry = null;

        context.SelectedEvidence.Should().BeNull(
            "导航产物没有所有者，它所属视图的发布者清空选中时必须清掉它；"
            + "否则 context 会残留证据，会话结束时被误挂失效横幅");
    }

    [Fact]
    public void Adopted_Navigation_Evidence_Is_Only_Clearable_By_Its_Target_View()
    {
        var (context, _, _, traceVm, _) = Rig();
        traceVm.SelectedEntry = Entry(0x100, 1_000_000);

        // AI 回跳导航到「另一个」追踪实例 trace#2；清理者仍是 "trace"。
        var navigation = new EvidenceRef(
            "ses-nav", 1, 2_000_000UL, "trace#2", FrameIdRaw: 0x200, FrameIsExtended: false);
        context.SetCurrentEvidenceWithoutBroadcast(navigation);

        traceVm.SelectedEntry = null;

        context.SelectedEvidence.Should().BeSameAs(navigation,
            "无主证据只能由它所属的视图实例清空；其它视图清空不得误清别的视图的导航结果");
    }

    [Fact]
    public void Clear_SignalSelection_Still_Clears_Its_Own_Evidence()
    {
        var (context, _, _, _, signalVm) = Rig();
        signalVm.SelectedSignalKey = TestSignalKeys.Key("M1", "S1", channel: 1);
        context.SelectedEvidence!.Origin.Should().Be(
            EvidenceOrigin.Signal, "前提：context 当前持有 Signal 自己发布的证据");

        signalVm.SelectedSignalKey = null;

        context.SelectedEvidence.Should().BeNull(
            "正路径对称：Signal 清空自己的选中必须清掉自己发布的证据");
    }

    [Fact]
    public void ClearSelectedEvidenceIfOwned_Tolerates_Null_And_Foreign_Instances()
    {
        var context = new WorkspaceContext();
        var mine = new EvidenceRef("s", 1, 1UL, "v");
        context.PublishTraceEvidence(mine);

        context.ClearSelectedEvidenceIfOwned(null, "v");
        context.ClearSelectedEvidenceIfOwned(mine with { ViewInstanceId = "other" }, "v");
        // 值相等但引用不同的副本同样不算自己发布的——所有权按实例判，不按 record 值判。
        context.ClearSelectedEvidenceIfOwned(mine with { }, "v");

        context.SelectedEvidence.Should().BeSameAs(mine,
            "只有同一个实例才算自己发布的；等值但不同实例不得清空");

        context.ClearSelectedEvidenceIfOwned(mine, "v");
        context.SelectedEvidence.Should().BeNull();
    }
}
