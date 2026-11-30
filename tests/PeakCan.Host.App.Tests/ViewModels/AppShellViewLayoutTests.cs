using System;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Xcp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>
/// P2 显示偏好：主标签可见子集 + 表格密度。
/// <para>
/// 隐藏主标签刻意保留**绝对索引**：MainTabs 全集不变，可见性由停靠壳承载
/// （AppShell 的可见性桥接把隐藏视图从停靠树摘除/折叠）。所以这里的用例
/// 钉的是三件事：选中项不能停在隐藏页上、最后一个标签隐藏不掉、持久化按 key 走。
/// </para>
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class AppShellViewLayoutTests
{
    private static AppShellViewModel NewVm() => AppShellViewModelTests.NewVm();

    // 主区域前四项的稳定 ID 基线（§4.1）。
    private static readonly string[] MainViewTypeIds = { "trace", "dbc", "replay", "script" };

    [Fact]
    public void Hiding_The_Current_Tab_Moves_Selection_To_The_First_Visible()
    {
        var vm = NewVm();
        vm.SelectedMainTabIndex = 0;

        vm.ShowTraceTab = false;

        vm.SelectedMainTabIndex.Should().Be(1, "当前页被藏掉后要落到第一个可见页，否则内容区停在无标签头的页上");
        vm.MainTabs[0].IsVisible.Should().BeFalse();
    }

    [Fact]
    public void Hiding_A_Non_Current_Tab_Keeps_Selection()
    {
        var vm = NewVm();
        vm.SelectedMainTabIndex = 0;

        vm.ShowReplayTab = false;

        vm.SelectedMainTabIndex.Should().Be(0);
        vm.MainTabs[2].IsVisible.Should().BeFalse();
    }

    [Fact]
    public void Cannot_Hide_The_Last_Visible_Main_Tab()
    {
        var vm = NewVm();
        vm.ShowDbcTab = false;
        vm.ShowReplayTab = false;
        vm.ShowScriptTab = false;

        vm.ShowTraceTab = false;

        vm.ShowTraceTab.Should().BeTrue("至少留一个标签，否则标签栏空掉且无从恢复");
        vm.MainTabs[0].IsVisible.Should().BeTrue();
        vm.StatusMessage.Should().Contain("至少");
    }

    [Fact]
    public void Navigating_To_A_Hidden_Tab_Is_Refused_With_A_Message()
    {
        var vm = NewVm();
        vm.ShowScriptTab = false;
        vm.SelectedMainTabIndex = 0;

        // 菜单与快捷键共用 ShowScriptCommand。
        vm.ShowScriptCommand.Execute(null);

        vm.SelectedMainTabIndex.Should().Be(0);
        vm.MainTabs[3].IsVisible.Should().BeFalse();
        vm.StatusMessage.Should().Contain("已隐藏");
    }

    // ---- Task 10：主标签可见性 → 停靠壳桥接 ----

    [Fact]
    public void Hiding_A_Main_Tab_Raises_The_Dock_Visibility_Bridge()
    {
        var vm = NewVm();
        var changes = new List<(string ViewTypeId, bool Visible)>();
        vm.MainTabVisibilityChanged += (id, visible) => changes.Add((id, visible));

        vm.ShowDbcTab = false;

        changes.Should().ContainSingle().Which.Should().Be(("dbc", false),
            "隐藏主标签必须通知停靠壳折叠对应视图；否则标签还在、菜单却显示已隐藏");
        vm.MainTabs.Select(t => t.ViewTypeId).Should().Contain("dbc",
            "§5.4：隐藏只从布局折叠，保留可唤回状态——不得从模型移除");
    }

    [Fact]
    public void Showing_A_Main_Tab_Raises_The_Dock_Visibility_Bridge()
    {
        var vm = NewVm();
        vm.ShowDbcTab = false;

        var changes = new List<(string ViewTypeId, bool Visible)>();
        vm.MainTabVisibilityChanged += (id, visible) => changes.Add((id, visible));

        vm.ShowDbcTab = true;

        changes.Should().ContainSingle().Which.Should().Be(("dbc", true),
            "重新勾选必须把视图放回停靠树，菜单与停靠壳不能各说各话");
    }

    [Fact]
    public void Rejected_Hide_Does_Not_Raise_The_Dock_Visibility_Bridge()
    {
        var vm = NewVm();
        vm.ShowDbcTab = false;
        vm.ShowReplayTab = false;
        vm.ShowScriptTab = false;

        var changes = new List<(string ViewTypeId, bool Visible)>();
        vm.MainTabVisibilityChanged += (id, visible) => changes.Add((id, visible));

        vm.ShowTraceTab = false; // "至少要保留一个主标签" 守卫拒绝

        vm.ShowTraceTab.Should().BeTrue();
        changes.Should().BeEmpty("被守卫拒绝的变更没有发生，不得通知停靠壳折叠视图");
    }

    [Fact]
    public void Restoring_The_Persisted_Subset_Does_Not_Fire_The_Dock_Visibility_Bridge()
    {
        // A5：启动恢复由 Task 8 的骨架摘除负责；若这里逐个触发桥接，
        // 启动阶段就会对尚未创建的视图反复折叠，与骨架摘除互相打架。
        var vm = NewVm();
        var changes = new List<(string ViewTypeId, bool Visible)>();
        vm.MainTabVisibilityChanged += (id, visible) => changes.Add((id, visible));

        vm.RestoreVisibleMainTabs("TRS");

        vm.ShowDbcTab.Should().BeFalse();
        changes.Should().BeEmpty("持久化恢复不是用户实时切换，不得走可见性桥接");
    }

    [Fact]
    public void Activating_A_Hidden_Main_Tab_Does_Not_Write_Back_Its_Index()
    {
        // MEDIUM-3：自动隐藏条里的 anchorable 被点击也会激活隐藏页；回写隐藏下标会让
        // VM 兜底跳回首个可见页并刷状态栏，停靠树与菜单分歧。
        var vm = NewVm();
        vm.SelectedMainTabIndex = 0;
        vm.ShowDbcTab = false;

        AppShell.TryResolveMainTabIndexForActivation(vm, "dbc", out var hiddenIndex)
            .Should().BeFalse("隐藏页被锚点激活时不得回写选中索引");
        hiddenIndex.Should().Be(-1);
        vm.SelectedMainTabIndex.Should().Be(0, "跨过隐藏页的激活不得改变当前页");

        AppShell.TryResolveMainTabIndexForActivation(vm, "trace", out var visibleIndex)
            .Should().BeTrue();
        visibleIndex.Should().Be(0);
    }

    [Fact]
    public void Out_Of_Range_Selected_Index_Falls_Back_To_The_First_Visible()
    {
        // layout.json 被手改 / 从 5 标签版本降级：非法 SelectedIndex 不会抛，
        // 但主区域会空白，而且退出时坏值又被写回去。
        var vm = NewVm();

        vm.SelectedMainTabIndex = 99;

        vm.SelectedMainTabIndex.Should().Be(0);
    }

    [Fact]
    public void Out_Of_Range_Selected_Right_Index_Falls_Back_To_The_First_Right_Tab()
    {
        // LOW-2：右栏索引同样来自 layout.json，非法值不能静默留在 VM 里被再次保存。
        var vm = NewVm();

        vm.SelectedRightTabIndex = 99;

        vm.SelectedRightTabIndex.Should().Be(0);
        vm.StatusMessage.Should().Contain("右侧", "越界兜底要让用户知道选中项被改回");
    }

    [Fact]
    public void Persisted_Subset_Round_Trips_By_Key()
    {
        var vm = NewVm();
        vm.ShowScriptTab = false;
        var persisted = vm.PersistedVisibleMainTabs();
        persisted.Should().Be("TDR", "持久化按 key 拼串，不能用索引");

        var restored = NewVm();
        restored.RestoreVisibleMainTabs(persisted);

        restored.ShowScriptTab.Should().BeFalse();
        restored.MainTabs[3].IsVisible.Should().BeFalse();
        restored.ShowTraceTab.Should().BeTrue();
        restored.ShowDbcTab.Should().BeTrue();
        restored.ShowReplayTab.Should().BeTrue();
    }

    [Fact]
    public void All_Visible_Persists_As_Null()
    {
        NewVm().PersistedVisibleMainTabs().Should().BeNull("全显示是默认值，旧配置缺字段同样表示全显示");
    }

    [Fact]
    public void Unknown_Keys_Are_Ignored_Instead_Of_Hiding_Everything()
    {
        var vm = NewVm();

        vm.RestoreVisibleMainTabs("Z");

        vm.MainTabs.Should().OnlyContain(t => t.IsVisible, "无法识别的配置要退回全显示，不能把标签藏光");
    }

    [Fact]
    public void Compact_Tables_Toggle_Updates_The_Global_Row_Height()
    {
        RunSta(() =>
        {
            var vm = NewVm();

            vm.IsCompactTables = true;
            ((double)Application.Current!.Resources["DataGridRowHeight"]).Should().Be(18, "所有 DataGrid 都吃同一个动态资源");

            vm.IsCompactTables = false;
            ((double)Application.Current!.Resources["DataGridRowHeight"]).Should().Be(22);
        });
    }

    [Fact]
    public void Shell_Xaml_Wires_The_Preferences()
    {
        var xaml = File.ReadAllText(RepoFile("src", "PeakCan.Host.App", "AppShell.xaml"));

        foreach (var prop in new[]
                 {
                     nameof(AppShellViewModel.ShowTraceTab),
                     nameof(AppShellViewModel.ShowDbcTab),
                     nameof(AppShellViewModel.ShowReplayTab),
                     nameof(AppShellViewModel.ShowScriptTab),
                     nameof(AppShellViewModel.ShowXcpTab),
                     nameof(AppShellViewModel.IsCompactTables),
                 })
        {
            xaml.Should().Contain($"{{Binding {prop}, Mode=TwoWay}}", $"{prop} 没有菜单入口（绑定失败是静默的）");
        }
    }

    [Fact]
    public void Preference_Properties_Are_Real_On_The_ViewModel()
    {
        var type = typeof(AppShellViewModel);
        foreach (var name in new[] { "ShowTraceTab", "ShowDbcTab", "ShowReplayTab", "ShowScriptTab", "ShowXcpTab", "IsCompactTables" })
        {
            var prop = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            prop.Should().NotBeNull($"{name} 不存在，菜单绑定会静默失败");
            prop!.PropertyType.Should().Be<bool>();
        }
    }

    // ---- 稳定视图 ID 导航（Task 3）----

    [Fact]
    public void Main_Tabs_Carry_Stable_View_Type_Ids()
    {
        var vm = NewVm();

        vm.MainTabs.Select(t => t.ViewTypeId)
            .Should().StartWith(MainViewTypeIds,
                "主区域前四项的稳定 ID 是快捷键与入口基线的共同依据（§4.1）");
    }

    [Fact]
    public void Right_Tabs_Carry_Stable_View_Type_Ids()
    {
        var vm = NewVm();

        vm.RightTabs.Select(t => t.ViewTypeId).Should().Equal("send", "signal.data", "stats");
    }

    [Fact]
    public void TryNavigate_Finds_Tab_By_Id_Not_Index()
    {
        var vm = NewVm();
        // 期望下标由测试独立扫描 MainTabs 得出，**不复用被测的 finder**——
        // 否则 finder 无论返回什么，断言都恒成立。
        var expected = ExpectedMainTabIndex(vm, "replay");
        expected.Should().Be(2, "当前构造顺序下回放位于第三页；顺序若变，本断言应一起更新");

        vm.TryNavigate("replay").Should().BeTrue();
        vm.SelectedMainTabIndex.Should().Be(expected,
            "按 ID 导航必须落在该 ID 对应的下标上，而不是写死的常量");
        vm.MainTabs[vm.SelectedMainTabIndex].ViewTypeId.Should().Be("replay");
    }

    [Fact]
    public void TryNavigate_Unknown_Id_Returns_False_And_Reports_Status()
    {
        var vm = NewVm();
        var before = vm.SelectedMainTabIndex;

        vm.TryNavigate("no-such-view").Should().BeFalse();
        vm.SelectedMainTabIndex.Should().Be(before, "未知 ID 不得改变当前选中项");
        vm.StatusMessage.Should().Contain("no-such-view", "用户要看到是哪个 ID 没找到");
    }

    [Fact]
    public void Show_Commands_Still_Land_On_The_Same_Tabs()
    {
        // Review Focus #3：换壳后 Ctrl+1..5 必须仍指向原视图。
        var vm = NewVm();

        vm.ShowTraceCommand.Execute(null);
        vm.SelectedMainTabIndex.Should().Be(ExpectedMainTabIndex(vm, "trace"));
        vm.MainTabs[vm.SelectedMainTabIndex].ViewTypeId.Should().Be("trace");

        vm.ShowReplayCommand.Execute(null);
        vm.SelectedMainTabIndex.Should().Be(ExpectedMainTabIndex(vm, "replay"));
        vm.MainTabs[vm.SelectedMainTabIndex].ViewTypeId.Should().Be("replay");

        vm.ShowScriptCommand.Execute(null);
        vm.MainTabs[vm.SelectedMainTabIndex].ViewTypeId.Should().Be("script");
    }

    [Theory]
    [InlineData("trace")]
    [InlineData("dbc")]
    [InlineData("replay")]
    [InlineData("script")]
    [InlineData("xcp.realtime")]
    public void Show_Commands_Follow_The_Current_Tab_Order_Not_Hardcoded_Indices(string viewTypeId)
    {
        // 本批之后标签会可重排（Task 8 停靠壳）。把目标页挪到它硬编码常量**不会指向**的
        // 位置：trace 的常量是 0，就挪到 2；其余挪到 0。这样任何一条命令退回写死下标
        // 都会落到别的页。ShowScript / ShowXcp 已改走 TryNavigate(稳定 ID)，与其余命令同口径。
        // XCP 只在注入了 XcpViewModel 时才出现在 MainTabs。
        var vm = viewTypeId == "xcp.realtime"
            ? AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel())
            : NewVm();
        var tabs = (List<TabSpec>)vm.MainTabs;
        var target = tabs.Single(t => t.ViewTypeId == viewTypeId);
        var destination = tabs.IndexOf(target) == 0 ? 2 : 0;
        tabs.Remove(target);
        tabs.Insert(destination, target);

        // 先选中另一个可见页：命令若是空操作（没有真正导航），断言必须失败。
        var otherId = viewTypeId == "trace" ? "dbc" : "trace";
        vm.SelectedMainTabIndex = ExpectedMainTabIndex(vm, otherId);
        vm.SelectedMainTabIndex.Should().NotBe(ExpectedMainTabIndex(vm, viewTypeId),
            "起点必须与目标页不同，否则空操作命令也能通过");

        ExecuteShowCommand(vm, viewTypeId);

        vm.MainTabs[vm.SelectedMainTabIndex].ViewTypeId.Should().Be(viewTypeId,
            "导航必须按当前顺序解析 ID；写死下标在重排后会静默跳错页");
        vm.SelectedMainTabIndex.Should().Be(ExpectedMainTabIndex(vm, viewTypeId));
    }

    private static void ExecuteShowCommand(AppShellViewModel vm, string viewTypeId)
    {
        switch (viewTypeId)
        {
            case "trace": vm.ShowTraceCommand.Execute(null); break;
            case "dbc": vm.ShowDbcCommand.Execute(null); break;
            case "replay": vm.ShowReplayCommand.Execute(null); break;
            case "script": vm.ShowScriptCommand.Execute(null); break;
            case "xcp.realtime": vm.ShowXcpCommand.Execute(null); break;
            default: throw new ArgumentOutOfRangeException(nameof(viewTypeId), viewTypeId, "没有对应的 Show 命令");
        }
    }

    /// <summary>测试内独立扫描 MainTabs 求下标；刻意不复用生产 finder，避免自证。</summary>
    private static int ExpectedMainTabIndex(AppShellViewModel vm, string viewTypeId)
        => vm.MainTabs
            .Select((tab, index) => new { tab, index })
            .Single(x => x.tab.ViewTypeId == viewTypeId)
            .index;

    // ---- STA helpers（照 AppShellLayoutPersistenceTests）----

    private static void RunSta(Action body)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            LeakedApplicationReset.RunWithTokenResources(body);
            return;
        }

        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try { LeakedApplicationReset.RunWithTokenResources(body); }
            catch (Exception ex) { caught = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30));
        LeakedApplicationReset.CleanupLeakedApplication();
        if (thread.IsAlive) throw new TimeoutException("STA thread did not complete within 30 s.");
        if (caught is not null) throw caught;
    }

    private static string RepoFile(params string[] relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;

        if (dir is null)
            throw new FileNotFoundException(
                $"找不到 PeakCan.Host.slnx —— 测试是从非仓库目录运行的？起始目录: {AppContext.BaseDirectory}");

        return Path.Combine(new[] { dir.FullName }.Concat(relative).ToArray());
    }
}
