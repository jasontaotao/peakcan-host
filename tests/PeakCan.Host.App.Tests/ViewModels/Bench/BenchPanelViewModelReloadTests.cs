using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.ViewModels.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Bench;

/// <summary>DBC 重载重绑 / 订阅重算 / 关窗停表（Task 17）。</summary>
public sealed class BenchPanelViewModelReloadTests
{
    [Fact]
    public void Reload_Rebinds_By_Name_And_Keeps_Arm()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;

        // 同一个报文改名了 ID（0x3A1 → 0x4A1），名字没变
        h.SetDbc(BenchPanelHarness.Doc(new[] { (0x4A1u, "BMS_Status", "SOC") }));
        h.Vm.HandleDbcLoaded(h.Dbc.Current!);

        h.Vm.Groups[0].Cards[0].IsMismatched.Should().BeFalse();
        h.Vm.Groups[0].Cards[0].IsArmed.Should().BeTrue("重载保留武装（同一会话）");
        h.Vm.Groups[0].MessageId.Should().Be(0x4A1u, "组头必须换到新报文");
        h.HubSubscription.Should().Contain(k => k.RawId == 0x4A1u, "必须按新 ID 重订阅");
    }

    [Fact]
    public void Reload_Missing_Signal_Keeps_Card_Greyed_Out_Not_Deleted()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        h.SetDbc(BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "Fault") }));
        h.Vm.HandleDbcLoaded(h.Dbc.Current!);

        h.Vm.Groups[0].Cards.Should().HaveCount(1, "失配卡保留灰显，不删除");
        h.Vm.Groups[0].Cards[0].IsMismatched.Should().BeTrue();
        h.Vm.Groups[0].Cards[0].MismatchNote.Should().Contain("原 0x");
    }

    [Fact]
    public void Reload_Missing_Message_Keeps_Group_Visible_But_Greyed()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        var unrelated = BenchPanelHarness.Doc(new[] { (0x3A2u, "BMS_CellVolt", "CellVolt") });
        h.SetDbc(unrelated);
        h.Vm.HandleDbcLoaded(unrelated);

        h.Vm.Groups.Should().ContainSingle("报文消失时组不删除，留作灰显提示");
        h.Vm.Groups[0].Cards.Should().ContainSingle().Which.IsMismatched.Should().BeTrue();
        h.Vm.Groups[0].Cards[0].MismatchNote.Should().Contain("原 0x");
    }

    [Fact]
    public async Task Reload_Stops_Cyclic_With_DbReload()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        await h.Vm.StartAsync(null);

        h.Vm.HandleDbcLoaded(BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "SOC") }));

        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Scheduler.Status.StopReason.Should().Be(BenchStopReason.DbReload);
    }

    [Fact]
    public void Reload_With_Changed_Definition_Marks_Group()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        h.SetDbc(BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "SOC") }, factor: 0.5));
        h.Vm.HandleDbcLoaded(h.Dbc.Current!);

        h.Vm.Groups[0].DefinitionChanged.Should().BeTrue();
    }

    [Fact]
    public void Reload_Without_Active_Channel_Clears_Subscriptions()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.SendService.ActiveChannel = null;

        h.Vm.HandleDbcLoaded(BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "SOC") }));

        h.HubSubscription.Should().BeEmpty("无活动通道时必须清空订阅，不能留着旧键");
        h.Vm.PlanSnapshot.Should().BeNull();
    }

    [Fact]
    public async Task Start_After_Reload_Lists_Definition_Changed_In_Confirmation()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        h.SetDbc(BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "SOC") }, factor: 0.5));
        h.Vm.HandleDbcLoaded(h.Dbc.Current!);
        h.Vm.Groups[0].Cards[0].IsArmed = true;

        (await h.Vm.StartAsync(owner: null)).Should().BeTrue();

        h.Prompt.LastMessage.Should().Contain("信号定义已变更");
    }

    [Fact]
    public void AddSignals_Skips_Signal_That_Exists_Only_As_Unmatched_Slot()
    {
        var path = TempLayoutPath();
        var store = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, path);
        store.Save(BenchPanelLayout.Empty with
        {
            Cards = new[] { new BenchPanelCard(BenchCardRole.Ctrl, "BMS_Status", "SOC", 0x3A1u) },
        });

        // 没有 DbcLoaded 事件：当前文档已换，但存档卡还没物化成卡片，只剩未匹配槽位。
        using var h = new BenchPanelHarness(layoutPath: path, attachDbc: false);
        h.Dbc.SetCurrentForTests(BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "SOC") }));

        var result = h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Mon);

        result.Skipped.Should().ContainSingle()
            .Which.Reason.Should().Be(AddSignalSkipReason.Duplicate);
        h.Vm.Groups.Should().BeEmpty("槽位已经承载这张卡，不得再建第二张");

        h.Vm.PeriodMs = 200;
        store.Load().Cards.Should().ContainSingle("落盘不得出现重复卡");
    }

    [Fact]
    public void Late_Dbc_Load_Materializes_Saved_Cards()
    {
        var path = TempLayoutPath();
        var store = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, path);
        store.Save(BenchPanelLayout.Empty with
        {
            Cards = new[]
            {
                new BenchPanelCard(BenchCardRole.Ctrl, "BMS_Status", "SOC", 0x3A1u),
                new BenchPanelCard(BenchCardRole.Mon, "BMS_CellVolt", "CellVolt", 0x3A2u),
            },
        });

        using var h = new BenchPanelHarness(layoutPath: path, attachDbc: false);
        h.Vm.Groups.Should().BeEmpty("构造时还没有 DBC");

        var doc = BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "SOC") });
        h.Dbc.SetCurrentForTests(doc);
        h.Vm.HandleDbcLoaded(doc);

        h.Vm.Groups.Should().ContainSingle().Which.MessageName.Should().Be("BMS_Status");
        h.Vm.Groups[0].Cards.Should().ContainSingle().Which.IsMismatched.Should().BeFalse();
        store.Load().Cards.Should().HaveCount(2, "未匹配的 CellVolt 槽位必须原样保留");
    }

    [Fact]
    public async Task Reload_During_Confirmation_Discards_Stale_Start()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Prompt.Gate = new TaskCompletionSource<System.Windows.MessageBoxResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);

        var start = h.Vm.StartAsync(owner: null);
        // 确认框还开着，DBC 重载了：用户看到的清单已经过期。
        h.Vm.HandleDbcLoaded(
            BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "SOC") }, factor: 0.5));
        h.Prompt.Gate.SetResult(System.Windows.MessageBoxResult.Yes);

        (await start).Should().BeFalse("确认期间定义变了，不得把旧计划交给调度器");
        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Timers.CreatedCyclicTimers.Should().BeEmpty();
    }

    [Fact]
    public async Task Definition_Changed_Line_Only_On_First_Start_After_Reload()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.SetDbc(BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "SOC") }, factor: 0.5));
        h.Vm.HandleDbcLoaded(h.Dbc.Current!);
        h.Vm.Groups[0].Cards[0].IsArmed = true;

        (await h.Vm.StartAsync(owner: null)).Should().BeTrue();
        h.Prompt.LastMessage.Should().Contain("信号定义已变更");
        h.Vm.Groups[0].DefinitionChanged.Should().BeFalse("起表成功后必须清标记");

        (await h.Vm.StartAsync(owner: null)).Should().BeTrue();
        h.Prompt.LastMessage.Should().NotContain("信号定义已变更", "提示只针对重载后第一次启动");
    }

    [Fact]
    public void WindowClosed_Does_Not_Write_Layout()
    {
        var path = TempLayoutPath();
        var store = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, path);
        var card = new BenchPanelCard(BenchCardRole.Ctrl, "BMS_Status", "SOC", 0x3A1u);
        store.Save(BenchPanelLayout.Empty with { PeriodMs = 100, Cards = new[] { card } });

        using var h = new BenchPanelHarness(layoutPath: path);
        // 构造之后外部改写磁盘内容：若关窗顺手落盘，会被内存里的 100 盖回去。
        store.Save(BenchPanelLayout.Empty with { PeriodMs = 500, Cards = new[] { card } });

        h.Vm.OnWindowClosed();

        store.Load().PeriodMs.Should().Be(500, "spec §9.4：关窗不额外写");
    }

    [Fact]
    public async Task WindowClosed_Stops_Cyclic_Keeps_Cards_But_Clears_Arm()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        await h.Vm.StartAsync(null);

        h.Vm.OnWindowClosed();

        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Scheduler.Status.StopReason.Should().Be(BenchStopReason.Manual);
        // controller 定案：关窗结束会话，重开必须重新武装并再次确认（spec §13 step 8）。
        h.Vm.Groups[0].Cards[0].IsArmed.Should().BeFalse();
        h.Vm.Groups.Should().HaveCount(1, "卡片本身保留，只是武装被清");
    }

    private static string TempLayoutPath()
        => Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
}
