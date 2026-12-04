using System.ComponentModel;
using System.Windows;
using AvalonDock;
using AvalonDock.Controls;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;

namespace PeakCan.Host.App;

/// <summary>
/// 组合根注入的工作区运行时依赖。生产路径只要拿到它，就不再执行旧
/// <c>layout.json</c> 的启动/保存；<see cref="AppShell.WorkspaceRuntime"/> 为 null
/// 只允许发生在既有测试/设计器的 legacy 回退路径。
/// </summary>
public sealed record WorkspaceRuntimeServices(
    WorkspaceStore Store,
    WorkspacePaths Paths,
    WorkspaceRecentStore Recent,
    WorkspaceViewStateCodecRegistry Codecs,
    ILogger<WorkspaceCoordinator> Logger);

/// <summary>把同步的 <see cref="WorkspaceStore.Load"/> 适配成协调器需要的异步加载接缝。</summary>
public sealed class WorkspaceStoreLoader : IWorkspaceDocumentLoader
{
    private readonly WorkspaceStore _store;

    public WorkspaceStoreLoader(WorkspaceStore store)
        => _store = store ?? throw new ArgumentNullException(nameof(store));

    public Task<WorkspaceLoadResult> LoadAsync(string path, CancellationToken ct)
        => Task.Run(() => _store.Load(path), ct);
}

/// <summary>
/// 工作区运行时接线（Task 14）：启动仲裁、真实停靠壳适配器与退出收尾。
/// 本文件是 <see cref="AppShell"/> 的唯一工作区入口；旧布局路径只在
/// <see cref="WorkspaceRuntime"/> 为 null 时可达。
/// </summary>
public partial class AppShell
{
    /// <summary>生产组合根注入；null = legacy 回退路径（仅测试/设计器）。</summary>
    public WorkspaceRuntimeServices? WorkspaceRuntime { get; set; }

    /// <summary>测试接缝：启动时显式打开的工作区文件（null = 默认工作区/旧布局导入仲裁）。</summary>
    internal string? WorkspaceStartupPath { get; set; }

    /// <summary>测试探针：工作区协调器；未配置运行时或尚未初始化时为 null。</summary>
    internal WorkspaceCoordinator? WorkspaceCoordinator { get; private set; }

    /// <summary>测试接缝：替换生产三向关闭提示（禁止 offscreen 用例弹真实对话框）。</summary>
    internal IWorkspaceClosePrompt? WorkspaceClosePromptForTest { get; set; }

    /// <summary>测试接缝：替换生产旧布局导入询问（禁止启动用例弹真实对话框）。</summary>
    internal IWorkspaceImportPrompt? WorkspaceImportPromptForTest { get; set; }

    private WorkspaceImportService? _workspaceImport;
    private WorkspaceShellAdapter? _workspaceAdapter;
    private readonly WorkspaceSession _workspaceSession = new();

    /// <summary>
    /// 批量拆除期间为 true：关闭一个视图会改变停靠树的选中项，壳的
    /// “选中标签 → 物化视图”桥接若不禁用，会在 teardown 过程中把刚关掉的
    /// 视图重新物化（残留附件导致下一次 ApplyLayout 直接失败）。
    /// </summary>
    private bool _suppressTeardownActivation;

    /// <summary>
    /// 测试接缝：在协调器已建立后替换三向关闭提示。协调器构造时已捕获 prompt，
    /// 只改 <see cref="WorkspaceClosePromptForTest"/> 不会影响它——必须同时转发。
    /// </summary>
    internal void SetWorkspaceClosePromptForTest(IWorkspaceClosePrompt prompt)
    {
        WorkspaceClosePromptForTest = prompt;
        WorkspaceCoordinator?.SetClosePromptForTest(prompt);
    }

    /// <summary>
    /// 建立协调器、导入服务与脏源订阅。调用方保证停靠壳已初始化；工作区运行时
    /// 已注入但控制器缺失时显式抛错，绝不静默回退 legacy <c>layout.json</c>。
    /// </summary>
    private void InitializeWorkspace()
    {
        if (WorkspaceRuntime is not { } runtime) return;
        if (_viewController is null || _viewRegistry is null)
        {
            throw new InvalidOperationException(
                "WorkspaceRuntime 已注入但停靠控制器未初始化；禁止静默回退 legacy layout.json");
        }

        _workspaceAdapter = new WorkspaceShellAdapter(this);
        WorkspaceCoordinator = new WorkspaceCoordinator(
            runtime.Store, new WorkspaceStoreLoader(runtime.Store), _viewRegistry,
            runtime.Codecs, _workspaceSession, _workspaceAdapter,
            WorkspaceClosePromptForTest ?? new WpfWorkspaceClosePrompt(),
            runtime.Recent, runtime.Logger);
        runtime.Store.Registry = _viewRegistry; // 生产校验单实例 instance == type
        _workspaceImport = new WorkspaceImportService(
            runtime.Paths, new WorkspaceFileStore(), runtime.Store,
            WorkspaceImportPromptForTest ?? new WpfWorkspaceImportPrompt(this),
            BuildLegacyImportContext,
            NullLogger<WorkspaceImportService>.Instance);

        // 脏源：停靠树、tab 选择、浮动窗几何、layoutPreferences 变化都要置 dirty。
        if (DockHost is AvalonDockWorkspaceHost avalon)
        {
            void WireFloatingWindow(LayoutFloatingWindowControl control)
            {
                control.LocationChanged += (_, _) => WorkspaceCoordinator?.MarkLayoutDirty();
                control.SizeChanged += (_, _) => WorkspaceCoordinator?.MarkLayoutDirty();
            }

            avalon.Manager.LayoutChanged += (_, _) => WorkspaceCoordinator?.MarkLayoutDirty();
            avalon.Manager.LayoutFloatingWindowControlCreated += (_, e)
                => WireFloatingWindow(e.LayoutFloatingWindowControl);
            // 库的 Created 事件在程序化 CreateFloatingWindow 路径上不保证触发；
            // 宿主自己的通知覆盖 Detach / 骨架恢复 / refloat 三条路径。
            avalon.FloatingWindowControlAttached += WireFloatingWindow;
            avalon.ActiveViewChanged += _ => WorkspaceCoordinator?.MarkLayoutDirty();
        }

        if (DataContext is AppShellViewModel dirtyVm)
        {
            dirtyVm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AppShellViewModel.IsCompactTables))
                    WorkspaceCoordinator?.MarkLayoutDirty();
            };
        }
    }

    /// <summary>骨架整体替换后重挂标题/脏标记/激活订阅，并清掉指向旧树的运行时槽位。</summary>
    private void RewireDockSkeleton()
    {
        _skeletonSlots.Clear();
        _restoredActiveAnchorIds.Clear();
        if (DataContext is AppShellViewModel vm && _dockModel is not null)
            WireDockSkeleton(vm);
    }

    /// <summary>
    /// 旧布局导入上下文：主标签 key 首字母 → 视图类型、目录、右栏序列都由当前壳提供；
    /// 纯映射层不依赖 WPF ViewModel。
    /// </summary>
    private LegacyImportContext BuildLegacyImportContext()
    {
        var shell = (AppShellViewModel)DataContext;
        var mainKeyToType = shell.MainTabs
            .Where(t => t.Key.Length > 0)
            .GroupBy(t => t.Key[0])
            .ToDictionary(g => g.Key, g => g.First().ViewTypeId);

        return new LegacyImportContext(
            _viewRegistry!,
            DockTotalWidth(),
            mainKeyToType,
            shell.MainTabs.Select(t => t.ViewTypeId).ToList(),
            shell.RightTabs.Select(t => t.ViewTypeId).ToList());
    }

    /// <summary>把 MRU 存储的条目刷新到 VM 的最近工作区列表（保持顺序）。</summary>
    private void RefreshRecentWorkspaces()
    {
        if (WorkspaceRuntime is not { } runtime) return;
        if (DataContext is not AppShellViewModel vm) return;

        vm.RecentWorkspaces.Clear();
        foreach (var path in runtime.Recent.Entries)
            vm.RecentWorkspaces.Add(path);
    }

    /// <summary>
    /// 钉给协调器的真实壳适配器。所有停靠库/控制器细节集中在这里，协调器只看到
    /// <see cref="IWorkspaceShellAdapter"/> 的语义契约。
    /// </summary>
    private sealed class WorkspaceShellAdapter : IWorkspaceShellAdapter
    {
        private readonly AppShell _shell;

        public WorkspaceShellAdapter(AppShell shell) => _shell = shell;

        public IReadOnlyList<WorkspaceLiveView> LiveViews =>
            _shell._viewController!.Allocations
                .Where(a => _shell._viewController.StateOf(a.InstanceId)
                    is ViewInstanceState.Visible or ViewInstanceState.Hidden)
                .Select(a => new WorkspaceLiveView(
                    a.InstanceId, a.ViewTypeId, _shell._viewController.StateOf(a.InstanceId)))
                .ToList();

        public string? ActiveViewInstanceId => _shell.DockHost?.ActiveViewInstanceId;

        public WorkspaceDockTree CaptureLayout() => _shell.DockHost!.CaptureLayout();

        public WorkspaceLayoutApplyResult ApplyLayout(WorkspaceDockTree layout)
        {
            var result = _shell.DockHost!.ApplyLayout(layout);
            _shell._dockModel = WorkspaceDockTreeFactory.ToDockModel(layout);
            _shell.RewireDockSkeleton();
            return result;
        }

        public void ApplyDefaultLayout()
        {
            var layout = WorkspaceDockLayoutBuilder.BuildWorkspaceTree(_shell._viewRegistry!);
            _shell.DockHost!.ApplyLayout(layout);
            _shell._dockModel = WorkspaceDockTreeFactory.ToDockModel(layout);
            _shell.RewireDockSkeleton();
        }

        public bool IsViewPlaced(string id) => _shell.DockHost!.IsViewPlaced(id);

        public void ResetInstances() => _shell._viewController!.ResetForWorkspaceSwitch();

        public void AdoptInstance(string id, string typeId, int ordinal)
            => _shell._viewController!.AdoptInstance(id, typeId, ordinal);

        public void Materialize(string id)
        {
            _shell._viewController!.Materialize(id);
            _shell.EnsureInstanceWiring(id);
        }

        public void Activate(string id)
        {
            if (!_shell.TryActivateMainView(id))
                throw new InvalidOperationException($"workspace activation failed for '{id}'");
        }

        public void ApplyPreferences(WorkspaceLayoutPreferences? preferences)
        {
            if (_shell.DataContext is AppShellViewModel vm
                && preferences?.CompactTables is { } compact)
            {
                vm.IsCompactTables = compact;
            }
        }

        public bool CloseView(string id) => _shell._viewController!.TryClose(
            id, _ => true, ViewClosePolicy.Remove());

        public void RegisterUnknownView(string id, string typeId)
        {
            var vm = new WorkspaceUnknownViewModel(id, typeId);
            _shell._viewController!.RegisterWorkspaceOnlyInstance(
                id, typeId, DefaultPlacement.Hidden,
                () => new ViewInstance(new WorkspaceUnknownView { DataContext = vm }, vm));
        }

        public bool ConfirmSwitch(string title, string message)
            => _shell.Prompt.Confirm(title, message, _shell);

        public Task StopAllForSwitchAsync(CancellationToken ct)
            => _shell.DataContext is AppShellViewModel vm
                ? vm.StopAllForWorkspaceSwitchAsync(ct)
                : Task.CompletedTask;

        public void RunFinalWrites()
        {
            if (_shell.DataContext is AppShellViewModel vm
                && vm.HilPanelStateStore is { } hil
                && _shell._viewController is { } vc
                && vc.StateOf("hil") is ViewInstanceState.Visible or ViewInstanceState.Hidden)
            {
                hil.Set(vm.HilPanel.CapturePanelState());
            }

            _shell.WindowStateStore?.Remove(WindowKey.MultiFrame);
            _shell.WindowStateStore?.Remove(WindowKey.BenchPanel);
            if (_shell.WindowStateStore is not null)
                WindowHostService.SaveState(_shell, WindowKey.AppShell, _shell.WindowStateStore);
        }

        public void SetBulkTeardown(bool active)
        {
            if (_shell.DockHost is AvalonDockWorkspaceHost avalon)
                avalon.SuppressFloatingRefloat = active;
            _shell._suppressTeardownActivation = active;
        }

        public WorkspaceLayoutPreferences? CapturePreferences()
            => _shell.DataContext is AppShellViewModel vm
                ? new WorkspaceLayoutPreferences(vm.IsCompactTables, null)
                : null;

        public bool IsRemoved(string instanceId)
            => _shell._viewController!.StateOf(instanceId) == ViewInstanceState.Removed;

        public void RebuildLayoutPreservingAttachments(WorkspaceDockTree layout)
        {
            // Task 10 裁定：必须调具体宿主实现，不能落到接口默认实现（那会走 ApplyLayout
            // 并拒绝已有附件）。重建结果必须对真实停靠树可观察。
            ((AvalonDockWorkspaceHost)_shell.DockHost!).RebuildLayout(layout);
            _shell._dockModel = WorkspaceDockTreeFactory.ToDockModel(layout);
            _shell.RewireDockSkeleton();
        }
    }
}

/// <summary>Save / Discard / Cancel 三向关闭提示的生产实现（Yes/No/Cancel 一一对应）。</summary>
internal sealed class WpfWorkspaceClosePrompt : IWorkspaceClosePrompt
{
    public WorkspaceCloseChoice Ask(string title, string message, Window? owner)
    {
        var result = owner is not null
            ? MessageBox.Show(
                owner, message, title,
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel)
            : MessageBox.Show(
                message, title,
                MessageBoxButton.YesNoCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);

        return result switch
        {
            MessageBoxResult.Yes => WorkspaceCloseChoice.Save,
            MessageBoxResult.No => WorkspaceCloseChoice.Discard,
            _ => WorkspaceCloseChoice.Cancel,
        };
    }
}

/// <summary>旧布局导入询问的生产实现：Yes = 重试（下次启动再试），No = 跳过（写 marker）。</summary>
internal sealed class WpfWorkspaceImportPrompt : IWorkspaceImportPrompt
{
    private readonly Window _owner;

    public WpfWorkspaceImportPrompt(Window owner) => _owner = owner;

    public WorkspaceImportPromptChoice Ask(string title, string message, Window? owner)
    {
        var result = owner is not null
            ? MessageBox.Show(
                owner, message, title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(
                message, title,
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

        return result == MessageBoxResult.Yes
            ? WorkspaceImportPromptChoice.Retry
            : WorkspaceImportPromptChoice.Skip;
    }
}
