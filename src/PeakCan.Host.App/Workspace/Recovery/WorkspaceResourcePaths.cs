using System.IO;

namespace PeakCan.Host.App.Workspace.Recovery;

/// <summary>
/// 工作区资源路径的唯一规范化口径：保存投影与恢复决策写回共用同一个实现，
/// 保证同一文件在 <c>resources[].path</c>/<c>pathKind</c> 上只有一种形状。
/// </summary>
internal static class WorkspaceResourcePaths
{
    /// <summary>
    /// 把绝对文件路径规范化为相对工作区目录的存储形状：同卷存 relative，
    /// 跨卷/UNC 存 absolute。与 WorkspaceStore 的 SaveAs 重写规则一致。
    /// </summary>
    public static (string Path, string PathKind) Normalize(
        string absolutePath, string workspaceDirectory)
    {
        ArgumentException.ThrowIfNullOrEmpty(absolutePath);
        ArgumentException.ThrowIfNullOrEmpty(workspaceDirectory);

        var absolute = Path.GetFullPath(absolutePath);
        var dir = Path.GetFullPath(workspaceDirectory);
        var sameVolume = string.Equals(
            Path.GetPathRoot(absolute), Path.GetPathRoot(dir),
            StringComparison.OrdinalIgnoreCase);
        return sameVolume
            ? (Path.GetRelativePath(dir, absolute), "relative")
            : (absolute, "absolute");
    }
}
