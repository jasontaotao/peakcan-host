using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Views;

public partial class TransmitView : UserControl
{
    // 列顺序：类型(0) ID(1) 数据(2) 通道(3) 周期(4) 成功(5) 失败(6) 状态(7)
    private static readonly int[] SecondaryColumnIndexes = { 0, 2, 5, 6 };

    private TransmitViewModel? _viewModel;

    public TransmitView()
    {
        InitializeComponent();
        SizeChanged += OnSizeChanged;
        DataContextChanged += (_, e) => Attach(e.NewValue as TransmitViewModel);
        Loaded += (_, _) => Attach(DataContext as TransmitViewModel);
        Unloaded += (_, _) => Attach(null);
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
        => ApplyLayout(TransmitLayoutPolicy.ModeFor(e.NewSize.Width));

    private void ApplyLayout(TransmitLayoutMode mode)
    {
        if (TransmitGrid is null) return;
        var showSecondary = mode != TransmitLayoutMode.Compact;
        foreach (var index in SecondaryColumnIndexes)
        {
            if (index < TransmitGrid.Columns.Count)
                TransmitGrid.Columns[index].Visibility = showSecondary ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void Attach(TransmitViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel)) return;
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = viewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
            ApplyEditorMaximized(_viewModel.IsEditorMaximized);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TransmitViewModel.IsEditorMaximized))
            ApplyEditorMaximized(_viewModel?.IsEditorMaximized == true);
    }

    /// <summary>编辑详情占满主区 / 还原为“配置 + 列表 + 下方详情”两段布局。</summary>
    private void ApplyEditorMaximized(bool maximized)
    {
        if (LayoutGrid is null) return;
        var rows = LayoutGrid.RowDefinitions;
        if (rows.Count < 4) return;
        if (maximized)
        {
            rows[0].Height = new GridLength(0);
            rows[1].Height = new GridLength(0);
            rows[2].Height = new GridLength(0);
            rows[3].Height = new GridLength(1, GridUnitType.Star);
            DetailExpander.IsExpanded = true;
            DetailScroll.MaxHeight = double.PositiveInfinity;
        }
        else
        {
            rows[0].Height = GridLength.Auto;
            rows[1].Height = GridLength.Auto;
            rows[2].Height = new GridLength(1, GridUnitType.Star);
            rows[3].Height = GridLength.Auto;
            DetailScroll.MaxHeight = 280;
        }
    }
}
