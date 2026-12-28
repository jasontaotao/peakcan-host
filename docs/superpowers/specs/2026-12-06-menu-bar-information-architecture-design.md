# 菜单栏信息架构设计

**日期：** 2026-12-06
**状态：** 已实施（`1f9d260f feat(menu): generate the view menu from the catalog` 等，2026-12-06 落地，计划 `2026-12-06-menu-bar-information-architecture.md`；2026-12-28 按 main 核对回填。原状态：待评审）
**关联：** `2026-11-29-canoe-workspace-design.md` §4.1（目录是唯一入口来源）、§5.2（窗口菜单由目录生成、模态设置保持模态）

## 1. 背景

当前 `AppShell.xaml` 的顶层菜单是 文件 / 工作区 / 视图 / 窗口。问题集中在三处：

1. **视图菜单二十余项平铺、手写在 XAML 里。** 目录（`WorkspaceViewCatalog`）是唯一注册点，菜单却是第二份手工清单。`EntryBaselineReconciliationTests.Every_Catalog_View_Has_A_Menu_Entry_That_Opens_It` 就是为了补这个洞：它维护一张「视图 ID → 菜单命令」的表，新增视图时必须同时改目录、XAML 和测试三处。
2. **没有统一的设置入口。** 连接设置、SecOC 设置只存在于工具栏按钮；AI Provider 设置在 AI 视图内；日志目录入口在 DBC/HIL 视图内。用户找不到「所有配置在哪」。
3. **文件菜单混了文档动作和数据导入。** 「打开 DBC…」是数据源导入，不是文档生命周期；DBC 视图内部已有同样的按钮。

`docs/canoe-ui-prototype.html` 里的九项顶层菜单和六组「窗口」启动器**不采纳**：它把可停靠视图、独立窗口、模态设置混在同一菜单里，且顶层多数项没有真实命令。

## 2. 目标

- 视图菜单由目录生成，新增视图只改 `WorkspaceViewCatalog` 一处。
- 顶层菜单收敛到 5 个，每个菜单项都有真实命令。
- 模态设置获得统一入口（工具菜单）。
- 不改变现有视图的打开行为（快捷键、复合入口、右键、工具栏仍然可用）。

## 3. 非目标

- **帮助菜单**：没有关于窗口、快捷键说明页等真实内容，建了就是假入口。等有内容再加。
- **AI Provider 全局设置**：设置目前由 AI 视图内的转发层承担，迁到工具菜单是另一条独立改造。
- **统一资源库（DBC / A2L / ODX）**：导入入口留在各自视图内。
- **快捷键目录化**：`Window.InputBindings` 仍手写，本期只让菜单显示的手势文本来自目录。
- **文件菜单的「保存」语义重构**：`SaveCurrentCommand` 按当前页分流的问题保留，另行处理。

## 4. 顶层菜单

```
文件   工作区   视图   工具   窗口
```

`窗口` 保持现状：`ItemsSource="{Binding WindowHost.OpenWindows}"`，职责是唤回已打开的二级窗口，不是视图启动器。

### 4.1 文件菜单

只移除一项：

- 删除「打开 DBC(_D)...」。DBC 视图内部已有「打开 DBC...」按钮（`DbcView.xaml:13`），且视图菜单可以打开 DBC 视图。文件菜单只保留文档生命周期动作。

其余菜单项不动。

### 4.2 工作区菜单

不动。

### 4.3 视图菜单

结构改为纯目录分组：

```
视图
├ 实时测量 ▸ 追踪 / 信号数据 / 信号曲线 / 统计 / 录制
├ 发送与台架 ▸ 发送 / 台架 / 回放
├ 离线分析 ▸ DBC / 追踪查看器 / UDS 日志分析 / AI 分析
├ 诊断与标定 ▸ UDS 会话 / DID / 例程 / DTC / 刷写 / XCP
└ 自动化 ▸ 脚本 / HIL 测试 / ECU 脚本编辑器
```

- 前 5 组由目录生成，组顺序固定（常量表），组内按 `MenuOrder` 排序。
- **WPF 限制**：同一个 `MenuItem` 不能同时设置 `ItemsSource` 和手写子项（运行时抛「项集合必须为空」）。因此 `视图` 菜单保持纯目录；非视图项按语义就近安置：
  - `工作区`：新建追踪 / 移除追踪 / 关闭当前视图 / 打开诊断组合 / 打开信号组合
  - `工具`：连接设置 / SecOC 设置 / 打开日志目录 / 主标签 / 紧凑表格
- `ai` 虽然 `DefaultPlacement.Hidden`，仍必须出现在菜单里——它是该视图的唯一入口，**不能按承载方式过滤**。

分组归属：

| 组 | 视图 ID |
|---|---|
| 实时测量 | `trace`, `signal.data`, `signal.graphics`, `stats`, `record` |
| 发送与台架 | `send`, `bench`, `replay` |
| 离线分析 | `dbc`, `traceviewer`, `uds.logAnalysis`, `ai` |
| 诊断与标定 | `uds.session`, `uds.did`, `uds.routine`, `uds.dtc`, `uds.flash`, `xcp.realtime` |
| 自动化 | `script`, `hil`, `ecu.editor` |

`MenuGroup` 为空的视图归入「其他」组，排在最后。生产目录必须无空组（测试守卫）。

> 注：`multiframe` 已由 `2026-12-06-unified-transmit-view-design.md` 退役并合并进 `send`。本节表格按该 spec 生效后的目录计（21 个视图）；本文其他处的 22 项计数随该实现同步改为 21。

### 4.4 工具菜单

```
工具
├ 连接设置…        → OpenConnectionSettingsCommand（已有）
├ SecOC 设置…      → OpenSecOcSettingsCommand（已有）
└ 打开日志目录      → 新增 OpenLogDirectoryCommand
```

`OpenLogDirectoryCommand`：

- 目录存在 → `Process.Start` 打开资源管理器。
- 目录不存在 → `StatusMessage = "日志目录不存在：<path>"`，不抛异常、不静默。
- 启动失败 → `StatusMessage = "无法打开日志目录：<message>"`。

三项都是模态窗口或外部动作，不进入工作区视图目录。

## 5. 数据模型

### 5.1 `ViewDescriptor` 扩展

在 record 末尾追加两个可选参数（保持现有 21 处注册点的位置参数兼容）：

```csharp
public sealed record ViewDescriptor(
    string ViewTypeId,
    string Title,
    string Category,
    ViewCapability Capabilities,
    ViewInstancePolicy InstancePolicy,
    DefaultPlacement DefaultPlacement,
    Func<string, ViewInstance> Factory,
    int MenuOrder = 0,
    string? MenuGroup = null,      // 用户可见分组；null = 「其他」
    string? ShortcutText = null);  // 仅显示用，如 "Ctrl+1"
```

`ShortcutText` 只影响菜单显示。真实快捷键仍由 `AppShell.xaml` 的 `InputBindings` 承担，两者用测试对齐。

### 5.2 目录派生分组

`WorkspaceViewRegistry` 新增：

```csharp
public sealed record ViewMenuGroup(string Title, IReadOnlyList<ViewDescriptor> Views);

public IReadOnlyList<ViewMenuGroup> MenuGroups();
```

规则：

- 组顺序由固定常量表决定：`实时测量, 发送与台架, 离线分析, 诊断与标定, 自动化, 其他`。
- 组内按 `MenuOrder` 升序，同序按 `ViewTypeId` 序数排序（确定性）。
- 空组不返回。
- 只读查询，绝不调用 `Factory`。
- 不按 `DefaultPlacement` 过滤。

### 5.3 统一打开命令

`AppShellViewModel` 新增：

```csharp
[RelayCommand]
private void OpenView(string? viewTypeId)
```

行为按 `viewTypeId` 分派，与原 `ShowXxxCommand` 等价：

| 情形 | 行为 |
|---|---|
| 未知或空 ID | `StatusMessage = "未知视图：<id>"`，直接返回 |
| `record` | 走现有 `ToggleRecordingPanel()` 逻辑（保留开/关语义） |
| `script` | 索引已是脚本时也显式 `ViewActivated("script")`——Floating 视图赋值同值不发通知，必须补一次置前意图 |
| `ecu.editor` | 先 `_ecuScriptEditorViewModel.SeedIfEmpty(_hilViewModel.EcuScriptPath)`，再 `ViewActivated` |
| `bench` | `_benchPanelViewModel` 为 null → `StatusMessage = "台架面板不可用：未注入 BenchPanelViewModel"`；否则 `ViewActivated` |
| 属于右栏的视图（`send`, `signal.data`, `signal.graphics`, `stats`） | 找到下标（≥0）时同步 `SelectedRightTabIndex`，再 `ViewActivated` |
| 其余 | `ViewActivated?.Invoke(viewTypeId)` |

特例表是临时手段：它保留现有行为，不把「打开前的副作用」塞进 `ViewDescriptor`（record 保持纯数据）。后续若要彻底目录化，再引入明确的 `OpenHook` 抽象。

现有 `ShowXxxCommand` **全部保留**。快捷键、复合入口、工具栏、旧测试仍绑它们；它们内部改为调用 `OpenView`（复合入口除外），保证两条路径行为不分叉。

### 5.4 XAML 绑定

`AppShellViewModel` 暴露可观察属性：

```csharp
[ObservableProperty]
private IReadOnlyList<ViewMenuGroup> _viewMenuGroups = [];
```

目录在启动时构建一次。`AppShell.xaml.cs` 的 `InitializeDockShell()` 在赋值 `_viewRegistry` 之后立即设置 `shell.ViewMenuGroups = _viewRegistry.MenuGroups()`（`TestViewRegistry` 注入路径同样设置，便于测试验证菜单）。用 `[ObservableProperty]` 而不是只读属性，是因为 XAML 的绑定在 `InitializeComponent()` 时就已建立，只读属性赋值不会发通知，菜单会静默为空。

`视图` 菜单：

```xml
<MenuItem Header="视图(_V)" ItemsSource="{Binding ViewMenuGroups}">
    <MenuItem.ItemContainerStyle>
        <Style TargetType="MenuItem">
            <Setter Property="Header" Value="{Binding Title}" />
            <Setter Property="ItemsSource" Value="{Binding Views}" />
            <Setter Property="ItemContainerStyle">
                <Setter.Value>
                    <Style TargetType="MenuItem">
                        <Setter Property="Header" Value="{Binding Title}" />
                        <Setter Property="InputGestureText" Value="{Binding ShortcutText}" />
                        <Setter Property="Command"
                                Value="{Binding DataContext.OpenViewCommand,
                                                RelativeSource={RelativeSource AncestorType=Menu}}" />
                        <Setter Property="CommandParameter" Value="{Binding ViewTypeId}" />
                    </Style>
                </Setter.Value>
            </Setter>
        </Style>
    </MenuItem.ItemContainerStyle>
    <Separator />
    <MenuItem Header="新建追踪(_N)" Command="{Binding AddTraceInstanceCommand}" />
    ...
</MenuItem>
```

手写的逐视图 `MenuItem` 全部删除（按当前目录为 21 项）。

## 6. 受影响的既有测试

| 测试 | 变更 |
|---|---|
| `EntryBaselineReconciliationTests.Every_Catalog_View_Has_A_Menu_Entry_That_Opens_It` | 改为断言 `MenuGroups()` 展平后的视图 ID 集合等于 `catalog.All`；不再维护「视图 ID → 命令」表。另加静态扫描：`视图` 菜单绑定 `ViewMenuGroups`，且 XAML 不再包含逐视图菜单命令。 |
| `AppShellShortcutLayoutTests.Advertised_Menu_Gestures_Are_Actually_Bound` | 保留字面量检查；新增目录侧检查：每个非空 `ShortcutText` 必须有对应 `KeyBinding`。 |
| `EntryBaselineReconciliationTests` 其余用例 | 不变。`ShellEntryExtractor` 仍能从 `ViewSwitchFlow.cs` 提取 `[RelayCommand]` 命令名，基线对账不因删除 XAML 菜单项而失效。 |

## 7. 测试计划

新增：

1. `ViewMenuGroupTests`
   - 每个注册视图恰好出现在一个组。
   - 组顺序等于常量表顺序。
   - 组内按 `MenuOrder` 排序。
   - `MenuGroup = null` 归「其他」且排最后。
   - `MenuGroups()` 不调用工厂（用会抛异常的 `Factory` 验证）。
2. `WorkspaceViewCatalogTests`
   - 生产形状目录（21 视图）中每个 `MenuGroup` 非空。
   - 21 个视图全部出现在 `MenuGroups()`。
3. `AppShellViewModel.OpenView` 测试（参数化）
   - 每个单视图 ID → `ViewActivated` 收到同一 ID。
   - `record` → 走 toggle。
   - 未知 ID → `StatusMessage` 明确，不抛。
   - `ecu.editor` 种子仍发生。
   - `bench` 未注入时给出状态消息。
   - 右栏视图同步 `SelectedRightTabIndex`。
4. `OpenLogDirectoryCommand` 测试
   - 目录不存在时 `StatusMessage` 含绝对路径。
   - 不抛出未处理异常。
5. XAML 结构守卫
   - `视图` 菜单 `ItemsSource="{Binding ViewMenuGroups}"`。
   - 不再存在 `Command="{Binding ShowTraceCommand}"` 形式的视图菜单项（视图菜单范围内）。
   - `文件` 菜单不再包含「打开 DBC」。

## 8. 风险与对策

| 风险 | 对策 |
|---|---|
| WPF 数据绑定写错不会编译期发现，菜单静默为空 | XAML 结构守卫 + 创建 `AppShell` 的冒烟测试断言 `ViewMenuGroups` 非空 |
| `OpenView` 特例与原 `ShowXxxCommand` 行为分叉 | 逐视图参数化测试对照；旧命令改为委托 `OpenView` |
| 分组漂移（新增视图忘标组） | 生产目录测试要求 `MenuGroup` 非空；空组归「其他」并在测试中禁止 |
| 删除 XAML 菜单项影响入口基线对账 | 保留 `ViewSwitchFlow` 命令；`ShellEntryExtractor` 仍可提取 |
| `record` 的 check 状态显示丢失 | 行为保持 toggle；菜单项不再显示勾选态。快捷键 Ctrl+R 与工具栏不受影响。记为已知取舍 |

## 9. 验收标准

- 顶层菜单恰好 5 个：文件 / 工作区 / 视图 / 工具 / 窗口。
- `视图` 菜单由 5 个目录组 + 4 个手写动作/复合入口构成，覆盖全部 21 个视图。
- 新增视图只需在 `WorkspaceViewCatalog` 注册并指定 `MenuGroup`，菜单自动出现。
- 工具菜单三项均可执行，失败路径有状态消息。
- 文件菜单不再包含「打开 DBC…」。
- 定向测试全绿，不新增弹窗、不影响桌面。
