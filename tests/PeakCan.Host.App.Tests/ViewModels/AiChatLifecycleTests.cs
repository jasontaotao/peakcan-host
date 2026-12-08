using System.Collections.ObjectModel;
using System.IO;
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
/// 对话生命周期（子 spec §5.1「<c>_chatCts</c> 生命周期改造」）。
/// <para>
/// 对话 VM 变单例后，**窗口关闭 ≠ 对话结束**：关掉 TraceViewer 不应取消在途聊天，
/// 否则用户在 AI 视图里继续看的回答会莫名其妙断掉。
/// 取消只发生在应用退出（DI 释放单例）或用户显式停止。
/// </para>
/// </summary>
public class AiChatLifecycleTests
{
    private static (AiConversationViewModel Ai, TraceChatToolContext Ctx) Build()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var nm = new NmAnalysisService(new PeakCan.Host.App.Services.Trace.SessionSourcesAdapter(registry, session), dbc);
        var ctx = new TraceChatToolContext(session, registry, dbc, nm);
        return (new AiConversationViewModel(ctx, ctx, NullLogger<AiConversationViewModel>.Instance), ctx);
    }

    private static TraceViewerViewModel NewTraceViewer(
        AiConversationViewModel ai, TraceChatToolContext ctx)
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var lib = new TraceSessionLibrary(
            Path.Combine(Path.GetTempPath(), $"lifecycle-{Guid.NewGuid():N}.tmtrace"),
            NullLogger<TraceSessionLibrary>.Instance);
        return new TraceViewerViewModel(
            session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance, lib,
            aiConversation: ai, chatToolContext: ctx);
    }

    [Fact]
    public async Task Closing_TraceViewer_Does_Not_Cancel_InFlight_Chat()
    {
        var (ai, ctx) = Build();
        var provider = new BlockingChatProvider();
        // 用反射注入 provider：生产路径由 DI 给，测试构造没有这个参数位。
        var vm = new AiConversationViewModel(
            ctx, ctx, NullLogger<AiConversationViewModel>.Instance, chatProvider: provider);
        var traceViewer = NewTraceViewer(vm, ctx);

        vm.ChatInput = "开始一个长回答";
        var send = vm.SendMessageCommand.ExecuteAsync(null);
        await provider.Started;

        vm.IsChatBusy.Should().BeTrue("对话在途");

        // 关窗：TraceViewer 是 transient，Dispose 不得碰单例对话的 CTS。
        traceViewer.Dispose();

        vm.IsChatBusy.Should().BeTrue("关窗不等于结束对话，在途请求必须继续");
        provider.Release();
        await send;

        vm.ChatMessages.Should().HaveCount(2);
        vm.ChatMessages[1].Content.Should().Contain("完整回答",
            "关窗后回答仍应完整到达");
    }

    [Fact]
    public async Task Disposing_The_Conversation_Cancels_InFlight_Chat()
    {
        // 应用退出：DI 释放单例 → Dispose 必须取消在途请求，否则进程退出前还挂着 HTTP 请求。
        // 4e-4 §3.4：所有等待都有 5 秒上限；「不取消」表现为 TimeoutException 红，不是挂死。
        var (_, ctx) = Build();
        var provider = new BlockingChatProvider();
        var vm = new AiConversationViewModel(
            ctx, ctx, NullLogger<AiConversationViewModel>.Instance, chatProvider: provider);

        vm.ChatInput = "开始一个长回答";
        var send = vm.SendMessageCommand.ExecuteAsync(null);
        await provider.Started.WaitAsync(TimeSpan.FromSeconds(5));

        vm.Dispose();

        await provider.Cancelled.WaitAsync(TimeSpan.FromSeconds(5));
        await send.WaitAsync(TimeSpan.FromSeconds(5));

        vm.IsChatBusy.Should().BeFalse("取消后必须复位忙碌态");
        // 取消后不得出现回答内容。空 streaming 气泡的清理不在本批范围，
        // 所以只断言内容为空，不断言消息条数。
        vm.ChatMessages.Skip(1).Should().OnlyContain(m => m.Content == "");
        vm.Invoking(x => x.Dispose()).Should().NotThrow("Dispose 必须幂等");
    }

    private sealed class BlockingChatProvider : IChatProvider
    {
        private readonly TaskCompletionSource _started =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancelled =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string DisplayName => "Blocking";
        public Task Started => _started.Task;
        public Task Cancelled => _cancelled.Task;
        public void Release() => _release.TrySetResult();

        public async IAsyncEnumerable<ChatUpdate> ChatStreamingAsync(
            IReadOnlyList<ChatMessage> messages,
            IReadOnlyList<ChatToolDefinition> tools,
            [EnumeratorCancellation] CancellationToken ct)
        {
            _started.TrySetResult();
            try
            {
                await _release.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 明确观察取消，不能用「发送完成」代替。
                _cancelled.TrySetResult();
                throw;
            }
            yield return new ChatUpdate.PartialDelta("完整回答");
            yield return new ChatUpdate.Done();
        }
    }
}
