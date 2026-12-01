namespace PeakCan.Host.App.Services.Measurement;

/// <summary>一次全局 Start 的汇总。</summary>
public sealed record StartReport(IReadOnlyList<StartOutcome> Outcomes)
{
    public static StartReport Empty { get; } = new([]);

    public bool IsEmpty => Outcomes.Count == 0;

    /// <summary>给用户看的汇总文字：成功数 + 未启动项及原因。</summary>
    public string Summary
    {
        get
        {
            if (IsEmpty) return "没有可启动的任务";
            var ok = Outcomes.Count(o => o.Succeeded);
            var failed = Outcomes.Where(o => !o.Succeeded).ToArray();
            var parts = new List<string>();
            if (ok > 0) parts.Add($"已启动 {ok} 项");
            if (failed.Length > 0)
            {
                parts.Add($"未启动 {failed.Length} 项（" +
                          string.Join("；", failed.Select(o => $"{o.DisplayName}：{o.Detail}")) + "）");
            }
            return string.Join("，", parts);
        }
    }
}
