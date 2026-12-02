using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// One bubble in the AI Chat panel. <see cref="Role"/> selects the
/// DataTemplate: <c>user</c> (right-aligned green bubble),
/// <c>assistant</c> (left-aligned bubble, streaming-capable), or
/// <c>tool_log</c> (collapsible "🔍 执行了 N 个工具" strip).
/// </summary>
public sealed partial class ChatMessageViewModel : ObservableObject
{
    public string Role { get; }

    [ObservableProperty]
    private string _content = "";

    [ObservableProperty]
    private bool _isStreaming;

    /// <summary>Tool-call entries for a <c>tool_log</c> bubble. Empty for
    /// user/assistant bubbles.</summary>
    public ObservableCollection<ToolCallEntry> Tools { get; } = new();

    public ChatMessageViewModel(string role, string content = "")
    {
        Role = role;
        _content = content;
    }

    public bool IsUser => Role == "user";
    public bool IsAssistant => Role == "assistant";
    public bool IsToolLog => Role == "tool_log";

    /// <summary>
    /// 这条消息引用的不可变证据快照（用户消息通常非空，AI 回复通常为空）。
    /// 由发送路径在追加消息时赋值一次；后续选帧不修改它（总 spec §13.2#6）。
    /// </summary>
    /// <remarks>
    /// <b>不能用 <c>init</c></b>：Handoff 只暂存证据（子 spec §5.3 两段式），
    /// 消息本身由 <c>RunChatLoopAsync</c> 创建，赋值发生在创建之后。
    /// 渲染层不依赖变更通知——它只在渲染整条消息时读一次。
    /// </remarks>
    internal IReadOnlyList<Workspace.Context.HandoffEvidence> Evidence { get; set; }
        = Array.Empty<Workspace.Context.HandoffEvidence>();
}

/// <summary>One executed tool call shown inside a <c>tool_log</c> bubble.</summary>
public sealed class ToolCallEntry
{
    public string Name { get; }
    public string Result { get; set; }

    public ToolCallEntry(string name, string result)
    {
        Name = name;
        Result = result;
    }
}
