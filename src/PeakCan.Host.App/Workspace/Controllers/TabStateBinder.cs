using System.ComponentModel;
using AvalonDock;
using AvalonDock.Layout;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;

namespace PeakCan.Host.App.Workspace.Controllers;

/// <summary>
/// 停靠标签状态绑定器：主标签选中同步、可见性显隐桥、脏标记桥与骨架激活订阅。
/// 把「VM 状态 ↔ 停靠树锚点」的双向同步从壳 code-behind 拆出来。
/// </summary>
internal sealed class TabStateBinder
{
    private readonly AppShell _shell;
    private AnchorableDirtyBridge? _dirtyBridge;

    public TabStateBinder(AppShell shell)
    {
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
    }

    /// <summary>恢复持久化索引期间暂停「索引 → 激活」桥。</summary>
    public bool SuppressTabIndexActivation { get; set; }

    /// <summary>
    /// 把当前 <see cref="AppShell.MainDock"/> 树接到上层状态上。每次 ApplyModel 重建骨架后都必须
    /// 重跑：旧 anchorable 已被丢弃，标题与事件订阅不会自动迁移。
    /// 运行时重新挂载的视图（隐藏后再次显示）也要重跑，才能补上标题/脏标记/激活订阅。
    /// </summary>
    public void WireDockSkeleton(AppShellViewModel shell)
    {
        ApplySkeletonTitles();
        // 评审 HIGH-2：持久化隐藏的主标签不能复活——直接从骨架里摘掉对应 anchorable。
        // 恢复快照也可能包含隐藏项，所以这里每次都执行。
        OmitHiddenMainTabs(shell);
        // 脏标记桥接在激活之前建立，恢复草稿的脚本在首次激活前就能显示圆点。
        _dirtyBridge?.Detach();
        _dirtyBridge = new AnchorableDirtyBridge(_shell.MainDock, shell.MainTabs);
        SubscribeSkeletonActivation();
    }

    /// <summary>
    /// Ctrl+1..5 / Ctrl+Shift+1..3 与菜单导航只改 VM 的选中索引；换壳后这些索引不再有
    /// TabControl 承接，这里把它们转成停靠树的激活调用。
    /// </summary>
    public void SubscribeMainTabSelection(AppShellViewModel shell)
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
            if (SuppressTabIndexActivation) return;
            var index = shell.SelectedMainTabIndex;
            if (index < 0 || index >= shell.MainTabs.Count) return;
            _shell.ActivateMainView(shell.MainTabs[index].ViewTypeId);
            return;
        }

        // Task 10：右栏 TabControl 已删除，ShowSend/ShowSignals/ShowStats 与恢复的
        // 右侧选中项都必须改由停靠树承接，否则快捷键会静默变成空操作。
        if (e.PropertyName == nameof(AppShellViewModel.SelectedRightTabIndex))
        {
            // 恢复期间由 EnsureRightViewActivated 统一激活，避免右栏先于
            // 主区域点亮（第 7 批 H1）。
            if (SuppressTabIndexActivation) return;
            var index = shell.SelectedRightTabIndex;
            if (index < 0 || index >= shell.RightTabs.Count) return;
            _shell.ActivateMainView(shell.RightTabs[index].ViewTypeId);
        }
    }

    /// <summary>Task 10：订阅 VM 的可见性桥接——实时隐藏/唤回主标签时折叠/恢复停靠视图。</summary>
    public void SubscribeMainTabVisibility(AppShellViewModel shell)
    {
        shell.MainTabVisibilityChanged -= OnMainTabVisibilityChanged;
        shell.MainTabVisibilityChanged += OnMainTabVisibilityChanged;
    }

    private void OnMainTabVisibilityChanged(string viewTypeId, bool visible)
    {
        if (_shell.ViewController is not { } controller) return;

        if (visible)
        {
            // MEDIUM-2：先把上次摘掉的空骨架原位插回，Materialize/Attach 才能就地填充，
            // 而不是在根面板新建窗格（那样停靠位置就丢了）。
            _shell.RestoreSkeletonSlot(viewTypeId);

            // Task 15 / Ruling P24：只有真正的首次物化（或移除后重建）才通知协调器
            // 重放文档 state；Hidden→Visible 是唤回已有 VM，不得覆盖实时视口。
            var before = controller.StateOf(viewTypeId);

            try
            {
                // 与旧菜单一致：重新勾选只恢复可见，不抢当前焦点，所以走 Materialize
                // （Hidden → Show；NotCreated → 创建并挂载）而不是 Activate。
                controller.Materialize(viewTypeId);
            }
            catch (Exception ex)
            {
                _shell.ReportActivationFailure(viewTypeId, ex);
                return;
            }

            // 重新挂载的视图不在原骨架里：补标题、脏标记桥与激活订阅。
            if (_shell.DataContext is AppShellViewModel shell) WireDockSkeleton(shell);

            if (before is ViewInstanceState.NotCreated or ViewInstanceState.Removed)
                _shell.WorkspaceCoordinator?.OnViewMaterialized(viewTypeId);
            return;
        }

        switch (controller.StateOf(viewTypeId))
        {
            case ViewInstanceState.Visible:
                // §5.4 Hide：折叠到自动隐藏区，保留实例与后台任务。
                try
                {
                    controller.SetVisible(viewTypeId, visible: false);
                }
                catch (Exception ex)
                {
                    // 承载树折叠失败不能静默吞掉：实例仍在，但用户以为已隐藏。
                    _shell.ReportActivationFailure(viewTypeId, ex);
                }
                return;
            case ViewInstanceState.Hidden:
            case ViewInstanceState.Removed:
                return;
            default:
                // NotCreated/Failed：没有实例可折叠，但空的骨架标签仍在树里。
                // 直接摘掉（否则菜单显示“已隐藏”、标签却还看得见），并记住原位置，
                // 重新显示时由 RestoreSkeletonSlot 放回原处（MEDIUM-2）。
                _shell.RemoveSkeletonAnchorable(viewTypeId, rememberSlot: true);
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
        if (_shell.MainDock.Layout is null) return;

        foreach (var anchorable in _shell.MainDock.Layout.Descendents().OfType<LayoutAnchorable>())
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
        if (_shell.IsTeardownActivationSuppressed) return;
        if (sender is not LayoutAnchorable { IsSelected: true, ContentId: { Length: > 0 } id }) return;
        if (_shell.DataContext is not AppShellViewModel shell) return;
        if (_shell.ViewController is null || _shell.ViewRegistry is null) return;
        // 2c：按实例→类型映射判断（trace#2 不在目录里，直接查会漏）。
        if (_shell.ViewController.ResolveTypeId(id) is null) return;

        // 内容缺失就补上。已在 Visible 的视图这一步是空操作。
        _shell.ActivateMainView(id);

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
        if (_shell.IsTeardownActivationSuppressed) return;
        // 只认「被激活」的锚点：切换标签时旧标签也会收到 IsActive=false。
        if (sender is not LayoutAnchorable { IsActive: true, ContentId: { Length: > 0 } id }) return;
        if (_shell.DataContext is not AppShellViewModel shell) return;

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
        if (_shell.ViewRegistry?.TryGet(id, out _) == true)
        {
            _shell.ActivateMainView(id);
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

    private void ApplySkeletonTitles()
    {
        if (_shell.MainDock.Layout is null || _shell.ViewRegistry is null) return;

        foreach (var anchorable in _shell.MainDock.Layout.Descendents().OfType<LayoutAnchorable>())
        {
            if (anchorable.ContentId is not { Length: > 0 } id) continue;

            // 2c：按实例→类型映射取标题；同类型第二个实例带序号（「追踪 2」）。
            if (_shell.ViewController?.ResolveTypeId(id) is not { } typeId) continue;
            if (_shell.ViewRegistry.TryGet(typeId, out var descriptor) != true || descriptor is null) continue;

            var ordinal = _shell.ViewController.TryGetOrdinal(id, out var o) ? o : 1;
            anchorable.Title = ordinal <= 1 ? descriptor.Title : $"{descriptor.Title} {ordinal}";
        }
    }

    /// <summary>
    /// 从骨架里移除已隐藏（持久化偏好）的主标签 anchorable。停靠库的 <c>Hide()</c>
    /// 是收进自动隐藏区，仍会留下一个标签条；这里要的是“用户看不到”，因此直接摘除。
    /// 会话中重新显示由可见性桥接负责（<see cref="OnMainTabVisibilityChanged"/>）。
    /// </summary>
    private void OmitHiddenMainTabs(AppShellViewModel shell)
    {
        foreach (var tab in shell.MainTabs)
        {
            if (!tab.IsVisible) _shell.RemoveSkeletonAnchorable(tab.ViewTypeId);
        }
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
