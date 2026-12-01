using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.J1939;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Bench;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.App.ViewModels.Xcp;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Infrastructure.Channel;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

/// <summary>
/// 参与者清单守卫。
/// <para>
/// 清单漏一项 = 那个领域在全局 Stop 时被漏掉，用户以为停了其实还在跑。
/// 没有异常、没有日志。所以清单本身要有一条测试钉住。
/// </para>
/// <para>
/// 直接调 <see cref="MeasurementParticipantFactory.Build"/>，不经 DI 解析协调器——
/// 协调器的 DI 注册是 Task 12 的事。依赖从真实宿主解析：属性名/方法名写错就是编译错，
/// 与生产接线使用同一批类型，不引入替身漂移。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public class MeasurementParticipantFactoryTests
{
    [Fact]
    public void Participant_List_Covers_Every_Domain_The_Spec_Names()
    {
        using var host = new AppHostBuilder().Build();
        var coordinator = BuildCoordinator(host.Services);

        var ids = coordinator.Participants.Select(p => p.ParticipantId).ToArray();

        ids.Should().BeEquivalentTo(
        [
            "acquisition.can",
            "record",
            "xcp.acquisition",
            "replay",
            "bench.cyclic",
            "send.cyclic",
            "send.cyclic.dbc",
            "send.cyclic.j1939",
            "send.multiframe",
            "script",
            "hil.run",
            "hil.trial",
            "uds.testerpresent",
            "uds.flash",
        ], "总 spec §6.3 列出的每一个可停领域都必须有参与者（子 spec §11.4 清单）");
    }

    [Fact]
    public void Stop_Order_Follows_The_Spec_Dag()
    {
        using var host = new AppHostBuilder().Build();
        var coordinator = BuildCoordinator(host.Services);

        int OrderOf(string id) => coordinator.Participants.Single(p => p.ParticipantId == id).StopOrder;

        // 总 spec §6.3：先停写类 → 回放 → XCP 采集 → CAN 采集门 → 记录。
        OrderOf("send.cyclic").Should().BeLessThan(OrderOf("replay"));
        OrderOf("hil.run").Should().BeLessThan(OrderOf("replay"));
        OrderOf("uds.flash").Should().BeLessThan(OrderOf("replay"));
        OrderOf("replay").Should().BeLessThan(OrderOf("xcp.acquisition"));
        OrderOf("xcp.acquisition").Should().BeLessThan(OrderOf("acquisition.can"));
        OrderOf("acquisition.can").Should().BeLessThan(OrderOf("record"),
            "记录最后停，避免文件尾部异常");
    }

    [Fact]
    public void Flash_Participant_Requires_Confirmation()
    {
        using var host = new AppHostBuilder().Build();
        var coordinator = BuildCoordinator(host.Services);

        var flash = coordinator.Participants.Single(p => p.ParticipantId == "uds.flash");

        flash.StopConfirmation.Should().NotBeNullOrEmpty(
            "刷写不得被粗暴中断，必须先提示（总 spec §6.3）");
        flash.HasResidualAfterStop.Should().BeFalse();
    }

    [Fact]
    public async Task Cyclic_Send_Participant_Stop_Actually_Stops_The_Service()
    {
        // 这条存在的理由：其余测试都只断言参与者的静态属性（StopConfirmation / StopOrder），
        // 把 stop lambda 整段删掉仍然全绿。这里执行真实的 StopAsync，
        // 断言它确实把底层服务停了——删掉 lambda 里的 CyclicSend.Stop() 就会红。
        using var host = new AppHostBuilder().Build();
        var coordinator = BuildCoordinator(host.Services);
        var cyclic = host.Services.GetRequiredService<CyclicSendService>();

        var p = coordinator.Participants.Single(x => x.ParticipantId == "send.cyclic");

        // 直接驱动底层服务进入运行态（不需要真连接：Start 只起定时器）。
        cyclic.Start(
            new PeakCan.HIL.Core.CanFrame(
                new PeakCan.HIL.Core.CanId(0x123, PeakCan.HIL.Core.FrameFormat.Standard),
                new byte[] { 0x01 }, PeakCan.HIL.Core.FrameFlags.None,
                new PeakCan.HIL.Core.ChannelId(0x51),
                PeakCan.HIL.Core.Timestamp.FromMicroseconds(1)),
            TimeSpan.FromSeconds(10));
        cyclic.IsRunning.Should().BeTrue("前置条件：周期发送已在跑");

        var outcome = await p.StopAsync(CancellationToken.None);

        cyclic.IsRunning.Should().BeFalse(
            "参与者的 stop lambda 必须真的调 CyclicSend.Stop()，否则全局 Stop 停不住周期发送");
        outcome.Status.Should().Be(StopStatus.Stopped);
    }

    [Fact]
    public void TesterPresent_Participant_Carries_The_Session_Warning()
    {
        // §6.3：停 TesterPresent 必须提示 ECU 可能退出非默认会话。
        // 删掉 stopConfirmation 这条就红。
        using var host = new AppHostBuilder().Build();
        var coordinator = BuildCoordinator(host.Services);

        var tp = coordinator.Participants.Single(p => p.ParticipantId == "uds.testerpresent");

        tp.StopConfirmation.Should().Contain("会话",
            "不提示的话用户不知道停保活会让 ECU 退出非默认会话");
    }

    /// <summary>
    /// 按生产接线的同一套依赖构造协调器。顺序与 <see cref="MeasurementParticipantDependencies"/>
    /// 的声明顺序一致；漏解一个依赖就是编译错或 DI 异常，不会静默。
    /// </summary>
    private static GlobalMeasurementCoordinator BuildCoordinator(IServiceProvider sp)
    {
        var deps = new MeasurementParticipantDependencies(
            sp.GetRequiredService<ChannelRouter>(),
            sp.GetRequiredService<RecordService>(),
            sp.GetRequiredService<RecordViewModel>(),
            sp.GetRequiredService<XcpAcquisitionPanelViewModel>(),
            sp.GetRequiredService<IReplayService>(),
            sp.GetRequiredService<ReplayViewModel>(),
            sp.GetRequiredService<BenchPanelViewModel>(),
            sp.GetRequiredService<CyclicSendService>(),
            sp.GetRequiredService<SendViewModel>(),
            sp.GetRequiredService<CyclicDbcSendService>(),
            sp.GetRequiredService<DbcSendViewModel>(),
            sp.GetRequiredService<J1939CyclicSendService>(),
            sp.GetRequiredService<MultiFrameSendViewModel>(),
            sp.GetRequiredService<ScriptEngine>(),
            sp.GetRequiredService<ScriptViewModel>(),
            sp.GetRequiredService<HilViewModel>(),
            sp.GetRequiredService<SessionPanelViewModel>(),
            sp.GetRequiredService<FlashPanelViewModel>());

        return new GlobalMeasurementCoordinator(MeasurementParticipantFactory.Build(deps), null, null);
    }
}
