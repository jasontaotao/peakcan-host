using System.IO;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Modules;
using PeakCan.Host.App.Workspace.Registry;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Services;
using PeakCan.HIL.Core;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Modules;

public sealed class ReplayFeatureModuleTests
{
    private static readonly ReplayFrame[] SampleFrames =
    {
        new(0.1, 0x100, 1, new byte[] { 0x01 }, FrameFlags.None, false, 0x51),
        new(0.2, 0x101, 1, new byte[] { 0x02 }, FrameFlags.None, false, 0x51),
    };

    private static (ReplayViewModel Vm, FeatureModuleBindingContext Context) NewReplayContext()
    {
        var svc = Substitute.For<IReplayService>();
        svc.Frames.Returns(SampleFrames);
        svc.CanIdFilter.Returns((IReadOnlySet<uint>?)null);
        svc.StartTimestamp.Returns((double?)null);
        svc.EndTimestamp.Returns((double?)null);
        svc.ActiveLoopRegion.Returns(((double Start, double End)?)null);
        var library = new TraceSessionLibrary(
            Path.Combine(Path.GetTempPath(), $"tmtrace-replay-module-{Guid.NewGuid():N}.tmtrace"),
            NullLogger<TraceSessionLibrary>.Instance);
        var recent = new RecentSessionsService(
            NullLogger<RecentSessionsService>.Instance,
            Path.Combine(Path.GetTempPath(), $"recent-replay-module-{Guid.NewGuid():N}.json"));
        var session = new ReplayOutputSession(new SendService(NullLogger<SendService>.Instance));
        var vm = new ReplayViewModel(
            svc, Substitute.For<IFileDialogService>(), Substitute.For<IAscContentHasher>(),
            Substitute.For<IAscLocator>(), library, recent, null, null, session);
        var services = new ServiceCollection().AddSingleton(vm).BuildServiceProvider();
        return (vm, new FeatureModuleBindingContext
        {
            Services = services,
            Presenter = Substitute.For<IViewPresenter>(),
        });
    }

    [Fact]
    public void ReplayModule_DeclaresViewAndClosePolicy()
    {
        var (_, context) = NewReplayContext();
        var module = new ReplayFeatureModule();
        var meta = module.DescribeMetadata(context.Services);
        meta.Views.Should().ContainSingle(v => v.ViewTypeId == "replay"
            && v.Capabilities == (ViewCapability.Offline | ViewCapability.Write)
            && v.DefaultPlacement == DefaultPlacement.Docked);
        meta.DefaultDataSourceKind.Should().Be(PeakCan.Host.Core.DataSources.DataSourceKind.Replay);
        meta.ResourceKinds.Should().Contain(PeakCan.Host.Core.Resources.ResourceKind.Log);

        var binding = module.Bind(context);
        var policy = binding.ClosePolicies.Single(c => c.ViewTypeId == "replay")
            .Resolve(new ViewCloseContext("replay", "replay", _ => false));
        policy.Should().Be(ViewClosePolicy.RemoveWithStopAndConfirm());
    }

    [Fact]
    public void ReplayShortcut_OnlyWhenReplayFocused()
    {
        var (vm, context) = NewReplayContext();
        vm.IsLoaded = true;
        var binding = new ReplayFeatureModule().Bind(context);
        var router = new ShellCommandRouter(binding.Commands);
        var focusedReplay = new ShellCommandContext("replay", "replay", "replay", null);
        var focusedOther = new ShellCommandContext("dbc", "dbc", "dbc", null);
        router.Resolve("replay.prev", focusedReplay).CanExecute.Should().BeTrue();
        router.Resolve("replay.prev", focusedOther).CanExecute.Should().BeFalse();
    }

    [Fact]
    public void CommandRouter_FocusedViewGate_UsesShellCommandContext()
    {
        var (vm, context) = NewReplayContext();
        vm.IsLoaded = true;
        var binding = new ReplayFeatureModule().Bind(context);
        var router = new ShellCommandRouter(binding.Commands);

        var focusedByType = new ShellCommandContext(null, "replay", null, null);
        var activeButNotFocused = new ShellCommandContext("replay", "trace", "replay", null);

        router.Resolve("replay.bookmark", focusedByType).CanExecute.Should().BeTrue();
        router.Resolve("replay.bookmark", activeButNotFocused).CanExecute.Should().BeFalse(
            "门控依据是观察焦点类型，而不是后台活动页实例");
    }

    [Fact]
    public void ReplayClose_RemainsRemoveWithStopAndConfirm()
    {
        var (_, context) = NewReplayContext();
        var binding = new ReplayFeatureModule().Bind(context);
        var policy = binding.ClosePolicies.Single(c => c.ViewTypeId == "replay")
            .Resolve(new ViewCloseContext("replay#1", "replay", _ => true));
        policy.Should().Be(ViewClosePolicy.RemoveWithStopAndConfirm());
    }

    [Fact]
    public void Gesture_NormalizedToSingleBinding_NoDoubleInvoke()
    {
        var a = new ShellCommandDescriptor(
            "a", "Ctrl+S", _ => new("a", "a", true), _ => Task.CompletedTask);
        var b = new ShellCommandDescriptor(
            "b", " ctrl + s ", _ => new("b", "b", true), _ => Task.CompletedTask);
        ShellCommandDescriptor[] commands = [a, b];
        var act = () => new ShellCommandRouter(commands);
        act.Should().Throw<InvalidOperationException>();
    }
}
