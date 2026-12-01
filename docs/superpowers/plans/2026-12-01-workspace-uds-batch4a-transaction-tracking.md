# 工作台 §12.2 第 4 批（4a）：UDS 事务追踪 实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 让「一次 UDS 请求-响应」变成一条可引用的记录，携带 ECU 响应帧的真实通道与时间戳，供后续证据定位使用。

**Architecture:** 分两半。**Core 侧**加一个只读观测缝：`IsoTpLayer` 在重组完成时把「首帧的 `CanFrame` 身份」随 payload 一起抛出（新增 `MessageReassembled` 事件，既有 `MessageReceived` 零改动）；`UdsClient` 拿到一个可选的观察者引用，在发出请求时与收到响应时各通知一次。**App 侧**是一个纯服务层的 `UdsTransactionTracker`：按「最早的 Pending 配最早的响应」配对，NRC 0x78 不闭合只计数，无匹配的响应建 Orphan，诊断事务进 5000 条环形缓冲、刷写事务进独立容器。

**Tech Stack:** .NET 10 / C# 13 / xUnit + FluentAssertions / Microsoft.Extensions.TimeProvider.Testing（`FakeTimeProvider`）

**Spec:** `docs/superpowers/specs/2026-12-01-workspace-uds-design.md` §4（§4.2 抓帧位置、§4.3 追踪器、§4.4 超时、§4.5 两套栈）。

**这是 4 份计划中的第 1 份。** 本份只做服务层，不碰任何视图、不删旧窗口。后续：
- **4b**：6 个 UDS 视图迁入 + 删 `UdsWindow` + 入口基线改写
- **4c**：组合关闭语义（`TryClose` 签名、`DomainStop` 分派、存活判定、关闭命令）
- **4d**：响应帧证据定位（`EvidenceRef.Origin`、`EvidenceLocator` 多实例重构、`UdsSelectionPublisher`）

建议执行顺序 **4a → 4c → 4b → 4d**：4c 改的是 `TryClose` 的公开签名，先落地，4b 的视图就按最终签名写，不返工。但本份（4a）无任何依赖，可以先做。

## Global Constraints

- **提交纪律**：每个任务的「Commit」步骤**仅在用户明确授权提交时执行**。未授权时把改动留在工作区，并在 SDD 台账记录 `未提交`。不得自行 commit/push。
- **只跑定向测试**：禁止全量 `dotnet test`。每个任务只跑本任务列出的 `--filter`。用户曾因跑全量测试发火。
- **TDD**：每个任务先写失败测试（RED），跑出预期失败，再写最小实现（GREEN）。测试必须「去掉修复就变红」。
- **注释语言**：面向用户/业务逻辑用中文；技术 API、外部接口、协议字段用英文。
- **不许静默降级**：异常要么处理，要么显式上报，禁止 `catch { }` 吞掉。订阅者异常必须记日志。
- **`TreatWarningsAsErrors=true` + `AnalysisMode=Recommended` + `EnforceCodeStyleInBuild=true`**（`Directory.Build.props`）。IDE0059/IDE0052/CA1051/CA1822/xUnit1031/CS0162 都是**编译错误**。写代码时不要留下未用变量、未用字段、公共字段。
- **不改 `IsoTpLayer` 的既有公开成员**：`MessageReceived` 的签名与触发时机零变化。新增的 `MessageReassembled` 是加法。
- **不改协议逻辑**：`_rxFirstFrame` 只被观测事件读取，不参与 ISO-TP 的任何判定。

## 本计划作出的三项裁决

| 决策点 | 裁决 | 理由 | 错了的代价 |
|---|---|---|---|
| §4.2 说 `HandleConsecutiveFrame` 的签名要加 `CanFrame canFrame`「保持调用一致」 | **不加**。多帧的身份是首帧 FF，不是最后一个 CF，该方法确实用不到 | 加一个未使用的参数会触发 IDE0060；就算被降级为 suggestion，也是凭空多一个误导性形参——它暗示 CF 携带身份，而事实相反 | 若将来 CF 真需要帧身份（例如统计 CF 的到达时间），要补参数并改调用点。一处小改 |
| §4.4 说扫描间隔按「最短剩余 / 4，夹在 [50ms, 1s]」自适应 | **固定 50 ms tick**，有 Pending 时启动、清空后停止 | spec 的两条验收（「有下界 50ms」「Pending 清空后停止」）固定 50ms 都满足。自适应需要每次重算周期就重建一个 `PeriodicTimer`，多一套创建/销毁生命周期，换来的是「请求在途时每秒少醒几次」——而请求在途窗口本身就是 P50~P2* 量级，这个优化测不出收益 | 用户把 P2 设成 1ms 时，超时判定最多晚 50ms 显示。UI 上是一个角标，50ms 不可见 |
| spec 要求「五处重置路径都清 `_rxFirstFrame`，否则下一次重组会拿到上一台 ECU 的首帧身份」 | **照做清理，但不写「去掉清理就变红」的测试**，因为那条件不成立 | 每次重组都以 FF 开始，`HandleFirstFrame` 无条件覆盖 `_rxFirstFrame`；单帧走 SF 用自身 `canFrame`，根本不读该字段；`_rxInProgress` 为假时的 CF 被直接丢弃。不清理**不会**产生错误身份，只会让一个 `CanFrame`（含 payload 引用）多活一会儿。写一条假装验证它的测试就是空转断言 | 清理本身无害，且早点释放引用。真正的身份正确性由 Task 1 的三条测试钉住（SF 用自身、多帧用首帧、Reset 后用新首帧） |

## Review Focus

1. **NRC 0x78 被当成终止响应** —— 长响应（ECU 先回 `7F xx 78` 再回正响应）会被提前判成 `NegativeResponse`，用户看到一条虚假的失败。对应 Task 4 的 `Nrc_0x78_Does_Not_Close_The_Transaction`。
2. **超时后迟到的响应** —— 事务已判 `TimedOut`，响应才到。若按「最早的 Pending」配对，它配不上任何 Pending，必须落 `Orphan` 而不是改写已闭合的事务。对应 Task 4 的 `A_Late_Response_After_Timeout_Becomes_An_Orphan`。
3. **P2 被设成 1ms 时扫描空转** —— 扫描周期若跟着最短剩余时间走，会退化成忙等。固定 50ms 下界。对应 Task 5 的 `Scan_Does_Not_Run_Faster_Than_Fifty_Milliseconds`。
4. **刷写栈释放后仍收响应** —— `SecondaryFlashStack` 拆栈后若没退订观察者，下一轮刷写的响应仍会灌进上一轮已废弃的容器，且没有任何异常。对应 Task 7 的 `After_Teardown_The_Tracker_Receives_No_More_Flash_Responses`。
5. **观测事件的订阅者抛异常** —— 异常会传到 SDK 读线程，把 sink 打成「每帧都抛」并被 router 自动摘除，整条诊断链路静默失效。对应 Task 1 的 `A_Throwing_MessageReassembled_Subscriber_Does_Not_Block_MessageReceived`。

---

## 文件结构

**Core 新增**

| 文件 | 职责 |
|---|---|
| `src/PeakCan.Host.Core/Uds/Observation/IUdsTransactionObserver.cs` | 观察者契约：请求已发、响应已到。不含 origin 概念 |
| `src/PeakCan.Host.Core/Uds/UdsRequestNaming.cs` | SID + payload → 中文名。纯函数、无状态 |

**Core 修改**

| 文件 | 改动 |
|---|---|
| `src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer.cs` | 新增 `_rxFirstFrame` 字段与 `MessageReassembled` 事件 |
| `src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer/ReceiveFlow.cs` | 四个 handler 的签名与完成路径的返回值 |
| `src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer/WatchdogFlow.cs` | 清 `_rxFirstFrame` |
| `src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer/LifecycleFlow.cs` | `Reset()` 清 `_rxFirstFrame` |
| `src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer/LoggingFlow.cs` | 新增事件 id 3004 的日志方法 |
| `src/PeakCan.Host.Core/Uds/UdsClient.cs` | 三个 ctor 各加一个可选的观察者尾参 |
| `src/PeakCan.Host.Core/Uds/UdsClient/TransportFlow.cs` | 请求侧通知、订阅 `MessageReassembled`、`Dispose` 退订 |

**App 新增**

| 文件 | 职责 |
|---|---|
| `src/PeakCan.Host.App/Services/Uds/UdsTransactionState.cs` | 事务状态枚举 + `UdsStackOrigin` |
| `src/PeakCan.Host.App/Services/Uds/UdsTransaction.cs` | 事务值对象 |
| `src/PeakCan.Host.App/Services/Uds/UdsTransactionTracker.cs` | 配对、环形缓冲、超时扫描、按 origin 分容器 |

**App 修改**

| 文件 | 改动 |
|---|---|
| `src/PeakCan.Host.App/Composition/AppHostBuilder.cs` | 注册追踪器，诊断 `UdsClient` 接观察者 |
| `src/PeakCan.Host.App/Composition/SecondaryFlashStack.cs` | 副栈 `UdsClient` 接观察者（`Origin = Flash`） |

**测试**

| 文件 | 职责 |
|---|---|
| `tests/PeakCan.Host.Core.Tests/Uds/IsoTpLayerTests.cs`（既有，扩充） | Task 1 |
| `tests/PeakCan.Host.Core.Tests/Uds/UdsRequestNamingTests.cs`（新增） | Task 2 |
| `tests/PeakCan.Host.App.Tests/Services/Uds/UdsTransactionTrackerTests.cs`（新增） | Task 3–5 |
| `tests/PeakCan.Host.Core.Tests/Uds/UdsClientObserverTests.cs`（新增） | Task 6 |
| `tests/PeakCan.Host.App.Tests/Composition/FlashTransactionTrackingTests.cs`（新增） | Task 7 |

---

## Task 1: `IsoTpLayer` 用 `MessageReassembled` 抛出首帧身份

**Files:**
- Modify: `src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer.cs:99-104`（接收状态字段区）、`:199`（事件区）
- Modify: `src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer/ReceiveFlow.cs:27-56, 59-63, 65-110, 112-144, 146-181`
- Modify: `src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer/WatchdogFlow.cs:105-115`
- Modify: `src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer/LifecycleFlow.cs:179-190`
- Modify: `src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer/LoggingFlow.cs`（新增 3004）
- Test: `tests/PeakCan.Host.Core.Tests/Uds/IsoTpLayerTests.cs`

**Interfaces:**
- Consumes: 无（本任务是最底层）
- Produces:
  - `public event Action<byte[], CanFrame>? IsoTpLayer.MessageReassembled`
  - `private (byte[] Payload, CanFrame FirstFrame)? HandleConsecutiveFrameLocked(IsoTpFrame frame)`

- [ ] **Step 1: 写失败测试**

在 `tests/PeakCan.Host.Core.Tests/Uds/IsoTpLayerTests.cs` 的类里追加三个测试。先加两个辅助方法（放在既有的 `InjectRawFrame` 旁边）：

```csharp
    /// <summary>构造一帧带真实通道与时间戳的接收帧（用于身份断言）。</summary>
    private static CanFrame Frame(uint id, byte[] data, ChannelId channel, Timestamp ts)
        => new(new CanId(id, FrameFormat.Standard), data, FrameFlags.None, channel, ts);

    [Fact]
    public void MessageReassembled_Carries_The_Single_Frame_Itself()
    {
        var iso = NewLayer(new ObservableCollection<byte[]>());
        (byte[] Payload, CanFrame Frame)? got = null;
        iso.MessageReassembled += (payload, frame) => got = (payload, frame);

        var channel = new ChannelId(0x51);
        var ts = Timestamp.FromMicroseconds(3_000_000UL);

        // SF：PCI 0x03 表示 3 字节 payload
        iso.ProcessFrame(Frame(RespId, new byte[] { 0x03, 0x62, 0xF1, 0x90 }, channel, ts));

        got.Should().NotBeNull("单帧重组完成也必须抛事件");
        got!.Value.Payload.Should().Equal(new byte[] { 0x62, 0xF1, 0x90 });
        got.Value.Frame.Channel.Should().Be(channel, "单帧的身份就是这一帧自己");
        got.Value.Frame.Timestamp.TotalMicroseconds.Should().Be(3_000_000UL);
    }

    [Fact]
    public void MessageReassembled_Carries_The_First_Frame_Identity_For_Multi_Frame()
    {
        var iso = NewLayer(new ObservableCollection<byte[]>());
        (byte[] Payload, CanFrame Frame)? got = null;
        iso.MessageReassembled += (payload, frame) => got = (payload, frame);

        var ffChannel = new ChannelId(0x51);
        var ffTs = Timestamp.FromMicroseconds(1_000_000UL);
        var cfChannel = new ChannelId(0x52);
        var cfTs = Timestamp.FromMicroseconds(2_000_000UL);

        // FF：0x10 0x0C = 首帧，总长 12 字节，随后 6 字节 payload
        iso.ProcessFrame(Frame(RespId, new byte[] { 0x10, 0x0C, 1, 2, 3, 4, 5, 6 }, ffChannel, ffTs));
        // CF：0x21 序号 1，随后 6 字节补满 12
        iso.ProcessFrame(Frame(RespId, new byte[] { 0x21, 7, 8, 9, 10, 11, 12 }, cfChannel, cfTs));

        got.Should().NotBeNull("多帧重组完成必须抛事件");
        got!.Value.Payload.Should().HaveCount(12);
        got.Value.Frame.Channel.Should().Be(ffChannel,
            "多帧的身份是**首帧**，不是最后一个 CF——证据要指向这次响应的开头");
        got.Value.Frame.Timestamp.TotalMicroseconds.Should().Be(1_000_000UL);
    }

    [Fact]
    public void A_Throwing_MessageReassembled_Subscriber_Does_Not_Block_MessageReceived()
    {
        var iso = NewLayer(new ObservableCollection<byte[]>());
        var received = 0;
        iso.MessageReceived += _ => received++;
        iso.MessageReassembled += (_, _) => throw new InvalidOperationException("boom");

        iso.ProcessFrame(Frame(RespId, new byte[] { 0x03, 0x62, 0xF1, 0x90 },
            new ChannelId(0x51), Timestamp.FromMicroseconds(1)));

        received.Should().Be(1,
            "新事件的订阅者抛异常不得传到 SDK 读线程（会把 sink 打成每帧都抛并被 router 摘除），"
            + "也不得阻止既有 MessageReceived");
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~MessageReassembled"`
Expected: 编译失败，`error CS1061: 'IsoTpLayer' does not contain a definition for 'MessageReassembled'`

- [ ] **Step 3: 加字段与事件**

`src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer.cs`，在接收状态字段区（`_rxInProgress` 之后）加：

```csharp
    // 当前重组中的首帧身份（多帧时是 FF；单帧时不用这个字段，SF 直接用自己的帧）。
    // 只被 MessageReassembled 读取，不参与任何协议判定。
    private CanFrame? _rxFirstFrame;
```

在事件区（`MessageReceived` 之后）加：

```csharp
    /// <summary>
    /// 与 <see cref="MessageReceived"/> 并行触发，额外携带重组后消息的**首帧身份**
    /// （多帧是 FF，单帧是 SF 本身）。只读观测：不改变 ISO-TP 的任何状态机行为。
    /// <para>
    /// 订阅者抛出的异常在层内被捕获并记录（事件 id 3004），不会传到 SDK 读线程——
    /// 否则 router 会把该 sink 判为「每帧都抛」并自动摘除，整条诊断链路静默失效。
    /// </para>
    /// </summary>
    public event Action<byte[], CanFrame>? MessageReassembled;
```

- [ ] **Step 4: 加日志方法**

`src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer/LoggingFlow.cs`，在 `LogIsoTpHandlerFailed`（3002）旁边加同形的一条：

```csharp
    [LoggerMessage(EventId = 3004, Level = LogLevel.Error,
        Message = "IsoTpLayer MessageReassembled handler threw for {Length}-byte message")]
    private static partial void LogIsoTpReassembledHandlerFailed(
        ILogger logger, Exception ex, int length);
```

- [ ] **Step 5: 改 `ReceiveFlow` 的四个 handler**

把 `ProcessFrame` 的 switch 改成透传 `frame`：

```csharp
    public void ProcessFrame(CanFrame frame)
    {
        var rt = Runtime;
        if (frame.Id.Raw != rt.Config.ResponseId)
            return;

        var isoFrame = IsoTpFrame.Decode(frame.Data.Span);

        switch (isoFrame.Type)
        {
            case IsoTpFrameType.Single:
                HandleSingleFrame(isoFrame, frame);
                break;

            case IsoTpFrameType.First:
                HandleFirstFrame(isoFrame, frame);
                break;

            case IsoTpFrameType.Consecutive:
                HandleConsecutiveFrame(isoFrame);
                break;

            case IsoTpFrameType.FlowControl:
                HandleFlowControl(isoFrame);
                break;
        }
    }
```

`HandleSingleFrame`：

```csharp
    private void HandleSingleFrame(IsoTpFrame frame, CanFrame canFrame)
    {
        // Single frame: complete message
        MessageReceived?.Invoke(frame.Data.ToArray());
        // 单帧的身份就是这一帧自己。异常必须在此处隔离，不得传到读线程。
        try
        {
            MessageReassembled?.Invoke(frame.Data.ToArray(), canFrame);
        }
        catch (Exception ex)
        {
            if (_logger is not null)
                LogIsoTpReassembledHandlerFailed(_logger, ex, frame.Data.Length);
        }
    }
```

`HandleFirstFrame` 的签名加 `CanFrame canFrame`，并在成功分支的 `lock (_rxLock)` 里记下首帧；FF 超长分支同时清掉它：

```csharp
    private void HandleFirstFrame(IsoTpFrame frame, CanFrame canFrame)
    {
        if (frame.Length > MaxMessageLength)
        {
            if (_logger is not null)
                LogIsoTpFfLengthTooLarge(_logger, frame.Length, MaxMessageLength);
            lock (_rxLock)
            {
                _rxInProgress = false;
                _rxBuffer = null;
                _rxFirstFrame = null;
                _rxExpectedLength = 0;
                _rxReceivedLength = 0;
                _rxExpectedSequence = 1;
            }
            CancelReceiveWatchdog();
            return;
        }

        lock (_rxLock)
        {
            _rxInProgress = true;
            _rxExpectedLength = frame.Length;
            _rxReceivedLength = 0;
            _rxExpectedSequence = 1;
            _rxBuffer = new byte[frame.Length];
            // 记下首帧身份：这是整条响应的证据坐标。
            _rxFirstFrame = canFrame;

            var firstChunk = frame.Data.Span;
            firstChunk.CopyTo(_rxBuffer.AsSpan(0, Math.Min(firstChunk.Length, frame.Length)));
            _rxReceivedLength += firstChunk.Length;

            SendFlowControl();
            StartReceiveWatchdog();
        }
    }
```

`HandleConsecutiveFrame`（**不接收 `canFrame`**，见裁决表第一行）：

```csharp
    private void HandleConsecutiveFrame(IsoTpFrame frame)
    {
        if (HandleConsecutiveFrameLocked(frame) is not { } result)
            return;

        try
        {
            MessageReceived?.Invoke(result.Payload);
        }
        catch (Exception ex)
        {
            if (_logger is not null)
                LogIsoTpHandlerFailed(_logger, ex, result.Payload.Length);
        }

        try
        {
            MessageReassembled?.Invoke(result.Payload, result.FirstFrame);
        }
        catch (Exception ex)
        {
            if (_logger is not null)
                LogIsoTpReassembledHandlerFailed(_logger, ex, result.Payload.Length);
        }
    }
```

`HandleConsecutiveFrameLocked` 改成元组返回，完成分支**先取出首帧再清状态**：

```csharp
    private (byte[] Payload, CanFrame FirstFrame)? HandleConsecutiveFrameLocked(IsoTpFrame frame)
    {
        lock (_rxLock)
        {
            if (!_rxInProgress || _rxBuffer is null)
                return null;

            if (frame.SequenceOrStatus != _rxExpectedSequence)
            {
                _rxInProgress = false;
                _rxBuffer = null;
                _rxFirstFrame = null;
                CancelReceiveWatchdog();
                return null;
            }

            int remaining = _rxExpectedLength - _rxReceivedLength;
            int chunkSize = Math.Min(frame.Data.Length, remaining);
            frame.Data.Span.Slice(0, chunkSize).CopyTo(_rxBuffer.AsSpan(_rxReceivedLength, chunkSize));
            _rxReceivedLength += chunkSize;
            _rxExpectedSequence = (_rxExpectedSequence + 1) & 0x0F;

            if (_rxReceivedLength >= _rxExpectedLength)
            {
                // 先取出首帧身份再清状态：锁外的调用方看不到锁内字段。
                var complete = _rxBuffer;
                var firstFrame = _rxFirstFrame;
                _rxInProgress = false;
                _rxBuffer = null;
                _rxFirstFrame = null;
                CancelReceiveWatchdog();
                return complete is null || firstFrame is null
                    ? null
                    : (complete, firstFrame);
            }

            StartReceiveWatchdog();
            return null;
        }
    }
```

- [ ] **Step 6: 在另外两处重置点清 `_rxFirstFrame`**

`WatchdogFlow.cs` 的 N_Cr 超时回调（`_rxBuffer = null;` 之后）：

```csharp
                _rxInProgress = false;
                _rxBuffer = null;
                _rxFirstFrame = null;
```

`LifecycleFlow.cs` 的 `Reset()`（`_rxBuffer = null;` 之后）：

```csharp
            _rxInProgress = false;
            _rxBuffer = null;
            _rxFirstFrame = null;
```

- [ ] **Step 7: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~MessageReassembled"`
Expected: PASS 3/3

- [ ] **Step 8: 跑既有 ISO-TP 回归**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~IsoTpLayerTests"`
Expected: 全绿。既有 `MessageReceived` 用例一条都不能红——这是「既有行为零变化」的证据。

- [ ] **Step 9: 反向验证**

把 `HandleConsecutiveFrameLocked` 完成分支里的 `var firstFrame = _rxFirstFrame;` 改成 `var firstFrame = (CanFrame?)null;`，重跑 Step 7。
Expected: `MessageReassembled_Carries_The_First_Frame_Identity_For_Multi_Frame` 变红（`got.Should().NotBeNull()` 失败）。
改回后重跑，恢复绿。

- [ ] **Step 10: Commit**

```bash
git add src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer.cs \
        src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer/ReceiveFlow.cs \
        src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer/WatchdogFlow.cs \
        src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer/LifecycleFlow.cs \
        src/PeakCan.Host.Core/Uds/IsoTp/IsoTpLayer/LoggingFlow.cs \
        tests/PeakCan.Host.Core.Tests/Uds/IsoTpLayerTests.cs
git commit -m "feat(uds): emit reassembled messages with their first-frame identity"
```

---

## Task 2: `UdsRequestNaming` 把 SID + payload 翻成中文名

**Files:**
- Create: `src/PeakCan.Host.Core/Uds/UdsRequestNaming.cs`
- Test: `tests/PeakCan.Host.Core.Tests/Uds/UdsRequestNamingTests.cs`

**Interfaces:**
- Consumes: 无
- Produces: `public static string UdsRequestNaming.Describe(byte sid, ReadOnlySpan<byte> payload)`

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.Core.Tests/Uds/UdsRequestNamingTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.Core.Uds;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

public sealed class UdsRequestNamingTests
{
    [Fact]
    public void Read_Data_By_Identifier_Includes_The_Did()
    {
        var name = UdsRequestNaming.Describe(0x22, new byte[] { 0x22, 0xF1, 0x90 });

        name.Should().Contain("0xF190", "0x22 的关键参数是 DID 号，不拼进去用户不知道读的是哪个");
    }

    [Fact]
    public void Tester_Present_Is_Named()
    {
        UdsRequestNaming.Describe(0x3E, new byte[] { 0x3E, 0x00 }).Should().Be("TesterPresent");
    }

    [Fact]
    public void Unknown_Sid_Falls_Back_To_Hex_Plus_Suffix()
    {
        UdsRequestNaming.Describe(0x99, new byte[] { 0x99 }).Should().Be("99 请求");
    }

    [Fact]
    public void A_Sid_With_A_Truncated_Payload_Does_Not_Throw()
    {
        // 0x22 正常需要 3 字节（SID + 2 字节 DID）。畸形请求不得让追踪器崩。
        var name = UdsRequestNaming.Describe(0x22, new byte[] { 0x22 });

        name.Should().NotBeNullOrWhiteSpace();
        name.Should().Contain("0x", "缺 DID 时退化成占位，而不是抛异常");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~UdsRequestNamingTests"`
Expected: 编译失败，`error CS0103: The name 'UdsRequestNaming' does not exist`

- [ ] **Step 3: 实现**

新建 `src/PeakCan.Host.Core/Uds/UdsRequestNaming.cs`：

```csharp
namespace PeakCan.Host.Core.Uds;

/// <summary>
/// 把一次 UDS 请求翻成给人看的中文名。**只拼关键参数，不解析 payload 语义**——
/// 真正的解码属于各面板的职责，这里只回答「这条事务是什么」。
/// </summary>
public static class UdsRequestNaming
{
    /// <param name="sid">服务 ID（payload 的首字节）。</param>
    /// <param name="payload">完整请求字节（含 SID）。长度不足时退化为占位，不抛异常。</param>
    public static string Describe(byte sid, ReadOnlySpan<byte> payload) => sid switch
    {
        0x10 => $"会话切换 0x{ByteAt(payload, 1):X2}",
        0x11 => "ECU 复位",
        0x14 => "清除 DTC",
        0x19 => "读取 DTC",
        0x22 => $"读取 DID 0x{Dword16At(payload, 1):X4}",
        0x27 => $"安全访问 0x{ByteAt(payload, 1):X2}",
        0x28 => $"通信控制 0x{ByteAt(payload, 1):X2}",
        0x2E => $"写入 DID 0x{Dword16At(payload, 1):X4}",
        0x31 => $"例程控制 0x{Dword16At(payload, 2):X4}",
        0x3E => "TesterPresent",
        >= 0x34 and <= 0x37 => "传输数据",
        _ => $"{sid:X2} 请求",
    };

    private static byte ByteAt(ReadOnlySpan<byte> payload, int index)
        => index < payload.Length ? payload[index] : (byte)0;

    private static ushort Dword16At(ReadOnlySpan<byte> payload, int index)
        => (ushort)((ByteAt(payload, index) << 8) | ByteAt(payload, index + 1));
}
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~UdsRequestNamingTests"`
Expected: PASS 4/4

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.Core/Uds/UdsRequestNaming.cs \
        tests/PeakCan.Host.Core.Tests/Uds/UdsRequestNamingTests.cs
git commit -m "feat(uds): name UDS requests in Chinese for the transaction list"
```

---

## Task 3: `UdsTransaction` 值对象与状态枚举

**Files:**
- Create: `src/PeakCan.Host.App/Services/Uds/UdsTransactionState.cs`
- Create: `src/PeakCan.Host.App/Services/Uds/UdsTransaction.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Uds/UdsTransactionTrackerTests.cs`

**Interfaces:**
- Consumes: 无
- Produces:
  - `public enum UdsTransactionState { Pending, Completed, NegativeResponse, TimedOut, Orphan }`
  - `public enum UdsStackOrigin { Diagnostic, Flash }`
  - `public sealed record UdsTransaction(...)`（字段见 Step 3）

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/Services/Uds/UdsTransactionTrackerTests.cs`（本任务只放一条，后续任务往里加）：

```csharp
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Tests.Services;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Uds;

public sealed class UdsTransactionTrackerTests
{
    [Fact]
    public void A_Transaction_Defaults_To_Pending_With_No_Response_Identity()
    {
        var tx = new UdsTransaction(
            Index: 0, RequestSid: 0x22, RequestName: "读取 DID 0xF190",
            State: UdsTransactionState.Pending, Origin: UdsStackOrigin.Diagnostic);

        tx.ResponseFrameIdRaw.Should().BeNull("请求刚发出时还没有响应帧");
        tx.ResponseChannelHandle.Should().BeNull();
        tx.ResponseTimestampMicroseconds.Should().BeNull();
        tx.ResponseFrameIsExtended.Should().BeNull(
            "四个响应字段必须一起为 null——缺一个就会让定位器退化成三项匹配");
        tx.ResponsePendingCount.Should().Be(0);
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsTransactionTrackerTests"`
Expected: 编译失败，`error CS0246: The type or namespace name 'UdsTransaction' could not be found`

- [ ] **Step 3: 实现**

新建 `src/PeakCan.Host.App/Services/Uds/UdsTransactionState.cs`：

```csharp
namespace PeakCan.Host.App.Services.Uds;

/// <summary>一次 UDS 请求-响应的生命周期状态。</summary>
public enum UdsTransactionState
{
    /// <summary>请求已发，响应未到（含收到 0x78 后继续等）。</summary>
    Pending,

    /// <summary>收到正响应。</summary>
    Completed,

    /// <summary>收到 0x7F 终态否定响应（NRC != 0x78）。</summary>
    NegativeResponse,

    /// <summary>超时未闭合。**不是 Orphan**：这条事务有请求，只是响应没来。</summary>
    TimedOut,

    /// <summary>响应无对应请求。只有响应侧数据。</summary>
    Orphan,
}

/// <summary>事务来自哪套 ISO-TP 栈。</summary>
public enum UdsStackOrigin
{
    /// <summary>诊断主栈（0x7E0/0x7E8 那套）。</summary>
    Diagnostic,

    /// <summary>刷写副栈（编程会话那套）。</summary>
    Flash,
}
```

新建 `src/PeakCan.Host.App/Services/Uds/UdsTransaction.cs`：

```csharp
namespace PeakCan.Host.App.Services.Uds;

/// <summary>
/// 一条 UDS 事务。不可变——状态变化产生新实例（由追踪器替换）。
/// <para>
/// 四个 <c>Response*</c> 字段是证据坐标，**要么全有要么全无**：定位器按四项精确匹配，
/// 缺任何一项都会退化成「同 ID + 同通道 + 同时间戳」，可能选中同号异格式的帧。
/// </para>
/// </summary>
/// <param name="Index">单调递增序号，用于稳定排序与镜像更新。</param>
/// <param name="RequestSid">请求的 SID（payload 首字节）。</param>
/// <param name="RequestName">中文名，如「读取 DID 0xF190」。</param>
/// <param name="State">当前状态。</param>
/// <param name="Origin">来自哪套栈。</param>
/// <param name="ResponsePendingCount">收到 0x78 的次数。</param>
/// <param name="ResponseTimestampMicroseconds">响应**首帧**的时间戳；证据用它。</param>
/// <param name="ResponseChannelHandle">响应**首帧**的通道；证据用它。</param>
/// <param name="ResponseFrameIdRaw">响应**首帧**的 CAN ID 原始值；证据用它。</param>
/// <param name="ResponseFrameIsExtended">响应首帧是扩展帧还是标准帧；证据用它。</param>
/// <param name="NegativeResponseCode">终态 NRC；非否定响应时为 null。</param>
/// <param name="DeadlineUtc">当前超时截止时刻。UI 不显示，只给扫描器用。</param>
/// <param name="P2StarTimeout">收到 0x78 后切换到的超时值。UI 不显示。</param>
public sealed record UdsTransaction(
    int Index,
    byte RequestSid,
    string RequestName,
    UdsTransactionState State,
    UdsStackOrigin Origin,
    int ResponsePendingCount = 0,
    ulong? ResponseTimestampMicroseconds = null,
    ushort? ResponseChannelHandle = null,
    uint? ResponseFrameIdRaw = null,
    bool? ResponseFrameIsExtended = null,
    byte? NegativeResponseCode = null,
    DateTimeOffset DeadlineUtc = default,
    TimeSpan P2StarTimeout = default);
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsTransactionTrackerTests"`
Expected: PASS 1/1

- [ ] **Step 5: Commit**

```bash
git add src/PeakCan.Host.App/Services/Uds/UdsTransactionState.cs \
        src/PeakCan.Host.App/Services/Uds/UdsTransaction.cs \
        tests/PeakCan.Host.App.Tests/Services/Uds/UdsTransactionTrackerTests.cs
git commit -m "feat(uds): model a UDS transaction with its response frame identity"
```

---

## Task 4: 配对、NRC 0x78、Orphan、环形缓冲

**Files:**
- Create: `src/PeakCan.Host.Core/Uds/Observation/IUdsTransactionObserver.cs`
- Create: `src/PeakCan.Host.App/Services/Uds/UdsTransactionTracker.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Uds/UdsTransactionTrackerTests.cs`（追加）

**Interfaces:**
- Consumes: `UdsTransaction`、`UdsTransactionState`、`UdsStackOrigin`（Task 3）、`UdsRequestNaming`（Task 2）
- Produces:
  - `public interface IUdsTransactionObserver { void OnRequestSent(byte sid, ReadOnlyMemory<byte> payload, TimeSpan p2, TimeSpan p2Star); void OnResponseReceived(ReadOnlyMemory<byte> payload, CanFrame frame); }`
  - `public sealed class UdsTransactionTracker : IDisposable`
    - `public UdsTransactionTracker(int diagnosticCapacity = 5000, TimeProvider? clock = null)`
    - `public IUdsTransactionObserver CreateObserver(UdsStackOrigin origin)`
    - `public IReadOnlyList<UdsTransaction> Snapshot(UdsStackOrigin origin)`
    - `public event Action<UdsTransaction>? TransactionAdded`
    - `public event Action<UdsTransaction>? TransactionUpdated`

- [ ] **Step 1: 写失败测试**

在 `UdsTransactionTrackerTests` 里追加（本任务只验证配对与状态；超时由显式 `ScanOnce(now)` 驱动，不接定时器——定时器是 Task 5 的事）：

```csharp
    private static CanFrame ResponseFrame(byte[] payload, uint id = 0x7E8,
        ushort channel = 0x51, ulong micros = 1_000_000UL)
        => new(new PeakCan.HIL.Core.CanId(id, PeakCan.HIL.Core.FrameFormat.Standard),
               payload, PeakCan.HIL.Core.FrameFlags.None,
               new PeakCan.HIL.Core.ChannelId(channel),
               PeakCan.HIL.Core.Timestamp.FromMicroseconds(micros));

    [Fact]
    public void A_Request_Followed_By_A_Positive_Response_Closes_As_Completed()
    {
        var tracker = new UdsTransactionTracker();
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        observer.OnResponseReceived(new byte[] { 0x62, 0xF1, 0x90, 0x41 },
            ResponseFrame(new byte[] { 0x62, 0xF1, 0x90, 0x41 }, channel: 0x51, micros: 7_000_000UL));

        var tx = tracker.Snapshot(UdsStackOrigin.Diagnostic).Single();
        tx.State.Should().Be(UdsTransactionState.Completed);
        tx.RequestName.Should().Contain("0xF190");
        tx.ResponseChannelHandle.Should().Be(0x51);
        tx.ResponseTimestampMicroseconds.Should().Be(7_000_000UL);
        tx.ResponseFrameIdRaw.Should().Be(0x7E8);
        tx.ResponseFrameIsExtended.Should().BeFalse();
    }

    [Fact]
    public void Nrc_0x78_Does_Not_Close_The_Transaction()
    {
        var tracker = new UdsTransactionTracker();
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x31, new byte[] { 0x31, 0x01, 0xFF, 0x00 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        // 先回 0x78（response pending）
        observer.OnResponseReceived(new byte[] { 0x7F, 0x31, 0x78 },
            ResponseFrame(new byte[] { 0x7F, 0x31, 0x78 }, micros: 2_000_000UL));

        var stillPending = tracker.Snapshot(UdsStackOrigin.Diagnostic).Single();
        stillPending.State.Should().Be(UdsTransactionState.Pending,
            "0x78 是「还在处理」，一律当终止会把长响应提前判失败");
        stillPending.ResponsePendingCount.Should().Be(1);
        stillPending.ResponseFrameIdRaw.Should().BeNull("0x78 不是终态，不提供证据坐标");

        // 再回正响应
        observer.OnResponseReceived(new byte[] { 0x71, 0x01, 0xFF, 0x00 },
            ResponseFrame(new byte[] { 0x71, 0x01, 0xFF, 0x00 }, micros: 9_000_000UL));

        var done = tracker.Snapshot(UdsStackOrigin.Diagnostic).Single();
        done.State.Should().Be(UdsTransactionState.Completed);
        done.ResponsePendingCount.Should().Be(1);
        done.ResponseTimestampMicroseconds.Should().Be(9_000_000UL);
    }

    [Fact]
    public void A_Terminal_Nrc_Closes_As_NegativeResponse()
    {
        var tracker = new UdsTransactionTracker();
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        observer.OnResponseReceived(new byte[] { 0x7F, 0x22, 0x31 },
            ResponseFrame(new byte[] { 0x7F, 0x22, 0x31 }, micros: 3_000_000UL));

        var tx = tracker.Snapshot(UdsStackOrigin.Diagnostic).Single();
        tx.State.Should().Be(UdsTransactionState.NegativeResponse);
        tx.NegativeResponseCode.Should().Be(0x31);
        tx.ResponseFrameIdRaw.Should().Be(0x7E8,
            "否定响应同样有响应帧——这是最有价值的证据之一（用户想知道 NRC 从哪帧来）");
    }

    [Fact]
    public void A_Response_With_No_Request_Becomes_An_Orphan()
    {
        var tracker = new UdsTransactionTracker();
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnResponseReceived(new byte[] { 0x62, 0xF1, 0x90, 0x41 },
            ResponseFrame(new byte[] { 0x62, 0xF1, 0x90, 0x41 }, micros: 4_000_000UL));

        var tx = tracker.Snapshot(UdsStackOrigin.Diagnostic).Single();
        tx.State.Should().Be(UdsTransactionState.Orphan);
        tx.RequestSid.Should().Be(0x22, "Orphan 的请求 SID 从响应反推（0x62 - 0x40）");
        tx.ResponseFrameIdRaw.Should().Be(0x7E8, "Orphan 恰恰最需要定位：查这帧无主的应答从哪来");
    }

    [Fact]
    public void A_Late_Response_After_Timeout_Becomes_An_Orphan()
    {
        var tracker = new UdsTransactionTracker();
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        // 用「截止时刻之后」驱动扫描，不依赖墙钟：P2=50ms，加 1 分钟必然过期。
        tracker.ScanOnce(tracker.Snapshot(UdsStackOrigin.Diagnostic)[0].DeadlineUtc
            .Add(TimeSpan.FromMinutes(1)));

        observer.OnResponseReceived(new byte[] { 0x62, 0xF1, 0x90, 0x41 },
            ResponseFrame(new byte[] { 0x62, 0xF1, 0x90, 0x41 }, micros: 11_000_000UL));

        var all = tracker.Snapshot(UdsStackOrigin.Diagnostic);
        all.Should().HaveCount(2, "超时的事务不得被改写，迟到的响应只能成为新的一条");
        all[0].State.Should().Be(UdsTransactionState.TimedOut);
        all[0].ResponseFrameIdRaw.Should().BeNull("超时事务没有响应帧，不得被后到的响应补上");
        all[1].State.Should().Be(UdsTransactionState.Orphan);
    }

    [Fact]
    public void Two_Requests_Are_Paired_In_Fifo_Order()
    {
        var tracker = new UdsTransactionTracker();
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0x00, 0x01 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        observer.OnRequestSent(0x22, new byte[] { 0x22, 0x00, 0x02 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));

        observer.OnResponseReceived(new byte[] { 0x62, 0x00, 0x01, 0xAA },
            ResponseFrame(new byte[] { 0x62, 0x00, 0x01, 0xAA }, micros: 5_000_000UL));

        var all = tracker.Snapshot(UdsStackOrigin.Diagnostic);
        all[0].State.Should().Be(UdsTransactionState.Completed, "最早的 Pending 配最早的响应");
        all[0].ResponseTimestampMicroseconds.Should().Be(5_000_000UL);
        all[1].State.Should().Be(UdsTransactionState.Pending);
    }

    [Fact]
    public void Diagnostic_And_Flash_Transactions_Are_Separate_Containers()
    {
        var tracker = new UdsTransactionTracker();
        var diag = tracker.CreateObserver(UdsStackOrigin.Diagnostic);
        var flash = tracker.CreateObserver(UdsStackOrigin.Flash);

        diag.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        flash.OnRequestSent(0x34, new byte[] { 0x34, 0x00, 0x44 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));

        tracker.Snapshot(UdsStackOrigin.Diagnostic).Should().HaveCount(1);
        tracker.Snapshot(UdsStackOrigin.Flash).Should().HaveCount(1);
        tracker.Snapshot(UdsStackOrigin.Diagnostic)[0].RequestSid.Should().Be(0x22);
        tracker.Snapshot(UdsStackOrigin.Flash)[0].RequestSid.Should().Be(0x34);
    }

    [Fact]
    public void The_Diagnostic_Ring_Buffer_Evicts_The_Oldest()
    {
        var tracker = new UdsTransactionTracker(diagnosticCapacity: 3);
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        for (var i = 0; i < 5; i++)
        {
            observer.OnRequestSent(0x3E, new byte[] { 0x3E, 0x00 },
                TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
            observer.OnResponseReceived(new byte[] { 0x7E, 0x00 },
                ResponseFrame(new byte[] { 0x7E, 0x00 }, micros: (ulong)(i + 1) * 1_000_000UL));
        }

        var all = tracker.Snapshot(UdsStackOrigin.Diagnostic);
        all.Should().HaveCount(3, "容量 3 的环形缓冲超出后淘汰最旧");
        all.Select(t => t.Index).Should().Equal(2, 3, 4);
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsTransactionTrackerTests"`
Expected: 编译失败，`error CS0246: The type or namespace name 'UdsTransactionTracker' could not be found`

- [ ] **Step 3: 定义观察者契约**

新建 `src/PeakCan.Host.Core/Uds/Observation/IUdsTransactionObserver.cs`：

```csharp
using PeakCan.HIL.Core;

namespace PeakCan.Host.Core.Uds.Observation;

/// <summary>
/// 一次 UDS 事务的只读观察者。实现方**不得**影响请求/响应流程——
/// 这里的方法只在既有路径上被调用，返回值与异常都不参与协议判定。
/// <para>
/// 刻意不含「来自哪套栈」的概念：同一个追踪器服务诊断栈与刷写栈，
/// 由组合根用 <c>CreateObserver(origin)</c> 造两个带固定 origin 的适配器。
/// </para>
/// </summary>
public interface IUdsTransactionObserver
{
    /// <summary>请求即将发出（在 ISO-TP 发送之前）。</summary>
    /// <param name="sid">请求的 SID。</param>
    /// <param name="payload">完整请求字节（含 SID）。</param>
    /// <param name="p2">当前生效的 P2（首次响应等待）。</param>
    /// <param name="p2Star">当前生效的 P2*（收到 0x78 后的等待）。</param>
    void OnRequestSent(byte sid, ReadOnlyMemory<byte> payload, TimeSpan p2, TimeSpan p2Star);

    /// <summary>重组后的响应到达，携带该消息的**首帧**身份。</summary>
    /// <param name="payload">完整响应字节（含 SID）。</param>
    /// <param name="frame">首帧的原始 CAN 帧（含真实通道与时间戳）。</param>
    void OnResponseReceived(ReadOnlyMemory<byte> payload, CanFrame frame);
}
```

- [ ] **Step 4: 实现追踪器**

新建 `src/PeakCan.Host.App/Services/Uds/UdsTransactionTracker.cs`：

```csharp
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.Observation;

namespace PeakCan.Host.App.Services.Uds;

/// <summary>
/// 在线 UDS 事务追踪：把请求与响应配对成可引用的记录。
/// <para>
/// <b>纯服务层</b>：不认识 WPF、不认识视图。UI 通过 <see cref="TransactionAdded"/> /
/// <see cref="TransactionUpdated"/> 与 <see cref="Snapshot"/> 取数据。
/// </para>
/// <para>
/// <b>两个容器</b>：诊断事务进环形缓冲（可回溯、有上限）；刷写事务进独立列表
/// （一轮刷写数千条，不能挤掉诊断历史）。刷写容器随副栈释放清空，见
/// <see cref="ClearFlash"/>。
/// </para>
/// </summary>
public sealed class UdsTransactionTracker : IDisposable
{
    private readonly object _gate = new();
    private readonly int _diagnosticCapacity;
    private readonly TimeProvider _clock;
    private readonly List<UdsTransaction> _diagnostic = new();
    private readonly List<UdsTransaction> _flash = new();
    private int _nextIndex;
    private bool _disposed;

    public UdsTransactionTracker(int diagnosticCapacity = 5000, TimeProvider? clock = null)
    {
        _diagnosticCapacity = Math.Max(1, diagnosticCapacity);
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>新增了一条事务（Pending / Completed / Orphan / TimedOut 的首次出现）。</summary>
    public event Action<UdsTransaction>? TransactionAdded;

    /// <summary>既有事务的状态变化（0x78 计数、闭合、超时）。</summary>
    public event Action<UdsTransaction>? TransactionUpdated;

    /// <summary>为某套栈造一个带固定 origin 的观察者。</summary>
    public IUdsTransactionObserver CreateObserver(UdsStackOrigin origin) => new Observer(this, origin);

    /// <summary>当前快照（按序号升序）。</summary>
    public IReadOnlyList<UdsTransaction> Snapshot(UdsStackOrigin origin)
    {
        lock (_gate)
        {
            return Container(origin).ToArray();
        }
    }

    /// <summary>清空刷写容器。副栈释放时调用——刷写结束了，中间过程不再可查。</summary>
    public void ClearFlash()
    {
        lock (_gate) { _flash.Clear(); }
    }

    /// <summary>
    /// 扫一遍所有 Pending 的截止时刻，把过期的标成 <see cref="UdsTransactionState.TimedOut"/>。
    /// 生产由定时器调用；测试也直接调这个（<c>internal</c> + <c>InternalsVisibleTo</c>），
    /// **不要再造一个 <c>ScanOnceForTest</c> 同义入口**——多一个 internal 方法只会多一处
    /// 未使用成员的告警面。
    /// </summary>
    internal void ScanOnce(DateTimeOffset now)
    {
        List<UdsTransaction> expired = new();
        lock (_gate)
        {
            foreach (var origin in (ReadOnlySpan<UdsStackOrigin>)[UdsStackOrigin.Diagnostic, UdsStackOrigin.Flash])
            {
                var container = Container(origin);
                for (var i = 0; i < container.Count; i++)
                {
                    var tx = container[i];
                    if (tx.State != UdsTransactionState.Pending) continue;
                    if (tx.DeadlineUtc > now) continue;

                    var timedOut = tx with { State = UdsTransactionState.TimedOut };
                    container[i] = timedOut;
                    expired.Add(timedOut);
                }
            }
        }

        foreach (var tx in expired) TransactionUpdated?.Invoke(tx);
    }

    private List<UdsTransaction> Container(UdsStackOrigin origin)
        => origin == UdsStackOrigin.Flash ? _flash : _diagnostic;

    private void HandleRequestSent(UdsStackOrigin origin, byte sid, ReadOnlyMemory<byte> payload,
        TimeSpan p2, TimeSpan p2Star)
    {
        UdsTransaction added;
        lock (_gate)
        {
            if (_disposed) return;
            added = new UdsTransaction(
                Index: _nextIndex++,
                RequestSid: sid,
                RequestName: UdsRequestNaming.Describe(sid, payload.Span),
                State: UdsTransactionState.Pending,
                Origin: origin,
                DeadlineUtc: _clock.GetUtcNow() + p2,
                P2StarTimeout: p2Star);
            Append(origin, added);
        }
        TransactionAdded?.Invoke(added);
    }

    private void HandleResponseReceived(UdsStackOrigin origin, ReadOnlyMemory<byte> payload, CanFrame frame)
    {
        if (payload.Length < 1) return;
        var data = payload.Span;
        var sid = data[0];

        UdsTransaction? updated = null;
        UdsTransaction? added = null;

        lock (_gate)
        {
            if (_disposed) return;
            var container = Container(origin);

            if (sid == 0x7F && data.Length >= 3)
            {
                var requestSid = data[1];
                var nrc = data[2];
                var match = FindEarliestPending(container, requestSid);
                if (match < 0) { added = MakeOrphan(origin, requestSid, frame); Append(origin, added); }
                else if (nrc == 0x78)
                {
                    var tx = container[match];
                    updated = tx with
                    {
                        ResponsePendingCount = tx.ResponsePendingCount + 1,
                        // 收到 0x78 后切到 P2*：ECU 明说「还在处理」。
                        DeadlineUtc = _clock.GetUtcNow() + tx.P2StarTimeout,
                    };
                    container[match] = updated;
                }
                else
                {
                    var tx = container[match];
                    updated = Close(tx, UdsTransactionState.NegativeResponse, frame, nrc);
                    container[match] = updated;
                }
            }
            else if (sid is >= 0x40 and <= 0x7E)
            {
                var requestSid = (byte)(sid - 0x40);
                var match = FindEarliestPending(container, requestSid);
                if (match < 0) { added = MakeOrphan(origin, requestSid, frame); Append(origin, added); }
                else
                {
                    var tx = container[match];
                    updated = Close(tx, UdsTransactionState.Completed, frame, nrc: null);
                    container[match] = updated;
                }
            }
            else
            {
                // 既不是正响应也不是否定响应：无从反推请求 SID，按响应 SID 记 Orphan。
                added = MakeOrphan(origin, sid, frame);
                Append(origin, added);
            }
        }

        if (added is not null) TransactionAdded?.Invoke(added);
        if (updated is not null) TransactionUpdated?.Invoke(updated);
    }

    private static int FindEarliestPending(List<UdsTransaction> container, byte requestSid)
    {
        for (var i = 0; i < container.Count; i++)
        {
            if (container[i].State == UdsTransactionState.Pending
                && container[i].RequestSid == requestSid)
                return i;
        }
        return -1;
    }

    private static UdsTransaction Close(
        UdsTransaction tx, UdsTransactionState state, CanFrame frame, byte? nrc) => tx with
    {
        State = state,
        NegativeResponseCode = nrc,
        ResponseFrameIdRaw = frame.Id.Raw,
        ResponseFrameIsExtended = frame.Id.Format == FrameFormat.Extended,
        ResponseChannelHandle = frame.Channel.Handle,
        ResponseTimestampMicroseconds = frame.Timestamp.TotalMicroseconds,
    };

    private UdsTransaction MakeOrphan(UdsStackOrigin origin, byte requestSid, CanFrame frame) => new(
        Index: _nextIndex++,
        RequestSid: requestSid,
        RequestName: $"{requestSid:X2} 响应（无对应请求）",
        State: UdsTransactionState.Orphan,
        Origin: origin,
        ResponseFrameIdRaw: frame.Id.Raw,
        ResponseFrameIsExtended: frame.Id.Format == FrameFormat.Extended,
        ResponseChannelHandle: frame.Channel.Handle,
        ResponseTimestampMicroseconds: frame.Timestamp.TotalMicroseconds);

    private void Append(UdsStackOrigin origin, UdsTransaction tx)
    {
        var container = Container(origin);
        container.Add(tx);
        if (origin == UdsStackOrigin.Diagnostic && container.Count > _diagnosticCapacity)
            container.RemoveRange(0, container.Count - _diagnosticCapacity);
    }

    public void Dispose()
    {
        lock (_gate) { _disposed = true; }
    }

    /// <summary>把固定 origin 绑定到共享追踪器上的薄适配器。</summary>
    private sealed class Observer(UdsTransactionTracker tracker, UdsStackOrigin origin)
        : IUdsTransactionObserver
    {
        public void OnRequestSent(byte sid, ReadOnlyMemory<byte> payload, TimeSpan p2, TimeSpan p2Star)
            => tracker.HandleRequestSent(origin, sid, payload, p2, p2Star);

        public void OnResponseReceived(ReadOnlyMemory<byte> payload, CanFrame frame)
            => tracker.HandleResponseReceived(origin, payload, frame);
    }
}
```

> **实现注意**：`Snapshot` 返回的是容器副本，调用方拿到的是值记录，不会与内部状态打架。
> `FindEarliestPending` 按容器顺序（即序号升序）取第一个匹配，这就是「先进先出」。

- [ ] **Step 5: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsTransactionTrackerTests"`
Expected: PASS 9/9

- [ ] **Step 6: 反向验证（0x78 分支）**

把 `else if (nrc == 0x78)` 整段删掉，让 0x78 落到 `else` 的闭合分支，重跑 Step 5。
Expected: `Nrc_0x78_Does_Not_Close_The_Transaction` 变红（`stillPending.State` 是 `NegativeResponse`）。
改回后重跑，恢复绿。

- [ ] **Step 7: 反向验证（Orphan 分支）**

把 `if (match < 0) { added = MakeOrphan(...); }` 改成 `if (match < 0) { return; }`，重跑 Step 5。
Expected: `A_Response_With_No_Request_Becomes_An_Orphan` 与 `A_Late_Response_After_Timeout_Becomes_An_Orphan` 变红。
改回后重跑，恢复绿。

- [ ] **Step 8: Commit**

```bash
git add src/PeakCan.Host.Core/Uds/Observation/IUdsTransactionObserver.cs \
        src/PeakCan.Host.App/Services/Uds/UdsTransactionTracker.cs \
        tests/PeakCan.Host.App.Tests/Services/Uds/UdsTransactionTrackerTests.cs
git commit -m "feat(uds): pair requests with responses, treating 0x78 as non-terminal"
```

---

## Task 5: P2 / P2\* 超时与定时扫描

**Files:**
- Modify: `src/PeakCan.Host.App/Services/Uds/UdsTransactionTracker.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Uds/UdsTransactionTrackerTests.cs`（追加）

**Interfaces:**
- Consumes: Task 4 的 `UdsTransactionTracker`
- Produces:
  - `public UdsTransactionTracker(int diagnosticCapacity = 5000, TimeProvider? clock = null, ITimerFactory? timers = null)`
  - 行为：首个 Pending 出现时启动扫描，Pending 清空后停止

- [ ] **Step 1: 写失败测试**

追加：

```csharp
    private static FakeTimeProvider NewClock() => new(DateTimeOffset.Parse("2026-12-01T00:00:00Z"));

    [Fact]
    public void A_Request_Times_Out_At_P2_When_No_Response_Arrives()
    {
        var clock = NewClock();
        var tracker = new UdsTransactionTracker(clock: clock);
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));

        clock.Advance(TimeSpan.FromMilliseconds(49));
        tracker.ScanOnce(clock.GetUtcNow());
        tracker.Snapshot(UdsStackOrigin.Diagnostic).Single().State
            .Should().Be(UdsTransactionState.Pending, "49ms 还没到 P2");

        clock.Advance(TimeSpan.FromMilliseconds(2));
        tracker.ScanOnce(clock.GetUtcNow());
        tracker.Snapshot(UdsStackOrigin.Diagnostic).Single().State
            .Should().Be(UdsTransactionState.TimedOut);
    }

    [Fact]
    public void After_A_0x78_The_Deadline_Switches_To_P2Star()
    {
        var clock = NewClock();
        var tracker = new UdsTransactionTracker(clock: clock);
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x31, new byte[] { 0x31, 0x01, 0xFF, 0x00 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        observer.OnResponseReceived(new byte[] { 0x7F, 0x31, 0x78 },
            ResponseFrame(new byte[] { 0x7F, 0x31, 0x78 }));

        clock.Advance(TimeSpan.FromMilliseconds(4000));
        tracker.ScanOnce(clock.GetUtcNow());
        tracker.Snapshot(UdsStackOrigin.Diagnostic).Single().State
            .Should().Be(UdsTransactionState.Pending,
                "收到 0x78 后切换到 P2*（5000ms），4 秒时不该超时");

        clock.Advance(TimeSpan.FromMilliseconds(1001));
        tracker.ScanOnce(clock.GetUtcNow());
        tracker.Snapshot(UdsStackOrigin.Diagnostic).Single().State
            .Should().Be(UdsTransactionState.TimedOut);
    }

    [Fact]
    public void Scan_Does_Not_Run_Faster_Than_Fifty_Milliseconds()
    {
        var clock = NewClock();
        var timers = new FakeTimerFactory();
        using var tracker = new UdsTransactionTracker(clock: clock, timers: timers);
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(5000));

        timers.CreatedTimers.Should().HaveCount(1, "有 Pending 时必须起一个扫描定时器");
        timers.CreatedTimers[0].Period.Should().Be(TimeSpan.FromMilliseconds(50),
            "扫描周期固定 50ms：下界保证 P2=1ms 时也不空转");
    }

    [Fact]
    public void The_Scan_Timer_Stops_When_Nothing_Is_Pending()
    {
        var clock = NewClock();
        var timers = new FakeTimerFactory();
        using var tracker = new UdsTransactionTracker(clock: clock, timers: timers);
        var observer = tracker.CreateObserver(UdsStackOrigin.Diagnostic);

        observer.OnRequestSent(0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        observer.OnResponseReceived(new byte[] { 0x62, 0xF1, 0x90, 0x41 },
            ResponseFrame(new byte[] { 0x62, 0xF1, 0x90, 0x41 }));

        timers.CreatedTimers[0].IsDisposed.Should()
            .BeTrue("Pending 清空后必须停掉扫描，否则空转");
    }
```

> `FakeTimerFactory` 与 `FakePeriodicTimer` 已在 `tests/PeakCan.Host.App.Tests/Services/FakeTimerFactory.cs`，同程序集可直接用。若 `FakePeriodicTimer` 没有 `Period` / `IsDisposed` 属性，先补上（只加属性，不改行为）。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsTransactionTrackerTests"`
Expected: 编译失败，`error CS1739: The best overload ... does not have a parameter named 'timers'`

- [ ] **Step 3: 给 `FakePeriodicTimer` 补 `IsDisposed`**

`tests/PeakCan.Host.App.Tests/Services/FakeTimerFactory.cs`，`FakePeriodicTimer` 类里加一个只读属性（纯加法，不改既有行为）：

```csharp
    /// <summary>测试探针：断言消费者确实释放了定时器（Pending 清空后必须停扫描）。</summary>
    public bool IsDisposed { get; private set; }
```

并在 `DisposeAsync` 开头置位：

```csharp
    public ValueTask DisposeAsync()
    {
        IsDisposed = true;
        lock (_waiters)
        {
            foreach (var w in _waiters) w.TrySetCanceled();
            _waiters.Clear();
        }
        return ValueTask.CompletedTask;
    }
```

- [ ] **Step 4: 实现**

在 `UdsTransactionTracker` 里加字段、改 ctor、加扫描生命周期：

```csharp
    private readonly ITimerFactory _timers;
    private IPeriodicTimer? _scanTimer;
    private CancellationTokenSource? _scanCts;
```

ctor 加参数（默认 `new PeriodicTimerFactory()`）：

```csharp
    public UdsTransactionTracker(
        int diagnosticCapacity = 5000,
        TimeProvider? clock = null,
        ITimerFactory? timers = null)
    {
        _diagnosticCapacity = Math.Max(1, diagnosticCapacity);
        _clock = clock ?? TimeProvider.System;
        _timers = timers ?? new PeriodicTimerFactory();
    }
```

在 `HandleRequestSent` 的 `TransactionAdded?.Invoke(added);` 之前加：

```csharp
        EnsureScanRunning();
```

在 `HandleResponseReceived` 的两个 `Invoke` 之后加：

```csharp
        StopScanIfIdle();
```

（两处 `Invoke` 都要跟一次 `StopScanIfIdle()`——新增事务可能是 Orphan（无 Pending），更新可能是闭合。）

新增三个私有方法：

```csharp
    /// <summary>有 Pending 时确保扫描在跑。周期固定 50 ms（见计划裁决表）。</summary>
    private void EnsureScanRunning()
    {
        IPeriodicTimer timer;
        CancellationToken token;
        lock (_gate)
        {
            if (_scanTimer is not null || _disposed) return;
            if (!HasPending()) return;
            _scanCts = new CancellationTokenSource();
            // 定时器与 token 在锁内一起取出：锁外的循环体只能看到这一对，
            // 不会读到已被 StopScanIfIdle 换掉的另一个实例。
            timer = _timers.CreateTimer(TimeSpan.FromMilliseconds(50));
            _scanTimer = timer;
            token = _scanCts.Token;
        }
        _ = RunScanLoopAsync(timer, token);
    }

    /// <summary>没有 Pending 了就停掉扫描。</summary>
    private void StopScanIfIdle()
    {
        IPeriodicTimer? timer;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (HasPending()) return;
            timer = _scanTimer;
            cts = _scanCts;
            _scanTimer = null;
            _scanCts = null;
        }

        if (cts is null) return;
        cts.Cancel();
        cts.Dispose();
        if (timer is not null) _ = timer.DisposeAsync().AsTask();
    }

    private bool HasPending()
        => _diagnostic.Any(t => t.State == UdsTransactionState.Pending)
           || _flash.Any(t => t.State == UdsTransactionState.Pending);

    private async Task RunScanLoopAsync(IPeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                ScanOnce(_clock.GetUtcNow());
        }
        catch (OperationCanceledException)
        {
            // 正常停止路径：Pending 清空或 Dispose 取消。
        }
    }
```

`Dispose` 里补停止：

```csharp
    public void Dispose()
    {
        IPeriodicTimer? timer;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            _disposed = true;
            timer = _scanTimer;
            cts = _scanCts;
            _scanTimer = null;
            _scanCts = null;
        }
        cts?.Cancel();
        cts?.Dispose();
        if (timer is not null) _ = timer.DisposeAsync().AsTask();
    }
```

补 using：`using PeakCan.Host.Core.Services;`（`ITimerFactory` / `PeriodicTimerFactory` / `IPeriodicTimer` 都在这个命名空间，见 `src/PeakCan.Host.Core/Services/ITimerFactory.cs` 与 `PeriodicTimerFactory.cs`）。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsTransactionTrackerTests"`
Expected: PASS 13/13

- [ ] **Step 5: 反向验证（P2* 切换）**

把 `DeadlineUtc = _clock.GetUtcNow() + tx.P2StarTimeout` 改回 `DeadlineUtc = tx.DeadlineUtc`（不延长），重跑 Step 4。
Expected: `After_A_0x78_The_Deadline_Switches_To_P2Star` 变红（4 秒时就超时）。
改回后重跑，恢复绿。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Services/Uds/UdsTransactionTracker.cs \
        tests/PeakCan.Host.App.Tests/Services/Uds/UdsTransactionTrackerTests.cs
git commit -m "feat(uds): time out pending transactions on P2 and P2-star"
```

---

## Task 6: `UdsClient` 的观察者缝 + 诊断栈接线

**Files:**
- Modify: `src/PeakCan.Host.Core/Uds/UdsClient.cs:140-151, 166-180, 203-225`
- Modify: `src/PeakCan.Host.Core/Uds/UdsClient/TransportFlow.cs:398-406, 408-457`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder.cs:322-336`
- Test: `tests/PeakCan.Host.Core.Tests/Uds/UdsClientObserverTests.cs`

**Interfaces:**
- Consumes: `IUdsTransactionObserver`（Task 4）
- Produces: 三个 `UdsClient` ctor 各多一个尾参 `IUdsTransactionObserver? observer = null`

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.Core.Tests/Uds/UdsClientObserverTests.cs`：

```csharp
using System.Collections.Generic;
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.Host.Core.Uds.Observation;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

public sealed class UdsClientObserverTests
{
    private const uint ReqId = 0x7E0;
    private const uint RespId = 0x7E8;

    private sealed class RecordingObserver : IUdsTransactionObserver
    {
        public List<(byte Sid, byte[] Payload, TimeSpan P2, TimeSpan P2Star)> Requests { get; } = new();
        public List<(byte[] Payload, CanFrame Frame)> Responses { get; } = new();

        public void OnRequestSent(byte sid, System.ReadOnlyMemory<byte> payload, TimeSpan p2, TimeSpan p2Star)
            => Requests.Add((sid, payload.ToArray(), p2, p2Star));

        public void OnResponseReceived(System.ReadOnlyMemory<byte> payload, CanFrame frame)
            => Responses.Add((payload.ToArray(), frame));
    }

    private static (UdsClient Client, IsoTpLayer Iso, RecordingObserver Observer) NewClient(
        UdsTimer? timer = null)
    {
        var observer = new RecordingObserver();
        var iso = new IsoTpLayer(
            new CanIdConfig { RequestId = ReqId, ResponseId = RespId }, _ => { });
        var client = new UdsClient(iso, timer: timer, sessionLogger: null, timeProvider: null, observer: observer);
        return (client, iso, observer);
    }

    private static CanFrame Response(byte[] payload)
        => new(new CanId(RespId, FrameFormat.Standard), payload, FrameFlags.None,
               new ChannelId(0x51), Timestamp.FromMicroseconds(5_000_000UL));

    [Fact]
    public void Sending_A_Request_Notifies_The_Observer_With_The_Current_Timeouts()
    {
        var timer = new UdsTimer
        {
            P2Timeout = TimeSpan.FromMilliseconds(70),
            P2StarTimeout = TimeSpan.FromSeconds(7),
        };
        var (client, _, observer) = NewClient(timer);

        // 触发一次请求（不 await 响应，P2 超时会让它抛，这里只关心通知）。
        _ = client.SendRequestAsync(0x22, new byte[] { 0xF1, 0x90 }).ContinueWith(_ => { });

        // 发送是异步的，等一小会儿让 OnRequestSent 落地。
        System.Threading.SpinWait.SpinUntil(() => observer.Requests.Count > 0, TimeSpan.FromSeconds(2))
            .Should().BeTrue("请求发出时必须通知观察者");

        var req = observer.Requests[0];
        req.Sid.Should().Be(0x22);
        req.Payload.Should().Equal(0x22, 0xF1, 0x90);
        req.P2.Should().Be(TimeSpan.FromMilliseconds(70), "P2 由 UdsClient 读当前 _timer，跟随用户在通信参数面板的修改");
        req.P2Star.Should().Be(TimeSpan.FromSeconds(7));
    }

    [Fact]
    public void A_Reassembled_Response_Is_Forwarded_To_The_Observer_With_Its_Frame()
    {
        var (_, iso, observer) = NewClient();

        // 直接驱动 ISO-TP 的重组完成路径（等价于 ECU 回了一帧 SF）。
        iso.ProcessFrame(Response(new byte[] { 0x03, 0x62, 0xF1, 0x90 }));

        observer.Responses.Should().HaveCount(1);
        observer.Responses[0].Payload.Should().Equal(0x62, 0xF1, 0x90);
        observer.Responses[0].Frame.Channel.Handle.Should().Be(0x51);
        observer.Responses[0].Frame.Timestamp.TotalMicroseconds.Should().Be(5_000_000UL);
    }

    [Fact]
    public void Without_An_Observer_Nothing_Changes()
    {
        var iso = new IsoTpLayer(new CanIdConfig { RequestId = ReqId, ResponseId = RespId }, _ => { });
        var client = new UdsClient(iso);   // 既有 1 参 ctor，行为必须零变化

        // 不应抛异常，也不应有任何观察者相关状态。
        var act = () => iso.ProcessFrame(Response(new byte[] { 0x03, 0x62, 0xF1, 0x90 }));
        act.Should().NotThrow("observer 为 null 时是纯观测关闭，不得改变既有行为");
        client.Dispose();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~UdsClientObserverTests"`
Expected: 编译失败，`error CS1739: ... does not have a parameter named 'observer'`

- [ ] **Step 3: 改三个 ctor**

`src/PeakCan.Host.Core/Uds/UdsClient.cs`。加字段：

```csharp
    private readonly IUdsTransactionObserver? _observer;
```

在 `using` 区加 `using PeakCan.Host.Core.Uds.Observation;`。

三个 ctor 各在**最后一个参数之后**加 `IUdsTransactionObserver? observer = null`，并在 ctor 体里 `_observer = observer;`，同时订阅响应侧：

```csharp
        // 观察者同时接两侧：请求侧由本类在发送前通知，响应侧直接挂 ISO-TP 的重组事件。
        // 订阅放在 ctor 里、退订放在 Dispose 里，与既有 MessageReceived 同一生命周期。
        if (_observer is not null) _isoTp.MessageReassembled += OnMessageReassembled;
```

> 三个 ctor 都要加。注意：`UdsClient(isoTp, timer, sessionLogger, timeProvider)` 与
> `UdsClient(isoTp, keyAlgorithm, timer, sessionLogger, timeProvider)` 的参数类型不同，
> 追加同名尾参不会产生重载歧义。

- [ ] **Step 4: 在 `TransportFlow` 里接请求侧与响应侧**

`SendRequestInternalAsync` 开头（`_pendingRequestSid = request[0];` 之后）：

```csharp
        // 请求侧观测：调用边界，不是帧边界。P2/P2* 由本类读当前 _timer 后传过去，
        // 追踪器因此不需要任何跨层访问，也自动跟随通信参数面板的修改。
        _observer?.OnRequestSent(request[0], request, _timer.P2Timeout, _timer.P2StarTimeout);
```

新增响应转发方法（放在 `OnMessageReceived` 旁边）：

```csharp
    /// <summary>
    /// 把重组完成的消息连同首帧身份转发给观察者。
    /// <para>
    /// <b>不过滤 SID</b>：<see cref="OnMessageReceived"/> 只处理「正在等的那条响应」，
    /// 而追踪器需要看到全部响应（包括无主的 Orphan）。两者职责不同，所以是两个订阅。
    /// </para>
    /// </summary>
    private void OnMessageReassembled(byte[] payload, CanFrame frame)
        => _observer?.OnResponseReceived(payload, frame);
```

`Dispose` 里加退订（放在 `_isoTp.MessageReceived -= OnMessageReceived;` 之后）：

```csharp
        if (_observer is not null) _isoTp.MessageReassembled -= OnMessageReassembled;
```

- [ ] **Step 5: 接线诊断栈**

`src/PeakCan.Host.App/Composition/AppHostBuilder.cs`。先注册追踪器（放在 `UdsClient` 注册之前——工厂是惰性的，但显式顺序更清楚）：

```csharp
        // 4a：在线事务追踪。纯服务层，两个栈共用一个实例、按 origin 分容器。
        builder.Services.AddSingleton<PeakCan.Host.App.Services.Uds.UdsTransactionTracker>(sp =>
            new PeakCan.Host.App.Services.Uds.UdsTransactionTracker(
                diagnosticCapacity: 5000,
                clock: sp.GetService<TimeProvider>()));
```

然后改 `UdsClient` 工厂，把观察者传进去：

```csharp
        builder.Services.AddSingleton<PeakCan.Host.Core.Uds.UdsClient>(sp =>
        {
            var isoTp = sp.GetRequiredService<PeakCan.Host.Core.Uds.IsoTp.IsoTpLayer>();
            var keyAlgorithm = sp.GetRequiredService<PeakCan.Host.Core.Uds.IKeyDerivationAlgorithm>();
            var sessionLogger = sp.GetService<ILogger<PeakCan.Host.Core.Uds.UdsSession>>();
            var observer = sp.GetRequiredService<PeakCan.Host.App.Services.Uds.UdsTransactionTracker>()
                .CreateObserver(PeakCan.Host.App.Services.Uds.UdsStackOrigin.Diagnostic);
            if (_udsSecurityLockoutConfig is { } lockoutConfig)
            {
                return new PeakCan.Host.Core.Uds.UdsClient(
                    isoTp, keyAlgorithm, lockoutConfig,
                    timer: null, sessionLogger: sessionLogger, timeProvider: null, observer: observer);
            }
            return new PeakCan.Host.Core.Uds.UdsClient(
                isoTp, keyAlgorithm, sessionLogger: sessionLogger, timeProvider: null, observer: observer);
        });
```

- [ ] **Step 6: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~UdsClientObserverTests"`
Expected: PASS 3/3

- [ ] **Step 7: 跑既有 UdsClient 回归**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~UdsClient"`
Expected: 全绿。76 处 `new UdsClient(...)` 调用点靠可选尾参保持源码兼容，一条都不能红。

- [ ] **Step 8: 反向验证**

把 `SendRequestInternalAsync` 里新加的 `_observer?.OnRequestSent(...)` 整行删掉，重跑 Step 6。
Expected: `Sending_A_Request_Notifies_The_Observer_With_The_Current_Timeouts` 变红。
改回后重跑，恢复绿。

- [ ] **Step 9: Commit**

```bash
git add src/PeakCan.Host.Core/Uds/UdsClient.cs \
        src/PeakCan.Host.Core/Uds/UdsClient/TransportFlow.cs \
        src/PeakCan.Host.App/Composition/AppHostBuilder.cs \
        tests/PeakCan.Host.Core.Tests/Uds/UdsClientObserverTests.cs
git commit -m "feat(uds): give UdsClient an optional transaction observer"
```

---

## Task 7: 刷写副栈接入追踪（`Origin = Flash`），拆栈时退订

**Files:**
- Modify: `src/PeakCan.Host.App/Composition/SecondaryFlashStack.cs:182-296`（工厂）与类字段
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder.cs:371-375`（工厂注册）
- Test: `tests/PeakCan.Host.App.Tests/Composition/FlashTransactionTrackingTests.cs`

**Interfaces:**
- Consumes: `UdsTransactionTracker.CreateObserver(UdsStackOrigin.Flash)`（Task 4）、`UdsClient` 的 observer 尾参（Task 6）
- Produces: `SecondaryFlashStack` 拆栈时自动退订，并清空刷写容器

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/Composition/FlashTransactionTrackingTests.cs`：

```csharp
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Uds.IsoTp;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.Composition;

public sealed class FlashTransactionTrackingTests
{
    private static CanFrame Response(byte[] payload)
        => new(new CanId(0x7E8, FrameFormat.Standard), payload, FrameFlags.None,
               new ChannelId(0x51), Timestamp.FromMicroseconds(5_000_000UL));

    [Fact]
    public void After_Teardown_The_Tracker_Receives_No_More_Flash_Responses()
    {
        var tracker = new UdsTransactionTracker();
        var observer = tracker.CreateObserver(UdsStackOrigin.Flash);

        var iso = new IsoTpLayer(
            new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { },
            NullLogger<IsoTpLayer>.Instance);
        var client = new UdsClient(iso, timer: null, sessionLogger: null,
            timeProvider: null, observer: observer);

        // 副栈还活着：响应进刷写容器。
        iso.ProcessFrame(Response(new byte[] { 0x03, 0x62, 0xF1, 0x90 }));
        tracker.Snapshot(UdsStackOrigin.Flash).Should().HaveCount(1);

        // 拆栈：client.Dispose() 必须退订 MessageReassembled。
        client.Dispose();
        iso.ProcessFrame(Response(new byte[] { 0x03, 0x62, 0xF1, 0x91 }));

        tracker.Snapshot(UdsStackOrigin.Flash).Should().HaveCount(1,
            "副栈拆掉后，迟到的响应不得再灌进刷写容器——否则下一轮刷写会看到上一轮的残留");
    }

    [Fact]
    public void Clearing_The_Flash_Container_Drops_All_Flash_Transactions()
    {
        var tracker = new UdsTransactionTracker();
        var observer = tracker.CreateObserver(UdsStackOrigin.Flash);

        observer.OnRequestSent(0x34, new byte[] { 0x34, 0x00, 0x44 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));
        tracker.Snapshot(UdsStackOrigin.Flash).Should().HaveCount(1);

        tracker.ClearFlash();

        tracker.Snapshot(UdsStackOrigin.Flash).Should().BeEmpty(
            "刷写结束了，它的中间过程不再是「当前可查的东西」");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~FlashTransactionTrackingTests"`
Expected: 第一条失败在 `HaveCount(1)`（响应没被转发——因为 `UdsClient` 的退订逻辑若没接上，或者 `observer` 没挂上）。若编译失败则是命名空间问题，先修 using 再看真实失败。

> 说明：`UdsClient` 的退订在 Task 6 已实现，所以第一条**可能一开始就绿**。
> 若如此，把 Task 6 Step 4 的 `if (_observer is not null) _isoTp.MessageReassembled -= OnMessageReassembled;` 注释掉再跑，确认它变红，然后恢复——这是对**退订**这条修复的反向验证，不是对测试本身的。

- [ ] **Step 3: 工厂接收追踪器并传给副栈 client**

`src/PeakCan.Host.App/Composition/SecondaryFlashStack.cs`。`SecondaryFlashStackFactory` 加字段与 ctor 参数：

```csharp
    private readonly PeakCan.Host.App.Services.Uds.UdsTransactionTracker _tracker;
```

ctor 参数列表末尾加：

```csharp
        PeakCan.Host.App.Services.Uds.UdsTransactionTracker tracker)
```

ctor 体里（在既有 `ArgumentNullException.ThrowIfNull(...)` 之后）：

```csharp
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
```

`Build` 里构造副栈 client 的那一行改成（`SecondaryFlashStack.cs:294` 附近）：

```csharp
        // 刷写事务也追踪：用户最需要回溯刷写。origin 固定 Flash，进独立容器，
        // 不挤占诊断的环形缓冲（一轮刷写数千条）。
        var client = new UdsClient(
            isoTp, keyAlgo, _timerFactory(), _sessionLogger,
            timeProvider: null,
            observer: _tracker.CreateObserver(PeakCan.Host.App.Services.Uds.UdsStackOrigin.Flash));
```

- [ ] **Step 4: `SecondaryFlashStack` 持有追踪器，拆栈末尾清空刷写容器**

`SecondaryFlashStack` 加字段与 ctor 参数：

```csharp
    private readonly PeakCan.Host.App.Services.Uds.UdsTransactionTracker _tracker;
```

ctor 参数末尾加 `PeakCan.Host.App.Services.Uds.UdsTransactionTracker tracker`，体内：

```csharp
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
```

工厂 `Build` 的 `return new SecondaryFlashStack(...)` 末尾补上 `_tracker`。

`Dispose` 方法体末尾（`try { _dllKey?.Dispose(); } catch (...) { ... }` 之后、方法结束大括号之前）加：

```csharp
        // 拆栈后清空刷写事务容器。刷写结束了，中间过程不再可查——这与「刷写最需要回溯」
        // 不矛盾：回溯发生在进行中与刚结束，长期留存的是刷写报告，不是逐条事务。
        // 放在最后：此刻 _client 已退订，不会再有新响应进来。
        _tracker.ClearFlash();
```

> **顺序**：先 `DetachFromRouter` → `_client.Dispose()`（退订）→ `_isoTp.Dispose()` → `_dllKey.Dispose()` → 最后 `_tracker.ClearFlash()`。
> 清空放在最后，避免「退了订但还没清」的中间窗口被 UI 读到半截状态。

- [ ] **Step 5: DI 注册**

`src/PeakCan.Host.App/Composition/AppHostBuilder.cs` 的 `ISecondaryFlashStackFactory` 注册，把追踪器传进去：

```csharp
        builder.Services.AddSingleton<PeakCan.Host.App.ViewModels.Uds.FlashPipeline.ISecondaryFlashStackFactory>(sp =>
            new PeakCan.Host.App.Composition.SecondaryFlashStackFactory(
                ...既有参数...,
                sp.GetRequiredService<PeakCan.Host.App.Services.Uds.UdsTransactionTracker>()));
```

- [ ] **Step 6: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~FlashTransactionTrackingTests"`
Expected: PASS 2/2

- [ ] **Step 7: 跑既有刷写回归**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~FlashPanel"`
Expected: 全绿。副栈的构造图多了一个依赖，但拆栈顺序与句柄释放逻辑一行未改。

- [ ] **Step 8: Commit**

```bash
git add src/PeakCan.Host.App/Composition/SecondaryFlashStack.cs \
        src/PeakCan.Host.App/Composition/AppHostBuilder.cs \
        tests/PeakCan.Host.App.Tests/Composition/FlashTransactionTrackingTests.cs
git commit -m "feat(uds): track flash transactions separately and drop them on teardown"
```

---

## Task 8: 把追踪器接到 `UdsViewModel`（4b 的数据源）

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/UdsViewModel.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder.cs`（`UdsViewModel` 的解析点）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsViewModelTransactionsTests.cs`

**Interfaces:**
- Consumes: `UdsTransactionTracker`（Task 4）、`UdsTransaction`（Task 3）
- Produces:
  - `public ObservableCollection<UdsTransaction> Transactions { get; }`
  - `public UdsTransaction? SelectedTransaction { get; set; }`（可写，DataGrid 双向绑定）

> **为什么这条必须在本计划里**：4b 的 `uds.session` 视图绑 `{Binding Transactions}` 与
> `{Binding SelectedTransaction}`，4d 的发布者订阅 `SelectedTransaction` 的变化。
> 两个计划都假设 `UdsViewModel` 上已经有这两个成员——若 4a 不做，4b 一开始就编译失败。

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsViewModelTransactionsTests.cs`：

```csharp
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds;

/// <summary>
/// 事务列表是 <see cref="UdsViewModel"/> 的只读镜像——数据由追踪器产生，
/// VM 不自己造事务，只负责把追踪器的快照同步到可绑定的集合。
/// </summary>
public sealed class UdsViewModelTransactionsTests
{
    /// <summary>
    /// 最小可用的 UdsViewModel。既有测试直接 new（没有共享的 NewVm 辅助），
    /// 这里沿用同一形状，只多传一个追踪器。
    /// </summary>
    private static UdsViewModel NewVm(UdsTransactionTracker? transactionTracker = null)
    {
        var isoTp = new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { });
        var uds = new UdsClient(isoTp, new UdsTimer());
        return new UdsViewModel(
            new SessionPanelViewModel(uds, NullLogger<SessionPanelViewModel>.Instance),
            new DidPanelViewModel(uds, new DidDatabase(userJsonPath: null, logger: NullLogger<DidDatabase>.Instance)),
            new RoutinePanelViewModel(uds, new RoutineDatabase(userJsonPath: null, logger: NullLogger<RoutineDatabase>.Instance)),
            new DtcPanelViewModel(uds),
            transactionTracker: transactionTracker);
    }

    [Fact]
    public void The_Transactions_Collection_Mirrors_The_Diagnostic_Container()
    {
        var tracker = new UdsTransactionTracker();
        var vm = NewVm(tracker);

        tracker.CreateObserver(UdsStackOrigin.Diagnostic).OnRequestSent(
            0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));

        vm.Transactions.Should().ContainSingle(
            "追踪器新增一条诊断事务，VM 的镜像集合必须跟上");
        vm.Transactions[0].RequestSid.Should().Be(0x22);
    }

    [Fact]
    public void Flash_Transactions_Do_Not_Appear_In_The_List()
    {
        var tracker = new UdsTransactionTracker();
        var vm = NewVm(tracker);

        tracker.CreateObserver(UdsStackOrigin.Flash).OnRequestSent(
            0x34, new byte[] { 0x34, 0x00, 0x44 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));

        vm.Transactions.Should().BeEmpty(
            "事务表格只显示诊断事务——一轮刷写数千条，混进去会淹没诊断历史");
    }

    [Fact]
    public void Selecting_A_Transaction_Raises_PropertyChanged()
    {
        var tracker = new UdsTransactionTracker();
        var vm = NewVm(tracker);
        tracker.CreateObserver(UdsStackOrigin.Diagnostic).OnRequestSent(
            0x22, new byte[] { 0x22, 0xF1, 0x90 },
            TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(5000));

        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        vm.SelectedTransaction = vm.Transactions[0];

        raised.Should().Contain(nameof(UdsViewModel.SelectedTransaction),
            "4d 的发布者订阅这个属性；不发通知，选中 UDS 事务就不会触发 Trace 定位");
    }

    [Fact]
    public void Without_A_Tracker_The_List_Is_Empty_And_Selection_Is_Null()
    {
        // 既有构造点（测试、无追踪器的场景）不能崩。
        var vm = NewVm();

        vm.Transactions.Should().BeEmpty();
        vm.SelectedTransaction.Should().BeNull();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsViewModelTransactionsTests"`
Expected: 编译失败，`error CS1061: 'UdsViewModel' does not contain a definition for 'Transactions'`

- [ ] **Step 3: 加成员**

`UdsViewModel.cs`：

```csharp
    /// <summary>
    /// 诊断事务的可绑定镜像（数据源是 <see cref="UdsTransactionTracker"/>）。
    /// <para>
    /// <b>只镜像诊断容器</b>：刷写事务不进这个列表——一轮刷写数千条，会淹没诊断历史。
    /// 刷写事务在 <c>uds.flash</c> 视图的步骤列表里以「该步骤发了什么请求」呈现。
    /// </para>
    /// </summary>
    public ObservableCollection<UdsTransaction> Transactions { get; } = new();

    /// <summary>当前选中的事务。DataGrid 双向绑定；4d 的发布者订阅它的变化。</summary>
    [ObservableProperty]
    private UdsTransaction? _selectedTransaction;
```

构造参数加一个可选的追踪器（放在最后一个可选参数之后）：

```csharp
        UdsLogAnalysisViewModel? logAnalysis = null,
        Services.Uds.UdsTransactionTracker? transactionTracker = null)
```

构造体里（在既有订阅之后）：

```csharp
        // 事务追踪器的镜像同步。没有追踪器时集合恒空——既有构造点不受影响。
        if (transactionTracker is not null)
        {
            transactionTracker.TransactionAdded += OnTransactionAdded;
            transactionTracker.TransactionUpdated += OnTransactionUpdated;
            foreach (var tx in transactionTracker.Snapshot(Services.Uds.UdsStackOrigin.Diagnostic))
                Transactions.Add(tx);
        }
```

两个处理器：

```csharp
    /// <summary>
    /// 新事务进列表。追踪器可能在线程池线程上通知（响应来自 SDK 读线程），
    /// 而 ObservableCollection 的修改必须回到 UI 线程。
    /// </summary>
    private void OnTransactionAdded(Services.Uds.UdsTransaction transaction)
        => ((Action)(() =>
        {
            if (transaction.Origin != Services.Uds.UdsStackOrigin.Diagnostic) return;
            Transactions.Add(transaction);
        })).RunOnUiPost();

    /// <summary>既有事务状态变化：按 Index 找到镜像里的那条并替换。</summary>
    private void OnTransactionUpdated(Services.Uds.UdsTransaction transaction)
        => ((Action)(() =>
        {
            if (transaction.Origin != Services.Uds.UdsStackOrigin.Diagnostic) return;
            for (var i = 0; i < Transactions.Count; i++)
            {
                if (Transactions[i].Index != transaction.Index) continue;
                Transactions[i] = transaction;
                return;
            }
        })).RunOnUiPost();
```

> `RunOnUiPost` 是既有扩展（`ViewModels/DispatcherExtensions.cs:122`），在没有
> `Application.Current` 时同步执行——测试因此不需要 STA 线程。
>
> **环形缓冲的淘汰**：追踪器超容量时会移除最旧的，但 `TransactionAdded` /
> `TransactionUpdated` 两个事件表达不了「移除」。本任务的最小实现是「只增不删」，
> 容量由追踪器自己管（它不再产生被淘汰的事务）。若要镜像也精确同步，加一个
> `TransactionEvicted` 事件——**但那超出 4a 的最小范围**，留到需要时再做，并在
> 计划里记明。

- [ ] **Step 4: DI 接线**

`AppHostBuilder.cs` 的 `UdsViewModel` 注册从 `AddSingleton<UdsViewModel>()`（自动解析构造）
改成显式工厂，把追踪器传进去：

```csharp
        builder.Services.AddSingleton<PeakCan.Host.App.ViewModels.Uds.UdsViewModel>(sp =>
            new PeakCan.Host.App.ViewModels.Uds.UdsViewModel(
                sp.GetRequiredService<PeakCan.Host.App.ViewModels.Uds.SessionPanelViewModel>(),
                sp.GetRequiredService<PeakCan.Host.App.ViewModels.Uds.DidPanelViewModel>(),
                sp.GetRequiredService<PeakCan.Host.App.ViewModels.Uds.RoutinePanelViewModel>(),
                sp.GetRequiredService<PeakCan.Host.App.ViewModels.Uds.DtcPanelViewModel>(),
                sp.GetRequiredService<PeakCan.Host.App.ViewModels.Uds.OdxImportViewModel>(),
                sp.GetRequiredService<PeakCan.Host.App.ViewModels.Uds.FlashPipeline.FlashPanelViewModel>(),
                sp.GetRequiredService<PeakCan.Host.App.ViewModels.Uds.TransportParamsViewModel>(),
                sp.GetRequiredService<PeakCan.Host.App.ViewModels.Uds.UdsLogAnalysisViewModel>(),
                sp.GetRequiredService<PeakCan.Host.App.Services.Uds.UdsTransactionTracker>()));
```

- [ ] **Step 5: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsViewModelTransactionsTests"`
Expected: PASS 4/4

- [ ] **Step 6: 跑既有 UdsViewModel 回归**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsViewModel"`
Expected: 全绿。新参数有默认值，既有构造点不受影响。

- [ ] **Step 7: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/UdsViewModel.cs \
        src/PeakCan.Host.App/Composition/AppHostBuilder.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsViewModelTransactionsTests.cs
git commit -m "feat(uds): mirror diagnostic transactions onto the orchestrator"
```

---

## 完成后的验证

- [ ] **定向回归**（不要跑全量）：

```bash
dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~Uds"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsTransaction"
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~FlashTransaction"
```

Expected: 全绿。

- [ ] **构建零警告**：

```bash
dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj
dotnet build src/PeakCan.Host.Core/PeakCan.Host.Core.csproj
```

Expected: 0 error / 0 warning（`TreatWarningsAsErrors` 已开）。

## 本计划明确不做

- 任何视图、任何 XAML（属 4b）
- 删除 `UdsWindow`（属 4b）
- `EvidenceRef.Origin` 与定位器改造（属 4d）
- 事务列表 UI 与选中发布（属 4b / 4d）
- 请求帧定位（spike 结论：出站帧无通道/时间戳，不可实现）
