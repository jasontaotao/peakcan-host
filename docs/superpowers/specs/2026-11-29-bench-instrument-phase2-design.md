# 台架面板仪表控件二期（Bench Instrument Controls Phase 2）设计

- 日期：2026-11-29
- 状态：草案（第 1 版）
- 目标项目：`peakcan-host`
- 关联：`2026-11-28-bench-instrument-controls-design.md`（一期，已合入 main，`62bac53e`）
- 前置：一期已交付 `BenchGauge` / `BenchBar` / `BenchTrendPlot` 三个只读图形控件、`BenchTextCache`、四态显示、命中测试全覆盖

## 1. 背景与目标

一期 §13 留了四项「后续」：控制卡图形化设值、仪表主题与配色、趋势时间轴缩放与游标、多信号叠加。本文档实现这四项。

四项不是并列关系，耦合程度不同：

| 项 | 依赖 | 风险 |
|---|---|---|
| ④ 多信号叠加 | 改数据模型（缓冲从一卡一缓冲变一卡多缓冲） | 中：触碰 §9.2 零逐拍分配 |
| ③ 趋势缩放 + 游标 | 依赖 ④（游标要读 N 条线） | 中：改 `WindowMs` 语义、新增鼠标交互 |
| ② 仪表配色方案 | 独立 | 低：只加资源字典与绑定 |
| ① 控制卡图形化设值 | 独立，但给「故意只读」的控件加写路径 | **高**：误触会在台架误发 |

**实现顺序必须是 ④ → ③ → ② → ①**，风险递增。前一项稳定后再碰下一项。

**目标**

1. 趋势卡可叠加同一报文内最多 4 个信号，共用一张图、一套 Y 轴。
2. 趋势图支持滚轮缩放时间窗与悬停游标读数；窗口大小持久化，平移位置不持久化。
3. 提供 3 套仪表配色方案，可切换，选择持久化。
4. 控制卡可选表盘/填充条形态并可拖拽设值，带卡片级解锁防护。

**非目标**

- 不做跨报文叠加（量程不可比，采样源不同）。
- 不做全局明/暗主题切换（那是另一个量级：要审计全应用硬编码颜色）。
- 不做每卡自定义颜色。
- 不做自动量程、对数轴、图例拖拽。
- 不改动发送、武装、基线回填、周期调度任何语义。

## 2. 现状事实（2026-11-29 实测）

| 位置 | 现状 |
|---|---|
| `Models/Bench/BenchPanelLayout.cs:26` | `BenchPanelCard(Role, MessageName, SignalName, OriginalMessageId, ControlKind)` — 一卡一信号 |
| `ViewModels/Bench/BenchCardViewModel.cs:151` | `public BenchTrendBuffer TrendBuffer { get; }` — 引用恒定，视图绑 `TrendRevision` |
| `Models/Bench/BenchTrendBuffer.cs` | 单信号环形缓冲，容量 1024，`CopyTo(Span)` 最旧在前 |
| `Controls/Bench/BenchTrendPlot.cs:72` | `WindowMs` DP 默认 `30_000L`，`AffectsRender`，但**没有任何代码修改它** |
| `Controls/Bench/BenchTrendPlot.cs:101` | `LineBrush` / `StaleLineBrush` 两个 DP，单线 |
| `Controls/Bench/BenchTrendPlot.cs:58` | `_reused` 复用数组，`BuildTrendPlan` 内 `CopyTo` — 零逐拍分配的实现 |
| `Services/Bench/BenchPanelStore.cs:18` | `CurrentVersion = 2`；`Version > CurrentVersion` 或 `< 1` → 整体重置 |
| `Themes/Colors.xaml` | 单份静态 `ResourceDictionary`，无主题切换机制；`BenchGauge`/`BenchBar` 的颜色已全部是 DP |
| `Views/Bench/BenchPanelView.xaml.cs:19-20` | `_feedbackTimer` / `_statusTimer` 在**视图**里，控件本身无定时器 |
| `tests/.../BenchGaugeTests.cs:123` | `Mouse_Input_Does_Not_Change_Value` — §4.2 只读钉死测试 |
| `tests/.../Themes/NoRawColorGuardTests.cs:16` | `TokenizedFiles` 硬编码清单；`Colors.xaml` 不在其中（它是颜色来源） |
| `ViewModels/Bench/BenchCardViewModel.cs:333` | `[ObservableProperty] private double _value;` → `OnValueChanged` → `RaiseChange` → `ValueOrArmChanged` |

## 3. 数据模型（④ 的地基）

### 3.1 布局 schema v3

```csharp
public sealed record BenchPanelCard(
    BenchCardRole Role,
    string MessageName,
    string SignalName,                          // 主信号：卡片身份，不改为列表
    uint OriginalMessageId,
    BenchControlKind? ControlKind = null,
    IReadOnlyList<string>? OverlaySignals = null);   // 附加信号，不含主信号；null = 无叠加

public sealed record BenchPanelLayout(
    int PeriodMs,
    IReadOnlyList<BenchPanelCard> Cards,
    IReadOnlyDictionary<string, ushort> MuxBranches,
    IReadOnlyList<string> StoppedGroups,
    IReadOnlyList<string> CollapsedGroups,
    string? PaletteName = null,                 // 仪表配色方案；null = 默认方案
    long? TrendWindowMs = null);                // 趋势默认窗口；null = 30000
```

**为什么保留 `SignalName` 而不是改成列表**：卡片身份、去重、失配重绑、`_slots` 槽位、删除路径全部按 `(MessageName, SignalName)` 走。改成列表要动这些全部路径，风险与收益不成比例。主信号 + 附加列表表达力等价，且 v2 文件读进来 `OverlaySignals = null` 天然就是单信号，**不需要写迁移代码**。

**`TrendWindowMs` 放在 layout 根而非 card**：缩放是「面板级观察习惯」，不是单卡属性。若用户有 10 张趋势卡，逐卡存窗口大小会让布局文件膨胀且行为难解释。放在根，所有趋势卡共用默认窗口，用户可临时对单卡缩放（不落盘）。

### 3.2 版本兼容

`CurrentVersion` 2 → 3。

- **v2 文件读入**：`file.Version == 2` 仍在 `[1, 3]` 区间内，正常读取；`OverlaySignals` / `PaletteName` / `TrendWindowMs` 缺失 → null → 单信号 + 默认配色 + 30s 窗口。**不重置。**
- **v3 文件被旧程序打开**：旧程序 `CurrentVersion == 2`，`Version 3 > 2` → 整体重置为空。这是可接受的降级：旧程序无法理解叠加信号，静默丢弃不如明确重置。**必须在 release note 里写明。**
- `CardFile` 新增 `OverlaySignals` 字段；序列化时 null 不写出（`DefaultIgnoreCondition` 已是 `Never`，需显式判空跳过，否则 v2 兼容文件里会多出 `"overlaySignals": null`——可接受，但读入端必须容忍 null）。

### 3.3 同报文约束

`OverlaySignals` 里的每个信号名必须存在于**同一 `MessageName` 的报文**内。违反时：

- 加载阶段（`RebuildFromLayout`）：该信号名被忽略，卡片降级为少一条线，组头/卡头提示「叠加信号 X 不在报文 Y 内」。**不静默丢弃，也不重置整卡。**
- 运行期（用户从右键菜单加叠加信号）：菜单只列同一报文的信号，越界路径不存在。

## 4. 多信号趋势缓冲

### 4.1 从「一卡一缓冲」到「一卡一信号一缓冲」

```csharp
// BenchCardViewModel
public IReadOnlyList<BenchTrendBuffer> TrendBuffers { get; }   // 引用恒定，构造时建好
public IReadOnlyList<string> TrendSignalNames { get; }         // 与 TrendBuffers 同序，主信号在 [0]
public int TrendLineCount => TrendBuffers.Count;
```

**关键约束：两个列表在构造时一次性建好，之后只 `Append`/`Clear` 元素，永不增删。**

理由：`BuildTrendPlan` 每拍遍历缓冲。若列表可增删，控件要么每拍查字典（分配 + 慢），要么在增删时重建（打破 §9.2）。构造期定死线数后，控件按索引遍历，零查表。

代价：**运行期不能增删叠加信号**。用户改叠加信号 → 卡片重建（保留 `Value`/`IsArmed`/反馈），趋势历史清空。这与现有「DBC 重载改信号定义 → 清趋势」同一语义（一期 §5.4 第 2 条），不引入新概念。

### 4.2 采样

`RefreshFeedback` 的 `SampleTrends` 改为遍历每张趋势卡的**全部**缓冲：

```csharp
private static void SampleTrend(
    BenchCardViewModel card, bool hasValue, double value, long nowMs)
{
    if (card.EffectiveControlKind != BenchControlKind.Trend) return;
    var usable = hasValue && !card.IsMismatched;
    var drawable = usable && double.IsFinite(value);
    // 主信号用传入值；附加信号各自从该报文的反馈快照里取。
    // 附加信号取不到值（分支未激活 / 不可解码 / 快照缺该信号）时按缺口采样。
    for (var i = 0; i < card.TrendBuffers.Count; i++)
    {
        var (hasLine, lineValue) = i == 0
            ? (drawable, value)
            : ResolveOverlaySample(card, i);
        card.TrendBuffers[i].Append(nowMs, hasLine ? lineValue : double.NaN, hasLine);
    }
    card.NoteTrendSample(drawable, nowMs);   // 主信号的「最后有效样本」语义不变
    card.NotifyTrendRevision();
}
```

`ResolveOverlaySample` 从同一组的报文快照解码附加信号，复用现有 `BenchFrameHub` 快照路径，**不新增订阅**（附加信号与主信号同报文，帧键相同）。

### 4.3 零分配保持

- 控件侧：`_reused` 从一维数组（一期初值 `new BenchTrendSample[256]`，按需扩到 `buffer.Capacity`）改为**每线一个复用数组** `BenchTrendSample[][]`，构造时按线数分配，永不重建。
- 段收集：`List<TrendSegment>` 每拍 new 一次（现有实现已如此，一期未优化），多线后变成每线一个 `List`。**这是本期新增的分配，必须实测**：4 线 × 10 卡 × 30 Hz = 1200 次/秒的 `List<TrendSegment>` 分配。若实测有影响，改为复用的 `List` 池；但**不预先优化**——一期已记录「WPF 合并失效请求，不承诺固定 30 Hz」。
- **验收方式**：不是断言分配次数为 0（做不到），而是用 `GC.GetAllocatedBytesForCurrentThread()` 在 100 帧稳态渲染前后取差，记录基线数值供后续回归对比。若多线后该数值随线数线性增长且绝对值超过一期单线的 4 倍，才引入池化。

## 5. 趋势缩放与游标（③）

### 5.1 控件新增 DP

```csharp
public static readonly DependencyProperty WindowMsProperty;      // 已有，改为可 TwoWay 绑定
public static readonly DependencyProperty ViewEndMsProperty;     // long?，null = 跟随最新样本
public static readonly DependencyProperty CursorXProperty;       // double，NaN = 无游标
public static readonly DependencyProperty LineBrushesProperty;   // IReadOnlyList<Brush>，null 回落 LineBrush
```

### 5.2 缩放

- `MouseWheel`：`WindowMs` 乘以 0.8 / 1.25（滚上放大、滚下缩小），夹到 `[2_000, 600_000]`（2 秒 ~ 10 分钟）。
- 缩放时**保持光标位置的时间点不动**：算出光标下的时间戳，调整 `ViewEndMs` 使该时间戳仍在光标 x 处。这是示波器的标准手感，不做的话放大时内容会乱跳。
- `WindowMs` 变化通过 TwoWay 绑定写回 VM 的 `TrendWindowMs` → 触发 `SaveLayout()`。

**不引入定时器**：缩放与游标都是纯鼠标事件驱动的 `InvalidateVisual`，符合一期「控件不自带定时器」约束。

### 5.3 平移

- 按住右键拖动（左键留给未来的卡片选中，避免冲突）：改 `ViewEndMs`，夹到 `[最早样本, 最新样本]`。
- 双击：`ViewEndMs = null`，回到跟随最新。
- **平移不持久化**（用户决策）。重开面板永远回到「跟随最新」，避免看到一段冻结的旧曲线（与一期 §5.4「>30 s 重开为空」口径一致）。

### 5.4 游标读数

- `MouseMove` 设 `CursorX`，`MouseLeave` 设 `CursorX = NaN`。
- `OnRender` 在数据层之上画一条竖线 + **固定位置图例**（不是浮动标签）。

为什么用固定图例：卡宽只有 188px，4 条线的浮动标签必然互相遮挡。图例放在绘图区左上角，每行 `名称 值`，随游标 x 更新。游标不在时图例显示「最近样本」的值（与读数行一致），这样图例位置恒定、不跳动。

- 读数取「时间戳最接近游标 x 的样本」，不是「最近一个样本」——缩放后两者不同。
- `HasValue == false` 的线显示「—」。
- 图例文本走 `BenchTextCache`，键含游标 x 量化值（按像素取整，避免每个亚像素移动都重建）。

**新增分配风险**：游标移动时每帧重建最多 4 条 `FormattedText`。缓存键按像素取整后，鼠标扫过 188px 最多产生 188×4 个条目——超过 `BenchTextCache.MaxEntries = 32` 会频繁淘汰。**处理**：游标图例使用独立的 `BenchTextCache`，上限提到 64；或不用缓存直接构建（4 条/帧，仅在鼠标移动时）。本期选择**不用缓存直接构建**，因为鼠标静止时不重建，实测开销可忽略；并在 spec 中记录若实测有影响再引入缓存。

## 6. 仪表配色方案（②）

### 6.1 资源结构

新增 `Themes/InstrumentPalettes.xaml`：

```xml
<ResourceDictionary>
  <!-- 每套方案是一组同 key 的画笔；切换 = 替换合并字典里的这一项 -->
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
  <ResourceDictionary x:Key="InstrumentHighContrast"> ... </ResourceDictionary>
  <ResourceDictionary x:Key="InstrumentSoft"> ... </ResourceDictionary>
</ResourceDictionary>
```

**这个文件是颜色来源，与 `Colors.xaml` 同级，不进 `NoRawColorGuardTests.TokenizedFiles`。** 守卫的对象是「使用颜色的视图」，不是「定义颜色的字典」。

### 6.2 切换机制

用 `DynamicResource`，不用 VM 逐卡推 brush：

```xml
<bench:BenchGauge NeedleBrush="{DynamicResource InstrumentGaugeNeedle}"
                   AxisBrush="{DynamicResource InstrumentGaugeArc}"
                   StaleArcBrush="{DynamicResource InstrumentStale}" ... />
```

切换方案 = 从 `App.Resources.MergedDictionaries` 里移除旧的 `InstrumentPalette` 字典、加入新的。所有卡片自动更新，VM 零改动。

**与 `BenchTextCache` 的交互**：缓存键已含 `brush`（引用比较）。换画笔后 `ReferenceEquals` 失败 → 静态层重建一次。这是正确行为，不需要额外处理。

**测试影响**：`BenchPanelViewRenderingTests` 里现有断言用 `window.FindResource("TextDisabled")` 取令牌。新方案下 `InstrumentTrend1` 等 key 在合并字典里，`FindResource` 仍可解析。

### 6.3 持久化

`BenchPanelLayout.PaletteName`。加载时：名字不认识 → 回落 `InstrumentClassic` 并提示，**不重置整面板**（与一期「未知 controlKind 只降级该卡」同一原则）。

### 6.4 叠加线配色

`LineBrushes` 取 `InstrumentTrend1..4` 的前 N 个。**N 上限 4**（用户决策）：主信号 + 最多 3 条附加。加第 5 个时右键菜单该项禁用，并在菜单里说明原因。

## 7. 控制卡图形化设值（①）

### 7.1 读写物理隔离

**不给 `BenchGauge`/`BenchBar` 加 `IsEditable` 开关。** 新增两个独立控件：

- `BenchEditableGauge` / `BenchEditableBar`：`FrameworkElement`，**组合**同一绘制核心（`BenchPlotGeometry`、以及从只读控件抽出的 `BuildGaugePlan`/`BuildRenderPlan` 纯函数）。
- 只读控件 `BenchGauge`/`BenchBar` 的绘制代码抽成共享的 internal 静态方法后，**行为一行不改**；一期 §4.2 的 `Mouse_Input_Does_Not_Change_Value` 原样保留并继续有效。

理由：给只读控件加开关，会让 §4.2 的测试从「拖拽不改值」退化为「`IsEditable == false` 时拖拽不改值」——防护从物理不可能变成靠标志位维持。分离后只读控件**永远没有写路径**。

### 7.2 卡片级解锁

- 控制卡选表盘/填充条时，图形区右上角显示锁图标（`InstrumentLock`）。
- 锁定态：**不安装任何鼠标捕获**（不是「装了但不响应」）。`OnMouseLeftButtonDown` 直接返回，物理上不可能拖。
- 点击锁图标 → 解锁：边框高亮（`Accent`），显示「拖动设值」提示。
- 拖动：把鼠标 x/y 换算成值，`Math.Clamp` 到 `[Min, Max]`，写 `card.Value` → 走现有 `OnValueChanged` → `RaiseChange` → `ValueOrArmChanged` → 重新发布计划。
- **自动锁回**：抬手 / 失焦 / `Esc` / 卡片失去 `IsSelected` / 面板失活。
- 解锁状态**不持久化**：每次启动都锁着。与既有「武装不跨进程」（一期 D5）同一原则。

### 7.3 形态与角色相容性

`BenchControlKindResolver` 的规则调整：

- `Gauge` / `Bar` 从「只读图形」变为「**双向**」：控制卡选它们是**可编辑**形态，监视卡选它们是只读形态。同一个枚举值，行为由**角色**决定。
- `Trend` 仍只读（趋势曲线没有「拖拽设值」的语义）。
- 改为单一谓词 `IsAllowedFor(role, kind)`，取代 `IsWritable` / `IsGraphical` / `IsCompatible` 三者：

```csharp
public static bool IsAllowedFor(BenchCardRole role, BenchControlKind kind) => role switch
{
    BenchCardRole.Ctrl => kind is Toggle or Enum or Slider or Numeric or Gauge or Bar,
    BenchCardRole.Mon  => kind is Gauge or Bar or Trend,
    _ => false,
};
```

**必须同步改一期测试，且不能靠删断言通过**（这是本期最容易做成「假绿」的一处）：

| 一期测试 | 现状断言 | 本期处置 |
|---|---|---|
| `IsWritable_Covers_Four_Form_Controls` | `IsWritable(Gauge) == false`、`IsWritable(Bar) == false` | **整个测试删除**，改由 `IsAllowedFor_Matches_Role` 覆盖：`IsAllowedFor(Ctrl, Gauge) == true`、`IsAllowedFor(Mon, Gauge) == true` |
| `IsGraphical_Covers_Three_Read_Only_Controls` | `IsGraphical(Gauge) == true` | 同样删除；语义已由 `IsAllowedFor` 按角色表达 |
| `IsCompatible_Rejects_Cross_Role_Forms` | `IsCompatible(Ctrl, Gauge) == false` | **改为** `IsAllowedFor(Ctrl, Gauge) == true`（这是本期行为变更的核心断言，必须显式翻转，不能删） |

「只读」这个性质在本期之后不再由 resolver 表达，而是由**控件类型**表达（`BenchGauge` 只读、`BenchEditableGauge` 可写）。因此：

- 一期 `BenchGaugeTests.Mouse_Input_Does_Not_Change_Value` **保留不动**——它钉的是控件行为，仍然成立。
- 新增 `IsAllowedFor` 的角色矩阵测试，覆盖 7 种形态 × 2 种角色 = 14 个组合的完整真值表，而不是只测变更点。

### 7.4 一期只读测试的处置

`BenchGaugeTests.Mouse_Input_Does_Not_Change_Value` **保留不动**——它测的是 `BenchGauge`，而 `BenchGauge` 仍然只读。新增 `BenchEditableGaugeTests` 测可编辑控件的锁定/解锁/拖拽。两套测试并存，各自钉住各自的契约。

**并新增一条守卫测试**：断言 `BenchEditableGauge` 在**未解锁**状态下，模拟完整拖拽手势后 `Value` 不变——这是本项最关键的安全测试。

### 7.5 右键菜单

`BuildShapeMenu` 的控制卡分支增加两项（「表盘」「填充条」）。这两项在控制卡上代表**可编辑**形态，在监视卡上代表只读形态——菜单文案相同，行为由卡片角色决定。

`ShapeItem` 里现有的「量程无效则禁用」判断（`HasUsableRange`）对两种角色一致：量程无效的可编辑表盘同样无法把鼠标位置换算成值，禁用理由相同。

## 8. 测试策略

| 层 | 覆盖 |
|---|---|
| 模型 | `BenchTrendBuffer` 多缓冲独立推进；`BenchPanelCard.OverlaySignals` 序列化往返 |
| Store | v2 文件读入不重置、叠加信号为 null；v3 往返；未知 `PaletteName` 回落不重置；`Version 4` 被拒 |
| VM | 多信号采样覆盖三条提前返回路径；改叠加信号触发卡片重建且保留值/武装；`TrendWindowMs` 落盘 |
| 控件（纯逻辑） | `BuildTrendPlan` 多线分段互不干扰；游标取「最接近时间戳」而非「最近样本」 |
| 控件（STA） | 滚轮改 `WindowMs` 且光标下时间点不动；右键拖动改 `ViewEndMs`；双击复位；游标 MouseLeave 清除 |
| 渲染 | 4 条线各自颜色来自调色板；切换调色板后颜色变化；图例 4 行不重叠 |
| **安全** | 可编辑控件未解锁时完整拖拽手势不改值；锁定态无鼠标捕获 |
| 守卫 | 一期 `Mouse_Input_Does_Not_Change_Value` 必须仍然绿 |

**禁止像素比对**（一期 §8.4 原则延续）：颜色断言用 `FindResource` 取令牌比较引用，不截图。

## 9. 风险

1. **可编辑控件被误解锁后误发**（最高）。缓解：锁定态不装鼠标捕获；解锁需显式点击锁图标；自动锁回；安全测试钉死「未解锁拖拽不改值」。
1b. **一期测试被「改断言凑绿」而不是按新契约重写**。`IsWritable(Gauge) == false` 这类断言在本期语义下是过时的，但直接删掉或改成 `true` 都能让测试变绿而掩盖「角色矩阵没测全」。缓解：§7.3 的真值表要求 14 个组合全覆盖，且 `IsCompatible(Ctrl, Gauge)` 从 false 翻 true 必须作为显式行为变更记录，不是删除。
2. **多线后零逐拍分配被打破**。缓解：复用数组按线数构造期分配；`List<TrendSegment>` 的每拍分配**实测后**再决定是否池化，不预先优化。
3. **v3 文件被旧程序重置**。缓解：release note 明写；版本号拒绝逻辑本身已保证不会读到半懂的数据。
4. **游标图例在 188px 内放不下 4 行**。缓解：图例字号 9px、每行高度约 12px，4 行 48px，趋势绘图区 56px——**刚好放得下但很挤**。若实测放不下，退化为「只显示主信号读数 + 悬停时逐条高亮」。
5. **缩放后曲线压缩到亚像素**。缓解：`WindowMs` 下限 2s；超出缓冲范围的窗口右侧留白而非拉伸。
6. **`DynamicResource` 在 `DataTemplate` 内的解析时机**。缓解：调色板字典在 `App.Resources` 里合并，早于任何模板实例化；渲染测试断言取到非 null 画笔。
7. **叠加信号与主信号量程差异过大**。同报文信号可能一个是 0..1、一个是 0..65535，共用 Y 轴会让小量程线贴底。缓解：**本期接受**，在卡头提示「量程差异大，Y 轴按主信号量程」。不做归一化（会让读数失真）。

## 10. 验收

1. 趋势卡右键「叠加信号」→ 只能选同一报文内的信号，最多 3 个（共 4 条线）；加第 5 个时该项禁用并说明原因。
2. 4 条线各自颜色不同，来自当前调色板的 `InstrumentTrend1..4`。
3. 滚轮缩放：放大时光标下的时间点不动；`WindowMs` 夹在 2s~10min。
4. 右键拖动平移；双击回到跟随最新。
5. 悬停显示游标竖线 + 图例 4 行读数；移开消失。
6. 关面板重开 → 叠加信号与窗口大小保持；平移位置复位到跟随最新。
7. 切换调色板 → 所有仪表立即换色；重开面板保持。
8. 布局文件 `paletteName` 写成 `"bogus"` → 回落默认配色，**其余卡片与组状态全部保留**。
9. 控制卡右键「形态」→ 可选「表盘 / 填充条」；选中后显示锁图标，拖动不改值。
10. 点锁图标解锁 → 边框高亮；拖动表盘/填充条 → 卡片值跟随变化，反馈行显示差值。
11. 抬手 / 点别处 / Esc → 自动锁回；再次拖动不改值。
12. 监视卡的表盘/填充条仍然完全只读（一期 §4.2 测试仍绿）。
13. v2 布局文件打开 → 不报错、不丢卡、单信号、默认配色、30s 窗口。
14. 定向测试全绿：`--filter "FullyQualifiedName~Bench"`；`dotnet build` 0 error 0 warning。
15. 手测：4 条线的趋势卡 × 10 张，33 ms 刷新下不卡顿；游标跟随流畅。CPU 只作诊断记录，不设跨机器阈值。

## 11. 对既有 spec 的修订

`2026-11-28-bench-instrument-controls-design.md`：

| 位置 | 原文 | 改为 |
|---|---|---|
| §1 非目标 | 「不实现仪表主题切换、趋势曲线的时间轴缩放/平移、多信号叠加。」 | 「上述三项见 `2026-11-29-bench-instrument-phase2-design.md`。」 |
| §1 非目标 | 「不为控制卡提供图形控件：控制卡必须保留可写值控件。」 | 「控制卡的图形形态见 `2026-11-29-bench-instrument-phase2-design.md` §7（可编辑，带解锁防护）。」 |
| §3.1 `IsWritable`/`IsGraphical` | 三个谓词按角色互斥 | 合并为 `IsAllowedFor(role, kind)`；`Gauge`/`Bar` 对两种角色都允许（phase2 §7.3） |
| §4.2 | 「只读：不处理任何鼠标手势，拖拽不会改值」 | 保留，但补一句：「该约束只针对 `BenchGauge`/`BenchBar`/`BenchTrendPlot` 三个只读控件；控制卡的可编辑形态是独立控件（phase2 §7.1）。」 |
| §4.3 布局表 | 「趋势绘图区 56 px」 | 追加：「多线叠加与游标图例复用该高度，不增高。」 |
| §13 后续 | 四项待办 | 全部标记为「见 `2026-11-29-bench-instrument-phase2-design.md`」 |

`2026-11-27-bench-panel-design.md`：

| 位置 | 原文 | 改为 |
|---|---|---|
| §2 非目标 | 「仪表主题、趋势缩放（一期不做）」 | 「见 phase2 spec」 |
| §6 末 | 「布局文件 schema 升为 v2」 | 追加：「phase2 升为 v3，新增 `overlaySignals` / `paletteName` / `trendWindowMs`，v2 文件可直接读取。」 |
