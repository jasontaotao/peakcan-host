# 功能架构统一（模块注册面与四核心对象）Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 按 spec Rev 2 落地面向 `peakcan-host` 的模块注册面与四核心对象：模块一次注册派生视图目录/菜单/布局/命令路由/状态编解码/关闭策略/测量任务；工程资源、数据来源、测量任务、分析证据有各自 owner 与兼容契约；AppShell 收回领域 VM 直接协调；迁移分 Phase 0 → 1A → 1B → 1C → 2A → 2B → 3。

**Architecture:** 两阶段模块目录（`IFeatureModule.DescribeMetadata` 静态声明 + `Bind` 运行时绑定，绑定发生在 AppShell 构造之后）；模块命令统一走 `ShellCommandContext`/`ShellCommandResolution`/`IShellCommandRouter`；关闭策略为运行时解析器；数据来源以 `DataSourceKey(SourceId, Revision)` 为不可变身份；资源台账带事务；证据查询与原始数据分析分离；每个 Phase 结束跑对应定向过滤器并全绿。

**Tech Stack:** .NET 10、WPF、AvalonDock、CommunityToolkit.Mvvm、Microsoft.Extensions.DependencyInjection、xUnit、FluentAssertions、NSubstitute、System.Text.Json。

**Spec:** `docs/superpowers/specs/2026-12-17-shell-module-architecture-design.md`

**执行说明（重要）：**
- 用户规则：未明确要求时**不 commit、不 push**；所有改动留在工作树。
- 用户规则：只跑本计划指定的**定向 `--filter`**，**绝不跑全量测试**；测试失败如实贴输出。
- 用户规则：每个 Task 先写失败测试（RED）再实现（GREEN）；改完代码主动调用 `code-reviewer`。
- 注释：面向用户/业务逻辑用中文；技术 API/协议字段用英文。
- 每个 Task 的编译单元保持一致：接口与全部实现/测试引用点在同一 Task 完成，避免半改签名导致测试项目编译失败。
- 项目有 TreatWarningsAsErrors（CA1068/CA1305/CA1861/CA2241/CA1826/xUnit1031 等直接编译失败）。

## Global Constraints

- 保留 WPF、AvalonDock、Microsoft.Extensions.DependencyInjection；不新建 .NET 项目；不做动态插件加载。
- 现有 `WorkspaceViewRegistry`、`GlobalMeasurementCoordinator`、`WorkspaceContext`、`ViewClosePolicy`、`WorkspaceResourceEntry`/`WorkspaceSessionBinding`、`IWorkspaceViewStateCodec` 继续使用，不另起一套。
- 工作区 JSON 结构与未知字段保持；`Asc/Blf/Mf4/Tmtrace → Log` 是多对一投影，禁止由运行时 `ResourceKind` 反推原始 JSON。
- 入口基线：`EntryBaselineReconciliationTests` 的 `Every_Source_Entry_Has_A_Mapped_Baseline_Entry`、`Every_Catalog_View_Appears_In_Exactly_One_Generated_Menu_Group`、`Command_Entries_Do_Not_Change_View_Catalog_Count`、`Every_View_Location_In_The_Entry_Map_Exists_In_The_View_Catalog` 全绿；`AppShellShortcutLayoutTests` 从 Phase 0 起纳入每个 Phase 的必跑过滤器。
- 视图类型 ID 与实例 ID 不混用；视图工厂保持惰性（不提前创建 View/VM，TraceViewer 按需创建/释放保持）。
- 关闭策略、测量参与者、证据/来源身份的原有语义不变：UDS 最后一个存活实例（Visible 与 Hidden 都算）才 Confirm+DomainStop；11 个参与者（`send.transmit`、`bench.cyclic`、`script`、`hil.run`、`hil.trial`、`uds.testerpresent`、`uds.flash`、`replay`、`xcp.acquisition`、`acquisition.can`、`record`）启停、顺序、残余保持；旧 `EvidenceRef` 构造点零破坏。
- 命令快捷键采用**静态 XAML `KeyBinding` + `RouteCommand` + `CommandParameter`**，不在运行时生成 `InputBindings`（保证 `ShellEntryExtractor` 可发现）；Script 编辑器内部快捷键转发保持。
- 只运行 `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "..."`；Core/Analysis 定向测试用对应测试项目过滤器。

## Review Focus

1. **动态关闭策略**：关闭非最后 UDS 页（还有别的 `uds.*` 存活，含 `uds.logAnalysis`、含 Hidden 实例）必须 `Remove` 不停不确认；关闭最后一个 UDS 页才 `RemoveWithStopAndConfirm`；用户取消后页面与任务原状；关闭 `record` 必须 `Hide` 且继续录制 → Task 7 的 `UdsClose_*`/`RecordClose_*` 与 Task 2 的特征测试。
2. **两阶段 DI 无环与惰性**：元数据阶段不得解析 `AppShellViewModel`/创建 View；协调器在 Shell 之前可构造；`Bind` 只建闭包，TraceViewer 首次 `Materialize` 才创建 → Task 4 的 `Composition_ModuleMetadataDoesNotResolveShell_NoCircularDependency`、`ModuleRuntime_Bind_DoesNotCreateViewOrTraceViewer`。
3. **数据来源版本闭合**：同一路径重载后 Revision 递增，旧 `DataSourceKey` 的 `TryResolve` 为 false、旧 Session `Invalidated`；旧 AI 证据点击不得指向新文件同时间戳帧 → Task 10/13 的 `DataSourceRegistry_*`、`ReplaySlice_ReloadSamePath_OldEvidenceBecomesStale`。
4. **命令上下文一致**：Ctrl+S 在 Script/Replay/TraceViewer/普通观察页/无活动页的分派与菜单标题、CanExecute、反馈共享同一 `ShellCommandResolution`；Trace 多实例导出命中焦点实例；同一手势只生成一个绑定 → Task 5/6/8 的 `CtrlS_*`、`TraceMultiInstance_*`、`Gesture_NormalizedToSingleBinding_NoDoubleInvoke`。
5. **资源事务与不可逆投影**：工作区恢复中途取消（Discard）不得污染当前工程台账；`Asc/Blf/Mf4/Tmtrace` 的 `RawKind`/未知字段往返保留 → Task 9 的 `ProjectResourceTransaction_Discard_LeavesCurrentProjectUntouched`、`WorkspaceResourceEntry_RoundTrip_PreservesRawKindAndUnknownFields`。

---

## File Structure

| 文件 | 职责 |
|---|---|
| `src/PeakCan.Host.App/Workspace/EntryBaseline/ShellEntryExtractor.cs` | Phase 0：识别 `RouteCommand` + `CommandParameter`，保持入口 ID 可对账 |
| `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json` | 补 `cmd:ExportCurrentData` 映射、刷新 `sourceEvidence` |
| `tests/PeakCan.Host.App.Tests/Workspace/ShellEntryExtractorTests.cs` | 新建：参数化路由入口提取测试 |
| `tests/PeakCan.Host.App.Tests/Views/ClosePolicyCharacterizationTests.cs` | 新建：关闭策略矩阵特征测试 |
| `src/PeakCan.Host.App/Workspace/Modules/*.cs` | 新建：模块元数据/绑定/目录/运行时/命令路由/激活处理 |
| `src/PeakCan.Host.App/Workspace/Modules/ReplayFeatureModule.cs` | 新建：Replay 模块描述符（视图、命令、关闭策略、codec） |
| `src/PeakCan.Host.App/Workspace/Modules/LegacyCatalogModule.cs` | 新建：旧 `WorkspaceViewCatalog` 的模块包装，迁移期兼容 |
| `src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs` | 模块注册 + `ShellModuleRuntime` 在 Shell 后绑定 + 设置 `AppShell.ModuleRuntime` |
| `src/PeakCan.Host.App/Composition/AppHostBuilder/AppServicesFlow.cs` | 协调器合并模块任务描述符 |
| `src/PeakCan.Host.App/AppShell.xaml.cs`、`AppShell.Workspace.cs` | 接收 `ModuleRuntime`；关闭策略经 `ClosePolicyController`；后续抽控制器 |
| `src/PeakCan.Host.App/AppShell.xaml` | 菜单与快捷键改走 `RouteCommand` + `CommandParameter` |
| `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ShortcutFlow.cs` | 命令适配器迁到模块，保留壳级状态 |
| `src/PeakCan.Host.Core/Resources/*.cs` | 新建：`ResourceKind`/`ResourceState`/`ProjectResourceRef`/`IProjectResources`/`IProjectResourceTransaction` |
| `src/PeakCan.Host.App/Workspace/Recovery/ProjectResources.cs` | 新建：资源台账 + 事务实现，接 loader/WorkspaceCoordinator |
| `src/PeakCan.Host.Core/DataSources/*.cs` | 新建：`DataSourceKind`/`DataSourceKey`/`DataSourceRef`/`IDataSourceSession`/`IDataSourceRegistry` |
| `src/PeakCan.Host.App/Workspace/Context/DataSourceRegistry.cs` | 新建：来源注册表 + Revision/Epoch 失效实现 |
| `src/PeakCan.Host.App/Workspace/Context/EvidenceRef.cs`、`HandoffCoordinator.cs`、`EvidenceLocator.cs` | 扩展 `SourceRevision`/`ExplicitKind`、BuildId 含 revision、Replay 定位分支 |
| `src/PeakCan.Host.Core/Evidence/EvidenceSummary.cs` | 新建：`EvidenceKind`/`EvidenceSummary` |
| `src/PeakCan.Host.Analysis/Evidence/IEvidenceQuery.cs` | 新建：摘要查询接口 + 分页/取消 |
| `src/PeakCan.Host.App/Workspace/Context/AppEvidenceQuery.cs` | 新建：Trace/信号/UDS/Replay 摘要适配器 |
| `src/PeakCan.Host.App/Services/Measurement/MeasurementTaskDescriptor.cs` | 新建：模块任务描述符 |
| `src/PeakCan.Host.App/Services/Measurement/MeasurementParticipantFactory.cs` | 合并模块任务、校验 TaskId 唯一与 `TaskId == ParticipantId` |
| `src/PeakCan.Host.App/Workspace/Layout/WorkspaceViewStateCodec.cs` | 模块向现有 registry 投稿 |

---

## Phase 0：修复入口基线与补齐行为特征测试

### Task 1: 修复基线失败 + 升级 ShellEntryExtractor 支持参数化路由命令

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/EntryBaseline/ShellEntryExtractor.cs`
- Modify: `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json`
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs`（仅验证逻辑跟随提取器，不改基线语义）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/ShellEntryExtractorTests.cs`（新建）

**Interfaces:**
- Consumes: 现有 `ShellEntryExtractor.Extract` / `ExtractFromText(xaml, viewSwitch, shellVm)`、`WorkspaceEntry`、`EntryBaselineStore.Load`。
- Produces: `ShellEntryExtractor` 对 `Command="{Binding RouteCommand}"` / `CommandParameter` 的识别：菜单项生成 `cmd:route:{parameter}`，`KeyBinding` 保持 `key:{Modifiers}+{Key}` 且校验参数非空；`RouteCommand` 缺参数时抛 `InvalidOperationException`。

- [ ] **Step 1: 写失败测试**（`tests/PeakCan.Host.App.Tests/Workspace/ShellEntryExtractorTests.cs`）

```csharp
using System;
using System.Linq;
using FluentAssertions;
using PeakCan.Host.App.Workspace.EntryBaseline;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class ShellEntryExtractorTests
{
    private const string RouteMenuXaml = """
        <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <Menu>
            <MenuItem Header="保存" Command="{Binding RouteCommand}" CommandParameter="file.save" />
            <MenuItem Header="导出" Command="{Binding RouteCommand}" CommandParameter="file.export" />
          </Menu>
        </Window>
        """;

    [Fact]
    public void RouteCommand_MenuItems_WithDifferentParameters_AreDistinctEntries()
    {
        var entries = ShellEntryExtractor.ExtractFromText(RouteMenuXaml, "", "");
        entries.Select(e => e.OldEntryId).Should().BeEquivalentTo(
            new[] { "cmd:route:file.save", "cmd:route:file.export" });
    }

    [Fact]
    public void RouteCommand_WithoutParameter_Throws()
    {
        const string xaml = """
            <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <Menu><MenuItem Header="坏入口" Command="{Binding RouteCommand}" /></Menu>
            </Window>
            """;
        var act = () => ShellEntryExtractor.ExtractFromText(xaml, "", "");
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*RouteCommand*CommandParameter*");
    }

    [Fact]
    public void RouteCommand_KeyBinding_PreservesKeyIdAndCommandParameter()
    {
        const string xaml = """
            <Window xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <Window.InputBindings>
                <KeyBinding Modifiers="Control" Key="S" Command="{Binding RouteCommand}" CommandParameter="file.save" />
              </Window.InputBindings>
            </Window>
            """;
        var entries = ShellEntryExtractor.ExtractFromText(xaml, "", "");
        entries.Should().ContainSingle(e => e.OldEntryId == "key:Control+S");
    }
}
```

- [ ] **Step 2: 运行测试确认失败**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShellEntryExtractorTests"`
Expected: 3 个测试失败（目前 `RouteCommand` 被当作普通命令 `cmd:Route`、缺参数不抛、KeyBinding 无法识别参数）。

- [ ] **Step 3: 实现提取器升级**（`ShellEntryExtractor.cs`）

```csharp
// 放在 ShellEntryExtractor 内：
private static string? CommandEntryName(XElement element)
{
    var raw = (string?)element.Attribute("Command");
    var commandName = BindingName(raw, stripCommandSuffix: true);
    if (commandName is null) return null;
    if (!string.Equals(commandName, "Route", StringComparison.Ordinal)
        && !string.Equals(commandName, "RouteCommand", StringComparison.Ordinal))
        return commandName;

    var parameter = (string?)element.Attribute("CommandParameter");
    if (string.IsNullOrWhiteSpace(parameter))
        throw new InvalidOperationException(
            "RouteCommand 必须提供 CommandParameter，否则入口基线无法区分多个路由入口");
    return $"route:{parameter.Trim()}";
}
```

- 菜单项、ToolBar 按钮、Style Setter 的 `Command` 提取都改用 `CommandEntryName(el)`；`KeyBinding` 仍以 `key:*` 为 `OldEntryId`，但若命令是 `RouteCommand` 则同样要求非空 `CommandParameter`（供验证与映射使用）。
- 补齐 `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json`：
  - 新增 `cmd:ExportCurrentData` 条目（`sourceEvidence` 用提取器输出回填，`entryKind: "menu"`、`newLocation: "command:export-data"`、`ownerSpec: "total"`、`verification: "AppShellShortcutTests"`、`currentLocation: "command:export-data"`、`migrationStatus: "migrated"`）。
  - 运行 `Every_Source_Entry_Has_A_Mapped_Baseline_Entry` 与 `Source_Evidence_Matches_The_Extractor`，按断言列出的 mismatch 更新过期 `sourceEvidence` 到提取器输出值（只改行号/文本定位，不改 ID/映射语义）。

- [ ] **Step 4: 运行测试确认通过**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShellEntryExtractorTests|FullyQualifiedName~EntryBaselineReconciliationTests|FullyQualifiedName~AppShellShortcutLayoutTests"`
Expected: 全绿（原 2 个基线失败已消失，3 个新测试通过）。

- [ ] **Step 5: 记录并进入 Task 2**（不 commit）

### Task 2: 迁移前行为特征测试（关闭 / Ctrl+S / 测量 / 证据）

**Files:**
- Test Create: `tests/PeakCan.Host.App.Tests/Views/ClosePolicyCharacterizationTests.cs`
- Test Modify: `tests/PeakCan.Host.App.Tests/ViewModels/AppShellShortcutTests.cs`（补 Ctrl+S 分派矩阵，不改现有断言）
- Test Create: `tests/PeakCan.Host.App.Tests/Services/MeasurementParticipantCharacterizationTests.cs`
- Test Create: `tests/PeakCan.Host.App.Tests/Workspace/EvidenceIdentityCharacterizationTests.cs`

**Interfaces:**
- Consumes: `AppShell.ResolveClosePolicyForTest(viewTypeId, isLastLiveUds)`、`AppShellViewModelTests.NewVm(...)`、`MeasurementParticipantFactory.Build(...)` 或协调器构造、`HandoffCoordinator.BuildId`、`EvidenceRef`。
- Produces: Phase 1C/2A/2B 迁移后的回归安全网测试名（各 Task 复用）。

- [ ] **Step 1: 写失败特征断言（先钉现状，编译通过）**

`ClosePolicyCharacterizationTests.cs`：

```csharp
using FluentAssertions;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Views;

public sealed class ClosePolicyCharacterizationTests
{
    [Theory]
    [InlineData("uds.flash", false, CloseDestination.Remove, CloseModifier.None)]
    [InlineData("uds.flash", true, CloseDestination.Remove, CloseModifier.DomainStop | CloseModifier.Confirm)]
    [InlineData("uds.logAnalysis", true, CloseDestination.Remove, CloseModifier.DomainStop | CloseModifier.Confirm)]
    public void Uds_Policy_DependsOnLastLive(
        string typeId, bool isLastLiveUds, CloseDestination destination, CloseModifier modifiers)
    {
        var policy = AppShell.ResolveClosePolicyForTest(typeId, isLastLiveUds);
        policy.Destination.Should().Be(destination);
        policy.Modifiers.Should().Be(modifiers);
    }

    [Fact]
    public void Record_Close_HidesAndKeepsRecording()
    {
        AppShell.ResolveClosePolicyForTest("record", isLastLiveUds: false)
            .Should().Be(ViewClosePolicy.Hide());
    }
}
```

`AppShellShortcutTests.cs` 补矩阵（每个场景独立 `[Fact]`，用 `AppShellViewModelTests.NewVm(...)` + `SetFocusedViewForTest` 现有接缝设置焦点；若接缝名不同，使用现有 `ReportFocusedView`/`SetActivePageView` 测试方法，不新增生产 API）：

```
CtrlS_OnScriptFocus_SavesScript
CtrlS_OnReplayFocus_SavesReplaySession
CtrlS_OnTraceViewerFocus_SavesTraceSession
CtrlS_OnObservationPage_SavesWorkspace
CtrlS_NoFocusedView_ReportsNoSavableTarget
TraceMultiInstance_ExportHitsFocusedInstance
```

`MeasurementParticipantCharacterizationTests.cs`：断言 `MeasurementParticipantFactory.Build(deps)` 产出 11 个 `ParticipantId`（含 `acquisition.can`），`StopOrder` 分组为 1/2/3/4/5，`replay` 为 2，仅停止任务的 `StartAsync` 返回 null 或符合现有语义（用现有 `MeasurementParticipantDependencies` 测试构造）。

`EvidenceIdentityCharacterizationTests.cs`：只使用现有公共 API 钉住现状（`EvidenceKind` 推导与 `SourceRevision` 的断言在 Task 12 的 Step 1 写入）：

```csharp
[Fact]
public void EvidenceRef_ExistingConstructor_RemainsSourceCompatible()
{
    var evidence = new EvidenceRef("replay", 0x51, 1_000, "replay",
        FrameIdRaw: 0x100, FrameIsExtended: false, Origin: EvidenceOrigin.Trace);
    evidence.SourceId.Should().Be("replay");
    evidence.ChannelHandle.Should().Be(0x51);
    evidence.Origin.Should().Be(EvidenceOrigin.Trace);
}

[Fact]
public void HandoffBuildId_IsStableForSameSelection()
{
    var selected = new TraceSelected(0x100, IsExtended: false, TimestampMicroseconds: 1_000,
        MessageName: "M", SignalName: "S");
    var first = HandoffCoordinator.BuildId(HandoffOrigin.Trace, "replay", 0x51, selected);
    var second = HandoffCoordinator.BuildId(HandoffOrigin.Trace, "replay", 0x51, selected);
    first.Should().Be(second);
    first.Should().StartWith("ev_");
}
```

- [ ] **Step 2: 运行特征测试确认现状**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ClosePolicyCharacterizationTests|FullyQualifiedName~MeasurementParticipantCharacterizationTests|FullyQualifiedName~EvidenceIdentityCharacterizationTests"`
Expected: 编译通过并全部通过，现状被钉住。

- [ ] **Step 3: 跑既有定向测试确认无回归**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ClosePolicyCharacterizationTests|FullyQualifiedName~MeasurementParticipantCharacterizationTests|FullyQualifiedName~AppShellShortcutTests|FullyQualifiedName~AppShellShortcutLayoutTests"`
Expected: 全部通过。

---

## Phase 1A：模块元数据、目录与 DI 生命周期

### Task 3: 模块契约、元数据目录与校验

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Modules/FeatureModuleContracts.cs`
- Create: `src/PeakCan.Host.App/Workspace/Modules/ShellModuleMetadataCatalog.cs`
- Create: `src/PeakCan.Host.App/Services/Measurement/MeasurementTaskDescriptor.cs`
- Test Create: `tests/PeakCan.Host.App.Tests/Workspace/Modules/ShellModuleMetadataCatalogTests.cs`

**Interfaces:**
- Consumes: `ViewDescriptor` 的字段语义（`ViewTypeId/Title/Category/ViewCapability/ViewInstancePolicy/DefaultPlacement/MenuOrder/MenuGroup/ShortcutText`）、`IWorkspaceViewStateCodec`、`ViewClosePolicy`、`IViewPresenter`、`IViewActivationHandler`。
- Produces: `IFeatureModule`、`FeatureModuleMetadata`、`ViewMetadata`、`FeatureModuleBinding`、`FeatureModuleBindingContext`、`ViewStateCodecBinding`、`ViewClosePolicyBinding`、`ViewCloseContext`、`IViewActivationHandler`、`MeasurementTaskDescriptor`、`ShellModuleMetadataCatalog`。

- [ ] **Step 1: 写失败测试**（`ShellModuleMetadataCatalogTests.cs`）

```csharp
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using PeakCan.Host.App.Services.Measurement;
using PeakCan.Host.App.Workspace.Modules;
using PeakCan.Host.App.Workspace.Registry;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace.Modules;

public sealed class ShellModuleMetadataCatalogTests
{
    private sealed class FakeModule : IFeatureModule
    {
        private readonly string _id;
        private readonly ViewMetadata[] _views;
        public FakeModule(string id, params ViewMetadata[] views) { _id = id; _views = views; }
        public FeatureModuleMetadata DescribeMetadata(IServiceProvider services)
            => new(_id, _id, _views, Array.Empty<MeasurementTaskDescriptor>(),
                   Array.Empty<ResourceKind>());
        public FeatureModuleBinding Bind(FeatureModuleBindingContext context)
            => throw new NotSupportedException();
    }

    private static ViewMetadata View(string id, int order = 10)
        => new(id, id, "Main", ViewCapability.Offline | ViewCapability.ReadOnly,
               ViewInstancePolicy.Single, DefaultPlacement.Docked, order, "离线分析");

    [Fact]
    public void MetadataCatalog_DuplicateViewTypeId_Throws()
    {
        var modules = new IFeatureModule[]
        {
            new FakeModule("a", View("same")),
            new FakeModule("b", View("same")),
        };
        var act = () => ShellModuleMetadataCatalog.Build(modules, new ServiceCollection().BuildServiceProvider());
        act.Should().Throw<InvalidOperationException>().WithMessage("*same*");
    }

    [Fact]
    public void MetadataCatalog_DuplicateModuleId_Throws()
    {
        var modules = new IFeatureModule[] { new FakeModule("a", View("v1")), new FakeModule("a", View("v2")) };
        var act = () => ShellModuleMetadataCatalog.Build(modules, new ServiceCollection().BuildServiceProvider());
        act.Should().Throw<InvalidOperationException>().WithMessage("*module*a*");
    }
}
```

- [ ] **Step 2: 运行 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShellModuleMetadataCatalogTests"`
Expected: 编译失败（类型不存在）。

- [ ] **Step 3: 实现契约与元数据目录**（`FeatureModuleContracts.cs` 核心内容）

```csharp
namespace PeakCan.Host.App.Workspace.Modules;

public interface IFeatureModule
{
    FeatureModuleMetadata DescribeMetadata(IServiceProvider services);
    FeatureModuleBinding Bind(FeatureModuleBindingContext context);
}

public sealed record ViewMetadata(
    string ViewTypeId, string Title, string Category,
    ViewCapability Capabilities, ViewInstancePolicy InstancePolicy,
    DefaultPlacement DefaultPlacement, int MenuOrder = 0,
    string? MenuGroup = null, string? ShortcutText = null);

public sealed record FeatureModuleMetadata(
    string ModuleId, string DisplayName,
    IReadOnlyList<ViewMetadata> Views,
    IReadOnlyList<MeasurementTaskDescriptor> MeasurementTasks,
    IReadOnlyList<ResourceKind> ResourceKinds,
    DataSourceKind? DefaultDataSourceKind = null);

public sealed record FeatureModuleBinding(
    IReadOnlyDictionary<string, Func<string, ViewInstance>> ViewFactories,
    IReadOnlyList<ShellCommandDescriptor> Commands,
    IReadOnlyList<ViewStateCodecBinding> StateCodecs,
    IReadOnlyList<ViewClosePolicyBinding> ClosePolicies,
    IViewActivationHandler? ActivationHandler = null);

public sealed class FeatureModuleBindingContext
{
    public required IServiceProvider Services { get; init; }
    public AppShellViewModel? LegacyShell { get; init; }
    public required IViewPresenter Presenter { get; init; }
}

public sealed record ViewStateCodecBinding(string ViewTypeId, IWorkspaceViewStateCodec Codec);
public sealed record ViewClosePolicyBinding(
    string ViewTypeId, Func<ViewCloseContext, ViewClosePolicy> Resolve);
public sealed record ViewCloseContext(
    string ViewInstanceId, string? ViewTypeId, Func<string, bool> HasOtherLiveInstanceOfType);
public interface IViewActivationHandler
{
    bool TryHandle(string viewTypeId, IViewPresenter presenter);
}
```

`ShellModuleMetadataCatalog`：

```csharp
public sealed class ShellModuleMetadataCatalog
{
    private readonly Dictionary<string, FeatureModuleMetadata> _byModuleId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ViewMetadata> _byViewTypeId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, MeasurementTaskDescriptor> _byTaskId = new(StringComparer.Ordinal);

    private ShellModuleMetadataCatalog(
        IReadOnlyList<FeatureModuleMetadata> modules,
        IReadOnlyDictionary<string, ViewMetadata> views,
        IReadOnlyDictionary<string, MeasurementTaskDescriptor> tasks)
    { Modules = modules; Views = views; MeasurementTasks = tasks.Values.ToList(); }

    public IReadOnlyList<FeatureModuleMetadata> Modules { get; }
    public IReadOnlyDictionary<string, ViewMetadata> Views { get; }
    public IReadOnlyList<MeasurementTaskDescriptor> MeasurementTasks { get; }

    public static ShellModuleMetadataCatalog Build(
        IEnumerable<IFeatureModule> modules, IServiceProvider services)
    {
        var list = new List<FeatureModuleMetadata>();
        var views = new Dictionary<string, ViewMetadata>(StringComparer.Ordinal);
        var tasks = new Dictionary<string, MeasurementTaskDescriptor>(StringComparer.Ordinal);
        foreach (var module in modules)
        {
            var meta = module.DescribeMetadata(services);
            if (!list.Any(m => m.ModuleId == meta.ModuleId))
                list.Add(meta);
            else throw new InvalidOperationException($"duplicate module id: {meta.ModuleId}");
            foreach (var view in meta.Views)
                if (!views.TryAdd(view.ViewTypeId, view))
                    throw new InvalidOperationException($"duplicate view type id: {view.ViewTypeId}");
            foreach (var task in meta.MeasurementTasks)
            {
                if (!string.Equals(task.ModuleId, meta.ModuleId, StringComparison.Ordinal))
                    throw new InvalidOperationException($"task {task.TaskId} declared by wrong module {task.ModuleId}");
                if (!tasks.TryAdd(task.TaskId, task))
                    throw new InvalidOperationException($"duplicate measurement task id: {task.TaskId}");
            }
        }
        return new ShellModuleMetadataCatalog(list, views, tasks);
    }
}
```

`MeasurementTaskDescriptor.cs`：

```csharp
namespace PeakCan.Host.App.Services.Measurement;

public sealed record MeasurementTaskDescriptor(
    string ModuleId, string TaskId, Func<IServiceProvider, IMeasurementParticipant> Create);
```

- [ ] **Step 4: GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShellModuleMetadataCatalogTests"`
Expected: 2/2 通过。

### Task 4: 运行时绑定、DI 两阶段接线与 LegacyCatalogModule

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Modules/ShellModuleRuntime.cs`
- Create: `src/PeakCan.Host.App/Workspace/Modules/ShellCommandContracts.cs`（`ShellCommandContext`/`ShellCommandResolution`/`ShellCommandDescriptor`/`IShellCommandRouter`）
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（增加 `ModuleRuntime` 属性并优先使用）
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs`（Shell 构造后绑定 runtime）
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/AppServicesFlow.cs`（协调器任务来源合并）
- Test Create: `tests/PeakCan.Host.App.Tests/Workspace/Modules/ShellModuleRuntimeTests.cs`
- Test Create: `tests/PeakCan.Host.App.Tests/Workspace/Modules/ModuleCompositionTests.cs`

**Interfaces:**
- Consumes: `ShellModuleMetadataCatalog`、`IFeatureModule`、`WorkspaceViewRegistry`、`WorkspaceViewStateCodecRegistry`、`IViewPresenter`、现有 `WorkspaceViewCatalog.Build(shell, traceFactory, aiVm)`。
- Produces: `ShellModuleRuntime`（`ViewRegistry`、`Commands`、`ClosePolicies`、`ActivationHandlers`、`CreateRegistryForMetadata` 校验）、`AppShell.ModuleRuntime` 属性、`LegacyCatalogModule`（包装现有 20+ 目录项，元数据静态、绑定在 Shell 后）。

- [ ] **Step 1: 写失败测试**（`ShellModuleRuntimeTests.cs`）

```csharp
public sealed class ShellModuleRuntimeTests
{
    private sealed class StubModule(string viewId) : IFeatureModule
    {
        public FeatureModuleMetadata DescribeMetadata(IServiceProvider services)
            => new("m", "m", new[]
            {
                new ViewMetadata(viewId, viewId, "Main",
                    ViewCapability.Offline, ViewInstancePolicy.Single, DefaultPlacement.Docked),
            }, Array.Empty<MeasurementTaskDescriptor>(), Array.Empty<ResourceKind>());

        public FeatureModuleBinding Bind(FeatureModuleBindingContext context)
            => throw new NotSupportedException();
    }

    private static (ShellModuleMetadataCatalog Meta, FeatureModuleBindingContext Context) Setup(string viewId)
    {
        using var sp = new ServiceCollection().BuildServiceProvider();
        var meta = ShellModuleMetadataCatalog.Build(new IFeatureModule[] { new StubModule(viewId) }, sp);
        var context = new FeatureModuleBindingContext
        {
            Services = sp,
            Presenter = Substitute.For<IViewPresenter>(),
        };
        return (meta, context);
    }

    [Fact]
    public void Runtime_MissingViewFactory_Throws()
    {
        var (meta, context) = Setup("v1");
        var binding = new FeatureModuleBinding(
            new Dictionary<string, Func<string, ViewInstance>>(),
            Array.Empty<ShellCommandDescriptor>(),
            Array.Empty<ViewStateCodecBinding>(),
            Array.Empty<ViewClosePolicyBinding>());
        var act = () => ShellModuleRuntime.Build(meta, new[] { binding }, context);
        act.Should().Throw<InvalidOperationException>().WithMessage("*v1*");
    }

    [Fact]
    public void Runtime_Bind_DoesNotCreateViewOrTraceViewer()
    {
        var (meta, context) = Setup("v1");
        var created = 0;
        var binding = new FeatureModuleBinding(
            new Dictionary<string, Func<string, ViewInstance>>
            {
                ["v1"] = _ => { created++; return new ViewInstance(new object(), new object()); },
            },
            Array.Empty<ShellCommandDescriptor>(),
            Array.Empty<ViewStateCodecBinding>(),
            Array.Empty<ViewClosePolicyBinding>());
        _ = ShellModuleRuntime.Build(meta, new[] { binding }, context);
        created.Should().Be(0, "Bind 只存闭包，不物化视图");
    }
}
```

- [ ] **Step 2: 运行 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShellModuleRuntimeTests"`
Expected: 编译失败。

- [ ] **Step 3: 实现 `ShellModuleRuntime` 与两阶段目录**

```csharp
namespace PeakCan.Host.App.Workspace.Modules;

public sealed class ShellModuleRuntime
{
    public WorkspaceViewRegistry Views { get; }
    public IReadOnlyList<ShellCommandDescriptor> Commands { get; }
    public IReadOnlyDictionary<string, Func<ViewCloseContext, ViewClosePolicy>> ClosePolicies { get; }
    public IReadOnlyList<IViewActivationHandler> ActivationHandlers { get; }

    public static ShellModuleRuntime Build(
        ShellModuleMetadataCatalog metadata,
        IReadOnlyList<FeatureModuleBinding> bindings,
        FeatureModuleBindingContext context)
    {
        // 1) 按 metadata.Views 对账 bindings：每个 ViewTypeId 恰好一个工厂，多/少都抛。
        // 2) 用 metadata + factory 构造 ViewDescriptor 并注册进 WorkspaceViewRegistry。
        // 3) 校验命令 CommandId 唯一；规范化手势（去空格/大小写）在同一作用域唯一。
        // 4) codec/close policy 按 ViewTypeId 建映射；codec 投稿到现有 WorkspaceViewStateCodecRegistry。
        // 5) 不调用任何 factory，不创建 View/VM。
    }

    public static ShellModuleRuntime Build(
        ShellModuleMetadataCatalog metadata,
        IEnumerable<IFeatureModule> modules,
        FeatureModuleBindingContext context)
        => Build(metadata, modules.Select(m => m.Bind(context)).ToList(), context);
}
```

`ShellCommandContracts.cs`：

```csharp
public sealed record ShellCommandContext(
    string? FocusedViewInstanceId,
    string? FocusedViewTypeId,
    string? ActivePageViewInstanceId,
    string? CommandArgument);

public sealed record ShellCommandResolution(
    string? TargetId, string Title, bool CanExecute, string? DisabledReason = null);

public sealed record ShellCommandDescriptor(
    string CommandId, string? Gesture,
    Func<ShellCommandContext, ShellCommandResolution> Resolve,
    Func<ShellCommandContext, Task> ExecuteAsync);

public interface IShellCommandRouter
{
    IReadOnlyList<ShellCommandDescriptor> Commands { get; }
    ShellCommandResolution Resolve(string commandId, ShellCommandContext context);
    Task ExecuteAsync(string commandId, ShellCommandContext context);
}
```

- `AppShell.xaml.cs`：
  - 增加 `public ShellModuleRuntime? ModuleRuntime { get; set; }`。
  - `InitializeDockShell` 改为 `_viewRegistry = TestViewRegistry ?? ModuleRuntime?.Views ?? WorkspaceViewCatalog.Build(shell, TraceInstanceFactory, AiConversationViewModel);`
  - 若 `ModuleRuntime` 非空，`WorkspaceViewController` 的 `ResolveClosePolicy` 委托先查 `ModuleRuntime.ClosePolicies`，没有命中再回退 `ResolveClosePolicyCore`；`OpenView` 前先调用 `ActivationHandlers`（Task 8 接入具体模块）。
- `WindowAndHostedServicesFlow.cs`：在 `var shell = new AppShell { ... }` 与现有 codec 注册之后，追加：

```csharp
var metadata = sp.GetRequiredService<ShellModuleMetadataCatalog>();
var modules = sp.GetServices<IFeatureModule>().ToList();
var runtime = ShellModuleRuntime.Build(metadata, modules, new FeatureModuleBindingContext
{
    Services = sp,
    LegacyShell = shell,
    Presenter = shell,
});
shell.ModuleRuntime = runtime;
```

  `ShellModuleRuntime.Build(metadata, modules, context)` 内部调用每个模块 `Bind(context)` 并委托给 `Build(metadata, bindings, context)` 完成对账与校验。
- `LegacyCatalogModule`：`DescribeMetadata(services)` 返回当前 `WorkspaceViewCatalog` 的 20 个固定视图元数据（`ai` 由传入 `aiVm != null` 决定，元数据工厂可从 `LegacyCatalogMetadata.For(services)` 获得）；`Bind(context)` 用 `WorkspaceViewCatalog.Build(context.LegacyShell!, traceFactory, aiVm)` 的 `WorkspaceViewRegistry` 逐个取 descriptor 的 `Factory` 映射为 `ViewFactories`。迁移期先注册 `LegacyCatalogModule` 作为唯一模块，保证视图目录与现状完全一致。
- `ModuleCompositionTests.cs`：

```csharp
private sealed class NeedsShellToBindModule : IFeatureModule
{
    public FeatureModuleMetadata DescribeMetadata(IServiceProvider services)
        => new("needs-shell", "needs-shell",
            new[] { new ViewMetadata("needs.shell", "x", "Main",
                ViewCapability.Offline, ViewInstancePolicy.Single, DefaultPlacement.Docked) },
            Array.Empty<MeasurementTaskDescriptor>(), Array.Empty<ResourceKind>());

    public FeatureModuleBinding Bind(FeatureModuleBindingContext context)
    {
        _ = context.LegacyShell ?? throw new InvalidOperationException("shell required only at Bind");
        return new FeatureModuleBinding(
            new Dictionary<string, Func<string, ViewInstance>>(),
            Array.Empty<ShellCommandDescriptor>(),
            Array.Empty<ViewStateCodecBinding>(),
            Array.Empty<ViewClosePolicyBinding>());
    }
}

[Fact]
public void Composition_ModuleMetadataDoesNotResolveShell_NoCircularDependency()
{
    using var sp = new ServiceCollection().BuildServiceProvider();
    var metadata = ShellModuleMetadataCatalog.Build(
        new IFeatureModule[] { new NeedsShellToBindModule() }, sp);
    metadata.Modules.Should().ContainSingle(m => m.ModuleId == "needs-shell");
}

[Fact]
public void Composition_ProductionRoot_ResolvesCoordinatorBeforeShell()
{
    using var host = new AppHostBuilder().Build();
    var metadata = host.Services.GetRequiredService<ShellModuleMetadataCatalog>();
    var coordinator = host.Services.GetRequiredService<GlobalMeasurementCoordinator>();
    metadata.Modules.Should().NotBeEmpty();
    coordinator.Should().NotBeNull("元数据阶段不依赖 AppShell，协调器可在 Shell 之前解析");
}
```

  （`AppHostBuilder` 组合根测试沿用 `MeasurementParticipantFactoryTests` 的 `new AppHostBuilder().Build()` 方式，归入 `WpfAppTestCollection`；不构造真实 WPF 视图。测试需证明元数据/协调器构建期没有触碰 `AppShellViewModel`。）

- [ ] **Step 4: GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShellModuleRuntimeTests|FullyQualifiedName~ModuleCompositionTests|FullyQualifiedName~EntryBaselineReconciliationTests|FullyQualifiedName~AppShellShortcutLayoutTests"`
Expected: 全绿；视图目录数量/菜单分组与旧基线一致。

---

## Phase 1B：Replay 模块与命令路由

### Task 5: ShellCommandRouter 与静态 RouteCommand 接线

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Modules/ShellCommandRouter.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel.cs`（新增 `RouteCommand` `RelayCommand<string>`；`ResolveCommandContext()`, `ActiveShellCommandContext`）
- Modify: `src/PeakCan.Host.App/AppShell.xaml`（需要路由的 KeyBinding 改 `RouteCommand` + `CommandParameter`）
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（Shell 构造时把 router 接给 VM）
- Test Create: `tests/PeakCan.Host.App.Tests/Workspace/Modules/ShellCommandRouterTests.cs`

**Interfaces:**
- Consumes: `IShellCommandRouter`、`ShellCommandDescriptor`、`AppShellViewModel` 的 `FocusedViewInstanceId`/`FocusedViewTypeId`/`ActivePageViewInstanceId`。
- Produces: `ShellCommandRouter`（按 `CommandId` 解析/执行、统一 `Resolve` 入口）、`AppShellViewModel.RouteCommand`（`ICommand`，参数 `CommandId`），`AppShellViewModel` 暴露 `ShellCommandContext CurrentCommandContext`。

- [ ] **Step 1: 写失败测试**（`ShellCommandRouterTests.cs`）

```csharp
[Fact]
public async Task Router_Resolve_And_Execute_ShareOneResolution()
{
    var calls = new List<string>();
    var descriptor = new ShellCommandDescriptor(
        "file.save",
        "Ctrl+S",
        ctx => new ShellCommandResolution("script", $"保存脚本：{ctx.FocusedViewTypeId}", true),
        ctx => { calls.Add(ctx.FocusedViewTypeId ?? ""); return Task.CompletedTask; });
    var router = new ShellCommandRouter(new[] { descriptor });
    var ctx = new ShellCommandContext("script", "script", "script", null);

    var resolution = router.Resolve("file.save", ctx);
    await router.ExecuteAsync("file.save", ctx);

    resolution.Title.Should().Be("保存脚本：script");
    calls.Should().Equal("script");
}

[Fact]
public void Router_DuplicateCommandId_Throws()
{
    var d = new ShellCommandDescriptor("x", null, _ => new("t", "t", true), _ => Task.CompletedTask);
    var act = () => new ShellCommandRouter(new[] { d, d });
    act.Should().Throw<InvalidOperationException>();
}

[Fact]
public void Router_DisabledResolution_DoesNotExecute()
{
    var executed = false;
    var d = new ShellCommandDescriptor("x", null,
        _ => new ShellCommandResolution(null, "不可用", false, "无目标"),
        _ => { executed = true; return Task.CompletedTask; });
    var router = new ShellCommandRouter(new[] { d });
    router.ExecuteAsync("x", new ShellCommandContext(null, null, null, null)).GetAwaiter().GetResult();
    executed.Should().BeFalse();
}
```

- [ ] **Step 2: 运行 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShellCommandRouterTests"`
Expected: 编译失败。

- [ ] **Step 3: 实现 router 与 VM 入口**

```csharp
public sealed class ShellCommandRouter : IShellCommandRouter
{
    private readonly Dictionary<string, ShellCommandDescriptor> _byId;
    public ShellCommandRouter(IEnumerable<ShellCommandDescriptor> commands)
    {
        var list = commands.ToList();
        _byId = new Dictionary<string, ShellCommandDescriptor>(StringComparer.Ordinal);
        foreach (var c in list)
        {
            if (string.IsNullOrWhiteSpace(c.CommandId))
                throw new ArgumentException("command id is required", nameof(commands));
            if (!_byId.TryAdd(c.CommandId, c))
                throw new InvalidOperationException($"duplicate command id: {c.CommandId}");
        }
        Commands = list;
    }
    public IReadOnlyList<ShellCommandDescriptor> Commands { get; }
    public ShellCommandResolution Resolve(string commandId, ShellCommandContext context)
        => _byId.TryGetValue(commandId, out var d)
            ? d.Resolve(context)
            : new ShellCommandResolution(null, "未知命令", false, $"未知命令：{commandId}");
    public async Task ExecuteAsync(string commandId, ShellCommandContext context)
    {
        if (!_byId.TryGetValue(commandId, out var d)) return;
        var resolution = d.Resolve(context);
        if (!resolution.CanExecute) return;
        await d.ExecuteAsync(context).ConfigureAwait(true);
    }
}
```

`AppShellViewModel` 新增：

```csharp
private IShellCommandRouter? _commandRouter;
internal void SetCommandRouter(IShellCommandRouter router) => _commandRouter = router;

public ShellCommandContext CurrentCommandContext =>
    new(FocusedViewInstanceId, FocusedViewTypeId, ActivePageViewInstanceId, null);

[RelayCommand]
private Task RouteAsync(string? commandId)
    => string.IsNullOrWhiteSpace(commandId) || _commandRouter is null
        ? Task.CompletedTask
        : _commandRouter.ExecuteAsync(commandId, CurrentCommandContext);
```

XAML 仅把已迁到路由的命令的 `KeyBinding` 从具体命令改为：

```xml
<KeyBinding Modifiers="Control" Key="S"
            Command="{Binding RouteCommand}" CommandParameter="file.save" />
```

未迁移命令保持原绑定，直到对应模块迁入后再替换；Task 1 的 `ShellEntryExtractor` 已能识别该形式。

- [ ] **Step 4: GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShellCommandRouterTests|FullyQualifiedName~ShellEntryExtractorTests|FullyQualifiedName~AppShellShortcutLayoutTests"`
Expected: 全绿。

### Task 6: ReplayFeatureModule（视图/快捷键/保存/关闭）

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Modules/ReplayFeatureModule.cs`
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ShortcutFlow.cs`（移除 `ReplayPrevFrame`/`ReplayNextFrame`/`ReplayAddBookmark` 及 `IsReplayTabActive` 门控，改由模块命令解析）
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/MeasurementFlow.cs` / `ShortcutFlow.cs` 保存命令走 router（保留 `SaveCurrentCommand` 兼容入口委托）
- Modify: `src/PeakCan.Host.App/AppShell.xaml`（回放快捷键 `RouteCommand` 参数：`replay.prev`/`replay.next`/`replay.bookmark`；Ctrl+S 参数 `file.save`）
- Test Modify: `tests/PeakCan.Host.App.Tests/ViewModels/AppShellShortcutTests.cs`
- Test Create: `tests/PeakCan.Host.App.Tests/Workspace/Modules/ReplayFeatureModuleTests.cs`

**Interfaces:**
- Consumes: `IFeatureModule`、`ShellCommandDescriptor`、`IShellCommandRouter`、`ReplayViewModel`（`PrevFrameCommand`/`NextFrameCommand`/`AddBookmarkCommand`）、`ViewClosePolicy.RemoveWithStopAndConfirm()`。
- Produces: `ReplayFeatureModule`：元数据 `replay` 视图（`Offline | Write`, Single, Docked, MenuOrder 30, MenuGroup "发送与台架", ShortcutText "Ctrl+3"）；命令 `replay.prev`/`replay.next`/`replay.bookmark`/`file.save` 的回放分支；关闭策略解析器返回 `RemoveWithStopAndConfirm`。

- [ ] **Step 1: 写失败测试**（`ReplayFeatureModuleTests.cs`）

```csharp
public sealed class ReplayFeatureModuleTests
{
    private static (ReplayViewModel Vm, FeatureModuleBindingContext Context) NewReplayContext()
    {
        var svc = Substitute.For<IReplayService>();
        svc.Frames.Returns(Array.Empty<ReplayFrame>());
        svc.CanIdFilter.Returns((IReadOnlySet<uint>?)null);
        svc.StartTimestamp.Returns((double?)null);
        svc.EndTimestamp.Returns((double?)null);
        svc.ActiveLoopRegion.Returns(((double Start, double End)?)null);
        var library = new TraceSessionLibrary(
            Path.Combine(Path.GetTempPath(), $"tmtrace-replay-module-{Guid.NewGuid():N}.tmtrace"),
            NullLogger<TraceSessionLibrary>.Instance);
        var recent = new RecentSessionsService(
            NullLogger<RecentSessionsService>.Instance,
            Path.Combine(Path.GetTempPath(), $"recent-replay-module-{Guid.NewGuid():N}.json"));
        var session = new ReplayOutputSession(
            new SendService(NullLogger<SendService>.Instance));
        var vm = new ReplayViewModel(
            svc, Substitute.For<IFileDialogService>(), Substitute.For<IAscContentHasher>(),
            Substitute.For<IAscLocator>(), library, recent, null, null, session);
        var services = new ServiceCollection().AddSingleton(vm).BuildServiceProvider();
        return (vm, new FeatureModuleBindingContext
        {
            Services = services,
            Presenter = Substitute.For<IViewPresenter>(),
        });
    }

    [Fact]
    public void ReplayModule_DeclaresViewAndClosePolicy()
    {
        var (_, context) = NewReplayContext();
        var module = new ReplayFeatureModule();
        var meta = module.DescribeMetadata(context.Services);
        meta.Views.Should().ContainSingle(v => v.ViewTypeId == "replay"
            && v.Capabilities == (ViewCapability.Offline | ViewCapability.Write)
            && v.DefaultPlacement == DefaultPlacement.Docked);

        var binding = module.Bind(context);
        var policy = binding.ClosePolicies.Single(c => c.ViewTypeId == "replay")
            .Resolve(new ViewCloseContext("replay", "replay", _ => false));
        policy.Should().Be(ViewClosePolicy.RemoveWithStopAndConfirm());
    }

    [Fact]
    public void ReplayShortcut_OnlyWhenReplayFocused()
    {
        var (_, context) = NewReplayContext();
        var binding = new ReplayFeatureModule().Bind(context);
        var router = new ShellCommandRouter(binding.Commands);
        var focusedReplay = new ShellCommandContext("replay", "replay", "replay", null);
        var focusedOther = new ShellCommandContext("dbc", "dbc", "dbc", null);
        router.Resolve("replay.prev", focusedReplay).CanExecute.Should().BeTrue();
        router.Resolve("replay.prev", focusedOther).CanExecute.Should().BeFalse();
    }
}
```

- [ ] **Step 2: 运行 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ReplayFeatureModuleTests"`
Expected: 编译失败。

- [ ] **Step 3: 实现 ReplayFeatureModule 与命令迁移**

```csharp
public sealed class ReplayFeatureModule : IFeatureModule
{
    public FeatureModuleMetadata DescribeMetadata(IServiceProvider services)
        => new("replay", "回放",
            new[] { new ViewMetadata("replay", "回放", WorkspaceDockLayoutBuilder.MainCategory,
                ViewCapability.Offline | ViewCapability.Write,
                ViewInstancePolicy.Single, DefaultPlacement.Docked,
                MenuOrder: 30, MenuGroup: "发送与台架", ShortcutText: "Ctrl+3") },
            Array.Empty<MeasurementTaskDescriptor>(),
            Array.Empty<ResourceKind>(),
            DataSourceKind.Replay);

    public FeatureModuleBinding Bind(FeatureModuleBindingContext ctx)
    {
        var vm = ctx.Services.GetRequiredService<ReplayViewModel>();
        var commands = new[]
        {
            Cmd("replay.prev", "回放上一帧", "Ctrl+Left", ctx,
                c => c.FocusedViewTypeId == "replay" && vm.PrevFrameCommand.CanExecute(null),
                c => { vm.PrevFrameCommand.Execute(null); return Task.CompletedTask; }),
            Cmd("replay.next", "回放下一帧", "Ctrl+Right", ctx,
                c => c.FocusedViewTypeId == "replay" && vm.NextFrameCommand.CanExecute(null),
                c => { vm.NextFrameCommand.Execute(null); return Task.CompletedTask; }),
            Cmd("replay.bookmark", "回放添加书签", "Ctrl+B", ctx,
                c => c.FocusedViewTypeId == "replay" && vm.AddBookmarkCommand.CanExecute(null),
                c => { vm.AddBookmarkCommand.Execute(null); return Task.CompletedTask; }),
        };
        return new FeatureModuleBinding(
            new Dictionary<string, Func<string, ViewInstance>>
            {
                ["replay"] = _ => new ViewInstance(new ReplayView { DataContext = vm }, vm),
            },
            commands,
            Array.Empty<ViewStateCodecBinding>(),
            new[] { new ViewClosePolicyBinding("replay", _ => ViewClosePolicy.RemoveWithStopAndConfirm()) });
    }

    private static ShellCommandDescriptor Cmd(
        string id, string title, string gesture, FeatureModuleBindingContext ctx,
        Func<ShellCommandContext, bool> can, Func<ShellCommandContext, Task> exec)
        => new(id, gesture,
            c => new ShellCommandResolution(can(c) ? "replay" : null,
                can(c) ? title : $"{title}（回放页未激活）", can(c)),
            exec);
}
```

- `file.save` 由 `LegacyShell`/新的 Save 路由命令统一提供（本 Task 注册到 Replay 模块或一个 ShellModule 内；实现为按 `FocusedViewTypeId` 分派，回放页调用 `vm.SaveCommand`，其它页沿用现有 `SaveCurrentAsync` 分支直到后续 Phase 迁移）。
- `ShortcutFlow` 删除 `ReplayPrevFrame/ReplayNextFrame/ReplayAddBookmark` 及其 `IsReplayTabActive` 门控；`AppShell.xaml` 对应三键改为 `RouteCommand` 参数 `replay.prev` 等。
- 测试：现有 `AppShellShortcutTests` 中回放快捷键断言（Ctrl+←/→/B 在回放页生效、别页不生效）通过；新增 `CommandRouter_FocusedViewGate_UsesShellCommandContext`、`CtrlS_DispatchesByFocusedView`、`Gesture_NormalizedToSingleBinding_NoDoubleInvoke`、`ReplayClose_RemainsRemoveWithStopAndConfirm`、`ScriptEditorShortcutForwarding_Preserved`。

- [ ] **Step 4: GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ReplayFeatureModuleTests|FullyQualifiedName~AppShellShortcutTests|FullyQualifiedName~ShellCommandRouterTests|FullyQualifiedName~AppShellShortcutLayoutTests|FullyQualifiedName~EntryBaselineReconciliationTests"`
Expected: 全绿。

---

## Phase 1C：Script、UDS 与特殊激活（含动态关闭）

### Task 7: 动态关闭策略解析器与控制器

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Modules/ClosePolicyController.cs`
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（`ResolveClosePolicy` 委托改走 `ClosePolicyController`，保留 `ResolveClosePolicyCore`/`ResolveClosePolicyForTest` 兼容）
- Test Create: `tests/PeakCan.Host.App.Tests/Views/DynamicClosePolicyTests.cs`

**Interfaces:**
- Consumes: `ViewCloseContext`、`ViewClosePolicyBinding.Resolve`、`WorkspaceViewController.HasOtherLiveInstanceOfType`、`UdsViewTypeIds`（含 `uds.logAnalysis`）、现有 `ResolveClosePolicyCore`。
- Produces: `ClosePolicyController`：`Resolve(instanceId)` 构造 `ViewCloseContext` 并从模块映射取解析器，未注册类型回退 `ResolveClosePolicyCore`；保持 Confirm/DomainStop 顺序由 `WorkspaceViewController.TryClose` 执行。

- [ ] **Step 1: 写失败测试**（`DynamicClosePolicyTests.cs`）

```csharp
[Fact]
public void UdsResolver_WhenOtherUdsLive_ReturnsRemoveWithoutStop()
{
    var binding = new ViewClosePolicyBinding("uds.flash",
        ctx => ctx.HasOtherLiveInstanceOfType("uds.did")
            ? ViewClosePolicy.Remove()
            : ViewClosePolicy.RemoveWithStopAndConfirm());
    var ctx = new ViewCloseContext("uds.flash", "uds.flash", typeId => typeId == "uds.did");
    binding.Resolve(ctx).Should().Be(ViewClosePolicy.Remove());
}

[Fact]
public void UdsResolver_WhenLastLive_ReturnsRemoveWithStopAndConfirm()
{
    var binding = new ViewClosePolicyBinding("uds.flash",
        ctx => ctx.HasOtherLiveInstanceOfType("uds.logAnalysis")
            ? ViewClosePolicy.Remove()
            : ViewClosePolicy.RemoveWithStopAndConfirm());
    var ctx = new ViewCloseContext("uds.flash", "uds.flash", _ => false);
    binding.Resolve(ctx).Should().Be(ViewClosePolicy.RemoveWithStopAndConfirm());
}

[Fact]
public void ClosePolicyController_FallsBackToLegacyResolver_ForUnregisteredView()
{
    var controller = new ClosePolicyController(
        new Dictionary<string, Func<ViewCloseContext, ViewClosePolicy>>(),
        typeId => typeId == "record" ? ViewClosePolicy.Hide() : ViewClosePolicy.Hide());
    controller.Resolve("record", _ => false).Should().Be(ViewClosePolicy.Hide());
}
```

- [ ] **Step 2: 运行 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DynamicClosePolicyTests"`
Expected: 编译失败。

- [ ] **Step 3: 实现控制器并接入 Shell**

```csharp
public sealed class ClosePolicyController
{
    private readonly IReadOnlyDictionary<string, Func<ViewCloseContext, ViewClosePolicy>> _byType;
    private readonly Func<string?, bool, ViewClosePolicy> _legacyFallback;

    public ClosePolicyController(
        IReadOnlyDictionary<string, Func<ViewCloseContext, ViewClosePolicy>> byType,
        Func<string?, bool, ViewClosePolicy> legacyFallback)
    { _byType = byType; _legacyFallback = legacyFallback; }

    public ViewClosePolicy Resolve(
        string viewInstanceId, string? viewTypeId, Func<string, bool> hasOtherLiveInstanceOfType)
    {
        if (viewTypeId is not null && _byType.TryGetValue(viewTypeId, out var resolve))
            return resolve(new ViewCloseContext(viewInstanceId, viewTypeId, hasOtherLiveInstanceOfType));
        // 由调用方传入 legacyFallback 依赖的 isLastLiveUds，保持既有行为。
        return _legacyFallback(viewTypeId, false);
    }
}
```

- `AppShell.ResolveClosePolicy(viewInstanceId)` 改为：当 `ModuleRuntime` 有 `ClosePolicies` 且 `ResolveTypeId(instanceId)` 命中时用 `ClosePolicyController`，否则走现有 `ResolveClosePolicyCore(typeId, isLastLiveUds)`；`IsLastLiveUdsInstance` 保持不变作为 fallback。
- 新增 `AppShell.ResolveClosePolicyWithContext`（internal 测试接缝）或测试直接注入 `Func<string, bool> hasOther` 验证真实 `WorkspaceViewController` 的 Visible/Hidden 计数（`HasOtherLiveInstanceOfType` 现有语义：Visible 与 Hidden 都算存活）。

- [ ] **Step 4: GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DynamicClosePolicyTests|FullyQualifiedName~ClosePolicyCharacterizationTests|FullyQualifiedName~WorkspaceViewControllerTests"`
Expected: 全绿。

### Task 8: Script / UDS / record / ecu / bench 模块迁移与特殊激活

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Modules/ScriptFeatureModule.cs`
- Create: `src/PeakCan.Host.App/Workspace/Modules/UdsFeatureModule.cs`
- Create: `src/PeakCan.Host.App/Workspace/Modules/RecordFeatureModule.cs`（含 `record` 激活处理器）
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/ViewSwitchFlow.cs`（删 `record`/`ecu.editor`/`bench` switch 分支，改调 `IViewActivationHandler`）
- Modify: `src/PeakCan.Host.App/Workspace/Modules/ReplayFeatureModule.cs`（保留回放命令）
- Test Modify/Create: `tests/PeakCan.Host.App.Tests/ViewModels/AppShellShortcutTests.cs`、`tests/PeakCan.Host.App.Tests/Views/DynamicClosePolicyTests.cs`、`tests/PeakCan.Host.App.Tests/Views/UdsCloseTests.cs`

**Interfaces:**
- Consumes: `ClosePolicyController`、`IViewActivationHandler`、Script/UDS/Record VMs（经 `FeatureModuleBindingContext.Services` 解析）。
- Produces: Script/UDS/UDS 日志分析/ECU 编辑器等模块元数据与绑定；`ScriptFeatureModule` 命令 `script.new`/`script.save`/`script.saveAs`；`UdsFeatureModule` 关闭解析器遍历全部 `uds.*` 类型；`RecordFeatureModule` 关闭策略 `Hide()`、激活处理器 `ToggleRecordingPanel`。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void UdsClose_OtherUdsLiveIncludingLogAnalysis_RemovesWithoutStop()
{
    var ctx = new ViewCloseContext("uds.flash", "uds.flash",
        typeId => typeId == "uds.logAnalysis");
    var resolve = UdsFeatureModule.ResolveClosePolicy;
    var policy = resolve(ctx);
    policy.Destination.Should().Be(CloseDestination.Remove);
    policy.Modifiers.Should().Be(CloseModifier.None);
}

[Fact]
public void UdsClose_LastUdsLive_ConfirmsAndStops()
{
    var ctx = new ViewCloseContext("uds.flash", "uds.flash", _ => false);
    UdsFeatureModule.ResolveClosePolicy(ctx)
        .Should().Be(ViewClosePolicy.RemoveWithStopAndConfirm());
}

[Fact]
public void RecordActivation_TogglesPanelNotMaterialize()
{
    var presenter = Substitute.For<IViewPresenter>();
    var toggled = false;
    var handler = new RecordFeatureModule.ActivationHandler(() => toggled = true);
    handler.TryHandle("record", presenter).Should().BeTrue();
    toggled.Should().BeTrue();
    presenter.DidNotReceive().TryPresent("record");
}

[Fact]
public void RecordClose_HidesAndKeepsRecording()
{
    AppShell.ResolveClosePolicyForTest("record", isLastLiveUds: false)
        .Should().Be(ViewClosePolicy.Hide());
}
```

- [ ] **Step 2: 运行 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsCloseTests|FullyQualifiedName~DynamicClosePolicyTests|FullyQualifiedName~AppShellShortcutTests"`
Expected: 新测试编译失败或断言失败。

- [ ] **Step 3: 实现模块迁移**

`UdsFeatureModule`：

```csharp
public static ViewClosePolicy ResolveClosePolicy(ViewCloseContext ctx)
{
    var otherUdsLive = UdsViewTypeIds.Any(typeId => ctx.HasOtherLiveInstanceOfType(typeId));
    return otherUdsLive
        ? ViewClosePolicy.Remove()
        : ViewClosePolicy.RemoveWithStopAndConfirm();
}
```

- 元数据包含 `uds.session`/`uds.did`/`uds.routine`/`uds.dtc`/`uds.flash`/`uds.logAnalysis` 六个视图（字段与 `WorkspaceViewCatalog` 现值严格一致）；`Bind` 提供全部工厂、关闭策略绑定（每个 typeId 指向 `ResolveClosePolicy`）、`uds.testerpresent`/`uds.flash` 任务描述符留到 Task 11 接入（或先用现有工厂）。
- `ScriptFeatureModule`：`script` 视图关闭策略返回 `RemoveWithStopAndConfirm()`；Ctrl+S 的 Script 分支在 `file.save` 的 `Resolve`/`ExecuteAsync` 中返回目标 `script` 调 `ScriptViewModel.SaveCommand`；`Ctrl+Shift+S` 的 `script.saveAs` 与 `Ctrl+N` 的 `script.new` 迁到命令表并排除重复绑定。
- `RecordFeatureModule`：`record` 视图元数据、关闭策略 `Hide()`、`IViewActivationHandler` 调 `ToggleRecordingPanel`；删除 `OpenView` 的 `case "record"`。
- `EcuEditor`/`Bench` 特例：为 `ecu.editor` 提供激活种子处理（保留 `SeedIfEmpty`），`bench` 不可用提示改由模块激活处理；删除 `OpenView` 中对应 `switch` 分支。
- `ShortcutFlow` 中 Script/UDS 相关门控与命令迁移到路由；`AppShell.xaml` 对应 `InputBindings` 改为 `RouteCommand` 参数。

- [ ] **Step 4: GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~UdsCloseTests|FullyQualifiedName~DynamicClosePolicyTests|FullyQualifiedName~ClosePolicyCharacterizationTests|FullyQualifiedName~AppShellShortcutTests|FullyQualifiedName~TraceMultiInstance|FullyQualifiedName~WorkspaceViewControllerTests|FullyQualifiedName~AppShellShortcutLayoutTests|FullyQualifiedName~EntryBaselineReconciliationTests"`
Expected: 全绿。

---

## Phase 2A：工程资源、数据来源、版本与事务

### Task 9: 资源台账 + 事务 + 接入 loader

**Files:**
- Create: `src/PeakCan.Host.Core/Resources/ProjectResourceContracts.cs`
- Create: `src/PeakCan.Host.App/Workspace/Recovery/ProjectResources.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRecoveryHost.cs`（恢复期使用事务）、`WorkspaceCoordinator.cs`（资源投影映射与 Unregister 联动）
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/AppServicesFlow.cs`（注册 `IProjectResources`）
- Test Create: `tests/PeakCan.Host.App.Tests/Workspace/ProjectResourcesTests.cs`

**Interfaces:**
- Consumes: `WorkspaceResourceEntry`（`Id/Kind/RawKind/Path/Fingerprint/OwnerViews/Raw`）、`WorkspaceRecoveryHost.Commit/Discard`、现有 loader 入口。
- Produces: `ResourceKind`、`ResourceState`、`ProjectResourceRef`（含 `PersistedKind`）、`IProjectResources`、`IProjectResourceTransaction`；`ProjectResources` 实现。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void Transaction_CommitPublishesAll_VisibleToAll()
{
    var resources = new ProjectResources();
    using var tx = resources.BeginTransaction();
    tx.Stage(ResourceKind.Dbc, "dbc:1", "a.dbc", "sha256:aaa", persistedKind: "Dbc");
    resources.All.Should().BeEmpty("暂存期间不可见");

    tx.Commit();

    resources.All.Should().ContainSingle(r => r.Id == "dbc:1"
        && r.Kind == ResourceKind.Dbc && r.PersistedKind == "Dbc");
}

[Fact]
public void Transaction_Discard_LeavesCurrentProjectUntouched()
{
    var resources = new ProjectResources();
    using (var first = resources.BeginTransaction())
    {
        first.Stage(ResourceKind.Dbc, "a", "a.dbc", "fp-a");
        first.Commit();
    }
    using (var second = resources.BeginTransaction())
    {
        second.Stage(ResourceKind.Dbc, "b", "b.dbc", "fp-b");
        // 未 Commit 直接 Dispose
    }
    resources.All.Should().ContainSingle(r => r.Id == "a");
    resources.TryGet("b", out _).Should().BeFalse();
}

[Fact]
public void Unregister_ReleasesResourceAndNotifies()
{
    var resources = new ProjectResources();
    using var tx = resources.BeginTransaction();
    tx.Stage(ResourceKind.Log, "log:1", "a.asc", "fp", persistedKind: "Asc");
    tx.Commit();
    var changed = 0;
    resources.Changed += () => changed++;

    resources.Unregister("log:1");

    resources.All.Should().BeEmpty();
    changed.Should().Be(1);
}
```

- [ ] **Step 2: 运行 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ProjectResourcesTests"`
Expected: 编译失败。

- [ ] **Step 3: 实现 Core 契约与 App 台账**

```csharp
namespace PeakCan.Host.Core.Resources;

public enum ResourceKind { Dbc, Odx, A2l, ChannelConfig, Log, TestSuite, Script, Other }
public enum ResourceState { Loaded, Missing, Stale }

public sealed record ProjectResourceRef(
    ResourceKind Kind, string Id, string? Path, string? Fingerprint,
    string? Version = null, ResourceState State = ResourceState.Loaded,
    string? PersistedKind = null);

public interface IProjectResources
{
    IReadOnlyList<ProjectResourceRef> All { get; }
    event Action? Changed;
    IProjectResourceTransaction BeginTransaction();
    bool TryGet(string id, out ProjectResourceRef reference);
    void Unregister(string id);
}

public interface IProjectResourceTransaction : IDisposable
{
    ProjectResourceRef Stage(ResourceKind kind, string id, string? path, string? fingerprint,
        string? version = null, string? persistedKind = null);
    void UpdateState(string id, ResourceState state);
    void Commit();
}
```

`ProjectResources`：内部 `_committed` 字典 + 每个事务独立 staging 字典；`Stage` 返回 `ProjectResourceRef`（暂存不触发 `Changed`）；`Commit` 合并到 `_committed`（保留未在本次事务声明的旧资源，除非显式 Unregister；恢复场景先 `BeginTransaction` 后按需替换/清理），触发一次 `Changed`；`Dispose` 未 Commit 丢弃 staging。`WorkspaceRecoveryHost` 在恢复开始时开启事务，成功路径 `Commit`，取消/失败路径 `Dispose`（Discard），与现有 `Commit/Discard` 对齐。

- 接入 loader：在 DBC 加载成功（`DbcService` 调用侧）、ODX 导入、A2L 加载、Trace/Replay 文件打开、测试套件加载完成后 `Stage` 并 `Commit`（单资源开短事务）；失败调用 `UpdateState(Missing)` 并保持原错误文案。
- `WorkspaceResourceEntry` 到 `ProjectResourceRef` 的映射：`RawKind` 映射 `Kind` + 原样存入 `PersistedKind`；`Raw`/未知字段仍由 `WorkspaceResourceEntry.ToJson()` 保留，**不**从 `Log` 反推 `Asc/Blf/Mf4/Tmtrace`。
- 测试：`ProjectResources_RegisterLoadedDbc_CarriesPathAndFingerprint`、`ProjectResources_Unregister_InvalidatesDependents`；现有 `WorkspaceCoordinator`/`WorkspaceRecoveryHost`/`WorkspaceResourceDocument` 测试全绿。

- [ ] **Step 4: GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ProjectResources|FullyQualifiedName~WorkspaceResourceDocument|FullyQualifiedName~WorkspaceCoordinator|FullyQualifiedName~WorkspaceRecovery"`
Expected: 全绿。

### Task 10: 数据来源注册表、Session 与版本/epoch 失效

**Files:**
- Create: `src/PeakCan.Host.Core/DataSources/DataSourceContracts.cs`
- Create: `src/PeakCan.Host.App/Workspace/Context/DataSourceRegistry.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Recovery/WorkspaceRecoveryHost.cs`（Replay/TraceViewer 发布带 ResourceId + 指纹 + Revision 的来源）
- Modify: `src/PeakCan.Host.App/ViewModels/ReplayViewModel*.cs`（打开文件发布/重载新 Revision；保存 session）
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel*.cs`（离线来源发布）
- Test Create: `tests/PeakCan.Host.App.Tests/Workspace/DataSourceRegistryTests.cs`

**Interfaces:**
- Consumes: `ConnectedChannelsSource.Epoch`/`Changed`、`IProjectResources`、`ViewDataSource`、DBC/ODX/A2L 指纹。
- Produces: `DataSourceKind`、`DataSourceKey(SourceId, Revision)`、`DataSourceRef`、`IDataSourceSession`、`IDataSourceRegistry`、`DataSourceRegistry` 实现。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void SamePathReload_AdvancesRevision_AndInvalidatesOldSession()
{
    var registry = new DataSourceRegistry();
    var first = registry.Publish("replay", DataSourceKind.Replay,
        resourceId: "log:1", channelHandle: null, parseConfigFingerprint: "dbc:fp1",
        epoch: 0, displayLabel: "a.asc");
    var session = registry.Open(first.Key);
    session.IsAvailable.Should().BeTrue();
    var invalidated = 0;
    session.Invalidated += () => invalidated++;

    var second = registry.Publish("replay", DataSourceKind.Replay,
        resourceId: "log:1", channelHandle: null, parseConfigFingerprint: "dbc:fp1",
        epoch: 0, displayLabel: "a.asc");

    second.Key.SourceId.Should().Be("replay");
    second.Key.Revision.Should().BeGreaterThan(first.Key.Revision);
    registry.IsCurrent(first.Key).Should().BeFalse();
    registry.TryResolve(first.Key, out _).Should().BeFalse();
    registry.TryResolve(second.Key, out _).Should().BeTrue();
    session.IsAvailable.Should().BeFalse();
    invalidated.Should().Be(1);
}

[Fact]
public void ConnectionEpochAdvances_InvalidatesRealtimeSession()
{
    var channels = new ConnectedChannelsSource();
    var registry = new DataSourceRegistry(channels);
    var first = registry.Publish("realtime", DataSourceKind.Realtime, null, null, "dbc:fp1", epoch: channels.Epoch);
    var session = registry.Open(first.Key);
    channels.Publish(new[] { new HilViewModel.ConnectedChannel(0x51, BaudRate.Can1Mbps, false, "CAN1") });
    session.IsAvailable.Should().BeFalse();

    var next = registry.Publish("realtime", DataSourceKind.Realtime, null, null, "dbc:fp1", epoch: channels.Epoch);
    next.Key.Revision.Should().BeGreaterThan(first.Key.Revision);
}

[Fact]
public void UnknownKind_RemainsUnknown()
{
    DataSourceRegistry.MapKind(ViewDataSource.Unknown).Should().Be(DataSourceKind.Unknown);
}
```

- [ ] **Step 2: 运行 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DataSourceRegistryTests"`
Expected: 编译失败。

- [ ] **Step 3: 实现契约与注册表**

```csharp
namespace PeakCan.Host.Core.DataSources;

public enum DataSourceKind { Realtime, Replay, OfflineReadOnly, Unknown }
public readonly record struct DataSourceKey(string SourceId, long Revision);

public sealed record DataSourceRef(
    DataSourceKey Key, DataSourceKind Kind, string? ResourceId,
    ushort? ChannelHandle, string? ParseConfigFingerprint, long Epoch,
    string? DisplayLabel = null);

public interface IDataSourceSession : IDisposable
{
    DataSourceKey Key { get; }
    DataSourceRef Ref { get; }
    bool IsAvailable { get; }
    event Action? Invalidated;
}

public interface IDataSourceRegistry
{
    IReadOnlyList<DataSourceRef> Active { get; }
    event Action? Changed;
    DataSourceRef Publish(string sourceId, DataSourceKind kind, string? resourceId,
        ushort? channelHandle, string? parseConfigFingerprint, long epoch,
        string? displayLabel = null);
    IDataSourceSession Open(DataSourceKey key);
    bool IsCurrent(DataSourceKey key);
    bool TryResolve(DataSourceKey key, out DataSourceRef reference);
    void Invalidate(DataSourceKey key);
}
```

- `DataSourceRegistry`：按 `SourceId` 保存当前 `DataSourceRef` 与严格递增 `_revision`；同 `SourceId` 再 `Publish` 生成新 Key，旧 Key 标记失效并通知旧 session `Invalidated`；`Open` 返回句柄；`Invalidate(key)` 只失效匹配 key（不失效更新版本）；订阅 `ConnectedChannelsSource.Changed` 时，仅当实时来源的 `Epoch != channels.Epoch` 时把旧实时来源失效（新的实时 Publish 由实时接收链路/连接发布者触发，保留 `LiveFrameSlot` epoch 语义）。
- 接入 Replay：打开/重载文件时 `Publish("replay", DataSourceKind.Replay, resourceId, null, parseFingerprint, epoch: 0, displayLabel)`；重载同路径也递增 revision；`WorkspaceRecoveryHost` 捕获 Replay 来源时记录 `DataSourceKey`（不再只靠固定 `"replay"` 字符串定位版本）。
- 接入 TraceViewer 离线：每个离线 source 发布 `OfflineReadOnly` 来源，ResourceId 关联台账。
- 保留 `ViewDataSource` 枚举及 `WorkspaceViewController.ResolveDataSource` 现有行为；新增 `DataSourceRegistry.MapKind(ViewDataSource)` 映射。
- 测试：`DataSourceRegistry_PublishReplayFile_CarriesResourceIdAndParseFingerprint`、`DataSourceRegistry_OldKey_TryResolveReturnsFalse`、`DataSourceRegistry_UnknownView_RemainsUnknown`、`SignalIdentityFormatTests`/`TraceViewerChannelWatchTests`/`DbcLayoutViewModelTests` 通过。

- [ ] **Step 4: GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DataSourceRegistry|FullyQualifiedName~SignalIdentity|FullyQualifiedName~TraceViewerChannelWatch|FullyQualifiedName~DbcLayoutViewModel"`
Expected: 全绿。

---

## Phase 2B：测量任务声明、证据查询与 Replay 完整切片

### Task 11: 测量任务声明（模块一对多）+ 合并校验

**Files:**
- Modify: `src/PeakCan.Host.App/Services/Measurement/MeasurementParticipantFactory.cs`
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/AppServicesFlow.cs`（协调器工厂读取 `ShellModuleMetadataCatalog.MeasurementTasks`）
- Modify: `src/PeakCan.Host.App/Workspace/Modules/ReplayFeatureModule.cs`、`ScriptFeatureModule.cs`、`UdsFeatureModule.cs`、`HilFeatureModule.cs`（或现有模块）声明各自任务
- Test Create/Modify: `tests/PeakCan.Host.App.Tests/Services/MeasurementTaskDeclarationTests.cs`

**Interfaces:**
- Consumes: `MeasurementTaskDescriptor`、`ShellModuleMetadataCatalog.MeasurementTasks`、`MeasurementParticipantFactory.Build(deps)`、`GlobalMeasurementCoordinator`。
- Produces: `MeasurementParticipantFactory.Build(MeasurementParticipantDependencies deps, IEnumerable<MeasurementTaskDescriptor> moduleTasks, IServiceProvider services)`：合并模块任务与现有参与者，校验全局 `TaskId` 唯一且 `TaskId == ParticipantId`；保留 11 个参与者及仅停止任务语义。

- [ ] **Step 1: 写失败测试**

```csharp
using var provider = new ServiceCollection().BuildServiceProvider();

static IMeasurementParticipant Stub(string id, int stopOrder = 1,
    Task<StartOutcome?>? start = null)
{
    var p = Substitute.For<IMeasurementParticipant>();
    p.ParticipantId.Returns(id);
    p.StopOrder.Returns(stopOrder);
    p.IsActive.Returns(false);
    p.StartAsync(Arg.Any<CancellationToken>()).Returns(start ?? Task.FromResult<StartOutcome?>(null));
    return p;
}

[Fact]
public void ModuleMeasurementTasks_MultiplePerModule_AllRegistered()
{
    var u1 = Stub("uds.testerpresent");
    var u2 = Stub("uds.flash");
    var tasks = new[]
    {
        new MeasurementTaskDescriptor("uds", "uds.testerpresent", _ => u1),
        new MeasurementTaskDescriptor("uds", "uds.flash", _ => u2),
    };
    var participants = MeasurementParticipantFactory.Merge(
        Array.Empty<IMeasurementParticipant>(), tasks, provider);
    participants.Should().Contain(new[] { u1, u2 });
}

[Fact]
public void ModuleMeasurementTask_TaskIdMismatch_Throws()
{
    var p = Stub("actual.id");
    var task = new MeasurementTaskDescriptor("m", "declared.id", _ => p);
    var act = () => MeasurementParticipantFactory.Merge(
        Array.Empty<IMeasurementParticipant>(), new[] { task }, provider);
    act.Should().Throw<InvalidOperationException>().WithMessage("*declared.id*actual.id*");
}

[Fact]
public async Task ModuleMeasurementTask_StopOnlyTask_NotStartedByGlobalStart()
{
    var stopOnly = Stub("stop.only", start: Task.FromResult<StartOutcome?>(null));
    var task = new MeasurementTaskDescriptor("m", "stop.only", _ => stopOnly);
    var merged = MeasurementParticipantFactory.Merge(
        Array.Empty<IMeasurementParticipant>(), new[] { task }, provider);
    var coordinator = new GlobalMeasurementCoordinator(merged, prompt: null, ownerProvider: null);

    var report = await coordinator.StartAsync(CancellationToken.None);

    await stopOnly.Received(1).StartAsync(Arg.Any<CancellationToken>());
    report.Outcomes.Should().NotContain(o => o.ParticipantId == "stop.only");
}
```

- [ ] **Step 2: 运行 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~MeasurementTaskDeclarationTests"`
Expected: 编译失败。

- [ ] **Step 3: 实现**

`MeasurementParticipantFactory` 增加纯合并入口与可选参数重载（保留旧签名兼容）：

```csharp
public static IReadOnlyList<IMeasurementParticipant> Merge(
    IReadOnlyList<IMeasurementParticipant> existing,
    IEnumerable<MeasurementTaskDescriptor> moduleTasks,
    IServiceProvider services)
{
    var list = existing.ToList();
    var ids = new HashSet<string>(list.Select(p => p.ParticipantId), StringComparer.Ordinal);
    foreach (var task in moduleTasks)
    {
        var p = task.Create(services);
        if (!string.Equals(p.ParticipantId, task.TaskId, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"measurement task id mismatch: declared {task.TaskId}, created {p.ParticipantId}");
        if (!ids.Add(p.ParticipantId))
            throw new InvalidOperationException($"duplicate measurement task id: {task.TaskId}");
        list.Add(p);
    }
    return list;
}

public static IReadOnlyList<IMeasurementParticipant> Build(
    MeasurementParticipantDependencies deps,
    IEnumerable<MeasurementTaskDescriptor>? moduleTasks = null,
    IServiceProvider? services = null)
{
    var legacy = BuildLegacy(deps); // 现有 11 个参与者机械提取为 private BuildLegacy
    return moduleTasks is null || services is null
        ? legacy
        : Merge(legacy, moduleTasks, services);
}
```

- 各已迁移模块声明自己的任务（Replay: `replay`；Script: `script`；UDS: `uds.testerpresent`、`uds.flash`; HIL 模块后补 `hil.run`/`hil.trial`；尚未迁移的参与者继续由 `BuildLegacy` 产生，合并后唯一性校验保证不重复）。
- `AppServicesFlow` 构造 `GlobalMeasurementCoordinator` 时将 `metadata.MeasurementTasks` 传入。

- [ ] **Step 4: GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~MeasurementTaskDeclarationTests|FullyQualifiedName~MeasurementParticipantCharacterizationTests|FullyQualifiedName~GlobalMeasurementCoordinatorStopTests|FullyQualifiedName~StopReportTests"`
Expected: 全绿。

### Task 12: EvidenceRef 扩展、EvidenceSummary 与 IEvidenceQuery 适配器

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Context/EvidenceRef.cs`（`SourceRevision`/`ExplicitKind`/`Kind` 推导）
- Create: `src/PeakCan.Host.Core/Evidence/EvidenceSummary.cs`
- Create: `src/PeakCan.Host.Analysis/Evidence/IEvidenceQuery.cs`
- Create: `src/PeakCan.Host.Analysis/Evidence/EvidenceQueryPaging.cs`
- Create: `src/PeakCan.Host.App/Workspace/Context/AppEvidenceQuery.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Context/HandoffCoordinator.cs`（BuildId 纳入 `SourceRevision`）
- Test Create: `tests/PeakCan.Host.App.Tests/Workspace/EvidenceQueryTests.cs`
- Test Modify: `tests/PeakCan.Host.App.Tests/Workspace/EvidenceIdentityCharacterizationTests.cs`

**Interfaces:**
- Consumes: `WorkspaceContext`、`ITraceSessionRegistry`/`TraceSessionService`、`EvidenceLocator`、`DataSourceRegistry`、`HandoffCoordinator.BuildId`。
- Produces: `EvidenceKind`、`EvidenceSummary`、`EvidenceQuery`、`EvidenceQueryPage`、`IEvidenceQuery`、`AppEvidenceQuery`；`EvidenceRef` init 属性；`EvidenceKindMap.FromOrigin`。

- [ ] **Step 1: 写失败测试**（`EvidenceIdentityCharacterizationTests.cs` 补）：

```csharp
[Theory]
[InlineData(EvidenceOrigin.Trace, EvidenceKind.Frame)]
[InlineData(EvidenceOrigin.Signal, EvidenceKind.Signal)]
[InlineData(EvidenceOrigin.Uds, EvidenceKind.UdsTransaction)]
[InlineData(EvidenceOrigin.UdsOffline, EvidenceKind.UdsOfflineTransaction)]
public void EvidenceKind_Default_DerivesFromOrigin(EvidenceOrigin origin, EvidenceKind expected)
{
    new EvidenceRef("s", 0x51, 1, "v", Origin: origin).Kind.Should().Be(expected);
}

[Fact]
public void HandoffId_ChangesWhenSourceRevisionChanges()
{
    var selected = new TraceSelected(0x100, IsExtended: false, TimestampMicroseconds: 1_000,
        MessageName: "M", SignalName: "S");
    var a = HandoffCoordinator.BuildId(HandoffOrigin.Trace, "replay", 0x51, selected, sourceRevision: 1);
    var b = HandoffCoordinator.BuildId(HandoffOrigin.Trace, "replay", 0x51, selected, sourceRevision: 2);

    a.Should().NotBe(b);
}
```

`EvidenceQueryTests.cs`（分页逻辑放在 Analysis 的纯静态 `EvidenceQueryPaging`，便于不依赖真实会话测试；`AppEvidenceQuery` 调它）：

```csharp
[Fact]
public void EvidenceQueryPaging_PagesAndClampsMaxResults()
{
    var all = Enumerable.Range(0, 5)
        .Select(i => new EvidenceSummary(
            EvidenceKind.Frame, new DataSourceKey("replay", 1),
            0x51, (ulong)i, $"frame-{i}", null))
        .ToList();
    var query = new EvidenceQuery(
        EvidenceKind.Frame, new DataSourceKey("replay", 1), Offset: 1, MaxResults: 2);

    var page = EvidenceQueryPaging.Page(all, query);

    page.Items.Select(i => i.TimestampMicroseconds).Should().Equal(1UL, 2UL);
    page.TotalCount.Should().Be(5);
    page.HasMore.Should().BeTrue();
    EvidenceQueryPaging.MaxResultsFor(5000).Should().Be(1000, "MaxResults 上限钳制");
}
```

- [ ] **Step 2: 运行 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EvidenceQueryTests|FullyQualifiedName~EvidenceIdentityCharacterizationTests"`
Expected: 编译失败。

- [ ] **Step 3: 实现**

`EvidenceRef.cs`（保持位置参数不变）：

```csharp
public sealed record EvidenceRef(
    string SourceId, ushort ChannelHandle, ulong TimestampMicroseconds,
    string ViewInstanceId, uint? FrameIdRaw = null, bool? FrameIsExtended = null,
    string? MessageName = null, string? SignalName = null,
    EvidenceOrigin Origin = EvidenceOrigin.Trace, int? TransactionIndex = null)
{
    public long SourceRevision { get; init; }
    public EvidenceKind? ExplicitKind { get; init; }
    public EvidenceKind Kind => ExplicitKind ?? EvidenceKindMap.FromOrigin(Origin);
}

internal static class EvidenceKindMap
{
    public static EvidenceKind FromOrigin(EvidenceOrigin origin) => origin switch
    {
        EvidenceOrigin.Trace => EvidenceKind.Frame,
        EvidenceOrigin.Signal => EvidenceKind.Signal,
        EvidenceOrigin.Uds => EvidenceKind.UdsTransaction,
        EvidenceOrigin.UdsOffline => EvidenceKind.UdsOfflineTransaction,
        _ => EvidenceKind.Frame,
    };
}
```

Core：

```csharp
namespace PeakCan.Host.Core.Evidence;

public enum EvidenceKind { Frame, Signal, UdsTransaction, UdsOfflineTransaction, Anomaly, TestStep }

public sealed record EvidenceSummary(
    EvidenceKind Kind, DataSourceKey Source, ushort? ChannelHandle,
    ulong TimestampMicroseconds, string? Label, string? Detail);
```

Analysis：

```csharp
namespace PeakCan.Host.Analysis.Evidence;

public sealed record EvidenceQuery(
    EvidenceKind Kind, DataSourceKey? Source = null, ushort? ChannelHandle = null,
    ulong? FromMicroseconds = null, ulong? ToMicroseconds = null,
    int Offset = 0, int MaxResults = 200);

public sealed record EvidenceQueryPage(
    IReadOnlyList<EvidenceSummary> Items, int TotalCount, bool HasMore);

public interface IEvidenceQuery
{
    Task<EvidenceQueryPage> QueryAsync(EvidenceQuery query, CancellationToken ct);
}
```

- `AppEvidenceQuery` 适配现有 Trace/信号/UDS 离线/Replay 来源数据；校验 `query.Source` 与 `DataSourceRegistry.IsCurrent`（旧版本返回空并带失效语义由上层提示）；`MaxResults` 上限钳制（如 1000）；`Offset`/`MaxResults` 分页返回 `TotalCount`/`HasMore`；原始数据工具继续用 `ISessionSources`/`IChatToolContext`。
- `HandoffCoordinator.BuildId` 增加可选参数 `long sourceRevision = 0`，哈希 key 增加 `|{sourceRevision}`（新证据写当前 `DataSourceKey.Revision`，旧证据 0 走兼容分支；旧调用点因默认值零改动）。
- 新生成 `EvidenceRef` 的调用点补 `SourceRevision`（Trace/信号/UDS 离线/Replay 选择发布器逐个补，找不到 DataSourceKey 时保持 0 由 migration 兼容分支处理）。

- [ ] **Step 4: GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~EvidenceQueryTests|FullyQualifiedName~EvidenceIdentityCharacterizationTests|FullyQualifiedName~EvidenceLocator|FullyQualifiedName~Handoff"`
Expected: 全绿（现有定位/Handoff 测试不回归）。

### Task 13: EvidenceLocator 的 Replay 分支与 Replay 完整切片

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Context/EvidenceLocator.cs`（新增 Replay 分支：校验 `DataSourceKey` 当前版本后按 channel+format+raw id+timestamp 在 Replay 来源定位；旧版本/失效源提示原因，不选近似帧）
- Modify: `src/PeakCan.Host.App/ViewModels/ReplayViewModel*.cs`（帧选择发布 `EvidenceRef` 带 `SourceRevision`；预览回放路径保持无总线写）
- Modify: `src/PeakCan.Host.App/ViewModels/TraceViewerViewModel*.cs` / `SignalViewModel*.cs`（证据发布带当前 DataSourceKey.Revision）
- Test Create: `tests/PeakCan.Host.App.Tests/Workspace/ReplaySliceTests.cs`

**Interfaces:**
- Consumes: `DataSourceRegistry`、`EvidenceRef.SourceRevision`、`ReplayViewModel`、`IReplayService`、`ReplayOutputSession`（预览路径）、`GlobalMeasurementCoordinator`、`AppEvidenceQuery`。
- Produces: Replay 定位与失效提示路径；`ReplaySliceTests` 覆盖 spec §4 Phase 2B 全链路。

- [ ] **Step 1: 写失败测试**（`ReplaySliceTests.cs`）

```csharp
[Fact]
public void ReplaySlice_OpenAsc_RegistersResourceAndPublishesSource()
{
    var registry = new DataSourceRegistry();
    var resources = new ProjectResources();
    using var tx = resources.BeginTransaction();
    var res = tx.Stage(ResourceKind.Log, "log:asc", "a.asc", "sha256:fp",
        persistedKind: "Asc");
    tx.Commit();

    var first = registry.Publish("replay", DataSourceKind.Replay,
        resourceId: res.Id, channelHandle: null, parseConfigFingerprint: "dbc:fp", epoch: 0);
    var second = registry.Publish("replay", DataSourceKind.Replay,
        resourceId: res.Id, channelHandle: null, parseConfigFingerprint: "dbc:fp", epoch: 0);

    first.ResourceId.Should().Be("log:asc");
    first.Key.Revision.Should().Be(1);
    second.Key.Revision.Should().Be(2);
}

[Fact]
public void ReplaySlice_ReloadSamePath_OldEvidenceBecomesStale()
{
    var registry = new DataSourceRegistry();
    var first = registry.Publish("replay", DataSourceKind.Replay, "log:asc", null, "dbc:fp", 0);
    var evidence = new EvidenceRef("replay", 0x51, 1_000, "replay")
    {
        SourceRevision = first.Key.Revision,
    };
    registry.Publish("replay", DataSourceKind.Replay, "log:asc", null, "dbc:fp", 0);

    var oldKey = new DataSourceKey(evidence.SourceId, evidence.SourceRevision);
    registry.IsCurrent(oldKey).Should().BeFalse("旧证据必须判定失效");
    registry.TryResolve(oldKey, out _).Should().BeFalse("旧证据不得解析到新版本");
}
```

（预览零总线写沿用现有 `ReplayOutputSessionTests.PreviewSession_NeverCallsSendService` 与 `Output_*` 红线；全局停止沿用 `MeasurementTaskDeclarationTests` 与 `GlobalMeasurementCoordinatorStopTests` 的 `replay` 参与者语义，本 Task 不重复造 FakeChannel/协调器替身，只把这两个测试类纳入下方过滤器。）

- [ ] **Step 2: 运行 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ReplaySliceTests"`
Expected: 失败（Locator Replay 分支/证据 revision 尚未实现）。

- [ ] **Step 3: 实现 Replay 分支与证据版本**

- `EvidenceLocator` 在现有 `switch (evidence.Origin)` 前检查版本：
  - `var key = new DataSourceKey(evidence.SourceId, evidence.SourceRevision);`
  - 若 `_dataSources` 存在：对 Replay 来源（`DataSourceRef.Kind == DataSourceKind.Replay` 或 Replay 专用标记）走 `LocateReplay(evidence)`：先要求 `_dataSources.IsCurrent(key)`；匹配 channel + format + raw id + timestamp（使用 Replay 当前加载帧/服务）；不匹配或旧版本调用 `ReportStale("数据来源已更新，旧证据无法定位")`，绝不选中同时间戳近似帧。
  - 旧证据 `SourceRevision == 0` 且该来源已版本化 → 按失效处理；未登记来源的旧测试路径保留原分支。
- Replay 帧选择发布 `EvidenceRef` 时设 `SourceRevision = _replaySource.Ref.Key.Revision`（来源会话对象从 Registry 取得；打开/重载后更新）；信号/UDS 离线发布器同样填当前 Revision。
- 保留 Replay 预览零总线写入（`ReplayOutputSessionTests` 既有断言）与全局停止 `replay` 参与者的顺序/残余语义。
- `Data?` 不要引入无关接口。

- [ ] **Step 4: GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ReplaySliceTests|FullyQualifiedName~EvidenceLocator|FullyQualifiedName~ReplayOutputSession|FullyQualifiedName~GlobalMeasurementCoordinatorStopTests|FullyQualifiedName~StopReportTests|FullyQualifiedName~SignalIdentity"`
Expected: 全绿。

---

## Phase 3：其余模块迁移与壳瘦身

### Task 14: 其余视图模块化 + 移除 Shell 领域 VM 透传

**Files:**
- Create/Modify: `src/PeakCan.Host.App/Workspace/Modules/*FeatureModule.cs`（trace、dbc、signal.data、signal.graphics、stats、send/transmit、traceviewer、hil、ecu.editor、bench、xcp、uds 其余视图、ai）
- Modify: `src/PeakCan.Host.App/Workspace/Registry/WorkspaceViewCatalog.cs`（删除静态注册；保留兼容适配仅给测试/旧构造点直到迁移完成）
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel.cs`（删除 `TraceViewModel`/`DbcViewModel`/`ReplayViewModel`/`ScriptViewModel`/`Transmit`/`SignalViewModel`/`StatsViewModel`/`HilPanel`/`EcuEditor`/`BenchPanel`/`XcpViewModel`/`Uds`/`RecordingPanel` 等透传属性）
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/*Flow.cs`（依赖领域 VM 的分支改命令路由/模块）
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/AppServicesFlow.cs`（移除对壳透传的依赖）
- Test Modify: `tests/PeakCan.Host.App.Tests/Workspace/Modules/ModuleCompositionTests.cs` + 新增 `tests/PeakCan.Host.App.Tests/Workspace/Modules/ModuleAcceptanceTests.cs`

**Interfaces:**
- Consumes: 全部新增模块契约、`IShellCommandRouter`、`IViewActivationHandler`、`WorkspaceViewRegistry`、`WorkspaceViewController`、`WorkspaceViewStateCodecRegistry`。
- Produces: 全部 20+ 视图由模块元数据驱动；`AppShell` 只通过 `ModuleRuntime.Views`/命令表/激活处理器/关闭策略工作；`LegacyCatalogModule` 与壳透传属性删除。

- [ ] **Step 1: 写失败验收测试**（`ModuleAcceptanceTests.cs`）

```csharp
[Fact]
public void FakeModule_RegisteredOnce_AppearsInCatalogMenuShortcutCodecCloseAndTasks()
{
    var module = new AcceptanceFakeModule(); // 含 1 视图、1 命令、1 codec、1 close policy、1 task
    var metadata = ShellModuleMetadataCatalog.Build(new IFeatureModule[] { module }, provider);
    var runtime = ShellModuleRuntime.Build(metadata, new[] { module.Bind(ctx) }, ctx);

    runtime.Views.All.Should().ContainSingle(v => v.ViewTypeId == "fake.view");
    runtime.Views.MenuGroups().SelectMany(g => g.Views).Should().Contain(v => v.ViewTypeId == "fake.view");
    runtime.Commands.Should().Contain(c => c.CommandId == "fake.run");
    runtime.ClosePolicies.Should().ContainKey("fake.view");
    metadata.MeasurementTasks.Should().ContainSingle(t => t.TaskId == "fake.task");
    // state codec 已投稿到 WorkspaceViewStateCodecRegistry（同一实例）
}
```

- [ ] **Step 2: 运行 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ModuleAcceptanceTests"`
Expected: 编译失败（`AcceptanceFakeModule` 需按新契约实现；在实现全部模块迁移前，此测试只验证契约能力，不依赖真实视图）。

- [ ] **Step 3: 逐模块迁移并删除旧路径**

- 每个视图从 `WorkspaceViewCatalog.Build` 移到对应 `FeatureModule` 元数据 + 绑定（工厂改用 `FeatureModuleBindingContext.Services` 解析 VM，不再用 `LegacyShell`）；写 `ModuleRuntime` 对应测试确保视图目录项数量、菜单分组与旧目录一致（`ShellModuleRuntime_BuildsSameCatalogAsLegacyBaseline`）。
- 删除 `OpenView` 的 `switch`；保留 `OpenView` 作为 `OpenViewCommand` 路由入口。
- 删除 `WorkspaceViewCatalog.Build(shell, traceFactory, aiVm)`、`LegacyCatalogModule`、`AppShellViewModel` 领域 VM 透传属性与 `AppShellViewModel` 构造中的对应领域 VM 字段；壳构造依赖收敛到壳级服务。
- 保持各视图既有布局/快捷键/关闭/工作流测试通过（使用 `dotnet test --filter` 逐个视图测试类验证）。

- [ ] **Step 4: GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ModuleAcceptanceTests|FullyQualifiedName~ModuleCompositionTests|FullyQualifiedName~EntryBaselineReconciliationTests|FullyQualifiedName~AppShellShortcutTests|FullyQualifiedName~AppShellShortcutLayoutTests|FullyQualifiedName~WorkspaceViewControllerTests"`
Expected: 全绿。

### Task 15: 抽出 AppShell 控制器并完成壳瘦身验收

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Controllers/DockLayoutController.cs`
- Create: `src/PeakCan.Host.App/Workspace/Controllers/ActivationController.cs`
- Create: `src/PeakCan.Host.App/Workspace/Controllers/ClosePolicyController.cs`（Task 7 已有，移动/完善）
- Create: `src/PeakCan.Host.App/Workspace/Controllers/TabStateBinder.cs`
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`（只留窗口事件转发/控件宿主初始化；移除 `ResolveClosePolicyCore`/`DomainStopForClose` 领域分支到控制器/模块）
- Modify: `src/PeakCan.Host.App/AppShell.Workspace.cs`
- Test Create: `tests/PeakCan.Host.App.Tests/Workspace/Controllers/ShellControllerTests.cs`

**Interfaces:**
- Consumes: `WorkspaceViewController`、`WorkspaceCoordinator`/`WorkspaceRestoreGate`、`IWorkspaceDockHost`、`ViewCloseContext`、启用中的模块 `ClosePolicies`/`ActivationHandlers`、`ShellCommandContext`。
- Produces: 四个控制器；`AppShell.xaml.cs` 不再包含按 viewTypeId 的领域 switch 与 `ResolveClosePolicyCore`/`DomainStopForClose`；`AppShellViewModel` 不再持有领域 VM 字段。

- [ ] **Step 1: 写失败结构验收测试**（`ShellControllerTests.cs`）

```csharp
[Fact]
public void AppShell_CodeBehind_HasNoViewTypeIdSwitch_AndNoDomainStopForClose()
{
    var root = new DirectoryInfo(AppContext.BaseDirectory);
    while (root is not null && !File.Exists(Path.Combine(root.FullName, "PeakCan.Host.slnx")))
        root = root.Parent;
    var code = File.ReadAllText(
        Path.Combine(root!.FullName, "src", "PeakCan.Host.App", "AppShell.xaml.cs"));
    code.Should().NotContain("DomainStopForClose");
    code.Should().NotContain("StopUdsDomainForClose");
    Regex.IsMatch(code, @"switch\s*\(\s*viewTypeId").Should().BeFalse();
}

[Fact]
public void AppShellViewModel_HasNoDomainVmPassthroughProperties()
{
    var vmType = typeof(AppShellViewModel);
    vmType.GetProperty("DbcViewModel").Should().BeNull();
    vmType.GetProperty("ReplayViewModel").Should().BeNull();
    vmType.GetProperty("TraceViewModel").Should().BeNull();
}

[Fact]
public void ActivationController_TracksFocusedViewInstanceId()
{
    // 通过激活上报验证 FocusedViewInstanceId 与 FocusedViewTypeId 同步更新；
    // 不依赖真实 WPF 控件的可测试接缝沿用现有 WorkspaceViewControllerTests stub host。
}
```

- [ ] **Step 2: 运行 RED**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShellControllerTests"`
Expected: 断言失败（目前 code-behind 仍含领域分支与透传属性）。

- [ ] **Step 3: 抽取控制器**

- `DockLayoutController`：移动 `RestoreLayout`/`TryRestoreDockLayout`/`SaveLayout`/`EnsureMainViewActivated`/`EnsureRightViewActivated` 及骨架锚点相关方法。
- `ActivationController`：移动 `OnActiveViewChanged`/`OnViewActivated`/`ActivateMainView`/`ActivateMainView` 相关激活上报；维护 `FocusedViewInstanceId`/`FocusedViewTypeId`/`ActivePageViewInstanceId` 事件源；向 `ShellCommandContext` 提供当前焦点。
- `ClosePolicyController`：以模块 `ClosePolicies` + `ViewCloseContext` 解析；领域停止移入模块/领域服务（UDS 停 5 项、Script `RequestStop`、Bench `OnWindowClosed`），确认/顺序不变。
- `TabStateBinder`：移动主/右 Tab 选中同步、显隐与脏标记桥。
- `AppShell.xaml.cs` 仅保留构造、事件转发、宿主初始化；`AppShell` 组合控制器并注入 `WorkspaceViewController`/`WorkspaceCoordinator`。
- 更新所有原有测试的实例化/接缝引用（使用现有 `AppShell` 测试夹具/`TestViewRegistry`，不改变行为断言）。

- [ ] **Step 4: GREEN**

Run: `dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~ShellControllerTests|FullyQualifiedName~AppShell|FullyQualifiedName~Workspace|FullyQualifiedName~EntryBaselineReconciliationTests|FullyQualifiedName~ModuleAcceptanceTests"`
Expected: 全绿。

---

## 验证汇总

- 每个 Task 完成时运行该 Task 列出的定向过滤器；每个 Phase 结束时运行该 Phase 汇总过滤器；**不跑全量测试**。
- 每次代码改完调用 `code-reviewer`；不 commit/push（用户规则）。
- 真实 WPF 手工验收项：窄/宽布局与 100/125/150% 缩放、动态关闭确认/取消、Script 编辑器快捷键转发、多实例 Trace 导出焦点、TraceViewer 按需创建/释放、工作区恢复中途取消、文件重载后旧证据失效提示。
