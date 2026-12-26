using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Services.Scripting;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Bench;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.App.ViewModels.Xcp;
using PeakCan.Host.Infrastructure.Channel;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

[Collection(WpfAppTestCollection.Name)]
public sealed class MeasurementParticipantCharacterizationTests
{
    private static readonly string[] ExpectedIds =
    {
        "send.transmit",
        "bench.cyclic",
        "script",
        "hil.run",
        "hil.trial",
        "uds.testerpresent",
        "uds.flash",
        "replay",
        "xcp.acquisition",
        "acquisition.can",
        "record",
    };

    private static readonly string[] Layer1Ids =
    {
        "send.transmit",
        "bench.cyclic",
        "script",
        "hil.run",
        "hil.trial",
        "uds.testerpresent",
        "uds.flash",
    };

    private static readonly string[] StopOnlyIds =
    {
        "send.transmit",
        "bench.cyclic",
        "script",
        "hil.run",
        "hil.trial",
        "uds.testerpresent",
        "uds.flash",
        "replay",
    };

    private static IReadOnlyList<IMeasurementParticipant> BuildParticipants(IServiceProvider sp)
    {
        var deps = new MeasurementParticipantDependencies(
            sp.GetRequiredService<ChannelRouter>(),
            sp.GetRequiredService<RecordService>(),
            sp.GetRequiredService<RecordViewModel>(),
            sp.GetRequiredService<XcpAcquisitionPanelViewModel>(),
            sp.GetRequiredService<ReplayViewModel>(),
            sp.GetRequiredService<BenchPanelViewModel>(),
            sp.GetRequiredService<TransmitViewModel>(),
            sp.GetRequiredService<ScriptEngine>(),
            sp.GetRequiredService<ScriptViewModel>(),
            sp.GetRequiredService<HilViewModel>(),
            sp.GetRequiredService<SessionPanelViewModel>(),
            sp.GetRequiredService<FlashPanelViewModel>());
        return MeasurementParticipantFactory.Build(deps);
    }

    [Fact]
    public void Factory_Produces_Eleven_Participants_With_Expected_Ids()
    {
        using var host = new AppHostBuilder().Build();
        var participants = BuildParticipants(host.Services);

        participants.Select(p => p.ParticipantId).Should().BeEquivalentTo(ExpectedIds);
    }

    [Fact]
    public void StopOrder_Groups_Match_Spec_Layers()
    {
        using var host = new AppHostBuilder().Build();
        var participants = BuildParticipants(host.Services);

        participants.Where(p => p.StopOrder == 1).Select(p => p.ParticipantId)
            .Should().BeEquivalentTo(Layer1Ids);
        participants.Single(p => p.ParticipantId == "replay").StopOrder.Should().Be(2);
        participants.Single(p => p.ParticipantId == "xcp.acquisition").StopOrder.Should().Be(3);
        participants.Single(p => p.ParticipantId == "acquisition.can").StopOrder.Should().Be(4);
        participants.Single(p => p.ParticipantId == "record").StopOrder.Should().Be(5);
    }

    [Fact]
    public async Task StopOnly_Participants_Start_Returns_Null()
    {
        using var host = new AppHostBuilder().Build();
        var participants = BuildParticipants(host.Services);

        foreach (var id in StopOnlyIds)
        {
            var participant = participants.Single(p => p.ParticipantId == id);
            (await participant.StartAsync(CancellationToken.None)).Should().BeNull(
                $"{id} 只参与全局停止，不参与全局启动");
        }
    }
}
