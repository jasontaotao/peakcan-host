using FluentAssertions;
using ModelContextProtocol.Protocol;
using PeakCan.HIL.Core.Analysis.Chat;
using PeakCan.Host.Mcp.Adapter;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.Adapter;

public sealed class McpToolAdapterTests
{
    [Fact]
    public async Task SerialGate_RunsCallersOneAtATime()
    {
        var gate = new SerialGate();
        var active = 0;
        var maxActive = 0;
        var tasks = Enumerable.Range(0, 8).Select(async _ =>
        {
            using var lease = await gate.EnterAsync(default);
            var now = Interlocked.Increment(ref active);
            InterlockedMax(ref maxActive, now);
            await Task.Delay(20);
            Interlocked.Decrement(ref active);
        });
        await Task.WhenAll(tasks);
        maxActive.Should().Be(1);
    }

    [Fact]
    public async Task InvokeAsync_AnalyzeTiming_TruncatesLargeEventList()
    {
        var events = string.Join(",", Enumerable.Range(0, 250).Select(i => $"{{\"i\":{i}}}"));
        var tool = new FakeTool("analyze_timing_sequence",
            $$"""{"events":[{{events}}],"total_events":250}""");

        var result = await McpToolAdapter.InvokeAsync("analyze_timing_sequence", tool, "{}", default);
        var text = ((TextContentBlock)result.Content[0]).Text;
        var node = System.Text.Json.Nodes.JsonNode.Parse(text)!;
        node["events"]!.AsArray().Count.Should().Be(200);
        node["truncated"]!.GetValue<bool>().Should().BeTrue();
        node["total_events"]!.GetValue<int>().Should().Be(250);
        result.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task InvokeAsync_AnalyzeTiming_TruncatesLongSequenceSummary()
    {
        var summary = new string('A', 20_000);
        var tool = new FakeTool("analyze_timing_sequence",
            $$"""{"events":[],"sequence_summary":"{{summary}}"}""");

        var result = await McpToolAdapter.InvokeAsync("analyze_timing_sequence", tool, "{}", default);
        var text = ((TextContentBlock)result.Content[0]).Text;
        // 原响应约 20 KB；截断后应远小于它。
        text.Length.Should().BeLessThan(10_000);

        var node = System.Text.Json.Nodes.JsonNode.Parse(text)!;
        var value = node["sequence_summary"]!.GetValue<string>();
        value.Should().EndWith("…(truncated)");
        value.Length.Should().Be(8192 + "…(truncated)".Length);
        result.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task InvokeAsync_GetSignalOverview_TruncatesNestedEvents()
    {
        var events = string.Join(",", Enumerable.Range(0, 250).Select(i => $"{{\"i\":{i}}}"));
        var tool = new FakeTool("get_signal_overview",
            $$"""{"signals":[{"key":"0x1.A","events":[{{events}}]}]}""");

        var result = await McpToolAdapter.InvokeAsync("get_signal_overview", tool, "{}", default);
        var text = ((TextContentBlock)result.Content[0]).Text;
        var node = System.Text.Json.Nodes.JsonNode.Parse(text)!;
        var signal = node["signals"]!.AsArray()[0]!.AsObject();
        signal["events"]!.AsArray().Count.Should().Be(200);
        signal["truncated"]!.GetValue<bool>().Should().BeTrue();
        signal["total_events"]!.GetValue<int>().Should().Be(250);
        result.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task InvokeAsync_TopLevelError_MarksIsError()
    {
        var tool = new FakeTool("search_signals", """{"error":"no dbc","hint":"load_dbc"}""");
        var result = await McpToolAdapter.InvokeAsync("search_signals", tool, "{}", default);
        result.IsError.Should().BeTrue();
    }

    [Fact]
    public async Task InvokeAsync_NestedError_StaysSuccess()
    {
        var tool = new FakeTool("get_signal_overview",
            """{"signals":[{"key":"0x1.A","error":"no frames"}]}""");
        var result = await McpToolAdapter.InvokeAsync("get_signal_overview", tool, "{}", default);
        result.IsError.Should().BeFalse();
    }

    private sealed class FakeTool(string name, string response) : IChatTool
    {
        public string Name => name;
        public ChatToolDefinition Definition { get; } =
            new(name, "test", System.Text.Json.Nodes.JsonNode.Parse("""{"type":"object"}""")!);
        public Task<string> ExecuteAsync(string argsJson, CancellationToken ct) =>
            Task.FromResult(response);
    }

    internal static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = target) < value && Interlocked.CompareExchange(ref target, value, current) != current) { }
    }
}
