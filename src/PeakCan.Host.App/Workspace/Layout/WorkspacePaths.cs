using System.IO;

namespace PeakCan.Host.App.Workspace.Layout;

/// <summary>
/// 工作区相关文件的固定路径：默认工作区、最近工作区列表、导入完成标记，
/// 以及两份旧版布局文件（只作为导入源，永不写入）。默认根目录为
/// <c>%APPDATA%/PeakCan.Host</c>；测试构造临时目录实例避免触碰真实用户数据。
/// </summary>
public sealed record WorkspacePaths(
    string DefaultWorkspace,
    string Recent,
    string ImportMarker,
    string LegacyLayout,
    string LegacyWindowState)
{
    public static WorkspacePaths Default { get; } = CreateDefault();

    private static WorkspacePaths CreateDefault()
    {
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "PeakCan.Host");

        return new WorkspacePaths(
            Path.Combine(root, "default.pcworkspace.json"),
            Path.Combine(root, "workspace-recent.json"),
            Path.Combine(root, "workspace-import.json"),
            Path.Combine(root, "layout.json"),
            Path.Combine(root, "window-state.json"));
    }
}
