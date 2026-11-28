using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.Rows;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class DtcPanelConcurrencyTests
{
    /// <summary>
    /// ReadDtcInformationAsync 阻塞在可控 TCS 上并响应 ct，用来制造「在途」时序
    /// （取消会立即打断等待，因此测不到晚到成功路径）。
    /// </summary>
    private sealed class GatedClient : UdsClient
    {
        public TaskCompletionSource<byte[]> Gate { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ReadCalls { get; private set; }
        public CancellationToken LastToken { get; private set; }

        public GatedClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public void Reset()
        {
            Gate = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public override async Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
        {
            ReadCalls++;
            LastToken = ct;
            Started.TrySetResult();
            return await Gate.Task.WaitAsync(ct);
        }
    }

    /// <summary>
    /// 故意不理会 ct：模拟「响应已到、continuation 尚未运行」，让晚到响应真正到达成功路径，
    /// 从而钉住代际守卫本身（否则取消会先抛 OCE，守卫删掉测试也绿）。
    /// </summary>
    private sealed class StubbornClient : UdsClient
    {
        public TaskCompletionSource<byte[]> Gate { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ClearCalls { get; private set; }

        public StubbornClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public void Reset() => Gate = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
        {
            Started.TrySetResult();
            return await Gate.Task;      // 故意不理会 ct：晚到响应必须由代际守卫丢弃
        }

        public override Task ClearDiagnosticInformationAsync(uint groupOfDtc = 0xFFFFFF, CancellationToken ct = default)
        {
            ClearCalls++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task While_Busy_A_Second_Read_Returns_Immediately_Without_Changing_State_Or_Cancelling_The_First()
    {
        var client = new GatedClient();
        var vm = new DtcPanelViewModel(client);
        var existing = new DtcRow { Code = 0x999999, Status = 0x01, Description = "existing" };
        vm.Dtcs.Add(existing);

        var first = vm.ReadDtcsCommand.ExecuteAsync(null);
        await client.Started.Task;              // 第一次读取已占位并在途
        vm.IsBusy.Should().BeTrue();

        // 在途期间用户选中旧行：被拒绝的重入不得清掉它（ruling R22）。
        vm.SelectedEcuDtc = existing;
        var rowsBefore = vm.Dtcs.ToList();

        await vm.ReadDtcsCommand.ExecuteAsync(null);   // 直接重入：立即返回且不改状态

        client.ReadCalls.Should().Be(1);
        client.LastToken.IsCancellationRequested.Should().BeFalse();
        vm.SelectedEcuDtc.Should().BeSameAs(existing);
        vm.Dtcs.Should().Equal(rowsBefore);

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
        await client.Started.Task;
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
        await client.Started.Task;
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
        await client.Started.Task;
        vm.StopForWindowClose();
        await inflight;

        // FluentAssertions 的集合谓词是表达式树，"is" 模式匹配无法编译，改用等价比较。
        log.Should().NotContain(l => l.Level == "Error" || l.Level == "Warn");
    }

    [Fact]
    public async Task StopForWindowClose_Late_Response_Does_Not_Overwrite_Seeded_Row()
    {
        var client = new StubbornClient();
        var vm = new DtcPanelViewModel(client);
        var old = new DtcRow { Code = 0x0100AB, Status = 0x08, Description = "old" };
        vm.Dtcs.Add(old);
        vm.AvailabilityMask = 0xAB;

        var inflight = vm.ReadDtcsCommand.ExecuteAsync(null);
        await client.Started.Task;
        vm.StopForWindowClose();               // 只取消、保留数据

        client.Gate.SetResult([0x02, 0xAB, 0x02, 0x00, 0xCD, 0x04]);   // 晚到的新 DTC
        await inflight;

        // 关窗保留的是旧行；晚到响应即使进入了成功路径也不得替换它。
        vm.Dtcs.Should().ContainSingle().Which.Should().BeSameAs(old);
        vm.AvailabilityMask.Should().Be((byte)0xAB);
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task InvalidateForConnectionChange_Late_Response_Is_Discarded()
    {
        var client = new StubbornClient();
        var vm = new DtcPanelViewModel(client);

        var inflight = vm.ReadDtcsCommand.ExecuteAsync(null);
        await client.Started.Task;
        vm.InvalidateForConnectionChange();

        client.Gate.SetResult([0x02, 0xAB, 0x01, 0x00, 0xAB, 0x08]);   // 晚到响应
        await inflight;

        vm.Dtcs.Should().BeEmpty();
        vm.AvailabilityMask.Should().BeNull();
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task InvalidateForFlash_Late_Response_Is_Discarded()
    {
        var client = new StubbornClient();
        var vm = new DtcPanelViewModel(client);

        var inflight = vm.ReadDtcsCommand.ExecuteAsync(null);
        await client.Started.Task;
        vm.InvalidateForFlash();

        client.Gate.SetResult([0x02, 0xAB, 0x01, 0x00, 0xAB, 0x08]);   // 晚到响应
        await inflight;

        vm.Dtcs.Should().BeEmpty();
        vm.AvailabilityMask.Should().BeNull();
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task Busy_Rejects_A_Second_Clear()
    {
        var client = new StubbornClient();
        var vm = new DtcPanelViewModel(client);

        var inflight = vm.ReadDtcsCommand.ExecuteAsync(null);
        await client.Started.Task;

        await vm.ClearDtcsCommand.ExecuteAsync(null);   // 读取在途：清除必须被拒绝

        client.ClearCalls.Should().Be(0);
        vm.IsBusy.Should().BeTrue();

        client.Gate.SetResult([0x02, 0xFF]);
        await inflight;
        vm.IsBusy.Should().BeFalse();
    }
}
