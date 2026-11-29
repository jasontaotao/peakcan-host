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
/// “已经浮动”，应等待 <c>IsFloating</c> / 浮动窗可见。本适配器不做同步假设。
/// </para>
/// <para>
/// 线程：所有方法都必须在 WPF UI 线程调用（DockingManager 的布局模型有线程亲和性）。
/// </para>
/// </summary>
public sealed class AvalonDockWorkspaceHost : IWorkspaceDockHost
{
    private readonly DockingManager _manager;
    private readonly Dictionary<string, Attachment> _attachments = new(StringComparer.Ordinal);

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
        var pane = new LayoutAnchorablePane();
        pane.Children.Add(anchorable);
        RootPanel.Children.Add(pane);

        _attachments.Add(viewInstanceId, new Attachment(element, viewModel, anchorable));
    }

    public void Detach(string viewInstanceId)
    {
        var attachment = Require(viewInstanceId);
        if (attachment.Anchorable.IsFloating) return;

        // 浮动路径没有 Dock() 的单窗格陷阱；Float() 异步生效见类注释。
        attachment.Anchorable.Float();
    }

    /// <remarks>
    /// AvalonDock 5.1.0 只提供可靠的全局回停 API（<c>DockAllFloatingWindows</c>），
    /// 因此本方法会把当前**所有**浮动窗一起停回，而不只是 <paramref name="viewInstanceId"/>
    /// 指定的那一个。单视图切片没有影响；多视图工作区若需要按视图召回，应由上层
    /// （DockModel 绑定层）统一调度，而不是逐个调用本方法。
    /// </remarks>
    public void Reattach(string viewInstanceId)
    {
        _ = Require(viewInstanceId);

        // 不要用 LayoutContent.Dock()：单窗格布局下原窗格被回收时，它会把内容
        // 放回浮动窗自身且不抛异常（AvalonDock 5.1.0 已知限制，ADR §5.2）。
        // DockAllFloatingWindows 是库对单内容回停给出的替代路径。
        _manager.DockAllFloatingWindows();

        // Float → DockAll 往返后会残留没有内容的 LayoutAnchorableFloatingWindow
        // 模型（ADR §5.6）。布局保存前必须清掉，否则会写入幽灵窗口。
        PruneEmptyFloatingWindows();

        // 内容回停后原窗格可能已经空了；不清掉会在主布局留下空白分栏。
        PruneEmptyPanes();
    }

    public object GetView(string viewInstanceId) => Require(viewInstanceId).View;

    public object GetViewModel(string viewInstanceId) => Require(viewInstanceId).ViewModel;

    public void Close(string viewInstanceId)
    {
        if (!_attachments.TryGetValue(viewInstanceId, out var attachment)) return;
        _attachments.Remove(viewInstanceId);

        var anchorable = attachment.Anchorable;
        if (anchorable.IsFloating)
        {
            // 浮动内容由浮动窗承接；Close 会走库的关闭流程并回收窗口。
            anchorable.Close();
        }
        else if (anchorable.Parent is { } parent)
        {
            parent.RemoveChild(anchorable);
        }

        // 宿主不再持有视图；调用方仍然拥有 View / ViewModel 实例。
        anchorable.Content = null;

        PruneEmptyFloatingWindows();
        PruneEmptyPanes();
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
    /// 清理 Float→DockAll 往返后残留的“无内容浮动窗”模型（ADR §5.6）。
    /// <para>
    /// <c>LayoutRoot.FloatingWindows</c> 是只读视图，删除必须走
    /// <see cref="ILayoutContainer.RemoveChild"/>；先收集再删除，避免边遍历边改集合。
    /// 只移除树中确实不再包含任何 <see cref="LayoutContent"/> 的窗口，
    /// 仍承载内容的浮动窗不受影响。
    /// </para>
    /// </summary>
    private void PruneEmptyFloatingWindows()
    {
        if (_manager.Layout is null) return;

        // 先让库回收已空的窗格/容器，再判断浮动窗是否还有内容。
        _manager.Layout.CollectGarbage();

        var emptyWindows = _manager.Layout.FloatingWindows
            .Where(window => !ContainsContent(window))
            .Cast<ILayoutElement>()
            .ToList();

        foreach (var window in emptyWindows)
            ((ILayoutContainer)_manager.Layout).RemoveChild(window);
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

    /// <summary>
    /// 移除主布局里已无内容的空窗格，避免 Float→DockAll 后留下空白分栏。
    /// 先递归子面板、再删本层空窗格，避免边遍历边改父集合。
    /// </summary>
    private void PruneEmptyPanes()
    {
        if (_manager.Layout?.RootPanel is { } rootPanel)
            PruneEmptyPanes(rootPanel);
    }

    private static void PruneEmptyPanes(ILayoutContainer container)
    {
        var children = container.Children.ToList();
        foreach (var child in children)
        {
            if (child is LayoutPanel panel)
                PruneEmptyPanes(panel);
        }

        var emptyPanes = children
            .OfType<LayoutAnchorablePane>()
            .Where(pane => pane.ChildrenCount == 0)
            .Cast<ILayoutElement>()
            .ToList();

        foreach (var pane in emptyPanes)
            container.RemoveChild(pane);
    }

    private Attachment Require(string viewInstanceId)
        => _attachments.TryGetValue(viewInstanceId, out var attachment)
            ? attachment
            : throw new InvalidOperationException($"view instance '{viewInstanceId}' is not attached");

    private sealed record Attachment(object View, object ViewModel, LayoutAnchorable Anchorable);
}
