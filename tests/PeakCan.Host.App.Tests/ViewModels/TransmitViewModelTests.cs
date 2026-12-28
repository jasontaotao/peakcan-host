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
    public async Task SendSelected_Twice_Shows_Cumulative_Feedback()
    {
        using var h = new Harness();
        h.Vm.Rows[0].Channel = new ChannelId(0x51);

        await h.Vm.SendSelectedCommand.ExecuteAsync(null);
        await h.Vm.SendSelectedCommand.ExecuteAsync(null);

        h.Vm.Status.Should().Contain("本次发送操作");
        h.Vm.Status.Should().Contain("未确认 1 帧");
        h.Vm.Status.Should().Contain("配置循环 1/1");
        h.Vm.Status.Should().Contain("通道 0x51");
        h.Vm.Status.Should().NotContain("成功",
            "驱动接受请求不等于总线上已经 ACK");
        h.Vm.Status.Should().NotContain("轮次");
        h.Vm.CumulativeSendStatus.Should().Contain("累计 2 次发送操作");
        h.Vm.CumulativeSendStatus.Should().Contain("未确认 2 帧");
        h.Vm.CumulativeSendStatus.Should().NotContain("第 2 次");
        h.Vm.Rows[0].LastStatus.Should().StartWith("未确认 ");
    }

    [Fact]
    public async Task Failed_Send_Distinguishes_Current_Frames_From_Cumulative_Operations()
    {
        using var h = new Harness(new FaultAfterSubmitSend());
        h.Vm.Rows[0].Channel = new ChannelId(0x51);

        await h.Vm.SendSelectedCommand.ExecuteAsync(null);

        h.Vm.Status.Should().Contain("本次发送操作");
        h.Vm.Status.Should().Contain("失败 1 帧");
        h.Vm.Status.Should().Contain("配置循环 1/1");
        h.Vm.CumulativeSendStatus.Should().Contain("累计 1 次发送操作");
        h.Vm.CumulativeSendStatus.Should().Contain("失败 1 帧");
        h.Vm.CumulativeSendStatus.Should().NotContain("轮次");
    }

    [Fact]
    public async Task Configured_Iterations_Are_Frames_Within_One_Send_Operation()
    {
        using var h = new Harness(new FaultAfterSubmitSend());
        h.Vm.Rows[0].Channel = new ChannelId(0x51);
        h.Vm.Iterations = 2;

        await h.Vm.SendSelectedCommand.ExecuteAsync(null);

        h.Vm.Status.Should().Contain("失败 2 帧");
        h.Vm.Status.Should().Contain("配置循环 2/2");
        h.Vm.CumulativeSendStatus.Should().Contain("累计 1 次发送操作");
        h.Vm.CumulativeSendStatus.Should().Contain("失败 2 帧");
    }

    [Fact]
    public async Task SendSelected_With_Controller_Echo_Shows_Link_Confirmation()
    {
        using var h = new Harness(new ConfirmedSend());
        h.Vm.Rows[0].Channel = new ChannelId(0x51);

        await h.Vm.SendSelectedCommand.ExecuteAsync(null);

        h.Vm.Status.Should().Contain("链路确认 1");
        h.Vm.Status.Should().Contain("未确认 0");
        h.Vm.Rows[0].LastStatus.Should().StartWith("链路确认 ");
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
    public void Config_Commands_Are_Disabled_Without_A_Selected_Config()
    {
        using var h = new Harness();
        h.Vm.LoadConfigCommand.CanExecute(null).Should().BeFalse(
            "没选中配置时按钮可点但只会静默无反应");
        h.Vm.DeleteConfigCommand.CanExecute(null).Should().BeFalse();

        h.Vm.SaveNameText = "cfg";
        h.Vm.SaveConfigCommand.Execute(null);
        h.Vm.SelectedConfig = h.Vm.Configs[0];

        h.Vm.LoadConfigCommand.CanExecute(null).Should().BeTrue();
        h.Vm.DeleteConfigCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void SaveConfig_Is_Disabled_Until_A_Name_Is_Entered()
    {
        using var h = new Harness();
        h.Vm.SaveConfigCommand.CanExecute(null).Should().BeFalse(
            "名称为空时按钮可点但只会在状态栏报错，不如直接禁用");

        h.Vm.SaveNameText = "cfg";
        h.Vm.SaveConfigCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void Config_RoundTrip_Keeps_Signal_Values_And_Drops_Tp_Channel()
    {
        using var h = new Harness();
        h.Vm.AvailableDbcMessages.Add(EngineStatus());

        var dbcRow = h.Vm.Rows[0];
        dbcRow.Kind = TransmitRowKind.Dbc;
        dbcRow.DbcMessageName = "EngineStatus";
        dbcRow.SignalValues[0].Value = 1234;

        h.Vm.AddRowCommand.Execute(null);
        var tpRow = h.Vm.Rows[^1];
        tpRow.Kind = TransmitRowKind.J1939;
        tpRow.TpMode = PeakCan.HIL.Core.J1939.TpMode.Bam;
        tpRow.Channel = new ChannelId(5); // 旧配置/手工残留的通道

        h.Vm.SaveNameText = "cfg";
        h.Vm.SaveConfigCommand.Execute(null);
        h.Vm.SelectedConfig = h.Vm.Configs[0];
        h.Vm.LoadConfigCommand.Execute(null);

        var loadedDbc = h.Vm.Rows.Single(r => r.Kind == TransmitRowKind.Dbc);
        loadedDbc.SignalValues.Single().Value.Should().Be(1234, "信号值必须原样还原");
        loadedDbc.SignalValues.Single().Signal.Should().NotBeNull(
            "加载配置后要按 DBC 补回信号元数据，否则类型列和位宽信息全空");

        var loadedTp = h.Vm.Rows.Single(r => r.Kind == TransmitRowKind.J1939);
        loadedTp.Channel.Should().BeNull("TP 行走活动通道，不允许持久化行通道");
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
        public Harness(SendService? send = null)
        {
            var lib = new TransmitLibrary(Path.Combine(Path.GetTempPath(), "pk-" + Guid.NewGuid().ToString("N") + ".json"));
            var actualSend = send ?? new RecordingSend();
            var exec = TestExecutor.Create(actualSend, new FakeTimerFactory());
            Vm = new TransmitViewModel(
                exec, lib,
                new DbcService(NullLogger<DbcService>.Instance),
                NullLogger<TransmitViewModel>.Instance);
        }

        public TransmitViewModel Vm { get; }
        public void Dispose() => Vm.Dispose();
    }
}
