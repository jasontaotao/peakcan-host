using CommunityToolkit.Mvvm.Input;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class SignalViewModel
{
    // Flow D: Filter/search (v1.2.3 throttle + earlier).
    // Methods moved verbatim from SignalViewModel.cs.
    //
    // Cross-flow callers (stay as plain calls via partial-class visibility):
    //   - OnSearchTextChanged -> ApplyFilter (intra-flow)
    //   - ApplyFilter reads SearchText (state, main file), Latest (state, main file),
    //     FilteredSignals (state, main file), _lastFilterPattern + FilterRebuildCount
    //     (state, main file)
    //   - ApplyFilter is called from Reset (Flow B) and ApplyEntries (Flow B)

    /// <summary>
    /// Called when <see cref="SearchText"/> changes. Filters the
    /// <see cref="FilteredSignals"/> collection.
    /// </summary>
    partial void OnSearchTextChanged(string value) => ApplyFilter();

    /// <summary>
    /// P0 空态里的 [清除搜索]：用户搜出"没有匹配的信号"后一键回到全量。
    /// 只清 <see cref="SearchText"/>，重建统一由 <see cref="OnSearchTextChanged"/>
    /// 触发——不另开一条直接改 <see cref="FilteredSignals"/> 的路径。
    /// </summary>
    [RelayCommand]
    private void ClearSearch() => SearchText = "";

    private void ApplyFilter()
    {
        var pattern = SearchText.AsSpan().Trim();
        var trimmed = pattern.IsEmpty ? "" : pattern.ToString();

        // 2b：判据从「计数相等 + 时间窗」改为「可见键序列未变」。
        //
        // 旧判据的第三条是 FilteredSignals.Count == Latest.Count，只要搜索
        // 过滤掉任何一行就永远为假，整个 AND 短路——节流彻底失效，实时采集
        // 下每 33 ms 走一次 Clear + 全量重加，DataGrid 的 SelectedItem 因此
        // 每 33 ms 被清空一次。时间窗（100 ms）形同虚设，因为它从来不是
        // 唯一的否决条件。
        //
        // 新判据只看「哪些行可见、顺序如何」是否变了：
        //   - 键序未变 → 什么都不做。值更新由 Upsert 原地改行对象 + 属性通知
        //     完成，表格不需要任何集合级事件，选中与滚动位置原样保留。
        //   - 有新增可见行 → 只 Add，不发 Reset。
        //   - 有删除或顺序变化 → 才走全量重建。
        var visible = new List<SignalEntry>(Latest.Count);
        foreach (var e in Latest)
        {
            if (pattern.Length == 0
                || e.Message.AsSpan().Contains(pattern, StringComparison.OrdinalIgnoreCase)
                || e.Signal.AsSpan().Contains(pattern, StringComparison.OrdinalIgnoreCase)
                || e.ChannelLabel.AsSpan().Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                visible.Add(e);
            }
        }

        // 判据只看「哪些行可见、顺序如何」，**不看搜索词本身**。
        //
        // 早先这里多加了 `patternUnchanged &&`，结果用户把 "Sp" 敲成 "Spe" 时
        // 可见行没变、却照样全量重建，行选中每敲一个字符掉一次——正是本批要
        // 消灭的行为。计划 Task 1 的 Produces 也只要求「可见键序未变时不发
        // 任何集合事件」，没有「搜索词也不能变」这个前提。
        var patternUnchanged = trimmed == _lastFilterPattern;
        var keysUnchanged = SameKeysInOrder(visible, FilteredSignals);

        _lastFilterPattern = trimmed;

        if (keysUnchanged)
        {
            // 可见行没变：不发任何集合事件。但空态判据仍可能变——搜索词先于帧
            // 到达时 Latest 从 0 涨到 N、可见集合仍为空，"还没有解码出信号"要
            // 换成"没有匹配的信号"。计数变化不经过属性通知，必须在这里补。
            NotifyEmptyStateChanged();
            return;
        }

        // 只有「在末尾追加」是安全的增量：既有的行对象一个都不动，选中不会丢。
        // 搜索词没变的前提下，Latest 只会在末尾追加新信号，所以可见序列也只在
        // 末尾增长——前缀逐个同键即说明是纯追加。
        if (patternUnchanged
            && visible.Count > FilteredSignals.Count
            && SameKeysInOrder(visible.GetRange(0, FilteredSignals.Count), FilteredSignals))
        {
            for (var i = FilteredSignals.Count; i < visible.Count; i++)
                FilteredSignals.Add(visible[i]);

            NotifyEmptyStateChanged();
            return;
        }

        FilterRebuildCount++;

        // 键序变了（搜索词变化 / 行被删 / 顺序变化）：全量重建。这是唯一发 Reset 的路径。
        FilteredSignals.Clear();
        foreach (var e in visible) FilteredSignals.Add(e);

        // P0 空态判据：每次真正的重建后补发（计数变化不经过属性通知）。
        NotifyEmptyStateChanged();
    }

    /// <summary>
    /// 两个序列的 (Message, Signal) 键是否逐个相同。用于判断表格结构是否变化。
    /// <para>
    /// 只比键不比引用：行对象现在跨 drain 稳定（见 <see cref="SignalEntry"/>），
    /// 但搜索词变化时 <see cref="Latest"/> 与 <see cref="FilteredSignals"/> 仍可能
    /// 持有不同实例的等价行，比引用会把它们判成「变了」。
    /// </para>
    /// </summary>
    private static bool SameKeysInOrder(
        IReadOnlyList<SignalEntry> a, IReadOnlyList<SignalEntry> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].Key != b[i].Key) return false;
        }
        return true;
    }

    /// <summary>一条信号都还没解码出来（未加载 DBC / 未连接 / 帧不匹配）。</summary>
    public bool IsSignalEmpty => Latest.Count == 0;

    /// <summary>有信号，但搜索把它们全过滤掉了。</summary>
    public bool IsSignalFilteredEmpty => Latest.Count > 0 && FilteredSignals.Count == 0;

    /// <summary>
    /// 空态判据变了就补发通知。<see cref="Latest"/> / <see cref="FilteredSignals"/>
    /// 的计数变化本身不经过属性通知，而 XAML 的 DataTrigger 只认通知。
    /// </summary>
    private void NotifyEmptyStateChanged()
    {
        OnPropertyChanged(nameof(IsSignalEmpty));
        OnPropertyChanged(nameof(IsSignalFilteredEmpty));
    }
}