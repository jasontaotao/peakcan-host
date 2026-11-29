# 台架面板仪表控件二期 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 让台架面板的趋势卡支持多信号叠加与缩放/游标读数，仪表支持三套配色方案，控制卡支持图形化拖拽设值（带解锁防护）。

**Architecture:** 按 ④→③→②→① 顺序实现，风险递增。④ 改数据模型（一卡一信号一缓冲 → 一卡 N 信号 N 缓冲），③ 在其上加纯鼠标驱动的缩放与游标，② 用独立资源字典 + `DynamicResource` 换色，① 新增独立的可编辑控件（只读控件一行不改）。每个阶段结束都是可用状态。

**Tech Stack:** .NET 10 / WPF / CommunityToolkit.Mvvm / xUnit + FluentAssertions / System.Text.Json

**Spec:** `docs/superpowers/specs/2026-11-29-bench-instrument-phase2-design.md`（下称 spec）

## Global Constraints

- `TreatWarningsAsErrors=true`、`AnalysisMode=Recommended`：**0 error / 0 warning** 才算过。
- **绝不跑全量测试**。只用 `--filter "FullyQualifiedName~Bench"` 或更窄的过滤。
- **不改 `peakcan-hil-core`**。
- **commit 只在用户明确要求时做**；本计划的每个 Task 末尾的 commit 步骤，在用户未授权时跳过并在报告里说明。
- 颜色一律走 `Themes/` 下的令牌或调色板资源，**不得在 XAML 里写裸 hex 或命名色**（`NoRawColorGuardTests` 会扫 `Views/Bench/BenchPanelView.xaml`）。
- 中文注释用于用户面向/业务逻辑；技术 API 用英文。
- **禁止像素比对**：颜色断言用 `FindResource` 取令牌比较引用。
- **反向验证是验收标准**：每个「守卫型」测试（防止功能回退的测试）必须验证「去掉实现 → 测试变红」。

## Review Focus

这五类输入/场景 spec 有提及但最容易被实现者漏掉，每条都在对应 Task 里有测试：

1. **叠加信号在 DBC 热重载后消失** —— 用户期望卡片保留、主信号曲线继续画、只在卡头说明缺了哪个信号，而不是整卡失配或崩掉。（Task 6）
2. **拖拽解锁后卡片被删 / 窗口失活 / 切走选中** —— 用户期望自动锁回且不再改值，而不是捕获泄漏后鼠标一动就改值。（Task 15）
3. **4 条线在图例区（188×56）放不下** —— 用户期望看到可读的降级布局，而不是文本重叠成一团。（Task 7）
4. **旧版程序打开新版布局文件后随便改个值** —— 用户期望升级回来配置还在，而不是发现整个面板被清空。（Task 3）
5. **缩放后窗口落在没有数据的区间** —— 用户期望看到左侧留白（能看出「这里没数据」），而不是一片空白且无法判断是没数据还是坏了。（Task 9）

---

## Phase 0：先落文档修订

### Task 1: 把 spec §11 的修订应用到既有两份 spec

**Files:**
- Modify: `docs/superpowers/specs/2026-11-28-bench-instrument-controls-design.md`
- Modify: `docs/superpowers/specs/2026-11-27-bench-panel-design.md`

**Interfaces:**
- Consumes: 无
- Produces: 三份 spec 内容一致，后续 Task 的实现在文档层面有权威依据。

- [ ] **Step 1: 改一期 spec 的四处**

在 `2026-11-28-bench-instrument-controls-design.md` 里：

① §1「非目标」中：
```
- 不实现仪表主题切换、趋势曲线的时间轴缩放/平移、多信号叠加。
- 不为控制卡提供图形控件：控制卡必须保留可写值控件。
```
改为：
```
- 仪表主题切换、趋势曲线的时间轴缩放/平移、多信号叠加、控制卡图形形态：见 `2026-11-29-bench-instrument-phase2-design.md`。
```

② §3.1 里 `IsWritable` / `IsGraphical` 两段代码块后面追加一行：
```
> **phase2 修订**：这两个谓词与 `IsCompatible` 已合并为 `IsAllowedFor(role, kind)`；
> `Gauge`/`Bar` 对两种角色都允许。见 phase2 spec §7.3。
```

③ §4.2「只读约束」段落末尾追加：
```
> **phase2 修订**：本约束只针对 `BenchGauge`/`BenchBar`/`BenchTrendPlot` 三个只读控件。
> 控制卡的可编辑形态是独立控件（`BenchEditableGauge`/`BenchEditableBar`），见 phase2 spec §7.1。
```

④ §9.2 标题下第一句「趋势数据不每拍复制」之后追加：
```
> **phase2 修订**：本节的「零分配」准确范围是**样本拷贝与缓冲管理**。
> 几何构建（每段 `StreamGeometry`、`Pen`、`List`）一期即每帧分配，phase2 不改变该口径。
```

⑤ §13「后续」四项，每项末尾追加「（见 `2026-11-29-bench-instrument-phase2-design.md`）」。

- [ ] **Step 2: 改 2026-11-27 spec 的两处**

① §2 非目标里的「仪表主题、趋势缩放（一期不做）」改为「见 `2026-11-29-bench-instrument-phase2-design.md`」。

② §15 决策记录表末尾追加一行：
```
| D13 | 布局 schema | v2 → phase2 升 v3，新增 `overlaySignals` / `paletteName` / `trendWindowMs`；v2 文件可直接读取 |
```

- [ ] **Step 3: 确认没有改坏格式**

Run:
```bash
cd /d/claude_proj2/peakcan-host && git diff --stat docs/superpowers/specs/
```
Expected: 两个文件各有几行改动，无大段删除。

- [ ] **Step 4: Commit**

```bash
git add docs/superpowers/specs/2026-11-28-bench-instrument-controls-design.md docs/superpowers/specs/2026-11-27-bench-panel-design.md
git commit -m "docs(bench): apply phase 2 revisions to phase 1 specs"
```

---

## Phase ④：多信号叠加

### Task 2: 布局模型加叠加字段

**Files:**
- Modify: `src/PeakCan.Host.App/Models/Bench/BenchPanelLayout.cs`
- Modify: `src/PeakCan.Host.App/Services/Bench/BenchPanelStore.cs`（只加 DTO 字段，不升版本）
- Test: `tests/PeakCan.Host.App.Tests/Models/Bench/BenchPanelLayoutTests.cs`

**Interfaces:**
- Consumes: 无
- Produces:
  - `BenchPanelCard(Role, MessageName, SignalName, OriginalMessageId, ControlKind = null, OverlaySignals = null)` — `IReadOnlyList<string>?`
  - `BenchPanelLayout(PeriodMs, Cards, MuxBranches, StoppedGroups, CollapsedGroups, PaletteName = null, TrendWindowMs = null)` — `string?` / `long?`

- [ ] **Step 1: 写失败测试**

在 `BenchPanelLayoutTests.cs` 末尾追加：

```csharp
[Fact]
public void Card_Carries_Overlay_Signals()
{
    var card = new BenchPanelCard(
        BenchCardRole.Mon, "BMS_Status", "SOC", 0x3A1u,
        BenchControlKind.Trend, new[] { "Fault", "Temp" });

    card.OverlaySignals.Should().Equal("Fault", "Temp");
}

[Fact]
public void Card_Overlay_Defaults_To_Null_For_Single_Signal()
{
    var card = new BenchPanelCard(BenchCardRole.Mon, "BMS_Status", "SOC", 0x3A1u);

    card.OverlaySignals.Should().BeNull("v2 文件读进来天然是单信号");
}

[Fact]
public void Layout_Carries_Palette_And_Window()
{
    var layout = new BenchPanelLayout(
        100, Array.Empty<BenchPanelCard>(), new Dictionary<string, ushort>(),
        Array.Empty<string>(), Array.Empty<string>(),
        PaletteName: "InstrumentSoft", TrendWindowMs: 60_000);

    layout.PaletteName.Should().Be("InstrumentSoft");
    layout.TrendWindowMs.Should().Be(60_000);
}
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchPanelLayoutTests" 2>&1 | tail -20
```
Expected: 编译失败，`BenchPanelCard 不包含 OverlaySignals 的定义`、`PaletteName`。

- [ ] **Step 3: 改模型**

`BenchPanelLayout.cs` 里把 `BenchPanelCard` 改为：

```csharp
public sealed record BenchPanelCard(
    BenchCardRole Role,
    string MessageName,
    string SignalName,
    uint OriginalMessageId,
    BenchControlKind? ControlKind = null,
    IReadOnlyList<string>? OverlaySignals = null);
```

`BenchPanelLayout` 改为：

```csharp
public sealed record BenchPanelLayout(
    int PeriodMs,
    IReadOnlyList<BenchPanelCard> Cards,
    IReadOnlyDictionary<string, ushort> MuxBranches,
    IReadOnlyList<string> StoppedGroups,
    IReadOnlyList<string> CollapsedGroups,
    string? PaletteName = null,
    long? TrendWindowMs = null);
```

`Empty` 不需要改（可选参数有默认值）。

- [ ] **Step 4: 跑测试确认通过**

Run: 同 Step 2。
Expected: PASS，3 个新测试全绿。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Models/Bench/BenchPanelLayout.cs tests/PeakCan.Host.App.Tests/Models/Bench/BenchPanelLayoutTests.cs
git commit -m "feat(bench): add overlay signals and palette fields to layout model"
```

---

### Task 3: Store 升 v3 + 保存前备份更高版本文件

**Files:**
- Modify: `src/PeakCan.Host.App/Services/Bench/BenchPanelStore.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Bench/BenchPanelStoreTests.cs`

**Interfaces:**
- Consumes: Task 2 的新字段
- Produces: `CurrentVersion = 3`；`Save` 在覆盖更高版本文件前写 `<path>.v<N>.bak`

- [ ] **Step 1: 改两条现有版本测试（它们用 v3 表示「未知版本」，升版后必然失效）**

`BenchPanelStoreTests.cs:89` `Unknown_Version_Is_Reset_Not_Thrown`：把 `"version":3` 改为 `"version":4`，注释改为「schema v3 起被支持，此用例用 v4 表达未知版本」。

`BenchPanelStoreTests.cs:305` `Unsupported_Version_Resets`：同样 `"version": 3` → `"version": 4`。

- [ ] **Step 2: 写失败测试**

在 `BenchPanelStoreTests.cs` 末尾追加：

```csharp
[Fact]
public void V2_File_Loads_Without_Reset_And_Has_No_Overlay()
{
    var (store, path) = NewIsolatedStore();
    File.WriteAllText(path, """
        { "version": 2, "periodMs": 100, "cards": [
            { "role": "mon", "messageName": "BMS_Status", "signalName": "SOC",
              "originalMessageId": 929, "controlKind": "Trend" } ] }
        """);

    var layout = store.Load();

    store.WasReset.Should().BeFalse("v2 仍在支持区间内");
    layout.Cards.Should().ContainSingle();
    layout.Cards[0].OverlaySignals.Should().BeNull();
    layout.PaletteName.Should().BeNull();
    layout.TrendWindowMs.Should().BeNull();
}

[Fact]
public void V3_Roundtrip_Preserves_Overlay_And_Palette()
{
    var (store, path) = NewIsolatedStore();
    store.Save(new BenchPanelLayout(
        PeriodMs: 100,
        Cards: new[]
        {
            new BenchPanelCard(BenchCardRole.Mon, "BMS_Status", "SOC", 0x3A1u,
                BenchControlKind.Trend, new[] { "Fault" }),
        },
        MuxBranches: new Dictionary<string, ushort>(),
        StoppedGroups: Array.Empty<string>(),
        CollapsedGroups: Array.Empty<string>(),
        PaletteName: "InstrumentSoft",
        TrendWindowMs: 60_000));

    var loaded = NewStore("bench-panel.json").Load();

    loaded.Cards[0].OverlaySignals.Should().Equal("Fault");
    loaded.PaletteName.Should().Be("InstrumentSoft");
    loaded.TrendWindowMs.Should().Be(60_000);
}

[Fact]
public void Save_Backs_Up_File_With_Higher_Version_Before_Overwriting()
{
    // 用 version 99 模拟「比本程序更新的文件」，避免为测试伪造一个旧版程序。
    var (store, path) = NewIsolatedStore();
    const string newer = """
        { "version": 99, "periodMs": 100, "cards": [
            { "role": "mon", "messageName": "BMS_Status", "signalName": "SOC",
              "originalMessageId": 929 } ] }
        """;
    File.WriteAllText(path, newer);

    store.Save(BenchPanelLayout.Empty);

    var backup = path + ".v99.bak";
    File.Exists(backup).Should().BeTrue("更高版本的文件必须先备份，否则用户升级回来配置全丢");
    File.ReadAllText(backup).Should().Be(newer, "备份必须是原始内容的逐字副本");
}
```

> `NewIsolatedStore()` 与 `NewStore(name)` 是 `BenchPanelStoreTests` 已有的私有辅助方法（`NewIsolatedStore` 返回 `(store, path)`，`NewStore` 按文件名建 store）。如果签名不符，按现有文件里的实际签名调整调用。

- [ ] **Step 3: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchPanelStoreTests" 2>&1 | tail -25
```
Expected: `V2_File_Loads...` 与 `V3_Roundtrip...` 因 `CurrentVersion` 仍是 2 而失败（v3 被拒）；`Save_Backs_Up...` 因 `.bak` 不存在而失败。

- [ ] **Step 4: 实现**

`BenchPanelStore.cs`：

① `CurrentVersion` 2 → 3。

② `Load` 里解析卡的 lambda 增加叠加字段：

```csharp
.Select(c => new BenchPanelCard(
    c.Role, c.MessageName, c.SignalName, c.OriginalMessageId,
    ParseControlKind(c, unrecognized),
    c.OverlaySignals is { Count: > 0 } o ? o.ToArray() : null))
```

③ `Load` 返回的 `BenchPanelLayout` 增加两个字段：

```csharp
return new BenchPanelLayout(
    PeriodMs: NormalizePeriodMs(file.PeriodMs),
    Cards: cards,
    MuxBranches: file.MuxBranches ?? new Dictionary<string, ushort>(),
    StoppedGroups: (file.StoppedGroups ?? new List<string>()).ToArray(),
    CollapsedGroups: (file.CollapsedGroups ?? new List<string>()).ToArray(),
    PaletteName: string.IsNullOrWhiteSpace(file.PaletteName) ? null : file.PaletteName,
    TrendWindowMs: file.TrendWindowMs);
```

④ `Save` 开头调用备份，并在 `LayoutFile`/`CardFile` 写出新字段：

```csharp
public void Save(BenchPanelLayout layout)
{
    ArgumentNullException.ThrowIfNull(layout);
    var tmp = _path + ".tmp";
    try
    {
        BackupIfNewerOnDisk();
        var file = new LayoutFile
        {
            Version = CurrentVersion,
            PeriodMs = NormalizePeriodMs(layout.PeriodMs),
            Cards = layout.Cards.Select(c => new CardFile
            {
                Role = c.Role,
                MessageName = c.MessageName,
                SignalName = c.SignalName,
                OriginalMessageId = c.OriginalMessageId,
                ControlKind = c.ControlKind?.ToString(),
                OverlaySignals = c.OverlaySignals?.ToList(),
            }).ToList(),
            MuxBranches = new Dictionary<string, ushort>(layout.MuxBranches),
            StoppedGroups = layout.StoppedGroups.ToList(),
            CollapsedGroups = layout.CollapsedGroups.ToList(),
            PaletteName = layout.PaletteName,
            TrendWindowMs = layout.TrendWindowMs,
        };
        File.WriteAllText(tmp, JsonSerializer.Serialize(file, JsonOpts));
        File.Move(tmp, _path, overwrite: true);
    }
    catch (Exception ex)
    {
        LogSaveFailed(_logger, ex, _path);
        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* best effort */ }
    }
}

/// <summary>
/// 磁盘上的文件版本高于本程序时，先原样备份再覆盖。
/// 否则旧版程序读到新版文件会 Load 成空布局，随后任意一次保存就把新版配置永久覆盖。
/// 备份失败不阻断保存（保存本身更重要），但要记日志。
/// </summary>
private void BackupIfNewerOnDisk()
{
    if (!File.Exists(_path)) return;
    try
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(_path));
        if (!doc.RootElement.TryGetProperty("version", out var v) || !v.TryGetInt32(out var ver)) return;
        if (ver <= CurrentVersion) return;

        var backup = $"{_path}.v{ver}.bak";
        File.Copy(_path, backup, overwrite: true);
        LogBackedUpNewerFile(_logger, _path, backup, ver);
    }
    catch (JsonException)
    {
        // 损坏文件由 Load 负责重置；保存不该因备份读不出来而失败。
    }
}

[LoggerMessage(Level = LogLevel.Warning,
    Message = "Bench panel layout on disk is newer than this build; backed up to {Backup} before overwriting ({Path}, version {Version})")]
private static partial void LogBackedUpNewerFile(
    ILogger logger, string path, string backup, int version);
```

⑤ DTO 加字段：

```csharp
// CardFile
[JsonPropertyName("overlaySignals")] public List<string>? OverlaySignals { get; set; }

// LayoutFile
[JsonPropertyName("paletteName")] public string? PaletteName { get; set; }
[JsonPropertyName("trendWindowMs")] public long? TrendWindowMs { get; set; }
```

- [ ] **Step 5: 跑测试确认通过**

Run: 同 Step 3。
Expected: PASS（含两条改过的版本测试）。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Services/Bench/BenchPanelStore.cs tests/PeakCan.Host.App.Tests/Services/Bench/BenchPanelStoreTests.cs
git commit -m "feat(bench): bump layout schema to v3 with save-time backup of newer files"
```

---

### Task 4: 卡片多缓冲模型

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Bench/BenchCardViewModel.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchCardViewModelTests.cs`

**Interfaces:**
- Consumes: `BenchTrendBuffer`（已有）
- Produces:
  - `IReadOnlyList<BenchTrendBuffer> TrendBuffers { get; }`
  - `IReadOnlyList<string> TrendSignalNames { get; }`
  - `int TrendLineCount => TrendBuffers.Count`
  - `internal void SetOverlaySignals(IReadOnlyList<string> overlayNames)`
  - 保留 `BenchTrendBuffer TrendBuffer => TrendBuffers[0]`（一期兼容，供既有 XAML 与测试）

- [ ] **Step 1: 写失败测试**

在 `BenchCardViewModelTests.cs` 末尾追加：

```csharp
[Fact]
public void Single_Signal_Card_Has_One_Buffer()
{
    var card = NewCard(BenchCardRole.Mon);

    card.TrendLineCount.Should().Be(1);
    card.TrendSignalNames.Should().Equal("SOC");
    card.TrendBuffer.Should().BeSameAs(card.TrendBuffers[0], "一期单信号路径必须仍然成立");
}

[Fact]
public void Set_Overlay_Signals_Adds_Buffers_And_Keeps_Card_Identity()
{
    var card = NewCard(BenchCardRole.Mon);
    var before = card.Value;

    card.SetOverlaySignals(new[] { "Fault", "Temp" });

    card.TrendLineCount.Should().Be(3);
    card.TrendSignalNames.Should().Equal("SOC", "Fault", "Temp");
    card.Value.Should().Be(before, "改叠加信号不得动设值");
    card.TrendBuffer.Should().BeSameAs(card.TrendBuffers[0], "主信号仍是第 0 条线");
}

[Fact]
public void Set_Overlay_Signals_Clears_History_Of_All_Lines()
{
    var card = NewCard(BenchCardRole.Mon);
    card.SetOverlaySignals(new[] { "Fault" });
    card.TrendBuffers[0].Append(1000, 1, true);
    card.TrendBuffers[1].Append(1000, 2, true);

    card.SetOverlaySignals(new[] { "Temp" });

    card.TrendBuffers[0].Count.Should().Be(0, "值域可能变，旧样本不可比");
    card.TrendBuffers[1].Count.Should().Be(0);
}

[Fact]
public void Set_Overlay_Signals_To_Empty_Returns_To_Single_Line()
{
    var card = NewCard(BenchCardRole.Mon);
    card.SetOverlaySignals(new[] { "Fault" });

    card.SetOverlaySignals(Array.Empty<string>());

    card.TrendLineCount.Should().Be(1);
    card.TrendSignalNames.Should().Equal("SOC");
}
```

> `NewCard(role)` 是测试类已有的辅助方法；若不存在，用 `BenchPanelHarness` 的 `AddMonitorCard()` 并取 `Vm.Groups[0].Cards[0]`。

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchCardViewModelTests" 2>&1 | tail -20
```
Expected: 编译失败，`TrendLineCount` / `SetOverlaySignals` 未定义。

- [ ] **Step 3: 实现**

`BenchCardViewModel.cs`：

① 构造函数里把 `TrendBuffer = new BenchTrendBuffer();` 改为：

```csharp
TrendBuffers = new[] { new BenchTrendBuffer() };
TrendSignalNames = new[] { signalName };
```

② 属性区替换原有的 `TrendBuffer`：

```csharp
/// <summary>趋势曲线缓冲。引用恒定；视图绑 <see cref="TrendRevision"/> 触发重绘。</summary>
public BenchTrendBuffer TrendBuffer => TrendBuffers[0];

/// <summary>每条线的缓冲，主信号在 [0]。构造期定死，运行期只 Append/Clear，不增删。</summary>
public IReadOnlyList<BenchTrendBuffer> TrendBuffers { get; private set; }

/// <summary>与 <see cref="TrendBuffers"/> 同序的信号名。</summary>
public IReadOnlyList<string> TrendSignalNames { get; private set; }

public int TrendLineCount => TrendBuffers.Count;

/// <summary>
/// 一次性替换叠加信号与配套缓冲。卡片实例、身份、设值、武装、反馈全部不变。
/// 只在 UI 线程调用；调用方负责先校验信号存在于同报文内。
/// </summary>
internal void SetOverlaySignals(IReadOnlyList<string> overlayNames)
{
    var names = new List<string>(1 + overlayNames.Count) { SignalName };
    names.AddRange(overlayNames);

    // 引用整体替换，不在旧数组上增删：控件按索引遍历，零查表。
    TrendSignalNames = names.ToArray();
    TrendBuffers = names.Select(_ => new BenchTrendBuffer()).ToArray();
    OnPropertyChanged(nameof(TrendBuffers));
    OnPropertyChanged(nameof(TrendSignalNames));
    OnPropertyChanged(nameof(TrendLineCount));
    OnPropertyChanged(nameof(TrendBuffer));
    OnPropertyChanged(nameof(TrendRevision));
    OnPropertyChanged(nameof(GraphicalToolTip));
}
```

③ `TrendRevision` 改为取第 0 条线的版本（控件仍按整体刷新）：

```csharp
public int TrendRevision => TrendBuffers[0].Revision;
```

④ `ClearTrend` 清全部：

```csharp
public void ClearTrend()
{
    foreach (var buffer in TrendBuffers) buffer.Clear();
    _trendLastValidAtMs = null;
    TrendLastValidAgeMs = null;
    OnPropertyChanged(nameof(TrendRevision));
    OnPropertyChanged(nameof(TrendLastValidAgeMs));
    OnPropertyChanged(nameof(GraphicalToolTip));
}
```

- [ ] **Step 4: 跑测试确认通过**

Run: 同 Step 2。
Expected: PASS（4 个新测试）。

- [ ] **Step 5: 跑一遍 bench 定向测试确认没打破既有**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Bench" 2>&1 | tail -15
```
Expected: 全绿。若有红，逐条看是不是 `TrendBuffers` 改动引起的，修到绿。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/Bench/BenchCardViewModel.cs tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchCardViewModelTests.cs
git commit -m "feat(bench): card holds one trend buffer per signal"
```

---

### Task 5: 采样改为逐信号独立判定

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs`（`RefreshFeedback` 与 `SampleTrend` 一族）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelViewModelCycleTests.cs`

**Interfaces:**
- Consumes: Task 4 的 `TrendBuffers` / `TrendSignalNames`
- Produces: 私有 `FrameContext` 记录与 `ResolveLine`；三条提前返回路径走 `SampleTrendsGap`

- [ ] **Step 1: 写失败测试**

在 `BenchPanelViewModelCycleTests.cs` 末尾追加：

```csharp
[Fact]
public void Overlay_Line_Samples_When_Main_Signal_Branch_Is_Inactive()
{
    // MuxMessage：Mode 是 muxor（分支 1 激活 MuxA，分支 3 激活 MuxB）。
    // 主信号选 MuxA（分支 1），叠加信号选 MuxB（分支 3）——同一时刻只有一条能解码。
    using var h = new BenchPanelHarness();
    var card = h.AddTrendCardWithOverlay("MuxA", "MuxB");
    h.PushMuxBaseline(mode: 1);   // 分支 1：MuxA 有效，MuxB 未激活

    h.Vm.RefreshFeedback();

    card.TrendBuffers[0].Count.Should().Be(1);
    card.TrendBuffers[1].Count.Should().Be(1, "叠加线必须也采样，哪怕它写的是缺口");
    // 主信号（MuxA）在该分支有效；叠加线（MuxB）未激活 → 缺口。
    var main = ReadLast(card.TrendBuffers[0]);
    var overlay = ReadLast(card.TrendBuffers[1]);
    main.HasValue.Should().BeTrue("MuxA 属于激活分支");
    overlay.HasValue.Should().BeFalse("MuxB 未激活，必须记缺口而不是沿用主信号的状态");
}

[Fact]
public void Overlay_Line_Samples_When_Main_Signal_Is_Undecodable()
{
    // 主信号位越界（不可解码），叠加信号正常：主信号写缺口，叠加线照常采样。
    using var h = new BenchPanelHarness();
    var card = h.AddTrendCardWithOverlay("SOC", "Fault");
    h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });
    card.TrendBuffers[0].Clear();
    card.TrendBuffers[1].Clear();

    // 把主信号改成越界（StartBit 超出 8 字节）再重载。
    h.ReloadDbcWithSignalShift("SOC", startBit: 64);
    h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });
    h.Vm.RefreshFeedback();

    ReadLast(card.TrendBuffers[0]).HasValue.Should().BeFalse("越界的主信号必须记缺口");
    ReadLast(card.TrendBuffers[1]).HasValue.Should().BeTrue("叠加信号不受主信号越界影响");
}

[Fact]
public void Stale_Frame_Makes_All_Lines_Gap()
{
    using var h = new BenchPanelHarness();
    var card = h.AddTrendCardWithOverlay("SOC", "Fault");
    h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });
    h.Vm.RefreshFeedback();
    card.TrendBuffers[0].Clear();
    card.TrendBuffers[1].Clear();

    h.Advance(10_000);   // 远超停更阈值
    h.Vm.RefreshFeedback();

    ReadLast(card.TrendBuffers[0]).HasValue.Should().BeFalse("停更时全部线都不可信");
    ReadLast(card.TrendBuffers[1]).HasValue.Should().BeFalse();
}
```

同时在该测试类里加两个私有辅助（若 `BenchPanelHarness` 已有等价方法则复用）：

```csharp
private static BenchTrendSample ReadLast(BenchTrendBuffer buffer)
{
    var span = new BenchTrendSample[buffer.Count];
    buffer.CopyTo(span);
    return span[^1];
}
```

> `AddTrendCardWithOverlay(main, overlay)`、`PushMuxBaseline(mode)`、`ReloadDbcWithSignalShift(name, startBit)` 需要在 `BenchPanelHarness` 里新增（`BenchPanelHarness.cs` 属测试基础设施，本 Task 一并改）。实现要点：
> - `AddTrendCardWithOverlay`：用 `Doc(...)` 造含两信号的报文，`Vm.AddSignals` 加主信号（Mon），再 `card.SetOverlaySignals(new[]{ overlay })`。
> - `PushMuxBaseline`：按 `MuxMessage()` 编码一帧（Mode=mode，MuxA/MuxB 给非零值）推给 hub。
> - `ReloadDbcWithSignalShift`：用同报文、同信号名但改 `StartBit` 的 DBC 调 `Vm.HandleDbcLoaded`。

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchPanelViewModelCycleTests" 2>&1 | tail -25
```
Expected: 编译失败（辅助方法不存在）；补齐辅助后 `Overlay_Line_Samples_When_Main_Signal_Is_Undecodable` 会失败——现有实现里主信号 `continue` 后不会给叠加线采样。

- [ ] **Step 3: 实现**

`BenchPanelViewModel.cs` 里替换采样部分。

新增私有记录与两个方法：

```csharp
/// <summary>一帧的组级上下文：一次算好，传给该组所有趋势卡，避免重读 hub 拿到下一帧。</summary>
private readonly record struct FrameContext(
    ReadOnlyMemory<byte> Data, int MuxRaw, bool Stale, long NowMs);

/// <summary>
/// 组有快照时的采样。每条线走完全相同的判定链，主信号的状态不传染给叠加线。
/// </summary>
private static void SampleTrendWithFrame(BenchCardViewModel card, in FrameContext ctx)
{
    if (card.EffectiveControlKind != BenchControlKind.Trend) return;

    for (var i = 0; i < card.TrendBuffers.Count; i++)
    {
        var (drawable, value) = ResolveLine(card, i, ctx);
        card.TrendBuffers[i].Append(ctx.NowMs, drawable ? value : double.NaN, drawable);
    }
    var (mainDrawable, _) = ResolveLine(card, 0, ctx);
    card.NoteTrendSample(mainDrawable, ctx.NowMs);
    card.NotifyTrendRevision();
}

/// <summary>单条线的可绘制性与值。失配 / 分支未激活 / 位越界 / 停更 / 非有限值一律缺口。</summary>
private static (bool Drawable, double Value) ResolveLine(
    BenchCardViewModel card, int index, in FrameContext ctx)
{
    var signal = card.TrendSignals[index];
    if (signal is null) return (false, 0);
    if (signal.IsMultiplexed && signal.MultiplexValue != ctx.MuxRaw) return (false, 0);
    if (!BenchCyclicScheduler.CanDecode(signal, ctx.Data.Span)) return (false, 0);
    if (ctx.Stale) return (false, 0);
    var decoded = SignalDecoder.Decode(ctx.Data.Span, signal);
    return double.IsFinite(decoded) ? (true, decoded) : (false, 0);
}

/// <summary>没有快照时（无 DBC / 无通道 / 快照缺失）：全部线统一写缺口。</summary>
private static void SampleTrendsGap(
    IEnumerable<BenchGroupViewModel> groups, long nowMs)
{
    foreach (var group in groups)
        foreach (var card in group.Cards)
        {
            if (card.EffectiveControlKind != BenchControlKind.Trend) continue;
            foreach (var buffer in card.TrendBuffers) buffer.Append(nowMs, double.NaN, false);
            card.NoteTrendSample(false, nowMs);
            card.NotifyTrendRevision();
        }
}
```

`RefreshFeedback` 改为：

```csharp
public void RefreshFeedback()
{
    var nowMs = _now();
    UpdateLastSendAgeText();

    var doc = _dbc.Current;
    if (doc is null)
    {
        SampleTrendsGap(Groups, nowMs);
        return;
    }

    var channel = _sendService.ActiveChannel?.Id;
    if (channel is null)
    {
        foreach (var group in Groups)
            foreach (var card in group.Cards) card.MarkStale();
        SampleTrendsGap(Groups, nowMs);
        return;
    }

    foreach (var group in Groups)
    {
        var key = BenchCyclicScheduler.FrameKeyOf(group.Message, channel.Value);
        if (!_hub.TryRead(key, out var snap))
        {
            foreach (var card in group.Cards) card.MarkStale();
            SampleTrendsGap(new[] { group }, nowMs);
            continue;
        }

        var span = snap.Data.Span;
        var muxRaw = -1;
        if (group.HasMux && group.Message.MultiplexorSignalIndex is { } idx
            && idx < group.Message.Signals.Count)
        {
            var muxor = group.Message.Signals[idx];
            if (BenchCyclicScheduler.CanDecode(muxor, span))
                muxRaw = (int)SignalDecoder.DecodeRaw(span, muxor);
        }

        var ageMs = nowMs - snap.ReceivedAtTickCount64;
        var cycle = group.Message.GenMsgCycleTimeMs ?? 1000u;
        var stale = ageMs > Math.Max(3L * cycle, 150L);
        var ctx = new FrameContext(snap.Data, muxRaw, stale, nowMs);

        foreach (var card in group.Cards)
        {
            var signal = card.Signal;
            var active = signal is not { IsMultiplexed: true } || signal.MultiplexValue == muxRaw;
            card.SetBranchActive(active);

            if (!active || signal is null)
            {
                card.MarkStale();
            }
            else if (!BenchCyclicScheduler.CanDecode(signal, span))
            {
                card.MarkUndecodable();
            }
            else
            {
                var decoded = SignalDecoder.Decode(span, signal);
                card.ApplyFeedback(decoded, ageMs, stale);
            }

            // 采样与反馈判定解耦：卡片反馈只跟主信号走，趋势线各自独立判定。
            SampleTrendWithFrame(card, ctx);
        }
    }
}
```

删除旧的 `SampleTrends` / `SampleTrendsForGroup` / `SampleTrend` 三个方法。

**注意**：`card.TrendSignals` 是 Task 6 才加的解码定义列表。本 Task 先用 `TrendSignalNames` + 从组报文按名查找：

```csharp
// BenchCardViewModel 增加（本 Task 一并加）
private IReadOnlyList<Signal?> _trendSignals = Array.Empty<Signal?>();
internal IReadOnlyList<Signal?> TrendSignals => _trendSignals;
```

构造时初始化为 `new[] { signal }`；`SetOverlaySignals` 里置 null 占位；`Rebind` 与 Task 6 的重绑逻辑负责填实际定义。

- [ ] **Step 4: 跑测试确认通过**

Run: 同 Step 2。
Expected: PASS。

- [ ] **Step 5: 跑 bench 定向测试**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Bench" 2>&1 | tail -15
```
Expected: 全绿。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs src/PeakCan.Host.App/ViewModels/Bench/BenchCardViewModel.cs tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelViewModelCycleTests.cs tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelHarness.cs
git commit -m "feat(bench): sample each trend line independently instead of inheriting the main signal's state"
```

---

### Task 6: 槽位协议五条路径

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelFinalFixTests.cs`

**Interfaces:**
- Consumes: Task 2 的 `OverlaySignals`、Task 4 的 `SetOverlaySignals`、Task 5 的 `TrendSignals`
- Produces: 叠加配置在保存/重载/删除后都不丢；DBC 重载能处理叠加信号的三种失效

- [ ] **Step 1: 写失败测试**

在 `BenchPanelFinalFixTests.cs` 末尾追加：

```csharp
[Fact]
public void CaptureLayout_Keeps_Overlay_Signals_Across_Save()
{
    using var h = new BenchPanelHarness();
    var card = h.AddMonitorCard(BenchControlKind.Trend);
    card.SetOverlaySignals(new[] { "Fault" });

    h.Vm.SaveLayout();   // 任意一次保存

    var saved = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, h.LayoutPath).Load();
    saved.Cards.Single().OverlaySignals.Should().Equal("Fault",
        "CaptureLayout 只传 5 个字段会把叠加配置抹掉");
}

[Fact]
public void Overlay_Signal_Missing_After_Reload_Degrades_To_Single_Line()
{
    using var h = new BenchPanelHarness();
    var card = h.AddMonitorCard(BenchControlKind.Trend);
    card.SetOverlaySignals(new[] { "Fault" });
    card.TrendLineCount.Should().Be(2, "前置条件");

    // 重载一个只剩 SOC 的 DBC。
    h.SetDbc(BenchPanelHarness.Doc(new[]
    {
        (0x3A1u, "BMS_Status", "SOC"),
    }));
    h.Vm.HandleDbcLoaded(h.Dbc.Current!);

    card.TrendLineCount.Should().Be(2, "槽位不删，保留名字以便信号恢复后复位");
    card.TrendSignals[1].Should().BeNull("Fault 已不在 DBC 中，该线写缺口");
    h.Vm.RefreshFeedback();
    var span = new BenchTrendSample[card.TrendBuffers[1].Count];
    card.TrendBuffers[1].CopyTo(span);
    span[^1].HasValue.Should().BeFalse("缺失的叠加信号必须持续写缺口");
}

[Fact]
public void Remove_Card_Clears_Its_Slot()
{
    using var h = new BenchPanelHarness();
    var card = h.AddMonitorCard(BenchControlKind.Trend);
    card.SetOverlaySignals(new[] { "Fault" });

    h.Vm.Remove(card);
    h.Vm.SaveLayout();

    var saved = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, h.LayoutPath).Load();
    saved.Cards.Should().BeEmpty("删掉的卡不得因槽位残留而复活");
}
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchPanelFinalFixTests" 2>&1 | tail -25
```
Expected: `CaptureLayout_Keeps_Overlay_Signals_Across_Save` 失败（`OverlaySignals` 为 null）。

- [ ] **Step 3: 实现**

① `CaptureLayout` 带上叠加字段：

```csharp
var cards = _slots.Select(s => s.Card is { } c
    ? new BenchPanelCard(c.Role, c.MessageName, c.SignalName,
                         s.Saved.OriginalMessageId, c.UserControlKind,
                         s.Saved.OverlaySignals)
    : s.Saved).ToArray();
```

② `RebuildFromLayout` 建卡后接叠加：

```csharp
var card = new BenchCardViewModel(
    saved.Role, message.Name, saved.SignalName, signal, Tables,
    feedback: LatestFeedbackValue(message, signal, group.HasMux ? group.Branch : null),
    userControlKind: saved.ControlKind);
ApplyOverlaySignals(card, message, saved.OverlaySignals);
```

③ `MaterializeUnmatchedSlots` 同样在 `group.Cards.Add(card)` 之前调用 `ApplyOverlaySignals(card, message, slot.Saved.OverlaySignals);`。

④ 新增两个方法：

```csharp
/// <summary>
/// 按存档的叠加名解析当前报文里的信号定义，并装到卡片上。
/// 不在报文内的名字保留在槽位（写缺口），不删除——删了信号恢复后无法复位。
/// </summary>
private static void ApplyOverlaySignals(
    BenchCardViewModel card, Message message, IReadOnlyList<string>? overlayNames)
{
    if (overlayNames is not { Count: > 0 })
    {
        card.SetOverlaySignals(Array.Empty<string>());
        return;
    }
    card.SetOverlaySignals(overlayNames);
    card.ResolveTrendSignals(message);
}

// BenchCardViewModel 新增
/// <summary>按当前报文重解每条线的信号定义；名字不在报文里的线置 null（写缺口）。</summary>
internal void ResolveTrendSignals(Message message)
{
    _trendSignals = TrendSignalNames
        .Select(n => (Signal?)message.Signals.FirstOrDefault(s => s.Name == n))
        .ToArray();
}
```

⑤ `HandleDbcLoaded` 的组循环里，对每张卡在 `card.Rebind(...)` 之后加：

```csharp
card.ResolveTrendSignals(message);
// 叠加信号定义变化：只清该线，不清整卡。
if (card.TrendSignals.Any(s => s is null)) ClearMissingOverlayBuffers(card);
```

```csharp
private static void ClearMissingOverlayBuffers(BenchCardViewModel card)
{
    for (var i = 1; i < card.TrendBuffers.Count; i++)
        if (card.TrendSignals[i] is null) card.TrendBuffers[i].Clear();
}
```

⑥ `Remove(card)` 保持现状即可（`_slots.RemoveAll` 已移除槽位），但要在 `SaveLayout()` 之前——现有代码顺序已是如此，确认无需改。

- [ ] **Step 4: 跑测试确认通过**

Run: 同 Step 2。
Expected: PASS。

- [ ] **Step 5: 反向验证（必做）**

把 `CaptureLayout` 里刚加的 `s.Saved.OverlaySignals` 临时删掉，重跑 Step 2，确认 `CaptureLayout_Keeps_Overlay_Signals_Across_Save` 变红。恢复后确认绿。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/Bench/ tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelFinalFixTests.cs
git commit -m "feat(bench): keep overlay signals through save, reload and delete"
```

---

### Task 7: 趋势控件多线渲染 + 常驻图例（④ 的可交付点）

**Files:**
- Modify: `src/PeakCan.Host.App/Controls/Bench/BenchTrendPlot.cs`
- Modify: `src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml`
- Test: `tests/PeakCan.Host.App.Tests/Controls/Bench/BenchTrendPlotTests.cs`

**Interfaces:**
- Consumes: Task 4 的 `TrendBuffers` / `TrendSignalNames`
- Produces:
  - DP `Buffers`（`IReadOnlyList<BenchTrendBuffer>`）、`SignalNames`（`IReadOnlyList<string>`）
  - DP `OverlayBrush2` / `OverlayBrush3` / `OverlayBrush4`
  - `internal readonly record struct TrendLinePlan(Brush Brush, IReadOnlyList<TrendSegment> Segments, int PointCount)`
  - `internal readonly record struct TrendRenderPlan(IReadOnlyList<TrendLinePlan> Lines, IReadOnlyList<LegendRow> Legend, int TotalPointCount)`
  - `internal readonly record struct LegendRow(string Name, string Value, Brush Brush, double Top)`

- [ ] **Step 1: 先迁移既有测试到新 DP（机械替换，不算新功能）**

`BenchTrendPlotTests.cs` 里所有 `Buffer = x` 改为 `Buffers = new[] { x }`；所有 `plot.Buffer` 读取改为 `plot.Buffers[0]`。`plan.LineBrush` 改为 `plan.Lines[0].Brush`。

在测试类里加辅助：

```csharp
private static BenchTrendPlot SinglePlot(BenchTrendBuffer buffer, double min = 0, double max = 100)
    => new()
    {
        Width = 188, Height = 56, Minimum = min, Maximum = max,
        Buffers = new[] { buffer }, SignalNames = new[] { "SOC" },
    };
```

- [ ] **Step 2: 写失败测试**

追加：

```csharp
[Fact]
public void Four_Lines_Render_With_Four_Distinct_Brushes()
{
    var plot = MultiLinePlot(lineCount: 4);
    var plan = plot.BuildTrendPlan(188, 56)!.Value;

    plan.Lines.Should().HaveCount(4);
    plan.Lines.Select(l => l.Brush)
        .Distinct(ReferenceEqualityComparer.Instance)
        .Should().HaveCount(4, "四条线必须用不同画笔，全绑同一个 key 时这里红");
    plan.Lines.Select(l => l.Brush).Should().NotContain(Brushes.SteelBlue,
        "前置证伪：资源没解析、用了 DP 兜底默认值时前一条可能恰好也过");
}

[Fact]
public void Gap_In_One_Line_Does_Not_Split_Another()
{
    var a = new BenchTrendBuffer(16);
    var b = new BenchTrendBuffer(16);
    for (var i = 0; i < 5; i++) a.Append(i * 100L, 10, true);
    b.Append(0, 10, true);
    b.Append(100, 0, false);   // 缺口
    b.Append(200, 10, true);
    b.Append(300, 10, true);
    b.Append(400, 10, true);

    var plot = new BenchTrendPlot
    {
        Width = 188, Height = 56, Minimum = 0, Maximum = 100,
        Buffers = new[] { a, b }, SignalNames = new[] { "A", "B" },
    };
    var plan = plot.BuildTrendPlan(188, 56)!.Value;

    plan.Lines[0].Segments.Should().HaveCount(1, "A 没有缺口，一段画完");
    plan.Lines[1].Segments.Should().HaveCount(2, "B 的缺口把它断成两段");
}

[Fact]
public void Legend_Has_One_Row_Per_Line_With_Name_And_Value()
{
    var plot = MultiLinePlot(lineCount: 3);
    var plan = plot.BuildTrendPlan(188, 56)!.Value;

    plan.Legend.Should().HaveCount(3);
    plan.Legend.Select(r => r.Name).Should().Equal("S0", "S1", "S2");
    plan.Legend.Should().OnlyContain(r => r.Value.Length > 0);
}

[Fact]
public void Legend_Falls_Back_To_Single_Row_When_Four_Rows_Do_Not_Fit()
{
    // 用极小高度逼出退化分支：4 行放不下时只保留主信号一行。
    var plot = MultiLinePlot(lineCount: 4);
    var plan = plot.BuildTrendPlan(188, 30)!.Value;   // 30px 装不下 4 行

    plan.Legend.Should().HaveCount(1, "放不下时退化为只显示主信号读数");
    plan.Legend[0].Name.Should().Be("S0");
}

private static BenchTrendPlot MultiLinePlot(int lineCount)
{
    var buffers = Enumerable.Range(0, lineCount).Select(_ => new BenchTrendBuffer(16)).ToArray();
    foreach (var b in buffers) for (var i = 0; i < 5; i++) b.Append(i * 100L, 20, true);
    return new BenchTrendPlot
    {
        Width = 188, Height = 56, Minimum = 0, Maximum = 100,
        Buffers = buffers,
        SignalNames = Enumerable.Range(0, lineCount).Select(i => $"S{i}").ToArray(),
    };
}

[Fact]
public void Plan_Allocation_Scales_Linearly_Not_Quadratically()
{
    var single = MultiLinePlot(1);
    var quad = MultiLinePlot(4);
    single.BuildTrendPlan(188, 56);   // 预热：让复用数组扩到 Capacity
    quad.BuildTrendPlan(188, 56);

    GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
    var b0 = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < 100; i++) single.BuildTrendPlan(188, 56);
    var b1 = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < 100; i++) quad.BuildTrendPlan(188, 56);
    var b2 = GC.GetAllocatedBytesForCurrentThread();

    var singleCost = b1 - b0;
    var quadCost = b2 - b1;
    quadCost.Should().BeLessThan(singleCost * 4 + 200_000,
        "四条线的分配不得超过单线的四倍加固定容差；测绝对值是否为 0 做不到，也不该测");
}
```

- [ ] **Step 3: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchTrendPlotTests" 2>&1 | tail -25
```
Expected: 编译失败（`Buffers` / `Lines` / `Legend` 不存在）。

- [ ] **Step 4: 实现**

`BenchTrendPlot.cs`：

① 替换 `BufferProperty` 为：

```csharp
public static readonly DependencyProperty BuffersProperty = DependencyProperty.Register(
    nameof(Buffers), typeof(IReadOnlyList<BenchTrendBuffer>), typeof(BenchTrendPlot),
    new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

public static readonly DependencyProperty SignalNamesProperty = DependencyProperty.Register(
    nameof(SignalNames), typeof(IReadOnlyList<string>), typeof(BenchTrendPlot),
    new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
```

② 新增三个叠加色 DP（`OverlayBrush2Property` / `OverlayBrush3Property` / `OverlayBrush4Property`），默认值都取 `Brushes.SteelBlue`。

③ 渲染计划结构替换：

```csharp
internal readonly record struct TrendLinePlan(
    Brush Brush, IReadOnlyList<TrendSegment> Segments, int PointCount);

internal readonly record struct LegendRow(
    string Name, string Value, Brush Brush, double Top);

internal readonly record struct TrendRenderPlan(
    IReadOnlyList<TrendLinePlan> Lines,
    IReadOnlyList<LegendRow> Legend,
    int TotalPointCount);
```

④ 复用数组改为二维：

```csharp
private BenchTrendSample[][] _reused = Array.Empty<BenchTrendSample[]>();
```

⑤ `BuildTrendPlan` 重写为多线版本：外层遍历 `Buffers`，每条线独立分段（沿用现有单线逻辑），最后按可用高度生成图例。

图例生成规则（对应 spec §5.4）：

```csharp
private static readonly double LegendRowHeight = 12;

private IReadOnlyList<LegendRow> BuildLegend(
    IReadOnlyList<(string Name, double? Value, Brush Brush)> lines, double height)
{
    var rows = new List<LegendRow>(lines.Count);
    var maxRows = Math.Max(1, (int)(height / LegendRowHeight));
    var count = Math.Min(lines.Count, maxRows);

    for (var i = 0; i < count; i++)
    {
        var (name, value, brush) = lines[i];
        rows.Add(new LegendRow(
            name,
            value is { } v ? v.ToString("G4", CultureInfo.CurrentCulture) : "—",
            brush,
            Top: i * LegendRowHeight));
    }
    return rows;
}
```

`LineBrushFor` 改为按索引：

```csharp
private Brush BrushForLine(int index)
    => index switch
    {
        0 => LineBrush,
        1 => OverlayBrush2,
        2 => OverlayBrush3,
        _ => OverlayBrush4,
    };
```

非正常态统一用 `StaleLineBrush`：

```csharp
private Brush LineBrushAt(int index)
    => DisplayState == BenchDisplayState.Normal ? BrushForLine(index) : StaleLineBrush;
```

⑥ `OnRender` 遍历 `plan.Lines` 画，然后画图例（`FormattedText`，字号 `FontSize`，颜色 `LabelBrush` 用 `TextBrush` 或 `LineBrush`；本控件没有 `TextBrush` DP，用各行的 `Brush` 画名字，值用 `TextSecondary` 等价色——为避免新加 DP，图例文字统一用 `GridBrush`，只在小色块用行色）。

具体：每行左侧画 6×6 的小色块（`row.Brush`），右侧画 `name` 与 `value` 文本（`GridBrush`）。

- [ ] **Step 5: 改 XAML**

`BenchPanelView.xaml` 的 `TrendCardBody`：

```xml
<benchctl:BenchTrendPlot Width="188" Height="56"
                         Buffers="{Binding TrendBuffers}"
                         SignalNames="{Binding TrendSignalNames}"
                         Revision="{Binding TrendRevision}"
                         Minimum="{Binding Signal.Min, FallbackValue=0}"
                         Maximum="{Binding Signal.Max, FallbackValue=1}"
                         DisplayState="{Binding DisplayState}"
                         GridBrush="{StaticResource TextDisabled}"
                         LineBrush="{StaticResource Accent}"
                         OverlayBrush2="{StaticResource Ok}"
                         OverlayBrush3="{StaticResource WarnText}"
                         OverlayBrush4="{StaticResource Error}"
                         StaleLineBrush="{StaticResource TextDisabled}"
                         FontSize="9" />
```

- [ ] **Step 6: 跑测试确认通过**

Run: 同 Step 3。
Expected: PASS。

- [ ] **Step 7: 反向验证**

把 `BrushForLine` 改成恒返回 `LineBrush`，重跑，确认 `Four_Lines_Render_With_Four_Distinct_Brushes` 变红。恢复。

- [ ] **Step 8: 跑 bench 定向 + 构建**

Run:
```bash
dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj -v q --nologo 2>&1 | tail -5
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Bench" 2>&1 | tail -15
```
Expected: 0 error / 0 warning；全绿。

- [ ] **Step 9: Commit**

```bash
git add src/PeakCan.Host.App/Controls/Bench/BenchTrendPlot.cs src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml tests/PeakCan.Host.App.Tests/Controls/Bench/BenchTrendPlotTests.cs
git commit -m "feat(bench): render multiple trend lines with a resident legend"
```

---

### Task 8: 叠加信号右键菜单

**Files:**
- Modify: `src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/Bench/BenchPanelViewLayoutTests.cs`

**Interfaces:**
- Consumes: Task 4 `SetOverlaySignals`、Task 6 `ResolveTrendSignals`
- Produces: `internal static MenuItem BuildOverlayMenu(BenchCardViewModel card)`

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void Overlay_Menu_Lists_Only_Same_Message_Signals_And_Disables_At_Four()
{
    var card = /* 趋势卡，主信号 SOC，同报文另有 Fault、Temp、Extra */;

    var menu = BenchPanelView.BuildOverlayMenu(card);

    var headers = menu.Items.OfType<MenuItem>().Select(i => i.Header.ToString()).ToArray();
    headers.Should().NotContain("SOC", "主信号不能叠加自己");
    headers.Should().Contain(new[] { "Fault", "Temp", "Extra" });
}

[Fact]
public void Overlay_Menu_Disables_Adding_When_Four_Lines_Reached()
{
    var card = /* 已挂 3 个叠加，共 4 条线 */;

    var menu = BenchPanelView.BuildOverlayMenu(card);
    var enabled = menu.Items.OfType<MenuItem>().Count(i => i.IsEnabled);

    enabled.Should().Be(0, "最多 4 条线，第 5 个必须禁用");
    menu.Items.OfType<MenuItem>().First().ToolTip.Should().Contain("4");
}
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchPanelViewLayoutTests" 2>&1 | tail -20
```
Expected: 编译失败（`BuildOverlayMenu` 不存在）。

- [ ] **Step 3: 实现**

`BenchPanelView.xaml.cs`：

```csharp
/// <summary>
/// 构建「叠加信号」子菜单。只列同报文的其它信号；已挂的项打勾，点击即移除。
/// 达到 4 条线上限时全部禁用并说明原因。
/// </summary>
internal static MenuItem BuildOverlayMenu(BenchCardViewModel card)
{
    ArgumentNullException.ThrowIfNull(card);
    var root = new MenuItem { Header = "叠加信号" };

    var message = card.Signal is null ? null : card.Message;
    if (message is null) { root.IsEnabled = false; return root; }

    var atLimit = card.TrendLineCount >= 4;
    foreach (var signal in message.Signals.Where(s => !s.IsMultiplexor && s.Name != card.SignalName))
    {
        var isOn = card.TrendSignalNames.Contains(signal.Name);
        var item = new MenuItem
        {
            Header = signal.Name,
            IsCheckable = true,
            IsChecked = isOn,
            IsEnabled = isOn || !atLimit,
        };
        if (!item.IsEnabled)
        {
            item.ToolTip = "最多叠加 4 条线，先移除一条再加";
            ToolTipService.SetShowOnDisabled(item, true);
        }
        var name = signal.Name;
        item.Click += (_, _) => ToggleOverlay(card, name);
        root.Items.Add(item);
    }
    return root;
}

private static void ToggleOverlay(BenchCardViewModel card, string signalName)
{
    var current = card.TrendSignalNames.Skip(1).ToList();
    if (!current.Remove(signalName))
    {
        if (current.Count >= 3) return;
        current.Add(signalName);
    }
    card.SetOverlaySignals(current);
    if (card.Message is { } m) card.ResolveTrendSignals(m);
}
```

`BenchCardViewModel` 需要一个 `Message` 访问器。若没有，用 `card.Signal` 所属报文——但 `BenchCardViewModel` 只存 `MessageName`，不存 `Message` 对象。**因此改为在 VM 层提供方法**：

```csharp
// BenchPanelViewModel
internal MenuItem BuildOverlayMenuFor(BenchCardViewModel card)
{
    var group = GroupOf(card);
    return BenchPanelView.BuildOverlayMenu(card, group?.Message);
}
```

`BuildOverlayMenu(card, Message? message)` 签名改为接收报文，避免卡片反向依赖组。

- [ ] **Step 4: 接线到右键菜单**

`OnCardRightButtonDown` 构建的菜单里，对趋势卡追加 `BuildOverlayMenuFor(card)` 这一项。

- [ ] **Step 5: 跑测试确认通过**

Run: 同 Step 2。
Expected: PASS。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml.cs src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs tests/PeakCan.Host.App.Tests/Views/Bench/BenchPanelViewLayoutTests.cs
git commit -m "feat(bench): add overlay signal submenu with four-line cap"
```

---

## Phase ③：缩放与游标

### Task 9: 时间轴换算 + 滚轮缩放（含退出跟随）

**Files:**
- Modify: `src/PeakCan.Host.App/Controls/Bench/BenchTrendPlot.cs`
- Test: `tests/PeakCan.Host.App.Tests/Controls/Bench/BenchTrendPlotTests.cs`

**Interfaces:**
- Consumes: Task 7 的多线 `BuildTrendPlan`
- Produces:
  - DP `ViewEndMs`（`long?`，null = 跟随最新）、`CursorX`（`double`，NaN = 无游标）
  - `internal long TimeAtX(double x)`、`internal double XAtTime(long ts)`、`internal void ApplyWheelAt(double x, int delta)`

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void TimeAtX_Changes_Monotonically_With_X()
{
    var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);

    plot.TimeAtX(0).Should().NotBe(plot.TimeAtX(188), "x→t 映射必须真的随 x 变化，否则缩放断言无意义");
    plot.TimeAtX(0).Should().BeLessThan(plot.TimeAtX(188));
}

[Fact]
public void Wheel_Zoom_Keeps_Time_Under_Cursor_Fixed()
{
    var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
    const double cursorX = 100;
    var t0 = plot.TimeAtX(cursorX);
    var windowBefore = plot.WindowMs;

    plot.ApplyWheelAt(cursorX, delta: 120);   // 向上滚 = 放大

    plot.WindowMs.Should().BeLessThan(windowBefore, "滚上必须缩小窗口");
    plot.TimeAtX(cursorX).Should().Be(t0, "缩放时光标下的时间点必须不动");
}

[Fact]
public void Wheel_Zoom_Leaves_Follow_Mode()
{
    var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
    plot.ViewEndMs.Should().BeNull("初始跟随最新");

    plot.ApplyWheelAt(94, delta: 120);

    plot.ViewEndMs.Should().NotBeNull("缩放必须退出跟随，否则下一拍又贴回最新，光标时间会漂移");
}

[Fact]
public void Window_Is_Clamped_To_Two_Seconds_And_Ten_Minutes()
{
    var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
    for (var i = 0; i < 100; i++) plot.ApplyWheelAt(94, delta: 120);
    plot.WindowMs.Should().Be(2_000);

    for (var i = 0; i < 200; i++) plot.ApplyWheelAt(94, delta: -120);
    plot.WindowMs.Should().Be(600_000);
}

private static BenchTrendBuffer FilledBuffer()
{
    var b = new BenchTrendBuffer(64);
    var now = 1_000_000L;
    for (var i = 0; i < 60; i++) b.Append(now - (59 - i) * 500L, 20, true);
    return b;
}
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchTrendPlotTests" 2>&1 | tail -20
```
Expected: 编译失败（`TimeAtX` / `ApplyWheelAt` / `ViewEndMs` 未定义）。

- [ ] **Step 3: 实现**

① DP：

```csharp
public static readonly DependencyProperty ViewEndMsProperty = DependencyProperty.Register(
    nameof(ViewEndMs), typeof(long?), typeof(BenchTrendPlot),
    new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

public static readonly DependencyProperty CursorXProperty = DependencyProperty.Register(
    nameof(CursorX), typeof(double), typeof(BenchTrendPlot),
    new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));
```

② 把 `BuildTrendPlan` 里的窗口计算抽成共享方法（`TimeAtX` 必须与绘制用同一份）：

```csharp
private const long MinWindowMs = 2_000;
private const long MaxWindowMs = 600_000;

/// <summary>视窗右端：ViewEndMs 为 null 时跟随最新样本。</summary>
private long ResolveWindowEnd()
{
    var buffers = Buffers;
    if (buffers is null || buffers.Count == 0) return ViewEndMs ?? 0;
    var latest = buffers.Max(b => LatestTimestamp(b));
    return ViewEndMs ?? latest;
}

private static long LatestTimestamp(BenchTrendBuffer buffer)
{
    if (buffer.Count == 0) return 0;
    var span = new BenchTrendSample[buffer.Count];
    buffer.CopyTo(span);
    return span[^1].TimestampMs;
}

internal long TimeAtX(double x)
{
    if (!(ActualWidth > 0)) return 0;
    var end = ResolveWindowEnd();
    var start = end - WindowMs;
    return start + (long)(x / ActualWidth * WindowMs);
}

internal double XAtTime(long timestampMs)
{
    if (!(ActualWidth > 0)) return 0;
    var end = ResolveWindowEnd();
    var start = end - WindowMs;
    return (double)(timestampMs - start) / WindowMs * ActualWidth;
}

/// <summary>测试入口：以显式坐标应用滚轮，避免 STA 离屏窗口没有真实鼠标位置。</summary>
internal void ApplyWheelAt(double x, int delta)
{
    // 1. 记下光标处的绝对时间戳：缩放后它必须仍然落在同一 x 上。
    var anchoredTime = TimeAtX(x);

    // 2. 改窗口大小（夹到 2s..10min）。
    var next = delta > 0 ? WindowMs * 4 / 5 : WindowMs * 5 / 4;
    WindowMs = Math.Clamp(next, MinWindowMs, MaxWindowMs);

    // 3. 退出跟随并按锚点反推新右端：x 占宽度的比例 r，右端 = t + (1 - r) * WindowMs。
    var ratio = ActualWidth > 0 ? x / ActualWidth : 0.5;
    ViewEndMs = anchoredTime + (long)((1 - ratio) * WindowMs);
}
```

> 关键点：`anchoredTime` 必须在**改 `WindowMs` 之前**算，否则 `TimeAtX` 已经用新窗口算了，锚点就漂了。

③ 鼠标事件：

```csharp
protected override void OnMouseWheel(MouseWheelEventArgs e)
{
    base.OnMouseWheel(e);
    ApplyWheelAt(e.GetPosition(this).X, e.Delta);
    e.Handled = true;
}
```

④ `BuildTrendPlan` 的窗口起点改为用 `ResolveWindowEnd()` 与 `WindowMs`，替换原来的 `latest - WindowMs`。

- [ ] **Step 4: 跑测试确认通过**

Run: 同 Step 2。
Expected: PASS。

- [ ] **Step 5: 反向验证**

把 `ApplyWheelAt` 里的 `ViewEndMs = ...` 一行注释掉，重跑，确认 `Wheel_Zoom_Leaves_Follow_Mode` 与 `Wheel_Zoom_Keeps_Time_Under_Cursor_Fixed` 变红。恢复。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Controls/Bench/BenchTrendPlot.cs tests/PeakCan.Host.App.Tests/Controls/Bench/BenchTrendPlotTests.cs
git commit -m "feat(bench): wheel zoom that exits follow mode and keeps the cursor time fixed"
```

---

### Task 10: 平移与边界

**Files:**
- Modify: `src/PeakCan.Host.App/Controls/Bench/BenchTrendPlot.cs`
- Test: `tests/PeakCan.Host.App.Tests/Controls/Bench/BenchTrendPlotTests.cs`

**Interfaces:**
- Consumes: Task 9 的 `ViewEndMs` / `ResolveWindowEnd`
- Produces: `internal void PanBy(double deltaX)`、`internal void ResetView()`、`internal (long Start, long End) VisibleWindow()`

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void Visible_Window_Leaves_Left_Padding_When_Data_Is_Shorter_Than_Window()
{
    var b = new BenchTrendBuffer(64);
    var now = 1_000_000L;
    for (var i = 0; i < 5; i++) b.Append(now - (4 - i) * 1000L, 20, true);  // 只有 4 秒数据
    var plot = SinglePlot(b, min: 0, max: 100);
    plot.WindowMs = 30_000;

    var (start, end) = plot.VisibleWindow();

    end.Should().Be(now);
    (end - start).Should().Be(30_000, "窗口大小不因数据不足而缩小");
    start.Should().BeLessThan(now - 4_000, "左侧必须留白，而不是把窗口压进数据区间");
}

[Fact]
public void Pan_Clamps_To_Available_Data()
{
    var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
    plot.ApplyWheelAt(94, 120);   // 退出跟随

    var latest = plot.VisibleWindow().End;
    for (var i = 0; i < 20; i++) plot.PanBy(50);   // 一直往右拖

    plot.VisibleWindow().End.Should().BeLessThanOrEqualTo(latest, "右端不得越过最新样本");
}

[Fact]
public void Pan_Left_Leaves_Padding_When_Data_Is_Short()
{
    var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
    plot.ApplyWheelAt(94, 120);

    for (var i = 0; i < 20; i++) plot.PanBy(-50);   // 一直往左拖

    var (start, _) = plot.VisibleWindow();
    // 左端下限是 oldest + min(WindowMs, available)，不是 oldest——否则整窗落在数据之前。
    start.Should().BeGreaterThan(0, "左端不得无限制往左，否则窗口完全脱离数据区间");
}

[Fact]
public void Reset_View_Returns_To_Follow()
{
    var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
    plot.ApplyWheelAt(94, 120);
    plot.ViewEndMs.Should().NotBeNull();

    plot.ResetView();

    plot.ViewEndMs.Should().BeNull();
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `--filter "FullyQualifiedName~BenchTrendPlotTests"`。
Expected: 编译失败。

- [ ] **Step 3: 实现**

```csharp
/// <summary>可见窗口 [start, end]。数据不足时左侧留白，窗口大小不压缩。</summary>
internal (long Start, long End) VisibleWindow()
{
    var end = ResolveWindowEnd();
    return (end - WindowMs, end);
}

/// <summary>按像素平移。夹到 [oldest + min(WindowMs, available), latest]。</summary>
internal void PanBy(double deltaX)
{
    if (!(ActualWidth > 0)) return;
    var buffers = Buffers;
    if (buffers is null || buffers.Count == 0) return;

    var oldest = buffers.Min(b => EarliestTimestamp(b));
    var latest = buffers.Max(b => LatestTimestamp(b));
    var available = latest - oldest;
    var lower = oldest + Math.Min(WindowMs, available);

    var end = (ViewEndMs ?? latest) - (long)(deltaX / ActualWidth * WindowMs);
    ViewEndMs = Math.Clamp(end, Math.Min(lower, latest), latest);
}

private static long EarliestTimestamp(BenchTrendBuffer buffer)
{
    if (buffer.Count == 0) return 0;
    var span = new BenchTrendSample[buffer.Count];
    buffer.CopyTo(span);
    return span[0].TimestampMs;
}

internal void ResetView() => ViewEndMs = null;
```

鼠标：

```csharp
private Point? _panOrigin;

protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
{
    base.OnMouseRightButtonDown(e);
    _panOrigin = e.GetPosition(this);
    CaptureMouse();
    e.Handled = true;
}

protected override void OnMouseMove(MouseEventArgs e)
{
    base.OnMouseMove(e);
    if (_panOrigin is { } origin && e.RightButton == MouseButtonState.Pressed)
    {
        var dx = e.GetPosition(this).X - origin.X;
        PanBy(dx);
        _panOrigin = e.GetPosition(this);
    }
}

protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
{
    base.OnMouseRightButtonUp(e);
    _panOrigin = null;
    ReleaseMouseCapture();
}

protected override void OnMouseDoubleClick(MouseButtonEventArgs e)
{
    base.OnMouseDoubleClick(e);
    if (e.ChangedButton == MouseButton.Left) ResetView();
}
```

> 右键平移会与卡片右键菜单冲突。`BenchPanelView.xaml.cs` 的 `OnCardRightButtonDown` 需要先判断事件源是否在趋势控件内，是则放行给控件（`e.Handled` 保持 false）。

- [ ] **Step 4: 跑测试确认通过**

Run: 同 Step 2。Expected: PASS。

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Controls/Bench/BenchTrendPlot.cs src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml.cs tests/PeakCan.Host.App.Tests/Controls/Bench/BenchTrendPlotTests.cs
git commit -m "feat(bench): right-drag pan with clamped bounds and double-click reset"
```

---

### Task 11: 游标读数

**Files:**
- Modify: `src/PeakCan.Host.App/Controls/Bench/BenchTrendPlot.cs`
- Test: `tests/PeakCan.Host.App.Tests/Controls/Bench/BenchTrendPlotTests.cs`

**Interfaces:**
- Consumes: Task 9 `CursorX` / `TimeAtX`，Task 7 的 `LegendRow`
- Produces: 图例在有游标时显示游标时刻的值；`internal double? ValueAt(int line, long timestampMs)`

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void Cursor_Uses_Nearest_Timestamp_Not_Latest_Sample()
{
    var b = new BenchTrendBuffer(64);
    var now = 1_000_000L;
    for (var i = 0; i < 10; i++) b.Append(now - (9 - i) * 1000L, i * 10, true);
    var plot = SinglePlot(b, min: 0, max: 100);
    plot.WindowMs = 30_000;

    // 游标放在窗口最左端：应读到最旧样本（值 0），不是最新样本（值 90）。
    var oldestTs = plot.TimeAtX(0);
    plot.ValueAt(0, oldestTs).Should().Be(0);
}

[Fact]
public void Cursor_Value_Is_Null_For_Gap_Samples()
{
    var b = new BenchTrendBuffer(16);
    b.Append(1000, 0, false);
    var plot = SinglePlot(b, min: 0, max: 100);

    plot.ValueAt(0, 1000).Should().BeNull("缺口样本没有可信值");
}

[Fact]
public void Cursor_Outside_Visible_Window_Returns_Null()
{
    var plot = SinglePlot(FilledBuffer(), min: 0, max: 100);
    plot.WindowMs = 5_000;

    plot.ValueAt(0, plot.TimeAtX(0) - 100_000).Should().BeNull("窗外的时间点没有读数");
}
```

- [ ] **Step 2: 跑测试确认失败**

Expected: 编译失败（`ValueAt` 不存在）。

- [ ] **Step 3: 实现**

```csharp
/// <summary>
/// 指定时间戳处某条线的值。取时间戳最接近的样本（不是「最近一个样本」——缩放后两者不同）。
/// 窗外、缓冲为空、缺口样本都返回 null。
/// </summary>
internal double? ValueAt(int lineIndex, long timestampMs)
{
    var buffers = Buffers;
    if (buffers is null || lineIndex < 0 || lineIndex >= buffers.Count) return null;
    var buffer = buffers[lineIndex];
    if (buffer.Count == 0) return null;

    var (start, end) = VisibleWindow();
    if (timestampMs < start || timestampMs > end) return null;

    var span = new BenchTrendSample[buffer.Count];
    buffer.CopyTo(span);

    var best = -1;
    var bestDelta = long.MaxValue;
    for (var i = 0; i < span.Length; i++)
    {
        var delta = Math.Abs(span[i].TimestampMs - timestampMs);
        if (delta < bestDelta) { bestDelta = delta; best = i; }
    }
    return best < 0 || !span[best].HasValue ? null : span[best].Value;
}
```

`BuildTrendPlan` 生成图例时，若 `CursorX` 非 NaN，用 `TimeAtX(CursorX)` 调 `ValueAt` 取每行的值；否则用最新样本值。

- [ ] **Step 4: 鼠标接线**

```csharp
protected override void OnMouseLeave(MouseEventArgs e)
{
    base.OnMouseLeave(e);
    CursorX = double.NaN;
}
```

`OnMouseMove` 里（非平移时）设 `CursorX = e.GetPosition(this).X;`。

- [ ] **Step 5: 跑测试确认通过**

Run: `--filter "FullyQualifiedName~BenchTrendPlotTests"`。Expected: PASS。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Controls/Bench/BenchTrendPlot.cs tests/PeakCan.Host.App.Tests/Controls/Bench/BenchTrendPlotTests.cs
git commit -m "feat(bench): cursor readout picking the nearest timestamp per line"
```

---

## Phase ②：仪表配色方案

### Task 12: 调色板资源与四个画笔 DP

**Files:**
- Create: `src/PeakCan.Host.App/Themes/InstrumentPalettes.xaml`
- Modify: `src/PeakCan.Host.App/App.xaml`
- Modify: `tests/PeakCan.Host.App.Tests/Collections/LeakedApplicationResetFixture.cs`
- Test: `tests/PeakCan.Host.App.Tests/Themes/InstrumentPaletteTests.cs`

**Interfaces:**
- Consumes: 无
- Produces: 三个 `ResourceDictionary`（`InstrumentClassic` / `InstrumentHighContrast` / `InstrumentSoft`），每个含 10 个固定 key

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/Themes/InstrumentPaletteTests.cs`：

```csharp
using System.Windows;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.App.Tests.Themes;

public class InstrumentPaletteTests
{
    private static readonly string[] RequiredKeys =
    {
        "InstrumentGaugeNeedle", "InstrumentGaugeArc", "InstrumentBarFill",
        "InstrumentBarTrack", "InstrumentTrend1", "InstrumentTrend2",
        "InstrumentTrend3", "InstrumentTrend4", "InstrumentStale", "InstrumentLock",
    };

    [Theory]
    [InlineData("InstrumentClassic")]
    [InlineData("InstrumentHighContrast")]
    [InlineData("InstrumentSoft")]
    public void Every_Palette_Defines_All_Required_Keys(string paletteName)
    {
        var root = LoadPalettes();
        var palette = (ResourceDictionary)root[paletteName];

        foreach (var key in RequiredKeys)
            palette.Contains(key).Should().BeTrue($"{paletteName} 缺 {key}，切换后该元素会取不到色");
    }

    [Fact]
    public void Trend_Colors_Are_Distinct_Within_Each_Palette()
    {
        var root = LoadPalettes();
        foreach (var name in new[] { "InstrumentClassic", "InstrumentHighContrast", "InstrumentSoft" })
        {
            var palette = (ResourceDictionary)root[name];
            var colors = new[] { "InstrumentTrend1", "InstrumentTrend2", "InstrumentTrend3", "InstrumentTrend4" }
                .Select(k => ((SolidColorBrush)palette[k]).Color)
                .ToArray();
            colors.Distinct().Should().HaveCount(4, $"{name} 的四条趋势线必须四色可区分");
        }
    }

    private static ResourceDictionary LoadPalettes()
        => new()
        {
            Source = new Uri(
                "pack://application:,,,/PeakCan.Host;component/Themes/InstrumentPalettes.xaml"),
        };
}
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~InstrumentPaletteTests" 2>&1 | tail -20
```
Expected: 全部失败（资源文件不存在）。

- [ ] **Step 3: 建资源文件**

`Themes/InstrumentPalettes.xaml`：

```xml
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">

    <ResourceDictionary x:Key="InstrumentClassic">
        <SolidColorBrush x:Key="InstrumentGaugeNeedle" Color="#0B5CAD" />
        <SolidColorBrush x:Key="InstrumentGaugeArc"    Color="#5A6470" />
        <SolidColorBrush x:Key="InstrumentBarFill"     Color="#0B5CAD" />
        <SolidColorBrush x:Key="InstrumentBarTrack"    Color="#E4E8EC" />
        <SolidColorBrush x:Key="InstrumentTrend1"      Color="#0B5CAD" />
        <SolidColorBrush x:Key="InstrumentTrend2"      Color="#1A7F37" />
        <SolidColorBrush x:Key="InstrumentTrend3"      Color="#B7791F" />
        <SolidColorBrush x:Key="InstrumentTrend4"      Color="#9B2C5C" />
        <SolidColorBrush x:Key="InstrumentStale"       Color="#9AA3AE" />
        <SolidColorBrush x:Key="InstrumentLock"        Color="#8A5B00" />
    </ResourceDictionary>

    <ResourceDictionary x:Key="InstrumentHighContrast">
        <SolidColorBrush x:Key="InstrumentGaugeNeedle" Color="#000000" />
        <SolidColorBrush x:Key="InstrumentGaugeArc"    Color="#000000" />
        <SolidColorBrush x:Key="InstrumentBarFill"     Color="#000000" />
        <SolidColorBrush x:Key="InstrumentBarTrack"    Color="#FFFFFF" />
        <SolidColorBrush x:Key="InstrumentTrend1"      Color="#000000" />
        <SolidColorBrush x:Key="InstrumentTrend2"      Color="#C00000" />
        <SolidColorBrush x:Key="InstrumentTrend3"      Color="#0050A0" />
        <SolidColorBrush x:Key="InstrumentTrend4"      Color="#006000" />
        <SolidColorBrush x:Key="InstrumentStale"       Color="#808080" />
        <SolidColorBrush x:Key="InstrumentLock"        Color="#A00000" />
    </ResourceDictionary>

    <ResourceDictionary x:Key="InstrumentSoft">
        <SolidColorBrush x:Key="InstrumentGaugeNeedle" Color="#5B8FB9" />
        <SolidColorBrush x:Key="InstrumentGaugeArc"    Color="#8A98A6" />
        <SolidColorBrush x:Key="InstrumentBarFill"     Color="#5B8FB9" />
        <SolidColorBrush x:Key="InstrumentBarTrack"    Color="#EDF1F4" />
        <SolidColorBrush x:Key="InstrumentTrend1"      Color="#5B8FB9" />
        <SolidColorBrush x:Key="InstrumentTrend2"      Color="#6FA97E" />
        <SolidColorBrush x:Key="InstrumentTrend3"      Color="#C9A961" />
        <SolidColorBrush x:Key="InstrumentTrend4"      Color="#A97F94" />
        <SolidColorBrush x:Key="InstrumentStale"       Color="#B4BCC5" />
        <SolidColorBrush x:Key="InstrumentLock"        Color="#B08A4A" />
    </ResourceDictionary>

</ResourceDictionary>
```

- [ ] **Step 4: 在 App.xaml 合并（固定占位，切换时整体替换内容）**

`App.xaml` 的 `MergedDictionaries` 里加：

```xml
<ResourceDictionary Source="Themes/InstrumentPalettes.xaml" />
<ResourceDictionary Source="Themes/InstrumentPalette.xaml" />
```

新建 `Themes/InstrumentPalette.xaml`（当前生效方案的固定槽位）：

```xml
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
    <!-- 启动时由 InstrumentPaletteSwitcher 用 InstrumentClassic 的内容整体替换。 -->
</ResourceDictionary>
```

- [ ] **Step 5: 测试夹具同步合并**

`LeakedApplicationResetFixture.cs` 的 `MergeTokenResources`（或 `BenchPanelViewRenderingTests` 的资源初始化）里追加合并这两个字典。**不合并会让渲染测试里 `FindResource("InstrumentTrend1")` 抛异常。**

- [ ] **Step 6: 跑测试确认通过**

Run: 同 Step 2。Expected: PASS（4 个）。

- [ ] **Step 7: Commit**

```bash
git add src/PeakCan.Host.App/Themes/ src/PeakCan.Host.App/App.xaml tests/PeakCan.Host.App.Tests/Themes/InstrumentPaletteTests.cs tests/PeakCan.Host.App.Tests/Collections/
git commit -m "feat(bench): add three instrument color palettes"
```

---

### Task 13: 配色切换与持久化

**Files:**
- Create: `src/PeakCan.Host.App/Services/Bench/InstrumentPaletteSwitcher.cs`
- Modify: `src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml`（绑 `DynamicResource`）
- Modify: `src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs`（`PaletteName` 落盘）
- Test: `tests/PeakCan.Host.App.Tests/Views/Bench/BenchPanelViewRenderingTests.cs`

**Interfaces:**
- Consumes: Task 12 的三个调色板字典
- Produces: `static void Apply(string paletteName)`；`BenchPanelViewModel.PaletteName`

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void Palette_Switch_Changes_Trend_Line_Colors_After_Rerender()
{
    RunSta(() =>
    {
        using var harness = new BenchPanelHarness();
        var card = harness.AddMonitorCard(BenchControlKind.Trend);
        card.SetOverlaySignals(new[] { "Fault" });
        var window = ShowPanel(harness.Vm, out var view);
        try
        {
            var plot = FindDescendant<BenchTrendPlot>(window)!;
            var before = plot.LineBrush;
            var renderBefore = plot.RenderCount;

            InstrumentPaletteSwitcher.Apply("InstrumentHighContrast");
            // 泵到真的重绘完成，否则读到的还是旧 plan。
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (plot.RenderCount == renderBefore && DateTime.UtcNow < deadline) Pump();
            plot.RenderCount.Should().BeGreaterThan(renderBefore,
                "前置证伪：没重绘时读的是旧 plan，后面的颜色断言会假绿");

            plot.LineBrush.Should().NotBeSameAs(before);
            plot.LineBrush.Should().BeSameAs(window.FindResource("InstrumentTrend1"));
        }
        finally
        {
            InstrumentPaletteSwitcher.Apply("InstrumentClassic");
            window.Close();
        }
    });
}

[Fact]
public void Palette_Name_Roundtrips_Through_Layout()
{
    using var h = new BenchPanelHarness();
    h.Vm.PaletteName = "InstrumentSoft";
    h.Vm.SaveLayout();

    var saved = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, h.LayoutPath).Load();
    saved.PaletteName.Should().Be("InstrumentSoft");
}

[Fact]
public void Unknown_Palette_Falls_Back_Without_Reset()
{
    using var h = new BenchPanelHarness(layoutPath: /* 预写 paletteName = "bogus" 的 v3 文件 */);
    h.Vm.PaletteName.Should().Be("InstrumentClassic", "未知方案回落默认，不重置面板");
    h.Vm.Groups.Should().NotBeEmpty("其余卡片与组状态必须保留");
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `--filter "FullyQualifiedName~BenchPanelViewRenderingTests"`。Expected: 编译失败。

- [ ] **Step 3: 实现切换器**

```csharp
namespace PeakCan.Host.App.Services.Bench;

/// <summary>
/// 仪表配色切换。做法是把 InstrumentPalette 占位字典的内容整体替换成目标方案，
/// 而不是移除+添加字典——后者在中间态会让 DynamicResource 短暂找不到 key 而抛异常。
/// </summary>
public static class InstrumentPaletteSwitcher
{
    public const string DefaultPalette = "InstrumentClassic";

    private static readonly string[] Known =
        { "InstrumentClassic", "InstrumentHighContrast", "InstrumentSoft" };

    public static void Apply(string? paletteName)
    {
        var name = Known.Contains(paletteName) ? paletteName! : DefaultPalette;
        var app = Application.Current;
        if (app is null) return;

        var source = new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/PeakCan.Host;component/Themes/InstrumentPalettes.xaml"),
        };
        var chosen = (ResourceDictionary)source[name];

        // 找到占位字典并原地替换内容（保持它在 MergedDictionaries 里的位置）。
        var slot = app.Resources.MergedDictionaries.FirstOrDefault(d =>
            d.Source?.OriginalString.EndsWith("InstrumentPalette.xaml", StringComparison.Ordinal) == true);
        if (slot is null) return;

        slot.MergedDictionaries.Clear();
        slot.MergedDictionaries.Add(chosen);
    }

    public static bool IsKnown(string? paletteName) => Known.Contains(paletteName);
}
```

- [ ] **Step 4: VM 接线**

`BenchPanelViewModel` 加：

```csharp
[ObservableProperty] private string _paletteName = InstrumentPaletteSwitcher.DefaultPalette;

partial void OnPaletteNameChanged(string value)
{
    InstrumentPaletteSwitcher.Apply(value);
    SaveLayout();
}
```

`LoadLayout` 里：`PaletteName = InstrumentPaletteSwitcher.IsKnown(_layout.PaletteName) ? _layout.PaletteName! : DefaultPalette;`（在 `_suppressGroupSync` 内，避免加载时落盘）。

`CaptureLayout` 带上 `PaletteName: PaletteName`。

- [ ] **Step 5: XAML 改 DynamicResource**

`BenchPanelView.xaml` 的 `GaugeCardBody` / `BarCardBody` / `TrendCardBody` 里，要随方案变化的画笔全部 `{StaticResource ...}` → `{DynamicResource ...}`：

```xml
<!-- GaugeCardBody -->
AxisBrush="{DynamicResource InstrumentGaugeArc}"
TextBrush="{DynamicResource InstrumentGaugeArc}"
NeedleBrush="{DynamicResource InstrumentGaugeNeedle}"
StaleArcBrush="{DynamicResource InstrumentStale}"
StaleNeedleBrush="{DynamicResource InstrumentStale}"
GridBrush="{DynamicResource InstrumentStale}"

<!-- BarCardBody -->
FillBrush="{DynamicResource InstrumentBarFill}"
StaleFillBrush="{DynamicResource InstrumentStale}"
GridBrush="{DynamicResource InstrumentBarTrack}"
TextBrush="{DynamicResource InstrumentGaugeArc}"

<!-- TrendCardBody -->
LineBrush="{DynamicResource InstrumentTrend1}"
OverlayBrush2="{DynamicResource InstrumentTrend2}"
OverlayBrush3="{DynamicResource InstrumentTrend3}"
OverlayBrush4="{DynamicResource InstrumentTrend4}"
StaleLineBrush="{DynamicResource InstrumentStale}"
GridBrush="{DynamicResource InstrumentStale}"
```

- [ ] **Step 6: 跑测试确认通过**

Run: 同 Step 2。Expected: PASS。

- [ ] **Step 7: 反向验证**

把 `InstrumentPaletteSwitcher.Apply` 里的 `slot.MergedDictionaries.Add(chosen)` 注释掉，重跑，确认颜色断言变红。恢复。

- [ ] **Step 8: 跑 bench 定向 + 构建**

Expected: 0 error / 0 warning，全绿。

- [ ] **Step 9: Commit**

```bash
git add src/PeakCan.Host.App/Services/Bench/InstrumentPaletteSwitcher.cs src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs tests/PeakCan.Host.App.Tests/Views/Bench/BenchPanelViewRenderingTests.cs
git commit -m "feat(bench): switch instrument palettes via DynamicResource and persist the choice"
```

---

## Phase ①：控制卡图形化设值

### Task 14: 谓词合并与一期测试迁移（行为翻转单独提交）

**Files:**
- Modify: `src/PeakCan.Host.App/Models/Bench/BenchControlKind.cs`
- Test: `tests/PeakCan.Host.App.Tests/Models/Bench/BenchControlKindResolverTests.cs`

**Interfaces:**
- Consumes: 无
- Produces: `static bool IsAllowedFor(BenchCardRole role, BenchControlKind kind)`；保留 `IsWritable` / `IsGraphical` 作为基于它的便捷包装

- [ ] **Step 1: 先把一期四条测试原地改名改造**

在 `BenchControlKindResolverTests.cs`：

`IsWritable_Covers_Four_Form_Controls` → 改名为 `IsAllowedFor_ControlRole_Accepts_All_Six_Forms`，内容：

```csharp
[Fact]
public void IsAllowedFor_ControlRole_Accepts_All_Six_Forms()
{
    BenchControlKindResolver.IsAllowedFor(BenchCardRole.Ctrl, BenchControlKind.Toggle).Should().BeTrue();
    BenchControlKindResolver.IsAllowedFor(BenchCardRole.Ctrl, BenchControlKind.Enum).Should().BeTrue();
    BenchControlKindResolver.IsAllowedFor(BenchCardRole.Ctrl, BenchControlKind.Slider).Should().BeTrue();
    BenchControlKindResolver.IsAllowedFor(BenchCardRole.Ctrl, BenchControlKind.Numeric).Should().BeTrue();
    BenchControlKindResolver.IsAllowedFor(BenchCardRole.Ctrl, BenchControlKind.Gauge).Should().BeTrue();
    BenchControlKindResolver.IsAllowedFor(BenchCardRole.Ctrl, BenchControlKind.Bar).Should().BeTrue();
    BenchControlKindResolver.IsAllowedFor(BenchCardRole.Ctrl, BenchControlKind.Trend).Should().BeFalse();
}
```

`IsGraphical_Covers_Three_Read_Only_Controls` → `IsAllowedFor_MonitorRole_Accepts_Exactly_Three_Graphical_Forms`：

```csharp
[Fact]
public void IsAllowedFor_MonitorRole_Accepts_Exactly_Three_Graphical_Forms()
{
    BenchControlKindResolver.IsAllowedFor(BenchCardRole.Mon, BenchControlKind.Gauge).Should().BeTrue();
    BenchControlKindResolver.IsAllowedFor(BenchCardRole.Mon, BenchControlKind.Bar).Should().BeTrue();
    BenchControlKindResolver.IsAllowedFor(BenchCardRole.Mon, BenchControlKind.Trend).Should().BeTrue();
    BenchControlKindResolver.IsAllowedFor(BenchCardRole.Mon, BenchControlKind.Toggle).Should().BeFalse();
    BenchControlKindResolver.IsAllowedFor(BenchCardRole.Mon, BenchControlKind.Enum).Should().BeFalse();
    BenchControlKindResolver.IsAllowedFor(BenchCardRole.Mon, BenchControlKind.Slider).Should().BeFalse();
    BenchControlKindResolver.IsAllowedFor(BenchCardRole.Mon, BenchControlKind.Numeric).Should().BeFalse();
}
```

`IsCompatible_Rejects_Cross_Role_Forms` → `IsAllowedFor_Rejects_Cross_Role_Forms`，`Ctrl+Gauge` 的期望从 false 翻为 true。

`ResolveForCard_Ctrl_With_Graphical_Choice_Falls_Back_To_Derived` → `ResolveForCard_Ctrl_With_Graphical_Choice_Keeps_Gauge`：

```csharp
[Fact]
public void ResolveForCard_Ctrl_With_Graphical_Choice_Keeps_Gauge()
{
    var signal = NewSignal(factor: 0.5);
    BenchControlKindResolver
        .ResolveForCard(BenchCardRole.Ctrl, signal, null, BenchControlKind.Gauge)
        .Should().Be(BenchControlKind.Gauge, "phase2 起控制卡可直接选表盘（可编辑形态）");
}
```

- [ ] **Step 2: 加 14 组合真值表测试**

```csharp
public static IEnumerable<object[]> AllRoleKindPairs()
{
    foreach (var role in new[] { BenchCardRole.Ctrl, BenchCardRole.Mon })
        foreach (var kind in Enum.GetValues<BenchControlKind>())
            yield return new object[] { role, kind, Expected(role, kind) };
}

private static bool Expected(BenchCardRole role, BenchControlKind kind) => role switch
{
    BenchCardRole.Ctrl => kind is BenchControlKind.Toggle or BenchControlKind.Enum
        or BenchControlKind.Slider or BenchControlKind.Numeric
        or BenchControlKind.Gauge or BenchControlKind.Bar,
    BenchCardRole.Mon => kind is BenchControlKind.Gauge or BenchControlKind.Bar
        or BenchControlKind.Trend,
    _ => false,
};

[Theory]
[MemberData(nameof(AllRoleKindPairs))]
public void IsAllowedFor_Matches_Role(BenchCardRole role, BenchControlKind kind, bool expected)
    => BenchControlKindResolver.IsAllowedFor(role, kind).Should().Be(expected);
```

- [ ] **Step 3: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchControlKindResolverTests" 2>&1 | tail -20
```
Expected: 编译失败（`IsAllowedFor` 不存在）。

- [ ] **Step 4: 实现**

`BenchControlKind.cs` 里把 `IsWritable` / `IsGraphical` / `IsCompatible` 替换为：

```csharp
/// <summary>形态与角色是否相容。phase2 起 Gauge/Bar 对两种角色都允许（角色决定可写性）。</summary>
public static bool IsAllowedFor(BenchCardRole role, BenchControlKind kind) => role switch
{
    BenchCardRole.Ctrl => kind is BenchControlKind.Toggle or BenchControlKind.Enum
        or BenchControlKind.Slider or BenchControlKind.Numeric
        or BenchControlKind.Gauge or BenchControlKind.Bar,
    BenchCardRole.Mon => kind is BenchControlKind.Gauge or BenchControlKind.Bar
        or BenchControlKind.Trend,
    _ => false,
};
```

`ResolveForCard` 里的 `IsCompatible(role, choice)` 改为 `IsAllowedFor(role, choice)`。

全仓搜索 `IsWritable(` / `IsGraphical(` / `IsCompatible(` 的其它调用点，逐个改为 `IsAllowedFor`。**逐个看语义，不要盲替换**。

- [ ] **Step 5: 跑测试确认通过**

Run: 同 Step 3。Expected: PASS（含 14 组合 Theory）。

- [ ] **Step 6: 两次提交（翻转单独一条）**

```bash
git add src/PeakCan.Host.App/Models/Bench/BenchControlKind.cs
git commit -m "feat(bench): allow Gauge/Bar on control cards by replacing three predicates with IsAllowedFor

行为变更：控制卡现在允许 Gauge/Bar 形态（phase2 spec §7.3）。
原 IsCompatible(Ctrl, Gauge) == false 的断言按新契约翻转为 true。"

git add tests/PeakCan.Host.App.Tests/Models/Bench/BenchControlKindResolverTests.cs
git commit -m "test(bench): migrate resolver tests to IsAllowedFor with full 14-pair truth table"
```

- [ ] **Step 7: 跑 bench 定向确认没打破别的**

Run: `--filter "FullyQualifiedName~Bench"`。Expected: 全绿。若有红，多半是别处还在用旧谓词，修掉。

---

### Task 15: 可编辑表盘/填充条控件（锁定态）

**Files:**
- Create: `src/PeakCan.Host.App/Controls/Bench/BenchEditableGauge.cs`
- Create: `src/PeakCan.Host.App/Controls/Bench/BenchEditableBar.cs`
- Test: `tests/PeakCan.Host.App.Tests/Controls/Bench/BenchEditableGaugeTests.cs`

**Interfaces:**
- Consumes: `BenchPlotGeometry`、`BenchGauge.BuildGaugePlan` 的几何换算
- Produces:
  - `BenchEditableGauge.Value`（DP，TwoWay）、`Minimum`、`Maximum`、`IsUnlocked`（DP）
  - `internal double ValueAtPoint(Point p)` — 鼠标位置换算成值（含 Clamp）

- [ ] **Step 1: 写失败测试**

新建 `BenchEditableGaugeTests.cs`：

```csharp
using System.Windows;
using System.Windows.Input;
using FluentAssertions;
using PeakCan.Host.App.Controls.Bench;
using PeakCan.Host.App.Tests.Collections;
using Xunit;

namespace PeakCan.Host.App.Tests.Controls.Bench;

[Collection(WpfAppTestCollection.Name)]
public class BenchEditableGaugeTests
{
    private static void RunSta(Action body) { /* 复制 BenchGaugeTests 的 RunSta 实现 */ }
    private static (Window, BenchEditableGauge) Host(BenchEditableGauge g) { /* 复制 BenchGaugeTests 的 Host */ }

    [Fact]
    public void ValueAtPoint_Clamps_To_Range()
    {
        RunSta(() =>
        {
            var g = new BenchEditableGauge { Width = 188, Height = 64, Minimum = 0, Maximum = 100 };
            var (window, _) = Host(g);
            Pump();

            g.ValueAtPoint(new Point(-50, 64)).Should().Be(0, "拖出左边界必须夹到最小值");
            g.ValueAtPoint(new Point(238, 64)).Should().Be(100, "拖出右边界必须夹到最大值");
            window.Close();
        });
    }

    [Fact]
    public void Locked_Control_Has_No_Mouse_Capture()
    {
        RunSta(() =>
        {
            var g = new BenchEditableGauge { Width = 188, Height = 64, Minimum = 0, Maximum = 100, IsUnlocked = false };
            var (window, _) = Host(g);
            Pump();

            g.IsMouseCaptured.Should().BeFalse("锁定态不得安装鼠标捕获");
            window.Close();
        });
    }

    [Fact]
    public void Locked_Control_Does_Not_Change_Value_On_Full_Drag()
    {
        RunSta(() =>
        {
            var g = new BenchEditableGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100, Value = 25, IsUnlocked = false,
            };
            var (window, _) = Host(g);
            Pump();

            // 层 B：先证明命中测试能到达控件本身（否则下面的断言证明不了「锁定生效」）。
            g.InputHitTest(new Point(94, 32)).Should().BeSameAs(g, "前置条件：控件中央必须可命中");

            g.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
            g.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0)
                { RoutedEvent = UIElement.MouseMoveEvent });
            Pump();

            g.Value.Should().Be(25, "未解锁时完整拖拽手势不得改值");
            g.IsMouseCaptured.Should().BeFalse();
            window.Close();
        });
    }
}
```

> `RunSta` / `Host` / `Pump` 直接从 `BenchGaugeTests.cs` 复制（同一套离屏 Window + Dispatcher 泵模式）。

- [ ] **Step 2: 跑测试确认失败**

Run: `--filter "FullyQualifiedName~BenchEditableGaugeTests"`。Expected: 编译失败。

- [ ] **Step 3: 实现**

`BenchEditableGauge.cs` 骨架：

```csharp
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace PeakCan.Host.App.Controls.Bench;

/// <summary>
/// 控制卡的可编辑半圆表盘。与只读 <see cref="BenchGauge"/> 物理分离：
/// 只读控件永远没有写路径，本控件在锁定态也不安装鼠标捕获。
/// 绘制复用 BenchPlotGeometry 的换算；锁图标、解锁边框、拖拽预览全在本控件内。
/// </summary>
public sealed class BenchEditableGauge : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(BenchEditableGauge),
        new FrameworkPropertyMetadata(0.0,
            FrameworkPropertyMetadataOptions.AffectsRender
            | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(BenchEditableGauge),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(BenchEditableGauge),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsUnlockedProperty = DependencyProperty.Register(
        nameof(IsUnlocked), typeof(bool), typeof(BenchEditableGauge),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    // ... CLR 包装属性

    /// <summary>把控件内坐标换算成值，夹到 [Min, Max]。半圆表盘按角度换算。</summary>
    internal double ValueAtPoint(Point p)
    {
        var center = new Point(ActualWidth / 2, ActualHeight);
        var radius = Math.Min(Math.Min(ActualWidth - 60, ActualHeight * 2), 128) / 2;
        if (!(radius > 0)) return Value;
        var angle = Math.Atan2(center.Y - p.Y, p.X - center.X) * 180 / Math.PI;
        // 半圆：左端 180°，右端 0°。
        var fraction = Math.Clamp((180 - angle) / 180, 0, 1);
        return Minimum + fraction * (Maximum - Minimum);
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));
        // 复用 BenchGauge 的几何绘制（抽出的 internal 静态方法），再叠加锁图标/解锁边框。
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!IsUnlocked) return;   // 锁定：不捕获、不处理
        CaptureMouse();
        Value = ValueAtPoint(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!IsUnlocked || !IsMouseCaptured) return;
        Value = ValueAtPoint(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        ReleaseMouseCapture();
    }
}
```

`BenchEditableBar.cs` 同构，`ValueAtPoint` 按 x 比例换算。

- [ ] **Step 4: 跑测试确认通过**

Run: 同 Step 2。Expected: PASS（3 个）。

- [ ] **Step 5: 反向验证**

把 `OnMouseLeftButtonDown` 里的 `if (!IsUnlocked) return;` 临时删掉，重跑，确认 `Locked_Control_Does_Not_Change_Value_On_Full_Drag` 变红。恢复。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Controls/Bench/BenchEditable*.cs tests/PeakCan.Host.App.Tests/Controls/Bench/BenchEditableGaugeTests.cs
git commit -m "feat(bench): add editable gauge and bar controls with a locked default state"
```

---

### Task 16: 解锁、五路自动锁回、拖拽接线

**Files:**
- Modify: `src/PeakCan.Host.App/Controls/Bench/BenchEditableGauge.cs`
- Modify: `src/PeakCan.Host.App/Controls/Bench/BenchEditableBar.cs`
- Modify: `src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml`
- Test: `tests/PeakCan.Host.App.Tests/Controls/Bench/BenchEditableGaugeTests.cs`

**Interfaces:**
- Consumes: Task 15 的两个控件
- Produces: 解锁/锁回的完整生命周期；XAML 模板按角色选可编辑控件

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void Unlocked_Drag_Changes_Value_And_Captures_Mouse()
{
    RunSta(() =>
    {
        var g = new BenchEditableGauge { Width = 188, Height = 64, Minimum = 0, Maximum = 100, IsUnlocked = true };
        var (window, _) = Host(g);
        Pump();

        g.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
        g.IsMouseCaptured.Should().BeTrue("解锁拖拽必须真的捕获，否则拖出控件就丢手势");
        window.Close();
    });
}

[Fact]
public void Lost_Selection_Locks_Back()
{
    RunSta(() =>
    {
        var g = new BenchEditableGauge { Width = 188, Height = 64, Minimum = 0, Maximum = 100, IsUnlocked = true };
        var (window, _) = Host(g);
        Pump();

        g.IsSelected = false;   // 或面板里对应的锁回入口

        g.IsUnlocked.Should().BeFalse("失去选中必须锁回");
        window.Close();
    });
}

[Fact]
public void Esc_Locks_Back()
{
    RunSta(() =>
    {
        var g = new BenchEditableGauge { Width = 188, Height = 64, Minimum = 0, Maximum = 100, IsUnlocked = true };
        var (window, _) = Host(g);
        Pump();

        g.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(g)!, 0, Key.Escape)
            { RoutedEvent = UIElement.PreviewKeyDownEvent });

        g.IsUnlocked.Should().BeFalse();
        window.Close();
    });
}

[Fact]
public void Unloaded_Locks_Back()
{
    RunSta(() =>
    {
        var g = new BenchEditableGauge { Width = 188, Height = 64, Minimum = 0, Maximum = 100, IsUnlocked = true };
        var (window, _) = Host(g);
        Pump();

        window.Content = null;   // 触发 Unloaded
        Pump();

        g.IsUnlocked.Should().BeFalse("控件被移出树时必须锁回，否则捕获泄漏");
        window.Close();
    });
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `--filter "FullyQualifiedName~BenchEditableGaugeTests"`。Expected: 4 个新测试失败。

- [ ] **Step 3: 实现锁回生命周期**

在两个控件里加（以 Gauge 为例，Bar 同构）：

```csharp
public BenchEditableGauge()
{
    // 锁回路径必须全部覆盖：漏一条就留一个误触窗口。
    Unloaded += (_, _) => Lock();
    IsEnabledChanged += (_, _) => { if (!IsEnabled) Lock(); };
    LostMouseCapture += (_, _) => { /* 只释放拖拽，不强制锁回 */ };
    Loaded += (_, _) => AttachWindowHooks();
}

private Window? _hostWindow;

private void AttachWindowHooks()
{
    _hostWindow = Window.GetWindow(this);
    if (_hostWindow is not null) _hostWindow.Deactivated += OnHostDeactivated;
    PreviewKeyDown += OnPreviewKeyDown;
}

private void OnHostDeactivated(object? sender, EventArgs e) => Lock();
private void OnPreviewKeyDown(object sender, KeyEventArgs e)
{
    if (e.Key == Key.Escape) { Lock(); e.Handled = true; }
}

/// <summary>锁回：释放捕获、取消拖拽、清解锁标志。</summary>
public void Lock()
{
    ReleaseMouseCapture();
    IsUnlocked = false;
}
```

`IsSelected` 由 XAML 侧的卡片选中状态驱动——在 `BenchPanelView.xaml.cs` 里订阅 `BenchCardViewModel.IsSelected` 的变化，把对应控件的 `IsUnlocked` 置 false。

- [ ] **Step 4: XAML 接线**

`BenchPanelView.xaml` 新增两个模板：

```xml
<DataTemplate x:Key="EditableGaugeCardBody">
    <StackPanel>
        <benchctl:BenchEditableGauge Width="188" Height="64"
                                     Value="{Binding Value, Mode=TwoWay}"
                                     Minimum="{Binding Signal.Min, FallbackValue=0}"
                                     Maximum="{Binding Signal.Max, FallbackValue=1}"
                                     IsUnlocked="{Binding IsGraphicallyUnlocked, Mode=TwoWay}" />
        <TextBlock Text="拖动设值" FontSize="9" Visibility="..."/>
    </StackPanel>
</DataTemplate>
```

`BenchCardViewModel` 加 `[ObservableProperty] private bool _isGraphicallyUnlocked;`。

`BenchPanelViewLayoutTests` 的「绘图区唯一可见」断言需要扩展到「控制卡选 Gauge 时渲染 `BenchEditableGauge` 而不是 `BenchGauge`」。

- [ ] **Step 5: 跑测试确认通过**

Run: 同 Step 2。Expected: PASS。

- [ ] **Step 6: 反向验证**

把 `Unloaded += (_, _) => Lock();` 删掉，重跑，确认 `Unloaded_Locks_Back` 变红。恢复。

- [ ] **Step 7: 构建 + bench 定向**

Expected: 0 error / 0 warning，全绿。

- [ ] **Step 8: Commit**

```bash
git add src/PeakCan.Host.App/Controls/Bench/ src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml src/PeakCan.Host.App/ViewModels/Bench/BenchCardViewModel.cs tests/PeakCan.Host.App.Tests/Controls/Bench/BenchEditableGaugeTests.cs
git commit -m "feat(bench): unlock gesture with five auto-lock paths"
```

---

### Task 17: 控制卡右键菜单加可编辑形态

**Files:**
- Modify: `src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/Bench/BenchPanelViewLayoutTests.cs`

**Interfaces:**
- Consumes: Task 14 `IsAllowedFor`、Task 15/16 控件
- Produces: `BuildShapeMenu` 的控制卡分支增加「表盘」「填充条」

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void Control_Card_Shape_Menu_Offers_Gauge_And_Bar()
{
    var card = /* 控制卡 */;
    var menu = BenchPanelView.BuildShapeMenu(card);

    var headers = menu.Items.OfType<MenuItem>().Select(i => i.Header.ToString()).ToArray();
    headers.Should().Contain(new[] { "表盘", "填充条" });
}

[Fact]
public void Control_Card_Gauge_Item_Disabled_When_Range_Invalid()
{
    var card = /* 控制卡，信号 Min==Max==0 */;
    var menu = BenchPanelView.BuildShapeMenu(card);

    var gauge = menu.Items.OfType<MenuItem>().Single(i => (string?)i.Header == "表盘");
    gauge.IsEnabled.Should().BeFalse("量程无效时无法把鼠标位置换算成值");
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `--filter "FullyQualifiedName~BenchPanelViewLayoutTests"`。Expected: `Control_Card_Shape_Menu_Offers_Gauge_And_Bar` 失败。

- [ ] **Step 3: 实现**

`BuildShapeMenu` 的 `else` 分支（控制卡）追加：

```csharp
root.Items.Add(ShapeItem(card, "表盘", BenchControlKind.Gauge));
root.Items.Add(ShapeItem(card, "填充条", BenchControlKind.Bar));
```

`ShapeItem` 的 `needsRange` 已包含 Gauge/Bar，无需改。

- [ ] **Step 4: 跑测试确认通过**

Run: 同 Step 2。Expected: PASS。

- [ ] **Step 5: 跑 bench 定向 + 构建**

Expected: 0 error / 0 warning，全绿。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml.cs tests/PeakCan.Host.App.Tests/Views/Bench/BenchPanelViewLayoutTests.cs
git commit -m "feat(bench): offer editable gauge and bar forms on control cards"
```

---

## 收尾

### Task 18: 全 bench 定向验证与文档收口

**Files:**
- Modify: `docs/superpowers/specs/2026-11-29-bench-instrument-phase2-design.md`（状态改为「已实现」）

- [ ] **Step 1: 跑 bench 定向全绿**

```bash
dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj -v q --nologo 2>&1 | tail -5
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Bench" 2>&1 | tail -15
```
Expected: 0 error / 0 warning；全部通过。**不跑全量。**

- [ ] **Step 2: 逐条对照 spec §10 的 18 条验收**

对每条标注：已由哪个测试覆盖 / 需人工手测。第 18 条（手测）单独列出。

- [ ] **Step 3: 更新 spec 状态**

把 spec 头部的「状态：草案（第 2 版…）」改为「状态：已实现（2026-XX-XX）」。

- [ ] **Step 4: Commit**

```bash
git add docs/superpowers/specs/2026-11-29-bench-instrument-phase2-design.md
git commit -m "docs(bench): mark phase 2 spec as implemented"
```

---

## 自审记录

**Spec 覆盖检查**（逐节对照）：

| spec 节 | 覆盖 Task |
|---|---|
| §3.1 布局 schema v3 | 2 |
| §3.1b 槽位权威来源 | 6 |
| §3.2 版本兼容 + 备份 | 3 |
| §3.3 同报文约束与失效 | 6（失效部分） |
| §4.1 / §4.1b 多缓冲与原子替换 | 4 |
| §4.2 逐信号采样 | 5 |
| §4.3 分配口径 | 7（图例与多线）+ 18（预算测试在 7 里） |
| §5.1 DP 与可测试性接口 | 9（TimeAtX/XAtTime/ApplyWheelAt） |
| §5.2 缩放与退出跟随 | 9 |
| §5.3 平移与边界 | 10 |
| §5.4 图例与游标 | 7（常驻图例与退化）+ 11（游标读数） |
| §6.1 资源结构 | 12 |
| §6.2 切换机制 | 13 |
| §6.3 持久化 | 13 |
| §6.4 叠加线配色 | 7 + 13 |
| §7.1 读写隔离 | 15 |
| §7.2 解锁与五路锁回 | 16 |
| §7.3 谓词与测试迁移 | 14 |
| §7.5 右键菜单 | 17 |
| §8 测试策略 | 各 Task 的测试步骤 |
| §10 验收 18 条 | 18 |

**缺口**：spec §4.3 的「分配预算测试」已补进 Task 7 的测试步骤（见 Task 7 Step 2 末尾的 `Plan_Allocation_Scales_Linearly_Not_Quadratically`）。

**类型一致性检查**：`TrendBuffers` / `TrendSignalNames` / `TrendSignals` / `SetOverlaySignals` / `ResolveTrendSignals` / `IsAllowedFor` / `TimeAtX` / `XAtTime` / `ApplyWheelAt` / `PanBy` / `ResetView` / `VisibleWindow` / `ValueAt` / `ValueAtPoint` / `IsUnlocked` / `Lock` / `BuildOverlayMenu` / `BuildOverlayMenuFor` / `InstrumentPaletteSwitcher.Apply` — 各 Task 定义与引用一致。

**风险**：Task 5 的测试依赖 `BenchPanelHarness` 新增三个辅助方法（`AddTrendCardWithOverlay` / `PushMuxBaseline` / `ReloadDbcWithSignalShift`）。若 harness 的现有结构不支持，实现者需先扩展 harness——这是测试基础设施改动，不算跑偏。
