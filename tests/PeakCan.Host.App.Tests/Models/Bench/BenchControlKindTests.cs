using FluentAssertions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using Xunit;
// ImplicitUsings 带进 System.ValueType，与 DBC 的 ValueType 同名冲突（仓库既有约定用别名）。
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.Models.Bench;

public class BenchControlKindTests
{
    private static Signal Sig(byte length = 8, double factor = 1, double min = 0, double max = 255,
        string? table = null, bool muxor = false)
        => new("S", 0, length, ByteOrder.LittleEndian, ValueType.Unsigned,
               factor, 0, min, max, "", Array.Empty<string>(),
               IsMultiplexor: muxor, ValueTableName: table);

    private static IReadOnlyDictionary<string, ValueTable> Tables(int count) =>
        new Dictionary<string, ValueTable>
        {
            ["T"] = new ValueTable("T", Enumerable.Range(0, count)
                .ToDictionary(i => (long)i, i => $"V{i}")),
        };

    [Fact]
    public void One_Bit_Is_Toggle()
        => BenchControlKindResolver.Resolve(Sig(length: 1), null).Should().Be(BenchControlKind.Toggle);

    [Fact]
    public void Value_Table_With_16_Entries_Is_Enum()
        => BenchControlKindResolver.Resolve(Sig(table: "T"), Tables(16)).Should().Be(BenchControlKind.Enum);

    [Fact]
    public void Value_Table_With_17_Entries_Falls_Through_To_Numeric()
        => BenchControlKindResolver.Resolve(Sig(table: "T"), Tables(17)).Should().Be(BenchControlKind.Numeric);

    [Fact]
    public void Fractional_Factor_Is_Slider()
        => BenchControlKindResolver.Resolve(Sig(factor: 0.1), null).Should().Be(BenchControlKind.Slider);

    [Fact]
    public void Integer_Factor_Is_Numeric()
        => BenchControlKindResolver.Resolve(Sig(factor: 1), null).Should().Be(BenchControlKind.Numeric);

    [Fact]
    public void Fractional_Factor_With_Constant_Range_Degrades_To_Numeric()
        => BenchControlKindResolver.Resolve(Sig(factor: 0.1, min: 5, max: 5), null)
            .Should().Be(BenchControlKind.Numeric);

    [Fact]
    public void Value_Table_Name_Without_Tables_Is_Numeric()
        => BenchControlKindResolver.Resolve(Sig(table: "T"), null).Should().Be(BenchControlKind.Numeric);

    [Fact]
    public void Empty_Value_Table_Is_Enum_And_InitialValue_Seeds_Min()
    {
        BenchControlKindResolver.Resolve(Sig(table: "T"), Tables(0)).Should().Be(BenchControlKind.Enum);
        BenchControlKindResolver.InitialValue(Sig(table: "T", min: 7, max: 9), BenchControlKind.Enum, null, Tables(0))
            .Should().Be(7);
    }

    [Fact]
    public void One_Bit_Wins_Over_Value_Table()
        => BenchControlKindResolver.Resolve(Sig(length: 1, table: "T"), Tables(4)).Should().Be(BenchControlKind.Toggle);

    [Fact]
    public void Zero_Range_Is_Not_Sendable_With_Reason()
    {
        BenchControlKindResolver.IsSendable(Sig(min: 0, max: 0), out var reason).Should().BeFalse();
        reason.Should().Contain("未声明范围");
    }

    [Fact]
    public void Zero_Factor_Is_Not_Sendable_With_Reason()
    {
        BenchControlKindResolver.IsSendable(Sig(factor: 0), out var reason).Should().BeFalse();
        reason.Should().Contain("Factor=0");
    }

    [Fact]
    public void Normal_Signal_Is_Sendable()
        => BenchControlKindResolver.IsSendable(Sig(), out _).Should().BeTrue();

    [Fact]
    public void Inverted_Range_Is_Not_Sendable_With_Reason()
    {
        BenchControlKindResolver.IsSendable(Sig(min: 100, max: 0), out var reason).Should().BeFalse();
        reason.Should().Contain("上下限写反");
    }

    [Fact]
    public void InitialValue_Prefers_Feedback_Clamped_Into_Range()
    {
        BenchControlKindResolver.InitialValue(Sig(min: 0, max: 100), BenchControlKind.Numeric, 42.5, null)
            .Should().Be(42.5);
        BenchControlKindResolver.InitialValue(Sig(min: 0, max: 100), BenchControlKind.Numeric, 999, null)
            .Should().Be(100);
    }

    [Fact]
    public void InitialValue_Inverted_Range_Feedback_Clamps_Without_Throwing()
        => BenchControlKindResolver.InitialValue(Sig(min: 100, max: 0), BenchControlKind.Numeric, 50, null)
            .Should().Be(50);

    [Fact]
    public void InitialValue_Inverted_Range_Without_Feedback_Uses_Lower_Bound()
        => BenchControlKindResolver.InitialValue(Sig(min: 100, max: 0), BenchControlKind.Numeric, null, null)
            .Should().Be(100);

    [Fact]
    public void InitialValue_Without_Feedback_Uses_Lower_Bound()
        => BenchControlKindResolver.InitialValue(Sig(min: 5, max: 100), BenchControlKind.Numeric, null, null)
            .Should().Be(5);

    [Fact]
    public void InitialValue_For_Toggle_Without_Feedback_Is_Zero()
        => BenchControlKindResolver.InitialValue(Sig(length: 1), BenchControlKind.Toggle, null, null)
            .Should().Be(0);

    [Fact]
    public void InitialValue_For_Enum_Without_Feedback_Prefers_Zero_Entry_Then_Min_Key()
    {
        var withZero = new Dictionary<string, ValueTable>
        {
            ["T"] = new ValueTable("T", new Dictionary<long, string> { [3] = "C", [0] = "A" }),
        };
        BenchControlKindResolver.InitialValue(Sig(table: "T"), BenchControlKind.Enum, null, withZero)
            .Should().Be(0);

        var noZero = new Dictionary<string, ValueTable>
        {
            ["T"] = new ValueTable("T", new Dictionary<long, string> { [3] = "C", [1] = "B" }),
        };
        BenchControlKindResolver.InitialValue(Sig(table: "T"), BenchControlKind.Enum, null, noZero)
            .Should().Be(1);
    }
}
