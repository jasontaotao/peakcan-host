using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class DtcPanelSelectionTests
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

    private static DtcPanelViewModel NewVm(out FixedClient client, params DtcDefinition[] catalog)
    {
        client = new FixedClient { Response = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08] };
        return new DtcPanelViewModel(client, new DtcDatabase(catalog));
    }

    [Fact]
    public async Task Odx_Import_Does_Not_Touch_Ecu_Results()
    {
        var vm = NewVm(out _, new DtcDefinition(0x0100AB, "P0100", "ODX 描述", 0x08));
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        var ecuRows = vm.Dtcs.ToList();

        vm.RefreshFromDatabase();

        vm.Dtcs.Should().Equal(ecuRows);
        vm.SupportedDtcs.Should().ContainSingle().Which.Code.Should().Be(0x0100AB);
    }

    [Fact]
    public async Task Ecu_Read_Does_Not_Overwrite_Catalog()
    {
        var vm = NewVm(out _, new DtcDefinition(0x0100AB, "P0100", "ODX 描述", 0x08));
        vm.RefreshFromDatabase();
        var catalog = vm.SupportedDtcs.ToList();

        await vm.ReadDtcsCommand.ExecuteAsync(null);

        vm.SupportedDtcs.Should().Equal(catalog);
        vm.Dtcs.Should().ContainSingle().Which.Code.Should().Be(0x0100AB);
    }

    [Fact]
    public async Task Selections_Are_Independent_Per_Region()
    {
        var vm = NewVm(out _, new DtcDefinition(0x0100AB, "P0100", "ODX 描述", 0x08));
        vm.RefreshFromDatabase();
        await vm.ReadDtcsCommand.ExecuteAsync(null);

        vm.SelectedEcuDtc = vm.Dtcs[0];
        vm.SelectedSupportedDtc = vm.SupportedDtcs[0];

        vm.SelectedEcuDtc.Should().NotBeNull();
        vm.SelectedSupportedDtc.Should().NotBeNull();
        vm.SelectedSupportedDtc.Should().NotBeSameAs(vm.SelectedEcuDtc);
    }

    [Fact]
    public async Task Refreshing_A_List_Clears_Only_Its_Own_Selection()
    {
        var vm = NewVm(out _, new DtcDefinition(0x0100AB, "P0100", "ODX 描述", 0x08));
        vm.RefreshFromDatabase();
        await vm.ReadDtcsCommand.ExecuteAsync(null);
        vm.SelectedEcuDtc = vm.Dtcs[0];
        vm.SelectedSupportedDtc = vm.SupportedDtcs[0];

        vm.RefreshFromDatabase();          // ODX 刷新只清 ODX 选中

        vm.SelectedSupportedDtc.Should().BeNull();
        vm.SelectedEcuDtc.Should().NotBeNull();

        await vm.ReadDtcsCommand.ExecuteAsync(null);   // ECU 读取清 ECU 选中
        vm.SelectedEcuDtc.Should().BeNull();
    }
}
