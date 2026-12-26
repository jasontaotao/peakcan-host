using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.TestKit;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.Odx;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Uds.Database;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

/// <summary>
/// 9d Task 6：离线 UDS 证据的定位分支。
/// <para>
/// 三条硬契约：
/// <list type="bullet">
///   <item>离线证据绝不回落到实时 Trace（坐标巧合也不行）；</item>
///   <item>坐标是主键，事务序号只做一致性校验与多候选消歧；</item>
///   <item>失败/失效文案只写离线页，不污染 Trace / Signal 页头。</item>
/// </list>
/// </para>
/// </summary>
public sealed class EvidenceLocatorOfflineTests
{
    // ---- fakes（与 UdsTransactionRevealTests 同款，私有一份避免跨文件依赖）----

    private sealed class FakePresenter : IViewPresenter
    {
        public bool Result { get; set; } = true;
        public List<string> Presented { get; } = new();
        public bool TryPresent(string viewTypeId) { Presented.Add(viewTypeId); return Result; }
    }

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

    private sealed class NoopOdx : IOdxImportService
    {
        public Task<OdxImportResult> ImportAsync(string path, CancellationToken ct = default)
            => Task.FromResult(OdxImportResult.Ok(0, 0, 0, Array.Empty<string>()));
    }

    private static ReplayFrame Frame(uint id, params byte[] data)
        => new(0, id, (byte)data.Length, data, FrameFlags.None, IsExtended: false,
            Channel: 1, IsTransmit: null);

    private static ReplayFrame FrameAt(double timestampSeconds, uint id, params byte[] data)
        => new(timestampSeconds, id, (byte)data.Length, data, FrameFlags.None, IsExtended: false,
            Channel: 1, IsTransmit: null);

    private static readonly ReplayFrame[] Frames =
    [
        Frame(0x7E0, 0x02, 0x10, 0x01),
        Frame(0x7E8, 0x06, 0x50, 0x01, 0x00, 0x32, 0x01, 0xF4),
    ];

    // 两条事务的锚点帧必须**坐标不同**（这里用时间戳区分），
    // 否则「序号指向另一条事务」的用例会因为坐标撞车而无法区分。
    private static readonly ReplayFrame[] TwoTransactionFrames =
    [
        Frame(0x7E0, 0x02, 0x10, 0x01),
        Frame(0x7E8, 0x06, 0x50, 0x01, 0x00, 0x32, 0x01, 0xF4),
        FrameAt(0.1, 0x7E0, 0x03, 0x22, 0xF1, 0x90),
        FrameAt(0.1, 0x7E8, 0x05, 0x62, 0xF1, 0x90, 0x41),
    ];

    private static async Task<UdsLogAnalysisViewModel> AnalyzedVmAsync(
        FakePresenter? presenter, ReplayFrame[]? frames = null)
    {
        var vm = new UdsLogAnalysisViewModel(
            new StubLoader(frames ?? Frames), new UdsOfflineAnalyzer(),
            AppShellViewModelTests.NewAiConversationVm(),
            new NoopDialogs(), new NoopExport(),
            new DidDatabase(userJsonPath: null), new RoutineDatabase(userJsonPath: null),
            new OdxImportViewModel(new NoopOdx()))
        {
            Presenter = presenter,
            ChannelText = "1",
            FilePath = "log.asc",
        };
        await vm.AnalyzeAsync();
        return vm;
    }

    /// <summary>
    /// 测试装置。**必须挂真实的 <see cref="UdsOfflineSelectionPublisher"/>**：
    /// 「定位器写 VM 选中不得回环发布」只有在发布者在场时才可能违反；
    /// 不挂它，去掉抑制的破坏也不会产生第二次广播，该用例会假绿。
    /// </summary>
    private sealed class Rig : IDisposable
    {
        private static readonly string[] TraceInstances = { "trace" };
        private readonly UdsOfflineSelectionPublisher _publisher;

        public WorkspaceContext Context { get; } = new();
        public TraceViewModel Trace { get; } = new();
        public SignalViewModel Signal { get; } = new();
        public EvidenceLocator Locator { get; }

        public Rig(UdsLogAnalysisViewModel vm, bool withOffline = true)
        {
            Locator = new EvidenceLocator(
                Context,
                id => string.Equals(id, "trace", StringComparison.Ordinal) ? Trace : null,
                () => TraceInstances,
                () => "trace",
                Signal,
                _ => true,
                withOffline ? vm : null);
            _publisher = new UdsOfflineSelectionPublisher(
                Context, vm, NullLogger<UdsOfflineSelectionPublisher>.Instance);
        }

        public void Dispose()
        {
            Locator.Dispose();
            _publisher.Dispose();
        }
    }

    private static EvidenceRef EvidenceFor(UdsLogAnalysisViewModel vm, UdsOfflineTransaction tx)
    {
        var coordinate = UdsOfflineEvidence.CoordinateOf(vm.Report!, tx)!.Value;
        return new EvidenceRef(
            vm.Report!.SourceId, coordinate.ChannelHandle, coordinate.TimestampMicroseconds,
            UdsOfflineEvidence.ViewInstanceId,
            FrameIdRaw: coordinate.FrameIdRaw, FrameIsExtended: coordinate.IsExtended,
            Origin: EvidenceOrigin.UdsOffline, TransactionIndex: tx.Index);
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Selects_Transaction_By_Coordinates()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        using var rig = new Rig(vm);
        var tx = vm.Report!.Transactions[0];

        rig.Context.PublishUdsEvidence(EvidenceFor(vm, tx));

        vm.SelectedTransaction.Should().BeSameAs(tx);
        vm.LocateFailureText.Should().BeEmpty();
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Uses_Index_To_Disambiguate_Duplicate_Coordinates()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        using var rig = new Rig(vm);
        var original = vm.Report!.Transactions[0];
        var clone = original with { Index = original.Index + 1 };
        vm.Report = vm.Report with { Transactions = new[] { original, clone } };

        var evidence = EvidenceFor(vm, clone) with { TransactionIndex = clone.Index };
        rig.Context.PublishUdsEvidence(evidence);

        vm.SelectedTransaction.Should().BeSameAs(clone, "重复坐标时序号用于消歧");
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Rejects_Index_Coordinate_Mismatch()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        using var rig = new Rig(vm);
        var tx = vm.Report!.Transactions[0];

        rig.Context.PublishUdsEvidence(EvidenceFor(vm, tx) with { TransactionIndex = tx.Index + 9 });

        vm.SelectedTransaction.Should().BeNull();
        vm.LocateFailureText.Should().Contain("证据序号与当前报告不一致");
        rig.Trace.LocateFailureText.Should().BeEmpty("离线失败不得写进实时 Trace 页头");
        rig.Signal.LocateFailureText.Should().BeEmpty();
    }

    /// <summary>
    /// 序号在报告里真实存在、但属于另一条事务：坐标是主键，不能反过来按序号改选。
    /// <para>
    /// 若实现被改成「删掉坐标匹配、只按序号查」，单用「序号不存在」的用例
    /// （<see cref="Locate_Offline_Evidence_Rejects_Index_Coordinate_Mismatch"/>）
    /// 会落入另一条失败文案，测试仍绿——本用例才真正钉死「序号不能当主键」。
    /// </para>
    /// </summary>
    [Fact]
    public async Task Locate_Offline_Evidence_Rejects_Index_That_Belongs_To_Another_Transaction()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter(), TwoTransactionFrames);
        using var rig = new Rig(vm);
        var first = vm.Report!.Transactions[0];
        var second = vm.Report.Transactions[1];

        // 坐标指向第一条事务，序号却是第二条事务的（序号本身在报告里有效）。
        rig.Context.PublishUdsEvidence(EvidenceFor(vm, first) with { TransactionIndex = second.Index });

        vm.SelectedTransaction.Should().BeNull("序号指向别的事务时不得改选另一行");
        vm.LocateFailureText.Should().Contain("证据序号与当前报告不一致");
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Rejects_Source_Mismatch()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        using var rig = new Rig(vm);
        var tx = vm.Report!.Transactions[0];

        rig.Context.PublishUdsEvidence(EvidenceFor(vm, tx) with { SourceId = UdsOfflineFixtures.FingerprintB });

        vm.LocateFailureText.Should().Contain("报告与证据来源不一致");
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Rejects_Missing_Transaction()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        using var rig = new Rig(vm);
        var tx = vm.Report!.Transactions[0];

        rig.Context.PublishUdsEvidence(EvidenceFor(vm, tx) with { FrameIdRaw = 0x123, TimestampMicroseconds = 42 });

        vm.SelectedTransaction.Should().BeNull();
        vm.LocateFailureText.Should().Be("目标事务不在当前 UDS 离线报告中（文件已变化或报告不完整）");
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Rejects_Invalid_Evidence_Format()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        using var rig = new Rig(vm);

        rig.Context.PublishUdsEvidence(new EvidenceRef(
            "not-a-fingerprint", 1, 1UL, UdsOfflineEvidence.ViewInstanceId,
            FrameIdRaw: 0x7E8, FrameIsExtended: false,
            Origin: EvidenceOrigin.UdsOffline, TransactionIndex: 1));

        vm.LocateFailureText.Should().Be("证据格式无效，无法定位");
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Never_Falls_Back_To_Trace()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        using var rig = new Rig(vm);
        // 危险 fixture：Trace 里放一条与离线锚点**完全同 ID/格式/通道/微秒**的帧。
        // 若离线证据被错误地交给实时 Trace 分支，这一帧一定会被选中。
        var tx = vm.Report!.Transactions[0];
        var evidence = EvidenceFor(vm, tx);
        rig.Trace.AppendBatchCore(new[]
        {
            new CanFrame(new CanId(evidence.FrameIdRaw!.Value, FrameFormat.Standard), new byte[] { 0x01 },
                FrameFlags.None, new ChannelId(evidence.ChannelHandle),
                Timestamp.FromMicroseconds(evidence.TimestampMicroseconds)),
        });

        rig.Context.PublishUdsEvidence(evidence);

        rig.Trace.SelectedEntry.Should().BeNull("离线证据与实时域不互通，坐标巧合也不行");
        rig.Trace.LocateFailureText.Should().BeEmpty("不得把离线失败写进 Trace 页头");
        rig.Signal.LocateFailureText.Should().BeEmpty();
        vm.SelectedTransaction.Should().BeSameAs(tx, "离线证据必须在离线页按坐标定位");
        vm.LocateFailureText.Should().BeEmpty();
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Presentation_Failure_Reports_And_Does_Not_Select()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter { Result = false });
        using var rig = new Rig(vm);
        var tx = vm.Report!.Transactions[0];

        rig.Context.PublishUdsEvidence(EvidenceFor(vm, tx));

        vm.SelectedTransaction.Should().BeNull();
        vm.LocateFailureText.Should().Be("无法激活 UDS 离线视图（可能已被关闭或布局正在重建）");
    }

    /// <summary>
    /// R12：滚动是提交的一部分。视图处理器抛异常时必须保留旧选中与旧证据，
    /// 恢复用户原来的筛选，并把真实异常原因写进离线页横幅。
    /// <para>
    /// fixture 必须预置非空旧选中 / 已发布的旧证据 / 非空筛选：旧选中为 null 时，
    /// 「不提交选中」与「旧证据未变」都无从谈起，破坏「滚动先于提交」也测不出来。
    /// 定位入口用 <see cref="EvidenceLocator.TryLocateUdsOffline"/>（AI 回跳路径），
    /// 而不是先向 context 发布一条新证据——发布本身就会改写 context，
    /// 那时「旧证据保留」不再是定位器的职责。
    /// </para>
    /// </summary>
    [Fact]
    public async Task Locate_Offline_Evidence_Scroll_Exception_Does_Not_Commit_Selection()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter(), TwoTransactionFrames);
        using var rig = new Rig(vm);
        var first = vm.Report!.Transactions[0];
        var second = vm.Report.Transactions[1];

        // 预置旧状态：用户已选中第一条，发布器已把旧证据写进 context。
        vm.SelectedTransaction = first;
        var oldEvidence = rig.Context.SelectedEvidence;
        oldEvidence.Should().NotBeNull("先决条件：旧选中已发布为共享证据");
        vm.FilterText = "不存在的服务";

        vm.LocateRequested += _ => throw new InvalidOperationException("grid torn down");
        rig.Locator.TryLocateUdsOffline(EvidenceFor(vm, second), out var failure).Should().BeFalse();

        vm.SelectedTransaction.Should().BeSameAs(first, "滚动失败不得提交选中");
        rig.Context.SelectedEvidence.Should().BeSameAs(oldEvidence, "滚动失败不得改变旧证据");
        vm.FilterText.Should().Be("不存在的服务", "失败的定位必须恢复原筛选");
        failure.Should().Contain("无法滚动到目标事务（视图异常）");
        vm.LocateFailureText.Should().Contain("无法滚动到目标事务（视图异常）");
    }

    [Fact]
    public async Task TryLocateUdsOffline_Without_Offline_View_Fails_With_Text()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        using var rig = new Rig(vm, withOffline: false);

        var located = rig.Locator.TryLocateUdsOffline(
            EvidenceFor(vm, vm.Report!.Transactions[0]), out var failure);

        located.Should().BeFalse("离线页不存在时不能假装定位成功");
        failure.Should().Be("UDS 离线视图不可用，无法定位",
            "必须明确说明落点不可用，且不得回落到实时 Trace");
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Ambiguous_Candidates_Rejected()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        using var rig = new Rig(vm);
        var original = vm.Report!.Transactions[0];
        var clone = original with { Index = original.Index + 1 };
        vm.Report = vm.Report with { Transactions = new[] { original, clone } };

        // 两条事务坐标相同，序号都不等于 99 → 不能任选一条。
        var evidence = EvidenceFor(vm, clone) with { TransactionIndex = 99 };
        rig.Context.PublishUdsEvidence(evidence);

        vm.SelectedTransaction.Should().BeNull();
        vm.LocateFailureText.Should()
            .Be("证据与当前报告不一致（存在多条候选事务），无法定位");
    }

    private static TraceEntry NewTraceEntry(uint id)
        => new()
        {
            Timestamp = Timestamp.FromMicroseconds(1_000_000),
            Channel = new ChannelId(1),
            Id = new CanId(id, FrameFormat.Standard),
            Dlc = 1,
            DataHex = "01",
            Data = new byte[] { 0x01 },
        };

    [Fact]
    public async Task Locator_ClearAll_Clears_Trace_Signal_And_UdsOffline_Exactly_Once()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        using var rig = new Rig(vm);

        rig.Trace.SelectedEntry = NewTraceEntry(0x100);
        rig.Signal.Latest.Add(new SignalEntry { Message = "M1", Signal = "S1", Channel = new ChannelId(0x51) });
        rig.Signal.FilteredSignals.Add(rig.Signal.Latest[0]);
        rig.Signal.SelectedSignalKey = TestSignalKeys.Key("M1", "S1");
        rig.Context.PublishUdsEvidence(EvidenceFor(vm, vm.Report!.Transactions[0]));
        vm.SelectedTransaction.Should().NotBeNull("前提：离线选中已建立");

        var nullBroadcasts = 0;
        rig.Context.SelectedEvidenceChanged += e =>
        {
            if (e is null) nullBroadcasts++;
        };

        rig.Context.ClearSelectedEvidence();

        rig.Trace.SelectedEntry.Should().BeNull();
        rig.Signal.SelectedSignalKey.Should().BeNull();
        vm.SelectedTransaction.Should().BeNull();
        nullBroadcasts.Should().Be(1, "清空只广播一次；后续 VM 清除不得再发（幂等守卫）");
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Unresolved_Source_Writes_Stale_To_Uds_Vm()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        using var rig = new Rig(vm);
        var tx = vm.Report!.Transactions[0];
        rig.Context.MarkUnresolved(vm.Report.SourceId);

        rig.Context.PublishUdsEvidence(EvidenceFor(vm, tx));

        vm.EvidenceStaleText.Should().NotBeEmpty();
        vm.SelectedTransaction.Should().BeNull("源失效不定位，但证据保留");
        rig.Trace.EvidenceStaleText.Should().BeEmpty("失效提示属于离线页，不得污染 Trace");
        rig.Signal.EvidenceStaleText.Should().BeEmpty();
        rig.Context.SelectedEvidence.Should().NotBeNull("证据本身仍保留");
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Clears_Uds_Selection_On_EvidenceClear()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        using var rig = new Rig(vm);
        var tx = vm.Report!.Transactions[0];
        rig.Context.PublishUdsEvidence(EvidenceFor(vm, tx));
        vm.SelectedTransaction.Should().BeSameAs(tx);

        rig.Context.ClearSelectedEvidence();

        vm.SelectedTransaction.Should().BeNull("context 已无证据，离线页不能还高亮一行");
        vm.LocateFailureText.Should().BeEmpty();
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Does_Not_Republish()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        using var rig = new Rig(vm);
        rig.Trace.SelectedEntry = NewTraceEntry(0x100);
        rig.Signal.Latest.Add(new SignalEntry { Message = "M1", Signal = "S1", Channel = new ChannelId(0x51) });
        rig.Signal.FilteredSignals.Add(rig.Signal.Latest[0]);
        rig.Signal.SelectedSignalKey = TestSignalKeys.Key("M1", "S1");
        var tx = vm.Report!.Transactions[0];
        var evidence = EvidenceFor(vm, tx);
        var broadcasts = 0;
        rig.Context.SelectedEvidenceChanged += _ => broadcasts++;

        rig.Context.PublishUdsEvidence(evidence);

        broadcasts.Should().Be(1, "定位器写选中必须被抑制，不能回环发布");
        rig.Context.SelectedEvidence.Should().BeSameAs(evidence, "context 只持有一份证据");
        rig.Trace.SelectedEntry.Should().NotBeNull("离线定位不得清 Trace 的本地选中");
        rig.Signal.SelectedSignalKey.Should().NotBeNull("离线定位不得清 Signal 的本地选中");
    }

    [Fact]
    public async Task TryLocateUdsOffline_Without_Report_Fails_With_Text()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        using var rig = new Rig(vm);
        var evidence = EvidenceFor(vm, vm.Report!.Transactions[0]);
        vm.Report = null;

        rig.Locator.TryLocateUdsOffline(evidence, out var failure).Should().BeFalse();
        failure.Should().Be("UDS 离线报告尚未加载，无法定位");
    }
}
