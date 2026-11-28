using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class DtcPanelConcurrencyTests
{
    /// <summary>ReadDtcInformationAsync 阻塞在可控 TCS 上，用来制造「在途」与「晚到」两种时序。</summary>
    private sealed class GatedClient : UdsClient
    {
        public TaskCompletionSource<byte[]> Gate { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ReadCalls { get; private set; }
        public CancellationToken LastToken { get; private set; }

        public GatedClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public void Reset() => Gate = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
        {
            ReadCalls++;
            LastToken = ct;
            return await Gate.Task.WaitAsync(ct);
        }
    }

    [Fact]
    public async Task While_Busy_A_Second_Read_Returns_Immediately_Without_Cancelling_The_First()
    {
        var client = new GatedClient();
        var vm = new DtcPanelViewModel(client);

        var first = vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.IsBusy.Should().BeTrue();

        await vm.ReadDtcsCommand.ExecuteAsync(null);   // 直接重入：立即返回

        client.ReadCalls.Should().Be(1);
        client.LastToken.IsCancellationRequested.Should().BeFalse();

        client.Gate.SetResult([0x02, 0xFF]);
        await first;
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task Cancel_On_Connection_Change_Clears_Data_And_Ignores_Late_Response()
    {
        var client = new GatedClient();
        var vm = new DtcPanelViewModel(client);
        vm.InvalidateForConnectionChange();   // 先放一台「旧 ECU」的数据进来
        client.Gate.SetResult([0x02, 0xAB, 0x01, 0x00, 0xAB, 0x08]);
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.Dtcs.Should().ContainSingle();

        client.Reset();
        var inflight = vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.InvalidateForConnectionChange();     // 断连：清空 + 取消

        vm.Dtcs.Should().BeEmpty();
        vm.AvailabilityMask.Should().BeNull();

        client.Gate.SetResult([0x02, 0xAB, 0x01, 0x00, 0xAB, 0x08]);   // 晚到响应
        await inflight;

        vm.Dtcs.Should().BeEmpty();            // 旧代际不得写回
        vm.AvailabilityMask.Should().BeNull();
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task Window_Close_Cancels_But_Keeps_Data()
    {
        var client = new GatedClient();
        var vm = new DtcPanelViewModel(client);
        client.Gate.SetResult([0x02, 0xAB, 0x01, 0x00, 0xAB, 0x08]);
        await vm.ReadDtcsCommand.ExecuteAsync(null);

        client.Reset();
        var inflight = vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.StopForWindowClose();
        client.Gate.SetResult([0x02, 0xAB]);

        await inflight;

        vm.Dtcs.Should().ContainSingle();      // 关窗保留
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task Cancellation_Is_Not_Logged_As_Error()
    {
        var client = new GatedClient();
        var vm = new DtcPanelViewModel(client);
        var log = new System.Collections.ObjectModel.ObservableCollection<UdsLogLine>();
        vm.AttachLog(log);

        var inflight = vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.StopForWindowClose();
        await inflight;

        // FluentAssertions 的集合谓词是表达式树，"is" 模式匹配无法编译，改用等价比较。
        log.Should().NotContain(l => l.Level == "Error" || l.Level == "Warn");
    }
}
