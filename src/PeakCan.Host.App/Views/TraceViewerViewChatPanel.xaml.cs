using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Views;

/// <summary>
/// Code-behind for the AI Chat panel. Handles Enter-to-send
/// (Shift+Enter inserts a newline), PasswordBox sync, and the focus
/// hand-off from the NM panel's “让 AI 解读” jump.
/// </summary>
public partial class TraceViewerViewChatPanel : UserControl
{
    /// <summary>
    /// 面板的 DataContext 现在是**单例** <see cref="AiConversationViewModel"/>
    /// （子 spec §5：TraceViewer 的 AI 页与独立 <c>ai</c> 视图共享同一对话）。
    /// </summary>
    private AiConversationViewModel? _vm;

    /// <summary>
    /// 焦点票据状态机（4e-3 子 spec §8.1）：不可见时持票、非活动窗口丢票、
    /// 回调执行前二次校验。抽成独立类是为了让这两条竞态路径可被无头测试。
    /// </summary>
    private ChatFocusGate? _focusGate;

    private ChatFocusGate FocusGate => _focusGate ??= new ChatFocusGate(
        () => IsVisible,
        ShouldFocusNow,
        action => Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(action)),
        () =>
        {
            ChatInputBox.Focus();
            ChatInputBox.CaretIndex = ChatInputBox.Text.Length;
        });

    public TraceViewerViewChatPanel()
    {
        InitializeComponent();
        Loaded += (_, _) => HookVm();
        DataContextChanged += (_, _) => HookVm();
        Unloaded += (_, _) => UnhookVm();
        IsVisibleChanged += (_, _) => FocusGate.TryFocus();
    }

    private void HookVm()
    {
        UnhookVm();
        _vm = DataContext as AiConversationViewModel;
        if (_vm is not null) _vm.PropertyChanged += OnVmPropertyChanged;
    }

    private void UnhookVm()
    {
        if (_vm is not null) _vm.PropertyChanged -= OnVmPropertyChanged;
        _vm = null;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AiConversationViewModel.ChatInputFocusTicket)) return;
        FocusGate.Request();
    }

    /// <summary>
    /// 此刻是否允许抢焦点。窗口为 null（设计器/DirectContent）时允许。
    /// <para>
    /// 判据是 WPF 的权威 <see cref="Window.IsActive"/>：两个宿主必然位于不同窗口
    /// （TraceViewer 独立窗口 vs 主窗口的停靠视图）。
    /// </para>
    /// </summary>
    internal bool ShouldFocusNow() => ShouldFocusNow(Window.GetWindow(this), IsVisible);

    /// <summary>
    /// 纯判据（测试接缝）：无头环境拿不到真实焦点转移，只能钉住守卫逻辑本身。
    /// </summary>
    internal static bool ShouldFocusNow(Window? window, bool isVisible)
        => window is not { IsActive: false } && isVisible;

    private void ChatInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (DataContext is AiConversationViewModel vm && vm.SendMessageCommand.CanExecute(null))
            {
                vm.SendMessageCommand.Execute(null);
                e.Handled = true;
            }
        }
    }

    /// <summary>PasswordBox 值同步到 VM (WPF PasswordBox.Password 不可绑定)。</summary>
    private void ApiKeyPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is AiConversationViewModel vm && sender is PasswordBox pb)
            vm.SetChatApiKeyInput(pb.Password);
    }
}
