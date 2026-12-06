using System.IO;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Uds.Database;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 9e final-review 修复：恢复提交前不分析、决策结果写回视图状态、
/// 恢复分析在途时保存不得丢失 UDS 资源/binding/配置。
/// </summary>
public sealed class UdsOfflineRestoreIntegrationTests
{
    private static readonly ReplayFrame[] Frames =
    [
        new(0, 0x7E0, 0x02, [0x10, 0x01], FrameFlags.None, IsExtended: false, Channel: 1, IsTransmit: null),
        new(0, 0x7E8, 0x06, [0x50, 0x01, 0x00, 0x32, 0x01, 0xF4], FrameFlags.None,
            IsExtended: false, Channel: 1, IsTransmit: null),
    ];

    private static readonly UdsOfflineAddress Address = new(1, 0x7E0, 0x7E8, false);

    private const string BindingKey =
        "binding:UdsOffline:" + WorkspaceStartupDocuments.PersistedSourceId;

    private sealed class CountingLoader(string fingerprint) : IUdsOfflineTraceLoader
    {
        public int Calls { get; private set; }

        public Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new UdsOfflineTraceLoadResult(
                Frames, "ASC", fingerprint));
        }
    }

    /// <summary>门控加载器：恢复分析停在 loader 等待处，用于断言“在途”状态。</summary>
    private sealed class GatedLoader : IUdsOfflineTraceLoader
    {
        public TaskCompletionSource<UdsOfflineTraceLoadResult> Gate { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
            => Gate.Task;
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

    private static UdsLogAnalysisWorkspaceCodec NewCodec(UdsLogAnalysisViewModel vm)
        => new(() => vm, NullLogger<UdsLogAnalysisWorkspaceCodec>.Instance);

    /// <summary>Apply 触发恢复分析时文件必须真实存在。</summary>
    private static string ExistingFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"uds-integration-{Guid.NewGuid():N}.asc");
        File.WriteAllText(path, "header");
        return path;
    }

    private static JsonObject UdsState(string filePath, string fingerprint, bool unresolved = false)
    {
        var config = new JsonObject
        {
            ["filePath"] = filePath,
            ["sourceFingerprint"] = fingerprint,
            ["channel"] = 1L,
            ["requestId"] = 0x7E0L,
            ["responseId"] = 0x7E8L,
            ["isExtended"] = false,
        };
        if (unresolved) config["unresolved"] = true;
        return new JsonObject { ["udsOffline"] = config };
    }

    private static JsonObject ResourceJson(string id, string path, string fingerprint)
        => new()
        {
            ["id"] = id,
            ["kind"] = "asc",
            ["path"] = path,
            ["pathKind"] = "relative",
            ["fingerprint"] = fingerprint,
            ["ownerViews"] = new JsonArray("uds.logAnalysis"),
        };

    private static JsonObject BindingJson(string resourceId, string sourceFingerprint)
        => new()
        {
            ["resourceId"] = resourceId,
            ["viewInstance"] = "uds.logAnalysis",
            ["sourceDomain"] = "UdsOffline",
            ["persistedSourceId"] = WorkspaceStartupDocuments.PersistedSourceId,
            ["sourceFingerprint"] = sourceFingerprint,
            ["displayName"] = "a.asc",
        };

    private static WorkspaceDocument DocumentWithUdsState(
        JsonObject state, JsonArray? resources = null, JsonArray? bindings = null)
        => new(
            1, "uds", null,
            [
                new WorkspaceViewEntry(
                    "uds.logAnalysis", "uds.logAnalysis", WorkspaceLifecycle.Visible, state, null),
            ],
            new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("uds.logAnalysis")), "uds.logAnalysis", [], null),
            null,
            resources ?? new JsonArray(), bindings ?? new JsonArray(),
            null, null, new JsonArray(), new JsonObject(), null, null);

    [Fact]
    public void Apply_Before_Restore_Commit_Does_Nothing()
    {
        var loader = new CountingLoader(UdsOfflineFixtures.FingerprintA);
        var vm = NewVm(loader);
        var file = ExistingFile();
        var context = WorkspaceViewStateContext.Empty with { IsRestoreCommitted = false };

        NewCodec(vm).Apply("uds.logAnalysis", UdsState(file, UdsOfflineFixtures.FingerprintA), context);

        vm.FilePath.Should().BeNull("启动 S2 的物化发生在 Commit 之前，不得写视图状态");
        vm.PendingRestoreAnalysis.Should().BeNull("Commit 之前不得启动恢复分析");
        loader.Calls.Should().Be(0);
    }

    [Fact]
    public void Apply_Unresolved_State_Writes_Config_Without_Analysis()
    {
        var loader = new CountingLoader(UdsOfflineFixtures.FingerprintA);
        var vm = NewVm(loader);
        var file = ExistingFile();

        NewCodec(vm).Apply(
            "uds.logAnalysis",
            UdsState(file, UdsOfflineFixtures.FingerprintA, unresolved: true),
            WorkspaceViewStateContext.Empty);

        vm.FilePath.Should().Be(file);
        vm.ChannelText.Should().Be("1");
        vm.RequestIdText.Should().Be("7E0");
        vm.ResponseIdText.Should().Be("7E8");
        vm.PendingRestoreAnalysis.Should().BeNull(
            "unresolved 标记表示资源未恢复，即使文件在也不得重新分析");
        vm.Status.Should().Contain("未重新分析");
        loader.Calls.Should().Be(0);
    }

    [Fact]
    public void RestoreFromWorkspace_Without_Analysis_Writes_Fields_And_Status()
    {
        var loader = new CountingLoader(UdsOfflineFixtures.FingerprintA);
        var vm = NewVm(loader);
        var file = ExistingFile();

        var task = vm.RestoreFromWorkspace(
            file, Address, UdsOfflineFixtures.FingerprintA, allowAnalysis: false);

        task.Should().BeNull();
        vm.FilePath.Should().Be(file);
        vm.ChannelText.Should().Be("1");
        vm.RequestIdText.Should().Be("7E0");
        vm.ResponseIdText.Should().Be("7E8");
        vm.IsExtended.Should().BeFalse();
        vm.Status.Should().Contain("未重新分析");
        loader.Calls.Should().Be(0);
    }

    [Fact]
    public void RestoreState_Marks_Unresolved_Binding()
    {
        var config = new JsonObject
        {
            ["filePath"] = "C:\\logs\\old.asc",
            ["sourceFingerprint"] = UdsOfflineFixtures.FingerprintA,
            ["channel"] = 1L,
            ["requestId"] = 0x7E0L,
            ["responseId"] = 0x7E8L,
            ["isExtended"] = false,
        };
        var document = DocumentWithUdsState(
            new JsonObject { ["udsOffline"] = config },
            [ResourceJson("r1", "old.asc", UdsOfflineFixtures.FingerprintA)],
            [BindingJson("r1", UdsOfflineFixtures.FingerprintA)]);
        var parsed = WorkspaceResourceDocument.Parse(document);
        var dir = Directory.CreateTempSubdirectory().FullName;
        var workspacePath = Path.Combine(dir, "ws.pcworkspace.json");

        var updated = WorkspaceCoordinator.ApplyUdsOfflineRestoreState(
            document, parsed, workspacePath,
            new Dictionary<string, string>(StringComparer.Ordinal), null);

        var uds = updated.Views.Single().State["udsOffline"]!.AsObject();
        uds["unresolved"]!.GetValue<bool>().Should().BeTrue(
            "运行时映射为空表示资源未恢复，视图必须只恢复配置、不分析");
        uds["filePath"]!.GetValue<string>().Should().Be("C:\\logs\\old.asc",
            "未恢复时保留原文件路径供用户识别");
    }

    [Fact]
    public void RestoreState_Uses_Runtime_Fingerprint_And_Final_Path()
    {
        var config = new JsonObject
        {
            ["filePath"] = "C:\\logs\\old.asc",
            ["sourceFingerprint"] = UdsOfflineFixtures.FingerprintA,
            ["channel"] = 1L,
            ["requestId"] = 0x7E0L,
            ["responseId"] = 0x7E8L,
            ["isExtended"] = false,
            ["unresolved"] = true,
        };
        var document = DocumentWithUdsState(
            new JsonObject { ["udsOffline"] = config },
            [ResourceJson("r1", "logs/new.asc", UdsOfflineFixtures.FingerprintA)],
            [BindingJson("r1", UdsOfflineFixtures.FingerprintA)]);
        var parsed = WorkspaceResourceDocument.Parse(document);
        var dir = Directory.CreateTempSubdirectory().FullName;
        var workspacePath = Path.Combine(dir, "ws.pcworkspace.json");
        var runtime = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [BindingKey] = UdsOfflineFixtures.FingerprintB,
        };

        var updated = WorkspaceCoordinator.ApplyUdsOfflineRestoreState(
            document, parsed, workspacePath, runtime, null);

        var uds = updated.Views.Single().State["udsOffline"]!.AsObject();
        uds["filePath"]!.GetValue<string>().Should().Be(
            Path.GetFullPath(Path.Combine(dir, "logs", "new.asc")),
            "resolved 时必须写回 staging 决策后的最终路径");
        uds["sourceFingerprint"]!.GetValue<string>().Should().Be(
            UdsOfflineFixtures.FingerprintB, "resolved 时必须写回 staging 实际指纹");
        uds.ContainsKey("unresolved").Should().BeFalse(
            "resolved 后必须移除未恢复标记，下次打开才会分析");
    }

    [Fact]
    public async Task Capture_Preserves_Config_While_Restore_Pending()
    {
        var loader = new GatedLoader();
        var vm = NewVm(loader);
        var file = ExistingFile();
        var task = vm.RestoreFromWorkspace(file, Address, UdsOfflineFixtures.FingerprintA);
        task.Should().NotBeNull();
        vm.IsRestorePending.Should().BeTrue("门控 loader 让恢复分析保持在中途");

        var original = new JsonObject
        {
            ["udsOffline"] = new JsonObject
            {
                ["filePath"] = file,
                ["sourceFingerprint"] = UdsOfflineFixtures.FingerprintA,
                ["channel"] = 1L,
                ["requestId"] = 0x7E0L,
                ["responseId"] = 0x7E8L,
                ["isExtended"] = false,
            },
            ["futureField"] = "keep",
        };

        var captured = NewCodec(vm).Capture(
            "uds.logAnalysis", original, WorkspaceViewStateContext.Empty);

        captured["udsOffline"].Should().NotBeNull(
            "恢复分析在途时 Report 为 null，但不是用户删除配置，保存必须保留原引用");
        captured["udsOffline"]!["filePath"]!.GetValue<string>().Should().Be(file);
        captured["futureField"]!.GetValue<string>().Should().Be("keep");

        loader.Gate.SetResult(
            new UdsOfflineTraceLoadResult(Frames, "ASC", UdsOfflineFixtures.FingerprintA));
        await task!;
        vm.IsRestorePending.Should().BeFalse();
    }

    [Fact]
    public void Capture_Preserves_Config_After_Unresolved_Apply()
    {
        var loader = new CountingLoader(UdsOfflineFixtures.FingerprintA);
        var vm = NewVm(loader);
        var file = ExistingFile();
        var codec = NewCodec(vm);

        codec.Apply(
            "uds.logAnalysis",
            UdsState(file, UdsOfflineFixtures.FingerprintA, unresolved: true),
            WorkspaceViewStateContext.Empty);
        vm.IsRestoreUnresolved.Should().BeTrue("unresolved 应用必须留下可见的恢复状态");

        var original = new JsonObject
        {
            ["udsOffline"] = new JsonObject
            {
                ["filePath"] = file,
                ["sourceFingerprint"] = UdsOfflineFixtures.FingerprintA,
            },
        };

        var captured = codec.Capture(
            "uds.logAnalysis", original, WorkspaceViewStateContext.Empty);

        captured["udsOffline"].Should().NotBeNull(
            "资源未恢复时配置是下一次恢复的唯一入口，保存不得删除");
        captured["udsOffline"]!["filePath"]!.GetValue<string>().Should().Be(file);
        loader.Calls.Should().Be(0);
    }

    [Fact]
    public void Capture_Writes_Partial_Report_Config()
    {
        var vm = NewVm(new CountingLoader(UdsOfflineFixtures.FingerprintA));
        var partial = UdsOfflineFixtures.PartialReport();
        vm.Report = partial;

        var captured = NewCodec(vm).Capture(
            "uds.logAnalysis", new JsonObject(), WorkspaceViewStateContext.Empty);

        var config = captured["udsOffline"]!.AsObject();
        config["filePath"]!.GetValue<string>().Should().Be(partial.SourcePath,
            "partial 报告仍带 Address/SourcePath/SourceId，spec §3.2 只排除 Report 为 null");
        config["sourceFingerprint"]!.GetValue<string>().Should().Be(partial.SourceId);
    }

    [Fact]
    public void Capture_Preserves_Config_When_Original_Is_Marked_Unresolved()
    {
        var vm = NewVm(new CountingLoader(UdsOfflineFixtures.FingerprintA));
        vm.Report.Should().BeNull("前提：VM 没有报告");
        var original = new JsonObject
        {
            ["udsOffline"] = new JsonObject
            {
                ["filePath"] = "C:\\logs\\a.asc",
                ["sourceFingerprint"] = UdsOfflineFixtures.FingerprintA,
                ["unresolved"] = true,
            },
        };

        var captured = NewCodec(vm).Capture(
            "uds.logAnalysis", original, WorkspaceViewStateContext.Empty);

        captured["udsOffline"].Should().NotBeNull(
            "unresolved 标记是资源未恢复的结构化出口，保存不得清除");
        captured["udsOffline"]!["unresolved"]!.GetValue<bool>().Should().BeTrue();
    }

    [Fact]
    public void ShouldRetainUdsOfflineOriginal_When_No_Live_Uds_Source()
    {
        var document = DocumentWithUdsState(
            new JsonObject
            {
                ["udsOffline"] = new JsonObject { ["filePath"] = "C:\\logs\\a.asc" },
            });
        var liveViews = new[]
        {
            new WorkspaceLiveView(
                "uds.logAnalysis", "uds.logAnalysis", ViewInstanceState.Visible),
        };

        WorkspaceCoordinator.ShouldRetainUdsOfflineOriginal(
                document, liveViews, new HashSet<string>(), [])
            .Should().BeTrue(
                "没有 live UDS 源但视图仍打开且带配置，已恢复的资源/binding 必须留在 Original");
        WorkspaceCoordinator.ShouldRetainUdsOfflineOriginal(
            document,
            liveViews,
            new HashSet<string>(),
            [
                new WorkspaceLiveSource(
                    WorkspaceSourceDomain.TraceViewer, "traceviewer", "src-1",
                    null, null, 0, "a", null, "C:\\a.asc"),
            ]).Should().BeTrue("TraceViewer 源不影响 UDS 的保留判定");
        WorkspaceCoordinator.ShouldRetainUdsOfflineOriginal(
                null, [], new HashSet<string>(), [])
            .Should().BeFalse();
    }

    [Fact]
    public void ShouldRetainUdsOfflineOriginal_False_When_Live_Uds_Source_Exists()
    {
        var document = DocumentWithUdsState(
            new JsonObject
            {
                ["udsOffline"] = new JsonObject { ["filePath"] = "C:\\logs\\a.asc" },
            });
        var liveViews = new[]
        {
            new WorkspaceLiveView(
                "uds.logAnalysis", "uds.logAnalysis", ViewInstanceState.Visible),
        };
        var live = new WorkspaceLiveSource(
            WorkspaceSourceDomain.UdsOffline, "uds.logAnalysis",
            UdsOfflineFixtures.FingerprintA, null, UdsOfflineFixtures.FingerprintA,
            0, "a.asc", null, "C:\\logs\\a.asc");

        WorkspaceCoordinator.ShouldRetainUdsOfflineOriginal(
                document, liveViews, new HashSet<string>(), [live])
            .Should().BeFalse("live 报告存在时 UDS 归 live 投影所有，不得同时保留 Original");
    }

    [Fact]
    public void ShouldRetainUdsOfflineOriginal_False_When_Visible_View_Is_Closed()
    {
        var document = DocumentWithUdsState(
            new JsonObject
            {
                ["udsOffline"] = new JsonObject { ["filePath"] = "C:\\logs\\a.asc" },
            });

        WorkspaceCoordinator.ShouldRetainUdsOfflineOriginal(
                document, [], new HashSet<string>(), [])
            .Should().BeFalse(
                "_currentDocument 仍列着已关闭的 visible 视图，不能据此把 UDS 引用保留回来");
    }

    [Fact]
    public void ShouldRetainUdsOfflineOriginal_True_When_Visible_View_Is_Pinned()
    {
        var document = DocumentWithUdsState(
            new JsonObject
            {
                ["udsOffline"] = new JsonObject { ["filePath"] = "C:\\logs\\a.asc" },
            });

        WorkspaceCoordinator.ShouldRetainUdsOfflineOriginal(
                document, [], new HashSet<string> { "uds.logAnalysis" }, [])
            .Should().BeTrue(
                "恢复失败被 pin 的 visible 视图仍持有配置，已恢复的资源必须留在 Original");
    }
}
