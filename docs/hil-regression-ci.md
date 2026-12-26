# HIL 回归准入

`peakcan-hil` 可以在常规 HIL 测试后额外保存快照。`regression` 子命令只读取两份快照，生成 JSON 报告并用退出码给出准入结果。它和桌面端「HIL → 历史 → 版本对比」共用步骤匹配、脱敏和耗时判定逻辑。

| 退出码 | 常规运行 | `regression` 或流水线脚本 |
|---|---|---|
| 0 | 全部用例通过 | 满足准入策略 |
| 1 | 存在用例失败或跳过 | 未满足准入策略，报告包含拦截原因 |
| 2 | 参数、连接、运行或快照错误 | 参数、输入或输出错误，不能采用已有报告 |

普通运行成功或失败都可以生成快照，前提是用例完整执行、没有跳过整个用例或初始化失败、运行前后输入指纹一致。空套件和不完整运行请求写快照时返回 2。原有 `--format json` 和 JUnit 等报告仍可独立使用。

## 用仓库中的虚拟 ECU 试跑

在 Windows、PowerShell 7、.NET 10 环境中，从仓库根目录执行。演示使用虚拟 ECU，无需 CAN 设备。

```powershell
dotnet build src/PeakCan.Host.Cli
$cli = (Resolve-Path -LiteralPath 'src/PeakCan.Host.Cli/bin/Debug/net10.0-windows/peakcan-hil.exe').Path
$fixture = 'tests/PeakCan.Host.Cli.Tests/Fixtures/e2e-ecu'
$run = @(
    '--dbc', 'tests/PeakCan.Host.Core.Tests/TestData/Dbc/bench-panel-demo.dbc',
    '--suite', "$fixture/suite.json", '--ecu', "$fixture/bms_sim.json",
    '--suite-key', 'bms-smoke'
)
$baseline = 'bms-approved.snapshot.json'
& $cli @run --snapshot $baseline --software-version '1.5.0'
if ($LASTEXITCODE -ne 0) { throw '检查首次运行结果，暂不采用这份基线。' }
```

首次运行后，审核并保存这份基线。日常 CI 从受控位置取回指定基线，避免每次作业都用待测版本重建它。`--snapshot` 只创建新文件，父目录应已存在。版本为可选人工标签，最长 64 个字符。

## 在流水线运行

脚本 [Invoke-HilRegression.ps1](../scripts/Invoke-HilRegression.ps1) 将常规测试和回归判定串起来。沿用上面的变量，或在 CI 作业中设置 CLI 路径、运行参数和基线路径。

```powershell
$results = "artifacts/hil-$(New-Guid)"
$targetRun = $run + @('--software-version', '1.6.0')
& ./scripts/Invoke-HilRegression.ps1 -Cli $cli -Baseline $baseline -OutputDirectory $results `
    -RunArguments $targetRun -GateArguments @('--min-ms', '10', '--min-percent', '20')
exit $LASTEXITCODE
```

每次使用独立的结果目录。脚本管理 `--format`、`--output`、`--snapshot` 和 `--repeat`。单轮时保留 `junit.xml`、`target.snapshot.json` 和 `regression.json`，已有同名文件时退出 2。常规测试返回 1 且有本轮完整快照时，脚本继续比较。最后将回归判定的退出码传给流水线。

**默认允许已知的持续失败**。需要阻止任何持续失败时，加 `--max-still-failing 0`。如果 CI 平台把 JUnit 中的失败直接判为作业失败，需按项目要求配置 JUnit 发布步骤。需要在拦截时查阅报告，可以把归档步骤设为始终运行。快照包含测量值和用例文本，归档前先复核访问权限。

## 多轮执行与统计基线

桌面端在 HIL 的「轮数」选择 2–50，点击「运行」。每轮使用同一套用例和通道配置，普通断言失败继续执行。点击「停止」取消剩余轮次。运行中遇到输入变化、设备绑定变化、超时、用例跳过或运行错误时，中止批次。之前各轮的历史仍可查看。重跑失败用例只执行一次。

完整结束后自动进入「稳定性」。普通结果和报告对应最后一轮，历史分别保留每轮结果。勾选自动分析时只在最后一轮失败时触发。通过「保存本批」保留多轮快照，在下次运行中点击「选择基线」加载它。也可以用「打开批次」查看已保存的多轮结果，再选择较早的单轮或多轮基线。桌面端采用默认耗时阈值。需要单独调整策略时，使用下方的离线命令。

下面沿用虚拟 ECU 示例的 `$cli` 和 `$run`。示例先生成 5 轮基线，审核后再用于后续作业。

```powershell
$batchBase = 'bms-approved.batch.json'
& $cli @run --repeat 5 --snapshot $batchBase --software-version '1.5.0' `
    --format junit --output 'baseline.xml'
if ($LASTEXITCODE -ne 0) { throw '检查基线各轮结果。' }

$results = "artifacts/hil-$(New-Guid)"
$targetRun = $run + @('--software-version', '1.6.0')
& ./scripts/Invoke-HilRegression.ps1 -Cli $cli -Baseline $batchBase -OutputDirectory $results `
    -RunArguments $targetRun -Repeat 5 -GateArguments @('--max-intermittent', '0', '--max-failure-rate', '5')
exit $LASTEXITCODE
```

- `--repeat` 取值 1–50，须搭配 `--snapshot`。默认单轮保留 v1 格式。多轮快照使用 `Schema = 2`，保存每轮脱敏结果，文件上限 32 MiB。文件需要保存在限制访问的目录，测量值和用例文本仍可能含敏感信息。
- 每轮重新创建运行环境和通道连接，记录独立报告。示例产生 `baseline-001.xml` 至 `baseline-005.xml`，脚本目标目录中有 `junit-001.xml` 等、`target.snapshot.json` 和 `regression.json`。遇到已存在的分轮报告时，在开始运行前退出。若另行指定 `--export-frames`，各轮报文位于 `round-001` 等子目录。
- CLI 任一轮失败时常规运行返回 1。脚本仍对完整批次进行回归判定。配置或运行错误返回 2，未完成的批次不会发布快照。只在确实需要反复执行测试时设置多轮，硬件模式每轮均会执行真实的总线操作。
- 目标批次至少 2 轮，基线允许使用一份 v1 单轮快照或完整 v2 批次。两批轮数可以不同。同批次内版本、指纹必须一致，运行 ID 必须唯一，时间须按 UTC 排序。跨批次不允许共用运行或时间倒序。`--allow-input-changes` 仅放宽两批之间的指纹差异。

### 如何判定稳定性

| 指标 | 规则 |
|---|---|
| 失败率 | 按步骤计算失败次数除以实际执行次数。跳过和缺失不计入分母，另标记待核对。整轮统计中只要存在失败用例，该轮就记为失败 |
| 平均耗时、P50、P95、范围 | 只统计通过样本。升序排列后取第 ⌈样本数 × 百分位⌉ 个值。少于 20 个通过样本时 P95 等于最大值。没有通过样本时耗时统计为空 |
| 偶发失败 | 同一定位既有通过又有失败。若基线全部通过，该步骤也计为新增失败。两者有重叠 |
| 失败率上升 | 基线和目标都存在失败，且目标的失败比例更高。直接比较原始计数，避免四舍五入造成误判 |
| 持续退化 | 仅两批全部通过的步骤参与。以基线 P50 为参考，目标中严格超过半数的轮次同时达到绝对和相对增幅阈值。少数慢样本标记为耗时波动，不计为持续退化 |

例如基线 P50 为 50 ms，默认阈值下 60 ms 即达到门槛。5 轮内只有 1 轮耗时 95 ms 时仍显示尖峰，至少 3 轮达到门槛才计为持续退化。若基线 P50 为 0 且超过半数的目标耗时达到绝对阈值，默认转入待核对。设置 `--min-percent 0` 可以仅检查绝对增加量。

### 在桌面端复盘异常轮次

1. 打开「HIL → 稳定性」，在要排查的行点「查看轮次」。表格先列本批，再列基线，两组各自从第 1 轮开始编号。默认优先选中本批的失败轮，其次是超阈轮。可用「上一异常」「下一异常」依次查看失败、超阈和缺少有效样本的轮次。
2. 核对「本项」和「整轮」。例如电机转速断言失败时，同一轮中的扭矩断言仍可能通过。耗时条按当前列表中最长的执行耗时缩放。失败步骤也列出耗时，平均值和 P95 仍只取通过样本。
3. 在「对照轮」中选择更早的完整通过轮。可选记录必须具有相同输入指纹，能匹配同一用例、步骤、迭代和通道，且期望值相同。优先选取未超阈的通过轮，同等条件下先选本批最近的通过轮。底部显示所选轮与对照轮的实测值和耗时差。切换对照轮不会改变统计基线或 CI 判定。
4. 选中失败项，点「复盘失败」。例如本批第 3 轮失败、第 2 轮通过，打开后可直接核对两轮的同一步骤。选择关联帧可在 Trace Viewer 定位原始报文。两轮均开启「记录每 case 报文」且 ASC、通道映射和 DBC 可核验时，可以对比波形并从超差区间回到源帧。「返回轮次」保留所选轮和对照轮。

**快照与本机明细**　批次文件只保存统计所需的步骤和测量值。来自 CLI 或其他电脑的快照也能逐轮对照。关联本机报文需要匹配运行 ID、完成时间、套件、模式、输入指纹和步骤明细。本机仅保留最近 50 次运行，历史过期、内容变化或定位不唯一时不会跳转到其他失败项。若只有对照轮明细缺失，仍可复盘本轮失败。跨机器分享失败波形时，可在本机失败复盘页选好信号后导出证据包。

### 通过步骤的耗时分析

运行前开启「记录每 case 报文」。进入「HIL → 稳定性 → 查看轮次」，选中一个通过或超阈的步骤样本，选好对照轮，点「分析耗时」。如果对照轮没有可核验的日志，界面只显示本轮。返回轮次时保留这两项选择。

| 指标 | 读法 |
|---|---|
| 步骤耗时 | 执行器的总耗时。差值为本轮减去所选对照轮。稳定性页仍按基线 P50 判定超阈 |
| 发送调用 | `SendFrame` 和 `AssertResponseTime` 从调用发送接口到接口返回的主机耗时。无法由此确定请求实际上总线的时刻 |
| 调用至响应 | `AssertResponseTime` 从调用发送接口到收到匹配的解码回调，包含主机调度和解码时间。与发送调用可能重叠，不能相加 |
| 返回后等待 | 调用至响应减去发送调用。回调早于接口返回、响应帧无法唯一核对或旧记录缺少计时时显示「—」 |
| 最大间隔、帧数 | 仅统计所选报文，按物理端口、CAN ID、标准或扩展帧、经典 CAN 或 FD 分组。忽略发送帧、远程帧和错误帧 |

例如步骤从 29 ms 增至 86 ms，发送调用从 4 ms 增至 21 ms，返回后等待从 18 ms 增至 57 ms。可以先排查多出的 39 ms 等待，再核对发送调用增加的 17 ms。主机计时与设备接收时间分别计算，不能直接相减，也无法仅凭这些数据断定 ECU 处理变慢。

分项相对所选对照轮同时增加至少 10 ms 和 20% 时，桌面端默认标记增幅。两轮请求标识不匹配时不比较发送和等待。判定最大间隔增长还要求两轮各有至少三帧且同组时间戳无重复。分项提示只用于定位问题，不改变步骤结果、批次判定或 CI 准入。

1. 选择报文，点「本轮最长间隔」定位到该间隔结束的帧，或点「本轮响应帧」查看与回调时刻匹配的帧。选中任一轮的帧再点「在 Trace Viewer 定位」，会重新校验该轮 ASC、切换主日志并清除筛选。
2. 两轮保留同版本的通道 DBC，且同格式报文各有至少两帧时，选中本轮帧，点「对比信号」。复用分支取自所选帧。选择信号、输入非负容差并点「应用」。点击超差区间可回到该区间起点所用的本轮源帧。

**窗口边界**　各轮从步骤开始前该端口最后一帧起算，统计时排除这帧，包含结束帧。没有前序帧时从步骤内首帧起算并计入该帧。波形只使用窗口内样本。旧日志若有有效边界，仍可查看接收间隔。日志内容变动、端口映射不唯一、接收时钟回退、边界缺失或重复、单侧窗口超过 50,000 帧时，会提示该轮无法分析。

### 多轮专用准入选项

| 选项 | 默认值 | 作用 |
|---|---|---|
| `--max-intermittent N` | 无上限 | 最多允许多少项出现偶发失败 |
| `--max-failure-rate P` | 无上限 | 任何目标结果行的失败率上限，百分数 0–100，可带小数，例如 `2.5` |
| `--max-worsened N` | 0 | 最多允许多少项已有故障的失败率上升 |

单轮准入条件继续生效，多轮中 `--max-slower` 限制持续退化项数。向单轮目标传入多轮专用选项会返回 2。已有批次可以离线重新计算，无需再运行测试。

```powershell
& $cli regression --baseline $batchBase --target "$results/target.snapshot.json" `
    --output "$results/recheck.json" --min-ms 20 --min-percent 25 --max-worsened 0
```

## 调整准入策略并离线复算

```powershell
& $cli regression --baseline $baseline --target "$results/target.snapshot.json" `
    --output "$results/recheck.json" --min-ms 20 --min-percent 25 --max-still-failing 0
```

除 `--max-failure-rate` 可用小数外，数值选项均为非负整数。上限统计的是对比结果行，同一用例的多个步骤可能分别计数。

| 选项 | 默认值 | 作用 |
|---|---|---|
| `--min-ms`、`--min-percent` | 10、20 | 两次都通过且耗时增加时，须同时达到两项增幅才能判为性能退化。百分比设为 0 可只比较绝对增量 |
| `--max-new-failures` | 0 | 新增失败上限 |
| `--max-slower` | 0 | 性能退化上限 |
| `--max-still-failing` | 无上限 | 持续失败上限 |
| `--max-review` | 0 | 条件变化和不可比较项的合计上限。两侧完全没有可对照结果时始终拦截 |
| `--allow-input-changes` | 关闭 | 明确允许两侧输入指纹不同，报告仍标记差异，其他规则继续执行 |

快照按套件完整路径和运行模式分组。默认可直接用桌面端 `%APPDATA%\PeakCan.Host\hil-history.json.baselines\` 下对应的 v1 快照，目标运行须用相同路径和模式。跨工作目录时，两次 CLI 运行都指定相同的 `--suite-key`（最多 128 个字符，不区分大小写）。自定义标识与默认路径分组独立。跨组、同一次运行或时间倒置都会返回 2。

输入指纹核对套件、DBC、运行模式、通道、UDS 参数和使用的回放文件、模拟脚本或矩阵配置等。它不读取 ECU 软件版本，也不保证覆盖矩阵引用的外部文件、插件或台架环境。期望值改变、步骤跳过或缺失、定位冲突、关键字段被隐藏等结果进入待核对项。

## 读取报告

`regression.json` 使用 UTF-8。单轮报告使用 `schema = 1`。可直接解析 `passed` 和 `blockedBy`。后者可能包含 `newFailures`、`slower`、`stillFailing`、`review`、`inputsChanged` 和 `noComparableResults`。报告还包含两次运行摘要、实际采用的 `policy`、分类计数 `summary` 和全部 `rows`。每行给出用例 ID、步骤定位、状态和耗时，省略实际测量值、期望值、日志与原始报文。

多轮报告使用 `schema = 2`，新增拦截原因 `intermittent`、`failureRate` 和 `worsened`。`baseline.stats` 和 `target.stats` 给出整轮统计，`rounds` 列出运行摘要。每个 `rows` 项含两侧失败比例、通过样本耗时分布、超阈轮次数 `slowerRuns` 和待核对原因 `issue`。多轮报告不写入步骤的实际值或期望值。

```powershell
$report = Get-Content -Raw -LiteralPath "$results/regression.json" | ConvertFrom-Json
$report.rows | Where-Object kind -in 'newFailure', 'slower' |
    Select-Object caseId, step, baseline, target, slowerRuns, issue
```

离线命令在成功判定后原子替换指定的报告文件，拒绝将其写到输入文件路径。遇到错误请以退出码 2 为准，旧报告可能仍保留。运行 `peakcan-hil regression --help` 可查看全部选项。
