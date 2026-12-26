#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Baseline,
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [Parameter(Mandatory)] [string[]] $RunArguments,
    [string[]] $GateArguments = @(),
    [string] $Repeat = '1',
    [string] $Cli = 'peakcan-hil',
    [string[]] $HistorySnapshots = @(),
    [switch] $CaptureCaseLogs,
    [switch] $Evidence,
    [switch] $IncludeFrameData
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

try {
    if (-not (Test-Path -LiteralPath $Baseline -PathType Leaf)) {
        throw "找不到指定的 HIL 基线文件 $Baseline"
    }
    if ($RunArguments[0] -notlike '--*' -or
        ($RunArguments | Where-Object { $_ -in '--repeat', '--output', '--format', '--snapshot', '--help', '-h' })) {
        throw '传入常规 HIL 参数。脚本负责设置 --format、--output、--snapshot 和 --repeat。'
    }

    if ($GateArguments | Where-Object { $_ -in '--baseline', '--target', '--output', '--diagnosis-dir', '--history', '--evidence', '--include-frame-data' }) {
        throw '脚本管理准入路径和证据选项。请用 -HistorySnapshots、-Evidence 和 -IncludeFrameData。'
    }
    if ($IncludeFrameData -and -not $Evidence) { throw '-IncludeFrameData 需要同时指定 -Evidence。' }
    if ($Evidence) { $GateArguments += '--evidence' }
    if ($IncludeFrameData) { $GateArguments += '--include-frame-data' }
    if ($HistorySnapshots.Count -gt 20) { throw '最多支持 20 份历史快照。' }
    $historyArguments = foreach ($historyPath in $HistorySnapshots) {
        if (-not (Test-Path -LiteralPath $historyPath -PathType Leaf)) {
            throw "找不到历史目标快照 $historyPath"
        }
        '--history'
        $historyPath
    }

    $snapshot = Join-Path $OutputDirectory 'target.snapshot.json'
    $junit = Join-Path $OutputDirectory 'junit.xml'
    $report = Join-Path $OutputDirectory 'regression.json'
    $diagnosis = Join-Path $OutputDirectory 'diagnosis.json'
    $html = Join-Path $OutputDirectory 'diagnosis.html'
    $outputs = @($report, $diagnosis, $html)
    if ($Evidence) { $outputs += Join-Path $OutputDirectory 'diagnosis.zip' }
    foreach ($path in (@($snapshot, $junit) + $outputs)) {
        if (Test-Path -LiteralPath $path) { throw "结果已存在，请为本轮运行指定新目录 $OutputDirectory" }
    }
    if (-not (Test-Path -LiteralPath $OutputDirectory -PathType Container)) {
        $null = New-Item -ItemType Directory -Path $OutputDirectory
    }

    # 常规运行的 1 包括已知失败。只要已得到本轮完整快照，仍需执行回归判定。
    if ($CaptureCaseLogs) { $RunArguments += '--capture-case-logs' }
    & $Cli @RunArguments --format junit --output $junit --snapshot $snapshot --repeat $Repeat
    if ($LASTEXITCODE -notin 0, 1 -or -not (Test-Path -LiteralPath $snapshot -PathType Leaf)) { exit 2 }

    & $Cli regression --baseline $Baseline --target $snapshot --output $report --diagnosis-dir $OutputDirectory @historyArguments @GateArguments
    $gateExit = $LASTEXITCODE
    if ($gateExit -notin 0, 1) { exit 2 }
    foreach ($path in $outputs) {
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { exit 2 }
    }
    exit $gateExit
}
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 2
}
