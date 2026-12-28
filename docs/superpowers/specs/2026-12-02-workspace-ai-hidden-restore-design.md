# 4e-2 子 spec：Hidden 视图的布局恢复路径

- 日期：2026-12-02
- 状态：已实施（hidden materialize 状态恢复与 AI Handoff 隐藏态处理：`7aa50fb0`（2026-12-02）及 `308e1db9 feat(workspace): reapply view state across hidden materialize and remove recreate`（2026-12-05）；2026-12-28 按 main 核对回填。原状态：设计已定稿，尚未实施）
- 上级：`2026-12-02-workspace-ai-handoff-design.md` §10 的 4e-2 批次
- 目标项目：`peakcan-host`
- 覆盖：`DefaultPlacement.Hidden` 视图在**布局恢复**路径上不被并集补回骨架
- **不覆盖**：4e-1 已交付的注册/骨架跳过/菜单/基线；4e-3 的三入口接线与链接反查

---

## 1. 为什么单独成批

4e-1 已交付 `DefaultPlacement.Hidden` 枚举值，以及**默认骨架**的跳过
（`WorkspaceDockLayoutBuilder.Build` 里的 `if (descriptor.DefaultPlacement == DefaultPlacement.Hidden) continue;`）。

但布局有**第二条路径**：启动时从 `LayoutStateStore` 恢复用户上次的布局。
`AppShell.UnionMissingDockedViews` 会把「快照里没有、但目录里有」的视图补回骨架。
它只跳过 `Floating`：

```csharp
// AppShell.xaml.cs:495（4e-1 结束时；4e-1 期间是 :484，插入注释后下移）
if (descriptor.DefaultPlacement == DefaultPlacement.Floating) continue;
```

`Hidden` 不在跳过列表里，于是：

1. 用户点菜单打开 `ai` 视图 → 它进了骨架；
2. 关闭应用（布局被保存，`ai` 在快照里）；
3. 重开 → 快照里有 `ai`，`UnionMissingDockedViews` 不补（已存在）→ **正常**；
4. **但**如果用户从未打开过 `ai`（快照里没有它），重开时 `IsViewVisible` 返回
   `true`（`ai` 不在 `MainTabs` 里，按既有判据视为可见），于是 `ai` 被**补进骨架**。

第 4 步是缺陷：`Hidden` 的语义是「默认收起」，用户没打开过它，恢复时不该凭空出现。
而这一步只在「首次升级到含 `ai` 的版本」时触发一次——因为一旦被补进骨架并保存，
后续快照里就有它了。**这正是最难测到的一类 bug**：只影响升级用户的首启动。

---

## 2. 改动

### 2.1 `UnionMissingDockedViews` 跳过 `Hidden`

```csharp
// AppShell.xaml.cs，替换现有第 484 行
// 白名单式：只有 Docked 才补回。新增任何「非默认可见」的 DefaultPlacement 值
// 都自动被排除，不需要回来改这里。
if (descriptor.DefaultPlacement is not DefaultPlacement.Docked)
    continue;
```

**为什么用 `is not Docked` 而不是 `is Floating or Hidden`**（审查修正）：后者是**黑名单**——
将来加第三种枚举值（比如 `Collapsed`）时，这里会静默地把新值当成「该补回」。
写成白名单，新增枚举值默认不补，必须显式加入才补，方向安全。

`Floating` 不补是因为它不在快照的停靠树里（浮动窗口单独存）；`Hidden` 不补是因为
产品决定它默认不占地方。

**必须与 `IsViewVisible` 的判据解耦**：不要通过把 `ai` 加进 `MainTabs` 或改
`IsMainViewVisible` 来「顺便」修掉。那会把 `ai` 绑进「可见性偏好」体系，
而它不是用户可开关的主标签，只是默认收起。两条判据管两件事，混在一起会让
`pref:visible-main-tabs` 的语义漂移。

### 2.2 序列化往返（确认项，可能无需改动）

`LayoutStateStore` 持久化的是 `DockLayoutJson`（AvalonDock 布局快照）+ `InstanceTypes`
（实例→类型映射）。`DefaultPlacement` 本身**不参与序列化**——它是目录元数据，
每次启动从 `WorkspaceViewCatalog` 重建。

所以「已打开的 `ai` 视图恢复后不被再次隐藏」这一条**不需要额外代码**：
- 用户打开过 `ai` → 它在 `DockLayoutJson` 里 → 反序列化后已存在 → 并集跳过它（`alreadyPresent`）；
- 用户没打开过 → 不在快照里 → 2.1 的跳过生效。

**待实施时确认**：`AdoptPersistedInstances` 是否会因为 `ai` 是 `Hidden` 而拒绝采纳它。
预期不会（它只读 `InstanceTypes`，与 `DefaultPlacement` 无关），但必须跑一次往返测试。

### 2.3 旧布局文件分支（实施时发现，必须处理）

`AdoptPersistedInstances` 有一个**旧文件兜底分支**（`AppShell.xaml.cs:433-435`）：
当存档里没有 `InstanceTypes`（2c 之前的版本）时，它给**目录里每个类型**各登记一个实例：

```csharp
foreach (var descriptor in _viewRegistry.MenuItems())
    _viewController.AdoptInstance(descriptor.ViewTypeId, descriptor.ViewTypeId, 1);
```

这会把 `Hidden` 的 `ai` 也登记进去。后果不是立刻可见（`ai` 是 `Single`，
而 `authoritative` 判据只对 `Multiple` 生效），但会**污染下一次保存的 `InstanceTypes`**——
升级用户的存档里凭空多出一条 `ai` 实例记录。

**修法**：该循环同样跳过 `Hidden`（与 §2.1 同一判据）：

```csharp
foreach (var descriptor in _viewRegistry.MenuItems())
{
    if (descriptor.DefaultPlacement == DefaultPlacement.Hidden) continue;
    _viewController.AdoptInstance(descriptor.ViewTypeId, descriptor.ViewTypeId, 1);
}
```

**为什么 `Floating` 这里不跳过**（审查修正）：`WorkspaceViewController.Materialize`
会在首次物化时自动补登记（`WorkspaceViewController.cs:233-236`，`if (!alreadyAllocated)
_allocator.Adopt(...)`）。所以这里跳过 `Floating` 并不会让它「打不开」——菜单点击时
会自动登记。既然补登记有兜底，本分支的语义就只剩「旧文件升级时预置哪些实例」，
`Hidden` 不该被预置（连「默认存在」都不该有），`Floating` 预置与否无实质差别，
保守起见保持原样不跳过。

> 这一条是本 spec 定稿后回源码核实时发现的，原 4e-2 描述里没有。
> 它和 §2.1 是同一类遗漏：**所有「遍历目录 → 补视图/补实例」的地方都要认 `Hidden`**。

---

### 2.4 通用原则：所有「遍历目录 → 补东西」的地方都要认 `Hidden`

全仓共有三处遍历 `MenuItems()` 做「补视图/补实例」：

| 位置 | 作用 | 4e-1 后状态 | 本批处理 |
|---|---|---|---|
| `WorkspaceDockLayoutBuilder.cs:27` | 构建默认骨架 | ✅ 已跳过 `Hidden` | 无 |
| `AppShell.xaml.cs:482` | 布局恢复的并集 | ❌ 只跳过 `Floating` | §2.1 |
| `AppShell.xaml.cs:434` | 旧文件实例兜底 | ❌ 不跳过任何 | §2.3 |

**这是一类问题，不是两个孤例**。新增第三种 `DefaultPlacement` 时，这三处都必须检查。
建议在 `DefaultPlacement` 枚举的 XML 注释里写一句提醒（4e-1 已写「与 Floating 不同」，
可再补「三处遍历点」的具体位置）。

---

## 3. 测试

| 测试类 | 覆盖 | 反向验证锚点 |
|---|---|---|
| `AiViewRestoreTests`（新） | 快照里**没有** `ai` → 恢复后骨架里也没有它 | 去掉 2.1 的 `Hidden` 跳过 → 断言红 |
| 同上 | 快照里**有** `ai`（用户打开过）→ 恢复后它在骨架里，不被隐藏 | 给 `Hidden` 加无条件剪枝 → 断言红 |
| 同上 | 旧存档（无 `InstanceTypes`）→ 保存后的 `InstanceTypes` **不含** `ai` | 去掉 2.3 的跳过 → 断言红 |
| 同上 | `Floating` 视图的既有行为不变（回归守卫） | 把 `Floating` 从跳过列表删掉 → 既有测试红 |
| `EntryBaselineReconciliationTests` | 已由 4e-1 覆盖（88 条、`cmd:ShowAiView`→`view:ai`） | — |

**测试构造方式**：参照 `AppShellDockShellTests` 的 `NewShell` + `ShowShell` + 手写
`DockLayoutJson`。已有 `FourViewSplitJson()` / `MainOnlySplitJson()` 两个 fixture 可复用，
新增一个「不含 ai 的四视图快照」。

### 3.1 反向验证必须做

2.1 只改一行，很容易写出「无论改不改都绿」的测试。必须：
1. 先确认新测试在**未改** `UnionMissingDockedViews` 时红（这是 RED）；
2. 改完后绿；
3. 再把 `Hidden` 从跳过列表移除，确认重新变红（这是反向验证）。

---

## 4. 边界

- **不做**：`Hidden` 视图的「用户显式隐藏」状态持久化。当前 `Hidden` 是静态产品决定，
  不是用户可切换的状态。将来若要「用户隐藏某个视图并记住」，需要独立的
  `UserHiddenViewIds` 持久化，与本批无关。
- **不做**：改 `IsViewVisible` / `IsMainViewVisible` 的判据（见 §2.1）。
- **不做**：`ai` 之外的任何视图改用 `Hidden`。

---

## 5. 验收

| 步骤 | 预期 |
|---|---|
| 全新安装（无布局存档）→ 启动 | 骨架里没有 `ai`；「视图 ▸ AI 分析」菜单可打开它 |
| 打开 `ai` → 关闭应用 → 重开 | `ai` 仍在骨架里（用户开过，属于用户布局） |
| 打开 `ai` → 经菜单「关闭当前视图(_W)」移除 → 重开 | `ai` 不在骨架里；菜单仍可再次打开 |
| 从未打开 `ai` → 重开（升级用户场景） | `ai` **不**被并集补回 |
| 浮动视图（既有）| 行为不变 |
