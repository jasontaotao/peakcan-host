namespace PeakCan.Host.App.Services.Measurement;

/// <summary>一次全局 Stop 的汇总（总 spec §6.3 的三态聚合）。</summary>
public sealed record StopReport(IReadOnlyList<StopOutcome> Outcomes)
{
    public static StopReport Empty { get; } = new([]);

    /// <summary>
    /// 用户在确认框里取消了停止（M1）。
    /// <para>
    /// <b>不得</b>用 <see cref="Empty"/> 表达这件事：Empty 的文案是「没有需要停止的任务」，
    /// 而取消时实际有任务在跑。用户看到「没有」会以为按钮坏了。
    /// </para>
    /// </summary>
    public static StopReport Cancelled { get; } = new([]) { WasCancelled = true };

    /// <summary>本次 Stop 是否被用户在确认框里取消。</summary>
    public bool WasCancelled { get; private init; }

    public bool IsEmpty => Outcomes.Count == 0;

    /// <summary>
    /// 给用户看的汇总文字。规则（§11.6）：
    /// 全部 Stopped → 「已停止 N 项」；有 PartiallyStopped → 明说 M 项部分停止 + 残余；
    /// 有 Failed → 单列失败项与原因。<b>不得</b>把后两类混进「已停止」。
    /// </summary>
    public string Summary
    {
        get
        {
            if (WasCancelled) return "已取消停止，任务仍在运行";

            if (IsEmpty) return "没有需要停止的任务";

            var stopped = Outcomes.Count(o => o.Status == StopStatus.Stopped);
            var partial = Outcomes.Where(o => o.Status == StopStatus.PartiallyStopped).ToArray();
            var failed = Outcomes.Where(o => o.Status == StopStatus.Failed).ToArray();

            var parts = new List<string>();
            if (stopped > 0) parts.Add($"已停止 {stopped} 项");
            // M2：「其中」必须有先行词。只有前面出现过「已停止 N 项」时才能用「其中」；
            // 否则（最常见的情况：CAN 采集是部分停止、没有完全停止的项）
            // 用户读到「其中 1 项部分停止」会问「其中什么」。
            if (partial.Length > 0)
            {
                var prefix = stopped > 0 ? "其中 " : "共 ";
                parts.Add($"{prefix}{partial.Length} 项部分停止（" +
                          string.Join("；", partial.Select(o => $"{o.DisplayName}：{o.Detail}")) + "）");
            }
            if (failed.Length > 0)
            {
                parts.Add($"失败 {failed.Length} 项（" +
                          string.Join("；", failed.Select(o => $"{o.DisplayName}：{o.Detail}")) + "）");
            }
            return string.Join("，", parts);
        }
    }
}
