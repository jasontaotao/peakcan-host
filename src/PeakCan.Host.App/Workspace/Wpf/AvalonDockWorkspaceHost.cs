using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using AvalonDock;
using AvalonDock.Controls;
using AvalonDock.Layout;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;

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
    private readonly IWorkspaceScreenGeometry? _screenGeometry;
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

    /// <summary>
    /// 批量 teardown 期间设为 true：单视图关闭路径不得把未受影响的浮动窗口重新浮起来，
    /// 否则每个视图关闭都会重建窗口（O(n) 次 Show/Close，teardown 抖动且产生窗口闪屏）。
    /// </summary>
    public bool SuppressFloatingRefloat { get; set; }

    /// <summary>测试探针：创建浮动窗口控件的次数（Detach 与 refloat 两条路径）。</summary>
    internal int FloatingWindowCreateCount { get; private set; }

    /// <summary>
    /// 程序化创建浮动窗后的通知（Detach / 骨架恢复 / refloat）。
    /// <para>
    /// 库的 <c>LayoutFloatingWindowControlCreated</c> 在 <c>CreateFloatingWindow</c>
    /// 程序化路径上不保证触发；壳的“浮动几何变化 → dirty”订阅不能依赖它，
    /// 否则用户只改浮动窗位置时工作区不会变脏（保存丢失）。
    /// </para>
    /// </summary>
    public event Action<LayoutFloatingWindowControl>? FloatingWindowControlAttached;

    /// <summary>测试探针：因单视图关闭而重新浮动的窗口组次数。</summary>
    internal int RefloatCount { get; private set; }

    /// <summary>测试探针：当前仍登记的内容附件 id（teardown 诊断）。</summary>
    internal IReadOnlyList<string> AttachmentIdsForTest => _attachments.Keys.ToList();

    /// <param name="screenGeometry">
    /// 显示器 WorkArea 来源。生产组合根注入 <see cref="WpfWorkspaceScreenGeometry"/>；
    /// null = 不夹取（仅既有测试/设计器构造路径，生产组合根必须注入）。
    /// </param>
    public AvalonDockWorkspaceHost(
        DockingManager manager, IWorkspaceScreenGeometry? screenGeometry = null)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        _screenGeometry = screenGeometry;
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

        // Task 4：统一走 WorkspaceDockTree 投影；legacy 逐视图浮动列表不在 WPF 骨架
        // 输入范围内（ApplyModel 历来只建停靠树，浮动由 Detach/ApplyLayout 接管）。
        ApplyLayout(WorkspaceDockTreeFactory.FromDockModel(model));
    }

    /// <summary>捕获当前真实布局（停靠树 + 浮动窗口组）为工作区投影。</summary>
    public WorkspaceDockTree CaptureLayout()
        => AvalonDockLayoutSnapshot.CaptureWorkspaceLayout(_manager, ActiveViewInstanceId);

    /// <summary>
    /// 在无附件时重建停靠树与浮动窗口空骨架（§5.3）。
    /// <para>
    /// 浮动窗口先作为普通节点加入根面板，再经 <c>CreateFloatingWindow</c> 移入真实
    /// 浮动窗并写入 DIP 几何；同一窗口组的其余锚点随后移入同一窗格，恢复 tab 顺序
    /// 与活动项。单个浮动窗口失败只进入返回结果，根骨架保持可用。
    /// </para>
    /// </summary>
    public WorkspaceLayoutApplyResult ApplyLayout(WorkspaceDockTree layout)
    {
        ArgumentNullException.ThrowIfNull(layout);

        // 已有附件时重建会丢弃 Anchorable.Content（以及里面挂着的 View），
        // 属于调用方必须先 Close 的编程错误，不能静默覆盖。
        if (_attachments.Count > 0)
            throw new InvalidOperationException(
                "ApplyLayout 只能在挂载任何视图之前调用；已有附件时重建布局会丢内容");

        var rootPanel = new LayoutPanel { Orientation = Orientation.Horizontal };
        if (layout.Root is not null)
            rootPanel.Children.Add(BuildNode(DockNodeJson.Parse(layout.Root)));

        var pending = new List<PendingFloatingWindow>();
        var failed = new List<WorkspaceFloatingWindow>();
        var warnings = new List<string>();

        foreach (var window in layout.FloatingWindows)
        {
            if (!WorkspaceFloatingGeometry.IsUsable(
                    window.Left, window.Top, window.Width, window.Height))
            {
                failed.Add(window);
                continue;
            }

            ILayoutPanelElement? element = null;
            try
            {
                var node = DockNodeJson.Parse(window.Layout);
                element = BuildNode(node);
                rootPanel.Children.Add(element);

                var anchorables = element.Descendents()
                    .OfType<LayoutAnchorable>()
                    .ToList();
                var (_, activeIndex) = FlattenFloatingLayout(node);
                pending.Add(new PendingFloatingWindow(window, element, anchorables, activeIndex));
            }
            catch (Exception)
            {
                // 结构非法或不可构建的浮动窗口：跳过该窗口（不进骨架），
                // 由协调器按目录默认 placement 回退并写 FloatingWindowRestoreFailed warning。
                if (element is ILayoutElement added && added.Parent is ILayoutContainer parent)
                    parent.RemoveChild(added);
                failed.Add(window);
            }
        }

        _manager.Layout = new LayoutRoot { RootPanel = rootPanel };

        foreach (var item in pending)
        {
            try
            {
                FloatGroup(item, warnings);
            }
            catch (Exception)
            {
                // 宿主拒绝创建/搬运时，把该组锚点从布局移除，保证失败窗口不会以半成品
                // 停靠骨架留在主区域；失败本身经返回值上报，不静默。
                foreach (var anchorable in item.Anchorables)
                    DetachContent(anchorable);
                RemoveIfEmpty(item.Element);
                failed.Add(item.Window);
            }
        }

        return new WorkspaceLayoutApplyResult(failed) { Warnings = warnings };
    }

    /// <summary>
    /// 保留附件重建布局：只重排骨架，View / ViewModel 实例原样复用。
    /// <para>
    /// 旧布局（含浮动窗口）先整体停回并拆除模型，再按目标投影建新骨架；
    /// 每个已挂载实例按 <c>ContentId</c> 挂回新锚点。目标里没有的实例在
    /// <c>LayoutRoot.Hidden</c> 中保留隐藏锚点，实例生命周期仍由控制器决定。
    /// </para>
    /// <para>
    /// 任何一步失败都抛出，且未重新登记的附件保持可达，供协调器用操作前捕获的
    /// 布局再次调用本方法回滚——视图实例不会因一次失败的重建而丢失。
    /// </para>
    /// </summary>
    public void RebuildLayout(WorkspaceDockTree layout)
        => _ = RebuildLayoutWithWarnings(layout);

    /// <summary>
    /// <see cref="RebuildLayout"/> 的可诊断版本：返回夹取/回退产生的 warning，
    /// 供重置命令把“浮动窗回退主屏”等降级如实展示给用户。
    /// </summary>
    public IReadOnlyList<string> RebuildLayoutWithWarnings(WorkspaceDockTree layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var warnings = new List<string>();

        // 整树替换会丢失活动项；必须在动旧树之前捕获，重建成功后恢复。
        var activeBefore = ActiveViewInstanceId;

        var snapshot = _attachments
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => (pair.Key, pair.Value))
            .ToList();

        // 1. 浮动内容先停回主布局：DockAll 是库对单窗格浮动给出的稳定回停路径，
        //    也负责回收空浮动窗。抑制用户关闭上报，避免重建被误判成关闭视图。
        if (_detached.Count > 0 || _manager.FloatingWindows.Any())
        {
            _suppressFloatingClose = true;
            try
            {
                _manager.DockAllFloatingWindows();
            }
            finally
            {
                _suppressFloatingClose = false;
            }

            SyncDetachedState();
        }

        // 2. 只摘内容，不关闭/Dispose 视图实例；随后整棵树会被替换。
        foreach (var (_, attachment) in snapshot)
        {
            DetachContent(attachment.Anchorable);
            attachment.Anchorable.Content = null;
        }

        _attachments.Clear();
        _detached.Clear();

        try
        {
            RebuildCore(layout, snapshot, warnings);
        }
        catch
        {
            // 失败时未挂回新骨架的视图仍必须可达：协调器回滚会再次调用本方法，
            // 依据 _attachments 重新挂载。旧 anchorable 已脱离布局，重复摘除是安全空操作。
            foreach (var (id, attachment) in snapshot)
                _attachments.TryAdd(id, attachment);
            throw;
        }

        RestoreActiveContent(activeBefore);
        return warnings;
    }

    /// <summary>
    /// 重建后恢复活动内容（恢复出厂布局的白屏根因修复）。
    /// <para>
    /// 优先保持重建前用户正在看的视图（它仍在可见停靠区时）；否则回退到骨架
    /// 顺序中第一个已物化视图。库在新树上的默认选择是
    /// <see cref="DockTabs.ActiveIndex"/> 指向的锚点，而默认骨架的该索引由
    /// <c>DockModel.MoveToTab</c> 指向最后注册、从未物化的空骨架——不恢复活动项，
    /// 主区域就会显示 null 内容的白板。
    /// </para>
    /// </summary>
    private void RestoreActiveContent(string? activeBefore)
    {
        if (activeBefore is not null
            && _attachments.TryGetValue(activeBefore, out var previous)
            && IsInVisibleDockArea(previous.Anchorable))
        {
            previous.Anchorable.IsActive = true;
            // 浮动内容还要前置它所在的窗口：只置 IsActive 不会把后台浮动窗提到前台。
            if (previous.Anchorable.IsFloating
                && FindFloatingWindow(previous.Anchorable) is { } floatingModel)
            {
                _manager.FloatingWindows
                    .FirstOrDefault(window => ReferenceEquals(window.Model, floatingModel))
                    ?.Activate();
            }

            return;
        }

        foreach (var anchorable in _manager.Layout?.Descendents()
                     .OfType<LayoutAnchorable>() ?? Enumerable.Empty<LayoutAnchorable>())
        {
            if (anchorable.Content is null || !IsInVisibleDockArea(anchorable)) continue;
            anchorable.IsActive = true;
            return;
        }
    }

    /// <summary>
    /// 锚点是否在可见停靠区：隐藏锚点的 Parent 是 <see cref="LayoutRoot"/>，
    /// 可见锚点（含浮动窗内）的 Parent 是窗格。
    /// </summary>
    private static bool IsInVisibleDockArea(LayoutAnchorable anchorable)
        => anchorable.Parent is LayoutAnchorablePane;

    /// <summary>
    /// 重建骨架并把快照里的视图挂回；内容挂回后才创建浮动窗口控件。
    /// 只在 <see cref="RebuildLayoutWithWarnings"/> 内调用，异常一律上抛。
    /// </summary>
    private void RebuildCore(
        WorkspaceDockTree layout,
        IReadOnlyList<(string Id, Attachment Attachment)> snapshot,
        List<string> warnings)
    {
        var rootPanel = new LayoutPanel { Orientation = Orientation.Horizontal };
        if (layout.Root is not null)
            rootPanel.Children.Add(BuildNode(DockNodeJson.Parse(layout.Root)));

        // 浮动组先作为普通节点放进根面板占位；此时不创建浮动窗口控件，
        // 等内容挂回对应锚点后再整体浮起来（否则空窗会先闪一帧）。
        var pending = new List<PendingFloatingWindow>();
        foreach (var window in layout.FloatingWindows)
        {
            if (!WorkspaceFloatingGeometry.IsUsable(
                    window.Left, window.Top, window.Width, window.Height))
            {
                throw new InvalidOperationException(
                    "floating window geometry is not usable: " +
                    $"left={window.Left}, top={window.Top}, " +
                    $"width={window.Width}, height={window.Height}");
            }

            var node = DockNodeJson.Parse(window.Layout);
            var element = BuildNode(node);
            rootPanel.Children.Add(element);

            var anchorables = element.Descendents()
                .OfType<LayoutAnchorable>()
                .ToList();
            var (_, activeIndex) = FlattenFloatingLayout(node);
            pending.Add(new PendingFloatingWindow(window, element, anchorables, activeIndex));
        }

        _manager.Layout = new LayoutRoot { RootPanel = rootPanel };

        // 3. 挂回内容：目标里没有的实例建隐藏锚点保留，state 由控制器维持 Hidden。
        foreach (var (id, attachment) in snapshot)
        {
            if (FindAnchorable(id) is { } anchorable)
            {
                AttachContent(id, attachment.View, attachment.ViewModel, anchorable);
            }
            else
            {
                CreateHiddenAnchorable(id, attachment.View, attachment.ViewModel);
            }
        }

        // 4. 内容挂回后才创建浮动窗口控件，并写入保存的 DIP 几何（先按 WorkArea 夹取）。
        foreach (var item in pending)
            FloatGroup(item, warnings);

        // 5. 浮动后锚点所在窗格已变化，刷新附件里的 Pane 引用供后续 Close/Reattach 使用。
        RefreshAttachmentPanes();
    }

    /// <summary>把快照内容放回新骨架锚点；View 实例只改 DataContext，不重建。</summary>
    private void AttachContent(
        string viewInstanceId, object view, object viewModel, LayoutAnchorable anchorable)
    {
        if (view is not FrameworkElement element)
        {
            throw new ArgumentException(
                $"view instance '{viewInstanceId}' must be a FrameworkElement for the WPF dock host",
                nameof(view));
        }

        element.DataContext = viewModel;
        anchorable.Content = element;
        anchorable.CanFloat = true;
        ApplyLibraryGuards(anchorable);

        var pane = anchorable.Parent as LayoutAnchorablePane
            ?? throw new InvalidOperationException(
                $"skeleton anchorable '{viewInstanceId}' is not hosted by an anchorable pane");

        _attachments.Add(viewInstanceId, new Attachment(element, viewModel, anchorable, pane));
    }

    /// <summary>
    /// 目标布局里没有的实例：建窗格与空锚点后先挂内容、再 Hide（进入
    /// <c>LayoutRoot.Hidden</c>）；Hide 会把锚点的 Parent 改为 LayoutRoot，
    /// 所以附件登记必须先完成。最后移除因此变空的临时窗格。
    /// </summary>
    private void CreateHiddenAnchorable(
        string viewInstanceId, object view, object viewModel)
    {
        var anchorable = MakeAnchorable(viewInstanceId);
        var pane = new LayoutAnchorablePane();
        pane.Children.Add(anchorable);
        RootPanel.Children.Add(pane);

        AttachContent(viewInstanceId, view, viewModel, anchorable);
        anchorable.Hide();
        RemovePaneIfEmpty(pane);
    }

    /// <summary>浮动/隐藏后锚点所在窗格可能变化；刷新每个附件的 Pane 引用。</summary>
    private void RefreshAttachmentPanes()
    {
        foreach (var (id, attachment) in _attachments.ToList())
        {
            if (attachment.Anchorable.Parent is LayoutAnchorablePane pane)
                _attachments[id] = attachment with { Pane = pane };
        }
    }

    /// <summary>
    /// 把一个已加入根面板的浮动窗口组移入真实浮动窗并写几何。
    /// 写控件几何前必须按当前显示器 WorkArea 夹取：显示器断开/DPI 变化后
    /// 保存的坐标可能完全在屏幕外；完全不可见时回退主屏并记录用户可见 warning。
    /// </summary>
    private void FloatGroup(PendingFloatingWindow item, List<string> warnings)
    {
        if (item.Anchorables.Count == 0)
            throw new InvalidOperationException(
                "floating window group contains no view instances; cannot create a window");

        var first = item.Anchorables[0];
        var control = _manager.CreateFloatingWindow(first, isContentImmutable: false)
            ?? throw new InvalidOperationException(
                "floating window could not be created " +
                "(AllowFloatingWindows=false or CanFloat=false)");
        FloatingWindowControlAttached?.Invoke(control);

        var pane = FindFloatingPane(control)
            ?? throw new InvalidOperationException(
                "created floating window has no anchorable pane to receive the group");

        // 同一窗口组的其余锚点移入同一窗格，保持 tab 组关系。
        foreach (var other in item.Anchorables.Skip(1))
        {
            if (other.Parent is { } parent) parent.RemoveChild(other);
            pane.Children.Add(other);
        }

        pane.SelectedContentIndex = Math.Clamp(item.ActiveIndex, 0, pane.ChildrenCount - 1);

        var geometry = ClampToScreen(item.Window, warnings);
        control.Left = geometry.Left;
        control.Top = geometry.Top;
        control.Width = geometry.Width;
        control.Height = geometry.Height;
        ShowWhenHostWindowIsLoaded(control);

        // 组内锚点全部移走后，临时停在根面板里的源窗格/面板不再承载内容；
        // 移除它，避免主区域留下空窗格。
        RemoveIfEmpty(item.Element);
    }

    /// <summary>
    /// 按注入的显示器 WorkArea 夹取浮动窗口 DIP 几何。没有几何来源（测试/设计器）
    /// 或窗口已完全可见时原样返回；主屏回退必须写入 warning，不能静默丢位置。
    /// </summary>
    private WorkspaceFloatingWindow ClampToScreen(
        WorkspaceFloatingWindow window, List<string> warnings)
    {
        if (_screenGeometry is not { } screens) return window;

        var clamped = WorkspaceFloatingGeometry.Clamp(
            window.Left, window.Top, window.Width, window.Height, screens, out var fellBack);
        if (fellBack)
        {
            var (ids, _) = FlattenFloatingLayout(DockNodeJson.Parse(window.Layout));
            warnings.Add($"FloatingWindowRestoredToPrimary:{string.Join(',', ids)}");
        }

        return window with
        {
            Left = clamped.Left,
            Top = clamped.Top,
            Width = clamped.Width,
            Height = clamped.Height,
        };
    }

    /// <summary>从新建的浮动窗控件里取承载组内锚点的窗格。</summary>
    private static LayoutAnchorablePane? FindFloatingPane(LayoutFloatingWindowControl control)
    {
        if (control.Model is not LayoutAnchorableFloatingWindow window) return null;

        return window.SinglePane as LayoutAnchorablePane
               ?? window.RootPanel.Children.OfType<LayoutAnchorablePane>().FirstOrDefault();
    }

    /// <summary>元素不再包含任何停靠内容时从父容器移除（空窗格不留在主布局里）。</summary>
    private static void RemoveIfEmpty(ILayoutPanelElement element)
    {
        if (element is ILayoutContainer container && ContainsContent(container)) return;
        if (element is ILayoutElement layoutElement && layoutElement.Parent is ILayoutContainer parent)
            parent.RemoveChild(layoutElement);
    }

    /// <summary>按树顺序展开浮动窗口内部布局的实例 id 与活动 tab 索引。</summary>
    private static (IReadOnlyList<string> Ids, int ActiveIndex) FlattenFloatingLayout(DockNode node)
    {
        var ids = new List<string>();
        var activeIndex = 0;

        void Walk(DockNode current)
        {
            switch (current)
            {
                case DockLeaf leaf:
                    ids.Add(leaf.ViewInstanceId);
                    break;
                case DockTabs tabs:
                    if (tabs.ActiveIndex >= 0 && tabs.ActiveIndex < tabs.ViewInstanceIds.Count)
                        activeIndex = ids.Count + tabs.ActiveIndex;
                    ids.AddRange(tabs.ViewInstanceIds);
                    break;
                case DockSplit split:
                    Walk(split.First);
                    Walk(split.Second);
                    break;
                default:
                    throw new InvalidOperationException(
                        $"dock node kind '{current.GetType().Name}' cannot be floated");
            }
        }

        Walk(node);
        return (ids, activeIndex);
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
        // 产品裁定：禁止窗口边缘的自动隐藏竖条。AvalonDock 的 auto-hide 会把视图
        // 收成左侧/右侧一列窄标签，标题被裁成一小截，既不可读也不符合 Hidden
        // 「从可见区域折叠、经视图菜单唤回」的语义（设计 §5.2/§5.4）。
        // 隐藏仍走控制器的 SetVisible(false) → Hide()（进 LayoutRoot.Hidden），
        // 那条路径不受 CanAutoHide 影响。
        anchorable.CanAutoHide = false;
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
        FloatingWindowCreateCount++;
        FloatingWindowControlAttached?.Invoke(floating);
        ApplyDefaultGeometryWhenUnusable(floating);
        ShowWhenHostWindowIsLoaded(floating);
        _detached.Add(viewInstanceId);
    }

    /// <summary>
    /// 首次程序化浮动（工作区首次打开 <c>DefaultPlacement.Floating</c> 视图）时，
    /// 源窗格刚挂进布局、尚未经过排列，AvalonDock 用它的 ActualWidth/Height 推算出的
    /// 窗口尺寸极小（实测约 134×37）。检测到不可用尺寸时改用默认矩形：在宿主窗口上
    /// 居中、按显示器 WorkArea 夹取（与恢复路径共用同一夹取逻辑）。
    /// </summary>
    private void ApplyDefaultGeometryWhenUnusable(LayoutFloatingWindowControl floating)
    {
        if (WorkspaceFloatingGeometry.IsUsableWindowSize(floating.Width, floating.Height))
            return;

        WorkspaceScreenRect? owner = null;
        var host = Window.GetWindow(_manager);
        if (host is not null)
        {
            var isNormal = host.WindowState == WindowState.Normal;
            WorkspaceScreenRect? restore = null;
            if (!isNormal)
            {
                var bounds = host.RestoreBounds;
                restore = new WorkspaceScreenRect(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
            }

            owner = WorkspaceFloatingGeometry.ResolveOwnerRect(
                isNormal, host.Left, host.Top, host.ActualWidth, host.ActualHeight, restore);
        }

        var rect = WorkspaceFloatingGeometry.DefaultFloatingRect(owner, _screenGeometry);
        floating.Left = rect.Left;
        floating.Top = rect.Top;
        floating.Width = rect.Width;
        floating.Height = rect.Height;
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
        List<FloatingWindowGroup>? refloatGroups = null;
        if (anchorable.IsFloating)
        {
            // DockAll 是全局的：其它浮动窗也会被停回主布局。关闭目标后必须把未受影响
            // 的窗口组重新浮起来，否则关一个视图会顺带改变所有浮动窗的归属。
            refloatGroups = CaptureFloatingGroups();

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

        // 关闭目标之后才恢复其它浮动窗：目标 id 从组内剔除，其余 tab 保持原顺序/几何。
        // 批量 teardown 期间 SuppressFloatingRefloat=true，避免每关一个视图就重建窗口。
        if (refloatGroups is not null && !SuppressFloatingRefloat)
        {
            foreach (var group in refloatGroups)
                RefloatGroup(group, id);
        }
    }

    /// <summary>
    /// 记录当前所有浮动窗口组（DIP 几何取自承载控件）。供关闭路径在
    /// <c>DockAllFloatingWindows</c> 之后恢复未受影响的窗口。
    /// </summary>
    private List<FloatingWindowGroup> CaptureFloatingGroups()
    {
        var groups = new List<FloatingWindowGroup>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var control in _manager.FloatingWindows)
        {
            if (control.Model is not { } windowModel) continue;

            var node = AvalonDockLayoutSnapshot.ConvertFloatingModel(windowModel, seen);
            if (node is null) continue;

            groups.Add(new FloatingWindowGroup(
                control.Left, control.Top, control.Width, control.Height, node));
        }

        return groups;
    }

    /// <summary>
    /// 把一组锚点重新浮起来（关闭未受影响的窗口时用）。组内被关闭的
    /// <paramref name="excludedId"/> 从布局里剔除；移除位置在活动项之前时活动索引左移，
    /// 保证剩余 tab 的选中项与关闭前语义一致。
    /// </summary>
    private void RefloatGroup(FloatingWindowGroup group, string? excludedId = null)
    {
        var (ids, activeIndex) = FlattenFloatingLayout(group.Layout);

        var excludedIndex = excludedId is null ? -1 : IndexOf(ids, excludedId);
        var wanted = excludedId is null
            ? ids.ToList()
            : ids.Where(id => !string.Equals(id, excludedId, StringComparison.Ordinal)).ToList();
        if (wanted.Count == 0) return;

        var anchorables = wanted
            .Select(FindAnchorable)
            .Where(a => a is not null)
            .Cast<LayoutAnchorable>()
            .ToList();
        if (anchorables.Count == 0) return;

        var first = anchorables[0];
        var control = _manager.CreateFloatingWindow(first, isContentImmutable: false)
            ?? throw new InvalidOperationException(
                "floating window could not be recreated after close " +
                "(AllowFloatingWindows=false or CanFloat=false)");
        FloatingWindowCreateCount++;
        FloatingWindowControlAttached?.Invoke(control);

        var pane = FindFloatingPane(control)
            ?? throw new InvalidOperationException(
                "recreated floating window has no anchorable pane to receive the group");

        foreach (var other in anchorables.Skip(1))
        {
            if (other.Parent is { } parent) parent.RemoveChild(other);
            pane.Children.Add(other);
        }

        if (excludedIndex >= 0 && excludedIndex < activeIndex) activeIndex--;
        pane.SelectedContentIndex = Math.Clamp(activeIndex, 0, pane.ChildrenCount - 1);

        control.Left = group.Left;
        control.Top = group.Top;
        control.Width = group.Width;
        control.Height = group.Height;
        ShowWhenHostWindowIsLoaded(control);

        RefloatCount++;
    }

    private LayoutAnchorable? FindAnchorable(string viewInstanceId)
        => _manager.Layout?.Descendents()
            .OfType<LayoutAnchorable>()
            .FirstOrDefault(a => a.ContentId == viewInstanceId);

    private static int IndexOf(IReadOnlyList<string> ids, string value)
    {
        for (var i = 0; i < ids.Count; i++)
        {
            if (string.Equals(ids[i], value, StringComparison.Ordinal)) return i;
        }

        return -1;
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

    /// <summary>ApplyLayout 中待移入浮动窗的窗口组：已加入根面板的节点 + 组内锚点。</summary>
    private sealed record PendingFloatingWindow(
        WorkspaceFloatingWindow Window,
        ILayoutPanelElement Element,
        IReadOnlyList<LayoutAnchorable> Anchorables,
        int ActiveIndex);
}
