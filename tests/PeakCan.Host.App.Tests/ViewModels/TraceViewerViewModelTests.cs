using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ScottPlot;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;
using Xunit;
using FrameFlags = PeakCan.HIL.Core.FrameFlags;
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.ViewModels;

public class TraceViewerViewModelTests
{
    // v3.2.0 MINOR: TraceViewerViewModel ctor now takes ITraceSessionRegistry
    // instead of ITraceViewerService. The fake registry mocks the registry
    // surface; tests that need to inspect the underlying service can
    // resolve it via ITraceViewerService via the registry's GetService.
    private static ITraceSessionRegistry MakeFakeRegistry()
    {
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(new List<TraceSource>());
        return registry;
    }

    private static ILogger<TraceViewerViewModel> MakeFakeLogger()
        => Substitute.For<ILogger<TraceViewerViewModel>>();

    // v3.x (会话状态剥离 Task 3): ITraceSessionService 替身——配置非空集合，否则
    // VM ctor 对 WatchedSignals.CollectionChanged 的订阅会 NRE（替身默认返回 null）。
    private static ITraceSessionService MakeFakeSession()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        return session;
    }

    // v3.5.0 MINOR: real TraceSessionLibrary against a per-test temp
    // path. Tests that exercise Save/Open use the public ctor's
    // default-path branch (no test asserts on file contents here).
    private static TraceSessionLibrary MakeFakeSessionLibrary()
        => new TraceSessionLibrary(
            Path.Combine(Path.GetTempPath(), $"tmtrace-vm-{Guid.NewGuid():N}.tmtrace"),
            NullLogger<TraceSessionLibrary>.Instance);

    // TBD-2: substitute the concrete DbcService via NSubstitute's
    // constructor pattern. The production ctor accepts DbcService
    // directly (not an interface) — partial + virtual methods let
    // NSubstitute intercept LoadAsync without touching the disk.
    private static DbcService MakeFakeDbcService()
        => Substitute.For<DbcService>(Substitute.For<ILogger<DbcService>>());

    // v3.3.0 MINOR: per-source ITraceViewerService mock used by the SetMaster
    // + OnSourcesChanged tests to stand up per-source registry services.
    private static ITraceViewerService MakeFakeService()
        => Substitute.For<ITraceViewerService>();

    // ===== v3.6.0 MINOR T1 helpers =====

    // Real TraceSessionLibrary against a per-test temp path. Returns the
    // library + the path it should save/load to. The library uses an
    // internal test ctor (mirrors MakeFakeSessionLibrary but exposes the
    // path so callers can re-load it).
    private static TraceSessionLibrary NewTestLibrary(out string libPath)
    {
        libPath = Path.Combine(
            Path.GetTempPath(),
            $"tmtrace-vm-{Guid.NewGuid():N}.tmtrace");
        return new TraceSessionLibrary(
            libPath,
            NullLogger<TraceSessionLibrary>.Instance);
    }

    // v3.6.0 MINOR T1: thin wrapper around the canonical VM ctor used by
    // the bundle round-trip tests. Exists so T1 tests don't need to know
    // which constructor argument is the IFileDialogService.
    private static TraceViewerViewModel NewVm(TraceSessionLibrary library)
        => new TraceViewerViewModel(MakeFakeSession(),
            MakeFakeRegistry(),
            MakeFakeDbcService(),
            MakeFakeLogger(),
            library);

    // v3.11.4 PATCH: no-args overload that the CanExecute test
    // (CanAddTrace_True_When_IsLoading_False_Regardless_Of_Argument)
    // depends on. Delegates to the real TraceSessionLibrary ctor with a
    // per-test temp path (mirrors AppShellViewModelTests.NewFakeSessionLibrary).
    internal static TraceViewerViewModel NewVm()
        => new TraceViewerViewModel(MakeFakeSession(),
            MakeFakeRegistry(),
            MakeFakeDbcService(),
            MakeFakeLogger(),
            new TraceSessionLibrary(
                Path.Combine(Path.GetTempPath(), $"tmtrace-vm-{Guid.NewGuid():N}.tmtrace"),
                NullLogger<TraceSessionLibrary>.Instance));

    /// <summary>
    /// v3.11.4 PATCH: factory that wires the explicit <see cref="IFileDialogService"/>
    /// and <see cref="ITraceSessionRegistry"/> substitutes the new tests
    /// need. Mirrors the existing <c>NewVm()</c> shape but takes both
    /// substitutes as parameters so each test controls dialog return value +
    /// registry assertion target.
    /// </summary>
    private static TraceViewerViewModel NewVmWithDialog(
        ITraceSessionRegistry registry,
        IFileDialogService dialog)
    {
        var logger = NullLogger<TraceViewerViewModel>.Instance;
        var dbcService = MakeFakeDbcService();
        var sessionLibrary = new TraceSessionLibrary(
            Path.Combine(Path.GetTempPath(), $"tmtrace-vm-{Guid.NewGuid():N}.tmtrace"),
            NullLogger<TraceSessionLibrary>.Instance);
        return new TraceViewerViewModel(MakeFakeSession(),registry, dbcService, logger, sessionLibrary, fileDialog: dialog);
    }

    // Seed the fake registry with one source having the requested
    // DisplayName + Color. Returns the seeded TraceSource so callers can
    // re-read it for assertions. Uses distinct Guid-derived ids per call
    // so reload-after-clear scenarios have stable ids.
    // v3.6.0 MINOR T1: review-fix — default DisplayName intentionally
    // DIFFERS from the path's filename so the production restore guard
    // (`bs.DisplayName != filenameOnly`) fires when this helper is used
    // without overrides. Defaulting to a name matching the path basename
    // would silently skip the restore branch on future test reuse.
    private static TraceSource AddFakeTraceSource(
        ITraceSessionRegistry registry,
        string displayName = "non_default_fake",
        Color? color = null,
        string? sourceId = null)
    {
        var src = new TraceSource(
            sourceId ?? Guid.NewGuid().ToString("N"),
            displayName,
            $"C:/fake.asc",
            color ?? Colors.Blue,
            new LineStyle());
        registry.Sources.Returns(new List<TraceSource> { src });
        registry.SourcesChanged += Raise.Event<Action>();
        return src;
    }

    // v3.6.0 MINOR T1: save the VM's current state, reload it via a fresh
    // VM pointed at the same library, return the reloaded DTO. The caller
    // can assert on the bundle's contents.
    private static TraceSessionBundleDto SaveAndReloadBundle(
        TraceViewerViewModel vm,
        TraceSessionLibrary library,
        string libPath)
    {
        // Build + save via the public SaveSessionAsync method.
        vm.SaveSessionAsync(libPath).GetAwaiter().GetResult();
        return library.Load(libPath)
            ?? throw new InvalidOperationException(
                $"Bundle at {libPath} could not be reloaded after Save");
    }

    // ===== v3.0.1 PATCH Task 2 fixtures =====

    // One CAN ID (0x100), one unsigned 16-bit little-endian signal at
    // startBit 0. factor=1, offset=0 → raw 16-bit value == decoded value.
    private static DbcDocument DocWithRpmSignal() => DocWithSignals(
        id: 0x100,
        name: "M_RPM",
        signals: new[]
        {
            new Signal(
                Name: "RPM", StartBit: 0, Length: 16,
                Order: ByteOrder.LittleEndian,
                ValueType: ValueType.Unsigned,
                Factor: 1.0, Offset: 0.0,
                Min: 0, Max: 1000, Unit: "rpm",
                Receivers: System.Array.Empty<string>()),
        });

    // Same ID (0x100), two signals: RPM (0-15 LE) + TEMP (16-31 LE).
    private static DbcDocument DocWithRpmAndTemp() => DocWithSignals(
        id: 0x100,
        name: "M_ENGINE",
        signals: new[]
        {
            new Signal(
                Name: "RPM", StartBit: 0, Length: 16,
                Order: ByteOrder.LittleEndian,
                ValueType: ValueType.Unsigned,
                Factor: 1.0, Offset: 0.0,
                Min: 0, Max: 1000, Unit: "rpm",
                Receivers: System.Array.Empty<string>()),
            new Signal(
                Name: "TEMP", StartBit: 16, Length: 16,
                Order: ByteOrder.LittleEndian,
                ValueType: ValueType.Unsigned,
                Factor: 1.0, Offset: 0.0,
                Min: -50, Max: 200, Unit: "C",
                Receivers: System.Array.Empty<string>()),
        });

    private static DbcDocument DocWithSignals(
        uint id, string name, IReadOnlyList<Signal> signals)
    {
        var msg = new Message(
            Id: id, Name: name, Dlc: 8, Sender: "ECU",
            Signals: signals,
            IsMultiplexed: false, MultiplexorSignalIndex: null);
        var dict = new Dictionary<uint, Message> { [id] = msg };
        return new DbcDocument(
            Version: "",
            Nodes: System.Array.Empty<Node>(),
            Messages: new[] { msg },
            MessagesById: dict,
            ValueTables: new Dictionary<string, ValueTable>());
    }

    // Timestamp defaults to 0.0 for legacy callers; tests that assert
    // "last frame wins" (RefreshFrameCounts picks MaxBy(Timestamp)) must
    // pass strictly increasing timestamps — MaxBy returns the FIRST
    // element on ties, so all-equal timestamps would decode frame 0.
    private static ReplayFrame Frame(uint id, params byte[] data) => Frame(id, 0.0, data);

    private static ReplayFrame Frame(uint id, double timestamp, params byte[] data) =>
        new(Timestamp: timestamp, Id: id, Dlc: (byte)data.Length, Data: data, Flags: FrameFlags.None);

    [Fact]
    public void Ctor_Empty_NoSignalsNoCharts()
    {
        var sut = new TraceViewerViewModel(MakeFakeSession(),MakeFakeRegistry(), MakeFakeDbcService(), MakeFakeLogger(), MakeFakeSessionLibrary());
        sut.Signals.Should().BeEmpty();
        sut.ChartViewModel.Series.Should().BeEmpty();
    }

    [Fact]
    public async Task AddTraceAsync_InvokesServiceLoadAsync()
    {
        // v3.9.2 PATCH H2: OpenFileAsync (legacy v3.0 alias) was deleted;
        // these tests now exercise the canonical AddTraceAsync directly.
        // v3.11.4 PATCH: AddTraceAsync is parameterless; the path comes from
        // the IFileDialogService.ShowOpenDialog call. Stub the dialog to
        // return the path the test expects to be forwarded to the registry.
        var svc = MakeFakeRegistry();
        var dialog = Substitute.For<IFileDialogService>();
        dialog.ShowOpenDialog(Arg.Any<string>()).Returns("C:/fake.asc");
        var sut = new TraceViewerViewModel(MakeFakeSession(),svc, MakeFakeDbcService(), MakeFakeLogger(), MakeFakeSessionLibrary(), fileDialog: dialog);
        await sut.AddTraceAsync();
        await svc.Received(1).LoadAsync("C:/fake.asc", Arg.Any<CancellationToken>());
    }

    // ===== v3.0.1 PATCH Task 2: per-signal DBC decode =====
    // v3.16.9.3 PATCH: these tests originally asserted sut.Signals (the
    // v3.14.3 legacy DBC 全列 collection). v3.15.0 MINOR changed the
    // contract to user opt-in via WatchedSignals — the Signals
    // collection is preserved for back-compat but no longer populated
    // (see TraceViewerViewModel.cs:131-138). Tests rewritten to drive
    // AddToWatch first, then assert WatchedSignals content + LatestValue.

    [Fact]
    public async Task RebuildSignalsAsync_NoDbc_LeavesSignalsEmpty()
    {
        var svc = MakeFakeRegistry();
        // Frames present, but the service cannot decode without a DBC.
        svc.GetFrames(Arg.Any<string>()).Returns(new[] { Frame(0x100, 0x42, 0x00) });
        // No DBC set — DbcService.Current remains null.
        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        // v3.11.4 PATCH: AddTraceAsync parameterless; dialog drives the path.
        var dialog = Substitute.For<IFileDialogService>();
        dialog.ShowOpenDialog(Arg.Any<string>()).Returns("C:/fake.asc");
        var sut = new TraceViewerViewModel(MakeFakeSession(),svc, dbc, MakeFakeLogger(), MakeFakeSessionLibrary(), fileDialog: dialog);

        await sut.AddTraceAsync();

        // v3.15.0 contract: Signals is intentionally empty (no DBC +
        // no AddToWatch). Asserting empty documents the v3.15.0 design
        // and guards against any future regression that auto-populates.
        sut.Signals.Should().BeEmpty();
        sut.WatchedSignals.Should().BeEmpty();
    }

    // v3.15.0 MINOR: tests below (RebuildSignalsAsync_DbcLoaded_PopulatesOneRowPerSignal,
    // RebuildSignalsAsync_MultipleSignalsSameId_PopulatesAll,
    // RebuildSignalsAsync_LatestValueIsLastDecoded) were DELETED — they
    // asserted v3.14.3 "DBC 全列" semantics which v3.15.0 explicitly
    // reverses. The new watch-list tests in
    // TraceViewerViewModelRebuildSignalsTests cover the v3.15.0
    // contracts (WatchedSignals empty by default + AddToWatch populates).

    [Fact]
    public async Task RebuildSignalsAsync_DbcLoaded_PopulatesOneRowPerSignal()
    {
        // v3.15.0 MINOR: rewritten for watch-list mode. The watch list
        // starts empty even with DBC + frames loaded; AddToWatch adds
        // exactly one row per signal-in-scope.
        var svc = MakeFakeRegistry();
        // v3.2.0 MINOR: pre-populate Sources so RebuildSignalsAsync (called
        // directly since v3.13.0 PATCH F3 removed LoadDbcAsync) has at least
        // one source to iterate.

        svc.Sources.Returns(new List<TraceSource>
        {
            new("guid-test", "fake", "C:/fake.asc", Colors.Blue, new LineStyle()),
        });
        svc.GetFrames(Arg.Any<string>()).Returns(new[]
        {
            Frame(0x100, 0.0, 0x00, 0x00),
            Frame(0x100, 1.0, 0x42, 0x01),
        });
        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        dbc.SetCurrentForTests(DocWithRpmSignal());
        var sut = new TraceViewerViewModel(MakeFakeSession(),svc, dbc, MakeFakeLogger(), MakeFakeSessionLibrary());
        await sut.RebuildSignalsAsync();

        // v3.16.9.3 PATCH: drive AddToWatch first (v3.15.0 opt-in contract),
        // then RebuildSignalsAsync (which updates FrameCount + LatestValue).
        sut.AddToWatch(0x100, "RPM", "");
        await sut.RebuildSignalsAsync();

        sut.Signals.Should().BeEmpty("v3.15.0 contract: legacy Signals collection is no longer populated");
        // RebuildSignalsCore calls EnsurePlaceholderRow which re-adds a placeholder;
        // filter it out before asserting on the user-added row.
        var realRows = sut.WatchedSignals.Where(w => !w.IsPlaceholder).ToList();
        realRows.Should().HaveCount(1);
        var row = realRows[0];
        row.CanIdHex.Should().Be("0x100");
        row.SignalName.Should().Be("RPM");
        row.Unit.Should().Be("rpm");
        row.IsPlotted.Should().BeTrue("v3.16.x AddToWatch auto-plots the just-added row (PlotSignalFromTableRow at line 1075)");

        row.LatestValue.Should().Be(322.0);
    }

    [Fact]
    public async Task RebuildSignalsAsync_MultipleSignalsSameId_PopulatesAll()
    {
        var svc = MakeFakeRegistry();
        svc.Sources.Returns(new List<TraceSource>
        {
            new("guid-test", "fake", "C:/fake.asc", Colors.Blue, new LineStyle()),
        });
        svc.GetFrames(Arg.Any<string>()).Returns(new[]
        {
            Frame(0x100, 0x10, 0x00, 0x20, 0x00),
        });
        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        dbc.SetCurrentForTests(DocWithRpmAndTemp());
        var sut = new TraceViewerViewModel(MakeFakeSession(),svc, dbc, MakeFakeLogger(), MakeFakeSessionLibrary());
        await sut.RebuildSignalsAsync();

        // v3.16.9.3 PATCH: AddToWatch twice (once per signal) for the same
        // CAN ID — WatchedSignals grows by 1 per call.
        sut.AddToWatch(0x100, "RPM", "");
        sut.AddToWatch(0x100, "TEMP", "");
        await sut.RebuildSignalsAsync();

        sut.Signals.Should().BeEmpty();
        var realRows = sut.WatchedSignals.Where(w => !w.IsPlaceholder).ToList();
        realRows.Should().HaveCount(2);
        realRows[0].SignalName.Should().Be("RPM");
        realRows[0].LatestValue.Should().Be(16.0);
        realRows[1].SignalName.Should().Be("TEMP");
        realRows[1].LatestValue.Should().Be(32.0);

    }

    [Fact]
    public async Task RebuildSignalsAsync_NoMatchingFrames_LeavesSignalsEmpty()
    {
        var svc = MakeFakeRegistry();
        svc.GetFrames(Arg.Any<string>()).Returns(new[]
        {
            Frame(0x555, 0x42, 0x00),
        });
        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        dbc.SetCurrentForTests(DocWithRpmSignal());
        // v3.11.4 PATCH: AddTraceAsync parameterless; dialog drives the path.
        var dialog = Substitute.For<IFileDialogService>();
        dialog.ShowOpenDialog(Arg.Any<string>()).Returns("C:/fake.asc");
        var sut = new TraceViewerViewModel(MakeFakeSession(),svc, dbc, MakeFakeLogger(), MakeFakeSessionLibrary(), fileDialog: dialog);

        await sut.AddTraceAsync();

        // v3.15.0 contract: nothing populated without an explicit AddToWatch.
        sut.Signals.Should().BeEmpty();
        sut.WatchedSignals.Should().BeEmpty();

    }

    [Fact]
    public async Task RebuildSignalsAsync_LatestValueIsLastDecoded()
    {
        var svc = MakeFakeRegistry();
        svc.Sources.Returns(new List<TraceSource>
        {
            new("guid-test", "fake", "C:/fake.asc", Colors.Blue, new LineStyle()),
        });
        svc.GetFrames(Arg.Any<string>()).Returns(new[]
        {
            Frame(0x100, 0.0, 0x01, 0x00),
            Frame(0x100, 1.0, 0xFF, 0x00),
            Frame(0x100, 2.0, 0x05, 0x00),
        });
        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        dbc.SetCurrentForTests(DocWithRpmSignal());
        var sut = new TraceViewerViewModel(MakeFakeSession(),svc, dbc, MakeFakeLogger(), MakeFakeSessionLibrary());
        await sut.RebuildSignalsAsync();

        // v3.16.9.3 PATCH: drive AddToWatch first.
        sut.AddToWatch(0x100, "RPM", "");
        await sut.RebuildSignalsAsync();

        var realRows = sut.WatchedSignals.Where(w => !w.IsPlaceholder).ToList();
        realRows.Should().HaveCount(1);
        realRows[0].LatestValue.Should().Be(5.0,
            "LatestValue must reflect the LAST decoded frame, not the first or max");
    }

    // ===== v3.3.0 MINOR Task 3: SetMaster command + auto-promote =====

    [Fact]
    public void SetMaster_ChangesMasterSourceId()
    {
        var registry = MakeFakeRegistry();
        var svcA = MakeFakeService();
        var svcB = MakeFakeService();
        registry.Sources.Returns(new List<TraceSource>
        {
            new("a", "A", "C:/a.asc", Colors.Blue, new LineStyle()),
            new("b", "B", "C:/b.asc", Colors.Orange, new LineStyle()),
        });
        registry.GetService("a").Returns(svcA);
        registry.GetService("b").Returns(svcB);

        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        var sut = new TraceViewerViewModel(MakeFakeSession(),registry, dbc, MakeFakeLogger(), MakeFakeSessionLibrary());
        // MasterSourceId defaults to "a"

        sut.SetMasterCommand.Execute("b");

        sut.MasterSourceId.Should().Be("b");
    }

    [Fact]
    public void SetMaster_ToUnknownSourceId_IsNoOp()
    {
        var registry = MakeFakeRegistry();
        var svcA = MakeFakeService();
        registry.Sources.Returns(new List<TraceSource>
        {
            new("a", "A", "C:/a.asc", Colors.Blue, new LineStyle()),
        });
        registry.GetService("a").Returns(svcA);

        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        var sut = new TraceViewerViewModel(MakeFakeSession(),registry, dbc, MakeFakeLogger(), MakeFakeSessionLibrary());
        var original = sut.MasterSourceId;

        sut.SetMasterCommand.Execute("nonexistent");

        sut.MasterSourceId.Should().Be(original);
    }

    [Fact]
    public void OnSourcesChanged_MasterSourceRemoved_AutoPromotesFirstRemaining()
    {
        var registry = MakeFakeRegistry();
        var svcA = MakeFakeService();
        var svcB = MakeFakeService();
        registry.Sources.Returns(new List<TraceSource>
        {
            new("a", "A", "C:/a.asc", Colors.Blue, new LineStyle()),
            new("b", "B", "C:/b.asc", Colors.Orange, new LineStyle()),
        });
        registry.GetService("a").Returns(svcA);
        registry.GetService("b").Returns(svcB);

        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        var sut = new TraceViewerViewModel(MakeFakeSession(),registry, dbc, MakeFakeLogger(), MakeFakeSessionLibrary());
        sut.MasterSourceId.Should().Be("a");

        // Simulate user removing source "a" (the master)
        registry.Sources.Returns(new List<TraceSource>
        {
            new("b", "B", "C:/b.asc", Colors.Orange, new LineStyle()),
        });
        registry.SourcesChanged += Raise.Event<Action>();

        sut.MasterSourceId.Should().Be("b");
    }

    // ===== v3.3.0 MINOR Task 5: HasSources contract + edge cases =====

    // Brief Steps 1-3 (PlaybackControlsVisibility_*) replaced: the property
    // was removed in Task 5 (dead-code sweep, L1 from Task 4 review).
    // XAML visibility is now bound to HasSources via BoolToVis converter.
    // These three tests pin the new contract.

    [Fact]
    public void HasSources_True_WhenSingleSource()
    {
        var registry = MakeFakeRegistry();
        registry.Sources.Returns(new List<TraceSource>
        {
            new("a", "A", "C:/a.asc", Colors.Blue, new LineStyle()),
        });
        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        var sut = new TraceViewerViewModel(MakeFakeSession(),registry, dbc, MakeFakeLogger(), MakeFakeSessionLibrary());

        sut.HasSources.Should().BeTrue();
    }

    [Fact]
    public void HasSources_True_WhenMultipleSources()
    {
        var registry = MakeFakeRegistry();
        registry.Sources.Returns(new List<TraceSource>
        {
            new("a", "A", "C:/a.asc", Colors.Blue, new LineStyle()),
            new("b", "B", "C:/b.asc", Colors.Orange, new LineStyle()),
        });
        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        var sut = new TraceViewerViewModel(MakeFakeSession(),registry, dbc, MakeFakeLogger(), MakeFakeSessionLibrary());

        sut.HasSources.Should().BeTrue();
    }

    [Fact]
    public void HasSources_False_WhenNoSources()
    {
        var registry = MakeFakeRegistry();
        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        var sut = new TraceViewerViewModel(MakeFakeSession(),registry, dbc, MakeFakeLogger(), MakeFakeSessionLibrary());

        sut.HasSources.Should().BeFalse();
    }

    // Brief Step 4: OnRegistrySourcesChanged clears non-master per-source
    // Start/End timestamps in multi-trace mode (sync playback ignores
    // per-source ranges — each source's playable range = full timeline).

    [Fact]
    public void OnSourcesChanged_ClearsNonMasterStartEndTimestamps_InMultiTraceMode()
    {
        var registry = MakeFakeRegistry();
        var svcA = MakeFakeService();
        var svcB = MakeFakeService();
        registry.Sources.Returns(new List<TraceSource>
        {
            new("a", "A", "C:/a.asc", Colors.Blue, new LineStyle()),
            new("b", "B", "C:/b.asc", Colors.Orange, new LineStyle()),
        });
        registry.GetService("a").Returns(svcA);
        registry.GetService("b").Returns(svcB);

        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        var sut = new TraceViewerViewModel(MakeFakeSession(),registry, dbc, MakeFakeLogger(), MakeFakeSessionLibrary());

        registry.SourcesChanged += Raise.Event<Action>();

        // Ctor already calls OnRegistrySourcesChanged (initial pull), so
        // each service receives the null-write twice — once from the ctor
        // pull and once from the explicit raise. We assert the clear
        // behavior (the null assignment happens), not the call count.
        svcA.Received().StartTimestamp = null;
        svcA.Received().EndTimestamp = null;
        svcB.Received().StartTimestamp = null;
        svcB.Received().EndTimestamp = null;
    }

    // v3.x (会话状态剥离 Task 3): OpenSessionAsync 的 VM 状态恢复用例删除——
    // 打开会话逻辑已迁至 ITraceSessionService（unload/load、missing 收集、
    // DisplayName/Color 重盖印、watch/groups 恢复均在 service，由
    // TraceSessionServiceTests 覆盖）。
    // v3.x Task 4: VM 的 OpenSessionAsync 薄转发已删除（TraceSessionAutoSaver
    // 改直连 service），原转发用例随之下线——会话恢复入口只在 service 层。

    // ===== v3.6.0 MINOR T1.A: AppVersion stamped from assembly metadata =====

    [Fact]
    public async Task BuildSnapshot_StampsInformationalVersion()
    {
        // v3.6.0 MINOR T1.A: the bundle's AppVersion must reflect the
        // running assembly's AssemblyInformationalVersion, NOT a
        // hardcoded string. Strip any "+git<sha>" suffix LocalBuilder
        // appends so the assertion matches the on-disk value.
        var library = NewTestLibrary(out var libPath);
        var vm = NewVm(library);

        var bundle = SaveAndReloadBundle(vm, library, libPath);

        var raw = typeof(App).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        var expected = raw?.Split('+')[0];
        bundle.AppVersion.Should().Be(expected);

        try { if (File.Exists(libPath)) File.Delete(libPath); } catch { /* best effort */ }
    }

    [Fact]
    public void BuildSnapshot_WritesDefaultPlaybackEnvelope_AndNoViewports()
    {
        // 播放已废除：Trace 的 BundlePlaybackDto 信封只写默认值，
        // viewports（chart 缩放/平移，窗口级状态）不再持久化（I-2 决策）。
        var library = NewTestLibrary(out var libPath);
        var vm = NewVm(library);

        var dto = vm.BuildSnapshot();

        dto.Playback.Should().NotBeNull();
        dto.Playback!.MasterSourceId.Should().BeNullOrEmpty();
        dto.Playback.Loop.Should().BeFalse();
        dto.Playback.Speed.Should().Be(1.0);
        dto.Playback.ScrubberValue.Should().Be(0.0);
        dto.Viewports.Should().BeEmpty();

        try { if (File.Exists(libPath)) File.Delete(libPath); } catch { /* best effort */ }
    }

    /// <summary>
    /// 拖拽重排后的顺序必须原样进 .tmtrace：BuildSnapshot 按集合顺序投影，
    /// 恢复时按顺序 Add。若哪天改成按 ID 排序/去重，用户排的顺序就白排了。
    /// </summary>
    [Fact]
    public void BuildSnapshot_Persists_Watch_Row_Order()
    {
        var library = NewTestLibrary(out var libPath);
        var vm = NewVm(library);

        vm.WatchedSignals.Add(new WatchedSignalRow("0x300", "M_C", "SigC", ""));
        vm.WatchedSignals.Add(new WatchedSignalRow("0x100", "M_A", "SigA", ""));
        vm.WatchedSignals.Add(new WatchedSignalRow("0x200", "M_B", "SigB", ""));

        var dto = vm.BuildSnapshot();

        var savedOrder = dto.WatchedSignals.Select(r => r.SignalName).ToList();
        savedOrder.Should().ContainInOrder("SigC", "SigA", "SigB");
        savedOrder.Should().HaveCount(3,
            "保存顺序必须与界面顺序一致，否则重排结果重启就没了");

        try { if (File.Exists(libPath)) File.Delete(libPath); } catch { /* best effort */ }
    }

    // v3.x (会话状态剥离 Task 3): ApplySnapshotAsync 已删除（功能迁至
    // ITraceSessionService.OpenSessionAsync）。原 ApplySnapshotAsync_RestoresColorAndDisplayName /
    // _V1BundleWithoutColor_FallsBackToPalette 用例由 TraceSessionServiceTests 覆盖
    // （OpenSessionAsync_CollectsMissingPaths_AndReStampsLoadedSource 等）。

    // ===== v3.6.4 PATCH: hash-based .asc relocation =====

    // Fake hasher that records the requested paths and returns a
    // canned SHA-256 hex string per request. Tests inject this to
    // pin BuildSnapshot's "populate contentHash when path exists"
    // contract without touching the disk.
    private sealed class FakeAscHasher : PeakCan.Host.Core.Services.IAscContentHasher
    {
        public List<string> Requests { get; } = new();
        public string Return { get; set; } = "deadbeef" + new string('0', 56);
        public bool ThrowOnCompute { get; set; }
        public Task<string> ComputeAsync(string path, CancellationToken ct = default)
        {
            Requests.Add(path);
            if (ThrowOnCompute)
                throw new IOException("synthetic hasher failure");
            return Task.FromResult(Return);
        }
    }

    [Fact]
    public void BuildSnapshot_PopulatesContentHash_WhenSourceFileExists()
    {
        // Arrange — registry has one source whose .asc path points at
        // a real file on disk. BuildSnapshot must call the hasher and
        // populate the bundle's contentHash with the returned hex.
        var fakeHash = "a1b2c3d4" + new string('0', 56);
        var hasher = new FakeAscHasher { Return = fakeHash };
        var library = NewTestLibrary(out var libPath);
        var registry = MakeFakeRegistry();
        var vm = new TraceViewerViewModel(MakeFakeSession(),
            registry, MakeFakeDbcService(), MakeFakeLogger(), library,
            fileDialog: null, hasher: hasher, locator: null);
        // Source points at a real file under the test temp dir.
        var ascPath = Path.Combine(Path.GetTempPath(), $"v364-{Guid.NewGuid():N}.asc");
        File.WriteAllText(ascPath, "synthetic asc content");
        try
        {
            AddFakeTraceSource(registry, displayName: "drive", sourceId: "guid-1");
            // Replace the seeded path with our real-file path.
            registry.Sources.Returns(new List<TraceSource>
            {
                new("guid-1", "drive", ascPath, Colors.Blue, new LineStyle()),
            });
            registry.SourcesChanged += Raise.Event<Action>();

            // Act
            var bundle = vm.BuildSnapshot();

            // Assert
            bundle.Sources.Should().HaveCount(1);
            bundle.Sources[0].ContentHash.Should().Be(fakeHash);
            hasher.Requests.Should().Contain(ascPath);

            try { if (File.Exists(libPath)) File.Delete(libPath); } catch { }
        }
        finally
        {
            if (File.Exists(ascPath)) File.Delete(ascPath);
        }
    }

    [Fact]
    public void BuildSnapshot_LeavesContentHashEmpty_WhenSourceFileMissing()
    {
        // Arrange — source's .asc path does NOT exist on disk. The
        // hasher must NOT be called and the bundle's contentHash must
        // be empty so the loader falls back to path-only resolution.
        var hasher = new FakeAscHasher();
        var library = NewTestLibrary(out var libPath);
        var registry = MakeFakeRegistry();
        var vm = new TraceViewerViewModel(MakeFakeSession(),
            registry, MakeFakeDbcService(), MakeFakeLogger(), library,
            fileDialog: null, hasher: hasher, locator: null);
        var missingPath = Path.Combine(
            Path.GetTempPath(), $"v364-missing-{Guid.NewGuid():N}.asc");
        AddFakeTraceSource(registry, displayName: "drive", sourceId: "guid-1");
        registry.Sources.Returns(new List<TraceSource>
        {
            new("guid-1", "drive", missingPath, Colors.Blue, new LineStyle()),
        });
        registry.SourcesChanged += Raise.Event<Action>();

        // Act
        var bundle = vm.BuildSnapshot();

        // Assert
        bundle.Sources.Should().HaveCount(1);
        bundle.Sources[0].ContentHash.Should().Be("");
        hasher.Requests.Should().BeEmpty(
            "the hasher must not be called when the source file does not exist");
        try { if (File.Exists(libPath)) File.Delete(libPath); } catch { }
    }

    // v3.x (会话状态剥离 Task 3): 原 ApplySnapshotAsync_HashHit_ReloadsFromRelocatedPath /
    // _HashMiss_ReportsStalePathInMissing / _NoContentHash_ExistingPathOnlyBehavior 删除——
    // locator 按哈希重定位逻辑已迁至 ITraceSessionService.OpenSessionAsync，由
    // TraceSessionServiceTests.OpenSessionAsync_LocatorRelocatesMissingAsc_ByContentHash 覆盖。
    // (FakeAscLocator 随之删除)

    // ---------- v3.9.1 PATCH: IsLoading + ErrorMessage + StatusMessage UX surface ----------

    /// <summary>
    /// v3.9.1 PATCH Bug #2 root fix: when the registry throws
    /// <see cref="ReplayException"/> (parse failure, file not found, etc.)
    /// during <c>AddTraceAsync</c>, the VM must:
    ///   1. Set <c>ErrorMessage</c> to the exception message (XAML-bound red text).
    ///   2. Set <c>StatusMessage</c> to "Load failed".
    ///   3. Reset <c>IsLoading</c> to false in finally (button re-enables).
    ///   4. NOT re-throw (the VM absorbs the failure into bindable state; the View
    ///      no longer shows a MessageBox — that contract was removed in v3.9.1).
    /// Pre-fix, the VM rethrew and the View caught with <c>MessageBox.Show</c>.
    /// </summary>
    [Fact]
    public async Task AddTraceAsync_RegistryThrowsReplayException_SetsErrorMessageAndClearsIsLoading()
    {
        var registry = MakeFakeRegistry();
        registry.LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<TraceSource>>(_ =>
                throw new ReplayLoadException("ASC file not found: C:/missing.asc"));
        // v3.11.4 PATCH: AddTraceAsync parameterless; dialog drives the path.
        var dialog = Substitute.For<IFileDialogService>();
        dialog.ShowOpenDialog(Arg.Any<string>()).Returns("C:/missing.asc");
        var sut = new TraceViewerViewModel(MakeFakeSession(),registry, MakeFakeDbcService(), MakeFakeLogger(), MakeFakeSessionLibrary(), fileDialog: dialog);

        // Act — must NOT throw (absorbed into ErrorMessage)
        await sut.AddTraceAsync();

        // Assert
        sut.IsLoading.Should().BeFalse("IsLoading must reset in finally so the Add button re-enables");
        sut.ErrorMessage.Should().Be("ASC file not found: C:/missing.asc",
            "v3.9.1 PATCH: parse failure surfaces as bindable ErrorMessage (XAML red text) — was a MessageBox before");
        sut.StatusMessage.Should().Be("Load failed");
    }

    /// <summary>
    /// v3.9.1 PATCH: when <see cref="ReplayFormatException"/> propagates from
    /// the registry (e.g. empty .asc file, >50% malformed lines), the VM must
    /// absorb it into <c>ErrorMessage</c> + reset <c>IsLoading</c>.
    /// Pre-fix, the silent empty-file no-op in <c>TraceViewerService.LoadAsync</c>
    /// (line 62-68) swallowed this exception — user saw no error at all.
    /// </summary>
    [Fact]
    public async Task AddTraceAsync_RegistryThrowsReplayFormatException_SetsErrorMessageAndClearsIsLoading()
    {
        var registry = MakeFakeRegistry();
        registry.LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<TraceSource>>(_ =>
                throw new ReplayFormatException("Empty ASC file (0 parseable frames)"));
        // v3.11.4 PATCH: AddTraceAsync parameterless; dialog drives the path.
        var dialog = Substitute.For<IFileDialogService>();
        dialog.ShowOpenDialog(Arg.Any<string>()).Returns("C:/empty.asc");
        var sut = new TraceViewerViewModel(MakeFakeSession(),registry, MakeFakeDbcService(), MakeFakeLogger(), MakeFakeSessionLibrary(), fileDialog: dialog);

        await sut.AddTraceAsync();

        sut.IsLoading.Should().BeFalse();
        sut.ErrorMessage.Should().Contain("Empty ASC");
        sut.StatusMessage.Should().Be("Load failed");
    }

    /// <summary>
    /// v3.9.1 PATCH: <see cref="OperationCanceledException"/> during
    /// <c>AddTraceAsync</c> must be swallowed cleanly — status shows "Load
    /// cancelled", <c>ErrorMessage</c> stays null (cancel is not a
    /// user-hostile failure), <c>IsLoading</c> resets.
    /// Pre-fix, OCE propagated through the <c>async void</c> click handler
    /// into WPF's DispatcherUnhandledException.
    /// </summary>
    [Fact]
    public async Task AddTraceAsync_RegistryThrowsOperationCanceled_SwallowsCleanlyNoErrorMessage()
    {
        var registry = MakeFakeRegistry();
        registry.LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns<Task<TraceSource>>(_ =>
                throw new OperationCanceledException("user cancelled"));
        // v3.11.4 PATCH: AddTraceAsync parameterless; dialog drives the path.
        var dialog = Substitute.For<IFileDialogService>();
        dialog.ShowOpenDialog(Arg.Any<string>()).Returns("C:/whatever.asc");
        var sut = new TraceViewerViewModel(MakeFakeSession(),registry, MakeFakeDbcService(), MakeFakeLogger(), MakeFakeSessionLibrary(), fileDialog: dialog);

        await sut.AddTraceAsync();

        sut.IsLoading.Should().BeFalse();
        sut.ErrorMessage.Should().BeNull(
            "v3.9.1 PATCH: cancellation is not a user-hostile failure — no red error text");
        sut.StatusMessage.Should().Be("Load cancelled");
    }

    /// <summary>
    /// v3.9.1 PATCH: <see cref="TraceViewerViewModel.AddTraceCommand"/> CanExecute
    /// must be <c>false</c> while <c>IsLoading</c> is true and <c>true</c>
    /// when false. This is the gate that greys out the toolbar "Add trace…"
    /// button during a load — implemented via <c>[NotifyCanExecuteChangedFor]</c>
    /// on <c>IsLoading</c>, mirroring <c>ReplayViewModel.IsLoaded</c>'s
    /// 5-command gate pattern.
    /// </summary>
    [Fact]
    public void AddTraceCommand_CanExecute_ReflectsIsLoading()
    {
        var sut = new TraceViewerViewModel(MakeFakeSession(),MakeFakeRegistry(), MakeFakeDbcService(), MakeFakeLogger(), MakeFakeSessionLibrary());

        sut.IsLoading = false;
        sut.AddTraceCommand.CanExecute(null).Should().BeTrue(
            "AddTraceCommand must be enabled when IsLoading=false (initial state)");

        sut.IsLoading = true;
        sut.AddTraceCommand.CanExecute(null).Should().BeFalse(
            "v3.9.1 PATCH: AddTraceCommand must be disabled during load — toolbar button greys out");
    }

    /// <summary>
    /// v3.9.2 PATCH H10: AddTraceAsync must catch non-Replay/non-OCE
    /// exceptions and surface them via ErrorMessage + StatusMessage.
    /// Without this fallback, an unexpected exception would escape the
    /// async-void command, hit WPF DispatcherUnhandledException, and
    /// terminate the process (App.xaml.cs:332 "do not mark Handled").
    /// </summary>
    [Fact]
    public async Task AddTraceAsync_RegistryThrowsUnexpectedException_SetsErrorMessageAndClearsIsLoading()
    {
        var registry = Substitute.For<ITraceSessionRegistry>();
        // NSubstitute cannot configure a Task-returning method to throw
        // synchronously via Returns(...). Use When().Do() to throw inside
        // the awaited call so the async machinery sees the exception.
        registry.LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(async _ => throw new InvalidOperationException("registry hook blew up"));
        // v3.11.4 PATCH: AddTraceAsync parameterless; dialog drives the path.
        var dialog = Substitute.For<IFileDialogService>();
        dialog.ShowOpenDialog(Arg.Any<string>()).Returns("C:/whatever.asc");
        var sut = new TraceViewerViewModel(MakeFakeSession(),registry, MakeFakeDbcService(), MakeFakeLogger(), MakeFakeSessionLibrary(), fileDialog: dialog);

        await sut.AddTraceAsync();

        sut.ErrorMessage.Should().Contain("Unexpected error").And.Contain("registry hook blew up");
        sut.StatusMessage.Should().Be("Load failed");
        sut.IsLoading.Should().BeFalse(
            "v3.9.2 PATCH H10: IsLoading must reset to false on the fallback catch arm");
    }

    // ===== v3.11.4 PATCH: 4 STA tests for the file-dialog flow =====

    // v3.11.4 PATCH: regression coverage for the empty-path "Unexpected error:
    // path must be non-empty" regression. The fix moves file-dialog flow into
    // the VM via IFileDialogService. Cancellation = silent no-op.
    [Fact]
    public async Task AddTraceAsync_FileDialog_Cancelled_Is_SilentNoOp()
    {
        // ARRANGE
        var dialog = Substitute.For<IFileDialogService>();
        dialog.ShowOpenDialog(Arg.Any<string>()).Returns((string?)null);
        var registry = Substitute.For<ITraceSessionRegistry>();
        var vm = NewVmWithDialog(registry, dialog);

        var initialStatus = vm.StatusMessage;
        var initialError = vm.ErrorMessage;

        // ACT
        await vm.AddTraceAsync();   // parameterless — dialog drives path

        // ASSERT
        dialog.Received(1).ShowOpenDialog(Arg.Any<string>());
        await registry.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        vm.ErrorMessage.Should().Be(initialError, "cancellation must not surface an error message");
        vm.StatusMessage.Should().Be(initialStatus, "cancellation must not change the status banner");
        vm.IsLoading.Should().BeFalse("IsLoading must reset in finally regardless of dialog outcome");
    }

    [Fact]
    public async Task AddTraceAsync_FileDialog_Returns_ValidPath_Calls_Registry_LoadAsync()
    {
        // ARRANGE
        const string path = @"C:\fake\trace.asc";
        var dialog = Substitute.For<IFileDialogService>();
        dialog.ShowOpenDialog(Arg.Any<string>()).Returns(path);
        var registry = Substitute.For<ITraceSessionRegistry>();
        // v3.11.4 PATCH: ITraceSessionRegistry.LoadAsync returns
        // Task<TraceSource> (not Task), so the stub must return a
        // TraceSource — Task.CompletedTask would fail NSubstitute's
        // type-mismatch check. The exact TraceSource doesn't matter
        // for this test (the VM doesn't read it back).
        var fakeSource = new TraceSource(
            "guid-test", "fake", path, Colors.Blue, new LineStyle());
        registry.LoadAsync(path, Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(fakeSource));
        var vm = NewVmWithDialog(registry, dialog);

        // ACT
        await vm.AddTraceAsync();

        // ASSERT
        dialog.Received(1).ShowOpenDialog(Arg.Any<string>());
        await registry.Received(1).LoadAsync(path, Arg.Any<CancellationToken>());
        vm.IsLoading.Should().BeFalse("IsLoading must reset after a successful load");
        vm.StatusMessage.Should().Contain("Loaded", "successful load must update the status banner");
        vm.ErrorMessage.Should().BeNull("successful load must clear any prior error");
    }

    [Fact]
    public async Task AddTraceAsync_Never_Passes_EmptyPath_To_Registry()
    {
        // v3.11.4 PATCH regression guard: the file-dialog flow lives in the VM
        // now, so the registry NEVER sees an empty path — the validator
        // (PathNormalizer.Normalize → "path must be non-empty") can only fire
        // if the dialog returned a literally-empty string, which the production
        // OpenFileDialog never does. This test pins the contract.
        // ARRANGE
        var dialog = Substitute.For<IFileDialogService>();
        dialog.ShowOpenDialog(Arg.Any<string>()).Returns(string.Empty);  // pathological
        var registry = Substitute.For<ITraceSessionRegistry>();
        var vm = NewVmWithDialog(registry, dialog);

        // ACT
        await vm.AddTraceAsync();

        // ASSERT
        await registry.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        // The empty path from the dialog must be rejected by the VM, not
        // forwarded to the registry. v3.11.4 PATCH contract: empty string from
        // dialog is treated like null (cancellation).
        vm.ErrorMessage.Should().BeNull("empty-path must NOT surface as an error — the dialog should never return empty in production, and treating it as cancellation matches the null branch");
    }

    [Fact]
    public void CanAddTrace_True_When_IsLoading_False_Regardless_Of_Argument()
    {
        // v3.11.4 PATCH: AddTraceCommand becomes parameterless (no path arg).
        // The CanExecute predicate must NOT depend on the path argument any
        // more — it gates solely on IsLoading.
        var vm = NewVm();
        vm.IsLoading = false;

        vm.AddTraceCommand.CanExecute(null).Should().BeTrue("IsLoading=false must enable the command");
        vm.AddTraceCommand.CanExecute(string.Empty).Should().BeTrue("an empty path arg must NOT disable the command (was the v3.9.1 root cause)");
        vm.AddTraceCommand.CanExecute(@"C:\anything.asc").Should().BeTrue("any path arg must NOT disable the command");
    }

    /// <summary>
    /// v3.18.0 PATCH: every freshly-constructed TraceSource must have
    /// a null WallClockOrigin (no header parsed yet). The field is
    /// populated later by TraceViewerService.LoadAsync when the ASC
    /// parser hands back a non-null origin.
    /// </summary>
    [Fact]
    public void TraceSource_NewInstance_WallClockOriginIsNull()
    {
        var src = new TraceSource("a", "A", "C:/a.asc", Colors.Blue, new LineStyle());
        src.WallClockOrigin.Should().BeNull(
            "the field defaults to null and is set later by the loader after ASC header parse");
    }

    private static readonly double[] _xs = { 0d, 1d };
    private static readonly double[] _ys = { 0d, 1d };

    [Fact]
    public void IsXAxisSyncEnabled_DefaultTrue()
    {
        var vm = NewVm();
        vm.IsXAxisSyncEnabled.Should().BeTrue();
    }

    [Fact]
    public void IsXAxisSyncEnabled_ToggleOn_AlignsToFocusedSeries()
    {
        var vm = NewVm();
        // PlotResolver / _activePlots 统一用 EffectiveKey（SourceId.SignalKey）。
        var plots = new Dictionary<string, Plot> { ["S.A"] = new(), ["S.B"] = new() };
        vm.ChartViewModel.PlotResolver = key => plots.GetValueOrDefault(key);
        vm.ChartViewModel.AddSeries(new TraceChartSeries("A", "A", "", Colors.Blue, null,
            _xs, _ys, 0, 1, true, false, SourceId: "S"));
        vm.ChartViewModel.AddSeries(new TraceChartSeries("B", "B", "", Colors.Blue, null,
            _xs, _ys, 0, 1, false, false, SourceId: "S"));
        plots["S.A"].Axes.SetLimitsX(10, 20);
        plots["S.B"].Axes.SetLimitsX(30, 40);

        vm.IsXAxisSyncEnabled = false;
        vm.IsXAxisSyncEnabled = true;

        plots["S.A"].Axes.Bottom.Min.Should().Be(10);
        plots["S.B"].Axes.Bottom.Min.Should().Be(10);
        plots["S.B"].Axes.Bottom.Max.Should().Be(20);
    }
    [Fact]
    public async Task SaveSessionAsync_Aborts_When_Disposed_During_Snapshot()
    {
        var vm = NewVm();
        var gate = new TaskCompletionSource<TraceSessionBundleDto>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var saveCalls = 0;
        vm.SnapshotForTest = _ => gate.Task;
        vm.SaveForTest = (_, _) => saveCalls++;

        var save = vm.SaveSessionAsync(Path.Combine(Path.GetTempPath(), $"never-{Guid.NewGuid():N}.tmtrace"));
        vm.Dispose();
        gate.SetResult(new TraceSessionBundleDto());
        (await save).Should().BeFalse("快照返回后已 Dispose，不得进入写盘");

        saveCalls.Should().Be(0);
    }

    // v3.x (会话状态剥离 Task 3): Reset() 已删除——VM 改 transient 后窗口关闭即
    // 释放实例，无需手工清理窗口级状态。原 Reset_Clears_WatchedSignals_Collection /
    // Reset_Resets_Anchor_To_NaN / Reset_Clears_SamplingRows 用例随之删除。

    // ===== Task 4: Dispose 清理填充链路与 NM 排队回调 =====

    [Fact]
    public async Task Dispose_Cancels_Fill_And_Drops_Queued_Callbacks()
    {
        var vm = NewVm();
        var queue = new Queue<Action>();
        var refresh = 0;
        vm.FillEngineForTest.DispatchForTest = action =>
        {
            queue.Enqueue(action);
            return Task.CompletedTask;
        };
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.FillEngineForTest.BetweenBatchesForTest = () => gate.Task;

        var frames = Enumerable.Range(0, 5000)
            .Select(i => new ReplayFrame(
                Timestamp: i, Id: 0x100, Dlc: 1, Data: new byte[] { 0x01 },
                Flags: FrameFlags.None))
            .ToList();
        var signal = new Signal(
            "S", 0, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
            1.0, 0.0, 0, 255, "", Array.Empty<string>());
        var request = new FillRequest(
            "sig", frames, signal,
            new ProgressiveScatterSource(), 1.0)
        {
            RefreshCallback = () => refresh++,
        };
        vm.StartFillForTest("sig", request);

        // 先证明未 Dispose 时放行会执行一次 —— 否则后面的「零增长」是空转。
        await WaitUntilAsync(() => queue.Count > 0);
        queue.Dequeue().Invoke();
        refresh.Should().Be(1);

        queue.Enqueue(() => request.RefreshCallback());
        vm.Dispose();
        while (queue.Count > 0) queue.Dequeue().Invoke();
        refresh.Should().Be(1, "Dispose 后已排队的刷新回调不得再触碰视图");

        gate.SetResult();
        var settleDeadline = Environment.TickCount64 + 150;
        while (Environment.TickCount64 < settleDeadline)
            await Task.Delay(10);
        refresh.Should().Be(1);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition() && Environment.TickCount64 < deadline)
            await Task.Delay(10);
        condition().Should().BeTrue("条件在超时内未成立");
    }

    [Fact]
    public void Dispose_Drops_Queued_Nm_Dispatch()
    {
        var vm = NewVm();
        var queue = new Queue<Action>();
        vm.NmDispatchForTest = action =>
        {
            queue.Enqueue(action);
            return Task.CompletedTask;
        };

        vm.NmProfileFilesChangedForTest(["profile.json"]);
        queue.Count.Should().Be(1);

        // 先证明未 Dispose 时放行会真的启动分析。
        var before = vm.NmAnalysisRunCountForTest;
        queue.Dequeue().Invoke();
        vm.NmAnalysisRunCountForTest.Should().Be(before + 1);

        vm.NmProfileFilesChangedForTest(["profile.json"]);
        vm.Dispose();
        while (queue.Count > 0) queue.Dequeue().Invoke();

        vm.NmAnalysisRunCountForTest.Should().Be(before + 1,
            "Dispose 后已排队的 dispatcher 分支不得重启 NM 分析");
        vm.NmCtsForTest.Should().BeNull();
    }

    // ===== 换 DBC 后曲线必须重建（用户报告：换 DBC 后 N 有值但图不出现）=====

    /// <summary>
    /// 用户场景：先加载一份不含目标报文的 DBC → watch 行 N 有值但画不出曲线
    /// （PlotSignalFromTableRow 查不到报文时静默 return）。换到含该报文的 DBC 后，
    /// 已勾选的 watch 行必须自动重建曲线，而不是等用户再点一次勾选框。
    /// </summary>
    [Fact]
    public void DbcLoaded_Rebuilds_Series_For_Already_Plotted_Watch_Rows()
    {
        var registry = MakeFakeRegistry();
        var source = new TraceSource(
            "src-1", "src", "C:/fake.asc", Colors.Blue, new LineStyle());
        registry.Sources.Returns(new List<TraceSource> { source });
        var service = MakeFakeService();
        service.LoadedFrames.Returns(new List<ReplayFrame>
        {
            Frame(0x100, 1.0, 0x05, 0x00),
        });
        registry.GetService("src-1").Returns(service);

        var dbcService = new DbcService(NullLogger<DbcService>.Instance);
        // 初始 DBC 不含 0x100 → 画不出曲线。
        dbcService.SetCurrentForTests(DocWithSignals(
            id: 0x200, name: "OTHER",
            signals: new[]
            {
                new Signal("Other", 0, 8, ByteOrder.LittleEndian,
                    ValueType.Unsigned, 1.0, 0.0, 0, 255, "",
                    System.Array.Empty<string>()),
            }));

        var vm = new TraceViewerViewModel(
            MakeFakeSession(), registry, dbcService, MakeFakeLogger(), MakeFakeSessionLibrary());

        // watch 行先加进去（模拟会话恢复/手动添加），此时曲线建不出来。
        var row = new WatchedSignalRow("0x100", "M_RPM", "RPM", "rpm");
        vm.WatchedSignals.Add(row);
        vm.ChartViewModel.Series.Should().BeEmpty("初始 DBC 没有 0x100，建不出曲线");

        // 换到含 0x100 的 DBC —— 应自动重建曲线。
        dbcService.AdoptForWorkspace(DocWithRpmSignal());

        vm.ChartViewModel.Series.Should().ContainSingle(
            "换 DBC 后已勾选的 watch 行必须自动重建曲线");
        vm.ChartViewModel.Series[0].SignalKey.Should().Be("0x100.RPM");
    }

    /// <summary>
    /// 换 DBC 后 <see cref="WatchedSignalRow.Signal"/> 必须换成新 DBC 的信号引用。
    /// <c>_signalByKey</c> 缓存是永久的（ContainsKey 直接 continue），不显式刷新
    /// 就会一直钉着旧 DBC 的 Signal（或 null），导致锚点解码读到过期定义。
    /// </summary>
    [Fact]
    public void DbcLoaded_Refreshes_Row_Signal_Reference_To_New_Dbc()
    {
        var registry = MakeFakeRegistry();
        var dbcService = new DbcService(NullLogger<DbcService>.Instance);
        var oldDbc = DocWithSignals(
            id: 0x100, name: "M_RPM",
            signals: new[]
            {
                new Signal("RPM", 0, 16, ByteOrder.LittleEndian,
                    ValueType.Unsigned, 1.0, 0.0, 0, 1000, "rpm",
                    System.Array.Empty<string>()),
            });
        dbcService.SetCurrentForTests(oldDbc);

        var vm = new TraceViewerViewModel(
            MakeFakeSession(), registry, dbcService, MakeFakeLogger(), MakeFakeSessionLibrary());

        var row = new WatchedSignalRow("0x100", "M_RPM", "RPM", "rpm");
        vm.WatchedSignals.Add(row);
        var oldSignal = row.Signal;
        oldSignal.Should().NotBeNull("初次加入时 DBC 已含该报文");

        // 新 DBC 同名信号但单位不同 —— 用来区分是不是真的换成了新引用。
        dbcService.AdoptForWorkspace(DocWithSignals(
            id: 0x100, name: "M_RPM",
            signals: new[]
            {
                new Signal("RPM", 0, 16, ByteOrder.LittleEndian,
                    ValueType.Unsigned, 2.0, 0.0, 0, 2000, "rpm2",
                    System.Array.Empty<string>()),
            }));

        row.Signal.Should().NotBeNull();
        row.Signal!.Unit.Should().Be("rpm2",
            "换 DBC 后 row.Signal 必须指向新 DBC 的信号，不能钉住旧引用");
        row.Signal.Factor.Should().Be(2.0);
    }

    /// <summary>
    /// 绘图因当前 DBC 缺少报文/信号定义而无法进行时，必须给出用户可见的原因。
    /// N 列只按 CAN ID 数帧，不需要 DBC 定义；绘图必须有——两条口径不同，
    /// 静默 return 会让用户看到「勾着、N 有值、没图」却无从判断。
    /// </summary>
    [Fact]
    public void Plot_Signal_Missing_From_Dbc_Reports_Visible_Status()
    {
        var registry = MakeFakeRegistry();
        var dbcService = new DbcService(NullLogger<DbcService>.Instance);
        // DBC 只含 0x200，watch 的是 0x100 → 查不到报文。
        dbcService.SetCurrentForTests(DocWithSignals(
            id: 0x200, name: "OTHER",
            signals: new[]
            {
                new Signal("Other", 0, 8, ByteOrder.LittleEndian,
                    ValueType.Unsigned, 1.0, 0.0, 0, 255, "",
                    System.Array.Empty<string>()),
            }));

        var vm = new TraceViewerViewModel(
            MakeFakeSession(), registry, dbcService, MakeFakeLogger(), MakeFakeSessionLibrary());

        var row = new WatchedSignalRow("0x100", "M_RPM", "RPM", "rpm");
        vm.WatchedSignals.Add(row);
        vm.SetPlotOptIn(row, optIn: true);

        vm.ChartViewModel.Series.Should().BeEmpty("DBC 里没有 0x100，画不出来");
        vm.StatusMessage.Should().Contain("不在当前 DBC",
            "画不出来时必须明确告知原因，不能静默失败");
    }

    /// <summary>
    /// 换 DBC 且同名信号的定义变了（factor/单位不同）时，已有曲线必须按新定义重建。
    /// series 是不可变 record，Signal 值在构建时捕获；不重建的话图上永远是旧 factor
    /// 算出的数值与旧单位。
    /// </summary>
    [Fact]
    public void DbcLoaded_Rebuilds_Existing_Series_When_Signal_Definition_Changes()
    {
        var registry = MakeFakeRegistry();
        var source = new TraceSource("src-1", "src", "C:/fake.asc", Colors.Blue, new LineStyle());
        registry.Sources.Returns(new List<TraceSource> { source });
        var service = MakeFakeService();
        service.LoadedFrames.Returns(new List<ReplayFrame> { Frame(0x100, 1.0, 0x0A, 0x00) });
        registry.GetService("src-1").Returns(service);

        var dbcService = new DbcService(NullLogger<DbcService>.Instance);
        dbcService.SetCurrentForTests(DocWithSignals(
            id: 0x100, name: "M_RPM",
            signals: new[]
            {
                new Signal("RPM", 0, 16, ByteOrder.LittleEndian,
                    ValueType.Unsigned, 1.0, 0.0, 0, 1000, "rpm",
                    System.Array.Empty<string>()),
            }));

        var vm = new TraceViewerViewModel(
            MakeFakeSession(), registry, dbcService, MakeFakeLogger(), MakeFakeSessionLibrary());
        var row = new WatchedSignalRow("0x100", "M_RPM", "RPM", "rpm");
        vm.WatchedSignals.Add(row);
        vm.SetPlotOptIn(row, optIn: true);
        vm.ChartViewModel.Series.Should().ContainSingle();
        vm.ChartViewModel.Series[0].Unit.Should().Be("rpm");

        // 新 DBC：同名信号 factor=0.1、单位改成 V。
        dbcService.AdoptForWorkspace(DocWithSignals(
            id: 0x100, name: "M_RPM",
            signals: new[]
            {
                new Signal("RPM", 0, 16, ByteOrder.LittleEndian,
                    ValueType.Unsigned, 0.1, 0.0, 0, 1000, "V",
                    System.Array.Empty<string>()),
            }));

        vm.ChartViewModel.Series.Should().ContainSingle("定义变了要重建，但不能画出两条");
        vm.ChartViewModel.Series[0].Unit.Should().Be("V",
            "已有曲线必须换成新 DBC 的信号定义，不能停在旧 factor/单位");
        vm.ChartViewModel.Series[0].Signal!.Factor.Should().Be(0.1);
    }

    /// <summary>
    /// 打开 .tmtrace 会话：DBC 先加载、watch 行后恢复，恢复出的行默认 IsPlotted=true
    /// 却没有任何绘图调用。必须由 OnSessionRestored 补建，否则就是用户报的
    /// 「勾着、N≠0、没图」。
    /// </summary>
    [Fact]
    public void SessionRestored_Rebuilds_Series_For_Restored_Watch_Rows()
    {
        var registry = MakeFakeRegistry();
        var source = new TraceSource("src-1", "src", "C:/fake.asc", Colors.Blue, new LineStyle());
        registry.Sources.Returns(new List<TraceSource> { source });
        var service = MakeFakeService();
        service.LoadedFrames.Returns(new List<ReplayFrame> { Frame(0x100, 1.0, 0x0A, 0x00) });
        registry.GetService("src-1").Returns(service);

        var session = MakeFakeSession();
        var dbcService = new DbcService(NullLogger<DbcService>.Instance);
        dbcService.SetCurrentForTests(DocWithRpmSignal());

        var vm = new TraceViewerViewModel(
            session, registry, dbcService, MakeFakeLogger(), MakeFakeSessionLibrary());

        // 模拟 OpenSessionAsync 的恢复顺序：行直接 Add 进集合（不经 AddToWatch，
        // 所以既没有 Signal 绑定也没有绘图）。
        session.WatchedSignals.Add(new WatchedSignalRow("0x100", "M_RPM", "RPM", "rpm"));
        vm.ChartViewModel.Series.Should().BeEmpty("恢复路径不自动绘图——这正是缺口");

        // 恢复完成事件（TraceSessionService 在行恢复后触发）。
        session.SessionRestored += Raise.Event<Action>();

        vm.ChartViewModel.Series.Should().ContainSingle(
            "会话恢复后必须为已勾选的行补建曲线");
        vm.ChartViewModel.Series[0].SignalKey.Should().Be("0x100.RPM");
    }

    // ===== 曲线标题用报文名，不用裸 CAN ID =====

    /// <summary>
    /// 曲线标题是用户读的东西：<c>源.报文名.信号</c> 比 <c>源.0x1C0256F4.信号</c>
    /// 可读。与 <c>NmDisplayName.Of</c> 同一条约定——名字优先，CAN ID 唯一且
    /// 稳定，保留在监视列表的小字里。
    /// </summary>
    [Fact]
    public void Chart_Series_DisplayName_Uses_Message_Name()
    {
        var registry = MakeFakeRegistry();
        var source = new TraceSource("src-1", "trace1", "C:/fake.asc", Colors.Blue, new LineStyle());
        registry.Sources.Returns(new List<TraceSource> { source });
        var service = MakeFakeService();
        service.LoadedFrames.Returns(new List<ReplayFrame> { Frame(0x100, 1.0, 0x05, 0x00) });
        registry.GetService("src-1").Returns(service);

        var dbcService = new DbcService(NullLogger<DbcService>.Instance);
        dbcService.SetCurrentForTests(DocWithRpmSignal());

        var vm = new TraceViewerViewModel(
            MakeFakeSession(), registry, dbcService, MakeFakeLogger(), MakeFakeSessionLibrary());
        var row = new WatchedSignalRow("0x100", "M_RPM", "RPM", "rpm");
        vm.WatchedSignals.Add(row);
        vm.SetPlotOptIn(row, optIn: true);

        vm.ChartViewModel.Series.Should().ContainSingle();
        vm.ChartViewModel.Series[0].DisplayName.Should().Be("trace1.M_RPM.RPM",
            "曲线标题必须显示报文名，用户才认得出这是哪条报文");
    }

    /// <summary>
    /// 报文名缺失（legacy / 手工构造的 series）时退化成裸 CAN ID ——
    /// 与 NmDisplayName 一致，不渲染空占位段。
    /// </summary>
    [Fact]
    public void Chart_DisplayName_Falls_Back_To_CanId_When_MessageName_Empty()
    {
        TraceViewerViewModel.BuildChartDisplayName("trace1", "0x100", "RPM", "")
            .Should().Be("trace1.0x100.RPM",
                "没有报文名时退化成裸 CAN ID，不渲染空占位段");

        TraceViewerViewModel.BuildChartDisplayName("trace1", "0x100", "RPM", "M_RPM")
            .Should().Be("trace1.M_RPM.RPM");
    }
}

