using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Views;

/// <summary>
/// Code-behind for the Script tab. Hosts a WebView2 control that renders the
/// editor page produced by <see cref="ScriptEditorHtml"/>; editor text flows
/// back through <see cref="ScriptEditorBridge"/> (postMessage JSON).
/// </summary>
public partial class ScriptView : UserControl
{
    private ScriptViewModel? _viewModel;
    // 页面 → VM 的解析层；第一次收到消息时创建（_viewModel 在 OnLoaded 才赋值）。
    private ScriptEditorBridge? _bridge;
    // v1.2.13 PATCH Item 6: guard against post-await side effects after the
    // view is unloaded. WPF may re-fire Loaded after Unloaded during
    // navigation; without this guard the post-await continuation writes
    // to a VM that may already have been replaced.
    private bool _isLoaded;
    // Task 6 修复：记录页面是否已经建立。AvalonDock 的 Float/DockAll 会触发
    // Unloaded→Loaded；若每次 Loaded 都 NavigateToString，整页 DOM（光标、选区、
    // 撤销历史、页面内状态）都会被重建。首次导航成功后只推送权威文本，不重新导航。
    private bool _hasNavigated;
    // 已经发起、尚未收到 NavigationCompleted 的导航。避免 Loaded 重入时重复建页，
    // 也避免导航失败后卡在“进行中”。
    private bool _navigationPending;
    // 记录已导航的 CoreWebView2 实例。若 WebView2 被重建（崩溃恢复等），
    // 实例会变，此时必须重新建立页面而不是向空白文档推送文本。
    private CoreWebView2? _navigatedCore;
    // 最近一次发起的导航 id。用于忽略被后续导航取代的旧 NavigationCompleted，
    // 避免“导航 A 被取消的失败事件”清掉导航 B 的 pending / 误报错误。
    private ulong _pendingNavigationId;

    public ScriptView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        // v1.2.13 PATCH Item 6: also subscribe Unloaded so we can dispose
        // the WebView2 host. Without this the CoreWebView2 process leaks
        // across tab navigations (the previous view's process keeps running
        // until process exit).
        Unloaded += OnUnloaded;
    }

    // v2.0.7 PATCH Bug-5: previously this method disposed the
    // EditorWebView and nulled its C# field on every Unloaded. The
    // UserControl is unloaded every time the user switches to another
    // tab and re-loaded when they come back. Disposing the WebView2
    // nuked its CoreWebView2 process, but the WebView2 loader's
    // process-wide CoreWebView2Environment handle stayed cached —
    // re-creating a WebView2 against that cached env failed with
    // "WebView2 runtime not installed or corrupted" on every second
    // tab entry. The v1.2.13 PATCH Item 6 Disposed-too-eagerly
    // pattern is correct for full UserControl destruction (process
    // exit) but wrong for WPF tab navigation.
    //
    // Fix: only set _isLoaded = false on tab-switch Unload. Do NOT
    // dispose the WebView2 — it stays alive for the process lifetime
    // (only one ScriptView exists, so this is one CoreWebView2
    // process, not a leak). The WebView2's finalizer runs when the
    // AppShell window closes; for an extra-clean shutdown we also
    // dispose on the app's Exit event (see App.xaml.cs).
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _isLoaded = false;
        // 导航完成事件已退订，隐藏期间收不到 NavigationCompleted。若此时仍把
        // _navigationPending 留在 true，下次 Loaded 会误以为导航还在进行而永不重试。
        // 导航中卸载没有用户状态可保，下次 Loaded 重新建页即可。
        _navigationPending = false;
        // VM 是 DI 单例：不注销就是永久引用，而且下次 Loaded 会重复订阅。
        _viewModel?.EditorTextReplaceRequested -= OnEditorTextReplaceRequested;
        EditorWebView.NavigationStarting -= OnEditorNavigationStarting;
        EditorWebView.NavigationCompleted -= OnEditorNavigationCompleted;
    }

    /// <summary>
    /// C# 侧（打开脚本文件）要求整段替换编辑器内容。
    /// </summary>
    private void OnEditorTextReplaceRequested(string text) => PostEditorText(text);

    /// <summary>
    /// 记录最近一次导航的 id；完成事件用它过滤被取代的旧导航。
    /// </summary>
    private void OnEditorNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
        => _pendingNavigationId = e.NavigationId;

    /// <summary>
    /// 每次导航完成都把 VM 里的权威文本推一遍，并在成功时把编辑器标记为就绪。
    /// 失败时清除“已导航”标记并写入 <see cref="ScriptViewModel.EditorError"/>：
    /// 这样切 tab / 停靠往返会重新发起导航，而不是对着空白页面显示“就绪”。
    /// <para>
    /// 注意：这里只覆盖 NavigationCompleted 失败（DNS/连接拒绝等）。渲染进程崩溃
    /// 可能根本不触发本事件，那种模态下 pending 会保留到下一次 Unloaded；未覆盖。
    /// </para>
    /// </summary>
    private void OnEditorNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        // 被更新的导航取代的旧完成事件不能清掉新导航的 pending / 误报错误。
        if (_pendingNavigationId != 0 && e.NavigationId != _pendingNavigationId) return;

        _navigationPending = false;
        if (_viewModel is null) return;

        if (!e.IsSuccess)
        {
            _hasNavigated = false;
            _viewModel.OnWebView2InitFailed(
                new InvalidOperationException($"编辑器页面导航失败: {e.WebErrorStatus}"),
                $"WebView2 页面加载失败（{e.WebErrorStatus}）。切换标签页或重新停靠会重试；" +
                "持续失败请检查 WebView2 Runtime。");
            return;
        }

        _hasNavigated = true;
        _viewModel.IsEditorReady = true;
        _viewModel.EditorError = null;
        PostEditorText(_viewModel.ScriptText);
    }

    private void PostEditorText(string text)
        => EditorWebView.CoreWebView2?.PostWebMessageAsString(
            ScriptEditorHtml.BuildSetTextMessage(text));

    // v1.2.13 PATCH Item 6: test helpers — drive Loaded / Unloaded events
    // synchronously from unit tests without instantiating a full WPF
    // visual tree. Visible to App.Tests via InternalsVisibleTo.
    internal void RaiseLoadedForTesting() => OnLoaded(this, new RoutedEventArgs());
    internal void RaiseUnloadedForTesting() => OnUnloaded(this, new RoutedEventArgs());

    /// <summary>
    /// 第 7 批：脚本视图导航次数接缝。浮动/停回不得重新 NavigateToString
    /// （会重建整页 DOM、丢光标/选区/撤销历史）。
    /// </summary>
    internal int NavigationCountForTest { get; private set; }

    // v1.2.12 PATCH Item 7: wrap WebView2 init + NavigateToString in
    // try/catch. A missing or broken WebView2 Evergreen Runtime used to
    // throw into the async void sink and bubble up to
    // App.DispatcherUnhandledException (deterministic DoS of the Scripts
    // tab + process). We now surface the failure via IsEditorReady /
    // EditorError so the XAML fallback TextBlock can show a message
    // instead of crashing.
    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _viewModel = DataContext as ScriptViewModel;
        if (_viewModel is null) return;
        _isLoaded = true;
        // DataContext 可能被换掉（视图实例被复用），桥必须跟着换，不能缓存旧的 VM。
        _bridge = null;
        // C# → 页面的回灌通道（打开文件后整段替换）。先退订再订阅：
        // WPF 会重复触发 Loaded，重复订阅会让一次打开推两遍。
        _viewModel.EditorTextReplaceRequested -= OnEditorTextReplaceRequested;
        _viewModel.EditorTextReplaceRequested += OnEditorTextReplaceRequested;

        try
        {
            await EditorWebView.EnsureCoreWebView2Async();

            // v1.2.13 PATCH Item 6: guard post-await VM writes.
            if (!_isLoaded) return;

            var core = EditorWebView.CoreWebView2;
            if (core is null)
            {
                // L1：Ensure 成功但 CoreWebView2 仍不可用——不能静默保留“就绪”假象。
                _viewModel.OnWebView2InitFailed(
                    new InvalidOperationException("CoreWebView2 is null after EnsureCoreWebView2Async."),
                    "WebView2 未就绪：CoreWebView2 初始化后仍为 null。请重启应用或重装 WebView2 Runtime。");
                return;
            }

            if (!ReferenceEquals(core, _navigatedCore))
            {
                // CoreWebView2 被重建（崩溃恢复等）：旧页面已失效，必须重新建页。
                _navigatedCore = core;
                _hasNavigated = false;
                _navigationPending = false;
            }

            // 导航完成后补推一次权威文本：页面里的 message 监听器是在文档解析后
            // 才注册的，导航途中发出的 setText 会被丢掉（用户切回本 tab 后立刻
            // 点「打开」就能撞上）。这一推把初值与运行期回灌统一成一条路径。
            EditorWebView.NavigationStarting -= OnEditorNavigationStarting;
            EditorWebView.NavigationStarting += OnEditorNavigationStarting;
            EditorWebView.NavigationCompleted -= OnEditorNavigationCompleted;
            EditorWebView.NavigationCompleted += OnEditorNavigationCompleted;

            if (_hasNavigated)
            {
                // 页面已建立（切 tab / 停靠浮动往返）：不重新导航，保住编辑器
                // 光标、选区与页面内状态。只推一次权威文本，覆盖隐藏期间
                // “打开脚本文件”这类 C# 侧替换。
                _viewModel.IsEditorReady = true;
                _viewModel.EditorError = null;
                PostEditorText(_viewModel.ScriptText);
                return;
            }

            if (_navigationPending)
            {
                // 首次导航尚未完成：不要重复 NavigateToString。成功/失败由
                // OnEditorNavigationCompleted 收口；成功后会把就绪状态写好。
                return;
            }

            // 首次加载，或上次导航失败 / CoreWebView2 被重建：用嵌入初值建立页面。
            // _hasNavigated 只在 NavigationCompleted 成功时置位，失败后下次 Loaded 会重试。
            _navigationPending = true;
            try
            {
                NavigationCountForTest++;
                EditorWebView.NavigateToString(ScriptEditorHtml.Build(_viewModel.ScriptText));
            }
            catch
            {
                _navigationPending = false;
                _hasNavigated = false;
                throw;
            }
        }
        catch (Exception ex)
        {
            // v1.2.13 PATCH Item 6: guard post-await VM writes.
            if (!_isLoaded) return;
            // 初始化/导航抛异常后必须清除进行中与已导航标记：下次 Loaded 重新尝试，
            // 而不是对着空白页面显示“就绪”。
            _navigationPending = false;
            _hasNavigated = false;
            // v1.2.12 PATCH Item 7 review I-2/I-3: route through VM so the
            // exception is logged via [LoggerMessage] LogWebView2InitFailed
            // (EventId 4001). View stays free of logger plumbing.
            _viewModel.OnWebView2InitFailed(
                ex,
                $"WebView2 runtime 未安装或损坏: {ex.Message}. " +
                "请安装 WebView2 Evergreen Runtime.");
        }
    }

    private void EditorWebView_CoreWebView2InitializationCompleted(object? sender, CoreWebView2InitializationCompletedEventArgs e)
    {
        if (!e.IsSuccess) return;

        // 页面 → C# 的唯一通道：postMessage(JSON)。解析交给 ScriptEditorBridge，
        // 这里只负责"要不要运行"这一步（见 ScriptEditorHtml 顶部的协议说明）。
        // WebMessageReceived 在 UI 线程触发，因此直接写 VM 是安全的。
        // 先退订再订阅：WebView2 若因崩溃/重建再次触发本事件，重复订阅会让
        // 同一条 run 消息执行两次。
        EditorWebView.CoreWebView2.WebMessageReceived -= OnEditorWebMessageReceived;
        EditorWebView.CoreWebView2.WebMessageReceived += OnEditorWebMessageReceived;
    }

    private void OnEditorWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_viewModel is null) return;

        string? json;
        try
        {
            json = e.TryGetWebMessageAsString();
        }
        catch (ArgumentException)
        {
            // 非字符串载荷不属于编辑器的协议，忽略即可。
            return;
        }

        var bridge = _bridge ??= new ScriptEditorBridge(_viewModel);
        switch (bridge.HandleMessage(json))
        {
            case EditorRequest.Run:
                if (_viewModel.RunCommand.CanExecute(null)) _viewModel.RunCommand.Execute(null);
                break;
            case EditorRequest.Save:
                // 编辑器内的 Ctrl+S / Ctrl+Shift+S 只能从这里发动（WebView2 收不到窗口快捷键）。
                if (_viewModel.SaveCommand.CanExecute(null)) _viewModel.SaveCommand.Execute(null);
                break;
            case EditorRequest.SaveAs:
                if (_viewModel.SaveAsCommand.CanExecute(null)) _viewModel.SaveAsCommand.Execute(null);
                break;
            case EditorRequest.New:
                if (_viewModel.NewCommand.CanExecute(null)) _viewModel.NewCommand.Execute(null);
                break;
        }
    }
}
