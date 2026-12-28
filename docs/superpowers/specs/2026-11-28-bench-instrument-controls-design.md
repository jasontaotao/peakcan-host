# 台架面板仪表控件（Bench Instrument Controls）设计

- 日期：2026-11-28
- 状态：已实施（第 1 版 2026-11-28 落地 gauge/bar/trend，merge `dccb8a04`；第 2 版可编辑与相位 2 见 `2026-11-29-bench-instrument-phase2-design.md`；2026-12-28 按 main 核对回填。原状态：草案（第 1 版））
- 目标项目：`peakcan-host`
- 关联：`2026-11-27-bench-panel-design.md`（本文档修订其 §2 非目标与 §6 控件形态判定）
- 前置分支：`feature/signal-plot`（`SignalPlot` 自绘控件，未合并；本文档的图形控件与之同款结构，但不依赖它）

## 1. 背景与目标

`2026-11-27-bench-panel-design.md` §1 把对标能力写成「CANoe Panels / PCAN-Explorer Instrumentation Add-in」，但 §2 的非目标同时写着「图形绘制类控件（无曲线、无仪表盘）」。实施时按 §2 执行，结果是台架面板只有四种表单控件（数值框、滑块、开关、下拉），仪表侧能力完全缺失。

本文档补齐那一半：在不改动「按报文分组的卡片流」结构的前提下，让**监视卡**可以选择三种只读图形控件，使台架面板具备仪表板的读数能力。

**目标**

1. 监视卡新增三种只读图形控件：半圆表盘 `Gauge`、水平填充条 `Bar`、趋势曲线 `Trend`。
2. 控件形态默认仍由 DBC 信号定义推导；用户可通过卡片右键菜单在角色允许的形态间切换。
3. 形态选择持久化到布局文件（schema v2）。
4. 图形控件一律只读：不可拖拽设值，避免台架上误发。

**非目标**

- 不实现自由摆放画布、仪表缩放、跨报文功能组（沿用 §2 的既定范围）。
- 仪表主题切换、趋势曲线的时间轴缩放/平移、多信号叠加、控制卡图形形态：见 `2026-11-29-bench-instrument-phase2-design.md`。
- 不引入第三方绘图库。
- 不改动发送、武装、基线回填、周期调度任何语义。

## 2. 现状事实（2026-11-28 实测）

| 位置 | 现状 |
|---|---|
| `Models/Bench/BenchControlKind.cs:6` | `enum BenchControlKind { Toggle, Enum, Slider, Numeric }` |
| `BenchControlKindResolver.Resolve` | 判定序：`Length==1` → Toggle；VAL_ 表 ≤16 条 → Enum；`Factor` 含小数 → Slider（`Min==Max` 退化为 Numeric）；其余 Numeric |
| `BenchControlKindResolver.IsSendable` | 拒绝 `Min > Max`、`Min==Max==0`、`Factor==0` |
| `ViewModels/Bench/BenchCardViewModel.cs:81` | `public BenchControlKind ControlKind { get; private set; }`，构造时与 `Rebind` 时各算一次（:62、:290） |
| `Views/Bench/BenchPanelView.xaml:231-254` | `ContentControl` 按 `ControlKind` 切四个 `DataTemplate`（触发器在 236-244）；`Role==Mon` 或 `IsMismatched` 时整个值控件 `Collapsed` |
| `Views/Bench/BenchPanelView.xaml:256-278` | 监视卡走独立的大号读回值区块（`FontSize=20`），只判 `Role==Mon`，与控制卡互斥 |
| `Views/Bench/BenchPanelView.xaml:222-224` | `SendableReason` 文本在 `Role==Mon` 时被**显式 `Collapsed`**——监视卡卡头目前不显示禁发原因 |
| `Views/Bench/BenchPanelView.xaml:286-310` | 控制卡的反馈行 `Border`（`反馈 X · Y 前 · 差 Z`），`Role==Mon` 时 `Collapsed` |
| `BenchPanelViewModel.RefreshFeedback` (:1198) | 视图 33 ms `DispatcherTimer` 驱动；按组读 `BenchFrameHub` 快照 → 算 mux → `card.ApplyFeedback(value, ageMs, stale)` / `MarkStale()` / `MarkUndecodable()` |
| `BenchCardViewModel.ApplyFeedback` | 停更判定 `ageMs > max(3×GenMsgCycleTimeMs, 150ms)`；停更时值保留、整行转灰、不显示差值 |
| `Models/Bench/BenchPanelLayout.cs` | `BenchPanelCard(Role, MessageName, SignalName, OriginalMessageId)`；注释明确「不存武装、不存控件形态」 |
| `Services/Bench/BenchPanelStore.cs:18` | `CurrentVersion = 1`；版本不符 → 整体重置为 `Empty` |
| 测试设施 | `Views/NmHoverCardTests` 已有「真实窗口 + Render pump」的 STA 模式；`Collections/WpfAppTestCollection` 存在 |

## 3. 控件形态扩展

### 3.1 枚举与角色相容性

```csharp
public enum BenchControlKind { Toggle, Enum, Slider, Numeric, Gauge, Bar, Trend }
```

新增三个值全部为**只读**。相容性由一处谓词裁决，不得在别处重复判断：

```csharp
public static bool IsWritable(BenchControlKind kind)
    => kind is Toggle or Enum or Slider or Numeric;

public static bool IsGraphical(BenchControlKind kind)
    => kind is Gauge or Bar or Trend;
```

> **phase2 修订**：这两个谓词与 `IsCompatible` 已合并为 `IsAllowedFor(role, kind)`；
> `Gauge`/`Bar` 对两种角色都允许。见 phase2 spec §7.3。

- **控制卡（`Role == Ctrl`）**：形态必须是 `IsWritable`。
- **监视卡（`Role == Mon`）**：形态可以是 `IsGraphical`；「未选择」表示沿用现有的大号读回值区块，**不新增枚举值**。

### 3.2 形态解析优先级

新增 `BenchControlKindResolver.ResolveForCard(BenchCardRole role, Signal? signal,
IReadOnlyDictionary<string, ValueTable>? tables, BenchControlKind? userChoice)`：

```csharp
public static bool IsCompatible(BenchCardRole role, BenchControlKind kind)
    => role == BenchCardRole.Ctrl ? IsWritable(kind) : IsGraphical(kind);
```

| 序 | 条件 | 结果 |
|---|---|---|
| 1 | `signal is null` | `role == Ctrl ? Numeric : null`（**必须在 `ResolveForCard` 内短路**，不得调 `Resolve(null, …)`——它收非空 `Signal`，传 null 会 NRE） |
| 2 | `userChoice is { } uc && IsCompatible(role, uc)` | `uc` |
| 3 | `role == Ctrl` | `Resolve(signal, tables)`（含 `userChoice` 不相容的情形） |
| 4 | `role == Mon` | `null`（沿用大号读回值；含 `userChoice` 不相容的情形） |

- 四行互斥且穷尽：`signal` 为 null 先短路；`userChoice` 为 null 时不进第 2 行，直接由角色落到第 3/4 行。
- `IsWritable` / `IsGraphical` 互为补集但不覆盖「未选择」——`null` 在进入本函数前已被 `userChoice is { }` 挡住，不需要第三个谓词。
- 判定顺序固定，不得在调用方另行短路。
- `signal` 为 null（失配卡）时：控制卡沿用现有行为（`Numeric`），监视卡返回 `null`。失配卡不渲染图形控件。
- 角色不相容时**静默落回推导值而不改布局文件**：布局里的选择保留，若用户之后把该卡改成监视卡，选择重新生效。

### 3.3 量程有效性

图形控件必须有可用的量程。判定复用 `IsSendable` 的口径，但只关心范围：

```csharp
public static bool HasUsableRange(Signal? signal)
    => signal is not null
       && double.IsFinite(signal.Min) && double.IsFinite(signal.Max)
       && signal.Min < signal.Max;
```

`HasUsableRange` 为 false 时：即使布局里选了图形形态，也**落回大号读回值**。理由：量程无效的仪表画出来是错的，比不画更糟。

**注意**：现有 `SendableReason` 在 `Role==Mon` 时被 XAML 显式 `Collapsed`（§2 表），因此监视卡不能复用它显示原因。监视卡需**新增一个独立的灰字 TextBlock**（`RangeInvalidNote`），文案「量程无效，无法显示仪表」，与 `SendableReason` 分开，避免改动控制卡既有行为。

## 4. 三种只读图形控件

三者均为 `FrameworkElement` + `DrawingVisual`，不引入第三方库，结构与 `SignalPlot` 一致（控件不自带定时器，靠 DP/失效重绘）。

| 控件 | 文件 | 绘制内容 |
|---|---|---|
| `BenchGauge` | `Controls/Bench/BenchGauge.cs` | 半圆刻度弧（起 180° 止 0°）+ 刻度线 + 指针 + 刻度两端量程文字 |
| `BenchBar` | `Controls/Bench/BenchBar.cs` | 水平轨道 + 填充矩形 + 两端刻度标签 |
| `BenchTrendPlot` | `Controls/Bench/BenchTrendPlot.cs` | 迷你折线（时间轴横向）+ 量程上下限虚线 |

**中心读数不在控件内**：表盘与填充条只画图形，当前值以大号数字显示在控件**下方**（沿用现有 `FontSize=20` 读数样式）。理由：188px 可用宽、64px 高内同时塞下弧线、刻度、两端量程文字、指针、读数和单位，会把刻度与读数压到 9–10px，明显弱于现有 20px 大数字。读数与单位是独立行，见 §7.1。

### 4.1 依赖属性

| DP | 类型 | 说明 |
|---|---|---|
| `Value` | `double` | 当前值；`NaN` 表示无值（不画指针/填充） |
| `Minimum` / `Maximum` | `double` | 量程；非有限或 `Maximum <= Minimum` 时不绘制任何图形，只留空白 |
| `DisplayState` | `BenchDisplayState` | 显示状态枚举（`NoData` / `Undecodable` / `Stale` / `Normal`），由 VM 按 §4.4 算好传入；控件不自行解释 `IsStale` 组合 |
| `AxisBrush` / `GridBrush` / `TextBrush` | `Brush` | 控件默认值仅作无资源环境下的兜底（`Gray` / `DarkGray` / `Black`）；**卡片模板必须绑定 `Themes/Colors.xaml` 令牌**（§7.1） |
| `FontSize` | `double` | 刻度字号 |

`BenchTrendPlot` 额外有 `Buffer`（`BenchTrendBuffer`，引用恒定不变）、`Revision`（`int`，变化触发重绘）、`WindowMs`（`long`，默认 30000）。

**`Buffer` 是引用类型 DP 且引用不逐拍更换**——控件在 `OnRender` 内 `CopyTo` 到自有复用数组，不做每拍列表复制（§9）。`Revision` 必须通过 `AffectsRender` 或显式 DP 回调触发失效，不能假定 int DP 自动重绘。

### 4.4 显示状态（四态，按优先级判定）

判定**自上而下短路**，第一个命中即停，四态互斥且穷尽：

| 序 | 状态 | 判定 | 图形 | 读数 |
|---|---|---|---|---|
| 1 | 不可解码 | `FeedbackIsUndecodable`（现有属性，`BenchCardViewModel.cs:190`） | 只画空轨道/刻度 | `—`，不保留旧值 |
| 2 | 从未有值 | `Value` 为 `NaN` | 只画空轨道/刻度 | `—` |
| 3 | 停更有历史值 | `IsStale && Value` 有限 | **保留最后指针位置/填充长度，整体转灰** | **保留最后读数**，转 `TextDisabled`，旁显「X.Xs 前未收到」 |
| 4 | 正常有值 | 其余 | 正常画指针/填充 | 大号数字 + 单位，正常色 |

> **趋势控件例外**：Gauge / Bar 在 `NoData` / `Undecodable` 态只画空轨道与刻度；趋势控件则**仍绘制缓冲中的历史折线**，仅把线条转为 `StaleLineBrush`。理由：趋势显示的是历史数据，隐藏历史曲线会让用户以为数据从未存在；Gauge / Bar 显示的是当前值，当前值不可用时画空才是正确的。

- **第 1 行不可省**：`RefreshFeedback` 在无报文快照时统一 `MarkStale()`，首次数据到来前卡片就是 `IsStale && Value == NaN`——若没有第 1/2 行的优先级，会落到第 3 行判定失败、又被误当成「从未有值」而丢失停更语义。不可解码（`MarkUndecodable()`）也必须单独归态：现有实现显示 `—` 并丢弃旧值，图形控件不得灰显旧指针。
- **第 3 行是本次评审纠正的关键**：直译「停更不画指针」会让用户看到一个空表盘，比现有「值保留 + 时延」更差，且无法区分「信号停了」和「从未收到」。
- 控件侧的 `IsStale` / `IsUndecodable` 是**输入**，不是最终态；最终态由 VM 按上表算好后以 `DisplayState` 枚举传给控件（§7.1），避免控件与 VM 各自解释同一组布尔量。

### 4.2 只读约束

三个控件**不处理** `MouseLeftButtonDown` / `MouseMove` / `MouseWheel`，不设 `Cursor`，不调 `CaptureMouse()`。这一条必须在控件内部以注释固定，并由测试断言（§8）。

唯一允许的鼠标交互是 `ToolTip`——`IsHitTestVisible` 保持 true 以承载 tooltip。

> **phase2 修订**：本约束只针对 `BenchGauge`/`BenchBar`/`BenchTrendPlot` 三个只读控件。
> 控制卡的可编辑形态是独立控件（`BenchEditableGauge`/`BenchEditableBar`），见 phase2 spec §7.1。

ToolTip 内容按状态给出（B7 修订）：

| 状态 | ToolTip |
|---|---|
| 正常 | `<信号名> <值> <单位>` |
| 停更 | `<信号名> <最后值> <单位>（<X.Xs> 前未收到）` |
| 从未有值 / 不可解码 | `<信号名>（暂无数据）` |

趋势卡的 ToolTip 还必须包含**最后有效样本的时延**——否则用户看到一条断线却不知道断在哪、断了多久。这是 §4.2 的最低要求，游标读数仍留待后续（§13）。

### 4.3 布局

206px 卡宽扣除左右各 8px `Padding` 与边框，实际内容宽约 **188px**。

| 元素 | 高度 | 说明 |
|---|---|---|
| 表盘绘图区 | 64 px | 半圆直径上限 **128px**（半径 64px），左右各留 30px 放量程端点文字；**不拉满 188px 宽**，否则在 64px 高内会被压扁 |
| 量程端点文字 | 字号 **9px**，最大宽 **30px** | 超长量程（如 `-1000000`）按 `0.###G` 短格式压缩（`-1E6`），仍超宽则 `TextTrimming=CharacterEllipsis`；**不允许**因量程文字过长把表盘直径挤小 |
| 填充条绘图区 | 28 px | 可拉满 188px 宽 |
| 趋势绘图区 | 56 px | 可拉满 188px 宽 |
| 值读数行 | 约 26 px | 图形**下方**独立一行，`FontSize=20`，含单位（沿用现有大号读数样式） |
| 时延行 | 约 14 px | 读数下方，「X.Xs 前未收到」；**任何形态都必须保留**，不能因换成图形而丢掉 |

- 上述「绘图区高度」**不等于**整个监视值区高度：图形 + 读数行 + 时延行三者叠加。
- 卡片总宽仍为 206px（沿用现有 `BenchCardTemplate` 的 `Width`），不因换形态而变。
- 垂直增量：表盘比现有大号值区（约 40px）多约 50–60px，趋势多约 40px，填充条略矮。卡片高度自然增长，`ItemsControl` 换行照常。

## 5. 趋势缓冲

`Models/Bench/BenchTrendBuffer.cs`，纯类，无 WPF 依赖。

```csharp
public readonly record struct BenchTrendSample(long TimestampMs, double Value, bool HasValue);

public sealed class BenchTrendBuffer
{
    public BenchTrendBuffer(int capacity);       // 默认 1024
    public int Count { get; }
    public int Revision { get; }                 // 每次 Append/Clear 自增
    public void Append(long timestampMs, double value, bool hasValue);
    public void Clear();
    public void CopyTo(Span<BenchTrendSample> destination);  // 最旧在前
}
```

### 5.1 采样语义（与聊天讨论的差异，已修正）

讨论阶段写的是「只在值变化时追加」。**改为按 tick 采样并记录时间戳**，理由：只在值变化时追加会丢失时间轴，恒定值区间无法与「长时间没有数据」区分，曲线形状会骗人。

- `RefreshFeedback` 每拍对**每张**趋势卡调用一次 `Append(nowMs, value, hasValue)`。
- `hasValue == false` 的情形：停更（stale）、分支未激活、不可解码、无反馈、报文快照缺失。此时 `Value` 写 `double.NaN`。
- 渲染时在 `HasValue == false` 的样本处**断开折线**，不插值、不连接缺口。

**采样必须覆盖所有提前返回路径（C5 修订）**。现有 `RefreshFeedback` 有三处提前离开，若只在 `ApplyFeedback` 旁边加 `Append`，这些时段不会留下缺口样本，30 秒窗口里会保留停更前的旧有效样本，画出的曲线与实际停更时段不符：

| 现有提前返回点 | 现状行为 | 必须改为 |
|---|---|---|
| `doc is null`（:1204） | 直接 `return` | 先对**所有**趋势卡 `Append(now, NaN, false)`，再 return |
| `channel is null`（:1207-1212） | 遍历 `MarkStale()` 后 return | 每个 `MarkStale()` 之后同拍 `Append(NaN, false)` |
| 快照缺失（:1217-1221） | 该组 `MarkStale()` 后 `continue` | 该组每张趋势卡同拍 `Append(NaN, false)` |

实现建议：在 `RefreshFeedback` 入口统一算一次 `nowMs`，抽一个 `SampleTrends(IEnumerable<BenchCardViewModel> cards, bool hasValue, double value)` 的私有方法，三个提前返回点与正常路径都走它，避免漏点。**测试必须覆盖这三条路径**（§8.3）。

「所有趋势卡」= 遍历 `Groups` 内 `EffectiveControlKind == BenchControlKind.Trend` 的卡（`Groups.SelectMany(g => g.Cards)`）。`Groups` 独立于 `doc` 存在，因此 `doc is null` 时仍能枚举。

### 5.2 容量与时间窗

- **容量 1024 个样本**（覆盖 30 s 窗口所需下限）：`30_000 / 33 ≈ 909`，取 1024 留余量。每卡 `1024 × 24 B = 24,576 B`，10 卡约 240 KB。
- `TimestampMs` 是唯一时间来源，不使用样本下标推算时间；定时器降频时窗口按真实时间自然拉长。
- 超出容量时覆盖最旧样本（环形）。
- 渲染只取 `now - 30_000` 之后的样本；更早的样本虽在缓冲里也不画。

### 5.3 线程契约

**缓冲只允许在 UI 线程访问。** 禁止从 `IFrameSink.OnFrame` 或任何接收线程调用 `Append`/`Clear`。

依据：`RefreshFeedback` 在 UI `DispatcherTimer` 上执行；`BenchFrameHub` 自身读写持锁且快照独立复制；DBC 重载与分支切换都投递回 UI 线程。因此本缓冲**不需要锁**。若将来把采样移进 `BenchFrameHub.OnFrame` 以降低 UI 解码成本，必须另行引入同步——不要在现在无条件加锁。

### 5.4 生命周期

- 卡片构造时创建（形态可随时切换，避免切换时补历史）。
- `Clear()` 的完整时机：
  1. DBC 重载导致该卡**失配**（`signal` 由非 null 变 null）；
  2. DBC 重载导致同名信号的**定义变化**——值域不可比，保留旧样本会画出假信号；
  3. **失配恢复**（`signal` 由 null 变非 null）——旧值域与新值域不可比；
  4. mux 分支切换；
  5. **通道切换**（`ActiveChannel.Id` 变化）——否则新旧总线的同名报文数据混合，画出假信号；
  6. 卡片被删除时由 VM 释放缓冲引用（无外部持有者即被 GC）。

**定义比较放在 `Rebind` 内，且必须有旧定义可比**：`BenchCardViewModel` 在 `Rebind` 前保留旧的 `Signal` 引用（现有实现已有 `Signal` 属性），逐字段比较 `Factor/Offset/Min/Max/StartBit/Length/ByteOrder/ValueType`；任一不同即 `Clear()`。**不得**实现成「任何重载都清空」——DBC 重载但信号定义未变时，趋势应当保留。
- **面板关闭（`Unloaded`）不清空**：同一进程内重开窗口，趋势曲线连续（缓冲由 singleton VM 持有）。进程重启后缓冲清零，**不持久化**——与武装/周期运行态口径一致。
- 关闭时长超过窗口（>30 s）后重开：旧样本全部被时间窗过滤，**曲线从空开始重新积累**，不是「接上之前的曲线」。这是预期行为，不是缺陷。

## 6. 布局持久化（schema v2）

### 6.1 数据结构

`BenchPanelCard` 增加可选字段：

```csharp
public sealed record BenchPanelCard(
    BenchCardRole Role,
    string MessageName,
    string SignalName,
    uint OriginalMessageId,
    BenchControlKind? ControlKind = null);   // null = 用户未选择，按 §3.2 推导
```

`BenchPanelStore.CurrentVersion` 升为 `2`。`CardFile` 的 `controlKind` **按字符串读**，不用枚举直反序列化：

```csharp
[JsonPropertyName("controlKind")] public string? ControlKind { get; set; }
```

### 6.2 实现要点（版本判定必须改）

现有 `Load` 顶部是 `file.Version != CurrentVersion` 一刀切重置（`BenchPanelStore.cs:67-72`）。必须改为：

```csharp
if (file is null || file.Version < 1 || file.Version > 2)
{
    LogVersionRejected(_logger, _path, file?.Version ?? 0);
    WasReset = true;
    return BenchPanelLayout.Empty;
}
```

- `version == 1` 与 `version == 2` **共用同一条反序列化路径**：v1 JSON 不含 `controlKind` 键，STJ 会把 `CardFile.ControlKind` 留为 `null`，自然得到「用户未选择」。**不需要单独的 v1 DTO。**
- `version == 1` 时**不置 `WasReset`**；下次 `Save` 以 v2 写回。升级是读路径行为，不改写文件本身。

### 6.3 未知 controlKind 的容错粒度

**一个非法枚举值不得导致整个面板重置。** 现方案（`WasReset = true` + 重置为 `Empty`）会连带丢掉所有卡片、顺序、mux 分支、停发组、折叠态与周期值——用「避免静默丢失一个形态选择」去正当化「显式丢掉整个面板」是不成立的。

**转换层（唯一）**：字符串 → 枚举的解析**只在 `BenchPanelStore.Load` 内完成**。`BenchPanelCard.ControlKind` 永远是已解析的 `BenchControlKind?`，VM 不再接触原始字符串。

```csharp
// 逐卡解析，在 Load 构造 BenchPanelLayout 时
BenchControlKind? kind = null;
if (Enum.TryParse<BenchControlKind>(c.ControlKind, ignoreCase: true, out var k)
    && Enum.IsDefined(k))
{
    kind = k;
}
else if (!string.IsNullOrWhiteSpace(c.ControlKind))
{
    unrecognized.Add((c.MessageName, c.SignalName));  // 收集诊断
}
```

保存时对称：`ControlKind?.ToString()`，`null` 写 `null`（JSON 里省略或写 null，二者读回都是 `null`）。

**加载诊断的数据通道（C4 修订）**：`BenchPanelStore` 除 `WasReset` 外新增：

```csharp
/// <summary>本次 Load 中控件形态无法识别、已回落默认值的卡片。</summary>
public IReadOnlyList<(string MessageName, string SignalName)> UnrecognizedControlKinds { get; }
```

- `Load()` 与 `UnrecognizedControlKinds` 的读取**都限定在 UI 线程**（与 §5.3 缓冲线程契约口径一致）；`BenchPanelStore` 虽是 DI singleton，但所有 `Load` 调用点都在 UI 线程，不存在并发覆盖；
- 每次 `Load()` 开始时清空，本次加载的解析结果写回；
- `BenchPanelViewModel.LoadLayout` 读取它，写入可绑定的 `int UnrecognizedControlKindCount`（或直接透传列表），供面板顶部提示绑定；
- 面板顶部提示为**非阻塞**一行：「N 张卡的控件形态无法识别，已按默认形态显示」，`N == 0` 时 `Collapsed`；
- 日志记录同样列出 `(messageName, signalName)` 清单。

测试断言：「未知值不减少卡片数量、其余字段完好、`UnrecognizedControlKinds` 含该卡」，而**不是** `WasReset == true`。

### 6.4 缺失 version 字段

`LayoutFile.Version` 无初始化值，JSON 缺 `version` 键时 STJ 给 `0`，按 §6.2 的 `version < 1` 判为不支持版本 → `WasReset = true` 重置。

这是**预期行为**：正常由本 Store 保存的文件总带 `version`；手写或损坏的文件不应被猜测。文档明确此点，避免被误解为「兼容无版本文件」。

### 6.5 保存

`CaptureLayout` 必须带上当前卡片的**用户选择**（`UserControlKind`），而不是解析后的有效形态。两者不同：控制卡选了 Gauge 时有效形态落回 Slider，但布局里仍保存 `Gauge`，以便角色改变后重新生效。

现有实现（`BenchPanelViewModel.cs:1276-1282`）对未物化槽位直接复用 `s.Saved`：

```csharp
var cards = _slots.Select(s => s.Card is { } c
    ? new BenchPanelCard(c.Role, c.MessageName, c.SignalName, s.Saved.OriginalMessageId)
    : s.Saved).ToArray();
```

- **物化分支**改为 `new BenchPanelCard(c.Role, c.MessageName, c.SignalName, s.Saved.OriginalMessageId, c.UserControlKind)`。
- **未物化分支（`Slot.Card == null`，无 DBC 启动时由 `EnsureSlotsSeeded` 播种）必须保持 `s.Saved` 原样透传**，不得重建 record、不得 `with { ControlKind = null }` 清零——否则无 DBC 会话中任何一次 `SaveLayout`（改周期值、折叠组都会触发）都会抹掉 v2 文件里已有的形态选择。

## 7. 卡片 UI

### 7.1 渲染分支（必须改造现有两条触发器）

现有 XAML 有两条互斥触发器，**只「追加三个模板触发器」会导致图形全被隐藏或与大号数字同时出现**：

- `ContentControl` 在 `Role==Mon` 或 `IsMismatched` 时整体 `Collapsed`（:231-254）；
- 大号读回值 `StackPanel` 只判 `Role==Mon` 就显示（:256-278），不看形态。

**唯一互斥规则**（三选一，不得重叠）：

| 显示内容 | 条件（XAML 可绑定形式） |
|---|---|
| 绘图区：控制值控件（四个 `DataTemplate`） | `Role==Ctrl && !IsMismatched` |
| 绘图区：图形控件（Gauge / Bar / Trend） | `Role==Mon && !IsMismatched && CanShowGraphical && EffectiveControlKind ∈ {Gauge, Bar, Trend}` |
| 绘图区：空（不渲染任何控件） | `Role==Mon && !IsMismatched && (!CanShowGraphical \|\| EffectiveControlKind == null)` |
| 读数行 + 时延行 | `Role==Mon`（**恒显示**，与绘图区形态无关） |

三行「绘图区」互斥且穷尽；读数行与时延行**不参与**该互斥——§4.3 要求它们在图形下方固定保留。原表述把「大号读回值」当成与图形互斥的第三种内容，与 §4.3 冲突，本次订正为「绘图区」与「读数行」两个独立维度。

`HasUsableRange` 是静态谓词，**XAML 不能直接绑定**；一律通过 VM 的 `CanShowGraphical` 布尔属性判断，不得在 XAML 里拼静态方法调用。

实现要求：

1. 现有 `ContentControl` 的 `Role==Mon` 触发器**保留**（控制值控件仍然只给控制卡）。
2. 大号读回值（读数行）的触发器**保持「只判 `Role==Mon`」不变**——读数行与绘图区互不影响。
3. 图形控件是新增的第三个区块，不与前两者共享 `ContentControl`。

**值读数行与时延行独立于形态**：图形控件下方固定跟「大号读数 + 单位」和「时延」两行（§4.3）。图形只替换**绘图区**，不替换读数与时延——否则换成表盘后用户就看不到「X.Xs 前未收到」了。

新增 VM 成员（`BenchCardViewModel`）：

| 成员 | 说明 |
|---|---|
| `double FeedbackNumeric` | 当前反馈数值；无值 `double.NaN`。**从现有 `FeedbackValue` 派生**，不新建第四份反馈状态。停更时保留最后值 |
| `BenchDisplayState DisplayState` | §4.4 的四态结果；控件唯一的状态输入 |
| `bool CanShowGraphical` | **可绑定属性** = `Role==Mon && HasUsableRange(Signal) && !IsMismatched`。XAML 直接绑它，不得在 XAML 里调静态方法 |
| `BenchTrendBuffer TrendBuffer` | 环形缓冲本体，引用恒定 |
| `int TrendRevision` | 缓冲 `Revision` 的透传 |
| `BenchControlKind? UserControlKind` | 用户选择（可写，触发 `SaveLayout`） |
| `BenchControlKind? EffectiveControlKind` | §3.2 解析结果 |
| `string? RangeInvalidNote` | 量程无效说明（仅监视卡） |

**`CanShowGraphical` 必须在构造、`Rebind`、以及 `Signal` 变化时发通知**——否则 DBC 重载导致量程从有效变无效后，XAML 仍显示图形控件。§7.2 右键菜单里 Gauge/Bar/Slider 的禁用态也绑它（或其反面 `CanShowGraphical == false`），保证菜单与渲染用同一个判据。

**趋势数据流**：`BenchTrendPlot.Buffer` 绑定 `TrendBuffer`（引用不变），`Revision` 绑定 `TrendRevision`。控件在 `OnRender` 内 `Buffer.CopyTo(_reusedSpan)`。**VM 不暴露 `IReadOnlyList<BenchTrendSample>`，不做每拍复制**——10 卡 × 30 Hz × 1024 元素会产生约 7 MiB/s 的无谓 Gen0 分配。

**模板绑定必须用 `EffectiveControlKind`，不得用 `ControlKind`**，否则角色不相容时的落回逻辑失效。

### 7.2 右键菜单（按角色只显示可用组）

现有右键菜单（上移 / 下移 / 删除）前增加「形态」子菜单。**只渲染当前角色可用的形态组**，不显示另一角色的永久灰项：

监视卡：

```
形态 ▸
  ● 大数字          （清除选择 → null）
  ○ 表盘            （HasUsableRange 为 false 时禁用）
  ○ 填充条          （HasUsableRange 为 false 时禁用）
  ○ 趋势
```

控制卡：

```
形态 ▸
  ● 数值框
  ○ 滑块            （HasUsableRange 为 false 时禁用）
  ○ 开关
  ○ 下拉
```

- 当前生效项前打勾（`IsChecked`）。
- 因量程不可用的项 `IsEnabled = false`，并设 `ToolTipService.ShowOnDisabled="True"`（仓库已有先例 `BenchPanelView.xaml:481`）——否则用户只看到灰项、看不到原因。
- 选中即写 `UserControlKind` 并立即 `SaveLayout()`（与现有「添加后立即写布局」一致）。
- 「大数字」项把 `UserControlKind` 置回 `null`。

**接线方式（B5 修订）**：现有 `ContextMenu` 是静态 XAML 且**不继承 `DataContext`**，靠 `PlacementTarget` 回取卡片。形态子菜单在 `SubmenuOpened` 时由 `BenchPanelView.BuildShapeMenu(card)` **代码动态构建**——菜单项随角色与量程变化，静态 XAML 无法表达「量程无效时禁用」这类动态条件。选择代码构建的另一个收益是可直接单测（`BenchPanelViewLayoutTests`）。

> 实现注：`MenuItem` 在没有任何子项时角色是普通命令项，子菜单不会打开、`SubmenuOpened` 永不触发。因此 XAML 里保留一个 `Visibility="Collapsed"` 的占位子项，它在首次弹出时即被清空替换。

**角色不可变**：`BenchCardViewModel.Role` 是只读属性，实例生命周期内不会改变。§3.2/§10 所说的「角色变化」指**重建卡片**（删除后以另一角色重新添加），不是同一实例切换角色；菜单不需要动态重建。

### 7.3 失配、量程无效与停更

- **失配卡**（`IsMismatched`）：不渲染任何图形控件，显示现有灰显与 `MismatchNote`。
- **量程无效**：落回大号读回值 + `RangeInvalidNote`（§3.3，监视卡专用，不复用被隐藏的 `SendableReason`）。
- **停更**（`IsStale`）：按 §4.4 三态处理——**保留最后指针位置/填充长度/读数，整体转灰**；趋势曲线在该时段断开（`HasValue=false`），不连线。
- **DBC 重载**：`Rebind` 必须用新的 `signal`/`tables` 重新跑 `ResolveForCard(role, signal, tables, UserControlKind)` 算 `EffectiveControlKind`；若 `HasUsableRange` 由 true 变 false，自动落回大号读回值。定义变化或失配恢复时 `TrendBuffer.Clear()`（§5.4）。

## 8. 测试

### 8.1 纯类

| 文件 | 用例 |
|---|---|
| `BenchTrendBufferTests`（新建） | 容量回绕保持最旧在前；`Append` 后 `Revision` 自增；`Clear` 归零；`CopyTo` 长度不足抛异常；`hasValue=false` 的样本被原样保存；1024 容量下按时间戳回绕正确 |
| `BenchControlKindResolverTests`（新建或扩展） | 用户选择优先；控制卡选 Gauge 落回推导值；监视卡无选择返回 `null`；`signal == null` 时 Ctrl→Numeric / Mon→null 且**不抛 NRE**；`HasUsableRange` 对 `[0\|0]`、`Min>Max`、非有限返回 false；`IsCompatible` 四组组合 |
| `BenchPanelStoreTests`（扩展） | v1 文件读入 → 全部 `ControlKind == null` 且 `WasReset == false`；v2 往返保真；**未知 `controlKind` 字符串 → 该卡 `null`、其余卡片与组状态完好、`WasReset == false`、卡片数不减少**；v0/v3 → 重置 |

### 8.2 STA 控件

沿用 `NmHoverCardTests` 的真实窗口 + Render pump 模式，`[Collection(WpfAppTestCollection.Name)]`。

| 文件 | 用例 |
|---|---|
| `BenchGaugeTests` | 值变化触发重绘；量程无效时不绘制（`RenderCount` 不增）；**鼠标按下 + 移动后 `Value` 不变**（只读约束）；§4.4 四态各一例（不可解码 / 无数据 / 停更保留指针 / 正常） |
| `BenchBarTests` | 同上；停更时填充长度保留 |
| `BenchTrendPlotTests` | `Revision` 变化触发重绘；`Buffer` 引用不逐拍更换；`HasValue=false` 的样本处折线断开；空样本不崩；关闭超窗后重开曲线为空 |

**测试钩子**：三个控件各暴露 `internal int RenderCount { get; }`（每次 `OnRender` 实际完成绘制后自增），供 STA 测试断言「是否重绘」。`GeometryRebuildCount` 仅 `SignalPlot` 有，本设计不复用该名称。

### 8.3 VM 与布局

| 文件 | 用例 |
|---|---|
| `BenchCardViewModelTests`（扩展） | 切换形态后 `Value` 不变；`FeedbackNumeric` 在无反馈时为 `NaN`、停更时保留最后值；**`DisplayState` 四态各一例**（含 `IsStale && NaN` → `NoData`）；`CanShowGraphical` 在 `Rebind` 后随量程变化发通知；趋势缓冲随 `ApplyFeedback` 推进 |
| `BenchPanelViewLayoutTests`（新建） | 监视卡右键菜单含「表盘/填充条/趋势」，控制卡不含；量程无效时对应项 `IsEnabled == false`；当前形态打勾；**五种卡（控制卡 / 默认监视卡 / 表盘 / 填充条 / 趋势）各自断言绘图区唯一可见（读数行与时延行对监视卡恒显示）** |
| `BenchPanelViewModelCycleTests`（扩展） | 形态切换后 `SaveLayout` 写入 `controlKind`；v1 布局加载后面板正常渲染；**三条提前返回路径（无 DBC / 无通道 / 快照缺失）都留下 `HasValue=false` 样本**；通道切换后缓冲清空 |

### 8.4 不做

- 像素截图比对。
- 仪表指针角度的数值断言（靠手测）。
- 真实帧率计时断言。

## 9. 性能

### 9.1 内存

- `BenchTrendSample` 顺序布局：`long`(8) + `double`(8) + `bool`(1) + 尾部填充(7) = **24 B**。
- 每卡 1024 × 24 B = 24,576 B ≈ 24 KB；10 张趋势卡 ≈ 240 KB。可忽略。

### 9.2 VM 分配成本

- `RefreshFeedback` 每拍为每张趋势卡做一次 `Append`（O(1)）与一次 `Revision++`。10 卡 ≈ 303 次/秒，本身可忽略。
- **趋势数据不每拍复制**：VM 暴露 `BenchTrendBuffer` 引用（恒定不变）+ `TrendRevision`；控件在 `OnRender` 内 `CopyTo` 到自有复用数组。若按每拍新建 1024 元素数组实现，10 卡 × 30 Hz ≈ **7 MiB/s** 的无谓 Gen0 分配（数组 24,576 B + 对象头，约 303 次/秒）。

> **phase2 修订**：本节的「零分配」准确范围是**样本拷贝与缓冲管理**。
> 几何构建（每段 `StreamGeometry`、`Pen`、`List`）一期即每帧分配，phase2 不改变该口径。

### 9.3 渲染成本（这才是主要开销）

- `Append` 是 O(1) **不能推出**「对 33 ms 节拍无影响」。真正新增的成本是每拍遍历可见样本、构建折线 `StreamGeometry`、以及表盘/填充条的弧线与文本创建。
- `Revision` 必须通过 `AffectsRender` 或显式 DP 回调触发失效，**不能假定 int DP 自动重绘**。
- WPF 会把同一渲染周期内的多次 `InvalidateVisual` 合并，因此「303 次失效请求/秒」≠「303 次完整重绘/秒」；界面繁忙时 `Background` 优先级定时器还会降频。**文档不承诺固定 30 Hz 完整重绘。**
- 优化要求：
  - 静态网格、刻度线、量程端点文字**缓存**，只在量程/尺寸/字体/主题变化时重建；
  - 每拍只重建数据层（折线 / 指针 / 填充）；
  - 不做动画插值。
- 最终以 §11 的手测为必要验收，而不是现在断言「不影响」。

### 9.4 复用边界（不要照抄 SignalPlot）

`SignalPlot`（`feature/signal-plot` 分支）约 890 行，其中缩放、拖拽、十字光标、图例、多系列、自动量程**本文档都不需要**，不能按行数估工作量。

可复用的是**模式**：

- DP 脏标记 + `DrawingVisual` 分层 + `VisualCollection` 接入；
- 文本测量缓存（键含 `text/fontSize/pixelsPerDip/culture`，设条目上限）；
- 坐标换算与静态/动态层分离。

**不可照搬**的是 `SignalPlot.DrawSeries` 的分配模式——它每次重建都新建 `xs`/`ys` 两个数组并调用 `ColumnAggregator`，与 §9.2 的零逐拍分配目标冲突。趋势控件必须复用自有数组。

## 10. 风险

1. **只读约束被后人改坏**：三个控件加拖拽只需几行代码，且看起来是「增强」。缓解：§8.2 的只读断言 + 控件内注释。
2. **趋势曲线伪造数据**：任何插值/平滑/补点都会让曲线说谎。缓解：`HasValue=false` 断开折线，且该行为有测试。
3. **v1 文件升级的静默丢失**：若升级路径漏掉某字段，用户重开面板会丢卡。缓解：v1 读入测试断言卡片数量与身份字段全部保留；§6.4 明确未物化槽位原样透传。
4. **形态与角色不相容时的困惑**：用户把控制卡改成监视卡后，之前的 Gauge 选择突然生效。这是设计意图（保留选择），但需要在右键菜单里让当前生效项可见。
5. **量程语义与发送口径分叉**：`HasUsableRange` 只看范围，`IsSendable` 还看 `Factor`。监视卡不需要 `Factor`，两套谓词各自成立；但若将来有人把 `HasUsableRange` 当成 `IsSendable` 用会出错。缓解：两个方法放在同一类型里、注释互相引用。
6. **线程契约被破坏**：缓冲无锁，只在 UI 线程访问（§5.3）。若将来把采样移进 `BenchFrameHub.OnFrame` 以省 UI 解码，会与渲染并发。缓解：§5.3 明文禁止 + 缓冲类顶部注释。
7. **显隐三态重叠**：§7.1 的绘图区三行规则若不互斥，会出现「绘图区同时渲染两个控件」或「绘图区都不显示」。缓解：`BenchPanelViewLayoutTests` 对五种形态各断言绘图区唯一可见（读数行恒显示）。

## 11. 验收

1. 添加一张监视卡 → 右键「形态」→ 可选「表盘 / 填充条 / 趋势」→ 选中后卡片立即换形态。
2. 关闭并重开台架面板 → 形态保持（布局文件 v2）。
3. 用 v1 布局文件打开 → 不报错、不丢卡，形态按 DBC 推导。
4. 控制卡右键菜单里**没有**「表盘 / 填充条 / 趋势」三项。
5. 在表盘 / 填充条 / 趋势上按住鼠标拖动 → 卡片值不变、不触发发送。
6. 趋势曲线在停更期间断开，不连线跨越空档。
7. `[0|0]` 范围的信号：右键菜单里「表盘 / 填充条」应为**禁用**（量程无效）；手改布局文件把该卡 `controlKind` 写成 `"Gauge"` 后重开 → 落回大号读回值，卡头显示「量程无效，无法显示仪表」。
   > 原表述写「选『表盘』」不可执行——§7.2 规定量程无效时该菜单项 `IsEnabled = false`，菜单路径选不到。
8. 信号停更后 → 表盘保留最后指针位置与读数、整体转灰，并显示「X.Xs 前未收到」（**不是空表盘**）。
9. 建五种卡各一张（控制卡 / 默认监视卡 / 表盘 / 填充条 / 趋势），逐张检查：**每张卡任一时刻绘图区只有一个可见区块（读数行与时延行对监视卡恒显示）**，不出现「两个绘图区同时显示」或「绘图区都不显示」。
10. 断开通道后等 30 s → 趋势曲线在该时段显示为断口，**不连接**停更前后的有效样本。
11. 切换 CAN 通道 → 趋势曲线清空重画，不混合切换前数据。
12. 手改布局文件把某卡 `controlKind` 写成 `"bogus"` → 该卡回落默认形态，**其余卡片与组状态全部保留**，面板顶部提示 N 张卡形态无法识别。
13. `dotnet build tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj` 通过。
14. 定向测试全绿：`--filter "FullyQualifiedName~Bench"`
15. 手测：10 张趋势卡 + 10 张表盘，33 ms 刷新下界面不卡顿；CPU 只作诊断记录，不设跨机器阈值。

## 12. 对既有 spec 的修订

`2026-11-27-bench-panel-design.md` 需要同步修改三处：

| 位置 | 原文 | 改为 |
|---|---|---|
| §2 非目标 | 「图形绘制类控件（无曲线、无仪表盘）。」 | 「自由摆放画布、仪表主题、趋势缩放（一期不做）。监视卡提供只读表盘/填充条/趋势，见 `2026-11-28-bench-instrument-controls-design.md`。」 |
| §5.3 卡片 | 只列四种控件 | 增加一句：「监视卡另有三种只读图形控件，形态可由用户在右键菜单选择。」 |
| §6 控件形态判定 | 「不提供任何「手动改控件形态」的入口。」 | 「默认由 DBC 推导；用户可在卡片右键菜单改为角色允许的任意形态，选择存入布局文件。」 |
| §6 末 | —— | 增加一行：「布局文件 schema 升为 v2，新增可选 `controlKind` 字段；v1 文件按推导值升级，不重置。」 |

## 13. 后续（不在本次范围）

- 控制卡的图形化设值（可拖表盘/旋钮），需要先解决误触防护。（见 `2026-11-29-bench-instrument-phase2-design.md`）
- 仪表主题与配色方案。（见 `2026-11-29-bench-instrument-phase2-design.md`）
- 趋势曲线的时间轴缩放与游标读数。（见 `2026-11-29-bench-instrument-phase2-design.md`）
- 多信号叠加到同一张趋势图。（见 `2026-11-29-bench-instrument-phase2-design.md`）
