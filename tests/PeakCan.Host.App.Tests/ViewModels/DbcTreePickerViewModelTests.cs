using FluentAssertions;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core.Dbc;
using Xunit;
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// v3.16.0 MINOR: tests for the DBC tree picker view-model used by
/// the + Add to watch… dialog.
/// </summary>
public class DbcTreePickerViewModelTests
{
    private static DbcDocument DocWithTwoMessages() => new(
        Version: "",
        Nodes: System.Array.Empty<Node>(),
        Messages: new[]
        {
            new Message(Id: 0x100, Name: "M_RPM", Dlc: 8, Sender: "ECU",
                Signals: new[]
                {
                    new Signal(Name: "RPM", StartBit: 0, Length: 16,
                               Order: ByteOrder.LittleEndian,
                               ValueType: ValueType.Unsigned,
                               Factor: 1.0, Offset: 0.0,
                               Min: 0, Max: 1000, Unit: "rpm",
                               Receivers: System.Array.Empty<string>()),
                    new Signal(Name: "Speed", StartBit: 16, Length: 16,
                               Order: ByteOrder.LittleEndian,
                               ValueType: ValueType.Unsigned,
                               Factor: 1.0, Offset: 0.0,
                               Min: 0, Max: 200, Unit: "kph",
                               Receivers: System.Array.Empty<string>()),
                },
                IsMultiplexed: false, MultiplexorSignalIndex: null),
            new Message(Id: 0x200, Name: "M_TEMP", Dlc: 8, Sender: "ECU",
                Signals: new[]
                {
                    new Signal(Name: "Temp", StartBit: 0, Length: 16,
                               Order: ByteOrder.LittleEndian,
                               ValueType: ValueType.Unsigned,
                               Factor: 1.0, Offset: 0.0,
                               Min: -50, Max: 200, Unit: "C",
                               Receivers: System.Array.Empty<string>()),
                },
                IsMultiplexed: false, MultiplexorSignalIndex: null),
        },
        MessagesById: new Dictionary<uint, Message>(),
        ValueTables: new Dictionary<string, ValueTable>());

    [Fact]
    public void BuildTree_WalksDbcMessages_AsHierarchicalTree()
    {
        var vm = new DbcTreePickerViewModel(DocWithTwoMessages());

        vm.Roots.Should().HaveCount(2);
        vm.Roots[0].MessageName.Should().Be("M_RPM");
        vm.Roots[0].Children.Should().HaveCount(2);  // RPM + Speed
        vm.Roots[1].MessageName.Should().Be("M_TEMP");
        vm.Roots[1].Children.Should().HaveCount(1);  // Temp
    }

    [Fact]
    public void BuildTree_NoDbcLoaded_LeavesTreeEmpty()
    {
        var vm = new DbcTreePickerViewModel(null);
        vm.Roots.Should().BeEmpty();
    }

    [Fact]
    public void ToggleSelection_AddsThenRemovesSignalFromSelection()
    {
        var vm = new DbcTreePickerViewModel(DocWithTwoMessages());
        var sigNode = vm.Roots[0].Children[0];

        vm.ToggleSelection(sigNode);
        vm.SelectedSignals.Should().ContainSingle();
        vm.ToggleSelection(sigNode);
        vm.SelectedSignals.Should().BeEmpty();
    }

    [Fact]
    public void ToggleSelection_MessageNode_TogglesMessageSelection()
    {
        var vm = new DbcTreePickerViewModel(DocWithTwoMessages());
        var msgNode = vm.Roots[0];  // message node, not signal

        vm.ToggleSelection(msgNode);

        vm.SelectedMessages.Should().ContainSingle().Which.Should().BeSameAs(msgNode);
        vm.SelectedSignals.Should().BeEmpty("报文选择不得混入信号选择");
        vm.GetSelectedMessages().Should().ContainSingle().Which.Should().Be((0x100u, "M_RPM"));

        vm.ToggleSelection(msgNode);
        vm.SelectedMessages.Should().BeEmpty();
    }

    [Fact]
    public void ToggleSelection_IgnoresMessageNodes_When_MessageSelection_Disabled()
    {
        // 台架面板入口关闭报文选择：它只消费信号，报文勾选会是选了也不生效的陷阱。
        var vm = new DbcTreePickerViewModel(
            DocWithTwoMessages(), allowMessageSelection: false);
        var msgNode = vm.Roots[0];

        msgNode.IsSelectable.Should().BeFalse("台架入口不提供报文复选框");
        vm.ToggleSelection(msgNode);

        vm.SelectedMessages.Should().BeEmpty();
        vm.SelectedSignals.Should().BeEmpty();
    }

    [Fact]
    public void MessageNodes_Are_Selectable_In_Watch_Mode_Only()
    {
        var watch = new DbcTreePickerViewModel(DocWithTwoMessages());
        watch.Roots[0].IsSelectable.Should().BeTrue();
        watch.Roots[0].Children[0].IsSelectable.Should().BeTrue("信号节点始终可选");

        var bench = new DbcTreePickerViewModel(DocWithTwoMessages(), allowMessageSelection: false);
        bench.Roots[0].IsSelectable.Should().BeFalse();
        bench.Roots[0].Children[0].IsSelectable.Should().BeTrue();
    }

    [Fact]
    public void GetSelectedTuples_ExcludesMessageSelections()
    {
        var vm = new DbcTreePickerViewModel(DocWithTwoMessages());
        vm.ToggleSelection(vm.Roots[0]);             // message
        vm.ToggleSelection(vm.Roots[0].Children[0]); // signal

        vm.GetSelectedTuples().Should().ContainSingle()
            .Which.Should().Be((0x100u, "RPM"));
        vm.GetSelectedMessages().Should().ContainSingle()
            .Which.Should().Be((0x100u, "M_RPM"));
    }

    [Fact]
    public void GetSelectedTuples_ReturnsCanIdAndSignalName()
    {
        var vm = new DbcTreePickerViewModel(DocWithTwoMessages());
        vm.ToggleSelection(vm.Roots[0].Children[0]);  // RPM
        vm.ToggleSelection(vm.Roots[0].Children[1]);  // Speed

        var tuples = vm.GetSelectedTuples();
        tuples.Should().HaveCount(2);
        tuples.Should().Contain((0x100u, "RPM"));
        tuples.Should().Contain((0x100u, "Speed"));
    }

    [Fact]
    public void GetSelectedTuples_Preserves_Format_For_Same_Numeric_Id()
    {
        // 标准 0x100 与扩展 0x80000100 的裸 ID 相同。picker 必须把 IDE 位
        // 传给 AddToWatch，否则下游只能二选一（会选错报文）。
        Signal Sig() => new(Name: "S", StartBit: 0, Length: 8,
            Order: ByteOrder.LittleEndian, ValueType: ValueType.Unsigned,
            Factor: 1.0, Offset: 0.0, Min: 0, Max: 255, Unit: "",
            Receivers: System.Array.Empty<string>());
        var std = new Message(Id: 0x100, Name: "M_STD", Dlc: 8, Sender: "ECU",
            Signals: new[] { Sig() }, IsMultiplexed: false, MultiplexorSignalIndex: null);
        var ext = new Message(Id: 0x80000100, Name: "M_EXT", Dlc: 8, Sender: "ECU",
            Signals: new[] { Sig() }, IsMultiplexed: false, MultiplexorSignalIndex: null);
        var doc = new DbcDocument(
            Version: "",
            Nodes: System.Array.Empty<Node>(),
            Messages: new[] { std, ext },
            MessagesById: new Dictionary<uint, Message>
            {
                [0x100] = std,
                [0x80000100] = ext,
            },
            ValueTables: new Dictionary<string, ValueTable>());
        var vm = new DbcTreePickerViewModel(doc);

        vm.ToggleSelection(vm.Roots[0].Children[0]);
        vm.ToggleSelection(vm.Roots[1].Children[0]);

        var tuples = vm.GetSelectedTuples();
        tuples.Should().HaveCount(2);
        tuples.Should().Contain((0x100u, "S"));
        tuples.Should().Contain((0x80000100u, "S"));
    }

    [Fact]
    public void DbcTreeNode_Matches_SearchFiltersByName()
    {
        var vm = new DbcTreePickerViewModel(DocWithTwoMessages());
        var rpmNode = vm.Roots[0].Children[0];

        rpmNode.Matches("").Should().BeTrue("empty search matches all");
        rpmNode.Matches("RPM").Should().BeTrue();
        rpmNode.Matches("rpm").Should().BeTrue("case-insensitive");
        rpmNode.Matches("Speed").Should().BeFalse();
    }
}