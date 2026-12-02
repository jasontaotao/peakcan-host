using FluentAssertions;
using PeakCan.Host.App.Workspace.Context;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

/// <summary>
/// <see cref="HandoffCoordinator"/> 的唯一职责是给快照生成稳定 ID（子 spec §4 末段）：
/// 同一选中重复 Handoff 得同一 ID（幂等），不同选中必不同。
/// <para>
/// 为什么 ID 必须幂等：AI 回答里的 <c>[[evidence:&lt;id&gt;]]</c> 要能反查到快照。
/// 同一帧被 Handoff 两次却得到两个 ID，用户点第二条链接时找不到对应的那份快照，
/// 而两份快照的内容其实一模一样。
/// </para>
/// </summary>
public class HandoffCoordinatorTests
{
    private static readonly HandoffSelectedObject Frame =
        new TraceSelected(0x7E8, false, 5_000_000UL, "DID_Read", "VIN");

    private static HandoffEvidence Build(
        HandoffOrigin origin = HandoffOrigin.Trace,
        string sourceId = "ses-001",
        HandoffSelectedObject? selected = null,
        ushort? channelHandle = 0x51)
        => HandoffCoordinator.CreateEvidence(
            origin, sourceId, resourceFingerprint: null, channelHandle: channelHandle,
            range: new TimeRange(5_000_000UL, 5_000_000UL),
            selected: selected ?? Frame,
            resources: Array.Empty<ResourceRef>(),
            anchor: null);

    [Fact]
    public void Same_Selection_Produces_The_Same_Id()
    {
        var first = Build();
        var second = Build();

        second.EvidenceId.Should().Be(first.EvidenceId,
            "同一选中重复 Handoff 必须幂等，否则回答里的链接会指向不存在的快照");
    }

    [Fact]
    public void Different_Selection_Produces_A_Different_Id()
    {
        var first = Build();
        var second = Build(selected: new TraceSelected(0x7E9, false, 5_000_000UL, "M", null));

        second.EvidenceId.Should().NotBe(first.EvidenceId);
    }

    [Fact]
    public void Different_Origin_Produces_A_Different_Id()
    {
        var trace = Build();
        var uds = Build(
            HandoffOrigin.Uds,
            selected: new UdsSelected(0, 0x22, "ReadDataByIdentifier", "Completed", null));

        uds.EvidenceId.Should().NotBe(trace.EvidenceId,
            "不同入口的同号选中不是同一份证据");
    }

    [Fact]
    public void Different_Source_Produces_A_Different_Id()
    {
        Build().EvidenceId.Should().NotBe(Build(sourceId: "ses-002").EvidenceId);
    }

    [Fact]
    public void Different_Channel_Produces_A_Different_Id()
    {
        // 同源两通道上同 ID 同微秒的帧是两条不同的证据。
        // 漏了通道，链接会跳到另一个通道的同号帧——用户看不出区别，但数据是错的。
        Build().EvidenceId.Should().NotBe(Build(channelHandle: 0x52).EvidenceId);
    }

    [Fact]
    public void MessageName_Does_Not_Change_The_Id()
    {
        // 4e-3 幂等：同一帧在「DBC 已加载」与「未加载」两种状态下 Handoff，
        // 必须是同一份证据。MessageName 只是描述，不是身份。
        var withName = Build(selected: new TraceSelected(0x7E8, false, 5_000_000UL, "DID_Read", null));
        var withoutName = Build(selected: new TraceSelected(0x7E8, false, 5_000_000UL, null, null));

        withoutName.EvidenceId.Should().Be(withName.EvidenceId,
            "同一帧带/不带 DBC 名字不该拆成两份快照——回答里的两条链接会有一条找不到");
    }

    [Fact]
    public void SignalName_Still_Participates_In_The_Id()
    {
        // 同帧不同信号是两条不同的证据（信号行 Handoff 的既有语义）。
        var frame = Build(selected: new TraceSelected(0x7E8, false, 5_000_000UL, "M", null));
        var signal = Build(selected: new TraceSelected(0x7E8, false, 5_000_000UL, "M", "VIN"));

        signal.EvidenceId.Should().NotBe(frame.EvidenceId);
    }

    [Fact]
    public void Id_Is_A_Short_Hex_Prefixed_Token()
    {
        var id = Build().EvidenceId;

        id.Should().StartWith("ev_");
        id.Should().MatchRegex("^ev_[0-9a-f]{12}$",
            "ID 要短到能嵌进提示词与链接，又够长到不会撞");
    }

    [Fact]
    public void Resources_Are_Defensively_Copied()
    {
        var mutable = new List<ResourceRef> { new("dbc", @"C:\db\ecu.dbc", "sha256:aa") };

        var evidence = HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Trace, "ses-001", null, 0x51, null, Frame, mutable, null);

        mutable.Add(new ResourceRef("odx", @"C:\odx\x.odx", null));
        mutable.Clear();

        evidence.Resources.Should().ContainSingle("快照必须冻结资源列表，调用方后续变更不得穿透");
    }

    [Fact]
    public void Unknown_Selected_Type_Fails_Fast_Instead_Of_Colliding()
    {
        // 新增 HandoffSelectedObject 子类型却忘了补 Describe 分支时，
        // 静默兜底会让所有同类型选中撞成同一个 ID。宁可当场报错。
        var act = () => HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Trace, "ses-001", null, 0x51, null, new UnknownSelected(), [], null);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private sealed record UnknownSelected : HandoffSelectedObject;

    [Fact]
    public void CreateEvidence_Carries_All_Fields_Through()
    {
        var anchor = new EvidenceRef("ses-001", 0x51, 5_000_000UL, "trace", 0x7E8, false);

        var evidence = HandoffCoordinator.CreateEvidence(
            HandoffOrigin.Uds, "ses-001", "sha256:bb", 0x52,
            new TimeRange(1UL, 9UL),
            new UdsSelected(3, 0x22, "ReadDataByIdentifier", "Completed", null),
            [new ResourceRef("odx", @"C:\odx\ecu.odx", "sha256:cc")],
            anchor);

        evidence.Origin.Should().Be(HandoffOrigin.Uds);
        evidence.SourceId.Should().Be("ses-001");
        evidence.ResourceFingerprint.Should().Be("sha256:bb");
        evidence.ChannelHandle.Should().Be((ushort)0x52);
        evidence.Range.Should().Be(new TimeRange(1UL, 9UL));
        evidence.Selected.Should().BeOfType<UdsSelected>();
        evidence.Resources.Should().ContainSingle().Which.Kind.Should().Be("odx");
        evidence.Anchor.Should().BeSameAs(anchor);
    }
}
