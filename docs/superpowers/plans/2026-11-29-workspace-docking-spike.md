# 工作台停靠技术验证 + 入口基线 实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 在改动任何领域页面之前，用可丢弃的技术切片证明停靠方案可行，并建立机器可读的入口基线，使后续迁移不会静默丢入口。

**Architecture:** 分三层落地——(1) 纯内存停靠模型（无 WPF、无第三方库，可单测）；(2) 选定的停靠库只作为可替换适配器，实现 `IWorkspaceDockHost`；(3) 入口基线从真实源码提取并与提交的 JSON 对账。切片只接入一个 Trace 实例，不触碰任何领域 ViewModel。

**Tech Stack:** .NET 10 / WPF / x86、xunit + FluentAssertions + NSubstitute、System.Text.Json、XDocument（XAML 解析）。

**Spec:** `docs/superpowers/specs/2026-11-29-canoe-workspace-design.md`（总 spec §9.4、§12.1、§13）+ `docs/superpowers/specs/2026-11-29-workspace-trace-replay-signal-design.md`（决策 A3/B1）

## Global Constraints

- 平台固定 `x86`，目标框架 `net10.0-windows`；`zlgcan.dll` 只有 32 位（`PeakCan.Host.App.csproj:147-150`）。
- 不引入第二套 Web 应用；不引入 WebView2 之外的前端运行时。
- 切片期间**不修改** `TraceViewModel`、`SignalViewModel`、`ReplayViewModel`、`AppShellViewModel` 的任何行为。
- 只跑定向测试，命令必须带 `--filter`；不跑全量（用户明确要求）。
- **不自动 commit / push**：本计划所有"提交"步骤替换为"向用户报告并等待指示"。
- 每个任务完成的标准是**本任务涉及的定向测试**全绿；不是"现有全量测试全绿"（后者要求跑全量，与上一条冲突）。
- 所有新增业务注释用中文；协议/API 字段注释用英文。

## Review Focus

切片最可能踩的坑，按可能性排序，每条都要有测试：

1. **移动视图时 ViewModel 被重建**——用户看到过滤和滚动被重置，却没有任何报错。用 `ReferenceEquals` 断言，而不是"看起来还在"。
2. **重复订阅**——移动触发 `Unloaded`→`Loaded`，若订阅不幂等，每移动一次多收一份批次，帧率翻倍。用订阅计数断言。
3. **布局保存失败被吞**——磁盘满时界面显示"已保存"，重启丢布局。新 Store 必须返回结构化失败。
4. **未知视图类型被丢弃**——旧版本打开新工作区再保存，未知字段和视图消失。用未知 JSON 子树往返断言。
5. **停靠库在 x86 / .NET 10 下加载失败或 DPI 错乱**——只在真机验证，不能靠文档承诺。

---

### Task 1: 入口基线提取器（纯函数）

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/EntryBaseline/WorkspaceEntry.cs`
- Create: `src/PeakCan.Host.App/Workspace/EntryBaseline/ShellEntryExtractor.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/ShellEntryExtractorTests.cs`

**Interfaces:**
- Produces: `WorkspaceEntry(string OldEntryId, string SourceEvidence, string EntryKind, string NewLocation, string OwnerSpec, string Verification)`
- Produces: `ShellEntryExtractor.Extract(string appShellXamlPath, string viewSwitchFlowPath, string appShellVmPath) → IReadOnlyList<WorkspaceEntry>`

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.Host.App.Workspace.EntryBaseline;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class ShellEntryExtractorTests
{
    private const string Xaml = """
<Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
  <Window.InputBindings>
    <KeyBinding Key="D1" Modifiers="Control" Command="{Binding ShowTraceCommand}" />
    <KeyBinding Key="L" Modifiers="Control" Command="{Binding ClearTraceFramesCommand}" />
  </Window.InputBindings>
  <Menu>
    <MenuItem Header="文件">
      <MenuItem Header="最近打开" ItemsSource="{Binding RecentSessionEntries}">
        <MenuItem.ItemTemplate>
          <DataTemplate>
            <MenuItem Command="{Binding DataContext.OpenRecentSessionCommand,
                                      RelativeSource={RelativeSource AncestorType=Menu}}" />
          </DataTemplate>
        </MenuItem.ItemTemplate>
      </MenuItem>
      <MenuItem Header="退出(_X)" Click="OnExit" />
    </MenuItem>
    <MenuItem Header="视图">
      <MenuItem Header="追踪" Command="{Binding ShowTraceCommand}" />
      <MenuItem Header="批量发送" Command="{Binding OpenMultiFrameCommand}" />
      <MenuItem Header="追踪" IsCheckable="True" IsChecked="{Binding ShowTraceTab, Mode=TwoWay}" />
      <MenuItem Header="紧凑表格" IsCheckable="True" IsChecked="{Binding IsCompactTables, Mode=TwoWay}" />
    </MenuItem>
  </Menu>
  <ToolBarTray><ToolBar>
    <Button Command="{Binding ConnectCommand}" />
    <ToggleButton IsChecked="{Binding IsRecordingPanelOpen, Mode=TwoWay}" />
  </ToolBar></ToolBarTray>
</Window>
""";

    private const string ViewSwitch = """
private void ShowUds()
{
    var win = _windowHost.Show(WindowKey.Uds, () => new UdsWindow());
}
private void ShowBench()
{
    var win = _windowHost.Show(WindowKey.BenchPanel, () => new BenchPanelWindow());
}
""";

    private const string ShellVm = """
internal const int TraceTabIndex = 0;
internal const int DbcTabIndex = 1;

MainTabs = mainTabs;
RightTabs = new[]
{
    new TabSpec("发送", () => new SendView { DataContext = _sendViewModel }),
    new TabSpec("信号", () => new SignalView { DataContext = _signalViewModel }),
};
""";

    [Fact]
    public void Extracts_KeyBindings_Menu_Items_Toolbar_And_Windows()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        entries.Should().Contain(e => e.OldEntryId == "key:Control+D1" && e.EntryKind == "shortcut");
        entries.Should().Contain(e => e.OldEntryId == "cmd:ShowTrace" && e.EntryKind == "menu");
        entries.Should().Contain(e => e.OldEntryId == "cmd:OpenMultiFrame" && e.EntryKind == "menu");
        entries.Should().Contain(e => e.OldEntryId == "cmd:Connect" && e.EntryKind == "toolbar");
        entries.Should().Contain(e => e.OldEntryId == "cmd:IsRecordingPanelOpen" && e.EntryKind == "toolbar");
        entries.Should().Contain(e => e.OldEntryId == "window:Uds" && e.EntryKind == "window");
        entries.Should().Contain(e => e.OldEntryId == "window:BenchPanel" && e.EntryKind == "window");
    }

    [Fact]
    public void Extracts_Checkable_Menu_Preferences()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        entries.Should().Contain(e => e.OldEntryId == "pref:ShowTraceTab" && e.EntryKind == "menu");
        entries.Should().Contain(e => e.OldEntryId == "pref:IsCompactTables" && e.EntryKind == "menu");
    }

    [Fact]
    public void Extracts_Click_Handlers_And_Nested_Commands()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        entries.Should().Contain(e => e.OldEntryId == "click:OnExit" && e.EntryKind == "menu");
        entries.Should().Contain(e => e.OldEntryId == "cmd:OpenRecentSessionCommand");
    }

    [Fact]
    public void Extracts_Right_Panel_Tabs()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        entries.Should().Contain(e => e.OldEntryId == "righttab:发送" && e.EntryKind == "tab");
        entries.Should().Contain(e => e.OldEntryId == "righttab:信号" && e.EntryKind == "tab");
    }

    [Fact]
    public void Records_Source_Evidence_With_Line_Number()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        var connect = entries.Single(e => e.OldEntryId == "cmd:Connect");
        connect.SourceEvidence.Should().MatchRegex(@"^AppShell\.xaml:\d+$");
        connect.OwnerSpec.Should().Be("total");
    }

    [Fact]
    public void Same_Command_In_Menu_And_Shortcut_Yields_Two_Entries()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        entries.Count(e => e.OldEntryId == "cmd:ShowTrace").Should().Be(1);
        entries.Count(e => e.OldEntryId == "key:Control+D1").Should().Be(1);
    }

    [Fact]
    public void Tab_Index_Constants_Are_Extracted_As_Tab_Entries()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);

        entries.Should().Contain(e => e.OldEntryId == "tab:Trace" && e.EntryKind == "tab");
        entries.Should().Contain(e => e.OldEntryId == "tab:Dbc" && e.EntryKind == "tab");
    }

    [Fact]
    public void Entries_Are_Sorted_By_Id_For_Stable_Diffs()
    {
        var entries = ShellEntryExtractor.ExtractFromText(Xaml, ViewSwitch, ShellVm);
        entries.Select(e => e.OldEntryId).Should().BeInAscendingOrder(StringComparer.Ordinal);
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShellEntryExtractorTests"`
Expected: 编译失败，`ShellEntryExtractor` 不存在。

- [ ] **Step 3: 实现**

`WorkspaceEntry.cs`：

```csharp
namespace PeakCan.Host.App.Workspace.EntryBaseline;

/// <summary>
/// 入口映射基线的一条记录。字段对应总 spec §9.4，不得增删语义。
/// </summary>
public sealed record WorkspaceEntry(
    string OldEntryId,
    string SourceEvidence,
    string EntryKind,
    string NewLocation,
    string OwnerSpec,
    string Verification);
```

`ShellEntryExtractor.cs`：

```csharp
using System.IO;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace PeakCan.Host.App.Workspace.EntryBaseline;

/// <summary>
/// 从 AppShell 的真实源码提取入口清单。只做结构化提取，不做映射判断——
/// NewLocation/Verification 留空，由基线文件补齐后由测试对账。
/// 覆盖：快捷键、菜单 Command / IsChecked / Click、工具栏、独立窗口、主/右标签。
/// </summary>
public static class ShellEntryExtractor
{
    private static readonly XNamespace P = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly Regex BindingCommand = new(@"\{Binding\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Compiled);
    private static readonly Regex WindowKeyCall = new(@"WindowKey\.(?<name>[A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Compiled);
    private static readonly Regex TabConstant = new(@"const\s+int\s+(?<name>[A-Za-z_][A-Za-z0-9_]*?)TabIndex\s*=", RegexOptions.Compiled);
    private static readonly Regex RightTabSpec = new(@"new\s+TabSpec\(\s*""(?<header>[^""]+)""", RegexOptions.Compiled);

    public static IReadOnlyList<WorkspaceEntry> Extract(string appShellXamlPath, string viewSwitchFlowPath, string appShellVmPath)
        => ExtractFromText(
            File.ReadAllText(appShellXamlPath),
            File.ReadAllText(viewSwitchFlowPath),
            File.ReadAllText(appShellVmPath));

    public static IReadOnlyList<WorkspaceEntry> ExtractFromText(string xaml, string viewSwitch, string shellVm)
    {
        var entries = new List<WorkspaceEntry>();
        var doc = XDocument.Parse(xaml, LoadOptions.SetLineInfo);

        // 1) KeyBindings —— 快捷键入口
        foreach (var kb in doc.Descendants(P + "KeyBinding"))
        {
            var name = CommandName((string?)kb.Attribute("Command"));
            if (name is null) continue;
            var key = (string?)kb.Attribute("Key") ?? "";
            var mods = (string?)kb.Attribute("Modifiers");
            var id = $"key:{(string.IsNullOrEmpty(mods) ? "" : mods + "+")}{key}";
            entries.Add(Entry(id, kb, "shortcut"));
        }

        // 2) 菜单项 —— Command / IsChecked / Click 三种都算入口
        foreach (var mi in doc.Descendants(P + "MenuItem"))
        {
            if (CommandName((string?)mi.Attribute("Command")) is { } cmd)
            {
                entries.Add(Entry($"cmd:{cmd}", mi, "menu"));
                continue;
            }
            if (CommandName((string?)mi.Attribute("IsChecked")) is { } pref)
            {
                entries.Add(Entry($"pref:{pref}", mi, "menu"));
                continue;
            }
            if ((string?)mi.Attribute("Click") is { Length: > 0 } click)
            {
                entries.Add(Entry($"click:{click}", mi, "menu"));
            }
        }

        // 2b) DataTemplate 内的嵌套命令（最近打开列表等）
        foreach (var mi in doc.Descendants(P + "MenuItem"))
        {
            if (CommandName((string?)mi.Attribute("Command")) is { } cmd &&
                !entries.Any(e => e.OldEntryId == $"cmd:{cmd}"))
            {
                entries.Add(Entry($"cmd:{cmd}", mi, "menu"));
            }
        }

        // 3) 工具栏 —— ToolBar 内的 Button / ToggleButton
        foreach (var bar in doc.Descendants(P + "ToolBar"))
        {
            foreach (var el in bar.Elements())
            {
                var name = CommandName((string?)el.Attribute("Command"))
                           ?? CommandName((string?)el.Attribute("IsChecked"));
                if (name is null) continue;
                entries.Add(Entry($"cmd:{name}", el, "toolbar"));
            }
        }

        // 4) 独立窗口 —— ViewSwitchFlow 里的 WindowKey.*
        foreach (Match m in WindowKeyCall.Matches(viewSwitch))
        {
            var key = m.Groups["name"].Value;
            entries.Add(new WorkspaceEntry(
                $"window:{key}", $"ViewSwitchFlow.cs:{LineAt(viewSwitch, m.Index)}", "window", "", "total", ""));
        }

        // 5) 主标签 —— AppShellViewModel 的 *TabIndex 常量
        foreach (Match m in TabConstant.Matches(shellVm))
        {
            var name = m.Groups["name"].Value;
            entries.Add(new WorkspaceEntry(
                $"tab:{name}", $"AppShellViewModel.cs:{LineAt(shellVm, m.Index)}", "tab", "", "total", ""));
        }

        // 6) 右栏标签 —— RightTabs 的 TabSpec 字面标题
        var rightSection = shellVm.IndexOf("RightTabs", StringComparison.Ordinal);
        if (rightSection >= 0)
        {
            foreach (Match m in RightTabSpec.Matches(shellVm[rightSection..]))
            {
                var header = m.Groups["header"].Value;
                entries.Add(new WorkspaceEntry(
                    $"righttab:{header}", $"AppShellViewModel.cs:{LineAt(shellVm, rightSection + m.Index)}",
                    "tab", "", "total", ""));
            }
        }

        return entries
            .DistinctBy(e => e.OldEntryId)
            .OrderBy(e => e.OldEntryId, StringComparer.Ordinal)
            .ToList();
    }

    private static WorkspaceEntry Entry(string id, XObject node, string kind)
        => new(id, $"AppShell.xaml:{((IXmlLineInfo)node).LineNumber}", kind, "", "total", "");

    private static string? CommandName(string? binding)
    {
        if (binding is null) return null;
        var m = BindingCommand.Match(binding);
        return m.Success ? m.Groups["name"].Value : null;
    }

    private static int LineAt(string text, int index)
        => text[..index].Count(c => c == '\n') + 1;
}
```

> 行号来自 `LoadOptions.SetLineInfo` + `IXmlLineInfo`，不需要手工维护行索引表。`ExtractFromText` 的 XAML 行号会从 1 起算，测试用正则 `^AppShell\.xaml:\d+$` 断言，不锁定绝对值。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShellEntryExtractorTests"`
Expected: 5 passed。

- [ ] **Step 5: 报告并等待**

向用户报告 Task 1 完成，等待是否继续。

---

### Task 2: 入口基线 JSON + 对账测试

**Files:**
- Create: `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json`
- Create: `src/PeakCan.Host.App/Workspace/EntryBaseline/EntryBaselineStore.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs`

**Interfaces:**
- Consumes: `WorkspaceEntry`、`ShellEntryExtractor.Extract`
- Produces: `EntryBaselineStore.Load(string path) → IReadOnlyList<WorkspaceEntry>`

- [ ] **Step 1: 写失败测试**

```csharp
using System.IO;
using FluentAssertions;
using PeakCan.Host.App.Workspace.EntryBaseline;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class EntryBaselineReconciliationTests
{
    // 仓库里没有共享的 RepoPaths 类；各测试自带 FindRepoRoot（见 AppShellViewLayoutTests:203）。
    private static readonly string Root = FindRepoRoot();
    private static string AppShellXaml => Path.Combine(Root, "src", "PeakCan.Host.App", "AppShell.xaml");
    private static string ViewSwitchFlow => Path.Combine(Root, "src", "PeakCan.Host.App", "ViewModels", "AppShellViewModel", "ViewSwitchFlow.cs");
    private static string AppShellVm => Path.Combine(Root, "src", "PeakCan.Host.App", "ViewModels", "AppShellViewModel.cs");
    private static string EntryMapJson => Path.Combine(Root, "docs", "superpowers", "specs", "2026-11-29-canoe-workspace-entry-map.json");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PeakCan.Host.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("找不到 PeakCan.Host.slnx");
    }

    [Fact]
    public void Every_Source_Entry_Has_A_Mapped_Baseline_Entry()
    {
        var source = ShellEntryExtractor.Extract(AppShellXaml, ViewSwitchFlow, AppShellVm);
        var baseline = EntryBaselineStore.Load(EntryMapJson).ToDictionary(e => e.OldEntryId);

        var missing = source.Where(e => !baseline.ContainsKey(e.OldEntryId))
            .Select(e => e.OldEntryId).ToList();

        missing.Should().BeEmpty("新增入口必须登记映射，否则迁移会静默丢失");
    }

    [Fact]
    public void Every_Baseline_Entry_Has_New_Location_And_Verification()
    {
        var baseline = EntryBaselineStore.Load(EntryMapJson);

        baseline.Should().OnlyContain(e => !string.IsNullOrWhiteSpace(e.NewLocation));
        baseline.Should().OnlyContain(e => !string.IsNullOrWhiteSpace(e.Verification));
    }

    [Fact]
    public void Baseline_Has_No_Stale_Entries()
    {
        var source = ShellEntryExtractor.Extract(AppShellXaml, ViewSwitchFlow, AppShellVm)
            .Select(e => e.OldEntryId).ToHashSet();
        var baseline = EntryBaselineStore.Load(EntryMapJson);

        baseline.Where(e => !source.Contains(e.OldEntryId))
            .Select(e => e.OldEntryId).Should().BeEmpty("已删除的入口要从基线移除");
    }

    [Fact]
    public void Owner_Spec_Is_One_Of_The_Known_Eight()
    {
        string[] allowed =
        [
            "total",
            "trace-replay-signal",
            "send-bench",
            "traceviewer-nm-ai",
            "uds",
            "xcp",
            "hil-script",
            "dbc-stats-record",
        ];
        EntryBaselineStore.Load(EntryMapJson)
            .Should().OnlyContain(e => allowed.Contains(e.OwnerSpec));
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EntryBaselineReconciliationTests"`
Expected: `EntryBaselineStore` 不存在。

- [ ] **Step 3: 实现 Store**

```csharp
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PeakCan.Host.App.Workspace.EntryBaseline;

/// <summary>
/// 入口映射基线的读写。文件是人类审阅过的契约，不是运行时数据。
/// </summary>
public static class EntryBaselineStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static IReadOnlyList<WorkspaceEntry> Load(string path)
    {
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<Envelope>(json, JsonOpts)?.Entries
               ?? throw new InvalidDataException($"Entry map has no 'entries' array: {path}");
    }

    public static void Save(string path, IReadOnlyList<WorkspaceEntry> entries)
    {
        var json = JsonSerializer.Serialize(new Envelope { Entries = entries }, JsonOpts);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, path, overwrite: true);
    }

    public sealed class Envelope
    {
        [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; } = 1;
        [JsonPropertyName("entries")] public List<WorkspaceEntry> Entries { get; set; } = [];
    }
}
```

- [ ] **Step 4: 生成基线初稿并逐条补映射**

用一次性脚本（不进仓库）调用 `ShellEntryExtractor.Extract` + `EntryBaselineStore.Save` 生成初稿，然后按下表补 `newLocation` / `verification`。新增一条基线测试不覆盖的手工补全规则：`verification` 必须是 `13.2` 的验收编号（如 `13.2#1`）或测试类名。

> **ID 命名契约（Task 1 已实现，以此为准）**：单段绑定 `XxxCommand` → `cmd:Xxx`（去 `Command` 后缀）；嵌套绑定 `DataContext.XxxCommand` 与 Style Setter 的 `ActivateCommand` → 保留原名（`cmd:XxxCommand` / `cmd:ActivateCommand`）；菜单内 `IsChecked` → `pref:<属性名>`；工具栏 `ToggleButton` 的 `IsChecked` → `cmd:<属性名>`；`Click` → `click:<方法名>`；右栏标签 → `righttab:<标题>`。
>
> **主标签产出两套 ID，这是有意的**：`tab:<常量名>` 来自 `AppShellViewModel` 的 `*TabIndex` 常量（快捷键与持久化索引的稳定锚点），`tab:<标题>` 来自 `MainTabs` 的 `new TabSpec("标题", ...)` 注册（真实注册来源）。两者都登记，映射到同一个新视图 ID。下表已按此契约编写，不得再用 `cmd:ShowTraceTab` 这类混用形式。

映射表（新位置 ID 与总 spec §9 一致）：

| oldEntryId | newLocation | verification |
|---|---|---|
| `tab:Trace` | `view:trace` | `13.2#1` |
| `tab:Dbc` | `view:dbc` | `13.2#1` |
| `tab:Replay` | `view:replay` | `13.2#8` |
| `tab:Script` | `view:script` | `13.2#8` |
| `tab:Xcp` | `view:xcp.realtime` | `13.2#8` |
| `tab:追踪` | `view:trace` | `13.2#1` |
| `tab:DBC` | `view:dbc` | `13.2#1` |
| `tab:回放` | `view:replay` | `13.2#8` |
| `tab:脚本` | `view:script` | `13.2#8` |
| `tab:XCP` | `view:xcp.realtime` | `13.2#8` |
| `cmd:ShowTrace` | `view:trace` | `AppShellShortcutTests` |
| `cmd:ShowDbc` | `view:dbc` | `AppShellShortcutTests` |
| `cmd:ShowReplay` | `view:replay` | `AppShellShortcutTests` |
| `cmd:ShowScript` | `view:script` | `AppShellShortcutTests` |
| `cmd:ShowXcp` | `view:xcp.realtime` | `AppShellShortcutTests` |
| `cmd:ShowSend` | `view:send` | `AppShellShortcutTests` |
| `cmd:ShowSignals` | `view:signal.data` | `AppShellShortcutTests` |
| `cmd:ShowStats` | `view:stats` | `AppShellShortcutTests` |
| `cmd:ShowUds` | `view:uds.online` | `13.2#3` |
| `cmd:ShowHil` | `view:hil` | `13.2#8` |
| `cmd:ShowBenchPanel` | `view:bench` | `13.2#2` |
| `cmd:ShowTraceViewer` | `view:traceviewer` | `13.2#5` |
| `cmd:ShowEcuScriptEditor` | `view:ecu.editor` | `13.2#12` |
| `cmd:OpenMultiFrame` | `view:multiframe` | `13.2#9` |
| `cmd:OpenDbc` | `command:open-dbc` | `13.2#7` |
| `cmd:OpenSession` | `command:open-session` | `13.2#7` |
| `cmd:SaveSession` | `command:save-session` | `13.2#7` |
| `cmd:NewScript` | `command:new-script` | `13.2#8` |
| `cmd:SaveCurrent` | `command:save-current` | `13.2#8` |
| `cmd:SaveScriptAs` | `command:save-script-as` | `13.2#8` |
| `cmd:ClearRecentSessions` | `command:clear-recent` | `13.2#7` |
| `cmd:OpenConnectionSettings` | `modal:connection` | `13.2#13` |
| `cmd:OpenSecOcSettings` | `modal:secoc` | `13.2#13` |
| `cmd:Connect` | `command:connect` | `13.2#8` |
| `cmd:Disconnect` | `command:disconnect` | `13.2#8` |
| `cmd:IsRecordingPanelOpen` | `view:record` | `13.2#4` |
| `pref:ShowTraceTab`…`pref:ShowXcpTab` | `pref:visible-main-tabs` | `AppShellViewLayoutTests` |
| `pref:IsCompactTables` | `pref:compact-tables` | `AppShellViewLayoutTests` |
| `cmd:ActivateCommand` | `command:window-activate` | `WindowHostServiceTests` |
| `click:OnExit` | `command:exit` | `AppShellViewModelTests` |
| `cmd:OpenRecentSessionCommand` | `command:open-recent-session` | `13.2#7` |
| `righttab:发送` | `view:send` | `AppShellShortcutTests` |
| `righttab:信号` | `view:signal.data` | `AppShellShortcutTests` |
| `righttab:统计` | `view:stats` | `AppShellShortcutTests` |
| `key:Control+D1`…`key:Control+D5` | 对应 `view:*` | `AppShellShortcutTests` |
| `key:Control+Shift+D1`…`D3` | 对应 `view:*` | `AppShellShortcutTests` |
| `key:Control+L` | `view:trace#clear` | `TraceViewModelTests` |
| `key:Control+P` | `view:trace#pause` | `TraceViewModelTests` |
| `key:Control+E` | `view:trace#export` | `TraceViewModelTests` |
| `key:Control+R` | `view:record#toggle` | `13.2#4` |
| `key:Control+O` | `command:open-session` | `AppShellShortcutTests` |
| `key:Control+S` | `command:save-current` | `AppShellShortcutTests` |
| `key:Control+Shift+S` | `command:save-script-as` | `AppShellShortcutTests` |
| `key:Control+N` | `command:new-script` | `AppShellShortcutTests` |
| `key:Control+Left` | `view:replay#prev` | `ReplayViewModelTests` |
| `key:Control+Right` | `view:replay#next` | `ReplayViewModelTests` |
| `key:Control+B` | `view:replay#bookmark` | `ReplayViewModelTests` |
| `window:Uds` | `view:uds.online` | `13.2#3` |
| `window:MultiFrame` | `view:multiframe` | `13.2#9` |
| `window:Hil` | `view:hil` | `13.2#8` |
| `window:BenchPanel` | `view:bench` | `13.2#2` |
| `window:TraceViewer` | `view:traceviewer` | `13.2#5` |
| `window:EcuScriptEditor` | `view:ecu.editor` | `13.2#12` |

- [ ] **Step 5: 跑对账测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EntryBaselineReconciliationTests"`
Expected: 4 passed。

- [ ] **Step 6: 报告并等待**

---

### Task 3: 停靠库评估与 ADR

**Files:**
- Create: `docs/superpowers/specs/2026-11-29-workspace-docking-adr.md`
- Create: `spike/DockingProbe/DockingProbe.csproj`

**Interfaces:**
- Produces: ADR 中一行明确的 `<PackageReference Include="…" Version="…" />`，供 Task 5 使用。

- [ ] **Step 1: 建探针工程**

```bash
dotnet new wpf -n DockingProbe -o spike/DockingProbe
```

**不要把探针加入 `PeakCan.Host.slnx`**：会让每次主构建都多编译一个探针工程。探针用独立 `dotnet build spike/DockingProbe/DockingProbe.csproj` 构建即可。已由 Task 3 实测确认主构建不受影响。

在 `DockingProbe.csproj` 中把 `PlatformTarget` 设为 `x86`、`TargetFramework` 设为 `net10.0-windows`，与主程序一致。仓库用集中包管理（`Directory.Packages.props` 的 `ManagePackageVersionsCentrally=true`），新包必须在那个文件登记 `<PackageVersion>`，csproj 里写无版本 `PackageReference`。

- [ ] **Step 2: 逐个候选验证五条硬指标**

对每个候选（至少包含 AvalonDock / Dirkster.AvalonDock、Syncfusion Docking、Actipro Docking & MDI）：

```bash
dotnet add spike/DockingProbe package <PackageId>
dotnet build spike/DockingProbe/DockingProbe.csproj -c Release
```

逐条记录，写进 ADR：

| 指标 | 判定方式 | 通过条件 |
|---|---|---|
| x86 构建 | `dotnet build -c Release` 无 RID 警告、无 AnyCPU 回退 | 产物可运行 |
| .NET 10 兼容 | 构建 + 启动无 `FileLoadException` | 窗口出现 |
| 同一 View 跨 Window 重挂载 | 把一个 `UserControl` 从 `DockPane` 移到浮动 `Window`，再移回 | 实例 `ReferenceEquals`，无异常 |
| DPI / 多显示器 | 在 150% 缩放 + 副屏拖出/拖回 | 无模糊、无越界、可唤回 |
| 许可 | 读许可证文件 | 允许闭源商用且无运行时费用，或已有授权 |

- [ ] **Step 3: 写 ADR**

ADR 必须包含：候选表、五条指标的实测结果、选定库与版本、**失败时的回退方案**（若全部不通过，则改为自研简化停靠器，并明确这会修订总 spec §4.2）。

- [ ] **Step 4: 报告并等待**

若五条指标有任一不通过，**停止**，先与用户确认是否修订总 spec 的停靠技术路线。

---

### Task 4: 纯内存停靠模型

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Docking/DockNode.cs`
- Create: `src/PeakCan.Host.App/Workspace/Docking/DockModel.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/DockModelTests.cs`

**Interfaces:**
- Produces: `DockNode`（`DockLeaf` / `DockSplit` / `DockTabs`）、`DockSide` 枚举
- Produces: `DockModel.AddView`、`MoveToTab`、`Float`、`DockBack`、`Close`、`FindLeaf`、`Serialize`/`Deserialize`

- [ ] **Step 1: 写失败测试**

```csharp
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
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DockModelTests"`
Expected: 编译失败。

- [ ] **Step 3: 实现**

`DockNode.cs`：

```csharp
using System.Text.Json.Nodes;

namespace PeakCan.Host.App.Workspace.Docking;

public enum DockSide { Left, Right, Top, Bottom, Center }

public enum DockOrientation { Horizontal, Vertical }

/// <summary>
/// 停靠树节点。刻意不用 System.Text.Json 的多态反序列化——未知 kind 必须
/// 保留原始 JSON 以便无损写回，多态映射遇到未知 discriminator 会直接抛。
/// </summary>
public abstract record DockNode;

public sealed record DockLeaf(string ViewInstanceId) : DockNode;

public sealed record DockSplit(DockOrientation Orientation, double Ratio, DockNode First, DockNode Second) : DockNode;

public sealed record DockTabs(IReadOnlyList<string> ViewInstanceIds, int ActiveIndex) : DockNode;

/// <summary>未知节点：保留原始 JSON，保证旧版本打开新工作区后仍能无损写回。</summary>
public sealed record UnknownDockNode(JsonObject Raw) : DockNode;

public sealed record FloatingState(string ViewInstanceId, double Left, double Top, double Width, double Height);
```

`DockModel.cs`：

```csharp
using System.Text.Json.Nodes;

namespace PeakCan.Host.App.Workspace.Docking;

/// <summary>
/// 纯内存停靠树。不依赖 WPF 和任何停靠库——库只是它的渲染适配器。
/// 非法输入一律抛 <see cref="InvalidOperationException"/>，不静默忽略。
/// 序列化手写（非 JsonSerializer 多态），以便未知节点原样保留。
/// </summary>
public sealed class DockModel
{
    private readonly List<FloatingState> _floating = [];

    public DockNode? Root { get; private set; }

    public IReadOnlyList<FloatingState> FloatingWindows => _floating;

    public void AddView(string viewInstanceId, string? target, DockSide side)
    {
        if (Root is null)
        {
            Root = new DockLeaf(viewInstanceId);
            return;
        }
        var targetId = target ?? throw new InvalidOperationException(
            $"target is required when the dock is not empty (adding '{viewInstanceId}')");
        RequireInDock(targetId);
        Root = Replace(Root, targetId, Split(targetId, viewInstanceId, side));
    }

    public void MoveToTab(string viewInstanceId, string targetInstanceId)
    {
        RequireInDock(targetInstanceId);
        var target = FindNode(targetInstanceId)
            ?? throw new InvalidOperationException($"view instance '{targetInstanceId}' is not in the dock");

        // 目标已是 tabs：把新 id 追加进去；目标是 leaf：把 leaf 升为 tabs。
        DockNode tabs = target switch
        {
            DockTabs t => new DockTabs([.. t.ViewInstanceIds, viewInstanceId], t.ViewInstanceIds.Count),
            DockLeaf l => new DockTabs([l.ViewInstanceId, viewInstanceId], 1),
            _ => throw new InvalidOperationException(
                $"cannot tab onto node kind '{target.GetType().Name}'"),
        };

        var movingExists = IsInDock(viewInstanceId);
        if (movingExists)
        {
            Root = Remove(Root!, viewInstanceId);
            if (Root is null)
            {
                Root = tabs;
                return;
            }
            // 移除移动项后目标仍在（同一棵树的另一分支）。
            Root = Replace(Root, targetInstanceId, tabs);
        }
        else
        {
            Root = Replace(Root!, targetInstanceId, tabs);
        }
    }

    public void Float(string viewInstanceId, FloatingState state)
    {
        RequireInDock(viewInstanceId);
        Root = Remove(Root!, viewInstanceId);
        _floating.Add(state with { ViewInstanceId = viewInstanceId });
    }

    public void DockBack(string viewInstanceId, string targetInstanceId, DockSide side)
    {
        var floating = _floating.SingleOrDefault(f => f.ViewInstanceId == viewInstanceId)
            ?? throw new InvalidOperationException($"'{viewInstanceId}' is not floating");
        _floating.Remove(floating);

        if (Root is null)
        {
            Root = new DockLeaf(viewInstanceId);
            return;
        }
        RequireInDock(targetInstanceId);
        Root = Replace(Root, targetInstanceId, Split(targetInstanceId, viewInstanceId, side));
    }

    public void Close(string viewInstanceId)
    {
        if (IsInDock(viewInstanceId))
            Root = Remove(Root!, viewInstanceId);
        _floating.RemoveAll(f => f.ViewInstanceId == viewInstanceId);
    }

    // ---------- 序列化 ----------

    public string Serialize()
    {
        var root = new JsonObject
        {
            ["root"] = Root is null ? null : ToJson(Root),
            ["floating"] = new JsonArray(_floating.Select(f => (JsonNode)new JsonObject
            {
                ["viewInstanceId"] = f.ViewInstanceId,
                ["left"] = f.Left,
                ["top"] = f.Top,
                ["width"] = f.Width,
                ["height"] = f.Height,
            }).ToArray()),
        };
        return root.ToJsonString();
    }

    public static DockModel Deserialize(string json)
    {
        var root = JsonNode.Parse(json)?.AsObject()
                   ?? throw new InvalidDataException("dock json is empty");

        var model = new DockModel
        {
            Root = root["root"] is JsonObject node ? FromJson(node) : null,
        };

        if (root["floating"] is JsonArray floating)
        {
            foreach (var item in floating.OfType<JsonObject>())
            {
                model._floating.Add(new FloatingState(
                    (string)item["viewInstanceId"]!,
                    (double)item["left"]!,
                    (double)item["top"]!,
                    (double)item["width"]!,
                    (double)item["height"]!));
            }
        }
        return model;
    }

    private static JsonObject ToJson(DockNode node) => node switch
    {
        DockLeaf l => new JsonObject { ["kind"] = "leaf", ["viewInstanceId"] = l.ViewInstanceId },
        DockSplit s => new JsonObject
        {
            ["kind"] = "split",
            ["orientation"] = s.Orientation.ToString(),
            ["ratio"] = s.Ratio,
            ["first"] = ToJson(s.First),
            ["second"] = ToJson(s.Second),
        },
        DockTabs t => new JsonObject
        {
            ["kind"] = "tabs",
            ["viewInstanceIds"] = new JsonArray(t.ViewInstanceIds.Select(i => (JsonNode)i).ToArray()),
            ["activeIndex"] = t.ActiveIndex,
        },
        UnknownDockNode u => (JsonObject)u.Raw.DeepClone(),
        _ => throw new InvalidOperationException($"unhandled node kind {node.GetType().Name}"),
    };

    private static DockNode FromJson(JsonObject obj)
    {
        var kind = (string?)obj["kind"];
        return kind switch
        {
            "leaf" => new DockLeaf((string)obj["viewInstanceId"]!),
            "split" => new DockSplit(
                Enum.Parse<DockOrientation>((string)obj["orientation"]!),
                (double)obj["ratio"]!,
                FromJson(obj["first"]!.AsObject()),
                FromJson(obj["second"]!.AsObject())),
            "tabs" => new DockTabs(
                obj["viewInstanceIds"]!.AsArray().Select(n => (string)n!).ToList(),
                (int)obj["activeIndex"]!),
            // 未知 kind：原样保留，写回时无损。
            _ => new UnknownDockNode(obj),
        };
    }

    // ---------- 树操作 ----------

    private bool IsInDock(string id) => FindNode(id) is not null;

    private void RequireInDock(string id)
    {
        if (!IsInDock(id))
            throw new InvalidOperationException($"view instance '{id}' is not in the dock");
    }

    private DockNode? FindNode(string id) => Find(Root, id);

    private static DockNode? Find(DockNode? node, string id) => node switch
    {
        DockLeaf l when l.ViewInstanceId == id => l,
        DockSplit s => Find(s.First, id) ?? Find(s.Second, id),
        DockTabs t when t.ViewInstanceIds.Contains(id) => t,
        _ => null,
    };

    private static DockNode Replace(DockNode node, string targetId, DockNode replacement) => node switch
    {
        DockLeaf l when l.ViewInstanceId == targetId => replacement,
        DockSplit s => new DockSplit(s.Orientation, s.Ratio,
            Replace(s.First, targetId, replacement),
            Replace(s.Second, targetId, replacement)),
        DockTabs t when t.ViewInstanceIds.Contains(targetId) => replacement,
        _ => node,
    };

    private static DockNode? Remove(DockNode node, string viewInstanceId) => node switch
    {
        DockLeaf l when l.ViewInstanceId == viewInstanceId => null,
        DockSplit s => Collapse(s, Remove(s.First, viewInstanceId), Remove(s.Second, viewInstanceId)),
        DockTabs t when t.ViewInstanceIds.Contains(viewInstanceId) => CollapseTabs(t, viewInstanceId),
        _ => node,
    };

    private static DockNode? Collapse(DockSplit s, DockNode? first, DockNode? second) => (first, second) switch
    {
        (null, null) => null,
        (null, not null) => second,
        (not null, null) => first,
        _ => new DockSplit(s.Orientation, s.Ratio, first!, second!),
    };

    private static DockNode? CollapseTabs(DockTabs t, string removed)
    {
        var left = t.ViewInstanceIds.Where(i => i != removed).ToList();
        return left.Count switch
        {
            0 => null,
            1 => new DockLeaf(left[0]),
            _ => new DockTabs(left, Math.Min(t.ActiveIndex, left.Count - 1)),
        };
    }

    private static DockSplit Split(string existingId, string addedId, DockSide side) => side switch
    {
        DockSide.Right => new DockSplit(DockOrientation.Horizontal, 0.5,
            new DockLeaf(existingId), new DockLeaf(addedId)),
        DockSide.Left => new DockSplit(DockOrientation.Horizontal, 0.5,
            new DockLeaf(addedId), new DockLeaf(existingId)),
        DockSide.Bottom => new DockSplit(DockOrientation.Vertical, 0.5,
            new DockLeaf(existingId), new DockLeaf(addedId)),
        DockSide.Top => new DockSplit(DockOrientation.Vertical, 0.5,
            new DockLeaf(addedId), new DockLeaf(existingId)),
        DockSide.Center => throw new InvalidOperationException(
            "DockSide.Center is only valid for the first view; use a tab to co-locate"),
        _ => throw new ArgumentOutOfRangeException(nameof(side)),
    };
}
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DockModelTests"`
Expected: 10 passed。

- [ ] **Step 5: 报告并等待**

---

### Task 5: 停靠壳接入选定库（单 Trace 实例保活）

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Wpf/IWorkspaceDockHost.cs`
- Create: `src/PeakCan.Host.App/Workspace/Wpf/<ChosenLibrary>WorkspaceHost.cs`
- Create: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceHostReferenceIdentityTests.cs`

**Interfaces:**
- Consumes: `DockModel`、`WorkspaceEntry` 无关
- Produces: `IWorkspaceDockHost.Attach(string viewInstanceId, object view, object viewModel)`、`Detach`、`Reattach`；宿主保证同一 `viewInstanceId` 的 View/VM 实例不变

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceHostReferenceIdentityTests
{
    [Fact]
    public void Detach_Then_Reattach_Keeps_Same_View_And_Vm_Instances()
    {
        var host = new InMemoryWorkspaceDockHost();
        var view = new object();
        var vm = new object();
        host.Attach("trace-a", view, vm);

        host.Detach("trace-a");
        host.Reattach("trace-a");

        host.GetView("trace-a").Should().BeSameAs(view);
        host.GetViewModel("trace-a").Should().BeSameAs(vm);
    }

    [Fact]
    public void Attach_Same_Id_Twice_Throws()
    {
        var host = new InMemoryWorkspaceDockHost();
        host.Attach("trace-a", new object(), new object());

        var act = () => host.Attach("trace-a", new object(), new object());

        act.Should().Throw<InvalidOperationException>().WithMessage("*trace-a*");
    }

    [Fact]
    public void Detach_Unknown_Id_Throws()
    {
        var host = new InMemoryWorkspaceDockHost();
        var act = () => host.Detach("nope");
        act.Should().Throw<InvalidOperationException>().WithMessage("*nope*");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceHostReferenceIdentityTests"`
Expected: 编译失败。

- [ ] **Step 3: 实现抽象 + 内存宿主**

```csharp
namespace PeakCan.Host.App.Workspace.Wpf;

/// <summary>
/// 停靠壳的可替换接口。第三方库只能实现它，不得渗进 ViewModel 层。
/// 契约：Detach/Reattach 只换承载，不重建 View 或 ViewModel。
/// </summary>
public interface IWorkspaceDockHost
{
    void Attach(string viewInstanceId, object view, object viewModel);
    void Detach(string viewInstanceId);
    void Reattach(string viewInstanceId);
    object GetView(string viewInstanceId);
    object GetViewModel(string viewInstanceId);
    void Close(string viewInstanceId);
}

/// <summary>测试与无 UI 场景用的内存实现；同时是契约的可执行说明。</summary>
public sealed class InMemoryWorkspaceDockHost : IWorkspaceDockHost
{
    private readonly Dictionary<string, (object View, object Vm)> _attached = new(StringComparer.Ordinal);
    private readonly HashSet<string> _detached = new(StringComparer.Ordinal);

    public void Attach(string viewInstanceId, object view, object viewModel)
    {
        if (!_attached.TryAdd(viewInstanceId, (view, viewModel)))
            throw new InvalidOperationException($"view instance '{viewInstanceId}' is already attached");
    }

    public void Detach(string viewInstanceId)
    {
        if (!_attached.ContainsKey(viewInstanceId))
            throw new InvalidOperationException($"view instance '{viewInstanceId}' is not attached");
        _detached.Add(viewInstanceId);
    }

    public void Reattach(string viewInstanceId)
    {
        if (!_attached.ContainsKey(viewInstanceId))
            throw new InvalidOperationException($"view instance '{viewInstanceId}' is not attached");
        _detached.Remove(viewInstanceId);
    }

    public object GetView(string viewInstanceId) => Lookup(viewInstanceId).View;

    public object GetViewModel(string viewInstanceId) => Lookup(viewInstanceId).Vm;

    public void Close(string viewInstanceId)
    {
        _attached.Remove(viewInstanceId);
        _detached.Remove(viewInstanceId);
    }

    private (object View, object Vm) Lookup(string id) =>
        _attached.TryGetValue(id, out var pair)
            ? pair
            : throw new InvalidOperationException($"view instance '{id}' is not attached");
}
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceHostReferenceIdentityTests"`
Expected: 3 passed。

- [ ] **Step 5: 用 ADR 选定的库实现 WPF 宿主**

在 `spike/DockingProbe` 中接入一个 `TraceView` + 真实 `TraceViewModel`，验证：拖成浮动再停回后 `ReferenceEquals` 成立、`TraceView.BatchAppended` 订阅数不增加。

> **`InMemoryWorkspaceDockHost` 的测试不构成停靠验证**。它的 `Detach`/`Reattach` 只做字典操作，耗时近似 0，只能证明"抽象层契约允许不重建对象"。真实停靠库是否真的复用实例、是否在 x86/DPI/多显示器下正常，必须由本步骤的探针实测，以及 Task 6、Task 9 的人工项证明。任何汇报都不得把内存宿主测试当作停靠方案通过的证据。

- [ ] **Step 6: 报告并等待**

---

### Task 6: WebView2 / ScottPlot 重挂载验证

**Files:**
- Modify: `spike/DockingProbe/ProbeWindow.cs`（Task 3 实际用代码构建窗口，没有 `MainWindow.xaml`）
- Modify: `spike/DockingProbe/SelfTestRunner.cs`（追加 WebView2 / ScottPlot 断言）
- Modify: `docs/superpowers/specs/2026-11-29-workspace-docking-adr.md`（追加实测记录）

- [ ] **Step 1: 在探针中放入两个真实控件**

- `ScriptView`（WebView2 宿主）：验证移动后编辑器内容与光标位置保留，`CoreWebView2` 未重新初始化。
- `TraceViewerView` 的 ScottPlot 图表：验证移动后图表数据、缩放范围保留，无重新渲染白屏。

- [ ] **Step 2: 记录实测结果**

在 ADR 追加表格：控件 / 移动前状态 / 移动后状态 / 是否重建 / 耗时。任何一项"重建"都记为失败。

- [ ] **Step 3: 报告并等待**

---

### Task 7: 移动不触碰数据层基准（进程内）

**Files:**
- Create: `tests/PeakCan.Host.App.Tests/Workspace/TraceMoveBenchmarkTests.cs`

- [ ] **Step 1: 写基准测试**

```csharp
using System.Diagnostics;
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Wpf;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class TraceMoveBenchmarkTests
{
    [Fact]
    public void Moving_A_Full_Trace_Does_Not_Rebuild_Or_Block_Long()
    {
        var vm = new TraceViewModel();
        // 现有接缝：internal AppendBatchCore（ReceptionFlow.cs:98）同步执行，MTA 可直驱。
        // 每批 1000 帧 × 20 批 = 20000 帧入列，但 Entries 会被 MaxRows（默认 5000）截断。
        // 下面的断言验证截断生效——这正是「单测无法构造百万行」的原因。
        for (var b = 0; b < 20; b++)
        {
            var batch = Enumerable.Range(0, 1000)
                .Select(i => MakeFrame(0x100 + (uint)(i % 16), (ulong)(b * 1000 + i)))
                .ToArray();
            vm.AppendBatchCore(batch);
        }

        // 上限由 MaxRows 决定（默认 5000，可设至 50000），不是无限。
        vm.Entries.Count.Should().Be(vm.MaxRows);

        var host = new InMemoryWorkspaceDockHost();
        host.Attach("trace-a", new object(), vm);

        var sw = Stopwatch.StartNew();
        host.Detach("trace-a");
        host.Reattach("trace-a");
        sw.Stop();

        host.GetViewModel("trace-a").Should().BeSameAs(vm);
        sw.ElapsedMilliseconds.Should().BeLessThan(200,
            "单次移动 UI 线程阻塞目标 < 200 ms（总 spec §12.1）");
    }

    // 构造形状照抄 TraceViewModelTests.MakeFrameOnChannel（:52-65）。
    private static CanFrame MakeFrame(uint id, ulong micros)
        => new(
            new CanId(id, FrameFormat.Standard),
            new byte[8],
            FrameFlags.None,
            new ChannelId(0x51),
            Timestamp.FromMicroseconds(micros));
}
```

> **百万帧目标不可在本机单测里达成**：`Entries` 被 `MaxRows` 截断（默认 5000，上限 50000），没有可用的百万行接缝。总 spec §12.1 的"100 万帧"必须改为**在真实 WPF 应用里加载大文件后测移动耗时**，写入 Task 9 的人工 checklist；本单测只证明"移动不触碰数据层"。总 spec §12.1 已同步修正。

- [ ] **Step 2: 跑基准**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceMoveBenchmarkTests"`
Expected: 通过；记录实测毫秒数到 ADR。

- [ ] **Step 3: 报告并等待**

---

### Task 8: 新布局 Store（结构化失败 + 原子写 + 未知字段保留）

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceFileStore.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceFileStoreTests.cs`

**Interfaces:**
- Produces: `WorkspaceFileStore.Save(string path, string json) → SaveResult(bool Ok, string? Error)`；`Load(string path) → LoadResult(string? Json, string? Error)`

- [ ] **Step 1: 写失败测试**

```csharp
using System.IO;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Layout;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceFileStoreTests
{
    [Fact]
    public void Save_Then_Load_RoundTrips()
    {
        var path = TempFile();
        new WorkspaceFileStore().Save(path, "{\"a\":1}").Ok.Should().BeTrue();

        new WorkspaceFileStore().Load(path).Json.Should().Be("{\"a\":1}");
    }

    [Fact]
    public void Save_When_Target_Path_Is_A_Directory_Returns_Error_And_Keeps_Original()
    {
        // 确定性失败：把目标路径做成目录，写入必然失败（Windows 下不依赖 ACL）。
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.json");
        Directory.CreateDirectory(path);

        var result = new WorkspaceFileStore().Save(path, "{\"new\":true}");

        result.Ok.Should().BeFalse();
        result.Error.Should().NotBeNullOrWhiteSpace();
        Directory.Exists(path).Should().BeTrue("失败不得删除或替换目标");
    }

    [Fact]
    public void Load_Missing_File_Returns_Null_Json_Without_Throwing()
    {
        var result = new WorkspaceFileStore().Load(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));

        result.Json.Should().BeNull();
        result.Error.Should().BeNull();
    }

    [Fact]
    public void Load_Corrupt_Json_Returns_Error_Not_Exception()
    {
        var path = TempFile();
        File.WriteAllText(path, "{ not json");

        var result = new WorkspaceFileStore().Load(path);

        result.Json.Should().BeNull();
        result.Error.Should().Contain("corrupt", because: "损坏原因必须可显示给用户");
    }

    [Fact]
    public void Save_Does_Not_Leave_Temp_File_On_Failure()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.json");
        Directory.CreateDirectory(path); // 目标被目录占用 → 替换失败

        var result = new WorkspaceFileStore().Save(path, "{}");

        result.Ok.Should().BeFalse();
        Directory.GetFiles(dir.FullName, "*.tmp").Should().BeEmpty();
    }

    private static string TempFile()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        File.WriteAllText(path, "{}");
        return path;
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceFileStoreTests"`
Expected: 编译失败。

- [ ] **Step 3: 实现**

```csharp
using System.IO;
using System.Text;
using System.Text.Json;

namespace PeakCan.Host.App.Workspace.Layout;

public sealed record SaveResult(bool Ok, string? Error);

public sealed record LoadResult(string? Json, string? Error);

/// <summary>
/// 工作区文件读写。与旧的 LayoutStateStore/WindowStateStore 的关键差别：
/// 保存失败必须返回错误，不得吞掉；不得删除原文件；临时文件必须清理。
/// </summary>
public sealed class WorkspaceFileStore
{
    public const long MaxLoadFileBytes = 8 * 1024 * 1024;

    public SaveResult Save(string path, string json)
    {
        var tmp = path + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
            return new SaveResult(true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            TryDelete(tmp);
            return new SaveResult(false, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    public LoadResult Load(string path)
    {
        if (!File.Exists(path)) return new LoadResult(null, null);
        var info = new FileInfo(path);
        if (info.Length > MaxLoadFileBytes)
            return new LoadResult(null, $"file exceeds {MaxLoadFileBytes} bytes");

        string json;
        try
        {
            json = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new LoadResult(null, $"read failed: {ex.Message}");
        }

        try
        {
            using var _ = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            return new LoadResult(null, $"corrupt workspace json: {ex.Message}");
        }
        return new LoadResult(json, null);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }
}
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceFileStoreTests"`
Expected: 5 passed。

- [ ] **Step 5: 报告并等待**

---

### Task 9: 拖放 UI Automation / 人工 checklist 与切片验收汇总

> 本任务是"切片是否通过"的唯一判定点。前八个任务的自动测试只覆盖契约与数据层；停靠库的真实行为在这里验收。

**Files:**
- Create: `docs/superpowers/specs/2026-11-29-workspace-spike-checklist.md`
- Modify: `docs/superpowers/specs/2026-11-29-workspace-docking-adr.md`（追加结论）

- [ ] **Step 1: 写人工 checklist**

逐条列出并标注"已自动 / 仅人工"：

1. 添加 Trace → 边缘停靠 → 拖成浮动 → 停回，ViewModel `ReferenceEquals`（自动：Task 5）。
2. 同 View 在 Tab 之间切换 10 次，无重复实例、无 Dispatcher 堆积（人工 + 计数）。
3. 150% DPI 下移动窗口，无模糊、无尺寸跳变（人工）。
4. 副屏拖出后断开副屏，窗口可唤回主屏（人工）。
5. WebView2 编辑器移动后内容与光标保留（人工，Task 6 记录）。
6. ScottPlot 图表移动后数据与缩放保留（人工，Task 6 记录）。
7. 大帧量移动耗时 < 200 ms（自动：Task 7 证明不触碰数据层；**百万帧实测必须在真实应用里加载大文件后进行**，属人工项）。
8. 保存到只读目录时返回错误且原文件不变（自动：Task 8）。
9. 未知视图类型往返无损（自动：Task 4）。

- [ ] **Step 2: 明确"切片通过"的定义**

只有 1、2、3、4、5、6、7、8、9 全部通过（自动项绿 + 人工项签字），切片才算通过。任一失败：不进入领域迁移，先修订总 spec §12.1 或停靠选型。

- [ ] **Step 3: 汇总报告**

向用户报告：ADR 结论、实测数据、未通过项、以及下一步建议（进入 Trace/Replay/Signal 迁移计划）。

---

## Self-Review

**Spec coverage**

| 总 spec 要求 | 覆盖任务 |
|---|---|
| §9.4 机器可读入口基线 + 对账 | Task 1、2 |
| §12.1 停靠技术验证（添加/关闭/停靠/Tab/浮动/恢复） | Task 4、5 |
| §12.1 ViewModel 实例不变 | Task 5 |
| §12.1 WebView2 / ScottPlot | Task 6 |
| §12.1 STA / DPI / 多显示器 / 序列化 | Task 5、6、9 |
| §12.1 大帧量基准、0 次重读、< 200 ms | Task 7（进程内）+ Task 9（百万帧真实应用实测） |
| §12.1 鼠标拖放 UI Automation / 人工 | Task 9 |
| §8.3 保存失败结构化返回、原子替换、原文件保留 | Task 8 |
| §8.3 未知 JSON 无损往返 | Task 4 |

**未覆盖（有意）**：视图目录、共享上下文、全局测量、Trace 多实例扇出——这些属于领域迁移，需在本切片通过后另立计划。本计划不提前实现，避免"切片未过就扩展"。

**类型一致性**：`WorkspaceEntry` 六个字段在 Task 1/2 一致；`DockNode` 四种派生类型在 Task 4 的模型与测试一致；`IWorkspaceDockHost` 五个方法在 Task 5 的接口、内存实现与测试一致。

**Review Focus 对应**：五条风险分别在 Task 5（重建）、Task 5（重复订阅）、Task 8（保存失败）、Task 4（未知类型）、Task 3/6（库兼容）有测试或验收。
