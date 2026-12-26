using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Workspace.Modules;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.Core.Resources;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Modules;

public sealed class ShellModuleMetadataCatalogTests
{
    private sealed class FakeModule : IFeatureModule
    {
        private readonly string _id;
        private readonly ViewMetadata[] _views;

        public FakeModule(string id, params ViewMetadata[] views)
        {
            _id = id;
            _views = views;
        }

        public FeatureModuleMetadata DescribeMetadata(IServiceProvider services)
            => new(_id, _id, _views, Array.Empty<MeasurementTaskDescriptor>(),
                   Array.Empty<ResourceKind>());

        public FeatureModuleBinding Bind(FeatureModuleBindingContext context)
            => throw new NotSupportedException();
    }

    private static ViewMetadata View(string id, int order = 10)
        => new(id, id, "Main", ViewCapability.Offline | ViewCapability.ReadOnly,
               ViewInstancePolicy.Single, DefaultPlacement.Docked, order, "离线分析");

    [Fact]
    public void MetadataCatalog_DuplicateViewTypeId_Throws()
    {
        using var sp = new ServiceCollection().BuildServiceProvider();
        IFeatureModule[] modules =
        [
            new FakeModule("a", View("same")),
            new FakeModule("b", View("same")),
        ];
        var act = () => ShellModuleMetadataCatalog.Build(modules, sp);
        act.Should().Throw<InvalidOperationException>().WithMessage("*same*");
    }

    [Fact]
    public void MetadataCatalog_DuplicateModuleId_Throws()
    {
        using var sp = new ServiceCollection().BuildServiceProvider();
        IFeatureModule[] modules =
        [
            new FakeModule("a", View("v1")),
            new FakeModule("a", View("v2")),
        ];
        var act = () => ShellModuleMetadataCatalog.Build(modules, sp);
        act.Should().Throw<InvalidOperationException>().WithMessage("*module*a*");
    }
}
