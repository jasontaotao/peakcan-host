using System.Collections.ObjectModel;
using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class DtcDetailReadTests
{
    private sealed class DetailClient : UdsClient
    {
        public byte[] DtcResponse { get; set; } = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08];
        public byte[] SnapshotResponse { get; set; } = [0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00];
        public byte[] ExtendedResponse { get; set; } = [0x06, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x42];
        public Exception? DetailException { get; set; }
        public List<(uint Dtc, byte Rec)> SnapshotCalls { get; } = new();
        public List<(uint Dtc, byte Rec)> ExtendedCalls { get; } = new();

        public DetailClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public override Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
            => Task.FromResult(DtcResponse);

        public override Task<DtcSnapshotResult> ReadDtcSnapshotAsync(uint dtc, byte recordNumber, CancellationToken ct = default)
        {
            SnapshotCalls.Add((dtc, recordNumber));
            if (DetailException is not null) throw DetailException;
            return Task.FromResult(DtcRecordParser.ParseSnapshot(SnapshotResponse, dtc, recordNumber));
        }

        public override Task<DtcExtendedDataResult> ReadDtcExtendedDataAsync(uint dtc, byte recordNumber, CancellationToken ct = default)
        {
            ExtendedCalls.Add((dtc, recordNumber));
            if (DetailException is not null) throw DetailException;
            return Task.FromResult(DtcRecordParser.ParseExtendedData(ExtendedResponse, dtc, recordNumber));
        }
    }

    /// <summary>
    /// 详情读取真正挂起在 TCS 上：用来观察「忙碌期间四个命令 CanExecute 均为 false」，
    /// 并确保测试不是在 Task.FromResult 的同步完成上空转。
    /// </summary>
    private sealed class GatedDetailClient : UdsClient
    {
        public byte[] DtcResponse { get; set; } = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08];
        public TaskCompletionSource<byte[]> Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GatedDetailClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public override Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
            => Task.FromResult(DtcResponse);

        public override async Task<DtcSnapshotResult> ReadDtcSnapshotAsync(uint dtc, byte recordNumber, CancellationToken ct = default)
        {
            Started.TrySetResult();
            var raw = await Gate.Task.WaitAsync(ct);
            return DtcRecordParser.ParseSnapshot(raw, dtc, recordNumber);
        }
    }

    private static async Task<DtcPanelViewModel> LoadedVmAsync(DetailClient client)
    {
        var vm = new DtcPanelViewModel(client);
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.SelectedEcuDtc = vm.Dtcs[0];
        return vm;
    }

    [Theory]
    [InlineData("01", true, 0x01)]
    [InlineData("fe", true, 0xFE)]
    [InlineData("00", false, 0)]
    [InlineData("FF", false, 0)]
    [InlineData("", false, 0)]
    [InlineData("XYZ", false, 0)]
    [InlineData("123", false, 0)]
    public void Record_Number_Parsing_Is_Strict(string text, bool ok, byte expected)
    {
        DtcPanelViewModel.TryParseRecordNumber(text, out var rec, out var error).Should().Be(ok);
        if (ok) { rec.Should().Be(expected); error.Should().BeNull(); }
        else { rec.Should().Be(0); error.Should().Be("记录号必须是 01-FE 的十六进制"); }
    }

    [Fact]
    public async Task Commands_Require_An_Ecu_Selection_And_A_Valid_Record_Number()
    {
        var client = new DetailClient();
        var vm = new DtcPanelViewModel(client);

        vm.ReadSnapshotCommand.CanExecute(null).Should().BeFalse();   // 无选中

        await vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.SelectedEcuDtc = vm.Dtcs[0];
        vm.ReadSnapshotCommand.CanExecute(null).Should().BeTrue();

        vm.RecordNumberText = "FF";
        vm.ReadSnapshotCommand.CanExecute(null).Should().BeFalse();

        vm.RecordNumberText = "02";
        vm.ReadExtendedDataCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void Record_Number_Error_Is_Surfaced_For_Invalid_Input()
    {
        var vm = new DtcPanelViewModel(new DetailClient());
        vm.RecordNumberText.Should().Be("01");
        vm.RecordNumberError.Should().BeNull();

        vm.RecordNumberText = "00";
        vm.RecordNumberError.Should().Be("记录号必须是 01-FE 的十六进制");

        vm.RecordNumberText = "0x0A";
        vm.RecordNumberError.Should().BeNull();
    }

    [Fact]
    public async Task Odx_Catalog_Selection_Does_Not_Enable_Detail_Commands()
    {
        var vm = new DtcPanelViewModel(new DetailClient());
        vm.RefreshFromDatabase();
        vm.SelectedSupportedDtc = new PeakCan.Host.App.ViewModels.Uds.Rows.DtcRow { Code = 0x0100AB };

        vm.ReadSnapshotCommand.CanExecute(null).Should().BeFalse();
        vm.ReadExtendedDataCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Snapshot_And_Extended_Results_Are_Populated_And_Raw_Is_Kept()
    {
        var client = new DetailClient();
        var vm = await LoadedVmAsync(client);

        await vm.ReadSnapshotCommand.ExecuteAsync(null);
        await vm.ReadExtendedDataCommand.ExecuteAsync(null);

        client.SnapshotCalls.Should().Equal((0x0100ABu, (byte)0x01));
        client.ExtendedCalls.Should().Equal((0x0100ABu, (byte)0x01));
        vm.SnapshotResult!.Raw.Should().Equal(client.SnapshotResponse);
        vm.ExtendedDataResult!.Raw.Should().Equal(client.ExtendedResponse);
        vm.ExtendedDataResult!.Data.Should().Equal(new byte[] { 0x42 });
    }

    [Fact]
    public async Task Detail_Hex_And_Header_Text_Are_Derived_From_Results()
    {
        var vm = await LoadedVmAsync(new DetailClient());

        vm.SnapshotRawHex.Should().BeEmpty();
        vm.SnapshotHeaderText.Should().BeEmpty();
        vm.ExtendedRawHex.Should().BeEmpty();
        vm.ExtendedHeaderText.Should().BeEmpty();

        await vm.ReadSnapshotCommand.ExecuteAsync(null);
        await vm.ReadExtendedDataCommand.ExecuteAsync(null);

        vm.SnapshotRawHex.Should().Be("04 01 00 AB 08 01 00");
        vm.SnapshotHeaderText.Should().Be("DTC 0x0100AB / 状态 0x08 / 记录 0x01 / 标识符 0");
        vm.ExtendedRawHex.Should().Be("06 01 00 AB 08 01 42");
        vm.ExtendedHeaderText.Should().Be("DTC 0x0100AB / 状态 0x08 / 记录 0x01");
    }

    [Fact]
    public async Task Invalid_Record_Number_Never_Reaches_The_Wire()
    {
        var client = new DetailClient();
        var vm = await LoadedVmAsync(client);
        vm.RecordNumberText = "FF";

        // ExecuteAsync 不经过 CanExecute，必须靠命令方法内的守卫拦截。
        await vm.ReadSnapshotCommand.ExecuteAsync(null);
        await vm.ReadExtendedDataCommand.ExecuteAsync(null);

        client.SnapshotCalls.Should().BeEmpty();
        client.ExtendedCalls.Should().BeEmpty();
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task Odx_Catalog_Refresh_Does_Not_Clear_Ecu_Detail_Results()
    {
        var vm = await LoadedVmAsync(new DetailClient());
        await vm.ReadSnapshotCommand.ExecuteAsync(null);
        vm.SnapshotResult.Should().NotBeNull();

        vm.RefreshFromDatabase();

        // spec 3.5：目录刷新只清 SelectedSupportedDtc，不碰 ECU 区域与详情结果。
        vm.SnapshotResult.Should().NotBeNull();
        vm.SelectedEcuDtc.Should().NotBeNull();
    }

    [Fact]
    public async Task Late_Detail_Response_After_Selection_Change_Is_Discarded()
    {
        var client = new GatedDetailClient
        {
            // 两行 ECU DTC，便于在读取在途时切到另一行。
            DtcResponse = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08, 0x02, 0x00, 0xCD, 0x04],
        };
        var vm = new DtcPanelViewModel(client);
        var log = new ObservableCollection<UdsLogLine>();
        vm.AttachLog(log);
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.SelectedEcuDtc = vm.Dtcs[0];

        var inflight = vm.ReadSnapshotCommand.ExecuteAsync(null);
        await client.Started.Task;

        vm.SelectedEcuDtc = vm.Dtcs[1];      // 在途期间换选中项：旧 DTC 的响应必须作废
        client.Gate.SetResult([0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00]);
        await inflight;

        vm.SnapshotResult.Should().BeNull();
        vm.SnapshotRawHex.Should().BeEmpty();
        log.Should().NotContain(l => l.Message.Contains("快照"));
    }

    [Fact]
    public async Task Failure_Keeps_The_Selection_But_Clears_Old_Results()
    {
        var client = new DetailClient();
        var vm = await LoadedVmAsync(client);
        await vm.ReadSnapshotCommand.ExecuteAsync(null);
        vm.SnapshotResult.Should().NotBeNull();

        client.DetailException = new UdsTimeoutException("no response");
        await vm.ReadSnapshotCommand.ExecuteAsync(null);

        vm.SelectedEcuDtc.Should().NotBeNull();
        vm.SnapshotResult.Should().BeNull();
        vm.SnapshotRawHex.Should().BeEmpty();
    }

    [Fact]
    public async Task Switching_Selection_Clears_Previous_Results()
    {
        var client = new DetailClient();
        var vm = await LoadedVmAsync(client);
        await vm.ReadSnapshotCommand.ExecuteAsync(null);

        vm.SelectedEcuDtc = null;

        vm.SnapshotResult.Should().BeNull();
        vm.ExtendedDataResult.Should().BeNull();
    }

    [Fact]
    public async Task While_Detail_Read_Is_In_Flight_All_Four_Commands_Are_Disabled()
    {
        var client = new GatedDetailClient();
        var vm = new DtcPanelViewModel(client);
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.SelectedEcuDtc = vm.Dtcs[0];

        var inflight = vm.ReadSnapshotCommand.ExecuteAsync(null);
        await client.Started.Task;               // 已真正进入客户端并挂起

        vm.IsBusy.Should().BeTrue();
        vm.ReadDtcsCommand.CanExecute(null).Should().BeFalse();
        vm.ClearDtcsCommand.CanExecute(null).Should().BeFalse();
        vm.ReadSnapshotCommand.CanExecute(null).Should().BeFalse();
        vm.ReadExtendedDataCommand.CanExecute(null).Should().BeFalse();

        client.Gate.SetResult([0x04, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00]);
        await inflight;

        vm.IsBusy.Should().BeFalse();
        vm.SnapshotResult.Should().NotBeNull();
        vm.ReadDtcsCommand.CanExecute(null).Should().BeTrue();
        vm.ReadSnapshotCommand.CanExecute(null).Should().BeTrue();
    }
}
