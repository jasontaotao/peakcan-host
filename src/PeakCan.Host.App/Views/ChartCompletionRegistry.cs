using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Views;

/// <summary>
/// Task 6 复审 L2：TraceViewer 图表的“填充完成”回调登记表。
/// <para>
/// 存 (source, handler) 对而不是只存 handler：退订时必须针对**登记时的 source**，
/// 不能用当前 series 的新 source 去退订旧 source 的 handler。按 key 覆盖登记时
/// 会先退订旧对，RemoveSeries 走 <see cref="Detach"/> 清掉对应 key。
/// </para>
/// </summary>
internal sealed class ChartCompletionRegistry
{
    private readonly Dictionary<string, (ProgressiveScatterSource Source, Action<ProgressiveScatterSource> Handler)>
        _entries = new(StringComparer.Ordinal);

    public int Count => _entries.Count;

    public bool Contains(string signalKey) => _entries.ContainsKey(signalKey);

    /// <summary>登记一个 key；同 key 已存在时先退订旧 source 的旧 handler。</summary>
    public void Attach(string signalKey, ProgressiveScatterSource source, Action<ProgressiveScatterSource> handler)
    {
        ArgumentException.ThrowIfNullOrEmpty(signalKey);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(handler);

        Detach(signalKey);
        source.OnCompleted += handler;
        _entries[signalKey] = (source, handler);
    }

    /// <summary>按 key 退订登记时的 source；未知 key 无副作用。</summary>
    public void Detach(string signalKey)
    {
        if (_entries.Remove(signalKey, out var entry))
            entry.Source.OnCompleted -= entry.Handler;
    }

    /// <summary>测试接缝：取出某 key 已登记的 handler，不触发完成事件。</summary>
    internal bool TryGetHandler(string signalKey, out Action<ProgressiveScatterSource> handler)
    {
        if (_entries.TryGetValue(signalKey, out var entry))
        {
            handler = entry.Handler;
            return true;
        }

        handler = null!;
        return false;
    }

    /// <summary>退订全部登记项（VM Dispose / 视图释放时调用）。</summary>
    public void Clear()
    {
        foreach (var (source, handler) in _entries.Values)
            source.OnCompleted -= handler;
        _entries.Clear();
    }
}
