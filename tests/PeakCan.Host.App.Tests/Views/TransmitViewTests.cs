using FluentAssertions;
using System.IO;

namespace PeakCan.Host.App.Tests.Views;

public sealed class TransmitViewTests
{
    private static string Xaml => File.ReadAllText(
        Path.Combine(RepoRoot(), "src", "PeakCan.Host.App", "Views", "TransmitView.xaml"));

    [Fact]
    public void Binds_Rows_And_Commands()
    {
        Xaml.Should().Contain("ItemsSource=\"{Binding Rows}\"");
        Xaml.Should().Contain("SendSelectedCommand");
        Xaml.Should().Contain("StartCyclicCommand");
        Xaml.Should().Contain("StartSelectedCyclicCommand");
    }

    [Fact]
    public void Has_Three_RowDetails_Templates()
    {
        Xaml.Should().Contain("IsRaw");
        Xaml.Should().Contain("IsDbc");
        Xaml.Should().Contain("IsJ1939");
    }

    [Fact]
    public void Edit_details_live_in_expandable_bottom_panel()
    {
        Xaml.Should().Contain("编辑详情");
        Xaml.Should().Contain("ToggleEditorMaximizedCommand");
        Xaml.Should().NotContain("RowDetailsTemplate",
            "行内详情在窄栏会被八列挤爆，编辑详情改放可展开下区");
    }

    [Fact]
    public void Channel_Bindings_Match_ChannelId_And_Structure_Locks_While_Busy()
    {
        // 默认通道用 ChannelId（SelectedValuePath=Channel.Id 的类型），不是 ushort。
        Xaml.Should().Contain("SelectedValue=\"{Binding DefaultChannelId");
        // 行通道列只读；行详情里提供通道编辑器。
        Xaml.Should().Contain("SelectedValue=\"{Binding Channel,");
        // 结构字段运行中锁定（类型/周期/通道/消息/ID/标志位），值字段不锁。
        Xaml.Should().Contain("IsEnabled=\"{Binding DataContext.IsBusy");
        // 行通道与 ID 列只读，编辑走行详情。
        Xaml.Should().Contain("IsReadOnly=\"True\"");
    }

    [Fact]
    public void Top_Bar_Labels_Every_Control_And_Never_Stretches_A_Button()
    {
        // 用户反馈：顶栏两个无标签的空盒子 + 被拉满整行的「保存当前」按钮。
        Xaml.Should().Contain("Text=\"配置:\"", "配置下拉必须有自己的标签");
        Xaml.Should().Contain("Text=\"名称:\"", "保存名称输入框必须有自己的标签");
        Xaml.Should().Contain("Content=\"加载配置\"");
        Xaml.Should().Contain("Content=\"保存为配置\"");
        Xaml.Should().NotContain("DockPanel Grid.Row=\"0\"",
            "DockPanel 默认 LastChildFill 会把最后一个按钮拉满整行");
    }

    [Fact]
    public void Summary_Columns_Are_Type_Aware_And_Read_Only()
    {
        Xaml.Should().Contain("Binding=\"{Binding KindLabel}\"");
        Xaml.Should().Contain("Binding=\"{Binding SummaryId}\"");
        Xaml.Should().Contain("Binding=\"{Binding SummaryPayload}\"");
        Xaml.Should().NotContain("Binding=\"{Binding RawId, Converter={StaticResource HexConverter}}\"",
            "列表的 ID 列不能再固定绑 RawId：J1939 行会显示 0x100 这种假 ID");
    }

    [Fact]
    public void Signal_Grid_Has_No_Dead_Add_Row_And_TP_Locks_Row_Channel()
    {
        Xaml.Should().NotContain("CanUserAddRows=\"True\"",
            "信号来自所选消息；新增行留下的空信号永远发不出去，看起来像坏掉的入口");
        Xaml.Should().Contain("IsTpRow", "spec §4.3：TP 模式必须禁用行通道并提示走活动通道");
    }

    [Fact]
    public void Does_Not_Contain_Retired_Panels()
    {
        Xaml.Should().NotContain("批量发送");
        Xaml.Should().NotContain("DBC 模式");
        Xaml.Should().NotContain("J1939 多帧");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        return dir!.FullName;
    }
}
