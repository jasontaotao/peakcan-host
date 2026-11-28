using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace PeakCan.Host.App.Controls.Bench;

/// <summary>
/// 静态层文本的布局缓存（spec §9.3/§9.4）。
/// <para>
/// 量程端点文字在量程、字号、DPI、画刷、字体、文化都不变时逐帧完全相同，
/// 但 <see cref="FormattedText"/> 的构造包含文本测量，是渲染里最贵的部分之一。
/// 缓存命中时直接返回同一实例，避免 30 Hz × 每卡 2 条文字的无谓重建。
/// </para>
/// <para>
/// 键必须覆盖所有影响布局与外观的输入：漏掉任一项都会让文字用旧字号/旧色渲染。
/// 条目数有上限，超出按插入顺序淘汰最旧（§9.4 要求设条目上限）。
/// </para>
/// <para>
/// 非线程安全：只在 UI 线程的 <c>OnRender</c> 内使用。
/// </para>
/// </summary>
internal sealed class BenchTextCache
{
    /// <summary>
    /// 条目上限。缓存实例是<b>每个控件一个</b>，单个实例通常只有 2 条量程文字
    /// （最小值 + 最大值）；32 是给量程抖动/DPI 变化/主题切换留的余量。
    /// </summary>
    internal const int MaxEntries = 32;

    private readonly record struct Key(
        string Text,
        double FontSize,
        double PixelsPerDip,
        double MaxWidth,
        Brush Brush,
        Typeface Typeface,
        CultureInfo Culture);

    // 用 Dictionary + 队列做插入序淘汰：命中率远高于 LRU 的收益，且实现足够小。
    private readonly Dictionary<Key, FormattedText> _entries = new();
    private readonly Queue<Key> _order = new();

    /// <summary>当前缓存条目数（测试钩子）。</summary>
    internal int Count => _entries.Count;

    /// <summary>累计做过多少次文本布局（测试钩子）。</summary>
    internal int LayoutCount { get; private set; }

    public FormattedText Get(string text, double fontSize, double pixelsPerDip, double maxWidth,
        Brush brush, Typeface typeface, CultureInfo culture)
    {
        var key = new Key(text, fontSize, pixelsPerDip, maxWidth, brush, typeface, culture);
        if (_entries.TryGetValue(key, out var cached)) return cached;

        var formatted = new FormattedText(text, culture, FlowDirection.LeftToRight,
            typeface, fontSize, brush, pixelsPerDip)
        {
            MaxTextWidth = maxWidth,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };

        LayoutCount++;
        if (_entries.Count >= MaxEntries && _order.Count > 0)
        {
            var oldest = _order.Dequeue();
            _entries.Remove(oldest);
        }
        _entries[key] = formatted;
        _order.Enqueue(key);
        return formatted;
    }
}
