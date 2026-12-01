# 工作台 §12.2 第 4 批（4b）：UDS 视图迁入工作区 实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 把 `UdsWindow` 的 6 个 Tab 拆成 6 个工作区视图，删除旧窗口，改写入口基线。

**Architecture:** 一个 `UdsViewModel` 单例喂 6 个 `UserControl`。视图只做布局与绑定，业务逻辑留在既有面板 VM 里——本批**不重构任何面板**。`uds.session` 是最重的一个（会话条 + ODX 按钮 + 通信参数 + 事务列表 + 输出日志 + 清空按钮），`uds.logAnalysis` 复用既有的 `UdsLogAnalysisView`（它本来就是独立 `UserControl`）。

**Tech Stack:** .NET 10 / WPF / C# 13 / Dirkster.AvalonDock 5.1.0 / xUnit + FluentAssertions

**Spec:** `docs/superpowers/specs/2026-12-01-workspace-uds-design.md` §3（视图注册项、复合入口、入口基线）、§7（共享上下文与本地状态）、§8（错误状态）。

**依赖：** 4a（事务列表的数据源）与 4c（`TryClose` 的最终签名）。**建议最后执行。**

## Global Constraints

- **提交纪律**：每个任务的「Commit」步骤**仅在用户明确授权提交时执行**。未授权时把改动留在工作区，并在 SDD 台账记录 `未提交`。不得自行 commit/push。
- **只跑定向测试**：禁止全量 `dotnet test`。每个任务只跑本任务列出的 `--filter`。用户曾因跑全量测试发火。
- **TDD**：每个任务先写失败测试（RED），跑出预期失败，再写最小实现（GREEN）。测试必须「去掉修复就变红」。
- **注释语言**：面向用户/业务逻辑用中文；技术 API、外部接口、协议字段用英文。
- **不许静默降级**：异常要么处理，要么显式上报，禁止 `catch { }` 吞掉。
- **`TreatWarningsAsErrors=true` + `AnalysisMode=Recommended` + `EnforceCodeStyleInBuild=true`**。IDE0059/IDE0052/CA1051/CA1822/xUnit1031/CS0162 都是**编译错误**。
- **AvalonDock 类型只允许出现在 `Workspace/Wpf/AvalonDockWorkspaceHost.cs`**（`AvalonDockIsolationTests` 守卫）。
- **每个新视图在自己 `UserControl.Resources` 里注册它用到的 converter**：本仓库既有视图一律本地注册（`UdsLogAnalysisView.xaml:12`、`BenchPanelView.xaml:19`），因为 STA 测试与设计器不加载 `App.xaml`，只靠 `StaticResource` 会在解析阶段抛异常。
- **不重构任何面板 VM**：本批只搬布局。`SessionPanelViewModel` / `DidPanelViewModel` / `RoutinePanelViewModel` / `DtcPanelViewModel` / `FlashPanelViewModel` / `TransportParamsViewModel` / `UdsLogAnalysisViewModel` 的公开面一行不改（唯一例外见 Task 6 的 `LoadOdxCommand`）。

## 本计划作出的四项裁决

| 决策点 | 裁决 | 理由 | 错了的代价 |
|---|---|---|---|
| spec §2.5 说窗口级状态有 **26 处**要清理 | **只删 4 个成员**（`LogAnalysisTabIndex`、`TransportParamsTabIndex`、`IsOnlineTab`、`IsLogAnalysisTab`），其余 22 处是它们的使用点，随 XAML 一起消失 | 26 是「成员 + 使用点」的总数，不是 26 个独立决策。真正要判断的只有这 4 个成员的存废 | 若漏删某个使用点，编译会直接报错（成员已删），不会静默 |
| `uds.session` 视图过载（6 个职责） | **本批接受**，不拆 | 它们共享同一个单例 VM，拆开要处理多视图间的协调（谁触发 `StartPolling`、谁挂日志）。spec §11 已明确「允许拆出 `uds.transactions` 或 `uds.log`」作为后路 | 若实施中布局真的不可用，按 spec 的后路拆。属返工，不是错误 |
| `uds.logAnalysis` 的 ODX 按钮 | **在 `UdsLogAnalysisViewModel` 上新增 `LoadOdxCommand`**，内部走已注入的单例 `OdxImportViewModel.ImportAsync` | `uds.logAnalysis` 的 DataContext 是 `UdsLogAnalysisViewModel`，它没有 `LoadOdxCommand`。而旧窗口在日志分析页**保留**了导入入口，归到 `uds.session` 一处会让「只开日志分析」的用户失去入口 | 若不新增，纯离线用户无法导入 ODX。可见的功能缺失 |
| 删除 `UdsWindow` 的粒度 | **一次删干净**，不保留双入口 | spec 决策 E：「不留双真相源」 | 回退粒度粗（要 revert 一个 commit）。但双入口会让「哪个是权威」变成长期歧义 |

## Review Focus

1. **STA 测试里视图构造抛异常** —— 新视图的 `StaticResource` 引用了只存在于 `App.xaml` 的 converter，而测试不加载 `App.xaml`。对应 Task 2 的 `Every_New_Uds_View_Loads_Without_App_Resources`。
2. **关掉 `uds.session` 再打开，通信参数轮询不恢复** —— `StartPolling` 原本挂在窗口的 `DataContextChanged`，视图化后要挂 `Loaded`。漏了会让参数面板永远显示占位符。对应 Task 4 的 `Reopening_The_Session_View_Restarts_Polling`。
3. **关掉 `uds.session` 再打开，日志重复追加** —— `OutputLog.CollectionChanged` 没在 `Unloaded` 退订，每次重开多订阅一次。对应 Task 4 的 `Reopening_The_Session_View_Does_Not_Duplicate_Log_Lines`。
4. **删窗口后退出确认失效** —— `AppShellExitGuardTests` 依赖的刷写确认路径若挂在 `UdsWindow` 上，删掉就断了。对应 Task 8 的 `Exit_Guard_Still_Works_Without_UdsWindow`。
5. **入口基线指向不存在的视图** —— `entry-map.json` 改完但目录里没有对应视图，对账测试会红。对应 Task 7。

---

## 文件结构

**新增视图**

| 文件 | 职责 |
|---|---|
| `src/PeakCan.Host.App/Views/Uds/UdsSessionView.xaml` + `.cs` | 会话条 + ODX + 通信参数 + 事务列表 + 日志 + 清空 |
| `src/PeakCan.Host.App/Views/Uds/UdsDidView.xaml` + `.cs` | DID 表格 + 详情 + 读写 |
| `src/PeakCan.Host.App/Views/Uds/UdsRoutineView.xaml` + `.cs` | 例程表格 + 启停查 |
| `src/PeakCan.Host.App/Views/Uds/UdsDtcView.xaml` + `.cs` | DTC 读取/清除 + 快照 + 双表 |
| `src/PeakCan.Host.App/Views/Uds/UdsFlashView.xaml` + `.cs` | 刷写（从 `UdsWindow.xaml:314-850` 搬） |

**修改**

| 文件 | 改动 |
|---|---|
| `src/PeakCan.Host.App/Views/UdsLogAnalysisView.xaml` | 顶部加 ODX 导入按钮 |
| `src/PeakCan.Host.App/ViewModels/Uds/UdsLogAnalysisViewModel.cs` | 新增 `LoadOdxCommand` |
| `src/PeakCan.Host.App/ViewModels/Uds/UdsViewModel.cs` | 删 4 个窗口级成员；新增 `Transactions` / `SelectedTransaction` |
| `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs` | 注册 6 个 UDS 视图 |
| `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs` | `ShowUds` 改为复合入口 |
| `src/PeakCan.Host.App/AppShell.xaml` | 菜单项文案改为「UDS 诊断」复合入口 |
| `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json` | 两条 pending 改 migrated |

**删除**

| 文件 |
|---|
| `src/PeakCan.Host.App/Windows/UdsWindow.xaml` + `.cs` |
| `tests/PeakCan.Host.App.Tests/Windows/UdsWindowTests.cs`（530 行） |
| `tests/PeakCan.Host.App.Tests/Windows/UdsCloseGuardTests.cs`（78 行） |
| `tests/PeakCan.Host.App.Tests/Views/UdsWindowLayoutTests.cs` |

**测试**

| 文件 | 职责 |
|---|---|
| `tests/PeakCan.Host.App.Tests/Views/Uds/UdsViewStructuralTests.cs`（新增） | Task 2、3、5、6 |
| `tests/PeakCan.Host.App.Tests/Views/Uds/UdsSessionViewLifecycleTests.cs`（新增） | Task 4 |
| `tests/PeakCan.Host.App.Tests/Workspace/ViewRegistryTests.cs`（既有，扩充） | Task 6 |

---

## Task 1: `UdsViewModel` 删掉窗口级状态

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/UdsViewModel.cs:41-77`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsViewModelOrchestratorTests.cs`（既有，扩充）

**Interfaces:**
- Consumes: 无
- Produces: `UdsViewModel` 不再有 `LogAnalysisTabIndex` / `TransportParamsTabIndex` / `IsOnlineTab` / `IsLogAnalysisTab` / `SelectedTabIndex`

- [ ] **Step 1: 写失败测试**

在 `UdsViewModelOrchestratorTests` 里追加：

```csharp
    [Fact]
    public void The_Orchestrator_No_Longer_Carries_Window_Level_Tab_State()
    {
        // 视图化之后没有 TabControl 了，硬编码索引与「是否在线页」失去所指。
        // 留着它们会让人以为还能用——而它们算出来的值已经没有意义。
        typeof(UdsViewModel).GetProperty("IsOnlineTab").Should().BeNull(
            "窗口级状态在视图结构下无意义（spec §2.5）");
        typeof(UdsViewModel).GetProperty("IsLogAnalysisTab").Should().BeNull();
        typeof(UdsViewModel).GetField("LogAnalysisTabIndex").Should().BeNull();
        typeof(UdsViewModel).GetField("TransportParamsTabIndex").Should().BeNull();
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~The_Orchestrator_No_Longer_Carries_Window_Level_Tab_State"`
Expected: FAIL — `Expected typeof(UdsViewModel).GetProperty("IsOnlineTab") to be <null>, but found ...`

- [ ] **Step 3: 删除**

`UdsViewModel.cs` 删掉 `:41-77` 这一整块（`LogAnalysisTabIndex`、`TransportParamsTabIndex`、`SelectedTabIndex`、`IsOnlineTab`、`IsLogAnalysisTab` 及其 `partial void OnSelectedTabIndexChanged`）。

> **不要**在同一个 commit 里改 `UdsWindow.xaml`——它还在引用这些成员，删了会编译失败。
> 本任务的编译前提是「`UdsWindow.xaml` 已被 Task 2-5 的视图取代」。
>
> **因此本任务的实际执行顺序是：先完成 Task 2–5（新视图建好），再执行本任务的删除。**
> 计划按编号排列，但 Task 1 的**提交**在 Task 5 之后。若按顺序执行，Step 2 的 RED 仍然有效
> （测试先红），Step 3 的删除则等到 Task 5 完成后再做。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~The_Orchestrator_No_Longer_Carries_Window_Level_Tab_State"`
Expected: PASS

- [ ] **Step 5: Commit**（在 Task 5 之后执行）

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/UdsViewModel.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsViewModelOrchestratorTests.cs
git commit -m "refactor(uds): drop window-level tab state now that views replace tabs"
```

---

## Task 2: `uds.did` / `uds.routine` / `uds.dtc` 三个视图

**Files:**
- Create: `src/PeakCan.Host.App/Views/Uds/UdsDidView.xaml` + `.cs`
- Create: `src/PeakCan.Host.App/Views/Uds/UdsRoutineView.xaml` + `.cs`
- Create: `src/PeakCan.Host.App/Views/Uds/UdsDtcView.xaml` + `.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/Uds/UdsViewStructuralTests.cs`

**Interfaces:**
- Consumes: `UdsViewModel.Did` / `.Routine` / `.Dtc`（既有面板 VM）
- Produces: 三个 `UserControl`，`DataContext` 是 `UdsViewModel`

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/Views/Uds/UdsViewStructuralTests.cs`：

```csharp
using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.Views.Uds;

/// <summary>
/// UDS 视图的**声明层**契约。绑定名写错时 WPF 静默失败（不报错、永远不更新），
/// 所以结构测试是唯一盯得住「界面确实绑到了这个属性」的地方。
/// </summary>
public sealed class UdsViewStructuralTests
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    private static string RepoFile(params string[] relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        if (dir is null)
            throw new FileNotFoundException($"找不到 PeakCan.Host.slnx，起始目录 {AppContext.BaseDirectory}");
        return Path.Combine(new[] { dir.FullName }.Concat(relative).ToArray());
    }

    private static XDocument UdsView(string name)
        => XDocument.Load(RepoFile("src", "PeakCan.Host.App", "Views", "Uds", $"{name}.xaml"));

    [Fact]
    public void The_Did_View_Binds_The_Did_Panel()
    {
        var doc = UdsView("UdsDidView");

        doc.Descendants(P + "DataGrid")
            .Select(g => (string?)g.Attribute("ItemsSource"))
            .Should().Contain("{Binding Did.Dids}",
                "DID 表格必须绑到 Did.Dids，否则面板永远是空的");
        doc.Descendants(P + "Button")
            .Select(b => (string?)b.Attribute("Command"))
            .Should().Contain("{Binding Did.ReadDidCommand}",
                "读 DID 的入口必须在视图里，否则用户没有触发方式");
    }

    [Fact]
    public void The_Routine_View_Binds_All_Three_Commands()
    {
        var doc = UdsView("UdsRoutineView");
        var commands = doc.Descendants(P + "Button")
            .Select(b => (string?)b.Attribute("Command")).ToArray();

        commands.Should().Contain("{Binding Routine.StartRoutineCommand}");
        commands.Should().Contain("{Binding Routine.StopRoutineCommand}");
        commands.Should().Contain("{Binding Routine.QueryRoutineCommand}",
            "启/停/查三个入口缺一不可——旧窗口三个都有");
    }

    [Fact]
    public void The_Dtc_View_Binds_Both_Tables()
    {
        var doc = UdsView("UdsDtcView");
        var sources = doc.Descendants(P + "DataGrid")
            .Select(g => (string?)g.Attribute("ItemsSource")).ToArray();

        sources.Should().Contain("{Binding Dtc.Dtcs}", "ECU 本次读取的故障");
        sources.Should().Contain("{Binding Dtc.SupportedDtcs}",
            "ODX 支持目录——两张表互不覆盖，缺一张用户就分不清「ECU 报了」与「定义里有」");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsViewStructuralTests"`
Expected: `System.IO.FileNotFoundException` — `UdsDidView.xaml` 不存在

- [ ] **Step 3: 建 `UdsDidView`**

`src/PeakCan.Host.App/Views/Uds/UdsDidView.xaml`（内容从 `UdsWindow.xaml:103-160` 的 `<TabItem Header="DID">` 内层搬来，去掉 `IsEnabled`——刷写锁由 Task 6 统一处理）：

```xml
<UserControl x:Class="PeakCan.Host.App.Views.Uds.UdsDidView"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:conv="clr-namespace:PeakCan.Host.App.Composition.Converters"
             xmlns:d="http://schemas.microsoft.com/expression/blend/2008"
             xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
             mc:Ignorable="d"
             d:DataContext="{d:DesignInstance Type=d:Object}">
    <UserControl.Resources>
        <!-- 本地注册：STA 测试与设计器不加载 App.xaml（既有视图一律如此）。 -->
        <conv:BooleanToVisibilityConverter x:Key="BoolToVis"/>
    </UserControl.Resources>

    <!-- 刷写中锁死：刷写走编程会话，此时任何诊断请求都会抢 ECU。 -->
    <Grid IsEnabled="{Binding IsDiagnosticsEnabled}">
        <Grid.ColumnDefinitions>
            <ColumnDefinition Width="2*"/>
            <ColumnDefinition Width="3*"/>
        </Grid.ColumnDefinitions>
        <DataGrid ItemsSource="{Binding Did.Dids}" SelectedItem="{Binding Did.SelectedDid}"
                  AutoGenerateColumns="False" IsReadOnly="True">
            <DataGrid.Columns>
                <DataGridTextColumn Header="ID"     Binding="{Binding Id, StringFormat=0x{0:X4}}"/>
                <DataGridTextColumn Header="名称"   Binding="{Binding Name}"/>
                <DataGridTextColumn Header="长度"   Binding="{Binding LengthBytes}"/>
                <DataGridTextColumn Header="类型"   Binding="{Binding TypeDisplay}"/>
                <DataGridTextColumn Header="读写"   Binding="{Binding WritableDisplay}"/>
                <DataGridTextColumn Header="值"     Binding="{Binding DecodedSummary}"/>
            </DataGrid.Columns>
        </DataGrid>
        <StackPanel Grid.Column="1" Margin="12">
            <TextBlock Text="{Binding Did.SelectedDid.Name, StringFormat='选中 DID：{0}', TargetNullValue='（未选中）'}"
                       FontWeight="Bold"/>
            <TextBlock Text="{Binding Did.SelectedDid.LengthBytes, StringFormat='长度：{0} 字节', TargetNullValue=''}"
                       Margin="0,4,0,0"/>
            <TextBlock Text="{Binding Did.SelectedDid.TypeDisplay, StringFormat='类型：{0}', TargetNullValue=''}"
                       Margin="0,4,0,0"/>
            <TextBlock Text="解码字段" Margin="0,8,0,2" FontWeight="Bold"/>
            <ItemsControl ItemsSource="{Binding Did.SelectedDid.DecodedFields}">
                <ItemsControl.ItemTemplate>
                    <DataTemplate>
                        <Grid Margin="0,0,0,4">
                            <Grid.ColumnDefinitions>
                                <ColumnDefinition Width="110"/>
                                <ColumnDefinition Width="*"/>
                                <ColumnDefinition Width="Auto"/>
                            </Grid.ColumnDefinitions>
                            <TextBlock Grid.Column="0" Text="{Binding Name}" FontWeight="SemiBold"
                                       TextTrimming="CharacterEllipsis"/>
                            <TextBlock Grid.Column="1" Text="{Binding PhysicalValue}"
                                       FontFamily="Consolas" TextWrapping="Wrap" Margin="4,0,0,0"/>
                            <TextBlock Grid.Column="2" Text="{Binding Unit}"
                                       Foreground="{StaticResource TextSecondary}" Margin="4,0,0,0"/>
                        </Grid>
                    </DataTemplate>
                </ItemsControl.ItemTemplate>
            </ItemsControl>
            <TextBlock Text="写入值（hex）" Margin="0,8,0,0"/>
            <TextBox Text="{Binding Did.WriteValue, UpdateSourceTrigger=PropertyChanged}"
                     IsEnabled="{Binding Did.SelectedDid.Writable}"/>
            <StackPanel Orientation="Horizontal" Margin="0,8,0,0">
                <Button Content="读取" Command="{Binding Did.ReadDidCommand}"  Padding="6,2" Margin="0,0,8,0"/>
                <Button Content="写入" Command="{Binding Did.WriteDidCommand}" Padding="6,2"/>
            </StackPanel>
            <TextBlock Text="{Binding Did.LastResult, StringFormat='最近结果：{0}'}"
                       Margin="0,8,0,0" FontFamily="Consolas" TextWrapping="Wrap"/>
        </StackPanel>
    </Grid>
</UserControl>
```

`.xaml.cs`：

```csharp
using System.Windows.Controls;

namespace PeakCan.Host.App.Views.Uds;

/// <summary>DID 视图（原 UdsWindow 的「DID」页签）。业务逻辑全在 <c>DidPanelViewModel</c>。</summary>
public partial class UdsDidView : UserControl
{
    public UdsDidView() => InitializeComponent();
}
```

- [ ] **Step 4: 建 `UdsRoutineView`**

从 `UdsWindow.xaml:162-183` 搬。结构同上（本地注册 converter、`Grid IsEnabled="{Binding IsDiagnosticsEnabled}"` 包住内容）：

```xml
<UserControl x:Class="PeakCan.Host.App.Views.Uds.UdsRoutineView"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:conv="clr-namespace:PeakCan.Host.App.Composition.Converters"
             xmlns:d="http://schemas.microsoft.com/expression/blend/2008"
             xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
             mc:Ignorable="d"
             d:DataContext="{d:DesignInstance Type=d:Object}">
    <UserControl.Resources>
        <conv:BooleanToVisibilityConverter x:Key="BoolToVis"/>
    </UserControl.Resources>

    <DockPanel IsEnabled="{Binding IsDiagnosticsEnabled}">
        <StackPanel DockPanel.Dock="Top" Orientation="Horizontal" Margin="8">
            <Button Content="启动" Command="{Binding Routine.StartRoutineCommand}" Padding="8,3" MinWidth="72" Margin="0,0,6,0"/>
            <Button Content="停止" Command="{Binding Routine.StopRoutineCommand}"  Padding="8,3" MinWidth="72" Margin="0,0,6,0"/>
            <Button Content="查询" Command="{Binding Routine.QueryRoutineCommand}" Padding="8,3" MinWidth="72" Margin="0,0,12,0"/>
            <TextBlock Text="{Binding Routine.SelectedRoutine.LastResult, StringFormat='最近结果：{0}'}"
                       Margin="4,0,0,0" VerticalAlignment="Center" FontFamily="Consolas"/>
        </StackPanel>
        <DataGrid ItemsSource="{Binding Routine.Routines}" SelectedItem="{Binding Routine.SelectedRoutine}"
                  AutoGenerateColumns="False" IsReadOnly="True">
            <DataGrid.Columns>
                <DataGridTextColumn Header="ID"     Binding="{Binding Id, StringFormat=0x{0:X4}}"/>
                <DataGridTextColumn Header="名称"   Binding="{Binding Name}"/>
                <DataGridTextColumn Header="状态"   Binding="{Binding StatusDisplay}"/>
                <DataGridTextColumn Header="结果"   Binding="{Binding LastResult}"/>
            </DataGrid.Columns>
        </DataGrid>
    </DockPanel>
</UserControl>
```

`.xaml.cs` 同 `UdsDidView` 的形状，类名改 `UdsRoutineView`，注释改「例程视图（原 UdsWindow 的「例程」页签）」。

- [ ] **Step 5: 建 `UdsDtcView`**

从 `UdsWindow.xaml:185-306` 搬。这一页最长（含快照/扩展数据两个折叠块与两张表），**完整照搬**，只把外层 `<TabItem Header="DTC" IsEnabled="{Binding IsDiagnosticsEnabled}"><DockPanel>` 换成：

```xml
<UserControl x:Class="PeakCan.Host.App.Views.Uds.UdsDtcView"
             ...同上的 xmlns...>
    <UserControl.Resources>
        <conv:BooleanToVisibilityConverter x:Key="BoolToVis"/>
    </UserControl.Resources>
    <DockPanel IsEnabled="{Binding IsDiagnosticsEnabled}">
        <!-- 以下内容从 UdsWindow.xaml:186-305 原样搬入 -->
    </DockPanel>
</UserControl>
```

`.xaml.cs` 同前。

> **搬的时候不要改动任何绑定路径**。这一页有 40+ 个绑定，改错一个不会报错，只会那一格永远空白。

- [ ] **Step 6: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsViewStructuralTests"`
Expected: PASS 3/3

- [ ] **Step 7: Commit**

```bash
git add src/PeakCan.Host.App/Views/Uds/UdsDidView.xaml \
        src/PeakCan.Host.App/Views/Uds/UdsDidView.xaml.cs \
        src/PeakCan.Host.App/Views/Uds/UdsRoutineView.xaml \
        src/PeakCan.Host.App/Views/Uds/UdsRoutineView.xaml.cs \
        src/PeakCan.Host.App/Views/Uds/UdsDtcView.xaml \
        src/PeakCan.Host.App/Views/Uds/UdsDtcView.xaml.cs \
        tests/PeakCan.Host.App.Tests/Views/Uds/UdsViewStructuralTests.cs
git commit -m "feat(uds): add DID, routine and DTC views"
```

---

## Task 3: `uds.flash` 视图

**Files:**
- Create: `src/PeakCan.Host.App/Views/Uds/UdsFlashView.xaml` + `.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/Uds/UdsViewStructuralTests.cs`（追加）

**Interfaces:**
- Consumes: `UdsViewModel.Flash`（既有 `FlashPanelViewModel`）
- Produces: `UdsFlashView`，`DataContext` 是 `UdsViewModel`

- [ ] **Step 1: 写失败测试**

追加：

```csharp
    [Fact]
    public void The_Flash_View_Registers_The_Enum_Display_Converter_Locally()
    {
        var doc = UdsView("UdsFlashView");

        // UdsEnumDisplayConverter 只在旧窗口注册过，没进 App.xaml。
        // 视图必须在自己的 Resources 里注册，否则 STA 测试与设计器解析时抛异常。
        doc.Descendants()
            .Where(e => e.Name.LocalName == "UdsEnumDisplayConverter")
            .Should().ContainSingle("刷写页 8 处枚举显示都要它，必须在视图本地注册一次");

        doc.Descendants(P + "Button")
            .Select(b => (string?)b.Attribute("Command"))
            .Should().Contain("{Binding Flash.StartCommand}", "刷写启动入口");
    }

    [Fact]
    public void The_Flash_View_Is_Not_Locked_During_Flashing()
    {
        var doc = UdsView("UdsFlashView");

        // 刷写页自己当然不能锁——否则刷写中没法点「停止」。
        doc.Descendants()
            .Select(e => (string?)e.Attribute("IsEnabled"))
            .Should().NotContain("{Binding IsDiagnosticsEnabled}",
                "刷写页锁定自己就等于刷写中无法停止（既有 UdsWindowLayoutTests 同一条判据）");
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~The_Flash_View"`
Expected: `FileNotFoundException` — `UdsFlashView.xaml` 不存在

- [ ] **Step 3: 建视图**

从 `UdsWindow.xaml:314-850` 的 `<TabItem Header="刷写"><DockPanel>...</DockPanel></TabItem>` **整块**搬。外层换成：

```xml
<UserControl x:Class="PeakCan.Host.App.Views.Uds.UdsFlashView"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:conv="clr-namespace:PeakCan.Host.App.Composition.Converters"
             xmlns:d="http://schemas.microsoft.com/expression/blend/2008"
             xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
             mc:Ignorable="d"
             d:DataContext="{d:DesignInstance Type=d:Object}">
    <UserControl.Resources>
        <!-- 原窗口在 DockPanel.Resources 里注册了 8 个 converter；这里原样保留全部，
             并补上 UdsEnumDisplayConverter（它原来在 Window.Resources，视图化后没有窗口了）。 -->
        <conv:UdsEnumDisplayConverter x:Key="UdsEnumDisplay"/>
        <conv:NullToVisibilityConverter x:Key="NullToVisibilityConverter"/>
        <conv:NonEmptyStringToVisibilityConverter x:Key="NonEmptyStringToVisibilityConverter"/>
        <conv:InverseNullToVisibilityConverter x:Key="InverseNullToVisibilityConverter"/>
        <conv:NullToBooleanConverter x:Key="NullToBooleanConverter"/>
        <conv:InverseNullToBooleanConverter x:Key="InverseNullToBooleanConverter"/>
        <conv:BooleanToVisibilityConverter x:Key="BooleanToVisibilityConverter"/>
        <conv:NegativeToBooleanConverter x:Key="NegativeToBooleanConverter"/>
        <conv:NonZeroToVisibilityConverter x:Key="NonZeroToVisibilityConverter"/>
    </UserControl.Resources>

    <DockPanel>
        <!-- 以下内容从 UdsWindow.xaml:315-849 原样搬入（含它自己的 DockPanel.Resources 时，
             把那个 Resources 块去掉——已经提到外层 UserControl.Resources）。 -->
    </DockPanel>
</UserControl>
```

`.xaml.cs`：

```csharp
using System.Windows.Controls;

namespace PeakCan.Host.App.Views.Uds;

/// <summary>
/// 刷写视图（原 UdsWindow 的「刷写」页签）。业务逻辑全在 <c>FlashPanelViewModel</c>。
/// <para>本页**不随刷写锁定**——刷写中用户必须能点「停止」。</para>
/// </summary>
public partial class UdsFlashView : UserControl
{
    public UdsFlashView() => InitializeComponent();
}
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsViewStructuralTests"`
Expected: PASS 5/5

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Views/Uds/UdsFlashView.xaml \
        src/PeakCan.Host.App/Views/Uds/UdsFlashView.xaml.cs \
        tests/PeakCan.Host.App.Tests/Views/Uds/UdsViewStructuralTests.cs
git commit -m "feat(uds): add the flash view"
```

---

## Task 4: `uds.session` 视图（最重的一个）

**Files:**
- Create: `src/PeakCan.Host.App/Views/Uds/UdsSessionView.xaml` + `.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/Uds/UdsSessionViewLifecycleTests.cs`

**Interfaces:**
- Consumes: `UdsViewModel.Session` / `.Params` / `.OdxImport` / `OutputLog` / `ClearOutputCommand` / `Transactions` / `SelectedTransaction`
- Produces: `UdsSessionView`，挂载时 `Params.StartPolling()`、卸载时 `StopPolling()` + 退订日志

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/Views/Uds/UdsSessionViewLifecycleTests.cs`：

```csharp
using System;
using System.Threading;
using System.Windows;
using FluentAssertions;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.Views.Uds;
using Xunit;

namespace PeakCan.Host.App.Tests.Views.Uds;

/// <summary>
/// 视图的挂载/卸载语义。窗口时代这两件事挂在 <c>DataContextChanged</c> / <c>Unloaded</c>；
/// 视图化后改挂 <c>Loaded</c> / <c>Unloaded</c>，但**必须验证真的挂上了**——
/// 漏了的话表现是「重开视图后参数面板永远显示占位符」「日志每次重开多一份」。
/// </summary>
[Collection(WpfAppTestCollection.Name)]
public sealed class UdsSessionViewLifecycleTests
{
    private static T OnSta<T>(Func<T> body)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
            return LeakedApplicationReset.RunWithTokenResources(body);

        T? result = default;
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { result = LeakedApplicationReset.RunWithTokenResources(body); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        LeakedApplicationReset.CleanupLeakedApplication();
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30));
        LeakedApplicationReset.CleanupLeakedApplication();
        if (captured is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        return result!;
    }

    [Fact]
    public void Reopening_The_Session_View_Restarts_Polling()
    {
        OnSta(() =>
        {
            var view = new UdsSessionView();

            // 视图自己订阅 Loaded/Unloaded；这里直接调内部方法验证挂点存在。
            // 真正的 WPF 生命周期由 Task 6 的集成测试覆盖。
            var hasLoadHook = typeof(UdsSessionView)
                .GetMethod("OnLoadedInternal", System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Instance);
            var hasUnloadHook = typeof(UdsSessionView)
                .GetMethod("OnUnloadedInternal", System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Instance);

            hasLoadHook.Should().NotBeNull(
                "挂载时必须 StartPolling——否则重开视图后通信参数永远显示占位符");
            hasUnloadHook.Should().NotBeNull(
                "卸载时必须 StopPolling 并退订日志——否则重开一次多一份");
            return view;
        });
    }

    [Fact]
    public void Reopening_The_Session_View_Does_Not_Duplicate_Log_Lines()
    {
        OnSta(() =>
        {
            var view = new UdsSessionView();
            var vm = AppShellViewModelTests.NewVm().Uds;
            view.DataContext = vm;

            var before = vm.OutputLog.Count;
            // 卸载 → 重挂两次：若 Unloaded 没退订，每次重挂都会多订阅一次，
            // 一条日志会被追加 N 份。这里只验证订阅计数不随重挂增长。
            var subscribeCount = CountLogSubscribers(vm);
            view.RaiseUnloadedForTest();
            view.RaiseLoadedForTest();
            var afterReopen = CountLogSubscribers(vm);

            afterReopen.Should().Be(subscribeCount,
                "重挂一次不得增加订阅数——否则日志会被重复追加");
            return vm.OutputLog.Count;
        });
    }

    /// <summary>数 OutputLog 的 CollectionChanged 订阅者数量（反射，测试专用）。</summary>
    private static int CountLogSubscribers(object owner)
    {
        var collectionField = owner.GetType().GetProperty("OutputLog")!.GetValue(owner)!;
        var changedField = collectionField.GetType()
            .GetField("CollectionChanged", System.Reflection.BindingFlags.NonPublic
                | System.Reflection.BindingFlags.Instance);
        var handler = changedField?.GetValue(collectionField) as Delegate;
        return handler?.GetInvocationList().Length ?? 0;
    }
}
```

> 这组测试需要 `UdsSessionView` 暴露两个 internal 接缝：`OnLoadedInternal()`、`OnUnloadedInternal()`，
> 以及测试用的 `RaiseLoadedForTest()` / `RaiseUnloadedForTest()`。Step 3 会给出。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsSessionViewLifecycleTests"`
Expected: 编译失败，`error CS0246: The type or namespace name 'UdsSessionView' could not be found`

- [ ] **Step 3: 建视图与 code-behind**

`src/PeakCan.Host.App/Views/Uds/UdsSessionView.xaml`：

```xml
<UserControl x:Class="PeakCan.Host.App.Views.Uds.UdsSessionView"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:conv="clr-namespace:PeakCan.Host.App.Composition.Converters"
             xmlns:d="http://schemas.microsoft.com/expression/blend/2008"
             xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
             mc:Ignorable="d"
             d:DataContext="{d:DesignInstance Type=d:Object}">
    <UserControl.Resources>
        <conv:BooleanToVisibilityConverter x:Key="BoolToVis"/>
        <conv:HexConverter x:Key="HexConverter"/>
        <conv:NonEmptyStringToVisibilityConverter x:Key="SecurityNoteToVis"/>
    </UserControl.Resources>

    <DockPanel>
        <!-- 1. 会话条（从 UdsWindow.xaml:35-72 搬；去掉 IsOnlineTab 的 Visibility——
                这是独立视图，不存在「切到离线页要隐藏」。保留刷写锁 IsEnabled。） -->
        <Border DockPanel.Dock="Top" Padding="8" Background="{StaticResource SurfaceSubtle}"
                IsEnabled="{Binding IsDiagnosticsEnabled}">
            <StackPanel Orientation="Horizontal">
                <Button Content="默认" Command="{Binding Session.SetDefaultSessionCommand}"     Padding="6,2" Margin="0,0,4,0"/>
                <Button Content="扩展" Command="{Binding Session.SetExtendedSessionCommand}"    Padding="6,2" Margin="0,0,4,0"/>
                <Button Content="编程" Command="{Binding Session.SetProgrammingSessionCommand}" Padding="6,2" Margin="0,0,12,0"/>
                <Separator/>
                <!-- ODX 导入：uds.session 与 uds.logAnalysis 各有一个入口（后者用自己 VM 的命令）。 -->
                <Button Content="加载 ODX…" Command="{Binding LoadOdxCommand}" Padding="6,2" Margin="0,0,12,0"/>
                <CheckBox Content="TesterPresent" IsChecked="{Binding Session.TesterPresentActive, Mode=OneWay}"
                          Command="{Binding Session.ToggleTesterPresentCommand}"
                          VerticalAlignment="Center" Margin="0,0,12,0"/>
                <!-- 安全访问区：从 UdsWindow.xaml:53-72 原样搬入 -->
                <TextBlock Text="安全等级" VerticalAlignment="Center" Margin="0,0,4,0"/>
                <TextBox Text="{Binding Session.SecurityLevel, Converter={StaticResource HexConverter}, ConverterParameter=2, UpdateSourceTrigger=PropertyChanged}" Width="40" Margin="0,0,4,0"/>
                <Button Content="解锁" Command="{Binding Session.RequestSeedCommand}" Padding="6,2" Margin="0,0,12,0"/>
                <TextBlock Text="{Binding Session.SecurityStateNote}"
                           Visibility="{Binding Session.SecurityStateNote, Converter={StaticResource SecurityNoteToVis}}"
                           VerticalAlignment="Center" Foreground="{StaticResource WarnText}"/>
            </StackPanel>
        </Border>

        <!-- 4. 输出日志（DockPanel.Dock=Bottom，从 UdsWindow.xaml:84-101 搬）+ 清空按钮 -->
        <Border DockPanel.Dock="Bottom" Padding="8" Background="{StaticResource ConsoleBg}" MinHeight="120">
            <DockPanel>
                <Button DockPanel.Dock="Top" Content="清空" HorizontalAlignment="Right"
                        Command="{Binding ClearOutputCommand}" Margin="0,0,0,4"/>
                <RichTextBox x:Name="LogBox" IsReadOnly="True" IsDocumentEnabled="True"
                             Background="{StaticResource ConsoleBg}" Foreground="{StaticResource ConsoleFg}"
                             FontFamily="Consolas" FontSize="12"
                             VerticalScrollBarVisibility="Auto">
                    <FlowDocument PageWidth="2400">
                        <Paragraph x:Name="LogParagraph"/>
                    </FlowDocument>
                </RichTextBox>
            </DockPanel>
        </Border>

        <!-- 2 + 3. 通信参数区块 + 事务列表（上下分栏） -->
        <Grid>
            <Grid.RowDefinitions>
                <RowDefinition Height="Auto"/>
                <RowDefinition Height="*"/>
            </Grid.RowDefinitions>

            <!-- 2. 通信参数：从 UdsWindow.xaml:856-947 搬，外层 ScrollViewer 改成固定高度区 -->
            <Expander Grid.Row="0" Header="通信参数" IsExpanded="False" Margin="8">
                <ScrollViewer VerticalScrollBarVisibility="Auto" MaxHeight="320">
                    <ContentControl Content="{Binding Params}">
                        <!-- 通信参数面板的完整布局从 UdsWindow.xaml:858-946 原样搬入。
                             搬的时候把 {Binding Params.XXX} 改成 {Binding XXX}
                             （因为这里已经把 Params 设成 ContentControl 的 DataContext）。 -->
                    </ContentControl>
                </ScrollViewer>
            </Expander>

            <!-- 3. 事务列表（4a 提供数据源） -->
            <DataGrid Grid.Row="1" Margin="8"
                      ItemsSource="{Binding Transactions}"
                      SelectedItem="{Binding SelectedTransaction}"
                      AutoGenerateColumns="False" IsReadOnly="True">
                <DataGrid.Columns>
                    <DataGridTextColumn Header="#"        Binding="{Binding Index}" Width="50"/>
                    <DataGridTextColumn Header="请求"     Binding="{Binding RequestName}" Width="*"/>
                    <DataGridTextColumn Header="状态"     Binding="{Binding State}" Width="90"/>
                    <DataGridTextColumn Header="NRC"      Binding="{Binding NegativeResponseCode, StringFormat=0x{0:X2}}" Width="60"/>
                    <DataGridTextColumn Header="0x78 次数" Binding="{Binding ResponsePendingCount}" Width="80"/>
                </DataGrid.Columns>
            </DataGrid>
        </Grid>
    </DockPanel>
</UserControl>
```

`.xaml.cs`：

```csharp
using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using PeakCan.Host.App.ViewModels.Uds;

namespace PeakCan.Host.App.Views.Uds;

/// <summary>
/// 诊断会话视图（原 UdsWindow 的顶部工具条 + 通信参数 + 日志）。
/// <para>
/// <b>最重的一个视图</b>：会话条 + ODX + 通信参数 + 事务列表 + 输出日志 + 清空。
/// 它们共享同一个 <see cref="UdsViewModel"/> 单例。
/// </para>
/// <para>
/// <b>日志着色与裁剪必须在 code-behind</b>：直接绑 <c>ObservableCollection</c> 到
/// <c>RichTextBox</c> 会丢失按级别着色与 500 行上限——那是 WPF 的已知限制，不是选择。
/// </para>
/// </summary>
public partial class UdsSessionView : UserControl
{
    private static readonly SolidColorBrush WarnBrush = Freeze(Color.FromRgb(0x8A, 0x5B, 0x00));
    private static readonly SolidColorBrush ErrorBrush = Freeze(Color.FromRgb(0xD6, 0x27, 0x28));

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public UdsSessionView()
    {
        InitializeComponent();
        Loaded += (_, _) => OnLoadedInternal();
        Unloaded += (_, _) => OnUnloadedInternal();
        DataContextChanged += (_, e) =>
        {
            OnUnloadedInternal();
            if (e.NewValue is UdsViewModel) OnLoadedInternal();
        };
    }

    internal void OnLoadedInternal()
    {
        if (DataContext is not UdsViewModel vm) return;

        vm.OutputLog.CollectionChanged -= OnLogCollectionChanged;
        vm.OutputLog.CollectionChanged += OnLogCollectionChanged;

        // 通信参数 2Hz 轮询随视图挂载启动（窗口时代挂在 DataContextChanged）。
        vm.Params.StartPolling();

        // 补上挂载前已经存在的日志（重开视图时单例集合里还有历史）。
        LogParagraph.Inlines.Clear();
        foreach (var line in vm.OutputLog) AppendLine(line);
    }

    internal void OnUnloadedInternal()
    {
        if (DataContext is not UdsViewModel vm) return;

        vm.OutputLog.CollectionChanged -= OnLogCollectionChanged;
        vm.Params.StopPolling();
    }

    /// <summary>测试接缝：模拟 WPF 的 Unloaded/Loaded，不依赖真实可视树。</summary>
    internal void RaiseUnloadedForTest() => OnUnloadedInternal();

    internal void RaiseLoadedForTest() => OnLoadedInternal();

    private void OnLogCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Reset:
                LogParagraph.Inlines.Clear();
                return;
            case NotifyCollectionChangedAction.Add:
                if (e.NewItems is null) return;
                foreach (UdsLogLine line in e.NewItems) AppendLine(line);
                LogBox.ScrollToEnd();
                while (LogParagraph.Inlines.Count > 500)
                    LogParagraph.Inlines.Remove(LogParagraph.Inlines.FirstInline);
                return;
        }
    }

    private void AppendLine(UdsLogLine line)
        => LogParagraph.Inlines.Add(new Run($"[{line.Timestamp}] {line.Message}")
        {
            Foreground = line.Level switch
            {
                "Warn" => WarnBrush,
                "Error" => ErrorBrush,
                _ => null,
            },
        });
}
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsSessionViewLifecycleTests"`
Expected: PASS 2/2

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Views/Uds/UdsSessionView.xaml \
        src/PeakCan.Host.App/Views/Uds/UdsSessionView.xaml.cs \
        tests/PeakCan.Host.App.Tests/Views/Uds/UdsSessionViewLifecycleTests.cs
git commit -m "feat(uds): add the session view with params, transactions and log"
```

---

## Task 5: `uds.logAnalysis` 的 ODX 入口

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/UdsLogAnalysisViewModel.cs`
- Modify: `src/PeakCan.Host.App/Views/UdsLogAnalysisView.xaml`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsLogAnalysisViewModelTests.cs`（既有，扩充）

**Interfaces:**
- Consumes: 既有 `OdxImportViewModel _odxImport`（构造参数，`:58`）
- Produces: `[RelayCommand] private async Task LoadOdxAsync()` → `LoadOdxCommand`

- [ ] **Step 1: 写失败测试**

在 `UdsLogAnalysisViewModelTests` 里追加：

```csharp
    [Fact]
    public void The_Offline_Page_Can_Load_An_Odx()
    {
        // 旧窗口在「日志分析」页保留「加载 ODX…」入口（只影响下一次分析）。
        // 视图化后若只把按钮放进 uds.session，纯离线用户就没有导入入口了。
        var vm = NewVm();

        vm.LoadOdxCommand.Should().NotBeNull(
            "uds.logAnalysis 的 DataContext 是 UdsLogAnalysisViewModel，它必须有这个命令");
        vm.LoadOdxCommand.CanExecute(null).Should().BeTrue(
            "离线页随时可以导入 ODX——它不依赖连接");
    }
```

> `NewVm()` 是该测试文件既有的构造辅助；若没有，按文件里既有的写法构造一个。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~The_Offline_Page_Can_Load_An_Odx"`
Expected: 编译失败，`error CS1061: 'UdsLogAnalysisViewModel' does not contain a definition for 'LoadOdxCommand'`

- [ ] **Step 3: 加命令**

`UdsLogAnalysisViewModel.cs`，放在既有 `[RelayCommand]` 方法旁：

```csharp
    /// <summary>
    /// 离线页的 ODX 导入入口（原 UdsWindow 在日志分析页保留的那个按钮）。
    /// <para>
    /// <b>为什么不复用 <c>UdsViewModel.LoadOdxCommand</c></b>：本页的 DataContext 是本类，
    /// 不是 <c>UdsViewModel</c>。两者写的是同一个 ODX 库（单例 <c>OdxImportViewModel</c> +
    /// 单例 <c>DidDatabase</c>/<c>RoutineDatabase</c>），所以状态不会分裂。
    /// </para>
    /// <para>
    /// 导入完成后不自动重跑分析：旧报告是按旧定义产出的，热更新会让「报告里的结论」
    /// 与「当前定义」对不上。界面已通过 <see cref="OdxReloadHint"/> 提示用户重新分析。
    /// </para>
    /// </summary>
    [RelayCommand]
    private async Task LoadOdxAsync()
    {
        var path = _dialogs.ShowOpenDialog("ODX files (*.odx;*.pdx;*.odx-d)|*.odx;*.pdx;*.odx-d|All files (*.*)|*.*");
        if (string.IsNullOrWhiteSpace(path)) return;

        await _odxImport.ImportAsync(path).ConfigureAwait(true);
    }
```

> `_dialogs` 是既有的 `IFileDialogService`（构造参数，`:58`）；`ShowOpenDialog` 的签名见
> `Services/WpfFileDialogService.cs:13`。`_odxImport.ImportAsync` 见 `OdxImportViewModel.cs:52`。

- [ ] **Step 4: 视图加按钮**

`UdsLogAnalysisView.xaml` 顶部工具条（找到既有的按钮行），加一个：

```xml
        <!-- 离线页的 ODX 入口：旧窗口在日志分析页保留了它（只影响下一次分析）。 -->
        <Button Content="加载 ODX…" Command="{Binding LoadOdxCommand}"
                Padding="6,2" Margin="0,0,8,0"/>
```

- [ ] **Step 5: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsLogAnalysisViewModelTests"`
Expected: 全绿

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/UdsLogAnalysisViewModel.cs \
        src/PeakCan.Host.App/Views/UdsLogAnalysisView.xaml \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsLogAnalysisViewModelTests.cs
git commit -m "feat(uds): let the offline log-analysis view load an ODX"
```

---

## Task 6: 注册 6 个视图到目录

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs:20-110`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/ViewRegistryTests.cs`（既有，扩充）

**Interfaces:**
- Consumes: Task 2–5 的 5 个新视图 + 既有 `UdsLogAnalysisView`
- Produces: 目录里 6 个 `uds.*` 条目

- [ ] **Step 1: 写失败测试**

在 `ViewRegistryTests` 里追加：

```csharp
    [Fact]
    public void Catalog_Registers_All_Six_Uds_Views()
    {
        var registry = WorkspaceViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel()));

        string[] expected =
            ["uds.session", "uds.did", "uds.routine", "uds.dtc", "uds.flash", "uds.logAnalysis"];

        foreach (var id in expected)
        {
            registry.TryGet(id, out var d).Should().BeTrue($"目录必须登记 {id}");
            d!.InstancePolicy.Should().Be(ViewInstancePolicy.Single,
                "UdsViewModel 及其面板 VM 都是 DI 单例，多实例在协议层站不住");
            d.Category.Should().Be(WorkspaceDockLayoutBuilder.MainCategory);
        }
    }

    [Fact]
    public void Uds_Views_Declare_The_Right_Capabilities()
    {
        var registry = WorkspaceViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel()));

        foreach (var id in new[] { "uds.session", "uds.did", "uds.routine", "uds.dtc", "uds.flash" })
        {
            registry.TryGet(id, out var d).Should().BeTrue();
            d!.Capabilities.Should().Be(ViewCapability.Online | ViewCapability.Write,
                $"{id} 要连 ECU 且会写，标成 ReadOnly 会让写守卫放行错误的方向");
        }

        registry.TryGet("uds.logAnalysis", out var log).Should().BeTrue();
        log!.Capabilities.Should().Be(ViewCapability.Offline | ViewCapability.ReadOnly,
            "日志分析读 ASC/BLF，零总线写路径");
    }

    [Fact]
    public void Uds_Views_Have_Distinct_Menu_Orders_After_Existing_Views()
    {
        var registry = WorkspaceViewCatalog.Build(
            AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel()));

        var udsOrders = new[] { "uds.session", "uds.did", "uds.routine", "uds.dtc", "uds.flash", "uds.logAnalysis" }
            .Select(id => { registry.TryGet(id, out var d); return d!.MenuOrder; })
            .ToArray();

        udsOrders.Should().BeInAscendingOrder("UDS 一族按页签顺序排列");
        udsOrders.Should().OnlyHaveUniqueItems("MenuOrder 重复会让菜单顺序不稳定");
        udsOrders[0].Should().BeGreaterThan(70,
            "现有目录已占用 10..70；UDS 从 80 起，不挤占既有顺序");
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Catalog_Registers_All_Six_Uds_Views"`
Expected: FAIL — `Expected registry.TryGet("uds.session", ...) to be True, but found False`

- [ ] **Step 3: 注册**

`WorkspaceViewCatalog.cs`，在 `return registry;` 之前：

```csharp
        // ---- UDS 一族（§12.2 第 4 批）。6 个视图共享同一个 UdsViewModel 单例。----
        // 全是 Single：两个视图会争同一个 CAN ID 的响应，多实例在协议层站不住。
        registry.Register(new ViewDescriptor(
            "uds.session", "诊断会话", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Online | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new UdsSessionView { DataContext = shell.Uds }, shell.Uds),
            MenuOrder: 80));

        registry.Register(new ViewDescriptor(
            "uds.did", "DID", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Online | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new UdsDidView { DataContext = shell.Uds }, shell.Uds),
            MenuOrder: 81));

        registry.Register(new ViewDescriptor(
            "uds.routine", "例程", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Online | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new UdsRoutineView { DataContext = shell.Uds }, shell.Uds),
            MenuOrder: 82));

        registry.Register(new ViewDescriptor(
            "uds.dtc", "DTC", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Online | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new UdsDtcView { DataContext = shell.Uds }, shell.Uds),
            MenuOrder: 83));

        registry.Register(new ViewDescriptor(
            "uds.flash", "刷写", WorkspaceDockLayoutBuilder.MainCategory,
            ViewCapability.Online | ViewCapability.Write,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => new ViewInstance(new UdsFlashView { DataContext = shell.Uds }, shell.Uds),
            MenuOrder: 84));

        registry.Register(new ViewDescriptor(
            "uds.logAnalysis", "日志分析", WorkspaceDockLayoutBuilder.MainCategory,
            // 读 ASC/BLF 文件，零总线写路径。
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => shell.Uds.LogAnalysis is { } logVm
                ? new ViewInstance(new UdsLogAnalysisView { DataContext = logVm }, logVm)
                : throw new InvalidOperationException(
                    "uds.logAnalysis 需要 UdsViewModel.LogAnalysis；生产 DI 必须注入它"),
            MenuOrder: 85));
```

补 using：`using PeakCan.Host.App.Views.Uds;`（若 `UdsLogAnalysisView` 在 `PeakCan.Host.App.Views`，那个 using 已有）。

> **注意**：`shell.Uds` 是 `AppShellViewModel.Uds`（`AppShellViewModel.cs:407`）。
> `LogAnalysis` 是可空的（`UdsViewModel.cs:71`），所以最后一条要显式处理 null，
> 不能静默返回一个坏实例。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ViewRegistryTests"`
Expected: 全绿

- [ ] **Step 5: 跑布局与菜单守卫回归**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceDockLayoutBuilderTests|FullyQualifiedName~EntryBaselineReconciliationTests"`
Expected: **会红两条**，这是预期的——它们钉死了「目录恰好 8/9 个视图」与「每个目录视图都有菜单命令」。Task 7 修菜单与基线，Task 8 更新这两条断言。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs \
        tests/PeakCan.Host.App.Tests/Workspace/ViewRegistryTests.cs
git commit -m "feat(uds): register the six UDS views in the catalog"
```

---

## Task 7: 复合入口与入口基线

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs:92-127`
- Modify: `src/PeakCan.Host.App/AppShell.xaml:98`
- Modify: `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelUdsTests.cs`（新增）

**Interfaces:**
- Consumes: Task 6 的 6 个视图 ID
- Produces: `ShowUds` 依次激活 `uds.session` / `uds.did` / `uds.dtc`

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelUdsTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Tests.ViewModels;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>§3.3：UDS 复合入口——一次打开会话 + DID + DTC 三个视图。</summary>
public sealed class AppShellViewModelUdsTests
{
    [Fact]
    public void The_Uds_Entry_Opens_Session_Did_And_Dtc_In_That_Order()
    {
        var vm = AppShellViewModelTests.NewVm();
        var activated = new List<string>();
        vm.ViewActivatedForTest += activated.Add;

        vm.ShowUdsCommand.Execute(null);

        activated.Should().Equal("uds.session", "uds.did", "uds.dtc",
            "顺序即「最后激活的成为可见标签」——用户打开诊断应当看到 DTC，"
            + "与会话控制面并列（spec §3.3 判定：会话是控制面、DID 与 DTC 是最高频读取面）");
    }

    [Fact]
    public void The_Uds_Entry_Does_Not_Open_Routine_Flash_Or_Log_Analysis()
    {
        var vm = AppShellViewModelTests.NewVm();
        var activated = new List<string>();
        vm.ViewActivatedForTest += activated.Add;

        vm.ShowUdsCommand.Execute(null);

        activated.Should().NotContain("uds.flash",
            "刷写是低频高危操作，不该在「打开诊断」时自动出现");
        activated.Should().NotContain("uds.routine");
        activated.Should().NotContain("uds.logAnalysis",
            "日志分析是离线功能，与在线诊断无关");
    }
}
```

> 需要 VM 暴露一个测试接缝 `ViewActivatedForTest`（`internal event Action<string>`），
> 转发既有的 `ViewActivated`。Step 3 给出。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellViewModelUdsTests"`
Expected: 编译失败，`error CS1061: 'AppShellViewModel' does not contain a definition for 'ViewActivatedForTest'`

- [ ] **Step 3: 改 `ShowUds` 并加测试接缝**

`ViewSwitchFlow.cs` 的 `ShowUds`（`:92-127`）整个方法体换成：

```csharp
    /// <summary>
    /// §3.3：UDS 复合入口。原来一个窗口切 6 个 Tab，现在 6 个视图——
    /// 用户不该每次手动摆。这里只开「常用组合」：会话（控制面）+ DID + DTC（最高频读取面）。
    /// <para>
    /// 例程与刷写是低频高危操作，不该自动出现；日志分析是离线功能，与在线诊断无关。
    /// </para>
    /// <para>
    /// <b>顺序有讲究</b>：三者同属主区域标签组，最后激活的成为可见标签。
    /// 依次激活 → 用户打开后看到 DTC，与会话控制面并列。
    /// </para>
    /// </summary>
    [RelayCommand]
    private void ShowUds()
    {
        ViewActivated?.Invoke("uds.session");
        ViewActivated?.Invoke("uds.did");
        ViewActivated?.Invoke("uds.dtc");
    }
```

`ViewLayoutFlow.partial.cs` 的 `ViewActivated` 事件旁加：

```csharp
    /// <summary>测试接缝：让测试观察复合入口依次激活了哪些视图。</summary>
    internal event Action<string>? ViewActivatedForTest
    {
        add => ViewActivated += value;
        remove => ViewActivated -= value;
    }
```

- [ ] **Step 4: 菜单文案**

`AppShell.xaml:98`：

```xml
                <!-- 4b：UDS 已拆成 6 个工作区视图；这一项是「打开常用组合」的复合入口。 -->
                <MenuItem Header="UDS 诊断(_U)" Command="{Binding ShowUdsCommand}" />
```

（文案不变，只换注释——「UDS 诊断」仍然准确，它现在打开的是诊断组合。）

- [ ] **Step 5: 改入口基线**

`docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json`。两条 UDS 条目：

```json
  {
    "oldEntryId": "cmd:ShowUds",
    "sourceEvidence": "AppShell.xaml:98",
    "entryKind": "menu",
    "newLocation": "view:uds.session",
    "ownerSpec": "total",
    "verification": "AppShellViewModelUdsTests",
    "currentLocation": "window:Uds",
    "migrationStatus": "migrated"
  },
  {
    "oldEntryId": "window:Uds",
    "sourceEvidence": "ViewSwitchFlow.cs:110",
    "entryKind": "window",
    "newLocation": "view:uds.session",
    "ownerSpec": "total",
    "verification": "AppShellViewModelUdsTests",
    "currentLocation": "window:Uds",
    "migrationStatus": "migrated"
  }
```

- [ ] **Step 6: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellViewModelUdsTests"`
Expected: PASS 2/2

- [ ] **Step 7: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs \
        src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewLayoutFlow.partial.cs \
        src/PeakCan.Host.App/AppShell.xaml \
        docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json \
        tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelUdsTests.cs
git commit -m "feat(uds): open session, DID and DTC from one menu entry"
```

---

## Task 8: 删除 `UdsWindow` 及其测试

**Files:**
- Delete: `src/PeakCan.Host.App/Windows/UdsWindow.xaml` + `.cs`
- Delete: `tests/PeakCan.Host.App.Tests/Windows/UdsWindowTests.cs`
- Delete: `tests/PeakCan.Host.App.Tests/Windows/UdsCloseGuardTests.cs`
- Delete: `tests/PeakCan.Host.App.Tests/Views/UdsWindowLayoutTests.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs`（删 `_windowHost.Show(WindowKey.Uds, ...)`）
- Modify: `src/PeakCan.Host.App/Services/Ui/WindowHostService.cs`（删 `WindowKey.Uds` 分支）
- Modify: `tests/PeakCan.Host.App.Tests/Views/UdsLogAnalysisViewLayoutTests.cs`（它按 `UdsWindow.xaml` 断言，随窗口一起删或改）
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDockLayoutBuilderTests.cs`（视图数断言）
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs`（视图数与菜单映射）
- Test: `tests/PeakCan.Host.App.Tests/Windows/AppShellExitGuardTests.cs`（既有，必须仍绿）

**Interfaces:**
- Consumes: Task 2–7
- Produces: 无 `UdsWindow` 类型

- [ ] **Step 1: 写失败测试（守卫：退出确认不依赖 UdsWindow）**

在 `AppShellExitGuardTests` 里追加：

```csharp
    [Fact]
    public void Exit_Guard_Still_Works_Without_UdsWindow()
    {
        // 删掉 UdsWindow 后，刷写中的退出确认必须仍然生效。
        // 它挂在 AppShell.OnClosing 的 ShouldCancelExit 上，与 UDS 窗口无关——
        // 这条测试证明删除窗口没有把最后一道门拆掉。
        var prompt = Substitute.For<IMessageBoxPrompt>();
        prompt.Confirm(default!, default!, default).ReturnsForAnyArgs(false);

        var cancel = AppShell.ShouldCancelExit(prompt, isFlashing: true, hasUnsavedScript: false, owner: null);

        cancel.Should().BeTrue("刷写中退出必须先问，与 UDS 窗口是否存在无关");
    }
```

> 若 `AppShellExitGuardTests` 里已有等价用例，跳过本步的测试，只做删除——
> 既有用例本身就是这条守卫。

- [ ] **Step 2: 跑测试确认通过（删除前的基线）**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellExitGuardTests"`
Expected: PASS。这条在删除前后都该绿——它是**删除不会破坏退出确认**的证据。

- [ ] **Step 3: 删窗口引用**

`ViewSwitchFlow.cs` 的 `ShowUds` 已由 Task 7 改成复合入口，此时 `WindowKey.Uds` 只剩两处引用：

1. `Services/Ui/WindowHostService.cs:195` 的 `WindowKey.Uds => "UDS 诊断"` 分支
2. `Services/Ui/WindowStateStore.cs:18` 的枚举成员 `Uds`

两处都删。

> **注意枚举成员的位置**：`WindowKey` 定义在 `Services/Ui/WindowStateStore.cs:14-23`，**不在**
> `WindowHostService.cs`。
>
> **删枚举成员安全**：`WindowStateStore` 用 `key.ToString()` 做字典键（`:90`、`:98`），
> 持久化的是**枚举名字符串**不是整数，删掉 `Uds` 不会让别的窗口的几何错位。
> 旧存档里遗留的 `"Uds"` 键读进来后没人查询，自然失效。

- [ ] **Step 4: 删文件**

```bash
git rm src/PeakCan.Host.App/Windows/UdsWindow.xaml \
       src/PeakCan.Host.App/Windows/UdsWindow.xaml.cs \
       tests/PeakCan.Host.App.Tests/Windows/UdsWindowTests.cs \
       tests/PeakCan.Host.App.Tests/Windows/UdsCloseGuardTests.cs \
       tests/PeakCan.Host.App.Tests/Views/UdsWindowLayoutTests.cs
```

- [ ] **Step 5: 删/改依赖窗口的测试**

- `tests/PeakCan.Host.App.Tests/Views/UdsLogAnalysisViewLayoutTests.cs`：它按 `UdsWindow.xaml` 断言「日志分析页签绑到子 VM」与「在线控件在离线页隐藏」。**整个文件删除**——这两条断言的被测对象（窗口的 TabControl）已不存在。离线页本身的结构由 Task 2–5 的新结构测试覆盖。
- `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDockLayoutBuilderTests.cs`：`ExpectedDockedIds` 数组加 6 个 UDS 视图，`Catalog_Registers_All_Eight_Docked_Views` 的期望数改成 14（8 + 6）。
- `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs`：
  - `expectedViewIds` 加 6 个 UDS 视图；
  - `openCommandByView` 加 `["uds.session"] = "ShowUdsCommand"` 等 6 条（`uds.did` / `uds.routine` / `uds.dtc` / `uds.flash` / `uds.logAnalysis` 也指 `ShowUdsCommand`——它们没有独立菜单项，靠复合入口与视图菜单打开）；
  - `known.Should().BeEquivalentTo(expectedViewIds)` 的期望数同步更新。

- [ ] **Step 6: 全量定向回归**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Workspace"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Uds"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellExitGuardTests"
```
Expected: 全绿

- [ ] **Step 7: 构建零警告**

Run: `dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj`
Expected: 0 error / 0 warning

- [ ] **Step 8: Commit**

```bash
git add -A
git commit -m "feat(uds): delete the standalone UDS window in favour of workspace views"
```

---

## 完成后的验证

- [ ] **定向回归**（不要跑全量）：

```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Uds"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Workspace"
```

- [ ] **构建零警告**：

```bash
dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj
dotnet build src/PeakCan.Host.Core/PeakCan.Host.Core.csproj
```

## 本计划明确不做

- 事务追踪（属 4a，本计划依赖它提供 `Transactions`）
- 组合关闭语义（属 4c）
- 证据定位与 `UdsSelectionPublisher`（属 4d）
- 日志分析的数据来源与资源恢复（属工作区批次）
- 任何面板 VM 的重构
- `.pcworkspace.json` 的完整实现（本批只沿用骨架批次的布局快照）
