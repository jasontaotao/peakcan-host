using System.Threading;
using System.Windows;
using System.Windows.Controls;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Composition.Converters;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services.Nm;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Xcp;
using PeakCan.Host.App.Views;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 子 spec §10 的 4e-1 验收项：<b>两处宿主共享同一个 <see cref="AiConversationViewModel"/></b>。
/// <para>
/// 只有 TraceViewer 的 AI 页一个宿主时无法证明「共享」；必须有第二个宿主
/// （独立 <c>ai</c> 视图）同时存在，且两处拿到的是同一实例。
/// 这也是 D2 决策（抽出单例对话 VM）的核心价值——两份历史不共享就不算复用。
/// </para>
/// <para>
/// 物化视图工厂会构造 WPF UserControl，必须走 STA + Application 资源，
/// 因此整个类加入独占的 <see cref="WpfAppTestCollection"/>。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public class AiSharedConversationTests
{
    private static AiConversationViewModel NewAiVm()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new System.Collections.ObjectModel.ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new System.Collections.ObjectModel.ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var nm = new NmAnalysisService(new PeakCan.Host.App.Services.Trace.SessionSourcesAdapter(registry, session), dbc);
        var ctx = new TraceChatToolContext(session, registry, dbc, nm);
        return new AiConversationViewModel(ctx, ctx, NullLogger<AiConversationViewModel>.Instance);
    }

    private static WorkspaceViewRegistry BuildRegistry(AiConversationViewModel aiVm)
        => WorkspaceViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel()), aiVm: aiVm);

    [Fact]
    public void Ai_View_Factory_Returns_The_Injected_Singleton_Vm()
    {
        var aiVm = NewAiVm();
        var instance = RunSta(() =>
        {
            var registry = BuildRegistry(aiVm);
            registry.TryGet("ai", out var descriptor).Should().BeTrue();
            return descriptor!.Factory("ai");
        });

        instance.ViewModel.Should().BeSameAs(aiVm,
            "工厂必须复用注入的单例；每次 new 会让两处宿主各持一份对话历史");
    }

    [Fact]
    public void Ai_View_Creates_A_Distinct_Control_Instance()
    {
        var aiVm = NewAiVm();
        var (first, second) = RunSta(() =>
        {
            var registry = BuildRegistry(aiVm);
            registry.TryGet("ai", out var descriptor);
            return (descriptor!.Factory("ai"), descriptor.Factory("ai"));
        });

        first.ViewModel.Should().BeSameAs(second.ViewModel, "对话共享");
        first.View.Should().NotBeSameAs(second.View,
            "WPF 一个控件不能同时挂两棵视觉树——每次物化都要新的控件实例");
        first.View.Should().BeOfType<AiChatView>();
    }

    [Fact]
    public void TraceViewer_Panel_And_Ai_View_Share_The_Same_Conversation()
    {
        // TraceViewer 的 AI 页 DataContext = 注入的 aiVm；
        // ai 视图的 DataContext 也是同一个。两处发送消息应进同一个集合。
        var aiVm = NewAiVm();
        // DataContext 是 DispatcherObject 属性，只能在拥有它的线程读。
        var isShared = RunSta(() =>
        {
            var registry = BuildRegistry(aiVm);
            registry.TryGet("ai", out var descriptor);
            var view = descriptor!.Factory("ai").View;
            return ReferenceEquals(((FrameworkElement)view).DataContext, aiVm);
        });

        isShared.Should().BeTrue("ai 视图与 TraceViewer 的 AI 页必须绑同一个对话 VM");
    }

    [Fact]
    public void Ai_Vm_Is_Singleton_By_Construction_Not_By_Cache()
    {
        // 单例身份由 DI 保证；这里钉住「工厂闭包捕获的必须是注入的那个实例」，
        // 而不是工厂内部 GetRequiredService 或 new。
        var aiVm = NewAiVm();
        var vm = RunSta(() =>
        {
            var registry = BuildRegistry(aiVm);
            registry.TryGet("ai", out var descriptor);
            return descriptor!.Factory("ai").ViewModel;
        });

        vm.Should().BeSameAs(aiVm);
    }

    private static T RunSta<T>(Func<T> body)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return RunWithResources(body);

        T? result = default;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { result = RunWithResources(body); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30));
        LeakedApplicationReset.CleanupLeakedApplication();
        if (thread.IsAlive)
            throw new TimeoutException("STA thread did not complete within 30 s — likely a WPF dispatcher deadlock");
        if (captured is not null) throw captured;
        return result!;
    }

    private static T RunWithResources<T>(Func<T> body)
        => LeakedApplicationReset.RunWithTokenResources(() =>
        {
            // ChatPanel 的 XAML 引用 App.xaml 里的转换器，测试进程里没有，
            // 不补会 XamlParseException（不是业务断言失败）。
            Application.Current.Resources["NullToVisibilityConverter"] = new NullToVisibilityConverter();
            Application.Current.Resources["BoolToVis"] = new System.Windows.Controls.BooleanToVisibilityConverter();
            Application.Current.Resources["InverseBool"] = new InverseBooleanConverter();
            return body();
        });
}
