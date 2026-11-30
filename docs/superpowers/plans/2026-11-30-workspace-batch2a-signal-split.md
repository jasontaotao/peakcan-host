# 工作台 §12.2 第 2a 批：Signal 拆分为 Graphics / Data 实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 把单一 `SignalView` 拆成 `signal.data`（搜索 + 表格 + 空态）与 `signal.graphics`（绘图工具条 + 曲线 + 统计）两个可独立停靠的视图，共享同一 `SignalViewModel` 单例，并补齐因拆分而失去入口的三处复合命令。

**Architecture:** 纯 UI 拆分，不动解码链。`SignalViewModel` 仍是单例，两个视图各自是 `UserControl`，由 `WorkspaceViewCatalog` 注册。Plot 勾选跨视图联动通过共享 VM 的 `IsSelected` 实现。复合入口（`cmd:ShowSignals` / `key:Control+Shift+D2` / `righttab:信号`）改为一次打开两个视图。

**Tech Stack:** .NET 10 / WPF / C# 13 / xUnit + FluentAssertions / OxyPlot / CommunityToolkit.Mvvm

**Spec:** `docs/superpowers/specs/2026-11-29-workspace-trace-replay-signal-design.md`（§1.1 批次切分、§3.1 注册项、§3.7 复合入口、§4.2.1 拆分文件与控件归属、§4.2.2 测试迁移、§6.4 上下文——2a 只用前五项）+ 总 spec `2026-11-29-canoe-workspace-design.md`（§13.2#2 的 Signal 部分、#3 的 Trace↔Graphics 子项）

## Global Constraints

- **提交纪律**：每个任务的「Commit」步骤**仅在用户明确授权提交时执行**。未授权时把改动留在工作区，并在 SDD 台账记录 `未提交`。不得自行 commit/push。
- **只跑定向测试**：禁止全量 `dotnet test`。每个任务只跑本任务列出的 `--filter`。用户曾因跑全量测试发火。
- **TDD**：每个任务先写失败测试（RED），跑出预期失败，再写最小实现（GREEN）。测试必须「去掉修复就变红」，不得写空转断言。
- **注释语言**：面向用户/业务逻辑用中文；技术 API、外部接口、协议字段用英文。
- **不许静默降级**：异常要么处理，要么显式上报，禁止 `catch { }` 吞掉。
- **不重建实例**：两个视图共享同一 `SignalViewModel` 实例，`ReferenceEquals` 必须成立（§4.2）。
- **本批不迁移领域行为**：Trace 过滤/滚动、Replay 游标、多实例、共享上下文均不在本批（§1.1）。
- **本批不碰入口基线 JSON**：`signal.graphics` 尚未注册前改 JSON 会让既有测试假红。基线更新归 Task 7，且必须在视图注册之后。

## Review Focus

1. **Plot 勾选在拆分后是否失效** —— `SignalView.xaml.cs:61` 的 `OnPlotCheckboxClick` 是勾选的**主路径**（`OnCellEditEnding` 只是兜底，见该文件 v1.2.7 注释）。若把它挂到 Graphics 侧或忘记挂，用户勾选后曲线不出现。对应 Task 4 的 `Plot_Checkbox_Click_Still_Reaches_The_Chart_Vm`。
2. **空态面板是否被留在错误的视图** —— 两个空态描述的是「有没有数据行」（`IsSignalEmpty` / `IsSignalFilteredEmpty`），不是「有没有曲线」。留在 Graphics 侧会让 Data 视图在无数据时显示一片空白。对应 Task 2 的 `Data_View_Keeps_Both_Empty_States`。
3. **复合入口拆分后是否只开了一个视图** —— 用户按 Ctrl+Shift+2 期待看到曲线，若只开 Data 则「全部绘图/导出 CSV」这些原有能力失去入口。对应 Task 6 的 `ShowSignals_Opens_Both_Data_And_Graphics`。
4. **Graphics 独立打开时是否可用** —— Data 未打开时，Plot All / 导出 / 统计只依赖 `SignalViewModel`，不得依赖 Data 视图存在。对应 Task 3 的 `Graphics_Works_Without_Data_View_Open`。
5. **`TabSpec` 的 `RightTabs` 形状是否被破坏** —— `AppShellViewModelTests` 有 `RightTabs[1].Header == "信号"`、`RightTabs.Select(ViewTypeId) == ("send","signal.data","stats")` 等断言。改动 `RightTabs` 会连带红。对应 Task 5 的处理。

---

## 文件结构

**新建**

| 文件 | 职责 |
|---|---|
| `src/PeakCan.Host.App/Views/SignalDataView.xaml` | 搜索栏 + DataGrid（Plot 勾选列）+ 两个空态 |
| `src/PeakCan.Host.App/Views/SignalDataView.xaml.cs` | `OnCellEditEnding` / `OnPlotCheckboxClick` 唯一挂载点 |
| `src/PeakCan.Host.App/Views/SignalGraphicsView.xaml` | 绘图工具条 + OxyPlot + 统计条 + 自身空态 |
| `src/PeakCan.Host.App/Views/SignalGraphicsView.xaml.cs` | 空壳（无事件处理器） |
| `tests/PeakCan.Host.App.Tests/Views/SignalDataViewLayoutTests.cs` | Data 侧结构与空态契约 |
| `tests/PeakCan.Host.App.Tests/Views/SignalGraphicsViewLayoutTests.cs` | Graphics 侧结构与空态契约 |

**删除**

| 文件 | 说明 |
|---|---|
| `src/PeakCan.Host.App/Views/SignalView.xaml` | 内容迁入两个新视图 |
| `src/PeakCan.Host.App/Views/SignalView.xaml.cs` | 事件处理器迁入 `SignalDataView.xaml.cs` |
| `tests/PeakCan.Host.App.Tests/Views/SignalViewLayoutTests.cs` | 拆成两个新测试类 |

**修改**

| 文件 | 改动 |
|---|---|
| `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs` | `signal.data` 改指向 `SignalDataView`；新增 `signal.graphics` 注册项；删除「暂未拆分」注释 |
| `src/PeakCan.Host.App/ViewModels/AppShellViewModel.cs` | `RightTabs` 的 `signal.data` 工厂改指向 `SignalDataView` |
| `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs` | `ShowSignals` 改为打开两个视图 |
| `src/PeakCan.Host.App/AppShell.xaml.cs` | 新增「按类型 ID 打开全部匹配视图」的多目标激活 |
| `src/PeakCan.Host.App/AppShell.xaml` | 新增 `signal.graphics` 菜单项（窗口菜单内） |
| `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs` | 单向守卫的 `openCommandByView` 加 `signal.graphics` |
| `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json` | 三处复合入口的 `verification`（Task 7） |

---

### Task 1: 新建 `SignalDataView`（搜索 + 表格 + 空态）

**Files:**
- Create: `src/PeakCan.Host.App/Views/SignalDataView.xaml`
- Create: `src/PeakCan.Host.App/Views/SignalDataView.xaml.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/SignalDataViewLayoutTests.cs`

**Interfaces:**
- Consumes: `SignalViewModel`（`FilteredSignals`、`SearchText`、`IsSignalEmpty`、`IsSignalFilteredEmpty`、`ClearSearchCommand`、`OnSignalSelectionChanged`、`HandlePlotCheckboxClick`）
- Produces: `PeakCan.Host.App.Views.SignalDataView`（无参构造的 `UserControl`）

- [ ] **Step 1: 写失败测试**

创建 `tests/PeakCan.Host.App.Tests/Views/SignalDataViewLayoutTests.cs`：

```csharp
using System.IO;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// Signal Data 视图的布局契约（§4.2.1）。
/// 两个空态描述的是「有没有数据行」，必须随表格留在 Data 侧——
/// 留在 Graphics 侧会让 Data 在无数据时显示一片空白。
/// </summary>
public sealed class SignalDataViewLayoutTests
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    private static XDocument LoadXaml()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent!;
        return XDocument.Load(Path.Combine(
            dir!.FullName, "src", "PeakCan.Host.App", "Views", "SignalDataView.xaml"));
    }

    [Fact]
    public void Data_View_Hosts_The_Signal_Grid()
    {
        var grid = LoadXaml().Descendants(P + "DataGrid")
            .SingleOrDefault(d => (string?)d.Attribute("ItemsSource") == "{Binding FilteredSignals}");

        grid.Should().NotBeNull("Data 视图必须承载信号表格（§4.2.1）");
    }

    [Fact]
    public void Data_View_Has_Search_Bar()
    {
        var searchBox = LoadXaml().Descendants(P + "TextBox")
            .SingleOrDefault(t => ((string?)t.Attribute("Text"))?.Contains("SearchText") == true);

        searchBox.Should().NotBeNull("搜索框归 Data 侧（§4.2）");
    }

    [Fact]
    public void Data_View_Keeps_Both_Empty_States()
    {
        // 两个空态描述的是数据行的有无，不是曲线的有无。
        // 它们必须与 DataGrid 同格叠放，且排在表格之后（否则被表格盖住）。
        var grid = LoadXaml().Descendants(P + "DataGrid")
            .Single(d => (string?)d.Attribute("ItemsSource") == "{Binding FilteredSignals}");
        var host = grid.Parent!;

        host.Name.LocalName.Should().Be("Grid", "空态面板必须与表格同格叠放");
        var panels = host.Elements().Where(e => e.Name.LocalName == "EmptyStatePanel").ToList();
        panels.Should().HaveCount(2, "无数据 / 无搜索结果 是两种不同空态");
        host.Elements().Last().Name.LocalName.Should().Be("EmptyStatePanel",
            "面板必须排在表格之后，否则被表格盖住");
    }

    [Fact]
    public void Data_View_Does_Not_Host_The_Chart()
    {
        // 曲线与统计归 Graphics 侧；Data 侧出现 PlotView 说明拆分不彻底。
        LoadXaml().Descendants().Should().NotContain(
            e => e.Name.LocalName == "PlotView",
            "OxyPlot 归 Graphics 视图（§4.2.1）");
    }

    [Fact]
    public void Data_View_Does_Not_Host_The_Chart_Toolbar()
    {
        // 「全部绘图/取消绘图/导出 CSV」是曲线操作，归 Graphics。
        LoadXaml().Descendants(P + "Button")
            .Should().NotContain(b => (string?)b.Attribute("Content") == "全部绘图",
                "绘图工具条归 Graphics 视图（§4.2.1）");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SignalDataViewLayoutTests"`
Expected: FAIL —— `FileNotFoundException`（`SignalDataView.xaml` 不存在）

- [ ] **Step 3: 创建 `SignalDataView.xaml`**

从 `SignalView.xaml` 迁入搜索栏（原 28-34 行）、DataGrid 及其外层 Grid（原 43-127 行）。**不要**迁入绘图工具条、PlotView、统计条、GridSplitter、三行 Grid 定义。

```xml
<UserControl x:Class="PeakCan.Host.App.Views.SignalDataView"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:vm="clr-namespace:PeakCan.Host.App.ViewModels"
             xmlns:controls="clr-namespace:PeakCan.Host.App.Views.Controls"
             d:DataContext="{d:DesignInstance Type=vm:SignalViewModel}"
             xmlns:d="http://schemas.microsoft.com/expression/blend/2008"
             xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
             mc:Ignorable="d">
    <DockPanel>
        <!-- Signal search bar -->
        <StackPanel DockPanel.Dock="Top" Orientation="Horizontal" Margin="4,4,4,4">
            <TextBlock Text="搜索:" VerticalAlignment="Center" Margin="0,0,4,0" />
            <TextBox Text="{Binding SearchText, UpdateSourceTrigger=PropertyChanged}" Width="200" VerticalAlignment="Center" />
            <TextBlock Text="{Binding FilteredSignals.Count}" VerticalAlignment="Center" Margin="8,0,0,0" />
            <TextBlock Text=" 条显示" VerticalAlignment="Center" />
        </StackPanel>

        <!-- Signal DataGrid with checkbox column for chart selection.
             外层 Grid 只用于叠放空态面板（面板排在表格之后 → 画在上层）。 -->
        <Grid>
            <DataGrid ItemsSource="{Binding FilteredSignals}"
                      AutoGenerateColumns="False"
                      IsReadOnly="True"
                      EnableRowVirtualization="True"
                      EnableColumnVirtualization="True"
                      VirtualizingPanel.IsVirtualizing="True"
                      VirtualizingPanel.VirtualizationMode="Recycling"
                      VirtualizingPanel.ScrollUnit="Pixel"
                      ScrollViewer.CanContentScroll="True"
                      AlternatingRowBackground="{StaticResource RowAlternate}"
                      CellEditEnding="OnCellEditEnding">
                <!-- 列定义与勾选列模板原样从 SignalView.xaml 迁入（原 51-88 行），
                     包括 v1.2.7 的 DataGridTemplateColumn + 显式 CheckBox。 -->
            </DataGrid>

            <!-- 两个空态面板原样迁入（原 91-126 行）：
                 「还没有解码出信号」绑 IsSignalEmpty，「没有匹配的信号」绑 IsSignalFilteredEmpty。 -->
        </Grid>
    </DockPanel>
</UserControl>
```

> **实现者注意**：列定义（含 Plot 勾选列的 `DataGridTemplateColumn` 与 `Click="OnPlotCheckboxClick"`）必须逐字迁入，不得重写。先 `Read` 原 `SignalView.xaml:51-126` 再粘贴。

- [ ] **Step 4: 创建 `SignalDataView.xaml.cs`**

把 `SignalView.xaml.cs` 的两个事件处理器原样迁入，类名改为 `SignalDataView`：

```csharp
using System.Windows;
using System.Windows.Controls;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Views;

/// <summary>
/// Signal Data 视图：搜索 + 表格 + 两个空态（§4.2.1）。
/// <para>
/// Plot 勾选的两个处理器只挂在这里，不挂 Graphics 侧——
/// <see cref="OnPlotCheckboxClick"/> 是勾选的**主路径**（v1.2.7：
/// <c>DataGridCheckBoxColumn</c> 在只读 DataGrid 下不触发 CellEditEnding，
/// 改用 <c>DataGridTemplateColumn</c> + 显式 <c>CheckBox</c> 的 Click）。
/// </para>
/// </summary>
public partial class SignalDataView : UserControl
{
    public SignalDataView()
    {
        InitializeComponent();
    }

    private void OnCellEditEnding(object sender, DataGridCellEditEndingEventArgs e)
    {
        if (e.Column is DataGridCheckBoxColumn
            && e.EditAction == DataGridEditAction.Commit
            && e.Row.DataContext is SignalEntry entry
            && DataContext is SignalViewModel vm)
        {
            vm.OnSignalSelectionChanged(entry.Message, entry.Signal, entry.IsSelected);
        }
    }

    private void OnPlotCheckboxClick(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox { IsChecked: bool isChecked } cb
            && cb.DataContext is SignalEntry entry
            && DataContext is SignalViewModel vm)
        {
            vm.HandlePlotCheckboxClick(entry, isChecked);
        }
    }
}
```

> 两个方法的 XML 文档注释从 `SignalView.xaml.cs` 原样保留（它们解释了为什么两个处理器都要有）。

- [ ] **Step 5: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SignalDataViewLayoutTests"`
Expected: PASS（5 个测试）

- [ ] **Step 6: Commit（仅在用户授权时）**

```bash
git add src/PeakCan.Host.App/Views/SignalDataView.xaml src/PeakCan.Host.App/Views/SignalDataView.xaml.cs tests/PeakCan.Host.App.Tests/Views/SignalDataViewLayoutTests.cs
git commit -m "feat(workspace): add SignalDataView hosting search, grid and empty states"
```

---

### Task 2: 新建 `SignalGraphicsView`（工具条 + 曲线 + 统计 + 自身空态）

**Files:**
- Create: `src/PeakCan.Host.App/Views/SignalGraphicsView.xaml`
- Create: `src/PeakCan.Host.App/Views/SignalGraphicsView.xaml.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/SignalGraphicsViewLayoutTests.cs`

**Interfaces:**
- Consumes: `SignalViewModel`（`HasChart`、`ChartModel`、`ChartStatistics`、`HasChartedSignals`、`PlotAllCommand`、`PlotNoneCommand`、`ExportChartCsvCommand`）
- Produces: `PeakCan.Host.App.Views.SignalGraphicsView`（无参构造的 `UserControl`）

- [ ] **Step 1: 写失败测试**

创建 `tests/PeakCan.Host.App.Tests/Views/SignalGraphicsViewLayoutTests.cs`：

```csharp
using System.IO;
using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

/// <summary>
/// Signal Graphics 视图的布局契约（§4.2.1）。
/// 工具条、曲线、统计归这里；表格与数据空态不归这里。
/// </summary>
public sealed class SignalGraphicsViewLayoutTests
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

    private static XDocument LoadXaml()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent!;
        return XDocument.Load(Path.Combine(
            dir!.FullName, "src", "PeakCan.Host.App", "Views", "SignalGraphicsView.xaml"));
    }

    [Fact]
    public void Graphics_View_Hosts_The_Plot()
    {
        var plot = LoadXaml().Descendants()
            .SingleOrDefault(e => e.Name.LocalName == "PlotView");

        plot.Should().NotBeNull("OxyPlot 归 Graphics 视图");
        ((string?)plot!.Attribute("Model")).Should().Contain("ChartModel");
    }

    [Fact]
    public void Graphics_View_Has_The_Chart_Toolbar()
    {
        var buttons = LoadXaml().Descendants(P + "Button")
            .Select(b => (string?)b.Attribute("Content"))
            .ToList();

        buttons.Should().Contain("全部绘图");
        buttons.Should().Contain("取消绘图");
        buttons.Should().Contain("导出 CSV");
    }

    [Fact]
    public void Graphics_View_Has_The_Statistics_Panel()
    {
        var stats = LoadXaml().Descendants()
            .SingleOrDefault(e => e.Name.LocalName == "ItemsControl"
                && ((string?)e.Attribute("ItemsSource"))?.Contains("ChartStatistics") == true);

        stats.Should().NotBeNull("统计条归 Graphics 视图");
    }

    [Fact]
    public void Graphics_View_Does_Not_Host_The_Signal_Grid()
    {
        LoadXaml().Descendants(P + "DataGrid").Should().BeEmpty(
            "表格归 Data 视图，Graphics 侧出现表格说明拆分不彻底");
    }

    [Fact]
    public void Graphics_View_Does_Not_Host_Data_Empty_States()
    {
        // 数据空态描述的是「有没有数据行」，归 Data 侧。
        var panels = LoadXaml().Descendants()
            .Where(e => e.Name.LocalName == "EmptyStatePanel")
            .Select(p => (string?)p.Attribute("Title"))
            .ToList();

        panels.Should().NotContain(t => t != null && t.Contains("还没有解码出信号"),
            "数据空态归 Data 视图");
        panels.Should().NotContain(t => t != null && t.Contains("没有匹配的信号"),
            "数据空态归 Data 视图");
    }

    [Fact]
    public void Graphics_View_Has_Its_Own_Empty_State()
    {
        // Graphics 独立打开且未选任何信号绘图时，不能是一片空白。
        var panels = LoadXaml().Descendants()
            .Where(e => e.Name.LocalName == "EmptyStatePanel")
            .ToList();

        panels.Should().NotBeEmpty(
            "Graphics 独立打开时需要自己的空态（§4.2.1 新增，不是迁移）");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SignalGraphicsViewLayoutTests"`
Expected: FAIL —— `FileNotFoundException`

- [ ] **Step 3: 创建 `SignalGraphicsView.xaml`**

从 `SignalView.xaml` 迁入绘图工具条（原 16-26 行）、PlotView（原 137-139 行）、统计条（原 142-170 行），并**新增**一个 Graphics 侧空态。

```xml
<UserControl x:Class="PeakCan.Host.App.Views.SignalGraphicsView"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
             xmlns:oxy="http://oxyplot.org/wpf"
             xmlns:vm="clr-namespace:PeakCan.Host.App.ViewModels"
             xmlns:controls="clr-namespace:PeakCan.Host.App.Views.Controls"
             d:DataContext="{d:DesignInstance Type=vm:SignalViewModel}"
             xmlns:d="http://schemas.microsoft.com/expression/blend/2008"
             xmlns:mc="http://schemas.openxmlformats.org/markup-compatibility/2006"
             mc:Ignorable="d">
    <UserControl.Resources>
        <BooleanToVisibilityConverter x:Key="BoolToVisConverter" />
    </UserControl.Resources>
    <DockPanel>
        <!-- Chart toolbar (visible when chart VM is available) -->
        <StackPanel DockPanel.Dock="Top" Orientation="Horizontal" Margin="4,4,4,0"
                    Visibility="{Binding HasChart, Converter={StaticResource BoolToVisConverter}}">
            <Button Content="全部绘图" Command="{Binding PlotAllCommand}"
                    Padding="8,2" Margin="0,0,4,0" />
            <Button Content="取消绘图" Command="{Binding PlotNoneCommand}"
                    Padding="8,2" Margin="0,0,16,0" />
            <Button Content="导出 CSV" Command="{Binding ExportChartCsvCommand}"
                    Padding="8,2" Margin="0,0,8,0" />
            <TextBlock Text="已绘图: " FontWeight="SemiBold" VerticalAlignment="Center" />
            <TextBlock Text="{Binding ChartStatistics.Count}" VerticalAlignment="Center" Margin="0,0,16,0" />
        </StackPanel>

        <!-- Signal statistics panel (bottom) -->
        <ItemsControl DockPanel.Dock="Bottom"
                      ItemsSource="{Binding ChartStatistics}"
                      Margin="4,4,4,0"
                      Visibility="{Binding HasChartedSignals, Converter={StaticResource BoolToVisConverter}}">
            <!-- ItemsPanel / ItemTemplate 原样从 SignalView.xaml:147-169 迁入 -->
        </ItemsControl>

        <!-- OxyPlot signal chart + 自身空态（新增，不是迁移） -->
        <Grid>
            <oxy:PlotView Model="{Binding ChartModel}"
                          Visibility="{Binding HasChart, Converter={StaticResource BoolToVisConverter}}" />

            <controls:EmptyStatePanel Title="还没有选择要绘制的信号"
                                      Description="在「信号数据」视图勾选 Plot 列，曲线会出现在这里。"
                                      AutomationProperties.Name="空态：还没有选择要绘制的信号">
                <controls:EmptyStatePanel.Style>
                    <Style TargetType="controls:EmptyStatePanel">
                        <Setter Property="Visibility" Value="Collapsed" />
                        <Style.Triggers>
                            <DataTrigger Binding="{Binding HasChartedSignals}" Value="False">
                                <Setter Property="Visibility" Value="Visible" />
                            </DataTrigger>
                        </Style.Triggers>
                    </Style>
                </controls:EmptyStatePanel.Style>
            </controls:EmptyStatePanel>
        </Grid>
    </DockPanel>
</UserControl>
```

> **注意**：`HasChartedSignals` 为 `false` 时显示空态。Data 视图未打开时该属性仍可用——它只依赖 `_chartVm`，不依赖 Data 视图存在。

- [ ] **Step 4: 创建 `SignalGraphicsView.xaml.cs`**

```csharp
using System.Windows.Controls;

namespace PeakCan.Host.App.Views;

/// <summary>
/// Signal Graphics 视图：绘图工具条 + 曲线 + 统计条（§4.2.1）。
/// <para>
/// 无事件处理器。Plot 勾选的操作入口在 <see cref="SignalDataView"/>，
/// 本视图只消费共享 <see cref="ViewModels.SignalViewModel"/> 的绘图状态。
/// </para>
/// </summary>
public partial class SignalGraphicsView : UserControl
{
    public SignalGraphicsView()
    {
        InitializeComponent();
    }
}
```

- [ ] **Step 5: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SignalGraphicsViewLayoutTests"`
Expected: PASS（6 个测试）

- [ ] **Step 6: Commit（仅在用户授权时）**

```bash
git add src/PeakCan.Host.App/Views/SignalGraphicsView.xaml src/PeakCan.Host.App/Views/SignalGraphicsView.xaml.cs tests/PeakCan.Host.App.Tests/Views/SignalGraphicsViewLayoutTests.cs
git commit -m "feat(workspace): add SignalGraphicsView hosting chart, toolbar and stats"
```

---

### Task 3: 删除 `SignalView` 并把测试迁到 Data 侧

**Files:**
- Delete: `src/PeakCan.Host.App/Views/SignalView.xaml`
- Delete: `src/PeakCan.Host.App/Views/SignalView.xaml.cs`
- Delete: `tests/PeakCan.Host.App.Tests/Views/SignalViewLayoutTests.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel.cs:562`
- Modify: `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs:59-66`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelTests.cs`（既有测试）

**Interfaces:**
- Consumes: Task 1、Task 2 产出的两个视图类
- Produces: 仓库中不再有 `SignalView` 类型；`signal.data` 由 `SignalDataView` 承载

- [ ] **Step 1: 先改引用，让编译失败暴露所有调用点**

修改 `AppShellViewModel.cs:562`：

```csharp
new TabSpec("信号", () => new SignalDataView { DataContext = _signalViewModel }, viewTypeId: "signal.data"),
```

修改 `WorkspaceViewCatalog.cs:59-66`：

```csharp
        // 2a：Signal 已拆成 graphics/data 两个视图（子 spec §4.2.1）。
        // signal.data 保留原 ID 与位置，signal.graphics 是新增。
        registry.Register(new ViewDescriptor(
            "signal.data", "信号数据", WorkspaceDockLayoutBuilder.RightCategory,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            () => new ViewInstance(new SignalDataView { DataContext = shell.SignalViewModel }, shell.SignalViewModel),
            MenuOrder: 60));
```

- [ ] **Step 2: 跑编译确认失败点**

Run: `dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj`
Expected: 编译通过（`SignalView` 仍存在，所以不会失败）。这一步只验证新引用已接上。

- [ ] **Step 3: 删除旧文件**

```bash
git rm src/PeakCan.Host.App/Views/SignalView.xaml
git rm src/PeakCan.Host.App/Views/SignalView.xaml.cs
git rm tests/PeakCan.Host.App.Tests/Views/SignalViewLayoutTests.cs
```

- [ ] **Step 4: 跑编译，修掉残留引用**

Run: `dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj`
Expected: 若仍有 `SignalView` 引用（如 `EmptyStatePanelTests.cs:17` 的注释、`ShellEntryExtractorTests.cs:88` 的测试夹具），逐个修掉。

`ShellEntryExtractorTests.cs:88` 的夹具 `new("信号", () => new SignalView { DataContext = _signalViewModel })` 改为 `new SignalDataView`。

- [ ] **Step 5: 跑既有测试确认没回归**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellViewModelTests"`
Expected: PASS

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShellEntryExtractorTests"`
Expected: PASS

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EmptyStatePanelTests"`
Expected: PASS

- [ ] **Step 6: Commit（仅在用户授权时）**

```bash
git add -A src/PeakCan.Host.App/Views tests/PeakCan.Host.App.Tests/Views src/PeakCan.Host.App/ViewModels/AppShellViewModel.cs src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs tests/PeakCan.Host.App.Tests/Workspace/ShellEntryExtractorTests.cs
git commit -m "refactor(workspace): replace SignalView with SignalDataView and delete the old view"
```

---

### Task 4: Plot 勾选跨视图联动（运行时验证）

**Files:**
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/SignalViewModelTests.cs`（新增测试）

**Interfaces:**
- Consumes: `SignalViewModel.HandlePlotCheckboxClick`、`SignalChartViewModel`
- Produces: 无新接口——本任务只证明拆分没破坏联动

- [ ] **Step 1: 写失败测试**

在 `tests/PeakCan.Host.App.Tests/ViewModels/SignalViewModelTests.cs` 末尾追加：

```csharp
    [Fact]
    public void Plot_Selection_Is_Shared_Between_Two_Views_Of_The_Same_Vm()
    {
        // §4.2：两个视图共享同一个 SignalViewModel 单例。
        // 勾选 Plot 走 VM 的 HandlePlotCheckboxClick，ChartModel 的变化
        // 对两个视图都可见（它们绑的是同一个 ChartModel）。
        var chartVm = new SignalChartViewModel();
        var vm = new SignalViewModel(chartVm);
        // SignalEntry 没有构造参数——全部是 init-only 属性。
        var entry = new SignalEntry { Message = "MsgA", Signal = "SigA" };

        chartVm.HasSignals.Should().BeFalse("初始未选任何信号");

        vm.HandlePlotCheckboxClick(entry, isChecked: true);

        chartVm.HasSignals.Should().BeTrue(
            "勾选后曲线 VM 必须有信号——拆分不得切断这条链（§4.2）");
    }

    [Fact]
    public void Plot_Checkbox_Click_Still_Reaches_The_Chart_Vm()
    {
        // OnPlotCheckboxClick 是勾选的主路径（v1.2.7：只读 DataGrid 下
        // CellEditEnding 不可靠）。它必须仍然转发到 VM。
        var chartVm = new SignalChartViewModel();
        var vm = new SignalViewModel(chartVm);
        var entry = new SignalEntry { Message = "MsgB", Signal = "SigB" };

        vm.HandlePlotCheckboxClick(entry, isChecked: true);
        chartVm.HasSignals.Should().BeTrue("勾选后应有曲线");

        vm.HandlePlotCheckboxClick(entry, isChecked: false);
        chartVm.HasSignals.Should().BeFalse("取消勾选后曲线应移除");
    }
```

- [ ] **Step 2: 跑测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Plot_Selection_Is_Shared_Between_Two_Views|FullyQualifiedName~Plot_Checkbox_Click_Still_Reaches_The_Chart_Vm"`
Expected: PASS（这是回归保护，不是新功能——若失败说明 Task 1/2 的迁移破坏了链路）

> 若这两个测试在删除 `SignalView` 前就是绿的，它们是**回归护栏**，不是 TDD 的 RED 步骤。这种情况下 Step 1 的「写失败测试」应理解为「写护栏测试」，并在台账注明。不得为了制造 RED 而故意写错。

- [ ] **Step 3: Commit（仅在用户授权时）**

```bash
git add tests/PeakCan.Host.App.Tests/ViewModels/SignalViewModelTests.cs
git commit -m "test(workspace): guard plot-selection linkage across split Signal views"
```

---

### Task 5: 注册 `signal.graphics` 到视图目录

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/ViewRegistryTests.cs`（新增）或 `WorkspaceViewCatalog` 相关测试

**Interfaces:**
- Consumes: `SignalGraphicsView`、`shell.SignalViewModel`
- Produces: 目录里多一个 `signal.graphics` 描述项，`MenuOrder: 65`

- [ ] **Step 1: 写失败测试**

在 `tests/PeakCan.Host.App.Tests/Workspace/ViewRegistryTests.cs` 末尾追加：

```csharp
    [Fact]
    public void Catalog_Registers_Signal_Graphics_And_Data_As_Separate_Views()
    {
        // §4.2.1：拆分后两个视图各自注册，共享同一 SignalViewModel 单例。
        var shell = AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel());
        var catalog = WorkspaceViewCatalog.Build(shell);

        catalog.TryGet("signal.data", out var data).Should().BeTrue();
        catalog.TryGet("signal.graphics", out var graphics).Should().BeTrue();

        data!.Category.Should().Be(WorkspaceDockLayoutBuilder.RightCategory);
        graphics!.Category.Should().Be(WorkspaceDockLayoutBuilder.RightCategory);

        // 两者必须共享同一 VM 实例——拆视图不能拆数据链。
        var dataInstance = data.Factory();
        var graphicsInstance = graphics.Factory();
        dataInstance.ViewModel.Should().BeSameAs(graphicsInstance.ViewModel,
            "§4.2：两个视图共享同一 SignalViewModel 单例");
        dataInstance.ViewModel.Should().BeSameAs(shell.SignalViewModel);
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Catalog_Registers_Signal_Graphics_And_Data_As_Separate_Views"`
Expected: FAIL —— `signal.graphics` 未注册，`TryGet` 返回 false

- [ ] **Step 3: 注册 `signal.graphics`**

在 `WorkspaceViewCatalog.cs` 的 `signal.data` 注册之后追加：

```csharp
        // 2a：Signal 拆分的曲线侧（子 spec §4.2.1）。与 signal.data 共享同一 VM。
        // MenuOrder 65 紧跟 signal.data(60)，在 stats(70) 之前。
        registry.Register(new ViewDescriptor(
            "signal.graphics", "信号曲线", WorkspaceDockLayoutBuilder.RightCategory,
            ViewCapability.Offline | ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            () => new ViewInstance(new SignalGraphicsView { DataContext = shell.SignalViewModel }, shell.SignalViewModel),
            MenuOrder: 65));
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Catalog_Registers_Signal_Graphics_And_Data_As_Separate_Views"`
Expected: PASS

- [ ] **Step 5: 跑受影响的既有测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EntryBaselineReconciliationTests"`
Expected: **可能失败** —— `Every_Catalog_View_Has_A_Menu_Entry_That_Opens_It` 的单向守卫要求每个目录视图都有菜单命令。`signal.graphics` 还没有菜单项。这个失败是**预期的**，由 Task 6 修复。

- [ ] **Step 6: Commit（仅在用户授权时）**

```bash
git add src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs tests/PeakCan.Host.App.Tests/Workspace/ViewRegistryTests.cs
git commit -m "feat(workspace): register signal.graphics as a separate dock view"
```

---

### Task 6: 复合入口改为同时打开两个视图

**Files:**
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（新增多目标激活）
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs:45`
- Modify: `src/PeakCan.Host.App/AppShell.xaml`（新增 `signal.graphics` 菜单项）
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs`（单向守卫）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelTests.cs`（新增）

**Interfaces:**
- Consumes: `WorkspaceViewController.Activate`、`_viewController`、`AppShellViewModel.ShowSignalsCommand`
- Produces: `AppShellViewModel.ShowSignals` 触发两个视图激活；新增 `ShowSignalGraphicsCommand`

- [ ] **Step 1: 写失败测试**

在 `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelTests.cs` 末尾追加：

```csharp
    [Fact]
    public void ShowSignals_Opens_Both_Data_And_Graphics()
    {
        // §3.7：三处复合入口拆分后必须同时打开两个视图——
        // 只开 Data 会让「全部绘图/导出 CSV/统计」失去旧入口。
        RunSta(() =>
        {
            var vm = NewVm();
            var opened = new List<string>();
            vm.ViewActivated += id => opened.Add(id);

            vm.ShowSignalsCommand.Execute(null);

            opened.Should().Contain("signal.data");
            opened.Should().Contain("signal.graphics",
                "Ctrl+Shift+2 / 信号菜单 必须同时打开曲线视图（§3.7）");
        });
    }

    [Fact]
    public void ShowSignalGraphicsCommand_Opens_Only_The_Graphics_View()
    {
        RunSta(() =>
        {
            var vm = NewVm();
            var opened = new List<string>();
            vm.ViewActivated += id => opened.Add(id);

            vm.ShowSignalGraphicsCommand.Execute(null);

            opened.Should().ContainSingle().Which.Should().Be("signal.graphics",
                "独立菜单项只开曲线视图");
        });
    }
```

> **实现者注意**：`ViewActivated` 事件可能不存在，需要新增（见 Step 3）。若 `AppShellViewModelTests.NewVm` 的签名与本计划假设不同，先 `Read` 该方法再调整。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShowSignals_Opens_Both_Data_And_Graphics|FullyQualifiedName~ShowSignalGraphicsCommand_Opens_Only_The_Graphics_View"`
Expected: FAIL —— `ViewActivated` 不存在（编译错误）或 `ShowSignalGraphicsCommand` 不存在

- [ ] **Step 3: 给 `AppShellViewModel` 加激活通知与多目标命令**

在 `ViewLayoutFlow.partial.cs` 加事件：

```csharp
    /// <summary>
    /// 视图激活通知。停靠壳换壳后，`ShowSignals` 这类复合命令要打开多个视图，
    /// 而实际激活发生在 AppShell（它持有 <c>WorkspaceViewController</c>）。
    /// VM 只发意图，壳负责执行——这样 VM 不依赖 AvalonDock（§4.2）。
    /// </summary>
    internal event Action<string>? ViewActivated;
```

在 `ViewSwitchFlow.cs` 把 `ShowSignals` 改为：

```csharp
    [RelayCommand]
    private void ShowSignals()
    {
        // §3.7：信号菜单/Ctrl+Shift+2 是复合入口——拆分后必须同时打开
        // 数据与曲线两个视图，否则「全部绘图/导出 CSV/统计」失去旧入口。
        SelectedRightTabIndex = FindRightTabIndexByViewTypeId("signal.data");
        ViewActivated?.Invoke("signal.data");
        ViewActivated?.Invoke("signal.graphics");
    }

    /// <summary>只打开曲线视图（新增的独立菜单项）。</summary>
    [RelayCommand]
    private void ShowSignalGraphics() => ViewActivated?.Invoke("signal.graphics");
```

- [ ] **Step 4: 在 AppShell 订阅并执行多目标激活**

在 `AppShell.xaml.cs` 的 `InitializeDockShell` 里，`SubscribeMainTabVisibility(shell);` 之后追加：

```csharp
        // §3.7：VM 发激活意图，壳执行。多目标命令（ShowSignals）需要打开
        // 两个视图，单靠 SelectedRightTabIndex 只能激活一个。
        shell.ViewActivated -= OnViewActivated;
        shell.ViewActivated += OnViewActivated;
```

并新增方法：

```csharp
    /// <summary>
    /// 接收 VM 的激活意图并落到停靠壳。与 <see cref="ActivateMainView"/> 的区别：
    /// 这里按 <b>viewTypeId</b> 激活，调用方已经解析好 ID，不再查 Tab 下标。
    /// </summary>
    private void OnViewActivated(string viewTypeId) => ActivateMainView(viewTypeId);
```

- [ ] **Step 5: 加菜单项**

在 `AppShell.xaml` 的信号菜单项（`:94`）之后追加：

```xml
                <MenuItem Header="信号曲线(_C)" Command="{Binding ShowSignalGraphicsCommand}" />
```

- [ ] **Step 6: 更新单向守卫**

在 `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs` 的 `openCommandByView` 字典里加一行：

```csharp
            ["signal.graphics"] = "ShowSignalGraphicsCommand",
```

- [ ] **Step 7: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShowSignals_Opens_Both_Data_And_Graphics|FullyQualifiedName~ShowSignalGraphicsCommand_Opens_Only_The_Graphics_View|FullyQualifiedName~Every_Catalog_View_Has_A_Menu_Entry_That_Opens_It"`
Expected: PASS

- [ ] **Step 8: Commit（仅在用户授权时）**

```bash
git add src/PeakCan.Host.App/AppShell.xaml src/PeakCan.Host.App/AppShell.xaml.cs src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewLayoutFlow.partial.cs tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelTests.cs tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs
git commit -m "feat(workspace): open both Signal views from the composite entry points"
```

---

### Task 7: 入口基线 JSON 的复合入口 schema 裁决

**Files:**
- Modify: `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json`
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs`（若选方案 B）
- Modify: `src/PeakCan.Host.App/Workspace/EntryBaseline/WorkspaceEntry.cs`（若选方案 B）

**Interfaces:**
- Consumes: Task 6 的多目标激活
- Produces: 基线与实现一致

**这一步是 spec §3.7 要求的选择点，必须先决定。**

- [ ] **Step 1: 选择方案并记录**

两个方案（spec §3.7）：

- **A（最小改动）**：`newLocation` 保持 `view:signal.data`，`verification` 改为 `AppShellViewModelTests` 中新增的 `ShowSignals_Opens_Both_Data_And_Graphics`。基线读起来仍像只开 Data，但测试断言了两个视图。
- **B（表达准确）**：`newLocation` 支持数组（如 `["view:signal.data", "view:signal.graphics"]`），同步改 `WorkspaceEntry.NewLocation` 类型与两个解析测试。

**本计划推荐 A**：B 会动到已提交的基线结构（`NewLocation` 是 `string`，被 3 个测试按 `StartsWith("view:")` 解析），收益是表达更准确，代价是 2a 这批要额外改 schema 与 3 个测试。复合入口的语义由 Task 6 的测试钉住，基线的 `verification` 指向该测试即可。

**选 A 时执行 Step 2；选 B 时执行 Step 2B。**

- [ ] **Step 2（方案 A）：只改 verification**

把三处复合入口的 `verification` 改为 `AppShellViewModelTests`（它们原本就是该值，无需改动）。**实际要改的是 `currentLocation` 的语义说明**——在 JSON 里这三条保持原样，但要在 spec §3.7 记一句「基线只记主视图，复合语义由测试保证」。

验证无回归：

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EntryBaselineReconciliationTests"`
Expected: PASS

- [ ] **Step 2B（方案 B）：扩展 schema**

`WorkspaceEntry.NewLocation` 改为 `string[]`，同步改 `EntryBaselineStore.Load` 的解析、`Migrated_Entries_Record_Their_Target_As_Current_Location`、`Every_View_Location_In_The_Entry_Map_Exists_In_The_View_Catalog`、`Pending_Entries_...`。

**若选 B，本步骤须先写失败测试再改实现**，且不得只改一处——四个测试全部依赖 `NewLocation` 的字符串形态。

- [ ] **Step 3: Commit（仅在用户授权时）**

```bash
git add docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json
git commit -m "docs(workspace): record composite Signal entries after the split"
```

---

### Task 8: 全批回归与真实 WPF 冒烟清单

**Files:**
- 无代码改动

- [ ] **Step 1: 跑本批涉及的全部定向测试**

```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SignalDataViewLayoutTests|FullyQualifiedName~SignalGraphicsViewLayoutTests|FullyQualifiedName~SignalViewModelTests|FullyQualifiedName~SignalChartViewModelTests|FullyQualifiedName~SignalViewModelClickHandlerTests|FullyQualifiedName~AppShellViewModelTests|FullyQualifiedName~AppShellViewLayoutTests|FullyQualifiedName~ViewRegistryTests|FullyQualifiedName~EntryBaselineReconciliationTests|FullyQualifiedName~ShellEntryExtractorTests|FullyQualifiedName~EmptyStatePanelTests"
```

Expected: 全绿

- [ ] **Step 2: 构建整个解决方案**

```bash
dotnet build PeakCan.Host.slnx -c Debug
```

Expected: 0 errors, 0 warnings

- [ ] **Step 3: 产出人工冒烟清单**

写入 SDD 台账，交给用户执行：

1. 启动应用，按 Ctrl+Shift+2 → 应同时出现「信号数据」与「信号曲线」两个视图。
2. 在「信号数据」勾选某信号的 Plot → 「信号曲线」立即出现该曲线，统计条出现该信号的 min/max/avg/n。
3. 取消勾选 → 曲线移除，统计条移除该项。
4. 关闭「信号数据」视图 → 「信号曲线」仍可操作「全部绘图 / 取消绘图 / 导出 CSV」。
5. 把「信号曲线」拖成浮动再停回 → 曲线不重置、统计不丢（§13.2#2 的 Signal 部分）。
6. 窗口菜单里「信号曲线」单独打开 → 只出现曲线视图，不打开数据视图。

**这六条未勾选前，2a 不得声称 §13.2#2 的 Signal 部分已通过。**

- [ ] **Step 4: Commit（仅在用户授权时）**

无代码改动时跳过。

---

## Self-Review

**1. Spec coverage**

| Spec 要求 | 覆盖任务 |
|---|---|
| §1.1 2a = Signal 拆分 + 复合入口 | Task 1–7 |
| §3.1 注册项：`signal.data` / `signal.graphics` 均 Single、Docked、Hide | Task 3、Task 5 |
| §3.1 `signal.graphics` 落地批次 2a | Task 5 |
| §3.7 三处复合入口同时打开两个视图 | Task 6 |
| §3.7 新增 `signal.graphics` 独立菜单项 | Task 6 Step 5 |
| §3.7 入口基线 schema 缺口须裁决 | Task 7 |
| §4.2 共享同一 `SignalViewModel` 单例 | Task 5（`BeSameAs` 断言） |
| §4.2.1 控件归属：搜索/表格/空态 → Data；工具条/曲线/统计 → Graphics | Task 1、Task 2 |
| §4.2.1 GridSplitter 与三行 Grid 删除 | Task 1、Task 2（未迁入即删除） |
| §4.2.1 Graphics 自身空态（新增，非迁移） | Task 2 Step 3 |
| §4.2.1 `CellEditEnding` / `OnPlotCheckboxClick` 只挂 Data | Task 1 Step 4、Task 4 |
| §4.2.2 `SignalViewLayoutTests` 迁移 | Task 1、Task 2、Task 3 |
| §4.2.2 两视图共享同一 VM 的断言 | Task 5 |
| §9.1#1–#6（2a 验收） | Task 1–7 |
| §9.2#1–#2（2a 真实 WPF） | Task 8 Step 3 |

**未覆盖且有意不覆盖**：§9.1#7–#21（2b/2c）、§9.2#3–#8（2b/2c）、共享上下文、多实例、入口基线 schema 扩展（若选方案 A）。

**2. Placeholder scan**

无 TBD/TODO。三处「实现者注意」是**必须回源码确认的具体项**，均给出确认方式：
- Task 1 Step 3：列定义逐字迁入，先 Read 原文件
- Task 4 Step 1：`SignalEntry` 构造签名以实际代码为准
- Task 6 Step 1：`NewVm` 签名与 `ViewActivated` 是否存在

**3. Type consistency**

- `SignalDataView` / `SignalGraphicsView` 在 Task 1/2 创建，Task 3/5 引用，名称一致
- `ViewActivated` 在 Task 6 Step 3 定义（`Action<string>`），Step 4 消费，类型一致
- `ShowSignalGraphicsCommand` 由 `[RelayCommand]` 生成，Task 6 的测试与菜单绑定一致
- `signal.graphics` 的 `MenuOrder: 65` 在 Task 5 定义，与 `signal.data: 60` / `stats: 70` 不冲突

**4. Review Focus 对应**

| Review Focus | 对应测试 |
|---|---|
| 1. Plot 勾选失效 | Task 4 `Plot_Checkbox_Click_Still_Reaches_The_Chart_Vm` |
| 2. 空态留在错误视图 | Task 1 `Data_View_Keeps_Both_Empty_States` + Task 2 `Graphics_View_Does_Not_Host_Data_Empty_States` |
| 3. 复合入口只开一个 | Task 6 `ShowSignals_Opens_Both_Data_And_Graphics` |
| 4. Graphics 独立不可用 | Task 2 `Graphics_View_Has_Its_Own_Empty_State` + Task 8 冒烟#4 |
| 5. `RightTabs` 形状破坏 | Task 3 Step 5 跑 `AppShellViewModelTests` |
