using System.Collections.ObjectModel;
using System.Windows;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.ChatTools;
using PeakCan.Host.App.Services.Nm;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Views;
using PeakCan.Host.Core.Replay;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

/// <summary>
/// 子 spec §10 的真双宿主验收：TraceViewer 窗口与独立 <c>ai</c> 视图必须共享
/// **同一个** <see cref="AiConversationViewModel"/> 实例，且窗口是工具上下文的宿主。
/// <para>
/// <b>为什么单独有这条</b>：<see cref="AiSharedConversationTests"/> 只验证「目录工厂
/// 返回注入的实例」——那只能证明工厂没瞎 new，不能证明窗口侧真的接上了。窗口构造
/// 时若不 Attach、或 ChatPanelContent 用了另一个 VM，两份历史就悄悄分叉，而所有
/// 单宿主测试依然全绿。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public class AiDualHostTests
{
    private sealed record Fixture(
        AiConversationViewModel AiVm,
        TraceChatToolContext ToolContext,
        ITraceSessionService Session,
        ITraceSessionRegistry Registry,
        DbcService Dbc);

    private static Fixture Build()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(Array.Empty<TraceSource>());
        var dbc = Substitute.For<DbcService>(NullLogger<DbcService>.Instance);
        var nm = new NmAnalysisService(new PeakCan.Host.App.Services.Trace.SessionSourcesAdapter(registry, session), dbc);
        var ctx = new TraceChatToolContext(session, registry, dbc, nm);
        var ai = new AiConversationViewModel(ctx, ctx, NullLogger<AiConversationViewModel>.Instance);
        return new Fixture(ai, ctx, session, registry, dbc);
    }

    private static TraceViewerViewModel NewTraceViewer(Fixture f)
        => new(f.Session, f.Registry, f.Dbc, NullLogger<TraceViewerViewModel>.Instance,
            new TraceSessionLibrary(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"dualhost-{Guid.NewGuid():N}.tmtrace"),
                NullLogger<TraceSessionLibrary>.Instance),
            aiConversation: f.AiVm,
            chatToolContext: f.ToolContext);

    [Fact]
    public void TraceViewer_Registers_Itself_As_The_Tool_Host()
    {
        var f = Build();

        var viewer = RunSta(() => NewTraceViewer(f));

        f.ToolContext.CurrentTraceViewHost.Should().BeSameAs(viewer,
            "窗口创建时必须 Attach；否则工具层永远降级为无宿主");
    }

    [Fact]
    public void TraceViewer_Dispose_Detaches_The_Host()
    {
        var f = Build();
        var viewer = RunSta(() => NewTraceViewer(f));

        RunSta(() => { viewer.Dispose(); return 0; });

        f.ToolContext.CurrentTraceViewHost.Should().BeNull(
            "关窗必须注销宿主，否则工具层继续往已关闭的窗口写图表");
    }

    [Fact]
    public void TraceViewer_Stale_Dispose_Does_Not_Clear_The_New_Host()
    {
        var f = Build();
        var a = RunSta(() => NewTraceViewer(f));
        var b = RunSta(() => NewTraceViewer(f));
        f.ToolContext.CurrentTraceViewHost.Should().BeSameAs(b);

        RunSta(() => { a.Dispose(); return 0; });

        f.ToolContext.CurrentTraceViewHost.Should().BeSameAs(b,
            "DetachTraceViewHost 必须用 ReferenceEquals 判据，不能被旧实例抹掉新宿主");
    }

    [Fact]
    public void TraceViewer_Chat_Panel_Binds_The_Shared_Conversation_Vm()
    {
        var f = Build();
        var viewer = RunSta(() => NewTraceViewer(f));

        // ChatPanelContent 是 DispatcherObject，只能在 STA 线程读。
        var boundVm = RunSta(() => (object?)viewer.ChatPanelContent!.DataContext);

        boundVm.Should().BeSameAs(f.AiVm,
            "窗口的 AI 页必须绑单例对话 VM；绑窗口自己就是两份历史");
    }

    [Fact]
    public void Ai_View_And_TraceViewer_Chat_Panel_Share_The_Same_Conversation()
    {
        var f = Build();
        var viewer = RunSta(() => NewTraceViewer(f));

        var (windowVm, viewVm, windowPanel, aiPanel) = RunSta(() =>
        {
            var windowPanel = viewer.ChatPanelContent!;
            var aiView = new AiChatView { DataContext = f.AiVm };
            return (windowPanel.DataContext, ((FrameworkElement)aiView).DataContext,
                    windowPanel, aiView);
        });

        windowVm.Should().BeSameAs(viewVm, "两处宿主必须绑同一个对话 VM");
        windowPanel.Should().NotBeSameAs(aiPanel,
            "WPF 一个控件不能同时挂两棵视觉树——两处必须是不同控件实例");
    }

    [Fact]
    public void Sending_From_The_Ai_View_Is_Visible_In_The_TraceViewer_Panel()
    {
        // 端到端：两处宿主共用一个 ChatMessages 集合。
        // 关键不是「往集合里加一条」（那测的是 ObservableCollection 自己），
        // 而是**窗口面板实际绑定的那份集合**就是 ai 视图发消息的那份。
        var f = Build();
        var viewer = RunSta(() => NewTraceViewer(f));

        RunSta(() =>
        {
            // 从窗口侧面板的 DataContext 出发，拿到它真正绑定的 VM，
            // 再通过那条路径发一条消息。
            var panelVm = (AiConversationViewModel)viewer.ChatPanelContent!.DataContext!;
            panelVm.ChatMessages.Add(new ChatMessageViewModel("user", "来自 ai 视图的提问"));
            return 0;
        });

        f.AiVm.ChatMessages.Should().ContainSingle("窗口面板绑的就是这个集合");
        f.AiVm.HasMessages.Should().BeTrue();
    }

    [Fact]
    public void Chat_Panel_Resolves_Its_Resources_At_Runtime()
    {
        // 构建成功不代表资源能解析：XAML 里的 StaticResource 找不到会在
        // 运行时抛 XamlParseException，而编译期完全不报。这里真物化一次面板，
        // 覆盖新加的 NullToVis / NotEmptyToVis。
        var f = Build();

        var resolved = RunSta(() =>
        {
            var panel = new TraceViewerViewChatPanel { DataContext = f.AiVm };
            return (panel.Resources.Contains("NullToVis"),
                    panel.Resources.Contains("NotEmptyToVis"),
                    panel.Resources.Contains("BoolToVis"));
        });

        resolved.Item1.Should().BeTrue("ErrorMessage 的可见性依赖 NullToVis");
        resolved.Item2.Should().BeTrue("StatusMessage 的可见性依赖 NotEmptyToVis");
        resolved.Item3.Should().BeTrue("激活 Key 徽标依赖 BoolToVis");
    }

    [Fact]
    public void Send_Button_Switches_To_Busy_State_While_Generating()
    {
        // IsChatBusy 的 DataTrigger 是纯 XAML 行为，反射与编译都测不到。
        // 真跑一次模板应用，读按钮的 Content / IsEnabled。
        var f = Build();

        var (idleContent, idleEnabled, busyContent, busyEnabled) = RunSta(() =>
        {
            var panel = new TraceViewerViewChatPanel { DataContext = f.AiVm };
            // 让模板与绑定真正生效：挂进一个已加载的窗口。
            var window = new Window { Content = panel, Width = 400, Height = 600 };
            window.Show();
            try
            {
                // 空输入时 CanSendChat 为 false（按钮本来就该禁用），
                // 先填一句再观察空闲态。
                f.AiVm.ChatInput = "测试问题";
                panel.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);

                var button = FindSendButton(panel)!;
                var idle = ((string?)button.Content, button.IsEnabled);

                f.AiVm.IsChatBusy = true;
                panel.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Loaded);
                var busy = ((string?)button.Content, button.IsEnabled);

                return (idle.Item1, idle.Item2, busy.Item1, busy.Item2);
            }
            finally
            {
                // 断言在 RunSta 外面，但取值为空会在这里抛 NRE——
                // 窗口必须无条件关闭，否则泄漏到后续测试。
                f.AiVm.IsChatBusy = false;
                window.Close();
            }
        });

        idleContent.Should().Be("发送");
        idleEnabled.Should().BeTrue();
        busyContent.Should().Be("生成中…", "发送中必须给出可见反馈，否则用户重复点击");
        busyEnabled.Should().BeFalse("生成中禁止重复发送");
    }

    private static System.Windows.Controls.Button? FindSendButton(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is System.Windows.Controls.Button { Content: "发送" } b) return b;
            if (child is DependencyObject d && FindSendButton(d) is { } found) return found;
        }
        return null;
    }

    private static T RunSta<T>(Func<T> body)
    {
        if (System.Threading.Thread.CurrentThread.GetApartmentState()
            == System.Threading.ApartmentState.STA)
            return LeakedApplicationReset.RunWithTokenResources(body);

        T? result = default;
        Exception? captured = null;
        var thread = new System.Threading.Thread(() =>
        {
            try { result = LeakedApplicationReset.RunWithTokenResources(body); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30));
        LeakedApplicationReset.CleanupLeakedApplication();
        if (thread.IsAlive)
            throw new TimeoutException("STA thread did not complete within 30 s");
        if (captured is not null) throw captured;
        return result!;
    }
}
