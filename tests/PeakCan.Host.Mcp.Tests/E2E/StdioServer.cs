using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PeakCan.Host.Mcp.Tests.E2E;

/// <summary>
/// 端到端测试用的最小 stdio JSON-RPC 客户端：启动已构建的 MCP exe，
/// 按行收发协议帧。stderr 必须持续排空——服务端日志全部写 stderr，
/// 管道写满后服务端会阻塞在日志写入上，测试将永远等不到 stdout 响应。
/// </summary>
public sealed class StdioServer : IAsyncDisposable
{
    private const int MaxStderrLines = 200;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private readonly Process _process;
    private readonly ConcurrentQueue<string> _stderr = new();
    private int _nextId;

    private StdioServer(Process process)
    {
        _process = process;
        _process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            _stderr.Enqueue(e.Data);
            while (_stderr.Count > MaxStderrLines) _stderr.TryDequeue(out var dropped);
        };
        _process.BeginErrorReadLine();
    }

    public static StdioServer Start(string exePath)
    {
        var info = new ProcessStartInfo(exePath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
        };
        var process = Process.Start(info)
            ?? throw new InvalidOperationException($"failed to start MCP server: {exePath}");
        return new StdioServer(process);
    }

    public async Task<JsonObject> RequestAsync(string method, object? parameters, CancellationToken ct = default)
    {
        // 每个请求都有独立的超时，避免 CI 上挂死而不是失败。
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);

        var id = ++_nextId;
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
        try
        {
            await _process.StandardInput.WriteLineAsync(request.AsMemory(), timeout.Token);
            await _process.StandardInput.FlushAsync(timeout.Token);

            while (true)
            {
                var line = await _process.StandardOutput.ReadLineAsync(timeout.Token);
                if (line is null)
                    throw new InvalidOperationException(
                        $"server closed stdout while waiting for '{method}' (id={id}).{Environment.NewLine}{StderrTail()}");

                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(line);
                }
                catch (JsonException ex)
                {
                    // spec §6.4：stdout 只允许 MCP 协议帧；空行、日志或 build
                    // 输出混进来必须立刻以可诊断的方式失败。
                    throw new InvalidOperationException(
                        $"stdout carried a non-JSON line while waiting for '{method}' (id={id}): {line}{Environment.NewLine}{StderrTail()}",
                        ex);
                }

                if (node is not JsonObject obj)
                    throw new InvalidOperationException(
                        $"stdout carried a JSON value that is not a JSON-RPC object while waiting for '{method}' (id={id}): {line}{Environment.NewLine}{StderrTail()}");

                if (obj["id"] is JsonValue idNode
                    && idNode.TryGetValue<int>(out var replyId)
                    && replyId == id)
                {
                    return obj;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"no response to '{method}' (id={id}) within {RequestTimeout.TotalSeconds:0}s.{Environment.NewLine}{StderrTail()}");
        }
    }

    public async Task NotifyAsync(string method, CancellationToken ct = default)
    {
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", method });
        await _process.StandardInput.WriteLineAsync(request.AsMemory(), ct);
        await _process.StandardInput.FlushAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        try { _process.StandardInput.Close(); } catch { /* already closed */ }
        if (!_process.HasExited)
        {
            try
            {
                _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // 进程在 HasExited 检查与 Kill 之间自行退出。
            }
            await _process.WaitForExitAsync();
        }
        _process.Dispose();
    }

    private string StderrTail() =>
        _stderr.IsEmpty
            ? "stderr: (empty)"
            : "stderr:" + Environment.NewLine + string.Join(Environment.NewLine, _stderr);
}
