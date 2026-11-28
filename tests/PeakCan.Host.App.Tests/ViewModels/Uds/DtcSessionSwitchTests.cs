using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

/// <summary>
/// 会话切换成功的接线：完成 0x10 后必须递增 DTC 代际、取消在途读取，
/// 但保留已显示的列表、选中项与 availability（spec 3.5/3.7）。
/// <para>
/// 走真实的 <c>SetSessionCommand</c> 与 <see cref="UdsViewModel"/> 接线，不直接调
/// <c>Dtc.InvalidateForSessionChange()</c>——否则测的只是方法本身，而不是
/// 「切换会话真的会调到它」。
/// </para>
/// </summary>
public sealed class DtcSessionSwitchTests
{
    /// <summary>
    /// 首次读取立即返回（用来铺底数据）；之后每次读取挂起在闸门上并**尊重取消令牌**。
    /// 取消不响应的话，删掉接线后测试仍可能因别的路径变绿。
    /// </summary>
    private sealed class SessionSwitchClient : UdsClient
    {
        public byte[] FirstResponse { get; set; } = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08];
        public int ReadCalls { get; private set; }

        public TaskCompletionSource ReadStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<byte[]> ReadGate { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SessionSwitchClient()
            : base(new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
                   new UdsTimer()) { }

        public override async Task<byte[]> ReadDtcInformationAsync(
            byte subFunction, byte statusMask, CancellationToken ct = default)
        {
            if (++ReadCalls == 1)
                return FirstResponse;

            ReadStarted.TrySetResult();
            return await ReadGate.Task.WaitAsync(ct).ConfigureAwait(false);
        }

        public override Task<DiagnosticSessionResponse> DiagnosticSessionControlAsync(
            byte sessionType, CancellationToken ct = default)
            => Task.FromResult(new DiagnosticSessionResponse
            {
                SessionType = sessionType,
                P2 = 50,
                P2Star = 5000,
            });
    }

    private static (UdsViewModel Vm, DtcPanelViewModel Dtc, SessionPanelViewModel Session)
        BuildOrchestrator(SessionSwitchClient client)
    {
        var session = new SessionPanelViewModel(client, NullLogger<SessionPanelViewModel>.Instance);
        var did = new DidPanelViewModel(
            client, new DidDatabase(userJsonPath: null, logger: NullLogger<DidDatabase>.Instance));
        var routine = new RoutinePanelViewModel(
            client, new RoutineDatabase(userJsonPath: null, logger: NullLogger<RoutineDatabase>.Instance));
        var dtc = new DtcPanelViewModel(client);
        return (new UdsViewModel(session, did, routine, dtc), dtc, session);
    }

    [Fact]
    public async Task Session_Switch_Cancels_InFlight_Read_But_Keeps_Displayed_Data()
    {
        var client = new SessionSwitchClient();
        var (_, dtc, session) = BuildOrchestrator(client);

        // 铺底：第一次读取立即成功，得到一行 DTC 与 availability。
        await dtc.ReadDtcsCommand.ExecuteAsync(null);
        dtc.Dtcs.Should().ContainSingle().Which.Code.Should().Be(0x0100AB);
        dtc.AvailabilityMask.Should().Be(0xFF);

        // 第二次读取进入在途。
        var inflight = dtc.ReadDtcsCommand.ExecuteAsync(null);
        await client.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 走真实命令切换会话：应递增代际并取消在途读取。
        await session.SetExtendedSessionCommand.ExecuteAsync(null);

        // 放行一个内容不同的晚到响应——若代际没失效，它会覆盖已显示数据。
        client.ReadGate.TrySetResult([0x02, 0x00, 0x02, 0x00, 0xCD, 0x09]);
        await inflight;

        dtc.Dtcs.Should().ContainSingle(
                "会话切换只让在途结果作废，不清空已显示的 DTC 列表")
            .Which.Code.Should().Be(0x0100AB, "晚到的 0x0200CD 不得写入");
        dtc.AvailabilityMask.Should().Be(0xFF,
            "availability 属于已显示数据，不随会话切换失效；晚到的 0x00 不得写入");
        dtc.IsBusy.Should().BeFalse("取消后门禁必须释放");
    }
}
