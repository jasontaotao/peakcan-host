using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Xml.Linq;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels.Uds.Rows;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Views.Uds;
using AppShell = PeakCan.Host.App.AppShell;
using Xunit;

namespace PeakCan.Host.App.Tests.Views.Uds;

/// <summary>
/// UDS 视图的**声明层**契约。绑定名写错时 WPF 静默失败（不报错、永远不更新），
/// 所以结构测试是唯一盯得住「界面确实绑到了这个属性」的地方。
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class UdsViewStructuralTests
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    private static string RepoFile(params string[] relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        if (dir is null)
            throw new FileNotFoundException($"找不到 PeakCan.Host.slnx，起始目录 {AppContext.BaseDirectory}");
        return Path.Combine(new[] { dir.FullName }.Concat(relative).ToArray());
    }

    private static XDocument UdsView(string name)
        => XDocument.Load(RepoFile("src", "PeakCan.Host.App", "Views", "Uds", $"{name}.xaml"));

    [Fact]
    public void The_Did_View_Binds_The_Did_Panel()
    {
        var doc = UdsView("UdsDidView");

        doc.Descendants(P + "DataGrid")
            .Select(g => (string?)g.Attribute("ItemsSource"))
            .Should().Contain("{Binding Did.Dids}",
                "DID 表格必须绑到 Did.Dids，否则面板永远是空的");
        doc.Descendants(P + "Button")
            .Select(b => (string?)b.Attribute("Command"))
            .Should().Contain("{Binding Did.ReadDidCommand}",
                "读 DID 的入口必须在视图里，否则用户没有触发方式");
    }

    [Fact]
    public void Did_Filter_Only_Exposes_Visible_Targets_And_Narrow_Docks_Keep_The_Read_Action()
    {
        OnSta(() =>
        {
            var uds = AppShellViewModelTests.NewUdsVmWithRealParamsForTests();
            var did = uds.Did;
            var view = new UdsDidView { DataContext = uds };
            var editor = new DidRow { Id = 0xFE01, Name = "Coding", Writable = true, LengthBytes = 2 };
            did.Dids.Add(editor);
            var shell = new Window
            {
                Content = view, Width = 760, Height = 510,
                ShowActivated = false, ShowInTaskbar = false, Left = -3000, Top = -3000,
            };
            void Pump() => shell.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            try
            {
                shell.Show();
                Pump();
                var grid = (DataGrid)view.FindName("DidGrid");
                var search = (TextBox)view.FindName("SearchBox");
                var access = (CheckBox)view.FindName("WritableOnly");
                var writePanel = (StackPanel)view.FindName("WritePanel");
                var read = (Button)view.FindName("ReadButton");
                writePanel.IsVisible.Should().BeFalse();
                access.IsChecked = true;
                Pump();
                grid.Items.Count.Should().Be(1);
                did.SelectedDid.Should().BeSameAs(editor);
                writePanel.IsVisible.Should().BeTrue();
                did.WriteValue = "AA BB";
                search.Text = "f190";
                Pump();
                grid.Items.Count.Should().Be(0);
                did.Dids.Should().Contain(editor);
                did.SelectedDid.Should().BeNull();
                did.ReadDidCommand.CanExecute(null).Should().BeFalse();
                did.WriteDidCommand.CanExecute(null).Should().BeFalse();
                // 刷新会重建目录，若筛选后依然为空，不得把隐藏的首行当作请求目标。
                did.RefreshFromDatabase();
                Pump();
                did.SelectedDid.Should().BeNull("通道切换也会触发目录刷新");
                did.ReadDidCommand.CanExecute(null).Should().BeFalse();
                uds.OdxImport.RaiseImportCompletedForTest();
                Pump();
                grid.SelectedIndex.Should().Be(-1);
                did.SelectedDid.Should().BeNull();
                did.ReadDidCommand.CanExecute(null).Should().BeFalse();
                access.IsChecked = false;
                Pump();
                did.SelectedDid!.Name.Should().Be("VIN");
                did.WriteValue.Should().BeEmpty();
                search.Text = "vehicle";
                shell.Width = 490;
                Pump();
                grid.Items.Count.Should().Be(1);
                read.IsVisible.Should().BeTrue();
                var origin = read.TranslatePoint(new Point(), view);
                origin.Y.Should().BeGreaterThan(grid.ActualHeight);
                (origin.X + read.ActualWidth).Should().BeLessThanOrEqualTo(view.ActualWidth);
                (origin.Y + read.ActualHeight).Should().BeLessThanOrEqualTo(view.ActualHeight);
            }
            finally { shell.Close(); }
            return true;
        });
    }

    [Fact]
    public void The_Routine_View_Binds_All_Three_Commands()
    {
        var doc = UdsView("UdsRoutineView");
        var commands = doc.Descendants(P + "Button")
            .Select(b => (string?)b.Attribute("Command")).ToArray();

        commands.Should().Contain("{Binding Routine.StartRoutineCommand}");
        commands.Should().Contain("{Binding Routine.StopRoutineCommand}");
        commands.Should().Contain("{Binding Routine.QueryRoutineCommand}",
            "启/停/查三个入口缺一不可——旧窗口三个都有");
    }

    [Fact]
    public void The_Dtc_View_Binds_Both_Tables()
    {
        var doc = UdsView("UdsDtcView");
        var sources = doc.Descendants(P + "DataGrid")
            .Select(g => (string?)g.Attribute("ItemsSource")).ToArray();

        sources.Should().Contain("{Binding Dtc.Dtcs}", "ECU 本次读取的故障");
        sources.Should().Contain("{Binding Dtc.SupportedDtcs}",
            "ODX 支持目录——两张表互不覆盖，缺一张用户就分不清「ECU 报了」与「定义里有」");
    }

    [Fact]
    public void The_Flash_View_Registers_The_Enum_Display_Converter_Locally()
    {
        var doc = UdsView("UdsFlashView");

        // UdsEnumDisplayConverter 只在旧窗口注册过，没进 App.xaml。
        // 视图必须在自己的 Resources 里注册，否则 STA 测试与设计器解析时抛异常。
        doc.Descendants()
            .Where(e => e.Name.LocalName == "UdsEnumDisplayConverter")
            .Should().ContainSingle("刷写页 8 处枚举显示都要它，必须在视图本地注册一次");

        doc.Descendants(P + "Button")
            .Select(b => (string?)b.Attribute("Command"))
            .Should().Contain("{Binding Flash.StartCommand}", "刷写启动入口");
    }

    [Fact]
    public void The_Flash_View_Is_Not_Locked_During_Flashing()
    {
        var doc = UdsView("UdsFlashView");

        // 刷写页自己当然不能锁——否则刷写中没法点「停止」。
        doc.Descendants()
            .Select(e => (string?)e.Attribute("IsEnabled"))
            .Should().NotContain("{Binding IsDiagnosticsEnabled}",
                "刷写页锁定自己就等于刷写中无法停止（既有 UdsWindowLayoutTests 同一条判据）");
    }

    // ========================================================================
    // P1 防事故：刷写期间诊断面板必须锁死。这些守卫原来在 UdsWindowLayoutTests，
    // 4b 删窗口后必须迁到新视图上——绑定名写错时 WPF 静默失败，面板会重新可点，
    // 那正是「刷写中被诊断请求抢走 ECU」的入口。
    // ========================================================================

    [Theory]
    [InlineData("UdsDidView")]
    [InlineData("UdsRoutineView")]
    [InlineData("UdsDtcView")]
    public void Diagnostic_Views_Are_Locked_During_Flash(string viewName)
    {
        var doc = UdsView(viewName);

        doc.Descendants()
            .Select(e => (string?)e.Attribute("IsEnabled"))
            .Should().Contain("{Binding IsDiagnosticsEnabled}",
                $"{viewName} 在刷写期间必须锁死——刷写走编程会话，此时任何诊断请求都会抢 ECU");
    }

    [Fact]
    public void The_Session_Strip_Is_Locked_During_Flash()
    {
        var doc = UdsView("UdsSessionView");

        // 顶部会话条（切会话 / SecurityAccess / TesterPresent）同样会抢 ECU。
        var strip = doc.Descendants(P + "Border")
            .FirstOrDefault(b => ((string?)b.Attribute("DockPanel.Dock")) == "Top"
                                 && ((string?)b.Attribute("IsEnabled"))?.Contains(
                                     "IsDiagnosticsEnabled", StringComparison.Ordinal) == true);

        strip.Should().NotBeNull("会话条必须随刷写锁定");
    }

    [Fact]
    public void The_Flash_Banner_Is_Driven_By_IsFlashing()
    {
        var doc = UdsView("UdsSessionView");

        // 只禁用不说明，用户会以为界面卡了。
        var banner = doc.Descendants(P + "Border")
            .FirstOrDefault(b => ((string?)b.Attribute("Visibility"))?
                .Contains("Flash.IsFlashing", StringComparison.Ordinal) == true);

        banner.Should().NotBeNull("刷写中必须有可见横幅说明为什么面板被锁");
        banner!.Descendants(P + "TextBlock").Should().NotBeEmpty();
    }

    [Fact]
    public void The_Routine_View_Status_Column_Binds_StatusDisplay()
    {
        var doc = UdsView("UdsRoutineView");

        var statusColumn = doc.Descendants(P + "DataGridTextColumn")
            .FirstOrDefault(c => (string?)c.Attribute("Header") == "状态");

        statusColumn.Should().NotBeNull("例程表必须有状态列");
        ((string?)statusColumn!.Attribute("Binding")).Should()
            .Contain("StatusDisplay", "绑 Status 会把 Running/Completed 这类英文内部状态直接漏给用户");
    }

    [Fact]
    public void The_Flash_View_Shows_The_Current_Step()
    {
        var doc = UdsView("UdsFlashView");

        doc.Descendants(P + "Run")
            .Select(r => (string?)r.Attribute("Text"))
            .Should().Contain("当前步骤 ", "刷写中必须显示「当前步骤 x/y：名称」，否则用户不知道卡在哪");
    }

    [Fact]
    public void The_Flash_View_Exposes_Preflight_And_Step_Enablement()
    {
        var doc = UdsView("UdsFlashView");

        doc.Descendants(P + "Button")
            .Select(b => (string?)b.Attribute("Command"))
            .Should().Contain("{Binding Flash.CheckConfigurationCommand}",
                "刷写前必须有独立的配置检查入口");

        doc.Descendants(P + "CheckBox")
            .Select(c => (string?)c.Attribute("IsChecked"))
            .Should().Contain("{Binding IsEnabled, Mode=TwoWay}",
                "步骤开关必须在步骤列表中直接可见");

        doc.Descendants(P + "ListBox")
            .Select(l => (string?)l.Attribute("ItemsSource"))
            .Should().Contain("{Binding Flash.PreflightIssues}",
                "预检问题必须显示为可点击的清单");

        doc.Descendants(P + "PasswordBox")
            .Select(p => p.Attributes()
                .Where(a => a.Name.LocalName == "PasswordBoxAssistant.BoundPassword")
                .Select(a => (string?)a)
                .SingleOrDefault())
            .Should().Contain("{Binding Flash.SelectedStep.SecurityAccess.ManualKeyHex, Mode=TwoWay, UpdateSourceTrigger=PropertyChanged}",
                "手动密钥必须使用掩码控件，同时保持双向绑定");

        doc.Descendants(P + "TextBlock")
            .Select(t => (string?)t.Attribute("Text"))
            .Should().Contain("尚未加载固件文件")
            .And.Contain("尚未加载刷写驱动");

        doc.Descendants(P + "ItemsControl")
            .Select(i => (string?)i.Attribute("ItemsSource"))
            .Should().Contain("{Binding Flash.ExecutionTimeline}",
                "执行阶段必须展示启用步骤的时间线");

        doc.Descendants(P + "ListBox")
            .Select(l => (string?)l.Attribute("ItemsSource"))
            .Should().Contain("{Binding Flash.FirmwareInventory}",
                "固件区域必须展示格式、段数量和地址范围等清单信息");

        doc.Descendants(P + "TextBlock")
            .Select(t => (string?)t.Attribute("Text"))
            .Should().Contain("{Binding FileName}")
            .And.Contain("{Binding MetadataText}")
            .And.Contain("{Binding AddressRangeText}")
            .And.Contain("{Binding Flash.ExecutionResultText}")
            .And.Contain("{Binding Flash.ExecutionResultAuxiliaryText}");

        doc.Descendants(P + "Button")
            .Select(b => (string?)b.Attribute("Command"))
            .Should().Contain("{Binding Flash.RefreshFirmwareInventoryStateCommand}",
                "固件源文件状态需要支持手动刷新");

        doc.Descendants(P + "Button")
            .Select(b => (string?)b.Attribute("Command"))
            .Should().Contain("{Binding Flash.ReloadFirmwareFileCommand}",
                "固件源文件变更后必须提供直接重新加载入口");

        doc.Descendants(P + "Button")
            .Select(b => (string?)b.Attribute("Command"))
            .Should().Contain("{Binding Flash.ReloadAllFirmwareFilesCommand}",
                "多固件场景需要提供批量重新加载入口");

        doc.Descendants(P + "Button")
            .Select(b => (string?)b.Attribute("Command"))
            .Should().Contain("{Binding Flash.RefreshFlashDriverInventoryStateCommand}",
                "刷写驱动源文件状态需要支持手动刷新");

        doc.Descendants(P + "Button")
            .Select(b => (string?)b.Attribute("Command"))
            .Should().Contain("{Binding Flash.ReloadFlashDriverCommand}",
                "刷写驱动源文件变更后必须提供直接重新加载入口");

        doc.Descendants(P + "TextBlock")
            .Select(t => (string?)t.Attribute("Text"))
            .Should().Contain("{Binding Flash.FlashDriverInventory.FileName}")
            .And.Contain("{Binding Flash.FlashDriverInventory.MetadataText}")
            .And.Contain("{Binding Flash.FlashDriverInventory.AddressRangeText}")
            .And.Contain("{Binding Flash.ConfigurationSummaryText}");

        doc.Descendants(P + "DataTrigger")
            .Select(t => (string?)t.Attribute("Binding"))
            .Should().Contain("{Binding IsSourceStale}")
            .And.Contain("{Binding Flash.FlashDriverInventory.IsSourceStale}");

        doc.Descendants(P + "TextBox")
            .Select(t => (string?)t.Attribute("Text"))
            .Should().Contain("{Binding Flash.RawBinaryBaseAddress, Converter={StaticResource HexConverter}, ConverterParameter=8, UpdateSourceTrigger=LostFocus, ValidatesOnExceptions=True}",
                "裸二进制必须提供可编辑的 ECU 起始地址");

        doc.Descendants(P + "TextBlock")
            .Select(t => (string?)t.Attribute("Text"))
            .Should().Contain("{Binding Flash.RawBinaryAddressErrorText}");

        doc.Descendants(P + "TextBox")
            .Select(t => (string?)t.Attribute("Text"))
            .Should().Contain("{Binding Flash.RawBinaryDriverBaseAddress, Converter={StaticResource HexConverter}, ConverterParameter=8, UpdateSourceTrigger=LostFocus, ValidatesOnExceptions=True}",
                "裸二进制刷写驱动必须提供可编辑的 RAM 起始地址");

        doc.Descendants(P + "TextBlock")
            .Select(t => (string?)t.Attribute("Text"))
            .Should().Contain("{Binding Flash.RawBinaryDriverAddressErrorText}");

        doc.Descendants(P + "StackPanel")
            .Select(s => (string?)s.Attribute("Visibility"))
            .Should().Contain("{Binding Flash.IsSelectedRawBinary, Converter={StaticResource BooleanToVisibilityConverter}}");

        doc.Descendants(P + "StackPanel")
            .Select(s => (string?)s.Attribute("Visibility"))
            .Should().Contain("{Binding Flash.IsSelectedRawBinaryDriver, Converter={StaticResource BooleanToVisibilityConverter}}");

        doc.Descendants(P + "TextBlock")
            .Select(t => (string?)t.Attribute("Text"))
            .Should().Contain("{Binding Flash.RunPlanSummaryText}")
            .And.Contain("{Binding Flash.RunPlanDetailText}");
    }

    /// <summary>
    /// Review Focus #1（4b 计划）：六个视图必须能在**没有 App.xaml** 的 STA 环境里解析。
    /// <para>
    /// 每个视图在自己 <c>UserControl.Resources</c> 里注册它用到的 converter，正是为了
    /// 这条：STA 测试与设计器不加载 <c>App.xaml</c>，只靠 <c>StaticResource</c> 会在
    /// XAML 解析阶段抛 <see cref="System.Windows.Markup.XamlParseException"/>。
    /// </para>
    /// <para>
    /// 没有这条测试时，视图里写错一个资源键的后果是：编译通过、全部测试绿、
    /// **用户点开那个视图时才崩**。前面那些 XAML 文本断言只能证明「写了某个绑定」，
    /// 证明不了「这份 XAML 能被 WPF 加载」。
    /// </para>
    /// </summary>
    [Fact]
    public void Every_Uds_View_Parses_Without_App_Resources()
    {
        var factories = new Dictionary<string, Func<object>>(StringComparer.Ordinal)
        {
            ["uds.session"] = () => new UdsSessionView(),
            ["uds.did"] = () => new UdsDidView(),
            ["uds.routine"] = () => new UdsRoutineView(),
            ["uds.dtc"] = () => new UdsDtcView(),
            ["uds.flash"] = () => new UdsFlashView(),
            ["uds.logAnalysis"] = () => new UdsLogAnalysisView(),
        };

        // 与产品侧的 UDS 视图清单对账：新增视图时这里漏登记，下面的断言不会发现。
        // 用 AppShell.UdsViewTypeIds 而不是另抄一份，避免两处清单各自漂移。
        factories.Keys.Should().BeEquivalentTo(
            AppShell.UdsViewTypeIds,
            "新增/改名 UDS 视图时必须同步这条守卫，否则新视图没人验证能加载");

        var failures = OnSta(() =>
        {
            var errors = new List<string>();
            foreach (var (viewTypeId, create) in factories)
            {
                try
                {
                    var view = create();
                    view.Should().BeAssignableTo<FrameworkElement>(
                        $"视图 '{viewTypeId}' 的工厂必须产出 WPF 元素");
                }
                catch (Exception ex)
                {
                    errors.Add($"'{viewTypeId}' 解析失败：{ex.GetType().Name}: {ex.Message}");
                }
            }
            return errors;
        });

        failures.Should().BeEmpty(
            "视图只靠 App.xaml 的 StaticResource 时，STA 测试与设计器都会在解析阶段抛异常——"
            + "每个视图必须本地注册它用到的 converter");
    }

    [Fact]
    public void The_Flash_Step_Row_Keeps_The_CheckBox_Hit_Area_To_The_Box_Only()
    {
        var doc = UdsView("UdsFlashView");

        // 步骤行同时承担「选中查看属性」和「启用开关」两件事：开关只能是方框本身，
        // 文字必须是独立 TextBlock，否则点文字选中步骤时会顺手把步骤启用状态翻掉。
        var stepCheckBoxes = doc.Descendants(P + "CheckBox")
            .Where(c => (string?)c.Attribute("IsChecked") == "{Binding IsEnabled, Mode=TwoWay}")
            .ToArray();
        stepCheckBoxes.Should().ContainSingle();
        stepCheckBoxes[0].Attribute("Content").Should().BeNull(
            "CheckBox 的 Content 会把文字也并入开关热区");

        stepCheckBoxes[0].Parent!.Descendants(P + "TextBlock")
            .Select(t => (string?)t.Attribute("Text"))
            .Should().Contain("{Binding Kind, Converter={StaticResource UdsEnumDisplay}}",
                "步骤名必须仍然显示在行内，只是不再触发勾选");
    }

    /// <summary>
    /// 在 STA 线程上跑 <paramref name="body"/>，<see cref="Application"/> 里**只并主题令牌，
    /// 不并 App 转换器**。
    /// <para>
    /// 这一点是本测试的关键：<c>LeakedApplicationReset.RunWithTokenResources</c> 会把
    /// <c>App.xaml</c> 的转换器也补进去，那样「视图漏了本地注册」也能解析成功，
    /// 测试就变成了空转。只给令牌，视图就必须自己本地注册 converter——
    /// 这正是本仓库既有视图（`BenchPanelView` / `TraceViewerViewNmPanel`）遵循的模式，
    /// 也是 STA 测试与设计器能加载它们的原因。
    /// </para>
    /// </summary>
    private static T OnSta<T>(Func<T> body)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return RunWithTokenResourcesOnly(body);

        T? result = default;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { result = RunWithTokenResourcesOnly(body); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30));
        LeakedApplicationReset.CleanupLeakedApplication();
        if (captured is not null)
            ExceptionDispatchInfo.Capture(captured).Throw();
        return result!;
    }

    private static T RunWithTokenResourcesOnly<T>(Func<T> body)
    {
        LeakedApplicationReset.CleanupLeakedApplication();
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        LeakedApplicationReset.MergeTokenResources(app);
        try
        {
            return body();
        }
        finally
        {
            app.Shutdown();
        }
    }
}
