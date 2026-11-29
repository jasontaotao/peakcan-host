using FluentAssertions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
// ImplicitUsings 带进 System.ValueType，与 DBC 的 ValueType 同名冲突（仓库既有约定用别名）。
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.Models.Bench;

public class BenchControlKindResolverTests
{
    // Signal 是位置记录（Name, StartBit, Length, Order, ValueType, Factor, Offset,
    // Min, Max, Unit, Receivers, ...），不支持对象初始化器；Length 是 byte。
    private static Signal NewSignal(
        string name = "S", byte length = 8, double min = 0, double max = 100,
        double factor = 1, string? valueTable = null)
        => new(name, 0, length, ByteOrder.LittleEndian, ValueType.Unsigned,
               factor, 0, min, max, "", Array.Empty<string>(),
               ValueTableName: valueTable);

    /// <summary>
    /// 全 14 组合（2 角色 × 7 形态）。逐个列而不是遍历枚举求期望值：
    /// 用公式算期望等于把实现抄一遍，实现错了测试也一起错。
    /// </summary>
    public static IEnumerable<object[]> AllRoleKindPairs()
    {
        foreach (var role in new[] { BenchCardRole.Ctrl, BenchCardRole.Mon })
            foreach (var kind in Enum.GetValues<BenchControlKind>())
                yield return new object[] { role, kind, Expected(role, kind) };
    }

    private static bool Expected(BenchCardRole role, BenchControlKind kind) => role switch
    {
        BenchCardRole.Ctrl => kind is BenchControlKind.Toggle or BenchControlKind.Enum
            or BenchControlKind.Slider or BenchControlKind.Numeric
            or BenchControlKind.Gauge or BenchControlKind.Bar,
        BenchCardRole.Mon => kind is BenchControlKind.Gauge or BenchControlKind.Bar
            or BenchControlKind.Trend,
        _ => false,
    };

    [Theory]
    [MemberData(nameof(AllRoleKindPairs))]
    public void IsAllowedFor_Matches_Role(BenchCardRole role, BenchControlKind kind, bool expected)
        => BenchControlKindResolver.IsAllowedFor(role, kind).Should().Be(expected);

    [Fact]
    public void IsAllowedFor_ControlRole_Accepts_All_Six_Forms()
    {
        // phase2 起控制卡也能选 Gauge/Bar（走可编辑控件，不是只读表盘）。
        // Trend 仍不允许：控制卡的趋势没有设值入口。
        BenchControlKindResolver.IsAllowedFor(BenchCardRole.Ctrl, BenchControlKind.Toggle).Should().BeTrue();
        BenchControlKindResolver.IsAllowedFor(BenchCardRole.Ctrl, BenchControlKind.Enum).Should().BeTrue();
        BenchControlKindResolver.IsAllowedFor(BenchCardRole.Ctrl, BenchControlKind.Slider).Should().BeTrue();
        BenchControlKindResolver.IsAllowedFor(BenchCardRole.Ctrl, BenchControlKind.Numeric).Should().BeTrue();
        BenchControlKindResolver.IsAllowedFor(BenchCardRole.Ctrl, BenchControlKind.Gauge).Should().BeTrue();
        BenchControlKindResolver.IsAllowedFor(BenchCardRole.Ctrl, BenchControlKind.Bar).Should().BeTrue();
        BenchControlKindResolver.IsAllowedFor(BenchCardRole.Ctrl, BenchControlKind.Trend).Should().BeFalse();
    }

    [Fact]
    public void IsAllowedFor_MonitorRole_Accepts_Exactly_Three_Graphical_Forms()
    {
        BenchControlKindResolver.IsAllowedFor(BenchCardRole.Mon, BenchControlKind.Gauge).Should().BeTrue();
        BenchControlKindResolver.IsAllowedFor(BenchCardRole.Mon, BenchControlKind.Bar).Should().BeTrue();
        BenchControlKindResolver.IsAllowedFor(BenchCardRole.Mon, BenchControlKind.Trend).Should().BeTrue();
        BenchControlKindResolver.IsAllowedFor(BenchCardRole.Mon, BenchControlKind.Toggle).Should().BeFalse();
        BenchControlKindResolver.IsAllowedFor(BenchCardRole.Mon, BenchControlKind.Enum).Should().BeFalse();
        BenchControlKindResolver.IsAllowedFor(BenchCardRole.Mon, BenchControlKind.Slider).Should().BeFalse();
        BenchControlKindResolver.IsAllowedFor(BenchCardRole.Mon, BenchControlKind.Numeric).Should().BeFalse();
    }

    [Theory]
    [InlineData(BenchCardRole.Ctrl, BenchControlKind.Slider, true)]
    [InlineData(BenchCardRole.Ctrl, BenchControlKind.Gauge, true)]
    [InlineData(BenchCardRole.Ctrl, BenchControlKind.Trend, false)]
    [InlineData(BenchCardRole.Mon, BenchControlKind.Gauge, true)]
    [InlineData(BenchCardRole.Mon, BenchControlKind.Slider, false)]
    public void IsAllowedFor_Rejects_Cross_Role_Forms(
        BenchCardRole role, BenchControlKind kind, bool expected)
        => BenchControlKindResolver.IsAllowedFor(role, kind).Should().Be(expected);

    [Theory]
    [InlineData(0, 100, true)]
    [InlineData(0, 0, false)]
    [InlineData(100, 0, false)]
    public void HasUsableRange_Requires_Finite_Ordered_Range(double min, double max, bool expected)
    {
        var signal = NewSignal(min: min, max: max);
        BenchControlKindResolver.HasUsableRange(signal).Should().Be(expected);
    }

    [Fact]
    public void HasUsableRange_False_For_Null_And_NonFinite()
    {
        BenchControlKindResolver.HasUsableRange(null).Should().BeFalse();
        BenchControlKindResolver.HasUsableRange(NewSignal(min: double.NaN, max: 100)).Should().BeFalse();
        BenchControlKindResolver.HasUsableRange(NewSignal(min: 0, max: double.PositiveInfinity)).Should().BeFalse();
    }

    [Fact]
    public void HasUsableRange_Ignores_Factor()
    {
        // 范围可用性与「能否发送」是两个口径：Factor=0 只是编码器发不出去，
        // 仪表照样画得出来。这条测试守住两者不串。
        BenchControlKindResolver.HasUsableRange(NewSignal(factor: 0)).Should().BeTrue();
    }

    [Fact]
    public void ResolveForCard_User_Choice_Wins_When_Compatible()
    {
        var signal = NewSignal();
        BenchControlKindResolver
            .ResolveForCard(BenchCardRole.Mon, signal, null, BenchControlKind.Gauge)
            .Should().Be(BenchControlKind.Gauge);
    }

    [Fact]
    public void ResolveForCard_Ctrl_With_Graphical_Choice_Keeps_Gauge()
    {
        // phase2 起控制卡可直接选表盘（渲染成可编辑表盘，不是只读的那个）。
        var signal = NewSignal(factor: 0.5);
        BenchControlKindResolver
            .ResolveForCard(BenchCardRole.Ctrl, signal, null, BenchControlKind.Gauge)
            .Should().Be(BenchControlKind.Gauge);
    }

    [Fact]
    public void ResolveForCard_Mon_With_Writable_Choice_Returns_Null()
    {
        // 监视卡选了控制形态（旧文件手改）：落回大号读回值
        var signal = NewSignal();
        BenchControlKindResolver
            .ResolveForCard(BenchCardRole.Mon, signal, null, BenchControlKind.Slider)
            .Should().BeNull();
    }

    [Fact]
    public void ResolveForCard_Mon_Without_Choice_Returns_Null()
    {
        BenchControlKindResolver
            .ResolveForCard(BenchCardRole.Mon, NewSignal(), null, null)
            .Should().BeNull();
    }

    [Fact]
    public void ResolveForCard_Ctrl_Without_Choice_Uses_Derived_Kind()
    {
        // 无用户选择时走 DBC 推导：Factor 含小数 → Slider。
        var signal = NewSignal(factor: 0.5);
        BenchControlKindResolver
            .ResolveForCard(BenchCardRole.Ctrl, signal, null, null)
            .Should().Be(BenchControlKind.Slider);
    }

    [Fact]
    public void ResolveForCard_Ctrl_Downgrades_Slider_On_Reversed_Range()
    {
        // Min > Max 时 WPF Slider 无法工作，必须降级为 Numeric。
        var signal = NewSignal(min: 100, max: 0, factor: 0.5);
        BenchControlKindResolver
            .ResolveForCard(BenchCardRole.Ctrl, signal, null, null)
            .Should().Be(BenchControlKind.Numeric);
    }

    [Fact]
    public void ResolveForCard_Ctrl_Keeps_Toggle_On_Reversed_Range()
    {
        // Toggle 不依赖上下限顺序，不该被连带降级。
        var signal = NewSignal(length: 1, min: 1, max: 0);
        BenchControlKindResolver
            .ResolveForCard(BenchCardRole.Ctrl, signal, null, null)
            .Should().Be(BenchControlKind.Toggle);
    }

    [Fact]
    public void ResolveForCard_Null_Signal_Short_Circuits_Without_Throwing()
    {
        // Resolve(null, …) 会 NRE；必须在 ResolveForCard 内短路
        BenchControlKindResolver
            .ResolveForCard(BenchCardRole.Ctrl, null, null, BenchControlKind.Gauge)
            .Should().Be(BenchControlKind.Numeric);
        BenchControlKindResolver
            .ResolveForCard(BenchCardRole.Mon, null, null, BenchControlKind.Gauge)
            .Should().BeNull();
    }
}
