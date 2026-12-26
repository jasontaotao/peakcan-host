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
using PeakCan.Host.App.Tests.ViewModels.TraceViewerViewModelFlow;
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
    internal static void RunSta(Action body)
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
    internal static TraceViewerViewModel NewVm()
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

    /// <summary>
    /// Task 14：直接调用私有 <c>OnChartPlotLoaded</c>（不依赖真实 Loaded 消息）。
    /// 提升为 internal static，供其它视图测试文件复用，避免各处复制反射代码。
    /// </summary>
    internal static void InvokeLoaded(TraceViewerView view, ScottPlot.WPF.WpfPlot plot)
    {
        var loaded = typeof(TraceViewerView).GetMethod(
            "OnChartPlotLoaded", BindingFlags.NonPublic | BindingFlags.Instance)!;
        loaded.Invoke(view, new object[] { plot, new RoutedEventArgs(FrameworkElement.LoadedEvent) });
    }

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

    /// <summary>
    /// 迟到的 Loaded：VM Dispose 后 WPF 仍可能把已经排队的 Loaded 消息投递给 WpfPlot。
    /// 事件处理器必须自我早退，不能把 Plot / 完成回调重新登记到已脱离的视图上。
    /// 用反射直调私有处理器（不新增生产接缝），并先做一次正常调用作为正面对照。
    /// </summary>
    [Fact]
    public void Late_Loaded_After_Dispose_Does_Not_Reregister_Plot_Or_Completion()
    {
        RunSta(() =>
        {
            var vm = NewVm();
            var view = new TraceViewerView(vm);
            var source = new ProgressiveScatterSource();
            var series = new TraceChartSeries(
                "sig", "sig", "", new ScottPlot.Color(0, 120, 215), Plot: null,
                XValues: Array.Empty<double>(), YValues: Array.Empty<double>(),
                MinValue: 0, MaxValue: 1, IsFocused: false, IsCollapsed: false,
                Source: new TraceSource("src", "Src", "src.asc",
                    new ScottPlot.Color(), new ScottPlot.LineStyle()),
                Signal: new PeakCan.HIL.Core.Dbc.Signal(
                    "S", 0, 8, PeakCan.HIL.Core.Dbc.ByteOrder.LittleEndian,
                    PeakCan.HIL.Core.Dbc.ValueType.Unsigned, 1.0, 0.0, 0, 255,
                    "", Array.Empty<string>()),
                ProgressiveSource: source);
            var plot = new ScottPlot.WPF.WpfPlot { DataContext = series };

            // 正面对照：Dispose 之前的正常 Loaded 必须真的登记完成回调与 Plot。
            InvokeLoaded(view, plot);
            view.CompletedHandlerCountForTest.Should().Be(1,
                "正面对照：正常 Loaded 必须登记完成回调，否则后面的『不登记』断言是空转");
            vm.TryGetPlot(series.EffectiveKey, out _).Should().BeTrue(
                "正面对照：正常 Loaded 必须把 WpfPlot.Plot 注册给 VM");

            vm.Dispose();
            view.CompletedHandlerCountForTest.Should().Be(0, "VM Dispose 后视图必须清空登记");

            // 迟到的 Loaded（Dispose 之后才排到）：必须被 _disposed 守卫拦下。
            InvokeLoaded(view, plot);

            view.CompletedHandlerCountForTest.Should().Be(0,
                "Dispose 后的迟到 Loaded 不得重新登记完成回调");
            vm.TryGetPlot(series.EffectiveKey, out _).Should().BeFalse(
                "Dispose 后的迟到 Loaded 不得把已脱离的 WpfPlot.Plot 重新注册到 VM");
        });
    }

    /// <summary>
    /// Task 14：延迟 Apply——Loaded 时 Plot 已登记且已填充，保存的 viewport 必须
    /// 在此时应用到轴；重复 Loaded（浮动/重挂载）是幂等重放，不重建 series。
    /// </summary>
    [Fact]
    public void OnChartPlotLoaded_Applies_Pending_Viewport_Exactly_Once()
    {
        RunSta(() =>
        {
            var (vm, _, _) = ViewportFixture.New(
                ("src:a", "runtime-a", "EngineData", "0x100", "RPM"));
            var context = ViewportFixture.Context(("src:a", "runtime-a"));
            vm.RestoreViewports(
                ViewportFixture.State(
                    ("src:a", "EngineData", "0x100", "RPM", 2, 8, false, false)),
                context);
            var view = new TraceViewerView(vm);
            var series = vm.ChartViewModel.Series.Single();
            var plot = new ScottPlot.WPF.WpfPlot { DataContext = series };
            vm.ChartViewModel.PlotResolver = key => key == series.EffectiveKey
                ? plot.Plot : null;

            InvokeLoaded(view, plot);
            InvokeLoaded(view, plot); // 重复 Loaded 必须是幂等重放

            plot.Plot.Axes.Bottom.Min.Should().Be(2);
            plot.Plot.Axes.Bottom.Max.Should().Be(8);
            vm.AppliedViewportCountForTest.Should().Be(2,
                "每次 Loaded 都幂等重放同一保存轴，但不重建 series");
            vm.ChartViewModel.Series.Should().ContainSingle();
        });
    }
}
