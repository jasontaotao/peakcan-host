using System.Text.Json.Nodes;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.E2E;

public sealed class StdioEndToEndTests
{
    private static readonly string[] TempTerms = ["temp"];

    private static string FindExe()
    {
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

    private static string Fixture(string name) =>
        Path.GetFullPath(Path.Combine("Fixtures", "Can", name));

    private static JsonObject Result(JsonObject reply) => reply["result"]!.AsObject();

    private static string Text(JsonObject callResult) =>
        callResult["content"]!.AsArray()[0]!["text"]!.GetValue<string>();

    [Fact]
    public async Task FullFlow_LoadAnalyzeReset()
    {
        await using var server = StdioServer.Start(FindExe());

        var init = Result(await server.RequestAsync("initialize", new
        {
            protocolVersion = "2025-11-25",
            capabilities = new { },
            clientInfo = new { name = "e2e", version = "1.0" },
        }));
        init["instructions"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
        init["instructions"]!.GetValue<string>().Should().Contain("sample_signals_at");
        await server.NotifyAsync("notifications/initialized");

        var tools = Result(await server.RequestAsync("tools/list", new { }))["tools"]!.AsArray();
        tools.Count.Should().Be(19);
        tools.Select(t => t!["name"]!.GetValue<string>()).Distinct().Count().Should().Be(19);

        // 未加载 DBC：分析工具必须明确报错，不能返回空数组。
        var beforeDbc = Result(await server.RequestAsync("tools/call", new
        {
            name = "search_signals",
            arguments = new { terms = TempTerms },
        }));
        beforeDbc["isError"]!.GetValue<bool>().Should().BeTrue();
        Text(beforeDbc).Should().Contain("DBC");

        var dbc = Result(await server.RequestAsync("tools/call", new
        {
            name = "load_dbc",
            arguments = new { path = Fixture("pure_electric_v4.6.dbc") },
        }));
        JsonNode.Parse(Text(dbc))!["ok"]!.GetValue<bool>().Should().BeTrue();

        var loaded = JsonNode.Parse(Text(Result(await server.RequestAsync("tools/call", new
        {
            name = "load_trace",
            arguments = new { path = Fixture("Logging.asc") },
        }))))!;
        loaded["ok"]!.GetValue<bool>().Should().BeTrue();
        loaded["channels"]!.AsArray().Count.Should().BeGreaterThan(0);

        var duplicate = JsonNode.Parse(Text(Result(await server.RequestAsync("tools/call", new
        {
            name = "load_trace",
            arguments = new { path = Fixture("Logging.asc") },
        }))))!;
        duplicate["duplicate"]!.GetValue<bool>().Should().BeTrue();

        var search = Result(await server.RequestAsync("tools/call", new
        {
            name = "search_signals",
            arguments = new { terms = TempTerms },
        }));
        search["isError"]!.GetValue<bool>().Should().BeFalse();
        Text(search).Should().Contain("signal");

        // spec §9：端到端至少覆盖 3 个分析工具；search_signals 之外的另两个。
        var traceInfoReply = Result(await server.RequestAsync("tools/call", new
        {
            name = "get_trace_info",
            arguments = new { },
        }));
        traceInfoReply["isError"]!.GetValue<bool>().Should().BeFalse();
        var traceInfo = JsonNode.Parse(Text(traceInfoReply))!;
        traceInfo["source_count"]!.GetValue<int>().Should().Be(1);
        traceInfo["total_duration"]!.GetValue<double>().Should().BeGreaterThan(0);

        var dbcInfoReply = Result(await server.RequestAsync("tools/call", new
        {
            name = "get_dbc_info",
            arguments = new { },
        }));
        dbcInfoReply["isError"]!.GetValue<bool>().Should().BeFalse();
        var dbcInfo = JsonNode.Parse(Text(dbcInfoReply))!;
        dbcInfo["message_count"]!.GetValue<int>().Should().BeGreaterThan(0);
        dbcInfo["signal_count"]!.GetValue<int>().Should().BeGreaterThan(0);

        // spec §9：分析链路——search_signals 的 signal_key 直接喂给
        // analyze_timing_sequence，窗口取 load_trace 返回的 duration。
        var firstSignalKey = JsonNode.Parse(Text(search))!["results"]!
            .AsArray()[0]!["signal_key"]!.GetValue<string>();
        var sampleReply = Result(await server.RequestAsync("tools/call", new
        {
            name = "sample_signals_at",
            arguments = new
            {
                signal_keys = new[] { firstSignalKey },
                timestamps = new[] { loaded["duration"]!.GetValue<double>() / 2 },
            },
        }));
        sampleReply["isError"]!.GetValue<bool>().Should().BeFalse();
        var sampleJson = JsonNode.Parse(Text(sampleReply))!;
        sampleJson["signals"].Should().BeOfType<JsonArray>();
        sampleJson["backend_info"]!["source_count"]!.GetValue<int>().Should().Be(1);
        var timing = Result(await server.RequestAsync("tools/call", new
        {
            name = "analyze_timing_sequence",
            arguments = new
            {
                signal_keys = new[] { firstSignalKey },
                t_start = 0,
                t_end = loaded["duration"]!.GetValue<double>(),
            },
        }));
        timing["isError"]!.GetValue<bool>().Should().BeFalse();
        var timingJson = JsonNode.Parse(Text(timing))!;
        timingJson["events"].Should().BeOfType<System.Text.Json.Nodes.JsonArray>();

        // 卸载唯一源：master 必须回退为空（spec §6.5）。
        var removed = JsonNode.Parse(Text(Result(await server.RequestAsync("tools/call", new
        {
            name = "remove_trace",
            arguments = new { source_id = loaded["source_id"]!.GetValue<string>() },
        }))))!;
        removed["ok"]!.GetValue<bool>().Should().BeTrue();
        removed["master_after"].Should().BeNull();

        var reset = JsonNode.Parse(Text(Result(await server.RequestAsync("tools/call", new
        {
            name = "reset_session",
            arguments = new { },
        }))))!;
        reset["ok"]!.GetValue<bool>().Should().BeTrue();

        var list = JsonNode.Parse(Text(Result(await server.RequestAsync("tools/call", new
        {
            name = "list_loaded_sources",
            arguments = new { },
        }))))!;
        list["traces"]!.AsArray().Count.Should().Be(0);
        list["dbc"].Should().BeNull();
    }
}
