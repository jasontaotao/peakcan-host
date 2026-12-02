using System;
using System.Threading;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.Views.Uds;
using Xunit;

namespace PeakCan.Host.App.Tests.Views.Uds;

/// <summary>
/// 视图的挂载/卸载语义。窗口时代这两件事挂在 <c>DataContextChanged</c> / <c>Unloaded</c>；
/// 视图化后改挂 <c>Loaded</c> / <c>Unloaded</c>，但**必须验证真的挂上了**——
/// 漏了的话表现是「重开视图后参数面板永远显示占位符」「日志每次重开多一份」。
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class UdsSessionViewLifecycleTests
{
    private static T OnSta<T>(Func<T> body)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return LeakedApplicationReset.RunWithTokenResources(body);

        T? result = default;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { result = LeakedApplicationReset.RunWithTokenResources(body); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30));
        LeakedApplicationReset.CleanupLeakedApplication();
        if (captured is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        return result!;
    }

    [Fact]
    public void Reopening_The_Session_View_Restarts_Polling()
    {
        OnSta(() =>
        {
            var view = new UdsSessionView();
            // 必须用带真实 DispatcherTimer 的 Params：默认装配的 CreateDisabled()
            // 没有 timer，IsPollingForTest 恒 false，任何轮询断言都会假绿/假红。
            var vm = AppShellViewModelTests.NewUdsVmWithRealParamsForTests();
            view.DataContext = vm;

            // 必须真的挂进可视树，WPF 才会派发 Loaded/Unloaded。
            // 这同时证明构造函数里的 `Loaded +=` / `Unloaded +=` 接上了——
            // 只调 internal 方法或反射方法名都会假绿（复审 Important-4）。
            var window = new System.Windows.Window { Content = view, Width = 400, Height = 300 };
            try
            {
                window.Show();
                vm.Params.IsPollingForTest.Should().BeTrue(
                    "挂载必须启动 2Hz 轮询，否则通信参数永远显示占位符");

                // 摘出可视树 → Unloaded。WPF 的 Unloaded 是异步派发的，
                // 必须 Pump 一次消息循环才会到达（同步断言会读到旧状态）。
                window.Content = null;
                Pump();
                vm.Params.IsPollingForTest.Should().BeFalse("卸载必须停轮询");

                // 重挂（切 tab 回来）：轮询必须重新起来。关闭再重开走的是新实例，
                // 走不到这条；切 tab 才是「同一实例 Loaded 再来一次」的真实场景。
                window.Content = view;
                Pump();
                vm.Params.IsPollingForTest.Should().BeTrue(
                    "重挂必须重新启动轮询，否则切回会话页后参数面板冻结");
            }
            finally
            {
                window.Content = null;
                window.Close();
            }
            return view;
        });
    }

    [Fact]
    public void Unloaded_Detaches_The_Log_Subscription()
    {
        OnSta(() =>
        {
            var view = new UdsSessionView();
            var vm = AppShellViewModelTests.NewVm().Uds;
            view.DataContext = vm;

            CountLogSubscribers(vm).Should().Be(1, "挂载后恰好一个订阅者");

            view.RaiseUnloadedForTest();

            CountLogSubscribers(vm).Should().Be(0,
                "卸载必须退订：视图已不在可视树里，还挂在单例集合上就是泄漏——"
                + "而且隐藏的旧视图会继续往已脱离的 RichTextBox 追加行");
            return vm.OutputLog.Count;
        });
    }

    [Fact]
    public void Reopening_The_Session_View_Keeps_Exactly_One_Subscription()
    {
        OnSta(() =>
        {
            var view = new UdsSessionView();
            var vm = AppShellViewModelTests.NewVm().Uds;
            view.DataContext = vm;

            // 卸载 → 重挂：若 Loaded 不先退订，每次重挂都会多订阅一次，
            // 一条日志会被追加 N 份。
            view.RaiseUnloadedForTest();
            view.RaiseLoadedForTest();

            CountLogSubscribers(vm).Should().Be(1,
                "重挂一次不得增加订阅数——否则日志会被重复追加");
            return vm.OutputLog.Count;
        });
    }

    /// <summary>把消息队列跑到空闲，让 WPF 派发 Loaded/Unloaded 这类异步路由事件。</summary>
    private static void Pump()
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.ApplicationIdle,
            new Action(() => frame.Continue = false));
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    [Fact]
    public void Remount_Backfills_At_Most_500_Log_Lines()
    {
        OnSta(() =>
        {
            var view = new UdsSessionView();
            var vm = AppShellViewModelTests.NewUdsVmWithRealParamsForTests();
            view.DataContext = vm;

            // 长会话：OutputLog 无上限，这里塞 1200 条。
            for (var i = 0; i < 1200; i++)
                vm.OutputLog.Add(new PeakCan.Host.App.ViewModels.Uds.UdsLogLine("00:00:00.000", "Info", $"line {i}"));

            view.RaiseLoadedForTest();

            // 回填路径必须和增量追加一样受 500 行上限约束，否则重开视图会
            // 一次创建上千个 Run 卡住 UI，且显示得比关闭前还多。
            CountLogInlines(view).Should().Be(500,
                "回填只能搬最后 500 行，否则长会话重开会卡住 UI");
            return vm;
        });
    }

    /// <summary>数 RichTextBox 里的行数（反射，测试专用）。</summary>
    private static int CountLogInlines(UdsSessionView view)
    {
        var box = (System.Windows.Controls.RichTextBox)view.FindName("LogBox");
        return box.Document.Blocks.OfType<System.Windows.Documents.Paragraph>()
            .Sum(p => p.Inlines.Count);
    }

    /// <summary>数 OutputLog 的 CollectionChanged 订阅者数量（反射，测试专用）。</summary>
    private static int CountLogSubscribers(object owner)
    {
        var collectionField = owner.GetType().GetProperty("OutputLog")!.GetValue(owner)!;
        var changedField = collectionField.GetType()
            .GetField("CollectionChanged", System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Instance);
        var handler = changedField?.GetValue(collectionField) as Delegate;
        return handler?.GetInvocationList().Length ?? 0;
    }
}
