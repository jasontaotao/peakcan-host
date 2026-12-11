# UDS 离线文件驱动证据（9d）实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 让 UDS 离线报告拥有稳定的文件身份（完整文件 SHA-256），把分析页选中事务发布成 `EvidenceOrigin.UdsOffline` 证据，并能按「结论帧坐标（主键）+ 事务序号（一致性校验）」在同一份报告里定位回去；失败/失效对用户可见，清空不误伤其它视图。

**Architecture:** 文件身份由 loader 在同一 stream 上「先哈希完整原始文件 → rewind → 解析」产生，`UdsOfflineReport.SourceId` 随之为指纹。发布器订阅 `SelectedTransaction`（发布）与 `Report`（只清空），写 `WorkspaceContext`；定位器新增离线分支，与 AI 回跳共用 `UdsOfflineEvidence` 的坐标选择与校验。跨发布者的清空用**引用相等**判定所有权。

**Tech Stack:** .NET 10 / C# / WPF / CommunityToolkit.Mvvm / xUnit + FluentAssertions + NSubstitute。

**Spec:** `docs/superpowers/specs/2026-12-05-workspace-evidence-uds-offline-design.md`（9d，R3，评审 **Ready**）。spec 状态行仍写「未批准」；用户已于 2026-12-05 指示开始编写本计划，但**未批准实施**，也**未授权 commit**。执行时先读本计划，再读 spec 对应章节；spec 是权威，本计划是它的实施论证。

## Global Constraints

- 只跑定向测试，不跑全量；统一命令：`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~<类名>"`。测试不得弹真实对话框、不得打开可见窗口。
- **不 commit / 不 push 到 `main`。** 本计划的用户规则是「commit / push 只在我说要的时候做」。若采用 subagent-driven 执行，任务级 commit 只允许发生在隔离 worktree 的 feature 分支上；合并与推送必须等用户明确指示。
- 禁止静默降级：异常要么处理并给用户可见出口，要么结构化上报；不得 `catch { }` 后继续。
- 不修改 workspace schema、不写 `sharedEvidence`、不实现 9e/9f 的任何内容。本计划只验收「同进程、同报告」的发布与定位。
- 不改变 `.tmtrace` bundle 格式；不改变 AI Handoff 的交互协议。
- 中文注释用于业务语义；英文注释用于技术 API / 协议字段。
- 提交信息用 `feat(workspace): ...` / `fix(workspace): ...` / `test(workspace): ...`。
- 反向验证一行只注入一个生产破坏，RED 必须来自行为断言；改完必须恢复原代码并复跑确认 GREEN。

## Review Focus

| # | 高风险输入/条件 | 合理预期 | 钉住它的测试 |
|---|---|---|---|
| 1 | BLF 文件里存在 parser 不消费的字节（对象间填充、尾部残片、被跳过的区域） | 指纹仍必须随这些字节变化，且等于生产 `Sha256WorkspaceContentHasher` 的整文件哈希 | `Load_Blf_Fingerprint_Matches_Workspace_Hasher` / `Load_Blf_Tail_Bytes_Change_Fingerprint` |
| 2 | 同一文件换分析配置（通道 / 请求响应 ID）后重新分析 | 事务序号会变；定位必须以坐标为主键，序号不一致时明确失败，不得按旧序号猜一行 | `Locate_Offline_Evidence_Rejects_Index_Coordinate_Mismatch` / `AI_Link_Rejects_Old_Index_When_Coordinates_Differ` |
| 3 | 滚动处理器抛异常（视图正在重建 / 已关闭） | 不得留下「后台选中 + 共享证据已更新」的假状态：旧选中保留、旧证据保留、筛选恢复、明确报错 | `Locate_Offline_Evidence_Scroll_Exception_Does_Not_Commit_Selection` |
| 4 | 离线证据与实时 Trace 恰有同 ID/通道/微秒的帧 | 离线证据绝不落到实时 Trace；失败文案只出现在 UDS 离线页 | `Locate_Offline_Evidence_Never_Falls_Back_To_Trace` |
| 5 | 报告里多条事务锚在同一帧（重复坐标） | 用序号消歧；序号也不能唯一确定时明确失败，不得任选一条 | `Locate_Offline_Evidence_Uses_Index_To_Disambiguate_Duplicate_Coordinates` / `..._Ambiguous_Candidates_Rejected` |

## File Structure

**新增：**

- `src/PeakCan.Host.App/Workspace/Context/UdsOfflineEvidence.cs` — 锚点帧坐标选择、坐标匹配、`UdsOffline` 证据不变量校验。发布器 / 定位器 / AI 锚点三方共用，禁止各写一份。
- `src/PeakCan.Host.App/Workspace/Context/UdsOfflineSelectionPublisher.cs` — 离线分析页选中 → 共享证据。
- `tests/PeakCan.Host.App.Tests/Workspace/Context/UdsOfflineEvidenceTests.cs`
- `tests/PeakCan.Host.App.Tests/Workspace/Context/SelectionOwnershipTests.cs` — 三个发布者的清空所有权。
- `tests/PeakCan.Host.App.Tests/Workspace/Context/UdsOfflineSelectionPublisherTests.cs`
- `tests/PeakCan.Host.App.Tests/Workspace/Context/EvidenceLocatorOfflineTests.cs`

**修改（生产）：**

- `src/PeakCan.Host.App/Services/Uds/IUdsOfflineTraceLoader.cs` — `UdsOfflineTraceLoadResult.SourceFingerprint`。
- `src/PeakCan.Host.App/Services/Uds/UdsOfflineTraceLoader.cs` — 同一 stream hash → rewind → parse；绝对路径。
- `src/PeakCan.Host.App/ViewModels/Uds/UdsLogAnalysisViewModel.cs` — SourceId 用指纹、SourcePath 绝对化；`LocateFailureText` / `EvidenceStaleText`；`TrySelectTransaction` 先滚动后提交；`BuildUdsAnchor`、`resourceFingerprint`。
- `src/PeakCan.Host.App/Workspace/Context/EvidenceRef.cs`、`EvidenceOrigin.cs` — 模型扩展。
- `src/PeakCan.Host.App/Workspace/Context/WorkspaceContext.cs` — `ClearSelectedEvidenceIfOwned`。
- `src/PeakCan.Host.App/Workspace/Context/TraceSelectionPublisher.cs`、`SignalSelectionPublisher.cs` — 记录并只清自有证据。
- `src/PeakCan.Host.App/Workspace/Context/EvidenceLocator.cs` — 离线分支、失败/失效出口、清空联动。
- `src/PeakCan.Host.App/ViewModels/Ai/EvidenceLinkResolver.cs` — `ResolveUds` 走坐标校验。
- `src/PeakCan.Host.App/Views/UdsLogAnalysisView.xaml` — 两条横幅。
- `src/PeakCan.Host.App/AppShell.xaml.cs` — 构造 / 释放 publisher，定位器接 UDS VM。
- `src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs` — 注入 publisher 的 logger。

**修改（测试）：** 见 Task 1/2/5/6/7/8 的 Files 列表。

---

### Task 1: 加载器产出完整文件指纹

**Files:**
- Modify: `src/PeakCan.Host.App/Services/Uds/IUdsOfflineTraceLoader.cs`
- Modify: `src/PeakCan.Host.App/Services/Uds/UdsOfflineTraceLoader.cs`
- Modify: `tests/PeakCan.Host.App.Tests/Services/UdsOfflineFixtures.cs`（加指纹常量）
- Modify: `tests/PeakCan.Host.App.Tests/Services/UdsOfflineTraceLoaderTests.cs`
- Modify（机械迁移，仅补第三参数）：
  - `tests/PeakCan.Host.App.Tests/Workspace/UdsOfflineSourceTrackerTests.cs`
  - `tests/PeakCan.Host.App.Tests/ViewModels/AppShellViewModelTests.cs`
  - `tests/PeakCan.Host.App.Tests/ViewModels/Ai/EvidenceLinkResolverTests.cs`
  - `tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsLogAnalysisConclusionSummaryTests.cs`
  - `tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsLogAnalysisFunctionalAddressTests.cs`
  - `tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsLogAnalysisViewModelTests.cs`
  - `tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsLogHandoffTests.cs`
  - `tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsTransactionRevealTests.cs`

**Interfaces:**
- Consumes: `WorkspaceFingerprint.Format(byte[])`、`Sha256WorkspaceContentHasher`（`PeakCan.Host.App.Workspace.Recovery`）。
- Produces: `UdsOfflineTraceLoadResult(IReadOnlyList<ReplayFrame> Frames, string Format, string SourceFingerprint)`；`UdsOfflineTraceLoadResult.SourceFingerprint` 是 `sha256:<64 lowercase hex>`。测试常量 `UdsOfflineFixtures.FingerprintA` / `FingerprintB` / `Fingerprint(char)`。

- [ ] **Step 1: 写失败的加载器测试**

在 `tests/PeakCan.Host.App.Tests/Services/UdsOfflineFixtures.cs` 顶部（`internal static class UdsOfflineFixtures` 内）加：

```csharp
/// <summary>合法指纹（sha256: + 64 位小写十六进制），互异且可读。</summary>
public static string Fingerprint(char c) => "sha256:" + new string(c, 64);

public static readonly string FingerprintA = Fingerprint('a');
public static readonly string FingerprintB = Fingerprint('b');
```

在 `UdsOfflineTraceLoaderTests.cs` 里加（保留既有测试；文件顶部补
`using System.Text;` 与 `using PeakCan.Host.App.Workspace.Recovery;`）：

```csharp
private const string AscOneFrame =
    "date Mon Nov 26 10:00:00 2026\n" +
    " 0.000 1  7E0             Rx   d 3 02 10 01\n";

/// <summary>
/// 最小可解析 BLF：LOGG + 140 字节 FileStatistics + 1 字节对象间填充 +
/// 一个 CAN_MESSAGE 对象。填充字节会命中 parser 的「读 4 字节、回退 3 字节」
/// 扫描，因此可以区分「整文件哈希」与「解析器读到的字节流哈希」。
/// </summary>
private static byte[] MinimalBlf()
{
    using var ms = new MemoryStream();
    using var writer = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
    writer.Write(Encoding.ASCII.GetBytes("LOGG"));
    writer.Write(new byte[140]);          // FileStatistics（FileHeaderSize = 144）
    writer.Write((byte)0x00);             // 对象间填充
    writer.Write(Encoding.ASCII.GetBytes("LOBJ"));
    writer.Write((ushort)32);             // header_size
    writer.Write((ushort)1);              // header_version
    writer.Write((uint)48);               // object_size = 32 header + 16 body
    writer.Write((uint)1);                // object_type = CAN_MESSAGE
    writer.Write((uint)0);                // object_flags
    writer.Write((ushort)0);              // client_index
    writer.Write((ushort)0);              // reserved
    writer.Write((ulong)0);               // timestamp
    writer.Write((ushort)1);              // channel
    writer.Write((byte)0);                // flags
    writer.Write((byte)8);                // dlc
    writer.Write((uint)0x7E0);            // frame id
    writer.Write(new byte[8]);            // data
    writer.Flush();
    return ms.ToArray();
}

[Fact]
public async Task Load_Returns_Full_File_Sha256_Matching_WorkspaceHasher()
{
    var path = TempPath(".asc");
    await File.WriteAllTextAsync(path, AscOneFrame);

    var result = await new UdsOfflineTraceLoader().LoadAsync(path);
    var expected = await new Sha256WorkspaceContentHasher().ComputeAsync(path);

    result.SourceFingerprint.Should().Be(expected,
        "指纹必须与 9b 工作区哈希器同口径：完整原始文件字节");
    WorkspaceFingerprint.IsValid(result.SourceFingerprint).Should().BeTrue();
}

[Fact]
public async Task Load_Blf_Fingerprint_Matches_Workspace_Hasher()
{
    var path = TempPath(".blf");
    await File.WriteAllBytesAsync(path, MinimalBlf());

    var result = await new UdsOfflineTraceLoader().LoadAsync(path);
    var expected = await new Sha256WorkspaceContentHasher().ComputeAsync(path);

    result.Frames.Should().ContainSingle();
    result.SourceFingerprint.Should().Be(expected,
        "BLF 的扫描循环会重复读对象间填充；按「解析器读到的字节」哈希会得到不同值");
}

[Fact]
public async Task Load_Blf_Tail_Bytes_Change_Fingerprint()
{
    var path = TempPath(".blf");
    var bytes = MinimalBlf();
    await File.WriteAllBytesAsync(path, bytes);
    var before = await new UdsOfflineTraceLoader().LoadAsync(path);

    await File.WriteAllBytesAsync(path, [.. bytes, 0x11, 0x22, 0x33]);
    var after = await new UdsOfflineTraceLoader().LoadAsync(path);

    after.Frames.Should().Equal(before.Frames, "尾部残片不参与解析，帧必须完全相同");
    after.SourceFingerprint.Should().NotBe(before.SourceFingerprint,
        "指纹覆盖完整文件，不能只哈希解析出来的帧数据");
}

[Fact]
public async Task Load_Returns_Content_Fingerprint_Stable_Across_Paths()
{
    var first = TempPath(".asc");
    var second = TempPath(".asc");
    await File.WriteAllTextAsync(first, AscOneFrame);
    File.Copy(first, second, overwrite: true);

    var loader = new UdsOfflineTraceLoader();

    (await loader.LoadAsync(first)).SourceFingerprint
        .Should().Be((await loader.LoadAsync(second)).SourceFingerprint,
            "同一内容换路径仍是同一源");
}

[Fact]
public async Task Load_Changed_Content_Changes_Fingerprint()
{
    var path = TempPath(".asc");
    await File.WriteAllTextAsync(path, AscOneFrame);
    var loader = new UdsOfflineTraceLoader();
    var before = await loader.LoadAsync(path);

    await File.WriteAllTextAsync(path, AscOneFrame + " 0.001 1  7E8             Rx   d 2 50 01\n");
    var after = await loader.LoadAsync(path);

    after.Frames.Should().HaveCount(2);
    after.SourceFingerprint.Should().NotBe(before.SourceFingerprint);
}
```

- [ ] **Step 2: 跑测试确认 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsOfflineTraceLoaderTests"`
Expected: 编译失败（`UdsOfflineTraceLoadResult` 没有 `SourceFingerprint`）。这是预期的 RED。

- [ ] **Step 3: 扩展结果记录**

`IUdsOfflineTraceLoader.cs`：

```csharp
/// <summary>
/// <see cref="Format"/> is the source format name ("ASC" / "BLF").
/// <see cref="SourceFingerprint"/> is the SHA-256 of the complete original file
/// in <c>sha256:&lt;64 lowercase hex&gt;</c> form — the same form the workspace
/// content hasher produces.
/// </summary>
public sealed record UdsOfflineTraceLoadResult(
    IReadOnlyList<ReplayFrame> Frames,
    string Format,
    string SourceFingerprint);
```

- [ ] **Step 4: 实现 loader**

`UdsOfflineTraceLoader.cs` 顶部加 `using System.Security.Cryptography;` 与 `using PeakCan.Host.App.Workspace.Recovery;`，`LoadAsync` 改为：

```csharp
public async Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
{
    if (string.IsNullOrWhiteSpace(path))
        throw new UdsOfflineLoadException("未选择日志文件。");

    string fullPath;
    try
    {
        fullPath = Path.GetFullPath(path);
    }
    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
    {
        throw new UdsOfflineLoadException($"路径无效：{ex.Message}");
    }

    if (!File.Exists(fullPath))
        throw new UdsOfflineLoadException($"文件不存在：{fullPath}");

    var length = new FileInfo(fullPath).Length;
    if (length > _options.MaxFileSizeBytes)
        throw new UdsOfflineLoadException(
            $"文件 {length:N0} 字节超过上限 {_options.MaxFileSizeBytes:N0} 字节（默认上限 200 MB）。");

    var extension = Path.GetExtension(fullPath).ToLowerInvariant();
    if (extension is not (".asc" or ".blf"))
        throw new UdsOfflineLoadException($"不支持的日志格式：{extension}（仅支持 .asc / .blf）");

    try
    {
        await using var stream = File.OpenRead(fullPath);

        // 指纹必须覆盖完整原始文件：BLF parser 会 seek/回退/跳对象，用「解析器
        // 读到的字节」算哈希会漏掉被跳过的区域。同一 stream 先哈希再 rewind 再
        // 解析，避免「指纹属于一次打开、帧属于另一次打开」。
        string fingerprint;
        using (var sha = SHA256.Create())
        {
            var hash = await sha.ComputeHashAsync(stream, ct).ConfigureAwait(false);
            fingerprint = WorkspaceFingerprint.Format(hash);
        }

        stream.Position = 0;
        var frames = extension == ".asc"
            ? await AscParser.ParseAsync(stream, _options, logger: null, ct).ConfigureAwait(false)
            : await BlfParser.ParseAsync(stream, _options, logger: null, ct).ConfigureAwait(false);

        return new(frames, extension == ".asc" ? "ASC" : "BLF", fingerprint);
    }
    catch (ReplayFormatException ex)
    {
        throw new UdsOfflineLoadException($"日志格式无法解析：{ex.Message}");
    }
    catch (ReplayLoadException ex)
    {
        throw new UdsOfflineLoadException($"读取日志失败：{ex.Message}");
    }
}
```

- [ ] **Step 5: 机械迁移测试假 loader**

所有 `new UdsOfflineTraceLoadResult(frames, "ASC")` 补第三参数：

- 固定单份日志的 fake：`new UdsOfflineTraceLoadResult(frames, "ASC", UdsOfflineFixtures.FingerprintA)`。
- `UdsOfflineSourceTrackerTests.MapLoader`（Task 2 会改成按路径返回不同指纹）：本步先 `FingerprintA`，并加 `using PeakCan.Host.App.Tests.Services;`。
- `UdsLogAnalysisViewModelTests.StagedLoader` / `FakeLoader` 同上。
- `AppShellViewModelTests.NoopTraceLoader`、`EvidenceLinkResolverTests.StubLoader`、`UdsLogHandoffTests.StubLoader`、`UdsTransactionRevealTests.StubLoader`、`UdsLogAnalysisConclusionSummaryTests.StubLoader`、`UdsLogAnalysisFunctionalAddressTests.StubLoader` 同上。
- `AppShellDockShellTests` 只用 `Substitute.For<IUdsOfflineTraceLoader>()`，无需改。

- [ ] **Step 6: 跑测试确认 GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsOfflineTraceLoaderTests"`
Expected: 全部 PASS。

- [ ] **Step 7: 反向验证 R2 / R3**

R2：把 loader 里 `fingerprint = WorkspaceFingerprint.Format(hash);` 换成 `fingerprint = "sha256:" + length.ToString("x") + extension;`（或任何非整文件哈希）。复跑 `Load_Returns_Full_File_Sha256_Matching_WorkspaceHasher` 与 `Load_Blf_Fingerprint_Matches_Workspace_Hasher`，两条必须 RED（与生产 hasher 不等）。恢复。

R3：把指纹计算改成「只拼已解析帧的 payload 哈希」（例如先解析、再 `SHA256.HashData(frames.SelectMany(f => f.Data).ToArray())`）。复跑 `Load_Blf_Tail_Bytes_Change_Fingerprint`，必须 RED（尾部变化不改变指纹）。恢复并复跑确认 GREEN。

- [ ] **Step 8: Commit（仅在 worktree feature 分支上，且执行方式允许时）**

```bash
git add src/PeakCan.Host.App/Services/Uds tests/PeakCan.Host.App.Tests
git commit -m "feat(workspace): fingerprint uds offline logs over the whole file"
```

---

### Task 2: 分析页使用指纹与规范化绝对路径

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/UdsLogAnalysisViewModel.cs:837-944`
- Modify: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsLogAnalysisViewModelTests.cs:214`
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/UdsOfflineSourceTrackerTests.cs`
- Test: 同文件新增两个用例（见 Step 1）

**Interfaces:**
- Consumes: `UdsOfflineTraceLoadResult.SourceFingerprint`（Task 1）。
- Produces: `UdsOfflineReport.SourceId` 是 `sha256:` 指纹；`UdsOfflineReport.SourcePath` 是 `Path.GetFullPath` 后的绝对路径。`UdsOfflineSourceTracker` 与 AI Handoff 自动获得稳定身份（不新增字段）。

- [ ] **Step 1: 写失败的测试**

`UdsOfflineSourceTrackerTests.cs`：把 `MapLoader` 改为按路径返回指纹，并把断言里的 `"A.asc"` / `"B.asc"` 换成指纹：

```csharp
private sealed class MapLoader : IUdsOfflineTraceLoader
{
    public Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
    {
        if (path.Contains("bad", StringComparison.Ordinal))
            throw new UdsOfflineLoadException("fixture: unreadable");
        var fingerprint = path.Contains("B", StringComparison.OrdinalIgnoreCase)
            ? UdsOfflineFixtures.FingerprintB
            : UdsOfflineFixtures.FingerprintA;
        return Task.FromResult(new UdsOfflineTraceLoadResult(Frames, "ASC", fingerprint));
    }
}
```

断言迁移：

- `context.Unresolved.Should().Contain("A.asc")` → `.Contain(UdsOfflineFixtures.FingerprintA)`
- `NotContain("B.asc")` → `.NotContain(UdsOfflineFixtures.FingerprintB)`
- `Report() with { SourceId = "A.asc" }` → `.Contain(UdsOfflineFixtures.FingerprintA)`

新增：

```csharp
[Fact]
public async Task Analyze_Report_SourceId_Is_Fingerprint_Not_FileName()
{
    var vm = NewVm(new MapLoader());
    await AnalyzeAsync(vm, "A.asc");

    vm.Report!.SourceId.Should().Be(UdsOfflineFixtures.FingerprintA,
        "SourceId 必须是内容指纹；文件名换目录就会错位");
    vm.Report.SourceId.Should().NotBe(Path.GetFileName("A.asc"));
}

[Fact]
public async Task Analyze_Uses_Normalized_Absolute_SourcePath()
{
    var vm = NewVm(new MapLoader());
    await AnalyzeAsync(vm, "A.asc");

    vm.Report!.SourcePath.Should().Be(Path.GetFullPath("A.asc"));
    Path.IsPathFullyQualified(vm.Report.SourcePath).Should().BeTrue();
}

[Fact]
public async Task UdsOfflineSourceTracker_Same_Content_Different_Path_Stays_Resolved()
{
    var context = new WorkspaceContext();
    var vm = NewVm(new MapLoader());
    var tracker = new UdsOfflineSourceTracker(context, vm);

    await AnalyzeAsync(vm, "first.asc");
    await AnalyzeAsync(vm, "second.asc");

    context.Unresolved.Should().BeEmpty("同一内容换路径仍是同一源，不得判失效");
    tracker.Dispose();
}

[Fact]
public async Task UdsOfflineSourceTracker_Changed_Content_Marks_Old_Source_Unresolved()
{
    var context = new WorkspaceContext();
    var vm = NewVm(new ChangedContentLoader());
    var tracker = new UdsOfflineSourceTracker(context, vm);

    await AnalyzeAsync(vm, "same.asc");   // FingerprintA
    await AnalyzeAsync(vm, "same.asc");   // FingerprintB

    context.Unresolved.Should().Contain(UdsOfflineFixtures.FingerprintA);
    context.Unresolved.Should().NotContain(UdsOfflineFixtures.FingerprintB);
    tracker.Dispose();
}

private sealed class ChangedContentLoader : IUdsOfflineTraceLoader
{
    private int _calls;

    public Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
        => Task.FromResult(new UdsOfflineTraceLoadResult(
            Frames, "ASC",
            _calls++ == 0 ? UdsOfflineFixtures.FingerprintA : UdsOfflineFixtures.FingerprintB));
}
```

`UdsLogAnalysisViewModelTests.cs:214`：`SourcePath.Should().Be("fast.asc")` → `SourcePath.Should().Be(Path.GetFullPath("fast.asc"))`。

- [ ] **Step 2: 跑测试确认 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsOfflineSourceTrackerTests|FullyQualifiedName~UdsLogAnalysisViewModelTests"`
Expected: 新用例 FAIL（`SourceId` 仍是文件名、`SourcePath` 仍是相对路径）。

- [ ] **Step 3: 实现**

`UdsLogAnalysisViewModel.AnalyzeAsync`：

```csharp
var path = FilePath;

string fullPath;
try
{
    fullPath = Path.GetFullPath(path);
}
catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
{
    // 非法路径必须结构化失败，不能把异常留给 WPF 未处理异常处理器。
    Status = "路径无效：" + ex.Message;
    return;
}

...
var (frames, channels) = await Task.Run(async () =>
{
    var result = await _loader.LoadAsync(fullPath, cts.Token).ConfigureAwait(false);
    ...
}).ConfigureAwait(true);
...
var request = new UdsOfflineAnalysisRequest(
    Guid.NewGuid(),
    frames.SourceFingerprint,
    fullPath,
    frames.Frames,
    address,
    SnapshotDiagnostics(),
    EngineVersion());
```

`frames` 这个元组名现在指 `UdsOfflineTraceLoadResult`（既有代码就是如此），`frames.Frames` / `frames.SourceFingerprint` 都可读。

- [ ] **Step 4: 跑测试确认 GREEN**

Run: 同 Step 2，再加 `--filter "FullyQualifiedName~UdsLogHandoffTests"`
Expected: 全部 PASS（`UdsLogHandoffTests` 断言 `evidence.SourceId == Report.SourceId`，随指纹自动成立）。

- [ ] **Step 5: 反向验证 R1**

把 `new UdsOfflineAnalysisRequest(...)` 的第二参数改回 `Path.GetFileName(path)`。复跑 `Analyze_Report_SourceId_Is_Fingerprint_Not_FileName`，必须 RED（`SourceId` 不以 `sha256:` 开头）。恢复。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/UdsLogAnalysisViewModel.cs tests/PeakCan.Host.App.Tests
git commit -m "feat(uds): identify offline reports by file fingerprint and absolute path"
```

---

### Task 3: 证据模型扩展、共享坐标 helper、清空所有权

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Context/UdsOfflineEvidence.cs`
- Create: `tests/PeakCan.Host.App.Tests/Workspace/Context/UdsOfflineEvidenceTests.cs`
- Create: `tests/PeakCan.Host.App.Tests/Workspace/Context/SelectionOwnershipTests.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Context/EvidenceOrigin.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Context/EvidenceRef.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Context/WorkspaceContext.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Context/TraceSelectionPublisher.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Context/SignalSelectionPublisher.cs`

**Interfaces:**
- Produces:
  - `EvidenceOrigin.UdsOffline`
  - `EvidenceRef(..., EvidenceOrigin Origin = Trace, int? TransactionIndex = null)`
  - `UdsOfflineCoordinate(ushort ChannelHandle, ulong TimestampMicroseconds, uint FrameIdRaw, bool IsExtended)`
  - `UdsOfflineEvidence.ViewInstanceId == "uds.logAnalysis"`
  - `UdsOfflineEvidence.CoordinateOf(UdsOfflineReport, UdsOfflineTransaction) -> UdsOfflineCoordinate?`
  - `UdsOfflineEvidence.FindByCoordinate(UdsOfflineReport, UdsOfflineCoordinate) -> IReadOnlyList<UdsOfflineTransaction>`
  - `UdsOfflineEvidence.IsValid(EvidenceRef) -> bool`
  - `UdsOfflineEvidence.ToMicroseconds(double) -> ulong?`
  - `WorkspaceContext.ClearSelectedEvidenceIfOwned(EvidenceRef? ownerPublished)`

- [ ] **Step 1: 写失败测试**

`UdsOfflineEvidenceTests.cs`（新文件）：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.Host.Core.Analysis.Uds;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

public sealed class UdsOfflineEvidenceTests
{
    private static readonly UdsOfflinePdu Request = Pdu(UdsDirectionRole.Request, 0, 0x22, 0xF1, 0x90);
    private static readonly UdsOfflinePdu Response = Pdu(UdsDirectionRole.Response, 1, 0x62, 0xF1, 0x90);

    private static UdsOfflinePdu Pdu(UdsDirectionRole role, int index, params byte[] payload)
        => new(role, payload, index * 0.1, index * 0.1, index, index, new[] { index },
            false, true, Array.Empty<string>());

    private static UdsOfflinePdu At(UdsOfflinePdu pdu, int evidenceIndex, double timestamp)
        => pdu with
        {
            FirstEvidenceIndex = evidenceIndex,
            LastEvidenceIndex = evidenceIndex,
            FirstTimestamp = timestamp,
            LastTimestamp = timestamp,
        };

    private static UdsFrameEvidence Frame(int index, double timestamp, uint id)
        => new(index, timestamp, 1, id, false, null, UdsFrameClass.MatchedDiagnostic, null,
            "SingleFrame", 3, new byte[] { 1, 2, 3 });

    private static UdsOfflineReport Report(
        params UdsOfflineTransaction[] transactions)
        => UdsOfflineFixtures.Report() with
        {
            SourceId = UdsOfflineFixtures.FingerprintA,
            Evidence = new[] { Frame(0, 0.1, 0x7E0), Frame(1, 0.2, 0x7E8) },
            Transactions = transactions,
        };

    private static UdsOfflineTransaction Transaction(
        UdsFinalKind kind, UdsOfflinePdu request, params UdsOfflinePdu[] responses)
        => new(request, responses, kind, 0, null, false, false, false, Array.Empty<string>()) { Index = 1 };

    [Fact]
    public void Positive_Transaction_Anchors_On_The_Final_Response_Frame()
    {
        var tx = Transaction(UdsFinalKind.Positive, At(Request, 0, 0.1), At(Response, 1, 0.2));

        var coordinate = UdsOfflineEvidence.CoordinateOf(Report(tx), tx);

        coordinate.Should().Be(new UdsOfflineCoordinate(1, 200_000, 0x7E8, false));
    }

    [Fact]
    public void Negative_Transaction_Anchors_On_The_Final_Response_Frame()
    {
        var tx = Transaction(UdsFinalKind.Negative, At(Request, 0, 0.1), At(Response, 1, 0.2));

        UdsOfflineEvidence.CoordinateOf(Report(tx), tx)
            .Should().Be(new UdsOfflineCoordinate(1, 200_000, 0x7E8, false));
    }

    [Fact]
    public void Unclosed_Transaction_Anchors_On_The_Request_Frame()
    {
        var tx = Transaction(UdsFinalKind.None, At(Request, 0, 0.1));

        UdsOfflineEvidence.CoordinateOf(Report(tx), tx)
            .Should().Be(new UdsOfflineCoordinate(1, 100_000, 0x7E0, false),
                "没有结论帧时请求帧是事务锚点；它永远存在");
    }

    [Fact]
    public void Suppressed_Transaction_Anchors_On_The_Request_Frame()
    {
        var tx = Transaction(UdsFinalKind.Suppressed, At(Request, 0, 0.1));

        UdsOfflineEvidence.CoordinateOf(Report(tx), tx)
            .Should().Be(new UdsOfflineCoordinate(1, 100_000, 0x7E0, false));
    }

    [Fact]
    public void A_Missing_Anchor_Frame_Is_Not_A_Coordinate()
    {
        var tx = Transaction(UdsFinalKind.None, At(Request, 99, 0.1));

        UdsOfflineEvidence.CoordinateOf(Report(tx), tx).Should().BeNull(
            "报告里没有该证据帧时不得编造坐标");
    }

    [Fact]
    public void A_Non_Finite_Timestamp_Is_Not_A_Coordinate()
    {
        var tx = Transaction(UdsFinalKind.None, At(Request, 0, double.NaN));

        UdsOfflineEvidence.CoordinateOf(Report(tx), tx).Should().BeNull();
        UdsOfflineEvidence.ToMicroseconds(-1).Should().BeNull();
        UdsOfflineEvidence.ToMicroseconds(double.PositiveInfinity).Should().BeNull();
    }

    [Fact]
    public void IsValid_Requires_Fingerprint_Index_View_And_Frame_Fields()
    {
        var ok = new EvidenceRef(
            UdsOfflineFixtures.FingerprintA, 1, 200_000, UdsOfflineEvidence.ViewInstanceId,
            FrameIdRaw: 0x7E8, FrameIsExtended: false,
            Origin: EvidenceOrigin.UdsOffline, TransactionIndex: 2);

        UdsOfflineEvidence.IsValid(ok).Should().BeTrue();
        UdsOfflineEvidence.IsValid(ok with { SourceId = "A.asc" }).Should().BeFalse();
        UdsOfflineEvidence.IsValid(ok with { TransactionIndex = null }).Should().BeFalse();
        UdsOfflineEvidence.IsValid(ok with { TransactionIndex = 0 }).Should().BeFalse();
        UdsOfflineEvidence.IsValid(ok with { ViewInstanceId = "uds.offline" }).Should().BeFalse();
        UdsOfflineEvidence.IsValid(ok with { FrameIdRaw = null }).Should().BeFalse();
        UdsOfflineEvidence.IsValid(ok with { FrameIsExtended = null }).Should().BeFalse();
        UdsOfflineEvidence.IsValid(ok with { Origin = EvidenceOrigin.Uds }).Should().BeFalse();
    }

    [Fact]
    public void FindByCoordinate_Returns_All_Transactions_Anchored_On_The_Same_Frame()
    {
        var first = Transaction(UdsFinalKind.None, At(Request, 0, 0.1)) with { Index = 1 };
        var second = Transaction(UdsFinalKind.None, At(Request, 0, 0.1)) with { Index = 2 };
        var report = Report(first, second);

        var matches = UdsOfflineEvidence.FindByCoordinate(
            report, new UdsOfflineCoordinate(1, 100_000, 0x7E0, false));

        matches.Select(t => t.Index).Should().Equal(1, 2);
    }
}
```

注意：`UdsOfflinePdu` 是 positional record，`Timestamp` 属性在位置 3；`with { Timestamp = ... }` 可用。若 `FirstEvidenceIndex` 是 init 属性则 `with` 也能改；两者都是主构造参数，`with` 均可用。

`SelectionOwnershipTests.cs`（新文件）：

```csharp
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.Workspace.Context;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

/// <summary>
/// 清空所有权：本地选中变 null 只能清掉自己发布的证据。
/// Trace 与 Signal 共用同一个实时 SourceId——按 SourceId 判所有权会误清对方。
/// </summary>
public sealed class SelectionOwnershipTests
{
    private static TraceEntry Entry(uint id, ulong micros)
        => new()
        {
            Timestamp = Timestamp.FromMicroseconds(micros),
            Channel = new ChannelId(1),
            Id = new CanId(id, FrameFormat.Standard),
            Dlc = 1,
            DataHex = "01",
            Data = new byte[] { 0x01 },
        };

    private static (WorkspaceContext Context, TraceSelectionPublisher Trace,
        SignalSelectionPublisher Signal, TraceViewModel TraceVm, SignalViewModel SignalVm) Rig()
    {
        var context = new WorkspaceContext();
        var traceVm = new TraceViewModel();
        var signalVm = new SignalViewModel();
        signalVm.Latest.Add(new SignalEntry
        {
            Message = "M1", Signal = "S1",
            ChannelHandle = 1, TimestampMicroseconds = 1_000_000,
            FrameIdRaw = 0x100, FrameIsExtended = false,
        });
        signalVm.FilteredSignals.Add(signalVm.Latest[0]);

        // 两个发布者共用同一个 provider 实例 → Current 自然相同，
        // 这正是生产事实：Trace 与 Signal 共享一个实时会话 SourceId。
        var provider = new EvidenceSourceIdProvider();
        provider.BeginSession();

        return (context,
            new TraceSelectionPublisher(context, traceVm, provider, "trace"),
            new SignalSelectionPublisher(context, signalVm, provider, "signal.data"),
            traceVm, signalVm);
    }

    [Fact]
    public void Clear_TraceSelection_Does_Not_Clear_Signal_Evidence()
    {
        var (context, trace, signal, traceVm, signalVm) = Rig();
        traceVm.SelectedEntry = Entry(0x100, 1_000_000);
        signalVm.SelectedSignalKey = ("M1", "S1");

        var signalEvidence = context.SelectedEvidence;
        signalEvidence!.Origin.Should().Be(EvidenceOrigin.Signal, "前提：context 当前持有 Signal 证据");

        traceVm.SelectedEntry = null;

        context.SelectedEvidence.Should().BeSameAs(signalEvidence,
            "Trace 清空不得清掉 Signal 的证据——两者 SourceId 相同，只能按发布实例判所有权");
    }

    [Fact]
    public void Clear_SignalSelection_Does_Not_Clear_Trace_Evidence()
    {
        var (context, trace, signal, traceVm, signalVm) = Rig();
        signalVm.SelectedSignalKey = ("M1", "S1");
        traceVm.SelectedEntry = Entry(0x100, 1_000_000);

        var traceEvidence = context.SelectedEvidence;
        traceEvidence!.Origin.Should().Be(EvidenceOrigin.Trace, "前提：context 当前持有 Trace 证据");

        signalVm.SelectedSignalKey = null;

        context.SelectedEvidence.Should().BeSameAs(traceEvidence);
    }

    [Fact]
    public void Clear_TraceSelection_Does_Not_Clear_Offline_Evidence()
    {
        var (context, trace, _, traceVm, _) = Rig();
        var offline = new EvidenceRef(
            UdsOfflineFixtures.FingerprintA, 1, 200_000, UdsOfflineEvidence.ViewInstanceId,
            FrameIdRaw: 0x7E8, FrameIsExtended: false,
            Origin: EvidenceOrigin.UdsOffline, TransactionIndex: 1);
        context.PublishUdsEvidence(offline);

        traceVm.SelectedEntry = Entry(0x100, 1_000_000);
        traceVm.SelectedEntry = null;

        context.SelectedEvidence.Should().BeSameAs(offline,
            "实时 Trace 清空不得清掉离线报告的共享证据");
    }

    [Fact]
    public void ClearSelectedEvidenceIfOwned_Tolerates_Null_And_Foreign_Instances()
    {
        var context = new WorkspaceContext();
        var mine = new EvidenceRef("s", 1, 1UL, "v");
        context.PublishTraceEvidence(mine);

        context.ClearSelectedEvidenceIfOwned(null);
        context.ClearSelectedEvidenceIfOwned(mine with { ViewInstanceId = "other" });

        context.SelectedEvidence.Should().BeSameAs(mine,
            "只有同一个实例才算自己发布的；等值但不同实例不得清空");

        context.ClearSelectedEvidenceIfOwned(mine);
        context.SelectedEvidence.Should().BeNull();
    }
}
```

> 上面 `Rig()` 让 Trace/Signal 共用同一个 `EvidenceSourceIdProvider` 实例，`Current` 自然相同——这正是要证明的「同一实时 SourceId」前提。测试里不要再断言 `SharedSession` 常量；如需显式证明，加一句
> `traceVm.SelectedEntry = ...; var traceEvidence = context.SelectedEvidence;` 后比较两边 `SourceId` 相等即可。

- [ ] **Step 2: 跑测试确认 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsOfflineEvidenceTests|FullyQualifiedName~SelectionOwnershipTests"`
Expected: 编译失败（类型/成员不存在）。

- [ ] **Step 3: 扩展模型**

`EvidenceOrigin.cs` 末尾加：

```csharp
    /// <summary>离线 UDS 事务证据：定位到 UDS 离线分析页的事务行，不进实时 Trace。</summary>
    UdsOffline,
```

`EvidenceRef.cs`：

```csharp
/// <param name="TransactionIndex">
/// 离线 UDS 事务序号；只做一致性校验与多候选消歧，不是定位主键（主键是帧坐标）。
/// 追加在最后，既有构造点源码兼容。
/// </param>
public sealed record EvidenceRef(
    string SourceId,
    ushort ChannelHandle,
    ulong TimestampMicroseconds,
    string ViewInstanceId,
    uint? FrameIdRaw = null,
    bool? FrameIsExtended = null,
    string? MessageName = null,
    string? SignalName = null,
    EvidenceOrigin Origin = EvidenceOrigin.Trace,
    int? TransactionIndex = null);
```

- [ ] **Step 4: 实现 helper**

`UdsOfflineEvidence.cs`（完整文件）：

```csharp
using PeakCan.Host.App.Workspace.Recovery;
using PeakCan.Host.Core.Analysis.Uds;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>UDS 离线事务的锚点帧坐标（四字段齐全）。</summary>
public readonly record struct UdsOfflineCoordinate(
    ushort ChannelHandle,
    ulong TimestampMicroseconds,
    uint FrameIdRaw,
    bool IsExtended);

/// <summary>
/// UDS 离线证据的坐标规则与不变量。**发布器、定位器、AI 锚点共用这一份**——
/// 三处各写一遍会让「谁指向哪一帧」出现漂移。
/// </summary>
public static class UdsOfflineEvidence
{
    /// <summary>单实例离线视图的固定实例 ID，与 WorkspaceViewCatalog 的注册一致。</summary>
    public const string ViewInstanceId = "uds.logAnalysis";

    /// <summary>
    /// 结论帧优先：<see cref="UdsFinalKind.Positive"/> / <see cref="UdsFinalKind.Negative"/>
    /// 且有响应时取最后一个响应；其余（None / Suppressed / 无响应）取请求帧。
    /// 找不到证据帧或时间戳非法时返回 null——该事务不可发布、不可定位。
    /// </summary>
    public static UdsOfflineCoordinate? CoordinateOf(
        UdsOfflineReport report, UdsOfflineTransaction transaction)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(transaction);
        return CoordinateOf(transaction, index => report.Evidence.FirstOrDefault(e => e.Index == index));
    }

    /// <summary>
    /// 按坐标找事务。**不能对每个事务都线性扫 Evidence**：大日志的 Evidence 有
    /// 六十多万条，事务数上千时是十亿级比较。这里只为「事务锚点索引」建小集合，
    /// 再单遍扫描 Evidence 取对应帧。
    /// </summary>
    public static IReadOnlyList<UdsOfflineTransaction> FindByCoordinate(
        UdsOfflineReport report, UdsOfflineCoordinate coordinate)
    {
        ArgumentNullException.ThrowIfNull(report);

        var anchorIndexes = new HashSet<int>();
        foreach (var transaction in report.Transactions)
        {
            if (AnchorEvidenceIndex(transaction) is { } index) anchorIndexes.Add(index);
        }

        var frames = new Dictionary<int, UdsFrameEvidence>();
        if (anchorIndexes.Count > 0)
        {
            foreach (var evidence in report.Evidence)
            {
                if (anchorIndexes.Contains(evidence.Index)) frames[evidence.Index] = evidence;
            }
        }

        var matches = new List<UdsOfflineTransaction>();
        foreach (var transaction in report.Transactions)
        {
            if (CoordinateOf(transaction, index => frames.GetValueOrDefault(index)) is { } candidate
                && candidate == coordinate)
            {
                matches.Add(transaction);
            }
        }
        return matches;
    }

    /// <summary><see cref="EvidenceOrigin.UdsOffline"/> 证据的不变量。</summary>
    public static bool IsValid(EvidenceRef evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        return evidence.Origin == EvidenceOrigin.UdsOffline
            && WorkspaceFingerprint.IsValid(evidence.SourceId)
            && evidence.TransactionIndex is > 0
            && string.Equals(evidence.ViewInstanceId, ViewInstanceId, StringComparison.Ordinal)
            && evidence.FrameIdRaw is not null
            && evidence.FrameIsExtended is not null;
    }

    /// <summary>秒 → 微秒。NaN / 无穷 / 负数 / 溢出都视为非法坐标。</summary>
    public static ulong? ToMicroseconds(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds < 0) return null;
        var micros = Math.Round(seconds * 1_000_000.0);
        if (micros > ulong.MaxValue) return null;
        return (ulong)micros;
    }

    private static UdsOfflineCoordinate? CoordinateOf(
        UdsOfflineTransaction transaction, Func<int, UdsFrameEvidence?> frameAt)
    {
        if (AnchorEvidenceIndex(transaction) is not { } index) return null;
        if (frameAt(index) is not { } frame) return null;
        if (ToMicroseconds(frame.Timestamp) is not { } micros) return null;
        return new UdsOfflineCoordinate(frame.Channel, micros, frame.Id, frame.IsExtended);
    }

    private static int? AnchorEvidenceIndex(UdsOfflineTransaction transaction)
    {
        var anchor = transaction.FinalKind is UdsFinalKind.Positive or UdsFinalKind.Negative
                     && transaction.Responses.Count > 0
            ? transaction.Responses[^1]
            : transaction.Request;
        return anchor.FirstEvidenceIndex;
    }
}
```

- [ ] **Step 5: 实现 owned-clear 并改造两个发布者**

`WorkspaceContext.cs` 在 `ClearSelectedEvidence` 之后加：

```csharp
/// <summary>
/// 仅当当前证据就是 <paramref name="ownerPublished"/> 这个实例时清空。
/// <para>
/// <b>用引用相等，不用 SourceId、也不用 record 的值相等：</b>Trace 与 Signal
/// 共用同一个实时会话 SourceId；值相等还会把「另一视图发布的同坐标证据」当成
/// 自己的。只有发布出去的那个实例才是所有权凭证。
/// </para>
/// </summary>
public void ClearSelectedEvidenceIfOwned(EvidenceRef? ownerPublished)
{
    if (ownerPublished is null) return;
    if (!ReferenceEquals(SelectedEvidence, ownerPublished)) return;
    ClearSelectedEvidence();
}
```

`TraceSelectionPublisher.cs`：

```csharp
private EvidenceRef? _lastPublished;
...
if (_vm.SelectedEntry is not { } entry)
{
    _context.ClearSelectedEvidenceIfOwned(_lastPublished);
    return;
}

var evidence = new EvidenceRef(...);
_context.PublishTraceEvidence(evidence);
// 只有真正写入 context 的那次发布才算「我发布的」：定位器抑制期间的
// 回环发布不能覆盖所有权，否则之后清空会拿一个 context 从未持有的实例去比。
if (ReferenceEquals(_context.SelectedEvidence, evidence))
    _lastPublished = evidence;
```

`SignalSelectionPublisher.cs` 同样改造（null 分支 + publish 后记录）。

- [ ] **Step 6: 跑测试确认 GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsOfflineEvidenceTests|FullyQualifiedName~SelectionOwnershipTests|FullyQualifiedName~SelectionPublisherTests|FullyQualifiedName~WorkspaceContextTests"`
Expected: 全部 PASS。

- [ ] **Step 7: 反向验证 R6 / R13a / R13b**

R6：把 `AnchorEvidenceIndex` 改成恒返回 `transaction.Request.FirstEvidenceIndex`。复跑 `Positive_Transaction_Anchors_On_The_Final_Response_Frame` 与 `Negative_...`，必须 RED。恢复。

R13a：`TraceSelectionPublisher` 的 null 分支改回 `_context.ClearSelectedEvidence();`。复跑 `Clear_TraceSelection_Does_Not_Clear_Signal_Evidence` 与 `Clear_TraceSelection_Does_Not_Clear_Offline_Evidence`，必须 RED。恢复。

R13b：`SignalSelectionPublisher` 同样改回无条件清空。复跑 `Clear_SignalSelection_Does_Not_Clear_Trace_Evidence`，必须 RED。恢复。

- [ ] **Step 8: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Context tests/PeakCan.Host.App.Tests/Workspace/Context
git commit -m "feat(workspace): add uds offline evidence coordinates and owned clearing"
```

---

### Task 4: 离线选中发布器

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Context/UdsOfflineSelectionPublisher.cs`
- Create: `tests/PeakCan.Host.App.Tests/Workspace/Context/UdsOfflineSelectionPublisherTests.cs`

**Interfaces:**
- Consumes: `WorkspaceContext.PublishUdsEvidence`、`ClearSelectedEvidenceIfOwned`、`UdsOfflineEvidence`（Task 3）、`UdsLogAnalysisViewModel.Report` / `SelectedTransaction`。
- Produces:
  - `UdsOfflineSelectionPublisher(WorkspaceContext context, UdsLogAnalysisViewModel vm, ILogger<UdsOfflineSelectionPublisher> logger)`
  - `internal bool IsDisposed { get; }`

- [ ] **Step 1: 写失败测试**

新文件 `UdsOfflineSelectionPublisherTests.cs`：

```csharp
using FluentAssertions;
using Microsoft.Extensions.Logging;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.Odx;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Uds.Database;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

public sealed class UdsOfflineSelectionPublisherTests
{
    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    private sealed class StubLoader(ReplayFrame[] frames, string fingerprint) : IUdsOfflineTraceLoader
    {
        public Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
            => Task.FromResult(new UdsOfflineTraceLoadResult(frames, "ASC", fingerprint));
    }

    private sealed class NoopDialogs : IFileDialogService
    {
        public string? ShowOpenDialog(string filter) => null;
        public string? ShowSaveDialog(string filter, string? defaultExt, string? initialDirectory) => null;
    }

    private sealed class NoopExport : IUdsExportPrompt
    {
        public string? ChooseSavePath(out bool isCsv) { isCsv = false; return null; }
        public bool ConfirmOverwrite(string path) => true;
        public UdsExportChoice AskRedaction() => UdsExportChoice.Cancel;
    }

    private sealed class NoopOdx : IOdxImportService
    {
        public Task<OdxImportResult> ImportAsync(string path, CancellationToken ct = default)
            => Task.FromResult(OdxImportResult.Ok(0, 0, 0, Array.Empty<string>()));
    }

    private static ReplayFrame Frame(uint id, params byte[] data)
        => new(0, id, (byte)data.Length, data, FrameFlags.None, IsExtended: false,
            Channel: 1, IsTransmit: null);

    private static readonly ReplayFrame[] PositiveFrames =
    [
        Frame(0x7E0, 0x02, 0x10, 0x01),
        Frame(0x7E8, 0x06, 0x50, 0x01, 0x00, 0x32, 0x01, 0xF4),
    ];

    private static readonly ReplayFrame[] RequestOnlyFrames =
    [
        Frame(0x7E0, 0x02, 0x10, 0x01),
    ];

    private static UdsLogAnalysisViewModel NewVm(IUdsOfflineTraceLoader loader)
        => new(
            loader, new UdsOfflineAnalyzer(), AppShellViewModelTests.NewAiConversationVm(),
            new NoopDialogs(), new NoopExport(),
            new DidDatabase(userJsonPath: null), new RoutineDatabase(userJsonPath: null),
            new OdxImportViewModel(new NoopOdx()))
        {
            ChannelText = "1",
            FilePath = "log.asc",
        };

    private static async Task<UdsLogAnalysisViewModel> AnalyzedAsync(ReplayFrame[]? frames = null)
    {
        var vm = NewVm(new StubLoader(frames ?? PositiveFrames, UdsOfflineFixtures.FingerprintA));
        await vm.AnalyzeAsync();
        return vm;
    }

    private static (WorkspaceContext Context, UdsOfflineSelectionPublisher Publisher,
        RecordingLogger<UdsOfflineSelectionPublisher> Logger) Rig(UdsLogAnalysisViewModel vm)
    {
        var context = new WorkspaceContext();
        var logger = new RecordingLogger<UdsOfflineSelectionPublisher>();
        var publisher = new UdsOfflineSelectionPublisher(context, vm, logger);
        return (context, publisher, logger);
    }

    [Fact]
    public async Task Publish_SelectedTransaction_Uses_Report_SourceId_Coordinates_And_Index()
    {
        var vm = await AnalyzedAsync();
        var (context, publisher, _) = Rig(vm);
        var transaction = vm.Report!.Transactions[0];

        vm.SelectedTransaction = transaction;

        var evidence = context.SelectedEvidence;
        evidence.Should().NotBeNull();
        evidence!.Origin.Should().Be(EvidenceOrigin.UdsOffline);
        evidence.SourceId.Should().Be(vm.Report.SourceId);
        evidence.ViewInstanceId.Should().Be("uds.logAnalysis");
        evidence.TransactionIndex.Should().Be(transaction.Index);
        evidence.FrameIdRaw.Should().Be(0x7E8u, "正响应事务锚定最终响应帧，不是请求帧");
        evidence.FrameIsExtended.Should().BeFalse();
        evidence.ChannelHandle.Should().Be(1);
        publisher.Dispose();
    }

    [Fact]
    public async Task Publish_Unclosed_Transaction_Uses_The_Request_Frame()
    {
        var vm = await AnalyzedAsync(RequestOnlyFrames);
        var (context, publisher, _) = Rig(vm);
        var transaction = vm.Report!.Transactions[0];
        transaction.FinalKind.Should().Be(UdsFinalKind.None, "前提：只有请求，没有结论帧");

        vm.SelectedTransaction = transaction;

        context.SelectedEvidence!.FrameIdRaw.Should().Be(0x7E0u);
        publisher.Dispose();
    }

    [Fact]
    public async Task Publish_Clears_When_Selection_Cleared_Only_If_Owned()
    {
        var vm = await AnalyzedAsync();
        var (context, publisher, _) = Rig(vm);
        vm.SelectedTransaction = vm.Report!.Transactions[0];
        var mine = context.SelectedEvidence;

        var foreign = new EvidenceRef("other", 1, 1UL, "trace");
        context.PublishTraceEvidence(foreign);
        vm.SelectedTransaction = null;

        context.SelectedEvidence.Should().BeSameAs(foreign,
            "自己发布的证据已被别的视图覆盖后，清空不得误伤");
        mine.Should().NotBeNull();
        publisher.Dispose();
    }

    [Fact]
    public void Publish_Does_Not_Fabricate_Without_Report()
    {
        var vm = NewVm(new StubLoader(PositiveFrames, UdsOfflineFixtures.FingerprintA));
        var (context, publisher, _) = Rig(vm);

        vm.SelectedTransaction = new UdsOfflineTransaction(
            new UdsOfflinePdu(UdsDirectionRole.Request, new byte[] { 0x10 }, 0, 0, 0, 0,
                new[] { 0 }, false, true, Array.Empty<string>()),
            Array.Empty<UdsOfflinePdu>(), UdsFinalKind.None, 0, null, false, false, false,
            Array.Empty<string>()) { Index = 1 };

        context.SelectedEvidence.Should().BeNull("没有报告就没有可指向的事务");
        publisher.Dispose();
    }

    [Fact]
    public async Task Publish_Partial_Report_Has_No_Transactions_And_Publishes_Nothing()
    {
        var vm = NewVm(new StubLoader(PositiveFrames, UdsOfflineFixtures.FingerprintA));
        var (context, publisher, _) = Rig(vm);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await vm.AnalyzeAsync(cts.Token);

        vm.Report!.IsPartial.Should().BeTrue("前提：取消产生部分报告");
        vm.Report.Transactions.Should().BeEmpty("部分报告没有事务，不能造一个出来");
        context.SelectedEvidence.Should().BeNull();
        publisher.Dispose();
    }

    [Fact]
    public async Task Publish_Disposed_Does_Not_Publish()
    {
        var vm = await AnalyzedAsync();
        var (context, publisher, _) = Rig(vm);
        publisher.Dispose();

        vm.SelectedTransaction = vm.Report!.Transactions[0];

        context.SelectedEvidence.Should().BeNull();
        publisher.IsDisposed.Should().BeTrue();
    }

    [Fact]
    public void Publish_Invalid_Coordinates_Logs_And_Does_Not_Publish()
    {
        // 报告里没有响应帧（Evidence 只有请求帧）：正响应事务的结论帧不可解析。
        var report = UdsOfflineFixtures.Report() with
        {
            SourceId = UdsOfflineFixtures.FingerprintA,
            Transactions = new[] { UdsOfflineFixtures.Report().Transactions[0] with { Index = 1 } },
        };
        var vm = NewVm(new StubLoader(PositiveFrames, UdsOfflineFixtures.FingerprintA));
        vm.Report = report;
        var (context, publisher, logger) = Rig(vm);

        vm.SelectedTransaction = report.Transactions[0];

        context.SelectedEvidence.Should().BeNull("坐标不合法时不得构造缺坐标的证据");
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
        publisher.Dispose();
    }

    [Fact]
    public async Task Publish_Unpublishable_New_Selection_Clears_Own_Previous_Evidence()
    {
        var vm = await AnalyzedAsync();
        var (context, publisher, _) = Rig(vm);
        vm.SelectedTransaction = vm.Report!.Transactions[0];
        context.SelectedEvidence.Should().NotBeNull();

        // 新选中不属于当前报告 → 不可发布；context 必须清掉旧事务。
        vm.SelectedTransaction = vm.Report.Transactions[0] with { Index = 0 };

        context.SelectedEvidence.Should().BeNull("不能让 context 继续指向旧事务");
        publisher.Dispose();
    }

    [Fact]
    public async Task Publish_Unresolved_Source_Publishes_But_Locator_Shows_Stale()
    {
        var vm = await AnalyzedAsync();
        var (context, publisher, _) = Rig(vm);
        context.MarkUnresolved(vm.Report!.SourceId);

        vm.SelectedTransaction = vm.Report.Transactions[0];

        context.SelectedEvidence.Should().NotBeNull(
            "源失效后用户仍可选中，选中就是当前证据；只是不再跟随定位");
        publisher.Dispose();
    }
}
```

- [ ] **Step 2: 跑测试确认 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsOfflineSelectionPublisherTests"`
Expected: 编译失败（publisher 类型不存在）。

- [ ] **Step 3: 实现发布器**

`UdsOfflineSelectionPublisher.cs`：

```csharp
using System.ComponentModel;
using Microsoft.Extensions.Logging;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.Core.Analysis.Uds;

namespace PeakCan.Host.App.Workspace.Context;

/// <summary>
/// UDS 离线分析页的选中 → 共享证据（9d）。
/// <para>
/// <b>Report 只用于清空，永不发布：</b>源生命周期由 <see cref="UdsOfflineSourceTracker"/>
/// 独占；两个订阅者都因 Report 发布会产生「刚选中就 stale」的顺序竞态。
/// </para>
/// <para>
/// <b>源已 unresolved 时仍发布：</b>全局契约是「源失效后用户仍可选中，那条选中
/// 就是当前证据，只是定位器不跟随」（<see cref="WorkspaceContext.Publish"/>）。
/// 离线域不得给这条契约开相反的特例。
/// </para>
/// </summary>
public sealed class UdsOfflineSelectionPublisher : IDisposable
{
    private readonly WorkspaceContext _context;
    private readonly UdsLogAnalysisViewModel _vm;
    private readonly ILogger<UdsOfflineSelectionPublisher> _logger;
    private EvidenceRef? _lastPublished;
    private bool _disposed;

    public UdsOfflineSelectionPublisher(
        WorkspaceContext context,
        UdsLogAnalysisViewModel vm,
        ILogger<UdsOfflineSelectionPublisher> logger)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _vm = vm ?? throw new ArgumentNullException(nameof(vm));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _vm.PropertyChanged += OnVmPropertyChanged;
    }

    /// <summary>测试探针：释放后必须停止发布。</summary>
    internal bool IsDisposed => _disposed;

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_disposed) return;

        if (e.PropertyName == nameof(UdsLogAnalysisViewModel.Report))
        {
            // 分析起点 / 失败 / 取消都会把 Report 置空：之前发布的证据失去所指。
            if (_vm.Report is null)
                _context.ClearSelectedEvidenceIfOwned(_lastPublished);
            return;
        }

        if (e.PropertyName != nameof(UdsLogAnalysisViewModel.SelectedTransaction)) return;

        if (_vm.SelectedTransaction is not { } transaction)
        {
            _context.ClearSelectedEvidenceIfOwned(_lastPublished);
            return;
        }

        if (!TryBuild(transaction, out var evidence))
        {
            // 新选中不可发布：context 不得继续指着旧事务。
            _context.ClearSelectedEvidenceIfOwned(_lastPublished);
            _logger.LogWarning(
                "uds offline selection is not publishable: hasReport={HasReport}, index={Index}",
                _vm.Report is not null, transaction.Index);
            return;
        }

        _context.PublishUdsEvidence(evidence);
        // 定位器写选中时处于 SuppressBroadcast：那次发布「当作没发生」，
        // 不能覆盖所有权，否则之后清空会拿 context 从未持有的实例去比。
        if (ReferenceEquals(_context.SelectedEvidence, evidence))
            _lastPublished = evidence;
    }

    private bool TryBuild(UdsOfflineTransaction transaction, out EvidenceRef evidence)
    {
        evidence = null!;

        if (_vm.Report is not { } report) return false;
        if (!report.Transactions.Any(t => ReferenceEquals(t, transaction))) return false;
        if (transaction.Index <= 0) return false;
        if (UdsOfflineEvidence.CoordinateOf(report, transaction) is not { } coordinate) return false;

        var candidate = new EvidenceRef(
            report.SourceId,
            coordinate.ChannelHandle,
            coordinate.TimestampMicroseconds,
            UdsOfflineEvidence.ViewInstanceId,
            FrameIdRaw: coordinate.FrameIdRaw,
            FrameIsExtended: coordinate.IsExtended,
            Origin: EvidenceOrigin.UdsOffline,
            TransactionIndex: transaction.Index);

        if (!UdsOfflineEvidence.IsValid(candidate)) return false;

        evidence = candidate;
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _vm.PropertyChanged -= OnVmPropertyChanged;
    }
}
```

- [ ] **Step 4: 跑测试确认 GREEN**

Run: 同 Step 2。Expected: 全部 PASS。

- [ ] **Step 5: 反向验证 R4 / R5 / R13c / R17 / R18**

- R4：删掉 `TryBuild` 里的 `if (_vm.Report is not { } report) return false;` 并给 report 用 `!` —— 编译会挡住。改为：`var report = _vm.Report ?? new UdsOfflineReport(...)` 这种伪造太离谱。更精确的注入：让 `TryBuild` 在 `_vm.Report is null` 时退回读 `_vm.SelectedTransaction` 并用一个构造出来的 `EvidenceRef`（SourceId 用空串）。复跑 `Publish_Does_Not_Fabricate_Without_Report`，必须 RED（context 出现 UdsOffline 证据）。恢复。
- R5：`TransactionIndex: transaction.Index + 1`。复跑 `Publish_SelectedTransaction_Uses_...`，必须 RED。恢复。
- R13c：把两处 `ClearSelectedEvidenceIfOwned(_lastPublished)`（null 分支与不可发布分支）改成 `ClearSelectedEvidence()`。复跑 `Publish_Clears_When_Selection_Cleared_Only_If_Owned`，必须 RED（误清 foreign）。恢复。
- R17：把「不可发布」分支的 owned-clear 删掉。复跑 `Publish_Unpublishable_New_Selection_Clears_Own_Previous_Evidence`，必须 RED。恢复。
- R18：在发布前加 `if (_context.IsUnresolved(_vm.Report.SourceId)) return;`。复跑 `Publish_Unresolved_Source_Publishes_But_Locator_Shows_Stale`，必须 RED。恢复。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Context/UdsOfflineSelectionPublisher.cs tests/PeakCan.Host.App.Tests/Workspace/Context/UdsOfflineSelectionPublisherTests.cs
git commit -m "feat(workspace): publish uds offline selection as shared evidence"
```

---

### Task 5: 分析页的失败/失效出口与「先滚动后提交」

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/UdsLogAnalysisViewModel.cs`
- Modify: `src/PeakCan.Host.App/Views/UdsLogAnalysisView.xaml`
- Modify: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsTransactionRevealTests.cs`

**Interfaces:**
- Produces:
  - `UdsLogAnalysisViewModel.LocateFailureText` / `EvidenceStaleText`（`[ObservableProperty]`，空串 = 无）
  - `TrySelectTransaction(int index)` 语义：presenter 成功 → 必要时清筛选 → 触发 `LocateRequested` 滚动 → **滚动成功后**才写 `SelectedTransaction`；滚动抛异常 → 恢复筛选、不写选中、写 `LocateFailureText`、返回 false。

- [ ] **Step 1: 写失败测试**

在 `UdsTransactionRevealTests.cs` 加一个两事务日志与用例（`StubLoader` 已带指纹）：

```csharp
private static readonly ReplayFrame[] TwoTransactions =
{
    Frame(0x7E0, 0x02, 0x10, 0x01),
    Frame(0x7E8, 0x06, 0x50, 0x01, 0x00, 0x32, 0x01, 0xF4),
    Frame(0x7E0, 0x03, 0x22, 0xF1, 0x90),
    Frame(0x7E8, 0x05, 0x62, 0xF1, 0x90, 0x41),
};

private static async Task<UdsLogAnalysisViewModel> TwoTransactionVmAsync(FakePresenter presenter)
{
    var vm = new UdsLogAnalysisViewModel(
        new StubLoader(TwoTransactions, UdsOfflineFixtures.FingerprintA),
        new UdsOfflineAnalyzer(),
        AppShellViewModelTests.NewAiConversationVm(),
        new NoopDialogs(), new NoopExport(),
        new DidDatabase(userJsonPath: null), new RoutineDatabase(userJsonPath: null),
        new OdxImportViewModel(new NoopOdxService()))
    {
        Presenter = presenter,
        ChannelText = "1",
        FilePath = "fake.asc",
    };
    await vm.AnalyzeAsync();
    return vm;
}

[Fact]
public async Task A_Scroll_Handler_Exception_Does_Not_Commit_Selection()
{
    var presenter = new FakePresenter();
    var vm = await TwoTransactionVmAsync(presenter);
    var first = vm.Report!.Transactions[0];
    var second = vm.Report.Transactions[1];

    // 预置旧状态：非空旧选中、非空且与目标不匹配的筛选。
    // 用「不存在的服务」保证 TryRevealTransaction 一定会尝试清筛选，
    // 从而验证滚动失败后筛选被恢复。
    vm.SelectedTransaction = first;
    vm.FilterText = "不存在的服务";
    var oldFilter = vm.FilterText;

    vm.LocateRequested += _ => throw new InvalidOperationException("grid torn down");
    var ok = vm.TrySelectTransaction(second.Index);

    ok.Should().BeFalse("滚动失败不能报成功");
    vm.SelectedTransaction.Should().BeSameAs(first, "滚动失败不得提交后台选中");
    vm.FilterText.Should().Be(oldFilter, "失败的定位必须恢复原筛选");
    vm.LocateFailureText.Should().Contain("无法滚动到目标事务（视图异常）");
}

[Fact]
public async Task A_Successful_Selection_Clears_The_Failure_Text()
{
    var vm = await TwoTransactionVmAsync(new FakePresenter());
    vm.LocateFailureText = "上一条失败";

    var ok = vm.TrySelectTransaction(vm.Report!.Transactions[0].Index);

    ok.Should().BeTrue();
    vm.LocateFailureText.Should().BeEmpty();
}

[Fact]
public async Task A_Failed_Presentation_Does_Not_Select_Or_Touch_The_Filter()
{
    var vm = await TwoTransactionVmAsync(new FakePresenter { Result = false });
    vm.SelectedTransaction = vm.Report!.Transactions[0];
    vm.FilterText = "正响应";

    var ok = vm.TrySelectTransaction(vm.Report.Transactions[1].Index);

    ok.Should().BeFalse();
    vm.SelectedTransaction.Should().BeSameAs(vm.Report.Transactions[0]);
    vm.FilterText.Should().Be("正响应");
}
```

> 说明：`MatchesFilter` 是私有方法，测试不直接调它。筛选值选「不存在的服务」，
> 保证定位时一定会走「清筛选」分支，从而验证滚动失败后筛选被恢复。
> `StubLoader` 需要支持第二参数（Task 1 的迁移里改成
> `StubLoader(ReplayFrame[] frames, string? fingerprint = null)`，内部
> `fingerprint ?? UdsOfflineFixtures.FingerprintA`）。

- [ ] **Step 2: 跑测试确认 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsTransactionRevealTests"`
Expected: 编译失败（`LocateFailureText` 不存在），随后行为 RED。

- [ ] **Step 3: 加字段**

`UdsLogAnalysisViewModel` 在 `_filterText` 之后：

```csharp
/// <summary>本次定位失败原因（帧级/行级）；空串表示上次成功或还没定位过。</summary>
[ObservableProperty] private string _locateFailureText = "";

/// <summary>源失效提示（源级）；与 <see cref="LocateFailureText"/> 是两个层级。</summary>
[ObservableProperty] private string _evidenceStaleText = "";
```

- [ ] **Step 4: 改造选中提交顺序**

替换 `RevealTransaction` 与 `TrySelectTransaction`：

```csharp
private void RevealTransaction(UdsOfflineTransaction transaction)
    => TryRevealTransaction(transaction);

/// <summary>
/// 选中并滚动。**滚动先于提交**：滚动处理器抛异常时不能留下
/// 「后台选中 + 共享证据已更新」的假状态。
/// </summary>
private bool TryRevealTransaction(UdsOfflineTransaction transaction)
{
    var previousFilter = FilterText;
    var clearedFilter = false;
    if (FilterText.Length > 0 && !MatchesFilter(transaction))
    {
        FilterText = "";
        clearedFilter = true;
    }

    try
    {
        LocateRequested?.Invoke(transaction);
    }
    catch (Exception)
    {
        if (clearedFilter) FilterText = previousFilter;
        LocateFailureText = "无法滚动到目标事务（视图异常），无法定位";
        return false;
    }

    SelectedTransaction = transaction;
    LocateFailureText = "";
    return true;
}

internal bool TrySelectTransaction(int index)
{
    LocateFailureText = "";
    var target = Report?.Transactions.FirstOrDefault(t => t.Index == index);
    if (target is null)
    {
        LocateFailureText = $"找不到事务 #{index}（报告已更新？请重新分析）";
        return false;
    }

    if (Presenter is null || !Presenter.TryPresent("uds.logAnalysis"))
    {
        // 失败文案由定位器补（它知道「激活失败」的上下文）；这里不覆盖。
        return false;
    }

    return TryRevealTransaction(target);
}
```

- [ ] **Step 5: 加两条横幅**

`UdsLogAnalysisView.xaml` 在 `PartialBanner` 的 `Border` 之后加：

```xml
<!-- 9d：离线定位失败 / 源失效。与 Trace/Signal 页头同款两层级，
     但出口在本页——离线证据的失败不得污染实时视图。 -->
<Border DockPanel.Dock="Top" Margin="0,4,0,0" Padding="6,3"
        Background="{StaticResource WarnBg}" BorderBrush="{StaticResource WarnBorder}" BorderThickness="1"
        Visibility="{Binding LocateFailureText, Converter={StaticResource NonEmptyStringToVis}}">
    <TextBlock Text="{Binding LocateFailureText}" Foreground="{StaticResource WarnText}" TextWrapping="Wrap"/>
</Border>
<Border DockPanel.Dock="Top" Margin="0,4,0,0" Padding="6,3"
        Background="{StaticResource WarnBg}" BorderBrush="{StaticResource WarnBorder}" BorderThickness="1"
        Visibility="{Binding EvidenceStaleText, Converter={StaticResource NonEmptyStringToVis}}">
    <TextBlock Text="{Binding EvidenceStaleText}" Foreground="{StaticResource WarnText}" TextWrapping="Wrap"/>
</Border>
```

- [ ] **Step 6: 跑测试确认 GREEN**

Run: 同 Step 2。Expected: 全部 PASS（含既有 4 个用例）。

- [ ] **Step 7: 反向验证 R11 / R12（VM 部分）**

- R11：把 `TrySelectTransaction` 的 presenter 判空段改成「失败也继续往下走」（`Presenter?.TryPresent(...)` 忽略返回值）。复跑 `A_Failed_Presentation_Does_Not_Select_Or_Touch_The_Filter`，必须 RED。恢复。
- R12：把 `TryRevealTransaction` 的 `try/catch` 去掉（让异常穿透）→ `A_Scroll_Handler_Exception_...` 会抛异常而 RED。或保留 catch 但把 `SelectedTransaction = transaction;` 移到 try 之前 → 该用例断言旧选中保留时 RED。两种注入都要各做一次。恢复。

- [ ] **Step 8: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels/Uds/UdsLogAnalysisViewModel.cs src/PeakCan.Host.App/Views/UdsLogAnalysisView.xaml tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsTransactionRevealTests.cs
git commit -m "feat(uds): surface offline locate failures and commit selection after scroll"
```

---

### Task 6: 定位器离线分支

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Context/EvidenceLocator.cs`
- Create: `tests/PeakCan.Host.App.Tests/Workspace/Context/EvidenceLocatorOfflineTests.cs`

**Interfaces:**
- Consumes: Task 3 的 `UdsOfflineEvidence`、Task 5 的 `TrySelectTransaction` / `LocateFailureText` / `EvidenceStaleText`。
- Produces:
  - `EvidenceLocator(..., Func<string,bool>? activateTraceInstance = null, UdsLogAnalysisViewModel? udsOffline = null)`
  - `public bool TryLocateUdsOffline(EvidenceRef evidence, out string? failure)`

- [ ] **Step 1: 写失败测试**

`EvidenceLocatorOfflineTests.cs`（新文件）：

```csharp
using FluentAssertions;
using PeakCan.HIL.Core;
using PeakCan.Host.App.Services;
using PeakCan.Host.App.Services.Uds;
using PeakCan.Host.App.Services.Ui;
using PeakCan.Host.App.Tests.Services;
using PeakCan.Host.App.Tests.ViewModels;
using PeakCan.Host.App.ViewModels;
using PeakCan.Host.App.ViewModels.Uds;
using PeakCan.Host.App.Workspace.Context;
using PeakCan.HIL.Core.Uds.Database;
using PeakCan.HIL.Core.Uds.Odx;
using PeakCan.Host.Core.Analysis.Uds;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.Uds.Database;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Context;

public sealed class EvidenceLocatorOfflineTests
{
    // ---- fakes（与 UdsTransactionRevealTests 同款，私有一份避免跨文件依赖）----

    private sealed class FakePresenter : IViewPresenter
    {
        public bool Result { get; set; } = true;
        public List<string> Presented { get; } = new();
        public bool TryPresent(string viewTypeId) { Presented.Add(viewTypeId); return Result; }
    }

    private sealed class StubLoader(ReplayFrame[] frames) : IUdsOfflineTraceLoader
    {
        public Task<UdsOfflineTraceLoadResult> LoadAsync(string path, CancellationToken ct = default)
            => Task.FromResult(new UdsOfflineTraceLoadResult(frames, "ASC", UdsOfflineFixtures.FingerprintA));
    }

    private sealed class NoopDialogs : IFileDialogService
    {
        public string? ShowOpenDialog(string filter) => null;
        public string? ShowSaveDialog(string filter, string? defaultExt, string? initialDirectory) => null;
    }

    private sealed class NoopExport : IUdsExportPrompt
    {
        public string? ChooseSavePath(out bool isCsv) { isCsv = false; return null; }
        public bool ConfirmOverwrite(string path) => true;
        public UdsExportChoice AskRedaction() => UdsExportChoice.Cancel;
    }

    private sealed class NoopOdx : IOdxImportService
    {
        public Task<OdxImportResult> ImportAsync(string path, CancellationToken ct = default)
            => Task.FromResult(OdxImportResult.Ok(0, 0, 0, Array.Empty<string>()));
    }

    private static ReplayFrame Frame(uint id, params byte[] data)
        => new(0, id, (byte)data.Length, data, FrameFlags.None, IsExtended: false,
            Channel: 1, IsTransmit: null);

    private static readonly ReplayFrame[] Frames =
    [
        Frame(0x7E0, 0x02, 0x10, 0x01),
        Frame(0x7E8, 0x06, 0x50, 0x01, 0x00, 0x32, 0x01, 0xF4),
    ];

    private static async Task<UdsLogAnalysisViewModel> AnalyzedVmAsync(FakePresenter? presenter)
    {
        var vm = new UdsLogAnalysisViewModel(
            new StubLoader(Frames), new UdsOfflineAnalyzer(),
            AppShellViewModelTests.NewAiConversationVm(),
            new NoopDialogs(), new NoopExport(),
            new DidDatabase(userJsonPath: null), new RoutineDatabase(userJsonPath: null),
            new OdxImportViewModel(new NoopOdx()))
        {
            Presenter = presenter,
            ChannelText = "1",
            FilePath = "log.asc",
        };
        await vm.AnalyzeAsync();
        return vm;
    }

    private static (WorkspaceContext Context, EvidenceLocator Locator, UdsLogAnalysisViewModel Vm,
        TraceViewModel Trace, SignalViewModel Signal) Rig(UdsLogAnalysisViewModel vm, bool withOffline = true)
    {
        var context = new WorkspaceContext();
        var trace = new TraceViewModel();
        var signal = new SignalViewModel();
        var locator = new EvidenceLocator(
            context,
            id => string.Equals(id, "trace", StringComparison.Ordinal) ? trace : null,
            () => ["trace"],
            () => "trace",
            signal,
            _ => true,
            withOffline ? vm : null);
        return (context, locator, vm, trace, signal);
    }

    private static EvidenceRef EvidenceFor(UdsLogAnalysisViewModel vm, UdsOfflineTransaction tx)
    {
        var coordinate = UdsOfflineEvidence.CoordinateOf(vm.Report!, tx)!.Value;
        return new EvidenceRef(
            vm.Report!.SourceId, coordinate.ChannelHandle, coordinate.TimestampMicroseconds,
            UdsOfflineEvidence.ViewInstanceId,
            FrameIdRaw: coordinate.FrameIdRaw, FrameIsExtended: coordinate.IsExtended,
            Origin: EvidenceOrigin.UdsOffline, TransactionIndex: tx.Index);
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Selects_Transaction_By_Coordinates()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        var (context, locator, _, _, _) = Rig(vm);
        var tx = vm.Report!.Transactions[0];

        context.PublishUdsEvidence(EvidenceFor(vm, tx));

        vm.SelectedTransaction.Should().BeSameAs(tx);
        vm.LocateFailureText.Should().BeEmpty();
        locator.Dispose();
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Uses_Index_To_Disambiguate_Duplicate_Coordinates()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        var (context, locator, _, _, _) = Rig(vm);
        var original = vm.Report!.Transactions[0];
        var clone = original with { Index = original.Index + 1 };
        vm.Report = vm.Report with { Transactions = new[] { original, clone } };

        var evidence = EvidenceFor(vm, clone) with { TransactionIndex = clone.Index };
        context.PublishUdsEvidence(evidence);

        vm.SelectedTransaction.Should().BeSameAs(clone, "重复坐标时序号用于消歧");
        locator.Dispose();
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Rejects_Index_Coordinate_Mismatch()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        var (context, locator, _, trace, signal) = Rig(vm);
        var tx = vm.Report!.Transactions[0];

        context.PublishUdsEvidence(EvidenceFor(vm, tx) with { TransactionIndex = tx.Index + 9 });

        vm.SelectedTransaction.Should().BeNull();
        vm.LocateFailureText.Should().Contain("证据序号与当前报告不一致");
        trace.LocateFailureText.Should().BeEmpty("离线失败不得写进实时 Trace 页头");
        signal.LocateFailureText.Should().BeEmpty();
        locator.Dispose();
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Rejects_Source_Mismatch()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        var (context, locator, _, _, _) = Rig(vm);
        var tx = vm.Report!.Transactions[0];

        context.PublishUdsEvidence(EvidenceFor(vm, tx) with { SourceId = UdsOfflineFixtures.FingerprintB });

        vm.LocateFailureText.Should().Contain("报告与证据来源不一致");
        locator.Dispose();
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Rejects_Missing_Transaction()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        var (context, locator, _, _, _) = Rig(vm);
        var tx = vm.Report!.Transactions[0];

        context.PublishUdsEvidence(EvidenceFor(vm, tx) with { FrameIdRaw = 0x123, TimestampMicroseconds = 42 });

        vm.SelectedTransaction.Should().BeNull();
        vm.LocateFailureText.Should().Be("目标事务不在当前 UDS 离线报告中（文件已变化或报告不完整）");
        locator.Dispose();
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Rejects_Invalid_Evidence_Format()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        var (context, locator, _, _, _) = Rig(vm);

        context.PublishUdsEvidence(new EvidenceRef(
            "not-a-fingerprint", 1, 1UL, UdsOfflineEvidence.ViewInstanceId,
            FrameIdRaw: 0x7E8, FrameIsExtended: false,
            Origin: EvidenceOrigin.UdsOffline, TransactionIndex: 1));

        vm.LocateFailureText.Should().Be("证据格式无效，无法定位");
        locator.Dispose();
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Never_Falls_Back_To_Trace()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        var (context, locator, _, trace, signal) = Rig(vm);
        // Trace 里放一条与离线锚点同 ID/通道的帧：若回退到 Trace，就会选中它。
        trace.AppendBatchCore(new[]
        {
            new CanFrame(new CanId(0x7E8, FrameFormat.Standard), new byte[] { 0x01 },
                FrameFlags.None, new ChannelId(1), Timestamp.FromMicroseconds(0)),
        });
        var tx = vm.Report!.Transactions[0];

        context.PublishUdsEvidence(EvidenceFor(vm, tx) with { FrameIdRaw = 0x999 });

        trace.SelectedEntry.Should().BeNull("离线证据与实时域不互通");
        trace.LocateFailureText.Should().BeEmpty("不得把离线失败写进 Trace 页头");
        signal.LocateFailureText.Should().BeEmpty();
        vm.LocateFailureText.Should().NotBeEmpty();
        locator.Dispose();
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Presentation_Failure_Reports_And_Does_Not_Select()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter { Result = false });
        var (context, locator, _, _, _) = Rig(vm);
        var tx = vm.Report!.Transactions[0];

        context.PublishUdsEvidence(EvidenceFor(vm, tx));

        vm.SelectedTransaction.Should().BeNull();
        vm.LocateFailureText.Should().Be("无法激活 UDS 离线视图（可能已被关闭或布局正在重建）");
        locator.Dispose();
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Scroll_Exception_Does_Not_Commit_Selection()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        var (context, locator, _, _, _) = Rig(vm);
        var tx = vm.Report!.Transactions[0];
        vm.SelectedTransaction = null;
        vm.FilterText = "不存在的服务";

        vm.LocateRequested += _ => throw new InvalidOperationException("grid torn down");
        context.PublishUdsEvidence(EvidenceFor(vm, tx));

        vm.SelectedTransaction.Should().BeNull("滚动失败不得提交选中");
        vm.FilterText.Should().Be("不存在的服务", "失败的定位必须恢复原筛选");
        vm.LocateFailureText.Should().Contain("无法滚动到目标事务（视图异常）");
        locator.Dispose();
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Ambiguous_Candidates_Rejected()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        var (context, locator, _, _, _) = Rig(vm);
        var original = vm.Report!.Transactions[0];
        var clone = original with { Index = original.Index + 1 };
        vm.Report = vm.Report with { Transactions = new[] { original, clone } };

        // 两条事务坐标相同，序号都不等于 99 → 不能任选一条。
        var evidence = EvidenceFor(vm, clone) with { TransactionIndex = 99 };
        context.PublishUdsEvidence(evidence);

        vm.SelectedTransaction.Should().BeNull();
        vm.LocateFailureText.Should()
            .Be("证据与当前报告不一致（存在多条候选事务），无法定位");
        locator.Dispose();
    }

    private static TraceEntry NewTraceEntry(uint id)
        => new()
        {
            Timestamp = Timestamp.FromMicroseconds(1_000_000),
            Channel = new ChannelId(1),
            Id = new CanId(id, FrameFormat.Standard),
            Dlc = 1,
            DataHex = "01",
            Data = new byte[] { 0x01 },
        };

    [Fact]
    public async Task Locator_ClearAll_Clears_Trace_Signal_And_UdsOffline_Exactly_Once()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        var (context, locator, _, trace, signal) = Rig(vm);

        trace.SelectedEntry = NewTraceEntry(0x100);
        signal.Latest.Add(new SignalEntry { Message = "M1", Signal = "S1" });
        signal.FilteredSignals.Add(signal.Latest[0]);
        signal.SelectedSignalKey = ("M1", "S1");
        context.PublishUdsEvidence(EvidenceFor(vm, vm.Report!.Transactions[0]));
        vm.SelectedTransaction.Should().NotBeNull("前提：离线选中已建立");

        var nullBroadcasts = 0;
        context.SelectedEvidenceChanged += e =>
        {
            if (e is null) nullBroadcasts++;
        };

        context.ClearSelectedEvidence();

        trace.SelectedEntry.Should().BeNull();
        signal.SelectedSignalKey.Should().BeNull();
        vm.SelectedTransaction.Should().BeNull();
        nullBroadcasts.Should().Be(1, "清空只广播一次；后续 VM 清除不得再发（幂等守卫）");
        locator.Dispose();
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Unresolved_Source_Writes_Stale_To_Uds_Vm()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        var (context, locator, _, trace, signal) = Rig(vm);
        var tx = vm.Report!.Transactions[0];
        context.MarkUnresolved(vm.Report.SourceId);

        context.PublishUdsEvidence(EvidenceFor(vm, tx));

        vm.EvidenceStaleText.Should().NotBeEmpty();
        vm.SelectedTransaction.Should().BeNull("源失效不定位，但证据保留");
        trace.EvidenceStaleText.Should().BeEmpty("失效提示属于离线页，不得污染 Trace");
        signal.EvidenceStaleText.Should().BeEmpty();
        context.SelectedEvidence.Should().NotBeNull("证据本身仍保留");
        locator.Dispose();
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Clears_Uds_Selection_On_EvidenceClear()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        var (context, locator, _, _, _) = Rig(vm);
        var tx = vm.Report!.Transactions[0];
        context.PublishUdsEvidence(EvidenceFor(vm, tx));
        vm.SelectedTransaction.Should().BeSameAs(tx);

        context.ClearSelectedEvidence();

        vm.SelectedTransaction.Should().BeNull("context 已无证据，离线页不能还高亮一行");
        vm.LocateFailureText.Should().BeEmpty();
        locator.Dispose();
    }

    [Fact]
    public async Task Locate_Offline_Evidence_Does_Not_Republish()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        var (context, locator, _, trace, signal) = Rig(vm);
        trace.SelectedEntry = NewTraceEntry(0x100);
        signal.Latest.Add(new SignalEntry { Message = "M1", Signal = "S1" });
        signal.FilteredSignals.Add(signal.Latest[0]);
        signal.SelectedSignalKey = ("M1", "S1");
        var tx = vm.Report!.Transactions[0];
        var evidence = EvidenceFor(vm, tx);
        var broadcasts = 0;
        context.SelectedEvidenceChanged += _ => broadcasts++;

        context.PublishUdsEvidence(evidence);

        broadcasts.Should().Be(1, "定位器写选中必须被抑制，不能回环发布");
        context.SelectedEvidence.Should().BeSameAs(evidence, "context 只持有一份证据");
        trace.SelectedEntry.Should().NotBeNull("离线定位不得清 Trace 的本地选中");
        signal.SelectedSignalKey.Should().NotBeNull("离线定位不得清 Signal 的本地选中");
        locator.Dispose();
    }

    [Fact]
    public async Task TryLocateUdsOffline_Without_Report_Fails_With_Text()
    {
        var vm = await AnalyzedVmAsync(new FakePresenter());
        var (context, locator, _, _, _) = Rig(vm);
        var evidence = EvidenceFor(vm, vm.Report!.Transactions[0]);
        vm.Report = null;

        locator.TryLocateUdsOffline(evidence, out var failure).Should().BeFalse();
        failure.Should().Be("UDS 离线报告尚未加载，无法定位");
        locator.Dispose();
    }
}
```

注意：`trace.AppendBatchCore` 与 `new CanFrame(...)` 的用法照抄 `EvidenceLinkResolverTests.TraceRig.Append`。

- [ ] **Step 2: 跑测试确认 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EvidenceLocatorOfflineTests"`
Expected: 编译失败（构造器没有 `udsOffline`、没有 `TryLocateUdsOffline`）。

- [ ] **Step 3: 实现定位器**

`EvidenceLocator.cs`：

1. 加 `using PeakCan.Host.App.ViewModels.Uds;`
2. 字段 `private readonly UdsLogAnalysisViewModel? _udsOffline;`
3. 构造器追加 `UdsLogAnalysisViewModel? udsOffline = null` 并赋值；单实例兼容构造器不变。
4. `OnSelectedEvidenceChanged`：

```csharp
if (evidence is null)
{
    _context.SuppressBroadcast(() =>
    {
        foreach (var id in _traceInstanceIds())
        {
            if (_resolveTrace(id) is not { } vm) continue;
            vm.SelectedEntry = null;
            vm.LocateFailureText = "";
            vm.EvidenceStaleText = "";
        }
        _signal.SelectedSignalKey = null;
        // 9d：context 已无证据，离线页也不能还高亮一行。
        if (_udsOffline is { } offline) offline.SelectedTransaction = null;
    });
    _context.ClearLocateFailure();
    _signal.LocateFailureText = "";
    _signal.EvidenceStaleText = "";
    if (_udsOffline is { } offlineVm)
    {
        offlineVm.LocateFailureText = "";
        offlineVm.EvidenceStaleText = "";
    }
    return;
}

if (_context.IsUnresolved(evidence))
{
    if (evidence.Origin == EvidenceOrigin.UdsOffline)
        ReportStale("原日志文件已不可用，这条证据仍保留，便于追查", outlet: EvidenceOutlet.UdsOffline);
    else
        ReportStale("原数据源已断开，这条证据不再指向实时数据（仍保留，便于追查）");
    return;
}

ClearStale();

switch (evidence.Origin)
{
    case EvidenceOrigin.UdsOffline:
        LocateUdsOffline(evidence);
        return;
    ...
}
```

5. 失败/失效出口（替换 `ReportFailure` / `ClearFailure` / `ReportStale` / `ClearStale`）：

```csharp
private enum EvidenceOutlet { Trace, UdsOffline }

private void ReportFailure(
    string reason, TraceViewModel? target = null, EvidenceOutlet outlet = EvidenceOutlet.Trace)
{
    _context.ReportLocateFailure(reason);
    if (outlet == EvidenceOutlet.UdsOffline)
    {
        if (_udsOffline is { } offline) offline.LocateFailureText = reason;
        return;
    }
    TargetOrFallback(target)?.LocateFailureText = reason;
    _signal.LocateFailureText = reason;
}

private void ClearFailure(TraceViewModel? target = null)
{
    _context.ClearLocateFailure();
    TargetOrFallback(target)?.LocateFailureText = "";
    _signal.LocateFailureText = "";
    if (_udsOffline is { } offline) offline.LocateFailureText = "";
}

private void ReportStale(
    string reason, TraceViewModel? target = null, EvidenceOutlet outlet = EvidenceOutlet.Trace)
{
    if (outlet == EvidenceOutlet.UdsOffline)
    {
        if (_udsOffline is { } offline) offline.EvidenceStaleText = reason;
        return;
    }
    TargetOrFallback(target)?.EvidenceStaleText = reason;
    _signal.EvidenceStaleText = reason;
}

private void ClearStale(TraceViewModel? target = null)
{
    TargetOrFallback(target)?.EvidenceStaleText = "";
    _signal.EvidenceStaleText = "";
    if (_udsOffline is { } offline) offline.EvidenceStaleText = "";
}
```

6. `OnUnresolvedChanged` 的失效分支也按 Origin 分流：

```csharp
if (!_context.IsUnresolved(evidence))
{
    ClearStale();
    return;
}

if (evidence.Origin == EvidenceOrigin.UdsOffline)
    ReportStale("原日志文件已不可用，这条证据仍保留，便于追查", outlet: EvidenceOutlet.UdsOffline);
else
    ReportStale("原数据源已断开，这条证据不再指向实时数据（仍保留，便于追查）");
```

7. 新增方法：

```csharp
/// <summary>
/// 正常联动的离线定位：选中提交必须抑制发布，否则「context 收到证据 → 定位器
/// 写选中 → 发布者再发一条」形成回环。该抑制只包住写选中这一段。
/// </summary>
private void LocateUdsOffline(EvidenceRef evidence)
    => _context.SuppressBroadcast(() => TryLocateUdsOffline(evidence, out _));

/// <summary>
/// 按「坐标（主键）+ 序号（一致性校验/消歧）」在离线报告里选中事务。
/// <b>本方法本身不抑制发布</b>：AI 回跳成功后共享上下文应跟随用户落点。
/// 正常联动由 <see cref="LocateUdsOffline"/> 在外层抑制。
/// </summary>
public bool TryLocateUdsOffline(EvidenceRef evidence, out string? failure)
{
    ArgumentNullException.ThrowIfNull(evidence);

    if (_udsOffline is null)
        return Fail("UDS 离线视图不可用，无法定位", out failure);

    if (_udsOffline.Report is not { } report)
        return Fail("UDS 离线报告尚未加载，无法定位", out failure);

    if (!UdsOfflineEvidence.IsValid(evidence))
        return Fail("证据格式无效，无法定位", out failure);

    if (!string.Equals(report.SourceId, evidence.SourceId, StringComparison.Ordinal))
        return Fail("当前 UDS 离线报告与证据来源不一致（文件已更换），无法定位", out failure);

    var coordinate = new UdsOfflineCoordinate(
        evidence.ChannelHandle,
        evidence.TimestampMicroseconds,
        evidence.FrameIdRaw!.Value,
        evidence.FrameIsExtended!.Value);

    var candidates = UdsOfflineEvidence.FindByCoordinate(report, coordinate);
    if (candidates.Count == 0)
        return Fail("目标事务不在当前 UDS 离线报告中（文件已变化或报告不完整）", out failure);

    UdsOfflineTransaction? target = null;
    foreach (var candidate in candidates)
    {
        if (candidate.Index != evidence.TransactionIndex) continue;
        target = candidate;
        break;
    }

    if (target is null)
    {
        return Fail(
            candidates.Count > 1
                ? "证据与当前报告不一致（存在多条候选事务），无法定位"
                : "证据序号与当前报告不一致（分析配置已变化），无法定位",
            out failure);
    }

    if (!_udsOffline.TrySelectTransaction(target.Index))
    {
        return Fail(
            string.IsNullOrEmpty(_udsOffline.LocateFailureText)
                ? "无法激活 UDS 离线视图（可能已被关闭或布局正在重建）"
                : _udsOffline.LocateFailureText,
            out failure);
    }

    ClearFailure();
    failure = null;
    return true;
}

private bool Fail(string reason, out string? failure)
{
    failure = reason;
    ReportFailure(reason, outlet: EvidenceOutlet.UdsOffline);
    return false;
}
```

同时把 `TryLocateFrame` 里那句「UDS 离线证据的 ViewInstanceId 是 "uds.offline"」注释更新为：离线证据现在走 `Origin == UdsOffline` + `"uds.logAnalysis"`，本方法只服务 `Origin == Trace`。

- [ ] **Step 4: 跑测试确认 GREEN**

Run: 同 Step 2，再加 `--filter "FullyQualifiedName~EvidenceLocatorTests|FullyQualifiedName~EvidenceLocatorFrameTests"`
Expected: 全部 PASS（既有定位器测试零改动）。

- [ ] **Step 5: 反向验证 R7 / R8 / R9 / R10 / R14**

- R7：`switch` 里 `case EvidenceOrigin.UdsOffline:` 改为 `LocateTrace(evidence); return;`。复跑 `Locate_Offline_Evidence_Never_Falls_Back_To_Trace`，必须 RED（Trace 选中或 Trace 失败文案出现）。恢复。
- R8：`TryLocateUdsOffline` 删除坐标匹配，直接 `candidates = report.Transactions.Where(t => t.Index == evidence.TransactionIndex).ToList()`。复跑 `Locate_Offline_Evidence_Rejects_Index_Coordinate_Mismatch`，必须 RED（序号一致但坐标不同被选中）。恢复。
- R9：删除 `candidates.Count == 0` 分支并回退按 index 选中。复跑 `Locate_Offline_Evidence_Rejects_Missing_Transaction`，必须 RED，且断言文案精确等于 spec 文本。恢复。
- R10：删除 `LocateUdsOffline` 的 `_context.SuppressBroadcast(...)`。复跑 `Locate_Offline_Evidence_Does_Not_Republish`，必须 RED（广播 2 次）。恢复。
- R14：删除 null 分支里的 `_udsOffline.SelectedTransaction = null`。复跑 `Locate_Offline_Evidence_Clears_Uds_Selection_On_EvidenceClear`，必须 RED。恢复。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/Workspace/Context/EvidenceLocator.cs tests/PeakCan.Host.App.Tests/Workspace/Context/EvidenceLocatorOfflineTests.cs
git commit -m "feat(workspace): locate uds offline evidence by coordinates with index check"
```

---

### Task 7: AI Handoff 对齐（锚点 / 指纹 / 回跳）

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/Uds/UdsLogAnalysisViewModel.cs`（`InterpretSelected`、`BuildUdsAnchor`）
- Modify: `src/PeakCan.Host.App/ViewModels/Ai/EvidenceLinkResolver.cs`
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（resolver 构造参数）
- Modify: `tests/PeakCan.Host.App.Tests/ViewModels/Uds/UdsLogHandoffTests.cs`
- Modify: `tests/PeakCan.Host.App.Tests/ViewModels/Ai/EvidenceLinkResolverTests.cs`

**Interfaces:**
- Consumes: `UdsOfflineEvidence`（Task 3）、`EvidenceLocator.TryLocateUdsOffline`（Task 6）。
- Produces:
  - `BuildUdsAnchor` 产出 `Origin = UdsOffline`、`ViewInstanceId = "uds.logAnalysis"`、`TransactionIndex = tx.Index`。
  - `EvidenceLinkResolver(WorkspaceContext, EvidenceLocator, ITraceViewHostAccessor)` — 去掉 `UdsLogAnalysisViewModel` 参数。

- [ ] **Step 1: 更新/新增测试**

`UdsLogHandoffTests.cs`：

- `Interpret_Selected_...` 增加 `evidence.ResourceFingerprint.Should().Be(vm.Report.SourceId);`
- `The_Anchor_Points_At_The_Final_Response_Frame`：

```csharp
anchor!.FrameIdRaw.Should().Be(0x7E8u);
anchor.FrameIsExtended.Should().BeFalse();
anchor.ChannelHandle.Should().Be(1);
anchor.ViewInstanceId.Should().Be("uds.logAnalysis");
anchor.Origin.Should().Be(EvidenceOrigin.UdsOffline);
anchor.TransactionIndex.Should().Be(vm.Report.Transactions[0].Index);
```

`EvidenceLinkResolverTests.cs`：

- 所有 `new EvidenceLinkResolver(context, locator, accessor, uds)` 去掉第四个参数。
- 定位器必须带离线 VM。给 `TraceRig` 加可选参数（既有无参调用零改动）：

```csharp
public TraceRig(UdsLogAnalysisViewModel? uds = null)
{
    Locator = new EvidenceLocator(
        Context,
        id => string.Equals(id, "trace", StringComparison.Ordinal) ? Trace : null,
        () => TraceInstanceIds,
        () => "trace",
        new SignalViewModel(),
        id => { Activated.Add(id); return true; },
        uds);
}
```

UDS 用例改为 `using var rig = new TraceRig(uds);`；需要「没有 Trace 实例」的用例改用：

```csharp
private static EvidenceLocator UdsLocator(UdsLogAnalysisViewModel uds)
    => new(new WorkspaceContext(), _ => null, () => Array.Empty<string>(), () => null,
        new SignalViewModel(), udsOffline: uds);
```

- 既有无锚点 / 换报告 / 旧序号三条用例的**文案断言要更新**：
  - `A_Uds_Evidence_Without_An_Anchor_Is_TargetGone_Not_A_Crash`：`Message` 改为
    `"该 AI 证据没有可定位的结论帧（离线报告只锚最终响应）"`。
  - `Uds_With_A_Different_Report_Is_TargetGone`：`Message` 含
    `"报告与证据来源不一致"`。
  - `Uds_With_A_Stale_Transaction_Index_Is_TargetGone`：其证据坐标来自事务 0、
    序号 999 → 现在会命中「证据序号与当前报告不一致」；断言 `Outcome == TargetGone`
    且 `Message` 含 `"证据序号与当前报告不一致"`。

- `UdsEvidence` 帮助方法里的 `new EvidenceRef(vm.Report.SourceId, ..., "uds.offline", Origin: EvidenceOrigin.Uds)` 改为：

```csharp
var tx = vm.Report!.Transactions[0];
var coordinate = UdsOfflineEvidence.CoordinateOf(vm.Report, tx)!.Value;
new EvidenceRef(vm.Report.SourceId, coordinate.ChannelHandle, coordinate.TimestampMicroseconds,
    UdsOfflineEvidence.ViewInstanceId,
    FrameIdRaw: coordinate.FrameIdRaw, FrameIsExtended: coordinate.IsExtended,
    Origin: EvidenceOrigin.UdsOffline, TransactionIndex: tx.Index)
```

- 新增：

```csharp
[Fact]
public async Task AI_Link_Without_Anchor_Fails_Explicitly()
{
    var uds = await NewUdsVmAsync();
    var resolver = new EvidenceLinkResolver(
        new WorkspaceContext(), UdsLocator(uds), new FakeAccessor(null));
    var evidence = HandoffCoordinator.CreateEvidence(
        HandoffOrigin.Uds, uds.Report!.SourceId, uds.Report.SourceId, null, null,
        new UdsSelected(1, 0x10, "SessionControl", "None", null),
        Array.Empty<ResourceRef>(), anchor: null);

    var result = resolver.Resolve(evidence);

    result.Outcome.Should().Be(LinkOutcome.TargetGone);
    result.Message.Should().Be("该 AI 证据没有可定位的结论帧（离线报告只锚最终响应）");
    uds.SelectedTransaction.Should().BeNull();
}

[Fact]
public async Task AI_Link_Rejects_Old_Index_When_Coordinates_Differ()
{
    var uds = await NewUdsVmAsync();                 // 一份报告，事务 #1
    var tx = uds.Report!.Transactions[0];
    var anchor = UdsOfflineEvidence.CoordinateOf(uds.Report, tx)!.Value
        with { FrameIdRaw = 0x123 };                 // 同源、同序号，坐标不同
    var evidence = HandoffCoordinator.CreateEvidence(
        HandoffOrigin.Uds, uds.Report.SourceId, uds.Report.SourceId, null, null,
        new UdsSelected(tx.Index, 0x10, "SessionControl", "Positive", null),
        Array.Empty<ResourceRef>(),
        new EvidenceRef(uds.Report.SourceId, anchor.ChannelHandle, anchor.TimestampMicroseconds,
            UdsOfflineEvidence.ViewInstanceId,
            FrameIdRaw: anchor.FrameIdRaw, FrameIsExtended: anchor.IsExtended,
            Origin: EvidenceOrigin.UdsOffline, TransactionIndex: tx.Index));

    var result = new EvidenceLinkResolver(
        new WorkspaceContext(), UdsLocator(uds), new FakeAccessor(null)).Resolve(evidence);

    result.Outcome.Should().Be(LinkOutcome.TargetGone, "坐标不一致时不得按旧序号猜一行");
    uds.SelectedTransaction.Should().BeNull();
}

// 需要 using Microsoft.Extensions.Logging.Abstractions;（NullLogger<T>）
[Fact]
public async Task AI_Link_Updates_Shared_Evidence_Without_Republish_Loop()
{
    var uds = await NewUdsVmAsync();
    var context = new WorkspaceContext();
    var locator = new EvidenceLocator(context, _ => null, () => Array.Empty<string>(),
        () => null, new SignalViewModel(), udsOffline: uds);
    using var publisher = new UdsOfflineSelectionPublisher(
        context, uds, NullLogger<UdsOfflineSelectionPublisher>.Instance);
    var tx = uds.Report!.Transactions[0];
    var coordinate = UdsOfflineEvidence.CoordinateOf(uds.Report, tx)!.Value;
    var evidence = HandoffCoordinator.CreateEvidence(
        HandoffOrigin.Uds, uds.Report.SourceId, uds.Report.SourceId, null, null,
        new UdsSelected(tx.Index, 0x10, "SessionControl", "Positive", null),
        Array.Empty<ResourceRef>(),
        new EvidenceRef(uds.Report.SourceId, coordinate.ChannelHandle, coordinate.TimestampMicroseconds,
            UdsOfflineEvidence.ViewInstanceId,
            FrameIdRaw: coordinate.FrameIdRaw, FrameIsExtended: coordinate.IsExtended,
            Origin: EvidenceOrigin.UdsOffline, TransactionIndex: tx.Index));
    var broadcasts = 0;
    context.SelectedEvidenceChanged += _ => broadcasts++;

    var result = new EvidenceLinkResolver(context, locator, new FakeAccessor(null)).Resolve(evidence);

    result.Outcome.Should().Be(LinkOutcome.Located);
    context.SelectedEvidence!.Origin.Should().Be(EvidenceOrigin.UdsOffline,
        "用户已跳到该事务，共享上下文应跟随");
    context.SelectedEvidence.TransactionIndex.Should().Be(tx.Index);
    broadcasts.Should().Be(1, "回跳只产生一次新发布，不得回环");
    evidence.Anchor.Should().NotBeNull("AI 快照不可变");
    locator.Dispose();
}
```

- [ ] **Step 2: 跑测试确认 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsLogHandoffTests|FullyQualifiedName~EvidenceLinkResolverTests"`
Expected: 编译失败（构造器签名）→ 行为 RED。

- [ ] **Step 3: 实现**

`UdsLogAnalysisViewModel.InterpretSelected`：`resourceFingerprint: null` → `resourceFingerprint: report.SourceId`。

`BuildUdsAnchor`：

```csharp
private static EvidenceRef? BuildUdsAnchor(UdsOfflineReport report, UdsOfflineTransaction tx)
{
    // AI Handoff 只锚结论帧：None / Suppressed 返回 null（与共享证据的
    // 「没有结论帧就用请求帧」不同用途，不能合并成一条规则）。
    if (tx.FinalKind is not (UdsFinalKind.Positive or UdsFinalKind.Negative))
        return null;
    if (UdsOfflineEvidence.CoordinateOf(report, tx) is not { } coordinate)
        return null;

    return new EvidenceRef(
        report.SourceId,
        coordinate.ChannelHandle,
        coordinate.TimestampMicroseconds,
        UdsOfflineEvidence.ViewInstanceId,
        FrameIdRaw: coordinate.FrameIdRaw,
        FrameIsExtended: coordinate.IsExtended,
        Origin: EvidenceOrigin.UdsOffline,
        TransactionIndex: tx.Index);
}
```

`EvidenceLinkResolver.cs`：删 `_udsOffline` 字段与构造参数；`Resolve` 在 unresolved 检查之后、通用 Anchor 判空之前分流 UDS：

```csharp
if (evidence.Origin == HandoffOrigin.Uds)
    return ResolveUds(evidence);
```

`ResolveUds`：

```csharp
private LinkResult ResolveUds(HandoffEvidence evidence)
{
    if (evidence.Anchor is not { } anchor)
        return new LinkResult(LinkOutcome.TargetGone,
            "该 AI 证据没有可定位的结论帧（离线报告只锚最终响应）");

    return _locator.TryLocateUdsOffline(anchor, out var failure)
        ? new LinkResult(LinkOutcome.Located,
            "该证据来自离线报告，已回到分析页的对应事务（离线报告不参与实时帧定位）")
        : new LinkResult(LinkOutcome.TargetGone, failure);
}
```

`AppShell.xaml.cs`：`new EvidenceLinkResolver(_workspaceContext, _evidenceLocator, ChatToolContext)`。

- [ ] **Step 4: 跑测试确认 GREEN**

Run: 同 Step 2。Expected: 全部 PASS。

- [ ] **Step 5: 反向验证 R19**

把 `ResolveUds` 改回「`evidence.Selected is UdsSelected u` 且 `_udsOffline.TrySelectTransaction(u.TransactionIndex)`」（需要把 VM 参数临时加回定位器或用 `TryLocateUdsOffline` 的 index-only 变体）。复跑 `AI_Link_Rejects_Old_Index_When_Coordinates_Differ`，必须 RED（选中了错误事务）。恢复。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/ViewModels src/PeakCan.Host.App/AppShell.xaml.cs tests/PeakCan.Host.App.Tests/ViewModels
git commit -m "feat(ai): route uds evidence links through offline coordinate checks"
```

---

### Task 8: 组合根接线与壳测试

**Files:**
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs`
- Modify: `tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs`

**Interfaces:**
- Consumes: Task 4 的 publisher、Task 6 的定位器参数。
- Produces:
  - `AppShell.OfflineEvidenceLogger`（可选属性，`ILogger<UdsOfflineSelectionPublisher>`）
  - 壳初始化时创建 `_udsOfflinePublisher`，释放时 Dispose。

- [ ] **Step 1: 写失败测试**

在 `AppShellDockShellTests.cs` 的 4e-4 区域加（文件顶部需要
`using PeakCan.Host.Core.Analysis.Uds;` 与 `using PeakCan.Host.App.Workspace.Context;`）：

```csharp
private static UdsOfflineReport OfflineReportWithOneTransaction()
{
    var request = new UdsOfflinePdu(UdsDirectionRole.Request, new byte[] { 0x10, 0x01 },
        0.1, 0.1, 0, 0, new[] { 0 }, false, true, Array.Empty<string>());
    var response = new UdsOfflinePdu(UdsDirectionRole.Response, new byte[] { 0x50, 0x01 },
        0.2, 0.2, 1, 1, new[] { 1 }, false, true, Array.Empty<string>());
    var transaction = new UdsOfflineTransaction(request, new[] { response },
        UdsFinalKind.Positive, 0, null, false, false, false, Array.Empty<string>()) { Index = 1 };

    return UdsOfflineFixtures.Report() with
    {
        SourceId = UdsOfflineFixtures.FingerprintA,
        Transactions = new[] { transaction },
        Evidence = new[]
        {
            new UdsFrameEvidence(0, 0.1, 1, 0x7E0, false, true,
                UdsFrameClass.MatchedDiagnostic, null, "SingleFrame", 3, new byte[] { 0x02, 0x10, 0x01 }),
            new UdsFrameEvidence(1, 0.2, 1, 0x7E8, false, false,
                UdsFrameClass.MatchedDiagnostic, null, "SingleFrame", 3, new byte[] { 0x02, 0x50, 0x01 }),
        },
    };
}

private static EvidenceRef OfflineEvidenceFor(UdsOfflineReport report, UdsOfflineTransaction tx)
{
    var c = UdsOfflineEvidence.CoordinateOf(report, tx)!.Value;
    return new EvidenceRef(report.SourceId, c.ChannelHandle, c.TimestampMicroseconds,
        UdsOfflineEvidence.ViewInstanceId,
        FrameIdRaw: c.FrameIdRaw, FrameIsExtended: c.IsExtended,
        Origin: EvidenceOrigin.UdsOffline, TransactionIndex: tx.Index);
}

[Fact]
public void Shell_Publishes_And_Locates_Offline_Selection_Through_Production_Wiring()
{
    RunSta(() =>
    {
        var logAnalysis = NewLogAnalysis();
        var report = OfflineReportWithOneTransaction();
        logAnalysis.Report = report;
        var shellVm = AppShellViewModelTests.NewVm(
            udsVm: AppShellViewModelTests.NewUdsVmForTests(logAnalysis));
        var shell = NewShell(NewStore(), shellVm, udsLogAnalysis: logAnalysis);
        try
        {
            ShowShell(shell);
            logAnalysis.Presenter = shell;   // 生产组合根在构造期回设；测试壳没有该流程
            var context = shell.WorkspaceContext!;
            var tx = report.Transactions[0];

            logAnalysis.SelectedTransaction = tx;
            context.SelectedEvidence.Should().NotBeNull("选中必须经生产接线发布");
            context.SelectedEvidence!.Origin.Should().Be(EvidenceOrigin.UdsOffline);
            context.SelectedEvidence.TransactionIndex.Should().Be(tx.Index);

            context.ClearSelectedEvidence();
            logAnalysis.SelectedTransaction.Should().BeNull("清空联动：离线页不得残留高亮");

            context.PublishUdsEvidence(OfflineEvidenceFor(report, tx));
            logAnalysis.SelectedTransaction.Should().BeSameAs(tx,
                "定位器必须经壳把事务选回来并激活 uds.logAnalysis");
        }
        finally
        {
            shell.Close();
        }
    });
}

[Fact]
public void Shell_Disposed_OfflinePublisher_Stops_Publishing()
{
    RunSta(() =>
    {
        var logAnalysis = NewLogAnalysis();
        var report = OfflineReportWithOneTransaction();
        logAnalysis.Report = report;
        var shellVm = AppShellViewModelTests.NewVm(
            udsVm: AppShellViewModelTests.NewUdsVmForTests(logAnalysis));
        var shell = NewShell(NewStore(), shellVm, udsLogAnalysis: logAnalysis);
        ShowShell(shell);
        var context = shell.WorkspaceContext!;

        shell.Close();
        logAnalysis.SelectedTransaction = report.Transactions[0];

        context.SelectedEvidence.Should().BeNull("壳释放后发布者必须退订");
    });
}
```

- [ ] **Step 2: 跑测试确认 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppShellDockShellTests"`
Expected: 两条新用例 FAIL（context 无证据/仍发布）。

- [ ] **Step 3: 实现壳接线**

`AppShell.xaml.cs`：

- 字段（`_udsOfflineSourceTracker` 之后）：

```csharp
// 9d：离线选中 → 共享证据。绑壳生命周期，与 tracker 同建同释。
private UdsOfflineSelectionPublisher? _udsOfflinePublisher;

/// <summary>9d：组合根注入的日志器；测试壳不注入时用 NullLogger。</summary>
public Microsoft.Extensions.Logging.ILogger<UdsOfflineSelectionPublisher>? OfflineEvidenceLogger { get; set; }
```

- `InitializeDockShell`：

```csharp
if (UdsLogAnalysis is { } logAnalysis)
{
    _udsOfflineSourceTracker = new UdsOfflineSourceTracker(_workspaceContext, logAnalysis);
    // Report 只用于清空；发布由 SelectedTransaction 驱动（spec §3.3）。
    _udsOfflinePublisher = new UdsOfflineSelectionPublisher(
        _workspaceContext, logAnalysis,
        OfflineEvidenceLogger
        ?? Microsoft.Extensions.Logging.Abstractions
            .NullLogger<UdsOfflineSelectionPublisher>.Instance);
}
```

- 定位器构造追加 `udsOffline: UdsLogAnalysis`。
- `DisposeWorkspaceContext`：

```csharp
_udsOfflinePublisher?.Dispose();
_udsOfflinePublisher = null;
_udsOfflineSourceTracker?.Dispose();
_udsOfflineSourceTracker = null;
```

`WindowAndHostedServicesFlow.cs` 的对象初始化器（`UdsLogAnalysis = udsLogAnalysis,` 之后）加：

```csharp
// 9d：发布器的 warning 必须进生产日志，否则「选中不可发布」只能靠猜。
OfflineEvidenceLogger = sp.GetRequiredService<
    Microsoft.Extensions.Logging.ILogger<
        PeakCan.Host.App.Workspace.Context.UdsOfflineSelectionPublisher>>(),
```

- [ ] **Step 4: 跑测试确认 GREEN**

Run: 同 Step 2。Expected: 全部 PASS（含既有 108 条量级）。

- [ ] **Step 5: 反向验证 R15 / R16**

- R15：删掉 `_udsOfflinePublisher = new ...` 的构造（保留字段）。复跑 `Shell_Publishes_And_Locates_Offline_Selection_Through_Production_Wiring`，必须 RED（选中后 context 无证据）。恢复。
- R16：删掉 `DisposeWorkspaceContext` 里的 `_udsOfflinePublisher?.Dispose();`。复跑 `Shell_Disposed_OfflinePublisher_Stops_Publishing`，必须 RED。恢复。

- [ ] **Step 6: Commit**

```bash
git add src/PeakCan.Host.App/AppShell.xaml.cs src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs tests/PeakCan.Host.App.Tests/Views/AppShellDockShellTests.cs
git commit -m "feat(host): wire uds offline evidence publisher and locator"
```

---

## 验收

全部任务完成后：

1. 定向回归：`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Workspace|FullyQualifiedName~Uds|FullyQualifiedName~Ai"`。
2. 反向验证 R1–R19 全部执行过，且每行都因**行为断言**变红（不得因编译失败或别的断言顺带变红）。
3. 对照 spec §7 逐条确认：本计划只证明「稳定身份 + 发布 + 同报告定位 + 可见失败 + 不误清」，**不**声称 `sharedEvidence` 持久化、重启恢复或 TraceViewer 证据覆盖。
4. 不 commit 到 `main`、不 push、不合并；等用户明确指示。

## 已知边界

- 部分报告（`IsPartial`）没有事务：发布器与定位器都不为它造事务（生产不可达状态）。
- 9f 的 UDS 成功重绑定依赖 9e 的 runtime 映射；本计划不实现。
- 坐标匹配的复杂度：定位一次是「事务数 + 证据数」两遍扫描，对大日志可接受；不做持久索引。
