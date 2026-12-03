using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.ViewModels.Xcp;
using PeakCan.Host.Core.Xcp.Abstractions;
using PeakCan.Host.Core.Xcp.Calibration;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Xcp;

/// <summary>
/// 第 5 批（XCP 工作区迁移）回放态写回守卫：
/// 回放 Tab 活动时拒绝新的下发/行内写值，零 DOWNLOAD；待确认清单不跨回放态保留；
/// 切回实时页恢复既有 S5 门禁。
/// <para>
/// 夹具复用 <see cref="XcpWritebackViewModelTests.Make"/> 的真实
/// <c>XcpMaster + MemorySlaveTransport + XcpTransportSpy</c>：去掉守卫后必须真的
/// 写出 DOWNLOAD 帧，否则「零写」断言就是假绿。
/// </para>
/// </summary>
public sealed class XcpReplayWriteGuardTests
{
    [Fact]
    public async Task Apply_In_Replay_Is_Rejected_With_Zero_Download()
    {
        var (_, slave, spy, _, vm, cals) = XcpWritebackViewModelTests.Make();
        vm.ParameterSetPath = XcpWritebackViewModelTests.NewParamFile(cals);
        vm.SetReplayActive(true);

        await vm.ApplyParameterSetCommand.ExecuteAsync(null);
        await vm.ApplyParameterSetCommand.ExecuteAsync(null);

        vm.StatusText.Should().Contain("回放页禁止写回");
        vm.PendingReport.Should().BeNull("回放态不产生待确认清单");
        spy.WriteCount.Should().Be(0,
            "守卫在取 master/对账之前返回，不能产生任何协议请求");
        slave.DownloadCount.Should().Be(0);
    }

    [Fact]
    public async Task WriteSingle_In_Replay_Is_Rejected_With_Zero_Traffic()
    {
        var (cards, slave, spy, _, vm, cals) = XcpWritebackViewModelTests.Make();
        var card = cards.Cards.First(c => c.Name == cals[0].Name);
        vm.SetReplayActive(true);

        var outcome = await vm.WriteSingleAsync(card, 200);

        outcome.Status.Should().Be(CalibrationWriteStatus.Rejected);
        outcome.Detail.Should().Contain("回放页禁止写回");
        spy.WriteCount.Should().Be(0);
        slave.DownloadCount.Should().Be(0);
    }

    [Fact]
    public async Task Entering_Replay_Discards_A_Pending_Confirmation()
    {
        var (_, slave, _, _, vm, cals) = XcpWritebackViewModelTests.Make();
        vm.ParameterSetPath = XcpWritebackViewModelTests.NewParamFile(cals);

        await vm.ApplyParameterSetCommand.ExecuteAsync(null);
        vm.PendingReport.Should().NotBeNull("前置：实时页首击已对账出差异");
        slave.DownloadCount.Should().Be(0);

        vm.SetReplayActive(true);
        vm.PendingReport.Should().BeNull("进入回放页必须取消待确认清单");
        vm.StatusText.Should().Contain("待确认的下发已取消");

        vm.SetReplayActive(false);
        await vm.ApplyParameterSetCommand.ExecuteAsync(null);
        slave.DownloadCount.Should().Be(0,
            "往返回放后旧确认失效——切回后的第一次点击必须重新对账");
        vm.PendingReport.Should().NotBeNull();

        await vm.ApplyParameterSetCommand.ExecuteAsync(null);
        slave.DownloadCount.Should().BeGreaterThan(0, "重新确认后第二击才写入");
    }

    [Fact]
    public async Task Switching_Back_To_Live_Restores_Writing()
    {
        var (_, slave, _, _, vm, cals) = XcpWritebackViewModelTests.Make();
        vm.ParameterSetPath = XcpWritebackViewModelTests.NewParamFile(cals);

        vm.SetReplayActive(true);
        vm.SetReplayActive(false);

        await vm.ApplyParameterSetCommand.ExecuteAsync(null);
        await vm.ApplyParameterSetCommand.ExecuteAsync(null);

        slave.DownloadCount.Should().BeGreaterThan(0,
            "切回实时页后必须解除守卫，按既有两阶段确认写入");
    }

    [Fact]
    public async Task Reconcile_Completing_Across_A_Replay_Excursion_Does_Not_Store_Pending()
    {
        BlockingUploadTransport? block = null;
        var (_, _, _, _, vm, cals) = XcpWritebackViewModelTests.Make(
            wrapTransport: inner => block = new BlockingUploadTransport(inner),
            commandTimeout: TimeSpan.FromSeconds(2));
        block.Should().NotBeNull();
        var transport = block!;
        vm.ParameterSetPath = XcpWritebackViewModelTests.NewParamFile(cals);

        var applyTask = vm.ApplyParameterSetCommand.ExecuteAsync(null);
        await transport.UploadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 对账还在 await 时快速进出回放页：完成时已在实时页，但本次对账必须作废。
        vm.SetReplayActive(true);
        vm.SetReplayActive(false);
        transport.Release.TrySetResult();

        await applyTask.WaitAsync(TimeSpan.FromSeconds(5));

        vm.PendingReport.Should().BeNull("跨越回放态的对账结果不得变成待确认清单");
        vm.StatusText.Should().Contain("回放");
    }

    [Fact]
    public void Repeated_Replay_State_Pushes_Are_No_Ops()
    {
        var (_, _, _, _, vm, _) = XcpWritebackViewModelTests.Make();
        vm.PendingReport = new CalibrationReconcileReport(
        [
            new CalibrationReconcileEntry("probe", 1, CalibrationEntryStatus.DiffFound, "", null),
        ]);

        vm.SetReplayActive(true);
        vm.PendingReport.Should().BeNull();
        vm.StatusText.Should().Contain("待确认的下发已取消");

        var epoch = Epoch(vm);
        vm.StatusText = "marker";
        vm.SetReplayActive(true);
        Epoch(vm).Should().Be(epoch, "重复 true 不是一次新的回放跃迁");
        vm.StatusText.Should().Be("marker", "重复 true 不得改写状态行");

        vm.SetReplayActive(false);
        vm.StatusText = "marker2";
        vm.SetReplayActive(false);
        vm.StatusText.Should().Be("marker2", "重复 false 无副作用");
    }

    [Fact]
    public void XcpViewModel_Pushes_Replay_State_To_Writeback()
    {
        var writeback = new XcpWritebackViewModel();
        var vm = new XcpViewModel(writeback: writeback);

        vm.SelectedMainTabIndex = XcpViewModel.ReplayTabIndex;
        vm.IsReplayTabActive.Should().BeTrue();
        writeback.IsReplayActive.Should().BeTrue();

        vm.SelectedMainTabIndex = 0;
        vm.IsReplayTabActive.Should().BeFalse();
        writeback.IsReplayActive.Should().BeFalse();
    }

    [Fact]
    public void XcpViewModel_Ignores_Transient_Negative_Tab_Index()
    {
        var writeback = new XcpWritebackViewModel();
        var vm = new XcpViewModel(writeback: writeback);

        vm.SelectedMainTabIndex = XcpViewModel.ReplayTabIndex;
        vm.SelectedMainTabIndex = -1;

        vm.SelectedMainTabIndex.Should().Be(XcpViewModel.ReplayTabIndex,
            "视觉树卸载的瞬态 -1 不是用户切换");
        vm.IsReplayTabActive.Should().BeTrue();
        writeback.IsReplayActive.Should().BeTrue("回放守卫不得被瞬态 -1 解除");
    }

    private static int Epoch(XcpWritebackViewModel vm)
        => (int)typeof(XcpWritebackViewModel)
            .GetField("_replayEpoch", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(vm)!;

    /// <summary>
    /// 阻塞第一个 UPLOAD 的 test-local 传输：转发链
    /// <c>XcpMaster → XcpTransportSpy → 本类 → MemorySlaveTransport</c>。
    /// <see cref="FrameReceived"/> 必须逐层回传，否则 master 收不到响应。
    /// </summary>
    private sealed class BlockingUploadTransport : IXcpTransport
    {
        private readonly IXcpTransport _inner;
        private int _blocked;

        public BlockingUploadTransport(IXcpTransport inner)
        {
            _inner = inner;
            _inner.FrameReceived += frame => FrameReceived?.Invoke(frame);
        }

        public event Action<CanFrame>? FrameReceived;
        public long FramesDropped => _inner.FramesDropped;
        public TaskCompletionSource UploadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<Result<Unit>> WriteAsync(CanFrame frame, CancellationToken ct = default)
        {
            if (frame.Data.Span[0] == 0xF5 && Interlocked.Exchange(ref _blocked, 1) == 0)
            {
                UploadStarted.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            return await _inner.WriteAsync(frame, ct).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
    }
}
