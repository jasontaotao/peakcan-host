# HIL 回归准入

`peakcan-hil` 可以在常规 HIL 测试后额外保存快照。`regression` 子命令离线读取基线与目标快照，生成 JSON 报告并用退出码给出准入结果。它和桌面端「HIL → 历史 → 版本对比」共用步骤匹配、脱敏和耗时判定逻辑。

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

每次使用独立的结果目录。脚本管理 `--format`、`--output`、`--snapshot` 和 `--repeat`。单轮时保留 `junit.xml`、`target.snapshot.json`、`regression.json`、`diagnosis.html` 和 `diagnosis.json`，已有同名文件时退出 2。常规测试返回 1 且有本轮完整快照时，脚本继续比较。最后将回归判定的退出码传给流水线。

**默认允许已知的持续失败**。需要阻止任何持续失败时，加 `--max-still-failing 0`。如果 CI 平台把 JUnit 中的失败直接判为作业失败，需按项目要求配置 JUnit 发布步骤。需要在拦截时查阅报告，可以把归档步骤设为始终运行。快照包含测量值和用例文本，归档前先复核访问权限。

## CI 自动诊断与跨批次趋势

流水线脚本默认生成两份诊断报告。无论本次准入通过还是拦截，都可以归档并打开 `diagnosis.html`，或读取同目录的 `diagnosis.json`。原有 `regression.json`、准入规则和退出码保持不变。诊断文件只新建，同名文件已存在时脚本在运行套件前停止。

历史输入使用以前作业的 **目标快照**。不传历史时仍会生成本次诊断。下面的例子按从早到晚的顺序传入两次历史目标，本次目标与它们均为多轮。将示例路径换成实际归档位置。

```powershell
$historyFiles = @(
    'artifacts/build-101/target.snapshot.json',
    'artifacts/build-102/target.snapshot.json'
)
$results = "artifacts/hil-$(New-Guid)"
& ./scripts/Invoke-HilRegression.ps1 -Cli $cli -Baseline $baseline -OutputDirectory $results `
    -RunArguments $targetRun -Repeat 3 -HistorySnapshots $historyFiles
exit $LASTEXITCODE
```

已有目标快照可直接复算，不会再次执行测试。直接调用 `regression` 时使用 `--diagnosis-dir` 开启诊断，每份历史目标各用一次 `--history`。省略这两项时只生成原有准入报告。

```powershell
$folder = "artifacts/recheck-$(New-Guid)"
& $cli regression --baseline $baseline --target "$results/target.snapshot.json" `
    --diagnosis-dir $folder --output "$folder/regression.json" `
    --history $historyFiles[0] --history $historyFiles[1] --min-ms 15 --min-percent 25
$gate = $LASTEXITCODE
if ($gate -in 0, 1) {
    $diagnosis = Get-Content -Raw -LiteralPath "$folder/diagnosis.json" | ConvertFrom-Json
    $diagnosis.findings | Where-Object trend -in 'new', 'returned', 'ongoing' |
        Select-Object caseId, step, trend, current, hits
}
exit $gate
```

### 如何读趋势

**相对基线**列沿用准入判定。**趋势**列比较本次与上一批。例如某步骤相对基线属于新增失败，如果上一批也在相同位置出现同类失败，趋势显示「持续」。排查清单同时显示准入允许的异常和耗时波动。展开命中轮次可核对本批每次失败或超阈所用的时间。

| `trend` | 判定 |
|---|---|
| `observed` | 未提供历史，仅记录本次观察 |
| `new`、`returned` | 上批正常，本批有异常。更早提供的历史中同一位置出现过同类异常时标为复现 |
| `ongoing`、`changed` | 两批都有异常，分别表示同类持续、类型变化 |
| `recovered` | 上批有异常，本批在同一位置有可比较的正常结果 |
| `unverified` | 缺少可对照的结果、定位冲突、条件变化等，需要核对。缺测不会标为恢复 |

`diagnosis.json` 使用独立的 `schema = 1`。其中 `passed` 和 `blockedBy` 与准入报告一致。`periods` 从最早历史排到本次目标，给出各批运行 ID、版本、轮数、完成时间、分类计数和耗时波动数。`trends` 只列非零项。`findings` 以用例 ID 和完整步骤位置匹配，包含 `previous`、`current` 和本批 `hits`。轮次从 1 开始，用例级失败无步骤耗时。报告省略期望值、实际测量值、失败消息、报文和本机文件路径，分享前仍需检查用例标识、步骤标签和版本。

**可比条件**　最多提供 20 份历史目标，按基线、各历史、本次目标的顺序排列，时间不能倒序或交叉，运行 ID 不得重复。历史目标和本次目标须同组、输入指纹一致，且同为单轮或同为多轮。多轮的轮数可以不同。所有历史都用本次基线和阈值重算，不改变本次准入。即使设置 `--allow-input-changes`，也不能混用不同输入的历史目标。基线与本次目标指纹不同时，耗时超阈项保留准入判定，诊断标为待核对。

**证据范围**　快照可识别失败、偶发失败、单轮性能退化、多轮持续退化和未过半的耗时波动。无法仅凭快照确认具体超时原因或接收间隔增长，需结合桌面端的[批量回归诊断](#批量回归诊断)核对原始记录。历史快照可能含测量值，应限制归档访问权限。参数、历史验证或报告写入出错时返回 2，不采用该目录内的报告。

## 自动生成 CI 证据包

在流水线脚本上加 `-Evidence`，准入通过或拦截时都会在诊断目录生成 `diagnosis.zip`。单独下载这一个文件，在「HIL → 历史 → 导入 CI 诊断」或「导入证据包」打开即可。无需解压、关联本机历史或复制原始日志。导入后可按趋势、用例、步骤和轮次筛选，查看失败时的相关帧和耗时异常的报文间隔，返回列表后保留选择。

下面的示例同时开启原始日志采集和证据打包。沿用前文的虚拟 ECU 变量。

```powershell
$results = "artifacts/hil-$(New-Guid)"
& ./scripts/Invoke-HilRegression.ps1 -Cli $cli -Baseline $baseline -OutputDirectory $results `
    -RunArguments $targetRun -Repeat 3 -CaptureCaseLogs -Evidence
exit $LASTEXITCODE
```

| 脚本参数 | 对应 CLI 参数 | 作用 |
|---|---|---|
| `-CaptureCaseLogs` | 常规运行的 `--capture-case-logs` | 在 CI 机器上录制每个用例的原始 ASC，包含通过的用例。默认关闭 |
| `-Evidence` | `regression` 的 `--evidence`，配合 `--diagnosis-dir` | 从已有快照和配套日志提取命中与对照，默认隐藏报文字节。单独开启不会启动录制 |
| `-IncludeFrameData` | `regression` 的 `--include-frame-data` | 要求已启用证据打包。仅为包内选中的帧附加原始 HEX，分享前请复核 |

已有快照可以离线打包，无需重新运行套件。基线和目标如有日志，应保留各自的 `<快照文件名>.logs` 目录。输出请用新目录。

```powershell
$folder = "artifacts/evidence-$(New-Guid)"
& $cli regression --baseline $baseline --target "$results/target.snapshot.json" `
    --output "$folder/regression.json" --diagnosis-dir $folder --evidence
exit $LASTEXITCODE
```

**证据如何选择**

- 失败步骤按端口、微秒时间、标识符、帧格式和内容摘要匹配当时记录的最近至多 50 帧。界面显示实际核对的帧数。只有用例级失败时，不推断失败步骤或耗时。
- 耗时命中只提取该步骤的接收窗口，排除发送、远程帧和错误帧。每侧最多 50,000 帧。缺少日志或边界不唯一时保留命中耗时，禁用该轮报文分析。恢复和待核对项只展示诊断结果。
- 对照优先使用同一目标批次中更早、整轮通过且该项未命中的轮次，也可使用输入指纹一致的通过基线。核对步骤位置和期望值，耗时对比还需同一端口的有效窗口。失败对照保留通过步骤耗时，耗时对照保留对应报文窗口。历史批次仅用于趋势。
- ZIP 内含 `manifest.json`、`evidence.json` 和 `report.html`。桌面端只读取数据，校验摘要、准入结果、轮次、步骤与帧，不运行 HTML。压缩包上限 24 MiB，证据 JSON 上限 12 MiB，HTML 上限 8 MiB。已有同名包、索引与快照不符、选中 ASC 损坏或超限时退出 2，不采用旧报告。
- ZIP 省略整份快照、ASC、DBC、运行路径、期望值、实测原文和失败消息。即使隐藏 HEX，标识符、时间、版本和步骤标签仍可能敏感。只需离线复盘时，流水线只归档 `diagnosis.zip` 即可。若要在 Trace Viewer 定位原始帧，请保留并使用下文的 JSON、目标快照与配套日志。

## 在桌面端复盘 CI 诊断

1. 进入「HIL → 历史 → 导入 CI 诊断」，选择 `diagnosis.json`。单独这一份文件即可离线查阅。导入不会运行测试、连接设备或写入历史。
2. 展开「各批次统计」查看历次结果，用趋势筛选或输入用例 ID、步骤、迭代号、通道。选中一项后可在「命中轮次」查看最慢的命中轮并切换到其他命中轮。恢复和待核对项没有可复盘的命中时仅显示摘要。
3. 要查看原始记录，点「关联目标快照」，选择生成这份报告时使用的 `target.snapshot.json`。桌面端核对运行 ID 和顺序、完成时间、版本、套件分组、输入指纹以及命中的具体步骤、状态和耗时。只有与本机历史完全匹配，或随快照提供了配套日志，才能打开对应的复盘页。
4. 失败项点「复盘失败」，选中已核对的帧后可在 Trace Viewer 定位。耗时项点「分析耗时」，查看具体步骤的接收窗口和报文间隔。对照只在同一目标快照内选取更早的完整通过轮，优先未超阈轮。返回 CI 诊断时保留搜索条件、选中项和轮次。

### 在 CI 录制可携带的原始日志

原始报文默认不录制。需要跨机器复盘时，给流水线脚本加 `-CaptureCaseLogs`。直接运行 CLI 时配合 `--snapshot` 使用 `--capture-case-logs`。示例沿用前文的虚拟 ECU、单轮基线和目标参数。

```powershell
$results = "artifacts/hil-$(New-Guid)"
& ./scripts/Invoke-HilRegression.ps1 -Cli $cli -Baseline $baseline -OutputDirectory $results `
    -RunArguments $targetRun -Repeat 3 -CaptureCaseLogs
exit $LASTEXITCODE
```

归档时将下列内容保存在同一目录，解压到本地后再关联快照。已有同名日志目录时停止运行。自定义快照路径时，日志目录名为完整快照文件名加 `.logs`。

| 文件 | 用途 |
|---|---|
| `diagnosis.json` | 单轮和多轮共用的诊断报告。也可直接打开独立的 `diagnosis.zip`。不接受 `regression.json` 或 HTML |
| `target.snapshot.json` | 目标运行与步骤。保留原始字节，重新格式化也会导致日志索引校验失败 |
| `target.snapshot.json.logs/index.json` | 快照摘要、每轮用例的 ASC 校验值、通道映射、步骤时间边界、失败帧摘要和超时标记 |
| `target.snapshot.json.logs/*.asc` | 原始报文。文件按用例序号和运行 ID 命名，保留原名及目录结构 |

**证据限制**　报告和日志索引各限 32 MiB。打开复盘时会重新核对 ASC 内容。索引只对附有日志的失败步骤保留最近最多 50 帧的匹配信息，使用通道、时间、ID、帧格式和内容摘要核对。多个候选完全一致时停止定位。未收到报文、日志不完整或边界不唯一时，部分步骤可能无法复盘。独立的 `--export-frames` 只导出失败附近的帧，缺少逐轮索引，不能用于关联。CLI 录制不打包 DBC，跨机器查看原始帧和耗时无需 DBC，信号波形对比仍需可核验的本机 DBC。

**分享范围**　开启录制会将每个用例的原始 CAN 数据写入磁盘，包含通过的用例。限制快照、索引和 ASC 的访问与保留时间。校验值用于发现混用或变更，不能证明来源。只需分享结果时可单独提供诊断报告。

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
- 每轮重新创建运行环境和通道连接，记录独立报告。示例产生 `baseline-001.xml` 至 `baseline-005.xml`，脚本目标目录中有 `junit-001.xml` 等、`target.snapshot.json`、`regression.json` 及两份诊断报告。遇到已存在的分轮报告时，在开始运行前退出。若另行指定 `--export-frames`，各轮报文位于 `round-001` 等子目录。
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

### 批量回归诊断

在「HIL → 稳定性」完成多轮运行或打开已有批次后，点「批量诊断」。有历史基线时先点「选择基线」。扫描在后台核对已完成的运行，支持取消，不重新运行套件，不改变 CI 判定。

清单按下表顺序排列。同类先看命中比例，再看最大影响。顶部「异常类型」可缩小排查和导出的范围。

| 异常类型 | 判定与命中分母 | 最大影响 |
|---|---|---|
| 偶发超时 | 本批同一步骤既有通过又有失败，且本机失败明细能确认超时。分子只计已确认的超时，分母为实际执行轮数 | 已确认超时的步骤中，最长的执行耗时 |
| 持续退化 | 沿用稳定性页规则，两批均通过且本批严格过半轮次达到双阈值。分母为本批执行轮数 | 最慢的超阈轮相对基线 P50 的增量 |
| 间隔增长 | 即使步骤总耗时没有变慢，也检查通过步骤的接收窗口。按步骤、物理端口、CAN ID、标准或扩展帧、经典 CAN 或 FD 分组。分母为该组有可用对照的本批轮数 | 本轮最大接收间隔相对对照轮最大间隔的最大增量 |

例如三轮里有一次超时、一次发送失败、一次通过，偶发超时显示 1/3。若心跳报文最大间隔先后为 10、25、45 ms，后两轮各与 10 ms 对照，最大影响为 +35 ms。接收间隔只说明观察到的变化，无法单独确认 ECU 或总线故障。

**如何选取对照**　每个报文组两侧各需至少三帧且同组时间戳无重复。只使用更早、整轮通过且能核验同组报文的记录，优先最近的未超阈轮。间隔增长与持续退化均需同时达到绝对和相对阈值，桌面端默认为 10 ms 和 20%。未选基线或两批输入指纹不同时，仍可在本批内核对超时与报文间隔。

**如何判断覆盖范围**　顶部列出能与本机记录匹配的本批轮数、可核对的偶发失败数、能核验的通过步骤窗口数，以及实际完成的报文对照组次。同一组报文在不同轮次分别计数。待核对项不参加诊断。快照不含失败原因或原始报文，仅凭快照可识别持续退化。要检查间隔，运行前请开启「记录每 case 报文」。缺失、变动或无法核验的日志会降低覆盖范围，空清单不能证明所有步骤正常。

**定位和导出**　点「查看轮次」自动选中影响最大的一轮。「上一异常」「下一异常」只在该项命中的轮次之间切换。间隔问题会预选实际使用的对照轮，再点「分析耗时」即可查看对应报文和最长间隔结束帧。「返回批量诊断」保留筛选。

- 「汇总 HTML」保存当前筛选下的排查顺序、逐项命中轮次、对照和测量值。没有命中时仍可保存覆盖情况。
- 「分项 ZIP」批量生成索引及每项独立的 HTML。解压后打开 `index.html`。报告不附原始报文、失败消息或本机日志路径，分享前仍需核对用例和步骤名称。
- 分项报告 ZIP 仅供阅读。如需在另一台电脑上调整波形容差，请从具体步骤的耗时页[导出证据包](#分享和离线复盘耗时证据)。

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

### 分享和离线复盘耗时证据

1. 在「分析耗时」中选好报文和帧。需要分享信号时，点「对比信号」，选好信号和容差后点「应用」，停留在波形页导出。修改参数后需重新应用。「返回报文」后导出只保留步骤与报文数据。
2. 点「导出证据包」保存 ZIP。接收方在「HIL → 历史 → 导入证据包」打开原 ZIP。同一入口也能打开故障证据包。没有安装桌面端的同事可查看包内的 `report.html`，也可直接分享「HTML 报告」。
3. 离线页会恢复选定的步骤、轮次和报文，重新计算发送与等待差值、各组最大接收间隔和超差区间。可以调整已保存信号的容差，点超差区间定位本轮源帧，再点「对比信号」回到波形。只有一轮时仍可查看该轮的有效计时和报文。

| 内容 | ZIP 离线复盘 | HTML 报告 |
|---|---|---|
| 运行与步骤 | 套件文件名、模式、完成时间、步骤位置、版本标注、计时和阈值 | 相同，时间按 UTC 展示 |
| 接收帧 | 所选步骤窗口中所有报文组的时刻、标识和格式，每侧最多 50,000 帧。可切换报文组 | 所选报文每侧前 100 帧，另保留选中帧、已核对的响应帧和首个最长间隔结束帧 |
| 信号 | 导出时已打开的一个信号，含两侧样本、缺口和容差。可重新计算超差区间 | 静态波形及前 100 个超差区间的起止时间、起点值和峰值差 |

**分享范围**　默认隐藏原始数据。勾选「附 HEX」仅对一次导出有效，ZIP 将包含两轮步骤窗口内**所有报文组**的原始字节。即使隐藏 HEX，套件名、步骤标签、报文标识和信号值仍可能敏感，分享前请复核。

**离线限制**　包内不含 ASC、DBC 或本机目录。离线查看不会连接设备、修改本机运行历史或打开本机 Trace Viewer。切换到其他信号需要回原电脑重新导出。若导出过大，可取消「附 HEX」或返回报文页后重试。

ZIP 只接受 `manifest.json`、`evidence.json` 和 `report.html`。压缩包上限 24 MiB，证据数据上限 12 MiB，报告上限 8 MiB。桌面端在内存中核对清单、步骤、时序和样本来源，不运行包内页面。校验值只能发现内容与清单不符，不能证明发送者身份。只打开可信来源的 HTML。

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
