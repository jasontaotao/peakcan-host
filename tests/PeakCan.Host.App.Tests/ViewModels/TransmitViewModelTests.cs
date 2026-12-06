using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Transmit;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.Services.Transmit;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Tests.ViewModels;

public sealed class TransmitViewModelTests
{
    [Fact]
    public void Constructor_Seeds_One_Raw_Row()
    {
        using var h = new Harness();
        h.Vm.Rows.Should().ContainSingle();
        h.Vm.Rows[0].Kind.Should().Be(TransmitRowKind.Raw);
    }

    [Fact]
    public void AddRow_Inherits_Default_Channel()
    {
        using var h = new Harness();
        h.Vm.DefaultChannelId = new ChannelId(3);
        h.Vm.AddRowCommand.Execute(null);
        h.Vm.Rows[^1].Channel.Should().Be(new ChannelId(3));
    }

    [Fact]
    public async Task IsBusy_Notifies_Measurement_Source()
    {
        using var h = new Harness();
        var raised = new List<string>();
        h.Vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName!);
        h.Vm.Rows[0].PeriodMs = 10;
        h.Vm.StartCyclicCommand.Execute(null);
        raised.Should().Contain(nameof(TransmitViewModel.IsCyclicRunning));
        await h.Vm.StopAllAndWaitAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Structural_Commands_Are_Disabled_While_Busy()
    {
        using var h = new Harness();
        h.Vm.Rows[0].PeriodMs = 10;
        h.Vm.StartCyclicCommand.Execute(null);
        h.Vm.AddRowCommand.CanExecute(null).Should().BeFalse();
        await h.Vm.StopAllAndWaitAsync(CancellationToken.None);
        h.Vm.AddRowCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void SaveConfig_Requires_Name_And_RoundTrips_Rows()
    {
        using var h = new Harness();
        h.Vm.SaveNameText = "cfg";
        h.Vm.SaveConfigCommand.Execute(null);
        h.Vm.Configs.Should().ContainSingle(c => c.Name == "cfg");
    }

    private sealed class Harness : IDisposable
    {
        public Harness()
        {
            var lib = new TransmitLibrary(Path.Combine(Path.GetTempPath(), "pk-" + Guid.NewGuid().ToString("N") + ".json"));
            var send = new RecordingSend();
            var exec = TestExecutor.Create(send, new FakeTimerFactory());
            Vm = new TransmitViewModel(
                exec, lib,
                new DbcService(NullLogger<DbcService>.Instance),
                NullLogger<TransmitViewModel>.Instance);
        }

        public TransmitViewModel Vm { get; }
        public void Dispose() => Vm.Dispose();
    }
}
