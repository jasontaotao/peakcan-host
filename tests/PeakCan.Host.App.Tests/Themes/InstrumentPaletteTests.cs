using System.Windows;
using System.Windows.Media;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.Themes;

/// <summary>
/// 三套仪表调色板必须各自定义全部 10 个 key，且四条趋势线四色可区分。
/// <para>
/// 为什么断言 key 的存在与颜色互异而不做像素比对：spec §6.2 要求「换配色不影响布局」，
/// 少一个 key 时该元素会退回到 XAML 里的兜底色（往往与另一条线撞色），
/// 用户看到的是「两条线一个颜色」而不是报错——这种缺陷只能靠 key 清单守住。
/// </para>
/// </summary>
public class InstrumentPaletteTests
{
    private static readonly string[] RequiredKeys =
    {
        "InstrumentGaugeNeedle", "InstrumentGaugeArc", "InstrumentBarFill",
        "InstrumentBarTrack", "InstrumentTrend1", "InstrumentTrend2",
        "InstrumentTrend3", "InstrumentTrend4", "InstrumentStale", "InstrumentLock",
    };

    private static readonly string[] PaletteNames =
    {
        "InstrumentClassic", "InstrumentHighContrast", "InstrumentSoft",
    };

    [Theory]
    [InlineData("InstrumentClassic")]
    [InlineData("InstrumentHighContrast")]
    [InlineData("InstrumentSoft")]
    public void Every_Palette_Defines_All_Required_Keys(string paletteName)
    {
        var root = LoadPalettes();
        var palette = (ResourceDictionary)root[paletteName];

        foreach (var key in RequiredKeys)
            palette.Contains(key).Should().BeTrue($"{paletteName} 缺 {key}，切换后该元素会取不到色");
    }

    [Fact]
    public void Trend_Colors_Are_Distinct_Within_Each_Palette()
    {
        var root = LoadPalettes();
        var trendKeys = new[]
        {
            "InstrumentTrend1", "InstrumentTrend2", "InstrumentTrend3", "InstrumentTrend4",
        };

        foreach (var name in PaletteNames)
        {
            var palette = (ResourceDictionary)root[name];
            var colors = trendKeys.Select(k => ((SolidColorBrush)palette[k]).Color).ToArray();
            colors.Distinct().Should().HaveCount(4, $"{name} 的四条趋势线必须四色可区分");
        }
    }

    [Fact]
    public void Palettes_Are_Mutually_Distinct()
    {
        // 三套方案必须真的不同：抄一份改个名字时，用户切换后看不出任何变化。
        var root = LoadPalettes();
        var needleColors = PaletteNames
            .Select(n => ((SolidColorBrush)((ResourceDictionary)root[n])["InstrumentGaugeNeedle"]).Color)
            .ToArray();

        needleColors.Distinct().Should().HaveCount(3, "三套方案的指针色必须各不相同");
    }

    private static ResourceDictionary LoadPalettes()
    {
        // 走 Application.LoadComponent 而不是 new Uri("pack://...")：
        // Uri 构造器会把 "application:,,," 当成带端口的 authority 抛 UriFormatException，
        // 而 WPF 自己的 pack URI 解析器认得这个写法。用 UriKind.Absolute 也不行（实测）。
        var uri = new Uri(
            "/PeakCan.Host;component/Themes/InstrumentPalettes.xaml", UriKind.Relative);
        return (ResourceDictionary)Application.LoadComponent(uri);
    }
}
