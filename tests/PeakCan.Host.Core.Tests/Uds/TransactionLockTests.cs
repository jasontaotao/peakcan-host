using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.IsoTp;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

/// <summary>
/// Task 8：外层事务锁。保证「一次诊断事务」（如 0x27 握手整段）不会被另一条请求交叉；
/// TesterPresent 在事务期间跳过本 tick 而不是排队。
/// </summary>
public sealed class TransactionLockTests
{
    private static UdsClient NewClient() => new(
        new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
        new UdsTimer());

    private static (IsoTpLayer Iso, UdsClient Client) NewClientWithIso()
    {
        var iso = new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { });
        return (iso, new UdsClient(iso, new UdsTimer()));
    }

    /// <summary>
    /// 只 override 单帧 TesterPresent，用来数「本 tick 到底有没有真的发 0x3E」。
    /// </summary>
    private sealed class CountingTesterPresentClient : UdsClient
    {
        private int _sent;

        public CountingTesterPresentClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer())
        {
        }

        public int SentCount => Volatile.Read(ref _sent);

        public override Task TesterPresentAsync(
            bool suppressPosResponse = false, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _sent);
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// 只 override 事务内的单帧发送。真实的 <see cref="UdsClient.SendRequestAsync"/>
    /// 负责取事务锁，取到之后才进入这里；因此竞争方既走真实锁层次，又不会碰总线
    /// （否则要等满真实 P2 超时）。
    /// </summary>
    private sealed class TransactionOnlyDouble : UdsClient
    {
        public Action? OnInnerRequest { get; set; }

        public TransactionOnlyDouble() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer())
        {
        }

        internal override Task<byte[]> SendRequestInTransactionAsync(
            byte serviceId, byte[]? data, CancellationToken ct)
        {
            OnInnerRequest?.Invoke();
            return Task.FromResult(Array.Empty<byte>());
        }
    }

    [Fact]
    public async Task RunInTransaction_Blocks_A_Concurrent_Public_Request_Until_Released()
    {
        var client = new TransactionOnlyDouble();
        var order = new List<string>();
        client.OnInnerRequest = () => order.Add("inner");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = client.RunInTransactionAsync(async _ =>
        {
            order.Add("tx-start");
            entered.SetResult();
            await release.Task;
            order.Add("tx-end");
            return 0;
        }, CancellationToken.None);

        await entered.Task;

        var competingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var competing = Task.Run(async () =>
        {
            competingStarted.SetResult();
            await client.SendRequestAsync(0x3E, [0x00], CancellationToken.None);
        });

        await competingStarted.Task;
        // 给竞争方时间走到事务锁的等待点：真的取了锁的实现 200ms 内不会完成；
        // 去掉锁的实现会立刻跑进 SendRequestInTransactionAsync。
        await Task.Delay(200);

        competing.IsCompleted.Should().BeFalse("事务未释放前，竞争方必须被挡在事务锁外");
        order.Should().Equal("tx-start");    // 事务未释放前，竞争方不得进入

        release.SetResult();
        await holder;
        await competing;

        order.Should().Equal("tx-start", "tx-end", "inner");
        client.Dispose();
    }

    [Fact]
    public async Task Waiting_For_The_Transaction_Can_Be_Cancelled()
    {
        var client = NewClient();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = client.RunInTransactionAsync(async _ =>
        {
            entered.SetResult();
            await release.Task;
            return 0;
        }, CancellationToken.None);
        await entered.Task;

        using var cts = new CancellationTokenSource();
        var waiter = client.SendRequestAsync(0x3E, [0x00], cts.Token);
        cts.Cancel();

        await FluentActions.Awaiting(() => waiter).Should().ThrowAsync<OperationCanceledException>();

        release.SetResult();
        await holder;
        client.Dispose();
    }

    [Fact]
    public async Task Dispose_Releases_The_Transaction_Lock_Without_Throwing()
    {
        var client = NewClient();
        client.Dispose();

        await FluentActions.Awaiting(() => client.SendRequestAsync(0x3E, [0x00], CancellationToken.None))
            .Should().ThrowAsync<ObjectDisposedException>();

        // 事务锁本身也必须被释放：RunInTransactionAsync 只碰 _transactionLock，
        // 不碰 _requestLock。若 Dispose 漏掉 _transactionLock.Dispose()，这里会
        // 正常执行 body 并成功返回，而不是抛 ObjectDisposedException。
        await FluentActions.Awaiting(
                () => client.RunInTransactionAsync(_ => Task.FromResult(0), CancellationToken.None))
            .Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task ApplyTransportConfig_Is_Refused_While_A_Transaction_Is_Held()
    {
        var (iso, client) = NewClientWithIso();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = client.RunInTransactionAsync(async _ =>
        {
            entered.SetResult();
            await release.Task;
            return 0;
        }, CancellationToken.None);
        await entered.Task;

        var applied = client.TryApplyTransportConfig(
            new CanIdConfig { RequestId = 0x714, ResponseId = 0x760 }, out var error);

        applied.Should().BeFalse("事务持有期间不得改动寻址配置");
        error.Should().NotBeNullOrWhiteSpace("UI 要能显示具体原因");
        iso.Config.RequestId.Should().Be(0x7E0, "被拒绝的重配不得改动配置");
        iso.Config.ResponseId.Should().Be(0x7E8);

        var changed = false;
        client.TryChangeDiagnosticChannel(() => changed = true, out var reason).Should().BeFalse();
        reason.Should().NotBeNullOrWhiteSpace();
        changed.Should().BeFalse("事务期间不能切走诊断通道");

        release.SetResult();
        await holder;
        client.TryChangeDiagnosticChannel(() => changed = true, out _).Should().BeTrue();
        changed.Should().BeTrue();
        client.Dispose();
    }

    [Fact]
    public async Task ResetDiagnosticState_Does_Not_Reset_IsoTp_Mid_Transaction()
    {
        var (iso, client) = NewClientWithIso();
        // 前置条件：ISO-TP 正处于「多帧响应重组进行中」。
        var firstFrame = new IsoTpFrame(
            IsoTpFrameType.First, length: 20, data: new byte[] { 1, 2, 3, 4, 5, 6 });
        iso.ProcessFrame(new CanFrame(
            new CanId(0x7E8, FrameFormat.Standard),
            firstFrame.Encode(), FrameFlags.None, default, default));
        iso.RxInProgressForTesting.Should().BeTrue("前置条件：重组进行中");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = client.RunInTransactionAsync(async _ =>
        {
            entered.SetResult();
            await release.Task;
            return 0;
        }, CancellationToken.None);
        await entered.Task;

        client.ResetDiagnosticState();

        iso.RxInProgressForTesting.Should().BeTrue(
            "事务持有期间（两帧之间）不得复位 ISO-TP");

        release.SetResult();
        await holder;
        client.Dispose();
    }

    [Fact]
    public async Task S3_KeepAlive_Skips_Its_Tick_While_A_Transaction_Is_Held()
    {
        var client = new CountingTesterPresentClient();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = client.RunInTransactionAsync(async _ =>
        {
            entered.SetResult();
            await release.Task;
            return 0;
        }, CancellationToken.None);
        await entered.Task;

        // 走真实的 S3 保活定时器（UdsSession.StartS3KeepAlive -> TrySendTesterPresentAsync）。
        client.Session.StartS3KeepAlive(client, TimeSpan.FromMilliseconds(20));
        try
        {
            await Task.Delay(200);   // 足够跑过 10 个 tick
            client.SentCount.Should().Be(0,
                "事务持有期间 S3 keepalive 必须跳过本 tick，而不是排队");
        }
        finally
        {
            client.Session.StopS3KeepAlive();
        }

        release.SetResult();
        await holder;
        client.Dispose();
    }

    [Fact]
    public async Task TesterPresent_Skips_When_A_Transaction_Is_Held()
    {
        // 用计数 double：若跳过失效，本调用会立即「发出」而不是阻塞在真实 P2 上，
        // 断言才能干净地变红（真实 client 会排队等事务锁，测试只会挂住）。
        var client = new CountingTesterPresentClient();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = client.RunInTransactionAsync(async _ =>
        {
            entered.SetResult();
            await release.Task;
            return 0;
        }, CancellationToken.None);
        await entered.Task;

        var sent = await client.TrySendTesterPresentAsync(CancellationToken.None);

        sent.Should().BeFalse();             // 跳过本 tick，不排队
        client.SentCount.Should().Be(0, "跳过的 tick 不得真的发出 0x3E");

        release.SetResult();
        await holder;
        client.Dispose();
    }
}
