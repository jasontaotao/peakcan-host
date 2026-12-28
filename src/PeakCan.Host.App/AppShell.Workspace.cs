using System.ComponentModel;
using System.Windows;
using AvalonDock;
using AvalonDock.Controls;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using Serilog;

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
    ILogger<WorkspaceCoordinator> Logger,
    IWorkspaceRecoveryHost? RecoveryHost = null,
    IWorkspaceResourceChoicePrompt? ChoicePrompt = null,
    IWorkspaceContentHasher? ContentHasher = null,
    // Task 9：进程级恢复门闩。组合根注入 DI 单例；Task 17 会让旧 AutoSaver
    // 与用户 Open 共用同一实例。null 只允许出现在测试/设计器路径。
    WorkspaceRestoreGate? RestoreGate = null);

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

    /// <summary>
    /// 9b 最终修复：Trace 会话源集合变化要进入工作区脏判定。生产组合根注入
    /// DI 单例 registry；null 时（legacy/测试壳）不订阅——只有当前工作区有
    /// recovery host 时才会有资源被捕获，未注入不会静默丢数据。
    /// </summary>
    public ITraceSessionRegistry? TraceSessionRegistry { get; set; }

    /// <summary>
    /// 浮动窗口恢复用的显示器 WorkArea 来源。生产组合根注入
    /// <see cref="WpfWorkspaceScreenGeometry"/>；null = 测试/设计器路径不夹取。
    /// 漏注入不会编译错，但显示器断开后恢复的浮动窗可能落在屏幕外。
    /// </summary>
    public IWorkspaceScreenGeometry? WorkspaceScreenGeometry { get; set; }

    /// <summary>测试接缝：启动时显式打开的工作区文件（null = 默认工作区/旧布局导入仲裁）。</summary>
    internal string? WorkspaceStartupPath { get; set; }

    /// <summary>测试探针：工作区协调器；未配置运行时或尚未初始化时为 null。</summary>
    internal WorkspaceCoordinator? WorkspaceCoordinator { get; private set; }

    /// <summary>
    /// 最近一次启动恢复的结果（App 用它决定是否跳过旧 AutoSaver）。无工作区
    /// 运行时（legacy/设计器/测试壳）时视为 <see cref="WorkspaceStartupOutcome.None"/>。
    /// </summary>
    public WorkspaceStartupOutcome WorkspaceStartupOutcome
        => WorkspaceCoordinator?.StartupOutcome
           ?? PeakCan.Host.App.Workspace.Layout.WorkspaceStartupOutcome.None;

    /// <summary>
    /// Show 之后执行启动续体（S3–S6：资源管线/决策/重放/Finalize）。无协调器时
    /// 返回中性 completion，调用方据此不显示失败或部分恢复提示。
    /// <para>
    /// Finding 5：异步完成后 Partial 必须对用户可见——壳状态栏此前只反映同步
    /// resolution，S3–S6 的失败会让用户以为工作区完整恢复。只处理 Applied
    /// 的 completion；None/Failed 的提示由启动失败路径负责，不得在这里覆盖。
    /// </para>
    /// </summary>
    public async Task<WorkspaceStartupCompletion> CompleteStartupRestoreAsync()
    {
        if (WorkspaceCoordinator is not { } coordinator)
        {
            return new WorkspaceStartupCompletion(
                WorkspaceStartupOutcome.None, Complete: true, Warnings: [], Message: null);
        }

        var completion = await coordinator.CompleteStartupRestoreAsync(this)
            .ConfigureAwait(true);
        if (completion.Outcome == WorkspaceStartupOutcome.Applied)
        {
            ApplyStartupCompletionStatus(completion);
            RefreshRecentWorkspaces();
        }

        return completion;
    }

    /// <summary>
    /// 把启动续体结果写进状态栏（Finding 5）。Partial 文案必须固定包含
    /// “工作区仅部分恢复”，协调器的具体原因（如用户取消资源选择）作为补充；
    /// Complete 只在有 warning 时给摘要，零 warning 不覆盖既有状态。
    /// </summary>
    private void ApplyStartupCompletionStatus(WorkspaceStartupCompletion completion)
    {
        if (DataContext is not AppShellViewModel vm) return;

        if (!completion.Complete)
        {
            var message = string.IsNullOrWhiteSpace(completion.Message)
                || completion.Message.Contains("部分恢复", StringComparison.Ordinal)
                    ? completion.Message ?? "工作区仅部分恢复"
                    : $"工作区仅部分恢复：{completion.Message}";
            vm.StatusMessage = WithWarnings(message, completion.Warnings.Count);
            vm.SetWorkspaceRestoreDetails(message, completion.Warnings);
        }
        else if (completion.Warnings.Count > 0)
        {
            vm.StatusMessage = WithWarnings("工作区已恢复", completion.Warnings.Count);
            vm.SetWorkspaceRestoreDetails("工作区已恢复", completion.Warnings);
        }
    }

    /// <summary>测试接缝：替换生产三向关闭提示（禁止 offscreen 用例弹真实对话框）。</summary>
    internal IWorkspaceClosePrompt? WorkspaceClosePromptForTest { get; set; }

    /// <summary>测试接缝：替换生产旧布局导入询问（禁止启动用例弹真实对话框）。</summary>
    internal IWorkspaceImportPrompt? WorkspaceImportPromptForTest { get; set; }

    private WorkspaceImportService? _workspaceImport;
    private WorkspaceShellAdapter? _workspaceAdapter;
    private readonly WorkspaceSession _workspaceSession = new();

    // 9b 脏源订阅：registry/Replay VM 都是 DI 单例，必须能退订，避免壳泄漏。
    private ITraceSessionRegistry? _dirtyTraceRegistry;
    private ReplayViewModel? _dirtyReplayViewModel;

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
            runtime.Recent, runtime.Logger,
            // 9b：资源恢复宿主/哈希器/选择提示。null 只在未注入（测试/设计器）
            // 时出现；含 resources/sessionBindings 的文档会显式失败，不会静默降级。
            runtime.RecoveryHost, runtime.ChoicePrompt, runtime.ContentHasher,
            // 9c Task 9：组合根注入的进程级门闩；未注入时协调器自建（测试用）。
            runtime.RestoreGate);

        // Task 9：壳身份只有这一个写入口。启动的同步 Finalize（9a 文档）在本方法
        // 返回后立即触发；含资源的异步续体在 Show 之后触发；新建/另存为也由协调器
        // 在提交点发事件。壳不再从 Session.CurrentPath 回读身份。
        WorkspaceCoordinator.WorkspacePathCommitted += path =>
            (DataContext as AppShellViewModel)?.SetWorkspacePath(path);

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

        // 9b I4：Trace/Replay 的 live 源变化也必须算工作区变化。否则用户加载/卸载
        // 源后工作区仍显示“干净”，关闭时不提示保存，下一次打开丢失源引用。
        if (TraceSessionRegistry is { } registry)
        {
            _dirtyTraceRegistry = registry;
            registry.SourcesChanged += OnTraceSourcesChanged;
        }

        if (DomainServices is { } domains)
        {
            _dirtyReplayViewModel = domains.Replay;
            _dirtyReplayViewModel.PropertyChanged += OnReplayViewModelPropertyChanged;
        }

        // Task 15：工作区菜单命令只发意图；分发与 MRU 刷新统一在壳里做，
        // 身份只在协调器写盘成功后由 Session.CurrentPath 回读。
        if (DataContext is AppShellViewModel shellVm)
            shellVm.WorkspaceCommandRequested += OnWorkspaceCommandRequested;
    }

    /// <summary>Trace 会话源集合变化：把工作区标记为有未保存修改。</summary>
    private void OnTraceSourcesChanged() => WorkspaceCoordinator?.MarkLayoutDirty();

    /// <summary>Replay 载入/清空文件同样改变工作区资源投影。</summary>
    private void OnReplayViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ReplayViewModel.LoadedFilePath))
            WorkspaceCoordinator?.MarkLayoutDirty();
    }

    /// <summary>退订单例上的脏源事件（壳销毁/重建时必须调用，避免委托链泄漏）。</summary>
    private void UnwireLiveSourceDirtyTracking()
    {
        if (_dirtyTraceRegistry is not null)
        {
            _dirtyTraceRegistry.SourcesChanged -= OnTraceSourcesChanged;
            _dirtyTraceRegistry = null;
        }

        if (_dirtyReplayViewModel is not null)
        {
            _dirtyReplayViewModel.PropertyChanged -= OnReplayViewModelPropertyChanged;
            _dirtyReplayViewModel = null;
        }
    }

    /// <summary>骨架整体替换后重挂标题/脏标记/激活订阅，并清掉指向旧树的运行时槽位。</summary>
    private void RewireDockSkeleton()
    {
        DockLayout.ClearRuntimeSlots();
        if (DataContext is AppShellViewModel vm && DockLayout.HasModel)
            _tabStateBinder?.WireDockSkeleton(vm);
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
            DockLayout.DockTotalWidth(),
            mainKeyToType,
            shell.MainTabs.Select(t => t.ViewTypeId).ToList(),
            shell.RightTabs.Select(t => t.ViewTypeId).ToList());
    }

    /// <summary>把 MRU 存储的条目刷新到 VM 的最近工作区列表（保持顺序）。</summary>
    private void RefreshRecentWorkspaces()
    {
        if (WorkspaceRuntime is not { } runtime) return;
        if (DataContext is not AppShellViewModel vm) return;

        FillRecentWorkspaces(vm, runtime);
    }

    /// <summary>
    /// 工作区菜单命令入口（Task 15）。未配置工作区运行时的 legacy/设计器路径
    /// 没有可执行的工作区功能，直接忽略；生产组合根必定注入运行时。
    /// </summary>
    private void OnWorkspaceCommandRequested(WorkspaceCommandRequest request)
    {
        // 9c Task 17 第二道防线（spec §5.2）：收到 Open/OpenRecent 意图后、
        // 任何 await 之前再次关门。协调器入口还有最后一道。
        if (request.Kind is WorkspaceCommandKind.Open or WorkspaceCommandKind.OpenRecent)
            WorkspaceRuntime?.RestoreGate?.Close();

        if (WorkspaceCoordinator is not { } coordinator || WorkspaceRuntime is not { } runtime)
            return;

        _ = DispatchWorkspaceCommandAsync(coordinator, runtime, request);
    }

    /// <summary>
    /// 串行分发一次工作区命令。任何异常都落到日志与状态栏；无论成功、失败或
    /// 用户取消，最后都从协调器会话回读身份并刷新 MRU——身份绝不在这里预提交。
    /// </summary>
    private async Task DispatchWorkspaceCommandAsync(
        WorkspaceCoordinator coordinator, WorkspaceRuntimeServices runtime,
        WorkspaceCommandRequest request)
    {
        try
        {
            switch (request.Kind)
            {
                case WorkspaceCommandKind.New:
                    ApplyOpenResult(
                        await coordinator.NewAsync(this, request.Preset).ConfigureAwait(true),
                        request.Preset is null ? "已新建工作区" : "已按预设新建工作区");
                    break;
                case WorkspaceCommandKind.Open:
                case WorkspaceCommandKind.OpenRecent:
                    ApplyOpenResult(
                        await coordinator.OpenAsync(request.Path!, this).ConfigureAwait(true),
                        "工作区已打开");
                    break;
                case WorkspaceCommandKind.Save:
                    // 保存命令必须走异步管线：先捕获 live 源投影再写盘，
                    // 否则 resources/sessionBindings 不会随保存更新。
                    ApplySaveResult(
                        await coordinator.SaveAsync(() => PickWorkspaceSavePath())
                            .ConfigureAwait(true));
                    break;
                case WorkspaceCommandKind.SaveAs:
                    ApplySaveAsResult(
                        await coordinator.SaveAsAsync(request.Path!)
                            .ConfigureAwait(true));
                    break;
                case WorkspaceCommandKind.ClearRecent:
                    runtime.Recent.Clear();
                    SetWorkspaceStatus("已清空最近工作区");
                    RefreshRecentWorkspaces();
                    break;
                case WorkspaceCommandKind.ResetCurrentLayout:
                    ApplyResetResult(coordinator.ResetCurrentLayout(this), "当前布局已重置");
                    break;
                case WorkspaceCommandKind.RestoreFactoryLayout:
                    ApplyResetResult(coordinator.RestoreFactoryLayout(this), "已恢复出厂布局");
                    break;
            }
        }
        catch (Exception ex)
        {
            // fire-and-forget 分发：异常必须落日志和状态栏，不允许静默吞掉。
            Log.Error(ex, "workspace command failed");
            SetWorkspaceStatus($"工作区命令失败：{ex.Message}");
        }
        finally
        {
            RefreshRecentAfterCommand(runtime);
        }
    }

    /// <summary>
    /// 打开/新建结果：失败必须把结构化错误码与诊断写到状态栏；取消没有错误码，
    /// 不伪造分类，只显示协调器给出的说明。
    /// </summary>
    private void ApplyOpenResult(WorkspaceOpenResult result, string successMessage)
    {
        if (DataContext is not AppShellViewModel vm) return;

        if (result.Ok)
        {
            vm.StatusMessage = WithWarnings(successMessage, result.Warnings.Count);
            if (result.Warnings.Any(warning => !string.IsNullOrWhiteSpace(warning)))
                vm.SetWorkspaceRestoreDetails(successMessage, result.Warnings);
            else
                vm.SetWorkspaceRestoreDetails(null, null);
            return;
        }

        vm.StatusMessage = result.Error is { } error
            ? $"{DescribeLoadError(error)}：{result.Message}"
            : result.Message ?? "工作区操作未完成";
        vm.SetWorkspaceRestoreDetails(vm.StatusMessage, result.Warnings);
    }

    /// <summary>
    /// 工作区加载错误码翻成用户能读懂的说明；状态栏不再直接暴露 Corrupt 之类的枚举名。
    /// </summary>
    private static string DescribeLoadError(WorkspaceLoadError error) => error switch
    {
        WorkspaceLoadError.Missing => "工作区文件不存在",
        WorkspaceLoadError.Corrupt => "工作区文件内容不一致或已损坏",
        WorkspaceLoadError.TooLarge => "工作区文件过大",
        WorkspaceLoadError.NewerVersion => "工作区文件来自更新版本的程序",
        WorkspaceLoadError.UnsupportedNode => "工作区包含当前版本不支持的内容",
        WorkspaceLoadError.InvalidPath => "工作区路径无效",
        WorkspaceLoadError.IoError => "读取工作区文件失败",
        WorkspaceLoadError.Permission => "没有权限读取工作区文件",
        _ => "工作区加载失败",
    };

    private void ApplySaveResult(WorkspaceSaveResult result)
    {
        if (DataContext is not AppShellViewModel vm) return;

        if (result.Ok)
        {
            vm.StatusMessage = WithWarnings("工作区已保存", result.Warnings.Count);
            vm.SetWorkspaceRestoreDetails("工作区已保存", result.Warnings);
            return;
        }

        vm.StatusMessage = DescribeSaveFailure(result.Error, result.Message);
        if (result.Message == "cancelled")
            vm.SetWorkspaceRestoreDetails(null, null);
        else
            vm.SetWorkspaceRestoreDetails(vm.StatusMessage, result.Warnings);
    }

    private void ApplySaveAsResult(WorkspaceSaveAsResult result)
    {
        if (DataContext is not AppShellViewModel vm) return;

        if (result.Ok)
        {
            vm.StatusMessage = WithWarnings("工作区已另存为", result.Warnings.Count);
            if (result.Warnings.Any(warning => !string.IsNullOrWhiteSpace(warning)))
                vm.SetWorkspaceRestoreDetails("工作区已另存为", result.Warnings);
            else
                vm.SetWorkspaceRestoreDetails(null, null);
            return;
        }

        vm.StatusMessage = DescribeSaveFailure(result.Error, result.Message);
        if (result.Message == "cancelled")
            vm.SetWorkspaceRestoreDetails(null, null);
        else
            vm.SetWorkspaceRestoreDetails(vm.StatusMessage, result.Warnings);
    }

    private void ApplyResetResult(WorkspaceResetResult result, string successMessage)
    {
        if (DataContext is not AppShellViewModel vm) return;

        if (result.Ok)
        {
            vm.StatusMessage = WithWarnings(successMessage, result.Warnings.Count);
            if (result.Warnings.Any(warning => !string.IsNullOrWhiteSpace(warning)))
                vm.SetWorkspaceRestoreDetails(successMessage, result.Warnings);
            else
                vm.SetWorkspaceRestoreDetails(null, null);
            return;
        }

        vm.StatusMessage = result.Message ?? "工作区布局重置失败";
        vm.SetWorkspaceRestoreDetails(vm.StatusMessage, Array.Empty<string>());
    }

    /// <summary>保存失败文案：用户取消（无错误码）不算分类失败，不伪造错误码。</summary>
    private static string DescribeSaveFailure(WorkspaceSaveError? error, string? message)
        => message == "cancelled"
            ? "已取消保存"
            : error is { } code
                ? $"{code}: {message}"
                : message ?? "工作区保存失败";

    private static string WithWarnings(string message, int warningCount)
        => warningCount == 0 ? message : $"{message}（{warningCount} 个警告）";

    private void SetWorkspaceStatus(string message)
    {
        if (DataContext is AppShellViewModel vm)
            vm.StatusMessage = message;
    }

    /// <summary>
    /// 命令结束后的 MRU 回填。工作区身份已由协调器
    /// <see cref="WorkspaceCoordinator.WorkspacePathCommitted"/> 在提交点更新，
    /// 这里不得再回读 Session——否则 Open/新建/另存为会存在两个身份写入点。
    /// </summary>
    private void RefreshRecentAfterCommand(WorkspaceRuntimeServices runtime)
    {
        if (DataContext is not AppShellViewModel vm) return;
        FillRecentWorkspaces(vm, runtime);
    }

    private static void FillRecentWorkspaces(
        AppShellViewModel vm, WorkspaceRuntimeServices runtime)
    {
        vm.RecentWorkspaces.Clear();
        foreach (var path in runtime.Recent.Entries)
            vm.RecentWorkspaces.Add(path);
    }

    /// <summary>另存为路径选择；取消返回 null（协调器按“用户取消”处理，不算失败）。</summary>
    private static string? PickWorkspaceSavePath()
    {
        var path = new WpfFileDialogService().ShowSaveDialog(
            "PeakCan 工作区 (*.pcworkspace.json)|*.pcworkspace.json",
            "pcworkspace.json",
            initialDirectory: null);
        return string.IsNullOrWhiteSpace(path) ? null : path;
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

        public event Action<string>? ViewMaterialized;

        // 真实壳的移除路径由 AppShell.OnViewInstanceRemoved（traceviewer 分支）在 VM
        // Dispose 前直接调用协调器；适配器不转发，避免同一次关闭被捕获两次。
#pragma warning disable CS0067 // ViewRemoving is invoked by AppShell.OnViewInstanceRemoved instead
        public event Action<string>? ViewRemoving;
#pragma warning restore CS0067

        public string? ActiveViewInstanceId => _shell.DockHost?.ActiveViewInstanceId;

        public WorkspaceDockTree CaptureLayout() => _shell.DockHost!.CaptureLayout();

        public WorkspaceLayoutApplyResult ApplyLayout(WorkspaceDockTree layout)
        {
            var result = _shell.DockHost!.ApplyLayout(layout);
            _shell.DockLayout.Model = WorkspaceDockTreeFactory.ToDockModel(layout);
            _shell.RewireDockSkeleton();
            return result;
        }

        public void ApplyDefaultLayout()
        {
            var layout = WorkspaceDockLayoutBuilder.BuildWorkspaceTree(_shell._viewRegistry!);
            _shell.DockHost!.ApplyLayout(layout);
            _shell.DockLayout.Model = WorkspaceDockTreeFactory.ToDockModel(layout);
            _shell.RewireDockSkeleton();
        }

        public bool IsViewPlaced(string id) => _shell.DockHost!.IsViewPlaced(id);

        public void ResetInstances() => _shell._viewController!.ResetForWorkspaceSwitch();

        public void AdoptInstance(string id, string typeId, int ordinal)
            => _shell._viewController!.AdoptInstance(id, typeId, ordinal);

        public void Materialize(string id)
        {
            try
            {
                _shell._viewController!.Materialize(id);
                _shell.EnsureInstanceWiring(id);
                // 物化完成后通知协调器重放文档 state（hidden 视图由用户打开时触发）。
                ViewMaterialized?.Invoke(id);
            }
            catch (Exception ex)
            {
                // 协调器会把异常转成 partial/pin 并继续恢复；但失败必须在原锚点留下
                // §5.2 占位，否则用户只会看到空标签。这里复用既有上报实现（含状态栏、
                // 日志与“内容仍保留时不得覆盖”的保护），再把异常原样交给协调器。
                _shell.ReportActivationFailure(id, ex);
                throw;
            }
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
                && _shell.DomainServices is { } domains
                && _shell._viewController is { } vc
                && vc.StateOf("hil") is ViewInstanceState.Visible or ViewInstanceState.Hidden)
            {
                hil.Set(domains.Hil.CapturePanelState());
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

        public IReadOnlyList<string> RebuildLayoutPreservingAttachments(WorkspaceDockTree layout)
        {
            // Task 10 裁定：必须调具体宿主实现，不能落到接口默认实现（那会走 ApplyLayout
            // 并拒绝已有附件）。重建结果必须对真实停靠树可观察。
            var warnings = ((AvalonDockWorkspaceHost)_shell.DockHost!)
                .RebuildLayoutWithWarnings(layout);
            _shell.DockLayout.Model = WorkspaceDockTreeFactory.ToDockModel(layout);
            _shell.RewireDockSkeleton();
            return warnings;
        }
    }

    // 兼容既有测试接缝：实现已迁到 Workspace/Controllers 下的控制器。
    internal static ViewClosePolicy ResolveClosePolicyForTest(
        string? viewTypeId, bool isLastLiveUds)
        => PeakCan.Host.App.Workspace.Controllers.ClosePolicyResolver.ResolveCore(
            viewTypeId, isLastLiveUds);

    internal static void StopUdsDomainForClose(
        PeakCan.Host.App.ViewModels.Uds.UdsViewModel uds)
        => PeakCan.Host.App.Workspace.Controllers.CloseDomainController.StopUdsDomain(uds);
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
