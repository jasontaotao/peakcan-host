using System.IO;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// Signal Graphics 视图的布局契约（§4.2.1）。
/// 工具条、曲线、统计归这里；表格与数据空态不归这里。
/// </summary>
public sealed class SignalGraphicsViewLayoutTests
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    private static XDocument LoadXaml()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent!;
        return XDocument.Load(Path.Combine(
            dir!.FullName, "src", "PeakCan.Host.App", "Views", "SignalGraphicsView.xaml"));
    }

    [Fact]
    public void Graphics_View_Hosts_The_Plot()
    {
        var plot = LoadXaml().Descendants()
            .SingleOrDefault(e => e.Name.LocalName == "SignalPlotView");

        plot.Should().NotBeNull("OxyPlot 归 Graphics 视图");
        ((string?)plot!.Attribute("Model")).Should().Contain("ChartModel");
    }

    [Fact]
    public void Graphics_View_Has_The_Chart_Toolbar()
    {
        var buttons = LoadXaml().Descendants(P + "Button")
            .Select(b => (string?)b.Attribute("Content"))
            .ToList();

        buttons.Should().Contain("全部绘图");
        buttons.Should().Contain("取消绘图");
        buttons.Should().Contain("导出 CSV");
    }

    [Fact]
    public void Graphics_View_Has_The_Statistics_Panel()
    {
        var stats = LoadXaml().Descendants()
            .SingleOrDefault(e => e.Name.LocalName == "ItemsControl"
                && ((string?)e.Attribute("ItemsSource"))?.Contains("ChartStatistics") == true);

        stats.Should().NotBeNull("统计条归 Graphics 视图");
    }

    [Fact]
    public void Graphics_View_Does_Not_Host_The_Signal_Grid()
    {
        LoadXaml().Descendants(P + "DataGrid").Should().BeEmpty(
            "表格归 Data 视图，Graphics 侧出现表格说明拆分不彻底");
    }

    [Fact]
    public void Graphics_View_Does_Not_Host_Data_Empty_States()
    {
        // 数据空态描述的是「有没有数据行」，归 Data 侧。
        var panels = LoadXaml().Descendants()
            .Where(e => e.Name.LocalName == "EmptyStatePanel")
            .Select(p => (string?)p.Attribute("Title"))
            .ToList();

        panels.Should().NotContain(t => t != null && t.Contains("还没有解码出信号"),
            "数据空态归 Data 视图");
        panels.Should().NotContain(t => t != null && t.Contains("没有匹配的信号"),
            "数据空态归 Data 视图");
    }

    [Fact]
    public void Graphics_View_Has_Its_Own_Empty_State()
    {
        // Graphics 独立打开且未选任何信号绘图时，不能是一片空白。
        var panels = LoadXaml().Descendants()
            .Where(e => e.Name.LocalName == "EmptyStatePanel")
            .ToList();

        panels.Should().NotBeEmpty(
            "Graphics 独立打开时需要自己的空态（§4.2.1 新增，不是迁移）");
    }

    /// <summary>
    /// §4.2.1 要求 Graphics 空态覆盖**两种**情形：「无 ChartModel（未注入 chart VM）」
    /// 或「尚未选择信号绘图」。只做后者时，未注入 chart VM 的配置下曲线区是一片空白——
    /// 工具条与 PlotView 都隐藏，空态也被 HasChart 条件挡住，用户以为程序坏了。
    /// </summary>
    [Fact]
    public void Graphics_View_Explains_When_Chart_Vm_Is_Missing()
    {
        var panels = LoadXaml().Descendants()
            .Where(e => e.Name.LocalName == "EmptyStatePanel")
            .ToList();

        // 必须有一条空态在 HasChart == False 时显示。
        var coversMissingChartVm = panels.Any(p =>
            p.Descendants(P + "DataTrigger")
                .Any(t => (string?)t.Attribute("Binding") == "{Binding HasChart}"
                          && (string?)t.Attribute("Value") == "False"));

        coversMissingChartVm.Should().BeTrue(
            "未注入 chart VM 时必须给一句解释，而不是一片空白（§4.2.1）");
    }

    /// <summary>
    /// 统计条的 ItemsPanel/ItemTemplate 必须原样迁入（§4.2.1）。
    /// 空 ItemsControl 也能通过上面那条存在性断言——用户会看到统计条一片空白。
    /// </summary>
    [Fact]
    public void Graphics_View_Statistics_Panel_Keeps_Its_Template()
    {
        var stats = LoadXaml().Descendants()
            .Single(e => e.Name.LocalName == "ItemsControl"
                && ((string?)e.Attribute("ItemsSource"))?.Contains("ChartStatistics") == true);

        stats.Elements().Should().Contain(e => e.Name.LocalName == "ItemsControl.ItemsPanel",
            "统计条用 WrapPanel 换行排列");
        stats.Elements().Should().Contain(e => e.Name.LocalName == "ItemsControl.ItemTemplate",
            "没有 ItemTemplate 时每个统计项渲染成类型名");
    }

    /// <summary>
    /// 工具条与曲线在无 chart VM 时必须隐藏（原 SignalView 的行为）。
    /// 拆开后 HasChart 仍来自共享 VM，不得丢掉这层可见性绑定。
    /// </summary>
    [Fact]
    public void Graphics_View_Hides_Chart_When_No_Chart_Vm()
    {
        var doc = LoadXaml();

        var toolbar = doc.Descendants(P + "StackPanel")
            .FirstOrDefault(s => s.Descendants(P + "Button")
                .Any(b => (string?)b.Attribute("Content") == "全部绘图"));
        toolbar.Should().NotBeNull();
        ((string?)toolbar!.Attribute("Visibility")).Should().Contain("HasChart",
            "未注入 chart VM 时工具条必须隐藏");

        var plot = doc.Descendants().Single(e => e.Name.LocalName == "SignalPlotView");
        ((string?)plot.Attribute("Visibility")).Should().Contain("HasChart",
            "无 ChartModel 时曲线区必须隐藏");
    }
}
