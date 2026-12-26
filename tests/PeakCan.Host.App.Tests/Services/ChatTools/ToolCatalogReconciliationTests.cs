using System.Collections.ObjectModel;
using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services.Nm;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.Evidence;
using PeakCan.Host.Analysis.Nm;
using PeakCan.Host.Mcp;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Mcp.Tools;
using PeakCan.HIL.Core.Analysis.Chat;

namespace PeakCan.Host.App.Tests.Services.ChatTools;

/// <summary>
/// 桌面端与 MCP 端工具清单对账。
/// <para>
/// 两端 new 的是同一批 Analysis 工具类，但清单是两份手写代码。任何一端新增
/// 工具、或共享工具被误删时，这里会强制维护者回答“它属于桌面专属、MCP 专属，
/// 还是两端共享”，避免新增能力只在一端生效却无人察觉。
/// </para>
/// </summary>
public sealed class ToolCatalogReconciliationTests
{
    private static readonly string[] DesktopOnly =
    [
        "add_to_group",
        "create_group",
        "get_anchor_info",
        "propose_to_watch_list",
        "remove_from_group",
        "remove_from_watch_list",
        "seek_to",
        "set_group_notes",
        "set_signal_alias",
    ];

    private static readonly string[] McpOnly =
    [
        "list_loaded_sources",
        "load_dbc",
        "load_trace",
        "remove_trace",
        "reset_session",
        "sample_signals_at",
    ];

    [Fact]
    public async Task DesktopAndMcpToolLists_Reconcile()
    {
        var desktop = GetDesktopToolNames();
        await using var store = new HeadlessTraceStore();
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var nm = new NmAnalysisService(store, dbc);
        using var mcpCtx = new HeadlessChatToolContext(store, dbc, nm);
        var catalog = ToolCatalog.Build(
            mcpCtx, new SessionTools(store, dbc, mcpCtx), new HeadlessEvidenceQuery(store));
        var mcp = catalog.Tools.Select(t => t.Name).OrderBy(n => n).ToArray();

        desktop.Should().HaveCount(23, "桌面 BuildChatTools 的清单规模变了；先分类再改断言");
        mcp.Should().HaveCount(20, "MCP ToolCatalog 的清单规模变了；先分类再改断言");

        desktop.Intersect(mcp).Should().HaveCount(14,
            "两端共享的 Analysis 工具应保持 14 个");

        desktop.Except(mcp).OrderBy(n => n).Should().BeEquivalentTo(
            DesktopOnly,
            "桌面独有的必须全部是 UI 会话工具（watch list / 分组 / 锚点 / 别名）");

        mcp.Except(desktop).OrderBy(n => n).Should().BeEquivalentTo(
            McpOnly,
            "MCP 独有的必须全部是 headless 会话工具或 sample_signals_at");
    }

    private static string[] GetDesktopToolNames()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var nm = new NmAnalysisService(
            new SessionSourcesAdapter(registry, session), dbc);
        var ctx = new TraceChatToolContext(session, registry, dbc, nm);

        // chatTools 传空，避免构造时先建一遍；这里要验证的是生产路径的
        // 私有 BuildChatTools 本身，而不是另一份手工清单。
        using var vm = new AiConversationViewModel(
            ctx, ctx, NullLogger<AiConversationViewModel>.Instance,
            chatTools: Array.Empty<IChatTool>(),
            evidenceQuery: Substitute.For<IEvidenceQuery>());
        var method = typeof(AiConversationViewModel).GetMethod(
            "BuildChatTools", BindingFlags.Instance | BindingFlags.NonPublic);
        method.Should().NotBeNull("AiConversationViewModel.BuildChatTools 仍是桌面工具的唯一装配点");
        var tools = (IReadOnlyList<IChatTool>)method!.Invoke(vm, null)!;
        return tools.Select(t => t.Definition.Name).OrderBy(n => n).ToArray();
    }
}
