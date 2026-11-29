using FluentAssertions;
using PeakCan.Host.App.Models.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Models.Bench;

public class BenchPanelLayoutTests
{
    [Fact]
    public void Empty_Has_Default_Period_And_No_Cards()
    {
        BenchPanelLayout.Empty.PeriodMs.Should().Be(100);
        BenchPanelLayout.Empty.Cards.Should().BeEmpty();
        BenchPanelLayout.Empty.MuxBranches.Should().BeEmpty();
        BenchPanelLayout.Empty.StoppedGroups.Should().BeEmpty();
        BenchPanelLayout.Empty.CollapsedGroups.Should().BeEmpty();
    }

    [Fact]
    public void Card_Equality_Is_Value_Based()
    {
        var a = new BenchPanelCard(BenchCardRole.Ctrl, "BMS_Status", "SOC", 929u);
        var b = new BenchPanelCard(BenchCardRole.Ctrl, "BMS_Status", "SOC", 929u);

        a.Should().Be(b);
    }

    [Fact]
    public void Layout_Exposes_No_Armed_Or_PeriodicOn_Field()
    {
        // D5：武装与周期运行是会话状态，布局 DTO 故意不含这两个字段。
        var props = typeof(BenchPanelLayout).GetProperties().Select(p => p.Name).ToList();

        props.Should().NotContain("Armed");
        props.Should().NotContain("PeriodicOn");
        typeof(BenchPanelCard).GetProperties().Select(p => p.Name)
            .Should().NotContain("Armed");
    }

    // CA1861：常量数组只创建一次。
    private static readonly string[] OverlaySample = { "Fault", "Temp" };

    [Fact]
    public void Card_Carries_Overlay_Signals()
    {
        var card = new BenchPanelCard(
            BenchCardRole.Mon, "BMS_Status", "SOC", 0x3A1u,
            BenchControlKind.Trend, OverlaySample);

        card.OverlaySignals.Should().Equal("Fault", "Temp");
    }

    [Fact]
    public void Card_Overlay_Defaults_To_Null_For_Single_Signal()
    {
        var card = new BenchPanelCard(BenchCardRole.Mon, "BMS_Status", "SOC", 0x3A1u);

        card.OverlaySignals.Should().BeNull("v2 文件读进来天然是单信号");
    }

    [Fact]
    public void Layout_Carries_Palette_And_Window()
    {
        var layout = new BenchPanelLayout(
            100, Array.Empty<BenchPanelCard>(), new Dictionary<string, ushort>(),
            Array.Empty<string>(), Array.Empty<string>(),
            PaletteName: "InstrumentSoft", TrendWindowMs: 60_000);

        layout.PaletteName.Should().Be("InstrumentSoft");
        layout.TrendWindowMs.Should().Be(60_000);
    }
}
