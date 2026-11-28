using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

/// <summary>
/// Task 7: a successful DTC clear must re-read the list with the mask snapshotted
/// at clear start, keep the "cleared" verdict when only the refresh fails, and
/// leave all state untouched when the clear itself fails.
/// </summary>
public sealed class DtcClearRereadTests
{
    private sealed class ScriptedClient : UdsClient
    {
        public byte[] ReadResponse { get; set; } = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08];
        public Exception? ReadException { get; set; }
        public Exception? ClearException { get; set; }
        public List<byte> Masks { get; } = new();
        public int ReadCalls => Masks.Count;

        public ScriptedClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public override Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
        {
            Masks.Add(statusMask);
            if (ReadException is not null) throw ReadException;
            return Task.FromResult(ReadResponse);
        }

        public override Task ClearDiagnosticInformationAsync(uint groupOfDtc = 0xFFFFFF, CancellationToken ct = default)
        {
            if (ClearException is not null) throw ClearException;
            return Task.CompletedTask;
        }

        // 详情读取测试需要一次成功的快照结果；返回固定合法响应（DTC 0x0100AB, 记录 0x01）。
        public override Task<DtcSnapshotResult> ReadDtcSnapshotAsync(uint dtc, byte recordNumber, CancellationToken ct = default)
            => Task.FromResult(DtcRecordParser.ParseSnapshot(
                [0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00], dtc, recordNumber));
    }

    /// <summary>
    /// 清除挂起在可控 TCS 上：用来在清除在途期间改掩码 / 失效代际，
    /// 证明「掩码快照」和「代际守卫」不是靠同步完成假绿。
    /// </summary>
    private sealed class GatedClearClient : UdsClient
    {
        public byte[] ReadResponse { get; set; } = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08];
        public TaskCompletionSource ClearGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ClearStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReadGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<byte> Masks { get; } = new();

        public GatedClearClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public override async Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
        {
            Masks.Add(statusMask);
            // 首次读取（Masks.Count == 1）立即返回；之后的读取（清除后的重读）挂起在 TCS 上，
            // 用来观察「重读仍在同一个 busy 作用域内」。
            if (Masks.Count > 1)
            {
                ReadStarted.TrySetResult();
                // 尊重取消：断连/关窗会取消 ct，让在途重读以 OperationCanceledException 收尾。
                await ReadGate.Task.WaitAsync(ct);
            }
            return ReadResponse;
        }

        // 故意不理会 ct：让「晚到的清除成功」真正抵达成功路径，从而钉住代际守卫本身。
        public override async Task ClearDiagnosticInformationAsync(uint groupOfDtc = 0xFFFFFF, CancellationToken ct = default)
        {
            ClearStarted.TrySetResult();
            await ClearGate.Task;
        }
    }

    [Fact]
    public async Task Clear_Success_Rereads_With_The_Same_Mask()
    {
        var client = new ScriptedClient();
        var vm = new DtcPanelViewModel(client) { MaskText = "08" };
        await vm.ReadDtcsCommand.ExecuteAsync(null);

        client.ReadResponse = [0x02, 0x01];        // 清除后 ECU 无故障
        await vm.ClearDtcsCommand.ExecuteAsync(null);

        client.Masks.Should().Equal((byte)0x08, (byte)0x08);
        vm.Dtcs.Should().BeEmpty();
        vm.AvailabilityMask.Should().Be(0x01);
        vm.ClearStatusText.Should().Be("已清除");
    }

    [Fact]
    public async Task Clear_Success_But_Reread_Failure_Keeps_Cleared_State_And_Says_Refresh_Failed()
    {
        var client = new ScriptedClient();
        var vm = new DtcPanelViewModel(client);
        await vm.ReadDtcsCommand.ExecuteAsync(null);

        client.ReadException = new UdsTimeoutException("no response");
        await vm.ClearDtcsCommand.ExecuteAsync(null);

        vm.Dtcs.Should().BeEmpty();
        vm.AvailabilityMask.Should().BeNull();
        vm.ClearStatusText.Should().StartWith("已清除，但刷新失败");
    }

    [Fact]
    public async Task Clear_Failure_Does_Not_Reread_And_Keeps_Data()
    {
        var client = new ScriptedClient { ClearException = new UdsNegativeResponseException(0x14, UdsNegativeResponseCode.GeneralReject) };
        var vm = new DtcPanelViewModel(client);
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        var before = vm.Dtcs.ToList();
        var availabilityBefore = vm.AvailabilityMask;

        await vm.ClearDtcsCommand.ExecuteAsync(null);

        client.Masks.Should().HaveCount(1);          // 只有最初那次读取
        vm.Dtcs.Should().Equal(before);
        vm.AvailabilityMask.Should().Be(availabilityBefore);
    }

    [Fact]
    public async Task Clear_Clears_Selection_And_Detail_Results_Before_Reread()
    {
        var client = new ScriptedClient();
        var vm = new DtcPanelViewModel(client);
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.SelectedEcuDtc = vm.Dtcs[0];
        await vm.ReadSnapshotCommand.ExecuteAsync(null);
        vm.SnapshotResult.Should().NotBeNull();

        client.ReadResponse = [0x02, 0xFF];
        await vm.ClearDtcsCommand.ExecuteAsync(null);

        // SelectedEcuDtc = null 本身已通过 OnSelectedEcuDtcChanged 清空详情；清除流程里那次
        // 显式 ClearDetailResults() 是选中项原本就为空时的兜底（belt-and-braces）。
        // 本测试断言的是可观察不变量：清除（含重读）后不得残留旧快照。
        vm.SelectedEcuDtc.Should().BeNull();
        vm.SnapshotResult.Should().BeNull();
    }

    [Fact]
    public async Task A_Failed_Clear_After_A_Successful_One_Does_Not_Keep_The_Success_Verdict()
    {
        var client = new ScriptedClient();
        var vm = new DtcPanelViewModel(client);
        await vm.ReadDtcsCommand.ExecuteAsync(null);

        client.ReadResponse = [0x02, 0xFF];
        await vm.ClearDtcsCommand.ExecuteAsync(null);
        vm.ClearStatusText.Should().Be("已清除");

        client.ClearException = new UdsNegativeResponseException(0x14, UdsNegativeResponseCode.GeneralReject);
        await vm.ClearDtcsCommand.ExecuteAsync(null);

        // 第二次清除失败：工具栏不得继续宣称上一次的「已清除」。
        vm.ClearStatusText.Should().Be("");
        client.Masks.Should().HaveCount(2);    // 初次读取 + 第一次清除后的重读；失败那次不重读
    }

    [Fact]
    public async Task Cancelled_Reread_After_Successful_Clear_Reports_Clear_Done_Reread_Cancelled()
    {
        var client = new ScriptedClient();
        var vm = new DtcPanelViewModel(client);
        var log = new System.Collections.ObjectModel.ObservableCollection<UdsLogLine>();
        vm.AttachLog(log);
        await vm.ReadDtcsCommand.ExecuteAsync(null);

        client.ReadException = new OperationCanceledException("cancelled");
        await vm.ClearDtcsCommand.ExecuteAsync(null);

        // 清除成功、只有重读被取消：不得留下看起来仍在进行的「已清除，重读中」。
        vm.ClearStatusText.Should().Be("已清除，重读已取消");
        vm.AvailabilityMask.Should().BeNull();
        // 0x14 已经成功，外层不得再记一条「清除 DTC 已取消」——那会让日志
        // 看起来像清除本身失败了。内层的精确结论写在 ClearStatusText，不重复上报。
        log.Should().NotContain(l => l.Message == "清除 DTC 已取消",
            "清除成功后的重读取消不是一次「清除被取消」");
    }

    [Fact]
    public async Task Connection_Change_Resets_The_Clear_Verdict()
    {
        var client = new ScriptedClient();
        var vm = new DtcPanelViewModel(client);
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        client.ReadResponse = [0x02, 0xFF];
        await vm.ClearDtcsCommand.ExecuteAsync(null);
        vm.ClearStatusText.Should().Be("已清除");

        vm.InvalidateForConnectionChange();

        // 重连后既没有在途操作，也不该残留上一次清除的结论。
        vm.ClearStatusText.Should().Be("");
    }

    [Fact]
    public async Task Context_Invalidation_During_Reread_Does_Not_Write_A_Stale_Verdict()
    {
        var client = new GatedClearClient();
        var vm = new DtcPanelViewModel(client) { MaskText = "08" };
        await vm.ReadDtcsCommand.ExecuteAsync(null);

        var clear = vm.ClearDtcsCommand.ExecuteAsync(null);
        await client.ClearStarted.Task;
        client.ClearGate.SetResult();
        await client.ReadStarted.Task;                 // 清除成功，重读在途

        vm.InvalidateForConnectionChange();            // 断连：整个面板状态被丢弃
        client.ReadGate.SetResult();                   // 放行晚到的重读响应
        await clear;

        // 上下文失效后的取消续体不得写回「已清除，重读已取消」。
        vm.ClearStatusText.Should().Be("");
    }

    [Fact]
    public async Task Window_Close_During_Reread_Keeps_The_Cleared_Verdict()
    {
        var client = new GatedClearClient();
        var vm = new DtcPanelViewModel(client) { MaskText = "08" };
        await vm.ReadDtcsCommand.ExecuteAsync(null);

        var clear = vm.ClearDtcsCommand.ExecuteAsync(null);
        await client.ClearStarted.Task;
        client.ClearGate.SetResult();
        await client.ReadStarted.Task;                 // 清除成功，重读在途

        vm.StopForWindowClose();                       // 关窗：只取消、保留结论供重开查看
        client.ReadGate.SetResult();
        await clear;

        vm.ClearStatusText.Should().Be("已清除，重读已取消");
    }

    [Fact]
    public async Task Clear_Uses_The_Mask_Snapshotted_At_Start_When_User_Edits_Mid_Clear()
    {
        var client = new GatedClearClient();
        var vm = new DtcPanelViewModel(client) { MaskText = "08" };
        await vm.ReadDtcsCommand.ExecuteAsync(null);          // 首次读取用 08

        var clear = vm.ClearDtcsCommand.ExecuteAsync(null);
        await client.ClearStarted.Task;                        // 清除已真正进入在途
        vm.MaskText = "0F";                                    // 用户在清除期间改掩码

        client.ClearGate.SetResult();
        await client.ReadStarted.Task;                         // 清除 leg 已完成，重读已进入在途
        vm.IsBusy.Should().BeTrue();                           // 重读仍在同一个 busy 作用域内

        client.ReadGate.SetResult();
        await clear;

        // 重读必须沿用发起清除时的掩码快照，而不是当前的 MaskText。
        client.Masks.Should().Equal((byte)0x08, (byte)0x08);
    }

    [Fact]
    public async Task Clear_Success_After_Invalidation_Does_Not_Write_Ui()
    {
        var client = new GatedClearClient();
        var vm = new DtcPanelViewModel(client) { MaskText = "08" };

        var clear = vm.ClearDtcsCommand.ExecuteAsync(null);
        await client.ClearStarted.Task;
        vm.InvalidateForConnectionChange();     // 代际失效 + 取消
        client.ClearGate.SetResult();            // 晚到的清除成功

        await clear;

        // 失效代际不得写状态，也不得发起重读。
        vm.ClearStatusText.Should().Be("");
        vm.Dtcs.Should().BeEmpty();
        client.Masks.Should().BeEmpty();
        vm.IsBusy.Should().BeFalse();
    }
}
