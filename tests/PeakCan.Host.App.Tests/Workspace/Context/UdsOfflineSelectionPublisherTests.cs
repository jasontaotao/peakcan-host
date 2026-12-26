using FluentAssertions;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.HIL.Core.Uds.Odx;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Uds.Database;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

public sealed class UdsOfflineSelectionPublisherTests
{
    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class StubLoader(ReplayFrame[] frames, string fingerprint) : IUdsOfflineTraceLoader
    {
        public Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
            => Task.FromResult(new UdsOfflineTraceLoadResult(frames, "ASC", fingerprint));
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

    private static readonly ReplayFrame[] PositiveFrames =
    [
        Frame(0x7E0, 0x02, 0x10, 0x01),
        Frame(0x7E8, 0x06, 0x50, 0x01, 0x00, 0x32, 0x01, 0xF4),
    ];

    private static readonly ReplayFrame[] RequestOnlyFrames =
    [
        Frame(0x7E0, 0x02, 0x10, 0x01),
    ];

    private static UdsLogAnalysisViewModel NewVm(IUdsOfflineTraceLoader loader)
        => new(
            loader, new UdsOfflineAnalyzer(), AppShellViewModelTests.NewAiConversationVm(),
            new NoopDialogs(), new NoopExport(),
            new DidDatabase(userJsonPath: null), new RoutineDatabase(userJsonPath: null),
            new OdxImportViewModel(new NoopOdx()))
        {
            ChannelText = "1",
            FilePath = "log.asc",
        };

    private static async Task<UdsLogAnalysisViewModel> AnalyzedAsync(ReplayFrame[]? frames = null)
    {
        var vm = NewVm(new StubLoader(frames ?? PositiveFrames, UdsOfflineFixtures.FingerprintA));
        await vm.AnalyzeAsync();
        return vm;
    }

    private static (WorkspaceContext Context, UdsOfflineSelectionPublisher Publisher,
        RecordingLogger<UdsOfflineSelectionPublisher> Logger) Rig(
        UdsLogAnalysisViewModel vm, Func<string, long>? sourceRevisionProvider = null)
    {
        var context = new WorkspaceContext();
        var logger = new RecordingLogger<UdsOfflineSelectionPublisher>();
        var publisher = new UdsOfflineSelectionPublisher(
            context, vm, logger, sourceRevisionProvider);
        return (context, publisher, logger);
    }

    [Fact]
    public async Task Publish_SelectedTransaction_StampsProvidedSourceRevision()
    {
        var vm = await AnalyzedAsync();
        var reportId = vm.Report!.SourceId;
        var (context, publisher, _) = Rig(vm, id => id == reportId ? 4 : 0);

        vm.SelectedTransaction = vm.Report.Transactions[0];

        context.SelectedEvidence!.SourceRevision.Should().Be(4);
        publisher.Dispose();
    }

    [Fact]
    public async Task Publish_SelectedTransaction_Uses_Report_SourceId_Coordinates_And_Index()
    {
        var vm = await AnalyzedAsync();
        var (context, publisher, _) = Rig(vm);
        var transaction = vm.Report!.Transactions[0];

        vm.SelectedTransaction = transaction;

        var evidence = context.SelectedEvidence;
        evidence.Should().NotBeNull();
        evidence!.Origin.Should().Be(EvidenceOrigin.UdsOffline);
        evidence.SourceId.Should().Be(vm.Report.SourceId);
        evidence.ViewInstanceId.Should().Be("uds.logAnalysis");
        evidence.TransactionIndex.Should().Be(transaction.Index);
        evidence.FrameIdRaw.Should().Be(0x7E8u, "正响应事务锚定最终响应帧，不是请求帧");
        evidence.FrameIsExtended.Should().BeFalse();
        evidence.ChannelHandle.Should().Be(1);
        publisher.Dispose();
    }

    [Fact]
    public async Task Publish_Unclosed_Transaction_Uses_The_Request_Frame()
    {
        var vm = await AnalyzedAsync(RequestOnlyFrames);
        var (context, publisher, _) = Rig(vm);
        var transaction = vm.Report!.Transactions[0];
        transaction.FinalKind.Should().Be(UdsFinalKind.None, "前提：只有请求，没有结论帧");

        vm.SelectedTransaction = transaction;

        context.SelectedEvidence!.FrameIdRaw.Should().Be(0x7E0u);
        publisher.Dispose();
    }

    [Fact]
    public async Task Publish_Clears_When_Selection_Cleared_Only_If_Owned()
    {
        var vm = await AnalyzedAsync();
        var (context, publisher, _) = Rig(vm);
        vm.SelectedTransaction = vm.Report!.Transactions[0];
        var mine = context.SelectedEvidence;

        var foreign = new EvidenceRef("other", 1, 1UL, "trace");
        context.PublishTraceEvidence(foreign);
        vm.SelectedTransaction = null;

        context.SelectedEvidence.Should().BeSameAs(foreign,
            "自己发布的证据已被别的视图覆盖后，清空不得误伤");
        mine.Should().NotBeNull();
        publisher.Dispose();
    }

    /// <summary>
    /// 分析起点 / 失败 / 取消都会把 Report 置空。此时之前发布的离线证据
    /// 失去所指，发布器必须收走自己那份；否则 context 会一直指着一份
    /// 已经不存在的报告里的坐标。
    /// </summary>
    [Fact]
    public async Task Publish_Report_Null_Clears_Owned_Evidence()
    {
        var vm = await AnalyzedAsync();
        var (context, publisher, _) = Rig(vm);
        vm.SelectedTransaction = vm.Report!.Transactions[0];
        context.SelectedEvidence.Should().NotBeNull("前提：选中已发布为共享证据");

        vm.Report = null;

        context.SelectedEvidence.Should().BeNull("Report 置空后旧证据失去所指");
        publisher.Dispose();
    }

    // 手工构造事务用的固定数组：CA1861 不允许在内联参数里反复分配常量数组。
    private static readonly byte[] RequestPayload = { 0x10 };
    private static readonly int[] RequestEvidenceIndices = { 0 };

    [Fact]
    public void Publish_Does_Not_Fabricate_Without_Report()
    {
        var vm = NewVm(new StubLoader(PositiveFrames, UdsOfflineFixtures.FingerprintA));
        var (context, publisher, _) = Rig(vm);

        vm.SelectedTransaction = new UdsOfflineTransaction(
            new UdsOfflinePdu(UdsDirectionRole.Request, RequestPayload, 0, 0, 0, 0,
                RequestEvidenceIndices, false, true, Array.Empty<string>()),
            Array.Empty<UdsOfflinePdu>(), UdsFinalKind.None, 0, null, false, false, false,
            Array.Empty<string>()) { Index = 1 };

        context.SelectedEvidence.Should().BeNull("没有报告就没有可指向的事务");
        publisher.Dispose();
    }

    [Fact]
    public async Task Publish_Partial_Report_Has_No_Transactions_And_Publishes_Nothing()
    {
        var vm = NewVm(new StubLoader(PositiveFrames, UdsOfflineFixtures.FingerprintA));
        var (context, publisher, _) = Rig(vm);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await vm.AnalyzeAsync(cts.Token);

        vm.Report!.IsPartial.Should().BeTrue("前提：取消产生部分报告");
        vm.Report.Transactions.Should().BeEmpty("部分报告没有事务，不能造一个出来");
        context.SelectedEvidence.Should().BeNull();
        publisher.Dispose();
    }

    [Fact]
    public async Task Publish_Disposed_Does_Not_Publish()
    {
        var vm = await AnalyzedAsync();
        var (context, publisher, _) = Rig(vm);
        publisher.Dispose();

        vm.SelectedTransaction = vm.Report!.Transactions[0];

        context.SelectedEvidence.Should().BeNull();
        publisher.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public void Publish_Invalid_Coordinates_Logs_And_Does_Not_Publish()
    {
        // 报告里没有响应帧（Evidence 只有请求帧）：正响应事务的结论帧不可解析。
        var report = UdsOfflineFixtures.Report() with
        {
            SourceId = UdsOfflineFixtures.FingerprintA,
            Transactions = new[] { UdsOfflineFixtures.Report().Transactions[0] with { Index = 1 } },
        };
        var vm = NewVm(new StubLoader(PositiveFrames, UdsOfflineFixtures.FingerprintA));
        vm.Report = report;
        var (context, publisher, logger) = Rig(vm);

        vm.SelectedTransaction = report.Transactions[0];

        context.SelectedEvidence.Should().BeNull("坐标不合法时不得构造缺坐标的证据");
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
        publisher.Dispose();
    }

    [Fact]
    public async Task Publish_Unpublishable_New_Selection_Clears_Own_Previous_Evidence()
    {
        var vm = await AnalyzedAsync();
        var (context, publisher, _) = Rig(vm);
        vm.SelectedTransaction = vm.Report!.Transactions[0];
        context.SelectedEvidence.Should().NotBeNull();

        // 新选中不属于当前报告 → 不可发布；context 必须清掉旧事务。
        vm.SelectedTransaction = vm.Report.Transactions[0] with { Index = 0 };

        context.SelectedEvidence.Should().BeNull("不能让 context 继续指向旧事务");
        publisher.Dispose();
    }

    [Fact]
    public async Task Publish_Unresolved_Source_Publishes_But_Locator_Shows_Stale()
    {
        var vm = await AnalyzedAsync();
        var (context, publisher, _) = Rig(vm);
        context.MarkUnresolved(vm.Report!.SourceId);

        vm.SelectedTransaction = vm.Report.Transactions[0];

        context.SelectedEvidence.Should().NotBeNull(
            "源失效后用户仍可选中，选中就是当前证据；只是不再跟随定位");
        publisher.Dispose();
    }
}
