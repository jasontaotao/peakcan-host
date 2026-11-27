using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using PeakCan.Host.App.ViewModels.Bench;

namespace PeakCan.Host.App.Views.Bench;

/// <summary>
/// 台架面板视图。定时器属视图层（T5 评审定案，XcpView 同款）：
/// 33 ms 刷新反馈，200 ms 轮询调度器状态。Unloaded 即停拍，
/// singleton VM 的状态（卡片/值/武装）保留给下次开窗。
/// </summary>
public partial class BenchPanelView : UserControl
{
    private DispatcherTimer? _feedbackTimer;
    private DispatcherTimer? _statusTimer;
    private Func<Window?>? _ownerProvider;

    public BenchPanelView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        DataContextChanged += (_, _) => AttachOwnerProvider();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // 模态窗口（选择器 / 启动确认）要用面板窗口当 owner；DataContext 可能
        // 晚于 ctor 就位，所以 Loaded 与 DataContextChanged 都挂一次（幂等）。
        AttachOwnerProvider();

        if (_feedbackTimer is not null)
            return;

        var vm = DataContext as BenchPanelViewModel;
        if (vm is null) return;

        _feedbackTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(33),
        };
        _feedbackTimer.Tick += (_, _) => vm.RefreshFeedback();
        _feedbackTimer.Start();

        _statusTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200),
        };
        _statusTimer.Tick += (_, _) => vm.PollSchedulerStatus();
        _statusTimer.Start();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _feedbackTimer?.Stop();
        _statusTimer?.Stop();
        _feedbackTimer = null;
        _statusTimer = null;
        DetachOwnerProvider();
    }

    private void AttachOwnerProvider()
    {
        if (DataContext is not BenchPanelViewModel vm) return;
        if (_ownerProvider is not null && ReferenceEquals(vm.OwnerProvider, _ownerProvider)) return;

        _ownerProvider = () => Window.GetWindow(this);
        vm.OwnerProvider = _ownerProvider;
    }

    private void DetachOwnerProvider()
    {
        if (DataContext is BenchPanelViewModel vm
            && _ownerProvider is not null
            && ReferenceEquals(vm.OwnerProvider, _ownerProvider))
        {
            vm.OwnerProvider = null;
        }
        _ownerProvider = null;
    }

    /// <summary>组头「停发 / 恢复」：翻转组级停发态（落盘与计划刷新由 VM 监听属性变化完成）。</summary>
    private void OnToggleGroupStoppedClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BenchGroupViewModel group)
            group.IsStopped = !group.IsStopped;
    }

    private void OnCardMoveUpClick(object sender, RoutedEventArgs e)
        => ApplyCardAction(sender, static (vm, card) => vm.MoveUp(card));

    private void OnCardMoveDownClick(object sender, RoutedEventArgs e)
        => ApplyCardAction(sender, static (vm, card) => vm.MoveDown(card));

    private void OnCardRemoveClick(object sender, RoutedEventArgs e)
        => ApplyCardAction(sender, static (vm, card) => vm.Remove(card));

    /// <summary>
    /// 右键菜单在弹出树里不继承 DataContext，必须经 PlacementTarget 回到卡片 Border。
    /// </summary>
    private void ApplyCardAction(object sender, Action<BenchPanelViewModel, BenchCardViewModel> action)
    {
        if (sender is not MenuItem { Parent: ContextMenu { PlacementTarget: FrameworkElement target } }
            || target.DataContext is not BenchCardViewModel card
            || DataContext is not BenchPanelViewModel vm)
        {
            return;
        }

        action(vm, card);
    }
}

/// <summary>
/// Toggle 值控件的 bool ↔ double 转换：0 = 关，非 0 = 开。只用于 1-bit CheckBox，
/// 不参与编码（编码仍读 <see cref="BenchCardViewModel.Value"/>）。
/// </summary>
public sealed class DoubleToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is double d && d != 0;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? 1d : 0d;
}
