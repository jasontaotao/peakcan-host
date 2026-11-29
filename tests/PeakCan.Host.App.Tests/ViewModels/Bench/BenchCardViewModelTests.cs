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
    public void Rebind_To_Null_Without_Note_Still_Marks_Mismatch()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", Sig(), null, null);

        card.Rebind(null, null, mismatchNote: null);

        card.IsMismatched.Should().BeTrue("无信号即失配，不依赖调用方传 note");
        card.MismatchNote.Should().Be("DBC 中已不存在");
    }

    [Fact]
    public void Rebind_To_Null_Keeps_Caller_Note()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", Sig(), null, null);

        card.Rebind(null, null, mismatchNote: "报文 DBC 中已不存在（原 0x3A1）");

        card.IsMismatched.Should().BeTrue();
        card.MismatchNote.Should().Be("报文 DBC 中已不存在（原 0x3A1）");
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
    public void MarkStale_Transitions_Normal_Text_To_Not_Received()
    {
        var card = new BenchCardViewModel(BenchCardRole.Mon, "M", "SOC", Sig(), null, null);
        card.ApplyFeedback(12, ageMs: 2500);
        card.FeedbackText.Should().Be("12 %", "前提：停更前是正常态");

        card.MarkStale();

        card.FeedbackText.Should().Be("12 % · 2.5s 前未收到", "MarkStale 必须真的切换文案");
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
    public void Inactive_Branch_Hides_Feedback_Value_And_Age()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "SOC", Sig(), null, null);
        card.ApplyFeedback(12, ageMs: 3200);

        card.SetBranchActive(false);

        card.FeedbackValue.Should().BeNull("分支未激活时不能暴露别的分支的值");
        card.FeedbackAgeMs.Should().BeNull();
        card.FeedbackText.Should().Be("— · 当前分支未激活");

        card.SetBranchActive(true);

        card.FeedbackValue.Should().Be(12);
        card.FeedbackAgeMs.Should().Be(3200);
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
    public void Rebind_To_Null_Applies_New_Value_Tables()
    {
        var oldTables = new Dictionary<string, ValueTable>
        {
            ["T"] = new ValueTable("T", new Dictionary<long, string> { [1] = "Idle" }),
        };
        var newTables = new Dictionary<string, ValueTable>
        {
            ["T"] = new ValueTable("T", new Dictionary<long, string> { [1] = "Run" }),
        };
        var sig = Sig("State") with { ValueTableName = "T" };
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "State", sig, oldTables, null);
        card.ApplyFeedback(1, ageMs: 100);
        card.FeedbackText.Should().Be("Idle (1 %)");

        card.Rebind(null, newTables, mismatchNote: null);

        card.FeedbackText.Should().Be("Run (1 %)", "重载后 VAL_ 表变化必须反映到标签");
        card.IsMismatched.Should().BeTrue("有旧 Signal 供显示，但无新定义仍标记失配");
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

    // ---- Task 4：用户形态选择 / 生效形态 / 四态显示 / 趋势缓冲 ----

    // 复用既有 Sig() helper，它已按位置构造 Signal。
    // 例：Sig(min: 0, max: 0) 表示量程无效；Sig() 表示 [0|100]。

    [Fact]
    public void Mon_Card_Without_User_Choice_Has_Null_Effective_Kind()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: 42.0);

        card.UserControlKind.Should().BeNull();
        card.EffectiveControlKind.Should().BeNull();
        card.CanShowGraphical.Should().BeTrue("量程有效且是监视卡");
    }

    [Fact]
    public void Mon_Card_With_Gauge_Choice_Reports_Effective_Gauge()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: 42.0,
            userControlKind: BenchControlKind.Gauge);

        card.EffectiveControlKind.Should().Be(BenchControlKind.Gauge);
    }

    [Fact]
    public void Initial_Value_Follows_User_Chosen_Form_Not_Derived_Kind()
    {
        // Ctrl + 用户选 Toggle：DBC 推导是 Numeric（Factor=1、无 VAL_ 表）。
        // 旧实现按 ControlKind 取初值 → DBC 下限 5；生效形态是 Toggle，初值必须是 0。
        // 重开面板时用户看到的初值必须与所选形态一致（spec §7.1 有效形态口径）。
        var card = new BenchCardViewModel(
            BenchCardRole.Ctrl, "M", "SOC", Sig(min: 5, max: 100), null, feedback: null,
            userControlKind: BenchControlKind.Toggle);

        card.EffectiveControlKind.Should().Be(BenchControlKind.Toggle, "前置条件");
        card.Value.Should().Be(0, "初值必须按生效形态（Toggle）取，而不是 DBC 推导的 Numeric 下限");
    }

    [Fact]
    public void Ctrl_Card_With_Gauge_Choice_Keeps_Gauge_But_Shows_No_ReadOnly_Plot()
    {
        // phase2 §7.3：控制卡可以选 Gauge，生效形态就是 Gauge（渲染成可编辑表盘）。
        // 但 CanShowGraphical 仍为 false——它判的是「能不能用只读图形区块」，
        // 控制卡走的是另一条模板分支（BenchEditableGauge），两者不能混。
        var card = new BenchCardViewModel(
            BenchCardRole.Ctrl, "M", "SOC", Sig(), null, feedback: 42.0,
            userControlKind: BenchControlKind.Gauge);

        card.EffectiveControlKind.Should().Be(BenchControlKind.Gauge);
        card.CanShowGraphical.Should().BeFalse("控制卡不渲染只读图形区块");
    }

    [Fact]
    public void CanShowGraphical_False_When_Range_Invalid_And_Note_Is_Set()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(min: 0, max: 0), null, feedback: 0,
            userControlKind: BenchControlKind.Gauge);

        card.CanShowGraphical.Should().BeFalse();
        card.RangeInvalidNote.Should().Be("量程无效，无法显示仪表");
    }

    [Theory]
    [InlineData(42.0, false, false, BenchDisplayState.Normal)]
    [InlineData(42.0, true, false, BenchDisplayState.Stale)]
    [InlineData(null, false, false, BenchDisplayState.NoData)]
    [InlineData(null, true, false, BenchDisplayState.NoData)]      // 停更但从未有值
    [InlineData(42.0, false, true, BenchDisplayState.Undecodable)]
    public void DisplayState_Follows_Four_State_Priority(
        double? feedback, bool stale, bool undecodable, BenchDisplayState expected)
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: feedback);

        card.ApplyFeedback(feedback ?? double.NaN, ageMs: 120, stale: stale);
        if (undecodable) card.MarkUndecodable();

        card.DisplayState.Should().Be(expected);
    }

    [Fact]
    public void FeedbackNumeric_Keeps_Last_Value_When_Stale()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: null);

        card.ApplyFeedback(42.5, ageMs: 100, stale: false);
        card.FeedbackNumeric.Should().Be(42.5);

        card.ApplyFeedback(42.5, ageMs: 1800, stale: true);
        card.FeedbackNumeric.Should().Be(42.5, "停更时保留最后值，与现有大号读回值一致");
        card.DisplayState.Should().Be(BenchDisplayState.Stale);
    }

    [Fact]
    public void FeedbackNumeric_Is_NaN_Without_Data()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: null);
        card.FeedbackNumeric.Should().Be(double.NaN);
    }

    [Fact]
    public void FeedbackNumeric_Is_NaN_When_Branch_Inactive()
    {
        // spec §7.1：FeedbackNumeric 从 FeedbackValue 派生。分支未激活时 FeedbackValue 为 null，
        // 直接读 _feedback 会让未激活的卡画出别的分支的值。
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: 42.0);
        card.ApplyFeedback(42.0, ageMs: 100, stale: false);

        card.SetBranchActive(false);

        card.FeedbackValue.Should().BeNull();
        card.FeedbackNumeric.Should().Be(double.NaN);
    }

    [Fact]
    public void Setting_UserControlKind_Raises_ControlKindChanged()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: 1.0);
        var raised = 0;
        card.ControlKindChanged += (_, _) => raised++;

        card.UserControlKind = BenchControlKind.Bar;

        raised.Should().Be(1);
        card.EffectiveControlKind.Should().Be(BenchControlKind.Bar);
    }

    [Fact]
    public void TrendBuffer_Is_Created_Once_And_Revision_Tracks_Appends()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: null);
        var buffer = card.TrendBuffer;
        var revisionBefore = card.TrendRevision;

        buffer.Append(1000, 1.0, true);

        card.TrendBuffer.Should().BeSameAs(buffer, "缓冲引用恒定，不逐拍更换");
        card.TrendRevision.Should().BeGreaterThan(revisionBefore);
    }

    // ---- Task 4 审查修复：状态/值自洽与绑定约束 ----

    [Theory]
    [InlineData(true)]   // 停更 + 分支未激活
    [InlineData(false)]  // 正常 + 分支未激活
    public void DisplayState_Is_NoData_When_Branch_Inactive(bool stale)
    {
        // 分支未激活时 FeedbackValue 为 null → FeedbackNumeric 为 NaN，
        // DisplayState 必须同源判为 NoData，不能报 Stale/Normal 却给出 NaN。
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: 42.0);
        card.ApplyFeedback(42.0, ageMs: 100, stale: stale);

        card.SetBranchActive(false);

        card.FeedbackNumeric.Should().Be(double.NaN);
        card.DisplayState.Should().Be(BenchDisplayState.NoData,
            "状态与值必须自洽：值为 NaN 时不能报 Stale/Normal");
    }

    [Fact]
    public void Setting_Same_UserControlKind_Twice_Raises_Event_Once()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: 1.0);
        var raised = 0;
        card.ControlKindChanged += (_, _) => raised++;

        card.UserControlKind = BenchControlKind.Bar;
        card.UserControlKind = BenchControlKind.Bar;   // 同值，必须幂等

        raised.Should().Be(1, "setter 同值早退，不得重复触发落盘");
    }

    // ---- spec §4.2 ToolTip 契约 ----

    [Fact]
    public void GraphicalToolTip_Shows_Name_Value_And_Unit_When_Normal()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: null,
            userControlKind: BenchControlKind.Gauge);

        card.ApplyFeedback(42.5, ageMs: 100, stale: false);

        card.GraphicalToolTip.Should().Be("SOC 42.5 %");
    }

    [Fact]
    public void GraphicalToolTip_Keeps_Last_Value_And_Adds_Age_When_Stale()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: null,
            userControlKind: BenchControlKind.Bar);

        card.ApplyFeedback(42.5, ageMs: 1800, stale: true);

        card.GraphicalToolTip.Should().Be("SOC 42.5 %（1.8s 前未收到）");
    }

    [Theory]
    [InlineData(false)]  // 从未有值
    [InlineData(true)]   // 不可解码
    public void GraphicalToolTip_Says_No_Data_Without_Trustworthy_Value(bool undecodable)
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: null,
            userControlKind: BenchControlKind.Gauge);

        if (undecodable) card.MarkUndecodable();

        card.GraphicalToolTip.Should().Be("SOC（暂无数据）",
            "不可解码与从未有值都不得暴露旧值（spec §4.2 第三行）");
    }

    [Fact]
    public void GraphicalToolTip_For_Trend_Appends_Last_Valid_Sample_Age()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: null,
            userControlKind: BenchControlKind.Trend);

        // 先有有效样本，之后连续两个缺口样本 —— 最后有效样本停在 t=1000。
        card.NoteTrendSample(hasValue: true, nowMs: 1000);
        card.NoteTrendSample(hasValue: false, nowMs: 2000);
        card.NoteTrendSample(hasValue: false, nowMs: 3500);

        card.TrendLastValidAgeMs.Should().Be(2500, "最后有效样本在 1000ms，now 是 3500ms");
        card.GraphicalToolTip.Should().Contain("最后有效样本 2.5s 前",
            "spec §4.2：趋势 ToolTip 必须含最后有效样本时延，否则用户不知道断在哪");
    }

    [Fact]
    public void TrendLastValidAgeMs_Is_Null_When_No_Valid_Sample_Ever()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: null,
            userControlKind: BenchControlKind.Trend);

        card.NoteTrendSample(hasValue: false, nowMs: 1000);

        card.TrendLastValidAgeMs.Should().BeNull();
        card.GraphicalToolTip.Should().Contain("暂无有效样本");
    }

    [Fact]
    public void GraphicalToolTip_Drops_Trend_Suffix_When_Switching_Away_From_Trend()
    {
        // 趋势后缀由 EffectiveControlKind 决定，但它是在 RefreshEffectiveControlKind 里算的，
        // 与 RebuildFeedbackText 是两条路径——漏发通知时切走形态后 ToolTip 仍带旧后缀。
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: null,
            userControlKind: BenchControlKind.Trend);
        card.ApplyFeedback(42.5, ageMs: 100, stale: false);
        card.NoteTrendSample(hasValue: true, nowMs: 1000);
        card.NoteTrendSample(hasValue: false, nowMs: 2000);
        card.GraphicalToolTip.Should().Contain("最后有效样本", "前置条件：趋势卡带后缀");

        var notified = new List<string?>();
        card.PropertyChanged += (_, e) => notified.Add(e.PropertyName);
        card.UserControlKind = BenchControlKind.Gauge;

        notified.Should().Contain(nameof(BenchCardViewModel.GraphicalToolTip),
            "形态切换会改变 ToolTip 文案（趋势后缀的有无），必须发通知");
        card.GraphicalToolTip.Should().NotContain("最后有效样本",
            "切到表盘后不该再提最后有效样本");
    }

    [Fact]
    public void Clearing_Trend_Resets_Last_Valid_Sample_Age()
    {
        // 清缓冲不清时间戳，切换通道后 ToolTip 会报「最后有效样本 37s 前」，
        // 而曲线其实已经空了——两者必须同时归零。
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: null,
            userControlKind: BenchControlKind.Trend);

        card.NoteTrendSample(hasValue: true, nowMs: 1000);
        card.NoteTrendSample(hasValue: false, nowMs: 5000);
        card.TrendLastValidAgeMs.Should().Be(4000, "前置条件：缺口样本推进了年龄");

        card.ClearTrend();

        card.TrendLastValidAgeMs.Should().BeNull("清空趋势后不得再报告旧样本的年龄");
        card.GraphicalToolTip.Should().Contain("暂无有效样本");
        card.TrendBuffer.Count.Should().Be(0);
    }

    [Fact]
    public void Rebind_Recomputes_Effective_Kind_And_Graphical_Flag()
    {
        // 这条约束是「漏 Rebind 会导致 DBC 重载后形态不更新」的回归锁。
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: 42.0,
            userControlKind: BenchControlKind.Gauge);
        card.CanShowGraphical.Should().BeTrue();

        // 重载：同名信号但量程变成 [0|0]
        card.Rebind(Sig(min: 0, max: 0), null, mismatchNote: null);

        card.CanShowGraphical.Should().BeFalse("量程变无效，必须落回大号读回值");
        card.RangeInvalidNote.Should().NotBeNull();
    }

    [Fact]
    public void Rebind_On_Mismatch_Recovery_Clears_Trend_Even_When_Definition_Unchanged()
    {
        // spec §5.4 第 3 条：失配恢复时旧值域与新值域不可比，即使定义完全相同也要清。
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: 42.0,
            userControlKind: BenchControlKind.Trend);
        card.TrendBuffer.Append(1000, 42.0, hasValue: true);
        card.TrendBuffer.Count.Should().Be(1, "前置：有样本");

        // 失配（signal 为 null）→ 清
        card.Rebind(null, null, mismatchNote: "DBC 中已不存在");
        card.IsMismatched.Should().BeTrue("前置：已失配");
        card.TrendBuffer.Append(1033, double.NaN, hasValue: false);   // 失配期间累积缺口
        card.TrendBuffer.Count.Should().Be(1, "前置：失配期间有新样本");

        // 恢复：同一条信号、同一份定义
        card.Rebind(Sig(), null, mismatchNote: null);

        card.IsMismatched.Should().BeFalse("前置：已恢复");
        card.TrendBuffer.Count.Should().Be(0,
            "失配恢复必须清空（spec §5.4 第 3 条），即使定义未变");
    }

    [Fact]
    public void ClearTrendForRebind_Raises_TrendRevision_Notification()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: 42.0,
            userControlKind: BenchControlKind.Trend);
        card.TrendBuffer.Append(1000, 42.0, hasValue: true);

        var raised = new List<string?>();
        card.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        card.Rebind(null, null, mismatchNote: "DBC 中已不存在");

        raised.Should().Contain(nameof(BenchCardViewModel.TrendRevision),
            "清空必须通知视图重绘，否则到下一拍 Append 之前仍显示旧曲线");
    }

    [Fact]
    public void Undecodable_Wins_Over_Stale()
    {
        // 真实生产路径：某拍解码越界后 MarkUndecodable，下一拍快照缺失 → MarkStale。
        // MarkStale 不清 _feedbackUndecodable，所以「undecodable && stale」是可达组合，
        // Undecodable 必须置顶。
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: 42.0);
        card.ApplyFeedback(42.0, ageMs: 100, stale: false);

        card.MarkUndecodable();
        card.MarkStale();

        card.DisplayState.Should().Be(BenchDisplayState.Undecodable,
            "不可解码必须压过停更，否则控件会把旧指针灰显出来");
    }

    // ---- 多信号叠加（phase2 §4）----

    private static BenchCardViewModel MonCard()
        => new(BenchCardRole.Mon, "BMS_Status", "SOC", Sig(), null, feedback: 42.0);

    [Fact]
    public void Single_Signal_Card_Has_One_Buffer()
    {
        var card = MonCard();

        card.TrendLineCount.Should().Be(1);
        card.TrendSignalNames.Should().Equal("SOC");
        card.TrendBuffer.Should().BeSameAs(card.TrendBuffers[0], "一期单信号路径必须仍然成立");
    }

    [Fact]
    public void Set_Overlay_Signals_Adds_Buffers_And_Keeps_Card_Identity()
    {
        var card = MonCard();
        var before = card.Value;

        card.SetOverlaySignals(OverlayNames);

        card.TrendLineCount.Should().Be(3);
        card.TrendSignalNames.Should().Equal("SOC", "Fault", "Temp");
        card.Value.Should().Be(before, "改叠加信号不得动设值");
        card.TrendBuffer.Should().BeSameAs(card.TrendBuffers[0], "主信号仍是第 0 条线");
    }

    [Fact]
    public void Set_Overlay_Signals_Clears_History_Of_All_Lines()
    {
        var card = MonCard();
        card.SetOverlaySignals(OneOverlay);
        card.TrendBuffers[0].Append(1000, 1, true);
        card.TrendBuffers[1].Append(1000, 2, true);

        card.SetOverlaySignals(OtherOverlay);

        card.TrendBuffers[0].Count.Should().Be(0, "值域可能变，旧样本不可比");
        card.TrendBuffers[1].Count.Should().Be(0);
    }

    [Fact]
    public void Set_Overlay_Signals_To_Empty_Returns_To_Single_Line()
    {
        var card = MonCard();
        card.SetOverlaySignals(OneOverlay);

        card.SetOverlaySignals(Array.Empty<string>());

        card.TrendLineCount.Should().Be(1);
        card.TrendSignalNames.Should().Equal("SOC");
    }

    // CA1861：常量数组只创建一次。
    private static readonly string[] OverlayNames = { "Fault", "Temp" };
    private static readonly string[] OneOverlay = { "Fault" };
    private static readonly string[] OtherOverlay = { "Temp" };
}
