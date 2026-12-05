using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ScottPlot;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using Xunit;
using SerilogNullLogger = Serilog.Core.Logger;

namespace PeakCan.Host.App.Tests.Services.Trace;

/// <summary>
/// v3.6.0 MINOR T2: pins the six core behaviors of
/// <see cref="TraceSessionAutoSaver"/>:
/// <list type="number">
/// <item>happy-path save writes to the auto-save location;</item>
/// <item>empty session short-circuits with <c>false</c> (no write);</item>
/// <item>missing file → <see cref="AutoLoadResult.None"/>;</item>
/// <item>round-trip loads the same DTO that was written;</item>
/// <item>"No" persists the <see cref="AutoSavePrefs.NeverRestore"/>
/// flag and skips apply;</item>
/// <item>a subsequent call when <c>NeverRestore=true</c> suppresses
/// the prompt entirely.</item>
/// </list>
/// v3.x (会话状态剥离 Task 4): auto-saver 改直连 <see cref="ITraceSessionService"/>，
/// 测试替身换成 service 替身（断言 BuildSnapshot / OpenSessionAsync 被调）。
/// Each test uses a per-test temp directory under
/// <see cref="Path.GetTempPath"/> so parallel test execution is safe.
/// </summary>
public sealed class TraceSessionAutoSaverTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<string> _files = new();

    public TraceSessionAutoSaverTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"autosave-{Guid.NewGuid():N}");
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

    private string NewAutoSavePath() =>
        Track(Path.Combine(_tempDir, $"auto-{Guid.NewGuid():N}.tmtrace"));

    private string Track(string p) { _files.Add(p); return p; }

    // v3.x (会话状态剥离 Task 4): 构造 ITraceSessionService 替身。HasContent 由
    // src 是否为空决定；BuildSnapshot 返回含该 src 的 bundle（DisplayName / Path /
    // 颜色字节与真实序列化形状一致，供 round-trip 断言）。
    private static ITraceSessionService MakeSessionWith(TraceSource? src)
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        if (src is null)
        {
            session.HasContent.Returns(false);
        }
        else
        {
            session.HasContent.Returns(true);
            session.BuildSnapshot().Returns(new TraceSessionBundleDto
            {
                Sources = new List<BundleSourceDto>
                {
                    new()
                    {
                        SourceId = src.SourceId,
                        DisplayName = src.DisplayName,
                        Path = src.Path,
                        ColorA = src.Color.A,
                        ColorR = src.Color.R,
                        ColorG = src.Color.G,
                        ColorB = src.Color.B,
                        StrokeStyle = src.StrokeStyle.ToString() ?? "",
                    },
                },
            });
        }
        return session;
    }

    private static TraceSessionLibrary MakeLib(string path) =>
        new TraceSessionLibrary(path, NullLogger<TraceSessionLibrary>.Instance);

    private static TraceSessionAutoSaver MakeSaver(
        string autoSavePath,
        ITraceSessionService session,
        IAutoSavePrefsStore prefs,
        IMessageBoxPrompt prompt,
        IWorkspaceRestoreGate? gate = null)
    {
        var library = MakeLib(autoSavePath);
        return new TraceSessionAutoSaver(
            session, library, prefs, prompt,
            NullLogger<TraceSessionAutoSaver>.Instance,
            autoSavePath, gate);
    }

    // InMemoryPrefsStore now lives in its own file (Services/Trace/InMemoryPrefsStore.cs,
    // v3.7.0 PATCH). The factory and tests below reference it by bare name
    // (same namespace).

    [Fact]
    public async Task TrySaveAutoSnapshotAsync_WritesToAppDataLocation()
    {
        // Arrange
        var path = NewAutoSavePath();
        var src = new TraceSource("src1", "highway", @"C:/r.asc", Colors.Red, new LineStyle());
        var session = MakeSessionWith(src);
        var prefs = new InMemoryPrefsStore();
        var prompt = Substitute.For<IMessageBoxPrompt>();
        var sut = MakeSaver(path, session, prefs, prompt);

        // Act
        var wrote = await sut.TrySaveAutoSnapshotAsync(CancellationToken.None);

        // Assert
        wrote.Should().BeTrue();
        File.Exists(path).Should().BeTrue("the auto-save file must exist after a successful write");
        var loaded = MakeLib(path).Load(path);
        loaded.Should().NotBeNull();
        loaded!.Sources.Should().HaveCount(1);
        loaded.Sources[0].DisplayName.Should().Be("highway");
        // v3.x Task 4: 快照直接取自 service。
        session.Received(1).BuildSnapshot();
    }

    [Fact]
    public async Task TrySaveAutoSnapshotAsync_WithNoSources_ReturnsFalse()
    {
        // Arrange — empty service (no content).
        var path = NewAutoSavePath();
        var session = MakeSessionWith(src: null);
        var prefs = new InMemoryPrefsStore();
        var prompt = Substitute.For<IMessageBoxPrompt>();
        var sut = MakeSaver(path, session, prefs, prompt);

        // Act
        var wrote = await sut.TrySaveAutoSnapshotAsync(CancellationToken.None);

        // Assert
        wrote.Should().BeFalse("an empty session has nothing worth persisting");
        File.Exists(path).Should().BeFalse("we must NOT create a zero-source file");
        session.DidNotReceive().BuildSnapshot();
    }

    [Fact]
    public async Task TryLoadAutoSnapshotAsync_ReturnsNullWhenFileMissing()
    {
        // Arrange — path does not exist on disk.
        var path = NewAutoSavePath();
        var session = MakeSessionWith(src: null);
        var prefs = new InMemoryPrefsStore();
        var prompt = Substitute.For<IMessageBoxPrompt>();
        var sut = MakeSaver(path, session, prefs, prompt);

        // Act
        var result = await sut.TryLoadAutoSnapshotAsync(CancellationToken.None);

        // Assert
        result.Dto.Should().BeNull();
        result.SourceFile.Should().BeEmpty();
        result.Should().Be(AutoLoadResult.None);
    }

    [Fact]
    public async Task TryLoadAutoSnapshotAsync_RoundTripsDtoFromService()
    {
        // Arrange — write a bundle via the saver, then load it back.
        var path = NewAutoSavePath();
        var src = new TraceSource(
            "srcA", "drive_downtown", @"C:/rec.asc",
            new Color(0x12, 0x34, 0x56, 255), new LineStyle());
        var session = MakeSessionWith(src);
        var prefs = new InMemoryPrefsStore();
        var prompt = Substitute.For<IMessageBoxPrompt>();
        var sut = MakeSaver(path, session, prefs, prompt);
        (await sut.TrySaveAutoSnapshotAsync(CancellationToken.None)).Should().BeTrue();

        // Act
        var result = await sut.TryLoadAutoSnapshotAsync(CancellationToken.None);

        // Assert
        result.Dto.Should().NotBeNull();
        result.SourceFile.Should().Be(path);
        result.SavedAt.Should().NotBe(DateTimeOffset.MinValue);
        result.Dto!.Sources.Should().HaveCount(1);
        var loadedSource = result.Dto.Sources[0];
        loadedSource.DisplayName.Should().Be("drive_downtown");
        loadedSource.Path.Should().Be(@"C:/rec.asc");
        loadedSource.ColorA.Should().Be(255);
        loadedSource.ColorR.Should().Be(0x12);
        loadedSource.ColorG.Should().Be(0x34);
        loadedSource.ColorB.Should().Be(0x56);
        session.Received(1).BuildSnapshot();
    }

    [Fact]
    public async Task ApplyAutoSnapshotAsync_UserSaysNo_PersistsNeverRestoreFlag()
    {
        // Arrange — bundle exists; user answers No.
        var path = NewAutoSavePath();
        var src = new TraceSource("src1", "trip", @"C:/t.asc", Colors.Green, new LineStyle());
        var session = MakeSessionWith(src);
        var prefs = new InMemoryPrefsStore();
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.ShowAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>())
            .Returns(MessageBoxResult.No);
        var sut = MakeSaver(path, session, prefs, prompt);
        // 先落盘一个 bundle，Apply 才能加载它。
        (await sut.TrySaveAutoSnapshotAsync(CancellationToken.None)).Should().BeTrue();

        // Act
        var outcome = await sut.ApplyAutoSnapshotAsync(session, CancellationToken.None);

        // Assert
        outcome.Applied.Should().BeFalse();
        outcome.PromptShown.Should().BeTrue();
        outcome.Answer.Should().Be(RestoreAnswer.No);
        prefs.Current.NeverRestore.Should().BeTrue(
            "user said No → opt-out flag persists so we never prompt again");
    }

    [Fact]
    public async Task ApplyAutoSnapshotAsync_AfterNeverRestore_NoPrompt()
    {
        // Arrange — prefs already say NeverRestore=true. Bundle on disk
        // exists, but the prompt must be suppressed.
        var path = NewAutoSavePath();
        var src = new TraceSource("src1", "trip", @"C:/t.asc", Colors.Green, new LineStyle());
        var session = MakeSessionWith(src);
        var prefs = new InMemoryPrefsStore { Current = new AutoSavePrefs(NeverRestore: true) };
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.ShowAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>())
            .Returns(MessageBoxResult.Yes);
        var sut = MakeSaver(path, session, prefs, prompt);
        (await sut.TrySaveAutoSnapshotAsync(CancellationToken.None)).Should().BeTrue();

        // Act
        var outcome = await sut.ApplyAutoSnapshotAsync(session, CancellationToken.None);

        // Assert
        outcome.Applied.Should().BeFalse();
        outcome.PromptShown.Should().BeFalse();
        outcome.Answer.Should().Be(RestoreAnswer.NeverRestore);
        await prompt.DidNotReceiveWithAnyArgs().ShowAsync(default!, default!, default);
    }

    // ---------- 9c Task 17：启动门闩与 Suppressed 语义（§6.4） ----------

    [Fact]
    public async Task OpenWorkspace_Startup_Does_Not_Invoke_Trace_AutoSaver()
    {
        // Ruling P31：驱动 App.OnStartup 实际调用的生产 seam。Applied 时只允许
        // completeStartup，两条旧 AutoSaver 委托都不得调用（删 skip 分支即红）。
        var completeCalls = 0;
        var traceCalls = 0;
        var replayCalls = 0;
        await App.RunStartupRecoveryAsync(
            WorkspaceStartupOutcome.Applied,
            () =>
            {
                completeCalls++;
                return Task.FromResult(new WorkspaceStartupCompletion(
                    WorkspaceStartupOutcome.Applied, Complete: true, [], null));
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

        completeCalls.Should().Be(1, "Applied 必须先完成启动续体");
        traceCalls.Should().Be(0, "Applied 时 App 不得调用 Trace AutoSaver");
        replayCalls.Should().Be(0, "Applied 时 App 不得调用 Replay AutoSaver");

        // 启动文档存在（Applied）：门闩在 S1 已关；即使有防御性调用也必须被抑制。
        var gate = new WorkspaceRestoreGate();
        var src = new TraceSource(
            "src-old", "old-trace-snapshot", @"C:/snapshot/old.asc", Colors.Blue, new LineStyle());
        var session = MakeSessionWith(src);
        var prefs = new InMemoryPrefsStore();
        var prompt = new WorkspaceRestoreGateTests.TestPrompt { Result = MessageBoxResult.Yes };
        var sut = MakeSaver(NewAutoSavePath(), session, prefs, prompt, gate);
        (await sut.TrySaveAutoSnapshotAsync(CancellationToken.None)).Should().BeTrue();
        gate.Close();

        App.ShouldSkipStartupAutoSavers(WorkspaceStartupOutcome.Applied).Should().BeTrue(
            "Applied 启动文档必须让 App 跳过旧 AutoSaver");

        var outcome = await sut.ApplyAutoSnapshotAsync(session, CancellationToken.None);

        outcome.Answer.Should().Be(RestoreAnswer.Suppressed);
        outcome.Applied.Should().BeFalse();
        prompt.Calls.Should().Be(0);
        prefs.SaveCount.Should().Be(0);
        await session.DidNotReceive().OpenSessionAsync(Arg.Any<string>());

        // 独立 NormalStartup fixture 正对照：门闩未关时仍必须提示并应用。
        var normalGate = new WorkspaceRestoreGate();
        var normalSession = MakeSessionWith(new TraceSource(
            "src-new", "new-trace-snapshot", @"C:/snapshot/new.asc", Colors.Red, new LineStyle()));
        var normalPrefs = new InMemoryPrefsStore();
        var normalPrompt = new WorkspaceRestoreGateTests.TestPrompt { Result = MessageBoxResult.Yes };
        var normal = MakeSaver(
            NewAutoSavePath(), normalSession, normalPrefs, normalPrompt, normalGate);
        (await normal.TrySaveAutoSnapshotAsync(CancellationToken.None)).Should().BeTrue();
        App.ShouldSkipStartupAutoSavers(WorkspaceStartupOutcome.None).Should().BeFalse(
            "NormalStartup 必须继续走旧 AutoSaver");

        var normalOutcome = await normal.ApplyAutoSnapshotAsync(
            normalSession, CancellationToken.None);

        normalOutcome.Answer.Should().Be(RestoreAnswer.Yes);
        normalOutcome.Applied.Should().BeTrue();
        normalPrompt.Calls.Should().Be(1);
        await normalSession.Received(1).OpenSessionAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task PromptYes_ClosedBeforeApply_NoApply()
    {
        // P32：用读计数的 DeferredCloseGate 把第一次关门读放在 pre-apply 检查；
        // 正常流程 post-prompt 读仍报 open，pre-apply 读关门并拒绝。
        // 删除任一检查点（post-prompt 或 pre-apply）都会让 apply 发生而变红。
        var deferredGate = new WorkspaceRestoreGateTests.DeferredCloseGate();
        var src = new TraceSource("src1", "gate-yes", @"C:/gate-yes.asc", Colors.Green, new LineStyle());
        var session = MakeSessionWith(src);
        var prefs = new InMemoryPrefsStore();
        var prompt = new WorkspaceRestoreGateTests.TestPrompt
        {
            Result = MessageBoxResult.Yes,
            OnShow = deferredGate.Arm,
        };
        var sut = MakeSaver(NewAutoSavePath(), session, prefs, prompt, deferredGate);
        (await sut.TrySaveAutoSnapshotAsync(CancellationToken.None)).Should().BeTrue();

        var outcome = await sut.ApplyAutoSnapshotAsync(session, CancellationToken.None);

        outcome.Answer.Should().Be(RestoreAnswer.Suppressed);
        outcome.Applied.Should().BeFalse();
        prompt.Calls.Should().Be(1, "提示已经发生，但 apply 不得发生");
        prefs.SaveCount.Should().Be(0, "Suppressed 不得写 preferences");
        await session.DidNotReceive().OpenSessionAsync(Arg.Any<string>());
    }

    [Fact]
    public async Task PromptNo_ClosedBeforePrefsSave_NeverRestoreUnchanged()
    {
        // prompt 已返回 No、prefs.Save 之前关门：post-prompt 检查通过，
        // pre-save 检查必须拒绝写入 NeverRestore。
        var deferredGate = new WorkspaceRestoreGateTests.DeferredCloseGate();
        var src = new TraceSource("src1", "gate-no", @"C:/gate-no.asc", Colors.Green, new LineStyle());
        var session = MakeSessionWith(src);
        var prefs = new InMemoryPrefsStore();
        var prompt = new WorkspaceRestoreGateTests.TestPrompt
        {
            Result = MessageBoxResult.No,
            OnShow = deferredGate.Arm,
        };
        var sut = MakeSaver(NewAutoSavePath(), session, prefs, prompt, deferredGate);
        (await sut.TrySaveAutoSnapshotAsync(CancellationToken.None)).Should().BeTrue();
        var savesBefore = prefs.SaveCount;

        var outcome = await sut.ApplyAutoSnapshotAsync(session, CancellationToken.None);

        outcome.Answer.Should().Be(RestoreAnswer.Suppressed);
        prefs.SaveCount.Should().Be(savesBefore, "Suppressed 不得写 preferences");
        prefs.Current.NeverRestore.Should().BeFalse();
        prompt.Calls.Should().Be(1);
    }

    [Fact]
    public async Task ClosedAtEntry_SuppressesWithoutPrompt()
    {
        var gate = new WorkspaceRestoreGate();
        gate.Close();
        var src = new TraceSource("src1", "gate-entry", @"C:/gate-entry.asc", Colors.Green, new LineStyle());
        var session = MakeSessionWith(src);
        var prefs = new InMemoryPrefsStore();
        var prompt = new WorkspaceRestoreGateTests.TestPrompt { Result = MessageBoxResult.Yes };
        var sut = MakeSaver(NewAutoSavePath(), session, prefs, prompt, gate);
        (await sut.TrySaveAutoSnapshotAsync(CancellationToken.None)).Should().BeTrue();

        var outcome = await sut.ApplyAutoSnapshotAsync(session, CancellationToken.None);

        outcome.Answer.Should().Be(RestoreAnswer.Suppressed);
        prompt.Calls.Should().Be(0, "入口即关门时不得提示");
        prefs.SaveCount.Should().Be(0);
        await session.DidNotReceive().OpenSessionAsync(Arg.Any<string>());
    }
}
