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

每次使用独立的结果目录。脚本管理 `--format`、`--output` 和 `--snapshot`。它会保留 `junit.xml`、`target.snapshot.json` 和 `regression.json`，已有同名文件时退出 2。常规测试返回 1 且有本轮完整快照时，脚本继续比较。最后将回归判定的退出码传给流水线。

**默认允许已知的持续失败**。需要阻止任何持续失败时，加 `--max-still-failing 0`。如果 CI 平台把 JUnit 中的失败直接判为作业失败，需按项目要求配置 JUnit 发布步骤。需要在拦截时查阅报告，可以把归档步骤设为始终运行。快照包含测量值和用例文本，归档前先复核访问权限。

## 调整准入策略并离线复算

```powershell
& $cli regression --baseline $baseline --target "$results/target.snapshot.json" `
    --output "$results/recheck.json" --min-ms 20 --min-percent 25 --max-still-failing 0
```

所有数值选项均为非负整数。上限统计的是对比结果行，同一用例的多个步骤可能分别计数。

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

`regression.json` 使用 UTF-8 和 `schema = 1`。可直接解析 `passed` 和 `blockedBy`。后者可能包含 `newFailures`、`slower`、`stillFailing`、`review`、`inputsChanged` 和 `noComparableResults`。报告还包含两次运行摘要、实际采用的 `policy`、分类计数 `summary` 和全部 `rows`。每行给出用例 ID、步骤定位、状态和耗时，省略实际测量值、期望值、日志与原始报文。

```powershell
$report = Get-Content -Raw -LiteralPath "$results/regression.json" | ConvertFrom-Json
$report.rows | Where-Object kind -in 'newFailure', 'slower' |
    Select-Object caseId, step, baselineStatus, targetStatus, baselineMs, targetMs, deltaMs
```

离线命令在成功判定后原子替换指定的报告文件，拒绝将其写到输入文件路径。遇到错误请以退出码 2 为准，旧报告可能仍保留。运行 `peakcan-hil regression --help` 可查看全部选项。
