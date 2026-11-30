# ADR: 工作台停靠库选型（AvalonDock）

- **状态**: **Accepted (自动化部分)** — 自动化项按预期为 **20 PASS + 1 UNVERIFIED**，并非全线绿：定向单测 45/45 引用 Task 报告，**未在 HEAD `b37bb0c3` 重跑**；探针于 HEAD `b37bb0c3` 各跑一次，`--selftest` 8 PASS + 1 UNVERIFIED（`multi-monitor-drag`）、`--trace-identity` 8/8、`--control-remount` 4/4。**多显示器指标未人工验收**（本机自 2026-11-30 起已具备双屏 150%/100%，程序化路径见 `--mixed-dpi-drag` 8/8，但真实鼠标拖拽仍待人工）；Ms-PL 已获用户口头接受，待书面确认。完整切片通过仍需 `2026-11-29-workspace-spike-checklist.md` 的 H1–H9 验收（自动项按证据、人工项及真实路径子项签字）。
- **日期**: 2026-11-29
- **决策范围**: 总 spec `2026-11-29-canoe-workspace-design.md` §4.2 Workspace Dock Controller 的技术底座
- **相关任务**: Task 3（停靠库评估）、Task 5（`IWorkspaceDockHost` 适配器）、Task 6（WebView2 / ScottPlot 重挂载验证）
- **探针工程**: `spike/DockingProbe/`（可丢弃，未加入 `PeakCan.Host.slnx`）

---

## 1. 决策

选用 **Dirkster.AvalonDock `5.1.0`**，通过仓库集中包管理固定版本：

```xml
<!-- Directory.Packages.props -->
<PackageVersion Include="Dirkster.AvalonDock" Version="5.1.0" />
```

消费端（Task 5 的 csproj）只写无版本引用：

```xml
<PackageReference Include="Dirkster.AvalonDock" />
```

> **注意**：仓库启用了 CPM（`ManagePackageVersionsCentrally=true`）。在
> `PackageReference` 上再写 `Version` 会触发 NU1008，restore 直接失败。
> 版本只能出现在 `Directory.Packages.props`。

**许可实际为 Ms-PL，不是任务背景中假设的 MIT。** Ms-PL 允许闭源商用且无运行时费用，
但这是一个需要用户显式确认的偏差（详见 §5 与 §7）。

---

## 2. 候选对比

| 候选 | 许可 / 费用 | 与 `x86 + net10.0-windows + WPF` 的匹配 | 结论 |
|---|---|---|---|
| **Dirkster.AvalonDock 5.1.0** | **Ms-PL**，开源，无运行时费用 | 包内直接提供 `net10.0-windows7.0` 资产，纯托管、无原生依赖；支持 `LayoutContent.Float()` / `DockingManager.DockAllFloatingWindows()`、布局模型与主题 | **选定**，五条指标实测见 §4 |
| Syncfusion WPF Docking | 商业授权，需付费订阅；社区版有营收/人数门槛 | 功能完整，但属于付费选项 | 用户已排除付费方案，未做工程验证 |
| Actipro Docking & MDI | 商业授权，按开发者付费 | 功能完整，但属于付费选项 | 用户已排除付费方案，未做工程验证 |
| 自研简化停靠器 | 无第三方许可成本 | 完全可控，但拖放、浮动窗、DPI、布局序列化和测试成本高 | 仅作为失败回退（§8），不作为首选 |

不采用 Xceed 官方 AvalonDock 商业版：同样是付费路线，且不是用户指定的 Dirkster 分支。

---

## 3. 探针工程怎么建

`spike/DockingProbe/` 是一个独立的 WPF `Exe` 工程：

- `TargetFramework=net10.0-windows`、`PlatformTarget=x86`、`UseWPF=true`，与主程序一致。
- `ApplicationManifest=app.manifest`，声明 **PerMonitorV2**。主程序原先没有 manifest
  （默认 SystemAware），已于 2026-11-30 补齐同名声明（见 §4 指标 4）。
- 引用 `Dirkster.AvalonDock`（版本来自 `Directory.Packages.props`）。
- **没有加入 `PeakCan.Host.slnx`**：探针是一次性诊断工具，加入解决方案只会拖慢常规构建。
  需要时单独构建：

```bash
dotnet build spike/DockingProbe/DockingProbe.csproj -c Release
```

两种运行模式：

```bash
# 自动化自检：跑五条指标，写 JSON，失败退出码 2
spike/DockingProbe/bin/Release/net10.0-windows/DockingProbe.exe --selftest --out spike/DockingProbe/artifacts/selftest-report.json

# 交互模式：带 Float / Dock 按钮，供人工做多显示器与 150% 拖拽验收
spike/DockingProbe/bin/Release/net10.0-windows/DockingProbe.exe
```

Task 5 起增加第三种模式（真实 `TraceView` 实例保活，见 §5.1）：

```bash
spike/DockingProbe/bin/Release/net10.0-windows/DockingProbe.exe --trace-identity --out spike/DockingProbe/artifacts/trace-identity-report.json
```

自检内容不是"构建通过即认为兼容"，而是真实创建 WPF `Window`、`DockingManager`、
`LayoutAnchorable`、`ProbeView`，并执行真实的浮动/停靠往返；结果写 JSON，失败时
`Shutdown(2)`。看门狗 60 秒，避免 Dispatcher 卡死。

自检整体结论分三档：`pass`（全部 pass）、`partial`（存在 `unverified`/`partial`，退出码 1）、
`fail`（存在 `fail`，退出码 2）。**本机因多显示器未验证，整体结论是 `partial`，不是 `pass`。**
`unverified` 不会被静默算成通过。

---

## 4. 五条硬指标实测

测试环境（自检 JSON 记录）：

- OS `Microsoft Windows 10.0.26300`（Windows 11）
- Runtime `.NET 10.0.12`
- 显示器 **1 台**，工作区 `2560x1528`，DPI `144`（150%）
- 进程 DPI 感知：**PerMonitorAware**（探针带 PerMonitorV2 manifest）
- AvalonDock assembly `5.1.0.0`，目标框架 `.NETCoreApp,Version=v10.0`

### 指标 1：x86 构建 — ✅ 通过

- `dotnet build spike/DockingProbe/DockingProbe.csproj -c Release`：**0 warning / 0 error**，
  无 AnyCPU 回退、无 RID、无 NU1701/MSB3270 警告。
- 运行期证明：`Is64BitProcess=False`、`ProcessArchitecture=X86`、`PointerSize=4`。
- 产物 PE 头 `Machine=0x014C`（I386/x86）。
- 主程序构建未受影响：`dotnet build src/PeakCan.Host.App/PeakCan.Host.App.csproj -c Debug`
  仍然 **0 warning / 0 error**（约 21 秒）。

### 指标 2：.NET 10 兼容 — ✅ 通过

- `net10.0-windows` 探针成功加载 AvalonDock 的 `net10.0-windows7.0` 资产。
- 反射枚举 **452 个类型**，无 `TypeLoadException` / `FileLoadException`。
- 成功构造 `DockingManager`、`LayoutRoot`、`GenericTheme`。
- 窗口真实出现：`IsVisible=True`、`PresentationSource` 非空、HWND 非零、
  `IsWindowVisible=True`、内容 `Loaded=True`。
- 主窗口 `DockingManager` 实测尺寸 `885.3 x 562.7`，`ProbeView` `879.3 x 535.7`。

### 指标 3：同一 View 跨 Window 重挂载 — ✅ 通过

两条路径都验证，且都用 `ReferenceEquals` 断言实例身份，而不是"看起来还在"：

**3a. 停靠面板 ↔ 轻量外壳 Window（对应总 spec §4.2 的浮动外壳）**

- 把同一个 `ProbeView` 从 `LayoutAnchorable.Content` 取出，挂到普通 WPF `Window.Content`，
  再放回 `LayoutAnchorable.Content`。
- 结果：`viewLoadedAfterDetach=False`（确实卸载）、`inShell=True`、`shellDpi=1.50`、
  `backInDock=True`、`SameViewModel=True`、`Counter=42`、`MarkerSame=True`、
  `Frames=3`、`Note=state-preserved`。

**3b. AvalonDock 自身 Float / 停靠回主布局**

- `LayoutAnchorable.Float()` 后：`IsFloating=True`，生成
  `LayoutAnchorableFloatingWindowControl`，`IsVisible=True`、`IsLoaded=True`；
  在浮动窗口的宿主内容树中找到**恰好 1 个**同一个 `ProbeView` 实例；
  `Anchorable.Content`、`DataContext`、`Counter`、`Marker` 全部保持；
  浮动窗口 DPI scale `1.50`。
- 停靠回来：`IsFloating=False`，主窗口视觉树中**恰好 1 个**同一个 `ProbeView`；
  `PresentationSource` 回到主窗口；实例与业务状态仍全部保持。
- **重要限制（实测）**：单独调用 `LayoutContent.Dock()` **不会**把单窗格内容停靠回来
  （`perContentDockWorked=False`）。AvalonDock 5.1.0 源码注释已承认该问题：浮动后原窗格
  被回收，`Dock()` 的兜底搜索不排除浮动窗内的窗格，可能把内容放回浮动窗自身。
  必须调用 `DockingManager.DockAllFloatingWindows()`，实测才成功停靠
  （`dockedBack=True`、`sourceBackToMain=True`）。

### 指标 4：DPI / 多显示器 — ⚠️ 部分验证

**已验证（150% 单显示器）**

- 探针进程为 PerMonitorV2；窗口 DPI 实测 `144`（150%），WPF `DpiScale=1.50x1.50`。
- 在 150% 下完成布局、浮动、停靠往返，无异常、无空布局；浮动窗口 DPI scale 也是 `1.50`。
- 主程序原先**没有** `app.manifest`（探针不带 manifest 时实测为 `SystemAware`）。该缺口已于
  2026-11-30 补齐：`src/PeakCan.Host.App/app.manifest` 声明 PerMonitorV2，csproj 通过
  `<ApplicationManifest>` 引用，Release 构建产物内可检出 `PerMonitorV2` 字符串。主程序在
  双屏/混合 DPI 下的**运行时行为仍未验证**（需 H4 人工执行）。

**未验证（必须人工补验）**

- 真实鼠标拖拽（UI Automation 或人工）仍未签字。`Float()` 是程序化路径，不等于拖拽路径。
- 运行时修改缩放、断开副屏后的窗口唤回（H4）未验证。

**环境变更（2026-11-30）**：本机已从单屏变为双屏——主屏 BOE 2560×1600 @150%，
副屏 RTK2555 1920×1080 @100%（探针 PerMonitorV2 实测 `monitorCount=2`、`dpi=144x144` / `dpi=96x96`）。
原先"本机只有 1 台显示器"的前提不再成立。

**混合 DPI 程序化诊断（`--mixed-dpi-drag`，commit `130e2095`，8/8 PASS）**

- 反射调用库 `DragService.UpdateMouseLocation`（真实拖拽走的同一条判定路径），
  把浮动窗搬到 100% 副屏后测量主屏宿主命中、overlay 定位与 drop target 枚举。
- baseline（浮动窗在主屏）与 mixed（浮动窗在副屏）结果**完全一致**：`managerHit=True`、
  `overlayVisible=True`、overlay 对齐主窗客户区、5 个 drop target 矩形逐字节相同。
- 决定性用例：浮动窗在副屏时，鼠标落在主屏 5 个图标中心（DIP×1.5 转物理），**5/5 命中 target**。
- **限定**：程序化调用绕过了 Windows 的模态移动循环（`WM_ENTERSIZEMOVE`/`WM_MOVING`/`WM_EXITSIZEMOVE`），
  因此该结果**不能**替代真实鼠标拖拽验收。库源码注释（issue #587）指出跨不同 DPI 显示器拖拽
  可能让该模态循环异常结束，这条风险仍须人工路径确认。
- 交互探针已加 `DragDiagnostics`：记录上述 Win32 消息与库内部状态。用户实测日志显示
  消息序列完整、合并层跟随主窗口移动，**未复现缺陷**。

人工验收步骤见 §9。

### 指标 5：许可 — ⚠️ 通过但偏离任务假设（Ms-PL，非 MIT）

- 实际消费的两个包（`Dirkster.AvalonDock`、`Dirkster.AvalonDock.Core` 5.1.0）的
  `LICENSE` 文件首行为 **Ms-PL / Microsoft Public License**。
- 两者 LICENSE 文件 SHA-256 相同：
  `570DE0A164DF407BEAC57DEE70429E807B2A0AD14BCBB6F245AB2EEE28FA47F5`。
- 实质条件满足：允许闭源商用、无运行时费用、无 license key / 激活服务。
- 义务（Ms-PL §3）：
  - §3(A) 不授予商标许可：不得使用贡献者的名称、Logo、商标；
  - §3(B) 专利报复终止：若对贡献者发起专利诉讼，依本许可获得的专利许可自动终止；
  - §3(C) 保留版权、专利、商标、署名通知；
  - §3(D) 源码形式再分发必须继续使用 Ms-PL；二进制分发必须使用符合 Ms-PL 的许可；
  - §3(E) 软件按 "as-is" 提供，无担保。
- **不能把这条写成 "MIT 通过"**。用户已口头接受 Ms-PL（2026-11-29），仍待书面确认。

### 结果汇总

| # | 指标 | 结果 | 关键证据 |
|---|---|---|---|
| 1 | x86 构建 | ✅ | 0 warning；PE `0x014C`；运行期 `X86` / `Is64BitProcess=False` |
| 2 | .NET 10 兼容 | ✅ | 452 类型加载；窗口真实出现；无 TypeLoad/FileLoad |
| 3 | 同 View 跨 Window 重挂载 | ✅ | 两条路径均 `ReferenceEquals` + 业务状态保持 |
| 4 | DPI / 多显示器 | ⚠️ 部分 | 150% 实测通过；多显示器拖拽**未验证** |
| 5 | 许可 | ⚠️ 通过但偏离 | **Ms-PL（非 MIT）**，闭源商用/无运行时费用成立 |

---

## 5. Task 5 必须遵守的实现约束

这些是本次探针暴露出来的、会直接影响后续任务的约束：

1. **版本只写在 `Directory.Packages.props`**，csproj 里不要写 `Version`（CPM）。
2. **停靠回主布局用 `DockingManager.DockAllFloatingWindows()`**，不要依赖
   `LayoutContent.Dock()` 的单内容路径；后者在单窗格布局下会把内容放回浮动窗自身。
3. **同一实例语义**：移动时只移动 `Content` / 布局模型，不重建 `UserControl` 或
   `DataContext`；测试必须用 `ReferenceEquals` 断言 View 与 ViewModel 身份。
4. **浮动内容的视觉树在嵌套 `HwndSource` 里**（`LayoutFloatingWindowControl.FloatingWindowContentHost`，`HwndHost`）。
   `Window.GetWindow(view)` **不能**用来判断当前宿主；应使用 `PresentationSource.FromVisual(view)`
   或浮动控制宿主的 `Content` 根视觉树。
5. **主程序补 PerMonitorV2 manifest**。没有 manifest 时进程是 SystemAware，
   跨显示器缩放会不正确。**已于 2026-11-30 补齐**（`src/PeakCan.Host.App/app.manifest`）。
6. **空浮动窗清理**：`SelfTestRunner` 先调用 `LayoutContent.Dock()`（未成功）再调用
   `DockAllFloatingWindows()` 的序列后，实测会残留一个**不可见**的
   `LayoutAnchorableFloatingWindow` 模型和 `LayoutAnchorableFloatingWindowControl`
   （800ms + `CollectGarbage()` 后仍在集合中）。**这不是直接 DockAll 的生产行为**：
   复审用 ilspycmd 反编译 5.1.0 确认 `DockAllFloatingWindows()` 内部会执行
   `layout.CollectGarbage(); CloseEmptiedFloatingWindows(layout); layout.CollectGarbage();`，
   其中 `CloseEmptiedFloatingWindows` 会移除**所有**不含 `LayoutContent` 的浮动窗模型；
   `LayoutRoot.CollectGarbage()` 自身也会删 `ChildrenCount == 0` 的 `LayoutFloatingWindow`。
   Task 5 实测单浮动窗与双浮动窗直接 DockAll 后 `Layout.FloatingWindows.Count == 0`。
   幽灵来自**未经守卫的 `Dock()`**：`LayoutAnchorable.InternalDock()` 的兜底
   `FirstOrDefault()` 会选中浮动窗内部的 pane，把已在浮动窗里的 anchorable 再插一次，
   导致浮动窗格永不为空。生产适配器从不调用 `Dock()`；布局保存前仍建议过滤空浮动窗
   作为防御，适配器的 capture/prune 也仅作为防御性兜底。
7. **主题**：5.1.0 自带 `AvalonDock.Themes.GenericTheme`，探针已用；不需要额外主题包。
   若以后要 VS 风格主题，再单独引入 `Dirkster.AvalonDock.Themes.*`，不要假设版本自动跟随。
8. **`Float()` 的时序**：宿主窗口尚未显示时调用会被推迟到 `Loaded`（库内 issue #618 逻辑）。
   适配器要能接受"Float 是异步生效"的事实，不要用同步断言。
9. **不要照搬探针的反射实现**：`SelfTestRunner` 通过反射读取 `FloatingWindowContentHost.ContentProperty`，
   只是为了在一次性探针里定位嵌套 `HwndSource` 的根视觉树；这是探针实现细节，不是 AvalonDock 公共契约。
   Task 5 不要在生产适配器里复制这段反射；生产代码应通过公开 API（布局模型、`PresentationSource`、
   自有 `IWorkspaceDockHost` 契约）验证与操作。
10. **不要在浮动状态下直接 `Close()` 内容**（Task 5 实测）：AvalonDock 5.1.0 的
   `LayoutAnchorableFloatingWindowControl.FilterMessage` → `GetLayoutControlByMousePosition`
   会在内容被摘除后抛 `NullReferenceException`；先 `Hide()` 再关承载 control 也一样。
   适配器改为先 `DockAllFloatingWindows()` 把内容停回、再按停靠内容关闭。代价是该路径
   会顺带停回其它浮动窗（与 `Reattach` 的全局语义同源）。

### 5.1 Task 5 探针实测：真实 `TraceView` 停靠实例保活（2026-11-29）

验证对象不是内存宿主，而是生产适配器 `AvalonDockWorkspaceHost` + 真实
`TraceView` / `TraceViewModel`。运行方式见 §3 的 `--trace-identity` 模式；结果写入
`spike/DockingProbe/artifacts/trace-identity-report.json`（本地生成，不提交）。

实测环境：Windows 11 build 26300；探针进程 x86；AvalonDock 5.1.0。

| 阶段 | 同一 View / VM（`ReferenceEquals`） | `BatchAppended` 订阅数 | 宿主判定 |
|---|---|---|---|
| Attach | ✅ | 1 | 主窗口 `PresentationSource` |
| Float | ✅ | 1 | 嵌套 `HwndSource`（`SourceIsMain=False`） |
| DockAll 回停 | ✅ | 1 | 主窗口 `PresentationSource` |

- 停回后主窗口视觉树中**恰好 1 个** `TraceView`，且与 Attach 时传入的实例 `ReferenceEquals`。
- 浮动 / 停回过程中 `BatchAppended` 订阅数保持 **1**，没有翻倍——`TraceView.BindVm` 的
  “先退订再订阅”幂等路径在 Float→DockAll 往返中成立。
- `Float → DockAllFloatingWindows` 后 `Layout.FloatingWindows.Count == 0`、
  `DockingManager.FloatingWindows.Count() == 0`；适配器通过公开 API 清掉了残留浮动窗模型（§5.6）。
- 布局树中另有空的 `LayoutDocumentPaneGroup`；它在 Attach 后、任何浮动之前就已存在，
  是 DockingManager 的默认文档区，**不是** Float→DockAll 的残留。
- `Close` 后视图从主窗口视觉树移除、`GetView` 抛 `InvalidOperationException`，
  主布局只剩 DockingManager 的默认文档区；调用方仍持有原 View / VM 实例。
  浮动状态下的 Close 先走 `DockAllFloatingWindows()`（原因见 §5 第 10 条），实测可见顶层
  窗口数 `2 → 1`（Attach 前基线 `1`），布局模型与浮动 control 均为 `0`。
- 本结果只覆盖“程序化 Float → DockAll”路径。真实鼠标拖拽、多显示器 / 混合 DPI 仍未验证（§6、§9）。

### 5.2 Task 6 探针实测：WebView2 / ScottPlot 控件重挂载（2026-11-29）

验证对象是两类带外部状态的控件，走生产适配器 `AvalonDockWorkspaceHost` 的真实
Float → DockAll 往返。运行方式：

```bash
spike/DockingProbe/bin/Release/net10.0-windows/DockingProbe.exe --control-remount ^
  --out spike/DockingProbe/artifacts/control-remount-report.json
```

实测环境：Windows 11 build 26300；探针 x86；AvalonDock 5.1.0；WebView2 Runtime
`158.0.4370.45`；主屏 150%（本节 Task 6 实测时本机为单显示器；2026-11-30 起为双屏 150%/100%）。

#### 5.2.1 修复前实测

| 控件 | 移动前状态 | 移动后状态（浮动 / 停回） | 是否重建 | 耗时（Detach / Reattach 到状态稳定） |
|---|---|---|---|---|
| `ScriptView`（WebView2） | 编辑器内容 `PROBE-CONTENT-…`；选区 `5–9`；页面标记 `marker-abc`；`CoreWebView2` 引用 A；初始化事件计数 0 | 内容保留（由 `ScriptText` 在重建后重新注入）；选区变为 `31–31`（文末）；页面标记 `null`；`CoreWebView2` 仍为 A；初始化事件计数 0；移动中 `NavigationCompleted` 触发 **2** 次 | **页面重建**（DOM 重新导航）；浏览器控件本身**未重建** | 浮动 ≈ 0.6–1.0 s；停回 ≈ 0.2–0.4 s |
| ScottPlot `WpfPlot`（TraceViewer 图表控件） | `Plot` 引用 P；Scatter 1 条；200 个点；轴范围 `X[0.05, 1.25] × Y[-8, 8]`；渲染 PNG 哈希 H；彩色数据像素 2453 | 引用仍为 P；Scatter 1 条；200 个点；轴范围不变；PNG 哈希仍为 H；彩色数据像素 2453；WPF 控件 `IsLoaded=true` 且有绘制 | **否** | 浮动 ≈ 0.2 s；停回 ≈ 0.05 s |

修复前结论：

- **ScottPlot：通过。** `WpfPlot` 与内部 `Plot` 对象引用在 Float → DockAll 往返后完全不变，
  数据点、缩放范围与实际渲染位图逐像素一致（PNG 哈希相同），未出现白屏。
- **WebView2：失败（按“任何重建记为失败”规则）。** `CoreWebView2` 未被重新创建，但
  `ScriptView.OnLoaded` 每次 Loaded 都无条件执行 `NavigateToString(...)`，Float/DockAll
  触发的 `Unloaded → Loaded` 重建了整页 DOM；光标/选区、页面内标记丢失。
- `TraceViewerViewModel.PopulatePlot` 不幂等：连续调用两次后 Scatter 从 1 变 2，且
  `AutoScale()` 把用户缩放重置（探针测得 `populateIdempotent=False`）。

#### 5.2.2 修复后实测（2026-11-30）

修复两处生产缺陷后，同一探针 4/4 通过（`verdict=pass`，退出码 0）：

| 控件 | 移动前状态 | 移动后状态（浮动 / 停回） | 是否重建 | 耗时（Detach / Reattach 到宿主稳定） |
|---|---|---|---|---|
| `ScriptView`（WebView2） | 内容、选区 `5–9`、页面标记 `marker-abc`、`CoreWebView2` 引用 A | 全部原样保留：选区仍 `5–9`、标记仍 `marker-abc`、`CoreWebView2` 仍为 A；移动中 `NavigationCompleted=0`、初始化事件计数 0 | **否** | 浮动 ≈ 0.4–0.7 s；停回 ≈ 0.06–0.09 s |
| ScottPlot `WpfPlot` | 引用 P；Scatter 1；200 点；轴 `X[0.05, 1.25] × Y[-8, 8]`；PNG 哈希 H；彩色像素 2453 | 全部保持（引用、Scatter、点数、轴范围、PNG 哈希、彩色像素一致），无白屏 | **否** | 浮动 ≈ 0.15 s；停回 ≈ 0.04 s |
| `PopulatePlot` 幂等性 | 第一次调用后 Scatter=1；随后用户缩放到 `X[2,3] × Y[-1,1]` | 第二次调用后 Scatter 仍为 1；轴范围保持 `X[2,3] × Y[-1,1]` | **否** | — |
| 导航失败重试（M1） | 强制一次真实导航失败（`http://127.0.0.1:1/` → `NavigationCompleted(IsSuccess=false, ConnectionRefused)`） | `EditorError` 已设置、`IsEditorReady=false`；Detach/Reattach 后重新建页、`EditorError` 清空、文本恢复 | 失败后按预期重建 | — |

> **范围说明（M3）**：ScottPlot 用例挂的是**裸 `WpfPlot` + 生产 `PopulatePlot`**，
> **没有**挂 `TraceViewerView.OnChartPlotLoaded`。表中的 `scatterCount 1/1/1` 只证明
> 控件与 `Plot` 对象在停靠/浮动中保活，**不能**读成“视图守卫已生效”。视图守卫
> （`ShouldAttachCompletion`）、首帧 X/Y 拟合（`ApplyCompletionFit`）和完成回调登记表
> （`ChartCompletionRegistry`）由 `TraceViewerViewCompletionGuardTests` /
> `ChartCompletionRegistryTests` 单测覆盖。

修复内容：

1. **`ScriptView` 首次加载幂等**（`Views/ScriptView.xaml.cs`）：
   - 新增 `_hasNavigated` + `_navigationPending` + `_navigatedCore`。首次 Loaded（或
     `CoreWebView2` 实例被重建时）才 `NavigateToString`；后续 Loaded 不重新导航，只
     `PostEditorText(ScriptText)` 推一次权威文本，覆盖隐藏期间“打开脚本文件”造成的替换。
   - `OnUnloaded` 仍退订、`OnLoaded` 仍重订阅事件；若首次导航尚未完成就再次 Loaded，
     `OnEditorNavigationCompleted` 会在导航完成后补推文本。
2. **`PopulatePlot` 幂等**（`ViewModels/TraceViewerViewModel/ChartSeriesFlow.cs`）：
   - 用 `ReferenceEquals(Scatter.Data, series.ProgressiveSource)` 识别已绘制的曲线；
     已存在时不再 `Add.Scatter`，`AutoScale()` 只在首次新增时调用。
   - 返回 `bool added`，让视图知道是否首次填充。
   - `TraceViewerView.OnChartPlotLoaded` 只在首次新增（或 handler 缺失）时挂接
     “填充完成”回调并做初始轴适配；并先退订同一 key 的旧 handler，避免重复 Loaded
     叠加订阅、把用户缩放重置。
3. **M1 / L1：导航失败必须可重试，且不能假报“就绪”**：
   - `_hasNavigated` 只在 `NavigationCompleted` 且 `IsSuccess == true` 时置位，不在发起
     `NavigateToString` 前预置。
   - 失败分支设置 `EditorError` + `IsEditorReady = false`，并清除 `_hasNavigated`；
     下次 Loaded（切 tab / 停靠往返）会重新建页。`navigationPending` 防止重复导航。
   - `OnUnloaded` 清 `_navigationPending`，避免“导航中卸载 → 完成事件丢失 → 永远 pending”。
   - `CoreWebView2` 为 null 时也写入 `EditorError`（L1），不再静默 return。
4. **M2：首次填充完成时同时拟合 X/Y**（`ApplyCompletionFit`）：
   - 初始 `PopulatePlot` 可能只看到前缀点，X 会锁在前缀范围；完成回调现在
     `plot.Axes.AutoScale()` 后用精确 Y 覆盖，保证完整 X 进入视口。
   - 该回调只在首次建立曲线时挂接一次，重挂载不执行，因此不会重置用户缩放。
5. **M3：视图守卫可测**：抽出
   `TraceViewerView.ShouldAttachCompletion(addedScatter, alreadyTracked)` 纯函数，并由
   `TraceViewerViewCompletionGuardTests` 钉住真值表与“第二次 Loaded 不重复挂接”。
6. **L2：完成回调登记表按登记时的 source 退订**：
   - 抽出 `ChartCompletionRegistry`，存 `(source, handler)` 对；`Attach` 同 key 覆盖时
     先退订旧对，`Detach`/`Clear` 只用登记时的 source。
   - 视图监听 `ChartViewModel.Series.CollectionChanged`，但**只处理 Remove 和 Reset**：
     `RecomputeHeights()` 用索引器赋值更新 `AdaptiveHeight`，产生 Replace 事件且
     `OldItems` 非空；把 Replace 当 Remove 会误退订完成回调（填充完成后不拟合轴 /
     重挂载重复挂接并重置用户缩放）。接线逻辑抽成
     `TraceViewerView.ApplySeriesCollectionChange`，由 `TraceViewerViewSeriesChangeTests`
     钉住“Replace 保留、Remove 清理、Reset 清空”。

反向验证（去掉修复即变红）：

| 反向操作 | 结果 |
|---|---|
| 让 `ScriptView` 恢复“每次 Loaded 都导航”（条件强制 false） | `verdict=fail`；`scriptview-remount-state` FAIL：`navigationDuringMove=2`、选区 `5–9→31–31`、marker 丢失 |
| 让 `PopulatePlot` 恢复无条件新增（`existing=null`） | `verdict=fail`；`scottplot-populate-idempotent` FAIL：Scatter `1→2`、轴 `X[2,3]×Y[-1,1]` 被重置为 `X[-0.0995,2.0895]×Y[-11.4992,11.4999]` |
| 把导航失败分支恢复为静默 `return`（M1） | `verdict=fail`；`scriptview-navigation-failure-retry` FAIL：`failureObserved=False`、`readyAfterFailure=True`、`recovered=False`（错误页无法恢复） |
| `ApplyCompletionFit` 只 `SetLimitsY`（M2） | 单测 FAIL：`fitted.Right=0.0945`，完整数据 X 最大值 `1.99` 不在视口 |
| `ShouldAttachCompletion` 恒返回 true（M3） | 2 个单测 FAIL：`(false,true)` 真值表与“第二次 Loaded 不重复挂接” |
| `ChartCompletionRegistry.Attach` 不先退订旧 source（L2） | 单测 FAIL：旧 source 的 handler 在换绑后仍触发（`firedA=2`） |
| 集合监听把 Replace 当 Remove（L2 接线回归） | 单测 FAIL：`Replace_KeepsCompletionHandlerRegistered`（Replace 后 handler 被误退订） |

补充事实与限制：

1. `CoreWebView2.Environment` 不能作为“是否重建”的判据：同一个 `CoreWebView2` 上连续两次
   读取会返回不同的 COM 包装对象（探针实测 `EnvironmentStableWithinCore=False`）。本次以
   `CoreWebView2` 引用 + `CoreWebView2InitializationCompleted` 计数作为身份证据。
2. 探针验证的是 TraceViewer 使用的 **ScottPlot 控件 + 生产 `PopulatePlot` 路径**，不是
   完整 `TraceViewerView` 窗口：该视图目前是顶级 `Window`（不是 `UserControl`），不能直接
   放进 `LayoutAnchorable.Content`。完整窗口接入工作台属于后续迁移任务。
3. WebView2 的“移动耗时”包含探针最多 2 秒的“观察是否重新导航”窗口；宿主稳定耗时
   （`floatSettleMs`/`dockSettleMs`）才是移动本身的开销。
4. M1 的失败重试用例覆盖的是 **`NavigationCompleted(IsSuccess=false)` 分支**
   （ConnectionRefused）。**渲染进程崩溃可能根本不触发 `NavigationCompleted`**；
   那种模态下 `_navigationPending` 会保留到下一次 Unloaded，失败不会以 `EditorError`
   呈现。该崩溃模态**未覆盖**。

---

## 6. 探针未覆盖的内容（明确列出，避免误以为已验证）

- 真实鼠标拖拽 / 停靠预览层 / UI Automation。
- 多显示器、跨 DPI、运行时修改缩放。
- WebView2 / ScottPlot 的**真实鼠标拖拽与输入路径**：Task 6 已用程序化 Float→DockAll 验证
  控件状态与渲染（§5.2）；脚本页重建与 `PopulatePlot` 非幂等两处缺陷已修复并做了反向验证，
  但拖拽生成浮动窗、浮动窗内的键盘/鼠标输入仍未验证。
- 布局序列化/恢复（`XmlLayoutSerializer` 或等价 API）与版本兼容。
- 移动过程中的重复订阅、`Unloaded`/`Loaded` 幂等性。Task 5 已用真实 `TraceView`
  验证程序化 Float→DockAll 往返的订阅数不增加（§5.1），但未覆盖真实鼠标拖拽路径。
- 大帧量 Trace 的移动性能（进程内无法构造百万行，按总 spec §12.1 需真实应用测）。
- x86 发布（publish / single-file）产物，仅验证了 build 与直接运行。

---

## 7. 风险与待用户确认项

1. **许可偏差**：任务背景假设 MIT，实际为 Ms-PL。Ms-PL 满足"闭源商用、无运行时费用"，
   但义务与 MIT 不同。**用户已口头接受 Ms-PL（2026-11-29），仍待书面确认。**
2. **5.1.0 很新**：2026-11-26 发布，查询时下载量约 328；探针与 5.0.2 均通过全部自动化指标，
   但仍建议 Task 5 早期锁定一个回归用例，升级前重跑。
3. **`Dock()` 的单窗格陷阱**：如果 Task 5 直接调用 `LayoutContent.Dock()`，表现为"点唤回没反应"，
   且不抛异常。必须在适配器里封装成 `DockAllFloatingWindows()` 或显式放置。
4. **残留空浮动模型**：影响布局保存，需在 Store 层过滤。
5. **多显示器未验证**：这是唯一不能在本机闭环的硬指标，必须在真实双屏环境人工验收。

---

## 8. 失败 / 回退方案

### 8.1 版本回退（首选，成本最低）

1. 回退到 **5.0.2**：本次已实测，五条自动化指标与 5.1.0 结果一致（同为 Ms-PL、net10 资产、
   Float/DockAll 可用）。只需改 `Directory.Packages.props` 一行并重跑探针。
2. 再回退到 **4.74.1**：同样提供 `net10.0-windows7.0` 资产，但缺少
   `LayoutContent.Float()` / `DockingManager.DockAllFloatingWindows()` 这组程序化 API；
   需要改为拖拽路径或自管浮动窗口，Task 5 的成本会明显上升。此版本**未实测**，仅作为候选。

### 8.2 技术路线回退（如果多显示器人工验收失败或 AvalonDock 无法满足同实例语义）

修订总 spec §4.2，改为**自研简化停靠器**，并保留 `IWorkspaceDockHost` 适配器边界：

- 纯内存布局树 + Tab 组合 + 四边停靠 + 轻量浮动 Window；
- 先不做复杂拖拽预览，以"菜单/快捷键唤回 + 拖拽"最小闭环；
- 布局 JSON 自管，便于版本化和未知字段往返；
- 代价：浮动窗口吸附、DPI、拖拽体验、测试量全部自担；必须新增 §13.2 的真实 WPF 验收用例。

这只是回退选项，不是当前决策。任何回退都必须显式修订 spec，不能静默切换。

### 8.3 隔离原则

无论选哪个库，AvalonDock 只能出现在 `IWorkspaceDockHost` 适配器实现里。领域
`ViewModel`（Trace/Signal/Replay/AppShell）不得引用 `AvalonDock.*` 类型；否则替换库会
波及业务层。本切片的五条指标只验证库本身，不改变这条架构约束。

---

## 9. 人工验收清单（Task 5 / 发布前）

在双屏环境执行，至少一个屏幕为 150%，另一个为不同缩放比：

1. 启动交互探针（无参数），确认窗口出现。
2. 点 `Float`，把浮动窗口从主屏拖到副屏，再拖回主屏：文字清晰、无模糊、无越界、
   能完整唤回屏幕内。
3. 点 `Dock`，确认内容回到主窗口，且计数器/备注等状态未重置。
4. 在真实应用里用鼠标把 Trace 标签拖出成浮动窗、再拖回 Tab 组：确认
   `TraceViewModel` 实例未重建（订阅数不翻倍，过滤/滚动状态保留）。
5. 在浮动窗口中加载 WebView2 编辑器与 ScottPlot 图表，确认输入、缩放、渲染正常。
6. 保存并重新打开工作区：确认浮动窗位置/尺寸恢复，且没有残留空浮动窗。
7. 运行中断开/重连显示器、修改缩放，确认不崩溃、窗口仍可唤回。

---

## 10. 参考

- 探针源码：`spike/DockingProbe/`
- 自检报告（本地生成，不提交）：`spike/DockingProbe/artifacts/selftest-report.json`
- 总 spec：`docs/superpowers/specs/2026-11-29-canoe-workspace-design.md` §4.2、§12.1、§13
- 实施计划：`docs/superpowers/plans/2026-11-29-workspace-docking-spike.md`
- AvalonDock 源码（5.1.0 commit `b706128183a8edce302b1b633396e2c98d48ba32`）：
  `LayoutContent.Dock()` 的单窗格限制见 `DockingManager.DockAllFloatingWindows` 注释。

---

## 11. 结论（Task 9 追加，2026-11-30）

> 本节按实施计划 Task 9 的要求追加结论，**不改写前文各节的实测记录**；状态与证据分开陈述，
> 避免把"自动化部分通过"读成"切片通过"。

**决策**：选用 **Dirkster.AvalonDock 5.1.0**（纯托管、`net10.0-windows7.0` 资产、x86 兼容）。
五条硬指标中 1（x86）、2（.NET 10）、3（同实例重挂载）实测通过；4（DPI / 多显示器）只完成
150% 单屏，多显示器与混合 DPI **未验证**；5（许可）为 **Ms-PL（非 MIT）**，须用户书面确认。

**证据边界（不得省略）**：真实应用**尚未接入停靠壳**（`AppShell.xaml` 未改），本 ADR 与探针的全部
结果来自**程序化 Float→DockAll** 与定向单测，不是真实鼠标拖拽、也不是真实工作台路径；百万帧
（`TraceViewModel.Entries` 受 `MaxRows` 截断）性能尚未测量。

**切片状态**：自动化部分可作为选型依据（`Accepted (自动化部分)`，自动项 20 PASS + 1 UNVERIFIED；
单测引用 Task 报告、未在 HEAD 重跑）；**完整切片未通过**——`2026-11-29-workspace-spike-checklist.md`
的 H1–H9 当前人工项签字为 0/6、真实路径子项 0/5，其中多显示器 / 混合 DPI 与真实应用路径在
`AppShell` 接入前无法执行。

**下一步**：PerMonitorV2 manifest 已补（2026-11-30）。接着把最小工作台
（`DockModel` + `AvalonDockWorkspaceHost`）接入 `AppShell`——注意现有主区/右栏是两套
`TabControl`，靠绝对索引维持快捷键与可见性持久化，接入需先设计兼容或迁移路径（属总 spec
§12.2 第 1 批）。接入后再在双屏环境完成 H3（混合 DPI）/ H4 与 H1 / H2 / H5 / H6 / H7 / H8
的真实路径；任一失败按 §8 回退（先 5.0.2，再自研简化停靠器并修订总 spec §4.2）。
