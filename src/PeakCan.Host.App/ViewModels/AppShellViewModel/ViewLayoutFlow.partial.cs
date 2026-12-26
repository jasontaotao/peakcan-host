using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace PeakCan.Host.App.ViewModels;

/// <summary>2c：实例级动作请求。壳负责把意图落到 <c>WorkspaceViewController</c>。</summary>
internal enum ViewInstanceRequestKind
{
    /// <summary>新建一个 trace 实例（上限与拒绝原因由控制器给出）。</summary>
    AddTrace,
    /// <summary>把当前活动的 trace 实例从工作区移除（区别于隐藏）。</summary>
    RemoveActiveTrace,
}

public sealed partial class AppShellViewModel
{
    // Flow: 主窗口的显示偏好——主标签可见子集 + 表格密度。
    // 两者都由 AppShell.SaveLayout / RestoreLayout 持久化到 layout.json。
    //
    // 主标签隐藏刻意**保持绝对索引**：MainTabs 全集不变，可见性由停靠壳承载
    // （AppShell 的可见性桥接会把隐藏视图从停靠树摘除/折叠）。这样
    // SelectedMainTabIndex、快捷键 Ctrl+1..5、持久化语义全部不变，
    // 不需要"逻辑索引 ↔ 可见索引"的映射——那种映射一旦和持久化/快捷键任一处漂移，
    // 就会出现"按 Ctrl+3 跳到别的页"。

    // ---------- 主标签可见子集 ----------

    private bool _showTraceTab = true;
    private bool _showDbcTab = true;
    private bool _showReplayTab = true;
    private bool _showXcpTab = true;

    /// <summary>工具 → 主标签 → 追踪。取消勾选即从标签栏隐藏（不影响数据）。</summary>
    public bool ShowTraceTab
    {
        get => _showTraceTab;
        set => SetMainTabVisible(TraceTabIndex, value, ref _showTraceTab, nameof(ShowTraceTab));
    }

    /// <summary>工具 → 主标签 → DBC。</summary>
    public bool ShowDbcTab
    {
        get => _showDbcTab;
        set => SetMainTabVisible(DbcTabIndex, value, ref _showDbcTab, nameof(ShowDbcTab));
    }

    /// <summary>工具 → 主标签 → 回放。</summary>
    public bool ShowReplayTab
    {
        get => _showReplayTab;
        set => SetMainTabVisible(ReplayTabIndex, value, ref _showReplayTab, nameof(ShowReplayTab));
    }

    // 第 7 批：ShowScriptTab 退役。脚本改为 Floating 后不再有主标签可控制；
    // MainTabs 里的脚本项只为脏标记与兼容索引保留，IsVisible 恒为 true。

    /// <summary>工具 → 主标签 → XCP（未注入 XcpViewModel 时该项不存在，始终不可见）。</summary>
    public bool ShowXcpTab
    {
        get => _showXcpTab;
        set => SetMainTabVisible(XcpTabIndex, value, ref _showXcpTab, nameof(ShowXcpTab));
    }

    /// <summary>是否注入了 XCP 主标签。没注入时菜单项要禁用（勾了也没有页可显示）。</summary>
    public bool HasXcpTab => MainTabs.Count > XcpTabIndex;

    /// <summary>
    /// 参与「主标签可见子集」的项数。脚本已改为 Floating（第 7 批），
    /// 不再属于可隐藏的主标签集合；若把它算进来，隐藏 DBC/Replay 后
    /// 「最后一个标签」守卫会误判 Script 仍是可见页而放行。
    /// </summary>
    private int VisibleMainTabCount()
        => MainTabs.Where((_, i) => i != ScriptTabIndex).Count(t => t.IsVisible);

    private int VisibleMainTabTotal()
        => Math.Max(0, MainTabs.Count - 1); // 排除 ScriptTabIndex

    private int FirstVisibleMainTabIndex()
    {
        for (var i = 0; i < MainTabs.Count; i++)
        {
            if (i == ScriptTabIndex) continue;
            if (MainTabs[i].IsVisible) return i;
        }
        // 全部 Docked 主标签都隐藏时允许空工作区；不得用浮动脚本兜底。
        return 0;
    }

    private void SetMainTabVisible(int index, bool value, ref bool field, string propertyName)
    {
        if (field == value) return;
        // 没注入 XCP 时第 5 项根本不存在——静默保持"不可见"，不要抛。
        if (index >= MainTabs.Count) return;
        // 脚本已退役为浮动视图，不再参与主标签可见性开关。
        if (index == ScriptTabIndex) return;

        if (!value && VisibleMainTabCount() <= 1)
        {
            // 菜单的复选项已经翻过去了，必须通知一次把它弹回来。
            StatusMessage = "至少要保留一个主标签";
            OnPropertyChanged(propertyName);
            return;
        }

        field = value;
        MainTabs[index].IsVisible = value;
        OnPropertyChanged(propertyName);

        // 藏掉的正是当前页 → 移到第一个可见页；否则内容区会停在一个没有标签头的页上。
        if (!value && SelectedMainTabIndex == index)
            SelectedMainTabIndex = FirstVisibleMainTabIndex();

        // Task 10：可见性是视图层真相，停靠壳只是承载。通知放在上面两条规则**之后**：
        // 守卫提前返回的分支不会走到这里（变更被拒就是什么都没发生），
        // 而选中项迁移已经完成，停靠壳看到的是最终一致的状态。
        RaiseMainTabVisibilityChanged(MainTabs[index].ViewTypeId, value);
    }

    /// <summary>
    /// 供 AppShell 订阅：主标签可见性变化时，通知停靠壳折叠/展开对应视图（§5.4 Hide）。
    /// 可见性是视图层真相，停靠壳是承载——本事件只做桥接，不改变 <see cref="TabSpec.IsVisible"/>。
    /// </summary>
    internal event Action<string, bool>? MainTabVisibilityChanged;

    /// <summary>
    /// 视图激活意图（§3.7）。停靠壳换壳后，<c>ShowSignals</c> 这类复合命令要打开多个视图，
    /// 而实际激活发生在 AppShell（它持有 <c>WorkspaceViewController</c>）。
    /// VM 只发意图，壳负责执行——这样 VM 不依赖 AvalonDock。
    /// </summary>
    internal event Action<string>? ViewActivated;

    /// <summary>测试接缝：让测试观察复合入口依次激活了哪些视图。</summary>
    internal event Action<string>? ViewActivatedForTest
    {
        add => ViewActivated += value;
        remove => ViewActivated -= value;
    }

    /// <summary>
    /// 公开的激活入口（4e-3 子 spec §4.1.1）。
    /// <para>
    /// <see cref="ViewActivated"/> 是 <c>internal event</c>——C# 事件只能在声明类型内
    /// 触发，壳无法直接 Invoke。这里是唯一合法的转发点；成败由壳的
    /// <c>TryActivateMainView</c> 判定（订阅是广播，VM 不参与成败）。
    /// </para>
    /// </summary>
    public void ActivateView(string viewTypeId)
        => ViewActivated?.Invoke(viewTypeId);

    /// <summary>
    /// 2c：实例级动作请求（新建 / 移除 Trace）。VM 不持有控制器，只发意图，壳执行。
    /// </summary>
    internal event Action<ViewInstanceRequestKind>? ViewInstanceRequested;

    /// <summary>VM 请求关闭当前活动视图。壳订阅并执行 TryClose（VM 不认识控制器）。</summary>
    internal event Action? CloseActiveViewRequested;

    /// <summary>没有聚焦/活动视图时无从关闭。</summary>
    private bool CanCloseActiveView() => !string.IsNullOrEmpty(FocusedViewInstanceId);

    [RelayCommand(CanExecute = nameof(CanCloseActiveView))]
    private void CloseActiveView() => CloseActiveViewRequested?.Invoke();

    private void RaiseViewInstanceRequested(ViewInstanceRequestKind kind)
        => ViewInstanceRequested?.Invoke(kind);

    private void RaiseMainTabVisibilityChanged(string viewTypeId, bool visible)
        => MainTabVisibilityChanged?.Invoke(viewTypeId, visible);

    /// <summary>
    /// 选中项落到隐藏标签上时的兜底（持久化恢复、外部直接赋值都会走到）。
    /// </summary>
    partial void OnSelectedMainTabIndexChanged(int value)
    {
        // ctor 早期 MainTabs 还没赋值（属性只读、一次性赋值），先放行。
        if (MainTabs is null || MainTabs.Count == 0) return;

        // 越界：layout.json 被手改 / 从 5 标签版本降级到 4 标签。TabControl 拿到非法
        // SelectedIndex 不会抛，但主区域会空白，而且退出时坏值又被写回去。
        if (value < 0 || value >= MainTabs.Count)
        {
            SelectedMainTabIndex = FirstVisibleMainTabIndex();
            return;
        }

        if (MainTabs[value].IsVisible) return;

        StatusMessage = $"「{MainTabs[value].Header}」标签已隐藏（工具 → 主标签 可恢复）";
        SelectedMainTabIndex = FirstVisibleMainTabIndex();
    }

    /// <summary>
    /// 右栏选中项落到非法索引时的兜底（与 <see cref="OnSelectedMainTabIndexChanged"/> 同款）。
    /// layout.json 被手改或从旧版本降级时，坏值不能静默留在 VM 里——保存时会被写回去。
    /// </summary>
    partial void OnSelectedRightTabIndexChanged(int value)
    {
        // ctor 早期 RightTabs 还没赋值（属性只读、一次性赋值），先放行。
        if (RightTabs is null || RightTabs.Count == 0) return;

        if (value < 0 || value >= RightTabs.Count)
        {
            StatusMessage = "右侧面板索引无效，已回到第一个面板";
            SelectedRightTabIndex = 0;
        }
    }

    /// <summary>菜单与快捷键共用的切换入口：隐藏的标签不切过去，只提示。</summary>
    internal bool TrySelectMainTab(int index)
    {
        if (index < 0 || index >= MainTabs.Count) return false;
        if (!MainTabs[index].IsVisible)
        {
            StatusMessage = $"「{MainTabs[index].Header}」标签已隐藏（工具 → 主标签 可恢复）";
            return false;
        }
        SelectedMainTabIndex = index;
        return true;
    }

    /// <summary>按稳定视图 ID 找主标签下标；找不到返回 -1。</summary>
    internal int FindMainTabIndexByViewTypeId(string viewTypeId)
    {
        for (var i = 0; i < MainTabs.Count; i++)
        {
            if (string.Equals(MainTabs[i].ViewTypeId, viewTypeId, StringComparison.Ordinal)) return i;
        }
        return -1;
    }

    /// <summary>按稳定视图 ID 找右栏下标；找不到返回 -1。</summary>
    internal int FindRightTabIndexByViewTypeId(string viewTypeId)
    {
        for (var i = 0; i < RightTabs.Count; i++)
        {
            if (string.Equals(RightTabs[i].ViewTypeId, viewTypeId, StringComparison.Ordinal)) return i;
        }
        return -1;
    }

    /// <summary>
    /// §4.1：快捷键与菜单按稳定 ID 唤回视图。索引解析保留为内部实现细节——
    /// 调用方不得再按下标导航，否则插标签时会静默跳错页。
    /// </summary>
    internal bool TryNavigate(string viewTypeId)
    {
        var index = FindMainTabIndexByViewTypeId(viewTypeId);
        if (index < 0)
        {
            StatusMessage = $"未知视图「{viewTypeId}」";
            return false;
        }
        return TrySelectMainTab(index);
    }

    /// <summary>持久化：全部可见时返回 null（旧 layout.json 缺字段同样表示"全显示"）。</summary>
    internal string? PersistedVisibleMainTabs()
        => VisibleMainTabCount() == VisibleMainTabTotal()
            ? null
            : string.Concat(MainTabs
                .Where((t, i) => i != ScriptTabIndex && t.IsVisible)
                .Select(t => t.Key));

    /// <summary>
    /// 恢复持久化的可见子集。未知 key / 空串直接忽略——宁可回到"全显示"，
    /// 也不要把所有标签藏光（那会得到一个空标签栏且无从恢复）。
    /// 第 7 批：脚本 key（S）被忽略，脚本项恒可见（Floating 视图不参与该子集）。
    /// </summary>
    internal void RestoreVisibleMainTabs(string? keys)
    {
        if (string.IsNullOrEmpty(keys)) return;

        var wanted = new HashSet<char>(keys);
        if (!MainTabs.Where((_, i) => i != ScriptTabIndex)
                .Any(t => t.Key.Length > 0 && wanted.Contains(t.Key[0]))) return;

        for (var i = 0; i < MainTabs.Count; i++)
        {
            if (i == ScriptTabIndex)
            {
                MainTabs[i].IsVisible = true;
                continue;
            }
            var visible = MainTabs[i].Key.Length > 0 && wanted.Contains(MainTabs[i].Key[0]);
            MainTabs[i].IsVisible = visible;
            SetShowField(i, visible);
        }

        OnPropertyChanged(nameof(ShowTraceTab));
        OnPropertyChanged(nameof(ShowDbcTab));
        OnPropertyChanged(nameof(ShowReplayTab));
        OnPropertyChanged(nameof(ShowXcpTab));

        // 只修"选中了隐藏页"；越界由 OnSelectedMainTabIndexChanged 统一兜底，
        // 这里不做无边界索引访问（调用顺序一变就会抛）。
        if (SelectedMainTabIndex >= 0 && SelectedMainTabIndex < MainTabs.Count
            && !MainTabs[SelectedMainTabIndex].IsVisible)
        {
            SelectedMainTabIndex = FirstVisibleMainTabIndex();
        }
    }

    private void SetShowField(int index, bool value)
    {
        switch (index)
        {
            case TraceTabIndex: _showTraceTab = value; break;
            case DbcTabIndex: _showDbcTab = value; break;
            case ReplayTabIndex: _showReplayTab = value; break;
            // ScriptTabIndex 已退役：不参与可见性字段。
            case XcpTabIndex: _showXcpTab = value; break;
        }
    }

    // ---------- 表格密度 ----------

    /// <summary>
    /// 紧凑行高。真源是全局资源 <c>DataGridRowHeight</c>：改资源即可让所有
    /// DataGrid 立即跟随（视图里不再写本地 RowHeight 覆盖）。
    /// 持久化在 layout.json，启动时由 AppShell.RestoreLayout 赋值。
    /// </summary>
    [ObservableProperty]
    private bool _isCompactTables;

    partial void OnIsCompactTablesChanged(bool value)
    {
        if (Application.Current is { } app)
            app.Resources["DataGridRowHeight"] = value ? 18.0 : 22.0;
    }
}
