namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// 共享上下文（总 spec §4.3）。只广播「谁选中了什么」，不拥有数据来源。
/// <para>
/// 刻意保持极小：本批（2b）只需要选中证据的单条广播与 unresolved 集合。
/// 时间光标、可视范围、联动组的完整订阅表属后续批次，不在 2b 范围。
/// </para>
/// </summary>
public sealed class WorkspaceContext
{
    private readonly HashSet<string> _unresolved = new(StringComparer.Ordinal);
    private int _broadcastSuppressed;

    // 谁是当前选中证据的所有者；null 表示无主/导航产物。
    //
    // 发布者按引用相等判所有权时需要知道「这条选中由哪个发布者写的」。
    // 定位器 AI 回跳用 SetCurrentEvidenceWithoutBroadcast 写入一个导航实例，
    // 它不属于任何发布者——记录 null 让任一发布者的「清空选中」都能收走它。
    private EvidenceRef? _selectedOwner;

    /// <summary>当前选中证据；null 表示无选中。</summary>
    public EvidenceRef? SelectedEvidence { get; private set; }

    /// <summary>选中证据变化。参数为新的证据引用；清空选中时为 null。</summary>
    public event Action<EvidenceRef?>? SelectedEvidenceChanged;

    /// <summary>unresolved 集合变化（源卸载/恢复）。与选中广播分开，互不冒充。</summary>
    public event Action<string>? UnresolvedChanged;

    /// <summary>已进入 unresolved 的 sourceId 集合（源卸载/删除）。</summary>
    public IReadOnlyCollection<string> Unresolved => _unresolved;

    /// <summary>
    /// 最近一次定位失败的原因；null 表示上次定位成功或还没定位过。
    /// <para>
    /// <b>与 <see cref="Unresolved"/> 是两个层级。</b><see cref="Unresolved"/> 是源级
    /// （会话断开、文件删除，影响该源全部证据）；本属性是帧级/行级（DBC 未加载、
    /// ID 不在 DBC、行被过滤掉），只影响这一次定位。把帧级失败写进 unresolved
    /// 会让同源其它合法证据一起失效（子 spec §6.4「定位失败的两个层级」）。
    /// </para>
    /// </summary>
    public string? LastLocateFailure { get; private set; }

    /// <summary>定位失败原因变化。参数为新的原因；定位成功时传 null。</summary>
    public event Action<string?>? LocateFailureChanged;

    /// <summary>发布 Trace 侧选中。发布者调用。</summary>
    public void PublishTraceEvidence(EvidenceRef evidence) => Publish(evidence);

    /// <summary>发布 Signal 侧选中。发布者调用。</summary>
    public void PublishSignalEvidence(EvidenceRef evidence) => Publish(evidence);

    /// <summary>发布 UDS 事务证据。与另两个别名走同一条 <see cref="Publish"/>。</summary>
    public void PublishUdsEvidence(EvidenceRef evidence) => Publish(evidence);

    /// <summary>
    /// 广播「无选中」。视图侧清空选中（`Clear`、右键空白区）时必须调用，
    /// 不能靠发布者静默跳过——那会让 context 留着旧证据，两边脱节。
    /// <para>
    /// <b>不受 <see cref="SuppressBroadcast"/> 抑制。</b>抑制是为了打断
    /// 「定位器写选中 → 发布者再发 → 定位器再写」的循环；而「无选中」这条
    /// 不可能成环——定位器收到 null 直接清对方选中并返回。把它也抑制掉，
    /// 等于在定位过程中让清空信号丢失，留下「对方还亮着」的残留状态。
    /// </para>
    /// </summary>
    public void ClearSelectedEvidence()
    {
        // 幂等：已经是「无选中」时不再广播。
        //
        // 这不是优化，是防重入。定位器收到 null 后在抑制块里把两个 VM 都置 null，
        // 那次写入会触发发布者的 ClearSelectedEvidence——它不受抑制，于是再次
        // 进入本方法、再次广播。第二次进来时状态已是 null，若继续往下走就会
        // 给订阅者发第二条重复的「无选中」（实测 null 广播计数 = 2）。
        // 挡在这里后，递归在第一层就终止。
        if (SelectedEvidence is null && LastLocateFailure is null) return;

        SelectedEvidence = null;
        _selectedOwner = null;
        // 选中都没了，上一次定位失败的文案也不该继续挂着——它描述的是
        // 「为什么这条选中没定位成功」，选中没了就失去所指。
        ClearLocateFailure();
        SelectedEvidenceChanged?.Invoke(null);
    }

    /// <summary>
    /// 仅当当前证据属于调用方时清空。两种归属：
    /// <list type="number">
    /// <item>当前证据就是 <paramref name="ownerPublished"/> 这个实例（发布者自己发布的）；</item>
    /// <item>当前证据无主（AI 回跳导航写入的产物），且它的 <c>ViewInstanceId</c>
    /// 正是 <paramref name="ownerViewInstanceId"/>——即导航落点就是调用方所在的视图。</item>
    /// </list>
    /// <para>
    /// <b>用引用相等，不用 SourceId、也不用 record 的值相等：</b>Trace 与 Signal
    /// 共用同一个实时会话 SourceId；值相等还会把「另一视图发布的同坐标证据」当成
    /// 自己的。只有发布出去的那个实例才是所有权凭证。
    /// </para>
    /// <para>
    /// <b>无主证据按视图实例精确匹配：</b>导航产物没有发布者，但它的
    /// <c>ViewInstanceId</c> 记录了回跳目标。只按「无主」清空会让任一视图的
    /// 清空动作误清另一个视图的导航结果（例如清 Signal 选中却抹掉 trace#2 的高亮）。
    /// </para>
    /// </summary>
    public void ClearSelectedEvidenceIfOwned(EvidenceRef? ownerPublished, string ownerViewInstanceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerViewInstanceId);
        if (SelectedEvidence is null) return;

        if (ReferenceEquals(SelectedEvidence, ownerPublished))
        {
            ClearSelectedEvidence();
            return;
        }

        // 无主导航证据：只允许它的落点视图清空。否则 AI 回跳写入的实例会残留，
        // 但也不能让任何视图都能清——否则跨视图误清。
        if (_selectedOwner is null
            && string.Equals(SelectedEvidence.ViewInstanceId, ownerViewInstanceId, StringComparison.Ordinal))
        {
            ClearSelectedEvidence();
        }
    }

    /// <summary>上报一次帧级/行级定位失败。不写 unresolved。</summary>
    public void ReportLocateFailure(string reason)
    {
        LastLocateFailure = reason;
        LocateFailureChanged?.Invoke(reason);
    }

    /// <summary>定位成功，清掉上次的失败原因。</summary>
    public void ClearLocateFailure()
    {
        if (LastLocateFailure is null) return;
        LastLocateFailure = null;
        LocateFailureChanged?.Invoke(null);
    }

    /// <summary>
    /// 在抑制广播的范围内执行 <paramref name="action"/>。
    /// <para>
    /// 反向定位（<see cref="EvidenceLocator"/>）写对方 VM 的选中时用它：写入会触发
    /// 对方的发布者回调 <see cref="Publish"/>，不抑制就是 A→B→A 无限循环。
    /// 用计数器而非 bool——嵌套调用不会提前解除抑制。
    /// </para>
    /// </summary>
    public void SuppressBroadcast(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        _broadcastSuppressed++;
        try { action(); }
        finally { _broadcastSuppressed--; }
    }

    /// <summary>把某个 sourceId 标记为 unresolved（源卸载/文件删除）。</summary>
    public void MarkUnresolved(string sourceId)
    {
        if (string.IsNullOrEmpty(sourceId)) return;
        if (_unresolved.Add(sourceId)) UnresolvedChanged?.Invoke(sourceId);
    }

    /// <summary>源重新可用时清除 unresolved 标记。</summary>
    public void MarkResolved(string sourceId)
    {
        if (_unresolved.Remove(sourceId)) UnresolvedChanged?.Invoke(sourceId);
    }

    /// <summary>证据引用的源当前是否不可用。</summary>
    public bool IsUnresolved(EvidenceRef evidence) => IsUnresolved(evidence.SourceId);

    /// <summary>
    /// 按源 ID 查询失效状态。供没有 Anchor 的证据（如无响应帧的 UDS 事务）
    /// 在判帧坐标之前先做源级检查——2b 裁决「源级 &gt; 帧级/行级」。
    /// </summary>
    public bool IsUnresolved(string sourceId) => _unresolved.Contains(sourceId);

    /// <summary>
    /// AI 链接回跳成功后同步「当前证据」，但**不触发** <see cref="SelectedEvidenceChanged"/>。
    /// <para>
    /// 触发广播会再次进入 <see cref="EvidenceLocator"/>，与本次定位形成回环；
    /// 而链接的语义是视图导航，不是一次新的选中发布。2b 的联动保持不触发。
    /// </para>
    /// <para>
    /// 不受 <see cref="SuppressBroadcast"/> 影响：它本来就不广播，
    /// 「抑制期间不写状态」的规则针对的是 <see cref="Publish"/> 的整条丢弃语义。
    /// </para>
    /// </summary>
    public void SetCurrentEvidenceWithoutBroadcast(EvidenceRef evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        SelectedEvidence = evidence;
        // AI 回跳是导航，不是发布：这条选中没有所有者，任一发布者的
        // 「清空选中」都能收走它（否则它会一直残留到会话结束）。
        _selectedOwner = null;
    }

    private void Publish(EvidenceRef evidence)
    {
        // 抑制期间整条广播「当作没发生」——连状态都不写。
        // 若只吞事件仍写 SelectedEvidence，定位器写对方 VM 触发的那次
        // 回环广播会把 context 的证据方向覆盖成对方侧，与「这次写入不算数」
        // 的语义相反（子 spec §9.1#9）。
        if (_broadcastSuppressed > 0) return;

        // 注意这里**不检查** IsUnresolved：源失效后用户仍可选中它的帧，
        // 那条选中就是「当前证据」，只是定位器不会拿它去定位。
        // 源失效 ≠ 证据不可产生，只等于「不要再跟着它跳」（§6.4 裁决）。
        SelectedEvidence = evidence;
        _selectedOwner = evidence;
        SelectedEvidenceChanged?.Invoke(evidence);
    }
}
