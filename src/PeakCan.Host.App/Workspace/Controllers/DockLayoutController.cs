using System.IO;
using System.Windows;
using System.Windows.Controls;
using AvalonDock.Layout;
using Serilog;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;

namespace PeakCan.Host.App.Workspace.Controllers;

/// <summary>
/// 停靠布局控制器：布局恢复/保存、骨架锚点与可见性/宽度换算。
/// 状态（骨架槽、恢复候选、活动 anchor、失败原因）归本类持有，壳只保留宿主与激活分派。
/// </summary>
internal sealed class DockLayoutController
{
    private readonly AppShell _shell;
    private DockModel? _dockModel;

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

    public DockLayoutController(AppShell shell)
    {
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
    }

    /// <summary>最近一次停靠布局恢复失败的原因；成功或没有存档时为 null。</summary>
    public string? DockRestoreFailure { get; private set; }

    /// <summary>当前布局模型（初始化/恢复/保存回写）。</summary>
    public DockModel? Model
    {
        get => _dockModel;
        set => _dockModel = value;
    }

    internal HashSet<string> RejectedMainViewsThisRestore => _rejectedMainViewsThisRestore;

    /// <summary>骨架整体替换后清掉指向旧树的运行时槽位与恢复活动项。</summary>
    internal void ClearRuntimeSlots()
    {
        _skeletonSlots.Clear();
        _restoredActiveAnchorIds.Clear();
    }

    internal bool HasModel => _dockModel is not null;

    /// <summary>旧右栏宽度字段的默认值（旧 XAML 的列宽 300px）。</summary>
    private const double DefaultRightPanelPixelWidth = 300;

    /// <summary>P2-6: apply the persisted layout (right-panel width + tab
    /// selection) onto the shell. Silent no-op when the store is null, the
    /// _shell.DataContext is not a real <see cref="AppShellViewModel"/>, or no
    /// state has been saved yet.</summary>
    internal void RestoreLayout()
    {
        if (_shell.LayoutStateStore is null || _shell.DataContext is not AppShellViewModel shell) return;
        var s = _shell.LayoutStateStore.Get();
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
        if (_shell.TabStateBinder is { } tabState) tabState.SuppressTabIndexActivation = true;
        try
        {
            shell.RestoreVisibleMainTabs(s.VisibleMainTabs);
            shell.IsCompactTables = s.CompactTables;
            shell.SelectedMainTabIndex = s.SelectedMainTabIndex;
            shell.SelectedRightTabIndex = s.SelectedRightTabIndex;
        }
        finally
        {
            if (_shell.TabStateBinder is { } tabStateAfter) tabStateAfter.SuppressTabIndexActivation = false;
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
        if (_shell.DockHost is not AvalonDockWorkspaceHost host) return false;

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
            _shell.TabStateBinder?.WireDockSkeleton(shell);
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
            _shell.LayoutStateStore?.Set(state with { DockLayoutJson = null });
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
        if (_shell.ViewController is null || _shell.ViewRegistry is null) return;

        _shell.ViewController.ResetInstances();

        var persisted = InstanceTypeMap.Deserialize(state.InstanceTypes);
        if (persisted.Count > 0)
        {
            foreach (var alloc in persisted)
                _shell.ViewController.AdoptInstance(alloc.InstanceId, alloc.ViewTypeId, alloc.Ordinal);
            return;
        }

        // 旧文件：目录里每个类型各有一个实例，ID 就是类型 ID（§5.1 约定）。
        // 4e-2：跳过 Hidden——它默认不存在，给它登记实例会污染下一次保存的
        // InstanceTypes，让升级用户的存档里凭空多出一条 ai 记录。
        // Floating 不跳过：它需要实例才能被用户从菜单重新打开。
        foreach (var descriptor in _shell.ViewRegistry.MenuItems())
        {
            if (descriptor.DefaultPlacement == DefaultPlacement.Hidden) continue;
            _shell.ViewController.AdoptInstance(descriptor.ViewTypeId, descriptor.ViewTypeId, 1);
        }
    }

    /// <summary>为当前停靠骨架里的每个视图登记实例（默认骨架与恢复失败回退都走这里）。</summary>
    internal void RegisterDefaultSkeletonInstances()
    {
        if (_shell.ViewController is null || _dockModel is null) return;
        _shell.ViewController.ResetInstances();
        foreach (var id in WorkspaceDockLayoutBuilder.FlattenIds(_dockModel.Root))
        {
            if (_shell.ViewController.ResolveTypeId(id) is not { } typeId) continue;
            _shell.ViewController.AdoptInstance(id, typeId, ordinal: 1);
        }
    }

    /// <summary>剪掉恢复快照里不在当前主区域目录中的视图 id（版本降级 / 目录变更）。</summary>
    private void PruneRestoredViewsOutsideCatalog(DockModel model)
    {
        if (_shell.ViewRegistry is null || model.Root is null) return;

        // FlattenIds 返回新列表，循环中通过 Close 改树是安全的。
        foreach (var id in WorkspaceDockLayoutBuilder.FlattenIds(model.Root))
        {
            // 2c：按实例→类型映射判断，不能直接拿实例 ID 查目录（trace#2 查不到）。
            if (_shell.ViewController?.ResolveTypeId(id) is null) model.Close(id);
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
        if (_shell.ViewRegistry is null) return;

        foreach (var descriptor in _shell.ViewRegistry.MenuItems())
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
                _shell.ViewController?.ResolveTypeId(p), descriptor.ViewTypeId, StringComparison.Ordinal));
            if (alreadyPresent) continue;
            if (!IsViewVisible(shell, descriptor)) continue;
            // 2c §3.6：映射存在时它是权威清单。**只对多实例视图**生效——
            // 单实例视图（trace 以外）没有「被全部移除」这种状态，映射里缺席只可能是
            // 快照本身漏了它（浮动视图不在快照里），那正是并集要补回的。
            // 多实例视图缺席映射 = 用户移除了它的全部实例，不得补回。
            if (authoritative
                && descriptor.InstancePolicy == ViewInstancePolicy.Multiple
                && !_shell.ViewController!.Allocations.Any(a => string.Equals(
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
            var target = present.FirstOrDefault(t => _shell.ViewRegistry.TryGet(t, out _));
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
            _shell.ViewRegistry!.TryGet(id, out var descriptor)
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

    /// <summary>
    /// 启动恢复的候选序列：
    /// 1. 主区域活动 anchor（用户上次停靠并激活的视图）；
    /// 2. 存档里的 <see cref="AppShellViewModel.SelectedMainTabIndex"/>；
    /// 3. 其余可见的 Docked 主视图。
    /// 重复项由调用方去重；本方法只负责排序，不负责排除集。
    /// </summary>
    internal IEnumerable<string> MainViewRestoreCandidates(AppShellViewModel shell)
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
        else if (_shell.MainDock.Layout is { } layout)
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
        if (_shell.ViewController?.ResolveTypeId(id) is not { } typeId) return false;
        if (_shell.ViewController.IsRightPanelView(id)) return false;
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

    /// <summary>P2-6: capture the current layout and persist it. Silent
    /// no-op when the store is null or the _shell.DataContext is not a real
    /// <see cref="AppShellViewModel"/>.</summary>
    internal void SaveLayout()
    {
        if (_shell.LayoutStateStore is null || _shell.DataContext is not AppShellViewModel shell) return;

        // §5.3：承载库当前树才是运行时真相，_dockModel 只是启动时的快照。
        // 保存前必须回写，否则用户的拖动/重排会在重启后消失（评审 A5，静默数据丢失）。
        if (_shell.DockHost is AvalonDockWorkspaceHost avalon)
        {
            _dockModel = AvalonDockLayoutSnapshot.Capture(avalon.Manager);
        }

        _shell.LayoutStateStore.Set(new LayoutStateDto(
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
                _shell.ViewController?.Allocations ?? Array.Empty<InstanceAllocation>())));
    }

    /// <summary>
    /// 从当前停靠树换算旧右栏宽度字段（§8.4 迁移输入）。找不到“主区域 | 右栏”
    /// 分屏时沿用上次持久化的值——这个字段不允许退化为 0。
    /// </summary>
    private double ResolveRightPanelWidth()
    {
        if (_shell.ViewRegistry is not null
            && LegacyLayoutMigration.TryGetRightPanelRatio(_dockModel?.Root, _shell.ViewRegistry, out var ratio)
            && ratio > 0)
        {
            var totalWidth = DockTotalWidth();
            if (totalWidth > 0) return ratio * totalWidth;
        }

        var previous = _shell.LayoutStateStore?.Get()?.RightPanelWidth ?? DefaultRightPanelPixelWidth;
        return previous > 0 && double.IsFinite(previous) ? previous : DefaultRightPanelPixelWidth;
    }

    /// <summary>停靠树可用于像素/比例换算的宽度（像素）。窗口尚未布局时退回窗口宽度。</summary>
    internal double DockTotalWidth()
    {
        var actual = _shell.MainDock.ActualWidth;
        if (actual > 0 && double.IsFinite(actual)) return actual;

        return _shell.Width > 0 && double.IsFinite(_shell.Width) ? _shell.Width : 1280;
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
        var split = FindHorizontalSplit(_shell.MainDock.Layout?.RootPanel);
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
    /// §8.4：把旧 <c>layout.json</c> 的右栏像素宽度换算成默认骨架的分隔比例。
    /// 只在目录默认骨架上调用；存档里的停靠快照有自己的比例，那是用户最后一次拖动的
    /// 真相，不能被旧字段覆盖。
    /// </summary>
    internal void ApplyLegacyRightPanelWidth(DockModel model)
    {
        if (_shell.ViewRegistry is null) return;

        var savedWidth = _shell.LayoutStateStore?.Get()?.RightPanelWidth ?? DefaultRightPanelPixelWidth;
        if (!double.IsFinite(savedWidth)) return;

        var ratio = LegacyLayoutMigration.RightPanelWidthToRatio(savedWidth, DockTotalWidth());
        if (!LegacyLayoutMigration.ApplyRightPanelRatio(model, _shell.ViewRegistry, ratio))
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
        if (_shell.MainDock.Layout is { } layout)
        {
            foreach (var anchorable in layout.Descendents().OfType<LayoutAnchorable>())
            {
                if (anchorable.ContentId is not { Length: > 0 } id) continue;
                if (_shell.ViewController?.ResolveTypeId(id) is not { } typeId) continue;
                // 右栏视图不是主区域兜底候选。
                if (_shell.ViewController.IsRightPanelView(id)) continue;
                if (!IsMainViewVisible(shell, typeId)) continue;
                if (_shell.ViewController.StateOf(id) == ViewInstanceState.Failed) continue;
                yield return id;
            }
        }

        for (var i = 0; i < shell.MainTabs.Count; i++)
        {
            var tab = shell.MainTabs[i];
            if (!tab.IsVisible) continue;
            if (_shell.ViewRegistry?.TryGet(tab.ViewTypeId, out _) != true) continue;
            // 第 7 批：Floating/Hidden 视图不是启动激活候选，避免空工作区
            // 被浮动脚本兜底弹出。
            if (!IsDockedByDefault(tab.ViewTypeId)) continue;
            if (_shell.ViewController?.StateOf(tab.ViewTypeId) == ViewInstanceState.Failed) continue;
            yield return tab.ViewTypeId;
        }
    }

    internal bool IsViewInCurrentDockTree(string viewTypeId)
    {
        if (_shell.MainDock.Layout is null) return false;
        foreach (var anchorable in _shell.MainDock.Layout.Descendents().OfType<LayoutAnchorable>())
        {
            if (anchorable.ContentId is not { Length: > 0 } id) continue;
            if (string.Equals(_shell.ViewController?.ResolveTypeId(id), viewTypeId, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal bool IsDockedByDefault(string viewTypeId)
        => _shell.ViewRegistry?.TryGet(viewTypeId, out var descriptor) == true
           && descriptor is not null
           && descriptor.DefaultPlacement == DefaultPlacement.Docked;

    /// <summary>
    /// 从停靠树中摘掉某个视图的空骨架 anchorable；窗格因此变空时一并移除。
    /// <para>
    /// <paramref name="rememberSlot"/> 为 true 时记录原窗格/索引/anchorable 对象，
    /// 供 <see cref="RestoreSkeletonSlot"/> 原位插回。只在**运行时隐藏**时记录：
    /// 启动期摘除后骨架可能被存档快照整体替换，旧窗格引用会失效。
    /// </para>
    /// </summary>
    internal void RemoveSkeletonAnchorable(string viewInstanceId, bool rememberSlot = false)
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
    internal bool RestoreSkeletonSlot(string viewInstanceId)
    {
        if (!_skeletonSlots.Remove(viewInstanceId, out var slot)) return false;
        if (slot.Pane.Parent is null) return false; // 窗格已被空回收，无法原位恢复
        if (FindAnchorable(viewInstanceId) is not null) return true;

        var index = Math.Clamp(slot.Index, 0, slot.Pane.ChildrenCount);
        slot.Pane.InsertChildAt(index, slot.Anchorable);
        return true;
    }

    /// <summary>按视图实例 id 找到骨架 anchorable；找不到返回 null。</summary>
    internal LayoutAnchorable? FindAnchorable(string viewInstanceId)
    {
        if (_shell.MainDock.Layout is null) return null;

        foreach (var anchorable in _shell.MainDock.Layout.Descendents().OfType<LayoutAnchorable>())
        {
            if (string.Equals(anchorable.ContentId, viewInstanceId, StringComparison.Ordinal))
                return anchorable;
        }

        return null;
    }

    /// <summary>
    /// 在停靠骨架建立前恢复持久化的主标签可见子集（评审 HIGH-2）。没有存档/没有
    /// _shell.LayoutStateStore 时保持默认全可见。RestoreLayout 稍后会再次恢复（幂等）。
    /// </summary>
    internal void ApplyPersistedVisibility()
    {
        if (_shell.DataContext is not AppShellViewModel shell) return;
        var state = _shell.LayoutStateStore?.Get();
        if (state is null) return;

        shell.RestoreVisibleMainTabs(state.VisibleMainTabs);
    }

    /// <summary>P2-6 测试挂钩：从测试代码注入布局（真实操作由用户拖分隔条 / 切 tab 完成，
    /// 本方法让 STA 测试直接驱动保存路径）。
    /// Visible to PeakCan.Host.App.Tests via InternalsVisibleTo.</summary>
    internal void TestSetLayout(double rightPanelWidth, int mainTab, int rightTab)
    {
        ApplyRightPanelWidthToLiveTree(rightPanelWidth);
        if (_shell.DataContext is AppShellViewModel shell)
        {
            shell.SelectedMainTabIndex = mainTab;
            shell.SelectedRightTabIndex = rightTab;
        }
    }
}
