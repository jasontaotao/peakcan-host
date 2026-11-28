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
}
