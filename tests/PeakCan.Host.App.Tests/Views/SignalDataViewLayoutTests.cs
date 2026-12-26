using System.IO;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// Signal Data 视图的布局契约（§4.2.1）。
/// 两个空态描述的是「有没有数据行」，必须随表格留在 Data 侧——
/// 留在 Graphics 侧会让 Data 在无数据时显示一片空白。
/// </summary>
public sealed class SignalDataViewLayoutTests
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    private static XDocument LoadXaml()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent!;
        return XDocument.Load(Path.Combine(
            dir!.FullName, "src", "PeakCan.Host.App", "Views", "SignalDataView.xaml"));
    }

    [Fact]
    public void Data_View_Hosts_The_Signal_Grid()
    {
        var grid = LoadXaml().Descendants(P + "DataGrid")
            .SingleOrDefault(d => (string?)d.Attribute("ItemsSource") == "{Binding FilteredSignals}");

        grid.Should().NotBeNull("Data 视图必须承载信号表格（§4.2.1）");
    }

    [Fact]
    public void Data_View_Has_Search_Bar()
    {
        var searchBox = LoadXaml().Descendants(P + "TextBox")
            .SingleOrDefault(t => ((string?)t.Attribute("Text"))?.Contains("SearchText") == true);

        searchBox.Should().NotBeNull("搜索框归 Data 侧（§4.2）");
    }

    [Fact]
    public void Data_View_Keeps_Both_Empty_States()
    {
        // 两个空态描述的是数据行的有无，不是曲线的有无。
        // 它们必须与 DataGrid 同格叠放，且排在表格之后（否则被表格盖住）。
        var grid = LoadXaml().Descendants(P + "DataGrid")
            .Single(d => (string?)d.Attribute("ItemsSource") == "{Binding FilteredSignals}");
        var host = grid.Parent!;

        host.Name.LocalName.Should().Be("Grid", "空态面板必须与表格同格叠放");
        var panels = host.Elements().Where(e => e.Name.LocalName == "EmptyStatePanel").ToList();
        panels.Should().HaveCount(2, "无数据 / 无搜索结果 是两种不同空态");
        host.Elements().Last().Name.LocalName.Should().Be("EmptyStatePanel",
            "面板必须排在表格之后，否则被表格盖住");
    }

    /// <summary>
    /// 原 <c>SignalViewLayoutTests.No_Data_Panel_Has_No_Action_And_Explains_Prerequisite</c>
    /// 的迁移（spec §4.2.2 要求迁移而非重写）：无数据空态不提供按钮，
    /// 且说明前置条件；触发条件必须绑 VM 判据（写错属性名会让面板永不出现）。
    /// </summary>
    [Fact]
    public void No_Data_Panel_Has_No_Action_And_Explains_Prerequisite()
    {
        var panels = LoadXaml().Descendants()
            .Where(e => e.Name.LocalName == "EmptyStatePanel")
            .ToList();

        var noData = panels.Single(p =>
            ((string?)p.Attribute("Title"))?.Contains("还没有解码出信号") == true);

        ((string?)noData.Attribute("ActionCommand")).Should().Contain("OpenConnectionSettingsCommand",
            "空态直接给设备设置入口，而不是让用户找不到下一步");
        ((string?)noData.Attribute("Description")).Should().Contain("DBC");
        ((string?)noData.Attribute("Description")).Should().Contain("通道");

        var style = noData.Elements()
            .SingleOrDefault(e => e.Name.LocalName == "EmptyStatePanel.Style")?
            .Element(P + "Style");
        style.Should().NotBeNull();
        style!.Descendants(P + "DataTrigger").Should().Contain(t =>
            (string?)t.Attribute("Binding") == "{Binding IsSignalEmpty}" &&
            (string?)t.Attribute("Value") == "True");
    }

    /// <summary>
    /// 原 <c>SignalViewLayoutTests.No_Match_Panel_Offers_Clear_Search_And_Yields_To_No_Data</c>
    /// 的迁移：有信号但被搜索全过滤时给「清除搜索」一键出路。
    /// </summary>
    [Fact]
    public void No_Match_Panel_Offers_Clear_Search_And_Yields_To_No_Data()
    {
        var panels = LoadXaml().Descendants()
            .Where(e => e.Name.LocalName == "EmptyStatePanel")
            .ToList();

        var noMatch = panels.Single(p =>
            ((string?)p.Attribute("Title"))?.Contains("没有匹配") == true);

        ((string?)noMatch.Attribute("ActionText")).Should().Be("清除搜索");
        ((string?)noMatch.Attribute("ActionCommand"))!.Should().Contain("ClearSearchCommand");

        var style = noMatch.Elements()
            .SingleOrDefault(e => e.Name.LocalName == "EmptyStatePanel.Style")?
            .Element(P + "Style");
        style.Should().NotBeNull();
        style!.Descendants(P + "DataTrigger").Should().Contain(t =>
            (string?)t.Attribute("Binding") == "{Binding IsSignalFilteredEmpty}" &&
            (string?)t.Attribute("Value") == "True");
    }

    [Fact]
    public void Data_View_Does_Not_Host_The_Chart()
    {
        // 曲线与统计归 Graphics 侧；Data 侧出现 PlotView 说明拆分不彻底。
        LoadXaml().Descendants().Should().NotContain(
            e => e.Name.LocalName == "PlotView",
            "OxyPlot 归 Graphics 视图（§4.2.1）");
    }

    [Fact]
    public void Data_View_Does_Not_Host_The_Chart_Toolbar()
    {
        // 「全部绘图/取消绘图/导出 CSV」是曲线操作，归 Graphics。
        LoadXaml().Descendants(P + "Button")
            .Should().NotContain(b => (string?)b.Attribute("Content") == "全部绘图",
                "绘图工具条归 Graphics 视图（§4.2.1）");
    }

    /// <summary>
    /// Plot 勾选的主路径必须挂在 Data 侧（§4.2）。
    /// <para>
    /// 只钉 <c>Click="OnPlotCheckboxClick"</c>。<c>CellEditEnding</c> 是从旧 <c>SignalView</c>
    /// 原样迁入的既有兜底，但它的守卫是 <c>e.Column is DataGridCheckBoxColumn</c>，
    /// 而当前唯一的勾选列是 <c>DataGridTemplateColumn</c>——该分支不可达。
    /// 不为不可达路径写契约（那会把死代码固化），删不删留给后续批次。
    /// </para>
    /// </summary>
    [Fact]
    public void Data_View_Wires_The_Plot_Checkbox_Click_Handler()
    {
        LoadXaml().Descendants(P + "CheckBox")
            .Should().Contain(c => (string?)c.Attribute("Click") == "OnPlotCheckboxClick",
                "Click 是勾选的主路径（v1.2.7：只读 DataGrid 下 CellEditEnding 不可靠）");
    }

    [Fact]
    public void Data_View_Has_Channel_Column()
    {
        var grid = LoadXaml().Descendants(P + "DataGrid")
            .Single(d => (string?)d.Attribute("ItemsSource") == "{Binding FilteredSignals}");

        grid.Descendants(P + "DataGridTextColumn")
            .Should().Contain(c => (string?)c.Attribute("Header") == "通道"
                && (string?)c.Attribute("Binding") == "{Binding ChannelLabel}",
                "信号表格必须始终显示通道列");
    }
}
