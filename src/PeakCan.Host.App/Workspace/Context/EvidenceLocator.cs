using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.DataSources;
using PeakCan.HIL.Core;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 反向定位（2b）：上下文里的证据 → 对方 VM 的选中。
/// <para>
/// <b>回环抑制</b>：写对方 VM 的选中会触发对方的发布者，若不抑制就是 A→B→A
/// 无限循环。抑制点在 <see cref="WorkspaceContext.SuppressBroadcast"/>——它是
/// 所有广播的唯一出口，放在这里无法被漏掉；放在发布者里则每个都要记得检查。
/// </para>
/// <para>
/// <b>多实例（4d）</b>：定位器不再固定持有一个 <see cref="TraceViewModel"/>。
/// 每次定位按 <c>activeViewInstanceId</c> 解析目标实例；失败文案写到目标实例的页头，
/// 因为用户看的就是那个实例。全部实例都关了时给出「没有打开的追踪视图」。
/// </para>
/// </summary>
public sealed class EvidenceLocator : IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly Func<string, TraceViewModel?> _resolveTrace;
    private readonly Func<IReadOnlyList<string>> _traceInstanceIds;
    private readonly Func<string?> _activeViewInstanceId;
    private readonly Func<string, bool>? _activateTraceInstance;
    private readonly SignalViewModel _signal;
    private readonly UdsLogAnalysisViewModel? _udsOffline;
    private readonly ReplayViewModel? _replay;
    private readonly IDataSourceRegistry? _dataSources;
    private bool _disposed;

    /// <summary>
    /// 多实例构造器（4d）。定位器不再固定持有一个 TraceViewModel——
    /// 目标实例在每次定位时解析（活动视图是 Trace 就用它，否则取第一个存在的实例）。
    /// </summary>
    /// <param name="resolveTrace">实例 ID → VM；找不到返回 null。</param>
    /// <param name="traceInstanceIds">当前全部 Trace 实例 ID（按注册顺序）。</param>
    /// <param name="activeViewInstanceId">当前活动视图的实例 ID（可能是非 Trace 视图）。</param>
    /// <param name="activateTraceInstance">
    /// 4e-3：激活目标实例并返回成败。AI 证据链接要求在成功前让用户看见目标帧；
    /// 壳以委托形式注入（<c>WorkspaceViewController.Activate</c>）。
    /// 默认 null 保持既有构造点零改动。
    /// </param>
    /// <param name="udsOffline">
    /// 9d：离线分析页 VM。离线证据（<see cref="EvidenceOrigin.UdsOffline"/>）只在这里
    /// 定位，绝不回落到实时 Trace；默认 null 保持既有构造点零改动。
    /// </param>
    public EvidenceLocator(
        WorkspaceContext context,
        Func<string, TraceViewModel?> resolveTrace,
        Func<IReadOnlyList<string>> traceInstanceIds,
        Func<string?> activeViewInstanceId,
        SignalViewModel signal,
        Func<string, bool>? activateTraceInstance = null,
        UdsLogAnalysisViewModel? udsOffline = null,
        ReplayViewModel? replay = null,
        IDataSourceRegistry? dataSources = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _resolveTrace = resolveTrace ?? throw new ArgumentNullException(nameof(resolveTrace));
        _traceInstanceIds = traceInstanceIds ?? throw new ArgumentNullException(nameof(traceInstanceIds));
        _activeViewInstanceId = activeViewInstanceId ?? throw new ArgumentNullException(nameof(activeViewInstanceId));
        _signal = signal ?? throw new ArgumentNullException(nameof(signal));
        _activateTraceInstance = activateTraceInstance;
        _udsOffline = udsOffline;
        _replay = replay;
        _dataSources = dataSources;
        _context.SelectedEvidenceChanged += OnSelectedEvidenceChanged;
        _context.UnresolvedChanged += OnUnresolvedChanged;
    }

    /// <summary>
    /// 单实例兼容构造器：只服务一个 Trace 实例，实例 ID 固定为 <c>"trace"</c>。
    /// 既有测试与无多实例场景用它，行为与改造前一致。
    /// </summary>
    public EvidenceLocator(WorkspaceContext context, TraceViewModel trace, SignalViewModel signal)
        : this(
            context,
            id => string.Equals(id, "trace", StringComparison.Ordinal) ? trace : null,
            () => ["trace"],
            () => "trace",
            signal)
    {
        ArgumentNullException.ThrowIfNull(trace);
    }

    /// <summary>
    /// 源失效时把当前证据标成「已不可信」（§6.4「源失效时证据保留」）。
    /// <para>
    /// 不能只靠 <see cref="OnSelectedEvidenceChanged"/>：<c>MarkUnresolved</c> 不改
    /// 选中，不会重发那条广播。断连后用户什么也看不到，直到他改选别的行——
    /// 而 §6.4 要求「视图层据此把该证据显示为失效样式」。
    /// </para>
    /// <para>只处理「失效的正是当前证据」；别的源失效与用户此刻看的东西无关。</para>
    /// </summary>
    private void OnUnresolvedChanged(string sourceId)
    {
        if (_disposed) return;
        if (_context.SelectedEvidence is not { } evidence) return;
        if (!string.Equals(evidence.SourceId, sourceId, StringComparison.Ordinal)) return;

        // MarkResolved 也走这条事件：源恢复后必须把失效提示撤掉，否则它会永远挂着。
        // （生产目前没有 MarkResolved 调用点——重连产生新 sourceId，旧的永不清理。
        //  但事件是双向的，不能只写不清。）
        if (!_context.IsUnresolved(evidence))
        {
            ClearStale();
            return;
        }

        // 失效提示必须写到证据所属的那个视图：离线证据的源失效只属于离线页，
        // 写进 Trace/Signal 会让用户看着“源已断开”却找不到它说的是哪条证据。
        if (evidence.Origin == EvidenceOrigin.UdsOffline)
            ReportStale("原日志文件已不可用，这条证据仍保留，便于追查", outlet: EvidenceOutlet.UdsOffline);
        else
            ReportStale("原数据源已断开，这条证据不再指向实时数据（仍保留，便于追查）");
    }

    private void OnSelectedEvidenceChanged(EvidenceRef? evidence)
    {
        if (_disposed) return;

        // null = 源视图清空了选中（Clear / 右键空白区 / Reset）。
        // 必须把对方的选中一起清掉，否则界面上还亮着上一行，用户以为还在定位。
        if (evidence is null)
        {
            _context.SuppressBroadcast(() =>
            {
                // 多实例下只清主实例会让别的 Trace 窗口还亮着旧选中，页头的失败/失效
                // 文案也会残留——用户看到「另一个窗口里还高亮着一行，但 evidence 已经清了」。
                foreach (var id in _traceInstanceIds())
                {
                    if (_resolveTrace(id) is not { } vm) continue;
                    vm.SelectedEntry = null;
                    vm.LocateFailureText = "";
                    vm.EvidenceStaleText = "";
                }
                _signal.SelectedSignalKey = null;
                // 9d：context 已无证据，离线页也不能还高亮一行。
                if (_udsOffline is { } offline) offline.SelectedTransaction = null;
            });
            _context.ClearLocateFailure();
            _signal.LocateFailureText = "";
            _signal.EvidenceStaleText = "";
            if (_udsOffline is { } offlineVm)
            {
                offlineVm.LocateFailureText = "";
                offlineVm.EvidenceStaleText = "";
            }
            if (_replay is { } replayVm)
            {
                replayVm.LocateFailureText = "";
                replayVm.EvidenceStaleText = "";
            }
            return;
        }

        // 源级失效（§6.4「源失效时证据保留」）：证据不清、不定位，但**必须让用户看见**。
        // 之前这里只有一句裸 return——失效只存在于内存里，用户界面上毫无提示。
        if (_context.IsUnresolved(evidence))
        {
            if (evidence.Origin == EvidenceOrigin.UdsOffline)
                ReportStale("原日志文件已不可用，这条证据仍保留，便于追查", outlet: EvidenceOutlet.UdsOffline);
            else
                ReportStale("原数据源已断开，这条证据不再指向实时数据（仍保留，便于追查）");
            return;
        }

        // 有效证据：清掉可能残留的失效提示（用户重新选中了别的源/新会话的证据）。
        ClearStale();

        if (IsReplayEvidence(evidence))
        {
            LocateReplay(evidence);
            return;
        }

        // 按 Origin 显式分派。靠「有没有 SignalName」猜会把 UDS 送错分支，
        // 靠「有没有 FrameIdRaw」猜会改变 Trace 的既有行为。
        switch (evidence.Origin)
        {
            case EvidenceOrigin.Signal:
                // 信号侧证据 → 定位到帧
                LocateTrace(evidence);
                return;
            case EvidenceOrigin.Uds:
                // UDS 事务证据带完整响应帧身份 → 直接定位到 Trace 行
                LocateTrace(evidence);
                return;
            case EvidenceOrigin.UdsOffline:
                // 9d：离线证据只服务离线分析页。**绝不**回落到实时 Trace——
                // 离线 SourceId 是文件指纹，与实时域不互通，坐标巧合会选中无关帧。
                LocateUdsOffline(evidence);
                return;
            case EvidenceOrigin.Trace:
            default:
                // 帧侧证据 → 定位到信号
                LocateSignal(evidence);
                return;
        }
    }

    /// <summary>
    /// 目标实例：活动视图本身是 Trace 就用它；否则按注册顺序取第一个存在的实例。
    /// 两者都没有 → null（无任何 Trace 视图）。
    /// </summary>
    private string? ResolveTargetTraceInstanceId()
    {
        if (_activeViewInstanceId() is { } active && _resolveTrace(active) is not null)
            return active;

        foreach (var id in _traceInstanceIds())
        {
            if (_resolveTrace(id) is not null) return id;
        }
        return null;
    }

    /// <summary>主实例兜底：错误文案总得有个地方可写。</summary>
    private TraceViewModel? PrimaryTraceOrNull() => _resolveTrace("trace");

    /// <summary>
    /// 写文案的目标实例。显式传入优先；否则解析活动实例；再否则主实例兜底。
    /// 源失效（<see cref="OnUnresolvedChanged"/>）等无定位目标的路径走这条，
    /// 也能落到用户正看的实例上。
    /// </summary>
    private TraceViewModel? TargetOrFallback(TraceViewModel? target)
    {
        if (target is not null) return target;
        if (ResolveTargetTraceInstanceId() is { } id && _resolveTrace(id) is { } vm) return vm;
        return PrimaryTraceOrNull();
    }

    /// <summary>文案写往哪个视图域。离线失败不得污染实时页头，反之亦然。</summary>
    private enum EvidenceOutlet
    {
        /// <summary>实时 Trace + Signal。</summary>
        Trace,

        /// <summary>仅 UDS 离线分析页。</summary>
        UdsOffline,

        /// <summary>仅回放视图。</summary>
        Replay,
    }

    /// <summary>
    /// 上报失败原因，按 <paramref name="outlet"/> 写对应视图的页头文案
    /// （子 spec §6.4：UI 必须在定位目标视图的页头显示该文案）。
    /// 离线 outlet 只写离线页；实时 outlet 写 Trace + Signal。
    /// VM 不认识 context，由定位器代写。
    /// </summary>
    /// <param name="target">目标 Trace 实例；null 时解析活动实例、再退主实例。</param>
    /// <param name="outlet">
    /// 文案落点。离线证据只写离线页；实时证据维持既有「Trace + Signal 都写」。
    /// </param>
    private void ReportFailure(
        string reason, TraceViewModel? target = null, EvidenceOutlet outlet = EvidenceOutlet.Trace)
    {
        _context.ReportLocateFailure(reason);
        if (outlet == EvidenceOutlet.UdsOffline)
        {
            if (_udsOffline is { } offline) offline.LocateFailureText = reason;
            return;
        }
        if (outlet == EvidenceOutlet.Replay)
        {
            if (_replay is { } replay) replay.LocateFailureText = reason;
            return;
        }
        TargetOrFallback(target)?.LocateFailureText = reason;
        _signal.LocateFailureText = reason;
    }

    /// <summary>定位成功：清掉失败原因（含页头文案）。</summary>
    private void ClearFailure(TraceViewModel? target = null)
    {
        _context.ClearLocateFailure();
        TargetOrFallback(target)?.LocateFailureText = "";
        _signal.LocateFailureText = "";
        // 一次成功定位说明「当前证据」的方向已经明确，离线页上一条失败文案不该再挂着。
        if (_udsOffline is { } offline) offline.LocateFailureText = "";
        if (_replay is { } replay) replay.LocateFailureText = "";
    }

    /// <summary>
    /// 源失效提示（源级，与 <see cref="ReportFailure"/> 的帧级/行级是两个层级）。
    /// <para>
    /// 不写 <c>WorkspaceContext.LastLocateFailure</c>：§6.4 明确要求源失效时
    /// 那个值保持原样，否则会把「上次为什么没定位成功」和「这条证据已不可信」
    /// 混成一条，用户分不清要处理哪一个。
    /// </para>
    /// </summary>
    private void ReportStale(
        string reason, TraceViewModel? target = null, EvidenceOutlet outlet = EvidenceOutlet.Trace)
    {
        if (outlet == EvidenceOutlet.UdsOffline)
        {
            if (_udsOffline is { } offline) offline.EvidenceStaleText = reason;
            return;
        }
        if (outlet == EvidenceOutlet.Replay)
        {
            if (_replay is { } replay) replay.EvidenceStaleText = reason;
            return;
        }
        TargetOrFallback(target)?.EvidenceStaleText = reason;
        _signal.EvidenceStaleText = reason;
    }

    /// <summary>当前证据有效（或已无选中）：清掉失效提示。</summary>
    private void ClearStale(TraceViewModel? target = null)
    {
        TargetOrFallback(target)?.EvidenceStaleText = "";
        _signal.EvidenceStaleText = "";
        if (_udsOffline is { } offline) offline.EvidenceStaleText = "";
        if (_replay is { } replay) replay.EvidenceStaleText = "";
    }

    private void LocateSignal(EvidenceRef evidence)
    {
        var instanceId = ResolveTargetTraceInstanceId();
        if (instanceId is null)
        {
            ReportFailure("没有打开的追踪视图，无法定位");
            return;
        }

        if (_resolveTrace(instanceId) is not { } trace)
        {
            ReportFailure("目标追踪视图不可用");
            return;
        }

        // Trace 侧只给了帧坐标，要靠 DBC 把 CanId 映射成消息名。
        // 失败是**帧级**，不是源级——不能写 unresolved（那会让同源的其它帧一起失效）。
        // 同一 ID 在不同网络中可能指向不同报文。
        if (!trace.TryResolveMessage(evidence.FrameIdRaw ?? 0, evidence.FrameIsExtended ?? false,
                                     out var message, out var dbcFailure, evidence.ChannelHandle))
        {
            // TryResolveMessage 契约：返回 false 时 failureReason 必非 null。
            // 用 ?? 兜底而不是 !，避免契约被破坏时抛 NullReferenceException 掩盖真因。
            ReportFailure(dbcFailure ?? "无法把帧映射到 DBC 消息", trace);
            return;
        }

        // 消息里的第一个信号作为落点（本批只做单信号定位，多信号选择属后续）。
        if (message.Signals.Count == 0)
        {
            ReportFailure($"报文 {message.Name} 没有信号，无法定位", trace);
            return;
        }
        var channel = new ChannelId(evidence.ChannelHandle);
        var signalName = string.IsNullOrEmpty(evidence.SignalName)
            ? message.Signals[0].Name
            : evidence.SignalName;
        var rowKey = new SignalRowKey(channel, message.Name, signalName, evidence.FrameIsExtended);

        // 抑制放在 context 的 Publish 出口：写 VM 选中会触发 SignalSelectionPublisher
        // → context.Publish，不抑制就是 A→B→A。
        bool found = false;
        _context.SuppressBroadcast(() => found = _signal.SelectSignalByKey(rowKey));

        if (!found)
        {
            // 行级失败。两种情形文案必须不同——「被过滤」用户去清搜索词就好，
            // 「还没解码」用户要等帧或检查连接（子 spec §6.4 三档表）。
            var desc = _signal.DescribeSignal(rowKey);
            ReportFailure(
                _signal.ExistsInLatest(rowKey)
                    ? $"信号 {desc} 被搜索过滤掉，不在当前表格中"
                    : $"信号 {desc} 尚未出现在表格中（可能还没收到对应帧）",
                trace);
            return;
        }

        ClearFailure(trace);
    }

    private bool IsReplayEvidence(EvidenceRef evidence)
    {
        if (string.Equals(evidence.ViewInstanceId, "replay", StringComparison.Ordinal)
            || string.Equals(evidence.SourceId, "replay", StringComparison.Ordinal))
        {
            return true;
        }

        if (_dataSources is null) return false;
        foreach (var reference in _dataSources.Active)
        {
            if (reference.Kind == DataSourceKind.Replay
                && string.Equals(reference.Key.SourceId, evidence.SourceId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void LocateReplay(EvidenceRef evidence)
    {
        var key = new DataSourceKey(evidence.SourceId, evidence.SourceRevision);
        if (_dataSources is not null && _dataSources.Active.Any(r => r.Kind == DataSourceKind.Replay))
        {
            if (!_dataSources.IsCurrent(key))
            {
                ReportStale("数据来源已更新，旧证据无法定位", outlet: EvidenceOutlet.Replay);
                return;
            }
        }

        if (_replay is null)
        {
            ReportFailure("回放视图不可用，无法定位", outlet: EvidenceOutlet.Replay);
            return;
        }

        if (!_replay.TryLocateFrame(
                evidence.ChannelHandle,
                evidence.FrameIsExtended ?? false,
                evidence.FrameIdRaw ?? 0,
                evidence.TimestampMicroseconds))
        {
            ReportFailure("目标帧不在当前回放文件中（文件已变化或未加载）", outlet: EvidenceOutlet.Replay);
            return;
        }

        ClearFailure();
        ClearStale();
    }

    /// <summary>
    /// 正常联动的离线定位：选中提交必须抑制发布，否则「context 收到证据 → 定位器
    /// 写选中 → 发布者再发一条」形成回环。该抑制只包住写选中这一段。
    /// </summary>
    private void LocateUdsOffline(EvidenceRef evidence)
        => _context.SuppressBroadcast(() => TryLocateUdsOffline(evidence, out _));

    /// <summary>
    /// 按「坐标（主键）+ 序号（一致性校验/消歧）」在离线报告里选中事务。
    /// <b>本方法本身不抑制发布</b>：AI 回跳成功后共享上下文应跟随用户落点。
    /// 正常联动由 <see cref="LocateUdsOffline"/> 在外层抑制。
    /// </summary>
    public bool TryLocateUdsOffline(EvidenceRef evidence, out string? failure)
    {
        ArgumentNullException.ThrowIfNull(evidence);

        if (_udsOffline is null)
            return Fail("UDS 离线视图不可用，无法定位", out failure);

        if (_udsOffline.Report is not { } report)
            return Fail("UDS 离线报告尚未加载，无法定位", out failure);

        if (!UdsOfflineEvidence.IsValid(evidence))
            return Fail("证据格式无效，无法定位", out failure);

        if (!string.Equals(report.SourceId, evidence.SourceId, StringComparison.Ordinal))
            return Fail("当前 UDS 离线报告与证据来源不一致（文件已更换），无法定位", out failure);

        var coordinate = new UdsOfflineCoordinate(
            evidence.ChannelHandle,
            evidence.TimestampMicroseconds,
            evidence.FrameIdRaw!.Value,
            evidence.FrameIsExtended!.Value);

        var candidates = UdsOfflineEvidence.FindByCoordinate(report, coordinate);
        if (candidates.Count == 0)
            return Fail("目标事务不在当前 UDS 离线报告中（文件已变化或报告不完整）", out failure);

        UdsOfflineTransaction? target = null;
        foreach (var candidate in candidates)
        {
            if (candidate.Index != evidence.TransactionIndex) continue;
            target = candidate;
            break;
        }

        if (target is null)
        {
            // 序号只做一致性校验与消歧，不能反过来当定位主键：坐标相同但序号
            // 对不上时宁可明确失败，也不能跳到另一条事务上。
            return Fail(
                candidates.Count > 1
                    ? "证据与当前报告不一致（存在多条候选事务），无法定位"
                    : "证据序号与当前报告不一致（分析配置已变化），无法定位",
                out failure);
        }

        if (!_udsOffline.TrySelectTransaction(target.Index))
        {
            return Fail(
                string.IsNullOrEmpty(_udsOffline.LocateFailureText)
                    ? "无法激活 UDS 离线视图（可能已被关闭或布局正在重建）"
                    : _udsOffline.LocateFailureText,
                out failure);
        }

        ClearFailure();
        failure = null;
        return true;
    }

    private bool Fail(string reason, out string? failure)
    {
        failure = reason;
        ReportFailure(reason, outlet: EvidenceOutlet.UdsOffline);
        return false;
    }

    /// <summary>
    /// 在目标实例的 Trace 表里选中目标帧。
    /// </summary>
    /// <param name="preferredInstanceId">
    /// 4e-3：显式指定目标实例（AI 证据链接按 <c>ViewInstanceId</c> 回到原实例）。
    /// null 时沿用 4d 的「活动或第一个」规则。既有调用方不传，行为不变。
    /// </param>
    private bool LocateTrace(EvidenceRef evidence, string? preferredInstanceId = null)
    {
        var instanceId = preferredInstanceId ?? ResolveTargetTraceInstanceId();
        if (instanceId is null)
        {
            ReportFailure("没有打开的追踪视图，无法定位");
            return false;
        }

        if (_resolveTrace(instanceId) is not { } trace)
        {
            ReportFailure("目标追踪视图不可用");
            return false;
        }

        // 先在全量 Entries 里找目标帧。找到后还要判断它**在不在可见视图里**——
        // DataGrid 绑的是 EntriesView（过滤后），选一个被过滤隐藏的行等于什么都没做
        // （复审 Important，原记 M2）。
        TraceEntry? target = null;
        foreach (var entry in trace.Entries)
        {
            if (entry.IsEvicted) continue;
            if (entry.Id.Raw != (evidence.FrameIdRaw ?? 0)) continue;
            if (evidence.FrameIsExtended is { } ext
                && (entry.Id.Format == PeakCan.HIL.Core.FrameFormat.Extended) != ext) continue;
            // 格式也必须比：CanId 的同一 Raw 在不同 Format 下是不同标识
            // （标准 11 位 vs 扩展 29 位）。漏比会在「同通道同微秒、同号但
            // 一标准一扩展」的两帧之间选错行。
            if (entry.Channel.Handle != evidence.ChannelHandle) continue;
            if (entry.Timestamp.TotalMicroseconds != evidence.TimestampMicroseconds) continue;
            target = entry;
            break;
        }

        if (target is not null)
        {
            // 行级失败：帧在，但被 Trace 的过滤条件藏起来了。
            // 「被过滤」（清过滤就有）与「已淘汰」（等不回来）必须分开说（§6.4 line 487）。
            if (!trace.EntriesView.Contains(target))
            {
                ReportFailure("目标帧被 Trace 的过滤条件隐藏，清除过滤后可见", trace);
                return false;
            }

            // 同值不写：SelectedEntry 已经是它时，赋值不会发 PropertyChanged，
            // 但更关键的是不要制造「定位器写回 = 新选中」的假象。
            // 短路前也要清失败原因——这次定位其实是成功的，上次的失败文案不该留着。
            if (ReferenceEquals(trace.SelectedEntry, target))
            {
                ClearFailure(trace);
                return true;
            }

            _context.SuppressBroadcast(() => trace.SelectedEntry = target);
            ClearFailure(trace);
            return true;
        }

        // 找不到：先查其他实例是否持有该帧。目标帧可能好好地躺在另一个窗口的缓冲里，
        // 直接判「已淘汰」会让用户以为数据丢了（§4.7「不跨实例搜索」的文案）。
        foreach (var otherId in _traceInstanceIds())
        {
            if (string.Equals(otherId, instanceId, StringComparison.Ordinal)) continue;
            if (_resolveTrace(otherId) is not { } other) continue;
            if (!ContainsFrame(other, evidence)) continue;

            ReportFailure($"目标帧在另一个追踪实例中（{otherId}），本批不跨实例定位", trace);
            return false;
        }

        // 全部实例都没有。判据**只看目标实例**：扇出给所有实例的是同一批帧，
        // 晚注册的实例只是起点更晚——扫全部实例会把「这个窗口开得晚」误判成「已淘汰」。
        // 「已被淘汰」和「尚未收到」要分开说——前者等不回来，后者等等就有。
        var evicted = trace.Entries.Any(e =>
            !e.IsEvicted
            && e.Id.Raw == (evidence.FrameIdRaw ?? 0)
            && (evidence.FrameIsExtended is not { } wantExt
                || (e.Id.Format == PeakCan.HIL.Core.FrameFormat.Extended) == wantExt)
            && e.Channel.Handle == evidence.ChannelHandle
            && e.Timestamp.TotalMicroseconds > evidence.TimestampMicroseconds);

        ReportFailure(evicted
            ? "原帧已被 MaxRows 淘汰，不在 Trace 窗口中"
            : "原帧尚未出现在 Trace 窗口中（可能还没收到）", trace);
        return false;
    }

    /// <summary>
    /// AI 证据链接的「回到某一帧」入口（4e-3 子 spec §5.4）。与
    /// <see cref="LocateTrace"/> 共用匹配与文案，但返回布尔结果供调用方决策；
    /// 成功时不写 Signal 侧选中（方向与 2b 联动相反）。
    /// <para>
    /// <b>可见落点是成功的一部分</b>：只写 <see cref="TraceViewModel.SelectedEntry"/>
    /// 时用户可能停在 AI 页/别的实例，看到的是「什么都没发生」。因此先按
    /// <c>ViewInstanceId</c> 解析**原实例**并激活它；激活失败必须返回 false。
    /// </para>
    /// </summary>
    public bool TryLocateFrame(EvidenceRef evidence, out string? failure)
    {
        ArgumentNullException.ThrowIfNull(evidence);

        // Trace 证据必须回到**产生它的那个实例**（fable R1 重要 I6）。
        // 用户从 trace#2 选的帧，链接就该回 trace#2——而不是当前活动的 trace#1。
        // 原实例已关闭时明确失败，不跳到别的实例：帧可能还在（扇出），但用户
        // 看到的不是原来的视图，且 4d 的「在另一个实例中」文案会被误读成成功。
        string? preferred = null;
        if (evidence.Origin == EvidenceOrigin.Trace
            && !string.IsNullOrWhiteSpace(evidence.ViewInstanceId))
        {
            if (_resolveTrace(evidence.ViewInstanceId) is null)
            {
                failure = "该证据所属的追踪视图已关闭，无法定位";
                return false;
            }
            preferred = evidence.ViewInstanceId;
        }

        // 9d：离线证据走 Origin == UdsOffline + ViewInstanceId "uds.logAnalysis"，
        // 由 LocateUdsOffline 服务（离线 SourceId 与实时域不互通）。
        // 本方法只服务 Origin == Trace 的帧回跳。
        var targetId = preferred ?? ResolveTargetTraceInstanceId();
        if (targetId is null)
        {
            failure = "没有打开的追踪视图，无法定位";
            return false;
        }

        // 让用户看见：AI 视图在前台，只写 SelectedEntry 用户看不到。
        // **激活失败必须返回 false**：委托是 Func<string, bool>，不是 Action——
        // 壳会 catch 激活异常并只写状态栏，void 无法区分。
        if (_activateTraceInstance is { } activate && !activate(targetId))
        {
            failure = "无法激活目标追踪视图（可能已被关闭或布局正在重建）";
            return false;
        }

        if (!LocateTrace(evidence, targetId))
        {
            failure = _context.LastLocateFailure;
            return false;
        }

        // 回跳成功后同步当前证据，但不触发重定位广播（fable R2 重要 I2）：
        // 否则 context 仍指着旧证据，断连时的 unresolved 提示会按旧证据走。
        _context.SetCurrentEvidenceWithoutBroadcast(
            evidence with { ViewInstanceId = targetId });
        failure = null;
        return true;
    }

    /// <summary>
    /// 某实例是否持有这一帧。四项判定与 <see cref="LocateTrace"/> 的查找循环一致——
    /// 只看 ID 会让「另一实例里同号不同帧」误报成「目标帧在那儿」。
    /// </summary>
    private static bool ContainsFrame(TraceViewModel trace, EvidenceRef evidence)
    {
        foreach (var entry in trace.Entries)
        {
            if (entry.IsEvicted) continue;
            if (entry.Id.Raw != (evidence.FrameIdRaw ?? 0)) continue;
            if (evidence.FrameIsExtended is { } ext
                && (entry.Id.Format == PeakCan.HIL.Core.FrameFormat.Extended) != ext) continue;
            if (entry.Channel.Handle != evidence.ChannelHandle) continue;
            if (entry.Timestamp.TotalMicroseconds != evidence.TimestampMicroseconds) continue;
            return true;
        }
        return false;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _context.SelectedEvidenceChanged -= OnSelectedEvidenceChanged;
        _context.UnresolvedChanged -= OnUnresolvedChanged;
    }
}
