using System.IO;
using FluentAssertions;
using PeakCan.Host.Infrastructure.Peak;
using Xunit;

namespace PeakCan.Host.Infrastructure.Tests;

/// <summary>
/// spec §12 第 2 条：FD 写路径必须经 <c>PeakCanFrameFormatter.BuildFdMessage</c>
/// （内部即 <c>BytesToDlc</c>）。helper 的单测只能证明换算函数正确，证明不了
/// 调用点还在用它——有人把分支改回 <c>DLC = min(frame.Dlc, 15)</c> 时，这里必须变红。
/// </summary>
public sealed class WriteFlowFdDlcGuardTests
{
    [Fact]
    public void Fd_Write_Path_Uses_BuildFdMessage()
    {
        var lines = File.ReadAllLines(FindWriteFlowSource());
        var callLines = lines
            .Where(line => line.Contains("PeakCanFrameFormatter.BuildFdMessage(frame)", StringComparison.Ordinal))
            .ToArray();

        callLines.Should().NotBeEmpty("FD 分支必须把帧交给共享构造器换算 DLC 码，不能自己算字节数");
        callLines.Should().Contain(
            line => !IsCommentLine(line),
            "调用必须在代码行里，注释（// 或 /* */ 块）里写一遍不算");
    }

    /// <summary>行首是 // 或块注释标记（/* 、* 、*/）即视为注释行。</summary>
    private static bool IsCommentLine(string line)
    {
        var trimmed = line.TrimStart();
        return trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.StartsWith("/*", StringComparison.Ordinal)
            || trimmed.StartsWith('*'); // 覆盖块注释续行与 "*/"
    }

    /// <summary>从测试输出目录向上走到仓库根，定位 partial 源文件。</summary>
    private static string FindWriteFlowSource()
    {
        var dir = new DirectoryInfo(
            Path.GetDirectoryName(typeof(PeakCanChannel).Assembly.Location)!);
        while (dir is not null)
        {
            var candidate = Path.Combine(
                dir.FullName,
                "src", "PeakCan.Host.Infrastructure", "Peak", "PeakCanChannel", "WriteFlow.partial.cs");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(
            "WriteFlow.partial.cs not found above the test output directory.");
    }
}
