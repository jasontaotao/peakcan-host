namespace PeakCan.Host.App.Views;

/// <summary>
/// 聊天输入框的焦点票据状态机（4e-3 子 spec §8.1）。
/// <para>
/// 从控件里抽出来，让两条竞态路径可以在无头测试里钉住：
/// <list type="number">
///   <item>非活动窗口的宿主**丢弃**票据（保留到之后激活会让旧 Handoff 突然抢焦点）；</item>
///   <item><c>Dispatcher</c> 回调执行前**二次校验**活动状态（调度与执行之间可能已改变）。</item>
/// </list>
/// WPF 的真实焦点转移无法在 CI 断言，但这两条判定必须可回归——删掉任一条，
/// 双宿主抢焦点的 4e-1 欠账会静默复发。
/// </para>
/// </summary>
internal sealed class ChatFocusGate
{
    private readonly Func<bool> _isVisible;
    private readonly Func<bool> _shouldFocusNow;
    private readonly Action<Action> _schedule;
    private readonly Action _focus;
    private bool _pending;

    /// <param name="isVisible">控件当前是否可见（Tab 切换完成前不可聚焦）。</param>
    /// <param name="shouldFocusNow">窗口是否处于活动态（WPF 的权威判据）。</param>
    /// <param name="schedule">把动作排入 Dispatcher（测试可同步收集）。</param>
    /// <param name="focus">真正移动焦点（测试用计数替代）。</param>
    public ChatFocusGate(
        Func<bool> isVisible,
        Func<bool> shouldFocusNow,
        Action<Action> schedule,
        Action focus)
    {
        _isVisible = isVisible ?? throw new ArgumentNullException(nameof(isVisible));
        _shouldFocusNow = shouldFocusNow ?? throw new ArgumentNullException(nameof(shouldFocusNow));
        _schedule = schedule ?? throw new ArgumentNullException(nameof(schedule));
        _focus = focus ?? throw new ArgumentNullException(nameof(focus));
    }

    /// <summary>收到一张新票据（预填/Handoff）。</summary>
    public void Request()
    {
        _pending = true;
        TryFocus();
    }

    /// <summary>可见性或窗口状态变化时再试一次。</summary>
    public void TryFocus()
    {
        if (!_pending || !_isVisible()) return;

        // 双宿主（TraceViewer 窗口 + ai 停靠视图）共享同一 ChatInputFocusTicket。
        // 只有**活动窗口**的宿主可以抢焦点：用户正在另一处打字时，这张票据
        // 来自别处的 Handoff/预填，不该把焦点从键盘下抽走。
        // 非活动时丢弃票据，而不是留到之后激活再执行。
        if (!_shouldFocusNow())
        {
            _pending = false;
            return;
        }

        _pending = false;
        // Tab 切换后的布局/模板应用可能还没完成，延后到输入优先级再聚焦。
        _schedule(() =>
        {
            // 调度与执行之间活动窗口可能已改变：回调里再校验一次。
            if (!_shouldFocusNow()) return;
            _focus();
        });
    }
}
