using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PeakCan.Host.App.ViewModels;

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
    /// <summary>最近工作区列表（Task 15 的命令/菜单绑定；Task 14 先供启动刷新）。</summary>
    public ObservableCollection<string> RecentWorkspaces { get; } = [];

    /// <summary>当前工作区文件路径；未命名/部分恢复后为 null。</summary>
    [ObservableProperty]
    private string? _workspacePath;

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
    }

    /// <summary>
    /// 停止所有会随工作区切换而中断的运行时活动：脚本、HIL、批量发送、台架周期发送、
    /// UDS 刷写。停止失败向上抛，让协调器保持当前工作区不拆。
    /// </summary>
    public async Task StopAllForWorkspaceSwitchAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 脚本：先发停止请求，再等待引擎任务与 VM 运行标记真正收尾；切换工作区
        // 随即会拆除脚本视图，不等收尾等于把仍在运行的引擎丢在后台。
        ScriptViewModel.RequestStop();
        await ScriptViewModel.WaitForStopAsync(ct).ConfigureAwait(true);

        if (HilPanel.IsRunning && HilPanel.StopCommand.CanExecute(null))
            HilPanel.StopCommand.Execute(null);

        // 批量发送：取消并等待在途序列收尾，保证切换开始时不再发新帧。
        await MultiFrameSend.StopAndWaitAsync().ConfigureAwait(true);

        if (BenchPanel is { IsRunning: true } bench && bench.StopCommand.CanExecute(null))
            bench.StopCommand.Execute(null);

        if (Uds.Flash.IsFlashing && Uds.Flash.StopCommand.CanExecute(null))
        {
            await Uds.Flash.StopCommand.ExecuteAsync(null).ConfigureAwait(true);
        }

        ct.ThrowIfCancellationRequested();
    }
}
