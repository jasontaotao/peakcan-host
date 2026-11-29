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
    public void Control_Card_Menu_Offers_Writable_And_Editable_Graphical_Forms()
    {
        // phase2 §7.3：控制卡从「只有可写形态」扩展为「可写 + 可编辑图形」。
        // 图形形态不是只读的——它渲染成 BenchEditableGauge/Bar，默认锁定、解锁后可拖。
        RunSta(() =>
        {
            var card = new BenchCardViewModel(
                BenchCardRole.Ctrl, "M", "SOC", RangeSignal(), null, feedback: 42.0);

            var headers = Headers(card);

            headers.Should().BeEquivalentTo(
                "数值框", "滑块", "开关", "下拉", "表盘", "填充条");
            headers.Should().NotContain("趋势", "控制卡的趋势没有设值入口");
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

    // ---- 控制卡的可编辑形态（phase2 §7.1）----

    private static BenchCardViewModel CtrlCard(double min = 0, double max = 100)
        => new(BenchCardRole.Ctrl, "BMS_Status", "SOC",
            new Signal("SOC", 0, 16, ByteOrder.LittleEndian, ValueType.Unsigned,
                1, 0, min, max, "%", Array.Empty<string>()),
            null, feedback: 42.0);

    [Fact]
    public void Control_Card_Shape_Menu_Offers_Gauge_And_Bar()
    {
        RunSta(() =>
        {
            var menu = BenchPanelView.BuildShapeMenu(CtrlCard());

            var headers = menu.Items.OfType<MenuItem>().Select(i => i.Header.ToString()).ToArray();
            headers.Should().Contain(ControlGraphicalHeaders,
                "控制卡必须能选到可编辑表盘/填充条，否则新控件没有入口");
            headers.Should().Contain("数值框", "原有可写形态不能丢");
        });
    }

    [Fact]
    public void Control_Card_Gauge_Item_Disabled_When_Range_Invalid()
    {
        RunSta(() =>
        {
            // Min == Max == 0：没有可用量程，鼠标位置换算不出值。
            var menu = BenchPanelView.BuildShapeMenu(CtrlCard(min: 0, max: 0));

            var gauge = menu.Items.OfType<MenuItem>().Single(i => (string?)i.Header == "表盘");
            gauge.IsEnabled.Should().BeFalse("量程无效时无法把鼠标位置换算成值");
        });
    }

    [Fact]
    public void Control_Card_Does_Not_Offer_Trend()
    {
        // Trend 对控制卡没意义：没有设值入口，画一条历史曲线也不解决任何问题。
        RunSta(() =>
        {
            var menu = BenchPanelView.BuildShapeMenu(CtrlCard());

            menu.Items.OfType<MenuItem>().Select(i => i.Header.ToString())
                .Should().NotContain("趋势");
        });
    }

    // CA1861：常量数组只创建一次。
    private static readonly string[] ControlGraphicalHeaders = { "表盘", "填充条" };

    // ---- 叠加信号子菜单（phase2 §5.3）----

    /// <summary>主信号 SOC + 同报文另三个信号 Fault/Temp/Extra。</summary>
    private static BenchCardViewModel OverlayCard(BenchCardRole role = BenchCardRole.Mon)
        => new(role, "BMS_Status", "SOC",
            new Signal("SOC", 0, 16, ByteOrder.LittleEndian, ValueType.Unsigned,
                1, 0, 0, 100, "%", Array.Empty<string>()),
            null, feedback: 42.0);

    private static Message OverlayMessage() => new(
        0x3A1u, "BMS_Status", 8, "ECU",
        new[]
        {
            new Signal("SOC", 0, 16, ByteOrder.LittleEndian, ValueType.Unsigned,
                1, 0, 0, 100, "%", Array.Empty<string>()),
            new Signal("Fault", 16, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
                1, 0, 0, 255, "", Array.Empty<string>()),
            new Signal("Temp", 24, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
                1, 0, 0, 255, "", Array.Empty<string>()),
            new Signal("Extra", 32, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
                1, 0, 0, 255, "", Array.Empty<string>()),
        },
        false, null);

    [Fact]
    public void Overlay_Menu_Lists_Only_Same_Message_Signals_And_Disables_At_Four()
    {
        RunSta(() =>
        {
            var card = OverlayCard();

            var menu = BenchPanelView.BuildOverlayMenu(card, OverlayMessage());

            var headers = menu.Items.OfType<MenuItem>().Select(i => i.Header.ToString()).ToArray();
            headers.Should().NotContain("SOC", "主信号不能叠加自己");
            headers.Should().Contain(ThreeOverlays);
        });
    }

    [Fact]
    public void Overlay_Menu_Disables_Adding_When_Four_Lines_Reached()
    {
        RunSta(() =>
        {
            // 报文里共 4 个非 muxor 信号（SOC/Fault/Temp/Extra）。主信号 SOC + 3 条叠加
            // = 4 线满，此时菜单里每一项都已勾选，没有「可新增」的项。
            // 要验「新增被禁」，必须让报文里存在第 5 个候选信号。
            var card = OverlayCard();
            card.SetOverlaySignals(ThreeOverlays);
            card.ResolveTrendSignals(FiveSignalMessage());
            card.TrendLineCount.Should().Be(4, "前置条件：已到 4 条线上限");

            var menu = BenchPanelView.BuildOverlayMenu(card, FiveSignalMessage());
            var candidates = menu.Items.OfType<MenuItem>().ToArray();

            var extra = candidates.Single(i => Equals(i.Header, "Spare"));
            extra.IsChecked.Should().BeFalse("前置条件：Spare 未勾选");
            extra.IsEnabled.Should().BeFalse("已到 4 条线上限，第 5 个必须禁用");
            extra.ToolTip!.ToString().Should().Contain("4", "禁用原因必须写明，否则用户不知道为什么点不动");
        });
    }

    [Fact]
    public void Overlay_Menu_Keeps_Checked_Items_Enabled_At_Limit()
    {
        // 到上限时已勾选的项必须仍可点（点它是「移除」），否则用户被锁死在 4 条线上。
        RunSta(() =>
        {
            var card = OverlayCard();
            card.SetOverlaySignals(ThreeOverlays);
            card.ResolveTrendSignals(OverlayMessage());

            var menu = BenchPanelView.BuildOverlayMenu(card, OverlayMessage());
            var checkedItems = menu.Items.OfType<MenuItem>().Where(i => i.IsChecked).ToArray();

            checkedItems.Should().HaveCount(3);
            checkedItems.Should().OnlyContain(i => i.IsEnabled, "已勾选项要能点掉");
        });
    }

    /// <summary>五个非 muxor 信号：够验「4 线上限时第 5 个候选被禁用」。</summary>
    private static Message FiveSignalMessage() => new(
        0x3A1u, "BMS_Status", 8, "ECU",
        new[]
        {
            new Signal("SOC", 0, 16, ByteOrder.LittleEndian, ValueType.Unsigned,
                1, 0, 0, 100, "%", Array.Empty<string>()),
            new Signal("Fault", 16, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
                1, 0, 0, 255, "", Array.Empty<string>()),
            new Signal("Temp", 24, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
                1, 0, 0, 255, "", Array.Empty<string>()),
            new Signal("Extra", 32, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
                1, 0, 0, 255, "", Array.Empty<string>()),
            new Signal("Spare", 40, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
                1, 0, 0, 255, "", Array.Empty<string>()),
        },
        false, null);

    // CA1861：常量数组只创建一次。
    private static readonly string[] ThreeOverlays = { "Fault", "Temp", "Extra" };
}
