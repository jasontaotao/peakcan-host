using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.Services.Bench;
using PeakCan.Host.App.ViewModels.Bench;
using Xunit;
// ImplicitUsings 带进 System.ValueType，与 DBC 的 ValueType 同名冲突（仓库既有约定用别名）。
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.ViewModels.Bench;

public sealed class BenchPanelViewModelCollectionTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var file in _tempFiles)
        {
            try { if (File.Exists(file)) File.Delete(file); } catch { /* best effort */ }
        }
    }

    private string TempFile()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        _tempFiles.Add(path);
        return path;
    }

    private BenchPanelViewModel NewVm(string? tmpFile = null)
        => NewVm(Doc(StatusMsg(), CellVoltMsg(), MuxMsg()), tmpFile ?? TempFile());

    private static BenchPanelViewModel NewVm(DbcDocument doc, string file)
        => NewVm(dbc: NewServiceWith(doc), file);

    private static BenchPanelViewModel NewVm(DbcService dbc, string file)
    {
        // Task 16 起 VM 需要 scheduler / hub / send service：与 BenchPanelHarness 同构，
        // 但每个用例自带 DBC 文档（集合测试要控制报文形状）。
        var timers = new FakeTimerFactory();
        var sender = new FakeSendService { ActiveChannel = new StubChannel(new ChannelId(0x51)) };
        var hub = new BenchFrameHub();
        var scheduler = new BenchCyclicScheduler(
            timers, new DbcEncodeService(), sender, hub,
            NullLogger<BenchCyclicScheduler>.Instance);
        return new BenchPanelViewModel(
            dbc,
            new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, file),
            scheduler,
            hub,
            sender,
            NullLogger<BenchPanelViewModel>.Instance);
    }

    private static DbcService NewServiceWith(DbcDocument doc)
    {
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(doc);
        return dbc;
    }

    private static BenchPanelViewModel NewVmWithoutDbc(string file)
        // 不调用 SetCurrentForTests：模拟「面板先起来、DBC 后加载」。
        => NewVm(dbc: new DbcService(NullLogger<DbcService>.Instance), file);

    private static DbcDocument Doc(params Message[] messages)
        => new(
            Version: "",
            Nodes: Array.Empty<Node>(),
            Messages: messages,
            MessagesById: messages.ToDictionary(m => m.Id),
            ValueTables: new Dictionary<string, ValueTable>());

    private static Message StatusMsg()
        => Msg(0x3A1, "BMS_Status", ("SOC", 0, 16, 0.1, 0, 100), ("Fault", 16, 8, 1, 0, 255));

    private static Message CellVoltMsg()
        => Msg(0x3A2, "BMS_CellVolt", ("CellVolt", 0, 16, 0.1, 0, 5));

    private static Message MuxMsg()
        => new(0x3A3, "BMS_Mux", 8, "ECU", new[]
            {
                new Signal("Mode", 0, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
                    1, 0, 0, 3, "", Array.Empty<string>(), IsMultiplexor: true),
                new Signal("MuxA", 8, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
                    1, 0, 0, 255, "", Array.Empty<string>(), IsMultiplexed: true, MultiplexValue: 1),
                new Signal("MuxB", 16, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
                    1, 0, 0, 255, "", Array.Empty<string>(), IsMultiplexed: true, MultiplexValue: 3),
            },
            true, 0);

    private static Message Msg(uint id, string name, params (string n, ushort start, byte len, double factor, double min, double max)[] sigs)
        => new(id, name, 8, "ECU",
            sigs.Select(s => new Signal(s.n, s.start, s.len, ByteOrder.LittleEndian, ValueType.Unsigned,
                s.factor, 0, s.min, s.max, "", Array.Empty<string>())).ToArray(),
            false, null);

    [Fact]
    public void Adding_Two_Signals_From_Same_Message_Creates_One_Group()
    {
        var vm = NewVm();

        vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);

        vm.Groups.Should().HaveCount(1);
        vm.Groups[0].Cards.Should().HaveCount(2);
    }

    [Fact]
    public void Group_Order_Follows_First_Card_Addition()
    {
        var vm = NewVm();

        vm.AddSignals(new[] { (0x3A2u, "CellVolt") }, BenchCardRole.Ctrl);
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        vm.Groups.Select(g => g.MessageName).Should().Equal("BMS_CellVolt", "BMS_Status");
    }

    [Fact]
    public void Duplicate_Signal_Is_Not_Added_Twice_And_Is_Reported()
    {
        var vm = NewVm();
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        var result = vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Mon);

        vm.Groups[0].Cards.Should().HaveCount(1);
        vm.Groups[0].Cards[0].Role.Should().Be(BenchCardRole.Ctrl, "重复添加聚焦已有卡，不改角色");
        result.Skipped.Should().ContainSingle()
            .Which.Reason.Should().Be(AddSignalSkipReason.Duplicate);
    }

    [Fact]
    public void Unknown_Signal_Is_Reported_In_Result()
    {
        var vm = NewVm();

        var result = vm.AddSignals(new[] { (0x3A1u, "NoSuchSignal") }, BenchCardRole.Ctrl);

        vm.Groups.Should().BeEmpty();
        result.Skipped.Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new AddSignalSkip(0x3A1, "NoSuchSignal", AddSignalSkipReason.SignalNotFound));
    }

    [Fact]
    public void MoveUp_Stays_Within_Group()
    {
        var vm = NewVm();
        vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        var fault = vm.Groups[0].Cards[1];

        vm.MoveUp(fault);

        vm.Groups[0].Cards[0].SignalName.Should().Be("Fault");
    }

    [Fact]
    public void MoveUp_On_First_Card_Is_NoOp()
    {
        var vm = NewVm();
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        vm.MoveUp(vm.Groups[0].Cards[0]);

        vm.Groups[0].Cards[0].SignalName.Should().Be("SOC");
    }

    [Fact]
    public void MoveDown_Swaps_And_Last_Card_Is_NoOp()
    {
        var vm = NewVm();
        vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        var cards = vm.Groups[0].Cards;

        vm.MoveDown(cards[0]);

        cards.Select(c => c.SignalName).Should().Equal("Fault", "SOC");

        vm.MoveDown(cards[1]);

        var afterSwap = new[] { "Fault", "SOC" };
        cards.Select(c => c.SignalName).Should().Equal(afterSwap, "末位再下移是 no-op");
    }

    [Fact]
    public void Remove_Card_Drops_Empty_Group()
    {
        var vm = NewVm();
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        vm.Remove(vm.Groups[0].Cards[0]);

        vm.Groups.Should().BeEmpty();
    }

    [Fact]
    public void Group_ArmedCount_Notifies_When_Card_Is_Armed()
    {
        var vm = NewVm();
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        var group = vm.Groups[0];
        var raised = new List<string?>();
        group.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        group.Cards[0].IsArmed = true;

        raised.Should().Contain(nameof(BenchGroupViewModel.ArmedCount));
        group.ArmedCount.Should().Be(1);
    }

    [Fact]
    public void Layout_RoundTrip_Preserves_Cards_And_Period()
    {
        var file = TempFile();
        var vm = NewVm(file);
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        vm.PeriodMs = 250;

        var vm2 = NewVm(file);

        vm2.Groups.Should().HaveCount(1);
        vm2.Groups[0].Cards[0].SignalName.Should().Be("SOC");
        vm2.PeriodMs.Should().Be(250);
        vm2.Groups[0].Cards[0].IsArmed.Should().BeFalse("重启后全部未武装");
    }

    [Fact]
    public void Layout_RoundTrip_Preserves_Role_And_Group_Order()
    {
        var file = TempFile();
        var vm = NewVm(file);
        vm.AddSignals(new[] { (0x3A2u, "CellVolt") }, BenchCardRole.Mon);
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        vm.AddSignals(new[] { (0x3A1u, "Fault") }, BenchCardRole.Mon);
        vm.PeriodMs = 250;

        var vm2 = NewVm(file);

        vm2.Groups.Select(g => g.MessageName).Should().Equal("BMS_CellVolt", "BMS_Status");
        vm2.Groups[1].Cards.Select(c => c.SignalName).Should().Equal("SOC", "Fault");
        vm2.Groups[1].Cards.Select(c => c.Role).Should().Equal(BenchCardRole.Ctrl, BenchCardRole.Mon);
        vm2.Groups[0].Cards.Should().ContainSingle().Which.SignalName.Should().Be("CellVolt");
    }

    [Fact]
    public void Layout_RoundTrip_Preserves_Mux_Branch()
    {
        var file = TempFile();
        var vm = NewVm(file);
        vm.AddSignals(new[] { (0x3A3u, "MuxA") }, BenchCardRole.Ctrl);
        vm.Groups[0].HasMux.Should().BeTrue();
        vm.Groups[0].BranchOptions.Should().Equal((ushort)1, (ushort)3);
        vm.Groups[0].Branch.Should().Be((ushort)1, "缺省取最小 mux 值");

        vm.Groups[0].Branch = 3;
        vm.SaveLayout();

        var vm2 = NewVm(file);

        vm2.Groups[0].HasMux.Should().BeTrue();
        vm2.Groups[0].Branch.Should().Be((ushort)3, "分支值必须随布局往返");
    }

    [Fact]
    public void Period_Change_Without_Dbc_Does_Not_Erase_Saved_Cards()
    {
        var file = TempFile();
        var vm = NewVm(file);
        vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);

        // 无 DBC 启动：组建不出来，但改周期触发的保存不得把存档卡片清空。
        var noDbc = NewVmWithoutDbc(file);
        noDbc.Groups.Should().BeEmpty("没有 DBC 就无法物化组");
        noDbc.PeriodMs = 250;

        var reloaded = NewVm(file);

        reloaded.Groups.SelectMany(g => g.Cards).Select(c => c.SignalName)
            .Should().Equal("SOC", "Fault");
        reloaded.PeriodMs.Should().Be(250);
    }

    [Fact]
    public void Late_Dbc_AddSignal_Keeps_Saved_Card_And_New_Card()
    {
        var file = TempFile();
        var first = NewVm(file);
        first.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        // 先起面板（无 DBC），DBC 之后才加载：已有存档卡 + 新加卡都必须落盘。
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        var late = NewVm(dbc, file);
        late.Groups.Should().BeEmpty("构造时还没有 DBC");
        dbc.SetCurrentForTests(Doc(StatusMsg(), CellVoltMsg(), MuxMsg()));
        late.AddSignals(new[] { (0x3A2u, "CellVolt") }, BenchCardRole.Mon);

        var reloaded = NewVm(file);

        reloaded.Groups.SelectMany(g => g.Cards).Select(c => c.SignalName)
            .Should().Equal("SOC", "CellVolt");
    }

    [Fact]
    public void Deleting_Stopped_Group_Does_Not_Keep_Dead_State()
    {
        var file = TempFile();
        var vm = NewVm(file);
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        vm.Groups[0].IsStopped = true;
        vm.SaveLayout();

        vm.Remove(vm.Groups[0].Cards[0]);

        // 组已删除、没有槽位承载它：停止状态不得作为死状态继续写进布局。
        File.ReadAllText(file).Should().NotContain("BMS_Status");
    }

    [Fact]
    public void Rebuild_With_Missing_Message_Preserves_Unmatched_Card_On_Save()
    {
        var file = TempFile();
        var vm = NewVm(file);
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        vm.AddSignals(new[] { (0x3A2u, "CellVolt") }, BenchCardRole.Mon);

        // 重新加载时 DBC 少了一个报文：失配项必须留在存档里，而不是被下一次保存截断。
        var partial = NewVm(Doc(StatusMsg()), file);
        partial.Groups.SelectMany(g => g.Cards).Select(c => c.SignalName)
            .Should().Equal("SOC");
        partial.PeriodMs = 300;

        var reloaded = NewVm(file);

        reloaded.PeriodMs.Should().Be(300);
        reloaded.Groups.SelectMany(g => g.Cards)
            .Select(c => (c.SignalName, c.Role))
            .Should().Equal(("SOC", BenchCardRole.Ctrl), ("CellVolt", BenchCardRole.Mon));
    }
}
