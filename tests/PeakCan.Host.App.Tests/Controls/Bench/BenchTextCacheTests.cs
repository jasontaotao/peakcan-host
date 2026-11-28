using System.Globalization;
using System.Windows.Media;
using FluentAssertions;
using PeakCan.Host.App.Controls.Bench;

namespace PeakCan.Host.App.Tests.Controls.Bench;

/// <summary>
/// 静态层文本缓存（spec §9.3/§9.4）。FormattedText 的文本布局是每帧渲染里最贵的部分，
/// 量程端点文字在量程/字号/DPI/主题不变时逐帧完全相同。
/// </summary>
public class BenchTextCacheTests
{
    private static readonly Typeface Face = new("Segoe UI");
    private static readonly Brush Ink = Brushes.Black;

    private static FormattedText Get(BenchTextCache cache, string text,
        double fontSize = 9, double maxWidth = 30, Brush? brush = null)
        => cache.Get(text, fontSize, pixelsPerDip: 1.0, maxWidth, brush ?? Ink, Face,
            CultureInfo.InvariantCulture);

    [Fact]
    public void Same_Inputs_Return_The_Same_Instance()
    {
        var cache = new BenchTextCache();

        var first = Get(cache, "-1000000");
        var second = Get(cache, "-1000000");

        second.Should().BeSameAs(first, "同样的量程文字不该每帧重新做一次文本布局");
        cache.LayoutCount.Should().Be(1);
    }

    [Fact]
    public void Different_Text_Rebuilds()
    {
        var cache = new BenchTextCache();

        Get(cache, "0");
        Get(cache, "100");

        cache.LayoutCount.Should().Be(2);
    }

    [Theory]
    [InlineData("font")]
    [InlineData("width")]
    [InlineData("dpi")]
    [InlineData("brush")]
    [InlineData("typeface")]
    [InlineData("culture")]
    public void Any_Key_Component_Change_Rebuilds(string component)
    {
        // spec §9.3：只在量程/尺寸/字体/主题变化时重建。
        var cache = new BenchTextCache();
        var otherFace = new Typeface("Consolas");
        var otherCulture = CultureInfo.GetCultureInfo("en-US");

        Get(cache, "42");
        _ = component switch
        {
            "font" => Get(cache, "42", fontSize: 11),
            "width" => Get(cache, "42", maxWidth: 60),
            "dpi" => cache.Get("42", 9, pixelsPerDip: 1.5, 30, Ink, Face, CultureInfo.InvariantCulture),
            "brush" => Get(cache, "42", brush: Brushes.Red),
            "typeface" => cache.Get("42", 9, 1.0, 30, Ink, otherFace, CultureInfo.InvariantCulture),
            "culture" => cache.Get("42", 9, 1.0, 30, Ink, Face, otherCulture),
            _ => throw new ArgumentOutOfRangeException(nameof(component)),
        };

        cache.LayoutCount.Should().Be(2, $"{component} 变化必须让缓存失效，否则文字会用旧字号/旧色渲染");
    }

    [Fact]
    public void Cache_Evicts_The_Oldest_Entry_When_Full()
    {
        var cache = new BenchTextCache();

        // 塞满并超出一格：第 0 条应被淘汰。
        for (var i = 0; i <= BenchTextCache.MaxEntries; i++)
            Get(cache, i.ToString(CultureInfo.InvariantCulture));

        cache.Count.Should().Be(BenchTextCache.MaxEntries,
            "spec §9.4 要求缓存条目有上限，不能随量程文字无限增长");

        // 被淘汰的最旧条目必须重新布局（LayoutCount 增加）。
        var beforeRehit = cache.LayoutCount;
        Get(cache, "0");
        cache.LayoutCount.Should().Be(beforeRehit + 1, "第 0 条已是最旧，应被淘汰并重建");

        // 最后插入的那条必须仍然命中（LayoutCount 不变）。
        var newest = BenchTextCache.MaxEntries.ToString(CultureInfo.InvariantCulture);
        var beforeNewest = cache.LayoutCount;
        Get(cache, newest);
        cache.LayoutCount.Should().Be(beforeNewest, "最后插入的条目不该被淘汰");
    }
}
