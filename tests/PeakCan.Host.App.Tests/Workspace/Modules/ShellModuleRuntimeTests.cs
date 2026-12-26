using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Workspace.Modules;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.Core.Resources;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Modules;

public sealed class ShellModuleRuntimeTests
{
    private sealed class StubModule(string viewId) : IFeatureModule
    {
        public FeatureModuleMetadata DescribeMetadata(IServiceProvider services)
            => new("m", "m", [new ViewMetadata(viewId, viewId, "Main",
                ViewCapability.Offline, ViewInstancePolicy.Single, DefaultPlacement.Docked)],
                Array.Empty<MeasurementTaskDescriptor>(), Array.Empty<ResourceKind>());

        public FeatureModuleBinding Bind(FeatureModuleBindingContext context)
            => throw new NotSupportedException();
    }

    private static (ShellModuleMetadataCatalog Meta, FeatureModuleBindingContext Context) Setup(
        IServiceProvider sp, string viewId)
    {
        var meta = ShellModuleMetadataCatalog.Build([new StubModule(viewId)], sp);
        var context = new FeatureModuleBindingContext
        {
            Services = sp,
            Presenter = Substitute.For<IViewPresenter>(),
        };
        return (meta, context);
    }

    [Fact]
    public void Runtime_MissingViewFactory_Throws()
    {
        using var sp = new ServiceCollection().BuildServiceProvider();
        var (meta, context) = Setup(sp, "v1");
        var binding = new FeatureModuleBinding(
            new Dictionary<string, Func<string, ViewInstance>>(),
            Array.Empty<ShellCommandDescriptor>(),
            Array.Empty<ViewStateCodecBinding>(),
            Array.Empty<ViewClosePolicyBinding>());
        var act = () => ShellModuleRuntime.Build(meta, [binding], context);
        act.Should().Throw<InvalidOperationException>().WithMessage("*v1*");
    }

    [Fact]
    public void Runtime_Bind_DoesNotCreateViewOrTraceViewer()
    {
        using var sp = new ServiceCollection().BuildServiceProvider();
        var (meta, context) = Setup(sp, "v1");
        var created = 0;
        var binding = new FeatureModuleBinding(
            new Dictionary<string, Func<string, ViewInstance>>
            {
                ["v1"] = _ =>
                {
                    created++;
                    return new ViewInstance(new object(), new object());
                },
            },
            Array.Empty<ShellCommandDescriptor>(),
            Array.Empty<ViewStateCodecBinding>(),
            Array.Empty<ViewClosePolicyBinding>());
        _ = ShellModuleRuntime.Build(meta, [binding], context);
        created.Should().Be(0, "Bind 只存闭包，不物化视图");
    }
}
