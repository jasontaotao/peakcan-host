using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

/// <summary>
/// 4e-3：AI 证据链接的「回到某一帧」（子 spec §5.4）。
/// <para>
/// 与 2b/4d 的定位链路共用匹配与文案，但有三个新增契约：
/// <list type="bullet">
///   <item>返回布尔结果，调用方据此决定是否报 <c>Located</c>；</item>
///   <item>按 <c>ViewInstanceId</c> 回到**产生证据的那个实例**，不跳到当前活动实例；</item>
///   <item>成功前必须让用户看见——激活目标实例，激活失败不写选中。</item>
/// </list>
/// </para>
/// </summary>
public class EvidenceLocatorFrameTests
{
    private sealed class Rig : IDisposable
    {
        public WorkspaceContext Context { get; } = new();
        public Dictionary<string, TraceViewModel> Instances { get; } = new(StringComparer.Ordinal);
        public List<string> Activated { get; } = new();
        public string? ActiveInstanceId { get; set; }
        public bool ActivateResult { get; set; } = true;
        public EvidenceLocator Locator { get; }

        public Rig(params string[] instanceIds)
        {
            foreach (var id in instanceIds) Instances[id] = new TraceViewModel();
            Locator = new EvidenceLocator(
                Context,
                id => Instances.TryGetValue(id, out var vm) ? vm : null,
                () => Instances.Keys.ToArray(),
                () => ActiveInstanceId,
                new SignalViewModel(),
                id =>
                {
                    Activated.Add(id);
                    return ActivateResult;
                });
        }

        public TraceViewModel Trace(string id = "trace") => Instances[id];

        public void Dispose() => Locator.Dispose();
    }

    private static void Append(TraceViewModel vm, uint id, ushort channel, ulong micros,
        bool extended = false)
        => vm.AppendBatchCore(new[]
        {
            new CanFrame(
                new CanId(id, extended ? FrameFormat.Extended : FrameFormat.Standard),
                new byte[] { 0x01 }, FrameFlags.None, new ChannelId(channel),
                Timestamp.FromMicroseconds(micros)),
        });

    private static EvidenceRef Anchor(uint id, ushort channel, ulong micros,
        string viewInstanceId = "trace", bool extended = false)
        => new("ses-001", channel, micros, viewInstanceId,
            FrameIdRaw: id, FrameIsExtended: extended);

    [Fact]
    public void A_Hit_Selects_The_Row_Activates_The_Instance_And_Syncs_Current_Evidence()
    {
        using var rig = new Rig("trace");
        Append(rig.Trace(), 0x7E8, 0x51, 5_000_000UL);

        var ok = rig.Locator.TryLocateFrame(Anchor(0x7E8, 0x51, 5_000_000UL), out var failure);

        ok.Should().BeTrue();
        failure.Should().BeNull();
        rig.Trace().SelectedEntry.Should().NotBeNull("定位成功的可见落点是选中目标行");
        rig.Activated.Should().ContainSingle().Which.Should().Be("trace",
            "只写选中不激活实例，用户停在 AI 页什么也看不到");
        rig.Context.SelectedEvidence.Should().NotBeNull(
            "回跳成功后当前证据必须同步，否则断连时的 unresolved 会按旧证据走");
        rig.Context.SelectedEvidence!.ViewInstanceId.Should().Be("trace");
    }

    [Fact]
    public void An_Empty_Buffer_Says_Not_Received_Yet()
    {
        using var rig = new Rig("trace");

        var ok = rig.Locator.TryLocateFrame(Anchor(0x7E8, 0x51, 5_000_000UL), out var failure);

        ok.Should().BeFalse();
        failure.Should().Contain("尚未出现", "空缓冲意味着该帧还没收到，等等就有");
        rig.Context.SelectedEvidence.Should().BeNull("失败不能留下当前证据");
    }

    [Fact]
    public void A_Different_Channel_Does_Not_Match()
    {
        using var rig = new Rig("trace");
        Append(rig.Trace(), 0x7E8, channel: 1, 5_000_000UL);

        var ok = rig.Locator.TryLocateFrame(Anchor(0x7E8, 0x51, 5_000_000UL), out var failure);

        ok.Should().BeFalse("通道不同就是不同的帧");
        failure.Should().Contain("尚未出现");
    }

    [Fact]
    public void Standard_And_Extended_With_Same_Numeric_Id_Do_Not_Match()
    {
        using var rig = new Rig("trace");
        Append(rig.Trace(), 0x7E8, 0x51, 5_000_000UL, extended: true);

        var ok = rig.Locator.TryLocateFrame(
            Anchor(0x7E8, 0x51, 5_000_000UL, extended: false), out _);

        ok.Should().BeFalse("标准/扩展同数值 ID 是两条不同的报文");
    }

    [Fact]
    public void A_Filtered_Frame_Says_It_Is_Hidden_By_The_Filter()
    {
        using var rig = new Rig("trace");
        Append(rig.Trace(), 0x100, 0x51, 1_000_000UL);
        Append(rig.Trace(), 0x200, 0x51, 2_000_000UL);
        rig.Trace().IdListText = "0x200";   // 只留 0x200，目标帧被隐藏

        var ok = rig.Locator.TryLocateFrame(Anchor(0x100, 0x51, 1_000_000UL), out var failure);

        ok.Should().BeFalse();
        failure.Should().Contain("过滤", "「被过滤」清过滤就有，与「已淘汰」必须分开");
    }

    [Fact]
    public void An_Evicted_Frame_Says_It_Was_Trimmed()
    {
        using var rig = new Rig("trace");
        // 缓冲里只有同 ID 更新帧：目标帧（更早的时间戳）已不在，且边界越过了它
        // ——「等不回来」，与「还没收到」必须分开。
        Append(rig.Trace(), 0x100, 0x51, 9_000_000UL);

        var ok = rig.Locator.TryLocateFrame(Anchor(0x100, 0x51, 1_000_000UL), out var failure);

        ok.Should().BeFalse();
        failure.Should().Contain("淘汰", "等不回来的与还没收到的必须分开说");
    }

    [Fact]
    public void Trace_Evidence_Returns_To_Its_Own_Instance_Not_The_Active_One()
    {
        using var rig = new Rig("trace", "trace#2");
        rig.ActiveInstanceId = "trace";
        Append(rig.Trace("trace#2"), 0x7E8, 0x51, 5_000_000UL);

        var ok = rig.Locator.TryLocateFrame(
            Anchor(0x7E8, 0x51, 5_000_000UL, viewInstanceId: "trace#2"), out var failure);

        ok.Should().BeTrue("证据来自 trace#2，链接就该回 trace#2");
        failure.Should().BeNull();
        rig.Activated.Should().ContainSingle().Which.Should().Be("trace#2",
            "要激活的是原实例，不是当前活动的 trace#1");
        rig.Trace("trace#2").SelectedEntry.Should().NotBeNull();
        rig.Trace("trace").SelectedEntry.Should().BeNull("不能把行选到别的实例里");
    }

    [Fact]
    public void A_Closed_Original_Instance_Fails_Explicitly()
    {
        using var rig = new Rig("trace");
        Append(rig.Trace("trace"), 0x7E8, 0x51, 5_000_000UL);

        var ok = rig.Locator.TryLocateFrame(
            Anchor(0x7E8, 0x51, 5_000_000UL, viewInstanceId: "trace#2"), out var failure);

        ok.Should().BeFalse("原实例已关闭时必须明确失败，不能悄悄换一个实例");
        failure.Should().Contain("追踪视图已关闭");
        rig.Trace("trace").SelectedEntry.Should().BeNull(
            "失败时不得在别的实例里留下选中——用户会以为定位成功了");
    }

    [Fact]
    public void An_Activation_Failure_Does_Not_Write_The_Selection()
    {
        using var rig = new Rig("trace");
        rig.ActivateResult = false;
        Append(rig.Trace(), 0x7E8, 0x51, 5_000_000UL);

        var ok = rig.Locator.TryLocateFrame(Anchor(0x7E8, 0x51, 5_000_000UL), out var failure);

        ok.Should().BeFalse("激活失败时用户看不到目标帧，不能报成成功");
        failure.Should().Contain("无法激活目标追踪视图");
        rig.Trace().SelectedEntry.Should().BeNull("失败时不写选中，避免「选中了但看不见」");
        rig.Context.SelectedEvidence.Should().BeNull();
    }

    [Fact]
    public void A_Null_Anchor_Throws_Instead_Of_Silently_Failing()
    {
        using var rig = new Rig("trace");

        var act = () => rig.Locator.TryLocateFrame(null!, out _);

        act.Should().Throw<ArgumentNullException>(
            "null 锚点是调用方的 bug，不该被吞成一条普通失败文案");
    }
}
