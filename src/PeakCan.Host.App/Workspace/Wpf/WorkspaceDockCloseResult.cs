namespace PeakCan.Host.App.Workspace.Wpf;

/// <summary>
/// 宿主关闭的结构化结果。不存在「内容已脱离但布局未清」的成功态：
/// 只有内容、附件、布局锚点全部清理完成才是 <see cref="Closed"/>。
/// </summary>
public enum WorkspaceDockCloseResult
{
    Closed,
    ContentRetained,
}
