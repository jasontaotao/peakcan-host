using System.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.DataSources;
using PeakCan.Host.Core.Resources;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 壳级证据接线：共享上下文、实时/离线发布器、证据定位器与 AI 链接解析器。
/// <para>
/// 从 <c>AppShell</c> 抽出的独立编排服务：只依赖组合根注入的领域 VM 集合与壳级服务，
/// 不再从 <see cref="AppShellViewModel"/> 读取领域 VM 投影。
/// </para>
/// </summary>
internal sealed class ShellEvidenceCoordinator : IDisposable
{
    private readonly WorkspaceContext _context = new();
    private readonly Dictionary<string, TraceSelectionPublisher> _tracePublishers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TraceViewModel> _traceInstances = new(StringComparer.Ordinal);
    private readonly EvidenceSourceIdProvider _sourceIdProvider;
    private readonly AiConversationViewModel? _ai;
    private readonly IViewPresenter _presenter;
    private SignalSelectionPublisher? _signalPublisher;
    private UdsSelectionPublisher? _udsPublisher;
    private UdsViewModel? _subscribedUds;
    private UdsOfflineSourceTracker? _udsOfflineSourceTracker;
    private UdsOfflineSelectionPublisher? _udsOfflinePublisher;
    private EvidenceLocator? _evidenceLocator;
    private bool _disposed;

    public ShellEvidenceCoordinator(
        ShellDomainViewModels domains,
        UdsViewModel uds,
        UdsLogAnalysisViewModel? udsLogAnalysis,
        EvidenceSourceIdProvider sourceIdProvider,
        IDataSourceRegistry? dataSources,
        IProjectResources? projectResources,
        ILogger<UdsOfflineSelectionPublisher>? offlineLogger,
        AiConversationViewModel? ai,
        TraceChatToolContext? chatToolContext,
        Func<string?> activeViewInstanceId,
        Func<string, bool>? activateTraceInstance,
        IViewPresenter presenter)
    {
        ArgumentNullException.ThrowIfNull(domains);
        ArgumentNullException.ThrowIfNull(uds);
        ArgumentNullException.ThrowIfNull(sourceIdProvider);
        ArgumentNullException.ThrowIfNull(activeViewInstanceId);
        ArgumentNullException.ThrowIfNull(presenter);

        _sourceIdProvider = sourceIdProvider;
        _ai = ai;
        _presenter = presenter;

        // 4e-4：离线报告的源生命周期必须独立于 AI 是否注入——AI 分支只装 resolver。
        // 9d：离线选中 → 共享证据的发布器与 tracker 同建，同绑壳生命周期。
        if (udsLogAnalysis is { } logAnalysis)
        {
            logAnalysis.SourceRevisionProvider = id => EvidenceSourceVersion.Resolve(dataSources, id);
            _udsOfflineSourceTracker = new UdsOfflineSourceTracker(
                _context, logAnalysis, dataSources, projectResources);
            // Report 只用于清空；发布由 SelectedTransaction 驱动（spec §3.3）。
            // NullLogger 是测试壳的测试友好兜底，不是吞异常——生产组合根已注入真实 logger。
            _udsOfflinePublisher = new UdsOfflineSelectionPublisher(
                _context, logAnalysis,
                offlineLogger ?? NullLogger<UdsOfflineSelectionPublisher>.Instance,
                id => EvidenceSourceVersion.Resolve(dataSources, id));
        }

        // 2c：主实例的发布者；其余实例在 EnsureInstanceWiring 里按需补建。
        _tracePublishers["trace"] = new TraceSelectionPublisher(
            _context, domains.Trace, _sourceIdProvider, "trace");
        _traceInstances["trace"] = domains.Trace;
        _signalPublisher = new SignalSelectionPublisher(
            _context, domains.Signal, _sourceIdProvider, "signal.data");
        // 4d：UDS 事务选中 → 证据。UdsViewModel 是单例，发布者随壳生命周期，
        // 订阅它的 SelectedTransaction 变化（DataGrid 选中驱动，UI 线程）。
        _udsPublisher = new UdsSelectionPublisher(
            _context, "uds.session", () => _sourceIdProvider.CurrentRevision);
        _subscribedUds = uds;
        _subscribedUds.PropertyChanged += OnUdsSelectionChanged;
        // 4d §4.7：定位器按实例解析目标——`_traceInstances` 是唯一同时持有 ID 与 VM 的
        // 登记处（`TraceInstanceHub` 只有 VM 没有 ID）。活动视图可能不是 Trace，
        // 定位器内部会回退到第一个存在的实例。
        _evidenceLocator = new EvidenceLocator(
            _context,
            id => _traceInstances.TryGetValue(id, out var vm) ? vm : null,
            () => _traceInstances.Keys.ToArray(),
            activeViewInstanceId,
            domains.Signal,
            // 4e-3：AI 证据链接的「让用户看见」——激活失败必须能上报给定位器，
            // 否则「选中了后台行」会被当成 Located。
            activateTraceInstance,
            // 9d：离线证据只在这里定位；null 时定位器对 UdsOffline 证据明确失败，
            // 不会回落到实时 Trace。
            udsOffline: udsLogAnalysis,
            replay: domains.Replay,
            dataSources: dataSources);

        // 4e-3：工作台 Trace 视图的「在 AI 中分析」依赖（唯一安装入口）。
        // AI 未注入（既有测试构造路径）时保持命令禁用，不静默退化。
        if (ai is not null)
        {
            domains.Trace.ConfigureHandoff(
                ai, () => _sourceIdProvider.Current, "trace", presenter,
                () => _sourceIdProvider.CurrentRevision);

            // 4e-3：证据链接解析器。依赖壳内 locator 与工具上下文。
            // 9d：离线 VM 不再是 resolver 的构造前提——定位器持有的离线 VM 可为 null，
            // UdsOffline 证据会得到明确失败文案；Trace/NM 链接不得被离线页存在与否
            // 拖累（Task 7 评审：原先的 UdsLogAnalysis 判空是过度门控）。
            // 只有工具上下文缺失才无法构造（它是 NM 链接的宿主访问器）。
            if (chatToolContext is null)
            {
                Serilog.Log.Warning("Evidence links unavailable: ChatToolContext not injected");
            }
            else
            {
                if (udsLogAnalysis is null)
                {
                    Serilog.Log.Warning(
                        "UDS offline evidence links unavailable: UdsLogAnalysis not injected");
                }

                ai.LinkResolver = new EvidenceLinkResolver(_context, _evidenceLocator, chatToolContext);
            }
        }
    }

    public WorkspaceContext Context => _context;

    public TraceSelectionPublisher? PrimaryTracePublisher
        => _tracePublishers.TryGetValue("trace", out var publisher) ? publisher : null;

    public SignalSelectionPublisher? SignalPublisher => _signalPublisher;

    public EvidenceLocator? Locator => _evidenceLocator;

    /// <summary>会话结束时把旧 sourceId 标成 unresolved。</summary>
    public void MarkUnresolved(string sourceId) => _context.MarkUnresolved(sourceId);

    /// <summary>UDS 离线源真正关闭/丢弃时显式失效。</summary>
    public void OnSourceClosed() => _udsOfflineSourceTracker?.OnSourceClosed();

    /// <summary>
    /// 2c §3.9：每个 Trace 实例各自一个发布者（证据里的 viewInstanceId 必须区分实例）。
    /// 订阅挂在实例生命周期上，不挂 Loaded/Unloaded——浮动/停回会重复订阅。
    /// </summary>
    public void EnsureInstanceWiring(string viewInstanceId, TraceViewModel vm)
    {
        if (_disposed) return;
        if (!_tracePublishers.ContainsKey(viewInstanceId))
        {
            _tracePublishers[viewInstanceId] = new TraceSelectionPublisher(
                _context, vm, _sourceIdProvider, viewInstanceId);
        }

        _traceInstances[viewInstanceId] = vm;

        // 4e-3：每个实例的「在 AI 中分析」——视图实例 ID 参与证据锚点，
        // 链接据此回到产生证据的原实例。AI 未注入时保持命令禁用。
        if (_ai is { } ai)
        {
            vm.ConfigureHandoff(
                ai, () => _sourceIdProvider.Current, viewInstanceId, _presenter,
                () => _sourceIdProvider.CurrentRevision);
        }
    }

    /// <summary>移除 Trace 实例时释放它的发布者并返回对应 VM（供壳做后续清理）。</summary>
    public TraceViewModel? RemoveTraceInstance(string viewInstanceId)
    {
        if (_tracePublishers.Remove(viewInstanceId, out var publisher)) publisher.Dispose();
        return _traceInstances.Remove(viewInstanceId, out var vm) ? vm : null;
    }

    public void RemoveSignalPublisher()
    {
        _signalPublisher?.Dispose();
        _signalPublisher = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _evidenceLocator?.Dispose();
        _evidenceLocator = null;
        foreach (var publisher in _tracePublishers.Values) publisher.Dispose();
        _tracePublishers.Clear();
        _traceInstances.Clear();
        _signalPublisher?.Dispose();
        _signalPublisher = null;
        // UdsViewModel 是 DI 单例，生命周期长于本窗口：不退订的话，它会一直持有
        // 已关闭的 AppShell 实例（PropertyChanged 委托链 → 泄漏）。
        _subscribedUds?.PropertyChanged -= OnUdsSelectionChanged;
        _subscribedUds = null;
        _udsPublisher?.Dispose();
        _udsPublisher = null;
        // 9d：发布器先于 tracker 释放。两者都订阅同一离线 VM，先退发布器可保证
        // 「释放开始后不再有新证据」；且必须在 context 置空之前完成。
        _udsOfflinePublisher?.Dispose();
        _udsOfflinePublisher = null;
        // 4e-4：必须在 context 置空之前退订；否则离线报告仍持有旧 context。
        _udsOfflineSourceTracker?.Dispose();
        _udsOfflineSourceTracker = null;
    }

    private void OnUdsSelectionChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(UdsViewModel.SelectedTransaction)) return;
        if (_subscribedUds is null) return;
        _udsPublisher?.Publish(_subscribedUds.SelectedTransaction, _sourceIdProvider.Current);
    }
}
