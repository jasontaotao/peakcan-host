using System.IO;
using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Services;

namespace PeakCan.Host.App.Tests.Services.Trace;

/// <summary>
/// v3.7.0 MINOR Chunk 3: tests for <see cref="ReplaySessionAutoSaver"/>.
/// Mirrors <see cref="TraceSessionAutoSaverTests"/> shape (6 tests)
/// but with a <see cref="ReplayViewModel"/> stub instead of Trace.
/// </summary>
public sealed class ReplaySessionAutoSaverTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<string> _files = new();

    public ReplaySessionAutoSaverTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"replay-autosave-{Guid.NewGuid():N}");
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
        GC.SuppressFinalize(this);
    }

    private string NewAutoSavePath() =>
        Track(Path.Combine(_tempDir, $"replay-{Guid.NewGuid():N}.tmtrace"));

    private string Track(string p) { _files.Add(p); return p; }

    private (ReplaySessionAutoSaver Saver, IReplayViewModelProvider Provider, ReplayViewModel Vm)
        MakeSaver(string path, IAutoSavePrefsStore prefs, IMessageBoxPrompt prompt,
            IWorkspaceRestoreGate? gate = null)
    {
        var library = new TraceSessionLibrary(path, NullLogger<TraceSessionLibrary>.Instance);
        var vm = new ReplayViewModel(
            Substitute.For<IReplayService>(),
            Substitute.For<IFileDialogService>(),
            Substitute.For<IAscContentHasher>(),
            Substitute.For<IAscLocator>(),
            library,
            new RecentSessionsService(NullLogger<RecentSessionsService>.Instance,
                Path.Combine(_tempDir, $"recent-{Guid.NewGuid():N}.json")));
        // Pre-set LoadedFilePath so the saver's early-out is skipped.
        typeof(ReplayViewModel).GetProperty("LoadedFilePath")!
            .SetValue(vm, @"C:/replay.asc");
        var provider = Substitute.For<IReplayViewModelProvider>();
        provider.GetCurrent().Returns(vm);
        return (new ReplaySessionAutoSaver(
            provider, library, prefs, prompt,
            NullLogger<ReplaySessionAutoSaver>.Instance, path, gate),
            provider, vm);
    }

    private (ReplaySessionAutoSaver Saver, IReplayViewModelProvider Provider, ReplayViewModel Vm)
        MakeSaver(string path) =>
        MakeSaver(path, new InMemoryPrefsStore(), Substitute.For<IMessageBoxPrompt>());

    [Fact]
    public async Task TrySaveAutoSnapshotAsync_WritesToAppDataLocation()
    {
        // arrange
        var path = NewAutoSavePath();
        var (saver, _, _) = MakeSaver(path);

        // act
        var wrote = await saver.TrySaveAutoSnapshotAsync(CancellationToken.None);

        // assert
        wrote.Should().BeTrue();
        File.Exists(path).Should().BeTrue();
    }

    [Fact]
    public async Task TrySaveAutoSnapshotAsync_NoLoadedFile_ReturnsFalse()
    {
        // arrange — VM has no LoadedFilePath (the make-saver sets it; reset here)
        var path = NewAutoSavePath();
        var (saver, _, vm) = MakeSaver(path);
        typeof(ReplayViewModel).GetProperty("LoadedFilePath")!
            .SetValue(vm, null);

        // act
        var wrote = await saver.TrySaveAutoSnapshotAsync(CancellationToken.None);

        // assert
        wrote.Should().BeFalse();
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public async Task TryLoadAutoSnapshotAsync_ReturnsNullWhenFileMissing()
    {
        // arrange — saver constructed with a path that does not exist
        var missingPath = Path.Combine(_tempDir, "never-created.tmtrace");
        var library = new TraceSessionLibrary(missingPath, NullLogger<TraceSessionLibrary>.Instance);
        var provider = Substitute.For<IReplayViewModelProvider>();
        var saver = new ReplaySessionAutoSaver(
            provider, library,
            new InMemoryPrefsStore(),
            Substitute.For<IMessageBoxPrompt>(),
            NullLogger<ReplaySessionAutoSaver>.Instance, missingPath);

        // act
        var result = await saver.TryLoadAutoSnapshotAsync(CancellationToken.None);

        // assert
        result.Dto.Should().BeNull();
    }

    [Fact]
    public async Task TryLoadAutoSnapshotAsync_RoundTripsDtoFromVm()
    {
        // arrange — save + reload
        var path = NewAutoSavePath();
        var (saver, _, _) = MakeSaver(path);
        await saver.TrySaveAutoSnapshotAsync(CancellationToken.None);

        // act
        var loaded = await saver.TryLoadAutoSnapshotAsync(CancellationToken.None);

        // assert
        loaded.Dto.Should().NotBeNull();
        loaded.Dto!.Sources.Should().HaveCount(1);
        loaded.Dto.Sources[0].Path.Should().Be(@"C:/replay.asc");
    }

    [Fact]
    public async Task ApplyAutoSnapshotAsync_UserSaysNo_PersistsNeverRestoreFlag()
    {
        // Arrange — bundle exists; user answers No.
        var path = NewAutoSavePath();
        var prefs = new InMemoryPrefsStore();
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.ShowAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>())
            .Returns(MessageBoxResult.No);
        var (saver, _, vm) = MakeSaver(path, prefs, prompt);
        (await saver.TrySaveAutoSnapshotAsync(CancellationToken.None)).Should().BeTrue();

        // Act
        var outcome = await saver.ApplyAutoSnapshotAsync(vm, CancellationToken.None);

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
        // Arrange — prefs already say NeverRestore=true; bundle exists but
        // the prompt must be suppressed.
        var path = NewAutoSavePath();
        var prefs = new InMemoryPrefsStore { Current = new AutoSavePrefs(NeverRestore: true) };
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.ShowAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<Window?>())
            .Returns(MessageBoxResult.Yes);
        var (saver, _, vm) = MakeSaver(path, prefs, prompt);
        (await saver.TrySaveAutoSnapshotAsync(CancellationToken.None)).Should().BeTrue();

        // Act
        var outcome = await saver.ApplyAutoSnapshotAsync(vm, CancellationToken.None);

        // Assert
        outcome.Applied.Should().BeFalse();
        outcome.PromptShown.Should().BeFalse();
        outcome.Answer.Should().Be(RestoreAnswer.NeverRestore);
        await prompt.DidNotReceiveWithAnyArgs().ShowAsync(default!, default!, default);
    }

    // ---------- 9c Task 17：启动门闩与 Suppressed 语义（§6.4） ----------

    [Fact]
    public async Task OpenWorkspace_Startup_Does_Not_Invoke_Replay_AutoSaver()
    {
        // 启动文档存在（Applied）：门闩在 S1 已关；App 跳过旧 AutoSaver。
        var gate = new WorkspaceRestoreGate();
        var prefs = new InMemoryPrefsStore();
        var prompt = new WorkspaceRestoreGateTests.TestPrompt { Result = MessageBoxResult.Yes };
        var (saver, _, vm) = MakeSaver(NewAutoSavePath(), prefs, prompt, gate);
        (await saver.TrySaveAutoSnapshotAsync(CancellationToken.None)).Should().BeTrue();
        gate.Close();

        App.ShouldSkipStartupAutoSavers(WorkspaceStartupOutcome.Applied).Should().BeTrue(
            "Applied 启动文档必须让 App 跳过旧 AutoSaver");

        var outcome = await saver.ApplyAutoSnapshotAsync(vm, CancellationToken.None);

        outcome.Answer.Should().Be(RestoreAnswer.Suppressed);
        outcome.Applied.Should().BeFalse();
        prompt.Calls.Should().Be(0);
        prefs.SaveCount.Should().Be(0);

        // 独立 NormalStartup fixture 正对照：门闩未关时仍必须提示并应用。
        var normalGate = new WorkspaceRestoreGate();
        var normalPrefs = new InMemoryPrefsStore();
        var normalPrompt = new WorkspaceRestoreGateTests.TestPrompt { Result = MessageBoxResult.Yes };
        var (normal, _, normalVm) = MakeSaver(
            NewAutoSavePath(), normalPrefs, normalPrompt, normalGate);
        (await normal.TrySaveAutoSnapshotAsync(CancellationToken.None)).Should().BeTrue();
        App.ShouldSkipStartupAutoSavers(WorkspaceStartupOutcome.None).Should().BeFalse();

        var normalOutcome = await normal.ApplyAutoSnapshotAsync(
            normalVm, CancellationToken.None);

        normalOutcome.Answer.Should().Be(RestoreAnswer.Yes);
        normalOutcome.Applied.Should().BeTrue();
        normalPrompt.Calls.Should().Be(1);
    }

    [Fact]
    public async Task PromptYes_ClosedBeforeApply_NoApply()
    {
        // P30：prompt 返回 Yes 之前关门——验证「prompt 后、apply 前」检查点。
        var gate = new WorkspaceRestoreGate();
        var prefs = new InMemoryPrefsStore();
        var prompt = new WorkspaceRestoreGateTests.TestPrompt
        {
            Result = MessageBoxResult.Yes,
            OnShow = gate.Close,
        };
        var (saver, _, vm) = MakeSaver(NewAutoSavePath(), prefs, prompt, gate);
        (await saver.TrySaveAutoSnapshotAsync(CancellationToken.None)).Should().BeTrue();

        var outcome = await saver.ApplyAutoSnapshotAsync(vm, CancellationToken.None);

        outcome.Answer.Should().Be(RestoreAnswer.Suppressed);
        outcome.Applied.Should().BeFalse();
        prompt.Calls.Should().Be(1, "提示已经发生，但 apply 不得发生");
        prefs.SaveCount.Should().Be(0, "Suppressed 不得写 preferences");
    }

    [Fact]
    public async Task PromptNo_ClosedBeforePrefsSave_NeverRestoreUnchanged()
    {
        // prompt 已返回 No、prefs.Save 之前关门：post-prompt 检查通过，
        // pre-save 检查必须拒绝写入 NeverRestore。
        var deferredGate = new WorkspaceRestoreGateTests.DeferredCloseGate();
        var prefs = new InMemoryPrefsStore();
        var prompt = new WorkspaceRestoreGateTests.TestPrompt
        {
            Result = MessageBoxResult.No,
            OnShow = deferredGate.Arm,
        };
        var (saver, _, vm) = MakeSaver(
            NewAutoSavePath(), prefs, prompt, deferredGate);
        (await saver.TrySaveAutoSnapshotAsync(CancellationToken.None)).Should().BeTrue();
        var savesBefore = prefs.SaveCount;

        var outcome = await saver.ApplyAutoSnapshotAsync(vm, CancellationToken.None);

        outcome.Answer.Should().Be(RestoreAnswer.Suppressed);
        prefs.SaveCount.Should().Be(savesBefore, "Suppressed 不得写 preferences");
        prefs.Current.NeverRestore.Should().BeFalse();
        prompt.Calls.Should().Be(1);
    }
}
