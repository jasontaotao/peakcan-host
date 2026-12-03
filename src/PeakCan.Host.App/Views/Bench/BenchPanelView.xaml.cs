using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services.Bench;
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
        // 第 6 批：切 Tab / Hide 时视觉树可能不卸载，Unloaded 锁回不一定会触发。
        // 视图不可见即锁回所有图形编辑态，避免用户在后台留一个可拖拽的控件。
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible && DataContext is BenchPanelViewModel vm)
                vm.LockAllGraphics();
        };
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

        var vm = DataContext as BenchPanelViewModel;
        if (vm is null) return;

        SyncPalettePicker(vm);

        if (_feedbackTimer is not null)
            return;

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
        // spec §3.4：Unloaded 是锁回兜底。IsVisibleChanged 覆盖切 Tab/Hide，
        // Unloaded 覆盖换模板/移除视觉树；两条都不能少。
        if (DataContext is BenchPanelViewModel vm)
            vm.LockAllGraphics();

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
        if (DataContext is not BenchPanelViewModel vm) return;

        // Esc 锁回所有解锁的图形控件（spec §7.2 要求「面板级监听，不依赖控件有焦点」）。
        // 挂在控件上的 PreviewKeyDown 收不到：可编辑控件是 FrameworkElement，
        // Focusable 默认 false，鼠标点击不会给它键盘焦点。
        if (e.Key == Key.Escape)
        {
            var locked = false;
            foreach (var group in vm.Groups)
                foreach (var c in group.Cards)
                    if (c.IsGraphicallyUnlocked) { c.IsGraphicallyUnlocked = false; locked = true; }

            if (locked) { e.Handled = true; return; }
        }

        if (e.Key != Key.Delete) return;
        if (Keyboard.FocusedElement is TextBox or ComboBox) return;
        if (vm.SelectedCard is not { } card) return;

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

    /// <summary>
    /// 锁图标：切换卡片的图形解锁态（spec §7.2）。
    /// 解锁还要求可发送且未失配——不可发送的卡解锁后拖动只会产生注定编码失败的值。
    /// </summary>
    private void OnLockToggleClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not BenchCardViewModel card) return;

        // ButtonBase 会把 MouseLeftButtonDown 标记为已处理，卡片 Border 的冒泡选中收不到。
        // 必须在这里主动选中：否则这张卡从未 IsSelected 过，切走选中时它的锁回路径不触发，
        // 用户下次点图形区想选卡反而直接改值（误发风险）。
        if (DataContext is BenchPanelViewModel vm) vm.SelectedCard = card;

        if (card.IsGraphicallyUnlocked)
        {
            card.IsGraphicallyUnlocked = false;
            return;
        }
        if (!card.IsSendable || card.IsMismatched) return;

        card.IsGraphicallyUnlocked = true;
    }

    /// <summary>把可选方案灌进下拉并选中当前生效项。重复调用幂等。</summary>
    private void SyncPalettePicker(BenchPanelViewModel vm)
    {
        if (PalettePicker.Items.Count == 0)
        {
            foreach (var name in InstrumentPaletteSwitcher.KnownPalettes)
                PalettePicker.Items.Add(name);
        }
        if (PalettePicker.SelectedItem as string != vm.PaletteName)
            PalettePicker.SelectedItem = vm.PaletteName;
    }

    /// <summary>
    /// 配色下拉：填充可选方案并在选中时写回 VM（VM 会应用并落盘）。
    /// 不用 ItemsSource 绑定：方案名是静态的，代码填充更直接，也避免为一个只读列表
    /// 在 VM 上多开一个集合属性。
    /// </summary>
    private void OnPaletteSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox box || box.SelectedItem is not string name) return;
        if (DataContext is BenchPanelViewModel vm && vm.PaletteName != name) vm.PaletteName = name;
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

/// <summary>
/// 右键菜单「形态」子菜单的构建逻辑。单独放一个 partial 块，便于测试经
/// <see cref="BuildShapeMenu"/> 直接验证菜单内容，不必实例化整个视图。
/// </summary>
public partial class BenchPanelView
{
    /// <summary>
    /// 构建「形态」子菜单。用代码构建而非静态 XAML，因为菜单项随角色与量程动态变化，
    /// 且 <see cref="ContextMenu"/> 不继承 DataContext，代码构建更容易正确接线。
    /// 返回的就是「形态」这一项本身（Header == "形态"），调用方把它挂到右键菜单上。
    /// 供视图与测试共用同一实现。
    /// </summary>
    internal static MenuItem BuildShapeMenu(BenchCardViewModel card)
    {
        ArgumentNullException.ThrowIfNull(card);

        var root = new MenuItem { Header = "形态" };

        if (card.Role == BenchCardRole.Mon)
        {
            // 「大数字」是监视卡清除用户选择的入口（UserControlKind = null）。
            root.Items.Add(ShapeItem(card, "大数字", null));
            root.Items.Add(new Separator());
            root.Items.Add(ShapeItem(card, "表盘", BenchControlKind.Gauge));
            root.Items.Add(ShapeItem(card, "填充条", BenchControlKind.Bar));
            root.Items.Add(ShapeItem(card, "趋势", BenchControlKind.Trend));
        }
        else
        {
            root.Items.Add(ShapeItem(card, "数值框", BenchControlKind.Numeric));
            root.Items.Add(ShapeItem(card, "滑块", BenchControlKind.Slider));
            root.Items.Add(ShapeItem(card, "开关", BenchControlKind.Toggle));
            root.Items.Add(ShapeItem(card, "下拉", BenchControlKind.Enum));
            root.Items.Add(new Separator());
            // phase2 §7.1：控制卡的图形形态渲染成可编辑控件（拖拽设值，默认锁定）。
            // 不提供 Trend：控制卡的趋势没有设值入口。
            root.Items.Add(ShapeItem(card, "表盘", BenchControlKind.Gauge));
            root.Items.Add(ShapeItem(card, "填充条", BenchControlKind.Bar));
        }

        return root;
    }

    private static MenuItem ShapeItem(
        BenchCardViewModel card, string header, BenchControlKind? kind)
    {
        var item = new MenuItem
        {
            Header = header,
            IsCheckable = true,
            // 勾「当前生效项」而非「用户选择」：控制卡未选形态时生效形态是 DBC 推导值，
            // 用 UserControlKind 会让四项全不勾，用户看不到现在是哪个形态（spec §7.2）。
            // 监视卡未选时 EffectiveControlKind 为 null，「大数字」仍正确勾上。
            IsChecked = card.EffectiveControlKind == kind,
        };

        // 表盘、填充条、滑块需要可用量程；其余项始终可用。
        // 判据统一走 HasUsableRange，不要用 CanShowGraphical——后者还要求「监视卡」，
        // 控制卡永远是 false，会把滑块的禁用条件写错。
        var needsRange = kind is BenchControlKind.Gauge or BenchControlKind.Bar
                            or BenchControlKind.Slider;
        if (needsRange && !BenchControlKindResolver.HasUsableRange(card.Signal))
        {
            item.IsEnabled = false;
            item.ToolTip = "量程无效，无法显示该形态";
            // 禁用项默认不显示 ToolTip，必须显式打开（仓库已有先例 BenchPanelView.xaml:481）。
            ToolTipService.SetShowOnDisabled(item, true);
        }

        item.Click += (_, _) =>
        {
            card.UserControlKind = kind;
        };
        return item;
    }

    /// <summary>趋势线数量上限（含主信号）。spec §5.1。</summary>
    internal const int MaxTrendLines = 4;

    /// <summary>
    /// 构建「叠加信号」子菜单。只列同报文的其它信号；已挂的项打勾，点击即移除。
    /// <para>
    /// 接收报文而非从卡片反查：<see cref="BenchCardViewModel"/> 只存报文名，不存报文对象，
    /// 让它反向依赖组会把测试基础设施也拖进来。调用方（VM）按卡片找到所属组再传报文。
    /// </para>
    /// </summary>
    internal static MenuItem BuildOverlayMenu(
        BenchCardViewModel card, Message? message, Action<BenchCardViewModel>? onChanged = null)
    {
        ArgumentNullException.ThrowIfNull(card);
        var root = new MenuItem { Header = "叠加信号" };

        if (message is null)
        {
            root.IsEnabled = false;
            root.ToolTip = "报文不在当前 DBC 中，无法叠加";
            ToolTipService.SetShowOnDisabled(root, true);
            return root;
        }

        var atLimit = card.TrendLineCount >= MaxTrendLines;
        foreach (var signal in message.Signals)
        {
            // muxor 由组头分支选择器控制，不单独成线；主信号自己不能叠加自己。
            if (signal.IsMultiplexor || signal.Name == card.SignalName) continue;

            var isOn = card.TrendSignalNames.Contains(signal.Name);
            var item = new MenuItem
            {
                Header = signal.Name,
                IsCheckable = true,
                IsChecked = isOn,
                // 到上限时只禁用「新增」；已勾选的必须仍可点，否则用户被锁死在满线上。
                IsEnabled = isOn || !atLimit,
            };
            if (!item.IsEnabled)
            {
                item.ToolTip = $"最多叠加 {MaxTrendLines} 条线，先移除一条再加";
                ToolTipService.SetShowOnDisabled(item, true);
            }

            var name = signal.Name;
            item.Click += (_, _) => ToggleOverlay(card, message, name, onChanged);
            root.Items.Add(item);
        }

        return root;
    }

    /// <summary>勾上/去掉一条叠加线，并把解码定义按当前报文重解。</summary>
    private static void ToggleOverlay(
        BenchCardViewModel card, Message message, string signalName,
        Action<BenchCardViewModel>? onChanged)
    {
        var current = card.TrendSignalNames.Skip(1).ToList();
        if (!current.Remove(signalName))
        {
            if (current.Count >= MaxTrendLines - 1) return;
            current.Add(signalName);
        }
        card.SetOverlaySignals(current);
        card.ResolveTrendSignals(message);
        // SetOverlaySignals 不走 ValueOrArmChanged / ControlKindChanged，
        // 不在这里通知一次，用户「只改了叠加」这个操作永远不落盘。
        onChanged?.Invoke(card);
    }

    /// <summary>
    /// 叠加信号子菜单在打开时按当前卡片重建。与形态子菜单同款：菜单项随当前叠加状态变化，
    /// 且 ContextMenu 不继承 DataContext，只能经 PlacementTarget 拿卡片。
    /// </summary>
    private void OnOverlaySubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menuItem
            || menuItem.Parent is not ContextMenu { PlacementTarget: FrameworkElement target }
            || target.DataContext is not BenchCardViewModel card
            || DataContext is not BenchPanelViewModel vm)
        {
            return;
        }

        // 卡片只存报文名；报文对象在组里。找不到组说明报文已不在 DBC 中，菜单自己会禁用。
        var message = vm.Groups.FirstOrDefault(g => g.MessageName == card.MessageName)?.Message;
        ReplaceSubmenuItems(menuItem, BuildOverlayMenu(card, message, vm.NotifyOverlayChanged));
    }

    /// <summary>
    /// 用 <paramref name="built"/> 的子项替换子菜单现有子项。
    /// 先加后删：Items.Clear() 会让 HasItems 瞬时为 false，MenuItem.UpdateRole 把角色
    /// 从 SubmenuHeader 打回 SubmenuItem，主题模板切到无 Popup 的模板（子菜单会闪一下或直接关掉）。
    /// </summary>
    private static void ReplaceSubmenuItems(MenuItem menuItem, MenuItem built)
    {
        var stale = menuItem.Items.OfType<object>().ToArray();
        foreach (var item in built.Items.OfType<object>().ToArray())
        {
            // 先摘离旧父级再挂到新菜单，否则会抛「元素已有父级」。
            built.Items.Remove(item);
            menuItem.Items.Add(item);
        }
        foreach (var item in stale)
        {
            menuItem.Items.Remove(item);
        }
    }

    /// <summary>
    /// 形态子菜单在打开时按当前卡片重建：菜单项随角色与量程变化，
    /// 且 ContextMenu 不继承 DataContext，只能经 PlacementTarget 拿卡片。
    /// </summary>
    private void OnShapeSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menuItem
            || menuItem.Parent is not ContextMenu { PlacementTarget: FrameworkElement target }
            || target.DataContext is not BenchCardViewModel card)
        {
            return;
        }

        // 重建而非复用：卡片在两次打开之间可能换了角色相容性（DBC 重载改了量程）。
        ReplaceSubmenuItems(menuItem, BuildShapeMenu(card));
    }
}
