using System.Collections.ObjectModel;
using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.Rows;
using PeakCan.Host.Core.Uds;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;
using PeakCan.Host.Core.Uds.IsoTp;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

/// <summary>
/// Tests for DtcPanelViewModel. Covers 4-byte DTC chunk parsing after the
/// 0x02/availability-mask header (3-byte code + 1-byte status),
/// protocol-error clearing, NRC clearing stale ECU results (spec 3.5
/// invalidation matrix), and Clear invoking ClearDiagnosticInformation +
/// emptying the collection.
/// </summary>
public sealed class DtcPanelViewModelTests
{
    private sealed class RecordingUdsClient : UdsClient
    {
        public byte[] NextReadResult { get; set; } = Array.Empty<byte>();
        public bool ClearCalled { get; set; }
        public bool ThrowNrc { get; set; }
        public List<byte> Masks { get; } = new();

        public RecordingUdsClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer())
        { }

        public override Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
        {
            Masks.Add(statusMask);
            if (ThrowNrc) throw new UdsNegativeResponseException(0x19, UdsNegativeResponseCode.RequestOutOfRange);
            return Task.FromResult(NextReadResult);
        }

        public override Task ClearDiagnosticInformationAsync(uint groupOfDtc = 0xFFFFFF, CancellationToken ct = default)
        {
            ClearCalled = true;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ReadDtcsCommand_Parses_4Byte_Chunks_Into_DtcRows()
    {
        // Two DTCs: 0x0100AB (Chassis) and 0x0200CD (Body), with status bytes 0x08 and 0x04.
        var fake = new RecordingUdsClient
        {
            NextReadResult = new byte[]
            {
                0x02, 0xFF,             // sub-function echo + availability mask
                0x01, 0x00, 0xAB, 0x08, // DTC 0x0100AB status 0x08
                0x02, 0x00, 0xCD, 0x04, // DTC 0x0200CD status 0x04
            }
        };
        var vm = new DtcPanelViewModel(fake);

        await vm.ReadDtcsCommand.ExecuteAsync(null);

        vm.AvailabilityMask.Should().Be((byte)0xFF);
        vm.Dtcs.Should().HaveCount(2);
        vm.Dtcs[0].Code.Should().Be(0x0100ABu);
        vm.Dtcs[0].Status.Should().Be((byte)0x08);
        vm.Dtcs[0].Description.Should().Be("底盘"); // 0x010000..0x01FFFF
        vm.Dtcs[1].Code.Should().Be(0x0200CDu);
        vm.Dtcs[1].Status.Should().Be((byte)0x04);
        vm.Dtcs[1].Description.Should().Be("车身"); // 0x020000..0x02FFFF
    }

    [Fact]
    public async Task ReadDtcsCommand_With_Empty_Response_Logs_Protocol_Error()
    {
        var fake = new RecordingUdsClient { NextReadResult = Array.Empty<byte>() };
        var vm = new DtcPanelViewModel(fake);
        var log = new ObservableCollection<UdsLogLine>();
        vm.AttachLog(log);

        await vm.ReadDtcsCommand.ExecuteAsync(null);

        vm.Dtcs.Should().BeEmpty();
        log.Should().Contain(l => l.Level == "Error" && l.Message.Contains("格式错误"));
    }

    [Fact]
    public async Task ReadDtcsCommand_With_UdsNegativeResponse_Logs_Warn_And_Clears_Dtcs()
    {
        var fake = new RecordingUdsClient { ThrowNrc = true };
        var vm = new DtcPanelViewModel(fake);
        var log = new ObservableCollection<UdsLogLine>();
        vm.AttachLog(log);
        // 预置一条"旧"结果与 availability mask，验证非取消失败会按 spec 3.5 失效矩阵清空。
        vm.Dtcs.Add(new DtcRow { Code = 0x999999, Status = 0x01, Description = "pre" });
        vm.AvailabilityMask = 0xAB;

        await vm.ReadDtcsCommand.ExecuteAsync(null);

        log.Should().Contain(l => l.Level == "Warn" && l.Message.Contains("NRC"));
        vm.Dtcs.Should().BeEmpty();
        vm.AvailabilityMask.Should().BeNull();
    }

    [Fact]
    public async Task ClearDtcsCommand_Invokes_Clear_And_Refreshes_Collection_From_Reread()
    {
        // 清除成功后自动重读：重读返回空列表，集合必须反映重读结果而非仅被清空。
        var fake = new RecordingUdsClient { NextReadResult = [0x02, 0xFF] };
        var vm = new DtcPanelViewModel(fake);
        vm.Dtcs.Add(new DtcRow { Code = 0x123456, Status = 0x01, Description = "x" });

        await vm.ClearDtcsCommand.ExecuteAsync(null);

        fake.ClearCalled.Should().BeTrue();
        fake.Masks.Should().Equal((byte)0xFF);   // 清除后用默认掩码 FF 重读了一次
        vm.Dtcs.Should().BeEmpty();
        vm.ClearStatusText.Should().Be("已清除");
    }
}
