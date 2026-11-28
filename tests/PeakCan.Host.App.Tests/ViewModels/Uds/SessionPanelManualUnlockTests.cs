using System.Collections.ObjectModel;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class SessionPanelManualUnlockTests
{
    private sealed class UnlockClient : UdsClient
    {
        public List<(byte Level, byte[] Key)> Unlocks { get; } = new();
        public int AlgorithmCalls { get; private set; }

        /// <summary>握手一进入 Manual 解锁就完成；测试等它来确认命令确实卡在解锁里。</summary>
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>测试放手后解锁才返回——用来把「执行期间编辑 profile」变成真并发。</summary>
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>true 时 UnlockWithManualKeyAsync 挂起直到 Release；默认立即完成。</summary>
        public bool BlockUnlock { get; set; }

        public UnlockClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public override async Task<byte[]> UnlockWithManualKeyAsync(byte level, byte[] key, CancellationToken ct = default)
        {
            Unlocks.Add((level, key));
            Started.TrySetResult();
            if (BlockUnlock)
                await Release.Task.ConfigureAwait(false);
            return Array.Empty<byte>();
        }

        public override Task<byte[]> SecurityAccessAsync(byte requestLevel, CancellationToken ct = default)
        {
            AlgorithmCalls++;
            return Task.FromResult(Array.Empty<byte>());
        }
    }

    private static FlashProfile ProfileWithKey(byte level, string key)
    {
        var p = new FlashProfile();
        p.Steps!.Clear();
        var step = new FlashStep(FlashStepKind.SecurityAccess);
        step.SecurityAccess!.Level = level;
        step.SecurityAccess.Mode = SecurityAccessMode.Manual;
        step.SecurityAccess.ManualKeyHex = key;
        p.Steps.Add(step);
        return p;
    }

    [Fact]
    public async Task Manual_Config_Is_Used_Instead_Of_The_Placeholder_Algorithm()
    {
        var client = new UnlockClient();
        var profile = ProfileWithKey(0x01, "A1B2C3D4");
        var vm = new SessionPanelViewModel(client, NullLogger<SessionPanelViewModel>.Instance,
            new SecurityAccessKeyResolver(), () => profile) { SecurityLevel = 0x01 };

        await vm.SecurityAccessCommand.ExecuteAsync(null);

        client.Unlocks.Should().ContainSingle().Which.Key.Should().Equal(new byte[] { 0xA1, 0xB2, 0xC3, 0xD4 });
        client.AlgorithmCalls.Should().Be(0);
        vm.GrantedSecurityLevel.Should().Be(0x01);
    }

    [Fact]
    public async Task No_Match_Blocks_Without_Sending_Anything()
    {
        var client = new UnlockClient();
        var vm = new SessionPanelViewModel(client, NullLogger<SessionPanelViewModel>.Instance,
            new SecurityAccessKeyResolver(), () => ProfileWithKey(0x03, "AABB")) { SecurityLevel = 0x01 };
        var log = new ObservableCollection<UdsLogLine>();
        vm.AttachLog(log);

        await vm.SecurityAccessCommand.ExecuteAsync(null);

        client.Unlocks.Should().BeEmpty();
        client.AlgorithmCalls.Should().Be(0);
        vm.GrantedSecurityLevel.Should().BeNull();
        log.Should().Contain(l => l.Level == "Warn" && l.Message.Contains("未找到匹配的 SecurityAccess 配置"),
            "无匹配时必须明确告知操作者，而不是静默什么都不做");
    }

    [Fact]
    public async Task Profile_Edits_After_Start_Do_Not_Change_The_Frozen_Key()
    {
        var client = new UnlockClient { BlockUnlock = true };
        var profile = ProfileWithKey(0x01, "AABB");
        var vm = new SessionPanelViewModel(client, NullLogger<SessionPanelViewModel>.Instance,
            new SecurityAccessKeyResolver(), () => profile) { SecurityLevel = 0x01 };

        var inflight = vm.SecurityAccessCommand.ExecuteAsync(null);

        // 等解锁真正进入挂起态，再改 profile——编辑必须落在「执行期间」。
        await client.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        profile.Steps![0].SecurityAccess!.ManualKeyHex = "CCDD";
        client.Release.TrySetResult();
        await inflight;

        client.Unlocks.Should().ContainSingle().Which.Key.Should().Equal(new byte[] { 0xAA, 0xBB });
    }
}
