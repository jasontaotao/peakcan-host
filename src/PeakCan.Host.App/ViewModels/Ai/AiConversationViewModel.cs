using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.Analysis.Evidence;
using PeakCan.Host.Core.Analysis;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.HIL.Core.Analysis;
using PeakCan.HIL.Core.Analysis.Chat;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// 单例 AI 对话 VM（子 spec §5）：对话状态 + 发送/工具循环 + Handoff 接收。
/// <para>
/// <b>为什么不持有视图</b>：它不知道 TraceViewer 窗口是否存在，也不知道 <c>ai</c>
/// 视图是否可见。窗口级副作用（画图、锚点、J1939 虚拟帧）通过
/// <see cref="ITraceViewHostAccessor"/> 每次现取——没有宿主就降级。
/// </para>
/// <para>
/// 两处宿主（TraceViewer 的 AI 页、独立 <c>ai</c> 视图）各自 <c>new</c> 一个
/// UserControl 实例挂同一个 VM——WPF 一个控件不能同时挂两棵视觉树。
/// </para>
/// </summary>
public sealed partial class AiConversationViewModel : ObservableObject, IDisposable
{
    private const int ChatMaxRounds = 12;

    private readonly IChatToolContext _toolContext;
    private readonly ITraceViewHostAccessor _hostAccessor;
    private readonly ILogger<AiConversationViewModel> _logger;
    // 多厂商 Key 的凭据存储。测试路径可为 null（设置面板功能不可用，不崩溃）。
    private readonly ICredentialStore? _credentialStore;
    private readonly IChatProvider? _chatProvider;
    private readonly IEvidenceQuery? _evidenceQuery;
    private readonly IReadOnlyList<IChatTool> _chatTools;
    private readonly IReadOnlyList<ChatToolDefinition> _chatToolDefs;

    /// <summary>跨轮 LLM 消息历史（系统提示每轮重建，这里只放 user/assistant/tool）。</summary>
    private readonly List<ChatMessage> _chatHistory = new();

    /// <summary>
    /// 对话生命周期 CTS。**不再由 TraceViewer 窗口 Dispose 取消**——
    /// 窗口关闭 ≠ 对话结束（单例对话继续跑）。取消只发生在应用退出或用户显式停止。
    /// </summary>
    private CancellationTokenSource? _chatCts;

    /// <summary>Handoff 暂存的证据（两段式：发送时才挂到消息上）。</summary>
    private HandoffEvidence? _pendingHandoff;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendMessageCommand))]
    private string _chatInput = "";

    [ObservableProperty]
    private string _chatPrefillHint = "";

    /// <summary>每次预填就递增：View 据此把焦点移到输入框。用计数而非 bool，连续预填也能触发。</summary>
    [ObservableProperty]
    private int _chatInputFocusTicket;

    public bool HasChatPrefillHint => ChatPrefillHint.Length > 0;

    partial void OnChatPrefillHintChanged(string value)
        => OnPropertyChanged(nameof(HasChatPrefillHint));

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendMessageCommand))]
    private bool _isChatBusy;

    /// <summary>静默模式开关。**唯一来源是本 VM**——放进窗口宿主会让无宿主时被强制 false。</summary>
    [ObservableProperty]
    private bool _autoConfirm;

    public ObservableCollection<ChatMessageViewModel> ChatMessages { get; } = new();

    public bool HasMessages => ChatMessages.Count > 0;
    public bool HasNoMessages => ChatMessages.Count == 0;

    /// <summary>当前是否有待发送的 Handoff 证据。</summary>
    public bool HasPendingHandoff => _pendingHandoff is not null;

    /// <summary>测试接缝：读取暂存的证据（不暴露可变状态）。</summary>
    internal HandoffEvidence? PendingHandoffForTest => _pendingHandoff;

    /// <summary>
    /// 草稿确认（null = 不弹窗、直接覆盖）。
    /// <para>
    /// 生产由**组合根**在构造单例时安装（`ViewModelsBatch2Flow`）。
    /// 不能依赖某个入口（如 UDS Handoff 打开窗口）顺手设置——那样其它入口
    /// （`ai` 停靠视图、Trace 入口）遇到草稿会被静默拒绝，只显示 hint。
    /// </para>
    /// </summary>
    internal Func<string, bool>? ConfirmReplaceDraft { get; set; }

    public AiConversationViewModel(
        IChatToolContext toolContext,
        ITraceViewHostAccessor hostAccessor,
        ILogger<AiConversationViewModel> logger,
        IChatProvider? chatProvider = null,
        IEnumerable<IChatTool>? chatTools = null,
        ICredentialStore? credentialStore = null,
        IEvidenceQuery? evidenceQuery = null)
    {
        _toolContext = toolContext ?? throw new ArgumentNullException(nameof(toolContext));
        _hostAccessor = hostAccessor ?? throw new ArgumentNullException(nameof(hostAccessor));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _credentialStore = credentialStore;
        _chatProvider = chatProvider;
        _evidenceQuery = evidenceQuery;
        _chatTools = (chatTools ?? BuildChatTools()).ToList();
        _chatToolDefs = _chatTools.Select(t => t.Definition).ToList();

        // HasMessages/HasNoMessages 必须在这里订阅，不能等宿主第一次取面板：
        // AI 视图可能先于任何 ChatPanelContent 访问存在，那时空态提示会一直挂着。
        ChatMessages.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasMessages));
            OnPropertyChanged(nameof(HasNoMessages));
        };

        // 启动时加载已保存的多厂商 Key（幂等，凭据存储为 null 时安全退出）。
        _ = LoadChatSavedKeysAsync();
    }

    /// <summary>
    /// 23 个聊天工具，绑在单例工具上下文上。生产 DI 不注入 <c>chatTools</c>，
    /// 走这条路径；测试注入 fake 覆盖。证据摘要查询工具依赖注入的
    /// <see cref="IEvidenceQuery"/>，未提供时跳过（仅影响不关心证据工具的旧单测）。
    /// </summary>
    private IReadOnlyList<IChatTool> BuildChatTools()
    {
        var ctx = _toolContext;
        var lf = Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
        var tools = new List<IChatTool>
        {
            new SearchSignalsTool(ctx, lf.CreateLogger<SearchSignalsTool>()),
            new GetSignalOverviewTool(ctx, lf.CreateLogger<GetSignalOverviewTool>()),
            new AnomalyScanTool(ctx, lf.CreateLogger<AnomalyScanTool>()),
            new GetDbcSignalTool(ctx, lf.CreateLogger<GetDbcSignalTool>()),
            new GetDbcMessageTool(ctx, lf.CreateLogger<GetDbcMessageTool>()),
            new FindRelatedSignalsTool(ctx, lf.CreateLogger<FindRelatedSignalsTool>()),
            new ProposeToWatchListTool(ctx, lf.CreateLogger<ProposeToWatchListTool>()),
            new RemoveFromWatchListTool(ctx, lf.CreateLogger<RemoveFromWatchListTool>()),
            new SeekToTimeTool(ctx, lf.CreateLogger<SeekToTimeTool>()),
            new SearchSignalTraceTool(ctx, lf.CreateLogger<SearchSignalTraceTool>()),
            new GetAnchorInfoTool(ctx, lf.CreateLogger<GetAnchorInfoTool>()),
            new AnalyzeTimingSequenceTool(ctx, lf.CreateLogger<AnalyzeTimingSequenceTool>()),
            new GetTraceInfoTool(ctx, lf.CreateLogger<GetTraceInfoTool>()),
            new GetDbcInfoTool(ctx, lf.CreateLogger<GetDbcInfoTool>()),
            new CreateGroupTool(ctx, lf.CreateLogger<CreateGroupTool>()),
            new AddToGroupTool(ctx, lf.CreateLogger<AddToGroupTool>()),
            new RemoveFromGroupTool(ctx, lf.CreateLogger<RemoveFromGroupTool>()),
            new SetGroupNotesTool(ctx, lf.CreateLogger<SetGroupNotesTool>()),
            new SetSignalAliasTool(ctx, lf.CreateLogger<SetSignalAliasTool>()),
            new GetNmProfileTool(ctx, lf.CreateLogger<GetNmProfileTool>()),
            new GetNmOverviewTool(ctx, lf.CreateLogger<GetNmOverviewTool>()),
            new GetNmEventsTool(ctx, lf.CreateLogger<GetNmEventsTool>()),
        };
        if (_evidenceQuery is not null)
            tools.Add(new QueryEvidenceTool(_evidenceQuery, lf.CreateLogger<QueryEvidenceTool>()));
        return tools;
    }

    // ==================================================================
    // Handoff（两段式）
    // ==================================================================

    /// <summary>
    /// 接收一次 Handoff：**只暂存证据 + 预填输入框，不追加消息、不自动发送**。
    /// 证据在用户点发送时才挂到那条 user 消息上（<see cref="RunChatLoopAsync"/>）。
    /// </summary>
    public void AcceptChatHandoff(HandoffEvidence evidence, string prompt, string hint)
    {
        ArgumentNullException.ThrowIfNull(evidence);

        // 用户可能正在写草稿：静默覆盖 = 丢输入。有不同草稿时先问；
        // 拒绝或无法确认时保留原文并说明原因，本次 Handoff 作废。
        if (!string.IsNullOrWhiteSpace(ChatInput) && ChatInput != prompt)
        {
            if (ConfirmReplaceDraft?.Invoke(prompt) != true)
            {
                ChatPrefillHint = "输入框已有未发送的草稿，未覆盖；清空后可重新点击「在 AI 中分析」";
                return;
            }
        }

        _pendingHandoff = evidence;
        ChatInput = prompt;
        ChatPrefillHint = hint;
        ChatInputFocusTicket++;
    }

    /// <summary>
    /// 非 Handoff 路径整体替换草稿（NM 面板预填、欢迎页建议按钮）。
    /// <para>
    /// <b>必须清掉暂存证据</b>：用户先 Handoff 了 A，又从 NM 面板点「在 AI 中解读」，
    /// 那条 NM 提问不该被挂上 A 的证据。只有 <see cref="AcceptChatHandoff"/>
    /// 自己的赋值保留暂存——它的证据与问题本来就是一对。
    /// </para>
    /// </summary>
    internal void ReplaceDraft(string text, string hint)
    {
        _pendingHandoff = null;
        ChatInput = text;
        ChatPrefillHint = hint;
    }

    /// <summary>
    /// 用户清空输入框 = 放弃本次 Handoff。不一起清暂存证据的话，
    /// 下一次发送会误挂旧快照——用户看到的是一份自己没选的证据。
    /// </summary>
    partial void OnChatInputChanged(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            _pendingHandoff = null;
    }

    /// <summary>请求把焦点移到聊天输入框（两个宿主都监听这张票据）。</summary>
    internal void RequestChatInputFocus() => ChatInputFocusTicket++;

    // ==================================================================
    // 证据链接（4e-3）
    // ==================================================================

    /// <summary>
    /// 证据链接解析器。壳内构造、组合根在 <c>InitializeDockShell</c> 里赋值
    /// （<c>EvidenceLocator</c> 依赖壳的实例字典，容器里没有）。
    /// null 时点击链接明确提示「服务不可用」，不是静默无反应。
    /// </summary>
    internal EvidenceLinkResolver? LinkResolver { get; set; }

    /// <summary>测试：暴露当前可查的快照（只读）。</summary>
    internal IReadOnlyList<HandoffEvidence> EvidenceSnapshotsForTest =>
        ChatMessages.SelectMany(m => m.Evidence).ToList();

    /// <summary>渲染链接文本用：取某快照的简短摘要。</summary>
    public string DescribeEvidence(string evidenceId)
        => FindEvidence(evidenceId) is { } e ? Describe(e) : $"未知证据 {evidenceId}";

    /// <summary>按 ID 查快照（同一 ID 幂等，取最后一条）。</summary>
    internal HandoffEvidence? FindEvidence(string evidenceId)
        => ChatMessages.SelectMany(m => m.Evidence).LastOrDefault(e => e.EvidenceId == evidenceId);

    /// <summary>
    /// 点击回答里的 <c>[[evidence:...]]</c> 链接：查快照 → 交给 resolver 定位。
    /// <para>
    /// <b>成功不写空串</b>：<c>StatusMessage = ""</c> 会清掉上一条错误/状态，
    /// 等于「顺手抹掉用户还没看到的信息」。只有确实有新提示时才覆盖。
    /// </para>
    /// </summary>
    [RelayCommand]
    private void OpenEvidence(string? evidenceId)
    {
        if (string.IsNullOrWhiteSpace(evidenceId)) return;
        if (FindEvidence(evidenceId) is not { } evidence)
        {
            // UnknownEvidence：ID 不在当前对话里（对话已清空/链接来自旧导出）。
            StatusMessage = "这条证据不在当前对话中（对话可能已被清空）";
            return;
        }
        if (LinkResolver is null)
        {
            StatusMessage = "证据链接服务不可用";
            return;
        }

        var result = LinkResolver.Resolve(evidence);
        if (result.Outcome is LinkOutcome.Located)
        {
            // 成功但可能带副作用提示（NM 清筛选、UDS 回跳事务）；没有提示就不打扰。
            if (result.Message is { Length: > 0 })
                StatusMessage = result.Message;
            return;
        }

        // 失败提示走 StatusMessage（输入区已有绑定）。
        StatusMessage = result.Message ?? "无法定位该证据";
    }

    // ==================================================================
    // 发送与工具循环
    // ==================================================================

    private bool CanSendChat() => !IsChatBusy && !string.IsNullOrWhiteSpace(ChatInput);

    [RelayCommand(CanExecute = nameof(CanSendChat))]
    private async Task SendMessageAsync()
    {
        if ((SettingsChatProvider ?? _chatProvider) is null)
        {
            ChatPrefillHint = "";
            ErrorMessage = "聊天 Provider 未配置";
            return;
        }
        var userText = ChatInput.Trim();
        // 先取出待发证据再清空输入框：清空会触发 OnChatInputChanged 的
        // 「用户放弃 Handoff」逻辑，那是有意为之的交互语义，不能在这里绕过，
        // 但发送这条路径必须先把证据带走。
        var pending = _pendingHandoff;
        ChatInput = "";
        _pendingHandoff = null;
        // 预填引导只对「尚未发送」的那一次有效；发出去后提示必须消失。
        ChatPrefillHint = "";

        _chatCts ??= new CancellationTokenSource();
        var ct = _chatCts.Token;
        IsChatBusy = true;
        try
        {
            await RunChatLoopAsync(userText, pending, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Chat loop failed");
            ChatMessages.Add(new ChatMessageViewModel("assistant", $"[出错: {ex.Message}]"));
        }
        finally
        {
            IsChatBusy = false;
        }
    }

    [RelayCommand]
    private void SendSuggestion(string suggestion)
    {
        // 建议按钮是「另起一个问题」，不属于任何 Handoff——走 ReplaceDraft
        // 而不是直接写 ChatInput，否则会误挂上一条暂存证据。
        ReplaceDraft(suggestion, hint: "");
        if (SendMessageCommand.CanExecute(null))
            SendMessageCommand.Execute(null);
    }

    [RelayCommand]
    private void ClearChat()
    {
        _chatHistory.Clear();
        ChatMessages.Clear();
        _pendingHandoff = null;
    }

    [RelayCommand]
    private void ExportChat()
    {
        var path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            $"peakcan-chat-{DateTime.Now:yyyyMMdd-HHmmss}.json");
        var json = System.Text.Json.JsonSerializer.Serialize(_chatHistory, s_exportJsonOptions);
        System.IO.File.WriteAllText(path, json);
        StatusMessage = $"聊天记录已导出: {path}";
    }

    private async Task RunChatLoopAsync(
        string userText, HandoffEvidence? pendingEvidence, CancellationToken ct)
    {
        _chatHistory.Add(new ChatMessage("user", userText, null, null));
        var userBubble = new ChatMessageViewModel("user", userText);

        // 两段式落盘点：Handoff 暂存的证据挂到**这一条** user 消息上。
        // 这里不能再 Add 一条消息——RunChatLoopAsync 本来就负责追加 user 气泡，
        // 多追加一条会让用户看到两条一模一样的提问。
        if (pendingEvidence is not null)
            userBubble.Evidence = [pendingEvidence];
        ChatMessages.Add(userBubble);

        var provider = SettingsChatProvider ?? _chatProvider;
        if (provider is null)
        {
            ChatMessages.Add(new ChatMessageViewModel("assistant", "[出错: 聊天 Provider 未配置]"));
            return;
        }

        for (int round = 0; round < ChatMaxRounds; round++)
        {
            var messages = new List<ChatMessage> { BuildSystemMessage() };
            messages.AddRange(_chatHistory);

            var aiBubble = new ChatMessageViewModel("assistant") { IsStreaming = true };
            ChatMessages.Add(aiBubble);
            var content = new StringBuilder();
            var toolCalls = new List<ChatToolCall>();
            var errored = false;

            await foreach (var update in provider.ChatStreamingAsync(messages, _chatToolDefs, ct)
                              .ConfigureAwait(true))
            {
                switch (update)
                {
                    case ChatUpdate.PartialDelta d:
                        content.Append(d.Text);
                        aiBubble.Content += d.Text;
                        break;
                    case ChatUpdate.ToolCallStart s:
                        _logger.LogDebug("Chat tool call started: {ToolName}", s.Name);
                        break;
                    case ChatUpdate.ToolCallArgDelta:
                        break;
                    case ChatUpdate.ToolCallRoundDone r:
                        toolCalls = r.ToolCalls.ToList();
                        break;
                    case ChatUpdate.Error e:
                        aiBubble.Content += $"\n[错误: {e.Message}]";
                        _chatHistory.Add(new ChatMessage(
                            "assistant", content.ToString() + $"\n[错误: {e.Message}]", null, null));
                        errored = true;
                        break;
                    case ChatUpdate.Done:
                        break;
                    default:
                        _logger.LogWarning("Unexpected chat update type: {Type}", update.GetType().Name);
                        break;
                }
                if (update is ChatUpdate.Error or ChatUpdate.Done) break;
            }

            aiBubble.IsStreaming = false;
            if (errored) return;

            if (toolCalls.Count == 0)
            {
                _chatHistory.Add(new ChatMessage("assistant", content.ToString(), null, null));
                return;
            }

            // Assistant requested tools. content=null（不是 ""）——严格后端拒绝后者。
            _chatHistory.Add(new ChatMessage(
                "assistant", content.Length == 0 ? null : content.ToString(), toolCalls, null));

            var toolLog = new ChatMessageViewModel("tool_log");
            var results = new string?[toolCalls.Count];
            // 顺序执行：同轮工具可能有数据依赖（propose_to_watch_list → get_anchor_info）。
            for (int i = 0; i < toolCalls.Count; i++)
            {
                var tc = toolCalls[i];
                var tool = _chatTools.FirstOrDefault(t => t.Name == tc.FunctionName);
                results[i] = tool is null
                    ? $"{{\"error\":\"unknown tool: {tc.FunctionName}\"}}"
                    : await tool.ExecuteAsync(tc.FunctionArgs, ct).ConfigureAwait(true);
            }

            for (int i = 0; i < toolCalls.Count; i++)
            {
                toolLog.Tools.Add(new ToolCallEntry(toolCalls[i].FunctionName, results[i]!));
                _chatHistory.Add(new ChatMessage("tool", results[i], null, toolCalls[i].Id));
            }
            ChatMessages.Add(toolLog);
        }

        const string maxRoundsMsg = "[达到最大轮数上限，请发新消息继续]";
        ChatMessages.Add(new ChatMessageViewModel("assistant", maxRoundsMsg));
        _chatHistory.Add(new ChatMessage("assistant", maxRoundsMsg, null, null));
    }

    // ==================================================================
    // 系统提示
    // ==================================================================

    /// <summary>测试用：暴露系统提示文本。</summary>
    internal string BuildSystemMessageForTest() => BuildSystemMessage().Content ?? string.Empty;

    private ChatMessage BuildSystemMessage()
    {
        var sb = new StringBuilder();
        sb.AppendLine("你是一个汽车 CAN 总线故障诊断专家。");
        sb.AppendLine();
        sb.AppendLine("当前 trace 状态:");
        var host = _hostAccessor.CurrentTraceViewHost;
        // WallClockOrigin 从会话元数据取（首个源的），与图表 X 轴一致。
        var wallClockOrigin = _toolContext.GetTraceInfo().WallClockOrigin;
        sb.AppendLine(FormattableString.Invariant(
            $"- 绿锚: {FormatTs(_toolContext.AnchorTimestampSeconds, wallClockOrigin)}"));
        sb.AppendLine(FormattableString.Invariant(
            $"- 蓝锚: {FormatTs(_toolContext.BlueAnchorTimestampSeconds, wallClockOrigin)}"));
        var watchCount = _toolContext.WatchedSignals.Count(r => !r.IsPlaceholder);
        sb.AppendLine(FormattableString.Invariant($"- watch list: {watchCount} 条信号"));
        var dbc = _toolContext.CurrentDbc;
        sb.AppendLine(FormattableString.Invariant($"- DBC: {(dbc is null
            ? "未加载"
            : (string.IsNullOrEmpty(dbc.SourcePath) ? "已加载" : System.IO.Path.GetFileName(dbc.SourcePath)))}"));
        if (dbc is not null && dbc.Nodes.Count > 0)
            sb.AppendLine(FormattableString.Invariant($"- DBC 节点: {string.Join(", ", dbc.Nodes.Select(n => n.Name))}"));
        var currentTs = host?.MasterCurrentTimestamp ?? 0.0;
        sb.AppendLine(FormattableString.Invariant($"- 当前播放时间戳: {FormatTraceTime(currentTs, wallClockOrigin)}"));
        var viewports = host?.CaptureChartViewports();
        if (viewports is { Count: > 0 })
        {
            var vp = viewports[0];
            sb.AppendLine(FormattableString.Invariant(
                $"- chart 视口范围: {FormatTraceTime(vp.XMin, wallClockOrigin)} ~ {FormatTraceTime(vp.XMax, wallClockOrigin)}"));
        }
        if (AutoConfirm)
            sb.AppendLine("- 静默模式: 开启（直接执行合理操作，不需要逐步反问确认）");
        sb.AppendLine();
        sb.AppendLine("时间格式约定:");
        sb.AppendLine("- 图表 X 轴与工具返回的 *_label 字段统一使用秒数（保留4位小数，如 158340.5101）");
        sb.AppendLine("- 向用户提及任何时间戳时，必须引用 *_label 字段或本消息已格式化的时间字符串，禁止自行换算成 Xd hh:mm:ss 等其他形式");
        sb.AppendLine();
        sb.AppendLine(FormattableString.Invariant($"可用工具（{_chatTools.Count} 个）："));
        sb.AppendLine("发现类: search_signals, get_signal_overview, anomaly_scan");
        sb.AppendLine("查询类: get_dbc_signal, get_dbc_message, find_related_signals");
        sb.AppendLine("操作类: propose_to_watch_list, remove_from_watch_list, seek_to");
        sb.AppendLine("分析类: search_signal_trace, get_anchor_info, analyze_timing_sequence");
        sb.AppendLine(_chatTools.Any(t => t.Name == "query_evidence")
            ? "上下文类: get_trace_info, get_dbc_info, query_evidence"
            : "上下文类: get_trace_info, get_dbc_info");
        sb.AppendLine("组织类: create_group, add_to_group, remove_from_group, set_group_notes, set_signal_alias");
        sb.AppendLine("网络管理: get_nm_profile, get_nm_overview, get_nm_events");
        sb.AppendLine();
        sb.AppendLine(NmPromptRules.BuildM1());
        sb.AppendLine();
        sb.AppendLine("分析原则:");
        sb.AppendLine("1. 信息不足时问用户，不编造");
        sb.AppendLine("2. 引用数据时给出具体数值（如 BatteryVoltage 从 12.5V 降到 11.0V）");
        if (AutoConfirm)
        {
            sb.AppendLine("3. 静默模式已开启：发现关联信号直接加入 watch list，不反问确认");
            sb.AppendLine("4. propose_to_watch_list 后可同轮调 get_anchor_info 读新值");
            sb.AppendLine("5. 第一轮可直接调 get_anchor_info 读已有 watch list 数据");
            sb.AppendLine("6. 不确定时说不确定");
        }
        else
        {
            sb.AppendLine("3. 发现关联信号时反问用户要不要加 watch list，给明确选择（是/否）");
            sb.AppendLine("4. propose_to_watch_list 后可同轮调 get_anchor_info 读新值");
            sb.AppendLine("5. 第一轮可直接调 get_anchor_info 读已有 watch list 数据");
            sb.AppendLine("6. 不确定时说不确定");
        }

        AppendEvidenceSection(sb);
        return new ChatMessage("system", sb.ToString(), null, null);
    }

    /// <summary>
    /// 多快照证据边界（子 spec §5.3.1）。从**已落盘消息**引用的快照列表构造，
    /// 不读单个暂存字段——后者只代表「下一次要发的」，不代表历史讨论。
    /// </summary>
    private void AppendEvidenceSection(StringBuilder sb)
    {
        var snapshots = ChatMessages
            .SelectMany(m => m.Evidence)
            .ToList();
        if (snapshots.Count == 0) return;

        sb.AppendLine();
        sb.AppendLine(FormattableString.Invariant(
            $"当前对话中有 {snapshots.Count} 份证据快照（按时间顺序）："));
        for (int i = 0; i < snapshots.Count; i++)
        {
            var e = snapshots[i];
            sb.AppendLine(FormattableString.Invariant(
                $"{i + 1}. [{e.EvidenceId}] {e.Origin}，源 {e.SourceId}，{Describe(e)}"));
        }
        sb.AppendLine();
        sb.AppendLine("规则：");
        sb.AppendLine("- 可以跨快照比较与推理，也可以调用工具补充数据。");
        sb.AppendLine("- 引用任何具体数据时，必须用 [[evidence:<id>]] 标明来自哪份快照；不要自造 ID。");
        sb.AppendLine("- 快照是**当时**的证据，后续选帧不会改变它。若需要当前选中，先请用户重新 Handoff。");
    }

    private static string Describe(HandoffEvidence e) => e.Selected switch
    {
        TraceSelected t => string.Create(CultureInfo.InvariantCulture,
            $"帧 0x{t.FrameIdRaw:X} @ {t.TimestampMicroseconds / 1_000_000.0:F6}s")
            + (t.MessageName is null ? "" : $"，消息 {t.MessageName}")
            + (t.SignalName is null ? "" : $"，信号 {t.SignalName}"),
        NmSelected n => string.Create(CultureInfo.InvariantCulture,
            $"NM 事件 {n.Type} @ {n.T:F3}s，对象 {n.Subject}"),
        UdsSelected u => string.Create(CultureInfo.InvariantCulture,
            $"UDS 事务 #{u.TransactionIndex} SID 0x{u.RequestSid:X2} {u.RequestName}，状态 {u.State}"),
        // 与 HandoffCoordinator.Describe 的 fail-fast 刻意不同：
        // 那边决定 EvidenceId，撞 ID 会让链接指向错快照，必须当场炸；
        // 这边只是拼系统提示，抛异常会让整个对话不可用——更糟。
        // 新增子类型时这里会显示「未知」，属于可见的降级，不是静默错误。
        _ => "（未知选中类型，请检查是否漏了分支）",
    };

    private static string FormatTs(double ts, DateTime? wallClockOrigin)
        => double.IsNaN(ts) ? "未设" : FormatTraceTime(ts, wallClockOrigin);

    private static string FormatTraceTime(double seconds, DateTime? wallClockOrigin)
        => TraceTimeFormatter.Format(seconds, wallClockOrigin);

    private static readonly System.Text.Json.JsonSerializerOptions s_exportJsonOptions =
        new() { WriteIndented = true };

    public void Dispose()
    {
        // 只有应用退出（DI 释放单例）才走到这里。窗口关闭**不**取消对话。
        _chatCts?.Cancel();
        _chatCts?.Dispose();
        _chatCts = null;
        DisposeChatSettings();
    }
}
