using FluentAssertions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.ViewModels.Bench;
using Xunit;
// ImplicitUsings 带进 System.ValueType，与 DBC 的 ValueType 同名冲突（仓库既有约定用别名）。
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.ViewModels.Bench;

public class BenchCardViewModelTests
{
    private static Signal Sig(string name = "SOC", byte length = 8, double min = 0, double max = 100,
        double factor = 1)
        => new(name, 0, length, ByteOrder.LittleEndian, ValueType.Unsigned,
                factor, 0, min, max, "%", Array.Empty<string>());

    [Fact]
    public void New_Card_Is_Unarmed_And_Takes_Feedback_As_Initial_Value()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "BMS_Status", "SOC", Sig(), null, feedback: 40.1);

        card.IsArmed.Should().BeFalse("D5：新卡默认未武装");
        card.Value.Should().Be(40.1);
    }

    [Fact]
    public void Armed_Toggle_Raises_Change_Event()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", Sig(length: 1, max: 1), null, null);
        var raised = 0;
        card.ValueOrArmChanged += (_, _) => raised++;

        card.IsArmed = true;

        raised.Should().Be(1);
    }

    [Fact]
    public void Feedback_Not_In_Value_Table_Shows_Raw_Undefined()
    {
        var tables = new Dictionary<string, ValueTable>
        {
            ["T"] = new ValueTable("T", new Dictionary<long, string> { [0] = "Idle", [1] = "Run" }),
        };
        var sig = Sig("State", length: 8) with { ValueTableName = "T" };
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "State", sig, tables, null);

        card.ApplyFeedback(7, ageMs: 120);

        card.FeedbackText.Should().Contain("未定义");
        card.FeedbackText.Should().Contain("7");
    }

    [Fact]
    public void Feedback_Not_Received_Shows_Placeholder_And_Keeps_Last_Value()
    {
        var card = new BenchCardViewModel(BenchCardRole.Mon, "M", "SOC", Sig(), null, null);
        card.ApplyFeedback(12, ageMs: 100);

        card.MarkStale();

        card.FeedbackValue.Should().Be(12, "停更不归零");
        card.FeedbackText.Should().Contain("未收到");
    }

    [Fact]
    public void Rebind_To_Null_Marks_Mismatch_And_Keeps_Value()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", Sig(), null, 42);
        card.IsArmed = true;

        card.Rebind(null, null, mismatchNote: "DBC 中已不存在");

        card.IsMismatched.Should().BeTrue();
        card.MismatchNote.Should().Contain("已不存在");
        card.Value.Should().Be(42);
        card.IsArmed.Should().BeTrue("失配不清武装，重载匹配后恢复");
    }

    [Fact]
    public void Unsendable_Signal_Is_Marked_With_Reason()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", Sig(min: 0, max: 0), null, null);

        card.IsSendable.Should().BeFalse();
        card.SendableReason.Should().Contain("未声明范围");
    }

    [Fact]
    public void Muxed_Card_Carries_Readonly_Branch_Tag()
    {
        var sig = Sig() with { IsMultiplexed = true, MultiplexValue = 1 };
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", sig, null, null);

        card.BranchTag.Should().Be("m1");
    }

    // ---- Fix 1：信号身份必须独立于 Signal 存活 ----

    [Fact]
    public void Missing_Signal_Card_Keeps_Persisted_Name_And_Starts_Mismatched()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "CellVolt", null, null, null);

        card.SignalName.Should().Be("CellVolt", "身份来自持久化名，不能退化成 (missing)");
        card.IsMismatched.Should().BeTrue("signal 为 null 即失配");
        card.MismatchNote.Should().Contain("DBC 中已不存在");
        card.IsSendable.Should().BeFalse();
    }

    [Fact]
    public void Signal_Name_Follows_Persisted_Identity_After_Rebind()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "CellVolt", null, null, null);

        card.Rebind(Sig("CellVolt", min: 10, max: 20), null, mismatchNote: null);

        card.SignalName.Should().Be("CellVolt");
        card.IsMismatched.Should().BeFalse();
    }

    // ---- 控制器追加 1：反向范围（Min > Max）⇒ 不可发送 ----

    [Fact]
    public void Inverted_Range_Is_Not_Sendable_With_Reason()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", Sig(min: 100, max: 0), null, null);

        card.IsSendable.Should().BeFalse("编码器会拒绝该信号的所有取值");
        card.SendableReason.Should().Contain("上下限写反");
    }

    [Fact]
    public void Inverted_Range_With_Zero_Range_Is_Not_Sendable()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", Sig(min: 0, max: 0), null, null);

        card.IsSendable.Should().BeFalse();
    }

    // ---- 控制器追加 2（已收窄）：反向范围只在 Slider 时退化为 Numeric ----

    [Fact]
    public void Inverted_Range_Forces_Numeric_For_Fractional_Factor()
    {
        var sig = Sig(factor: 0.1, min: 100, max: 0);
        BenchControlKindResolver.Resolve(sig, null).Should().Be(BenchControlKind.Slider, "前提：正常范围下是 Slider");

        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", sig, null, null);

        card.ControlKind.Should().Be(BenchControlKind.Numeric, "WPF Slider 不允许 Minimum > Maximum");
        card.IsSendable.Should().BeFalse();
    }

    [Fact]
    public void Inverted_Range_Keeps_One_Bit_Toggle()
    {
        var sig = Sig(length: 1, min: 100, max: 0);
        BenchControlKindResolver.Resolve(sig, null).Should().Be(BenchControlKind.Toggle, "前提：正常范围下是 Toggle");

        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", sig, null, null);

        card.ControlKind.Should().Be(BenchControlKind.Toggle, "复选框不依赖 Min/Max 顺序");
        card.IsSendable.Should().BeFalse("反向范围一律不可发送");
    }

    [Fact]
    public void Inverted_Range_Keeps_Enum_Dropdown()
    {
        var tables = new Dictionary<string, ValueTable>
        {
            ["T"] = new ValueTable("T", new Dictionary<long, string> { [0] = "Idle", [1] = "Run" }),
        };
        var sig = Sig("State", min: 100, max: 0) with { ValueTableName = "T" };

        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "State", sig, tables, null);

        card.ControlKind.Should().Be(BenchControlKind.Enum, "下拉框不依赖 Min/Max 顺序");
        card.IsSendable.Should().BeFalse("反向范围一律不可发送");
    }

    [Fact]
    public void Inverted_Range_Initial_Value_Does_Not_Throw()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC",
            Sig(min: 100, max: 0), null, feedback: 50);

        card.Value.Should().Be(50, "反馈值夹到归一化后的 [0, 100]");
    }

    // ---- 控制器追加 3：停更文案用真实时延 ----

    [Fact]
    public void Stale_Text_Uses_Real_Age()
    {
        var card = new BenchCardViewModel(BenchCardRole.Mon, "M", "SOC", Sig(), null, null);
        card.ApplyFeedback(12, ageMs: 3200);

        card.MarkStale();

        card.FeedbackAgeMs.Should().Be(3200);
        card.FeedbackText.Should().Contain("3.2s 前未收到");
    }

    [Fact]
    public void MarkStale_Before_Any_Feedback_Keeps_Placeholder()
    {
        var card = new BenchCardViewModel(BenchCardRole.Mon, "M", "SOC", Sig(), null, null);

        card.MarkStale();

        card.FeedbackText.Should().Be("—");
    }

    [Fact]
    public void Branch_Inactive_Shows_Dedicated_Placeholder_And_Restores()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", Sig(), null, null);
        card.ApplyFeedback(3, ageMs: 100);

        card.SetBranchActive(false);

        card.FeedbackText.Should().Be("— · 当前分支未激活");

        card.SetBranchActive(true);

        card.FeedbackText.Should().Be("3 %");
    }

    [Fact]
    public void New_Card_Branch_Is_Active()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", Sig(), null, null);

        card.IsBranchActive.Should().BeTrue();
    }

    [Fact]
    public void Constructor_Feedback_Is_Rendered_Immediately()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", Sig(), null, feedback: 40.1);

        card.FeedbackText.Should().Be("40.1 %");
    }

    // ---- 自审：事件次数 + 重绑恢复 ----

    [Fact]
    public void Setting_Arm_Twice_With_Same_Value_Raises_Once()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", Sig(length: 1, max: 1), null, null);
        var raised = 0;
        card.ValueOrArmChanged += (_, _) => raised++;

        card.IsArmed = true;
        card.IsArmed = true;

        raised.Should().Be(1, "重复写入同一值不应重复发布计划快照");
    }

    [Fact]
    public void Value_Change_Raises_Once()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", Sig(), null, null);
        var raised = 0;
        card.ValueOrArmChanged += (_, _) => raised++;

        card.Value = 33;

        raised.Should().Be(1);
    }

    [Fact]
    public void Rebind_And_Mismatch_Do_Not_Raise_Change()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", Sig(), null, null);
        var raised = 0;
        card.ValueOrArmChanged += (_, _) => raised++;

        card.SetMismatch("DBC 中已不存在");
        card.Rebind(Sig(), null, mismatchNote: null);

        raised.Should().Be(0, "重绑不改值也不改武装");
    }

    [Fact]
    public void Rebind_To_Signal_Restores_Sendability_And_Kind()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", null, null, null);
        card.IsMismatched.Should().BeTrue("缺信号即失配");
        card.IsSendable.Should().BeFalse("不在 DBC 中的卡不可发送");
        card.Value = 7;
        card.IsArmed = true;

        card.Rebind(Sig(min: 10, max: 20), null, mismatchNote: null);

        card.IsMismatched.Should().BeFalse();
        card.SignalName.Should().Be("SOC");
        card.IsSendable.Should().BeTrue();
        card.SendableReason.Should().BeNull();
        card.Value.Should().Be(7, "重绑不清值");
        card.IsArmed.Should().BeTrue("重绑不清武装");
    }

    [Fact]
    public void Rebind_To_Inverted_Signal_Becomes_Unsendable_And_Numeric()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", Sig(), null, null);

        card.Rebind(Sig(factor: 0.1, min: 100, max: 0), null, mismatchNote: null);

        card.IsSendable.Should().BeFalse();
        card.SendableReason.Should().Contain("上下限写反");
        card.ControlKind.Should().Be(BenchControlKind.Numeric);
    }

    [Fact]
    public void Rebind_Uses_New_Value_Tables_For_Feedback_Text()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", Sig(), null, null);
        card.ApplyFeedback(1, ageMs: 100);

        var tables = new Dictionary<string, ValueTable>
        {
            ["T"] = new ValueTable("T", new Dictionary<long, string> { [1] = "Run" }),
        };
        card.Rebind(Sig() with { ValueTableName = "T" }, tables, mismatchNote: null);

        card.FeedbackText.Should().Be("Run (1 %)");
    }
}
