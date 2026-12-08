# PeakCan Host MCP 服务 实现计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 让 Claude Code 通过 stdio MCP 调用 peakcan-host 的 18 个 trace 分析工具，不需要打开桌面版。

**Architecture:** 新增 `PeakCan.Host.Analysis`（net10.0，无 UI）承载 13 个分析工具与 DBC/NM/J1939 服务；新增 `PeakCan.Host.Mcp`（net10.0）提供 MCP 宿主、5 个会话工具、多源薄 store 与 headless 上下文。桌面 App 与 MCP 共用分析工具，上下文各有一份实现。

**Tech Stack:** .NET 10、C#、`ModelContextProtocol` 2.4.1、xUnit 2.9、FluentAssertions 8.10、NSubstitute 5.3、CommunityToolkit.Mvvm 8.4。

**Spec:** `docs/superpowers/specs/2026-12-07-peakcan-mcp-server-design.md`

## Global Constraints

- `PeakCan.Host.Analysis` 与 `PeakCan.Host.Mcp` 的 TFM 都是 `net10.0`；不得引用 `System.Windows`、`PresentationFramework`、`PeakCan.Host.Infrastructure`。
- MCP SDK 固定 `ModelContextProtocol` **2.4.1**。
- MCP 暴露 **18 个工具**：13 个分析工具 + 5 个会话工具。
- 分析工具的参数 schema 与错误信封不改；描述允许在适配层按 headless 覆盖。
- stdout 只允许 MCP 协议帧；日志只能关闭或写 stderr。
- 不迁 `TraceSessionService`、`TraceSessionRegistry`、`TraceSource`、调色板、`.tmtrace` 持久化。
- 只跑**定向测试**（`--filter`），不跑全量；不跑与本任务无关的测试集合。
- **提交纪律**：用户全局规则要求 commit/push 只在用户明确要求时执行。本计划的每个 Commit 步骤是「候选提交」，执行者必须在提交前取得用户确认；未获确认时只完成代码与测试，不执行 `git commit`。
- 版本单一来源：`src/Directory.Build.props`；本计划不 bump 版本。

## Review Focus

1. **相对路径 / cwd**：agent 传相对路径时，错误必须带 `cwd` 与 `resolved_path`，不能只说 "file not found"。
2. **DBC 与 trace 不匹配**：`search_signals` 仍可能有命中，但信号值全错。`load_trace.dbc_coverage.matched_ids == 0` 必须显式暴露，不能静默。
3. **未加载 DBC 时调用分析工具**：必须返回 `no DBC loaded` 的明确错误，不能返回空数组让 agent 误判「总线上没有」。
4. **重复加载同一 trace**：不能悄悄加载两份导致统计翻倍；必须返回同一 `source_id` 并标 `duplicate:true`。
5. **J1939 无 TP 帧**：重组结果为空时行为必须与原始帧完全一致，不能报错或返回空。

---

## 批次 1：Analysis 公共库

### Task 1: 创建 Analysis 项目并接线

**Files:**
- Create: `src/PeakCan.Host.Analysis/PeakCan.Host.Analysis.csproj`
- Modify: `PeakCan.Host.slnx`
- Modify: `src/PeakCan.Host.App/PeakCan.Host.App.csproj`
- Create: `tests/PeakCan.Host.Analysis.Tests/PeakCan.Host.Analysis.Tests.csproj`
- Modify: `PeakCan.Host.slnx`（测试项目）

**Interfaces:**
- Produces: 程序集 `PeakCan.Host.Analysis`（后续所有 `using PeakCan.Host.Analysis.*` 的宿主）。

- [ ] **Step 1: 创建项目文件**

`src/PeakCan.Host.Analysis/PeakCan.Host.Analysis.csproj`：

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <RootNamespace>PeakCan.Host.Analysis</RootNamespace>
    <AssemblyName>PeakCan.Host.Analysis</AssemblyName>
  </PropertyGroup>

  <ItemGroup>
    <ProjectReference Include="..\PeakCan.Host.Core\PeakCan.Host.Core.csproj" />
  </ItemGroup>

  <ItemGroup>
    <PackageReference Include="CommunityToolkit.Mvvm" />
    <PackageReference Include="Microsoft.Extensions.Logging.Abstractions" />
  </ItemGroup>

</Project>
```

测试项目：`tests/PeakCan.Host.Analysis.Tests/PeakCan.Host.Analysis.Tests.csproj`：

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <IsPackable>false</IsPackable>
  </PropertyGroup>

  <ItemGroup>
    <ProjectReference Include="..\..\src\PeakCan.Host.Analysis\PeakCan.Host.Analysis.csproj" />
  </ItemGroup>

  <ItemGroup>
    <PackageReference Include="Microsoft.NET.Test.Sdk" />
    <PackageReference Include="xunit" />
    <PackageReference Include="xunit.runner.visualstudio" />
    <PackageReference Include="FluentAssertions" />
    <PackageReference Include="NSubstitute" />
  </ItemGroup>

</Project>
```

- [ ] **Step 2: 接线到解决方案与 App**

`PeakCan.Host.slnx` 的 `/src/` 下加：

```xml
<Project Path="src/PeakCan.Host.Analysis/PeakCan.Host.Analysis.csproj" />
```

`/tests/` 下加：

```xml
<Project Path="tests/PeakCan.Host.Analysis.Tests/PeakCan.Host.Analysis.Tests.csproj" />
```

`src/PeakCan.Host.App/PeakCan.Host.App.csproj` 的 `ItemGroup`（现有 ProjectReference 那一组）加：

```xml
<ProjectReference Include="..\PeakCan.Host.Analysis\PeakCan.Host.Analysis.csproj" />
```

- [ ] **Step 3: 构建验证**

```bash
dotnet build src/PeakCan.Host.Analysis/PeakCan.Host.Analysis.csproj
```

Expected: `0 errors, 0 warnings`。

- [ ] **Step 4: Commit（需用户确认）**

```bash
git add src/PeakCan.Host.Analysis tests/PeakCan.Host.Analysis.Tests PeakCan.Host.slnx src/PeakCan.Host.App/PeakCan.Host.App.csproj
git commit -m "build: add PeakCan.Host.Analysis library skeleton"
```

---

### Task 2: 迁移 WatchedSignalRow / WatchedSignalGroup

**Files:**
- Move: `src/PeakCan.Host.App/ViewModels/WatchedSignalRow.cs` → `src/PeakCan.Host.Analysis/ViewModels/WatchedSignalRow.cs`
- Move: `src/PeakCan.Host.App/ViewModels/WatchedSignalRow/*.cs` → `src/PeakCan.Host.Analysis/ViewModels/WatchedSignalRow/`
- Move: `src/PeakCan.Host.App/ViewModels/WatchedSignalGroup*.cs` → `src/PeakCan.Host.Analysis/ViewModels/`
- Modify: `src/PeakCan.Host.App/Composition/Converters/DoubleNanToStringConverter.cs`（常量改为引用 Analysis）

**Interfaces:**
- Produces: `PeakCan.Host.Analysis.ViewModels.WatchedSignalRow` / `WatchedSignalGroup`；后续 `IChatToolContext` 依赖它们。

- [ ] **Step 1: 先解耦转换器常量**

查当前占位符值：

```bash
grep -n "Placeholder" src/PeakCan.Host.App/Composition/Converters/DoubleNanToStringConverter.cs
```

在 Analysis 新建 `src/PeakCan.Host.Analysis/ViewModels/SignalDisplayConstants.cs`：

```csharp
namespace PeakCan.Host.Analysis.ViewModels;

/// <summary>
/// 分析层共享的显示常量。桌面端 WPF 转换器改为引用这里，
/// 避免 ViewModel 类型反向依赖 PresentationFramework。
/// </summary>
public static class SignalDisplayConstants
{
    /// <summary>值为 NaN 时的占位文本。值与 DoubleNanToStringConverter.Placeholder 一致。</summary>
    public const string Placeholder = "—";
}
```

把 `DoubleNanToStringConverter.Placeholder` 改为：

```csharp
public const string Placeholder = SignalDisplayConstants.Placeholder;
```

如果原值不是 `—`，以 `grep` 结果为准，两处必须相同。

- [ ] **Step 2: 移动文件并改命名空间**

```bash
mkdir -p src/PeakCan.Host.Analysis/ViewModels/WatchedSignalRow
git mv src/PeakCan.Host.App/ViewModels/WatchedSignalRow.cs src/PeakCan.Host.Analysis/ViewModels/WatchedSignalRow.cs
git mv src/PeakCan.Host.App/ViewModels/WatchedSignalRow/*.cs src/PeakCan.Host.Analysis/ViewModels/WatchedSignalRow/
git mv src/PeakCan.Host.App/ViewModels/WatchedSignalGroup*.cs src/PeakCan.Host.Analysis/ViewModels/
grep -rl "namespace PeakCan.Host.App.ViewModels" src/PeakCan.Host.Analysis/ViewModels \
  | xargs sed -i 's/namespace PeakCan\.Host\.App\.ViewModels/namespace PeakCan.Host.Analysis.ViewModels/'
```

删除 Analysis 侧的 `using PeakCan.Host.App.Composition.Converters;`：

```bash
grep -rl "using PeakCan.Host.App.Composition.Converters" src/PeakCan.Host.Analysis/ViewModels \
  | xargs sed -i '/using PeakCan\.Host\.App\.Composition\.Converters;/d'
```

把 `DoubleNanToStringConverter.Placeholder` 替换为 `SignalDisplayConstants.Placeholder`：

```bash
grep -rl "DoubleNanToStringConverter.Placeholder" src/PeakCan.Host.Analysis/ViewModels \
  | xargs sed -i 's/DoubleNanToStringConverter\.Placeholder/SignalDisplayConstants.Placeholder/g'
```

- [ ] **Step 3: App 侧补 global using**

新建 `src/PeakCan.Host.App/GlobalUsings.Analysis.cs`：

```csharp
// 迁移过渡：WatchedSignalRow 等类型已移到 Analysis，统一在此引入，
// 避免逐个文件改 using。
global using PeakCan.Host.Analysis.ViewModels;
```

- [ ] **Step 4: 构建 + 定向测试**

```bash
dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WatchedSignal"
```

Expected: 构建 0 errors；测试全绿。若 App 还有 `PeakCan.Host.App.ViewModels.WatchedSignalRow` 的显式引用导致 CS0234，删除该显式 using 后重试。

- [ ] **Step 5: Commit（需用户确认）**

```bash
git add -A src/PeakCan.Host.Analysis src/PeakCan.Host.App
git commit -m "refactor: move WatchedSignalRow into Analysis"
```

---

### Task 3: 迁移工具基类、上下文接口、DTO 与辅助类

**Files:**
- Move: `src/PeakCan.Host.App/Services/ChatTools/ChatToolBase.cs`
- Move: `IChatToolContext.cs`
- Move: `ChatToolDtos.cs`、`NmToolDtos.cs`、`NmToolOutput.cs`、`NmEventPrivacy.cs`、`NmPromptRules.cs`、`J1939GapNotice.cs`、`SignalKeyResolver.cs`
- 目标目录：`src/PeakCan.Host.Analysis/ChatTools/`

**Interfaces:**
- Produces: `PeakCan.Host.Analysis.ChatTools.ChatToolBase`、`IChatToolContext`、`TraceInfo`、`DbcInfo`、`NmToolQuery`、`NmToolSnapshot`、`WatchMutationResult`。

- [ ] **Step 1: 移动并改命名空间**

```bash
mkdir -p src/PeakCan.Host.Analysis/ChatTools
git mv src/PeakCan.Host.App/Services/ChatTools/ChatToolBase.cs src/PeakCan.Host.Analysis/ChatTools/
git mv src/PeakCan.Host.App/Services/ChatTools/IChatToolContext.cs src/PeakCan.Host.Analysis/ChatTools/
git mv src/PeakCan.Host.App/Services/ChatTools/ChatToolDtos.cs src/PeakCan.Host.Analysis/ChatTools/
git mv src/PeakCan.Host.App/Services/ChatTools/NmToolDtos.cs src/PeakCan.Host.Analysis/ChatTools/
git mv src/PeakCan.Host.App/Services/ChatTools/NmToolOutput.cs src/PeakCan.Host.Analysis/ChatTools/
git mv src/PeakCan.Host.App/Services/ChatTools/NmEventPrivacy.cs src/PeakCan.Host.Analysis/ChatTools/
git mv src/PeakCan.Host.App/Services/ChatTools/NmPromptRules.cs src/PeakCan.Host.Analysis/ChatTools/
git mv src/PeakCan.Host.App/Services/ChatTools/J1939GapNotice.cs src/PeakCan.Host.Analysis/ChatTools/
git mv src/PeakCan.Host.App/Services/ChatTools/SignalKeyResolver.cs src/PeakCan.Host.Analysis/ChatTools/
grep -rl "namespace PeakCan.Host.App.Services.ChatTools" src/PeakCan.Host.Analysis/ChatTools \
  | xargs sed -i 's/namespace PeakCan\.Host\.App\.Services\.ChatTools/namespace PeakCan.Host.Analysis.ChatTools/'
```

- [ ] **Step 2: 修正 Analysis 内部的 using**

`IChatToolContext.cs` 需要引入 `PeakCan.Host.Analysis.ViewModels`（`WatchedSignalRow`）：

```csharp
using PeakCan.Host.Analysis.ViewModels;
```

`NmToolDtos.cs` 若引用 `PeakCan.Host.App.Services.Trace` 的类型，改为 Analysis 内的类型或接口（编译错误逐个处理，优先引入 `PeakCan.Host.Analysis.Session`）。

- [ ] **Step 3: App 侧 global using 扩展**

`src/PeakCan.Host.App/GlobalUsings.Analysis.cs` 增加：

```csharp
global using PeakCan.Host.Analysis.ChatTools;
```

- [ ] **Step 4: 构建 + 定向测试**

```bash
dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ChatToolBaseErrorContract|FullyQualifiedName~ChatToolsRegression"
```

Expected: 全绿。

- [ ] **Step 5: Commit（需用户确认）**

```bash
git add -A src/PeakCan.Host.Analysis src/PeakCan.Host.App
git commit -m "refactor: move chat tool contracts and DTOs into Analysis"
```

---

### Task 4: 迁移 13 个分析工具

**Files:**
- Move: `SearchSignalsTool.cs`、`GetSignalOverviewTool.cs`、`AnomalyScanTool.cs`、`GetDbcSignalTool.cs`、`GetDbcMessageTool.cs`、`FindRelatedSignalsTool.cs`、`SearchSignalTraceTool.cs`、`AnalyzeTimingSequenceTool.cs`、`GetTraceInfoTool.cs`、`GetDbcInfoTool.cs`、`GetNmProfileTool.cs`、`GetNmOverviewTool.cs`、`GetNmEventsTool.cs`
- 目标：`src/PeakCan.Host.Analysis/ChatTools/`
- 保留在 App：`ProposeToWatchListTool.cs`、`RemoveFromWatchListTool.cs`、`SeekToTimeTool.cs`、`GetAnchorInfoTool.cs`、`CreateGroupTool.cs`、`AddToGroupTool.cs`、`RemoveFromGroupTool.cs`、`SetGroupNotesTool.cs`、`SetSignalAliasTool.cs`

**Interfaces:**
- Consumes: Task 3 的 `ChatToolBase` / `IChatToolContext`。
- Produces: `PeakCan.Host.Analysis.ChatTools.SearchSignalsTool` 等 13 个类型。

- [ ] **Step 1: 移动 13 个文件**

```bash
cd D:/claude_proj2/peakcan-host
for f in SearchSignalsTool GetSignalOverviewTool AnomalyScanTool GetDbcSignalTool GetDbcMessageTool FindRelatedSignalsTool SearchSignalTraceTool AnalyzeTimingSequenceTool GetTraceInfoTool GetDbcInfoTool GetNmProfileTool GetNmOverviewTool GetNmEventsTool; do
  git mv "src/PeakCan.Host.App/Services/ChatTools/$f.cs" src/PeakCan.Host.Analysis/ChatTools/
done
grep -rl "namespace PeakCan.Host.App.Services.ChatTools" src/PeakCan.Host.Analysis/ChatTools \
  | xargs sed -i 's/namespace PeakCan\.Host\.App\.Services\.ChatTools/namespace PeakCan.Host.Analysis.ChatTools/'
```

- [ ] **Step 2: 修正 13 个工具的 using**

删除 `using PeakCan.Host.App.ViewModels;`，改为：

```csharp
using PeakCan.Host.Analysis.ViewModels;
```

其余 using 的归属是确定的：

- `PeakCan.HIL.Core.Dbc`（`DbcDocument` / `Signal` / `Message`）、`PeakCan.Host.Core.Replay`（`ReplayFrame`）、`PeakCan.Host.Core.Analysis.Nm`（`NmProfile` / `NmReport`）：保持不变。
- `PeakCan.Host.App.Services.ChatTools`：已由命名空间替换覆盖。
- 如果编译错误指出某个工具仍引用 `PeakCan.Host.App.Services.*` 的具体类型，说明该工具不该在这个批次迁走——停下来核对该文件，不要用新类型去“凑”编译。

- [ ] **Step 3: 保留的 9 个工具补 using**

它们仍在 `namespace PeakCan.Host.App.Services.ChatTools`，通过 App 的 global using 已能访问 Analysis 的基类；若报 CS0246，在文件顶部显式加：

```csharp
using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Analysis.ViewModels;
```

- [ ] **Step 4: 构建 + 13 个工具的定向测试**

```bash
dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~SearchSignalsToolTests|FullyQualifiedName~GetSignalOverviewToolTests|FullyQualifiedName~AnomalyScanToolTests|FullyQualifiedName~GetDbcSignalToolTests|FullyQualifiedName~GetDbcMessageToolTests|FullyQualifiedName~FindRelatedSignalsToolTests|FullyQualifiedName~SearchSignalTraceToolTests|FullyQualifiedName~AnalyzeTimingSequenceToolTests|FullyQualifiedName~GetTraceInfoToolTests|FullyQualifiedName~GetDbcInfoToolTests|FullyQualifiedName~GetNmProfileToolTests|FullyQualifiedName~GetNmOverviewToolTests|FullyQualifiedName~GetNmEventsToolTests"
```

Expected: 全绿。

- [ ] **Step 5: Commit（需用户确认）**

```bash
git add -A src/PeakCan.Host.Analysis src/PeakCan.Host.App
git commit -m "refactor: move 13 analysis tools into Analysis"
```

---

### Task 5: 新增 ISessionSources 并改造 NmAnalysisService 依赖

**Files:**
- Create: `src/PeakCan.Host.Analysis/Session/ISessionSources.cs`
- Modify: `src/PeakCan.Host.App/Services/Nm/NmAnalysisService.cs`
- Create: `src/PeakCan.Host.App/Services/Trace/SessionSourcesAdapter.cs`
- Modify: DI 注册（`src/PeakCan.Host.App/Composition/` 下注册 `NmAnalysisService` 的文件）
- Test: `tests/PeakCan.Host.Analysis.Tests/Session/ISessionSourcesTests.cs`（先用 fake 验证契约）

**Interfaces:**
- Produces:
  ```csharp
  namespace PeakCan.Host.Analysis.Session;

  public interface ISessionSources
  {
      string? MasterSourceId { get; }
      IReadOnlyList<string> SourceIds { get; }
      ITraceViewerService? GetService(string sourceId);
      IReadOnlyList<ReplayFrame> GetFrames(string sourceId);
  }
  ```
- Consumes: `ITraceViewerService`（Core）。

- [ ] **Step 1: 写失败测试**

`tests/PeakCan.Host.Analysis.Tests/Session/ISessionSourcesTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.Analysis.Session;
using PeakCan.Host.Core.Replay;
using Xunit;

namespace PeakCan.Host.Analysis.Tests.Session;

public sealed class ISessionSourcesTests
{
    [Fact]
    public void Contract_CanBeImplementedWithoutAppTypes()
    {
        ISessionSources sources = new FakeSources();
        sources.MasterSourceId.Should().Be("s1");
        sources.SourceIds.Should().Equal("s1");
        sources.GetFrames("s1").Should().BeEmpty();
    }

    private sealed class FakeSources : ISessionSources
    {
        public string? MasterSourceId => "s1";
        public IReadOnlyList<string> SourceIds => ["s1"];
        public ITraceViewerService? GetService(string sourceId) => null;
        public IReadOnlyList<ReplayFrame> GetFrames(string sourceId) => [];
    }
}
```

- [ ] **Step 2: 运行测试确认失败**

```bash
dotnet test tests/PeakCan.Host.Analysis.Tests/PeakCan.Host.Analysis.Tests.csproj --filter "FullyQualifiedName~ISessionSourcesTests"
```

Expected: FAIL（`ISessionSources` 不存在）。

- [ ] **Step 3: 实现接口**

`src/PeakCan.Host.Analysis/Session/ISessionSources.cs`：

```csharp
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.Analysis.Session;

/// <summary>
/// NM 分析需要的会话视图。桌面端由 TraceSessionRegistry + TraceSessionService
/// 适配实现；headless 端由 HeadlessTraceStore 实现。
/// </summary>
public interface ISessionSources
{
    string? MasterSourceId { get; }
    IReadOnlyList<string> SourceIds { get; }
    ITraceViewerService? GetService(string sourceId);
    IReadOnlyList<ReplayFrame> GetFrames(string sourceId);
}
```

- [ ] **Step 4: 改 NmAnalysisService 构造**

把构造的两个参数 `ITraceSessionRegistry registry, ITraceSessionService session` 替换为 `ISessionSources sources`；字段 `_registry` 改为 `_sources`；所有 `_session.MasterSourceId` 改为 `_sources.MasterSourceId`；`_registry.GetService(...)` 改为 `_sources.GetService(...)`；`_registry.Sources` 改为 `_sources.SourceIds`。构造签名：

```csharp
public NmAnalysisService(
    ISessionSources sources,
    DbcService dbcService)
{
    _sources = sources ?? throw new ArgumentNullException(nameof(sources));
    _dbcService = dbcService ?? throw new ArgumentNullException(nameof(dbcService));
}
```

- [ ] **Step 5: 桌面适配器**

`src/PeakCan.Host.App/Services/Trace/SessionSourcesAdapter.cs`：

```csharp
using PeakCan.Host.Analysis.Session;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.App.Services.Trace;

public sealed class SessionSourcesAdapter : ISessionSources
{
    private readonly ITraceSessionRegistry _registry;
    private readonly ITraceSessionService _session;

    public SessionSourcesAdapter(ITraceSessionRegistry registry, ITraceSessionService session)
    {
        _registry = registry;
        _session = session;
    }

    public string? MasterSourceId => _session.MasterSourceId;

    public IReadOnlyList<string> SourceIds =>
        _registry.Sources.Select(s => s.SourceId).ToArray();

    public ITraceViewerService? GetService(string sourceId) => _registry.GetService(sourceId);

    public IReadOnlyList<ReplayFrame> GetFrames(string sourceId) => _registry.GetFrames(sourceId);
}
```

在 `src/PeakCan.Host.App/Composition/AppHostBuilder/ViewModelsBatch2Flow.cs:155`（`services.AddSingleton<NmAnalysisService>()` 之前）注册适配器：

```csharp
services.AddSingleton<PeakCan.Host.Analysis.Session.ISessionSources,
                      PeakCan.Host.App.Services.Trace.SessionSourcesAdapter>();
```

`AddSingleton<NmAnalysisService>()` 保持不变；DI 会用 `ISessionSources` 解析新构造函数。

- [ ] **Step 6: 运行 NM 定向测试**

```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~NmAnalysisServiceTests|FullyQualifiedName~NmPanelFlowTests"
```

Expected: 全绿。

- [ ] **Step 7: Commit（需用户确认）**

```bash
git add -A src/PeakCan.Host.Analysis src/PeakCan.Host.App tests/PeakCan.Host.Analysis.Tests
git commit -m "refactor: narrow NmAnalysisService to ISessionSources"
```

---

### Task 6: 迁移 DbcService

**Files:**
- Move: `src/PeakCan.Host.App/Services/DbcService.cs` → `src/PeakCan.Host.Analysis/Dbc/DbcService.cs`
- Move: `src/PeakCan.Host.App/Services/DbcService/` → `src/PeakCan.Host.Analysis/Dbc/DbcService/`
- Move: `src/PeakCan.Host.App/Services/DbcOptions.cs` → `src/PeakCan.Host.Analysis/Dbc/DbcOptions.cs`

**Interfaces:**
- Produces: `PeakCan.Host.Analysis.Dbc.DbcService`（`Current`、`LoadAsync`、`DbcLoaded`、`LoadFailed`）。
- Note: `DbcService.LoadAsync` 失败时保留旧 `Current`，会话工具必须自己检测（Task 14）。

- [ ] **Step 1: 移动并改命名空间**

```bash
mkdir -p src/PeakCan.Host.Analysis/Dbc/DbcService
git mv src/PeakCan.Host.App/Services/DbcService.cs src/PeakCan.Host.Analysis/Dbc/DbcService.cs
git mv src/PeakCan.Host.App/Services/DbcService/*.cs src/PeakCan.Host.Analysis/Dbc/DbcService/
git mv src/PeakCan.Host.App/Services/DbcOptions.cs src/PeakCan.Host.Analysis/Dbc/DbcOptions.cs
grep -rl "namespace PeakCan.Host.App.Services" src/PeakCan.Host.Analysis/Dbc \
  | xargs sed -i 's/namespace PeakCan\.Host\.App\.Services/namespace PeakCan.Host.Analysis.Dbc/'
```

- [ ] **Step 2: App 侧 global using 扩展**

```csharp
global using PeakCan.Host.Analysis.Dbc;
```

- [ ] **Step 3: 构建 + DBC 定向测试**

```bash
dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DbcServiceTests|FullyQualifiedName~DbcView"
```

Expected: 全绿。

- [ ] **Step 4: Commit（需用户确认）**

```bash
git add -A src/PeakCan.Host.Analysis src/PeakCan.Host.App
git commit -m "refactor: move DbcService into Analysis"
```

---

### Task 7: 迁移 NmAnalysisService

**Files:**
- Move: `src/PeakCan.Host.App/Services/Nm/NmAnalysisService.cs` → `src/PeakCan.Host.Analysis/Nm/NmAnalysisService.cs`
- 不迁：`NmProfileWatcher.cs`（桌面目录监听）、`NmReportWriter.cs`（桌面导出）。两者都不被 `NmAnalysisService` 引用。

**Interfaces:**
- Consumes: Task 5 的 `ISessionSources`、Task 6 的 `DbcService`。
- Produces: `PeakCan.Host.Analysis.Nm.NmAnalysisService`。

- [ ] **Step 1: 移动并改命名空间**

```bash
mkdir -p src/PeakCan.Host.Analysis/Nm
git mv src/PeakCan.Host.App/Services/Nm/NmAnalysisService.cs src/PeakCan.Host.Analysis/Nm/
grep -rl "namespace PeakCan.Host.App.Services.Nm" src/PeakCan.Host.Analysis/Nm \
  | xargs sed -i 's/namespace PeakCan\.Host\.App\.Services\.Nm/namespace PeakCan.Host.Analysis.Nm/'
```

- [ ] **Step 2: 修正 using**

`using PeakCan.Host.App.Services.ChatTools;` → `using PeakCan.Host.Analysis.ChatTools;`；`using PeakCan.Host.App.Services.Trace;` 删除（依赖已改为 `ISessionSources`）。

- [ ] **Step 3: App 侧 global using 扩展**

```csharp
global using PeakCan.Host.Analysis.Nm;
```

- [ ] **Step 4: 构建 + NM 定向测试**

```bash
dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~Nm"
```

Expected: 全绿。

- [ ] **Step 5: Commit（需用户确认）**

```bash
git add -A src/PeakCan.Host.Analysis src/PeakCan.Host.App
git commit -m "refactor: move NmAnalysisService into Analysis"
```

---

### Task 8: 迁移 J1939 重组服务

**Files:**
- Move: `src/PeakCan.Host.App/Services/J1939/J1939ReassemblyService.cs` → `src/PeakCan.Host.Analysis/J1939/`
- Move: `src/PeakCan.Host.App/Services/J1939/J1939VirtualFrameMerger.cs` → `src/PeakCan.Host.Analysis/J1939/`
- Move: 这两个文件依赖的模型类型（如 `ReassembledJ1939Message` 所在文件）

**Interfaces:**
- Produces: `PeakCan.Host.Analysis.J1939.J1939ReassemblyService.Reassemble(IReadOnlyList<ReplayFrame>)` 与 `J1939VirtualFrameMerger.ToVirtualFrames(...)`。

- [ ] **Step 1: 移动并改命名空间**

```bash
mkdir -p src/PeakCan.Host.Analysis/J1939
git mv src/PeakCan.Host.App/Services/J1939/J1939ReassemblyService.cs src/PeakCan.Host.Analysis/J1939/
git mv src/PeakCan.Host.App/Services/J1939/J1939VirtualFrameMerger.cs src/PeakCan.Host.Analysis/J1939/
grep -rl "namespace PeakCan.Host.App.Services.J1939" src/PeakCan.Host.Analysis/J1939 \
  | xargs sed -i 's/namespace PeakCan\.Host\.App\.Services\.J1939/namespace PeakCan.Host.Analysis.J1939/'
```

- [ ] **Step 2: App 侧 global using 扩展**

```csharp
global using PeakCan.Host.Analysis.J1939;
```

- [ ] **Step 3: 构建 + J1939 定向测试**

```bash
dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~J1939"
```

Expected: 全绿。

- [ ] **Step 4: Commit（需用户确认）**

```bash
git add -A src/PeakCan.Host.Analysis src/PeakCan.Host.App
git commit -m "refactor: move J1939 reassembly into Analysis"
```

---

### Task 9: 架构守卫与批次 1 验收

**Files:**
- Create: `tests/PeakCan.Host.Analysis.Tests/Architecture/AnalysisLayeringTests.cs`
- Modify: 现有 NetArchTest 测试（按红项更新）

**Interfaces:**
- Consumes: 批次 1 全部迁移结果。
- Produces: 后续批次可依赖的层次保证。

- [ ] **Step 1: 写架构测试**

```csharp
using System.Reflection;
using FluentAssertions;
using NetArchTest.Rules;
using Xunit;

namespace PeakCan.Host.Analysis.Tests.Architecture;

public sealed class AnalysisLayeringTests
{
    private static readonly Assembly Analysis = typeof(PeakCan.Host.Analysis.Session.ISessionSources).Assembly;

    [Fact]
    public void Analysis_DoesNotReferenceWpfOrInfrastructure()
    {
        var result = Types.InAssembly(Analysis)
            .ShouldNot()
            .HaveDependencyOnAny(
                "System.Windows",
                "PresentationFramework",
                "WindowsBase",
                "PeakCan.Host.Infrastructure")
            .GetResult();

        result.IsSuccessful.Should().BeTrue(
            string.Join(", ", result.FailingTypeNames ?? []));
    }
}
```

- [ ] **Step 2: 运行架构测试**

```bash
dotnet test tests/PeakCan.Host.Analysis.Tests/PeakCan.Host.Analysis.Tests.csproj --filter "FullyQualifiedName~AnalysisLayeringTests"
```

Expected: PASS。若红，按失败类型名把残留依赖移回 App。

- [ ] **Step 3: 跑批次 1 的总定向集合**

```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ChatTools|FullyQualifiedName~Nm|FullyQualifiedName~J1939|FullyQualifiedName~Dbc"
```

Expected: 全绿。

- [ ] **Step 4: Commit（需用户确认）**

```bash
git add -A tests/PeakCan.Host.Analysis.Tests
git commit -m "test: guard Analysis layering"
```

---

## 批次 2：MCP 宿主

### Task 10: 创建 MCP 项目与 stdio 骨架

**Files:**
- Create: `src/PeakCan.Host.Mcp/PeakCan.Host.Mcp.csproj`
- Create: `src/PeakCan.Host.Mcp/Program.cs`
- Modify: `Directory.Packages.props`（加 `ModelContextProtocol` 版本）
- Modify: `PeakCan.Host.slnx`
- Create: `tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj`

**Interfaces:**
- Produces: 可运行的 `peakcan-mcp` 进程，`initialize` + `tools/list` 可用。

- [ ] **Step 1: 包版本**

`Directory.Packages.props` 加：

```xml
<!-- MCP server SDK，固定 2.4.1（spike 验证版本） -->
<PackageVersion Include="ModelContextProtocol" Version="2.4.1" />
<PackageVersion Include="Microsoft.Extensions.Hosting" Version="10.0.9" />
```

- [ ] **Step 2: 项目文件**

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <RootNamespace>PeakCan.Host.Mcp</RootNamespace>
    <AssemblyName>peakcan-mcp</AssemblyName>
  </PropertyGroup>

  <ItemGroup>
    <ProjectReference Include="..\PeakCan.Host.Analysis\PeakCan.Host.Analysis.csproj" />
  </ItemGroup>

  <ItemGroup>
    <PackageReference Include="ModelContextProtocol" />
    <PackageReference Include="Microsoft.Extensions.Hosting" />
    <PackageReference Include="Microsoft.Extensions.Logging.Console" />
  </ItemGroup>

</Project>
```

- [ ] **Step 3: 最小 Program.cs**

```csharp
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

var builder = Host.CreateApplicationBuilder(args);

// stdout 属于 MCP 协议，日志一律走 stderr。
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation { Name = "peakcan-mcp", Version = "1.0.0" };
    })
    .WithStdioServerTransport()
    .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult
    {
        Tools = [new Tool { Name = "ping", Description = "health check", InputSchema = null }],
    }))
    .WithCallToolHandler((request, _) =>
    {
        if (request.Params?.Name != "ping")
        {
            return ValueTask.FromResult(new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = "unknown tool" }],
            });
        }

        return ValueTask.FromResult(new CallToolResult
        {
            Content = [new TextContentBlock { Text = "pong" }],
        });
    });

await builder.Build().RunAsync();
```

- [ ] **Step 4: 端到端冒烟**

先构建：

```bash
dotnet build src/PeakCan.Host.Mcp/PeakCan.Host.Mcp.csproj
```

用仓库内的探针客户端（复制自 spike）发 `initialize` + `tools/list` + `tools/call ping`，断言 stdout 每行都是 JSON。探针脚本路径：`tests/PeakCan.Host.Mcp.Tests/scripts/stdio_probe.py`（Create）。

```python
"""MCP stdio 冒烟：逐条发送并校验响应。用法：python -I stdio_probe.py <exe> <line1> ..."""
import json, subprocess, sys

exe, *requests = sys.argv[1:]
proc = subprocess.Popen([exe], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                        stderr=subprocess.PIPE, text=True, encoding="utf-8", bufsize=1)
for raw in requests:
    msg = json.loads(raw)
    proc.stdin.write(json.dumps(msg, ensure_ascii=False) + "\n")
    proc.stdin.flush()
    if "id" not in msg:
        continue
    while True:
        line = proc.stdout.readline()
        if not line:
            raise SystemExit("server closed stdout")
        reply = json.loads(line)
        if reply.get("id") == msg["id"]:
            print(json.dumps(reply, ensure_ascii=False))
            break
proc.stdin.close()
proc.wait(timeout=30)
```

运行：

```bash
python -I tests/PeakCan.Host.Mcp.Tests/scripts/stdio_probe.py \
  src/PeakCan.Host.Mcp/bin/Debug/net10.0/peakcan-mcp.exe \
  '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"probe","version":"1"}}}' \
  '{"jsonrpc":"2.0","method":"notifications/initialized"}' \
  '{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}'
```

Expected: id=1 返回 `serverInfo.name=peakcan-mcp`；id=2 的 `tools` 包含 `ping`。

- [ ] **Step 5: Commit（需用户确认）**

```bash
git add -A src/PeakCan.Host.Mcp tests/PeakCan.Host.Mcp.Tests Directory.Packages.props PeakCan.Host.slnx
git commit -m "feat(mcp): add stdio server skeleton"
```

---

### Task 11: HeadlessTraceStore（多源薄 store）

**Files:**
- Create: `src/PeakCan.Host.Mcp/Session/HeadlessTraceStore.cs`
- Test: `tests/PeakCan.Host.Mcp.Tests/Session/HeadlessTraceStoreTests.cs`

**Interfaces:**
- Consumes: `PeakCan.Host.Core.Replay.TraceViewerService`、`ISessionSources`。
- Produces:
  ```csharp
  public sealed class HeadlessTraceStore : ISessionSources, IAsyncDisposable
  {
      public int Count { get; }
      public string? MasterSourceId { get; }
      public IReadOnlyList<string> SourceIds { get; }
      public IReadOnlyList<TraceEntry> Entries { get; }
      public Task<LoadResult> LoadAsync(string path, CancellationToken ct);
      public Task<bool> UnloadAsync(string sourceId);
      public void Reset();
      public ITraceViewerService? GetService(string sourceId);
      public IReadOnlyList<ReplayFrame> GetFrames(string sourceId);
  }
  public sealed record TraceEntry(string SourceId, string Path, string DisplayName, int FrameCount, double Duration, IReadOnlyList<ushort> Channels, bool IsMaster);
  public sealed record LoadResult(string SourceId, bool Duplicate);
  ```

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.Host.Mcp.Session;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.Session;

public sealed class HeadlessTraceStoreTests
{
    private const string AscA = "Fixtures/Can/Logging.asc";
    private const string AscB = "Fixtures/Can/gbt27930-charge-hiccup-1.3s.asc";

    [Fact]
    public async Task Load_AssignsMasterAndReportsChannels()
    {
        await using var store = new HeadlessTraceStore();
        var r = await store.LoadAsync(AscA, default);
        store.MasterSourceId.Should().Be(r.SourceId);
        store.Entries.Single().Channels.Should().Contain((ushort)1);
    }

    [Fact]
    public async Task Load_SamePathTwice_ReturnsSameSourceId()
    {
        await using var store = new HeadlessTraceStore();
        var a = await store.LoadAsync(AscA, default);
        var b = await store.LoadAsync(AscA, default);
        b.SourceId.Should().Be(a.SourceId);
        b.Duplicate.Should().BeTrue();
        store.Count.Should().Be(1);
    }

    [Fact]
    public async Task Unload_Master_FallsBackToFirstRemaining()
    {
        await using var store = new HeadlessTraceStore();
        var a = await store.LoadAsync(AscA, default);
        var b = await store.LoadAsync(AscB, default);
        (await store.UnloadAsync(a.SourceId)).Should().BeTrue();
        store.MasterSourceId.Should().Be(b.SourceId);
    }
}
```

测试项目 csproj 需要复制 fixture：

```xml
<ItemGroup>
  <Content Include="..\PeakCan.Host.App.Tests\Fixtures\Can\Logging.asc"
           Link="Fixtures\Can\Logging.asc" CopyToOutputDirectory="PreserveNewest" />
  <Content Include="..\PeakCan.Host.App.Tests\Fixtures\Can\gbt27930-charge-hiccup-1.3s.asc"
           Link="Fixtures\Can\gbt27930-charge-hiccup-1.3s.asc" CopyToOutputDirectory="PreserveNewest" />
  <Content Include="..\PeakCan.Host.App.Tests\Fixtures\Can\pure_electric_v4.6.dbc"
           Link="Fixtures\Can\pure_electric_v4.6.dbc" CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

- [ ] **Step 2: 运行确认失败**

```bash
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj --filter "FullyQualifiedName~HeadlessTraceStoreTests"
```

Expected: FAIL（类型不存在）。

- [ ] **Step 3: 实现 store**

```csharp
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PeakCan.Host.Analysis.Session;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.Mcp.Session;

public sealed record TraceEntry(
    string SourceId,
    string Path,
    string DisplayName,
    int FrameCount,
    double Duration,
    IReadOnlyList<ushort> Channels,
    bool IsMaster);

public sealed record LoadResult(string SourceId, bool Duplicate);

public sealed class HeadlessTraceStore : ISessionSources, IAsyncDisposable
{
    private const int MaxSources = 10;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private int _nextId;
    private string? _master;

    private sealed record Entry(string SourceId, string Path, string DisplayName, ITraceViewerService Service);

    public int Count => _entries.Count;

    public string? MasterSourceId => _master;

    public IReadOnlyList<string> SourceIds => _entries.Keys.ToArray();

    public IReadOnlyList<TraceEntry> Entries =>
        _entries.Values
            .Select(e => new TraceEntry(
                e.SourceId,
                e.Path,
                e.DisplayName,
                e.Service.LoadedFrames.Count,
                e.Service.TotalDuration,
                e.Service.LoadedFrames.Select(f => f.Channel).Distinct().OrderBy(c => c).ToArray(),
                string.Equals(e.SourceId, _master, StringComparison.Ordinal)))
            .ToArray();

    public async Task<LoadResult> LoadAsync(string path, CancellationToken ct)
    {
        var full = Path.GetFullPath(path);
        var existing = _entries.Values.FirstOrDefault(
            e => string.Equals(e.Path, full, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) return new LoadResult(existing.SourceId, Duplicate: true);

        if (_entries.Count >= MaxSources)
            throw new InvalidOperationException(
                $"source limit reached ({MaxSources}); call remove_trace or reset_session");

        var service = new TraceViewerService(NullLogger<TraceViewerService>.Instance);
        await service.LoadAsync(full, ct).ConfigureAwait(false);

        var id = $"src-{++_nextId}";
        _entries[id] = new Entry(id, full, Path.GetFileName(full), service);
        _master ??= id;
        return new LoadResult(id, Duplicate: false);
    }

    public Task<bool> UnloadAsync(string sourceId)
    {
        if (!_entries.Remove(sourceId, out var entry)) return Task.FromResult(false);
        (entry.Service as IDisposable)?.Dispose();
        if (string.Equals(_master, sourceId, StringComparison.Ordinal))
            _master = _entries.Keys.FirstOrDefault();
        return Task.FromResult(true);
    }

    public void Reset()
    {
        foreach (var entry in _entries.Values)
            (entry.Service as IDisposable)?.Dispose();
        _entries.Clear();
        _master = null;
    }

    public ITraceViewerService? GetService(string sourceId) =>
        _entries.TryGetValue(sourceId, out var e) ? e.Service : null;

    public IReadOnlyList<ReplayFrame> GetFrames(string sourceId) =>
        GetService(sourceId)?.LoadedFrames ?? [];

    public ValueTask DisposeAsync()
    {
        Reset();
        return ValueTask.CompletedTask;
    }
}
```

- [ ] **Step 4: 运行测试确认通过**

```bash
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj --filter "FullyQualifiedName~HeadlessTraceStoreTests"
```

Expected: PASS。

- [ ] **Step 5: Commit（需用户确认）**

```bash
git add -A src/PeakCan.Host.Mcp tests/PeakCan.Host.Mcp.Tests
git commit -m "feat(mcp): add headless multi-source trace store"
```

---

### Task 12: HeadlessChatToolContext

**Files:**
- Create: `src/PeakCan.Host.Mcp/Context/SessionFrameComposer.cs`
- Create: `src/PeakCan.Host.Mcp/Context/HeadlessChatToolContext.cs`
- Test: `tests/PeakCan.Host.Mcp.Tests/Context/HeadlessChatToolContextTests.cs`

**Interfaces:**
- Consumes: `IChatToolContext`、`HeadlessTraceStore`、`DbcService`、`NmAnalysisService`、`J1939ReassemblyService`、`J1939VirtualFrameMerger`。
- Produces:
  ```csharp
  public static class SessionFrameComposer
  {
      public static IReadOnlyList<ReplayFrame> Compose(
          IReadOnlyList<ReplayFrame> raw,
          J1939ReassemblyService reassembly);
  }
  public sealed class HeadlessChatToolContext : IChatToolContext, IDisposable
  {
      public HeadlessChatToolContext(HeadlessTraceStore store, DbcService dbc, NmAnalysisService nm);
      public void InvalidateFrames(string sourceId);
      public void ClearFrameCache();
  }
  ```

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.HIL.Core.J1939;
using PeakCan.Host.Analysis.J1939;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Core.J1939;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.Nm;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.Context;

public sealed class HeadlessChatToolContextTests
{
    private static HeadlessChatToolContext NewContext()
    {
        var store = new HeadlessTraceStore();
        var dbc = new DbcService(NullLogger<DbcService>.Instance);
        return new HeadlessChatToolContext(store, dbc, new NmAnalysisService(store, dbc));
    }

    [Fact]
    public void UnsupportedMembers_ThrowNotSupported()
    {
        using var ctx = NewContext();
        Assert.Throws<NotSupportedException>(() => ctx.Seek(1.0));
        Assert.Throws<NotSupportedException>(() => ctx.CreateGroup("g", null));
    }

    [Fact]
    public void Anchors_AreNaN()
    {
        using var ctx = NewContext();
        double.IsNaN(ctx.AnchorTimestampSeconds).Should().BeTrue();
        double.IsNaN(ctx.BlueAnchorTimestampSeconds).Should().BeTrue();
    }

    [Fact]
    public void Compose_AppendsReassembledMultiFrameSignal()
    {
        // 复用 J1939ReassemblyServiceTests 的 BAM 构造方式：49 字节、7 包、PGN 0xEC00/0xEB00。
        var payload = Enumerable.Range(0, 49).Select(i => (byte)(i + 1)).ToArray();
        var frames = new List<ReplayFrame>();
        var cmId = J1939Id.Compose(6, 0x00EC00, 0x01, 0xFF);
        var dtId = J1939Id.Compose(6, 0x00EB00, 0x01, 0xFF);
        frames.Add(new ReplayFrame(1.0, cmId, 8,
            TpCmMessage.Bam((ushort)payload.Length, 7, 0x00FEF1).Encode(), FrameFlags.None, true));
        for (var i = 0; i < 7; i++)
        {
            var take = Math.Min(7, payload.Length - i * 7);
            var chunk = payload.Skip(i * 7).Take(take).ToArray();
            frames.Add(new ReplayFrame(1.01 + i * 0.01, dtId, 8,
                new TpDtMessage((byte)(i + 1), chunk).Encode(), FrameFlags.None, true));
        }

        var composed = SessionFrameComposer.Compose(frames, new J1939ReassemblyService());
        composed.Count.Should().BeGreaterThan(frames.Count);
    }

    [Fact]
    public void Compose_NoTpFrames_ReturnsRawFramesUnchanged()
    {
        var raw = new List<ReplayFrame>
        {
            new(0.1, 0x100, 8, new byte[8], FrameFlags.None),
            new(0.2, 0x200, 8, new byte[8], FrameFlags.None),
        };
        SessionFrameComposer.Compose(raw, new J1939ReassemblyService()).Should().Equal(raw);
    }
}
```

- [ ] **Step 2: 运行确认失败**

```bash
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj --filter "FullyQualifiedName~HeadlessChatToolContextTests"
```

Expected: FAIL（`SessionFrameComposer` / `HeadlessChatToolContext` 不存在）。

- [ ] **Step 3: 实现 SessionFrameComposer**

```csharp
using PeakCan.Host.Analysis.J1939;
using PeakCan.Host.Core.Replay;

namespace PeakCan.Host.Mcp.Context;

public static class SessionFrameComposer
{
    /// <summary>
    /// 原始帧 + J1939 虚拟帧。无 TP.CM/TP.DT 时原样返回，不复制列表。
    /// </summary>
    public static IReadOnlyList<ReplayFrame> Compose(
        IReadOnlyList<ReplayFrame> raw,
        J1939ReassemblyService reassembly)
    {
        if (raw.Count == 0) return raw;
        var virtualFrames = J1939VirtualFrameMerger.ToVirtualFrames(reassembly.Reassemble(raw));
        return virtualFrames.Count == 0 ? raw : raw.Concat(virtualFrames).ToArray();
    }
}
```

- [ ] **Step 4: 实现 HeadlessChatToolContext**

```csharp
using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.J1939;
using PeakCan.Host.Analysis.Nm;
using PeakCan.Host.Analysis.ViewModels;
using PeakCan.Host.Core.Replay;
using PeakCan.Host.Mcp.Session;

namespace PeakCan.Host.Mcp.Context;

public sealed class HeadlessChatToolContext : IChatToolContext, IDisposable
{
    private readonly HeadlessTraceStore _store;
    private readonly DbcService _dbc;
    private readonly NmAnalysisService _nm;
    private readonly J1939ReassemblyService _j1939 = new();
    private readonly Dictionary<string, IReadOnlyList<ReplayFrame>> _composedCache = new(StringComparer.Ordinal);

    public HeadlessChatToolContext(HeadlessTraceStore store, DbcService dbc, NmAnalysisService nm)
    {
        _store = store;
        _dbc = dbc;
        _nm = nm;
    }

    public double AnchorTimestampSeconds => double.NaN;
    public double BlueAnchorTimestampSeconds => double.NaN;
    public DbcDocument? CurrentDbc => _dbc.Current;
    public IReadOnlyList<WatchedSignalRow> WatchedSignals => [];
    public bool HasJ1939Reassembly =>
        _store.SourceIds.Any(id => GetFrames(id).Count > _store.GetFrames(id).Count);
    public IReadOnlyList<string> LoadedSourceIds => _store.SourceIds;

    public IReadOnlyList<ReplayFrame> GetFrames(string sourceId)
    {
        if (_composedCache.TryGetValue(sourceId, out var cached)) return cached;
        var composed = SessionFrameComposer.Compose(_store.GetFrames(sourceId), _j1939);
        _composedCache[sourceId] = composed;
        return composed;
    }

    public void InvalidateFrames(string sourceId) => _composedCache.Remove(sourceId);
    public void ClearFrameCache() => _composedCache.Clear();

    public TraceInfo GetTraceInfo()
    {
        var sources = _store.Entries
            .Select(e => new TraceSourceInfo(e.SourceId, e.DisplayName, e.Path, e.FrameCount, null))
            .ToArray();
        return new TraceInfo(
            sources.Select(e => _store.GetService(e.SourceId)?.TotalDuration ?? 0).DefaultIfEmpty(0).Max(),
            sources.Length,
            _dbc.Current is not null,
            _dbc.Current?.SourcePath,
            0,
            null,
            sources);
    }

    public DbcInfo GetDbcInfo()
    {
        var doc = _dbc.Current;
        return doc is null
            ? new DbcInfo(null, 0, 0, [], null)
            : new DbcInfo(
                doc.Version,
                doc.Messages.Count,
                doc.Messages.Sum(m => m.Signals.Count),
                doc.Nodes.Select(n => n.Name).ToArray(),
                string.IsNullOrEmpty(doc.SourcePath) ? null : doc.SourcePath);
    }

    public Task<NmToolSnapshot> GetNmSnapshotAsync(NmToolQuery query, CancellationToken ct) =>
        _nm.GetSnapshotAsync(query, ct);

    public void AddWatchedSignals(IEnumerable<WatchedSignalRow> rows) => throw new NotSupportedException();
    public WatchMutationResult RemoveWatchedSignal(string signalKey, string? messageName = null) => throw new NotSupportedException();
    public void RefreshAtAnchor(double timestampSeconds) => throw new NotSupportedException();
    public void RefreshAtAnchorBlue(double timestampSeconds) => throw new NotSupportedException();
    public bool Seek(double timestampSeconds) => throw new NotSupportedException();
    public string CreateGroup(string name, IReadOnlyList<string>? signalKeys) => throw new NotSupportedException();
    public int AddToGroup(string groupId, IReadOnlyList<string> signalKeys) => throw new NotSupportedException();
    public int RemoveFromGroup(string groupId, IReadOnlyList<string> signalKeys) => throw new NotSupportedException();
    public void SetGroupNotes(string groupId, string notes) => throw new NotSupportedException();
    public WatchMutationResult SetSignalAlias(string signalKey, string? alias, string? messageName = null) => throw new NotSupportedException();
    public IReadOnlyList<WatchedSignalGroup> SignalGroups => [];

    public void Dispose() => ClearFrameCache();
}
```

- [ ] **Step 5: 运行测试确认通过**

```bash
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj --filter "FullyQualifiedName~HeadlessChatToolContextTests"
```

Expected: PASS（4 个用例）。

- [ ] **Step 4: 运行测试**

```bash
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj --filter "FullyQualifiedName~HeadlessChatToolContextTests"
```

Expected: PASS。

- [ ] **Step 5: Commit（需用户确认）**

```bash
git add -A src/PeakCan.Host.Mcp tests/PeakCan.Host.Mcp.Tests
git commit -m "feat(mcp): add headless chat tool context"
```

---

### Task 13: McpToolAdapter 与 SerialGate

**Files:**
- Create: `src/PeakCan.Host.Mcp/Adapter/McpToolAdapter.cs`
- Create: `src/PeakCan.Host.Mcp/Adapter/SerialGate.cs`
- Test: `tests/PeakCan.Host.Mcp.Tests/Adapter/McpToolAdapterTests.cs`

**Interfaces:**
- Consumes: `IChatTool`（hil-core）、`ChatToolDefinition`。
- Produces:
  ```csharp
  public static class McpToolAdapter
  {
      public static IReadOnlyList<Tool> BuildTools(
          IEnumerable<IChatTool> tools,
          IReadOnlyDictionary<string, string>? descriptionOverrides = null);

      public static Task<CallToolResult> InvokeAsync(
          string toolName, IChatTool tool, string argsJson, CancellationToken ct);
  }
  public sealed class SerialGate
  {
      public Task<IDisposable> EnterAsync(CancellationToken ct);
  }
  ```

- [ ] **Step 1: 写失败测试**

```csharp
using FluentAssertions;
using PeakCan.Host.Mcp.Adapter;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.Adapter;

public sealed class McpToolAdapterTests
{
    [Fact]
    public async Task SerialGate_RunsCallersOneAtATime()
    {
        var gate = new SerialGate();
        var active = 0;
        var maxActive = 0;
        var tasks = Enumerable.Range(0, 8).Select(async _ =>
        {
            using var _ = await gate.EnterAsync(default);
            var now = Interlocked.Increment(ref active);
            InterlockedMax(ref maxActive, now);
            await Task.Delay(20);
            Interlocked.Decrement(ref active);
        });
        await Task.WhenAll(tasks);
        maxActive.Should().Be(1);
    }

    [Fact]
    public async Task InvokeAsync_AnalyzeTiming_TruncatesLargeEventList()
    {
        var events = string.Join(",", Enumerable.Range(0, 250).Select(i => $"{{\"i\":{i}}}"));
        var tool = new FakeTool("analyze_timing_sequence",
            $$"""{"events":[{{events}}],"total_events":250}""");

        var result = await McpToolAdapter.InvokeAsync("analyze_timing_sequence", tool, "{}", default);
        var text = ((TextContentBlock)result.Content[0]).Text;
        var node = System.Text.Json.Nodes.JsonNode.Parse(text)!;
        node["events"]!.AsArray().Count.Should().Be(200);
        node["truncated"]!.GetValue<bool>().Should().BeTrue();
        node["total_events"]!.GetValue<int>().Should().Be(250);
        result.IsError.Should().BeFalse();
    }

    [Fact]
    public async Task InvokeAsync_TopLevelError_MarksIsError()
    {
        var tool = new FakeTool("search_signals", """{"error":"no dbc","hint":"load_dbc"}""");
        var result = await McpToolAdapter.InvokeAsync("search_signals", tool, "{}", default);
        result.IsError.Should().BeTrue();
    }

    [Fact]
    public async Task InvokeAsync_NestedError_StaysSuccess()
    {
        var tool = new FakeTool("get_signal_overview",
            """{"signals":[{"key":"0x1.A","error":"no frames"}]}""");
        var result = await McpToolAdapter.InvokeAsync("get_signal_overview", tool, "{}", default);
        result.IsError.Should().BeFalse();
    }

    private sealed class FakeTool(string name, string response) : IChatTool
    {
        public string Name => name;
        public ChatToolDefinition Definition { get; } =
            new(name, "test", System.Text.Json.Nodes.JsonNode.Parse("""{"type":"object"}""")!);
        public Task<string> ExecuteAsync(string argsJson, CancellationToken ct) =>
            Task.FromResult(response);
    }

    internal static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = target) < value && Interlocked.CompareExchange(ref target, value, current) != current) { }
    }
}
```

测试文件需要 `using PeakCan.HIL.Core.Analysis.Chat;` 与 `using ModelContextProtocol.Protocol;`。

- [ ] **Step 2: 运行确认失败**

```bash
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj --filter "FullyQualifiedName~McpToolAdapterTests"
```

Expected: FAIL。

- [ ] **Step 3: 实现 SerialGate**

```csharp
namespace PeakCan.Host.Mcp.Adapter;

public sealed class SerialGate
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        return new Releaser(_gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) gate.Release();
        }
    }
}
```

- [ ] **Step 4: 实现适配器**

```csharp
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using PeakCan.HIL.Core.Analysis.Chat;

namespace PeakCan.Host.Mcp.Adapter;

public static class McpToolAdapter
{
    public static IReadOnlyList<Tool> BuildTools(
        IEnumerable<IChatTool> tools,
        IReadOnlyDictionary<string, string>? descriptionOverrides = null)
    {
        return tools.Select(t =>
        {
            var def = t.Definition;
            var description = descriptionOverrides?.TryGetValue(t.Name, out var o) == true
                ? o
                : def.Description;
            return new Tool
            {
                Name = t.Name,
                Description = description,
                InputSchema = JsonSerializer.SerializeToElement(def.Parameters),
            };
        }).ToArray();
    }

    private const int MaxTimingEvents = 200;

    public static async Task<CallToolResult> InvokeAsync(
        string toolName, IChatTool tool, string argsJson, CancellationToken ct)
    {
        var text = await tool.ExecuteAsync(argsJson, ct).ConfigureAwait(false);
        if (string.Equals(toolName, "analyze_timing_sequence", StringComparison.Ordinal))
            text = TruncateEvents(text, MaxTimingEvents);

        return new CallToolResult
        {
            IsError = IsTopLevelError(text),
            Content = [new TextContentBlock { Text = text }],
        };
    }

    /// <summary>
    /// 只截断 events 数组；其他结构原样返回。截断后补 truncated / total_events，
    /// 不改变工具自身的 schema 契约。
    /// </summary>
    private static string TruncateEvents(string json, int max)
    {
        if (JsonNode.Parse(json) is not JsonObject obj) return json;
        if (obj["events"] is not JsonArray events || events.Count <= max) return json;

        var total = events.Count;
        var kept = new JsonArray();
        foreach (var item in events.Take(max))
            kept.Add(item?.DeepClone());

        obj["events"] = kept;
        obj["truncated"] = true;
        obj["total_events"] = total;
        return obj.ToJsonString();
    }

    private static bool IsTopLevelError(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node is not JsonObject obj) return false;
            if (obj.ContainsKey("error")) return true;
            return obj["ok"] is JsonValue v && v.TryGetValue<bool>(out var ok) && !ok;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
```

- [ ] **Step 5: 运行测试**

```bash
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj --filter "FullyQualifiedName~McpToolAdapterTests"
```

Expected: PASS。

- [ ] **Step 6: Commit（需用户确认）**

```bash
git add -A src/PeakCan.Host.Mcp tests/PeakCan.Host.Mcp.Tests
git commit -m "feat(mcp): add tool adapter and serial gate"
```

---

### Task 14: 5 个会话管理工具

**Files:**
- Create: `src/PeakCan.Host.Mcp/Tools/SessionTools.cs`
- Test: `tests/PeakCan.Host.Mcp.Tests/Tools/SessionToolsTests.cs`

**Interfaces:**
- Consumes: `HeadlessTraceStore`、`DbcService`、`HeadlessChatToolContext`。
- Produces: `SessionTools.LoadTraceAsync`、`RemoveTraceAsync`、`LoadDbcAsync`、`ResetSession`、`ListLoadedSources`，返回 JSON 字符串。

- [ ] **Step 1: 写失败测试（覆盖 Review Focus 1–4）**

```csharp
using FluentAssertions;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Mcp.Tools;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.Tools;

public sealed class SessionToolsTests
{
    [Fact]
    public async Task LoadDbc_MissingFile_ReturnsErrorAndKeepsPrevious()
    {
        var tools = new SessionTools(new HeadlessTraceStore(), new DbcService(NullLogger<DbcService>.Instance));
        var first = await tools.LoadDbcAsync("Fixtures/Can/pure_electric_v4.6.dbc", default);
        var second = await tools.LoadDbcAsync("Fixtures/missing.dbc", default);
        first.Should().Contain("\"ok\":true");
        second.Should().Contain("\"ok\":false");
        second.Should().Contain("previous_retained");
    }

    [Fact]
    public async Task LoadTrace_RelativeMissing_ErrorContainsCwd()
    {
        var tools = new SessionTools(new HeadlessTraceStore(), new DbcService(NullLogger<DbcService>.Instance));
        var reply = await tools.LoadTraceAsync("nope.asc", default);
        reply.Should().Contain("cwd");
        reply.Should().Contain("resolved_path");
    }

    [Fact]
    public async Task ResetSession_ClearsEverything()
    {
        var tools = new SessionTools(new HeadlessTraceStore(), new DbcService(NullLogger<DbcService>.Instance));
        await tools.LoadTraceAsync("Fixtures/Can/Logging.asc", default);
        var reply = tools.ResetSession();
        reply.Should().Contain("\"ok\":true");
        tools.ListLoadedSources().Should().Contain("\"traces\":[]");
    }
}
```

- [ ] **Step 2: 运行确认失败**

```bash
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj --filter "FullyQualifiedName~SessionToolsTests"
```

Expected: FAIL。

- [ ] **Step 3: 实现**

```csharp
using System.Text.Json;
using System.Text.Json.Nodes;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Mcp.Session;

namespace PeakCan.Host.Mcp.Tools;

public sealed class SessionTools
{
    private readonly HeadlessTraceStore _store;
    private readonly DbcService _dbc;

    public SessionTools(HeadlessTraceStore store, DbcService dbc)
    {
        _store = store;
        _dbc = dbc;
    }

    public async Task<string> LoadTraceAsync(string path, CancellationToken ct)
    {
        var cwd = Directory.GetCurrentDirectory();
        var resolved = Path.GetFullPath(path);
        if (!File.Exists(resolved))
        {
            return Error("trace file not found", $"cwd={cwd}; resolved_path={resolved}");
        }

        try
        {
            var result = await _store.LoadAsync(resolved, ct).ConfigureAwait(false);
            var entry = _store.Entries.Single(e => e.SourceId == result.SourceId);
            return JsonSerializer.Serialize(new
            {
                ok = true,
                source_id = result.SourceId,
                display_name = entry.DisplayName,
                path = entry.Path,
                frames = entry.FrameCount,
                duration = entry.Duration,
                channels = entry.Channels,
                is_master = entry.IsMaster,
                duplicate = result.Duplicate,
                dbc_coverage = Coverage(_store.GetFrames(result.SourceId)),
            });
        }
        catch (Exception ex)
        {
            return Error(ex.Message, $"cwd={cwd}; resolved_path={resolved}");
        }
    }

    public Task<string> RemoveTraceAsync(string sourceId)
    {
        var removed = _store.UnloadAsync(sourceId).GetAwaiter().GetResult();
        return Task.FromResult(removed
            ? JsonSerializer.Serialize(new { ok = true, removed, master_after = _store.MasterSourceId })
            : Error("unknown source_id", "call list_loaded_sources"));
    }

    public async Task<string> LoadDbcAsync(string path, CancellationToken ct)
    {
        var previous = _dbc.Current?.SourcePath;
        var loaded = false;
        string? error = null;
        void OnLoaded(PeakCan.HIL.Core.Dbc.DbcDocument _) => loaded = true;
        void OnFailed(PeakCan.HIL.Core.Error e) { error = e.Message; }
        _dbc.DbcLoaded += OnLoaded;
        _dbc.LoadFailed += OnFailed;
        try
        {
            await _dbc.LoadAsync(path, ct).ConfigureAwait(false);
        }
        finally
        {
            _dbc.DbcLoaded -= OnLoaded;
            _dbc.LoadFailed -= OnFailed;
        }

        var current = _dbc.Current;
        if (!loaded || current is null)
        {
            return JsonSerializer.Serialize(new
            {
                ok = false,
                error = error ?? "DBC load did not produce a document",
                hint = "check the DBC path and syntax",
                previous_retained = current is not null,
            });
        }

        return JsonSerializer.Serialize(new
        {
            ok = true,
            messages = current.Messages.Count,
            signals = current.Messages.Sum(m => m.Signals.Count),
            replaced = previous is not null,
            old_path = previous,
            previous_retained = false,
        });
    }

    public string ResetSession()
    {
        var count = _store.Count;
        _store.Reset();
        _dbc.Clear();
        return JsonSerializer.Serialize(new { ok = true, removed_sources = count, dbc_cleared = true });
    }

    public string ListLoadedSources() => JsonSerializer.Serialize(new
    {
        ok = true,
        cwd = Directory.GetCurrentDirectory(),
        traces = _store.Entries,
        dbc = _dbc.Current is null ? null : new
        {
            path = _dbc.Current.SourcePath,
            messages = _dbc.Current.MessagesById.Count,
            signals = _dbc.Current.MessagesById.Values.Sum(m => m.Signals.Count),
        },
    });

    private object? Coverage(IReadOnlyList<PeakCan.Host.Core.Replay.ReplayFrame> frames)
    {
        var doc = _dbc.Current;
        if (doc is null || frames.Count == 0) return null;

        // MessagesById 的键带 IDE 位；帧 ID 可能带也可能不带。两边都规范到 29 位再比。
        var frameIds = frames.Select(f => f.Id & 0x1FFFFFFF).Distinct().ToHashSet();
        var dbcIds = doc.MessagesById.Keys.Select(k => k & 0x1FFFFFFF).ToHashSet();
        var matched = frameIds.Intersect(dbcIds).Count();
        var unmatched = frameIds.Except(dbcIds).Take(10).ToArray();
        return new { matched_ids = matched, total_ids_in_trace = frameIds.Count, unmatched_sample = unmatched };
    }

    private static string Error(string error, string hint) =>
        JsonSerializer.Serialize(new { ok = false, error, hint });
}
```

`reset_session` 是否清 DBC：spec 写「清空 DBC」。若 `DbcService` 无公开清空方法，用 `AdoptForWorkspace(null)`（internal，需 InternalsVisibleTo 或加 public `Clear()`）；计划采用在 `DbcService` 新增：

```csharp
public void Clear() => Current = null;
```

并让 `dbc_cleared = true`。

- [ ] **Step 4: 运行测试**

```bash
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj --filter "FullyQualifiedName~SessionToolsTests"
```

Expected: PASS。

- [ ] **Step 5: Commit（需用户确认）**

```bash
git add -A src/PeakCan.Host.Mcp tests/PeakCan.Host.Mcp.Tests src/PeakCan.Host.Analysis
git commit -m "feat(mcp): add session management tools"
```

---

### Task 15: 接线全部 18 个工具、instructions 与 profiles

**Files:**
- Modify: `src/PeakCan.Host.Mcp/Program.cs`
- Modify: `src/PeakCan.Host.Mcp/PeakCan.Host.Mcp.csproj`（profiles Content）
- Create: `src/PeakCan.Host.Mcp/Instructions.cs`
- Create: `src/PeakCan.Host.Mcp/ToolCatalog.cs`

`Instructions.cs` 的完整内容（Step 4 使用）：

```csharp
namespace PeakCan.Host.Mcp;

public static class Instructions
{
    public const string Text = """
PeakCan trace analysis server.

Usage order:
1. load_dbc(path)            - absolute path; replaces any previously loaded DBC
2. load_trace(path)          - absolute path; first trace becomes master
3. list_loaded_sources()     - confirm source_id, channels, DBC coverage
4. Analysis tools: pass source_id / channel explicitly when multiple exist.

Rules:
- Paths must be absolute; responses include the resolved path and cwd.
- Multi-channel traces require an explicit channel; analysis never mixes channels.
- Multiple sources: NM tools require an explicit source_id.
- Analysis tools aggregate all loaded sources; there is no per-source isolation.
- reset_session() clears everything.
""";
}
```

**Interfaces:**
- Consumes: Task 13 的 `McpToolAdapter` / `SerialGate`，Task 14 的 `SessionTools`，Task 12 的上下文。
- Produces: `tools/list` 返回 18 个工具；`initialize.instructions` 非空。

- [ ] **Step 1: 写失败测试（工具目录）**

```csharp
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Mcp;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Mcp.Tools;
using Xunit;

namespace PeakCan.Host.Mcp.Tests;

public sealed class ToolCatalogTests
{
    [Fact]
    public void Catalog_Has18ToolsWithValidSchemas()
    {
        var ctx = Substitute.For<IChatToolContext>();
        var session = new SessionTools(
            new HeadlessTraceStore(),
            new DbcService(NullLogger<DbcService>.Instance));

        var catalog = ToolCatalog.Build(ctx, session);

        catalog.Tools.Should().HaveCount(18);
        catalog.Tools.Select(t => t.Name).Distinct().Should().HaveCount(18);
        catalog.Tools.Should().OnlyContain(
            t => t.InputSchema.ValueKind == System.Text.Json.JsonValueKind.Object);
        catalog.Executors.Count.Should().Be(18);
    }
}
```

- [ ] **Step 2: 运行确认失败**

```bash
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj --filter "FullyQualifiedName~ToolCatalogTests"
```

Expected: FAIL。

- [ ] **Step 3: 实现 ToolCatalog**

```csharp
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using PeakCan.HIL.Core.Analysis.Chat;
using PeakCan.Host.Analysis.ChatTools;
using PeakCan.Host.Mcp.Adapter;
using PeakCan.Host.Mcp.Tools;

namespace PeakCan.Host.Mcp;

public sealed record ToolCatalogResult(
    IReadOnlyList<Tool> Tools,
    IReadOnlyDictionary<string, IChatTool> Executors);

public static class ToolCatalog
{
    public static ToolCatalogResult Build(IChatToolContext ctx, SessionTools session)
    {
        var nf = Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
        var analysis = new IChatTool[]
        {
            new SearchSignalsTool(ctx, nf.CreateLogger<SearchSignalsTool>()),
            new GetSignalOverviewTool(ctx, nf.CreateLogger<GetSignalOverviewTool>()),
            new AnomalyScanTool(ctx, nf.CreateLogger<AnomalyScanTool>()),
            new GetDbcSignalTool(ctx, nf.CreateLogger<GetDbcSignalTool>()),
            new GetDbcMessageTool(ctx, nf.CreateLogger<GetDbcMessageTool>()),
            new FindRelatedSignalsTool(ctx, nf.CreateLogger<FindRelatedSignalsTool>()),
            new SearchSignalTraceTool(ctx, nf.CreateLogger<SearchSignalTraceTool>()),
            new AnalyzeTimingSequenceTool(ctx, nf.CreateLogger<AnalyzeTimingSequenceTool>()),
            new GetTraceInfoTool(ctx, nf.CreateLogger<GetTraceInfoTool>()),
            new GetDbcInfoTool(ctx, nf.CreateLogger<GetDbcInfoTool>()),
            new GetNmProfileTool(ctx, nf.CreateLogger<GetNmProfileTool>()),
            new GetNmOverviewTool(ctx, nf.CreateLogger<GetNmOverviewTool>()),
            new GetNmEventsTool(ctx, nf.CreateLogger<GetNmEventsTool>()),
        };

        var sessionTools = new IChatTool[]
        {
            new DelegateChatTool(
                "load_trace",
                "Load an ASC/BLF trace. First load becomes master. Returns source_id, channels, and DBC coverage.",
                """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}""",
                (args, ct) => session.LoadTraceAsync(JsonArgs.String(args, "path"), ct)),
            new DelegateChatTool(
                "remove_trace",
                "Unload a trace source by source_id. Falls back to the first remaining source when the master is removed.",
                """{"type":"object","properties":{"source_id":{"type":"string"}},"required":["source_id"],"additionalProperties":false}""",
                (args, _) => session.RemoveTraceAsync(JsonArgs.String(args, "source_id"))),
            new DelegateChatTool(
                "load_dbc",
                "Load or replace the DBC. Reports ok:false when parsing fails; the previous DBC is retained.",
                """{"type":"object","properties":{"path":{"type":"string"}},"required":["path"],"additionalProperties":false}""",
                (args, ct) => session.LoadDbcAsync(JsonArgs.String(args, "path"), ct)),
            new DelegateChatTool(
                "reset_session",
                "Clear all loaded traces, the DBC and analysis caches.",
                """{"type":"object","properties":{},"additionalProperties":false}""",
                (_, _) => Task.FromResult(session.ResetSession())),
            new DelegateChatTool(
                "list_loaded_sources",
                "List only the currently loaded traces and DBC (not files on disk), including channels and master.",
                """{"type":"object","properties":{},"additionalProperties":false}""",
                (_, _) => Task.FromResult(session.ListLoadedSources())),
        };

        var all = analysis.Concat(sessionTools).ToArray();
        return new ToolCatalogResult(
            McpToolAdapter.BuildTools(all, DescriptionOverrides),
            all.ToDictionary(t => t.Name, StringComparer.Ordinal));
    }

    private static readonly IReadOnlyDictionary<string, string> DescriptionOverrides =
        new Dictionary<string, string>
        {
            ["search_signal_trace"] =
                "Search signal values over a time window. window_ref MUST be 'absolute' in headless mode; green_anchor/blue_anchor are not available.",
            ["analyze_timing_sequence"] =
                "Analyze event ordering in a time window. Pass signal_keys explicitly; there is no watch list in headless mode.",
            ["get_trace_info"] =
                "Trace session metadata. current_timestamp is always 0 in headless mode; use list_loaded_sources for channels.",
        };
}

/// <summary>把一段委托包装成 IChatTool，供会话工具复用。</summary>
internal sealed class DelegateChatTool : IChatTool
{
    private readonly Func<string, CancellationToken, Task<string>> _execute;

    public DelegateChatTool(
        string name,
        string description,
        string schemaJson,
        Func<string, CancellationToken, Task<string>> execute)
    {
        Name = name;
        Definition = new ChatToolDefinition(name, description, JsonNode.Parse(schemaJson)!);
        _execute = execute;
    }

    public string Name { get; }

    public ChatToolDefinition Definition { get; }

    public Task<string> ExecuteAsync(string argsJson, CancellationToken ct) => _execute(argsJson, ct);
}

/// <summary>会话工具的参数读取。参数缺失时返回空串，由实现报结构化错误。</summary>
internal static class JsonArgs
{
    public static string String(string argsJson, string name)
    {
        var node = JsonNode.Parse(argsJson);
        return node?[name]?.GetValue<string>() ?? "";
    }
}
```

- [ ] **Step 4: Program.cs 接线**

```csharp
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PeakCan.Host.Analysis.Dbc;
using PeakCan.Host.Analysis.Nm;
using PeakCan.Host.Mcp;
using PeakCan.Host.Mcp.Adapter;
using PeakCan.Host.Mcp.Context;
using PeakCan.Host.Mcp.Session;
using PeakCan.Host.Mcp.Tools;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

var store = new HeadlessTraceStore();
var dbc = new DbcService(NullLoggerFactory.Instance.CreateLogger<DbcService>());
var nm = new NmAnalysisService(store, dbc);
var ctx = new HeadlessChatToolContext(store, dbc, nm);
var session = new SessionTools(store, dbc);
var catalog = ToolCatalog.Build(ctx, session);
var gate = new SerialGate();

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new Implementation { Name = "peakcan-mcp", Version = "1.0.0" };
        options.ServerInstructions = Instructions.Text;
    })
    .WithStdioServerTransport()
    .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = catalog.Tools }))
    .WithCallToolHandler(async (request, ct) =>
    {
        var name = request.Params?.Name ?? "";
        var args = request.Params?.Arguments is { } a
            ? JsonSerializer.Serialize(a)
            : "{}";

        using var _ = await gate.EnterAsync(ct);

        if (catalog.Executors.TryGetValue(name, out var tool))
            return await McpToolAdapter.InvokeAsync(name, tool, args, ct);

        return new CallToolResult
        {
            IsError = true,
            Content =
            [
                new TextContentBlock
                {
                    Text = JsonSerializer.Serialize(new
                    {
                        error = $"unknown tool: {name}",
                        hint = "call tools/list",
                    }),
                },
            ],
        };
    });

await builder.Build().RunAsync();
```

`args` 的序列化在门内执行没有问题（只是内存对象）。会话工具与 13 个分析工具统一走 `McpToolAdapter.InvokeAsync`，不再需要单独的 switch。

- [ ] **Step 5: profiles Content**

`src/PeakCan.Host.Mcp/PeakCan.Host.Mcp.csproj` 加（复制自 App）：

```xml
<ItemGroup>
  <Content Include="..\..\profiles\**\*.nmstd.yaml"
           Link="profiles\%(RecursiveDir)%(Filename)%(Extension)"
           CopyToOutputDirectory="PreserveNewest" />
</ItemGroup>
```

- [ ] **Step 6: 运行工具目录测试**

```bash
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj --filter "FullyQualifiedName~ToolCatalogTests"
```

Expected: PASS（18 个工具）。

- [ ] **Step 7: Commit（需用户确认）**

```bash
git add -A src/PeakCan.Host.Mcp tests/PeakCan.Host.Mcp.Tests
git commit -m "feat(mcp): wire 18 tools, instructions and profiles"
```

---

### Task 16: 端到端测试、`.mcp.json` 与使用文档

> **后续变更（v2 之后）**：`.mcp.json` 已从仓库移除并加入 `.gitignore`。exe 路径因机器而异，提交进仓库的配置对别人无效；改为每台机器用 `claude mcp add` 或 `~/.codex/config.toml` 自行注册绝对路径。现行做法见 `docs/mcp-usage.md` §2。下文保留当时的原始任务描述。

**Files:**
- Create: `tests/PeakCan.Host.Mcp.Tests/E2E/StdioEndToEndTests.cs`
- Create: `.mcp.json`（仓库根，示例）
- Create: `docs/mcp-usage.md`

**Interfaces:**
- Consumes: Task 15 的完整 server。
- Produces: 可交付的第一版。

- [ ] **Step 1: 写 stdio 测试客户端**

`tests/PeakCan.Host.Mcp.Tests/E2E/StdioServer.cs`：

```csharp
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PeakCan.Host.Mcp.Tests.E2E;

public sealed class StdioServer : IAsyncDisposable
{
    private readonly Process _process;
    private int _nextId;

    private StdioServer(Process process) => _process = process;

    public static StdioServer Start(string exePath)
    {
        var info = new ProcessStartInfo(exePath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(exePath)!,
        };
        return new StdioServer(Process.Start(info)!);
    }

    public async Task<JsonObject> RequestAsync(string method, object? parameters, CancellationToken ct = default)
    {
        var id = ++_nextId;
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });
        await _process.StandardInput.WriteLineAsync(request.AsMemory(), ct);
        await _process.StandardInput.FlushAsync(ct);

        while (true)
        {
            var line = await _process.StandardOutput.ReadLineAsync(ct);
            if (line is null) throw new InvalidOperationException("server closed stdout");
            var node = JsonNode.Parse(line)!.AsObject();
            if (node["id"]?.GetValue<int>() == id) return node;
        }
    }

    public async Task NotifyAsync(string method, CancellationToken ct = default)
    {
        var request = JsonSerializer.Serialize(new { jsonrpc = "2.0", method });
        await _process.StandardInput.WriteLineAsync(request.AsMemory(), ct);
        await _process.StandardInput.FlushAsync(ct);
    }

    public async ValueTask DisposeAsync()
    {
        try { _process.StandardInput.Close(); } catch { /* already closed */ }
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }
        _process.Dispose();
    }
}
```

- [ ] **Step 2: 写端到端测试**

`tests/PeakCan.Host.Mcp.Tests/E2E/StdioEndToEndTests.cs`：

```csharp
using System.Text.Json.Nodes;
using FluentAssertions;
using Xunit;

namespace PeakCan.Host.Mcp.Tests.E2E;

public sealed class StdioEndToEndTests
{
    private static string FindExe()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PeakCan.Host.slnx")))
            root = root.Parent;
        root.Should().NotBeNull("repo root must be locatable from the test bin directory");

        var exe = Directory
            .GetFiles(Path.Combine(root!.FullName, "src", "PeakCan.Host.Mcp", "bin"),
                      "peakcan-mcp.exe", SearchOption.AllDirectories)
            .FirstOrDefault();
        exe.Should().NotBeNull("build the MCP project before running E2E tests");
        return exe!;
    }

    private static string Fixture(string name) =>
        Path.GetFullPath(Path.Combine("Fixtures", "Can", name));

    private static JsonObject Result(JsonObject reply) => reply["result"]!.AsObject();

    private static string Text(JsonObject callResult) =>
        callResult["content"]!.AsArray()[0]!["text"]!.GetValue<string>();

    [Fact]
    public async Task FullFlow_LoadAnalyzeReset()
    {
        await using var server = StdioServer.Start(FindExe());

        var init = Result(await server.RequestAsync("initialize", new
        {
            protocolVersion = "2025-11-25",
            capabilities = new { },
            clientInfo = new { name = "e2e", version = "1.0" },
        }));
        init["instructions"]!.GetValue<string>().Should().NotBeNullOrWhiteSpace();
        await server.NotifyAsync("notifications/initialized");

        var tools = Result(await server.RequestAsync("tools/list", new { }))["tools"]!.AsArray();
        tools.Count.Should().Be(18);
        tools.Select(t => t!["name"]!.GetValue<string>()).Distinct().Count().Should().Be(18);

        // 未加载 DBC：分析工具必须明确报错，不能返回空数组。
        var beforeDbc = Result(await server.RequestAsync("tools/call", new
        {
            name = "search_signals",
            arguments = new { terms = new[] { "temp" } },
        }));
        beforeDbc["isError"]!.GetValue<bool>().Should().BeTrue();
        Text(beforeDbc).Should().Contain("DBC");

        var dbc = Result(await server.RequestAsync("tools/call", new
        {
            name = "load_dbc",
            arguments = new { path = Fixture("pure_electric_v4.6.dbc") },
        }));
        JsonNode.Parse(Text(dbc))!["ok"]!.GetValue<bool>().Should().BeTrue();

        var loaded = JsonNode.Parse(Text(Result(await server.RequestAsync("tools/call", new
        {
            name = "load_trace",
            arguments = new { path = Fixture("Logging.asc") },
        }))))!;
        loaded["ok"]!.GetValue<bool>().Should().BeTrue();
        loaded["channels"]!.AsArray().Count.Should().BeGreaterThan(0);

        var duplicate = JsonNode.Parse(Text(Result(await server.RequestAsync("tools/call", new
        {
            name = "load_trace",
            arguments = new { path = Fixture("Logging.asc") },
        }))))!;
        duplicate["duplicate"]!.GetValue<bool>().Should().BeTrue();

        var search = Result(await server.RequestAsync("tools/call", new
        {
            name = "search_signals",
            arguments = new { terms = new[] { "temp" } },
        }));
        search["isError"]!.GetValue<bool>().Should().BeFalse();
        Text(search).Should().Contain("signal");

        var reset = JsonNode.Parse(Text(Result(await server.RequestAsync("tools/call", new
        {
            name = "reset_session",
            arguments = new { },
        }))))!;
        reset["ok"]!.GetValue<bool>().Should().BeTrue();

        var list = JsonNode.Parse(Text(Result(await server.RequestAsync("tools/call", new
        {
            name = "list_loaded_sources",
            arguments = new { },
        }))))!;
        list["traces"]!.AsArray().Count.Should().Be(0);
        list["dbc"].Should().BeNull();
    }
}
```

测试项目 csproj 增加对 MCP 的引用，确保 exe 先构建：

```xml
<ProjectReference Include="..\..\src\PeakCan.Host.Mcp\PeakCan.Host.Mcp.csproj" />
```

- [ ] **Step 3: 运行端到端**

```bash
dotnet build src/PeakCan.Host.Mcp/PeakCan.Host.Mcp.csproj
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj --filter "FullyQualifiedName~StdioEndToEndTests"
```

Expected: 全绿。

- [ ] **Step 4: `.mcp.json` 示例**

> **后续变更**：本步骤已被撤销——`.mcp.json` 不再提交进仓库（见上方 Task 16 的变更说明）。保留原文仅作历史记录。

```json
{
  "mcpServers": {
    "peakcan": {
      "command": "D:/claude_proj2/peakcan-host/src/PeakCan.Host.Mcp/bin/Debug/net10.0/peakcan-mcp.exe",
      "args": []
    }
  }
}
```

文档里注明：不得使用 `dotnet run`（build 输出会污染 stdout）；发布版替换为 publish 后的 exe 路径。

- [ ] **Step 5: 使用文档**

`docs/mcp-usage.md` 覆盖：构建、客户端注册（原为 `.mcp.json`，现行见该文档 §2）、`/mcp` 检查、典型调用顺序（`load_dbc → load_trace → list_loaded_sources → 分析`）、相对路径与 cwd、多 trace 聚合语义、DBC 覆盖率诊断、限制（无 watch list、无 HIL、无硬件）。

- [ ] **Step 6: 最终定向验证**

```bash
dotnet build src/PeakCan.Host.Mcp/PeakCan.Host.Mcp.csproj
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ChatTools|FullyQualifiedName~Nm|FullyQualifiedName~J1939|FullyQualifiedName~Dbc|FullyQualifiedName~Layout"
```

Expected: 全绿。

- [ ] **Step 7: Commit（需用户确认）**

```bash
git add -A tests/PeakCan.Host.Mcp.Tests .mcp.json docs/mcp-usage.md
git commit -m "test(mcp): add end-to-end coverage and usage docs"
```

> **后续变更**：`.mcp.json` 已不再入库，本步的 `git add` 中该项不再适用。

---

## 计划自检

- [x] Spec §5.1 13 个分析工具 → Task 4 / 15
- [x] Spec §5.2 5 个会话工具 → Task 14 / 15
- [x] Spec §5.4 instructions + DBC coverage → Task 14 / 15
- [x] Spec §6.1 串行门 → Task 13
- [x] Spec §6.2 适配层（isError / 描述覆盖 / 输出预算）→ Task 13（`TruncateEvents` 截断 `analyze_timing_sequence` 的 events 到 200 条）
- [x] Spec §6.3 headless 上下文 → Task 12
- [x] Spec §6.4 stdout/stderr → Task 10 / 16
- [x] Spec §6.6 J1939 → Task 8 / 12 / 16
- [x] Spec §6.7 ISessionSources → Task 5
- [x] Spec §11 验收 1–11 → Task 16（第 10/11 条在 Task 9 / 16）
- [x] Review Focus 1 相对路径 → Task 14 测试
- [x] Review Focus 2 DBC 不匹配 → Task 14 `Coverage`
- [x] Review Focus 3 未加载 DBC → Task 16 端到端
- [x] Review Focus 4 重复加载 → Task 11 / 14 / 16
- [x] Review Focus 5 J1939 无 TP 帧 → Task 12 / 16

已核实并写死的事实（计划不再依赖“实现时再看”）：

- `DbcDocument` 使用 `Version` / `Messages` / `Nodes` / `SourcePath`，与桌面 `TraceChatToolContext.GetDbcInfo` 一致。
- J1939 测试用 `TpCmMessage.Bam` + `TpDtMessage` 内存构造，不需要 fixture 文件。
- 5 个会话工具统一用 `DelegateChatTool` 包装，不新增 5 个类。
- `McpToolAdapter.InvokeAsync` 带 `toolName`，在适配层对 `analyze_timing_sequence` 做 200 条事件截断。
