using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Measurement;

public sealed class RecordParticipantTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "record-participant-" + Guid.NewGuid().ToString("N"));

    public RecordParticipantTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var vm in _vms) vm.Dispose();
        // 临时目录清理失败不影响断言：这里吞掉是「已决定不关心」，不是掩盖缺陷。
        // 明确列出两类预期异常，其余照常上抛——避免把真实问题也一起吞了。
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    // RecordViewModel 构造时起了一个 DispatcherTimer；不 Dispose 会留下后台定时器
    // 跨用例泄漏。这里把每个造出来的 vm 记下来，Dispose 时统一释放。
    private readonly List<RecordViewModel> _vms = new();

    private (RecordService, RecordViewModel) NewPair()
    {
        var service = new RecordService(NullLogger<RecordService>.Instance);
        var vm = new RecordViewModel(service, NullLogger<RecordViewModel>.Instance);
        vm.OutputPath = Path.Combine(_dir, "cap.asc");
        _vms.Add(vm);
        return (service, vm);
    }

    private static CanFrame MakeFrame()
        => new(new CanId(0x123, FrameFormat.Standard),
               new byte[] { 0xDE, 0xAD, 0xBE, 0xEF },
               FrameFlags.None,
               new ChannelId(0x51),
               Timestamp.FromMicroseconds(1_000_000UL));

    private static async Task WaitForFrameCountAsync(RecordService service, long expected, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount + timeoutMs;
        while (Environment.TickCount < deadline)
        {
            if (service.FrameCount >= expected) return;
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task Start_Does_Nothing_When_Not_Armed()
    {
        var (service, vm) = NewPair();
        var p = new RecordParticipant(service, vm);

        var outcome = await p.StartAsync(CancellationToken.None);

        outcome.Should().BeNull("未武装的记录不参与全局 Start（总 spec §6.2）");
        service.IsRecording.Should().BeFalse();
    }

    [Fact]
    public async Task Start_Records_When_Armed()
    {
        var (service, vm) = NewPair();
        vm.IsArmed = true;
        var p = new RecordParticipant(service, vm);

        var outcome = await p.StartAsync(CancellationToken.None);

        outcome!.Succeeded.Should().BeTrue();
        service.IsRecording.Should().BeTrue();
        service.StopRecording();
    }

    [Fact]
    public async Task Start_Is_NoOp_When_Already_Recording()
    {
        var (service, vm) = NewPair();
        vm.IsArmed = true;
        // 必须先把 drain 跑起来并真写一帧——否则 FrameCount 起始就是 0，
        // 「不短路导致计数重置为 0」与「本来就 0」不可区分，测试会假绿。
        await service.StartAsync(CancellationToken.None);
        try
        {
            service.StartRecording(vm.OutputPath, RecordService.RecordFormat.Asc);
            service.OnFrame(MakeFrame());
            await WaitForFrameCountAsync(service, 1);
            service.FrameCount.Should().Be(1, "前置条件：短路前已有一帧落盘");

            var p = new RecordParticipant(service, vm);
            var outcome = await p.StartAsync(CancellationToken.None);

            // StartRecording 首行是 if (_isRecording) StopRecordingInner()，随后 append:false 重开——
            // 不短路就是静默截断正在录的文件。短路则计数保持、不返回 StartOutcome。
            outcome.Should().BeNull("已在录时必须 no-op，不参与本次全局 Start");
            service.IsRecording.Should().BeTrue();
            service.FrameCount.Should().Be(1, "不短路会重置计数并截断文件");
        }
        finally
        {
            service.StopRecording();
            await service.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Start_Reports_Invalid_Path_Without_Claiming_Not_Armed()
    {
        var (service, vm) = NewPair();
        vm.IsArmed = true;
        vm.OutputPath = "";
        var p = new RecordParticipant(service, vm);

        var outcome = await p.StartAsync(CancellationToken.None);

        outcome!.Succeeded.Should().BeFalse();
        outcome.Detail.Should().Contain("路径", "必须说「已武装但路径无效」，不能说成「未武装」，否则用户以为勾选丢了");
        service.IsRecording.Should().BeFalse();
    }

    [Fact]
    public async Task Stop_Stops_Recording()
    {
        var (service, vm) = NewPair();
        service.StartRecording(vm.OutputPath, RecordService.RecordFormat.Asc);
        var p = new RecordParticipant(service, vm);

        var outcome = await p.StopAsync(CancellationToken.None);

        service.IsRecording.Should().BeFalse();
        outcome.Status.Should().Be(StopStatus.Stopped);
    }

    [Fact]
    public void RecordingStateChanged_Fires_On_Start_And_Stop()
    {
        var (service, vm) = NewPair();
        var raised = 0;
        service.RecordingStateChanged += () => raised++;

        service.StartRecording(vm.OutputPath, RecordService.RecordFormat.Asc);
        service.StopRecording();

        raised.Should().Be(2, "参与者靠这个事件刷 ActiveChanged，不靠 200ms 轮询");
    }

    [Fact]
    public void ActiveChanged_Goes_Through_The_Injected_Marshaller()
    {
        // M6：宿主关停路径（App.OnExit → ConfigureAwait(false) → _host.Dispose()
        // → RecordService.Dispose → StopRecordingInner）会从线程池线程触发
        // RecordingStateChanged。参与者若直接把它转成 ActiveChanged，协调器再
        // 据此刷 VM 属性，就是在非 UI 线程上改绑定属性。
        //
        // 用注入的封送器断言「确实走了封送」，而不是靠线程 id——测试环境没有
        // Application.Current，真封送和 inline 表现一样，线程 id 断言测不出来。
        var (service, vm) = NewPair();
        var marshalled = 0;
        var p = new RecordParticipant(service, vm, action => { marshalled++; action(); });
        service.StartRecording(vm.OutputPath, RecordService.RecordFormat.Asc);

        var raised = 0;
        p.ActiveChanged += (_, _) => raised++;
        var marshalledBeforeStop = marshalled;   // Start 已经封送过一次

        service.StopRecording();

        raised.Should().Be(1, "停止必须触发 ActiveChanged");
        (marshalled - marshalledBeforeStop).Should().Be(1,
            "ActiveChanged 必须先经封送器——直接在线程池线程上触发会让绑定属性跨线程更新（M6）");
    }

    [Fact]
    public void Both_Start_And_Stop_Are_Marshalled()
    {
        var (service, vm) = NewPair();
        var marshalled = 0;
        var p = new RecordParticipant(service, vm, action => { marshalled++; action(); });

        service.StartRecording(vm.OutputPath, RecordService.RecordFormat.Asc);
        service.StopRecording();

        marshalled.Should().Be(2, "开始与停止两条路径都要封送，不能只补一条");
    }
}
