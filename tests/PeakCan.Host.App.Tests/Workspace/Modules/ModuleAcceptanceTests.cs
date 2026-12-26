using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Workspace.Layout;
using PeakCan.Host.App.Workspace.Modules;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.Core.Resources;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Modules;

public sealed class ModuleAcceptanceTests
{
    private sealed class AcceptanceFakeModule : IFeatureModule
    {
        public FeatureModuleMetadata DescribeMetadata(IServiceProvider services)
            => new(
                "fake",
                "Fake",
                [
                    new ViewMetadata(
                        "fake.view",
                        "Fake",
                        "Main",
                        ViewCapability.Offline,
                        ViewInstancePolicy.Single,
                        DefaultPlacement.Docked,
                        MenuOrder: 1,
                        MenuGroup: "离线分析"),
                ],
                [
                    new MeasurementTaskDescriptor("fake", "fake.task", _ =>
                    {
                        var participant = Substitute.For<IMeasurementParticipant>();
                        participant.ParticipantId.Returns("fake.task");
                        return participant;
                    }),
                ],
                Array.Empty<ResourceKind>());

        public FeatureModuleBinding Bind(FeatureModuleBindingContext context)
            => new(
                new Dictionary<string, Func<string, ViewInstance>>
                {
                    ["fake.view"] = _ => new ViewInstance(new object(), new object()),
                },
                [
                    new ShellCommandDescriptor(
                        "fake.run",
                        "Ctrl+F",
                        _ => new ShellCommandResolution("fake.view", "运行", true),
                        _ => Task.CompletedTask),
                ],
                [new ViewStateCodecBinding("fake.view", Substitute.For<IWorkspaceViewStateCodec>())],
                [new ViewClosePolicyBinding("fake.view", _ => ViewClosePolicy.Hide())]);
    }

    [Fact]
    public void FakeModule_RegisteredOnce_AppearsInCatalogMenuShortcutCodecCloseAndTasks()
    {
        var codecRegistry = new WorkspaceViewStateCodecRegistry();
        using var provider = new ServiceCollection()
            .AddSingleton(codecRegistry)
            .BuildServiceProvider();
        var module = new AcceptanceFakeModule();
        var metadata = ShellModuleMetadataCatalog.Build([module], provider);
        var context = new FeatureModuleBindingContext
        {
            Services = provider,
            Presenter = Substitute.For<IViewPresenter>(),
        };
        var runtime = ShellModuleRuntime.Build(metadata, [module.Bind(context)], context);

        runtime.Views.All.Should().ContainSingle(v => v.ViewTypeId == "fake.view");
        runtime.Views.MenuGroups().SelectMany(g => g.Views)
            .Should().Contain(v => v.ViewTypeId == "fake.view");
        runtime.Commands.Should().Contain(c => c.CommandId == "fake.run");
        runtime.ClosePolicies.Should().ContainKey("fake.view");
        metadata.MeasurementTasks.Should().ContainSingle(t => t.TaskId == "fake.task");
        codecRegistry.TryGet("fake.view", out var codec).Should().BeTrue();
        codec.Should().NotBeNull();
    }
}
