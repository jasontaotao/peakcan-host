using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.MultiFrame;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Composition.Converters;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Views;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.HIL;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Services;
using PeakCan.Host.Core.Uds;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.IsoTp;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using PeakCan.Host.Core;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.Host.Core.HIL;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// v3.10.0 MINOR T1 (C1): pins the contract that
/// <see cref="AppShellViewModel.OpenSessionCommand"/> and
/// <see cref="AppShellViewModel.OpenRecentSessionCommand"/>
/// route their missing-.asc modal through
/// <see cref="IMessageBoxPrompt.ShowInformationAsync"/> — NOT
/// <c>MessageBox.Show</c> directly. Pre-T1, both call sites called
/// <c>MessageBox.Show(...)</c> at the VM layer, which made the
/// commands impossible to unit-test (no STA modal in xunit). The
/// fix introduces an <see cref="IMessageBoxPrompt"/> seam, wired
/// in production by <see cref="WpfMessageBoxPrompt"/> and faked
/// in tests by NSubstitute.
/// <para>
/// v3.x (会话状态剥离 Task 2): Open/OpenRecent 命令改走
/// <see cref="ITraceSessionService"/>。Save 命令在 TraceViewer 工作台迁移后
/// 从壳持有的当前 VM（<c>TraceViewer</c> + <c>TraceViewerUsable</c>）取状态，
/// 不再查询 <c>WindowHost</c> 缓存；三个保存用例覆盖未物化/对话框期间移除/
/// 已物化三条路径。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class AppShellViewModelMessageBoxPromptTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<string> _files = new();

    public AppShellViewModelMessageBoxPromptTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"msgbox-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            foreach (var f in _files)
                if (File.Exists(f)) File.Delete(f);
            if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true);
        }
        catch { /* best effort */ }
    }

    private string Track(string p) { _files.Add(p); return p; }

    /// <summary>Test double for <see cref="PeakCan.Host.Core.IChannelProbe"/>.</summary>
    private sealed class FakeChannelProbe : PeakCan.Host.Core.IChannelProbe
    {
        public PeakCan.Host.Core.ProbeResult Probe(ushort handle) =>
            new(true, $"fake probe ok 0x{handle:X2}");
    }

    /// <summary>Hand-rolled <see cref="DbcService"/> stub so
    /// <c>DbcViewModel</c> ctor succeeds without reading a file.</summary>
    private sealed class FakeDbcService : DbcService
    {
        public FakeDbcService() : base(NullLogger<DbcService>.Instance) { }
        public override System.Threading.Tasks.Task LoadAsync(
            string path, System.Threading.CancellationToken ct = default)
            => System.Threading.Tasks.Task.CompletedTask;
    }

    /// <summary>Test double for <see cref="IFileDialogService"/> that
    /// always returns <paramref name="stubPath"/>. Drives the
    /// <c>OpenSessionCommand</c> down the "user picked a path"
    /// branch.</summary>
    private sealed class StubFileDialogService : PeakCan.HIL.Core.IFileDialogService
    {
        public string StubPath { get; set; } = string.Empty;
        public int SaveDialogCalls { get; private set; }
        public Action? OnShowSave { get; set; }
        public string ShowOpenDialog(string filter) => StubPath;
        public string? ShowSaveDialog(string filter, string? defaultExt, string? initialDirectory)
        {
            SaveDialogCalls++;
            OnShowSave?.Invoke();
            return StubPath;
        }
    }

    private static TraceSessionLibrary NewRealSessionLibrary(string path) =>
        new TraceSessionLibrary(path, NullLogger<TraceSessionLibrary>.Instance);

    /// <summary>
    /// MakeVm factory: takes an explicit <see cref="IFileDialogService"/>
    /// and an <see cref="ITraceSessionService"/> substitute. v3.x
    /// (会话状态剥离 Task 2): Open/OpenRecent 命令改走 service，missing 列表由
    /// service 替身返回（原实现通过真实 registry 抛 FileNotFoundException 驱动）。
    /// </summary>
    private static AppShellViewModel MakeVm(
        IMessageBoxPrompt prompt,
        IFileDialogService fileDialogs,
        ITraceSessionService session,
        Func<TraceViewerViewModel>? traceViewerFactory = null)
    {
        var isoTp = new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { });
        var udsClient = new UdsClient(isoTp);
        var recentTemp = Path.Combine(
            Path.GetTempPath(),
            $"recent-{Guid.NewGuid():N}.json");
        // ReplayViewModel 需要一条真实 TraceSessionLibrary 满足 ctor；本测试
        // 不触碰 Replay 保存路径，库文件不会真正写出。
        var replayLibraryPath = Path.Combine(
            Path.GetTempPath(),
            $"msgbox-replay-{Guid.NewGuid():N}.tmtrace");
        return new AppShellViewModel(
            new ChannelRouter(),
            NullLogger<AppShellViewModel>.Instance,
            new TraceViewModel(),
            new SendService(NullLogger<SendService>.Instance),
            new FakeChannelProbe(),
            new FakeChannelFactory(),
            new DbcViewModel(new FakeDbcService(),
                             new SignalViewModel(),
                             NullLogger<DbcViewModel>.Instance),
            new SendViewModel(new SendService(NullLogger<SendService>.Instance),
                              NullLogger<SendViewModel>.Instance,
                              new SendViewModelTests.FakeCyclicSendService(),
                              null),
            new SignalViewModel(),
            new StatsViewModel(),
            new ScriptViewModel(NullLogger<ScriptViewModel>.Instance,
                                new ScriptEngine(NullLogger<ScriptEngine>.Instance, null, null, null)),
            new UdsViewModel(
                new SessionPanelViewModel(udsClient, NullLogger<SessionPanelViewModel>.Instance),
                new DidPanelViewModel(udsClient, new DidDatabase(NullLogger<DidDatabase>.Instance)),
                new RoutinePanelViewModel(udsClient, new RoutineDatabase(NullLogger<RoutineDatabase>.Instance)),
                new DtcPanelViewModel(udsClient)),
            // v3.50.1 PATCH-A: RecordViewModel arg restored.
            new RecordViewModel(new RecordService(NullLogger<RecordService>.Instance), NullLogger<RecordViewModel>.Instance),
            new ReplayViewModel(
                Substitute.For<IReplayService>(),
                Substitute.For<IFileDialogService>(),
                Substitute.For<IAscContentHasher>(),
                Substitute.For<IAscLocator>(),
                NewRealSessionLibrary(replayLibraryPath),
                new RecentSessionsService(
                    NullLogger<RecentSessionsService>.Instance,
                    Path.Combine(Path.GetTempPath(), $"recent-{Guid.NewGuid():N}.json"))),
            new MultiFrameSendViewModel(new SequenceSendService(new SendService(NullLogger<SendService>.Instance))),
            // v3.x (会话状态剥离 Task 2): 会话命令走 service 替身；窗口 VM 工厂
            // 本测试不触发（ShowTraceViewerCommand 不执行）。
            session,
            traceViewerFactory ?? (() => Substitute.For<TraceViewerViewModel>()),
            new PeakCan.Host.App.Services.Trace.RecentSessionsService(
                NullLogger<PeakCan.Host.App.Services.Trace.RecentSessionsService>.Instance,
                recentTemp),
            fileDialogs,
            prompt,
            // Phase 4: HilViewModel ctor arg
            new HilViewModel(Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance, Substitute.For<IFileDialogService>(), Substitute.For<IHilAnalysisService>(), Substitute.For<IHilReportService>()),
            new EcuScriptEditorViewModel(Substitute.For<IFileDialogService>(), Substitute.For<IMessageBoxPrompt>(), NullLogger<EcuScriptEditorViewModel>.Instance));
    }

    /// <summary>Test double for <see cref="IChannelFactory"/>
    /// required by <see cref="AppShellViewModel"/> ctor. Never
    /// invoked by the missing-asc prompt tests.</summary>
    private sealed class FakeChannelFactory : PeakCan.Host.Core.IChannelFactory
    {
        public ICanChannel Create(ChannelId id) => new FakeCanChannel(id);
    }

    private sealed class FakeCanChannel : ICanChannel
    {
        public ChannelId Id { get; }
        public bool IsConnected { get; private set; }
#pragma warning disable CS0067
        public event Action<CanFrame>? FrameReceived;
        // v3.16.9.4 PATCH: ICanChannel gained ReadLoopError event — unused
        // in this test fake, but must exist to satisfy the interface.
#pragma warning disable CS0067
        public event Action<ReadLoopError>? ReadLoopError;
#pragma warning restore CS0067
#pragma warning restore CS0067
        public FakeCanChannel(ChannelId id) { Id = id; }
        public Task<Result<Unit>> ConnectAsync(BaudRate baud, bool fd, CancellationToken ct = default)
            => Task.FromResult(Result<Unit>.Ok(default));
        public async Task DisconnectAsync(CancellationToken ct = default)
        {
            await Task.Yield();
            IsConnected = false;
        }
        public ValueTask<Result<Unit>> WriteAsync(CanFrame frame, CancellationToken ct = default)
            => ValueTask.FromResult(Result<Unit>.Ok(default));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// Build a real .tmtrace bundle on disk whose only source
    /// references a non-existent .asc file. Used to drive
    /// <c>OpenSessionCommand</c> down the "missing asc → IMessageBoxPrompt"
    /// path.
    /// </summary>
    private string WriteBundleWithMissingAsc(out string missingAscPath)
    {
        missingAscPath = Path.Combine(_tempDir, $"never-exists-{Guid.NewGuid():N}.asc");
        var bundlePath = Track(Path.Combine(_tempDir, $"bundle-{Guid.NewGuid():N}.tmtrace"));
        var dto = new TraceSessionBundleDto
        {
            Version = 1,
            Schema = TraceSessionLibrary.CurrentSchema,
            SavedAt = DateTimeOffset.UtcNow,
            DbcPath = "",
            GlobalCanIdFilter = "",
            Playback = new BundlePlaybackDto
            {
                MasterSourceId = "src1",
                Speed = 1.0,
            },
            Sources = new List<BundleSourceDto>
            {
                new()
                {
                    SourceId = "src1",
                    DisplayName = "missing",
                    Path = missingAscPath,
                    ColorA = 255,
                    ColorR = 0xAA,
                    ColorG = 0xBB,
                    ColorB = 0xCC,
                    StrokeStyle = "Solid",
                    CanIdFilter = "",
                    ContentHash = "",
                }
            },
        };
        var lib = NewRealSessionLibrary(bundlePath);
        lib.Save(dto);
        return bundlePath;
    }

    [Fact]
    public async Task OpenSessionAsync_MissingAscFiles_RoutesThroughMessageBoxPrompt()
    {
        // ARRANGE: 写一个引用缺失 .asc 的 .tmtrace bundle，并让 service 替身
        // 返回该缺失路径（OpenSessionAsync 的 missing 列表）。文件对话框返回
        // bundle 路径，OpenSessionCommand 走 service 后把 missing 列表路由到
        // IMessageBoxPrompt.ShowInformationAsync（标题 "Open Session"）。
        var bundlePath = WriteBundleWithMissingAsc(out var missingAscPath);
        var session = Substitute.For<ITraceSessionService>();
        session.OpenSessionAsync(Arg.Any<string>())
            .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { missingAscPath }));
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.ShowInformationAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>())
            .Returns(MessageBoxResult.OK);
        var dialog = new StubFileDialogService { StubPath = bundlePath };
        var vm = MakeVm(prompt, dialog, session);

        // ACT
        await vm.OpenSessionCommand.ExecuteAsync(null);

        // ASSERT: 打开命令确实走 service（而非直接依赖 TraceViewerViewModel），
        // 且 missing 列表通过 IMessageBoxPrompt seam 弹出提示。We do NOT
        // assert the exact Window owner because tests run on MTA —
        // Application.Current is null.
        await session.Received(1).OpenSessionAsync(bundlePath);
        await prompt.Received(1).ShowInformationAsync(
            "Open Session",
            Arg.Is<string>(m => m.Contains("missing") && m.Contains(".asc")),
            Arg.Any<Window?>());
    }

    [Fact]
    public async Task OpenRecentSessionAsync_MissingAscFiles_RoutesThroughMessageBoxPrompt()
    {
        // Mirror of OpenSessionAsync_MissingAscFiles_RoutesThroughMessageBoxPrompt.
        // OpenRecentSessionCommand takes the path directly (no
        // file dialog) and uses the "Open Recent Session" title.
        var bundlePath = WriteBundleWithMissingAsc(out var missingAscPath);
        var session = Substitute.For<ITraceSessionService>();
        session.OpenSessionAsync(Arg.Any<string>())
            .Returns(Task.FromResult<IReadOnlyList<string>>(new[] { missingAscPath }));
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.ShowInformationAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>())
            .Returns(MessageBoxResult.OK);
        var dialog = new StubFileDialogService { StubPath = "" }; // dialog unused here
        var vm = MakeVm(prompt, dialog, session);

        // ACT
        await vm.OpenRecentSessionCommand.ExecuteAsync(bundlePath);

        // ASSERT: same contract as OpenSessionAsync, but with the
        // "Open Recent Session" title to distinguish which menu
        // path triggered the warning.
        await session.Received(1).OpenSessionAsync(bundlePath);
        await prompt.Received(1).ShowInformationAsync(
            "Open Recent Session",
            Arg.Is<string>(m => m.Contains("missing") && m.Contains(".asc")),
            Arg.Any<Window?>());
    }

    [Fact]
    public async Task SaveSessionAsync_WithoutTraceViewer_PromptsToOpenTheView()
    {
        var session = Substitute.For<ITraceSessionService>();
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.ShowInformationAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>())
            .Returns(MessageBoxResult.OK);
        var savePath = Track(Path.Combine(_tempDir, "save-no-view.tmtrace"));
        var dialog = new StubFileDialogService { StubPath = savePath };
        var vm = MakeVm(prompt, dialog, session);

        await vm.SaveSessionCommand.ExecuteAsync(null);

        dialog.SaveDialogCalls.Should().Be(0,
            "未物化时必须先拒绝，不能让用户白选一次保存路径");
        await prompt.Received(1).ShowInformationAsync(
            "Save Session",
            Arg.Is<string>(m => m.Contains("追踪查看器视图")),
            Arg.Any<Window?>());
        File.Exists(savePath).Should().BeFalse();
    }

    [Fact]
    public async Task SaveSessionAsync_Removed_During_Dialog_DoesNotWrite()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.ShowInformationAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>())
            .Returns(MessageBoxResult.OK);
        var savePath = Track(Path.Combine(_tempDir, "removed-during-dialog.tmtrace"));
        var dialog = new StubFileDialogService { StubPath = savePath };
        var vm = MakeVm(prompt, dialog, session, () => new TraceViewerViewModel(
            session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance,
            new TraceSessionLibrary(savePath + ".lib", NullLogger<TraceSessionLibrary>.Instance)));

        vm.CreateTraceViewerViewModel();
        vm.UpdateTraceViewerState(ViewInstanceState.Visible);
        dialog.OnShowSave = vm.DisposeCurrentTraceViewer;

        await vm.SaveSessionCommand.ExecuteAsync(null);

        dialog.SaveDialogCalls.Should().Be(1, "用户已经选过一次路径");
        await prompt.Received(1).ShowInformationAsync(
            "Save Session",
            Arg.Is<string>(m => m.Contains("追踪查看器视图")),
            Arg.Any<Window?>());
        File.Exists(savePath).Should().BeFalse("对话框期间视图被移除，不得写文件");
    }

    [Fact]
    public async Task SaveSessionAsync_WithMaterializedTraceViewer_WritesBundle()
    {
        // 迁移后不再查 WindowHost 缓存：壳的当前 VM + TraceViewerUsable=Visible
        // 才允许保存。走真实 VM 的快照/写盘路径落出 bundle。
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.ShowInformationAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>())
            .Returns(MessageBoxResult.OK);
        var savePath = Track(Path.Combine(_tempDir, "save-with-view.tmtrace"));
        var dialog = new StubFileDialogService { StubPath = savePath };
        var vm = MakeVm(prompt, dialog, session, () => new TraceViewerViewModel(
            session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance,
            new TraceSessionLibrary(savePath + ".lib", NullLogger<TraceSessionLibrary>.Instance)));

        vm.CreateTraceViewerViewModel();
        vm.UpdateTraceViewerState(ViewInstanceState.Visible);

        await vm.SaveSessionCommand.ExecuteAsync(null);

        dialog.SaveDialogCalls.Should().Be(1);
        File.Exists(savePath).Should().BeTrue("可用的追踪查看器保存时必须写出 bundle");
        await prompt.DidNotReceive().ShowInformationAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>());
        vm.DisposeCurrentTraceViewer();
    }
}
