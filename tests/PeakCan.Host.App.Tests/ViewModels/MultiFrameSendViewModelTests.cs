using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Models;
using PeakCan.Host.App.Services.MultiFrame;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.Infrastructure.Channel;
using PeakCan.HIL.Core;
using Xunit;
using PeakCan.Host.Core;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// v2.1.0 MINOR: tests for the multi-frame send window's ViewModel.
/// Covers row add/remove/duplicate/move, mode switch (concurrent vs
/// sequential), iteration count, and Send command integration with
/// <see cref="SequenceSendService"/>.
/// </summary>
public sealed class MultiFrameSendViewModelTests
{
    /// <summary>Recording ICanChannel — reused from SequenceSendServiceTests pattern.</summary>
    private sealed class RecordingChannel : ICanChannel
    {
        public ChannelId Id { get; }
        public bool IsConnected { get; private set; }
        public List<CanFrame> Written { get; } = new();
        public RecordingChannel(ChannelId id) { Id = id; IsConnected = true; }
#pragma warning disable CS0067
        public event Action<CanFrame>? FrameReceived;
        // v3.16.9.4 PATCH: ICanChannel gained ReadLoopError event — unused
        // in this test fake, but must exist to satisfy the interface.
#pragma warning disable CS0067
        public event Action<ReadLoopError>? ReadLoopError;
#pragma warning restore CS0067
#pragma warning restore CS0067
        public Task<Result<Unit>> ConnectAsync(BaudRate baud, bool fd, CancellationToken ct = default)
        { IsConnected = true; return Task.FromResult(Result<Unit>.Ok(default)); }
        public Task DisconnectAsync(CancellationToken ct = default)
        { IsConnected = false; return Task.CompletedTask; }
        public ValueTask<Result<Unit>> WriteAsync(CanFrame frame, CancellationToken ct = default)
        { Written.Add(frame); return ValueTask.FromResult(Result<Unit>.Ok(default)); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static MultiFrameSendViewModel NewVm(out RecordingChannel ch, out PeakCan.Host.App.Services.SendService sendSvc)
    {
        ch = new RecordingChannel(ChannelId.None);
        sendSvc = new PeakCan.Host.App.Services.SendService(Microsoft.Extensions.Logging.Abstractions.NullLogger<PeakCan.Host.App.Services.SendService>.Instance);
        sendSvc.ActiveChannel = ch;
        var seqSvc = new SequenceSendService(sendSvc);
        return new MultiFrameSendViewModel(seqSvc);
    }

    [Fact]
    public void Ctor_SeedsWithOneRow()
    {
        var vm = NewVm(out _, out _);
        vm.Rows.Should().HaveCount(1);
        vm.Rows[0].Id.Should().Be((ushort)0x100);
        vm.Rows[0].DataHex.Should().Be("DEADBEEF");
    }

    // v2.x BUGFIX (批量发送重开 StackOverflow): the Sequential radio must
    // bind to its own IsSequential mirror, not an InverseBool(IsConcurrent)
    // TwoWay binding — the latter lets the RadioButton group's SetCurrentValue
    // round-trip ConvertBack into the shared source and oscillate forever.
    // These tests pin the mutual-exclusion contract that replaces the converter.

    [Fact]
    public void IsSequential_Defaults_Mirror_IsConcurrent()
    {
        var vm = NewVm(out _, out _);
        vm.IsConcurrent.Should().BeTrue();
        vm.IsSequential.Should().BeFalse();
    }

    [Fact]
    public void Checking_IsSequential_Clears_IsConcurrent()
    {
        var vm = NewVm(out _, out _);
        vm.IsSequential = true;
        vm.IsConcurrent.Should().BeFalse();
        vm.IsSequential.Should().BeTrue();
    }

    [Fact]
    public void Checking_IsConcurrent_Clears_IsSequential()
    {
        var vm = NewVm(out _, out _);
        vm.IsSequential = true;
        vm.IsConcurrent = true;
        vm.IsSequential.Should().BeFalse();
        vm.IsConcurrent.Should().BeTrue();
    }

    [Fact]
    public void Group_Uncheck_WriteBack_Of_False_Is_Ignored_Not_Flipping_Back()
    {
        // Mirrors RadioButton.UpdateRadioButtonGroup pushing false into the
        // unchecked radio's TwoWay binding: set_IsSequential(false) must be a
        // no-op (it cannot re-set IsConcurrent=true and start the oscillation).
        var vm = NewVm(out _, out _);
        vm.IsSequential = true;   // user picks Sequential -> IsConcurrent=false
        vm.IsSequential = false;  // group uncheck write-back
        vm.IsConcurrent.Should().BeFalse("a false write-back must be ignored, not flip back");
        vm.IsSequential.Should().BeTrue("IsSequential is the mirror of IsConcurrent, which is still false");
    }

    [Fact]
    public void Setting_IsConcurrent_Directly_Updates_IsSequential_Mirror()
    {
        // LibraryFlow.cs:50 sets IsConcurrent directly when loading a saved
        // sequence; the mirror must follow so the Sequential radio re-syncs.
        var vm = NewVm(out _, out _);
        vm.IsConcurrent = false;  // e.g. load a Sequential saved sequence
        vm.IsSequential.Should().BeTrue();
        vm.IsConcurrent = true;
        vm.IsSequential.Should().BeFalse();
    }

    [Fact]
    public void AddRowCommand_AppendsNewRow_AndSelectsIt()
    {
        var vm = NewVm(out _, out _);
        vm.AddRowCommand.Execute(null);
        vm.Rows.Should().HaveCount(2);
        vm.SelectedRow.Should().BeSameAs(vm.Rows[1]);
    }

    [Fact]
    public void RemoveRowCommand_RemovesSelectedRow()
    {
        var vm = NewVm(out _, out _);
        vm.SelectedRow = vm.Rows[0];
        vm.RemoveRowCommand.Execute(null);
        vm.Rows.Should().BeEmpty();
        vm.SelectedRow.Should().BeNull();
    }

    [Fact]
    public void DuplicateRowCommand_CopiesAllFields()
    {
        var vm = NewVm(out _, out _);
        var src = vm.Rows[0];
        src.IsExtended = true;
        src.IsFd = true;
        src.DataHex = "AABBCCDD";
        vm.SelectedRow = src;

        vm.DuplicateRowCommand.Execute(null);

        vm.Rows.Should().HaveCount(2);
        var dup = vm.Rows[1];
        dup.Id.Should().Be(src.Id);
        dup.DataHex.Should().Be("AABBCCDD");
        dup.IsExtended.Should().BeTrue();
        dup.IsFd.Should().BeTrue();
    }

    [Fact]
    public void MoveUp_DownCommand_ReordersRows()
    {
        var vm = NewVm(out _, out _);
        vm.AddRowCommand.Execute(null); vm.Rows[1].Id = 0x200;
        vm.AddRowCommand.Execute(null); vm.Rows[2].Id = 0x300;

        vm.SelectedRow = vm.Rows[2];
        vm.MoveUpCommand.Execute(null);
        vm.Rows.Select(r => r.Id).Should().Equal((ushort)0x100, (ushort)0x300, (ushort)0x200);

        vm.MoveDownCommand.Execute(null);
        vm.Rows.Select(r => r.Id).Should().Equal((ushort)0x100, (ushort)0x200, (ushort)0x300);
    }

    [Fact]
    public void ClearRowsCommand_EmptiesRows()
    {
        var vm = NewVm(out _, out _);
        vm.AddRowCommand.Execute(null);
        vm.Rows.Should().HaveCount(2);
        vm.ClearRowsCommand.Execute(null);
        vm.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task SendCommand_Concurrent_DispatchesAllFrames()
    {
        var vm = NewVm(out var ch, out _);
        vm.AddRowCommand.Execute(null); vm.Rows[^1].Id = 0x200;
        vm.AddRowCommand.Execute(null); vm.Rows[^1].Id = 0x300;
        vm.IsConcurrent = true;
        vm.Iterations = 2;

        await vm.SendCommand.ExecuteAsync(null);

        ch.Written.Should().HaveCount(6, "3 frames × 2 iterations");
        vm.StatusText.Should().Contain("Sent 6");
        vm.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task SendCommand_Sequential_FiresInOrder()
    {
        var vm = NewVm(out var ch, out _);
        vm.AddRowCommand.Execute(null); vm.Rows[^1].Id = 0x200;
        vm.AddRowCommand.Execute(null); vm.Rows[^1].Id = 0x300;
        vm.IsConcurrent = false;
        vm.DelayMs = 0;
        vm.Iterations = 1;

        await vm.SendCommand.ExecuteAsync(null);

        ch.Written.Select(f => f.Id.Raw).Should().Equal(0x100u, 0x200u, 0x300u);
    }

    [Fact]
    public async Task SendCommand_NoRows_SkipsSend_WithStatusMessage()
    {
        var vm = NewVm(out var ch, out _);
        vm.ClearRowsCommand.Execute(null);

        await vm.SendCommand.ExecuteAsync(null);

        ch.Written.Should().BeEmpty();
        vm.StatusText.Should().Contain("No frames");
    }

    [Fact]
    public async Task SendCommand_InvalidHexData_CountsAsRowFailure_DoesNotAbortSequence()
    {
        // v2.1.1 PATCH: the service does per-row TryBuildRow; an invalid
        // row counts as a failure but the sequence continues with the
        // remaining rows (per-row failure isolation). Pre-v2.1.1 the
        // VM did upfront pre-validation and aborted on the first error;
        // that behavior is gone because it broke mixed-raw-and-DBC
        // sequences where some rows are intentionally DBC-encoded
        // (no hex at all).
        var vm = NewVm(out var ch, out _);
        vm.Rows[0].DataHex = "ZZ";  // invalid hex
        vm.AddRowCommand.Execute(null);
        vm.Rows[1].DataHex = "AABB";  // valid
        vm.Rows[1].Id = 0x200;

        await vm.SendCommand.ExecuteAsync(null);

        ch.Written.Should().HaveCount(1,
            "only the valid row goes on the wire; invalid row is skipped");
        vm.StatusText.Should().Contain("failed");
    }

    [Fact]
    public void SendCommand_CanExecute_ReflectsIsRunning()
    {
        var vm = NewVm(out _, out _);
        vm.SendCommand.CanExecute(null).Should().BeTrue();
        vm.IsRunning = true;  // forces CanExecute re-eval
        vm.SendCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public void ProgressMax_TracksRowsCountTimesIterations()
    {
        var vm = NewVm(out _, out _);
        vm.AddRowCommand.Execute(null);
        vm.AddRowCommand.Execute(null);
        vm.Iterations = 5;
        vm.ProgressMax.Should().Be(15, "3 rows × 5 iterations");
    }

    /// <summary>
    /// v3.0.9 PATCH: mirror the v3.0.8 SendViewModel + v3.0.9
    /// DbcSendViewModel pattern — expose
    /// <see cref="RateLimitedSendService.RejectedFrameCount"/> as
    /// <see cref="MultiFrameSendViewModel.RateLimitRejectedCount"/>.
    /// Multi-frame is the highest-throughput caller (iterations ×
    /// frames per second), so a too-tight MaxFramesPerSecond cap is
    /// most likely to be noticed here.
    /// </summary>
    [Fact]
    public void RateLimitRejectedCount_Defaults_To_Zero_When_Provider_Null()
    {
        var vm = NewVm(out _, out _);
        vm.RateLimitRejectedCount.Should().Be(0);
    }

    [Fact]
    public void RateLimitRejectedCount_Updates_From_Provider_After_Poll()
    {
        var vm = NewVm(out _, out _);
        vm.RateLimitRejectedCount.Should().Be(0);

        // NewVm returns a VM with a null provider; swap in a controllable one.
        // Reflection of the private field avoids exposing a test-only setter.
        var sourceField = typeof(MultiFrameSendViewModel)
            .GetField("_getRejectedCount", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        long source = 5;
        sourceField!.SetValue(vm, (Func<long>)(() => source));
        vm.Poll();
        vm.RateLimitRejectedCount.Should().Be(5);
    }

    [Fact]
    public void RateLimitRejectedCount_Stays_Zero_When_Provider_Returns_Zero()
    {
        var vm = NewVm(out _, out _);
        vm.Poll();
        vm.Poll();
        vm.Poll();
        vm.RateLimitRejectedCount.Should().Be(0);
    }

    [Fact]
    public void RateLimitRejectedCount_Raises_PropertyChanged_Only_When_Count_Changes()
    {
        long source = 7;
        var vm = new MultiFrameSendViewModel(
            new SequenceSendService(new PeakCan.Host.App.Services.SendService(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PeakCan.Host.App.Services.SendService>.Instance)),
            dbcService: null,
            library: null,
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<MultiFrameSendViewModel>.Instance,
            rateLimitRejectedCountProvider: () => source);
        var initial = vm.RateLimitRejectedCount;
        initial.Should().Be(0);

        var changeCount = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.RateLimitRejectedCount))
                changeCount++;
        };

        vm.Poll();
        changeCount.Should().Be(1);
        vm.RateLimitRejectedCount.Should().Be(7);

        vm.Poll();
        changeCount.Should().Be(1);

        source = 12;
        vm.Poll();
        changeCount.Should().Be(2);
        vm.RateLimitRejectedCount.Should().Be(12);
    }

    // v3.1.1 PATCH: pins the computed RateLimitRejectedVisibility enum against
    // the count threshold (>0 → Visible, ==0 → Collapsed). Previously exercised
    // only indirectly via the OnRateLimitRejectedCountChanged PropertyChanged
    // event (Plan agent B3 follow-up from v3.1.0 review).
    [Fact]
    public void RateLimitRejectedVisibility_Tracks_Count_Threshold()
    {
        // count == 0 → Collapsed.
        var sut0 = new MultiFrameSendViewModel(
            new SequenceSendService(new PeakCan.Host.App.Services.SendService(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PeakCan.Host.App.Services.SendService>.Instance)),
            dbcService: null,
            library: null,
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<MultiFrameSendViewModel>.Instance,
            rateLimitRejectedCountProvider: () => 0L);
        sut0.Poll();
        sut0.RateLimitRejectedVisibility.Should().Be(System.Windows.Visibility.Collapsed);

        // count > 0 → Visible.
        var sut5 = new MultiFrameSendViewModel(
            new SequenceSendService(new PeakCan.Host.App.Services.SendService(
                Microsoft.Extensions.Logging.Abstractions.NullLogger<PeakCan.Host.App.Services.SendService>.Instance)),
            dbcService: null,
            library: null,
            logger: Microsoft.Extensions.Logging.Abstractions.NullLogger<MultiFrameSendViewModel>.Instance,
            rateLimitRejectedCountProvider: () => 5L);
        sut5.Poll();
        sut5.RateLimitRejectedVisibility.Should().Be(System.Windows.Visibility.Visible);
    }

    /// <summary>阻塞在第一次 SendAsync，直到测试放行；用来制造「Stop 时序列仍在跑」。</summary>
    private sealed class BlockingSendService : PeakCan.Host.App.Services.SendService
    {
        public TaskCompletionSource Started { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public BlockingSendService()
            : base(Microsoft.Extensions.Logging.Abstractions.NullLogger<PeakCan.Host.App.Services.SendService>.Instance)
        {
        }

        public override async ValueTask<Result<Unit>> SendAsync(
            CanFrame frame, CancellationToken ct = default)
        {
            Started.TrySetResult();
            await Release.Task.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return Result<Unit>.Ok(default);
        }
    }

    [Fact]
    public async Task StopAndWaitAsync_Waits_Until_The_Running_Sequence_Ends()
    {
        // 第 6 批：全局 Stop 不能只 Cancel 就报 Stopped；必须等运行任务收尾。
        var send = new BlockingSendService();
        var vm = new MultiFrameSendViewModel(new SequenceSendService(send));

        vm.SendCommand.Execute(null);
        await send.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var stop = vm.StopAndWaitAsync();
        stop.IsCompleted.Should().BeFalse("序列还在 SendAsync 里，Stop 不得提前返回");

        send.Release.TrySetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(5));

        vm.IsRunning.Should().BeFalse("运行任务收尾后 IsRunning 必须为 false");
    }

    [Fact]
    public async Task StopAndWaitAsync_Immediately_After_Start_Does_Not_Miss_The_Run_Task()
    {
        // spec §3.3：开始后立即 Stop 的竞态。_runDone 必须在第一个 await 前登记，
        // 否则 Stop 会以为「没在跑」直接返回。
        var send = new BlockingSendService();
        var vm = new MultiFrameSendViewModel(new SequenceSendService(send));

        vm.SendCommand.Execute(null);
        var stop = vm.StopAndWaitAsync();
        send.Release.TrySetResult();

        await stop.WaitAsync(TimeSpan.FromSeconds(5));
        vm.IsRunning.Should().BeFalse();
    }
}
