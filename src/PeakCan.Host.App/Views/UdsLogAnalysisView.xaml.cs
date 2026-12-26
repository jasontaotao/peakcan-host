using System.Windows;
using System.Windows.Controls;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Analysis.Uds;

namespace PeakCan.Host.App.Views;

/// <summary>
/// 日志分析页签：业务逻辑全部在 <c>UdsLogAnalysisViewModel</c>，
/// code-behind 只接一件事——「定位到某条事务」时把那一行滚进可视区。
/// <para>
/// <b>为什么这件事不能放在 VM：</b>改 <c>SelectedTransaction</c> 只换右栏内容，
/// DataGrid 不会自己滚到新选中的行；虚拟化表格里目标行往往在视口之外，
/// 用户看到的是「点了没反应」。滚动是纯视图行为。
/// </para>
/// </summary>
public partial class UdsLogAnalysisView : UserControl
{
    private UdsLogAnalysisViewModel? _viewModel;
    private double _sideBySideDetailWidth = 340;

    public UdsLogAnalysisView()
    {
        InitializeComponent();
        // 页签切换会卸载/重载本控件：两个时机都重新挂，避免重载后定位失效。
        DataContextChanged += (_, e) => Attach(e.NewValue as UdsLogAnalysisViewModel);
        Loaded += (_, _) => Attach(DataContext as UdsLogAnalysisViewModel);
        // 关窗时必须解绑：VM 是 DI 单例，视图随窗口销毁；不解绑的话事件
        // 会一直持有已关闭窗口的视图（及其 DataGrid），每开关一次累积一个，
        // 之后每次分析/筛选都要让所有残留视图各走一遍集合变更。
        Unloaded += (_, _) => Attach(null);
    }

    private void Attach(UdsLogAnalysisViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel)) return;

        if (_viewModel is not null)
        {
            _viewModel.LocateRequested -= RevealTransaction;
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _viewModel = viewModel;

        if (_viewModel is not null)
        {
            _viewModel.LocateRequested += RevealTransaction;
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            ApplyDetailsOrientation(_viewModel.IsDetailsVertical);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UdsLogAnalysisViewModel.IsDetailsVertical))
            ApplyDetailsOrientation(_viewModel?.IsDetailsVertical == true);
    }

    /// <summary>切换“右侧并排”与“上下排列”两种事务详情布局（纯视图行为）。</summary>
    private void ApplyDetailsOrientation(bool vertical)
    {
        if (MainDetailGrid is null) return;
        var columns = MainDetailGrid.ColumnDefinitions;
        var rows = MainDetailGrid.RowDefinitions;
        if (vertical)
        {
            if (columns[2].ActualWidth >= 240)
                _sideBySideDetailWidth = Math.Clamp(columns[2].ActualWidth, 240, 1000);
            columns[0].MinWidth = 0;
            columns[1].Width = new GridLength(0);
            columns[2].MinWidth = 0;
            columns[2].MaxWidth = double.PositiveInfinity;
            columns[2].Width = new GridLength(0);
            rows[1].Height = new GridLength(5);
            rows[2].Height = new GridLength(260);

            Grid.SetRow(TransactionGrid, 0);
            Grid.SetColumn(TransactionGrid, 0);
            Grid.SetRowSpan(TransactionGrid, 1);
            Grid.SetColumnSpan(TransactionGrid, 3);

            Grid.SetRow(DetailSplitter, 1);
            Grid.SetColumn(DetailSplitter, 0);
            Grid.SetRowSpan(DetailSplitter, 1);
            Grid.SetColumnSpan(DetailSplitter, 3);
            DetailSplitter.Width = double.NaN;
            DetailSplitter.Height = 5;
            DetailSplitter.HorizontalAlignment = HorizontalAlignment.Stretch;
            DetailSplitter.VerticalAlignment = VerticalAlignment.Center;

            Grid.SetRow(DetailsTabs, 2);
            Grid.SetColumn(DetailsTabs, 0);
            Grid.SetRowSpan(DetailsTabs, 1);
            Grid.SetColumnSpan(DetailsTabs, 3);
            DetailsTabs.Margin = new Thickness(0, 4, 0, 0);
        }
        else
        {
            // 重新挂载/切回并排时保留用户拖拽后的宽度；零宽说明刚从上下布局切回。
            if (columns[2].ActualWidth >= 240)
                _sideBySideDetailWidth = Math.Clamp(columns[2].ActualWidth, 240, 1000);
            columns[0].MinWidth = 320;
            columns[1].Width = GridLength.Auto;
            columns[2].MinWidth = 240;
            columns[2].MaxWidth = 1000;
            columns[2].Width = new GridLength(_sideBySideDetailWidth);
            rows[1].Height = new GridLength(0);
            rows[2].Height = new GridLength(0);

            Grid.SetRow(TransactionGrid, 0);
            Grid.SetColumn(TransactionGrid, 0);
            Grid.SetRowSpan(TransactionGrid, 3);
            Grid.SetColumnSpan(TransactionGrid, 1);

            Grid.SetRow(DetailSplitter, 0);
            Grid.SetColumn(DetailSplitter, 1);
            Grid.SetRowSpan(DetailSplitter, 3);
            Grid.SetColumnSpan(DetailSplitter, 1);
            DetailSplitter.Width = 5;
            DetailSplitter.Height = double.NaN;
            DetailSplitter.HorizontalAlignment = HorizontalAlignment.Center;
            DetailSplitter.VerticalAlignment = VerticalAlignment.Stretch;

            Grid.SetRow(DetailsTabs, 0);
            Grid.SetColumn(DetailsTabs, 2);
            Grid.SetRowSpan(DetailsTabs, 3);
            Grid.SetColumnSpan(DetailsTabs, 1);
            DetailsTabs.Margin = new Thickness(4, 0, 0, 0);
        }
    }

    private void OnTransactionGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 按表格可用宽度收起辅助列，关键字段与总耗时始终保留；完整信息仍可在详情中查看。
        var visibility = e.NewSize.Width >= 822 ? Visibility.Visible : Visibility.Collapsed;
        PendingColumn.Visibility = NrcColumn.Visibility = NrcNameColumn.Visibility =
            FirstResponseColumn.Visibility = FlagsColumn.Visibility = UnknownColumn.Visibility = visibility;
    }

    private void RevealTransaction(UdsOfflineTransaction transaction)
    {
        // VM 只在滚动成功后提交 SelectedTransaction（先滚动后提交）；
        // 这里若抛异常，VM 会恢复筛选并显示定位失败，不留下假选中。
        TransactionGrid.ScrollIntoView(transaction);
        TransactionGrid.UpdateLayout();
    }
}
