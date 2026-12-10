using CommunityToolkit.Mvvm.ComponentModel;

namespace PeakCan.Host.Analysis.ViewModels;

/// <summary>
/// v12 Step 0: Alias property for <see cref="WatchedSignalRow"/>.
/// When non-null, the UI and chat display the alias instead of
/// <see cref="WatchedSignalRow.SignalName"/>. <see cref="WatchedSignalRow.SignalKey"/>
/// is unaffected (still the internal identity).
/// </summary>
public sealed partial class WatchedSignalRow
{
    /// <summary>User-defined display alias. Null = use DBC SignalName.</summary>
    [ObservableProperty]
    private string? _alias;

    /// <summary>
    /// Display name: alias if set, otherwise the DBC signal name.
    /// Used by XAML bindings (watch list, chat panel) instead of direct SignalName binding.
    /// Invokes PropertyChanged when Alias changes.
    /// <para>
    /// 空列表提示行没有信号名，提示语存在 <see cref="WatchedSignalRow.MessageName"/> 里
    /// （见 <c>TraceViewerViewModel.EnsurePlaceholderRow</c>）；这里把它接出来，
    /// 否则提示语在界面上永远是空白——两列分别绑 CanIdHex（显示「—」）与
    /// DisplayName（空串），提示语从来没显示出来过。
    /// </para>
    /// </summary>
    public string DisplayName => Alias ?? (IsPlaceholder
        ? MessageName
        : IsMessage ? WatchedSignalRow.MessageDisplayName : SignalName);

    partial void OnAliasChanged(string? value)
    {
        OnPropertyChanged(nameof(DisplayName));
    }
}
