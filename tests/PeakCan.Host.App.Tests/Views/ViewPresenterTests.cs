using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AvalonDock;
using AvalonDock.Layout;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Docking;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.App.Workspace.Wpf;
using PeakCan.HIL.Core;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// 4e-3 子 spec §4.1.1：<see cref="IViewPresenter"/>。
/// <para>
/// 「让用户看见」是入口成功的一部分：<c>ai</c> 默认 Hidden，UDS 事务回跳依赖
/// 激活分析页。这里用真实 STA 壳钉住物化/激活，未知 ID 与工厂失败必须返回 false。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class ViewPresenterTests
{
    [Fact]
    public void AppShell_Implements_The_Presenter_Contract()
    {
        // 类型断言：组合根把 shell 回设给 UdsLogAnalysis.Presenter 的前提。
        typeof(AppShell).Should().Implement<IViewPresenter>();
    }

    [Fact]
    public void ActivateView_Raises_The_Activation_Intention()
    {
        var vm = AppShellViewModelTests.NewVm();
        var seen = new List<string>();
        vm.ViewActivatedForTest += seen.Add;

        vm.ActivateView("ai");

        seen.Should().ContainSingle().Which.Should().Be("ai",
            "事件只能在声明类内触发，公开方法必须是唯一合法转发点");
    }

    [Fact]
    public void TryPresent_Ai_Materializes_And_Activates_The_Hidden_View()
    {
        RunSta(() =>
        {
            var shell = NewShell();
            try
            {
                ShowShell(shell);

                var ok = ((IViewPresenter)shell).TryPresent("ai");

                ok.Should().BeTrue();
                DockedIds(shell).Should().Contain("ai",
                    "Hidden 视图必须被物化进停靠树——否则预填的内容没有落点");
                shell.DockHost!.ActiveViewInstanceId.Should().Be("ai",
                    "物化还不够，必须切到前台");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void TryPresent_UdsLogAnalysis_Activates_The_Docked_View()
    {
        RunSta(() =>
        {
            var shell = NewShell();
            try
            {
                ShowShell(shell);

                var ok = ((IViewPresenter)shell).TryPresent("uds.logAnalysis");

                ok.Should().BeTrue();
                shell.DockHost!.ActiveViewInstanceId.Should().Be("uds.logAnalysis",
                    "事务回跳必须让用户看到分析页，而不是只改后台选中");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void An_Unknown_View_Id_Returns_False()
    {
        RunSta(() =>
        {
            var shell = NewShell();
            try
            {
                ShowShell(shell);

                ((IViewPresenter)shell).TryPresent("no.such.view").Should().BeFalse();
            }
            finally
            {
                shell.Close();
            }
        });
    }

    [Fact]
    public void A_Failing_View_Factory_Returns_False_Instead_Of_Reporting_Success()
    {
        RunSta(() =>
        {
            var shell = NewShell();
            // 用测试目录把 ai 的工厂换成必失败：视图构造失败时
            // TryActivateMainView 会 catch 并写状态栏——调用方必须拿到 false。
            shell.TestViewRegistry = RegistryWithFailingAi();
            try
            {
                ShowShell(shell);

                ((IViewPresenter)shell).TryPresent("ai").Should().BeFalse(
                    "工厂失败时用户看不到视图，不能报成功");
            }
            finally
            {
                shell.Close();
            }
        });
    }

    // ---- STA 装配（与 AppShellDockShellTests 同款）----

    private static AppShell NewShell()
    {
        var vm = AppShellViewModelTests.NewVm(
            udsVm: AppShellViewModelTests.NewUdsVmWithLogAnalysisForTests());
        var domains = AppShellViewModelTests.DomainsOf(vm);
        var hub = new PeakCan.Host.App.Services.Trace.TraceInstanceHub();
        hub.Register(domains.Trace);
        var store = new LayoutStateStore(
            NullLogger<LayoutStateStore>.Instance,
            Path.Combine(Path.GetTempPath(), $"presenter-{Guid.NewGuid():N}.json"));
        var aiVm = AppShellViewModelTests.NewAiConversationVm();
        var traceFactory = new PeakCan.Host.App.Services.Trace.TraceInstanceFactory(
            new PeakCan.Host.Analysis.Dbc.DbcService(
                NullLogger<PeakCan.Host.Analysis.Dbc.DbcService>.Instance),
            secOcJoiner: null, hub, domains.Trace);
        return new AppShell
        {
            WindowStateStore = null,
            LayoutStateStore = store,
            DataContext = vm,
            DomainServices = domains,
            TraceInstanceHub = hub,
            AiConversationViewModel = aiVm,
            TraceInstanceFactory = traceFactory,
            TestViewRegistry = TestViewCatalog.Build(vm, traceFactory, aiVm, domains),
        };
    }

    private static void ShowShell(AppShell shell)
    {
        Application.Current!.MainWindow = shell;
        shell.Show();
        Pump();
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void RunSta(Action body)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            LeakedApplicationReset.RunWithTokenResources(body);
            return;
        }

        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try { LeakedApplicationReset.RunWithTokenResources(body); }
            catch (Exception ex) { caught = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30));
        LeakedApplicationReset.CleanupLeakedApplication();
        if (thread.IsAlive) throw new TimeoutException("STA thread did not complete within 30 s.");
        if (caught is not null) throw caught;
    }

    private static IReadOnlyList<string> DockedIds(AppShell shell)
        => shell.MainDock.Layout!.Descendents()
            .OfType<LayoutAnchorable>()
            .Select(a => a.ContentId!)
            .ToList();

    /// <summary>目录里 trace 正常、ai 的工厂必失败。</summary>
    private static WorkspaceViewRegistry RegistryWithFailingAi()
    {
        var registry = new WorkspaceViewRegistry();
        registry.Register(new ViewDescriptor(
            "trace", "追踪", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Online | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new Border(), new object()), MenuOrder: 10));
        registry.Register(new ViewDescriptor(
            "ai", "AI 分析", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Hidden,
            _ => throw new InvalidOperationException("AI 视图工厂失败"), MenuOrder: 90));
        return registry;
    }
}
