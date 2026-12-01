using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// 2b I3（终审 Critical）：定位失败提示条必须**真的显示给用户**。
/// <para>
/// 之前的测试只断言 <c>LocateFailureText</c> 字符串被写入，看不到 XAML 的可见性绑定
/// 是否反了——实测反了：文案非空时整条 Collapsed，空串时常驻一条空黄条。
/// 这一组挂真实视图，断言 <c>Border.Visibility</c>。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class LocateFailureBannerVisibilityTests
{
    private static void RunSta(Action body)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try { LeakedApplicationReset.RunWithTokenResources(body); }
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
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static Signal Sig(string name)
        => new(name, StartBit: 0, Length: 8, Order: ByteOrder.LittleEndian,
               ValueType: PeakCan.HIL.Core.Dbc.ValueType.Unsigned, Factor: 1.0, Offset: 0.0,
               Min: 0, Max: 0, Unit: "", Receivers: Array.Empty<string>(),
               IsMultiplexor: false, IsMultiplexed: false, MultiplexValue: null);

    private static Message Msg(uint id, string name, params Signal[] signals)
        => new(id, name, Dlc: 8, Sender: "ECU1", Signals: signals,
               IsMultiplexed: false, MultiplexorSignalIndex: null);

    private static CanFrame Frame(uint id, byte value)
        => new(new CanId(id, FrameFormat.Standard), new[] { value }, FrameFlags.None,
               new ChannelId(0x51), Timestamp.FromMicroseconds(1_000_000UL));

    private static Border FindBanner(DependencyObject root) => FindBanner(root, "LocateFailureText");

    /// <summary>找视图顶部那条警告 Border（按绑定的属性名）。</summary>
    private static Border FindBanner(DependencyObject root, string path)
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node is Border b
                && System.Windows.Data.BindingOperations.GetBinding(b, Border.VisibilityProperty)
                    is { Path.Path: string p } && p == path)
            {
                return b;
            }
            for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); i++)
                queue.Enqueue(System.Windows.Media.VisualTreeHelper.GetChild(node, i));
        }
        throw new InvalidOperationException($"视图里找不到绑定 {path} 的提示条");
    }

    [Fact]
    public void Signal_View_Hides_The_Banner_When_There_Is_No_Failure()
    {
        RunSta(() =>
        {
            var vm = new SignalViewModel();
            vm.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed")));
            vm.DrainPendingForTest();

            var view = new SignalDataView { DataContext = vm };
            var window = new Window
            {
                Content = view, Width = 600, Height = 400,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                Left = -2000, Top = -2000,
            };
            window.Show();
            view.UpdateLayout();
            Pump();

            var banner = FindBanner(view);
            vm.LocateFailureText.Should().BeEmpty("先决条件：还没定位失败过");
            banner.Visibility.Should().Be(Visibility.Collapsed,
                "没有失败文案时不得常驻一条空提示条");
            window.Close();
        });
    }

    /// <summary>
    /// 2b（复审 Important）：源失效提示也必须有可见的 UI 消费者。
    /// 只写 VM 字符串不算——那正是 I3 犯过的错（文案写了，用户看不到）。
    /// </summary>
    [Fact]
    public void Signal_View_Shows_The_Stale_Banner_When_The_Source_Is_Gone()
    {
        RunSta(() =>
        {
            var vm = new SignalViewModel();
            vm.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed")));
            vm.DrainPendingForTest();

            var view = new SignalDataView { DataContext = vm };
            var window = new Window
            {
                Content = view, Width = 600, Height = 400,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                Left = -2000, Top = -2000,
            };
            window.Show();
            view.UpdateLayout();
            Pump();

            var staleBanner = FindBanner(view, "EvidenceStaleText");
            staleBanner.Visibility.Should().Be(Visibility.Collapsed, "先决条件：源有效时不显示");

            vm.EvidenceStaleText = "原数据源已断开，这条证据不再指向实时数据（仍保留，便于追查）";
            Pump();

            staleBanner.Visibility.Should().Be(Visibility.Visible,
                "源失效必须看得见——§6.4 要求视图层显示为失效样式");
            window.Close();
        });
    }

    [Fact]
    public void Signal_View_Shows_The_Banner_When_A_Locate_Fails()
    {
        RunSta(() =>
        {
            var vm = new SignalViewModel();
            vm.ApplyFrame(Frame(0x100, 1), Msg(0x100, "M1", Sig("Speed")));
            vm.DrainPendingForTest();

            var view = new SignalDataView { DataContext = vm };
            var window = new Window
            {
                Content = view, Width = 600, Height = 400,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                Left = -2000, Top = -2000,
            };
            window.Show();
            view.UpdateLayout();
            Pump();

            vm.LocateFailureText = "信号 M1.Speed 被搜索过滤掉，不在当前表格中";
            Pump();

            var banner = FindBanner(view);
            banner.Visibility.Should().Be(Visibility.Visible,
                "定位失败的原因必须真的显示给用户——这正是终审指出的 Critical");
            window.Close();
        });
    }

    [Fact]
    public void Trace_View_Shows_The_Banner_When_A_Locate_Fails()
    {
        RunSta(() =>
        {
            var vm = new TraceViewModel();
            vm.AppendBatchCore(new[]
            {
                new CanFrame(new CanId(0x100, FrameFormat.Standard), new byte[] { 0x01 },
                             FrameFlags.None, new ChannelId(0x51),
                             Timestamp.FromMicroseconds(1_000_000UL)),
            });

            var view = new TraceView { DataContext = vm };
            var window = new Window
            {
                Content = view, Width = 800, Height = 500,
                WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                Left = -2000, Top = -2000,
            };
            window.Show();
            view.UpdateLayout();
            Pump();

            var banner = FindBanner(view);
            banner.Visibility.Should().Be(Visibility.Collapsed, "先决条件：无失败时不显示");

            vm.LocateFailureText = "原帧已被 MaxRows 淘汰，不在 Trace 窗口中";
            Pump();

            banner.Visibility.Should().Be(Visibility.Visible, "失败原因必须可见");
            window.Close();
        });
    }
}
