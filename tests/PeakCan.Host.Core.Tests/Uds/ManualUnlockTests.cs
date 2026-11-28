using FluentAssertions;
using PeakCan.HIL.Core.Uds.IsoTp;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

/// <summary>
/// Task 9：Manual 解锁必须是真正的 ISO 14229 握手——RequestSeed → SendKey，且两帧
/// 在**同一个事务**里完成，期间任何 0x10/0x19/0x3E 都不能插进来。
/// <para>
/// 这些用例只 override 事务内的单帧发送与事务边界，不碰真实传输：真实
/// <see cref="UdsClient.UnlockWithManualKeyAsync"/> 的校验/状态机全部照跑。
/// </para>
/// </summary>
public sealed class ManualUnlockTests
{
    /// <summary>用 override 捕获两帧顺序；不碰真实传输。</summary>
    private sealed class TwoFrameClient : UdsClient
    {
        public List<byte[]> Frames { get; } = new();
        public Func<byte[], byte[]>? Responder { get; set; }
        public bool InsideTransaction { get; private set; }

        /// <summary>进入 RunInTransactionAsync 的次数——用来证明一段握手只占一个事务。</summary>
        public int TransactionEntries { get; private set; }

        /// <summary>是否每一帧都是在事务内发出的（false = 有帧漏到了事务外）。</summary>
        public bool EveryFrameWasInTransaction { get; private set; } = true;

        public TwoFrameClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public TwoFrameClient(IKeyDerivationAlgorithm algorithm) : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            algorithm,
            new UdsTimer()) { }

        public override Task<byte[]> SendRequestAsync(
            byte serviceId, byte[]? data = null, CancellationToken ct = default)
            => SendRequestInTransactionAsync(serviceId, data, ct);

        internal override Task<byte[]> SendRequestInTransactionAsync(
            byte serviceId, byte[]? data, CancellationToken ct)
        {
            var frame = new byte[1 + (data?.Length ?? 0)];
            frame[0] = serviceId;
            data?.CopyTo(frame, 1);
            Frames.Add(frame);
            if (!InsideTransaction)
                EveryFrameWasInTransaction = false;
            return Task.FromResult(Responder?.Invoke(frame) ?? Array.Empty<byte>());
        }

        internal override async Task<T> RunInTransactionAsync<T>(
            Func<CancellationToken, Task<T>> body, CancellationToken ct)
        {
            InsideTransaction = true;
            TransactionEntries++;
            try { return await body(ct).ConfigureAwait(false); }
            finally { InsideTransaction = false; }
        }
    }

    /// <summary>RequestSeed 回显 level + 2 字节 seed；SendKey 回显 level+1。</summary>
    private static byte[] SeedResponder(byte[] frame) => frame[0] == 0x27 && frame.Length == 2
        ? new byte[] { frame[1], 0x11, 0x22 }   // echo level + 2-byte seed
        : new byte[] { frame[1] };               // SendKey echo

    [Fact]
    public async Task Manual_Unlock_Sends_RequestSeed_Then_SendKey_Inside_One_Transaction()
    {
        var client = new TwoFrameClient { Responder = SeedResponder };

        await client.UnlockWithManualKeyAsync(0x01, new byte[] { 0xAA, 0xBB });

        client.Frames.Should().HaveCount(2);
        client.Frames[0].Should().Equal(new byte[] { 0x27, 0x01 });
        client.Frames[1].Should().Equal(new byte[] { 0x27, 0x02, 0xAA, 0xBB });
        client.TransactionEntries.Should().Be(1, "整段握手只占一个事务");
        client.EveryFrameWasInTransaction.Should().BeTrue("两帧都必须在事务内发出");
        client.InsideTransaction.Should().BeFalse();    // 已释放
    }

    [Fact]
    public async Task TwoArg_Overload_Runs_The_Same_Seed_Then_Key_Order_In_One_Transaction()
    {
        // 二参数重载必须复用同一段 Core 握手主体（spec：两条路径保持同一顺序）。
        var algo = new FakeKeyDerivationAlgorithm();
        var client = new TwoFrameClient(algo) { Responder = SeedResponder };

        await client.SecurityAccessAsync(0x01, CancellationToken.None);

        client.Frames.Should().HaveCount(2);
        client.Frames[0].Should().Equal(new byte[] { 0x27, 0x01 });
        // seed [0x11, 0x22] XOR level 0x01 = [0x10, 0x23]
        client.Frames[1].Should().Equal(new byte[] { 0x27, 0x02, 0x10, 0x23 });
        client.TransactionEntries.Should().Be(1, "两条路径共用同一段 Core 握手主体，必须在一个事务里完成");
        client.EveryFrameWasInTransaction.Should().BeTrue();
        client.InsideTransaction.Should().BeFalse();
    }

    [Fact]
    public async Task Empty_Response_Is_A_Protocol_Error_And_Never_Sends_SendKey()
    {
        var client = new TwoFrameClient { Responder = _ => Array.Empty<byte>() };

        await FluentActions.Awaiting(() => client.UnlockWithManualKeyAsync(0x01, new byte[] { 0xAA }))
            .Should().ThrowAsync<UdsProtocolException>();

        client.Frames.Should().HaveCount(1);
        client.Security.IsAuthenticated(0x01).Should().BeFalse();
    }

    [Fact]
    public async Task Level_Only_Response_Is_A_Protocol_Error()
    {
        var client = new TwoFrameClient { Responder = f => new[] { f[1] } };   // 只有 level，零长度 seed

        await FluentActions.Awaiting(() => client.UnlockWithManualKeyAsync(0x01, new byte[] { 0xAA }))
            .Should().ThrowAsync<UdsProtocolException>();

        client.Frames.Should().HaveCount(1);
        client.Security.IsAuthenticated(0x01).Should().BeFalse();
    }

    [Fact]
    public async Task Wrong_Level_Echo_Is_A_Protocol_Error()
    {
        var client = new TwoFrameClient { Responder = _ => new byte[] { 0x02, 0x11, 0x22 } };

        await FluentActions.Awaiting(() => client.UnlockWithManualKeyAsync(0x01, new byte[] { 0xAA }))
            .Should().ThrowAsync<UdsProtocolException>();

        client.Frames.Should().HaveCount(1);
    }

    [Fact]
    public async Task All_Zero_Seed_Means_Already_Unlocked_And_Skips_SendKey()
    {
        var client = new TwoFrameClient { Responder = _ => new byte[] { 0x01, 0x00, 0x00 } };

        await client.UnlockWithManualKeyAsync(0x01, new byte[] { 0xAA });

        client.Frames.Should().HaveCount(1);
        client.Security.IsAuthenticated(0x01).Should().BeTrue();   // Core 授权状态同步
    }

    [Fact]
    public async Task SendKey_Response_Must_Echo_Level_Plus_One()
    {
        var client = new TwoFrameClient
        {
            Responder = f => f[0] == 0x27 && f.Length == 2
                ? new byte[] { f[1], 0x11 }
                : new byte[] { 0x09 },
        };

        var ex = await FluentActions.Awaiting(() => client.UnlockWithManualKeyAsync(0x01, new byte[] { 0xAA }))
            .Should().ThrowAsync<UdsProtocolException>();

        ex.Which.Message.Should().NotContain("AA", "key 字节绝不能出现在异常文案里");
        client.Security.IsAuthenticated(0x01).Should().BeFalse();
    }

    [Fact]
    public async Task SendKey_With_Extra_Bytes_Is_A_Protocol_Error()
    {
        var client = new TwoFrameClient
        {
            Responder = f => f[0] == 0x27 && f.Length == 2
                ? new byte[] { f[1], 0x11 }
                : new byte[] { f[1], 0x00 },
        };

        await FluentActions.Awaiting(() => client.UnlockWithManualKeyAsync(0x01, new byte[] { 0xAA }))
            .Should().ThrowAsync<UdsProtocolException>();
    }

    [Theory]
    [InlineData((byte)0x00)]
    [InlineData((byte)0x02)]
    [InlineData((byte)0x7F)]
    [InlineData((byte)0x80)]
    [InlineData((byte)0xFF)]
    public async Task Invalid_Levels_Never_Reach_The_Wire(byte level)
    {
        var client = new TwoFrameClient { Responder = SeedResponder };

        await FluentActions.Awaiting(() => client.UnlockWithManualKeyAsync(level, new byte[] { 0xAA }))
            .Should().ThrowAsync<ArgumentException>();

        client.Frames.Should().BeEmpty();
    }

    /// <summary>
    /// 锁定必须由真实机制驱动：成功解锁会 ResetLockout，所以「连成功三次」永远锁不上。
    /// 这里让 SendKey 腿连吃三次 NRC 0x35，第三次 RecordFailedAttempt 达到默认阈值 3。
    /// </summary>
    [Fact]
    public async Task Locked_Level_Sends_Nothing()
    {
        var client = new TwoFrameClient
        {
            Responder = frame => frame.Length == 2
                ? new byte[] { frame[1], 0x11 }
                : throw new UdsNegativeResponseException(0x27, UdsNegativeResponseCode.InvalidKey),
        };

        for (var i = 0; i < 3; i++)
        {
            await FluentActions.Awaiting(() => client.UnlockWithManualKeyAsync(0x01, new byte[] { 0xAA }))
                .Should().ThrowAsync<UdsNegativeResponseException>();
        }
        client.Security.IsLocked(0x01).Should().BeTrue("三次 SendKey 失败必须触发本地锁定");

        client.Frames.Clear();

        Func<Task> act = () => client.UnlockWithManualKeyAsync(0x01, new byte[] { 0xAA });

        await act.Should().ThrowAsync<UdsSecurityLockedException>();
        client.Frames.Should().BeEmpty("锁定后不得再向线上发任何报文（spec 3.6）");
    }
}
