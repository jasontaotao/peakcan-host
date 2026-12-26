using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Core;
using PeakCan.Host.Core.HIL.Analysis;
using PeakCan.Host.Core.HIL;
using PeakCan.Host.Core.HIL.Contracts;
using PeakCan.Host.Infrastructure.HIL.Reporting;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.HIL.Core.HIL;
using System.IO;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class HilViewModelTrialTests
{
    [Fact]
    public async Task Trial_PreviewResult_IsNotPresentedAsFullHandshake()
    {
        var source = new ConnectedChannelsSource();
        source.Publish([new HilViewModel.ConnectedChannel(0x51, BaudRate.CanFd1Mbps, true, "USB1", Substitute.For<ICanChannel>())]);
        var trialService = Substitute.For<ITrialRunService>();
        trialService.RunAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<TrialChannelContext>>(), Arg.Any<CancellationToken>())
            .Returns(new TrialRunResult(true,
                [new TrialDiagnostic("CRM", true, "Frame-stream preview: CRM → BRM (50ms)", [])],
                IsFullHandshakeCheck: false));

        var vm = new HilViewModel(
            Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance,
            Substitute.For<IFileDialogService>(), Substitute.For<IHilAnalysisService>(),
            Substitute.For<IHilReportService>(),
            connectedChannelsSource: source,
            trialRunService: trialService);
        var suitePath = Path.Combine(Path.GetTempPath(), $"trial-{Guid.NewGuid():N}.suite.json");
        await File.WriteAllTextAsync(suitePath, """{"name":"S","cases":[],"globalCaseFixtureKeys":[],"suiteFixtureKeys":[],"config":{}}""");
        vm.SuitePath = suitePath;
        vm.SelectedMode = HilMode.Hardware;
        vm.RefreshAvailableChannels();

        Assert.NotEmpty(vm.AvailableChannels);
        vm.TrialRunEnvironmentCommand.Execute(null);
        await vm.TrialRunEnvironmentCommand.ExecutionTask!;
        Assert.Contains("preview（无法完整判定）", vm.TrialRunStatus);
        Assert.Single(vm.TrialDiagnostics);
    }

    [Fact]
    public async Task Trial_UsesConfirmedDeviceInstances_AndBlocksSameHandleReplacement()
    {
        var source = new ConnectedChannelsSource();
        static HilViewModel.ConnectedChannel Port(ushort handle, string label)
        {
            var channel = Substitute.For<ICanChannel>();
            channel.IsConnected.Returns(true);
            return new(handle, BaudRate.Can500kbps, false, label, channel);
        }

        var a = Port(0x51, "USB1");
        var b = Port(0x52, "USB2");
        source.Publish([b, a]);
        var trial = Substitute.For<ITrialRunService>();
        IReadOnlyList<TrialChannelContext>? received = null;
        trial.RunAsync(Arg.Any<string>(), Arg.Do<IReadOnlyList<TrialChannelContext>>(c => received = c),
            Arg.Any<CancellationToken>()).Returns(new TrialRunResult(true, [], false));
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, """{"channels":[{"name":"A"},{"name":"B"}],"cases":[]}""");
            using var vm = new HilViewModel(Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance,
                Substitute.For<IFileDialogService>(), Substitute.For<IHilAnalysisService>(),
                Substitute.For<IHilReportService>(), connectedChannelsSource: source, trialRunService: trial)
                { SuitePath = path, SelectedMode = HilMode.Hardware };
            vm.RefreshAvailableChannels();
            Assert.False(vm.TrialRunEnvironmentCommand.CanExecute(null));
            await vm.TrialRunEnvironmentCommand.ExecuteAsync(null);
            Assert.Null(received);
            vm.ChannelBindings[0].SelectedHandle = "USB1";
            vm.ChannelBindings[1].SelectedHandle = "USB2";
            vm.ConfirmChannelBindingsCommand.Execute(null);
            source.Publish([a, b]);
            Assert.True(vm.TrialRunEnvironmentCommand.CanExecute(null));
            await vm.TrialRunEnvironmentCommand.ExecuteAsync(null);
            Assert.NotNull(received);
            Assert.Equal("A", received[0].LogicalName);
            Assert.Same(a.Channel, received[0].Channel);
            Assert.Same(b.Channel, received[1].Channel);

            received = null;
            source.Publish([a, Port(0x52, "USB2")]);
            Assert.False(vm.TrialRunEnvironmentCommand.CanExecute(null));
            await vm.TrialRunEnvironmentCommand.ExecuteAsync(null);
            Assert.Null(received);
            Assert.Contains("确认", vm.TrialRunStatus);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Trial_LostSingleBusSelection_DoesNotSilentlyUseAnotherPort()
    {
        var source = new ConnectedChannelsSource();
        var first = Substitute.For<ICanChannel>();
        var second = Substitute.For<ICanChannel>();
        first.IsConnected.Returns(true);
        second.IsConnected.Returns(true);
        var a = new HilViewModel.ConnectedChannel(0x51, BaudRate.Can500kbps, false, "USB1", first);
        source.Publish([a, new(0x52, BaudRate.Can125kbps, false, "USB2", second)]);
        var trial = Substitute.For<ITrialRunService>();
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, """{"channels":[{"name":"bus"}],"cases":[]}""");
            using var vm = new HilViewModel(Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance,
                Substitute.For<IFileDialogService>(), Substitute.For<IHilAnalysisService>(),
                Substitute.For<IHilReportService>(), connectedChannelsSource: source, trialRunService: trial)
                { SuitePath = path, SelectedMode = HilMode.Hardware, HardwareChannel = "USB2" };
            source.Publish([a]);
            vm.RefreshAvailableChannels();
            Assert.Empty(vm.HardwareChannel);
            Assert.False(vm.TrialRunEnvironmentCommand.CanExecute(null));
            await vm.TrialRunEnvironmentCommand.ExecuteAsync(null);
            await trial.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
            vm.HardwareChannel = "USB1";
            vm.RefreshAvailableChannels();
            Assert.Equal("USB1", vm.HardwareChannel);
            source.Publish([a with { Channel = Substitute.For<ICanChannel>() }]);
            Assert.Empty(vm.HardwareChannel);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Trial_OneDeclaredBus_UsesSelectedPhysicalPort()
    {
        var source = new ConnectedChannelsSource();
        var first = Substitute.For<ICanChannel>();
        var second = Substitute.For<ICanChannel>();
        first.IsConnected.Returns(true);
        second.IsConnected.Returns(true);
        source.Publish([new(0x51, BaudRate.Can500kbps, false, "USB1", first),
                        new(0x52, BaudRate.Can125kbps, false, "USB2", second)]);
        var trial = Substitute.For<ITrialRunService>();
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, """{"channels":[{"name":"bus"}],"cases":[]}""");
            using var vm = new HilViewModel(Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance,
                Substitute.For<IFileDialogService>(), Substitute.For<IHilAnalysisService>(),
                Substitute.For<IHilReportService>(), connectedChannelsSource: source, trialRunService: trial)
                { SuitePath = path, SelectedMode = HilMode.Hardware, HardwareChannel = "USB2" };
            trial.RunAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<TrialChannelContext>>(), Arg.Any<CancellationToken>())
                .Returns(new TrialRunResult(true, [], false));
            await vm.TrialRunEnvironmentCommand.ExecuteAsync(null);
            await trial.Received(1).RunAsync(path, Arg.Is<IReadOnlyList<TrialChannelContext>>(
                rows => rows.Count == 1 && rows[0].LogicalName == "bus" && rows[0].Channel == second),
                Arg.Any<CancellationToken>());
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void CanTrial_RequiresHardwareModeAndConnectedChannel()
    {
        var vm = new HilViewModel(
            Substitute.For<IHilRunnerService>(), NullLogger<HilViewModel>.Instance,
            Substitute.For<IFileDialogService>(), Substitute.For<IHilAnalysisService>(),
            Substitute.For<IHilReportService>());
        vm.SuitePath = @"C:\suite.json";
        Assert.False(vm.TrialRunEnvironmentCommand.CanExecute(null));
        vm.SelectedMode = HilMode.Hardware;
        Assert.False(vm.TrialRunEnvironmentCommand.CanExecute(null));
    }
}
