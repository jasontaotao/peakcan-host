using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Services.Transmit;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Tests.Composition;

[Collection(WpfAppTestCollection.Name)]
public sealed class TransmitWiringTests
{
    [Fact]
    public void Transmit_Vm_And_Executor_Are_Singletons()
    {
        using var host = new AppHostBuilder().Build();
        var sp = host.Services;

        sp.GetRequiredService<TransmitViewModel>()
            .Should().BeSameAs(sp.GetRequiredService<TransmitViewModel>());
        sp.GetRequiredService<TransmitExecutor>()
            .Should().BeSameAs(sp.GetRequiredService<TransmitExecutor>());
    }

    [Fact]
    public void Shell_Exposes_The_Same_Transmit_Vm()
    {
        using var host = new AppHostBuilder().Build();
        var sp = host.Services;

        sp.GetRequiredService<ShellDomainViewModels>().Transmit
            .Should().BeSameAs(sp.GetRequiredService<TransmitViewModel>(),
                "壳编排领域集合与右栏必须复用同一个 VM 单例");
    }

    [Fact]
    public void Measurement_Participants_Contain_Single_Transmit_Participant()
    {
        using var host = new AppHostBuilder().Build();
        var coordinator = host.Services.GetRequiredService<GlobalMeasurementCoordinator>();

        var ids = coordinator.Participants.Select(p => p.ParticipantId).ToArray();
        ids.Should().Contain("send.transmit");
        ids.Should().NotContain("send.multiframe");
    }
}
