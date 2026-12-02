using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PeakCan.Host.App.Views;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// TraceViewer 窗口侧的 AI 对话**转发层**。
/// <para>
/// 对话状态与工具循环已整体迁入单例 <see cref="AiConversationViewModel"/>
/// （子 spec §5：TraceViewer 的 AI 页与独立 <c>ai</c> 视图共享同一实例，
/// 两份历史不共享就不算「复用同一个现有对话服务」）。
/// </para>
/// <para>
/// 这里保留同名成员，让既有窗口 XAML、<c>NmPanelFlow</c> 的「切到 AI 页」、
/// 以及既有测试零改动。真正的逻辑一行都不在这里。
/// </para>
/// </summary>
public sealed partial class TraceViewerViewModel
{
    /// <summary>
    /// 右侧面板 TabControl 中「AI 对话」页的索引
    /// （0 监视列表 / 1 采样表 / 2 AI 对话 / 3 网络管理）。
    /// </summary>
    public const int ChatPanelTabIndex = 2;

    /// <summary>
    /// 右侧面板 TabControl 中「网络管理」页的索引（4e-3 证据链接回跳用）。
    /// 若 Tab 顺序变化必须同步——与 <see cref="ChatPanelTabIndex"/> 同款常量。
    /// </summary>
    public const int NmPanelTabIndex = 3;

    /// <summary>右侧面板 TabControl 的当前选中索引（View 绑定）。</summary>
    [ObservableProperty]
    private int _rightPanelSelectedIndex;

    private TraceViewerViewChatPanel? _chatPanelContent;

    /// <summary>
    /// AI Chat 页的 UserControl。DataContext 是**单例对话 VM**，不是本窗口 VM。
    /// <para>
    /// 每个宿主各 new 一个控件实例：WPF 一个控件不能同时挂两棵视觉树，
    /// 独立 <c>ai</c> 视图有它自己的实例。
    /// </para>
    /// </summary>
    public TraceViewerViewChatPanel? ChatPanelContent
    {
        get
        {
            if (_chatPanelContent is null && _ai is not null)
                _chatPanelContent = new TraceViewerViewChatPanel { DataContext = _ai };
            return _chatPanelContent;
        }
    }

    // ---- 对话绑定目标（转发到单例 VM） ----

    public ObservableCollection<ChatMessageViewModel> ChatMessages
        => _ai?.ChatMessages ?? _emptyChatMessages;

    private readonly ObservableCollection<ChatMessageViewModel> _emptyChatMessages = new();

    public string ChatInput
    {
        get => _ai?.ChatInput ?? "";
        set { if (_ai is not null) _ai.ChatInput = value; }
    }

    public bool IsChatBusy => _ai?.IsChatBusy ?? false;

    public string ChatPrefillHint
    {
        get => _ai?.ChatPrefillHint ?? "";
        set { if (_ai is not null) _ai.ChatPrefillHint = value; }
    }

    public int ChatInputFocusTicket => _ai?.ChatInputFocusTicket ?? 0;

    public bool HasMessages => _ai?.HasMessages ?? false;

    public bool HasNoMessages => _ai?.HasNoMessages ?? true;

    public bool HasChatPrefillHint => _ai?.HasChatPrefillHint ?? false;

    public bool AutoConfirm
    {
        get => _ai?.AutoConfirm ?? false;
        set { if (_ai is not null) _ai.AutoConfirm = value; }
    }

    public IAsyncRelayCommand SendMessageCommand
        => _ai?.SendMessageCommand ?? new AsyncRelayCommand(() => Task.CompletedTask);

    public IRelayCommand SendSuggestionCommand
        => _ai?.SendSuggestionCommand ?? new RelayCommand<string>(_ => { });

    public IRelayCommand ClearChatCommand
        => _ai?.ClearChatCommand ?? new RelayCommand(() => { });

    public IRelayCommand ExportChatCommand
        => _ai?.ExportChatCommand ?? new RelayCommand(() => { });

    /// <summary>草稿确认（转发）。</summary>
    internal Func<string, bool>? ConfirmReplaceDraft
    {
        get => _ai?.ConfirmReplaceDraft;
        set { if (_ai is not null) _ai.ConfirmReplaceDraft = value; }
    }

    /// <summary>
    /// NM 面板「在 AI 中解读选中事件」的接线：只预填输入框，不自动发送。
    /// </summary>
    internal void PrefillChatInput(string text)
    {
        if (_ai is null) return;
        // NM 面板的「在 AI 中解读/总结」不是 Handoff：它整体替换草稿时，
        // 必须一并清掉上一次 Handoff 暂存的证据，否则这条 NM 提问会被挂上
        // 与它无关的 UDS 报表快照。
        _ai.ReplaceDraft(text, hint: "");
    }

    /// <summary>请求把焦点移到聊天输入框（转发到单例 VM 的票据）。</summary>
    internal void RequestChatInputFocus() => _ai?.RequestChatInputFocus();

    /// <summary>测试用：暴露系统提示文本（转发）。</summary>
    internal string BuildSystemMessageForTest()
        => _ai?.BuildSystemMessageForTest() ?? string.Empty;
}
