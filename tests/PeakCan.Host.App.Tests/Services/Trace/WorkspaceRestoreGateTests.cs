using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.MultiFrame;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Tests.Workspace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.IsoTp;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Services;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using Xunit;
using static PeakCan.Host.App.Tests.Workspace.WorkspaceTestData;
using SerilogNullLogger = Serilog.Core.Logger;

namespace PeakCan.Host.App.Tests.Services.Trace;

/// <summary>
/// 9c Task 17：进程级 <see cref="WorkspaceRestoreGate"/> 的排他语义，以及
/// AutoSaver 与工作区 Open/启动恢复之间的 §6.4 时序用例。
/// <para>
/// 所有用例都用真实临时文件与真实保存器；提示由 <see cref="TestPrompt"/>
/// 替身驱动，绝不弹真实对话框。
/// </para>
/// </summary>
public sealed class WorkspaceRestoreGateTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<string> _files = new();

    public WorkspaceRestoreGateTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"restore-gate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            foreach (var file in _files)
                if (File.Exists(file)) File.Delete(file);
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // best effort：临时目录清理失败不影响测试结论。
        }
    }

    private string NewFilePath(string prefix)
    {
        var path = Path.Combine(_tempDir, $"{prefix}-{Guid.NewGuid():N}");
        _files.Add(path);
        return path;
    }

    // ---------- 门闩本身 ----------

    [Fact]
    public async Task Close_Makes_EnterRestore_Suppressed()
    {
        var gate = new WorkspaceRestoreGate();
        gate.Close();

        var act = async () => await gate.EnterRestoreAsync(CancellationToken.None);

        await act.Should().ThrowAsync<WorkspaceRestoreSuppressedException>();
        gate.IsClosed.Should().BeTrue();
    }

    [Fact]
    public async Task WaitForRestoresToFinish_Blocks_Until_Lease_Disposed()
    {
        var gate = new WorkspaceRestoreGate();
        var lease = await gate.EnterRestoreAsync(CancellationToken.None);
        var waiter = gate.WaitForRestoresToFinishAsync(CancellationToken.None);
        await Task.Delay(20);
        waiter.IsCompleted.Should().BeFalse("排他通道仍被 auto-saver 持有");

        lease.Dispose();

        await waiter;
    }

    [Fact]
    public void Suppressed_Outcome_IsNot_NoYesOrApplyFailed()
    {
        RestoreOutcome.Suppressed.Applied.Should().BeFalse();
        RestoreOutcome.Suppressed.PromptShown.Should().BeFalse();
        RestoreOutcome.Suppressed.Answer.Should().NotBe(RestoreAnswer.No);
        RestoreOutcome.Suppressed.Answer.Should().NotBe(RestoreAnswer.Yes);
        RestoreOutcome.Suppressed.Answer.Should().NotBe(RestoreAnswer.ApplyFailed);
    }

    // ---------- Open 失败/取消不复位门闩 ----------

    [Fact]
    public async Task Open_Failure_Leaves_Latch_Closed()
    {
        var gate = new WorkspaceRestoreGate();
        var coordinator = NewCoordinator(
            gate, new FailingLoader(WorkspaceLoadError.IoError),
            out _, out _, out _, out var path);

        var result = await coordinator.OpenAsync(path, owner: null);

        result.Ok.Should().BeFalse();
        gate.IsClosed.Should().BeTrue("Open 失败不得复位门闩");

        // 独立 NormalStartup 对照：同一门闩关闭后，防御性调用也必须被抑制。
        var fixture = NewTraceFixture(gate);
        await SaveSnapshotAsync(fixture);
        var outcome = await fixture.Saver.ApplyAutoSnapshotAsync(
            fixture.Session, CancellationToken.None);
        outcome.Answer.Should().Be(RestoreAnswer.Suppressed);
        fixture.Prompt.Calls.Should().Be(0);
        await fixture.Session.DidNotReceive().OpenSessionAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task Open_Cancel_Leaves_Latch_Closed()
    {
        var gate = new WorkspaceRestoreGate();
        var coordinator = NewCoordinator(
            gate, new CancellingLoader(),
            out _, out _, out _, out var path);

        var result = await coordinator.OpenAsync(path, owner: null);

        result.Ok.Should().BeFalse();
        gate.IsClosed.Should().BeTrue("Open 取消不得复位门闩");

        var fixture = NewTraceFixture(gate);
        await SaveSnapshotAsync(fixture);
        var outcome = await fixture.Saver.ApplyAutoSnapshotAsync(
            fixture.Session, CancellationToken.None);
        outcome.Answer.Should().Be(RestoreAnswer.Suppressed);
        fixture.Prompt.Calls.Should().Be(0);
    }

    // ---------- 用户 Open 在文件对话框返回前关门 ----------

    [Fact]
    public async Task OpenDialog_NotReturned_LatchClosed_NoPromptApply()
    {
        var gate = new WorkspaceRestoreGate();
        var dialogs = new BlockingFileDialogService();
        var vm = NewShellViewModel(dialogs);
        vm.WorkspaceRestoreGate = gate;

        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                vm.OpenWorkspaceCommand.Execute(null);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
            Name = "open-workspace-dialog-test",
        };
        thread.Start();

        await dialogs.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        gate.IsClosed.Should().BeTrue("文件对话框尚未返回时门闩必须已经关闭");

        var fixture = NewTraceFixture(gate);
        await SaveSnapshotAsync(fixture);
        var outcome = await fixture.Saver.ApplyAutoSnapshotAsync(
            fixture.Session, CancellationToken.None);
        outcome.Answer.Should().Be(RestoreAnswer.Suppressed);
        fixture.Prompt.Calls.Should().Be(0, "对话框未返回期间不得提示旧会话");
        fixture.Prefs.SaveCount.Should().Be(0);

        dialogs.Release();
        thread.Join(TimeSpan.FromSeconds(10)).Should().BeTrue();
        failure.Should().BeNull();
    }

    // ---------- Late AutoSaver：已进入恢复后 Open 必须等待并抑制 ----------

    [Fact]
    public async Task Late_Trace_AutoSaver_After_Open_Does_Not_Prompt_Or_Apply()
    {
        var gate = new WorkspaceRestoreGate();
        var coordinator = NewCoordinator(gate, null, out _, out _, out var store, out var docPath);
        store.Save(ValidDocument(), docPath).Ok.Should().BeTrue();
        var fixture = NewTraceFixture(gate);
        await SaveSnapshotAsync(fixture);
        fixture.Prompt.BlockUntilReleased = true;

        var restoreTask = fixture.Saver.ApplyAutoSnapshotAsync(
            fixture.Session, CancellationToken.None);
        await fixture.Prompt.Entered.WaitAsync(TimeSpan.FromSeconds(10));

        var openTask = coordinator.OpenAsync(docPath, owner: null);

        gate.IsClosed.Should().BeTrue("Open 入口必须关门");
        openTask.IsCompleted.Should().BeFalse("Open 必须等待已进入的 AutoSaver 释放排他租约");
        coordinator.State.Should().Be(WorkspaceOperation.Idle);

        fixture.Prompt.Release(MessageBoxResult.Yes);
        var outcome = await restoreTask;

        outcome.Answer.Should().Be(RestoreAnswer.Suppressed);
        outcome.Applied.Should().BeFalse();
        await fixture.Session.DidNotReceive().OpenSessionAsync(Arg.Any<string>());
        (await openTask).Ok.Should().BeTrue();
    }

    [Fact]
    public async Task Late_Replay_AutoSaver_After_Open_Does_Not_Prompt_Or_Apply()
    {
        var gate = new WorkspaceRestoreGate();
        var coordinator = NewCoordinator(gate, null, out _, out _, out var store, out var docPath);
        store.Save(ValidDocument(), docPath).Ok.Should().BeTrue();
        var fixture = NewReplayFixture(gate);
        await SaveSnapshotAsync(fixture);
        fixture.Prompt.BlockUntilReleased = true;

        var restoreTask = fixture.Saver.ApplyAutoSnapshotAsync(
            fixture.Vm, CancellationToken.None);
        await fixture.Prompt.Entered.WaitAsync(TimeSpan.FromSeconds(10));

        var openTask = coordinator.OpenAsync(docPath, owner: null);

        gate.IsClosed.Should().BeTrue("Open 入口必须关门");
        openTask.IsCompleted.Should().BeFalse("Open 必须等待已进入的 AutoSaver 释放排他租约");

        fixture.Prompt.Release(MessageBoxResult.Yes);
        var outcome = await restoreTask;

        outcome.Answer.Should().Be(RestoreAnswer.Suppressed);
        outcome.Applied.Should().BeFalse();
        fixture.Prompt.Calls.Should().Be(1, "提示已发生，但 Open 后不得再有任何恢复动作");
        (await openTask).Ok.Should().BeTrue();
    }

    // ---------- NormalStartup 正对照与 Partial ----------

    [Theory]
    [InlineData(WorkspaceStartupOutcome.None)]
    [InlineData(WorkspaceStartupOutcome.Failed)]
    public async Task NormalStartup_RunStartupRecovery_Runs_Both_Savers(
        WorkspaceStartupOutcome outcome)
    {
        // Ruling P31：None/Failed 没有可用的工作区文档，App 的 seam 必须让两条
        // 旧 AutoSaver 都执行，且不得先跑启动续体。
        var completeCalls = 0;
        var traceCalls = 0;
        var replayCalls = 0;
        await App.RunStartupRecoveryAsync(
            outcome,
            () =>
            {
                completeCalls++;
                return Task.FromResult(new WorkspaceStartupCompletion(
                    outcome, Complete: false, [], null));
            },
            _ =>
            {
                traceCalls++;
                return Task.FromResult(RestoreOutcome.Suppressed);
            },
            _ =>
            {
                replayCalls++;
                return Task.FromResult(RestoreOutcome.Suppressed);
            },
            SerilogNullLogger.None);

        completeCalls.Should().Be(0, "NormalStartup 不得执行启动续体");
        traceCalls.Should().Be(1, "NormalStartup 必须允许 Trace AutoSaver");
        replayCalls.Should().Be(1, "NormalStartup 必须允许 Replay AutoSaver");
    }

    [Theory]
    [InlineData(MessageBoxResult.Yes, MessageBoxResult.Yes)]
    [InlineData(MessageBoxResult.Yes, MessageBoxResult.No)]
    [InlineData(MessageBoxResult.No, MessageBoxResult.Yes)]
    [InlineData(MessageBoxResult.No, MessageBoxResult.No)]
    public async Task Normal_Startup_Still_Allows_Both_Prompts(
        MessageBoxResult traceAnswer, MessageBoxResult replayAnswer)
    {
        // 两个 saver 使用独立 prefs：本用例只验证门闩不抑制提示；
        // 生产共享 prefs 时 Trace 回答 No 会让 Replay 走既有 NeverRestore 语义。
        var gate = new WorkspaceRestoreGate();
        var trace = NewTraceFixture(gate);
        var replay = NewReplayFixture(gate);
        await SaveSnapshotAsync(trace);
        await SaveSnapshotAsync(replay);
        trace.Prompt.Result = traceAnswer;
        replay.Prompt.Result = replayAnswer;

        App.ShouldSkipStartupAutoSavers(WorkspaceStartupOutcome.None).Should().BeFalse();

        var traceOutcome = await trace.Saver.ApplyAutoSnapshotAsync(
            trace.Session, CancellationToken.None);
        var replayOutcome = await replay.Saver.ApplyAutoSnapshotAsync(
            replay.Vm, CancellationToken.None);

        AssertOutcome(traceOutcome, trace.Prompt, trace.Prefs, traceAnswer);
        AssertOutcome(replayOutcome, replay.Prompt, replay.Prefs, replayAnswer);
    }

    [Fact]
    public async Task PartialRestore_Startup_Skips_AutoSavers()
    {
        var gate = new WorkspaceRestoreGate();
        var coordinator = NewCoordinator(gate, null, out var shell, out _, out _, out _);
        // 启动前已有 live 源：BeginStartup 进入 Partial（Applied + Complete=false）。
        shell.Views.Add(new WorkspaceLiveView("existing", "trace", ViewInstanceState.Visible));

        var startup = coordinator.BeginStartup(ValidDocument(), @"C:\ws\ws.pcworkspace.json");

        startup.Outcome.Should().Be(WorkspaceStartupOutcome.Applied);
        startup.Warnings.Should().Contain("StartupLiveSourceConflict");
        gate.IsClosed.Should().BeTrue("Partial 同样保持门闩关闭");
        var completion = await coordinator.CompleteStartupRestoreAsync(owner: null);
        completion.Complete.Should().BeFalse("fixture 必须是真正的部分恢复");
        App.ShouldSkipStartupAutoSavers(completion.Outcome).Should().BeTrue();

        var trace = NewTraceFixture(gate);
        var replay = NewReplayFixture(gate);
        await SaveSnapshotAsync(trace);
        await SaveSnapshotAsync(replay);

        var traceOutcome = await trace.Saver.ApplyAutoSnapshotAsync(
            trace.Session, CancellationToken.None);
        var replayOutcome = await replay.Saver.ApplyAutoSnapshotAsync(
            replay.Vm, CancellationToken.None);

        traceOutcome.Answer.Should().Be(RestoreAnswer.Suppressed);
        replayOutcome.Answer.Should().Be(RestoreAnswer.Suppressed);
        trace.Prompt.Calls.Should().Be(0);
        replay.Prompt.Calls.Should().Be(0);
        trace.Prefs.SaveCount.Should().Be(0);
        replay.Prefs.SaveCount.Should().Be(0);
    }

    // ---------- OnExit：保存不被门闩抑制 ----------

    [Fact]
    public async Task OnExit_Saves_Each_Service_Exactly_Once()
    {
        var gate = new WorkspaceRestoreGate();
        gate.Close();
        var trace = NewTraceFixture(gate);
        var replay = NewReplayFixture(gate);
        var host = new NoopHost();

        await App.RunShutdownAsync(
            host,
            _ => trace.Saver,
            _ => replay.Saver,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(5),
            TimeSpan.FromSeconds(10),
            SerilogNullLogger.None);

        File.Exists(trace.Path).Should().BeTrue("Trace 保存不得被门闩抑制");
        File.Exists(replay.Path).Should().BeTrue("Replay 保存不得被门闩抑制");
        trace.Session.Received(1).BuildSnapshot();
        replay.Provider.Received(1).GetCurrent();
        trace.Prompt.Calls.Should().Be(0);
        replay.Prompt.Calls.Should().Be(0);
        trace.Prefs.SaveCount.Should().Be(0);
        replay.Prefs.SaveCount.Should().Be(0);
    }

    // ---------- fixtures ----------

    private static void AssertOutcome(
        RestoreOutcome outcome, TestPrompt prompt, InMemoryPrefsStore prefs,
        MessageBoxResult answer)
    {
        prompt.Calls.Should().Be(1, "NormalStartup 必须允许提示");
        if (answer == MessageBoxResult.Yes)
        {
            outcome.Applied.Should().BeTrue();
            outcome.PromptShown.Should().BeTrue();
            outcome.Answer.Should().Be(RestoreAnswer.Yes);
            prefs.SaveCount.Should().Be(0);
        }
        else
        {
            outcome.Applied.Should().BeFalse();
            outcome.PromptShown.Should().BeTrue();
            outcome.Answer.Should().Be(RestoreAnswer.No);
            prefs.SaveCount.Should().Be(1, "No 仍按既有语义持久化 NeverRestore");
            prefs.Current.NeverRestore.Should().BeTrue();
        }
    }

    private sealed record TraceFixture(
        TraceSessionAutoSaver Saver,
        ITraceSessionService Session,
        TestPrompt Prompt,
        InMemoryPrefsStore Prefs,
        string Path);

    private TraceFixture NewTraceFixture(IWorkspaceRestoreGate? gate = null)
    {
        var path = NewFilePath("trace-auto.tmtrace");
        var library = new TraceSessionLibrary(path, NullLogger<TraceSessionLibrary>.Instance);
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        session.HasContent.Returns(true);
        session.BuildSnapshot().Returns(new TraceSessionBundleDto
        {
            Sources =
            [
                new BundleSourceDto
                {
                    SourceId = "src:snapshot-only",
                    DisplayName = "old-trace-snapshot",
                    Path = @"C:/snapshot/old-trace.asc",
                },
            ],
        });
        var prefs = new InMemoryPrefsStore();
        var prompt = new TestPrompt();
        var saver = new TraceSessionAutoSaver(
            session, library, prefs, prompt,
            NullLogger<TraceSessionAutoSaver>.Instance, path, gate);
        return new TraceFixture(saver, session, prompt, prefs, path);
    }

    private sealed record ReplayFixture(
        ReplaySessionAutoSaver Saver,
        IReplayViewModelProvider Provider,
        ReplayViewModel Vm,
        TestPrompt Prompt,
        InMemoryPrefsStore Prefs,
        string Path);

    private ReplayFixture NewReplayFixture(IWorkspaceRestoreGate? gate = null)
    {
        var path = NewFilePath("replay-auto.tmtrace");
        var library = new TraceSessionLibrary(path, NullLogger<TraceSessionLibrary>.Instance);
        var vm = new ReplayViewModel(
            Substitute.For<IReplayService>(),
            Substitute.For<IFileDialogService>(),
            Substitute.For<IAscContentHasher>(),
            Substitute.For<IAscLocator>(),
            library,
            new RecentSessionsService(
                NullLogger<RecentSessionsService>.Instance,
                Path.Combine(_tempDir, $"recent-{Guid.NewGuid():N}.json")));
        typeof(ReplayViewModel).GetProperty("LoadedFilePath")!
            .SetValue(vm, @"C:/snapshot/old-replay.asc");
        var provider = Substitute.For<IReplayViewModelProvider>();
        provider.GetCurrent().Returns(vm);
        var prefs = new InMemoryPrefsStore();
        var prompt = new TestPrompt();
        var saver = new ReplaySessionAutoSaver(
            provider, library, prefs, prompt,
            NullLogger<ReplaySessionAutoSaver>.Instance, path, gate);
        return new ReplayFixture(saver, provider, vm, prompt, prefs, path);
    }

    private static async Task SaveSnapshotAsync(TraceFixture fixture)
        => (await fixture.Saver.TrySaveAutoSnapshotAsync(CancellationToken.None))
            .Should().BeTrue();

    private static async Task SaveSnapshotAsync(ReplayFixture fixture)
        => (await fixture.Saver.TrySaveAutoSnapshotAsync(CancellationToken.None))
            .Should().BeTrue();

    private static WorkspaceCoordinator NewCoordinator(
        WorkspaceRestoreGate gate,
        IWorkspaceDocumentLoader? loader,
        out TestWorkspaceShellAdapter shell,
        out WorkspaceSession session,
        out WorkspaceStore store,
        out string path)
    {
        var dir = Directory.CreateTempSubdirectory();
        path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        store = new WorkspaceStore(new WorkspaceFileStore());
        shell = new TestWorkspaceShellAdapter();
        session = new WorkspaceSession();
        var coordinator = new WorkspaceCoordinator(
            store, loader ?? new ImmediateLoader(store),
            new WorkspaceViewRegistry(), new WorkspaceViewStateCodecRegistry(),
            session, shell, new AlwaysSavePrompt(), new RecordingRecent(),
            NullLogger<WorkspaceCoordinator>.Instance);
        return coordinator.WithRestoreGateForTest(gate);
    }

    // ---------- 测试替身 ----------

    /// <summary>
    /// 可编程 Yes/No 提示替身。<see cref="OnShow"/> 在返回结果前同步执行，
    /// 用于模拟「prompt 返回 Yes/No 之前关门」；<see cref="BlockUntilReleased"/>
    /// 用于制造「AutoSaver 已进入恢复、等待用户回答」的时序。
    /// </summary>
    internal sealed class TestPrompt : IMessageBoxPrompt
    {
        public MessageBoxResult Result { get; set; } = MessageBoxResult.Yes;
        public int Calls { get; private set; }
        public Action? OnShow { get; set; }
        public bool BlockUntilReleased { get; set; }

        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        private readonly TaskCompletionSource<MessageBoxResult> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Release(MessageBoxResult result) => _release.TrySetResult(result);

        public async Task<MessageBoxResult> ShowAsync(
            string title, string message, Window? owner)
        {
            Calls++;
            _entered.TrySetResult();
            OnShow?.Invoke();
            if (BlockUntilReleased)
                return await _release.Task.ConfigureAwait(true);
            return Result;
        }

        public Task<MessageBoxResult> ShowInformationAsync(
            string title, string message, Window? owner)
            => Task.FromResult(MessageBoxResult.OK);

        public bool Confirm(string title, string message, Window? owner) => true;
    }

    /// <summary>
    /// 测试门闩：<see cref="Arm"/> 后第一次 IsClosed 仍报 open（post-prompt 检查通过），
    /// 第二次读取时真正关门并报 closed——精确覆盖「prompt 已返回、prefs.Save 前」。
    /// 删除任一检查点都会让 prefs.Save 发生，测试变红。
    /// </summary>
    internal sealed class DeferredCloseGate : IWorkspaceRestoreGate, IDisposable
    {
        private readonly WorkspaceRestoreGate _inner = new();
        private int _armed;
        private int _reads;

        public void Arm() => Volatile.Write(ref _armed, 1);

        public bool IsClosed
        {
            get
            {
                if (Volatile.Read(ref _armed) == 0) return _inner.IsClosed;
                var read = Interlocked.Increment(ref _reads);
                if (read == 1) return false;
                _inner.Close();
                return true;
            }
        }

        public void Close() => _inner.Close();

        public Task<IDisposable> EnterRestoreAsync(CancellationToken ct)
            => _inner.EnterRestoreAsync(ct);

        public Task WaitForRestoresToFinishAsync(CancellationToken ct)
            => _inner.WaitForRestoresToFinishAsync(ct);

        public void Dispose()
        {
            _inner.Dispose();
            GC.SuppressFinalize(this);
        }
    }

    private sealed class FailingLoader(WorkspaceLoadError error) : IWorkspaceDocumentLoader
    {
        public Task<WorkspaceLoadResult> LoadAsync(string path, CancellationToken ct)
            => Task.FromResult(new WorkspaceLoadResult(null, error, "load failed", []));
    }

    private sealed class CancellingLoader : IWorkspaceDocumentLoader
    {
        public Task<WorkspaceLoadResult> LoadAsync(string path, CancellationToken ct)
            => Task.FromException<WorkspaceLoadResult>(new OperationCanceledException(ct));
    }

    private sealed class NoopHost : IHost
    {
        public IServiceProvider Services { get; } =
            new ServiceCollection().BuildServiceProvider();

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public void Dispose()
        {
        }
    }

    /// <summary>文件对话框替身：进入后阻塞，直到测试显式释放；用于钉「对话框未返回已关门」。</summary>
    private sealed class BlockingFileDialogService : IFileDialogService, IDisposable
    {
        private readonly TaskCompletionSource _entered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _release = new(false);

        public Task Entered => _entered.Task;

        public void Release() => _release.Set();

        public string? ShowOpenDialog(string filter)
        {
            _entered.TrySetResult();
            _release.Wait(TimeSpan.FromSeconds(10));
            return null;
        }

        public string? ShowSaveDialog(
            string filter, string? defaultExt, string? initialDirectory) => null;

        public string? ShowSaveDialog(
            string filter, string? defaultExt, string? initialDirectory,
            string? defaultFileName) => null;

        public void Dispose()
        {
            _release.Dispose();
            GC.SuppressFinalize(this);
        }
    }

    private sealed class FakeDbcService : DbcService
    {
        public FakeDbcService() : base(NullLogger<DbcService>.Instance)
        {
        }
    }

    /// <summary>
    /// 真实 <see cref="AppShellViewModel"/>（仅用户 Open 命令验收需要）；依赖全部
    /// 用 NSubstitute/内存实例，不启动通道、不弹窗口。
    /// </summary>
    private AppShellViewModel NewShellViewModel(IFileDialogService dialogs)
    {
        var isoTp = new IsoTpLayer(
            new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { });
        var udsClient = new UdsClient(isoTp);
        var recent = new RecentSessionsService(
            NullLogger<RecentSessionsService>.Instance,
            Path.Combine(_tempDir, $"recent-shell-{Guid.NewGuid():N}.json"));
        return new AppShellViewModel(
            new ChannelRouter(),
            NullLogger<AppShellViewModel>.Instance,
            new TraceViewModel(),
            new SendService(NullLogger<SendService>.Instance),
            Substitute.For<IChannelProbe>(),
            Substitute.For<IChannelFactory>(),
            new DbcViewModel(
                new FakeDbcService(), new SignalViewModel(),
                NullLogger<DbcViewModel>.Instance),
            new SendViewModel(
                new SendService(NullLogger<SendService>.Instance),
                NullLogger<SendViewModel>.Instance,
                Substitute.For<ICyclicSendService>(), null),
            new SignalViewModel(),
            new StatsViewModel(),
            new ScriptViewModel(
                NullLogger<ScriptViewModel>.Instance,
                new ScriptEngine(NullLogger<ScriptEngine>.Instance, null, null, null)),
            new UdsViewModel(
                new SessionPanelViewModel(udsClient, NullLogger<SessionPanelViewModel>.Instance),
                new DidPanelViewModel(udsClient, new DidDatabase(NullLogger<DidDatabase>.Instance)),
                new RoutinePanelViewModel(udsClient, new RoutineDatabase(NullLogger<RoutineDatabase>.Instance)),
                new DtcPanelViewModel(udsClient)),
            new RecordViewModel(
                new RecordService(NullLogger<RecordService>.Instance),
                NullLogger<RecordViewModel>.Instance),
            new ReplayViewModel(
                Substitute.For<IReplayService>(),
                Substitute.For<IFileDialogService>(),
                Substitute.For<IAscContentHasher>(),
                Substitute.For<IAscLocator>(),
                new TraceSessionLibrary(
                    Path.Combine(_tempDir, $"shell-{Guid.NewGuid():N}.tmtrace"),
                    NullLogger<TraceSessionLibrary>.Instance),
                new RecentSessionsService(
                    NullLogger<RecentSessionsService>.Instance,
                    Path.Combine(_tempDir, $"recent-shell-replay-{Guid.NewGuid():N}.json"))),
            new MultiFrameSendViewModel(
                new SequenceSendService(new SendService(NullLogger<SendService>.Instance))),
            Substitute.For<ITraceSessionService>(),
            () => Substitute.For<TraceViewerViewModel>(),
            recent,
            dialogs,
            Substitute.For<IMessageBoxPrompt>(),
            new HilViewModel(
                Substitute.For<IHilRunnerService>(),
                NullLogger<HilViewModel>.Instance,
                Substitute.For<IFileDialogService>(),
                Substitute.For<IHilAnalysisService>(),
                Substitute.For<IHilReportService>()),
            new EcuScriptEditorViewModel(
                Substitute.For<IFileDialogService>(),
                Substitute.For<IMessageBoxPrompt>(),
                NullLogger<EcuScriptEditorViewModel>.Instance));
    }
}
