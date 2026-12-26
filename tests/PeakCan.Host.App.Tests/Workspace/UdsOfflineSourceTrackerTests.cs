using System.IO;
using FluentAssertions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Resources;
using PeakCan.Host.Core.Uds.Database;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 4e-4 §3.1：UDS 离线报告的源生命周期。
/// <para>
/// 关键判据：<c>AnalyzeAsync</c> 每次先 <c>Report=null</c>，成功后才提交新报告。
/// 所以 tracker 只认「非 null 提交」，不把分析起点/失败/取消当成卸载——
/// 否则同名重载会先假失效、失败时永久失效。
/// </para>
/// </summary>
public class UdsOfflineSourceTrackerTests
{
    private static readonly ReplayFrame[] Frames =
    [
        new(0, 0x7E0, 0x02, [0x10, 0x01], FrameFlags.None, IsExtended: false, Channel: 1, IsTransmit: null),
        new(0, 0x7E8, 0x06, [0x50, 0x01, 0x00, 0x32, 0x01, 0xF4], FrameFlags.None,
            IsExtended: false, Channel: 1, IsTransmit: null),
    ];

    private static UdsLogAnalysisViewModel NewVm(IUdsOfflineTraceLoader loader)
        => new(
            loader,
            new UdsOfflineAnalyzer(),
            AppShellViewModelTests.NewAiConversationVm(),
            Substitute.For<IFileDialogService>(),
            Substitute.For<IUdsExportPrompt>(),
            new DidDatabase(userJsonPath: null),
            new RoutineDatabase(userJsonPath: null),
            new OdxImportViewModel(Substitute.For<IOdxImportService>()))
        {
            ChannelText = "1",
        };

    private static async Task<(
        WorkspaceContext Context,
        UdsLogAnalysisViewModel Vm,
        UdsOfflineSourceTracker Tracker)> BuildAsync()
    {
        var context = new WorkspaceContext();
        var vm = NewVm(new MapLoader());
        var tracker = new UdsOfflineSourceTracker(context, vm);
        await AnalyzeAsync(vm, "A.asc");
        return (context, vm, tracker);
    }

    private static async Task AnalyzeAsync(UdsLogAnalysisViewModel vm, string file)
    {
        vm.FilePath = file;
        await vm.AnalyzeAsync();
    }

    [Fact]
    public async Task Published_Source_Uses_WorkspaceResourceId_MatchedByPath_And_UnregisterInvalidatesIt()
    {
        var dataSources = new DataSourceRegistry();
        var resources = new ProjectResources(dataSources);
        using (var tx = resources.BeginTransaction())
        {
            tx.Stage(ResourceKind.Log, "r1", Path.GetFullPath("A.asc"),
                UdsOfflineFixtures.FingerprintA, persistedKind: "asc");
            tx.Commit();
        }
        var context = new WorkspaceContext();
        var vm = NewVm(new MapLoader());
        var tracker = new UdsOfflineSourceTracker(context, vm, dataSources, resources);
        await AnalyzeAsync(vm, "A.asc");

        var active = dataSources.Active.Should()
            .ContainSingle(r => r.Key.SourceId == UdsOfflineFixtures.FingerprintA).Subject;
        active.ResourceId.Should().Be("r1",
            "UDS 离线来源必须关联工作区资源 id，而不是指纹派生的临时 id");

        resources.Unregister("r1");
        dataSources.IsCurrent(active.Key).Should().BeFalse(
            "工作区资源卸载后，关联的 UDS 离线来源必须失效");
        tracker.Dispose();
    }

    [Fact]
    public async Task Replacing_The_Report_Marks_The_Old_Source_Unresolved()
    {
        var (context, vm, tracker) = await BuildAsync();

        await AnalyzeAsync(vm, "B.asc");

        context.Unresolved.Should().Contain(UdsOfflineFixtures.FingerprintA);
        context.Unresolved.Should().NotContain(UdsOfflineFixtures.FingerprintB, "新报告已提交，源应可用");
        tracker.Dispose();
    }

    [Fact]
    public async Task Reloading_The_Same_File_Does_Not_Mark_It_Unresolved()
    {
        var (context, vm, tracker) = await BuildAsync();
        var events = new List<string>();
        context.UnresolvedChanged += events.Add;

        // 同名重载的真实时序是 A → null → A；null 不得被当成卸载。
        await AnalyzeAsync(vm, "A.asc");

        events.Should().BeEmpty("同一文件重新分析不应制造假失效");
        context.Unresolved.Should().NotContain(UdsOfflineFixtures.FingerprintA);
        tracker.Dispose();
    }

    [Fact]
    public async Task A_Failed_Analysis_Does_Not_Mark_The_Previous_Source_Unresolved()
    {
        var (context, vm, tracker) = await BuildAsync();

        // loader 抛 UdsOfflineLoadException；AnalyzeAsync 捕获后 Report 保持 null。
        await AnalyzeAsync(vm, "bad.asc");

        vm.Report.Should().BeNull("前提：失败的分析没有提交报告");
        context.Unresolved.Should().NotContain(UdsOfflineFixtures.FingerprintA,
            "源文件仍可用，只是这份报告没加载；不能报「来源已卸载」");
        tracker.Dispose();
    }

    [Fact]
    public async Task A_Cancelled_Analysis_Does_Not_Mark_The_Previous_Source_Unresolved()
    {
        var (context, vm, tracker) = await BuildAsync();

        // 真实分析器在取消时返回 IsPartial=true 的部分报告（不抛异常），
        // 并且 AnalyzeAsync 会照常提交它——这是 tracker 唯一必须区分的非 null 提交。
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        vm.FilePath = "B.asc";
        await vm.AnalyzeAsync(cts.Token);

        vm.Report.Should().NotBeNull("前提：取消产生部分报告，而不是 null");
        vm.Report!.IsPartial.Should().BeTrue("前提：真实分析器的取消路径");
        context.Unresolved.Should().NotContain(UdsOfflineFixtures.FingerprintA,
            "部分报告只切换当前源，不代表旧源被替换");
        tracker.Dispose();
    }

    [Fact]
    public async Task Closing_The_Source_Marks_It_Unresolved_And_A_New_Report_Clears_It()
    {
        var (context, vm, tracker) = await BuildAsync();

        tracker.OnSourceClosed();

        context.Unresolved.Should().Contain(UdsOfflineFixtures.FingerprintA,
            "最后一个 UDS 视图移除 = 真正的关闭");

        // 重开分析同名文件：新报告提交后应清除关闭遗留的标记。
        await AnalyzeAsync(vm, "A.asc");
        context.Unresolved.Should().NotContain(UdsOfflineFixtures.FingerprintA);
        tracker.Dispose();
    }

    [Fact]
    public void Partial_Report_Then_Full_Report_Invalidates_All_Previous_Registry_Keys()
    {
        var context = new WorkspaceContext();
        var registry = new DataSourceRegistry();
        var vm = NewVm(new MapLoader());
        using var tracker = new UdsOfflineSourceTracker(context, vm, registry);

        tracker.Commit("A");
        var keyA = registry.Active.Should()
            .ContainSingle(r => r.Key.SourceId == "A").Subject.Key;
        tracker.Commit("B", invalidatePrevious: false);
        registry.Active.Should().HaveCount(2, "部分报告切换当前源但不失效旧源");

        tracker.Commit("C");

        registry.Active.Should().ContainSingle(r => r.Key.SourceId == "C");
        registry.IsCurrent(keyA).Should().BeFalse("旧完整报告的 key 不能永久残留");
        registry.IsCurrent(new DataSourceKey("B", 1)).Should().BeFalse();

        tracker.OnSourceClosed();
        registry.Active.Should().BeEmpty("关闭时所有已发布 key 都要失效");
    }

    [Fact]
    public void Initial_Report_PublishesRegisteredSourceVersion()
    {
        var context = new WorkspaceContext();
        var registry = new DataSourceRegistry();
        var vm = NewVm(new MapLoader());
        vm.Report = UdsOfflineFixtures.Report() with
        {
            SourceId = UdsOfflineFixtures.FingerprintA,
        };
        using var tracker = new UdsOfflineSourceTracker(context, vm, registry);

        var active = registry.Active.Should()
            .ContainSingle(r => r.Key.SourceId == UdsOfflineFixtures.FingerprintA).Subject;
        active.Kind.Should().Be(DataSourceKind.OfflineReadOnly);
    }

    [Fact]
    public void An_Initial_Report_Is_Not_Marked_Unresolved()
    {
        var context = new WorkspaceContext();
        var vm = NewVm(new MapLoader());
        vm.Report = UdsOfflineFixtures.Report() with { SourceId = UdsOfflineFixtures.FingerprintA };

        using var tracker = new UdsOfflineSourceTracker(context, vm);

        context.Unresolved.Should().BeEmpty("初始已有报告只记录，不标失效");
    }

    [Fact]
    public async Task The_Tracker_Stops_Observing_After_Dispose()
    {
        var (context, vm, tracker) = await BuildAsync();

        tracker.Dispose();
        await AnalyzeAsync(vm, "B.asc");

        context.Unresolved.Should().NotContain(UdsOfflineFixtures.FingerprintA,
            "Dispose 必须退订；旧 context 不得再被写入");
    }

    // ========================================================================
    // 报告身份：内容指纹 + 规范化绝对路径
    // ========================================================================

    [Fact]
    public async Task Analyze_Report_SourceId_Is_Fingerprint_Not_FileName()
    {
        var vm = NewVm(new MapLoader());
        await AnalyzeAsync(vm, "A.asc");

        vm.Report!.SourceId.Should().Be(UdsOfflineFixtures.FingerprintA,
            "SourceId 必须是内容指纹；文件名换目录就会错位");
        vm.Report.SourceId.Should().NotBe(Path.GetFileName("A.asc"));
    }

    [Fact]
    public async Task Analyze_Uses_Normalized_Absolute_SourcePath()
    {
        var vm = NewVm(new MapLoader());
        await AnalyzeAsync(vm, "A.asc");

        vm.Report!.SourcePath.Should().Be(Path.GetFullPath("A.asc"));
        Path.IsPathFullyQualified(vm.Report.SourcePath).Should().BeTrue();
    }

    [Fact]
    public async Task UdsOfflineSourceTracker_Same_Content_Different_Path_Stays_Resolved()
    {
        var context = new WorkspaceContext();
        var vm = NewVm(new MapLoader());
        var tracker = new UdsOfflineSourceTracker(context, vm);

        await AnalyzeAsync(vm, "first.asc");
        await AnalyzeAsync(vm, "second.asc");

        context.Unresolved.Should().BeEmpty("同一内容换路径仍是同一源，不得判失效");
        tracker.Dispose();
    }

    [Fact]
    public async Task UdsOfflineSourceTracker_Changed_Content_Marks_Old_Source_Unresolved()
    {
        var context = new WorkspaceContext();
        var vm = NewVm(new ChangedContentLoader());
        var tracker = new UdsOfflineSourceTracker(context, vm);

        await AnalyzeAsync(vm, "same.asc");   // FingerprintA
        await AnalyzeAsync(vm, "same.asc");   // FingerprintB

        context.Unresolved.Should().Contain(UdsOfflineFixtures.FingerprintA);
        context.Unresolved.Should().NotContain(UdsOfflineFixtures.FingerprintB);
        tracker.Dispose();
    }

    private sealed class MapLoader : IUdsOfflineTraceLoader
    {
        public Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
        {
            if (Path.GetFileName(path).Contains("bad", StringComparison.Ordinal))
                throw new UdsOfflineLoadException("fixture: unreadable");
            // 只按文件名判断 A/B：AnalyzeAsync 传下来的是绝对路径，
            // 目录名里的 b（如 bin）不能让夹具的映射结果漂移。
            var fingerprint = Path.GetFileName(path).Contains('b', StringComparison.OrdinalIgnoreCase)
                ? UdsOfflineFixtures.FingerprintB
                : UdsOfflineFixtures.FingerprintA;
            return Task.FromResult(new UdsOfflineTraceLoadResult(Frames, "ASC", fingerprint));
        }
    }

    private sealed class ChangedContentLoader : IUdsOfflineTraceLoader
    {
        private int _calls;

        public Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
            => Task.FromResult(new UdsOfflineTraceLoadResult(
                Frames, "ASC",
                _calls++ == 0 ? UdsOfflineFixtures.FingerprintA : UdsOfflineFixtures.FingerprintB));
    }
}
