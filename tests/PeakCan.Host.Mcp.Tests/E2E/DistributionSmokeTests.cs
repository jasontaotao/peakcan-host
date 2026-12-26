using System.Text.Json.Nodes;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.E2E;

/// <summary>
/// 分发冒烟：把完整的 MCP 输出目录复制到临时位置再启动，模拟“拷到另一台
/// 电脑”的场景。只复制 exe、漏掉 dll / runtimeconfig / profiles 时这里会红。
/// <para>
/// 设置 <c>PEAKCAN_MCP_E2E_EXE</c> 后，源目录就是发布脚本产出的 mcp/；
/// 未设置时用本机最新的 build 输出。
/// </para>
/// </summary>
public sealed class DistributionSmokeTests
{
    private static readonly string[] RequiredFiles =
    [
        "peakcan-mcp.exe",
        "peakcan-mcp.dll",
        "peakcan-mcp.runtimeconfig.json",
        Path.Combine("profiles", "base", "autosar-cannm@4.1.3.nmstd.yaml"),
        Path.Combine("profiles", "oem", "geely-cv@2.0.nmstd.yaml"),
    ];

    private static readonly string[] TempTerms = ["temp"];

    private static string Fixture(string name) =>
        Path.GetFullPath(Path.Combine("Fixtures", "Can", name));

    private static JsonObject Result(JsonObject reply) => reply["result"]!.AsObject();

    private static string Text(JsonObject callResult) =>
        callResult["content"]!.AsArray()[0]!["text"]!.GetValue<string>();

    [Fact]
    public async Task CopiedMcpDirectory_StartsAndServesTools()
    {
        var sourceDir = Path.GetDirectoryName(McpExeLocator.Find())!;
        var tempDir = Path.Combine(
            Path.GetTempPath(), "peakcan-mcp-dist", Guid.NewGuid().ToString("N"));
        CopyDirectory(sourceDir, tempDir);

        try
        {
            foreach (var relative in RequiredFiles)
            {
                File.Exists(Path.Combine(tempDir, relative)).Should().BeTrue(
                    $"复制后的目录缺少 {relative}；分发时必须整目录复制");
            }

            await using (var server = StdioServer.Start(Path.Combine(tempDir, "peakcan-mcp.exe")))
            {
                var init = Result(await server.RequestAsync("initialize", new
                {
                    protocolVersion = "2025-11-25",
                    capabilities = new { },
                    clientInfo = new { name = "dist-smoke", version = "1.0" },
                }));
                init["serverInfo"]!["name"]!.GetValue<string>().Should().Be("peakcan-mcp");
                init["serverInfo"]!["version"]!.GetValue<string>().Should().Be(
                    typeof(PeakCan.Host.Mcp.ToolCatalog).Assembly.GetName().Version!.ToString(3));
                await server.NotifyAsync("notifications/initialized");

                var tools = Result(await server.RequestAsync("tools/list", new { }))["tools"]!.AsArray();
                tools.Count.Should().Be(20);
                tools.Select(t => t!["name"]!.GetValue<string>()).Distinct().Count().Should().Be(20);
                tools.Select(t => t!["name"]!.GetValue<string>()).Should().Contain("query_evidence");

                var dbcReply = Result(await server.RequestAsync("tools/call", new
                {
                    name = "load_dbc",
                    arguments = new { path = Fixture("pure_electric_v4.6.dbc") },
                }));
                JsonNode.Parse(Text(dbcReply))!["ok"]!.GetValue<bool>().Should().BeTrue();

                var traceReply = Result(await server.RequestAsync("tools/call", new
                {
                    name = "load_trace",
                    arguments = new { path = Fixture("Logging.asc") },
                }));
                var loaded = JsonNode.Parse(Text(traceReply))!;
                loaded["ok"]!.GetValue<bool>().Should().BeTrue();

                var searchReply = Result(await server.RequestAsync("tools/call", new
                {
                    name = "search_signals",
                    arguments = new { terms = TempTerms },
                }));
                searchReply["isError"]!.GetValue<bool>().Should().BeFalse();

                var search = JsonNode.Parse(Text(searchReply))!;
                var firstKey = search["results"]!.AsArray()[0]!["signal_key"]!.GetValue<string>();
                var sampleReply = Result(await server.RequestAsync("tools/call", new
                {
                    name = "sample_signals_at",
                    arguments = new
                    {
                        signal_keys = new[] { firstKey },
                        timestamps = new[] { loaded["duration"]!.GetValue<double>() / 2 },
                    },
                }));
                sampleReply["isError"]!.GetValue<bool>().Should().BeFalse();
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.GetFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        foreach (var directory in Directory.GetDirectories(source))
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    }
}
