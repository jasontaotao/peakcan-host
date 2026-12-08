using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services.Nm;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core.Analysis.Chat;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// 对话主循环（发送 / 多轮工具调用 / 错误处理）。
/// <para>
/// 4e-1：逻辑已整体迁入单例 <see cref="AiConversationViewModel"/>
/// （子 spec §5），测试对象随之迁移。TraceViewer 窗口侧只保留转发层。
/// </para>
/// </summary>
public class ChatFlowTests
{
    private static AiConversationViewModel BuildVm(IChatProvider? provider, params IChatTool[] tools)
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbcService = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var nm = new NmAnalysisService(new PeakCan.Host.App.Services.Trace.SessionSourcesAdapter(registry, session), dbcService);
        var ctx = new TraceChatToolContext(session, registry, dbcService, nm);
        return new AiConversationViewModel(
            ctx, ctx, NullLogger<AiConversationViewModel>.Instance,
            chatProvider: provider, chatTools: tools);
    }

    [Fact]
    public async Task PlainText_Reply_Adds_User_And_Assistant_Bubbles()
    {
        var provider = new FakeChatProvider();
        provider.EnqueueRound(new ChatUpdate.PartialDelta("Hello"), new ChatUpdate.Done());
        var vm = BuildVm(provider);

        vm.ChatInput = "hi";
        await vm.SendMessageCommand.ExecuteAsync(null);

        vm.ChatMessages.Should().HaveCount(2);
        vm.ChatMessages[0].IsUser.Should().BeTrue();
        vm.ChatMessages[0].Content.Should().Be("hi");
        vm.ChatMessages[1].IsAssistant.Should().BeTrue();
        vm.ChatMessages[1].Content.Should().Be("Hello");
        vm.ChatMessages[1].IsStreaming.Should().BeFalse();
    }

    [Fact]
    public async Task ToolCall_Round_Executes_Tool_And_Replies_Next_Round()
    {
        var provider = new FakeChatProvider();
        provider.EnqueueRound(new ChatUpdate.ToolCallRoundDone(new[]
        {
            new ChatToolCall("call_1", "get_anchor_info", "{}"),
        }));
        provider.EnqueueRound(new ChatUpdate.PartialDelta("分析完成"), new ChatUpdate.Done());

        var tool = new FakeChatTool("get_anchor_info", """{"green_ts":12.0}""");
        var vm = BuildVm(provider, tool);

        vm.ChatInput = "看看锚点";
        await vm.SendMessageCommand.ExecuteAsync(null);

        // user + assistant(round1, empty) + tool_log + assistant(round2)
        vm.ChatMessages.Should().HaveCount(4);
        vm.ChatMessages[0].IsUser.Should().BeTrue();
        vm.ChatMessages[1].IsAssistant.Should().BeTrue();
        vm.ChatMessages[2].IsToolLog.Should().BeTrue();
        vm.ChatMessages[2].Tools.Should().HaveCount(1);
        vm.ChatMessages[2].Tools[0].Name.Should().Be("get_anchor_info");
        vm.ChatMessages[2].Tools[0].Result.Should().Contain("green_ts");
        vm.ChatMessages[3].IsAssistant.Should().BeTrue();
        vm.ChatMessages[3].Content.Should().Be("分析完成");

        tool.ExecuteCount.Should().Be(1);
    }

    [Fact]
    public async Task Error_Update_Stops_Loop_And_Shows_Message()
    {
        var provider = new FakeChatProvider();
        provider.EnqueueRound(
            new ChatUpdate.PartialDelta("partial"),
            new ChatUpdate.Error("API key invalid"));
        var vm = BuildVm(provider);

        vm.ChatInput = "hi";
        await vm.SendMessageCommand.ExecuteAsync(null);

        vm.ChatMessages.Should().HaveCount(2);
        vm.ChatMessages[1].IsAssistant.Should().BeTrue();
        vm.ChatMessages[1].Content.Should().Contain("partial");
        vm.ChatMessages[1].Content.Should().Contain("API key invalid");
    }

    [Fact]
    public async Task Missing_Provider_Shows_Error_And_Does_Not_Hang_Busy()
    {
        var vm = BuildVm(provider: null);

        vm.ChatInput = "hi";
        await vm.SendMessageCommand.ExecuteAsync(null);

        vm.IsChatBusy.Should().BeFalse();
        vm.ErrorMessage.Should().Contain("Provider");
        vm.ChatMessages.Should().BeEmpty();
    }

    [Fact]
    public async Task ClearChat_Empties_Messages()
    {
        var provider = new FakeChatProvider();
        provider.EnqueueRound(new ChatUpdate.PartialDelta("a"), new ChatUpdate.Done());
        var vm = BuildVm(provider);
        vm.ChatInput = "hi";
        await vm.SendMessageCommand.ExecuteAsync(null);

        vm.ClearChatCommand.Execute(null);

        vm.ChatMessages.Should().BeEmpty();
        vm.HasNoMessages.Should().BeTrue();
    }

    [Fact]
    public async Task SendSuggestion_Fills_Input_And_Sends()
    {
        var provider = new FakeChatProvider();
        provider.EnqueueRound(new ChatUpdate.PartialDelta("ok"), new ChatUpdate.Done());
        var vm = BuildVm(provider);

        vm.SendSuggestionCommand.Execute("建议问题");

        vm.ChatMessages.Should().HaveCount(2);
        vm.ChatMessages[0].Content.Should().Be("建议问题");
    }

    private sealed class FakeChatProvider : IChatProvider
    {
        private readonly Queue<List<ChatUpdate>> _rounds = new();
        public string DisplayName => "Fake";

        public void EnqueueRound(params ChatUpdate[] updates) => _rounds.Enqueue(updates.ToList());

        public async IAsyncEnumerable<ChatUpdate> ChatStreamingAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ChatToolDefinition> tools,
            [EnumeratorCancellation] CancellationToken ct)
        {
            var round = _rounds.Dequeue();
            foreach (var u in round)
            {
                await Task.Yield();
                yield return u;
            }
        }
    }

    private sealed class FakeChatTool(string name, string result) : IChatTool
    {
        public int ExecuteCount { get; private set; }
        public string Name => name;
        public ChatToolDefinition Definition { get; } = new(
            name, "fake", """{"type":"object","properties":{}}""");

        public Task<string> ExecuteAsync(string argsJson, CancellationToken ct)
        {
            ExecuteCount++;
            return Task.FromResult(result);
        }
    }
}
