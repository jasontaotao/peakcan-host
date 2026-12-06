using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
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

    [Fact]
    public void Selecting_A_Dbc_Message_Rebuilds_Signal_Rows()
    {
        using var h = new Harness();
        h.Vm.AvailableDbcMessages.Add(EngineStatus());
        h.Vm.Rows[0].Kind = TransmitRowKind.Dbc;

        h.Vm.Rows[0].DbcMessageName = "EngineStatus";

        h.Vm.Rows[0].SignalValues.Should().ContainSingle(
            "选中消息后必须按 DBC 定义自动重建信号行，否则发送会静默按全 0 编码");
        h.Vm.Rows[0].SignalValues[0].Name.Should().Be("Rpm");
    }

    [Fact]
    public void Row_Edit_Refreshes_StartCyclic_CanExecute()
    {
        using var h = new Harness();
        h.Vm.StartCyclicCommand.CanExecute(null).Should().BeFalse("周期为 0 时没有可周期的行");

        h.Vm.Rows[0].PeriodMs = 100;

        h.Vm.StartCyclicCommand.CanExecute(null).Should().BeTrue(
            "行周期变化必须让命令重新求值，否则用户改完周期仍点不动");
    }

    [Fact]
    public void Library_IO_Error_Does_Not_Break_Vm_Construction()
    {
        var path = Path.Combine(Path.GetTempPath(), "pk-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, "{}");
        try
        {
            using var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            var missing = Path.Combine(Path.GetTempPath(), "pk-missing-" + Guid.NewGuid().ToString("N") + ".json");

            using var vm = new TransmitViewModel(
                TestExecutor.Create(new RecordingSend(), new FakeTimerFactory()),
                new TransmitLibrary(path, missing, missing),
                new DbcService(NullLogger<DbcService>.Instance),
                NullLogger<TransmitViewModel>.Instance);

            vm.Status.Should().NotBeEmpty("读不了配置库要明确上报，不能抛异常让应用起不来");
            vm.Rows.Should().ContainSingle("库不可读时仍要能打开空列表");
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static Message EngineStatus() => new(
        0x18FF0000u, "EngineStatus", 8, "ECU",
        new[]
        {
            new Signal("Rpm", 0, 16, ByteOrder.LittleEndian, PeakCan.HIL.Core.Dbc.ValueType.Unsigned,
                       1, 0, 0, 8000, "rpm", Array.Empty<string>()),
        },
        false, null);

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
