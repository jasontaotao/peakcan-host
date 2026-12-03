using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class AppShellViewModel
{
    // Flow C: Session open/save + recent-sessions list (v3.6.0 MINOR T3 + later).
    // Methods moved verbatim from AppShellViewModel.cs.
    //
    // Cross-flow callers (stay as plain calls via partial-class visibility):
    //   - OpenSessionAsync -> ITraceSessionService.OpenSessionAsync (v3.x session-state extraction)
    //   - SaveSessionAsync -> TraceViewerView.DataContext VM (cached window, else prompt)
    //   - OpenRecentSessionAsync -> ITraceSessionService.OpenSessionAsync (v3.x session-state extraction)
    //   - All 4 -> _recentSessions.Add (DI field, main file)

    [RelayCommand]
    private void OpenDbc()
    {
        // Task 15: the File ▸ Open DBC... menu item routes into the DBC
        // tab. The actual file-open dialog is owned by the per-view
        // Open button inside DbcViewModel.OpenAsync; the menu item
        // only navigates so the user sees the right surface.
        // §4.1：按稳定视图 ID 导航，不按下标——插入新标签后下标会静默指向错误页面。
        TryNavigate("dbc");
        LogOpenDbcInvoked(_logger);
    }

    /// <summary>
    /// v3.6.0 MINOR T3: File ▸ Open Session... menu command. Pops a
    /// file-open dialog (via the WPF-independent <see cref="IFileDialogService"/>),
    /// loads the chosen bundle through <see cref="Services.Trace.ITraceSessionService.OpenSessionAsync"/>,
    /// surfaces any missing <c>.asc</c> recordings via MessageBox, and
    /// records the path in the MRU list. Cancellation returns silently.
    /// </summary>
    [RelayCommand]
    private async Task OpenSessionAsync()
    {
        var path = _fileDialogs.ShowOpenDialog(
            "Trace Viewer session|*.tmtrace;*.TMTRACE|All files|*.*");
        if (string.IsNullOrEmpty(path)) return;
        var missing = await _traceSessionService.OpenSessionAsync(path)
            .ConfigureAwait(true);
        if (missing.Count > 0)
        {
            // v3.10.0 MINOR T1 (C1): route through IMessageBoxPrompt
            // instead of MessageBox.Show so the VM stays unit-testable.
            // The WPF impl mirrors the previous OK + Warning image
            // contract; tests substitute a fake to assert invocation.
            await _messageBoxPrompt.ShowInformationAsync(
                "Open Session",
                $"These .asc files are missing:\n{string.Join("\n", missing)}",
                Application.Current?.MainWindow)
                .ConfigureAwait(true);
        }
        _recentSessions.Add(path, "trace");
    }

    /// <summary>
    /// v3.6.0 MINOR T3: File ▸ Save Session... menu command. Pops a
    /// file-save dialog, hands the chosen path to the shell-held
    /// <see cref="TraceViewer"/> VM, then records it in the MRU list.
    /// <para>
    /// v.x (TraceViewer 工作台迁移): 不再查 <c>WindowHost</c> 缓存。保存前先校验
    /// 壳的当前 VM 与 <see cref="TraceViewerUsable"/>；对话框返回后再次校验，
    /// 防止同步模态期间视图被 Remove。视图不可用时提示「请先打开追踪查看器视图」，
    /// 不弹保存对话框、不写文件——不得为保存而自动物化视图。
    /// </para>
    /// </summary>
    [RelayCommand]
    private async Task SaveSessionAsync()
    {
        var vm = TraceViewer;
        if (vm is null || !TraceViewerUsable)
        {
            await PromptTraceViewerNotOpen().ConfigureAwait(true);
            return;
        }

        var path = _fileDialogs.ShowSaveDialog(
            "Trace Viewer session|*.tmtrace|All files|*.*",
            ".tmtrace",
            null);
        if (string.IsNullOrEmpty(path)) return;

        // 对话框是同步阻塞的模态调用，但期间视图仍可能被关闭（例如用户用快捷键/其他窗口）。
        vm = TraceViewer;
        if (vm is null || !TraceViewerUsable)
        {
            await PromptTraceViewerNotOpen().ConfigureAwait(true);
            return;
        }

        if (!await vm.SaveSessionAsync(path).ConfigureAwait(true)) return;
        _recentSessions.Add(path, "trace");
    }

    private Task PromptTraceViewerNotOpen()
        => _messageBoxPrompt.ShowInformationAsync(
            "Save Session",
            "请先打开追踪查看器视图，再保存会话。",
            Application.Current?.MainWindow);

    /// <summary>
    /// v3.6.0 MINOR T3: File ▸ Open Recent ▸ &lt;name&gt; menu command.
    /// <paramref name="path"/> is the CommandParameter wired through
    /// the <c>DataTemplate</c> in <c>AppShell.xaml</c>. Skips the file
    /// dialog (the path was chosen from the MRU), forwards to
    /// <see cref="Services.Trace.ITraceSessionService.OpenSessionAsync"/>, and
    /// re-records the path so a re-click moves it back to the top of
    /// the list (matching standard MRU UX).
    /// </summary>
    [RelayCommand]
    private async Task OpenRecentSessionAsync(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        var missing = await _traceSessionService.OpenSessionAsync(path)
            .ConfigureAwait(true);
        if (missing.Count > 0)
        {
            // v3.10.0 MINOR T1 (C1): see OpenSessionAsync — same
            // IMessageBoxPrompt seam, distinct title so the user
            // can tell which menu path triggered the warning.
            await _messageBoxPrompt.ShowInformationAsync(
                "Open Recent Session",
                $"These .asc files are missing:\n{string.Join("\n", missing)}",
                Application.Current?.MainWindow)
                .ConfigureAwait(true);
        }
        _recentSessions.Add(path, "trace");
    }

    /// <summary>
    /// v3.6.0 MINOR T3: File ▸ Clear Recent menu command. Wipes the
    /// Trace entries only — replay entries (added by the Replay tab's
    /// own submenu in chunk 2) survive. The on-disk JSON file is left
    /// alone unless the list became empty as a side effect.
    /// </summary>
    [RelayCommand]
    private void ClearRecentSessions() => _recentSessions.Clear("trace");

    /// <summary>
    /// v3.6.0 MINOR T3: rebuild <see cref="RecentSessionEntries"/> from
    /// <see cref="RecentSessionsService.Recent"/>. Called on
    /// <see cref="RecentSessionsService"/> PropertyChanged (any
    /// mutation) and once after the initial LoadAsync. Cheap (max 5
    /// entries) — full Clear + rebuild avoids the per-item
    /// CollectionChanged dance.
    /// <para>
    /// v3.7.0 MINOR Chunk 2: the AppShell menu now filters to Trace
    /// entries only. Empty <c>ViewType</c> is the legacy-trace value
    /// carried over from v3.6.0–v3.6.4 entries (which pre-date the
    /// field); treating it as trace preserves the user's pre-existing
    /// MRU list across the upgrade.
    /// </para>
    /// </summary>
    private void RefreshRecentEntries()
    {
        RecentSessionEntries.Clear();
        foreach (var r in _recentSessions.Recent)
        {
            // v3.7.0: filter to Trace Viewer entries only. Empty ViewType
            // is legacy-trace (v3.6.x saves) — kept for back-compat.
            if (r.ViewType != "trace" && r.ViewType != "")
                continue;
            RecentSessionEntries.Add(new RecentSessionVm(r.Path, r.Label));
        }
    }
}