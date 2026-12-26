using System.IO;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Workspace.Modules;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// P1 全局快捷键的命令层：把窗口级 <c>KeyBinding</c> 接到既有 VM 命令上。
/// <para>
/// 这一层只做三件事——**门控、委托、取反**，不复制任何业务逻辑：
/// 真正的清空/导出/走帧仍然由 <see cref="TraceViewModel"/> / <see cref="ReplayViewModel"/>
/// 自己的命令执行，快捷键只是多一个入口。
/// </para>
/// <para>
/// 作用域策略（用户确认）：页面动作**只在目标页面激活时**生效。
/// 在 DBC 页按下 Ctrl+L 不该静默清掉后台还在录的追踪缓冲——
/// 那种"键按了、界面没反应、数据却没了"的体验比没有快捷键糟糕得多。
/// </para>
/// <para>
/// 为什么命令体内还要再判一次作用域：<c>ICommand.Execute</c> **不会**自动检查
/// <c>CanExecute</c>（本仓库用的 RelayCommand 同样不检查），所以 CanExecute 只是
/// 给界面看的"可用提示"，谁来调 Execute 都能长驱直入。
/// 作用域与前置条件因此必须在方法体里再守一次——多一行守卫的成本是零。
/// </para>
/// <para>
/// 反过来的坑同样要记住：<c>KeyBinding</c> 只要<b>手势匹配</b>就把按键标记为已处理，
/// 与 <c>CanExecute</c> 的结果无关。所以绑定一个"经常不可用"的裸键（尤其方向键）
/// 会吞掉全局的默认键盘行为。这也是走帧用 Ctrl+←/→ 而不是裸 ←/→ 的原因。
/// </para>
/// <para>
/// 刻意**不做** <c>CanExecuteChanged</c> 的高频通知：<see cref="TraceViewModel.Entries"/>
/// 每批帧都在变，订阅它去刷命令状态纯属浪费。按键时实时求值即可。
/// </para>
/// </summary>
public sealed partial class AppShellViewModel
{
    // 主区域索引常量统一放在 AppShellViewModel.cs（ViewSwitchFlow 与本文件共用）。

    // 7：页面快捷键按活动页实例 ID 分派。壳一旦上报过（包括上报 null），
    // 就不再回退索引——否则关闭全部视图后旧脚本索引会重新生效。
    private bool IsScriptTabActive => _activePageViewReported
        ? string.Equals(ActivePageViewInstanceId, "script", StringComparison.Ordinal)
        : SelectedMainTabIndex == ScriptTabIndex;

    /// <summary>
    /// 当前活动的 Trace 实例 ID（壳在锚点激活时写入；null = 没有活动的 Trace 视图）。
    /// </summary>
    public string? ActiveTraceInstanceId { get; private set; }

    private TraceViewModel? _activeTraceViewModel;

    // 壳是否已上报过（含「上报了 null」）。用它区分「没有活动的 Trace 视图」与
    // 「壳还没上报过」——后者必须回退到标签索引门控，否则无壳场景的快捷键全失效。
    private bool _activeTraceReported;

    /// <summary>
    /// 2c §3.5：壳在锚点激活时上报「现在活动的是哪个 Trace 实例」。
    /// 传 null 表示活动视图不是 Trace（或全部 Trace 都被移除）。
    /// </summary>
    internal void SetActiveTraceInstance(string? instanceId, TraceViewModel? vm)
    {
        ActiveTraceInstanceId = instanceId;
        _activeTraceViewModel = vm;
        _activeTraceReported = true;
    }

    /// <summary>
    /// 当前快捷键作用对象。壳上报过就以它为准（多实例下这才是权威，包括「上报了 null」
    /// 表示不该作用在任何实例上）；壳还没上报过时回退到主实例 + 标签索引门控，
    /// 保持无壳场景（既有测试、非停靠宿主）行为不变。
    /// </summary>
    private TraceViewModel? ActiveTrace
        => _activeTraceReported
            ? _activeTraceViewModel
            : (SelectedMainTabIndex == TraceTabIndex ? _traceViewModel : null);

    private bool IsTraceTabActive => ActiveTrace is not null;

    // ====================================================================
    // 追踪页：Ctrl+P 暂停 / Ctrl+L 清空 / Ctrl+E 导出可见行
    // ====================================================================

    /// <summary>Ctrl+P：暂停/继续采集。<c>IsPaused</c> 只有属性没有命令，这里做取反委托。</summary>
    [RelayCommand(CanExecute = nameof(IsTraceTabActive))]
    private void ToggleTracePause()
    {
        if (ActiveTrace is not { } vm) return;
        vm.IsPaused = !vm.IsPaused;
    }

    /// <summary>Ctrl+L：清空已采集的帧（不影响连接与过滤条件）。</summary>
    [RelayCommand(CanExecute = nameof(CanClearTraceFrames))]
    private void ClearTraceFrames()
    {
        if (!CanClearTraceFrames()) return;
        ActiveTrace!.ClearCommand.Execute(null);
    }

    private bool CanClearTraceFrames() => ActiveTrace is { Entries.Count: > 0 };

    /// <summary>Ctrl+E：导出当前可见行（与工具栏"导出 CSV"同一个命令，同一个 SaveFileDialog）。</summary>
    [RelayCommand(CanExecute = nameof(CanExportTraceCsv))]
    private void ExportTraceCsv()
    {
        if (!CanExportTraceCsv()) return;
        ActiveTrace!.ExportCsvCommand.Execute(null);
    }

    // 判据对齐真正的导出目标：命令导出的是**可见行**（EntriesView），不是缓冲区。
    // 过滤把可见行清零时按 Ctrl+E 应当无反应，而不是弹出一个"没东西可导"的空流程。
    private bool CanExportTraceCsv() => ActiveTrace is { EntriesView.Count: > 0 };

    // ====================================================================
    // Ctrl+4 / Ctrl+5：补上此前根本没有入口的两个 tab
    // （"脚本" tab 从来只有点标签页一条路，XCP 同理）
    // ====================================================================

    [RelayCommand]
    private void ShowScript() => OpenView("script");

    /// <summary>Ctrl+5：未注入 XcpViewModel 时 MainTabs 只有 4 项，命令不可用。</summary>
    [RelayCommand(CanExecute = nameof(CanShowXcp))]
    private void ShowXcp()
    {
        if (!CanShowXcp()) return;
        // 与其余导航同口径：按稳定 ID 解析，不写死下标（标签可重排）。
        TryNavigate("xcp.realtime");
    }

    private bool CanShowXcp() => HasXcpTab;

    // ====================================================================
    // Ctrl+S / Ctrl+Shift+S：保存按当前页分流
    //
    // 这两个包装命令刻意**不写 CanExecute**：包装命令的 CanExecuteChanged 永不触发
    // （见类注释），带 CanExecute 会让菜单项的启用态冻在启动那一刻的值——脚本页
    // 在启动时没激活，"另存为脚本"会变成永久灰掉的死菜单。守卫放方法体。
    //
    // 注意编辑器内的 Ctrl+S 走的是另一条路：WebView2 是独立 HWND，窗口级
    // KeyBinding 收不到，必须在页面 keydown 里 postMessage（见 ScriptEditorHtml）。
    // ====================================================================

    /// <summary>文件菜单动态保存目标名：脚本/回放/追踪会话或工作区。</summary>
    public string SaveMenuHeader
    {
        get
        {
            if (_commandRouter is not null && HasFileSaveCommand())
                return _commandRouter.Resolve("file.save", CurrentCommandContext).Title;

            if (IsScriptTabActive)
            {
                var scriptPath = _scriptViewModel.CurrentFilePath;
                return string.IsNullOrEmpty(scriptPath)
                    ? "保存脚本(_S)"
                    : $"保存「{Path.GetFileName(scriptPath)}」(_S)";
            }
            var type = FocusedViewTypeId;
            if (string.Equals(type, "replay", StringComparison.Ordinal))
            {
                var replayPath = _replayViewModel.LoadedFilePath;
                return string.IsNullOrEmpty(replayPath)
                    ? "保存回放会话(_S)"
                    : $"保存「{Path.GetFileName(replayPath)}」(_S)";
            }
            if (string.Equals(type, "traceviewer", StringComparison.Ordinal))
                return "保存追踪会话(_S)";
            return HasWorkspacePath && WorkspacePath is { Length: > 0 }
                ? $"保存「{Path.GetFileName(WorkspacePath)}」(_S)"
                : "保存工作区(_S)";
        }
    }

    internal bool HasFileSaveCommand() => HasRoutedCommand("file.save");

    /// <summary>router 的口径：按命令上下文计算保存标题，供 SaveMenuHeader 与 Resolve 共用。</summary>
    internal string ResolveSaveMenuTitle(ShellCommandContext context)
    {
        if (string.Equals(context.FocusedViewTypeId, "script", StringComparison.Ordinal))
        {
            var scriptPath = _scriptViewModel.CurrentFilePath;
            return string.IsNullOrEmpty(scriptPath)
                ? "保存脚本(_S)"
                : $"保存「{Path.GetFileName(scriptPath)}」(_S)";
        }
        if (string.Equals(context.FocusedViewTypeId, "replay", StringComparison.Ordinal))
        {
            var replayPath = _replayViewModel.LoadedFilePath;
            return string.IsNullOrEmpty(replayPath)
                ? "保存回放会话(_S)"
                : $"保存「{Path.GetFileName(replayPath)}」(_S)";
        }
        if (string.Equals(context.FocusedViewTypeId, "traceviewer", StringComparison.Ordinal))
            return "保存追踪会话(_S)";
        return HasWorkspacePath && WorkspacePath is { Length: > 0 }
            ? $"保存「{Path.GetFileName(WorkspacePath)}」(_S)"
            : "保存工作区(_S)";
    }

    /// <summary>Ctrl+S：按焦点视图保存当前文档；纯观察页保存工作区。</summary>
    [RelayCommand]
    private Task SaveCurrentAsync()
        => _commandRouter is not null && HasFileSaveCommand()
            ? _commandRouter.ExecuteAsync("file.save", CurrentCommandContext)
            : SaveCurrentCoreAsync();

    internal async Task SaveCurrentCoreAsync()
    {
        if (IsScriptTabActive)
        {
            _scriptViewModel.SaveCommand.Execute(null);
            return;
        }

        var type = FocusedViewTypeId;
        if (string.Equals(type, "replay", StringComparison.Ordinal))
        {
            _replayViewModel.SaveCommand.Execute(null);
            return;
        }

        if (string.Equals(type, "traceviewer", StringComparison.Ordinal))
        {
            if (TraceViewer is null || !TraceViewerUsable)
            {
                StatusMessage = "追踪查看器未打开，无法保存会话。";
                return;
            }
            SaveSessionCommand.Execute(null);
            return;
        }

        if (_activePageViewReported && string.IsNullOrEmpty(ActivePageViewInstanceId))
        {
            StatusMessage = "当前没有可保存的对象。";
            return;
        }

        if (!HasWorkspacePath)
        {
            await _messageBoxPrompt.ShowInformationAsync(
                "保存工作区",
                "当前页面没有可保存的文档，将保存工作区。",
                System.Windows.Application.Current?.MainWindow).ConfigureAwait(true);
        }
        SaveWorkspaceCommand.Execute(null);
    }

    /// <summary>导出当前视图数据（保持与保存手势分离）。</summary>
    [RelayCommand]
    private void ExportCurrentData()
    {
        switch (FocusedViewTypeId)
        {
            case "trace":
                if (ActiveTrace is { } trace)
                    trace.ExportCsvCommand.Execute(null);
                else
                    StatusMessage = "当前没有聚焦的追踪视图可导出。";
                break;
            case "uds.logAnalysis" when _udsViewModel.LogAnalysis is { } logAnalysis:
                logAnalysis.ExportCommand.Execute(null);
                break;
            case "signal.data":
            case "signal.graphics":
                _signalViewModel.ExportChartCsvCommand.Execute(null);
                break;
            default:
                StatusMessage = "当前视图没有可导出的数据。";
                break;
        }
    }

    /// <summary>Ctrl+Shift+S：脚本另存为。非脚本页只提示，不静默无反应。</summary>
    [RelayCommand]
    private Task SaveScriptAsAsync()
    {
        if (HasRoutedCommand("script.saveAs"))
            return _commandRouter!.ExecuteAsync("script.saveAs", CurrentCommandContext);

        if (!IsScriptTabActive)
        {
            StatusMessage = "切换到脚本页后再另存为";
            return Task.CompletedTask;
        }
        _scriptViewModel.SaveAsCommand.Execute(null);
        return Task.CompletedTask;
    }

    /// <summary>Ctrl+N：新建脚本。非脚本页只提示，不静默无反应。</summary>
    [RelayCommand]
    private Task NewScriptAsync()
    {
        if (HasRoutedCommand("script.new"))
            return _commandRouter!.ExecuteAsync("script.new", CurrentCommandContext);

        if (!IsScriptTabActive)
        {
            StatusMessage = "切换到脚本页后再新建";
            return Task.CompletedTask;
        }
        _scriptViewModel.NewCommand.Execute(null);
        return Task.CompletedTask;
    }
}
