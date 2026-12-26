using System.Windows;
using System.Windows.Input;
using PeakCan.Host.App.Services.Ui;

namespace PeakCan.Host.App.Windows;

/// <summary>快速切换窗口和命令面板。窗口本身不持有业务状态。</summary>
public partial class CommandPaletteWindow : Window
{
    public CommandPaletteViewModel ViewModel { get; }

    public CommandPaletteWindow(IEnumerable<CommandPaletteItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        InitializeComponent();
        ViewModel = new CommandPaletteViewModel(items);
        DataContext = ViewModel;
        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += (_, _) =>
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        };
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Close();
                e.Handled = true;
                return;
            case Key.Enter:
                ViewModel.ExecuteSelectedCommand.Execute(null);
                Close();
                e.Handled = true;
                return;
            case Key.Down:
                MoveSelection(1);
                e.Handled = true;
                return;
            case Key.Up:
                MoveSelection(-1);
                e.Handled = true;
                return;
        }
    }

    private void MoveSelection(int delta)
    {
        if (ItemsList.Items.Count == 0) return;
        var current = ItemsList.SelectedIndex;
        if (current < 0) current = delta > 0 ? -1 : ItemsList.Items.Count;
        ItemsList.SelectedIndex = Math.Clamp(current + delta, 0, ItemsList.Items.Count - 1);
        ItemsList.ScrollIntoView(ItemsList.SelectedItem);
    }
}
