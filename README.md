# PeakCan Host

<img src="src/PeakCan.Host.App/Assets/peakcan-host-banner.png" alt="PeakCan Host 标志 — 深蓝底板上的 CAN 总线比特流（隐性高电平 / 显性脉冲）与橙色 ACK 节点" width="640">

Windows 专用 WPF 桌面主机，适配 **PEAK PCAN-USB FD / Pro FD** 与 **ZLG USBCAN FD 200U** —
通用 CAN 总线监控工具，支持 DBC 解码、统一发送视图（Raw / DBC / J1939）、实时信号视图、
ASC/BLF 回放、UDS 诊断与 Flash 编程、HIL 测试执行。

> **状态:** v3.73.0。双厂商 CAN 驱动（PEAK + ZLG）、Trace 查看器 + AI 聊天/推理、
> UDS 诊断栈 + Flash Pipeline、脚本引擎、HIL 测试执行（单/多通道）、
> 多通道录制与回放、报告侧 per-channel DBC 解码、**网络管理（NM）分析**、**DBC 字节位图**、
> **UDS 通讯参数可配置**、**离线日志分析**、**台架面板仪表控件（多线趋势 / 缩放游标 / 配色 / 图形化设值）**、
> **统一发送视图（Raw / DBC / J1939，行级通道与周期，含 TP 多帧）**、
> **无界面 MCP 分析服务（20 个工具，含 `sample_signals_at` 定向采样）**。
> **6296 个单元测试通过、11 跳过**（Core 2498 / Infrastructure 730 / App 2640 / Cli 82 /
> Mobile.Core 275 / Security 48 / PromptCacheProbe 23，2026-11-26 全量）；
> NM M1 定向测试 Core 190 / App 225 通过（2026-11-20）；
> DBC 字节位图定向测试 Core 21 / App 87 通过（2026-11-26）；
> UDS 通讯参数与离线分析定向测试 Core 406 / App 474 通过（2026-11-26）；
> 依赖 **PeakCan.HIL.Core 0.23.1**（控制流/参数化/多通道模型 + DBC NM 属性；sibling 仓库存在时走 ProjectReference，
> 否则 NuGet 包，host / studio 双侧 pin 已对齐）；NetArchTest 强制执行架构规则；
> 每次推送 `main` 自动运行 CI。

## 功能特性

### 硬件与驱动

- **双厂商驱动** — PEAK PCAN-USB FD / Pro FD（`Peak.PCANBasic.NET`）+ **ZLG USBCAN FD 200U**
  （`zlgcan.dll`，v3.65.0 新增），同一 `ICanChannel` 抽象下可混插。
- **多连接会话** — 连接设置弹窗一次配置/打开多台设备（PEAK / ZLG 混插），尽力式连接
  （任一组失败标红跳过，不阻塞其余）；Trace 按通道过滤、Stats 按通道聚合、发送按目标通道。
- **探测 + 连接 / 断开** — 检测已插入的设备，打开 CAN FD 通道，注册到进程内帧路由器。

### Trace 与回放

- **Trace 视图** — 每个接收帧的虚拟化 DataGrid（时间戳、通道、ID、DLC、十六进制数据、解码行）。
- **Trace 查看器 + 会话持久化** — 加载多个 `.asc` 录音文件并排显示，同步回放；会话保存为
  `.tmtrace` 包（master source / CAN-ID 过滤器 / watch list / signal groups 由
  `ITraceSessionService` 持久化）。
- **回放** — 支持 **ASC + BLF**（v3.51.0，Vector 二进制日志）两种格式；循环 / 速度 / 进度条 /
  CAN-ID 过滤器 / 帧级步进 / Ctrl+B 书签 / 命名循环区域。
- **Trace Viewer AI 聊天 Agent（v3.55.0+）** — 23 个工具（信号搜索、时序分析、异常扫描、
  watch list 管理、信号别名、分组等，含 3 个 NM 工具）。
- **无界面 MCP 分析服务（v3.73.0）** — 独立的 stdio MCP 服务器 `peakcan-mcp`（`net10.0`，
  不依赖 WPF / PCAN SDK），向 Claude Code、Codex 等支持 MCP 的 agent 暴露 20 个工具
  （15 个分析工具 + 5 个会话工具）。分析实现迁至 `PeakCan.Host.Analysis`，桌面与 headless
  共用同一份代码。新增 `sample_signals_at`：给定信号键与绝对时间戳，返回 **last-at-or-before**
  保持值、实际帧时间与 age；多 source 必须带 `.SourceId`、多通道必须显式 pin，绝不静默混采。
  注册方式见 `docs/mcp-usage.md`（仓库不提交 MCP 配置，每台机器自行注册绝对路径）。
- **网络管理（NM）分析（v3.67.0）** — 从 DBC 的 `MsgType=CANNM` / `NmAsrMessage` / 节点站地址
  读取项目约束；确定性引擎产出 episode、周期/相位、空档归因、唤醒突发、原始字节/位变化与
  共享 ID 抑制；DBC 缺项时通过补全对话框写入 `*.nmprofile.json`，能力门控返回
  `missing_inputs`；NM 面板（时间条 + 事件表 + 导出）与 `get_nm_profile` /
  `get_nm_overview` / `get_nm_events` 三个聊天工具。M1 不做接收端状态机裁决。
  **多通道 trace**：面板顶部提供显式「通道」选择器（v3.73.0），选中后才分析；
  单通道 trace 行为不变。不自动选通道、不按 NM 报文推断——跨通道不混算。
- **NM 唤醒原因时间线 + 静默相位推断（v3.68.0）** — `*.nmreasons.json` 字典由
  `nmprofile.json` 的 `reasons_path` 显式引用，逐帧解码唤醒/保持唤醒原因；时间条新增原因行，
  事件表新增 `reason_change` 行，Markdown/CSV 导出带原因段。静默空档按 NM 超时、发送者归属
  与应用报文活动推断 `release_wait` / `prepare_sleep` / `sleep`，面板分色、导出同步；
  相位只进结构化数据与 observation，不产生 finding。
- **AI 推理 v1（v3.52.0）** — 本地证据（DID 数据 + trace 片段）驱动的失败原因分析，AI Analysis 面板。

### DBC 与信号

- **DBC 文件加载** — UI 线程外解析 `.dbc`；消息表带发送者、DLC、信号列表；值表枚举。
- **按通道解码** — 在 DBC 页选择实时通道，或在 Trace Viewer 选择主时钟来源和日志通道。
  单通道沿用默认库。多通道初始只显示原始帧，逐路选择「绑定 DBC…」或「共用默认库」。
  「解除绑定」只停用所选通道的解码。重新连接设备后需重新核对多路绑定，发送配置保持不变。
  离线会话和工作区保存各来源、各通道的本地 DBC 路径与 SHA-256。文件缺失或内容变化时，
  该路保留原始帧，重新绑定后再解码。交接时需另行提供 DBC 文件。
- **DBC 字节位图（v3.68.0）** — 选中消息即显示经典 8 字节 / CAN FD 64 字节的位分布；
  Intel/Motorola 与解码器逐行同构，mux 分支切换、重叠标注、越界/DLC 异常可见提示；
  二期以 33ms 节流实时刷新当前选中消息（0 位变淡 + 信号表“当前值”），切标签页自动停表。
- **信号视图 + 图表** — 实时 DBC 解码（原始 hex + 物理值），OxyPlot / ScottPlot 双引擎图表，
  green-line 锚点 watch 同步。
- **统一发送视图（v3.72.0）** — 「发送」与「批量发送」合并为一张列表：每行一帧，类型可选
  **原始帧 / DBC 消息 / J1939**；行级通道与周期（0 = 单次）、成功/失败计数、一次性与周期共用
  同一份命名配置库（旧发送库/序列库自动迁移）。J1939 支持单帧与 **BAM / RTS-CTS 多帧传输**
  （>8 字节），TP 行固定走活动通道；多通道场景下按行目标通道严格发送，通道不可用即按行失败，
  不回落其他总线。

### UDS 诊断栈

- **ISO 14229 全套** — 会话控制、ECU 复位、DID 读写、安全访问（含 ODX 自动推导 level/seed 长度）、
  例程控制、DTC 读取/清除、Flash 编程。
- **Flash Pipeline** — 闪烁配置（profiles + 步骤编排）+ 二次引导栈；UDS 日志控制台。
- **ODX 导入（v3.50.0+）** — `OdxImportService` 解析 ODX 数据，自动填充
  SecurityAccess 参数（🔗 ODX 标记自动 vs 手动配置）。
- **通讯参数可配置（v3.69.0）** — 诊断 CAN ID、扩展帧、P2 / P2* / N_Bs / N_Cr 可在界面编辑，
  「应用」后运行时立即生效（无需重启），并落盘到用户 AppData 下的 `PeakCan.Host/uds-transport.json`
  跨重启记忆。时序来源三态标注（ECU 0x10 协商 / 用户配置 / 本地默认）。
  有诊断请求或多帧传输在途时拒绝重配并提示稍后重试。
- **离线日志分析（v3.69.0）** — 加载 ASC/BLF，按 ISO-TP 重组、配对 UDS 事务、结合 ODX
  定义生成不可变报告；噪声统计、Markdown/CSV 导出（脱敏）、交接给 AI 聊天继续分析。
  地址输入框继承在线配置，不必每次手敲。
- **固定证据与交接** — 在「UDS 日志分析」选中一笔完整报告中的事务，点「固定证据…」。
  预览会重新核对源文件，显示该通道从请求前 2 秒到最后一帧后 2 秒的记录。
  可勾选「只看事务帧」，核对请求、响应与校验失败帧，填写备注后点「保存证据…」。
  `.pcevidence` 保存原文件名、SHA-256、诊断地址、分析版本、帧序号、事务结果和备注等信息。
  不嵌入日志、原始载荷、本机目录或诊断库，备注请勿填写敏感信息。
  - 交接时单独提供原始 ASC/BLF。将两个文件放在同一目录，从「打开证据…」选择证据文件即可只读复核。
    日志已改名或另存时，用「选择原日志…」重新指定。指纹、帧数或事务定位不匹配时不显示原始帧。
  - 帧序号从 0 起，按时间稳定排序，同一时间戳保留原始顺序。越过日志边界的时间窗会标明截取情况。
    复核范围为原始帧和事务归属，ODX 与 DBC 译码版本需另行确认。返回后保留原分析页与选择。
- **结论可定位（v3.70.0）** — 结论行的 `#N` 与事务表首列同号，点击即选中并滚动；
  校验失败明细/传输警告给出「事务 #N · 证据 #M」与首帧时间/CAN ID，点一下跳到所属事务。
  同一版本修复了跨轮 `TransferData` 配对被一条未响应请求劫持的问题（成片「未闭合」误报）。

### 台架面板（v3.71.0）

- **多信号叠加趋势** — 一张趋势卡最多 4 条线（主信号 + 3 条叠加），只能选同一报文内的信号
  （同帧采样保证时间对齐）。图例常驻 4 行，悬停显示该信号的完整名与单位；
  每条线独立断线，某个信号无数据时只有它断开。
- **时间轴缩放与游标** — 滚轮缩放（2 秒 ~ 10 分钟，以光标处时刻为锚点）、右键平移、
  双击回到跟随最新；悬停显示游标竖线，图例读数跟着变成游标时刻的值。
  窗口大小持久化，平移位置不持久化。
- **仪表配色** — 三套配色（经典 / 高对比 / 柔和）工具条切换，选择持久化。
- **控制卡图形化设值** — 控制卡可选表盘/填充条并拖动设值。**锁定是默认态**，
  解锁需点锁图标；五条自动锁回路径（抬手 / 失去选中 / Esc / 窗口失活 / 卸载）。
  可编辑控件与只读控件物理隔离——只读的 `BenchGauge`/`BenchBar` 永远没有写路径。

### HIL 测试执行

- **HIL 执行引擎** — `HilRunnerService` + `HeadlessHostBuilder`，4 种模式：
  Hardware / TraceReplay / VirtualEcu / Matrix；用例选择（SelectedCaseNames）。
- **运行设置与预检** — HIL 页分为运行设置、「用例」与「结果」三段。运行设置里选择模式、套件与输入文件，
  「默认 DBC（可选）」只对需要信号语义的用例必填：原始帧用例（发送/等待显式 CAN ID 与字节掩码、帧数/周期统计等）不选 DBC 也能运行；
  套件环境节点使用 `DbcSignalsSource` 时仍需 DBC（即使只勾选原始帧用例）。
  多通道套件时在“硬件在环”模式下每行显示逻辑通道、实际端口、DBC 路径及来源（界面覆盖 / 套件声明 / 跟随默认）；
  通道 DBC 覆盖只在 Hardware（硬件在环）多通道模式下参与预检、试运行和正式运行，不回写套件；切到其他运行模式时整块通道映射区隐藏，覆盖不参与预检与运行。
  当前单通道套件不显示通道 DBC 行，套件 `channels[].dbcPath` 声明的 DBC 仍参与预检与运行；摘要栏 `DbcSummary` 在存在 DBC 配置时统一显示“DBC 已按通道配置”（纯原始帧用例配了 DBC 时也如此显示）。
  修改套件、用例勾选、DBC、模式输入或通道绑定后，上次预检立即失效；套件、DBC 或通道绑定变更同时使通道映射确认失效。
  用例页顶部显示已选数量并支持过滤/全选/全不选，预检问题按严重度标注；运行按钮不可用时在按钮旁显示原因（如缺 DBC 的用例与通道）。
  点击运行时冻结本次运行配置，运行中设置只读；单轮结束自动切到「结果」。
- **故障注入由用例步骤触发** — 运行级「注入故障」开关已移除。用例通过 `InjectFault` 步骤声明注入，作用域仅限当前用例
  （用例开始前清理遗留规则，结束在 finally 中再次清理）；`ClearFault` 可清除指定 FaultId 或全部规则。
  注入步骤成功只表示规则已安装到主机测试路径（发送方向改变主机发出的帧，接收方向改变主机测试上下文看到的帧），
  不等同于对端 ECU 已发生物理故障；界面与证据报告会显示该能力边界。
- **多通道执行** — 在硬件模式下，为套件的每个逻辑通道选择实际端口，核对 DBC、UDS 地址和波特率后点击「确认通道映射」。
  试运行和正式运行共用确认结果。连接列表重排时保留端口，换设备、断开或修改通道声明后需要重新确认。
  端口缺失或重复占用时禁止执行。HTML 报告记录该次运行的逻辑通道、端口、波特率、帧模式和 DBC 文件名。
- **失败复盘** — 在 HIL 点「复盘失败」查看最近一次运行的首个失败步骤，也可在结果树或「历史」中点「复盘」。
  在下拉列表切换失败步骤，核对用例、步骤路径、迭代、逻辑通道、端口、失败原因与原始帧。
  复盘为只读操作。返回后仍保留原来的运行配置。
  - **上次通过** — 只查所选记录之前、同套件路径与同模式的最近一次完整通过记录。
    核对套件、DBC、回放输入或脚本等文件的内容指纹及端口映射，再按用例 ID、步骤路径、迭代和通道匹配。
    匹配成功后并排显示期望值、实际值、步骤耗时及耗时变化。资源变化、步骤有歧义或证据缺失时给出原因。
  - **最近报文** — 每个失败步骤最多显示本用例对应通道最近接收的 50 帧。时间为该通道的时钟，
    不跨次同步时钟，也不据此判定某帧为故障原因。需要全量日志时，运行前勾选按用例记录 ASC。
  - **定位完整日志** — 勾选「记录每 case 报文 (.asc)」运行后，在失败复盘里选中一帧，点击「在 Trace Viewer 定位」。
    查看器保留已有来源和监视列表，将用例日志切为主时钟，清除原始帧筛选，展开对应页并用绿色锚线标记所选时刻。
    用例 ASC 以首帧为零点，通道号与物理端口可能不同。系统核对文件 SHA-256、通道、微秒时间、ID、帧格式、标志和数据。
    旧记录缺少关联信息、文件变化、未录到目标帧或存在多个匹配时会说明原因。仅支持不超过 200 MiB 的本地 ASC。
    默认收起帧详情，方便查看前后报文。勾选「展开帧详情」可查看完整数据和解码值。
  - **查看信号曲线** — 在原始帧表的「所选帧信号」里选择信号，点「显示曲线」查看该来源和通道的波形。
    自动解码只使用与运行时指纹一致的 DBC。文件缺失或变化时保留原始帧，可手动绑定 DBC。
  - **对比波形** — 上次完整通过和本次失败运行都要勾选「记录每 case 报文 (.asc)」。选中一帧，点「对比波形」。
    在复盘页内叠加同一物理端口、CAN ID 和帧格式的同名信号。两份 ASC 分别核验文件内容和端口映射，
    解码时核对通道 DBC 版本。旧通过记录没有日志关联时仍可比较步骤。此操作不会切换 Trace Viewer 的主日志。
    - **步骤时间轴** — 勾选录制后，引擎在步骤开始和结束时记录本用例同一物理端口最近收到的帧时间。
      起点还没有报文时取步骤内的首帧。若整个步骤都没有可用时钟，或该端口发生时间回退，则不提供相应的时间标记。
      失败步骤旁显示运行时的 ASC 接收边界。边界受报文周期影响，实际执行耗时仍以单独记录的步骤耗时为准。
    - 默认核对两次运行中相同步骤的路径、迭代、通道与起止帧时间，核验通过后按「步骤起点」对齐。
      旧记录或缺少可核验边界时按「用例首帧」对齐，也可选择「同报文首帧」。横轴以所选失败帧为 0 ms。
      「通过偏移」为正时通过曲线右移，为负时左移，支持 0.001 ms 精度。
    - 图上两行分别标出本次和上次通过记录中的步骤，深色表示当前选择的步骤。悬停可查看起止边界与执行耗时。
      发送、响应、断言和超时等标记来自步骤类型及执行结果，不能据此认定某一帧是故障原因。
    - 切换信号时容差归零。调整设置后点「应用」，按物理值计算绝对差，大于容差的区间以浅橙色标出。
      只改对齐方式、偏移或容差时复用已核验的样本。切换信号或重新打开对比会重新读取并核验文件。
      点击色块或使用「上一处」「下一处」查看峰值、超差起点取值及关联步骤。相邻步骤共用边界时会列出候选。
      点「定位失败 ASC」或「定位通过 ASC」可在 Trace Viewer 打开实际参与比较的源帧，会切换主日志并清除原始帧筛选。
      按钮时间取自各自的原始 ASC，可能早于超差起点。出现多个匹配帧时会停止定位。点「全图」还原，「返回报文」保留原选中行。
    - 仅比较两侧均有数据的时间段，采样之间保持前值，不外推首末样本。短帧、复用分支未激活或同一微秒内取值冲突会中断比较。
      若 DBC 声明了报文周期，最多保持三个周期。没有有效重叠时会提示调整对齐方式或偏移。
  - **[多轮稳定性](docs/hil-regression-ci.md#多轮执行与统计基线)** — 选择 2–50 轮连续执行，结束后自动查看失败率、平均耗时、P95 和最短至最长耗时。
    支持保存本批、离线打开和选择历史基线，区分偶发失败、失败率上升、单次尖峰和持续退化。停止操作取消整批。
    - 点[批量诊断](docs/hil-regression-ci.md#批量回归诊断)按影响排查偶发超时、持续退化和接收间隔增长。支持按异常类型筛选、定位影响最大的轮次，以及导出汇总 HTML 或分项报告 ZIP。
    - 在统计行点「查看轮次」，可逐轮核对本项和整轮结果、期望值、实测值与耗时。「上一异常」「下一异常」可快速跳到失败、超阈或未执行的轮次。
    - 选择更早的完整通过轮作对照。若本机保留对应明细，点「复盘失败」可定位到具体步骤和迭代，继续查看关联帧、定位 ASC 或对比信号波形。
      [轮次复盘说明](docs/hil-regression-ci.md#在桌面端复盘异常轮次)列出了对照条件和日志要求。
    - 通过步骤也可[分析耗时](docs/hil-regression-ci.md#通过步骤的耗时分析)。运行前开启「记录每 case 报文」，可分开查看发送调用、返回后等待和接收间隔，定位原始帧。两轮使用同版本 DBC 时还可对比步骤内的信号。
    - 在耗时页点「导出证据包」或「HTML 报告」分享分析结果。需要波形时，先打开「对比信号」并应用容差。
      接收方从「历史 → 导入证据包」打开 ZIP，即可[离线复盘耗时](docs/hil-regression-ci.md#分享和离线复盘耗时证据)，无需原始日志或 DBC。
  - **版本回归对比** — 运行前可填写被测软件版本。版本为人工标注，运行开始时记录。打开「HIL → 历史 → 版本对比」，
    选择同一路径、同模式的两次运行。旧记录可以在对比页补填版本，不改写历史。输入指纹单独展示，不能代替软件版本。
    - 基线默认选上一次运行，目标默认选最新一次。只有完整结束、没有跳过用例、保留明细和有效输入指纹的运行才可比较。
      基线可以包含失败步骤。即使只有一次运行，也可以先点「锁定基线」。
    - 每个套件路径、运行模式组合可锁定一份基线，存放在 `hil-history.json.baselines`。快照保留版本、用例、步骤、
      期望值、实际值和耗时，不复制原始日志或报文。历史轮换后，下一次运行同一套件仍能使用该基线。
      更换前需确认解锁，删除独立快照。损坏文件可确认隔离，原文件改名保留。
    - 点「生成对比」按用例 ID、步骤路径、类型、标签、迭代、通道和端口对照。仅两次都实际执行且期望值相同时，
      才判定新增失败、已修复或持续失败。步骤新增、缺失、跳过或标识重复时列为不可比较，期望值改变时列为条件变化。
      两次输入指纹不同时会提示，差异也可能来自测试条件变化。
    - 仅当两次都通过且耗时增加时判断性能退化。默认要求增加至少 10 ms 且增幅至少 20%，两项均可调整。
      基线耗时为零时无法计算相对增幅。将百分比设为 0 可只检查绝对增量。
    - 每次生成对比都会同时生成静态报告。「另存 HTML」包含全部结果，不受正常通过项的显示开关影响。
      修改运行、版本或阈值后须重新生成。测量值和用例文本可能含敏感信息，分享前请复核。
  - **故障趋势** — 从「HIL → 历史 → 故障趋势」打开。按套件完整路径、运行模式、软件版本和输入指纹分组，可按状态、
    用例、步骤、通道或期望值筛选。统计范围是本机保留的最近 50 次运行，不含导入的证据包。
    - 同一个故障点要求用例 ID、步骤路径、迭代、类型、标签、通道、端口及期望值一致。失败容器优先展开到叶步骤，
      没有失败步骤时单列用例级故障。取消、异常结束、缺失明细或缺少指纹的记录不参与统计。
    - 失败率按实际失败次数除以可比执行次数计算。时间轴从左到右依次为旧到新，未执行、跳过或有歧义的步骤标为缺测，
      不计入分母，也不代表恢复。连败按可比执行计算。
    - 最近一次可比执行通过为「已恢复」，连续失败至少两次为「持续失败」。单次失败前有通过记录为「新增」，
      没有参照为「待复测」。曾经失败、恢复后再次失败为「间歇性」，若接着再失败则转为「持续失败」。
    - 点「首次失败」「最近通过」「最近失败」或时间轴查看对应实测值。选中失败后点「复盘此处」核对原始帧和波形，
      可直接导出证据包。趋势中的通过指该项通过，复盘基线还要求同版本、早于本次失败且整次运行通过。
      点「返回趋势」保留当前筛选和时间点。
  - **故障证据包与离线复盘** — 在失败复盘页点「导出证据包」，保存所有失败项、可匹配的上次通过步骤、
    每项最多 50 帧、运行配置摘要和独立的 `report.html`。只需要报告时点「另存 HTML」。
    - 要保留波形，先选中报文，打开「对比波形」并应用设置。导出时仅保存当前信号两侧的样本、步骤边界、
      对齐方式、偏移、容差和选中区间。「返回报文」后导出不含波形。单侧最多 10 万点。
    - 在另一台电脑打开「HIL → 历史 → 导入证据包」，选择原 ZIP。校验通过后在内存中重算差异，恢复选中项，
      可切换失败步骤、查看报文和逐处查看超差。离线模式只读，无需原始 ASC 或 DBC，不连接设备，不改配置和历史。
    - 默认隐藏报文 HEX，勾选「含报文 HEX」只对本次导出有效。配置只保留通道、速率和报文记录，
      旧历史缺少的配置不会补填。包内不附原日志、DBC、脚本或安全配置文件。用例文本、信号名和测量值仍可能敏感，分享前请复核。
    - ZIP 仅接受 `manifest.json`、`evidence.json` 和 `report.html`。分别核对数据和报告的 SHA-256，不展开到磁盘。
      校验只能发现内容与清单不符，不能证明发送方身份。仅打开来源可信的 HTML。
  - **本地保留** — 最近 50 次运行的摘要和步骤明细保存在 `%APPDATA%\PeakCan.Host`。
    即使没有勾选全量日志，`hil-history.json.details` 也可能含有实际值及原始报文，请按诊断数据管理。
    单次明细超过 4 MiB 时仅当次可查看。旧版仅有摘要的记录仍可通过原报告查看。
- **控制流 + 参数化** — `If / Repeat / Loop / Assign` 步骤 + suite/case 参数 + `${name}` 插值 +
  表达式求值器（`signal.` / `did.` / `param.` sourceRef）+ `dtcPresent()` 内置函数；
  引擎为单路径递归解释器（`ExecuteStepListAsync` + `ExecuteLeafAsync`）。
- **每 case 报文 log** — `CaptureCaseLogs` 把每个 case 的全量报文流式写入独立 `.asc` 文件。
- **HTML 报告** — DBC 信号解码、否定断言 badge、SVG 时序图、按 Path/Iteration 分组、
  趋势记录（trends.json）；`--format json` CLI 输出供 peakcan-studio Copilot 分析，
  另有 JUnit 输出。
- **[CI 回归准入](docs/hil-regression-ci.md)** — `--snapshot` 保存运行快照，`peakcan-hil regression` 离线对比两次运行，
  按新增失败、性能退化、持续失败和待核对项的上限返回退出码，输出可供流水线解析的 JSON。
  [PowerShell 脚本](scripts/Invoke-HilRegression.ps1) 可一次完成运行、JUnit 导出和回归判定。多轮运行可用 `-Repeat 5`，并限制偶发失败数量和失败率。
  脚本自动输出[诊断 HTML 和 JSON](docs/hil-regression-ci.md#ci-自动诊断与跨批次趋势)。通过 `-HistorySnapshots` 传入以往目标快照，查看异常新增、持续、复现和恢复情况。
  [桌面端复盘 CI 诊断](docs/hil-regression-ci.md#在桌面端复盘-ci-诊断)支持导入 `diagnosis.json`，定位命中步骤和轮次。跨机器复盘原始报文可选用 `-CaptureCaseLogs`，默认关闭。
  用 `-CaptureCaseLogs -Evidence` 可[自动生成 CI 证据包](docs/hil-regression-ci.md#自动生成-ci-证据包)。桌面端直接打开 `diagnosis.zip`，离线核对异常轮次、关联帧和通过对照。默认隐藏 HEX。
  [异常跟踪与回归验证](docs/hil-regression-ci.md#异常跟踪与回归验证)支持从版本对比、稳定性或 CI 诊断批量跟踪和验证异常。可预览每项的命中轮次与状态变化，按需勾选、一次保存或撤销，已验证的异常复现时会重新打开。
- **步骤校验框架** — AI 生成步骤的自动校验（多通道通道引用、DBC ID/信号存在性、
  Session 类型、SecurityAccess 顺序等），结果分级（High/Medium/Low）。

### AI 与脚本

- **AI 聊天（v3.54.0+）** — 多厂商 LLM（DeepSeek / GLM / Kimi / 自定义），
  可在聊天设置面板切换；支持信号搜索、时序分析等工具。
- **AI Copilot（peakcan-studio）** — 自然语言生成测试步骤、分析失败根因，
  支持控制流 step kinds、DBC 数据脱敏、表达式沙箱（dry-run + 重试）。
- **脚本引擎（v1.0.0）** — ClearScript V8 驱动的 JavaScript 脚本，`can.*` / `dbc.*` API，
  CodeMirror 6 编辑器，6 个预置示例脚本。

## HIL 配置器 Studio（独立仓库）

HIL Configurator Studio（TestSuiteBuilder / EcuSimulator / OdxImport 三面板 UI）已移至独立仓库
**`peakcan-studio`**（private，[jasontaotao/peakcan-studio](https://github.com/jasontaotao/peakcan-studio)）；
本仓库保留 HIL 执行引擎与报告。
**格式冻结约束：** suite/script JSON 模型签名（字段名、camelCase 序列化、step `$kind` 多态判别器、
ECU 脚本 `canIds`/`states|rules` 结构、`channels` 声明等）由两仓库共享模型保证一致，
任何一侧变更必须 lockstep 同步到另一侧并通过互操作测试（`peakcan-studio` 的 `InteropTests`），
否则跨仓库加载直接失败。
**模型包：** 共享模型通过 **`PeakCan.HIL.Core`**（0.21.0）消费，
host / studio 双 pin 同一版本（sibling ProjectReference 优先，否则 NuGet 包）。

## 系统要求

- **Windows 10（1809+）或 Windows 11**（WPF 应用）
- **[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)**（开发用；
  发布后的 exe 是自包含的，目标机器无需安装运行时）
- **PEAK PCAN 驱动**（PEAK 硬件运行需安装，
  [PEAK-System 下载页面](https://www.peak-system.com/PCAN-USB-FD.366.0.html)）
- **ZLG 驱动**（ZLG USBCAN FD 200U 运行需安装厂商驱动；`zlgcan.dll` 为 **32 位**，
  随 x86 发布包分发）

## 构建

```bash
dotnet build PeakCan.Host.slnx -c Release
```

`PeakCan.Host.slnx` 包含 6 个生产项目（Core / Infrastructure / App / Cli /
Mobile.Core / Security）和 7 个测试项目（逐层一个 + Cli / Mobile.Core / Security / PromptCacheProbe）。
Android 头项目 `src/PeakCan.Host.Mobile` 单独放在 `PeakCan.Host.Mobile.slnx`（需要 android workload，不在 CI 中构建）。
构建输出在 `src/<project>/bin/Release/<TFM>/`。

## 运行（从源码）

```bash
dotnet run --project src/PeakCan.Host.App
```

Shell 窗口打开到 **Trace** 选项卡。点击**探测**检测设备，然后**连接**开始接收帧。

## 运行（自包含发布 exe）

```bash
dotnet publish src/PeakCan.Host.App -c Release -r win-x86 \
    --self-contained true \
    -p:PublishSingleFile=true \
    -p:IncludeNativeLibrariesForSelfExtract=true \
    -p:EnableCompressionInSingleFile=true \
    -o artifacts/win-x86/

artifacts/win-x86/PeakCan.Host.exe
```

输出为包含 .NET 10 运行时的托管单文件 `.exe`，以及必须保持松散的 ZLG 原生运行库
（`zlgcan.dll`、`kerneldlls\`、`zlgcan License.txt`）。分发时必须带上整个
`artifacts/win-x86/` 目录，不能只复制 `.exe`。详见 [artifacts/README.md](artifacts/README.md)。

> **必须用 `win-x86`**：随包 `zlgcan.dll` 是 32 位库，`-r win-x64` 产出的进程无法加载它
> （`BadImageFormatException`，ZLG 通道会静默为空）。`PeakCan.Host.App.csproj` 的
> `VerifyZlgPublishRid` 目标会在 publish 时直接报错，避免再发出坏包。

## 发布给另一台机器（App + MCP）

```powershell
.\scripts\publish-release.cmd
```

产物在 `artifacts/release/PeakCan-Host-<版本>/`：根目录是 App（win-x86，单文件），
`mcp\` 是 MCP 服务器（win-x64 自包含，含 `profiles\` 和 `register-mcp.cmd`），
根目录还有一页 `README.md`。默认同时生成同名 zip。

把整个目录（或 zip）拷到目标机后：

1. 双击 `mcp\register-mcp.cmd`，把 MCP 注册到当前用户的 Claude Code（`-s user`）。
2. 重启 Claude Code，`/mcp` 应显示 `peakcan` 为 connected、20 个工具。
3. 在对话里按 `load_dbc → load_trace → 分析工具` 的顺序调用。

脚本会先把 `PEAKCAN_MCP_E2E_EXE` 指向打包后的 `mcp\`，跑完 MCP 测试
（含“整目录复制到临时目录后仍能启动”的可重定位冒烟测试、用桩 `claude.cmd`
实跑一遍注册脚本）和桌面/MCP 工具清单对账，全部通过才出包；测试失败时
目录会改名为 `.incomplete`，避免误把未验证的产物发出去。
`-SkipTests` / `-NoZip` 可用于本地快速迭代。目标机不需要安装 .NET。

## 测试

```bash
dotnet test PeakCan.Host.slnx -c Debug
```

输出：**3732 通过 / 11 跳过**（Core 1132 / Infrastructure 716 / App 1465 / Cli 73 /
Mobile.Core 275 / Security 48 / PromptCacheProbe 23）。所有测试项目都已纳入 `PeakCan.Host.slnx`
（Android 头项目 `src/PeakCan.Host.Mobile` 除外，它需要 android workload，见 `PeakCan.Host.Mobile.slnx`）。
使用 `dotnet test --collect:"XPlat Code Coverage"` 可生成每个测试项目的 `cobertura.xml`
覆盖率报告；CI 会用并集后的 in-repo 产品程序集行覆盖率（2026-09-15 实测 76.6%）与下限比较并据此 gate。

## 项目结构

```
src/PeakCan.Host.App             WPF UI（MVVM、DI 组合、窗口/视图）
src/PeakCan.Host.Infrastructure  PEAK / ZLG 驱动适配器、HIL 引擎（HilRunnerService /
                                 HeadlessHostBuilder / 断言上下文）、报告、CLI 输出
src/PeakCan.Host.Core            DOM 层（CanFrame、DBC、UDS 会话、HIL run 请求契约、
                                 TestSuiteEngine、表达式/校验）、引用 PeakCan.HIL.Core 包
src/PeakCan.Host.Cli             HIL 命令行入口（JSON / JUnit / 快照与 CI 回归判定）
tests/                           每层一个测试项目 + Cli.Tests
```

## 架构

分层由 NetArchTest 强制执行
（[`tests/PeakCan.Host.Infrastructure.Tests/Architecture/LayeringRulesTests.cs`](tests/PeakCan.Host.Infrastructure.Tests/Architecture/LayeringRulesTests.cs)）：

```
   PeakCan.Host.App            （WPF, MVVM, BackgroundService, DI 组合）
            │
            ▼  使用
   PeakCan.Host.Infrastructure （PEAK / ZLG SDK 适配器, HIL 引擎, 报告）
            │
            ▼  使用
   PeakCan.Host.Core           （CanFrame, DBC 解析器, UDS, HIL 契约与引擎）
            │
            ▼  使用
   PeakCan.HIL.Core (NuGet)    （0.21.0 — 共享模型: ChannelConfig / 控制流步骤 /
                                 表达式求值器 / StepResult）
```

App 层禁止直接引用厂商 SDK（PEAK / ZLG）；所有硬件调用通过 Infrastructure 中的
`IChannelProbe` / `PeakCanChannel` / `ZlgCanChannel`。CI 会拒绝任何违反边界的 PR。

## DBC 解析器范围

- **支持的关键字**: `VERSION`, `NS_`, `BS_`, `BU_`, `BO_`, `SG_`,
  `VAL_`, `VAL_TABLE_`, `CM_`, `BA_DEF_`, `BA_`, `SIG_GROUP_`, `EV_`
- **多路复用信号 (M / m)** — 完全支持。提取多路复用器值；仅解码匹配的多路复用信号。
- **IEEE float / double**（Vector 扩展）— 接受；若关键字无法识别则回退到 int 解码。
- **值表** — 完全支持。信号视图在"值"列中显示解码后的值-名称对。
- **自定义属性** — 接受 `BA_DEF_`；解码层忽略（暂无消费者）。

## 技术选型

| 决策 | 理由 |
|---|---|
| **.NET 10** | 开发机只有 10.0.x SDK。发布的 exe 自包含，目标机器无需特定运行时。 |
| **PEAK: `Peak.PCANBasic.NET` 5.0.1** | PEAK-System 官方包（旧 `Peak.Can.Basic` 在 nuget.org 无法找到）。 |
| **ZLG: `zlgcan.dll` P/Invoke** | 厂商原生库随发布分发，`ZlgNative` 抽象隔离 SDK 细节。 |
| **`PeakCan.HIL.Core` NuGet 包（0.23.1）** | hil-core 抽包后 host / studio 双 pin 同一模型包，格式冻结由版本号强制。 |
| **OxyPlot.Wpf 2.2.0 + ScottPlot.Wpf** | OxyPlot 为时序/统计主引擎；ScottPlot 承接 Trace 图表（v3.16.x 迁移）。 |
| **ClearScript V8** | 脚本引擎宿主（CodeMirror 6 编辑器 + 沙箱执行）。 |
| **WebView2** | HIL HTML 报告内嵌展示。 |
| **`IFileDialogService` 接缝** | 文件对话框可测试注入（v0.7.0）。 |
| **VM 不实现 `IDisposable`** | 所有 ViewModel 都是 DI 单例，生命周期与进程相同。释放会取消订阅永不被释放的单例服务。 |

## 路线图

- **v3.66–v3.67（已完成）** — SecOc 收尾与代码健康度整改；**网络管理（NM）M1**：
  DBC NM 属性解析、确定性分析引擎（episode/周期/空档/内容/信号）、3 个 NM AI 工具、
  NM 面板 + 补全向导 + sidecar，`PeakCan.HIL.Core` 0.23.1 锁步。
- **v3.61–v3.65（已完成）** — ZLG USBCAN FD 200U 驱动、BLF 解析器、AI 推理、
  Trace Viewer AI 聊天、ODX 导入 + SecurityAccess 桥接、Flash Pipeline、
  HIL 多通道（spec §3.4 执行接线 + 报告 per-channel DBC 解码）、控制流/参数化 lockstep。
- **SecOC（Phase 1–4 已完成）** — AES-CMAC 加签验签 + 新鲜度 + KeyStore、
  通道装饰器单点组装 + trace 徽标 + secoc* 表达式、0x27 虚拟 ECU server、
  **suite 内嵌 `security` 块消费**（`SecOcBlockReader` + `SecOcConfigLoader.LoadFromBlock`，
  块优先于 `--secoc-config`）；`PeakCan.HIL.Core` 0.21.0 双 pin lockstep。
  操作指南见 [docs/secoc-app-usage.md](docs/secoc-app-usage.md)（密钥导入 / PDU 声明 /
  Trace 验签徽章 / HIL 集成）。
- **HIL 多通道 UDS（已完成，Task B 第二步）** — 每通道独立 `IsoTpLayer`/`UdsClient` 栈
  （`Channels[].UdsRequestId/UdsResponseId` 非空时），`IUdsSessionResolver` 按 step 的
  `TargetChannel` 解析；全部 UDS step executor（ReadDid/WriteDid/SessionControl/AssertDtc/
  AssertNrc/RoutineControl/SecurityAccess/…）均经 resolver 路由；studio 端 `ChannelConfigRow` +
  `StepFieldDescriptors(TargetChannel)` + `ChannelReferenceCheck` 已暴露并校验。
- **远期** — J1939 / CANopen，跨平台（Linux + SocketCAN）。

## 许可证

项目内部使用。PCAN-Basic SDK 按 PEAK-System 条款使用；ZLG 驱动按 ZLG 条款使用。
