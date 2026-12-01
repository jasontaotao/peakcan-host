using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 反向定位（2b）：上下文里的证据 → 对方 VM 的选中。
/// <para>
/// <b>回环抑制</b>：写对方 VM 的选中会触发对方的发布者，若不抑制就是 A→B→A
/// 无限循环。抑制点在 <see cref="WorkspaceContext.SuppressBroadcast"/>——它是
/// 所有广播的唯一出口，放在这里无法被漏掉；放在发布者里则每个都要记得检查。
/// </para>
/// </summary>
public sealed class EvidenceLocator : IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly TraceViewModel _trace;
    private readonly SignalViewModel _signal;
    private bool _disposed;

    public EvidenceLocator(
        WorkspaceContext context, TraceViewModel trace, SignalViewModel signal)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _trace = trace ?? throw new ArgumentNullException(nameof(trace));
        _signal = signal ?? throw new ArgumentNullException(nameof(signal));
        _context.SelectedEvidenceChanged += OnSelectedEvidenceChanged;
        _context.UnresolvedChanged += OnUnresolvedChanged;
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
                _trace.SelectedEntry = null;
                _signal.SelectedSignalKey = null;
            });
            ClearFailure();
            ClearStale();
            return;
        }

        // 源级失效（§6.4「源失效时证据保留」）：证据不清、不定位，但**必须让用户看见**。
        // 之前这里只有一句裸 return——失效只存在于内存里，用户界面上毫无提示。
        if (_context.IsUnresolved(evidence))
        {
            ReportStale("原数据源已断开，这条证据不再指向实时数据（仍保留，便于追查）");
            return;
        }

        // 有效证据：清掉可能残留的失效提示（用户重新选中了别的源/新会话的证据）。
        ClearStale();

        // 方向按 SignalName 有无判定。LocateSignal 补全后不会再写回带信号名的证据，
        // 所以不存在「补全证据再被当成 Signal→Trace」的循环。
        if (evidence.SignalName is not null)
        {
            LocateTrace(evidence);
            return;
        }

        LocateSignal(evidence);
    }

    /// <summary>
    /// 上报失败原因，同时写进两个 VM 的页头文案（子 spec §6.4：UI 必须在定位
    /// 目标视图的页头显示该文案）。VM 不认识 context，由定位器代写。
    /// </summary>
    private void ReportFailure(string reason)
    {
        _context.ReportLocateFailure(reason);
        _trace.LocateFailureText = reason;
        _signal.LocateFailureText = reason;
    }

    /// <summary>定位成功：清掉失败原因（含页头文案）。</summary>
    private void ClearFailure()
    {
        _context.ClearLocateFailure();
        _trace.LocateFailureText = "";
        _signal.LocateFailureText = "";
    }

    /// <summary>
    /// 源失效提示（源级，与 <see cref="ReportFailure"/> 的帧级/行级是两个层级）。
    /// <para>
    /// 不写 <c>WorkspaceContext.LastLocateFailure</c>：§6.4 明确要求源失效时
    /// 那个值保持原样，否则会把「上次为什么没定位成功」和「这条证据已不可信」
    /// 混成一条，用户分不清要处理哪一个。
    /// </para>
    /// </summary>
    private void ReportStale(string reason)
    {
        _trace.EvidenceStaleText = reason;
        _signal.EvidenceStaleText = reason;
    }

    /// <summary>当前证据有效（或已无选中）：清掉失效提示。</summary>
    private void ClearStale()
    {
        _trace.EvidenceStaleText = "";
        _signal.EvidenceStaleText = "";
    }

    private void LocateSignal(EvidenceRef evidence)
    {
        // Trace 侧只给了帧坐标，要靠 DBC 把 CanId 映射成消息名。
        // 失败是**帧级**，不是源级——不能写 unresolved（那会让同源的其它帧一起失效）。
        if (!_trace.TryResolveMessage(evidence.FrameIdRaw ?? 0, evidence.FrameIsExtended ?? false,
                                      out var message, out var dbcFailure))
        {
            // TryResolveMessage 契约：返回 false 时 failureReason 必非 null。
            // 用 ?? 兜底而不是 !，避免契约被破坏时抛 NullReferenceException 掩盖真因。
            ReportFailure(dbcFailure ?? "无法把帧映射到 DBC 消息");
            return;
        }

        // 消息里的第一个信号作为落点（本批只做单信号定位，多信号选择属后续）。
        if (message.Signals.Count == 0)
        {
            ReportFailure($"报文 {message.Name} 没有信号，无法定位");
            return;
        }
        var signalName = message.Signals[0].Name;

        // 抑制放在 context 的 Publish 出口：写 VM 选中会触发 SignalSelectionPublisher
        // → context.Publish，不抑制就是 A→B→A。
        bool found = false;
        _context.SuppressBroadcast(() => found = _signal.SelectSignalByKey(message.Name, signalName));

        if (!found)
        {
            // 行级失败。两种情形文案必须不同——「被过滤」用户去清搜索词就好，
            // 「还没解码」用户要等帧或检查连接（子 spec §6.4 三档表）。
            ReportFailure(
                _signal.ExistsInLatest(message.Name, signalName)
                    ? $"信号 {message.Name}.{signalName} 被搜索过滤掉，不在当前表格中"
                    : $"信号 {message.Name}.{signalName} 尚未出现在表格中（可能还没收到对应帧）");
            return;
        }

        ClearFailure();
    }

    private void LocateTrace(EvidenceRef evidence)
    {
        // 先在全量 Entries 里找目标帧。找到后还要判断它**在不在可见视图里**——
        // DataGrid 绑的是 EntriesView（过滤后），选一个被过滤隐藏的行等于什么都没做
        // （复审 Important，原记 M2）。
        TraceEntry? target = null;
        foreach (var entry in _trace.Entries)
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
            if (!_trace.EntriesView.Contains(target))
            {
                ReportFailure("目标帧被 Trace 的过滤条件隐藏，清除过滤后可见");
                return;
            }

            // 同值不写：SelectedEntry 已经是它时，赋值不会发 PropertyChanged，
            // 但更关键的是不要制造「定位器写回 = 新选中」的假象。
            // 短路前也要清失败原因——这次定位其实是成功的，上次的失败文案不该留着。
            if (ReferenceEquals(_trace.SelectedEntry, target))
            {
                ClearFailure();
                return;
            }

            _context.SuppressBroadcast(() => _trace.SelectedEntry = target);
            ClearFailure();
            return;
        }

        // 找不到：帧级失败，不写 unresolved，不滚到近似帧（§8）。
        // 「已被淘汰」和「尚未收到」要分开说——前者等不回来，后者等等就有。
        // 判据：Entries 里同 ID + 同通道的行还在，且它们的时间戳都比目标新，
        // 说明目标帧曾经存在过、被 FIFO 挤掉了；否则是还没到。
        // 帧格式也必须比：标准 11 位与扩展 29 位的同号帧是两条不同报文。
        // 漏比会把「扩展帧还没到」误报成「标准帧已被淘汰」——前者等等就有，
        // 后者等多久都没有（§6.4 line 487 明令这两种文案不得合并）。
        var evicted = _trace.Entries.Any(e =>
            !e.IsEvicted
            && e.Id.Raw == (evidence.FrameIdRaw ?? 0)
            && (evidence.FrameIsExtended is not { } wantExt
                || (e.Id.Format == PeakCan.HIL.Core.FrameFormat.Extended) == wantExt)
            && e.Channel.Handle == evidence.ChannelHandle
            && e.Timestamp.TotalMicroseconds > evidence.TimestampMicroseconds);

        ReportFailure(evicted
            ? "原帧已被 MaxRows 淘汰，不在 Trace 窗口中"
            : "原帧尚未出现在 Trace 窗口中（可能还没收到）");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _context.SelectedEvidenceChanged -= OnSelectedEvidenceChanged;
        _context.UnresolvedChanged -= OnUnresolvedChanged;
    }
}
