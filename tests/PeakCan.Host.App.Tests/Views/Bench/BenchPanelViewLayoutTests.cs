using System.Windows;
using FluentAssertions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.ViewModels.Bench;
using PeakCan.Host.App.Views.Bench;
using Xunit;
// ImplicitUsings 带进 System.ValueType，与 DBC 的 ValueType 同名冲突（仓库既有约定用别名）。
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.Views.Bench;

/// <summary>
/// 图形模板选择器的纯逻辑测试。不需要 STA —— <see cref="DataTemplateSelector.SelectTemplate"/>
/// 只是把卡片形态映射到模板对象，不碰渲染管线。
/// </summary>
public class BenchGraphicalTemplateSelectorTests
{
    private static Signal Sig(double min = 0, double max = 100)
        => new("SOC", 0, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
               1, 0, min, max, "%", Array.Empty<string>());

    private static BenchCardViewModel Card(
        BenchCardRole role = BenchCardRole.Mon, BenchControlKind? kind = null)
        => new(role, "M", "SOC", Sig(), null, feedback: 42.0, userControlKind: kind);

    private static BenchGraphicalTemplateSelector Selector()
    {
        var gauge = new DataTemplate();
        var bar = new DataTemplate();
        var trend = new DataTemplate();
        return new BenchGraphicalTemplateSelector { Gauge = gauge, Bar = bar, Trend = trend };
    }

    // WPF 把 SelectTemplate 的参数标成非 null，但本选择器的实现不读 container，
    // null 用例也必须能走进去；集中在这里抑制（API 契约外，仅测试驱动）。
    private static DataTemplate? Select(BenchGraphicalTemplateSelector selector, object? item)
        => selector.SelectTemplate(item!, null!);

    [Fact]
    public void Gauge_Kind_Selects_Gauge_Template()
    {
        var selector = Selector();
        Select(selector, Card(kind: BenchControlKind.Gauge))
            .Should().BeSameAs(selector.Gauge);
    }

    [Fact]
    public void Bar_Kind_Selects_Bar_Template()
    {
        var selector = Selector();
        Select(selector, Card(kind: BenchControlKind.Bar))
            .Should().BeSameAs(selector.Bar);
    }

    [Fact]
    public void Trend_Kind_Selects_Trend_Template()
    {
        var selector = Selector();
        Select(selector, Card(kind: BenchControlKind.Trend))
            .Should().BeSameAs(selector.Trend);
    }

    [Fact]
    public void No_User_Choice_Returns_Null()
    {
        // 未选形态时 EffectiveControlKind 为 null —— 图形区块此时应被 XAML 触发器收起，
        // 选择器返回 null 是配套的兜底。
        var selector = Selector();
        Select(selector, Card(kind: null)).Should().BeNull();
    }

    [Fact]
    public void Non_Card_Item_Returns_Null()
    {
        var selector = Selector();
        Select(selector, "not a card").Should().BeNull();
        Select(selector, null).Should().BeNull();
    }

    [Fact]
    public void Control_Card_With_Graphical_Choice_Falls_Back_To_Null()
    {
        // 控制卡选了图形形态：ResolveForCard 会落回可写形态（Numeric），
        // 所以 EffectiveControlKind 不是图形值，选择器返回 null。
        var selector = Selector();
        Select(selector, Card(BenchCardRole.Ctrl, BenchControlKind.Gauge)).Should().BeNull();
    }
}
