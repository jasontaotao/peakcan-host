using System.Windows;
using System.Windows.Input;

namespace PeakCan.Host.App.Controls.Bench;

/// <summary>
/// 可编辑控件的共享基类：解锁状态与「五路自动锁回」生命周期（phase2 §7.2）。
/// <para>
/// 为什么锁回路径要这么多条：可编辑控件会写值，而控制卡的值会被发到台架上的真实 ECU。
/// 任何一条路径漏掉，都会留下一个「用户以为已经锁上了、实际还能拖」的窗口。
/// 五条路径覆盖了用户离开编辑态的全部现实方式：
/// </para>
/// <list type="number">
/// <item>松手（<see cref="OnMouseLeftButtonUp"/>）——一次拖拽结束。</item>
/// <item>Esc——最直觉的取消动作。</item>
/// <item>窗口失活——切到别的程序再回来。</item>
/// <item>控件被移出视觉树（Unloaded）——换模板、卡片被删、面板关闭。</item>
/// <item>控件被禁用（IsEnabledChanged）——卡片失配、DBC 重载后不可发送。</item>
/// </list>
/// <para>
/// 第六种「失去选中」由视图层驱动：卡片 VM 的 <c>IsSelected</c> 变化时调 <see cref="Lock"/>，
/// 因为选中是卡片的属性，不是控件的。
/// </para>
/// </summary>
public abstract class BenchEditableControlBase : FrameworkElement
{
    public static readonly DependencyProperty IsUnlockedProperty = DependencyProperty.Register(
        nameof(IsUnlocked), typeof(bool), typeof(BenchEditableControlBase),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    private Window? _hostWindow;

    protected BenchEditableControlBase()
    {
        // 路径 4：移出视觉树。除锁回外还要解绑窗口钩子——只 Lock 不解绑时，
        // 主窗口的 Deactivated 会一直持有已卸载的控件，反复切形态/删卡就逐次泄漏。
        Unloaded += (_, _) => { DetachHostWindow(); Lock(); };
        // 路径 5：被禁用。
        IsEnabledChanged += (_, _) => { if (!IsEnabled) Lock(); };
        // 挂窗口钩子需要先进入视觉树。
        Loaded += (_, _) => AttachHostWindow();
    }

    /// <summary>测试钩子：当前是否还挂着宿主窗口的 Deactivated 订阅。</summary>
    internal bool IsHookedToHostWindowForTests => _hostWindow is not null;

    /// <summary>解锁态。默认 false——锁定是唯一安全的初始状态。</summary>
    public bool IsUnlocked
    {
        get => (bool)GetValue(IsUnlockedProperty);
        set => SetValue(IsUnlockedProperty, value);
    }

    /// <summary>
    /// 锁回：释放捕获、清解锁标志。所有锁回路径都走这里，
    /// 保证「锁上」这件事只有一份实现（漏一条路径就是一次误触机会）。
    /// </summary>
    public void Lock()
    {
        if (IsMouseCaptured) ReleaseMouseCapture();
        IsUnlocked = false;
    }

    /// <summary>测试钩子：模拟宿主窗口失活。生产路径由 <see cref="Window.Deactivated"/> 触发。</summary>
    internal void OnHostWindowDeactivatedForTests() => Lock();

    /// <summary>
    /// 挂到宿主窗口：失活时锁回，并接管 Esc。
    /// 换宿主（重新进树）时要先摘旧钩子，否则旧窗口一直持有本控件的引用。
    /// </summary>
    private void AttachHostWindow()
    {
        var window = Window.GetWindow(this);
        if (ReferenceEquals(window, _hostWindow)) return;

        DetachHostWindow();
        _hostWindow = window;
        if (_hostWindow is not null) _hostWindow.Deactivated += OnHostWindowDeactivated;
        // PreviewKeyDown 挂在自己身上：键盘焦点在控件内时 Esc 才能到达。
        PreviewKeyDown -= OnPreviewKeyDown;
        PreviewKeyDown += OnPreviewKeyDown;
    }

    private void DetachHostWindow()
    {
        if (_hostWindow is not null) _hostWindow.Deactivated -= OnHostWindowDeactivated;
        _hostWindow = null;
    }

    // 路径 3：窗口失活。
    private void OnHostWindowDeactivated(object? sender, EventArgs e) => Lock();

    // 路径 2：Esc。
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !IsUnlocked) return;
        Lock();
        e.Handled = true;
    }

    /// <summary>路径 1：松手结束一次拖拽。</summary>
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        Lock();
    }

    /// <summary>
    /// 捕获被别的元素/系统抢走时锁回（spec §7.2 明确要求）。
    /// 不处理的话 <see cref="OnMouseLeftButtonUp"/> 永远不会到达控件，编辑态会一直留着。
    /// 只在「本来就没捕获」时跳过，避免 <see cref="Lock"/> 里的 ReleaseMouseCapture 递归触发。
    /// </summary>
    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (IsUnlocked) IsUnlocked = false;
    }

    /// <summary>
    /// 解锁态下按下即捕获鼠标并开始拖拽；锁定态什么都不做，也不标记已处理——
    /// 事件继续冒泡，卡片选中仍然工作。
    /// </summary>
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!IsUnlocked) return;

        CaptureMouse();
        ApplyPointerCore(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!IsUnlocked || !IsMouseCaptured) return;
        ApplyPointerCore(e.GetPosition(this));
    }

    /// <summary>
    /// 在给定位置应用一次指针移动。锁定态直接返回——这是防误触的唯一守卫。
    /// </summary>
    internal void ApplyPointer(Point point)
    {
        if (!IsUnlocked) return;
        ApplyPointerCore(point);
    }

    /// <summary>子类实现：把坐标换算成值并写入。</summary>
    private protected abstract void ApplyPointerCore(Point point);
}
