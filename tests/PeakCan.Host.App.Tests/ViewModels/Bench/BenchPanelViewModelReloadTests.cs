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

    // ---- Task 11：用户形态选择持久化与重建 ----

    [Fact]
    public void New_Card_Has_No_User_Control_Choice()
    {
        using var harness = new BenchPanelHarness();
        var card = harness.AddMonitorCard();

        card.UserControlKind.Should().BeNull("新卡未选择形态，应走 DBC 推导");
    }

    [Fact]
    public void Unrecognized_Control_Kind_Count_Surfaces_From_Store()
    {
        var layoutPath = TempLayoutPath();
        try
        {
            File.WriteAllText(layoutPath, """
                { "version": 2, "periodMs": 100,
                  "cards": [ { "role": "Mon", "messageName": "BMS_Status", "signalName": "SOC", "originalMessageId": 929, "controlKind": "bogus" } ],
                  "muxBranches": {}, "stoppedGroups": [], "collapsedGroups": [] }
                """);

            using var harness = new BenchPanelHarness(layoutPath: layoutPath);

            harness.Vm.UnrecognizedControlKindCount.Should().Be(1,
                "未知形态必须在面板顶部提示（spec §6.3）");
        }
        finally
        {
            try { File.Delete(layoutPath); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void SaveLayout_Persists_User_Choice_Not_Effective_Form()
    {
        using var harness = new BenchPanelHarness();
        var card = harness.AddControlCard();
        card.UserControlKind = BenchControlKind.Gauge;   // 控制卡选了图形形态

        harness.Vm.SaveLayout();

        var saved = harness.Store.Load().Cards.Single();
        saved.ControlKind.Should().Be(BenchControlKind.Gauge,
            "存用户选择，不存生效形态——角色改变后选择应重新生效");
        card.EffectiveControlKind.Should().Be(BenchControlKind.Gauge,
            "phase2 起控制卡的图形形态直接生效（走可编辑控件）");
    }

    [Fact]
    public void Unmaterialized_Slot_Keeps_ControlKind_When_Saved()
    {
        // 预置布局文件 → 构造 harness 时不加载 DBC，VM 的 LoadLayout 把卡播种成未物化槽位。
        var layoutPath = TempLayoutPath();
        new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, layoutPath).Save(
            new BenchPanelLayout(
                PeriodMs: 100,
                Cards: new[]
                {
                    new BenchPanelCard(BenchCardRole.Mon, "M", "SOC", 929, BenchControlKind.Gauge),
                },
                MuxBranches: new Dictionary<string, ushort>(),
                StoppedGroups: Array.Empty<string>(),
                CollapsedGroups: Array.Empty<string>()));

        try
        {
            using var harness = new BenchPanelHarness(
                layoutPath: layoutPath, attachDbc: false);

            harness.Vm.PeriodMs = 200;      // 触发保存（OnPeriodMsChanged → SaveLayout）
            harness.Vm.SaveLayout();

            harness.Store.Load().Cards.Single().ControlKind.Should().Be(
                BenchControlKind.Gauge, "未物化槽位必须原样透传，不得清零");
        }
        finally
        {
            try { File.Delete(layoutPath); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void RebuildFromLayout_Restores_Overlay_Signals_And_Resolves_Them()
    {
        // P0-27：store 层的 v3 往返测试只证明「文件里存得住」，
        // 没有一条测试证明「VM 从文件重建卡片时真的把叠加信号接回去并解出了定义」。
        // 少了这一步，关面板重开后叠加线全是缺口（槽位在、定义没解）。
        var layoutPath = TempLayoutPath();
        new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, layoutPath).Save(
            new BenchPanelLayout(
                PeriodMs: 100,
                Cards: new[]
                {
                    new BenchPanelCard(BenchCardRole.Mon, "BMS_Status", "SOC", 0x3A1u,
                        BenchControlKind.Trend, OverlayFault),
                },
                MuxBranches: new Dictionary<string, ushort>(),
                StoppedGroups: Array.Empty<string>(),
                CollapsedGroups: Array.Empty<string>()));

        try
        {
            using var harness = new BenchPanelHarness(layoutPath: layoutPath);

            var card = harness.Vm.Groups.SelectMany(g => g.Cards).Single(c => c.SignalName == "SOC");
            card.TrendLineCount.Should().Be(2, "叠加线必须随布局一起恢复");
            card.TrendSignalNames.Should().Equal("SOC", "Fault");
            card.TrendSignals[1].Should().NotBeNull(
                "定义必须被解出来——只恢复名字不解定义的话该线永远写缺口");
            card.OverlayMismatchNote.Should().BeNull("Fault 在当前 DBC 里，不该有缺失提示");
        }
        finally
        {
            try { File.Delete(layoutPath); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void RebuildFromLayout_Restores_ControlKind()
    {
        // 预置布局文件（有形态）→ 构造 harness 时 DBC 已加载 → LoadLayout 走 RebuildFromLayout。
        var layoutPath = TempLayoutPath();
        new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, layoutPath).Save(
            new BenchPanelLayout(
                PeriodMs: 100,
                Cards: new[]
                {
                    new BenchPanelCard(BenchCardRole.Mon, "BMS_Status", "SOC", 0x3A1u, BenchControlKind.Trend),
                },
                MuxBranches: new Dictionary<string, ushort>(),
                StoppedGroups: Array.Empty<string>(),
                CollapsedGroups: Array.Empty<string>()));

        try
        {
            using var harness = new BenchPanelHarness(layoutPath: layoutPath);

            var card = harness.Vm.Groups.SelectMany(g => g.Cards).Single(c => c.SignalName == "SOC");
            card.UserControlKind.Should().Be(BenchControlKind.Trend,
                "RebuildFromLayout 必须回传 saved.ControlKind，否则重启后形态丢失");
            card.EffectiveControlKind.Should().Be(BenchControlKind.Trend,
                "监视卡 + 趋势形态相容，生效形态也必须是 Trend");
        }
        finally
        {
            try { File.Delete(layoutPath); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void MaterializeUnmatchedSlots_Restores_ControlKind()
    {
        var layoutPath = TempLayoutPath();
        new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, layoutPath).Save(
            new BenchPanelLayout(
                PeriodMs: 100,
                Cards: new[]
                {
                    new BenchPanelCard(BenchCardRole.Ctrl, "BMS_Status", "SOC", 0x3A1u),
                    new BenchPanelCard(BenchCardRole.Mon, "BMS_CellVolt", "CellVolt", 0x3A2u, BenchControlKind.Bar),
                },
                MuxBranches: new Dictionary<string, ushort>(),
                StoppedGroups: Array.Empty<string>(),
                CollapsedGroups: Array.Empty<string>()));

        try
        {
            // 初始 DBC 只含 BMS_Status：第二张卡先留作未物化槽位，组已存在（不触发整体重建）。
            var partial = BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "SOC") });
            using var harness = new BenchPanelHarness(doc: partial, layoutPath: layoutPath);

            harness.Vm.Groups.SelectMany(g => g.Cards).Should().ContainSingle(
                "只物化当前 DBC 里能匹配的卡");

            // DBC 后到：补建 BMS_CellVolt 槽位，走 MaterializeUnmatchedSlots 的逐槽循环。
            var full = BenchPanelHarness.Doc(new[]
            {
                (0x3A1u, "BMS_Status", "SOC"),
                (0x3A2u, "BMS_CellVolt", "CellVolt"),
            });
            harness.SetDbc(full);
            harness.Vm.HandleDbcLoaded(full);

            var materialized = harness.Vm.Groups.SelectMany(g => g.Cards)
                .Single(c => c.SignalName == "CellVolt");
            materialized.UserControlKind.Should().Be(BenchControlKind.Bar,
                "MaterializeUnmatchedSlots 必须回传 slot.Saved.ControlKind");
        }
        finally
        {
            try { File.Delete(layoutPath); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void Rebind_Recomputes_Effective_Kind_When_Range_Becomes_Invalid()
    {
        using var harness = new BenchPanelHarness();
        var card = harness.AddMonitorCard(BenchControlKind.Gauge);
        card.CanShowGraphical.Should().BeTrue();

        // DBC 重载：同一信号但量程变成 [0|0]
        harness.ReloadDbcWithRange(0, 0);

        card.CanShowGraphical.Should().BeFalse("量程变无效，必须落回大号读回值");
        card.RangeInvalidNote.Should().NotBeNull();
    }

    // ---- Task 11 / spec §5.4：DBC 重载时趋势缓冲的三条清除时机 ----

    [Fact]
    public void Rebind_On_Mismatch_Clears_Trend()
    {
        using var harness = new BenchPanelHarness();
        var card = harness.AddMonitorCard(BenchControlKind.Trend);
        card.TrendBuffer.Append(1, 1.0, hasValue: true);
        card.TrendBuffer.Count.Should().Be(1, "前置：已有样本");

        // 同一报文里信号消失 → 失配，旧定义解码的样本不可信。
        var doc = BenchPanelHarness.Doc(BenchPanelHarness.StatusMessage() with
        {
            Signals = new[] { BenchPanelHarness.Sig("Fault", 16, 8) },
        });
        harness.SetDbc(doc);
        harness.Vm.HandleDbcLoaded(doc);

        card.IsMismatched.Should().BeTrue();
        card.TrendBuffer.Count.Should().Be(0, "失配后值域不再可信，必须清空趋势");
    }

    [Fact]
    public void Rebind_On_Definition_Change_Clears_Trend()
    {
        using var harness = new BenchPanelHarness();
        var card = harness.AddMonitorCard(BenchControlKind.Trend);
        card.TrendBuffer.Append(1, 1.0, hasValue: true);
        card.TrendBuffer.Count.Should().Be(1, "前置：已有样本");

        // 同一信号但 factor 变了：值域不可比，旧样本会画出假信号。
        var doc = BenchPanelHarness.Doc(
            new[] { (0x3A1u, "BMS_Status", "SOC") }, factor: 0.5);
        harness.SetDbc(doc);
        harness.Vm.HandleDbcLoaded(doc);

        card.IsMismatched.Should().BeFalse();
        card.TrendBuffer.Count.Should().Be(0, "定义变化后旧样本不可比，必须清空趋势");
    }

    [Fact]
    public void Rebind_With_Unchanged_Definition_Keeps_Trend()
    {
        using var harness = new BenchPanelHarness();
        var card = harness.AddMonitorCard(BenchControlKind.Trend);
        card.TrendBuffer.Append(1, 1.0, hasValue: true);
        var revisionBefore = card.TrendRevision;

        // 重载同一份 DBC：定义逐字段相同，趋势不得被「任何重载都清」误伤。
        harness.Vm.HandleDbcLoaded(harness.Dbc.Current!);

        card.TrendBuffer.Count.Should().Be(1, "定义没变时趋势应当保留");
        card.TrendRevision.Should().Be(revisionBefore, "保留时不应推进 Revision");
    }

    private static string TempLayoutPath()
        => Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");

    // CA1861：常量数组只创建一次。
    private static readonly string[] OverlayFault = { "Fault" };
}
