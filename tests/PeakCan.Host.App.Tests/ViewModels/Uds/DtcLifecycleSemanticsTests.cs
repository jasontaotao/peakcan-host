using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

/// <summary>
/// DTC 面板生命周期方法的**语义**：关窗只取消、保留数据；上下文失效（断连/刷写）
/// 取消并清空。<b>接线在哪一层</b>（UdsWindow / AppShellViewModel 是否真的调到了这些
/// 方法）由 <c>AppShellViewModelUdsCloseTests</c> 与 <c>AppShellViewModelTests</c> 的接线用例负责。
/// </summary>
public sealed class DtcLifecycleSemanticsTests
{
    /// <summary>响应会等待闸门；取消令牌有效（用来模拟关窗/断连打断在途读取）。</summary>
    private sealed class SlowClient : UdsClient
    {
        public TaskCompletionSource<byte[]> Gate { get; private set; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>读取真正进入在途时完成；测试据此确认「取消发生在操作开始之后」。</summary>
        public TaskCompletionSource Started { get; private set; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Reset()
        {
            Gate = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            Started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public SlowClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public override async Task<byte[]> ReadDtcInformationAsync(
            byte subFunction, byte statusMask, CancellationToken ct = default)
        {
            Started.TrySetResult();
            return await Gate.Task.WaitAsync(ct);
        }
    }

    [Fact]
    public async Task Window_Close_Stops_Dtc_Work()
    {
        var client = new SlowClient();
        var vm = new DtcPanelViewModel(client);

        // 先铺底一行数据与 availability：否则无论晚到结果是否写入 Dtcs 都是空的，
        // 「关窗只取消、保留数据」这条断言会失去意义。
        client.Gate.SetResult([0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08]);
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.Dtcs.Should().ContainSingle();
        vm.AvailabilityMask.Should().Be(0xFF);

        client.Reset();
        var inflight = vm.ReadDtcsCommand.ExecuteAsync(null);
        await client.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.StopForWindowClose();          // 关窗语义：取消在途，但不丢弃已显示数据
        client.Gate.TrySetResult([0x02, 0x00, 0x02, 0x00, 0xCD, 0x09]);

        await inflight;

        vm.IsBusy.Should().BeFalse();
        // 关窗取消：晚到结果不写入，已显示数据仍在。
        vm.Dtcs.Should().ContainSingle().Which.Code.Should().Be(0x0100AB);
        vm.AvailabilityMask.Should().Be(0xFF);
    }

    [Fact]
    public async Task Connection_Change_Invalidates_Before_Disconnect_Completes()
    {
        var client = new SlowClient();
        var vm = new DtcPanelViewModel(client);
        client.Gate.SetResult([0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08]);
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.Dtcs.Should().ContainSingle();

        client.Reset();
        var inflight = vm.ReadDtcsCommand.ExecuteAsync(null);

        // 模拟 DisconnectAsync 的顺序：先失效，再拆连（拆连本身在本测试里不涉及）
        vm.InvalidateForConnectionChange();

        vm.Dtcs.Should().BeEmpty();
        client.Gate.SetResult([0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08]);
        await inflight;

        vm.Dtcs.Should().BeEmpty();
    }
}
