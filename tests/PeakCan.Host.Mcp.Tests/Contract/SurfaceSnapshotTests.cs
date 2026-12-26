using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.Nm;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Mcp.Tools;

namespace PeakCan.Host.Mcp.Tests.Contract;

/// <summary>
/// MCP 表面快照：<c>initialize.instructions</c> 与 <c>tools/list</c> 暴露的
/// 工具名、描述、入参 schema 一旦漂移就必须显式更新快照。这样改了工具语义
/// 却忘了同步 MCP 侧文案时，CI 会红，而不是等 agent 用错才发现。
/// <para>
/// 更新方式：设置 <c>PEAKCAN_MCP_UPDATE_SNAPSHOT=1</c> 后重跑本测试，
/// 然后人工检查快照 diff 是否确实是有意的变更。
/// </para>
/// </summary>
public sealed class SurfaceSnapshotTests
{
    private const string UpdateEnvVar = "PEAKCAN_MCP_UPDATE_SNAPSHOT";
    private const string SnapshotRelativePath = "Fixtures/Contract/mcp-surface.snapshot.json";

    [Fact]
    public async Task ToolSurface_MatchesCheckedInSnapshot()
    {
        var actual = await BuildSurfaceAsync();

        if (Environment.GetEnvironmentVariable(UpdateEnvVar) == "1")
        {
            var json = actual.ToJsonString(new JsonSerializerOptions { WriteIndented = true })
                + Environment.NewLine;

            var repoSnapshot = FindRepoSnapshotPath();
            Directory.CreateDirectory(Path.GetDirectoryName(repoSnapshot)!);
            File.WriteAllText(repoSnapshot, json);

            // 同步写输出目录里的副本：更新后若用 --no-build 复跑，比较的才是同一份内容。
            var outputSnapshot = Path.GetFullPath(SnapshotRelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(outputSnapshot)!);
            File.WriteAllText(outputSnapshot, json);
            return;
        }

        var snapshotPath = Path.GetFullPath(SnapshotRelativePath);
        File.Exists(snapshotPath).Should().BeTrue(
            $"缺少快照 {snapshotPath}；设置 {UpdateEnvVar}=1 重跑以生成");

        var expected = JsonNode.Parse(await File.ReadAllTextAsync(snapshotPath))!.AsObject();
        Compare(expected, actual);
    }

    private static async Task<JsonObject> BuildSurfaceAsync()
    {
        await using var store = new HeadlessTraceStore();
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var noProfilesRoot = Path.Combine(
            Path.GetTempPath(), "peakcan-mcp-tests", Guid.NewGuid().ToString("N"));
        var nm = new NmAnalysisService(store, dbc)
        {
            // 与字段契约测试同口径：隔离本机 profile，快照只反映代码本身。
            AppDataProfilesRoot = noProfilesRoot,
            InstallProfilesRoot = noProfilesRoot,
        };
        using var ctx = new HeadlessChatToolContext(store, dbc, nm);
        var session = new SessionTools(store, dbc, ctx);
        var catalog = ToolCatalog.Build(ctx, session, new HeadlessEvidenceQuery(store));

        var tools = new JsonArray();
        foreach (var tool in catalog.Tools.OrderBy(t => t.Name, StringComparer.Ordinal))
        {
            tools.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description ?? "",
                ["inputSchema"] = JsonNode.Parse(tool.InputSchema.GetRawText()),
            });
        }

        return new JsonObject
        {
            ["instructions"] = Instructions.Text,
            ["tools"] = tools,
        };
    }

    private static void Compare(JsonObject expected, JsonObject actual)
    {
        actual["instructions"]!.GetValue<string>().Should().Be(
            expected["instructions"]!.GetValue<string>(),
            "initialize.instructions 变了；同步更新 Instructions.cs、docs/mcp-usage.md 与快照");

        var expectedTools = expected["tools"]!.AsArray();
        var actualTools = actual["tools"]!.AsArray();

        actualTools.Select(t => t!["name"]!.GetValue<string>()).Should().Equal(
            expectedTools.Select(t => t!["name"]!.GetValue<string>()),
            "tools/list 的工具集合变了；检查 ToolCatalog 与桌面清单对账测试");

        foreach (var expectedTool in expectedTools)
        {
            var name = expectedTool!["name"]!.GetValue<string>();
            var actualTool = actualTools
                .Single(t => t!["name"]!.GetValue<string>() == name)!;

            actualTool["description"]!.GetValue<string>().Should().Be(
                expectedTool["description"]!.GetValue<string>(),
                $"工具 {name} 的描述变了；先确认语义，再更新快照");

            JsonNode.DeepEquals(actualTool["inputSchema"], expectedTool["inputSchema"])
                .Should().BeTrue(
                    $"工具 {name} 的 inputSchema 变了；这是破坏性接口变更，先检查调用方");
        }
    }

    private static string FindRepoSnapshotPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        dir.Should().NotBeNull("repo root must be locatable from the test bin directory");
        return Path.Combine(
            dir!.FullName, "tests", "PeakCan.Host.Mcp.Tests",
            "Fixtures", "Contract", "mcp-surface.snapshot.json");
    }
}
