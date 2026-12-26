using System.Collections.ObjectModel;
using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PeakCan.Host.App.Services.Ui;

/// <summary>命令面板中的一条可执行入口。</summary>
public sealed record CommandPaletteItem(
    string Id,
    string Title,
    string Group,
    string Shortcut,
    ICommand Command,
    object? CommandParameter = null,
    string? Detail = null)
{
    public bool Matches(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var needle = query.Trim();
        return Contains(Title, needle)
            || Contains(Group, needle)
            || Contains(Shortcut, needle)
            || Contains(Detail, needle);
    }

    private static bool Contains(string? value, string needle)
        => value?.Contains(needle, StringComparison.CurrentCultureIgnoreCase) == true;
}

/// <summary>
/// P1 快速切换/命令面板状态。筛选逻辑保持在纯 ViewModel 中，窗口只负责
/// 键盘焦点和显示，便于没有 WPF 窗口的测试覆盖搜索与执行语义。
/// </summary>
public sealed partial class CommandPaletteViewModel : ObservableObject
{
    private readonly IReadOnlyList<CommandPaletteItem> _items;

    public ObservableCollection<CommandPaletteItem> FilteredItems { get; } = new();

    [ObservableProperty]
    private string _searchText = "";

    [ObservableProperty]
    private CommandPaletteItem? _selectedItem;

    public CommandPaletteViewModel(IEnumerable<CommandPaletteItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        _items = items
            .Where(item => item is not null && !string.IsNullOrWhiteSpace(item.Id))
            .ToArray();
        Refresh();
    }

    [RelayCommand]
    private void ExecuteSelected()
    {
        var item = SelectedItem;
        if (item is null || !item.Command.CanExecute(item.CommandParameter)) return;
        item.Command.Execute(item.CommandParameter);
    }

    partial void OnSearchTextChanged(string value) => Refresh();

    private void Refresh()
    {
        var selectedId = SelectedItem?.Id;
        FilteredItems.Clear();
        foreach (var item in _items)
        {
            if (item.Matches(SearchText)) FilteredItems.Add(item);
        }

        if (selectedId is not null
            && FilteredItems.FirstOrDefault(item => item.Id == selectedId) is { } retained)
        {
            SelectedItem = retained;
        }
        else if (FilteredItems.Count > 0)
        {
            SelectedItem = FilteredItems[0];
        }
        else if (FilteredItems.Count == 0)
        {
            SelectedItem = null;
        }
    }
}
