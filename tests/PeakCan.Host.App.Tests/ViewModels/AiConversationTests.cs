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
using PeakCan.Host.App.Workspace.Context;
using PeakCan.HIL.Core.Analysis.Chat;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// 单例对话 VM（子 spec §5）。核心契约：
/// <list type="bullet">
///   <item>Handoff **只暂存**，不追加消息、不自动发送。</item>
///   <item>发送时才把证据挂到**那一条** user 消息上——消息数不能翻倍。</item>
///   <item>后续选帧不改写旧消息的证据（§13.2#6）。</item>
///   <item>系统提示按序列出全部快照，且不禁止跨快照比较。</item>
/// </list>
/// </summary>
public class AiConversationTests
{
    private static AiConversationViewModel BuildVm(
        IChatProvider? provider = null, params IChatTool[] tools)
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var nm = new NmAnalysisService(new PeakCan.Host.App.Services.Trace.SessionSourcesAdapter(registry, session), dbc);
        var ctx = new TraceChatToolContext(session, registry, dbc, nm);
        return new AiConversationViewModel(
            ctx, ctx, NullLogger<AiConversationViewModel>.Instance,
            chatProvider: provider, chatTools: tools);
    }

    private static HandoffEvidence Evidence(string id)
        => new(id, HandoffOrigin.Trace, "ses-001", null, 0x51,
               new TimeRange(1UL, 1UL),
               new TraceSelected(0x7E8, false, 1UL, "M", null),
               Array.Empty<ResourceRef>(), null);

    // ---- Handoff 不自动发送 ----

    [Fact]
    public void AcceptChatHandoff_Prefills_But_Does_Not_Append_A_Message()
    {
        var vm = BuildVm();

        vm.AcceptChatHandoff(Evidence("ev_1"), "分析这一帧", "提示");

        vm.ChatMessages.Should().BeEmpty("Handoff 不自动发送，也不该凭空追加消息");
        vm.ChatInput.Should().Be("分析这一帧");
        vm.ChatPrefillHint.Should().Be("提示");
        vm.HasChatPrefillHint.Should().BeTrue();
    }

    [Fact]
    public void AcceptChatHandoff_Requests_Focus()
    {
        var vm = BuildVm();
        var before = vm.ChatInputFocusTicket;

        vm.AcceptChatHandoff(Evidence("ev_1"), "q", "h");

        vm.ChatInputFocusTicket.Should().Be(before + 1);
    }

    // ---- 发送时挂到那一条消息 ----

    [Fact]
    public async Task Send_Attaches_Evidence_To_The_Single_User_Message()
    {
        var provider = new FakeChatProvider();
        provider.EnqueueRound(new ChatUpdate.PartialDelta("ok"), new ChatUpdate.Done());
        var vm = BuildVm(provider);
        var snapshot = Evidence("ev_1");
        vm.AcceptChatHandoff(snapshot, "分析这一帧", "h");

        await vm.SendMessageCommand.ExecuteAsync(null);

        vm.ChatMessages.Should().HaveCount(2, "只有一条 user + 一条 assistant，不能出现两条用户消息");
        vm.ChatMessages[0].IsUser.Should().BeTrue();
        vm.ChatMessages[0].Evidence.Should().ContainSingle().Which.Should().BeSameAs(snapshot);
        vm.ChatMessages[1].Evidence.Should().BeEmpty();
    }

    [Fact]
    public async Task Send_Without_Handoff_Attaches_No_Evidence()
    {
        var provider = new FakeChatProvider();
        provider.EnqueueRound(new ChatUpdate.PartialDelta("ok"), new ChatUpdate.Done());
        var vm = BuildVm(provider);

        vm.ChatInput = "普通问题";
        await vm.SendMessageCommand.ExecuteAsync(null);

        vm.ChatMessages[0].Evidence.Should().BeEmpty();
    }

    [Fact]
    public void Clearing_The_Draft_Drops_The_Pending_Evidence()
    {
        // 用户 Handoff 后改主意、清空输入不发送：暂存证据必须一起清，
        // 否则下次发送会误挂旧快照。
        var vm = BuildVm();
        vm.AcceptChatHandoff(Evidence("ev_1"), "q", "h");

        vm.ChatInput = "";

        vm.HasPendingHandoff.Should().BeFalse("清空草稿即放弃本次 Handoff");
    }

    [Fact]
    public async Task Nm_Prefill_After_Handoff_Drops_The_Pending_Evidence()
    {
        // 真实串味场景：用户先 Handoff 了 UDS 报告 A，又从 NM 面板点「在 AI 中解读」。
        // NM 那条提问跟 A 毫无关系，绝不能挂上 A 的证据——否则 AI 会拿一份
        // 用户没选的快照去解释 NM 事件。
        var provider = new FakeChatProvider();
        provider.EnqueueRound(new ChatUpdate.PartialDelta("ok"), new ChatUpdate.Done());
        var vm = BuildVm(provider);
        var handoff = Evidence("ev_uds_a");

        vm.AcceptChatHandoff(handoff, "解读这个 UDS 事务", "h");
        vm.ReplaceDraft("解读这条 NM 事件", "nm");     // NM 面板走的入口
        await vm.SendMessageCommand.ExecuteAsync(null);

        vm.HasPendingHandoff.Should().BeFalse();
        vm.ChatMessages[0].Content.Should().Be("解读这条 NM 事件");
        vm.ChatMessages[0].Evidence.Should().BeEmpty(
            "NM 预填不是 Handoff，不能继承上一份快照");
    }

    [Fact]
    public async Task Suggestion_After_Handoff_Drops_The_Pending_Evidence()
    {
        // 同上，走欢迎页建议按钮（SendSuggestion 内部也调 ReplaceDraft）。
        // SendSuggestion 同步返回但内部 Execute 会启动异步发送——必须等它完成再断言，
        // 否则断言可能跑在消息追加之前（假绿）。
        var provider = new FakeChatProvider();
        provider.EnqueueRound(new ChatUpdate.PartialDelta("ok"), new ChatUpdate.Done());
        var vm = BuildVm(provider);

        vm.AcceptChatHandoff(Evidence("ev_trace_a"), "分析这一帧", "h");
        vm.SendSuggestionCommand.Execute("有哪些异常？");
        await vm.SendMessageCommand.ExecutionTask!;

        vm.ChatMessages[0].Content.Should().Be("有哪些异常？");
        vm.ChatMessages[0].Evidence.Should().BeEmpty("建议按钮是另起一个问题");
    }

    [Fact]
    public async Task Later_Handoff_Does_Not_Rewrite_Old_Message_Evidence()
    {
        var provider = new FakeChatProvider();
        provider.EnqueueRound(new ChatUpdate.PartialDelta("a"), new ChatUpdate.Done());
        provider.EnqueueRound(new ChatUpdate.PartialDelta("b"), new ChatUpdate.Done());
        var vm = BuildVm(provider);
        var first = Evidence("ev_1");
        var second = Evidence("ev_2");

        vm.AcceptChatHandoff(first, "第一次", "h");
        await vm.SendMessageCommand.ExecuteAsync(null);
        vm.AcceptChatHandoff(second, "第二次", "h");
        await vm.SendMessageCommand.ExecuteAsync(null);

        vm.ChatMessages[0].Evidence.Should().ContainSingle().Which.Should().BeSameAs(first,
            "后续 Handoff 不得改写旧消息的证据快照（§13.2#6）");
        vm.ChatMessages[2].Evidence.Should().ContainSingle().Which.Should().BeSameAs(second);
    }

    // ---- 系统提示 ----

    [Fact]
    public void System_Message_Lists_All_Snapshots_In_Order()
    {
        var vm = BuildVm();
        AddSentMessage(vm, Evidence("ev_aaa"));
        AddSentMessage(vm, Evidence("ev_bbb"));
        AddSentMessage(vm, Evidence("ev_ccc"));

        var message = vm.BuildSystemMessageForTest();

        var a = message.IndexOf("ev_aaa", StringComparison.Ordinal);
        var b = message.IndexOf("ev_bbb", StringComparison.Ordinal);
        var c = message.IndexOf("ev_ccc", StringComparison.Ordinal);
        a.Should().BeGreaterThanOrEqualTo(0);
        b.Should().BeGreaterThan(a);
        c.Should().BeGreaterThan(b);
    }

    [Fact]
    public void System_Message_Allows_Cross_Snapshot_Tool_Use()
    {
        var vm = BuildVm();
        AddSentMessage(vm, Evidence("ev_aaa"));

        var message = vm.BuildSystemMessageForTest();

        message.Should().NotContain("不调用无关工具",
            "多快照下「只用该报告证据」会自相矛盾：要跨快照比较就必须能查");
        message.Should().Contain("[[evidence:");
    }

    /// <summary>模拟一条已落盘的带证据用户消息（发送路径的产物）。</summary>
    private static void AddSentMessage(AiConversationViewModel vm, HandoffEvidence evidence)
    {
        var message = new ChatMessageViewModel("user", "q");
        message.Evidence = [evidence];
        vm.ChatMessages.Add(message);
    }

    [Fact]
    public void System_Message_With_No_Snapshot_Has_No_Evidence_Rules()
    {
        var vm = BuildVm();

        var message = vm.BuildSystemMessageForTest();

        message.Should().NotContain("[[evidence:");
    }

    // ---- 草稿确认 ----

    [Fact]
    public void AcceptChatHandoff_Keeps_Existing_Draft_When_User_Declines()
    {
        var vm = BuildVm();
        vm.ChatInput = "我的草稿";
        vm.ConfirmReplaceDraft = _ => false;

        vm.AcceptChatHandoff(Evidence("ev_1"), "新问题", "h");

        vm.ChatInput.Should().Be("我的草稿");
        vm.HasPendingHandoff.Should().BeFalse("用户拒绝替换，本次 Handoff 应作废");
        vm.ChatPrefillHint.Should().Contain("草稿");
    }

    [Fact]
    public void Confirmed_draft_replacement_swaps_in_the_handoff_prompt()
    {
        var vm = BuildVm();
        vm.ChatInput = "旧草稿";
        vm.ConfirmReplaceDraft = _ => true;

        vm.AcceptChatHandoff(Evidence("ev_1"), "新问题", "提示");

        vm.ChatInput.Should().Be("新问题");
        vm.ChatPrefillHint.Should().Be("提示");
        vm.HasPendingHandoff.Should().BeTrue("确认替换后，证据与新问题一起暂存");
    }

    // ---- 证据链接（4e-3） ----

    [Fact]
    public void OpenEvidence_With_An_Unknown_Id_Explains_It()
    {
        var vm = BuildVm();

        vm.OpenEvidenceCommand.Execute("ev_ffffffffffff");

        vm.StatusMessage.Should().Contain("不在当前对话",
            "链接来自旧导出/已清空对话时必须说清楚，不能静默无反应");
    }

    [Fact]
    public void OpenEvidence_Without_A_Resolver_Says_The_Service_Is_Unavailable()
    {
        var vm = BuildVm();
        vm.ChatMessages.Add(new ChatMessageViewModel("assistant", "x")
        {
            Evidence = new[] { Evidence("ev_1") },
        });

        vm.OpenEvidenceCommand.Execute("ev_1");

        vm.StatusMessage.Should().Be("证据链接服务不可用",
            "resolver 未接线时也要给用户一个明确的解释");
    }

    // ---- 设置面板绑定目标（§5.1 面板级 27 个） ----

    [Fact]
    public void Settings_Panel_Binding_Targets_Exist()
    {
        // 迁移清单必须按 XAML 反查。漏一个 = WPF 静默失败，面板空白。
        var vm = BuildVm();

        // 24 个顶层绑定目标
        _ = vm.ShowChatSettings;
        _ = vm.ChatProviders;
        _ = vm.ChatSelectedProvider;
        _ = vm.ChatNewKeyAlias;
        _ = vm.ChatModelInput;
        _ = vm.ChatCustomApiBase;
        _ = vm.ChatConnectionStatus;
        _ = vm.ChatSavedKeys;
        _ = vm.IsCustomChatProvider;
        _ = vm.IsTestingChatConnection;
        _ = vm.ChatIsConfigured;
        _ = vm.ToggleChatSettingsCommand;
        _ = vm.ExportChatCommand;
        _ = vm.ClearChatCommand;
        _ = vm.TestAndSaveChatKeyCommand;
        _ = vm.ResetChatConfigCommand;
        _ = vm.SendMessageCommand;
        _ = vm.SendSuggestionCommand;
        _ = vm.ChatMessages;
        _ = vm.ChatInput;
        _ = vm.HasMessages;
        _ = vm.HasNoMessages;
        _ = vm.ChatPrefillHint;
        _ = vm.HasChatPrefillHint;

        // 2 个 DataContext.XxxCommand（RelativeSource AncestorType=UserControl）
        _ = vm.SwitchChatKeyCommand;
        _ = vm.DeleteChatKeyCommand;

        // 1 个 code-behind 直调
        vm.SetChatApiKeyInput("sk-test");
        vm.ChatApiKeyInput.Should().Be("sk-test");

        vm.AutoConfirm.Should().BeFalse("静默模式开关也是面板绑定目标");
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
}
