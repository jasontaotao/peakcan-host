using System.Windows;
using System.Windows.Controls;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.Rows;

namespace PeakCan.Host.App.Views.Uds;

/// <summary>目录筛选只影响当前视图，原始列表和已读数据保留在诊断会话中。</summary>
public partial class UdsDidView : UserControl
{
    private OdxImportViewModel? _import;

    public UdsDidView()
    {
        InitializeComponent();
        Loaded += (_, _) => AttachImport();
        DataContextChanged += (_, _) => { if (IsLoaded) AttachImport(); };
        Unloaded += (_, _) =>
        {
            DetachImport();
            DidGrid.Items.Filter = null;
        };
    }

    private void AttachImport()
    {
        DetachImport();
        _import = (DataContext as UdsViewModel)?.OdxImport;
        if (_import is not null) _import.ImportCompleted += OnImportCompleted;
        ApplyFilter();
    }

    private void DetachImport()
    {
        if (_import is not null) _import.ImportCompleted -= OnImportCompleted;
        _import = null;
    }

    private void OnImportCompleted(object? sender, EventArgs e) => ApplyFilter();

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) ApplyFilter();
    }

    private void ApplyFilter()
    {
        var query = SearchBox.Text.Trim();
        var idQuery = query.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? query[2..] : query;
        var writable = WritableOnly.IsChecked == true;
        DidGrid.Items.Filter = query.Length == 0 && !writable ? null : item =>
            item is DidRow row && (!writable || row.Writable) &&
            (row.IdText.AsSpan(2).Contains(idQuery, StringComparison.OrdinalIgnoreCase) ||
             row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             row.Description.Contains(query, StringComparison.OrdinalIgnoreCase));

        // 重新导入时 VM 默认选中首行。空表原本就没有选中项，WPF 不会再回写 null。
        if (DidGrid.Items.Count == 0)
        {
            if (DataContext is UdsViewModel uds && ReferenceEquals(DidGrid.ItemsSource, uds.Did.Dids))
                uds.Did.SelectedDid = null;
            return;
        }
        if (DidGrid.SelectedIndex < 0)
            DidGrid.SelectedIndex = 0;
        if (DidGrid.SelectedItem is { } selected) DidGrid.ScrollIntoView(selected);
    }

    private void OnResetFilter(object sender, RoutedEventArgs e)
    {
        WritableOnly.IsChecked = false;
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void OnDidSelected(object sender, SelectionChangedEventArgs e)
    {
        DetailScroll?.ScrollToTop();
        if (IsLoaded && DidGrid.SelectedItem is { } row) DidGrid.ScrollIntoView(row);
    }

    private void OnLayoutSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        // 视图可以单独停靠，判断实际可用宽度，不依赖主窗口尺寸。
        var stacked = e.NewSize.Width < 655;
        ListColumn.Width = new GridLength(stacked ? 1 : 0.98, GridUnitType.Star);
        DetailColumn.Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        ListRow.Height = new GridLength(stacked ? 0.62 : 1, GridUnitType.Star);
        DetailRow.Height = stacked ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        Grid.SetColumn(Details, stacked ? 0 : 1);
        Grid.SetRow(Details, stacked ? 1 : 0);
        Details.Margin = stacked ? new Thickness(0, 8, 0, 0) : new Thickness(10, 0, 0, 0);
        if (DidGrid.SelectedItem is { } row) DidGrid.ScrollIntoView(row);
    }
}
