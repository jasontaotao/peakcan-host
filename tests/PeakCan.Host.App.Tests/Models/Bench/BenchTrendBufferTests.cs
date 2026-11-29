using FluentAssertions;
using PeakCan.Host.App.Models.Bench;

namespace PeakCan.Host.App.Tests.Models.Bench;

public class BenchTrendBufferTests
{
    [Fact]
    public void Empty_Buffer_Has_Zero_Count_And_Revision()
    {
        var buffer = new BenchTrendBuffer(4);
        buffer.Count.Should().Be(0);
        buffer.Revision.Should().Be(0);
        buffer.Capacity.Should().Be(4);
    }

    [Fact]
    public void Append_Increments_Count_And_Revision()
    {
        var buffer = new BenchTrendBuffer(4);
        buffer.Append(1000, 1.5, true);
        buffer.Append(1033, 2.5, true);

        buffer.Count.Should().Be(2);
        buffer.Revision.Should().Be(2);
    }

    [Fact]
    public void CopyTo_Emits_Oldest_First()
    {
        var buffer = new BenchTrendBuffer(4);
        buffer.Append(1000, 1.0, true);
        buffer.Append(1033, 2.0, true);
        buffer.Append(1066, 3.0, true);

        var destination = new BenchTrendSample[3];
        buffer.CopyTo(destination);

        destination.Select(s => s.Value).Should().Equal(1.0, 2.0, 3.0);
        destination.Select(s => s.TimestampMs).Should().Equal(1000L, 1033L, 1066L);
    }

    [Fact]
    public void Wrapping_Keeps_Newest_Samples_In_Time_Order()
    {
        var buffer = new BenchTrendBuffer(3);
        for (var i = 0; i < 5; i++) buffer.Append(1000 + i * 10, i, true);

        var destination = new BenchTrendSample[3];
        buffer.CopyTo(destination);

        // 容量 3，写入 5 个 → 保留最后 3 个
        destination.Select(s => s.Value).Should().Equal(2.0, 3.0, 4.0);
        buffer.Count.Should().Be(3);
    }

    [Fact]
    public void HasValue_False_Samples_Are_Stored_Verbatim()
    {
        var buffer = new BenchTrendBuffer(4);
        buffer.Append(1000, 1.0, true);
        buffer.Append(1033, double.NaN, false);

        var destination = new BenchTrendSample[2];
        buffer.CopyTo(destination);

        destination[1].HasValue.Should().BeFalse();
        destination[1].Value.Should().Be(double.NaN);
    }

    [Fact]
    public void Clear_Resets_Count_And_Bumps_Revision()
    {
        var buffer = new BenchTrendBuffer(4);
        buffer.Append(1000, 1.0, true);
        buffer.Append(1033, 2.0, true);
        var revisionBefore = buffer.Revision;

        buffer.Clear();

        buffer.Count.Should().Be(0);
        buffer.Revision.Should().BeGreaterThan(revisionBefore,
            "Clear 也必须推进 Revision，否则控件不知道要重绘成空曲线");
    }

    [Fact]
    public void CopyTo_Rejects_Too_Small_Destination()
    {
        var buffer = new BenchTrendBuffer(4);
        buffer.Append(1000, 1.0, true);
        buffer.Append(1033, 2.0, true);

        var act = () => buffer.CopyTo(new BenchTrendSample[1]);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Default_Capacity_Is_1024()
        => new BenchTrendBuffer().Capacity.Should().Be(1024);

    [Fact]
    public void Capacity_Must_Be_Positive()
    {
        var act = () => new BenchTrendBuffer(0);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Sample_Size_Is_24_Bytes()
        => System.Runtime.InteropServices.Marshal.SizeOf<BenchTrendSample>().Should().Be(24);

    [Fact]
    public void Indexer_Matches_CopyTo_Before_Wrap()
    {
        var buffer = new BenchTrendBuffer(4);
        for (var i = 0; i < 3; i++) buffer.Append(i * 10L, i, true);

        for (var i = 0; i < buffer.Count; i++)
            buffer[i].Should().Be(Snapshot(buffer)[i]);
    }

    [Fact]
    public void Indexer_Matches_CopyTo_After_Wrap()
    {
        // 环形缓冲写满后会回绕：_head 前移，_head + _count 超过 Capacity。
        // 索引器与 CopyTo 必须给出同一份「最旧在前」的顺序，否则游标读数会错位。
        var buffer = new BenchTrendBuffer(4);
        for (var i = 0; i < 7; i++) buffer.Append(i * 10L, i, true);   // 写入 7 个，容量 4 → 回绕

        buffer.Count.Should().Be(4, "前置条件：已写满并覆盖最旧");
        for (var i = 0; i < buffer.Count; i++)
        {
            buffer[i].Should().Be(Snapshot(buffer)[i],
                "回绕后索引器必须与 CopyTo 同序（第 {0} 项）", i);
            buffer[i].TimestampMs.Should().Be((3 + i) * 10L, "最旧的是第 3 个写入的样本");
        }
    }

    [Fact]
    public void Oldest_And_Latest_Timestamps_Are_Correct_After_Wrap()
    {
        var buffer = new BenchTrendBuffer(4);
        for (var i = 0; i < 7; i++) buffer.Append(i * 10L, i, true);

        buffer.OldestTimestampMs.Should().Be(30, "回绕后最旧是第 3 个写入的");
        buffer.LatestTimestampMs.Should().Be(60, "最新是第 6 个写入的");
    }

    [Fact]
    public void Timestamps_Are_Zero_On_Empty_Buffer()
    {
        var buffer = new BenchTrendBuffer(4);
        buffer.OldestTimestampMs.Should().Be(0);
        buffer.LatestTimestampMs.Should().Be(0);
    }

    private static BenchTrendSample[] Snapshot(BenchTrendBuffer buffer)
    {
        var span = new BenchTrendSample[buffer.Count];
        buffer.CopyTo(span);
        return span;
    }
}
