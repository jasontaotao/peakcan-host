using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using FluentAssertions;
using NSubstitute;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views.Workspace;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;
using static PeakCan.Host.App.Tests.Workspace.WorkspaceTestData;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 9b Task 9：资源恢复 UX。prompt/dialog 的决策收集全部用替身或 offscreen
/// 构造验证，绝不显示真实窗口或系统文件对话框。
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class WorkspaceResourceChoiceTests : IDisposable
{
    private readonly List<string> _tempDirs = [];

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private string TempDir()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        _tempDirs.Add(dir);
        return dir;
    }
    [Fact]
    public void FakePrompt_Returns_Decisions_And_Cancel_Is_Structured()
    {
        var plan = new WorkspaceRestorePlan(
            [new WorkspaceResourceStatus("r1", WorkspaceResourceState.Missing, null, null, null)],
            [], [], []);
        var prompt = new FakeWorkspaceResourceChoicePrompt(
            new WorkspaceResourceChoiceResult(
                [new WorkspaceResourceDecision("r1", WorkspaceDecisionKind.Relocate, "x.asc")],
                [], false));

        var result = prompt.Ask(plan, null);

        result.Cancelled.Should().BeFalse();
        result.Resources.Single().Kind.Should().Be(WorkspaceDecisionKind.Relocate);
        WorkspaceResourceChoiceResult.Cancel().Cancelled.Should().BeTrue(
            "取消必须是结构化结果，不能靠异常/空集合表达");
    }

    [Fact]
    public void Dialog_Exposes_Plan_And_Collects_Resource_And_Binding_Decisions()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            var plan = Plan(
                [
                    new WorkspaceResourceStatus(
                        "missing", WorkspaceResourceState.Missing, null, null, "not found"),
                    new WorkspaceResourceStatus(
                        "healthy", WorkspaceResourceState.Ok, @"C:\ws\a.dbc", "sha256:x", null),
                ],
                [
                    new WorkspaceBindingStatus(
                        Binding("TraceViewer", "src:11111111-1111-1111-1111-111111111111"),
                        WorkspaceLocatorOutcome.Choice, null, ["run-a", "run-b"]),
                    new WorkspaceBindingStatus(
                        Binding("Replay", "src:22222222-2222-2222-2222-222222222222"),
                        WorkspaceLocatorOutcome.Matched, "run-a", []),
                ],
                [new WorkspaceAffectedView(
                    "traceviewer", ["healthy"], ["binding:TraceViewer:src:11111111-1111-1111-1111-111111111111"])]);

            var dialog = new WorkspaceResourceChoiceDialog(plan);

            dialog.ResourceRows.Should().HaveCount(2);
            dialog.ResourceRows[0].HasDecision.Should().BeTrue();
            dialog.ResourceRows[0].SelectedOption.Should().Be(WorkspaceResourceChoiceDialog.SkipOption);
            dialog.ResourceRows[0].Options.Should().Equal(
                WorkspaceResourceChoiceDialog.SkipOption,
                WorkspaceResourceChoiceDialog.UseAsNewOption,
                WorkspaceResourceChoiceDialog.RelocateOption,
                WorkspaceResourceChoiceDialog.UseNewOption);
            dialog.ResourceRows[1].HasDecision.Should().BeFalse(
                "健康资源不得默认进入 Skip 决策");
            dialog.ResourceRows[1].Options.Should().NotContain(
                WorkspaceResourceChoiceDialog.UseAsNewOption,
                "没有 binding 的资源不允许 UseAsNew（校验会整体失败）");

            dialog.BindingRows.Should().HaveCount(2);
            dialog.BindingRows[0].HasChoice.Should().BeTrue();
            dialog.BindingRows[0].SelectedOption.Should().Be(
                WorkspaceResourceChoiceDialog.NoSelectionOption,
                "Choice 绑定不得自动选中第一个候选源");
            dialog.BindingRows[0].SelectedCandidate.Should().BeNull();
            dialog.ValidateBindingChoices(out var validationMessage).Should().BeFalse(
                "未选择的 Choice 绑定必须阻止“打开”");
            validationMessage.Should().Contain(dialog.BindingRows[0].Title);
            dialog.CollectBindingDecisions().Should().BeEmpty(
                "未显式选择时不得产生任意绑定决策");
            dialog.BindingRows[1].HasChoice.Should().BeFalse(
                "只有 Choice 且有候选的 binding 才让用户选择运行时源");

            dialog.AffectedViewRows.Should().ContainSingle()
                .Which.Title.Should().Be("traceviewer");
            dialog.AffectedViewRows[0].DetailText.Should().Contain("healthy");

            dialog.SelectResourceOption(
                dialog.ResourceRows[0], WorkspaceResourceChoiceDialog.RelocateOption,
                () => "new.asc");
            dialog.BindingRows[0].SelectedOption = "run-b";

            dialog.ValidateBindingChoices(out _).Should().BeTrue();
            dialog.CollectResourceDecisions().Should().ContainSingle().Which.Should().Be(
                new WorkspaceResourceDecision(
                    "missing", WorkspaceDecisionKind.Relocate, "new.asc"));

            // “使用新文件…”与 Relocate 共用文件选择器，但产出 UseNew 决策。
            dialog.SelectResourceOption(
                dialog.ResourceRows[0], WorkspaceResourceChoiceDialog.UseNewOption,
                () => "fresh.asc");
            dialog.CollectResourceDecisions().Should().ContainSingle().Which.Should().Be(
                new WorkspaceResourceDecision(
                    "missing", WorkspaceDecisionKind.UseNew, "fresh.asc"));

            dialog.CollectBindingDecisions().Should().ContainSingle().Which.Should().Be(
                new WorkspaceBindingDecision(
                    "binding:TraceViewer:src:11111111-1111-1111-1111-111111111111",
                    WorkspaceDecisionKind.UseNew, "run-b"));
        });
    }

    [Fact]
    public void Dialog_Cancelled_Or_Throwing_Relocate_Pick_Reverts_To_Skip()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            var dialog = new WorkspaceResourceChoiceDialog(Plan(
                [new WorkspaceResourceStatus(
                    "missing", WorkspaceResourceState.Missing, null, null, "not found")],
                [new WorkspaceBindingStatus(
                    Binding("TraceViewer", "src:11111111-1111-1111-1111-111111111111"),
                    WorkspaceLocatorOutcome.Matched, "run-a", [])]));
            var row = dialog.ResourceRows.Single();

            dialog.SelectResourceOption(
                row, WorkspaceResourceChoiceDialog.RelocateOption, () => null);

            row.SelectedOption.Should().Be(WorkspaceResourceChoiceDialog.SkipOption,
                "取消文件对话框必须退回跳过");
            row.NewPath.Should().BeNull();
            dialog.StatusMessage.Should().Contain("已取消",
                "取消必须在对话框状态行可见，不能静默");
            dialog.CollectResourceDecisions().Should().ContainSingle()
                .Which.Kind.Should().Be(WorkspaceDecisionKind.Skip);

            dialog.SelectResourceOption(
                row, WorkspaceResourceChoiceDialog.RelocateOption,
                () => throw new InvalidOperationException("picker boom"));

            row.SelectedOption.Should().Be(WorkspaceResourceChoiceDialog.SkipOption,
                "文件选择器异常不得冒泡，Relocate 不得停留在无路径状态");
            row.NewPath.Should().BeNull();
            dialog.StatusMessage.Should().Contain("文件选择失败")
                .And.Contain("picker boom", "异常原因必须在状态行可见");

            // UseNew 与 Relocate 共用取消语义：绝不能留下无路径决策。
            dialog.SelectResourceOption(
                row, WorkspaceResourceChoiceDialog.UseNewOption, () => null);

            row.SelectedOption.Should().Be(WorkspaceResourceChoiceDialog.SkipOption,
                "取消选择新文件必须退回跳过");
            row.NewPath.Should().BeNull();
            dialog.StatusMessage.Should().Contain("已取消");
            dialog.CollectResourceDecisions().Should().ContainSingle()
                .Which.Kind.Should().Be(WorkspaceDecisionKind.Skip);
        });
    }

    [Fact]
    public void AppShell_SaveAs_Command_Routes_Through_Async_Save_And_Refreshes_Identity()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            var dir = TempDir();
            var target = Path.Combine(dir, "new.pcworkspace.json");
            var ascPath = Path.Combine(dir, "trace.asc");
            File.WriteAllText(ascPath, "payload");
            var host = new RecordingRecoveryHost(ascPath);
            var dialogs = Substitute.For<IFileDialogService>();
            dialogs.ShowSaveDialog(
                    Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>())
                .Returns(target);
            var vm = AppShellViewModelTests.NewVm(shellDialogs: dialogs);
            var shell = WorkspaceFileOffscreenTests.NewShell(
                out _, vm: vm, recoveryHost: host,
                contentHasher: new Sha256WorkspaceContentHasher());
            try
            {
                WorkspaceFileOffscreenTests.ShowShellForTest(shell);
                // 用最小底座保留视图条目（binding 的 viewInstance 必须存在于
                // document.views，否则保存会按“已关闭视图”修剪掉 binding）。
                shell.WorkspaceCoordinator!.SetCurrentDocumentForTest(
                    DocumentWithState("""{"zoom":1}"""),
                    Path.Combine(dir, "base.pcworkspace.json"));

                vm.SaveWorkspaceAsCommand.Execute(null);
                PumpUntil(() => string.Equals(
                    vm.WorkspacePath, target, StringComparison.Ordinal)
                    && host.CaptureCalls > 0);

                vm.WorkspacePath.Should().Be(target);
                shell.WorkspaceCoordinator!.Session.CurrentPath.Should().Be(target);
                File.Exists(target).Should().BeTrue(
                    "SaveAs 命令必须真正走异步保存管线写盘");
                vm.StatusMessage.Should().Contain("另存为");

                // 回归保护：同步 Save/SaveAs 不会捕获 live 投影；这里必须出现
                // 由 fake recovery host 提供的资源与绑定条目。
                host.CaptureCalls.Should().BeGreaterThan(0,
                    "SaveAs 必须调用异步捕获入口");
                var reloaded = new WorkspaceStore(new WorkspaceFileStore())
                    .Load(target).Document!;
                var resource = reloaded.Resources.Should().ContainSingle().Subject;
                var storedPath = resource["path"]!.GetValue<string>();
                Path.GetFullPath(Path.Combine(dir, storedPath)).Should()
                    .Be(Path.GetFullPath(ascPath), "资源必须指向 live 源");
                var binding = reloaded.SessionBindings.Should().ContainSingle().Subject;
                binding["sourceDomain"]!.GetValue<string>().Should().Be("TraceViewer");
                binding["resourceId"]!.GetValue<string>().Should()
                    .Be(resource["id"]!.GetValue<string>());
                binding["persistedSourceId"]!.GetValue<string>().Should().StartWith("src:");
            }
            finally
            {
                WorkspaceFileOffscreenTests.EnsureShellClosedForTest(shell);
            }
        });
    }

    [Fact]
    public void AppShell_Save_Command_Routes_Through_Async_Save_With_Current_Path()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            var dir = TempDir();
            var path = Path.Combine(dir, "named.pcworkspace.json");
            var ascPath = Path.Combine(dir, "trace.asc");
            File.WriteAllText(ascPath, "payload");
            var host = new RecordingRecoveryHost(ascPath);
            var vm = AppShellViewModelTests.NewVm();
            var shell = WorkspaceFileOffscreenTests.NewShell(
                out _, vm: vm, recoveryHost: host,
                contentHasher: new Sha256WorkspaceContentHasher());
            try
            {
                WorkspaceFileOffscreenTests.ShowShellForTest(shell);
                shell.WorkspaceCoordinator!.SetCurrentDocumentForTest(
                    DocumentWithState("""{"zoom":1}"""), path);
                vm.SetWorkspacePath(path);

                vm.SaveWorkspaceCommand.Execute(null);
                PumpUntil(() => File.Exists(path) && host.CaptureCalls > 0);

                File.Exists(path).Should().BeTrue(
                    "已命名工作区的 Save 命令必须走异步保存管线");
                vm.StatusMessage.Should().Contain("工作区已保存");
                host.CaptureCalls.Should().BeGreaterThan(0,
                    "Save 必须调用异步捕获入口");

                var reloaded = new WorkspaceStore(new WorkspaceFileStore())
                    .Load(path).Document!;
                var resource = reloaded.Resources.Should().ContainSingle().Subject;
                Path.GetFullPath(Path.Combine(
                        dir, resource["path"]!.GetValue<string>())).Should()
                    .Be(Path.GetFullPath(ascPath));
                var binding = reloaded.SessionBindings.Should().ContainSingle().Subject;
                binding["resourceId"]!.GetValue<string>().Should()
                    .Be(resource["id"]!.GetValue<string>());
                binding["persistedSourceId"]!.GetValue<string>().Should().StartWith("src:");
            }
            finally
            {
                WorkspaceFileOffscreenTests.EnsureShellClosedForTest(shell);
            }
        });
    }

    [Fact]
    public void Live_Trace_Source_Change_Marks_Workspace_Dirty()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            var registry = Substitute.For<ITraceSessionRegistry>();
            var shell = WorkspaceFileOffscreenTests.NewShell(
                out _, traceSessionRegistry: registry);
            try
            {
                WorkspaceFileOffscreenTests.ShowShellForTest(shell);
                var coordinator = shell.WorkspaceCoordinator!;
                // 启动骨架自身的布局事件可能已置脏；先把基线归零，单测源事件。
                coordinator.Session.SetUntitled(dirty: false);
                coordinator.Session.IsDirty.Should().BeFalse();

                registry.SourcesChanged += Raise.Event<Action>();

                coordinator.Session.IsDirty.Should().BeTrue(
                    "Trace 源的加载/卸载必须把工作区标脏，关闭时才会提示保存");
            }
            finally
            {
                WorkspaceFileOffscreenTests.EnsureShellClosedForTest(shell);
            }
        });
    }

    [Fact]
    public void Replay_Loaded_File_Change_Marks_Workspace_Dirty()
    {
        WorkspaceFileOffscreenTests.RunSta(() =>
        {
            var vm = AppShellViewModelTests.NewVm();
            var shell = WorkspaceFileOffscreenTests.NewShell(out _, vm: vm);
            try
            {
                WorkspaceFileOffscreenTests.ShowShellForTest(shell);
                var coordinator = shell.WorkspaceCoordinator!;
                coordinator.Session.SetUntitled(dirty: false);
                coordinator.Session.IsDirty.Should().BeFalse();

                AppShellViewModelTests.DomainsOf(vm).Replay.LoadedFilePath = @"C:\traces\live.asc";

                coordinator.Session.IsDirty.Should().BeTrue(
                    "Replay 载入文件同样改变工作区资源投影，必须置脏");
            }
            finally
            {
                WorkspaceFileOffscreenTests.EnsureShellClosedForTest(shell);
            }
        });
    }

    private static WorkspaceRestorePlan Plan(
        IReadOnlyList<WorkspaceResourceStatus> resources,
        IReadOnlyList<WorkspaceBindingStatus> bindings,
        IReadOnlyList<WorkspaceAffectedView>? affected = null)
        => new(resources, bindings, affected ?? [], []);

    private static WorkspaceSessionBinding Binding(string domain, string persistedId)
        => new(
            "missing", "traceviewer", WorkspaceSourceDomain.TraceViewer, domain,
            persistedId, null, null, null, null, null, null, new JsonObject());

    /// <summary>在 dispatcher 上泵消息直到条件成立（fire-and-forget 命令分发）。</summary>
    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            WorkspaceFileOffscreenTests.PumpForTest();
            Thread.Sleep(10);
        }
    }

    private sealed class FakeWorkspaceResourceChoicePrompt(WorkspaceResourceChoiceResult result)
        : IWorkspaceResourceChoicePrompt
    {
        public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, Window? owner)
            => result;
    }

    /// <summary>
    /// 保存投影用替身：只实现 <see cref="IWorkspaceRecoveryHost.CaptureLiveSourcesAsync"/>。
    /// 打开/staging 不属于本测试范围，调用即失败。ViewInstance 用默认壳里真实存在的
    /// “trace”，避免保存时绑定因引用不存在的视图被修剪。
    /// </summary>
    private sealed class RecordingRecoveryHost(string livePath) : IWorkspaceRecoveryHost
    {
        public int CaptureCalls { get; private set; }

        public Task<WorkspaceRecoveryInspection> InspectAsync(
            WorkspaceResourceParseResult parsed, string workspacePath, CancellationToken ct)
            => throw new NotSupportedException("open is not used by save wiring tests");

        public Task<WorkspaceStagedSession> StageAsync(
            WorkspaceRecoveryInspection inspection, WorkspaceRestorePlan plan,
            WorkspaceDecisionSet decisions, CancellationToken ct)
            => throw new NotSupportedException("open is not used by save wiring tests");

        public void Commit(WorkspaceStagedSession staged)
            => throw new NotSupportedException("open is not used by save wiring tests");

        public void Discard(WorkspaceStagedSession staged) { }

        public Task<IReadOnlyList<WorkspaceLiveSource>> CaptureLiveSourcesAsync(
            CancellationToken ct)
        {
            CaptureCalls++;
            return Task.FromResult<IReadOnlyList<WorkspaceLiveSource>>([
                new(WorkspaceSourceDomain.TraceViewer, "trace", "runtime-1", null,
                    "sha256:" + new string('a', 64), 0, "Trace", null, livePath),
            ]);
        }
    }
}
