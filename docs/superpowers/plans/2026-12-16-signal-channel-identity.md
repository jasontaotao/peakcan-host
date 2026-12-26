# 信号通道身份（Signal Channel Identity）Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 把通道纳入信号身份：实时信号表/曲线/统计/CSV/证据定位、Trace Top-20、DBC 实时面板、脚本 `DbcApi`、离线 TraceViewer watch/图表/.tmtrace、AI 信号工具全部按通道区分，同时保持单通道场景与旧脚本/旧 `.tmtrace` 兼容。

**Architecture:** 强类型身份先行：实时用 `SignalRowKey(ChannelId, Message, Signal)`，离线用 `WatchedSignalKey(SourceId?, Channel, CanIdHex, SignalName)`，通道显示统一经 `IChannelLabelResolver`（读 `IConnectedChannelsSource`，连接名优先、回退 `ch{Handle}`）。按 spec 分 3 个 Phase 交付；每个 Phase 结束时定向测试全绿。

**Tech Stack:** .NET 10、WPF、CommunityToolkit.Mvvm、xUnit、FluentAssertions、ClearScript V8、OxyPlot / ScottPlot、System.Text.Json。

**Spec:** `docs/superpowers/specs/2026-12-16-signal-channel-identity-design.md`

**执行说明（重要）：** 用户禁止在未明确要求时 `git commit`。每个 Task 结束时**不要提交**；所有改动留在工作树。测试只跑本计划指定的定向过滤器，**绝不跑全量测试**。每个 Task 的代码与测试迁移必须在同一 Task 内完成（签名改动会让整个测试项目编译失败）。

## Global Constraints

- 覆盖范围按 spec §2.1：全链路，3 个 Phase，一个 spec。
- 通道标签：连接名优先（`IConnectedChannelsSource.Current` 的 `Name`），未连接/离线/测试回退 `ch{Handle}`；信号表格始终显示「通道」列。
- 脚本 API 兼容优先：`dbc.getSignal(message, signal)` 两参保持可用；新增可选第三参 `object? channel = null`；`decode(frame)` 缓存键含通道。
- 离线 watch 默认按通道拆行；旧 `.tmtrace` 无 `channel` 字段恢复为 `Channel = null`（聚合）并显示 `ChannelHint`；`ChannelId.None`（handle 0 / `ch0`）是合法通道，**不得**当哨兵。
- 非目标（不得顺手修改）：P0-2 回放输出通道映射、全局 `StatsViewModel` 总线聚合、`TraceFilterSpec` 的 ID 过滤语义、`SignalDecoder`/DBC 解析、`PeakCan.Host.Mobile.Core`。
- 证据边界：`EvidenceRef.ChannelHandle` 保持 `ushort`，由 `row.Channel.Handle` 填充。
- 注释语言：面向用户/业务逻辑用中文；技术 API、协议字段用英文。
- 新增构造参数/API 参数一律**可选**（带默认值），既有测试构造点不破坏。
- 所有测试命令在 `D:\claude_proj2\peakcan-host` 下执行；只跑列出的 `--filter`。

## Review Focus

1. 通道句柄 0（`ChannelId.None` / `ch0`）是合法通道，不能被当成「未指定通道」哨兵 → Task 1 的 `Resolve_Without_Source_Falls_Back_To_Ch_Handle`、Task 2 的 `Channel_Handle_Zero_Is_Distinct_From_Other_Channels`、Task 10 的 `OpenSessionAsync_Distinguishes_Ch0_From_Missing_Channel`。
2. 连接名变更/断开后行标签刷新（连接名优先，回退 `chN`）→ Task 1 的 `Resolve_Reflects_Renamed_Connection_On_Next_Call`、Task 2 的 `DrainPending_Refreshes_ChannelLabel_After_Rename`。
3. 脚本 `getSignal` 第三参非法/重名/未知通道返回 `null` 且不抛异常 → Task 7 的 `GetSignal_Unknown_Or_Invalid_Channel_Returns_Null`、`GetSignal_Duplicate_Connection_Names_Returns_Null`。
4. 旧 `.tmtrace` 无 `channel` 字段恢复为 null 聚合、不丢行、不误当 `ch0` → Task 10 的 `OpenSessionAsync_Restores_Watch_Channel_And_Old_Bundle_Null`、`OpenSessionAsync_Distinguishes_Ch0_From_Missing_Channel`。
5. AI 工具 `channels` 数组超长/非整数/越界返回明确参数错误 → Task 12 的 `Invalid_Channels_Array_Returns_Parameter_Error`。

---

## File Structure

| 文件 | 职责 |
|---|---|
| `src/PeakCan.Host.App/ViewModels/SignalRowKey.cs` | 新建：实时信号强类型行身份 |
| `src/PeakCan.Host.App/ViewModels/SignalLabelFormatter.cs` | 新建：`Signal (channelLabel)` 显示名格式化 |
| `src/PeakCan.Host.App/Services/IChannelLabelResolver.cs` | 新建：通道标签解析接口 |
| `src/PeakCan.Host.App/Services/ChannelLabelResolver.cs` | 新建：连接名优先、回退 `ch{Handle}`，含 `TryParse` |
| `src/PeakCan.Host.App/ViewModels/SignalEntry.cs` | `Channel` 身份、`ChannelLabel`、`Key` |
| `src/PeakCan.Host.App/ViewModels/SignalViewModel*.cs` | 摄入/过滤/选中/绘图 typed 化 |
| `src/PeakCan.Host.App/ViewModels/SignalChartViewModel*.cs` | 曲线字典/统计/CSV typed 化 |
| `src/PeakCan.Host.App/Views/SignalDataView.xaml(.cs)` | 通道列 + typed 选中同步 |
| `src/PeakCan.Host.App/Workspace/Context/SignalSelectionPublisher.cs` | typed 选中键 + 证据 `ChannelHandle` |
| `src/PeakCan.Host.App/Workspace/Context/EvidenceLocator.cs` | 反向定位按证据通道选行 |
| `src/PeakCan.Host.App/ViewModels/TraceViewModel*.cs`、`Views/TraceView.xaml` | Top-20 按 `(通道, ID, 格式)` 统计 |
| `src/PeakCan.Host.App/Services/LiveFrameSlot.cs` | 按 `(ChannelId, messageId)` 寻址 + `TryGetLastChannel` |
| `src/PeakCan.Host.App/Services/DbcDecodeBackgroundService.cs` | 发布 `frame.Channel` |
| `src/PeakCan.Host.App/ViewModels/LiveChannelChoice.cs`、`DbcViewModel*.cs`、`Views/DbcView.xaml` | 实时面板通道选择器 |
| `src/PeakCan.Host.App/Services/Scripting/DbcApi*.cs`、`IScriptDbcApi.cs` | 脚本通道缓存与 `getSignal` 第三参 |
| `src/PeakCan.Host.Analysis/ViewModels/WatchedSignalKey.cs` | 新建：离线 watch 强类型身份 |
| `src/PeakCan.Host.Analysis/ViewModels/WatchedSignalRow.cs` | `Channel`/`ChannelLabel`/`ChannelHint`/`Key` |
| `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/SignalFlow.cs` | 分桶键含通道、按通道取数、聚合提示 |
| `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/WatchFlow.cs` | 判重含通道、按通道拆行、`SeriesKeyMatches` 通道匹配 |
| `src/PeakCan.Host.App/ViewModels/TraceChartSeries.cs`、`TraceChartViewModel/AxisSyncFlow.cs` | `Channel` + `BuildEffectiveKey(..., channel)` |
| `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/ChartSeriesFlow.cs`、`SourceFlow.cs` | 构建 series 带通道、重建键带通道 |
| `src/PeakCan.Host.App/Services/Trace/TraceSessionService.cs`、`TraceSessionBundle.cs`、`Workspace/Recovery/TraceBundleReferenceMigration.cs` | `.tmtrace` `channel` 字段 |
| `src/PeakCan.Host.App/Views/TraceViewerView.xaml(.cs)` | watch 行通道列/提示 + picker 批量拆行 |
| `src/PeakCan.Host.App/Services/ChatTools/ProposeToWatchListTool.cs` | 按通道拆行 |
| `src/PeakCan.Host.Analysis/ChatTools/SignalChannelArgs.cs` | 新建：共享 `channels` 参数解析 |
| `src/PeakCan.Host.Analysis/ChatTools/GetSignalOverviewTool.cs`、`SearchSignalTraceTool.cs`、`SampleSignalsAtTool.cs` | `channels` pin + `ambiguous channels` |
| `tests/PeakCan.Host.App.Tests/TestKit/TestSignalKeys.cs` | 新建：测试键 helper |

---

## Phase 1：实时信号主链路 + 证据选中 + Trace Top-20

### Task 1: 共享身份与通道标签基础

**Files:**
- Create: `src/PeakCan.Host.App/ViewModels/SignalRowKey.cs`
- Create: `src/PeakCan.Host.App/ViewModels/SignalLabelFormatter.cs`
- Create: `src/PeakCan.Host.App/Services/IChannelLabelResolver.cs`
- Create: `src/PeakCan.Host.App/Services/ChannelLabelResolver.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder.cs:629`（`IConnectedChannelsSource` 注册之后）
- Create: `tests/PeakCan.Host.App.Tests/Services/ChannelLabelResolverTests.cs`
- Create: `tests/PeakCan.Host.App.Tests/TestKit/TestSignalKeys.cs`

**Interfaces:**
- Consumes: `PeakCan.HIL.Core.ChannelId`（`readonly record struct ChannelId(ushort Handle)`，`ToString() => $"ch{Handle}"`）；`IConnectedChannelsSource.Current`（`IReadOnlyList<HilViewModel.ConnectedChannel>`，含 `ushort Handle`、`string Name`）。
- Produces:
  - `public readonly record struct SignalRowKey(ChannelId Channel, string Message, string Signal);`
  - `public static class SignalLabelFormatter { public static string Format(string signal, string channelLabel) => $"{signal} ({channelLabel})"; }`
  - `public interface IChannelLabelResolver { string Resolve(ChannelId channel); bool TryParse(string text, out ChannelId channel); }`
  - `public sealed class ChannelLabelResolver : IChannelLabelResolver`，`public static ChannelLabelResolver Fallback { get; }`，ctor `ChannelLabelResolver(IConnectedChannelsSource? connectedChannels = null)`。
  - DI 单例注册 `IChannelLabelResolver → ChannelLabelResolver`。

- [ ] **Step 1: 写失败测试**

`tests/PeakCan.Host.App.Tests/Services/ChannelLabelResolverTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.ViewModels;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

public sealed class ChannelLabelResolverTests
{
    private static ConnectedChannelsSource SourceWith(params (ushort Handle, string Name)[] items)
    {
        var source = new ConnectedChannelsSource();
        source.Publish(items
            .Select(i => new HilViewModel.ConnectedChannel(i.Handle, BaudRate.Can1Mbps, false, i.Name))
            .ToList());
        return source;
    }

    [Fact]
    public void Resolve_Prefers_Connection_Name()
    {
        var resolver = new ChannelLabelResolver(SourceWith((0x51, "USB1")));
        resolver.Resolve(new ChannelId(0x51)).Should().Be("USB1");
    }

    [Fact]
    public void Resolve_Falls_Back_To_Ch_Handle_When_Unnamed_Or_Unconnected()
    {
        var resolver = new ChannelLabelResolver(SourceWith((0x51, "")));
        resolver.Resolve(new ChannelId(0x51)).Should().Be("ch81");
        resolver.Resolve(new ChannelId(0x52)).Should().Be("ch82");
    }

    [Fact]
    public void Resolve_Without_Source_Falls_Back_To_Ch_Handle()
    {
        ChannelLabelResolver.Fallback.Resolve(new ChannelId(0x51)).Should().Be("ch81");
        ChannelLabelResolver.Fallback.Resolve(ChannelId.None).Should().Be("ch0",
            "handle 0 是合法通道，标签是 ch0 而不是空串");
    }

    [Fact]
    public void Resolve_Reflects_Renamed_Connection_On_Next_Call()
    {
        var source = SourceWith((0x51, "USB1"));
        var resolver = new ChannelLabelResolver(source);
        resolver.Resolve(new ChannelId(0x51)).Should().Be("USB1");

        source.Publish(new[]
        {
            new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "CAN-A"),
        });

        resolver.Resolve(new ChannelId(0x51)).Should().Be("CAN-A");
    }

    [Theory]
    [InlineData("81")]
    [InlineData("ch81")]
    [InlineData("CH81")]
    [InlineData("0x51")]
    [InlineData("USB1")]
    public void TryParse_Accepts_Handle_ChHex_And_Connection_Name(string text)
    {
        var resolver = new ChannelLabelResolver(SourceWith((0x51, "USB1")));
        resolver.TryParse(text, out var channel).Should().BeTrue();
        channel.Should().Be(new ChannelId(0x51));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ch99999")]
    [InlineData("0x10000")]
    [InlineData("no-such-channel")]
    [InlineData("-1")]
    public void TryParse_Rejects_Invalid_Text(string text)
    {
        var resolver = new ChannelLabelResolver(SourceWith((0x51, "USB1")));
        resolver.TryParse(text, out _).Should().BeFalse();
    }

    [Fact]
    public void TryParse_Rejects_Duplicate_Connection_Names()
    {
        var resolver = new ChannelLabelResolver(SourceWith((0x51, "USB1"), (0x52, "usb1")));
        resolver.TryParse("USB1", out _).Should().BeFalse("重名连接无法唯一解析");
    }

    [Fact]
    public void Format_Appends_Channel_Label()
        => SignalLabelFormatter.Format("Speed", "USB1").Should().Be("Speed (USB1)");
}
```

`tests/PeakCan.Host.App.Tests/TestKit/TestSignalKeys.cs`：

```csharp
using PeakCan.HIL.Core;
using PeakCan.Host.App.ViewModels;

namespace PeakCan.Host.App.Tests.TestKit;

/// <summary>测试用强类型信号键构造器（默认通道 0x51，与各测试夹具的帧一致）。</summary>
internal static class TestSignalKeys
{
    public const ushort DefaultChannel = 0x51;

    public static SignalRowKey Key(string message, string signal, ushort channel = DefaultChannel)
        => new(new ChannelId(channel), message, signal);
}
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ChannelLabelResolverTests"`
Expected: 编译失败（`ChannelLabelResolver` / `SignalLabelFormatter` / `SignalRowKey` 未定义）。

- [ ] **Step 3: 实现**

`src/PeakCan.Host.App/ViewModels/SignalRowKey.cs`：

```csharp
using PeakCan.HIL.Core;

namespace PeakCan.Host.App.ViewModels;

/// <summary>
/// 实时信号行的强类型身份：通道 + DBC 报文名 + 信号名。
/// <see cref="ChannelId.None"/>（handle 0）也是合法通道身份，不与其它通道合并。
/// </summary>
public readonly record struct SignalRowKey(
    ChannelId Channel,
    string Message,
    string Signal);
```

`src/PeakCan.Host.App/ViewModels/SignalLabelFormatter.cs`：

```csharp
namespace PeakCan.Host.App.ViewModels;

/// <summary>曲线图例 / 统计条 / CSV 表头共用的信号显示名。</summary>
public static class SignalLabelFormatter
{
    public static string Format(string signal, string channelLabel)
        => $"{signal} ({channelLabel})";
}
```

`src/PeakCan.Host.App/Services/IChannelLabelResolver.cs`：

```csharp
using PeakCan.HIL.Core;

namespace PeakCan.Host.App.Services;

/// <summary>通道显示标签解析与脚本侧通道参数解析。</summary>
public interface IChannelLabelResolver
{
    /// <summary>连接名优先，未连接/无名回退 <c>ch{Handle}</c>。</summary>
    string Resolve(ChannelId channel);

    /// <summary>接受十进制 handle、<c>ch{N}</c>、<c>0x{hex}</c>、连接名（忽略大小写）；重名或无法解析返回 false。</summary>
    bool TryParse(string text, out ChannelId channel);
}
```

`src/PeakCan.Host.App/Services/ChannelLabelResolver.cs`：

```csharp
using System.Globalization;
using PeakCan.HIL.Core;

namespace PeakCan.Host.App.Services;

/// <inheritdoc/>
public sealed class ChannelLabelResolver : IChannelLabelResolver
{
    private readonly IConnectedChannelsSource? _connectedChannels;

    /// <summary>无连接列表的回退实例（标签 = <c>ch{Handle}</c>，TryParse 只接受句柄/格式文本）。</summary>
    public static ChannelLabelResolver Fallback { get; } = new();

    public ChannelLabelResolver(IConnectedChannelsSource? connectedChannels = null)
    {
        _connectedChannels = connectedChannels;
    }

    public string Resolve(ChannelId channel)
    {
        if (_connectedChannels is not null)
        {
            foreach (var c in _connectedChannels.Current)
            {
                if (c.Handle == channel.Handle && !string.IsNullOrWhiteSpace(c.Name))
                    return c.Name;
            }
        }
        return channel.ToString();
    }

    public bool TryParse(string text, out ChannelId channel)
    {
        channel = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();

        if (ushort.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var dec))
        {
            channel = new ChannelId(dec);
            return true;
        }
        if (t.StartsWith("ch", StringComparison.OrdinalIgnoreCase)
            && ushort.TryParse(t.AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var ch))
        {
            channel = new ChannelId(ch);
            return true;
        }
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && ushort.TryParse(t.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
        {
            channel = new ChannelId(hex);
            return true;
        }
        if (_connectedChannels is not null)
        {
            ChannelId? found = null;
            foreach (var c in _connectedChannels.Current)
            {
                if (!string.Equals(c.Name, t, StringComparison.OrdinalIgnoreCase)) continue;
                if (found is not null) return false; // 重名歧义
                found = new ChannelId(c.Handle);
            }
            if (found is { } id)
            {
                channel = id;
                return true;
            }
        }
        return false;
    }
}
```

`src/PeakCan.Host.App/Composition/AppHostBuilder.cs` 在 `IConnectedChannelsSource` 注册（约 629 行）后追加：

```csharp
        // 信号通道标签解析（连接名优先，回退 ch{Handle}）；SignalViewModel / TraceViewModel /
        // DbcViewModel / DbcApi 通过可选构造参数注入，测试点不传时用 ChannelLabelResolver.Fallback。
        builder.Services.AddSingleton<PeakCan.Host.App.Services.IChannelLabelResolver,
            PeakCan.Host.App.Services.ChannelLabelResolver>();
```

- [ ] **Step 4: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ChannelLabelResolverTests"`
Expected: PASS（全部用例）。

---

### Task 2: 实时信号主链路 typed 化（SignalEntry / SignalViewModel / SignalChartViewModel / 视图同步 / 证据）

> 这是 Phase 1 的核心原子改动：`SignalChartViewModel`、`SignalViewModel`、`SignalEntry`、视图与定位器的签名互相调用，必须在同一 Task 内一起改完并迁移测试，否则整个测试项目无法编译。

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/SignalEntry.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/SignalViewModel.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/SignalViewModel/FrameIngestFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/SignalViewModel/FilterFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/SignalViewModel/SelectionFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/SignalViewModel/ChartFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/SignalChartViewModel.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/SignalChartViewModel/FrameIngestFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/SignalChartViewModel/SeriesManagementFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/SignalChartViewModel/StatisticsExportFlow.cs`
- Modify: `src/PeakCan.Host.App/Views/SignalDataView.xaml.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Context/SignalSelectionPublisher.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Context/EvidenceLocator.cs`
- Modify tests: `SignalViewModelTests.cs`、`SignalChartViewModelTests.cs`、`SignalDataViewSelectionSyncTests.cs`、`EvidenceLocatorTests.cs`、`SelectionOwnershipTests.cs`

**Interfaces:**
- Consumes: Task 1 的 `SignalRowKey`、`SignalLabelFormatter`、`IChannelLabelResolver`、`ChannelLabelResolver.Fallback`。
- Produces:
  - `SignalEntry.Channel: ChannelId`（init-only）、`SignalEntry.ChannelLabel: string`（可通知）、`SignalEntry.Key: SignalRowKey`。
  - `SignalViewModel(SignalChartViewModel? chartVm = null, IChannelLabelResolver? channelLabels = null)`。
  - `SignalViewModel.SelectedSignalKey: SignalRowKey?`；`FindByKey(SignalRowKey?)`、`SelectSignalByKey(SignalRowKey)`、`ExistsInLatest(SignalRowKey)`、`DescribeSignal(SignalRowKey)`、`OnSignalSelectionChanged(SignalRowKey, bool)`。
  - `SignalChartViewModel.AddSignal(SignalRowKey, string)`、`RemoveSignal(SignalRowKey)`、`AppendSample(SignalRowKey, double, ulong)`；`SignalStatistics(SignalRowKey Key, string DisplayName, double Min, double Max, double Average, int SampleCount)`。

- [ ] **Step 1: 先加多通道失败测试（`SignalViewModelTests.cs`）**

在 `SignalViewModelTests` 内追加 helper 与新测试（`MakeFrame` 固定 0x51，新增 `FrameOn`）：

```csharp
    private static CanFrame FrameOn(ushort channel, uint id, params byte[] data)
        => new(new CanId(id, FrameFormat.Standard), data, FrameFlags.None,
               new ChannelId(channel), Timestamp.FromMicroseconds(1_000_000UL));

    [Fact]
    public void Two_Channels_Same_Message_Signal_Create_Two_Rows()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0x51, 0x100, 0x10), msg); DrainPending_ForTest(vm);
        vm.ApplyFrame(FrameOn(0x52, 0x100, 0x20), msg); DrainPending_ForTest(vm);

        vm.Latest.Should().HaveCount(2);
        vm.Latest.Should().ContainSingle(e =>
            e.Channel == new ChannelId(0x51) && e.Physical == "16" && e.ChannelLabel == "ch81");
        vm.Latest.Should().ContainSingle(e =>
            e.Channel == new ChannelId(0x52) && e.Physical == "32" && e.ChannelLabel == "ch82");
    }

    [Fact]
    public void Channel_Handle_Zero_Is_Distinct_From_Other_Channels()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0, 0x100, 0x10), msg); DrainPending_ForTest(vm);
        vm.ApplyFrame(FrameOn(0x51, 0x100, 0x20), msg); DrainPending_ForTest(vm);

        vm.Latest.Should().HaveCount(2);
        vm.Latest.Should().ContainSingle(e =>
            e.Channel == ChannelId.None && e.ChannelLabel == "ch0");
    }

    [Fact]
    public void Pending_Buffer_Is_Keyed_By_Channel_Message_Signal()
    {
        var vm = new SignalViewModel();
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0x51, 0x100, 1), msg);
        vm.ApplyFrame(FrameOn(0x52, 0x100, 2), msg);
        vm.PendingBufferCount.Should().Be(2, "缓冲按 (Channel, Message, Signal) 合并");
    }

    private sealed class FixedLabels : IChannelLabelResolver
    {
        public string Resolve(ChannelId channel) => channel.Handle == 0x51 ? "USB1" : "USB2";
        public bool TryParse(string text, out ChannelId channel) { channel = default; return false; }
    }

    [Fact]
    public void DrainPending_Resolves_ChannelLabel_Through_Resolver()
    {
        var vm = new SignalViewModel(null, new FixedLabels());
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0x51, 0x100, 1), msg); DrainPending_ForTest(vm);
        vm.ApplyFrame(FrameOn(0x52, 0x100, 2), msg); DrainPending_ForTest(vm);

        vm.Latest.Single(e => e.Channel.Handle == 0x51).ChannelLabel.Should().Be("USB1");
        vm.Latest.Single(e => e.Channel.Handle == 0x52).ChannelLabel.Should().Be("USB2");
    }

    [Fact]
    public void DrainPending_Refreshes_ChannelLabel_After_Rename()
    {
        var channels = new ConnectedChannelsSource();
        channels.Publish(new[] { new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "USB1") });
        var vm = new SignalViewModel(null, new ChannelLabelResolver(channels));
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0x51, 0x100, 0x10), msg); DrainPending_ForTest(vm);
        vm.Latest.Single().ChannelLabel.Should().Be("USB1");

        channels.Publish(new[] { new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "CAN-A") });
        vm.ApplyFrame(FrameOn(0x51, 0x100, 0x11), msg); DrainPending_ForTest(vm);

        vm.Latest.Single().ChannelLabel.Should().Be("CAN-A");
    }

    [Fact]
    public void Search_Matches_ChannelLabel()
    {
        var vm = new SignalViewModel(null, new FixedLabels());
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0x51, 0x100, 1), msg); DrainPending_ForTest(vm);
        vm.ApplyFrame(FrameOn(0x52, 0x100, 2), msg); DrainPending_ForTest(vm);

        vm.SearchText = "USB2";

        vm.FilteredSignals.Should().ContainSingle().Which.Channel.Should().Be(new ChannelId(0x52));
    }

    [Fact]
    public void Selected_Key_Distinguishes_Channels()
    {
        var chartVm = new SignalChartViewModel();
        var vm = new SignalViewModel(chartVm);
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0x51, 0x100, 0x10), msg); DrainPending_ForTest(vm);
        vm.ApplyFrame(FrameOn(0x52, 0x100, 0x20), msg); DrainPending_ForTest(vm);

        var key52 = new SignalRowKey(new ChannelId(0x52), "M1", "Speed");
        vm.SelectSignalByKey(key52).Should().BeTrue();
        vm.SelectedSignalKey.Should().Be(key52);
        vm.FindByKey(key52)!.Physical.Should().Be("32");
        vm.DescribeSignal(key52).Should().Contain("ch82");
    }

    [Fact]
    public void Plot_Selection_Uses_Channel_Typed_Series()
    {
        var chartVm = new SignalChartViewModel();
        var vm = new SignalViewModel(chartVm);
        var msg = Msg(0x100, "M1", Sig("Speed"));
        vm.ApplyFrame(FrameOn(0x51, 0x100, 0x10), msg); DrainPending_ForTest(vm);
        vm.ApplyFrame(FrameOn(0x52, 0x100, 0x20), msg); DrainPending_ForTest(vm);

        vm.HandlePlotCheckboxClick(vm.Latest[0], isChecked: true);
        vm.HandlePlotCheckboxClick(vm.Latest[1], isChecked: true);

        chartVm.SignalCount.Should().Be(2, "两个通道的同名信号是两条独立曲线");
        chartVm.GetStatistics().Should().OnlyContain(s => s.DisplayName.Contains("(ch"));
    }
```

`SignalViewModelTests.cs` 顶部补 `using PeakCan.Host.App.Services;` 与 `using PeakCan.Host.App.Tests.TestKit;`；`SignalChartViewModelTests.cs` 顶部补 `using PeakCan.Host.App.Tests.TestKit;`；两个文件都追加 helper：

```csharp
    private static SignalRowKey K(string message, string signal) => TestSignalKeys.Key(message, signal);
```

并追加新测试：

```csharp
    [Fact]
    public void Two_Channels_Same_Signal_Are_Independent_Series()
    {
        var vm = new SignalChartViewModel();
        var a = new SignalRowKey(new ChannelId(0x51), "M1", "Speed");
        var b = new SignalRowKey(new ChannelId(0x52), "M1", "Speed");

        vm.AddSignal(a, "Speed (USB1)");
        vm.AddSignal(b, "Speed (USB2)");
        vm.AppendSample(a, 16, 1_000_000UL);
        vm.AppendSample(b, 32, 1_000_000UL);
        vm.DrainBufferForTest();

        vm.SignalCount.Should().Be(2);
        var stats = vm.GetStatistics();
        stats.Should().ContainSingle(s => s.Key == a && s.DisplayName == "Speed (USB1)" && s.Min == 16);
        stats.Should().ContainSingle(s => s.Key == b && s.DisplayName == "Speed (USB2)" && s.Min == 32);
    }

    [Fact]
    public void ExportToCsv_Writes_One_Column_Per_Channel_Series()
    {
        var vm = new SignalChartViewModel();
        var a = new SignalRowKey(new ChannelId(0x51), "M1", "Speed");
        var b = new SignalRowKey(new ChannelId(0x52), "M1", "Speed");
        vm.AddSignal(a, "Speed (USB1)");
        vm.AddSignal(b, "Speed (USB2)");
        vm.AppendSample(a, 16, 1_000_000UL);
        vm.AppendSample(b, 32, 1_000_000UL);
        vm.DrainBufferForTest();
        var path = Path.Combine(Path.GetTempPath(), $"chart-{Guid.NewGuid():N}.csv");
        try
        {
            vm.ExportToCsv(path);
            var header = File.ReadAllLines(path)[0];
            header.Should().Contain("Speed (USB1)").And.Contain("Speed (USB2)");
        }
        finally { if (File.Exists(path)) File.Delete(path); }
    }
```

`EvidenceLocatorTests.cs` 追加多通道反向定位测试（helper 用 `FrameOn`）：

```csharp
    private static CanFrame FrameOn(ushort channel, uint id, byte value)
        => new(new CanId(id, FrameFormat.Standard), new[] { value }, FrameFlags.None,
               new ChannelId(channel), Timestamp.FromMicroseconds(1_000_000UL));

    [Fact]
    public void Trace_Selection_Locates_Signal_Row_On_Evidence_Channel()
    {
        using var rig = NewRig(Doc(Msg(0x100, "M1", Sig("Speed"))));
        var msg = Msg(0x100, "M1", Sig("Speed"));
        rig.Signal.ApplyFrame(FrameOn(0x51, 0x100, 1), msg);
        rig.Signal.ApplyFrame(FrameOn(0x52, 0x100, 2), msg);
        rig.Signal.DrainPendingForTest();

        rig.Trace.SelectedEntry = Entry(0x100, 0x52, 1_000_000UL);

        rig.Signal.SelectedSignalKey.Should().Be(
            new SignalRowKey(new ChannelId(0x52), "M1", "Speed"),
            "反向定位必须选中证据通道对应的那一行");
    }
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SignalViewModelTests|FullyQualifiedName~SignalChartViewModelTests"`
Expected: 编译失败（`SignalEntry.Channel`、`SignalRowKey` 重载等未定义）。

- [ ] **Step 3: 实现 `SignalEntry`**

`src/PeakCan.Host.App/ViewModels/SignalEntry.cs`：顶部加 `using PeakCan.HIL.Core;`；把 `ChannelHandle` 属性/字段整段替换为：

```csharp
    /// <summary>来源帧的通道；行身份的一部分（init-only）。</summary>
    public ChannelId Channel { get; init; }

    /// <summary>行身份：通道 + 报文 + 信号。</summary>
    public SignalRowKey Key => new(Channel, Message, Signal);

    /// <summary>通道显示标签（连接名优先，回退 ch{Handle}）；由 DrainPending 在 UI 线程解析。</summary>
    public string ChannelLabel
    {
        get => _channelLabel;
        set => SetField(ref _channelLabel, value, nameof(ChannelLabel));
    }
    private string _channelLabel = "";
```

`UpdateFrom` 中删除 `ChannelHandle = source.ChannelHandle;`，加入 `ChannelLabel = source.ChannelLabel;`：

```csharp
    internal void UpdateFrom(SignalEntry source)
    {
        Raw = source.Raw;
        Physical = source.Physical;
        Unit = source.Unit;
        ValueTableName = source.ValueTableName;
        ChannelLabel = source.ChannelLabel;
        TimestampMicroseconds = source.TimestampMicroseconds;
        FrameIdRaw = source.FrameIdRaw;
        FrameIsExtended = source.FrameIsExtended;
    }
```

- [ ] **Step 4: 实现 `SignalViewModel` 主文件与 4 个 partial**

`SignalViewModel.cs`：
- 字段区加 `private readonly IChannelLabelResolver _channelLabels;`。
- 构造函数改为：

```csharp
    public SignalViewModel(SignalChartViewModel? chartVm = null, IChannelLabelResolver? channelLabels = null)
    {
        _chartVm = chartVm;
        _channelLabels = channelLabels ?? ChannelLabelResolver.Fallback;
        if (_chartVm is not null)
            _chartVm.PropertyChanged += OnChartVmPropertyChanged;
        _drainTimer = new System.Threading.Timer(
            _ => OnDrainTickProxy(),
            state: null,
            dueTime: DrainInterval,
            period: DrainInterval);
    }
```

`SignalViewModel/FrameIngestFlow.cs`：
- 缓冲字段改为：

```csharp
    private readonly Dictionary<SignalRowKey, SignalEntry> _pendingEntries = new();
    private readonly Dictionary<SignalRowKey, PendingChartSample> _pendingChartSamples = new();
```

- `ApplyFrame`：`var channelHandle = frame.Channel.Handle;` 改为 `var channel = frame.Channel;`；两处 `new SignalEntry` 的 `ChannelHandle = channelHandle,` 改为 `Channel = channel,`（不解析标签）。
- chartSamples 段改为：

```csharp
        List<(SignalRowKey Key, double Physical, ulong TimestampMicroseconds)>? chartSamples = null;
        if (_chartVm is not null)
        {
            chartSamples = new List<(SignalRowKey Key, double Physical, ulong TimestampMicroseconds)>(pending.Count);
            foreach (var entry in pending)
            {
                if (double.TryParse(entry.Physical, CultureInfo.InvariantCulture, out var phys))
                {
                    chartSamples.Add((entry.Key, phys, frame.Timestamp.TotalMicroseconds));
                }
            }
        }

        var samples = chartSamples;
        lock (_pendingLock)
        {
            foreach (var entry in pending)
                _pendingEntries[entry.Key] = entry;

            if (samples is not null)
            {
                foreach (var sample in samples)
                    _pendingChartSamples[sample.Key] =
                        new PendingChartSample(sample.Physical, sample.TimestampMicroseconds);
            }
        }
```

- `DrainPending` 改为（注意顺序：**先 `foreach (var entry in entries) entry.ChannelLabel = ...`，再 `ApplyEntries(entries)`**，保证新行加入 `Latest` 时标签已就绪、已有行 `UpdateFrom` 也能搬到新标签）：

```csharp
    private void DrainPending()
    {
        DrainCount++;

        SignalEntry[] entries;
        List<(SignalRowKey Key, double Physical, ulong TimestampMicroseconds)>? samples = null;
        lock (_pendingLock)
        {
            if (_pendingEntries.Count == 0 && _pendingChartSamples.Count == 0) return;
            entries = _pendingEntries.Values.ToArray();
            _pendingEntries.Clear();

            if (_pendingChartSamples.Count > 0)
            {
                samples = new List<(SignalRowKey Key, double Physical, ulong TimestampMicroseconds)>(
                    _pendingChartSamples.Count);
                foreach (var (key, sample) in _pendingChartSamples)
                    samples.Add((key, sample.Physical, sample.TimestampMicroseconds));
                _pendingChartSamples.Clear();
                samples.Sort(static (a, b) =>
                    a.TimestampMicroseconds.CompareTo(b.TimestampMicroseconds));
            }
        }

        foreach (var entry in entries)
            entry.ChannelLabel = _channelLabels.Resolve(entry.Channel);

        ApplyEntries(entries);

        if (_chartVm is not null && samples is not null)
        {
            foreach (var (key, physical, timestamp) in samples)
                _chartVm.AppendSample(key, physical, timestamp);
        }
    }
```

- `Upsert` 改为按 `entry.Key` 匹配：

```csharp
    private void Upsert(SignalEntry entry)
    {
        for (var i = 0; i < Latest.Count; i++)
        {
            if (Latest[i].Key == entry.Key)
            {
                Latest[i].UpdateFrom(entry);
                return;
            }
        }
        Latest.Add(entry);
    }
```

`SignalViewModel/FilterFlow.cs`：
- `ApplyFilter` 可见性条件加通道标签匹配：

```csharp
            if (pattern.Length == 0
                || e.Message.AsSpan().Contains(pattern, StringComparison.OrdinalIgnoreCase)
                || e.Signal.AsSpan().Contains(pattern, StringComparison.OrdinalIgnoreCase)
                || e.ChannelLabel.AsSpan().Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                visible.Add(e);
            }
```

- `SameKeysInOrder` 改为：

```csharp
    private static bool SameKeysInOrder(
        IReadOnlyList<SignalEntry> a, IReadOnlyList<SignalEntry> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i].Key != b[i].Key) return false;
        }
        return true;
    }
```

`SignalViewModel/SelectionFlow.cs`：
- `_selectedSignalKey` 类型改为 `SignalRowKey?`。
- `FindByKey` / `SelectSignalByKey` / `ExistsInLatest` / `DescribeSignal` / `OnSignalSelectionChanged` / `HandlePlotCheckboxClick` 整段替换为：

```csharp
    public SignalEntry? FindByKey(SignalRowKey? key)
    {
        if (key is not { } k) return null;
        foreach (var e in FilteredSignals)
            if (e.Key == k) return e;
        return null;
    }

    public bool SelectSignalByKey(SignalRowKey key)
    {
        foreach (var e in FilteredSignals)
        {
            if (e.Key != key) continue;
            SelectedSignalKey = key;
            return true;
        }
        return false;
    }

    public bool ExistsInLatest(SignalRowKey key)
    {
        foreach (var e in Latest)
            if (e.Key == key) return true;
        return false;
    }

    /// <summary>定位/失败文案用的信号显示名（含通道标签）。</summary>
    public string DescribeSignal(SignalRowKey key)
        => $"{key.Message}.{key.Signal} ({_channelLabels.Resolve(key.Channel)})";

    public void OnSignalSelectionChanged(SignalRowKey key, bool isSelected)
    {
        if (_chartVm is null) return;
        var displayName = SignalLabelFormatter.Format(key.Signal, _channelLabels.Resolve(key.Channel));
        if (isSelected)
            _chartVm.AddSignal(key, displayName);
        else
            _chartVm.RemoveSignal(key);
    }

    public void HandlePlotCheckboxClick(SignalEntry entry, bool isChecked)
        => OnSignalSelectionChanged(entry.Key, isChecked);
```

`SignalViewModel/ChartFlow.cs` 的 `PlotAll` 中 `_chartVm.AddSignal(...)` 改为：

```csharp
                _chartVm.AddSignal(entry.Key,
                    SignalLabelFormatter.Format(entry.Signal, _channelLabels.Resolve(entry.Channel)));
```

- [ ] **Step 5: 实现 `SignalChartViewModel` typed 化**

`SignalChartViewModel.cs`：
- `SignalStatistics` 改为：

```csharp
    public sealed record SignalStatistics(
        SignalRowKey Key,
        string DisplayName,
        double Min,
        double Max,
        double Average,
        int SampleCount);
```

- 四个字典改为：

```csharp
    private readonly Dictionary<SignalRowKey, LineSeries> _seriesByKey = new();
    private readonly Dictionary<SignalRowKey, string> _displayNames = new();
    private readonly Dictionary<SignalRowKey, int> _colorIndex = new();
    private readonly Dictionary<SignalRowKey, (double x, double y)> _pendingPoints = new();
```

`SignalChartViewModel/FrameIngestFlow.cs`：
- `AppendSample(SignalRowKey signalKey, double physicalValue, ulong timestampMicroseconds)`。
- `OnRenderTick` 的 snapshot 改为 `var snapshot = new List<(SignalRowKey key, double x, double y)>(_pendingPoints.Count);`。

`SignalChartViewModel/SeriesManagementFlow.cs`：
- `AddSignal(SignalRowKey signalKey, string displayName)`、`RemoveSignal(SignalRowKey signalKey)`。

`SignalChartViewModel/StatisticsExportFlow.cs`：
- `GetStatistics` 里 `new SignalStatistics(key, ...)` 的 `key` 现在是 `SignalRowKey`。
- `ExportToCsv` 的 lookup 改为 `var lookup = new Dictionary<SignalRowKey, Dictionary<double, double>>(signals.Count);`。

- [ ] **Step 6: 更新视图与证据调用点**

`Views/SignalDataView.xaml.cs`：
- `OnCellEditEnding`：`vm.OnSignalSelectionChanged(entry.Message, entry.Signal, entry.IsSelected);` → `vm.OnSignalSelectionChanged(entry.Key, entry.IsSelected);`
- `OnSignalSelectionChanged` 选中分支：`vm.SelectedSignalKey = (entry.Message, entry.Signal);` → `vm.SelectedSignalKey = entry.Key;`
- null 分支：`if (vm.SelectedSignalKey is { } key && !vm.ExistsInLatest(key.Message, key.Signal))` → `if (vm.SelectedSignalKey is { } key && !vm.ExistsInLatest(key))`
- `SyncSelectionToKey` 的 `vm.FindByKey(vm.SelectedSignalKey)` 不变（类型已跟随）。

`Workspace/Context/SignalSelectionPublisher.cs`：
- `if (_vm.FindByKey(key) is not { } row)` 内部改为：

```csharp
        if (_vm.FindByKey(key) is not { } row)
        {
            var desc = _vm.DescribeSignal(key);
            _context.ReportLocateFailure(
                _vm.ExistsInLatest(key)
                    ? $"信号 {desc} 被搜索过滤掉，不在当前表格中"
                    : $"信号 {desc} 已不存在（DBC 可能已更换）");
            return;
        }
```

- `EvidenceRef` 构造的 `ChannelHandle: row.ChannelHandle,` 改为 `ChannelHandle: row.Channel.Handle,`；`MessageName` / `SignalName` 仍取 `key.Message` / `key.Signal`。

`Workspace/Context/EvidenceLocator.cs`：
- 顶部加 `using PeakCan.HIL.Core;`。
- `LocateSignal` 中从 `var signalName = message.Signals[0].Name;` 到失败文案段替换为：

```csharp
        var channel = new ChannelId(evidence.ChannelHandle);
        var signalName = string.IsNullOrEmpty(evidence.SignalName)
            ? message.Signals[0].Name
            : evidence.SignalName;
        var rowKey = new SignalRowKey(channel, message.Name, signalName);

        bool found = false;
        _context.SuppressBroadcast(() => found = _signal.SelectSignalByKey(rowKey));

        if (!found)
        {
            var desc = _signal.DescribeSignal(rowKey);
            ReportFailure(
                _signal.ExistsInLatest(rowKey)
                    ? $"信号 {desc} 被搜索过滤掉，不在当前表格中"
                    : $"信号 {desc} 尚未出现在表格中（可能还没收到对应帧）",
                trace);
            return;
        }
```

- [ ] **Step 7: 迁移既有测试（机械替换）**

在测试项目受影响文件顶部补 `using PeakCan.Host.App.Tests.TestKit;`（`SignalViewModelTests.cs`、`SignalChartViewModelTests.cs`、`SignalDataViewSelectionSyncTests.cs`、`EvidenceLocatorTests.cs`），然后按下表替换：

| 旧写法 | 新写法 |
|---|---|
| `new SignalEntry { ..., ChannelHandle = X, ... }` | `new SignalEntry { ..., Channel = new ChannelId(X), ... }` |
| `e.ChannelHandle` | `e.Channel.Handle` |
| `vm.SelectedSignalKey = ("M1", "Speed")`（帧通道 0x51 的测试） | `vm.SelectedSignalKey = TestSignalKeys.Key("M1", "Speed")` |
| `vm.SelectedSignalKey.Should().Be(("M1", "Speed"))` | `.Should().Be(TestSignalKeys.Key("M1", "Speed"))` |
| `vm.OnSignalSelectionChanged("M1", "Speed", true)` | `vm.OnSignalSelectionChanged(TestSignalKeys.Key("M1", "Speed"), true)` |
| `vm.SelectSignalByKey("M1", "Rpm")` | `vm.SelectSignalByKey(TestSignalKeys.Key("M1", "Rpm"))` |
| `chartVm.AddSignal("M1.Speed", "Speed")` | `chartVm.AddSignal(K("M1", "Speed"), "Speed")` |
| `chartVm.RemoveSignal("M1.Speed")` / `chartVm.RemoveSignal("NoSuch.Signal")` | `chartVm.RemoveSignal(K("M1", "Speed"))` / `K("NoSuch", "Signal")` |
| `chartVm.AppendSample("M1.Speed", v, ts)` | `chartVm.AppendSample(K("M1", "Speed"), v, ts)` |
| `stats[0].SignalKey.Should().Be("M1.Speed")` | `stats[0].Key.Should().Be(K("M1", "Speed"))` |

特殊项：
- `SelectionOwnershipTests.Rig()` 中 `ChannelHandle = 1` → `Channel = new ChannelId(1)`；该文件里的 `("M1", "S1")` 键改为 `new SignalRowKey(new ChannelId(1), "M1", "S1")`（或 `TestSignalKeys.Key("M1", "S1", channel: 1)`）。
- `SignalViewModelTests.ApplyFrame_Carries_Frame_Identity_Into_Entry`：第二帧改用同一通道 `new ChannelId(0x51)`（原测试用 0x52 验证原地更新，在新身份下 0x52 会变成新行——`Channel` 是 init 属性，跨通道必然是不同行；同通道行对象仍跨 drain 稳定），断言改为 `e.Channel.Handle.Should().Be(0x51);` 与 `same.Channel.Handle.Should().Be(0x51);`；跨通道分行由 `Two_Channels_Same_Message_Signal_Create_Two_Rows` 覆盖。
- `SignalViewModelClickHandlerTests` 里的 `new SignalEntry { Message = "M2", Signal = "S2" }` 不需要改（默认 `ChannelId.None`，`HandlePlotCheckboxClick` 用 `entry.Key`）。

迁移后自查命令（只查引用，不跑测试）：

Run: `grep -rn "ChannelHandle\s*=" tests/PeakCan.Host.App.Tests --include=*.cs` 与 `grep -rn "SelectedSignalKey\s*=\s*(\"" tests/PeakCan.Host.App.Tests --include=*.cs`
Expected: 无命中（除 `EvidenceRef`/UDS 相关）。

- [ ] **Step 8: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SignalViewModelTests|FullyQualifiedName~SignalChartViewModelTests|FullyQualifiedName~SignalViewModelClickHandlerTests|FullyQualifiedName~SignalDataViewSelectionSyncTests|FullyQualifiedName~EvidenceLocatorTests|FullyQualifiedName~SelectionOwnershipTests"`
Expected: PASS。

---

### Task 3: SignalDataView 通道列

**Files:**
- Modify: `src/PeakCan.Host.App/Views/SignalDataView.xaml:74`（「信号」列之后）
- Modify: `tests/PeakCan.Host.App.Tests/Views/SignalDataViewLayoutTests.cs`

**Interfaces:**
- Consumes: `SignalEntry.ChannelLabel`（Task 2）。
- Produces: 信号表格新增「通道」列（`Binding="{Binding ChannelLabel}"`，`Width="90"`）。

- [ ] **Step 1: 写失败测试**

`SignalDataViewLayoutTests.cs` 追加：

```csharp
    [Fact]
    public void Data_View_Has_Channel_Column()
    {
        var grid = LoadXaml().Descendants(P + "DataGrid")
            .Single(d => (string?)d.Attribute("ItemsSource") == "{Binding FilteredSignals}");

        grid.Descendants(P + "DataGridTextColumn")
            .Should().Contain(c => (string?)c.Attribute("Header") == "通道"
                && (string?)c.Attribute("Binding") == "{Binding ChannelLabel}",
                "信号表格必须始终显示通道列");
    }
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SignalDataViewLayoutTests"`
Expected: FAIL（找不到「通道」列）。

- [ ] **Step 3: 实现**

`src/PeakCan.Host.App/Views/SignalDataView.xaml` 在 `<DataGridTextColumn Header="信号" ... />` 之后插入：

```xml
                    <DataGridTextColumn Header="通道" Binding="{Binding ChannelLabel}" Width="90" />
```

- [ ] **Step 4: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SignalDataViewLayoutTests|FullyQualifiedName~SignalDataViewSelectionSyncTests"`
Expected: PASS。

---

### Task 4: Trace Top-20 按通道统计

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewModel.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewModel/ReceptionFlow.cs:113-115`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewModel/HighlightFilterFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewModel/StatsFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewModel/MessageIdStatRow.cs`
- Modify: `src/PeakCan.Host.App/Views/TraceView.xaml:507-512`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/ViewModelsBatch2Flow.cs:254`
- Modify: `src/PeakCan.Host.App/Services/Trace/TraceInstanceFactory.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder.cs`（`TraceInstanceFactory` 工厂调用处）
- Modify: `tests/PeakCan.Host.App.Tests/ViewModels/TraceStatsTests.cs`

**Interfaces:**
- Consumes: `IChannelLabelResolver`、`ChannelLabelResolver.Fallback`（Task 1）；`ChannelFilter: ChannelId?`（既有）。
- Produces:
  - `MessageIdStat(string IdHex, uint RawId, bool IsExtended, long Count, double Percent, ushort ChannelHandle, string ChannelLabel)`。
  - `TraceViewModel(DbcService? dbc, IChannelLabelResolver? channelLabels = null)`。
  - `MessageIdStatRow.ChannelHandle: ushort`、`MessageIdStatRow.ChannelLabel: string`。
  - `TraceInstanceFactory(DbcService dbc, SecOcBadgeJoiner? secOcJoiner, TraceInstanceHub hub, TraceViewModel primary, IChannelLabelResolver? channelLabels = null)`。

- [ ] **Step 1: 写失败测试**

`TraceStatsTests.cs` 追加 helper 与测试：

```csharp
    private static CanFrame FrameOn(ushort channel, uint id = 0x100,
        FrameFormat format = FrameFormat.Standard)
        => new(new CanId(id, format), new byte[1], FrameFlags.None,
            new ChannelId(channel), Timestamp.FromMicroseconds(1_000_000UL));

    [Fact]
    public void Stats_Splits_Same_Id_By_Channel()
    {
        var vm = new TraceViewModel();
        vm.AppendBatchCore(new[] { FrameOn(0x51), FrameOn(0x52), FrameOn(0x52) });
        vm.StatsExpanded = true;

        vm.StatsRows.Should().HaveCount(2, "Top-20 必须按 (通道, ID, 格式) 分行");
        var c51 = vm.StatsRows.Single(r => r.ChannelHandle == 0x51);
        c51.Count.Should().Be(1);
        c51.ChannelLabel.Should().Be("ch81");
        vm.StatsRows.Single(r => r.ChannelHandle == 0x52).Count.Should().Be(2);
    }

    [Fact]
    public void SetFilterToId_Also_Sets_ChannelFilter()
    {
        var vm = new TraceViewModel();
        vm.AppendBatchCore(new[] { FrameOn(0x51), FrameOn(0x52) });
        vm.StatsExpanded = true;
        var row = vm.StatsRows.Single(r => r.ChannelHandle == 0x52);

        vm.SetFilterToIdCommand.Execute(row);

        vm.ChannelFilter.Should().Be(new ChannelId(0x52));
        vm.IdListText.Should().Be("0x100");
    }
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceStatsTests"`
Expected: 编译失败（`MessageIdStatRow.ChannelHandle` / `ChannelLabel` 未定义）。

- [ ] **Step 3: 实现**

`TraceViewModel.cs`：
- `MessageIdStat` 改为：

```csharp
public sealed record MessageIdStat(
    string IdHex,
    uint RawId,
    bool IsExtended,
    long Count,
    double Percent,
    ushort ChannelHandle,
    string ChannelLabel);
```

- 字段区：

```csharp
    private readonly IChannelLabelResolver _channelLabels;
    private readonly Dictionary<(ushort ChannelHandle, uint RawId, bool IsExtended), long> _messageCounts = new();
```

- 构造函数：

```csharp
    public TraceViewModel(DbcService? dbc, IChannelLabelResolver? channelLabels = null)
    {
        _channelLabels = channelLabels ?? ChannelLabelResolver.Fallback;
        EntriesView = new System.Windows.Data.ListCollectionView(Entries);
        UpdateStatusText();
        if (dbc is not null) BindDbc(dbc);
    }
```

`ReceptionFlow.cs:114-115` 改为：

```csharp
            var statKey = (f.Channel.Handle, f.Id.Raw, f.Id.IsExtended);
            _messageCounts[statKey] = _messageCounts.GetValueOrDefault(statKey) + 1;
```

`HighlightFilterFlow.cs` 的 `GetMessageIdStats` 的 `Select` 改为：

```csharp
            .Select(kv => new MessageIdStat(
                $"0x{kv.Key.RawId:X}",
                kv.Key.RawId,
                kv.Key.IsExtended,
                kv.Value,
                100.0 * kv.Value / TotalFrameCount,
                kv.Key.ChannelHandle,
                _channelLabels.Resolve(new ChannelId(kv.Key.ChannelHandle))))
```

`MessageIdStatRow.cs` 加两个 init 属性：

```csharp
    /// <summary>来源帧通道句柄；与 <see cref="IsExtended"/> 一样是行身份的一部分。</summary>
    public ushort ChannelHandle { get; init; }

    /// <summary>通道显示标签（连接名优先，回退 ch{Handle}）。</summary>
    public string ChannelLabel { get; init; } = "";
```

`StatsFlow.cs`：
- `RefreshStats` 重建分支的 `new MessageIdStatRow` 加：

```csharp
                ChannelHandle = s.ChannelHandle,
                ChannelLabel = s.ChannelLabel,
```

- `SameIdsInOrder` 加通道比较：

```csharp
            if (!string.Equals(StatsRows[i].IdHex, stats[i].IdHex, StringComparison.Ordinal)
                || StatsRows[i].IsExtended != stats[i].IsExtended
                || StatsRows[i].ChannelHandle != stats[i].ChannelHandle)
                return false;
```

- `SetFilterToId` 末尾改为：

```csharp
        DbcMessageName = "";
        ExcludeMatch = false;
        IdListText = row.IdHex; // 触发 OnIdListTextChanged → TryRebuildSpec
        ChannelFilter = new ChannelId(row.ChannelHandle); // 同时按 ID 与通道过滤
```

`Views/TraceView.xaml` 统计 DataGrid 在 ID 列之后加：

```xml
                        <DataGridTextColumn Header="通道" Binding="{Binding ChannelLabel}" Width="80" />
```

`ViewModelsBatch2Flow.cs:254` 工厂改为：

```csharp
            var vm = new TraceViewModel(
                sp.GetRequiredService<DbcService>(),
                sp.GetRequiredService<PeakCan.Host.App.Services.IChannelLabelResolver>());
```

`TraceInstanceFactory.cs`：字段 `private readonly IChannelLabelResolver? _channelLabels;`；ctor 末尾加 `IChannelLabelResolver? channelLabels = null` 并赋值；`Create` 中 `var vm = new TraceViewModel(_dbc);` 改为 `var vm = new TraceViewModel(_dbc, _channelLabels);`。

`AppHostBuilder.cs` 中 `new TraceInstanceFactory(...)` 工厂调用（约 680 行附近）把最后一行参数由：

```csharp
            sp.GetRequiredService<TraceViewModel>()));
```

改为：

```csharp
            sp.GetRequiredService<TraceViewModel>(),
            sp.GetRequiredService<PeakCan.Host.App.Services.IChannelLabelResolver>()));
```

- [ ] **Step 4: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceStatsTests|FullyQualifiedName~TraceViewModelTests"`
Expected: PASS。

---

### Task 5: Phase 1 定向回归

**Files:** 无代码改动（验证任务）。

- [ ] **Step 1: 运行 Phase 1 全部相关测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ChannelLabelResolverTests|FullyQualifiedName~SignalViewModelTests|FullyQualifiedName~SignalChartViewModelTests|FullyQualifiedName~SignalViewModelClickHandlerTests|FullyQualifiedName~SignalDataViewSelectionSyncTests|FullyQualifiedName~SignalDataViewLayoutTests|FullyQualifiedName~EvidenceLocatorTests|FullyQualifiedName~SelectionOwnershipTests|FullyQualifiedName~TraceStatsTests|FullyQualifiedName~TraceViewModelTests"`
Expected: PASS。若有失败，先修复再进入 Phase 2。

---

## Phase 2：DBC 实时面板 + 脚本 `DbcApi`

### Task 6: `LiveFrameSlot` 多通道 + DBC 实时面板通道选择器

**Files:**
- Modify: `src/PeakCan.Host.App/Services/LiveFrameSlot.cs`
- Modify: `src/PeakCan.Host.App/Services/DbcDecodeBackgroundService.cs:189`
- Create: `src/PeakCan.Host.App/ViewModels/LiveChannelChoice.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/DbcViewModel.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/DbcViewModel/LiveFlow.partial.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/DbcViewModel/LayoutFlow.partial.cs`
- Modify: `src/PeakCan.Host.App/Views/DbcView.xaml:80`
- Modify tests: `tests/PeakCan.Host.App.Tests/Services/LiveFrameSlotTests.cs`、`tests/PeakCan.Host.App.Tests/Services/DbcDecodeBackgroundServiceTests.cs`、`tests/PeakCan.Host.App.Tests/ViewModels/DbcLayoutViewModelTests.cs`

**Interfaces:**
- Consumes: `IConnectedChannelsSource`、`IChannelLabelResolver`（Task 1）、`ChannelId`。
- Produces:
  - `LiveFrameSlot.SetTarget(ChannelId channel, uint messageId)`、`ClearTarget()`、`Publish(ChannelId channel, uint messageId, ReadOnlySpan<byte> data)`、`TryRead(ChannelId channel, uint messageId, out LiveFramePayload payload)`、`TryGetLastChannel(uint messageId, out ChannelId channel)`、`Clear()`。
  - `LiveFramePayload(ReadOnlyMemory<byte> Data, long Sequence, ChannelId Channel)`。
  - `public sealed record LiveChannelChoice(ChannelId Channel, string Label);`
  - `DbcViewModel(DbcService svc, SignalViewModel signals, ILogger<DbcViewModel> logger, IFileDialogService? fileDialog = null, IShellLauncher? shellLauncher = null, Func<string>? logDirectoryProvider = null, LiveFrameSlot? liveSlot = null, IConnectedChannelsSource? connectedChannels = null, IChannelLabelResolver? channelLabels = null)`。
  - `DbcViewModel.LiveChannelChoices`、`SelectedLiveChannel`、`LiveChannelHint`。

- [ ] **Step 1: 写失败测试**

重写 `tests/PeakCan.Host.App.Tests/Services/LiveFrameSlotTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

/// <summary>
/// 多通道单槽缓存契约：按 (ChannelId, messageId) 寻址；只缓存目标通道+消息的最新帧；
/// 同时记录每条消息最近收到帧的通道（供 DBC 面板默认选择）。
/// </summary>
public class LiveFrameSlotTests
{
    private static readonly ChannelId Ch51 = new(0x51);
    private static readonly ChannelId Ch52 = new(0x52);
    private static readonly byte[] TwoBytePayload = { 0x11, 0x22 };
    private static readonly byte[] OneBytePayload = { 0xAA };

    private static LiveFrameSlot NewTargetedSlot(uint id, ChannelId? channel = null)
    {
        var slot = new LiveFrameSlot();
        slot.SetTarget(channel ?? Ch51, id);
        return slot;
    }

    [Fact]
    public void Publish_Without_Target_Keeps_Slot_Empty()
    {
        var slot = new LiveFrameSlot();
        slot.Publish(Ch51, 0x100, TwoBytePayload);
        slot.TryRead(Ch51, 0x100, out _).Should().BeFalse("没有选中消息时后台 worker 不应缓存任何帧");
    }

    [Fact]
    public void Publish_For_Other_Message_Is_Ignored()
    {
        var slot = NewTargetedSlot(0x100);
        slot.Publish(Ch51, 0x200, TwoBytePayload);
        slot.TryRead(Ch51, 0x100, out _).Should().BeFalse();
    }

    [Fact]
    public void Publish_For_Other_Channel_Is_Ignored()
    {
        var slot = NewTargetedSlot(0x100, Ch51);
        slot.Publish(Ch52, 0x100, TwoBytePayload);
        slot.TryRead(Ch51, 0x100, out _).Should().BeFalse();
        slot.TryRead(Ch52, 0x100, out _).Should().BeFalse("目标固定在 Ch51");
    }

    [Fact]
    public void Two_Channels_Same_Message_Are_Isolated()
    {
        var slot = NewTargetedSlot(0x100, Ch51);
        slot.Publish(Ch51, 0x100, OneBytePayload);
        slot.Publish(Ch52, 0x100, TwoBytePayload);

        slot.TryRead(Ch51, 0x100, out var a).Should().BeTrue();
        a.Data.Span.ToArray().Should().Equal(OneBytePayload);
        a.Channel.Should().Be(Ch51);
        slot.TryRead(Ch52, 0x100, out _).Should().BeFalse();
    }

    [Fact]
    public void Publish_Stores_Latest_Payload_For_Target()
    {
        var slot = NewTargetedSlot(0x100);
        slot.Publish(Ch51, 0x100, TwoBytePayload);
        slot.Publish(Ch51, 0x100, OneBytePayload);

        slot.TryRead(Ch51, 0x100, out var payload).Should().BeTrue();
        payload.Data.Span.ToArray().Should().Equal(OneBytePayload);
        payload.Sequence.Should().BeGreaterThan(0);
    }

    [Fact]
    public void Second_Publish_Has_Higher_Sequence()
    {
        var slot = NewTargetedSlot(0x100);
        slot.Publish(Ch51, 0x100, TwoBytePayload);
        slot.TryRead(Ch51, 0x100, out var first).Should().BeTrue();

        slot.Publish(Ch51, 0x100, OneBytePayload);
        slot.TryRead(Ch51, 0x100, out var second).Should().BeTrue();

        second.Sequence.Should().BeGreaterThan(first.Sequence);
    }

    [Fact]
    public void Publish_Copies_The_Caller_Buffer()
    {
        var slot = NewTargetedSlot(0x100);
        var source = new byte[] { 0x01, 0x02 };
        slot.Publish(Ch51, 0x100, source);
        source[0] = 0xFF;

        slot.TryRead(Ch51, 0x100, out var payload).Should().BeTrue();
        payload.Data.Span[0].Should().Be(0x01, "SDK 的缓冲区可能在 OnFrame 返回后被复用");
    }

    [Fact]
    public void Target_Change_Drops_The_Previous_Message_Payload()
    {
        var slot = NewTargetedSlot(0x100);
        slot.Publish(Ch51, 0x100, TwoBytePayload);

        slot.SetTarget(Ch51, 0x200);

        slot.TryRead(Ch51, 0x100, out _).Should().BeFalse("切到另一条消息时不能把上一条的帧喂给新消息");
        slot.TryRead(Ch51, 0x200, out _).Should().BeFalse("新目标还没收到帧");
    }

    [Fact]
    public void Target_Change_To_Other_Channel_Drops_Payload()
    {
        var slot = NewTargetedSlot(0x100, Ch51);
        slot.Publish(Ch51, 0x100, TwoBytePayload);

        slot.SetTarget(Ch52, 0x100);

        slot.TryRead(Ch52, 0x100, out _).Should().BeFalse("切通道同样不能沿用旧载荷");
    }

    [Fact]
    public void ClearTarget_Drops_Payload_But_Keeps_LastChannel()
    {
        var slot = NewTargetedSlot(0x100);
        slot.Publish(Ch51, 0x100, TwoBytePayload);

        slot.ClearTarget();

        slot.TryRead(Ch51, 0x100, out _).Should().BeFalse();
        slot.TryGetLastChannel(0x100, out var last).Should().BeTrue();
        last.Should().Be(Ch51);
    }

    [Fact]
    public void Clear_Drops_Payload_Target_And_LastChannel()
    {
        var slot = NewTargetedSlot(0x100);
        slot.Publish(Ch51, 0x100, TwoBytePayload);

        slot.Clear();

        slot.TryRead(Ch51, 0x100, out _).Should().BeFalse();
        slot.TryGetLastChannel(0x100, out _).Should().BeFalse();
    }

    [Fact]
    public void TryGetLastChannel_Records_Most_Recent_Channel_Even_Without_Target()
    {
        var slot = new LiveFrameSlot();
        slot.Publish(Ch51, 0x100, OneBytePayload);
        slot.TryGetLastChannel(0x100, out var first).Should().BeTrue();
        first.Should().Be(Ch51);

        slot.Publish(Ch52, 0x100, TwoBytePayload);
        slot.TryGetLastChannel(0x100, out var last).Should().BeTrue();
        last.Should().Be(Ch52);
    }

    [Fact]
    public void Sixty_Four_Byte_Payload_Is_Preserved()
    {
        var slot = NewTargetedSlot(0x100);
        var buffer = new byte[64];
        buffer[63] = 0x80;
        slot.Publish(Ch51, 0x100, buffer);

        slot.TryRead(Ch51, 0x100, out var payload).Should().BeTrue();
        payload.Data.Length.Should().Be(64);
        payload.Data.Span[63].Should().Be(0x80);
    }
}
```

`DbcDecodeBackgroundServiceTests.cs` 追加多通道发布测试：

```csharp
    [Fact]
    public async Task Matching_Frames_On_Two_Channels_Are_Cached_Per_Channel()
    {
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(DocWithOneSignal());
        var slot = new LiveFrameSlot();
        slot.SetTarget(new ChannelId(0x52), 0x100);
        var svc = new DbcDecodeBackgroundService(
            dbc, new SignalViewModel(), new TraceViewModel(), slot,
            NullLogger<DbcDecodeBackgroundService>.Instance);

        using var startCts = new System.Threading.CancellationTokenSource();
        await svc.StartAsync(startCts.Token);
        try
        {
            svc.OnFrame(new CanFrame(
                new CanId(0x100, FrameFormat.Standard), new byte[] { 0x11 }, FrameFlags.None,
                new ChannelId(0x51), Timestamp.FromMicroseconds(0)));
            svc.OnFrame(new CanFrame(
                new CanId(0x100, FrameFormat.Standard), new byte[] { 0x22 }, FrameFlags.None,
                new ChannelId(0x52), Timestamp.FromMicroseconds(1)));

            LiveFramePayload payload = default;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!slot.TryRead(new ChannelId(0x52), 0x100, out payload) && DateTime.UtcNow < deadline)
                await Task.Delay(20);

            slot.TryRead(new ChannelId(0x52), 0x100, out payload).Should().BeTrue();
            payload.Data.Span.ToArray().Should().Equal(new byte[] { 0x22 }, "只缓存目标通道的帧");
            payload.Channel.Should().Be(new ChannelId(0x52));
            slot.TryGetLastChannel(0x100, out var last).Should().BeTrue();
            last.Should().Be(new ChannelId(0x52));
        }
        finally { await svc.StopAsync(CancellationToken.None); }
    }
```

`DbcLayoutViewModelTests.cs` 追加 helper、默认通道与测试：

```csharp
    private static readonly ChannelId DefaultChannel = new(0x51);

    private static ConnectedChannelsSource NewChannels(params (ushort Handle, string Name)[] items)
    {
        var source = new ConnectedChannelsSource();
        source.Publish(items
            .Select(i => new HilViewModel.ConnectedChannel(i.Handle, BaudRate.Can1Mbps, false, i.Name))
            .ToList());
        return source;
    }

    private static DbcViewModel NewVm(
        out DbcService svc, LiveFrameSlot? liveSlot = null, IConnectedChannelsSource? channels = null)
    {
        svc = new DbcService(NullLogger<DbcService>.Instance);
        channels ??= NewChannels((0x51, "USB1"));
        return new DbcViewModel(
            svc, new SignalViewModel(), NullLogger<DbcViewModel>.Instance,
            liveSlot: liveSlot, connectedChannels: channels,
            channelLabels: new ChannelLabelResolver(channels));
    }

    [Fact]
    public void Live_Channel_Defaults_To_Last_Channel_That_Received_Message()
    {
        var slot = new LiveFrameSlot();
        var channels = NewChannels((0x51, "USB1"), (0x52, "USB2"));
        using var vm = NewVm(out var svc, slot, channels);
        RaiseLoaded(svc, SimpleMessage());
        slot.Publish(new ChannelId(0x52), 0x100, new byte[] { 0x05 });

        vm.SelectedMessage = vm.Messages.Single();

        vm.SelectedLiveChannel!.Channel.Should().Be(new ChannelId(0x52));
        vm.LiveChannelChoices.Select(c => c.Label).Should().Equal("USB1", "USB2");
    }

    [Fact]
    public void Switching_Live_Channel_Reads_That_Channels_Frame()
    {
        var slot = new LiveFrameSlot();
        var channels = NewChannels((0x51, "USB1"), (0x52, "USB2"));
        using var vm = NewVm(out var svc, slot, channels);
        RaiseLoaded(svc, SimpleMessage());
        vm.SelectedMessage = vm.Messages.Single();
        vm.StopLiveTimerForTest();
        slot.Publish(new ChannelId(0x51), 0x100, new byte[] { 0x05 });
        slot.Publish(new ChannelId(0x52), 0x100, new byte[] { 0x2A });
        vm.RefreshLiveLayoutForTest();
        vm.VisibleSignals.Single().LiveValue.Should().Be("5");

        vm.SelectedLiveChannel = vm.LiveChannelChoices.Single(c => c.Channel == new ChannelId(0x52));

        vm.VisibleSignals.Single().LiveValue.Should().Be("42");
    }

    [Fact]
    public void Removing_Selected_Channel_Falls_Back_Or_Shows_Hint()
    {
        var slot = new LiveFrameSlot();
        var channels = NewChannels((0x51, "USB1"));
        using var vm = NewVm(out var svc, slot, channels);
        RaiseLoaded(svc, SimpleMessage());
        vm.SelectedMessage = vm.Messages.Single();
        vm.StopLiveTimerForTest();
        vm.SelectedLiveChannel!.Channel.Should().Be(new ChannelId(0x51));

        channels.Publish(Array.Empty<HilViewModel.ConnectedChannel>());

        vm.LiveChannelChoices.Should().BeEmpty();
        vm.SelectedLiveChannel.Should().BeNull();
        vm.LiveChannelHint.Should().Be("无已连接通道");
        slot.TryRead(new ChannelId(0x51), 0x100, out _).Should().BeFalse("无已连接通道时必须清目标");
    }
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~LiveFrameSlotTests|FullyQualifiedName~DbcLayoutViewModelTests"`
Expected: 编译失败（`SetTarget(ChannelId, uint)`、`Publish(ChannelId, uint, ...)`、`LiveChannelChoices` 等未定义）。

- [ ] **Step 3: 实现 `LiveFrameSlot`**

`src/PeakCan.Host.App/Services/LiveFrameSlot.cs` 整文件替换为：

```csharp
using System.Collections.Concurrent;
using PeakCan.HIL.Core;

namespace PeakCan.Host.App.Services;

/// <summary>
/// 多通道单槽缓存：只保存当前选中 (通道, 消息) 的最新一帧载荷，同时记录每条消息
/// 最近收到帧的通道（供 DBC 面板默认选择通道）。
/// <para>
/// 线程安全：worker 线程写、UI 定时器线程读。锁内只做不可变快照的引用交换；
/// 载荷数组发布后不再修改。
/// </para>
/// </summary>
public sealed class LiveFrameSlot
{
    private const long NoTarget = -1;

    private readonly object _gate = new();

    // (messageId << 16) | channel.Handle；-1 = 无目标。long 读写在 64 位对齐下原子。
    private long _targetKey = NoTarget;

    private LiveFramePayload? _latest;
    private long _sequence;
    private readonly ConcurrentDictionary<uint, ChannelId> _lastChannel = new();

    private static long Pack(ChannelId channel, uint messageId)
        => ((long)messageId << 16) | channel.Handle;

    /// <summary>
    /// 设置当前选中 (通道, 消息)；切换到不同目标时清空旧载荷，防止上一条目标
    /// 的帧点亮新选中的消息。
    /// </summary>
    public void SetTarget(ChannelId channel, uint messageId)
    {
        var next = Pack(channel, messageId);
        lock (_gate)
        {
            if (next != _targetKey) _latest = null;
            _targetKey = next;
        }
    }

    /// <summary>取消目标；保留 last-channel 记录（切换消息时默认选择仍可用）。</summary>
    public void ClearTarget()
    {
        lock (_gate)
        {
            _latest = null;
            _targetKey = NoTarget;
        }
    }

    /// <summary>
    /// 后台 worker 调用：记录该消息最近收到的通道；仅当 (channel, messageId) 匹配
    /// 目标时才拷贝载荷。不匹配则直接返回，不分配。
    /// </summary>
    public void Publish(ChannelId channel, uint messageId, ReadOnlySpan<byte> data)
    {
        if (!_lastChannel.TryGetValue(messageId, out var last) || last != channel)
            _lastChannel[messageId] = channel;

        var key = Pack(channel, messageId);
        if (key != Volatile.Read(ref _targetKey)) return;

        var copy = data.ToArray();
        lock (_gate)
        {
            // 拷贝期间目标可能被切走，锁内再确认一次。
            if (key != _targetKey) return;
            _latest = new LiveFramePayload(copy, ++_sequence, channel);
        }
    }

    /// <summary>
    /// 取目标 (channel, messageId) 的最新载荷；目标不匹配或还没有帧时返回 false。
    /// </summary>
    public bool TryRead(ChannelId channel, uint messageId, out LiveFramePayload payload)
    {
        var key = Pack(channel, messageId);
        lock (_gate)
        {
            if (_targetKey == key && _latest is { } latest)
            {
                payload = latest;
                return true;
            }
        }

        payload = default;
        return false;
    }

    /// <summary>最近收到过该消息帧的通道（含未选中时）；没有记录返回 false。</summary>
    public bool TryGetLastChannel(uint messageId, out ChannelId channel)
        => _lastChannel.TryGetValue(messageId, out channel);

    /// <summary>丢弃缓存与目标；DBC 重载时调用，避免旧文档的帧点亮新文档同 ID 消息。</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _latest = null;
            _targetKey = NoTarget;
        }
        _lastChannel.Clear();
    }
}

/// <summary>一帧载荷快照；<see cref="Data"/> 发布后不再修改。</summary>
public readonly record struct LiveFramePayload(
    ReadOnlyMemory<byte> Data, long Sequence, ChannelId Channel);
```

`Services/DbcDecodeBackgroundService.cs:189` 改为：

```csharp
                    _liveSlot.Publish(frame.Channel, msg.Id, frame.Data.Span);
```

- [ ] **Step 4: 实现 `LiveChannelChoice` 与 `DbcViewModel` 通道选择器**

新建 `src/PeakCan.Host.App/ViewModels/LiveChannelChoice.cs`：

```csharp
using PeakCan.HIL.Core;

namespace PeakCan.Host.App.ViewModels;

/// <summary>DBC 实时面板通道选择器的一项。</summary>
public sealed record LiveChannelChoice(ChannelId Channel, string Label);
```

`DbcViewModel.cs`：
- 字段区加：

```csharp
    private readonly IConnectedChannelsSource? _connectedChannels;
    private readonly IChannelLabelResolver _channelLabels;
```

- 构造函数签名末尾加 `IConnectedChannelsSource? connectedChannels = null, IChannelLabelResolver? channelLabels = null`；函数体在 `_liveSlot = liveSlot;` 之前加：

```csharp
        _connectedChannels = connectedChannels;
        _channelLabels = channelLabels ?? ChannelLabelResolver.Fallback;
        if (_connectedChannels is not null)
            _connectedChannels.Changed += OnConnectedChannelsChanged;
```

在 `_liveSlot = liveSlot; if (_liveSlot is not null) { _liveTimer = ... }` 之后加：

```csharp
        RebuildLiveChannelChoices();
```

`DbcViewModel/LiveFlow.partial.cs`：
- 顶部加 `using System.Collections.ObjectModel;`、`using CommunityToolkit.Mvvm.ComponentModel;` 与 `using PeakCan.HIL.Core;`。
- 类内加状态与成员：

```csharp
    public ObservableCollection<LiveChannelChoice> LiveChannelChoices { get; } = new();

    [ObservableProperty]
    private LiveChannelChoice? _selectedLiveChannel;

    [ObservableProperty]
    private string _liveChannelHint = "";

    private bool _suppressLiveChannelSync;

    partial void OnSelectedLiveChannelChanged(LiveChannelChoice? value)
    {
        if (_suppressLiveChannelSync || _liveDisposed) return;
        if (SelectedMessage?.RawMessage is not null) SyncLive();
    }

    private void RebuildLiveChannelChoices()
    {
        LiveChannelChoices.Clear();
        if (_connectedChannels is not null)
        {
            foreach (var c in _connectedChannels.Current)
            {
                var id = new ChannelId(c.Handle);
                LiveChannelChoices.Add(new LiveChannelChoice(id, _channelLabels.Resolve(id)));
            }
        }

        LiveChannelHint = LiveChannelChoices.Count == 0 ? "无已连接通道" : "";

        if (SelectedLiveChannel is { } current
            && !LiveChannelChoices.Any(c => c.Channel == current.Channel))
        {
            _suppressLiveChannelSync = true;
            try { SelectedLiveChannel = null; }
            finally { _suppressLiveChannelSync = false; }
        }
    }

    private void OnConnectedChannelsChanged()
    {
        RebuildLiveChannelChoices();
        if (_liveDisposed) return;
        if (SelectedMessage?.RawMessage is not null)
        {
            SyncLive();
        }
        else
        {
            _liveSlot?.ClearTarget();
            StopLiveTimer();
        }
    }

    private LiveChannelChoice? ResolveLiveChannel(uint messageId)
    {
        if (LiveChannelChoices.Count == 0) return null;
        if (SelectedLiveChannel is { } current)
        {
            var kept = LiveChannelChoices.FirstOrDefault(c => c.Channel == current.Channel);
            if (kept is not null) return kept;
        }
        if (_liveSlot is not null && _liveSlot.TryGetLastChannel(messageId, out var last))
        {
            var match = LiveChannelChoices.FirstOrDefault(c => c.Channel == last);
            if (match is not null) return match;
        }
        return LiveChannelChoices[0];
    }
```

- `SyncLive` 整段替换为：

```csharp
    private void SyncLive()
    {
        if (_liveSlot is null || _liveDisposed) return;

        if (SelectedMessage?.RawMessage is not { } message)
        {
            _liveSlot.ClearTarget();
            StopLiveTimer();
            lock (_liveGate) { _lastLiveSequence = -1; }
            return;
        }

        var choice = ResolveLiveChannel(message.Id);
        if (choice is null)
        {
            _liveSlot.ClearTarget();
            StopLiveTimer();
            lock (_liveGate) { _lastLiveSequence = -1; }
            return;
        }

        if (SelectedLiveChannel is not { } current || current.Channel != choice.Channel)
        {
            _suppressLiveChannelSync = true;
            try { SelectedLiveChannel = choice; }
            finally { _suppressLiveChannelSync = false; }
        }

        _liveSlot.SetTarget(choice.Channel, message.Id);

        if (!_liveVisible)
        {
            StopLiveTimer();
            return;
        }

        lock (_liveGate) { _lastLiveSequence = -1; }
        RefreshLiveLayout(force: true);
        StartLiveTimer();
    }
```

- `RefreshLiveLayout` 开头两行改为：

```csharp
            if (SelectedMessage?.RawMessage is not { } message) return;
            if (SelectedLiveChannel is not { } liveChannel) return;
            if (_liveSlot is null || !_liveSlot.TryRead(liveChannel.Channel, message.Id, out var frame)) return;
```

`DbcViewModel/LayoutFlow.partial.cs` 的 `OnSelectedMessageChanged` 开头加（切换消息时丢弃上一个通道选择，让 `SyncLive` 按最近通道/首个已连接通道重选）：

```csharp
    partial void OnSelectedMessageChanged(DbcMessageViewModel? value)
    {
        if (_suppressLayout) return;
        _suppressLiveChannelSync = true;
        try { SelectedLiveChannel = null; }
        finally { _suppressLiveChannelSync = false; }
        RebuildMuxAndLayout();
    }
```

`Views/DbcView.xaml` 的 `RowDetailsTemplate` 中 `<views:ByteLayoutView />` 之前插入通道选择器：

```xml
                            <StackPanel Orientation="Horizontal" Margin="16,4,8,0">
                                <TextBlock Text="实时通道:" VerticalAlignment="Center" Margin="0,0,4,0" />
                                <ComboBox ItemsSource="{Binding LiveChannelChoices}"
                                          SelectedItem="{Binding SelectedLiveChannel, Mode=TwoWay}"
                                          DisplayMemberPath="Label"
                                          MinWidth="120" />
                                <TextBlock Text="{Binding LiveChannelHint}" Margin="8,0,0,0"
                                           Foreground="{StaticResource TextSecondary}"
                                           VerticalAlignment="Center" />
                            </StackPanel>
```

- [ ] **Step 5: 迁移既有测试**

`tests/PeakCan.Host.App.Tests/ViewModels/DbcLayoutViewModelTests.cs`：
- 顶部补 `using PeakCan.HIL.Core;`（`ChannelId` / `BaudRate`）。
- `slot.Publish(0x100, ...)` 全部改为 `slot.Publish(DefaultChannel, 0x100, ...)`。
- `slot.TryRead(0x100, out ...)` 全部改为 `slot.TryRead(DefaultChannel, 0x100, out ...)`。
- 所有 `NewVm(out var svc, slot)` 调用不变（`NewVm` 默认提供 `NewChannels((0x51, "USB1"))`）。

`tests/PeakCan.Host.App.Tests/Services/DbcDecodeBackgroundServiceTests.cs`：
- `slot.SetTarget(0x100)` → `slot.SetTarget(new ChannelId(0x51), 0x100)`；`slot.TryRead(0x100, out payload)` → `slot.TryRead(new ChannelId(0x51), 0x100, out payload)`（已知出现行：587、606、609）。
- `slot.SetTarget(0x80001000)` → `slot.SetTarget(new ChannelId(0x51), 0x80001000)`；`slot.TryRead(0x80001000, out payload)` → `slot.TryRead(new ChannelId(0x51), 0x80001000, out payload)`（已知出现行：645、664、667）。

`DbcLayoutViewModelTests.cs` 已知需要替换 `slot.Publish(0x100, ...)` / `slot.TryRead(0x100, out ...)` 的行：298、317、332、355、374、393、416、431、447、466、486、506、523、536、550（实际以 grep 为准）。

自查命令：

Run: `grep -rn "slot\.SetTarget(0x\|slot\.Publish(0x\|slot\.TryRead(0x" tests/PeakCan.Host.App.Tests --include=*.cs`
Expected: 无命中。

- [ ] **Step 6: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~LiveFrameSlotTests|FullyQualifiedName~DbcDecodeBackgroundServiceTests|FullyQualifiedName~DbcLayoutViewModelTests|FullyQualifiedName~DbcViewModelTests"`
Expected: PASS。

---

### Task 7: 脚本 `DbcApi` 通道身份

**Files:**
- Modify: `src/PeakCan.Host.App/Services/Scripting/DbcApi.cs`
- Modify: `src/PeakCan.Host.App/Services/Scripting/DbcApi/QueryFlow.partial.cs`
- Modify: `src/PeakCan.Host.App/Services/Scripting/IScriptDbcApi.cs`
- Modify: `tests/PeakCan.Host.App.Tests/Services/Scripting/DbcApiTests.cs`
- Modify: `tests/PeakCan.Host.App.Tests/Services/Scripting/V8EngineFactoryTests.cs`

**Interfaces:**
- Consumes: `SignalRowKey`（Task 2）、`IChannelLabelResolver`（Task 1）、`IConnectedChannelsSource`。
- Produces:
  - `DbcApi(ILogger<DbcApi> logger, DbcService dbcService, IChannelLabelResolver? channelLabels = null)`。
  - `IScriptDbcApi.GetSignal(string messageName, string signalName, object? channel = null)`。
  - `DbcApi.Decode(CanFrame frame)` 返回对象新增 `channel`（handle 数值）与 `channelLabel`；`GetSignal` 返回对象新增 `channel` / `channelLabel`。

- [ ] **Step 1: 写失败测试**

`DbcApiTests.cs` 顶部补 `using PeakCan.Host.App.ViewModels;`（`HilViewModel`）。追加：

```csharp
    private const string OneSignalDbc = """
            VERSION ""
            BU_: ECU1
            BO_ 256 M0: 8 ECU1
             SG_ Speed : 0|8@1+ (1,0) [0|255] "km/h" ECU1
            """;

    private static CanFrame FrameOn(ushort channel, byte value)
        => new(new CanId(0x100, FrameFormat.Standard), new[] { value }, FrameFlags.None,
               new ChannelId(channel), Timestamp.FromMicroseconds(0));

    private static object? Prop(object result, string name)
        => result.GetType().GetProperty(name)!.GetValue(result);

    [Fact]
    public async Task Decode_Returns_Channel_And_Label_And_Caches_Per_Channel()
    {
        var path = WriteTempDbc(OneSignalDbc);
        try
        {
            var dbcService = new DbcService(NullLogger<DbcService>.Instance);
            var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService);
            await api.Load(path);

            var decoded = api.Decode(FrameOn(0x51, 0x10));
            Prop(decoded!, "channel").Should().Be((ushort)0x51);
            Prop(decoded!, "channelLabel").Should().Be("ch81");

            api.Decode(FrameOn(0x52, 0x20));

            var ch51 = api.GetSignal("M0", "Speed", "ch81");
            var ch52 = api.GetSignal("M0", "Speed", "ch82");
            Prop(ch51!, "value").Should().Be(16.0);
            Prop(ch52!, "value").Should().Be(32.0);
            Prop(ch52!, "channel").Should().Be((ushort)0x52);
            Prop(ch52!, "channelLabel").Should().Be("ch82");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task GetSignal_TwoArg_Returns_Most_Recent_Channel_Value()
    {
        var path = WriteTempDbc(OneSignalDbc);
        try
        {
            var dbcService = new DbcService(NullLogger<DbcService>.Instance);
            var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService);
            await api.Load(path);
            api.Decode(FrameOn(0x51, 0x10));
            api.Decode(FrameOn(0x52, 0x20));

            var latest = api.GetSignal("M0", "Speed");

            Prop(latest!, "value").Should().Be(32.0);
            Prop(latest!, "channel").Should().Be((ushort)0x52);
            Prop(latest!, "channelLabel").Should().Be("ch82");
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("81")]
    [InlineData("ch81")]
    [InlineData("0x51")]
    public async Task GetSignal_ThirdArg_Accepts_Channel_Formats(string channelText)
    {
        var path = WriteTempDbc(OneSignalDbc);
        try
        {
            var dbcService = new DbcService(NullLogger<DbcService>.Instance);
            var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService);
            await api.Load(path);
            api.Decode(FrameOn(0x51, 0x10));
            api.Decode(FrameOn(0x52, 0x20));

            var hit = api.GetSignal("M0", "Speed", channelText);

            Prop(hit!, "value").Should().Be(16.0);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task GetSignal_ThirdArg_Accepts_Connection_Name()
    {
        var path = WriteTempDbc(OneSignalDbc);
        try
        {
            var dbcService = new DbcService(NullLogger<DbcService>.Instance);
            var channels = new ConnectedChannelsSource();
            channels.Publish(new[]
            {
                new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "USB1"),
                new HilViewModel.ConnectedChannel(0x52, BaudRate.Can1Mbps, false, "USB2"),
            });
            var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService, new ChannelLabelResolver(channels));
            await api.Load(path);
            api.Decode(FrameOn(0x51, 0x10));
            api.Decode(FrameOn(0x52, 0x20));

            var hit = api.GetSignal("M0", "Speed", "USB2");

            Prop(hit!, "value").Should().Be(32.0);
            Prop(hit!, "channelLabel").Should().Be("USB2");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task GetSignal_Unknown_Or_Invalid_Channel_Returns_Null()
    {
        var path = WriteTempDbc(OneSignalDbc);
        try
        {
            var dbcService = new DbcService(NullLogger<DbcService>.Instance);
            var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService);
            await api.Load(path);
            api.Decode(FrameOn(0x51, 0x10));

            api.GetSignal("M0", "Speed", "ch99999").Should().BeNull();
            api.GetSignal("M0", "Speed", "not-a-channel").Should().BeNull();
            api.GetSignal("M0", "Speed", "ch9").Should().BeNull("合法但没收到过帧的通道");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task GetSignal_Duplicate_Connection_Names_Returns_Null()
    {
        var path = WriteTempDbc(OneSignalDbc);
        try
        {
            var dbcService = new DbcService(NullLogger<DbcService>.Instance);
            var channels = new ConnectedChannelsSource();
            channels.Publish(new[]
            {
                new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "USB1"),
                new HilViewModel.ConnectedChannel(0x52, BaudRate.Can1Mbps, false, "usb1"),
            });
            var api = new DbcApi(NullLogger<DbcApi>.Instance, dbcService, new ChannelLabelResolver(channels));
            await api.Load(path);
            api.Decode(FrameOn(0x51, 0x10));

            api.GetSignal("M0", "Speed", "USB1").Should().BeNull("重名连接无法唯一解析");
        }
        finally { File.Delete(path); }
    }
```

`V8EngineFactoryTests.cs` 追加 ClearScript 绑定验证：

```csharp
    [Fact]
    public void GetSignal_Optional_Channel_Arg_Binds_From_Script()
    {
        var dbcApi = new DbcApi(NullLogger<DbcApi>.Instance, new FakeDbcService());
        using var engine = MakeFactory(dbcApi: dbcApi).Create(default);

        engine.Evaluate("dbc.getSignal('M0', 'Speed') === null").Should().Be(true);
        engine.Evaluate("dbc.getSignal('M0', 'Speed', 'ch81') === null").Should().Be(true);
        engine.Evaluate("dbc.getSignal('M0', 'Speed', 81) === null").Should().Be(true);
    }
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DbcApiTests|FullyQualifiedName~V8EngineFactoryTests"`
Expected: 编译失败（`DbcApi.GetSignal` 三参 / `SignalRowKey` 缓存等）。

- [ ] **Step 3: 实现**

`DbcApi.cs`：
- 顶部加 `using PeakCan.Host.App.ViewModels;`。
- 字段与构造：

```csharp
    // Most recent decoded signal values keyed by (channel, message, signal).
    private readonly ConcurrentDictionary<SignalRowKey, SignalSnapshot> _signalValues = new();
    private readonly IChannelLabelResolver _channelLabels;
    private long _sequence;
    ...
    public DbcApi(
        ILogger<DbcApi> logger,
        DbcService dbcService,
        IChannelLabelResolver? channelLabels = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(dbcService);

        _logger = logger;
        _dbcService = dbcService;
        _channelLabels = channelLabels ?? ChannelLabelResolver.Fallback;

        _dbcService.DbcLoaded += OnDbcLoaded;
        _dbcService.LoadFailed += OnLoadFailed;
    }
```

- `SignalSnapshot` 改为：

```csharp
    private sealed record SignalSnapshot(
        double PhysicalValue,
        double RawValue,
        string? Unit,
        DateTimeOffset Timestamp,
        ChannelId Channel,
        long Sequence);
```

`DbcApi/QueryFlow.partial.cs`：
- `Decode` 内信号循环与返回对象改为：

```csharp
        var channel = frame.Channel;
        var signals = new Dictionary<string, object>();
        foreach (var signal in message.Signals)
        {
            var physicalValue = SignalDecoder.Decode(frame.Data.Span, signal);
            var rawValue = (physicalValue - signal.Offset) / signal.Factor;

            var key = new SignalRowKey(channel, message.Name, signal.Name);
            _signalValues[key] = new SignalSnapshot(
                physicalValue, rawValue, signal.Unit, DateTimeOffset.UtcNow,
                channel, Interlocked.Increment(ref _sequence));

            signals[signal.Name] = new
            {
                value = physicalValue,
                raw = rawValue,
                unit = signal.Unit ?? ""
            };
        }

        return new
        {
            message = message.Name,
            channel = channel.Handle,
            channelLabel = _channelLabels.Resolve(channel),
            signals
        };
```

- `GetSignal` 整段替换为：

```csharp
    public object? GetSignal(string messageName, string signalName, object? channel = null)
    {
        if (channel is null)
        {
            SignalSnapshot? best = null;
            foreach (var kv in _signalValues)
            {
                if (kv.Key.Message != messageName || kv.Key.Signal != signalName) continue;
                if (best is null || kv.Value.Sequence > best.Sequence) best = kv.Value;
            }
            return best is { } snapshot ? BuildSignalResult(snapshot) : null;
        }

        var text = Convert.ToString(channel, CultureInfo.InvariantCulture);
        if (string.IsNullOrEmpty(text) || !_channelLabels.TryParse(text, out var channelId))
            return null;
        return _signalValues.TryGetValue(new SignalRowKey(channelId, messageName, signalName), out var exact)
            ? BuildSignalResult(exact)
            : null;
    }

    private object BuildSignalResult(SignalSnapshot snapshot) => new
    {
        value = snapshot.PhysicalValue,
        raw = snapshot.RawValue,
        unit = snapshot.Unit ?? "",
        timestamp = snapshot.Timestamp.ToUnixTimeMilliseconds(),
        channel = snapshot.Channel.Handle,
        channelLabel = _channelLabels.Resolve(snapshot.Channel),
    };
```

`IScriptDbcApi.cs` 的 `GetSignal` 签名改为：

```csharp
    object? GetSignal(string messageName, string signalName, object? channel = null);
```

- [ ] **Step 4: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DbcApiTests|FullyQualifiedName~V8EngineFactoryTests"`
Expected: PASS。

- [ ] **Step 5: Phase 2 定向回归**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~LiveFrameSlotTests|FullyQualifiedName~DbcDecodeBackgroundServiceTests|FullyQualifiedName~DbcLayoutViewModelTests|FullyQualifiedName~DbcViewModelTests|FullyQualifiedName~DbcApiTests|FullyQualifiedName~V8EngineFactoryTests"`
Expected: PASS。

---

## Phase 3：离线 TraceViewer + AI 信号工具

### Task 8: `TraceChartSeries` 通道键与调用点

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/TraceChartSeries.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceChartViewModel/AxisSyncFlow.cs:39`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/ChartSeriesFlow.cs`
- Modify: `tests/PeakCan.Host.App.Tests/ViewModels/TraceChartViewModelTests.cs`

**Interfaces:**
- Consumes: `ChannelId`。
- Produces:
  - `TraceChartSeries` 末尾新增可选参数 `ChannelId? Channel = null`。
  - `TraceChartSeries.EffectiveKey => BuildEffectiveKey(SourceId, MessageName, SignalKey, Channel)`。
  - `TraceChartSeries.BuildEffectiveKey(string sourceId, string messageName, string signalKey, ChannelId? channel = null)`：channel 非空时在 `signalKey` 前插入 `ch{Handle}#` 段；channel 为空时不插入任何段（旧格式不变）。
  - `BuildOneChartSeriesForSource(..., string messageName, ChannelId? channel = null)`、`BuildMessageChartSeriesForSource(..., string messageName, ChannelId? channel = null)`。

- [ ] **Step 1: 写失败测试**

`TraceChartViewModelTests.cs` 顶部补 `using PeakCan.HIL.Core;`，追加：

```csharp
    [Fact]
    public void EffectiveKey_Includes_Channel_Segment_Only_When_Present()
    {
        TraceChartSeries.BuildEffectiveKey("src", "Msg", "0x100.S", new ChannelId(0x51))
            .Should().Be("src.Msg|ch81#0x100.S");
        TraceChartSeries.BuildEffectiveKey("src", "Msg", "0x100.S")
            .Should().Be("src.Msg|0x100.S", "旧 series 无通道时格式保持不变");
    }

    [Fact]
    public void Series_With_Channel_Exposes_Channel_In_EffectiveKey()
    {
        var s = new TraceChartSeries(
            "0x100.S", "Msg.S", "", Colors.Blue, null,
            Array.Empty<double>(), Array.Empty<double>(), double.NaN, double.NaN,
            false, false, SourceId: "src", MessageName: "Msg", Channel: new ChannelId(0x51));

        s.EffectiveKey.Should().Be("src.Msg|ch81#0x100.S");
    }
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceChartViewModelTests"`
Expected: 编译失败（`BuildEffectiveKey` 四参 / `Channel` 属性未定义）。

- [ ] **Step 3: 实现**

`TraceChartSeries.cs`：顶部加 `using PeakCan.HIL.Core;`；记录末尾加 `ChannelId? Channel = null`（在 `IsMessage = false` 之后）：

```csharp
    // 报文接收点序列：X=每帧时间戳，Y=固定车道；不持有 Signal，不参与解码。
    bool IsMessage = false,
    // 离线通道身份；null = 旧 bundle/聚合行（键格式不变）。
    ChannelId? Channel = null)
```

`EffectiveKey` 与 `BuildEffectiveKey` 改为：

```csharp
    public string EffectiveKey =>
        BuildEffectiveKey(SourceId, MessageName, SignalKey, Channel);

    public static string BuildEffectiveKey(
        string sourceId, string messageName, string signalKey, ChannelId? channel = null)
    {
        var sb = new System.Text.StringBuilder(
            signalKey.Length + sourceId.Length + messageName.Length + 8);
        if (!string.IsNullOrEmpty(sourceId)) sb.Append(sourceId).Append('.');
        if (!string.IsNullOrEmpty(messageName)) sb.Append(messageName).Append('|');
        if (channel is { } c) sb.Append(c.ToString()).Append('#');
        sb.Append(signalKey);
        return sb.ToString();
    }
```

`AxisSyncFlow.cs:39` 改为：

```csharp
                     s => TraceChartSeries.BuildEffectiveKey("", s.MessageName, s.SignalKey, s.Channel)))
```

`ChartSeriesFlow.cs`：顶部补 `using PeakCan.HIL.Core;`。
- `BuildOneChartSeriesForSource` 签名末尾加 `ChannelId? channel = null`；帧过滤加通道条件：

```csharp
        var frames = DecodeFrames
            .Where(f => (f.Id & 0x7FFFFFFFu) == lookupId && f.IsExtended == isExtended
                        && (channel is not { } ch || f.Channel == ch.Handle)
                        && (effective is null || effective.Contains(f.Id)))
            .OrderBy(f => f.Timestamp)
            .ToList();
```

- displayName 计算后追加通道标签：

```csharp
        var displayName = BuildChartDisplayName(source.DisplayName, idHex, sigName, messageName);
        if (channel is { } ch2) displayName += $" ({ch2})";
```

- seriesKey 调用改为 `TraceChartSeries.BuildEffectiveKey(source.SourceId, messageName, idHex + "." + sigName, channel);`。
- `new TraceChartSeries(...)` 末尾加 `Channel: channel)`（在 `MessageName: messageName` 之后加 `, Channel: channel`）。
- `BuildMessageChartSeriesForSource` 签名末尾加 `ChannelId? channel = null`；帧过滤同样加 `&& (channel is not { } ch || f.Channel == ch.Handle)`；displayName 非空 channel 时追加 `$" ({channel})"`；seriesKey 调用加 `channel`；`new TraceChartSeries(...)` 末尾 `Channel: channel`。
- `PlotSignal` 里重建调用改为：

```csharp
        var built = BuildOneChartSeriesForSource(
            source, sig, lookupId, idHexStr, series.SignalKey.Substring(dot + 1),
            (msg.Id & 0x80000000u) != 0, msg.Name, series.Channel);
```

- [ ] **Step 4: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceChartViewModelTests|FullyQualifiedName~TraceViewerViewModelChartWiringTests"`
Expected: PASS（无通道时键格式与旧行为一致）。

---

### Task 9: 离线 watch 行通道身份、按通道拆行、图表通道匹配

**Files:**
- Create: `src/PeakCan.Host.Analysis/ViewModels/WatchedSignalKey.cs`
- Modify: `src/PeakCan.Host.Analysis/ViewModels/WatchedSignalRow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/SignalFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/WatchFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/GreenLineAnchorFlow.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/SourceFlow.cs`
- Modify: `src/PeakCan.Host.App/Views/TraceViewerView.xaml.cs:260-270`
- Modify: `src/PeakCan.Host.App/Services/ChatTools/ProposeToWatchListTool.cs`
- Create: `tests/PeakCan.Host.App.Tests/ViewModels/TraceViewerChannelWatchTests.cs`
- Modify: `tests/PeakCan.Host.App.Tests/Services/ChatTools/ProposeToWatchListToolTests.cs`
- Modify: `tests/PeakCan.Host.App.Tests/TestKit/TestSignalKeys.cs`（追加 `Watched` helper）

**Interfaces:**
- Consumes: `ChannelId`；`ReplayFrame.Channel: ushort`；Task 8 的 `BuildEffectiveKey(..., ChannelId?)` 与 `BuildOneChartSeriesForSource(..., ChannelId?)`。
- Produces:
  - `public readonly record struct WatchedSignalKey(string? SourceId, ChannelId? Channel, string CanIdHex, string SignalName);`
  - `WatchedSignalRow.Channel: ChannelId?`（init）、`ChannelLabel: string`（`Channel?.ToString() ?? "全部通道"`）、`ChannelHint: string`（可通知）、`Key: WatchedSignalKey`；构造末尾可选 `ChannelId? channelId = null`。
  - `TraceViewerViewModel.AddToWatchForPickerAll(uint canId, string signalName, string sourceId, ChannelId? channel = null)`、`AddMessageToWatchForPickerAll(uint canId, string messageName, string sourceId)`。
  - `WatchedSignalRow.ChannelHint` 在聚合旧行跨多通道时为 `"跨 {N} 个通道，未固定通道"`。

- [ ] **Step 1: 写失败测试**

在 `TestSignalKeys.cs` 追加：

```csharp
    public static WatchedSignalKey Watched(
        string? sourceId, string canIdHex, string signalName, ushort? channel = null)
        => new(sourceId, channel is { } c ? new ChannelId(c) : null, canIdHex, signalName);
```

新建 `tests/PeakCan.Host.App.Tests/ViewModels/TraceViewerChannelWatchTests.cs`：

```csharp
using System.Collections.ObjectModel;
using System.IO;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using ScottPlot;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.Core.Replay;
using Xunit;
using FrameFlags = PeakCan.HIL.Core.FrameFlags;
using ValueType = PeakCan.HIL.Core.Dbc.ValueType;

namespace PeakCan.Host.App.Tests.ViewModels;

/// <summary>离线 watch 的通道身份：按通道拆行、按通道取数、聚合旧行提示、图表键区分通道。</summary>
public class TraceViewerChannelWatchTests
{
    private static ITraceSessionRegistry MakeFakeRegistry()
    {
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(new List<TraceSource>());
        return registry;
    }

    private static ITraceSessionService MakeFakeSession()
    {
        var session = Substitute.For<ITraceSessionService>();
        session.WatchedSignals.Returns(new ObservableCollection<WatchedSignalRow>());
        session.SignalGroups.Returns(new ObservableCollection<WatchedSignalGroup>());
        return session;
    }

    private static TraceSessionLibrary MakeFakeSessionLibrary()
        => new(Path.Combine(Path.GetTempPath(), $"tmtrace-ch-{Guid.NewGuid():N}.tmtrace"),
            NullLogger<TraceSessionLibrary>.Instance);

    private static DbcDocument DocWithRpm() => new(
        Version: "", Nodes: Array.Empty<Node>(),
        Messages: new[]
        {
            new Message(Id: 0x100, Name: "M_RPM", Dlc: 8, Sender: "ECU",
                Signals: new[]
                {
                    new Signal(Name: "RPM", StartBit: 0, Length: 16,
                               Order: ByteOrder.LittleEndian, ValueType: ValueType.Unsigned,
                               Factor: 1.0, Offset: 0.0, Min: 0, Max: 1000, Unit: "rpm",
                               Receivers: Array.Empty<string>()),
                },
                IsMultiplexed: false, MultiplexorSignalIndex: null),
        },
        MessagesById: new Dictionary<uint, Message>(),
        ValueTables: new Dictionary<string, ValueTable>());

    private static ReplayFrame Frame(ushort channel, uint id, double timestamp, byte lo, byte hi)
        => new(Timestamp: timestamp, Id: id, Dlc: 2, Data: new[] { lo, hi },
               Flags: FrameFlags.None, Channel: channel);

    private static (TraceViewerViewModel Vm, ITraceViewerService Svc, TraceSource Source)
        NewVmWithFrames(params ReplayFrame[] frames)
    {
        var registry = MakeFakeRegistry();
        var svc = Substitute.For<ITraceViewerService>();
        svc.TotalDuration.Returns(60.0);
        var source = new TraceSource("a", "traceA", "C:/a.asc", Colors.Blue, new LineStyle());
        registry.Sources.Returns(new List<TraceSource> { source });
        registry.GetService("a").Returns(svc);
        registry.GetFrames("a").Returns(frames);
        svc.LoadedFrames.Returns(frames);

        var dbc = new DbcService(Substitute.For<ILogger<DbcService>>());
        dbc.SetCurrentForTests(DocWithRpm());
        var vm = new TraceViewerViewModel(
            MakeFakeSession(), registry, dbc, Substitute.For<ILogger<TraceViewerViewModel>>(),
            MakeFakeSessionLibrary());
        vm.FillEngineForTest.DispatchForTest = action =>
        {
            action();
            return Task.CompletedTask;
        };
        return (vm, svc, source);
    }

    [Fact]
    public async Task Picker_Add_Splits_MultiChannel_Signal_Into_One_Row_Per_Channel()
    {
        var (vm, _, _) = NewVmWithFrames(
            Frame(0x51, 0x100, 0.0, 0x10, 0x00),
            Frame(0x52, 0x100, 0.1, 0x20, 0x00));
        await vm.RebuildSignalsAsync();

        var rows = vm.AddToWatchForPickerAll(0x100, "RPM", "");
        vm.FinalizePickerAdds(rows);

        rows.Should().HaveCount(2);
        rows.Select(r => r.Channel).Should().BeEquivalentTo(
            new ChannelId?[] { new ChannelId(0x51), new ChannelId(0x52) });
        vm.WatchedSignals.Where(w => !w.IsPlaceholder).Should().HaveCount(2);
        vm.ChartViewModel.Series.Should().HaveCount(2, "两个通道各一条曲线");
        vm.ChartViewModel.Series.Select(s => s.EffectiveKey)
            .Should().OnlyContain(k => k.Contains("ch81#") || k.Contains("ch82#"));
    }

    [Fact]
    public async Task Picker_Add_Without_Frames_Creates_Aggregate_Row()
    {
        var (vm, _, _) = NewVmWithFrames();
        await vm.RebuildSignalsAsync();

        var rows = vm.AddToWatchForPickerAll(0x100, "RPM", "");

        rows.Should().ContainSingle();
        rows[0].Channel.Should().BeNull();
        rows[0].ChannelLabel.Should().Be("全部通道");
    }

    [Fact]
    public async Task RefreshFrameCounts_Counts_Only_Rows_Channel()
    {
        var (vm, _, _) = NewVmWithFrames(
            Frame(0x51, 0x100, 0.0, 0x10, 0x00),
            Frame(0x51, 0x100, 0.1, 0x11, 0x00),
            Frame(0x52, 0x100, 0.2, 0x20, 0x00));
        await vm.RebuildSignalsAsync();
        var rows = vm.AddToWatchForPickerAll(0x100, "RPM", "");
        vm.FinalizePickerAdds(rows);

        rows.Single(r => r.Channel == new ChannelId(0x51)).FrameCount.Should().Be(2);
        rows.Single(r => r.Channel == new ChannelId(0x52)).FrameCount.Should().Be(1);
    }

    [Fact]
    public async Task Aggregate_Row_Counts_All_Channels_And_Sets_Hint()
    {
        var (vm, _, _) = NewVmWithFrames(
            Frame(0x51, 0x100, 0.0, 0x10, 0x00),
            Frame(0x52, 0x100, 0.2, 0x20, 0x00));
        await vm.RebuildSignalsAsync();
        var row = new WatchedSignalRow("0x100", "M_RPM", "RPM", "rpm", null);
        vm.WatchedSignals.Add(row);

        await vm.RebuildSignalsAsync();

        row.FrameCount.Should().Be(2);
        row.Channel.Should().BeNull();
        row.ChannelHint.Should().Be("跨 2 个通道，未固定通道");
    }

    [Fact]
    public async Task Message_Picker_Add_Splits_By_Channel()
    {
        var (vm, _, _) = NewVmWithFrames(
            Frame(0x51, 0x100, 0.0, 0x10, 0x00),
            Frame(0x52, 0x100, 0.1, 0x20, 0x00));
        await vm.RebuildSignalsAsync();

        var rows = vm.AddMessageToWatchForPickerAll(0x100, "M_RPM", "");
        vm.FinalizePickerAdds(rows);

        rows.Should().HaveCount(2);
        rows.Should().OnlyContain(r => r.IsMessage);
        rows.Select(r => r.Channel).Should().BeEquivalentTo(
            new ChannelId?[] { new ChannelId(0x51), new ChannelId(0x52) });
    }

    [Fact]
    public async Task Unplot_Removes_Only_The_Rows_Channel_Series()
    {
        var (vm, _, _) = NewVmWithFrames(
            Frame(0x51, 0x100, 0.0, 0x10, 0x00),
            Frame(0x52, 0x100, 0.1, 0x20, 0x00));
        await vm.RebuildSignalsAsync();
        var rows = vm.AddToWatchForPickerAll(0x100, "RPM", "");
        vm.FinalizePickerAdds(rows);

        vm.SetPlotOptIn(rows.Single(r => r.Channel == new ChannelId(0x52)), false);

        vm.ChartViewModel.Series.Should().ContainSingle()
            .Which.EffectiveKey.Should().Contain("ch81#");
    }
}
```

`ProposeToWatchListToolTests.cs` 追加（顶部补 `using PeakCan.HIL.Core;`、`using PeakCan.Host.Core.Replay;`）：

```csharp
    [Fact]
    public async Task Splits_MultiChannel_Signal_Into_PerChannel_Rows()
    {
        var ctx = new FakeChatToolContext { CurrentDbc = ChatToolTestDbc.BuildBmsStatusDbc() };
        ctx.TraceInfoValue = new TraceInfo(2, 1, true, null, 0, null,
            new[] { new TraceSourceInfo("src1", "Test", "test.asc", 2, null) });
        ctx.LoadedSourceIds.Add("src1");
        ctx.FramesBySource["src1"] = new List<ReplayFrame>
        {
            new(1.0, 0x182, 8, new byte[8], FrameFlags.None, Channel: 0x51),
            new(2.0, 0x182, 8, new byte[8], FrameFlags.None, Channel: 0x52),
        };
        var tool = new ProposeToWatchListTool(ctx, NullLogger<ProposeToWatchListTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BmsFaultState"]}""", CancellationToken.None);

        JsonNode.Parse(result)!["added_count"]!.GetValue<int>().Should().Be(2);
        ctx.AddedRows.Should().HaveCount(2);
        ctx.AddedRows.Select(r => r.Channel).Should().BeEquivalentTo(
            new ChannelId?[] { new ChannelId(0x51), new ChannelId(0x52) });
    }
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewerChannelWatchTests|FullyQualifiedName~ProposeToWatchListToolTests"`
Expected: 编译失败（`WatchedSignalKey`、`Channel`、`AddToWatchForPickerAll` 未定义）。

- [ ] **Step 3: 实现 `WatchedSignalKey` 与 `WatchedSignalRow`**

新建 `src/PeakCan.Host.Analysis/ViewModels/WatchedSignalKey.cs`：

```csharp
using PeakCan.HIL.Core;

namespace PeakCan.Host.Analysis.ViewModels;

/// <summary>
/// 离线 watch 行的强类型身份：源 + 通道 + CAN ID + 信号名。
/// <see cref="Channel"/> 为 null 只用于旧 .tmtrace 或无帧先建行的聚合态；
/// 不得用 <see cref="ChannelId.None"/> 当哨兵（ch0 是合法通道）。
/// </summary>
public readonly record struct WatchedSignalKey(
    string? SourceId,
    ChannelId? Channel,
    string CanIdHex,
    string SignalName);
```

`WatchedSignalRow.cs`：
- 顶部加 `using PeakCan.HIL.Core;`。
- 构造函数末尾加 `ChannelId? channelId = null`，函数体加 `Channel = channelId;`。
- 类内加属性：

```csharp
    /// <summary>通道身份；null = 旧 .tmtrace 或尚未加载帧时的「全部通道聚合」。</summary>
    public ChannelId? Channel { get; init; }

    /// <summary>通道显示标签（离线固定 ch{Handle}；聚合旧行为「全部通道」）。</summary>
    public string ChannelLabel => Channel?.ToString() ?? "全部通道";

    /// <summary>聚合旧行跨多通道时的提示；单通道或无帧时为空。</summary>
    [ObservableProperty]
    private string _channelHint = "";

    /// <summary>判重/行匹配用的强类型身份。</summary>
    public WatchedSignalKey Key => new(SourceId, Channel, CanIdHex, SignalName);
```

- [ ] **Step 4: 实现 `SignalFlow` 分桶与按通道取数**

`TraceViewerViewModel/SignalFlow.cs`：
- `RefreshFrameCounts` 里虚拟帧合并键改为：

```csharp
            var vfKey = (vf.Channel, vf.Id & 0x7FFFFFFFu, vf.IsExtended);
```

- 行匹配段（从 `var isExtended = ...` 到 `lastFrame` 计算前）替换为：

```csharp
            var isExtended = rowMsg is not null && (rowMsg.Id & 0x80000000u) != 0;

            List<ReplayFrame>? matching;
            if (row.Channel is { } rowChannel)
            {
                matching = byId.TryGetValue((rowChannel.Handle, lookupId, isExtended), out var list)
                    ? list
                    : null;
                row.ChannelHint = "";
            }
            else
            {
                var all = new List<ReplayFrame>();
                var channelCount = 0;
                foreach (var kv in byId)
                {
                    if (kv.Key.RawId != lookupId || kv.Key.IsExtended != isExtended) continue;
                    all.AddRange(kv.Value);
                    channelCount++;
                }
                matching = all.Count == 0 ? null : all;
                row.ChannelHint = channelCount > 1 ? $"跨 {channelCount} 个通道，未固定通道" : "";
            }
```

- `BucketFramesByCanId` 返回类型与建桶键改为：

```csharp
    private Dictionary<(ushort ChannelHandle, uint RawId, bool IsExtended), List<ReplayFrame>> BucketFramesByCanId(
        IReadOnlySet<uint>? globalAllowed)
    {
        var byId = new Dictionary<(ushort ChannelHandle, uint RawId, bool IsExtended), List<ReplayFrame>>();
        foreach (var source in _registry.Sources)
        {
            var perSourceAllowed = CanIdListParser.Parse(source.CanIdFilter).AllowList;
            var effective = perSourceAllowed ?? globalAllowed;
            foreach (var f in _registry.GetFrames(source.SourceId))
            {
                if (effective is not null && !effective.Contains(f.Id)) continue;
                var key = (f.Channel, f.Id & 0x7FFFFFFFu, f.IsExtended);
                if (!byId.TryGetValue(key, out var list))
                {
                    list = new List<ReplayFrame>();
                    byId[key] = list;
                }
                list.Add(f);
            }
        }
        return byId;
    }
```

- `BuildSignalRowsFromDbcOnly`（当前无调用者，仅保持编译）改为聚合查询：

```csharp
            var matching = byId
                .Where(kv => kv.Key.RawId == maskedId && kv.Key.IsExtended == isExtended)
                .SelectMany(kv => kv.Value)
                .OrderBy(f => f.Timestamp)
                .ToList();
            var frameCount = matching.Count;
            var idHex = FormatCanIdHex(maskedId);
            foreach (var sig in msg.Signals)
            {
                double latest = double.NaN;
                if (matching.Count > 0)
                {
                    latest = SignalDecoder.Decode(matching[^1].Data, sig);
                }
                rows.Add(new TraceSignalRow(
                    canIdHex: idHex, messageName: msg.Name, signalName: sig.Name,
                    unit: sig.Unit, isPlotted: false, frameCount: frameCount, latestValue: latest));
            }
```

- [ ] **Step 5: 实现 `WatchFlow` 拆行、判重与图表通道匹配**

`WatchFlow.cs` 顶部加 `using PeakCan.HIL.Core;`。

`AddToWatch` 判重加 `&& w.Channel is null`（保持旧程序化路径的聚合行语义）：

```csharp
        var existing = WatchedSignals.FirstOrDefault(w =>
            !w.IsPlaceholder
            && w.CanIdHex == canIdHex
            && w.MessageName == msg.Name
            && w.SignalName == signalName
            && w.SourceId == pinnedSource
            && w.Channel is null);
```

把 `AddToWatchForPicker` 与 `AddMessageToWatchForPicker` 整段替换为：

```csharp
    /// <summary>
    /// 按通道拆行的 picker 批量添加：显式 <paramref name="channel"/> → 只建/取该通道行；
    /// 未指定 → 从已加载帧取该信号出现的不同通道（无帧 → 建 Channel=null 聚合行）。
    /// </summary>
    public IReadOnlyList<WatchedSignalRow> AddToWatchForPickerAll(
        uint canId, string signalName, string sourceId, ChannelId? channel = null)
    {
        if (_dbcService.Current is null) return Array.Empty<WatchedSignalRow>();
        var dbc = _dbcService.Current;
        var maskedId = canId & 0x7FFFFFFFu;
        var msg = FindMessageForWatch(dbc, canId);
        if (msg is null) return Array.Empty<WatchedSignalRow>();
        var sig = msg.Signals.FirstOrDefault(s => s.Name == signalName);
        if (sig is null) return Array.Empty<WatchedSignalRow>();

        string? pinnedSource = string.IsNullOrEmpty(sourceId) ? null : sourceId;
        var canIdHex = FormatCanIdHex(maskedId);

        IReadOnlyList<ChannelId?> targets;
        if (channel is { } explicitChannel)
        {
            targets = new ChannelId?[] { explicitChannel };
        }
        else
        {
            var channels = FindChannelsForMessage(msg.Id, pinnedSource);
            targets = channels.Count == 0
                ? new ChannelId?[] { null }
                : channels.Select(c => (ChannelId?)c).ToArray();
        }

        var rows = new List<WatchedSignalRow>(targets.Count);
        foreach (var target in targets)
        {
            var existing = WatchedSignals.FirstOrDefault(w =>
                !w.IsPlaceholder
                && w.CanIdHex == canIdHex
                && w.MessageName == msg.Name
                && w.SignalName == signalName
                && w.SourceId == pinnedSource
                && w.Channel == target);
            if (existing is not null)
            {
                rows.Add(existing);
                continue;
            }
            var row = new WatchedSignalRow(
                canIdHex: canIdHex, messageName: msg.Name, signalName: signalName,
                unit: sig.Unit, sourceId: pinnedSource, channelId: target);
            WatchedSignals.Add(row);
            rows.Add(row);
        }
        return rows;
    }

    public WatchedSignalRow AddToWatchForPicker(uint canId, string signalName, string sourceId)
        => AddToWatchForPickerAll(canId, signalName, sourceId).FirstOrDefault()!;

    public IReadOnlyList<WatchedSignalRow> AddMessageToWatchForPickerAll(
        uint canId, string messageName, string sourceId)
    {
        if (_dbcService.Current is null) return Array.Empty<WatchedSignalRow>();
        var dbc = _dbcService.Current;
        var maskedId = canId & 0x7FFFFFFFu;
        var msg = FindMessageForWatch(dbc, canId);
        if (msg is null) return Array.Empty<WatchedSignalRow>();
        if (!string.Equals(msg.Name, messageName, StringComparison.Ordinal))
            return Array.Empty<WatchedSignalRow>();

        string? pinnedSource = string.IsNullOrEmpty(sourceId) ? null : sourceId;
        var canIdHex = FormatCanIdHex(maskedId);
        var channels = FindChannelsForMessage(msg.Id, pinnedSource);
        IReadOnlyList<ChannelId?> targets = channels.Count == 0
            ? new ChannelId?[] { null }
            : channels.Select(c => (ChannelId?)c).ToArray();

        var rows = new List<WatchedSignalRow>(targets.Count);
        foreach (var target in targets)
        {
            var existing = WatchedSignals.FirstOrDefault(w =>
                !w.IsPlaceholder && w.IsMessage
                && w.CanIdHex == canIdHex
                && w.MessageName == msg.Name
                && w.SourceId == pinnedSource
                && w.Channel == target);
            if (existing is not null)
            {
                rows.Add(existing);
                continue;
            }
            var row = new WatchedSignalRow(
                canIdHex: canIdHex, messageName: msg.Name,
                signalName: WatchedSignalRow.MessageSignalSentinel, unit: "",
                sourceId: pinnedSource, kind: WatchRowKind.Message, channelId: target);
            WatchedSignals.Add(row);
            rows.Add(row);
        }
        return rows;
    }

    public WatchedSignalRow AddMessageToWatchForPicker(
        uint canId, string messageName, string sourceId)
        => AddMessageToWatchForPickerAll(canId, messageName, sourceId).FirstOrDefault()!;

    /// <summary>已加载帧里该报文（按裸 ID + 格式）出现过的不同通道，升序。</summary>
    private List<ChannelId> FindChannelsForMessage(uint messageId, string? sourceId)
    {
        var rawId = messageId & 0x7FFFFFFFu;
        var isExtended = (messageId & 0x80000000u) != 0;
        var found = new SortedSet<ushort>();
        foreach (var source in _registry.Sources)
        {
            if (sourceId is not null && source.SourceId != sourceId) continue;
            foreach (var f in _registry.GetFrames(source.SourceId))
            {
                if ((f.Id & 0x7FFFFFFFu) == rawId && f.IsExtended == isExtended)
                    found.Add(f.Channel);
            }
        }
        return found.Select(h => new ChannelId(h)).ToList();
    }
```

`PlotSignalFromTableRow` 与 `PlotMessageFromTableRow` 的键与构建调用改为带 `row.Channel`：

```csharp
            var seriesKey = TraceChartSeries.BuildEffectiveKey(
                source.SourceId, msg.Name, row.CanIdHex + "." + row.SignalName, row.Channel);
            if (ChartViewModel.Series.Any(s => s.EffectiveKey == seriesKey)) continue;

            var built = BuildOneChartSeriesForSource(
                source, sig, lookupId, row.CanIdHex, row.SignalName, isExtended, msg.Name, row.Channel);
```

（报文行同理：`BuildEffectiveKey(source.SourceId, msg.Name, row.CanIdHex + "." + WatchedSignalRow.MessageSignalSentinel, row.Channel)` 与 `BuildMessageChartSeriesForSource(source, lookupId, row.CanIdHex, isExtended, msg.Name, row.Channel)`。）

`SeriesKeyMatches` 加通道匹配：

```csharp
    private static bool SeriesKeyMatches(TraceChartSeries series, WatchedSignalRow row)
        => MessageMatches(series.MessageName, row.MessageName)
           && KeysMatch(series.SignalKey, row.SignalKey)
           && series.Channel == row.Channel;
```

`UnplotSignalFromTableRow` 的匹配改为复用 `SeriesKeyMatches`：

```csharp
        var matches = ChartViewModel.Series
            .Where(s => SeriesKeyMatches(s, row))
            .ToList();
```

`GreenLineAnchorFlow.FindChartSeriesForRow` 循环内加：

```csharp
            if (s.Channel != row.Channel) continue;
```

`SourceFlow.ReplotWatchRowsWithChangedDefinitions` 的键构造加 `row.Channel`：

```csharp
                var key = TraceChartSeries.BuildEffectiveKey(
                    source.SourceId, row.MessageName,
                    row.CanIdHex + "." + row.SignalName, row.Channel);
```

`Views/TraceViewerView.xaml.cs` 的 picker 流程改为：

```csharp
        foreach (var (canId, signalName) in dialog.SelectedSignals)
            added.AddRange(vm.AddToWatchForPickerAll(canId, signalName, ""));
        // 整条报文：每个接收帧一个点，画在独立车道（无信号定义也能加）。
        foreach (var (canId, messageName) in dialog.SelectedMessages)
            added.AddRange(vm.AddMessageToWatchForPickerAll(canId, messageName, ""));
```

- [ ] **Step 6: 实现 `ProposeToWatchListTool` 按通道拆行**

`src/PeakCan.Host.App/Services/ChatTools/ProposeToWatchListTool.cs` 顶部加 `using PeakCan.HIL.Core;`；循环体改为：

```csharp
        var toAdd = new List<WatchedSignalRow>();
        // 同一次调用内的判重集合：模型可能重复传同一个键，或同时用裸键/合并键。
        var pending = new List<(uint Id, string Msg, string Sig, string? Src, ChannelId? Channel)>();
        var skipped = new JsonArray();

        foreach (var keyRef in refs)
        {
            if (!SignalKeyResolver.TryResolve(dbc, keyRef, out var msg, out var sig, out var sourceId, out var error))
            {
                skipped.Add(SkipEntry(keyRef.Key, error ?? "signal not found"));
                continue;
            }

            var canIdHex = SignalKeyResolver.FormatBareId(msg.Id);
            var numericId = msg.Id & 0x7FFFFFFFu;
            var channels = FindChannelsForMessage(_context, msg.Id, sourceId);
            IReadOnlyList<ChannelId?> targets = channels.Count == 0
                ? new ChannelId?[] { null }
                : channels.Select(c => (ChannelId?)c).ToArray();

            var addedAny = false;
            foreach (var target in targets)
            {
                if (pending.Any(p => SameRow(p, numericId, msg.Name, sig.Name, sourceId, target))
                    || _context.WatchedSignals.Any(r =>
                        RowMatches(r, numericId, msg.Name, sig.Name, sourceId, target)))
                {
                    continue;
                }
                pending.Add((numericId, msg.Name, sig.Name, sourceId, target));
                toAdd.Add(new WatchedSignalRow(
                    canIdHex, msg.Name, sig.Name, sig.Unit, sourceId, channelId: target));
                addedAny = true;
            }
            if (!addedAny)
                skipped.Add(SkipEntry(keyRef.Key, "already in watch list"));
        }
```

`SameRow` / `RowMatches` 增加通道参数，并新增 helper：

```csharp
    private static bool SameRow(
        (uint Id, string Msg, string Sig, string? Src, ChannelId? Channel) p,
        uint id, string messageName, string signalName, string? sourceId, ChannelId? channel)
        => p.Id == id
           && string.Equals(p.Msg, messageName, StringComparison.Ordinal)
           && string.Equals(p.Sig, signalName, StringComparison.Ordinal)
           && string.Equals(p.Src, sourceId, StringComparison.Ordinal)
           && p.Channel == channel;

    private static bool RowMatches(
        WatchedSignalRow row, uint numericId, string messageName, string signalName,
        string? sourceId, ChannelId? channel)
    {
        if (row.IsPlaceholder) return false;
        if (!string.Equals(row.MessageName, messageName, StringComparison.Ordinal)) return false;
        if (!string.Equals(row.SignalName, signalName, StringComparison.Ordinal)) return false;
        if (!string.Equals(row.SourceId, sourceId, StringComparison.Ordinal)) return false;
        if (row.Channel != channel) return false;
        return FindRelatedSignalsTool.TryParseCanId(row.CanIdHex, out var rowId)
               && (rowId & 0x7FFFFFFFu) == numericId;
    }

    private static List<ChannelId> FindChannelsForMessage(
        IChatToolContext context, uint messageId, string? sourceId)
    {
        var rawId = messageId & 0x7FFFFFFFu;
        var isExtended = (messageId & 0x80000000u) != 0;
        var found = new SortedSet<ushort>();
        var sourceIds = sourceId is null ? context.LoadedSourceIds : new[] { sourceId };
        foreach (var sid in sourceIds)
        {
            foreach (var f in context.GetFrames(sid))
            {
                if ((f.Id & 0x7FFFFFFFu) == rawId && f.IsExtended == isExtended)
                    found.Add(f.Channel);
            }
        }
        return found.Select(h => new ChannelId(h)).ToList();
    }
```

- [ ] **Step 7: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewerChannelWatchTests|FullyQualifiedName~ProposeToWatchListToolTests|FullyQualifiedName~TraceViewerViewModelRebuildSignalsTests|FullyQualifiedName~TraceViewerMessageWatchTests|FullyQualifiedName~TraceViewerViewModelChartWiringTests|FullyQualifiedName~TraceViewerViewModelCanIdFilterTests|FullyQualifiedName~TraceViewerViewModelTests|FullyQualifiedName~TraceViewerJ1939FlowTests|FullyQualifiedName~WatchReorderFlowTests|FullyQualifiedName~ViewportRestoreFlowTests|FullyQualifiedName~GreenLineAnchorFlowTests"`
Expected: PASS（既有单通道用例行为不变）。

---

### Task 10: `.tmtrace` 通道持久化与旧 bundle 兼容

**Files:**
- Modify: `src/PeakCan.Host.App/Services/Trace/TraceSessionBundle.cs:285`
- Modify: `src/PeakCan.Host.App/Services/Trace/TraceSessionService.cs:156,276,388`
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel/SessionFlow.cs:166-174`
- Modify: `src/PeakCan.Host.App/Workspace/Recovery/TraceBundleReferenceMigration.cs:51-54`
- Modify: `tests/PeakCan.Host.App.Tests/Services/Trace/TraceSessionServiceTests.cs`
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/TraceBundleReferenceMigrationTests.cs`

**Interfaces:**
- Consumes: `WatchedSignalRow.Channel`（Task 9）、`ChannelId`。
- Produces: `BundleWatchedSignalDto.Channel: int?`（JSON `"channel"`，0..65535；旧文件缺省 null）；保存写 `r.Channel?.Handle`，恢复 `ChannelId?`。

- [ ] **Step 1: 写失败测试**

`TraceSessionServiceTests.cs` 顶部加 `using PeakCan.HIL.Core;`，追加：

```csharp
    [Fact]
    public async Task BuildSnapshot_Persists_Watch_Channel()
    {
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(new List<TraceSource>());
        var (library, _) = NewLibrary();
        var sut = MakeService(registry, library);
        sut.WatchedSignals.Add(new WatchedSignalRow(
            "0x100", "MsgA", "SigA", "rpm", "s1", channelId: new ChannelId(0x51)));

        var dto = sut.BuildSnapshot();

        dto.WatchedSignals.Should().ContainSingle();
        dto.WatchedSignals[0].Channel.Should().Be(0x51);
    }

    [Fact]
    public async Task OpenSessionAsync_Restores_Watch_Channel_And_Old_Bundle_Null()
    {
        var realPath = NewTempFile("traceA.asc");
        File.WriteAllText(realPath, "frames");
        var (library, bundlePath) = NewLibrary();
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(new List<TraceSource>());
        registry.LoadAsync(realPath).Returns(MakeSource("s1", "traceA", realPath));

        library.Save(new TraceSessionBundleDto
        {
            Version = 1,
            Schema = "tmtrace/v1",
            Sources = new List<BundleSourceDto>
            {
                new() { SourceId = "old1", DisplayName = "traceA", Path = realPath },
            },
            WatchedSignals = new List<BundleWatchedSignalDto>
            {
                new() { CanIdHex = "0x100", MessageName = "MsgA", SignalName = "SigA", Channel = 0x51 },
                new() { CanIdHex = "0x101", MessageName = "MsgB", SignalName = "SigB" },
            },
        });
        var sut = MakeService(registry, library);

        await sut.OpenSessionAsync(bundlePath);

        sut.WatchedSignals.Should().HaveCount(2);
        sut.WatchedSignals[0].Channel.Should().Be(new ChannelId(0x51));
        sut.WatchedSignals[0].ChannelLabel.Should().Be("ch81");
        sut.WatchedSignals[1].Channel.Should().BeNull("旧 bundle 无 channel 字段 → 聚合");
        sut.WatchedSignals[1].ChannelLabel.Should().Be("全部通道");
    }

    [Fact]
    public async Task OpenSessionAsync_Distinguishes_Ch0_From_Missing_Channel()
    {
        var realPath = NewTempFile("traceA.asc");
        File.WriteAllText(realPath, "frames");
        var (library, bundlePath) = NewLibrary();
        var registry = Substitute.For<ITraceSessionRegistry>();
        registry.Sources.Returns(new List<TraceSource>());
        registry.LoadAsync(realPath).Returns(MakeSource("s1", "traceA", realPath));

        library.Save(new TraceSessionBundleDto
        {
            Version = 1,
            Schema = "tmtrace/v1",
            Sources = new List<BundleSourceDto>
            {
                new() { SourceId = "old1", DisplayName = "traceA", Path = realPath },
            },
            WatchedSignals = new List<BundleWatchedSignalDto>
            {
                new() { CanIdHex = "0x100", MessageName = "MsgA", SignalName = "SigA", Channel = 0 },
                new() { CanIdHex = "0x100", MessageName = "MsgA", SignalName = "SigA" },
            },
        });
        var sut = MakeService(registry, library);

        await sut.OpenSessionAsync(bundlePath);

        sut.WatchedSignals[0].Channel.Should().Be(ChannelId.None, "ch0 是合法通道");
        sut.WatchedSignals[1].Channel.Should().BeNull("缺失 channel 才是聚合态");
    }
```

`TraceBundleReferenceMigrationTests.cs` 追加：

```csharp
    [Fact]
    public void Migrate_Preserves_Watch_Channel()
    {
        var dto = new TraceSessionBundleDto
        {
            WatchedSignals =
            [
                new BundleWatchedSignalDto { CanIdHex = "0x100", SignalName = "RPM", Channel = 0x51 },
            ],
        };

        var result = TraceBundleReferenceMigration.Migrate(
            dto, new Dictionary<string, string>(StringComparer.Ordinal));

        result.WatchedSignals.Single().Channel.Should().Be(0x51,
            "迁移重建 DTO 时不得丢掉通道");
    }
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceSessionServiceTests|FullyQualifiedName~TraceBundleReferenceMigrationTests"`
Expected: 编译失败（`BundleWatchedSignalDto.Channel`、`WatchedSignalRow.Channel` 未定义）。

- [ ] **Step 3: 实现**

`TraceSessionBundle.cs` 的 `BundleWatchedSignalDto` 末尾加：

```csharp
    /// <summary>通道句柄（0..65535）；旧 bundle 无该字段 → 反序列化为 null（跨通道聚合）。</summary>
    [JsonPropertyName("channel")]
    public int? Channel { get; set; }
```

`TraceViewerViewModel/SessionFlow.cs` 与 `TraceSessionService.cs` 两处保存映射的 `new BundleWatchedSignalDto { ... }` 中加：

```csharp
                Channel = r.Channel?.Handle,
```

（`TraceSessionService.cs` 中对应 `w.Channel` 的那处同样加 `Channel = r.Channel?.Handle,`。）

`TraceSessionService.cs` 顶部补 `using PeakCan.HIL.Core;`；两处恢复 `new WatchedSignalRow(...)` 改为：

```csharp
                var row = new WatchedSignalRow(
                    w.CanIdHex, w.MessageName, w.SignalName, w.Unit, w.SourceId,
                    kind: ParseWatchRowKind(w.Kind),
                    channelId: w.Channel is { } h ? new ChannelId((ushort)h) : (ChannelId?)null);
```

（`staging` 分支的 `{ Alias = w.Alias }` 保留，`channelId:` 同样传入。）

`TraceBundleReferenceMigration.cs` 的 DTO 拷贝加：

```csharp
                Channel = row.Channel,
```

- [ ] **Step 4: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceSessionServiceTests|FullyQualifiedName~TraceBundleReferenceMigrationTests|FullyQualifiedName~WorkspaceStagingTests"`
Expected: PASS。

---

### Task 11: TraceViewerView watch 列表通道显示

**Files:**
- Modify: `src/PeakCan.Host.App/Views/TraceViewerView.xaml:570`（「信号」列之前）
- Modify: `tests/PeakCan.Host.App.Tests/Views/TraceViewerViewXamlTests.cs`

**Interfaces:**
- Consumes: `WatchedSignalRow.ChannelLabel` / `ChannelHint`（Task 9）。
- Produces: watch 列表新增「通道」列（`ChannelLabel` 文本 + `ChannelHint` ToolTip）。

- [ ] **Step 1: 写失败测试**

`TraceViewerViewXamlTests.cs` 追加：

```csharp
    [Fact]
    public void WatchGrid_Has_Channel_Column_With_Label_And_Hint_ToolTip()
    {
        var doc = System.Xml.Linq.XDocument.Load(
            Path.Combine(FindRepoRoot()!, "src/PeakCan.Host.App/Views/TraceViewerView.xaml"));
        var grid = WatchGrid(doc);

        grid.Descendants().Should().Contain(e => (string?)e.Attribute("Text") == "{Binding ChannelLabel}",
            "watch 行必须显示通道标签（ch{Handle} 或 全部通道）");
        grid.Descendants().Should().Contain(e => (string?)e.Attribute("ToolTip") == "{Binding ChannelHint}",
            "聚合旧行必须能提示跨通道");
    }
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewerViewXamlTests"`
Expected: FAIL（找不到 `ChannelLabel` 绑定）。

- [ ] **Step 3: 实现**

`src/PeakCan.Host.App/Views/TraceViewerView.xaml` 在 `<DataGridTextColumn Header="信号" Binding="{Binding DisplayName}" Width="*" MinWidth="90" />` 之前插入：

```xml
                                <DataGridTemplateColumn Header="通道" Width="52">
                                    <DataGridTemplateColumn.CellTemplate>
                                        <DataTemplate>
                                            <TextBlock Text="{Binding ChannelLabel}"
                                                       VerticalAlignment="Center"
                                                       TextTrimming="CharacterEllipsis"
                                                       ToolTip="{Binding ChannelHint}" />
                                        </DataTemplate>
                                    </DataGridTemplateColumn.CellTemplate>
                                </DataGridTemplateColumn>
```

- [ ] **Step 4: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~TraceViewerViewXamlTests"`
Expected: PASS。

---

### Task 12: AI 信号工具 `channels` pin 与 `ambiguous channels`

**Files:**
- Create: `src/PeakCan.Host.Analysis/ChatTools/SignalChannelArgs.cs`
- Modify: `src/PeakCan.Host.Analysis/ChatTools/SampleSignalsAtTool.cs`
- Modify: `src/PeakCan.Host.Analysis/ChatTools/GetSignalOverviewTool.cs`
- Modify: `src/PeakCan.Host.Analysis/ChatTools/SearchSignalTraceTool.cs`
- Modify: `tests/PeakCan.Host.App.Tests/Services/ChatTools/GetSignalOverviewToolTests.cs`
- Modify: `tests/PeakCan.Host.App.Tests/Services/ChatTools/SearchSignalTraceToolTests.cs`

**Interfaces:**
- Consumes: `ReplayFrame.Channel: ushort`；`SampleSignalsAtTool` 既有 `channels` 校验语义与 `channel_ambiguous` 文案。
- Produces:
  - `internal static class SignalChannelArgs { public static bool TryReadChannels(JsonObject args, int keyCount, out List<ushort?> channels, out string? error); }`
  - `GetSignalOverviewTool.TryDecodeSignalFrames(IReadOnlyList<ReplayFrame> frames, uint canId, Signal sig, ushort? channelPin, CancellationToken ct, out List<(double T, double V)> decoded, out string? error)`。
  - `get_signal_overview` / `search_signal_trace` 输入 schema 新增可选 `channels`；输出 stats 新增 `channel`（pin 时 handle，未 pin 为 null）。

- [ ] **Step 1: 写失败测试**

`GetSignalOverviewToolTests.cs` 追加（顶部补 `using PeakCan.Host.Core.Replay;` 已有，`FrameFlags` 已有）：

```csharp
    private static FakeChatToolContext MakeMultiChannelContext()
    {
        var dbc = ChatToolTestDbc.BuildBmsStatusDbc();
        var ctx = new FakeChatToolContext { CurrentDbc = dbc };
        ctx.TraceInfoValue = new TraceInfo(10, 1, true, null, 0, null, new[]
        {
            new TraceSourceInfo("src1", "Test", "test.asc", 2, null),
        });
        var a = new byte[8]; a[0] = 1;
        var b = new byte[8]; b[0] = 9;
        ctx.Frames.Add(new ReplayFrame(1.0, 0x182, 8, a, FrameFlags.None, Channel: 0x51));
        ctx.Frames.Add(new ReplayFrame(2.0, 0x182, 8, b, FrameFlags.None, Channel: 0x52));
        return ctx;
    }

    [Fact]
    public async Task MultiChannel_Without_Channels_Returns_Ambiguous_Error()
    {
        var ctx = MakeMultiChannelContext();
        var tool = new GetSignalOverviewTool(ctx, NullLogger<GetSignalOverviewTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BmsFaultState"]}""", CancellationToken.None);

        var item = JsonNode.Parse(result)!["signals"]!.AsArray()[0]!;
        item["error"]!.GetValue<string>().Should().Contain("ambiguous channels");
        item["error"]!.GetValue<string>().Should().Contain("81").And.Contain("82");
    }

    [Fact]
    public async Task MultiChannel_With_Channels_Pins_Only_That_Channel()
    {
        var ctx = MakeMultiChannelContext();
        var tool = new GetSignalOverviewTool(ctx, NullLogger<GetSignalOverviewTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BmsFaultState"],"channels":[81]}""", CancellationToken.None);

        var item = JsonNode.Parse(result)!["signals"]!.AsArray()[0]!;
        item["statistics"]!["min"]!.GetValue<double>().Should().Be(1);
        item["statistics"]!["max"]!.GetValue<double>().Should().Be(1);
        item["channel"]!.GetValue<int>().Should().Be(0x51);
        item["total_frames"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public async Task SingleChannel_Without_Channels_Still_Works()
    {
        var ctx = MakeContextWithFrames();
        var tool = new GetSignalOverviewTool(ctx, NullLogger<GetSignalOverviewTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BmsFaultState"]}""", CancellationToken.None);

        var item = JsonNode.Parse(result)!["signals"]!.AsArray()[0]!;
        item["error"].Should().BeNull("单通道不需要 pin");
        item["statistics"]!["max"]!.GetValue<double>().Should().Be(10.0);
    }

    [Theory]
    [InlineData("""{"signal_keys":["0x182.BmsFaultState"],"channels":[1,2]}""")]
    [InlineData("""{"signal_keys":["0x182.BmsFaultState"],"channels":["x"]}""")]
    [InlineData("""{"signal_keys":["0x182.BmsFaultState"],"channels":[-1]}""")]
    [InlineData("""{"signal_keys":["0x182.BmsFaultState"],"channels":[70000]}""")]
    public async Task Invalid_Channels_Array_Returns_Parameter_Error(string args)
    {
        var ctx = MakeContextWithFrames();
        var tool = new GetSignalOverviewTool(ctx, NullLogger<GetSignalOverviewTool>.Instance);

        var result = await tool.ExecuteAsync(args, CancellationToken.None);

        JsonNode.Parse(result)!["error"]!.GetValue<string>().Should().Contain("channels");
    }
```

`SearchSignalTraceToolTests.cs` 追加：

```csharp
    [Fact]
    public async Task MultiChannel_Without_Channels_Returns_Ambiguous_Error()
    {
        var ctx = MakeContextWithFrames();
        ctx.Frames.Add(new ReplayFrame(0.0, 0x182, 8, new byte[8], FrameFlags.None, Channel: 0x52));
        var tool = new SearchSignalTraceTool(ctx, NullLogger<SearchSignalTraceTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BatteryVoltage"],"t_start":0,"t_end":10}""", CancellationToken.None);

        JsonNode.Parse(result)!["signals"]!.AsArray()[0]!["error"]!.GetValue<string>()
            .Should().Contain("ambiguous channels");
    }

    [Fact]
    public async Task MultiChannel_With_Channels_Pins_Channel()
    {
        var ctx = MakeContextWithFrames();
        ctx.Frames.Add(new ReplayFrame(0.0, 0x182, 8, new byte[8], FrameFlags.None, Channel: 0x52));
        var tool = new SearchSignalTraceTool(ctx, NullLogger<SearchSignalTraceTool>.Instance);

        var result = await tool.ExecuteAsync(
            """{"signal_keys":["0x182.BatteryVoltage"],"channels":[81],"t_start":0,"t_end":10}""",
            CancellationToken.None);

        var item = JsonNode.Parse(result)!["signals"]!.AsArray()[0]!;
        item["error"].Should().BeNull();
        item["channel"]!.GetValue<int>().Should().Be(0x51);
        item["samples"]!.AsArray().Should().HaveCount(5);
    }
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~GetSignalOverviewToolTests|FullyQualifiedName~SearchSignalTraceToolTests"`
Expected: FAIL（未识别 `channels`，多通道时仍混合解码）。

- [ ] **Step 3: 实现共享参数解析并迁移 `SampleSignalsAtTool`**

新建 `src/PeakCan.Host.Analysis/ChatTools/SignalChannelArgs.cs`：

```csharp
using System.Text.Json.Nodes;

namespace PeakCan.Host.Analysis.ChatTools;

/// <summary>信号类工具共享的 <c>channels</c> 平行数组解析（与 signal_keys 对齐）。</summary>
internal static class SignalChannelArgs
{
    public static bool TryReadChannels(
        JsonObject args, int keyCount, out List<ushort?> channels, out string? error)
    {
        channels = new List<ushort?>();
        error = null;
        if (!args.TryGetPropertyValue("channels", out var channelsNode) || channelsNode is null)
        {
            channels.AddRange(Enumerable.Repeat<ushort?>(null, keyCount));
            return true;
        }
        if (channelsNode is not JsonArray nodes || nodes.Count > keyCount)
        {
            error = "'channels' must be an array of integers 0..65535 no longer than signal_keys";
            return false;
        }
        for (var i = 0; i < keyCount; i++)
        {
            if (i >= nodes.Count || nodes[i] is null)
            {
                channels.Add(null);
                continue;
            }
            if (nodes[i] is not JsonValue value
                || !value.TryGetValue<int>(out var channel)
                || channel is < 0 or > 65535)
            {
                error = "'channels' must be an array of integers 0..65535 no longer than signal_keys";
                return false;
            }
            channels.Add((ushort)channel);
        }
        return true;
    }
}
```

`SampleSignalsAtTool.cs`：把 `if (!TryReadChannels(args, keys.Count, out var channels, out error))` 改为 `if (!SignalChannelArgs.TryReadChannels(args, keys.Count, out var channels, out error))`；删除私有 `TryReadChannels` 方法（整段，约 285-318 行）。

- [ ] **Step 4: 实现 `GetSignalOverviewTool` 与 `SearchSignalTraceTool`**

`GetSignalOverviewTool.cs`：
- `DefinitionSchema` 在 `message_names` 属性后加：

```json
,"channels":{"type":"array","items":{"type":["integer","null"],"minimum":0,"maximum":65535},"description":"Optional, parallel to signal_keys. Pins the CAN channel for a key; entries may be null. If omitted and the matched frames span multiple channels, that key returns an error."}
```

- `ExecuteCoreAsync` 解析 keys 后加：

```csharp
        if (!SignalChannelArgs.TryReadChannels(args, keys.Count, out var channelPins, out var channelError))
            return Task.FromResult(new JsonObject
            {
                ["error"] = channelError ?? "'channels' must be an array of integers 0..65535 no longer than signal_keys",
            }.ToJsonString());
```

- 循环里 `var decoded = DecodeSignalFrames(allFrames, canId, sig, ct);` 改为：

```csharp
            if (!TryDecodeSignalFrames(allFrames, canId, sig, channelPins[i], ct,
                                       out var decoded, out var decodeError))
            {
                signals.Add(new JsonObject { ["key"] = key.Key, ["error"] = decodeError });
                continue;
            }
```

- `stats["total_frames"] = decoded.Count;` 后加：

```csharp
            stats["channel"] = channelPins[i] is { } pin ? JsonValue.Create(pin) : null;
```

（注意 `keys` 是 `List<SignalKeyRef>`，循环用 `for (var i = 0; i < keys.Count; i++)` 替代 `foreach`。）

- 在 `DecodeSignalFrames` 后新增：

```csharp
    /// <summary>
    /// 带通道 pin 的解码：pin 有值只取该通道帧；无 pin 且匹配帧跨多通道时返回
    /// per-key 错误（与 SampleSignalsAtTool 的 channel_ambiguous 文案一致），不混合。
    /// </summary>
    internal static bool TryDecodeSignalFrames(
        IReadOnlyList<ReplayFrame> frames, uint canId, Signal sig,
        ushort? channelPin, CancellationToken ct,
        out List<(double T, double V)> decoded, out string? error)
    {
        error = null;
        var matched = new List<ReplayFrame>();
        var channels = new SortedSet<ushort>();
        foreach (var f in frames)
        {
            if (!MatchesSignalFrame(f, canId)) continue;
            matched.Add(f);
            channels.Add(f.Channel);
        }

        if (channelPin is ushort pin)
        {
            matched = matched.Where(f => f.Channel == pin).ToList();
        }
        else if (channels.Count > 1)
        {
            error = $"ambiguous channels: {string.Join(", ", channels)}; pass channels to pin one";
            decoded = new List<(double T, double V)>();
            return false;
        }

        decoded = new List<(double T, double V)>(matched.Count);
        foreach (var f in matched)
            decoded.Add((f.Timestamp, SignalDecoder.Decode(f.Data, sig)));
        return true;
    }
```

（原有 4 参 `DecodeSignalFrames` 保持不变，供 `AnalyzeTimingSequenceTool` / `AnomalyScanTool` 继续使用。）

`SearchSignalTraceTool.cs`：
- `DefinitionSchema` 在 `message_names` 属性后加：

```json
,"channels":{"type":"array","items":{"type":["integer","null"],"minimum":0,"maximum":65535},"description":"Optional, parallel to signal_keys. Pins the CAN channel for a key; entries may be null. If omitted and the matched frames span multiple channels, that key returns an error."}
```
- `ExecuteCoreAsync` 解析 keys 后加：

```csharp
        if (!SignalChannelArgs.TryReadChannels(args, keys.Count, out var channelPins, out var channelError))
            return Task.FromResult(new JsonObject
            {
                ["error"] = channelError ?? "'channels' must be an array of integers 0..65535 no longer than signal_keys",
            }.ToJsonString());
```

- 循环改 `for (var i = 0; i < keys.Count; i++)`；解码改为：

```csharp
            if (!GetSignalOverviewTool.TryDecodeSignalFrames(
                    allFrames, canId, sig, channelPins[i], ct, out var decoded, out var decodeError))
            {
                signals.Add(new JsonObject { ["key"] = key.Key, ["error"] = decodeError });
                continue;
            }
```

- `stats["sample_count"] = downsampled.Count;` 后加：

```csharp
            stats["channel"] = channelPins[i] is { } pin ? JsonValue.Create(pin) : null;
```

- [ ] **Step 5: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~GetSignalOverviewToolTests|FullyQualifiedName~SearchSignalTraceToolTests|FullyQualifiedName~SampleSignalsAtToolTests|FullyQualifiedName~ChatToolsRegressionTests"`
Expected: PASS。

---

### Task 13: 全链路定向回归与验收核对

**Files:** 无代码改动（验证任务）。

- [ ] **Step 1: 运行 Phase 1–3 全部相关测试（定向）**

Run:

```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ChannelLabelResolverTests|FullyQualifiedName~SignalViewModelTests|FullyQualifiedName~SignalChartViewModelTests|FullyQualifiedName~SignalViewModelClickHandlerTests|FullyQualifiedName~SignalDataViewSelectionSyncTests|FullyQualifiedName~SignalDataViewLayoutTests|FullyQualifiedName~EvidenceLocatorTests|FullyQualifiedName~SelectionOwnershipTests|FullyQualifiedName~TraceStatsTests|FullyQualifiedName~TraceViewModelTests|FullyQualifiedName~LiveFrameSlotTests|FullyQualifiedName~DbcDecodeBackgroundServiceTests|FullyQualifiedName~DbcLayoutViewModelTests|FullyQualifiedName~DbcViewModelTests|FullyQualifiedName~DbcApiTests|FullyQualifiedName~V8EngineFactoryTests|FullyQualifiedName~TraceChartViewModelTests|FullyQualifiedName~TraceViewerChannelWatchTests|FullyQualifiedName~ProposeToWatchListToolTests|FullyQualifiedName~TraceViewerViewModelRebuildSignalsTests|FullyQualifiedName~TraceViewerMessageWatchTests|FullyQualifiedName~TraceViewerViewModelChartWiringTests|FullyQualifiedName~TraceViewerViewModelCanIdFilterTests|FullyQualifiedName~TraceViewerViewModelTests|FullyQualifiedName~TraceViewerJ1939FlowTests|FullyQualifiedName~WatchReorderFlowTests|FullyQualifiedName~ViewportRestoreFlowTests|FullyQualifiedName~GreenLineAnchorFlowTests|FullyQualifiedName~TraceSessionServiceTests|FullyQualifiedName~TraceBundleReferenceMigrationTests|FullyQualifiedName~WorkspaceStagingTests|FullyQualifiedName~TraceViewerViewXamlTests|FullyQualifiedName~GetSignalOverviewToolTests|FullyQualifiedName~SearchSignalTraceToolTests|FullyQualifiedName~SampleSignalsAtToolTests|FullyQualifiedName~ChatToolsRegressionTests"
```

Expected: PASS。

- [ ] **Step 2: 按 spec §9 验收清单逐条核对**

- Phase 1：两通道同报文同名信号 16/32 → `SignalDataView` 两行带标签；曲线/统计/CSV 带通道标签；证据带 `ChannelHandle` 且反向定位选对行；Trace Top-20 按通道分行且「设为过滤」同时设 `ChannelFilter`；单通道既有测试不变。
- Phase 2：DBC 实时面板两通道同报文独立显示、选择器切换、默认最近通道、无通道提示；`getSignal` 两参兼容且返回 `channel`/`channelLabel`、三参支持数值/`chN`/`0xHH`/连接名、`decode(frame)` 按通道缓存。
- Phase 3：离线多通道 ASC 添加 watch 自动按通道拆行；旧 bundle 无通道字段聚合加载并提示；图表/统计按通道区分；AI 工具多通道未 pin 返回 `ambiguous channels`、pin 后精确返回。
- 核对结果写进最终汇报；若有未覆盖项，补测试后再宣告完成。
