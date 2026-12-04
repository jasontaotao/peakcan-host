using System.Windows;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;

namespace PeakCan.Host.App.Views.Workspace;

/// <summary>
/// 生产资源恢复提示（9b Task 9）：展示恢复计划并返回用户决策。
/// 对话框取消/关闭返回结构化 Cancel；协调器不会自动选择或丢弃资源。
/// </summary>
public sealed class WpfWorkspaceResourceChoicePrompt : IWorkspaceResourceChoicePrompt
{
    public WorkspaceResourceChoiceResult Ask(WorkspaceRestorePlan plan, Window? owner)
    {
        ArgumentNullException.ThrowIfNull(plan);

        var dialog = new WorkspaceResourceChoiceDialog(plan);
        if (owner is not null)
            dialog.Owner = owner;

        if (dialog.ShowDialog() != true)
            return WorkspaceResourceChoiceResult.Cancel();

        return new WorkspaceResourceChoiceResult(
            dialog.ResourceDecisions, dialog.BindingDecisions, false);
    }
}
