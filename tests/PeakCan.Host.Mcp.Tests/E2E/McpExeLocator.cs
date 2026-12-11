using FluentAssertions;

namespace PeakCan.Host.Mcp.Tests.E2E;

/// <summary>
/// 定位 E2E 要启动的 peakcan-mcp.exe。
/// <para>
/// 默认从仓库 src/PeakCan.Host.Mcp/bin 下取最新构建的一份；设置
/// <c>PEAKCAN_MCP_E2E_EXE</c> 后改为启动指定路径——发布脚本用它把整套
/// E2E 指向打包后的 mcp/ 目录，验证的是真正要发出去的产物。
/// </para>
/// </summary>
internal static class McpExeLocator
{
    internal const string OverrideEnvVar = "PEAKCAN_MCP_E2E_EXE";

    public static string Find()
    {
        var overridden = Environment.GetEnvironmentVariable(OverrideEnvVar);
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            File.Exists(overridden).Should().BeTrue(
                $"{OverrideEnvVar} 指向的文件不存在: {overridden}");
            return Path.GetFullPath(overridden);
        }

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PeakCan.Host.slnx")))
            root = root.Parent;
        root.Should().NotBeNull("repo root must be locatable from the test bin directory");

        var bin = Path.Combine(root!.FullName, "src", "PeakCan.Host.Mcp", "bin");
        Directory.Exists(bin).Should().BeTrue(
            $"build the MCP project before running E2E tests (missing {bin})");

        // 可能有 Debug / Release / publish 多份产物；取最新构建的那份，
        // 避免测试跑到上一次构建的旧 exe。
        var exe = Directory
            .GetFiles(bin, "peakcan-mcp.exe", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        exe.Should().NotBeNull(
            $"build the MCP project before running E2E tests (no peakcan-mcp.exe under {bin})");
        return exe!;
    }
}
