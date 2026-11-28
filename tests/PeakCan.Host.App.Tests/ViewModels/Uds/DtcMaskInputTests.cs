using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

public sealed class DtcMaskInputTests
{
    private sealed class RecordingClient : UdsClient
    {
        public List<byte> Masks { get; } = new();
        public byte[] Response { get; set; } = [0x02, 0xFF];
        public RecordingClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }
        public override Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
        {
            Masks.Add(statusMask);
            return Task.FromResult(Response);
        }
    }

    /// <summary>
    /// 真正挂起在途读取的客户端：Masks 在调用当下记录，响应由测试手动放行，
    /// 用来验证「读取中改掩码不影响本次请求」不是靠 Task.FromResult 的同步完成假绿。
    /// </summary>
    private sealed class GatedMaskClient : UdsClient
    {
        public TaskCompletionSource<byte[]> Gate { get; private set; } = NewGate();
        public TaskCompletionSource Started { get; private set; } = NewStarted();
        public List<byte> Masks { get; } = new();

        public GatedMaskClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }), new UdsTimer()) { }

        public void Reset()
        {
            Gate = NewGate();
            Started = NewStarted();
        }

        private static TaskCompletionSource<byte[]> NewGate()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);

        private static TaskCompletionSource NewStarted()
            => new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
        {
            Masks.Add(statusMask);
            Started.TrySetResult();
            return await Gate.Task;
        }
    }

    [Theory]
    [InlineData("FF", true, 0xFF)]
    [InlineData("ff", true, 0xFF)]
    [InlineData("0x08", true, 0x08)]
    [InlineData(" 09 ", true, 0x09)]
    [InlineData("", false, 0)]
    [InlineData("   ", false, 0)]
    [InlineData("ZZ", false, 0)]
    [InlineData("123", false, 0)]
    [InlineData("100", false, 0)]
    public void Mask_Parsing_Is_Strict(string text, bool ok, byte expected)
    {
        DtcPanelViewModel.TryParseMask(text, out var mask, out var error).Should().Be(ok);
        if (ok) { mask.Should().Be(expected); error.Should().BeNull(); }
        else { error.Should().Be("掩码必须是最多 2 位十六进制（00-FF）"); }
    }

    [Fact]
    public void Default_Mask_Is_FF()
    {
        var vm = new DtcPanelViewModel(new RecordingClient());
        vm.MaskText.Should().Be("FF");
        vm.MaskError.Should().BeNull();
    }

    [Fact]
    public async Task Invalid_Mask_Blocks_The_Request_Entirely()
    {
        var client = new RecordingClient();
        var vm = new DtcPanelViewModel(client);

        vm.MaskText = "ZZ";
        await vm.ReadDtcsCommand.ExecuteAsync(null);

        client.Masks.Should().BeEmpty();
        vm.MaskError.Should().Be("掩码必须是最多 2 位十六进制（00-FF）");
    }

    [Fact]
    public async Task Mask_Is_Passed_Through_And_Editing_Mid_Flight_Does_Not_Affect_The_Request()
    {
        var client = new GatedMaskClient();
        var vm = new DtcPanelViewModel(client) { MaskText = "08" };

        var inflight = vm.ReadDtcsCommand.ExecuteAsync(null);
        await client.Started.Task;   // 先确认请求已真正进入客户端并挂起

        vm.MaskText = "0F";          // 读取中改掩码
        client.Gate.SetResult([0x02, 0xFF]);   // availability 0xFF
        await inflight;

        // 本次请求用的是发起时的快照；展示也读「最近一次成功使用的掩码」，不是输入框现值。
        client.Masks.Should().Equal((byte)0x08);
        vm.MaskDisplay.Should().Be("请求掩码 0x08 / ECU 支持 0xFF");

        // 下一次读取才使用新输入。
        client.Reset();
        var second = vm.ReadDtcsCommand.ExecuteAsync(null);
        await client.Started.Task;
        client.Gate.SetResult([0x02, 0xFF]);
        await second;

        client.Masks.Should().Equal((byte)0x08, (byte)0x0F);
    }

    [Fact]
    public async Task Availability_Is_Shown_But_Never_Filters_Locally()
    {
        var client = new RecordingClient
        {
            // 请求 0x08，ECU 支持掩码 0x01，仍返回 2 条 —— 不得本地过滤
            Response = [0x02, 0x01, 0x01, 0x00, 0xAB, 0x01, 0x02, 0x00, 0xCD, 0x02]
        };
        var vm = new DtcPanelViewModel(client) { MaskText = "08" };

        await vm.ReadDtcsCommand.ExecuteAsync(null);

        vm.Dtcs.Should().HaveCount(2);
        vm.AvailabilityMask.Should().Be(0x01);
        vm.MaskDisplay.Should().Be("请求掩码 0x08 / ECU 支持 0x01");
    }
}
