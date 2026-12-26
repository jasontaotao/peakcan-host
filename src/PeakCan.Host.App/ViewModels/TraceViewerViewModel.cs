using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using OxyPlot;
using OxyPlot.Annotations;
using OxyPlot.Axes;
using OxyPlot.Series;
using PeakCan.Host.App.Helpers;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.J1939;
using PeakCan.Host.App.Services.Trace;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Analysis;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;
using System.Collections.Specialized;
using ScottPlot;
using PeakCan.Host.Core.Services;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.HIL.Core.Analysis.Chat;
namespace PeakCan.Host.App.ViewModels;


/// <summary>
/// v3.0 MINOR Trace Viewer: orchestration VM that bridges
/// <see cref="ITraceViewerService"/> + <see cref="DbcService"/> +
/// <see cref="TraceChartViewModel"/> for the Trace Viewer window.
/// v3.2.0 MINOR: backed by <see cref="ITraceSessionRegistry"/> (multi-trace
/// overlay) instead of a single <see cref="ITraceViewerService"/>. The
/// single-trace workflow (1 source) is a degenerate case of the registry —
/// <see cref="Sources"/>.Count == 1 — and behaves identically to v3.0/3.1.x.
/// </summary>
public sealed partial class TraceViewerViewModel : ObservableObject, IDisposable
{
    // === Flow A methods moved to TraceViewerViewModel/SourceFlow.cs (W3 Task 3) ===
    // === Flow D methods moved to TraceViewerViewModel/WatchFlow.cs (W3 Task 5) ===
    // === Flow E methods moved to TraceViewerViewModel/SessionFlow.cs (W3 Task 6) ===
    private readonly ITraceSessionRegistry _registry;
    // v3.x (会话状态剥离 Task 3): session 级状态（watch 列表 / 分组 / master /
    // 全局过滤）的唯一归属。VM 保留同名属性转发，Dispose 反注册其 INPC 订阅。
    private readonly ITraceSessionService _session;
    private readonly DbcService _dbcService;
    private readonly ILogger<TraceViewerViewModel> _logger;
    private readonly TraceSessionLibrary _sessionLibrary;
    private readonly IFileDialogService? _fileDialog;
    private readonly IAscContentHasher _hasher;
    private readonly IAscLocator _locator;
    private readonly TraceSessionSnapshotBuilder _builder;
    // ChatSettingsFlow: multi-vendor credential store. Read/Set against
    // arbitrary PeakCan/{provider}/{alias} keys.
    private readonly ICredentialStore? _credentialStore;
    // v3.62.0 MINOR: progressive chart fill engine (background decode + incremental render)
    private readonly ChartFillEngine _fillEngine = new();
    private readonly Dictionary<string, FillRequest> _activeFillRequests = new();
    // v3.62.0: View-owned WpfPlot.Plot references, keyed by TraceChartSeries.EffectiveKey
    // （[SourceId.][MessageName|]SignalKey）。VM 在这里加锚线。
    private readonly Dictionary<string, Plot> _activePlots = new();

    /// <summary>v3.62.0 MINOR: lookup active fill request for View to wire RefreshCallback</summary>
    // Task 12: expanded from the single-expression form to fix pre-existing
    // CS8601 (TryGetValue's [MaybeNullWhen(false)] out value flowing into the
    // non-nullable out param) — touched-file zero-warnings convention.
    public bool TryGetActiveFillRequest(string signalKey, out FillRequest request)
    {
        if (_activeFillRequests.TryGetValue(signalKey, out var value))
        {
            request = value;
            return true;
        }

        request = null!;   // false contract: callers only read `request` when true
        return false;
    }

    /// <summary>测试接缝：读取填充引擎以替换 Dispatcher/批次等待时序。</summary>
    internal ChartFillEngine FillEngineForTest => _fillEngine;

    /// <summary>测试接缝：走生产路径登记并启动一次填充（不依赖 View）。</summary>
    internal void StartFillForTest(string signalKey, FillRequest request)
    {
        _activeFillRequests[signalKey] = request;
        _fillEngine.Start(signalKey, request);
    }

    public bool TryGetPlot(string signalKey, out Plot plot)
    {
        return _activePlots.TryGetValue(signalKey, out plot!);
    }

    /// <summary>v3.62.0 MINOR: View registers its WpfPlot.Plot so VM can add anchor lines.</summary>
    public void RegisterPlot(string signalKey, Plot plot)
    {
        _activePlots[signalKey] = plot;
        // 锚点是窗口级状态，新子图登记时必须补画当前锚线。只靠 RefreshAtAnchor
        // 刷新的话，换 trace / 追加信号后新建的 Plot 永远拿不到已有的锚线——
        // 用户看到「锚还在、新图上没线」，且因为 IsGreenLineAnchorActive 仍为
        // true，View 的「数据区首次建锚点」分支也被跳过，点也点不出来。
        ApplyGreenLineToPlot(signalKey, plot);
        ApplyBlueLineToPlot(signalKey, plot);
    }

    /// <summary>v3.62.0 MINOR: unregister when series is removed.</summary>
    public void UnregisterPlot(string signalKey)
    {
        _activePlots.Remove(signalKey);
        _activeFillRequests.Remove(signalKey);
        // 必须同时取消后台填充：只删两个字典项的话，FillLoop 仍持有 FillRequest
        // （frames + ProgressiveSource + 指向 View 的 RefreshCallback），会把已卸载
        // trace 的全部帧解码完、继续 Refresh 已脱离的 WpfPlot，最后还 MarkCompleted
        // ——让 View 误以为数据齐全并据此拟合轴。大 trace 关源后有可见 CPU 开销。
        _fillEngine.Cancel(signalKey);
    }

    private ITraceViewerService? _masterService;   // current master source's service (rebound on SourcesChanged)
    // v3.3.0 MINOR: registry of all N per-source services, keyed by SourceId.
    // Rebuilt on SourcesChanged.
    private readonly Dictionary<string, ITraceViewerService> _allServices =
        new(StringComparer.Ordinal);
    private bool _disposed;

    /// <summary>Dispose 完成（填充/NM/订阅清理之后）触发；视图据此退订集合事件。</summary>
    public event EventHandler? Disposed;

    internal bool IsDisposedForTest => _disposed;

    [ObservableProperty]
    private string _loadedTracePath = "";

    [ObservableProperty]
    private bool _isXAxisSyncEnabled = true;

    partial void OnIsXAxisSyncEnabledChanged(bool value)
    {
        if (!value) return;

        var source = ChartViewModel.Series.FirstOrDefault(s => s.IsFocused && !s.IsCollapsed)
                     ?? ChartViewModel.Series.FirstOrDefault(s => !s.IsCollapsed);
        if (source is null) return;

        var plot = ChartViewModel.PlotResolver?.Invoke(source.EffectiveKey);
        if (plot is null) return;

        ChartViewModel.SyncXAxis(plot.Axes.Bottom.Min, plot.Axes.Bottom.Max);
    }
    [ObservableProperty]
    private string _loadedDbcPath = "";

    [ObservableProperty]
    private double _totalDuration;

    // v3.x (会话状态剥离 Task 3): MasterSourceId 转发到 ITraceSessionService。
    // service 是 session 级状态唯一归属；VM 保留同名属性，INPC 由
    // OnSessionPropertyChanged 透传（去掉 [ObservableProperty] + 私有字段）。
    public string MasterSourceId
    {
        get => _session.MasterSourceId ?? "";
        set
        {
            _session.MasterSourceId = value;
            // 换 master 后 NM 面板的通道选项/报告归属都要跟着变（面板未打开时是 no-op）。
            OnNmMasterSourceChanged();
        }
    }

    // v3.4.2 PATCH: comma-separated CAN ID allow-list (decimal or 0x-hex,
    // case-insensitive). Empty = no filter. Parsed in RebuildSignalsAsync
    // and applied to both the global frame bucketing loop and the per-source
    // chart-series loop.
    // v3.x (会话状态剥离 Task 3): CanIdFilter 转发到 ITraceSessionService 的
    // GlobalCanIdFilter（去掉 [ObservableProperty]，INPC 由 service 经
    // OnSessionPropertyChanged 透传）。setter 保留同步重建 hook（原
    // [ObservableProperty] 的 OnCanIdFilterChanged → RebuildSignalsCore）——
    // 否则过滤器变更不会刷新各 watch 行的 FrameCount。
    public string CanIdFilter
    {
        get => _session.GlobalCanIdFilter;
        set
        {
            if (_session.GlobalCanIdFilter == value) return;
            _session.GlobalCanIdFilter = value;
            OnCanIdFilterChanged(value);
        }
    }

    // v3.9.1 PATCH Bug #2: IsLoading + ErrorMessage + StatusMessage.
    // IsLoading gates AddTraceCommand CanExecute (mirrors
    // ReplayViewModel.IsLoaded's 5-command gate at lines 101-112) so the
    // toolbar "Add trace…" button greys out during a load. ErrorMessage is
    // XAML-bound to a red TextBlock — parse failures surface as visible UI
    // feedback instead of a MessageBox. StatusMessage is XAML-bound to a
    // gray status bar showing the load lifecycle ("Loading foo.asc…" /
    // "Loaded foo.asc" / "Load failed" / "Load cancelled").
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddTraceCommand))]
    [NotifyCanExecuteChangedFor(nameof(RemoveTraceCommand))]
    private bool _isLoading;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string _statusMessage = "Status: ready";

    public ObservableCollection<TraceSignalRow> Signals { get; } = new();

    /// <summary>v3.15.0 MINOR: watch list (default empty; user adds
    /// explicitly via + Add to watch…). Replaces v3.14.3's
    /// "DBC 全列" `Signals` collection conceptually but keeps the
    /// legacy collection for back-compat until the v3.14.3 tests
    /// are migrated. New XAML binds to <see cref="WatchedSignals"/>
    /// instead.</summary>
    // v3.x (会话状态剥离 Task 3): get-only 转发到 service。ObservableCollection
    // 引用不变，内容变更由集合自身通知（VM 的 CollectionChanged 订阅照常工作）。
    public ObservableCollection<WatchedSignalRow> WatchedSignals => _session.WatchedSignals;

    // v3.x (会话状态剥离 Task 3): 信号分组同样转发到 service（原本在
    // 窗口转发层声明，现与 WatchedSignals 一起归 service 所有）。
    public ObservableCollection<WatchedSignalGroup> SignalGroups => _session.SignalGroups;

    public TraceChartViewModel ChartViewModel { get; } = new();

    /// <summary>v3.2.0 MINOR: read-through to the registry. XAML binds the
    /// legend strip against this property (one entry per loaded source).</summary>
    public IReadOnlyList<TraceSource> Sources => _registry.Sources;

    // v3.15.0 MINOR: filename-only display of LoadedDbcPath for the
    // toolbar TextBlock. Full path is in the tooltip. Empty when no
    // DBC is loaded (B1 fix).
    public string LoadedDbcPathDisplay
        => string.IsNullOrEmpty(LoadedDbcPath)
            ? ""
            : System.IO.Path.GetFileName(LoadedDbcPath);

    /// <summary>v3.16.0 MINOR: return the current DBC for the
    /// <c>DbcTreePickerWindow</c> to walk, or null if no DBC is
    /// loaded (in which case the picker would be empty anyway).
    /// </summary>
    public DbcDocument? GetDbcForPicker()
    {
        var doc = HasIndividualBindings ? ChannelDbc.Document : _dbcService.Current;
        if (doc is null)
            StatusMessage = HasIndividualBindings ? "请先为当前来源的通道绑定 DBC" : "请先打开默认 DBC 或为通道单独绑定 DBC";
        return doc;
    }

    public ChannelDbcPickerViewModel ChannelDbc { get; }
    public string PickerSourceId => HasIndividualBindings ? MasterSourceId : "";
    public ChannelId? PickerChannel => HasIndividualBindings && ChannelDbc.Selected is { } c
        ? new ChannelId(c.Handle) : null;

    public string SelectedMaster
    {
        get => MasterSourceId;
        set { if (!string.IsNullOrEmpty(value)) SetMaster(value); }
    }

    private void SyncChannelDbcPicker()
    {
        var source = Sources.FirstOrDefault(s => s.SourceId == MasterSourceId);
        ChannelDbc.SetSource(source?.ChannelDbcs, $"解码 · {source?.DisplayName}");
        OnPropertyChanged(nameof(SelectedMaster));
    }

    public TraceViewerViewModel(
        ITraceSessionService session,
        ITraceSessionRegistry registry,
        DbcService dbcService,
        ILogger<TraceViewerViewModel> logger,
        TraceSessionLibrary sessionLibrary,
        IFileDialogService? fileDialog = null,
        IAscContentHasher? hasher = null,
        IAscLocator? locator = null,
        TraceSessionSnapshotBuilder? builder = null,
        IChatProvider? chatProvider = null,
        IEnumerable<IChatTool>? chatTools = null,
        ICredentialStore? credentialStore = null,
        // Task 12 (J1939 L2): offline reassembly service backing the "J1939 重组"
        // panel. Nullable + default keeps legacy test ctor signatures compiling
        // (_builder 同款兜底模式); production DI injects the singleton
        // (ViewModelsBatch2Flow), test fixtures without the arg fall back to a
        // loggerless `new J1939ReassemblyService()` (NullLogger inside).
        J1939ReassemblyService? j1939Reassembly = null,
        // NM 分析已抽成单例服务（AI 对话是单例，不能挂在 transient 窗口 VM 上）。
        // 生产 DI 注入同一实例；测试不注入时用本地实例兜底，保证既有构造签名不变。
        PeakCan.Host.Analysis.Nm.NmAnalysisService? nmAnalysis = null,
        // 单例 AI 对话 VM（子 spec §5）：TraceViewer 的 AI 页与独立 ai 视图共享同一实例。
        // 生产 DI 注入；测试不注入时窗口侧聊天转发层退化为空（既有测试不依赖它）。
        AiConversationViewModel? aiConversation = null,
        // 单例工具上下文（子 spec §2.2）：本 VM 作为窗口宿主注册进去。
        Services.ChatTools.TraceChatToolContext? chatToolContext = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _dbcService = dbcService ?? throw new ArgumentNullException(nameof(dbcService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _sessionLibrary = sessionLibrary ?? throw new ArgumentNullException(nameof(sessionLibrary));
        _fileDialog = fileDialog;
        ChannelDbc = new ChannelDbcPickerViewModel(_dbcService, fileDialog ?? new WpfFileDialogService());
        // v3.6.4 PATCH: defaults to a no-op hasher + locator so the
        // legacy ctor signature (without these args) keeps compiling
        // and the existing test suite is undisturbed. Tests that DO
        // exercise hash-based relocation inject real or fake instances.
        _hasher = hasher ?? NullAscContentHasher.Instance;
        _locator = locator ?? NullAscLocator.Instance;
        // v3.11.0 MINOR T2 (H7): default to a builder wrapping the same
        // hasher so existing test ctor calls (no builder arg) keep
        // compiling. Production DI wires a singleton builder; the
        // default keeps unit-test hermeticity — no DI container required.
        _builder = builder ?? new TraceSessionSnapshotBuilder(_hasher);
        // ChatSettingsFlow: 多厂商 Key 管理。nullable 保持旧测试构造签名兼容。
        // 生产 DI 传真实实例；测试中 null 时 ChatSettingsFlow 功能不可用（不崩溃）。
        _credentialStore = credentialStore ?? null!;
        // AI Chat: 对话逻辑已迁到单例 AiConversationViewModel；这里保留构造参数
        // 只为兼容既有测试签名（测试注入的 provider/tools 现在由测试自己的
        // AiConversationViewModel 使用，窗口侧转发层不再消费它们）。
        _ = chatProvider;
        _ = chatTools;
        // Task 12 (J1939 L2): nullable-param fallback (loggerless service
        // instance, NullLogger inside) — mirrors the _builder pattern above so
        // legacy test ctor calls keep compiling without a DI container. Must
        // run before the ctor's OnRegistrySourcesChanged() initial pull
        // (partial-flow visibility).
        _j1939Reassembly = j1939Reassembly ?? new J1939ReassemblyService();
        // NM 分析服务：生产 DI 注入单例（与 TraceChatToolContext 共享同一份缓存与
        // profile 选择）；测试不注入时建本地实例，行为与迁移前一致（每 VM 一份缓存）。
        _nmAnalysis = nmAnalysis ?? new PeakCan.Host.Analysis.Nm.NmAnalysisService(
            new PeakCan.Host.App.Services.Trace.SessionSourcesAdapter(_registry, _session),
            _dbcService);
        // 单例对话 VM：生产 DI 注入同一实例（与 ai 视图共享）；测试不注入 → null，
        // 窗口侧转发层退化为空集合，既有 ChatFlow/ChatSettings 测试走独立构造路径。
        _ai = aiConversation;
        // 窗口宿主注册：工具与证据链接在无窗口时降级，有窗口时用这个实例。
        // 与 Dispose 的 Detach 成对；ReferenceEquals 判据防止旧窗口晚到的 Detach
        // 抹掉新窗口的宿主。
        // 生产 DI 注入单例上下文（与 ai 视图的工具共用）；测试不注入时建本地实例，
        // 行为与迁移前一致。两种情况下本窗口都是宿主。
        _chatToolContext = chatToolContext ?? new Services.ChatTools.TraceChatToolContext(
            _session, _registry, _dbcService, _nmAnalysis);
        _chatToolContext.AttachTraceViewHost(this);
        // v3.62.0 MINOR: wire plot resolver for axis sync (View owns the actual Plot objects)
        ChartViewModel.PlotResolver = key => _activePlots.TryGetValue(key, out var p) ? p : null;
        _registry.SourcesChanged += OnRegistrySourcesChanged;
        // v3.13.2 PATCH F5: subscribe to DbcService.DbcLoaded so the Trace
        // Viewer auto-rebuilds Signals + chart subplots when a DBC is loaded
        // via the DbcView tab. The xmldoc above (line 388) historically
        // documented this as "_dbcService.PropertyChanged" but DbcService
        // does not implement INotifyPropertyChanged — it exposes the typed
        // DbcLoaded event. The handler is cancelled in Dispose() per
        // v3.14.0 MINOR A4; DbcService is a DI singleton so without that
        // cancellation the subscription would pin the VM for the app
        // lifetime (the singleton holds a strong reference to the handler
        // closure, which transitively pins the VM and its Frames /
        // Signals / ChartViewModel state).
        _dbcService.DbcLoaded += OnDbcLoaded;
        // Initial pull — captures any pre-loaded sources (none in normal startup).
        // OnRegistrySourcesChanged populates _allServices and rebinds master;
        // a bare RebindMasterFromRegistry would leave _allServices empty.
        OnRegistrySourcesChanged();
        // v3.49.0 MINOR Q1: hook WatchedSignals collection mutation so the
        // Sampling Table right-edge panel stays in sync.
        WatchedSignals.CollectionChanged += OnWatchedSignalsCollectionChangedForSamplingTable;
        // v3.50.0 MINOR Q1 redesign: pre-resolve DbcSignal reference per
        // watched row so RefreshAtAnchor (T2) can decode raw bits at the
        // anchor timestamp without an extra DBC scan on the UI thread.
        WatchedSignals.CollectionChanged += OnWatchedSignalsCollectionChangedForSignalCache;
        // v3.x (会话状态剥离 Task 3): 订阅 service 的 INPC，把 MasterSourceId /
        // GlobalCanIdFilter 变更透传到 VM 同名属性（具名 handler，Dispose 反注册，
        // 避免 singleton service 强引用 VM）。
        _session.PropertyChanged += OnSessionPropertyChanged;
        // v3.x (会话状态剥离 Task 5 final, Important #2): 订阅 SessionRestored——
        // OpenSessionAsync 恢复完 watch 列表/分组后触发，VM 据此补刷 FrameCount 与
        // 锚点（否则开着的窗口看到恢复前/空的列表）。具名 handler，Dispose 反注册。
        _session.SessionRestored += OnSessionRestored;
    }

    private void OnWatchedSignalsCollectionChangedForSignalCache(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is null || (!HasAnyDbc && !HasIndividualBindings)) return;
        foreach (WatchedSignalRow row in e.NewItems)
        {
            if (row.IsPlaceholder) continue;
            row.Dbc = WatchDbc(row.SourceId, row.Channel);
            row.Signal = ResolveRowSignal(row);
        }
    }

    // v3.49.0 MINOR Q1: 替代原匿名 lambda 的具名 handler——WatchedSignals 变更时
    // 刷新右侧 Sampling Table。具名以便 Dispose 反注册（匿名 lambda 无法 -=）。
    private void OnWatchedSignalsCollectionChangedForSamplingTable(object? sender, NotifyCollectionChangedEventArgs e)
        => RefreshSamplingTable();

    // v3.x (会话状态剥离 Task 3): service 的 MasterSourceId / GlobalCanIdFilter
    // 变更透传到 VM 同名属性（XAML 绑定目标仍是 VM 属性）。重建 hook 由
    // CanIdFilter setter 直接触发（见上），此处只转发 INPC，避免生产环境
    // service 同步抛事件 + setter 再重建导致的双重重建。
    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ITraceSessionService.MasterSourceId))
        {
            OnPropertyChanged(nameof(MasterSourceId));
            // 会话恢复/外部写入也会改 master：不经过 VM setter，必须同样刷新 NM 通道。
            OnNmMasterSourceChanged();
        }
        else if (e.PropertyName == nameof(ITraceSessionService.GlobalCanIdFilter))
            OnPropertyChanged(nameof(CanIdFilter));
    }

    /// <summary>
    /// v3.x (会话状态剥离 Task 3): 原 [ObservableProperty] _canIdFilter 生成的
    /// 分部方法 hook 定义。属性转发到 service 后改由 <see cref="CanIdFilter"/>
    /// setter 调用（不再由生成的 setter 触发），实现仍在 SignalFlow.cs
    /// （RebuildSignalsCore）。
    /// </summary>
    partial void OnCanIdFilterChanged(string value);

    /// <summary>v3.2.0 MINOR: XAML binding source for the legend strip's
    /// <c>Visibility</c>. True when at least one trace is loaded.</summary>
    public bool HasSources => Sources.Count > 0;


    // Flow C moved to TraceViewerViewModel/SignalFlow.cs (W3 Task 1)

    // === Flow G methods moved to TraceViewerViewModel/PlaybackFlow.cs (W20 Task 1) ===
    /// <summary>
    /// Rebuild the left-side <see cref="Signals"/> collection from the
    /// currently loaded trace + (optional) DBC. v3.2.0 MINOR: walks
    /// <see cref="ITraceSessionRegistry.GetFrames"/> per source so multi-trace
    /// overlays see all frames across all loaded sources.
    /// </summary>
    // v3.13.0 PATCH F3: changed from `private` to `internal` so the test
    // assembly can drive it directly. LoadDbcAsync was deleted (the
    // "Load DBC…" toolbar button was dead — no UI feedback), but the
    // tests still need a way to trigger a rebuild against a pre-loaded
    // DBC (set via DbcService.SetCurrentForTests). Visible to
    // PeakCan.Host.App.Tests via the existing InternalsVisibleTo attr.
    internal async Task RebuildSignalsAsync()
    {
        RebuildSignalsCore();
        await Task.CompletedTask;
    }

    // === Flow C methods moved to TraceViewerViewModel/SignalFlow.cs (W3 Task 1) ===

    /// <summary>
    /// v3.14.3 PATCH: stub. Chart series are no longer auto-built at
    /// load time — the user opts in per-signal via the Plot checkbox
    /// in the signal table, which calls <see cref="TogglePlot"/> →
    /// <see cref="PlotSignalFromTableRow"/> → <see cref="BuildOneChartSeriesForSource"/>.
    /// Kept as a no-op stub for legacy callers (the original
    /// implementation eagerly allocated 316 placeholder PlotModels
    /// per ASC load).
    /// </summary>
    [System.Obsolete("v3.14.3 PATCH: chart series are now user-opt-in via TogglePlot; BuildChartSeries is a no-op stub.", false)]
    private void BuildChartSeries(
        IReadOnlySet<uint>? globalAllowed,
        DbcDocument dbc)
    {
        // No-op. Chart rows are created lazily on user opt-in.
    }

    // === Flow H methods moved to TraceViewerViewModel/ChartSeriesFlow.cs (W20 Task 2) ===

    /// <summary>
    /// Unsubscribe from the registry + master service.
    /// Safe to call multiple times — <c>_disposed</c> guards re-entry.
    /// <para>
    /// v3.14.0 MINOR A4: cancel the v3.13.2 PATCH F5 DbcLoaded
    /// subscription. The ctor xmldoc at line 174-180 previously
    /// defended "no unsubscribe because DbcService is a DI singleton"
    /// — backwards reasoning. The singleton holds a strong reference
    /// to the handler closure, which pins the VM (and its Frames /
    /// Signals / ChartViewModel state) for the app lifetime. Each
    /// Trace Viewer close+reopen without this unsubscribe leaks a
    /// full VM.
    /// </para>
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // 窗口宿主注销：必须用 ReferenceEquals 判据（在 TraceChatToolContext 内），
        // 否则「关旧窗 → 开新窗 → 旧窗 Dispose 晚到」会把新窗口的宿主抹掉。
        _chatToolContext?.DetachTraceViewHost(this);
        // v3.14.0 MINOR A4: cancel the DbcLoaded subscription. Matches
        // the += in the ctor.
        _dbcService.DbcLoaded -= OnDbcLoaded;
        // v3.x (会话状态剥离 Task 3): VM 变 transient，必须反注册对 singleton
        // 对象（_session / WatchedSignals 集合）的订阅，否则 singleton 强引用
        // VM handler 导致 VM 泄漏。
        WatchedSignals.CollectionChanged -= OnWatchedSignalsCollectionChangedForSamplingTable;
        WatchedSignals.CollectionChanged -= OnWatchedSignalsCollectionChangedForSignalCache;
        _session.PropertyChanged -= OnSessionPropertyChanged;
        _session.SessionRestored -= OnSessionRestored;
        // v3.4.3 PATCH (Task 3 review round 1, Important #1): VM 变 transient 后
        // 必须同时反注册对 registry source 的 per-source INPC 订阅。OnRegistrySourcesChanged
        // 会对每个 TraceSource 订阅 src.PropertyChanged += OnAnySourcePropertyChanged；
        // TraceSource 由 singleton registry 持有——不反注册则 singleton 强引用已释放
        // VM 的 handler，每次关窗重开泄漏一个 VM（正是本类 doc comment 警告的失败模式）。
        DetachAllSourcePropertyHandlers();
        _registry.SourcesChanged -= OnRegistrySourcesChanged;
        // 对话 CTS 已随对话迁入单例 AiConversationViewModel。**窗口关闭不再取消在途聊天**：
        // 关窗 ≠ 对话结束，单例对话继续跑（§5.1「_chatCts 生命周期改造」）。
        // 图表填充：取消后台任务，并封住已入队的回调。
        // FillRequest.RefreshCallback 是可变属性，必须置空操作而不是 null——
        // 取消竞态中的填充循环仍可能调用它。
        _fillEngine.Dispose();
        foreach (var request in _activeFillRequests.Values)
            request.RefreshCallback = () => { };
        _activeFillRequests.Clear();
        foreach (var series in ChartViewModel.Series)
            series.RefreshCallback = null;
        _activePlots.Clear();
        ChartViewModel.PlotResolver = null;
        // NM 面板分析同样在后台跑：Cancel + Dispose，防止关窗后继续回写绑定集合。
        _nmCts?.Cancel();
        _nmCts?.Dispose();
        _nmCts = null;
        // spec §10.1.2：profile 目录监听器持有 FileSystemWatcher 句柄并订阅本 VM。
        // 不释放会让「关窗 → 改 profile → 后台重算」这条路径继续作用在已关闭窗口的
        // VM 上，并且每开关一次 Trace Viewer 泄漏一个 watcher + 一个被它钉住的 VM。
        DisposeNmProfileWatcher();
        // 原始帧表的后台扫描同样要取消：关窗后回写绑定集合会抛/泄漏。
        DisposeRawFrameFlow();
        // 事件必须在填充回调清理之后发：视图收到后只退订集合，不能再触碰已取消的填充链。
        Disposed?.Invoke(this, EventArgs.Empty);
        GC.SuppressFinalize(this);
    }
}


// === Null helper classes moved to Helpers/NullAscServices.cs (W20 Task 3) ===
