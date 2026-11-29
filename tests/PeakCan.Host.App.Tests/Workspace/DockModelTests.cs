using System.IO;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Docking;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class DockModelTests
{
    [Fact]
    public void Add_View_Creates_Root_Leaf()
    {
        var model = new DockModel();
        model.AddView("trace-a", null, DockSide.Center);

        model.Root.Should().BeOfType<DockLeaf>()
            .Which.ViewInstanceId.Should().Be("trace-a");
    }

    [Fact]
    public void Add_Second_View_Splits_And_Preserves_First()
    {
        var model = new DockModel();
        model.AddView("trace-a", null, DockSide.Center);
        model.AddView("trace-b", "trace-a", DockSide.Right);

        var split = model.Root.Should().BeOfType<DockSplit>().Subject;
        split.Orientation.Should().Be(DockOrientation.Horizontal);
        split.First.Should().BeOfType<DockLeaf>().Which.ViewInstanceId.Should().Be("trace-a");
        split.Second.Should().BeOfType<DockLeaf>().Which.ViewInstanceId.Should().Be("trace-b");
    }

    [Fact]
    public void Move_To_Tab_Keeps_Both_Views_In_Same_Tabs_Node()
    {
        var model = new DockModel();
        model.AddView("trace-a", null, DockSide.Center);
        model.AddView("trace-b", "trace-a", DockSide.Right);
        model.MoveToTab("trace-b", "trace-a");

        var tabs = model.Root.Should().BeOfType<DockTabs>().Subject;
        tabs.ViewInstanceIds.Should().Equal("trace-a", "trace-b");
        tabs.ActiveIndex.Should().Be(1);
    }

    [Fact]
    public void Float_Removes_From_Tree_And_Records_Floating_State()
    {
        var model = new DockModel();
        model.AddView("trace-a", null, DockSide.Center);
        model.AddView("trace-b", "trace-a", DockSide.Right);
        model.Float("trace-b", new FloatingState("trace-b", 100, 100, 800, 600));

        model.Root.Should().BeOfType<DockLeaf>().Which.ViewInstanceId.Should().Be("trace-a");
        model.FloatingWindows.Should().ContainSingle()
            .Which.Should().Be(new FloatingState("trace-b", 100, 100, 800, 600));
    }

    [Fact]
    public void DockBack_Reinserts_Floating_View()
    {
        var model = new DockModel();
        model.AddView("trace-a", null, DockSide.Center);
        model.AddView("trace-b", "trace-a", DockSide.Right);
        model.Float("trace-b", new FloatingState("trace-b", 100, 100, 800, 600));

        model.DockBack("trace-b", "trace-a", DockSide.Right);

        model.FloatingWindows.Should().BeEmpty();
        model.Root.Should().BeOfType<DockSplit>();
    }

    [Fact]
    public void Close_Last_View_Leaves_Empty_Model()
    {
        var model = new DockModel();
        model.AddView("trace-a", null, DockSide.Center);
        model.Close("trace-a");

        model.Root.Should().BeNull();
    }

    [Fact]
    public void Close_One_Of_Two_Tabs_Promotes_Survivor()
    {
        var model = new DockModel();
        model.AddView("trace-a", null, DockSide.Center);
        model.AddView("trace-b", "trace-a", DockSide.Right);
        model.MoveToTab("trace-b", "trace-a");
        model.Close("trace-a");

        model.Root.Should().BeOfType<DockLeaf>().Which.ViewInstanceId.Should().Be("trace-b");
    }

    [Fact]
    public void Serialize_RoundTrip_Preserves_Structure()
    {
        var model = new DockModel();
        model.AddView("trace-a", null, DockSide.Center);
        model.AddView("trace-b", "trace-a", DockSide.Right);
        model.AddView("signal.data", "trace-b", DockSide.Bottom);

        var json = model.Serialize();
        var restored = DockModel.Deserialize(json);

        restored.Serialize().Should().Be(json);
    }

    [Fact]
    public void Unknown_Node_Kind_Preserves_Raw_Json()
    {
        const string json = """
{"root":{"kind":"future-node","payload":{"x":1}},"floating":[]}
""";
        var model = DockModel.Deserialize(json);

        model.Root.Should().BeOfType<UnknownDockNode>();
        var roundTripped = model.Serialize();
        roundTripped.Should().Contain("\"future-node\"");
        roundTripped.Should().Contain("\"x\":1");
    }

    [Fact]
    public void Move_To_Unknown_Target_Throws_With_Clear_Message()
    {
        var model = new DockModel();
        model.AddView("trace-a", null, DockSide.Center);

        var act = () => model.MoveToTab("trace-b", "does-not-exist");

        act.Should().Throw<InvalidOperationException>().WithMessage("*does-not-exist*");
    }

    [Fact]
    public void Add_View_Failure_Keeps_Floating_State()
    {
        var model = new DockModel();
        model.AddView("trace-a", null, DockSide.Center);
        model.AddView("trace-b", "trace-a", DockSide.Right);
        model.Float("trace-b", new FloatingState("trace-b", 100, 100, 800, 600));

        var act = () => model.AddView("trace-b", "trace-a", DockSide.Center);

        act.Should().Throw<InvalidOperationException>();
        model.FloatingWindows.Should().ContainSingle()
            .Which.ViewInstanceId.Should().Be("trace-b");
    }

    [Fact]
    public void DockBack_Unknown_Target_Keeps_Floating_State()
    {
        var model = new DockModel();
        model.AddView("trace-a", null, DockSide.Center);
        model.AddView("trace-b", "trace-a", DockSide.Right);
        model.Float("trace-b", new FloatingState("trace-b", 100, 100, 800, 600));

        var act = () => model.DockBack("trace-b", "does-not-exist", DockSide.Right);

        act.Should().Throw<InvalidOperationException>().WithMessage("*does-not-exist*");
        model.FloatingWindows.Should().ContainSingle()
            .Which.ViewInstanceId.Should().Be("trace-b");
    }

    // ---------- 评审回归：语义修复的固化测试 ----------

    [Fact]
    public void Close_Tab_Before_Active_Shifts_Active_Left()
    {
        // tabs[a,b,c] 且 b 活跃；关闭更靠前的 a 后，焦点必须仍留在 b 上（新索引 0）。
        var model = DockModel.Deserialize(
            """{"root":{"kind":"tabs","viewInstanceIds":["a","b","c"],"activeIndex":1},"floating":[]}""");

        model.Close("a");

        var tabs = model.Root.Should().BeOfType<DockTabs>().Subject;
        tabs.ViewInstanceIds.Should().Equal("b", "c");
        tabs.ActiveIndex.Should().Be(0);
    }

    [Fact]
    public void Move_Within_Same_Tab_Group_Does_Not_Duplicate()
    {
        var model = new DockModel();
        model.AddView("a", null, DockSide.Center);
        model.AddView("b", "a", DockSide.Right);
        model.MoveToTab("b", "a");
        model.MoveToTab("a", "b");

        var tabs = model.Root.Should().BeOfType<DockTabs>().Subject;
        tabs.ViewInstanceIds.Should().Equal("b", "a");
        tabs.ActiveIndex.Should().Be(1);
    }

    [Fact]
    public void Move_View_Onto_Itself_Keeps_Tab_Order_And_Active()
    {
        var model = new DockModel();
        model.AddView("a", null, DockSide.Center);
        model.AddView("b", "a", DockSide.Right);
        model.MoveToTab("b", "a");

        model.MoveToTab("a", "a");

        var tabs = model.Root.Should().BeOfType<DockTabs>().Subject;
        tabs.ViewInstanceIds.Should().Equal("a", "b");
        tabs.ActiveIndex.Should().Be(1);
    }

    [Fact]
    public void Add_View_Beside_Tabbed_View_Keeps_Sibling_Tabs()
    {
        var model = new DockModel();
        model.AddView("a", null, DockSide.Center);
        model.AddView("b", "a", DockSide.Right);
        model.MoveToTab("b", "a");

        model.AddView("c", "a", DockSide.Right);

        var split = model.Root.Should().BeOfType<DockSplit>().Subject;
        split.First.Should().BeOfType<DockTabs>()
            .Which.ViewInstanceIds.Should().Equal("a", "b");
        split.Second.Should().BeOfType<DockLeaf>().Which.ViewInstanceId.Should().Be("c");
    }

    [Fact]
    public void Tabbing_A_Floating_View_Removes_Its_Floating_State()
    {
        var model = new DockModel();
        model.AddView("a", null, DockSide.Center);
        model.AddView("b", "a", DockSide.Right);
        model.Float("b", new FloatingState("b", 100, 100, 800, 600));

        model.MoveToTab("b", "a");

        model.FloatingWindows.Should().BeEmpty();
        model.Root.Should().BeOfType<DockTabs>()
            .Which.ViewInstanceIds.Should().Equal("a", "b");
    }

    [Fact]
    public void Deserialize_Rejects_Non_Object_Root_And_Floating_Entries()
    {
        var rootAct = () => DockModel.Deserialize("""{"root":"oops","floating":[]}""");
        rootAct.Should().Throw<InvalidDataException>();

        var floatingAct = () => DockModel.Deserialize("""{"root":null,"floating":["oops"]}""");
        floatingAct.Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Deserialize_Rejects_Missing_Required_Fields()
    {
        var leafAct = () => DockModel.Deserialize("""{"root":{"kind":"leaf"},"floating":[]}""");
        leafAct.Should().Throw<InvalidDataException>();

        var splitAct = () => DockModel.Deserialize(
            """{"root":{"kind":"split","orientation":"Horizontal","ratio":0.5,"first":{"kind":"leaf"},"second":{"kind":"leaf","viewInstanceId":"b"}},"floating":[]}""");
        splitAct.Should().Throw<InvalidDataException>();
    }
}
