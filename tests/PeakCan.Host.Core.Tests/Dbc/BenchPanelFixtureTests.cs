using FluentAssertions;
using PeakCan.HIL.Core.Dbc;
using Xunit;

namespace PeakCan.Host.Core.Tests.Dbc;

public class BenchPanelFixtureTests
{
    private static string Fixture(string name)
        => System.IO.Path.Combine(AppContext.BaseDirectory, "TestData", "Dbc", name);

    [Fact]
    public void Demo_Dbc_Has_Toggle_Enum_And_Monitor_Candidates()
    {
        var doc = DbcParser.Parse(System.IO.File.ReadAllText(Fixture("bench-panel-demo.dbc"))).Value;
        doc.Should().NotBeNull("验收 fixture 必须能解析");
        var msg = doc!.Messages.Single(m => m.Name == "BMS_Status");

        msg.Signals.Should().HaveCount(9, "原有 7 个信号 + ContactorCtrl + ChargeState");
        msg.Signals.Should().Contain(s => s.Name == "ContactorCtrl" && s.Length == 1);
        msg.Signals.Should().Contain(s => s.Name == "ChargeState" && s.ValueTableName != null);
    }

    [Fact]
    public void Fd_Fixture_Declares_12_Byte_Message()
    {
        var doc = DbcParser.Parse(System.IO.File.ReadAllText(Fixture("bench-panel-fd-demo.dbc"))).Value;
        doc.Should().NotBeNull("FD fixture 必须能解析");

        doc!.Messages.Single(m => m.Name == "BMS_FdStatus").Dlc.Should().Be((byte)12);
    }
}
