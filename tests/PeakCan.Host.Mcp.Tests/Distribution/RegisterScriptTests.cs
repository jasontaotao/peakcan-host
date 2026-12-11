using System.Diagnostics;
using System.Text;
using FluentAssertions;
using PeakCan.Host.Mcp.Tests.E2E;

namespace PeakCan.Host.Mcp.Tests.Distribution;

/// <summary>
/// 直接执行 <c>packaging/register-mcp.cmd</c>，验证它在 npm 安装的 Claude Code
/// （<c>claude</c> 实际是 <c>claude.cmd</c>）下仍能完成注册。
/// <para>
/// 背景：批处理里裸调用另一个 <c>.cmd</c> 不会把控制权还回来。此前的脚本因此
/// 只执行了 <c>claude mcp remove</c> 就整体结束，随后的 <c>claude mcp add</c>
/// 从未运行，且没有任何报错——注册失败但用户以为成功。这里用桩
/// <c>claude.cmd</c> 记录真实收到的参数，确保 remove 与 add 都被调用。
/// </para>
/// </summary>
public sealed class RegisterScriptTests
{
    [Fact]
    public void RegisterScript_InvokesRemoveAndAdd_WhenClaudeIsABatchFile()
    {
        var script = FindRegisterScript();
        using var temp = new TemporaryDirectory();
        var mcpDir = Path.Combine(temp.Path, "mcp dir"); // 带空格，验证引号处理
        Directory.CreateDirectory(mcpDir);
        File.Copy(script, Path.Combine(mcpDir, "register-mcp.cmd"));
        File.WriteAllText(Path.Combine(mcpDir, "peakcan-mcp.exe"), string.Empty);

        var logPath = Path.Combine(temp.Path, "claude-calls.log");
        var stubDir = CreateClaudeStub(temp.Path, logPath);

        var result = RunScript(
            Path.Combine(mcpDir, "register-mcp.cmd"), mcpDir, stubDir, "/silent");

        result.ExitCode.Should().Be(0, result.Describe());
        var calls = File.Exists(logPath) ? File.ReadAllLines(logPath) : [];

        calls.Should().Contain(
            call => call.Contains("mcp remove peakcan", StringComparison.Ordinal),
            "脚本必须先清理旧注册（不指定 scope，兼容旧文档留下的 local 注册）");
        calls.Should().Contain(
            call => call.Contains("mcp remove -s user peakcan", StringComparison.Ordinal),
            "user 作用域的旧注册也要清掉");

        var expectedExe = Path.Combine(mcpDir, "peakcan-mcp.exe");
        calls.Should().Contain(
            call => call.Contains(
                $"mcp add -s user peakcan -- \"{expectedExe}\"", StringComparison.Ordinal),
            $"脚本必须以 user 作用域注册 exe 的绝对路径；实际收到的调用: {string.Join(" | ", calls)}");
    }

    [Fact]
    public void RegisterScript_DryRun_PrintsCommandsWithoutCallingClaude()
    {
        var script = FindRegisterScript();
        using var temp = new TemporaryDirectory();
        var scriptDir = Path.Combine(temp.Path, "dryrun");
        Directory.CreateDirectory(scriptDir);
        var scriptCopy = Path.Combine(scriptDir, "register-mcp.cmd");
        File.Copy(script, scriptCopy);

        var logPath = Path.Combine(temp.Path, "claude-calls.log");
        var stubDir = CreateClaudeStub(temp.Path, logPath);

        // 故意不创建 peakcan-mcp.exe：dryrun 只打印命令，不应被存在性检查挡住。
        var result = RunScript(scriptCopy, scriptDir, stubDir, "/dryrun");

        result.ExitCode.Should().Be(0, result.Describe());
        result.StdOut.Should().Contain("[dryrun]", "说明走的是 dryrun 分支而不是错误回退");
        result.StdOut.Should().NotContain("[错误]", "目录里故意没有 exe，dryrun 不应被存在性检查挡住");
        result.StdOut.Should().Contain(
            $"claude mcp add -s user peakcan -- \"{Path.Combine(scriptDir, "peakcan-mcp.exe")}\"");
        File.Exists(logPath).Should().BeFalse("dryrun 不应真的调用 claude");
    }

    private static string FindRegisterScript()
    {
        var overridden = Environment.GetEnvironmentVariable(McpExeLocator.OverrideEnvVar);
        if (!string.IsNullOrWhiteSpace(overridden))
        {
            var packaged = Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(overridden))!, "register-mcp.cmd");
            if (File.Exists(packaged))
                return packaged;
        }

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PeakCan.Host.slnx")))
            root = root.Parent;
        root.Should().NotBeNull("repo root must be locatable from the test bin directory");

        var script = Path.Combine(root!.FullName, "packaging", "register-mcp.cmd");
        File.Exists(script).Should().BeTrue($"missing {script}");
        return script;
    }

    /// <summary>造一个记录参数的 claude.cmd，模拟 npm 安装（claude 是批处理）。</summary>
    private static string CreateClaudeStub(string root, string logPath)
    {
        var stubDir = Path.Combine(root, "stub");
        Directory.CreateDirectory(stubDir);
        var content =
            "@echo off\r\n" +
            "echo %*>>\"" + logPath + "\"\r\n" +
            "exit /b 0\r\n";
        File.WriteAllText(Path.Combine(stubDir, "claude.cmd"), content, new UTF8Encoding(false));
        return stubDir;
    }

    private static ProcessResult RunScript(
        string scriptPath, string workingDir, string stubDir, string argument)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            // cmd /c 的经典引号规则：整体命令再套一层双引号。
            Arguments = $"/d /c \"\"{scriptPath}\" {argument}\"",
            WorkingDirectory = workingDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        var existingPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        psi.Environment["PATH"] = stubDir + Path.PathSeparator + existingPath;

        using var process = Process.Start(psi)!;
        process.StandardInput.Close(); // 即使脚本走到 pause 也不会卡死
        var stdout = process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(30_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException(
                $"register-mcp.cmd did not exit within 30s.\nstdout:\n{stdout}\nstderr:\n{stderr}");
        }

        return new ProcessResult(process.ExitCode, stdout, stderr);
    }

    private sealed record ProcessResult(int ExitCode, string StdOut, string StdErr)
    {
        public string Describe() => $"exit={ExitCode}\nstdout:\n{StdOut}\nstderr:\n{StdErr}";
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "peakcan-mcp-register",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
                Directory.Delete(Path, recursive: true);
        }
    }
}
