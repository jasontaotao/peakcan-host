using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Workspace.Recovery;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// 工作区菜单命令种类。9a 明确不加快捷键：工作区命令只有菜单入口，
/// 避免与既有 Ctrl+N / Ctrl+S / Ctrl+Shift+S 的脚本/会话语义冲突。
/// </summary>
public enum WorkspaceCommandKind
{ New, Open, Save, SaveAs, OpenRecent, ClearRecent, ResetCurrentLayout, RestoreFactoryLayout }

/// <summary>
/// VM 发给壳的工作区命令意图。<see cref="Path"/> 来自文件对话框或最近列表；
/// 命令层不写盘、不改身份——是否成功只由协调器结果决定。
/// </summary>
public sealed record WorkspaceCommandRequest(
    WorkspaceCommandKind Kind, string? Path = null,
    PeakCan.Host.App.Workspace.Wpf.WorkspaceLayoutPreset? Preset = null);

/// <summary>
/// 工作区切换前的运行时停止入口（Task 14）。集中调用各面板 VM 的公开停止方法；
/// 不反射私有成员，也不在壳适配器里散落 VM 内部细节。
/// <para>
/// 契约：没有运行中的任务时直接返回；任何停止入口抛异常都向上抛，由协调器中止
/// 切换（不得吞掉）。<paramref name="ct"/> 取消时同样上抛
/// <see cref="OperationCanceledException"/>。
/// </para>
/// </summary>
public sealed partial class AppShellViewModel
{
    /// <summary>
    /// 菜单命令意图事件（Task 15）。订阅者是壳：它持有协调器与 MRU 运行时；
    /// VM 不直接调用协调器，保证失败时身份不会被命令层预提交。
    /// </summary>
    internal event Action<WorkspaceCommandRequest>? WorkspaceCommandRequested;

    /// <summary>最近工作区列表（Task 15 的命令/菜单绑定；Task 14 先供启动刷新）。</summary>
    public ObservableCollection<string> RecentWorkspaces { get; } = [];

    /// <summary>
    /// 9c Task 17：进程级恢复门闩（组合根注入；测试/设计器为 null）。
    /// 用户 Open 必须在文件对话框返回前关门，防止旧 AutoSaver 快照覆盖新工作区。
    /// </summary>
    public IWorkspaceRestoreGate? WorkspaceRestoreGate { get; set; }

    /// <summary>当前工作区文件路径；未命名/部分恢复后为 null。</summary>
    [ObservableProperty]
    private string? _workspacePath;

    /// <summary>最近一次工作区恢复/打开的结构化诊断摘要。</summary>
    [ObservableProperty]
    private string _workspaceRestoreDetails = "";

    [ObservableProperty]
    private bool _hasWorkspaceRestoreDetails;

    /// <summary>由壳创建恢复详情窗口，VM 不直接依赖 WPF Window。</summary>
    internal event Action? WorkspaceRestoreDetailsRequested;

    [RelayCommand]
    private void ShowWorkspaceRestoreDetails() => WorkspaceRestoreDetailsRequested?.Invoke();

    /// <summary>
    /// 更新恢复详情入口。空消息且无警告时清除旧详情，避免状态栏一直显示过期诊断。
    /// </summary>
    internal void SetWorkspaceRestoreDetails(string? message, IEnumerable<string>? warnings)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(message)) lines.Add(message.Trim());
        if (warnings is not null)
        {
            lines.AddRange(warnings
                .Where(warning => !string.IsNullOrWhiteSpace(warning))
                .Select(warning => $"• {warning.Trim()}"));
        }

        WorkspaceRestoreDetails = string.Join(Environment.NewLine, lines);
        HasWorkspaceRestoreDetails = lines.Count > 0;
    }

    /// <summary>是否已绑定到某个工作区文件。</summary>
    public bool HasWorkspacePath => !string.IsNullOrWhiteSpace(WorkspacePath);

    /// <summary>
    /// 更新工作区身份。只由壳在协调器成功提交身份后调用；命令层不得在写盘前
    /// 预提交新路径（Task 15 的 SaveAs 失败语义依赖这一点）。
    /// </summary>
    internal void SetWorkspacePath(string? path)
    {
        WorkspacePath = path;
        OnPropertyChanged(nameof(HasWorkspacePath));
        OnPropertyChanged(nameof(SaveMenuHeader));
    }

    // ---- 工作区菜单命令（Task 15）：全部只发意图，不直接执行 IO ----

    [RelayCommand]
    private void NewWorkspace() => Request(new(WorkspaceCommandKind.New));

    [RelayCommand]
    private void NewRealtimeDebugWorkspace()
        => Request(new(WorkspaceCommandKind.New,
            Preset: PeakCan.Host.App.Workspace.Wpf.WorkspaceLayoutPreset.RealtimeDebug));

    [RelayCommand]
    private void NewOfflineReviewWorkspace()
        => Request(new(WorkspaceCommandKind.New,
            Preset: PeakCan.Host.App.Workspace.Wpf.WorkspaceLayoutPreset.OfflineReview));

    [RelayCommand]
    private void NewTestRegressionWorkspace()
        => Request(new(WorkspaceCommandKind.New,
            Preset: PeakCan.Host.App.Workspace.Wpf.WorkspaceLayoutPreset.TestRegression));

    [RelayCommand]
    private void OpenWorkspace()
    {
        // 9c §5.2：文件对话框返回前同步关门；用户取消也不复位。
        WorkspaceRestoreGate?.Close();
        var path = _fileDialogs.ShowOpenDialog(
            "PeakCan 工作区 (*.pcworkspace.json)|*.pcworkspace.json|所有文件 (*.*)|*.*");
        if (!string.IsNullOrWhiteSpace(path))
            Request(new(WorkspaceCommandKind.Open, path));
    }

    [RelayCommand]
    private void SaveWorkspace()
    {
        // 已命名工作区直接保存；未命名等价于另存为（先让用户选路径）。
        if (HasWorkspacePath)
        {
            Request(new(WorkspaceCommandKind.Save));
            return;
        }
        RequestSaveAs();
    }

    [RelayCommand]
    private void SaveWorkspaceAs() => RequestSaveAs();

    [RelayCommand]
    private void OpenRecentWorkspace(string? path)
    {
        // 9c §5.2：发出 OpenRecent 意图前同步关门（无路径也不复位）。
        WorkspaceRestoreGate?.Close();
        if (!string.IsNullOrWhiteSpace(path))
            Request(new(WorkspaceCommandKind.OpenRecent, path));
    }

    [RelayCommand]
    private void ClearRecentWorkspaces() => Request(new(WorkspaceCommandKind.ClearRecent));

    [RelayCommand]
    private void ResetLayout() => Request(new(WorkspaceCommandKind.ResetCurrentLayout));

    [RelayCommand]
    private void RestoreFactoryLayout() => Request(new(WorkspaceCommandKind.RestoreFactoryLayout));

    private void RequestSaveAs()
    {
        var path = _fileDialogs.ShowSaveDialog(
            "PeakCan 工作区 (*.pcworkspace.json)|*.pcworkspace.json",
            "pcworkspace.json", initialDirectory: null);
        if (!string.IsNullOrWhiteSpace(path))
            Request(new(WorkspaceCommandKind.SaveAs, path));
    }

    private void Request(WorkspaceCommandRequest request)
        => WorkspaceCommandRequested?.Invoke(request);

    /// <summary>
    /// 停止所有会随工作区切换而中断的运行时活动。
    /// <para>
    /// 唯一实现是全局测量协调器：参与者清单（<c>MeasurementParticipantFactory</c>）已覆盖
    /// DBC/J1939 周期发送、HIL 运行与试运行（等待 ExecutionTask）、TesterPresent、回放、
    /// 脚本、台架、多帧、刷写等全部领域，并做停止后的活动真值复核。这里不得再写一套
    /// 不完整的停止流程——漏一个领域不会有任何异常，只会在切换后留下后台任务。
    /// </para>
    /// <para>
    /// 契约：取消、用户取消、<c>Failed</c> 与 <c>PartiallyStopped</c> 一律向上抛，
    /// 由协调器中止切换并保留旧工作区；只有全部 Stopped 才允许继续拆除。
    /// </para>
    /// </summary>
    public async Task StopAllForWorkspaceSwitchAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (_measurement is null)
        {
            // 生产组合根必定注入协调器；测试/设计器 VM 没有可停止的领域。
            // 显式记录而不是伪造一套“已停止”的结论。
            _logger.LogWarning(
                "workspace switch stop skipped: no measurement coordinator is attached");
            return;
        }

        if (_measurement.IsBusy)
        {
            throw new InvalidOperationException(
                "全局测量操作正在进行，暂不能切换工作区（请等待开始/停止完成）");
        }

        // 切换确认已在阶段 2 一次性完成，这里复用同一停止管线但不再弹第二个确认框。
        var report = await _measurement.StopForWorkspaceSwitchAsync(ct).ConfigureAwait(true);
        RefreshMeasurementCommandState();

        ct.ThrowIfCancellationRequested();
        if (report.WasCancelled)
            throw new OperationCanceledException("停止任务被取消");

        // Failed = 停止失败；PartiallyStopped = 超时/任务仍在收尾（含 acquisition.can
        // 的“硬件仍连接”残余）。两者都不能证明切换安全，必须中止。
        var blocking = report.Outcomes
            .Where(o => o.Status is StopStatus.Failed or StopStatus.PartiallyStopped)
            .ToList();
        if (blocking.Count == 0) return;

        var details = string.Join(
            "；", blocking.Select(o => $"{o.DisplayName}：{o.Detail ?? o.Status.ToString()}"));
        throw new InvalidOperationException($"停止当前任务未完成：{details}");
    }
}
