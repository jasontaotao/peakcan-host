using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// 2026-08-31 P4：统计面板（spec §5.7 / §10.5）。收起不刷 / 展开即刷 / Top20 排序 /
/// DBC 名 / <see cref="TraceViewModel.SetFilterToIdCommand"/> 写 ID 字段（覆盖语义）。
/// </summary>
public class TraceStatsTests
{
    private static CanFrame Frame(uint id = 0x100, FrameFormat format = FrameFormat.Standard)
        => new(new CanId(id, format), new byte[1], FrameFlags.None,
            ChannelId.None, Timestamp.FromMicroseconds(1_000_000UL));

    private static CanFrame FrameOn(ushort channel, uint id = 0x100,
        FrameFormat format = FrameFormat.Standard)
        => new(new CanId(id, format), new byte[1], FrameFlags.None,
            new ChannelId(channel), Timestamp.FromMicroseconds(1_000_000UL));

    private static DbcDocument Doc(params Message[] msgs) => new(
        "v1", Array.Empty<Node>(), msgs,
        msgs.ToDictionary(m => m.Id, m => m),
        new Dictionary<string, ValueTable>());

    private static Message ExtendedMsg(uint id, string name)
        => new(id | 0x8000_0000u, name, 8, "ECU", Array.Empty<Signal>(), false, null);

    // —— 收起不刷 ——

    [Fact]
    public void Stats_Not_Refreshed_When_Collapsed()
    {
        var vm = new TraceViewModel(); // StatsExpanded 默认 false（收起）
        vm.AppendBatchCore(new[] { Frame(0x100), Frame(0x200) });
        vm.StatsRows.Should().BeEmpty("收起时不刷统计");
    }

    // —— 展开即刷 ——

    [Fact]
    public void Stats_Refresh_On_Expand_And_On_Append_While_Expanded()
    {
        var vm = new TraceViewModel();
        vm.AppendBatchCore(new[] { Frame(0x100), Frame(0x200) });
        vm.StatsExpanded = true; // 展开瞬间刷一次
        vm.StatsRows.Should().HaveCount(2);

        // 展开状态下批次末刷新 → 新帧计入。
        vm.AppendBatchCore(new[] { Frame(0x100) });
        vm.StatsRows.Should().HaveCount(2);
        vm.StatsRows.Single(r => r.IdHex == "0x100").Count.Should().Be(2);
    }

    // —— Top20 排序（降序）——

    [Fact]
    public void Stats_Sorted_By_Count_Descending_Top20()
    {
        var vm = new TraceViewModel();
        var frames = new List<CanFrame>();
        for (int i = 0; i < 25; i++)
        {
            // ID 0x100 出现最多（25 次），其余各 1 次。
            frames.Add(Frame(0x100));
            if (i < 24) frames.Add(Frame((uint)(0x100 + i + 1)));
        }
        vm.AppendBatchCore(frames);
        vm.StatsExpanded = true;

        vm.StatsRows.Should().HaveCount(20, "Top-N 取 20");
        vm.StatsRows[0].IdHex.Should().Be("0x100", "计数最高者排第一");
        vm.StatsRows.Should().BeInDescendingOrder(r => r.Count);
    }

    // —— DBC 名解析 ——

    [Fact]
    public void Stats_Resolves_DbcName_From_Loaded_Dbc()
    {
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(Doc(ExtendedMsg(0x18EAFF00, "EEC1")));
        var vm = new TraceViewModel(dbc);

        vm.AppendBatchCore(new[] { Frame(0x18EAFF00, FrameFormat.Extended) });
        vm.StatsExpanded = true;

        vm.StatsRows.Single(r => r.IdHex == "0x18EAFF00").DbcName.Should().Be("EEC1");
    }

    [Fact]
    public void Stats_Separates_Standard_And_Extended_With_Same_Numeric_Id()
    {
        // 标准 0x100 与扩展 0x80000100 的 IdHex 都是 "0x100"，但 DBC 名
        // 必须各归各的——统计键要带格式。
        var std = new Message(0x100, "StdMsg", 8, "ECU",
            Array.Empty<Signal>(), false, null);
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(Doc(std, ExtendedMsg(0x100, "ExtMsg")));
        var vm = new TraceViewModel(dbc);

        vm.AppendBatchCore(new[]
        {
            Frame(0x100),
            Frame(0x100, FrameFormat.Extended),
        });
        vm.StatsExpanded = true;

        vm.StatsRows.Should().HaveCount(2);
        vm.StatsRows.Single(r => !r.IsExtended).DbcName.Should().Be("StdMsg");
        vm.StatsRows.Single(r => r.IsExtended).DbcName.Should().Be("ExtMsg");
    }

    [Fact]
    public void Stats_InPlace_Refresh_Does_Not_Mislabel_When_Formats_Swap()
    {
        // 两种格式的计数换位时，"ID 序列未变"的判据若只看 IdHex，会把计数
        // 原地写到另一格式的行上、名字却保持原样。必须比 (IdHex, 格式)。
        var std = new Message(0x100, "StdMsg", 8, "ECU",
            Array.Empty<Signal>(), false, null);
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(Doc(std, ExtendedMsg(0x100, "ExtMsg")));
        var vm = new TraceViewModel(dbc) { StatsExpanded = true };

        vm.AppendBatchCore(new[]
        {
            Frame(0x100),
            Frame(0x100),
            Frame(0x100, FrameFormat.Extended),
        });
        vm.StatsExpanded = false;
        vm.StatsExpanded = true;   // 强制刷新，绕开 500ms 节流
        vm.StatsRows[0].IsExtended.Should().BeFalse("标准帧计数 2 领先");

        vm.AppendBatchCore(new[]
        {
            Frame(0x100, FrameFormat.Extended),
            Frame(0x100, FrameFormat.Extended),
        });
        vm.StatsExpanded = false;
        vm.StatsExpanded = true;   // 强制刷新，走"序列变化"分支

        vm.StatsRows[0].IsExtended.Should().BeTrue("扩展帧计数 3 反超");
        vm.StatsRows[0].DbcName.Should().Be("ExtMsg");
        vm.StatsRows.Single(r => !r.IsExtended).DbcName.Should().Be("StdMsg");
    }

    [Fact]
    public void Stats_DbcName_Empty_When_No_Dbc()
    {
        var vm = new TraceViewModel();
        vm.AppendBatchCore(new[] { Frame(0x100) });
        vm.StatsExpanded = true;
        vm.StatsRows.Single().DbcName.Should().BeNull();
    }

    // —— SetFilterToId 写 ID 字段（覆盖语义）——

    [Fact]
    public void SetFilterToId_Overwrites_IdListText_And_Filters()
    {
        var vm = new TraceViewModel();
        vm.AppendBatchCore(new[] { Frame(0x100), Frame(0x200) });
        vm.StatsExpanded = true;
        var row = vm.StatsRows.Single(r => r.IdHex == "0x100");

        vm.SetFilterToIdCommand.Execute(row);

        vm.IdListText.Should().Be("0x100");
        vm.EntriesView.Count.Should().Be(1, "统计行设过滤 → 只显示该 ID");
    }

    /// <summary>
    /// 统计行「设为过滤」是"只看这个 ID"语义，必须顺手关掉会反转/并集的其它条件：
    /// 排除模式会把结果整体取反，DBC 消息名会把它的全部 ID 并进 allow-list。
    /// （与 <c>ShowOnlyThisId</c> / <c>ClearFilters</c> 同口径。）
    /// </summary>
    [Fact]
    public void SetFilterToId_Clears_Exclude_Mode_And_Dbc_Name()
    {
        var vm = new TraceViewModel();
        vm.AppendBatchCore(new[] { Frame(0x100), Frame(0x200) });
        vm.StatsExpanded = true;
        var row = vm.StatsRows.Single(r => r.IdHex == "0x100");

        vm.ExcludeMatch = true;
        vm.DbcMessageName = "SomeMessage";

        vm.SetFilterToIdCommand.Execute(row);

        vm.ExcludeMatch.Should().BeFalse("排除模式会把「只看这个 ID」整体反转");
        vm.DbcMessageName.Should().BeEmpty("DBC 名会并集扩 ID，与「只看」矛盾");
        vm.IdListText.Should().Be("0x100");
        vm.EntriesView.Cast<TraceEntry>().Should().ContainSingle()
          .Which.Id.Raw.Should().Be(0x100u, "最终只放行该 ID");
    }

    [Fact]
    public void SetFilterToId_Overrides_Previous_HandEntered_Ids()
    {
        var vm = new TraceViewModel();
        vm.AppendBatchCore(new[] { Frame(0x100), Frame(0x200), Frame(0x300) });
        vm.IdListText = "0x100,0x200";
        vm.EntriesView.Count.Should().Be(2);

        vm.StatsExpanded = true;
        var row = vm.StatsRows.Single(r => r.IdHex == "0x300");
        vm.SetFilterToIdCommand.Execute(row);

        vm.IdListText.Should().Be("0x300", "覆盖手填内容（刻意）");
        vm.EntriesView.Count.Should().Be(1);
    }

    [Fact]
    public void Stats_Splits_Same_Id_By_Channel()
    {
        var vm = new TraceViewModel();
        vm.AppendBatchCore(new[] { FrameOn(0x51), FrameOn(0x52), FrameOn(0x52) });
        vm.StatsExpanded = true;

        vm.StatsRows.Should().HaveCount(2, "Top-20 必须按 (通道, ID, 格式) 分行");
        var c51 = vm.StatsRows.Single(r => r.ChannelHandle == 0x51);
        c51.Count.Should().Be(1);
        c51.ChannelLabel.Should().Be("ch81");
        vm.StatsRows.Single(r => r.ChannelHandle == 0x52).Count.Should().Be(2);
    }

    [Fact]
    public void SetFilterToId_Also_Sets_ChannelFilter()
    {
        var vm = new TraceViewModel();
        vm.AppendBatchCore(new[] { FrameOn(0x51), FrameOn(0x52) });
        vm.StatsExpanded = true;
        var row = vm.StatsRows.Single(r => r.ChannelHandle == 0x52);

        vm.SetFilterToIdCommand.Execute(row);

        vm.ChannelFilter.Should().Be(new ChannelId(0x52));
        vm.IdListText.Should().Be("0x100");
    }
}
