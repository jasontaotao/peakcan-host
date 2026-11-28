using System.Collections.ObjectModel;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.App.ViewModels.Uds.Rows;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.Host.Core.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

/// <summary>
/// 会话切换与刷写开始时的安全状态编排。
/// <para>
/// 三条不变量：切回默认会话必须清 Core 认证（保留锁止）；非默认会话之间切换
/// 本地不宣称任何结论（UI 清空 + 「需重新确认」提示，Core 保留最后观测值）；
/// 刷写开始四项编排一起做，副栈改了 ECU 状态后主栈不得继续宣称已授权。
/// </para>
/// </summary>
public sealed class SessionSecurityLifecycleTests
{
    private sealed class SessionClient : UdsClient
    {
        public List<byte> Sessions { get; } = new();

        /// <summary>握手进入 Manual key 发送阶段时完成；测试用它证明操作确已开始。</summary>
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>非 null 时 Manual key 写入会挂起在此闸门上（观察在途操作）。</summary>
        public TaskCompletionSource<byte[]>? UnlockGate { get; set; }

        public SessionClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public override Task<DiagnosticSessionResponse> DiagnosticSessionControlAsync(
            byte sessionType, CancellationToken ct = default)
        {
            Sessions.Add(sessionType);
            return Task.FromResult(new DiagnosticSessionResponse
            {
                SessionType = sessionType,
                P2 = 50,
                P2Star = 5000,
            });
        }

        public override async Task<byte[]> UnlockWithManualKeyAsync(
            byte level, byte[] key, CancellationToken ct = default)
        {
            Started.TrySetResult();
            if (UnlockGate is not null)
                // 观察在途操作必须尊重取消令牌：只靠代际号吞掉晚到成功，
                // 删掉 InvalidateSecurityAccess 里的 Cancel 也照样绿。
                return await UnlockGate.Task.WaitAsync(ct).ConfigureAwait(false);
            return Array.Empty<byte>();
        }
    }

    private static FlashProfile ProfileWithKey(byte level, string key)
    {
        var profile = new FlashProfile();
        profile.Steps!.Clear();
        var step = new FlashStep(FlashStepKind.SecurityAccess);
        step.SecurityAccess!.Level = level;
        step.SecurityAccess.Mode = SecurityAccessMode.Manual;
        step.SecurityAccess.ManualKeyHex = key;
        profile.Steps.Add(step);
        return profile;
    }

    private static SessionPanelViewModel NewVm(SessionClient client, FlashProfile? profile = null)
        => new(client, NullLogger<SessionPanelViewModel>.Instance,
               new SecurityAccessKeyResolver(), () => profile);

    /// <summary>
    /// 用真实的 Session/Did/Routine/Dtc 面板 + 4 参 orchestrator 构造器
    /// （内部用 NoOp 副栈工厂，但 IsFlashing 仍是可写的普通属性）。
    /// </summary>
    private static (UdsViewModel Vm, SessionClient Client) BuildOrchestrator()
    {
        var client = new SessionClient();
        var session = NewVm(client);
        var did = new DidPanelViewModel(
            client, new DidDatabase(userJsonPath: null, logger: NullLogger<DidDatabase>.Instance));
        var routine = new RoutinePanelViewModel(
            client, new RoutineDatabase(userJsonPath: null, logger: NullLogger<RoutineDatabase>.Instance));
        var dtc = new DtcPanelViewModel(client);
        return (new UdsViewModel(session, did, routine, dtc), client);
    }

    [Fact]
    public async Task Returning_To_Default_Session_Clears_Core_Authentication()
    {
        var client = new SessionClient();
        var vm = NewVm(client);
        client.Security.SetSeed(0x01, [0x11]);
        client.Security.SetAuthenticated(0x01);
        vm.GrantedSecurityLevel = 0x01;
        vm.SecurityStateNote = "未验证，需重新确认";

        await vm.SetExtendedSessionCommand.ExecuteAsync(null);
        await vm.SetDefaultSessionCommand.ExecuteAsync(null);

        client.Security.IsAuthenticated(0x01).Should().BeFalse(
            "默认会话下 ECU 已清除认证，主栈不得继续宣称已授权");
        vm.GrantedSecurityLevel.Should().BeNull();
        vm.SecurityStateNote.Should().BeEmpty("回到默认会话后不再有「需重新确认」的模糊态");
    }

    [Fact]
    public async Task Non_Default_Switch_Shows_Unverified_But_Keeps_Core_Observation()
    {
        var client = new SessionClient();
        var vm = NewVm(client);
        client.Security.SetSeed(0x01, [0x11]);
        client.Security.SetAuthenticated(0x01);
        vm.GrantedSecurityLevel = 0x01;

        await vm.SetExtendedSessionCommand.ExecuteAsync(null);
        await vm.SetProgrammingSessionCommand.ExecuteAsync(null);

        vm.GrantedSecurityLevel.Should().BeNull();                 // UI 不再宣称已解锁
        vm.SecurityLevelText.Should().Be("未解锁");               // 徽章文案语义不变
        vm.SecurityStateNote.Should().Be("未验证，需重新确认");   // 但明确告诉操作者需复核
        client.Security.IsAuthenticated(0x01).Should().BeTrue(    // Core 保留最后观测值
            "ECU 可能保留也可能清除，本地不替它下结论");
    }

    [Fact]
    public async Task Default_To_NonDefault_Switch_Does_Not_Raise_Unverified_Note()
    {
        var client = new SessionClient();
        var vm = NewVm(client);

        await vm.SetExtendedSessionCommand.ExecuteAsync(null);
        await vm.SetProgrammingSessionCommand.ExecuteAsync(null);
        vm.SecurityStateNote.Should().Be("未验证，需重新确认", "前置条件：非默认间切换已置模糊态");

        await vm.SetDefaultSessionCommand.ExecuteAsync(null);
        await vm.SetExtendedSessionCommand.ExecuteAsync(null);

        vm.SecurityStateNote.Should().BeEmpty(
            "离开默认会话时 ECU 本就没有认证，不存在「需重新确认」的模糊态");
    }

    [Fact]
    public async Task Repeating_Same_NonDefault_Session_Does_Not_Raise_Unverified_Note()
    {
        var client = new SessionClient();
        var vm = NewVm(client);

        await vm.SetExtendedSessionCommand.ExecuteAsync(null);
        vm.SecurityStateNote.Should().BeEmpty("前置条件：从默认进入扩展无模糊态");

        vm.GrantedSecurityLevel = 0x01;
        await vm.SetExtendedSessionCommand.ExecuteAsync(null);

        vm.SecurityStateNote.Should().BeEmpty(
            "重复请求同一会话没有可观察的状态变化，不能凭空提示「需重新确认」");
        vm.GrantedSecurityLevel.Should().BeNull("即使同一会话重发，保守起见仍不宣称已授权");
    }

    [Fact]
    public void SecurityStateNote_Raises_PropertyChanged()
    {
        var vm = NewVm(new SessionClient());
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.SecurityStateNote = "未验证，需重新确认";

        raised.Should().Contain(nameof(SessionPanelViewModel.SecurityStateNote),
            "界面绑定靠 PropertyChanged 接收备注；不通知则提示永远不出现");
    }

    [Fact]
    public async Task SuspendForFlash_Resets_Core_Authentication_And_UI()
    {
        var client = new SessionClient();
        var vm = NewVm(client);
        client.Security.SetSeed(0x01, [0x11]);
        client.Security.SetAuthenticated(0x01);
        vm.GrantedSecurityLevel = 0x01;

        vm.SuspendForFlash();

        client.Security.IsAuthenticated(0x01).Should().BeFalse(
            "副栈刷写会改 ECU 会话/安全状态，主栈必须清认证");
        vm.GrantedSecurityLevel.Should().BeNull();
    }

    [Fact]
    public async Task Successful_Unlock_Clears_SecurityStateNote()
    {
        var client = new SessionClient();
        var vm = NewVm(client, ProfileWithKey(0x01, "AABB"));
        vm.SecurityStateNote = "未验证，需重新确认";

        await vm.SecurityAccessCommand.ExecuteAsync(null);

        vm.GrantedSecurityLevel.Should().Be((byte)0x01);
        vm.SecurityStateNote.Should().BeEmpty("解锁成功后已确认真实等级，模糊态必须撤下");
    }

    [Fact]
    public async Task StopForWindowClose_Invalidates_InFlight_Handshake()
    {
        var client = new SessionClient();
        var vm = NewVm(client, ProfileWithKey(0x01, "AABB"));
        var log = new ObservableCollection<UdsLogLine>();
        vm.AttachLog(log);
        client.UnlockGate = new TaskCompletionSource<byte[]>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var run = vm.SecurityAccessCommand.ExecuteAsync(null);
        await client.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        vm.StopForWindowClose();
        client.UnlockGate.TrySetResult(Array.Empty<byte>());
        await run;

        vm.GrantedSecurityLevel.Should().BeNull(
            "关窗后在途握手晚到的成功不得把「已解锁」写回徽章");
        log.Should().Contain(l => l.Message == "SecurityAccess 已取消",
            "取消必须真的送达在途握手（CTS.Cancel），不能只靠代际号吞掉晚到成功");
    }

    [Fact]
    public async Task Session_Switch_Invalidates_InFlight_Handshake()
    {
        var client = new SessionClient();
        var vm = NewVm(client, ProfileWithKey(0x01, "AABB"));
        client.UnlockGate = new TaskCompletionSource<byte[]>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var run = vm.SecurityAccessCommand.ExecuteAsync(null);
        await client.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await vm.SetDefaultSessionCommand.ExecuteAsync(null);
        client.UnlockGate.SetResult(Array.Empty<byte>());
        await run;

        vm.GrantedSecurityLevel.Should().BeNull(
            "会话切换后，上一会话的握手成功不得写入新会话的授权状态");
    }

    [Fact]
    public void Flash_Start_Clears_Dtc_List_And_Security_State()
    {
        var (vm, client) = BuildOrchestrator();
        vm.Dtc.Dtcs.Add(new DtcRow { Code = 0x123456, Status = 0x01, Description = "stale" });
        client.Security.SetSeed(0x01, [0x11]);
        client.Security.SetAuthenticated(0x01);
        vm.Session.GrantedSecurityLevel = 0x01;

        vm.Flash.IsFlashing = true;

        vm.Dtc.Dtcs.Should().BeEmpty("刷写会改 ECU 会话，旧 DTC 快照不再可信");
        vm.Session.GrantedSecurityLevel.Should().BeNull();
        client.Security.IsAuthenticated(0x01).Should().BeFalse();
    }
}
