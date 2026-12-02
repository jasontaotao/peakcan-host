using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// TraceViewer 窗口侧的 AI 设置**转发层**。
/// <para>
/// 设置面板的成员已整体迁入单例 <see cref="AiConversationViewModel"/>
/// （子 spec §5.1：两个宿主复用同一份 XAML，设置必须和对话在同一个 DataContext）。
/// 这里保留同名转发，让既有窗口 XAML 与测试零改动——这是搬家，不是改功能。
/// </para>
/// </summary>
public sealed partial class TraceViewerViewModel
{
    /// <summary>单例对话 VM（含对话 + 设置）。生产 DI 注入；测试未注入时为 null。</summary>
    private AiConversationViewModel? _ai;

    private AiConversationViewModel? Ai => _ai;

    // ---- 设置面板绑定目标（转发） ----

    public bool ShowChatSettings
    {
        get => _ai?.ShowChatSettings ?? false;
        set { if (_ai is not null) _ai.ShowChatSettings = value; }
    }

    public string ChatSelectedProvider
    {
        get => _ai?.ChatSelectedProvider ?? "";
        set { if (_ai is not null) _ai.ChatSelectedProvider = value; }
    }

    public bool IsCustomChatProvider => _ai?.IsCustomChatProvider ?? false;

    public string ChatApiKeyInput
    {
        get => _ai?.ChatApiKeyInput ?? "";
        set { if (_ai is not null) _ai.ChatApiKeyInput = value; }
    }

    public string ChatNewKeyAlias
    {
        get => _ai?.ChatNewKeyAlias ?? "";
        set { if (_ai is not null) _ai.ChatNewKeyAlias = value; }
    }

    public string ChatModelInput
    {
        get => _ai?.ChatModelInput ?? "";
        set { if (_ai is not null) _ai.ChatModelInput = value; }
    }

    public string ChatCustomApiBase
    {
        get => _ai?.ChatCustomApiBase ?? "";
        set { if (_ai is not null) _ai.ChatCustomApiBase = value; }
    }

    public bool IsTestingChatConnection => _ai?.IsTestingChatConnection ?? false;

    public string ChatConnectionStatus => _ai?.ChatConnectionStatus ?? "";

    public bool ChatIsConfigured => _ai?.ChatIsConfigured ?? false;

    public List<string> ChatProviders => _ai?.ChatProviders ?? new();

    public ObservableCollection<SavedKeyInfo> ChatSavedKeys => _ai?.ChatSavedKeys ?? new();

    public IRelayCommand ToggleChatSettingsCommand
        => _ai?.ToggleChatSettingsCommand ?? new RelayCommand(() => { });

    public IAsyncRelayCommand TestAndSaveChatKeyCommand
        => _ai?.TestAndSaveChatKeyCommand ?? new AsyncRelayCommand(() => Task.CompletedTask);

    public IAsyncRelayCommand<SavedKeyInfo?> SwitchChatKeyCommand
        => _ai?.SwitchChatKeyCommand ?? new AsyncRelayCommand<SavedKeyInfo?>(_ => Task.CompletedTask);

    public IAsyncRelayCommand<SavedKeyInfo?> DeleteChatKeyCommand
        => _ai?.DeleteChatKeyCommand ?? new AsyncRelayCommand<SavedKeyInfo?>(_ => Task.CompletedTask);

    public IRelayCommand ResetChatConfigCommand
        => _ai?.ResetChatConfigCommand ?? new RelayCommand(() => { });

    /// <summary>PasswordBox 同步转发（code-behind 调用）。</summary>
    public void SetChatApiKeyInput(string password) => _ai?.SetChatApiKeyInput(password);
}
