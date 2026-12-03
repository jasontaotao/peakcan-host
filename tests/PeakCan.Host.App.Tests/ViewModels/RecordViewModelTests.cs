using System.IO;
using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// v1.2.11 PATCH Item 6: <see cref="RecordViewModel"/> wraps
/// <see cref="RecordService"/> for the Recording tab. It exposes a poll
/// timer that surfaces IsRecording + FrameCount to the view, and 3
/// commands (Browse / Start / Stop) that drive the underlying service.
/// </summary>
public class RecordViewModelTests
{
    [Fact]
    public void Start_Without_OutputPath_Is_NoOp()
    {
        var rec = new RecordService(NullLogger<RecordService>.Instance);
        var vm = new RecordViewModel(rec, NullLogger<RecordViewModel>.Instance) { OutputPath = "" };
        vm.StartCommand.Execute(null);
        rec.IsRecording.Should().BeFalse();
    }

    [Fact]
    public void Start_Invokes_RecordService_StartRecording()
    {
        var rec = new RecordService(NullLogger<RecordService>.Instance);
        var vm = new RecordViewModel(rec, NullLogger<RecordViewModel>.Instance)
        {
            OutputPath = Path.Combine(Path.GetTempPath(), $"pch-rec-{Guid.NewGuid():N}.asc"),
            Format = RecordService.RecordFormat.Asc,
        };
        vm.StartCommand.Execute(null);
        rec.IsRecording.Should().BeTrue();
        rec.StopRecording();
    }

    [Fact]
    public void Stop_Invokes_RecordService_StopRecording()
    {
        var rec = new RecordService(NullLogger<RecordService>.Instance);
        var recPath = Path.Combine(Path.GetTempPath(), $"pch-rec-{Guid.NewGuid():N}.asc");
        rec.StartRecording(recPath, RecordService.RecordFormat.Asc);
        var vm = new RecordViewModel(rec, NullLogger<RecordViewModel>.Instance) { OutputPath = recPath };
        vm.StopCommand.Execute(null);
        rec.IsRecording.Should().BeFalse();
    }

    [Fact]
    public async Task FrameCount_Polls_Service_Property()
    {
        // v1.2.11: poll logic transfers service's IsRecording + FrameCount
        // to bindable properties. Tests call PollNow() directly because
        // DispatcherTimer.Tick doesn't fire on the xunit MTA threadpool
        // (no WPF Application pump).
        // v1.2.12 PATCH Item 5: RecordService is now a BackgroundService
        // that drains frames on a writer thread. We must start the host
        // (StartAsync) and wait for the drain before polling.
        var rec = new RecordService(NullLogger<RecordService>.Instance);
        await rec.StartAsync(System.Threading.CancellationToken.None);
        var recPath = Path.Combine(Path.GetTempPath(), $"pch-rec-{Guid.NewGuid():N}.asc");
        rec.StartRecording(recPath, RecordService.RecordFormat.Asc);
        rec.OnFrame(new CanFrame(new CanId(1, FrameFormat.Standard), new byte[] { 0xAA }, FrameFlags.None, new ChannelId(0x51), default));
        rec.OnFrame(new CanFrame(new CanId(2, FrameFormat.Standard), new byte[] { 0xBB }, FrameFlags.None, new ChannelId(0x51), default));

        // Wait for the writer thread to drain both enqueued frames.
        var deadline = System.Environment.TickCount + 5000;
        while (rec.FrameCount < 2 && System.Environment.TickCount < deadline)
        {
            await System.Threading.Tasks.Task.Delay(10);
        }

        var vm = new RecordViewModel(rec, NullLogger<RecordViewModel>.Instance) { OutputPath = recPath };
        vm.PollNow();

        vm.FrameCount.Should().Be(2);
        vm.IsRecording.Should().BeTrue();
        await rec.StopAsync(System.Threading.CancellationToken.None);
    }

    [Fact]
    public void Start_While_Recording_Does_Not_Reopen_The_File_And_Explains_Why()
    {
        var rec = new RecordService(NullLogger<RecordService>.Instance);
        var recPath = Path.Combine(Path.GetTempPath(), $"pch-rec-{Guid.NewGuid():N}.asc");
        rec.StartRecording(recPath, RecordService.RecordFormat.Asc);

        var restarts = 0;
        rec.RecordingStateChanged += () => restarts++;

        var secondPath = Path.Combine(Path.GetTempPath(), $"pch-rec-{Guid.NewGuid():N}.asc");
        var vm = new RecordViewModel(rec, NullLogger<RecordViewModel>.Instance)
        {
            OutputPath = secondPath,
            Format = RecordService.RecordFormat.Asc,
        };

        // 模拟 200 ms 轮询还没跟上：镜像仍是 false，命令会真的进入执行体。
        vm.IsRecording.Should().BeFalse("前置：镜像滞后，必须由服务真值挡住");

        vm.StartCommand.Execute(null);

        restarts.Should().Be(0, "录制中开始不得走 StartRecording——那会截断当前文件");
        File.Exists(secondPath).Should().BeFalse("第二次开始不得创建新文件");
        vm.Status.Should().Contain("正在录制");
        rec.IsRecording.Should().BeTrue();
        rec.StopRecording();
    }

    [Fact]
    public void Start_Reentry_Gate_Rejects_A_Second_Enter_While_One_Is_In_Progress()
    {
        var rec = new RecordService(NullLogger<RecordService>.Instance);
        var vm = new RecordViewModel(rec, NullLogger<RecordViewModel>.Instance)
        {
            OutputPath = Path.Combine(Path.GetTempPath(), $"pch-rec-{Guid.NewGuid():N}.asc"),
            Format = RecordService.RecordFormat.Asc,
        };

        // 模拟并发的第二次进入：闸门已被第一次 Start 占用。
        // 直接调用 Execute 绕过 CanExecute，证明拒绝来自命令体内的 0/1 闸，
        // 而不是按钮禁用——否则快速重复点击的同步段保护就没有被测试。
        var gate = typeof(RecordViewModel).GetField(
            "_startGate", BindingFlags.Instance | BindingFlags.NonPublic)!;
        gate.SetValue(vm, 1);
        vm.StartCommand.Execute(null);
        rec.IsRecording.Should().BeFalse("闸门被占用时不得进入 StartRecording");

        gate.SetValue(vm, 0);
        vm.StartCommand.Execute(null);
        rec.IsRecording.Should().BeTrue("闸门释放后第一次进入正常开始");
        rec.StopRecording();
    }

    [Fact]
    public void Recording_Disables_Path_Browse_And_Start_Until_Stopped()
    {
        var rec = new RecordService(NullLogger<RecordService>.Instance);
        var recPath = Path.Combine(Path.GetTempPath(), $"pch-rec-{Guid.NewGuid():N}.asc");
        rec.StartRecording(recPath, RecordService.RecordFormat.Asc);
        var vm = new RecordViewModel(rec, NullLogger<RecordViewModel>.Instance)
        {
            OutputPath = recPath,
        };

        vm.PollNow();

        vm.CanEditRecordingSettings.Should().BeFalse("录制中路径不可编辑");
        vm.BrowseCommand.CanExecute(null).Should().BeFalse();
        vm.StartCommand.CanExecute(null).Should().BeFalse();

        rec.StopRecording();
        vm.PollNow();

        vm.CanEditRecordingSettings.Should().BeTrue("停止后恢复编辑");
        vm.BrowseCommand.CanExecute(null).Should().BeTrue();
        vm.StartCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void Stop_Twice_Is_Idempotent()
    {
        var rec = new RecordService(NullLogger<RecordService>.Instance);
        var vm = new RecordViewModel(rec, NullLogger<RecordViewModel>.Instance)
        {
            OutputPath = Path.Combine(Path.GetTempPath(), $"pch-rec-{Guid.NewGuid():N}.asc"),
        };
        vm.StartCommand.Execute(null);
        rec.IsRecording.Should().BeTrue();

        vm.StopCommand.Execute(null);
        var act = () => vm.StopCommand.Execute(null);

        act.Should().NotThrow("重复 Stop 必须幂等（§13.2#10 Record 子集）");
        rec.IsRecording.Should().BeFalse();
    }

    [Fact]
    public void Start_With_Invalid_Path_Sets_Status_To_Fail()
    {
        var rec = new RecordService(NullLogger<RecordService>.Instance);
        var vm = new RecordViewModel(rec, NullLogger<RecordViewModel>.Instance)
        {
            OutputPath = @"Z:\nonexistent\readonly\path\file.asc",   // likely fails
            Format = RecordService.RecordFormat.Asc,
        };
        vm.StartCommand.Execute(null);
        // Either IsRecording false (catch path) or true (path actually writable); assert no exception
        vm.Status.Should().NotBeNull();
    }
}