# 台架面板仪表控件二期（Bench Instrument Controls Phase 2）设计

- 日期：2026-11-29
- 状态：已实现（第 2 版设计，按 `docs/superpowers/plans/2026-11-29-bench-instrument-phase2.md` 落地，18 个任务全部完成；v3.71.0 补充了图例悬停显示单位，见 §5.4）
- 目标项目：`peakcan-host`
- 关联：`2026-11-28-bench-instrument-controls-design.md`（一期，已合入 main，`62bac53e`）
- 前置：一期已交付 `BenchGauge` / `BenchBar` / `BenchTrendPlot` 三个只读图形控件、`BenchTextCache`、四态显示、命中测试全覆盖

> **第 2 版修订说明**：第 1 版经三路独立审查（事实核查 / 设计健全性 / 测试策略），修掉 3 条阻塞
> （叠加配置被 `CaptureLayout` 抹掉、附加信号采样拿不到快照、游标图例与验收矛盾）、
> 9 条重要缺陷与 8 处测试假绿风险。本版所有「现状事实」均已逐条回代码核实。

## 1. 背景与目标

一期 §13 留了四项「后续」：控制卡图形化设值、仪表主题与配色、趋势时间轴缩放与游标、多信号叠加。本文档实现这四项。

四项不是并列关系，耦合程度不同：

| 项 | 依赖 | 风险 |
|---|---|---|
| ④ 多信号叠加 | 改数据模型（缓冲从一卡一缓冲变一卡多缓冲） | 中：触碰零逐拍分配约束、改持久化协议 |
| ③ 趋势缩放 + 游标 | 依赖 ④（游标要读 N 条线） | 中：改 `WindowMs` 语义、新增鼠标交互 |
| ② 仪表配色方案 | 独立 | 低：只加资源字典与绑定 |
| ① 控制卡图形化设值 | 独立，但给「故意只读」的控件加写路径 | **高**：误触会在台架误发 |

**实现顺序必须是 ④ → ③ → ② → ①**，风险递增。前一项稳定后再碰下一项。

**每个阶段的独立可交付边界**（中间态必须自己就是可用的，不能等全部做完才有效）：

| 阶段 | 完成后用户能做什么 |
|---|---|
| ④ 完成 | 趋势卡可叠加同报文最多 4 个信号，每条线有**固定的短名 + 颜色标识**（图例区常驻显示），缺口各自断开。此时还没有缩放和游标，但多线本身可读、可区分。 |
| ③ 完成 | 在 ④ 的标识基础上增加缩放、平移、悬停游标读数。**不重做 ④ 的图例布局**——游标只更新数值。 |
| ② 完成 | 三套配色可切换，仪表与多线颜色跟随。 |
| ① 完成 | 控制卡可拖表盘/填充条设值，带解锁防护。 |

**④ 阶段必须先落地图例**：如果 ④ 只画多根线而不给标识，用户无法区分哪条是哪个信号，这个中间态是不可交付的。图例设计见 §5.4。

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
| `Models/Bench/BenchPanelLayout.cs:19` | `BenchPanelCard(Role, MessageName, SignalName, OriginalMessageId, ControlKind)` — 一卡一信号 |
| `ViewModels/Bench/BenchCardViewModel.cs:151` | `public BenchTrendBuffer TrendBuffer { get; }` — 引用恒定，视图绑 `TrendRevision` |
| `Models/Bench/BenchTrendBuffer.cs` | 单信号环形缓冲，容量 1024，`CopyTo(Span)` 最旧在前 |
| `Controls/Bench/BenchTrendPlot.cs:72` | `WindowMs` DP 默认 `30_000L`，`AffectsRender`；**生产路径无人写它**（测试里有多处显式赋值） |
| `Controls/Bench/BenchTrendPlot.cs:101,105` | `LineBrush`（:101）/ `StaleLineBrush`（:105）两个 DP，单线 |
| `Controls/Bench/BenchTrendPlot.cs:58,220` | `_reused` 初值 256；扩容触发条件是 `_reused.Length < buffer.Count`（不是 `< Capacity`），一次扩到 `buffer.Capacity` |
| `Controls/Bench/BenchTrendPlot.cs:234,311` | **每帧分配**：每段一个 `StreamGeometry`、一个 `List<Point>`、一个 `List<TrendSegment>`，外加 `new Pen`。一期的「零分配」只覆盖样本拷贝，不含几何 |
| `Services/Bench/BenchPanelStore.cs:18,83` | `CurrentVersion = 2`；`Version > CurrentVersion` → `Load` 返回 `Empty` 并置 `WasReset`，**但不立即覆盖磁盘文件**；覆盖发生在之后任何一次 `SaveLayout()`（:167 无条件写 `CurrentVersion`） |
| `ViewModels/Bench/BenchPanelViewModel.cs:1421` | `CaptureLayout` 重建 `BenchPanelCard` 时**只传 5 个字段**，不复制未来新增的叠加字段 — 新字段必须在这里显式带上，否则保存即丢 |
| `ViewModels/Bench/BenchPanelViewModel.cs:452` | `OnCardChanged`：`ClearGroupError` → `RefreshPlan` → `RefreshStartCommand` → `ArmChanged`。**每次值变化都全跑**，拖拽连续写值会连续触发 |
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

### 3.1b 叠加配置的权威来源与完整协议（阻塞修订）

**问题**：`CaptureLayout`（`BenchPanelViewModel.cs:1421`）对已物化卡片重建 `BenchPanelCard` 时只传 5 个字段。只给 VM 加字段而不改这里，**用户配好的叠加信号会在下一次任何保存操作后消失**（改值、改武装、移卡、删卡都会触发 `SaveLayout`）。

**协议**：`Slot.Saved` 是叠加配置的唯一权威来源。任何改动必须原子地同时更新 `Slot.Saved` 与 `Slot.Card`，并保持 `_slots` 索引不变。

必须逐处落实的路径：

| 路径 | 要求 |
|---|---|
| `CaptureLayout` | 从 `Slot.Saved` 带上 `OverlaySignals`，不得从卡片状态重新推导 |
| `RebuildFromLayout` | 建卡时传入并校验叠加信号；越界信号忽略并记提示 |
| `MaterializeUnmatchedSlots` | 同 `RebuildFromLayout` |
| `HandleDbcLoaded` | 对**每条**附加信号执行定义变化 / 缺失 / 恢复三种判定，不能只处理主信号 |
| `Remove(card)` | 槽位移除时一并清理叠加配置，不留孤儿 |
| 卡片替换（见 §4.1b） | 保留 `Value` / `IsArmed` / 反馈状态 / `UserControlKind`，重挂事件，`SelectedCard` 指向新实例 |

**禁止**用构造器的 `InitialValue` 重新推导设值——那会把用户设的值覆盖成反馈值。

**`TrendWindowMs` 放在 layout 根而非 card**：缩放是「面板级观察习惯」，不是单卡属性。若用户有 10 张趋势卡，逐卡存窗口大小会让布局文件膨胀且行为难解释。放在根，所有趋势卡共用默认窗口，用户可临时对单卡缩放（不落盘）。

### 3.2 版本兼容

`CurrentVersion` 2 → 3。

- **v2 文件读入**：`file.Version == 2` 仍在 `[1, 3]` 区间内，正常读取；`OverlaySignals` / `PaletteName` / `TrendWindowMs` 缺失 → null → 单信号 + 默认配色 + 30s 窗口。**不重置。**
- `CardFile` 新增 `OverlaySignals` 字段；读入端必须容忍 null 与缺失。

**v3 文件被 v2 程序打开 —— 这是本期最严重的持久化风险（阻塞修订）**

第 1 版把这条写成「明确重置、可接受」，是错的。真实链路：

1. v2 程序 `Load` 读到 `version: 3` → 返回 `Empty` + `WasReset = true`（`BenchPanelStore.cs:83`）；
2. **磁盘文件此刻还在，没被覆盖**；
3. 用户在新旧版本间任何一次操作（改值 / 改武装 / 移卡）触发 `SaveLayout()`；
4. `Save`（`:167`）无条件写 `Version = 2` 与**空布局** → **v3 文件被永久覆盖**；
5. 用户升级回新版，叠加配置、卡片、组状态**全部丢失**。

release note 挡不住这条。必须做代码级防护：

- `Save` 前检查现有文件版本：若 `existing.Version > CurrentVersion`，**拒绝覆盖**，把原文件复制为 `<path>.v<version>.bak` 再继续；
- 更稳妥的备选：旧版读到更高版本时置只读模式，不自动保存空布局。**本期选前者**（改 `Save` 加一次前置读，成本低）。

**测试**：必须有一条测试断言「v2 程序打开 v3 文件后，即使触发保存，v3 文件内容仍可从 `.bak` 完整恢复」。

**这个守卫的保护范围（终审 P0-17 修订）**：备份逻辑写在**新版本**的 `Save` 里，
因此它只保护「**已安装了本版本的**程序打开**更高版本**文件」这一种情形
（如 v3 程序打开 v4 文件）。对于**已经发布的旧二进制**（v2 程序）打开 v3 文件，
v2 的 `Save` 里根本没有这段代码，任何本期的改动都无法追溯生效——
唯一缓解是发布说明要求「升级前先导出/备份布局」，以及本文档如实记录这一限制。
验收 #14 的测试用 `version: 99` 模拟「更新的文件」，测的是守卫本身，不是 v2 程序。

### 3.3 同报文约束与失效处理

`OverlaySignals` 里的每个信号名必须存在于**同一 `MessageName` 的报文**内。违反时：

- 加载阶段（`RebuildFromLayout`）：**槽位保留**（不删名、不降级线数），该线持续写缺口，卡头提示「叠加信号 X 不在报文 Y 内」。**不静默丢弃，也不重置整卡。**（第 1 版此处写「降级为少一条线」，与下方修订段的「槽位保留」矛盾，已按修订段改正——删了槽位信号恢复后无法复位。）
- 运行期（用户从右键菜单加叠加信号）：菜单只列同一报文的信号，越界路径不存在。

**失效不能只在加载阶段处理（重要修订）**：DBC 热重载后，附加信号可能消失、定义变化、或重新出现。因此附加信号的槽位模型是「**固定槽位 + 可变的解码定义**」：

- 构造期定死的是**槽位数量与持久化信号名**，不是永远不变的定义；
- 定义缺失时，该槽位持续写缺口并在卡头显示原因，**不删除槽位**（删了就无法在信号恢复时复位）；
- 定义变化（值域不可比）时，只清该槽位的缓冲；
- 同名定义恢复后，重新绑定并继续采样。

## 4. 多信号趋势缓冲

### 4.1 从「一卡一缓冲」到「一卡一信号一缓冲」

```csharp
// BenchCardViewModel
public IReadOnlyList<BenchTrendBuffer> TrendBuffers { get; }   // 引用恒定，构造时建好
public IReadOnlyList<string> TrendSignalNames { get; }         // 与 TrendBuffers 同序，主信号在 [0]
public int TrendLineCount => TrendBuffers.Count;
```

**关键约束：两个列表在构造时一次性建好，之后只 `Append`/`Clear` 元素，永不增删。**

理由：`BuildTrendPlan` 每拍遍历缓冲。若列表可增删，控件要么每拍查字典（分配 + 慢），要么在增删时重建（打破零分配）。构造期定死线数后，控件按索引遍历，零查表。

### 4.1b 改叠加信号不重建整张卡（重要修订）

第 1 版说「改叠加信号 → 卡片重建」。这混淆了两件事：**缓冲列表不可变**（合理）与**卡片必须换实例**（不必要且有害）。卡片还承载身份、设值、武装、反馈和发送计划；换实例会牵连选中态、事件订阅、槽位索引和反馈恢复，是 §3.1b 那堆协议问题的根源。

改为在 VM 上提供原子替换：

```csharp
/// 一次性替换叠加信号集合与配套缓冲。卡片实例、身份、设值、武装、反馈全部不变。
/// 仅在 UI 线程调用；调用方负责先校验信号存在于同报文内。
internal void SetOverlaySignals(IReadOnlyList<string> overlayNames);
```

实现要点：
- 一次性构造新的 `TrendBuffers` / `TrendSignalNames` 数组后整体替换引用，不在旧数组上增删；
- 替换后 `OnPropertyChanged(nameof(TrendBuffers))` + `NotifyTrendRevision()`，视图重绑；
- 清空全部趋势历史（值域可能变，旧样本不可比），与一期 §5.4 第 2 条同一语义；
- 同步更新 `Slot.Saved.OverlaySignals`（§3.1b）。

### 4.2 采样（阻塞修订）

**第 1 版的代码不可实现。** 现有 `SampleTrend` 是 `private static (card, hasValue, value, nowMs)` —— 值由调用方算好传入，附加信号不是卡片，拿不到值。更严重的是，第 1 版让主信号的状态决定全部线：主信号分支未激活时直接 `continue`，附加线会**一起写缺口**，即使它属于激活分支且可解码。

采样单位从「卡」改为「（卡，信号）对」，且必须显式传入组级上下文（快照、mux、停更态），不能靠重读 hub——重读可能拿到下一帧，破坏同帧一致性。

```csharp
// 组级上下文一次算好，传给该组所有趋势卡
private readonly record struct FrameContext(
    ReadOnlyMemory<byte> Data, int MuxRaw, bool Stale, long AgeMs, long NowMs);

// 组有快照时：
private static void SampleTrendWithFrame(BenchCardViewModel card, in FrameContext ctx)
{
    if (card.EffectiveControlKind != BenchControlKind.Trend) return;

    for (var i = 0; i < card.TrendBuffers.Count; i++)
    {
        var (drawable, value) = ResolveLine(card, i, ctx);
        card.TrendBuffers[i].Append(ctx.NowMs, drawable ? value : double.NaN, drawable);
    }
    // 卡片反馈与「最后有效样本」只由主信号决定（第 0 条线）。
    var (mainDrawable, _) = ResolveLine(card, 0, ctx);
    card.NoteTrendSample(mainDrawable, ctx.NowMs);
    card.NotifyTrendRevision();
}

// 每条线走完全相同的判定链，主信号与附加信号无分叉
private static (bool Drawable, double Value) ResolveLine(
    BenchCardViewModel card, int index, in FrameContext ctx)
{
    var signal = card.TrendSignals[index];          // 固定槽位的当前定义，可能为 null（失配）
    if (signal is null) return (false, 0);          // 失配：缺口
    if (signal.IsMultiplexed && signal.MultiplexValue != ctx.MuxRaw) return (false, 0);
    if (!BenchCyclicScheduler.CanDecode(signal, ctx.Data.Span)) return (false, 0);
    if (ctx.Stale) return (false, 0);               // 停更：同一帧同一 ageMs，全组一致
    var decoded = SignalDecoder.Decode(ctx.Data.Span, signal);
    return double.IsFinite(decoded) ? (true, decoded) : (false, 0);
}
```

**三条提前返回路径（无 DBC / 无通道 / 无快照）**：全部线统一写缺口，走 `SampleTrendsGap(groups, nowMs)`，不调用 `ResolveLine`。

**主信号的状态不传染给附加线**：`ResolveLine` 对每条线独立判定。主信号因分支未激活而缺口时，附加信号若属于激活分支照常采样——这是本期修正的核心。

**不新增订阅**成立：附加信号与主信号同报文，帧键相同，`BenchFrameHub` 订阅本来就是帧级的。

### 4.3 分配口径修订（重要修订）

第 1 版声称「零逐拍分配」，并建议只测 `List<TrendSegment>`。**这是错的**——实际每帧还分配：

- 每段一个 `StreamGeometry`（`BenchTrendPlot.cs:252`）；
- 一个 `List<Point>`、一个 `List<TrendSegment>`（`:234-235`）；
- 一个 `Pen`（`OnRender:311`）；
- 每段一个 `TrendSegment` 记录。

缺口越多，geometry 越多。只池化 `List` 解决不了主要分配。

**本期的口径改为两条分开的约束**：

| 约束 | 内容 | 如何验 |
|---|---|---|
| **样本拷贝与缓冲管理零分配** | `CopyTo` 到复用数组、缓冲遍历本身不分配 | 对 `BuildTrendPlan` 纯函数测：预热后连调 100 次，`GC.GetAllocatedBytesForCurrentThread()` 差值应**不随样本数线性增长**（样本数据固定） |
| **几何分配按线数线性** | 每段一个 `StreamGeometry` 是现状，不追求消除 | 测「4 线的分配 ≤ 1 线的 4 倍 + 固定容差」；**不测绝对值为 0** |

**测法必须收窄到纯函数**，不能在 STA 渲染链路上测：`GC.GetAllocatedBytesForCurrentThread()` 在离屏 Window 里混入 Dispatcher、绑定、测试框架自身的分配，读数不可归因；`StreamGeometry` 的部分原生资源分配还在渲染线程，当前线程看不到。

**不预先池化几何**。若实测发现多线后帧率明显下降，再单独立项做几何复用；本期只记录数值。

**若产品要求严格「零分配」，必须在本文档里明确修订一期 §9.2 的措辞**——现状已经做不到，继续声称会让后续实现者误判。

## 5. 趋势缩放与游标（③）

### 5.1 控件新增 DP 与可测试性接口

```csharp
// DP
public static readonly DependencyProperty WindowMsProperty;      // 已有，改为可 TwoWay 绑定
public static readonly DependencyProperty ViewEndMsProperty;     // long?，null = 跟随最新样本
public static readonly DependencyProperty CursorXProperty;       // double，NaN = 无游标

// 四条线各一个独立 DP，不用列表（原因见 §6.2）
public static readonly DependencyProperty LineBrushProperty;      // 主信号（已有）
public static readonly DependencyProperty OverlayBrush2Property;
public static readonly DependencyProperty OverlayBrush3Property;
public static readonly DependencyProperty OverlayBrush4Property;

// 可测试性接口：x ↔ 时间戳换算，必须与 BuildTrendPlan 用同一套 windowStart/windowSpan
internal long TimeAtX(double x);
internal double XAtTime(long timestampMs);
internal void ApplyWheelAt(double x, int delta);   // 供测试注入显式坐标，不走真实路由
```

**为什么必须加 `TimeAtX` / `XAtTime`**：验收项「放大时光标下的时间点不动」需要读点。现有 `BuildTrendPlan` 的时间窗换算是私有局部变量（`windowStart` / `windowSpan`），测试无法断言。若测试自己重算公式，实现错了测试也一起错——那是同义反复。这两个方法必须**从 `BuildTrendPlan` 抽出的同一份换算逻辑**调用，不是复制。

**为什么加 `ApplyWheelAt`**：STA 离屏 Window 没有真实鼠标位置，`GetPosition(plot)` 常返回 (0,0)，`MouseWheelEventArgs` 也无法可靠指定坐标。测试用显式坐标调内部入口，验的是纯逻辑。

### 5.2 缩放

- `MouseWheel`：`WindowMs` 乘以 0.8 / 1.25（滚上放大、滚下缩小），夹到 `[2_000, 600_000]`（2 秒 ~ 10 分钟）。
- 缩放时**保持光标位置的时间点不动**：算出光标下的时间戳，调整 `ViewEndMs` 使该时间戳仍在光标 x 处。
- `WindowMs` 变化通过 TwoWay 绑定写回 VM 的 `TrendWindowMs` → 触发 `SaveLayout()`。

**跟随模式必须先退出（重要修订）**：第 1 版漏了这条。跟随模式下窗口右端是「最新样本时间」，每 33ms 前移——只改 `WindowMs` 而不动右端，下一拍又会贴回最新样本，光标下的时间必然漂移，「时间点不动」的承诺无法兑现。

规则：

```
滚轮缩放开始时，若 ViewEndMs == null（跟随中）：
    先把当前的 latestSampleTimestamp 快照进 ViewEndMs，即退出跟随；
    再用同一锚点计算新右端并夹取。
双击才恢复跟随（ViewEndMs = null）。
```

因此滚轮缩放的**副作用是进入固定窗口**。这是示波器的常见行为（缩放即冻结视图），但必须写清楚，否则用户会觉得「缩了一下图就不动了」是 bug。

**不引入定时器**：缩放与游标都是纯鼠标事件驱动的 `InvalidateVisual`，符合一期「控件不自带定时器」约束。

### 5.3 平移与边界

**边界定义（重要修订）**：第 1 版说「`ViewEndMs` 夹到 `[最早样本, 最新样本]`」，不够。30 秒窗口只有 5 秒数据时，右端夹到最早样本会让整个窗口落在数据之前，什么都看不见。

正确定义三个不同的边界：

```
oldest = 缓冲里最旧的样本时间
latest = 缓冲里最新的样本时间
available = latest - oldest

end   ∈ [ oldest + min(WindowMs, available),  latest ]
start = end - WindowMs
```

数据不足时**允许左侧留白**（窗口左半没有数据，画空），不是压缩窗口。

- 右键拖动：改 `ViewEndMs`，按上面的区间夹取。
- 双击：`ViewEndMs = null`，回到跟随最新。
- **平移不持久化**（用户决策）。重开面板永远回到「跟随最新」，避免看到一段冻结的旧曲线（与一期 §5.4「>30 s 重开为空」口径一致）。

### 5.4 图例与游标读数（阻塞修订）

**图例是 ④ 阶段就交付的常驻元素，不是 ③ 才出现的**（见 §1 的可交付边界）。它解决「多线无法区分」这个 ④ 阶段的问题；③ 只是让它的数值跟着游标走。

**常驻，不随游标出现/消失**（修正第 1 版的自相矛盾：§5.4 原文说「游标不在时显示最近样本」，而验收 5 说「移开消失」——两者不能同时成立）：

| 状态 | 图例显示 |
|---|---|
| 无游标（`CursorX = NaN`） | 每线显示短名 + 最近样本值 |
| 有游标 | 每线显示短名 + 游标所在时刻的值；**图例本身位置与行数不变** |

只有「值」在变，行数与布局恒定。这样鼠标进出绘图区时不会整块闪现/消失，也就不会遮挡曲线变化。

**布局与溢出（重要修订）**：188px × 56px 放 4 行是紧的，长信号名、125%/150% DPI、字体回退都可能溢出。不能依赖「9px 刚好放得下」：

- 每行：左侧短名（`TextTrimming.CharacterEllipsis`，宽度按剩余空间动态算）、右侧值（右对齐，固定列宽）。
- 单位**不进图例的常驻行**（188px 放不下），但**悬停到某一行时用 ToolTip 给出该行的「完整名 + 单位」**（v3.71.0 补充）。原因：卡片的读数行与卡片 ToolTip 都只显示**主信号**，叠加线的单位原本无处可看。ToolTip 不含当前值——游标跟着鼠标走，值每秒变几十次，会让提示不停重建闪烁；值本来就在图例行里。
- **退化分支的合并行**同样给出 ToolTip，列出被合并的全部信号名与单位（那一行在图上只有色块，名字在别处无处可查）。
- 行高与总高用 `FormattedText` 实测的 `Height`/`WidthIncludingTrailingWhitespace` 累加判断，不用硬编码常量。
- **明确的退化分支**（不留给实测后临时决定）：若 4 行实测放不下，固定退化为「**主信号完整一行 + 其余线合并成一行彩色短标记**」，并**为该退化分支写测试**。退化不是暗开关。

**读数取「时间戳最接近游标 x 的样本」**，不是「最近一个样本」——缩放后两者不同。`HasValue == false` 的线显示「—」。

**文本构建不用 `BenchTextCache`**：游标移动时每帧最多重建 4 条 `FormattedText`，按像素取整的缓存键会让 188px 扫描产生数百条目、反复淘汰 `MaxEntries = 32` 的缓存，得不偿失。鼠标静止时不重建，实测开销可忽略。若实测有影响再单独引入专用缓存。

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

**列表 DP 不可行（重要修订）**：第 1 版打算用 `LineBrushes`（`IReadOnlyList<Brush>`）承载四色，`{DynamicResource InstrumentTrend1}` 写进列表元素。**这在 WPF 里不成立**——`DynamicResource` 只能绑定单个 DP 值，不能逐项传播到集合元素；在 XAML 里构造固定列表再放四个 `DynamicResource`，资源更新时不会可靠地逐项刷新。

因此改为**四个独立 DP**（§5.1）：`LineBrush` / `OverlayBrush2` / `OverlayBrush3` / `OverlayBrush4`，各自绑一个 `DynamicResource`。绘制时按索引读固定槽位，无需分配列表，天然支持资源替换。

**现有模板也要改**：不只是新增的趋势颜色。`BenchGauge` / `BenchBar` / `BenchTrendPlot` 在 `BenchPanelView.xaml` 里现有颜色绑定用的是 `{StaticResource ...}`，要随配色方案变化的那些**必须改成 `{DynamicResource ...}`**。`StaticResource` 在模板加载时解析一次，换字典不会更新。

**资源替换要用「同 key 覆盖」而不是「移除+添加」**：后者在移除与添加之间有窗口期 `FindResource` 找不到 key，会抛异常。做法是保留一个固定的 `InstrumentPalette` 占位字典在 `MergedDictionaries` 里，切换时把它的内容整体替换。

**与 `BenchTextCache` 的交互**：缓存键已含 `brush`（引用比较）。换画笔后 `ReferenceEquals` 失败 → 静态层重建一次。这是正确行为，不需要额外处理。

**测试资源初始化（重要修订）**：`BenchPanelViewRenderingTests` 与 `LeakedApplicationReset` 的测试夹具只合并 `Colors.xaml`，不加载生产 `App.xaml`。新 `InstrumentPalettes.xaml` **必须同步加入测试的资源初始化**，否则新增的 `FindResource("InstrumentTrend1")` 断言取不到资源、直接抛异常。

### 6.3 持久化

`BenchPanelLayout.PaletteName`。加载时：名字不认识 → 回落 `InstrumentClassic` 并提示，**不重置整面板**（与一期「未知 controlKind 只降级该卡」同一原则）。

### 6.4 叠加线配色

四条线固定对应 `InstrumentTrend1..4`：主信号 → Trend1，第 i 条附加 → Trend(i+1)。**N 上限 4**（用户决策）：主信号 + 最多 3 条附加。加第 5 个时右键菜单该项禁用，并在菜单里说明原因。

颜色与线的**位置绑定而非与信号绑定**：删掉第 2 条附加信号后，原来的第 3 条变第 2 条、颜色跟着变。这样避免「颜色按信号名哈希」带来的不确定性，也让 §5.4 的图例顺序稳定。用户若需要固定的颜色—信号映射，那是「每卡自定义颜色」，属非目标。

## 7. 控制卡图形化设值（①）

### 7.1 读写物理隔离

**不给 `BenchGauge`/`BenchBar` 加 `IsEditable` 开关。** 新增两个独立控件：

- `BenchEditableGauge` / `BenchEditableBar`：`FrameworkElement`，**组合**同一绘制核心（`BenchPlotGeometry`、以及从只读控件抽出的 `BuildGaugePlan`/`BuildRenderPlan` 纯函数）。
- 只读控件 `BenchGauge`/`BenchBar` 的绘制代码抽成共享的 internal 静态方法后，**行为一行不改**；一期 §4.2 的 `Mouse_Input_Does_Not_Change_Value` 原样保留并继续有效。

理由：给只读控件加开关，会让 §4.2 的测试从「拖拽不改值」退化为「`IsEditable == false` 时拖拽不改值」——防护从物理不可能变成靠标志位维持。分离后只读控件**永远没有写路径**。

**共享边界要划死（重要修订）**：抽出共享函数时，只能共享**几何换算与只读 render-plan 纯函数**。以下全部留在可编辑控件内，不得下沉到共享层：

- 解锁边框、锁图标、拖拽预览；
- 命中测试区（锁图标的热区）；
- 任何编辑态的状态标志。

共享函数的输入输出保持一期结构，**不得为编辑态增加可空开关参数**。否则共享函数会逐渐长出编辑分支，最终改变只读控件的渲染——那正是隔离要防的退化。

### 7.2 卡片级解锁

- 控制卡选表盘/填充条时，图形区右上角显示锁图标（`InstrumentLock`）。
- 点击锁图标 → 解锁：边框高亮（`Accent`），显示「拖动设值」提示。
- 拖动：把鼠标位置换算成值，`Math.Clamp` 到 `[Min, Max]`，写 `card.Value` → 走现有 `OnValueChanged` → `RaiseChange` → `ValueOrArmChanged` → `OnCardChanged`（`ClearGroupError` → `RefreshPlan` → `RefreshStartCommand` → `ArmChanged`）。
- 解锁状态**不持久化**：每次启动都锁着。与既有「武装不跨进程」（一期 D5）同一原则。

**「不安装鼠标捕获」的准确含义（重要修订）**：WPF 里指锁定时**不调用 `CaptureMouse()`**、`IsMouseCaptured == false`。这与是否收到 `MouseMove`/`MouseWheel` 无关——锁定时 `OnMouseLeftButtonDown` 直接返回即可，不需要拦其它事件。可编辑表盘/填充条不需要滚轮，应显式不处理并允许冒泡（避免吃掉父容器的滚动）。

**解锁的前置条件**：除了「用户点了锁图标」，还要求 `card.IsSendable && !card.IsMismatched`。不可发送的卡解锁后拖动只会产生注定编码失败的值。

**自动锁回的五个路径，缺一不可**：

| 触发 | 实现要点 |
|---|---|
| 抬手（`MouseLeftButtonUp`） | 结束本次拖拽并锁回 |
| 卡片失去 `IsSelected` | 选中别的卡时锁回 |
| `PreviewKeyDown` 的 `Esc` | 面板级监听，不依赖控件有焦点 |
| 窗口 `Deactivated` | 切到别的应用时锁回 |
| 控件 `Unloaded` / `IsEnabledChanged` | 拖动中若卡片被删、DBC 重载换卡、面板禁用，必须取消并锁回 |

**拖动期间的异常路径**：必须处理 `LostMouseCapture` 与 `Unloaded`——拖动中 Delete 键删卡、DBC 重载替换卡片都会移除控件。统一做法：订阅这些事件，一旦触发就取消拖拽、锁回、释放捕获。

**坐标换算**：始终以控件自身为原点（`e.GetPosition(this)`），不依赖控件是否在可视区内。拖动中滚动使控件移出视口时，`GetPosition` 仍返回相对坐标，`Math.Clamp` 保证值不越界。

**拖拽连续写值的副作用**：`OnCardChanged` 每次都会 `ClearGroupError` + `RefreshPlan` + `RefreshStartCommand` + `ArmChanged`。拖动一秒可能触发数十次。**本期接受**（与现有 Slider 拖动行为一致），但实现时不得在拖动中额外叠加落盘——`SaveLayout` 由既有的 `ControlKindChanged` / 值变更去抖逻辑负责，不另开。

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

**必须同步改一期测试，且不能靠删断言通过**（这是本期最容易做成「假绿」的一处）。

**处置原则：原地改名 + 改造，不删除**。删测试在 diff 和测试报告上永远比改测试难看，而且会连带丢掉该测试里的其它覆盖。

| 一期测试（`BenchControlKindResolverTests.cs`） | 现状断言 | 本期处置 |
|---|---|---|
| `IsWritable_Covers_Four_Form_Controls`（:21） | Toggle/Enum/Slider/Numeric 为 true；Gauge/Bar/Trend 为 false | **原地改名为** `IsAllowedFor_ControlRole_Accepts_All_Six_Forms`：保留原四个可写形态的等价断言，追加 `IsAllowedFor(Ctrl, Gauge) == true`、`IsAllowedFor(Ctrl, Bar) == true`，并保留 `IsAllowedFor(Ctrl, Trend) == false` |
| `IsGraphical_Covers_Three_Read_Only_Controls`（:33） | Gauge/Bar/Trend 为 true | **原地改名为** `IsAllowedFor_MonitorRole_Accepts_Exactly_Three_Graphical_Forms`：保留三条 true，追加四种可写形态为 false |
| `IsCompatible_Rejects_Cross_Role_Forms`（:44） | `Ctrl+Gauge == false`、`Ctrl+Slider == true`、`Mon+Gauge == true`、`Mon+Slider == false` | **改为** `IsAllowedFor(Ctrl, Gauge) == true`（核心行为变更，显式翻转），其余三条保持等价语义 |
| `ResolveForCard_Ctrl_With_Graphical_Choice_Falls_Back_To_Derived`（:88） | 控制卡选 `Gauge` → 落回 `Slider` | **行为完全反转**：本期控制卡选 `Gauge` 必须**返回 `Gauge`**。改名为 `ResolveForCard_Ctrl_With_Graphical_Choice_Keeps_Gauge`。**这条事实核查补出来的，第 1 版漏了** |

**翻转必须单独 commit**：`IsCompatible` → `IsAllowedFor` 的行为反转（Ctrl 角色现在允许 Gauge/Bar）要与「14 组合真值表」放在**不同 commit**。前者是行为变更记录（commit message 写明「原断言按新契约翻转」），后者是覆盖完整性保证。混在一起会让 reviewer 漏看翻转。

**真值表测试**：用 `[Theory]` + `MemberData` 生成 7 形态 × 2 角色 = 14 组合，每组合标注 expected。测试类注释里写清「本表替代一期三个谓词测试，一期断言的等价覆盖已逐条映射」。

**版本测试必须同步改（事实核查补出）**：`BenchPanelStoreTests` 里有两条测试用 `"version":3` 表示「未知版本」（:89 `Unknown_Version_Is_Reset_Not_Thrown`、:305 `Unsupported_Version_Resets`）。`CurrentVersion` 升到 3 后，v3 变成**合法版本**，这两条必然失效。必须改为 `"version":4`。第 1 版的测试迁移计划漏了这两条。

「只读」这个性质在本期之后不再由 resolver 表达，而是由**控件类型**表达（`BenchGauge` 只读、`BenchEditableGauge` 可写）。因此一期 `BenchGaugeTests.Mouse_Input_Does_Not_Change_Value` **保留不动**——它钉的是控件行为，仍然成立。

### 7.4 一期只读测试的处置

`BenchGaugeTests.Mouse_Input_Does_Not_Change_Value` **保留不动**——它测的是 `BenchGauge`，而 `BenchGauge` 仍然只读。新增 `BenchEditableGaugeTests` 测可编辑控件的锁定/解锁/拖拽。两套测试并存，各自钉住各自的契约。

**并新增一条守卫测试**：断言 `BenchEditableGauge` 在**未解锁**状态下，模拟完整拖拽手势后 `Value` 不变——这是本项最关键的安全测试。

### 7.5 右键菜单

`BuildShapeMenu` 的控制卡分支增加两项（「表盘」「填充条」）。这两项在控制卡上代表**可编辑**形态，在监视卡上代表只读形态——菜单文案相同，行为由卡片角色决定。

`ShapeItem` 里现有的「量程无效则禁用」判断（`HasUsableRange`）对两种角色一致：量程无效的可编辑表盘同样无法把鼠标位置换算成值，禁用理由相同。

## 8. 测试策略

**每一条都写明「怎么防假绿」**。这是本期最容易失效的地方——一期已经踩过「断言属性绑定但控件实际不可交互」和「测试数据命中兜底分支」两个坑。

| 层 | 覆盖 | 防假绿手段 |
|---|---|---|
| 模型 | 多缓冲独立推进（一条缺口不影响另一条）；`OverlaySignals` 序列化往返 | 前置断言：两条缓冲的 `Revision` 各自独立推进 |
| Store | v2 读入不重置；v3 往返；未知 `PaletteName` 回落不重置；`version:4` 被拒；**v3 文件被 v2 程序保存后可从 `.bak` 恢复** | 恢复测试必须断言 `.bak` 内容含原 `overlaySignals`，否则「备份了个空文件」也绿 |
| VM | 采样三条提前返回路径；**主信号缺口时附加线仍能采样**；`SetOverlaySignals` 保留值/武装/反馈；`CaptureLayout` 不丢 `OverlaySignals` | 「主信号缺口、附加线有效」这条是 §4.2 修正的核心，必须构造该组合；`CaptureLayout` 测试要在设置叠加后触发一次保存再读回 |
| VM（DBC 重载） | 叠加信号被删 → 线数降为 1 且主信号继续采样；主信号被删 → 整卡失配；定义变化 → 只清该线 | 三个场景各一条；断言重建后**旧 VM 实例的缓冲列表未被原地增删** |
| 控件（纯逻辑） | `BuildTrendPlan` 多线分段互不干扰；游标取「最接近时间戳」；`TimeAtX` 随 x 单调变化 | `TimeAtX(0) != TimeAtX(width)` 作为前置，防「恒返回常数」 |
| 控件（STA） | 滚轮缩放；右键平移；双击复位；游标 MouseLeave 清除；**五个自动锁回路径各一条** | 用 `ApplyWheelAt(x, delta)` 显式坐标，不走真实路由 |
| 渲染 | 四线颜色；调色板切换；图例布局与退化分支 | 见下方三条专项 |
| **安全** | 未解锁拖拽不改值；锁定态无捕获；解锁拖拽中 `IsMouseCaptured == true`；Clamp 边界 | 见下方专项 |
| 守卫 | 一期 `Mouse_Input_Does_Not_Change_Value` 仍绿 | — |

### 8.1 颜色断言防同义反复

`plan.LineBrush.Should().BeSameAs(FindResource("InstrumentTrend1"))` 若 XAML 也写 `InstrumentTrend1`，两边查同一个 key，**四条线全绑成 Trend1 也照样绿**。

三层缺一不可：

1. **互异性**：四线 `LineBrush` 的 `Distinct(ReferenceEqualityComparer)` 数量必须为 4；
2. **来源**：逐条硬编码期望 key（不要在循环里拼 key 名——循环拼名等于让测试跟 XAML 一起错）；
3. **前置证伪**：四线画笔都不得等于 DP 默认值 `Brushes.SteelBlue`（否则「资源没解析、用了兜底默认值」时前两层可能恰好都过）。

### 8.2 调色板切换必须等重绘

`DynamicResource` 更新是经 Dispatcher 异步派发的。切换后立即读 `plan` 可能读到旧值。

做法：记录 `oldBrush` 与 `oldRenderCount` → 换字典 → 泵到 `RenderCount > oldRenderCount`（超时即失败，不静默跳过）→ 断言新画笔与旧不同且等于新字典实例。**前置断言 `RenderCount` 确实增加**，否则「没重绘、读的还是旧 plan」时假绿。

### 8.3 安全测试（最关键，按现有模板写必然假绿）

现有 `BenchGaugeTests.Mouse_Input_Does_Not_Change_Value` 用 `gauge.RaiseEvent(...)` 直抛事件。照抄这个模板测可编辑控件会得到**结构性恒绿**的测试：`RaiseEvent` 绕过命中测试与路由，事件源就是控件本身；而锁定态的实现是「`OnMouseLeftButtonDown` 直接返回」。**删掉锁定守卫，测试照样绿**——因为没捕获时 `MouseMove` 本来就不会进入拖拽逻辑。

三层缺一不可：

- **层 A 前置证伪**：先解锁，用同一套事件序列走一遍，断言值**确实变了**。变不了说明事件模拟链路本身不通，后续锁定断言无效。
- **层 B 真实命中测试**：先断言 `editableGauge.InputHitTest(center) == editableGauge`，再抛事件。一期已踩过「控件中央 `InputHitTest` 返回 null」——可编辑控件若没铺透明底，`RaiseEvent` 测试绿但真实鼠标点不到。
- **层 C 反向验证**：临时删掉锁定早退，本测试必须红。测试注释里写明「已做守卫反向验证」。

**状态断言要分开**：锁定态断言 `IsMouseCaptured == false` **且 `IsUnlocked == false`**；解锁拖拽中断言 `IsMouseCaptured == true`（证明真的捕获了，否则拖出控件就丢手势）。「无捕获」要验的是「锁定态下捕获从未发生」，不是「拖拽结束后为 false」——后者两条路径都满足。

**Clamp 边界**：解锁后拖到 `x = -50` → 值等于 `Min`；拖到 `x = width + 50` → 值等于 `Max`。去掉 `Math.Clamp` 必须变红。

### 8.4 分配验收收窄到纯函数

`GC.GetAllocatedBytesForCurrentThread()` 在离屏 STA Window 里不可靠：混入 Dispatcher、绑定、测试框架自身分配；`StreamGeometry` 的部分原生资源在渲染线程，当前线程看不到；也无法确定性渲染「恰好 100 帧」。

改为对 `BuildTrendPlan` 纯函数测：预热一次（确保复用数组已扩容）→ `GC.Collect()` → 记录 `before` → 连调 100 次 → 记录 `after`。测的是每拍决策路径，同步、无线程噪声、可进 CI。

**禁止像素比对**（一期 §8.4 原则延续）：颜色断言用 `FindResource` 取令牌比较引用，不截图。

## 9. 风险

1. **可编辑控件被误解锁后误发**（最高）。缓解：锁定态不调用 `CaptureMouse`；解锁需显式点击且要求 `IsSendable`；五个自动锁回路径；§8.3 三层安全测试。
2. **一期测试被「改断言凑绿」**。`IsWritable(Gauge) == false` 在本期语义下过时，但直接删或改 `true` 都能让测试变绿而掩盖「角色矩阵没测全」。缓解：§7.3 原地改名改造、14 组合真值表、翻转单独 commit。
3. **v3 文件被 v2 程序永久覆盖**（阻塞级）。缓解：`Save` 前检查现有版本，高于自身则先备份 `.bak` 再写；测试断言可从 `.bak` 恢复。**残余风险**：守卫只对已安装本版本的二进制生效，已发布的 v2 程序无法追溯，只能靠发布说明（详见 §3.1b 末尾）。
4. **叠加配置被 `CaptureLayout` 抹掉**（阻塞级）。缓解：§3.1b 的槽位权威来源协议 + 保存后读回的测试。
5. **游标图例在 188px × 56px 放不下 4 行**。缓解：§5.4 的实测布局 + **预定义的退化分支**（主信号完整一行 + 其余合并），且退化分支必须有测试。
6. **几何分配随线数增长**。缓解：§4.3 把「零分配」拆成两条约束，只承诺样本拷贝零分配；几何分配测「≤ 线数倍数」，不追求消除。
7. **`DynamicResource` 在 `DataTemplate` 内解析时机**。缓解：同 key 覆盖而非移除+添加；测试资源初始化同步合并新字典。
8. **叠加信号与主信号量程差异过大**。同报文信号可能一个 0..1、一个 0..65535，共用 Y 轴会让小量程线贴底。缓解：**本期接受**，卡头提示「Y 轴按主信号量程」。不做归一化（会让读数失真）。
9. **拖拽连续写值的副作用频率**。`OnCardChanged` 每次全跑。缓解：本期接受（与现有 Slider 一致），不额外叠加落盘。

## 10. 验收

每条标注验证方式：**[自动]** 可写测试 / **[手测]** 只能人工 / **[自动+手测]** 两者都要。

1. **[自动]** 趋势卡右键「叠加信号」→ 只能选同一报文内的信号，最多 3 个（共 4 条线）；加第 5 个时该项禁用并说明原因。
2. **[自动]** 4 条线颜色互不相同，分别来自当前调色板的 `InstrumentTrend1..4`（按 §8.1 三层断言）。
3. **[自动]** 滚轮缩放：`WindowMs` 夹在 2s~10min；`TimeAtX(cursorX)` 缩放前后相等；缩放后 `ViewEndMs` 从 null 变为具体值（退出跟随）。
4. **[自动]** 右键拖动平移；双击回到跟随最新（`ViewEndMs == null`）。
5. **[自动]** 图例常驻显示 4 行；有游标时数值跟随游标、行数与位置不变；无游标时显示最近值。**注意：第 1 版写的「移开消失」已废弃**（与常驻图例矛盾）。
6. **[自动]** 关面板重开 → 叠加信号与窗口大小保持；平移位置复位到跟随最新（断言布局文件里**没有** `viewEndMs` 字段）。
7. **[自动]** 切换调色板 → 重绘后画笔变化（按 §8.2 等重绘）。
8. **[自动]** 布局文件 `paletteName` 写成 `"bogus"` → 回落默认配色，**其余卡片与组状态全部保留**。
9. **[自动]** 控制卡右键「形态」→ 可选「表盘 / 填充条」；选中后显示锁图标，拖动不改值。
10. **[自动]** 点锁图标解锁 → 边框高亮；拖动 → 值跟随变化，反馈行显示差值。
11. **[自动]** 五个锁回路径（抬手 / 失去选中 / Esc / 窗口失活 / 控件卸载）各一条；锁回后拖拽不改值。
12. **[自动]** 监视卡的表盘/填充条仍然完全只读（一期 §4.2 测试仍绿）。
13. **[自动]** v2 布局文件打开 → 不报错、不丢卡、单信号、默认配色、30s 窗口。
14. **[自动]** 备份守卫：`Save` 遇到更高版本的文件时先写 `<path>.v<N>.bak` 再覆盖，`.bak` 是原始内容的逐字副本。
    **保护范围限制见 §3.1b 末尾**：已发布的 v2 二进制里没有这段代码，本测试用 `version: 99` 模拟更高版本，测的是守卫本身。
15. **[自动]** 主信号分支未激活时，属于激活分支的附加信号仍正常采样（§4.2 修正的核心）。
16. **[自动]** 定向测试全绿：`--filter "FullyQualifiedName~Bench"`；`dotnet build` 0 error 0 warning。**不跑全量。**
17. **[自动]** 分配预算：`BuildTrendPlan` 纯函数 100 次调用，4 线的分配字节 ≤ 1 线的 4 倍 + 固定容差（按 §8.4）。
18. **[手测]** 4 条线趋势卡 × 10 张，33ms 刷新下拖动游标**无明显滞后**（判据：竖线跟随鼠标，肉眼看不到跳跃）。CPU 只作诊断记录，不设跨机器阈值。此条不进 CI 通过判据。

## 11. 对既有 spec 的修订

`2026-11-28-bench-instrument-controls-design.md`：

| 位置 | 原文 | 改为 |
|---|---|---|
| §1 非目标 | 「不实现仪表主题切换、趋势曲线的时间轴缩放/平移、多信号叠加。」 | 「上述三项见 `2026-11-29-bench-instrument-phase2-design.md`。」 |
| §1 非目标 | 「不为控制卡提供图形控件：控制卡必须保留可写值控件。」 | 「控制卡的图形形态见 `2026-11-29-bench-instrument-phase2-design.md` §7（可编辑，带解锁防护）。」 |
| §3.1 `IsWritable`/`IsGraphical` | 三个谓词按角色互斥 | 合并为 `IsAllowedFor(role, kind)`；`Gauge`/`Bar` 对两种角色都允许（phase2 §7.3） |
| §4.2 | 「只读：不处理任何鼠标手势，拖拽不会改值」 | 保留，但补一句：「该约束只针对 `BenchGauge`/`BenchBar`/`BenchTrendPlot` 三个只读控件；控制卡的可编辑形态是独立控件（phase2 §7.1）。」 |
| §4.3 布局表 | 「趋势绘图区 56 px」 | 追加：「多线叠加与游标图例复用该高度，不增高。」 |
| §9.2 零逐拍分配 | 「趋势数据不每拍复制……零逐拍分配」 | **措辞修订**：「样本拷贝与缓冲管理零分配。几何构建（每段 `StreamGeometry`、`Pen`）仍每帧分配，一期即如此，phase2 不改变该口径。」现状本来就做不到整体零分配，继续声称会让后续实现者误判 |
| §13 后续 | 四项待办 | 全部标记为「见 `2026-11-29-bench-instrument-phase2-design.md`」 |

**实施顺序要求**：上述修订必须在**动代码之前**先落到既有 spec 文件里。尤其 §7.3 涉及的 resolver 谓词变更——先改 spec 再改测试再改实现，否则三份文档互相矛盾，实现者无从判断哪个是权威。

`2026-11-27-bench-panel-design.md`：

| 位置 | 原文 | 改为 |
|---|---|---|
| §2 非目标 | 「仪表主题、趋势缩放（一期不做）」 | 「见 phase2 spec」 |
| §6 末 | 「布局文件 schema 升为 v2」 | 追加：「phase2 升为 v3，新增 `overlaySignals` / `paletteName` / `trendWindowMs`，v2 文件可直接读取。」 |
