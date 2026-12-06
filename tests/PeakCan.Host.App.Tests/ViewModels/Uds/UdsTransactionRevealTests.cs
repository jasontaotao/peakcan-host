using FluentAssertions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.Odx;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

/// <summary>
/// 4e-3 子 spec §5.2：AI 证据链接的「回到离线事务」。
/// <para>
/// 可见落点是成功的一部分（fable R3 重要 I3）：presenter 缺失或激活失败时
/// 必须返回 false 且**不选中**——否则 resolver 会把「改了一个用户看不见的
/// 后台状态」报成 <c>Located</c>。
/// </para>
/// </summary>
public sealed class UdsTransactionRevealTests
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

    private sealed class StubLoader(ReplayFrame[] frames, string? fingerprint = null) : IUdsOfflineTraceLoader
    {
        public Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
            => Task.FromResult(new UdsOfflineTraceLoadResult(
                frames, "ASC", fingerprint ?? UdsOfflineFixtures.FingerprintA));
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

    private static readonly ReplayFrame[] Frames =
    {
        Frame(0x7E0, 0x02, 0x10, 0x01),
        Frame(0x7E8, 0x06, 0x50, 0x01, 0x00, 0x32, 0x01, 0xF4),
    };

    private static async Task<UdsLogAnalysisViewModel> AnalyzedVmAsync(FakePresenter? presenter)
    {
        var vm = new UdsLogAnalysisViewModel(
            new StubLoader(Frames), new UdsOfflineAnalyzer(),
            AppShellViewModelTests.NewAiConversationVm(),
            new NoopDialogs(), new NoopExport(),
            new DidDatabase(userJsonPath: null), new RoutineDatabase(userJsonPath: null),
            new OdxImportViewModel(new NoopOdxService()))
        {
            Presenter = presenter,
            ChannelText = "1",
            FilePath = "fake.asc",
        };
        await vm.AnalyzeAsync();
        return vm;
    }

    // 两条正响应事务，用于「旧选中 + 旧筛选」的前置状态。
    private static readonly ReplayFrame[] TwoTransactions =
    {
        Frame(0x7E0, 0x02, 0x10, 0x01),
        Frame(0x7E8, 0x06, 0x50, 0x01, 0x00, 0x32, 0x01, 0xF4),
        Frame(0x7E0, 0x03, 0x22, 0xF1, 0x90),
        Frame(0x7E8, 0x05, 0x62, 0xF1, 0x90, 0x41),
    };

    private static async Task<UdsLogAnalysisViewModel> TwoTransactionVmAsync(FakePresenter presenter)
    {
        var vm = new UdsLogAnalysisViewModel(
            new StubLoader(TwoTransactions, UdsOfflineFixtures.FingerprintA),
            new UdsOfflineAnalyzer(),
            AppShellViewModelTests.NewAiConversationVm(),
            new NoopDialogs(), new NoopExport(),
            new DidDatabase(userJsonPath: null), new RoutineDatabase(userJsonPath: null),
            new OdxImportViewModel(new NoopOdxService()))
        {
            Presenter = presenter,
            ChannelText = "1",
            FilePath = "fake.asc",
        };
        await vm.AnalyzeAsync();
        return vm;
    }

    /// <summary>
    /// 滚动是提交的一部分：视图处理器抛异常时，绝不能留下「后台选中已更新」
    /// 的假状态，筛选也必须回到用户原来的设置。
    /// </summary>
    [Fact]
    public async Task A_Scroll_Handler_Exception_Does_Not_Commit_Selection()
    {
        var presenter = new FakePresenter();
        var vm = await TwoTransactionVmAsync(presenter);
        var first = vm.Report!.Transactions[0];
        var second = vm.Report.Transactions[1];

        // 预置旧状态：非空旧选中、非空且与目标不匹配的筛选。
        // 用「不存在的服务」保证 TryRevealTransaction 一定会尝试清筛选，
        // 从而验证滚动失败后筛选被恢复。
        vm.SelectedTransaction = first;
        vm.FilterText = "不存在的服务";
        var oldFilter = vm.FilterText;

        vm.LocateRequested += _ => throw new InvalidOperationException("grid torn down");
        var ok = vm.TrySelectTransaction(second.Index);

        ok.Should().BeFalse("滚动失败不能报成功");
        vm.SelectedTransaction.Should().BeSameAs(first, "滚动失败不得提交后台选中");
        vm.FilterText.Should().Be(oldFilter, "失败的定位必须恢复原筛选");
        vm.LocateFailureText.Should().Contain("无法滚动到目标事务（视图异常）");
        vm.LocateFailureText.Should().Contain("grid torn down",
            "失败文案必须带出真实异常原因，不能是猜的固定话术");
    }

    [Fact]
    public async Task A_Successful_Selection_Clears_The_Failure_Text()
    {
        var vm = await TwoTransactionVmAsync(new FakePresenter());
        vm.LocateFailureText = "上一条失败";

        var ok = vm.TrySelectTransaction(vm.Report!.Transactions[0].Index);

        ok.Should().BeTrue();
        vm.LocateFailureText.Should().BeEmpty();
    }

    [Fact]
    public async Task A_Failed_Presentation_Does_Not_Select_Or_Touch_The_Filter()
    {
        var vm = await TwoTransactionVmAsync(new FakePresenter { Result = false });
        vm.SelectedTransaction = vm.Report!.Transactions[0];
        vm.FilterText = "正响应";

        var ok = vm.TrySelectTransaction(vm.Report.Transactions[1].Index);

        ok.Should().BeFalse();
        vm.SelectedTransaction.Should().BeSameAs(vm.Report.Transactions[0]);
        vm.FilterText.Should().Be("正响应");
    }

    [Fact]
    public async Task A_Matching_Report_And_Index_Selects_And_Presents_The_View()
    {
        var presenter = new FakePresenter();
        var vm = await AnalyzedVmAsync(presenter);
        var index = vm.Report!.Transactions[0].Index;

        var ok = vm.TrySelectTransaction(index);

        ok.Should().BeTrue();
        presenter.Presented.Should().ContainSingle().Which.Should().Be("uds.logAnalysis",
            "事务回跳必须激活分析页，否则用户在别的标签看不到");
        vm.SelectedTransaction.Should().BeSameAs(vm.Report.Transactions[0]);
    }

    [Fact]
    public async Task A_Missing_Presenter_Returns_False_And_Does_Not_Select()
    {
        var vm = await AnalyzedVmAsync(presenter: null);
        var index = vm.Report!.Transactions[0].Index;

        var ok = vm.TrySelectTransaction(index);

        ok.Should().BeFalse("presenter 缺失时用户看不到回跳，不能报成功");
        vm.SelectedTransaction.Should().BeNull("未知成败时不许改状态——用户会以为定位成功了");
    }

    [Fact]
    public async Task A_Failed_Presentation_Returns_False_And_Does_Not_Select()
    {
        var presenter = new FakePresenter { Result = false };
        var vm = await AnalyzedVmAsync(presenter);
        var index = vm.Report!.Transactions[0].Index;

        var ok = vm.TrySelectTransaction(index);

        ok.Should().BeFalse("激活失败时用户仍停在别处");
        presenter.Presented.Should().Contain("uds.logAnalysis");
        vm.SelectedTransaction.Should().BeNull();
    }

    [Fact]
    public async Task A_Stale_Index_Returns_False_Without_Presenting()
    {
        var presenter = new FakePresenter();
        var vm = await AnalyzedVmAsync(presenter);
        var stale = vm.Report!.Transactions[0].Index + 99;

        var ok = vm.TrySelectTransaction(stale);

        ok.Should().BeFalse("报告已重新分析/序号不存在时明确失败，不跳到近似行");
        presenter.Presented.Should().BeEmpty("目标不存在时没必要激活视图");
    }
}
