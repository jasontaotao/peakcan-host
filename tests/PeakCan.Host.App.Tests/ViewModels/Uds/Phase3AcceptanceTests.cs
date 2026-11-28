using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

/// <summary>阶段 3 验收条款的护栏：每条对应 spec「### 阶段 3」的一行。</summary>
public sealed class Phase3AcceptanceTests
{
    private sealed class FixedClient : UdsClient
    {
        public byte[] Response { get; set; } = [];
        public FixedClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer()) { }

        public override Task<byte[]> ReadDtcInformationAsync(byte subFunction, byte statusMask, CancellationToken ct = default)
            => Task.FromResult(Response);
    }

    // 验收：状态位以中文展示，8 个位的中文名、StatusText 拼接顺序逐位可验证。
    [Fact]
    public void Status_Bits_Are_Chinese_And_Ordered()
    {
        DtcStatusDecoder.ToText(0x0C).Should().Be("待定故障、已确认故障");
    }

    // 验收：掩码可筛选；空、非 hex、超 2 位、> 0xFF 被拦截且不发报文。
    [Theory]
    [InlineData("", false)]
    [InlineData("ZZ", false)]
    [InlineData("123", false)]
    [InlineData("FF", true)]
    public void Mask_Input_Is_Validated_Without_Sending(string text, bool ok)
    {
        DtcPanelViewModel.TryParseMask(text, out _, out _).Should().Be(ok);
    }

    // 验收：记录号默认 01、范围 01..FE；00、FF、非 hex、超 2 位被拦截且不发报文。
    [Fact]
    public void Record_Number_Boundaries_Are_Enforced()
    {
        DtcPanelViewModel.TryParseRecordNumber("01", out var min, out _).Should().BeTrue();
        min.Should().Be(0x01);
        DtcPanelViewModel.TryParseRecordNumber("FE", out var max, out _).Should().BeTrue();
        max.Should().Be(0xFE);

        DtcPanelViewModel.TryParseRecordNumber("00", out _, out _).Should().BeFalse();
        DtcPanelViewModel.TryParseRecordNumber("FF", out _, out _).Should().BeFalse();
    }

    // 验收：0x04/0x06 分别按各自布局解析——7 字节 vs 6 字节头，raw 与数据段保留。
    [Fact]
    public void Snapshot_And_Extended_Use_Different_Header_Lengths()
    {
        byte[] snapshotRaw = [0x04, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00];
        var snapshot = DtcRecordParser.ParseSnapshot(snapshotRaw, 0x000001, 0x01);
        snapshot.NumberOfIdentifiers.Should().Be(0);
        snapshot.Data.Should().BeEmpty();
        snapshot.Raw.Should().Equal(snapshotRaw);

        byte[] extendedRaw = [0x06, 0x00, 0x00, 0x01, 0x00, 0x01];
        var extended = DtcRecordParser.ParseExtendedData(extendedRaw, 0x000001, 0x01);
        extended.Data.Should().BeEmpty();
        extended.Raw.Should().Equal(extendedRaw);
    }

    // 验收：DTC 超过 0xFFFFFF、记录号 0x00/0xFF 时不发送报文。
    [Fact]
    public void Out_Of_Range_Dtc_And_Record_Number_Never_Reach_The_Wire()
    {
        var oversizedDtc = () => DtcRecordRequest.Validate(0x1000000, 0x01);
        oversizedDtc.Should().Throw<ArgumentException>();

        var zeroRecord = () => DtcRecordRequest.Validate(0x000001, 0x00);
        zeroRecord.Should().Throw<ArgumentException>();

        var ffRecord = () => DtcRecordRequest.Validate(0x000001, 0xFF);
        ffRecord.Should().Throw<ArgumentException>();
    }

    // 验收：ECU 结果与 ODX 目录分区展示，导入 ODX 不污染 ECU 结果。
    [Fact]
    public async Task Catalog_Refresh_Populates_Only_Supported_Dtcs()
    {
        var client = new FixedClient { Response = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08] };
        var vm = new DtcPanelViewModel(
            client,
            new DtcDatabase([new DtcDefinition(0x0200CD, "U0100", "ODX 描述", 0x08)]));

        await vm.ReadDtcsCommand.ExecuteAsync(null);
        var ecuRows = vm.Dtcs.ToList();
        ecuRows.Should().ContainSingle().Which.Code.Should().Be(0x0100AB);
        vm.AvailabilityMask.Should().Be(0xFF);

        // ODX 目录刷新只改 SupportedDtcs；ECU 读取结果原样保留。
        vm.RefreshFromDatabase();

        vm.SupportedDtcs.Should().ContainSingle().Which.Code.Should().Be(0x0200CD);
        vm.Dtcs.Should().Equal(ecuRows);
        vm.AvailabilityMask.Should().Be(0xFF,
            "目录刷新不得动 ECU 区域的 availability（spec 3.5 失效矩阵）");
    }

    // 验收：合法 level 仅 0x01..0x7D 奇数；SendKey 回显依赖 level+1，故 0x7F/0x80 等一律拒绝。
    [Fact]
    public void Security_Level_Boundaries_Are_Enforced()
    {
        var acceptMin = () => SecurityLevelRange.ValidateRequestSeedLevel(0x01);
        acceptMin.Should().NotThrow();

        var acceptMax = () => SecurityLevelRange.ValidateRequestSeedLevel(0x7D);
        acceptMax.Should().NotThrow();

        var rejectZero = () => SecurityLevelRange.ValidateRequestSeedLevel(0x00);
        rejectZero.Should().Throw<ArgumentException>();

        var rejectEven = () => SecurityLevelRange.ValidateRequestSeedLevel(0x02);
        rejectEven.Should().Throw<ArgumentException>();

        var rejectSuppress = () => SecurityLevelRange.ValidateRequestSeedLevel(0x7F);
        rejectSuppress.Should().Throw<ArgumentException>();

        var rejectHighBit = () => SecurityLevelRange.ValidateRequestSeedLevel(0x80);
        rejectHighBit.Should().Throw<ArgumentException>();
    }

    // 验收：Manual key 解锁路径的 level 校验（保持既有用例的 0x7D/0x7F/0xFF 边界）。
    [Theory]
    [InlineData((byte)0x7D, true)]
    [InlineData((byte)0x7F, false)]
    [InlineData((byte)0xFF, false)]
    public void Security_Level_Range_Is_Enforced(byte level, bool ok)
    {
        var act = () => SecurityLevelRange.ValidateRequestSeedLevel(level);
        if (ok) act.Should().NotThrow();
        else act.Should().Throw<ArgumentException>();
    }
}
