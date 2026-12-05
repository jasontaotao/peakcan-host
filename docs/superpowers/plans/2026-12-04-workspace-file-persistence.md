# 工作区文件持久化（9a 核心）Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 让 PeakCan.Host 支持版本化 `.pcworkspace.json` 工作区：schema v1 文档、原子保存/加载、浮动窗口组、旧布局一次性导入、dirty/三向退出、工作区命令、未知视图占位与同 schemaVersion 无损字段保留。

**Architecture:** 纯 C# 文档模型 + `WorkspaceStore` + `WorkspaceCoordinator`（不引用 WPF/AvalonDock，通过 `IWorkspaceShellAdapter` 驱动布局与视图生命周期）。WPF 壳只做接线、菜单、真实停靠宿主适配与最终 I/O 落点。旧 `layout.json`/`window-state.json` 仅作为一次性导入源，导入后 `LayoutStateStore` 整体停用。

**Tech Stack:** .NET 10、WPF、CommunityToolkit.Mvvm、Dirkster.AvalonDock 5.1.0、System.Text.Json.Nodes、xUnit + FluentAssertions + NSubstitute。

**Spec:** `docs/superpowers/specs/2026-12-03-workspace-file-design.md`（9a 草案 R13；执行前必须已获用户批准）

## Global Constraints

- 9a 不实现 9b：`resources[]`、`sessionBindings[]`、`sharedEvidence`、`timeCursor`、`linkGroups[]`、`followOptions` 只按顶层 JSON 类型校验并原样透传；不生成、不解释、不做资源存在性/指纹/唯一性校验、不重写 `resources[].path`。
- 只接受 `schemaVersion == 1`；`> 1` 返回 `NewerVersion`，不降级读取、不覆盖文件；`< 1`/缺失/非整数返回 `Corrupt`。
- 保存失败必须保留原文件、保持 dirty、返回结构化错误；禁止 `catch { }` 静默成功，禁止先提交身份再写盘。
- 保存/导入的临时文件必须与目标同目录同卷；失败删除本次 tmp；陈旧 tmp 清理失败只进 `Warnings`，不得把 `Ok` 置 false。
- 浮动几何按 DIP 保存；恢复按各显示器 `WorkArea` 夹取；真实 DPI 变化/显示器断开只列入 UIA 或人工验收，不冒充自动通过。
- `AppShell.OnClosing` 必须是最后一个取消决策点；保存成功后不得再有可取消分支；`Discard` 不写 workspace。
- 工作区特性启用后 `LayoutStateStore` 不再参与启动/保存；`WindowStateStore` 只继续写 `AppShell`，并过滤已迁移的 `MultiFrame`/`BenchPanel` 键。
- 不改变 22 个已注册视图 id 的统计（`EntryBaselineReconciliationTests` 的 `Command_Entries_Do_Not_Change_View_Catalog_Count`）。
- 9a **不新增快捷键**：工作区命令只进菜单，避开现有 Ctrl+N/Ctrl+S/Ctrl+Shift+S。
- 测试只跑定向过滤；不跑全量。commit/push 只在用户明确授权时执行（计划中的 commit 步骤默认等待授权）。
- 所有新生产代码注释：用户/业务语义用中文，技术 API/协议字段用英文。

## Review Focus

以下是 spec 没有逐条测试、但最可能伤到用户的五类输入/条件；每一条都已在对应任务里落测试：

1. **磁盘满/只读/目标被锁**：保存必须零部分写、原文件字节不变、dirty 保持，窗口不关闭 → Task 3 `Save_*`、Task 8 `SaveCore_*`。
2. **工作区文件被手改成未知节点/未知 lifecycle/保留区类型错误**：必须精确区分 `UnsupportedNode` 与 `Corrupt`，原文件不动 → Task 2 校验测试、Task 3 `Load_*`。
3. **多显示器断开/DPI 变化后浮动窗落在屏幕外**：必须夹回 WorkArea 或主屏并 warning；恢复失败不得覆盖原文件 → Task 4 几何测试、Task 12 浮动失败测试。
4. **关闭时嵌套 Close 或保存子阶段重入**：必须零提示、无悬挂 attempt，保存后仍能退出 → Task 11 全部 Closing 测试。
5. **旧 `layout.json` 损坏/版本不符**：不得覆盖、不得导入、不得用旧布局填充未命名空工作区 → Task 12 启动决策表测试、Task 13 真实壳启动测试。

---

## File Structure

新建（生产）：

```text
src/PeakCan.Host.App/Workspace/Layout/
  WorkspaceDocument.cs             记录、枚举、结果类型
  WorkspaceDocumentJson.cs         文档 <-> JsonObject（Raw 底座）
  WorkspaceDocumentValidator.cs    schema/结构/交叉引用校验与错误分类
  WorkspaceFileStore.cs            已存在，扩展类型化错误/tmp 锁/有界读取
  WorkspaceStore.cs                文档级 Load/Save/SaveAs
  WorkspaceDocumentMerger.cs       捕获结果合并进原始文档（未知字段关联）
  WorkspaceSession.cs              CurrentPath/IsDirty/Revision
  WorkspaceCoordinator.cs          单操作状态机、切换/保存/退出/重置
  WorkspaceViewStateCodec.cs       codec 接口与注册表
  WorkspaceRecentStore.cs          MRU（最多 10 条）
  WorkspacePaths.cs                默认路径/旧文件路径
  WorkspaceImportService.cs        启动发现/导入/仲裁/marker
  LegacyWorkspaceImporter.cs       旧 layout/window-state 纯映射
  WorkspaceFloatingGeometry.cs     DIP 夹取纯逻辑

src/PeakCan.Host.App/Workspace/Docking/
  DockNodeJson.cs                  公开的节点 JSON 解析/写出
  DockModel.cs                     扩展浮动窗口组
  WorkspaceViewController.cs       增加 workspace-only 占位路径

src/PeakCan.Host.App/Workspace/Wpf/
  AvalonDockLayoutSnapshot.cs      捕获 root + 浮动窗口组
  AvalonDockWorkspaceHost.cs       一次构建 root + 浮动骨架、refloat
  WpfWorkspaceScreenGeometry.cs    每显示器 WorkArea（DIP）

src/PeakCan.Host.App/Views/
  WorkspaceUnknownView.xaml(.cs)   灰化未知视图占位
src/PeakCan.Host.App/ViewModels/
  WorkspaceUnknownViewModel.cs
src/PeakCan.Host.App/ViewModels/AppShellViewModel/
  WorkspaceFlow.cs                 工作区命令、MRU 集合、事件

src/PeakCan.Host.App/AppShell.Workspace.cs   壳适配器 + 启动/退出接线
```

修改（生产）：

```text
src/PeakCan.Host.App/AppShell.xaml.cs       删除旧 RestoreLayout/SaveLayout 调用；OnClosing 改走协调器
src/PeakCan.Host.App/AppShell.xaml          文件菜单新增「工作区」
src/PeakCan.Host.App/Services/Ui/WindowStateStore.cs  增加 Remove(key)
src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs
                                            注册 WorkspaceStore/Coordinator/StartupService
src/PeakCan.Host.App/App.xaml.cs            增加 RunOnExitForTest 测试接缝
docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json
                                            新增 8 条 menu 入口，总数 88 -> 96
```

测试文件：

```text
tests/PeakCan.Host.App.Tests/Workspace/
  DockNodeJsonTests.cs
  WorkspaceDocumentTests.cs
  WorkspaceStoreTests.cs
  WorkspaceDocumentMergerTests.cs
  WorkspaceFloatingGeometryTests.cs
  WorkspaceViewControllerTests.cs        （追加 workspace-only 用例）
  WorkspaceCoordinatorTests.cs           （新建）
  WorkspaceImportTests.cs                （新建）
  WorkspaceDirtyExitTests.cs             （新建）
  WorkspaceCommandTests.cs               （新建）
  WorkspaceRecentTests.cs                （新建）
  WorkspaceUnknownViewTests.cs           （新建）
  WorkspaceFileOffscreenTests.cs         （新建，STA）
tests/PeakCan.Host.App.Tests/Workspace/AvalonDockLayoutSnapshotTests.cs
tests/PeakCan.Host.App.Tests/Workspace/AvalonDockHostApplyModelTests.cs
tests/PeakCan.Host.App.Tests/Workspace/DockModelTests.cs
tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs
tests/PeakCan.Host.App.Tests/Services/Ui/WindowStateStoreTests.cs
```

---

## Task 1: Workspace 文档模型与 JSON 序列化（Raw 底座）

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceDocument.cs`
- Create: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceDocumentJson.cs`
- Create: `src/PeakCan.Host.App/Workspace/Docking/DockNodeJson.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Docking/DockModel.cs`（改调 `DockNodeJson`，行为不变）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/DockNodeJsonTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDocumentTests.cs`

**Interfaces:**
- Produces:
  - `WorkspaceDocument(int SchemaVersion, string Name, string? CreatedWith, IReadOnlyList<WorkspaceViewEntry> Views, WorkspaceDockTree DockTree, WorkspaceLayoutPreferences? LayoutPreferences, JsonArray Resources, JsonArray SessionBindings, JsonNode? SharedEvidence, JsonNode? TimeCursor, JsonArray LinkGroups, JsonObject FollowOptions, JsonObject? RawEnvelope, string? OriginPath)`
  - `WorkspaceViewEntry(string TypeId, string InstanceId, string Lifecycle, JsonNode State, JsonNode? Raw)`
  - `WorkspaceDockTree(JsonObject? Root, string? ActiveViewInstanceId, IReadOnlyList<WorkspaceFloatingWindow> FloatingWindows, JsonNode? Raw)`
  - `WorkspaceFloatingWindow(double Left, double Top, double Width, double Height, JsonObject Layout, JsonNode? Raw)`
  - `WorkspaceLayoutPreferences(bool? CompactTables, JsonNode? Raw)`
  - `WorkspaceLifecycle.Visible = "visible"`、`WorkspaceLifecycle.Hidden = "hidden"`
  - `WorkspaceLoadError { Missing, Corrupt, TooLarge, NewerVersion, UnsupportedNode, InvalidPath, IoError, Permission }`
  - `WorkspaceSaveError { IoError, Permission, InvalidPath, Serialization, CaptureFailed }`
  - `WorkspaceLoadResult(WorkspaceDocument? Document, WorkspaceLoadError? Error, string? Message, IReadOnlyList<string> Warnings)`
  - `WorkspaceSaveResult(bool Ok, WorkspaceSaveError? Error, string? Message, IReadOnlyList<string> Warnings)`
  - `WorkspaceDocumentException : Exception { WorkspaceLoadError Error { get; } }`
  - `DockNodeJson.Parse(JsonObject node) -> DockNode`、`DockNodeJson.Write(DockNode node) -> JsonObject`
  - `WorkspaceDocumentJson.Parse(JsonObject envelope, string? originPath) -> WorkspaceDocument`
  - `WorkspaceDocumentJson.Write(WorkspaceDocument document) -> JsonObject`
- Consumes: `DockNode`/`DockLeaf`/`DockTabs`/`DockSplit`/`UnknownDockNode`。

- [ ] **Step 1: 写失败测试（节点 JSON）**

`DockNodeJsonTests.cs`：

```csharp
using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Docking;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class DockNodeJsonTests
{
    [Fact]
    public void Write_Then_Parse_RoundTrips_All_Known_Kinds()
    {
        var node = new DockSplit(
            DockOrientation.Horizontal, 0.6,
            new DockTabs(["trace", "dbc"], 1),
            new DockLeaf("replay"));

        var json = DockNodeJson.Write(node);
        var back = DockNodeJson.Parse(json);

        back.Should().BeEquivalentTo(node);
    }

    [Fact]
    public void Parse_Unknown_Kind_Returns_UnknownDockNode_With_Raw()
    {
        var raw = JsonNode.Parse("""{"kind":"future","payload":42}""")!.AsObject();

        var node = DockNodeJson.Parse(raw);

        var unknown = node.Should().BeOfType<UnknownDockNode>().Which;
        unknown.Raw["payload"]!.GetValue<int>().Should().Be(42,
            "未知节点必须保留原文，供上层判定 UnsupportedNode 或原样写回");
    }

    [Fact]
    public void Parse_Tabs_With_Out_Of_Range_ActiveIndex_Throws_InvalidData()
    {
        var raw = JsonNode.Parse("""{"kind":"tabs","viewInstanceIds":["a"],"activeIndex":1}""")!.AsObject();

        var act = () => DockNodeJson.Parse(raw);

        act.Should().Throw<InvalidDataException>().WithMessage("*activeIndex*");
    }

    [Fact]
    public void Parse_Split_With_Invalid_Ratio_Throws_InvalidData()
    {
        var raw = JsonNode.Parse("""
        {"kind":"split","orientation":"Horizontal","ratio":1.5,
         "first":{"kind":"leaf","viewInstanceId":"a"},
         "second":{"kind":"leaf","viewInstanceId":"b"}}
        """)!.AsObject();

        var act = () => DockNodeJson.Parse(raw);

        act.Should().Throw<InvalidDataException>().WithMessage("*ratio*");
    }
}
```

- [ ] **Step 2: 写失败测试（文档往返）**

`WorkspaceDocumentTests.cs`（本任务只放纯往返，交叉校验放 Task 2）：

```csharp
using System.Text.Json.Nodes;
using FluentAssertions;
using PeakCan.Host.App.Workspace.Layout;
using Xunit;

namespace PeakCan.Host.App.Tests.Workspace;

public sealed class WorkspaceDocumentTests
{
    private const string Minimal = """
    {
      "format": "peakcan-workspace",
      "schemaVersion": 1,
      "name": "诊断复核",
      "createdWith": "PeakCan.Host/3.x",
      "views": [
        { "type": "trace", "instance": "trace#2", "lifecycle": "visible", "state": {"zoom": 1.25}, "futureViewField": "keep" }
      ],
      "dockTree": {
        "root": { "kind": "leaf", "viewInstanceId": "trace#2", "futureNodeField": true },
        "activeViewInstanceId": "trace#2",
        "floatingWindows": [
          {
            "left": 137.5, "top": 83.25, "width": 913.5, "height": 557.25,
            "layout": { "kind": "tabs", "viewInstanceIds": ["traceviewer"], "activeIndex": 0 },
            "futureWindowField": 7
          }
        ],
        "futureTreeField": "keep"
      },
      "layoutPreferences": { "compactTables": true, "futurePref": "keep" },
      "resources": [{ "path": "a.dbc" }],
      "sessionBindings": [],
      "sharedEvidence": null,
      "timeCursor": null,
      "linkGroups": [],
      "followOptions": { "futureFollow": 1 },
      "futureTopLevel": { "nested": [1, 2] }
    }
    """;

    [Fact]
    public void SchemaV1_RoundTrip_Preserves_All_Known_And_Unknown_Fields()
    {
        var document = WorkspaceDocumentJson.Parse(JsonNode.Parse(Minimal)!.AsObject(), originPath: null);

        var written = WorkspaceDocumentJson.Write(document);
        var again = WorkspaceDocumentJson.Parse(written, originPath: null);

        // 深度结构相等：未知字段必须写回各自层级，不能漂移到顶层或嵌套 raw。
        JsonNode.DeepEquals(written, WorkspaceDocumentJson.Write(again)).Should().BeTrue();
        again.Views.Should().ContainSingle().Which.State["zoom"]!.GetValue<double>().Should().Be(1.25);
        again.DockTree.ActiveViewInstanceId.Should().Be("trace#2");
        again.DockTree.FloatingWindows.Should().ContainSingle()
            .Which.Left.Should().Be(137.5);
        again.LayoutPreferences!.CompactTables.Should().BeTrue();
        again.Resources.Should().ContainSingle();
        again.FollowOptions["futureFollow"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public void ActiveViewInstance_RoundTrips()
    {
        var document = WorkspaceDocumentJson.Parse(JsonNode.Parse(Minimal)!.AsObject(), null);
        var again = WorkspaceDocumentJson.Parse(WorkspaceDocumentJson.Write(document), null);

        again.DockTree.ActiveViewInstanceId.Should().Be("trace#2");
    }

    [Fact]
    public void Unknown_View_Raw_Preserved()
    {
        var json = JsonNode.Parse("""
        {
          "format":"peakcan-workspace","schemaVersion":1,
          "views":[{"type":"vendor.future","instance":"vendor.future",
            "lifecycle":"visible","state":{"futureState":1},"futureViewField":"keep"}],
          "dockTree":{"root":{"kind":"leaf","viewInstanceId":"vendor.future"},"floatingWindows":[]}
        }
        """)!.AsObject();

        var document = WorkspaceDocumentJson.Parse(json, null);
        var written = WorkspaceDocumentJson.Write(document);

        written["views"]![0]!["futureViewField"]!.GetValue<string>().Should().Be("keep");
        written["views"]![0]!["state"]!["futureState"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public void Missing_Reserved_Sections_Normalize_To_Empty_But_Are_Written_Back()
    {
        var json = JsonNode.Parse("""
        {
          "format": "peakcan-workspace",
          "schemaVersion": 1,
          "views": [],
          "dockTree": { "root": null, "floatingWindows": [] }
        }
        """)!.AsObject();

        var document = WorkspaceDocumentJson.Parse(json, null);
        var written = WorkspaceDocumentJson.Write(document);

        document.Resources.Should().BeEmpty();
        document.FollowOptions.Should().BeEmpty();
        written["resources"].Should().BeEquivalentTo(new JsonArray());
        written["followOptions"].Should().BeEquivalentTo(new JsonObject());
        written["sharedEvidence"].Should().BeNull();
    }

    [Fact]
    public void Empty_Workspace_Is_Valid()
    {
        var json = JsonNode.Parse("""
        {
          "format": "peakcan-workspace",
          "schemaVersion": 1,
          "views": [],
          "dockTree": { "root": null, "floatingWindows": [] }
        }
        """)!.AsObject();

        var document = WorkspaceDocumentJson.Parse(json, null);

        document.Views.Should().BeEmpty();
        document.DockTree.Root.Should().BeNull();
        document.DockTree.FloatingWindows.Should().BeEmpty();
    }
}
```

- [ ] **Step 3: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DockNodeJsonTests|FullyQualifiedName~WorkspaceDocumentTests"`

Expected: FAIL（`DockNodeJson`/`WorkspaceDocumentJson` 不存在）。

- [ ] **Step 4: 实现记录与异常**

`WorkspaceDocument.cs`：

```csharp
using System.Text.Json.Nodes;

namespace PeakCan.Host.App.Workspace.Layout;

public static class WorkspaceLifecycle
{
    public const string Visible = "visible";
    public const string Hidden = "hidden";
}

public sealed record WorkspaceDocument(
    int SchemaVersion,
    string Name,
    string? CreatedWith,
    IReadOnlyList<WorkspaceViewEntry> Views,
    WorkspaceDockTree DockTree,
    WorkspaceLayoutPreferences? LayoutPreferences,
    JsonArray Resources,
    JsonArray SessionBindings,
    JsonNode? SharedEvidence,
    JsonNode? TimeCursor,
    JsonArray LinkGroups,
    JsonObject FollowOptions,
    JsonObject? RawEnvelope,
    string? OriginPath);

public sealed record WorkspaceViewEntry(
    string TypeId, string InstanceId, string Lifecycle, JsonNode State, JsonNode? Raw);

public sealed record WorkspaceDockTree(
    JsonObject? Root,
    string? ActiveViewInstanceId,
    IReadOnlyList<WorkspaceFloatingWindow> FloatingWindows,
    JsonNode? Raw);

public sealed record WorkspaceFloatingWindow(
    double Left, double Top, double Width, double Height, JsonObject Layout, JsonNode? Raw);

public sealed record WorkspaceLayoutPreferences(bool? CompactTables, JsonNode? Raw);

public enum WorkspaceLoadError
{ Missing, Corrupt, TooLarge, NewerVersion, UnsupportedNode, InvalidPath, IoError, Permission }

public enum WorkspaceSaveError
{ IoError, Permission, InvalidPath, Serialization, CaptureFailed }

public sealed record WorkspaceLoadResult(
    WorkspaceDocument? Document, WorkspaceLoadError? Error, string? Message,
    IReadOnlyList<string> Warnings);

public sealed record WorkspaceSaveResult(
    bool Ok, WorkspaceSaveError? Error, string? Message, IReadOnlyList<string> Warnings);

public sealed class WorkspaceDocumentException : Exception
{
    public WorkspaceDocumentException(WorkspaceLoadError error, string message) : base(message)
        => Error = error;

    public WorkspaceLoadError Error { get; }
}
```

- [ ] **Step 5: 实现 `DockNodeJson` 并从 `DockModel` 迁出私有解析**

`DockNodeJson.cs` 用与当前 `DockModel.FromJson/ToJson` 相同的规则，但补两条结构校验：

```csharp
public static DockNode Parse(JsonObject obj)
{
    var kind = obj["kind"] is { } kindNode ? Read<string>(kindNode, "kind") : null;
    return kind switch
    {
        "leaf" => new DockLeaf(ReadRequired<string>(obj, "viewInstanceId")) { RawJson = obj },
        "split" => ParseSplit(obj),
        "tabs" => ParseTabs(obj),
        _ => new UnknownDockNode(obj),
    };
}
```

- `kind` 缺失或不是字符串 → `InvalidDataException`（结构损坏，归 `Corrupt`）；只有**未知字符串 kind** 才返回 `UnknownDockNode`（归 `UnsupportedNode`）。不得把缺 `kind` 当成未知节点。
- `ParseSplit`：`orientation` 只接受 `Horizontal|Vertical`；`ratio` 必须是有限数且 `0 < ratio < 1`；`first`/`second` 必须是对象。
- `ParseTabs`：`viewInstanceIds` 非空数组且每项非空；`activeIndex` 在 `[0, count)`。
- `Write`：直接搬 `DockModel.ToJson` 的 switch；`UnknownDockNode` 返回 `Raw.DeepClone()`。
- `DockModel.FromJson` 改为调用 `DockNodeJson.Parse`；`ToJson` 改为 `DockNodeJson.Write`。行为不变，`DockModelTests` 必须保持绿。

- [ ] **Step 6: 实现 `WorkspaceDocumentJson`**

关键规则（全部手写 `JsonNode`，不用 `JsonSerializer` 多态）：

```csharp
public static WorkspaceDocument Parse(JsonObject envelope, string? originPath)
{
    if (envelope["format"]?.GetValue<string>() != "peakcan-workspace")
        throw new WorkspaceDocumentException(WorkspaceLoadError.Corrupt, "format 必须是 peakcan-workspace");
    var version = ReadInt(envelope, "schemaVersion");
    if (version > 1)
        throw new WorkspaceDocumentException(WorkspaceLoadError.NewerVersion, $"schemaVersion {version} 高于当前支持版本 1");
    if (version < 1)
        throw new WorkspaceDocumentException(WorkspaceLoadError.Corrupt, "schemaVersion 必须 >= 1");

    var views = ParseViews(envelope);
    var dockTree = ParseDockTree(envelope);
    var preferences = ParsePreferences(envelope);
    var resources = ReadArrayOrEmpty(envelope, "resources");
    var sessionBindings = ReadArrayOrEmpty(envelope, "sessionBindings");
    var sharedEvidence = ReadObjectOrNull(envelope, "sharedEvidence");
    var timeCursor = ReadObjectOrNull(envelope, "timeCursor");
    var linkGroups = ReadArrayOrEmpty(envelope, "linkGroups");
    var followOptions = ReadObjectOrEmpty(envelope, "followOptions");

    return new WorkspaceDocument(version, ReadOptionalString(envelope, "name") ?? "",
        ReadOptionalString(envelope, "createdWith"), views, dockTree, preferences,
        resources, sessionBindings, sharedEvidence, timeCursor, linkGroups, followOptions,
        envelope, originPath);
}
```

- `ParseViews`：`views` 必须是数组；每项对象；`type`/`instance`/`lifecycle` 必填字符串；`lifecycle` 只允许 `visible|hidden`（否则 `Corrupt`）；`state` 缺失写 `new JsonObject()`，存在必须是任意 JSON（保存原始引用）；`Raw` = 原条目对象。
- `ParseDockTree`：必须是对象；`root` 为 null 或对象；`activeViewInstanceId` 为 null 或字符串；`floatingWindows` 必须是数组（缺失 = 空）；每项几何四个 `double` + `layout` 对象；`Raw` = 原对象。
- `ParsePreferences`：缺失 → null；存在必须是对象；`compactTables` 缺失 → null，存在必须 bool。
- `Write`：以 `RawEnvelope` 深拷贝为底（null 则新建），覆盖 `format/schemaVersion/name/createdWith`（`createdWith` 为 null 时省略键）、`views`、`dockTree`、`layoutPreferences`（null 时省略键）、六个保留区键；**不得写 `raw` 属性**。
- `Write` 的 `views[]`：以 `entry.Raw` 深拷贝为底，覆盖 `type/instance/lifecycle/state`。
- **JsonNode 父级规则**：`entry.State`、六个保留区、`RawEnvelope` 在 `Parse` 后仍挂在原文档上；`Write` 每次把它们 `DeepClone()` 后再挂进新对象，禁止直接复用同一节点（会抛 “node already has a parent”）。六个保留区数组的元素也逐个 `DeepClone()`。
- `Write` 的 `dockTree`：以 `DockTree.Raw` 为底，覆盖 `root`（`DockNodeJson.Parse(...)` 后 `Write`，null 写 null）、`activeViewInstanceId`、`floatingWindows`。
- `Write` 的浮动窗口：以 `window.Raw` 为底，覆盖四个几何 + `layout`（`DockNodeJson.Parse(window.Layout)` 后 `Write`）。

- [ ] **Step 7: 运行测试，确认通过**

Run 同 Step 3。
Expected: PASS。

- [ ] **Step 8: 跑既有 DockModel 定向回归**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DockModelTests|FullyQualifiedName~AvalonDockLayoutSnapshotTests"`

Expected: PASS（`DockNodeJson` 迁出不得改变既有行为）。

- [ ] **Step 9: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Docking/DockNodeJson.cs \
        src/PeakCan.Host.App/Workspace/Docking/DockModel.cs \
        src/PeakCan.Host.App/Workspace/Layout/WorkspaceDocument.cs \
        src/PeakCan.Host.App/Workspace/Layout/WorkspaceDocumentJson.cs \
        tests/PeakCan.Host.App.Tests/Workspace/DockNodeJsonTests.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDocumentTests.cs
git commit -m "feat(workspace): add schema v1 document model and raw-preserving json codec"
```

---

## Task 2: `WorkspaceDocumentValidator` 与错误分类

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceDocumentValidator.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceDocument.cs`（补 `WorkspaceValidationResult`）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDocumentTests.cs`（追加校验用例）

**Interfaces:**
- Produces:
  - `WorkspaceValidationResult(WorkspaceDocument? Document, WorkspaceLoadError? Error, string? Message, IReadOnlyList<string> Warnings)`
  - `WorkspaceDocumentValidator.Validate(string json, string? originPath, WorkspaceViewRegistry? registry = null) -> WorkspaceValidationResult`
- Consumes: `WorkspaceDocumentJson.Parse`、`DockNodeJson.Parse`、`DockModel` 的树遍历规则。

- [ ] **Step 1: 写失败测试**

在 `WorkspaceDocumentTests.cs` 追加一个 `Validate` 帮助器与下表用例：

```csharp
private static WorkspaceValidationResult Validate(string json, WorkspaceViewRegistry? registry = null)
    => WorkspaceDocumentValidator.Validate(json, originPath: null, registry);

[Theory]
[InlineData("""{"format":"peakcan-workspace","schemaVersion":2,"views":[],"dockTree":{"root":null,"floatingWindows":[]}}""",
    WorkspaceLoadError.NewerVersion)]
[InlineData("""{"format":"peakcan-workspace","schemaVersion":0,"views":[],"dockTree":{"root":null,"floatingWindows":[]}}""",
    WorkspaceLoadError.Corrupt)]
[InlineData("""{"format":"peakcan-workspace","schemaVersion":1,"views":[],"dockTree":{"root":null,"floatingWindows":[]},"resources":{}}""",
    WorkspaceLoadError.Corrupt)]
[InlineData("""{"format":"peakcan-workspace","schemaVersion":1,"views":[],"dockTree":{"root":null,"floatingWindows":[]},"followOptions":[]}""",
    WorkspaceLoadError.Corrupt)]
public void Load_Rejects_Version_Or_Reserved_Shapes(string json, WorkspaceLoadError expected)
{
    Validate(json).Error.Should().Be(expected);
}

[Fact]
public void Load_ReservedSection_WrongShape_Is_Corrupt()
{
    var json = """
    {
      "format":"peakcan-workspace","schemaVersion":1,"views":[],
      "dockTree":{"root":null,"floatingWindows":[]},
      "sharedEvidence":[] 
    }
    """;

    Validate(json).Error.Should().Be(WorkspaceLoadError.Corrupt);
}

[Fact]
public void Load_Unknown_Dock_Node_Is_Unsupported()
{
    var json = """
    {
      "format":"peakcan-workspace","schemaVersion":1,
      "views":[],
      "dockTree":{"root":{"kind":"futureNode","payload":1},"floatingWindows":[]}
    }
    """;

    var result = Validate(json);

    result.Error.Should().Be(WorkspaceLoadError.UnsupportedNode);
    result.Document.Should().BeNull("未知节点必须拒绝整个工作区，不能声称可恢复");
}

[Fact]
public void Load_Malformed_Dock_Node_Is_Corrupt()
{
    var json = """
    {
      "format":"peakcan-workspace","schemaVersion":1,
      "views":[],
      "dockTree":{"root":{"kind":"tabs","viewInstanceIds":["a"],"activeIndex":3},"floatingWindows":[]}
    }
    """;

    Validate(json).Error.Should().Be(WorkspaceLoadError.Corrupt);
}

[Fact]
public void Load_Unknown_Lifecycle_Is_Corrupt()
{
    var json = """
    {
      "format":"peakcan-workspace","schemaVersion":1,
      "views":[{"type":"trace","instance":"trace","lifecycle":"collapsed","state":{}}],
      "dockTree":{"root":{"kind":"leaf","viewInstanceId":"trace"},"floatingWindows":[]}
    }
    """;

    Validate(json).Error.Should().Be(WorkspaceLoadError.Corrupt);
}

[Fact]
public void Visible_Appears_Exactly_Once()
{
    var missingVisible = """
    {
      "format":"peakcan-workspace","schemaVersion":1,
      "views":[{"type":"trace","instance":"trace","lifecycle":"visible","state":{}}],
      "dockTree":{"root":null,"floatingWindows":[]}
    }
    """;
    Validate(missingVisible).Error.Should().Be(WorkspaceLoadError.Corrupt);
}

[Fact]
public void Hidden_Not_In_Tree()
{
    var hiddenInTree = """
    {
      "format":"peakcan-workspace","schemaVersion":1,
      "views":[{"type":"trace","instance":"trace","lifecycle":"hidden","state":{}}],
      "dockTree":{"root":{"kind":"leaf","viewInstanceId":"trace"},"floatingWindows":[]}
    }
    """;
    Validate(hiddenInTree).Error.Should().Be(WorkspaceLoadError.Corrupt);
}

[Fact]
public void Duplicate_ViewInstance_Is_Corrupt()
{
    var json = """
    {
      "format":"peakcan-workspace","schemaVersion":1,
      "views":[
        {"type":"trace","instance":"trace#1","lifecycle":"visible","state":{}},
        {"type":"trace","instance":"trace#1","lifecycle":"visible","state":{}}
      ],
      "dockTree":{"root":{"kind":"leaf","viewInstanceId":"trace#1"},"floatingWindows":[]}
    }
    """;

    Validate(json).Error.Should().Be(WorkspaceLoadError.Corrupt);
}

[Fact]
public void Invalid_ActiveViewInstance_Falls_Back_With_Warning()
{
    var json = """
    {
      "format":"peakcan-workspace","schemaVersion":1,
      "views":[{"type":"trace","instance":"trace","lifecycle":"visible","state":{}}],
      "dockTree":{
        "root":{"kind":"leaf","viewInstanceId":"trace"},
        "activeViewInstanceId":"missing",
        "floatingWindows":[]
      }
    }
    """;

    var result = Validate(json);

    result.Error.Should().BeNull();
    result.Document!.DockTree.ActiveViewInstanceId.Should().BeNull();
    result.Warnings.Should().Contain("ActiveViewInstanceMissing");
}

[Fact]
public void SingleInstanceId_Equals_Type()
{
    var registry = new WorkspaceViewRegistry();
    registry.Register(new ViewDescriptor(
        "dbc", "DBC", "main", ViewCapability.ReadOnly,
        ViewInstancePolicy.Single, DefaultPlacement.Docked, _ => throw new NotSupportedException()));

    var json = """
    {
      "format":"peakcan-workspace","schemaVersion":1,
      "views":[{"type":"dbc","instance":"dbc#2","lifecycle":"visible","state":{}}],
      "dockTree":{"root":{"kind":"leaf","viewInstanceId":"dbc#2"},"floatingWindows":[]}
    }
    """;

    WorkspaceDocumentValidator.Validate(json, null, registry).Error
        .Should().Be(WorkspaceLoadError.Corrupt);
}
```

- [ ] **Step 2: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceDocumentTests"`

Expected: FAIL（`WorkspaceDocumentValidator` 不存在）。

- [ ] **Step 3: 实现校验器**

`WorkspaceDocumentValidator.cs`：

```csharp
public static WorkspaceValidationResult Validate(
    string json, string? originPath, WorkspaceViewRegistry? registry = null)
{
    JsonObject envelope;
    try
    {
        envelope = JsonNode.Parse(json) as JsonObject
            ?? throw new WorkspaceDocumentException(WorkspaceLoadError.Corrupt, "工作区根节点必须是对象");
    }
    catch (WorkspaceDocumentException ex)
    {
        return Error(ex.Error, ex.Message);
    }
    catch (Exception ex) when (ex is JsonException or InvalidOperationException
        or FormatException or ArgumentException)
    {
        return Error(WorkspaceLoadError.Corrupt, $"JSON 解析失败：{ex.Message}");
    }

    WorkspaceDocument document;
    try
    {
        document = WorkspaceDocumentJson.Parse(envelope, originPath);
    }
    catch (WorkspaceDocumentException ex)
    {
        return Error(ex.Error, ex.Message);
    }
    catch (Exception ex) when (ex is InvalidOperationException or FormatException
        or InvalidDataException or ArgumentException or JsonException)
    {
        // Parse 内的读取错误（format 非字符串、schemaVersion 非整数、坏 dock 节点）
        // 统一归 Corrupt，不得逃逸到启动路径。
        return Error(WorkspaceLoadError.Corrupt, ex.Message);
    }

    var warnings = new List<string>();
    var ids = ValidateViews(document, registry, warnings);
    if (ids.Error is { } viewError) return Error(viewError, ids.Message!);

    var treeError = ValidateDockTree(document, ids.ById, warnings);
    if (treeError is { } dockError) return Error(dockError, "停靠树结构损坏");

    return new WorkspaceValidationResult(document, null, null, warnings);
}
```

`ValidateViews` 规则：

- `views[].instance` 全局唯一；重复 → `Corrupt`。
- `type` 非空；`instance` 非空。
- 若 `registry` 提供且 `registry.TryGet(type)` 存在、`InstancePolicy == Single`，则 `instance` 必须等于 `type`，否则 `Corrupt`。
- 返回 `Dictionary<string, WorkspaceViewEntry>` 与按 id 的条目。

`ValidateDockTree` 规则：

- 解析 `root`（null 允许）与每个 `floatingWindows[].layout` 为 `DockNode`；解析异常 → `Corrupt`；出现 `UnknownDockNode`（含嵌套）→ `UnsupportedNode`。
- 递归收集树内 id（`DockLeaf`/`DockTabs`）。重复 id（root + 所有浮动窗口内）→ `Corrupt`。
- 每个树内 id 必须存在于 `views`；每个 `visible` 条目出现次数恰好 1；每个 `hidden` 条目出现次数 0。
- `activeViewInstanceId`：非 null 且（不在 `views` 或 lifecycle != visible）→ 置 null + `Warnings.Add("ActiveViewInstanceMissing")`。注意：必须在 `document with { DockTree = ... }` 上写回，不能只改局部变量。

- [ ] **Step 4: 运行测试，确认通过**

Run 同 Step 2。Expected: PASS。

- [ ] **Step 5: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceDocumentValidator.cs \
        src/PeakCan.Host.App/Workspace/Layout/WorkspaceDocument.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDocumentTests.cs
git commit -m "feat(workspace): validate schema v1 structure and classify load errors"
```

---

## Task 3: `WorkspaceFileStore` 类型化错误 + `WorkspaceStore`

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceFileStore.cs`
- Create: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceStore.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStoreTests.cs`

**Interfaces:**
- Produces:
  - `WorkspaceFileError { Missing, AlreadyExists, InvalidPath, TooLarge, Corrupt, IoError, Permission }`
  - `SaveResult(bool Ok, string? Error, WorkspaceFileError? Kind = null) { IReadOnlyList<string> Warnings { get; init; } }`
  - `LoadResult(string? Json, string? Error, WorkspaceFileError? Kind = null)`
  - `IWorkspaceFileSystem`（生产 `PhysicalWorkspaceFileSystem`）
  - `WorkspaceStore(WorkspaceFileStore files, WorkspaceViewRegistry? registry = null)`
  - `WorkspaceStore.Registry { get; set; }`（组合根在视图目录建好后回填；生产校验单实例 `instance == type` 不能跳过）
  - `WorkspaceStore.Load(string path) -> WorkspaceLoadResult`
  - `WorkspaceStore.Save(WorkspaceDocument document, string path) -> WorkspaceSaveResult`
  - `WorkspaceStore.SaveAs(WorkspaceDocument document, string oldPath, string newPath) -> WorkspaceSaveAsResult`
  - `WorkspaceSaveAsResult(bool Ok, WorkspaceSaveError? Error, string? Message, IReadOnlyList<string> Warnings, WorkspaceDocument? Document)`
- Consumes: Task 1/2 的 `WorkspaceDocumentJson`、`WorkspaceDocumentValidator`。

- [ ] **Step 1: 写失败测试（文件级）**

`WorkspaceStoreTests.cs` 先放文件级用例：

```csharp
[Fact]
public void Save_Partial_Write_Failure_Preserves_Original()
{
    var dir = Directory.CreateTempSubdirectory();
    var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
    var original = new byte[] { 0x7B, 0x22, 0x61, 0x22, 0x3A, 0x31, 0x7D };
    File.WriteAllBytes(path, original);

    using var lockStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
    var result = new WorkspaceStore(new WorkspaceFileStore()).Save(MinimalDocument(), path);

    result.Ok.Should().BeFalse();
    result.Error.Should().Be(WorkspaceSaveError.IoError);
    lockStream.Dispose();
    File.ReadAllBytes(path).Should().Equal(original);
}

[Fact]
public void Load_Bounded_Read_After_Growth_Is_TooLarge()
{
    var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".pcworkspace.json");
    File.WriteAllText(path, "{}");
    var fs = new GrowingFileSystem(path, WorkspaceFileStore.MaxLoadFileBytes + 1024);
    var store = new WorkspaceStore(new WorkspaceFileStore(fs));

    var result = store.Load(path);

    result.Error.Should().Be(WorkspaceLoadError.TooLarge);
    result.Document.Should().BeNull("超限读取不得返回部分数据");
}

[Fact]
public void Load_InvalidPath_Is_InvalidPath_Not_Corrupt()
{
    var store = new WorkspaceStore(new WorkspaceFileStore());
    store.Load("").Error.Should().Be(WorkspaceLoadError.InvalidPath);
    store.Load(Path.GetTempPath()).Error.Should().Be(WorkspaceLoadError.InvalidPath);
    store.Load("C:\\bad<>|path.json").Error.Should().Be(WorkspaceLoadError.InvalidPath);
}

[Fact]
public void Load_Bom_Accepted_And_Save_Writes_No_Bom()
{
    var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".pcworkspace.json");
    File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(MinimalJson)]);

    var store = new WorkspaceStore(new WorkspaceFileStore());
    var loaded = store.Load(path);
    loaded.Document.Should().NotBeNull();

    var saved = store.Save(loaded.Document!, path);
    saved.Ok.Should().BeTrue();
    File.ReadAllBytes(path)[0].Should().NotBe(0xEF, "保存必须写无 BOM UTF-8");
}

[Fact]
public void Save_Stale_Tmp_Cleanup_Warning()
{
    var dir = Directory.CreateTempSubdirectory();
    var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
    var stale = path + ".deadbeef.tmp";
    File.WriteAllText(stale, "old");
    var fs = new LockedStaleTmpFileSystem(stale); // EnumerateFiles 命中，Delete 抛 IOException
    var store = new WorkspaceStore(new WorkspaceFileStore(fs));

    var result = store.Save(MinimalDocument(), path);

    result.Ok.Should().BeTrue();
    result.Warnings.Should().Contain(w => w.Contains("stale tmp", StringComparison.OrdinalIgnoreCase));
}

[Fact]
public void Stale_Tmp_Cleanup_Does_Not_Delete_Active_Tmp()
{
    var dir = Directory.CreateTempSubdirectory();
    var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
    var active = path + ".active.tmp";
    var bytes = new byte[] { 1, 2, 3 };
    File.WriteAllBytes(active, bytes);
    using var hold = new FileStream(active, FileMode.Open, FileAccess.Read, FileShare.None);

    var result = new WorkspaceStore(new WorkspaceFileStore()).Save(MinimalDocument(), path);

    result.Ok.Should().BeTrue("被其它进程锁定的 tmp 只能跳过，不能阻塞保存");
    hold.Dispose();
    File.ReadAllBytes(active).Should().Equal(bytes);
}
```

- [ ] **Step 2: 写失败测试（文档级）**

```csharp
[Fact]
public void Load_NewerVersion_Rejected()
{
    var path = WriteTemp("""{"format":"peakcan-workspace","schemaVersion":2,"views":[],"dockTree":{"root":null,"floatingWindows":[]}}""");
    var result = new WorkspaceStore(new WorkspaceFileStore()).Load(path);
    result.Error.Should().Be(WorkspaceLoadError.NewerVersion);
}

[Fact]
public void RoundTrip_Two_Saves_Preserves_Unknown_And_Reserved_Content()
{
    var path = WriteTemp("""
    {
      "format":"peakcan-workspace","schemaVersion":1,"name":"n",
      "views":[{"type":"trace","instance":"trace","lifecycle":"visible","state":{},"futureView":1}],
      "dockTree":{"root":{"kind":"leaf","viewInstanceId":"trace","futureNode":1},
        "activeViewInstanceId":"trace","floatingWindows":[],"futureTree":2},
      "layoutPreferences":{"compactTables":false,"futurePref":3},
      "resources":[{"path":"a.dbc"},{"path":"b.dbc"}],"sessionBindings":[],
      "sharedEvidence":null,"timeCursor":null,"linkGroups":[],
      "followOptions":{"futureFollow":4},"futureTop":5
    }
    """);
    var store = new WorkspaceStore(new WorkspaceFileStore());

    var first = store.Load(path).Document!;
    store.Save(first, path).Ok.Should().BeTrue();
    var second = store.Load(path).Document!;
    store.Save(second, path).Ok.Should().BeTrue();
    var third = store.Load(path).Document!;

    var json = WorkspaceDocumentJson.Write(third);
    json["futureTop"]!.GetValue<int>().Should().Be(5);
    json["dockTree"]!["futureTree"]!.GetValue<int>().Should().Be(2);
    json["dockTree"]!["root"]!["futureNode"]!.GetValue<int>().Should().Be(1);
    json["views"]![0]!["futureView"]!.GetValue<int>().Should().Be(1);
    json["layoutPreferences"]!["futurePref"]!.GetValue<int>().Should().Be(3);
    json["followOptions"]!["futureFollow"]!.GetValue<int>().Should().Be(4);
    json["resources"]!.AsArray().Select(x => x!["path"]!.GetValue<string>())
        .Should().Equal("a.dbc", "b.dbc", "保留区数组顺序不得变化");
}

[Fact]
public void Load_Unknown_Dock_Node_Is_Unsupported()
{
    var path = WriteTemp("""
    {"format":"peakcan-workspace","schemaVersion":1,"views":[],
     "dockTree":{"root":{"kind":"futureNode","payload":1},"floatingWindows":[]}}
    """);
    var bytes = File.ReadAllBytes(path);

    var result = new WorkspaceStore(new WorkspaceFileStore()).Load(path);

    result.Error.Should().Be(WorkspaceLoadError.UnsupportedNode);
    File.ReadAllBytes(path).Should().Equal(bytes, "UnsupportedNode 只表示拒绝加载，不得修改原文件");
}

[Fact]
public void Load_Malformed_Dock_Node_Is_Corrupt()
{
    var path = WriteTemp("""
    {"format":"peakcan-workspace","schemaVersion":1,"views":[],
     "dockTree":{"root":{"kind":"tabs","viewInstanceIds":["a"],"activeIndex":3},"floatingWindows":[]}}
    """);

    new WorkspaceStore(new WorkspaceFileStore()).Load(path).Error
        .Should().Be(WorkspaceLoadError.Corrupt);
}

[Fact]
public void Save_Serialization_Failure_Zero_Writes()
{
    var dir = Directory.CreateTempSubdirectory();
    var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
    var original = Encoding.UTF8.GetBytes("""{"keep":true}""");
    File.WriteAllBytes(path, original);
    var broken = MinimalDocument() with { Name = null! }; // 序列化显式拒绝 null name

    var result = new WorkspaceStore(new WorkspaceFileStore()).Save(broken, path);

    result.Ok.Should().BeFalse();
    result.Error.Should().Be(WorkspaceSaveError.Serialization);
    File.ReadAllBytes(path).Should().Equal(original);
}

[Fact]
public void SaveAs_Failure_Preserves_Original_File()
{
    var dir = Directory.CreateTempSubdirectory();
    var oldPath = Path.Combine(dir.FullName, "old.pcworkspace.json");
    var newPath = Path.Combine(dir.FullName, "new.pcworkspace.json");
    var oldBytes = Encoding.UTF8.GetBytes("""{"old":1}""");
    File.WriteAllBytes(oldPath, oldBytes);
    Directory.CreateDirectory(newPath); // 新路径被目录占用，替换必失败

    var document = MinimalDocument() with { OriginPath = oldPath };
    var result = new WorkspaceStore(new WorkspaceFileStore())
        .SaveAs(document, oldPath, newPath);

    result.Ok.Should().BeFalse();
    result.Document.Should().BeNull();
    File.ReadAllBytes(oldPath).Should().Equal(oldBytes);
}

[Fact]
public void SaveAs_NonEmpty_ReservedResources_Returns_Warning_And_Copies_Otherwise()
{
    var dir = Directory.CreateTempSubdirectory();
    var oldPath = Path.Combine(dir.FullName, "old.pcworkspace.json");
    var newPath = Path.Combine(dir.FullName, "new.pcworkspace.json");
    File.WriteAllText(oldPath, "{}");
    var document = MinimalDocument() with
    {
        Resources = [JsonNode.Parse("""{"path":"a.dbc"}""")!],
        OriginPath = oldPath,
    };

    var result = new WorkspaceStore(new WorkspaceFileStore())
        .SaveAs(document, oldPath, newPath);

    result.Ok.Should().BeTrue();
    result.Warnings.Should().Contain("ReservedResourcesNotRebased");
    result.Document!.OriginPath.Should().Be(newPath);
    result.Document.Resources[0]!["path"]!.GetValue<string>().Should().Be("a.dbc",
        "9a 不重写保留区路径");
}
```

测试文件私有帮助器（必须显式实现）：

```csharp
private static WorkspaceDocument MinimalDocument() => new(
    1, "test", null,
    [new WorkspaceViewEntry("trace", "trace", WorkspaceLifecycle.Visible, new JsonObject(), null)],
    new WorkspaceDockTree(DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null),
    new WorkspaceLayoutPreferences(false, null),
    new JsonArray(), new JsonArray(), null, null, new JsonArray(), new JsonObject(), null, null);

private const string MinimalJson = """
{"format":"peakcan-workspace","schemaVersion":1,"views":[],
 "dockTree":{"root":null,"floatingWindows":[]}}
""";

private static string WriteTemp(string json)
{
    var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".pcworkspace.json");
    File.WriteAllText(path, json);
    return path;
}
```

- `GrowingFileSystem : IWorkspaceFileSystem`：`GetLength` 返回小值，`ReadAllBytes` 返回 `MaxLoadFileBytes + 1024` 字节。
- `LockedStaleTmpFileSystem : IWorkspaceFileSystem`：`EnumerateFiles` 返回一个陈旧 tmp 路径，`Delete` 抛 `IOException`，其余委托 `PhysicalWorkspaceFileSystem`。

- [ ] **Step 3: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStoreTests"`

Expected: FAIL（类型/方法不存在；现有 `WorkspaceFileStoreTests` 仍应编译）。

- [ ] **Step 4: 扩展 `WorkspaceFileStore`**

- 增加 `WorkspaceFileError`、`Kind`、`Warnings`。
- 构造函数 `WorkspaceFileStore(IWorkspaceFileSystem? fileSystem = null)`，默认 `PhysicalWorkspaceFileSystem`。
- `Save`：
  1. 空/非法字符路径 → `InvalidPath`；
  2. 按 `Path.GetFullPath(path)` 取 `SemaphoreSlim`（静态 `ConcurrentDictionary`）串行化同目标保存；
  3. 锁内先清理陈旧 tmp：匹配 `{fileName}.*.tmp`，跳过当前活动名、跳过被 `FileShare.None` 锁定的文件；删除失败 → `Warnings`；
  4. 写 `{path}.{Guid:N}.tmp`（无 BOM UTF-8）；
  5. `Move(tmp, path, overwrite: true)`；
  6. `IOException` → `IoError`，`UnauthorizedAccessException/SecurityException` → `Permission`；失败删 tmp；
  7. 成功返回 `Ok=true`（tmp 已被 Move 消费，不再清理）。
- `Load`：
  1. 空/非法字符/目录 → `InvalidPath`（`Error` 非空）；
  2. 不存在 → `Kind=Missing`、`Error=null`；
  3. `GetLength` 超限 → `TooLarge`；
  4. 有界读取最多 `MaxLoadFileBytes + 1` 字节；实际 > 上限 → `TooLarge`；
  5. 去 BOM 后 UTF-8 解码；JSON 解析失败 → `Corrupt`；
  6. IO → `IoError`，权限 → `Permission`。
- `IWorkspaceFileSystem` 最小面：`FileExists/DirectoryExists/GetLength/ReadAllBytes/WriteAllBytes/Move/Delete/EnumerateFiles`。测试替身可让 `GetLength` 返回小值、`ReadAllBytes` 返回超大数组，模拟检查后增长。

- [ ] **Step 5: 实现 `WorkspaceStore`**

```csharp
public WorkspaceLoadResult Load(string path)
{
    var file = _files.Load(path);
    if (file.Kind is { } kind) return MapLoad(file, kind);
    if (file.Json is null) return new WorkspaceLoadResult(null, WorkspaceLoadError.Missing, null, []);
    var validation = WorkspaceDocumentValidator.Validate(file.Json, path, Registry);
    return new WorkspaceLoadResult(validation.Document, validation.Error, validation.Message, validation.Warnings);
}

public WorkspaceSaveResult Save(WorkspaceDocument document, string path)
{
    string json;
    try
    {
        if (document.Name is null) throw new WorkspaceDocumentException(
            WorkspaceLoadError.Corrupt, "name 不能为 null");
        json = WorkspaceDocumentJson.Write(document).ToJsonString();
    }
    catch (Exception ex) when (ex is JsonException or InvalidOperationException or WorkspaceDocumentException)
    {
        return new WorkspaceSaveResult(false, WorkspaceSaveError.Serialization, ex.Message, []);
    }

    var file = _files.Save(path, json);
    return file.Ok
        ? new WorkspaceSaveResult(true, null, null, file.Warnings)
        : new WorkspaceSaveResult(false, MapSave(file.Kind), file.Error, file.Warnings);
}

public WorkspaceSaveAsResult SaveAs(WorkspaceDocument document, string oldPath, string newPath)
{
    var copy = document with { OriginPath = newPath };
    var saved = Save(copy, newPath);
    if (!saved.Ok) return new WorkspaceSaveAsResult(false, saved.Error, saved.Message, saved.Warnings, null);

    var warnings = saved.Warnings.ToList();
    if (document.Resources.Count > 0) warnings.Add("ReservedResourcesNotRebased");
    return new WorkspaceSaveAsResult(true, null, null, warnings, copy);
}
```

`MapSave`：`Permission -> Permission`，`InvalidPath -> InvalidPath`，其余 `IoError`。
`MapLoad`：`Missing/InvalidPath/TooLarge/Corrupt/Permission/IoError` 一一映射。

- [ ] **Step 6: 运行测试，确认通过**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceStoreTests|FullyQualifiedName~WorkspaceFileStoreTests"`

Expected: PASS。既有 `WorkspaceFileStoreTests` 的 `Error`/`Ok` 断言不得被新 `Kind`/`Warnings` 破坏。

- [ ] **Step 7: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceFileStore.cs \
        src/PeakCan.Host.App/Workspace/Layout/WorkspaceStore.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStoreTests.cs
git commit -m "feat(workspace): add typed file errors, bounded reads and document store"
```

---

## Task 4: 浮动窗口组、捕获/恢复骨架与 WorkArea 夹取

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Docking/DockNode.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Docking/DockModel.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/IWorkspaceDockHost.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/InMemoryWorkspaceDockHost.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/AvalonDockLayoutSnapshot.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/AvalonDockWorkspaceHost.cs`
- Create: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceFloatingGeometry.cs`
- Create: `src/PeakCan.Host.App/Workspace/Wpf/WpfWorkspaceScreenGeometry.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/DockModelTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/AvalonDockLayoutSnapshotTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/AvalonDockHostApplyModelTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceFloatingGeometryTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs`（`HostProxy : IWorkspaceDockHost` 必须补两个转发成员）

**Interfaces:**
- Produces:
  - `FloatingWindowGroup(double Left, double Top, double Width, double Height, DockNode Layout) { JsonObject? Raw { get; init; } }`
  - `DockModel.FloatingWindowGroups`、`AddFloatingWindowGroup`、`ReplaceFloatingWindowGroups`、`ReplaceRoot`（已存在）
  - `WorkspaceLayoutApplyResult(IReadOnlyList<WorkspaceFloatingWindow> FailedWindows)`
  - `IWorkspaceDockHost.CaptureLayout() -> WorkspaceDockTree`
  - `IWorkspaceDockHost.ApplyLayout(WorkspaceDockTree) -> WorkspaceLayoutApplyResult`
  - `WorkspaceScreenRect(double Left, double Top, double Width, double Height)`
  - `IWorkspaceScreenGeometry { IReadOnlyList<WorkspaceScreenRect> WorkAreasDip; WorkspaceScreenRect PrimaryWorkAreaDip; }`
  - `WorkspaceFloatingGeometry.Clamp(...)`、`ToDip(...)`、`IsUsable(left, top, width, height)`（四个值都要 finite，宽高 > 0）
  - `AvalonDockLayoutSnapshot.CaptureWorkspaceLayout(DockingManager, string? activeViewInstanceId)`
- Consumes: Task 1 的 `DockNodeJson`、`WorkspaceDockTree`/`WorkspaceFloatingWindow`。

- [ ] **Step 1: 写失败测试（模型往返与旧格式兼容）**

`DockModelTests.cs` 追加：

```csharp
[Fact]
public void FloatingWindowGroups_RoundTrip_With_Geometry_And_Tab_Order()
{
    var model = new DockModel();
    model.AddView("trace", null, DockSide.Center);
    model.AddFloatingWindowGroup(new FloatingWindowGroup(
        137.5, 83.25, 913.5, 557.25,
        new DockTabs(["traceviewer", "vendor.future"], 1)));

    var back = DockModel.Deserialize(model.Serialize());

    back.FloatingWindowGroups.Should().ContainSingle();
    var group = back.FloatingWindowGroups[0];
    group.Left.Should().Be(137.5);
    group.Layout.Should().BeOfType<DockTabs>()
        .Which.ViewInstanceIds.Should().Equal("traceviewer", "vendor.future");
    group.Layout.As<DockTabs>().ActiveIndex.Should().Be(1);
}

[Fact]
public void Legacy_Floating_PerView_Array_Is_Still_Accepted_As_Input()
{
    var json = """
    {
      "root": { "kind": "leaf", "viewInstanceId": "trace" },
      "floating": [
        { "viewInstanceId": "script", "left": 10, "top": 20, "width": 800, "height": 600 }
      ]
    }
    """;

    var model = DockModel.Deserialize(json);

    model.FloatingWindows.Should().ContainSingle().Which.ViewInstanceId.Should().Be("script");
    model.FloatingWindowGroups.Should().BeEmpty("legacy 逐视图浮动只作为导入输入，不当作窗口组");
}
```

- [ ] **Step 2: 写失败测试（捕获与恢复骨架）**

`AvalonDockLayoutSnapshotTests.cs` 追加：

```csharp
[Fact]
public void Capture_FloatingWindows_As_Groups_With_DIP_Geometry()
{
    RunSta(() =>
    {
        var host = new AvalonDockWorkspaceHost(new DockingManager());
        host.ApplyModel(TwoLeafModel());
        host.Attach("trace", new System.Windows.Controls.Border(), new object());
        host.Detach("trace");

        var captured = AvalonDockLayoutSnapshot.Capture(host.Manager);

        captured.FloatingWindowGroups.Should().ContainSingle();
        var group = captured.FloatingWindowGroups[0];
        group.Layout.Should().BeOfType<DockLeaf>().Which.ViewInstanceId.Should().Be("trace");
        group.Width.Should().BeGreaterThan(0);
        captured.FindLeaf("trace").Should().BeNull("浮动视图不得同时出现在停靠树里");
    });
}

[Fact]
public void Capture_Floating_Window_Multi_Tab_Group_Preserves_Order_And_ActiveIndex()
{
    RunSta(() =>
    {
        var host = new AvalonDockWorkspaceHost(new DockingManager());
        var layout = new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("trace")), "trace",
            [
                new WorkspaceFloatingWindow(100, 100, 900, 600,
                    DockNodeJson.Write(new DockTabs(["traceviewer", "vendor.future"], 1)), null),
            ],
            null);
        host.ApplyLayout(layout);

        var captured = AvalonDockLayoutSnapshot.Capture(host.Manager);

        var group = captured.FloatingWindowGroups.Should().ContainSingle().Which;
        group.Layout.As<DockTabs>().ViewInstanceIds.Should().Equal("traceviewer", "vendor.future");
        group.Layout.As<DockTabs>().ActiveIndex.Should().Be(1);
    });
}
```

`AvalonDockHostApplyModelTests.cs` 追加：

```csharp
[Fact]
public void ApplyLayout_Builds_Root_And_Floating_Skeleton_Without_Attachments()
{
    RunSta(() =>
    {
        var host = new AvalonDockWorkspaceHost(new DockingManager());
        var layout = new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("trace")),
            "trace",
            [
                new WorkspaceFloatingWindow(100, 100, 900, 600,
                    DockNodeJson.Write(new DockTabs(["traceviewer", "vendor.future"], 0)), null),
            ],
            null);

        var result = host.ApplyLayout(layout);

        result.FailedWindows.Should().BeEmpty();
        host.HasAnchorFor("trace").Should().BeTrue();
        host.IsViewPlaced("traceviewer").Should().BeTrue("IsViewPlaced 必须覆盖浮动骨架");
        host.IsViewPlaced("vendor.future").Should().BeTrue();
        var floating = host.Manager.FloatingWindows.Should().ContainSingle().Which;
        floating.Left.Should().Be(100);
        floating.Top.Should().Be(100);
        floating.Width.Should().Be(900);
        floating.Height.Should().Be(600);
    });
}

[Fact]
public void ApplyLayout_Invalid_Floating_Geometry_Returns_FailedWindow_And_Keeps_Root()
{
    RunSta(() =>
    {
        var host = new AvalonDockWorkspaceHost(new DockingManager());
        var bad = new WorkspaceFloatingWindow(double.NaN, 0, -1, 0,
            DockNodeJson.Write(new DockLeaf("traceviewer")), null);
        var layout = new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("trace")), "trace", [bad], null);

        var result = host.ApplyLayout(layout);

        result.FailedWindows.Should().ContainSingle();
        host.HasAnchorFor("trace").Should().BeTrue();
        host.HasAnchorFor("traceviewer").Should().BeFalse(
            "失败窗口跳过骨架，由协调器按目录默认 placement 回退");
    });
}
```

- [ ] **Step 3: 写失败测试（几何纯逻辑）**

`WorkspaceFloatingGeometryTests.cs`：

```csharp
public sealed class WorkspaceFloatingGeometryTests
{
    private sealed class Screens : IWorkspaceScreenGeometry
    {
        public IReadOnlyList<WorkspaceScreenRect> WorkAreasDip { get; init; } =
        [
            new(0, 0, 1920, 1080),
            new(1920, 0, 1920, 1080),
        ];
        public WorkspaceScreenRect PrimaryWorkAreaDip { get; init; } = new(0, 0, 1920, 1080);
    }

    [Fact]
    public void WorkArea_Clamp_And_MainFallback()
    {
        var clamped = WorkspaceFloatingGeometry.Clamp(
            1100, 100, 913.5, 557.25, new Screens(), out var fellBack);
        fellBack.Should().BeFalse();
        clamped.Left.Should().Be(1920 - 913.5);
        clamped.Top.Should().Be(100);
        clamped.Width.Should().Be(913.5);

        var offscreen = WorkspaceFloatingGeometry.Clamp(
            5000, 5000, 800, 600, new Screens(), out var fallback);
        fallback.Should().BeTrue();
        offscreen.Left.Should().Be(0);
        offscreen.Top.Should().Be(0);
    }

    [Fact]
    public void WorkArea_Fully_Offscreen_Falls_Back_To_Primary_With_Flag()
    {
        var result = WorkspaceFloatingGeometry.Clamp(
            5000, 5000, 800, 600, new Screens(), out var fellBack);

        fellBack.Should().BeTrue();
        result.Left.Should().Be(0);
        result.Top.Should().Be(0);
    }

    [Theory]
    [InlineData(1.0, 1920, 1080)]
    [InlineData(1.25, 1536, 864)]
    [InlineData(1.5, 1280, 720)]
    public void ToDip_Converts_Physical_WorkArea(double scale, double width, double height)
    {
        var dip = WorkspaceFloatingGeometry.ToDip(new(0, 0, 1920, 1080), scale);
        dip.Width.Should().Be(width);
        dip.Height.Should().Be(height);
    }
}
```

- [ ] **Step 4: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~DockModelTests|FullyQualifiedName~AvalonDockLayoutSnapshotTests|FullyQualifiedName~AvalonDockHostApplyModelTests|FullyQualifiedName~WorkspaceFloatingGeometryTests"`

Expected: FAIL（`FloatingWindowGroup`/`ApplyLayout`/几何类型不存在）。

- [ ] **Step 5: 扩展 `DockModel`**

- 新记录 `FloatingWindowGroup`；`DockModel` 增加 `_floatingGroups` 与只读属性。
- `AddFloatingWindowGroup` 校验：组内 id 不得与现有 root/legacy floating/其它组重复；几何只要求 `double.IsFinite` 不做正数校验（正数校验在 ApplyLayout）。
- `Serialize`：保留现有 `root`/`floating`；**仅当** `FloatingWindowGroups.Count > 0` 时追加 `floatingWindows` 数组（形状：`left/top/width/height/layout`，`layout` 用 `DockNodeJson.Write`）。
- `Deserialize`：`floatingWindows` 存在时逐项解析为组；同时存在非空 `floating` 与 `floatingWindows` → `InvalidDataException("both 'floating' and 'floatingWindows'")`；只存在 legacy `floating` 时仍填 `_floating`（现有行为）。唯一性校验覆盖 root + legacy + groups。

- [ ] **Step 6: 扩展捕获**

`AvalonDockLayoutSnapshot`：

- `Capture` 保持签名，root 逻辑不变；在返回前遍历 `manager.FloatingWindows`：
  ```csharp
  foreach (var control in manager.FloatingWindows)
  {
      if (control.Model is not { } windowModel) continue;
      var node = ConvertFloatingModel(windowModel, seen);
      if (node is null) continue;
      model.AddFloatingWindowGroup(new FloatingWindowGroup(
          control.Left, control.Top, control.Width, control.Height, node));
  }
  ```
  `seen` 与 root 共用，保证 id 唯一。`ConvertFloatingModel`：单子容器折叠，多子按水平 `ConvertContainer` 折叠；遇到 `LayoutDocumentPane` 抛 `NotSupportedException`。
- 更新类注释：删除“浮动窗整体不在本批范围”的段落，改为“浮动窗按窗口组捕获；z-order/停靠组结构不保证逐字节一致”。
- 现有 `Capture_Reflects_Current_Layout_Not_Stale_Model` 里的 `captured.FloatingWindows.Should().BeEmpty()` 保留（该场景无浮动窗），把 because 改为“本场景没有浮动窗；浮动窗由 FloatingWindowGroups 单独表达”。
- 新增 `CaptureWorkspaceLayout(manager, activeViewInstanceId)`：
  ```csharp
  var dock = Capture(manager);
  return new WorkspaceDockTree(
      dock.Root is null ? null : DockNodeJson.Write(dock.Root),
      activeViewInstanceId,
      dock.FloatingWindowGroups.Select(g => new WorkspaceFloatingWindow(
          g.Left, g.Top, g.Width, g.Height, DockNodeJson.Write(g.Layout), g.Raw)).ToList(),
      Raw: null);
  ```

- [ ] **Step 7: 扩展宿主 `ApplyLayout` 与 `CaptureLayout`**

- `IWorkspaceDockHost` 增加两个成员；`InMemoryWorkspaceDockHost` 实现；`WorkspaceViewControllerTests.cs` 内的 `HostProxy : IWorkspaceDockHost` 也必须补 `CaptureLayout/ApplyLayout` 转发（否则该测试文件 CS0535）：
  ```csharp
  private WorkspaceDockTree _layout = EmptyLayout;
  private readonly HashSet<string> _placed = new(StringComparer.Ordinal);
  public WorkspaceDockTree CaptureLayout() => _layout;
  public WorkspaceLayoutApplyResult ApplyLayout(WorkspaceDockTree layout)
  {
      _layout = layout;
      _placed.Clear();
      foreach (var id in FlattenIds(layout)) _placed.Add(id);
      return new WorkspaceLayoutApplyResult([]);
  }
  public bool IsViewPlaced(string id) => _attached.ContainsKey(id) || _placed.Contains(id);

  public static WorkspaceDockTree EmptyLayout => new(null, null, [], null);

  public static IReadOnlyList<string> FlattenIds(WorkspaceDockTree layout)
  {
      var ids = new List<string>();
      void Walk(JsonObject? node)
      {
          if (node is null) return;
          var typed = DockNodeJson.Parse(node);
          switch (typed)
          {
              case DockLeaf leaf: ids.Add(leaf.ViewInstanceId); break;
              case DockTabs tabs: ids.AddRange(tabs.ViewInstanceIds); break;
              case DockSplit split: Walk(DockNodeJson.Write(split.First)); Walk(DockNodeJson.Write(split.Second)); break;
          }
      }
      Walk(layout.Root);
      foreach (var window in layout.FloatingWindows) Walk(window.Layout);
      return ids;
  }
  ```
- `AvalonDockWorkspaceHost.ApplyModel(DockModel)` 改为：`ApplyLayout(ToWorkspaceTree(model))`；`ToWorkspaceTree` 用 `DockNodeJson.Write` + `FloatingWindowGroups`。
- `AvalonDockWorkspaceHost.ApplyLayout(WorkspaceDockTree layout)`：
  1. `_attachments.Count > 0` → 抛现有异常；
  2. 建 `rootPanel`；root 非 null → `BuildNode(DockNodeJson.Parse(root))`；
  3. 每个浮动窗口：`IsUsable` 为 false → `failed.Add(window)`；否则解析 layout，`BuildNode` 得到 `ILayoutPanelElement`，先加入 `rootPanel`，记录 `(window, node, anchorableIds, activeIndex)`；
  4. `_manager.Layout = new LayoutRoot { RootPanel = rootPanel }`；
  5. 对每个待浮动项：找第一个 anchorable，`_manager.CreateFloatingWindow(anchorable, isContentImmutable: false)`；把同组其余 anchorable 移入该浮动窗的 `LayoutAnchorablePane`（`RemoveChild` + `Children.Add`），设置 `SelectedContentIndex = activeIndex`；从 `_manager.FloatingWindows` 按 `Model` 找 `LayoutFloatingWindowControl`，写 `Left/Top/Width/Height`；`ShowWhenHostWindowIsLoaded(window)`；
  6. 任一步异常：把该组 anchorable 从布局移除（`DetachContent`），`failed.Add(window)`，继续下一组；
  7. 返回 `WorkspaceLayoutApplyResult(failed)`。
- `CaptureLayout()`：`AvalonDockLayoutSnapshot.CaptureWorkspaceLayout(_manager, ActiveViewInstanceId)`。
- `IsViewPlaced` 不变（`HasAnchorFor` 走 `Descendents()`，浮动锚点可见），补测试断言。

- [ ] **Step 8: 实现几何夹取**

`WorkspaceFloatingGeometry`：

```csharp
public static bool IsUsable(double left, double top, double width, double height)
    => double.IsFinite(left) && double.IsFinite(top)
       && double.IsFinite(width) && double.IsFinite(height)
       && width > 0 && height > 0;

public static WorkspaceScreenRect ToDip(WorkspaceScreenRect physical, double scale)
    => new(physical.Left / scale, physical.Top / scale,
           physical.Width / scale, physical.Height / scale);

public static WorkspaceScreenRect Clamp(
    double left, double top, double width, double height,
    IWorkspaceScreenGeometry screens, out bool fellBackToPrimary)
{
    fellBackToPrimary = false;
    var work = screens.WorkAreasDip
        .Select(r => (Rect: r, Area: IntersectionArea(left, top, width, height, r)))
        .OrderByDescending(x => x.Area)
        .FirstOrDefault();
    if (work.Area <= 0)
    {
        fellBackToPrimary = true;
        work = (screens.PrimaryWorkAreaDip, 0);
    }

    var w = Math.Min(width, work.Rect.Width);
    var h = Math.Min(height, work.Rect.Height);
    var x = Math.Max(work.Rect.Left, Math.Min(left, work.Rect.Left + work.Rect.Width - w));
    var y = Math.Max(work.Rect.Top, Math.Min(top, work.Rect.Top + work.Rect.Height - h));
    return new WorkspaceScreenRect(x, y, w, h);
}
```

`WpfWorkspaceScreenGeometry`：用 Win32 `MonitorFromPoint`/`GetMonitorInfo` + 每显示器 DPI（`GetDpiForMonitor` 或 `VisualTreeHelper.GetDpi` 不可用于任意显示器；9a 允许用 `GetDpiForMonitor` P/Invoke）。若 P/Invoke 不可用，回退 `SystemParameters.WorkArea` 单屏 + scale 1.0，并记录 warning。真实多屏/DPI 只作为人工验收。

- [ ] **Step 9: 单视图关闭 refloat 与批量抑制**

- `AvalonDockWorkspaceHost` 增加：
  ```csharp
  public bool SuppressFloatingRefloat { get; set; }
  internal int FloatingWindowCreateCount { get; private set; }
  internal int RefloatCount { get; private set; }
  ```
- `CloseCore` 在 `DockAllFloatingWindows` 前用 `CaptureFloatingGroups()` 记录所有组（model → `FloatingWindowGroup`，几何来自 control）；关闭目标后，若 `!SuppressFloatingRefloat`，对每个组（不含被关闭 id）调用 `RefloatGroup(group)`：
  - 找组内仍 attached 的 anchorables；
  - `CreateFloatingWindow(first)`；同组其余移入；设置几何；`ShowWhenHostWindowIsLoaded`；`RefloatCount++`；`FloatingWindowCreateCount++`。
- `CreateFloatingWindow` 两个路径统一递增 `FloatingWindowCreateCount`（`Detach` 与 `Refloat`）。
- 批量 teardown 时协调器/适配器设 `SuppressFloatingRefloat = true`，结束后复位；测试断言 `RefloatCount == 0` 且窗口创建次数不随视图数增长。

- [ ] **Step 10: 运行测试，确认通过**

Run 同 Step 4，再跑：
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AvalonDockHostActiveViewTests|FullyQualifiedName~WorkspaceViewControllerTests"`

Expected: PASS。若既有 `Capture_Reflects...` 因新捕获行为红，只允许改 because 文案，不得放宽断言。

- [ ] **Step 11: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Docking/DockNode.cs \
        src/PeakCan.Host.App/Workspace/Docking/DockModel.cs \
        src/PeakCan.Host.App/Workspace/Wpf/IWorkspaceDockHost.cs \
        src/PeakCan.Host.App/Workspace/Wpf/InMemoryWorkspaceDockHost.cs \
        src/PeakCan.Host.App/Workspace/Wpf/AvalonDockLayoutSnapshot.cs \
        src/PeakCan.Host.App/Workspace/Wpf/AvalonDockWorkspaceHost.cs \
        src/PeakCan.Host.App/Workspace/Wpf/WpfWorkspaceScreenGeometry.cs \
        src/PeakCan.Host.App/Workspace/Layout/WorkspaceFloatingGeometry.cs \
        tests/PeakCan.Host.App.Tests/Workspace/DockModelTests.cs \
        tests/PeakCan.Host.App.Tests/Workspace/AvalonDockLayoutSnapshotTests.cs \
        tests/PeakCan.Host.App.Tests/Workspace/AvalonDockHostApplyModelTests.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceFloatingGeometryTests.cs
git commit -m "feat(workspace): persist floating window groups with dip geometry"
```

---

## Task 5: `WorkspaceDocumentMerger`（未知字段跨保存周期关联）

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceDocumentMerger.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDocumentMergerTests.cs`

**Interfaces:**
- Produces:
  - `WorkspaceDocumentMerger.Merge(WorkspaceDocument baseDocument, WorkspaceDockTree liveLayout, IReadOnlyList<WorkspaceViewEntry> liveViews, WorkspaceLayoutPreferences? livePreferences, List<string> warnings) -> WorkspaceDocument`
- Consumes: `DockNodeJson.Parse/Write`、`WorkspaceDocument`/`WorkspaceDockTree`。

- [ ] **Step 1: 写失败测试**

```csharp
public sealed class WorkspaceDocumentMergerTests
{
    private const string BaseJson = """
    {
      "format":"peakcan-workspace","schemaVersion":1,"name":"n",
      "views":[
        {"type":"trace","instance":"trace","lifecycle":"visible","state":{"zoom":2},"futureView":1},
        {"type":"dbc","instance":"dbc","lifecycle":"visible","state":{}},
        {"type":"traceviewer","instance":"traceviewer","lifecycle":"visible","state":{},"futureViewer":1}
      ],
      "dockTree":{
        "root":{"kind":"split","orientation":"Horizontal","ratio":0.6,
          "first":{"kind":"leaf","viewInstanceId":"trace","futureLeaf":true},
          "second":{"kind":"leaf","viewInstanceId":"dbc","futureRight":true},
          "futureSplit":"keep"},
        "activeViewInstanceId":"trace",
        "floatingWindows":[
          {"left":10,"top":20,"width":800,"height":600,
           "layout":{"kind":"tabs","viewInstanceIds":["traceviewer"],"activeIndex":0},
           "futureWindow":"keep"}
        ],
        "futureTree":1
      },
      "layoutPreferences":{"compactTables":false,"futurePref":1},
      "resources":[{"path":"a.dbc"},{"path":"b.dbc"}],
      "sessionBindings":[],
      "sharedEvidence":null,
      "timeCursor":null,
      "linkGroups":[],
      "followOptions":{"futureFollow":1},
      "futureTop":1
    }
    """;

    private static WorkspaceDocument Parse(string json)
        => WorkspaceDocumentValidator.Validate(json, null).Document!;

    [Fact]
    public void Merge_Preserves_Unknown_Fields_At_Every_Unchanged_Level()
    {
        var baseDoc = Parse(BaseJson);
        var liveRoot = DockNodeJson.Parse(JsonNode.Parse("""
        {"kind":"split","orientation":"Horizontal","ratio":0.4,
         "first":{"kind":"leaf","viewInstanceId":"trace"},
         "second":{"kind":"leaf","viewInstanceId":"dbc"}}
        """)!.AsObject());
        var liveLayout = new WorkspaceDockTree(
            DockNodeJson.Write(liveRoot),
            "trace",
            [new WorkspaceFloatingWindow(10, 20, 800, 600,
                DockNodeJson.Write(DockNodeJson.Parse(JsonNode.Parse(
                    """{"kind":"tabs","viewInstanceIds":["traceviewer"],"activeIndex":0}""")!.AsObject())),
                null)],
            null);
        var liveViews = new[]
        {
            new WorkspaceViewEntry("trace", "trace", WorkspaceLifecycle.Visible,
                JsonNode.Parse("""{"zoom":3}""")!, baseDoc.Views[0].Raw),
        };
        var warnings = new List<string>();

        var merged = WorkspaceDocumentMerger.Merge(
            baseDoc, liveLayout, liveViews,
            new WorkspaceLayoutPreferences(true, baseDoc.LayoutPreferences!.Raw), warnings);

        var written = WorkspaceDocumentJson.Write(merged);
        written["futureTop"]!.GetValue<int>().Should().Be(1);
        written["dockTree"]!["futureTree"]!.GetValue<int>().Should().Be(1);
        written["dockTree"]!["root"]!["futureSplit"]!.GetValue<string>().Should().Be("keep");
        written["dockTree"]!["root"]!["first"]!["futureLeaf"]!.GetValue<bool>().Should().BeTrue();
        written["dockTree"]!["root"]!["second"]!["futureRight"]!.GetValue<bool>().Should().BeTrue();
        written["dockTree"]!["root"]!["ratio"]!.GetValue<double>().Should().Be(0.4);
        written["dockTree"]!["floatingWindows"]![0]!["futureWindow"]!.GetValue<string>().Should().Be("keep");
        written["views"]![0]!["futureView"]!.GetValue<int>().Should().Be(1);
        written["views"]![0]!["state"]!["zoom"]!.GetValue<int>().Should().Be(3);
        written["layoutPreferences"]!["futurePref"]!.GetValue<int>().Should().Be(1);
        written["followOptions"]!["futureFollow"]!.GetValue<int>().Should().Be(1);
        written["resources"]!.AsArray().Select(x => x!["path"]!.GetValue<string>())
            .Should().Equal("a.dbc", "b.dbc", "保留区数组顺序不得重排");
    }

    [Fact]
    public void Edited_Dock_Node_Drops_Unknown_Fields_With_Warning()
    {
        var baseDoc = Parse(BaseJson);
        var liveRoot = DockNodeJson.Parse(JsonNode.Parse("""
        {"kind":"split","orientation":"Vertical","ratio":0.5,
         "first":{"kind":"leaf","viewInstanceId":"dbc"},
         "second":{"kind":"leaf","viewInstanceId":"trace"}}
        """)!.AsObject());
        var warnings = new List<string>();

        var merged = WorkspaceDocumentMerger.Merge(
            baseDoc,
            new WorkspaceDockTree(DockNodeJson.Write(liveRoot), null, [], null),
            baseDoc.Views, baseDoc.LayoutPreferences, warnings);

        var written = WorkspaceDocumentJson.Write(merged);
        written["dockTree"]!["root"]!["futureSplit"].Should().BeNull(
            "结构编辑允许丢弃被编辑容器节点的未知字段");
        warnings.Should().Contain("UnknownDockFieldsDropped");
    }

    [Fact]
    public void Merge_Reserved_Sections_Are_Deep_Copied()
    {
        var baseDoc = Parse(BaseJson);
        var warnings = new List<string>();

        var merged = WorkspaceDocumentMerger.Merge(
            baseDoc, baseDoc.DockTree, baseDoc.Views, baseDoc.LayoutPreferences, warnings);
        merged.Resources[0]!["path"] = "changed.dbc";

        baseDoc.Resources[0]!["path"]!.GetValue<string>().Should().Be("a.dbc",
            "合并结果不得与原始文档共享 JsonNode 引用");
    }
}
```

同时在 `WorkspaceDocumentTests` 留同名转发 `Edited_Dock_Node_Drops_Unknown_Fields_With_Warning`：构造同样的 base/live 树并调用 `WorkspaceDocumentMerger.Merge`，避免 spec §8.1 指定的类过滤 0 测试。

- [ ] **Step 2: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceDocumentMergerTests|FullyQualifiedName~WorkspaceDocumentTests"`

Expected: FAIL（`WorkspaceDocumentMerger` 不存在）。

- [ ] **Step 3: 实现合并器**

关键算法（必须实现，不能只写“合并”）：

```csharp
public static WorkspaceDocument Merge(
    WorkspaceDocument baseDocument,
    WorkspaceDockTree liveLayout,
    IReadOnlyList<WorkspaceViewEntry> liveViews,
    WorkspaceLayoutPreferences? livePreferences,
    List<string> warnings)
{
    var baseRoot = ParseNodeOrNull(baseDocument.DockTree.Root);
    var liveRoot = ParseNodeOrNull(liveLayout.Root);
    var mergedRoot = MergeNode(liveRoot, baseRoot, "$", warnings);

    var baseGroups = baseDocument.DockTree.FloatingWindows
        .Select(w => (Window: w, Node: ParseNodeOrNull(w.Layout)))
        .ToList();
    var used = new HashSet<int>();
    var floating = new List<WorkspaceFloatingWindow>();
    foreach (var live in liveLayout.FloatingWindows)
    {
        var liveNode = ParseNodeFromRequired(live.Layout);
        var match = FindGroupMatch(baseGroups, liveNode, used);
        var mergedNode = match is null
            ? MergeNode(liveNode, null, "$floating", warnings)
            : MergeNode(liveNode, match.Value.Node, "$floating", warnings);
        floating.Add(live with
        {
            Layout = DockNodeJson.Write(mergedNode),
            Raw = match is null ? live.Raw : match.Value.Window.Raw,
        });
    }
    if (baseGroups.Where((g, i) => !used.Contains(i)).Any(g => HasUnknownFields(g.Window.Raw)))
        warnings.Add("UnknownDockFieldsDropped");

    var tree = new WorkspaceDockTree(
        mergedRoot is null ? null : DockNodeJson.Write(mergedRoot),
        liveLayout.ActiveViewInstanceId,
        floating,
        baseDocument.DockTree.Raw);

    var preferences = livePreferences is null ? baseDocument.LayoutPreferences
        : livePreferences with { Raw = baseDocument.LayoutPreferences?.Raw };

    return baseDocument with
    {
        Views = liveViews,
        DockTree = tree,
        LayoutPreferences = preferences,
        // 保留区/顶层原文必须深拷贝：合并结果与底座不得共享 JsonNode（父级冲突 + 意外改底座）。
        Resources = (JsonArray)baseDocument.Resources.DeepClone(),
        SessionBindings = (JsonArray)baseDocument.SessionBindings.DeepClone(),
        SharedEvidence = baseDocument.SharedEvidence?.DeepClone(),
        TimeCursor = baseDocument.TimeCursor?.DeepClone(),
        LinkGroups = (JsonArray)baseDocument.LinkGroups.DeepClone(),
        FollowOptions = (JsonObject)baseDocument.FollowOptions.DeepClone(),
        RawEnvelope = baseDocument.RawEnvelope is null
            ? null
            : (JsonObject)baseDocument.RawEnvelope.DeepClone(),
    };
}
```

`MergeNode` 规则：

```csharp
private static DockNode? MergeNode(DockNode? live, DockNode? original, string path, List<string> warnings)
{
    if (live is null) return null;
    if (original is null || !SameKindAndIds(live, original))
    {
        if (original is not null && HasUnknownFields(original.RawJson))
            warnings.Add("UnknownDockFieldsDropped");
        return live; // capture 节点 RawJson 为 null，不会凭空保留
    }

    return live switch
    {
        DockLeaf => live with { RawJson = original.RawJson },
        DockTabs => live with { RawJson = original.RawJson },
        DockSplit s when original is DockSplit o => s with
        {
            RawJson = o.RawJson,
            First = MergeNode(s.First, o.First, path + "/0", warnings)!,
            Second = MergeNode(s.Second, o.Second, path + "/1", warnings)!,
        },
        _ => live,
    };
}
```

- `SameKindAndIds`：leaf 比 id；tabs 比 `ViewInstanceIds` 序列；split 比 orientation 且递归比较两个子节点。
- `HasUnknownFields(JsonObject? raw)`：按 kind 的已知键集合判断是否存在额外键；`null` 为 false。已知键：leaf `{kind,viewInstanceId}`，tabs `{kind,viewInstanceIds,activeIndex}`，split `{kind,orientation,ratio,first,second}`；浮动窗口 `{left,top,width,height,layout}`；dockTree `{root,activeViewInstanceId,floatingWindows}`。
- `FindGroupMatch`：组 key = 排序后的实例 id 串 + 同 key 出现序号；在 `baseGroups` 未使用项中查找同 key。
- `ParseNodeOrNull` 对 `UnknownDockNode` 原样返回（合并器不负责拒绝；校验已在 Load 做过）。

- [ ] **Step 4: 运行测试，确认通过**

Run 同 Step 2。Expected: PASS。

- [ ] **Step 5: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceDocumentMerger.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDocumentMergerTests.cs
git commit -m "feat(workspace): merge live layout into raw document base"
```

---

## Task 6: 未知视图占位与 workspace-only 控制器路径

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Context/ViewDataSource.cs`
- Create: `src/PeakCan.Host.App/Views/WorkspaceUnknownView.xaml`
- Create: `src/PeakCan.Host.App/Views/WorkspaceUnknownView.xaml.cs`
- Create: `src/PeakCan.Host.App/ViewModels/WorkspaceUnknownViewModel.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs`

**Interfaces:**
- Produces:
  - `WorkspaceViewController.RegisterWorkspaceOnlyInstance(string viewInstanceId, string viewTypeId, DefaultPlacement placement, Func<ViewInstance> factory)`
  - `WorkspaceViewController.IsWorkspaceOnly(string viewInstanceId) -> bool`
  - `ViewDataSource.Unknown`（新增枚举值）
  - `WorkspaceUnknownViewModel(string instanceId, string typeId)`
- Consumes: `ViewDescriptor`/`ViewInstance`、`IWorkspaceDockHost`。

- [ ] **Step 1: 写失败测试（控制器三条 + 数据来源）**

`WorkspaceViewControllerTests.cs` 追加：

```csharp
private static WorkspaceViewController WorkspaceOnlyController(
    InMemoryWorkspaceDockHost host, DefaultPlacement placement,
    Func<ViewInstance> factory, out Func<int> factoryCalls)
{
    var calls = 0;
    var registry = new WorkspaceViewRegistry();
    var controller = new WorkspaceViewController(
        registry, host, _ => ViewClosePolicy.Remove(), _ => { });
    controller.RegisterWorkspaceOnlyInstance(
        "vendor.future", "vendor.future", placement,
        () => { calls++; return factory(); });
    factoryCalls = () => calls;
    return controller;
}

[Fact]
public void PersistedHidden_Recall_WithoutDuplicateAnchor()
{
    var host = new InMemoryWorkspaceDockHost();
    var registry = new WorkspaceViewRegistry();
    registry.Register(new ViewDescriptor(
        "dbc", "DBC", WorkspaceDockLayoutBuilder.MainCategory,
        ViewCapability.ReadOnly, ViewInstancePolicy.Single, DefaultPlacement.Docked,
        _ => new ViewInstance(new object(), new object())));
    var controller = new WorkspaceViewController(
        registry, host, _ => ViewClosePolicy.Remove(), _ => { });

    // 冷恢复 hidden：只登记，不物化。
    controller.StateOf("dbc").Should().Be(ViewInstanceState.NotCreated);

    controller.SetVisible("dbc", visible: true);

    controller.StateOf("dbc").Should().Be(ViewInstanceState.Visible);
    host.IsAttached("dbc").Should().BeTrue();
    // 再次激活不得重复 Attach（InMemory 宿主对重复 id 会抛）。
    controller.Activate("dbc");
    host.IsAttached("dbc").Should().BeTrue();
}

[Fact]
public void WorkspaceOnly_Visible_Placeholder_Materializes()
{
    var host = new InMemoryWorkspaceDockHost();
    var controller = WorkspaceOnlyController(
        host, DefaultPlacement.Docked,
        () => new ViewInstance(new object(), new object()), out _);

    controller.StateOf("vendor.future").Should().Be(ViewInstanceState.NotCreated);
    controller.Materialize("vendor.future");

    controller.StateOf("vendor.future").Should().Be(ViewInstanceState.Visible);
    host.IsAttached("vendor.future").Should().BeTrue();
    controller.ResolveTypeId("vendor.future").Should().Be("vendor.future");
    controller.ResolveDataSource("vendor.future").Should().Be(ViewDataSource.Unknown);
    controller.IsRightPanelView("vendor.future").Should().BeFalse();
}

[Fact]
public void WorkspaceOnly_Hidden_First_Recall_Creates_Placeholder()
{
    var host = new InMemoryWorkspaceDockHost();
    var controller = WorkspaceOnlyController(
        host, DefaultPlacement.Hidden,
        () => new ViewInstance(new object(), new object()), out var calls);

    controller.StateOf("vendor.future").Should().Be(ViewInstanceState.NotCreated);
    calls().Should().Be(0, "hidden 冷恢复只登记，不得提前物化");

    controller.SetVisible("vendor.future", visible: true);

    calls().Should().Be(1);
    host.IsAttached("vendor.future").Should().BeTrue();
}

[Fact]
public void WorkspaceOnly_Close_Skips_DomainPolicy_And_Removes_Entry()
{
    var host = new InMemoryWorkspaceDockHost();
    var controller = WorkspaceOnlyController(
        host, DefaultPlacement.Docked,
        () => new ViewInstance(new object(), new object()), out _);
    controller.Materialize("vendor.future");
    var domainStops = 0;
    var controllerWithStop = new WorkspaceViewController(
        new WorkspaceViewRegistry(), host, _ => ViewClosePolicy.Remove(), _ => domainStops++)
        .Also(c => c.RegisterWorkspaceOnlyInstance(
            "vendor.future", "vendor.future", DefaultPlacement.Docked,
            () => new ViewInstance(new object(), new object())));

    var closed = controllerWithStop.TryClose(
        "vendor.future",
        _ => throw new InvalidOperationException("未知视图不得弹确认"),
        ViewClosePolicy.Remove());

    closed.Should().BeTrue();
    domainStops.Should().Be(0, "未知视图关闭不得执行 DomainStop");
    host.IsAttached("vendor.future").Should().BeFalse();
    controllerWithStop.IsWorkspaceOnly("vendor.future").Should().BeFalse(
        "关闭后注册项必须移除，再次打开才走新占位");
}
```

（`Also` 是测试内扩展；实现为 `static T Also<T>(this T value, Action<T> action)`。）

- [ ] **Step 2: 写失败测试（占位视图可构造）**

本任务只验证类型存在与绑定，真实 STA 端到端放 Task 13：

```csharp
[Fact]
public void WorkspaceUnknownViewModel_Exposes_TypeId()
{
    var vm = new PeakCan.Host.App.ViewModels.WorkspaceUnknownViewModel("vendor.future#2", "vendor.future");
    vm.TypeId.Should().Be("vendor.future");
    vm.InstanceId.Should().Be("vendor.future#2");
}
```

- [ ] **Step 3: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceViewControllerTests|FullyQualifiedName~WorkspaceUnknownViewModel"`

Expected: FAIL（API/类型不存在）。

- [ ] **Step 4: 实现控制器 workspace-only 路径**

`WorkspaceViewController`：

```csharp
private sealed record WorkspaceOnlyInstance(
    string TypeId, DefaultPlacement Placement, Func<ViewInstance> Factory, ViewDescriptor Descriptor);

private readonly Dictionary<string, WorkspaceOnlyInstance> _workspaceOnly = new(StringComparer.Ordinal);

public void RegisterWorkspaceOnlyInstance(
    string viewInstanceId, string viewTypeId, DefaultPlacement placement, Func<ViewInstance> factory)
{
    ArgumentException.ThrowIfNullOrWhiteSpace(viewInstanceId);
    ArgumentException.ThrowIfNullOrWhiteSpace(viewTypeId);
    ArgumentNullException.ThrowIfNull(factory);

    var descriptor = new ViewDescriptor(
        viewTypeId, viewTypeId, WorkspaceDockLayoutBuilder.MainCategory,
        ViewCapability.ReadOnly, ViewInstancePolicy.Single, placement,
        _ => factory(), // ViewDescriptor.Factory 是 Func<string, ViewInstance>；workspace-only 忽略实例参数
        MenuOrder: int.MaxValue);
    _workspaceOnly[viewInstanceId] =
        new WorkspaceOnlyInstance(viewTypeId, placement, factory, descriptor);
}

public bool IsWorkspaceOnly(string viewInstanceId)
    => _workspaceOnly.ContainsKey(viewInstanceId);
```

接入点（顺序很重要）：

1. `ResolveTypeId`：在任何 allocator 查询之前：
   ```csharp
   if (_workspaceOnly.TryGetValue(instanceId, out var workspaceOnly))
       return workspaceOnly.TypeId;
   ```
2. `ResolveDescriptor`：在 allocator/registry 之前返回 `workspaceOnly.Descriptor`。
3. `ResolveDataSource`：
   ```csharp
   if (_workspaceOnly.ContainsKey(instanceId)) return ViewDataSource.Unknown;
   ```
4. `IsRightPanelView`：`_workspaceOnly.ContainsKey(instanceId) → false`。
5. `TryClose`：在 `Removed` 幂等分支之后、`policy` 解析之前：
   ```csharp
   if (_workspaceOnly.TryGetValue(viewInstanceId, out _))
   {
       WorkspaceDockCloseResult result;
       try { result = _host.Close(viewInstanceId); }
       catch (Exception ex) { RecordCloseFailure(viewInstanceId, ex.Message); throw; }

       if (result == WorkspaceDockCloseResult.ContentRetained)
       {
           RecordCloseFailure(viewInstanceId, "宿主未能完全关闭未知视图占位");
           return false;
       }

       _workspaceOnly.Remove(viewInstanceId);
       CompleteRemoval(viewInstanceId);
       return true;
   }
   ```
6. `Materialize`：不改分支；它现在能通过 `ResolveDescriptor` 拿到合成 descriptor。`DefaultPlacement.Hidden` 不会触发 Detach；`Floating` 且 `!alreadyPlaced` 会 Detach。
7. 新增 `ResetForWorkspaceSwitch()`：`_allocator.Reset(); _states.Clear(); _failures.Clear(); _failedClosures.Clear(); _workspaceOnly.Clear();`。切换/打开工作区必须清掉旧状态与旧 workspace-only 注册，否则同 id 在新文档里仍是 `Visible` 或旧占位 descriptor，`Materialize` 直接 return。适配器的 `ResetInstances` 调这个方法。

- [ ] **Step 5: 加 `ViewDataSource.Unknown`**

`ViewDataSource.cs` 增加枚举值 `Unknown`，并在 `ResolveDataSource` 的未知分支使用。检查所有 switch：`MeasurementFlow` 等若对枚举穷举，需补 `Unknown` 分支（按只读/无数据来源显示）。运行 `dotnet build`（测试项目编译）确认无 CS 未处理枚举（C# switch 表达式不强制穷举，但函数式 switch 可能抛）。

- [ ] **Step 6: 实现占位视图与 VM**

`WorkspaceUnknownViewModel.cs`：

```csharp
using CommunityToolkit.Mvvm.ComponentModel;

namespace PeakCan.Host.App.ViewModels;

public sealed partial class WorkspaceUnknownViewModel : ObservableObject
{
    public WorkspaceUnknownViewModel(string instanceId, string typeId)
    {
        InstanceId = instanceId;
        TypeId = typeId;
    }

    public string InstanceId { get; }
    public string TypeId { get; }
    public string Message => "该工作区由更新版本或未知插件创建；布局已保留，关闭后可从文件恢复。";
}
```

`WorkspaceUnknownView.xaml`：`UserControl` + 灰化 `Border`，绑定 `TypeId`/`Message`；无 Window 专属绑定。`x:Class="PeakCan.Host.App.Views.WorkspaceUnknownView"`。

- [ ] **Step 7: 运行测试，确认通过**

Run 同 Step 3。
Expected: PASS。

- [ ] **Step 8: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Docking/WorkspaceViewController.cs \
        src/PeakCan.Host.App/Workspace/Context/ViewDataSource.cs \
        src/PeakCan.Host.App/Views/WorkspaceUnknownView.xaml \
        src/PeakCan.Host.App/Views/WorkspaceUnknownView.xaml.cs \
        src/PeakCan.Host.App/ViewModels/WorkspaceUnknownViewModel.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceViewControllerTests.cs
git commit -m "feat(workspace): add workspace-only unknown view placeholder path"
```

---

## Task 7: `WorkspaceSession` 与视图状态 codec 注册表

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceSession.cs`
- Create: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceViewStateCodec.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDirtyExitTests.cs`

**Interfaces:**
- Produces:
  - `WorkspaceSession`：`CurrentPath`、`IsDirty`、`Revision`、`IsRestoring`、`BeginRestore()`、`EndRestore()`、`MarkDirty()`、`MarkSaved(long)`、`SetWorkspace(string)`、`BeginPartialSwitch()`、`SetUntitled(bool dirty = false)`
  - `IWorkspaceViewStateCodec { JsonNode Capture(string instanceId); void Apply(string instanceId, JsonNode state); }`
  - `WorkspaceViewStateCodecRegistry.Register(string typeId, IWorkspaceViewStateCodec codec)`、`TryGet(string typeId, out IWorkspaceViewStateCodec? codec)`
- Consumes: 无（纯内存）。

- [ ] **Step 1: 写失败测试**

`WorkspaceDirtyExitTests.cs`（本任务只放 session/codec 纯逻辑；退出提示在 Task 11 追加）：

```csharp
public sealed class WorkspaceDirtyExitTests
{
    [Fact]
    public void MarkDirty_Increments_Revision_And_Sets_Dirty()
    {
        var session = new WorkspaceSession();
        session.MarkDirty();
        session.MarkDirty();
        session.Revision.Should().Be(2);
        session.IsDirty.Should().BeTrue();
    }

    [Fact]
    public void MarkDirty_During_Restore_Is_Ignored()
    {
        var session = new WorkspaceSession();
        session.BeginRestore();
        session.MarkDirty();
        session.EndRestore();

        session.Revision.Should().Be(0);
        session.IsDirty.Should().BeFalse("打开工作区后立即变脏会把‘未修改’的工作区误报给用户");
    }

    [Fact]
    public void MarkSaved_Clears_Dirty_Only_When_Revision_Unchanged()
    {
        var session = new WorkspaceSession();
        session.MarkDirty();
        var captured = session.Revision;

        session.MarkSaved(captured);
        session.IsDirty.Should().BeFalse();

        session.MarkDirty();
        session.MarkSaved(captured);
        session.IsDirty.Should().BeTrue("保存期间用户再编辑，dirty 必须保持");
    }

    [Fact]
    public void BeginPartialSwitch_Clears_Path_And_Marks_Dirty()
    {
        var session = new WorkspaceSession();
        session.SetWorkspace("old.pcworkspace.json");

        session.BeginPartialSwitch();

        session.CurrentPath.Should().BeNull();
        session.IsDirty.Should().BeTrue("第一次破坏性拆除后不能继续声称旧文件身份");
        session.Revision.Should().Be(1);
    }

    [Fact]
    public void Codec_Registry_Resolves_By_Type_And_Propagates_Failures()
    {
        var registry = new WorkspaceViewStateCodecRegistry();
        var codec = Substitute.For<IWorkspaceViewStateCodec>();
        codec.Capture("trace").Returns(JsonNode.Parse("""{"zoom":2}""")!);
        registry.Register("trace", codec);

        registry.TryGet("trace", out var resolved).Should().BeTrue();
        resolved!.Capture("trace")["zoom"]!.GetValue<int>().Should().Be(2);
        registry.TryGet("unknown", out _).Should().BeFalse();
    }
}
```

- [ ] **Step 2: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceDirtyExitTests"`

Expected: FAIL（类型不存在）。

- [ ] **Step 3: 实现**

`WorkspaceSession` 语义必须严格按 spec §4.2：

```csharp
public sealed class WorkspaceSession
{
    public string? CurrentPath { get; private set; }
    public bool IsDirty { get; private set; }
    public long Revision { get; private set; }
    public bool IsRestoring { get; private set; }

    public void BeginRestore() => IsRestoring = true;
    public void EndRestore() => IsRestoring = false;

    public void MarkDirty()
    {
        if (IsRestoring) return;
        Revision++;
        IsDirty = true;
    }

    public void MarkSaved(long captureRevision)
    {
        if (Revision == captureRevision) IsDirty = false;
    }

    public void SetWorkspace(string path)
    {
        CurrentPath = path;
        IsDirty = false;
    }

    public void BeginPartialSwitch()
    {
        CurrentPath = null;
        IsDirty = true;
        Revision++;
    }

    public void SetUntitled(bool dirty = false)
    {
        CurrentPath = null;
        IsDirty = dirty;
        Revision++;
    }
}
```

`WorkspaceViewStateCodecRegistry` 用 `Dictionary<string, IWorkspaceViewStateCodec>(StringComparer.Ordinal)`；重复注册抛 `InvalidOperationException`（单一来源原则，与视图目录一致）。

- [ ] **Step 4: 运行测试，确认通过**

Run 同 Step 2。Expected: PASS。

- [ ] **Step 5: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceSession.cs \
        src/PeakCan.Host.App/Workspace/Layout/WorkspaceViewStateCodec.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDirtyExitTests.cs
git commit -m "feat(workspace): add dirty/revision session and view state codec registry"
```

---

## Task 8: `WorkspaceCoordinator` 骨架与保存管线

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs`
- Create: `tests/PeakCan.Host.App.Tests/Workspace/TestWorkspaceShellAdapter.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCoordinatorTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDirtyExitTests.cs`（追加 Save_Failure/SaveDuringEdit 薄包装）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceStoreTests.cs`（既有，补首次保存往返）

**Interfaces:**
- Produces:
  - `WorkspaceOperation { Idle, Preparing, TearingDown, Restoring, Saving, Closing }`
  - `WorkspaceLiveView(string InstanceId, string TypeId, ViewInstanceState State)`
  - `IWorkspaceShellAdapter`（完整签名见 Step 3）
  - `IWorkspaceRecentSink { void Add(string path); }`
  - `IWorkspaceDocumentLoader { Task<WorkspaceLoadResult> LoadAsync(string path, CancellationToken ct); }`
  - `WorkspaceCoordinator`：
    - `State`、`Session`、`CurrentDocument`
    - `SaveCore(WorkspaceOperationToken? closingToken = null) -> WorkspaceSaveResult`
    - `SaveAsCore(string newPath, WorkspaceOperationToken? closingToken = null) -> WorkspaceSaveAsResult`
    - `Save(Func<string?> chooseSaveAsPath) -> WorkspaceSaveResult`
  - `WorkspaceOperationToken { int Generation; bool IsCancelled; CancellationToken LinkedToken; void Cancel(); }`
- Consumes: Task 3 `WorkspaceStore`、Task 5 `WorkspaceDocumentMerger`、Task 7 `WorkspaceSession`/codec。

- [ ] **Step 1: 写测试替身**

`TestWorkspaceShellAdapter.cs`：

```csharp
internal sealed class TestWorkspaceShellAdapter : IWorkspaceShellAdapter
{
    public List<WorkspaceLiveView> Views { get; } = [];
    public Func<WorkspaceDockTree> Capture { get; set; } = () => EmptyLayout;
    public Func<WorkspaceDockTree, WorkspaceLayoutApplyResult> Apply { get; set; } = _ => new([]);
    public Func<string, bool> Close { get; set; } = _ => true;
    public Func<string, string, bool> Confirm { get; set; } = (_, _) => true;
    public Func<CancellationToken, Task> StopAll { get; set; } = _ => Task.CompletedTask;
    public Action FinalWrites { get; set; } = () => { };
    public Action<string> MaterializeHandler { get; set; } = _ => { };
    public Action<string> ActivateHandler { get; set; } = _ => { };
    public Func<WorkspaceLayoutPreferences?> Preferences { get; set; } = () => null;
    public Action<WorkspaceLayoutPreferences?> ApplyPreferencesHandler { get; set; } = _ => { };
    public Func<WorkspaceDockTree, WorkspaceLayoutApplyResult> RebuildHandler { get; set; } = _ => new([]);
    public List<string> Materialized { get; } = [];
    public List<string> Activated { get; } = [];
    public List<string> RegisteredUnknown { get; } = [];
    public List<string> Events { get; } = [];
    public List<WorkspaceDockTree> Rebuilt { get; } = [];
    public WorkspaceDockTree? Applied { get; set; }
    public bool BulkTeardown { get; private set; }
    public string? ActiveViewInstanceId { get; set; }

    public IReadOnlyList<WorkspaceLiveView> LiveViews => Views;
    public WorkspaceDockTree CaptureLayout() { Events.Add("capture"); return Capture(); }
    public WorkspaceLayoutApplyResult ApplyLayout(WorkspaceDockTree layout) { Events.Add("apply"); return Apply(layout); }
    public void ApplyDefaultLayout() => Events.Add("apply-default");
    public bool IsViewPlaced(string id) => false;
    public void ResetInstances() => Events.Add("reset-instances");
    public void AdoptInstance(string id, string typeId, int ordinal) { }
    public void Materialize(string id)
    {
        Materialized.Add(id);
        Events.Add("materialize:" + id);
        MaterializeHandler(id);
    }
    public void Activate(string id)
    {
        Activated.Add(id);
        Events.Add("activate:" + id);
        ActivateHandler(id);
    }
    public bool CloseView(string id) { Events.Add("close:" + id); return Close(id); }
    public void RegisterUnknownView(string id, string typeId) => RegisteredUnknown.Add(id);
    public bool ConfirmSwitch(string title, string message) { Events.Add("confirm-switch"); return Confirm(title, message); }
    public Task StopAllForSwitchAsync(CancellationToken ct) { Events.Add("stop-all"); return StopAll(ct); }
    public void RunFinalWrites() { Events.Add("final-writes"); FinalWrites(); }
    public void SetBulkTeardown(bool active) { BulkTeardown = active; Events.Add("bulk:" + active); }
    public WorkspaceLayoutPreferences? CapturePreferences() => Preferences();
    public void ApplyPreferences(WorkspaceLayoutPreferences? preferences) => ApplyPreferencesHandler(preferences);
    public HashSet<string> Removed { get; } = new(StringComparer.Ordinal);
    public bool IsRemoved(string instanceId) => Removed.Contains(instanceId);
    public void RebuildLayoutPreservingAttachments(WorkspaceDockTree layout)
    {
        Rebuilt.Add(layout);
        RebuildHandler(layout);
    }

    public static WorkspaceDockTree EmptyLayout => new(null, null, [], null);
}
```

- [ ] **Step 2: 写失败测试（保存）**

`WorkspaceCoordinatorTests.cs` 先建帮助器：

```csharp
public sealed class WorkspaceCoordinatorTests
{
    private static (WorkspaceCoordinator Coordinator, TestWorkspaceShellAdapter Shell,
        WorkspaceSession Session, string Path) NewCoordinator(
        WorkspaceDocument? initial = null,
        WorkspaceViewStateCodecRegistry? codecs = null,
        WorkspaceViewRegistry? registry = null)
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "ws.pcworkspace.json");
        var store = new WorkspaceStore(new WorkspaceFileStore());
        if (initial is not null)
        {
            var save = store.Save(initial, path);
            save.Ok.Should().BeTrue(save.Message);
        }

        var shell = new TestWorkspaceShellAdapter();
        var session = new WorkspaceSession();
        var coordinator = new WorkspaceCoordinator(
            store, new ImmediateLoader(store), registry ?? new WorkspaceViewRegistry(),
            codecs ?? new WorkspaceViewStateCodecRegistry(), session, shell,
            new AlwaysSavePrompt(), new RecordingRecent(), NullLogger<WorkspaceCoordinator>.Instance);
        return (coordinator, shell, session, path);
    }

    [Fact]
    public void SaveCore_CaptureFailure_Zero_Writes_KeepsDirtyRevisionAndPath()
    {
        var (coordinator, shell, session, path) = NewCoordinator();
        var original = new byte[] { 0x7B, 0x7D };
        File.WriteAllBytes(path, original);
        session.SetWorkspace(path);
        session.MarkDirty();
        var revision = session.Revision;
        shell.Capture = () => throw new NotSupportedException("LayoutDocumentPane");

        var result = coordinator.SaveCore();

        result.Ok.Should().BeFalse();
        result.Error.Should().Be(WorkspaceSaveError.CaptureFailed);
        File.ReadAllBytes(path).Should().Equal(original);
        session.IsDirty.Should().BeTrue();
        session.Revision.Should().Be(revision);
        session.CurrentPath.Should().Be(path);
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public void SaveCore_CodecFailure_Zero_Writes_KeepsDirtyRevisionAndPath()
    {
        var codecs = new WorkspaceViewStateCodecRegistry();
        var codec = Substitute.For<IWorkspaceViewStateCodec>();
        codec.Capture("trace").Returns(_ => throw new InvalidOperationException("codec boom"));
        codecs.Register("trace", codec);
        var (coordinator, shell, session, path) = NewCoordinator(codecs: codecs);
        session.SetWorkspace(path);
        session.MarkDirty();
        var revision = session.Revision;
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);

        var result = coordinator.SaveCore();

        result.Error.Should().Be(WorkspaceSaveError.CaptureFailed);
        File.Exists(path).Should().BeFalse("捕获失败必须零写盘");
        session.IsDirty.Should().BeTrue();
        session.Revision.Should().Be(revision);
    }

    [Fact]
    public void Save_Failure_Keeps_Dirty()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        session.MarkDirty();
        Directory.CreateDirectory(path); // 目标被目录占用，写盘必失败

        var result = coordinator.SaveCore();

        result.Ok.Should().BeFalse();
        session.IsDirty.Should().BeTrue();
    }

    [Fact]
    public void SaveDuringEdit_KeepsDirty()
    {
        var codecs = new WorkspaceViewStateCodecRegistry();
        var codec = Substitute.For<IWorkspaceViewStateCodec>();
        codec.Capture("trace").Returns(_ =>
        {
            // 模拟保存期间用户继续编辑：捕获之后 revision 又增长。
            return JsonNode.Parse("""{"zoom":3}""")!;
        });
        codecs.Register("trace", codec);
        var (coordinator, shell, session, path) = NewCoordinator(codecs: codecs);
        session.SetWorkspace(path);
        shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
        shell.Capture = () => new WorkspaceDockTree(
            DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);
        session.MarkDirty();
        codec.When(c => c.Capture("trace")).Do(_ => session.MarkDirty());

        var result = coordinator.SaveCore();

        result.Ok.Should().BeTrue();
        session.IsDirty.Should().BeTrue("保存成功只能清到 captureRevision 为止");
    }

    [Fact]
    public void SaveAs_Failure_Leaves_CurrentPath_And_Mru_Unchanged()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        var bad = Path.Combine(Path.GetDirectoryName(path)!, "dir");
        Directory.CreateDirectory(bad);

        var result = coordinator.SaveAsCore(bad);

        result.Ok.Should().BeFalse();
        session.CurrentPath.Should().Be(path);
        ((RecordingRecent)coordinator.Recent).Paths.Should().BeEmpty();
    }

    [Fact]
    public void SaveWorkspaceAs_Success_Updates_CurrentPath_And_Mru()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        session.SetWorkspace(path);
        var newPath = path + ".new";

        var result = coordinator.SaveAsCore(newPath);

        result.Ok.Should().BeTrue(result.Message);
        session.CurrentPath.Should().Be(newPath);
        ((RecordingRecent)coordinator.Recent).Paths.Should().ContainSingle().Which.Should().Be(newPath);
    }

    [Fact]
    public void SaveWithoutPath_Delegates_To_SaveAs_And_Returns_Idle()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        var newPath = path + ".new";
        var asked = 0;

        var result = coordinator.Save(() => { asked++; return newPath; });

        result.Ok.Should().BeTrue();
        asked.Should().Be(1);
        session.CurrentPath.Should().Be(newPath);
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }

    [Fact]
    public void SaveWithoutPath_SaveAsFailure_Returns_Idle_And_KeepsIdentity()
    {
        var (coordinator, _, session, path) = NewCoordinator();
        var bad = Path.Combine(Path.GetDirectoryName(path)!, "dir2");
        Directory.CreateDirectory(bad);

        var result = coordinator.Save(() => bad);

        result.Ok.Should().BeFalse();
        session.CurrentPath.Should().BeNull();
        coordinator.State.Should().Be(WorkspaceOperation.Idle);
    }
}
```

在 `WorkspaceDirtyExitTests` 追加两个薄包装（复用 `TestWorkspaceCoordinatorFixture`，避免 spec 命名断链）：

```csharp
[Fact]
public void Save_Failure_Keeps_Dirty()
{
    var fixture = TestWorkspaceCoordinatorFixture.WithWritableTarget();
    fixture.Session.MarkDirty();
    Directory.CreateDirectory(fixture.Path); // 目标被目录占用

    fixture.Coordinator.SaveCore();

    fixture.Session.IsDirty.Should().BeTrue();
}

[Fact]
public void SaveDuringEdit_KeepsDirty()
{
    var fixture = TestWorkspaceCoordinatorFixture.WithCodecThatMarksDirty();
    fixture.Session.MarkDirty();

    fixture.Coordinator.SaveCore().Ok.Should().BeTrue();

    fixture.Session.IsDirty.Should().BeTrue("保存成功后只能清到 captureRevision 为止");
}
```

`TestWorkspaceCoordinatorFixture` 与 `TestWorkspaceShellAdapter` 同文件：持有 `Coordinator`/`Session`/`Path`/`Shell`；`WithWritableTarget` 创建临时目标并 `session.SetWorkspace`；`WithCodecThatMarksDirty` 注册一个 `Capture` 时调用 `session.MarkDirty()` 的 codec。

- [ ] **Step 3: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceCoordinatorTests|FullyQualifiedName~WorkspaceDirtyExitTests"`

Expected: FAIL（协调器/接口不存在）。

- [ ] **Step 4: 定义协调器外壳与完整适配器接口**

`WorkspaceCoordinator.cs` 先落以下接口与类型（后续任务只加方法体，不改签名）：

```csharp
public enum WorkspaceOperation
{ Idle, Preparing, TearingDown, Restoring, Saving, Closing }

public sealed record WorkspaceLiveView(
    string InstanceId, string TypeId, ViewInstanceState State);

public interface IWorkspaceRecentSink { void Add(string path); }

public interface IWorkspaceDocumentLoader
{
    Task<WorkspaceLoadResult> LoadAsync(string path, CancellationToken ct);
}

public sealed class WorkspaceOperationToken
{
    private readonly CancellationTokenSource _cts;
    public WorkspaceOperationToken(int generation, CancellationToken parent)
    {
        Generation = generation;
        _cts = CancellationTokenSource.CreateLinkedTokenSource(parent);
    }
    public int Generation { get; }
    public bool IsCancelled => _cts.IsCancellationRequested;
    public CancellationToken LinkedToken => _cts.Token;
    public void Cancel() { try { _cts.Cancel(); } catch (ObjectDisposedException) { } }
}

public interface IWorkspaceShellAdapter
{
    IReadOnlyList<WorkspaceLiveView> LiveViews { get; }
    string? ActiveViewInstanceId { get; }
    WorkspaceDockTree CaptureLayout();
    WorkspaceLayoutApplyResult ApplyLayout(WorkspaceDockTree layout);
    void ApplyDefaultLayout();
    bool IsViewPlaced(string instanceId);
    void ResetInstances();
    void AdoptInstance(string instanceId, string typeId, int ordinal);
    void Materialize(string instanceId);
    void Activate(string instanceId);
    bool CloseView(string instanceId);
    void RegisterUnknownView(string instanceId, string typeId);
    bool ConfirmSwitch(string title, string message);
    Task StopAllForSwitchAsync(CancellationToken ct);
    void RunFinalWrites();
    void SetBulkTeardown(bool active);
    WorkspaceLayoutPreferences? CapturePreferences();
    bool IsRemoved(string instanceId);
}
```

`WorkspaceCoordinator` 字段/构造：

```csharp
private readonly WorkspaceStore _store;
private readonly IWorkspaceDocumentLoader _loader;
private readonly WorkspaceViewRegistry _registry;
private readonly WorkspaceViewStateCodecRegistry _codecs;
private readonly WorkspaceSession _session;
private readonly IWorkspaceShellAdapter _shell;
private readonly IWorkspaceClosePrompt _closePrompt;
private readonly IWorkspaceRecentSink _recent;
private readonly ILogger<WorkspaceCoordinator> _logger;
private WorkspaceDocument? _currentDocument;
private WorkspaceOperationToken? _activeToken;
private int _generation;
private bool _partialRestore;
private readonly Dictionary<string, JsonNode> _pinnedViewStates = new(StringComparer.Ordinal);
private readonly HashSet<string> _failedViewInstances = new(StringComparer.Ordinal);

public WorkspaceCoordinator(
    WorkspaceStore store,
    IWorkspaceDocumentLoader loader,
    WorkspaceViewRegistry registry,
    WorkspaceViewStateCodecRegistry codecs,
    WorkspaceSession session,
    IWorkspaceShellAdapter shell,
    IWorkspaceClosePrompt closePrompt,
    IWorkspaceRecentSink recent,
    ILogger<WorkspaceCoordinator> logger)
{
    _store = store ?? throw new ArgumentNullException(nameof(store));
    _loader = loader ?? throw new ArgumentNullException(nameof(loader));
    _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    _codecs = codecs ?? throw new ArgumentNullException(nameof(codecs));
    _session = session ?? throw new ArgumentNullException(nameof(session));
    _shell = shell ?? throw new ArgumentNullException(nameof(shell));
    _closePrompt = closePrompt ?? throw new ArgumentNullException(nameof(closePrompt));
    _recent = recent ?? throw new ArgumentNullException(nameof(recent));
    _logger = logger ?? throw new ArgumentNullException(nameof(logger));
}

public WorkspaceOperation State { get; private set; } = WorkspaceOperation.Idle;
public WorkspaceSession Session => _session;
public WorkspaceDocument? CurrentDocument => _currentDocument;
internal IWorkspaceRecentSink Recent => _recent;
```

`IWorkspaceClosePrompt` 在 Task 11 定义；Task 8 测试需要 `AlwaysSavePrompt`，所以本任务先落接口与枚举：

```csharp
public enum WorkspaceCloseChoice { Save, Discard, Cancel }
public interface IWorkspaceClosePrompt
{
    WorkspaceCloseChoice Ask(string title, string message, Window? owner);
}
```

（`using System.Windows;` 仅用于类型签名，不创建窗口。）

- [ ] **Step 5: 实现保存方法**

`SaveCore` 完整逻辑：

```csharp
public WorkspaceSaveResult SaveCore(WorkspaceOperationToken? closingToken = null)
{
    if (State is not (WorkspaceOperation.Idle or WorkspaceOperation.Closing))
        return BusySave();
    if (closingToken?.IsCancelled == true)
        return new WorkspaceSaveResult(false, null, "cancelled", []);

    var previous = State;
    State = WorkspaceOperation.Saving;
    try
    {
        var captureRevision = _session.Revision;

        WorkspaceDockTree live;
        IReadOnlyList<WorkspaceLiveView> liveViews;
        try
        {
            live = _shell.CaptureLayout();
            liveViews = _shell.LiveViews;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "workspace capture failed");
            return new WorkspaceSaveResult(false, WorkspaceSaveError.CaptureFailed, ex.Message, []);
        }

        List<WorkspaceViewEntry> entries;
        try
        {
            entries = BuildViewEntries(live, liveViews);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "workspace view-state capture failed");
            return new WorkspaceSaveResult(false, WorkspaceSaveError.CaptureFailed, ex.Message, []);
        }

        var baseDocument = _currentDocument ?? NewEmptyDocument();
        var warnings = new List<string>();
        var document = WorkspaceDocumentMerger.Merge(
            baseDocument, live, entries, ReadPreferences(), warnings);

        var path = _session.CurrentPath;
        if (path is null)
            return new WorkspaceSaveResult(false, WorkspaceSaveError.InvalidPath,
                "工作区尚未命名，必须另存为", warnings);

        if (closingToken?.IsCancelled == true)
            return new WorkspaceSaveResult(false, null, "cancelled", warnings);

        var saved = _store.Save(document, path);
        warnings.AddRange(saved.Warnings);
        if (!saved.Ok)
            return new WorkspaceSaveResult(false, saved.Error, saved.Message, warnings);

        WorkspaceDocument parsed;
        try { parsed = ParseSaved(document, path); }
        catch (Exception ex)
        {
            // 文件已成功替换，但内存底座解析失败：显式报错，不更新身份/dirty。
            _logger.LogError(ex, "workspace document reload after save failed");
            return new WorkspaceSaveResult(false, WorkspaceSaveError.Serialization, ex.Message, warnings);
        }

        _session.MarkSaved(captureRevision);
        _currentDocument = parsed;
        _partialRestore = false;
        // 已经有 live 条目且声明了 codec 的失败视图视为已解决；未知占位继续 pin。
        _failedViewInstances.RemoveWhere(id =>
            liveViews.Any(v => v.InstanceId == id && _codecs.TryGet(v.TypeId, out _)));
        return new WorkspaceSaveResult(true, null, null, warnings);
    }
    finally
    {
        State = previous;
    }
}
```

`BuildViewEntries`（必须同时覆盖 live、hidden、失败占位与被移除视图）：

```csharp
private List<WorkspaceViewEntry> BuildViewEntries(
    WorkspaceDockTree live, IReadOnlyList<WorkspaceLiveView> liveViews)
{
    var baseViews = _currentDocument?.Views ?? [];
    var baseById = baseViews.ToDictionary(v => v.InstanceId, StringComparer.Ordinal);
    var liveById = liveViews.ToDictionary(v => v.InstanceId, StringComparer.Ordinal);
    var layoutIds = FlattenIds(live);

    var orderedIds = baseViews.Select(v => v.InstanceId)
        .Concat(liveViews.Select(v => v.InstanceId))
        .Distinct(StringComparer.Ordinal)
        .ToList();

    var entries = new List<WorkspaceViewEntry>(orderedIds.Count);
    foreach (var id in orderedIds)
    {
        baseById.TryGetValue(id, out var original);
        liveById.TryGetValue(id, out var liveView);

        // 原 visible、现在既不在 live 也不在布局：显式关闭（Removed）或用户删除 → 丢弃；
        // 只有恢复失败且未被用户关闭的视图必须保留条目（降为 hidden）。
        if (liveView is null && original is { Lifecycle: WorkspaceLifecycle.Visible }
            && !layoutIds.Contains(id))
        {
            if (_shell.IsRemoved(id) || !_failedViewInstances.Contains(id))
            {
                _failedViewInstances.Remove(id);
                _pinnedViewStates.Remove(id);
                continue;
            }
        }

        var typeId = liveView?.TypeId ?? original!.TypeId;
        var lifecycle = layoutIds.Contains(id)
            ? WorkspaceLifecycle.Visible
            : WorkspaceLifecycle.Hidden;

        JsonNode state;
        // 已标记失败的视图优先保留 pinned/原始 state（codec.Apply 失败时 live 仍在，
        // 但不能用未应用状态的 live 捕获覆盖原始 state）；其余活视图才走 codec。
        var failed = _failedViewInstances.Contains(id);
        if (!failed && liveView is not null
            && _codecs.TryGet(typeId, out var codec) && codec is not null)
            state = codec.Capture(id);
        else if (_pinnedViewStates.TryGetValue(id, out var pinned))
            state = pinned.DeepClone();
        else if (original is not null && original.TypeId == typeId)
            state = original.State.DeepClone();
        else
            state = new JsonObject();

        var raw = original is not null && original.TypeId == typeId
            ? original.Raw
            : null;

        entries.Add(new WorkspaceViewEntry(typeId, id, lifecycle, state, raw));
    }

    return entries;
}
```

关键点：hidden 视图没有 live 条目，但必须从 `_currentDocument.Views` 保留；失败占位可能不在 `LiveViews`，但仍在 live 布局里，按 `layoutIds` 判 visible；被关闭的 visible 视图（不在布局、不在 live）必须丢弃。

`SaveAsCore` 用同一个 `BuildDocument` 帮助器，成功后：

```csharp
var saved = _store.SaveAs(document, _session.CurrentPath ?? newPath, newPath);
if (!saved.Ok) return new WorkspaceSaveAsResult(false, saved.Error, saved.Message, saved.Warnings, null);
WorkspaceDocument parsed;
try { parsed = ParseSaved(saved.Document!, newPath); }
catch (Exception ex)
{
    return new WorkspaceSaveAsResult(false, WorkspaceSaveError.Serialization, ex.Message, saved.Warnings, null);
}

_session.SetWorkspace(newPath);
_recent.Add(newPath);
_currentDocument = parsed;
_partialRestore = false;
return new WorkspaceSaveAsResult(true, null, null, saved.Warnings, saved.Document);
```

`Save(Func<string?> choosePath)`：

```csharp
public WorkspaceSaveResult Save(Func<string?> choosePath)
{
    if (State != WorkspaceOperation.Idle) return BusySave();
    if (_session.CurrentPath is not null) return SaveCore();
    var path = choosePath();
    if (string.IsNullOrWhiteSpace(path))
        return new WorkspaceSaveResult(false, null, "cancelled", []);
    var asResult = SaveAsCore(path);
    return asResult.Ok
        ? new WorkspaceSaveResult(true, null, null, asResult.Warnings)
        : new WorkspaceSaveResult(false, asResult.Error, asResult.Message, asResult.Warnings);
}
```

`ParseSaved`：`WorkspaceDocumentJson.Parse(WorkspaceDocumentJson.Write(document), path)`，保证 `RawEnvelope` 与写出一致；若解析失败（不应发生）抛 `InvalidOperationException`，由调用方按 `Serialization` 处理。

`ReadPreferences`：`private WorkspaceLayoutPreferences? ReadPreferences() => _shell.CapturePreferences();`

协调器内两个生产帮助器必须显式定义（不能只存在于测试）：

```csharp
private static WorkspaceDocument NewEmptyDocument() => new(
    1, "", null, [], new WorkspaceDockTree(null, null, [], null), null,
    new JsonArray(), new JsonArray(), null, null, new JsonArray(), new JsonObject(), null, null);

private static IReadOnlyList<string> FlattenIds(JsonObject? node)
{
    if (node is null) return [];
    var ids = new List<string>();
    switch (DockNodeJson.Parse(node))
    {
        case DockLeaf leaf: ids.Add(leaf.ViewInstanceId); break;
        case DockTabs tabs: ids.AddRange(tabs.ViewInstanceIds); break;
        case DockSplit split:
            ids.AddRange(FlattenIds(DockNodeJson.Write(split.First)));
            ids.AddRange(FlattenIds(DockNodeJson.Write(split.Second)));
            break;
    }
    return ids;
}

private static IReadOnlyList<string> FlattenIds(WorkspaceDockTree layout)
{
    var ids = new List<string>();
    void Walk(JsonObject? node)
    {
        if (node is null) return;
        switch (DockNodeJson.Parse(node))
        {
            case DockLeaf leaf: ids.Add(leaf.ViewInstanceId); break;
            case DockTabs tabs: ids.AddRange(tabs.ViewInstanceIds); break;
            case DockSplit split:
                Walk(DockNodeJson.Write(split.First));
                Walk(DockNodeJson.Write(split.Second));
                break;
        }
    }
    Walk(layout.Root);
    foreach (var window in layout.FloatingWindows) Walk(window.Layout);
    return ids;
}
```

布局脏源入口：

```csharp
public void MarkLayoutDirty()
{
    if (State is WorkspaceOperation.Preparing
        or WorkspaceOperation.TearingDown
        or WorkspaceOperation.Restoring)
        return; // 恢复期间的布局事件不得把刚打开的工作区变脏
    _session.MarkDirty();
}
```

`ReadPreferences`：从 `_shell.LiveViews` 之外取？协调器不知道 `compactTables`。适配器需提供：在 `IWorkspaceShellAdapter` 增加 `WorkspaceLayoutPreferences? CapturePreferences()`。Task 8 定义，Task 13 实现（`shell.IsCompactTables`）。测试替身返回 null。

- [ ] **Step 6: 实现 `ImmediateLoader` 与测试辅助**

`ImmediateLoader` 放测试文件：

```csharp
internal sealed class ImmediateLoader(WorkspaceStore store) : IWorkspaceDocumentLoader
{
    public Task<WorkspaceLoadResult> LoadAsync(string path, CancellationToken ct)
        => Task.FromResult(store.Load(path));
}
```

`AlwaysSavePrompt : IWorkspaceClosePrompt` 返回 `Save`；`RecordingRecent : IWorkspaceRecentSink` 记录路径。

同文件测试数据帮助器（Task 9 复用）：

- `GatedLoader(TaskCompletionSource<WorkspaceLoadResult>) : IWorkspaceDocumentLoader`，`LoadAsync` 返回未完成的 gate.Task。
- `ValidDocument()`：单视图 `trace`、root leaf、`state {"zoom":7}`、空保留区。
- `WriteValidWorkspaceFile()`：把 `ValidDocument()` 写到临时目录并返回路径。
- `DocumentWithState(string stateJson)`：同 `ValidDocument()`，但 trace 的 `state` 用传入 JSON；另含 `traceviewer` 的 visible 条目与单视图浮动组。
- `WriteDocument(WorkspaceDocument)`：用 `WorkspaceStore.Save` 写临时文件并断言 `Ok=true`，返回路径。
- `NewEmptyDocument()`：协调器首次保存时的空文档（空 views/dockTree/保留区）。

- [ ] **Step 7: 运行测试，确认通过**

Run 同 Step 3。
Expected: PASS。

- [ ] **Step 8: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs \
        tests/PeakCan.Host.App.Tests/Workspace/TestWorkspaceShellAdapter.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCoordinatorTests.cs
git commit -m "feat(workspace): add coordinator save pipeline with capture and codec failures"
```

---

## Task 9: 协调器 Open/New、teardown/restore 与部分恢复保存投影

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCoordinatorTests.cs`

**Interfaces:**
- Produces:
  - `WorkspaceOpenResult(bool Ok, WorkspaceLoadError? Error, string? Message, IReadOnlyList<string> Warnings, string? Path)`
  - `WorkspaceCoordinator.OpenAsync(string path, Window? owner, CancellationToken ct = default)`
  - `WorkspaceCoordinator.NewAsync(Window? owner, CancellationToken ct = default)`
  - `WorkspaceCoordinator.ApplyStartup(WorkspaceDocument document, string path)`
  - `IWorkspaceShellAdapter.CapturePreferences()`（Task 8 已定义）、`IWorkspaceShellAdapter.ApplyPreferences(WorkspaceLayoutPreferences?)`（本任务新增）
- Consumes: Task 8 的保存管线、Task 4 的 `ApplyLayout`、Task 6 的 workspace-only 注册。

- [ ] **Step 1: 写失败测试（取消与身份不变）**

追加到 `WorkspaceCoordinatorTests`：

```csharp
[Fact]
public async Task Risk_Cancel_Leaves_Identity_Layout_Dirty_Unchanged()
{
    var (coordinator, shell, session, path) = NewCoordinator();
    var docPath = WriteValidWorkspaceFile();
    session.SetWorkspace(path);
    session.MarkDirty();
    var revision = session.Revision;
    shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
    shell.Confirm = (_, _) => false;

    var result = await coordinator.OpenAsync(docPath, owner: null);

    result.Ok.Should().BeFalse();
    session.CurrentPath.Should().Be(path);
    session.IsDirty.Should().BeTrue();
    session.Revision.Should().Be(revision);
    shell.Materialized.Should().BeEmpty();
    shell.Events.Should().NotContain("close:trace");
}

[Fact]
public async Task StopFailure_Does_Not_Teardown()
{
    var (coordinator, shell, _, _) = NewCoordinator();
    shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
    shell.StopAll = _ => throw new IOException("stop failed");

    var result = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

    result.Ok.Should().BeFalse();
    shell.Events.Should().NotContain("close:trace");
    coordinator.State.Should().Be(WorkspaceOperation.Idle);
}

[Fact]
public async Task Late_Prepare_Result_Discarded()
{
    var gate = new TaskCompletionSource<WorkspaceLoadResult>(TaskCreationOptions.RunContinuationsAsynchronously);
    var (coordinator, shell, _, _) = NewCoordinator();
    var gated = new GatedLoader(gate);
    var c = coordinator.WithLoader(gated); // 测试用内部方法替换 loader，见 Step 5

    var first = c.OpenAsync("slow.pcworkspace.json", null);
    c.CancelActiveOperationForTest();
    gate.SetResult(new WorkspaceLoadResult(ValidDocument(), null, null, []));

    var result = await first;

    result.Ok.Should().BeFalse();
    shell.Materialized.Should().BeEmpty("已取消的 Prepare 结果不得应用");
    c.State.Should().Be(WorkspaceOperation.Idle);
}
```

补一条 generation 场景：第一个 `OpenAsync` 的 gate 未完成时取消并回 Idle，随后发起第二个 `OpenAsync`（新 generation），再让第一个 gate 完成；第一个结果必须因 `generation != _generation` 被丢弃，第二个结果正常应用。

- [ ] **Step 2: 写失败测试（teardown/restore/partial）**

```csharp
[Fact]
public Task Teardown_SecondView_Failure_Enters_Untitled_Dirty_Clean()
    => TeardownFailureEntersUntitledDirty(startDirty: false);

[Fact]
public Task Teardown_SecondView_Failure_Enters_Untitled_Dirty_DirtyStart()
    => TeardownFailureEntersUntitledDirty(startDirty: true);

private static async Task TeardownFailureEntersUntitledDirty(bool startDirty)
{
    var (coordinator, shell, session, path) = NewCoordinator();
    session.SetWorkspace(path);
    if (startDirty) session.MarkDirty();
    shell.Views.AddRange([
        new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
        new WorkspaceLiveView("dbc", "dbc", ViewInstanceState.Visible),
    ]);
    var closed = 0;
    shell.Close = _ => ++closed < 2;

    var result = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

    result.Ok.Should().BeFalse();
    session.CurrentPath.Should().BeNull("第一次破坏性拆除后不得保留旧身份");
    session.IsDirty.Should().BeTrue();
    coordinator.State.Should().Be(WorkspaceOperation.Idle);
    File.Exists(path).Should().BeFalse("旧文件从未被写坏");
}

[Fact]
public async Task Restore_Factory_Failure_Falls_Back_To_Placeholder_And_Untitled_Dirty()
{
    var (coordinator, shell, session, _) = NewCoordinator();
    shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
    shell.MaterializeHandler = id => { if (id == "trace") throw new InvalidOperationException("factory boom"); };

    var result = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

    result.Ok.Should().BeFalse();
    result.Warnings.Should().Contain("ViewRestoreFailed");
    session.CurrentPath.Should().BeNull();
    session.IsDirty.Should().BeTrue();
    coordinator.State.Should().Be(WorkspaceOperation.Idle);
}

[Fact]
public async Task Activate_Failure_Falls_Back_Without_Blocking_Commit()
{
    var (coordinator, shell, session, _) = NewCoordinator();
    shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
    shell.ActivateHandler = id => { if (id == "trace") throw new InvalidOperationException("activate boom"); };

    var result = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

    result.Ok.Should().BeTrue("激活失败只 warning，不阻止身份提交");
    result.Warnings.Should().Contain("ActivateFailed");
    session.CurrentPath.Should().NotBeNull();
    session.IsDirty.Should().BeFalse();
}

[Fact]
public async Task Successful_Open_Then_Save_And_Close_Allowed()
{
    var (coordinator, shell, session, _) = NewCoordinator();
    shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));

    var opened = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);
    var saved = coordinator.SaveCore();

    opened.Ok.Should().BeTrue();
    saved.Ok.Should().BeTrue();
    coordinator.State.Should().Be(WorkspaceOperation.Idle);
}

[Fact]
public async Task Skeleton_Build_Failure_Enters_Untitled_Dirty_Idle()
{
    var (coordinator, shell, session, _) = NewCoordinator();
    shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
    shell.Apply = _ => throw new InvalidOperationException("skeleton boom");

    var result = await coordinator.OpenAsync(WriteValidWorkspaceFile(), null);

    result.Ok.Should().BeFalse();
    session.CurrentPath.Should().BeNull();
    session.IsDirty.Should().BeTrue();
    coordinator.State.Should().Be(WorkspaceOperation.Idle);
    shell.Events.Should().Contain("apply-default");
}
```

- [ ] **Step 3: 写失败测试（部分恢复保存投影）**

使用真实 store + 合法文档（root 有 `trace`，浮动组有 `traceviewer`）：

```csharp
[Fact]
public async Task Skeleton_Failure_Then_Save_Keeps_Original_View_State_And_Refs()
{
    var (coordinator, shell, session, path) = NewCoordinator();
    var document = DocumentWithState("""{"zoom":7}""");
    var source = WriteDocument(document);
    shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
    shell.Apply = _ => throw new InvalidOperationException("skeleton boom");
    shell.Capture = () => new WorkspaceDockTree(
        DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);

    var opened = await coordinator.OpenAsync(source, null);
    var target = Path.Combine(Path.GetDirectoryName(source)!, "saved.pcworkspace.json");
    var saved = coordinator.SaveAsCore(target);

    opened.Ok.Should().BeFalse();
    saved.Ok.Should().BeTrue(saved.Message);
    var reloaded = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;
    reloaded.Views.Single(v => v.InstanceId == "trace").State["zoom"]!.GetValue<int>()
        .Should().Be(7, "失败/占位视图必须保留原始 state，不能被占位捕获成空对象");
    reloaded.DockTree.Root.Should().NotBeNull("保存投影使用 live 布局，不是原始停靠树");
}

[Fact]
public async Task Skeleton_Failure_Edit_Then_Save_Uses_Live_Layout()
{
    var (coordinator, shell, session, path) = NewCoordinator();
    var document = DocumentWithState("""{"zoom":7}""");
    var source = WriteDocument(document);
    shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
    shell.Views.Add(new WorkspaceLiveView("dbc", "dbc", ViewInstanceState.Visible));
    shell.Apply = _ => throw new InvalidOperationException("skeleton boom");
    // 用户编辑后的 live 布局：dbc 在左、trace 在右（与原始 root 不同）。
    shell.Capture = () => new WorkspaceDockTree(
        DockNodeJson.Write(new DockSplit(DockOrientation.Horizontal, 0.4,
            new DockLeaf("dbc"), new DockLeaf("trace"))),
        "trace", [], null);

    await coordinator.OpenAsync(source, null);
    var target = Path.Combine(Path.GetDirectoryName(source)!, "saved-edit.pcworkspace.json");
    coordinator.SaveAsCore(target).Ok.Should().BeTrue();
    var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;

    var root = DockNodeJson.Parse(saved.DockTree.Root!);
    root.As<DockSplit>().First.As<DockLeaf>().ViewInstanceId.Should().Be("dbc",
        "编辑后保存必须使用 live 布局，不是原始停靠树");
}

[Fact]
public async Task PartialRestore_Edit_Then_Save_Uses_Live_State()
{
    var (coordinator, shell, session, path) = NewCoordinator();
    var document = DocumentWithState("""{"zoom":7}""");
    var source = WriteDocument(document);
    var codecs = new WorkspaceViewStateCodecRegistry();
    var codec = Substitute.For<IWorkspaceViewStateCodec>();
    codec.Capture("trace").Returns(JsonNode.Parse("""{"zoom":9}""")!);
    codecs.Register("trace", codec);
    coordinator = coordinator.WithCodecs(codecs);
    shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
    shell.Apply = _ => new WorkspaceLayoutApplyResult([document.DockTree.FloatingWindows[0]]);
    shell.Capture = () => new WorkspaceDockTree(
        DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);

    await coordinator.OpenAsync(source, null);
    var target = Path.Combine(Path.GetDirectoryName(source)!, "saved-state.pcworkspace.json");
    coordinator.SaveAsCore(target).Ok.Should().BeTrue();
    var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;

    saved.Views.Single(v => v.InstanceId == "trace").State["zoom"]!.GetValue<int>()
        .Should().Be(9, "编辑后的 live state 必须覆盖原始 state");
}

[Fact]
public async Task Failed_View_Closed_Then_Save_Does_Not_Reappear()
{
    var (coordinator, shell, session, _) = NewCoordinator();
    var document = DocumentWithState("""{"zoom":7}""");
    var source = WriteDocument(document);
    shell.Apply = _ => new WorkspaceLayoutApplyResult([document.DockTree.FloatingWindows[0]]);
    shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
    shell.Capture = () => new WorkspaceDockTree(
        DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);

    await coordinator.OpenAsync(source, null);
    shell.Removed.Add("traceviewer"); // 用户显式关闭失败视图
    var target = Path.Combine(Path.GetDirectoryName(source)!, "closed.pcworkspace.json");
    coordinator.SaveAsCore(target).Ok.Should().BeTrue();
    var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;

    saved.Views.Should().NotContain(v => v.InstanceId == "traceviewer",
        "失败视图一旦被用户关闭，保存不得把它写回 hidden 复活");
}

[Fact]
public async Task PartialRestore_Repeated_Save_Does_Not_Resurrect_Original()
{
    var (coordinator, shell, session, _) = NewCoordinator();
    var document = DocumentWithState("""{"zoom":7}""");
    var source = WriteDocument(document);
    shell.Apply = _ => new WorkspaceLayoutApplyResult([
        document.DockTree.FloatingWindows[0],
    ]);
    shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
    shell.Capture = () => new WorkspaceDockTree(
        DockNodeJson.Write(new DockLeaf("trace")), "trace", [], null);

    var opened = await coordinator.OpenAsync(source, null);
    var target = Path.Combine(Path.GetDirectoryName(source)!, "repeated.pcworkspace.json");
    coordinator.SaveAsCore(target).Ok.Should().BeTrue();
    coordinator.SaveCore().Ok.Should().BeTrue();
    var second = new WorkspaceStore(new WorkspaceFileStore()).Load(target).Document!;

    opened.Warnings.Should().Contain("FloatingWindowRestoreFailed");
    second.DockTree.FloatingWindows.Should().BeEmpty(
        "失败的浮动窗口不得在第二次保存时从原始底座复活");
}
```

- [ ] **Step 4: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceCoordinatorTests"`

Expected: FAIL（`OpenAsync` 等不存在）。

- [ ] **Step 5: 实现 Open/New/Startup**

落地结构：

```csharp
private int _generation;
private WorkspaceOperationToken? _activeToken;
private bool _partialRestore;

public async Task<WorkspaceOpenResult> OpenAsync(
    string path, Window? owner, CancellationToken ct = default)
{
    if (State != WorkspaceOperation.Idle) return BusyOpen();
    _failedViewInstances.Clear();
    _pinnedViewStates.Clear(); // 上一次部分恢复的失败/pin 不得跨工作区泄漏
    var generation = ++_generation;
    var token = new WorkspaceOperationToken(generation, ct);
    _activeToken = token;
    State = WorkspaceOperation.Preparing;
    try
    {
        var load = await _loader.LoadAsync(path, token.LinkedToken).ConfigureAwait(true);
        if (token.IsCancelled || generation != _generation) return CancelledOpen();
        if (load.Document is null) return FailedOpen(load.Error ?? WorkspaceLoadError.Corrupt, load.Message);

        if (!_shell.ConfirmSwitch("切换工作区", BuildSwitchMessage(load.Document, path)))
            return CancelledOpen();

        State = WorkspaceOperation.TearingDown;
        try { await _shell.StopAllForSwitchAsync(token.LinkedToken).ConfigureAwait(true); }
        catch (Exception ex)
        {
            if (token.IsCancelled || generation != _generation) return CancelledOpen();
            _logger.LogWarning(ex, "workspace switch stop failed");
            return FailedOpen(WorkspaceLoadError.IoError, $"停止当前任务失败：{ex.Message}");
        }
        if (token.IsCancelled || generation != _generation) return CancelledOpen();

        _session.BeginPartialSwitch();
        _currentDocument = null; // 旧文档底座不得在拆除失败后复活已移除视图
        _partialRestore = true;
        _shell.SetBulkTeardown(true);
        try
        {
            foreach (var live in _shell.LiveViews
                         .Where(v => v.State is ViewInstanceState.Visible or ViewInstanceState.Hidden)
                         .ToList())
            {
                if (!_shell.CloseView(live.InstanceId))
                    return PartialSwitch(load.Warnings, "视图拆除失败");
            }
        }
        finally { _shell.SetBulkTeardown(false); }

        State = WorkspaceOperation.Restoring;
        var restore = RestoreDocument(load.Document, token, out var warnings);
        warnings.InsertRange(0, load.Warnings);
        if (token.IsCancelled || generation != _generation) return CancelledOpen();

        if (restore.Partial)
        {
            _partialRestore = true;
            _currentDocument = load.Document;
            _session.BeginPartialSwitch(); // 已是 untitled/dirty；保持
            return new WorkspaceOpenResult(false, null,
                "工作区仅部分恢复；已进入未命名脏状态，保存将以当前 live 布局为准",
                warnings, null);
        }

        _currentDocument = load.Document;
        _partialRestore = false;
        _session.SetWorkspace(path);
        _recent.Add(path);
        return new WorkspaceOpenResult(true, null, null, warnings, path);
    }
    finally
    {
        token.Cancel();
        if (ReferenceEquals(_activeToken, token)) _activeToken = null;
        State = WorkspaceOperation.Idle;
    }
}
```

`RestoreDocument`：

```csharp
private (bool Partial) RestoreDocument(
    WorkspaceDocument document, WorkspaceOperationToken token, out List<string> warnings)
{
    warnings = [];
    var partial = false;

    // 实例登记必须先于任何 Materialize：多实例 trace#2 只靠目录查不到，
    // 必须先 AdoptInstance 建立 instance -> type 映射（2c 契约）。
    _shell.ResetInstances();
    foreach (var view in document.Views)
        _shell.AdoptInstance(view.InstanceId, view.TypeId, OrdinalOf(view.InstanceId));

    foreach (var view in document.Views)
    {
        if (!_registry.TryGet(view.TypeId, out _))
            _shell.RegisterUnknownView(view.InstanceId, view.TypeId);
    }

    WorkspaceLayoutApplyResult applied;
    try
    {
        applied = _shell.ApplyLayout(document.DockTree);
    }
    catch (Exception ex)
    {
        _logger.LogWarning(ex, "workspace skeleton build failed; applying default layout");
        warnings.Add("SkeletonBuildFailed");
        partial = true;
        try { _shell.ApplyDefaultLayout(); }
        catch (Exception fallback)
        {
            _logger.LogError(fallback, "default layout fallback failed");
            warnings.Add("SkeletonFallbackFailed");
        }

        _shell.ApplyPreferences(document.LayoutPreferences);
        foreach (var view in document.Views.Where(v => v.Lifecycle == WorkspaceLifecycle.Visible))
            MaterializeOne(document, view, token, warnings, ref partial);
        return (true);
    }

    _shell.ApplyPreferences(document.LayoutPreferences);
    foreach (var failedWindow in applied.FailedWindows)
    {
        partial = true;
        warnings.Add("FloatingWindowRestoreFailed");
        foreach (var id in FlattenIds(failedWindow.Layout))
            _failedViewInstances.Add(id);
    }

    foreach (var view in document.Views.Where(v => v.Lifecycle == WorkspaceLifecycle.Visible))
        MaterializeOne(document, view, token, warnings, ref partial);

    var candidates = BuildActivationCandidates(document);
    foreach (var id in candidates)
    {
        if (token.IsCancelled) break;
        try
        {
            _shell.Activate(id);
            break;
        }
        catch (Exception ex)
        {
            warnings.Add("ActivateFailed");
            _logger.LogWarning(ex, "workspace activation failed for {Instance}", id);
        }
    }

    return (partial);
}
```

`RestoreDocument` 内所有 `ApplyLayout/Materialize/Activate` 必须包在 `_session.BeginRestore()`/`EndRestore()` 中（`try/finally`），保证恢复期间的布局事件不置 dirty。

`OrdinalOf`：`trace#2` → 2；没有 `#` 或尾部不是正整数 → 1。只从实例 id 的显式 `#N` 约定解析，不得用前缀猜类型。

```csharp
private static int OrdinalOf(string instanceId)
{
    var hash = instanceId.LastIndexOf('#');
    return hash >= 0 && int.TryParse(instanceId[(hash + 1)..], out var n) && n > 0 ? n : 1;
}
```

`MaterializeOne`：

```csharp
private void MaterializeOne(
    WorkspaceDocument document, WorkspaceViewEntry view,
    WorkspaceOperationToken token, List<string> warnings, ref bool partial)
{
    if (token.IsCancelled) return;
    try
    {
        _shell.Materialize(view.InstanceId);
        if (_codecs.TryGet(view.TypeId, out var codec) && codec is not null)
            codec.Apply(view.InstanceId, view.State.DeepClone());
    }
    catch (Exception ex)
    {
        partial = true;
        warnings.Add("ViewRestoreFailed");
        _failedViewInstances.Add(view.InstanceId);
        _pinnedViewStates[view.InstanceId] = view.State.DeepClone();
        _logger.LogWarning(ex, "workspace view restore failed for {Instance}", view.InstanceId);
    }
}
```

`BuildActivationCandidates`：

1. `document.DockTree.ActiveViewInstanceId`（若非 null 且 visible）；
2. `_shell.ActiveViewInstanceId`（若有）；
3. 文档中第一个 visible 条目；
4. 其余 visible 条目。
去重、保持顺序。

`NewAsync`：同样先 Idle 门、清空 `_failedViewInstances`/`_pinnedViewStates`、风险确认；停止；`BeginPartialSwitch`；`_currentDocument = null`、`_partialRestore = true`；`SetBulkTeardown(true)` 关闭全部 live；然后 `RestoreDocument(BuildDefaultDocument())`（默认树 = `WorkspaceDockLayoutBuilder.BuildWorkspaceTree(_registry)`；views = 目录中 `DefaultPlacement.Docked` 的 visible 条目，`Floating/Hidden` 的 hidden 条目）。成功 `_session.SetUntitled(dirty:false)`、`_currentDocument=null`、`_partialRestore=false`；失败保持 untitled/dirty 并返回错误。不得删除任何资源文件。

`ApplyStartup(WorkspaceDocument document, string path)`：
- 只在启动阶段调用（无附件、无 live views）；开始前清空 `_failedViewInstances`/`_pinnedViewStates`。
- `RegisterUnknownView` 所有未知类型；`RestoreDocument`；成功 `_currentDocument=document; _session.SetWorkspace(path);`，部分恢复则 `CurrentPath=null; IsDirty=true`。
- 不弹风险确认、不 teardown。

- [ ] **Step 6: 补测试接缝**

- `CapturePreferences` 已在 Task 8 的 `IWorkspaceShellAdapter` 定义；`TestWorkspaceShellAdapter` 已返回可配置值（默认 null），本任务不重复加成员。
- `WorkspaceCoordinator.WithLoader(IWorkspaceDocumentLoader loader)`：`internal` 测试方法，返回 `new WorkspaceCoordinator(..., loader, ...)` 共享其余依赖；避免 8 个参数的测试构造重复。
- `WithCodecs(WorkspaceViewStateCodecRegistry codecs)`、`WithClosePrompt(IWorkspaceClosePrompt prompt)`：同款 `internal` 克隆方法，避免测试重新拼 8 个参数。
- `CancelActiveOperationForTest()`：`internal void` 调 `_activeToken?.Cancel()`。
- `SetCurrentDocumentForTest(WorkspaceDocument document, string path)`：设置 `_currentDocument` 与 `_session.SetWorkspace(path)`，供 Task 10 重置测试在 Task 8 就可用；`SetStateForTest(WorkspaceOperation)` 同文件定义。

- [ ] **Step 7: 运行测试，确认通过**

Run 同 Step 4。Expected: PASS。

- [ ] **Step 8: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCoordinatorTests.cs \
        tests/PeakCan.Host.App.Tests/Workspace/TestWorkspaceShellAdapter.cs
git commit -m "feat(workspace): add open/new transaction and partial restore save projection"
```

---

## Task 10: 重置当前布局 / 恢复出厂布局

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/IWorkspaceDockHost.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/AvalonDockWorkspaceHost.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/WorkspaceDockLayoutBuilder.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceDocument.cs`（`WorkspaceDockTreeFactory`）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCoordinatorTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceHostReferenceIdentityTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/TestWorkspaceShellAdapter.cs`（实现新成员）

**Interfaces:**
- Produces:
  - `WorkspaceDockTreeFactory.FromDockModel(DockModel) -> WorkspaceDockTree`
  - `WorkspaceDockTreeFactory.ToDockModel(WorkspaceDockTree) -> DockModel`（供 Adapter 在 ApplyLayout 后刷新 `_dockModel` 并重接骨架）
  - `WorkspaceDockLayoutBuilder.BuildWorkspaceTree(WorkspaceViewRegistry) -> WorkspaceDockTree`
  - `IWorkspaceShellAdapter.RebuildLayoutPreservingAttachments(WorkspaceDockTree)`
  - `WorkspaceResetResult(bool Ok, string? Message, IReadOnlyList<string> Warnings)`
  - `WorkspaceCoordinator.ResetCurrentLayout(Window? owner)`、`RestoreFactoryLayout(Window? owner)`
- Consumes: Task 9 的 `CaptureLayout/ApplyLayout`、Task 4 的浮动组。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void ResetCurrentLayout_Applies_Saved_Document_Layout()
{
    var (coordinator, shell, session, path) = NewCoordinator();
    var document = DocumentWithState("""{"zoom":7}""");
    coordinator.SetCurrentDocumentForTest(document, path);
    session.SetWorkspace(path);
    var before = shell.Capture(); // test adapter returns EmptyLayout by default
    shell.RebuildHandler = layout => { shell.Applied = layout; return new([]); };

    var result = coordinator.ResetCurrentLayout(owner: null);

    result.Ok.Should().BeTrue();
    shell.Applied!.Root.Should().BeEquivalentTo(document.DockTree.Root,
        "重置当前布局使用文档里保存的 dockTree，不是目录默认组合");
    session.IsDirty.Should().BeTrue();
    session.CurrentPath.Should().Be(path);
}

[Fact]
public void ResetCurrentLayout_NoOp_When_Already_Equal()
{
    var (coordinator, shell, session, path) = NewCoordinator();
    var document = DocumentWithState("""{"zoom":7}""");
    coordinator.SetCurrentDocumentForTest(document, path);
    session.SetWorkspace(path);
    shell.Capture = () => document.DockTree;

    var result = coordinator.ResetCurrentLayout(owner: null);

    result.Ok.Should().BeTrue();
    shell.Rebuilt.Should().BeEmpty();
    session.IsDirty.Should().BeFalse("布局没变就不该置 dirty");
}

[Fact]
public void RestoreFactoryLayout_Uses_Catalog_Defaults_And_Keeps_Reserved()
{
    var registry = new WorkspaceViewRegistry();
    registry.Register(new ViewDescriptor(
        "trace", "追踪", "main", ViewCapability.ReadOnly,
        ViewInstancePolicy.Single, DefaultPlacement.Docked,
        _ => throw new NotSupportedException()));
    var (coordinator, shell, session, path) = NewCoordinator(registry: registry);
    var document = DocumentWithState("""{"zoom":7}""");
    coordinator.SetCurrentDocumentForTest(document, path);
    session.SetWorkspace(path);
    shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));
    shell.Capture = () => document.DockTree;
    shell.RebuildHandler = layout => { shell.Applied = layout; return new([]); };

    var result = coordinator.RestoreFactoryLayout(owner: null);

    result.Ok.Should().BeTrue();
    shell.Applied!.Root.Should().NotBeNull();
    coordinator.SaveCore(); // 下一次保存必须保留 9b 保留区与视图 state
    var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(path).Document!;
    saved.Resources.Should().BeEquivalentTo(document.Resources);
    saved.FollowOptions.Should().BeEquivalentTo(document.FollowOptions);
    saved.Views.Single(v => v.InstanceId == "trace").State["zoom"]!.GetValue<int>().Should().Be(7);
}

[Fact]
public void Reset_Preserves_Reserved_Sections_And_ViewState()
{
    var (coordinator, shell, session, path) = NewCoordinator();
    var document = DocumentWithState("""{"zoom":7}""");
    coordinator.SetCurrentDocumentForTest(document, path);
    session.SetWorkspace(path);
    shell.Views.AddRange([
        new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible),
        new WorkspaceLiveView("traceviewer", "traceviewer", ViewInstanceState.Visible),
    ]);
    shell.Capture = () => document.DockTree;
    shell.RebuildHandler = layout => { shell.Applied = layout; return new([]); };

    coordinator.ResetCurrentLayout(owner: null).Ok.Should().BeTrue();
    coordinator.SaveCore().Ok.Should().BeTrue();
    var saved = new WorkspaceStore(new WorkspaceFileStore()).Load(path).Document!;

    saved.Resources.Should().BeEquivalentTo(document.Resources);
    saved.SessionBindings.Should().BeEquivalentTo(document.SessionBindings);
    saved.SharedEvidence.Should().BeEquivalentTo(document.SharedEvidence);
    saved.TimeCursor.Should().BeEquivalentTo(document.TimeCursor);
    saved.LinkGroups.Should().BeEquivalentTo(document.LinkGroups);
    saved.FollowOptions.Should().BeEquivalentTo(document.FollowOptions);
    saved.Views.Single(v => v.InstanceId == "trace").State["zoom"]!.GetValue<int>().Should().Be(7);
}

[Fact]
public void Reset_Failure_Rolls_Back_Previous_Layout_And_Keeps_Identity()
{
    var (coordinator, shell, session, path) = NewCoordinator();
    coordinator.SetCurrentDocumentForTest(DocumentWithState("""{"zoom":7}"""), path);
    session.SetWorkspace(path);
    var calls = new List<WorkspaceDockTree>();
    shell.RebuildHandler = layout =>
    {
        calls.Add(layout);
        if (calls.Count == 1) throw new InvalidOperationException("apply boom");
        return new([]);
    };

    var result = coordinator.ResetCurrentLayout(owner: null);

    result.Ok.Should().BeFalse();
    calls.Should().HaveCount(2, "失败后必须用操作前的 capture 回滚");
    session.CurrentPath.Should().Be(path, "回滚成功时身份不变");
}

[Fact]
public void Reset_Rollback_Failure_Enters_Untitled_Dirty()
{
    var (coordinator, shell, session, path) = NewCoordinator();
    coordinator.SetCurrentDocumentForTest(DocumentWithState("""{"zoom":7}"""), path);
    session.SetWorkspace(path);
    shell.RebuildHandler = _ => throw new InvalidOperationException("apply boom");

    var result = coordinator.ResetCurrentLayout(owner: null);

    result.Ok.Should().BeFalse();
    session.CurrentPath.Should().BeNull();
    session.IsDirty.Should().BeTrue();
    coordinator.State.Should().Be(WorkspaceOperation.Idle);
}
```

`WorkspaceHostReferenceIdentityTests` 追加：

```csharp
[Fact]
public void RebuildLayoutPreservingAttachments_Keeps_Same_View_And_Vm_Instances()
{
    RunSta(() =>
    {
        var manager = new DockingManager();
        var host = new AvalonDockWorkspaceHost(manager);
        var model = new DockModel();
        model.AddView("trace", null, DockSide.Center);
        model.AddView("dbc", "trace", DockSide.Right);
        host.ApplyModel(model);

        var view = new Border();
        var vm = new object();
        host.Attach("trace", view, vm);

        var target = new DockModel();
        target.AddView("dbc", null, DockSide.Center);
        target.AddView("trace", "dbc", DockSide.Right);
        host.RebuildLayout(WorkspaceDockTreeFactory.FromDockModel(target));

        host.GetView("trace").Should().BeSameAs(view);
        host.GetViewModel("trace").Should().BeSameAs(vm);
        host.HasAnchorFor("dbc").Should().BeTrue();
    });
}
```

- [ ] **Step 2: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceCoordinatorTests|FullyQualifiedName~WorkspaceHostReferenceIdentityTests"`

Expected: FAIL（重置 API / Rebuild 不存在）。

- [ ] **Step 3: 实现默认树工厂与宿主重建**

`WorkspaceDockTreeFactory.FromDockModel`：直接映射 root + `FloatingWindowGroups`。

`WorkspaceDockTreeFactory.ToDockModel`：`DockNodeJson.Parse(root)` → `DockModel.ReplaceRoot`；每个浮动窗口 `DockNodeJson.Parse(layout)` → `FloatingWindowGroup`，`ReplaceFloatingWindowGroups`。`RawJson` 从 `WorkspaceDockTree.Raw`/`WorkspaceFloatingWindow.Raw` 还原（若存在）。

`WorkspaceDockLayoutBuilder.BuildWorkspaceTree(registry)`：`FromDockModel(Build(registry))`。

`AvalonDockWorkspaceHost.RebuildLayout(WorkspaceDockTree layout)`：

1. 保存 `_attachments` 快照（`Attachment` 记录含 View/VM/Anchorable/Pane）。
2. 对每个 attachment：`DetachContent(anchorable)`（只摘内容，不 Dispose、不关窗），清空 `_attachments`/`_detached`。
3. 调用与 `ApplyLayout` 相同的骨架构建（root + 浮动组），但 **不创建** 浮动窗口控件，直到内容挂回。
4. 对每个快照：
   - 在新布局里找 `ContentId == id` 的空 anchorable；
   - 找到 → 设 `Content/DataContext`、`CanFloat=true`、`ApplyLibraryGuards`，登记 `_attachments`；
   - 找不到（未知视图）→ 新建 pane + anchorable，加进 `RootPanel`，`anchorable.Hide()`（进入 `LayoutRoot.Hidden`），登记 attachment；该视图 state 由控制器保持 Hidden。
5. 对每个浮动组：把组内 anchorables 建浮动窗口（复用 Task 4 的 `RefloatGroup`），设置几何。
6. 任何一步失败 → 抛出；协调器负责回滚（再次调用本方法）。
7. 不调用任何工厂；`GetView/GetViewModel` 身份保持。

`IWorkspaceShellAdapter.RebuildLayoutPreservingAttachments` 由生产适配器转调；测试替身只记录目标并递增 `RebuildCalls`。

- [ ] **Step 4: 实现协调器重置**

`ResetCurrentLayout` 的目标解析：
```csharp
_partialRestore
    ? _shell.CaptureLayout()                 // 部分恢复后原始 dockTree 含失败浮动窗口，不能用它把失败窗口建回来
    : _currentDocument?.DockTree ?? _shell.CaptureLayout();
```
（未命名工作区没有文档布局，此时与当前 live 相等 → no-op，符合“不重新读文件、不套用目录默认”。）

`WorkspaceResetResult` 与 `ResetLayout` 按前述算法；关键约束：

- `State != Idle` → 返回失败，不改布局。
- 确认文案只确认“放弃当前布局编辑”，不得声称会停止任务。
- 只改布局，不 `CloseView`、不 `Dispose`、不 `DomainStop`。
- 成功 `_session.MarkDirty()`；当前路径/身份不变。
- 失败先回滚；回滚失败才 `_session.BeginPartialSwitch()`。
- `State` 走 `Preparing -> Restoring -> Idle`（no-op 直接回 Idle）。
- `LayoutEquals` 用 `JsonNode.DeepEquals` 比较 root、activeViewInstanceId、浮动组几何与 layout。

- [ ] **Step 5: 运行测试，确认通过**

Run 同 Step 2。Expected: PASS。

- [ ] **Step 6: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs \
        src/PeakCan.Host.App/Workspace/Layout/WorkspaceDocument.cs \
        src/PeakCan.Host.App/Workspace/Wpf/IWorkspaceDockHost.cs \
        src/PeakCan.Host.App/Workspace/Wpf/AvalonDockWorkspaceHost.cs \
        src/PeakCan.Host.App/Workspace/Wpf/WorkspaceDockLayoutBuilder.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCoordinatorTests.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceHostReferenceIdentityTests.cs
git commit -m "feat(workspace): reset current and factory layouts without rebuilding views"
```

---

## Task 11: Closing 管道（ClosingAttempt、三向提示、收尾写入）

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCoordinatorTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceDirtyExitTests.cs`（三向提示包装）

**Interfaces:**
- Produces:
  - `WorkspaceClosingHooks(Func<bool> ConfirmExitRisks, Func<bool> FlushScriptDraft, Action RunFinalWrites)`
  - `WorkspaceClosingDecision { Exit, Stay }`
  - `WorkspaceCoordinator.HandleClosing(Window? owner, WorkspaceClosingHooks hooks) -> WorkspaceClosingDecision`
- Consumes: Task 8 `SaveCore`、Task 7 `WorkspaceSession`、`IWorkspaceClosePrompt`。

- [ ] **Step 1: 写失败测试**

```csharp
[Fact]
public void Clean_Exit_Still_Runs_Final_Writes()
{
    var (coordinator, shell, _, _) = NewCoordinator();
    var log = new List<string>();
    var hooks = new WorkspaceClosingHooks(
        () => { log.Add("risks"); return true; },
        () => { log.Add("draft"); return true; },
        () => { log.Add("final"); });

    var decision = coordinator.HandleClosing(null, hooks);

    decision.Should().Be(WorkspaceClosingDecision.Exit);
    log.Should().Equal("risks", "draft", "final");
    coordinator.State.Should().Be(WorkspaceOperation.Closing,
        "提交后保持 Closing，WPF 才能真正关闭窗口");
}

[Fact]
public void Exit_After_Workspace_Save_Has_No_Cancel_Branch()
{
    var (coordinator, shell, session, path) = NewCoordinator();
    session.SetWorkspace(path);
    session.MarkDirty();
    var log = new List<string>();
    var prompt = new ScriptedClosePrompt(WorkspaceCloseChoice.Save, () => log.Add("workspace-prompt"));
    coordinator = coordinator.WithClosePrompt(prompt);
    shell.Capture = () => new WorkspaceDockTree(null, null, [], null);

    var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => { log.Add("risks"); return true; },
        () => { log.Add("draft"); return true; },
        () => log.Add("final")));

    decision.Should().Be(WorkspaceClosingDecision.Exit);
    log.Should().Equal("risks", "draft", "workspace-prompt", "capture", "final");
}

[Fact]
public void Closing_Acquired_Before_Prompts_And_Released_On_Cancel()
{
    var (coordinator, _, _, _) = NewCoordinator();
    var stateAtPrompt = WorkspaceOperation.Idle;

    var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => { stateAtPrompt = coordinator.State; return false; },
        () => true, () => { }));

    decision.Should().Be(WorkspaceClosingDecision.Stay);
    stateAtPrompt.Should().Be(WorkspaceOperation.Closing);
    coordinator.State.Should().Be(WorkspaceOperation.Idle, "取消必须释放 attempt");
}

[Fact]
public void Nested_Close_Before_Commit_Is_Rejected_Without_Prompts()
{
    var (coordinator, _, _, _) = NewCoordinator();
    var prompts = 0;
    var nestedDecision = WorkspaceClosingDecision.Exit;

    var outer = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () =>
        {
            prompts++;
            nestedDecision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
                () => { prompts++; return true; },
                () => { prompts++; return true; },
                () => prompts++));
            return true;
        },
        () => true, () => { }));

    outer.Should().Be(WorkspaceClosingDecision.Exit);
    nestedDecision.Should().Be(WorkspaceClosingDecision.Stay);
    prompts.Should().Be(1, "嵌套 Close 在提交前必须零提示直接拒绝");
}

[Fact]
public void Nested_Close_During_ClosingSave_Is_Rejected_Without_Prompts()
{
    var (coordinator, shell, session, path) = NewCoordinator();
    session.SetWorkspace(path);
    session.MarkDirty();
    coordinator = coordinator.WithClosePrompt(new ScriptedClosePrompt(WorkspaceCloseChoice.Save));
    shell.Capture = () =>
    {
        var nested = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
            () => throw new InvalidOperationException("nested must not prompt"),
            () => throw new InvalidOperationException("nested must not prompt"),
            () => throw new InvalidOperationException("nested must not prompt")));
        nested.Should().Be(WorkspaceClosingDecision.Stay);
        return new WorkspaceDockTree(null, null, [], null);
    };

    var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => true, () => true, () => { }));

    decision.Should().Be(WorkspaceClosingDecision.Exit,
        "Saving 子阶段结束后仍能正常退出");
}

[Fact]
public void Nested_Dispatcher_Close_After_Save_Still_Exits()
{
    var (coordinator, _, _, _) = NewCoordinator();
    var prompts = 0;
    coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => { prompts++; return true; }, () => true, () => { })).Should()
        .Be(WorkspaceClosingDecision.Exit);

    var second = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => { prompts++; return true; }, () => { prompts++; return true; }, () => prompts++));

    second.Should().Be(WorkspaceClosingDecision.Exit);
    prompts.Should().Be(1, "提交后的继续关闭不得重跑确认/收尾");
}

[Fact]
public void Cancel_After_Nested_Close_Leaves_No_Dangling_Attempt()
{
    var (coordinator, _, session, path) = NewCoordinator();
    session.SetWorkspace(path);
    session.MarkDirty();
    coordinator = coordinator.WithClosePrompt(new ScriptedClosePrompt(WorkspaceCloseChoice.Cancel));

    var nested = WorkspaceClosingDecision.Exit;
    var cancelled = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () =>
        {
            nested = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
                () => throw new InvalidOperationException("nested must not prompt"),
                () => throw new InvalidOperationException("nested must not prompt"),
                () => throw new InvalidOperationException("nested must not prompt")));
            return false; // 外层风险确认取消
        },
        () => true, () => { }));

    nested.Should().Be(WorkspaceClosingDecision.Stay, "嵌套 Close 在提交前必须被静默拒绝");
    cancelled.Should().Be(WorkspaceClosingDecision.Stay);
    coordinator.State.Should().Be(WorkspaceOperation.Idle);

    coordinator = coordinator.WithClosePrompt(new ScriptedClosePrompt(WorkspaceCloseChoice.Discard));
    var retried = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => true, () => true, () => { }));

    retried.Should().Be(WorkspaceClosingDecision.Exit, "取消后再次关闭能重新走确认，不被旧 attempt 卡住");
}

[Fact]
public void FinalWrite_Failure_Still_Exits_Without_Repeating_FinalWrites()
{
    var (coordinator, _, _, _) = NewCoordinator();
    var finalWrites = 0;

    var first = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => true, () => true,
        () => { finalWrites++; throw new InvalidOperationException("hil write boom"); }));
    var second = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => throw new InvalidOperationException("must not rerun"),
        () => throw new InvalidOperationException("must not rerun"),
        () => finalWrites++));

    first.Should().Be(WorkspaceClosingDecision.Exit);
    second.Should().Be(WorkspaceClosingDecision.Exit);
    finalWrites.Should().Be(1, "收尾异常被捕获记录后继续退出，且不得重跑收尾");
}

[Fact]
public void Prompts_Order_Is_ExitRisks_Then_ScriptDraft_Then_WorkspaceSave()
{
    var (coordinator, _, session, path) = NewCoordinator();
    session.SetWorkspace(path);
    session.MarkDirty();
    var log = new List<string>();
    coordinator = coordinator.WithClosePrompt(
        new ScriptedClosePrompt(WorkspaceCloseChoice.Discard, () => log.Add("workspace")));

    coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => { log.Add("risks"); return true; },
        () => { log.Add("draft"); return true; },
        () => log.Add("final")));

    log.Should().Equal("risks", "draft", "workspace", "final");
}

[Fact]
public void Closing_NonIdle_Is_Rejected_Before_Other_Prompts()
{
    var (coordinator, _, _, _) = NewCoordinator();
    coordinator.SetStateForTest(WorkspaceOperation.Preparing);
    var prompts = 0;

    var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => { prompts++; return true; }, () => { prompts++; return true; }, () => prompts++));

    decision.Should().Be(WorkspaceClosingDecision.Stay);
    prompts.Should().Be(0);
}

[Fact]
public void Save_Then_Close_Allowed()
{
    var (coordinator, shell, session, path) = NewCoordinator();
    session.SetWorkspace(path);
    session.MarkDirty();
    shell.Capture = () => new WorkspaceDockTree(null, null, [], null);

    coordinator.SaveCore().Ok.Should().BeTrue();
    coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => true, () => true, () => { }))
        .Should().Be(WorkspaceClosingDecision.Exit, "Saving 完成后必须回 Idle，关闭才能继续");
}

[Fact]
public void Closing_Cancel_Returns_Idle()
{
    var (coordinator, _, session, path) = NewCoordinator();
    session.SetWorkspace(path);
    session.MarkDirty();
    coordinator = coordinator.WithClosePrompt(new ScriptedClosePrompt(WorkspaceCloseChoice.Cancel));

    var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => true, () => true, () => { }));

    decision.Should().Be(WorkspaceClosingDecision.Stay);
    coordinator.State.Should().Be(WorkspaceOperation.Idle);
    File.Exists(path).Should().BeFalse("取消不得写 workspace");
}

[Fact]
public void SaveCore_During_Closing_Succeeds_And_Continues_Exit()
{
    var (coordinator, shell, session, path) = NewCoordinator();
    session.SetWorkspace(path);
    session.MarkDirty();
    shell.Capture = () => new WorkspaceDockTree(null, null, [], null);
    coordinator = coordinator.WithClosePrompt(new ScriptedClosePrompt(WorkspaceCloseChoice.Save));

    var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => true, () => true, () => { }));

    decision.Should().Be(WorkspaceClosingDecision.Exit);
    File.Exists(path).Should().BeTrue("Closing 子阶段保存必须真正写盘");
    session.IsDirty.Should().BeFalse();
}

[Fact]
public void SaveCore_During_Closing_Failure_Returns_Idle()
{
    var (coordinator, _, session, path) = NewCoordinator();
    session.SetWorkspace(path);
    session.MarkDirty();
    Directory.CreateDirectory(path);
    coordinator = coordinator.WithClosePrompt(new ScriptedClosePrompt(WorkspaceCloseChoice.Save));

    var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => true, () => true, () => { }));

    decision.Should().Be(WorkspaceClosingDecision.Stay);
    coordinator.State.Should().Be(WorkspaceOperation.Idle);
    session.IsDirty.Should().BeTrue();
}
```

- [ ] **Step 2: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceCoordinatorTests"`

Expected: FAIL（`HandleClosing` 不存在）。

- [ ] **Step 3: 实现 ClosingAttempt 与管道**

```csharp
public sealed record WorkspaceClosingHooks(
    Func<bool> ConfirmExitRisks,
    Func<bool> FlushScriptDraft,
    Action RunFinalWrites);

public enum WorkspaceClosingDecision { Exit, Stay }

private sealed class ClosingAttempt
{
    public required WorkspaceOperationToken Token { get; init; }
    public bool Committed { get; set; }
}

private ClosingAttempt? _closingAttempt;
private bool _exitCommitted;

public WorkspaceClosingDecision HandleClosing(Window? owner, WorkspaceClosingHooks hooks)
{
    if (_exitCommitted) return WorkspaceClosingDecision.Exit;
    if (_closingAttempt is { Committed: false }) return WorkspaceClosingDecision.Stay;
    if (State != WorkspaceOperation.Idle) return WorkspaceClosingDecision.Stay;

    var attempt = new ClosingAttempt
    {
        Token = new WorkspaceOperationToken(++_generation, CancellationToken.None),
    };
    _closingAttempt = attempt;
    State = WorkspaceOperation.Closing;

    if (!hooks.ConfirmExitRisks()) { EndClosingAttempt(attempt); return WorkspaceClosingDecision.Stay; }
    if (!hooks.FlushScriptDraft()) { EndClosingAttempt(attempt); return WorkspaceClosingDecision.Stay; }

    if (_session.IsDirty)
    {
        var choice = _closePrompt.Ask(
            "保存工作区", "工作区有未保存的布局修改。\n\n保存 / 放弃 / 取消？", owner);
        if (choice == WorkspaceCloseChoice.Cancel)
        {
            EndClosingAttempt(attempt);
            return WorkspaceClosingDecision.Stay;
        }
        if (choice == WorkspaceCloseChoice.Save)
        {
            var saved = SaveCore(attempt.Token);
            if (!saved.Ok)
            {
                EndClosingAttempt(attempt);
                return WorkspaceClosingDecision.Stay;
            }
        }
        // Discard：不写 workspace，也不执行旧 SaveLayout。
    }

    try
    {
        hooks.RunFinalWrites();
    }
    catch (Exception ex)
    {
        _logger.LogWarning(ex, "workspace final writes failed; continuing exit");
    }

    attempt.Committed = true;
    _exitCommitted = true;
    State = WorkspaceOperation.Closing;
    return WorkspaceClosingDecision.Exit;
}

private void EndClosingAttempt(ClosingAttempt attempt)
{
    attempt.Token.Cancel();
    if (ReferenceEquals(_closingAttempt, attempt)) _closingAttempt = null;
    State = WorkspaceOperation.Idle;
}
```

`SaveCore` 内 token 检查（Task 8 已有基础，补两处）：

- 捕获前：`if (closingToken?.IsCancelled == true) return CancelledSave();`
- `_store.Save` 前：再次检查。
- token 取消时不得改 `_currentDocument`/session。

- [ ] **Step 4: 测试辅助**

同时把三条三向提示用例补进 `WorkspaceDirtyExitTests`（复用 `ScriptedClosePrompt`）：

```csharp
[Fact]
public void Save_Choice_Writes_Workspace()
{
    var fixture = TestWorkspaceCoordinatorFixture.WithWritableTarget();
    fixture.Session.MarkDirty();
    var coordinator = fixture.Coordinator.WithClosePrompt(
        new ScriptedClosePrompt(WorkspaceCloseChoice.Save));

    var decision = coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => true, () => true, () => { }));

    decision.Should().Be(WorkspaceClosingDecision.Exit);
    File.Exists(fixture.Path).Should().BeTrue();
    fixture.Session.IsDirty.Should().BeFalse();
}

[Fact]
public void Discard_Does_Not_Write_Workspace()
{
    var fixture = TestWorkspaceCoordinatorFixture.WithWritableTarget();
    fixture.Session.MarkDirty();
    var coordinator = fixture.Coordinator.WithClosePrompt(
        new ScriptedClosePrompt(WorkspaceCloseChoice.Discard));

    coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => true, () => true, () => { }))
        .Should().Be(WorkspaceClosingDecision.Exit);

    File.Exists(fixture.Path).Should().BeFalse("Discard 不写 workspace");
    fixture.Session.IsDirty.Should().BeTrue("放弃不等于保存成功");
}

[Fact]
public void Cancel_Does_Not_Exit()
{
    var fixture = TestWorkspaceCoordinatorFixture.WithWritableTarget();
    fixture.Session.MarkDirty();
    var coordinator = fixture.Coordinator.WithClosePrompt(
        new ScriptedClosePrompt(WorkspaceCloseChoice.Cancel));

    coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => true, () => true, () => { }))
        .Should().Be(WorkspaceClosingDecision.Stay);

    File.Exists(fixture.Path).Should().BeFalse();
    coordinator.State.Should().Be(WorkspaceOperation.Idle);
}
```

`ScriptedClosePrompt`：

```csharp
internal sealed class ScriptedClosePrompt(
    WorkspaceCloseChoice choice, Action? onAsk = null) : IWorkspaceClosePrompt
{
    public WorkspaceCloseChoice Ask(string title, string message, Window? owner)
    {
        onAsk?.Invoke();
        return choice;
    }
}
```

`WithClosePrompt`/`SetStateForTest`/`SetCurrentDocumentForTest` 为 `internal` 测试方法。

- [ ] **Step 5: 运行测试，确认通过**

Run 同 Step 2。Expected: PASS。

- [ ] **Step 6: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspaceCoordinator.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCoordinatorTests.cs
git commit -m "feat(workspace): add exactly-once closing pipeline with save/discard/cancel"
```

---

## Task 12: 旧布局纯映射 `LegacyWorkspaceImporter`

**Files:**
- Modify: `src/PeakCan.Host.App/Workspace/Wpf/LegacyLayoutMigration.cs`
- Create: `src/PeakCan.Host.App/Workspace/Layout/LegacyWorkspaceImporter.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceImportTests.cs`

**Interfaces:**
- Produces:
  - `LegacyLayoutMigration.TryGetRootRightPanelRatio(DockNode? root, WorkspaceViewRegistry registry, out double ratio) -> bool`
  - `LegacyImportContext(WorkspaceViewRegistry Registry, double TotalWidth, IReadOnlyDictionary<char, string> MainTabKeyToViewTypeId, IReadOnlyList<string> MainTabViewTypeIds, IReadOnlyList<string> RightTabViewTypeIds)`
  - `LegacyImportResult(WorkspaceDocument Document, IReadOnlyList<string> Warnings)`
  - `LegacyWorkspaceImporter.Import(string layoutJson, string windowStateJson, LegacyImportContext context) -> LegacyImportResult`
  - `LegacyImportException(WorkspaceLoadError Error, string Message)`
- Consumes: `DockModel.Deserialize`、`InstanceTypeMap.Deserialize`、`WorkspaceDocument`。

- [ ] **Step 1: 写失败测试（右栏比例与视图集合）**

`WorkspaceImportTests.cs`：

```csharp
public sealed class WorkspaceImportTests
{
    private static WorkspaceViewRegistry Registry()
    {
        var registry = new WorkspaceViewRegistry();
        void Add(string id, string category) => registry.Register(new ViewDescriptor(
            id, id, category, ViewCapability.ReadOnly,
            ViewInstancePolicy.Single, DefaultPlacement.Docked,
            _ => throw new NotSupportedException()));
        Add("trace", WorkspaceDockLayoutBuilder.MainCategory);
        Add("dbc", WorkspaceDockLayoutBuilder.MainCategory);
        Add("replay", WorkspaceDockLayoutBuilder.MainCategory);
        Add("send", WorkspaceDockLayoutBuilder.RightCategory);
        Add("multiframe", WorkspaceDockLayoutBuilder.RightCategory);
        Add("bench", WorkspaceDockLayoutBuilder.MainCategory);
        return registry;
    }

    private static LegacyImportContext Context(double totalWidth = 1000) => new(
        Registry(), totalWidth,
        new Dictionary<char, string> { ['T'] = "trace", ['D'] = "dbc", ['R'] = "replay" },
        ["trace", "dbc", "replay"],
        ["send"]);

    private static string Layout(string dockLayout, string? instanceTypesJson = null) => $$"""
    {
      "version":"layout/v1",
      "layout":{
        "rightPanelWidth":300,"selectedMainTab":0,"selectedRightTab":0,
        "compactTables":false,"visibleMainTabs":null,
        "dockLayout":{{JsonSerializer.Serialize(dockLayout)}},
        "instanceTypes":{{JsonSerializer.Serialize(instanceTypesJson ?? DefaultInstanceTypes())}}
      }
    }
    """;

    private static string DefaultInstanceTypes() => JsonSerializer.Serialize(new[]
    {
        new { id = "trace", type = "trace", ordinal = 1 },
        new { id = "dbc", type = "dbc", ordinal = 1 },
        new { id = "replay", type = "replay", ordinal = 1 },
        new { id = "send", type = "send", ordinal = 1 },
        new { id = "bench", type = "bench", ordinal = 1 },
        new { id = "multiframe", type = "multiframe", ordinal = 1 },
    });

    private static string DockJson(string root) => $$"""
    {"root":{{root}},"floating":[]}
    """;

    [Fact]
    public void Import_RootRatio_Wins_Over_LegacyWidth()
    {
        // 根比例 0.6（右栏 = 0.4）、后代比例 0.9、legacy 像素宽度 300/1000 = 0.3。
        // 三者必须互不相同，断言采用根比例。
        var dock = """
        {
          "root":{
            "kind":"split","orientation":"Horizontal","ratio":0.6,
            "first":{"kind":"split","orientation":"Vertical","ratio":0.9,
              "first":{"kind":"leaf","viewInstanceId":"trace"},
              "second":{"kind":"leaf","viewInstanceId":"dbc"}},
            "second":{"kind":"leaf","viewInstanceId":"send"}
          },
          "floating":[]
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock), """{"version":"window-state/v1","windows":{}}""", Context());

        result.Warnings.Should().NotContain("Import_RightPanelRatioUnresolved");
        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        var split = root.Should().BeOfType<DockSplit>().Which;
        split.Ratio.Should().BeApproximately(0.6, 0.0001,
            "根分屏比例是权威，legacy 像素宽度不得覆盖");
    }

    [Fact]
    public void Import_NonRootSplit_Not_Used()
    {
        // 根不是 main|right；后代里有一个 main|right 分屏，递归算法会误选它。
        var dock = """
        {
          "root":{
            "kind":"split","orientation":"Vertical","ratio":0.5,
            "first":{"kind":"split","orientation":"Horizontal","ratio":0.2,
              "first":{"kind":"leaf","viewInstanceId":"trace"},
              "second":{"kind":"leaf","viewInstanceId":"send"}},
            "second":{"kind":"leaf","viewInstanceId":"dbc"}
          },
          "floating":[]
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock), """{"version":"window-state/v1","windows":{}}""", Context());

        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        root.As<DockSplit>().Ratio.Should().BeApproximately(0.5, 0.0001,
            "非根分屏不参与右栏宽度映射");
        result.Warnings.Should().Contain("Import_RightPanelRatioUnresolved");
    }

    [Fact]
    public void Import_Width_Fallback_Uses_Concrete_Ratio()
    {
        // 像素→比例的权威换算必须有具体数值断言，不能只断言“非零”。
        LegacyLayoutMigration.RightPanelWidthToRatio(300, 1000)
            .Should().BeApproximately(0.3, 0.0001);

        // 旧停靠树根不是 main|right 时，比例无法落地到文档；必须 warning，不得写 0。
        var dock = DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""");
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock), """{"version":"window-state/v1","windows":{}}""", Context(totalWidth: 1000));
        result.Warnings.Should().Contain("Import_RightPanelRatioUnresolved");
    }

    [Fact]
    public void Import_InstanceTypes_Missing_Mapping_Drops_Node_With_Warning()
    {
        var dock = """
        {
          "root":{"kind":"split","orientation":"Horizontal","ratio":0.5,
            "first":{"kind":"leaf","viewInstanceId":"trace"},
            "second":{"kind":"leaf","viewInstanceId":"ghost"}},
          "floating":[]
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(dock), """{"version":"window-state/v1","windows":{}}""", Context());

        result.Warnings.Should().Contain("Import_InstanceTypeMissing:ghost");
        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        root.Should().BeOfType<DockLeaf>().Which.ViewInstanceId.Should().Be("trace",
            "缺映射的节点必须递归移除并折叠空容器，不得用 id 猜 type");
        result.Document.Views.Should().NotContain(v => v.InstanceId == "ghost");
    }

    [Fact]
    public void Import_Extra_InstanceTypes_Become_Hidden()
    {
        var layout = Layout(
            DockJson("""{"kind":"leaf","viewInstanceId":"trace"}"""),
            instanceTypesJson:
            """[{"id":"trace","type":"trace","ordinal":1},{"id":"replay","type":"replay","ordinal":1}]""");
        var result = LegacyWorkspaceImporter.Import(
            layout, """{"version":"window-state/v1","windows":{}}""", Context());

        var replay = result.Document.Views.Single(v => v.InstanceId == "replay");
        replay.Lifecycle.Should().Be(WorkspaceLifecycle.Hidden);
        replay.State.Should().BeEquivalentTo(new JsonObject());
    }

    [Fact]
    public void Import_VisibleMainTabs_Mixed_Valid_Unknown_Applies_Valid()
    {
        var dock = """
        {
          "root":{"kind":"tabs","viewInstanceIds":["trace","dbc","replay"],"activeIndex":0},
          "floating":[]
        }
        """;
        var layout = Layout(dock).Replace("\"visibleMainTabs\":null", "\"visibleMainTabs\":\"TZ\"");
        var result = LegacyWorkspaceImporter.Import(
            layout, """{"version":"window-state/v1","windows":{}}""", Context());

        result.Warnings.Should().Contain("Import_VisibleMainTabUnknown:Z");
        var root = DockNodeJson.Parse(result.Document.DockTree.Root!);
        root.As<DockLeaf>().ViewInstanceId.Should().Be("trace",
            "隐藏 dbc/replay 后只剩一个 tab，DockModel 会折叠成 leaf；未知 key 只警告，有效 key 仍应用");
        result.Document.Views.Single(v => v.InstanceId == "dbc").Lifecycle
            .Should().Be(WorkspaceLifecycle.Hidden);
        result.Document.Views.Single(v => v.InstanceId == "replay").Lifecycle
            .Should().Be(WorkspaceLifecycle.Hidden);
    }

    [Fact]
    public void Import_SelectedMainTab_Wins_Over_RightTab_When_Both_Valid()
    {
        var dock = """
        {
          "root":{"kind":"split","orientation":"Horizontal","ratio":0.5,
            "first":{"kind":"leaf","viewInstanceId":"trace"},
            "second":{"kind":"leaf","viewInstanceId":"send"}},
          "floating":[]
        }
        """;
        var layout = Layout(dock)
            .Replace("\"selectedMainTab\":0", "\"selectedMainTab\":0")
            .Replace("\"selectedRightTab\":0", "\"selectedRightTab\":0");
        var result = LegacyWorkspaceImporter.Import(
            layout, """{"version":"window-state/v1","windows":{}}""", Context());

        result.Document.DockTree.ActiveViewInstanceId.Should().Be("trace",
            "两者都有效时以 selectedMainTab 为准");
    }

    [Fact]
    public void Import_CompactTables_Maps_To_LayoutPreferences()
    {
        var layout = Layout(
            DockJson("""{"kind":"leaf","viewInstanceId":"trace"}"""))
            .Replace("\"compactTables\":false", "\"compactTables\":true");
        var result = LegacyWorkspaceImporter.Import(
            layout, """{"version":"window-state/v1","windows":{}}""", Context());

        result.Document.LayoutPreferences!.CompactTables.Should().BeTrue();
    }

    [Fact]
    public void Import_MultiFrame_BenchPanel_WindowState_Becomes_Single_View_Floating_Groups()
    {
        var windowState = """
        {
          "version":"window-state/v1",
          "windows":{
            "MultiFrame":{"left":10,"top":20,"width":800,"height":600,"state":"Normal"},
            "BenchPanel":{"left":30,"top":40,"width":900,"height":700,"state":"Normal"},
            "AppShell":{"left":0,"top":0,"width":1280,"height":720,"state":"Normal"}
          }
        }
        """;
        var result = LegacyWorkspaceImporter.Import(
            Layout(DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")),
            windowState, Context());

        result.Document.DockTree.FloatingWindows.Should().HaveCount(2);
        var multiframe = result.Document.DockTree.FloatingWindows
            .Single(w => DockNodeJson.Parse(w.Layout).As<DockLeaf>().ViewInstanceId == "multiframe");
        multiframe.Left.Should().Be(10);
        result.Document.DockTree.FloatingWindows.Should().NotContain(w =>
            DockNodeJson.Parse(w.Layout).As<DockLeaf>().ViewInstanceId == "trace");
    }
}
```

- [ ] **Step 2: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceImportTests"`

Expected: FAIL（导入器不存在）。

- [ ] **Step 3: 加根比例 API**

`LegacyLayoutMigration`：

```csharp
/// <summary>只匹配整窗根分屏；不使用递归 TryGetRightPanelRatio（那会误选后代分屏）。</summary>
public static bool TryGetRootRightPanelRatio(
    DockNode? root, WorkspaceViewRegistry registry, out double ratio)
{
    ratio = 0;
    if (root is not DockSplit split || !IsMainRightSplit(split, registry)) return false;
    ratio = 1 - split.Ratio;
    return true;
}
```

- [ ] **Step 4: 实现纯导入器**

`LegacyWorkspaceImporter.Import` 按以下顺序（必须固定，不得重排）：

1. **校验版本**：`layoutJson` 根对象 `version == "layout/v1"`，`windowStateJson` 根对象 `version == "window-state/v1"`；不符 → `LegacyImportException(Corrupt)`。JSON 解析失败同。
2. **解析 layout**：`layout.dockLayout` 非空 → `DockModel.Deserialize`；异常 → `LegacyImportException(Corrupt)`。
3. **实例类型映射**：`InstanceTypeMap.Deserialize(layout.instanceTypes)`；构建 `id -> type`。
4. **视图集合**：
   - 从 `model.Root` 与 legacy `floating` 收集 id（`DockModel` 遍历）。
   - 树内 id 缺映射 → `model.Close(id)`（会同时从 root/floating 移除并折叠）；`Warnings.Add("Import_InstanceTypeMissing:<id>")`。
   - `instanceTypes` 中不在树内的 id → hidden 条目。
   - 树内 id → visible 条目；`type` 用映射值。
   - 条目顺序：树内先序（root 深度优先，然后 legacy floating），再补 hidden（按 id 排序）。
5. **visibleMainTabs**：
   - null/空串 → 全部可见。
   - 遍历字符；`context.MainTabKeyToViewTypeId` 无此 key → `Warnings.Add("Import_VisibleMainTabUnknown:<char>")`，继续。
   - 主区视图中，**key 不在 `visibleMainTabs` 集合内**且该视图当前是 visible → `model.Close(id)`，条目 lifecycle 改 hidden。
   - 子集内的视图保持 visible；右栏视图不受影响（用 registry descriptor.Category 判断）。
   - 未知 key → warning 并继续应用其余有效 key，不整体回退。
6. **selected tab**：
   - `mainIndex` 在 `context.MainTabViewTypeIds` 范围内 → typeId → 找到文档中 lifecycle visible 且类型匹配的条目 → 候选。
   - 候选不在 root/floating（已被隐藏）→ 视为无效，再用 rightIndex。
   - `rightIndex` 同理（`RightTabViewTypeIds`）。
   - 都无效 → null。
7. **右栏比例**：
   - 若 `TryGetRootRightPanelRatio(model.Root, registry, out var rootRatio)` → `ApplyRightPanelRatio(model, registry, rootRatio)`（把右栏占比写回根分屏）。
   - 否则 `ratio = RightPanelWidthToRatio(layout.rightPanelWidth, context.TotalWidth)`；`ApplyRightPanelRatio` 返回 false → `Warnings.Add("Import_RightPanelRatioUnresolved")`。
8. **preferences**：`new WorkspaceLayoutPreferences(layout.compactTables, null)`。
9. **window-state 浮动组**：
   - `MultiFrame` / `BenchPanel` 键存在且几何可用 → 单视图 `FloatingWindowGroup`，`DockLeaf("multiframe")`/`DockLeaf("bench")`；对应视图条目若不存在则补 **visible** 条目（单实例 id = type），若已存在则把 lifecycle 改为 visible。**不能补 hidden**——hidden 不得出现在浮动窗口里，否则导入后重读必 `Corrupt`。
   - `TraceViewer` 键忽略（8a 已退役）。
   - `AppShell` 忽略。
10. **保留区空值**：`Resources=[]`、`SessionBindings=[]`、`SharedEvidence=null`、`TimeCursor=null`、`LinkGroups=[]`、`FollowOptions={}`。
11. **文档**：`SchemaVersion=1`、`Name="导入的布局"`、`CreatedWith=null`、`OriginPath=null`、`RawEnvelope=null`。
12. `DockTree`：root JSON（null 允许）、active id、浮动组 JSON（`DockNodeJson.Write`）。

- [ ] **Step 5: 运行测试，确认通过**

Run 同 Step 2。Expected: PASS。

- [ ] **Step 6: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Wpf/LegacyLayoutMigration.cs \
        src/PeakCan.Host.App/Workspace/Layout/LegacyWorkspaceImporter.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceImportTests.cs
git commit -m "feat(workspace): map legacy layout and window state into workspace document"
```

---

## Task 13: 默认路径、最近工作区、导入服务与旧 Store 停写

**Files:**
- Create: `src/PeakCan.Host.App/Workspace/Layout/WorkspacePaths.cs`
- Create: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceRecentStore.cs`
- Create: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceImportService.cs`
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceFileStore.cs`（`SaveNew`）
- Modify: `src/PeakCan.Host.App/Workspace/Layout/WorkspaceStore.cs`（`SaveNew`）
- Modify: `src/PeakCan.Host.App/Services/Ui/WindowStateStore.cs`（`Remove`）
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceRecentTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceImportTests.cs`（IO/仲裁）
- Test: `tests/PeakCan.Host.App.Tests/Services/Ui/WindowStateStoreTests.cs`

**Interfaces:**
- Produces:
  - `WorkspacePaths(DefaultWorkspace, Recent, ImportMarker, LegacyLayout, LegacyWindowState)` + `WorkspacePaths.Default`
  - `WorkspaceRecentStore : IWorkspaceRecentSink`：`Entries`、`Load()`、`Add(string)`、`Clear()`、`Save()`
  - `WorkspaceImportPromptChoice { Retry, Skip }`、`IWorkspaceImportPrompt.Ask(...)`
  - `WorkspaceStartupResolution(WorkspaceDocument? Document, string? Path, bool Imported, WorkspaceLoadError? Error, string? Message, IReadOnlyList<string> Warnings)`
  - `WorkspaceImportService(WorkspacePaths paths, WorkspaceFileStore files, WorkspaceStore store, IWorkspaceImportPrompt prompt, Func<LegacyImportContext> importContext, ILogger logger)`
  - `WorkspaceImportService.Resolve(string? explicitPath, Window? owner) -> WorkspaceStartupResolution`
  - `WorkspaceFileStore.SaveNew(string path, string json)`、`WorkspaceStore.SaveNew(WorkspaceDocument, string path)`
  - `WindowStateStore.Remove(WindowKey key)`
- Consumes: Task 12 导入器、Task 3 Store。

- [ ] **Step 1: 写失败测试（最近工作区）**

`WorkspaceRecentTests.cs`：

```csharp
public sealed class WorkspaceRecentTests
{
    [Fact]
    public void RecentWorkspaces_Caps_At_Ten_Deduplicates_And_Preserves_Order()
    {
        var dir = Directory.CreateTempSubdirectory();
        var path = Path.Combine(dir.FullName, "recent.json");
        var store = new WorkspaceRecentStore(path);

        for (var i = 0; i < 10; i++) store.Add($"ws{i}.pcworkspace.json");
        store.Add("ws5.pcworkspace.json"); // 重复项提前
        store.Add("ws10.pcworkspace.json"); // 第 11 条淘汰最旧

        store.Entries.Should().HaveCount(10);
        store.Entries[0].Should().Be("ws10.pcworkspace.json");
        store.Entries[1].Should().Be("ws5.pcworkspace.json");
        store.Entries.Should().NotContain("ws0.pcworkspace.json");

        var reloaded = new WorkspaceRecentStore(path);
        reloaded.Load();
        reloaded.Entries.Should().Equal(store.Entries, "顺序必须稳定落盘");
    }

    [Fact]
    public void Clear_Removes_All_Entries()
    {
        var store = new WorkspaceRecentStore(
            Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"));
        store.Add("a");
        store.Clear();
        store.Entries.Should().BeEmpty();
    }
}
```

- [ ] **Step 2: 写失败测试（启动决策表与文件保护）**

在 `WorkspaceImportTests` 追加。先建帮助器：

```csharp
private sealed class FixedPrompt(WorkspaceImportPromptChoice choice) : IWorkspaceImportPrompt
{
    public int Calls { get; private set; }
    public WorkspaceImportPromptChoice Ask(string title, string message, Window? owner)
    {
        Calls++;
        return choice;
    }
}

private static (WorkspaceImportService Service, WorkspacePaths Paths, string Dir) NewImportService(
    WorkspaceFileStore? files = null, IWorkspaceImportPrompt? prompt = null)
{
    var dir = Directory.CreateTempSubdirectory().FullName;
    var paths = new WorkspacePaths(
        Path.Combine(dir, "default.pcworkspace.json"),
        Path.Combine(dir, "recent.json"),
        Path.Combine(dir, "import.json"),
        Path.Combine(dir, "layout.json"),
        Path.Combine(dir, "window-state.json"));
    var store = new WorkspaceStore(files ?? new WorkspaceFileStore());
    var service = new WorkspaceImportService(
        paths, files ?? new WorkspaceFileStore(), store,
        prompt ?? new FixedPrompt(WorkspaceImportPromptChoice.Skip),
        () => Context(),
        NullLogger<WorkspaceImportService>.Instance);
    return (service, paths, dir);
}
```

用例：

```csharp
[Fact]
public void Legacy_Missing_Both_Starts_Silent_Untitled()
{
    var (service, _, _) = NewImportService();
    var result = service.Resolve(explicitPath: null, owner: null);
    result.Document.Should().BeNull();
    result.Error.Should().BeNull();
    result.Imported.Should().BeFalse();
}

[Fact]
public void DefaultWorkspace_Invalid_Is_Not_Overwritten_And_No_Import()
{
    var (service, paths, _) = NewImportService();
    var invalid = Encoding.UTF8.GetBytes("""{"format":"peakcan-workspace","schemaVersion":1,"views":[]}""");
    File.WriteAllBytes(paths.DefaultWorkspace, invalid);
    File.WriteAllText(paths.LegacyLayout, Layout(
        DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")));

    var result = service.Resolve(null, null);

    result.Document.Should().BeNull();
    result.Error.Should().NotBeNull();
    File.ReadAllBytes(paths.DefaultWorkspace).Should().Equal(invalid, "默认工作区损坏时不得覆盖或导入");
}

[Fact]
public void Import_ExistingValidWorkspace_Wins()
{
    var (service, paths, _) = NewImportService();
    var existing = Encoding.UTF8.GetBytes("""
    {"format":"peakcan-workspace","schemaVersion":1,"name":"existing","views":[],
     "dockTree":{"root":null,"floatingWindows":[]}}
    """);
    File.WriteAllBytes(paths.DefaultWorkspace, existing);
    File.WriteAllText(paths.LegacyLayout, Layout(
        DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")));
    File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");

    var result = service.Resolve(null, null);

    result.Document!.Name.Should().Be("existing");
    result.Imported.Should().BeFalse();
    File.ReadAllBytes(paths.DefaultWorkspace).Should().Equal(existing,
        "已有有效工作区时以工作区为准，即使导入标记丢失也不重导");
}

[Fact]
public void Explicit_Path_Failure_Does_Not_Fall_Back_To_Default_Or_Import()
{
    var (service, paths, _) = NewImportService();
    File.WriteAllText(paths.DefaultWorkspace, "{}");
    var missing = Path.Combine(Path.GetDirectoryName(paths.DefaultWorkspace)!, "missing.json");

    var result = service.Resolve(missing, null);

    result.Document.Should().BeNull();
    result.Error.Should().Be(WorkspaceLoadError.Missing);
    File.ReadAllText(paths.DefaultWorkspace).Should().Be("{}");
}

[Fact]
public void Import_OldFiles_Bytes_Unchanged()
{
    var (service, paths, _) = NewImportService();
    var layout = Layout(DockJson("""{"kind":"leaf","viewInstanceId":"trace"}"""));
    var window = """{"version":"window-state/v1","windows":{}}""";
    File.WriteAllText(paths.LegacyLayout, layout);
    File.WriteAllText(paths.LegacyWindowState, window);
    var layoutHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(paths.LegacyLayout)));
    var windowHash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(paths.LegacyWindowState)));

    var result = service.Resolve(null, null);

    result.Imported.Should().BeTrue();
    Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(paths.LegacyLayout))).Should().Be(layoutHash);
    Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(paths.LegacyWindowState))).Should().Be(windowHash);
    File.Exists(paths.LegacyLayout).Should().BeTrue("旧文件只作为导入源，不删除");
}

[Fact]
public void Import_SecondStart_Idempotent()
{
    var (service, paths, _) = NewImportService();
    File.WriteAllText(paths.LegacyLayout, Layout(
        DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")));
    File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");
    service.Resolve(null, null).Imported.Should().BeTrue();
    var firstBytes = File.ReadAllBytes(paths.DefaultWorkspace);

    var second = service.Resolve(null, null);

    second.Imported.Should().BeFalse();
    second.Document.Should().NotBeNull();
    File.ReadAllBytes(paths.DefaultWorkspace).Should().Equal(firstBytes);
}

[Fact]
public void Legacy_Unreadable_Prompts_Once_And_Keeps_Files()
{
    var prompt = new FixedPrompt(WorkspaceImportPromptChoice.Skip);
    var (service, paths, _) = NewImportService(prompt: prompt);
    var corrupt = Encoding.UTF8.GetBytes("""{"version":"layout/v1","layout":""");
    File.WriteAllBytes(paths.LegacyLayout, corrupt);
    File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");

    var result = service.Resolve(null, null);

    prompt.Calls.Should().Be(1, "每次启动最多提示一次");
    result.Document.Should().BeNull();
    result.Warnings.Should().Contain("Import_Skipped");
    File.ReadAllBytes(paths.LegacyLayout).Should().Equal(corrupt);
    File.Exists(paths.ImportMarker).Should().BeTrue();
    File.ReadAllText(paths.ImportMarker).Should().Contain("\"skipped\":true");
}
```

`SaveNew` 并发创建与步骤 4 失败用例（用文件系统替换）放同一任务：

```csharp
[Fact]
public void Import_Write_Failure_Removes_New_Target_And_No_Marker()
{
    var (service, paths, _) = NewImportService(files: new WriteFailingFileSystem(
        fileNameSuffix: "default.pcworkspace.json"));
    File.WriteAllText(paths.LegacyLayout, Layout(
        DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")));
    File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");

    var result = service.Resolve(null, null);

    result.Document.Should().BeNull();
    File.Exists(paths.ImportMarker).Should().BeFalse();
    File.Exists(paths.DefaultWorkspace).Should().BeFalse("写入失败不得留下半成品");
}

[Fact]
public void Import_MarkerWriteFailure_KeepsWorkspaceAndWarns()
{
    var (service, paths, _) = NewImportService(files: new WriteFailingFileSystem(
        fileNameSuffix: "workspace-import.json"));
    File.WriteAllText(paths.LegacyLayout, Layout(
        DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")));
    File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");

    var result = service.Resolve(null, null);

    result.Document.Should().NotBeNull("marker 是辅助审计信息，写失败不得回滚有效工作区");
    result.Imported.Should().BeTrue();
    result.Warnings.Should().Contain("ImportMarkerWriteFailed");
    File.Exists(paths.DefaultWorkspace).Should().BeTrue();
}

[Fact]
public void Import_Step4_Failure_No_Marker()
{
    var (service, paths, _) = NewImportService(files: new CorruptAfterWriteFileSystem());
    File.WriteAllText(paths.LegacyLayout, Layout(
        DockJson("""{"kind":"leaf","viewInstanceId":"trace"}""")));
    File.WriteAllText(paths.LegacyWindowState, """{"version":"window-state/v1","windows":{}}""");

    var result = service.Resolve(null, null);

    result.Document.Should().BeNull();
    File.Exists(paths.ImportMarker).Should().BeFalse("步骤 4 失败不得写 marker");
    File.Exists(paths.DefaultWorkspace).Should().BeFalse("本次新建的目标必须删除");
}
```

`CorruptAfterWriteFileSystem`：`WriteAllBytes` 正常；`ReadAllBytes` 对默认工作区返回 `"{broken"`，其它委托真实 FS。

`WriteFailingFileSystem`：读/存在性/删除委托真实 FS；`WriteAllBytes` 对以指定后缀结尾的路径抛 `IOException`；`Move` 不会被执行（写入已失败）。

- [ ] **Step 3: 写失败测试（WindowStateStore 过滤）**

```csharp
[Fact]
public async Task Remove_Drops_Migrated_Keys_And_Persists_AppShell_Only()
{
    var path = NewPath();
    File.WriteAllText(path, """
    {
      "version":"window-state/v1",
      "windows":{
        "AppShell":{"left":0,"top":0,"width":1280,"height":720,"state":"Normal"},
        "MultiFrame":{"left":1,"top":2,"width":800,"height":600,"state":"Normal"},
        "BenchPanel":{"left":3,"top":4,"width":900,"height":700,"state":"Normal"}
      }
    }
    """);
    var store = NewStore(path);
    await store.LoadAsync(CancellationToken.None);

    store.Remove(WindowKey.MultiFrame);
    store.Remove(WindowKey.BenchPanel);
    store.Set(WindowKey.AppShell, new WindowStateDto(10, 20, 1000, 800, "Normal"));

    var json = File.ReadAllText(path);
    json.Should().Contain("AppShell");
    json.Should().NotContain("MultiFrame");
    json.Should().NotContain("BenchPanel");
}
```

- [ ] **Step 4: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceRecentTests|FullyQualifiedName~WorkspaceImportTests|FullyQualifiedName~WindowStateStoreTests"`

Expected: FAIL（类型/方法不存在）。

- [ ] **Step 5: 实现路径与 MRU**

`WorkspacePaths.Default` 用 `Environment.SpecialFolder.ApplicationData` + `PeakCan.Host`。

`WorkspaceRecentStore`：

```csharp
public sealed class WorkspaceRecentStore : IWorkspaceRecentSink
{
    private readonly string _path;
    private readonly List<string> _entries = [];
    public WorkspaceRecentStore(string path) => _path = path;
    public IReadOnlyList<string> Entries => _entries;

    public void Load()
    {
        _entries.Clear();
        if (!File.Exists(_path)) return;
        try
        {
            var json = JsonNode.Parse(File.ReadAllText(_path));
            foreach (var entry in json?["entries"]?.AsArray() ?? [])
                if (entry?.GetValue<string>() is { Length: > 0 } path) _entries.Add(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // 损坏的 MRU 不是致命错误：从空列表开始，下一次保存覆盖。
        }
    }

    public void Add(string path)
    {
        _entries.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        _entries.Insert(0, path);
        while (_entries.Count > 10) _entries.RemoveAt(_entries.Count - 1);
        Save();
    }

    public void Clear() { _entries.Clear(); Save(); }

    public void Save()
    {
        var json = new JsonObject {
            ["schemaVersion"] = 1,
            ["entries"] = new JsonArray(_entries.Select(p => (JsonNode)p!).ToArray()),
        };
        var tmp = _path + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllText(tmp, json.ToJsonString(), new UTF8Encoding(false));
        File.Move(tmp, _path, overwrite: true);
    }
}
```

- [ ] **Step 6: 实现 `SaveNew` 与导入服务**

`WorkspaceFileStore.SaveNew`：与 `Save` 相同的串行化/tmp，但用 `File.Move(tmp, path, overwrite: false)`；目标已存在 → 返回 `Kind=WorkspaceFileError.AlreadyExists` + `Error="target exists"`，绝不覆盖。`WorkspaceStore.SaveNew` 序列化后调用。

导入服务对旧文件读取、默认工作区写入、marker 写入都走注入的 `WorkspaceFileStore`/`IWorkspaceFileSystem`（不要直接 `File.*`），否则步骤 4/marker 失败测试无法注入。`Resolve` 按 spec §5.4 决策表逐条实现：

```csharp
public WorkspaceStartupResolution Resolve(string? explicitPath, Window? owner)
{
    if (!string.IsNullOrWhiteSpace(explicitPath))
        return LoadExplicit(explicitPath);

    if (File.Exists(_paths.DefaultWorkspace) || Directory.Exists(_paths.DefaultWorkspace))
        return LoadDefaultExisting();

    if (WasSkipped()) return Untitled();

    if (!File.Exists(_paths.LegacyLayout) && !File.Exists(_paths.LegacyWindowState))
        return Untitled();

    return TryImport(owner);
}
```

- `LoadExplicit`：`_store.Load`；成功返回；失败返回 error，**不**回退。
- `LoadDefaultExisting`：`_store.Load`；成功返回；失败返回 error（原字节不动），warning `DefaultWorkspaceInvalid`。
- `WasSkipped`：marker JSON `skipped == true`。
- `TryImport`：
  1. 读取旧文件字节（缺失视为空）；解析失败/版本不符/超限 → `PromptRetryOrSkip`；Skip → 写 marker skipped → Untitled + warning。
  2. `LegacyWorkspaceImporter.Import`；异常 → 同上。
  3. 目标存在（检查后并发创建）：`SaveNew` 返回 `AlreadyExists` → 重新走 `LoadDefaultExisting`（不得覆盖）。
  4. `_store.SaveNew(document, default)`；失败 → 若本次创建则删除目标；不写 marker；返回 error。
  5. 重新 `_store.Load(default)`；失败 → 删除本次新建目标；不写 marker；返回 error。
  6. 写 marker `{schemaVersion:1, importedAt, sourcePaths:[...], workspacePath, skipped:false}`；失败 → warning `ImportMarkerWriteFailed`，工作区保留。
  7. 返回 document/path/imported=true。
- 旧文件字节保护：只在导入操作前后比较；服务不写旧文件。
- “每次启动最多一次提示”：`Resolve` 只调用一次 `Prompt`。

- [ ] **Step 7: `WindowStateStore.Remove`**

```csharp
public void Remove(WindowKey key)
{
    if (_windows.Remove(key.ToString())) Persist();
}
```

- [ ] **Step 8: 运行测试，确认通过**

Run 同 Step 4。Expected: PASS。

- [ ] **Step 9: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/Workspace/Layout/WorkspacePaths.cs \
        src/PeakCan.Host.App/Workspace/Layout/WorkspaceRecentStore.cs \
        src/PeakCan.Host.App/Workspace/Layout/WorkspaceImportService.cs \
        src/PeakCan.Host.App/Workspace/Layout/WorkspaceFileStore.cs \
        src/PeakCan.Host.App/Workspace/Layout/WorkspaceStore.cs \
        src/PeakCan.Host.App/Services/Ui/WindowStateStore.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceRecentTests.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceImportTests.cs \
        tests/PeakCan.Host.App.Tests/Services/Ui/WindowStateStoreTests.cs
git commit -m "feat(workspace): add startup import service, recent list and legacy store retirement"
```

---

## Task 14: AppShell 启动/退出接线与真实壳 offscreen 测试

**Files:**
- Create: `src/PeakCan.Host.App/AppShell.Workspace.cs`
- Create: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/WorkspaceFlow.cs`（本任务先落 `StopAllForWorkspaceSwitchAsync`；Task 15 追加命令）
- Modify: `src/PeakCan.Host.App/AppShell.xaml.cs`
- Modify: `src/PeakCan.Host.App/App.xaml.cs`（`RunShutdownForTestAsync` 测试接缝）
- Modify: `src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs`
- Modify: `tests/PeakCan.Host.App.Tests/Composition/AppHostBuilderTests.cs`
- Modify: `tests/PeakCan.Host.App.Tests/Windows/AppShellLayoutPersistenceTests.cs`（类注释改为“legacy 回退路径”）
- Create: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceFileOffscreenTests.cs`
- Create: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceUnknownViewTests.cs`（真实宿主上的精确树路径/占位端到端）

**Interfaces:**
- Produces:
  - `WorkspaceRuntimeServices(WorkspaceStore Store, WorkspacePaths Paths, WorkspaceRecentStore Recent, WorkspaceViewStateCodecRegistry Codecs, ILogger<WorkspaceCoordinator> Logger)`
  - `AppShell.WorkspaceRuntime { get; set; }`
  - `AppShell.WorkspaceCoordinator { get; }`（internal 测试探针）
  - `AppShell.WorkspaceStartupPath { get; set; }`（internal，测试显式路径）
  - `AppShellWorkspaceAdapter : IWorkspaceShellAdapter`
  - `WpfWorkspaceClosePrompt : IWorkspaceClosePrompt`
  - `App.InvokeOnExitForTest(ExitEventArgs)`、`App.ShutdownCompletionForTest`、`App.SetHostForTest(IHost)`（真实 `OnExit` 测试接缝）
- Consumes: Task 8–13 全部协调器/导入/Store。

- [ ] **Step 1: 写失败测试（组合根与旧路径隔离）**

`AppHostBuilderTests` 增加：

```csharp
[Fact]
public void Production_AppShell_Has_Workspace_Runtime()
{
    // AppShell 是 WPF Window，必须在 STA 上解析；普通 xUnit 线程会抛 STA 异常。
    RunSta(() =>
    {
        using var host = new AppHostBuilder().Build();
        var shell = host.Services.GetRequiredService<AppShell>();

        shell.WorkspaceRuntime.Should().NotBeNull(
            "生产组合根必须注入工作区运行时，否则会静默回退旧 layout.json 路径");
        shell.WorkspaceRuntime!.Store.Should().NotBeNull();
        shell.WorkspaceRuntime.Recent.Should().NotBeNull();
    });
}
```

- [ ] **Step 2: 写失败测试（真实壳 offscreen）**

`WorkspaceFileOffscreenTests` 类骨架：

```csharp
[Collection(WpfAppTestCollection.Name)]
public sealed class WorkspaceFileOffscreenTests
{
    private static void RunSta(Action body)
        => LeakedApplicationReset.RunWithTokenResources(body);

    private static (AppShell Shell, WorkspaceCoordinator Coordinator, string Dir) NewShell(
        AppShellViewModel? vm = null, string? startupPath = null)
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        var paths = new WorkspacePaths(
            Path.Combine(dir, "default.pcworkspace.json"),
            Path.Combine(dir, "recent.json"),
            Path.Combine(dir, "import.json"),
            Path.Combine(dir, "layout.json"),
            Path.Combine(dir, "window-state.json"));
        var store = new WorkspaceStore(new WorkspaceFileStore());
        var recent = new WorkspaceRecentStore(paths.Recent);
        var shell = new AppShell
        {
            DataContext = vm ?? AppShellViewModelTests.NewVm(),
            WorkspaceRuntime = new WorkspaceRuntimeServices(
                store, paths, recent, new WorkspaceViewStateCodecRegistry(),
                NullLogger<WorkspaceCoordinator>.Instance),
            WorkspaceStartupPath = startupPath,
        };
        return (shell, shell.WorkspaceCoordinator, dir);
    }

    [Fact]
    public void Capture_Restore_Exact_Asymmetric_Geometry()
    {
        RunSta(() =>
        {
            var layout = new WorkspaceDockTree(
                DockNodeJson.Write(new DockLeaf("trace")),
                "trace",
                [
                    new WorkspaceFloatingWindow(137.5, 83.25, 913.5, 557.25,
                        DockNodeJson.Write(new DockLeaf("traceviewer")), null),
                ],
                null);

            var first = new AvalonDockWorkspaceHost(new DockingManager());
            first.ApplyLayout(layout);
            var control = first.Manager.FloatingWindows.Single();
            control.Left = 137.5;
            control.Top = 83.25;
            control.Width = 913.5;
            control.Height = 557.25;

            var captured = first.CaptureLayout();
            var second = new AvalonDockWorkspaceHost(new DockingManager());
            second.ApplyLayout(captured);

            var restored = second.Manager.FloatingWindows.Single();
            restored.Left.Should().Be(137.5);
            restored.Top.Should().Be(83.25);
            restored.Width.Should().Be(913.5);
            restored.Height.Should().Be(557.25);
        });
    }
}
```

本任务必须落地的真实壳用例（每条都要有可观察断言）：

| # | 测试方法 | 准备 | 断言 |
|---|---|---|---|
| 1 | `Save_Then_Open_RoundTrips_Name_Instances_Split_Tab_And_Floating` | 启动壳，浮动一个视图，`SaveAs` 到临时路径，关闭壳，重新创建壳并 `WorkspaceStartupPath` 指向该文件 | 重开后：名称、视图实例集合、根 split ratio、tab 顺序/activeIndex、浮动组归属与几何逐项相等（从磁盘重新解析） |
| 2 | `Capture_Restore_Exact_Asymmetric_Geometry` | 浮动承载控件几何设为 `137.5/83.25/913.5/557.25` | 保存后重开，从 `LayoutFloatingWindowControl` 公开 DIP 属性逐项相等；禁止 `PointToScreen`/真实显示器 API |
| 3 | `TwoFloatingWindows_MultiViewTabGroup_Preserved` | 两个浮动窗口，其中一个含两个视图 Tab | 重开后两个窗口、组归属、Tab 顺序、activeIndex、几何相等 |
| 4 | `SavedFloatingSkeleton_DetachCount_Zero` | 打开带浮动组的文档 | `WorkspaceViewController.Materialize` 期间 `Detach` 计数为 0（骨架已浮动） |
| 5 | `Floating_Restore_Failure_Falls_Back_To_Default_Placement_And_Warns` | 文档浮动组几何为负/非正 | `CurrentPath==null`、`IsDirty==true`、原文件字节不变、warning 含 `FloatingWindowRestoreFailed`、回退文档可保存并重载有效 |
| 6 | `Single_View_Close_Refloats_Unaffected_Floating_Windows` | 两个浮动窗口；关闭其中一个视图 | 另一窗口仍浮动；组归属/几何/active tab 保留；`RefloatCount>=1` |
| 7 | `Bulk_Teardown_Does_Not_Refloat_Or_Recreate_Floating_Windows` | 切换工作区 teardown | `RefloatCount==0`；浮动窗口创建次数不随视图数增长 |
| 8 | `Restore_Activates_ActiveViewInstance` | 文档 `activeViewInstanceId` 指向浮动视图 | `DockHost.ActiveViewInstanceId` 等于该 id（区分主区/右区/浮动） |
| 9 | `Drag_RealDockModel_MarksDirty` | 真实修改 AvalonDock 模型（移动 anchorable） | `Session.Revision` 递增；无变化时不递增 |
| 10 | `Real_OnClosing_CleanExit_Runs_FinalWrites_And_AppExitAutoSaver` | 注入事件日志：HIL 写入、窗口几何、Trace/Replay AutoSaver、host stop | 顺序为 `OnClosing final writes → Trace → Replay → host stop` |
| 11 | `Real_OnClosing_NonIdle_Rejects_Before_Prompts` | 协调器处于 `Preparing` | `OnClosing` 不弹 ExitRisks/ScriptDraft/workspace 提示，窗口不关闭 |
| 12 | `Unknown_View_Exact_TreePath_And_TabIndex`（另加 `Unknown_View_Title_Is_TypeId`、`Unknown_View_Close_Only_Removes_Placeholder`、`Unknown_View_Save_Writes_Original_Entry`） | 文档含未知类型，位于精确 split/tab 位置 | 占位在相同父 split/子索引/tab 位置；标题为 typeId；关闭只移除占位；保存原样回写 |
| 13 | `Exit_Save_Failure_Shows_Structured_Error_In_StatusBar` | 保存路径被目录占用，退出选 Save | 状态栏含错误码与 store 诊断；Closing 取消；窗口保持打开 |
| 14 | `WorkspaceStartup_Does_Not_Restore_Legacy_Layout_When_No_Import` | 配置 WorkspaceRuntime；写旧 `layout.json` + `workspace-import.json`（`skipped:true`），默认工作区不存在 | 启动后未命名空工作区不被旧布局填充（LayoutStateStore 不参与启动）；旧文件字节不变 |

用例 2 的精确断言示例：

```csharp
var window = shell.DockHost!.GetType()
    .GetProperty("Manager")!.GetValue(shell.DockHost) as DockingManager;
var control = window!.FloatingWindows.Single();
control.Left.Should().Be(137.5);
control.Top.Should().Be(83.25);
control.Width.Should().Be(913.5);
control.Height.Should().Be(557.25);
```

**上表每一行都必须是真实的 `[Fact]` 方法**（表格里的方法名就是测试方法名），每条至少包含表中的“准备/断言”两段；不得只在表格登记、不得用类名占位。§8.3 中引用其中方法名的行（24/35/36/38/49/50/61）以这些真实方法为准。

用例 10 的 `AppShutdownHarness`：
- 不移除测试 `App` 实例、不提前 `Shutdown()`；
- `App.OnExit` 通过 `InvokeOnExitForTest` 真实触发，`await ShutdownCompletionForTest` 后断言事件顺序；`SetHostForTest` 注入带事件日志的 `IHost` 替身，不接受真实 10s 超时；
- 事件日志由 `RunShutdownAsync` 的解析器/`IHost` 替身写入。

`WorkspaceUnknownViewTests`（STA，真实 `DockingManager`）：

```csharp
[Fact]
public void Unknown_View_Exact_TreePath_And_TabIndex()
{
    RunSta(() =>
    {
        var host = new AvalonDockWorkspaceHost(new DockingManager());
        var layout = new WorkspaceDockTree(
            DockNodeJson.Write(new DockSplit(DockOrientation.Horizontal, 0.4,
                new DockLeaf("trace"),
                new DockTabs(["dbc", "vendor.future"], 1))),
            "vendor.future",
            [], null);
        host.ApplyLayout(layout);

        // 精确树路径：split 根下第二棵子树是 tabs 窗格，未知视图在索引 1。
        // 不能用 RootPanel.Children 直接取 pane（split 会先包一层 LayoutPanel）。
        var pane = host.Manager.Layout!.Descendents()
            .OfType<LayoutAnchorablePane>()
            .Single(p => p.Children.Any(c => c.ContentId == "vendor.future"));
        pane.Children.Select(c => c.ContentId).Should().Equal("dbc", "vendor.future");
        pane.SelectedContentIndex.Should().Be(1);
        host.IsViewPlaced("vendor.future").Should().BeTrue();
    });
}
```

- [ ] **Step 3: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~AppHostBuilderTests|FullyQualifiedName~WorkspaceFileOffscreenTests"`

Expected: FAIL（`WorkspaceRuntime`/offscreen 类不存在）。

- [ ] **Step 4: 实现 AppShell 工作区运行时**

`AppShell.Workspace.cs`：

```csharp
public sealed record WorkspaceRuntimeServices(
    WorkspaceStore Store,
    WorkspacePaths Paths,
    WorkspaceRecentStore Recent,
    WorkspaceViewStateCodecRegistry Codecs,
    ILogger<WorkspaceCoordinator> Logger);

public partial class AppShell
{
    public WorkspaceRuntimeServices? WorkspaceRuntime { get; set; }
    internal string? WorkspaceStartupPath { get; set; }
    internal WorkspaceCoordinator? WorkspaceCoordinator { get; private set; }
    private WorkspaceImportService? _workspaceImport;
    private WorkspaceShellAdapter? _workspaceAdapter;
    private readonly WorkspaceSession _workspaceSession = new();

    private void InitializeWorkspace()
    {
        if (WorkspaceRuntime is not { } runtime) return;
        if (_viewController is null || _viewRegistry is null)
            throw new InvalidOperationException(
                "WorkspaceRuntime 已注入但停靠控制器未初始化；禁止静默回退 legacy layout.json");

        _workspaceAdapter = new WorkspaceShellAdapter(this);
        WorkspaceCoordinator = new WorkspaceCoordinator(
            runtime.Store, new WorkspaceStoreLoader(runtime.Store), _viewRegistry,
            runtime.Codecs, _workspaceSession, _workspaceAdapter,
            new WpfWorkspaceClosePrompt(), runtime.Recent, runtime.Logger);
        runtime.Store.Registry = _viewRegistry; // 生产校验单实例 instance == type
        _workspaceImport = new WorkspaceImportService(
            runtime.Paths, new WorkspaceFileStore(), runtime.Store,
            new WpfWorkspaceImportPrompt(this),
            BuildLegacyImportContext,
            NullLogger<WorkspaceImportService>.Instance);

        // 脏源：停靠树、tab 选择、浮动窗几何、layoutPreferences 变化都要置 dirty。
        if (DockHost is AvalonDockWorkspaceHost avalon)
        {
            avalon.Manager.LayoutChanged += (_, _) => WorkspaceCoordinator?.MarkLayoutDirty();
            avalon.Manager.LayoutFloatingWindowControlCreated += (_, e) =>
            {
                e.LayoutFloatingWindowControl.LocationChanged += (_, _) => WorkspaceCoordinator?.MarkLayoutDirty();
                e.LayoutFloatingWindowControl.SizeChanged += (_, _) => WorkspaceCoordinator?.MarkLayoutDirty();
            };
            avalon.ActiveViewChanged += _ => WorkspaceCoordinator?.MarkLayoutDirty();
        }
        if (DataContext is AppShellViewModel dirtyVm)
        {
            dirtyVm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(AppShellViewModel.IsCompactTables))
                    WorkspaceCoordinator?.MarkLayoutDirty();
            };
        }
    }

    private void RewireDockSkeleton()
    {
        _skeletonSlots.Clear();
        _restoredActiveAnchorIds.Clear();
        if (DataContext is AppShellViewModel vm && _dockModel is not null)
            WireDockSkeleton(vm);
    }
}
```

`WorkspaceStoreLoader`：

```csharp
public sealed class WorkspaceStoreLoader : IWorkspaceDocumentLoader
{
    private readonly WorkspaceStore _store;
    public WorkspaceStoreLoader(WorkspaceStore store) => _store = store;
    public Task<WorkspaceLoadResult> LoadAsync(string path, CancellationToken ct)
        => Task.Run(() => _store.Load(path), ct);
}
```

`AppShellWorkspaceAdapter` 完整实现：

```csharp
private sealed class WorkspaceShellAdapter : IWorkspaceShellAdapter
{
    private readonly AppShell _shell;
    public WorkspaceShellAdapter(AppShell shell) => _shell = shell;

    public IReadOnlyList<WorkspaceLiveView> LiveViews =>
        _shell._viewController!.Allocations
            .Where(a => _shell._viewController.StateOf(a.InstanceId)
                is ViewInstanceState.Visible or ViewInstanceState.Hidden)
            .Select(a => new WorkspaceLiveView(
                a.InstanceId, a.ViewTypeId, _shell._viewController.StateOf(a.InstanceId)))
            .ToList();

    public string? ActiveViewInstanceId => _shell.DockHost?.ActiveViewInstanceId;
    public WorkspaceDockTree CaptureLayout() => _shell.DockHost!.CaptureLayout();

    public WorkspaceLayoutApplyResult ApplyLayout(WorkspaceDockTree layout)
    {
        var result = _shell.DockHost!.ApplyLayout(layout);
        _shell._dockModel = WorkspaceDockTreeFactory.ToDockModel(layout);
        _shell.RewireDockSkeleton();
        return result;
    }

    public void ApplyDefaultLayout()
    {
        var layout = WorkspaceDockLayoutBuilder.BuildWorkspaceTree(_shell._viewRegistry!);
        _shell.DockHost!.ApplyLayout(layout);
        _shell._dockModel = WorkspaceDockTreeFactory.ToDockModel(layout);
        _shell.RewireDockSkeleton();
    }

    public bool IsViewPlaced(string id) => _shell.DockHost!.IsViewPlaced(id);
    public void ResetInstances() => _shell._viewController!.ResetForWorkspaceSwitch();
    public void AdoptInstance(string id, string typeId, int ordinal)
        => _shell._viewController!.AdoptInstance(id, typeId, ordinal);

    public void Materialize(string id)
    {
        _shell._viewController!.Materialize(id);
        _shell.EnsureInstanceWiring(id);
    }

    public void Activate(string id)
    {
        if (!_shell.TryActivateMainView(id))
            throw new InvalidOperationException($"workspace activation failed for '{id}'");
    }

    public void ApplyPreferences(WorkspaceLayoutPreferences? preferences)
    {
        if (_shell.DataContext is AppShellViewModel vm && preferences?.CompactTables is { } compact)
            vm.IsCompactTables = compact;
    }

    public bool CloseView(string id) => _shell._viewController!.TryClose(
        id, _ => true, ViewClosePolicy.Remove());

    public void RegisterUnknownView(string id, string typeId)
    {
        var vm = new WorkspaceUnknownViewModel(id, typeId);
        _shell._viewController!.RegisterWorkspaceOnlyInstance(
            id, typeId, DefaultPlacement.Hidden,
            () => new ViewInstance(new WorkspaceUnknownView { DataContext = vm }, vm));
    }

    public bool ConfirmSwitch(string title, string message)
        => _shell.Prompt.Confirm(title, message, _shell);

    public Task StopAllForSwitchAsync(CancellationToken ct)
        => _shell.DataContext is AppShellViewModel vm
            ? vm.StopAllForWorkspaceSwitchAsync(ct)
            : Task.CompletedTask;

    public void RunFinalWrites()
    {
        if (_shell.DataContext is AppShellViewModel vm
            && vm.HilPanelStateStore is { } hil
            && _shell._viewController is { } vc
            && vc.StateOf("hil") is ViewInstanceState.Visible or ViewInstanceState.Hidden)
        {
            hil.Set(vm.HilPanel.CapturePanelState());
        }

        _shell.WindowStateStore?.Remove(WindowKey.MultiFrame);
        _shell.WindowStateStore?.Remove(WindowKey.BenchPanel);
        if (_shell.WindowStateStore is not null)
            WindowHostService.SaveState(_shell, WindowKey.AppShell, _shell.WindowStateStore);
    }

    public void SetBulkTeardown(bool active)
    {
        if (_shell.DockHost is AvalonDockWorkspaceHost avalon)
            avalon.SuppressFloatingRefloat = active;
    }

    public WorkspaceLayoutPreferences? CapturePreferences() => _shell.DataContext is AppShellViewModel vm
        ? new WorkspaceLayoutPreferences(vm.IsCompactTables, null)
        : null;

    public bool IsRemoved(string instanceId)
        => _shell._viewController!.StateOf(instanceId) == ViewInstanceState.Removed;

    public void RebuildLayoutPreservingAttachments(WorkspaceDockTree layout)
    {
        ((AvalonDockWorkspaceHost)_shell.DockHost!).RebuildLayout(layout);
        _shell._dockModel = WorkspaceDockTreeFactory.ToDockModel(layout);
        _shell.RewireDockSkeleton();
    }
}
```

同时补 `WorkspaceDirtyExitTests` 的三条接线测试（真实 `AvalonDockWorkspaceHost` + 适配器，不得直接调 `MarkDirty`）：`Tab_Selection_MarksDirty`、`Floating_Geometry_MarksDirty`、`CompactTables_MarksDirty`。三条都断言 `Session.Revision` 递增；codec 状态变化用测试 codec 单独断言（`WorkspaceDirtyExitTests` 已有 codec 注册器）。若不在本任务落地，就从 spec §8.1 删除并在台账标缺口，**不得只写名字**。

`BuildLegacyImportContext`（AppShell 私有方法）：

```csharp
private LegacyImportContext BuildLegacyImportContext()
{
    var shell = (AppShellViewModel)DataContext;
    var mainKeyToType = shell.MainTabs
        .Where(t => t.Key.Length > 0)
        .GroupBy(t => t.Key[0])
        .ToDictionary(g => g.Key, g => g.First().ViewTypeId);

    return new LegacyImportContext(
        _viewRegistry!,
        DockTotalWidth(),
        mainKeyToType,
        shell.MainTabs.Select(t => t.ViewTypeId).ToList(),
        shell.RightTabs.Select(t => t.ViewTypeId).ToList());
}
```

`AppShellViewModel.StopAllForWorkspaceSwitchAsync(CancellationToken)` 放在 `WorkspaceFlow.cs`，集中调用各 VM 的公开停止入口（脚本、HIL、MultiFrame、Bench、UDS 刷写），不得在适配器里散落 VM 内部细节。只调用公开命令/方法；命令是 `private` 时在对应 VM 增加公开转发方法，不得反射私有成员。没有运行任务时返回 `Task.CompletedTask`；停止抛异常时**向上抛**，由协调器中止切换（不得吞掉）。

- [ ] **Step 5: 改 AppShell 启动与退出**

`OnSourceInitialized`：

```csharp
if (WorkspaceRuntime is null)
    ApplyPersistedVisibility(); // legacy 回退才读 layout.json 的可见子集
InitializeDockShell();
InitializeWorkspace();
var workspaceApplied = false;
if (WorkspaceRuntime is not null)
{
    var coordinator = WorkspaceCoordinator
        ?? throw new InvalidOperationException("workspace coordinator was not initialized");
    var import = _workspaceImport
        ?? throw new InvalidOperationException("workspace import service was not initialized");
    var resolution = import.Resolve(WorkspaceStartupPath, this);
    if (resolution.Document is { } document && resolution.Path is { } path)
    {
        coordinator.ApplyStartup(document, path);
        (DataContext as AppShellViewModel)?.SetWorkspacePath(path);
        workspaceApplied = true;
    }
    else
    {
        (DataContext as AppShellViewModel)?.SetWorkspacePath(null);
        if (resolution.Error is not null)
        {
            (DataContext as AppShellViewModel)?.StatusMessage =
                $"工作区加载失败：{resolution.Error} {resolution.Message}";
        }
    }
    RefreshRecentWorkspaces();
}
else
{
    RestoreLayout(); // legacy 回退：仅 WorkspaceRuntime == null 的测试/设计器路径
}

if (!workspaceApplied)
{
    EnsureMainViewActivated();
    EnsureRightViewActivated();
}
```

`OnClosing`：

```csharp
private void OnClosing(object? sender, CancelEventArgs e)
{
    if (WorkspaceCoordinator is { } coordinator)
    {
        var decision = coordinator.HandleClosing(this, new WorkspaceClosingHooks(
            ConfirmExitRisks: () => !ShouldCancelExit(Prompt, BuildExitRisks(), this),
            FlushScriptDraft: FlushScriptDraftOrConfirm,
            RunFinalWrites: () => _workspaceAdapter!.RunFinalWrites()));

        if (decision == WorkspaceClosingDecision.Stay)
        {
            e.Cancel = true;
            return;
        }

        IsClosing = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (IsVisible) IsClosing = false;
        }), System.Windows.Threading.DispatcherPriority.Background);
        return;
    }

    // legacy 回退路径（WorkspaceRuntime == null）保持原实现
    OnClosingLegacy(e);
}
```

`BuildExitRisks()` 抽出原 `ExitRisks` 构造；`FlushScriptDraftOrConfirm()` 抽出原两行确认逻辑（失败时询问“仍要退出吗”）。`OnClosingLegacy` 是原实现的私有重命名，仍调用旧 `SaveLayout()`，只在无工作区运行时可达。

`InitializeDockShell` 内的 `ApplyLegacyRightPanelWidth(_dockModel)` 也必须加 `WorkspaceRuntime is null` 条件；工作区路径的右栏比例来自文档 dockTree，不得被旧 `layout.json` 覆盖。

`AppShell.SaveLayout`/`RestoreLayout` 保留为 legacy 私有路径，**不得**在 `WorkspaceCoordinator != null` 时调用。`IsClosing`/窗口几何保存在 workpace 路径由 `RunFinalWrites` 负责。

`App.xaml.cs` 增加真实 `OnExit` 测试接缝（不是绕过 `OnExit` 的替身）：

```csharp
internal Task? ShutdownCompletionForTest { get; private set; }

internal void SetHostForTest(IHost host)
{
    _host = host;
    Services = host.Services;
}

internal void InvokeOnExitForTest(ExitEventArgs e) => OnExit(e);

// OnExit 内部把现有 shutdown 序列赋给 ShutdownCompletionForTest 后再 await：
protected override async void OnExit(ExitEventArgs e)
{
    ShutdownCompletionForTest = RunShutdownCoreAsync(e);
    await ShutdownCompletionForTest;
}
```

`RunShutdownCoreAsync` 是现有 `OnExit` 主体的提取（`RunShutdownAsync` + flash 等待 + dispose + `base.OnExit`）；测试 `await app.ShutdownCompletionForTest` 后才断言事件顺序，证明真实 `OnExit` 被走到。`WorkspaceFileOffscreenTests` 的用例 10 用 `SetHostForTest` 注入带事件日志的 `IHost` 替身。

- [ ] **Step 6: 组合根注入**

`WindowAndHostedServicesFlow.cs` 的 AppShell 工厂：

```csharp
var workspaceStore = new WorkspaceStore(new WorkspaceFileStore());
var workspacePaths = WorkspacePaths.Default;
var workspaceRecent = new WorkspaceRecentStore(workspacePaths.Recent);
workspaceRecent.Load();

var shell = new AppShell
{
    DataContext = sp.GetRequiredService<AppShellViewModel>(),
    WindowStateStore = windowStateStore,
    LayoutStateStore = layoutStore, // legacy 回退路径仍可注入；工作区路径不读取
    WorkspaceRuntime = new WorkspaceRuntimeServices(
        workspaceStore, workspacePaths, workspaceRecent,
        sp.GetRequiredService<WorkspaceViewStateCodecRegistry>(),
        sp.GetRequiredService<ILogger<WorkspaceCoordinator>>()),
    // ...既有属性
};
```

DI 注册 `WorkspaceViewStateCodecRegistry` 为单例；注册 `WorkspaceRecentStore`/`WorkspaceStore` 可不进容器（工厂内 new），但 `AppHostBuilderTests` 只断言 `WorkspaceRuntime` 非空。

- [ ] **Step 7: 更新既有测试**

- `AppHostBuilderTests`：保留 `LayoutStateStore` 非空断言，新增 `WorkspaceRuntime` 非空。
- `AppShellLayoutPersistenceTests`：类注释改为“仅覆盖 `WorkspaceRuntime == null` 的 legacy 回退路径；生产路径见 `WorkspaceFileOffscreenTests`”。
- `AppShellDockShellTests` 中 `SaveLayoutForTest` 的用例继续走 legacy 路径（未注入 WorkspaceRuntime），不加改动；新增一条 `Workspace_Runtime_Disables_Legacy_Restore` 只需在 offscreen 类里覆盖。
- 删除/改写任何断言“生产组合根 L ayoutStateStore 参与启动”的测试；`LayoutStateStore` 仍可注入，但工作区路径不读取。

- [ ] **Step 8: 运行测试，确认通过**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceFileOffscreenTests|FullyQualifiedName~AppHostBuilderTests|FullyQualifiedName~AppShellLayoutPersistenceTests|FullyQualifiedName~AppShellDockShellTests"`

Expected: PASS。若既有壳测试因 `WorkspaceRuntime` 为 null 仍走 legacy 路径，必须保持绿；若因新 `OnClosing` 结构红，修 `OnClosingLegacy` 的等价性，不得放宽断言。

- [ ] **Step 9: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/AppShell.Workspace.cs \
        src/PeakCan.Host.App/AppShell.xaml.cs \
        src/PeakCan.Host.App/App.xaml.cs \
        src/PeakCan.Host.App/Composition/AppHostBuilder/WindowAndHostedServicesFlow.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceFileOffscreenTests.cs \
        tests/PeakCan.Host.App.Tests/Composition/AppHostBuilderTests.cs \
        tests/PeakCan.Host.App.Tests/Windows/AppShellLayoutPersistenceTests.cs
git commit -m "feat(workspace): wire workspace runtime into shell startup and closing"
```

---

## Task 15: 工作区 UI 命令、菜单、MRU 与入口基线

**Files:**
- Modify: `src/PeakCan.Host.App/ViewModels/AppShellViewModel/WorkspaceFlow.cs`（Task 14 已建，追加命令）
- Modify: `src/PeakCan.Host.App/AppShell.xaml`（新增「工作区」菜单）
- Modify: `src/PeakCan.Host.App/AppShell.Workspace.cs`（命令分发与 MRU 刷新）
- Modify: `docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json`
- Modify: `tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs`
- Create: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCommandTests.cs`
- Test: `tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCoordinatorTests.cs`

**Interfaces:**
- Produces:
  - `WorkspaceCommandKind { New, Open, Save, SaveAs, OpenRecent, ClearRecent, ResetCurrentLayout, RestoreFactoryLayout }`
  - `WorkspaceCommandRequest(WorkspaceCommandKind Kind, string? Path = null)`
  - `AppShellViewModel.WorkspaceCommandRequested`
  - `AppShellViewModel.RecentWorkspaces`、`WorkspacePath`、`HasWorkspacePath`、`SetWorkspacePath(string?)`
  - 命令：`NewWorkspaceCommand`、`OpenWorkspaceCommand`、`SaveWorkspaceCommand`、`SaveWorkspaceAsCommand`、`OpenRecentWorkspaceCommand`、`ClearRecentWorkspacesCommand`、`ResetLayoutCommand`、`RestoreFactoryLayoutCommand`
- Consumes: Task 8–14。

- [ ] **Step 1: 写失败测试（VM 命令）**

`WorkspaceCommandTests.cs`：

```csharp
public sealed class WorkspaceCommandTests
{
    private static (AppShellViewModel Vm, List<WorkspaceCommandRequest> Requests,
        IFileDialogService Dialogs) NewVm()
    {
        var dialogs = Substitute.For<IFileDialogService>();
        var vm = AppShellViewModelTests.NewVm(shellDialogs: dialogs);
        var requests = new List<WorkspaceCommandRequest>();
        vm.WorkspaceCommandRequested += requests.Add;
        return (vm, requests, dialogs);
    }

    [Fact]
    public void OpenWorkspaceCommand_Uses_Selected_Path()
    {
        var (vm, requests, dialogs) = NewVm();
        dialogs.ShowOpenDialog(Arg.Any<string>()).Returns("C:\\ws\\a.pcworkspace.json");

        vm.OpenWorkspaceCommand.Execute(null);

        requests.Should().ContainSingle().Which.Should().Be(
            new WorkspaceCommandRequest(WorkspaceCommandKind.Open, "C:\\ws\\a.pcworkspace.json"));
    }

    [Fact]
    public void NewWorkspaceCommand_Confirms_Dirty_And_Does_Not_Delete_Resources()
    {
        var (vm, requests, _) = NewVm();

        vm.NewWorkspaceCommand.Execute(null);

        requests.Should().ContainSingle().Which.Kind.Should().Be(WorkspaceCommandKind.New,
            "VM 只发新建意图；脏确认与资源文件保护由协调器负责");
    }

    [Fact]
    public void SaveWorkspaceCommand_WithPath_Saves_Directly_Without_Dialog()
    {
        var (vm, requests, dialogs) = NewVm();
        vm.SetWorkspacePath("C:\\ws\\a.pcworkspace.json");

        vm.SaveWorkspaceCommand.Execute(null);

        requests.Should().ContainSingle().Which.Kind.Should().Be(WorkspaceCommandKind.Save);
        dialogs.DidNotReceive().ShowSaveDialog(
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>());
    }

    [Fact]
    public void SaveWorkspaceCommand_Without_Path_Delegates_To_SaveAs()
    {
        var (vm, requests, dialogs) = NewVm();
        dialogs.ShowSaveDialog(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns("C:\\ws\\new.pcworkspace.json");

        vm.SaveWorkspaceCommand.Execute(null);

        requests.Should().ContainSingle().Which.Should().Be(
            new WorkspaceCommandRequest(WorkspaceCommandKind.SaveAs, "C:\\ws\\new.pcworkspace.json"));
    }

    [Fact]
    public void SaveWorkspaceAsCommand_Uses_Selected_Path()
    {
        var (vm, requests, dialogs) = NewVm();
        dialogs.ShowSaveDialog(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns("C:\\ws\\save-as.pcworkspace.json");

        vm.SaveWorkspaceAsCommand.Execute(null);

        requests.Should().ContainSingle().Which.Should().Be(
            new WorkspaceCommandRequest(WorkspaceCommandKind.SaveAs, "C:\\ws\\save-as.pcworkspace.json"));
    }

    [Fact]
    public void SaveWorkspaceAs_Failure_Leaves_CurrentPath_And_Mru_Unchanged()
    {
        var (vm, requests, dialogs) = NewVm();
        vm.SetWorkspacePath("C:\\ws\\old.pcworkspace.json");
        dialogs.ShowSaveDialog(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<string?>())
            .Returns("C:\\ws\\new.pcworkspace.json");

        vm.SaveWorkspaceAsCommand.Execute(null);

        requests.Should().ContainSingle().Which.Kind.Should().Be(WorkspaceCommandKind.SaveAs);
        vm.WorkspacePath.Should().Be("C:\\ws\\old.pcworkspace.json",
            "命令层只发意图；身份必须等协调器写盘成功后才更新");
    }

    [Fact]
    public void OpenRecentWorkspaceCommand_Uses_Command_Parameter()
    {
        var (vm, requests, _) = NewVm();

        vm.OpenRecentWorkspaceCommand.Execute("C:\\ws\\recent.pcworkspace.json");

        requests.Should().ContainSingle().Which.Kind.Should().Be(WorkspaceCommandKind.OpenRecent);
    }

    [Fact]
    public void ClearRecentWorkspacesCommand_Clears_Mru_Only()
    {
        var (vm, requests, _) = NewVm();
        vm.RecentWorkspaces.Add("a");
        vm.RecentWorkspaces.Add("b");

        vm.ClearRecentWorkspacesCommand.Execute(null);

        requests.Should().ContainSingle().Which.Kind.Should().Be(WorkspaceCommandKind.ClearRecent);
        vm.RecentWorkspaces.Should().HaveCount(2, "VM 只发意图，清空由壳/Store 执行");
    }

    [Fact]
    public void ResetLayoutCommand_Preserves_Reserved_Sections_And_ViewState()
    {
        var (vm, requests, _) = NewVm();
        vm.ResetLayoutCommand.Execute(null);
        requests.Should().ContainSingle().Which.Kind.Should().Be(WorkspaceCommandKind.ResetCurrentLayout);
    }

    [Fact]
    public void RestoreFactoryLayoutCommand_Resets_To_Catalog_Defaults()
    {
        var (vm, requests, _) = NewVm();
        vm.RestoreFactoryLayoutCommand.Execute(null);
        requests.Should().ContainSingle().Which.Kind.Should().Be(WorkspaceCommandKind.RestoreFactoryLayout);
    }
}
```

- [ ] **Step 2: 写失败测试（协调器非 Idle 拒绝与 New 不删资源）**

```csharp
[Theory]
[InlineData(WorkspaceOperation.Preparing)]
[InlineData(WorkspaceOperation.TearingDown)]
[InlineData(WorkspaceOperation.Restoring)]
[InlineData(WorkspaceOperation.Saving)]
[InlineData(WorkspaceOperation.Closing)]
public async Task NonIdle_Rejects_New_Open_Save_SaveAs_Closing(WorkspaceOperation state)
{
    var (coordinator, _, session, path) = NewCoordinator();
    session.SetWorkspace(path);
    coordinator.SetStateForTest(state);

    coordinator.SaveCore().Ok.Should().BeFalse();
    coordinator.SaveAsCore(path + ".x").Ok.Should().BeFalse();
    (await coordinator.OpenAsync("anything", null)).Ok.Should().BeFalse();
    (await coordinator.NewAsync(null)).Ok.Should().BeFalse();
    coordinator.HandleClosing(null, new WorkspaceClosingHooks(
        () => throw new InvalidOperationException("must not prompt"),
        () => throw new InvalidOperationException("must not prompt"),
        () => throw new InvalidOperationException("must not prompt")))
        .Should().Be(WorkspaceClosingDecision.Stay);
}

[Fact]
public async Task New_Does_Not_Delete_Resource_Files()
{
    var (coordinator, shell, session, path) = NewCoordinator();
    var resource = Path.Combine(Path.GetDirectoryName(path)!, "a.dbc");
    File.WriteAllText(resource, "dbc");
    session.SetWorkspace(path);
    shell.Views.Add(new WorkspaceLiveView("trace", "trace", ViewInstanceState.Visible));

    var result = await coordinator.NewAsync(null);

    result.Ok.Should().BeTrue();
    File.Exists(resource).Should().BeTrue("新建工作区不删除任何资源文件");
    session.CurrentPath.Should().BeNull();
}
```

- [ ] **Step 3: 运行测试，确认失败**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceCommandTests|FullyQualifiedName~WorkspaceCoordinatorTests"`

Expected: FAIL（VM 命令/`NewAsync` 不存在）。

- [ ] **Step 4: 实现 VM 命令**

`WorkspaceFlow.cs`：

```csharp
public enum WorkspaceCommandKind
{ New, Open, Save, SaveAs, OpenRecent, ClearRecent, ResetCurrentLayout, RestoreFactoryLayout }

public sealed record WorkspaceCommandRequest(WorkspaceCommandKind Kind, string? Path = null);

public sealed partial class AppShellViewModel
{
    internal event Action<WorkspaceCommandRequest>? WorkspaceCommandRequested;

    public ObservableCollection<string> RecentWorkspaces { get; } = [];

    [ObservableProperty] private string? _workspacePath;

    public bool HasWorkspacePath => !string.IsNullOrWhiteSpace(WorkspacePath);

    internal void SetWorkspacePath(string? path)
    {
        WorkspacePath = path;
        OnPropertyChanged(nameof(HasWorkspacePath));
    }

    [RelayCommand]
    private void NewWorkspace() => Request(new(WorkspaceCommandKind.New));

    [RelayCommand]
    private void OpenWorkspace()
    {
        var path = _fileDialogs.ShowOpenDialog(
            "PeakCan 工作区 (*.pcworkspace.json)|*.pcworkspace.json|所有文件 (*.*)|*.*");
        if (!string.IsNullOrWhiteSpace(path))
            Request(new(WorkspaceCommandKind.Open, path));
    }

    [RelayCommand]
    private void SaveWorkspace()
    {
        if (HasWorkspacePath)
        {
            Request(new(WorkspaceCommandKind.Save));
            return;
        }
        RequestSaveAs();
    }

    [RelayCommand]
    private void SaveWorkspaceAs() => RequestSaveAs();

    [RelayCommand]
    private void OpenRecentWorkspace(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path))
            Request(new(WorkspaceCommandKind.OpenRecent, path));
    }

    [RelayCommand]
    private void ClearRecentWorkspaces() => Request(new(WorkspaceCommandKind.ClearRecent));

    [RelayCommand]
    private void ResetLayout() => Request(new(WorkspaceCommandKind.ResetCurrentLayout));

    [RelayCommand]
    private void RestoreFactoryLayout() => Request(new(WorkspaceCommandKind.RestoreFactoryLayout));

    private void RequestSaveAs()
    {
        var path = _fileDialogs.ShowSaveDialog(
            "PeakCan 工作区 (*.pcworkspace.json)|*.pcworkspace.json",
            "pcworkspace.json", initialDirectory: null);
        if (!string.IsNullOrWhiteSpace(path))
            Request(new(WorkspaceCommandKind.SaveAs, path));
    }

    private void Request(WorkspaceCommandRequest request)
        => WorkspaceCommandRequested?.Invoke(request);
}
```

- [ ] **Step 5: 实现壳命令分发**

`AppShell.Workspace.cs`：

```csharp
private void OnWorkspaceCommandRequested(WorkspaceCommandRequest request)
{
    if (WorkspaceCoordinator is not { } coordinator || WorkspaceRuntime is not { } runtime)
        return;

    _ = DispatchWorkspaceCommandAsync(coordinator, runtime, request);
}

private async Task DispatchWorkspaceCommandAsync(
    WorkspaceCoordinator coordinator, WorkspaceRuntimeServices runtime,
    WorkspaceCommandRequest request)
{
    try
    {
        switch (request.Kind)
        {
            case WorkspaceCommandKind.New:
                await coordinator.NewAsync(this);
                break;
            case WorkspaceCommandKind.Open:
            case WorkspaceCommandKind.OpenRecent:
                await coordinator.OpenAsync(request.Path!, this);
                break;
            case WorkspaceCommandKind.Save:
                ApplySaveResult(coordinator.Save(() => PickWorkspaceSavePath()));
                break;
            case WorkspaceCommandKind.SaveAs:
                ApplySaveAsResult(coordinator.SaveAsCore(request.Path!));
                break;
            case WorkspaceCommandKind.ClearRecent:
                runtime.Recent.Clear();
                RefreshRecentWorkspaces();
                break;
            case WorkspaceCommandKind.ResetCurrentLayout:
                ApplyResetResult(coordinator.ResetCurrentLayout(this));
                break;
            case WorkspaceCommandKind.RestoreFactoryLayout:
                ApplyResetResult(coordinator.RestoreFactoryLayout(this));
                break;
        }
    }
    catch (Exception ex)
    {
        Log.Error(ex, "workspace command failed");
        (DataContext as AppShellViewModel)?.StatusMessage = $"工作区命令失败：{ex.Message}";
    }
    finally
    {
        RefreshWorkspaceIdentity(coordinator, runtime);
    }
}
```

- `PickWorkspaceSavePath()`：生产壳 `new WpfFileDialogService().ShowSaveDialog("PeakCan 工作区 (*.pcworkspace.json)|*.pcworkspace.json", "pcworkspace.json", null)`；取消返回 null。
- `RefreshWorkspaceIdentity`：`vm.SetWorkspacePath(coordinator.Session.CurrentPath); RefreshRecentWorkspaces();`；状态栏只在失败时写。
- `RefreshRecentWorkspaces`：清空并重填 `vm.RecentWorkspaces` 为 `runtime.Recent.Entries`（保持顺序）；在 `InitializeWorkspace` 启动解析后、每次 Open/SaveAs/Clear 后调用。
- `InitializeWorkspace` 追加 `shellVm.WorkspaceCommandRequested += OnWorkspaceCommandRequested;`（事件在 Task 15 才定义，订阅也放在本任务，避免 Task 14 引用未声明成员）。
- `ApplySaveResult`/`ApplySaveAsResult`/`ApplyResetResult`：成功更新状态与 MRU；失败 `StatusMessage = $"{Error}: {Message}"`（结构化错误码 + 诊断）。
- 订阅：`InitializeWorkspace` 里 `shellVm.WorkspaceCommandRequested += OnWorkspaceCommandRequested;`。

- [ ] **Step 6: 菜单 XAML**

在 `AppShell.xaml` 的「文件」与「视图」之间插入：

```xml
<MenuItem Header="工作区(_W)">
  <MenuItem Header="新建工作区(_N)" Command="{Binding NewWorkspaceCommand}" />
  <MenuItem Header="打开工作区(_O)..." Command="{Binding OpenWorkspaceCommand}" />
  <MenuItem Header="保存工作区(_S)" Command="{Binding SaveWorkspaceCommand}" />
  <MenuItem Header="工作区另存为(_A)..." Command="{Binding SaveWorkspaceAsCommand}" />
  <Separator />
  <MenuItem Header="最近工作区(_R)" ItemsSource="{Binding RecentWorkspaces}">
    <MenuItem.ItemContainerStyle>
      <Style TargetType="MenuItem">
        <Setter Property="Header" Value="{Binding}" />
        <Setter Property="Command"
                Value="{Binding DataContext.OpenRecentWorkspaceCommand,
                                RelativeSource={RelativeSource AncestorType=MenuItem}}" />
        <Setter Property="CommandParameter" Value="{Binding}" />
      </Style>
    </MenuItem.ItemContainerStyle>
  </MenuItem>
  <MenuItem Header="清空最近工作区(_C)" Command="{Binding ClearRecentWorkspacesCommand}" />
  <Separator />
  <MenuItem Header="重置当前布局" Command="{Binding ResetLayoutCommand}" />
  <MenuItem Header="恢复出厂布局" Command="{Binding RestoreFactoryLayoutCommand}" />
</MenuItem>
```

不新增 `KeyBinding`（9a 明确不加快捷键）。

- [ ] **Step 7: 入口基线**

`docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json` 新增 8 条（7 个命令 + 最近项命令）：

```json
{ "oldEntryId": "cmd:NewWorkspace", "sourceEvidence": "AppShell.xaml:<实际行>", "entryKind": "menu", "newLocation": "command:NewWorkspace", "ownerSpec": "total", "verification": "WorkspaceCommandTests.NewWorkspaceCommand_Confirms_Dirty_And_Does_Not_Delete_Resources", "currentLocation": "command:NewWorkspace", "migrationStatus": "new" },
{ "oldEntryId": "cmd:OpenWorkspace", "sourceEvidence": "AppShell.xaml:<实际行>", "entryKind": "menu", "newLocation": "command:OpenWorkspace", "ownerSpec": "total", "verification": "WorkspaceCommandTests.OpenWorkspaceCommand_Uses_Selected_Path", "currentLocation": "command:OpenWorkspace", "migrationStatus": "new" },
{ "oldEntryId": "cmd:SaveWorkspace", "sourceEvidence": "AppShell.xaml:<实际行>", "entryKind": "menu", "newLocation": "command:SaveWorkspace", "ownerSpec": "total", "verification": "WorkspaceCommandTests.SaveWorkspaceCommand_WithPath_Saves_Directly_Without_Dialog", "currentLocation": "command:SaveWorkspace", "migrationStatus": "new" },
{ "oldEntryId": "cmd:SaveWorkspaceAs", "sourceEvidence": "AppShell.xaml:<实际行>", "entryKind": "menu", "newLocation": "command:SaveWorkspaceAs", "ownerSpec": "total", "verification": "WorkspaceCommandTests.SaveWorkspaceAsCommand_Uses_Selected_Path", "currentLocation": "command:SaveWorkspaceAs", "migrationStatus": "new" },
{ "oldEntryId": "cmd:OpenRecentWorkspaceCommand", "sourceEvidence": "AppShell.xaml:<实际行>", "entryKind": "menu", "newLocation": "command:OpenRecentWorkspace", "ownerSpec": "total", "verification": "WorkspaceCommandTests.OpenRecentWorkspaceCommand_Uses_Command_Parameter", "currentLocation": "command:OpenRecentWorkspace", "migrationStatus": "new" },
{ "oldEntryId": "cmd:ClearRecentWorkspaces", "sourceEvidence": "AppShell.xaml:<实际行>", "entryKind": "menu", "newLocation": "command:ClearRecentWorkspaces", "ownerSpec": "total", "verification": "WorkspaceCommandTests.ClearRecentWorkspacesCommand_Clears_Mru_Only", "currentLocation": "command:ClearRecentWorkspaces", "migrationStatus": "new" },
{ "oldEntryId": "cmd:ResetLayout", "sourceEvidence": "AppShell.xaml:<实际行>", "entryKind": "menu", "newLocation": "command:ResetLayout", "ownerSpec": "total", "verification": "WorkspaceCommandTests.ResetLayoutCommand_Preserves_Reserved_Sections_And_ViewState", "currentLocation": "command:ResetLayout", "migrationStatus": "new" },
{ "oldEntryId": "cmd:RestoreFactoryLayout", "sourceEvidence": "AppShell.xaml:<实际行>", "entryKind": "menu", "newLocation": "command:RestoreFactoryLayout", "ownerSpec": "total", "verification": "WorkspaceCommandTests.RestoreFactoryLayoutCommand_Resets_To_Catalog_Defaults", "currentLocation": "command:RestoreFactoryLayout", "migrationStatus": "new" }
```

`sourceEvidence` 必须由 `ShellEntryExtractor` 实际输出回填，不得手写行号。

`EntryBaselineReconciliationTests` 更新：

- `Every_Entry_Has_A_Migration_Status_And_Current_Location`：`allowedStatuses` 增加 `"new"`；`HaveCount(88)` → `HaveCount(96)`，注释说明 9a 新增 8 条。
- 新增：

```csharp
[Fact]
public void New_Entries_Have_Command_Location_And_Are_Not_Pending()
{
    var source = ShellEntryExtractor.Extract(AppShellXaml, ViewSwitchFlow, AppShellVm)
        .Select(e => e.OldEntryId).ToHashSet(StringComparer.Ordinal);
    var baseline = EntryBaselineStore.Load(EntryMapJson);

    var newEntries = baseline.Where(e => e.MigrationStatus == "new").ToList();
    newEntries.Should().HaveCount(8);
    foreach (var entry in newEntries)
    {
        entry.EntryKind.Should().Be("menu");
        entry.CurrentLocation.Should().Be(entry.NewLocation);
        entry.NewLocation.Should().StartWith("command:");
        entry.SourceRetired.Should().NotBeTrue("不得为了绕过 stale/位置检查把 new 标成退役");
        source.Should().Contain(entry.OldEntryId, "源码入口仍存在，new 才是活跃状态");
        baseline.Should().NotContain(e => e.NewLocation.StartsWith("view:") &&
            e.NewLocation["view:".Length..] == entry.NewLocation["command:".Length..],
            "命令若已出现同名 view:* 条目，new 必须升级为 migrated，不能滞留");
    }
}

[Fact]
public void New_Entries_Are_Not_Stale_While_Source_Exists()
{
    var source = ShellEntryExtractor.Extract(AppShellXaml, ViewSwitchFlow, AppShellVm)
        .Select(e => e.OldEntryId).ToHashSet(StringComparer.Ordinal);
    EntryBaselineStore.Load(EntryMapJson)
        .Where(e => e.MigrationStatus == "new")
        .Should().OnlyContain(e => source.Contains(e.OldEntryId));
}

[Fact]
public void Command_Entries_Do_Not_Change_View_Catalog_Count()
{
    using var bench = new BenchPanelHarness();
    var catalog = WorkspaceViewCatalog.Build(
        AppShellViewModelTests.NewVm(xcpVm: new XcpViewModel(), benchVm: bench.Vm),
        aiVm: AppShellViewModelTests.NewAiConversationVm());
    catalog.All.Should().HaveCount(22, "工作区命令不得改变视图目录 id 统计");
}
```

- [ ] **Step 8: 运行测试，确认失败→通过**

Run:
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceCommandTests|FullyQualifiedName~EntryBaselineReconciliationTests|FullyQualifiedName~WorkspaceCoordinatorTests"`

Expected: 先 FAIL（命令/基线未更新），实现后 PASS。`Source_Evidence_Matches_The_Extractor` 会给出需要回填的实际行号。

- [ ] **Step 9: 提交（需用户明确授权）**

```bash
git add src/PeakCan.Host.App/ViewModels/AppShellViewModel/WorkspaceFlow.cs \
        src/PeakCan.Host.App/AppShell.xaml \
        src/PeakCan.Host.App/AppShell.Workspace.cs \
        docs/superpowers/specs/2026-11-29-canoe-workspace-entry-map.json \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCommandTests.cs \
        tests/PeakCan.Host.App.Tests/Workspace/EntryBaselineReconciliationTests.cs \
        tests/PeakCan.Host.App.Tests/Workspace/WorkspaceCoordinatorTests.cs
git commit -m "feat(workspace): add workspace menu commands, mru and entry baseline"
```

---

## Task 16: 反向验证（63 行）与实施台账

**Files:**
- Test: 全部前述测试类
- Ledger: `.superpowers/sdd/<plan-workspace>/progress.md`（由执行技能创建）

**Interfaces:**
- Produces: 63/63 反向验证结果，写入实施台账，不写进 spec 正文。
- Consumes: Task 1–15 全部测试。

- [ ] **Step 1: 逐行执行“先改坏 → 红 → 还原 → 绿”**

对 spec §8.3 的 63 行逐条执行：

- 只改一个生产文件；使用唯一锚点；同一表达式多处重复时记录整体改写理由。
- 跑该行指定的过滤，保存失败输出。
- `git checkout -- <production file>` 还原后确认 `git diff --stat` 只剩测试文件。
- 同一过滤复跑为绿。
- 反向验证不得用“桩替换掉真实差异”或“fixture 恰好命中兜底分支”；不红就改 fixture/锚点，不能降低断言。

- [ ] **Step 2: 63 行映射表**

| # | 生产锚点 | 测试类.方法 | 注入故障 | 精确断言 |
|---|---|---|---|---|
| 1 | `WorkspaceStore.Load` 版本检查 | `WorkspaceStoreTests.Load_NewerVersion_Rejected` | 删版本比较 | `Error==NewerVersion`，不读文档 |
| 2 | `WorkspaceFileStore.Save` 原子替换 | `WorkspaceStoreTests.Save_Partial_Write_Failure_Preserves_Original` | 写一半后抛 | 原文件字节不变、`Ok=false` |
| 3 | `WorkspaceSession.MarkSaved` | `WorkspaceDirtyExitTests.Save_Failure_Keeps_Dirty` | 失败仍清 dirty | `IsDirty==true`、`Revision` 不变 |
| 4 | `AvalonDockLayoutSnapshot.Capture` 浮动 | `WorkspaceFileOffscreenTests.Capture_Restore_Exact_Asymmetric_Geometry` | 不写 floating | 精确 DIP 值相等 |
| 5 | `AvalonDockWorkspaceHost.ApplyLayout` 浮动 | 同上 | 忽略 floating | 恢复窗口几何相等 |
| 6 | `WorkspaceFloatingGeometry.Clamp` | `WorkspaceFloatingGeometryTests.WorkArea_Clamp_And_MainFallback` | 不夹取/错误缩放因子 | 注入 1.0/1.25/1.5 后 DIP 逐项相等且在 WorkArea 内 |
| 7 | 导入步骤顺序 | `WorkspaceImportTests.Import_Step4_Failure_No_Marker` | 先写 marker | marker 不存在 |
| 8 | 导入目标写入 | `WorkspaceImportTests.Import_ExistingValidWorkspace_Wins` | 覆盖已有工作区 | 原文件字节不变 |
| 9 | 文档 raw/保留区合并 | `WorkspaceStoreTests.RoundTrip_Two_Saves_Preserves_Unknown_And_Reserved_Content` + `WorkspaceDocumentMergerTests.Merge_Preserves_Unknown_Fields_At_Every_Unchanged_Level` | 第二次保存丢 raw/保留区 | 未知字段仍在；保留区 JSON 深度结构相等且数组顺序不变 |
| 10 | workspace-only prune | `WorkspaceUnknownViewTests.Unknown_View_Exact_TreePath_And_TabIndex` | prune 未知 id | 占位在精确路径 |
| 11 | 入口基线登记 | `EntryBaselineReconciliationTests.Every_Source_Entry_Has_A_Mapped_Baseline_Entry` | 菜单命令不进基线 | 提取项有基线条目 |
| 12 | 基线 verification | `EntryBaselineReconciliationTests.Verification_Is_A_Known_Test_Class_Or_Section_13_2_Item` | 只写类名 | 被指向方法正文含命令 id |
| 13 | `WorkspaceSession.MarkDirty` | `WorkspaceDirtyExitTests.SaveDuringEdit_KeepsDirty` | 保存后无条件清 | `IsDirty==true` |
| 14 | 协调器 SaveAs 身份 | `WorkspaceCoordinatorTests.SaveAs_Failure_Leaves_CurrentPath_And_Mru_Unchanged` | 先提交身份 | `CurrentPath`/MRU 不变 |
| 15 | `LegacyLayoutMigration.TryGetRootRightPanelRatio` | `WorkspaceImportTests.Import_RootRatio_Wins_Over_LegacyWidth` + `Import_NonRootSplit_Not_Used` | 丢弃宽度/递归误选后代 | 根比例胜出；非根不参与；fallback 为具体值 |
| 16 | 导入旧文件保护 | `WorkspaceImportTests.Import_OldFiles_Bytes_Unchanged` | 导入时重写旧文件 | 字节/哈希不变 |
| 17 | 导入幂等 | `WorkspaceImportTests.Import_SecondStart_Idempotent` | 每次启动重导 | 第二次不导入 |
| 18 | 协调器 `SaveCore` Capture 转换 | `WorkspaceCoordinatorTests.SaveCore_CaptureFailure_Zero_Writes_KeepsDirtyRevisionAndPath` | 删除 `CaptureFailed` 转换 | `CaptureFailed`、零写盘、原文件字节不变、dirty/`Revision`/`CurrentPath` 不变 |
| 19 | `WorkspaceDocumentValidator` 未知节点分类 | `WorkspaceStoreTests.Load_Unknown_Dock_Node_Is_Unsupported` | 静默丢未知节点或归为其他错误 | `UnsupportedNode`、原文件字节不变（`BuildNode` 防御另测，不复用本行） |
| 20 | 协调器 Idle 门 | `WorkspaceCoordinatorTests.NonIdle_Rejects_New_Open_Save_SaveAs_Closing` | 删 Idle 检查 | 非 Idle 操作被拒 |
| 21 | 协调器 generation/token | `WorkspaceCoordinatorTests.Late_Prepare_Result_Discarded` | 删 generation/token | 晚到 Prepare 被丢弃 |
| 22 | 协调器 teardown | `WorkspaceCoordinatorTests.Teardown_SecondView_Failure_Enters_Untitled_Dirty_Clean` | 失败保留旧 `CurrentPath` | `CurrentPath==null`、dirty=true |
| 23 | 协调器 stop | `WorkspaceCoordinatorTests.StopFailure_Does_Not_Teardown` | 停止失败仍拆除 | 视图未被移除 |
| 24 | 布局事件 → dirty | `WorkspaceFileOffscreenTests.Drag_RealDockModel_MarksDirty` | 只留测试钩子 | 真实拖动后 `Revision` 递增 |
| 25 | `OpenWorkspaceCommand.Execute` | `WorkspaceCommandTests.OpenWorkspaceCommand_Uses_Selected_Path` | 清空 Execute 体 | 协调器收到路径 |
| 26 | 协调器终态回 Idle | `WorkspaceCoordinatorTests.Successful_Open_Then_Save_And_Close_Allowed` | 不回 Idle | Save/Closing 被允许 |
| 27 | 陈旧 tmp 清理 | `WorkspaceStoreTests.Save_Stale_Tmp_Cleanup_Warning` | 清理失败报整体失败 | `Ok=true` 且 `Warnings` 含清理异常 |
| 28 | 有界读取 | `WorkspaceStoreTests.Load_Bounded_Read_After_Growth_Is_TooLarge` | 回到 `ReadAllText` | `TooLarge`，不返回部分数据 |
| 29 | 协调器 `SaveCore` codec 转换 | `WorkspaceCoordinatorTests.SaveCore_CodecFailure_Zero_Writes_KeepsDirtyRevisionAndPath` | 删 codec 失败分支 | `CaptureFailed`、零写盘、原文件字节不变、dirty/`Revision`/`CurrentPath` 不变 |
| 30 | 协调器骨架失败 | `WorkspaceCoordinatorTests.Skeleton_Build_Failure_Enters_Untitled_Dirty_Idle` | 不回 Idle/不置 untitled | `CurrentPath==null`、dirty=true、State=Idle |
| 31 | `SaveCore` 终态 | `WorkspaceCoordinatorTests.Save_Then_Close_Allowed` | Saving 完成不回 Idle | 后续 Close 被允许 |
| 32 | `OnClosingCancel` | `WorkspaceCoordinatorTests.Closing_Cancel_Returns_Idle` | 取消不回 Idle | 后续 Save 被允许 |
| 33 | 活动 tmp 保护 | `WorkspaceStoreTests.Stale_Tmp_Cleanup_Does_Not_Delete_Active_Tmp` | 删除活动 tmp | 活动 tmp 字节不变、保存成功 |
| 34 | Closing 恰好一次 | `Nested_Close_Before_Commit_Is_Rejected_Without_Prompts` + `Nested_Close_During_ClosingSave_Is_Rejected_Without_Prompts` + `Nested_Dispatcher_Close_After_Save_Still_Exits` | 提交前放行/保存子阶段走普通非 Idle 提示/提交后拦截 | 提交前与 Saving 子阶段均零提示且取消；提交后不重跑保存且退出 |
| 35 | 退出收尾顺序（分层） | `Clean_Exit_Still_Runs_Final_Writes` + `Real_OnClosing_CleanExit_Runs_FinalWrites_And_AppExitAutoSaver` | 逻辑层跳过收尾/真实壳跳过 `App.OnExit` | 逻辑层：无三向、HIL/几何 spy；真实壳：`OnClosing final writes → Trace AutoSaver → Replay AutoSaver → host stop` 事件日志完整 |
| 36 | 浮动窗口失败回退 | `WorkspaceFileOffscreenTests.Floating_Restore_Failure_Falls_Back_To_Default_Placement_And_Warns` | 失败仍写骨架或保留旧身份 | `CurrentPath==null`、`IsDirty==true`、原文件字节不变、`Error!=Corrupt`、warning 为 `FloatingWindowRestoreFailed`、回退文档可保存且重载有效 |
| 37 | 保留区 SaveAs | `WorkspaceStoreTests.SaveAs_NonEmpty_ReservedResources_Returns_Warning` | 重写/清空保留区 | 保留区子树不变、warning、`Ok=true` |
| 38 | `ActiveViewInstanceId` | `WorkspaceDocumentTests.ActiveViewInstance_RoundTrips` + `Invalid_ActiveViewInstance_Falls_Back_With_Warning` + `WorkspaceFileOffscreenTests.Restore_Activates_ActiveViewInstance` | 不保存/不激活/非法值保留 | 往返一致；非法值 → null + warning；恢复后真实激活实例等于保存值 |
| 39 | 冷恢复 hidden | `WorkspaceViewControllerTests.PersistedHidden_Recall_WithoutDuplicateAnchor` | 冷恢复置 Hidden | `NotCreated`，首次唤回无重复锚点 |
| 40 | `compactTables` 导入 | `WorkspaceImportTests.Import_CompactTables_Maps_To_LayoutPreferences` | 丢弃该字段 | `layoutPreferences.compactTables` 等于旧值 |
| 41 | 重置保留区 | `WorkspaceCoordinatorTests.Reset_Preserves_Reserved_Sections_And_ViewState` | 重置清空保留区 | 保留区子树与视图状态不变 |
| 42 | SaveAs 原文件保护 | `WorkspaceStoreTests.SaveAs_Failure_Preserves_Original_File` | 失败仍改原文件 | 原文件字节不变、内存文档不变 |
| 43 | fallback 视图 state/refs | `Skeleton_Failure_Then_Save_Keeps_Original_View_State_And_Refs` | 失败后写占位/空 state | 失败/占位视图的 type/instance/state/未知字段等于原始；布局为 live 默认回退位置；重载可再次恢复 |
| 44 | fallback 编辑后 live layout | `Skeleton_Failure_Edit_Then_Save_Uses_Live_Layout` | 编辑后仍写原始树 | 编辑项写 live layout，未编辑项仍原始 |
| 45 | fallback 编辑后 live state | `PartialRestore_Edit_Then_Save_Uses_Live_State` | 仍写原始 state | 编辑项写 live state |
| 46 | 退出后无取消分支 | `Exit_After_Workspace_Save_Has_No_Cancel_Branch` | 保存完成后仍留 cancel | 保存后零 prompt/零 cancel，事件日志直接进入收尾 |
| 47 | Closing attempt 获取/释放 | `Closing_Acquired_Before_Prompts_And_Released_On_Cancel` + `Cancel_After_Nested_Close_Leaves_No_Dangling_Attempt` | 不获取 attempt / 取消不释放 / 嵌套取消后悬挂 | 非 Idle 时不弹其他提示；取消后 `State==Idle` 且可再次 Save/Close |
| 48 | 提示顺序 | `Prompts_Order_Is_ExitRisks_Then_ScriptDraft_Then_WorkspaceSave` | workspace 三向提前 | 事件日志顺序为 ExitRisks → ScriptDraft → workspace |
| 49 | 单视图关闭 refloat | `Single_View_Close_Refloats_Unaffected_Floating_Windows` | 不 refloat 其余窗口 | 其余浮动实例仍在浮动；组归属/几何/active tab 保留 |
| 50 | 批量 teardown 不重建 | `Bulk_Teardown_Does_Not_Refloat_Or_Recreate_Floating_Windows` | teardown 循环内 refloat | refloat/浮动窗口创建次数为 0 |
| 51 | 无路径 Save→SaveAs | `SaveWithoutPath_Delegates_To_SaveAs_And_Returns_Idle` + `SaveWithoutPath_SaveAsFailure_Returns_Idle_And_KeepsIdentity` | 不转 SaveAs / 失败不回 Idle | 成功进入 SaveAs 并回 Idle；失败保持身份并回 Idle |
| 52 | MRU 上限与顺序 | `WorkspaceRecentTests.RecentWorkspaces_Caps_At_Ten_Deduplicates_And_Preserves_Order` | 不截断/不去重 | 第 11 条淘汰最旧、重复项提前、顺序稳定 |
| 53 | 视图目录计数 | `EntryBaselineReconciliationTests.Command_Entries_Do_Not_Change_View_Catalog_Count` | 新命令改变视图 id 统计 | 仍为 22 个视图 id |
| 54 | `new` 状态防滞留 | `New_Entries_Have_Command_Location_And_Are_Not_Pending` | 已有同名 `view:*` 仍标 `new` | 测试报错 |
| 55 | 部分恢复重复保存 | `PartialRestore_Repeated_Save_Does_Not_Resurrect_Original` | 每次保存仍用原始 dockTree 底座 | 第二次保存后失败浮动窗口/原始停靠树不再出现 |
| 56 | 重置两命令区分/回滚 | `ResetCurrentLayout_Applies_Saved_Document_Layout` + `RestoreFactoryLayout_Uses_Catalog_Defaults_And_Keeps_Reserved` + `Reset_Failure_Rolls_Back_Previous_Layout_And_Keeps_Identity` + `Reset_Rollback_Failure_Enters_Untitled_Dirty` | 两命令共用一套默认组合 / 失败不回滚 / 回滚失败仍保留身份 | current 用文档 dockTree，factory 用目录 `DefaultPlacement`；不 teardown/Dispose VM；失败回滚且身份不变；回滚也失败才 untitled/dirty |
| 57 | 默认工作区损坏不覆盖 | `DefaultWorkspace_Invalid_Is_Not_Overwritten_And_No_Import` | 损坏仍导入/覆盖 | 原字节不变、无导入、未命名空工作区 + 一次 warning |
| 58 | 导入 instanceTypes/visibleMainTabs 合并 | `Import_InstanceTypes_Missing_Mapping_Drops_Node_With_Warning` + `Import_Extra_InstanceTypes_Become_Hidden` + `Import_VisibleMainTabs_Mixed_Valid_Unknown_Applies_Valid` | 缺映射猜 type / 未知 key 整体回退 | 缺映射移除节点 + warning；多余映射 hidden；有效可见项仍应用 |
| 59 | `new` 不被误判 stale | `New_Entries_Are_Not_Stale_While_Source_Exists` | 源码入口仍在仍判 stale | 不判 stale；退役后才可转 stale/wontfix |
| 60 | 激活失败不阻塞提交 | `Activate_Failure_Falls_Back_Without_Blocking_Commit` | 激活失败进入部分恢复 | 只 warning/候选回退；`CurrentPath` 正常提交 |
| 61 | 旧布局恢复禁用 | `WorkspaceFileOffscreenTests.WorkspaceStartup_Does_Not_Restore_Legacy_Layout_When_No_Import` | 仍执行 `LayoutStateStore.RestoreLayout` | 未命名空工作区不被旧布局填充；旧文件字节不变 |
| 62 | 收尾异常仍退出 | `FinalWrite_Failure_Still_Exits_Without_Repeating_FinalWrites` | 收尾异常取消退出 / 重跑收尾 | 捕获记录后继续退出；收尾 spy 只调用一次 |
| 63 | 编辑容器未知字段 | `WorkspaceDocumentTests.Edited_Dock_Node_Drops_Unknown_Fields_With_Warning`（转发到 merger 同一逻辑） | 丢弃不告警 / 未编辑节点也丢 | 编辑节点 warning；未编辑节点未知字段保留 |

> 计数口径：63 条；9b 的资源/绑定/证据/Viewport/AutoSaver 行不在本表。

- [ ] **Step 3: 写入实施台账**

台账必须包含：

- 每行：改坏的文件/锚点、红输出摘要、还原命令、绿结果。
- 未执行/无法执行的条目：写明原因与剩余风险，不得标成通过。
- 已知缺口：spec §9.2 全部条目 + “9a 不恢复资源/会话/证据/时间光标/联动组/Viewports”。
- `AppShell.OnClosing` 是最后一个取消决策点的检查项。
- 浮动 z-order/停靠组结构不保证逐字节一致的记录。

- [ ] **Step 4: 定向回归**

Run（只跑本条线相关类）：
`dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~WorkspaceDocumentTests|FullyQualifiedName~WorkspaceStoreTests|FullyQualifiedName~WorkspaceDocumentMergerTests|FullyQualifiedName~WorkspaceCoordinatorTests|FullyQualifiedName~WorkspaceImportTests|FullyQualifiedName~WorkspaceDirtyExitTests|FullyQualifiedName~WorkspaceCommandTests|FullyQualifiedName~WorkspaceRecentTests|FullyQualifiedName~WorkspaceUnknownViewTests|FullyQualifiedName~WorkspaceFileOffscreenTests|FullyQualifiedName~WorkspaceViewControllerTests|FullyQualifiedName~EntryBaselineReconciliationTests|FullyQualifiedName~WindowStateStoreTests"`

Expected: PASS。若失败，如实贴输出，不粉饰。

- [ ] **Step 5: 提交（需用户明确授权）**

```bash
git add tests/PeakCan.Host.App.Tests/Workspace \
        .superpowers/sdd
git commit -m "test(workspace): complete reverse verification and implementation ledger"
```

---

## Self-Review

**1. Spec coverage:** 逐节对照结果：

| Spec 章节 | 落地任务 |
|---|---|
| §2 目标/非目标/9b 边界 | 全局约束 + Task 1/8 保留区透传 |
| §3.1/3.2 文件形状与字段规则 | Task 1/2 |
| §3.3 C# 模型 | Task 1（`DockModel` 扩展在 Task 4） |
| §3.4 校验/错误分类 | Task 2/3 |
| §4.1 WorkspaceStore | Task 3 |
| §4.2 dirty/revision | Task 7/8 |
| §4.3 三向退出/Closing 恰好一次 | Task 11/14 |
| §5.1 单操作状态机 | Task 8/9/11 |
| §5.2 切换事务阶段 | Task 9 |
| §5.3 浮动捕获/恢复/几何/refloat | Task 4 |
| §5.4 旧布局导入/仲裁/marker/停写 | Task 12/13/14 |
| §5.5 重置布局 | Task 10 |
| §6.1 未知视图占位 | Task 6/14 |
| §6.2 未知 dock 节点 | Task 2/3 |
| §6.3 未知字段跨周期 | Task 5 |
| §7 UI 命令/入口基线 | Task 15 |
| §8.1 测试清单 | 各任务 |
| §8.3 63 行反向验证 | Task 16 |
| §9.1 验收项 | Task 14/16 |
| §9.2 已知缺口 | Task 16 台账 |

**2. Placeholder scan:** 检查结果：

- 无 “TBD/TODO/实现以后再说”。
- 唯一需要回填的是入口基线 `sourceEvidence` 行号；plan 已写明“由 `ShellEntryExtractor` 实际输出回填”，不是手写占位。
- 测试表中“<实际行>”是提取器命令的一部分，不是计划占位。

**3. Type consistency:** 关键签名已统一：

- `WorkspaceDocumentJson.Write/Parse`、`WorkspaceDocumentValidator.Validate` 在 Task 1/2/3 一致。
- `FloatingWindowGroup` 在 Task 4/5/10 一致。
- `IWorkspaceShellAdapter` 在 Task 8 定义，Task 9/10/11/14 只加成员/使用，签名不回改。
- `WorkspaceCoordinator` 构造参数在 Task 8 一次定死，后续任务只加方法。
- `WorkspaceRuntimeServices`/`AppShell.WorkspaceRuntime` 在 Task 14 统一。

**4. Review Focus:** 五条均落到测试（见文首 `Review Focus` 的映射）。无未覆盖项。

---

<!-- PLAN-END -->

