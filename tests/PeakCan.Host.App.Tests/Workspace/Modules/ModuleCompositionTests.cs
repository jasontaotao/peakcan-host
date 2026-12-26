using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Workspace.Modules;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.Core.Resources;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Modules;

[Collection(WpfAppTestCollection.Name)]
public sealed class ModuleCompositionTests
{
    private sealed class NeedsShellToBindModule : IFeatureModule
    {
        public FeatureModuleMetadata DescribeMetadata(IServiceProvider services)
            => new("needs-shell", "needs-shell",
                [new ViewMetadata("needs.shell", "x", "Main",
                    ViewCapability.Offline, ViewInstancePolicy.Single, DefaultPlacement.Docked)],
                Array.Empty<MeasurementTaskDescriptor>(), Array.Empty<ResourceKind>());

        public FeatureModuleBinding Bind(FeatureModuleBindingContext context)
        {
            _ = context.LegacyShell ?? throw new InvalidOperationException("shell required only at Bind");
            return new FeatureModuleBinding(
                new Dictionary<string, Func<string, ViewInstance>>(),
                Array.Empty<ShellCommandDescriptor>(),
                Array.Empty<ViewStateCodecBinding>(),
                Array.Empty<ViewClosePolicyBinding>());
        }
    }

    [Fact]
    public void Composition_ModuleMetadataDoesNotResolveShell_NoCircularDependency()
    {
        using var sp = new ServiceCollection().BuildServiceProvider();
        var metadata = ShellModuleMetadataCatalog.Build(
            [new NeedsShellToBindModule()], sp);
        metadata.Modules.Should().ContainSingle(m => m.ModuleId == "needs-shell");
    }

    [Fact]
    public void Composition_ProductionRoot_ResolvesCoordinatorBeforeShell()
    {
        using var host = new AppHostBuilder().Build();
        var metadata = host.Services.GetRequiredService<ShellModuleMetadataCatalog>();
        var coordinator = host.Services.GetRequiredService<GlobalMeasurementCoordinator>();
        metadata.Modules.Should().NotBeEmpty();
        coordinator.Should().NotBeNull("元数据阶段不依赖 AppShell，协调器可在 Shell 之前解析");
    }
}
