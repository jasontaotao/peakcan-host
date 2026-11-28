using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// P1 防事故：刷写期间锁诊断面板的**声明层**契约。
/// <para>
/// 锁定全靠 XAML 上的 <c>IsEnabled="{Binding IsDiagnosticsEnabled}"</c>。
/// 只要有人删掉一行、或者把绑定名写错（WPF 静默失败），面板就又能点了——
/// 而这正好是"刷写中被诊断请求抢走 ECU"的入口。所以这里逐个 TabItem 查。
/// </para>
/// </summary>
public sealed class UdsWindowLayoutTests
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static readonly string[] DiagnosticTabs = { "DID", "例程", "DTC" };

    private static string RepoFile(params string[] relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;

        if (dir is null)
            throw new FileNotFoundException(
                $"找不到 PeakCan.Host.slnx —— 测试是从非仓库目录运行的？起始目录: {AppContext.BaseDirectory}");

        return Path.Combine(new[] { dir.FullName }.Concat(relative).ToArray());
    }

    private static XDocument UdsWindow()
        => XDocument.Load(RepoFile("src", "PeakCan.Host.App", "Windows", "UdsWindow.xaml"));

    [Fact]
    public void File_Still_Documents_A_Real_Lock_Property()
    {
        // 绑定名写错时 WPF 不报错，只会永远保持启用态。
        typeof(UdsViewModel).GetProperty(nameof(UdsViewModel.IsDiagnosticsEnabled))
            .Should().NotBeNull("XAML 绑的是 IsDiagnosticsEnabled，属性一旦改名绑定就静默失效");
    }

    [Fact]
    public void Diagnostic_Tabs_Are_Locked_During_Flash()
    {
        var doc = UdsWindow();

        foreach (var header in DiagnosticTabs)
        {
            var tab = doc.Descendants(P + "TabItem")
                .SingleOrDefault(t => (string?)t.Attribute("Header") == header);
            tab.Should().NotBeNull($"找不到 {header} tab");
            ((string?)tab!.Attribute("IsEnabled")).Should()
                .Be("{Binding IsDiagnosticsEnabled}", $"{header} 在刷写期间必须锁死");
        }
    }

    [Fact]
    public void Flashing_Tab_Stays_Usable()
    {
        var tab = UdsWindow().Descendants(P + "TabItem")
            .Single(t => (string?)t.Attribute("Header") == "刷写");

        tab.Attribute("IsEnabled").Should().BeNull("刷写页自己当然不能锁，否则没法停止刷写");
    }

    [Fact]
    public void Session_Strip_Is_Locked_During_Flash()
    {
        var strip = UdsWindow().Descendants(P + "Border")
            .SingleOrDefault(b => ((string?)b.Attribute("DockPanel.Dock")) == "Top"
                                  && ((string?)b.Attribute("IsEnabled"))?.Contains("IsDiagnosticsEnabled") == true);

        strip.Should().NotBeNull("顶部会话条（切会话 / SecurityAccess / TesterPresent）同样会抢 ECU");
    }

    [Fact]
    public void Flash_Banner_Is_Driven_By_IsFlashing()
    {
        var banner = UdsWindow().Descendants(P + "Border")
            .SingleOrDefault(b => ((string?)b.Attribute("Visibility"))?
                .Contains("Flash.IsFlashing", StringComparison.Ordinal) == true);

        banner.Should().NotBeNull("只禁用不说明，用户会以为界面卡住了");
        banner!.Descendants(P + "TextBlock").Should().NotBeEmpty();
    }

    /// <summary>
    /// 例程表格「状态」列必须绑中文 StatusDisplay；绑 Status 会把
    /// Running/Completed/Failed 这些内部状态直接渲染给用户。
    /// </summary>
    [Fact]
    public void Routines_Status_Column_Binds_StatusDisplay()
    {
        var tab = UdsWindow().Descendants(P + "TabItem")
            .Single(t => (string?)t.Attribute("Header") == "例程");
        var statusColumn = tab.Descendants(P + "DataGridTextColumn")
            .SingleOrDefault(c => (string?)c.Attribute("Header") == "状态");

        statusColumn.Should().NotBeNull("例程表必须有状态列");
        ((string?)statusColumn!.Attribute("Binding")).Should()
            .Contain("StatusDisplay", "状态列显示中文；绑 Status 会把英文状态漏给用户");
    }

    /// <summary>
    /// 界面文案中文化：刷写页的按钮/空态必须是中文。
    /// 这些英文串曾经直接出现在 operator 面前，回归时必须钉住。
    /// </summary>
    [Theory]
    [InlineData("添加固件文件")]
    [InlineData("添加刷写驱动")]
    [InlineData("（未选中）")]
    [InlineData("（未加载驱动）")]
    [InlineData("（此步骤类型无可配置属性）")]
    public void Flash_Labels_Are_Chinese(string label)
    {
        XDocument.Load(RepoFile("src", "PeakCan.Host.App", "Windows", "UdsWindow.xaml"))
            .ToString()
            .Should().Contain(label, $"刷写页文案应中文化，不能残留英文 {label}");
    }

    [Theory]
    [InlineData("+ Add Firmware File")]
    [InlineData("- Remove")]
    [InlineData("(No configurable properties for this step kind)")]
    [InlineData("(none selected)")]
    [InlineData("(no driver loaded)")]
    public void Flash_English_Remnants_Are_Gone(string remnant)
    {
        XDocument.Load(RepoFile("src", "PeakCan.Host.App", "Windows", "UdsWindow.xaml"))
            .ToString()
            .Should().NotContain(remnant, $"旧英文文案必须清理：{remnant}");
    }

    /// <summary>
    /// <b>页签索引守卫。</b>
    /// <para>
    /// <c>UdsViewModel.LogAnalysisTabIndex</c> 是硬编码数字，<c>IsOnlineTab</c> 全靠它。
    /// 加/删/挪页签时它不会报错——只会静默变成「离线页仍显示在线控件」，
    /// 或者在离线页发诊断请求。这条测试按 XAML 里的<b>实际顺序</b>核对常量，
    /// 移位必然变红，逼着改的人同步更新。
    /// </para>
    /// </summary>
    [Fact]
    public void Tab_index_constants_match_the_actual_tab_order()
    {
        var headers = UdsWindow().Descendants(P + "TabControl").Single()
            .Elements(P + "TabItem")
            .Select(t => (string?)t.Attribute("Header"))
            .ToList();

        headers.Should().NotBeEmpty();
        UdsViewModel.LogAnalysisTabIndex.Should().BeLessThan(headers.Count,
            "日志分析页签索引超出页签数量 = IsOnlineTab 永远算错");
        headers[UdsViewModel.LogAnalysisTabIndex].Should()
            .Be("日志分析", "LogAnalysisTabIndex 必须指向日志分析页签");

        UdsViewModel.TransportParamsTabIndex.Should().BeLessThan(headers.Count);
        headers[UdsViewModel.TransportParamsTabIndex].Should()
            .Be("通信参数", "TransportParamsTabIndex 必须指向通信参数页签");
    }

    /// <summary>
    /// 通信参数不能回到顶部 Expander：展开时它会把整个 TabControl 压扁。
    /// </summary>
    [Fact]
    public void Transport_params_is_not_a_top_docked_expander()
    {
        var topExpanders = UdsWindow().Descendants(P + "Expander")
            .Where(e => ((string?)e.Attribute("DockPanel.Dock")) == "Top")
            .Select(e => (string?)e.Attribute("Header"))
            .ToList();

        topExpanders.Should().NotContain("通信参数",
            "顶栏 Expander 展开后会压扁主区域；它必须是独立页签");
    }

    /// <summary>
    /// <b>通信参数页必须自己说清楚「哪块能改、哪块只是看」。</b>
    /// <para>
    /// 上半部分同时画了诊断主栈和刷写副栈的实时值（只读轮询），下半部分才是
    /// 可编辑表单，而且只作用于诊断主栈。不标清楚时，用户会以为这里改的是
    /// 全局参数，改完发现刷写寻址纹丝不动。
    /// </para>
    /// </summary>
    [Fact]
    public void Comm_params_tab_labels_readonly_live_view_and_editable_scope()
    {
        var tab = UdsWindow().Descendants(P + "TabItem")
            .Single(t => (string?)t.Attribute("Header") == "通信参数");
        var texts = tab.Descendants(P + "TextBlock")
            .Select(t => (string?)t.Attribute("Text"))
            .Where(t => t is not null)
            .ToList();

        texts.Should().Contain(t => t!.Contains("诊断主栈", StringComparison.Ordinal)
                                    && t.Contains("只读", StringComparison.Ordinal),
            "诊断主栈实时值区必须标明只读");
        texts.Should().Contain(t => t!.Contains("刷写副栈", StringComparison.Ordinal)
                                    && t.Contains("只读", StringComparison.Ordinal),
            "刷写副栈实时值区必须标明只读");
        texts.Should().Contain(t => t!.Contains("诊断主栈", StringComparison.Ordinal)
                                    && t.Contains("可编辑", StringComparison.Ordinal),
            "可编辑表单必须标明只作用于诊断主栈");

        // 必须有一句可见说明，指向刷写配置的实际位置，而不是让用户去猜。
        // 只锁关键词，不锁标点：措辞可以改，语义不能丢。
        texts.Should().Contain(t => t!.Contains("刷写", StringComparison.Ordinal)
                                    && t.Contains("寻址", StringComparison.Ordinal),
            "须说明刷写副栈的寻址在刷写页配置");

        // 可编辑区的范围说明同样不能被删：删了之后用户仍会以为这里改的是全局参数。
        texts.Should().Contain(t => t!.Contains("只作用于诊断主栈", StringComparison.Ordinal)
                                    && t.Contains("生效值", StringComparison.Ordinal),
            "可编辑表单必须说明只作用于诊断主栈，以及 P2/P2* 生效值的来源标注");
    }

    /// <summary>
    /// 刷写页的 CAN-ID 行必须标明这是<b>编程寻址</b>，且与诊断寻址独立。
    /// 否则用户会把它当成顶部通信参数里那组 CAN ID 的第二个输入框。
    /// </summary>
    [Fact]
    public void Flashing_can_id_row_is_labelled_as_independent_programming_addressing()
    {
        var tab = UdsWindow().Descendants(P + "TabItem")
            .Single(t => (string?)t.Attribute("Header") == "刷写");
        var texts = tab.Descendants(P + "TextBlock")
            .Select(t => (string?)t.Attribute("Text"))
            .Where(t => t is not null)
            .ToList();

        texts.Should().Contain(t => t!.Contains("编程寻址", StringComparison.Ordinal)
                                    && t.Contains("独立于诊断", StringComparison.Ordinal),
            "刷写页 CAN-ID 行必须标明是编程寻址、与诊断寻址独立");
    }

    /// <summary>
    /// <b>刷写进度/失败位置的可见性契约（Task 7）。</b>
    /// <para>
    /// 状态行下方必须有"当前步骤 x/y：名称"，失败时显示结构化明细。绑定名写错时
    /// WPF 静默失败，用户只会看到空白——所以这里按声明逐项钉住。
    /// </para>
    /// </summary>
    [Fact]
    public void Flash_Shows_Current_Step_And_Failure_Detail()
    {
        var tab = UdsWindow().Descendants(P + "TabItem")
            .Single(t => (string?)t.Attribute("Header") == "刷写");

        var runs = tab.Descendants(P + "Run")
            .Select(r => (string?)r.Attribute("Text"))
            .Where(t => t is not null)
            .ToList();

        runs.Should().Contain(t => t!.Contains("Flash.CurrentStepIndex", StringComparison.Ordinal),
            "状态行下要有「当前步骤 x/y」的 x");
        runs.Should().Contain(t => t!.Contains("Flash.TotalSteps", StringComparison.Ordinal),
            "状态行下要有「当前步骤 x/y」的 y");
        runs.Should().Contain(t => t!.Contains("Flash.CurrentStepName", StringComparison.Ordinal),
            "状态行下要显示当前步骤名称");

        var detailRun = tab.Descendants(P + "Run")
            .SingleOrDefault(r => ((string?)r.Attribute("Text"))?
                .Contains("Flash.FailureDetailText", StringComparison.Ordinal) == true);
        detailRun.Should().NotBeNull("失败时必须显示结构化明细文本");

        var detailBlock = detailRun!.Ancestors(P + "TextBlock").FirstOrDefault();
        detailBlock.Should().NotBeNull("明细文本必须在 TextBlock 里");
        ((string?)detailBlock!.Attribute("Visibility")).Should()
            .Contain("NonEmptyStringToVisibilityConverter",
                "空字符串/null 明细时序里都必须收起，否则界面留一行「失败步骤：（）」；" +
                "NullToVisibilityConverter 只收 null，空字符串仍会显示空行");

        runs.Should().Contain(t => t!.Contains("Flash.FailedStepName", StringComparison.Ordinal),
            "失败行要说明是哪个步骤失败");
    }

    /// <summary>
    /// <b>刷写配置锁定边界（Task 5）。</b>
    /// <para>
    /// 配置锁定只靠一个容器的 <c>IsEnabled="{Binding Flash.IsConfigEditable}"</c>：
    /// 它必须包住所有配置控件（CAN ID、保存/加载、步骤列表……），同时
    /// <b>不能</b>包住启动/停止、状态文本、进度条——否则刷写期间没法停止、也看不到进度。
    /// 若有人图省事把整个刷写页塞进这个容器，下面「不得是后代」的断言会立刻变红。
    /// </para>
    /// </summary>
    [Fact]
    public void Flash_config_lock_container_scopes_only_the_editable_controls()
    {
        var tab = UdsWindow().Descendants(P + "TabItem")
            .Single(t => (string?)t.Attribute("Header") == "刷写");

        var lockContainer = tab.Descendants()
            .SingleOrDefault(e => (string?)e.Attribute("IsEnabled") == "{Binding Flash.IsConfigEditable}");
        lockContainer.Should().NotBeNull(
            "刷写页必须有且只有一个 IsEnabled 绑定到 Flash.IsConfigEditable 的配置容器");

        // 非配置控件：运行中必须继续可用/可见 → 不得是锁定容器的后代。
        lockContainer!.Descendants(P + "Button")
            .Should().NotContain(b => (string?)b.Attribute("Content") == "启动",
                "启动按钮必须留在锁定容器外");
        lockContainer.Descendants(P + "Button")
            .Should().NotContain(b => (string?)b.Attribute("Content") == "停止",
                "停止按钮必须留在锁定容器外，否则刷写中无法停止");
        lockContainer.Descendants(P + "Run")
            .Should().NotContain(r => (string?)r.Attribute("Text") == "状态：",
                "状态文本必须留在锁定容器外，运行中要能看到进展");
        lockContainer.Descendants(P + "ProgressBar")
            .Should().BeEmpty("进度条不能随配置一起被禁用");

        // 配置控件：必须在锁定容器内。
        lockContainer.Descendants(P + "Button")
            .Should().Contain(b => (string?)b.Attribute("Content") == "保存配置",
                "保存配置属于配置操作，必须在锁定范围内");
        lockContainer.Descendants(P + "Button")
            .Should().Contain(b => (string?)b.Attribute("Content") == "加载配置",
                "加载配置属于配置操作，必须在锁定范围内");
        lockContainer.Descendants(P + "TextBox")
            .Should().Contain(t => (((string?)t.Attribute("Text")) ?? string.Empty)
                    .Contains("ProgrammingCanId.RequestId", StringComparison.Ordinal),
                "CAN ID 区必须在锁定范围内");
        lockContainer.Descendants(P + "ListBox")
            .Should().Contain(l => (((string?)l.Attribute("ItemsSource")) ?? string.Empty)
                    .Contains("CurrentProfile.Steps", StringComparison.Ordinal),
                "步骤列表必须在锁定范围内");
    }

    /// <summary>
    /// <b>报告导出按钮（Task 8）。</b>它属于运行后的动作，不是配置：必须在启动/停止旁、
    /// 配置锁容器之外，否则刷写中被禁用就无法导出刚跑完那轮的报告。
    /// </summary>
    [Fact]
    public void Flash_Exposes_Report_Export_Outside_The_Config_Lock()
    {
        var tab = UdsWindow().Descendants(P + "TabItem")
            .Single(t => (string?)t.Attribute("Header") == "刷写");

        var export = tab.Descendants(P + "Button")
            .SingleOrDefault(b => (string?)b.Attribute("Content") == "导出报告");
        export.Should().NotBeNull("结束后必须能导出报告");
        ((string?)export!.Attribute("Command")).Should().Be("{Binding Flash.ExportReportCommand}",
            "绑定名写错时 WPF 静默失败，按钮点了没反应");

        export.Ancestors()
            .Should().NotContain(e => (string?)e.Attribute("IsEnabled") == "{Binding Flash.IsConfigEditable}",
                "导出报告不是配置操作，不能随配置一起锁住");
    }

    /// <summary>
    /// <b>「当前步骤」行（Task 8 修复 Task 7 遗留）。</b>成功后 <c>CurrentStepName</c> 被清空，
    /// 但 x/y 仍在，原实现会留一行「当前步骤 5/5：」。可见性必须由名称非空驱动，
    /// 且转换器要在本页本地注册（测试不加载 App.xaml）。
    /// </summary>
    [Fact]
    public void Flash_Current_Step_Row_Hides_When_Name_Is_Empty()
    {
        var tab = UdsWindow().Descendants(P + "TabItem")
            .Single(t => (string?)t.Attribute("Header") == "刷写");

        var nameRun = tab.Descendants(P + "Run")
            .SingleOrDefault(r => ((string?)r.Attribute("Text"))?
                .Contains("Flash.CurrentStepName", StringComparison.Ordinal) == true);
        nameRun.Should().NotBeNull("当前步骤行必须显示名称");

        var row = nameRun!.Ancestors(P + "TextBlock").FirstOrDefault();
        row.Should().NotBeNull();
        ((string?)row!.Attribute("Visibility")).Should()
            .Contain("NonEmptyStringToVisibilityConverter",
                "名称为空（成功终态）时整行必须收起");

        tab.Descendants()
            .Should().Contain(e => (string?)e.Attribute(X + "Key") == "NonEmptyStringToVisibilityConverter",
                "转换器必须在刷写页本地注册，否则 XAML 解析即失败");
    }

    /// <summary>
    /// <b>「未验证，需重新确认」备注的可见性契约（Task 11）。</b>
    /// <para>
    /// 非默认会话之间切换后，VM 会置 <c>SecurityStateNote</c>，但纯 XAML 绑定在
    /// 本仓库没有可执行的 UI 宿主，按既有 UdsWindowLayoutTests 的源码断言方式钉住：
    /// Text 绑定存在、Visibility 由非空转换器驱动、转换器在 Window 级注册
    /// （测试不加载 App.xaml）。绑定路径写错时 WPF 静默失败，提示永远不会出现。
    /// </para>
    /// </summary>
    [Fact]
    public void Session_Security_State_Note_Is_Bound_And_Hidden_When_Empty()
    {
        typeof(SessionPanelViewModel)
            .GetProperty(nameof(SessionPanelViewModel.SecurityStateNote))
            .Should().NotBeNull("界面绑定路径 Session.SecurityStateNote 必须存在于 VM");

        var doc = UdsWindow();
        var note = doc.Descendants(P + "TextBlock")
            .SingleOrDefault(t => (((string?)t.Attribute("Text")) ?? string.Empty)
                .Contains("Session.SecurityStateNote", StringComparison.Ordinal));

        note.Should().NotBeNull("非默认会话间切换后的「未验证」提示必须出现在界面上");
        ((string?)note!.Attribute("Visibility")).Should()
            .Contain("SecurityNoteToVis", "备注为空时不能留一行空白");

        var windowResources = doc.Root!.Element(P + "Window.Resources");
        windowResources.Should().NotBeNull();
        windowResources!.Descendants()
            .Should().Contain(e => (string?)e.Attribute(X + "Key") == "SecurityNoteToVis",
                "转换器必须在本窗口注册，否则测试/运行时解析失败");
    }
}
