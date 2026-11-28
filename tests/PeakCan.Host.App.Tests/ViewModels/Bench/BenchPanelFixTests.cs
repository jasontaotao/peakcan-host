using System.Globalization;
using FluentAssertions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Tests.Services.Bench;
using PeakCan.Host.App.ViewModels.Bench;
using Xunit;
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.ViewModels.Bench;

/// <summary>
/// Task 18 复审修复的 VM 层契约：CanStart/状态区、值编辑提交/回滚/越界、
/// 枚举未定义 raw、重复添加聚焦已有卡。XAML 本身不在单测范围。
/// </summary>
public sealed class BenchPanelFixTests
{
    private static Signal Sig(
        string name = "SOC", byte length = 8, double min = 0, double max = 255,
        double factor = 1, ValueType type = ValueType.Unsigned, string? table = null)
        => new(name, 0, length, ByteOrder.LittleEndian, type, factor, 0, min, max,
               "", Array.Empty<string>(), ValueTableName: table);

    // ---- §5.1 启动可用性 ----

    [Fact]
    public void CanStart_False_Without_Armed_Cards()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        h.Vm.CanStart.Should().BeFalse();
        h.Vm.StartDisabledReason.Should().Contain("武装");
        h.Vm.StartCommand.CanExecute(null).Should().BeFalse("CanExecute 必须跟随 CanStart");
    }

    [Fact]
    public void CanStart_False_Without_Active_Channel()
    {
        using var h = new BenchPanelHarness();
        h.SendService.ActiveChannel = null;
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;

        h.Vm.CanStart.Should().BeFalse();
        h.Vm.StartDisabledReason.Should().Contain("通道");
    }

    [Fact]
    public void CanStart_True_When_Armed_Card_And_Channel_Exist()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;

        h.Vm.CanStart.Should().BeTrue();
        h.Vm.StartDisabledReason.Should().BeNull();
        h.Vm.StartCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void StatusDisplay_Is_Saved_When_Idle()
    {
        using var h = new BenchPanelHarness();

        h.Vm.StatusIsError.Should().BeFalse();
        h.Vm.StatusDisplay.Should().Be("已保存");
    }

    [Fact]
    public async Task StatusDisplay_Composes_Running_Line_And_Turns_Red_On_No_Channel()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Vm.Groups[0].Cards[1].IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();

        h.Vm.StatusDisplay.Should().Contain("组周期中")
            .And.Contain("最后发送").And.Contain("通道 51");

        // 通道断开后：调度器下一拍停表，状态区转红（spec §5.1）。
        h.SendService.ActiveChannel = null;
        h.Timers.CreatedCyclicTimers.Single().Fire();
        h.Vm.PollSchedulerStatus();

        h.Vm.StatusIsError.Should().BeTrue();
        h.Vm.StatusDisplay.Should().StartWith("● 已停止");
    }

    [Fact]
    public async Task SendOnce_Failure_Surfaces_A_Visible_Error_Status()
    {
        using var h = new BenchPanelHarness();
        h.SendService.ActiveChannel = null;
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        await h.Vm.SendOnceCommand.ExecuteAsync(null);

        h.Vm.StatusText.Should().NotBe("未启动");
        h.Vm.StatusIsError.Should().BeTrue("单次发送失败没有组错误通道，状态区必须标红");
        h.Vm.StatusDisplay.Should().Contain("没有可发送的报文");
        h.Vm.StatusDisplay.Should().StartWith("● ");
    }

    [Fact]
    public async Task SendOnce_Failure_Status_Falls_Back_To_Saved_After_Ttl()
    {
        using var h = new BenchPanelHarness();
        h.SendService.ActiveChannel = null;
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        await h.Vm.SendOnceCommand.ExecuteAsync(null);
        h.Vm.StatusDisplay.Should().Contain("没有可发送的报文", "前提：失败文案先可见");

        h.Advance(5001);
        h.Vm.PollSchedulerStatus();

        h.Vm.StatusDisplay.Should().Be("已保存");
        h.Vm.StatusIsError.Should().BeFalse();
    }

    [Fact]
    public async Task Error_Stop_Text_Wins_Over_Later_Transient_Success_Status()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Vm.Groups[0].Cards[1].IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();

        // 通道断开 → 调度器错误停表；状态行锁定「已停止（无通道）」。
        h.SendService.ActiveChannel = null;
        h.Timers.CreatedCyclicTimers.Single().Fire();
        h.Vm.PollSchedulerStatus();
        h.Vm.StatusDisplay.Should().Contain("已停止（无通道）");

        // 通道恢复后成功单发：StatusText 变成「已发送一次」，但状态行必须仍是停表原因。
        h.SendService.ActiveChannel = new StubChannel(h.Channel);
        await h.Vm.SendOnceCommand.ExecuteAsync(null);
        h.Vm.StatusText.Should().Be("已发送一次");
        h.Vm.StatusDisplay.Should().Contain("已停止（无通道）");
        h.Vm.StatusDisplay.Should().NotContain("已发送一次");

        // AddSignals 成功的瞬态文案同理不得覆盖停表原因（命令路径写 StatusText）。
        h.Vm.StatusText = "已添加 1 个信号";
        h.Vm.StatusDisplay.Should().Contain("已停止（无通道）");
        h.Vm.StatusDisplay.Should().NotContain("已添加");

        // DBC 重载停表也属于错误停表：同样锁存「已停止（DBC 已重载）」。
        using var reload = new BenchPanelHarness();
        reload.Vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        reload.Vm.Groups[0].Cards[0].IsArmed = true;
        reload.Vm.Groups[0].Cards[1].IsArmed = true;
        (await reload.Vm.StartAsync(null)).Should().BeTrue();

        reload.Vm.HandleDbcLoaded(reload.Dbc.Current!);
        reload.Vm.PollSchedulerStatus();
        reload.Vm.StatusDisplay.Should().Contain("已停止（DBC 已重载）");

        reload.Vm.Remove(reload.Vm.Groups[0].Cards[0]);
        var add = reload.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        add.Skipped.Should().BeEmpty("前提：重绑后的添加确实成功");
        reload.Vm.StatusText = "已添加 1 个信号";
        reload.Vm.StatusDisplay.Should().Contain("已停止（DBC 已重载）");
        reload.Vm.StatusDisplay.Should().NotContain("已添加");
    }

    [Fact]
    public async Task Period_Out_Of_Range_Shows_A_Visible_Error_Status()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Vm.PeriodMs = 0;

        await h.Vm.StartCommand.ExecuteAsync(null);

        h.Vm.StatusText.Should().Contain("周期必须");
        h.Vm.StatusIsError.Should().BeTrue();
        h.Vm.StatusDisplay.Should().Contain("周期必须");
    }

    // ---- §5.1 状态区 ----

    [Fact]
    public void ChannelText_Uses_Active_Channel_Handle_Or_None()
    {
        using var h = new BenchPanelHarness();

        h.Vm.ChannelText.Should().Be("通道 51", "ChannelId(0x51) 按既有 UI 口径显示为十六进制");

        h.SendService.ActiveChannel = null;
        h.Vm.ChannelText.Should().Be("无通道");
    }

    [Fact]
    public async Task LastSendAgeText_Reports_Elapsed_Since_Last_Send()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Vm.Groups[0].Cards[1].IsArmed = true;
        (await h.Vm.StartAsync(null)).Should().BeTrue();

        h.Timers.CreatedCyclicTimers.Single().Fire();
        h.Advance(30);
        h.Vm.PollSchedulerStatus();

        var text = h.Vm.LastSendAgeText;
        text.Should().EndWith("s 前");
        var seconds = double.Parse(text[..text.IndexOf('s')], CultureInfo.InvariantCulture);
        seconds.Should().BeGreaterThanOrEqualTo(0.03, "至少经过测试推进的 30ms")
            .And.BeLessThan(2.0, "只推进了 30ms，不应出现秒级跳变");
    }

    // ---- §5.3 数值编辑 ----

    [Fact]
    public void DisplayValueText_Hex_RoundTrips_For_Unsigned_Signal()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Ctrl, "M", "SOC", Sig(length: 8, max: 255), null, feedback: 10);

        card.CanToggleHex.Should().BeTrue();
        card.IsHex = true;
        card.DisplayValueText.Should().Be("0xA", "hex 显示无前缀歧义，回读同一 raw");

        card.DisplayValueText = "0x2A";

        card.Value.Should().Be(42);
        card.DisplayValueText.Should().Be("0x2A");
    }

    [Fact]
    public void DisplayValueText_Hex_Is_Not_Offered_For_Float_Signals()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Ctrl, "M", "SOC", Sig(type: ValueType.Float, max: 100), null, feedback: 1);

        card.CanToggleHex.Should().BeFalse();
    }

    [Fact]
    public void CancelEdit_Restores_Pre_Edit_Value()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Ctrl, "M", "SOC", Sig(max: 100), null, feedback: 5);

        card.BeginEdit();
        card.DisplayValueText = "77";
        card.Value.Should().Be(77);

        card.CancelEdit();

        card.Value.Should().Be(5);
        card.DisplayValueText.Should().Be("5");
    }

    [Fact]
    public void OutOfRange_Commit_Does_Not_Change_Value_And_Flags_Error()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Ctrl, "M", "SOC", Sig(max: 100), null, feedback: 10);

        card.BeginEdit();
        card.DisplayValueText = "999";

        card.Value.Should().Be(10, "越界值不得写入 Value");
        card.EditError.Should().NotBeNull("越界必须给出可读原因");

        card.CancelEdit();
        card.Value.Should().Be(10);
        card.EditError.Should().BeNull();
    }

    // ---- §5.3 反馈行 ----

    [Fact]
    public void Feedback_Line_Shows_Delta_And_Drops_It_When_Stale()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Ctrl, "M", "SOC", Sig(max: 100), null, feedback: 40);
        card.Value = 42.4;

        card.ApplyFeedback(40, ageMs: 120);

        card.FeedbackValueText.Should().Be("40");
        card.FeedbackAgeText.Should().Be("0.12s 前");
        card.FeedbackDeltaText.Should().Be("差 −2.4");
        card.FeedbackIsStale.Should().BeFalse();

        card.MarkStale();

        card.FeedbackAgeText.Should().Be("0.12s 前未收到");
        card.FeedbackDeltaText.Should().BeNull("停更时数值不可信，不显示差值");
        card.FeedbackIsStale.Should().BeTrue();
    }

    [Fact]
    public void Toggling_Hex_Does_Not_Silently_Drop_An_Edit_Error()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Ctrl, "M", "SOC", Sig(max: 100), null, feedback: 10);

        card.BeginEdit();
        card.DisplayValueText = "999";
        card.EditError.Should().NotBeNull("前提：先制造越界错误");

        card.IsHex = true;

        card.EditError.Should().NotBeNull("切换 hex/dec 不得吞掉错误；用户下一次编辑才清");
        card.Value.Should().Be(10, "错误仍未清，Value 也不能被切换动作改变");
    }

    // ---- §5.3 枚举未定义 raw ----

    [Fact]
    public void Enum_Undefined_Value_Shows_Synthetic_Raw_Option_And_Does_Not_Reset_Value()
    {
        var tables = new Dictionary<string, ValueTable>
        {
            ["T"] = new ValueTable("T", new Dictionary<long, string> { [0] = "Idle", [1] = "Run" }),
        };
        var signal = Sig(name: "State", table: "T");
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", "State", signal, tables, feedback: 7);

        card.ControlKind.Should().Be(BenchControlKind.Enum);
        card.EnumOptions.Should().Contain(o => o.Raw == 7 && o.Text.Contains("未定义"));
        card.SelectedEnumOption!.Raw.Should().Be(7);
        card.Value.Should().Be(7, "枚举未命中条目时不得把 Value 重置为 0/null");

        card.SelectedEnumOption = card.EnumOptions.First(o => o.Raw == 1);

        card.Value.Should().Be(1);
    }

    // ---- §5.4 重复添加选中已有卡 ----

    [Fact]
    public void AddSignals_Duplicate_Selects_Existing_Card()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        var existing = h.Vm.Groups[0].Cards[0];

        var result = h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        result.Skipped.Should().Contain(s => s.Reason == AddSignalSkipReason.Duplicate);
        h.Vm.SelectedCard.Should().BeSameAs(existing);
    }

    // ---- §5.2 组 ID 掩 bit31 ----

    [Fact]
    public void Group_DisplayId_Masks_Extended_Frame_Bit()
    {
        var message = new Message(
            0x800003A1u, "BMS_Ext", 8, "ECU",
            new[] { Sig(name: "SOC") }, false, null);
        var group = new BenchGroupViewModel(message, branch: null);

        group.DisplayId.Should().Be("0x3A1");
    }
}
