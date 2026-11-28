using System.Windows;
using System.Windows.Controls;
using FluentAssertions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Tests.Collections;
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

/// <summary>
/// 卡片右键「形态」子菜单的内容测试。菜单项本身是 WPF 元素（有线程亲和性），
/// 必须在 STA 线程上构造，但只断言构造结果、不做渲染，因此不需要消息循环。
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public class BenchPanelViewLayoutTests
{
    private static void RunSta(Action body)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                LeakedApplicationReset.CleanupLeakedApplication();
                _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                body();
            }
            catch (Exception ex) { caught = ex; }
            finally
            {
                try { Application.Current?.Shutdown(); } catch { }
                LeakedApplicationReset.CleanupLeakedApplication();
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
        if (caught is not null) throw caught;
    }

    // Signal 是位置记录，不支持对象初始化器；Length 是 byte。
    private static Signal RangeSignal(double min = 0, double max = 100, double factor = 1)
        => new("SOC", 0, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
               factor, 0, min, max, "", Array.Empty<string>());

    private static string[] Headers(BenchCardViewModel card)
        => BenchPanelView.BuildShapeMenu(card).Items.OfType<MenuItem>()
            .Select(i => (string)i.Header).ToArray();

    [Fact]
    public void Monitor_Card_Menu_Offers_Four_Graphical_Forms_Only()
    {
        RunSta(() =>
        {
            var card = new BenchCardViewModel(
                BenchCardRole.Mon, "M", "SOC", RangeSignal(), null, feedback: 42.0);

            var headers = Headers(card);

            headers.Should().BeEquivalentTo("大数字", "表盘", "填充条", "趋势");
            headers.Should().NotContain("数值框");
            headers.Should().NotContain("滑块");
        });
    }

    [Fact]
    public void Control_Card_Menu_Offers_Writable_Forms_Only()
    {
        RunSta(() =>
        {
            var card = new BenchCardViewModel(
                BenchCardRole.Ctrl, "M", "SOC", RangeSignal(), null, feedback: 42.0);

            var headers = Headers(card);

            headers.Should().BeEquivalentTo("数值框", "滑块", "开关", "下拉");
            headers.Should().NotContain("表盘");
        });
    }

    [Fact]
    public void Gauge_Item_Is_Disabled_When_Range_Is_Invalid()
    {
        RunSta(() =>
        {
            var card = new BenchCardViewModel(
                BenchCardRole.Mon, "M", "SOC", RangeSignal(0, 0), null, feedback: 0);
            var gaugeItem = BenchPanelView.BuildShapeMenu(card).Items.OfType<MenuItem>()
                .First(i => (string)i.Header == "表盘");

            gaugeItem.IsEnabled.Should().BeFalse("量程无效不能画表盘");
            ToolTipService.GetShowOnDisabled(gaugeItem).Should().BeTrue(
                "禁用项也要能显示原因");
        });
    }

    [Fact]
    public void Slider_Item_Is_Disabled_When_Range_Is_Invalid()
    {
        RunSta(() =>
        {
            // 控制卡不能用 CanShowGraphical 判（它要求监视卡，控制卡永远 false），
            // 这里覆盖滑块走 HasUsableRange 的禁用路径。
            var card = new BenchCardViewModel(
                BenchCardRole.Ctrl, "M", "SOC", RangeSignal(0, 0), null, feedback: 0);
            var sliderItem = BenchPanelView.BuildShapeMenu(card).Items.OfType<MenuItem>()
                .First(i => (string)i.Header == "滑块");

            sliderItem.IsEnabled.Should().BeFalse("量程无效时滑块无意义");
            ToolTipService.GetShowOnDisabled(sliderItem).Should().BeTrue(
                "禁用项也要能显示原因");
        });
    }

    [Fact]
    public void Slider_Item_Is_Enabled_For_Control_Card_With_Valid_Range()
    {
        RunSta(() =>
        {
            // 控制卡 + 有效量程：滑块必须可用。
            // 这条是判据的回归锁——若有人把 HasUsableRange 换成 CanShowGraphical，
            // 控制卡的 CanShowGraphical 恒为 false，滑块会被误禁用，这条会红。
            var card = new BenchCardViewModel(
                BenchCardRole.Ctrl, "M", "SOC", RangeSignal(min: 0, max: 100), null, feedback: 42.0);

            var slider = BenchPanelView.BuildShapeMenu(card).Items.OfType<MenuItem>()
                .Single(i => (string)i.Header == "滑块");

            slider.IsEnabled.Should().BeTrue(
                "控制卡 + 有效量程时滑块必须可用；CanShowGraphical 在控制卡上恒 false，不能用它判");
        });
    }

    [Fact]
    public void Current_Form_Is_Checked()
    {
        RunSta(() =>
        {
            var card = new BenchCardViewModel(
                BenchCardRole.Mon, "M", "SOC", RangeSignal(), null, feedback: 42.0,
                userControlKind: BenchControlKind.Bar);
            var items = BenchPanelView.BuildShapeMenu(card).Items.OfType<MenuItem>().ToArray();

            items.Single(i => (string)i.Header == "填充条").IsChecked.Should().BeTrue();
            items.Single(i => (string)i.Header == "表盘").IsChecked.Should().BeFalse();
        });
    }

    [Fact]
    public void Control_Card_Checks_Derived_Form_When_No_User_Choice()
    {
        RunSta(() =>
        {
            // factor 0.5 → Resolve 推导为 Slider
            var card = new BenchCardViewModel(
                BenchCardRole.Ctrl, "M", "SOC", RangeSignal(factor: 0.5), null, feedback: 42.0);
            card.EffectiveControlKind.Should().Be(BenchControlKind.Slider, "前置条件");

            var items = BenchPanelView.BuildShapeMenu(card).Items.OfType<MenuItem>().ToArray();

            items.Single(i => (string)i.Header == "滑块").IsChecked.Should().BeTrue(
                "控制卡未选形态时，勾的应是 DBC 推导出的生效形态");
            items.Single(i => (string)i.Header == "数值框").IsChecked.Should().BeFalse();
        });
    }

    [Fact]
    public void Monitor_Card_Checks_Default_Form_When_No_User_Choice()
    {
        RunSta(() =>
        {
            // 监视卡未选形态时生效形态是 null，「大数字」（kind 也是 null）必须勾上。
            // 若把 IsChecked 改成 `EffectiveControlKind == kind && kind is not null`，
            // 这条会红——监视卡就再也看不出当前形态了。
            var card = new BenchCardViewModel(
                BenchCardRole.Mon, "M", "SOC", RangeSignal(), null, feedback: 42.0);
            card.EffectiveControlKind.Should().BeNull("前置条件");

            var items = BenchPanelView.BuildShapeMenu(card).Items.OfType<MenuItem>().ToArray();

            items.Single(i => (string)i.Header == "大数字").IsChecked.Should().BeTrue(
                "监视卡未选形态时勾的应是「大数字」");
            items.Single(i => (string)i.Header == "表盘").IsChecked.Should().BeFalse();
        });
    }

    [Fact]
    public void Default_Item_Clears_User_Choice()
    {
        RunSta(() =>
        {
            var card = new BenchCardViewModel(
                BenchCardRole.Mon, "M", "SOC", RangeSignal(), null, feedback: 42.0,
                userControlKind: BenchControlKind.Bar);
            var defaultItem = BenchPanelView.BuildShapeMenu(card).Items.OfType<MenuItem>()
                .First(i => (string)i.Header == "大数字");

            defaultItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            card.UserControlKind.Should().BeNull("「大数字」代表清除用户选择、回到 DBC 推导");
        });
    }

    [Fact]
    public void Clicking_Gauge_Item_Sets_User_Choice()
    {
        RunSta(() =>
        {
            var card = new BenchCardViewModel(
                BenchCardRole.Mon, "M", "SOC", RangeSignal(), null, feedback: 42.0);
            var gaugeItem = BenchPanelView.BuildShapeMenu(card).Items.OfType<MenuItem>()
                .Single(i => (string)i.Header == "表盘");

            gaugeItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            card.UserControlKind.Should().Be(BenchControlKind.Gauge,
                "点击必须写入形态，不能全写成 null");
        });
    }

    [Fact]
    public void Monitor_Menu_Has_Separator_After_Default_Item()
    {
        RunSta(() =>
        {
            var card = new BenchCardViewModel(
                BenchCardRole.Mon, "M", "SOC", RangeSignal(), null, feedback: 42.0);
            var items = BenchPanelView.BuildShapeMenu(card).Items.OfType<object>().ToArray();

            items.Should().HaveCount(5, "大数字 + 分隔符 + 表盘 + 填充条 + 趋势");
            items[1].Should().BeOfType<Separator>();
        });
    }
}
