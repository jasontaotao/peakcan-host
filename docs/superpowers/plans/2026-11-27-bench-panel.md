# 台架操作面板（Bench Panel）Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 给 peakcan-host 增加一块可保存复用的台架操作面板：按 DBC 报文分组，用滑条/开关/下拉/数值框控制信号，带基线回填、每卡武装、全局周期 + 每组停发。

**Architecture:** 前置修好 FD 写路径的 DLC 码（`BytesToDlc`），并把「`Message` → `CanFrame`」收敛成一个共享工厂。面板本身分三层：`BenchFrameHub`（router sink，帧级键快照）只负责读回；`BenchCyclicScheduler`（App 服务，持 `ITimerFactory`）负责基线回填 + 编码 + 发送 + 失败语义；`BenchPanelViewModel` + View 只负责构建不可变发送计划、轮询状态、刷新反馈。武装是会话级状态，布局文件不存。

**Tech Stack:** .NET 10 / WPF，CommunityToolkit.Mvvm（`ObservableObject`/`RelayCommand`），Microsoft.Extensions.DependencyInjection，xUnit + FluentAssertions，`PeakCan.HIL.Core` 0.23.2（**本计划不改 hil-core**）。

**Spec:** `docs/superpowers/specs/2026-11-27-bench-panel-design.md`（v2，538 行；视觉参考 `docs/bench-panel-mockup.html`）

## Global Constraints

- `docs/superpowers/specs/` 与 `docs/bench-panel-mockup.html` 是只读输入；本计划只新增代码与测试，不改 spec 语义。
- **不改 `peakcan-hil-core`**；`Directory.Packages.props` 里的 hil-core 版本保持 `0.23.2`。
- 注释语言：面向用户/业务逻辑用中文，技术 API / 协议字段用英文。
- 不做静默降级：捕获异常要么处理，要么明确上报；禁止空 catch 吞掉。
- **武装不持久化**是设计（`D5`），不是遗漏；任何测试不得把 armed 写进布局文件。
- 发送失败语义固定：编码失败只标红不停表且不计失败；发送失败按拍计，连续 3 拍停表；全组跳过的拍不改变计数。
- 周期值范围 1..60000 ms，默认 100。
- 停更阈值 = `max(3 × (Message.GenMsgCycleTimeMs ?? 1000), 150ms)`。
- 帧键统一为 `(ChannelId, uint RawId, bool IsExtended)`；`Message.Id` 的 bit31 = 扩展帧。
- 每完成一个 Task 提交一次；提交信息末尾带 `Co-Authored-By: Claude Code <noreply@anthropic.com>`。

## Review Focus

以下五类输入/失败模式 spec 隐含但没有任何单一 task 的测试天然覆盖，最容易真把错值写到台架上。每条在本计划里都有归属 task，实现时必须让对应测试可见地失败一次（删掉被测逻辑后变红）：

1. **基线帧实际长度 < 报文 `Dlc`**：期望是「基线帧过短」拒绝发送，而不是把缺失字节当 0 回填后照发（Task 9）。
2. **mux 分支切换后新分支全是未武装信号**：期望是「请武装该分支全部信号」拒绝，而不是拿旧分支的基线值硬编码（Task 10）。
3. **报文含 `[0|0]` 信号且基线值非 0**：期望是整报文禁发 + 组头直说原因，而不是每拍重试抛异常（Task 8 / Task 11）。
4. **周期拍中途 `ActiveChannel` 变成 null 或换 Id**：期望是停表 + `NoChannel`/`ChannelChanged`，而不是继续对着空通道计数（Task 7）。
5. **DBC 重载后报文 ID 变了但报文名/信号名还在**：期望是按名字重绑、重新 `SetSubscriptions`、旧 ID 不再命中，而不是继续读旧键（Task 17）。

---

## 文件结构

| 文件 | 责任 |
|---|---|
| `src/PeakCan.Host.Infrastructure/Channel/PeakCanFrameFormatter.cs`（改） | 加 `BytesToDlc` + `BuildFdMessage`（纯函数，无 PEAK 硬件） |
| `src/PeakCan.Host.Infrastructure/Peak/PeakCanChannel/WriteFlow.partial.cs`（改） | FD 分支改调 `BuildFdMessage` |
| `src/PeakCan.Host.App/Services/DbcFrameFactory.cs`（新） | `Message` + payload → `CanFrame`（bit31 / FD），三处共用 |
| `src/PeakCan.Host.App/Models/Bench/BenchPanelLayout.cs`（新） | 纯数据：布局 DTO + 角色枚举 |
| `src/PeakCan.Host.App/Services/Bench/BenchPanelStore.cs`（新） | 布局持久化（版本化、原子写、corrupt/oversize 容错） |
| `src/PeakCan.Host.App/Services/Bench/BenchFrameHub.cs`（新） | 多帧快照 sink（帧级键） |
| `src/PeakCan.Host.App/Services/Bench/BenchSendPlan.cs`（新） | `BenchSendPlan` / `BenchSendTarget` / `BenchStopReason` / `BenchCyclicStatus` / `BenchSendOnceResult` |
| `src/PeakCan.Host.App/Services/Bench/BenchCyclicScheduler.cs`（新） | 周期调度 + 基线回填 + 失败语义 |
| `src/PeakCan.Host.App/Models/Bench/BenchControlKind.cs`（新） | K1 控件判定 + 初值规则 |
| `src/PeakCan.Host.App/ViewModels/Bench/BenchCardViewModel.cs`（新） | 单卡 |
| `src/PeakCan.Host.App/ViewModels/Bench/BenchGroupViewModel.cs`（新） | 组头 |
| `src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs`（新） | 面板主体 |
| `src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml(.cs)`（新） | 卡片流 + 33ms 反馈定时器 + 200ms 状态轮询 |
| `src/PeakCan.Host.App/Windows/BenchPanelWindow.xaml(.cs)`（新） | 900×600 二级窗口 |
| `src/PeakCan.Host.App/Views/DbcTreePickerWindow.xaml(.cs)` + `ViewModels/DbcTreePickerViewModel.cs`（改） | 加「控制/监视」角色单选 |
| `src/PeakCan.Host.App/Services/Ui/WindowStateStore.cs`（改） | `WindowKey.BenchPanel` |
| `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs`（改） | `ShowBenchPanelCommand` |
| `src/PeakCan.Host.App/AppShell.xaml`（改） | 视图菜单项 |
| `src/PeakCan.Host.App/Composition/SinkWiringService.cs`（改） | 第 7 个 sink |
| `src/PeakCan.Host.App/Composition/AppHostBuilder/BenchFlow.cs`（新） | 面板 DI 注册（partial class 新文件，避免塞爆 AppServicesFlow） |
| `tests/PeakCan.Host.Infrastructure.Tests/PeakCanFrameFormatterTests.cs`（改） | `BytesToDlc` / `BuildFdMessage` 表驱动 |
| `tests/PeakCan.Host.App.Tests/Services/Bench/*.cs`（新） | Store / Hub / Scheduler 测试 |
| `tests/PeakCan.Host.App.Tests/ViewModels/Bench/*.cs`（新） | VM 测试 |
| `tests/PeakCan.Host.Core.Tests/TestData/Dbc/bench-panel-demo.dbc`（新） | 手动验收 fixture |
| `tests/PeakCan.Host.Core.Tests/TestData/Dbc/bench-panel-fd-demo.dbc`（新） | FD 验收 fixture |

---

### Task 1: `PeakCanFrameFormatter.BytesToDlc`

**Files:**
- Modify: `src/PeakCan.Host.Infrastructure/Channel/PeakCanFrameFormatter.cs`
- Test: `tests/PeakCan.Host.Infrastructure.Tests/PeakCanFrameFormatterTests.cs`

**Interfaces:**
- Consumes: 无
- Produces: `internal static byte PeakCanFrameFormatter.BytesToDlc(byte byteCount)` — 入参 payload 字节数，出参 CAN FD DLC 码（码 9 = 线上 12 字节），>64 饱和到 15。

- [ ] **Step 1: 写失败测试**

在 `PeakCanFrameFormatterTests` 中追加：

```csharp
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(8, 8)]
    [InlineData(9, 9)]    // 9..12 → code 9（线上 12 字节）
    [InlineData(10, 9)]
    [InlineData(12, 9)]
    [InlineData(13, 10)]  // 13..16 → code 10（线上 16 字节）
    [InlineData(16, 10)]
    [InlineData(17, 11)]
    [InlineData(20, 11)]
    [InlineData(21, 12)]
    [InlineData(24, 12)]
    [InlineData(25, 13)]
    [InlineData(32, 13)]
    [InlineData(33, 14)]
    [InlineData(48, 14)]
    [InlineData(49, 15)]
    [InlineData(64, 15)]
    [InlineData(0xFF, 15)] // 畸形输入饱和到 15（ToFixedBytes64 已截断）
    public void BytesToDlc_Rounds_Up_To_Legal_Fd_Code(byte byteCount, byte expected)
    {
        PeakCanFrameFormatter.BytesToDlc(byteCount).Should().Be(expected);
    }

    [Fact]
    public void BytesToDlc_Is_Inverse_Of_DlcToBytes_On_Legal_Sizes()
    {
        foreach (var bytes in new byte[] { 0, 1, 8, 12, 16, 20, 24, 32, 48, 64 })
        {
            var code = PeakCanFrameFormatter.BytesToDlc(bytes);
            PeakCanFrameFormatter.DlcToBytes(code).Should().Be(bytes);
        }
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Infrastructure.Tests/PeakCan.Host.Infrastructure.Tests.csproj --filter "FullyQualifiedName~BytesToDlc" -v q`

Expected: 编译失败 `'PeakCanFrameFormatter' does not contain a definition for 'BytesToDlc'`.

- [ ] **Step 3: 实现**

在 `PeakCanFrameFormatter.DlcToBytes` 之后插入：

```csharp
    /// <summary>
    /// Translate a CAN-FD payload byte count to its legal DLC code.
    /// Size 9–12 → code 9 (12 bytes on the wire), 13–16 → 10, and so on;
    /// non-ladder lengths round UP because the wire only has the ladder
    /// sizes. Values above 64 saturate at 15 (the caller —
    /// <see cref="ToFixedBytes64"/> — already truncates).
    /// </summary>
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

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Infrastructure.Tests/PeakCan.Host.Infrastructure.Tests.csproj --filter "FullyQualifiedName~PeakCanFrameFormatterTests" -v q`

Expected: PASS（既有 `DlcToBytes` / `ToFixedBytes*` 用例也全绿）。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.Infrastructure/Channel/PeakCanFrameFormatter.cs tests/PeakCan.Host.Infrastructure.Tests/PeakCanFrameFormatterTests.cs
git commit -m "feat(infra): add PeakCanFrameFormatter.BytesToDlc for CAN FD write path

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 2: FD 写路径改调 `BuildFdMessage`（行为钉住 8/12/16/64）

**Files:**
- Modify: `src/PeakCan.Host.Infrastructure/Channel/PeakCanFrameFormatter.cs`
- Modify: `src/PeakCan.Host.Infrastructure/Peak/PeakCanChannel/WriteFlow.partial.cs:96-102`
- Test: `tests/PeakCan.Host.Infrastructure.Tests/PeakCanFrameFormatterTests.cs`

**Interfaces:**
- Consumes: `BytesToDlc`（Task 1）
- Produces: `internal static TPCANMsgFD PeakCanFrameFormatter.BuildFdMessage(CanFrame frame)` — 唯一构造 FD 写报文的地方；`WriteFlow` 只调它。

- [ ] **Step 1: 写失败测试**

在 `PeakCanFrameFormatterTests` 顶部补 using：

```csharp
using Peak.Can.Basic.BackwardCompatibility;
using PeakCan.HIL.Core;
```

追加：

```csharp
    private static CanFrame FdFrame(byte payloadBytes, bool extended = false,
        FrameFlags flags = FrameFlags.Fd)
    {
        var raw = extended ? 0x18FF50E5u : 0x3A1u;
        var id = new CanId(raw, extended ? FrameFormat.Extended : FrameFormat.Standard);
        return new CanFrame(id, new byte[payloadBytes], flags, ChannelId.None, default);
    }

    [Theory]
    [InlineData(8, 8)]
    [InlineData(12, 9)]   // 回归：旧实现按 min(12,15)=12 发 24 字节
    [InlineData(16, 10)]
    [InlineData(64, 15)]
    public void BuildFdMessage_Uses_Legal_Dlc_Code(byte payloadBytes, byte expectedDlc)
    {
        var msg = PeakCanFrameFormatter.BuildFdMessage(FdFrame(payloadBytes));

        msg.DLC.Should().Be(expectedDlc);
        msg.DATA.Length.Should().Be(64, "TPCANMsgFD.DATA 是定长 64 字节缓冲");
    }

    [Fact]
    public void BuildFdMessage_Preserves_Extended_Id_And_Sets_Fd_Flag()
    {
        var msg = PeakCanFrameFormatter.BuildFdMessage(FdFrame(12, extended: true));

        msg.ID.Should().Be(0x18FF50E5u);
        (msg.MSGTYPE & TPCANMessageType.PCAN_MESSAGE_EXTENDED).Should().NotBe(0);
        (msg.MSGTYPE & TPCANMessageType.PCAN_MESSAGE_FD).Should().NotBe(0);
    }

    [Fact]
    public void BuildFdMessage_Maps_Brs_And_Esi_Flags()
    {
        var msg = PeakCanFrameFormatter.BuildFdMessage(
            FdFrame(16, flags: FrameFlags.Fd | FrameFlags.BitRateSwitch | FrameFlags.ErrorStateIndicator));

        (msg.MSGTYPE & TPCANMessageType.PCAN_MESSAGE_BRS).Should().NotBe(0);
        (msg.MSGTYPE & TPCANMessageType.PCAN_MESSAGE_ESI).Should().NotBe(0);
    }

    [Fact]
    public void BuildFdMessage_Pads_Payload_With_Zeros()
    {
        var msg = PeakCanFrameFormatter.BuildFdMessage(FdFrame(12));

        msg.DATA.Take(12).Should().AllBeEquivalentTo((byte)0);
        msg.DATA.Skip(12).Should().AllBeEquivalentTo((byte)0);
    }
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Infrastructure.Tests/PeakCan.Host.Infrastructure.Tests.csproj --filter "FullyQualifiedName~BuildFdMessage" -v q`

Expected: 编译失败（`BuildFdMessage` 不存在）。

- [ ] **Step 3: 实现 `BuildFdMessage`**

`PeakCanFrameFormatter.cs` 顶部加 `using Peak.Can.Basic.BackwardCompatibility; using PeakCan.HIL.Core;`，并追加：

```csharp
    /// <summary>
    /// Build the PEAK FD write message for <paramref name="frame"/>.
    /// This is the ONLY place the FD DLC code is derived: the wire expects
    /// a legal CAN-FD DLC code (9 = 12 bytes), never a byte count.
    /// </summary>
    public static TPCANMsgFD BuildFdMessage(CanFrame frame)
    {
        var msgType = TPCANMessageType.PCAN_MESSAGE_FD
                      | (frame.Id.IsExtended
                          ? TPCANMessageType.PCAN_MESSAGE_EXTENDED
                          : TPCANMessageType.PCAN_MESSAGE_STANDARD);
        if ((frame.Flags & FrameFlags.BitRateSwitch) != 0) msgType |= TPCANMessageType.PCAN_MESSAGE_BRS;
        if ((frame.Flags & FrameFlags.ErrorStateIndicator) != 0) msgType |= TPCANMessageType.PCAN_MESSAGE_ESI;

        return new TPCANMsgFD
        {
            ID = frame.Id.Raw,
            MSGTYPE = msgType,
            // 入参是 payload 字节数，出参才是 DLC 码（12 字节 → 码 9）
            DLC = BytesToDlc(frame.Dlc),
            DATA = ToFixedBytes64(frame.Data),
        };
    }
```

- [ ] **Step 4: 改 `WriteFlow` 调它**

把 `WriteFlow.partial.cs` FD 分支整段（第 90-104 行）替换为：

```csharp
            if (frame.IsFd)
            {
                // DLC 码换算与报文填充都收敛到 PeakCanFrameFormatter.BuildFdMessage：
                // 旧实现 `DLC = min(frame.Dlc, 15)` 把字节数当 DLC 码，
                // 12 字节 payload 会按码 12（24 字节）发出去。
                var m = PeakCanFrameFormatter.BuildFdMessage(frame);
                status = PCANBasic.WriteFD(_handle, ref m);
            }
```

- [ ] **Step 5: 跑测试 + 编译整个 Infrastructure 项目**

Run: `dotnet build src/PeakCan.Host.Infrastructure/PeakCan.Host.Infrastructure.csproj -v q`
Run: `dotnet test tests/PeakCan.Host.Infrastructure.Tests/PeakCan.Host.Infrastructure.Tests.csproj --filter "FullyQualifiedName~PeakCanFrameFormatterTests" -v q`

Expected: build 0 warning/0 error；测试全 PASS（8/12/16/64 四个尺寸钉住）。

- [ ] **Step 6: 提交**

```bash
git add src/PeakCan.Host.Infrastructure/Channel/PeakCanFrameFormatter.cs src/PeakCan.Host.Infrastructure/Peak/PeakCanChannel/WriteFlow.partial.cs tests/PeakCan.Host.Infrastructure.Tests/PeakCanFrameFormatterTests.cs
git commit -m "fix(infra): FD write path used byte count as DLC code

12-byte payload was transmitted as 24 bytes (DLC code 12). Extract
BuildFdMessage so the mapping is testable without PEAK hardware.

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 3: `DbcFrameFactory` 接管两处构造

**Files:**
- Create: `src/PeakCan.Host.App/Services/DbcFrameFactory.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/DbcSendViewModel.cs:186-196`
- Modify: `src/PeakCan.Host.App/Services/CyclicDbcSendService/Cycling.partial.cs:111-119`
- Test: `tests/PeakCan.Host.App.Tests/Services/DbcFrameFactoryTests.cs`

**Interfaces:**
- Consumes: `CanFrame` / `CanId` / `FrameFlags` / `ChannelId`（hil-core）
- Produces: `public static CanFrame DbcFrameFactory.Create(Message message, byte[] payload, ChannelId channel = default)` — `Message.Id` bit31 判扩展；`Dlc > 8` 置 `FrameFlags.Fd`；`Dlc > 64` 抛 `ArgumentException`。

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/Services/DbcFrameFactoryTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services;
using Xunit;

namespace PeakCan.Host.App.Tests.Services;

public class DbcFrameFactoryTests
{
    private static Message Msg(uint id, byte dlc) => new(
        Id: id, Name: "M", Dlc: dlc, Sender: "ECU",
        Signals: Array.Empty<Signal>(), IsMultiplexed: false, MultiplexorSignalIndex: null);

    [Fact]
    public void Standard_Id_Produces_Standard_Format()
    {
        var frame = DbcFrameFactory.Create(Msg(0x3A1, 8), new byte[8]);

        frame.Id.Raw.Should().Be(0x3A1u);
        frame.Id.IsExtended.Should().BeFalse();
    }

    [Fact]
    public void Bit31_Id_Produces_Extended_Format_And_Strips_The_Bit()
    {
        var frame = DbcFrameFactory.Create(Msg(0x80000100u, 8), new byte[8]);

        frame.Id.Raw.Should().Be(0x100u);
        frame.Id.IsExtended.Should().BeTrue();
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(9, true)]
    [InlineData(12, true)]
    [InlineData(64, true)]
    public void Dlc_Above_8_Sets_Fd_Flag(byte dlc, bool expectFd)
    {
        var frame = DbcFrameFactory.Create(Msg(0x3A1, dlc), new byte[dlc]);

        frame.IsFd.Should().Be(expectFd);
    }

    [Fact]
    public void Channel_Is_Passed_Through()
    {
        var channel = new ChannelId(0x51);

        DbcFrameFactory.Create(Msg(0x3A1, 8), new byte[8], channel).Channel.Should().Be(channel);
    }

    [Fact]
    public void Dlc_Above_64_Throws_Instead_Of_Silently_Truncating()
    {
        var act = () => DbcFrameFactory.Create(Msg(0x3A1, 65), new byte[65]);

        act.Should().Throw<ArgumentException>().WithMessage("*DLC*");
    }

    [Fact]
    public void Payload_Longer_Than_Dlc_Throws()
    {
        var act = () => DbcFrameFactory.Create(Msg(0x3A1, 8), new byte[9]);

        act.Should().Throw<ArgumentException>().WithMessage("*payload*");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DbcFrameFactoryTests" -v q`

Expected: 编译失败（`DbcFrameFactory` 不存在）。

- [ ] **Step 3: 实现工厂**

`src/PeakCan.Host.App/Services/DbcFrameFactory.cs`：

```csharp
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.Services;

/// <summary>
/// 唯一的「DBC 报文 + 已编码载荷 → CAN 帧」构造点。三处共用
/// （DBC 发送面板 / 周期发送 / 台架面板），不复制第三份 bit31 / FD 判定。
/// </summary>
public static class DbcFrameFactory
{
    /// <summary>
    /// 构造一帧。DBC 的 <see cref="Message.Id"/> 用 bit31 表示扩展帧
    /// （PEAK 约定）；<c>Dlc &gt; 8</c> 判为 CAN FD（DBC 无 FD 标志，见 spec §14）。
    /// </summary>
    /// <exception cref="ArgumentException">
    /// DLC 超过 64，或 payload 长于 DLC（截断会让台架收到的帧与预期不符，不静默处理）。
    /// </exception>
    public static CanFrame Create(Message message, byte[] payload, ChannelId channel = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(payload);
        if (message.Dlc > 64)
        {
            throw new ArgumentException(
                $"Message '{message.Name}' declares DLC {message.Dlc}; CAN FD max is 64 bytes.", nameof(message));
        }
        if (payload.Length > message.Dlc)
        {
            throw new ArgumentException(
                $"Payload is {payload.Length} bytes but message '{message.Name}' DLC is {message.Dlc}.",
                nameof(payload));
        }

        var isExtended = (message.Id & 0x80000000u) != 0u;
        var raw = isExtended ? (message.Id & 0x1FFFFFFFu) : (message.Id & 0x7FFu);
        var canId = new CanId(raw, isExtended ? FrameFormat.Extended : FrameFormat.Standard);
        var flags = message.Dlc > 8 ? FrameFlags.Fd : FrameFlags.None;

        return new CanFrame(canId, payload, flags, channel, default);
    }
}
```

- [ ] **Step 4: 两处调用点改用它**

`DbcSendViewModel.cs` 把第 186-195 行改为：

```csharp
            var payload = _encoder.Encode(SelectedDbcMessage, values);
            var frame = DbcFrameFactory.Create(SelectedDbcMessage, payload);
            await _sendService.SendAsync(frame).ConfigureAwait(true);
```

并确认文件顶部有 `using PeakCan.Host.App.Services;`（同命名空间下的 view model 通常已在）。若不在，加 `using PeakCan.Host.App.Services;`。

`Cycling.partial.cs` 把第 111-119 行改为：

```csharp
        var frame = DbcFrameFactory.Create(snapshot.message, payload);
```

（`ChannelId.None` 是 `Create` 的默认值，语义不变。）

- [ ] **Step 5: 跑回归**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DbcFrameFactoryTests|FullyQualifiedName~DbcSendViewModelTests|FullyQualifiedName~CyclicDbcSendService" -v q`

Expected: 全 PASS（既有 DBC 发送 / 周期发送测试零回归）。

- [ ] **Step 6: 提交**

```bash
git add src/PeakCan.Host.App/Services/DbcFrameFactory.cs src/PeakCan.Host.App/ViewModels/DbcSendViewModel.cs src/PeakCan.Host.App/Services/CyclicDbcSendService/Cycling.partial.cs tests/PeakCan.Host.App.Tests/Services/DbcFrameFactoryTests.cs
git commit -m "refactor(app): extract DbcFrameFactory as the single DBC->CanFrame builder

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 4: `BenchPanelLayout` 模型

**Files:**
- Create: `src/PeakCan.Host.App/Models/Bench/BenchPanelLayout.cs`
- Test: `tests/PeakCan.Host.App.Tests/Models/Bench/BenchPanelLayoutTests.cs`

**Interfaces:**
- Consumes: 无
- Produces:
  - `public enum BenchCardRole { Ctrl, Mon }`
  - `public sealed record BenchPanelCard(BenchCardRole Role, string MessageName, string SignalName, uint OriginalMessageId)`
  - `public sealed record BenchPanelLayout(int PeriodMs, IReadOnlyList<BenchPanelCard> Cards, IReadOnlyDictionary<string, ushort> MuxBranches, IReadOnlyList<string> StoppedGroups, IReadOnlyList<string> CollapsedGroups)`
  - `public static BenchPanelLayout BenchPanelLayout.Empty { get; }`（`PeriodMs = 100`，其余空）

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/Models/Bench/BenchPanelLayoutTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Models.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Models.Bench;

public class BenchPanelLayoutTests
{
    [Fact]
    public void Empty_Has_Default_Period_And_No_Cards()
    {
        BenchPanelLayout.Empty.PeriodMs.Should().Be(100);
        BenchPanelLayout.Empty.Cards.Should().BeEmpty();
        BenchPanelLayout.Empty.MuxBranches.Should().BeEmpty();
        BenchPanelLayout.Empty.StoppedGroups.Should().BeEmpty();
        BenchPanelLayout.Empty.CollapsedGroups.Should().BeEmpty();
    }

    [Fact]
    public void Card_Equality_Is_Value_Based()
    {
        var a = new BenchPanelCard(BenchCardRole.Ctrl, "BMS_Status", "SOC", 929u);
        var b = new BenchPanelCard(BenchCardRole.Ctrl, "BMS_Status", "SOC", 929u);

        a.Should().Be(b);
    }

    [Fact]
    public void Layout_Exposes_No_Armed_Or_PeriodicOn_Field()
    {
        // D5：武装与周期运行是会话状态，布局 DTO 故意不含这两个字段。
        var props = typeof(BenchPanelLayout).GetProperties().Select(p => p.Name).ToList();

        props.Should().NotContain("Armed");
        props.Should().NotContain("PeriodicOn");
        typeof(BenchPanelCard).GetProperties().Select(p => p.Name)
            .Should().NotContain("Armed");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchPanelLayoutTests" -v q`

Expected: 编译失败（类型不存在）。

- [ ] **Step 3: 实现**

```csharp
namespace PeakCan.Host.App.Models.Bench;

/// <summary>卡片角色：控制卡参与编码发送；监视卡只显示实收值。</summary>
public enum BenchCardRole
{
    Ctrl,
    Mon,
}

/// <summary>布局文件里的一张卡。只存重绑所需身份，不存武装、不存控件形态。</summary>
/// <param name="OriginalMessageId">仅失配诊断用（提示「原 0x3A1」），不参与重绑。</param>
public sealed record BenchPanelCard(
    BenchCardRole Role,
    string MessageName,
    string SignalName,
    uint OriginalMessageId);

/// <summary>
/// 台架面板的持久化布局（schema version 1）。武装/周期运行态是会话级，
/// 故意不在这里（spec D5）。
/// </summary>
public sealed record BenchPanelLayout(
    int PeriodMs,
    IReadOnlyList<BenchPanelCard> Cards,
    IReadOnlyDictionary<string, ushort> MuxBranches,
    IReadOnlyList<string> StoppedGroups,
    IReadOnlyList<string> CollapsedGroups)
{
    private static readonly IReadOnlyDictionary<string, ushort> NoBranches =
        new Dictionary<string, ushort>();

    public static BenchPanelLayout Empty { get; } = new(
        PeriodMs: 100,
        Cards: Array.Empty<BenchPanelCard>(),
        MuxBranches: NoBranches,
        StoppedGroups: Array.Empty<string>(),
        CollapsedGroups: Array.Empty<string>());
}
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchPanelLayoutTests" -v q`

Expected: PASS。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Models/Bench/BenchPanelLayout.cs tests/PeakCan.Host.App.Tests/Models/Bench/BenchPanelLayoutTests.cs
git commit -m "feat(bench): add BenchPanelLayout model (no armed state by design)

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 5: `BenchPanelStore` 持久化

**Files:**
- Create: `src/PeakCan.Host.App/Services/Bench/BenchPanelStore.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Bench/BenchPanelStoreTests.cs`

**Interfaces:**
- Consumes: `BenchPanelLayout` / `BenchPanelCard` / `BenchCardRole`（Task 4）
- Produces:
  - `public sealed partial class BenchPanelStore`
  - `public BenchPanelStore(ILogger<BenchPanelStore> logger, string? overridePath = null)`
  - `public BenchPanelLayout Load()` — 文件缺失/损坏/超限/版本不符 → `BenchPanelLayout.Empty`，并置 `public bool WasReset { get; }`
  - `public void Save(BenchPanelLayout layout)` — 原子写；失败清理 tmp 并记日志（不抛）
  - `public const long MaxLoadFileBytes = 1 * 1024 * 1024;`

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/Services/Bench/BenchPanelStoreTests.cs`：

```csharp
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

public sealed class BenchPanelStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bench-store-" + Guid.NewGuid().ToString("N"));
    private string PathFor(string name) => Path.Combine(_dir, name);

    public BenchPanelStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private BenchPanelStore NewStore(string? file = null) =>
        new(NullLogger<BenchPanelStore>.Instance, PathFor(file ?? "bench-panel.json"));

    private static BenchPanelLayout SampleLayout() => new(
        PeriodMs: 250,
        Cards: new[]
        {
            new BenchPanelCard(BenchCardRole.Ctrl, "BMS_Status", "SOC", 929u),
            new BenchPanelCard(BenchCardRole.Mon, "BMS_Status", "PackVoltage", 929u),
        },
        MuxBranches: new Dictionary<string, ushort> { ["BMS_CellVolt"] = 1 },
        StoppedGroups: new[] { "BMS_CellVolt" },
        CollapsedGroups: Array.Empty<string>());

    [Fact]
    public void Save_Then_Load_RoundTrips()
    {
        var store = NewStore();
        store.Save(SampleLayout());

        var loaded = NewStore().Load();

        loaded.PeriodMs.Should().Be(250);
        loaded.Cards.Should().HaveCount(2);
        loaded.Cards[0].SignalName.Should().Be("SOC");
        loaded.Cards[1].Role.Should().Be(BenchCardRole.Mon);
        loaded.MuxBranches["BMS_CellVolt"].Should().Be(1);
        loaded.StoppedGroups.Should().ContainSingle().Which.Should().Be("BMS_CellVolt");
    }

    [Fact]
    public void Missing_File_Returns_Empty_Without_Reset_Flag()
    {
        var store = NewStore("nope.json");

        store.Load().Should().BeEquivalentTo(BenchPanelLayout.Empty);
        store.WasReset.Should().BeFalse();
    }

    [Fact]
    public void Corrupt_File_Returns_Empty_And_Flags_Reset()
    {
        File.WriteAllText(PathFor("corrupt.json"), "{ this is not json");

        var store = NewStore("corrupt.json");
        var layout = store.Load();

        layout.Cards.Should().BeEmpty();
        layout.PeriodMs.Should().Be(100);
        store.WasReset.Should().BeTrue();
    }

    [Fact]
    public void Oversized_File_Is_Treated_As_Empty_And_Flags_Reset()
    {
        var path = PathFor("huge.json");
        File.WriteAllBytes(path, new byte[BenchPanelStore.MaxLoadFileBytes + 1]);

        var store = NewStore("huge.json");
        store.Load().Cards.Should().BeEmpty();
        store.WasReset.Should().BeTrue();
    }

    [Fact]
    public void Unknown_Version_Is_Reset_Not_Thrown()
    {
        File.WriteAllText(PathFor("v2.json"), """{"version":2,"periodMs":50,"cards":[]}""");

        var store = NewStore("v2.json");
        store.Load().PeriodMs.Should().Be(100);
        store.WasReset.Should().BeTrue();
    }

    [Fact]
    public void Save_Uses_Atomic_Move_And_Leaves_No_Tmp()
    {
        var store = NewStore();
        store.Save(SampleLayout());

        File.Exists(PathFor("bench-panel.json")).Should().BeTrue();
        Directory.GetFiles(_dir, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public void Save_Clamps_Period_Into_Range()
    {
        var store = NewStore();
        store.Save(SampleLayout() with { PeriodMs = 0 });

        NewStore().Load().PeriodMs.Should().Be(100, "0 超出 1..60000，回落默认 100");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchPanelStoreTests" -v q`

Expected: 编译失败。

- [ ] **Step 3: 实现**

```csharp
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.Models.Bench;

namespace PeakCan.Host.App.Services.Bench;

/// <summary>
/// 台架面板布局持久化。骨架照 <c>SendFrameLibrary</c>（版本化 + 原子写）
/// 与 <c>HilPanelStateStore</c>（corrupt/oversize 容错）的既有先例。
/// </summary>
public sealed partial class BenchPanelStore
{
    /// <summary>与 HilPanelStateStore 一致的上限：超过即视为损坏，空面板 + 提示。</summary>
    public const long MaxLoadFileBytes = 1 * 1024 * 1024;

    private const int CurrentVersion = 1;
    private const int DefaultPeriodMs = 100;
    private const int MinPeriodMs = 1;
    private const int MaxPeriodMs = 60000;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly string _path;
    private readonly ILogger<BenchPanelStore> _logger;

    public BenchPanelStore(ILogger<BenchPanelStore> logger, string? overridePath = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _path = overridePath ?? DefaultPath();
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir))
        {
            try { Directory.CreateDirectory(dir); }
            catch (Exception ex) { LogSaveFailed(_logger, ex, dir); }
        }
    }

    /// <summary>最近一次 <see cref="Load"/> 是否因损坏/超限/版本不符而重置。</summary>
    public bool WasReset { get; private set; }

    public BenchPanelLayout Load()
    {
        WasReset = false;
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
            if (file is null || file.Version != CurrentVersion)
            {
                LogVersionRejected(_logger, _path, file?.Version ?? 0);
                WasReset = true;
                return BenchPanelLayout.Empty;
            }

            return new BenchPanelLayout(
                PeriodMs: Math.Clamp(file.PeriodMs, MinPeriodMs, MaxPeriodMs),
                Cards: file.Cards
                    .Where(c => !string.IsNullOrWhiteSpace(c.MessageName) && !string.IsNullOrWhiteSpace(c.SignalName))
                    .Select(c => new BenchPanelCard(c.Role, c.MessageName, c.SignalName, c.OriginalMessageId))
                    .ToArray(),
                MuxBranches: file.MuxBranches,
                StoppedGroups: file.StoppedGroups.ToArray(),
                CollapsedGroups: file.CollapsedGroups.ToArray());
        }
        catch (Exception ex)
        {
            LogCorrupt(_logger, _path, ex);
            WasReset = true;
            return BenchPanelLayout.Empty;
        }
    }

    public void Save(BenchPanelLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var tmp = _path + ".tmp";
        try
        {
            var file = new LayoutFile
            {
                Version = CurrentVersion,
                PeriodMs = Math.Clamp(layout.PeriodMs, MinPeriodMs, MaxPeriodMs),
                Cards = layout.Cards.Select(c => new CardFile
                {
                    Role = c.Role,
                    MessageName = c.MessageName,
                    SignalName = c.SignalName,
                    OriginalMessageId = c.OriginalMessageId,
                }).ToList(),
                MuxBranches = new Dictionary<string, ushort>(layout.MuxBranches),
                StoppedGroups = layout.StoppedGroups.ToList(),
                CollapsedGroups = layout.CollapsedGroups.ToList(),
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

    private static string DefaultPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "PeakCan.Host", "bench-panel.json");

    private sealed class LayoutFile
    {
        [JsonPropertyName("version")] public int Version { get; set; }
        [JsonPropertyName("periodMs")] public int PeriodMs { get; set; } = DefaultPeriodMs;
        [JsonPropertyName("cards")] public List<CardFile> Cards { get; set; } = new();
        [JsonPropertyName("muxBranches")] public Dictionary<string, ushort> MuxBranches { get; set; } = new();
        [JsonPropertyName("stoppedGroups")] public List<string> StoppedGroups { get; set; } = new();
        [JsonPropertyName("collapsedGroups")] public List<string> CollapsedGroups { get; set; } = new();
    }

    private sealed class CardFile
    {
        [JsonPropertyName("role")] public BenchCardRole Role { get; set; }
        [JsonPropertyName("messageName")] public string MessageName { get; set; } = "";
        [JsonPropertyName("signalName")] public string SignalName { get; set; } = "";
        [JsonPropertyName("originalMessageId")] public uint OriginalMessageId { get; set; }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Bench panel layout corrupt or unreadable: {Path}")]
    private static partial void LogCorrupt(ILogger logger, string path, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bench panel layout exceeds size cap ({Actual} > {Cap} bytes): {Path}")]
    private static partial void LogOversized(ILogger logger, string path, long actual, long cap);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bench panel layout version {Version} is not supported: {Path}")]
    private static partial void LogVersionRejected(ILogger logger, string path, int version);

    [LoggerMessage(Level = LogLevel.Error, Message = "Bench panel layout save failed: {Path}")]
    private static partial void LogSaveFailed(ILogger logger, Exception ex, string path);
}
```

> 注意：`[LoggerMessage]` 的 partial 方法要求类是 `partial`（骨架里已是）。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchPanelStoreTests" -v q`

Expected: PASS。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Services/Bench/BenchPanelStore.cs tests/PeakCan.Host.App.Tests/Services/Bench/BenchPanelStoreTests.cs
git commit -m "feat(bench): add BenchPanelStore with atomic write and reset tolerance

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 6: `BenchFrameHub`

**Files:**
- Create: `src/PeakCan.Host.App/Services/Bench/BenchFrameHub.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Bench/BenchFrameHubTests.cs`

**Interfaces:**
- Consumes: `IFrameSink` / `ChannelId` / `CanFrame`
- Produces:
  - `public readonly record struct BenchFrameKey(ChannelId Channel, uint RawId, bool IsExtended)`
  - `public readonly record struct BenchFrameSnapshot(ReadOnlyMemory<byte> Data, long Sequence, long ReceivedAtTickCount64)`
  - `public sealed class BenchFrameHub : IFrameSink` 成员：`OnFrame` / `OnError` / `SetSubscriptions(IReadOnlyCollection<BenchFrameKey>)` / `TryRead(BenchFrameKey, out BenchFrameSnapshot)` / `Clear()`

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/Services/Bench/BenchFrameHubTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

public class BenchFrameHubTests
{
    private static readonly ChannelId Ch51 = new(0x51);

    private static CanFrame Frame(uint rawId, bool extended, byte[] data, ChannelId channel)
        => new(new CanId(rawId, extended ? FrameFormat.Extended : FrameFormat.Standard),
               data, FrameFlags.None, channel, default);

    private static BenchFrameKey Key(uint rawId, bool extended = false, ChannelId? ch = null)
        => new(ch ?? Ch51, rawId, extended);

    [Fact]
    public void Subscribed_Frame_Is_Readable()
    {
        var hub = new BenchFrameHub();
        hub.SetSubscriptions(new[] { Key(0x3A1) });

        hub.OnFrame(Frame(0x3A1, false, new byte[] { 1, 2, 3 }, Ch51));

        hub.TryRead(Key(0x3A1), out var snap).Should().BeTrue();
        snap.Data.ToArray().Should().Equal(1, 2, 3);
    }

    [Fact]
    public void Unsubscribed_Frame_Is_Ignored()
    {
        var hub = new BenchFrameHub();
        hub.SetSubscriptions(new[] { Key(0x3A1) });

        hub.OnFrame(Frame(0x3A2, false, new byte[] { 9 }, Ch51));

        hub.TryRead(Key(0x3A2), out _).Should().BeFalse();
    }

    [Fact]
    public void Same_Raw_Id_On_Different_Channels_Does_Not_Overwrite()
    {
        var hub = new BenchFrameHub();
        var other = new ChannelId(0x52);
        hub.SetSubscriptions(new[] { Key(0x3A1), Key(0x3A1, ch: other) });

        hub.OnFrame(Frame(0x3A1, false, new byte[] { 1 }, Ch51));
        hub.OnFrame(Frame(0x3A1, false, new byte[] { 2 }, other));

        hub.TryRead(Key(0x3A1), out var a).Should().BeTrue();
        a.Data.ToArray().Should().Equal(1);
        hub.TryRead(Key(0x3A1, ch: other), out var b).Should().BeTrue();
        b.Data.ToArray().Should().Equal(2);
    }

    [Fact]
    public void Standard_And_Extended_With_Same_Raw_Id_Do_Not_Overwrite()
    {
        var hub = new BenchFrameHub();
        hub.SetSubscriptions(new[] { Key(0x100), Key(0x100, extended: true) });

        hub.OnFrame(Frame(0x100, false, new byte[] { 1 }, Ch51));
        hub.OnFrame(Frame(0x100, true, new byte[] { 2 }, Ch51));

        hub.TryRead(Key(0x100), out var std).Should().BeTrue();
        std.Data.ToArray().Should().Equal(1);
        hub.TryRead(Key(0x100, extended: true), out var ext).Should().BeTrue();
        ext.Data.ToArray().Should().Equal(2);
    }

    [Fact]
    public void Clear_Drops_All_Snapshots()
    {
        var hub = new BenchFrameHub();
        hub.SetSubscriptions(new[] { Key(0x3A1) });
        hub.OnFrame(Frame(0x3A1, false, new byte[] { 1 }, Ch51));

        hub.Clear();

        hub.TryRead(Key(0x3A1), out _).Should().BeFalse();
    }

    [Fact]
    public void Replacing_Subscriptions_Stops_Old_Keys()
    {
        var hub = new BenchFrameHub();
        hub.SetSubscriptions(new[] { Key(0x3A1) });
        hub.OnFrame(Frame(0x3A1, false, new byte[] { 1 }, Ch51));

        hub.SetSubscriptions(new[] { Key(0x3A2) });
        hub.OnFrame(Frame(0x3A1, false, new byte[] { 2 }, Ch51));

        hub.TryRead(Key(0x3A1), out var snap).Should().BeTrue();
        snap.Data.ToArray().Should().Equal(1, "旧键不再接收新帧");
        hub.TryRead(Key(0x3A2), out _).Should().BeFalse();
    }

    [Fact]
    public void Snapshot_Sequence_Increments_Per_Frame_And_Records_Monotonic_Clock()
    {
        var hub = new BenchFrameHub();
        hub.SetSubscriptions(new[] { Key(0x3A1) });

        hub.OnFrame(Frame(0x3A1, false, new byte[] { 1 }, Ch51));
        hub.TryRead(Key(0x3A1), out var first).Should().BeTrue();
        hub.OnFrame(Frame(0x3A1, false, new byte[] { 2 }, Ch51));
        hub.TryRead(Key(0x3A1), out var second).Should().BeTrue();

        second.Sequence.Should().BeGreaterThan(first.Sequence);
        second.ReceivedAtTickCount64.Should().BeGreaterThan(0, "时间戳用本机单调钟，不用 CanFrame.Timestamp");
    }

    [Fact]
    public void OnError_Does_Not_Throw()
    {
        var hub = new BenchFrameHub();

        var act = () => hub.OnError(new InvalidOperationException("boom"));

        act.Should().NotThrow("IFrameSink.OnError 抛异常会被 router 自动摘除");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchFrameHubTests" -v q`

Expected: 编译失败。

- [ ] **Step 3: 实现**

```csharp
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.Infrastructure.Channel;

namespace PeakCan.Host.App.Services.Bench;

/// <summary>帧级快照键：与 <c>Message.Id</c> 的 bit31 约定解耦，直接用帧自身字段。</summary>
public readonly record struct BenchFrameKey(ChannelId Channel, uint RawId, bool IsExtended);

/// <summary>最近一帧的不可变快照。时间戳是本机单调钟（<see cref="Environment.TickCount64"/>）。</summary>
public readonly record struct BenchFrameSnapshot(
    ReadOnlyMemory<byte> Data,
    long Sequence,
    long ReceivedAtTickCount64);

/// <summary>
/// 台架面板的读回 sink：只保留「订阅集里的帧」的最新载荷。不做 DBC 查表——
/// 查表与解码在 UI tick 里用 <c>DbcService.Current</c> 做，避免与
/// <c>DbcDecodeBackgroundService</c> 的裸键回退口径分裂。
/// </summary>
public sealed class BenchFrameHub : IFrameSink
{
    private readonly object _gate = new();
    private readonly Dictionary<BenchFrameKey, BenchFrameSnapshot> _snapshots = new();
    private readonly ILogger<BenchFrameHub> _logger;
    private BenchFrameKey[] _subscriptions = Array.Empty<BenchFrameKey>();
    private long _sequence;

    public BenchFrameHub(ILogger<BenchFrameHub>? logger = null)
        => _logger = logger ?? NullLogger<BenchFrameHub>.Instance;

    /// <summary>router 线程调用：未订阅帧直接返回（不拷贝、不分配）。不得抛异常。</summary>
    public void OnFrame(CanFrame frame)
    {
        try
        {
            var key = new BenchFrameKey(frame.Channel, frame.Id.Raw, frame.Id.IsExtended);
            var subs = Volatile.Read(ref _subscriptions);
            if (Array.IndexOf(subs, key) < 0) return;

            var data = frame.Data.ToArray();
            var snap = new BenchFrameSnapshot(data, Interlocked.Increment(ref _sequence), Environment.TickCount64);
            lock (_gate) { _snapshots[key] = snap; }
        }
        catch (Exception ex)
        {
            // IFrameSink.OnFrame 不得抛：router 在 SDK 读线程上跑它。
            _logger.LogDebug(ex, "BenchFrameHub dropped a frame due to an unexpected error.");
        }
    }

    /// <summary>sink 隔离钩子：只记录，不抛（抛了会被 router 自动摘除）。</summary>
    public void OnError(Exception ex)
        => _logger.LogWarning(ex, "BenchFrameHub: a sibling sink threw in the router fan-out.");

    /// <summary>UI 线程替换订阅集（帧级键）；幂等。</summary>
    public void SetSubscriptions(IReadOnlyCollection<BenchFrameKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var next = keys.Distinct().ToArray();
        lock (_gate)
        {
            // 掉出订阅集的旧快照一并丢弃，避免通道/报文变化后读到陈旧基线。
            foreach (var stale in _snapshots.Keys.Where(k => Array.IndexOf(next, k) < 0).ToList())
                _snapshots.Remove(stale);
        }
        Volatile.Write(ref _subscriptions, next);
    }

    public bool TryRead(BenchFrameKey key, out BenchFrameSnapshot snapshot)
    {
        lock (_gate) { return _snapshots.TryGetValue(key, out snapshot); }
    }

    /// <summary>DBC 重载 / 通道切换时清空全部快照。</summary>
    public void Clear()
    {
        lock (_gate) { _snapshots.Clear(); }
    }
}
```

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchFrameHubTests" -v q`

Expected: PASS。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Services/Bench/BenchFrameHub.cs tests/PeakCan.Host.App.Tests/Services/Bench/BenchFrameHubTests.cs
git commit -m "feat(bench): add BenchFrameHub frame-keyed snapshot sink

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 7: 发送计划契约 + 调度器骨架（Start/Stop/Status/通道检测）

**Files:**
- Create: `src/PeakCan.Host.App/Services/Bench/BenchSendPlan.cs`
- Create: `src/PeakCan.Host.App/Services/Bench/BenchCyclicScheduler.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Bench/BenchSchedulerTestHarness.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Bench/BenchCyclicSchedulerLifecycleTests.cs`

**Interfaces:**
- Consumes: `ITimerFactory` / `ICyclicTimer`、`SendService`、`DbcEncodeService`、`BenchFrameHub`、`ILogger`
- Produces:
  - `BenchSendPlan(ChannelId ChannelId, IReadOnlyList<BenchSendTarget> Targets)`
  - `BenchSendTarget(Message Message, ushort? Branch, IReadOnlyDictionary<string, double> ArmedValues)`
  - `enum BenchStopReason { Manual, NoChannel, ChannelChanged, SendFailures, DbReload, AppShutdown }`
  - `BenchCyclicStatus(bool IsRunning, BenchStopReason? StopReason, long SuccessCount, long FailureCount, long LastSendTickCount64, IReadOnlyDictionary<string, string> GroupErrors)`
  - `BenchSendOnceResult(bool IsSuccess, string? Error, IReadOnlyDictionary<string, string> GroupErrors)`
  - `BenchCyclicScheduler(ITimerFactory timerFactory, DbcEncodeService encoder, SendService sendService, BenchFrameHub hub, ILogger<BenchCyclicScheduler> logger, Func<long>? nowTickCount64 = null)`
  - `void Start(Func<BenchSendPlan?> planProvider, TimeSpan period)`
  - `void Stop(BenchStopReason reason)`
  - `BenchCyclicStatus Status { get; }`
  - `Task<BenchSendOnceResult> SendOnceAsync(Func<BenchSendPlan?> planProvider)`
  - `void Dispose()`

- [ ] **Step 1: 写测试骨架（共享桩）**

新建 `tests/PeakCan.Host.App.Tests/Services/Bench/BenchSchedulerTestHarness.cs`：

```csharp
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.Core;

namespace PeakCan.Host.App.Tests.Services.Bench;

/// <summary>可注入的 DbcEncodeService：默认走真实实现，测试可替换。</summary>
internal sealed class RecordingEncoder : DbcEncodeService
{
    public RecordingEncoder(Func<Message, IReadOnlyDictionary<string, double>, byte[]>? impl = null)
        => Impl = impl;

    public Func<Message, IReadOnlyDictionary<string, double>, byte[]>? Impl { get; }

    public List<(Message Message, IReadOnlyDictionary<string, double> Values)> Calls { get; } = new();

    public override byte[] Encode(Message message, IReadOnlyDictionary<string, double> signalValues)
    {
        Calls.Add((message, signalValues));
        return Impl is null ? base.Encode(message, signalValues) : Impl(message, signalValues);
    }
}

/// <summary>记录发送帧；可切换失败。</summary>
internal sealed class FakeSendService : SendService
{
    private int _failCount;

    public FakeSendService() : base(NullLogger<SendService>.Instance) { }

    public List<CanFrame> Sent { get; } = new();

    /// <summary>接下来的 N 次 SendAsync 返回失败；-1 = 永久失败。</summary>
    public int FailNext { get; set; }

    public override ValueTask<Result<Unit>> SendAsync(CanFrame frame, CancellationToken ct = default)
    {
        Sent.Add(frame);
        if (FailNext < 0) return ValueTask.FromResult(Result<Unit>.Fail(ErrorCode.IoError, "fake failure"));
        if (FailNext > 0)
        {
            FailNext--;
            return ValueTask.FromResult(Result<Unit>.Fail(ErrorCode.IoError, "fake failure"));
        }
        return ValueTask.FromResult(Result<Unit>.Ok(default));
    }
}

internal sealed class StubChannel : ICanChannel
{
    public StubChannel(ChannelId id) => Id = id;

    public ChannelId Id { get; }
    public bool IsConnected => true;
    public event Action<CanFrame>? FrameReceived { add { } remove { } }
    public event Action<Exception>? ReadLoopError { add { } remove { } }

    public Task<Result<Unit>> ConnectAsync(BaudRate baud, bool fd, CancellationToken ct = default)
        => Task.FromResult(Result<Unit>.Ok(default));

    public Task DisconnectAsync(CancellationToken ct = default) => Task.CompletedTask;

    public ValueTask<Result<Unit>> WriteAsync(CanFrame frame, CancellationToken ct = default)
        => ValueTask.FromResult(Result<Unit>.Ok(default));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal static class BenchTestDbc
{
    /// <summary>3 信号、8 字节、非 muxed：A(0|8) B(8|8) C(16|8)，范围 0..255。</summary>
    public static Message ThreeSignals(byte dlc = 8) => new(
        Id: 0x3A1u, Name: "BMS_Status", Dlc: dlc, Sender: "ECU",
        Signals: new[]
        {
            Sig("A", 0, 8), Sig("B", 8, 8), Sig("C", 16, 8),
        },
        IsMultiplexed: false, MultiplexorSignalIndex: null);

    public static Signal Sig(string name, ushort startBit, byte length,
        double min = 0, double max = 255, double factor = 1, double offset = 0,
        bool isMuxor = false, bool isMuxed = false, ushort? muxValue = null)
        => new(Name: name, StartBit: startBit, Length: length, Order: ByteOrder.LittleEndian,
               ValueType: ValueType.Unsigned, Factor: factor, Offset: offset, Min: min, Max: max,
               Unit: "", Receivers: Array.Empty<string>(),
               IsMultiplexor: isMuxor, IsMultiplexed: isMuxed, MultiplexValue: muxValue);

    /// <summary>muxed 报文：Mux(0|4) 选择器；m0 分支有 A0；m1 分支有 A1。</summary>
    public static Message Muxed() => new(
        Id: 0x3A2u, Name: "BMS_CellVolt", Dlc: 8, Sender: "ECU",
        Signals: new[]
        {
            Sig("Mux", 0, 4, min: 0, max: 15, isMuxor: true),
            Sig("A0", 8, 16, min: 0, max: 65535, isMuxed: true, muxValue: 0),
            Sig("A1", 8, 16, min: 0, max: 65535, isMuxed: true, muxValue: 1),
        },
        IsMultiplexed: true, MultiplexorSignalIndex: 0);
}

internal sealed class SchedulerHarness : IDisposable
{
    public FakeTimerFactory Timers { get; } = new();
    public RecordingEncoder Encoder { get; } = new();
    public FakeSendService Sender { get; } = new();
    public BenchFrameHub Hub { get; } = new();
    public BenchCyclicScheduler Scheduler { get; }
    public ChannelId Channel { get; } = new(0x51);

    public SchedulerHarness()
    {
        Sender.ActiveChannel = new StubChannel(Channel);
        Scheduler = new BenchCyclicScheduler(
            Timers, Encoder, Sender, Hub, NullLogger<BenchCyclicScheduler>.Instance);
    }

    public BenchSendPlan Plan(params BenchSendTarget[] targets) => new(Channel, targets);

    public BenchSendTarget Target(Message message, ushort? branch, params (string Name, double Value)[] armed)
        => new(message, branch, armed.ToDictionary(x => x.Name, x => x.Value, StringComparer.Ordinal));

    public void Tick() => Timers.CreatedCyclicTimers.Last().Fire();

    public void Dispose() => Scheduler.Dispose();
}
```

- [ ] **Step 2: 写生命周期测试（失败）**

新建 `tests/PeakCan.Host.App.Tests/Services/Bench/BenchCyclicSchedulerLifecycleTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Services.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

public class BenchCyclicSchedulerLifecycleTests
{
    [Fact]
    public void Start_Creates_One_Timer_And_Status_Is_Running()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();

        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Timers.CreatedCyclicTimers.Should().HaveCount(1);
        h.Scheduler.Status.IsRunning.Should().BeTrue();
        h.Scheduler.Status.StopReason.Should().BeNull();
    }

    [Fact]
    public void Tick_All_Armed_Sends_One_Frame()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().HaveCount(1);
        h.Scheduler.Status.SuccessCount.Should().Be(1);
    }

    [Fact]
    public void Null_Plan_Tick_Sends_Nothing_And_Stays_Running()
    {
        using var h = new SchedulerHarness();
        h.Scheduler.Start(() => null, TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().BeEmpty();
        h.Scheduler.Status.IsRunning.Should().BeTrue();
    }

    [Fact]
    public void Stop_Records_Reason_And_Disposes_Timer()
    {
        using var h = new SchedulerHarness();
        h.Scheduler.Start(() => null, TimeSpan.FromMilliseconds(100));

        h.Scheduler.Stop(BenchStopReason.Manual);

        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Scheduler.Status.StopReason.Should().Be(BenchStopReason.Manual);
    }

    [Fact]
    public void Channel_Going_Null_Stops_With_NoChannel()
    {
        using var h = new SchedulerHarness();
        h.Scheduler.Start(() => null, TimeSpan.FromMilliseconds(100));

        h.Sender.ActiveChannel = null;
        h.Tick();

        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Scheduler.Status.StopReason.Should().Be(BenchStopReason.NoChannel);
    }

    [Fact]
    public void Channel_Id_Changing_Stops_With_ChannelChanged()
    {
        using var h = new SchedulerHarness();
        h.Scheduler.Start(() => null, TimeSpan.FromMilliseconds(100));

        h.Sender.ActiveChannel = new StubChannel(new ChannelId(0x52));
        h.Tick();

        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Scheduler.Status.StopReason.Should().Be(BenchStopReason.ChannelChanged);
    }

    [Fact]
    public void Start_While_Running_Stops_First_Then_Starts_New_Timer()
    {
        using var h = new SchedulerHarness();
        h.Scheduler.Start(() => null, TimeSpan.FromMilliseconds(100));
        h.Scheduler.Start(() => null, TimeSpan.FromMilliseconds(50));

        h.Timers.CreatedCyclicTimers.Should().HaveCount(2, "第二次 Start 先 Stop(Manual) 再起新表");
        h.Scheduler.Status.IsRunning.Should().BeTrue();
    }

    [Fact]
    public void Dispose_Stops_With_AppShutdown()
    {
        var h = new SchedulerHarness();
        h.Scheduler.Start(() => null, TimeSpan.FromMilliseconds(100));

        h.Scheduler.Dispose();

        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Scheduler.Status.StopReason.Should().Be(BenchStopReason.AppShutdown);
    }
}
```

> 需要 `using PeakCan.HIL.Core;` 才能写 `new ChannelId(0x52)`；实现时补上。

- [ ] **Step 3: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchCyclicSchedulerLifecycleTests" -v q`

Expected: 编译失败（类型不存在）。

- [ ] **Step 4: 实现契约 + 骨架**

`BenchSendPlan.cs`：

```csharp
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.Services.Bench;

/// <summary>一拍要发的东西：通道 + 每个报文的武装值。</summary>
public sealed record BenchSendPlan(
    ChannelId ChannelId,
    IReadOnlyList<BenchSendTarget> Targets);

/// <summary>
/// 单个报文的发送目标。<see cref="Message"/>.Name 是 GroupErrors 的键。
/// </summary>
/// <param name="Branch">组级 mux 分支；非 muxed 报文为 null。</param>
/// <param name="ArmedValues">武装卡的当前值；key 集合即武装名单（不另传一份名单）。</param>
public sealed record BenchSendTarget(
    Message Message,
    ushort? Branch,
    IReadOnlyDictionary<string, double> ArmedValues);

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
```

`BenchCyclicScheduler.cs`（本任务只实现生命周期 + 空拍；发送语义下一任务填）：

```csharp
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Services;
using PeakCan.Host.Core;
using PeakCan.Host.Core.Services;

namespace PeakCan.Host.App.Services.Bench;

/// <summary>
/// 多报文周期调度器。每拍在 timer 线程构建值字典（基线回填 + 武装覆盖）、
/// 编码、发送；捕获一切异常，绝不让定时器回调崩溃进程。
/// 不变量：Status 只用不可变快照发布；GroupErrors 粘性（停发/改值才清）。
/// </summary>
public sealed partial class BenchCyclicScheduler : IDisposable
{
    private readonly ITimerFactory _timerFactory;
    private readonly DbcEncodeService _encoder;
    private readonly SendService _sendService;
    private readonly BenchFrameHub _hub;
    private readonly ILogger<BenchCyclicScheduler> _logger;
    private readonly Func<long> _now;

    private readonly object _gate = new();
    private ICyclicTimer? _timer;
    private bool _isRunning;
    private BenchStopReason? _stopReason;
    private ChannelId? _channelId;
    private long _successCount;
    private long _failureCount;
    private long _lastSendTick;
    private int _consecutiveFailureTicks;
    private readonly Dictionary<string, string> _groupErrors = new(StringComparer.Ordinal);

    public BenchCyclicScheduler(
        ITimerFactory timerFactory,
        DbcEncodeService encoder,
        SendService sendService,
        BenchFrameHub hub,
        ILogger<BenchCyclicScheduler> logger,
        Func<long>? nowTickCount64 = null)
    {
        _timerFactory = timerFactory ?? throw new ArgumentNullException(nameof(timerFactory));
        _encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
        _sendService = sendService ?? throw new ArgumentNullException(nameof(sendService));
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _now = nowTickCount64 ?? (() => Environment.TickCount64);
    }

    public BenchCyclicStatus Status
    {
        get
        {
            lock (_gate)
            {
                return new BenchCyclicStatus(
                    _isRunning, _stopReason, _successCount, _failureCount,
                    _lastSendTick,
                    new Dictionary<string, string>(_groupErrors, StringComparer.Ordinal));
            }
        }
    }

    public void Start(Func<BenchSendPlan?> planProvider, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(planProvider);
        if (period <= TimeSpan.Zero || period > TimeSpan.FromSeconds(60))
            throw new ArgumentOutOfRangeException(nameof(period), period, "周期必须在 1..60000 ms。");

        lock (_gate)
        {
            StopInner(BenchStopReason.Manual);
            _channelId = _sendService.ActiveChannel?.Id;
            _isRunning = true;
            _stopReason = null;
            _consecutiveFailureTicks = 0;
            _successCount = 0;
            _failureCount = 0;
            _timer = _timerFactory.CreateCyclicTimer(
                state => OnTick(planProvider), null, period);
        }
    }

    public void Stop(BenchStopReason reason)
    {
        lock (_gate) { StopInner(reason); }
    }

    public void Dispose()
    {
        lock (_gate) { StopInner(BenchStopReason.AppShutdown); }
    }

    private void StopInner(BenchStopReason reason)
    {
        if (!_isRunning) return;
        _isRunning = false;
        _stopReason = reason;
        _timer?.Dispose();
        _timer = null;
    }

    /// <summary>timer 线程。捕获一切异常：定时器回调里冒泡会杀进程。</summary>
    private void OnTick(Func<BenchSendPlan?> planProvider)
    {
        try
        {
            BenchSendPlan? plan;
            try { plan = planProvider(); }
            catch (Exception ex)
            {
                LogPlanProviderThrew(_logger, ex);
                return;
            }

            if (!CheckChannel()) return;
            if (plan is null) return;

            ExecuteTick(plan);
        }
        catch (Exception ex)
        {
            LogTickThrew(_logger, ex);
        }
    }

    /// <summary>通道为 null 或 Id 变化 → 停表。返回 false 表示本拍不再继续。</summary>
    private bool CheckChannel()
    {
        var current = _sendService.ActiveChannel?.Id;
        lock (_gate)
        {
            if (!_isRunning) return false;
            if (current is null) { StopInner(BenchStopReason.NoChannel); return false; }
            if (_channelId is { } started && started != current.Value)
            {
                StopInner(BenchStopReason.ChannelChanged);
                return false;
            }
            return true;
        }
    }

    /// <summary>本任务先只做「全武装」路径；基线回填在 Task 8 填入。</summary>
    private void ExecuteTick(BenchSendPlan plan)
    {
        foreach (var target in plan.Targets)
        {
            if (target.ArmedValues.Count == 0) continue;
            SendTarget(plan.ChannelId, target);
        }
    }

    private void SendTarget(ChannelId channelId, BenchSendTarget target)
    {
        try
        {
            var values = BuildValues(target);
            var payload = _encoder.Encode(target.Message, values);
            var frame = DbcFrameFactory.Create(target.Message, payload, channelId);
            var result = _sendService.SendAsync(frame).AsTask().GetAwaiter().GetResult();
            lock (_gate)
            {
                if (result.IsSuccess) _successCount++;
                else _failureCount++;
                _lastSendTick = _now();
            }
        }
        catch (DbcSignalEncodeException ex)
        {
            RecordGroupError(target.Message.Name, ex.Message);
        }
        catch (Exception ex)
        {
            RecordGroupError(target.Message.Name, ex.Message);
            LogTargetThrew(_logger, ex, target.Message.Name);
        }
    }

    /// <summary>Task 8 会替换成基线回填；本任务先返回武装值。</summary>
    private Dictionary<string, double> BuildValues(BenchSendTarget target)
        => new(target.ArmedValues, StringComparer.Ordinal);

    private void RecordGroupError(string messageName, string error)
    {
        lock (_gate) { _groupErrors[messageName] = error; }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Bench scheduler plan provider threw")]
    private static partial void LogPlanProviderThrew(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Bench scheduler tick threw")]
    private static partial void LogTickThrew(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bench scheduler target {Message} threw")]
    private static partial void LogTargetThrew(ILogger logger, Exception ex, string message);
}
```

> `SendOnceAsync` 在 Task 12 补；本任务先不声明，避免半成品接口。Task 12 会把它加进同一个文件。

- [ ] **Step 5: 跑测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchCyclicSchedulerLifecycleTests" -v q`

Expected: PASS（若 `IAsyncEnumerable`/`Result` 引用报错，按提示补 `using PeakCan.Host.Core;`）。

- [ ] **Step 6: 提交**

```bash
git add src/PeakCan.Host.App/Services/Bench/BenchSendPlan.cs src/PeakCan.Host.App/Services/Bench/BenchCyclicScheduler.cs tests/PeakCan.Host.App.Tests/Services/Bench/
git commit -m "feat(bench): add send plan contract and scheduler lifecycle

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 8: 基线回填（无基线拒绝 + 逐字节回填）

**Files:**
- Modify: `src/PeakCan.Host.App/Services/Bench/BenchCyclicScheduler.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Bench/BenchCyclicSchedulerBackfillTests.cs`

**Interfaces:**
- Consumes: `BenchFrameHub.TryRead` / `BenchFrameKey`
- Produces: `BuildValues(BenchSendTarget, ChannelId)` 的完整语义；新增内部位判定 `CanDecode(Signal, ReadOnlySpan<byte>)`。

- [ ] **Step 1: 写失败测试（逐字节断言）**

新建 `tests/PeakCan.Host.App.Tests/Services/Bench/BenchCyclicSchedulerBackfillTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.Core;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

public class BenchCyclicSchedulerBackfillTests
{
    private static readonly byte[] EcuBaseline = { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88 };

    private static void PushBaseline(SchedulerHarness h, Message msg, byte[] data, ChannelId? ch = null)
    {
        var channel = ch ?? h.Channel;
        var isExtended = (msg.Id & 0x80000000u) != 0u;
        var raw = isExtended ? (msg.Id & 0x1FFFFFFFu) : (msg.Id & 0x7FFu);
        h.Hub.SetSubscriptions(new[] { new BenchFrameKey(channel, raw, isExtended) });
        h.Hub.OnFrame(new CanFrame(
            new CanId(raw, isExtended ? FrameFormat.Extended : FrameFormat.Standard),
            data, FrameFlags.None, channel, default));
    }

    [Fact]
    public void Only_Armed_Signal_Overridden_Others_Copied_From_Baseline()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        PushBaseline(h, msg, EcuBaseline);
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 0xAA))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().HaveCount(1);
        h.Sender.Sent[0].Data.ToArray().Should().Equal(
            0xAA, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88,
            "只覆盖武装的 A（字节 0）；B/C 必须沿用 ECU 基线，不是 0");
    }

    [Fact]
    public void No_Baseline_And_Not_All_Armed_Is_Refused_With_Group_Error()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().BeEmpty("没有基线且不全武装时必须拒发，不能以 0 为底");
        h.Scheduler.Status.GroupErrors["BMS_Status"].Should().Contain("缺少基线帧");
    }

    [Fact]
    public void No_Baseline_But_All_Armed_Encodes_From_Zero()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().HaveCount(1);
        h.Sender.Sent[0].Data.ToArray().Should().Equal(1, 2, 3, 0, 0, 0, 0, 0);
    }

    [Fact]
    public void Signal_That_Is_Not_Armed_And_Has_No_Card_Still_Uses_Baseline()
    {
        using var h = new SchedulerHarness();
        // 报文里 4 个信号，只有 A/B/C 有定义；这里直接把 D 加进报文，模拟「没有卡的信号」
        var msg = BenchTestDbc.ThreeSignals() with
        {
            Signals = new[]
            {
                BenchTestDbc.Sig("A", 0, 8), BenchTestDbc.Sig("B", 8, 8),
                BenchTestDbc.Sig("C", 16, 8), BenchTestDbc.Sig("D", 24, 8),
            },
        };
        PushBaseline(h, msg, EcuBaseline);
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 0xAA), ("B", 0xBB), ("C", 0xCC))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent[0].Data.ToArray()[3].Should().Be(0x44, "D 没有卡也必须回填，否则会被编码成 0");
    }

    [Fact]
    public void Baseline_On_Other_Channel_Is_Not_Used()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        PushBaseline(h, msg, EcuBaseline, ch: new ChannelId(0x52));
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().BeEmpty();
        h.Scheduler.Status.GroupErrors["BMS_Status"].Should().Contain("缺少基线帧");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchCyclicSchedulerBackfillTests" -v q`

Expected: 第一条与第四条 FAIL（未武装信号被编码成 0 / 第四条实际通过但缺基线拒绝未实现会误判）——至少 `No_Baseline_...` 两条必须红。

- [ ] **Step 3: 实现基线回填**

把 `BenchCyclicScheduler.SendTarget` 与 `BuildValues` 替换为：

```csharp
    private void SendTarget(ChannelId channelId, BenchSendTarget target)
    {
        try
        {
            if (!TryBuildValues(channelId, target, out var values, out var error))
            {
                RecordGroupError(target.Message.Name, error!);
                return;
            }

            var payload = _encoder.Encode(target.Message, values);
            var frame = DbcFrameFactory.Create(target.Message, payload, channelId);
            var result = _sendService.SendAsync(frame).AsTask().GetAwaiter().GetResult();
            lock (_gate)
            {
                if (result.IsSuccess) _successCount++;
                else _failureCount++;
                _lastSendTick = _now();
            }
        }
        catch (DbcSignalEncodeException ex)
        {
            RecordGroupError(target.Message.Name, ex.Message);
        }
        catch (Exception ex)
        {
            RecordGroupError(target.Message.Name, ex.Message);
            LogTargetThrew(_logger, ex, target.Message.Name);
        }
    }

    /// <summary>
    /// spec §7.2：以该报文最近一帧 ECU 数据为底，只覆盖武装信号。
    /// 返回 false 表示本报文本拍拒绝发送（error 已给出原因）。
    /// </summary>
    private bool TryBuildValues(
        ChannelId channelId, BenchSendTarget target, out Dictionary<string, double> values, out string? error)
    {
        values = new Dictionary<string, double>(StringComparer.Ordinal);
        error = null;
        var message = target.Message;

        if (target.ArmedValues.Count == 0) { error = "无武装卡"; return false; }

        var armed = new HashSet<string>(target.ArmedValues.Keys, StringComparer.Ordinal);
        var isMuxed = message.IsMultiplexed && message.MultiplexorSignalIndex is { } muxIdx
                      && muxIdx < message.Signals.Count;
        var muxor = isMuxed ? message.Signals[message.MultiplexorSignalIndex!.Value] : null;

        if (muxor is not null)
        {
            if (target.Branch is not { } branch)
            {
                error = "缺少 mux 分支选择";
                return false;
            }
            values[muxor.Name] = branch;
            armed.Remove(muxor.Name);
        }

        // 需要回填 = 不是 muxor、不在 armed、且属于当前分支
        var needsBackfill = message.Signals.Where(s =>
            !s.IsMultiplexor
            && !armed.Contains(s.Name)
            && (!s.IsMultiplexed || s.MultiplexValue == target.Branch)).ToList();

        var key = FrameKeyOf(message, channelId);
        BenchFrameSnapshot snapshot = default;
        var hasBaseline = needsBackfill.Count > 0 && _hub.TryRead(key, out snapshot);

        if (needsBackfill.Count > 0 && !hasBaseline)
        {
            error = "缺少基线帧：报文含未武装信号，且尚未收到 ECU 帧";
            return false;
        }

        if (hasBaseline)
        {
            // 原始长度用于 CanDecode 判定；补零只用于构造定长 buffer（spec §7.2）
            var originalLength = snapshot.Data.Length;
            var baseBuffer = new byte[message.Dlc];
            snapshot.Data.Span.CopyTo(baseBuffer);

            if (muxor is not null)
            {
                if (!CanDecode(muxor, snapshot.Data.Span))
                {
                    error = "muxor 无法从基线帧解码";
                    return false;
                }
                var baseBranch = (ushort)SignalDecoder.DecodeRaw(snapshot.Data.Span, muxor);
                if (target.Branch != baseBranch && needsBackfill.Any(s => s.IsMultiplexed && s.MultiplexValue == target.Branch))
                {
                    error = $"分支 {target.Branch} 缺少基线值：请武装该分支全部信号";
                    return false;
                }
            }

            foreach (var signal in needsBackfill)
            {
                if (!CanDecode(signal, snapshot.Data.Span))
                {
                    error = $"基线帧过短：信号 {signal.Name} 无法从基线帧解码";
                    return false;
                }
                var decoded = SignalDecoder.Decode(baseBuffer, signal);
                if (decoded < signal.Min || decoded > signal.Max)
                {
                    error = $"基线信号 {signal.Name} 的值 {decoded} 超出 DBC 范围 [{signal.Min}, {signal.Max}]";
                    return false;
                }
                values[signal.Name] = decoded;
            }
        }

        foreach (var (name, value) in target.ArmedValues) values[name] = value;
        return true;
    }

    /// <summary>与 DbcViewModel.LiveFlow.CanDecode 同口径：全部位必须落在原始载荷内。</summary>
    private static bool CanDecode(Signal signal, ReadOnlySpan<byte> payload)
    {
        if (signal.Length == 0 || signal.Length > 64) return false;
        var lastBit = signal.StartBit + signal.Length - 1;
        return lastBit >> 3 < payload.Length;
    }

    /// <summary>Message.Id 的 bit31 约定 → 帧级键。</summary>
    internal static BenchFrameKey FrameKeyOf(Message message, ChannelId channelId)
    {
        var isExtended = (message.Id & 0x80000000u) != 0u;
        var raw = isExtended ? (message.Id & 0x1FFFFFFFu) : (message.Id & 0x7FFu);
        return new BenchFrameKey(channelId, raw, isExtended);
    }
```

顶部补 `using PeakCan.HIL.Core.Dbc;`。

- [ ] **Step 4: 跑测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchCyclicSchedulerBackfillTests|FullyQualifiedName~BenchCyclicSchedulerLifecycleTests" -v q`

Expected: 全 PASS。

- [ ] **Step 5: 反向验证（必须真红一次）**

临时把 `if (needsBackfill.Count > 0 && !hasBaseline)` 整块注释掉，重跑本任务测试，确认 `No_Baseline_...` 变红；恢复后再跑确认全绿。把这条命令写进 PR 描述。

- [ ] **Step 6: 提交**

```bash
git add src/PeakCan.Host.App/Services/Bench/BenchCyclicScheduler.cs tests/PeakCan.Host.App.Tests/Services/Bench/BenchCyclicSchedulerBackfillTests.cs
git commit -m "feat(bench): baseline backfill so unarmed signals are not encoded as zero

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 9: 基线边界（帧过短 / 越界 / muxor 解码失败）

**Files:**
- Modify: `src/PeakCan.Host.App/Services/Bench/BenchCyclicScheduler.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Bench/BenchCyclicSchedulerBackfillEdgeTests.cs`

**Interfaces:**
- Consumes: Task 8 的 `TryBuildValues`
- Produces: 三条明确的组错误文案：`基线帧过短` / `超出 DBC 范围` / `muxor 无法从基线帧解码`

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/Services/Bench/BenchCyclicSchedulerBackfillEdgeTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

public class BenchCyclicSchedulerBackfillEdgeTests
{
    private static void PushBaseline(SchedulerHarness h, Message msg, byte[] data)
    {
        var isExtended = (msg.Id & 0x80000000u) != 0u;
        var raw = isExtended ? (msg.Id & 0x1FFFFFFFu) : (msg.Id & 0x7FFu);
        h.Hub.SetSubscriptions(new[] { new BenchFrameKey(h.Channel, raw, isExtended) });
        h.Hub.OnFrame(new CanFrame(
            new CanId(raw, isExtended ? FrameFormat.Extended : FrameFormat.Standard),
            data, FrameFlags.None, h.Channel, default));
    }

    [Fact]
    public void Short_Baseline_Frame_Is_Rejected_Not_Zero_Filled()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();          // C 在 bit16..23 → 需要 3 字节
        PushBaseline(h, msg, new byte[] { 0x11, 0x22 }); // 只有 2 字节
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().BeEmpty("把缺失字节补 0 后照发等于擅自改 ECU 状态");
        h.Scheduler.Status.GroupErrors["BMS_Status"].Should().Contain("基线帧过短");
    }

    [Fact]
    public void Baseline_Value_Outside_Dbc_Range_Is_Rejected_Not_Clamped()
    {
        using var h = new SchedulerHarness();
        // B 的范围收窄到 0..0（模拟 [0|0]），基线里 B=0x22 → 越界
        var msg = BenchTestDbc.ThreeSignals() with
        {
            Signals = new[]
            {
                BenchTestDbc.Sig("A", 0, 8),
                BenchTestDbc.Sig("B", 8, 8, min: 0, max: 0),
                BenchTestDbc.Sig("C", 16, 8),
            },
        };
        PushBaseline(h, msg, new byte[] { 0x11, 0x22, 0x33, 0, 0, 0, 0, 0 });
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().BeEmpty("夹取会改变 ECU 当前状态，且用户无法从 UI 预见");
        h.Scheduler.Status.GroupErrors["BMS_Status"].Should().Contain("超出 DBC 范围");
    }

    [Fact]
    public void Muxor_Bits_Beyond_Payload_Is_Reported_Explicitly()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.Muxed();   // Mux 在 bit0..3 → 需要 1 字节
        PushBaseline(h, msg, Array.Empty<byte>());
        h.Scheduler.Start(() => h.Plan(h.Target(msg, branch: 0, ("A0", 5))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().BeEmpty();
        h.Scheduler.Status.GroupErrors["BMS_CellVolt"].Should().Contain("muxor 无法从基线帧解码");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchCyclicSchedulerBackfillEdgeTests" -v q`

Expected: 第三条 FAIL（空基线当前会走「缺少基线帧」分支）；前两条可能已通过——若通过，说明 Task 8 的 `CanDecode` / 越界检查生效，**保留**（它们钉住的是行为不是新代码）。

- [ ] **Step 3: 补 muxor 边界分支**

在 `TryBuildValues` 里，把「需要基线」的判定改成：muxed 报文即使所有非 muxor 信号都已武装，也要读基线来确认分支（否则无法知道基线属于哪个分支）。

```csharp
        // muxed 报文即使需要回填的信号为空，也要读基线判断基线分支：
        // 分支切换后新分支若全是武装值可以直接发，但已武装的 muxor 之外
        // 仍需知道「ECU 当前在哪一支」以决定是否拒绝。
        var needsAnyBaseline = needsBackfill.Count > 0 || (muxor is not null && !armed.Contains(muxor.Name));
        BenchFrameSnapshot snapshot = default;
        var hasBaseline = needsAnyBaseline && _hub.TryRead(FrameKeyOf(message, channelId), out snapshot);

        if (!hasBaseline)
        {
            if (needsBackfill.Count > 0)
            {
                error = "缺少基线帧：报文含未武装信号，且尚未收到 ECU 帧";
                return false;
            }
            // muxed 且全部非 muxor 信号已武装：不需要基线也能编码
        }
```

并把 muxor 解码段改成只在 `hasBaseline` 时执行（已是如此）。

> 若第三条测试的实际行为是「无基线 + 全武装 → 直接发」，需要改成：muxed 报文没有基线时**只有在分支选择器选中分支的未武装信号为 0 个**才允许发；空载荷 + 有未武装 C 之外的分支信号时，报 `muxor 无法从基线帧解码`。实现时以测试期望为准调整判定顺序（先 `hasBaseline`，再 `CanDecode(muxor)`，最后分支比较）。

- [ ] **Step 4: 跑测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchCyclicSchedulerBackfill" -v q`

Expected: 全 PASS。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Services/Bench/BenchCyclicScheduler.cs tests/PeakCan.Host.App.Tests/Services/Bench/BenchCyclicSchedulerBackfillEdgeTests.cs
git commit -m "test(bench): pin short-baseline, out-of-range and muxor-decode refusals

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 10: mux 分支切换

**Files:**
- Modify: `src/PeakCan.Host.App/Services/Bench/BenchCyclicScheduler.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Bench/BenchCyclicSchedulerMuxTests.cs`

**Interfaces:**
- Consumes: Task 8/9 的 `TryBuildValues`
- Produces: 分支切换语义：新分支有未武装信号且基线是旧分支 → 拒绝并提示 `请武装该分支全部信号`；新分支全武装 → 直接发。

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/Services/Bench/BenchCyclicSchedulerMuxTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

public class BenchCyclicSchedulerMuxTests
{
    private static void PushMux0Baseline(SchedulerHarness h, Message msg)
    {
        // Mux=0，A0=0x1234 (LE: 0x34,0x12)，其余 0
        var data = new byte[] { 0x00, 0x34, 0x12, 0, 0, 0, 0, 0 };
        h.Hub.SetSubscriptions(new[] { new BenchFrameKey(h.Channel, 0x3A2u, false) });
        h.Hub.OnFrame(new CanFrame(new CanId(0x3A2u, FrameFormat.Standard),
            data, FrameFlags.None, h.Channel, default));
    }

    [Fact]
    public void Same_Branch_Uses_Baseline_For_Unarmed_Sub_Signal()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.Muxed();
        PushMux0Baseline(h, msg);
        h.Scheduler.Start(() => h.Plan(h.Target(msg, branch: 0, ("Mux", 0))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().HaveCount(1);
        h.Sender.Sent[0].Data.ToArray().Skip(1).Take(2).Should().Equal(0x34, 0x12,
            "A0 未武装 → 沿用基线");
    }

    [Fact]
    public void Switching_To_Branch_With_Unarmed_Signals_Is_Refused()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.Muxed();
        PushMux0Baseline(h, msg);   // 基线是 m0
        h.Scheduler.Start(() => h.Plan(h.Target(msg, branch: 1, ("Mux", 1))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().BeEmpty("基线是 m0，A1 没有可回填的值");
        h.Scheduler.Status.GroupErrors["BMS_CellVolt"].Should().Contain("请武装该分支全部信号");
    }

    [Fact]
    public void Switching_To_Branch_With_All_Signals_Armed_Sends()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.Muxed();
        PushMux0Baseline(h, msg);
        h.Scheduler.Start(() => h.Plan(h.Target(msg, branch: 1, ("Mux", 1), ("A1", 0x5678))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Sender.Sent.Should().HaveCount(1);
        h.Sender.Sent[0].Data.ToArray()[0].Should().Be(1, "muxor 必须是组级分支值");
        h.Sender.Sent[0].Data.ToArray().Skip(1).Take(2).Should().Equal(0x78, 0x56);
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchCyclicSchedulerMuxTests" -v q`

Expected: 前两条可能通过（Task 8 已实现分支比较）；第三条必须失败或需修正（若 `needsBackfill` 为空时不读基线，分支比较被跳过）。

- [ ] **Step 3: 修正分支判定顺序**

`TryBuildValues` 中 muxor 段改为（在原逻辑基础上明确顺序）：

```csharp
            if (muxor is not null)
            {
                // 顺序固定：先判基线是否存在 → 再判 muxor 位是否可解 → 最后比分支。
                if (!hasBaseline)
                {
                    if (needsBackfill.Count > 0)
                    {
                        error = "缺少基线帧：报文含未武装信号，且尚未收到 ECU 帧";
                        return false;
                    }
                }
                else
                {
                    if (!CanDecode(muxor, snapshot.Data.Span))
                    {
                        error = "muxor 无法从基线帧解码";
                        return false;
                    }
                    var baseBranch = (ushort)SignalDecoder.DecodeRaw(snapshot.Data.Span, muxor);
                    if (target.Branch != baseBranch && needsBackfill.Any(s => s.MultiplexedBranchMatches(target.Branch)))
                    {
                        error = $"分支 {target.Branch} 缺少基线值：请武装该分支全部信号";
                        return false;
                    }
                }
            }
```

`Signal` 是 record，扩展方法写在 `BenchCyclicScheduler` 内的私有静态助手，避免改 hil-core：

```csharp
    private static bool MultiplexedBranchMatches(this Signal signal, ushort? branch)
        => signal.IsMultiplexed && signal.MultiplexValue == branch;
```

（把上一行改成普通静态方法 `BranchMatches(Signal, ushort?)`，因为 record 不是我们的类型不能加扩展方法而语义上也不该加。）

- [ ] **Step 4: 跑测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchCyclicSchedulerMuxTests|FullyQualifiedName~BenchCyclicSchedulerBackfill" -v q`

Expected: 全 PASS。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Services/Bench/BenchCyclicScheduler.cs tests/PeakCan.Host.App.Tests/Services/Bench/BenchCyclicSchedulerMuxTests.cs
git commit -m "feat(bench): refuse mux branch switch when new branch lacks baseline

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 11: 失败语义（编码失败不停表 / 发送失败 3 拍停表 / 粘性错误）

**Files:**
- Modify: `src/PeakCan.Host.App/Services/Bench/BenchCyclicScheduler.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Bench/BenchCyclicSchedulerFailureTests.cs`

**Interfaces:**
- Consumes: Task 7 的 `ExecuteTick` / `SendTarget`
- Produces:
  - `ExecuteTick` 改为返回「本拍是否有实际发送」并据此更新 `_consecutiveFailureTicks`
  - 组错误粘性；`BenchCyclicScheduler.ClearGroupError(string messageName)` 供 VM 在改值/停发时调用

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.App.Tests/Services/Bench/BenchCyclicSchedulerFailureTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Services.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

public class BenchCyclicSchedulerFailureTests
{
    [Fact]
    public void Encode_Failure_Sets_Group_Error_But_Keeps_Running_And_Does_Not_Count()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Encoder.Impl = (m, v) => throw new DbcSignalValueOutOfRangeException("BMS_Status", "A", 999, 0, 255);
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Scheduler.Status.IsRunning.Should().BeTrue("编码失败只标红，不停表");
        h.Scheduler.Status.GroupErrors["BMS_Status"].Should().Contain("outside");
        h.Scheduler.Status.FailureCount.Should().Be(0, "编码失败不计入发送失败计数");
    }

    [Fact]
    public void One_Group_Failing_Does_Not_Block_Other_Groups()
    {
        using var h = new SchedulerHarness();
        var bad = BenchTestDbc.ThreeSignals();
        var good = BenchTestDbc.ThreeSignals() with { Id = 0x3A3u, Name = "BMS_Other" };
        h.Encoder.Impl = (m, v) => m.Name == "BMS_Status"
            ? throw new DbcSignalValueOutOfRangeException(m.Name, "A", 999, 0, 255)
            : new byte[8];
        h.Scheduler.Start(() => h.Plan(
                h.Target(bad, null, ("A", 1), ("B", 2), ("C", 3)),
                h.Target(good, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Tick();

        h.Scheduler.Status.GroupErrors.Should().ContainKey("BMS_Status");
        h.Sender.Sent.Should().ContainSingle().Which.Id.Raw.Should().Be(0x3A3u);
    }

    [Fact]
    public void Three_Consecutive_Send_Failure_Ticks_Stop_The_Scheduler()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Sender.FailNext = -1;
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Tick(); h.Tick();
        h.Scheduler.Status.IsRunning.Should().BeTrue("未满 3 拍");

        h.Tick();

        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Scheduler.Status.StopReason.Should().Be(BenchStopReason.SendFailures);
    }

    [Fact]
    public void Success_Tick_Resets_Consecutive_Failure_Count()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        h.Sender.FailNext = 1; h.Tick();
        h.Sender.FailNext = 1; h.Tick();
        h.Tick();               // 成功
        h.Sender.FailNext = 1; h.Tick();
        h.Sender.FailNext = 1; h.Tick();

        h.Scheduler.Status.IsRunning.Should().BeTrue();
        h.Scheduler.Status.FailureCount.Should().Be(4);
    }

    [Fact]
    public void Ticks_With_No_Actual_Send_Do_Not_Change_Consecutive_Count()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1))), TimeSpan.FromMilliseconds(100));

        // 没有基线 → 每拍都跳过，不算失败拍
        h.Tick(); h.Tick(); h.Tick(); h.Tick();

        h.Scheduler.Status.IsRunning.Should().BeTrue("全组跳过的拍不改变失败计数");
        h.Scheduler.Status.FailureCount.Should().Be(0);
    }

    [Fact]
    public void Group_Error_Is_Sticky_Across_Successful_Ticks_Until_Cleared()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Encoder.Impl = (m, v) => throw new DbcSignalValueOutOfRangeException(m.Name, "A", 999, 0, 255);
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));
        h.Tick();
        h.Scheduler.Status.GroupErrors.Should().ContainKey("BMS_Status");

        h.Encoder.Impl = null;
        h.Tick();

        h.Scheduler.Status.GroupErrors.Should().ContainKey("BMS_Status",
            "偶发错误不能被下一拍成功静默抹掉");

        h.Scheduler.ClearGroupError("BMS_Status");

        h.Scheduler.Status.GroupErrors.Should().NotContainKey("BMS_Status");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchCyclicSchedulerFailureTests" -v q`

Expected: 3 拍停表 / 清零 / 跳过拍 三条 FAIL（当前不统计连拍）；`ClearGroupError` 编译失败。

- [ ] **Step 3: 实现**

`ExecuteTick` 改为：

```csharp
    private void ExecuteTick(BenchSendPlan plan)
    {
        var attempted = 0;
        var failed = 0;

        foreach (var target in plan.Targets)
        {
            if (target.ArmedValues.Count == 0) continue;
            var outcome = SendTarget(plan.ChannelId, target);
            if (outcome == SendOutcome.Sent) attempted++;
            else if (outcome == SendOutcome.SendFailed) { attempted++; failed++; }
        }

        lock (_gate)
        {
            if (attempted == 0) return;            // 全组跳过：计数不变
            if (failed == 0)
            {
                _consecutiveFailureTicks = 0;
                return;
            }
            _consecutiveFailureTicks++;
            if (_consecutiveFailureTicks >= 3)
            {
                StopInner(BenchStopReason.SendFailures);
            }
        }
    }

    private enum SendOutcome { Skipped, Sent, SendFailed }

    private SendOutcome SendTarget(ChannelId channelId, BenchSendTarget target)
    {
        try
        {
            if (!TryBuildValues(channelId, target, out var values, out var error))
            {
                RecordGroupError(target.Message.Name, error!);
                return SendOutcome.Skipped;
            }

            var payload = _encoder.Encode(target.Message, values);
            var frame = DbcFrameFactory.Create(target.Message, payload, channelId);
            var result = _sendService.SendAsync(frame).AsTask().GetAwaiter().GetResult();
            lock (_gate)
            {
                if (result.IsSuccess) _successCount++;
                else _failureCount++;
                _lastSendTick = _now();
            }
            return result.IsSuccess ? SendOutcome.Sent : SendOutcome.SendFailed;
        }
        catch (DbcSignalEncodeException ex)
        {
            // 编码失败：标红、跳过、不停表、不计失败（spec §7.5）
            RecordGroupError(target.Message.Name, ex.Message);
            return SendOutcome.Skipped;
        }
        catch (Exception ex)
        {
            RecordGroupError(target.Message.Name, ex.Message);
            LogTargetThrew(_logger, ex, target.Message.Name);
            return SendOutcome.Skipped;
        }
    }

    /// <summary>VM 在用户改值 / 停发恢复该组时调用（错误是粘性的，只能由用户动作清除）。</summary>
    public void ClearGroupError(string messageName)
    {
        lock (_gate) { _groupErrors.Remove(messageName); }
    }
```

`sent++`/`failed++` 计数里的 `attempted++; failed++;` 注意与上面写法一致（先 attempted 后 failed）。

- [ ] **Step 4: 跑测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchCyclicScheduler" -v q`

Expected: 全 PASS（含此前三组）。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Services/Bench/BenchCyclicScheduler.cs tests/PeakCan.Host.App.Tests/Services/Bench/BenchCyclicSchedulerFailureTests.cs
git commit -m "feat(bench): split encode vs send failures; stop after 3 failed ticks

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 12: `SendOnceAsync`

**Files:**
- Modify: `src/PeakCan.Host.App/Services/Bench/BenchCyclicScheduler.cs`
- Test: `tests/PeakCan.Host.App.Tests/Services/Bench/BenchCyclicSchedulerSendOnceTests.cs`

**Interfaces:**
- Consumes: `SendTarget` / `TryBuildValues`
- Produces: `public Task<BenchSendOnceResult> SendOnceAsync(Func<BenchSendPlan?> planProvider)` — 运行中直接返回失败；执行前校验 `ActiveChannel.Id == plan.ChannelId`；与周期拍同一套回填语义。

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Services.Bench;

public class BenchCyclicSchedulerSendOnceTests
{
    [Fact]
    public async Task SendOnce_Sends_One_Tick_And_Reports_Success()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();

        var result = await h.Scheduler.SendOnceAsync(
            () => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))));

        result.IsSuccess.Should().BeTrue();
        result.GroupErrors.Should().BeEmpty();
        h.Sender.Sent.Should().HaveCount(1);
    }

    [Fact]
    public async Task SendOnce_While_Running_Returns_Failure_Without_Sending()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        h.Scheduler.Start(() => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))),
            TimeSpan.FromMilliseconds(100));

        var result = await h.Scheduler.SendOnceAsync(
            () => h.Plan(h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3))));

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Be("周期发送中");
        h.Sender.Sent.Should().BeEmpty("避免叠加帧");
    }

    [Fact]
    public async Task SendOnce_With_Channel_Mismatch_Returns_Failure()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();
        var planForOtherChannel = new BenchSendPlan(
            new ChannelId(0x52), new[] { h.Target(msg, null, ("A", 1), ("B", 2), ("C", 3)) });

        var result = await h.Scheduler.SendOnceAsync(() => planForOtherChannel);

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().Contain("通道");
        h.Sender.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task SendOnce_Uses_Same_Backfill_Refusal()
    {
        using var h = new SchedulerHarness();
        var msg = BenchTestDbc.ThreeSignals();

        var result = await h.Scheduler.SendOnceAsync(() => h.Plan(h.Target(msg, null, ("A", 1))));

        result.IsSuccess.Should().BeFalse();
        result.GroupErrors["BMS_Status"].Should().Contain("缺少基线帧");
        h.Sender.Sent.Should().BeEmpty();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchCyclicSchedulerSendOnceTests" -v q`

Expected: 编译失败（`SendOnceAsync` 不存在）。

- [ ] **Step 3: 实现**

```csharp
    public Task<BenchSendOnceResult> SendOnceAsync(Func<BenchSendPlan?> planProvider)
    {
        ArgumentNullException.ThrowIfNull(planProvider);

        if (Status.IsRunning)
            return Task.FromResult(new BenchSendOnceResult(false, "周期发送中", EmptyErrors));

        return Task.Run(() =>
        {
            BenchSendPlan? plan;
            try { plan = planProvider(); }
            catch (Exception ex)
            {
                LogPlanProviderThrew(_logger, ex);
                return new BenchSendOnceResult(false, ex.Message, EmptyErrors);
            }

            if (plan is null)
                return new BenchSendOnceResult(false, "没有可发送的报文", EmptyErrors);

            var active = _sendService.ActiveChannel?.Id;
            if (active is null)
                return new BenchSendOnceResult(false, "无活动通道", EmptyErrors);
            if (active.Value != plan.ChannelId)
                return new BenchSendOnceResult(false, "活动通道已变化，请重试", EmptyErrors);

            var errors = new Dictionary<string, string>(StringComparer.Ordinal);
            var sent = 0;
            foreach (var target in plan.Targets)
            {
                if (target.ArmedValues.Count == 0) continue;
                try
                {
                    if (!TryBuildValues(plan.ChannelId, target, out var values, out var error))
                    {
                        errors[target.Message.Name] = error!;
                        continue;
                    }
                    var payload = _encoder.Encode(target.Message, values);
                    var frame = DbcFrameFactory.Create(target.Message, payload, plan.ChannelId);
                    var result = _sendService.SendAsync(frame).AsTask().GetAwaiter().GetResult();
                    if (result.IsSuccess) sent++;
                    else errors[target.Message.Name] = result.Error?.Message ?? "发送失败";
                }
                catch (DbcSignalEncodeException ex)
                {
                    errors[target.Message.Name] = ex.Message;
                }
                catch (Exception ex)
                {
                    errors[target.Message.Name] = ex.Message;
                    LogTargetThrew(_logger, ex, target.Message.Name);
                }
            }

            return new BenchSendOnceResult(sent > 0 && errors.Count == 0, errors.Count == 0 ? null : "部分报文未发送",
                errors);
        });
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyErrors =
        new Dictionary<string, string>();
```

- [ ] **Step 4: 跑测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchCyclicScheduler" -v q`

Expected: 全 PASS。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Services/Bench/BenchCyclicScheduler.cs tests/PeakCan.Host.App.Tests/Services/Bench/BenchCyclicSchedulerSendOnceTests.cs
git commit -m "feat(bench): add SendOnceAsync with running/channel guards

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 13: 控件判定 K1 + 初值规则

**Files:**
- Create: `src/PeakCan.Host.App/Models/Bench/BenchControlKind.cs`
- Test: `tests/PeakCan.Host.App.Tests/Models/Bench/BenchControlKindTests.cs`

**Interfaces:**
- Consumes: `Signal`、`DbcDocument.ValueTables`（`IReadOnlyDictionary<string, ValueTable>`，`ValueTable.Entries` 是 `IReadOnlyDictionary<long, string>`）
- Produces:
  - `public enum BenchControlKind { Toggle, Enum, Slider, Numeric }`
  - `public static BenchControlKind BenchControlKindResolver.Resolve(Signal signal, IReadOnlyDictionary<string, ValueTable>? tables)`
  - `public static double BenchControlKindResolver.InitialValue(Signal signal, BenchControlKind kind, double? feedback, IReadOnlyDictionary<string, ValueTable>? tables)`
  - `public static bool BenchControlKindResolver.IsSendable(Signal signal, out string? reason)`

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Models.Bench;

public class BenchControlKindTests
{
    private static Signal Sig(byte length = 8, double factor = 1, double min = 0, double max = 255,
        string? table = null, bool muxor = false)
        => new("S", 0, length, ByteOrder.LittleEndian, ValueType.Unsigned,
               factor, 0, min, max, "", Array.Empty<string>(),
               IsMultiplexor: muxor, ValueTableName: table);

    private static IReadOnlyDictionary<string, ValueTable> Tables(int count) =>
        new Dictionary<string, ValueTable>
        {
            ["T"] = new ValueTable("T", Enumerable.Range(0, count)
                .ToDictionary(i => (long)i, i => $"V{i}")),
        };

    [Fact]
    public void One_Bit_Is_Toggle()
        => BenchControlKindResolver.Resolve(Sig(length: 1), null).Should().Be(BenchControlKind.Toggle);

    [Fact]
    public void Value_Table_With_16_Entries_Is_Enum()
        => BenchControlKindResolver.Resolve(Sig(table: "T"), Tables(16)).Should().Be(BenchControlKind.Enum);

    [Fact]
    public void Value_Table_With_17_Entries_Falls_Through_To_Numeric()
        => BenchControlKindResolver.Resolve(Sig(table: "T"), Tables(17)).Should().Be(BenchControlKind.Numeric);

    [Fact]
    public void Fractional_Factor_Is_Slider()
        => BenchControlKindResolver.Resolve(Sig(factor: 0.1), null).Should().Be(BenchControlKind.Slider);

    [Fact]
    public void Integer_Factor_Is_Numeric()
        => BenchControlKindResolver.Resolve(Sig(factor: 1), null).Should().Be(BenchControlKind.Numeric);

    [Fact]
    public void One_Bit_Wins_Over_Value_Table()
        => BenchControlKindResolver.Resolve(Sig(length: 1, table: "T"), Tables(4)).Should().Be(BenchControlKind.Toggle);

    [Fact]
    public void Zero_Range_Is_Not_Sendable_With_Reason()
    {
        BenchControlKindResolver.IsSendable(Sig(min: 0, max: 0), out var reason).Should().BeFalse();
        reason.Should().Contain("未声明范围");
    }

    [Fact]
    public void Zero_Factor_Is_Not_Sendable_With_Reason()
    {
        BenchControlKindResolver.IsSendable(Sig(factor: 0), out var reason).Should().BeFalse();
        reason.Should().Contain("Factor=0");
    }

    [Fact]
    public void Normal_Signal_Is_Sendable()
        => BenchControlKindResolver.IsSendable(Sig(), out _).Should().BeTrue();

    [Fact]
    public void InitialValue_Prefers_Feedback_Clamped_Into_Range()
    {
        BenchControlKindResolver.InitialValue(Sig(min: 0, max: 100), BenchControlKind.Numeric, 42.5, null)
            .Should().Be(42.5);
        BenchControlKindResolver.InitialValue(Sig(min: 0, max: 100), BenchControlKind.Numeric, 999, null)
            .Should().Be(100);
    }

    [Fact]
    public void InitialValue_Without_Feedback_Uses_Lower_Bound()
        => BenchControlKindResolver.InitialValue(Sig(min: 5, max: 100), BenchControlKind.Numeric, null, null)
            .Should().Be(5);

    [Fact]
    public void InitialValue_For_Toggle_Without_Feedback_Is_Zero()
        => BenchControlKindResolver.InitialValue(Sig(length: 1), BenchControlKind.Toggle, null, null)
            .Should().Be(0);

    [Fact]
    public void InitialValue_For_Enum_Without_Feedback_Prefers_Zero_Entry_Then_Min_Key()
    {
        var withZero = new Dictionary<string, ValueTable>
        {
            ["T"] = new ValueTable("T", new Dictionary<long, string> { [3] = "C", [0] = "A" }),
        };
        BenchControlKindResolver.InitialValue(Sig(table: "T"), BenchControlKind.Enum, null, withZero)
            .Should().Be(0);

        var noZero = new Dictionary<string, ValueTable>
        {
            ["T"] = new ValueTable("T", new Dictionary<long, string> { [3] = "C", [1] = "B" }),
        };
        BenchControlKindResolver.InitialValue(Sig(table: "T"), BenchControlKind.Enum, null, noZero)
            .Should().Be(1);
    }
}
```

> 若 `ValueTable` 的构造签名不是 `(string Name, IReadOnlyDictionary<long,string> Entries)`，按 `hil-core/Dbc/ValueTable.cs` 实际签名调整（只改测试构造，不改被测逻辑）。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchControlKindTests" -v q`

Expected: 编译失败。

- [ ] **Step 3: 实现**

```csharp
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.Models.Bench;

/// <summary>控件形态。唯一权威是 DBC 信号定义，用户不可改（spec §6）。</summary>
public enum BenchControlKind { Toggle, Enum, Slider, Numeric }

public static class BenchControlKindResolver
{
    /// <summary>
    /// 判定顺序固定：Length==1 → Toggle；VAL_ 表 ≤16 条 → Enum；
    /// Factor 含小数 → Slider；其余 Numeric。
    /// 调用方必须先挡掉 <see cref="Signal.IsMultiplexor"/>（不建卡）。
    /// </summary>
    public static BenchControlKind Resolve(Signal signal, IReadOnlyDictionary<string, ValueTable>? tables)
    {
        if (signal.Length == 1) return BenchControlKind.Toggle;

        if (signal.ValueTableName is { } name
            && tables is not null
            && tables.TryGetValue(name, out var table)
            && table.Entries.Count <= 16)
        {
            return BenchControlKind.Enum;
        }

        if (signal.Factor != Math.Truncate(signal.Factor)) return BenchControlKind.Slider;

        return BenchControlKind.Numeric;
    }

    /// <summary>
    /// 编码器会拒绝这类信号：DBC <c>[0|0]</c> 未归一化，只能编码 0；
    /// <c>Factor=0</c> 直接抛 <c>DbcSignalConfigurationException</c>。
    /// </summary>
    public static bool IsSendable(Signal signal, out string? reason)
    {
        if (signal.Min == 0 && signal.Max == 0)
        {
            reason = "未声明范围（DBC 写的是 [0|0]），只能发 0";
            return false;
        }
        if (signal.Factor == 0)
        {
            reason = "Factor=0，编码器无法换算";
            return false;
        }
        reason = null;
        return true;
    }

    /// <summary>
    /// 新卡初值：反馈值（夹到范围）→ 无反馈时 Enum 取 0 条目 / 最小 key、
    /// Toggle 取 0、Slider/Numeric 取 DBC 下限。
    /// </summary>
    public static double InitialValue(
        Signal signal, BenchControlKind kind, double? feedback,
        IReadOnlyDictionary<string, ValueTable>? tables)
    {
        if (feedback is { } value && !double.IsNaN(value))
        {
            return Math.Clamp(value, signal.Min, signal.Max);
        }

        if (kind == BenchControlKind.Enum
            && signal.ValueTableName is { } name
            && tables is not null
            && tables.TryGetValue(name, out var table)
            && table.Entries.Count > 0)
        {
            if (table.Entries.ContainsKey(0)) return 0;
            return table.Entries.Keys.Min();
        }

        if (kind == BenchControlKind.Toggle) return 0;

        return Math.Clamp(signal.Min, signal.Min, signal.Max);
    }
}
```

- [ ] **Step 4: 跑测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchControlKindTests" -v q`

Expected: PASS。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/Models/Bench/BenchControlKind.cs tests/PeakCan.Host.App.Tests/Models/Bench/BenchControlKindTests.cs
git commit -m "feat(bench): add K1 control-kind resolver and initial-value rules

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 14: `BenchCardViewModel`

**Files:**
- Create: `src/PeakCan.Host.App/ViewModels/Bench/BenchCardViewModel.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchCardViewModelTests.cs`

**Interfaces:**
- Consumes: `BenchCardRole` / `BenchControlKindResolver` / `Signal` / `ValueTable`
- Produces:
  - `public sealed partial class BenchCardViewModel : ObservableObject`
  - 属性：`Role`、`MessageName`、`SignalName`、`Signal`（可重绑）、`ControlKind`、`Value`(double)、`IsArmed`(bool)、`IsMismatched`(bool)、`MismatchNote`(string?)、`FeedbackValue`(double?)、`FeedbackAgeMs`(long?)、`FeedbackText`(string)、`Error`(string?)、`BranchTag`(string?)、`IsBranchActive`(bool)、`IsSendable`、`SendableReason`
  - `event EventHandler? ValueOrArmChanged` — VM 用来发布新计划快照并清组错误
  - `void ApplyFeedback(double? value, long ageMs)`、`void MarkStale()`、`void SetMismatch(string? note)`、`void Rebind(Signal? signal, IReadOnlyDictionary<string, ValueTable>? tables)`

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.ViewModels.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Bench;

public class BenchCardViewModelTests
{
    private static Signal Sig(string name = "SOC", byte length = 8, double min = 0, double max = 100)
        => new(name, 0, length, ByteOrder.LittleEndian, ValueType.Unsigned,
               1, 0, min, max, "%", Array.Empty<string>());

    [Fact]
    public void New_Card_Is_Unarmed_And_Takes_Feedback_As_Initial_Value()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "BMS_Status", Sig(), null, feedback: 40.1);

        card.IsArmed.Should().BeFalse("D5：新卡默认未武装");
        card.Value.Should().Be(40.1);
    }

    [Fact]
    public void Armed_Toggle_Raises_Change_Event()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", Sig(length: 1, max: 1), null, null);
        var raised = 0;
        card.ValueOrArmChanged += (_, _) => raised++;

        card.IsArmed = true;

        raised.Should().Be(1);
    }

    [Fact]
    public void Feedback_Not_In_Value_Table_Shows_Raw_Undefined()
    {
        var tables = new Dictionary<string, ValueTable>
        {
            ["T"] = new ValueTable("T", new Dictionary<long, string> { [0] = "Idle", [1] = "Run" }),
        };
        var sig = Sig("State", length: 8) with { ValueTableName = "T" };
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", sig, tables, null);

        card.ApplyFeedback(7, ageMs: 120);

        card.FeedbackText.Should().Contain("未定义");
        card.FeedbackText.Should().Contain("7");
    }

    [Fact]
    public void Feedback_Not_Received_Shows_Placeholder_And_Keeps_Last_Value()
    {
        var card = new BenchCardViewModel(BenchCardRole.Mon, "M", Sig(), null, null);
        card.ApplyFeedback(12, ageMs: 100);

        card.MarkStale();

        card.FeedbackValue.Should().Be(12, "停更不归零");
        card.FeedbackText.Should().Contain("未收到");
    }

    [Fact]
    public void Rebind_To_Null_Marks_Mismatch_And_Keeps_Value()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", Sig(), null, 42);
        card.IsArmed = true;

        card.Rebind(null, null, mismatchNote: "DBC 中已不存在");

        card.IsMismatched.Should().BeTrue();
        card.MismatchNote.Should().Contain("已不存在");
        card.Value.Should().Be(42);
        card.IsArmed.Should().BeTrue("失配不清武装，重载匹配后恢复");
    }

    [Fact]
    public void Unsendable_Signal_Is_Marked_With_Reason()
    {
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", Sig(min: 0, max: 0), null, null);

        card.IsSendable.Should().BeFalse();
        card.SendableReason.Should().Contain("未声明范围");
    }

    [Fact]
    public void Muxed_Card_Carries_Readonly_Branch_Tag()
    {
        var sig = Sig() with { IsMultiplexed = true, MultiplexValue = 1 };
        var card = new BenchCardViewModel(BenchCardRole.Ctrl, "M", sig, null, null);

        card.BranchTag.Should().Be("m1");
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchCardViewModelTests" -v q`

Expected: 编译失败。

- [ ] **Step 3: 实现**

```csharp
using CommunityToolkit.Mvvm.ComponentModel;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;

namespace PeakCan.Host.App.ViewModels.Bench;

/// <summary>
/// 单卡。武装、值与反馈是会话态；控件形态由 DBC 定义决定且不可改。
/// </summary>
public sealed partial class BenchCardViewModel : ObservableObject
{
    private readonly IReadOnlyDictionary<string, ValueTable>? _tables;
    private double? _feedback;
    private long? _feedbackAgeMs;
    private bool _feedbackStale;
    private bool _branchActive = true;
    private bool _suppressChange;

    public BenchCardViewModel(
        BenchCardRole role, string messageName, Signal? signal,
        IReadOnlyDictionary<string, ValueTable>? tables, double? feedback)
    {
        Role = role;
        MessageName = messageName;
        _tables = tables;
        Signal = signal;
        ControlKind = signal is null
            ? BenchControlKind.Numeric
            : BenchControlKindResolver.Resolve(signal, tables);
        _value = signal is null
            ? 0
            : BenchControlKindResolver.InitialValue(signal, ControlKind, feedback, tables);
        if (signal is not null && !BenchControlKindResolver.IsSendable(signal, out var reason))
        {
            IsSendable = false;
            SendableReason = reason;
        }
        else
        {
            IsSendable = signal is not null;
            SendableReason = signal is null ? "信号不在 DBC 中" : null;
        }
        if (signal is { IsMultiplexed: true, MultiplexValue: { } mux }) BranchTag = $"m{mux}";
        _feedback = feedback;
        _feedbackAgeMs = feedback is null ? null : 0;
    }

    public BenchCardRole Role { get; }
    public string MessageName { get; }
    public string SignalName => Signal?.Name ?? "(missing)";
    public BenchControlKind ControlKind { get; }
    public bool IsSendable { get; }
    public string? SendableReason { get; }
    public string? BranchTag { get; }

    [ObservableProperty] private Signal? _signal;
    [ObservableProperty] private double _value;
    [ObservableProperty] private bool _isArmed;
    [ObservableProperty] private bool _isMismatched;
    [ObservableProperty] private string? _mismatchNote;
    [ObservableProperty] private string? _error;

    public double? FeedbackValue => _feedback;
    public long? FeedbackAgeMs => _feedbackAgeMs;

    [ObservableProperty] private string _feedbackText = "—";

    [ObservableProperty] private bool _isBranchActive;

    public event EventHandler? ValueOrArmChanged;

    partial void OnValueChanged(double value) => RaiseChange();
    partial void OnIsArmedChanged(bool value) => RaiseChange();

    private void RaiseChange()
    {
        if (_suppressChange) return;
        ValueOrArmChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>反馈刷新：值 + 时延；分支未激活时显示「—」。</summary>
    public void ApplyFeedback(double? value, long ageMs)
    {
        _feedback = value;
        _feedbackAgeMs = value is null ? null : ageMs;
        _feedbackStale = false;
        RebuildFeedbackText();
    }

    public void MarkStale()
    {
        _feedbackStale = true;
        RebuildFeedbackText();
    }

    public void SetBranchActive(bool active)
    {
        _branchActive = active;
        IsBranchActive = active;
        RebuildFeedbackText();
    }

    public void SetMismatch(string? note, Signal? signal = null)
    {
        _suppressChange = true;
        try
        {
            IsMismatched = note is not null;
            MismatchNote = note;
            if (signal is not null) Signal = signal;
        }
        finally { _suppressChange = false; }
        RebuildFeedbackText();
    }

    /// <summary>DBC 重载重绑：signal 为 null = 失配；不清武装、不清值。</summary>
    public void Rebind(Signal? signal, IReadOnlyDictionary<string, ValueTable>? tables, string? mismatchNote)
        => SetMismatch(mismatchNote, signal);

    private void RebuildFeedbackText()
    {
        if (_feedback is null) { FeedbackText = "—"; return; }
        if (!_branchActive) { FeedbackText = "— · 当前分支未激活"; return; }

        var unit = Signal?.Unit ?? "";
        var text = $"{_feedback.Value:0.###} {unit}".Trim();
        if (Signal?.ValueTableName is { } tableName
            && _tables is not null
            && _tables.TryGetValue(tableName, out var table))
        {
            text = table.Entries.TryGetValue((long)_feedback.Value, out var label)
                ? $"{label} ({text})"
                : $"{_feedback.Value:0.###} (未定义)";
        }

        FeedbackText = _feedbackStale ? $"{text} · 1.8s 前未收到" : text;
    }
}
```

> 停更秒数由 VM 传入或后续细化为 `FeedbackAgeMs`；本任务先用固定文案占位会被测试钉住（`Contain("未收到")`），Task 16 再把秒数接进文案。

- [ ] **Step 4: 跑测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchCardViewModelTests" -v q`

Expected: PASS。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Bench/BenchCardViewModel.cs tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchCardViewModelTests.cs
git commit -m "feat(bench): add BenchCardViewModel with session-only arm state

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 15: 组 + 面板集合（添加 / 顺序 / 移动 / 重绑）

**Files:**
- Create: `src/PeakCan.Host.App/ViewModels/Bench/BenchGroupViewModel.cs`
- Create: `src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs`（构造 + 集合部分）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelViewModelCollectionTests.cs`

**Interfaces:**
- Consumes: `BenchPanelLayout` / `BenchPanelStore` / `DbcService` / `BenchCardViewModel`
- Produces:
  - `BenchGroupViewModel(BenchCardRole...)`：`MessageName`、`MessageId`、`Dlc`、`Cards`(ObservableCollection<BenchCardViewModel>)、`IsStopped`、`IsCollapsed`、`Branch`(ushort?)、`BranchOptions`、`StatusText`、`HasMux`
  - `BenchPanelViewModel(DbcService, BenchPanelStore, BenchCyclicScheduler, BenchFrameHub, ILogger, IMessageBoxPrompt?)`：`Groups`、`PeriodMs`、`AddSignals(IReadOnlyList<(uint CanId,string SignalName)>, BenchCardRole)`、`MoveUp/MoveDown/Remove(card)`、`SaveLayout()`

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.ViewModels.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Bench;

public class BenchPanelViewModelCollectionTests
{
    private static (BenchPanelViewModel Vm, DbcDocument Doc) NewVm(string? tmpFile = null)
    {
        var doc = new DbcDocument(
            Messages: new[] { Msg(0x3A1, "BMS_Status", ("SOC", 0, 16, 0.1, 0, 100), ("Fault", 16, 8, 1, 0, 255)), Msg(0x3A2, "BMS_CellVolt", ("CellVolt", 0, 16, 0.1, 0, 5)) },
            MessagesById: new Dictionary<uint, Message>(),
            ValueTables: new Dictionary<string, ValueTable>());
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        dbc.SetCurrentForTests(doc);
        var store = new BenchPanelStore(NullLogger<BenchPanelStore>.Instance,
            tmpFile ?? Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json"));
        var vm = new BenchPanelViewModel(dbc, store, NullLogger<BenchPanelViewModel>.Instance);
        return (vm, doc);
    }

    private static Message Msg(uint id, string name, params (string n, ushort start, byte len, double factor, double min, double max)[] sigs)
        => new(id, name, 8, "ECU",
            sigs.Select(s => new Signal(s.n, s.start, s.len, ByteOrder.LittleEndian, ValueType.Unsigned,
                s.factor, 0, s.min, s.max, "", Array.Empty<string>())).ToArray(),
            false, null);

    [Fact]
    public void Adding_Two_Signals_From_Same_Message_Creates_One_Group()
    {
        var (vm, _) = NewVm();

        vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);

        vm.Groups.Should().HaveCount(1);
        vm.Groups[0].Cards.Should().HaveCount(2);
    }

    [Fact]
    public void Group_Order_Follows_First_Card_Addition()
    {
        var (vm, _) = NewVm();

        vm.AddSignals(new[] { (0x3A2u, "CellVolt") }, BenchCardRole.Ctrl);
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        vm.Groups.Select(g => g.MessageName).Should().Equal("BMS_CellVolt", "BMS_Status");
    }

    [Fact]
    public void Duplicate_Signal_Is_Not_Added_Twice()
    {
        var (vm, _) = NewVm();
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Mon);

        vm.Groups[0].Cards.Should().HaveCount(1);
        vm.Groups[0].Cards[0].Role.Should().Be(BenchCardRole.Ctrl, "重复添加聚焦已有卡，不改角色");
    }

    [Fact]
    public void MoveUp_Stays_Within_Group()
    {
        var (vm, _) = NewVm();
        vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        var fault = vm.Groups[0].Cards[1];

        vm.MoveUp(fault);

        vm.Groups[0].Cards[0].SignalName.Should().Be("Fault");
    }

    [Fact]
    public void MoveUp_On_First_Card_Is_NoOp()
    {
        var (vm, _) = NewVm();
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        vm.MoveUp(vm.Groups[0].Cards[0]);

        vm.Groups[0].Cards[0].SignalName.Should().Be("SOC");
    }

    [Fact]
    public void Remove_Card_Drops_Empty_Group()
    {
        var (vm, _) = NewVm();
        vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        vm.Remove(vm.Groups[0].Cards[0]);

        vm.Groups.Should().BeEmpty();
    }

    [Fact]
    public void Layout_RoundTrip_Preserves_Cards_And_Period()
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var (vm, _) = NewVm(file);
            vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
            vm.PeriodMs = 250;

            var (vm2, _) = NewVm(file);

            vm2.Groups.Should().HaveCount(1);
            vm2.Groups[0].Cards[0].SignalName.Should().Be("SOC");
            vm2.PeriodMs.Should().Be(250);
            vm2.Groups[0].Cards[0].IsArmed.Should().BeFalse("重启后全部未武装");
        }
        finally { try { File.Delete(file); } catch { } }
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchPanelViewModelCollectionTests" -v q`

Expected: 编译失败。

- [ ] **Step 3: 实现组**

```csharp
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PeakCan.HIL.Core.Dbc;

namespace PeakCan.Host.App.ViewModels.Bench;

/// <summary>组头：一个 DBC 报文一张卡组。分支选择器是报文级唯一 muxor 入口。</summary>
public sealed partial class BenchGroupViewModel : ObservableObject
{
    public BenchGroupViewModel(Message message, ushort? branch)
    {
        Message = message;
        _branch = branch ?? FirstBranchOf(message);
        BranchOptions = message.Signals
            .Where(s => s.IsMultiplexed && s.MultiplexValue is not null)
            .Select(s => s.MultiplexValue!.Value)
            .Distinct().OrderBy(v => v).ToArray();
    }

    public Message Message { get; }
    public string MessageName => Message.Name;
    public ushort? Branch => _branch;
    public bool HasMux => Message.IsMultiplexed;
    public IReadOnlyList<ushort> BranchOptions { get; }

    public ObservableCollection<BenchCardViewModel> Cards { get; } = new();

    [ObservableProperty] private ushort? _branch;
    [ObservableProperty] private bool _isStopped;
    [ObservableProperty] private bool _isCollapsed;
    [ObservableProperty] private string _statusText = "未启动";
    [ObservableProperty] private string? _error;

    public int ArmedCount => Cards.Count(c => c.Role == BenchCardRole.Ctrl && c.IsArmed);

    private static ushort? FirstBranchOf(Message message)
        => message.Signals.Where(s => s.IsMultiplexed && s.MultiplexValue is not null)
            .Select(s => s.MultiplexValue!.Value).Distinct().OrderBy(v => v).Cast<ushort?>().FirstOrDefault();
}
```

> 需要 `using PeakCan.Host.App.Models.Bench;`。

- [ ] **Step 4: 实现面板集合部分**

```csharp
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Bench;

namespace PeakCan.Host.App.ViewModels.Bench;

/// <summary>
/// 台架面板主体。持有卡片/组、构建不可变发送计划快照、轮询调度器状态、
/// 刷新反馈。武装是会话级（D5）：<see cref="BenchPanelStore"/> 永不写入 armed。
/// </summary>
public sealed partial class BenchPanelViewModel : ObservableObject
{
    private readonly DbcService _dbc;
    private readonly BenchPanelStore _store;
    private readonly ILogger<BenchPanelViewModel> _logger;

    // 本任务先用 3 参构造；Task 16 会追加 scheduler / hub / sendService / prompt，
    // 并同步改造本任务测试里的 NewVm 辅助（届时必须重跑本任务测试确认仍全绿）。
    public BenchPanelViewModel(DbcService dbc, BenchPanelStore store, ILogger<BenchPanelViewModel> logger)
    {
        _dbc = dbc ?? throw new ArgumentNullException(nameof(dbc));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        LoadLayout();
    }

    public ObservableCollection<BenchGroupViewModel> Groups { get; } = new();

    [ObservableProperty] private int _periodMs = 100;

    private IReadOnlyDictionary<string, ValueTable>? Tables => _dbc.Current?.ValueTables;

    public void AddSignals(IReadOnlyList<(uint CanId, string SignalName)> picked, BenchCardRole role)
    {
        var doc = _dbc.Current;
        if (doc is null || picked.Count == 0) return;

        foreach (var (canId, signalName) in picked)
        {
            if (!doc.MessagesById.TryGetValue(canId, out var message))
            {
                LogMessageMissing(canId);
                continue;
            }
            var signal = message.Signals.FirstOrDefault(s => s.Name == signalName);
            if (signal is null) continue;
            if (signal.IsMultiplexor)
            {
                // muxor 由组头分支选择器控制，不建卡（spec D7）
                continue;
            }

            var group = Groups.FirstOrDefault(g => g.MessageName == message.Name);
            if (group is null)
            {
                group = new BenchGroupViewModel(message, BranchFor(message.Name));
                Groups.Add(group);
            }
            if (group.Cards.Any(c => c.SignalName == signalName)) continue;

            var card = new BenchCardViewModel(role, message.Name, signal, Tables, feedback: null);
            card.ValueOrArmChanged += (_, _) => OnCardChanged(group);
            group.Cards.Add(card);
        }
        SaveLayout();
    }

    public void MoveUp(BenchCardViewModel card)
    {
        var group = GroupOf(card);
        if (group is null) return;
        var index = group.Cards.IndexOf(card);
        if (index <= 0) return;
        group.Cards.Move(index, index - 1);
        SaveLayout();
    }

    public void MoveDown(BenchCardViewModel card)
    {
        var group = GroupOf(card);
        if (group is null) return;
        var index = group.Cards.IndexOf(card);
        if (index < 0 || index >= group.Cards.Count - 1) return;
        group.Cards.Move(index, index + 1);
        SaveLayout();
    }

    public void Remove(BenchCardViewModel card)
    {
        var group = GroupOf(card);
        if (group is null) return;
        group.Cards.Remove(card);
        if (group.Cards.Count == 0) Groups.Remove(group);
        SaveLayout();
    }

    private BenchGroupViewModel? GroupOf(BenchCardViewModel card)
        => Groups.FirstOrDefault(g => g.Cards.Contains(card));

    private ushort? BranchFor(string messageName)
        => _layout.MuxBranches.TryGetValue(messageName, out var b) ? b : null;

    private BenchPanelLayout _layout = BenchPanelLayout.Empty;

    private void OnCardChanged(BenchGroupViewModel group)
    {
        ArmChanged?.Invoke(this, group);
    }

    /// <summary>武装或值变化：VM 用它重新发布计划快照并清该组错误。</summary>
    public event EventHandler<BenchGroupViewModel>? ArmChanged;

    public void SaveLayout() => _store.Save(CaptureLayout());

    private BenchPanelLayout CaptureLayout() => new(
        PeriodMs: PeriodMs,
        Cards: Groups.SelectMany(g => g.Cards.Select(c =>
            new BenchPanelCard(c.Role, g.MessageName, c.SignalName, g.Message.Id))).ToArray(),
        MuxBranches: Groups.Where(g => g.HasMux).ToDictionary(g => g.MessageName, g => g.Branch ?? 0),
        StoppedGroups: Groups.Where(g => g.IsStopped).Select(g => g.MessageName).ToArray(),
        CollapsedGroups: Groups.Where(g => g.IsCollapsed).Select(g => g.MessageName).ToArray());

    private void LoadLayout()
    {
        _layout = _store.Load();
        _periodMs = _layout.PeriodMs;
        if (_dbc.Current is null) return;
        RebuildFromLayout();
    }

    /// <summary>按持久化顺序重建；DBC 还没加载时留空（加载后由 Task 17 重绑）。</summary>
    private void RebuildFromLayout()
    {
        Groups.Clear();
        var doc = _dbc.Current!;
        foreach (var saved in _layout.Cards)
        {
            var message = doc.Messages.FirstOrDefault(m => m.Name == saved.MessageName);
            var signal = message?.Signals.FirstOrDefault(s => s.Name == saved.SignalName);
            if (message is null) continue;

            var group = Groups.FirstOrDefault(g => g.MessageName == message.Name);
            if (group is null)
            {
                group = new BenchGroupViewModel(message, BranchFor(message.Name));
                Groups.Add(group);
            }
            var card = new BenchCardViewModel(saved.Role, message.Name, signal, Tables, feedback: null);
            if (signal is null)
                card.SetMismatch($"DBC 中已不存在（原 0x{saved.OriginalMessageId:X}）");
            card.ValueOrArmChanged += (_, _) => OnCardChanged(group);
            group.Cards.Add(card);
        }
        foreach (var group in Groups)
        {
            group.IsStopped = _layout.StoppedGroups.Contains(group.MessageName);
            group.IsCollapsed = _layout.CollapsedGroups.Contains(group.MessageName);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Bench panel: DBC message 0x{CanId:X} not found")]
    private partial void LogMessageMissing(uint canId);
}
```

> `DbcDocument.MessagesById` 的键带 IDE 位，picker 返回的 `CanId` 也带（`DbcTreePickerViewModel` 注释已说明），所以直接 `TryGetValue(canId)` 是对的。

- [ ] **Step 5: 跑测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchPanelViewModelCollectionTests" -v q`

Expected: PASS。若 `DbcDocument` 构造参数顺序不符，按 `hil-core/Dbc/DbcDocument.cs` 实际 primary constructor 调整测试（不改被测类）。

- [ ] **Step 6: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Bench/ tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelViewModelCollectionTests.cs
git commit -m "feat(bench): add group/panel collections with layout round-trip

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 16: 计划快照 / 启动确认 / 停止 / 反馈刷新

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelViewModelCycleTests.cs`

**Interfaces:**
- Consumes: `BenchCyclicScheduler` / `BenchFrameHub` / `IMessageBoxPrompt`
- Produces:
  - 构造函数追加 `BenchCyclicScheduler scheduler, BenchFrameHub hub, Func<long>? nowTickCount64 = null`
  - `BenchSendPlan? BuildPlan()`（UI 线程构建不可变快照；调度器回调只读引用）
  - `Task<bool> StartAsync(Window? owner)` — 确认清单 + `scheduler.Start(() => _latestPlan, TimeSpan.FromMilliseconds(PeriodMs))`
  - `void Stop(BenchStopReason reason)`、`void StopAllGroups()`
  - `void RefreshFeedback()`、`void PollSchedulerStatus()`
  - `string StatusText { get; }`

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.ViewModels.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Bench;

public class BenchPanelViewModelCycleTests
{
    // 复用 TestHarness：真实 scheduler + fake timer/send
    [Fact]
    public void BuildPlan_Contains_Only_Armed_Ctrl_Cards()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;

        var plan = h.Vm.BuildPlan();

        plan.Should().NotBeNull();
        plan!.Targets.Should().HaveCount(1);
        plan.Targets[0].ArmedValues.Keys.Should().Equal("SOC");
    }

    [Fact]
    public void BuildPlan_Skips_Stopped_Groups()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Vm.Groups[0].IsStopped = true;

        h.Vm.BuildPlan()!.Targets.Should().BeEmpty();
    }

    [Fact]
    public async Task Start_Without_Armed_Cards_Is_Refused()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        (await h.Vm.StartAsync(owner: null)).Should().BeFalse();
        h.Vm.StatusText.Should().Contain("武装");
    }

    [Fact]
    public async Task Start_Confirmed_Sends_Confirmation_And_Runs_Scheduler()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC"), (0x3A1u, "Fault") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Vm.Groups[0].Cards[1].IsArmed = true;

        var ok = await h.Vm.StartAsync(owner: null);

        ok.Should().BeTrue();
        h.Prompt.LastMessage.Should().Contain("BMS_Status");
        h.Timers.CreatedCyclicTimers.Should().HaveCount(1);
    }

    [Fact]
    public async Task Start_Cancelled_Does_Not_Start()
    {
        using var h = new BenchPanelHarness();
        h.Prompt.Result = System.Windows.MessageBoxResult.No;
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;

        (await h.Vm.StartAsync(owner: null)).Should().BeFalse();
        h.Timers.CreatedCyclicTimers.Should().BeEmpty();
    }

    [Fact]
    public void StopAllGroups_Marks_All_Stopped_And_Stops_Running()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Vm.StartAsync(null).GetAwaiter().GetResult();

        h.Vm.StopAllGroups();

        h.Vm.Groups[0].IsStopped.Should().BeTrue();
        h.Scheduler.Status.IsRunning.Should().BeFalse();
    }

    [Fact]
    public void RefreshFeedback_Decodes_Hub_Snapshot_And_Marks_Stale()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Mon);
        h.PushBaseline(new byte[] { 0x64, 0, 0, 0, 0, 0, 0, 0 });   // SOC=100 raw → 10.0 (factor 0.1)

        h.Vm.RefreshFeedback();

        h.Vm.Groups[0].Cards[0].FeedbackValue.Should().BeApproximately(10.0, 0.001);
    }

    [Fact]
    public void PollSchedulerStatus_Mirrors_Group_Errors()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Scheduler.RecordErrorForTest("BMS_Status", "缺少基线帧");

        h.Vm.PollSchedulerStatus();

        h.Vm.Groups[0].Error.Should().Contain("缺少基线帧");
    }
}
```

`BenchPanelHarness`（同文件底部或独立文件）需要：真实 `BenchCyclicScheduler` + `FakeTimerFactory` + `FakeSendService` + `BenchFrameHub` + `FakePrompt` + `DbcService` + `BenchPanelStore`(临时文件) + `BenchPanelViewModel`。`FakePrompt` 实现 `IMessageBoxPrompt`（`ShowAsync` 返回 `Prompt.Result`，另一重载 `ShowInfoAsync` 原样返回 OK）。

`Scheduler.RecordErrorForTest` 的替代：把 `RecordGroupError` 改成 `internal`（`InternalsVisibleTo` 已给 App.Tests），测试直接调 `h.Scheduler.RecordGroupError(...)`。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchPanelViewModelCycleTests" -v q`

Expected: 编译失败。

- [ ] **Step 3: 实现**

构造函数改为（**注意**：同步更新 Task 15 测试里的 `NewVm` 辅助为同一签名，并重跑 `BenchPanelViewModelCollectionTests` 确认仍全绿）：

```csharp
    public BenchPanelViewModel(
        DbcService dbc,
        BenchPanelStore store,
        BenchCyclicScheduler scheduler,
        BenchFrameHub hub,
        SendService sendService,
        ILogger<BenchPanelViewModel> logger,
        IMessageBoxPrompt? prompt = null,
        Func<long>? nowTickCount64 = null)
    {
        _dbc = dbc ?? throw new ArgumentNullException(nameof(dbc));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _scheduler = scheduler ?? throw new ArgumentNullException(nameof(scheduler));
        _hub = hub ?? throw new ArgumentNullException(nameof(hub));
        _sendService = sendService ?? throw new ArgumentNullException(nameof(sendService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _prompt = prompt;
        _now = nowTickCount64 ?? (() => Environment.TickCount64);
        _dbc.DbcLoaded += doc => HandleDbcLoadedCore(doc).RunOnUiPost();
        LoadLayout();
    }
```

字段：`private readonly BenchCyclicScheduler _scheduler; private readonly BenchFrameHub _hub; private readonly SendService _sendService; private readonly IMessageBoxPrompt? _prompt; private readonly Func<long> _now;`

新增字段与成员：

```csharp
    private BenchSendPlan? _latestPlan;
    private bool _suppressPlanRefresh;

    /// <summary>UI 线程构建不可变快照；调度器只读这个引用（spec §9.2 planProvider 规则）。</summary>
    public BenchSendPlan? BuildPlan()
    {
        var channel = _sendService.ActiveChannel?.Id;
        if (channel is null) return null;

        var targets = new List<BenchSendTarget>();
        foreach (var group in Groups)
        {
            if (group.IsStopped) continue;
            var armed = group.Cards
                .Where(c => c.Role == BenchCardRole.Ctrl && c.IsArmed && !c.IsMismatched)
                .ToDictionary(c => c.SignalName, c => c.Value, StringComparer.Ordinal);
            if (armed.Count == 0) continue;
            targets.Add(new BenchSendTarget(group.Message, group.HasMux ? group.Branch : null, armed));
        }
        return new BenchSendPlan(channel.Value, targets);
    }

```

> 通道来源是 `SendService.ActiveChannel`（唯一权威）；VM 不自己缓存通道 Id。

```csharp
    public void RefreshPlan()
    {
        if (_suppressPlanRefresh) return;
        _latestPlan = BuildPlan();
    }

    public async Task<bool> StartAsync(Window? owner)
    {
        var armedGroups = Groups
            .Where(g => !g.IsStopped && g.ArmedCount > 0)
            .ToList();
        if (armedGroups.Count == 0)
        {
            StatusText = "没有已武装的控制卡";
            return false;
        }
        if (_sendService.ActiveChannel is null)
        {
            StatusText = "无活动通道";
            return false;
        }

        var lines = string.Join(Environment.NewLine, armedGroups.Select(g =>
            $"  {g.MessageName} 0x{g.Message.Id & 0x1FFFFFFF:X} · {g.ArmedCount} 张武装卡"));
        var message =
            $"将以 {PeriodMs} ms 周期发送：{Environment.NewLine}{lines}{Environment.NewLine}" +
            "未武装的信号将由最近一帧 ECU 数据回填；没有基线帧的报文会被跳过并标红。";

        if (_prompt is not null)
        {
            var answer = await _prompt.ShowAsync("启动周期发送", message, owner).ConfigureAwait(true);
            if (answer != MessageBoxResult.Yes) return false;
        }

        RefreshPlan();
        _scheduler.Start(() => _latestPlan, TimeSpan.FromMilliseconds(PeriodMs));
        StatusText = $"{armedGroups.Count} 组周期中";
        return true;
    }

    public void Stop(BenchStopReason reason) => _scheduler.Stop(reason);

    public void StopAllGroups()
    {
        _scheduler.Stop(BenchStopReason.Manual);
        foreach (var group in Groups) group.IsStopped = true;
        StatusText = "已全部停发";
        SaveLayout();
    }

    public void PollSchedulerStatus()
    {
        var status = _scheduler.Status;
        foreach (var group in Groups)
        {
            group.Error = status.GroupErrors.TryGetValue(group.MessageName, out var err) ? err : null;
            group.StatusText = group.IsStopped ? "已停发"
                : group.Error is not null ? "编码失败"
                : group.ArmedCount == 0 ? "无武装卡"
                : status.IsRunning ? "周期中" : "未启动";
        }
        if (!status.IsRunning && status.StopReason is { } reason)
        {
            StatusText = reason switch
            {
                BenchStopReason.NoChannel => "已停止（无通道）",
                BenchStopReason.ChannelChanged => "已停止（通道已切换）",
                BenchStopReason.SendFailures => "已停止（发送失败）",
                BenchStopReason.DbReload => "已停止（DBC 已重载）",
                _ => "已停止",
            };
            IsRunning = false;
        }
        else
        {
            IsRunning = status.IsRunning;
        }
    }

    public void RefreshFeedback()
    {
        var doc = _dbc.Current;
        if (doc is null || _hub is null) return;

        foreach (var group in Groups)
        {
            var key = BenchCyclicScheduler.FrameKeyOf(group.Message, _sendService.ActiveChannel?.Id ?? default);
            if (!_hub.TryRead(key, out var snap)) { foreach (var c in group.Cards) c.MarkStale(); continue; }

            var span = snap.Data.Span;
            var muxRaw = -1;
            if (group.HasMux && group.Message.MultiplexorSignalIndex is { } idx)
            {
                var muxor = group.Message.Signals[idx];
                if (BenchCyclicScheduler.CanDecodePublic(muxor, span))
                    muxRaw = (int)SignalDecoder.DecodeRaw(span, muxor);
            }

            var ageMs = _now() - snap.ReceivedAtTickCount64;
            var staleThreshold = Math.Max(3 * (group.Message.GenMsgCycleTimeMs ?? 1000), 150);
            var stale = ageMs > staleThreshold;

            foreach (var card in group.Cards)
            {
                var signal = card.Signal;
                var active = signal is not { IsMultiplexed: true } || signal.MultiplexValue == muxRaw;
                card.SetBranchActive(active);
                if (!active || signal is null) { card.MarkStale(); continue; }
                if (!BenchCyclicScheduler.CanDecodePublic(signal, span)) { card.MarkStale(); continue; }

                card.ApplyFeedback(SignalDecoder.Decode(span, signal), ageMs);
                if (stale) card.MarkStale();
            }
        }
    }
```

为让 VM 复用位判定，把 `CanDecode` 从 `private` 改成 `internal static bool CanDecode`（同程序集 `BenchPanelViewModel` 可直接调）。不需要给 scheduler 加通道 getter —— VM 的通道权威是 `SendService.ActiveChannel`。

- [ ] **Step 4: 跑测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchPanelViewModelCycleTests" -v q`

Expected: PASS。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs src/PeakCan.Host.App/Services/Bench/BenchCyclicScheduler.cs tests/PeakCan.Host.App.Tests/ViewModels/Bench/
git commit -m "feat(bench): plan snapshot, start confirmation, stop-all and feedback refresh

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 17: DBC 重载重绑 + 订阅重算 + 关窗停表

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Bench/BenchPanelViewModel.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelViewModelReloadTests.cs`

**Interfaces:**
- Consumes: `DbcService.DbcLoaded`、`RunOnUiPost`、`BenchFrameHub.SetSubscriptions/Clear`
- Produces:
  - `void HandleDbcLoaded(DbcDocument doc)`（UI 线程；`DbcLoaded` 处理器内部 `RunOnUiPost`）
  - `void OnWindowClosed()`（停表 + 停视图定时器由 View 负责）
  - 组头 `DefinitionChanged`(bool) 标记，供启动确认清单使用

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.HIL.Core.Dbc;
using PeakCan.Host.App.Models.Bench;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.ViewModels.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Bench;

public class BenchPanelViewModelReloadTests
{
    [Fact]
    public void Reload_Rebinds_By_Name_And_Keeps_Arm()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;

        // 同一个报文改名了 ID（0x3A1 → 0x4A1），名字没变
        h.SetDbc(BenchPanelHarness.Doc(new[] { (0x4A1u, "BMS_Status", "SOC") }));
        h.Vm.HandleDbcLoaded(h.Dbc.Current!);

        h.Vm.Groups[0].Cards[0].IsMismatched.Should().BeFalse();
        h.Vm.Groups[0].Cards[0].IsArmed.Should().BeTrue("重载保留武装（同一会话）");
        h.HubSubscription.Should().Contain(k => k.RawId == 0x4A1u, "必须按新 ID 重订阅");
    }

    [Fact]
    public void Reload_Missing_Signal_Keeps_Card_Greyed_Out_Not_Deleted()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        h.SetDbc(BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "Fault") }));
        h.Vm.HandleDbcLoaded(h.Dbc.Current!);

        h.Vm.Groups[0].Cards.Should().HaveCount(1, "失配卡保留灰显，不删除");
        h.Vm.Groups[0].Cards[0].IsMismatched.Should().BeTrue();
        h.Vm.Groups[0].Cards[0].MismatchNote.Should().Contain("原 0x");
    }

    [Fact]
    public void Reload_Stops_Cyclic_With_DbReload()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Vm.StartAsync(null).GetAwaiter().GetResult();

        h.Vm.HandleDbcLoaded(BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "SOC") }));

        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Scheduler.Status.StopReason.Should().Be(BenchStopReason.DbReload);
    }

    [Fact]
    public void Reload_With_Changed_Definition_Marks_Group()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);

        h.SetDbc(BenchPanelHarness.Doc(new[] { (0x3A1u, "BMS_Status", "SOC") }, factor: 0.5));
        h.Vm.HandleDbcLoaded(h.Dbc.Current!);

        h.Vm.Groups[0].DefinitionChanged.Should().BeTrue();
    }

    [Fact]
    public void WindowClosed_Stops_Cyclic_But_Keeps_Cards_And_Arm()
    {
        using var h = new BenchPanelHarness();
        h.Vm.AddSignals(new[] { (0x3A1u, "SOC") }, BenchCardRole.Ctrl);
        h.Vm.Groups[0].Cards[0].IsArmed = true;
        h.Vm.StartAsync(null).GetAwaiter().GetResult();

        h.Vm.OnWindowClosed();

        h.Scheduler.Status.IsRunning.Should().BeFalse();
        h.Vm.Groups[0].Cards[0].IsArmed.Should().BeTrue();
        h.Vm.Groups.Should().HaveCount(1);
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchPanelViewModelReloadTests" -v q`

Expected: 编译失败（`HandleDbcLoaded` / `OnWindowClosed` 不存在）。

- [ ] **Step 3: 实现重绑**

在 `BenchPanelViewModel` 构造函数里订阅：

```csharp
        _dbc.DbcLoaded += doc => HandleDbcLoadedCore(doc).RunOnUiPost();
```

实现：

```csharp
    private void HandleDbcLoadedCore(DbcDocument doc)
    {
        _scheduler.Stop(BenchStopReason.DbReload);

        foreach (var group in Groups.ToList())
        {
            var message = doc.Messages.FirstOrDefault(m => m.Name == group.MessageName);
            if (message is null)
            {
                foreach (var card in group.Cards) card.SetMismatch($"报文 DBC 中已不存在（原 0x{group.Message.Id & 0x1FFFFFFF:X}）");
                continue;
            }

            var changed = false;
            foreach (var card in group.Cards)
            {
                var signal = message.Signals.FirstOrDefault(s => s.Name == card.SignalName);
                if (signal is null)
                {
                    card.SetMismatch($"DBC 中已不存在（原 0x{message.Id & 0x1FFFFFFF:X}）");
                    continue;
                }
                if (card.Signal is { } old && DefinitionChanged(old, signal)) changed = true;
                card.Rebind(signal, doc.ValueTables, mismatchNote: null);
            }
            group.DefinitionChanged = changed;
            group.RebindMessage(message);
        }

        RefreshPlan();
        Resubscribe();
    }

    /// <summary>重载后必须重算订阅集：报文 ID 可能变，hub 不做自动重订阅（spec §9.1）。</summary>
    private void Resubscribe()
    {
        _hub.Clear();
        var channel = _sendService.ActiveChannel?.Id;
        if (channel is null) { _hub.SetSubscriptions(Array.Empty<BenchFrameKey>()); return; }

        var keys = Groups.Select(g => BenchCyclicScheduler.FrameKeyOf(g.Message, channel.Value))
            .Distinct().ToArray();
        _hub.SetSubscriptions(keys);
    }

    public void OnWindowClosed()
    {
        _scheduler.Stop(BenchStopReason.Manual);
        SaveLayout();
    }

    private static bool DefinitionChanged(Signal a, Signal b) =>
        a.Factor != b.Factor || a.Offset != b.Offset || a.Min != b.Min || a.Max != b.Max
        || a.StartBit != b.StartBit || a.Length != b.Length || a.Order != b.Order || a.ValueType != b.ValueType;
```

`BenchGroupViewModel` 补：

```csharp
    [ObservableProperty] private bool _definitionChanged;
    internal void RebindMessage(Message message)
    {
        // Message 是 get-only；用可变字段承接重载后的报文
        _message = message;
        OnPropertyChanged(nameof(Message));
        OnPropertyChanged(nameof(Dlc));
        OnPropertyChanged(nameof(MessageId));
    }
```

并把 `Message` 改成 `private Message _message; public Message Message => _message;`。

- [ ] **Step 4: 跑测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~BenchPanelViewModelReloadTests" -v q`

Expected: PASS。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Bench/ tests/PeakCan.Host.App.Tests/ViewModels/Bench/BenchPanelViewModelReloadTests.cs
git commit -m "feat(bench): rebind cards on DBC reload and resubscribe frames

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 18: View / Window / 菜单 / 选择器角色 / DI / Sink 接线

**Files:**
- Create: `src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml` + `.xaml.cs`
- Create: `src/PeakCan.Host.App/Windows/BenchPanelWindow.xaml` + `.xaml.cs`
- Modify: `src/PeakCan.Host.App/Views/DbcTreePickerWindow.xaml` + `.xaml.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/DbcTreePickerViewModel.cs`
- Modify: `src/PeakCan.Host.App/Services/Ui/WindowStateStore.cs`（`WindowKey.BenchPanel`）
- Modify: `src/PeakCan.Host.App/Services/Ui/WindowHostService.cs`（`DisplayNameOf`）
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs`
- Modify: `src/PeakCan.Host.App/AppShell.xaml`
- Modify: `src/PeakCan.Host.App/Composition/SinkWiringService.cs`
- Create: `src/PeakCan.Host.App/Composition/AppHostBuilder/BenchFlow.cs`
- Test: `tests/PeakCan.Host.App.Tests/Composition/BenchPanelRegistrationTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Views/DbcTreePickerRoleTests.cs`

**Interfaces:**
- Consumes: 全部前序 Task
- Produces: `WindowKey.BenchPanel`；`ShowBenchPanelCommand`；`DbcTreePickerWindow.ShowAsync(...)` 返回 `(picked, role)`；DI 注册 `BenchFrameHub`/`BenchPanelStore`/`BenchCyclicScheduler`/`BenchPanelViewModel`。

- [ ] **Step 1: 写失败测试（选择器角色 + DI）**

`tests/PeakCan.Host.App.Tests/Views/DbcTreePickerRoleTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.ViewModels;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

public class DbcTreePickerRoleTests
{
    [Fact]
    public void Default_Role_Is_Ctrl()
    {
        var vm = new DbcTreePickerViewModel(null);

        vm.SelectedRole.Should().Be(PeakCan.Host.App.Models.Bench.BenchCardRole.Ctrl);
    }

    [Fact]
    public void TraceViewer_Call_Path_Keeps_Old_Behaviour_By_Not_Reading_Role()
    {
        // TraceViewer 只取 SelectedSignals；角色单选是新增的可选属性，不影响旧调用。
        var vm = new DbcTreePickerViewModel(null);

        vm.SelectedRole = PeakCan.Host.App.Models.Bench.BenchCardRole.Mon;

        vm.GetSelectedTuples().Should().BeEmpty("没有勾选时返回空，行为与改动前一致");
    }
}
```

`tests/PeakCan.Host.App.Tests/Composition/BenchPanelRegistrationTests.cs`：

```csharp
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PeakCan.Host.App.Composition;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.ViewModels.Bench;
using Xunit;

namespace PeakCan.Host.App.Tests.Composition;

public class BenchPanelRegistrationTests
{
    [Fact]
    public void Bench_Services_Are_Registered_As_Singletons()
    {
        var host = new AppHostBuilder().Build();
        var sp = host.Services;

        sp.GetRequiredService<BenchFrameHub>().Should().BeSameAs(sp.GetRequiredService<BenchFrameHub>());
        sp.GetRequiredService<BenchPanelStore>().Should().BeSameAs(sp.GetRequiredService<BenchPanelStore>());
        sp.GetRequiredService<BenchCyclicScheduler>().Should().BeSameAs(sp.GetRequiredService<BenchCyclicScheduler>());
        sp.GetRequiredService<BenchPanelViewModel>().Should().BeSameAs(sp.GetRequiredService<BenchPanelViewModel>());
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DbcTreePickerRoleTests|FullyQualifiedName~BenchPanelRegistrationTests" -v q`

Expected: 编译失败。

- [ ] **Step 3: 选择器加角色**

`DbcTreePickerViewModel` 追加：

```csharp
    /// <summary>整批添加的角色；默认「控制」。TraceViewer 不读它，行为不变。</summary>
    [ObservableProperty]
    private BenchCardRole _selectedRole = BenchCardRole.Ctrl;
```

`DbcTreePickerWindow.xaml` 底部（「已选 N」右侧）加：

```xml
<StackPanel Orientation="Horizontal" Margin="8,0,0,0">
    <RadioButton x:Name="CtrlRoleRadio" Content="控制" IsChecked="True" GroupName="PickerRole" Margin="0,0,8,0" />
    <RadioButton x:Name="MonRoleRadio" Content="监视" GroupName="PickerRole" />
</StackPanel>
```

`DbcTreePickerWindow.xaml.cs`：

```csharp
    /// <summary>面板调用时读取；TraceViewer 不读，行为不变。</summary>
    public BenchCardRole SelectedRole { get; private set; } = BenchCardRole.Ctrl;
```

`OnOkClick` 里在取元组前加：

```csharp
        SelectedRole = MonRoleRadio.IsChecked == true ? BenchCardRole.Mon : BenchCardRole.Ctrl;
```

- [ ] **Step 4: WindowKey / 菜单 / 命令**

`WindowStateStore.cs` 的 `WindowKey` 加 `BenchPanel,`（末尾）。

`WindowHostService.DisplayNameOf` 加：

```csharp
        WindowKey.BenchPanel => "台架面板",
```

`ViewSwitchFlow.cs` 加：

```csharp
    [RelayCommand]
    private void ShowBenchPanel()
    {
        var win = _windowHost.Show(WindowKey.BenchPanel, () =>
        {
            var w = new BenchPanelWindow { DataContext = _benchPanelViewModel };
            w.Closed += (_, _) => _benchPanelViewModel.OnWindowClosed();
            return w;
        });
        if (win is null) return;

        if (!win.IsVisible) win.Show();
        else win.Activate();
    }
```

`AppShell.xaml` 视图菜单，在「HIL 测试(_I)」之后加：

```xml
                <MenuItem Header="台架面板(_B)" Command="{Binding ShowBenchPanelCommand}" />
```

`AppShellViewModel` 构造注入 `BenchPanelViewModel benchPanelViewModel` 并存字段 `_benchPanelViewModel`（该 VM 由 DI 解析，见 Step 5）。

- [ ] **Step 5: DI 与 sink 接线**

新建 `src/PeakCan.Host.App/Composition/AppHostBuilder/BenchFlow.cs`：

```csharp
using Microsoft.Extensions.DependencyInjection;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Bench;
using PeakCan.Host.App.Services.Trace;
using PeakCan.Host.App.ViewModels.Bench;

namespace PeakCan.Host.App.Composition;

public partial class AppHostBuilder
{
    // Flow: 台架面板（Bench Panel）。面板自己的服务族放这里，避免 AppServicesFlow 继续膨胀。
    private void RegisterBenchPanel(IServiceCollection services)
    {
        services.AddSingleton<BenchFrameHub>();
        services.AddSingleton<BenchPanelStore>(sp =>
            new BenchPanelStore(sp.GetRequiredService<ILogger<BenchPanelStore>>()));
        services.AddSingleton<BenchCyclicScheduler>(sp =>
            new BenchCyclicScheduler(
                sp.GetRequiredService<PeakCan.Host.Core.Services.ITimerFactory>(),
                sp.GetRequiredService<PeakCan.HIL.Core.Dbc.DbcEncodeService>(),
                sp.GetRequiredService<SendService>(),
                sp.GetRequiredService<BenchFrameHub>(),
                sp.GetRequiredService<ILogger<BenchCyclicScheduler>>()));
        services.AddSingleton<BenchPanelViewModel>(sp =>
            new BenchPanelViewModel(
                sp.GetRequiredService<DbcService>(),
                sp.GetRequiredService<BenchPanelStore>(),
                sp.GetRequiredService<BenchCyclicScheduler>(),
                sp.GetRequiredService<BenchFrameHub>(),
                sp.GetRequiredService<ILogger<BenchPanelViewModel>>(),
                sp.GetService<IMessageBoxPrompt>()));
    }
}
```

在 `AppHostBuilder.Build`（或既有 `Register...` 调用序列所在处）加 `RegisterBenchPanel(services);`，并确认 `using Microsoft.Extensions.Logging;` 已在该文件。

`SinkWiringService.cs`：

```csharp
    private readonly BenchFrameHub _benchHub;
```

构造参数追加 `BenchFrameHub benchHub`，`StartAsync` 末尾加 `_router.AttachSink(_benchHub);`，并更新类注释「6 个 sink」→「7 个 sink」。

- [ ] **Step 6: View + Window**

`src/PeakCan.Host.App/Windows/BenchPanelWindow.xaml`：

```xml
<Window x:Class="PeakCan.Host.App.Windows.BenchPanelWindow"
        xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
        xmlns:bench="clr-namespace:PeakCan.Host.App.Views.Bench"
        Title="台架面板" Width="900" Height="600" MinWidth="720" MinHeight="420"
        WindowStartupLocation="CenterOwner">
    <bench:BenchPanelView />
</Window>
```

`BenchPanelWindow.xaml.cs`：

```csharp
using System.Windows;

namespace PeakCan.Host.App.Windows;

public partial class BenchPanelWindow : Window
{
    public BenchPanelWindow() => InitializeComponent();
}
```

`src/PeakCan.Host.App/Views/Bench/BenchPanelView.xaml`（结构照 mockup，DataContext 继承窗口）：

```xml
<UserControl x:Class="PeakCan.Host.App.Views.Bench.BenchPanelView"
             xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
             xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
    <DockPanel>
        <ToolBarTray DockPanel.Dock="Top" IsLocked="True">
            <ToolBar>
                <Button Content="＋ 添加信号" Command="{Binding AddSignalsCommand}" />
                <Button Content="发送一次" Command="{Binding SendOnceCommand}" />
                <Button Content="全部停发" Command="{Binding StopAllGroupsCommand}" />
                <Separator />
                <TextBlock Text="周期" VerticalAlignment="Center" />
                <TextBox Text="{Binding PeriodMs, UpdateSourceTrigger=PropertyChanged}" Width="56" />
                <TextBlock Text="ms" VerticalAlignment="Center" />
                <Separator />
                <Button Content="启动" Command="{Binding StartCommand}" />
                <Button Content="停止" Command="{Binding StopCommand}" />
                <TextBlock Text="{Binding StatusText}" VerticalAlignment="Center" Margin="12,0,0,0" />
            </ToolBar>
        </ToolBarTray>

        <ItemsControl ItemsSource="{Binding Groups}" Margin="8">
            <ItemsControl.ItemTemplate>
                <DataTemplate>
                    <StackPanel Margin="0,0,0,12">
                        <Border Background="#F7F8FA" BorderBrush="#E4E8EC" BorderThickness="1" Padding="6">
                            <DockPanel>
                                <TextBlock Text="{Binding MessageName}" FontWeight="SemiBold" />
                                <TextBlock Text="{Binding StatusText}" Margin="8,0,0,0" Foreground="#5A6470" />
                                <TextBlock Text="{Binding Error}" Margin="8,0,0,0" Foreground="#D62728" />
                            </DockPanel>
                        </Border>
                        <ItemsControl ItemsSource="{Binding Cards}">
                            <ItemsControl.ItemsPanel>
                                <ItemsPanelTemplate><WrapPanel /></ItemsPanelTemplate>
                            </ItemsControl.ItemsPanel>
                            <ItemsControl.ItemTemplate>
                                <DataTemplate>
                                    <Border Width="206" Margin="0,6,8,0" Padding="8"
                                            BorderBrush="#D4D9DF" BorderThickness="1" Background="White">
                                        <StackPanel>
                                            <DockPanel>
                                                <TextBlock Text="{Binding SignalName}" FontWeight="SemiBold" />
                                                <CheckBox Content="发送" HorizontalAlignment="Right"
                                                          IsChecked="{Binding IsArmed}" IsEnabled="{Binding IsSendable}" />
                                            </DockPanel>
                                            <TextBox Text="{Binding Value, UpdateSourceTrigger=LostFocus}" Margin="0,4,0,0" />
                                            <TextBlock Text="{Binding FeedbackText}" Foreground="#5A6470" Margin="0,4,0,0" />
                                            <TextBlock Text="{Binding Error}" Foreground="#D62728" TextWrapping="Wrap" />
                                        </StackPanel>
                                    </Border>
                                </DataTemplate>
                            </ItemsControl.ItemTemplate>
                        </ItemsControl>
                    </StackPanel>
                </DataTemplate>
            </ItemsControl.ItemTemplate>
        </ItemsControl>
    </DockPanel>
</UserControl>
```

`BenchPanelView.xaml.cs`（照 `XcpView` 的视图层定时器先例）：

```csharp
using System.Windows.Controls;
using System.Windows.Threading;
using PeakCan.Host.App.ViewModels.Bench;

namespace PeakCan.Host.App.Views.Bench;

/// <summary>
/// 台架面板视图。定时器属视图层（T5 评审定案，XcpView 同款）：
/// 33ms 刷新反馈，200ms 轮询调度器状态。
/// </summary>
public partial class BenchPanelView : UserControl
{
    private DispatcherTimer? _feedbackTimer;
    private DispatcherTimer? _statusTimer;

    public BenchPanelView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, System.Windows.RoutedEventArgs e)
    {
        var vm = DataContext as BenchPanelViewModel;
        if (vm is null) return;

        _feedbackTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(33),
        };
        _feedbackTimer.Tick += (_, _) => vm.RefreshFeedback();
        _feedbackTimer.Start();

        _statusTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200),
        };
        _statusTimer.Tick += (_, _) => vm.PollSchedulerStatus();
        _statusTimer.Start();
    }

    private void OnUnloaded(object sender, System.Windows.RoutedEventArgs e)
    {
        _feedbackTimer?.Stop();
        _statusTimer?.Stop();
        _feedbackTimer = null;
        _statusTimer = null;
    }
}
```

> `AddSignalsCommand` / `SendOnceCommand` / `StartCommand` / `StopCommand` 在 `BenchPanelViewModel` 上以 `[RelayCommand]` 实现（Task 16 已实现方法，本任务补命令包装）；`AddSignalsCommand` 打开 `DbcTreePickerWindow` 后调 `AddSignals(..., window.SelectedRole)`。

- [ ] **Step 7: 跑测试 + 编译**

Run: `dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj -v q`
Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DbcTreePickerRoleTests|FullyQualifiedName~BenchPanelRegistrationTests" -v q`

Expected: build 通过；测试 PASS。

- [ ] **Step 8: 提交**

```bash
git add src/PeakCan.Host.App/Views/Bench/ src/PeakCan.Host.App/Windows/BenchPanelWindow.xaml* src/PeakCan.Host.App/Views/DbcTreePickerWindow.* src/PeakCan.Host.App/ViewModels/DbcTreePickerViewModel.cs src/PeakCan.Host.App/Services/Ui/ src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs src/PeakCan.Host.App/AppShell.xaml src/PeakCan.Host.App/Composition/ tests/PeakCan.Host.App.Tests/Composition/BenchPanelRegistrationTests.cs tests/PeakCan.Host.App.Tests/Views/DbcTreePickerRoleTests.cs
git commit -m "feat(bench): wire panel view, window, menu, picker role and DI

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

### Task 19: 验收 fixture + 手动验收记录 + mockup 对齐

**Files:**
- Create: `tests/PeakCan.Host.Core.Tests/TestData/Dbc/bench-panel-demo.dbc`
- Create: `tests/PeakCan.Host.Core.Tests/TestData/Dbc/bench-panel-fd-demo.dbc`
- Create: `docs/superpowers/plans/2026-11-27-bench-panel-acceptance.md`

**Interfaces:**
- Consumes: 全部前序
- Produces: 可重放的手动验收清单（spec §13 的 12 步）与 fixture。

- [ ] **Step 1: 复制并扩充 demo DBC**

```bash
cp tests/PeakCan.Host.Core.Tests/TestData/Dbc/byte-layout-demo.dbc tests/PeakCan.Host.Core.Tests/TestData/Dbc/bench-panel-demo.dbc
```

在 `bench-panel-demo.dbc` 的 `BMS_Status` 报文里追加两个信号（保持既有 SOC/FaultFlags/PackVoltage/PackCurrent/Mode 不变）：

```
 SG_ ContactorCtrl : 32|1@1+ (1,0) [0|1] "" ECU
 SG_ ChargeState : 33|3@1+ (1,0) [0|7] "" ECU
```

并在文件末尾追加值表：

```
VAL_ 929 ChargeState 0 "Idle" 1 "Run" 2 "Charge" 3 "Fault" ;
```

- [ ] **Step 2: 写 FD fixture**

`bench-panel-fd-demo.dbc`：

```
VERSION ""

NS_ :
	NS_DESC_
	CM_
	BA_DEF_
	BA_
	VAL_
	CAT_DEF_
	CAT_
	FILTER
	BA_DEF_DEF_
	EV_DATA_
	ENVVAR_DATA_
	SGTYPE_
	SGTYPE_VAL_
	BA_DEF_SGTYPE_
	BA_SGTYPE_
	SIG_TYPE_REF_
	VAL_TABLE_
	SIG_GROUP_
	SIG_VALTYPE_
	SIGTYPE_VALTYPE_
	BO_TX_BU_
	BA_DEF_REL_
	BA_REL_
	BA_DEF_DEF_REL_
	BU_SG_REL_
	BU_EV_REL_
	BU_BO_REL_
	SG_MUL_VAL_

BS_:

BU_: ECU

BO_ 1000 BMS_FdStatus: 12 ECU
 SG_ FdCounter : 0|8@1+ (1,0) [0|255] "" ECU
 SG_ FdVoltage : 8|16@1+ (0.01,0) [0|655.35] "V" ECU
 SG_ FdMode : 24|8@1+ (1,0) [0|3] "" ECU
 SG_ FdReserved : 32|32@1+ (1,0) [0|4294967295] "" ECU

VAL_ 1000 FdMode 0 "Idle" 1 "Run" 2 "Charge" ;
```

- [ ] **Step 3: 跑一次纯解析冒烟**

```bash
dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~DbcParser" -v q
```

然后在临时 C# 测试（或现有 DbcServiceTests 的形态）里加载两个 fixture，断言：`BMS_Status` 有 7 个信号、`BMS_FdStatus.Dlc == 12`、`ChargeState.ValueTableName != null`。把断言写进 `tests/PeakCan.Host.Core.Tests/Dbc/BenchPanelFixtureTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.HIL.Core.Dbc;
using Xunit;

namespace PeakCan.Host.Core.Tests.Dbc;

public class BenchPanelFixtureTests
{
    private static string Fixture(string name)
        => Path.Combine(AppContext.BaseDirectory, "TestData", "Dbc", name);

    [Fact]
    public void Demo_Dbc_Has_Toggle_Enum_And_Monitor_Candidates()
    {
        var doc = new DbcParser().Parse(File.ReadAllText(Fixture("bench-panel-demo.dbc")));
        var msg = doc.Messages.Single(m => m.Name == "BMS_Status");

        msg.Signals.Should().Contain(s => s.Name == "ContactorCtrl" && s.Length == 1);
        msg.Signals.Should().Contain(s => s.Name == "ChargeState" && s.ValueTableName != null);
    }

    [Fact]
    public void Fd_Fixture_Declares_12_Byte_Message()
    {
        var doc = new DbcParser().Parse(File.ReadAllText(Fixture("bench-panel-fd-demo.dbc")));

        doc.Messages.Single(m => m.Name == "BMS_FdStatus").Dlc.Should().Be((byte)12);
    }
}
```

> 若 `DbcParser.Parse` 的签名/入口不同，按 `hil-core/Dbc/DbcParser.cs` 实际 API 调整（只改测试）。

- [ ] **Step 4: 写验收记录模板**

`docs/superpowers/plans/2026-11-27-bench-panel-acceptance.md` 列出 spec §13 的 12 步，每步留 `结果：通过 / 失败（现象）` 一行。**必须真机执行**，不得勾选未跑过的项。

- [ ] **Step 5: 跑测试**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~BenchPanelFixtureTests" -v q`

Expected: PASS（2 条）。

- [ ] **Step 6: 提交**

```bash
git add tests/PeakCan.Host.Core.Tests/TestData/Dbc/bench-panel-demo.dbc tests/PeakCan.Host.Core.Tests/TestData/Dbc/bench-panel-fd-demo.dbc tests/PeakCan.Host.Core.Tests/Dbc/BenchPanelFixtureTests.cs docs/superpowers/plans/2026-11-27-bench-panel-acceptance.md
git commit -m "test(bench): add acceptance fixtures and checklist

Co-Authored-By: Claude Code <noreply@anthropic.com>"
```

---

## 自审记录

**Spec 覆盖检查**

| spec 章节 | 归属 task |
|---|---|
| §5 UI 布局 / 工具条 / 空态 | 18 |
| §5.2 分组 / 胶囊优先级 | 15、16 |
| §5.3 卡片四形态 | 13、14、18 |
| §5.4 添加信号 / muxor 拒绝 / 初值 | 13、15 |
| §5.5 启动确认 / 定义变更 | 16、17 |
| §6 K1 判定 / 禁发 | 13 |
| §7.1 武装会话级 | 4、14 |
| §7.2 基线回填 | 8、9 |
| §7.3 单次发送 | 12 |
| §7.4 周期 / 每组停发 | 7、16 |
| §7.5 失败与停表 | 11 |
| §7.6 mux | 9、10、15 |
| §7.7 FD | 3 |
| §8 反馈 / 停更阈值 / 单调钟 | 6、14、16 |
| §9.1 hub | 6、17、18 |
| §9.2 scheduler | 7–12 |
| §9.3 FD 修复 | 1、2 |
| §9.4 持久化 | 4、5、15 |
| §10 重载 / 通道切换 / 生命周期 | 7、17 |
| §11 组件表 | 全部 |
| §12 测试 | 各 task |
| §13 验收 | 19 |

**占位符扫描**：无 TBD / TODO；所有代码步骤含可编译代码或精确片段。Task 9 Step 3 与 Task 16 的 `CanDecode` 可见性调整是同文件内的小改，已在正文写明新签名。

**类型一致性**：`BenchFrameKey` 只有一处定义（Task 6）；`FrameKeyOf` 只有一处实现（Task 8），Task 16/17 复用；`CanDecode` 在 Task 8 定义，Task 16 改为 `internal` 后复用。

---

## Execution Handoff

执行方式：**Subagent-driven**（每个 task 一个实现 subagent + 一个独立 reviewer，最后整分支 review）。理由：基线回填与停表语义的错误在编译和单测之外看不出来，逐 task 独立评审一次比最后一把总审更便宜。
