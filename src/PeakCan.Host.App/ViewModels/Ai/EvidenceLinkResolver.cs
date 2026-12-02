using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Context;

namespace PeakCan.Host.App.ViewModels;

/// <summary>证据链接的解析结果（4e-3 子 spec §5.1）。</summary>
public enum LinkOutcome
{
    /// <summary>Trace 帧命中 / UDS 事务回跳 / NM 事件命中。</summary>
    Located,

    /// <summary>源已卸载（unresolved）。实时会话 ID 与离线报告文件名共用该集合。</summary>
    StaleSource,

    /// <summary>目标帧/事件/事务不在目标视图里。</summary>
    TargetGone,

    /// <summary>
    /// ID 不在当前对话里。由 <see cref="AiConversationViewModel.OpenEvidence"/>
    /// 直接表达——resolver 的输入已是一份快照，不会返回它。
    /// </summary>
    UnknownEvidence,

    /// <summary>NM：没有可用的 NM 面板（TraceViewer 窗口没开）。</summary>
    NoHost,
}

/// <summary>一次链接解析的结果。<see cref="Message"/> 在成功时可为副作用提示。</summary>
public sealed record LinkResult(LinkOutcome Outcome, string? Message);

/// <summary>
/// AI 回答里的证据链接 → 源视图定位（4e-3 子 spec §5）。
/// <para>
/// <b>壳内构造，不是 DI 单例</b>：<see cref="EvidenceLocator"/> 依赖 AppShell 的
/// 实例字典与活动视图，只存在于 <c>InitializeDockShell</c>。
/// </para>
/// <para>
/// resolver 只做「快照 → 定位」，无 UI 状态依赖，可直接单测。
/// ID → 快照的查找由 <see cref="AiConversationViewModel"/> 完成（它是
/// <c>ChatMessages</c> 的唯一所有者）；resolver 反过来依赖它会在构造上成环。
/// </para>
/// </summary>
public sealed class EvidenceLinkResolver
{
    private readonly WorkspaceContext _context;
    private readonly EvidenceLocator _locator;
    private readonly ITraceViewHostAccessor _hostAccessor;
    private readonly UdsLogAnalysisViewModel _udsOffline;

    public EvidenceLinkResolver(
        WorkspaceContext context,
        EvidenceLocator locator,
        ITraceViewHostAccessor hostAccessor,
        UdsLogAnalysisViewModel udsOffline)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _locator = locator ?? throw new ArgumentNullException(nameof(locator));
        _hostAccessor = hostAccessor ?? throw new ArgumentNullException(nameof(hostAccessor));
        _udsOffline = udsOffline ?? throw new ArgumentNullException(nameof(udsOffline));
    }

    /// <summary>把一份证据快照解析成定位动作。</summary>
    public LinkResult Resolve(HandoffEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);

        // 1. NM 没有帧坐标，**必须在 Anchor 判空之前分流**——否则 NM 证据会被
        //    「没有可定位的帧坐标」误杀。NM 也不做 unresolved 检查：它的 SourceId
        //    是 TraceViewer registry 的 GUID，落点只由当前 NM 报告决定。
        if (evidence.Origin == HandoffOrigin.Nm)
            return ResolveNm(evidence);

        // 2. 源级失效优先于帧坐标缺失（2b：源级 > 帧级/行级）。
        //    UDS 没有响应帧时 Anchor 为 null；旧报告的 SourceId 仍应报「来源已卸载」，
        //    而不是「没有可定位的帧坐标」。
        if (_context.IsUnresolved(evidence.SourceId))
            return new LinkResult(LinkOutcome.StaleSource,
                $"这条证据的来源已卸载（{evidence.SourceId}），无法定位；重新加载源后可再次点击");

        // 3. Anchor 判空：UDS 无响应帧时 Anchor 为 null。
        if (evidence.Anchor is not { } anchor)
            return new LinkResult(LinkOutcome.TargetGone,
                "这条证据没有可定位的帧坐标（例如事务没有收到响应帧）");

        // 4. 按 Origin 路由。
        return evidence.Origin switch
        {
            HandoffOrigin.Trace => ResolveTrace(anchor),
            HandoffOrigin.Uds => ResolveUds(evidence, anchor),
            _ => new LinkResult(LinkOutcome.TargetGone, "未知的证据来源"),
        };
    }

    private LinkResult ResolveTrace(EvidenceRef anchor)
        => _locator.TryLocateFrame(anchor, out var failure)
            ? new LinkResult(LinkOutcome.Located, null)
            : new LinkResult(LinkOutcome.TargetGone, failure);

    private LinkResult ResolveUds(HandoffEvidence evidence, EvidenceRef anchor)
    {
        // **离线 UDS 坐标不能拿去定位实时 Trace**（R2 阻断 B4）：
        // anchor.SourceId 是文件名，工作台 Trace 的源是实时会话 GUID，两者没有
        // 可验证的映射。LocateTrace 只比帧四项，不校验 SourceId——实时缓冲里
        // 恰有同 ID/格式/通道/微秒的帧时，会选中一条与报告无关的数据。
        // 本批没有「离线源 ↔ 工作台 Trace 实例」的加载关系，因此不做帧定位。
        //
        // 可验证的落点是**离线分析页的事务**：报告仍是同一份、序号仍存在时选中它，
        // 并激活 uds.logAnalysis 视图。
        if (evidence.Selected is UdsSelected u
            && _udsOffline.Report is { } report
            && string.Equals(report.SourceId, evidence.SourceId, StringComparison.Ordinal)
            && _udsOffline.TrySelectTransaction(u.TransactionIndex))
        {
            return new LinkResult(LinkOutcome.Located,
                "该证据来自离线报告，已回到分析页的对应事务（离线报告不参与实时帧定位）");
        }

        return new LinkResult(LinkOutcome.TargetGone,
            "无法回到该离线报告的事务（报告已重新分析，或分析页视图不可用）；请重新加载报告后再试");
    }

    private LinkResult ResolveNm(HandoffEvidence evidence)
    {
        if (evidence.Selected is not NmSelected nm)
            return new LinkResult(LinkOutcome.TargetGone, "NM 证据缺少事件描述");

        // 只有 TraceViewer 窗口开着时才有 NM 面板。窗口没开 → NoHost，不是
        // TargetGone：前者用户开窗就能定位，后者是「开了但事件不在」。
        if (_hostAccessor.CurrentTraceViewHost is not INmPanelNavigator navigator)
            return new LinkResult(LinkOutcome.NoHost,
                "NM 面板不在当前窗口中；请打开追踪窗口并完成 NM 分析后再点击");

        // 成功时 message 可带副作用提示（清筛选）；失败时是原因。
        return navigator.TrySelectEvent(nm, out var message)
            ? new LinkResult(LinkOutcome.Located, message)
            : new LinkResult(LinkOutcome.TargetGone, message);
    }
}
