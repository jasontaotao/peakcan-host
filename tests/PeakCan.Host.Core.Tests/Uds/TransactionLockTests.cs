using FluentAssertions;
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
    }

    [Fact]
    public async Task TesterPresent_Skips_When_A_Transaction_Is_Held()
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

        var sent = await client.TrySendTesterPresentAsync(CancellationToken.None);

        sent.Should().BeFalse();             // 跳过本 tick，不排队

        release.SetResult();
        await holder;
        client.Dispose();
    }
}
