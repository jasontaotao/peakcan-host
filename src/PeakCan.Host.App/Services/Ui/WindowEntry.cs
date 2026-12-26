using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PeakCan.Host.App.Services.Ui;

/// <summary>窗口宿主对一个已登记窗口的当前生命周期状态。</summary>
public enum WindowEntryState
{
    Closed,
    Hidden,
    Visible,
    Active,
}

/// <summary>
/// 窗口菜单中的一行。条目生命周期由 <see cref="WindowHostService"/> 维护，
/// 即使窗口关闭，条目也会留在 <see cref="WindowHostService.KnownWindows"/>
/// 作为最近入口，避免关闭后用户只能重新走工具菜单。
/// </summary>
public partial class WindowEntry : ObservableObject
{
    private readonly WindowHostService _host;

    public WindowKey Key { get; }

    public string DisplayName { get; }

    /// <summary>用于窗口菜单的稳定类别，便于后续区分独立窗口与工作区视图。</summary>
    public string SurfaceKind { get; }

    /// <summary>当前窗口的图标字形。空值表示使用菜单默认图标。</summary>
    public string IconGlyph { get; }

    [ObservableProperty]
    private WindowEntryState _state = WindowEntryState.Closed;

    [ObservableProperty]
    private bool _isActive;

    /// <summary>窗口仍由宿主缓存或可按最近工厂重开的状态。</summary>
    public bool IsOpen => State is WindowEntryState.Hidden
        or WindowEntryState.Visible
        or WindowEntryState.Active;

    /// <summary>窗口当前存在且可见。</summary>
    public bool IsVisible => State is WindowEntryState.Visible or WindowEntryState.Active;

    public string StateText => State switch
    {
        WindowEntryState.Active => "活动",
        WindowEntryState.Visible => "已打开",
        WindowEntryState.Hidden => "已打开但未显示",
        _ => "已关闭",
    };

    public IRelayCommand ActivateCommand { get; }
    public IRelayCommand CloseCommand { get; }

    public WindowEntry(
        WindowHostService host,
        WindowKey key,
        string displayName,
        string surfaceKind = "独立窗口",
        string iconGlyph = "")
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        _host = host;
        Key = key;
        DisplayName = displayName;
        SurfaceKind = surfaceKind;
        IconGlyph = iconGlyph;
        ActivateCommand = new RelayCommand(() => _host.Activate(Key));
        CloseCommand = new RelayCommand(() => _host.Close(Key));
    }

    internal void SetState(WindowEntryState state)
    {
        if (State == state && IsActive == (state == WindowEntryState.Active)) return;
        State = state;
        IsActive = state == WindowEntryState.Active;
    }

    partial void OnStateChanged(WindowEntryState value)
    {
        OnPropertyChanged(nameof(IsOpen));
        OnPropertyChanged(nameof(IsVisible));
        OnPropertyChanged(nameof(StateText));
    }
}
