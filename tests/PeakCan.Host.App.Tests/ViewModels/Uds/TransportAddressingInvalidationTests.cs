using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.Host.Core.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

/// <summary>
/// 运行时 CAN ID 重配的接线（spec 3.5/3.7 的「寻址配置变化」失效入口）。
/// <para>
/// Core 在 <c>TryApplyTransportConfig</c> 里已经复位会话/安全/ISO-TP；本测试钉住
/// App 层是否同步清掉旧地址的 DTC 快照与「已解锁」徽章。走真实
/// <c>ApplyCommand</c>，不直接调编排方法。
/// </para>
/// </summary>
public sealed class TransportAddressingInvalidationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"uds-addr-{Guid.NewGuid():N}");
    private string SettingsPath => Path.Combine(_dir, "uds-transport.json");

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
    }

    private sealed class RefusingFactory : ISecondaryFlashStackFactory
    {
        public ISecondaryFlashStack Build(FlashStepSnapshot securityStep, CanIdConfig programmingCanId)
            => throw new NotImplementedException();
    }

    private sealed class StubOdx : IOdxImportService
    {
        public Task<PeakCan.HIL.Core.Uds.Odx.OdxImportResult> ImportAsync(
            string odxPath, CancellationToken ct = default)
            => Task.FromResult(PeakCan.HIL.Core.Uds.Odx.OdxImportResult.Ok(
                0, 0, 0, System.Array.Empty<string>()));
    }

    private sealed class FixedReadClient(IsoTpLayer iso) : UdsClient(iso, new UdsTimer())
    {
        public byte[] Response { get; set; } = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08];

        public override Task<byte[]> ReadDtcInformationAsync(
            byte subFunction, byte statusMask, CancellationToken ct = default)
            => Task.FromResult(Response);
    }

    [Fact]
    public async Task Applying_New_Can_Ids_Clears_Dtc_State_And_Security_Badge()
    {
        var iso = new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { });
        var client = new FixedReadClient(iso);
        var store = new UdsTransportSettingsStore(
            NullLogger<UdsTransportSettingsStore>.Instance, SettingsPath);
        var flash = new FlashPanelViewModel(
            new RefusingFactory(), NullLogger<FlashPanelViewModel>.Instance);
        var transport = new TransportParamsViewModel(
            iso, client, flash, NullLogger<TransportParamsViewModel>.Instance);
        transport.AttachSettingsStore(store);

        var session = new SessionPanelViewModel(client, NullLogger<SessionPanelViewModel>.Instance);
        var didDb = new DidDatabase(userJsonPath: null, logger: NullLogger<DidDatabase>.Instance);
        didDb.AddRange([new DidDefinition(0x0102, "Test", "Test", 2, true)], out _);
        var did = new DidPanelViewModel(client, didDb);
        did.SelectedDid = did.Dids.Single(d => d.Id == 0x0102);
        var routineDb = new RoutineDatabase(userJsonPath: null, logger: NullLogger<RoutineDatabase>.Instance);
        routineDb.AddRange([new RoutineDefinition(514, "Test", "Test", true, false)], out _);
        var routine = new RoutinePanelViewModel(client, routineDb);
        var dtc = new DtcPanelViewModel(client);
        _ = new UdsViewModel(
            session, did, routine, dtc, new OdxImportViewModel(new StubOdx()), flash,
            transportParams: transport);

        // 铺底：旧地址下读到一行 DTC + availability，并让 ECU 看起来已解锁。
        await dtc.ReadDtcsCommand.ExecuteAsync(null);
        dtc.Dtcs.Should().ContainSingle();
        dtc.AvailabilityMask.Should().Be(0xFF);
        session.GrantedSecurityLevel = 0x01;
        did.SelectedDid!.ReadValue = "01 02";
        did.WriteValue = "AA BB";
        did.WriteDidCommand.CanExecute(null).Should().BeTrue();
        routine.SelectedRoutine!.LastResult = "01";

        transport.EditRequestId = "714";
        transport.EditResponseId = "760";
        transport.ApplyCommand.Execute(null);

        transport.EditStatus.Should().Contain("已应用", "前置条件：重配成功");
        iso.Config.RequestId.Should().Be(0x714);
        did.WriteValue.Should().BeEmpty("修改寻址后不能把上一个 ECU 的待写值带到新目标");
        did.WriteDidCommand.CanExecute(null).Should().BeFalse();
        did.SelectedDid!.ReadValue.Should().BeNull();
        routine.SelectedRoutine!.LastResult.Should().BeNullOrEmpty();

        dtc.Dtcs.Should().BeEmpty("寻址变化等同换 ECU，旧 DTC 快照不再可信");
        dtc.AvailabilityMask.Should().BeNull("旧 ECU 的 availability 不得残留");
        session.GrantedSecurityLevel.Should().BeNull(
            "Core 已复位安全状态，徽章不得继续宣称上一套地址下已解锁");
    }
}
