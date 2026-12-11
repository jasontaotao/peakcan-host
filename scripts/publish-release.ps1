#Requires -Version 5.1
<#
.SYNOPSIS
Build the PeakCan Host release package (desktop app + MCP server).

.DESCRIPTION
Produces artifacts/release/PeakCan-Host-<version>/ with:
  - App at the package root (win-x86, self-contained, single file)
  - mcp/ (win-x64, self-contained; includes profiles/ and register-mcp.cmd)
  - README.md copied from packaging/
The version comes from src/Directory.Build.props (the same file the Tier 3
ship script targets). Unless -SkipTests is passed, the MCP test suite is run
with PEAKCAN_MCP_E2E_EXE pointing at the packaged mcp/ so the E2E and
distribution-smoke tests validate the actual artifact.

.PARAMETER NoZip
Skip creating the companion zip file.

.PARAMETER SkipTests
Skip the MCP test gate (local iteration only).
#>
[CmdletBinding()]
param(
    [switch]$NoZip,
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$propsPath = Join-Path $repoRoot 'src\Directory.Build.props'
if (-not (Test-Path -LiteralPath $propsPath)) {
    throw "Version file not found: $propsPath"
}

$propsText = Get-Content -LiteralPath $propsPath -Raw
$versionMatch = [regex]::Match($propsText, '<Version>\s*([^<\s]+)\s*</Version>')
if (-not $versionMatch.Success) {
    throw "Cannot read <Version> from $propsPath"
}
$version = $versionMatch.Groups[1].Value

# Keep the assembly version in lockstep with <Version>: the MCP server reports
# GetName().Version, so a drift here would make the package and /mcp disagree.
$assemblyVersionMatch = [regex]::Match($propsText, '<AssemblyVersion>\s*([^<\s]+)\s*</AssemblyVersion>')
if (-not $assemblyVersionMatch.Success) {
    throw "Cannot read <AssemblyVersion> from $propsPath"
}
$assemblyVersion = $assemblyVersionMatch.Groups[1].Value
if ($assemblyVersion -ne $version -and
    -not $assemblyVersion.StartsWith("$version.", [StringComparison]::Ordinal)) {
    throw "AssemblyVersion $assemblyVersion does not match <Version> $version in $propsPath"
}

$releaseRoot = Join-Path $repoRoot 'artifacts\release'
$packageName = "PeakCan-Host-$version"
$packageDir = Join-Path $releaseRoot $packageName
$mcpDir = Join-Path $packageDir 'mcp'

Write-Host "Version: $version"
Write-Host "Output:  $packageDir"

if (Test-Path -LiteralPath $packageDir) {
    Remove-Item -LiteralPath $packageDir -Recurse -Force
}
New-Item -ItemType Directory -Path $packageDir -Force | Out-Null

# Desktop app: win-x86 is mandatory because zlgcan.dll is 32-bit.
dotnet publish (Join-Path $repoRoot 'src\PeakCan.Host.App\PeakCan.Host.App.csproj') `
    -c Release -r win-x86 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -o $packageDir
if ($LASTEXITCODE -ne 0) { throw "App publish failed (exit $LASTEXITCODE)" }

# MCP server: self-contained so the target machine needs no .NET runtime.
# Not single-file: the runtimeconfig.json and profiles/ must stay visible.
dotnet publish (Join-Path $repoRoot 'src\PeakCan.Host.Mcp\PeakCan.Host.Mcp.csproj') `
    -c Release -r win-x64 --self-contained true `
    -o $mcpDir
if ($LASTEXITCODE -ne 0) { throw "MCP publish failed (exit $LASTEXITCODE)" }

Copy-Item -LiteralPath (Join-Path $repoRoot 'packaging\README.md') `
    -Destination (Join-Path $packageDir 'README.md') -Force
Copy-Item -LiteralPath (Join-Path $repoRoot 'packaging\register-mcp.cmd') `
    -Destination (Join-Path $mcpDir 'register-mcp.cmd') -Force

# cmd.exe misparses LF-only batch files (labels / parenthesized blocks), so
# fail the package instead of shipping a script that only looks fine in git.
$registerCmd = Join-Path $mcpDir 'register-mcp.cmd'
$registerBytes = [System.IO.File]::ReadAllBytes($registerCmd)
if ([Array]::IndexOf($registerBytes, [byte]13) -lt 0) {
    throw "register-mcp.cmd has no CRLF line endings; check .gitattributes (*.cmd eol=crlf)."
}

$requiredFiles = @(
    (Join-Path $packageDir 'PeakCan.Host.exe'),
    (Join-Path $packageDir 'README.md'),
    (Join-Path $mcpDir 'peakcan-mcp.exe'),
    (Join-Path $mcpDir 'peakcan-mcp.dll'),
    (Join-Path $mcpDir 'peakcan-mcp.runtimeconfig.json'),
    (Join-Path $mcpDir 'register-mcp.cmd'),
    (Join-Path $mcpDir 'profiles\base\autosar-cannm@4.1.3.nmstd.yaml'),
    (Join-Path $mcpDir 'profiles\oem\geely-cv@2.0.nmstd.yaml')
)
foreach ($file in $requiredFiles) {
    if (-not (Test-Path -LiteralPath $file)) {
        throw "Release package is missing required file: $file"
    }
}

if (-not $SkipTests) {
    $previousE2EExe = $env:PEAKCAN_MCP_E2E_EXE
    $env:PEAKCAN_MCP_E2E_EXE = Join-Path $mcpDir 'peakcan-mcp.exe'
    try {
        dotnet test (Join-Path $repoRoot 'tests\PeakCan.Host.Mcp.Tests\PeakCan.Host.Mcp.Tests.csproj') -c Release
        if ($LASTEXITCODE -ne 0) { throw "MCP tests failed (exit $LASTEXITCODE)" }

        # 桌面 22 工具 vs MCP 19 工具的对账在 App.Tests 里；发布时一并跑，
        # 避免只跑 MCP 项目时漏掉共享分析层的清单漂移。
        dotnet test (Join-Path $repoRoot 'tests\PeakCan.Host.App.Tests\PeakCan.Host.App.Tests.csproj') `
            -c Release --filter "FullyQualifiedName~ToolCatalogReconciliationTests"
        if ($LASTEXITCODE -ne 0) {
            throw "Tool catalog reconciliation test failed (exit $LASTEXITCODE)"
        }
    }
    catch {
        # 测试门失败时标记目录，避免未验证的产物被当成发布包手工拷走。
        $incompleteDir = "$packageDir.incomplete"
        if (Test-Path -LiteralPath $incompleteDir) {
            Remove-Item -LiteralPath $incompleteDir -Recurse -Force
        }
        if (Test-Path -LiteralPath $packageDir) {
            Move-Item -LiteralPath $packageDir -Destination $incompleteDir
        }
        Write-Warning "Release test gate failed; package marked as $incompleteDir"
        throw
    }
    finally {
        if ($null -eq $previousE2EExe) {
            Remove-Item Env:\PEAKCAN_MCP_E2E_EXE -ErrorAction SilentlyContinue
        }
        else {
            $env:PEAKCAN_MCP_E2E_EXE = $previousE2EExe
        }
    }
}

if (-not $NoZip) {
    $zipPath = Join-Path $releaseRoot "$packageName-win-x86.zip"
    if (Test-Path -LiteralPath $zipPath) {
        Remove-Item -LiteralPath $zipPath -Force
    }
    Compress-Archive -Path (Join-Path $packageDir '*') `
        -DestinationPath $zipPath -CompressionLevel Optimal
    Write-Host "Zip:     $zipPath"
}

Write-Host "Done:    $packageDir"
