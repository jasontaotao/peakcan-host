using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Controls.Bench;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services.Bench;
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

    [Fact]
    public void Control_Card_Renders_No_Graphical_Control()
    {
        // spec §11 第 9 条：五种卡逐张检查绘图区唯一可见。
        //
        // 守的是端到端行为（控制卡永远不出现仪表），不是 XAML 的 Role 判断本身：
        // 实测把图形区块的 Role==Mon 条件删掉，这条测试仍绿——因为 VM 的 CanShowGraphical
        // 在控制卡上恒 false，兜住了。两个判据任一失效都会红，所以行为契约仍然守住；
        // 但想单独钉住 XAML 那一行，得另写一条绕开 VM 的断言。
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            var card = harness.AddControlCard();

            var window = ShowPanel(harness.Vm, out _);
            try
            {
                card.Role.Should().Be(BenchCardRole.Ctrl, "前置条件");
                card.CanShowGraphical.Should().BeFalse("控制卡在 VM 层也不可画图形");
                FindAllDescendants<BenchGauge>(window).Should().BeEmpty("控制卡不渲染表盘");
                FindAllDescendants<BenchBar>(window).Should().BeEmpty("控制卡不渲染填充条");
                FindAllDescendants<BenchTrendPlot>(window).Should().BeEmpty("控制卡不渲染趋势");
            }
            finally { window.Close(); }
        });
    }

    // ---- spec §4.2 / §4.4：ToolTip 与停更转灰必须有视图级回归 ----

    [Fact]
    public void Graphical_Control_Carries_ToolTip_From_ViewModel()
    {
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            var card = harness.AddMonitorCard(BenchControlKind.Gauge);
            card.ApplyFeedback(42.5, ageMs: 100, stale: false);

            var window = ShowPanel(harness.Vm, out _);
            try
            {
                // ToolTip 绑在承载控件的 StackPanel 上：子元素继承 DataContext，
                // 断 DataContext 是否指向该卡即可确认绑定生效。
                var tip = FindAllDescendants<FrameworkElement>(window)
                    .Where(e => ReferenceEquals(e.DataContext, card))
                    .Select(e => e.ToolTip as string)
                    .FirstOrDefault(t => t is not null);

                // 不断言完整文案（单位随 DBC 变），只钉住「绑定真的接到了 VM」+ 内容含信号名与值。
                // harness 的 Sig 没有单位，所以这里是 "SOC 42.5" 而非 "SOC 42.5 %"。
                tip.Should().Be(card.GraphicalToolTip,
                    "spec §4.2：ToolTip 必须来自 VM 的同一份文案，不能在 XAML 里另拼一份");
                tip.Should().Contain("SOC").And.Contain("42.5");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Monitor_Readout_Turns_Gray_When_Stale()
    {
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            var card = harness.AddMonitorCard(BenchControlKind.Gauge);
            card.ApplyFeedback(42.5, ageMs: 1800, stale: true);

            var window = ShowPanel(harness.Vm, out _);
            try
            {
                var readout = FindAllDescendants<TextBlock>(window)
                    .First(t => t.FontSize == 20 && ReferenceEquals(t.DataContext, card));

                var disabled = (Brush)window.FindResource("TextDisabled");
                readout.Foreground.Should().Be(disabled,
                    "spec §4.4 第 3 行：停更时保留最后读数但整体转灰");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Monitor_Only_Group_Hides_The_Stop_Button()
    {
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            harness.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Mon);
            var group = harness.Vm.Groups[0];
            group.HasCtrlCards.Should().BeFalse("前置条件：纯监视组");

            var window = ShowPanel(harness.Vm, out _);
            try
            {
                // 停发按钮是组头里唯一的 Content 为「停发」的 Button（模板 DataTrigger 会把它
                // 改成「恢复」，未停发时是「停发」）。找它并断言真的被折叠——VM 层的
                // StatusText 断言证明不了 XAML 绑定接线正确（ToolTip 那次就是这样漏的）。
                var stopButton = FindAllDescendants<Button>(window)
                    .First(b => Equals(b.Content, "停发"));
                stopButton.Visibility.Should().Be(Visibility.Collapsed,
                    "纯监视组没有可发送的东西，组头不该渲染停发按钮（spec §5.2 2026-11-28 裁决）");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Control_Group_Shows_The_Stop_Button()
    {
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            harness.AddControlCard();
            harness.Vm.Groups[0].HasCtrlCards.Should().BeTrue("前置条件：有控制卡");

            var window = ShowPanel(harness.Vm, out _);
            try
            {
                var stopButton = FindAllDescendants<Button>(window)
                    .First(b => Equals(b.Content, "停发"));
                stopButton.Visibility.Should().Be(Visibility.Visible,
                    "有控制卡的组必须保留停发/恢复入口");
            }
            finally { window.Close(); }
        });
    }

    // ---- 仪表配色切换（phase2 §6.2）----

    [Fact]
    public void Palette_Switch_Changes_Trend_Line_Colors_After_Rerender()
    {
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            var card = harness.AddMonitorCard(BenchControlKind.Trend);
            card.SetOverlaySignals(OverlayFault);
            var window = ShowPanel(harness.Vm, out _);
            try
            {
                var plot = FindDescendant<BenchTrendPlot>(window)!;
                var before = plot.LineBrush;
                var renderBefore = plot.RenderCount;

                InstrumentPaletteSwitcher.Apply("InstrumentHighContrast");
                // 泵到真的重绘完成，否则读到的还是旧 plan。
                var deadline = DateTime.UtcNow.AddSeconds(3);
                while (plot.RenderCount == renderBefore && DateTime.UtcNow < deadline) Pump();
                plot.RenderCount.Should().BeGreaterThan(renderBefore,
                    "前置证伪：没重绘时读的是旧 plan，后面的颜色断言会假绿");

                plot.LineBrush.Should().NotBeSameAs(before, "换方案后折线必须换色");
                plot.LineBrush.Should().BeSameAs(window.FindResource("InstrumentTrend1"),
                    "折线色必须来自当前生效方案，不是 XAML 兜底色");
            }
            finally
            {
                InstrumentPaletteSwitcher.Apply(InstrumentPaletteSwitcher.DefaultPalette);
                window.Close();
            }
        });
    }

    [Fact]
    public void Palette_Name_Roundtrips_Through_Layout()
    {
        using var h = new BenchPanelHarness();
        h.Vm.PaletteName = "InstrumentSoft";
        h.Vm.SaveLayout();

        var saved = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, h.LayoutPath).Load();
        saved.PaletteName.Should().Be("InstrumentSoft");
    }

    [Fact]
    public void Unknown_Palette_Falls_Back_Without_Reset()
    {
        var path = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        System.IO.File.WriteAllText(path, """
            { "version": 3, "periodMs": 100, "paletteName": "bogus",
              "cards": [ { "role": "mon", "messageName": "BMS_Status",
                           "signalName": "SOC", "originalMessageId": 929 } ] }
            """);

        try
        {
            using var h = new BenchPanelHarness(layoutPath: path);
            h.Vm.PaletteName.Should().Be(InstrumentPaletteSwitcher.DefaultPalette,
                "未知方案回落默认，不重置面板");
            h.Vm.Groups.Should().NotBeEmpty("其余卡片与组状态必须保留");
        }
        finally
        {
            try { System.IO.File.Delete(path); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void Control_Card_With_Gauge_Choice_Renders_Editable_Gauge_Not_Read_Only()
    {
        // phase2 §7.1：控制卡的图形形态走可编辑控件，不能复用监视卡的只读控件——
        // 只读控件永远没有写路径，这是防误发的边界。绑错模板时两种控件都在树里能命中，
        // 但用户会发现「拖不动」或者更糟：「监视卡也能改值」。
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            var card = harness.AddControlCard();
            card.UserControlKind = BenchControlKind.Gauge;
            card.EffectiveControlKind.Should().Be(BenchControlKind.Gauge, "前置条件");

            var window = ShowPanel(harness.Vm, out _);
            try
            {
                FindAllDescendants<BenchEditableGauge>(window).Should().NotBeEmpty(
                    "控制卡选表盘必须渲染可编辑表盘");
                FindAllDescendants<BenchGauge>(window).Should().BeEmpty(
                    "控制卡不得渲染只读表盘——那会给出一个拖不动却看起来一样的控件");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Monitor_Card_With_Gauge_Choice_Renders_Read_Only_Gauge()
    {
        // 反向：监视卡不能拿到可编辑控件，否则台架上监视卡也能改值。
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            var card = harness.AddMonitorCard(BenchControlKind.Gauge);
            card.EffectiveControlKind.Should().Be(BenchControlKind.Gauge, "前置条件");

            var window = ShowPanel(harness.Vm, out _);
            try
            {
                FindAllDescendants<BenchGauge>(window).Should().NotBeEmpty("监视卡渲染只读表盘");
                FindAllDescendants<BenchEditableGauge>(window).Should().BeEmpty(
                    "监视卡绝不能拿到可编辑控件");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Editable_Gauge_Shows_Lock_Toggle_And_Unlocks_On_Click()
    {
        // spec §7.2：图形区右上角必须有锁图标；点它解锁，再点锁回。
        // 没有这个入口，用户永远改不了值（控件默认锁定，右键菜单只改形态不解锁）。
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            var card = harness.AddControlCard();
            card.UserControlKind = BenchControlKind.Gauge;
            card.IsGraphicallyUnlocked.Should().BeFalse("前置条件：默认锁定");

            var window = ShowPanel(harness.Vm, out _);
            try
            {
                var toggle = FindAllDescendants<Button>(window)
                    .FirstOrDefault(b => Equals(b.Tag, "BenchLockToggle"));
                toggle.Should().NotBeNull("可编辑控件必须有锁图标入口");

                toggle!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

                card.IsGraphicallyUnlocked.Should().BeTrue("点锁图标必须解锁");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Unlock_Toggle_Hidden_For_Monitor_Cards()
    {
        // 监视卡没有可编辑控件，不该出现锁图标。
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            harness.AddMonitorCard(BenchControlKind.Gauge);

            var window = ShowPanel(harness.Vm, out _);
            try
            {
                FindAllDescendants<Button>(window)
                    .Where(b => Equals(b.Tag, "BenchLockToggle"))
                    .Should().BeEmpty("监视卡不可编辑，不该有锁图标");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Lock_Toggle_Selects_The_Card()
    {
        // P0-6：ButtonBase 吃掉 MouseLeftButtonDown，卡片 Border 的选中处理器收不到。
        // 不主动选中时，这张卡从没 IsSelected 过，切走选中也不会锁回它——
        // 用户下次点它的图形区想选卡，反而会直接改值。
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            var card = harness.AddControlCard();
            card.UserControlKind = BenchControlKind.Gauge;

            var window = ShowPanel(harness.Vm, out _);
            try
            {
                var toggle = FindAllDescendants<Button>(window)
                    .First(b => Equals(b.Tag, "BenchLockToggle"));

                toggle.RaiseEvent(new RoutedEventArgs(
                    System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

                harness.Vm.SelectedCard.Should().BeSameAs(card,
                    "点锁图标必须顺带选中这张卡，否则它的锁回路径永远不触发");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Escape_At_Window_Level_Locks_Unlocked_Card()
    {
        // P0-5：控件 Focusable 默认 false，挂在控件上的 PreviewKeyDown 收不到 Esc。
        // spec §7.2 要求「面板级监听，不依赖控件有焦点」。
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            var card = harness.AddControlCard();
            card.UserControlKind = BenchControlKind.Gauge;
            card.IsGraphicallyUnlocked = true;

            var window = ShowPanel(harness.Vm, out var view);
            try
            {
                // 焦点不在可编辑控件上（真实场景：用户刚点完锁图标）。
                var source = PresentationSource.FromVisual(view)!;
                view.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
                    { RoutedEvent = UIElement.PreviewKeyDownEvent });

                card.IsGraphicallyUnlocked.Should().BeFalse(
                    "Esc 必须在窗口级就能锁回，不能要求焦点在控件里");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Fresh_Start_Applies_Default_Palette_So_Four_Lines_Differ()
    {
        // P0-1：Apply 只在 OnPaletteNameChanged 里调，而字段初始值就是默认方案名，
        // 首次加载写同样的值不会触发 setter。结果槽位字典是空的，
        // 四条趋势线全部退回 DP 兜底的 SteelBlue —— 验收 #2 在真实首个会话直接失败。
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            var card = harness.AddMonitorCard(BenchControlKind.Trend);
            card.SetOverlaySignals(ThreeOverlaySignals);

            var window = ShowPanel(harness.Vm, out _);
            try
            {
                var plot = FindDescendant<BenchTrendPlot>(window)!;
                plot.DisplayState = BenchDisplayState.Normal;

                // 关键：不手动调 Apply，模拟「用户刚打开面板」。
                plot.LineBrush.Should().BeSameAs(window.FindResource("InstrumentTrend1"),
                    "启动时槽位必须已填好，否则折线退回兜底色");
                plot.OverlayBrush2.Should().BeSameAs(window.FindResource("InstrumentTrend2"));
                plot.LineBrush.Should().NotBeSameAs(plot.OverlayBrush2, "四条线必须不同色");
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void Palette_Can_Be_Listed_For_A_Switcher()
    {
        // 用户必须有切换入口：KnownPalettes 无消费点时，三套方案只有一套可用。
        InstrumentPaletteSwitcher.KnownPalettes.Should().HaveCountGreaterThan(1);
        InstrumentPaletteSwitcher.KnownPalettes.Should().Contain(
            InstrumentPaletteSwitcher.DefaultPalette);
    }

    // CA1861：常量数组只创建一次。
    private static readonly string[] OverlayFault = { "Fault" };
    private static readonly string[] ThreeOverlaySignals = { "Fault" };

    [Fact]
    public void Monitor_Readout_Stays_Normal_Color_When_Fresh()
    {
        RunSta(() =>
        {
            using var harness = new BenchPanelHarness();
            var card = harness.AddMonitorCard(BenchControlKind.Gauge);
            card.ApplyFeedback(42.5, ageMs: 100, stale: false);

            var window = ShowPanel(harness.Vm, out _);
            try
            {
                var readout = FindAllDescendants<TextBlock>(window)
                    .First(t => t.FontSize == 20 && ReferenceEquals(t.DataContext, card));

                var disabled = (Brush)window.FindResource("TextDisabled");
                readout.Foreground.Should().NotBe(disabled, "新鲜数据不得灰显");
            }
            finally { window.Close(); }
        });
    }
}
