using System.Windows;
using AvalonDock;
using AvalonDock.Layout;

namespace PeakCan.Host.App.Workspace.Wpf;

/// <summary>
/// <c>Dirkster.AvalonDock 5.1.0</c> 停靠壳适配器。
/// <para>
/// 架构边界：AvalonDock 类型只允许出现在本文件；ViewModel / 领域层不得引用
/// <c>AvalonDock.*</c>，否则替换停靠库会波及业务层（ADR §8.3）。
/// </para>
/// <para>
/// 实例契约：<see cref="Attach"/> 把调用方传入的 <c>view</c> / <c>viewModel</c>
/// 原样放进布局模型；<see cref="Detach"/> / <see cref="Reattach"/> 只移动
/// <c>LayoutAnchorable</c>，不构造新的视图或 ViewModel。
/// </para>
/// <para>
/// 时序：<c>LayoutContent.Float()</c> 在宿主窗口尚未显示时会被库推迟到
/// <c>Loaded</c>（ADR §5.8）。因此 <see cref="Detach"/> 之后不要同步断言
/// “已经浮动”；<see cref="Reattach"/> 会检测“已请求 Detach 但尚未真正浮动”并抛异常，
/// 不会静默成功。
/// </para>
/// <para>
/// 线程：所有方法都必须在 WPF UI 线程调用（DockingManager 的布局模型有线程亲和性）。
/// </para>
/// </summary>
public sealed class AvalonDockWorkspaceHost : IWorkspaceDockHost
{
    private readonly DockingManager _manager;
    private readonly Dictionary<string, Attachment> _attachments = new(StringComparer.Ordinal);
    private readonly HashSet<string> _detached = new(StringComparer.Ordinal);

    public AvalonDockWorkspaceHost(DockingManager manager)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _manager.AllowFloatingWindows = true;
    }

    public void Attach(string viewInstanceId, object view, object viewModel)
    {
        ArgumentException.ThrowIfNullOrEmpty(viewInstanceId);
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(viewModel);

        if (_attachments.ContainsKey(viewInstanceId))
            throw new InvalidOperationException($"view instance '{viewInstanceId}' is already attached");

        // 同一个 View 对象不能同时挂在两个 id 下：WPF 会在第二次设置 Content 时
        // 抛“已属于另一逻辑父级”，这里提前给出带 id 的明确错误。
        var existingId = _attachments
            .Where(pair => ReferenceEquals(pair.Value.View, view))
            .Select(pair => pair.Key)
            .FirstOrDefault();
        if (existingId is not null)
            throw new InvalidOperationException(
                $"view instance '{viewInstanceId}' uses the same view object as '{existingId}'");

        if (view is not FrameworkElement element)
            throw new ArgumentException(
                $"view instance '{viewInstanceId}' must be a FrameworkElement for the WPF dock host",
                nameof(view));

        // 只设置 DataContext / 放内容，View 实例本身不重建。
        element.DataContext = viewModel;

        var anchorable = new LayoutAnchorable
        {
            Title = viewInstanceId,
            ContentId = viewInstanceId,
            Content = element,
            CanFloat = true,
            CanClose = true,
        };

        // 每个视图先各自落一个窗格；后续 Task 的 DockModel 绑定负责再切分/合并。
        // 记录窗格引用，Close / Reattach 只清理本宿主创建的容器（I-4）。
        var pane = new LayoutAnchorablePane();
        pane.Children.Add(anchorable);
        RootPanel.Children.Add(pane);

        _attachments.Add(viewInstanceId, new Attachment(element, viewModel, anchorable, pane));
    }

    /// <remarks>
    /// 浮动可能异步生效（ADR §5.8）。调用方必须等到目标视图真正
    /// <c>IsFloating == true</c> 后再调用 <see cref="Reattach"/>；
    /// 否则 <see cref="Reattach"/> 会抛 <see cref="InvalidOperationException"/>，而不是静默成功。
    /// </remarks>
    public void Detach(string viewInstanceId)
    {
        var attachment = Require(viewInstanceId);
        if (attachment.Anchorable.IsFloating)
        {
            _detached.Add(viewInstanceId);
            return;
        }

        // 浮动路径没有 Dock() 的单窗格陷阱；Float() 异步生效见类注释。
        attachment.Anchorable.Float();
        _detached.Add(viewInstanceId);
    }

    /// <remarks>
    /// AvalonDock 5.1.0 只提供可靠的全局回停 API（<c>DockAllFloatingWindows</c>），
    /// 因此本方法会把当前**所有**浮动窗一起停回，而不只是 <paramref name="viewInstanceId"/>
    /// 指定的那一个。接口契约只保证“目标视图回到主布局”；若实现无法做到，
    /// 必须在返回前抛异常，不能静默成功。多视图工作区若需要按视图召回，
    /// 应由上层（DockModel 绑定层）统一调度。
    /// </remarks>
    public void Reattach(string viewInstanceId)
    {
        var attachment = Require(viewInstanceId);

        // I-5：Detach 已登记但浮动尚未生效时，DockAll 会看到 0 个浮动窗并直接返回，
        // 随后 Float 才生效——视图最终仍在浮动。这里显式失败，要求调用方先等浮动。
        if (_detached.Contains(viewInstanceId) && !attachment.Anchorable.IsFloating)
            throw new InvalidOperationException(
                $"view instance '{viewInstanceId}' was detached but is not floating yet; " +
                "wait for the floating window before calling Reattach");

        // I-4：只记录本宿主浮动内容所在的窗口；不做全局扫描，避免动到别的视图的容器。
        // 注意必须记录“全部”而不是只看目标：DockAll 是全局的，会把同宿主其它浮动窗
        // 也一并停回；只清目标会漏下其它窗口的空模型（多视图回归）。
        var floatingWindows = CaptureFloatingWindows();

        // 不要用 LayoutContent.Dock()：单窗格布局下原窗格被回收时，它会把内容
        // 放回浮动窗自身且不抛异常（AvalonDock 5.1.0 已知限制，ADR §5.2）。
        // DockAllFloatingWindows 是库对单内容回停给出的替代路径。
        _manager.DockAllFloatingWindows();

        PruneFloatingWindows(floatingWindows);
        RemovePaneIfEmpty(attachment.Pane);
        SyncDetachedState();

        // 回停后必须验证目标确实不再浮动；否则接口的“放回主布局”承诺不成立。
        if (attachment.Anchorable.IsFloating)
            throw new InvalidOperationException(
                $"view instance '{viewInstanceId}' is still floating after DockAllFloatingWindows");
    }

    public object GetView(string viewInstanceId) => Require(viewInstanceId).View;

    public object GetViewModel(string viewInstanceId) => Require(viewInstanceId).ViewModel;

    public void Close(string viewInstanceId)
    {
        if (!_attachments.TryGetValue(viewInstanceId, out var attachment)) return;

        // Minor-3：布局操作可能抛异常；登记清理必须无条件执行，避免半更新。
        try
        {
            var anchorable = attachment.Anchorable;
            if (anchorable.IsFloating)
            {
                // 同 Reattach：DockAll 前记录本宿主全部浮动窗，停回后逐个清理，
                // 避免只清目标而漏掉被顺带停回的其它窗口的空模型。
                var floatingWindows = CaptureFloatingWindows();

                // 直接关闭浮动内容（或先 Hide 再关闭承载 control）都会触发
                // AvalonDock 5.1.0 的 HwndSource 消息钩子 NRE：
                // LayoutFloatingWindowControlHelper.GetLayoutControlByMousePosition。
                // 走已实测稳定的 DockAllFloatingWindows 把内容停回，再按普通停靠内容关闭；
                // 这会顺带停回其它浮动窗（与 Reattach 的全局语义一致）。
                _manager.DockAllFloatingWindows();
                PruneFloatingWindows(floatingWindows);
                SyncDetachedState();

                if (anchorable.IsFloating)
                    throw new InvalidOperationException(
                        $"view instance '{viewInstanceId}' is still floating after DockAllFloatingWindows");

                DetachContent(anchorable);
                RemovePaneIfEmpty(attachment.Pane);
            }
            else
            {
                DetachContent(anchorable);
                RemovePaneIfEmpty(attachment.Pane);
            }

            // 宿主不再持有视图；调用方仍然拥有 View / ViewModel 实例。
            anchorable.Content = null;
        }
        finally
        {
            _attachments.Remove(viewInstanceId);
            _detached.Remove(viewInstanceId);
        }
    }

    /// <summary>
    /// 懒建布局根。DockingManager 允许先构造、后设置 Layout；Attach 时再补齐，
    /// 让宿主可以在 DI 容器里先创建。
    /// </summary>
    private LayoutPanel RootPanel
    {
        get
        {
            _manager.Layout ??= new LayoutRoot();
            if (_manager.Layout.RootPanel is { } existing) return existing;

            var panel = new LayoutPanel();
            _manager.Layout.RootPanel = panel;
            return panel;
        }
    }

    /// <summary>
    /// 只清理本宿主创建的窗格（I-4）：不遍历、不删除上层生成的 group / pane，
    /// 因此 Task 6 用 DockModel 生成的分组布局不会被误伤。
    /// </summary>
    private static void RemovePaneIfEmpty(LayoutAnchorablePane pane)
    {
        if (pane.ChildrenCount == 0 && pane.Parent is { } parent)
            parent.RemoveChild(pane);
    }

    /// <summary>
    /// 从当前父容器摘除内容；只在该窗格因此变空时移除窗格。
    /// 不递归、不扫描其它容器，避免误删上层布局。
    /// </summary>
    private static void DetachContent(LayoutAnchorable anchorable)
    {
        if (anchorable.Parent is not { } parent)
        {
            anchorable.Close();
            return;
        }

        parent.RemoveChild(anchorable);
        if (parent is LayoutAnchorablePane pane)
            RemovePaneIfEmpty(pane);
    }

    /// <summary>
    /// DockAll 前记录本宿主所有浮动内容所在的窗口（去重）。DockAll 是全局的，
    /// 停回后这些窗口都可能变成空模型，必须全部清理（多视图回归修复）。
    /// </summary>
    private List<LayoutFloatingWindow> CaptureFloatingWindows()
    {
        var windows = new List<LayoutFloatingWindow>();
        foreach (var attachment in _attachments.Values)
        {
            if (!attachment.Anchorable.IsFloating) continue;
            if (FindFloatingWindow(attachment.Anchorable) is { } window
                && !windows.Contains(window))
            {
                windows.Add(window);
            }
        }

        return windows;
    }

    /// <summary>
    /// 只清理本宿主在 DockAll 前记录下来的浮动窗（I-4）：不扫描、不删除无关窗口。
    /// </summary>
    private void PruneFloatingWindows(IReadOnlyList<LayoutFloatingWindow> windows)
    {
        if (windows.Count == 0 || _manager.Layout is null) return;

        // 先让库回收已空的窗格/容器，再逐个判断记录的窗口是否还有内容。
        _manager.Layout.CollectGarbage();

        foreach (var window in windows)
        {
            if (ContainsContent(window)) continue;
            if (!_manager.Layout.FloatingWindows.Contains(window)) continue;

            ((ILayoutContainer)_manager.Layout).RemoveChild(window);
        }
    }

    /// <summary>沿 Parent 链找到承载内容的浮动窗；不在浮动状态时返回 null。</summary>
    private static LayoutFloatingWindow? FindFloatingWindow(LayoutContent content)
    {
        for (ILayoutElement? node = content; node is not null; node = node.Parent as ILayoutElement)
        {
            if (node is LayoutFloatingWindow window) return window;
        }

        return null;
    }

    private static bool ContainsContent(ILayoutContainer container)
    {
        foreach (var child in container.Children)
        {
            if (child is LayoutContent) return true;
            if (child is ILayoutContainer nested && ContainsContent(nested)) return true;
        }

        return false;
    }

    /// <summary>DockAll 是全局的：所有已回停的 id 都从“浮动中”登记里移除。</summary>
    private void SyncDetachedState()
    {
        foreach (var id in _attachments
                     .Where(pair => !pair.Value.Anchorable.IsFloating)
                     .Select(pair => pair.Key)
                     .ToList())
        {
            _detached.Remove(id);
        }
    }

    private Attachment Require(string viewInstanceId)
        => _attachments.TryGetValue(viewInstanceId, out var attachment)
            ? attachment
            : throw new InvalidOperationException($"view instance '{viewInstanceId}' is not attached");

    private sealed record Attachment(
        object View,
        object ViewModel,
        LayoutAnchorable Anchorable,
        LayoutAnchorablePane Pane);
}
