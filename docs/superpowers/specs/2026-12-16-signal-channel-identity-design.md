# 信号通道身份（Signal Channel Identity）设计

- 日期：2026-12-16
- 状态：已实施（`a6174727 feat(signal): include channel identity across signal flows`，Phase 1–3 落地，2026-12 提交；2026-12-28 按 main 核对回填。原状态：待评审）
- 触发：外部审核 P0-1「多通道信号混合」；本文把同一问题横展到实时信号主链路、证据选中、DBC 实时面板、脚本 API、离线 TraceViewer 与 AI 信号工具
- 关联先例：`2026-12-08-peakcan-mcp-sample-signals-at-design.md`（`channels` pin + `channel_ambiguous`）、`2026-12-06-unified-transmit-view-design.md`（`ChannelId?` 语义）

## 1. 背景与目标

当前信号链路的身份只包含报文与信号名，不含通道。两个通道同时发送同一 DBC 报文、同名信号（例如值 16 与 32）时：

- 实时信号表只显示一行，后到帧覆盖先到帧（`SignalViewModel/FrameIngestFlow.cs:38,191,280-284`）；
- 曲线、统计、CSV 导出共用 `"Message.Signal"` 字符串键（`FrameIngestFlow.cs:173`、`SignalChartViewModel.cs:81-83`、`StatisticsExportFlow.cs:13-95`）；
- 选中键 `(Message, Signal)` 无法区分通道，证据反向定位会选错行（`SelectionFlow.cs:50,67,83,122`、`EvidenceLocator.cs:289-330`）；
- DBC 实时字节面板、脚本 `dbc.getSignal`、离线 TraceViewer watch 行、AI 信号工具同样存在跨通道混合。

**目标**：把通道纳入信号身份，使上述所有消费面不再静默混合；通道标签统一（连接名优先，回退 `ch{Handle}`）；不破坏单通道场景与已有脚本/会话文件。

**成功标准**：

1. 两通道发送同一报文同名信号时，实时表格出现两行（各带通道标签），曲线/统计/CSV/证据/脚本/离线 watch/AI 工具均按通道区分；
2. 单通道场景行为与现状一致；
3. 旧脚本 `dbc.getSignal(message, signal)` 两参调用继续可用；
4. 旧 `.tmtrace`（无通道字段）可正常加载并明确标注为跨通道聚合；
5. 原有定向测试迁移后全绿，新增多通道回归测试。

## 2. 范围与已确认决策

### 2.1 已确认决策

| 主题 | 决定 |
|---|---|
| 覆盖边界 | 全链路，一个 spec 分 3 个 Phase：①实时信号主链路 + 证据选中 + Trace Top-20；②DBC 实时面板 + 脚本 `DbcApi`；③离线 TraceViewer + AI 信号工具 |
| 通道标签 | 连接名优先（`ChannelConnection.Name`），未连接/离线/测试回退 `ch{Handle}`；信号表格始终显示「通道」列 |
| 脚本 API | 兼容优先：`getSignal(message, signal)` 两参保持可用，返回对象新增 `channel` / `channelLabel`；新增可选第三参按通道精确取值；`decode(frame)` 缓存键含通道 |
| DBC 实时面板 | 增加通道选择器；`LiveFrameSlot` 按 `(ChannelId, messageId)` 存每通道最新帧；默认选最近收到该报文帧的通道 |
| 离线 Watch | 默认按通道拆行：`WatchedSignalRow` 增加 `Channel` 身份；多通道信号添加 watch 时每通道一行；旧 `.tmtrace` 无通道行按「全部通道聚合」读取并标注提示 |
| Trace ID 统计 | 纳入 Phase 1：Top-20 按 `(通道, ID, 格式)` 分行；点击「设为过滤」同时设置 `ChannelFilter` |
| 身份模型 | 强类型身份（见 §4）：实时 `SignalRowKey(ChannelId, Message, Signal)`；离线 `WatchedSignalKey(SourceId?, Channel, CanIdHex, SignalName)` |

### 2.2 非目标

- 全局 `StatsViewModel`（FPS / 总线负载）是总线级聚合指标，没有信号维度，不纳入。
- P0-2 回放输出通道映射（`ReplayFrameSinkAdapter` 丢弃 `ReplayFrame.Channel`）是另一个问题，本 spec 不处理。
- 不改 `TraceFilterSpec` 的 ID 过滤语义（`IdListText` 仍不区分格式/通道）；只有 Top-20 的「设为过滤」额外写 `ChannelFilter`。
- 不改 `SignalDecoder` / DBC 解析 / 帧格式匹配规则。
- 不改移动端（`PeakCan.Host.Mobile.Core`）的独立工具实现。

## 3. 事实与证据（已核实）

| 事实 | 证据 |
|---|---|
| 实时信号待应用缓冲键为 `(Message, Signal)`；`Upsert` 只比 Message+Signal | `src/PeakCan.Host.App/ViewModels/SignalViewModel/FrameIngestFlow.cs:38,191,280-284` |
| 帧身份已写入 `SignalEntry`（`ChannelHandle` / `TimestampMicroseconds` / `FrameIdRaw` / `FrameIsExtended`），但 `ChannelHandle` 未进入行身份 | `FrameIngestFlow.cs:88,124,153`、`SignalEntry.cs:85-137` |
| 曲线样本键为 `"Message.Signal"`；图表字典/统计/CSV 全部按该字符串键 | `FrameIngestFlow.cs:173,196`、`SignalChartViewModel.cs:81-83,137`、`SignalChartViewModel/StatisticsExportFlow.cs:13-95` |
| 表格列无通道；过滤只比 Message+Signal | `Views/SignalDataView.xaml:67-82`、`SignalViewModel/FilterFlow.cs:31-127` |
| 选中键为 `(Message, Signal)`；证据发布者与反向定位只按 message+signal 找行 | `SignalViewModel/SelectionFlow.cs:50,67,83,122,164,183`、`Workspace/Context/SignalSelectionPublisher.cs:40-65`、`Workspace/Context/EvidenceLocator.cs:289-330` |
| `EvidenceRef` 已携带 `ChannelHandle`；Trace 侧定位已按 `Channel.Handle` 过滤 | `Workspace/Context/EvidenceRef.cs:21`、`EvidenceLocator.cs:457,507,591` |
| `DbcDecodeBackgroundService` 把每帧（含通道）交给 `SignalViewModel.ApplyFrame`，无按通道过滤 | `Services/DbcDecodeBackgroundService.cs:164-190` |
| DBC 实时单槽按 `messageId` 存取 | `Services/DbcDecodeBackgroundService.cs:189`、`Services/LiveFrameSlot.cs:32-76`、`DbcViewModel/LiveFlow.partial.cs:99,138` |
| 脚本 `DbcApi` 缓存键为 `"Message.Signal"`，`GetSignal` 无通道参数 | `Services/Scripting/DbcApi.cs:26`、`Services/Scripting/DbcApi/QueryFlow.partial.cs:43-50,73-76`、`IScriptDbcApi.cs:27` |
| Trace Top-20 统计键为 `(RawId, IsExtended)`，跨通道合并；帧表格/过滤/导出已有通道列 | `TraceViewModel/ReceptionFlow.cs:113-115`、`TraceViewModel/HighlightFilterFlow.cs:10-24`、`TraceViewModel/StatsFlow.cs:14-115`、`Views/TraceView.xaml:78-84,403,500-530`、`TraceViewModel/ExportFlow.cs:81` |
| 离线 watch 行身份为 `(CanIdHex, SignalName, SourceId)`；分桶键为 `(RawId, IsExtended)`；图表 `EffectiveKey` 不含通道 | `PeakCan.Host.Analysis/ViewModels/WatchedSignalRow.cs:103-110`、`TraceViewerViewModel/SignalFlow.cs:55,174-205,220-260`、`TraceChartSeries.cs:16-66` |
| 离线 `.tmtrace` 保存/恢复 watch 行有两处映射；DTO 无通道字段 | `TraceViewerViewModel/SessionFlow.cs:166-174`、`Services/Trace/TraceSessionService.cs:156-160,276,388`、`Services/Trace/TraceSessionBundle.cs:270-300`、`Workspace/Recovery/TraceBundleReferenceMigration.cs:51-54` |
| AI `GetSignalOverviewTool` / `SearchSignalTraceTool` 解码帧只按 ID+格式过滤，不区分通道 | `PeakCan.Host.Analysis/ChatTools/GetSignalOverviewTool.cs:106-127`、`SearchSignalTraceTool.cs:90` |
| AI `SampleSignalsAtTool` 已有 `channels` pin + `channel_ambiguous` 错误（对齐先例） | `PeakCan.Host.Analysis/ChatTools/SampleSignalsAtTool.cs:138-161,285-315` |
| `ChannelId` 为 `readonly record struct ChannelId(ushort Handle)`，`ToString()` 为 `ch{Handle}`，`None` 为默认值 0 | `peakcan-hil-core/src/PeakCan.HIL.Core/ChannelId.cs` |
| 通道连接集合提供 `Channel.Id` 与 `Name` | `ViewModels/ChannelConnection.cs`、`Services/ChannelConnectionCoordinator.cs:86` |
| 按通道建键的现有先例 | `Services/Bench/BenchFrameHub.cs:9`（`BenchFrameKey(Channel, RawId, IsExtended)`） |

## 4. 身份模型与共享规则

### 4.1 实时身份：`SignalRowKey`

新增（`src/PeakCan.Host.App/ViewModels/SignalRowKey.cs`）：

```csharp
public readonly record struct SignalRowKey(
    ChannelId Channel,
    string Message,
    string Signal);
```

- `SignalEntry`：`ushort ChannelHandle` 替换为 `ChannelId Channel`（init-only，行身份的一部分）；新增可通知属性 `string ChannelLabel`；新增计算属性 `SignalRowKey Key => new(Channel, Message, Signal)`；`UpdateFrom` 同步 `ChannelLabel` 与现有帧身份字段。
- 行身份 = `(Channel, Message, Signal)`；`ChannelId.None`（Handle=0）也是合法通道身份（`ch0`），不与其它通道合并。
- `SignalViewModel._pendingEntries` / `_pendingChartSamples`、`Latest`、`FilteredSignals`、`Upsert`、`ApplyFilter`、`SameKeysInOrder` 全部改用 `SignalRowKey`。
- 合并缓冲上限从「信号种类数」变为「通道数 × 信号种类数」，仍按帧率无关的有界策略工作。

### 4.2 离线身份：`WatchedSignalKey`

新增（`src/PeakCan.Host.Analysis/ViewModels/WatchedSignalKey.cs`）：

```csharp
public readonly record struct WatchedSignalKey(
    string? SourceId,
    ChannelId? Channel,
    string CanIdHex,
    string SignalName);
```

- `WatchedSignalRow` 新增 `ChannelId? Channel { get; init; }` 与 `WatchedSignalKey Key => new(SourceId, Channel, CanIdHex, SignalName)`。
- `Channel == null` 只用于旧 `.tmtrace` 或「无帧时先建行」的聚合态；**不得**用 `ChannelId.None` 当哨兵（ch0 是合法通道）。
- `WatchedSignalRow.SignalKey` 保持现有 `"{CanIdHex}.{SignalName}[.{SourceId}]"` 格式不变（`SignalFlow.cs:82-90` 依赖它解析 idHex）；通道差异由 `TraceChartSeries.Channel` / `EffectiveKey` 表达。

### 4.3 通道标签解析器

新增 `IChannelLabelResolver`（`src/PeakCan.Host.App/Services/IChannelLabelResolver.cs`）与实现 `ChannelLabelResolver`：

```csharp
public interface IChannelLabelResolver
{
    string Resolve(ChannelId channel);
    bool TryParse(string text, out ChannelId channel);
}
```

- `Resolve`：在 `ChannelConnectionCoordinator.Connections` 中按 `c.Channel.Id == channel` 查找，命中且 `Name` 非空 → 返回 `Name`；否则返回 `channel.ToString()`（`ch{Handle}`）。
- `TryParse`：接受十进制 handle（0..65535）、`ch{N}`（不区分大小写）、`0x{hex}`（handle 十六进制）、以及连接名（`OrdinalIgnoreCase`）；重名或无法解析返回 `false`。
- 线程约束：`Resolve` 只在 UI 线程调用（`SignalViewModel.DrainPending`、`TraceViewModel.RefreshStats`、DBC 面板、脚本查询均在 UI/调用线程；`ApplyFrame` 工作线程不解析标签）。
- 未注入时使用回退实现（`channel.ToString()`），保证无 shell/无连接列表的测试与既有构造点行为确定。
- 显示名规则：`SignalLabelFormatter.Format(signal, channelLabel) => $"{signal} ({channelLabel})"`，用于曲线图例、统计条、CSV 表头；信号表格使用独立「通道」列（`ChannelLabel`）。

### 4.4 兼容规则

- 证据边界：`EvidenceRef.ChannelHandle` 保持 `ushort`，由 `row.Channel.Handle` 填充；证据结构不变。
- 脚本两参 `getSignal` 行为见 §6.3。
- 旧 `.tmtrace` watch 行 `Channel == null` → 跨通道聚合读取并在 UI 标注「全部通道 / 跨 N 通道」提示，不静默混值（见 §7）。
- 旧测试中钉 `(Message, Signal)` 键的断言随身份迁移更新；单通道用例期望值不变。

## 5. Phase 1：实时信号主链路 + 证据选中 + Trace Top-20

### 5.1 `SignalViewModel`

- `ApplyFrame`（工作线程）：`channel = frame.Channel`；构造 `SignalEntry` 时填 `Channel = channel`（不解析标签）；`chartSamples` 键改为 `SignalRowKey(channel, message.Name, signal.Name)`；`_pendingEntries` / `_pendingChartSamples` 键同步。
- `DrainPending`（UI 线程）：对每条 entry 设置 `entry.ChannelLabel = _channelLabels.Resolve(entry.Channel)`（若与现有行相同键则 `UpdateFrom` 更新标签）；排序与图表 `AppendSample` 改传 `SignalRowKey`。
- `Upsert`：按 `entry.Key`（Channel+Message+Signal）匹配已有行，命中原地 `UpdateFrom`，未命中追加。
- `ApplyFilter` / `SameKeysInOrder`：按 `SignalRowKey` 比较可见键序列；搜索文本匹配 `Message`、`Signal` 或 `ChannelLabel`（大小写不敏感）。
- 选中：`SelectedSignalKey` 改为 `SignalRowKey?`；`FindByKey(SignalRowKey?)`、`SelectSignalByKey(SignalRowKey)`、`ExistsInLatest(SignalRowKey)`、`DescribeSignal(SignalRowKey)`（返回含通道标签的显示文案）。
- 绘图：`OnSignalSelectionChanged(SignalRowKey key, bool isSelected)` 使用 `SignalLabelFormatter.Format(key.Signal, _channelLabels.Resolve(key.Channel))` 作为图表 display name；`HandlePlotCheckboxClick(SignalEntry entry, bool isChecked)` 传 `entry.Key`；`PlotAll` 为每个 `entry.Key` 调 `AddSignal`，display name 用 `entry.ChannelLabel`。
- 构造：`SignalViewModel(SignalChartViewModel? chartVm = null, IChannelLabelResolver? channelLabels = null)`；DI 注册 `IChannelLabelResolver` 单例（`AppHostBuilder/ViewModelsBatch2Flow.cs:276-277` 附近）。
- `Reset` / `ClearSelectionOnReset`：清空 typed 键，行为不变。

### 5.2 `SignalChartViewModel`

- `_seriesByKey` / `_displayNames` / `_colorIndex` / `_pendingPoints` 全部改为 `Dictionary<SignalRowKey, ...>`。
- API：`AddSignal(SignalRowKey key, string displayName)`、`RemoveSignal(SignalRowKey key)`、`AppendSample(SignalRowKey key, double physicalValue, ulong timestampMicroseconds)`。
- `SignalStatistics` 记录：`(SignalRowKey Key, string DisplayName, double Min, double Max, double Average, int SampleCount)`；`GetStatistics()` 按 typed key 输出；`DisplayName` 含通道标签。
- `ExportToCsv`：表头使用 `DisplayName`（含通道标签）；其余逻辑不变。
- `Reset` / `SignalCount` / `HasSignals` 不变。

### 5.3 视图

- `SignalDataView.xaml`：在「信号」列后新增 `DataGridTextColumn Header="通道" Binding="{Binding ChannelLabel}" Width="90"`；其余列不变。
- `SignalDataView.xaml.cs`：
  - `OnSignalSelectionChanged` 写 `vm.SelectedSignalKey = entry.Key`；null 分支用 `vm.ExistsInLatest(key)`（typed）；
  - `OnCellEditEnding` / `OnPlotCheckboxClick` 传 `entry.Key` / entry；
  - `OnVmPropertyChanged` / `SyncSelectionToKey` 使用 `FindByKey(vm.SelectedSignalKey)`（typed）。
- `SignalGraphicsView.xaml`：绑定不变；统计条 `DisplayName` 与曲线图例由 VM 提供含通道标签文案。

### 5.4 证据与反向定位

- `SignalSelectionPublisher`：`SelectedSignalKey` typed；`FindByKey(key)`；`ExistsInLatest(key)`；`EvidenceRef` 使用 `ChannelHandle: row.Channel.Handle`、`MessageName: key.Message`、`SignalName: key.Signal`；失败文案改用 `_vm.DescribeSignal(key)`（含通道标签）。
- `EvidenceLocator.LocateSignal`：`channel = new ChannelId(evidence.ChannelHandle)`；`signalName = string.IsNullOrEmpty(evidence.SignalName) ? message.Signals[0].Name : evidence.SignalName`（Signal 侧证据带具体信号名；Trace 侧证据保留首信号落点）；调用 `_signal.SelectSignalByKey(new SignalRowKey(channel, message.Name, signalName))`；失败文案包含通道标签。`LocateTrace` / `TryLocateFrame` / `ContainsFrame` 已有 `Channel.Handle` 过滤，无需改动。
- `SignalDataView` 选中同步与反向定位选中互不串行；被搜索过滤时保留键（现有行为）在 typed key 下成立。

### 5.5 Trace Top-20 ID 统计

- `TraceViewModel._messageCounts` 键改为 `(ushort ChannelHandle, uint RawId, bool IsExtended)`；`ReceptionFlow.cs:114` 用 `(f.Channel.Handle, f.Id.Raw, f.Id.IsExtended)`。
- `MessageIdStat`（`TraceViewModel.cs:12`）增加 `ushort ChannelHandle` 与 `string ChannelLabel`；`GetMessageIdStats` 每 `(通道, ID, 格式)` 输出一行，百分比仍以 `TotalFrameCount` 为分母。
- `MessageIdStatRow` 增加 `ChannelHandle`、`ChannelLabel`（init）；`StatsFlow.RefreshStats` 用 `IChannelLabelResolver.Resolve(new ChannelId(stat.ChannelHandle))` 填标签；`SameIdsInOrder` 同时比较 `IdHex`、`IsExtended`、`ChannelHandle`。
- `TraceView.xaml:500-530` 统计 DataGrid 新增「通道」列（`ChannelLabel`）；「设为过滤」保持绑定 `SetFilterToIdCommand`。
- `SetFilterToId`：`DbcMessageName = ""; ExcludeMatch = false; IdListText = row.IdHex; ChannelFilter = new ChannelId(row.ChannelHandle);`（两个字段都会触发 `TryRebuildSpec`；最终同时按 ID 与通道过滤）。
- `TraceViewModel` 构造增加可选 `IChannelLabelResolver? channelLabels = null`（未注入回退 `ch{Handle}`）。

### 5.6 Phase 1 测试

- `SignalViewModelTests`：新增两通道同信号分别 16/32 → `Latest` 两行、各自 `Channel`/`ChannelLabel` 正确；缓冲按 `(Channel, Message, Signal)` 合并与有界；单通道回归；选中键 typed 且 Drain 后保留；`DescribeSignal` 含通道。
- `SignalChartViewModelTests`：两通道两 series、统计两条、CSV 两列带通道标签；同通道重复采样行为不变。
- `SignalDataViewSelectionSyncTests` / `SignalViewModelClickHandlerTests`：选中/绘图按 typed key。
- `Workspace/Context/EvidenceLocatorTests` / `SignalSelectionPublisher` 相关测试：证据 `ChannelHandle` 正确；反向定位按证据通道选中对应行；被过滤/不存在文案含通道。
- `TraceViewModel` 统计测试：两通道同 ID 分行、`SameIdsInOrder` 含通道、`SetFilterToId` 同时设置 `ChannelFilter`。
- 既有 `(Message, Signal)` 键测试迁移到 `SignalRowKey`；`SignalDataViewLayoutTests` / `SignalGraphicsViewLayoutTests` 补通道列/模板断言（如适用）。

## 6. Phase 2：DBC 实时面板 + 脚本 `DbcApi`

### 6.1 `LiveFrameSlot`

- API 改为按 `(ChannelId, uint messageId)` 寻址：
  ```csharp
  public void SetTarget(ChannelId channel, uint messageId);
  public void ClearTarget();
  public void Publish(ChannelId channel, uint messageId, ReadOnlySpan<byte> data);
  public bool TryRead(ChannelId channel, uint messageId, out LiveFramePayload payload);
  public bool TryGetLastChannel(uint messageId, out ChannelId channel);
  public void Clear();
  ```
- `Publish` 总是记录 `lastChannel[messageId] = channel`（供 DBC 面板默认选择最近通道；字典按已解码报文 ID 有界，`Clear()` 清空）；仅当目标 `(channel, messageId)` 匹配时才拷贝载荷。
- `LiveFramePayload` 增加 `ChannelId Channel`，面板据此显示来源通道。
- `DbcDecodeBackgroundService.cs:189` 改为 `_liveSlot.Publish(frame.Channel, msg.Id, frame.Data.Span)`。

### 6.2 `DbcViewModel` / `DbcView`

- `DbcViewModel` 构造增加可选 `ChannelConnectionCoordinator? channelConnections = null`、`IChannelLabelResolver? channelLabels = null`。
- 新增：
  - `ObservableCollection<LiveChannelChoice> LiveChannelChoices`（`record LiveChannelChoice(ChannelId Channel, string Label)`）；
  - `LiveChannelChoice? SelectedLiveChannel`；
  - `string LiveChannelHint`（无已连接通道时提示，如「无已连接通道」）。
- 默认选择：消息选中时优先 `TryGetLastChannel(message.Id)` 命中的通道（若仍在已连接列表），否则第一个已连接通道；没有已连接通道 → 清目标并显示提示。
- 订阅 `Connections.CollectionChanged`：列表变化时重建 `LiveChannelChoices`；当前选中通道被移除时回退到最近通道/第一个已连接通道；无通道则清目标。
- `SyncLive`：`SetTarget(selected.Channel, message.Id)`；`RefreshLiveLayout`：`TryRead(selected.Channel, message.Id, out frame)`；`SetLiveVisible` / 停表逻辑不变。
- `DbcView.xaml` 实时面板工具条/页头加通道 ComboBox（`ItemsSource=LiveChannelChoices`、`SelectedItem=SelectedLiveChannel`、显示 `Label`）；无通道时显示 `LiveChannelHint`。

### 6.3 脚本 `DbcApi`

- `_signalValues` 改为 `ConcurrentDictionary<SignalRowKey, SignalSnapshot>`；`SignalSnapshot` 增加 `ChannelId Channel` 与 `long Sequence`（`Interlocked.Increment` 用于跨通道「最近」判定）。
- `Decode(CanFrame frame)`：用 `frame.Channel`；缓存键 `new SignalRowKey(frame.Channel, message.Name, signal.Name)`；返回对象增加 `channel`（handle 数值）与 `channelLabel`（解析器标签），保留 `message` / `signals` 原有字段。
- `GetSignal(string messageName, string signalName, object? channel = null)`（`IScriptDbcApi` 同步；ClearScript 下可选参数缺省为 null）：
  - `channel == null`：在所有通道的快照中取 `Sequence` 最大者（最近一帧），返回对象含 `value/raw/unit/timestamp` 以及 `channel`、`channelLabel`；
  - `channel != null`：经 `IChannelLabelResolver.TryParse` 解析（数值 handle、`"ch{N}"`、`"0x{hex}"`、连接名），按 `SignalRowKey(channel, message, signal)` 精确取值；解析失败或不存在返回 `null`。
- `DbcApi` 构造增加可选 `IChannelLabelResolver? channelLabels = null`（回退 `channel.ToString()`）。

### 6.4 Phase 2 测试

- `LiveFrameSlotTests`：目标按 `(channel, message)` 隔离；两通道同报文各存各的；`TryGetLastChannel` 记录最近通道；`Clear` 清空全部。
- `DbcDecodeBackgroundServiceTests`：两通道同报文分别发布；已有 `Channel = new ChannelId(0x51)` 用例回归。
- `DbcViewModelTests`：默认选最近通道；切换选择器读取对应通道；通道断开回退；无连接提示。
- `DbcApiTests`：两通道同信号缓存互不覆盖；`GetSignal` 两参返回最近值且含 `channel`/`channelLabel`；三参支持数值/`chN`/`0xHH`/连接名；未知通道返回 null；`Decode(frame)` 返回含 `channel`；旧两参调用回归。

## 7. Phase 3：离线 TraceViewer + AI 信号工具

### 7.1 Watch 行与帧计数

- `WatchedSignalRow`：新增 `ChannelId? Channel { get; init; }`（构造函数末尾可选参数 `channelId = null`）；`ChannelLabel => Channel?.ToString() ?? "全部通道"`；`ChannelHint`（`Channel == null` 且实际帧跨 N>1 通道时提示「跨 N 个通道，未固定通道」）。
- `RefreshFrameCounts` / `BucketFramesByCanId`：分桶键改为 `(ushort ChannelHandle, uint RawId, bool IsExtended)`；`row.Channel` 非空 → 仅取该通道桶；`row.Channel` 为空（旧行）→ 汇总该 ID 所有通道桶（保持旧行为）并设置 `ChannelHint`。
- `WatchedSignalKey` 用于判重与行匹配：`AddToWatch` / `AddToWatchForPicker` / `AddMessageToWatchForPicker` 判重包含通道。
- `AddToWatchForPicker(canId, signalName, sourceId, ChannelId? channel = null)`：传 `channel` → 只建/取该通道行；`channel == null` → 从已加载帧中取该信号（按 RawId + 格式）出现的不同通道：
  - 1 个通道 → 建该通道行；
  - N>1 个通道 → 每个通道建一行（新增批量方法 `AddToWatchForPickerAll(...)` 返回全部新建行，`TraceViewerView.xaml.cs:264` 的 picker 流程改用它；`FinalizePickerAdds` 接收全部行）；
  - 0 个通道（尚未加载帧）→ 建 `Channel = null` 行，后续多通道出现时显示 `ChannelHint`。
- 报文行 `AddMessageToWatchForPicker` 同样按通道拆分（无帧时 null 聚合）。
- `ProposeToWatchListTool`：使用同一拆分 helper；拿不到已加载帧时建 `Channel = null` 行。

### 7.2 图表、持久化与展示

- `TraceChartSeries` 增加 `ChannelId? Channel`；`BuildEffectiveKey(sourceId, messageName, signalKey, channel)` 在 `signalKey` 前插入 `ch{Handle}#` 段（channel 为空不插），`EffectiveKey` 含通道；`DisplayName` 追加 `({channelLabel})`（离线标签用 `ch{Handle}`）。同步更新 `BuildEffectiveKey` 的现有调用点（`TraceChartViewModel/AxisSyncFlow.cs:39` 等）与构造点。
- `TraceChartViewModel`：`SeriesManagementFlow` / `FocusCollapseFlow` / `AxisSyncFlow` / `StatisticsFlow` / `ViewportFlow` 全部使用含通道的 `EffectiveKey`；`WatchFlow` 的 `SeriesKeyMatches` 增加通道匹配（pinned 行只认领同通道 series；null 行认领 null/聚合 series；旧 series 无通道按 null 处理）。
- `WatchedSignalRow` 展示：`TraceViewerView.xaml` 的 watch 列表增加通道显示（「通道」列或工具提示，至少显示 `ChannelLabel`；聚合旧行显示 `ChannelHint`）。
- `.tmtrace`：
  - `BundleWatchedSignalDto` 新增 `[JsonPropertyName("channel")] public int? Channel { get; set; }`（0..65535；旧文件缺省 null）；
  - 保存：`TraceViewerViewModel/SessionFlow.cs:166-174` 与 `Services/Trace/TraceSessionService.cs:156-160` 写 `Channel = r.Channel?.Handle`；
  - 恢复：`TraceSessionService.cs:276,388` 读 `Channel = dto.Channel is { } h ? new ChannelId((ushort)h) : null`；
  - `TraceBundleReferenceMigration.cs:51-54` 拷贝 `Channel` 字段；
  - 旧 bundle（无 channel）恢复为 `Channel = null`，按聚合读取并显示 `ChannelHint`；新保存保留通道。

### 7.3 AI 信号工具

- `GetSignalOverviewTool` 与 `SearchSignalTraceTool`：
  - 输入 schema 增加可选 `channels` 数组（并行 `signal_keys`，元素 0..65535 整数或 null，长度 ≤ `signal_keys`）；校验规则复用/抽取 `SampleSignalsAtTool.TryReadChannels` 为共享 helper（`SignalChannelArgs`）。
  - `DecodeSignalFrames(frames, canId, sig, ushort? channelPin, ct)`：`channelPin` 有值 → 只取 `f.Channel == pin` 的帧；无值 → 匹配帧跨多通道时返回 per-key 错误 `"ambiguous channels: {list}; pass channels to pin one"`（与 `SampleSignalsAtTool` 文案一致，`channel_ambiguous` 语义），不混合；单通道不要求 pin。
  - 输出对象增加 `channel`（pin 时的 handle 或 null）等可选字段（附加字段不破坏旧消费者）；`SearchSignalTraceTool` 同样处理窗口过滤与错误项。
  - 工具描述（英文）补充 channels 说明；`SignalKeyResolver` 键格式不变。
- 说明：Analysis 层工具同时被桌面 chat 与 MCP 暴露；`channels` 是可选附加参数，旧调用不受影响；同步更新 `PeakCan.Host.App.Tests/Services/ChatTools/GetSignalOverviewToolTests.cs`、`SearchSignalTraceToolTests.cs`，以及 `PeakCan.Host.Mcp.Tests` 中直接断言工具输入 schema 的契约测试（如有）。

### 7.4 Phase 3 测试

- `TraceViewerViewModel` watch 测试：多通道 ASC 添加 watch 按通道拆行；单通道一行；无帧时 null 行；`RefreshFrameCounts` 按通道取数与聚合旧行 `ChannelHint`；图表 series `EffectiveKey` 区分通道；删除/重排按 `WatchedSignalKey`。
- `TraceSessionServiceTests` / bundle round-trip：新 bundle 保存 `channel` 并恢复；旧 bundle 无 `channel` 恢复为 null 聚合。
- `GetSignalOverviewToolTests` / `SearchSignalTraceToolTests`：未传 channels 且多通道 → per-key `ambiguous channels` 错误；传 channels → 只取该通道数据；单通道无 channels 正常；`SampleSignalsAtTool` 回归。
- `ProposeToWatchListTool` 测试（如已有）补多通道拆行。

## 8. 兼容性、性能与风险

- **脚本兼容**：`GetSignal(message, signal)` 两参调用继续工作；返回值新增字段不破坏旧脚本；`decode(frame)` 缓存键含通道，脚本显式拿 `frame.Channel` 可隔离。ClearScript 对可选 `object?` 参数的绑定需在实现阶段用脚本级测试验证（参照 `IScriptDbcApi.Load` 可选 `CancellationToken` 的既有注释）。
- **`.tmtrace` 兼容**：`channel` 为可选字段；旧文件读取为 null 聚合，不抛错；新文件保留通道；往返测试钉住。
- **证据兼容**：`EvidenceRef` 结构不变；`SignalSelectionPublisher` 只改变从行到 `SignalRowKey` 的查找方式；既有 Trace→Signal 定位文案/行为仅增加通道过滤与标签。
- **性能**：`SignalRowKey` 为值类型，字典键不产生堆分配；行/曲线/统计条数随活跃通道数线性增长（上限 = 通道数 × 信号种类数）；`LiveFrameSlot` 的 last-channel 字典按报文 ID 有界并在 DBC 重载 `Clear()` 时清空；`DbcApi` 缓存按 `(channel, message, signal)` 有界。
- **标签时效**：连接名变化/断开后，行 `ChannelLabel` 在下一次 drain 刷新；离线固定 `ch{Handle}`；DBC 面板监听 `ChannelConnections` 变化。
- **测试迁移**：`SignalViewModelTests`、`SignalChartViewModelTests`、`SignalDataViewSelectionSyncTests`、`SignalViewModelClickHandlerTests`、`EvidenceLocatorTests`、`DbcDecodeBackgroundServiceTests`、`LiveFrameSlotTests`、`DbcViewModelTests`、`DbcApiTests`、`TraceViewerViewModel*`、`TraceSessionServiceTests`、`GetSignalOverviewToolTests`、`SearchSignalTraceToolTests` 等需同步迁移/新增；按仓库规则只跑定向测试。
- **相邻问题**：P0-2（回放输出通道映射）与全局 StatsView 总线聚合不在此 spec；在实现计划中不得顺手修改。

## 9. 验收清单（逐 Phase）

**Phase 1**
- [ ] 两通道同报文同名信号分别 16/32：`SignalDataView` 显示两行、两通道标签；`Latest` 两行互不覆盖。
- [ ] 曲线两条 series、统计条两条、CSV 两列，均带通道标签。
- [ ] 选中/证据带 `ChannelHandle`；反向定位按证据通道选中正确行；失败文案含通道。
- [ ] Trace Top-20 按通道分行；点击「设为过滤」同时设置 `ChannelFilter`。
- [ ] 单通道行为与既有测试一致。

**Phase 2**
- [ ] DBC 实时面板两通道同报文各自独立显示；切换选择器正确切换；默认最近通道；无通道提示。
- [ ] 脚本 `getSignal(m, s)` 两参兼容且返回 `channel`/`channelLabel`；三参支持数值/`chN`/`0xHH`/连接名；`decode(frame)` 按通道缓存。

**Phase 3**
- [ ] 离线多通道 ASC 添加 watch 自动按通道拆行；旧 bundle 无通道字段聚合加载并提示；图表/统计按通道区分。
- [ ] AI `get_signal_overview` / `search_signal_trace` 多通道未 pin 返回 `ambiguous channels`，pin 后精确返回；与 `sample_signals_at` 一致。

## 10. 开放问题

无。所有影响设计的选择已在 §2.1 记录；实现细节（如 `ChannelLabelResolver` 注册位置、`LiveChannelChoice` 类型名）可在实现计划中按现有命名约定落地。
