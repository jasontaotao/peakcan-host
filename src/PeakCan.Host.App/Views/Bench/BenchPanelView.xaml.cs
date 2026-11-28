using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using PeakCan.Host.App.Models.Bench;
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
    private Window? _hookedWindow;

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

        // Delete 删除选中卡：挂在窗口上，避免 Border 不可聚焦导致按键收不到。
        if (_hookedWindow is null && Window.GetWindow(this) is { } window)
        {
            _hookedWindow = window;
            _hookedWindow.PreviewKeyDown += OnWindowPreviewKeyDown;
        }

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
        if (_hookedWindow is not null)
        {
            _hookedWindow.PreviewKeyDown -= OnWindowPreviewKeyDown;
            _hookedWindow = null;
        }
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

    /// <summary>点击卡片选中（spec §5.1：选中卡强调色描边，Delete 作用于它）。</summary>
    private void OnCardMouseDown(object sender, MouseButtonEventArgs e)
        => SelectCard(sender);

    /// <summary>右键先选中再弹菜单，避免菜单操作作用在另一张卡上。</summary>
    private void OnCardRightButtonDown(object sender, MouseButtonEventArgs e)
        => SelectCard(sender);

    private void SelectCard(object sender)
    {
        if ((sender as FrameworkElement)?.DataContext is BenchCardViewModel card
            && DataContext is BenchPanelViewModel vm)
        {
            vm.SelectedCard = card;
        }
    }

    /// <summary>Delete 删除选中卡；输入框/下拉框内不抢键（否则删的是文本）。</summary>
    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Delete) return;
        if (Keyboard.FocusedElement is TextBox or ComboBox) return;
        if (DataContext is not BenchPanelViewModel vm || vm.SelectedCard is not { } card) return;

        vm.Remove(card);
        e.Handled = true;
    }

    /// <summary>进入编辑：记录 Esc 回滚基线（spec §5.3）。</summary>
    private void OnValueBoxGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox { DataContext: BenchCardViewModel card }) card.BeginEdit();
    }

    /// <summary>失焦提交（spec §5.3）。Explicit 绑定保证只有 Enter/失焦才落到 VM。</summary>
    private void OnValueBoxLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox box) CommitValueBox(box);
    }

    private void OnValueBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box) return;

        if (e.Key == Key.Enter)
        {
            CommitValueBox(box);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            if (box.DataContext is BenchCardViewModel card) card.CancelEdit();
            // 回滚是 VM 侧改值；目标框需要显式重取（Explicit 绑定不会自动回写）。
            box.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
            e.Handled = true;
        }
    }

    private static void CommitValueBox(TextBox box)
        => box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();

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

/// <summary>
/// 按 <see cref="BenchCardViewModel.EffectiveControlKind"/> 选图形模板。
/// <para>
/// 用 <see cref="DataTemplateSelector"/> 而非在 <c>ContentControl.Style</c> 里写
/// <c>DataTrigger</c> 切 <c>ContentTemplate</c>：值控件那四个模板的触发器写法在这里会
/// 变成「默认 Gauge + 两个覆盖」，一旦将来加入第四个图形形态就要再加一条触发器且
/// 默认值会随枚举扩展悄悄改变语义。selector 用 <c>switch</c> 表达式，枚举加值时
/// 编译器不会提醒，但至少映射关系集中在一处、可单测。
/// </para>
/// </summary>
public sealed class BenchGraphicalTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Gauge { get; set; }
    public DataTemplate? Bar { get; set; }
    public DataTemplate? Trend { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container)
        => item is BenchCardViewModel card
            ? card.EffectiveControlKind switch
            {
                BenchControlKind.Gauge => Gauge,
                BenchControlKind.Bar => Bar,
                BenchControlKind.Trend => Trend,
                _ => null,
            }
            : null;
}
