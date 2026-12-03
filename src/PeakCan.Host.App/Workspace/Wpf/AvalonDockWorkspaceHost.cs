using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using AvalonDock;
using AvalonDock.Controls;
using AvalonDock.Layout;
using PeakCan.Host.App.Workspace.Docking;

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
/// 时序：<see cref="Detach"/> 用 <c>DockingManager.CreateFloatingWindow</c> 建立浮动模型，
/// 返回时 <c>IsFloating</c> 已为真；宿主窗口尚未 Loaded 时，浮动窗的 <c>Show()</c>
/// 推迟到 <c>Loaded</c>（ADR §5.8）。<see cref="Reattach"/> 会检测“已请求 Detach
/// 但尚未浮动”并抛异常，不会静默成功。
/// </para>
/// <para>
/// 线程：所有方法都必须在 WPF UI 线程调用（DockingManager 的布局模型有线程亲和性）。
/// </para>
/// </summary>
public sealed class AvalonDockWorkspaceHost : IWorkspaceDockHost
{
    /// <summary>
    /// §5.2 失败占位内容的标记。空骨架与失败占位都算“可复用骨架”：视图工厂失败后
    /// 锚点里不再是 null，若 Attach 只认 null 就会为同一 id 新建第二个锚点，
    /// 失败重试会把视图挂到错误的标签上。
    /// </summary>
    public const string ViewFailurePlaceholderTag = "view-failure-placeholder";

    private readonly DockingManager _manager;
    private readonly Dictionary<string, Attachment> _attachments = new(StringComparer.Ordinal);
    private readonly HashSet<string> _detached = new(StringComparer.Ordinal);
    private bool _suppressFloatingClose;

    /// <summary>测试接缝：在 DetachContent 之前抛错，模拟内容脱离失败。</summary>
    internal Action<string>? DetachContentFailureForTest { get; set; }

    /// <summary>测试接缝：在清理空窗格之前抛错，模拟布局清理失败。</summary>
    internal Action<string>? PaneCleanupFailureForTest { get; set; }

    /// <summary>测试接缝：在浮动（Detach）时抛错，模拟首次物化失败。</summary>
    internal Action<string>? FloatFailureForTest { get; set; }

    /// <summary>测试接缝：在真实 Activate 前抛错一次，用于验证恢复候选循环。</summary>
    internal Action<string>? ActivateFailureForTest { get; set; }

    public AvalonDockWorkspaceHost(DockingManager manager)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _manager.AllowFloatingWindows = true;

        // 用户点标签时底层库直接改 ActiveContent，不经过控制器 Activate；
        // 必须由宿主自己把这次变化翻译成实例 ID 上报（3a-1）。
        _manager.ActiveContentChanged += OnActiveContentChanged;

        // 浮动窗标题栏 X 在 CanClose/CanHide=false 时会被库静默取消。
        // 宿主统一接住 Closing，翻译成 CloseRequested，让控制器按关闭策略处理。
        _manager.LayoutFloatingWindowControlCreated += OnFloatingWindowControlCreated;
    }

    /// <summary>
    /// 当前活动视图的实例 ID；无活动内容时为 null。
    /// <para>
    /// 用户点标签页改变激活时，<b>不经过</b> <see cref="WorkspaceViewController.Activate"/>——
    /// 底层库直接改自己的 <c>ActiveContent</c>。所以这里必须由宿主自己上报。
    /// </para>
    /// </summary>
    public string? ActiveViewInstanceId => ResolveInstanceId(_manager.ActiveContent);

    /// <summary>活动视图变化。参数是新的实例 ID；无活动内容时为 null。</summary>
    public event Action<string?>? ActiveViewChanged;

    /// <inheritdoc />
    public event Action<string>? CloseRequested;

    /// <summary>供布局快照捕获使用（§5.3）。</summary>
    public DockingManager Manager => _manager;

    /// <summary>测试探针：布局树里是否存在该 id 的空 anchorable。</summary>
    public bool HasAnchorFor(string viewInstanceId)
        => _manager.Layout?.Descendents()
               .OfType<LayoutAnchorable>()
               .Any(a => a.ContentId == viewInstanceId) == true;

    /// <summary>
    /// 用 <see cref="DockModel"/> 重建停靠骨架。只建空 anchorable
    /// （<c>ContentId = viewInstanceId</c>、<c>Content = null</c>），不设置内容。
    /// </summary>
    /// <remarks>
    /// 填充骨架锚点由 <see cref="Attach"/> 完成：它先按 <c>ContentId</c> 找
    /// <c>Content is null</c> 的空锚点并就地填充；只有布局里没有对应骨架时才新建 anchorable。
    /// <para>
    /// 本方法也不写 <see cref="_attachments"/>：骨架里的空 anchorable 不算“已挂载”，
    /// <see cref="IsAttached"/> 在首次 <see cref="Attach"/> 之前必须返回 false。
    /// </para>
    /// </remarks>
    public void ApplyModel(DockModel model)
    {
        ArgumentNullException.ThrowIfNull(model);

        // 已有附件时重建会丢弃 Anchorable.Content（以及里面挂着的 View），
        // 属于调用方必须先 Close 的编程错误，不能静默覆盖。
        if (_attachments.Count > 0)
            throw new InvalidOperationException(
                "ApplyModel 只能在挂载任何视图之前调用；已有附件时重建布局会丢内容");

        var root = new LayoutPanel { Orientation = Orientation.Horizontal };
        if (model.Root is not null)
            root.Children.Add(BuildNode(model.Root));

        _manager.Layout = new LayoutRoot { RootPanel = root };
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

        // 优先填充 ApplyModel 建好的空骨架锚点；找不到骨架才新建（纯 Attach 场景，
        // 例如宿主没有先调 ApplyModel 的既有调用方与测试）。
        // 若这里一律新建，骨架里的空标签会永远空白，每激活一个视图再多切一列，
        // Close 也删不掉那些幽灵标签（Task 8 评审 HIGH）。
        var skeleton = _manager.Layout?
            .Descendents()
            .OfType<LayoutAnchorable>()
            .FirstOrDefault(a => a.ContentId == viewInstanceId && IsReusableSkeletonContent(a.Content));

        if (skeleton is not null)
        {
            // 骨架锚点按 ApplyModel 的约定一定在 LayoutAnchorablePane 里；不是则布局已损坏，
            // 显式失败而不是把附件记到错误的容器上（Close / Reattach 依赖 Pane 引用）。
            var skeletonPane = skeleton.Parent as LayoutAnchorablePane
                ?? throw new InvalidOperationException(
                    $"skeleton anchorable '{viewInstanceId}' is not hosted by an anchorable pane");

            skeleton.Content = element;
            skeleton.CanFloat = true;
            ApplyLibraryGuards(skeleton);

            _attachments.Add(viewInstanceId, new Attachment(element, viewModel, skeleton, skeletonPane));
            return;
        }

        var anchorable = new LayoutAnchorable
        {
            Title = viewInstanceId,
            ContentId = viewInstanceId,
            Content = element,
            CanFloat = true,
        };
        ApplyLibraryGuards(anchorable);

        // 每个视图先各自落一个窗格；后续 Task 的 DockModel 绑定负责再切分/合并。
        // 记录窗格引用，Close / Reattach 只清理本宿主创建的容器（I-4）。
        var pane = new LayoutAnchorablePane();
        pane.Children.Add(anchorable);
        RootPanel.Children.Add(pane);

        _attachments.Add(viewInstanceId, new Attachment(element, viewModel, anchorable, pane));
    }

    /// <summary>
    /// 骨架锚点是否可被 <see cref="Attach"/> 就地填充：空锚点，或上次工厂失败后
    /// 写入的错误占位（§5.2 重试路径）。其它内容一律视为已占用，不覆盖。
    /// </summary>
    private static bool IsReusableSkeletonContent(object? content)
        => content is null
           || (content is FrameworkElement { Tag: string tag }
               && string.Equals(tag, ViewFailurePlaceholderTag, StringComparison.Ordinal));

    /// <summary>
    /// 停靠库自带关闭/隐藏入口的单点守卫（评审 HIGH-3 + LOW-1）。
    /// <para>
    /// 必须在**创建** anchorable 时就装上，而不是等首次 <see cref="Attach"/>：空骨架标签
    /// 也可能被用户点开，工厂失败后它成为当前显示内容，标题栏 X 仍会执行库的关闭路径，
    /// 把骨架从布局里摘掉（之后 Attach 只能回退到根部新建，布局位置漂移）。
    /// </para>
    /// <para>
    /// <c>CanClose=false</c> 会把标题栏 X 改成 <c>HideCommand</c>，因此 <c>CanHide=false</c>
    /// 必须同时设置；控制器自己的 <c>SetVisible(false)</c> 走 <c>HideAnchorable</c>，
    /// 不检查 <c>CanHide</c>，仍然可用。库的 <c>CloseAnchorable</c> 只检查 <c>Closing</c>，
    /// 所以还要挂取消守卫。移除再订阅，保证重复调用不会叠加处理器。
    /// </para>
    /// </summary>
    private static void ApplyLibraryGuards(LayoutAnchorable anchorable)
    {
        anchorable.CanClose = false;
        anchorable.CanHide = false;
        anchorable.Closing -= CancelLibraryClose;
        anchorable.Closing += CancelLibraryClose;
    }

    /// <summary>
    /// 取消停靠库自带的关闭请求（评审 HIGH-3）。<c>ExecuteCloseCommand</c> →
    /// <c>CloseAnchorable</c> 只检查 <c>Closing</c> 事件，不检查 <c>CanClose</c>；
    /// 若放行，锚点会被直接摘掉，而控制器状态仍是 Visible，后续激活作用于已脱离的视图。
    /// 真正的关闭由控制器的 <see cref="Close"/> 编排（用户确认 / 领域停止在那一层）。
    /// </summary>
    private static void CancelLibraryClose(object? sender, CancelEventArgs e) => e.Cancel = true;

    /// <remarks>
    /// 返回时浮动模型已建立（<c>IsFloating == true</c>）；宿主窗口尚未 Loaded 时，
    /// 浮动窗显示会推迟到 Loaded（ADR §5.8）。<see cref="Reattach"/> 仍会检测
    /// “已请求 Detach 但未浮动”并抛 <see cref="InvalidOperationException"/>。
    /// </remarks>
    public void Detach(string viewInstanceId)
    {
        FloatFailureForTest?.Invoke(viewInstanceId);

        var attachment = Require(viewInstanceId);
        if (attachment.Anchorable.IsFloating)
        {
            _detached.Add(viewInstanceId);
            return;
        }

        // 不用 LayoutContent.Float()：那是**用户拖拽**入口，会 AttachDrag 并经
        // Dispatcher 排队 Show；无鼠标的自动化环境里浮动窗可能先被关闭，随后
        // Show 抛「窗口已关闭」。程序化分离直接建浮动窗口，再由宿主决定何时显示。
        var floating = _manager.CreateFloatingWindow(attachment.Anchorable, isContentImmutable: false)
            ?? throw new InvalidOperationException(
                $"view instance '{viewInstanceId}' cannot be floated " +
                "(AllowFloatingWindows=false 或 CanFloat=false)");
        ShowWhenHostWindowIsLoaded(floating);
        _detached.Add(viewInstanceId);
    }

    /// <summary>
    /// 宿主窗口已加载就立即显示浮动窗；尚未加载则等 Loaded 后再显示
    /// （ADR §5.8 的延迟语义，替代库内部 <c>ShowWhenHostWindowIsShown</c>）。
    /// </summary>
    private void ShowWhenHostWindowIsLoaded(LayoutFloatingWindowControl floating)
    {
        // CreateFloatingWindow 不一定触发 LayoutFloatingWindowControlCreated；
        // 两条路径都挂，先退订避免重复触发。
        floating.Closing -= OnFloatingWindowClosing;
        floating.Closing += OnFloatingWindowClosing;

        var host = Window.GetWindow(_manager);
        if (host is null || host.IsLoaded)
        {
            floating.Show();
            return;
        }

        // 浮窗可能在宿主 Loaded 之前就被 Reattach/Close 关闭（DockAll 会 Close 它）。
        // 此时必须退订 Loaded，否则宿主首次显示时会对已关闭窗口 Show() → UI 线程崩溃。
        var closed = false;
        void OnFloatingClosed(object? sender, EventArgs e)
        {
            closed = true;
            floating.Closed -= OnFloatingClosed;
            host.Loaded -= OnHostLoaded;
        }
        void OnHostLoaded(object? sender, RoutedEventArgs e)
        {
            host.Loaded -= OnHostLoaded;
            floating.Closed -= OnFloatingClosed;
            if (!closed)
                floating.Show();
        }

        floating.Closed += OnFloatingClosed;
        host.Loaded += OnHostLoaded;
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
        // 防御性兜底：AvalonDock 5.1.0 的直接 DockAllFloatingWindows() 会自行清理空浮动窗
        // 模型（内部 CloseEmptiedFloatingWindows），这里的 capture/prune 用于防御未来库版本
        // 或非 DockAll 路径的变化；记录“全部”只是让兜底范围与实际受影响的窗口一致。
        var floatingWindows = CaptureFloatingWindows();

        // 不要用 LayoutContent.Dock()：单窗格布局下原窗格被回收时，它会把内容
        // 放回浮动窗自身且不抛异常（AvalonDock 5.1.0 已知限制，ADR §5.2）。
        // DockAllFloatingWindows 是库对单内容回停给出的替代路径。
        _suppressFloatingClose = true;
        try
        {
            _manager.DockAllFloatingWindows();
        }
        finally
        {
            _suppressFloatingClose = false;
        }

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

    /// <remarks>
    /// 停靠内容只需把 <c>IsActive</c> 置真，所在 Tab 组会切到该视图；浮动内容
    /// 还必须前置承载窗口——仅置 <c>IsActive</c> 不会把后台浮动窗带到前台。
    /// </remarks>
    public void Activate(string viewInstanceId)
    {
        ActivateFailureForTest?.Invoke(viewInstanceId);
        var attachment = Require(viewInstanceId);

        if (attachment.Anchorable.IsFloating)
        {
            // 注意：LayoutContent.Root 是 ILayoutRoot，LayoutFloatingWindow 并不实现
            // 它，因此不能用 Root 判定浮动；沿用 Reattach 已有的 Parent 链查找。
            var windowModel = FindFloatingWindow(attachment.Anchorable)
                ?? throw new InvalidOperationException(
                    $"view instance '{viewInstanceId}' is floating but its layout model was not found");

            // 首次物化时 Detach 只建立浮动模型；宿主窗口尚未 Loaded 时，
            // 承载控件可能还没创建。此时设置 IsActive 即可，显示时自然是活动内容；
            // 不能因为「窗口控件暂时不存在」抛异常，否则首次从菜单打开必然失败。
            attachment.Anchorable.IsActive = true;
            var window = _manager.FloatingWindows.FirstOrDefault(
                w => ReferenceEquals(w.Model, windowModel));
            window?.Activate();
            return;
        }

        attachment.Anchorable.IsActive = true;
    }

    /// <remarks>
    /// 只回答“锚点是否已登记在承载树里”，不区分折叠/浮动状态——实例生命周期由
    /// 上层控制器维护（§5.1）。
    /// </remarks>
    public bool IsAttached(string viewInstanceId) => _attachments.ContainsKey(viewInstanceId);

    /// <inheritdoc />
    public bool IsViewPlaced(string viewInstanceId) => HasAnchorFor(viewInstanceId);

    /// <remarks>
    /// AvalonDock 的折叠是 <c>Hide()</c> / <c>Show()</c>：内容在
    /// <c>LayoutRoot.Hidden</c> 与布局之间往返，View/ViewModel 实例保持不变（§5.4）。
    /// </remarks>
    public void SetVisible(string viewInstanceId, bool visible)
    {
        var attachment = Require(viewInstanceId);
        if (visible)
        {
            attachment.Anchorable.Show();
        }
        else
        {
            attachment.Anchorable.Hide();
        }
    }

    /// <summary>
    /// 两态关闭：只有内容、附件登记、布局锚点全部清理完成才返回
    /// <see cref="WorkspaceDockCloseResult.Closed"/>。
    /// </summary>
    /// <remarks>
    /// 失败时先把内容/锚点尽力恢复到可继续运行的状态，再返回
    /// <see cref="WorkspaceDockCloseResult.ContentRetained"/>；恢复本身失败时异常照常抛出，
    /// 调用方一律按 ContentRetained 处理。附件登记只在完全关闭后移除，不得放在 finally 里。
    /// </remarks>
    public WorkspaceDockCloseResult Close(string viewInstanceId)
    {
        if (!_attachments.TryGetValue(viewInstanceId, out var attachment))
        {
            // 未知实例：只有同时确认没有布局锚点才算已关闭；
            // 空骨架锚点也是内容宿主，不能报 Closed。
            return HasAnchorFor(viewInstanceId)
                ? WorkspaceDockCloseResult.ContentRetained
                : WorkspaceDockCloseResult.Closed;
        }

        try
        {
            CloseCore(attachment);
            // 完全关闭后才移除附件登记——不得放在 finally 里。
            _attachments.Remove(viewInstanceId);
            _detached.Remove(viewInstanceId);
            return WorkspaceDockCloseResult.Closed;
        }
        catch (Exception)
        {
            // 失败时尽量把内容/锚点恢复到可继续运行的状态；
            // 恢复不了就保持现状并返回 ContentRetained，由控制器保留实例。
            RestoreContent(attachment);
            return WorkspaceDockCloseResult.ContentRetained;
        }
    }

    /// <summary>
    /// 关闭的实际布局操作。任何一步失败都向上抛，由 <see cref="Close"/> 统一恢复并返回
    /// ContentRetained；本方法不得自行吞异常。
    /// </summary>
    private void CloseCore(Attachment attachment)
    {
        var anchorable = attachment.Anchorable;
        if (anchorable.IsFloating)
        {
            // 同 Reattach：捕获本宿主全部浮动窗后逐个做防御性清理；直接调用
            // DockAllFloatingWindows() 本身已会移除空浮动窗模型。
            var floatingWindows = CaptureFloatingWindows();

            // 直接关闭浮动内容（或先 Hide 再关闭承载 control）都会触发
            // AvalonDock 5.1.0 的 HwndSource 消息钩子 NRE：
            // LayoutFloatingWindowControlHelper.GetLayoutControlByMousePosition。
            // 走已实测稳定的 DockAllFloatingWindows 把内容停回，再按普通停靠内容关闭；
            // 这会顺带停回其它浮动窗（与 Reattach 的全局语义一致）。
            _suppressFloatingClose = true;
            try
            {
                _manager.DockAllFloatingWindows();
            }
            finally
            {
                _suppressFloatingClose = false;
            }
            PruneFloatingWindows(floatingWindows);
            SyncDetachedState();

            if (anchorable.IsFloating)
                throw new InvalidOperationException(
                    $"view instance '{anchorable.ContentId}' is still floating after DockAllFloatingWindows");
        }

        var id = anchorable.ContentId ?? "";
        DetachContentFailureForTest?.Invoke(id);
        DetachContent(anchorable);
        PaneCleanupFailureForTest?.Invoke(id);
        RemovePaneIfEmpty(attachment.Pane);

        // 宿主不再持有视图；调用方仍然拥有 View / ViewModel 实例。
        anchorable.Content = null;
    }

    /// <summary>
    /// 尽力把附件恢复到可继续运行的状态：内容、锚点、窗格三层缺哪层补哪层。
    /// 无法恢复时允许抛出——调用方一律按 ContentRetained 处理。
    /// </summary>
    private void RestoreContent(Attachment attachment)
    {
        if (attachment.Anchorable.Content is null)
            attachment.Anchorable.Content = attachment.View;
        if (attachment.Anchorable.Parent is null)
            attachment.Pane.Children.Add(attachment.Anchorable);
        if (attachment.Pane.Parent is null)
            RootPanel.Children.Add(attachment.Pane);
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
    /// DockAll 前记录本宿主所有浮动内容所在的窗口（去重），供停回后的防御性清理使用。
    /// <para>
    /// AvalonDock 5.1.0 的 <c>DockAllFloatingWindows()</c> 内部会调用
    /// <c>CloseEmptiedFloatingWindows</c> 并回收空浮动窗模型；直接调用时这些窗口
    /// 通常已不在 <c>Layout.FloatingWindows</c>。此处的 capture/prune 只用于防御
    /// 未来库版本或非 DockAll 路径的变化，不表示当前存在“只清目标会残留”的缺陷。
    /// </para>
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

    // ---------- DockModel → AvalonDock 骨架 ----------

    /// <summary>
    /// 把纯内存停靠节点翻译成 AvalonDock 布局元素。只建容器与空内容锚点，
    /// 无法识别的节点类型直接抛错（不静默跳过，否则布局会悄悄缩水）。
    /// </summary>
    private static ILayoutPanelElement BuildNode(DockNode node) => node switch
    {
        DockLeaf leaf => BuildPane([leaf.ViewInstanceId]),
        DockTabs tabs => BuildTabs(tabs),
        DockSplit split => BuildSplit(split),
        _ => throw new InvalidOperationException(
            $"dock node kind '{node.GetType().Name}' cannot be built into the dock skeleton"),
    };

    /// <summary>标签组 = 同一窗格里的多个空 anchorable，选中 <see cref="DockTabs.ActiveIndex"/>。</summary>
    private static LayoutAnchorablePane BuildTabs(DockTabs tabs)
    {
        if (tabs.ViewInstanceIds.Count == 0)
            throw new InvalidOperationException("dock tabs group contains no view instances");

        if (tabs.ActiveIndex < 0 || tabs.ActiveIndex >= tabs.ViewInstanceIds.Count)
            throw new InvalidOperationException(
                $"dock tabs active index {tabs.ActiveIndex} is out of range for " +
                $"{tabs.ViewInstanceIds.Count} view instances");

        var pane = BuildPane(tabs.ViewInstanceIds);
        pane.SelectedContentIndex = tabs.ActiveIndex;
        return pane;
    }

    /// <summary>单个叶子 = 单 anchorable 的窗格；每个视图先各自落一个窗格。</summary>
    private static LayoutAnchorablePane BuildPane(IReadOnlyList<string> viewInstanceIds)
    {
        var pane = new LayoutAnchorablePane();
        foreach (var id in viewInstanceIds)
            pane.Children.Add(MakeAnchorable(id));

        return pane;
    }

    /// <summary>
    /// 空 anchorable：只登记实例身份（ContentId）与标题，不设 Content。
    /// </summary>
    private static LayoutAnchorable MakeAnchorable(string viewInstanceId)
    {
        // 空 ContentId 会生成无法寻址的幽灵 tab；模型非法时在构建期就失败。
        ArgumentException.ThrowIfNullOrEmpty(viewInstanceId);

        var anchorable = new LayoutAnchorable
        {
            Title = viewInstanceId,
            ContentId = viewInstanceId,
            Content = null,
        };

        // 守卫从创建时就有（LOW-1）：空骨架标签被点开且工厂失败时，X 也不能摘掉它。
        ApplyLibraryGuards(anchorable);
        return anchorable;
    }

    /// <summary>
    /// 按 <see cref="DockOrientation"/> 建分屏面板。比例用星号权重表达：
    /// AvalonDock 没有独立的 Ratio 属性，分隔比例由两个子元素的 DockWidth/DockHeight
    /// 星号权重决定，因此 First 取 <c>ratio</c>、Second 取 <c>1 - ratio</c>。
    /// </summary>
    private static LayoutPanel BuildSplit(DockSplit split)
    {
        if (split.Ratio is <= 0 or >= 1)
            throw new InvalidOperationException(
                $"dock split ratio {split.Ratio} must be between 0 and 1 (exclusive)");

        var orientation = split.Orientation == DockOrientation.Horizontal
            ? Orientation.Horizontal
            : Orientation.Vertical;

        var panel = new LayoutPanel { Orientation = orientation };
        var first = BuildNode(split.First);
        var second = BuildNode(split.Second);

        SetProportion(first, orientation, split.Ratio);
        SetProportion(second, orientation, 1 - split.Ratio);

        panel.Children.Add(first);
        panel.Children.Add(second);
        return panel;
    }

    /// <summary>水平分屏写 DockWidth，垂直分屏写 DockHeight；两者都是星号权重。</summary>
    /// <remarks>
    /// 约定：<paramref name="star"/> 是**传入元素自己**的占比；<see cref="BuildSplit"/>
    /// 让 First 取 <c>split.Ratio</c>、Second 取 <c>1 - split.Ratio</c>
    /// （即 <see cref="DockSplit.Ratio"/> 是 First/主区占比）。
    /// <c>AppShell.SetPanelProportion</c> 直接改真实树时必须保持同一约定——
    /// 两处是复制的换算逻辑，任何一侧改方向都要同步另一侧。
    /// <para>
    /// AvalonDock 5.1.0 的 <c>ILayoutPositionableElement</c> 是 internal，不能直接使用；
    /// 本宿主只会产出窗格与面板两种元素，它们都继承公开的 <c>LayoutPositionableGroup&lt;T&gt;</c>。
    /// </para>
    /// </remarks>
    private static void SetProportion(ILayoutPanelElement element, Orientation orientation, double star)
    {
        var length = new GridLength(star, GridUnitType.Star);

        switch (element)
        {
            case LayoutPanel panel:
                if (orientation == Orientation.Horizontal)
                    panel.DockWidth = length;
                else
                    panel.DockHeight = length;
                return;

            case LayoutAnchorablePane pane:
                if (orientation == Orientation.Horizontal)
                    pane.DockWidth = length;
                else
                    pane.DockHeight = length;
                return;

            default:
                throw new InvalidOperationException(
                    $"layout element '{element.GetType().Name}' is not positionable; cannot apply split ratio");
        }
    }

    private Attachment Require(string viewInstanceId)
        => _attachments.TryGetValue(viewInstanceId, out var attachment)
            ? attachment
            : throw new InvalidOperationException($"view instance '{viewInstanceId}' is not attached");

    /// <summary>
    /// 把 <c>DockingManager.ActiveContent</c>（一个 FrameworkElement）映射回它的实例 ID。
    /// <para>
    /// 映射靠 <c>_attachments</c> 里的 View 引用；骨架锚点（Content=null）与失败占位
    /// 不在映射表里，因此它们被激活时报 null——上层据此显示「—」，不默认成「实时」。
    /// </para>
    /// </summary>
    private string? ResolveInstanceId(object? content)
    {
        if (content is null) return null;

        foreach (var (id, attachment) in _attachments)
        {
            if (ReferenceEquals(attachment.View, content)) return id;
        }

        return null;
    }

    private void OnActiveContentChanged(object? sender, EventArgs e)
        => ActiveViewChanged?.Invoke(ResolveInstanceId(_manager.ActiveContent));

    private void OnFloatingWindowControlCreated(
        object? sender, LayoutFloatingWindowControlCreatedEventArgs e)
    {
        e.LayoutFloatingWindowControl.Closing -= OnFloatingWindowClosing;
        e.LayoutFloatingWindowControl.Closing += OnFloatingWindowClosing;
    }

    /// <summary>
    /// 用户点浮动窗 X：取消库自己的关闭（CanClose/CanHide=false 时它本来也会取消），
    /// 上报实例 ID，让控制器按 ViewClosePolicy 决定 Hide/Remove/DomainStop。
    /// </summary>
    private void OnFloatingWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_suppressFloatingClose) return;
        if (sender is not LayoutFloatingWindowControl control) return;

        // 同一浮动窗可能被用户拼成多标签：优先关闭当前活动内容；
        // 没有活动标记时退回第一个带 ContentId 的锚点。
        var anchorables = control.Model?.Descendents()
            .OfType<LayoutAnchorable>()
            .Where(a => a.ContentId is not null)
            .ToArray() ?? Array.Empty<LayoutAnchorable>();
        var anchorable = anchorables.FirstOrDefault(a => a.IsActive) ?? anchorables.FirstOrDefault();
        if (anchorable?.ContentId is not { } viewInstanceId) return;

        e.Cancel = true;
        CloseRequested?.Invoke(viewInstanceId);
    }

    private sealed record Attachment(
        object View,
        object ViewModel,
        LayoutAnchorable Anchorable,
        LayoutAnchorablePane Pane);
}
