#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Baseline,
    [Parameter(Mandatory)] [string] $OutputDirectory,
    [Parameter(Mandatory)] [string[]] $RunArguments,
    [string[]] $GateArguments = @(),
    [string] $Repeat = '1',
    [string] $Cli = 'peakcan-hil'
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

    $snapshot = Join-Path $OutputDirectory 'target.snapshot.json'
    $junit = Join-Path $OutputDirectory 'junit.xml'
    $report = Join-Path $OutputDirectory 'regression.json'
    foreach ($path in $snapshot, $junit, $report) {
        if (Test-Path -LiteralPath $path) { throw "结果已存在，请为本轮运行指定新目录 $OutputDirectory" }
    }
    if (-not (Test-Path -LiteralPath $OutputDirectory -PathType Container)) {
        $null = New-Item -ItemType Directory -Path $OutputDirectory
    }

    # 常规运行的 1 包括已知失败。只要已得到本轮完整快照，仍需执行回归判定。
    & $Cli @RunArguments --format junit --output $junit --snapshot $snapshot --repeat $Repeat
    if ($LASTEXITCODE -notin 0, 1 -or -not (Test-Path -LiteralPath $snapshot -PathType Leaf)) { exit 2 }

    & $Cli regression --baseline $Baseline --target $snapshot --output $report @GateArguments
    if ($LASTEXITCODE -notin 0, 1 -or -not (Test-Path -LiteralPath $report -PathType Leaf)) { exit 2 }
    exit $LASTEXITCODE
}
catch {
    [Console]::Error.WriteLine($_.Exception.Message)
    exit 2
}
