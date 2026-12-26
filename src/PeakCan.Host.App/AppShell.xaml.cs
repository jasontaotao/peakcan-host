using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AvalonDock;
using AvalonDock.Layout;
using Serilog;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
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
public partial class AppShell : Window, IDisposable, IViewPresenter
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

    /// <summary>2c：多实例目录工厂。null 时目录退回只服务主实例的退化工厂。</summary>
    public Services.Trace.TraceInstanceFactory? TraceInstanceFactory { get; set; }

    /// <summary>
    /// 4e-1：单例 AI 对话 VM。生产组合根注入；null 时目录里没有 <c>ai</c> 视图
    /// （既有测试的 Build 调用点不关心 AI，见子 spec §3.4）。
    /// </summary>
    public AiConversationViewModel? AiConversationViewModel { get; set; }

    /// <summary>
    /// 4e-1：单例工具上下文。TraceViewer 窗口创建时把自己注册成它的宿主。
    /// </summary>
    public Services.ChatTools.TraceChatToolContext? ChatToolContext { get; set; }

    /// <summary>
    /// 4e-3：离线日志分析 VM。证据链接的「回到事务」要调它的
    /// <c>TrySelectTransaction</c>；由组合根属性注入（与
    /// <see cref="AiConversationViewModel"/> 同款）。同时把本窗口回设成它的
    /// <c>Presenter</c>——presenter 不能进它的 ctor（会形成构造循环）。
    /// </summary>
    public UdsLogAnalysisViewModel? UdsLogAnalysis { get; set; }

    /// <summary>2c：扇出中枢。移除实例时要在这里注销。</summary>
    public Services.Trace.TraceInstanceHub? TraceInstanceHub { get; set; }

    /// <summary>
    /// 3b：全局测量协调器。由 DI 工厂注入；null 表示生产组合根漏接线。
    /// 用 <c>{ get; set; }</c> 是因为工厂用对象初始化器赋值。
    /// </summary>
    public Services.Measurement.GlobalMeasurementCoordinator? MeasurementCoordinator { get; set; }

    // Task 8：停靠树的三件套。视图创建一律走控制器（工厂不幂等，直接调工厂会建出
    // 两个 TraceView）；_dockModel 只是初始骨架，Task 9 会在保存前用真实树回写。
    private WorkspaceViewController? _viewController;
    private WorkspaceViewRegistry? _viewRegistry;
    private DockModel? _dockModel;
    private AnchorableDirtyBridge? _dirtyBridge;

    // 运行时隐藏“尚未创建”的视图时，摘掉的空骨架与原位置。重新显示时先原位插回，
    // 再走 Materialize；否则宿主只能新建根级窗格，停靠位置丢失（评审 MEDIUM-2）。
    private readonly Dictionary<string, SkeletonSlot> _skeletonSlots = new(StringComparer.Ordinal);

    // 恢复期间被 TryActivateMainView 拒绝的候选（按解析后的实例 ID 记录）：
    // Failed 骨架、Activate 抛错、工厂失败都进这里，避免同一轮恢复反复重试同一条死路。
    private readonly HashSet<string> _rejectedMainViewsThisRestore = new(StringComparer.Ordinal);

    // 存档快照里的活动 anchor（DockTabs.ActiveIndex 指向的视图）。必须在并集补视图
    // 之前采集：MoveToTab 会把新补的视图设为活动项，之后从真实树读活动项已经失真。
    private readonly List<string> _restoredActiveAnchorIds = new();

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

    /// <summary>测试挂钩：停靠宿主初始化完成后回调，供用例注入 internal 故障接缝。</summary>
    internal Action<AvalonDockWorkspaceHost>? DockHostInitializedForTest { get; set; }

    // 2b：共享上下文与双向定位的接线。VM 不认识 context，适配器在这里订阅。
    private WorkspaceContext? _workspaceContext;
    // 2c：每个 Trace 实例各自一个发布者——证据里的 viewInstanceId 必须区分实例（§3.9）。
    private readonly Dictionary<string, TraceSelectionPublisher> _tracePublishers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TraceViewModel> _traceInstances = new(StringComparer.Ordinal);
    private SignalSelectionPublisher? _signalPublisher;
    // 4d：UDS 事务选中 → 证据。绑 shell 生命周期而非 uds.session 视图生命周期：
    // UdsViewModel 是单例，SelectedTransaction 在视图关闭后仍存在；视图重开只需
    // 重新挂载，无需重建发布者（见 ledger Ruling）。
    private UdsSelectionPublisher? _udsPublisher;
    // 订阅时存下 UdsViewModel 引用：Dispose 时刻 DataContext 可能已被清空，
    // 靠它退订会静默跳过、泄漏照旧。存字段后不依赖 Dispose 时的 DataContext。
    private UdsViewModel? _subscribedUds;
    // 4e-4：UDS 离线报告 → 源生命周期。只在报告提交时比较 SourceId；
    // Report=null 是分析起点/失败/取消，不是卸载。
    private UdsOfflineSourceTracker? _udsOfflineSourceTracker;
    // 9d：离线选中 → 共享证据。绑壳生命周期，与 tracker 同建同释。
    private UdsOfflineSelectionPublisher? _udsOfflinePublisher;

    /// <summary>
    /// 9d：组合根注入的日志器；测试壳不注入时回退 <c>NullLogger</c>。
    /// <para>
    /// 这是测试友好兜底，不是吞异常：生产组合根用 <c>GetRequiredService</c> 取
    /// logger，取不到会直接抛错；这里的 null 分支只服务没有 DI 容器的测试壳。
    /// </para>
    /// </summary>
    public Microsoft.Extensions.Logging.ILogger<UdsOfflineSelectionPublisher>?
        OfflineEvidenceLogger { get; set; }

    private EvidenceLocator? _evidenceLocator;
    private readonly EvidenceSourceIdProvider _sourceIdProvider = new();

    /// <summary>测试探针：共享上下文；接线前为 null。</summary>
    internal WorkspaceContext? WorkspaceContext => _workspaceContext;

    /// <summary>测试探针：主 Trace 实例的发布者；接线前或被移除后为 null。</summary>
    internal TraceSelectionPublisher? TraceSelectionPublisher
        => _tracePublishers.TryGetValue("trace", out var publisher) ? publisher : null;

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
        // 9a：工作区路径由文档 dockTree/layoutPreferences 决定，旧 layout.json 只在
        // legacy 回退（WorkspaceRuntime == null）时读取。
        if (WorkspaceRuntime is null)
            ApplyPersistedVisibility();
        // Task 8：主区域换停靠壳。必须先于布局恢复——恢复流程要按 id
        // 激活停靠树里的视图，控制器与骨架都得先就位。
        InitializeDockShell();
        InitializeWorkspace();
        var workspaceApplied = false;
        if (WorkspaceRuntime is not null)
        {
            var coordinator = WorkspaceCoordinator
                ?? throw new InvalidOperationException("workspace coordinator was not initialized");
            var import = _workspaceImport
                ?? throw new InvalidOperationException("workspace import service was not initialized");
            var importResolution = import.Resolve(WorkspaceStartupPath, this);
            if (importResolution.Document is { } document && importResolution.Path is { } path)
            {
                // Task 9：启动 S1–S2 由协调器负责；壳身份只由 WorkspacePathCommitted
                // （同步 Finalize 或 Show 后的续体）提交，这里绝不直接写 WorkspacePath。
                var startupResolution = coordinator.BeginStartup(document, path);
                if (startupResolution.Path is { Length: > 0 } resolvedPath)
                {
                    // 仅用于诊断：resolvedPath 尚未提交——异步续体仍可能转 Partial。
                    Log.Information("Workspace startup resolved from {Path}", resolvedPath);
                }

                if (startupResolution.Outcome == WorkspaceStartupOutcome.Applied)
                {
                    workspaceApplied = true;
                    // 导入兼容 warning（如 LegacyDockLayoutNormalized）与启动骨架
                    // warning 都必须用户可见：换返回对象不得让任一来源被吞掉。
                    var warnings = importResolution.Warnings
                        .Concat(startupResolution.Warnings).ToList();
                    if (warnings.Count > 0 && DataContext is AppShellViewModel workspaceVm)
                    {
                        var prefix = startupResolution.NeedsAsyncCompletion
                            ? "工作区恢复中"
                            : "工作区已恢复";
                        workspaceVm.StatusMessage =
                            $"{prefix}（{warnings.Count} 条提示：{warnings[0]}）";
                    }
                }
                else
                {
                    (DataContext as AppShellViewModel)?.SetWorkspacePath(null);
                    (DataContext as AppShellViewModel)?.StatusMessage =
                        $"工作区加载失败：{startupResolution.Message}";
                }
            }
            else
            {
                (DataContext as AppShellViewModel)?.SetWorkspacePath(null);
                if (importResolution.Error is not null)
                {
                    (DataContext as AppShellViewModel)?.StatusMessage =
                        $"工作区加载失败：{importResolution.Error} {importResolution.Message}";
                }
            }

            RefreshRecentWorkspaces();
        }
        else
        {
            // legacy 回退：仅 WorkspaceRuntime == null 的测试/设计器路径。
            // P2-6 review r1: restore the persisted layout AFTER ShowTrace so the
            // saved main-tab selection wins over the default Trace landing tab.
            RestoreLayout();
        }

        // 兜底：没有恢复工作区时，主区域不能以空白启动，至少激活第一个可见视图。
        // 工作区恢复由协调器自行完成激活（文档 activeViewInstanceId 优先）。
        if (!workspaceApplied)
        {
            EnsureMainViewActivated();
            // Task 10：右栏也并进了同一棵树，右栏同样不能以空白启动。
            EnsureRightViewActivated();
        }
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

    // 第 7 批：恢复持久化索引时暂停「索引 → 激活」桥，避免旧存档指向
    // Floating 脚本时在启动阶段凭空物化一个浮动窗口。
    private bool _suppressTabIndexActivation;

    /// <summary>
    /// 退出确认用的弹窗通道。生产 DI 在 <c>WindowAndHostedServicesFlow</c> 注入
    /// 单例；默认真实现且**永不为 null**——没注入就静默放行退出，等于把最后一道门
    /// 拆掉（与各独立窗口的 Prompt 属性同一取舍）。
    /// </summary>
    public IMessageBoxPrompt Prompt { get; set; } = new WpfMessageBoxPrompt();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (WorkspaceCoordinator is { } coordinator)
        {
            var workspaceVm = DataContext as AppShellViewModel;
            // OnClosing 是最后一次可取消的决策点：风险确认、脚本草稿、三向保存提示
            // 与不抛异常的收尾写入全部由协调器串行编排（恰好一次）。
            var decision = coordinator.HandleClosing(this, new WorkspaceClosingHooks(
                ConfirmExitRisks: () => !ShouldCancelExit(Prompt, BuildExitRisks(), this),
                FlushScriptDraft: FlushScriptDraftOrConfirm,
                RunFinalWrites: () => _workspaceAdapter!.RunFinalWrites(),
                // 启动关闭保存真未命名时的路径选择；复用另存为对话框。
                ChooseSavePath: _ => PickWorkspaceSavePath()),
                onSaveFailure: failure =>
                {
                    if (workspaceVm is not null)
                    {
                        workspaceVm.StatusMessage =
                            $"工作区保存失败：{failure.Error}: {failure.Message}";
                    }
                });

            if (decision == WorkspaceClosingDecision.Stay)
            {
                e.Cancel = true;
                return;
            }

            // 保存成功后到窗口真正关闭之间不存在可取消分支（协调器已提交退出，
            // 收尾写入 best-effort 完成）。这里只处理退出级联闩锁。
            IsClosing = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (IsVisible) IsClosing = false;
            }), System.Windows.Threading.DispatcherPriority.Background);
            return;
        }

        // legacy 回退路径（WorkspaceRuntime == null）保持原实现。
        OnClosingLegacy(sender, e);
    }

    /// <summary>
    /// 无工作区运行时的旧关闭路径：风险确认 → 草稿刷写 → HIL 状态 → 级联闩锁 →
    /// 窗口几何 + 旧 <c>layout.json</c>。工作区路径只从 <see cref="OnClosing"/> 进入，
    /// 不会调用本方法。
    /// </summary>
    private void OnClosingLegacy(object? sender, CancelEventArgs e)
    {
        // P1 防事故最后一道门：退出应用会走到 App.OnExit，等待 5 s 后 dispose host，
        // 在跑的刷写会被取消、ECU 可能停在编程会话；脚本页里未保存的草稿也会随进程
        // 消失。先问，再置闩锁——用户点「否」时本次关闭被取消、级联不会发生，
        // IsClosing 也就不该点亮。
        if (ShouldCancelExit(Prompt, BuildExitRisks(), this))
        {
            e.Cancel = true;
            return;
        }

        // 2 s 防抖窗口内的最后几个字还没落盘，这里补一次。**必须放在置闩锁之前**：
        // 下面可能弹模态框，模态框会泵消息，排在 Background 的"复位回调"会提前执行，
        // 在用户还在做决定时就把 IsClosing 清掉——级联关子窗口时那道"假选择"
        // 就又回来了。
        if (!FlushScriptDraftOrConfirm())
        {
            e.Cancel = true;
            return;
        }

        // 第 7 批：所有退出确认都通过后才捕获 HIL 面板状态。两个取消路径
        // （风险确认 / 草稿写失败）都已 return，应用仍在运行，不得提前写盘；
        // 只在该视图已物化（Visible/Hidden）时写，避免用空字段覆盖用户配置。
        if (DataContext is AppShellViewModel hilShell
            && hilShell.HilPanelStateStore is { } hilStateStore
            && _viewController is { } vc
            && vc.StateOf("hil") is ViewInstanceState.Visible or ViewInstanceState.Hidden)
        {
            hilStateStore.Set(hilShell.HilPanel.CapturePanelState());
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

    /// <summary>退出风险集合（第 7 批把参数从两个扩成显式集合）。</summary>
    private ExitRisks BuildExitRisks()
        => new(
            Flashing: IsFlashingNow(),
            UnsavedScript: HasUnsavedScriptNow(),
            ScriptRunning: IsScriptRunningNow(),
            HilRunning: IsHilRunningNow(),
            HilTrialing: IsHilTrialingNow(),
            UnsavedEcuEditor: HasUnsavedEcuEditorNow());

    /// <summary>
    /// 2 s 防抖窗口的脚本草稿补写；失败时询问是否仍要退出。
    /// 写失败不能假装成功：调用方刚承诺过"改动会保留为草稿"。
    /// </summary>
    private bool FlushScriptDraftOrConfirm()
    {
        if (DataContext is AppShellViewModel shell && !shell.FlushScriptDraft()
            && !Prompt.Confirm(
                "草稿保存失败",
                // 不写死原因：除了磁盘/权限，脚本超过草稿字数上限也会走到这里。
                "脚本草稿没能写入磁盘。\n\n现在退出会丢失这些改动。仍要退出吗？",
                this))
        {
            return false;
        }

        return true;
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
        // 迁移后不再有窗口 Closed 兜底：应用退出必须释放当前 transient VM，
        // 否则 NM 后台任务、FileSystemWatcher、session 订阅与 AI 宿主都会泄漏。
        // DataContext 是 FrameworkElement 的依赖属性，跨线程读取会触发
        // DispatcherObject.VerifyAccess；DI 容器可能在 xUnit 线程释放 host，
        // 因此非 UI 线程只记录延迟清理，不做跨线程访问。
        if (Dispatcher.CheckAccess())
        {
            (DataContext as AppShellViewModel)?.DisposeCurrentTraceViewer();
        }
        else
        {
            Log.Warning(
                "AppShell.Dispose called off the UI thread; transient TraceViewer VM cleanup "
                + "is deferred to the UI-thread close path");
        }
        GC.SuppressFinalize(this);
    }

    private void DisposeWorkspaceContext()
    {
        // 9b：registry/Replay VM 是 DI 单例，必须退订，否则它们持有已关闭的壳。
        UnwireLiveSourceDirtyTracking();
        _evidenceLocator?.Dispose();
        _evidenceLocator = null;
        foreach (var publisher in _tracePublishers.Values) publisher.Dispose();
        _tracePublishers.Clear();
        _traceInstances.Clear();
        _signalPublisher?.Dispose();
        _signalPublisher = null;
        // UdsViewModel 是 DI 单例，生命周期长于本窗口：不退订的话，它会一直持有
        // 已关闭的 AppShell 实例（PropertyChanged 委托链 → 泄漏）。
        // 用订阅时存下的引用退订，不依赖 Dispose 时刻的 DataContext。
        _subscribedUds?.PropertyChanged -= OnUdsSelectionChanged;
        _subscribedUds = null;
        _udsPublisher?.Dispose();
        _udsPublisher = null;
        // 9d：发布器先于 tracker 释放。两者都订阅同一离线 VM，先退发布器可保证
        // 「释放开始后不再有新证据」；且必须在 _workspaceContext 置空之前完成。
        // Dispose 幂等（DisposeWorkspaceContext 可能被 Close 与显式 Dispose 各触发一次）。
        _udsOfflinePublisher?.Dispose();
        _udsOfflinePublisher = null;
        // 4e-4：必须在 context 置空之前退订；否则离线报告仍持有旧 context。
        _udsOfflineSourceTracker?.Dispose();
        _udsOfflineSourceTracker = null;
        _workspaceContext = null;
    }

    /// <summary>当前是否正在刷写。DataContext 不是真实 VM（设计器/测试 shim）时视为否。</summary>
    private bool IsFlashingNow()
        => DataContext is AppShellViewModel shell && shell.IsFlashing;

    /// <summary>脚本页是否有未保存的改动。DataContext 不是真实 VM 时视为否。</summary>
    private bool HasUnsavedScriptNow()
        => DataContext is AppShellViewModel shell && shell.HasUnsavedScript;

    private bool IsScriptRunningNow()
        => DataContext is AppShellViewModel shell && shell.ScriptViewModel.IsEngineRunning;

    private bool IsHilRunningNow()
        => DataContext is AppShellViewModel shell && shell.HilPanel.IsRunning;

    private bool IsHilTrialingNow()
        => DataContext is AppShellViewModel shell && shell.HilPanel.IsTrialing;

    private bool HasUnsavedEcuEditorNow()
        => DataContext is AppShellViewModel shell && shell.EcuEditor.HasUnsavedChanges;

    /// <summary>退出风险集合（第 7 批把参数从两个扩成显式集合）。</summary>
    internal sealed record ExitRisks(
        bool Flashing,
        bool UnsavedScript,
        bool ScriptRunning,
        bool HilRunning,
        bool HilTrialing,
        bool UnsavedEcuEditor);

    /// <summary>
    /// 退出前的危险任务确认。<c>Closing</c> 不能 await，所以必须走同步
    /// <see cref="IMessageBoxPrompt.Confirm"/>——在 UI 线程上阻塞等异步
    /// <c>ShowAsync</c> 会和 dispatcher 互等死锁（与子窗口关窗拦截同一理由）。
    /// 一次列出**所有**在进行的任务，与断开确认的写法一致。
    /// 都没有时直接放行：每次退出都弹一次，用户会条件反射点「是」。
    /// </summary>
    /// <returns><c>true</c> = 取消本次退出。</returns>
    internal static bool ShouldCancelExit(
        IMessageBoxPrompt prompt, ExitRisks risks, Window? owner)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        ArgumentNullException.ThrowIfNull(risks);

        var lines = new List<string>(6);
        if (risks.Flashing)
            lines.Add("• 正在刷写：退出会让刷写中途失败，ECU 可能停留在编程会话，严重时无法启动。");
        if (risks.UnsavedScript)
            lines.Add("• 脚本页有未保存的改动：退出后会保留为草稿，但没有写入原文件。");
        if (risks.ScriptRunning)
            lines.Add("• 脚本正在运行：退出会中止执行。");
        if (risks.HilRunning)
            lines.Add("• HIL 正在运行：退出会中止当前运行。");
        if (risks.HilTrialing)
            lines.Add("• HIL 正在试运行：退出会中止试运行。");
        if (risks.UnsavedEcuEditor)
            lines.Add("• ECU 脚本编辑器有未保存的修改：退出会丢失这些内容。");

        if (lines.Count == 0) return false;

        return !prompt.Confirm(
            "确认退出",
            "当前有进行中的任务：\n\n" + string.Join("\n", lines) + "\n\n仍要退出吗？",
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
        // 第 7 批：恢复索引期间暂停索引→激活桥；否则旧存档指向 Floating 脚本
        // 时，给 SelectedMainTabIndex 赋值就会物化一个浮动脚本窗口。
        _suppressTabIndexActivation = true;
        try
        {
            shell.RestoreVisibleMainTabs(s.VisibleMainTabs);
            shell.IsCompactTables = s.CompactTables;
            shell.SelectedMainTabIndex = s.SelectedMainTabIndex;
            shell.SelectedRightTabIndex = s.SelectedRightTabIndex;
        }
        finally
        {
            _suppressTabIndexActivation = false;
        }

        // 恢复索引只写 VM 状态；真正的激活统一由 EnsureMainViewActivated 的候选循环
        // 完成，避免「先按 SelectedMainTabIndex 激活」抢在活动 anchor 前面。
        // 候选顺序见 MainViewRestoreCandidates：活动 anchor → 选中索引 → 其余可见主视图。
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
        _restoredActiveAnchorIds.Clear();
        if (state.DockLayoutJson is not { Length: > 0 } json) return false;
        if (DockHost is not AvalonDockWorkspaceHost host) return false;

        try
        {
            var restored = DockModel.Deserialize(json);
            // 活动 anchor 必须在并集之前从存档采集：UnionMissingDockedViews 通过
            // MoveToTab 补回缺失视图，而 MoveToTab 会把新项设为活动项——union 之后
            // 真实树的活动项往往是刚补回的视图，不再是用户上次停靠的活动视图。
            CollectActiveAnchorIds(restored.Root, _restoredActiveAnchorIds);
            // 2c：先把实例→类型映射灌进控制器，prune / 并集 / 标题才能按类型解析。
            AdoptPersistedInstances(state);
            // 版本降级：快照里可能残留当前目录没有的 id。先剪掉，避免留下无法关闭的空白锚点。
            PruneRestoredViewsOutsideCatalog(restored);
            // 2c §3.6：映射存在时它是**权威清单**——映射里没有的类型说明用户移除过它，
            // 不能被并集补回来。映射缺失（2c 之前的旧文件）才走原来的并集兜底。
            UnionMissingDockedViews(restored, shell, authoritative: state.InstanceTypes is { Length: > 0 });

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
            // 2c：快照没被采用，实例登记必须退回默认骨架那一批；
            // 否则分配器里留着快照的实例，保存时会把它们写回盘上，下次启动被并集复活。
            RegisterDefaultSkeletonInstances();
            // 快照被拒绝：活动 anchor 也不再成立，别让候选循环去激活幽灵项。
            _restoredActiveAnchorIds.Clear();
            return false;
        }
    }

    /// <summary>
    /// 收集存档停靠树里的活动项：<see cref="DockTabs.ActiveIndex"/> 指向的视图。
    /// 单视图 <see cref="DockLeaf"/> 没有组内活动项概念（分屏快照会有多个叶子），
    /// 其活动性由真实树判定，不在这里收集。
    /// </summary>
    private static void CollectActiveAnchorIds(DockNode? node, List<string> ids)
    {
        switch (node)
        {
            case DockTabs tabs:
                if (tabs.ActiveIndex >= 0 && tabs.ActiveIndex < tabs.ViewInstanceIds.Count)
                    ids.Add(tabs.ViewInstanceIds[tabs.ActiveIndex]);
                break;
            case DockSplit split:
                CollectActiveAnchorIds(split.First, ids);
                CollectActiveAnchorIds(split.Second, ids);
                break;
        }
    }

    /// <summary>
    /// 2c §3.4：把持久化的实例→类型映射登记进控制器。没有这个映射，<c>trace#2</c>
    /// 会在 <see cref="PruneRestoredViewsOutsideCatalog"/> 里被当成未知视图删掉。
    /// 旧文件（字段为 null）没有多实例，只需登记单实例视图（ID 即类型 ID）。
    /// <para>
    /// <b>必须先清空再登记。</b><see cref="InitializeDockShell"/> 已为默认骨架登记过一批
    /// 基础实例；那些登记描述的是**默认骨架**，而快照会整棵树替换掉它。不清空就会留下
    /// 「分配器里有一个 trace，树里却没有」的幽灵实例，<c>SaveLayout</c> 再把它写回盘上，
    /// 下次启动并集又把它复活——用户移除过的实例会自己回来。
    /// </para>
    /// </summary>
    private void AdoptPersistedInstances(LayoutStateDto state)
    {
        if (_viewController is null || _viewRegistry is null) return;

        _viewController.ResetInstances();

        var persisted = InstanceTypeMap.Deserialize(state.InstanceTypes);
        if (persisted.Count > 0)
        {
            foreach (var alloc in persisted)
                _viewController.AdoptInstance(alloc.InstanceId, alloc.ViewTypeId, alloc.Ordinal);
            return;
        }

        // 旧文件：目录里每个类型各有一个实例，ID 就是类型 ID（§5.1 约定）。
        // 4e-2：跳过 Hidden——它默认不存在，给它登记实例会污染下一次保存的
        // InstanceTypes，让升级用户的存档里凭空多出一条 ai 记录。
        // Floating 不跳过：它需要实例才能被用户从菜单重新打开。
        foreach (var descriptor in _viewRegistry.MenuItems())
        {
            if (descriptor.DefaultPlacement == DefaultPlacement.Hidden) continue;
            _viewController.AdoptInstance(descriptor.ViewTypeId, descriptor.ViewTypeId, 1);
        }
    }

    /// <summary>为当前停靠骨架里的每个视图登记实例（默认骨架与恢复失败回退都走这里）。</summary>
    private void RegisterDefaultSkeletonInstances()
    {
        if (_viewController is null || _dockModel is null) return;
        _viewController.ResetInstances();
        foreach (var id in WorkspaceDockLayoutBuilder.FlattenIds(_dockModel.Root))
        {
            if (_viewController.ResolveTypeId(id) is not { } typeId) continue;
            _viewController.AdoptInstance(id, typeId, ordinal: 1);
        }
    }

    /// <summary>剪掉恢复快照里不在当前主区域目录中的视图 id（版本降级 / 目录变更）。</summary>
    private void PruneRestoredViewsOutsideCatalog(DockModel model)
    {
        if (_viewRegistry is null || model.Root is null) return;

        // FlattenIds 返回新列表，循环中通过 Close 改树是安全的。
        foreach (var id in WorkspaceDockLayoutBuilder.FlattenIds(model.Root))
        {
            // 2c：按实例→类型映射判断，不能直接拿实例 ID 查目录（trace#2 查不到）。
            if (_viewController?.ResolveTypeId(id) is null) model.Close(id);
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
    private void UnionMissingDockedViews(DockModel model, AppShellViewModel shell, bool authoritative)
    {
        if (_viewRegistry is null) return;

        foreach (var descriptor in _viewRegistry.MenuItems())
        {
            // 4e-2：白名单式——只有 Docked 才补回。
            // - Floating：不在停靠快照里（浮动窗口单独存），并集补不到它。
            // - Hidden：产品决定默认收起（如 ai 视图），用户没打开过就不该出现。
            // 用白名单而不是黑名单：将来加第三种「非默认可见」的枚举值时，
            // 这里会静默把它当「该补回」——写 `is not Docked` 则默认不补，方向安全。
            if (descriptor.DefaultPlacement is not DefaultPlacement.Docked)
                continue;

            var id = descriptor.ViewTypeId;
            var present = WorkspaceDockLayoutBuilder.FlattenIds(model.Root);
            // 2c：按**类型**判断。树里已有 trace#2 时不得再补一个 trace
            // （那会把用户移除过的实例复活）。
            var alreadyPresent = present.Any(p => string.Equals(
                _viewController?.ResolveTypeId(p), descriptor.ViewTypeId, StringComparison.Ordinal));
            if (alreadyPresent) continue;
            if (!IsViewVisible(shell, descriptor)) continue;
            // 2c §3.6：映射存在时它是权威清单。**只对多实例视图**生效——
            // 单实例视图（trace 以外）没有「被全部移除」这种状态，映射里缺席只可能是
            // 快照本身漏了它（浮动视图不在快照里），那正是并集要补回的。
            // 多实例视图缺席映射 = 用户移除了它的全部实例，不得补回。
            if (authoritative
                && descriptor.InstancePolicy == ViewInstancePolicy.Multiple
                && !_viewController!.Allocations.Any(a => string.Equals(
                    a.ViewTypeId, descriptor.ViewTypeId, StringComparison.Ordinal)))
            {
                continue;
            }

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

    /// <summary>
    /// 主区域视图是否可见。**不在 <c>MainTabs</c> 里的目录视图视为可见**——
    /// 可见性开关（持久化的 VisibleMainTabs）只管理 MainTabs 里那几个。
    /// <para>
    /// 4b 之前主区域视图恰好都登记在 MainTabs 里，所以「找不到 = 不可见」成立；
    /// UDS 六项是第一批「主区域但不在 MainTabs 里」的视图（它们由目录的
    /// MenuOrder 与停靠骨架管理，没有主标签开关）。沿用旧判据会让升级用户的
    /// 旧快照永远补不回这 6 个视图——菜单只能物化其中 3 个，其余 3 个不可达。
    /// </para>
    /// </summary>
    private static bool IsMainViewVisible(AppShellViewModel shell, string viewTypeId)
    {
        var tab = shell.MainTabs.FirstOrDefault(t =>
            string.Equals(t.ViewTypeId, viewTypeId, StringComparison.Ordinal));
        return tab is null || tab.IsVisible;
    }

    /// <summary>启动兜底：按候选顺序找到第一个真正激活成功的主视图。</summary>
    private void EnsureMainViewActivated()
    {
        if (DataContext is not AppShellViewModel shell || MainDock.Layout is null) return;

        _rejectedMainViewsThisRestore.Clear();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var candidate in MainViewRestoreCandidates(shell))
        {
            if (string.IsNullOrEmpty(candidate)) continue;

            // 多实例视图：候选可能是类型 ID（SelectedMainTabIndex / 可见候选），
            // 必须先解析成实例 ID 再去重与记失败。否则 trace#2 失败后 "trace"
            // 会再次解析回同一个实例并重试，破坏「失败候选只尝试一次」。
            // TryActivateMainView 内部还会再解析一次；传入实例 ID 是幂等的。
            var instanceId = ResolveInstanceForActivation(candidate) ?? candidate;

            // 已 Failed 的实例不在本轮重试：工厂失败 / 失败骨架都不能复活。
            if (_viewController?.StateOf(instanceId) == ViewInstanceState.Failed) continue;
            if (_rejectedMainViewsThisRestore.Contains(instanceId)) continue;
            if (!seen.Add(instanceId)) continue;

            // 只认真实激活结果。Materialize 成功但宿主 Activate 抛错时，
            // 控制器状态可能仍是 Visible；不能用 Visible/Hidden 短路。
            if (TryActivateMainView(instanceId)) return;

            _rejectedMainViewsThisRestore.Add(instanceId);
        }
    }

    /// <summary>
    /// 启动恢复的候选序列：
    /// 1. 主区域活动 anchor（用户上次停靠并激活的视图）；
    /// 2. 存档里的 <see cref="AppShellViewModel.SelectedMainTabIndex"/>；
    /// 3. 其余可见的 Docked 主视图。
    /// 重复项由调用方去重；本方法只负责排序，不负责排除集。
    /// </summary>
    private IEnumerable<string> MainViewRestoreCandidates(AppShellViewModel shell)
    {
        // 1. 主区域活动 anchor：优先恢复用户上次停靠的活动视图。
        if (_restoredActiveAnchorIds.Count > 0)
        {
            // 归档的活动项是权威来源：union 补视图后真实树的活动项会被改写。
            foreach (var id in _restoredActiveAnchorIds)
            {
                if (!IsRestorableMainAnchor(shell, id)) continue;
                yield return id;
            }
        }
        else if (MainDock.Layout is { } layout)
        {
            // 没有存档活动项（首次运行、或旧快照只有叶子节点）：只认库真正置为
            // 活动的锚点。不能用窗格选中索引兜底——默认骨架由 MoveToTab 搭建，
            // 选中索引停在最后并入的视图上，并不代表用户上次的活动视图。
            foreach (var anchorable in layout.Descendents().OfType<LayoutAnchorable>())
            {
                if (anchorable.ContentId is not { Length: > 0 } id) continue;
                if (!IsActiveMainAnchor(anchorable)) continue;
                if (!IsRestorableMainAnchor(shell, id)) continue;
                yield return id;
            }
        }

        // 2. 存档里的 SelectedMainTabIndex。
        var index = shell.SelectedMainTabIndex;
        if (index >= 0 && index < shell.MainTabs.Count)
        {
            var typeId = shell.MainTabs[index].ViewTypeId;
            if (IsViewInCurrentDockTree(typeId) || IsDockedByDefault(typeId))
                yield return typeId;
        }

        // 3. 其余可见 Docked 主视图。
        foreach (var id in VisibleMainViewCandidates(shell))
            yield return id;
    }

    /// <summary>主区域候选过滤：已登记、不是右栏、按持久化可见性未隐藏。</summary>
    private bool IsRestorableMainAnchor(AppShellViewModel shell, string id)
    {
        if (_viewController?.ResolveTypeId(id) is not { } typeId) return false;
        if (_viewController.IsRightPanelView(id)) return false;
        return IsMainViewVisible(shell, typeId);
    }

    /// <summary>
    /// 活动 anchor 判定。<b>只认</b>库置真的 <see cref="LayoutAnchorable.IsActive"/>。
    /// 不用窗格的 <c>SelectedContentIndex</c> 兜底：空骨架的选中索引可能来自
    /// 布局构建顺序（默认骨架里最后并入的视图），并不代表用户上次的活动视图；
    /// 存档快照的活动项由 <see cref="_restoredActiveAnchorIds"/> 单独提供。
    /// </summary>
    private static bool IsActiveMainAnchor(LayoutAnchorable anchorable)
        => anchorable.IsActive;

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
            DockLayoutJson: _dockModel?.Serialize(),
            // 2c：实例→类型映射必须与停靠树一起保存，否则下次启动 trace#2 会被 prune 删掉。
            InstanceTypes: InstanceTypeMap.Serialize(
                _viewController?.Allocations ?? Array.Empty<InstanceAllocation>())));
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
        _viewRegistry = TestViewRegistry ?? WorkspaceViewCatalog.Build(
            shell, TraceInstanceFactory, AiConversationViewModel);

        // 菜单分组与已知视图 ID 都从目录派生：新增视图只改 catalog 一处。
        shell.ViewMenuGroups = _viewRegistry.MenuGroups();
        shell.KnownViewTypeIds = _viewRegistry.All
            .Select(d => d.ViewTypeId)
            .ToHashSet(StringComparer.Ordinal);

        var host = new AvalonDockWorkspaceHost(MainDock, WorkspaceScreenGeometry);
        DockHost = host;
        _viewController = new WorkspaceViewController(
            _viewRegistry, host, ResolveClosePolicy, DomainStopForClose);
        // 浮动窗 X 走与标签关闭相同的策略（Hide/Remove/DomainStop），
        // 不再被 AvalonDock 的 CanClose=false 静默吞掉。
        host.CloseRequested += OnFloatingCloseRequested;

        // 2b：共享上下文与双向定位的接线点。VM 不认识 context，适配器在这里订阅。
        _workspaceContext = new WorkspaceContext();
        // 4e-4：离线报告的源生命周期必须独立于 AI 是否注入——AI 分支只装 resolver。
        // 9d：离线选中 → 共享证据的发布器与 tracker 同建，同绑壳生命周期。
        if (UdsLogAnalysis is { } logAnalysis)
        {
            _udsOfflineSourceTracker = new UdsOfflineSourceTracker(_workspaceContext, logAnalysis);
            // Report 只用于清空；发布由 SelectedTransaction 驱动（spec §3.3）。
            // NullLogger 是测试壳的测试友好兜底，不是吞异常——生产组合根已注入真实 logger。
            _udsOfflinePublisher = new UdsOfflineSelectionPublisher(
                _workspaceContext, logAnalysis,
                OfflineEvidenceLogger
                ?? Microsoft.Extensions.Logging.Abstractions
                    .NullLogger<UdsOfflineSelectionPublisher>.Instance);
        }
        // 2c：主实例的发布者；其余实例在 EnsureInstanceWiring 里按需补建。
        _tracePublishers["trace"] = new TraceSelectionPublisher(
            _workspaceContext, shell.TraceViewModel, _sourceIdProvider, "trace");
        _traceInstances["trace"] = shell.TraceViewModel;
        _signalPublisher = new SignalSelectionPublisher(
            _workspaceContext, shell.SignalViewModel, _sourceIdProvider, "signal.data");
        // 4d：UDS 事务选中 → 证据。UdsViewModel 是单例，发布者随 shell 生命周期，
        // 订阅它的 SelectedTransaction 变化（DataGrid 选中驱动，UI 线程）。
        _udsPublisher = new UdsSelectionPublisher(_workspaceContext, "uds.session");
        _subscribedUds = shell.Uds;
        _subscribedUds.PropertyChanged -= OnUdsSelectionChanged;
        _subscribedUds.PropertyChanged += OnUdsSelectionChanged;
        // 4d §4.7：定位器按实例解析目标——`_traceInstances` 是唯一同时持有 ID 与 VM 的
        // 登记处（`TraceInstanceHub` 只有 VM 没有 ID）。活动视图可能不是 Trace，
        // 定位器内部会回退到第一个存在的实例。
        _evidenceLocator = new EvidenceLocator(
            _workspaceContext,
            id => _traceInstances.TryGetValue(id, out var vm) ? vm : null,
            () => _traceInstances.Keys.ToArray(),
            () => DockHost?.ActiveViewInstanceId,
            shell.SignalViewModel,
            // 4e-3：AI 证据链接的「让用户看见」——激活失败必须能上报给定位器，
            // 否则「选中了后台行」会被当成 Located。
            TryActivateMainView,
            // 9d：离线证据只在这里定位；null 时定位器对 UdsOffline 证据明确失败，
            // 不会回落到实时 Trace。
            udsOffline: UdsLogAnalysis);

        // 4e-3：工作台 Trace 视图的「在 AI 中分析」依赖（唯一安装入口）。
        // AI 未注入（既有测试构造路径）时保持命令禁用，不静默退化。
        if (AiConversationViewModel is { } aiVm)
        {
            shell.TraceViewModel.ConfigureHandoff(
                aiVm, () => _sourceIdProvider.Current, "trace", this);

            // 4e-3：证据链接解析器。依赖壳内 locator 与工具上下文。
            // 9d：离线 VM 不再是 resolver 的构造前提——定位器持有的离线 VM 可为 null，
            // UdsOffline 证据会得到明确失败文案；Trace/NM 链接不得被离线页存在与否
            // 拖累（Task 7 评审：原先的 UdsLogAnalysis 判空是过度门控）。
            // 只有工具上下文缺失才无法构造（它是 NM 链接的宿主访问器）。
            if (ChatToolContext is null)
            {
                Log.Warning("Evidence links unavailable: ChatToolContext not injected");
            }
            else
            {
                if (UdsLogAnalysis is null)
                {
                    Log.Warning(
                        "UDS offline evidence links unavailable: UdsLogAnalysis not injected");
                }
                aiVm.LinkResolver = new EvidenceLinkResolver(
                    _workspaceContext, _evidenceLocator, ChatToolContext);
            }
        }

        // 实例移除 → 发布者 Dispose。挂在控制器的移除事件上，不挂 Loaded/Unloaded。
        _viewController.ViewInstanceRemoved += OnViewInstanceRemoved;
        // 6b：任何路径改变录制视图状态（含外部 TryClose/Hide）都要回写工具栏镜像。
        _viewController.ViewStateChanged += OnViewStateChanged;

        // 3a-1：活动视图变化 → 顶部数据来源。用户点标签页时激活不经过控制器的 Activate，
        // 所以必须订阅宿主的 ActiveContentChanged（Task 9 已接好）。
        // 立刻上报一次初始状态：否则窗口打开后顶部「实时/回放」一直是「—」，直到用户点标签页。
        host.ActiveViewChanged += OnActiveViewChanged;
        OnActiveViewChanged(host.ActiveViewInstanceId);

        // 连接/断开时起停会话，sourceId 与连接同生命周期。会话结束时把旧 id
        // 标成 unresolved——这是 §9.1#12 在产品里唯一的触发点。
        shell.AttachEvidenceSourceIdProvider(
            _sourceIdProvider,
            endedSourceId => _workspaceContext?.MarkUnresolved(endedSourceId));

        // §5.2：先建骨架，再解析首个视图，Materialize，最后激活。
        _dockModel = WorkspaceDockLayoutBuilder.Build(_viewRegistry);
        // §8.4：旧右栏像素宽度 → 默认骨架的分隔比例（有停靠快照时稍后会被快照替换）。
        // 9a：工作区路径的右栏比例来自文档 dockTree，不得被旧 layout.json 覆盖——只有
        // legacy 回退（WorkspaceRuntime == null）才应用旧宽度。
        if (WorkspaceRuntime is null)
            ApplyLegacyRightPanelWidth(_dockModel);
        host.ApplyModel(_dockModel);
        // 2c：默认骨架里的实例也必须有分配记录，否则第一次「新建追踪」会重复拿到 "trace"。
        RegisterDefaultSkeletonInstances();
        // 标题 / 隐藏项 / 脏标记桥 / 激活订阅。恢复流程若替换骨架，会再走一遍这里。
        WireDockSkeleton(shell);
        SubscribeMainTabSelection(shell);
        SubscribeMainTabVisibility(shell);
        // §3.7：VM 发激活意图，壳执行。多目标命令（ShowSignals）需要打开两个视图，
        // 单靠 SelectedRightTabIndex 只能激活一个。
        SubscribeViewActivation(shell);
        // 6b：录制工具栏/Ctrl+R 只切换视图可见性。VM 发意图，壳读控制器状态执行。
        shell.ToggleRecordingPanelRequested -= OnToggleRecordingPanelRequested;
        shell.ToggleRecordingPanelRequested += OnToggleRecordingPanelRequested;
        // 2c：实例级动作（新建 / 移除 Trace）由 VM 发意图，壳执行。
        shell.ViewInstanceRequested -= OnViewInstanceRequested;
        shell.ViewInstanceRequested += OnViewInstanceRequested;
        // 首次激活留给 RestoreLayout 之后的 EnsureMainViewActivated：恢复停靠树必须
        // 在“还没有任何视图被 Attach”时进行，否则 ApplyModel 会拒绝重建骨架。

        // 测试接缝放在最后：此时宿主、控制器与骨架都已就位，注入的故障
        // 只会影响后续恢复流程，不会干扰初始化本身。
        DockHostInitializedForTest?.Invoke(host);
    }

    /// <summary>
    /// 2c §3.6：视图被移除后释放它的全部实例级订阅。
    /// <list type="bullet">
    ///   <item>发布者（证据广播）</item>
    ///   <item>帧接收（扇出中枢注销）</item>
    ///   <item><c>DbcLoaded</c> 事件（原先只有 <c>+=</c>，不移除则实例无法回收）</item>
    /// </list>
    /// Hide 不触发这里——隐藏的实例还能唤回，订阅必须保留。
    /// </summary>
    private void OnViewInstanceRemoved(string viewInstanceId)
    {
        var typeId = _viewController?.ResolveTypeId(viewInstanceId);

        if (string.Equals(typeId, "traceviewer", StringComparison.Ordinal))
        {
            // Remove 是唯一释放 VM 的位置：图表填充、NM watcher、session 订阅与 AI 宿主
            // 都在 TraceViewerViewModel.Dispose 里清理。捕获必须在 Dispose 之前完成，
            // 之后 VM 的视口状态不可用（Task 15）。
            WorkspaceCoordinator?.OnViewRemoving(viewInstanceId);
            if (DataContext is AppShellViewModel shellVm)
                shellVm.DisposeCurrentTraceViewer();
            return;
        }

        // 7：ECU 编辑器只在宿主真正移除成功后结束会话。放在 DomainStop 阶段
        // 会在 Close 抛错但视图仍附着时提前清空内容（§2.4）。
        if (string.Equals(typeId, "ecu.editor", StringComparison.Ordinal))
        {
            if (DataContext is AppShellViewModel shellVm)
                shellVm.EcuEditor.Reset();
            return;
        }

        if (string.Equals(typeId, "trace", StringComparison.Ordinal))
        {
            if (_tracePublishers.Remove(viewInstanceId, out var publisher)) publisher.Dispose();
            if (_traceInstances.Remove(viewInstanceId, out var vm))
            {
                vm.DetachDbc();
                TraceInstanceHub?.Unregister(vm);
            }

            if (string.Equals(
                    (DataContext as AppShellViewModel)?.ActiveTraceInstanceId,
                    viewInstanceId, StringComparison.Ordinal))
            {
                (DataContext as AppShellViewModel)?.SetActiveTraceInstance(null, null);
            }

            return;
        }

        if (string.Equals(typeId, "signal.data", StringComparison.Ordinal))
        {
            _signalPublisher?.Dispose();
            _signalPublisher = null;
        }
    }

    /// <summary>
    /// 3a-1：活动视图变化时刷新顶部数据来源。
    /// <para>
    /// 数据来源由 <see cref="WorkspaceViewController.ResolveDataSource"/> 按视图类型解析——
    /// 本窗口（壳）持有控制器，VM 不持有，所以解析在这里做、结果传给 VM。
    /// </para>
    /// <para>
    /// <b>右栏激活必须被忽略</b>：右栏并入同一棵停靠树后，点「发送」/「统计」同样会触发
    /// <c>ActiveViewChanged</c>。顶部描述的是<b>主区域</b>正在看什么，点右栏不该让它跳。
    /// 注意这与「未知实例」是两回事——未知实例才该清空成「—」。
    /// </para>
    /// </summary>
    private void OnActiveViewChanged(string? instanceId)
    {
        if (DataContext is not AppShellViewModel shell) return;

        // 6b：活动视图变化是用户点录制标签等路径的回写点。必须放在右栏早退之前，
        // 因为 record 正是右栏视图。
        SyncRecordingPanelOpenFromController();

        // 7：页面快捷键分派要覆盖右栏/浮动视图；顶部数据来源仍只由主区域更新。
        var title = ResolveViewTitleFor(instanceId);
        var typeId = string.IsNullOrEmpty(instanceId) ? null : _viewController?.ResolveTypeId(instanceId);
        shell.SetActivePageView(instanceId, title, typeId);

        // 右栏：忽略（保留上一个主区域来源），不清空。
        if (instanceId is not null && _viewController?.IsRightPanelView(instanceId) == true) return;

        var dataSource = instanceId is null ? null : _viewController?.ResolveDataSource(instanceId);
        shell.SetActiveViewInstance(instanceId, dataSource, title, ResolveViewDetailFor(instanceId));
    }

    private string? ResolveViewTitleFor(string? instanceId)
    {
        if (string.IsNullOrEmpty(instanceId)) return null;
        var typeId = _viewController?.ResolveTypeId(instanceId);
        if (typeId is not null && _viewRegistry is not null
            && _viewRegistry.TryGet(typeId, out var descriptor) && descriptor is not null)
            return descriptor.Title;
        return instanceId;
    }

    private string? ResolveViewDetailFor(string? instanceId)
    {
        if (string.IsNullOrEmpty(instanceId) || DockHost?.GetViewModel(instanceId) is not { } vm)
            return null;
        switch (vm)
        {
            case UdsLogAnalysisViewModel uds:
            {
                var file = string.IsNullOrWhiteSpace(uds.FilePath) ? "未选择文件" : Path.GetFileName(uds.FilePath);
                var channel = string.IsNullOrWhiteSpace(uds.ChannelText) ? "未选择通道" : uds.ChannelText;
                return $"{file} · {channel}";
            }
            case ReplayViewModel replay:
                return string.IsNullOrWhiteSpace(replay.LoadedFilePath)
                    ? null
                    : Path.GetFileName(replay.LoadedFilePath);
            default:
                return null;
        }
    }

    /// <summary>
    /// 4d §4.6：UDS 事务选中 → 证据。只在 <c>SelectedTransaction</c> 变化时处理；
    /// 其余属性变化与本发布者无关。sourceId 与实时会话同生命周期。
    /// </summary>
    private void OnUdsSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(UdsViewModel.SelectedTransaction)) return;
        if (DataContext is not AppShellViewModel shell) return;

        _udsPublisher?.Publish(shell.Uds.SelectedTransaction, _sourceIdProvider.Current);
    }

    /// <summary>
    /// 2c §3.9：每个 Trace 实例各自一个发布者（证据里的 viewInstanceId 必须区分实例）。
    /// 订阅挂在实例生命周期上，不挂 Loaded/Unloaded——浮动/停回会重复订阅。
    /// </summary>
    private void EnsureInstanceWiring(string viewInstanceId)
    {
        if (_workspaceContext is null) return;
        if (!string.Equals(
                _viewController?.ResolveTypeId(viewInstanceId), "trace", StringComparison.Ordinal)) return;
        if (DockHost?.GetViewModel(viewInstanceId) is not TraceViewModel vm) return;

        if (!_tracePublishers.ContainsKey(viewInstanceId))
        {
            _tracePublishers[viewInstanceId] = new TraceSelectionPublisher(
                _workspaceContext, vm, _sourceIdProvider, viewInstanceId);
        }

        _traceInstances[viewInstanceId] = vm;

        // 4e-3：每个实例的「在 AI 中分析」——视图实例 ID 参与证据锚点，
        // 链接据此回到产生证据的原实例。AI 未注入时保持命令禁用。
        if (AiConversationViewModel is { } ai)
        {
            vm.ConfigureHandoff(
                ai, () => _sourceIdProvider.Current, viewInstanceId, this);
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
    /// <para>
    /// <b>2c：优先返回树里**已存在**的实例</b>。只按 <see cref="AppShellViewModel.MainTabs"/>
    /// 的类型 ID 返回会凭空建出实例——快照里只有 <c>trace#2</c>（用户移除过基础实例）时，
    /// 这里返回 <c>trace</c> 就会把它复活，与并集的「按类型判断」互相打架。
    /// </para>
    /// </summary>
    private string? FirstVisibleMainViewId(AppShellViewModel shell)
        => VisibleMainViewCandidates(shell).FirstOrDefault();

    /// <summary>可见主视图候选（树里已有的实例 + 目录里的 Docked 主标签）。跳过 Failed。</summary>
    private IEnumerable<string> VisibleMainViewCandidates(AppShellViewModel shell)
    {
        // 先看停靠树：类型匹配、且该实例在树里，就直接用它。
        if (MainDock.Layout is { } layout)
        {
            foreach (var anchorable in layout.Descendents().OfType<LayoutAnchorable>())
            {
                if (anchorable.ContentId is not { Length: > 0 } id) continue;
                if (_viewController?.ResolveTypeId(id) is not { } typeId) continue;
                // 右栏视图不是主区域兜底候选。
                if (_viewController.IsRightPanelView(id)) continue;
                if (!IsMainViewVisible(shell, typeId)) continue;
                if (_viewController.StateOf(id) == ViewInstanceState.Failed) continue;
                yield return id;
            }
        }

        for (var i = 0; i < shell.MainTabs.Count; i++)
        {
            var tab = shell.MainTabs[i];
            if (!tab.IsVisible) continue;
            if (_viewRegistry?.TryGet(tab.ViewTypeId, out _) != true) continue;
            // 第 7 批：Floating/Hidden 视图不是启动激活候选，避免空工作区
            // 被浮动脚本兜底弹出。
            if (!IsDockedByDefault(tab.ViewTypeId)) continue;
            if (_viewController?.StateOf(tab.ViewTypeId) == ViewInstanceState.Failed) continue;
            yield return tab.ViewTypeId;
        }
    }

    private bool IsViewInCurrentDockTree(string viewTypeId)
    {
        if (MainDock.Layout is null) return false;
        foreach (var anchorable in MainDock.Layout.Descendents().OfType<LayoutAnchorable>())
        {
            if (anchorable.ContentId is not { Length: > 0 } id) continue;
            if (string.Equals(_viewController?.ResolveTypeId(id), viewTypeId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private bool IsDockedByDefault(string viewTypeId)
        => _viewRegistry?.TryGet(viewTypeId, out var descriptor) == true
           && descriptor is not null
           && descriptor.DefaultPlacement == DefaultPlacement.Docked;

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
            if (anchorable.ContentId is not { Length: > 0 } id) continue;

            // 2c：按实例→类型映射取标题；同类型第二个实例带序号（「追踪 2」）。
            if (_viewController?.ResolveTypeId(id) is not { } typeId) continue;
            if (_viewRegistry.TryGet(typeId, out var descriptor) != true || descriptor is null) continue;

            var ordinal = _viewController.TryGetOrdinal(id, out var o) ? o : 1;
            anchorable.Title = ordinal <= 1 ? descriptor.Title : $"{descriptor.Title} {ordinal}";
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
            if (_suppressTabIndexActivation) return;
            var index = shell.SelectedMainTabIndex;
            if (index < 0 || index >= shell.MainTabs.Count) return;
            ActivateMainView(shell.MainTabs[index].ViewTypeId);
            return;
        }

        // Task 10：右栏 TabControl 已删除，ShowSend/ShowSignals/ShowStats 与恢复的
        // 右侧选中项都必须改由停靠树承接，否则快捷键会静默变成空操作。
        if (e.PropertyName == nameof(AppShellViewModel.SelectedRightTabIndex))
        {
            // 恢复期间由 EnsureRightViewActivated 统一激活，避免右栏先于
            // 主区域点亮（第 7 批 H1）。
            if (_suppressTabIndexActivation) return;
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

            // Task 15 / Ruling P24：只有真正的首次物化（或移除后重建）才通知协调器
            // 重放文档 state；Hidden→Visible 是唤回已有 VM，不得覆盖实时视口。
            var before = _viewController.StateOf(viewTypeId);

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

            if (before is ViewInstanceState.NotCreated or ViewInstanceState.Removed)
                WorkspaceCoordinator?.OnViewMaterialized(viewTypeId);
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
        // 批量拆除期间禁止“选中标签 → 物化视图”：关闭任何一个视图都会改变
        // 选中项，若继续物化就会留下刚被拆除的附件，下一次 ApplyLayout 拒绝重建。
        if (_suppressTeardownActivation) return;
        if (sender is not LayoutAnchorable { IsSelected: true, ContentId: { Length: > 0 } id }) return;
        if (DataContext is not AppShellViewModel shell) return;
        if (_viewController is null || _viewRegistry is null) return;
        // 2c：按实例→类型映射判断（trace#2 不在目录里，直接查会漏）。
        if (_viewController.ResolveTypeId(id) is null) return;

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
        // 与 OnAnchorableIsSelectedChanged 同一原因：teardown 不得再物化视图。
        if (_suppressTeardownActivation) return;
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
        shell.CloseActiveViewRequested -= OnCloseActiveViewRequested;
        shell.CloseActiveViewRequested += OnCloseActiveViewRequested;
    }

    /// <summary>
    /// §5.2a：产品级关闭入口。承载库的 Close/Hide 被禁用（AvalonDockWorkspaceHost.cs:183-211），
    /// 没有这个命令，§9.2 的真实 WPF 验收根本执行不了。
    /// </summary>
    private void OnCloseActiveViewRequested()
    {
        if (DataContext is not AppShellViewModel shell) return;
        if (_viewController is null) return;
        if (shell.FocusedViewInstanceId is not { Length: > 0 } instanceId) return;

        bool closed;
        try
        {
            // policyOverride 必须传 null：让 ResolveClosePolicy 决定 Remove() 还是
            // RemoveWithStop()。传 Remove() 会绕过「最后一个 uds.* 要停 5 项」。
            closed = _viewController.TryClose(instanceId, ConfirmClose, policyOverride: null);
        }
        catch (Exception ex)
        {
            ReportActivationFailure(instanceId, ex);
            return;
        }

        // false = 未关闭（用户取消或关闭失败），只有 true 才执行成功后的同步动作；
        // 关闭失败必须上报，不能把 false 当成功继续跑。
        if (!closed)
        {
            if (_viewController.FailureReasonOf(instanceId) is { } reason)
                shell.StatusMessage = $"关闭视图失败：{reason}";
            return;
        }

        SyncRecordingPanelOpenFromController();
        WireDockSkeleton(shell);
    }

    /// <summary>
    /// 6b：工具栏/Ctrl+R 的显示/隐藏。可见性真值是控制器状态，不是滞后的
    /// <see cref="AppShellViewModel.IsRecordingPanelOpen"/>；执行后回写镜像。
    /// </summary>
    private void OnToggleRecordingPanelRequested()
    {
        if (DataContext is not AppShellViewModel shell || _viewController is null) return;

        try
        {
            if (_viewController.StateOf("record") == ViewInstanceState.Visible)
                _viewController.SetVisible("record", visible: false);
            else
                TryActivateMainView("record");
        }
        catch (Exception ex)
        {
            ReportActivationFailure("record", ex);
        }
        finally
        {
            // 用户手势：即使最终可见性没变也要通知，把控件本地翻转的勾选态拉回真值。
            SyncRecordingPanelOpenFromController(forceNotify: true);
        }

        WireDockSkeleton(shell);
    }

    /// <summary>控制器状态事件 → 录制镜像。其他视图的状态变化与本镜像无关。</summary>
    private void OnViewStateChanged(string viewInstanceId)
    {
        var typeId = _viewController?.ResolveTypeId(viewInstanceId);

        if (string.Equals(typeId, "traceviewer", StringComparison.Ordinal))
        {
            if (DataContext is not AppShellViewModel shellVm || _viewController is null) return;

            var state = _viewController.StateOf(viewInstanceId);
            shellVm.UpdateTraceViewerState(state);

            // 内容已完全脱离（回滚 Close 成功 / 工厂失败）才释放当前 VM；
            // 内容仍存活时保留实例，等重试清理，不能用占位或 Dispose 丢掉真实视图。
            if (state == ViewInstanceState.Failed
                && !_viewController.FailureLeavesContentAttached(viewInstanceId))
            {
                shellVm.DisposeCurrentTraceViewer();
            }
            return;
        }

        if (string.Equals(typeId, "record", StringComparison.Ordinal))
            SyncRecordingPanelOpenFromController();
    }

    /// <summary>把控制器里的录制视图可见性回写到工具栏镜像。</summary>
    private void SyncRecordingPanelOpenFromController(bool forceNotify = false)
    {
        if (DataContext is not AppShellViewModel shell || _viewController is null) return;
        shell.SyncRecordingPanelOpen(
            _viewController.StateOf("record") == ViewInstanceState.Visible,
            forceNotify);
    }

    /// <summary>
    /// 接收 VM 的激活意图并落到停靠壳。与 <see cref="OnShellPropertyChanged"/> 的区别：
    /// 这里按 <b>viewTypeId</b> 激活，调用方已经解析好 ID，不再查 Tab 下标。
    /// </summary>
    private void OnViewActivated(string viewTypeId) => ActivateMainView(viewTypeId);

    /// <summary>浮动窗标题栏 X：按类型关闭策略执行，失败写状态栏、不静默。</summary>
    private void OnFloatingCloseRequested(string viewInstanceId)
    {
        // 主窗退出时 owned 浮动窗会被级联关闭，不能再弹一次关闭确认。
        if (IsClosing) return;
        if (_viewController is null) return;

        try
        {
            var closed = _viewController.TryClose(viewInstanceId, ConfirmClose);
            if (!closed)
            {
                if (DataContext is AppShellViewModel shellVm
                    && _viewController.FailureReasonOf(viewInstanceId) is { } reason)
                {
                    shellVm.StatusMessage = $"关闭浮动视图失败：{reason}";
                }
                return;
            }
        }
        catch (Exception ex) when (DataContext is AppShellViewModel shell)
        {
            shell.StatusMessage = $"关闭浮动视图失败：{ex.Message}";
            // 失败路径到此为止：不能继续跑成功路径的镜像同步。
            return;
        }

        SyncRecordingPanelOpenFromController();
    }

    /// <summary>测试接缝：浮动窗 X 的真实事件源在库内部，测试无法直接触发。</summary>
    internal void RaiseFloatingCloseForTest(string viewInstanceId)
        => OnFloatingCloseRequested(viewInstanceId);

    /// <summary>激活停靠树里的视图（主区域与右栏共用同一条路径）。</summary>
    private void ActivateMainView(string viewInstanceIdOrTypeId)
        => TryActivateMainView(viewInstanceIdOrTypeId);

    /// <summary>
    /// <see cref="ActivateMainView"/> 的布尔版本（4e-3）：AI 证据链接与 UDS 事务
    /// 回跳需要知道激活**是否真的发生**。
    /// <para>
    /// 原方法在「控制器/目录/宿主未初始化」「目标 ID 不可解析」时静默 return、
    /// catch 后写状态栏再 return——调用方无法区分成功与失败。这里各分支返回
    /// false，成功返回 true；原有上报行为保持不变（<see cref="ActivateMainView"/>
    /// 直接委托，行为零变化）。
    /// </para>
    /// </summary>
    private bool TryActivateMainView(string viewInstanceIdOrTypeId)
    {
        if (_viewController is null || _viewRegistry is null || DockHost is null) return false;
        // 2c：参数可能是实例 ID（trace#2），也可能是类型 ID（trace —— 主标签索引桥接、
        // 菜单命令都按类型 ID 走）。类型 ID 且树里已有该类型的实例时，激活那个实例，
        // 不能凭空新建——否则「用户移除过基础实例、只留 trace#2」会被这里复活。
        var viewInstanceId = ResolveInstanceForActivation(viewInstanceIdOrTypeId);
        if (viewInstanceId is null) return false;

        try
        {
            // 第 7 批：首次物化的浮动视图由宿主新建 anchorable，标题会退回原始
            // 实例 ID（"hil"/"script"/"ecu.editor"），脏标记桥也不认识这个新锚点。
            // 记下是否首次创建，成功激活后补一次骨架接线。
            var existedBefore = _viewController.StateOf(viewInstanceId)
                is ViewInstanceState.Visible or ViewInstanceState.Hidden;

            _viewController.Activate(viewInstanceId);
            // 2c §3.9：激活可能刚刚物化了一个实例（恢复路径只登记映射、不建 VM，
            // VM 是首次激活时由工厂建的）。发布者必须在这里补建——只在「新建」路径
            // 挂 EnsureInstanceWiring 的话，恢复出来的 trace#2 点开后没有发布者，
            // 在它里面选中帧不会广播，2b 的 Trace→Signal 定位对它静默失效。
            EnsureInstanceWiring(viewInstanceId);
            // Task 15 / Ruling P24：只有首次物化（NotCreated/Removed/Failed 重试）
            // 才由生产壳通知协调器重放文档 state。Hidden/Visible 是唤回已有实例，
            // 重放会用文档 state 覆盖用户实时视口。必须用解析后的 instanceId。
            if (!existedBefore) WorkspaceCoordinator?.OnViewMaterialized(viewInstanceId);
            // 2c §3.5：激活成功后上报活动 Trace 实例，快捷键据此分派。
            ReportActiveTraceInstance(viewInstanceId);
            // 6b：菜单/代码路径激活录制视图后，工具栏镜像必须跟上。
            SyncRecordingPanelOpenFromController();
            if (!existedBefore && DataContext is AppShellViewModel shellVm)
            {
                // 补标题、脏标记桥与激活订阅；只对首次物化做，避免每次点标签
                // 都重建整套订阅。
                WireDockSkeleton(shellVm);
            }
            return true;
        }
        catch (Exception ex)
        {
            // 视图构造失败（如 WebView2 运行时缺失）不能让主窗口打不开。
            // 旧 TabControl 路径里这类异常由绑定引擎吞掉、只留下空标签；换壳后
            // 这里是显式调用，必须自己接住并**上报**：构造失败时控制器已记为 Failed
            // （下次激活会重试）；而 _host.Activate 抛异常时控制器**不改状态**（仍
            // Visible、真实视图仍挂载），ReportActivationFailure 不写占位——见其实现。
            ReportActivationFailure(viewInstanceId, ex);
            return false;
        }
    }

    /// <summary>
    /// <see cref="IViewPresenter"/>：把目标视图带到用户面前。
    /// <para>
    /// 仅激活停靠视图还不够——主窗口最小化（或不在前台）时用户同样看不到。
    /// 恢复最小化后的还原与 <c>Activate()</c> 的 OS 前台结果不做断言：
    /// 无头 CI 拿不到焦点，但「物化并激活停靠视图」这一步是可验证的。
    /// </para>
    /// </summary>
    bool IViewPresenter.TryPresent(string viewTypeId)
    {
        if (!TryActivateMainView(viewTypeId)) return false;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        return true;
    }

    private void OnViewInstanceRequested(ViewInstanceRequestKind kind)
    {
        switch (kind)
        {
            case ViewInstanceRequestKind.AddTrace:
                AddTraceInstance();
                return;
            case ViewInstanceRequestKind.RemoveActiveTrace:
                RemoveActiveTraceInstance();
                return;
        }
    }

    /// <summary>
    /// 2c：新建一个 trace 实例。先分配 ID（失败直接显示原因），再物化并激活；
    /// 物化失败要释放预留，不占名额（§3.3）。
    /// </summary>
    internal void AddTraceInstance()
    {
        if (DataContext is not AppShellViewModel shell) return;
        if (_viewController is null) return;

        if (!_viewController.TryAddInstance("trace", out var instanceId, out var rejection))
        {
            // §3.1：拒绝原因必须明确给到用户，不得静默忽略。
            shell.StatusMessage = rejection ?? "无法新建追踪实例";
            return;
        }

        try
        {
            _viewController.Activate(instanceId);
        }
        catch (Exception ex)
        {
            _viewController.ReleaseInstance(instanceId);
            ReportActivationFailure(instanceId, ex);
            return;
        }

        EnsureInstanceWiring(instanceId);
        WireDockSkeleton(shell);
        ReportActiveTraceInstance(instanceId);
    }

    /// <summary>2c：移除当前活动的追踪实例（显式 Remove，不是 Hide）。</summary>
    internal void RemoveActiveTraceInstance()
    {
        if (DataContext is not AppShellViewModel shell) return;
        if (_viewController is null) return;
        if (shell.ActiveTraceInstanceId is not { Length: > 0 } instanceId) return;

        bool closed;
        try
        {
            // 显式移除：策略覆盖为 Remove，与「关闭按钮 = 隐藏」区分开（§3.6）。
            closed = _viewController.TryClose(instanceId, _ => true, ViewClosePolicy.Remove());
        }
        catch (Exception ex)
        {
            ReportActivationFailure(instanceId, ex);
            return;
        }

        if (!closed)
        {
            if (_viewController.FailureReasonOf(instanceId) is { } reason)
                shell.StatusMessage = $"移除追踪实例失败：{reason}";
            return;
        }

        WireDockSkeleton(shell);
        shell.SetActiveTraceInstance(null, null);
    }

    /// <summary>测试接缝：与生产命令走同一条路径。</summary>
    internal void AddTraceInstanceForTest() => AddTraceInstance();

    /// <summary>测试接缝：立即保存布局（验证持久化的实例映射等）。</summary>
    internal void SaveLayoutForTest() => SaveLayout();

    internal void SetActiveTraceInstanceForTest(string instanceId, TraceViewModel vm)
        => (DataContext as AppShellViewModel)?.SetActiveTraceInstance(instanceId, vm);

    /// <summary>
    /// 2c §3.5：把「当前活动的 Trace 实例」告诉 VM，快捷键据此分派。
    /// <para>
    /// <b>只有主区域视图的激活才改变这个状态。</b>右栏激活必须完全不动它：
    /// 启动时 <see cref="EnsureRightViewActivated"/> 无条件激活一次右栏视图（send 或
    /// 持久化的右侧选中项），而主区域此时正显示 Trace。若右栏激活也上报，
    /// 启动后 Ctrl+P/L/E 会立刻全部失效——主区域明明就是 Trace。
    /// 同一个问题还会在每次点「信号」「发送」等右栏菜单后复现。
    /// </para>
    /// </summary>
    private void ReportActiveTraceInstance(string viewInstanceId)
    {
        if (DataContext is not AppShellViewModel shell) return;

        // 右栏视图：不改变「活动 Trace 实例」。主区域的可见视图没变，快捷键对象就不该变。
        var typeId = _viewController?.ResolveTypeId(viewInstanceId);
        if (typeId is not null
            && _viewRegistry?.TryGet(typeId, out var descriptor) == true
            && descriptor is { Category: WorkspaceDockLayoutBuilder.RightCategory })
        {
            return;
        }

        if (string.Equals(typeId, "trace", StringComparison.Ordinal)
            && DockHost?.IsAttached(viewInstanceId) == true
            && DockHost.GetViewModel(viewInstanceId) is TraceViewModel vm)
        {
            shell.SetActiveTraceInstance(viewInstanceId, vm);
            return;
        }

        shell.SetActiveTraceInstance(null, null);
    }

    /// <summary>
    /// 2c：把「激活意图」解析成具体实例 ID。
    /// <list type="bullet">
    ///   <item>参数是已登记的实例 ID → 原样返回。</item>
    ///   <item>参数是类型 ID 且树里已有该类型的实例 → 返回那个实例（优先未隐藏的）。</item>
    ///   <item>参数是类型 ID 但树里没有 → 原样返回，由 Materialize 建首个实例。</item>
    ///   <item>未知 → null。</item>
    /// </list>
    /// </summary>
    private string? ResolveInstanceForActivation(string instanceIdOrTypeId)
    {
        if (_viewController is null) return null;

        // 已登记的实例（trace / trace#2 / dbc …）直接可用。
        if (_viewController.ResolveTypeId(instanceIdOrTypeId) is { } mappedType
            && _viewController.TryGetOrdinal(instanceIdOrTypeId, out _))
        {
            return instanceIdOrTypeId;
        }

        if (_viewController.ResolveTypeId(instanceIdOrTypeId) is null) return null;

        // 类型 ID：在停靠树里找该类型的已有实例。
        var candidates = MainDock.Layout?.Descendents().OfType<LayoutAnchorable>()
            .Select(a => a.ContentId)
            .Where(id => id is { Length: > 0 })
            .Where(id => string.Equals(
                _viewController.ResolveTypeId(id!), instanceIdOrTypeId, StringComparison.Ordinal))
            .ToList();

        if (candidates is { Count: > 0 })
        {
            // 优先当前可见（未在自动隐藏区）的实例；否则取第一个。
            var visible = candidates.FirstOrDefault(id => FindAnchorable(id!)?.IsVisible == true);
            return visible ?? candidates[0];
        }

        // 树里没有该类型的实例：交给 Materialize 建首个。
        return instanceIdOrTypeId;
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

        if (_viewController?.FailureLeavesContentAttached(viewTypeId) == true)
        {
            // 真实 View 仍在宿主里：占位会把它永久遮住，重试也无法恢复。
            return;
        }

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
    /// <summary>
    /// 2c：关闭策略按**类型**解析（<c>trace#2</c> 不是 <c>"trace"</c>，直接 switch 会落默认）。
    /// </summary>
    private ViewClosePolicy ResolveClosePolicy(string viewInstanceId)
        => ResolveClosePolicyCore(
            _viewController?.ResolveTypeId(viewInstanceId),
            isLastLiveUds: _viewController is not null && IsLastLiveUdsInstance(viewInstanceId));

    /// <summary>
    /// 关闭策略的纯函数内核（§5.4/§5.2.3）。抽出来是为了能脱离 WPF 实例断言
    /// 「最后一个 uds.* 解析成什么」——这一条决定确认与领域停止是否发生，
    /// 靠读代码保证是不够的（复审 Critical：policy 漏 Confirm 位会让确认永不触发）。
    /// </summary>
    internal static ViewClosePolicy ResolveClosePolicyCore(string? viewTypeId, bool isLastLiveUds)
        => viewTypeId switch
        {
            // §5.4 典型组合：Trace 隐藏；Replay/Script 移除且停领域任务并确认。
            // Trace 的「移除」走显式命令（TryClose 的 policyOverride），不走这里。
            "trace" => ViewClosePolicy.Hide(),
            "replay" => ViewClosePolicy.RemoveWithStopAndConfirm(),
            "script" => ViewClosePolicy.RemoveWithStopAndConfirm(),
            // 7：HIL 关闭只收起界面，运行/试运行继续；停止走视图内 Stop/全局 Stop。
            "hil" => ViewClosePolicy.Hide(),
            // 7：编辑器关闭先确认；Reset 只在成功移除后由 ViewInstanceRemoved 执行，
            // 不放在 DomainStop，避免宿主 Close 失败时丢内容。
            "ecu.editor" => new ViewClosePolicy(CloseDestination.Remove, CloseModifier.Confirm),
            // 6b：关闭录制视图只是收起界面，绝不停录；全局 Stop 是唯一统一停止入口。
            "record" => ViewClosePolicy.Hide(),
            // 8：离线分析视图没有跨关闭任务；关闭即释放 VM 与图表内存。
            "traceviewer" => ViewClosePolicy.Remove(),
            // 第 6 批：Bench 关闭复用旧窗口语义（停表 + 清武装 + 锁回），
            // 旧窗口关闭没有确认，这里也不加 Confirm。
            "bench" => ViewClosePolicy.RemoveWithStop(),
            // §5.2.3：UDS 一族看「是不是最后一个」——最后一个才停 5 项。
            // **必须带 Confirm**：§5.3/§9.1 要求「最后一个恰好是 uds.flash 时（或刷写中）先确认」，
            // 而 TryClose 只在 policy 有 Confirm 位时才调确认委托。用 RemoveWithStop()
            // 会让刷写被静默中止——用户没有任何选择机会。
            // 空闲时 ConfirmClose 返回 true，不会产生多余打扰。
            // 注意「是不是最后一个」先于「是不是 flash」：关 uds.flash 本身时，
            // 若还有别的 uds.* 同伴，policy 是 Remove()，不停也不确认。
            { } t when t.StartsWith("uds.", StringComparison.Ordinal) =>
                isLastLiveUds
                    ? ViewClosePolicy.RemoveWithStopAndConfirm()
                    : ViewClosePolicy.Remove(),
            _ => ViewClosePolicy.Hide(),
        };

    /// <summary>
    /// 测试接缝：给定「是不是最后一个」，返回解析出的 policy。
    /// 与 <see cref="ResolveClosePolicyCore"/> 同源，不复制判定逻辑。
    /// </summary>
    internal static ViewClosePolicy ResolveClosePolicyForTest(
        string? viewTypeId, bool isLastLiveUds)
        => ResolveClosePolicyCore(viewTypeId, isLastLiveUds);

    /// <summary>
    /// 该实例是不是「最后一个存活的 uds.*」。判据见
    /// <see cref="WorkspaceViewController.HasOtherLiveInstanceOfType"/>：Visible 与 Hidden 都算活着。
    /// </summary>
    private bool IsLastLiveUdsInstance(string viewInstanceId)
    {
        if (_viewController is null) return false;
        foreach (var typeId in UdsViewTypeIds)
        {
            if (_viewController.HasOtherLiveInstanceOfType(viewInstanceId, typeId)) return false;
        }
        return true;
    }

    internal static readonly string[] UdsViewTypeIds =
        ["uds.session", "uds.did", "uds.routine", "uds.dtc", "uds.flash", "uds.logAnalysis"];

    /// <summary>
    /// 按视图分派的领域停止（§5.2.2）。**只负责停，不负责问**——确认已在
    /// <see cref="ConfirmClose"/> 里做过，且一定发生在停止之前。
    /// </summary>
    private void DomainStopForClose(string viewInstanceId)
    {
        var typeId = _viewController?.ResolveTypeId(viewInstanceId);
        if (typeId is null) return;

        if (DataContext is not AppShellViewModel shell) return;

        // 第 6 批：Bench 关闭走旧窗口的领域停止入口（停表 + 清武装 + 锁回）。
        if (string.Equals(typeId, "bench", StringComparison.Ordinal))
        {
            shell.BenchPanel?.OnWindowClosed();
            return;
        }

        // 7：脚本关闭发出停止请求。Stop 是请求语义，不在这里等待收尾；
        // 引擎真正结束前顶部状态仍按 IsRunning 显示。
        if (string.Equals(typeId, "script", StringComparison.Ordinal))
        {
            shell.ScriptViewModel.RequestStop();
            return;
        }

        if (!typeId.StartsWith("uds.", StringComparison.Ordinal)) return;

        StopUdsDomainForClose(shell.Uds);
        // 4e-4：真正的关闭/丢弃。StopForWindowClose 产生的 Report=null 被 tracker
        // 忽略，这里显式把已提交的离线源标成 unresolved（重开新报告会 MarkResolved）。
        _udsOfflineSourceTracker?.OnSourceClosed();
    }

    /// <summary>
    /// 关最后一个 UDS 视图时停掉 5 项领域工作（§5.4/§5.2.2）。抽成静态方法是为了
    /// 能脱离 WPF 实例断言「真的调到了这 5 项」——4b 删掉 <c>UdsWindow</c> 后，
    /// 这是<b>唯一</b>的关窗停止路径，靠读代码保证不够。
    /// <para>
    /// 顺序是会话 → 刷写 → DTC → 日志分析 → 通信参数轮询。会话先失效能防止
    /// 晚到的 0x27 握手把「已解锁」写回共享单例；刷写次之（它有原生句柄要释放）；
    /// 其余是取消类操作。
    /// </para>
    /// </summary>
    internal static void StopUdsDomainForClose(ViewModels.Uds.UdsViewModel uds)
    {
        ArgumentNullException.ThrowIfNull(uds);
        uds.Session.StopForWindowClose();
        uds.Flash.StopForWindowClose();
        uds.Dtc.StopForWindowClose();
        uds.LogAnalysis?.StopForWindowClose();
        uds.Params.StopPolling();
    }

    /// <summary>
    /// UDS 关闭的条件确认（§5.2.1）。返回 <c>null</c> = 不需要确认；非 null = 需要，
    /// 值是给用户看的原因（也是确认框正文的核心）。
    /// <para>
    /// 抽成静态纯函数：判定「什么时候该问」不依赖 WPF 实例，可以脱离窗口断言。
    /// 真正弹框由 <see cref="ConfirmClose"/> 做。
    /// </para>
    /// </summary>
    internal static string? ClosePromptReasonForTest(
        bool isUdsView, bool isLastLiveUds, bool isFlashing, bool hasUnsavedTransportEdits)
    {
        if (!isUdsView || !isLastLiveUds) return null;

        // 刷写优先：中止刷写比丢掉未应用的参数编辑严重得多。
        if (isFlashing)
            return "关闭最后一个诊断视图会立即中止正在进行的刷写。\n"
                 + "ECU 可能停留在编程会话，严重时需要重新刷写才能恢复。\n\n"
                 + "仍要关闭吗？";

        if (hasUnsavedTransportEdits)
            return "通信参数有未应用的编辑，关闭诊断会话视图会丢弃这些改动。\n\n"
                 + "仍要关闭吗？";

        return null;
    }

    /// <summary>
    /// 关闭确认理由（第 7 批）：在 UDS-only 判定之上补 Script / ECU Editor。
    /// 纯函数，测试可直驱。
    /// </summary>
    internal static string? ClosePromptReasonForView(
        string? viewTypeId,
        bool isScriptRunning,
        bool hasUnsavedScript,
        bool hasUnsavedEcuEditor,
        bool isUdsView,
        bool isLastLiveUds,
        bool isFlashing,
        bool hasUnsavedTransportEdits)
    {
        if (string.Equals(viewTypeId, "script", StringComparison.Ordinal))
        {
            var risks = new List<string>(2);
            if (isScriptRunning)
                risks.Add("• 脚本仍在运行：关闭会请求停止脚本。");
            if (hasUnsavedScript)
                risks.Add("• 脚本有未保存的修改：关闭后保留为草稿，但不会写入原文件。");
            return risks.Count == 0
                ? null
                : "关闭脚本视图：\n\n" + string.Join("\n", risks) + "\n\n仍要关闭吗？";
        }

        if (string.Equals(viewTypeId, "ecu.editor", StringComparison.Ordinal) && hasUnsavedEcuEditor)
        {
            return "ECU 脚本编辑器有未保存的修改：\n\n"
                 + "• 关闭会丢弃这些内容，且无法恢复。\n\n"
                 + "仍要关闭吗？";
        }

        return ClosePromptReasonForTest(
            isUdsView, isLastLiveUds, isFlashing, hasUnsavedTransportEdits);
    }

    /// <summary>
    /// 传给 <see cref="WorkspaceViewController.TryClose"/> 的确认委托。
    /// <para>
    /// 只在「关最后一个 uds.* 且有危险」时弹框。其余情况（Replay/Script 的 Confirm 修饰）
    /// 由 policy 决定是否走到这里——走到就说明该问。
    /// </para>
    /// </summary>
    private bool ConfirmClose(string viewInstanceId, ViewClosePolicy policy)
    {
        if (DataContext is not AppShellViewModel shell) return true;

        var typeId = _viewController?.ResolveTypeId(viewInstanceId);
        var isUdsView = typeId?.StartsWith("uds.", StringComparison.Ordinal) == true;

        var reason = ClosePromptReasonForView(
            typeId,
            isScriptRunning: shell.ScriptViewModel.IsEngineRunning,
            hasUnsavedScript: shell.ScriptViewModel.HasUnsavedChanges,
            hasUnsavedEcuEditor: shell.EcuEditor.HasUnsavedChanges,
            isUdsView: isUdsView,
            isLastLiveUds: isUdsView && IsLastLiveUdsInstance(viewInstanceId),
            isFlashing: shell.Uds.Flash.IsFlashing,
            hasUnsavedTransportEdits: shell.Uds.Params.HasUnsavedEdits);

        if (reason is null) return true;

        var title = typeId switch
        {
            "script" => "关闭脚本视图",
            "ecu.editor" => "关闭 ECU 编辑器",
            _ => shell.Uds.Flash.IsFlashing ? "刷写进行中" : "有未保存的编辑",
        };
        return Prompt.Confirm(title, reason, this);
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