using FluentAssertions;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Workspace.Context;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

public sealed class UdsEvidencePublishTests
{
    private static UdsTransaction Completed(
        uint frameId = 0x7E8, ushort channel = 0x51, ulong micros = 5_000_000UL, bool extended = false)
        => new(
            Index: 0, RequestSid: 0x22, RequestName: "读取 DID 0xF190",
            State: UdsTransactionState.Completed, Origin: UdsStackOrigin.Diagnostic,
            ResponseTimestampMicroseconds: micros,
            ResponseChannelHandle: channel,
            ResponseFrameIdRaw: frameId,
            ResponseFrameIsExtended: extended);

    [Fact]
    public void Selecting_A_Completed_Transaction_Publishes_Its_Response_Frame()
    {
        var context = new WorkspaceContext();
        using var publisher = new UdsSelectionPublisher(context, "uds.session");

        publisher.Publish(Completed());

        var evidence = context.SelectedEvidence;
        evidence.Should().NotBeNull();
        evidence!.Origin.Should().Be(EvidenceOrigin.Uds);
        evidence.FrameIdRaw.Should().Be(0x7E8);
        evidence.FrameIsExtended.Should().BeFalse();
        evidence.ChannelHandle.Should().Be(0x51);
        evidence.TimestampMicroseconds.Should().Be(5_000_000UL);
    }

    [Fact]
    public void A_Pending_Transaction_Publishes_No_Evidence()
    {
        var context = new WorkspaceContext();
        using var publisher = new UdsSelectionPublisher(context, "uds.session");

        var pending = Completed() with
        {
            State = UdsTransactionState.Pending,
            ResponseTimestampMicroseconds = null,
            ResponseChannelHandle = null,
            ResponseFrameIdRaw = null,
            ResponseFrameIsExtended = null,
        };
        publisher.Publish(pending);

        context.SelectedEvidence.Should().BeNull(
            "响应字段不全时不得构造假证据——用 0 兜底会让定位器报「尚未收到」，"
            + "而真实原因是「这条事务没有响应帧」");
    }

    [Fact]
    public void A_TimedOut_Transaction_Publishes_No_Evidence()
    {
        var context = new WorkspaceContext();
        using var publisher = new UdsSelectionPublisher(context, "uds.session");

        publisher.Publish(Completed() with
        {
            State = UdsTransactionState.TimedOut,
            ResponseTimestampMicroseconds = null,
            ResponseChannelHandle = null,
            ResponseFrameIdRaw = null,
            ResponseFrameIsExtended = null,
        });

        context.SelectedEvidence.Should().BeNull("超时事务没有响应帧可定位");
    }

    [Fact]
    public void An_Orphan_With_Extended_Frame_Publishes_The_Format()
    {
        var context = new WorkspaceContext();
        using var publisher = new UdsSelectionPublisher(context, "uds.session");

        publisher.Publish(Completed(frameId: 0x18DAF110, extended: true) with
        {
            State = UdsTransactionState.Orphan,
        });

        context.SelectedEvidence.Should().NotBeNull(
            "Orphan 恰恰最需要定位：查「这帧无主的 ECU 应答从哪来」");
        context.SelectedEvidence!.FrameIsExtended.Should().BeTrue(
            "格式必须一起发布——null 会让定位器跳过格式比较，选中同号异格式的帧");
    }

    public static TheoryData<string> Missing_Non_Format_Fields => new()
    {
        "ResponseChannelHandle",
        "ResponseTimestampMicroseconds",
        "ResponseFrameIdRaw",
    };

    /// <summary>
    /// 除格式外的三项坐标也必须逐项判空。**用 Completed 基底**——Pending/TimedOut 用例
    /// 在状态守卫就返回了，根本走不到字段检查，删掉判空它们照样绿。
    /// 这里每项单独缺失，才真正钉住「不许 `?? 0` 兜底」（计划 Blocking 4a）。
    /// </summary>
    [Theory]
    [MemberData(nameof(Missing_Non_Format_Fields))]
    public void A_Missing_Frame_Coordinate_Refuses_To_Publish(string missingField)
    {
        var context = new WorkspaceContext();
        using var publisher = new UdsSelectionPublisher(context, "uds.session");

        var transaction = missingField switch
        {
            "ResponseChannelHandle" => Completed() with { ResponseChannelHandle = null },
            "ResponseTimestampMicroseconds" => Completed() with { ResponseTimestampMicroseconds = null },
            "ResponseFrameIdRaw" => Completed() with { ResponseFrameIdRaw = null },
            _ => throw new ArgumentOutOfRangeException(nameof(missingField), missingField, "未知字段"),
        };

        publisher.Publish(transaction);

        context.SelectedEvidence.Should().BeNull(
            $"四字段缺一不可：{missingField} 为 null 时定位器无从匹配；"
            + "用 0 兜底会让它报「尚未出现在 Trace 窗口中」，而真实原因是「这条事务没有完整的响应身份」");
    }

    [Fact]
    public void A_Missing_Format_Refuses_To_Publish()
    {
        var context = new WorkspaceContext();
        using var publisher = new UdsSelectionPublisher(context, "uds.session");

        // 只有格式缺失，其余三项齐全——仍然必须拒绝。
        publisher.Publish(Completed() with { ResponseFrameIsExtended = null });

        context.SelectedEvidence.Should().BeNull(
            "四项缺一不可：FrameIsExtended 为 null 时 LocateTrace 的格式比较被整个跳过，"
            + "退化成三项匹配");
    }

    [Fact]
    public void Clearing_The_Selection_Clears_The_Evidence()
    {
        var context = new WorkspaceContext();
        using var publisher = new UdsSelectionPublisher(context, "uds.session");

        publisher.Publish(Completed());
        context.SelectedEvidence.Should().NotBeNull();

        publisher.Publish(null);

        context.SelectedEvidence.Should().BeNull("清空选中必须同步清证据，否则界面还亮着上一行");
    }

    [Fact]
    public void Clearing_The_Selection_Does_Not_Clear_Another_Publishers_Evidence()
    {
        var context = new WorkspaceContext();
        using var publisher = new UdsSelectionPublisher(context, "uds.session");
        var offline = new EvidenceRef(
            UdsOfflineFixtures.FingerprintA, 1, 200_000UL, UdsOfflineEvidence.ViewInstanceId,
            FrameIdRaw: 0x7E8, FrameIsExtended: false,
            Origin: EvidenceOrigin.UdsOffline, TransactionIndex: 1);
        context.PublishUdsEvidence(offline);

        publisher.Publish(null);

        context.SelectedEvidence.Should().BeSameAs(offline,
            "实时 UDS 清空自己的选中，不得冲掉离线发布器发布的证据");
    }

    [Fact]
    public void Clearing_The_Selection_Only_Clears_Its_Own_Evidence()
    {
        var context = new WorkspaceContext();
        using var publisher = new UdsSelectionPublisher(context, "uds.session");
        publisher.Publish(Completed());
        context.SelectedEvidence.Should().NotBeNull();

        var foreign = new EvidenceRef("other", 1, 1UL, "trace");
        context.PublishTraceEvidence(foreign);

        // 自己先前发布的证据已被别人的覆盖：清空不得误伤。
        publisher.Publish(null);
        context.SelectedEvidence.Should().BeSameAs(foreign,
            "自己已不再是当前证据的所有者，清空只该清自己的");

        // 重新选中自己的事务后，清空仍必须清掉自己发布的证据。
        publisher.Publish(Completed());
        context.SelectedEvidence.Should().NotBeNull();
        publisher.Publish(null);
        context.SelectedEvidence.Should().BeNull(
            "所有权凭证要随新发布更新——否则重新选中后永远清不掉");
    }

    [Fact]
    public void A_Disposed_Publisher_Stops_Publishing()
    {
        var context = new WorkspaceContext();
        var publisher = new UdsSelectionPublisher(context, "uds.session");
        publisher.Publish(Completed());
        var first = context.SelectedEvidence;

        publisher.Dispose();
        publisher.Publish(null);

        context.SelectedEvidence.Should().BeSameAs(first,
            "视图移除后发布者必须停止广播（否则会一直持有已关闭视图）");
    }
}
