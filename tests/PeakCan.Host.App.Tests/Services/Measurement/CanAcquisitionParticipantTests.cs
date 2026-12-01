using FluentAssertions;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.Infrastructure.Channel;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

public class CanAcquisitionParticipantTests
{
    [Fact]
    public async Task Stop_Closes_The_Gate_And_Reports_Residual()
    {
        var router = new ChannelRouter();
        var p = new CanAcquisitionParticipant(router);

        var outcome = await p.StopAsync(CancellationToken.None);

        router.IsAcquisitionOpen.Should().BeFalse("停止采集的本体就是关门");
        outcome.Status.Should().Be(StopStatus.PartiallyStopped,
            "硬件仍连接，不得报「已停止」");
        outcome.Detail.Should().NotBeNullOrEmpty("残余必须说清楚");
    }

    [Fact]
    public void Not_Connected_Is_Not_Active()
    {
        // 门默认开，但一根线都没连时帧根本不会到——不能宣称「采集中」。
        var router = new ChannelRouter();
        var p = new CanAcquisitionParticipant(router, hasConnectedChannel: () => false);

        p.IsActive.Should().BeFalse(
            "未连接时没有采集源，顶部不得显示「采集中」");
        p.HasResidualAfterStop.Should().BeFalse(
            "未连接时没有硬件在接收，不得报残余");
    }

    [Fact]
    public async Task Not_Connected_Stop_Reports_Stopped_Without_Residual()
    {
        var router = new ChannelRouter();
        var p = new CanAcquisitionParticipant(router, hasConnectedChannel: () => false);

        var outcome = await p.StopAsync(CancellationToken.None);

        outcome.Status.Should().Be(StopStatus.Stopped,
            "没有硬件连接就不存在残余，不得报「部分停止」");
        outcome.Detail.Should().BeNullOrEmpty(
            "不得说「硬件仍连接并接收」——那是假的");
    }

    [Fact]
    public void IsActive_Tracks_The_Gate()
    {
        var router = new ChannelRouter();
        var p = new CanAcquisitionParticipant(router);
        p.IsActive.Should().BeTrue("门默认开着");

        router.CloseAcquisition();
        p.IsActive.Should().BeFalse("门关后 Stop 无事可做，按钮不该还亮着");

        router.OpenAcquisition();
        p.IsActive.Should().BeTrue();
    }

    [Fact]
    public void ActiveChanged_Fires_When_The_Gate_Toggles()
    {
        var router = new ChannelRouter();
        var p = new CanAcquisitionParticipant(router);
        var raised = 0;
        p.ActiveChanged += (_, _) => raised++;

        router.CloseAcquisition();
        router.OpenAcquisition();

        raised.Should().Be(2, "参与者必须把门的翻转转发成 ActiveChanged，协调器才不用轮询");
    }

    [Fact]
    public async Task Start_Opens_The_Gate()
    {
        var router = new ChannelRouter();
        router.CloseAcquisition();
        var p = new CanAcquisitionParticipant(router);

        var outcome = await p.StartAsync(CancellationToken.None);

        router.IsAcquisitionOpen.Should().BeTrue("全局 Start 必须打开采集门（恢复触发点之一）");
        outcome!.Succeeded.Should().BeTrue();
    }
}
