using System.Threading;
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.App.Services.J1939;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.Core.J1939;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.J1939;

/// <summary>
/// 第 6 批：全局 Stop 对 J1939 周期发送的完成判据。BAM/RTS-CTS 是 7 帧序列，
/// 不能只停表就宣称已停止；<see cref="J1939CyclicSendService.StopAsync"/> 必须
/// 等在途 tick 收尾。
/// </summary>
public class J1939CyclicSendServiceStopTests
{
    [Fact]
    public async Task StopAsync_Waits_For_The_InFlight_Tick()
    {
        var timers = new FakeTimerFactory();
        var service = new J1939CyclicSendService(timers);
        var started = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var sent = 0;
        var layer = new J1939TpLayer(
            (_, _) => ValueTask.FromResult(Result<Unit>.Ok(default)),
            new J1939TpOptions { BamIntervalMs = 0 });
        var spec = new J1939SendSpec(
            layer,
            SingleFrameSend: async (_, _) =>
            {
                Interlocked.Increment(ref sent);
                started.TrySetResult(true);
                await release.Task.ConfigureAwait(false);
                return Result<Unit>.Ok(default);
            },
            Pgn: 0x2600, Priority: 6, Sa: 0x56, Da: null,
            Payload: new byte[] { 0x01 },
            Mode: TpMode.Single);

        service.Start(spec, TimeSpan.FromSeconds(1));
        var timer = timers.CreatedCyclicTimers.Single();
        timer.Fire();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stop = service.StopAsync();
        stop.IsCompleted.Should().BeFalse(
            "在途 tick 还没结束，StopAsync 不得提前返回");

        release.TrySetResult(true);
        await stop.WaitAsync(TimeSpan.FromSeconds(5));

        service.IsRunning.Should().BeFalse();

        // 已排队但未执行的 tick（Dispose 不会取消已进入队列的回调）在 Stop 后
        // 不得再发帧。直接调 TickCallback 绕过 FakeCyclicTimer 的 disposed 守卫。
        var sentAfterStop = Volatile.Read(ref sent);
        timer.TickCallback(timer.State);
        Volatile.Read(ref sent).Should().Be(sentAfterStop,
            "StopAsync 返回后不得再有新帧");
    }
}
