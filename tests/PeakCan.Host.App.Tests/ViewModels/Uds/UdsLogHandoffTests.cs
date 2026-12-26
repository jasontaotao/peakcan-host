using FluentAssertions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.Odx;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

/// <summary>
/// 4e-3 子 spec §4.3：UDS 离线分析页的「在 AI 中解读」。
/// <para>
/// 旧的窗口适配层（<c>ITraceViewerChatHandoffService</c> + payload）已删除：
/// 直投单例对话 VM，**不打开 TraceViewer 窗口**。
/// </para>
/// </summary>
public sealed class UdsLogHandoffTests
{
    private sealed class FakePresenter : IViewPresenter
    {
        public List<string> Presented { get; } = new();
        public bool Result { get; set; } = true;

        public bool TryPresent(string viewTypeId)
        {
            Presented.Add(viewTypeId);
            return Result;
        }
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

    private sealed class NoopOdxService : IOdxImportService
    {
        public Task<OdxImportResult> ImportAsync(string path, CancellationToken ct = default)
            => Task.FromResult(OdxImportResult.Ok(0, 0, 0, Array.Empty<string>()));
    }

    private static ReplayFrame Frame(uint id, params byte[] data)
        => new(0, id, (byte)data.Length, data, FrameFlags.None, IsExtended: false,
            Channel: 1, IsTransmit: null);

    private static ReplayFrame[] PositiveTransaction() => new[]
    {
        Frame(0x7E0, 0x02, 0x10, 0x01),
        Frame(0x7E8, 0x06, 0x50, 0x01, 0x00, 0x32, 0x01, 0xF4),
    };

    private static ReplayFrame[] OpenRequestOnly() => new[]
    {
        Frame(0x7E0, 0x02, 0x10, 0x01),
    };

    private static (UdsLogAnalysisViewModel Vm, PeakCan.Host.App.ViewModels.AiConversationViewModel Ai,
        FakePresenter Presenter) NewVm(ReplayFrame[] frames)
    {
        var ai = AppShellViewModelTests.NewAiConversationVm();
        var presenter = new FakePresenter();
        var vm = new UdsLogAnalysisViewModel(
            new StubLoader(frames), new UdsOfflineAnalyzer(), ai,
            new NoopDialogs(), new NoopExport(),
            new DidDatabase(userJsonPath: null), new RoutineDatabase(userJsonPath: null),
            new OdxImportViewModel(new NoopOdxService()))
        {
            Presenter = presenter,
            ChannelText = "1",
        };
        return (vm, ai, presenter);
    }

    [Fact]
    public async Task Interpret_Selected_Directly_Feeds_The_Conversation_And_Presents_Ai()
    {
        var (vm, ai, presenter) = NewVm(PositiveTransaction());
        vm.FilePath = "fake.asc";
        await vm.AnalyzeAsync();
        vm.SelectedTransaction = vm.Report!.Transactions[0];

        vm.InterpretSelectedCommand.Execute(null);

        presenter.Presented.Should().Contain("ai",
            "ai 视图默认 Hidden，只预填用户看不到");
        ai.HasPendingHandoff.Should().BeTrue("证据必须暂存，发送时才挂到 user 消息上");
        ai.ChatMessages.Should().BeEmpty("只预填，不自动发送");

        var evidence = ai.PendingHandoffForTest!;
        evidence.Origin.Should().Be(HandoffOrigin.Uds);
        evidence.SourceId.Should().Be(vm.Report.SourceId,
            "离线报告的 SourceId 是内容指纹，不能伪装成实时会话 ID");
        evidence.ResourceFingerprint.Should().Be(vm.Report.SourceId,
            "SourceId 本身已是内容指纹，ResourceFingerprint 必须同源，不能再留空");
        var selected = evidence.Selected.Should().BeOfType<UdsSelected>().Subject;
        selected.TransactionIndex.Should().Be(vm.Report.Transactions[0].Index);
        selected.RequestSid.Should().Be(0x10);
        selected.State.Should().Be(vm.Report.Transactions[0].FinalKindDisplay);
        evidence.Resources.Should().BeEmpty("报告快照没有 ODX 路径/指纹，不能伪造");
    }

    [Fact]
    public async Task The_Anchor_Points_At_The_Final_Response_Frame()
    {
        var (vm, ai, _) = NewVm(PositiveTransaction());
        vm.FilePath = "fake.asc";
        await vm.AnalyzeAsync();
        vm.SelectedTransaction = vm.Report!.Transactions[0];

        vm.InterpretSelectedCommand.Execute(null);

        var anchor = ai.PendingHandoffForTest!.Anchor;
        anchor.Should().NotBeNull("正响应结束的事务有结论帧可指");
        anchor!.FrameIdRaw.Should().Be(0x7E8u);
        anchor.FrameIsExtended.Should().BeFalse();
        anchor.ChannelHandle.Should().Be(1);
        anchor.ViewInstanceId.Should().Be("uds.logAnalysis");
        anchor.Origin.Should().Be(EvidenceOrigin.UdsOffline);
        anchor.TransactionIndex.Should().Be(vm.Report!.Transactions[0].Index);
    }

    [Fact]
    public async Task Handoff_Carries_SourceRevision_FromProvider()
    {
        var (vm, ai, _) = NewVm(PositiveTransaction());
        vm.FilePath = "fake.asc";
        await vm.AnalyzeAsync();
        var reportId = vm.Report!.SourceId;
        vm.SourceRevisionProvider = id => id == reportId ? 5 : 0;
        vm.SelectedTransaction = vm.Report.Transactions[0];

        vm.InterpretSelectedCommand.Execute(null);

        var evidence = ai.PendingHandoffForTest!;
        evidence.Anchor!.SourceRevision.Should().Be(5);
    }

    [Fact]
    public async Task A_Transaction_Without_A_Response_Has_No_Anchor()
    {
        var (vm, ai, _) = NewVm(OpenRequestOnly());
        vm.FilePath = "fake.asc";
        await vm.AnalyzeAsync();
        vm.SelectedTransaction = vm.Report!.Transactions[0];

        vm.InterpretSelectedCommand.Execute(null);

        ai.PendingHandoffForTest.Should().NotBeNull("仍要能解读一条没有响应的请求");
        ai.PendingHandoffForTest!.Anchor.Should().BeNull(
            "没有结论帧就没有可定位的坐标；指向请求帧会让用户以为定位到了最终结果");
    }

    [Fact]
    public async Task Without_A_Selected_Transaction_The_Whole_Report_Is_Prefilled_Without_A_Snapshot()
    {
        // 既有行为：没有选中事务时解读整份报告。这条路径没有选中对象，
        // 不构造快照——与 NM 总结同款处理。
        var (vm, ai, presenter) = NewVm(PositiveTransaction());
        vm.FilePath = "fake.asc";
        await vm.AnalyzeAsync();
        vm.SelectedTransaction = null;

        vm.InterpretSelectedCommand.Execute(null);

        presenter.Presented.Should().Contain("ai");
        ai.ChatInput.Should().Contain("report_id:");
        ai.ChatInput.Should().Contain(vm.Report!.ReportId.ToString());
        ai.HasPendingHandoff.Should().BeFalse("整份报告没有选中对象，不构造假证据");
    }
}
