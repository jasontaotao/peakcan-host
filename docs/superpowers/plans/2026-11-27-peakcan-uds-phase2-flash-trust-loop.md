# PeakCan UDS 阶段 2（刷写可信闭环）实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 在副栈建立前完成配置预检，运行期只消费一次性冻结的执行上下文，失败时给到步骤/地址/块号/NRC 的结构化定位，并导出不含密钥的 JSON/Markdown 刷写报告。

**Architecture:** 新增 Core 侧 `FlashRunContext`（不可变快照）与结构化运行结果模型；App 侧新增 `FlashPreflightChecker`（一次性解析 + 阻断/警告），`FlashPanelViewModel.StartAsync` 改为"同步占位 → 预检 → 建上下文 → 建栈 → 执行"，执行器改为产出 `FlashStepResult` 明细，`FlashReportWriter` 只从白名单字段生成报告。

**Tech Stack:** .NET 10 / C#、WPF、CommunityToolkit.Mvvm、System.Text.Json、xUnit + FluentAssertions + NSubstitute。

**Spec:** `docs/superpowers/specs/2026-11-27-peakcan-uds-correctness-and-close-loop-design.md`（阶段 2，第 188 行起；冲突以 spec 为准）

## Global Constraints

- 只跑定向测试，不跑全量（仓库既有约束）。测试命令一律带 `--filter`。
- key、seed 不得出现在日志、异常消息、UI、报告。上下文中的 key 只在内存传递。
- 用户面向注释用中文，协议/API 注释用英文。
- 不引入 `JsonStringEnumConverter`；读写保持现有格式。
- 每个任务独立提交；提交信息遵循 `feat(uds):` / `test(uds):` / `refactor(uds):`。
- 不修改 `src/PeakCan.Host.Core/HIL/**` 与 `tests/PeakCan.Host.Core.Tests/HIL/**`（另一会话在工作）。

## Review Focus

- **预检通过但执行仍读可变 profile**：启动后改固件/driver/AutoReset，执行必须仍用冻结值。
- **建栈窗口可编辑/可重入**：连点两次启动、预检失败、取消中，`IsFlashing` 与 `IsConfigEditable` 必须一致。
- **失败定位退化成解析消息**：地址/块号/NRC 必须来自结构化字段，消息文本只做展示。
- **teardown/自动复位覆盖主结果**：三者必须平级，任何一项失败不得改写另一项。
- **报告泄密**：任何字段路径都不得把 `ManualKeyHex`/seed/key 原文写出去。

---

### Task 1: Core 运行结果模型与异常类型

**Files:**
- Create: `src/PeakCan.Host.Core/Uds/FlashPipeline/FlashRunResult.cs`
- Create: `src/PeakCan.Host.Core/Uds/FlashPipeline/FlashStepException.cs`
- Modify: `src/PeakCan.Host.Core/Uds/UdsException.cs`（新增 `UdsTimeoutException`）
- Modify: `src/PeakCan.Host.Core/Uds/UdsClient/TransportFlow.cs`（超时改抛 `UdsTimeoutException`）
- Test: `tests/PeakCan.Host.Core.Tests/Uds/FlashPipeline/FlashRunResultTests.cs`

**Interfaces:**
- Produces:
  - `enum FlashRunOutcome { Success, Failed, Cancelled, Timeout }`
  - `sealed record FlashFailureInfo(int StepIndex, FlashStepKind Kind, byte? Service, uint? Address, byte? BlockIndex, byte? Nrc, byte[]? RawResponse, string ExceptionMessage)`
  - `sealed record FlashStepResult(int StepIndex, FlashStepKind Kind, DateTimeOffset StartedAt, DateTimeOffset EndedAt, FlashRunOutcome Outcome, byte? Service, uint? Address, byte? BlockIndex, FlashFailureInfo? Failure)`
  - `sealed record FlashAutoResetResult(bool Attempted, bool Succeeded, string? Error)`
  - `sealed record FlashTeardownResult(bool Succeeded, string? Error)`
  - `sealed record FlashRunResult(Guid RunId, FlashRunOutcome Outcome, IReadOnlyList<FlashStepResult> StepResults, FlashAutoResetResult AutoReset, FlashTeardownResult Teardown)`
  - `sealed record FlashExecutionSummary(IReadOnlyList<FlashStepResult> Steps, FlashAutoResetResult AutoReset, FlashRunOutcome Outcome, Exception? Exception)`
  - `sealed class FlashStepException : UdsException`，字段 `StepIndex`、`Kind`、`Service`、`Address`、`BlockIndex`、`Nrc`、`RawResponse`
  - `sealed class UdsTimeoutException : UdsException`

- [ ] **Step 1: 写失败测试**

```csharp
public class FlashRunResultTests
{
    [Fact]
    public void FlashStepException_ExposesStructuredContext()
    {
        var inner = new IOException("boom");
        var ex = new FlashStepException(
            stepIndex: 3, kind: FlashStepKind.DownloadTransfer, message: "wrap",
            inner: inner, service: 0x36, address: 0x0800_1000, blockIndex: 7,
            nrc: 0x73, raw: new byte[] { 0x7F, 0x36, 0x73 });

        ex.StepIndex.Should().Be(3);
        ex.Kind.Should().Be(FlashStepKind.DownloadTransfer);
        ex.Service.Should().Be(0x36);
        ex.Address.Should().Be(0x0800_1000u);
        ex.BlockIndex.Should().Be(7);
        ex.Nrc.Should().Be(0x73);
        ex.RawResponse.Should().Equal(0x7F, 0x36, 0x73);
        ex.InnerException.Should().BeSameAs(inner);
    }

    [Fact]
    public void UdsTimeoutException_IsUdsException()
        => new UdsTimeoutException("timeout").Should().BeAssignableTo<UdsException>();

    [Fact]
    public void FlashRunResult_KeepsThreeResultsIndependent()
    {
        var step = new FlashStepResult(1, FlashStepKind.SecurityAccess,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(1),
            FlashRunOutcome.Success, 0x27, null, null, null);
        var run = new FlashRunResult(Guid.NewGuid(), FlashRunOutcome.Failed,
            new[] { step },
            new FlashAutoResetResult(true, false, "reset failed"),
            new FlashTeardownResult(false, "detach failed"));

        run.Outcome.Should().Be(FlashRunOutcome.Failed);
        run.StepResults.Should().ContainSingle();
        run.AutoReset.Succeeded.Should().BeFalse();
        run.Teardown.Succeeded.Should().BeFalse();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~FlashRunResultTests" --nologo -v q`
Expected: 编译失败，`FlashStepException` / `FlashRunOutcome` / `UdsTimeoutException` 未定义。

- [ ] **Step 3: 实现**

`FlashRunResult.cs`:

```csharp
namespace PeakCan.Host.Core.Uds.FlashPipeline;

/// <summary>Terminal outcome of one flash run. "无响应" surfaces as <see cref="Timeout"/> in the UI text.</summary>
public enum FlashRunOutcome { Success, Failed, Cancelled, Timeout }

/// <summary>Structured failure context — the UI/report never parse Message strings for these.</summary>
public sealed record FlashFailureInfo(
    int StepIndex,
    FlashStepKind Kind,
    byte? Service,
    uint? Address,
    byte? BlockIndex,
    byte? Nrc,
    byte[]? RawResponse,
    string ExceptionMessage);

/// <summary>One executed step. Successful steps also carry the last service/address/block they touched.</summary>
public sealed record FlashStepResult(
    int StepIndex,
    FlashStepKind Kind,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    FlashRunOutcome Outcome,
    byte? Service,
    uint? Address,
    byte? BlockIndex,
    FlashFailureInfo? Failure);

public sealed record FlashAutoResetResult(bool Attempted, bool Succeeded, string? Error);

public sealed record FlashTeardownResult(bool Succeeded, string? Error);

/// <summary>Main outcome, auto-reset and teardown are peers — none overwrites another.</summary>
public sealed record FlashRunResult(
    Guid RunId,
    FlashRunOutcome Outcome,
    IReadOnlyList<FlashStepResult> StepResults,
    FlashAutoResetResult AutoReset,
    FlashTeardownResult Teardown);

/// <summary>What the executor returns; the view-model adds teardown + outcome.</summary>
public sealed record FlashExecutionSummary(
    IReadOnlyList<FlashStepResult> Steps,
    FlashAutoResetResult AutoReset);
```

`FlashStepException.cs`:

```csharp
namespace PeakCan.Host.Core.Uds.FlashPipeline;

/// <summary>
/// Wraps any step failure with the structured context the report needs (step, service,
/// address, block, NRC, raw response). Deriving from UdsException keeps existing narrow
/// catches working.
/// </summary>
public sealed class FlashStepException : UdsException
{
    public int StepIndex { get; }
    public FlashStepKind Kind { get; }
    public byte? Service { get; }
    public uint? Address { get; }
    public byte? BlockIndex { get; }
    public byte? Nrc { get; }
    public byte[]? RawResponse { get; }

    public FlashStepException(
        int stepIndex, FlashStepKind kind, string message, Exception inner,
        byte? service = null, uint? address = null, byte? blockIndex = null,
        byte? nrc = null, byte[]? raw = null)
        : base(message, inner)
    {
        StepIndex = stepIndex;
        Kind = kind;
        Service = service;
        Address = address;
        BlockIndex = blockIndex;
        Nrc = nrc;
        RawResponse = raw;
    }
}
```

`UdsException.cs` 追加：

```csharp
/// <summary>Thrown when the ECU does not answer within the P2/P2* budget.</summary>
public sealed class UdsTimeoutException : UdsException
{
    public UdsTimeoutException(string message) : base(message) { }
}
```

`TransportFlow.cs` 把 `throw new UdsException("UDS response timeout")` 改为 `throw new UdsTimeoutException("UDS response timeout")`（同文件如有 P2* 超时同改）。

- [ ] **Step 4: 跑测试确认通过**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~FlashRunResultTests" --nologo -v q`
Expected: PASS 3/3。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.Core/Uds/FlashPipeline/FlashRunResult.cs \
        src/PeakCan.Host.Core/Uds/FlashPipeline/FlashStepException.cs \
        src/PeakCan.Host.Core/Uds/UdsException.cs \
        src/PeakCan.Host.Core/Uds/UdsClient/TransportFlow.cs \
        tests/PeakCan.Host.Core.Tests/Uds/FlashPipeline/FlashRunResultTests.cs
git commit -m "feat(uds): add structured flash run result model and timeout exception"
```

---

### Task 2: Core 冻结执行上下文

**Files:**
- Create: `src/PeakCan.Host.Core/Uds/FlashPipeline/FlashRunContext.cs`
- Test: `tests/PeakCan.Host.Core.Tests/Uds/FlashPipeline/FlashRunContextTests.cs`

**Interfaces:**
- Consumes: `FirmwareImage`（`FirmwareFileParser.cs:14`）、`FirmwareImageFile`、`CanIdConfig`
- Produces:
  - `sealed record FirmwareImageSegment(uint StartAddress, ImmutableArray<byte> Data)`
  - `sealed record FirmwareImageFile(string Path, IReadOnlyList<FirmwareImageSegment> Segments)`
  - `sealed record FlashDriverImage(string Path, IReadOnlyList<FirmwareImageSegment> Segments)`
  - `sealed class FlashRunContext`，只读属性：`Guid RunId`、`IReadOnlyList<FlashStepSnapshot> Steps`、`IReadOnlyList<FirmwareImageFile> FirmwareFiles`、`IReadOnlyList<FirmwareImageSegment> Segments`、`IReadOnlyDictionary<int, FirmwareImage> FirmwareByStep`、`FlashDriver? FlashDriver`、`CanIdConfig ProgrammingCanId`、`bool AutoResetOnFailure`
  - `static FlashRunContext Create(Guid runId, IReadOnlyList<FlashStepSnapshot> steps, IReadOnlyList<FirmwareImageFile> files, FlashDriverImage? driver, IReadOnlyDictionary<int, FirmwareImage> firmwareByStep, CanIdConfig programmingCanId, bool autoResetOnFailure)`

**规则（写进 XML 注释）：** 构造时深复制所有 `byte[]`；`Segments` 扁平化顺序与 `FlashPanelViewModel.SegmentAtIndex` 一致（按文件顺序、段顺序）；`FirmwareByStep` 的 key 是**启用步骤列表中的索引**（0 基，与 `ToSnapshot` 列表一致）。

- [ ] **Step 1: 写失败测试**

```csharp
public class FlashRunContextTests
{
    private static CanIdConfig Programming() => new()
    {
        RequestId = 0x714,
        ResponseId = 0x760,
        FunctionalId = 0x7DF,
    };

    [Fact]
    public void Create_DeepCopiesSegmentBytes()
    {
        var raw = new byte[] { 1, 2, 3 };
        var files = new[] { new FirmwareImageFile("a.hex",
            new[] { new FirmwareImageSegment(0x0800_0000, ImmutableArray.Create(raw)) }) };

        var ctx = FlashRunContext.Create(Guid.NewGuid(),
            Array.Empty<FlashStepSnapshot>(), files, null,
            new Dictionary<int, FirmwareImage>(), Programming(), autoResetOnFailure: true);

        raw[0] = 0xAA;
        ctx.Segments[0].Data[0].Should().Be(1);
    }

    [Fact]
    public void Create_FlattensSegmentsInFileOrder()
    {
        var files = new[]
        {
            new FirmwareImageFile("a.hex", new[]
            {
                new FirmwareImageSegment(0x100, ImmutableArray.Create<byte>(1)),
                new FirmwareImageSegment(0x200, ImmutableArray.Create<byte>(2)),
            }),
            new FirmwareImageFile("b.hex", new[]
            {
                new FirmwareImageSegment(0x300, ImmutableArray.Create<byte>(3)),
            }),
        };

        var ctx = FlashRunContext.Create(Guid.NewGuid(), Array.Empty<FlashStepSnapshot>(),
            files, null, new Dictionary<int, FirmwareImage>(), Programming(), true);

        ctx.Segments.Select(s => s.StartAddress).Should().Equal(0x100u, 0x200u, 0x300u);
    }

    [Fact]
    public void Create_SnapshotsStepList()
    {
        var steps = new List<FlashStepSnapshot> { new() { Kind = FlashStepKind.EcuReset, IsEnabled = true } };
        var ctx = FlashRunContext.Create(Guid.NewGuid(), steps, Array.Empty<FirmwareImageFile>(),
            null, new Dictionary<int, FirmwareImage>(), Programming(), true);

        steps.Clear();
        ctx.Steps.Should().ContainSingle();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~FlashRunContextTests" --nologo -v q`
Expected: 编译失败。

- [ ] **Step 3: 实现 `FlashRunContext.cs`**

要点：`Create` 内对每个 segment 做 `ImmutableArray.Create(segment.Data.ToArray())`；`Steps` 用 `steps.ToArray()`；`FirmwareByStep` 复制为 `ReadOnlyDictionary`；`FlashDriverImage` 转成新的 `FlashDriver(path, dataCopy) { Segments = 用复制后的 Segment 构造的 List<Segment> }`（`FlashDriver.Segments` 为 `IReadOnlyList<Segment>`）。

- [ ] **Step 4: 跑测试确认通过**

Run: 同上。Expected: PASS 3/3。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.Core/Uds/FlashPipeline/FlashRunContext.cs \
        tests/PeakCan.Host.Core.Tests/Uds/FlashPipeline/FlashRunContextTests.cs
git commit -m "feat(uds): add frozen flash run context with deep-copied segments"
```

---

### Task 3: 预检器与共享寻址判定

**Files:**
- Create: `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPreflightChecker.cs`
- Modify: `src/PeakCan.Host.Core/Uds/FlashPipeline/PipelineExecutor.cs`（把 `DecodeManualKeyHex` 抽成 public static `ManualKeyHex.TryDecode`）
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashPreflightCheckerTests.cs`
- Test: `tests/PeakCan.Host.Core.Tests/Uds/FlashPipeline/ManualKeyHexTests.cs`

**Interfaces:**
- Consumes: `FlashProfile`、`FlashStep`、`FirmwareFileParser`
- Produces:
  - `enum PreflightSeverity { Blocker, Warning }`
  - `sealed record PreflightIssue(PreflightSeverity Severity, int StepIndex, string StepName, string Message)`
  - `sealed record PreflightResult(IReadOnlyList<PreflightIssue> Issues, IReadOnlyDictionary<int, FirmwareImage> FirmwareByStep)`
  - `static class FlashPreflightChecker { static PreflightResult Check(FlashProfile profile, IReadOnlyList<FlashStep> enabled, uint diagnosticResponseId, Func<string, bool> fileExists) }`
  - `static class ManualKeyHex { static bool TryDecode(string hex, out byte[] bytes, out string? error) }`
  - `static class FlashAddressingGuard { static bool IsSameAsDiagnostic(uint programmingResponseId, uint diagnosticResponseId) }`

**阻断项：** 无启用步骤；无 `SecurityAccess`；`SecurityAccess.Mode == Auto`；Dll 模式 `DllPath` 空或文件不存在；Manual key 非法（用 `ManualKeyHex.TryDecode`）；DLL 模式同 `ResponseId`；`DownloadTransfer` 的 `SegmentIndex` 越界或 `FirmwarePath` 不存在 / 解析失败；`Erase`/`Verify` 的 `SegmentIndex` 越界；编程 `RequestId` 或 `ResponseId` 为 0。
**警告项：** Manual 模式同 `ResponseId`；未配置 FlashDriver 但存在 `FlashDriverDownload`（合法跳过，仅提示）。

- [ ] **Step 1: 写失败测试（Core 侧密钥解析）**

```csharp
public class ManualKeyHexTests
{
    [Theory]
    [InlineData("AABB", true)]
    [InlineData("aa bb", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("ABC", false)]
    [InlineData("ZZ", false)]
    public void TryDecode_Rules(string input, bool expected)
        => ManualKeyHex.TryDecode(input, out _, out _).Should().Be(expected);

    [Fact]
    public void TryDecode_ErrorDoesNotEchoTheKey()
    {
        ManualKeyHex.TryDecode("SECRET12", out _, out var error).Should().BeFalse();
        error.Should().NotContain("SECRET12");
    }
}
```

- [ ] **Step 2: 跑 Core 测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~ManualKeyHexTests" --nologo -v q`
Expected: 编译失败。

- [ ] **Step 3: 实现 `ManualKeyHex` 并让执行器复用**

Core 新文件 `src/PeakCan.Host.Core/Uds/FlashPipeline/ManualKeyHex.cs`；`PipelineExecutor.DecodeManualKeyHex` 改为调用它并在失败时抛 `ArgumentException`（保持现有异常类型与测试）。

- [ ] **Step 4: 写预检失败测试（App 侧）**

```csharp
public class FlashPreflightCheckerTests
{
    private static FlashProfile ProfileWith(params FlashStep[] steps)
    {
        var p = FlashProfile.CreateDefault();
        p.Steps.Clear();
        foreach (var s in steps) p.Steps.Add(s);
        return p;
    }

    private static FlashStep Step(FlashStepKind kind) => new(kind) { IsEnabled = true };

    [Fact]
    public void NoEnabledSteps_IsBlocker()
    {
        var disabled = new FlashStep(FlashStepKind.EcuReset) { IsEnabled = false };
        var result = FlashPreflightChecker.Check(ProfileWith(disabled),
            Array.Empty<FlashStep>(), 0x7E8, _ => true);
        result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Blocker);
    }

    [Fact]
    public void MissingSecurityAccess_IsBlocker()
    {
        var result = FlashPreflightChecker.Check(ProfileWith(),
            new[] { Step(FlashStepKind.EcuReset) }, 0x7E8, _ => true);
        result.Issues.Should().ContainSingle(i => i.Message.Contains("SecurityAccess"));
    }

    [Fact]
    public void DllMissingFile_IsBlocker()
    {
        var sec = Step(FlashStepKind.SecurityAccess);
        sec.SecurityAccess!.Mode = SecurityAccessMode.Dll;
        sec.SecurityAccess.DllPath = @"C:\nope\key.dll";
        var result = FlashPreflightChecker.Check(ProfileWith(),
            new[] { sec }, 0x7E8, _ => false);
        result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Blocker
            && i.Message.Contains("DLL"));
    }

    [Fact]
    public void ManualSameResponseId_IsWarningOnly()
    {
        var profile = ProfileWith();
        profile.ProgrammingCanId = profile.ProgrammingCanId with { ResponseId = 0x7E8 };
        var sec = Step(FlashStepKind.SecurityAccess);
        sec.SecurityAccess!.Mode = SecurityAccessMode.Manual;
        sec.SecurityAccess.ManualKeyHex = "AABB";

        var result = FlashPreflightChecker.Check(profile, new[] { sec }, 0x7E8, _ => true);

        result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Warning
            && i.Message.Contains("ResponseId"));
        result.Issues.Should().NotContain(i => i.Severity == PreflightSeverity.Blocker);
    }

    [Fact]
    public void DllSameResponseId_IsBlocker()
    {
        var profile = ProfileWith();
        profile.ProgrammingCanId = profile.ProgrammingCanId with { ResponseId = 0x7E8 };
        var sec = Step(FlashStepKind.SecurityAccess);
        sec.SecurityAccess!.Mode = SecurityAccessMode.Dll;
        sec.SecurityAccess.DllPath = @"C:\ok\key.dll";

        var result = FlashPreflightChecker.Check(profile, new[] { sec }, 0x7E8, _ => true);

        result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Blocker
            && i.Message.Contains("同寻址"));
    }

    [Fact]
    public void DownloadSegmentIndexOutOfRange_IsBlocker_AndParsesNothing()
    {
        var dl = Step(FlashStepKind.DownloadTransfer);
        dl.Download!.SegmentIndex = 5;
        var result = FlashPreflightChecker.Check(ProfileWith(), new[] { dl }, 0x7E8, _ => true);
        result.Issues.Should().Contain(i => i.Severity == PreflightSeverity.Blocker);
        result.FirmwareByStep.Should().BeEmpty();
    }
}
```

- [ ] **Step 5: 跑 App 测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~FlashPreflightCheckerTests" --nologo -v q`
Expected: 编译失败。

- [ ] **Step 6: 实现预检器，并让 `StartAsync` 先调它（只替换原有内联判断）**

`FlashPreflightChecker.Check` 按上面的阻断/警告清单顺序产出 issues；固件解析只在无阻断项时进行（与 `LoadAllFirmwareAsync` 相同的 `FirmwareFiles`/`SegmentIndex` 与 `FirmwarePath` 两条路径），把结果放进 `FirmwareByStep`。`FlashAddressingGuard.IsSameAsDiagnostic` 从 `FlashPanelViewModel.cs:382-394` 抽出，双方共用。

`StartAsync` 中删除内联的 Auto / 同寻址判断，改为：

```csharp
var preflight = FlashPreflightChecker.Check(CurrentProfile, enabled,
    _diagnosticResponseIdProvider(), File.Exists);
var blockers = preflight.Issues.Where(i => i.Severity == PreflightSeverity.Blocker).ToList();
if (blockers.Count > 0)
{
    Status = FlashStatus.Failed;
    StatusMessage = string.Join("；", blockers.Select(b =>
        b.StepIndex >= 0 ? $"第 {b.StepIndex + 1} 步 {b.StepName}：{b.Message}" : b.Message));
    return Task.CompletedTask;
}
```

保持原阻断文案（Auto、DLL 同寻址）与现有测试断言一致。

- [ ] **Step 7: 跑测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~FlashPreflightCheckerTests|FullyQualifiedName~FlashPanelViewModelTests" --nologo -v q`
Expected: 新增用例 PASS；既有 `FlashPanelViewModelTests` 中 Auto/同寻址用例仍 PASS。

若既有"成功刷写"用例因**没有 SecurityAccess 步骤**而新红：这是 spec 2.1 的有意变更，给这些 fixture 补一个 Manual 模式 SecurityAccess 步骤，不要放宽预检、也不要改断言意图。

- [ ] **Step 8: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPreflightChecker.cs \
        src/PeakCan.Host.Core/Uds/FlashPipeline/ManualKeyHex.cs \
        src/PeakCan.Host.Core/Uds/FlashPipeline/PipelineExecutor.cs \
        src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashPreflightCheckerTests.cs \
        tests/PeakCan.Host.Core.Tests/Uds/FlashPipeline/ManualKeyHexTests.cs
git commit -m "feat(uds): add flash preflight with single firmware parse"
```

---

### Task 4: StartAsync 生命周期与冻结上下文接线

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/ISecondaryFlashStackFactory.cs`
- Modify: `src/PeakCan.Host.App/Composition/SecondaryFlashStack.cs`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashPanelViewModelTests.cs`（新增用例）
- Test: `tests/PeakCan.Host.App.Tests/Composition/SecondaryFlashStackTests.cs`（签名同步）

**Interfaces:**
- Consumes: `FlashPreflightChecker`、`FlashRunContext`
- Produces: `ISecondaryFlashStackFactory.Build(FlashStepSnapshot securityStep, CanIdConfig programmingCanId)`

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public async Task Run_Uses_Frozen_Context_Not_Live_Profile()
{
    var ctx = Create();
    var tmp = Path.Combine(Path.GetTempPath(), $"frozen_{Guid.NewGuid():N}.bin");
    await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
    try
    {
        var dl = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
        dl.FirmwarePath = tmp;

        // StartAsync 的预检/上下文/建栈是同步阶段：返回时上下文已冻结。
        var run = ctx.Vm.StartAsync();
        dl.FirmwarePath = null;                 // 运行中改配置

        await run;
        ctx.Vm.Status.Should().Be(FlashStatus.Success);
    }
    finally { File.Delete(tmp); }
}

[Fact]
public async Task Preflight_Failure_Resets_IsFlashing_And_Skips_Factory()
{
    var ctx = Create();
    ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
        .FirmwarePath = @"C:\does-not-exist\fw.bin";

    await ctx.Vm.StartAsync();

    ctx.Vm.IsFlashing.Should().BeFalse();
    ctx.Vm.IsConfigEditable.Should().BeTrue();
    ctx.Factory.Calls.Should().BeEmpty();
}

[Fact]
public async Task Double_Start_Builds_Stack_Once()
{
    var ctx = Create();
    var tmp = Path.Combine(Path.GetTempPath(), $"double_{Guid.NewGuid():N}.bin");
    await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
    try
    {
        ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
            .FirmwarePath = tmp;

        var first = ctx.Vm.StartAsync();
        var second = ctx.Vm.StartAsync();       // 同步占位：第二次直接返回

        ctx.Factory.Calls.Should().ContainSingle();
        await Task.WhenAll(first, second);
    }
    finally { File.Delete(tmp); }
}
```

> 测试类已提供 `Create()` 与 `RecordingFactory`。本任务需把 `RecordingFactory.Build` 的签名改为 `Build(FlashStepSnapshot, CanIdConfig)`，并把 `Calls` 元素类型同步改为 `(FlashStepSnapshot, CanIdConfig)`；另加 `public Action? OnBuild { get; set; }` 并在 `Build` 开头调用，供 Task 5 观察建栈瞬间的 UI 状态。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Start_Uses_Frozen_Profile|FullyQualifiedName~Preflight_Failure_Resets|FullyQualifiedName~Double_Start" --nologo -v q`
Expected: FAIL / 编译失败。

- [ ] **Step 3: 实现**

`StartAsync` 结构改为：

```csharp
[RelayCommand(CanExecute = nameof(CanStart))]
private Task StartAsync()
{
    // 同步占位：第二个 StartAsync 立即返回，不建第二个栈。
    if (Interlocked.Exchange(ref _startGate, 1) == 1) return Task.CompletedTask;
    try
    {
        if (IsFlashing) return Task.CompletedTask;
        IsFlashing = true;                 // 建栈前即进入不可编辑状态
        var runId = Guid.NewGuid();
        var enabled = CurrentProfile.Steps.Where(s => s.IsEnabled).ToList();
        var preflight = FlashPreflightChecker.Check(CurrentProfile, enabled,
            _diagnosticResponseIdProvider(), File.Exists);
        var blockers = preflight.Issues
            .Where(i => i.Severity == PreflightSeverity.Blocker).ToList();
        if (blockers.Count > 0)
        {
            Status = FlashStatus.Failed;
            StatusMessage = string.Join("；", blockers.Select(b =>
                b.StepIndex >= 0 ? $"第 {b.StepIndex + 1} 步 {b.StepName}：{b.Message}" : b.Message));
            return Task.CompletedTask;
        }
        var context = FlashRunContext.Create(runId, enabled.Select(ToSnapshot).ToList(),
            CurrentProfile.FirmwareFiles.Select(f => new FirmwareImageFile(f.Path,
                f.Segments.Select(s => new FirmwareImageSegment(s.StartAddress,
                    System.Collections.Immutable.ImmutableArray.Create(s.Data))).ToList())).ToList(),
            CurrentProfile.FlashDriver is { } drv ? new FlashDriverImage(drv.Path,
                drv.Segments.Select(s => new FirmwareImageSegment(s.StartAddress,
                    System.Collections.Immutable.ImmutableArray.Create(s.Data))).ToList()) : null,
            preflight.FirmwareByStep,
            CurrentProfile.ProgrammingCanId,
            CurrentProfile.AutoResetOnFailure);
        RunContext = context;

        var secStep = context.Steps.FirstOrDefault(s => s.Kind == FlashStepKind.SecurityAccess);
        ISecondaryFlashStack? stack = secStep is not null
            ? _stackFactory.Build(secStep, context.ProgrammingCanId) : null;

        stack?.AttachToRouter();
        Volatile.Write(ref _activeStack, stack);
        _runCts?.Dispose();
        _runCts = new CancellationTokenSource();
        _linkedLifetimeCts?.Dispose();
        _linkedLifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(
            _runCts.Token, _lifetime.ApplicationStopping);
        var ct = _linkedLifetimeCts.Token;
        Status = FlashStatus.Running;
        StatusMessage = "刷写中…";
        TotalSteps = context.Steps.Count;
        CurrentStepIndex = 0;
        NotifyCommandCanExecute();

        var tcs = new TaskCompletionSource<object?>();
        CurrentRunTask = tcs.Task;
        return RunFlashOnceAsync(tcs, context, stack, ct);
    }
    finally
    {
        // 预检失败/建栈前异常也必须复位；正常路径由 RunFlashOnceAsync 的 finally 复位。
        if (CurrentRunTask is null) { IsFlashing = false; NotifyCommandCanExecute(); Interlocked.Exchange(ref _startGate, 0); }
    }
}
```

> 关键点：把 `_startGate` 的释放放在 `RunFlashOnceAsync` 的 `finally`（正常执行路径），预检/建栈前失败在 `StartAsync` 的 `finally` 里释放；用 `CurrentRunTask` 是否已赋值区分两条路径。

新增字段：`private int _startGate;`（0=空闲，1=占用）与 `internal FlashRunContext? RunContext { get; private set; }`（测试可见，运行结束后保留到下一次启动前）。

`RunFlashOnceAsync` 签名改为 `(TaskCompletionSource<object?> tcs, FlashRunContext context, ISecondaryFlashStack? stack, CancellationToken ct)`；内部删除 `LoadAllFirmwareAsync` 与 `CurrentProfile` 读取，改用 `context.FirmwareByStep`、`context.Segments`、`context.FlashDriver`、`context.AutoResetOnFailure`；`CurrentStepIndex` 等仍通过快照列表。

执行调用改为 `var summary = await PipelineExecutor.ExecuteDetailedAsync(driveClient, context.Steps, firmwareResolver, segResolver, context.FlashDriver, context.AutoResetOnFailure, progress, ct)`，把 `summary.Steps`、`summary.AutoReset`、`summary.Outcome`、`summary.Exception` 交给结果组装。`ExecuteDetailedAsync` **不抛步骤异常**：成功、取消、失败都以 `FlashExecutionSummary` 返回；VM 按 `summary.Outcome` 分支（`Cancelled` → 取消状态；`Failed` → 失败状态并取 `summary.Exception`）。

其 `finally` 必须追加两件事：
- `Interlocked.Exchange(ref _startGate, 0);`（正常路径释放启动占位）。
- teardown 包进 try/catch，记录 `FlashTeardownResult`（成功/失败 + 错误文本）；teardown 失败**不得**改写主 `Status`，只在下一次报告与 UI 里显示。

`ISecondaryFlashStackFactory.Build` 第二参改为 `CanIdConfig`；`SecondaryFlashStackFactory.Build` 中 `profile.ProgrammingCanId` 改为参数。

`LoadAllFirmwareAsync` 删除（解析职责已移到预检）；同步删除只被它使用的 `firmwareByPath` 逻辑。

- [ ] **Step 4: 跑定向测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~FlashPanelViewModelTests|FullyQualifiedName~SecondaryFlashStackTests|FullyQualifiedName~UdsWindowTests" --nologo -v q`
Expected: 全绿；失败只允许是旧测试仍在断言"建栈发生在预检之后"——按新语义更新断言。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs \
        src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/ISecondaryFlashStackFactory.cs \
        src/PeakCan.Host.App/Composition/SecondaryFlashStack.cs \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashPanelViewModelTests.cs \
        tests/PeakCan.Host.App.Tests/Composition/SecondaryFlashStackTests.cs
git commit -m "refactor(uds): start flash from a frozen run context"
```

---

### Task 5: 配置编辑门禁

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs`
- Modify: `src/PeakCan.Host.App/Windows/UdsWindow.xaml`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashPanelViewModelTests.cs`

**Interfaces:**
- Produces: `bool IsConfigEditable => !IsFlashing`

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public async Task Config_Is_Not_Editable_At_Build_Time_And_Restored_After()
{
    var ctx = Create();
    var tmp = Path.Combine(Path.GetTempPath(), $"editable_{Guid.NewGuid():N}.bin");
    await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
    try
    {
        ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
            .FirmwarePath = tmp;
        bool editableDuringBuild = true;
        ctx.Factory.OnBuild = () => editableDuringBuild = ctx.Vm.IsConfigEditable;

        await ctx.Vm.StartAsync();

        editableDuringBuild.Should().BeFalse();
        ctx.Vm.IsConfigEditable.Should().BeTrue();
    }
    finally { File.Delete(tmp); }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Config_Is_Not_Editable" --nologo -v q`
Expected: 编译失败。

- [ ] **Step 3: 实现**

VM：

```csharp
public bool IsConfigEditable => !IsFlashing;

partial void OnIsFlashingChanged(bool value)
{
    OnPropertyChanged(nameof(IsConfigEditable));
    NotifyCommandCanExecute();
}
```

（`IsFlashing` 已有 `NotifyCanExecuteChangedFor` 列表，保留；`OnIsFlashingChanged` 不重复生成。）

XAML：刷写配置区最外层容器加 `IsEnabled="{Binding Flash.IsConfigEditable}"`，范围只覆盖配置控件（CAN ID、AutoReset、固件/driver 列表、步骤列表、属性面板、保存/加载），**不包**进度条、状态文本与启动/停止按钮。

- [ ] **Step 4: 跑测试**

Run: 同 Step 2。Expected: PASS。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs \
        src/PeakCan.Host.App/Windows/UdsWindow.xaml \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashPanelViewModelTests.cs
git commit -m "feat(uds): lock flash configuration while a run is active"
```

---

### Task 6: 执行器产出结构化明细

**Files:**
- Modify: `src/PeakCan.Host.Core/Uds/FlashPipeline/PipelineExecutor.cs`
- Test: `tests/PeakCan.Host.Core.Tests/Uds/FlashPipeline/PipelineExecutorTests.cs`

**Interfaces:**
- Consumes: `FlashStepResult`、`FlashExecutionSummary`、`FlashStepException`
- Produces: `static Task<FlashExecutionSummary> ExecuteDetailedAsync(...)`（参数与现有 `ExecuteAsync` 完全一致）；现有 `ExecuteAsync` 保留签名，内部调用后按 summary 复原旧异常契约（见 Step 3）。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public async Task ExecuteDetailed_Records_Step_Timing_And_Success()
{
    var client = new RecordingUdsClient();
    var steps = new[] { Step(FlashStepKind.EcuReset) };

    var summary = await PipelineExecutor.ExecuteDetailedAsync(client, steps,
        _ => null, null, progress: null, ct: default);

    summary.Steps.Should().ContainSingle();
    var s = summary.Steps[0];
    s.Kind.Should().Be(FlashStepKind.EcuReset);
    s.Outcome.Should().Be(FlashRunOutcome.Success);
    s.EndedAt.Should().BeOnOrAfter(s.StartedAt);
    s.Failure.Should().BeNull();
}

[Fact]
public async Task ExecuteDetailed_Nrc_Failure_Returns_Structured_Failure()
{
    var client = new RecordingUdsClient { ThrowOnEcuReset = new UdsNegativeResponseException(0x11, UdsNegativeResponseCode.ConditionsNotCorrect) };
    var steps = new[] { Step(FlashStepKind.EcuReset) };

    var summary = await PipelineExecutor.ExecuteDetailedAsync(client, steps,
        _ => null, null, progress: null, ct: default);

    summary.Outcome.Should().Be(FlashRunOutcome.Failed);
    var failure = summary.Steps.Single(s => s.Outcome == FlashRunOutcome.Failed).Failure!;
    failure.StepIndex.Should().Be(1);
    failure.Service.Should().Be(0x11);
    failure.Nrc.Should().Be((byte)0x22);
    summary.Exception.Should().BeOfType<UdsNegativeResponseException>();
}

[Fact]
public async Task ExecuteDetailed_AutoReset_Failure_Is_Recorded_Not_Swallowed()
{
    var client = new RecordingUdsClient
    {
        ThrowOnEcuReset = new InvalidOperationException("step boom"),
        ThrowOnAutoReset = new IOException("reset boom"),
    };
    var steps = new[] { Step(FlashStepKind.EcuReset) };

    var summary = await PipelineExecutor.ExecuteDetailedAsync(client, steps,
        _ => null, null, profileAutoResetOnFailure: true, progress: null, ct: default);

    summary.AutoReset.Attempted.Should().BeTrue();
    summary.AutoReset.Succeeded.Should().BeFalse();
    summary.AutoReset.Error.Should().Contain("reset boom");
    client.AutoResetAttempts.Should().Be(1);
}
```

> 现有 `RecordingUdsClient` 需补 `ThrowOnAutoReset` 与 `AutoResetAttempts`/`LastAutoResetError`；若没有，直接在测试文件内扩展该 fake。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~ExecuteDetailed" --nologo -v q`
Expected: 编译失败。

- [ ] **Step 3: 实现**

- 新增 `ExecuteDetailedAsync`，主体复制现有 `ExecuteAsync` 循环，增加 `List<FlashStepResult> results`、`FlashAutoResetResult autoReset`、`FlashRunOutcome outcome = Success`、`Exception? failure = null`；退出时返回 `new FlashExecutionSummary(results, autoReset, outcome, failure)`。
- 每步 `var started = DateTimeOffset.UtcNow;`；成功分支追加 `Success` 结果。
- `catch (OperationCanceledException)` 追加 `Cancelled` 结果、置 `outcome = Cancelled` 后跳出循环（不重抛）；`autoReset` 保持未尝试。
- `catch (Exception ex)`：
  - 计算 `service = ServiceFor(step.Kind)`（静态映射：SecurityAccess→0x27、Erase/PreCheck/DependencyCheck/Verify→0x31、DownloadTransfer→0x36、EcuReset→0x11、DtcControl→0x14、CommunicationControl→0x28、FlashDriverDownload→0x36）。
  - 若 `ex is FlashStepException`，直接用作结构化失败；否则构造 `new FlashStepException(i + 1, step.Kind, ex.Message, ex, service, nrc: (ex as UdsNegativeResponseException)?.ResponseCode is { } c ? (byte)c : null)`。
  - 把该 `FlashStepException` 写入 `FlashStepResult.Failure` 与 `FlashExecutionSummary.Exception`，记录失败步骤后**跳出循环**（本方法不抛步骤异常）。
  - 自动复位：尝试成功/失败都写入 `autoReset`，失败原因写 `Error`，**不得**吞掉不记录；仍然不覆盖原始异常。
  - Outcome 分类只看类型，不解消息：`ex is UdsTimeoutException || ex.InnerException is UdsTimeoutException` → `Timeout`，其余 → `Failed`。
- 两处 0x36 包装（`ExecuteDownloadTransferAsync` / `ExecuteFlashDriverDownloadAsync` 内）改为抛 `FlashStepException`，带上 `address` 与 `blockIndex`，`inner` 为 `UdsTransferDataSequenceException` 或原异常，`raw` 取 `(ex as UdsTransferDataSequenceException)?.Raw`。
- 保留现有 `ExecuteAsync` 公共签名：调用 `ExecuteDetailedAsync` 后按 summary 复原旧契约——`Failed` 用 `ExceptionDispatchInfo.Capture(summary.Exception!).Throw()` 抛原始异常；`Cancelled` 抛 `new OperationCanceledException(ct)`；`Success` 正常返回。

- [ ] **Step 4: 跑测试**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~PipelineExecutorTests" --nologo -v q`
Expected: 新增 3 条 PASS，既有用例全 PASS。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.Core/Uds/FlashPipeline/PipelineExecutor.cs \
        tests/PeakCan.Host.Core.Tests/Uds/FlashPipeline/PipelineExecutorTests.cs
git commit -m "feat(uds): emit structured per-step flash results from the executor"
```

---

### Task 7: 当前步骤与失败位置显示

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/UdsDisplayText.cs`（如缺步骤中文名映射则新增 `StepKindText(FlashStepKind)`）
- Modify: `src/PeakCan.Host.App/Windows/UdsWindow.xaml`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashPanelViewModelTests.cs`

**Interfaces:**
- Produces（VM 属性）：
  - `string CurrentStepName`
  - `int FailedStepIndex`（-1 = 无）
  - `string FailedStepName`
  - `FlashFailureInfo? LastFailure`
  - `string FailureDetailText`（如 `"服务 0x36，地址 0x08001000，块 7，NRC 0x73"`）

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public async Task Failure_Populates_Step_Address_Block_And_Nrc()
{
    var ctx = Create();
    var tmp = Path.Combine(Path.GetTempPath(), $"fail_{Guid.NewGuid():N}.bin");
    await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
    try
    {
        var dl = ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer);
        dl.FirmwarePath = tmp;
        dl.MemoryAddress = 0x0800_0000;
        ctx.Factory.ClientOverride = new FailingTransferUdsClient(
            new UdsTransferDataSequenceException(1, 0x99, new byte[] { 0x76, 0x99 }));

        await ctx.Vm.StartAsync();

        ctx.Vm.Status.Should().Be(FlashStatus.Failed);
        ctx.Vm.LastFailure!.BlockIndex.Should().Be(1);
        ctx.Vm.LastFailure.Address.Should().Be(0x0800_0000u);
        ctx.Vm.FailureDetailText.Should().Contain("0x08000000").And.Contain("0x99");
    }
    finally { File.Delete(tmp); }
}

[Fact]
public async Task Success_Clears_Failure_Fields()
{
    var ctx = Create();
    var tmp = Path.Combine(Path.GetTempPath(), $"ok_{Guid.NewGuid():N}.bin");
    await File.WriteAllBytesAsync(tmp, new byte[] { 1, 2, 3, 4 });
    try
    {
        ctx.Vm.CurrentProfile.Steps.Single(s => s.Kind == FlashStepKind.DownloadTransfer)
            .FirmwarePath = tmp;
        await ctx.Vm.StartAsync();
        ctx.Vm.FailedStepIndex.Should().Be(-1);
        ctx.Vm.LastFailure.Should().BeNull();
    }
    finally { File.Delete(tmp); }
}
```

> 需要新增测试替身与注入点：
> - `RecordingFactory.ClientOverride { get; set; }`；`RecordingFlashStack` 增加构造函数，用它替换 `FastPositiveUdsClient`。
> - `FailingTransferUdsClient : UdsClient`：其余方法与 `FastPositiveUdsClient` 相同，`TransferDataAsync` 在第一块抛构造时传入的异常。

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Failure_Populates_Step|FullyQualifiedName~Success_Clears_Failure" --nologo -v q`
Expected: 编译失败。

- [ ] **Step 3: 实现**

VM 新增 `[ObservableProperty]` 字段与 `OnProgress` 扩展：`CurrentStepName = UdsDisplayText.StepKindText(p.CurrentStepKind)`。`RunFlashOnceAsync` 中：

- 开始新一轮时清空 `LastFailure`、`FailedStepIndex = -1`。
- 从 `summary.Steps` 中找 `Outcome == Failed` 的那一步：写 `LastFailure = step.Failure`、`FailedStepIndex = step.StepIndex - 1`、`FailedStepName = UdsDisplayText.StepKindText(step.Kind)`、`FailureDetailText`。
- `summary.Exception` 只用于日志与兜底文案，**不**从中解析地址/NRC。

XAML：状态行下方加一行 `当前步骤 {CurrentStepIndex}/{TotalSteps}：{CurrentStepName}`；失败时（`FailedStepIndex >= 0`）显示 `FailureDetailText`。

- [ ] **Step 4: 跑测试**

Run: 同 Step 2 + `--filter "FullyQualifiedName~FlashPanelViewModelTests"`。Expected: 全绿。

- [ ] **Step 5: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs \
        src/PeakCan.Host.App/ViewModels/Uds/UdsDisplayText.cs \
        src/PeakCan.Host.App/Windows/UdsWindow.xaml \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashPanelViewModelTests.cs
git commit -m "feat(uds): show current and failed flash step with structured detail"
```

---

### Task 8: 刷写报告导出

**Files:**
- Create: `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashReport.cs`（DTO + 工厂）
- Create: `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashReportWriter.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs`
- Modify: `src/PeakCan.Host.App/Windows/UdsWindow.xaml`
- Test: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashReportTests.cs`

**Interfaces:**
- Produces:
  - `sealed record FlashReportFile(string Path, long Size, string Sha256)`
  - `sealed record FlashReportStep(int Index, string Kind, DateTimeOffset StartedAt, DateTimeOffset EndedAt, string Outcome, string? Error)`
  - `sealed record FlashReport(Guid RunId, DateTimeOffset StartedAt, DateTimeOffset EndedAt, string Outcome, IReadOnlyList<FlashReportFile> Firmware, IReadOnlyList<FlashReportStep> Steps, string? FailureDetail, string AutoReset, string Teardown)`
  - `static FlashReport FlashReportFactory.Create(FlashRunContext ctx, FlashRunResult result)`
  - `static string FlashReportWriter.ToJson(FlashReport report)` / `static string FlashReportWriter.ToMarkdown(FlashReport report)`
  - VM：`FlashReport? LastReport { get; }`、`ExportReportCommand`（CanExecute：`LastReport is not null && !IsFlashing`）

**脱敏规则：** `FlashReportFactory` 只读取白名单字段；`FlashReportStep` 不含步骤参数对象；`FailureDetail` 使用 `FlashFailureInfo` 的字段拼装。固件条目逐条来自 `ctx.FirmwareFiles`：路径取 `Path`，大小取各段长度之和，SHA-256 按段顺序拼接数据后计算。

- [ ] **Step 1: 写失败测试**

```csharp
public class FlashReportTests
{
    private static (FlashRunContext Ctx, FlashRunResult Result) SuccessRun()
    {
        var ctx = FlashRunContext.Create(Guid.NewGuid(),
            new[]
            {
                new FlashStepSnapshot
                {
                    Kind = FlashStepKind.SecurityAccess,
                    IsEnabled = true,
                    SecurityMode = SecurityAccessMode.Manual,
                    ManualKeyHex = "A1B2C3D4",
                },
            },
            new[]
            {
                new FirmwareImageFile("fw.hex", new[]
                {
                    new FirmwareImageSegment(0x0800_0000, ImmutableArray.Create<byte>(1, 2, 3)),
                }),
            },
            null, new Dictionary<int, FirmwareImage>(),
            new CanIdConfig { RequestId = 0x714, ResponseId = 0x760 },
            autoResetOnFailure: true);

        var step = new FlashStepResult(1, FlashStepKind.SecurityAccess,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(1),
            FlashRunOutcome.Success, 0x27, null, null, null);
        var result = new FlashRunResult(ctx.RunId, FlashRunOutcome.Success,
            new[] { step }, new FlashAutoResetResult(false, false, null),
            new FlashTeardownResult(true, null));
        return (ctx, result);
    }

    [Fact]
    public void Report_Contains_Whitelisted_Fields_And_No_Key()
    {
        var (ctx, result) = SuccessRun();
        var report = FlashReportFactory.Create(ctx, result);

        var json = FlashReportWriter.ToJson(report);
        var md = FlashReportWriter.ToMarkdown(report);

        json.Should().Contain(ctx.RunId.ToString()).And.Contain("fw.hex");
        json.Should().NotContain("A1B2C3D4");
        md.Should().NotContain("A1B2C3D4");
    }

    [Fact]
    public void Report_Includes_Failure_Address_Block_And_Nrc()
    {
        var (ctx, _) = SuccessRun();
        var failure = new FlashFailureInfo(2, FlashStepKind.DownloadTransfer,
            0x36, 0x0800_1000, 7, 0x73, new byte[] { 0x7F, 0x36, 0x73 }, "wrapped");
        var result = new FlashRunResult(ctx.RunId, FlashRunOutcome.Failed,
            new[] { new FlashStepResult(2, FlashStepKind.DownloadTransfer,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddSeconds(2),
                FlashRunOutcome.Failed, 0x36, 0x0800_1000, 7, failure) },
            new FlashAutoResetResult(true, true, null),
            new FlashTeardownResult(true, null));

        var report = FlashReportFactory.Create(ctx, result);
        report.FailureDetail.Should().Contain("0x08001000").And.Contain("0x73");
        FlashReportWriter.ToMarkdown(report).Should().Contain("0x73");
    }

    [Fact]
    public void Export_Command_Requires_A_Completed_Run()
    {
        var vm = new FlashPanelViewModel(
            Substitute.For<ISecondaryFlashStackFactory>(),
            NullLogger<FlashPanelViewModel>.Instance);
        vm.ExportReportCommand.CanExecute(null).Should().BeFalse();
    }
}
```

- [ ] **Step 2: 跑测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~FlashReportTests" --nologo -v q`
Expected: 编译失败。

- [ ] **Step 3: 实现 DTO / 工厂 / writer**

JSON 用 `System.Text.Json` 默认选项（不引入字符串枚举），Markdown 用表格 + 失败详情段落。工厂计算 SHA-256 时对 `ctx.FirmwareByStep` 的 `Data` 做 `SHA256.HashData`。

- [ ] **Step 4: 接进 VM**

`RunFlashOnceAsync` 的 `finally` 组装 `FlashRunResult`（含 `FlashTeardownResult`；teardown 抛异常时 `Succeeded=false` 且不覆盖主结果），然后 `LastReport = FlashReportFactory.Create(context, runResult)`。`ExportReportCommand` 用 `_fileDialog.ShowSaveDialog("刷写报告 (*.json)|*.json|Markdown (*.md)|*.md", ".json", null)`，按扩展名选择 writer。

- [ ] **Step 5: 跑测试**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~FlashReportTests|FullyQualifiedName~FlashPanelViewModelTests" --nologo -v q`
Expected: 全绿。

- [ ] **Step 6: 提交**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashReport.cs \
        src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashReportWriter.cs \
        src/PeakCan.Host.App/ViewModels/Uds/FlashPipeline/FlashPanelViewModel.cs \
        src/PeakCan.Host.App/Windows/UdsWindow.xaml \
        tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashReportTests.cs
git commit -m "feat(uds): export whitelisted flash report as json or markdown"
```

---

### Task 9: 收尾核对

**Files:**
- Modify: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashPanelViewModelTests.cs`（如仍有旧语义断言）

- [ ] **Step 1: 全量核对本轮涉及的测试类**

Run: `dotnet test tests/PeakCan.Host.Core.Tests/PeakCan.Host.Core.Tests.csproj --filter "FullyQualifiedName~FlashPipeline" --nologo -v q`
Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~FlashPipeline|FullyQualifiedName~UdsWindow" --nologo -v q`
Expected: 全绿。失败必须贴输出定位，不允许改断言绕过。

- [ ] **Step 2: 按 spec 阶段 2 验收标准逐条对照**

- 固件缺失在副栈建立前暴露，消息含具体步骤。
- 预检与执行同一次解析；执行期不再解析或判断 same-addressing。
- 进入 `StartAsync` 即不可编辑；执行只读上下文。
- 失败显示步骤、地址、块号、NRC，来自结构化字段。
- teardown 失败不覆盖主结果。
- 报告可导出 JSON/Markdown，不含密钥、非整对象序列化。

- [ ] **Step 3: 提交**

```bash
git add -A tests/PeakCan.Host.App.Tests/ViewModels/Uds/FlashPipeline/FlashPanelViewModelTests.cs
git commit -m "test(uds): align flash panel tests with the trust-loop semantics"
```
