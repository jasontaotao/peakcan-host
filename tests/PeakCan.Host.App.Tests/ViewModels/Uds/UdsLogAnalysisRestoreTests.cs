using System.IO;
using FluentAssertions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Uds.Database;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

/// <summary>
/// 9e：恢复入口只负责「写输入 → 按需分析一次」，不阻塞调用方、不重复分析、
/// 不把异常抛回布局应用。
/// </summary>
public sealed class UdsLogAnalysisRestoreTests
{
    private static readonly ReplayFrame[] Frames =
    [
        new(0, 0x7E0, 0x02, [0x10, 0x01], FrameFlags.None, IsExtended: false, Channel: 1, IsTransmit: null),
        new(0, 0x7E8, 0x06, [0x50, 0x01, 0x00, 0x32, 0x01, 0xF4], FrameFlags.None,
            IsExtended: false, Channel: 1, IsTransmit: null),
    ];

    private static readonly UdsOfflineAddress Address = new(1, 0x7E0, 0x7E8, false);

    /// <summary>恢复分析要求文件存在；测试用真实临时文件，不用假路径。</summary>
    private static string ExistingFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"uds-restore-{Guid.NewGuid():N}.asc");
        File.WriteAllText(path, "header");
        return path;
    }

    private static UdsLogAnalysisViewModel NewVm(IUdsOfflineTraceLoader loader)
        => new(
            loader,
            new UdsOfflineAnalyzer(),
            AppShellViewModelTests.NewAiConversationVm(),
            Substitute.For<IFileDialogService>(),
            Substitute.For<IUdsExportPrompt>(),
            new DidDatabase(userJsonPath: null),
            new RoutineDatabase(userJsonPath: null),
            new OdxImportViewModel(Substitute.For<IOdxImportService>()));

    private sealed class CountingLoader(string fingerprint, Exception? failure = null)
        : IUdsOfflineTraceLoader
    {
        public int Calls { get; private set; }

        public Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
        {
            Calls++;
            return failure is null
                ? Task.FromResult(new UdsOfflineTraceLoadResult(Frames, "ASC", fingerprint))
                : Task.FromException<UdsOfflineTraceLoadResult>(failure);
        }
    }

    /// <summary>门控加载器：分析停在 loader 等待处，IsBusy 不会在断言前翻转。</summary>
    private sealed class GatedLoader : IUdsOfflineTraceLoader
    {
        public TaskCompletionSource<UdsOfflineTraceLoadResult> Gate { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
            => Gate.Task;
    }

    [Fact]
    public async Task RestoreFromWorkspace_Writes_File_And_Address_And_Analyzes_Once()
    {
        var loader = new GatedLoader();
        var vm = NewVm(loader);
        var file = ExistingFile();

        var task = vm.RestoreFromWorkspace(file, Address, UdsOfflineFixtures.FingerprintA);
        task.Should().NotBeNull();
        vm.IsBusy.Should().BeTrue("方法同步返回，分析在后台进行——不得阻塞调用方");

        loader.Gate.SetResult(
            new UdsOfflineTraceLoadResult(Frames, "ASC", UdsOfflineFixtures.FingerprintA));
        await task!;

        vm.FilePath.Should().Be(file);
        vm.ChannelText.Should().Be("1");
        vm.RequestIdText.Should().Be("7E0");
        vm.ResponseIdText.Should().Be("7E8");
        vm.FunctionalIdText.Should().BeEmpty();
        vm.IsExtended.Should().BeFalse();
        vm.Report.Should().NotBeNull();
        vm.Report!.SourceId.Should().Be(UdsOfflineFixtures.FingerprintA);
    }

    [Fact]
    public void RestoreFromWorkspace_Does_Not_Reanalyze_When_Report_SourceId_Matches()
    {
        var loader = new CountingLoader(UdsOfflineFixtures.FingerprintA);
        var vm = NewVm(loader);
        var file = ExistingFile();
        vm.Report = UdsOfflineFixtures.Report() with
        {
            SourceId = UdsOfflineFixtures.FingerprintA,
            SourcePath = file,
        };

        var task = vm.RestoreFromWorkspace(file, Address, UdsOfflineFixtures.FingerprintA);

        task.Should().BeNull("同一份文件已经分析过，恢复不得重跑");
        loader.Calls.Should().Be(0);
        vm.Report.Should().NotBeNull("已有报告必须原样保留");
    }

    [Fact]
    public void RestoreFromWorkspace_While_Busy_Returns_Null_And_Does_Not_Start_Second_Analysis()
    {
        var loader = new CountingLoader(UdsOfflineFixtures.FingerprintA);
        var vm = NewVm(loader);
        vm.FilePath = "keep.asc";
        vm.Status = "分析中…";
        vm.IsBusy = true;

        var task = vm.RestoreFromWorkspace(ExistingFile(), Address, UdsOfflineFixtures.FingerprintA);

        task.Should().BeNull("分析进行中不得排队/取消/并发再跑一次");
        vm.FilePath.Should().Be("keep.asc", "分析进行中不得改写输入");
        vm.Status.Should().Be("分析中…");
        loader.Calls.Should().Be(0);
    }

    [Fact]
    public void RestoreFromWorkspace_Missing_File_Does_Not_Analyze()
    {
        var loader = new CountingLoader(UdsOfflineFixtures.FingerprintA);
        var vm = NewVm(loader);
        var missing = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.asc");

        var task = vm.RestoreFromWorkspace(missing, Address, UdsOfflineFixtures.FingerprintA);

        task.Should().BeNull();
        loader.Calls.Should().Be(0, "文件缺失时不得发起分析");
        vm.Status.Should().StartWith("文件缺失：");
    }

    [Fact]
    public async Task RestoreFromWorkspace_Load_Failure_Is_Written_To_Status()
    {
        var loader = new CountingLoader(
            UdsOfflineFixtures.FingerprintA, new UdsOfflineLoadException("fixture: unreadable"));
        var vm = NewVm(loader);

        var task = vm.RestoreFromWorkspace(ExistingFile(), Address, UdsOfflineFixtures.FingerprintA);
        await task!;

        vm.Status.Should().StartWith("读取失败：");
        vm.Report.Should().BeNull();
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task RestoreFromWorkspace_Unexpected_Exception_Is_Written_To_Status()
    {
        var loader = new CountingLoader(
            UdsOfflineFixtures.FingerprintA, new InvalidOperationException("boom"));
        var vm = NewVm(loader);

        var task = vm.RestoreFromWorkspace(ExistingFile(), Address, UdsOfflineFixtures.FingerprintA);
        var act = async () => await task!;

        await act.Should().NotThrowAsync("恢复失败不得把异常抛回布局应用");
        vm.Status.Should().StartWith("恢复分析失败：");
        vm.Status.Should().Contain("boom");
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task RestoreFromWorkspace_Called_Twice_With_Same_Fingerprint_Analyzes_Once()
    {
        var loader = new CountingLoader(UdsOfflineFixtures.FingerprintA);
        var vm = NewVm(loader);
        var file = ExistingFile();

        await vm.RestoreFromWorkspace(file, Address, UdsOfflineFixtures.FingerprintA)!;
        var second = vm.RestoreFromWorkspace(file, Address, UdsOfflineFixtures.FingerprintA);

        second.Should().BeNull();
        loader.Calls.Should().Be(1, "第二次 Apply 时报告指纹已匹配，必须幂等");
    }

    [Fact]
    public void Capture_Uses_Fingerprint_As_SourceId_Not_FileName()
    {
        var vm = NewVm(new CountingLoader(UdsOfflineFixtures.FingerprintA));
        vm.Report = UdsOfflineFixtures.Report() with
        {
            SourceId = UdsOfflineFixtures.FingerprintA,
            SourcePath = "C:\\logs\\a.asc",
        };

        var source = vm.CreateLiveSource();

        source.Should().NotBeNull();
        source!.Domain.Should().Be(WorkspaceSourceDomain.UdsOffline);
        source.ViewInstance.Should().Be("uds.logAnalysis");
        source.RuntimeSourceId.Should().Be(
            UdsOfflineFixtures.FingerprintA, "身份必须是指纹，不是文件名");
        source.Fingerprint.Should().Be(UdsOfflineFixtures.FingerprintA);
        source.Path.Should().Be("C:\\logs\\a.asc");
        source.DisplayName.Should().Be("a.asc");
    }

    [Fact]
    public void CreateLiveSource_Returns_Null_For_Partial_Report()
    {
        var vm = NewVm(new CountingLoader(UdsOfflineFixtures.FingerprintA));
        vm.Report = UdsOfflineFixtures.PartialReport();

        vm.CreateLiveSource().Should().BeNull(
            "被取消的分析只有部分报告，不得登记为工作区资源");
    }
}
