# PeakCan UDS 阶段 1 正确性修复 Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 修复 PeakCan UDS 五个直接影响刷写/诊断正确性的缺陷：窗口生命周期误取消、块序号不校验、DTC 服务混用、DID 写入无拦截、DTC 读取解析错位。

**Architecture:** 按层拆成 9 个可独立测试的小任务。Core 负责协议校验与解析，App 负责 VM 状态与 UI 接线，XAML 只做绑定。每个任务先写失败测试，再改实现。

**Tech Stack:** C# / .NET (`LangVersion=latest`, `Nullable=enable`), WPF, CommunityToolkit.Mvvm, xUnit + FluentAssertions + NSubstitute。

**Spec:** `docs/superpowers/specs/2026-11-27-peakcan-uds-correctness-and-close-loop-design.md`

**范围说明:** 本计划只覆盖 spec 的阶段 1。阶段 2（刷写可信闭环）与阶段 3（DTC 深读）依赖本阶段产出的 `UdsTransferDataSequenceException`、`DtcResponseParser`、冻结上下文接口，待阶段 1 落地并验收后另出计划。

## Global Constraints

- `Directory.Build.props`：`LangVersion=latest`、`Nullable=enable`、`TreatWarningsAsErrors=true`。任何警告都会让构建失败。
- 只跑定向测试，不跑全量测试（仓库既有约束）。
- 注释语言：业务/用户面向用中文，技术 API/协议字段用英文。
- **不自行 commit / push**：计划里的 Commit 步骤仅在用户明确授权时执行；否则跳过并保留工作区改动。
- 不引入 `JsonStringEnumConverter`；profile 枚举继续按数字序列化。
- 删除 `DtcControlSubFunction`、`DtcControlAsync` 是 public Core API breaking change，需在提交说明中标注。

## Review Focus

以下是最容易被真实输入打穿、且现有测试没有覆盖的点。每个点都要在对应任务的测试里钉住。

1. **空或短 DTC 响应**：ECU 返回 `[]`、`[0x02]` 或尾部残缺时，必须报协议错误，不能当作"零 DTC"或静默丢弃。
2. **块序号不符**：ECU 回显错误 BSC / 空响应时，刷写必须失败，错误里要有地址和块序号。
3. **只读或空 DID**：只读 DID、空白 hex、零字节写入都必须被拦截，不能发出 0x2E 请求。
4. **0x36 响应的附加字节**：正响应可能带附加字节；只要首字节 BSC 匹配就应接受，不能因长度不等于 1 误判。
5. **旧 profile 的读取型 DTC 步骤**：`SubFunction` 非 0x14 的旧 JSON 必须能加载、保留 `DtcGroup`、给出迁移提示，且再次保存不再写回 `SubFunction`。

---

## File Structure

**Core**

- `src/PeakCan.Host.Core/Uds/UdsException.cs` — 新增 `UdsTransferDataSequenceException`、`UdsProtocolException`。
- `src/PeakCan.Host.Core/Uds/UdsClient/TransferFlow.cs` — 校验 BSC；删除 `DtcControlAsync`。
- `src/PeakCan.Host.Core/Uds/UdsClient/DataIOFlow.cs` — 不改，清除/读取已正确。
- `src/PeakCan.Host.Core/Uds/DtcControlSubFunction.cs` — 删除。
- `src/PeakCan.Host.Core/Uds/DtcResponseParser.cs` — 新建，解析 0x19/0x02。
- `src/PeakCan.Host.Core/Uds/FlashPipeline/PipelineExecutor.cs` — 两处 0x36 包装；DTC 步骤改调清除。
- `src/PeakCan.Host.Core/Uds/FlashPipeline/FlashStepSnapshot.cs` — `DtcControlSnapshot` 只留 `DtcGroup`。
- `src/PeakCan.Host.Core/Uds/UdsSessionAdapter.cs` — 修正 DTC 解析偏移，保留 `ushort`。
- `src/PeakCan.Host.Core/Uds/FlashPipeline/FlashStepKind.cs` — 只改注释，名称/ordinal 不动。

**App**

- `src/PeakCan.Host.App/Windows/UdsWindow.xaml.cs` — `Unloaded` → `Closed`。
- `src/PeakCan.Host.App/ViewModels/Uds/DidPanelViewModel.cs` — 写入 CanExecute + 前置校验。
- `src/PeakCan.Host.App/ViewModels/Uds/Rows/DidRow.cs` — 新增 `IsWriting`。
- `src/PeakCan.Host.App/ViewModels/Uds/DtcPanelViewModel.cs` — 用新解析器。
- `src/PeakCan.Host.App/ViewModels/Uds/Rows/DtcRow.cs` — 暂无改动（阶段 3 再加状态文案）。
- `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashStep.cs` — `DtcControlParams` 只留 `DtcGroup`。
- `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashProfile.cs` — 迁移警告重载。
- `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs` — 删除子功能下拉；加载时输出迁移警告。
- `src/PeakCan.Host.App/ViewModels/Uds/UdsDisplayText.cs` — 删除 DTC 子功能文案。
- `src/PeakCan.Host.App/Composition/Converters/UdsEnumDisplayConverter.cs` — 删除分支。
- `src/PeakCan.Host.App/Windows/UdsWindow.xaml` — 删除子功能行；DID 写入按钮自动随 CanExecute。

**Tests**

- `tests/PeakCan.Host.App.Tests/Windows/UdsWindowTests.cs` — 生命周期真实接线。
- `tests/PeakCan.Host.Core.Tests/Uds/TransferDataSequenceTests.cs` — 新建。
- `tests/PeakCan.Host.Core.Tests/Uds/FlashPipeline/PipelineExecutorTests.cs` — 上下文包装 + DTC 步骤。
- `tests/PeakCan.Host.Core.Tests/Uds/DtcResponseParserTests.cs` — 新建。
- `tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcPanelViewModelTests.cs` — fixture 改真实响应头。
- `tests/PeakCan.Host.App.Tests/ViewModels/Uds/DidPanelViewModelTests.cs` — 写入拦截。
- `tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashProfileMigrationTests.cs` — 新建。
- `tests/PeakCan.Host.Core.Tests/Uds/UdsSessionAdapterDtcTests.cs` — 新建或补到现有 tests。

**定向测试命令**

```bash
dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~TransferDataSequence" --nologo
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DidPanelViewModelTests" --nologo
```

---

### Task 1: 窗口生命周期改为 `Closed`

**Files:**
- Modify: `src/PeakCan.Host.App/Windows/UdsWindow.xaml.cs:44-50,124-140`
- Test: `tests/PeakCan.Host.App.Tests/Windows/UdsWindowTests.cs`

**Interfaces:**
- Consumes: `SessionPanelViewModel.TesterPresentActive`（public get/set）、`UdsViewModelField()`（现有测试扩展）。
- Produces: `UdsWindow.OnWindowUnloaded()` 只解绑日志；`UdsWindow.OnWindowClosed()` 停止四类工作。无新公开 API。

- [ ] **Step 1: 写失败测试**

在 `UdsWindowTests` 内新增两个测试（沿用文件现有的 `RunSta` / `NewVm` / `UdsViewModelField`）：

```csharp
[Fact]
public void Unloaded_Does_Not_Stop_TesterPresent()
{
    // Unloaded 不是关窗语义；它只应解绑日志，不能停 TesterPresent。
    RunSta(() =>
    {
        var vm = NewVm();
        var shell = new AppShell { DataContext = vm };
        Application.Current!.MainWindow = shell;
        shell.Show();

        vm.ShowUdsCommand.Execute(null);
        var win = (UdsWindow?)vm.WindowHost.GetCached(WindowKey.Uds);
        win.Should().NotBeNull();
        win!.Show();

        vm.UdsViewModelField().Session.TesterPresentActive = true;
        win.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));

        vm.UdsViewModelField().Session.TesterPresentActive.Should()
            .BeTrue("Unloaded 不是关窗，不得停止在途工作");

        vm.UdsViewModelField().Session.TesterPresentActive = false;
        win.Close();
        shell.Close();
    });
}

[Fact]
public void Real_Close_Stops_TesterPresent()
{
    // 走真正的 Window.Close()，覆盖构造函数里的 Closed += 接线。
    RunSta(() =>
    {
        var vm = NewVm();
        var shell = new AppShell { DataContext = vm };
        Application.Current!.MainWindow = shell;
        shell.Show();

        vm.ShowUdsCommand.Execute(null);
        var win = (UdsWindow?)vm.WindowHost.GetCached(WindowKey.Uds);
        win.Should().NotBeNull();
        win!.Show();

        vm.UdsViewModelField().Session.TesterPresentActive = true;
        win.Close();

        vm.UdsViewModelField().Session.TesterPresentActive.Should()
            .BeFalse("真正关窗必须停止 TesterPresent");
        shell.Close();
    });
}
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsWindowTests.Unloaded_Does_Not_Stop_TesterPresent" --nologo`
Expected: FAIL — 当前 `Unloaded` 会调用 `StopForWindowClose`，`TesterPresentActive` 变 false。

- [ ] **Step 3: 改实现**

构造函数（`UdsWindow.xaml.cs:44-50`）：

```csharp
public UdsWindow()
{
    InitializeComponent();
    DataContextChanged += OnDataContextChanged;
    Closing += OnClosing;
    Unloaded += (_, _) => OnWindowUnloaded();   // 只解绑日志
    Closed += OnWindowClosed;                    // 只在这里停止在途工作
}
```

把原 `OnWindowUnloaded` 拆成两个方法（`:124-140`）：

```csharp
/// <summary>
/// Unloaded 只负责解绑日志。它不是关窗语义——主题/资源导致的
/// 可视树重建也可能触发它，绝不能在这里停止在途工作。
/// </summary>
internal void OnWindowUnloaded()
{
    DetachLog();
}

/// <summary>
/// 真正关窗后停止四类工作。保留现有 StopForWindowClose 的
/// 可逆、幂等语义：VM 是 DI 单例，关窗后仍可被下一个窗口复用。
/// </summary>
internal void OnWindowClosed()
{
    if (DataContext is not UdsViewModel udsVm) return;

    udsVm.Session.StopForWindowClose();
    udsVm.Flash.StopForWindowClose();
    udsVm.LogAnalysis?.StopForWindowClose();
    udsVm.Params.StopPolling();
}
```

`OnWindowUnloaded` 必须保留并保持 `internal`：它仍负责 `DetachLog()`，只是不再停止任何在途工作。

- [ ] **Step 4: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsWindowTests" --nologo`
Expected: PASS（含现有 Close 确认测试）。

- [ ] **Step 5: Commit（仅在用户授权时）**

```bash
git add src/PeakCan.Host.App/Windows/UdsWindow.xaml.cs tests/PeakCan.Host.App.Tests/Windows/UdsWindowTests.cs
git commit -m "fix(uds): stop in-flight work on Closed, not Unloaded"
```

---

### Task 2: `TransferData` 块序号校验

**Files:**
- Modify: `src/PeakCan.Host.Core/Uds/UdsException.cs`
- Modify: `src/PeakCan.Host.Core/Uds/UdsClient/TransferFlow.cs:178-185`
- Test: `tests/PeakCan.Host.Core.Tests/Uds/TransferDataSequenceTests.cs`（新建）

**Interfaces:**
- Produces: `UdsTransferDataSequenceException(byte expected, byte? actual, byte[] raw)`，属性 `Expected`、`Actual`、`Raw`；`UdsException` 子类。
- Produces: `TransferDataAsync` 签名不变，失败时抛上述异常。

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.Core.Tests/Uds/TransferDataSequenceTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.Core.Uds;
using PeakCan.Host.Core.Uds.IsoTp;
using PeakCan.HIL.Core.Uds.IsoTp;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

public sealed class TransferDataSequenceTests
{
    private sealed class StubResponseClient : UdsClient
    {
        public byte[] Response { get; set; } = Array.Empty<byte>();

        public StubResponseClient() : base(
            new IsoTpLayer(new CanIdConfig { RequestId = 0x7E0, ResponseId = 0x7E8 }, _ => { }),
            new UdsTimer())
        {
        }

        public override Task<byte[]> SendRequestAsync(byte serviceId, byte[]? data = null, CancellationToken ct = default)
            => Task.FromResult(Response);
    }

    [Fact]
    public async Task Matching_Block_Counter_Passes()
    {
        var client = new StubResponseClient { Response = [0x05] };

        var act = async () => await client.TransferDataAsync(0x05, [0xAA, 0xBB]);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Extra_Trailing_Bytes_Are_Allowed()
    {
        var client = new StubResponseClient { Response = [0x05, 0xCA, 0xFE] };

        var act = async () => await client.TransferDataAsync(0x05, [0xAA]);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Mismatched_Block_Counter_Throws_With_Context()
    {
        var client = new StubResponseClient { Response = [0x06] };

        var act = async () => await client.TransferDataAsync(0x05, [0xAA]);

        var ex = await act.Should().ThrowAsync<UdsTransferDataSequenceException>();
        ex.Which.Expected.Should().Be(0x05);
        ex.Which.Actual.Should().Be(0x06);
        ex.Which.Raw.Should().Equal(0x06);
    }

    [Fact]
    public async Task Empty_Response_Throws_With_Null_Actual()
    {
        var client = new StubResponseClient { Response = Array.Empty<byte>() };

        var act = async () => await client.TransferDataAsync(0x05, [0xAA]);

        var ex = await act.Should().ThrowAsync<UdsTransferDataSequenceException>();
        ex.Which.Expected.Should().Be(0x05);
        ex.Which.Actual.Should().BeNull();
        ex.Which.Raw.Should().BeEmpty();
    }
}
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~TransferDataSequence" --nologo`
Expected: 编译失败 — `UdsTransferDataSequenceException` 不存在。

- [ ] **Step 3: 加异常类型**

在 `src/PeakCan.Host.Core/Uds/UdsException.cs` 追加：

```csharp
/// <summary>
/// Thrown when the ECU's TransferData (0x36) positive response does not echo
/// the block sequence counter we sent. Carries the raw response for diagnosis.
/// </summary>
public sealed class UdsTransferDataSequenceException : UdsException
{
    public byte Expected { get; }
    public byte? Actual { get; }
    public byte[] Raw { get; }

    public UdsTransferDataSequenceException(byte expected, byte? actual, byte[] raw)
        : base($"TransferData block sequence mismatch: expected 0x{expected:X2}, " +
               $"actual {(actual is null ? "<empty>" : $"0x{actual.Value:X2}")}, " +
               $"raw={Convert.ToHexString(raw)}")
    {
        Expected = expected;
        Actual = actual;
        Raw = raw;
    }
}
```

- [ ] **Step 4: 在 `TransferDataAsync` 内校验**

把 `TransferFlow.cs:178-185` 改为：

```csharp
public virtual async Task TransferDataAsync(byte blockSequenceCounter, byte[] data, CancellationToken ct = default)
{
    var requestData = new byte[1 + data.Length];
    requestData[0] = blockSequenceCounter;
    Array.Copy(data, 0, requestData, 1, data.Length);

    // 0x36 positive response is [BSC, ...optional payload]; SendRequestAsync strips
    // the SID, so response[0] must echo our counter. Extra trailing bytes are allowed.
    var response = await SendRequestAsync(0x36, requestData, ct).ConfigureAwait(false);
    byte? actual = response.Length > 0 ? response[0] : null;
    if (actual != blockSequenceCounter)
        throw new UdsTransferDataSequenceException(blockSequenceCounter, actual, response);
}
```

- [ ] **Step 5: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~TransferDataSequence" --nologo`
Expected: PASS（4 个测试）。

- [ ] **Step 6: Commit（仅在用户授权时）**

```bash
git add src/PeakCan.Host.Core/Uds/UdsException.cs src/PeakCan.Host.Core/Uds/UdsClient/TransferFlow.cs tests/PeakCan.Host.Core.Tests/Uds/TransferDataSequenceTests.cs
git commit -m "fix(uds): validate TransferData block sequence counter"
```

---

### Task 3: 执行器为两处 0x36 补上下文

**Files:**
- Modify: `src/PeakCan.Host.Core/Uds/FlashPipeline/PipelineExecutor.cs:447-466,510-526`
- Test: `tests/PeakCan.Host.Core.Tests/Uds/FlashPipeline/PipelineExecutorTests.cs`

**Interfaces:**
- Consumes: `UdsTransferDataSequenceException`（Task 2）。
- Produces: 失败时抛出 `UdsException`（内层 `UdsTransferDataSequenceException`），消息含 `address`、`block`。

- [ ] **Step 1: 给测试替身加专用抛错开关**

在 `RecordingUdsClient` 中新增字段，并让 `TransferDataAsync` 在调用 `MaybeThrow()` 之前检查它：

```csharp
public Exception? ThrowOnTransferData { get; set; }

public override Task TransferDataAsync(byte blockSequenceCounter, byte[] data, CancellationToken ct = default)
{
    Calls.Add(new Call(Op.TransferData, blockSequenceCounter, data.Length));
    if (ThrowOnTransferData is { } ex) throw ex;
    MaybeThrow();
    return Task.CompletedTask;
}
```

- [ ] **Step 2: 写失败测试**

在 `PipelineExecutorTests` 内新增：

```csharp
[Fact]
public async Task DownloadTransfer_Sequence_Mismatch_Is_Wrapped_With_Address_And_Block()
{
    var client = new RecordingUdsClient
    {
        DownloadBlockLength = 4,
        ThrowOnTransferData = new UdsTransferDataSequenceException(1, 2, [0x02]),
    };
    var firmware = FirmwareFileParser.Parse(new byte[] { 0, 1, 2, 3, 4 });
    var step = Step(FlashStepKind.DownloadTransfer) with { MemoryAddress = 0x0800_0000 };

    var act = async () => await PipelineExecutor.ExecuteAsync(
        client, new[] { step }, firmware, progress: null, ct: default);

    var ex = await act.Should().ThrowAsync<UdsException>();
    ex.Which.Message.Should().Contain("0x08000000");
    ex.Which.Message.Should().Contain("block 1");
    ex.Which.InnerException.Should().BeOfType<UdsTransferDataSequenceException>();
}
```

- [ ] **Step 3: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~DownloadTransfer_Sequence_Mismatch" --nologo`
Expected: FAIL — 当前异常原样冒出，消息不含地址/块号。

- [ ] **Step 4: 主固件调用点包装**

把 `PipelineExecutor.cs:460` 改为：

```csharp
try
{
    await client.TransferDataAsync(blockCounter, chunk, ct).ConfigureAwait(false);
}
catch (UdsTransferDataSequenceException ex)
{
    throw new UdsException(
        $"DownloadTransfer failed at address 0x{memoryAddress + (uint)offset:X8}, " +
        $"block {blockIndex + 1}: {ex.Message}", ex);
}
```

- [ ] **Step 5: FlashDriver 调用点包装**

把 `ExecuteFlashDriverDownloadAsync` 的 `foreach` 改成带索引的循环，并包装调用。`PipelineExecutor.cs:498-526`：

```csharp
for (int segIndex = 0; segIndex < segments.Count; segIndex++)
{
    var seg = segments[segIndex];
    var data = seg.Data;
    uint ramAddress = seg.StartAddress;

    var blockLength = await client.RequestDownloadAsync(ramAddress, (uint)data.Length, ct).ConfigureAwait(false);
    if (blockLength <= 1)
        throw new UdsException($"ECU returned invalid block length for driver download: {blockLength} (must be > 1)");

    int offset = 0;
    ulong done = 0;
    int dataPerBlock = blockLength - 1;
    while (offset < data.Length)
    {
        ct.ThrowIfCancellationRequested();
        int chunkSize = Math.Min(dataPerBlock, data.Length - offset);
        var chunk = new byte[chunkSize];
        Array.Copy(data, offset, chunk, 0, chunkSize);
        int blockIndex = offset / dataPerBlock;
        byte blockCounter = (byte)((blockIndex % 255) + 1);
        try
        {
            await client.TransferDataAsync(blockCounter, chunk, ct).ConfigureAwait(false);
        }
        catch (UdsTransferDataSequenceException ex)
        {
            throw new UdsException(
                $"FlashDriver segment {segIndex} failed at address 0x{ramAddress + (uint)offset:X8}, " +
                $"block {blockIndex + 1} (total {totalDone + (ulong)offset} bytes): {ex.Message}", ex);
        }
        offset += chunkSize;
        done += (ulong)chunkSize;
        totalDone += (ulong)chunkSize;
        Report(progress, stepIndex, total, FlashStepKind.FlashDriverDownload, FlashStatus.Running,
            doneBytes: totalDone, totalBytes: totalBytes, message: null);
    }
    await client.RequestTransferExitAsync(ct).ConfigureAwait(false);
}
```

- [ ] **Step 6: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~PipelineExecutorTests" --nologo`
Expected: PASS（含现有 DownloadTransfer 测试）。

- [ ] **Step 7: Commit（仅在用户授权时）**

```bash
git add src/PeakCan.Host.Core/Uds/FlashPipeline/PipelineExecutor.cs tests/PeakCan.Host.Core.Tests/Uds/FlashPipeline/PipelineExecutorTests.cs
git commit -m "fix(uds): add address and block context to TransferData failures"
```

---

### Task 4: 删除混用 DTC 枚举，清除步骤只走 0x14（Core）

**Files:**
- Delete: `src/PeakCan.Host.Core/Uds/DtcControlSubFunction.cs`
- Modify: `src/PeakCan.Host.Core/Uds/UdsClient/TransferFlow.cs:52-67`
- Modify: `src/PeakCan.Host.Core/Uds/FlashPipeline/FlashStepSnapshot.cs:45-47,88`
- Modify: `src/PeakCan.Host.Core/Uds/FlashPipeline/PipelineExecutor.cs:303-307`
- Modify: `src/PeakCan.Host.Core/Uds/FlashPipeline/FlashStepKind.cs:56-60`（只改注释）
- Test: `tests/PeakCan.Host.Core.Tests/Uds/FlashPipeline/PipelineExecutorTests.cs`

**Interfaces:**
- Produces: `DtcControlSnapshot(uint DtcGroup)`（无 `SubFunction`）。
- Produces: `PipelineExecutor` 对 `FlashStepKind.DtcControl` 调用 `ClearDiagnosticInformationAsync(uint groupOfDtc, CancellationToken)`。

- [ ] **Step 1: 写失败测试**

在 `PipelineExecutorTests` 内新增（先改 `RecordingUdsClient`：删除 `Op.DtcControl` 与 `DtcControlAsync` override，新增 `ClearDiagnosticInformationAsync` override）：

```csharp
// 在 RecordingUdsClient.Op 中新增
ClearDiagnosticInformation,

// 在 RecordingUdsClient 中新增
public override Task ClearDiagnosticInformationAsync(uint groupOfDtc = 0xFFFFFF, CancellationToken ct = default)
{
    Calls.Add(new Call(Op.ClearDiagnosticInformation, groupOfDtc));
    MaybeThrow();
    return Task.CompletedTask;
}
```

测试：

```csharp
[Fact]
public async Task DtcControlStep_Sends_ClearDiagnosticInformation_With_Group()
{
    var client = new RecordingUdsClient();
    var snapshot = new FlashStepSnapshot
    {
        Kind = FlashStepKind.DtcControl,
        IsEnabled = true,
        DtcControl = new DtcControlSnapshot(0x00FF00),
    };

    await PipelineExecutor.ExecuteAsync(client, new[] { snapshot },
        firmware: null, progress: null, ct: default);

    var call = client.Calls.Should().ContainSingle(c => c.Op == RecordingUdsClient.Op.ClearDiagnosticInformation).Subject;
    (call.Arg1 as uint?).Should().Be(0x00FF00u);
}
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~DtcControlStep_Sends_Clear" --nologo`
Expected: 编译失败 — `DtcControlSnapshot` 仍是两参、`ClearDiagnosticInformationAsync` 未在替身中定义。

- [ ] **Step 3: 删除枚举与方法**

- 删除 `src/PeakCan.Host.Core/Uds/DtcControlSubFunction.cs`。
- 删除 `TransferFlow.cs:52-67` 的整个 `DtcControlAsync` 方法。
- `FlashStepSnapshot.cs`：

```csharp
public sealed record DtcControlSnapshot(uint DtcGroup);
```

- `PipelineExecutor.cs:303-307`：

```csharp
case FlashStepKind.DtcControl:
    var dtcGroup = step.DtcControl?.DtcGroup ?? 0x00FFFFFF;
    await client.ClearDiagnosticInformationAsync(dtcGroup, ct).ConfigureAwait(false);
    break;
```

- `FlashStepKind.cs` 的 `DtcControl` 注释改为：

```csharp
/// <summary>
/// Phase 2: 刷写后清除 DTC（service 0x14）。读取 DTC 走诊断面板的 0x19，
/// 不作为刷写步骤。
/// </summary>
DtcControl,
```

- [ ] **Step 4: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~PipelineExecutorTests" --nologo`
Expected: PASS。

- [ ] **Step 5: Commit（仅在用户授权时）**

```bash
git add -A src/PeakCan.Host.Core/Uds tests/PeakCan.Host.Core.Tests/Uds/FlashPipeline/PipelineExecutorTests.cs
git commit -m "refactor(uds)!: clear-only DTC step; remove mixed 0x19/0x14 enum"
```

---

### Task 5: App/UI 同步 DTC 清除语义

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashStep.cs:243-247`
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs:318-324,930`
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/UdsDisplayText.cs:65-83`
- Modify: `src/PeakCan.Host.App/Composition/Converters/UdsEnumDisplayConverter.cs:29`
- Modify: `src/PeakCan.Host.App/Windows/UdsWindow.xaml:627-651`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashPanelViewModelTests.cs`、`tests/PeakCan.Host.App.Tests/Converters/UdsEnumDisplayConverterTests.cs`、`tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsDisplayTextTests.cs`

**Interfaces:**
- Consumes: `DtcControlSnapshot(uint DtcGroup)`（Task 4）。
- Produces: `DtcControlParams { uint DtcGroup }`；无 `DtcControlSubFunctions` 集合；无 `DtcSubFunction(...)`。

- [ ] **Step 1: 写失败测试**

需要修改四处现有测试：

1. `UdsDisplayTextTests.cs:26` 的 `[InlineData(FlashStepKind.DtcControl, "DTC 控制（DTCControl 0x14）")]` 改为 `[InlineData(FlashStepKind.DtcControl, "清除 DTC（DTCControl 0x14）")]`。
2. 删除 `UdsDisplayTextTests.cs:78-83` 整个 `DtcControlSubFunction_Is_Chinese` 测试（枚举将在 Task 4 删除）。
3. 删除 `UdsEnumDisplayConverterTests.cs:33` 使用 `DtcControlSubFunction.ClearDTCInformation` 的 `InlineData`；若该 theory 只剩空壳，删除整个用例。
4. 删除 `FlashPanelViewModelTests.cs:318-324` 的 `DtcControlSubFunctions_Contains_No_Duplicate_Values` 测试（属性在 Task 5 删除）。

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsDisplayTextTests" --nologo`
Expected: 编译失败 — `DtcControlSubFunction` 已被 Task 4 删除。

- [ ] **Step 3: 改参数与 VM**

`FlashStep.cs:243-247`：

```csharp
/// <summary>清除 DTC（0x14）参数。</summary>
public sealed record DtcControlParams
{
    public uint DtcGroup { get; set; } = 0xFFFFFF;
}
```

`FlashPanelViewModel.cs:318-324`：删除 `DtcControlSubFunctions` 属性。

`FlashPanelViewModel.cs:930`：

```csharp
DtcControl = step.DtcControl is { } dc ? new DtcControlSnapshot(dc.DtcGroup) : null,
```

- [ ] **Step 4: 改文案与转换器**

`UdsDisplayText.cs:65-83`：删除整个 `DtcSubFunction(...)` 方法；`FlashStepKind.DtcControl` 的显示改为：

```csharp
FlashStepKind.DtcControl => "清除 DTC（DTCControl 0x14）",
```

`UdsEnumDisplayConverter.cs:29`：删除 `DtcControlSubFunction sub => ...` 分支。

- [ ] **Step 5: 改 XAML**

`UdsWindow.xaml:627-651` 改为：

```xml
<!-- DTCControl (0x14) properties: 只做清除 -->
<StackPanel Visibility="{Binding Flash.SelectedStep.DtcControl, Converter={StaticResource NullToVisibilityConverter}}">
    <TextBlock Text="清除 DTC（DTCControl 0x14）" FontWeight="SemiBold" Margin="0,8,0,4"/>
    <Grid>
        <Grid.ColumnDefinitions>
            <ColumnDefinition Width="100"/>
            <ColumnDefinition Width="*"/>
        </Grid.ColumnDefinitions>
        <Grid.RowDefinitions>
            <RowDefinition/>
        </Grid.RowDefinitions>
        <TextBlock Grid.Row="0" Grid.Column="0" Text="DTC 组：" VerticalAlignment="Center"/>
        <TextBox Grid.Row="0" Grid.Column="1" Text="{Binding Flash.SelectedStep.DtcControl.DtcGroup, Converter={StaticResource HexConverter}, ConverterParameter=6, UpdateSourceTrigger=PropertyChanged}"/>
    </Grid>
</StackPanel>
```

- [ ] **Step 6: 运行定向测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsDisplayTextTests|FullyQualifiedName~UdsEnumDisplayConverterTests|FullyQualifiedName~FlashPanelViewModelTests" --nologo`
Expected: PASS。

- [ ] **Step 7: Commit（仅在用户授权时）**

```bash
git add src/PeakCan.Host.App tests/PeakCan.Host.App.Tests
git commit -m "refactor(uds): expose clear-only DTC step in UI"
```

---

### Task 6: 旧 profile 迁移提示

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashProfile.cs:93-104`
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs:841`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashProfileMigrationTests.cs`（新建）

**Interfaces:**
- Produces: `FlashProfile.FromJson(string json, out IReadOnlyList<string> migrationWarnings)`；单参重载委托。
- Consumes: `DtcControlParams`（Task 5）。

- [ ] **Step 1: 写失败测试**

新建 `FlashProfileMigrationTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.ViewModels.Uds.FlashPipeline;
using PeakCan.Host.Core.Uds.FlashPipeline;
using Xunit;

namespace PeakCan.Host.App.Tests.ViewModels.Uds.FlashPipeline;

public sealed class FlashProfileMigrationTests
{
    private const string LegacyJson = """
    {
      "Name": "legacy",
      "ProgrammingCanId": { "RequestId": 1808, "ResponseId": 1888, "FunctionalId": 2015 },
      "Steps": [
        {
          "Kind": 10,
          "IsEnabled": true,
          "DtcControl": { "SubFunction": 1, "DtcGroup": 16711680 }
        }
      ]
    }
    """;

    [Fact]
    public void Legacy_Numeric_Kind_And_NonDefault_Group_Are_Loaded()
    {
        var profile = FlashProfile.FromJson(LegacyJson, out var warnings);

        profile.Steps.Should().ContainSingle();
        profile.Steps[0].Kind.Should().Be(FlashStepKind.DtcControl);
        profile.Steps[0].DtcControl!.DtcGroup.Should().Be(0x00FF00u);
        warnings.Should().ContainSingle(w => w.Contains("读取型") || w.Contains("SubFunction"));
    }

    [Fact]
    public void Re_Serializing_After_Migration_Does_Not_Emit_SubFunction()
    {
        var profile = FlashProfile.FromJson(LegacyJson, out _);

        var json = profile.ToJson();

        json.Should().NotContain("SubFunction");
    }
}
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~FlashProfileMigrationTests" --nologo`
Expected: 编译失败 — 无 `out` 重载。

- [ ] **Step 3: 实现重载**

`FlashProfile.cs:93-104` 改为：

```csharp
public static FlashProfile FromJson(string json)
    => FromJson(json, out _);

public static FlashProfile FromJson(string json, out IReadOnlyList<string> migrationWarnings)
{
    ArgumentNullException.ThrowIfNull(json);
    if (string.IsNullOrWhiteSpace(json))
        throw new JsonException("FlashProfile JSON is empty.");

    var warnings = new List<string>();
    using (var doc = JsonDocument.Parse(json))
    {
        if (doc.RootElement.TryGetProperty("Steps", out var steps) &&
            steps.ValueKind == JsonValueKind.Array)
        {
            foreach (var step in steps.EnumerateArray())
            {
                if (step.ValueKind != JsonValueKind.Object) continue;
                if (!step.TryGetProperty("Kind", out var kind) ||
                    kind.ValueKind != JsonValueKind.Number ||
                    kind.GetInt32() != (int)FlashStepKind.DtcControl)
                    continue;

                if (step.TryGetProperty("DtcControl", out var dc) &&
                    dc.ValueKind == JsonValueKind.Object &&
                    dc.TryGetProperty("SubFunction", out var sub) &&
                    sub.ValueKind == JsonValueKind.Number &&
                    sub.GetInt32() != 0x14)
                {
                    warnings.Add(
                        $"旧 profile 的读取型 DTC 步骤已改为清除，原 SubFunction=0x{sub.GetInt32():X2} 已忽略。");
                }
            }
        }
    }

    var profile = JsonSerializer.Deserialize<FlashProfile>(json, JsonOptions)
                  ?? throw new JsonException("FlashProfile deserialized to null.");
    migrationWarnings = warnings;
    return profile;
}
```

补齐 `using System.Text.Json;`（若文件顶部已隐式 using 则不重复）。

- [ ] **Step 4: 加载时输出警告**

`FlashPanelViewModel.cs:841`：

```csharp
CurrentProfile = FlashProfile.FromJson(json, out var migrationWarnings);
foreach (var warning in migrationWarnings)
    _logger.LogWarning("{Warning}", warning);
```

并在 `StatusMessage` 末尾追加（若有警告）：

```csharp
if (migrationWarnings.Count > 0)
    StatusMessage += $"（{migrationWarnings.Count} 条迁移提示，见日志）";
```

- [ ] **Step 5: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~FlashProfileMigrationTests" --nologo`
Expected: PASS。

- [ ] **Step 6: Commit（仅在用户授权时）**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashProfile.cs src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashProfileMigrationTests.cs
git commit -m "feat(uds): warn when legacy profile carries a read-style DTC step"
```

---

### Task 7: DID 写入拦截

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/Rows/DidRow.cs:23-24`
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/DidPanelViewModel.cs:144-181,186`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/DidPanelViewModelTests.cs`

**Interfaces:**
- Produces: `DidRow.IsWriting`（`[ObservableProperty]`）；`DidPanelViewModel.CanWriteDid()`；`WriteDidCommand` 带 CanExecute。

- [ ] **Step 1: 写失败测试**

在 `DidPanelViewModelTests` 内新增：

```csharp
[Fact]
public void WriteDidCommand_Is_Disabled_For_ReadOnly_Row()
{
    var fake = new RecordingUdsClient();
    var vm = new DidPanelViewModel(fake, new DidDatabase(userJsonPath: null, logger: NullLogger<DidDatabase>.Instance));
    vm.Dids.Clear();
    vm.Dids.Add(new DidRow { Id = 0xF190, Name = "ro", LengthBytes = 3, Writable = false });
    vm.SelectedDid = vm.Dids[0];
    vm.WriteValue = "01 02 03";

    vm.WriteDidCommand.CanExecute(null).Should().BeFalse();
}

[Fact]
public async Task WriteDidCommand_ReadOnly_Does_Not_Send_Request()
{
    var fake = new RecordingUdsClient();
    var vm = new DidPanelViewModel(fake, new DidDatabase(userJsonPath: null, logger: NullLogger<DidDatabase>.Instance));
    vm.Dids.Clear();
    vm.Dids.Add(new DidRow { Id = 0xF190, Name = "ro", LengthBytes = 3, Writable = false });
    vm.SelectedDid = vm.Dids[0];
    vm.WriteValue = "01 02 03";

    await vm.WriteDidCommand.ExecuteAsync(null);

    fake.Writes.Should().BeEmpty("只读 DID 不得发出 0x2E");
}

[Fact]
public async Task WriteDidCommand_Empty_Or_Length_Mismatch_Does_Not_Send_Request()
{
    var fake = new RecordingUdsClient();
    var vm = new DidPanelViewModel(fake, new DidDatabase(userJsonPath: null, logger: NullLogger<DidDatabase>.Instance));
    vm.Dids.Clear();
    vm.Dids.Add(new DidRow { Id = 0xF190, Name = "rw", LengthBytes = 3, Writable = true });
    vm.SelectedDid = vm.Dids[0];

    vm.WriteValue = "";
    await vm.WriteDidCommand.ExecuteAsync(null);

    vm.WriteValue = "01 02";
    await vm.WriteDidCommand.ExecuteAsync(null);

    fake.Writes.Should().BeEmpty("空值与长度不符都必须在发送前拦截");
}

[Fact]
public async Task WriteDidCommand_Valid_Row_Sends_Once()
{
    var fake = new RecordingUdsClient();
    var vm = new DidPanelViewModel(fake, new DidDatabase(userJsonPath: null, logger: NullLogger<DidDatabase>.Instance));
    vm.Dids.Clear();
    vm.Dids.Add(new DidRow { Id = 0xF190, Name = "rw", LengthBytes = 3, Writable = true });
    vm.SelectedDid = vm.Dids[0];
    vm.WriteValue = "01 02 03";

    await vm.WriteDidCommand.ExecuteAsync(null);

    fake.Writes.Should().ContainSingle().Which.Data.Should().Equal(0x01, 0x02, 0x03);
}
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DidPanelViewModelTests" --nologo`
Expected: FAIL — 只读/空值/长度不符仍会调用 `WriteDataByIdentifierAsync`；`CanWriteDid` 不存在。

- [ ] **Step 3: 给 `DidRow` 加 `IsWriting`**

`DidRow.cs:23-24` 后追加：

```csharp
[ObservableProperty] private bool _isWriting;
```

- [ ] **Step 4: 加 CanExecute 与前置校验**

`DidPanelViewModel.cs`：

```csharp
[RelayCommand(CanExecute = nameof(CanWriteDid))]
private async Task WriteDidAsync()
{
    var row = SelectedDid;
    if (row is null) return;

    if (!row.Writable)
    {
        AppendLog("Warn", $"DID 0x{row.Id:X4} 是只读项，已阻止写入。");
        return;
    }
    if (string.IsNullOrWhiteSpace(WriteValue))
    {
        AppendLog("Warn", $"DID 0x{row.Id:X4} 写入值为空，已阻止写入。");
        return;
    }

    var data = ParseHexString(WriteValue);
    if (data.Length == 0)
    {
        AppendLog("Warn", $"DID 0x{row.Id:X4} 写入值为零字节，已阻止写入。");
        return;
    }
    if (row.LengthBytes > 0 && data.Length != row.LengthBytes)
    {
        AppendLog("Warn",
            $"DID 0x{row.Id:X4} 写入长度 {data.Length} 字节，与定义的 {row.LengthBytes} 字节不符，已阻止写入。");
        return;
    }

    row.IsWriting = true;
    WriteDidCommand.NotifyCanExecuteChanged();
    try
    {
        AppendLog("Info", $"正在写入 DID 0x{row.Id:X4}（{data.Length} 字节）…");
        await _udsClient.WriteDataByIdentifierAsync(row.Id, data);
        AppendLog("Info", $"DID 0x{row.Id:X4} 写入成功");
    }
    catch (UdsNegativeResponseException ex)
    {
        AppendLog("Warn", $"写入 DID 0x{row.Id:X4} 失败：NRC 0x{(byte)ex.ResponseCode:X2}");
    }
    catch (FormatException ex)
    {
        AppendLog("Error", $"写入 DID 0x{row.Id:X4}：hex 输入无效 — {ex.Message}");
    }
    catch (Exception ex)
    {
        AppendLog("Error", $"写入 DID 0x{row.Id:X4} 出错：{ex.Message}");
    }
    finally
    {
        row.IsWriting = false;
        WriteDidCommand.NotifyCanExecuteChanged();
    }
}

private bool CanWriteDid() =>
    SelectedDid is { Writable: true, IsWriting: false } &&
    !string.IsNullOrWhiteSpace(WriteValue);
```

把现有 `OnSelectedDidChanged` 与新增的 `OnWriteValueChanged` 改为：

```csharp
partial void OnSelectedDidChanged(DidRow? value)
{
    ReadDidCommand.NotifyCanExecuteChanged();
    WriteDidCommand.NotifyCanExecuteChanged();
}

partial void OnWriteValueChanged(string value)
    => WriteDidCommand.NotifyCanExecuteChanged();
```

同时把现有 `WriteDidAsync` 的整个方法体替换为上面的版本（不要保留旧体）。

- [ ] **Step 5: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DidPanelViewModelTests" --nologo`
Expected: PASS（含现有 Read/Write 测试）。

- [ ] **Step 6: Commit（仅在用户授权时）**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/Rows/DidRow.cs src/PeakCan.Host.App/ViewModels/Uds/DidPanelViewModel.cs tests/PeakCan.Host.App.Tests/ViewModels/Uds/DidPanelViewModelTests.cs
git commit -m "fix(uds): block read-only, empty, and length-mismatched DID writes"
```

---

### Task 8: DTC 读取响应解析器

**Files:**
- Modify: `src/PeakCan.Host.Core/Uds/UdsException.cs`（新增 `UdsProtocolException`）
- Create: `src/PeakCan.Host.Core/Uds/DtcResponseParser.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/DtcPanelViewModel.cs:47-80`
- Test: `tests/PeakCan.Host.Core.Tests/Uds/DtcResponseParserTests.cs`（新建）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcPanelViewModelTests.cs`

**Interfaces:**
- Produces: `DtcRecord(uint Code, byte Status)`、`DtcByStatusMaskResult(byte AvailabilityMask, IReadOnlyList<DtcRecord> Records)`、`DtcResponseParser.ParseReportDtcByStatusMask(ReadOnlySpan<byte>)`。
- Produces: `DtcPanelViewModel.AvailabilityMask`（`[ObservableProperty] byte?`）。

- [ ] **Step 1: 写解析器失败测试**

新建 `DtcResponseParserTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.Core.Uds;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

public sealed class DtcResponseParserTests
{
    [Fact]
    public void Parses_Header_And_Records_From_Offset_Two()
    {
        byte[] response = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08, 0x02, 0x00, 0xCD, 0x04];

        var result = DtcResponseParser.ParseReportDtcByStatusMask(response);

        result.AvailabilityMask.Should().Be(0xFF);
        result.Records.Should().HaveCount(2);
        result.Records[0].Should().Be(new DtcRecord(0x0100AB, 0x08));
        result.Records[1].Should().Be(new DtcRecord(0x0200CD, 0x04));
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 0x02 })]
    [InlineData(new byte[] { 0x03, 0xFF })]
    public void Rejects_Empty_Short_Or_Wrong_Echo(byte[] response)
    {
        var act = () => DtcResponseParser.ParseReportDtcByStatusMask(response);

        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Rejects_Truncated_Trailing_Record()
    {
        byte[] response = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00];

        var act = () => DtcResponseParser.ParseReportDtcByStatusMask(response);

        act.Should().Throw<UdsProtocolException>();
    }

    [Fact]
    public void Empty_Record_List_Is_Valid()
    {
        byte[] response = [0x02, 0xFF];

        var result = DtcResponseParser.ParseReportDtcByStatusMask(response);

        result.Records.Should().BeEmpty();
    }
}
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~DtcResponseParserTests" --nologo`
Expected: 编译失败 — 类型不存在。

- [ ] **Step 3: 加异常与解析器**

在 `UdsException.cs` 追加：

```csharp
/// <summary>
/// Thrown when a UDS response does not match the expected structure.
/// </summary>
public sealed class UdsProtocolException : UdsException
{
    public UdsProtocolException(string message) : base(message) { }
}
```

新建 `src/PeakCan.Host.Core/Uds/DtcResponseParser.cs`：

```csharp
namespace PeakCan.Host.Core.Uds;

/// <summary>One DTC record: 3-byte code + 1-byte status.</summary>
public readonly record struct DtcRecord(uint Code, byte Status);

/// <summary>Parsed 0x19/0x02 response.</summary>
public sealed record DtcByStatusMaskResult(byte AvailabilityMask, IReadOnlyList<DtcRecord> Records);

/// <summary>
/// Parses ISO 14229-1 0x19 sub-function 0x02 (reportDTCByStatusMask) responses.
/// <para>
/// <see cref="UdsClient.SendRequestAsync"/> strips the positive-response SID, so the
/// payload is <c>[0x02, availabilityMask, DTC(3B), status, ...]</c>.
/// </para>
/// </summary>
public static class DtcResponseParser
{
    public static DtcByStatusMaskResult ParseReportDtcByStatusMask(ReadOnlySpan<byte> response)
    {
        if (response.Length < 2)
            throw new UdsProtocolException(
                $"DTC response too short: {response.Length} bytes (need 0x02 echo + availability mask).");

        if (response[0] != 0x02)
            throw new UdsProtocolException(
                $"DTC response sub-function echo 0x{response[0]:X2} != 0x02.");

        var records = new List<DtcRecord>();
        int offset = 2;
        for (; offset + 4 <= response.Length; offset += 4)
        {
            uint code = (uint)((response[offset] << 16) | (response[offset + 1] << 8) | response[offset + 2]);
            records.Add(new DtcRecord(code, response[offset + 3]));
        }

        if (offset != response.Length)
            throw new UdsProtocolException(
                $"DTC response truncated: {response.Length - offset} trailing byte(s).");

        return new DtcByStatusMaskResult(response[1], records);
    }
}
```

- [ ] **Step 4: 面板改用解析器**

在 `DtcPanelViewModel` 增加：

```csharp
[ObservableProperty] private byte? _availabilityMask;
```

`ReadDtcsAsync` 的 try 块改为：

```csharp
AppendLog("Info", "正在读取 DTC（reportByStatusMask=0xFF）…");
var data = await _udsClient.ReadDtcInformationAsync(0x02, 0xFF);

var result = DtcResponseParser.ParseReportDtcByStatusMask(data);
AvailabilityMask = result.AvailabilityMask;
Dtcs.Clear();
foreach (var record in result.Records)
{
    Dtcs.Add(new DtcRow
    {
        Code = record.Code,
        Status = record.Status,
        Description = LookupDescription(record.Code),
    });
}

AppendLog("Info", $"共读取 {Dtcs.Count} 个 DTC");
```

新增 catch（放在 `UdsNegativeResponseException` 之前或之后）：

```csharp
catch (UdsProtocolException ex)
{
    AppendLog("Error", $"读取 DTC 响应格式错误：{ex.Message}");
    Dtcs.Clear();
}
```

- [ ] **Step 5: 改面板测试 fixture**

`DtcPanelViewModelTests.ReadDtcsCommand_Parses_4Byte_Chunks_Into_DtcRows`：

```csharp
NextReadResult = new byte[]
{
    0x02, 0xFF,             // sub-function echo + availability mask
    0x01, 0x00, 0xAB, 0x08, // DTC 0x0100AB status 0x08
    0x02, 0x00, 0xCD, 0x04, // DTC 0x0200CD status 0x04
}
```

并把 `ReadDtcsCommand_With_Empty_Response_Clears_Dtcs` 改为：

```csharp
[Fact]
public async Task ReadDtcsCommand_With_Empty_Response_Logs_Protocol_Error()
{
    var fake = new RecordingUdsClient { NextReadResult = Array.Empty<byte>() };
    var vm = new DtcPanelViewModel(fake);
    var log = new ObservableCollection<UdsLogLine>();
    vm.AttachLog(log);

    await vm.ReadDtcsCommand.ExecuteAsync(null);

    vm.Dtcs.Should().BeEmpty();
    log.Should().Contain(l => l.Level == "Error" && l.Message.Contains("格式错误"));
}
```

- [ ] **Step 6: 运行测试确认通过**

Run:
```bash
dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~DtcResponseParserTests" --nologo
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DtcPanelViewModelTests" --nologo
```
Expected: PASS。

- [ ] **Step 7: Commit（仅在用户授权时）**

```bash
git add src/PeakCan.Host.Core/Uds/UdsException.cs src/PeakCan.Host.Core/Uds/DtcResponseParser.cs src/PeakCan.Host.App/ViewModels/Uds/DtcPanelViewModel.cs tests/PeakCan.Host.Core.Tests/Uds/DtcResponseParserTests.cs tests/PeakCan.Host.App.Tests/ViewModels/Uds/DtcPanelViewModelTests.cs
git commit -m "fix(uds): parse DTC response from correct offset with strict validation"
```

---

### Task 9: 修正 HIL 侧 DTC 解析偏移

**Files:**
- Modify: `src/PeakCan.Host.Core/Uds/UdsSessionAdapter.cs:217-229`
- Test: `tests/PeakCan.Host.Core.Tests/Uds/UdsSessionAdapterDtcTests.cs`（新建）

**Interfaces:**
- Consumes: 无（独立实现，保持 `DtcInfo(ushort Code, byte Status)`）。
- Produces: `ParseDtcInfos` 从索引 2 起、跳过 availability mask、取低 16 位。

- [ ] **Step 1: 写失败测试**

新建 `tests/PeakCan.Host.Core.Tests/Uds/UdsSessionAdapterDtcTests.cs`。`ParseDtcInfos` 是 private static，测试通过 `UdsSessionAdapter` 的公开读取路径或反射。为避免依赖完整会话，使用反射：

```csharp
using FluentAssertions;
using PeakCan.Host.Core.Uds;
using Xunit;

namespace PeakCan.Host.Core.Tests.Uds;

public sealed class UdsSessionAdapterDtcTests
{
    private static IReadOnlyList<object> InvokeParse(byte[] response)
    {
        var method = typeof(UdsSessionAdapter).GetMethod(
            "ParseDtcInfos",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var result = method.Invoke(null, new object[] { response })!;
        return ((System.Collections.IEnumerable)result).Cast<object>().ToList();
    }

    [Fact]
    public void Skips_SubFunction_And_Availability_Mask_And_Uses_Low_16_Bits()
    {
        byte[] response =
        [
            0x02, 0xFF,             // echo + mask
            0x01, 0x00, 0xAB, 0x08, // DTC 0x0100AB status 0x08
            0x02, 0x00, 0xCD, 0x04, // DTC 0x0200CD status 0x04
        ];

        var dtcs = InvokeParse(response);

        dtcs.Should().HaveCount(2);
        var first = (PeakCan.Host.Core.HIL.Contracts.DtcInfo)dtcs[0];
        first.Code.Should().Be((ushort)0x00AB, "HIL 只保留 3 字节 DTC 的低 16 位");
        first.Status.Should().Be((byte)0x08);
    }

    [Fact]
    public void Truncated_Trailing_Record_Is_Ignored()
    {
        byte[] response = [0x02, 0xFF, 0x01, 0x00, 0xAB, 0x08, 0x01, 0x00];

        var dtcs = InvokeParse(response);

        dtcs.Should().ContainSingle();
    }
}
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~UdsSessionAdapterDtcTests" --nologo`
Expected: FAIL — 当前从索引 1 起，code 取 `response[1]<<8 | response[2]`，得到错误值。

- [ ] **Step 3: 修正解析**

`UdsSessionAdapter.cs:217-229` 改为：

```csharp
private static IReadOnlyList<DtcInfo> ParseDtcInfos(byte[] response)
{
    var result = new List<DtcInfo>();
    // response[0] = 0x02 sub-function echo, response[1] = availability mask.
    // HIL's DtcInfo.Code is ushort, so only the low 16 bits of the 3-byte DTC are kept.
    if (response.Length < 6) return result;

    for (int i = 2; i + 4 <= response.Length; i += 4)
    {
        ushort code = (ushort)((response[i + 1] << 8) | response[i + 2]);
        byte status = response[i + 3];
        result.Add(new DtcInfo(code, status));
    }
    return result;
}
```

- [ ] **Step 4: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~UdsSessionAdapterDtcTests" --nologo`
Expected: PASS。

- [ ] **Step 5: 运行阶段 1 全部定向测试**

```bash
dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~TransferDataSequence|FullyQualifiedName~PipelineExecutorTests|FullyQualifiedName~DtcResponseParserTests|FullyQualifiedName~UdsSessionAdapterDtcTests" --nologo
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsWindowTests|FullyQualifiedName~DidPanelViewModelTests|FullyQualifiedName~DtcPanelViewModelTests|FullyQualifiedName~FlashProfileMigrationTests|FullyQualifiedName~UdsDisplayTextTests|FullyQualifiedName~UdsEnumDisplayConverterTests|FullyQualifiedName~FlashPanelViewModelTests" --nologo
```
Expected: PASS。

- [ ] **Step 6: Commit（仅在用户授权时）**

```bash
git add src/PeakCan.Host.Core/Uds/UdsSessionAdapter.cs tests/PeakCan.Host.Core.Tests/Uds/UdsSessionAdapterDtcTests.cs
git commit -m "fix(uds): correct HIL DTC parsing offset and low-16-bit extraction"
```

---

## Self-Review

**1. Spec coverage**

| Spec 条目 | 任务 |
|---|---|
| 1.1 窗口生命周期 | Task 1 |
| 1.2 TransferData 块序号 | Task 2 / Task 3 |
| 1.3 DTC 服务拆分 | Task 4 / Task 5 / Task 6 |
| 1.4 DID 写入拦截 | Task 7 |
| 1.5 DTC 读取解析 | Task 8 / Task 9 |
| 阶段 2 / 3 | 本计划不覆盖，另行出计划 |

**2. Placeholder scan**

无 `TBD` / `TODO` / "类似 Task N" / 无代码步骤。

**3. Type consistency**

- `UdsTransferDataSequenceException(byte, byte?, byte[])` 在 Task 2 定义，Task 3 使用一致。
- `DtcControlSnapshot(uint)` 在 Task 4 定义，Task 5 使用一致。
- `DtcRecord(uint, byte)` / `DtcByStatusMaskResult(byte, IReadOnlyList<DtcRecord>)` 在 Task 8 定义并使用一致。
- `FlashProfile.FromJson(string, out IReadOnlyList<string>)` 在 Task 6 定义并使用一致。

**4. Review Focus coverage**

| Review Focus | 测试任务 |
|---|---|
| 空/短/残缺 DTC 响应 | Task 8 Step 1、Task 9 Step 1 |
| 块序号不符/空响应 | Task 2 Step 1、Task 3 Step 2 |
| 只读/空/长度不符 DID | Task 7 Step 1 |
| 0x36 附加字节 | Task 2 Step 1 `Extra_Trailing_Bytes_Are_Allowed` |
| 旧 profile 迁移 | Task 6 Step 1 |
