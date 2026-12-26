using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Workspace.Modules;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

public sealed class MeasurementTaskDeclarationTests
{
    private static IMeasurementParticipant Stub(
        string id,
        int stopOrder = 1,
        Task<StartOutcome?>? start = null)
    {
        var participant = Substitute.For<IMeasurementParticipant>();
        participant.ParticipantId.Returns(id);
        participant.StopOrder.Returns(stopOrder);
        participant.IsActive.Returns(false);
        participant.StartAsync(Arg.Any<CancellationToken>())
            .Returns(start ?? Task.FromResult<StartOutcome?>(null));
        return participant;
    }

    [Fact]
    public void ModuleMeasurementTasks_MultiplePerModule_AllRegistered()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var u1 = Stub("uds.testerpresent");
        var u2 = Stub("uds.flash");
        MeasurementTaskDescriptor[] tasks =
        [
            new("uds", "uds.testerpresent", _ => u1),
            new("uds", "uds.flash", _ => u2),
        ];
        var participants = MeasurementParticipantFactory.Merge(
            Array.Empty<IMeasurementParticipant>(), tasks, provider);
        participants.Should().Contain([u1, u2]);
    }

    [Fact]
    public void ModuleMeasurementTask_TaskIdMismatch_Throws()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var participant = Stub("actual.id");
        MeasurementTaskDescriptor[] tasks = [new("m", "declared.id", _ => participant)];
        var act = () => MeasurementParticipantFactory.Merge(
            Array.Empty<IMeasurementParticipant>(), tasks, provider);
        act.Should().Throw<InvalidOperationException>().WithMessage("*declared.id*actual.id*");
    }

    [Fact]
    public async Task ModuleMeasurementTask_StopOnlyTask_NotStartedByGlobalStart()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var stopOnly = Stub("stop.only", start: Task.FromResult<StartOutcome?>(null));
        MeasurementTaskDescriptor[] tasks = [new("m", "stop.only", _ => stopOnly)];
        var merged = MeasurementParticipantFactory.Merge(
            Array.Empty<IMeasurementParticipant>(), tasks, provider);
        var coordinator = new GlobalMeasurementCoordinator(merged, prompt: null, ownerProvider: null);

        var report = await coordinator.StartAsync(CancellationToken.None);

        await stopOnly.Received(1).StartAsync(Arg.Any<CancellationToken>());
        report.Outcomes.Should().NotContain(o => o.ParticipantId == "stop.only");
    }

    [Fact]
    public void ModuleMeasurementTask_DuplicateId_Throws()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var first = Stub("dup");
        var second = Stub("dup");
        MeasurementTaskDescriptor[] tasks =
        [
            new("a", "dup", _ => first),
            new("b", "dup", _ => second),
        ];
        var act = () => MeasurementParticipantFactory.Merge(
            Array.Empty<IMeasurementParticipant>(), tasks, provider);
        act.Should().Throw<InvalidOperationException>().WithMessage("*dup*");
    }

    [Fact]
    public void MigratedModules_DeclareTheirMeasurementTasks()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();

        new ReplayFeatureModule().DescribeMetadata(provider).MeasurementTasks
            .Should().ContainSingle(t => t.TaskId == "replay");
        new ScriptFeatureModule().DescribeMetadata(provider).MeasurementTasks
            .Should().ContainSingle(t => t.TaskId == "script");
        new UdsFeatureModule().DescribeMetadata(provider).MeasurementTasks
            .Select(t => t.TaskId).Should().BeEquivalentTo(["uds.testerpresent", "uds.flash"]);
    }
}
