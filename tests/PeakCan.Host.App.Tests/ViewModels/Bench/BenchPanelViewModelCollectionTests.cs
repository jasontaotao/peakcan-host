using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.ViewModels.Bench;
using Xunit;
// ImplicitUsings 带进 System.ValueType，与 DBC 的 ValueType 同名冲突（仓库既有约定用别名）。
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.ViewModels.Bench;

public class BenchPanelViewModelCollectionTests
{
    private static (BenchPanelViewModel Vm, DbcDocument Doc) NewVm(string? tmpFile = null)
    {
        // DbcDocument 的 primary ctor 是 (Version, Nodes, Messages, MessagesById, ValueTables, ...)，
        // 且 AddSignals 走 MessagesById 查表，所以这里必须把索引也填上（brief 里的空字典会全部 miss）。
        var messages = new[]
        {
            Msg(0x3A1, "BMS_Status", ("SOC", 0, 16, 0.1, 0, 100), ("Fault", 16, 8, 1, 0, 255)),
            Msg(0x3A2, "BMS_CellVolt", ("CellVolt", 0, 16, 0.1, 0, 5)),
        };
        var doc = new DbcDocument(
            Version: "",
            Nodes: Array.Empty<Node>(),
            Messages: messages,
            MessagesById: messages.ToDictionary(m => m.Id),
            ValueTables: new Dictionary<string, ValueTable>());
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(doc);
        var store = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance,
            tmpFile ?? Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json"));
        var vm = new BenchPanelViewModel(dbc, store, NullLogger<BenchPanelViewModel>.Instance);
        return (vm, doc);
    }

    private static Message Msg(uint id, string name, params (string n, ushort start, byte len, double factor, double min, double max)[] sigs)
        => new(id, name, 8, "ECU",
            sigs.Select(s => new Signal(s.n, s.start, s.len, ByteOrder.LittleEndian, ValueType.Unsigned,
                s.factor, 0, s.min, s.max, "", Array.Empty<string>())).ToArray(),
            false, null);

    [Fact]
    public void Adding_Two_Signals_From_Same_Message_Creates_One_Group()
    {
        var (vm, _) = NewVm();

        vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);

        vm.Groups.Should().HaveCount(1);
        vm.Groups[0].Cards.Should().HaveCount(2);
    }

    [Fact]
    public void Group_Order_Follows_First_Card_Addition()
    {
        var (vm, _) = NewVm();

        vm.AddSignals(new[] { (0x3A2u, "CellVolt") }, BenchCardRole.Ctrl);
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        vm.Groups.Select(g => g.MessageName).Should().Equal("BMS_CellVolt", "BMS_Status");
    }

    [Fact]
    public void Duplicate_Signal_Is_Not_Added_Twice()
    {
        var (vm, _) = NewVm();
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Mon);

        vm.Groups[0].Cards.Should().HaveCount(1);
        vm.Groups[0].Cards[0].Role.Should().Be(BenchCardRole.Ctrl, "重复添加聚焦已有卡，不改角色");
    }

    [Fact]
    public void MoveUp_Stays_Within_Group()
    {
        var (vm, _) = NewVm();
        vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        var fault = vm.Groups[0].Cards[1];

        vm.MoveUp(fault);

        vm.Groups[0].Cards[0].SignalName.Should().Be("Fault");
    }

    [Fact]
    public void MoveUp_On_First_Card_Is_NoOp()
    {
        var (vm, _) = NewVm();
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        vm.MoveUp(vm.Groups[0].Cards[0]);

        vm.Groups[0].Cards[0].SignalName.Should().Be("SOC");
    }

    [Fact]
    public void Remove_Card_Drops_Empty_Group()
    {
        var (vm, _) = NewVm();
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        vm.Remove(vm.Groups[0].Cards[0]);

        vm.Groups.Should().BeEmpty();
    }

    [Fact]
    public void Layout_RoundTrip_Preserves_Role_And_Group_Order()
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var (vm, _) = NewVm(file);
            vm.AddSignals(new[] { (0x3A2u, "CellVolt") }, BenchCardRole.Mon);
            vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
            vm.AddSignals(new[] { (0x3A1u, "Fault") }, BenchCardRole.Mon);
            vm.PeriodMs = 250;

            var (vm2, _) = NewVm(file);

            vm2.Groups.Select(g => g.MessageName).Should().Equal("BMS_CellVolt", "BMS_Status");
            vm2.Groups[1].Cards.Select(c => c.SignalName).Should().Equal("SOC", "Fault");
            vm2.Groups[1].Cards.Select(c => c.Role).Should().Equal(BenchCardRole.Ctrl, BenchCardRole.Mon);
            vm2.Groups[0].Cards.Should().ContainSingle().Which.SignalName.Should().Be("CellVolt");
        }
        finally { try { File.Delete(file); } catch { } }
    }

    [Fact]
    public void Layout_RoundTrip_Preserves_Cards_And_Period()
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var (vm, _) = NewVm(file);
            vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
            vm.PeriodMs = 250;

            var (vm2, _) = NewVm(file);

            vm2.Groups.Should().HaveCount(1);
            vm2.Groups[0].Cards[0].SignalName.Should().Be("SOC");
            vm2.PeriodMs.Should().Be(250);
            vm2.Groups[0].Cards[0].IsArmed.Should().BeFalse("重启后全部未武装");
        }
        finally { try { File.Delete(file); } catch { } }
    }
}
