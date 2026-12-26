# 12-17 架构 spec 剩余 Phase 3.3：Analysis ChatTool 接入 IEvidenceQuery

## Context

`docs/superpowers/specs/2026-12-17-shell-module-architecture-design.md` 的 Phase 1–2 与 Phase 3 其余条目已落地（SDD 台账任务 1–31 完成），唯一未实现的是 Phase 3 第 3 条：

> Analysis 中「摘要/搜索/引用」类工具切到 `IEvidenceQuery`（原始数据类工具保留 `IChatToolContext`）；MCP 宿主若使用 `IEvidenceQuery`，提供 headless 实现，不引用 App。

现状：
- `PeakCan.Host.Analysis/Evidence/IEvidenceQuery.cs` 已定义 `EvidenceQuery`/`EvidenceQueryPage`/`IEvidenceQuery` 与 `EvidenceQueryPaging`；只有 App 侧 `AppEvidenceQuery` 实现，**没有任何 ChatTool 调用它**。
- 现有 22 个桌面 / 19 个 MCP ChatTool 全部依赖 `IChatToolContext`，且都属于原始数据/计算类（DBC 定义查询、信号采样/统计/时序、NM 分析、watch list/分组/锚点等）；`EvidenceSummary`（Kind/Source/Channel/Timestamp/Label/Detail）无法承载这些工具的 DBC/信号语义。可落地的「摘要/搜索/引用」入口是新增一个共享工具 `query_evidence`，直接暴露 `IEvidenceQuery` 的摘要查询与分页能力；其余工具按 spec 保留在 `IChatToolContext`。
- MCP 宿主没有 `IEvidenceQuery` 实现，也没有 App 引用。

目标：新增共享 Analysis 工具 `query_evidence`；桌面端注入 `AppEvidenceQuery`，MCP 提供 `HeadlessEvidenceQuery`（基于 `HeadlessTraceStore` 帧，只产出有真实来源的 `Frame` 摘要，其余 Kind 返回空页不伪造），并更新工具清单对账与 MCP 表面快照。

## 方案

### 1. `QueryEvidenceTool`（Analysis，两端共享）

新文件 `src/PeakCan.Host.Analysis/ChatTools/QueryEvidenceTool.cs`：
- 继承 `ChatToolBase`，工具名 `query_evidence`，构造参数 `IEvidenceQuery query, ILogger<QueryEvidenceTool> logger`。
- 入参 schema（`kind` 必填）：
  - `kind`: enum `frame|signal|uds_transaction|uds_offline_transaction|anomaly|test_step` → `EvidenceKind`
  - `source_id` + `revision`：必须成对出现；成对时构造 `DataSourceKey(source_id, revision)` 传给 `EvidenceQuery.Source`；只给其一抛 `ArgumentException`（基类返回 `{"error","hint"}` 参数错误信封）
  - `channel_handle`（0..65535）、`from_microseconds`、`to_microseconds`、`offset`（默认 0）、`max_results`（默认 200）
  - 校验：未知 kind / 负值 / `from > to` → `ArgumentException`；kind 字符串大小写按固定 snake_case 映射
- 调用 `IEvidenceQuery.QueryAsync(new EvidenceQuery(...), ct)`，输出 JSON（snake_case，与既有工具一致）：
  ```json
  {"items":[{"kind":"frame","source_id":"...","revision":0,"channel_handle":1,
             "timestamp_microseconds":123,"label":"0x123","detail":null}],
   "total_count":5,"has_more":false}
  ```
- 说明：不做原始数据解码；`EvidenceKind` 没有生产者的类别由 `IEvidenceQuery` 返回空页（spec §2.6「不伪造数据」）。

### 2. 桌面端接线（App）

- `src/PeakCan.Host.App/ViewModels/Ai/AiConversationViewModel.cs`
  - 构造器末尾加可选参数 `IEvidenceQuery? evidenceQuery = null`（保持既有 3 参测试构造兼容）。
  - `BuildChatTools()` 在 `evidenceQuery` 非空时注册 `QueryEvidenceTool`（生产 DI 恒有；空时跳过，供不需要证据工具的既有单测）。
  - 系统提示工具清单 22 → 23，补 `query_evidence`（放摘要/证据行）。
- `src/PeakCan.Host.App/Composition/AppHostBuilder/ViewModelsBatch2Flow.cs`
  - `new AiConversationViewModel(...)` 传入 `evidenceQuery: sp.GetService<PeakCan.Host.Analysis.Evidence.IEvidenceQuery>()`（`AppServicesFlow` 已注册单例 `IEvidenceQuery → AppEvidenceQuery`）。
- `docs/mcp-usage.md` 的 MCP 工具差异表若列工具清单则补 `query_evidence`。

### 3. MCP headless 实现

- 新文件 `src/PeakCan.Host.Mcp/Context/HeadlessEvidenceQuery.cs`：`IEvidenceQuery`，构造注入 `HeadlessTraceStore`。
  - `QueryAsync`：`ct.ThrowIfCancellationRequested`；`Kind == Frame` 时遍历 `store.Entries` 与 `store.GetFrames(sourceId)`，生成 `EvidenceSummary(Frame, new DataSourceKey(sourceId, 0), frame.Channel, timestampUs, $"0x{frame.Id:X}", null)`；`Source` 用 Revision=0（headless 源加载后不可变，无版本概念，结果里显式返回 revision 供再次按源查询）。
  - 其余 `EvidenceKind`（Signal / UdsTransaction / UdsOfflineTransaction / Anomaly / TestStep）无 headless 生产者 → `EvidenceQueryPaging.Page([], query)` 空页。
  - 最终统一走 `EvidenceQueryPaging.Page(all, query)`，保持过滤/分页/上限钳制与 `AppEvidenceQuery` 同口径。
- `src/PeakCan.Host.Mcp/ToolCatalog.cs`：`Build(IChatToolContext ctx, SessionTools session, IEvidenceQuery evidenceQuery)` 新增参数，注册 `QueryEvidenceTool`（放到 `analysis` 数组）。
- `src/PeakCan.Host.Mcp/Program.cs`：构造 `new HeadlessEvidenceQuery(store)` 传入 `ToolCatalog.Build`。
- `src/PeakCan.Host.Mcp/Instructions.cs`：Usage order 增加 `query_evidence` 一行（触发快照更新）。

### 4. 测试（TDD：先 RED 再 GREEN）

只跑定向过滤器，不跑全量。

- 新建 `tests/PeakCan.Host.App.Tests/Services/ChatTools/QueryEvidenceToolTests.cs`：
  - 参数映射与输出字段（用 NSubstitute/手写 fake `IEvidenceQuery` 捕获 `EvidenceQuery`，断言 `kind/source/channel/time/offset/max_results` 正确传入，输出 `items/total_count/has_more` 与 snake_case 字段）；
  - `source_id` 缺 `revision`（及反向）返回 `error`；
  - 非法 kind、负 offset、`from > to` 返回 `error`；
  - 查询返回空页/`HasMore=true` 透传。
- 新建 `tests/PeakCan.Host.Mcp.Tests/Context/HeadlessEvidenceQueryTests.cs`：
  - 加载 `Fixtures/Can/Logging.asc` 后按 `Frame` 查询返回摘要，`source_id`/`revision=0`/`channel_handle`/时间窗过滤/分页正确；
  - 按不匹配的 `DataSourceKey` 过滤返回空；
  - 非 `Frame` Kind 返回空页（TotalCount=0, HasMore=false）。
- 修改既有测试：
  - `tests/PeakCan.Host.App.Tests/Services/ChatTools/ChatToolsRegressionTests.cs`：22→23，补构造 `QueryEvidenceTool`（用 fake `IEvidenceQuery`）。
  - `tests/PeakCan.Host.App.Tests/Services/ChatTools/ToolCatalogReconciliationTests.cs`：桌面 23 / MCP 20 / 共享 14；`GetDesktopToolNames` 构造 VM 时传入 `Substitute.For<IEvidenceQuery>()`；`ToolCatalog.Build` 传 `new HeadlessEvidenceQuery(store)`。
  - `tests/PeakCan.Host.Mcp.Tests/ToolCatalogTests.cs`：19→20，期望名单补 `query_evidence`；`ToolCatalog.Build` 传 `HeadlessEvidenceQuery`。
  - `tests/PeakCan.Host.Mcp.Tests/Contract/SurfaceSnapshotTests.cs`：`ToolCatalog.Build` 增加 `HeadlessEvidenceQuery(store)`；用 `PEAKCAN_MCP_UPDATE_SNAPSHOT=1` 重新生成 `tests/PeakCan.Host.Mcp.Tests/Fixtures/Contract/mcp-surface.snapshot.json`，检查 diff 只含新工具与 instructions 一行。
  - `tests/PeakCan.Host.App.Tests/Composition/AppHostBuilderTests.cs`：补断言 DI 构造的 `AiConversationViewModel` 的聊天工具包含 `query_evidence`（通过反射读 `_chatTools`），钉住 `ViewModelsBatch2Flow` 的接线。

### 5. 约束

- 不 commit / 不 push（除非用户明确要求）。
- 不跑全量测试；只跑本改动相关的 `--filter`。
- 改完代码主动调用 `code-reviewer`；测试失败如实贴输出。
- 不修改工作区 JSON、既有工具行为与接口（`IChatToolContext` 不变）。

## 验证

定向过滤器（在 `peakcan-host` 下）：

```bash
dotnet test tests/PeakCan.Host.App.Tests/PeakCan.Host.App.Tests.csproj --filter "FullyQualifiedName~QueryEvidenceToolTests|FullyQualifiedName~ChatToolsRegressionTests|FullyQualifiedName~ToolCatalogReconciliationTests|FullyQualifiedName~AppHostBuilderTests"
dotnet test tests/PeakCan.Host.Mcp.Tests/PeakCan.Host.Mcp.Tests.csproj --filter "FullyQualifiedName~HeadlessEvidenceQueryTests|FullyQualifiedName~ToolCatalogTests|FullyQualifiedName~SurfaceSnapshotTests|FullyQualifiedName~McpLayeringTests"
```

验收：两过滤器全绿；构建 0 警告；`McpLayeringTests` 证明 MCP 未引用 App/WPF/Infrastructure；`query_evidence` 在桌面与 MCP 均可用且输出符合 `EvidenceSummary` 字段约定。
