@echo off
setlocal EnableExtensions
chcp 65001 >nul

set "SCRIPT_DIR=%~dp0"
set "MCP_EXE=%SCRIPT_DIR%peakcan-mcp.exe"
set "SILENT="
if /I "%~1"=="/silent" set "SILENT=1"
if /I "%~2"=="/silent" set "SILENT=1"

echo PeakCan MCP 注册工具
echo 服务器路径: %MCP_EXE%
echo.

rem dryrun 只打印命令，放在存在性检查之前：目录没复制全时也能看到该怎么手动执行。
if /I "%~1"=="/dryrun" goto :dryrun
if /I "%~2"=="/dryrun" goto :dryrun

if not exist "%MCP_EXE%" (
    echo [错误] 找不到 peakcan-mcp.exe
    echo        请确认已完整复制整个 mcp 目录，而不是只复制了 exe。
    goto :manual
)

where claude >nul 2>nul
if errorlevel 1 (
    echo [错误] PATH 中找不到 claude 命令。
    echo        请先安装 Claude Code CLI，或按下面的手工命令注册。
    goto :manual
)

rem 先删旧注册，避免同名配置叠加；未注册时返回非 0 可以忽略。
rem 不带 -s 的 remove 会从它实际所在的 scope 删除，兼容旧文档留下的 local 注册。
rem 必须加 call：npm 安装的 claude 是 claude.cmd，裸调用会把控制权交出去、不返回。
call claude mcp remove peakcan >nul 2>nul
call claude mcp remove -s user peakcan >nul 2>nul
call claude mcp add -s user peakcan -- "%MCP_EXE%"
if errorlevel 1 (
    echo [错误] claude mcp add 失败，请按下面的手工命令注册。
    goto :manual
)

echo.
echo [完成] 已注册到 Claude Code 用户作用域（所有项目可用）。
echo        请重启 Claude Code，然后执行 /mcp 确认 peakcan 为 connected。
goto :done

:dryrun
echo [dryrun] 将执行:
echo   claude mcp remove peakcan
echo   claude mcp remove -s user peakcan
echo   claude mcp add -s user peakcan -- "%MCP_EXE%"
goto :done

:manual
echo.
echo 手工注册（Claude Code）:
echo   claude mcp remove peakcan
echo   claude mcp add -s user peakcan -- "%MCP_EXE%"
echo.
echo Codex 配置（%%USERPROFILE%%\.codex\config.toml）:
echo   [mcp_servers.peakcan]
echo   command = "%MCP_EXE:\=/%"
echo.
echo 注意：必须保留 mcp 目录下的 dll、runtimeconfig.json 和 profiles。

:done
rem 双击运行时暂停；从命令行调用或显式 /silent 时不暂停。
if defined SILENT goto :end
echo "%cmdcmdline%" | find /I "%~nx0" >nul
if not errorlevel 1 pause
:end
endlocal
