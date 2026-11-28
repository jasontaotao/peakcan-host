# 台架面板仪表控件（Bench Instrument Controls）实现计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 让台架面板的监视卡可以在「大数字 / 表盘 / 填充条 / 趋势」四种形态间切换，形态选择持久化到布局文件（schema v2），三种图形控件全部只读。

**Architecture:** 沿用现有「按报文分组的卡片流」结构不动。新增三个 `FrameworkElement` + `DrawingVisual` 自绘控件（不自带定时器，靠 DP 失效重绘）；卡片 VM 增加 `UserControlKind`（用户选择）与 `EffectiveControlKind`（解析结果）两个概念；趋势数据用每卡一个环形缓冲，VM 只暴露缓冲引用 + `Revision`，控件在 `OnRender` 内复制到自有复用数组。

**Tech Stack:** .NET 10 / WPF / CommunityToolkit.Mvvm / xUnit + FluentAssertions / `TreatWarningsAsErrors=true` / `AnalysisMode=Recommended`

**Spec:** `docs/superpowers/specs/2026-11-28-bench-instrument-controls-design.md`

## Global Constraints

- 目标框架 .NET 10，`TreatWarningsAsErrors=true`，`AnalysisMode=Recommended`。新增代码不得引入警告。
- 三个图形控件**只读**：不处理 `MouseLeftButtonDown` / `MouseMove` / `MouseWheel`，不设 `Cursor`，不调 `CaptureMouse()`。唯一允许的鼠标交互是 `ToolTip`。
- 图形控件**不自带定时器**。所有重建发生在 `OnRender`。
- 趋势数据**不每拍复制**：VM 暴露 `BenchTrendBuffer` 引用（恒定）+ `int Revision`；控件 `OnRender` 内 `CopyTo` 到自有复用数组。
- 趋势缓冲**只在 UI 线程访问**。禁止从 `IFrameSink.OnFrame` 或任何接收线程调用 `Append`/`Clear`。
- 趋势曲线在 `HasValue == false` 的样本处**断开折线**，不插值、不平滑、不补点。
- 卡片宽度固定 **206px**，内容宽约 188px。表盘绘图区 **64px 高**、半圆直径上限 **128px**；填充条 **28px**；趋势 **56px**。
- 图形下方固定保留两行：大号读数（`FontSize=20`）+ 时延行。**任何形态都不得省略时延行**。
- 颜色一律走 `Themes/Colors.xaml` 令牌；控件内默认画刷仅作无资源环境兜底。
- 不引入第三方绘图库。
- 不修改 `peakcan-hil-core`。

## Review Focus

| # | 输入 / 条件 | 用户合理预期 | 归属任务 |
|---|---|---|---|
| 1 | 布局文件 `controlKind` 是未知字符串（手改或降级回滚） | 面板照常打开，只有那张卡回落默认形态，其余卡与组状态全在 | Task 3 |
| 2 | 信号停更但之前有值 | 表盘保留最后指针位置、读数保留、整体转灰并显示「X.Xs 前未收到」——**不是空表盘** | Task 5 + Task 4 |
| 3 | 通道切换 | 趋势曲线清空重画，不把两条总线的数据连成一条假曲线 | Task 11 |
| 4 | 无 DBC 启动 → 改周期值（触发保存） | 已有的 `controlKind` 不被抹掉 | Task 11 |
| 5 | 用户在表盘上按住鼠标拖动 | 值不变、不发送 | Task 5 |
| 6 | DBC 重载后信号定义变了（量程从 `[0|100]` 变 `[0|0]`） | 图形控件自动落回大号数字，卡头显示量程无效原因 | Task 4 + Task 12 |
| 7 | 趋势卡在无报文快照期间 | 曲线出现断口，不把停更前后的样本连成直线 | Task 10 |

---

## File Structure

**新建**

| 文件 | 职责 |
|---|---|
| `src/PeakCan.Host.App/Models/Bench/BenchTrendBuffer.cs` | 环形缓冲 + `BenchTrendSample` 样本结构 |
| `src/PeakCan.Host.App/Models/Bench/BenchDisplayState.cs` | 显示状态枚举（`Normal`/`Stale`/`NoData`/`Undecodable`） |
| `src/PeakCan.Host.App/Controls/Bench/BenchGauge.cs` | 半圆表盘自绘控件 |
| `src/PeakCan.Host.App/Controls/Bench/BenchBar.cs` | 水平填充条自绘控件 |
| `src/PeakCan.Host.App/Controls/Bench/BenchTrendPlot.cs` | 迷你趋势折线自绘控件 |
| `src/PeakCan.Host.App/Controls/Bench/BenchPlotGeometry.cs` | 三个控件共用的坐标换算与刻度工具 |
| `tests/PeakCan.Host.App.Tests/Models/Bench/BenchTrendBufferTests.cs` | 缓冲纯类测试 |
| `tests/PeakCan.Host.App.Tests/Models/Bench/BenchControlKindResolverTests.cs` | 形态解析测试 |
| `tests/PeakCan.Host.App.Tests/Controls/Bench/BenchGaugeTests.cs` | 表盘 STA 测试 |
| `tests/PeakCan.Host.App.Tests/Controls/Bench/BenchBarTests.cs` | 填充条 STA 测试 |
| `tests/PeakCan.Host.App.Tests/Controls/Bench/BenchTrendPlotTests.cs` | 趋势 STA 测试 |
| `tests/PeakCan.Host.App.Tests/Views/Bench/BenchPanelViewLayoutTests.cs` | 显隐三态与菜单 STA 测试 |

**修改**

| 文件 | 改动 |
|---|---|
| `Models/Bench/BenchControlKind.cs` | 枚举加三值；加 `IsWritable`/`IsGraphical`/`IsCompatible`/`HasUsableRange`/`ResolveForCard` |
| `Models/Bench/BenchPanelLayout.cs` | `BenchPanelCard` 加 `ControlKind?` |
| `Services/Bench/BenchPanelStore.cs` | 版本 2；范围判定；逐卡容错；`UnrecognizedControlKinds` |
| `ViewModels/Bench/BenchCardViewModel.cs` | 用户选择、有效形态、显示状态、趋势缓冲接入 |
| `ViewModels/Bench/BenchPanelViewModel.cs` | 采样覆盖三处提前返回；`CaptureLayout` 带形态；重建接线 |
| `Views/Bench/BenchPanelView.xaml` | 三个图形模板；显隐三态；右键菜单形态子菜单 |
| `docs/superpowers/specs/2026-11-27-bench-panel-design.md` | §2/§5.3/§6 同步修订（Task 12） |

---

## Task 1: 扩展控件形态枚举与解析器

**Files:**
- Modify: `src/PeakCan.Host.App/Models/Bench/BenchControlKind.cs`
- Test: `tests/PeakCan.Host.App.Tests/Models/Bench/BenchControlKindResolverTests.cs`（新建）

**Interfaces:**
- Consumes: 现有 `Signal`（`PeakCan.HIL.Core.Dbc`）、`ValueTable`、`BenchCardRole`
- Produces:
  - `enum BenchControlKind { Toggle, Enum, Slider, Numeric, Gauge, Bar, Trend }`
  - `static bool IsWritable(BenchControlKind kind)`
  - `static bool IsGraphical(BenchControlKind kind)`
  - `static bool IsCompatible(BenchCardRole role, BenchControlKind kind)`
  - `static bool HasUsableRange(Signal? signal)`
  - `static BenchControlKind? ResolveForCard(BenchCardRole role, Signal? signal, IReadOnlyDictionary<string, ValueTable>? tables, BenchControlKind? userChoice)`

- [ ] **Step 1: 写失败的测试**

创建 `tests/PeakCan.Host.App.Tests/Models/Bench/BenchControlKindResolverTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
// ImplicitUsings 带进 System.ValueType，与 DBC 的 ValueType 同名冲突（仓库既有约定用别名）。
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.Models.Bench;

public class BenchControlKindResolverTests
{
    // Signal 是位置记录（Name, StartBit, Length, Order, ValueType, Factor, Offset,
    // Min, Max, Unit, Receivers, ...），不支持对象初始化器；Length 是 byte。
    private static Signal NewSignal(
        string name = "S", byte length = 8, double min = 0, double max = 100,
        double factor = 1, string? valueTable = null)
        => new(name, 0, length, ByteOrder.LittleEndian, ValueType.Unsigned,
               factor, 0, min, max, "", Array.Empty<string>(),
               ValueTableName: valueTable);

    [Fact]
    public void IsWritable_Covers_Four_Form_Controls()
    {
        BenchControlKindResolver.IsWritable(BenchControlKind.Toggle).Should().BeTrue();
        BenchControlKindResolver.IsWritable(BenchControlKind.Enum).Should().BeTrue();
        BenchControlKindResolver.IsWritable(BenchControlKind.Slider).Should().BeTrue();
        BenchControlKindResolver.IsWritable(BenchControlKind.Numeric).Should().BeTrue();
        BenchControlKindResolver.IsWritable(BenchControlKind.Gauge).Should().BeFalse();
        BenchControlKindResolver.IsWritable(BenchControlKind.Bar).Should().BeFalse();
        BenchControlKindResolver.IsWritable(BenchControlKind.Trend).Should().BeFalse();
    }

    [Fact]
    public void IsGraphical_Covers_Three_Read_Only_Controls()
    {
        BenchControlKindResolver.IsGraphical(BenchControlKind.Gauge).Should().BeTrue();
        BenchControlKindResolver.IsGraphical(BenchControlKind.Bar).Should().BeTrue();
        BenchControlKindResolver.IsGraphical(BenchControlKind.Trend).Should().BeTrue();
        BenchControlKindResolver.IsGraphical(BenchControlKind.Slider).Should().BeFalse();
    }

    [Theory]
    [InlineData(BenchCardRole.Ctrl, BenchControlKind.Slider, true)]
    [InlineData(BenchCardRole.Ctrl, BenchControlKind.Gauge, false)]
    [InlineData(BenchCardRole.Mon, BenchControlKind.Gauge, true)]
    [InlineData(BenchCardRole.Mon, BenchControlKind.Slider, false)]
    public void IsCompatible_Rejects_Cross_Role_Forms(
        BenchCardRole role, BenchControlKind kind, bool expected)
        => BenchControlKindResolver.IsCompatible(role, kind).Should().Be(expected);

    [Theory]
    [InlineData(0, 100, true)]
    [InlineData(0, 0, false)]
    [InlineData(100, 0, false)]
    public void HasUsableRange_Requires_Finite_Ordered_Range(double min, double max, bool expected)
    {
        var signal = NewSignal(min: min, max: max);
        BenchControlKindResolver.HasUsableRange(signal).Should().Be(expected);
    }

    [Fact]
    public void HasUsableRange_False_For_Null_And_NonFinite()
    {
        BenchControlKindResolver.HasUsableRange(null).Should().BeFalse();
        BenchControlKindResolver.HasUsableRange(NewSignal(min: double.NaN, max: 100)).Should().BeFalse();
        BenchControlKindResolver.HasUsableRange(NewSignal(min: 0, max: double.PositiveInfinity)).Should().BeFalse();
    }

    [Fact]
    public void ResolveForCard_User_Choice_Wins_When_Compatible()
    {
        var signal = NewSignal();
        BenchControlKindResolver
            .ResolveForCard(BenchCardRole.Mon, signal, null, BenchControlKind.Gauge)
            .Should().Be(BenchControlKind.Gauge);
    }

    [Fact]
    public void ResolveForCard_Ctrl_With_Graphical_Choice_Falls_Back_To_Derived()
    {
        // Factor 含小数 → Slider
        var signal = NewSignal(factor: 0.5);
        BenchControlKindResolver
            .ResolveForCard(BenchCardRole.Ctrl, signal, null, BenchControlKind.Gauge)
            .Should().Be(BenchControlKind.Slider);
    }

    [Fact]
    public void ResolveForCard_Mon_With_Writable_Choice_Returns_Null()
    {
        // 监视卡选了控制形态（旧文件手改）：落回大号读回值
        var signal = NewSignal();
        BenchControlKindResolver
            .ResolveForCard(BenchCardRole.Mon, signal, null, BenchControlKind.Slider)
            .Should().BeNull();
    }

    [Fact]
    public void ResolveForCard_Mon_Without_Choice_Returns_Null()
    {
        BenchControlKindResolver
            .ResolveForCard(BenchCardRole.Mon, NewSignal(), null, null)
            .Should().BeNull();
    }

    [Fact]
    public void ResolveForCard_Null_Signal_Short_Circuits_Without_Throwing()
    {
        // Resolve(null, …) 会 NRE；必须在 ResolveForCard 内短路
        BenchControlKindResolver
            .ResolveForCard(BenchCardRole.Ctrl, null, null, BenchControlKind.Gauge)
            .Should().Be(BenchControlKind.Numeric);
        BenchControlKindResolver
            .ResolveForCard(BenchCardRole.Mon, null, null, BenchControlKind.Gauge)
            .Should().BeNull();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchControlKindResolverTests"
```
Expected: 编译失败，`BenchControlKindResolver 不包含 IsWritable 的定义`（以及 Gauge/Bar/Trend 未定义）。

- [ ] **Step 3: 实现**

在 `src/PeakCan.Host.App/Models/Bench/BenchControlKind.cs` 顶部，把枚举行改为：

```csharp
/// <summary>
/// 控件形态。前四值可写（控制卡）；后三值只读（监视卡）。
/// 默认由 DBC 推导，用户可在卡片右键菜单改为角色允许的任意形态（spec §3）。
/// </summary>
public enum BenchControlKind { Toggle, Enum, Slider, Numeric, Gauge, Bar, Trend }
```

在 `BenchControlKindResolver` 类内、`Resolve` 方法之前插入：

```csharp
    /// <summary>可写控件：只能用于控制卡。</summary>
    public static bool IsWritable(BenchControlKind kind)
        => kind is BenchControlKind.Toggle or BenchControlKind.Enum
                or BenchControlKind.Slider or BenchControlKind.Numeric;

    /// <summary>只读图形控件：只能用于监视卡。</summary>
    public static bool IsGraphical(BenchControlKind kind)
        => kind is BenchControlKind.Gauge or BenchControlKind.Bar or BenchControlKind.Trend;

    /// <summary>形态与角色是否相容。控制卡要可写，监视卡要只读图形。</summary>
    public static bool IsCompatible(BenchCardRole role, BenchControlKind kind)
        => role == BenchCardRole.Ctrl ? IsWritable(kind) : IsGraphical(kind);

    /// <summary>
    /// 图形控件需要可用量程。<c>[0|0]</c>、反向范围、非有限值都画不出正确仪表。
    /// 注意：这只关心范围；<see cref="IsSendable"/> 还看 Factor，两者口径不同，不可互换。
    /// </summary>
    public static bool HasUsableRange(Signal? signal)
        => signal is not null
           && double.IsFinite(signal.Min)
           && double.IsFinite(signal.Max)
           && signal.Min < signal.Max;

    /// <summary>
    /// 卡片的有效形态。判定自上而下短路（spec §3.2）：
    /// 1. signal 为 null（失配卡）→ Ctrl 走 Numeric，Mon 走 null；
    /// 2. 用户选择且角色相容 → 用户选择；
    /// 3. 控制卡 → DBC 推导值；
    /// 4. 监视卡 → null（大号读回值）。
    /// 返回 null 表示「不渲染图形控件，用大号读回值」。
    /// </summary>
    public static BenchControlKind? ResolveForCard(
        BenchCardRole role, Signal? signal,
        IReadOnlyDictionary<string, ValueTable>? tables, BenchControlKind? userChoice)
    {
        // 必须在内部短路：Resolve 收非空 Signal，传 null 会 NRE。
        if (signal is null)
            return role == BenchCardRole.Ctrl ? BenchControlKind.Numeric : null;

        if (userChoice is { } choice && IsCompatible(role, choice))
            return choice;

        return role == BenchCardRole.Ctrl ? Resolve(signal, tables) : null;
    }
```

- [ ] **Step 4: 跑测试确认通过**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchControlKindResolverTests"
```
Expected: 全部 PASS。

- [ ] **Step 5: 跑既有 bench 测试确认没回归**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~Bench"
```
Expected: 全部 PASS（枚举加值不影响现有逻辑）。

- [ ] **Step 6: 提交**

```bash
git add src/PeakCan.Host.App/Models/Bench/BenchControlKind.cs \
        tests/PeakCan.Host.App.Tests/Models/Bench/BenchControlKindResolverTests.cs
git commit -m "feat(bench): add graphical control kinds and per-card resolver"
```

---

## Task 2: 趋势环形缓冲

**Files:**
- Create: `src/PeakCan.Host.App/Models/Bench/BenchTrendBuffer.cs`
- Test: `tests/PeakCan.Host.App.Tests/Models/Bench/BenchTrendBufferTests.cs`（新建）

**Interfaces:**
- Produces:
  - `readonly record struct BenchTrendSample(long TimestampMs, double Value, bool HasValue)`
  - `sealed class BenchTrendBuffer`
    - `BenchTrendBuffer(int capacity = 1024)`
    - `int Count { get; }`
    - `int Capacity { get; }`
    - `int Revision { get; }`
    - `void Append(long timestampMs, double value, bool hasValue)`
    - `void Clear()`
    - `void CopyTo(Span<BenchTrendSample> destination)`

> 不提供 `AsSpan()`：环形回绕时不存在连续的「按时间顺序」片段，返回裸 span 会让调用方
> 误以为拿到了完整序列。`CopyTo` 是唯一读取入口，也正好匹配控件「复用数组 + 零分配」的用法。

- [ ] **Step 1: 写失败的测试**

创建 `tests/PeakCan.Host.App.Tests/Models/Bench/BenchTrendBufferTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Models.Bench;

namespace PeakCan.Host.App.Tests.Models.Bench;

public class BenchTrendBufferTests
{
    [Fact]
    public void Empty_Buffer_Has_Zero_Count_And_Revision()
    {
        var buffer = new BenchTrendBuffer(4);
        buffer.Count.Should().Be(0);
        buffer.Revision.Should().Be(0);
        buffer.Capacity.Should().Be(4);
    }

    [Fact]
    public void Append_Increments_Count_And_Revision()
    {
        var buffer = new BenchTrendBuffer(4);
        buffer.Append(1000, 1.5, true);
        buffer.Append(1033, 2.5, true);

        buffer.Count.Should().Be(2);
        buffer.Revision.Should().Be(2);
    }

    [Fact]
    public void CopyTo_Emits_Oldest_First()
    {
        var buffer = new BenchTrendBuffer(4);
        buffer.Append(1000, 1.0, true);
        buffer.Append(1033, 2.0, true);
        buffer.Append(1066, 3.0, true);

        var destination = new BenchTrendSample[3];
        buffer.CopyTo(destination);

        destination.Select(s => s.Value).Should().Equal(1.0, 2.0, 3.0);
        destination.Select(s => s.TimestampMs).Should().Equal(1000L, 1033L, 1066L);
    }

    [Fact]
    public void Wrapping_Keeps_Newest_Samples_In_Time_Order()
    {
        var buffer = new BenchTrendBuffer(3);
        for (var i = 0; i < 5; i++) buffer.Append(1000 + i * 10, i, true);

        var destination = new BenchTrendSample[3];
        buffer.CopyTo(destination);

        // 容量 3，写入 5 个 → 保留最后 3 个
        destination.Select(s => s.Value).Should().Equal(2.0, 3.0, 4.0);
        buffer.Count.Should().Be(3);
    }

    [Fact]
    public void HasValue_False_Samples_Are_Stored_Verbatim()
    {
        var buffer = new BenchTrendBuffer(4);
        buffer.Append(1000, 1.0, true);
        buffer.Append(1033, double.NaN, false);

        var destination = new BenchTrendSample[2];
        buffer.CopyTo(destination);

        destination[1].HasValue.Should().BeFalse();
        destination[1].Value.Should().Be(double.NaN);
    }

    [Fact]
    public void Clear_Resets_Count_And_Bumps_Revision()
    {
        var buffer = new BenchTrendBuffer(4);
        buffer.Append(1000, 1.0, true);
        buffer.Append(1033, 2.0, true);
        var revisionBefore = buffer.Revision;

        buffer.Clear();

        buffer.Count.Should().Be(0);
        buffer.Revision.Should().BeGreaterThan(revisionBefore,
            "Clear 也必须推进 Revision，否则控件不知道要重绘成空曲线");
    }

    [Fact]
    public void CopyTo_Rejects_Too_Small_Destination()
    {
        var buffer = new BenchTrendBuffer(4);
        buffer.Append(1000, 1.0, true);
        buffer.Append(1033, 2.0, true);

        var act = () => buffer.CopyTo(new BenchTrendSample[1]);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Default_Capacity_Is_1024()
        => new BenchTrendBuffer().Capacity.Should().Be(1024);

    [Fact]
    public void Capacity_Must_Be_Positive()
    {
        var act = () => new BenchTrendBuffer(0);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void Sample_Size_Is_24_Bytes()
        => System.Runtime.InteropServices.Marshal.SizeOf<BenchTrendSample>().Should().Be(24);
}
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchTrendBufferTests"
```
Expected: 编译失败，`BenchTrendBuffer` 未定义。

- [ ] **Step 3: 实现**

创建 `src/PeakCan.Host.App/Models/Bench/BenchTrendBuffer.cs`：

```csharp
namespace PeakCan.Host.App.Models.Bench;

/// <summary>
/// 趋势曲线的一个采样点。<see cref="HasValue"/> 为 false 表示该时刻没有可信数据
/// （停更 / 不可解码 / 分支未激活 / 快照缺失），渲染时必须在这些点断开折线。
/// 顺序布局：long(8) + double(8) + bool(1) + 填充(7) = 24 B。
/// </summary>
public readonly record struct BenchTrendSample(long TimestampMs, double Value, bool HasValue);

/// <summary>
/// 单张卡的趋势环形缓冲。纯数据类，无 WPF 依赖。
/// <para>
/// <b>线程契约：只在 UI 线程访问。</b>禁止从 <c>IFrameSink.OnFrame</c> 或任何接收线程
/// 调用 <see cref="Append"/> / <see cref="Clear"/>——内部无锁，依据是
/// <c>RefreshFeedback</c> 跑在 UI DispatcherTimer 上。
/// </para>
/// </summary>
public sealed class BenchTrendBuffer
{
    public const int DefaultCapacity = 1024;

    private readonly BenchTrendSample[] _samples;
    private int _head;
    private int _count;

    public BenchTrendBuffer(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _samples = new BenchTrendSample[capacity];
    }

    public int Capacity => _samples.Length;
    public int Count => _count;

    /// <summary>每次 Append / Clear 自增，供控件判断是否需要重绘。</summary>
    public int Revision { get; private set; }

    public void Append(long timestampMs, double value, bool hasValue)
    {
        var slot = (_head + _count) % _samples.Length;
        if (_count < _samples.Length)
        {
            _count++;
        }
        else
        {
            // 满：覆盖最旧，头指针前移。
            _head = (_head + 1) % _samples.Length;
        }
        _samples[slot] = new BenchTrendSample(timestampMs, value, hasValue);
        Revision++;
    }

    public void Clear()
    {
        _head = 0;
        _count = 0;
        // 必须推进 Revision：否则控件不知道要重绘成空曲线。
        Revision++;
    }

    /// <summary>按时间顺序（最旧在前）复制到目标数组。</summary>
    public void CopyTo(Span<BenchTrendSample> destination)
    {
        if (destination.Length < _count)
            throw new ArgumentException(
                $"Destination shorter than Count ({destination.Length} < {_count}).",
                nameof(destination));

        var firstRun = Math.Min(_count, _samples.Length - _head);
        _samples.AsSpan(_head, firstRun).CopyTo(destination);
        if (_count > firstRun)
            _samples.AsSpan(0, _count - firstRun).CopyTo(destination[firstRun..]);
    }
}
```

- [ ] **Step 4: 跑测试确认通过**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchTrendBufferTests"
```
Expected: 全部 PASS。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Models/Bench/BenchTrendBuffer.cs \
        tests/PeakCan.Host.App.Tests/Models/Bench/BenchTrendBufferTests.cs
git commit -m "feat(bench): add trend ring buffer with gap samples"
```

---

## Task 3: 布局 schema v2（含逐卡容错）

**Files:**
- Modify: `src/PeakCan.Host.App/Models/Bench/BenchPanelLayout.cs`
- Modify: `src/PeakCan.Host.App/Services/Bench/BenchPanelStore.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Bench/BenchPanelStoreTests.cs`（已存在则扩展，不存在则新建）

**Interfaces:**
- Consumes: Task 1 的 `BenchControlKind`
- Produces:
  - `BenchPanelCard(Role, MessageName, SignalName, OriginalMessageId, BenchControlKind? ControlKind = null)`
  - `BenchPanelStore.UnrecognizedControlKinds : IReadOnlyList<(string MessageName, string SignalName)>`
  - `BenchPanelStore.CurrentVersion == 2`

- [ ] **Step 1: 写失败的测试**

先确认测试文件是否存在：

```bash
ls tests/PeakCan.Host.App.Tests/Services/Bench/BenchPanelStoreTests.cs
```

若不存在则创建；存在则在类内追加以下用例（保留既有用例）。文件需要 `using FluentAssertions;`、`using Microsoft.Extensions.Logging.Abstractions;`、`using PeakCan.Host.App.Models.Bench;`、`using PeakCan.Host.App.Services.Bench;`。

**注意既有成员**：该文件已有 93 个用例与 `private BenchPanelStore NewStore(string? file = null)`、`_dir`、`PathFor(string)`、`Dispose()`。**不要新增同名 `NewStore`**——用下面的 `NewIsolatedStore()`，它复用既有的 `_dir` 与 `PathFor`：

```csharp
    /// <summary>
    /// 独立的 store + 文件路径（每个用例一份新文件名，避免与既有用例互相覆盖）。
    /// 注意 <see cref="BenchPanelStore"/> 的第二个参数是<b>文件路径</b>，不是目录。
    /// </summary>
    private (BenchPanelStore Store, string Path) NewIsolatedStore()
    {
        var path = PathFor("v2-" + Guid.NewGuid().ToString("N") + ".json");
        return (new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, path), path);
    }

    [Fact]
    public void V1_File_Loads_With_Null_ControlKind_And_No_Reset()
    {
        var (store, path) = NewIsolatedStore();
        File.WriteAllText(path, """
            { "version": 1, "periodMs": 100,
              "cards": [ { "role": "Ctrl", "messageName": "M", "signalName": "S", "originalMessageId": 929 } ],
              "muxBranches": {}, "stoppedGroups": [], "collapsedGroups": [] }
            """);

        var layout = store.Load();

        store.WasReset.Should().BeFalse();
        layout.Cards.Should().HaveCount(1);
        layout.Cards[0].ControlKind.Should().BeNull();
        layout.Cards[0].MessageName.Should().Be("M");
    }

    [Fact]
    public void V2_Round_Trips_ControlKind()
    {
        var (store, path) = NewIsolatedStore();
        var layout = new BenchPanelLayout(
            PeriodMs: 100,
            Cards: new[]
            {
                new BenchPanelCard(BenchCardRole.Mon, "M", "S", 929, BenchControlKind.Gauge),
            },
            MuxBranches: new Dictionary<string, ushort>(),
            StoppedGroups: Array.Empty<string>(),
            CollapsedGroups: Array.Empty<string>());

        store.Save(layout);
        var reloaded = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance,
            Path.GetDirectoryName(path)!).Load();

        reloaded.Cards[0].ControlKind.Should().Be(BenchControlKind.Gauge);
    }

    [Fact]
    public void Unknown_ControlKind_Degrades_Only_That_Card()
    {
        var (store, path) = NewIsolatedStore();
        File.WriteAllText(path, """
            { "version": 2, "periodMs": 250,
              "cards": [
                { "role": "Mon", "messageName": "M", "signalName": "A", "originalMessageId": 1, "controlKind": "bogus" },
                { "role": "Mon", "messageName": "M", "signalName": "B", "originalMessageId": 1, "controlKind": "Gauge" }
              ],
              "muxBranches": {}, "stoppedGroups": ["M"], "collapsedGroups": ["M"] }
            """);

        var layout = store.Load();

        // 关键：不重置、不丢卡、组状态保留
        store.WasReset.Should().BeFalse();
        layout.Cards.Should().HaveCount(2);
        layout.PeriodMs.Should().Be(250);
        layout.StoppedGroups.Should().ContainSingle("M");
        layout.CollapsedGroups.Should().ContainSingle("M");

        layout.Cards[0].ControlKind.Should().BeNull("未知值回落默认形态");
        layout.Cards[1].ControlKind.Should().Be(BenchControlKind.Gauge);

        store.UnrecognizedControlKinds.Should().ContainSingle()
            .Which.Should().Be(("M", "A"));
    }

    [Fact]
    public void Numeric_String_Is_Not_Treated_As_Enum_Ordinal()
    {
        // Enum.TryParse 会把 "4" 解析成 Gauge（枚举序号）——必须挡掉
        var (store, path) = NewIsolatedStore();
        File.WriteAllText(path, """
            { "version": 2, "periodMs": 100,
              "cards": [ { "role": "Mon", "messageName": "M", "signalName": "A", "originalMessageId": 1, "controlKind": "4" } ],
              "muxBranches": {}, "stoppedGroups": [], "collapsedGroups": [] }
            """);

        var layout = store.Load();

        layout.Cards[0].ControlKind.Should().BeNull();
        store.UnrecognizedControlKinds.Should().ContainSingle();
    }

    [Fact]
    public void Unsupported_Version_Resets()
    {
        var (store, path) = NewIsolatedStore();
        File.WriteAllText(path, """{ "version": 3, "periodMs": 100, "cards": [] }""");

        var layout = store.Load();

        store.WasReset.Should().BeTrue();
        layout.Cards.Should().BeEmpty();
    }

    [Fact]
    public void Missing_Version_Resets()
    {
        var (store, path) = NewIsolatedStore();
        File.WriteAllText(path, """{ "periodMs": 100, "cards": [] }""");

        store.Load();

        store.WasReset.Should().BeTrue("缺失 version 等同 v0，不支持");
    }

    [Fact]
    public void UnrecognizedControlKinds_Is_Cleared_Between_Loads()
    {
        var (store, path) = NewIsolatedStore();
        File.WriteAllText(path, """
            { "version": 2, "periodMs": 100,
              "cards": [ { "role": "Mon", "messageName": "M", "signalName": "A", "originalMessageId": 1, "controlKind": "bogus" } ] }
            """);
        store.Load();
        store.UnrecognizedControlKinds.Should().ContainSingle();

        File.WriteAllText(path, """{ "version": 2, "periodMs": 100, "cards": [] }""");
        store.Load();

        store.UnrecognizedControlKinds.Should().BeEmpty("每次 Load 重新收集，不累积");
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchPanelStoreTests"
```
Expected: 编译失败（`ControlKind` 参数不存在、`UnrecognizedControlKinds` 不存在）。

- [ ] **Step 3: 改布局 record**

在 `src/PeakCan.Host.App/Models/Bench/BenchPanelLayout.cs` 中，把 `BenchPanelCard` 替换为：

```csharp
/// <summary>
/// 布局文件里的一张卡。只存重绑所需身份与用户的形态选择，不存武装。
/// </summary>
/// <param name="OriginalMessageId">仅失配诊断用（提示「原 0x3A1」），不参与重绑。</param>
/// <param name="ControlKind">
/// 用户选择的控件形态；null = 用户未选择，按 DBC 推导（spec §6）。
/// 注意保存的是<b>用户选择</b>而非生效形态：控制卡选了 Gauge 时生效形态落回
/// Slider，但这里仍存 Gauge，以便角色改变后重新生效。
/// </param>
public sealed record BenchPanelCard(
    BenchCardRole Role,
    string MessageName,
    string SignalName,
    uint OriginalMessageId,
    BenchControlKind? ControlKind = null);
```

- [ ] **Step 4: 改 Store**

在 `src/PeakCan.Host.App/Services/Bench/BenchPanelStore.cs`：

1. `CurrentVersion` 改为 `2`：

```csharp
    private const int CurrentVersion = 2;
```

2. 在 `WasReset` 属性旁新增：

```csharp
    /// <summary>
    /// 本次 <see cref="Load"/> 中控件形态无法识别、已回落默认值的卡片。
    /// 每次 Load 重新收集，不累积。供面板顶部提示与诊断日志使用。
    /// </summary>
    public IReadOnlyList<(string MessageName, string SignalName)> UnrecognizedControlKinds { get; private set; }
        = Array.Empty<(string, string)>();
```

3. 把 `Load` 方法整体替换为：

```csharp
    public BenchPanelLayout Load()
    {
        WasReset = false;
        UnrecognizedControlKinds = Array.Empty<(string, string)>();
        try
        {
            if (!File.Exists(_path)) return BenchPanelLayout.Empty;

            var info = new FileInfo(_path);
            if (info.Length > MaxLoadFileBytes)
            {
                LogOversized(_logger, _path, info.Length, MaxLoadFileBytes);
                WasReset = true;
                return BenchPanelLayout.Empty;
            }

            var json = File.ReadAllText(_path);
            var file = JsonSerializer.Deserialize<LayoutFile>(json, JsonOpts);
            // 缺失 version 时 STJ 给 0，按不支持版本重置（手写/损坏文件不猜测）。
            if (file is null || file.Version < 1 || file.Version > CurrentVersion)
            {
                LogVersionRejected(_logger, _path, file?.Version ?? 0);
                WasReset = true;
                return BenchPanelLayout.Empty;
            }

            var unrecognized = new List<(string, string)>();
            var cards = (file.Cards ?? new List<CardFile>())
                .Where(c => !string.IsNullOrWhiteSpace(c.MessageName)
                         && !string.IsNullOrWhiteSpace(c.SignalName))
                .Select(c => new BenchPanelCard(
                    c.Role, c.MessageName, c.SignalName, c.OriginalMessageId,
                    ParseControlKind(c, unrecognized)))
                .ToArray();
            UnrecognizedControlKinds = unrecognized;

            return new BenchPanelLayout(
                PeriodMs: NormalizePeriodMs(file.PeriodMs),
                Cards: cards,
                MuxBranches: file.MuxBranches ?? new Dictionary<string, ushort>(),
                StoppedGroups: (file.StoppedGroups ?? new List<string>()).ToArray(),
                CollapsedGroups: (file.CollapsedGroups ?? new List<string>()).ToArray());
        }
        catch (Exception ex)
        {
            LogCorrupt(_logger, _path, ex);
            WasReset = true;
            return BenchPanelLayout.Empty;
        }
    }

    /// <summary>
    /// 逐卡解析形态字符串。未知值只让该卡回落（返回 null），不重置整个面板。
    /// <para>
    /// 必须显式挡掉纯数字：<c>Enum.TryParse</c> 会把 "4" 解析成枚举序号（Gauge），
    /// 这是静默的错误映射。
    /// </para>
    /// </summary>
    private static BenchControlKind? ParseControlKind(
        CardFile card, List<(string, string)> unrecognized)
    {
        if (string.IsNullOrWhiteSpace(card.ControlKind)) return null;

        var raw = card.ControlKind.Trim();
        if (char.IsDigit(raw[0]) || raw[0] == '-' || raw[0] == '+')
        {
            unrecognized.Add((card.MessageName, card.SignalName));
            return null;
        }

        if (Enum.TryParse<BenchControlKind>(raw, ignoreCase: true, out var kind)
            && Enum.IsDefined(kind))
        {
            return kind;
        }

        unrecognized.Add((card.MessageName, card.SignalName));
        return null;
    }
```

4. `LayoutFile.CardFile` 加字段（注意是 `string?`，不是枚举）：

```csharp
    private sealed class CardFile
    {
        [JsonPropertyName("role")] public BenchCardRole Role { get; set; }
        [JsonPropertyName("messageName")] public string MessageName { get; set; } = "";
        [JsonPropertyName("signalName")] public string SignalName { get; set; } = "";
        [JsonPropertyName("originalMessageId")] public uint OriginalMessageId { get; set; }
        // 按字符串读：未知值不能让整个文档反序列化失败。
        [JsonPropertyName("controlKind")] public string? ControlKind { get; set; }
    }
```

5. `Save` 里的 `Cards` 投影加上形态：

```csharp
                Cards = layout.Cards.Select(c => new CardFile
                {
                    Role = c.Role,
                    MessageName = c.MessageName,
                    SignalName = c.SignalName,
                    OriginalMessageId = c.OriginalMessageId,
                    ControlKind = c.ControlKind?.ToString(),
                }).ToList(),
```

- [ ] **Step 5: 跑测试确认通过**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchPanelStoreTests"
```
Expected: 全部 PASS。

- [ ] **Step 6: 跑 bench 全量确认无回归**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~Bench"
```
Expected: 全部 PASS。

- [ ] **Step 7: 提交**

```bash
git add src/PeakCan.Host.App/Models/Bench/BenchPanelLayout.cs \
        src/PeakCan.Host.App/Services/Bench/BenchPanelStore.cs \
        tests/PeakCan.Host.App.Tests/Services/Bench/BenchPanelStoreTests.cs
git commit -m "feat(bench): persist per-card control kind with schema v2"
```

---

## Task 4: 卡片 VM 增加形态、显示状态与趋势缓冲

**Files:**
- Create: `src/PeakCan.Host.App/Models/Bench/BenchDisplayState.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/Bench/BenchCardViewModel.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchCardViewModelTests.cs`（扩展）

**Interfaces:**
- Consumes: Task 1 的 `ResolveForCard`/`HasUsableRange`/`IsCompatible`；Task 2 的 `BenchTrendBuffer`
- Produces（`BenchCardViewModel` 新成员）：
  - `BenchControlKind? UserControlKind { get; set; }` —— 可写，setter 触发 `ControlKindChanged` 事件
  - `BenchControlKind? EffectiveControlKind { get; }`
  - `BenchDisplayState DisplayState { get; }`
  - `bool CanShowGraphical { get; }`
  - `double FeedbackNumeric { get; }`
  - `BenchTrendBuffer TrendBuffer { get; }`
  - `int TrendRevision { get; }`
  - `string? RangeInvalidNote { get; }`
  - `event EventHandler? ControlKindChanged`
  - `BenchCardViewModel` 构造函数新增可选参 `BenchControlKind? userControlKind = null`

- [ ] **Step 1: 写失败的测试**

在 `tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchCardViewModelTests.cs` 内追加（保留既有用例）。**该文件已有** `private static Signal Sig(string name = "SOC", byte length = 8, double min = 0, double max = 100, double factor = 1)` 与 `using ValueType = PeakCan.HIL.Core.Dbc.ValueType;`——直接复用它，**不要**再定义 `RangeSignal`（会与 `Sig` 重复且 `Signal` 是位置记录，对象初始化器写法不编译）：

```csharp
    // 复用既有 Sig() helper，它已按位置构造 Signal。
    // 例：Sig(min: 0, max: 0) 表示量程无效；Sig() 表示 [0|100]。

    [Fact]
    public void Mon_Card_Without_User_Choice_Has_Null_Effective_Kind()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: 42.0);

        card.UserControlKind.Should().BeNull();
        card.EffectiveControlKind.Should().BeNull();
        card.CanShowGraphical.Should().BeTrue("量程有效且是监视卡");
    }

    [Fact]
    public void Mon_Card_With_Gauge_Choice_Reports_Effective_Gauge()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: 42.0,
            userControlKind: BenchControlKind.Gauge);

        card.EffectiveControlKind.Should().Be(BenchControlKind.Gauge);
    }

    [Fact]
    public void Ctrl_Card_With_Gauge_Choice_Falls_Back_And_Cannot_Show_Graphical()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Ctrl, "M", "SOC", Sig(), null, feedback: 42.0,
            userControlKind: BenchControlKind.Gauge);

        card.EffectiveControlKind.Should().Be(BenchControlKind.Numeric);
        card.CanShowGraphical.Should().BeFalse();
    }

    [Fact]
    public void CanShowGraphical_False_When_Range_Invalid_And_Note_Is_Set()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(min: 0, max: 0), null, feedback: 0,
            userControlKind: BenchControlKind.Gauge);

        card.CanShowGraphical.Should().BeFalse();
        card.RangeInvalidNote.Should().Be("量程无效，无法显示仪表");
    }

    [Theory]
    [InlineData(42.0, false, false, BenchDisplayState.Normal)]
    [InlineData(42.0, true, false, BenchDisplayState.Stale)]
    [InlineData(null, false, false, BenchDisplayState.NoData)]
    [InlineData(null, true, false, BenchDisplayState.NoData)]      // 停更但从未有值
    [InlineData(42.0, false, true, BenchDisplayState.Undecodable)]
    public void DisplayState_Follows_Four_State_Priority(
        double? feedback, bool stale, bool undecodable, BenchDisplayState expected)
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: feedback);

        card.ApplyFeedback(feedback ?? double.NaN, ageMs: 120, stale: stale);
        if (undecodable) card.MarkUndecodable();

        card.DisplayState.Should().Be(expected);
    }

    [Fact]
    public void FeedbackNumeric_Keeps_Last_Value_When_Stale()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: null);

        card.ApplyFeedback(42.5, ageMs: 100, stale: false);
        card.FeedbackNumeric.Should().Be(42.5);

        card.ApplyFeedback(42.5, ageMs: 1800, stale: true);
        card.FeedbackNumeric.Should().Be(42.5, "停更时保留最后值，与现有大号读回值一致");
        card.DisplayState.Should().Be(BenchDisplayState.Stale);
    }

    [Fact]
    public void FeedbackNumeric_Is_NaN_Without_Data()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: null);
        card.FeedbackNumeric.Should().Be(double.NaN);
    }

    [Fact]
    public void FeedbackNumeric_Is_NaN_When_Branch_Inactive()
    {
        // spec §7.1：FeedbackNumeric 从 FeedbackValue 派生。分支未激活时 FeedbackValue 为 null，
        // 直接读 _feedback 会让未激活的卡画出别的分支的值。
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: 42.0);
        card.ApplyFeedback(42.0, ageMs: 100, stale: false);

        card.SetBranchActive(false);

        card.FeedbackValue.Should().BeNull();
        card.FeedbackNumeric.Should().Be(double.NaN);
    }

    [Fact]
    public void Setting_UserControlKind_Raises_ControlKindChanged()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: 1.0);
        var raised = 0;
        card.ControlKindChanged += (_, _) => raised++;

        card.UserControlKind = BenchControlKind.Bar;

        raised.Should().Be(1);
        card.EffectiveControlKind.Should().Be(BenchControlKind.Bar);
    }

    [Fact]
    public void TrendBuffer_Is_Created_Once_And_Revision_Tracks_Appends()
    {
        var card = new BenchCardViewModel(
            BenchCardRole.Mon, "M", "SOC", Sig(), null, feedback: null);
        var buffer = card.TrendBuffer;
        var revisionBefore = card.TrendRevision;

        buffer.Append(1000, 1.0, true);

        card.TrendBuffer.Should().BeSameAs(buffer, "缓冲引用恒定，不逐拍更换");
        card.TrendRevision.Should().BeGreaterThan(revisionBefore);
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchCardViewModelTests"
```
Expected: 编译失败（`UserControlKind`/`DisplayState` 等未定义）。

- [ ] **Step 3: 新建显示状态枚举**

创建 `src/PeakCan.Host.App/Models/Bench/BenchDisplayState.cs`：

```csharp
namespace PeakCan.Host.App.Models.Bench;

/// <summary>
/// 卡片值区显示状态。判定自上而下短路，四态互斥且穷尽（spec §4.4）：
/// <list type="number">
/// <item>不可解码：显示「—」，不保留旧值；</item>
/// <item>从未有值：空轨道 + 「—」；</item>
/// <item>停更有历史值：冻结并灰显最后有效状态 + 「X.Xs 前未收到」；</item>
/// <item>正常：正常色。</item>
/// </list>
/// 由 VM 算好后传给控件，控件不自行解释 <c>IsStale</c> 之类的布尔组合。
/// </summary>
public enum BenchDisplayState
{
    Normal,
    Stale,
    NoData,
    Undecodable,
}
```

- [ ] **Step 4: 改卡片 VM**

在 `src/PeakCan.Host.App/ViewModels/Bench/BenchCardViewModel.cs`：

1. 构造函数签名末尾加参数，并在 `ControlKind = ResolveControlKind(signal, tables);` 之后补上新成员初始化：

```csharp
    public BenchCardViewModel(
        BenchCardRole role, string messageName, string signalName, Signal? signal,
        IReadOnlyDictionary<string, ValueTable>? tables, double? feedback,
        BenchControlKind? userControlKind = null)
    {
        // ……（原有初始化不动）
        _userControlKind = userControlKind;
        // ……（原有 ControlKind / _value 等初始化不动）
        // 在构造末尾、RebuildFeedbackText() 之前插入：
        TrendBuffer = new BenchTrendBuffer();
        RefreshEffectiveControlKind();
        RebuildFeedbackText();
    }
```

2. 在 `public BenchCardRole Role { get; }` 附近新增成员：

```csharp
    private BenchControlKind? _userControlKind;
    private BenchControlKind? _effectiveControlKind;
    private bool _canShowGraphical;
    private string? _rangeInvalidNote;

    /// <summary>用户选择的形态（布局持久化用）。null = 未选择，按 DBC 推导。</summary>
    public BenchControlKind? UserControlKind
    {
        get => _userControlKind;
        set
        {
            if (_userControlKind == value) return;
            _userControlKind = value;
            RefreshEffectiveControlKind();
            OnPropertyChanged();
            ControlKindChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>生效形态。null = 不渲染图形控件，用大号读回值。</summary>
    public BenchControlKind? EffectiveControlKind => _effectiveControlKind;

    /// <summary>监视卡且量程有效、未失配时，可以渲染图形控件。</summary>
    public bool CanShowGraphical => _canShowGraphical;

    /// <summary>量程无效时的说明（仅监视卡）。不复用 <see cref="SendableReason"/>——它在监视卡上被 XAML 隐藏。</summary>
    public string? RangeInvalidNote => _rangeInvalidNote;

    /// <summary>用户改形态或 DBC 重载导致生效形态变化时触发（视图据此重绘与落盘）。</summary>
    public event EventHandler? ControlKindChanged;

    /// <summary>趋势曲线缓冲。引用恒定；视图绑 <see cref="TrendRevision"/> 触发重绘。</summary>
    public BenchTrendBuffer TrendBuffer { get; }

    /// <summary>缓冲版本透传，供控件判断是否需要重绘。</summary>
    public int TrendRevision => TrendBuffer.Revision;

    /// <summary>
    /// 当前反馈数值形式；无值 <c>NaN</c>。停更时保留最后值。
    /// <para>
    /// <b>必须从 <see cref="FeedbackValue"/> 派生</b>（spec §7.1）：它在分支未激活时返回 null，
    /// 直接读 <c>_feedback</c> 会让未激活分支的卡显示别的分支的值。
    /// </para>
    /// </summary>
    public double FeedbackNumeric => FeedbackValue ?? double.NaN;

    /// <summary>
    /// 显示状态，按 spec §4.4 优先级判定。控件只认这个枚举，不自行解释布尔组合。
    /// </summary>
    public BenchDisplayState DisplayState
    {
        get
        {
            if (_feedbackUndecodable) return BenchDisplayState.Undecodable;
            if (_feedback is null || double.IsNaN(_feedback.Value)) return BenchDisplayState.NoData;
            return _feedbackStale ? BenchDisplayState.Stale : BenchDisplayState.Normal;
        }
    }

    /// <summary>
    /// 重算生效形态与可渲染性。构造、<see cref="UserControlKind"/> 变化、
    /// <see cref="Rebind"/> 都要调用——漏掉 Rebind 会导致 DBC 重载后形态不更新。
    /// </summary>
    private void RefreshEffectiveControlKind()
    {
        var previous = _effectiveControlKind;
        var previousGraphical = _canShowGraphical;

        var signal = Signal;
        _canShowGraphical = Role == BenchCardRole.Mon
            && !_isMismatched
            && BenchControlKindResolver.HasUsableRange(signal);

        _effectiveControlKind = BenchControlKindResolver.ResolveForCard(
            Role, signal, _tables, _userControlKind);

        _rangeInvalidNote = Role == BenchCardRole.Mon
            && signal is not null
            && !_isMismatched
            && !BenchControlKindResolver.HasUsableRange(signal)
                ? "量程无效，无法显示仪表"
                : null;

        if (previous != _effectiveControlKind)
            OnPropertyChanged(nameof(EffectiveControlKind));
        if (previousGraphical != _canShowGraphical)
            OnPropertyChanged(nameof(CanShowGraphical));
        OnPropertyChanged(nameof(RangeInvalidNote));
    }
```

3. 在 `Rebind` 方法内、`OnPropertyChanged(nameof(BranchTag));` 之后补一行（**失配路径也要重算**，因此放在 `if (signal is not null)` 之外、`_isMismatched` 更新之后）：

```csharp
            RefreshEffectiveControlKind();
```

若 `Rebind` 里 `_isMismatched` 的更新在更后面，把这一行移到 `_isMismatched` 赋值之后。

4. 在 `RebuildFeedbackText()` 末尾（`FeedbackText = ...` 之后）补通知：

```csharp
        OnPropertyChanged(nameof(DisplayState));
        OnPropertyChanged(nameof(FeedbackNumeric));
        OnPropertyChanged(nameof(TrendRevision));
```

5. 在 `MarkUndecodable()` 与 `MarkStale()` 末尾同样补 `OnPropertyChanged(nameof(DisplayState));` 与 `OnPropertyChanged(nameof(FeedbackNumeric));`。

- [ ] **Step 5: 跑测试确认通过**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchCardViewModelTests"
```
Expected: 全部 PASS。

- [ ] **Step 6: 跑 bench 全量确认无回归**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~Bench"
```
Expected: 全部 PASS。

- [ ] **Step 7: 提交**

```bash
git add src/PeakCan.Host.App/Models/Bench/BenchDisplayState.cs \
        src/PeakCan.Host.App/ViewModels/Bench/BenchCardViewModel.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchCardViewModelTests.cs
git commit -m "feat(bench): expose effective control kind and display state on cards"
```

---

## Task 5: 表盘控件 BenchGauge

**Files:**
- Create: `src/PeakCan.Host.App/Controls/Bench/BenchPlotGeometry.cs`
- Create: `src/PeakCan.Host.App/Controls/Bench/BenchGauge.cs`
- Test: `tests/PeakCan.Host.App.Tests/Controls/Bench/BenchGaugeTests.cs`（新建）

**Interfaces:**
- Consumes: Task 4 的 `BenchDisplayState`
- Produces:
  - `static class BenchPlotGeometry`：`AngleFor(double value, double min, double max)` → 角度（度，180 = 左端，0 = 右端）；`PointOnArc(Point center, double radius, double angleDegrees)` → `Point`
  - `sealed class BenchGauge : FrameworkElement`，DP：`Value`(double)、`Minimum`(double)、`Maximum`(double)、`DisplayState`(BenchDisplayState)、`AxisBrush`、`GridBrush`、`TextBrush`、`FontSize`(double)
  - `internal int RenderCount { get; }`

- [ ] **Step 1: 写失败的测试**

创建 `tests/PeakCan.Host.App.Tests/Controls/Bench/BenchGaugeTests.cs`：

```csharp
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Controls.Bench;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Tests.Collections;

namespace PeakCan.Host.App.Tests.Controls.Bench;

[Collection(WpfAppTestCollection.Name)]
public class BenchGaugeTests
{
    private static void RunSta(Action body)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                LeakedApplicationReset.CleanupLeakedApplication();
                _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                body();
            }
            catch (Exception ex) { caught = ex; }
            finally
            {
                try { Application.Current?.Shutdown(); } catch { }
                LeakedApplicationReset.CleanupLeakedApplication();
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
        if (caught is not null) throw caught;
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Render,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static (Window Window, BenchGauge Gauge) Host(BenchGauge gauge)
    {
        var window = new Window
        {
            Content = gauge, Width = 200, Height = 100,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false,
            Left = -2000, Top = -2000,
        };
        window.Show();
        gauge.UpdateLayout();
        return (window, gauge);
    }

    [Fact]
    public void Value_Change_Triggers_Rerender()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge { Width = 188, Height = 64, Minimum = 0, Maximum = 100, Value = 10 };
            var (window, _) = Host(gauge);
            Pump();
            var before = gauge.RenderCount;

            gauge.Value = 60;
            Pump();

            gauge.RenderCount.Should().BeGreaterThan(before);
            window.Close();
        });
    }

    [Fact]
    public void Invalid_Range_Renders_Nothing()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge { Width = 188, Height = 64, Minimum = 0, Maximum = 0, Value = 5 };
            var (window, _) = Host(gauge);
            Pump();

            gauge.RenderCount.Should().Be(0, "量程无效时不绘制任何图形");
            window.Close();
        });
    }

    [Fact]
    public void Mouse_Input_Does_Not_Change_Value()
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge { Width = 188, Height = 64, Minimum = 0, Maximum = 100, Value = 25 };
            var (window, _) = Host(gauge);
            Pump();

            gauge.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
            gauge.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0)
            { RoutedEvent = UIElement.MouseMoveEvent });
            Pump();

            gauge.Value.Should().Be(25, "表盘是只读的，拖拽不得改值");
            window.Close();
        });
    }

    [Theory]
    [InlineData(BenchDisplayState.Normal)]
    [InlineData(BenchDisplayState.Stale)]
    [InlineData(BenchDisplayState.NoData)]
    [InlineData(BenchDisplayState.Undecodable)]
    public void All_Four_Display_States_Render_Without_Throwing(BenchDisplayState state)
    {
        RunSta(() =>
        {
            var gauge = new BenchGauge
            {
                Width = 188, Height = 64, Minimum = 0, Maximum = 100,
                Value = state == BenchDisplayState.NoData ? double.NaN : 42.5,
                DisplayState = state,
            };
            var (window, _) = Host(gauge);
            Pump();

            gauge.RenderCount.Should().BeGreaterThan(0);
            window.Close();
        });
    }

    [Fact]
    public void AngleFor_Maps_Endpoints_And_Midpoint()
    {
        BenchPlotGeometry.AngleFor(0, 0, 100).Should().Be(180);
        BenchPlotGeometry.AngleFor(100, 0, 100).Should().Be(0);
        BenchPlotGeometry.AngleFor(50, 0, 100).Should().Be(90);
    }

    [Fact]
    public void AngleFor_Clamps_Out_Of_Range_Values()
    {
        BenchPlotGeometry.AngleFor(-50, 0, 100).Should().Be(180);
        BenchPlotGeometry.AngleFor(150, 0, 100).Should().Be(0);
    }

    [Fact]
    public void PointOnArc_Left_End_Is_Left_Of_Center()
    {
        var center = new Point(100, 64);
        var point = BenchPlotGeometry.PointOnArc(center, 64, 180);

        point.X.Should().BeApproximately(36, 0.001);
        point.Y.Should().BeApproximately(64, 0.001);
    }

    [Fact]
    public void PointOnArc_Top_Is_Above_Center()
    {
        var center = new Point(100, 64);
        var point = BenchPlotGeometry.PointOnArc(center, 64, 90);

        point.X.Should().BeApproximately(100, 0.001);
        point.Y.Should().BeApproximately(0, 0.001, "Y 轴向下，半圆顶端在 center.Y - radius");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchGaugeTests"
```
Expected: 编译失败，`BenchGauge`/`BenchPlotGeometry` 未定义。

- [ ] **Step 3: 实现几何工具**

创建 `src/PeakCan.Host.App/Controls/Bench/BenchPlotGeometry.cs`：

```csharp
using System.Windows;

namespace PeakCan.Host.App.Controls.Bench;

/// <summary>
/// 三个仪表控件共用的坐标换算。纯静态数学，无 WPF 依赖（除 Point）。
/// 角度约定：0° = 右侧（3 点钟），180° = 左侧（9 点钟），逆时针为正。
/// WPF 的 Y 轴向下，因此 <see cref="PointOnArc"/> 用减号。
/// </summary>
public static class BenchPlotGeometry
{
    /// <summary>把值映射到半圆角度：最小值 → 180°，最大值 → 0°。超范围夹取。</summary>
    public static double AngleFor(double value, double min, double max)
    {
        if (!(max > min)) return 180;
        var fraction = (value - min) / (max - min);
        fraction = Math.Clamp(fraction, 0, 1);
        return 180 - fraction * 180;
    }

    /// <summary>半圆上指定角度的点。</summary>
    public static Point PointOnArc(Point center, double radius, double angleDegrees)
    {
        var radians = angleDegrees * Math.PI / 180.0;
        return new Point(
            center.X + radius * Math.Cos(radians),
            center.Y - radius * Math.Sin(radians));
    }
}
```

- [ ] **Step 4: 实现控件**

创建 `src/PeakCan.Host.App/Controls/Bench/BenchGauge.cs`：

```csharp
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using PeakCan.Host.App.Models.Bench;

namespace PeakCan.Host.App.Controls.Bench;

/// <summary>
/// 半圆表盘。只读：不处理任何鼠标手势，拖拽不会改值（spec §4.2）。
/// 图形下方的大号读数与时延行由卡片模板负责，不在本控件内。
/// 控件不自带定时器，靠 DP 失效重绘。
/// </summary>
public sealed class BenchGauge : FrameworkElement
{
    private const int TickCount = 6;
    private const double TickLength = 6;

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(BenchGauge),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(BenchGauge),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(BenchGauge),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DisplayStateProperty = DependencyProperty.Register(
        nameof(DisplayState), typeof(BenchDisplayState), typeof(BenchGauge),
        new FrameworkPropertyMetadata(BenchDisplayState.NoData,
            FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AxisBrushProperty = DependencyProperty.Register(
        nameof(AxisBrush), typeof(Brush), typeof(BenchGauge),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        nameof(GridBrush), typeof(Brush), typeof(BenchGauge),
        new FrameworkPropertyMetadata(Brushes.DarkGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize), typeof(double), typeof(BenchGauge),
        new FrameworkPropertyMetadata(9.0, FrameworkPropertyMetadataOptions.AffectsRender));

    // 指针与停更弧色也必须是 DP：Global Constraints 要求颜色一律走 Themes/Colors.xaml 令牌。
    public static readonly DependencyProperty NeedleBrushProperty = DependencyProperty.Register(
        nameof(NeedleBrush), typeof(Brush), typeof(BenchGauge),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StaleArcBrushProperty = DependencyProperty.Register(
        nameof(StaleArcBrush), typeof(Brush), typeof(BenchGauge),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StaleNeedleBrushProperty = DependencyProperty.Register(
        nameof(StaleNeedleBrush), typeof(Brush), typeof(BenchGauge),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush NeedleBrush
    {
        get => (Brush)GetValue(NeedleBrushProperty);
        set => SetValue(NeedleBrushProperty, value);
    }

    public Brush StaleArcBrush
    {
        get => (Brush)GetValue(StaleArcBrushProperty);
        set => SetValue(StaleArcBrushProperty, value);
    }

    public Brush StaleNeedleBrush
    {
        get => (Brush)GetValue(StaleNeedleBrushProperty);
        set => SetValue(StaleNeedleBrushProperty, value);
    }

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double Minimum
    {
        get => (double)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public BenchDisplayState DisplayState
    {
        get => (BenchDisplayState)GetValue(DisplayStateProperty);
        set => SetValue(DisplayStateProperty, value);
    }

    public Brush AxisBrush
    {
        get => (Brush)GetValue(AxisBrushProperty);
        set => SetValue(AxisBrushProperty, value);
    }

    public Brush GridBrush
    {
        get => (Brush)GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    /// <summary>测试钩子：完成一次实际绘制后自增。</summary>
    internal int RenderCount { get; private set; }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (!(width > 0) || !(height > 0)) return;

        // 量程无效：不绘制任何图形（spec §3.3）。
        if (!double.IsFinite(Minimum) || !double.IsFinite(Maximum) || !(Maximum > Minimum)) return;

        // 半圆直径受宽度与高度双重约束：直径 ≤ min(可用宽, 2 × 高)。
        var available = width - 60;   // 左右各留 30px 放量程端点文字
        var diameter = Math.Min(available, height * 2);
        if (!(diameter > 0)) return;
        var radius = diameter / 2;
        var center = new Point(width / 2, height);

        var stale = DisplayState is BenchDisplayState.Stale or BenchDisplayState.NoData
                    or BenchDisplayState.Undecodable;
        // 颜色走 DP（模板绑令牌），停更/无数据用淡色区分。
        var arcBrush = stale ? StaleArcBrush : AxisBrush;

        // 1. 半圆弧（从左端扫到右端）
        var arc = new StreamGeometry();
        using (var ctx = arc.Open())
        {
            ctx.BeginFigure(BenchPlotGeometry.PointOnArc(center, radius, 180), false, false);
            ctx.ArcTo(BenchPlotGeometry.PointOnArc(center, radius, 0), new Size(radius, radius),
                0, false, SweepDirection.Clockwise, true, false);
        }
        arc.Freeze();
        drawingContext.DrawGeometry(null, new Pen(arcBrush, 1), arc);

        // 2. 刻度线
        for (var i = 0; i <= TickCount; i++)
        {
            var angle = 180 - i * 180.0 / TickCount;
            var outer = BenchPlotGeometry.PointOnArc(center, radius, angle);
            var inner = BenchPlotGeometry.PointOnArc(center, radius - TickLength, angle);
            drawingContext.DrawLine(new Pen(GridBrush, 1), outer, inner);
        }

        // 3. 指针：仅在有值时绘制；停更保留最后位置但转灰（spec §4.4）
        if (double.IsFinite(Value) && DisplayState != BenchDisplayState.Undecodable)
        {
            var angle = BenchPlotGeometry.AngleFor(Value, Minimum, Maximum);
            var tip = BenchPlotGeometry.PointOnArc(center, radius * 0.8, angle);
            var needleBrush = stale ? StaleNeedleBrush : NeedleBrush;
            drawingContext.DrawLine(new Pen(needleBrush, 2), center, tip);
        }

        // 4. 量程端点文字（9px，最多 30px 宽，超长压缩）
        DrawRangeLabel(drawingContext, Minimum,
            new Point(center.X - radius - 28, center.Y - 10));
        DrawRangeLabel(drawingContext, Maximum,
            new Point(center.X + radius + 2, center.Y - 10));

        RenderCount++;
    }

    private void DrawRangeLabel(DrawingContext dc, double value, Point origin)
    {
        // 0.###G 短格式：把 -1000000 压成 -1E+06，避免撑破 30px。
        var text = value.ToString("0.###G", CultureInfo.CurrentCulture);
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), FontSize,
            GridBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxTextWidth = 30,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        dc.DrawText(formatted, origin);
    }
}
```

- [ ] **Step 5: 跑测试确认通过**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchGaugeTests"
```
Expected: 全部 PASS。

- [ ] **Step 6: 提交**

```bash
git add src/PeakCan.Host.App/Controls/Bench/BenchPlotGeometry.cs \
        src/PeakCan.Host.App/Controls/Bench/BenchGauge.cs \
        tests/PeakCan.Host.App.Tests/Controls/Bench/BenchGaugeTests.cs
git commit -m "feat(bench): add read-only gauge control"
```

---

## Task 6: 填充条控件 BenchBar

**Files:**
- Create: `src/PeakCan.Host.App/Controls/Bench/BenchBar.cs`
- Test: `tests/PeakCan.Host.App.Tests/Controls/Bench/BenchBarTests.cs`（新建）

**Interfaces:**
- Consumes: Task 5 的 `BenchPlotGeometry`；Task 4 的 `BenchDisplayState`
- Produces: `sealed class BenchBar : FrameworkElement`，DP 与 `BenchGauge` 同名同类型（`Value`/`Minimum`/`Maximum`/`DisplayState`/`AxisBrush`/`GridBrush`/`FontSize`）；`internal int RenderCount`

- [ ] **Step 1: 写失败的测试**

创建 `tests/PeakCan.Host.App.Tests/Controls/Bench/BenchBarTests.cs`（`RunSta`/`Pump`/`Host` 复制 Task 5 的写法，把类型换成 `BenchBar`）：

```csharp
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Controls.Bench;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Tests.Collections;

namespace PeakCan.Host.App.Tests.Controls.Bench;

[Collection(WpfAppTestCollection.Name)]
public class BenchBarTests
{
    private static void RunSta(Action body)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                LeakedApplicationReset.CleanupLeakedApplication();
                _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                body();
            }
            catch (Exception ex) { caught = ex; }
            finally
            {
                try { Application.Current?.Shutdown(); } catch { }
                LeakedApplicationReset.CleanupLeakedApplication();
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
        if (caught is not null) throw caught;
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Render,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static (Window Window, BenchBar Bar) Host(BenchBar bar)
    {
        var window = new Window
        {
            Content = bar, Width = 200, Height = 60,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false,
            Left = -2000, Top = -2000,
        };
        window.Show();
        bar.UpdateLayout();
        return (window, bar);
    }

    [Fact]
    public void Value_Change_Triggers_Rerender()
    {
        RunSta(() =>
        {
            var bar = new BenchBar { Width = 188, Height = 28, Minimum = 0, Maximum = 100, Value = 10 };
            var (window, _) = Host(bar);
            Pump();
            var before = bar.RenderCount;

            bar.Value = 60;
            Pump();

            bar.RenderCount.Should().BeGreaterThan(before);
            window.Close();
        });
    }

    [Fact]
    public void Invalid_Range_Renders_Nothing()
    {
        RunSta(() =>
        {
            var bar = new BenchBar { Width = 188, Height = 28, Minimum = 5, Maximum = 5, Value = 5 };
            var (window, _) = Host(bar);
            Pump();

            bar.RenderCount.Should().Be(0);
            window.Close();
        });
    }

    [Fact]
    public void Mouse_Input_Does_Not_Change_Value()
    {
        RunSta(() =>
        {
            var bar = new BenchBar { Width = 188, Height = 28, Minimum = 0, Maximum = 100, Value = 25 };
            var (window, _) = Host(bar);
            Pump();

            bar.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
            bar.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0)
            { RoutedEvent = UIElement.MouseMoveEvent });
            Pump();

            bar.Value.Should().Be(25);
            window.Close();
        });
    }

    [Fact]
    public void Stale_State_Keeps_Fill_Length()
    {
        RunSta(() =>
        {
            var bar = new BenchBar
            {
                Width = 188, Height = 28, Minimum = 0, Maximum = 100,
                Value = 42.5, DisplayState = BenchDisplayState.Stale,
            };
            var (window, _) = Host(bar);
            Pump();

            bar.RenderCount.Should().BeGreaterThan(0, "停更仍要画填充条（转灰），不是空白");
            window.Close();
        });
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchBarTests"
```
Expected: 编译失败，`BenchBar` 未定义。

- [ ] **Step 3: 实现**

创建 `src/PeakCan.Host.App/Controls/Bench/BenchBar.cs`：

```csharp
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using PeakCan.Host.App.Models.Bench;

namespace PeakCan.Host.App.Controls.Bench;

/// <summary>
/// 水平填充条。只读：不处理任何鼠标手势（spec §4.2）。
/// 图形下方的大号读数与时延行由卡片模板负责。
/// </summary>
public sealed class BenchBar : FrameworkElement
{
    private const double TrackHeight = 8;
    private const double LabelHeight = 12;

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(BenchBar),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(BenchBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(BenchBar),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DisplayStateProperty = DependencyProperty.Register(
        nameof(DisplayState), typeof(BenchDisplayState), typeof(BenchBar),
        new FrameworkPropertyMetadata(BenchDisplayState.NoData,
            FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AxisBrushProperty = DependencyProperty.Register(
        nameof(AxisBrush), typeof(Brush), typeof(BenchBar),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        nameof(GridBrush), typeof(Brush), typeof(BenchBar),
        new FrameworkPropertyMetadata(Brushes.DarkGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize), typeof(double), typeof(BenchBar),
        new FrameworkPropertyMetadata(9.0, FrameworkPropertyMetadataOptions.AffectsRender));

    // 填充色也必须是 DP：Global Constraints 要求颜色一律走 Themes/Colors.xaml 令牌。
    public static readonly DependencyProperty FillBrushProperty = DependencyProperty.Register(
        nameof(FillBrush), typeof(Brush), typeof(BenchBar),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StaleFillBrushProperty = DependencyProperty.Register(
        nameof(StaleFillBrush), typeof(Brush), typeof(BenchBar),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush FillBrush
    {
        get => (Brush)GetValue(FillBrushProperty);
        set => SetValue(FillBrushProperty, value);
    }

    public Brush StaleFillBrush
    {
        get => (Brush)GetValue(StaleFillBrushProperty);
        set => SetValue(StaleFillBrushProperty, value);
    }

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double Minimum
    {
        get => (double)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public BenchDisplayState DisplayState
    {
        get => (BenchDisplayState)GetValue(DisplayStateProperty);
        set => SetValue(DisplayStateProperty, value);
    }

    public Brush AxisBrush
    {
        get => (Brush)GetValue(AxisBrushProperty);
        set => SetValue(AxisBrushProperty, value);
    }

    public Brush GridBrush
    {
        get => (Brush)GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public double FontSize
    {
        get => (double)GetValue(FontSizeProperty);
        set => SetValue(FontSizeProperty, value);
    }

    internal int RenderCount { get; private set; }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (!(width > 0) || !(height > 0)) return;
        if (!double.IsFinite(Minimum) || !double.IsFinite(Maximum) || !(Maximum > Minimum)) return;

        var trackTop = height - LabelHeight - TrackHeight;
        if (trackTop < 0) trackTop = 0;
        var track = new Rect(0, trackTop, width, TrackHeight);

        // 轨道底色
        drawingContext.DrawRoundedRectangle(GridBrush, null, track, TrackHeight / 2, TrackHeight / 2);

        var stale = DisplayState is BenchDisplayState.Stale or BenchDisplayState.NoData
                    or BenchDisplayState.Undecodable;

        // 填充：有值时按比例；停更保留最后长度但转灰（spec §4.4）
        if (double.IsFinite(Value) && DisplayState != BenchDisplayState.Undecodable)
        {
            var fraction = Math.Clamp((Value - Minimum) / (Maximum - Minimum), 0, 1);
            var fillWidth = width * fraction;
            if (fillWidth > 0)
            {
                var fill = new Rect(0, trackTop, fillWidth, TrackHeight);
                // 颜色走 DP（模板绑令牌），停更用淡色区分。
                var brush = stale ? StaleFillBrush : FillBrush;
                drawingContext.DrawRoundedRectangle(brush, null, fill,
                    TrackHeight / 2, TrackHeight / 2);
            }
        }

        // 两端刻度标签
        DrawLabel(drawingContext, Minimum, new Point(0, height - LabelHeight), width);
        DrawLabel(drawingContext, Maximum, new Point(0, height - LabelHeight), width);

        RenderCount++;
    }

    private void DrawLabel(DrawingContext dc, double value, Point origin, double width)
    {
        var text = value.ToString("0.###G", CultureInfo.CurrentCulture);
        var formatted = new FormattedText(text, CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), FontSize,
            GridBrush, VisualTreeHelper.GetDpi(this).PixelsPerDip)
        {
            MaxTextWidth = width / 2,
            MaxLineCount = 1,
            Trimming = TextTrimming.CharacterEllipsis,
        };
        // 最小值靠左，最大值靠右
        var x = value == Minimum ? origin.X : origin.X + width - formatted.Width;
        dc.DrawText(formatted, new Point(x, origin.Y));
    }
}
```

- [ ] **Step 4: 跑测试确认通过**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchBarTests"
```
Expected: 全部 PASS。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Controls/Bench/BenchBar.cs \
        tests/PeakCan.Host.App.Tests/Controls/Bench/BenchBarTests.cs
git commit -m "feat(bench): add read-only bar control"
```

---

## Task 7: 趋势曲线控件 BenchTrendPlot

**Files:**
- Create: `src/PeakCan.Host.App/Controls/Bench/BenchTrendPlot.cs`
- Test: `tests/PeakCan.Host.App.Tests/Controls/Bench/BenchTrendPlotTests.cs`（新建）

**Interfaces:**
- Consumes: Task 2 的 `BenchTrendBuffer`/`BenchTrendSample`；Task 4 的 `BenchDisplayState`
- Produces: `sealed class BenchTrendPlot : FrameworkElement`，DP：`Buffer`(`BenchTrendBuffer`)、`Revision`(int)、`WindowMs`(long，默认 30000)、`Minimum`/`Maximum`(double)、`DisplayState`、`AxisBrush`/`GridBrush`/`LineBrush`/`StaleLineBrush`/`FontSize`；`internal int RenderCount`

- [ ] **Step 1: 写失败的测试**

创建 `tests/PeakCan.Host.App.Tests/Controls/Bench/BenchTrendPlotTests.cs`：

```csharp
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Controls.Bench;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Tests.Collections;

namespace PeakCan.Host.App.Tests.Controls.Bench;

[Collection(WpfAppTestCollection.Name)]
public class BenchTrendPlotTests
{
    private static void RunSta(Action body)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                LeakedApplicationReset.CleanupLeakedApplication();
                _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                body();
            }
            catch (Exception ex) { caught = ex; }
            finally
            {
                try { Application.Current?.Shutdown(); } catch { }
                LeakedApplicationReset.CleanupLeakedApplication();
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
        if (caught is not null) throw caught;
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Render,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static (Window Window, BenchTrendPlot Plot) Host(BenchTrendPlot plot)
    {
        var window = new Window
        {
            Content = plot, Width = 200, Height = 80,
            WindowStyle = WindowStyle.None, ShowInTaskbar = false,
            Left = -2000, Top = -2000,
        };
        window.Show();
        plot.UpdateLayout();
        return (window, plot);
    }

    [Fact]
    public void Revision_Change_Triggers_Rerender()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Buffer = buffer,
                Minimum = 0, Maximum = 100, Revision = buffer.Revision,
            };
            var (window, _) = Host(plot);
            Pump();
            var before = plot.RenderCount;

            buffer.Append(1000, 50, true);
            plot.Revision = buffer.Revision;
            Pump();

            plot.RenderCount.Should().BeGreaterThan(before);
            window.Close();
        });
    }

    [Fact]
    public void Buffer_Reference_Stays_Stable_Across_Updates()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            var plot = new BenchTrendPlot { Width = 188, Height = 56, Buffer = buffer };
            var (window, _) = Host(plot);

            var reference = plot.Buffer;
            buffer.Append(1000, 1, true);
            plot.Revision = buffer.Revision;
            Pump();

            plot.Buffer.Should().BeSameAs(reference, "引用恒定，不逐拍更换");
            window.Close();
        });
    }

    [Fact]
    public void Empty_Buffer_Renders_Without_Throwing()
    {
        RunSta(() =>
        {
            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56,
                Buffer = new BenchTrendBuffer(64),
                Minimum = 0, Maximum = 100,
            };
            var (window, _) = Host(plot);
            Pump();

            plot.RenderCount.Should().BeGreaterThan(0);
            window.Close();
        });
    }

    [Fact]
    public void Gap_Samples_Break_The_Line()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            // 有效 → 缺口 → 有效：必须断成两段，不能连成一条
            buffer.Append(1000, 10, true);
            buffer.Append(1033, 20, true);
            buffer.Append(1066, double.NaN, false);
            buffer.Append(1099, 40, true);
            buffer.Append(1132, 50, true);

            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Buffer = buffer,
                Minimum = 0, Maximum = 100, Revision = buffer.Revision,
            };
            var (window, _) = Host(plot);
            Pump();

            plot.LastSegmentCount.Should().Be(2, "缺口把折线断成两段");
            window.Close();
        });
    }

    [Fact]
    public void Contiguous_Samples_Form_One_Segment()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            buffer.Append(1000, 10, true);
            buffer.Append(1033, 20, true);
            buffer.Append(1066, 30, true);

            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Buffer = buffer,
                Minimum = 0, Maximum = 100, Revision = buffer.Revision,
            };
            var (window, _) = Host(plot);
            Pump();

            plot.LastSegmentCount.Should().Be(1);
            window.Close();
        });
    }

    [Fact]
    public void Mouse_Input_Does_Not_Modify_Buffer()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            buffer.Append(1000, 10, true);
            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Buffer = buffer,
                Minimum = 0, Maximum = 100, Revision = buffer.Revision,
            };
            var (window, _) = Host(plot);
            Pump();
            var countBefore = buffer.Count;

            plot.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            { RoutedEvent = UIElement.MouseLeftButtonDownEvent });
            plot.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0)
            { RoutedEvent = UIElement.MouseMoveEvent });
            Pump();

            buffer.Count.Should().Be(countBefore, "趋势是只读的");
            window.Close();
        });
    }

    [Fact]
    public void Samples_Older_Than_Window_Are_Not_Drawn()
    {
        RunSta(() =>
        {
            var buffer = new BenchTrendBuffer(64);
            buffer.Append(0, 10, true);            // 远古样本
            buffer.Append(100_000, 20, true);
            buffer.Append(100_033, 30, true);

            var plot = new BenchTrendPlot
            {
                Width = 188, Height = 56, Buffer = buffer,
                Minimum = 0, Maximum = 100, Revision = buffer.Revision,
                WindowMs = 30_000,
            };
            var (window, _) = Host(plot);
            Pump();

            // 以最新样本为右端，只画最近 30s 内的两个点 → 一段
            plot.LastSegmentCount.Should().Be(1);
            plot.LastPointCount.Should().Be(2, "远古样本被时间窗过滤");
            window.Close();
        });
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchTrendPlotTests"
```
Expected: 编译失败，`BenchTrendPlot` 未定义。

- [ ] **Step 3: 实现**

创建 `src/PeakCan.Host.App/Controls/Bench/BenchTrendPlot.cs`：

```csharp
using System.Windows;
using System.Windows.Media;
using PeakCan.Host.App.Models.Bench;

namespace PeakCan.Host.App.Controls.Bench;

/// <summary>
/// 迷你趋势折线。只读：不处理任何鼠标手势（spec §4.2）。
/// <para>
/// <b>零逐拍分配</b>：<see cref="Buffer"/> 是引用类型且引用恒定；控件在 OnRender 内
/// <c>CopyTo</c> 到自有复用数组，VM 只推进 <see cref="Revision"/> 触发失效。
/// 禁止改成每拍从 VM 拿新列表。
/// </para>
/// <para>
/// <b>缺口不连线</b>：<c>HasValue == false</c> 的样本处折线断开，绝不插值补点。
/// </para>
/// </summary>
public sealed class BenchTrendPlot : FrameworkElement
{
    private BenchTrendSample[] _reused = new BenchTrendSample[256];

    public static readonly DependencyProperty BufferProperty = DependencyProperty.Register(
        nameof(Buffer), typeof(BenchTrendBuffer), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RevisionProperty = DependencyProperty.Register(
        nameof(Revision), typeof(int), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty WindowMsProperty = DependencyProperty.Register(
        nameof(WindowMs), typeof(long), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(30_000L, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(double), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(double), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(100.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty DisplayStateProperty = DependencyProperty.Register(
        nameof(DisplayState), typeof(BenchDisplayState), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(BenchDisplayState.NoData,
            FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty AxisBrushProperty = DependencyProperty.Register(
        nameof(AxisBrush), typeof(Brush), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(Brushes.Gray, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GridBrushProperty = DependencyProperty.Register(
        nameof(GridBrush), typeof(Brush), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(Brushes.DarkGray, FrameworkPropertyMetadataOptions.AffectsRender));

    // 折线颜色必须是 DP：Global Constraints 要求颜色一律走 Themes/Colors.xaml 令牌，
    // 控件内硬编码 Brushes.SteelBlue 会让主题切换失效。默认值仅作无资源环境兜底。
    public static readonly DependencyProperty LineBrushProperty = DependencyProperty.Register(
        nameof(LineBrush), typeof(Brush), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(Brushes.SteelBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StaleLineBrushProperty = DependencyProperty.Register(
        nameof(StaleLineBrush), typeof(Brush), typeof(BenchTrendPlot),
        new FrameworkPropertyMetadata(Brushes.LightGray, FrameworkPropertyMetadataOptions.AffectsRender));

    public BenchTrendBuffer? Buffer
    {
        get => (BenchTrendBuffer?)GetValue(BufferProperty);
        set => SetValue(BufferProperty, value);
    }

    public int Revision
    {
        get => (int)GetValue(RevisionProperty);
        set => SetValue(RevisionProperty, value);
    }

    public long WindowMs
    {
        get => (long)GetValue(WindowMsProperty);
        set => SetValue(WindowMsProperty, value);
    }

    public double Minimum
    {
        get => (double)GetValue(MinimumProperty);
        set => SetValue(MinimumProperty, value);
    }

    public double Maximum
    {
        get => (double)GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public BenchDisplayState DisplayState
    {
        get => (BenchDisplayState)GetValue(DisplayStateProperty);
        set => SetValue(DisplayStateProperty, value);
    }

    public Brush AxisBrush
    {
        get => (Brush)GetValue(AxisBrushProperty);
        set => SetValue(AxisBrushProperty, value);
    }

    public Brush GridBrush
    {
        get => (Brush)GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public Brush LineBrush
    {
        get => (Brush)GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    public Brush StaleLineBrush
    {
        get => (Brush)GetValue(StaleLineBrushProperty);
        set => SetValue(StaleLineBrushProperty, value);
    }

    internal int RenderCount { get; private set; }

    /// <summary>测试钩子：最近一次绘制产生的折线段数。</summary>
    internal int LastSegmentCount { get; private set; }

    /// <summary>测试钩子：最近一次绘制实际画出的点数。</summary>
    internal int LastPointCount { get; private set; }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (!(width > 0) || !(height > 0)) return;
        if (!double.IsFinite(Minimum) || !double.IsFinite(Maximum) || !(Maximum > Minimum)) return;

        LastSegmentCount = 0;
        LastPointCount = 0;

        // 量程上下限虚线
        var rangePen = new Pen(GridBrush, 1) { DashStyle = DashStyles.Dot };
        drawingContext.DrawLine(rangePen, new Point(0, 0), new Point(width, 0));
        drawingContext.DrawLine(rangePen, new Point(0, height), new Point(width, height));

        var buffer = Buffer;
        if (buffer is null || buffer.Count == 0)
        {
            RenderCount++;
            return;
        }

        if (_reused.Length < buffer.Count)
            _reused = new BenchTrendSample[buffer.Count];
        var span = _reused.AsSpan(0, buffer.Count);
        buffer.CopyTo(span);

        // 时间窗：以最新样本为右端，向前 WindowMs
        var latest = span[^1].TimestampMs;
        var windowStart = latest - WindowMs;
        var windowSpan = (double)WindowMs;
        if (!(windowSpan > 0)) windowSpan = 1;

        // 颜色走 DP（模板绑令牌），停更/不可解码用淡色以区别于正常曲线。
        var stale = DisplayState is BenchDisplayState.Stale or BenchDisplayState.Undecodable;
        var pen = new Pen(stale ? StaleLineBrush : LineBrush, 1.5);

        StreamGeometry? geometry = null;
        StreamGeometryContext? ctx = null;

        void FlushSegment()
        {
            if (geometry is null || ctx is null) return;
            ctx.Close();
            geometry.Freeze();
            drawingContext.DrawGeometry(null, pen, geometry);
            LastSegmentCount++;
            geometry = null;
            ctx = null;
        }

        for (var i = 0; i < span.Length; i++)
        {
            var sample = span[i];
            if (sample.TimestampMs < windowStart) continue;

            // 缺口：结束当前段，下一有效样本另起一段
            if (!sample.HasValue || !double.IsFinite(sample.Value))
            {
                FlushSegment();
                continue;
            }

            var x = (sample.TimestampMs - windowStart) / windowSpan * width;
            var fraction = Math.Clamp((sample.Value - Minimum) / (Maximum - Minimum), 0, 1);
            var y = height - fraction * height;
            var point = new Point(x, y);

            if (geometry is null)
            {
                geometry = new StreamGeometry();
                ctx = geometry.Open();
                ctx.BeginFigure(point, isFilled: false, isClosed: false);
                LastPointCount++;
            }
            else
            {
                ctx!.LineTo(point, isStroked: true, isSmoothJoin: false);
                LastPointCount++;
            }
        }

        FlushSegment();
        RenderCount++;
    }
}
```

- [ ] **Step 4: 跑测试确认通过**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchTrendPlotTests"
```
Expected: 全部 PASS。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Controls/Bench/BenchTrendPlot.cs \
        tests/PeakCan.Host.App.Tests/Controls/Bench/BenchTrendPlotTests.cs
git commit -m "feat(bench): add read-only trend plot with gap-aware rendering"
```

---

## Task 8: 卡片模板接入三个图形控件（显隐三态）

**Files:**
- Modify: `src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml`

**Interfaces:**
- Consumes: Task 4 的 `EffectiveControlKind`/`CanShowGraphical`/`DisplayState`/`FeedbackNumeric`/`TrendBuffer`/`TrendRevision`/`RangeInvalidNote`；Task 5-7 的三个控件
- Produces: 三个 `DataTemplate`（`GaugeCardBody`/`BarCardBody`/`TrendCardBody`）+ 改造后的显隐触发器

- [ ] **Step 1: 加命名空间**

在 `BenchPanelView.xaml` 根元素上，`xmlns:bench="clr-namespace:PeakCan.Host.App.Views.Bench"` 之后加：

```xml
             xmlns:benchctl="clr-namespace:PeakCan.Host.App.Controls.Bench"
```

- [ ] **Step 2: 加三个 DataTemplate**

在 `EnumCardBody` 模板之后（`<!-- ========== 单卡 ========== -->` 之前）插入：

```xml
        <DataTemplate x:Key="GaugeCardBody">
            <StackPanel>
                <benchctl:BenchGauge Width="188" Height="64"
                                     Value="{Binding FeedbackNumeric}"
                                     Minimum="{Binding Signal.Min, FallbackValue=0}"
                                     Maximum="{Binding Signal.Max, FallbackValue=1}"
                                     DisplayState="{Binding DisplayState}"
                                     AxisBrush="{StaticResource TextSecondary}"
                                     GridBrush="{StaticResource TextDisabled}"
                                     NeedleBrush="{StaticResource Accent}"
                                     StaleArcBrush="{StaticResource Border}"
                                     StaleNeedleBrush="{StaticResource TextDisabled}"
                                     FontSize="9" />
            </StackPanel>
        </DataTemplate>

        <DataTemplate x:Key="BarCardBody">
            <StackPanel>
                <benchctl:BenchBar Width="188" Height="28"
                                   Value="{Binding FeedbackNumeric}"
                                   Minimum="{Binding Signal.Min, FallbackValue=0}"
                                   Maximum="{Binding Signal.Max, FallbackValue=1}"
                                   DisplayState="{Binding DisplayState}"
                                   AxisBrush="{StaticResource TextSecondary}"
                                   GridBrush="{StaticResource TextDisabled}"
                                   FillBrush="{StaticResource Accent}"
                                   StaleFillBrush="{StaticResource TextDisabled}"
                                   FontSize="9" />
            </StackPanel>
        </DataTemplate>

        <DataTemplate x:Key="TrendCardBody">
            <StackPanel>
                <benchctl:BenchTrendPlot Width="188" Height="56"
                                         Buffer="{Binding TrendBuffer}"
                                         Revision="{Binding TrendRevision}"
                                         Minimum="{Binding Signal.Min, FallbackValue=0}"
                                         Maximum="{Binding Signal.Max, FallbackValue=1}"
                                         DisplayState="{Binding DisplayState}"
                                         AxisBrush="{StaticResource TextSecondary}"
                                         GridBrush="{StaticResource TextDisabled}"
                                         LineBrush="{StaticResource Accent}"
                                         StaleLineBrush="{StaticResource TextDisabled}" />
            </StackPanel>
        </DataTemplate>
```

- [ ] **Step 3: 大号读回值区块的条件保持不动**

**不要改**监视卡的大号读回值 `StackPanel`（约 :256-278，`<StackPanel Margin="0,4,0,0">`，`Style` 只判 `Role == Mon`）。

**理由（spec 内部矛盾的就地裁决）**：spec §7.1 的表格把「大号读回值」写成与图形控件互斥的三选一，但同一节的正文与 §4.3 布局表明确要求「图形控件下方固定跟『大号读数 + 单位』和『时延』两行……图形只替换**绘图区**，不替换读数与时延」。两者不能同时成立。

裁决：**以 §4.3 + §7.1 正文为准**。互斥的是**绘图区**（控制值控件 / 图形 / 无），读数行与时延行对监视卡恒显示。依据：
- §4.3 是布局规格表，逐项给了高度（读数 26px、时延 14px），表格形式比散文更可执行；
- Review Focus #2 要求「表盘保留指针位置、读数保留」，若读数行随图形消失，停更时用户只能看灰指针、看不到数值；
- 现有实现（大号读回值 + 时延）是用户已经习惯的读数入口，换形态把它藏起来是功能倒退。

因此：`Role==Mon` → 读数行可见，无论是否渲染图形。spec §7.1 的表格在 Task 12 里一并订正。

- [ ] **Step 4: 加图形控件的独立区块**

紧接大号读回值 `StackPanel` 之后、控制卡反馈行 `Border` 之前，插入第三个区块：

```xml
                    <!-- 图形控件区块：监视卡 + 量程有效 + 确实选中了图形形态（spec §7.1 三选一）
                         注意必须再判 EffectiveControlKind 非 null：CanShowGraphical 只表示
                         「能不能画」，用户未选形态时它为 true 但 EffectiveControlKind 为 null，
                         少了这一条会出现「区块可见但选择器返回 null」的空洞。 -->
                    <ContentControl Content="{Binding}" Focusable="False" Margin="0,2,0,0">
                        <ContentControl.Style>
                            <Style TargetType="ContentControl">
                                <Setter Property="Visibility" Value="Collapsed" />
                                <Style.Triggers>
                                    <!-- 顺序有语义：多个触发器同时命中时，集合中靠后的 setter 胜出。
                                         所以「未选形态 → 收起」必须放在「可画 → 显示」之后。 -->
                                    <MultiDataTrigger>
                                        <MultiDataTrigger.Conditions>
                                            <Condition Binding="{Binding Role}" Value="Mon" />
                                            <Condition Binding="{Binding IsMismatched}" Value="False" />
                                            <Condition Binding="{Binding CanShowGraphical}" Value="True" />
                                        </MultiDataTrigger.Conditions>
                                        <Setter Property="Visibility" Value="Visible" />
                                    </MultiDataTrigger>
                                    <MultiDataTrigger>
                                        <MultiDataTrigger.Conditions>
                                            <Condition Binding="{Binding Role}" Value="Mon" />
                                            <Condition Binding="{Binding IsMismatched}" Value="False" />
                                            <Condition Binding="{Binding CanShowGraphical}" Value="True" />
                                            <Condition Binding="{Binding EffectiveControlKind}" Value="{x:Null}" />
                                        </MultiDataTrigger.Conditions>
                                        <Setter Property="Visibility" Value="Collapsed" />
                                    </MultiDataTrigger>
                                </Style.Triggers>
                            </Style>
                        </ContentControl.Style>
                        <ContentControl.ContentTemplateSelector>
                            <bench:BenchGraphicalTemplateSelector
                                Gauge="{StaticResource GaugeCardBody}"
                                Bar="{StaticResource BarCardBody}"
                                Trend="{StaticResource TrendCardBody}" />
                        </ContentControl.ContentTemplateSelector>
                    </ContentControl>
```

- [ ] **Step 5: 加量程无效说明**

在大号读回值区块内、`FeedbackAgeText` 之后追加：

```xml
                        <TextBlock Text="{Binding RangeInvalidNote}" FontSize="10" Margin="0,2,0,0"
                                   Foreground="{StaticResource TextDisabled}" TextWrapping="Wrap"
                                   Visibility="{Binding RangeInvalidNote, Converter={StaticResource TextToVis}}" />
```

- [ ] **Step 6: 实现模板选择器**

在 `src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml.cs` 文件末尾（`DoubleToBoolConverter` 类之后）追加：

```csharp
/// <summary>
/// 按 <see cref="BenchCardViewModel.EffectiveControlKind"/> 选图形模板。
/// 用 <see cref="DataTemplateSelector"/> 而非 DataTrigger，因为 ContentControl
/// 的 ContentTemplate 无法用触发器按枚举多值切换。
/// </summary>
public sealed class BenchGraphicalTemplateSelector : DataTemplateSelector
{
    public DataTemplate? Gauge { get; set; }
    public DataTemplate? Bar { get; set; }
    public DataTemplate? Trend { get; set; }

    public override DataTemplate? SelectTemplate(object item, DependencyObject container)
        => item is BenchCardViewModel card
            ? card.EffectiveControlKind switch
            {
                BenchControlKind.Gauge => Gauge,
                BenchControlKind.Bar => Bar,
                BenchControlKind.Trend => Trend,
                _ => null,
            }
            : null;
}
```

需要在文件顶部补 `using PeakCan.Host.App.Models.Bench;`（若尚未存在）。

- [ ] **Step 7: 编译并跑 bench 测试**

Run:
```bash
dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~Bench"
```
Expected: build 0 error；测试全部 PASS。

- [ ] **Step 8: 提交**

```bash
git add src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml \
        src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml.cs
git commit -m "feat(bench): render gauge, bar and trend card bodies"
```

---

## Task 9: 右键菜单「形态」子菜单

**Files:**
- Modify: `src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml`
- Modify: `src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/Bench/BenchPanelViewLayoutTests.cs`（新建）

**Interfaces:**
- Consumes: Task 4 的 `UserControlKind`/`CanShowGraphical`/`ControlKindChanged`
- Produces: 卡片右键菜单的「形态」子菜单 + code-behind 的形态设置入口

- [ ] **Step 1: 写失败的测试**

创建 `tests/PeakCan.Host.App.Tests/Views/Bench/BenchPanelViewLayoutTests.cs`：

```csharp
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FluentAssertions;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Tests.Collections;
using PeakCan.Host.App.ViewModels.Bench;
using PeakCan.Host.App.Views.Bench;

namespace PeakCan.Host.App.Tests.Views.Bench;

[Collection(WpfAppTestCollection.Name)]
public class BenchPanelViewLayoutTests
{
    private static void RunSta(Action body)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                LeakedApplicationReset.CleanupLeakedApplication();
                _ = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                body();
            }
            catch (Exception ex) { caught = ex; }
            finally
            {
                try { Application.Current?.Shutdown(); } catch { }
                LeakedApplicationReset.CleanupLeakedApplication();
            }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
        if (caught is not null) throw caught;
    }

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Render,
            new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    // Signal 是位置记录，不支持对象初始化器；Length 是 byte。
    private static Signal RangeSignal(double min = 0, double max = 100)
        => new("SOC", 0, 8, ByteOrder.LittleEndian, ValueType.Unsigned,
               1, 0, min, max, "", Array.Empty<string>());

    [Fact]
    public void Monitor_Card_Menu_Offers_Four_Graphical_Forms_Only()
    {
        RunSta(() =>
        {
            var card = new BenchCardViewModel(
                BenchCardRole.Mon, "M", "SOC", RangeSignal(), null, feedback: 42.0);
            // BuildShapeMenu 直接返回「形态」子菜单本身（Header == "形态"）。
            var shape = BenchPanelView.BuildShapeMenu(card);

            var headers = shape.Items.OfType<MenuItem>().Select(i => (string)i.Header).ToArray();

            headers.Should().BeEquivalentTo("大数字", "表盘", "填充条", "趋势");
            headers.Should().NotContain("数值框");
            headers.Should().NotContain("滑块");
        });
    }

    [Fact]
    public void Control_Card_Menu_Offers_Writable_Forms_Only()
    {
        RunSta(() =>
        {
            var card = new BenchCardViewModel(
                BenchCardRole.Ctrl, "M", "SOC", RangeSignal(), null, feedback: 42.0);
            var headers = BenchPanelView.BuildShapeMenu(card).Items.OfType<MenuItem>()
                .Select(i => (string)i.Header).ToArray();

            headers.Should().BeEquivalentTo("数值框", "滑块", "开关", "下拉");
            headers.Should().NotContain("表盘");
        });
    }

    [Fact]
    public void Gauge_Item_Is_Disabled_When_Range_Is_Invalid()
    {
        RunSta(() =>
        {
            var card = new BenchCardViewModel(
                BenchCardRole.Mon, "M", "SOC", RangeSignal(0, 0), null, feedback: 0);
            var gaugeItem = BenchPanelView.BuildShapeMenu(card).Items.OfType<MenuItem>()
                .First(i => (string)i.Header == "表盘");

            gaugeItem.IsEnabled.Should().BeFalse("量程无效不能画表盘");
            ToolTipService.GetShowOnDisabled(gaugeItem).Should().BeTrue(
                "禁用项也要能显示原因");
        });
    }

    [Fact]
    public void Current_Form_Is_Checked()
    {
        RunSta(() =>
        {
            var card = new BenchCardViewModel(
                BenchCardRole.Mon, "M", "SOC", RangeSignal(), null, feedback: 42.0,
                userControlKind: BenchControlKind.Bar);
            var items = BenchPanelView.BuildShapeMenu(card).Items.OfType<MenuItem>().ToArray();
            items.Single(i => (string)i.Header == "填充条").IsChecked.Should().BeTrue();
            items.Single(i => (string)i.Header == "表盘").IsChecked.Should().BeFalse();
        });
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchPanelViewLayoutTests"
```
Expected: 编译失败，`BenchPanelView.BuildShapeMenu` 未定义。

- [ ] **Step 3: 实现菜单构建（code-behind，可测试）**

在 `BenchPanelView.xaml.cs` 中追加静态方法（放在 `BenchGraphicalTemplateSelector` 之后）：

```csharp
public partial class BenchPanelView
{
    /// <summary>
    /// 构建「形态」子菜单。用代码构建而非静态 XAML，因为菜单项随角色与量程动态变化，
    /// 且 <see cref="ContextMenu"/> 不继承 DataContext，代码构建更容易正确接线。
    /// 返回的就是「形态」这一项本身（Header == "形态"），调用方把它挂到右键菜单上。
    /// 供视图与测试共用同一实现。
    /// </summary>
    internal static MenuItem BuildShapeMenu(BenchCardViewModel card)
    {
        ArgumentNullException.ThrowIfNull(card);

        var root = new MenuItem { Header = "形态" };

        if (card.Role == BenchCardRole.Mon)
        {
            root.Items.Add(ShapeItem(card, "大数字", null));
            root.Items.Add(new Separator());
            root.Items.Add(ShapeItem(card, "表盘", BenchControlKind.Gauge));
            root.Items.Add(ShapeItem(card, "填充条", BenchControlKind.Bar));
            root.Items.Add(ShapeItem(card, "趋势", BenchControlKind.Trend));
        }
        else
        {
            root.Items.Add(ShapeItem(card, "数值框", BenchControlKind.Numeric));
            root.Items.Add(ShapeItem(card, "滑块", BenchControlKind.Slider));
            root.Items.Add(ShapeItem(card, "开关", BenchControlKind.Toggle));
            root.Items.Add(ShapeItem(card, "下拉", BenchControlKind.Enum));
        }

        return root;
    }

    private static MenuItem ShapeItem(
        BenchCardViewModel card, string header, BenchControlKind? kind)
    {
        var item = new MenuItem
        {
            Header = header,
            IsCheckable = true,
            IsChecked = card.UserControlKind == kind,
        };

        // 表盘、填充条、滑块需要可用量程；其余项始终可用。
        // 判据统一走 HasUsableRange，不要用 CanShowGraphical——后者还要求「监视卡」，
        // 控制卡永远是 false，会把滑块的禁用条件写错。
        var needsRange = kind is BenchControlKind.Gauge or BenchControlKind.Bar
                            or BenchControlKind.Slider;
        if (needsRange && !BenchControlKindResolver.HasUsableRange(card.Signal))
        {
            item.IsEnabled = false;
            item.ToolTip = "量程无效，无法显示该形态";
            // 禁用项默认不显示 ToolTip，必须显式打开（仓库已有先例 BenchPanelView.xaml:481）。
            ToolTipService.SetShowOnDisabled(item, true);
        }

        item.Click += (_, _) =>
        {
            card.UserControlKind = kind;
        };
        return item;
    }
}
```

需要在文件顶部补 `using PeakCan.Host.App.Models.Bench;`（若尚未存在）。

- [ ] **Step 4: 接到现有右键菜单**

在 `BenchPanelView.xaml` 的 `BenchCardTemplate` 里，找到 `<Border.ContextMenu>`，在「上移」之前插入一个占位项：

```xml
                        <!-- 子项在 SubmenuOpened 时按当前卡片动态重建 -->
                        <MenuItem Header="形态" SubmenuOpened="OnShapeSubmenuOpened" />
```

在 `BenchPanelView.xaml.cs` 里追加事件处理：

```csharp
    /// <summary>
    /// 形态子菜单在打开时按当前卡片重建：菜单项随角色与量程变化，
    /// 且 ContextMenu 不继承 DataContext，只能经 PlacementTarget 拿卡片。
    /// </summary>
    private void OnShapeSubmenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem menuItem
            || menuItem.Parent is not ContextMenu { PlacementTarget: FrameworkElement target }
            || target.DataContext is not BenchCardViewModel card)
        {
            return;
        }

        // 重建而非复用：卡片在两次打开之间可能换了角色相容性（DBC 重载改了量程）。
        var built = BuildShapeMenu(card);
        menuItem.Items.Clear();
        foreach (var item in built.Items.OfType<object>().ToArray())
        {
            built.Items.Remove(item);
            menuItem.Items.Add(item);
        }
    }
```

- [ ] **Step 5: 落盘接线**

在 `BenchPanelViewModel` 里，卡片创建后订阅 `ControlKindChanged` 触发保存。**共三处**创建 `BenchCardViewModel` 的位置（`AddSignals` :321、`MaterializeUnmatchedSlots` :967、`RebuildFromLayout` :1355），每处都在 `card.ValueOrArmChanged += ...` 之后各加一行：

```csharp
            // 加载/重建期间不落盘：_loadingLayout 挡布局还原，_suppressGroupSync 挡 DBC 重载重绑。
            // 两个闸门都要判——RebuildFromLayout 只置后者，漏判会让重建中途写回半成品布局。
            card.ControlKindChanged += (_, _) =>
            {
                if (!_loadingLayout && !_suppressGroupSync) SaveLayout();
            };
```

- [ ] **Step 6: 跑测试确认通过**

Run:
```bash
dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchPanelViewLayoutTests"
```
Expected: 全部 PASS。

- [ ] **Step 7: 跑 bench 全量**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~Bench"
```
Expected: 全部 PASS。

- [ ] **Step 8: 提交**

```bash
git add src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml \
        src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml.cs \
        src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs \
        tests/PeakCan.Host.App.Tests/Views/Bench/BenchPanelViewLayoutTests.cs
git commit -m "feat(bench): add per-card control form menu"
```

---

## Task 10: 趋势采样覆盖全部提前返回路径

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/Bench/BenchCardViewModel.cs`（`NotifyTrendRevision`）
- Modify: `tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelHarness.cs`（补 helper）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelViewModelCycleTests.cs`（扩展）

**Interfaces:**
- Consumes: Task 4 的 `TrendBuffer`
- Produces:
  - `BenchPanelViewModel.SampleTrends(bool hasValue, double value, long nowMs)`
  - `BenchPanelViewModel.SampleTrendsForGroup(BenchGroupViewModel group, bool hasValue, double value, long nowMs)`
  - `BenchCardViewModel.NotifyTrendRevision()`
  - `BenchPanelHarness.AddMonitorCard(BenchControlKind kind)` → `BenchCardViewModel`
  - `BenchPanelHarness.DropFrameSnapshot()`
  - `BenchPanelHarness.SwitchChannel()`

- [ ] **Step 0: 补齐 harness helper**

现有 `BenchPanelHarness`（`tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelHarness.cs`）**没有**本任务需要的三个 helper，先补上（保持既有成员不动）。在 `PushBaseline` 方法之后插入：

```csharp
    /// <summary>
    /// 添加一张指定形态的监视卡并物化。走 VM 的公开添加路径，保证订阅与落盘接线一致。
    /// 默认报文 BMS_Status 的 SOC 信号（0|16，factor 0.1，range 0..6553.5）。
    /// </summary>
    public BenchCardViewModel AddMonitorCard(BenchControlKind? kind = null)
    {
        Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Mon);
        var card = Vm.Groups.SelectMany(g => g.Cards).Last(c => c.SignalName == "SOC");
        if (kind is { } k) card.UserControlKind = k;
        return card;
    }

    /// <summary>移除 hub 中全部快照，模拟「报文还没到」。</summary>
    public void DropFrameSnapshot() => Hub.Clear();

    /// <summary>
    /// 切到另一个通道并驱动检测。通道变化只在
    /// <see cref="BenchPanelViewModel.PollSchedulerStatus"/> 里被 <c>EnsureChannelSubscriptions</c> 发现。
    /// </summary>
    public void SwitchChannel()
    {
        SendService.ActiveChannel = new StubChannel(new ChannelId(0x52));
        Vm.PollSchedulerStatus();
    }
```

已核实可用：`BenchFrameHub.Clear()`（:91）、`BenchPanelViewModel.Groups`（:136，public）、`Vm.AddSignals(IReadOnlyList<(uint CanId, string SignalName)>, BenchCardRole)`（:271，public）、`PollSchedulerStatus()`（:1104，public）。`StubChannel` 在 `PeakCan.Host.App.Tests.Services.Bench` 命名空间，harness 已有该 `using`。

- [ ] **Step 1: 写失败的测试**

在 `BenchPanelViewModelCycleTests.cs` 内追加（沿用该文件已有的 `BenchPanelHarness`）：

```csharp
    [Fact]
    public void No_Dbc_Still_Samples_Gap_For_Trend_Cards()
    {
        using var harness = new BenchPanelHarness(attachDbc: false);
        var card = harness.AddMonitorCard(BenchControlKind.Trend);
        var before = card.TrendBuffer.Count;

        harness.Vm.RefreshFeedback();

        card.TrendBuffer.Count.Should().BeGreaterThan(before,
            "无 DBC 也必须留下缺口样本，否则趋势画不出停更时段");
        var samples = new BenchTrendSample[card.TrendBuffer.Count];
        card.TrendBuffer.CopyTo(samples);
        samples[^1].HasValue.Should().BeFalse();
    }

    [Fact]
    public void Missing_Snapshot_Samples_Gap_For_That_Group()
    {
        using var harness = new BenchPanelHarness();
        var card = harness.AddMonitorCard(BenchControlKind.Trend);
        harness.PushBaseline(new byte[8]);          // 先有快照，确保第一拍是有效样本
        harness.Vm.RefreshFeedback();
        var before = card.TrendBuffer.Count;

        harness.DropFrameSnapshot();                // 移除快照
        harness.Vm.RefreshFeedback();

        card.TrendBuffer.Count.Should().BeGreaterThan(before);
        var samples = new BenchTrendSample[card.TrendBuffer.Count];
        card.TrendBuffer.CopyTo(samples);
        samples[^1].HasValue.Should().BeFalse("快照缺失时段必须记录为缺口");
    }

    [Fact]
    public void Channel_Switch_Clears_Trend_Buffers()
    {
        using var harness = new BenchPanelHarness();
        var card = harness.AddMonitorCard(BenchControlKind.Trend);
        harness.PushBaseline(new byte[8]);
        harness.Vm.RefreshFeedback();
        card.TrendBuffer.Count.Should().BeGreaterThan(0);

        harness.SwitchChannel();

        card.TrendBuffer.Count.Should().Be(0,
            "通道切换后旧总线数据不可信，必须清空（spec §5.4）");
    }

    [Fact]
    public void Inactive_Branch_Samples_Gap()
    {
        // 出口 4：mux 分支未激活的卡此刻没有可信数据，必须留缺口样本。
        using var harness = new BenchPanelHarness();
        var card = harness.AddMonitorCard(BenchControlKind.Trend);
        harness.PushBaseline(new byte[8]);
        harness.Vm.RefreshFeedback();
        var before = card.TrendBuffer.Count;

        card.SetBranchActive(false);
        harness.Vm.RefreshFeedback();

        card.TrendBuffer.Count.Should().BeGreaterThan(before);
        var samples = new BenchTrendSample[card.TrendBuffer.Count];
        card.TrendBuffer.CopyTo(samples);
        samples[^1].HasValue.Should().BeFalse("分支未激活时段必须记录为缺口");
    }
```

`AddMonitorCard` / `DropFrameSnapshot` / `SwitchChannel` 由 Step 0 补齐；`PushBaseline(byte[])` 是既有 helper（:131）。

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchPanelViewModelCycleTests"
```
Expected: 前两个用例失败（缓冲没有新增样本）。

- [ ] **Step 3: 实现采样方法**

在 `BenchPanelViewModel.cs` 中 `RefreshFeedback` 之前插入：

```csharp
    /// <summary>
    /// 为所有趋势卡记录一个采样。必须在 <see cref="RefreshFeedback"/> 的
    /// <b>每一条</b>提前返回路径上调用，否则停更时段不会留下缺口样本，
    /// 曲线会把停更前后的有效点连成一条假线（spec §5.1）。
    /// </summary>
    private void SampleTrends(bool hasValue, double value, long nowMs)
    {
        foreach (var group in Groups)
            foreach (var card in group.Cards)
                SampleTrend(card, hasValue, value, nowMs);
    }

    /// <summary>单卡采样：非趋势卡直接跳过。</summary>
    private static void SampleTrend(
        BenchCardViewModel card, bool hasValue, double value, long nowMs)
    {
        if (card.EffectiveControlKind != BenchControlKind.Trend) return;
        card.TrendBuffer.Append(nowMs, hasValue ? value : double.NaN, hasValue);
        card.NotifyTrendRevision();
    }
```

在 `BenchCardViewModel` 中补一个通知方法：

```csharp
    /// <summary>趋势缓冲推进后通知视图重绘（<see cref="TrendRevision"/> 是计算属性）。</summary>
    internal void NotifyTrendRevision() => OnPropertyChanged(nameof(TrendRevision));
```

- [ ] **Step 4: 在 RefreshFeedback 各路径插入采样**

`RefreshFeedback` 共有 **5 个「该时刻没有可信数据」的出口**，全部必须采样，否则曲线会把停更前后的有效点连成一条假线：

1. 无 DBC（`doc is null`）→ 直接 return
2. 无活动通道（`channel is null`）→ 整批 MarkStale 后 return
3. 该报文无快照（`!TryRead`）→ 整组 MarkStale 后 continue
4. 分支未激活（`!active || signal is null`）→ 该卡 MarkStale 后 continue
5. 位越界不可解码（`!CanDecode`）→ 该卡 MarkUndecodable 后 continue

把 `RefreshFeedback` 改为（保留原有逻辑，只在每个出口前加采样）：

```csharp
    public void RefreshFeedback()
    {
        var nowMs = _now();
        UpdateLastSendAgeText();

        var doc = _dbc.Current;
        if (doc is null)
        {
            // 出口 1：无 DBC。仍要记录缺口，否则趋势画不出停更时段。
            SampleTrends(hasValue: false, value: 0, nowMs);
            return;
        }

        var channel = _sendService.ActiveChannel?.Id;
        if (channel is null)
        {
            // 出口 2：无活动通道。
            foreach (var group in Groups)
                foreach (var card in group.Cards) card.MarkStale();
            SampleTrends(hasValue: false, value: 0, nowMs);
            return;
        }

        foreach (var group in Groups)
        {
            var key = BenchCyclicScheduler.FrameKeyOf(group.Message, channel.Value);
            if (!_hub.TryRead(key, out var snap))
            {
                // 出口 3：该报文无快照。
                foreach (var card in group.Cards) card.MarkStale();
                SampleTrendsForGroup(group, hasValue: false, value: 0, nowMs);
                continue;
            }

            // ……（原有 mux / stale 计算不动）

            foreach (var card in group.Cards)
            {
                var signal = card.Signal;
                var active = signal is not { IsMultiplexed: true } || signal.MultiplexValue == muxRaw;
                card.SetBranchActive(active);
                if (!active || signal is null)
                {
                    // 出口 4：分支未激活——该卡此刻没有可信数据。
                    card.MarkStale();
                    SampleTrend(card, hasValue: false, value: 0, nowMs);
                    continue;
                }
                if (!BenchCyclicScheduler.CanDecode(signal, span))
                {
                    // 出口 5：位越界，解码不可信。
                    card.MarkUndecodable();
                    SampleTrend(card, hasValue: false, value: 0, nowMs);
                    continue;
                }

                // 只解码一次：同一拍的反馈值与趋势样本必须来自同一次解码。
                var decoded = SignalDecoder.Decode(span, signal);
                card.ApplyFeedback(decoded, ageMs, stale);
                SampleTrend(card, hasValue: true, value: decoded, nowMs);
            }
        }
    }

    /// <summary>单卡采样：非趋势卡直接跳过。</summary>
    private static void SampleTrend(
        BenchCardViewModel card, bool hasValue, double value, long nowMs)
    {
        if (card.EffectiveControlKind != BenchControlKind.Trend) return;
        card.TrendBuffer.Append(nowMs, hasValue ? value : double.NaN, hasValue);
        card.NotifyTrendRevision();
    }

    /// <summary>单组采样（快照缺失时用）。</summary>
    private void SampleTrendsForGroup(
        BenchGroupViewModel group, bool hasValue, double value, long nowMs)
    {
        foreach (var card in group.Cards)
            SampleTrend(card, hasValue, value, nowMs);
    }
```

`SampleTrends`（Step 3 定义的整批版本）内部同样改为复用 `SampleTrend`：

```csharp
    private void SampleTrends(bool hasValue, double value, long nowMs)
    {
        foreach (var group in Groups)
            foreach (var card in group.Cards)
                SampleTrend(card, hasValue, value, nowMs);
    }
```

- [ ] **Step 5: 通道切换清空缓冲**

**复用既有的 `_lastSubscribedChannel`**（`BenchPanelViewModel.cs:105`），不要新增 `_lastChannelId`——那会让「通道变没变」有两个真相来源。

在 `EnsureChannelSubscriptions`（:1027）里，把通道变化分支改为：

```csharp
    private void EnsureChannelSubscriptions()
    {
        var channel = _sendService.ActiveChannel?.Id;
        if (channel == _lastSubscribedChannel) return;

        // 通道切换/断开：旧通道的快照不得再参与反馈/回填（先清快照再换订阅集）。
        _hub.Clear();
        // 趋势同理：新旧总线的同名报文数据混合会画出假信号（spec §5.4 第 5 条）。
        ClearTrendBuffers();
        EnsureSubscriptions();
    }

    /// <summary>通道切换时清空全部趋势缓冲。</summary>
    private void ClearTrendBuffers()
    {
        foreach (var group in Groups)
            foreach (var card in group.Cards)
            {
                if (card.EffectiveControlKind != BenchControlKind.Trend) continue;
                card.TrendBuffer.Clear();
                card.NotifyTrendRevision();
            }
    }
```

- [ ] **Step 6: 跑测试确认通过**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchPanelViewModelCycleTests"
```
Expected: 全部 PASS。

- [ ] **Step 7: 跑 bench 全量**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~Bench"
```
Expected: 全部 PASS。

- [ ] **Step 8: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs \
        src/PeakCan.Host.App/ViewModels/Bench/BenchCardViewModel.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelViewModelCycleTests.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelHarness.cs
git commit -m "feat(bench): sample trend gaps on every early-return path"
```

---

## Task 11: 布局保存与重建接线

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelViewModelReloadTests.cs`（扩展）

**Interfaces:**
- Consumes: Task 3 的 `BenchPanelCard.ControlKind`；Task 4 的 `UserControlKind`
- Produces: `CaptureLayout` 写入用户选择；未物化槽位原样透传；`Rebind` 重算形态

- [ ] **Step 0: 补齐 harness 缺失成员**

现有 `BenchPanelHarness` **没有** `Create()` / `CreateWithDbc()` / `Store` / `AddControlCard()` / `ReloadDbcWithRange()`。按下面的最小实现补齐（保持既有成员不动，插在 `LayoutPath` 之后）：

```csharp
    /// <summary>VM 用的同一个 store 实例（断言落盘内容时复用，避免读到不同文件）。</summary>
    public BenchPanelStore Store { get; }

    /// <summary>添加一张指定形态的控制卡并物化（默认 BMS_Status 的 SOC）。</summary>
    public BenchCardViewModel AddControlCard(BenchControlKind? kind = null)
    {
        Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        var card = Vm.Groups.SelectMany(g => g.Cards).Last(c => c.SignalName == "SOC");
        if (kind is { } k) card.UserControlKind = k;
        return card;
    }

    /// <summary>
    /// 用同一条报文、同一信号名，但换量程重新灌 DBC 并触发重绑。
    /// <see cref="BenchPanelViewModel.HandleDbcLoaded(DbcDocument)"/> 是既有 public 入口，
    /// 生产路径由 <c>DbcService.DbcLoaded</c> 经 UI 投递调用它。
    /// </summary>
    public void ReloadDbcWithRange(double min, double max)
    {
        var message = StatusMessage() with
        {
            Signals = new[]
            {
                Sig("SOC", 0, 16, factor: 0.1, min: min, max: max),
                Sig("Fault", 16, 8),
            },
        };
        var doc = Doc(message);
        SetDbc(doc);
        Vm.HandleDbcLoaded(doc);
    }
```

`Store` 需要在构造函数里保留引用（既有代码把 `new BenchPanelStore(...)` 直接内联传给了 VM，改成先赋值给属性再传）：

```csharp
        // 构造函数内，Vm 创建之前：
        Store = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance, _layoutFile);
        Vm = new BenchPanelViewModel(
            Dbc, Store, Scheduler, Hub, SendService,
            NullLogger<BenchPanelViewModel>.Instance, Prompt, () => Now);
```

> `Message` 是位置记录（`Id, Name, Dlc, Sender, Signals, IsMultiplexed, MultiplexorSignalIndex, ...`），`with` 表达式可直接替换 `Signals`。`Doc(params Message[])` 是 harness 既有私有 helper——若它是 `private`，把本 helper 也放在同一个类里即可（同文件同类型，无可见性问题）。

- [ ] **Step 1: 写失败的测试**

在 `BenchPanelViewModelReloadTests.cs` 内追加：

```csharp
    [Fact]
    public void SaveLayout_Persists_User_Choice_Not_Effective_Form()
    {
        var harness = new BenchPanelHarness();
        var card = harness.AddControlCard();
        card.UserControlKind = BenchControlKind.Gauge;   // 控制卡选了图形形态

        harness.Vm.SaveLayout();

        var saved = harness.Store.Load().Cards.Single();
        saved.ControlKind.Should().Be(BenchControlKind.Gauge,
            "存用户选择，不存生效形态——角色改变后选择应重新生效");
        card.EffectiveControlKind.Should().Be(BenchControlKind.Numeric,
            "控制卡的生效形态仍落回可写控件");
    }

    [Fact]
    public void Unmaterialized_Slot_Keeps_ControlKind_When_Saved()
    {
        // 预置布局文件 → 构造 harness 时不加载 DBC，VM 的 LoadLayout 把卡播种成未物化槽位。
        var layoutPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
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
```

- [ ] **Step 2: 跑测试确认失败**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchPanelViewModelReloadTests"
```
Expected: 用例失败（形态未持久化 / 未透传 / 未重算）。

- [ ] **Step 3: 改 CaptureLayout**

在 `CaptureLayout` 里把物化分支改为带上用户选择：

```csharp
        var cards = _slots.Select(s => s.Card is { } c
            ? new BenchPanelCard(c.Role, c.MessageName, c.SignalName,
                                 s.Saved.OriginalMessageId, c.UserControlKind)
            : s.Saved).ToArray();
```

**关键**：未物化分支保持 `s.Saved` 原样透传，**不得**重建 record 或清零 `ControlKind`——否则无 DBC 会话中任何一次保存都会抹掉已有形态。

- [ ] **Step 4: 重建时传入用户选择**

`MaterializeUnmatchedSlots` 里创建卡片时传形态：

```csharp
            var card = new BenchCardViewModel(
                slot.Saved.Role, message.Name, slot.Saved.SignalName, signal, doc.ValueTables,
                feedback: LatestFeedbackValue(message, signal, group.HasMux ? group.Branch : null),
                userControlKind: slot.Saved.ControlKind);
```

`AddSignals` 里创建卡片时传 `userControlKind: null`（新卡未选择）。

- [ ] **Step 5: Rebind 后清空趋势（定义变化时）**

在 `BenchCardViewModel.Rebind` 里，`Signal = signal;` 之前保存旧定义，之后比较：

```csharp
            if (signal is not null)
            {
                var definitionChanged = Signal is { } old
                    && (old.Factor != signal.Factor || old.Offset != signal.Offset
                        || old.Min != signal.Min || old.Max != signal.Max
                        || old.StartBit != signal.StartBit || old.Length != signal.Length
                        || old.ByteOrder != signal.ByteOrder || old.ValueType != signal.ValueType);

                Signal = signal;
                if (definitionChanged) TrendBuffer.Clear();
                // ……（原有 ControlKind 重算等）
            }
            else
            {
                // 失配：值域不再可信
                TrendBuffer.Clear();
            }
```

- [ ] **Step 6: 暴露未知形态计数供顶部提示绑定**

spec §6.3 要求 `BenchPanelStore.UnrecognizedControlKinds` 有一条数据通道到 UI。在 `BenchPanelViewModel` 里新增：

```csharp
    /// <summary>
    /// 本次加载中控件形态无法识别、已回落默认值的卡片数。
    /// 顶部提示绑这个数（spec §6.3）；0 表示无需提示。
    /// </summary>
    [ObservableProperty] private int _unrecognizedControlKindCount;
```

在 `LoadLayout` 读回布局之后赋值：

```csharp
        _layout = _store.Load();
        // spec §6.3：未知形态只降级对应卡片，这里把数量透出去给顶部提示。
        UnrecognizedControlKindCount = _store.UnrecognizedControlKinds.Count;
```

并在 XAML（`BenchPanelView.xaml` 面板顶部状态行附近）加一行非阻塞提示：

```xml
                    <TextBlock FontSize="11" Foreground="{StaticResource WarnText}"
                               TextWrapping="Wrap" Margin="0,2,0,0"
                               Text="{Binding UnrecognizedControlKindCount, StringFormat={}{0} 张卡的控件形态无法识别，已按默认形态显示}">
                        <TextBlock.Style>
                            <Style TargetType="TextBlock">
                                <Setter Property="Visibility" Value="Visible" />
                                <Style.Triggers>
                                    <DataTrigger Binding="{Binding UnrecognizedControlKindCount}" Value="0">
                                        <Setter Property="Visibility" Value="Collapsed" />
                                    </DataTrigger>
                                </Style.Triggers>
                            </Style>
                        </TextBlock.Style>
                    </TextBlock>
```

> 令牌已核实存在：`Themes/Colors.xaml:26` 的 `WarnText`（`#8A5B00`）。不要硬编码颜色。

- [ ] **Step 7: 跑测试确认通过**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~BenchPanelViewModelReloadTests"
```
Expected: 全部 PASS。

- [ ] **Step 8: 跑 bench 全量**

Run:
```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~Bench"
```
Expected: 全部 PASS。

- [ ] **Step 9: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs \
        src/PeakCan.Host.App/ViewModels/Bench/BenchCardViewModel.cs \
        src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml \
        tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelViewModelReloadTests.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelHarness.cs
git commit -m "feat(bench): persist user control choice and recompute on rebind"
```

---

## Task 12: 同步既有 spec 与验收

**Files:**
- Modify: `docs/superpowers/specs/2026-11-27-bench-panel-design.md`

**Interfaces:**
- Consumes: 全部前序任务
- Produces: 既有 spec 与实现一致

- [ ] **Step 1: 修订 §2 非目标**

把：
```
- 图形绘制类控件（无曲线、无仪表盘）。
```
改为：
```
- 自由摆放画布、仪表主题、趋势缩放（一期不做）。监视卡提供只读表盘/填充条/趋势，见 `2026-11-28-bench-instrument-controls-design.md`。
```

- [ ] **Step 2: 修订 §5.3 卡片**

在控件形态列表末尾追加一行：
```
- 监视卡另有三种只读图形控件（表盘 / 填充条 / 趋势），形态可由用户在右键菜单选择。
```

- [ ] **Step 3: 修订 §6 控件形态判定**

把：
```
- 不提供任何「手动改控件形态」的入口。滑条卡始终可通过数值键入精确设值。
```
改为：
```
- 默认由 DBC 推导；用户可在卡片右键菜单改为角色允许的任意形态，选择存入布局文件。控制卡只能选可写形态，监视卡只能选只读图形形态。
- 布局文件 schema 升为 v2，新增可选 `controlKind` 字段；v1 文件按推导值升级，不重置。未知形态只降级对应卡片，不重置整个面板。
```

- [ ] **Step 4: 订正仪表 spec §7.1 的渲染分支表**

在 `docs/superpowers/specs/2026-11-28-bench-instrument-controls-design.md` 的 §7.1，把三选一表格（「控制值控件 / 图形控件 / 大号读回值」）替换为「绘图区三选一 + 读数行恒显示」：

```
| 显示内容 | 条件（XAML 可绑定形式） |
|---|---|
| 绘图区：控制值控件（四个 `DataTemplate`） | `Role==Ctrl && !IsMismatched` |
| 绘图区：图形控件（Gauge / Bar / Trend） | `Role==Mon && !IsMismatched && CanShowGraphical && EffectiveControlKind ∈ {Gauge, Bar, Trend}` |
| 绘图区：空（不渲染任何控件） | `Role==Mon && !IsMismatched && (!CanShowGraphical \|\| EffectiveControlKind == null)` |
| 读数行 + 时延行 | `Role==Mon`（**恒显示**，与绘图区形态无关） |
```

表下补一句：

```
三行「绘图区」互斥且穷尽；读数行与时延行**不参与**该互斥——§4.3 要求它们在图形下方固定保留。原表述把「大号读回值」当成与图形互斥的第三种内容，与 §4.3 冲突，本次订正为「绘图区」与「读数行」两个独立维度。
```

同时把 §7.1 实现要求第 2 条「大号读回值的触发器**从**『只判 `Role==Mon`』**改为**『判 `Role==Mon` 且无图形形态』」改为：

```
2. 大号读回值（读数行）的触发器**保持「只判 `Role==Mon`」不变**——读数行与绘图区互不影响。
```

- [ ] **Step 5: 全量定向测试**

Run:
```bash
dotnet build tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj \
  --filter "FullyQualifiedName~Bench"
```
Expected: build 0 error / 0 warning；测试全部 PASS。

- [ ] **Step 6: 提交**

```bash
git add docs/superpowers/specs/2026-11-27-bench-panel-design.md \
        docs/superpowers/specs/2026-11-28-bench-instrument-controls-design.md
git commit -m "docs(bench): sync panel spec with instrument controls"
```

---

## 手工验收（实现完成后由用户在真机执行）

1. 添加一张监视卡 → 右键「形态」→ 选「表盘」→ 卡片立即变表盘。
2. 关闭并重开台架面板 → 形态保持。
3. 用旧版（v1）布局文件打开 → 不报错、不丢卡。
4. 控制卡右键菜单里**没有**表盘/填充条/趋势。
5. 在表盘上按住拖动 → 值不变、不发送。
6. 信号停更 → 表盘保留指针位置与读数、整体转灰、显示「X.Xs 前未收到」。
7. 建五种卡各一张 → 每张卡任一时刻只有一个值区块可见。
8. 断开通道 30 s → 趋势曲线出现断口，不连线。
9. 切换 CAN 通道 → 趋势清空重画。
10. 手改布局文件把某卡 `controlKind` 写成 `"bogus"` → 该卡回落默认，其余保留，顶部提示。
11. 10 张趋势卡 + 10 张表盘，33 ms 刷新下不卡顿。
