using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// Task 3 复审 Important：视图的完成回调登记必须与当前 DataContext 一致。
/// <para>
/// 生产路径目前只会「创建视图时绑定一次 VM」或「VM Dispose 后清空」，不会把
/// DataContext 从 VM A 直接换成 VM B。但代码显式实现了换绑分支，就必须把
/// 该分支做完整：旧 VM 未 Dispose 时其 source 仍持有完成回调闭包（钉住旧
/// plot 与视图），换绑时必须清空登记。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class TraceViewerViewLifecycleTests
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
        thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue(
            "STA 线程 30 秒内未完成，疑似 WPF dispatcher 死锁");
        if (caught is not null) throw caught;
    }

    /// <summary>构造真实 VM；TraceViewerViewModel 是 sealed，不能用 NSubstitute 替身。</summary>
    private static TraceViewerViewModel NewVm()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        return new TraceViewerViewModel(
            session, registry, dbc, NullLogger<TraceViewerViewModel>.Instance,
            new TraceSessionLibrary(
                Path.Combine(Path.GetTempPath(), $"tv-lifecycle-{Guid.NewGuid():N}.tmtrace"),
                NullLogger<TraceSessionLibrary>.Instance));
    }

    /// <summary>
    /// 完成回调登记表是私有字段；用测试侧反射注入一个登记项，避免为了造
    /// 真实渐进填充而依赖 WebView2/ScottPlot 渲染。
    /// </summary>
    private static ChartCompletionRegistry RegistryOf(TraceViewerView view)
        => (ChartCompletionRegistry)typeof(TraceViewerView)
            .GetField("_completedHandlers", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(view)!;

    [Fact]
    public void Rebind_To_New_Vm_Clears_Completion_Registry_And_Stops_Old_Source()
    {
        RunSta(() =>
        {
            using var vmA = NewVm();
            using var vmB = NewVm();
            var view = new TraceViewerView(vmA);

            var oldSource = new ProgressiveScatterSource();
            var oldHandlerFired = 0;
            RegistryOf(view).Attach("sig", oldSource, _ => oldHandlerFired++);
            view.CompletedHandlerCountForTest.Should().Be(1);

            view.DataContext = vmB;

            view.CompletedHandlerCountForTest.Should().Be(0,
                "换绑 VM 后旧 VM 的完成回调不得继续登记在视图上");
            oldSource.MarkCompleted();
            oldHandlerFired.Should().Be(0,
                "旧 source 完成后不得再执行旧 handler、触碰已脱离的 WpfPlot");
        });
    }

    [Fact]
    public void Dispose_Then_Null_DataContext_Does_Not_Revive_Disposed_Guard()
    {
        RunSta(() =>
        {
            var vm = NewVm();
            var view = new TraceViewerView(vm);

            vm.Dispose();
            view.CompletedHandlerCountForTest.Should().Be(0, "VM Dispose 后登记表必须清空");

            // VM 先 Dispose、再把 DataContext 置 null：不得把 _disposed 复位，
            // 否则已排队的拟合回调会重新开始触碰已脱离的图表。
            view.DataContext = null;

            Action? queued = null;
            view.UiDispatchForTest = action =>
            {
                queued = action;
                return Task.CompletedTask;
            };
            var ran = false;
            view.QueueGuardedActionForTest(() => ran = true);

            queued.Should().NotBeNull("守卫路径应把动作排入测试调度");
            queued!();
            ran.Should().BeFalse("Dispose 后把 DataContext 置 null 不得复活回调守卫");
        });
    }
}
