using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Controls.Bench;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels.Bench;
using PeakCan.Host.App.ViewModels.Bench;
using PeakCan.Host.App.Views.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Views.Bench;

/// <summary>
/// 视图级渲染回归：真实加载 <see cref="BenchPanelView"/> 的 XAML，给它一个真实
/// <see cref="BenchPanelViewModel"/>，走 Measure/Arrange，再从视觉树里找实际渲染出的控件。
/// <para>
/// 为什么需要这一层：Task 8/9 的单测只验证「选择器纯逻辑」与「菜单对象」，不实例化视图，
/// 因此「DataTrigger 绑错属性」与「模板不随形态重选」这两类缺陷在 423 个测试全绿的情况下
/// 依然存在（整分支终审 C1/C2）。必须真的 Show() 窗口并 UpdateLayout()——只构建对象
/// 不布局时视觉树是空的，断言会假绿。
/// </para>
/// <para>
/// 不用 <c>Application.Current.FindResource("BenchCardTemplate")</c>：该模板声明在
/// <c>BenchPanelView.xaml</c> 的 <c>UserControl.Resources</c> 里，不在应用资源中；
/// 直接实例化视图并让 <c>ItemsControl</c> 生成卡片容器，才能让模板里的
/// <c>StaticResource</c> 令牌与 code-behind 事件接线都走生产路径。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public class BenchPanelViewRenderingTests
{
    private static void RunSta(Action body)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                LeakedApplicationReset.CleanupLeakedApplication();
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                // 视图 XAML 用 StaticResource 取 Colors.xaml 令牌（CanvasBg 等）。
                // 测试进程没有 App.xaml，必须显式合并，否则构造视图时直接抛 XamlParseException。
                LeakedApplicationReset.MergeTokenResources(app);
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

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Render,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    /// <summary>把真实视图放进离屏窗口，完成一次完整布局。</summary>
    private static Window ShowPanel(BenchPanelViewModel vm, out BenchPanelView view)
    {
        view = new BenchPanelView { DataContext = vm };
        var window = new Window
        {
            Content = view,
            Width = 420,
            Height = 640,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            Left = -2000,
            Top = -2000,
        };
        window.Show();
        view.UpdateLayout();
        Pump();
        return window;
    }

    /// <summary>在视觉树里找指定类型的第一个后代。</summary>
    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
        => FindAllDescendants<T>(root).FirstOrDefault();

    private static IEnumerable<T> FindAllDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in FindAllDescendants<T>(child)) yield return nested;
        }
    }

    [Fact]
    public void Control_Card_Renders_Template_For_User_Chosen_Form()
    {
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            // DBC 推导 Numeric（Factor=1、无 VAL_ 表），用户选 Toggle。
            // 若值区模板绑的是 ControlKind，会渲染数值框而不是开关 —— C1 回归。
            var card = harness.AddControlCard();
            card.UserControlKind = BenchControlKind.Toggle;
            card.EffectiveControlKind.Should().Be(BenchControlKind.Toggle, "前置条件");

            var window = ShowPanel(harness.Vm, out _);
            try
            {
                // ToggleCardBody 的 CheckBox 没有 Content；卡头「发送」CheckBox 的
                // Content == "发送"，不能用「存在任意 CheckBox」判定（会假绿）。
                var bodyCheckBox = FindAllDescendants<CheckBox>(window)
                    .FirstOrDefault(cb => cb.Content is null && ReferenceEquals(cb.DataContext, card));
                bodyCheckBox.Should().NotBeNull(
                    "用户选 Toggle 后值区必须渲染开关，不能仍是数值框");

                // NumericCardBody / SliderCardBody 的编辑框也是卡片的 DataContext；
                // Toggle 形态下不该出现任何落在该卡片作用域内的 TextBox。
                FindAllDescendants<TextBox>(window)
                    .Where(tb => ReferenceEquals(tb.DataContext, card))
                    .Should().BeEmpty("Toggle 形态的值区没有数值编辑框");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Monitor_Card_Switching_Graphical_Form_Swaps_Control()
    {
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            var card = harness.AddMonitorCard(BenchControlKind.Gauge);
            card.CanShowGraphical.Should().BeTrue("前置条件");

            var window = ShowPanel(harness.Vm, out var view);
            try
            {
                FindDescendant<BenchGauge>(window).Should().NotBeNull("初始应渲染表盘");

                // 从表盘切到填充条：若用 ContentTemplateSelector，Content/Selector 都没变，
                // ContentPresenter 不会重新 SelectTemplate，视觉树仍留着表盘 —— C2 回归。
                card.UserControlKind = BenchControlKind.Bar;
                view.UpdateLayout();
                Pump();

                FindDescendant<BenchBar>(window).Should().NotBeNull(
                    "切到填充条后必须渲染 BenchBar —— 模板不随形态重选就是 C2");
                FindDescendant<BenchGauge>(window).Should().BeNull(
                    "切走后不应还留着表盘");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Monitor_Card_Shows_Both_Plot_Area_And_Readout_Row()
    {
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            var card = harness.AddMonitorCard(BenchControlKind.Gauge);

            var window = ShowPanel(harness.Vm, out _);
            try
            {
                FindDescendant<BenchGauge>(window).Should().NotBeNull("绘图区渲染表盘");

                // 读数行是 FontSize=20 的 TextBlock，内容为 FeedbackValueText（§4.3）。
                FindAllDescendants<TextBlock>(window)
                    .Any(t => t.FontSize == 20 && ReferenceEquals(t.DataContext, card))
                    .Should().BeTrue("读数行必须与绘图区同时存在（§4.3）");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Monitor_Card_With_Trend_Choice_Renders_TrendPlot()
    {
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            harness.AddMonitorCard(BenchControlKind.Trend);

            var window = ShowPanel(harness.Vm, out _);
            try
            {
                FindDescendant<BenchTrendPlot>(window).Should().NotBeNull(
                    "选趋势必须渲染 BenchTrendPlot——删 selector 后这条映射不再有直接覆盖");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Monitor_Card_Without_User_Choice_Renders_No_Graphical_Control()
    {
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            var card = harness.AddMonitorCard();
            card.EffectiveControlKind.Should().BeNull("前置条件：未选形态 → 大号读回值");

            var window = ShowPanel(harness.Vm, out _);
            try
            {
                FindAllDescendants<BenchGauge>(window).Should().BeEmpty("未选形态不渲染表盘");
                FindAllDescendants<BenchBar>(window).Should().BeEmpty("未选形态不渲染填充条");
                FindAllDescendants<BenchTrendPlot>(window).Should().BeEmpty("未选形态不渲染趋势");

                // 没有绘图区时，读数行必须承担全部显示职责（§4.3）。
                FindAllDescendants<TextBlock>(window)
                    .Any(t => t.FontSize == 20 && ReferenceEquals(t.DataContext, card))
                    .Should().BeTrue("未选图形形态时必须显示大号读回值");
            }
            finally { window.Close(); }
        });
    }
}
