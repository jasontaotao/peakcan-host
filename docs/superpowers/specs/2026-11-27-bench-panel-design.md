# 台架操作面板（Bench Panel）设计

日期：2026-11-27
状态：已实施（2026-11-28 合入 merge `6e0394a0`：BenchPanelStore / BenchCard / 计划快照 / 启动确认 / baseline backfill 等；2026-12-28 按 main 核对回填。原状态：待实现）
目标项目：`peakcan-host`
入口：视图菜单 →「台架面板」，独立非模态窗口（UDS/HIL 同款二级窗口先例）。
视觉参考：`docs/bench-panel-mockup.html`（单文件，双击即开）。规则以本 spec 为准。

## 0. 修订说明（v1 → v2）

v1 的核心链路（发送/周期/读回/持久化）成立，但有三处会让台架出错的语义问题，v2 全部改掉：

1. **未武装信号会被编码成 0**。v1 的「武装 = 进发送集」在 `DbcEncodeService` 的「未提供值留 0 位」语义下，等于每拍把未武装信号显式发 0。v2 改为**基线回填**：以该报文最近一帧 ECU 数据为底，只覆盖已武装的信号；没有基线帧且报文不全武装时拒绝发送。
2. **武装状态跨会话持久化**。v1 把 `armed` 写进布局文件，重启后武装意图还活着，一次误触就可能上线。v2 改为**武装只用会话级状态**，布局文件不存。
3. **mux 分支挂在卡上**。分支是报文级状态，v1 的卡级下拉造成双权威源和多卡分支冲突。v2 把分支选择器上移到组头，muxor 信号不再单独成卡。

另外按评审结论调整：周期调度从 VM 挪到 App 层 `BenchCyclicScheduler`；失败语义区分「编码失败」与「发送失败」；DBC 重载与通道切换停表；FD 写路径补 `BytesToDlc`；读回按帧级键（含通道）存储，不做 DBC 查表。

## 1. 背景与问题

台架上反复做的手动操作——设信号值、拨使能开关、盯电压电流——今天在 host 里走 DBC 发送面板：选报文、在表格里逐信号填值、点发送；下次来同样的活，全部重来。本需求把这几个高频操作做成一块可保存复用的操作面板，从 DBC 挑信号变成滑条/开关/下拉/数值表，按报文分组，一键调出整块面板。

对标能力：CANoe Panels / PCAN-Explorer Instrumentation Add-in（竞品扫描 2026-11-27 确认两仓皆零实现）。

## 2. 不做

- ODX/UDS 侧操作面板（studio 已有 ODX→suite 生成，不重做）。
- 脚本/AI 接口。
- XCP 标定卡片的可自定义化（`XcpCardPanelViewModel` 定死布局是既定设计，不动）。
- 自由摆放画布、仪表主题、趋势缩放（一期不做）。监视卡提供只读表盘/填充条/趋势，见 `2026-11-28-bench-instrument-controls-design.md`；仪表主题与趋势缩放在二期，见 `2026-11-29-bench-instrument-phase2-design.md`。
- 卡片自由拖放画布（一期纵向分组流，不做任意摆位）。
- 多面板文件切换（一期单面板）。
- 用户自定义功能组（一期按 DBC 报文自动分组；跨报文的功能组留给二期多面板）。
- 周期发送看门狗（应用崩溃时 ECU 保持最后一帧，属已知残余风险，见 §14）。

## 3. 现状事实（2026-11-27 实测）

- **发送链路现成**：`DbcSendViewModel.SendAsync`（`DbcSendViewModel.cs:175`）实现「字典值 → `DbcEncodeService.Encode` → bit31 判扩展 → `CanFrame` → `SendService.SendAsync`」。注意该方法**不检查返回的 `Result`**，断连时静默；面板必须自己检查 `IsSuccess`。
- **编码语义**：`DbcEncodeService.Encode` 按 `Message.Dlc` 分配字节；**未提供的信号留 0 位**；任一提供值越界抛 `DbcSignalValueOutOfRangeException`（整报文失败）；`Factor=0` 抛 `DbcSignalConfigurationException`；muxed 报文缺 muxor 抛 `DbcMultiplexorRequiredException`。
- **无范围信号**：DBC `[0|0]` 不会被归一化，原样进 `Signal.Min/Max`，这类信号只能编码 0（>`0` 或 `<0` 都会抛越界）。
- **周期发送现成但只能单报文**：`ICyclicDbcSendService.Start(Func<(Message, IReadOnlyDictionary<string,double>)>, TimeSpan)`（`ICyclicDbcSendService.cs:33`）是 DI singleton，`_capturedMessageId` 单报文语义，不能并行多报文。面板不复用它，另建多报文调度器。
- **信号选择弹窗现成**：`DbcTreePickerWindow(DbcTreePickerViewModel)`（`Views/DbcTreePickerWindow.xaml.cs:24`）返回 `IReadOnlyList<(uint CanId, string SignalName)>`；TraceViewer 在 `TraceViewerView.xaml.cs:147` 调用。
- **读回路径**：`LiveFrameSlot` 是单槽（只存当前选中报文），面板需多槽变体。`DbcDecodeBackgroundService` 只喂 `SignalViewModel` + 单槽，不改它。
- **TX 帧不回 router**：`SendService.SendAsync` 直接 `ch.WriteAsync`（`SendService.cs:101`），无 TX echo 进 `ChannelRouter`。若 PEAK 驱动配置了自收，会以普通 RX 帧出现；验收必须验证这一点（§13）。
- **FD 写路径有 bug**：`WriteFlow.partial.cs:100` 用 `DLC = min(frame.Dlc, 15)`，把**字节数当 DLC 码**；读方向 `NativeBindings.cs:44` 用 `DlcToBytes` 反解。12 字节 payload 会按 DLC 码 12（24 字节）发。面板支持 FD 前必须先修（§9.3）。
- **定时器接缝现成**：`ITimerFactory` / `ICyclicTimer`（`Core/Services/ITimerFactory.cs`），生产 `CyclicTimerFactory`，测试 `FakeTimerFactory`（`tests/PeakCan.Host.App.Tests/Services/FakeTimerFactory.cs`）。
- **通道**：`SendService.ActiveChannel` 是 `ICanChannel?`，`ICanChannel.Id` 是 `ChannelId(ushort Handle)`；无切换事件，需要每拍比对 `Id` 检测。
- **窗口宿主与持久化**：`WindowHostService.Show(WindowKey, factory)` 管缓存/几何；`WindowStateStore` 管窗口几何。`SendFrameLibrary` 用原子 `File.Move(overwrite)`、corrupt → 空；`MaxLoadFileBytes = 1 MiB` 的先例在 `HilPanelStateStore`。
- **HIL.Core 锁步 0.23.2**（`Directory.Packages.props:28`），本 spec 不改 hil-core。
- **DBC 事件**：`DbcService.Current` + `DbcLoaded` 事件；`DbcLoaded` 在 worker 线程触发，订阅者自己 marshal 到 UI。
- **帧时间戳**：`CanFrame.Timestamp` 是驱动侧微秒单调计数器，不是本机墙钟。

## 4. 范围

**做（一期）**

1. 独立窗口「台架面板」：工具条 + 按报文分组的卡片流。
2. 两种卡片：控制卡（绑定信号，参与编码发送）与监视卡（只显示实收值）。
3. 每卡「发送」武装开关（默认关，会话级）。
4. 基线回填发送：只覆盖武装信号，其余信号沿用最近一帧 ECU 数据。
5. 单次发送 + 全局周期发送 + 每组停发 + 全部停发。
6. 布局持久化（卡片引用/顺序/周期值/组停发与折叠/分支选择/用户选择的控件形态），不存武装。
7. DBC 重载存活：按「报文名+信号名」重绑，失配卡保留灰显。
8. 窗口几何持久化。
9. 启动周期前的确认清单。

**不做（一期）**

- 卡片任意摆位、自由画布。
- 多面板文件。
- 跨报文的自定义功能组。
- 发送去抖/合并（改动即值，下一拍取最新快照）。
- FD BRS/ESI 标志（一期只处理 FD 格式位，不暴露 BRS/ESI）。
- 看门狗。

## 5. UI 设计

### 5.1 窗口与工具条

- 900×600，非模态，标题「台架面板」；菜单「视图(_V) → 台架面板(_B)」。
- 工具条从左到右：
  - `＋ 添加信号`
  - `发送一次`
  - `全部停发`（独立、视觉上区别于其它按钮；点击立即停表并把所有组置为停发）
  - `周期 [100] ms`
  - `启动` / `停止`
  - 右侧状态区：`● 2 组周期中 · 最后发送 0.03s 前 · 通道 51`；停表时 `● 已停止（无通道）` 红字；空闲时 `已保存` 灰字。
- 「启动」在以下情况禁用：没有已武装的控制卡、无活动通道。Tooltip 写明原因。
- 卡片排序/删除不放工具条：选中卡片后右键菜单（上移/下移/删除），Delete 键删除。移动只在组内生效；跨组不允许。
- 空态：
  - DBC 未加载：居中「先打开一个 DBC」。
  - 面板无卡：虚线框「从 DBC 添加信号」。
- 关闭窗口 = 停周期（见 §10）。单次发送不因关窗被禁止。

### 5.2 分组

- 组由 DBC 报文自动决定，用户不选；组顺序 = 该组第一张卡的添加顺序。
- 组头：折叠箭头、报文名、`0x3A1 · 8 B · 3 卡`、状态胶囊、右侧 `停发/恢复`。
- 组内没有任何控制卡（纯监视组）时：胶囊恒为 `仅监视`（灰），且**不渲染 `停发/恢复`**——纯监视组没有可停的发送，按钮只会制造噪音（2026-11-28 实现裁决）。
- 其余情况状态胶囊优先级：`已停发`（灰） > `编码失败`（红） > `不可发送`（红，报文级阻塞，见 §6） > `无武装卡`（灰） > `周期中`（绿） > `未启动`（灰）。停发/恢复时清空该组上一次的错误。
- muxed 报文组头额外显示分支选择器：`分支 Group = [0 ▼]`。分支是**报文级唯一 muxor 编辑入口**；卡上只显示只读 `m0` 标签。
- 组头右侧折叠箭头点击折叠；折叠状态持久化。

### 5.3 卡片

- 卡头：信号名 + 右侧带文字的 `发送` 开关；监视卡显示 `监视` 角标，无开关。
- 控制区按控件形态（§6）：
  - **Slider**：大数值可直接点改（进入编辑后 Enter 提交、Esc 恢复进入编辑前的值、失焦提交；越界标红不提交），下方滑条 + `min / max`。
  - **Enum**：下拉，条目 `raw — 文本`；无文本条目显示 raw。反馈值不在表内时显示 `raw (未定义)`，武装后发送该 raw（ECU 当前值，合法），不回退表内首项。
  - **Toggle**：值控件用方形 CheckBox 或分段 `0/1` 按钮，**不得复用卡头「发送」开关的胶囊样式**；旁边显示状态文本（有值表时显示文本，否则 `0/1`）。
  - **Numeric**：输入框 + 步进按钮；无符号整型可切 hex 显示；Float/Double 不提供 hex。
- 监视卡另有三种只读图形控件（表盘 / 填充条 / 趋势），形态可由用户在右键菜单选择。
- 底部统一反馈行：`反馈 40.1 % · 0.12s 前 · 差 −2.4`。三种状态：
  - 正常：绿色时间。
  - 停更：值保留、整行灰、`1.8s 前未收到`。
  - mux 分支未激活：`— · 当前分支未激活`。
- 卡片状态：
  - 未武装：整卡 72% 透明、开关灰、反馈照常刷新、值仍可编辑。
  - 失配：灰显 + 卡头 `DBC 中已不存在`；不发送、不删除。
  - 发送错误：卡底红条显示异常原文（如 `Signal 'SOC' value 120 outside [0, 100]`）；该报文整组不发，其余组照发。
  - 选中：强调色描边。

### 5.4 添加信号

- 复用 `DbcTreePickerWindow`：底部加「控制 / 监视」单选（整批同角色），默认「控制」。
- TraceViewer 调用点不变：不传角色时行为与今天完全一致。
- 返回值仍是 `(CanId, SignalName)`；面板用 `DbcDocument.MessagesById[CanId]` 反查报文名。
- 规则：
  - 信号属于哪个组由报文决定，用户不选。
  - 新卡默认**未武装**；初值：最近反馈值（Enum 若不在表内，保留 raw 并显示 `raw (未定义)`）→ 没有则 Enum 取表内首项（0 若存在，否则最小 key）、Toggle 取 0、Slider/Numeric 取 DBC 下限并夹到范围。
  - 重复添加同一 `(messageName, signalName)` → 选中已有卡并提示，不新建。
  - 选中 muxor 信号 → 不建卡，提示「muxor 由组头分支选择器控制」。
- 添加后立即写布局文件。

### 5.5 启动周期确认

点「启动」时弹一次确认（`IMessageBoxPrompt.ShowAsync`），列出将上线的报文：

```
将以 100 ms 周期发送：
  BMS_Status 0x3A1 · 2 张武装卡
  BMS_CellVolt 0x3A2 · 1 张武装卡
未武装的信号将由最近一帧 ECU 数据回填。
继续？
```

确认后起表；取消则不动。清单是**确认时刻的快照**，实际发送以调度器每拍读到的最新计划为准。全部停发、通道切换、DBC 重载、发送失败停表都不弹确认。

DBC 重载后第一次启动时，重绑成功但信号定义（`Factor/Offset/Min/Max/StartBit/Length/ByteOrder/ValueType`）发生变化的报文，在清单里加一行 `信号定义已变更`。

## 6. 控件形态判定（K1）

**默认**判定唯一权威 = 信号 record（下表按序）。用户可在卡片右键菜单覆盖为角色允许的任意形态，选择存入布局文件（schema v2 的 `controlKind`）；未选择时按本表推导。按序：

| 序 | 条件 | 控件 |
|---|---|---|
| 1 | `IsMultiplexor` | 不建卡（组头分支选择器） |
| 2 | `Length == 1` | Toggle（有值表时显示文本） |
| 3 | `ValueTableName` 能在 `doc.ValueTables` 解析且条目 ≤ 16 | Enum |
| 4 | `Factor` 含小数部分（`Factor != Math.Truncate(Factor)`） | Slider |
| 5 | 其余 | Numeric |

- Slider：`Minimum/Maximum` 用 DBC 声明值；步进 = `|Factor|`；若 `Min == Max` 退化为 Numeric。
- Enum 条目 > 16 → 继续走 4/5。
- `Min == 0 && Max == 0` 或 `Factor == 0`：卡片可加，但**禁发**，卡头标注原因（`未声明范围` / `Factor=0`）。编码器会直接抛异常，App 层绕不过。
- 若该报文里存在 `[0|0]` 信号、且基线帧中它的值非 0，则**整个报文在本面板中不可发送**：组头直接显示「报文含未声明范围信号 X（基线值 Y≠0），本面板无法发送」，不进入每拍重试。`Factor=0` **不看基线值**：编码器只要在值字典里看到该信号就抛异常（而回填必然把它放进去），所以一律判整报文不可发送（2026-11-28 实现裁决）。根治见 §14。
- Float/Double 不提供 hex 输入。
- 默认由 DBC 推导；用户可在卡片右键菜单改为角色允许的任意形态，选择存入布局文件。控制卡只能选可写形态，监视卡只能选只读图形形态。
- 布局文件 schema 升为 v2，新增可选 `controlKind` 字段；v1 文件按推导值升级，不重置。未知形态只降级对应卡片，不重置整个面板。

## 7. 发送语义（正确性核心）

### 7.1 武装

- 武装是**会话级**状态：不写布局文件，每次启动/新开面板全部未武装。
- 武装 = 该信号进入本次发送覆盖集；未武装 ≠ 发 0（见 §7.2）。
- 监视卡没有武装状态。

### 7.2 基线回填（v2 核心）

发送某个报文前，按以下顺序构造值字典：

```
message = 按 card.messageName 解析
armed   = 该组中 role=ctrl && armed && 信号存在的卡

若 message == null → 组错误「报文不存在」，跳过
若 armed.Count == 0 → 组空闲，跳过（不算错误）

values = {}
若 message.IsMultiplexed:
    muxor = message.Signals[message.MultiplexorSignalIndex]
    values[muxor.Name] = group.SelectedBranch

需要基线 = message.Signals 中存在「不是 muxor、不在 armed 中、且属于当前分支」的信号
（非 muxed 报文无分支限制；muxed 报文的其它分支信号由 Encode 跳过，不需要基线）
若 需要基线 && hub 没有该报文的最新帧:
    → 组错误「缺少基线帧：报文含未武装信号，且尚未收到 ECU 帧」，跳过

若 有基线:
    原始长度 = 最新帧载荷实际长度；CanDecode 用原始长度判定（补零只用于构造定长 buffer）
    base = 最新帧载荷按 message.Dlc 截断/补零
    若 任一需要回填的信号位超出原始长度 → 组错误「基线帧过短」，跳过
    baseBranch = 解码 muxor（非 muxed 时为 null；muxor 位超出载荷 → 组错误「muxor 无法从基线帧解码」，跳过）
    若 selectedBranch != baseBranch && 新分支中存在未武装信号:
        → 组错误「分支 X 缺少基线值：请武装该分支全部信号」，跳过
    对每个「不是 muxor、不在 armed、属于当前分支」的信号:
        decoded = SignalDecoder.Decode(base, signal)
        若 解码失败（信号位超出载荷，沿用 LiveFlow.CanDecode 的位范围判定） → 组错误「信号 X 无法从基线帧解码」，跳过
        若 decoded 超出 [Min, Max]（含 [0|0] 的非零值） → 组错误「基线信号 X 的值 ... 超出 DBC 范围」，跳过
        values[signal.Name] = decoded

用 armed 卡当前值覆盖 values
payload = DbcEncodeService.Encode(message, values)
```

规则说明：

- 基线帧查找键 = `(plan.ChannelId, RawId, IsExtended)`，由 `Message.Id` 的 bit31 约定换算；不要只按报文 ID 查（hub 键含通道）。
- `CanDecode` 必须用**原始帧长度**判定；用补零后的长度会让「信号位超出载荷」永远不触发，解码失败分支变成死代码。
- 回填假设信号在两次发送之间不变。含滚动计数/CRC 的报文不满足这个假设；一期不自动重算，见 §14。
- `需要基线` 覆盖两种情况：**有卡但未武装**、**报文里根本没有卡**。两者都靠反馈回填，否则会被编码成 0。
- 若报文所有非 muxor 信号都在 armed 中，可以从零编码，不需要基线。
- 没有基线且不全武装时**拒绝发送**，不做「以 0 为底」的隐式兜底。用户若要发，就把该报文所有信号都武装。
- 基线值超出 DBC 范围时拒绝而不是夹取：夹取会改变 ECU 当前状态，且用户无法从 UI 预见。
- 这套算法在 `BenchCyclicScheduler` 内实现一次，单次发送和周期发送共用。

### 7.3 单次发送

- 「发送一次」= 对当前发送计划执行一拍。
- 执行在调度器的 worker 上（不在 UI 线程），完成后把每组结果回传给 VM。
- 周期运行中禁用「发送一次」（避免叠加帧）。

### 7.4 周期发送

- 工具条一个全局周期值（1..60000 ms，默认 100），每个组可单独停发；「全部停发」停表并停掉所有组。
- 调度器 `BenchCyclicScheduler`（App 服务）持一个 `ITimerFactory` 定时器；VM 只负责构建计划、启动/停止、轮询状态。
- VM 在 UI 线程构建不可变发送计划快照（`BenchSendPlan`），值/武装/分支/组停发变化时发布新快照；调度器每拍读最新快照。
- 周期拍内逐报文编码+发送；单报文失败不中断其它报文。
- 组停发同时作用于单次和周期；监视卡不受影响，照常刷新。

### 7.5 失败与停表

- **编码失败**（越界、缺基线、mux 分支缺值、Factor=0）：只标红该组/该卡，跳过该报文，**不停表**，不计入发送失败计数。异常自带 `SignalName`（`DbcSignalValueOutOfRangeException` / `DbcSignalConfigurationException`）时标到对应卡，否则标到组头。
- **发送失败**（`Result.IsSuccess == false`，通道问题）：按**拍**计数——本拍只要有任一发送失败，连续失败拍数 +1；本拍没有实际发送（全组停发/无武装/编码失败跳过）则计数不变；全部实际发送成功则清零；连续 3 拍有失败 → 停表 + 状态红字 `无通道 / 发送失败`。
- 停表原因：`Manual`、`NoChannel`、`ChannelChanged`、`SendFailures`、`DbReload`、`AppShutdown`。
- 恢复连接**不自动重启**；通道切换（`ActiveChannel.Id` 变化）视同断连，停表。
- 停表不清除武装、不清除值；用户重新点「启动」并再次确认后恢复。

### 7.6 mux

- 分支选择器只在组头，muxor 值只有这一个编辑入口。
- muxor 信号不单独成卡；选到它时提示由组头控制。
- muxed 信号卡显示只读分支标签 `m0`；反馈行在收到帧的 muxor 与卡片分支不一致时显示 `— · 当前分支未激活`。
- 分支切换后，若新分支的未武装信号没有基线（最近一帧是另一分支），该组拒绝发送并给出 `请武装该分支全部信号`；已武装的新分支信号可直接发。
- 非 muxed 信号在所有分支有效，照常回填。

### 7.7 FD

- 共享帧构造器在 `Message.Dlc > 8` 时置 `FrameFlags.Fd`。
- `PeakCanFrameFormatter.BytesToDlc` 修 FD 写路径的 DLC 码（§9.3）；非标准阶梯长度向上取整到合法 FD 长度（数据尾补零），因为 CAN FD 合法长度只有 0–8/12/16/20/24/32/48/64。
- 限制：DBC 没有 FD 标志，`Dlc ≤ 8` 的 FD 报文无法与经典报文区分；一期按 `Dlc > 8` 判定，接受这个限制并在 §14 写明。
- BRS/ESI 一期不暴露，`FrameFlags.Fd` 之外的标志不设。

## 8. 反馈（读回）

- `BenchFrameHub` 挂 router（第 7 个 sink），按 `(ChannelId, RawId, IsExtended)` 存最新载荷快照；**不做 DBC 查表**，查表和解码在 UI tick 里用 `DbcService.Current` 做，避免与 `DbcDecodeBackgroundService` 的裸键回退口径分裂。
- 面板绑定当前 `ActiveChannel`：只订阅该通道上的帧；通道切换时 `Clear()` 并按新通道的帧键更新订阅集。
- 视图层 33ms `DispatcherTimer`（照 XcpView）调用 `VM.RefreshFeedback()`：
  - 读 hub 快照；按报文 + 信号解码；更新反馈值、时延、差值。
  - 时延用 hub 在 `OnFrame` 记下的**本机单调钟**（`Environment.TickCount64`），不用 `CanFrame.Timestamp`（驱动微秒计数器，跨源）。
  - 停更阈值 = `max(3 × expectedPeriod, 150ms)`；`expectedPeriod = Message.GenMsgCycleTimeMs ?? 1000`。150ms 下限避免 33ms 刷新的快帧闪烁。
  - mux 分支未激活：显示 `—`，不显示别的分支的值。
- 反馈值保留最后值，不因停更归零。
- 控制卡也显示反馈（ECU 实收值），「设定 vs 反馈」的差值是面板的核心信息。
- 解码越界（信号位超载荷）：显示 `—`，不显示错值。

## 9. 契约

### 9.1 BenchFrameHub

```csharp
public readonly record struct BenchFrameKey(ChannelId Channel, uint RawId, bool IsExtended);

public readonly record struct BenchFrameSnapshot(
    ReadOnlyMemory<byte> Data,
    long Sequence,
    long ReceivedAtTickCount64);

public sealed class BenchFrameHub : IFrameSink
{
    // router 线程：未订阅帧直接 return（不拷贝、不分配）；订阅帧锁内引用交换
    public void OnFrame(CanFrame frame);
    public void OnError(Exception ex);          // 记录日志，不抛

    // UI 线程：替换订阅集（帧级键）；重复设置幂等
    public void SetSubscriptions(IReadOnlyCollection<BenchFrameKey> keys);
    public bool TryRead(BenchFrameKey key, out BenchFrameSnapshot snapshot);
    public void Clear();                        // DBC 重载 / 通道切换
}
```

- `OnFrame` 不阻塞、不抛；只在订阅集命中时拷贝载荷。
- 快照键用帧自身 `CanFrame.Id.Raw` / `IsExtended` / `Channel`，与 `Message.Id` 的 bit31 约定解耦。
- DBC 重载后报文 ID 可能变化：VM 必须重新计算订阅集并调用 `SetSubscriptions`；hub 不做自动重订阅。
- 由 `SinkWiringService` 统一接线（第 7 个 sink），不在别处 `AttachSink`。

### 9.2 BenchCyclicScheduler

```csharp
public sealed record BenchSendPlan(
    ChannelId ChannelId,
    IReadOnlyList<BenchSendTarget> Targets);

public sealed record BenchSendTarget(
    Message Message,                         // Message.Name 作为 GroupErrors 的键
    ushort? Branch,                          // 组级 mux 分支；非 muxed 为 null
    IReadOnlyDictionary<string, double> ArmedValues);  // key 集合即 armed 名单

public enum BenchStopReason { Manual, NoChannel, ChannelChanged, SendFailures, DbReload, AppShutdown }

public sealed record BenchCyclicStatus(
    bool IsRunning,
    BenchStopReason? StopReason,
    long SuccessCount,
    long FailureCount,
    long LastSendTickCount64,
    IReadOnlyDictionary<string, string> GroupErrors);

public sealed record BenchSendOnceResult(
    bool IsSuccess,
    string? Error,
    IReadOnlyDictionary<string, string> GroupErrors);

public sealed class BenchCyclicScheduler : IDisposable
{
    void Start(Func<BenchSendPlan?> planProvider, TimeSpan period);
    void Stop(BenchStopReason reason);
    Task<BenchSendOnceResult> SendOnceAsync(Func<BenchSendPlan?> planProvider);
    BenchCyclicStatus Status { get; }
}
```

- 依赖：`ITimerFactory`、`DbcEncodeService`、`SendService`、`BenchFrameHub`、`ILogger`。
- 每拍在 timer 线程执行 §7.2；捕获所有异常，绝不让定时器回调崩溃进程。
- 状态通过不可变快照发布，VM 的视图定时器轮询（200ms）。
- `ArmedValues.Keys` 是唯一的武装名单；不再传一份 `ArmedSignalNames`。`GroupErrors` 按 `Message.Name` 键。
- 错误**粘性**：写入后保持，直到用户停发/恢复该组、或修改该组任一卡的值/武装；不因下一拍成功自动清除（避免周期中偶发错误被静默抹掉）。
- `SendOnceAsync`：`IsRunning` 时直接返回 `IsSuccess=false, Error="周期发送中"`，不执行；执行前同样校验 `ActiveChannel.Id == plan.ChannelId`。
- `planProvider` 必须是无锁读最新不可变快照，**不得在 timer 线程遍历 VM 的 Observable 集合**（跨线程异常）。
- `Start` 若已在运行，先 `Stop(Manual)` 再起新表；`plan == null` 的拍直接跳过。
- `Start` 时记录 `ChannelId`；每拍比对 `SendService.ActiveChannel?.Id`，为 null 或变了 → `Stop(NoChannel/ChannelChanged)`。
- `Dispose` 先 `Stop(AppShutdown)` 再释放 timer。
- 测试注入 `FakeTimerFactory` 和继承 `SendService` 的 `FakeSendService`（扩成帧列表）。

### 9.3 FD DLC 修复（前置改动）

`PeakCanFrameFormatter` 增加：

```csharp
// 入参 = payload 字节数；出参 = CAN FD DLC 码（码 9 对应线上 12 字节）
public static byte BytesToDlc(byte byteCount) => byteCount switch
{
    <= 8 => byteCount,
    <= 12 => 9,
    <= 16 => 10,
    <= 20 => 11,
    <= 24 => 12,
    <= 32 => 13,
    <= 48 => 14,
    _ => 15,
};
```

`WriteFlow.partial.cs` 的 FD 分支改成 `DLC = PeakCanFrameFormatter.BytesToDlc(frame.Dlc)`。数据仍用 `ToFixedBytes64`（尾补零），于是非阶梯长度自动向上对齐。

- 这是独立前置提交，影响所有 FD 写路径（HIL / replay / 未来面板），必须带表驱动测试。
- 现有 `DLC = min(frame.Dlc, 15)` 对 8/64 字节碰巧正确，其它长度全错；修完后保持不变的部分要有测试钉住。
- `byteCount > 64` 属畸形输入：`BytesToDlc` 返回 15（`ToFixedBytes64` 已截断）。面板侧 `DbcFrameFactory` 在 `Message.Dlc > 64` 时拒绝构造并报错，不静默截断。

### 9.4 持久化

`%APPDATA%\PeakCan.Host\bench-panel.json`，`version: 1`（整数，与 `SendFrameLibrary` 一致）：

```json
{
  "version": 1,
  "periodMs": 100,
  "cards": [
    { "role": "ctrl", "messageName": "BMS_Status", "signalName": "SOC", "originalMessageId": 929 },
    { "role": "mon",  "messageName": "BMS_Status", "signalName": "PackVoltage", "originalMessageId": 929, "controlKind": "Gauge" }
  ],
  "muxBranches": { "BMS_CellVolt": 0 },
  "stoppedGroups": [ "BMS_CellVolt" ],
  "collapsedGroups": []
}
```

- 存：卡片顺序、role、messageName、signalName、originalMessageId（仅失配诊断）、controlKind（用户选择的控件形态，未选择时省略）、periodMs、muxBranches、stoppedGroups、collapsedGroups。
  > 实现注：`Save` 使用 `DefaultIgnoreCondition.Never`，未选择形态时写出 `"controlKind": null` 而非省略该键；读取侧两者等价（都是 null）。上方示例按「省略」表述是为可读性。
- 不存：armed、periodicOn、基线帧、窗口几何（几何走 `WindowStateStore`）。
- 原子写：`File.Move(tmp, dst, overwrite: true)`；写失败 tmp 清理并上报。
- corrupt / 超过 1 MiB → 空面板 + 状态栏「布局文件损坏，已重置」，不弹窗不抛。
- 写时机：卡片增删排序、role 变化（一期无）、周期值、分支、组停发/折叠变化即写。关窗不额外写。

## 10. DBC 重载 / 通道切换 / 生命周期

- **DBC 重载**（`DbcService.DbcLoaded`，worker 线程）：
  1. `RunOnUiPost` 到 UI 线程；
  2. 停周期（`Stop(DbReload)`）；
  3. 按「报文名 + 信号名」重绑卡片；失配卡保留灰显，不删除；`originalMessageId` 用于提示「原 ID 0x3A1」；同时比较新旧 `Signal` 的 `Factor/Offset/Min/Max/StartBit/Length/ByteOrder/ValueType`，变化过的组打「信号定义已变更」标，供启动确认清单使用；
  4. `BenchFrameHub.Clear()` + `SetSubscriptions(新帧键)`；
  5. 武装状态**保留**（同一会话），但周期必须重新启动并再次确认。
- **通道切换**：调度器每拍检测 `ActiveChannel.Id`；变化即停表。VM 同时 `hub.Clear()` 并更新订阅集到新通道。
- **关闭面板窗口**：停周期（`Stop(Manual)`），停止视图定时器；VM singleton 保留卡片、值、武装状态。重新开窗后周期仍是停止态，需重新启动 + 确认。
- **应用退出**：窗口 Closed → 停表；`BenchCyclicScheduler.Dispose` 作为第二道保险；定时器回调内的 catch-all 防止退出途中崩溃。
- **恢复连接**：不自动重启周期。

## 11. 组件与改动

| 位置 | 改动 |
|---|---|
| `src/PeakCan.Host.Infrastructure/Channel/PeakCanFrameFormatter.cs` | 加 `BytesToDlc`（§9.3） |
| `src/PeakCan.Host.Infrastructure/Peak/PeakCanChannel/WriteFlow.partial.cs` | FD 分支改用 `BytesToDlc` |
| `src/PeakCan.Host.App/Services/DbcFrameFactory.cs`（新增） | 共享 `Message→CanFrame`：bit31 判扩展、`Dlc>8` 置 FD；`DbcSendViewModel` / `CyclicDbcSendService` / 面板共用 |
| `src/PeakCan.Host.App/Models/Bench/BenchPanelLayout.cs`（新增） | 纯数据：`BenchPanelLayout` / `BenchPanelCard`；放 App 层（与 Store 同级），不进 Core |
| `src/PeakCan.Host.App/Services/Bench/BenchPanelStore.cs`（新增） | 持久化契约（§9.4） |
| `src/PeakCan.Host.App/Services/Bench/BenchFrameHub.cs`（新增） | 多帧快照，§9.1 |
| `src/PeakCan.Host.App/Services/Bench/BenchCyclicScheduler.cs`（新增） | 多报文周期调度 + 基线回填 + 失败语义，§9.2 |
| `src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs`（新增） | 卡片/组集合、计划快照、添加/重绑/保存、状态轮询、反馈刷新 |
| `src/PeakCan.Host.App/ViewModels/Bench/BenchGroupViewModel.cs`（新增） | 组头：报文名/ID/DLC/卡数/状态/分支/停发 |
| `src/PeakCan.Host.App/ViewModels/Bench/BenchCardViewModel.cs`（新增） | 单卡：控件形态、值、武装、反馈、状态 |
| `src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml(.cs)`（新增） | 卡片流 + 组头模板；代码后置持 33ms 反馈定时器与 200ms 状态轮询 |
| `src/PeakCan.Host.App/Windows/BenchPanelWindow.xaml(.cs)`（新增） | 二级窗口，900×600，Title「台架面板」 |
| `src/PeakCan.Host.App/Views/DbcTreePickerWindow.*` + `ViewModels/DbcTreePickerViewModel.cs` | 加角色选择（默认控制）；TraceViewer 零改动 |
| `WindowKey` + `DisplayNameOf` | 加 `BenchPanel` →「台架面板」 |
| `ViewModels/AppShellViewModel/ViewSwitchFlow.cs` | `ShowBenchPanel()` RelayCommand，`_windowHost.Show(WindowKey.BenchPanel, ...)`（ShowUds 同款） |
| `AppShell.xaml` 视图菜单 | 加「台架面板(_B)」MenuItem |
| `Composition/SinkWiringService.cs` | 构造注入 `BenchFrameHub`，`StartAsync` 挂为第 7 个 sink；更新类注释里的 sink 数量 |
| `Composition/AppHostBuilder/*` | 注册 `BenchFrameHub` / `BenchPanelStore` / `BenchCyclicScheduler` / `BenchPanelViewModel`（singleton）+ 窗口工厂 |

DI 备注：`BenchPanelViewModel` singleton（关窗保留卡片与值；武装与周期是会话态但**不跨进程**，见 §14）；窗口经 `WindowHostService` 缓存复用。

`DbcFrameFactory` 接管现有两处构造逻辑属行为保持重构，`DbcSendViewModel` 与 `CyclicDbcSendService` 的既有测试必须保持全绿；面板不复制第三份 bit31/FD 判定。

## 12. 测试

**Infrastructure**

1. `PeakCanFrameFormatter.BytesToDlc`：0..8 恒等；9/10/11→9；12→9；13..16→10；17..20→11；21..24→12；25..32→13；33..48→14；49..64→15。
2. `WriteFlow` FD 分支用 `BytesToDlc`（可用 fake formatter/反射或集成测试钉住；至少覆盖 8/12/16/64 四种）。
3. `DbcFrameFactory`：标准/扩展 ID、bit31、`Dlc>8` 置 FD、≤8 不置。

**App**

4. `BenchPanelStore`：写后读回等价；corrupt/oversize → 空不抛；原子写 tmp 清理；`version` 不是 1 → 空 + 提示。
5. `BenchFrameHub`：
   - 订阅后 `OnFrame` → `TryRead` 命中；未订阅帧不更新也不拷贝（行为断言，不用分配计数器）；
   - 同 ID 不同通道互不覆盖；扩展/标准同 raw ID 互不覆盖；
   - `Clear` 后 `TryRead` 失败；`SetSubscriptions` 替换后旧键不再命中。
6. `BenchCyclicScheduler`（`FakeTimerFactory` + `FakeSendService` 帧列表）：
   - 基线回填：报文 3 信号，只武装 1 个 → 另 2 个的位与基线帧一致（逐字节断言）；
   - 无基线且不全武装 → 跳过并报 `缺少基线帧`；全部武装 → 从零编码；
   - 分支切换：新分支有未武装信号且基线是旧分支 → 跳过；全部武装 → 发新分支；
   - 编码失败 → 该组错误、其它组照发、失败计数不变；错误粘性：下一拍成功不清除，用户改值/停发才清；
   - 基线帧短于信号位 → 组错误「基线帧过短」，不静默按 0 解；
   - 发送失败连续 3 拍 → 停表；中间成功一拍 → 清零；全组跳过的拍不改变计数；
   - 通道变 null / 变 Id → 停表；
   - FD 报文 → `FrameFlags.Fd`；
   - `SendOnceAsync` 在 `IsRunning` 时返回失败、不执行；与周期拍同一套回填语义。
7. `BenchPanelViewModel`：
   - 控件判定五分支（含 `Length==1`、VAL_≤16、>16 退 Numeric、Factor=0 / [0|0] 禁发）；
   - 新卡默认未武装，初值取反馈/Enum 首项/Toggle 0/下限；
   - 重复添加聚焦已有卡；muxor 不建卡；
   - 组顺序 = 首卡顺序；组内上下移动；跨组移动拒绝；
   - 反馈：hub 快照 → 解码值；停更阈值用 `GenMsgCycleTimeMs`；mux 分支未激活显示 `—`；Enum 反馈 raw 不在表内显示 `raw (未定义)`，武装发送该 raw；
   - DBC 重载：同名恢复、失配灰显不删、`originalMessageId` 提示、停表、重订阅；
   - 关窗停表；重新开窗是停止态；
   - 布局保存触发点。
8. `WindowHostService` 新 key 几何 round-trip（复用既有测试形态）。
9. 视图层定时器不直接测；通过 VM 的 `RefreshFeedback()` / `PollSchedulerStatus()` 公开方法测。

**手动验收**（§13）不依赖单测覆盖 UI 像素。

## 13. 交付顺序与验收

**顺序**

1. FD DLC 修复 + `DbcFrameFactory` + 测试（独立提交）。
2. `BenchPanelLayout` + `BenchPanelStore` + `BenchFrameHub` + 测试。
3. `BenchCyclicScheduler` + 测试。
4. VM + View + Window + 菜单 + DI + 选择器角色 + 测试。
5. 新 fixture + 手动验收 + 更新 mockup。

**手动验收**

准备（放 `tests/PeakCan.Host.Core.Tests/TestData/Dbc/`）：
- `bench-panel-demo.dbc`：在现有 `byte-layout-demo.dbc` 基础上补一个 1-bit 信号（ContactorCtrl）和一个带 `VAL_` 表的非 muxor 状态信号（ChargeState）。
- `bench-panel-fd-demo.dbc`：一条 `Dlc = 12` 的 FD 报文（验证 §9.3 与 FD 帧构造）。

1. 加载 DBC → 添加 SOC（控制）、ContactorCtrl（控制）、ChargeState（控制）、FaultFlags（控制）、PackVoltage（监视）；再试选 Mode（muxor）→ 被拒绝并提示由组头控制。
   - 判定：SOC Slider、ContactorCtrl Toggle、ChargeState Enum、FaultFlags Numeric、PackVoltage 监视。
   - 五张卡默认未武装；初值取反馈或下限。
2. 武装 SOC，记下 ECU 当前帧；点「发送一次」→ trace 出现 BMS_Status；用 byte layout 对照，未武装信号的位与 ECU 帧一致（不是 0）。
3. 在还没收到 BMS_CellVolt 帧时，只武装其中一张卡 → 该组报「缺少基线帧」、不发；收到 ECU 帧后再发 → 其余信号与 ECU 帧一致，不静默发 0。
4. 点「启动」→ 出现确认清单（报文名/ID/周期/武装卡数）→ 确认后周期运行。
5. 切 BMS_CellVolt 组头分支 → 新分支卡反馈 `—`；武装新分支信号后可发。
6. 停发 BMS_CellVolt 组 → 该组不再发，监视卡仍刷新；恢复后重新进入发送集。
7. 断开通道 → 连续 3 拍失败 → 停表 + 红字；重新连接不自动重启。
8. 关面板窗 → 停表；重新开窗 → 停止态、卡片与值保留、全部未武装。
9. 重启 app → 布局/顺序/周期值/组停发/折叠恢复；全部未武装、周期停止。
10. 重载一个删掉 SOC 的 DBC → SOC 卡灰显「DBC 中已不存在」、不发送不删除；换回原 DBC → 自动恢复。
11. 断开 ECU、只开周期 → 反馈必须变灰且**不跟随自己发出的值**（验证 PEAK 不回显）。
12. FD：加载 `bench-panel-fd-demo.dbc`，发一帧 12 字节报文；trace 的载荷长度显示 12 字节（对应 DLC 码 9，不是 24 字节），验证 §9.3。

## 14. 已知限制与残余风险

- **`[0|0]` / `Factor=0`**：hil-core 的编码器会拒绝这类信号的非常量值。面板只能禁发并标注；若报文里有这类信号且基线值非 0，**该报文在本面板中不可发送**（组头直说原因，不每拍重试）。`Factor=0` 没有「基线值非 0」这个前提——它在任何取值下都抛，见 §6。根治要在 hil-core 的 `DbcEncodeService` 里把 `Min==Max==0` 视为「未声明范围」跳过校验，属另一次 lockstep 升级，不在本 spec；本期把它当作明确的不可用场景，不做隐式兜底。
- **滚动计数 / CRC 信号**：面板按名字无法知道哪个信号是 CRC/计数器（不做隐式推导）。基线回填会用上一帧的值，改动数据字节后 CRC 可能失配、计数器不递增。一期不重算；含这类信号的报文需要用户自行武装这些信号（发固定值，由 ECU 侧决定是否接受）或在台架上关闭校验。
- **FD ≤ 8 字节**：DBC 没有 FD 标志，无法与经典报文区分；一期按 `Dlc > 8` 判定，≤8 的 FD 报文会被当经典帧发。若现场遇到，需要 DBC 元数据或手动覆盖，二期再解。
- **应用崩溃/卡死**：周期发送中崩溃，ECU 会保持最后一帧；没有看门狗。这是残余风险，不假装解决。
- **多通道同 ID**：面板只绑定当前 `ActiveChannel`；其它通道的同 ID 反馈被忽略。双通道台架若需要同时看两路，二期做通道选择。
- **报文名唯一性**：持久化按 `messageName + signalName` 重绑；假设单个 DBC 文档内报文名唯一。跨文档同名不支持。
- **基线回填依赖 ECU 帧**：纯发送型报文（ECU 不发）没有基线，必须把该报文所有信号都武装才能发。
- **武装不跨进程**：这是有意设计，不是遗漏；每次启动都要重新武装。

## 15. 决策记录

| # | 决策 | 结论 |
|---|---|---|
| D1 | 添加对话框 | 复用 `DbcTreePickerWindow` + 整批角色单选；TraceViewer 零改动 |
| D2 | 周期是否跳帧 | 不跳帧；ECU 期望心跳 |
| D3 | 多面板文件 | 一期单面板；schema 已版本化 |
| D4 | 未武装信号编码 | 基线回填；无基线不全武装则拒发；不做隐式发 0 |
| D5 | 武装持久化 | 不持久化；会话级；每次启动全部未武装 |
| D6 | 周期调度归属 | App 层 `BenchCyclicScheduler`，不进 VM |
| D7 | mux 分支 | 组头唯一入口；muxor 不单独成卡 |
| D8 | 失败语义 | 编码失败只标红不停表；发送失败按拍计 3 次停表 |
| D9 | FD | 先修 `BytesToDlc`；面板按 `Dlc>8` 置 FD；≤8 限制写进 §14 |
| D10 | 启动周期 | 确认清单一次；通道切换/重载/失败停表不弹确认 |
| D11 | 反馈时延 | 本机单调钟；停更阈值 `max(3 × (GenMsgCycleTimeMs ?? 1000), 150ms)` |
| D12 | 读回键 | `(ChannelId, RawId, IsExtended)`；hub 不做 DBC 查表 |
| D13 | 布局 schema | v2 → phase2 升 v3，新增 `overlaySignals` / `paletteName` / `trendWindowMs`；v2 文件可直接读取 |
