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
}
