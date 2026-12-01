using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AvalonDock;
using AvalonDock.Layout;
using Serilog;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;

namespace PeakCan.Host.App;

/// <summary>
/// Top-level shell window. Hosts the menu (File: Open DBC, Exit / View:
/// Trace / DBC / Send), a channel-probe / connect toolbar, the status
/// bar, and a <c>ContentControl</c> bound to
/// <see cref="AppShellViewModel.CurrentView"/>.
/// <para>
/// On <see cref="OnSourceInitialized"/> we kick off
/// <see cref="AppShellViewModel.ShowTraceCommand"/> so the trace grid
/// is the default landing surface. We use <c>SourceInitialized</c>
/// (not the ctor) because the WPF dispatcher loop isn't pumping in the
/// ctor — but the STA requirement is satisfied by then.
/// </para>
/// <para>
/// P0-5: <see cref="WindowStateStore"/> (injected at startup) drives the
/// main window's geometry persistence — restore on
/// <c>SourceInitialized</c>, save on <c>Closing</c>. Secondary windows are
/// persisted inside <see cref="WindowHostService"/> instead.
/// </para>
/// </summary>
public partial class AppShell : Window, IDisposable
{
    /// <summary>P0-5: injected at startup by AppHostBuilder — drives the
    /// main shell's window-geometry persistence.</summary>
    public WindowStateStore? WindowStateStore { get; set; }

    /// <summary>P2-6: injected at startup by AppHostBuilder — persists the
    /// AppShell layout (right-panel width + main/right tab selection) to
    /// <c>%APPDATA%/PeakCan.Host/layout.json</c>.</summary>
    public LayoutStateStore? LayoutStateStore { get; set; }

    /// <summary>
    /// Task 8 产出：主区域停靠宿主。为 null 表示 <see cref="InitializeDockShell"/>
    /// 尚未运行（例如设计器或 DataContext 不是真实 ViewModel 的测试壳）。
    /// </summary>
    public IWorkspaceDockHost? DockHost { get; private set; }

    // Task 8：停靠树的三件套。视图创建一律走控制器（工厂不幂等，直接调工厂会建出
    // 两个 TraceView）；_dockModel 只是初始骨架，Task 9 会在保存前用真实树回写。
    private WorkspaceViewController? _viewController;
    private WorkspaceViewRegistry? _viewRegistry;
    private DockModel? _dockModel;
    private AnchorableDirtyBridge? _dirtyBridge;

    // 运行时隐藏“尚未创建”的视图时，摘掉的空骨架与原位置。重新显示时先原位插回，
    // 再走 Materialize；否则宿主只能新建根级窗格，停靠位置丢失（评审 MEDIUM-2）。
    private readonly Dictionary<string, SkeletonSlot> _skeletonSlots = new(StringComparer.Ordinal);

    private sealed record SkeletonSlot(
        LayoutAnchorablePane Pane, int Index, LayoutAnchorable Anchorable);

    /// <summary>
    /// 最近一次停靠布局恢复失败的原因；成功或没有存档时为 null。
    /// 状态栏可能被后续激活失败覆盖，保留此字段作为可诊断的上报通道。
    /// </summary>
    internal string? DockRestoreFailure { get; private set; }

    /// <summary>
    /// 测试挂钩：替换 <see cref="InitializeDockShell"/> 使用的视图目录
    /// （例如注入必失败的工厂，验证 §5.2 的原位错误占位）。生产路径保持 null。
    /// </summary>
    internal WorkspaceViewRegistry? TestViewRegistry { get; set; }

    /// <summary>测试探针：当前视图控制器；<see cref="InitializeDockShell"/> 运行前为 null。</summary>
    internal WorkspaceViewController? ViewController => _viewController;

    // 2b：共享上下文与双向定位的接线。VM 不认识 context，适配器在这里订阅。
    private WorkspaceContext? _workspaceContext;
    private TraceSelectionPublisher? _tracePublisher;
    private SignalSelectionPublisher? _signalPublisher;
    private EvidenceLocator? _evidenceLocator;
    private readonly EvidenceSourceIdProvider _sourceIdProvider = new();

    /// <summary>测试探针：共享上下文；接线前为 null。</summary>
    internal WorkspaceContext? WorkspaceContext => _workspaceContext;

    /// <summary>测试探针：Trace 侧发布者；接线前或被移除后为 null。</summary>
    internal TraceSelectionPublisher? TraceSelectionPublisher => _tracePublisher;

    /// <summary>测试探针：Signal 侧发布者；接线前或被移除后为 null。</summary>
    internal SignalSelectionPublisher? SignalSelectionPublisher => _signalPublisher;

    /// <summary>测试探针：反向定位器；接线前为 null。</summary>
    internal EvidenceLocator? EvidenceLocator => _evidenceLocator;

    public AppShell()
    {
        InitializeComponent();
        SourceInitialized += OnSourceInitialized;
        Closing += OnClosing;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // Unsubscribe immediately — this is a one-shot initialization.
        SourceInitialized -= OnSourceInitialized;
        // P0-5: restore persisted geometry before the default tab renders.
        if (WindowStateStore is not null)
        {
            WindowHostService.ApplyStoredState(this, WindowKey.AppShell, WindowStateStore);
        }
        if (DataContext is AppShellViewModel shell)
        {
            shell.ShowTraceCommand.Execute(null);
            // 缺口 3（2026-09-17）：窗口打开即刷新 SecOC 状态指示。
            shell.RefreshSecOcStatus();
        }
        // Task 8 修复轮（评审 HIGH-2）：先恢复持久化的可见子集，再建停靠骨架——
        // 否则隐藏的主标签会重新出现在停靠树里，RestoreLayout 再改 IsVisible 时骨架已建好。
        ApplyPersistedVisibility();
        // Task 8：主区域换停靠壳。必须先于 RestoreLayout——恢复流程要按 id
        // 激活停靠树里的视图，控制器与骨架都得先就位。
        InitializeDockShell();
        // P2-6 review r1: restore the persisted layout AFTER ShowTrace so the
        // saved main-tab selection wins over the default Trace landing tab.
        // First run (no saved layout) RestoreLayout no-ops → still lands on
        // Trace. No-op without a LayoutStateStore or a real AppShellViewModel.
        RestoreLayout();
        // 兜底：RestoreLayout 在没有存档、或存档里没有停靠快照时不会点亮任何视图。
        // 主区域不能以空白启动，至少激活第一个可见视图。
        EnsureMainViewActivated();
        // Task 10：右栏也并进了同一棵树。右栏没有“可见子集”概念，但同样不能以空白启动——
        // 点亮恢复后的右侧选中项，与旧右栏 TabControl 的 SelectedIndex 行为对等。
        EnsureRightViewActivated();
        // 上次退出时没保存的脚本内容。放在布局之后：它可能要读原文件重建基线，
        // 不该和窗口几何恢复抢时序。视图此时未加载也无妨——ScriptView.OnLoaded
        // 用 ScriptText 作页面初值，内容不会丢。
        (DataContext as AppShellViewModel)?.RestoreScriptState();
    }

    /// <summary>
    /// 主窗口正在关闭（退出级联）。二级窗口据此跳过"关窗会中断任务"的确认：
    /// 应用退出本来就会取消在跑的任务，弹一个「否」也保不住它，只会给出假承诺。
    /// <para>
    /// 刻意做成**实例状态**而不是进程级静态：静态闩锁一旦置位就没有复位点，
    /// 万一某次关闭被取消（有订阅者 <c>e.Cancel = true</c>），整个进程的关窗拦截
    /// 就永久失效了。
    /// </para>
    /// <para>
    /// 复位**不能**放在 <c>OnActivated</c>：级联关子窗口时焦点可能回到本窗口并触发
    /// Activated，那会在子窗口的 Closing 之前把标记抹掉，拦截当场失效。改为把复位
    /// 排到消息队列末尾——那时级联已经跑完，窗口还可见就说明关闭被取消了。
    /// </para>
    /// </summary>
    internal bool IsClosing { get; set; }

    /// <summary>
    /// 退出确认用的弹窗通道。生产 DI 在 <c>WindowAndHostedServicesFlow</c> 注入
    /// 单例；默认真实现且**永不为 null**——没注入就静默放行退出，等于把最后一道门
    /// 拆掉（与 <see cref="Windows.UdsWindow.Prompt"/> 同一取舍）。
    /// </summary>
    public IMessageBoxPrompt Prompt { get; set; } = new WpfMessageBoxPrompt();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        // P1 防事故最后一道门：退出应用会走到 App.OnExit，等待 5 s 后 dispose host，
        // 在跑的刷写会被取消、ECU 可能停在编程会话；脚本页里未保存的草稿也会随进程
        // 消失。先问，再置闩锁——用户点「否」时本次关闭被取消、级联不会发生，
        // IsClosing 也就不该点亮。
        if (ShouldCancelExit(Prompt, IsFlashingNow(), HasUnsavedScriptNow(), this))
        {
            e.Cancel = true;
            return;
        }
        // 2 s 防抖窗口内的最后几个字还没落盘，这里补一次。**必须放在置闩锁之前**：
        // 下面可能弹模态框，模态框会泵消息，排在 Background 的"复位回调"会提前执行，
        // 在用户还在做决定时就把 IsClosing 清掉——级联关 UdsWindow 时那道"假选择"
        // 就又回来了。
        // 写失败不能假装成功：上面刚承诺过"改动会保留为草稿"。
        if (DataContext is AppShellViewModel shell && !shell.FlushScriptDraft()
            && !Prompt.Confirm(
                "草稿保存失败",
                // 不写死原因：除了磁盘/权限，脚本超过草稿字数上限也会走到这里。
                "脚本草稿没能写入磁盘。\n\n现在退出会丢失这些改动。仍要退出吗？",
                this))
        {
            e.Cancel = true;
            return;
        }
        // 退出级联会接着关闭二级窗口；先置位，让它们跳过"关窗会中断刷写"的确认
        // （那时候点「否」也救不回刷写，只会给用户一个假的选择）。
        IsClosing = true;
        // 幂等自愈：级联结束、本次关闭被取消 → 窗口还在 → 撤销标记。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (IsVisible) IsClosing = false;
        }), System.Windows.Threading.DispatcherPriority.Background);
        if (WindowStateStore is not null)
        {
            WindowHostService.SaveState(this, WindowKey.AppShell, WindowStateStore);
        }
        // P2-6: persist the current layout before the window closes.
        SaveLayout();
    }

    /// <summary>
    /// 2b：关窗时释放共享上下文相关的适配器。它们订阅了 VM 的 <c>PropertyChanged</c>，
    /// 不释放会让 VM 通过事件反向持有窗口。CA1001 要求持有可释放字段的类型自身可释放。
    /// </summary>
    protected override void OnClosed(EventArgs e)
    {
        Dispose();
        base.OnClosed(e);
    }

    /// <summary>释放工作台上下文适配器。幂等——<see cref="OnClosed"/> 与调用方都可能触发。</summary>
    public void Dispose()
    {
        DisposeWorkspaceContext();
        GC.SuppressFinalize(this);
    }

    private void DisposeWorkspaceContext()
    {
        _evidenceLocator?.Dispose();
        _evidenceLocator = null;
        _tracePublisher?.Dispose();
        _tracePublisher = null;
        _signalPublisher?.Dispose();
        _signalPublisher = null;
        _workspaceContext = null;
    }

    /// <summary>当前是否正在刷写。DataContext 不是真实 VM（设计器/测试 shim）时视为否。</summary>
    private bool IsFlashingNow()
        => DataContext is AppShellViewModel shell && shell.IsFlashing;

    /// <summary>脚本页是否有未保存的改动。DataContext 不是真实 VM 时视为否。</summary>
    private bool HasUnsavedScriptNow()
        => DataContext is AppShellViewModel shell && shell.HasUnsavedScript;

    /// <summary>
    /// 退出前的危险任务确认。<c>Closing</c> 不能 await，所以必须走同步
    /// <see cref="IMessageBoxPrompt.Confirm"/>——在 UI 线程上阻塞等异步
    /// <c>ShowAsync</c> 会和 dispatcher 互等死锁（与 UdsWindow 关窗拦截同一理由）。
    /// 一次列出**所有**在进行的任务（刷写 / 未保存的脚本），与断开确认的写法一致。
    /// 都没有时直接放行：每次退出都弹一次，用户会条件反射点「是」。
    /// </summary>
    /// <returns><c>true</c> = 取消本次退出。</returns>
    internal static bool ShouldCancelExit(
        IMessageBoxPrompt prompt, bool isFlashing, bool hasUnsavedScript, Window? owner)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        if (!isFlashing && !hasUnsavedScript) return false;

        var risks = new List<string>(2);
        if (isFlashing)
            risks.Add("• 正在刷写：退出会让刷写中途失败，ECU 可能停留在编程会话，严重时无法启动。");
        if (hasUnsavedScript)
            risks.Add("• 脚本页有未保存的改动：退出后会保留为草稿，但没有写入原文件。");

        return !prompt.Confirm(
            "确认退出",
            "当前有进行中的任务：\n\n" + string.Join("\n", risks) + "\n\n仍要退出吗？",
            owner);
    }

    /// <summary>P2-6: apply the persisted layout (right-panel width + tab
    /// selection) onto the shell. Silent no-op when the store is null, the
    /// DataContext is not a real <see cref="AppShellViewModel"/>, or no
    /// state has been saved yet.</summary>
    private void RestoreLayout()
    {
        if (LayoutStateStore is null || DataContext is not AppShellViewModel shell) return;
        var s = LayoutStateStore.Get();
        if (s is null) return;

        // §5.3：优先用存档里的停靠树替换 InitializeDockShell 刚建好的默认骨架。
        // 必须放在任何会触发视图激活的状态赋值之前：SelectedMainTabIndex 的属性变更
        // 会同步 Materialize/Attach，而 ApplyModel 一旦看到已挂载附件就会拒绝重建。
        TryRestoreDockLayout(shell, s);

        // Task 10：旧 RightPanelColumn 已删除。旧右栏像素宽度只在**没有停靠快照**时
        // 作为迁移输入使用（InitializeDockShell 把它换算成初始分隔比例）；
        // 有快照时快照自己的比例才是真相，不能再被旧字段覆盖。
        // 先恢复可见子集与密度，再选中标签：恢复可见性会把选中项从隐藏页移走，
        // 顺序反了会先落到隐藏页、再被兜底逻辑跳一次（状态栏多一条无谓提示）。
        shell.RestoreVisibleMainTabs(s.VisibleMainTabs);
        shell.IsCompactTables = s.CompactTables;
        shell.SelectedMainTabIndex = s.SelectedMainTabIndex;
        shell.SelectedRightTabIndex = s.SelectedRightTabIndex;
        // Task 8（评审 C9）：换壳后这一选中索引不再由 TabControl 驱动视觉。
        // 按恢复后的选中项显式激活停靠树里的对应视图，否则重启会停在首个视图上。
        // 越界保护：坏 layout.json 时 SelectedMainTabIndex 已由 OnSelectedMainTabIndexChanged
        // 兜底回 0，这里仍再查一次，避免在任何异常数据上索引越界。
        var restoredIndex = shell.SelectedMainTabIndex;
        if (restoredIndex >= 0 && restoredIndex < shell.MainTabs.Count)
        {
            ActivateMainView(shell.MainTabs[restoredIndex].ViewTypeId);
        }
    }

    /// <summary>
    /// §5.3：用存档里的停靠树替换默认骨架。只在“尚未挂载任何视图”的启动阶段调用
    /// （<see cref="RestoreLayout"/> 在赋选中项之前调用它）。
    /// <para>
    /// 恢复前做**并集**而不是整体替换：快照不包含隐藏视图与浮动视图，若直接替换，
    /// 这些视图会从布局里消失。规则见 <see cref="UnionMissingDockedViews"/>。
    /// </para>
    /// <para>
    /// 整个“反序列化 → 清理 → 并集 → 应用”都在同一个 try 内：可解析但语义非法的快照
    /// （未知节点、空标签组、非法比例、空 id 等）会让 <c>ApplyModel</c> 抛错。任何一步失败
    /// 都回退默认骨架并**清空存档里的坏快照**，否则每次启动都会在同一处崩溃，而窗口
    /// 从未干净关闭、SaveLayout 也不会被调用，坏文件永远留盘上。
    /// </para>
    /// </summary>
    private bool TryRestoreDockLayout(AppShellViewModel shell, LayoutStateDto state)
    {
        if (state.DockLayoutJson is not { Length: > 0 } json) return false;
        if (DockHost is not AvalonDockWorkspaceHost host) return false;

        try
        {
            var restored = DockModel.Deserialize(json);
            // 版本降级：快照里可能残留当前目录没有的 id。先剪掉，避免留下无法关闭的空白锚点。
            PruneRestoredViewsOutsideCatalog(restored);
            UnionMissingDockedViews(restored, shell);

            // 这里必须还没有任何附件（InitializeDockShell 已不再在启动时激活视图），
            // 否则 ApplyModel 会拒绝重建并抛错。
            host.ApplyModel(restored);
            _dockModel = restored;
            // 整棵树被替换：运行时隐藏记录的旧窗格引用全部失效。
            _skeletonSlots.Clear();
            // ApplyModel 换掉了整棵树：标题、隐藏项、脏标记桥与激活订阅都要在新树上重做。
            WireDockSkeleton(shell);
            return true;
        }
        catch (Exception ex)
        {
            // 完整异常（含堆栈）进日志：只写 ex.Message 会让“坏快照回退”和“恢复代码 bug”
            // 看起来一模一样，事后无法定位。Serilog 由 App.OnStartup 配置，测试里默认静默。
            Log.Error(ex, "Dock layout restore failed; falling back to the default layout");
            // 显式上报 + 清除坏快照：这是启动路径，不能把异常抛到应用级未处理异常处理器。
            DockRestoreFailure = $"停靠布局恢复失败，已回退默认布局：{ex.Message}";
            shell.StatusMessage = DockRestoreFailure;
            // best effort：下次启动不再重复加载同一份坏数据。写盘失败由 store 自己记录日志。
            LayoutStateStore?.Set(state with { DockLayoutJson = null });
            return false;
        }
    }

    /// <summary>剪掉恢复快照里不在当前主区域目录中的视图 id（版本降级 / 目录变更）。</summary>
    private void PruneRestoredViewsOutsideCatalog(DockModel model)
    {
        if (_viewRegistry is null || model.Root is null) return;

        // FlattenIds 返回新列表，循环中通过 Close 改树是安全的。
        foreach (var id in WorkspaceDockLayoutBuilder.FlattenIds(model.Root))
        {
            if (!_viewRegistry.TryGet(id, out _)) model.Close(id);
        }
    }

    /// <summary>
    /// 恢复并集规则（本轮评审 HIGH）：目录里每个已注册的停靠视图，只要在恢复后的
    /// 树里缺失、且当前应可见，就加回去。**去向按类别分派**：主区域视图并入树里
    /// 第一个已存在视图所在的标签组；右栏视图并入已有的右栏标签组，一个都没有时
    /// 在根级切出一条右列（见 <see cref="PlaceMissingRightView"/>）。
    /// 树为空时成为根叶子。
    /// <para>
    /// Task 10：右栏并入同一棵树后，并集范围从“主区域”扩大到“全部停靠视图”。
    /// 只并主区域的旧规则会让 Task 9 保存的快照（只含主视图）在升级后静默吞掉右栏三项；
    /// 而把所有缺失视图都并进主标签组的旧做法，会让右栏三项变成主区的额外标签，
    /// 「主 | 右」分屏消失（评审 MEDIUM-1）。
    /// 右栏没有可见子集概念，始终视为可见；主区域仍按 <see cref="TabSpec.IsVisible"/>。
    /// 浮动视图不在快照里是 §8.3a 的既定边界，这里不把它重新并成停靠视图。
    /// </para>
    /// </summary>
    private void UnionMissingDockedViews(DockModel model, AppShellViewModel shell)
    {
        if (_viewRegistry is null) return;

        foreach (var descriptor in _viewRegistry.MenuItems())
        {
            if (descriptor.DefaultPlacement == DefaultPlacement.Floating) continue;

            var id = descriptor.ViewTypeId;
            var present = WorkspaceDockLayoutBuilder.FlattenIds(model.Root);
            if (present.Contains(id, StringComparer.Ordinal)) continue;
            if (!IsViewVisible(shell, descriptor)) continue;

            if (model.Root is null)
            {
                model.AddView(id, target: null, DockSide.Center);
                continue;
            }

            // 右栏与主区域分派方式不同：右栏必须回到「主 | 右」分屏的 Second，
            // 不能和主标签叠在一起（Task 9 的旧快照只含主视图，升级时会出现这种情况）。
            if (descriptor.Category == WorkspaceDockLayoutBuilder.RightCategory)
            {
                PlaceMissingRightView(model, present, id);
                continue;
            }

            // 只剩无法识别的节点时没有可并组的锚点；保留未知节点原样，不改写未来版本的布局。
            var target = present.FirstOrDefault(t => _viewRegistry.TryGet(t, out _));
            if (target is not null) model.MoveToTab(id, target);
        }
    }

    /// <summary>
    /// 把缺失的右栏视图放回右侧：树里已有右栏视图就并进它的标签组；
    /// 一项都没有时在**根级**切出一条右列（Second 侧），而不是并进主区标签组。
    /// </summary>
    private void PlaceMissingRightView(DockModel model, IReadOnlyList<string> present, string viewInstanceId)
    {
        var existingRight = present.FirstOrDefault(id =>
            _viewRegistry!.TryGet(id, out var descriptor)
            && descriptor is not null
            && descriptor.Category == WorkspaceDockLayoutBuilder.RightCategory);

        if (existingRight is not null)
        {
            model.MoveToTab(viewInstanceId, existingRight);
            return;
        }

        // 非空树不能用 AddView(target: null)（DockModel 要求 target）；直接替换根节点为
        // “旧树 | 右列”的水平分屏，保证右栏落在 Second 一侧。比例先取 0.5，
        // 旧像素宽度只在没有快照的默认骨架路径上生效（这种快照本身没有右栏比例）。
        model.ReplaceRoot(new DockSplit(
            DockOrientation.Horizontal, 0.5, model.Root!, new DockLeaf(viewInstanceId)));
    }

    /// <summary>右栏视图没有可见子集概念，始终可见；主区域按 TabSpec.IsVisible。</summary>
    private static bool IsViewVisible(AppShellViewModel shell, ViewDescriptor descriptor)
        => descriptor.Category == WorkspaceDockLayoutBuilder.RightCategory
           || IsMainViewVisible(shell, descriptor.ViewTypeId);

    private static bool IsMainViewVisible(AppShellViewModel shell, string viewTypeId)
        => shell.MainTabs.Any(tab =>
            string.Equals(tab.ViewTypeId, viewTypeId, StringComparison.Ordinal) && tab.IsVisible);

    /// <summary>启动兜底：主区域没有任何激活视图时，激活第一个可见的主视图。</summary>
    private void EnsureMainViewActivated()
    {
        if (DataContext is not AppShellViewModel shell || MainDock.Layout is null) return;
        if (MainDock.Layout.Descendents().OfType<LayoutAnchorable>().Any(a => a.IsActive)) return;

        var firstVisible = FirstVisibleMainViewId(shell);
        if (firstVisible is not null) ActivateMainView(firstVisible);
    }

    /// <summary>
    /// Task 10：右栏的启动兜底。旧右栏 TabControl 会把 SelectedIndex 指向的视图实例化，
    /// 换壳后骨架只建空锚点——不点亮的话右栏是一块空白。这里激活持久化的右侧选中项。
    /// </summary>
    private void EnsureRightViewActivated()
    {
        if (DataContext is not AppShellViewModel shell) return;

        var index = shell.SelectedRightTabIndex;
        if (index < 0 || index >= shell.RightTabs.Count) return;
        ActivateMainView(shell.RightTabs[index].ViewTypeId);
    }

    /// <summary>P2-6: capture the current layout and persist it. Silent
    /// no-op when the store is null or the DataContext is not a real
    /// <see cref="AppShellViewModel"/>.</summary>
    private void SaveLayout()
    {
        if (LayoutStateStore is null || DataContext is not AppShellViewModel shell) return;

        // §5.3：承载库当前树才是运行时真相，_dockModel 只是启动时的快照。
        // 保存前必须回写，否则用户的拖动/重排会在重启后消失（评审 A5，静默数据丢失）。
        if (DockHost is AvalonDockWorkspaceHost avalon)
        {
            _dockModel = AvalonDockLayoutSnapshot.Capture(avalon.Manager);
        }

        LayoutStateStore.Set(new LayoutStateDto(
            // Task 10：右栏宽度不再是独立的 Grid 列，改为从停靠树的分隔比例换算。
            // 读不出比例时保留上一次的值，绝不写 0（评审 B2）。
            RightPanelWidth: ResolveRightPanelWidth(),
            SelectedMainTabIndex: shell.SelectedMainTabIndex,
            SelectedRightTabIndex: shell.SelectedRightTabIndex,
            CompactTables: shell.IsCompactTables,
            VisibleMainTabs: shell.PersistedVisibleMainTabs(),
            DockLayoutJson: _dockModel?.Serialize()));
    }

    /// <summary>旧右栏宽度字段的默认值（旧 XAML 的列宽 300px）。</summary>
    private const double DefaultRightPanelPixelWidth = 300;

    /// <summary>
    /// 从当前停靠树换算旧右栏宽度字段（§8.4 迁移输入）。找不到“主区域 | 右栏”
    /// 分屏时沿用上次持久化的值——这个字段不允许退化为 0。
    /// </summary>
    private double ResolveRightPanelWidth()
    {
        if (_viewRegistry is not null
            && LegacyLayoutMigration.TryGetRightPanelRatio(_dockModel?.Root, _viewRegistry, out var ratio)
            && ratio > 0)
        {
            var totalWidth = DockTotalWidth();
            if (totalWidth > 0) return ratio * totalWidth;
        }

        var previous = LayoutStateStore?.Get()?.RightPanelWidth ?? DefaultRightPanelPixelWidth;
        return previous > 0 && double.IsFinite(previous) ? previous : DefaultRightPanelPixelWidth;
    }

    /// <summary>停靠树可用于像素/比例换算的宽度（像素）。窗口尚未布局时退回窗口宽度。</summary>
    private double DockTotalWidth()
    {
        var actual = MainDock.ActualWidth;
        if (actual > 0 && double.IsFinite(actual)) return actual;

        return Width > 0 && double.IsFinite(Width) ? Width : 1280;
    }

    /// <summary>P2-6 测试挂钩：从测试代码注入布局（真实操作由用户拖分隔条 / 切 tab 完成，
    /// 本方法让 STA 测试直接驱动保存路径）。
    /// Visible to PeakCan.Host.App.Tests via InternalsVisibleTo.</summary>
    internal void TestSetLayout(double rightPanelWidth, int mainTab, int rightTab)
    {
        ApplyRightPanelWidthToLiveTree(rightPanelWidth);
        if (DataContext is AppShellViewModel shell)
        {
            shell.SelectedMainTabIndex = mainTab;
            shell.SelectedRightTabIndex = rightTab;
        }
    }

    /// <summary>
    /// 把像素宽度写进真实树的“主区域 | 右栏”分屏（星号权重）。
    /// <para>
    /// <paramref name="rightPanelWidth"/> 换算出的 <c>ratio</c> 是**右栏占比**；
    /// AvalonDock 的分屏约定是 First 取主区比例、Second 取右栏比例，因此
    /// <c>Children[1] = ratio</c>、<c>Children[0] = 1 - ratio</c>。
    /// 必须与 <see cref="AvalonDockWorkspaceHost.SetProportion"/> 保持同一约定。
    /// </para>
    /// </summary>
    private void ApplyRightPanelWidthToLiveTree(double rightPanelWidth)
    {
        var split = FindHorizontalSplit(MainDock.Layout?.RootPanel);
        if (split is null) return;

        var ratio = LegacyLayoutMigration.RightPanelWidthToRatio(rightPanelWidth, DockTotalWidth());
        SetPanelProportion(split.Children[0], 1 - ratio);
        SetPanelProportion(split.Children[1], ratio);
    }

    /// <summary>找到承载主/右分屏的水平面板：ApplyModel 会在最外层再包一个单子面板，跳过它。</summary>
    private static LayoutPanel? FindHorizontalSplit(ILayoutElement? node)
    {
        if (node is LayoutPanel { Orientation: Orientation.Horizontal } panel
            && panel.Children.Count == 2)
        {
            return panel;
        }

        if (node is ILayoutContainer container)
        {
            foreach (var child in container.Children)
            {
                if (FindHorizontalSplit(child) is { } found) return found;
            }
        }

        return null;
    }

    /// <summary>
    /// AvalonDock 用 DockWidth 星号权重表达分隔比例（与宿主 ApplyModel 同口径）。
    /// <para>
    /// 约定交叉引用：宿主侧是 <see cref="AvalonDockWorkspaceHost.SetProportion"/>——
    /// <c>DockSplit.Ratio</c> 始终是 First（主区/左侧）占比，Second 取 <c>1 - Ratio</c>。
    /// 两处复制这份换算是因为 AppShell 是 UI 组合根（spec §4.2 允许引用承载库）；
    /// 任何一侧改约定都必须同步另一侧，否则读写方向会互相抵消。
    /// </para>
    /// </summary>
    private static void SetPanelProportion(ILayoutElement element, double star)
    {
        var length = new GridLength(star, GridUnitType.Star);
        switch (element)
        {
            case LayoutPanel panel:
                panel.DockWidth = length;
                return;
            case LayoutAnchorablePane pane:
                pane.DockWidth = length;
                return;
            default:
                throw new InvalidOperationException(
                    $"layout element '{element.GetType().Name}' is not positionable; cannot apply split ratio");
        }
    }

    /// <summary>
    /// Task 8：用视图目录建停靠骨架，并把控制器、宿主的 <c>Attach</c>/<c>Activate</c> 接上。
    /// <para>
    /// 顺序固定为「建骨架 → ApplyModel → 激活首个视图」：骨架先于任何视图存在，
    /// <see cref="AvalonDockWorkspaceHost.Attach"/> 才能把内容填进原空锚点而不是新建窗格。
    /// </para>
    /// </summary>
    private void InitializeDockShell()
    {
        if (DataContext is not AppShellViewModel shell) return;

        // Task 10：右栏已并入同一棵树，目录不再按 category 过滤——整份目录就是这棵树的骨架。
        // TestViewRegistry 只给测试用（注入必失败的工厂验证 §5.2 占位）；生产为 null。
        _viewRegistry = TestViewRegistry ?? WorkspaceViewCatalog.Build(shell);

        var host = new AvalonDockWorkspaceHost(MainDock);
        DockHost = host;
        _viewController = new WorkspaceViewController(
            _viewRegistry, host, ResolveClosePolicy, DomainStopForClose);

        // 2b：共享上下文与双向定位的接线点。VM 不认识 context，适配器在这里订阅。
        _workspaceContext = new WorkspaceContext();
        _tracePublisher = new TraceSelectionPublisher(
            _workspaceContext, shell.TraceViewModel, _sourceIdProvider, "trace");
        _signalPublisher = new SignalSelectionPublisher(
            _workspaceContext, shell.SignalViewModel, _sourceIdProvider, "signal.data");
        _evidenceLocator = new EvidenceLocator(
            _workspaceContext, shell.TraceViewModel, shell.SignalViewModel);

        // 实例移除 → 发布者 Dispose。挂在控制器的移除事件上，不挂 Loaded/Unloaded。
        _viewController.ViewInstanceRemoved += OnViewInstanceRemoved;

        // 连接/断开时起停会话，sourceId 与连接同生命周期。会话结束时把旧 id
        // 标成 unresolved——这是 §9.1#12 在产品里唯一的触发点。
        shell.AttachEvidenceSourceIdProvider(
            _sourceIdProvider,
            endedSourceId => _workspaceContext?.MarkUnresolved(endedSourceId));

        // §5.2：先建骨架，再解析首个视图，Materialize，最后激活。
        _dockModel = WorkspaceDockLayoutBuilder.Build(_viewRegistry);
        // §8.4：旧右栏像素宽度 → 默认骨架的分隔比例（有停靠快照时稍后会被快照替换）。
        ApplyLegacyRightPanelWidth(_dockModel);
        host.ApplyModel(_dockModel);
        // 标题 / 隐藏项 / 脏标记桥 / 激活订阅。恢复流程若替换骨架，会再走一遍这里。
        WireDockSkeleton(shell);
        SubscribeMainTabSelection(shell);
        SubscribeMainTabVisibility(shell);
        // §3.7：VM 发激活意图，壳执行。多目标命令（ShowSignals）需要打开两个视图，
        // 单靠 SelectedRightTabIndex 只能激活一个。
        SubscribeViewActivation(shell);
        // 首次激活留给 RestoreLayout 之后的 EnsureMainViewActivated：恢复停靠树必须
        // 在“还没有任何视图被 Attach”时进行，否则 ApplyModel 会拒绝重建骨架。
    }

    /// <summary>
    /// 2b：视图被移除后释放它的发布者。当前 trace / signal.data 都是单例视图，
    /// 移除即整个工作台不再有该来源；多实例（2c）改为按 viewInstanceId 分派。
    /// </summary>
    private void OnViewInstanceRemoved(string viewInstanceId)
    {
        switch (viewInstanceId)
        {
            case "trace":
                _tracePublisher?.Dispose();
                _tracePublisher = null;
                break;
            case "signal.data":
                _signalPublisher?.Dispose();
                _signalPublisher = null;
                break;
        }
    }

    /// <summary>
    /// §8.4：把旧 <c>layout.json</c> 的右栏像素宽度换算成默认骨架的分隔比例。
    /// 只在目录默认骨架上调用；存档里的停靠快照有自己的比例，那是用户最后一次拖动的
    /// 真相，不能被旧字段覆盖。
    /// </summary>
    private void ApplyLegacyRightPanelWidth(DockModel model)
    {
        if (_viewRegistry is null) return;

        var savedWidth = LayoutStateStore?.Get()?.RightPanelWidth ?? DefaultRightPanelPixelWidth;
        if (!double.IsFinite(savedWidth)) return;

        var ratio = LegacyLayoutMigration.RightPanelWidthToRatio(savedWidth, DockTotalWidth());
        if (!LegacyLayoutMigration.ApplyRightPanelRatio(model, _viewRegistry, ratio))
        {
            // 默认骨架理论上一定有“主 | 右”分屏；映射失败说明目录/骨架形状变了。
            // 保留默认比例但显式留痕，不要让旧宽度静默丢失（评审 LOW-6）。
            Log.Warning(
                "Legacy right-panel width could not be mapped onto the default dock skeleton " +
                "(savedWidth={SavedWidth}, rightRatio={RightRatio}); default split retained",
                savedWidth, ratio);
        }
    }

    /// <summary>
    /// 把当前 <see cref="MainDock"/> 树接到上层状态上。每次 ApplyModel 重建骨架后都必须
    /// 重跑：旧 anchorable 已被丢弃，标题与事件订阅不会自动迁移。
    /// 运行时重新挂载的视图（隐藏后再次显示）也要重跑，才能补上标题/脏标记/激活订阅。
    /// </summary>
    private void WireDockSkeleton(AppShellViewModel shell)
    {
        ApplySkeletonTitles();
        // 评审 HIGH-2：持久化隐藏的主标签不能复活——直接从骨架里摘掉对应 anchorable。
        // 恢复快照也可能包含隐藏项，所以这里每次都执行。
        OmitHiddenMainTabs(shell);
        // 脏标记桥接在激活之前建立，恢复草稿的脚本在首次激活前就能显示圆点。
        _dirtyBridge?.Detach();
        _dirtyBridge = new AnchorableDirtyBridge(MainDock, shell.MainTabs);
        SubscribeSkeletonActivation();
    }

    /// <summary>
    /// 首个「可见且登记在主停靠树里」的视图。隐藏项不能作为启动激活目标，
    /// 否则会为它新建一个窗格（骨架已被摘掉），隐藏标签又冒出来。
    /// </summary>
    private string? FirstVisibleMainViewId(AppShellViewModel shell)
    {
        for (var i = 0; i < shell.MainTabs.Count; i++)
        {
            var tab = shell.MainTabs[i];
            if (!tab.IsVisible) continue;
            if (_viewRegistry?.TryGet(tab.ViewTypeId, out _) == true) return tab.ViewTypeId;
        }

        return null;
    }

    /// <summary>
    /// 从骨架里移除已隐藏（持久化偏好）的主标签 anchorable。停靠库的 <c>Hide()</c>
    /// 是收进自动隐藏区，仍会留下一个标签条；这里要的是“用户看不到”，因此直接摘除。
    /// 会话中重新显示由 Task 10 的可见性桥接负责（<see cref="OnMainTabVisibilityChanged"/>）。
    /// </summary>
    private void OmitHiddenMainTabs(AppShellViewModel shell)
    {
        foreach (var tab in shell.MainTabs)
        {
            if (!tab.IsVisible) RemoveSkeletonAnchorable(tab.ViewTypeId);
        }
    }

    /// <summary>
    /// 从停靠树中摘掉某个视图的空骨架 anchorable；窗格因此变空时一并移除。
    /// <para>
    /// <paramref name="rememberSlot"/> 为 true 时记录原窗格/索引/anchorable 对象，
    /// 供 <see cref="RestoreSkeletonSlot"/> 原位插回。只在**运行时隐藏**时记录：
    /// 启动期摘除后骨架可能被存档快照整体替换，旧窗格引用会失效。
    /// </para>
    /// </summary>
    private void RemoveSkeletonAnchorable(string viewInstanceId, bool rememberSlot = false)
    {
        var anchorable = FindAnchorable(viewInstanceId);
        if (anchorable?.Parent is not LayoutAnchorablePane pane) return;

        var index = -1;
        for (var i = 0; i < pane.ChildrenCount; i++)
        {
            if (ReferenceEquals(pane.Children[i], anchorable))
            {
                index = i;
                break;
            }
        }

        pane.RemoveChild(anchorable);
        if (pane.ChildrenCount == 0 && pane.Parent is { } parentPane)
        {
            parentPane.RemoveChild(pane);
            // 窗格已随空移除，原位置不再可复用；显示时会由宿主新建窗格。
            return;
        }

        if (rememberSlot && index >= 0)
            _skeletonSlots[viewInstanceId] = new SkeletonSlot(pane, index, anchorable);
    }

    /// <summary>
    /// 把之前摘掉的空骨架插回原窗格原索引（MEDIUM-2）。复用同一个 anchorable 对象，
    /// 因此库守卫（<c>CanClose/CanHide/Closing</c>）与标题都原样保留，
    /// 随后的 <see cref="WorkspaceViewController.Materialize"/> 会就地填充内容。
    /// </summary>
    private bool RestoreSkeletonSlot(string viewInstanceId)
    {
        if (!_skeletonSlots.Remove(viewInstanceId, out var slot)) return false;
        if (slot.Pane.Parent is null) return false; // 窗格已被空回收，无法原位恢复
        if (FindAnchorable(viewInstanceId) is not null) return true;

        var index = Math.Clamp(slot.Index, 0, slot.Pane.ChildrenCount);
        slot.Pane.InsertChildAt(index, slot.Anchorable);
        return true;
    }

    /// <summary>按视图实例 id 找到骨架 anchorable；找不到返回 null。</summary>
    private LayoutAnchorable? FindAnchorable(string viewInstanceId)
    {
        if (MainDock.Layout is null) return null;

        foreach (var anchorable in MainDock.Layout.Descendents().OfType<LayoutAnchorable>())
        {
            if (string.Equals(anchorable.ContentId, viewInstanceId, StringComparison.Ordinal))
                return anchorable;
        }

        return null;
    }

    /// <summary>
    /// 在停靠骨架建立前恢复持久化的主标签可见子集（评审 HIGH-2）。没有存档/没有
    /// LayoutStateStore 时保持默认全可见。RestoreLayout 稍后会再次恢复（幂等）。
    /// </summary>
    private void ApplyPersistedVisibility()
    {
        if (DataContext is not AppShellViewModel shell) return;
        var state = LayoutStateStore?.Get();
        if (state is null) return;

        shell.RestoreVisibleMainTabs(state.VisibleMainTabs);
    }

    /// <summary>
    /// 骨架 anchorable 只带实例 id；标题用目录里的显示名（与旧 TabControl 的 Header 一致）。
    /// 标题模板本身由 AppShell.xaml 的 <c>AnchorableHeaderTemplate</c> 提供。
    /// </summary>
    private void ApplySkeletonTitles()
    {
        if (MainDock.Layout is null || _viewRegistry is null) return;

        foreach (var anchorable in MainDock.Layout.Descendents().OfType<LayoutAnchorable>())
        {
            if (anchorable.ContentId is { Length: > 0 } id
                && _viewRegistry.TryGet(id, out var descriptor)
                && descriptor is not null)
            {
                anchorable.Title = descriptor.Title;
            }
        }
    }

    /// <summary>
    /// Ctrl+1..5 / Ctrl+Shift+1..3 与菜单导航只改 VM 的选中索引；换壳后这些索引不再有
    /// TabControl 承接，这里把它们转成停靠树的激活调用。
    /// </summary>
    private void SubscribeMainTabSelection(AppShellViewModel shell)
    {
        // 幂等：若将来 InitializeDockShell 在骨架重建时被重入，重复订阅会让
        // 一次索引变化触发两次 ActivateMainView。
        shell.PropertyChanged -= OnShellPropertyChanged;
        shell.PropertyChanged += OnShellPropertyChanged;
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not AppShellViewModel shell) return;

        if (e.PropertyName == nameof(AppShellViewModel.SelectedMainTabIndex))
        {
            var index = shell.SelectedMainTabIndex;
            if (index < 0 || index >= shell.MainTabs.Count) return;
            ActivateMainView(shell.MainTabs[index].ViewTypeId);
            return;
        }

        // Task 10：右栏 TabControl 已删除，ShowSend/ShowSignals/ShowStats 与恢复的
        // 右侧选中项都必须改由停靠树承接，否则快捷键会静默变成空操作。
        if (e.PropertyName == nameof(AppShellViewModel.SelectedRightTabIndex))
        {
            var index = shell.SelectedRightTabIndex;
            if (index < 0 || index >= shell.RightTabs.Count) return;
            ActivateMainView(shell.RightTabs[index].ViewTypeId);
        }
    }

    /// <summary>Task 10：订阅 VM 的可见性桥接——实时隐藏/唤回主标签时折叠/恢复停靠视图。</summary>
    private void SubscribeMainTabVisibility(AppShellViewModel shell)
    {
        shell.MainTabVisibilityChanged -= OnMainTabVisibilityChanged;
        shell.MainTabVisibilityChanged += OnMainTabVisibilityChanged;
    }

    private void OnMainTabVisibilityChanged(string viewTypeId, bool visible)
    {
        if (_viewController is null) return;

        if (visible)
        {
            // MEDIUM-2：先把上次摘掉的空骨架原位插回，Materialize/Attach 才能就地填充，
            // 而不是在根面板新建窗格（那样停靠位置就丢了）。
            RestoreSkeletonSlot(viewTypeId);

            try
            {
                // 与旧菜单一致：重新勾选只恢复可见，不抢当前焦点，所以走 Materialize
                // （Hidden → Show；NotCreated → 创建并挂载）而不是 Activate。
                _viewController.Materialize(viewTypeId);
            }
            catch (Exception ex)
            {
                ReportActivationFailure(viewTypeId, ex);
                return;
            }

            // 重新挂载的视图不在原骨架里：补标题、脏标记桥与激活订阅。
            if (DataContext is AppShellViewModel shell) WireDockSkeleton(shell);
            return;
        }

        switch (_viewController.StateOf(viewTypeId))
        {
            case ViewInstanceState.Visible:
                // §5.4 Hide：折叠到自动隐藏区，保留实例与后台任务。
                try
                {
                    _viewController.SetVisible(viewTypeId, visible: false);
                }
                catch (Exception ex)
                {
                    // 承载树折叠失败不能静默吞掉：实例仍在，但用户以为已隐藏。
                    ReportActivationFailure(viewTypeId, ex);
                }
                return;
            case ViewInstanceState.Hidden:
            case ViewInstanceState.Removed:
                return;
            default:
                // NotCreated/Failed：没有实例可折叠，但空的骨架标签仍在树里。
                // 直接摘掉（否则菜单显示“已隐藏”、标签却还看得见），并记住原位置，
                // 重新显示时由 RestoreSkeletonSlot 放回原处（MEDIUM-2）。
                RemoveSkeletonAnchorable(viewTypeId, rememberSlot: true);
                return;
        }
    }

    /// <summary>
    /// 反向同步：用户直接点停靠标签时，AvalonDock 只改 anchorable 的 <c>IsActive</c>，
    /// 不会经过 VM 的选中索引。写回后，快捷键的「当前页」判断与 layout.json 的持久化
    /// 才与用户看到的一致。运行时会重新挂载视图（隐藏后唤回），所以订阅必须幂等。
    /// </summary>
    private void SubscribeSkeletonActivation()
    {
        if (MainDock.Layout is null) return;

        foreach (var anchorable in MainDock.Layout.Descendents().OfType<LayoutAnchorable>())
        {
            anchorable.IsActiveChanged -= OnAnchorableIsActiveChanged;
            anchorable.IsActiveChanged += OnAnchorableIsActiveChanged;
            // 2a：空骨架锚点（Content=null）被点击时，AvalonDock **只发 IsSelectedChanged**，
            // IsActive 不会变真（库拒绝激活空内容），IsActiveChanged 因此永远不触发。
            // 这是所有标签的可靠入口，见 OnAnchorableIsSelectedChanged 的说明。
            anchorable.IsSelectedChanged -= OnAnchorableIsSelectedChanged;
            anchorable.IsSelectedChanged += OnAnchorableIsSelectedChanged;
        }
    }

    /// <summary>
    /// 用户点标签时补齐内容。这是**所有**停靠标签真正可靠的入口。
    /// <para>
    /// 为什么不能只靠 <see cref="OnAnchorableIsActiveChanged"/>：骨架锚点初始 <c>Content = null</c>，
    /// AvalonDock 对空内容拒绝激活——点标签时 <c>IsActive</c> 保持 false，`IsActiveChanged`
    /// 根本不触发。而靠「回写选中索引 → 索引变化 → 激活」那条路也不可靠：索引可能本来就是
    /// 目标值（默认选中项），赋值同值不发 <c>PropertyChanged</c>。
    /// </para>
    /// <para>
    /// 这里同时做两件事：先补齐内容（Materialize），再回写选中索引（让菜单/快捷键/持久化
    /// 与用户看到的一致）。两步都是幂等的。
    /// </para>
    /// </summary>
    private void OnAnchorableIsSelectedChanged(object? sender, EventArgs e)
    {
        if (sender is not LayoutAnchorable { IsSelected: true, ContentId: { Length: > 0 } id }) return;
        if (DataContext is not AppShellViewModel shell) return;
        if (_viewController is null || _viewRegistry is null) return;
        if (!_viewRegistry.TryGet(id, out _)) return;

        // 内容缺失就补上。已在 Visible 的视图这一步是空操作。
        ActivateMainView(id);

        // 回写选中索引：主标签优先，其次右栏。都不在序列里（如 signal.graphics）则不写。
        if (TryResolveMainTabIndexForActivation(shell, id, out var mainIndex))
        {
            if (shell.SelectedMainTabIndex != mainIndex) shell.SelectedMainTabIndex = mainIndex;
            return;
        }

        for (var i = 0; i < shell.RightTabs.Count; i++)
        {
            if (!string.Equals(shell.RightTabs[i].ViewTypeId, id, StringComparison.Ordinal)) continue;
            if (shell.SelectedRightTabIndex != i) shell.SelectedRightTabIndex = i;
            return;
        }
    }

    private void OnAnchorableIsActiveChanged(object? sender, EventArgs e)
    {
        // 只认「被激活」的锚点：切换标签时旧标签也会收到 IsActive=false。
        if (sender is not LayoutAnchorable { IsActive: true, ContentId: { Length: > 0 } id }) return;
        if (DataContext is not AppShellViewModel shell) return;

        if (TryResolveMainTabIndexForActivation(shell, id, out var index))
        {
            // 同一个值不再赋值：避免与正向桥接互相触发（赋值相同值本来也不会发事件）。
            if (shell.SelectedMainTabIndex != index) shell.SelectedMainTabIndex = index;
            return;
        }

        // Task 10：右栏视图也在同一棵树里，点它的标签同样要回写右侧选中索引。
        // 右栏没有可见子集概念，不需要可见性过滤。
        for (var i = 0; i < shell.RightTabs.Count; i++)
        {
            if (!string.Equals(shell.RightTabs[i].ViewTypeId, id, StringComparison.Ordinal)) continue;

            if (shell.SelectedRightTabIndex != i) shell.SelectedRightTabIndex = i;
            return;
        }

        // 2a：目录里注册、但不在 MainTabs/RightTabs 序列中的视图（如 signal.graphics）。
        // 骨架给它建的是 Content=null 的空锚点，靠下标回写间接 Materialize 的那条路对
        // 它不存在——不在这里显式激活，用户点标签只会得到一整页空白。
        // 注意：_viewController.Activate 对 Visible 状态是幂等的，不会重复建视图。
        if (_viewRegistry?.TryGet(id, out _) == true)
        {
            ActivateMainView(id);
        }
    }

    /// <summary>
    /// 把「某个主视图被锚点激活」解析成主标签下标。隐藏的主标签**返回 false**：
    /// 自动隐藏条里的 anchorable 被点击时也会走到这里，回写隐藏下标会让 VM 兜底跳回
    /// 首个可见页并刷状态栏，停靠树与菜单各说各话（评审 MEDIUM-3）。
    /// </summary>
    internal static bool TryResolveMainTabIndexForActivation(
        AppShellViewModel shell, string viewTypeId, out int index)
    {
        ArgumentNullException.ThrowIfNull(shell);

        for (var i = 0; i < shell.MainTabs.Count; i++)
        {
            if (!string.Equals(shell.MainTabs[i].ViewTypeId, viewTypeId, StringComparison.Ordinal))
                continue;

            if (!shell.MainTabs[i].IsVisible)
            {
                index = -1;
                return false;
            }

            index = i;
            return true;
        }

        index = -1;
        return false;
    }

    /// <summary>
    /// §3.7：订阅 VM 的视图激活意图。复合命令（<c>ShowSignals</c>）要打开多个视图，
    /// 而 <see cref="OnShellPropertyChanged"/> 只跟 <c>SelectedRightTabIndex</c> 的单值变化。
    /// 幂等（先 <c>-=</c> 再 <c>+=</c>）：与 <see cref="SubscribeMainTabSelection"/> 同款。
    /// </summary>
    private void SubscribeViewActivation(AppShellViewModel shell)
    {
        shell.ViewActivated -= OnViewActivated;
        shell.ViewActivated += OnViewActivated;
    }

    /// <summary>
    /// 接收 VM 的激活意图并落到停靠壳。与 <see cref="OnShellPropertyChanged"/> 的区别：
    /// 这里按 <b>viewTypeId</b> 激活，调用方已经解析好 ID，不再查 Tab 下标。
    /// </summary>
    private void OnViewActivated(string viewTypeId) => ActivateMainView(viewTypeId);

    /// <summary>激活停靠树里的视图（主区域与右栏共用同一条路径）。</summary>
    private void ActivateMainView(string viewTypeId)
    {
        if (_viewController is null || _viewRegistry is null || DockHost is null) return;
        if (!_viewRegistry.TryGet(viewTypeId, out _)) return;

        try
        {
            _viewController.Activate(viewTypeId);
        }
        catch (Exception ex)
        {
            // 视图构造失败（如 WebView2 运行时缺失）不能让主窗口打不开。
            // 旧 TabControl 路径里这类异常由绑定引擎吞掉、只留下空标签；换壳后
            // 这里是显式调用，必须自己接住并**上报**：构造失败时控制器已记为 Failed
            // （下次激活会重试）；而 _host.Activate 抛异常时控制器**不改状态**（仍
            // Visible、真实视图仍挂载），ReportActivationFailure 不写占位——见其实现。
            ReportActivationFailure(viewTypeId, ex);
            return;
        }
    }

    internal void ReportActivationFailure(string viewTypeId, Exception ex)
    {
        // 状态栏与占位都会被下一次交互覆盖/替换，事后再无痕迹。视图加载失败是
        // 生产事故（WebView2 缺失、XAML 资源丢失…），必须留下可检索的完整堆栈。
        Log.Error(ex, "Workspace view '{ViewTypeId}' failed to activate", viewTypeId);

        if (DataContext is not AppShellViewModel shell) return;

        var title = _viewRegistry is not null
                    && _viewRegistry.TryGet(viewTypeId, out var descriptor)
                    && descriptor is not null
            ? descriptor.Title
            : viewTypeId;

        shell.StatusMessage = $"视图「{title}」加载失败：{ex.Message}";

        // 只有「实例没建出来」才用占位替换内容。Activate/SetVisible 失败时控制器仍是
        // Visible、真实视图仍挂在宿主里，此时替换内容会把好视图永久换成占位
        // （Materialize 对 Visible 直接返回，再也不会恢复）。
        var failed = _viewController?.StateOf(viewTypeId) == ViewInstanceState.Failed;
        if (!failed) return;

        // §5.2：失败必须在**原位置**可见，而不是只留一条会被下一次激活覆盖的状态栏消息。
        // 占位是临时内容：下次 Activate 走 Failed → 重试路径时，宿主识别
        // ViewFailurePlaceholderTag 并复用同一个骨架锚点，用真实内容替换它。
        // 不动状态机（控制器已记 Failed），也不新建 View 类型。
        var anchorable = FindAnchorable(viewTypeId);
        if (anchorable is null) return;

        var reason = _viewController?.FailureReasonOf(viewTypeId) ?? ex.Message;
        anchorable.Content = new TextBlock
        {
            Text = $"视图加载失败：{reason}\n下次切换到本视图时会重试。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(8),
            Foreground = TryFindResource("Error") as Brush ?? Brushes.Red,
            Tag = AvalonDockWorkspaceHost.ViewFailurePlaceholderTag,
        };
    }

    /// <summary>
    /// §5.4 关闭策略解析。<b>本批临时放在组合根</b>：本批没有 UI 关闭入口，
    /// 先把「去向 + 修饰」接进控制器；批次 2 随 UI 关闭入口一起搬进
    /// <see cref="ViewDescriptor"/>（§4.1 的目录职责），届时撤掉这个 switch。
    /// 新增视图必须同时改这里，否则会静默落到默认 <c>Hide</c>。
    /// </summary>
    private static ViewClosePolicy ResolveClosePolicy(string viewInstanceId) => viewInstanceId switch
    {
        // §5.4 典型组合：Trace 隐藏；Replay/Script 移除且停领域任务并确认。
        "trace" => ViewClosePolicy.Hide(),
        "replay" => ViewClosePolicy.RemoveWithStopAndConfirm(),
        "script" => ViewClosePolicy.RemoveWithStopAndConfirm(),
        _ => ViewClosePolicy.Hide(),
    };

    private static void DomainStopForClose()
    {
        // 本批没有需要在此停止的领域任务（Bench/HIL 尚未迁入），也没有 UI 关闭入口。
        // **占位实现，不具备按视图分派能力**：签名是无参 Action，只能全局停止；
        // 批次 2 接 UI 关闭入口时改为按视图分派（Replay/Bench/UDS 各自的停止规则）。
    }

    private void OnExit(object sender, RoutedEventArgs e) => Close();
}

/// <summary>
/// 停靠标签的「未保存」标记（附加属性）。挂在 <c>LayoutAnchorable</c> 上而不是视图上：
/// 视图是懒创建的，恢复草稿的脚本在首次激活前没有视图，圆点仍必须显示。
/// <para>
/// XAML 侧的绑定路径是 <c>(local:AnchorableDirtyState.IsDirty)</c>，DataContext 是
/// anchorable 本身（GenericTheme 的标签头模板以 LayoutAnchorable 为内容）。
/// </para>
/// </summary>
public static class AnchorableDirtyState
{
    public static readonly DependencyProperty IsDirtyProperty = DependencyProperty.RegisterAttached(
        "IsDirty", typeof(bool), typeof(AnchorableDirtyState), new PropertyMetadata(false));

    public static bool GetIsDirty(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);
        return (bool)element.GetValue(IsDirtyProperty);
    }

    public static void SetIsDirty(DependencyObject element, bool value)
    {
        ArgumentNullException.ThrowIfNull(element);
        element.SetValue(IsDirtyProperty, value);
    }
}

/// <summary>
/// 把主标签的 <see cref="TabSpec.IsDirty"/> 桥接到对应骨架 anchorable 的
/// <see cref="AnchorableDirtyState.IsDirty"/> 上（评审 HIGH-1）。
/// <para>
/// 只按 <c>ViewTypeId == ContentId</c> 找锚点，不触碰视图工厂——因此恢复草稿的脚本
/// 即使从未激活过，圆点也能显示。标签集合与停靠骨架在窗口生命周期内固定；
/// <see cref="Detach"/> 供测试显式退订。
/// </para>
/// </summary>
internal sealed class AnchorableDirtyBridge
{
    private readonly DockingManager _manager;
    private readonly List<TabSpec> _tabs = new();

    public AnchorableDirtyBridge(DockingManager manager, IEnumerable<TabSpec> tabs)
    {
        _manager = manager ?? throw new ArgumentNullException(nameof(manager));
        ArgumentNullException.ThrowIfNull(tabs);

        foreach (var tab in tabs)
        {
            tab.PropertyChanged += OnTabPropertyChanged;
            _tabs.Add(tab);
            Sync(tab);
        }
    }

    /// <summary>退订所有标签（窗口生命周期内不需要；测试用）。</summary>
    public void Detach()
    {
        foreach (var tab in _tabs)
            tab.PropertyChanged -= OnTabPropertyChanged;
    }

    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 只关心脏状态；脚本编辑器每敲一个字都会发 ScriptText，不必跟着写锚点。
        if (e.PropertyName != nameof(TabSpec.IsDirty)) return;
        if (sender is TabSpec tab) Sync(tab);
    }

    private void Sync(TabSpec tab)
    {
        var anchorable = FindAnchorable(tab.ViewTypeId);
        if (anchorable is not null)
            AnchorableDirtyState.SetIsDirty(anchorable, tab.IsDirty);
    }

    private LayoutAnchorable? FindAnchorable(string viewTypeId)
    {
        if (_manager.Layout is null) return null;

        foreach (var anchorable in _manager.Layout.Descendents().OfType<LayoutAnchorable>())
        {
            if (string.Equals(anchorable.ContentId, viewTypeId, StringComparison.Ordinal))
                return anchorable;
        }

        return null;
    }
}