using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;

namespace PeakCan.Host.App.Workspace.Docking;

/// <summary>
/// 视图实例控制器（§5.1/§5.2/§5.4）：唯一知道每个实例当前状态的地方。
/// <para>
/// 职责：状态机维护、<b>解析 → Materialize → 激活</b>的顺序保证、关闭动作编排。
/// 宿主只负责承载，不承担状态判断。
/// </para>
/// <para>
/// 2c：实例身份不再等价于类型 ID。<see cref="ViewInstanceAllocator"/> 维护
/// <c>instanceId → (typeId, ordinal)</c> 的显式映射，所有「按 ID 查目录」的地方
/// 都改为「先查映射得 typeId，再查目录」（§3.3/§3.4）。
/// </para>
/// </summary>
public sealed class WorkspaceViewController
{
    private readonly WorkspaceViewRegistry _registry;
    private readonly IWorkspaceDockHost _host;
    private readonly Func<string, ViewClosePolicy> _closePolicyResolver;
    private readonly Action<string> _domainStop;
    private readonly ViewInstanceAllocator _allocator = new();
    private readonly Dictionary<string, ViewInstanceState> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _failures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FailedClosure> _failedClosures = new(StringComparer.Ordinal);

    /// <summary>
    /// 失败实例的关闭结果缓存。只有控制器知道「失败后内容是否仍被宿主持有」，
    /// 壳不得根据宿主 <c>IsAttached</c> 自行推断。
    /// </summary>
    private sealed record FailedClosure(
        object? ViewModel, WorkspaceDockCloseResult Result, string Reason);

    /// <summary>
    /// 工作区专属实例：由工作区文件恢复、但当前构建的视图目录里没有的类型。
    /// <para>
    /// 目录（registry）仍是唯一入口来源，这类实例不能进目录——它们只是文件里的历史身份，
    /// 不是本构建支持的视图类型。控制器单独登记身份与工厂，物化时用合成的 descriptor。
    /// </para>
    /// </summary>
    private sealed record WorkspaceOnlyInstance(
        string TypeId, DefaultPlacement Placement, Func<ViewInstance> Factory, ViewDescriptor Descriptor);

    /// <summary>按实例 ID 登记的 workspace-only 实例（未知视图占位的唯一真值）。</summary>
    private readonly Dictionary<string, WorkspaceOnlyInstance> _workspaceOnly = new(StringComparer.Ordinal);

    public WorkspaceViewController(
        WorkspaceViewRegistry registry,
        IWorkspaceDockHost host,
        Func<string, ViewClosePolicy> closePolicyResolver,
        Action<string> domainStop)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _closePolicyResolver = closePolicyResolver ?? throw new ArgumentNullException(nameof(closePolicyResolver));
        _domainStop = domainStop ?? throw new ArgumentNullException(nameof(domainStop));
    }

    /// <summary>
    /// 兼容构造器：接受无参的领域停止委托，丢弃实例 ID。
    /// <para>
    /// 既有调用点（Trace 的显式移除、隐藏、非 UDS 的关闭测试）不关心「停的是哪个」，
    /// 保留这个重载让它们一行不改。真正需要按视图分派的调用点用上面的主构造器。
    /// </para>
    /// </summary>
    public WorkspaceViewController(
        WorkspaceViewRegistry registry,
        IWorkspaceDockHost host,
        Func<string, ViewClosePolicy> closePolicyResolver,
        Action domainStop)
        : this(registry, host, closePolicyResolver, DiscardInstanceId(domainStop))
    {
    }

    // 空检查必须在链式构造之前完成，所以包成静态方法而不是写在 ctor 体里
    // （ctor 体的代码在 this(...) 之后才执行，那时 null 已经被捕获进闭包）。
    private static Action<string> DiscardInstanceId(Action domainStop)
    {
        ArgumentNullException.ThrowIfNull(domainStop);
        return _ => domainStop();
    }

    /// <summary>
    /// 实例已从工作区移除（转入 <see cref="ViewInstanceState.Removed"/>）。
    /// <para>
    /// Hide 不触发——隐藏的实例还能唤回，它的订阅必须保留。
    /// 发布者/定位器据此 <c>Dispose</c>（子 spec §6.4 生命周期契约）。
    /// </para>
    /// </summary>
    public event Action<string>? ViewInstanceRemoved;

    /// <summary>
    /// 实例状态变化（Visible / Hidden / Removed / Failed）。壳用它把 toolbar 镜像、
    /// 菜单勾选这类外部呈现与控制器真值同步；Hide/关闭不触发 <see cref="ViewInstanceRemoved"/>，
    /// 只在状态事件里可见。
    /// </summary>
    public event Action<string>? ViewStateChanged;

    /// <summary>当前已登记的实例分配（标题、持久化映射都从这里取）。</summary>
    public IReadOnlyList<InstanceAllocation> Allocations => _allocator.Snapshot();

    public ViewInstanceState StateOf(string viewInstanceId)
        => _states.TryGetValue(viewInstanceId, out var s) ? s : ViewInstanceState.NotCreated;

    /// <summary>
    /// 2c：申请一个新实例并登记。失败时 <paramref name="rejection"/> 可直接显示给用户。
    /// 这里只分配 ID，不建视图——建视图仍走 <see cref="Materialize"/>。
    /// </summary>
    public bool TryAddInstance(string viewTypeId, out string instanceId, out string? rejection)
    {
        instanceId = "";
        if (!_registry.TryGet(viewTypeId, out var descriptor) || descriptor is null)
        {
            rejection = $"未登记的视图类型「{viewTypeId}」，目录是唯一入口来源";
            return false;
        }

        if (!_allocator.TryAllocate(
                viewTypeId, descriptor.InstancePolicy,
                ViewInstanceAllocator.DefaultMaxInstances, out var alloc, out rejection))
        {
            return false;
        }

        instanceId = alloc.InstanceId;
        return true;
    }

    /// <summary>
    /// 按实例 ID 解析类型 ID；解析不出返回 null（未知实例不得创建）。
    /// <para>
    /// 单实例视图的实例 ID 等于类型 ID，这是 §5.1 的<b>显式约定</b>，不是前缀猜测。
    /// </para>
    /// </summary>
    public string? ResolveTypeId(string instanceId)
    {
        // workspace-only 的类型不在目录里，分配器映射也可能指向一个目录查不到的类型；
        // 这是唯一能回答它身份的来源，必须先于 allocator 查询。
        if (_workspaceOnly.TryGetValue(instanceId, out var workspaceOnly))
            return workspaceOnly.TypeId;

        // 映射里的类型必须**回查目录**再返回。layout.json 可能由装有更多视图类型的旧构建写出；
        // 只信映射会让 prune 认为那个类型合法，留下一块无法关闭、无法激活的空白锚点
        // （旧代码按原始 ID 查目录，打不中这个洞）。解析不出来就当未知，交给 prune 剪掉。
        if (_allocator.TryResolve(instanceId, out var alloc))
            return _registry.TryGet(alloc.ViewTypeId, out _) ? alloc.ViewTypeId : null;

        return _registry.TryGet(instanceId, out _) ? instanceId : null;
    }

    /// <summary>
    /// 除了 <paramref name="viewInstanceId"/> 之外，是否还有**同类型**的存活实例。
    /// <para>
    /// 「存活」= <see cref="ViewInstanceState.Visible"/> 或 <see cref="ViewInstanceState.Hidden"/>。
    /// Hidden 算活着：实例保留、可唤回，它背后的在途工作（如 TesterPresent）仍在跑。
    /// NotCreated / Removed / Failed 都不算——没有后台任务可停。
    /// </para>
    /// <para>
    /// <b>按类型 ID 比对，不按实例 ID 前缀</b>：UDS 全是 Single 策略，实例 ID 恒等于类型 ID；
    /// 但前缀匹配在别的视图上会误判，类型比对才是语义正确的判据。
    /// </para>
    /// </summary>
    public bool HasOtherLiveInstanceOfType(string viewInstanceId, string viewTypeId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(viewInstanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(viewTypeId);

        foreach (var (instanceId, state) in _states)
        {
            if (string.Equals(instanceId, viewInstanceId, StringComparison.Ordinal)) continue;
            if (state is not (ViewInstanceState.Visible or ViewInstanceState.Hidden)) continue;
            if (string.Equals(ResolveTypeId(instanceId), viewTypeId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 视图实例的数据来源（3a-1）。解析不出类型时返回 null——顶部据此显示「—」，
    /// <b>不得</b>默认成 <see cref="ViewDataSource.Realtime"/>。
    /// <para>
    /// 本方法只回答「这个视图看的是什么数据」，不回答「它该不该影响顶部」。
    /// 右栏视图（发送/信号/统计）也是实时数据，所以这里如实返回 Realtime；
    /// 它是否参与顶部显示由 <see cref="IsRightPanelView"/> 决定。
    /// </para>
    /// </summary>
    public ViewDataSource? ResolveDataSource(string instanceId)
    {
        // 未知视图占位没有数据来源：顶部必须显示「—」，不得当成实时。
        if (_workspaceOnly.ContainsKey(instanceId)) return ViewDataSource.Unknown;

        var typeId = ResolveTypeId(instanceId);
        if (typeId is null) return null;

        // 本批规则刻意最小：只有 replay 是回放，traceviewer 是离线只读，其余一律实时。
        // 数据来源由视图类型决定，不由运行时状态决定——所以这里没有事件、
        // 没有 IViewDataSourceProvider。造一个没人触发的事件等于给 3a-2 造假扩展点。
        return typeId switch
        {
            "replay" => ViewDataSource.Replay,
            // 离线 ASC/BLF 分析，零总线写；顶部必须显示「离线只读」，
            // 不能沿用「除 replay 外一律实时」的规则。
            "traceviewer" => ViewDataSource.OfflineReadOnly,
            _ => ViewDataSource.Realtime,
        };
    }

    /// <summary>
    /// 该实例是否属于右栏。右栏与主区域在同一个停靠树里，激活「发送」/「统计」这类
    /// 右栏视图同样会触发宿主的 ActiveViewChanged。
    /// <para>
    /// <b>调用方必须据此「忽略」而不是「清空」</b>：顶部描述的是<b>主区域</b>正在看什么，
    /// 用户点右栏不该让它跳。这与「未知实例」是两回事——未知实例才该清空成「—」。
    /// 把两者混成一个 null 会让调用方无法执行正确的动作。
    /// </para>
    /// </summary>
    public bool IsRightPanelView(string instanceId)
    {
        // 占位一律按主区域处理：未知视图不参与右栏判定。
        if (_workspaceOnly.ContainsKey(instanceId)) return false;

        var typeId = ResolveTypeId(instanceId);
        if (typeId is null) return false;

        return _registry.TryGet(typeId, out var descriptor)
            && string.Equals(descriptor?.Category, WorkspaceDockLayoutBuilder.RightCategory,
                StringComparison.Ordinal);
    }

    /// <summary>实例序号（标题用）；未知实例返回 false。</summary>
    public bool TryGetOrdinal(string instanceId, out int ordinal)
    {
        if (_allocator.TryResolve(instanceId, out var alloc))
        {
            ordinal = alloc.Ordinal;
            return true;
        }

        ordinal = 1;
        return false;
    }

    /// <summary>恢复路径：登记快照里已存在的实例。</summary>
    public void AdoptInstance(string instanceId, string viewTypeId, int ordinal)
        => _allocator.Adopt(instanceId, viewTypeId, ordinal);

    /// <summary>实例被移除：释放名额。</summary>
    public void ReleaseInstance(string instanceId) => _allocator.Release(instanceId);

    /// <summary>
    /// 清空全部实例登记（恢复快照前用）。默认骨架的登记描述的是「默认布局」，
    /// 快照整棵树替换后那些登记就失效了；留着会让保存写回幽灵实例。
    /// </summary>
    public void ResetInstances() => _allocator.Reset();

    /// <summary>
    /// 登记一个工作区专属实例（工作区文件里的未知视图类型）。
    /// <para>
    /// 只登记身份与工厂，不动物理目录——目录仍保持本构建支持的视图数量。
    /// 物化时 <see cref="ResolveDescriptor"/> 返回合成的只读 descriptor；
    /// 关闭走 workspace-only 分支，跳过确认与领域停止。
    /// </para>
    /// </summary>
    public void RegisterWorkspaceOnlyInstance(
        string viewInstanceId, string viewTypeId, DefaultPlacement placement, Func<ViewInstance> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(viewInstanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(viewTypeId);
        ArgumentNullException.ThrowIfNull(factory);

        var descriptor = new ViewDescriptor(
            viewTypeId, viewTypeId, WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.ReadOnly, ViewInstancePolicy.Single, placement,
            _ => factory(), // ViewDescriptor.Factory 是 Func<string, ViewInstance>；workspace-only 忽略实例参数
            MenuOrder: int.MaxValue);
        _workspaceOnly[viewInstanceId] =
            new WorkspaceOnlyInstance(viewTypeId, placement, factory, descriptor);
    }

    /// <summary>该实例是否来自工作区文件、而当前构建的目录里没有对应类型。</summary>
    public bool IsWorkspaceOnly(string viewInstanceId)
        => _workspaceOnly.ContainsKey(viewInstanceId);

    /// <summary>
    /// 切换/打开工作区时重置全部文档派生状态：实例登记、状态机、失败缓存与
    /// workspace-only 注册。
    /// <para>
    /// 只清分配器不够：同一实例 ID 在新文档里可能仍是 <see cref="ViewInstanceState.Visible"/>，
    /// <see cref="Materialize"/> 会直接 return，新布局里的占位不会重建；
    /// 旧文档的占位 descriptor 也会串到新文档。
    /// </para>
    /// </summary>
    public void ResetForWorkspaceSwitch()
    {
        _allocator.Reset();
        _states.Clear();
        _failures.Clear();
        _failedClosures.Clear();
        _workspaceOnly.Clear();
    }

    /// <summary>
    /// 确保实例已挂载。NotCreated/Removed → 创建并 Attach；Hidden → 显示；
    /// Visible → 无操作；Failed → 重试：内容仍被宿主持有时只做清理性关闭，
    /// 已完全脱离时才重建新实例。
    /// <para>
    /// Visible/Hidden 快路径必须先向宿主确认附件仍在。停靠树重建（恢复出厂布局、
    /// 工作区切换）或外部关闭可能已把附件移除而控制器状态来不及同步；只信状态
    /// 会让 <see cref="Activate"/> 直接打到宿主并抛 "not attached"（生产症状：
    /// 点击标签无效、面板保持空白）。附件丢失时按 NotCreated 重建实例。
    /// </para>
    /// </summary>
    public void Materialize(string viewInstanceId)
    {
        var state = StateOf(viewInstanceId);
        var hostHasAttachment = _host.IsAttached(viewInstanceId);
        switch (state)
        {
            case ViewInstanceState.Visible when hostHasAttachment:
                return;
            case ViewInstanceState.Hidden when hostHasAttachment:
                _host.SetVisible(viewInstanceId, visible: true);
                SetState(viewInstanceId, ViewInstanceState.Visible);
                return;
        }

        // 状态仍记着可见/折叠、宿主却已无附件：这是"恢复一个已打开过的视图"，
        // 不是首次打开。下面按 NotCreated 重建，但不得重新套用 DefaultPlacement
        // （Floating 视图第一次打开会浮动，愈合时弹窗反而是布局漂移）。
        var recovering = state is ViewInstanceState.Visible or ViewInstanceState.Hidden;

        // 上次失败且内容仍存活：只复用该实例做清理性关闭。
        // 禁止工厂/Attach/激活/占位/直接 Dispose——内容不能在没有宿主的情况下被丢掉。
        // 必须放在 Visible/Hidden 快路径之后：TryClose 失败时状态仍是 Visible，
        // 此时重新激活只是把已有视图带到前台，不得再触发关闭。
        if (_failedClosures.TryGetValue(viewInstanceId, out var failed)
            && failed.Result == WorkspaceDockCloseResult.ContentRetained)
        {
            WorkspaceDockCloseResult cleanupResult;
            try
            {
                cleanupResult = _host.Close(viewInstanceId);
            }
            catch (Exception ex)
            {
                _failures[viewInstanceId] = $"关闭上次失败的视图时再次失败：{ex.Message}";
                _failedClosures[viewInstanceId] = failed with { Reason = _failures[viewInstanceId] };
                SetState(viewInstanceId, ViewInstanceState.Failed);
                throw;
            }

            if (cleanupResult == WorkspaceDockCloseResult.Closed)
            {
                // 内容已清理：结束该实例，壳收到 Removed 后释放 VM；下次打开建新实例。
                CompleteRemoval(viewInstanceId);
                throw new InvalidOperationException("上次失败的视图实例已清理，请重新打开该视图");
            }

            _failures[viewInstanceId] = "宿主仍未能关闭上次失败的视图；请重启应用";
            _failedClosures[viewInstanceId] = failed with { Reason = _failures[viewInstanceId] };
            SetState(viewInstanceId, ViewInstanceState.Failed);
            throw new InvalidOperationException(_failures[viewInstanceId]);
        }

        var descriptor = ResolveDescriptor(viewInstanceId);
        // 单实例视图首次物化时补登记（恢复链路之外的直接 Activate 路径）。
        var alreadyAllocated = _allocator.TryResolve(viewInstanceId, out _);
        if (!alreadyAllocated)
            _allocator.Adopt(viewInstanceId, descriptor.ViewTypeId, ordinal: 1);

        // 恢复布局可能已经把该视图放在停靠树里（用户上次把它停回并保存）。
        // 这种情况不能再按 DefaultPlacement 弹成浮动窗；只有「首次物化、
        // 骨架里本来没有它」才应用 Floating。
        var alreadyPlaced = _host.IsViewPlaced(viewInstanceId);

        ViewInstance? created = null;
        try
        {
            created = descriptor.Factory(viewInstanceId);
            _host.Attach(viewInstanceId, created.View, created.ViewModel);

            // §9.2/§9.3：Floating 是「首次打开时浮动」，不是「启动即打开」。
            // 附件丢失后的愈合同样不是首次打开，保持用户现有布局形态。
            if (descriptor.DefaultPlacement == DefaultPlacement.Floating
                && !alreadyPlaced && !recovering)
            {
                _host.Detach(viewInstanceId);
            }

            SetState(viewInstanceId, ViewInstanceState.Visible);
            _failures.Remove(viewInstanceId);
            _failedClosures.Remove(viewInstanceId);
        }
        catch (Exception ex)
        {
            // 回调统一按关闭结果决定「内容是否已脱离」：Close 抛异常一律视为
            // ContentRetained（接口契约），此时不得释放 VM，也不得丢掉实例名额。
            var reason = ex.Message;
            var closeResult = WorkspaceDockCloseResult.Closed;
            if (_host.IsAttached(viewInstanceId))
            {
                try
                {
                    closeResult = _host.Close(viewInstanceId);
                }
                catch (Exception rollback)
                {
                    reason += $"；回滚失败：{rollback.Message}";
                    closeResult = WorkspaceDockCloseResult.ContentRetained;
                }
            }

            if (closeResult == WorkspaceDockCloseResult.Closed)
            {
                // 内容已完全脱离：VM 可以释放，下次重试得到新实例。
                if (created?.ViewModel is IDisposable disposable) disposable.Dispose();
                _failedClosures.Remove(viewInstanceId);
            }
            else
            {
                _failedClosures[viewInstanceId] =
                    new FailedClosure(created?.ViewModel, WorkspaceDockCloseResult.ContentRetained, reason);
            }

            // 先写失败记录再发状态事件：壳收到 ViewStateChanged 时
            // FailureLeavesContentAttached 必须已可读。
            _failures[viewInstanceId] = reason;
            SetState(viewInstanceId, ViewInstanceState.Failed);
            // 2c §3.3：工厂/接入失败且内容已脱离时释放预留，不占名额。
            // 内容仍存活则保留名额，否则重试会撞「实例已存在」或换掉存活实例的身份。
            if (!alreadyAllocated && closeResult == WorkspaceDockCloseResult.Closed)
                _allocator.Release(viewInstanceId);
            throw;
        }
    }

    /// <summary>§5.2：先 Materialize 再激活。三步顺序不可颠倒。</summary>
    public void Activate(string viewInstanceId)
    {
        Materialize(viewInstanceId);
        _host.Activate(viewInstanceId);
    }

    public void SetVisible(string viewInstanceId, bool visible)
    {
        if (visible)
        {
            Materialize(viewInstanceId);
            _host.Activate(viewInstanceId);
            return;
        }

        if (StateOf(viewInstanceId) is not ViewInstanceState.Visible) return;
        if (!_host.IsAttached(viewInstanceId))
        {
            // 附件已被宿主丢弃（重建半途/外部关闭）：没有内容可折叠，
            // 只回正状态；下次唤回走 Materialize 的自愈重建。
            SetState(viewInstanceId, ViewInstanceState.Hidden);
            return;
        }

        _host.SetVisible(viewInstanceId, visible: false);
        SetState(viewInstanceId, ViewInstanceState.Hidden);
    }

    /// <summary>
    /// 关闭视图。返回是否真的执行了关闭——确认被取消时返回 false 且无副作用。
    /// <para>
    /// <paramref name="confirm"/> 拿到实例 ID 与已解析的策略：UDS 的确认条件是运行时
    /// 状态（是否刷写中、通信参数是否有未保存编辑），不拿到 ID 就没法判断。
    /// </para>
    /// <para>
    /// <paramref name="policyOverride"/> 供「显式移除」命令使用：Trace 的关闭按钮是 Hide
    /// （§3.6），只有显式移除才传 <c>ViewClosePolicy.Remove()</c>。
    /// </para>
    /// </summary>
    public bool TryClose(
        string viewInstanceId,
        Func<string, ViewClosePolicy, bool> confirm,
        ViewClosePolicy? policyOverride = null)
    {
        ArgumentNullException.ThrowIfNull(confirm);

        // 已移除的实例无物可关：不再解析策略、不弹确认、不重复领域停止。
        // 幂等返回 true——"关闭一个已经关掉的视图"即目标已达成。
        if (StateOf(viewInstanceId) is ViewInstanceState.Removed)
        {
            return true;
        }

        // 未知视图占位没有领域语义：不解析关闭策略、不弹确认、不执行 DomainStop。
        // 它的「关闭」只是把宿主里的占位摘掉并删掉登记，下次打开会建新的占位。
        if (_workspaceOnly.TryGetValue(viewInstanceId, out _))
        {
            WorkspaceDockCloseResult closeResult;
            try
            {
                closeResult = _host.Close(viewInstanceId);
            }
            catch (Exception ex)
            {
                RecordCloseFailure(viewInstanceId, ex.Message);
                throw;
            }

            if (closeResult == WorkspaceDockCloseResult.ContentRetained)
            {
                RecordCloseFailure(viewInstanceId, "宿主未能完全关闭未知视图占位");
                return false;
            }

            _workspaceOnly.Remove(viewInstanceId);
            CompleteRemoval(viewInstanceId);
            return true;
        }

        var policy = policyOverride ?? _closePolicyResolver(viewInstanceId);

        // §5.4：Confirm 是前置修饰。取消 → 什么都没发生。
        if (policy.Modifiers.HasFlag(CloseModifier.Confirm) && !confirm(viewInstanceId, policy))
        {
            return false;
        }

        if (policy.Destination == CloseDestination.Hide)
        {
            // 对从未出现过的实例，SetVisible 会提前返回；"关闭一个没出现过的视图"即无事可做，仍算成功。
            SetVisible(viewInstanceId, visible: false);
            return true;
        }

        if (policy.Modifiers.HasFlag(CloseModifier.DomainStop))
        {
            _domainStop(viewInstanceId);
        }

        WorkspaceDockCloseResult result;
        try
        {
            result = _host.Close(viewInstanceId);
        }
        catch (Exception ex)
        {
            RecordCloseFailure(viewInstanceId, ex.Message);
            // 契约：Close 抛错一律按 ContentRetained 处理，状态保持原值。
            throw;
        }

        if (result == WorkspaceDockCloseResult.ContentRetained)
        {
            RecordCloseFailure(viewInstanceId, "宿主未能完全关闭视图，内容仍保留");
            return false;
        }

        CompleteRemoval(viewInstanceId);
        return true;
    }

    /// <summary>
    /// 兼容重载：丢弃实例 ID。既有调用点（Trace 的显式移除、隐藏、非 UDS 的关闭测试）
    /// 不关心「关的是哪个」，保留这个重载让它们一行不改。
    /// </summary>
    public bool TryClose(
        string viewInstanceId,
        Func<ViewClosePolicy, bool> confirm,
        ViewClosePolicy? policyOverride = null)
        => TryClose(viewInstanceId, (_, policy) => confirm(policy), policyOverride);

    /// <summary>取失败原因，供错误占位显示。未失败返回 null。</summary>
    public string? FailureReasonOf(string viewInstanceId)
        => _failures.TryGetValue(viewInstanceId, out var reason) ? reason : null;

    /// <summary>
    /// 该实例的失败是否仍保留真实内容。
    /// <para>
    /// 壳据此决定能否 Dispose VM / 替换占位；判断只能来自控制器缓存，
    /// 不由壳或宿主 <c>IsAttached</c> 推断。
    /// </para>
    /// </summary>
    public bool FailureLeavesContentAttached(string viewInstanceId)
        => _failedClosures.TryGetValue(viewInstanceId, out var failure)
           && failure.Result == WorkspaceDockCloseResult.ContentRetained;

    /// <summary>
    /// Remove 的统一收尾：状态、失败记录、通知订阅者、释放分配名额。
    /// <para>
    /// <b>顺序不可颠倒</b>：订阅者（壳）用 <see cref="ResolveTypeId"/> 判断该实例属于哪个视图，
    /// 而该方法查的就是分配器。先 <c>Release</c> 再通知，<c>trace#2</c> 已经查不到类型，
    /// 壳的清理分支整段被跳过——发布者不释放、<c>DbcLoaded</c> 不退订、扇出不注销，
    /// 旧实例继续收帧直到会话结束（§3.6 明令禁止的形态）。先通知、后释放名额。
    /// </para>
    /// </summary>
    private void CompleteRemoval(string viewInstanceId)
    {
        SetState(viewInstanceId, ViewInstanceState.Removed);
        _failures.Remove(viewInstanceId);
        _failedClosures.Remove(viewInstanceId);
        ViewInstanceRemoved?.Invoke(viewInstanceId);
        _allocator.Release(viewInstanceId);
    }

    /// <summary>
    /// 记录一次关闭失败：宿主的 <see cref="WorkspaceDockCloseResult.ContentRetained"/>
    /// 或异常都表示内容仍存活，控制器必须缓存该事实供壳查询。
    /// </summary>
    private void RecordCloseFailure(string viewInstanceId, string reason)
    {
        _failures[viewInstanceId] = reason;
        // 只有仍挂在宿主里的内容才有 ViewModel 可保留；已脱离时内容随宿主消失。
        var vm = _host.IsAttached(viewInstanceId) ? _host.GetViewModel(viewInstanceId) : null;
        _failedClosures[viewInstanceId] =
            new FailedClosure(vm, WorkspaceDockCloseResult.ContentRetained, reason);
    }

    private void SetState(string viewInstanceId, ViewInstanceState state)
    {
        _states[viewInstanceId] = state;
        ViewStateChanged?.Invoke(viewInstanceId);
    }

    private ViewDescriptor ResolveDescriptor(string viewInstanceId)
    {
        // workspace-only 的合成 descriptor 先于一切目录/分配器查询：
        // 未知类型的实例 ID 在目录里永远查不到。
        if (_workspaceOnly.TryGetValue(viewInstanceId, out var workspaceOnly))
            return workspaceOnly.Descriptor;

        // 2c：先查实例→类型映射；查不到再看「实例 ID 就是类型 ID」的单实例约定。
        if (_allocator.TryResolve(viewInstanceId, out var alloc)
            && _registry.TryGet(alloc.ViewTypeId, out var mapped) && mapped is not null)
        {
            return mapped;
        }

        if (_registry.TryGet(viewInstanceId, out var direct) && direct is not null)
        {
            return direct;
        }

        throw new InvalidOperationException(
            $"view instance '{viewInstanceId}' has no matching view type in the registry; " +
            "目录是唯一入口来源，未登记的视图不得创建（§4.1）");
    }
}
