using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.Rows;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class DtcRowStatusTests
{
    private sealed class FixedClient : UdsClient
    {
        public byte[] Response { get; set; } = [];
        public FixedClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }
        public override Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
            => Task.FromResult(Response);
    }

    [Fact]
    public async Task Ecu_Rows_Get_Chinese_Status_Text_With_And_Without_Odx_Description()
    {
        // 0x0100AB 有 ODX 描述，0x0200CD 没有。
        var db = new DtcDatabase([new DtcDefinition(0x0100AB, "P0100", "进气流量传感器", 0x08)]);
        var client = new FixedClient
        {
            Response = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x09, 0x02, 0x00, 0xCD, 0x00]
        };
        var vm = new DtcPanelViewModel(client, db);

        await vm.ReadDtcsCommand.ExecuteAsync(null);

        vm.Dtcs.Should().HaveCount(2);
        vm.Dtcs[0].StatusText.Should().Be("当前测试失败、已确认故障");
        vm.Dtcs[0].Description.Should().Be("进气流量传感器");
        vm.Dtcs[1].StatusText.Should().Be("无置位");
        vm.Dtcs[1].Description.Should().Be("车身");   // 现有 ISO 分类回退，不改成原始码
        vm.Dtcs[0].StatusBits.Should().HaveCount(8);
        // 状态 0x09 = bit0(testFailed) + bit3(confirmedDTC)：断言真正的置位下标，
        // 而不只是「解出 8 个位」——否则位序错乱也能通过。
        vm.Dtcs[0].StatusBits.Where(b => b.IsSet).Select(b => b.Index).Should().Equal(0, 3);
        vm.Dtcs[0].StatusBits.Where(b => b.IsSet).Select(b => b.Mask).Should().Equal(0x01, 0x08);
    }
}
