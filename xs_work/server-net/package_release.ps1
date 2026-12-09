<#
.SYNOPSIS
    一键构建「雪松（Cedrus deodara）本地私服 - 傻瓜式部署包」及分发 ZIP 压缩包。
.DESCRIPTION
    1. 发布 win-x64 独立单文件自包含 NldServer.exe（用户无需安装 .NET 运行时）；
    2. 拷贝只读协议资源、纯净游戏配置表与免 Root 直连 APK（不携带个人存档/账号）；
    3. 生成一键启动/GM后台/停止/安装APK/重置存档脚本与中文使用说明；
    4. 可选打包为即下即用的 ZIP 压缩包。
#>
param(
    [string]$Version = '1.1.0',
    [string]$OutputBase = (Join-Path $PSScriptRoot '../../release'),
    [switch]$SkipZip
)

$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'

$ServerNetDir = $PSScriptRoot
$WorkRoot = Split-Path (Split-Path $ServerNetDir -Parent) -Parent
$OutputBase = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputBase)
$PkgName = '雪松私服一键包'
$PkgRoot = Join-Path $OutputBase $PkgName
$ZipPath = Join-Path $OutputBase "${PkgName}_v${Version}.zip"
$ApkName = "雪松私服直连版_v${Version}.apk"

$SrcApk = Join-Path $WorkRoot 'xs_repack\direct_signed.apk'
$SrcCapture = Join-Path $WorkRoot 'xs_work\capture'
$SrcServerData = Join-Path $WorkRoot 'xs_work\server'
$Csproj = Join-Path $ServerNetDir 'src\NldServer\NldServer.csproj'

if (-not (Test-Path $SrcApk)) {
    throw "找不到直连 APK: $SrcApk（请先运行 xs_repack\build_direct_apk.py）"
}

Write-Host "[1/5] 清理并准备输出目录: $PkgRoot" -ForegroundColor Cyan
if (Test-Path -LiteralPath $PkgRoot) {
    $existing = Get-Item -LiteralPath $PkgRoot -Force
    if (-not $existing.PSIsContainer -or $existing.Parent.FullName.TrimEnd('\', '/') -ne $OutputBase.TrimEnd('\', '/') -or
        ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "无法安全替换输出目录: $PkgRoot"
    }
    Remove-Item -LiteralPath $existing.FullName -Recurse -Force
}
New-Item -ItemType Directory -Force -Path `
    $PkgRoot, `
    (Join-Path $PkgRoot 'bin'), `
    (Join-Path $PkgRoot 'assets\cdn'), `
    (Join-Path $PkgRoot 'data'), `
    (Join-Path $PkgRoot 'logs') | Out-Null

Write-Host '[2/5] 发布 win-x64 独立单文件 NldServer.exe（免装 .NET）...' -ForegroundColor Cyan
$tmpNuget = Join-Path $env:TEMP "nld_release_nuget_$([Guid]::NewGuid().ToString('N')).config"
@'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
'@ | Set-Content -Path $tmpNuget -Encoding UTF8

try {
    & dotnet publish $Csproj `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -o (Join-Path $PkgRoot 'bin') `
        --configfile $tmpNuget `
        "-p:RestoreConfigFile=$tmpNuget" `
        '-p:RestoreSources=https://api.nuget.org/v3/index.json' `
        '-p:PublishSingleFile=true' `
        '-p:IncludeNativeLibrariesForSelfExtract=true' `
        '-p:EnableCompressionInSingleFile=true' `
        '-p:DebugType=none' `
        '-p:DebugSymbols=false' `
        '-p:NuGetAudit=false'
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "在线 NuGet 还原失败，尝试使用本地缓存离线发布..."
        & dotnet publish $Csproj `
            -c Release `
            -r win-x64 `
            --self-contained true `
            --no-restore `
            -o (Join-Path $PkgRoot 'bin') `
            '-p:PublishSingleFile=true' `
            '-p:IncludeNativeLibrariesForSelfExtract=true' `
            '-p:EnableCompressionInSingleFile=true' `
            '-p:DebugType=none' `
            '-p:DebugSymbols=false' `
            '-p:NuGetAudit=false'
    }
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: exit $LASTEXITCODE" }
}
finally {
    if (Test-Path $tmpNuget) { Remove-Item -Force $tmpNuget -ErrorAction SilentlyContinue }
}

Write-Host '[3/5] 拷贝静态协议资源、纯净配置表与直连 APK...' -ForegroundColor Cyan
Copy-Item (Join-Path $SrcCapture 'frames_login.txt') (Join-Path $PkgRoot 'assets\') -Force
Copy-Item (Join-Path $SrcCapture 'sbox_init.json') (Join-Path $PkgRoot 'assets\') -Force
Copy-Item (Join-Path $SrcCapture 'level_ids.txt') (Join-Path $PkgRoot 'assets\') -Force
Copy-Item (Join-Path $SrcCapture 'cdn\_ExtBuildInfo.json') (Join-Path $PkgRoot 'assets\cdn\') -Force

foreach ($cfg in 'cultivation.json','shop.json','gacha.json','hotupdate.json','battle_mids.txt','raffle_variant.txt') {
    $srcFile = Join-Path $SrcServerData $cfg
    if (-not (Test-Path $srcFile)) { throw "缺少必要配置文件: $srcFile" }
    Copy-Item $srcFile (Join-Path $PkgRoot 'data\') -Force
}

Copy-Item $SrcApk (Join-Path $PkgRoot $ApkName) -Force

Write-Host '[4/5] 生成一键批处理脚本与使用说明...' -ForegroundColor Cyan
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
function Write-CrLfUtf8([string]$path, [string]$content) {
    $normalized = $content -replace "`r?`n", "`r`n"
    [System.IO.File]::WriteAllText($path, $normalized, $utf8NoBom)
}

Write-CrLfUtf8 (Join-Path $PkgRoot '1.启动私服.bat') (@'
@echo off
chcp 65001 >nul
setlocal EnableExtensions EnableDelayedExpansion
title 雪松本地私服 - 运行中（关闭此窗口即停止服务）

set "ROOT=%~dp0"
set "ROOT_CLEAN=%ROOT:~0,-1%"
set "EXE=%ROOT_CLEAN%\bin\NldServer.exe"
set "DATA_DIR=%ROOT_CLEAN%\data"
set "ASSETS_DIR=%ROOT_CLEAN%\assets"
set "LOG_DIR=%ROOT_CLEAN%\logs"
set "LOG_FILE=%LOG_DIR%\server.log"

if not exist "%EXE%" (
    echo [错误] 找不到服务端程序: %EXE%
    echo 请确认已将压缩包完整解压后再运行（不要在压缩软件内直接双击）。
    echo.
    pause
    exit /b 1
)

for %%F in ("%ASSETS_DIR%\frames_login.txt" "%ASSETS_DIR%\sbox_init.json" "%DATA_DIR%\cultivation.json" "%DATA_DIR%\shop.json" "%DATA_DIR%\gacha.json" "%DATA_DIR%\hotupdate.json") do (
    if not exist %%F (
        echo [错误] 缺少必要数据文件: %%~F
        echo 请确认压缩包已完整解压，目录结构未被破坏。
        echo.
        pause
        exit /b 1
    )
)

if not exist "%LOG_DIR%" mkdir "%LOG_DIR%"

for /f "tokens=5" %%P in ('netstat -ano ^| findstr /R /C:":32011 .*LISTENING"') do (
    set "OCC_PID=%%P"
    set "OCC_NAME="
    for /f "tokens=1 delims=," %%N in ('tasklist /FI "PID eq %%P" /FO CSV /NH 2^>nul') do set "OCC_NAME=%%~N"
    if /I "!OCC_NAME!"=="NldServer.exe" (
        echo [提示] 检测到旧的私服进程 ^(PID=!OCC_PID!^)，正在自动重启...
        taskkill /F /PID !OCC_PID! >nul 2>&1
        timeout /t 1 /nobreak >nul
    ) else (
        echo [错误] 端口 32011 已被其他程序占用：!OCC_NAME! ^(PID=!OCC_PID!^)
        echo 请先关闭占用该端口的程序后重试。
        echo.
        pause
        exit /b 1
    )
)

for /f "tokens=5" %%P in ('netstat -ano ^| findstr /R /C:":32080 .*LISTENING"') do (
    set "GM_PID=%%P"
    set "GM_NAME="
    for /f "tokens=1 delims=," %%N in ('tasklist /FI "PID eq %%P" /FO CSV /NH 2^>nul') do set "GM_NAME=%%~N"
    echo [警告] GM 后台端口 32080 已被占用：!GM_NAME! ^(PID=!GM_PID!^)，GM 网页可能无法打开。
)

cls
echo ====================================================================
echo   雪松（Cedrus deodara）本地私服 - 傻瓜式一键启动器
echo ====================================================================
echo   游戏网关:  127.0.0.1:32011  ^(模拟器直连 10.0.2.2:32011^)
echo   GM 后台:   http://127.0.0.1:32080/gm
echo   存档目录:  %DATA_DIR%
echo   日志文件:  %LOG_FILE%
echo --------------------------------------------------------------------
echo   [使用提示]
echo   1. 首次游玩：将「__APK_NAME__」拖进 MuMu 等模拟器安装
echo      （无需 Root、无需 ADB、无需改代理；若装过官方版请先卸载）
echo   2. 保持本黑框窗口处于开启状态，在模拟器中直接打开游戏即可登录
echo   3. 需要发道具/角色/调关卡/发邮件：双击「2.打开GM后台.bat」
echo   4. 停止私服：直接关闭本窗口或按 Ctrl+C（存档实时自动保存）
echo ====================================================================
echo.
echo [正在启动本地服务端...]
echo.

"%EXE%" --port 32011 --hold Infinity --variant 3 --node0 300001 --avatar-mode op+base --exit-mode op,level --battle-mids 120-220 --save 1 --mail-mode 1 --raffle-mode 1 --data-dir "%DATA_DIR%" --capture-dir "%ASSETS_DIR%" --log "%LOG_FILE%"
set "RC=%ERRORLEVEL%"

echo.
if not "%RC%"=="0" (
    echo [异常退出] 服务端已停止，退出码: %RC%
    echo 请查看日志文件排查原因: %LOG_FILE%
) else (
    echo [已停止] 服务端已安全退出，存档已保存。
)
echo.
pause
exit /b %RC%
'@).Replace('__APK_NAME__', $ApkName)

Write-CrLfUtf8 (Join-Path $PkgRoot '2.打开GM后台.bat') @'
@echo off
chcp 65001 >nul
setlocal
title 打开雪松私服 GM 后台

set "GM_URL=http://127.0.0.1:32080/gm"
set "HEALTH_URL=http://127.0.0.1:32080/health"

powershell -NoProfile -Command "try { $r = Invoke-WebRequest -UseBasicParsing -Uri '%HEALTH_URL%' -TimeoutSec 2; if ($r.StatusCode -eq 200) { exit 0 } else { exit 1 } } catch { exit 1 }" >nul 2>&1
if errorlevel 1 (
    echo ============================================================
    echo   [提示] 私服尚未启动，无法连接 GM 后台！
    echo ============================================================
    echo.
    echo   请先双击「1.启动私服.bat」启动服务端，
    echo   保持黑框窗口开启后，再运行本脚本。
    echo.
    pause
    exit /b 1
)

echo 正在打开 GM 网页后台: %GM_URL%
start "" "%GM_URL%"
exit /b 0
'@

Write-CrLfUtf8 (Join-Path $PkgRoot '3.停止私服.bat') @'
@echo off
chcp 65001 >nul
setlocal EnableExtensions EnableDelayedExpansion
title 停止雪松本地私服

set "FOUND=0"
for /f "tokens=2 delims=," %%P in ('tasklist /FI "IMAGENAME eq NldServer.exe" /FO CSV /NH 2^>nul') do (
    set "PID=%%~P"
    if not "!PID!"=="" (
        set "FOUND=1"
        echo 正在关闭 NldServer.exe ^(PID=!PID!^)...
        taskkill /F /PID !PID! >nul 2>&1
    )
)

if "!FOUND!"=="0" (
    echo 当前没有正在运行的私服进程 ^(NldServer.exe^)。
) else (
    echo.
    echo 私服已停止，存档已保存在 data 目录中。
)
echo.
pause
exit /b 0
'@

Write-CrLfUtf8 (Join-Path $PkgRoot '4.一键安装APK到MuMu.bat') (@'
@echo off
chcp 65001 >nul
setlocal EnableExtensions EnableDelayedExpansion
title 一键安装雪松私服 APK 到模拟器

set "ROOT=%~dp0"
set "APK=%ROOT%__APK_NAME__"

if not exist "%APK%" (
    echo [错误] 找不到 APK 文件: %APK%
    echo 请确认压缩包已完整解压。
    echo.
    pause
    exit /b 1
)

echo ============================================================
echo   雪松私服直连版 APK 一键安装助手
echo ============================================================
echo   提示：也可以直接把「__APK_NAME__」拖进模拟器安装。
echo.
echo [1/3] 正在自动查找模拟器 ADB ...

set "ADB="
for /f "usebackq delims=" %%A in (`powershell -NoProfile -Command "$candidates = @(); foreach ($drv in 'C','D','E','F') { $candidates += @(\"${drv}:\Program Files\Netease\MuMu\nx_main\adb.exe\", \"${drv}:\Program Files\Netease\MuMuPlayer-12.0\shell\adb.exe\", \"${drv}:\Program Files\Netease\MuMu Player 12\shell\adb.exe\", \"${drv}:\Program Files\Netease\MuMuPlayerGlobal-12.0\shell\adb.exe\", \"${drv}:\leidian\LDPlayer9\adb.exe\") }; foreach ($reg in 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*','HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*','HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*') { Get-ItemProperty $reg -ErrorAction SilentlyContinue | Where-Object { $_.DisplayName -match 'MuMu|雷电' } | ForEach-Object { if ($_.InstallLocation) { $candidates += (Join-Path $_.InstallLocation 'nx_main\adb.exe'); $candidates += (Join-Path $_.InstallLocation 'shell\adb.exe'); $candidates += (Join-Path $_.InstallLocation 'adb.exe') } } }; $hit = $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1; if (-not $hit) { $cmd = Get-Command adb.exe -ErrorAction SilentlyContinue; if ($cmd) { $hit = $cmd.Source } }; if ($hit) { Write-Output $hit }"`) do (
    set "ADB=%%A"
)

if "%ADB%"=="" (
    echo.
    echo [提示] 未自动找到模拟器自带的 adb.exe。
    echo 没关系！请按以下最简单的方式安装：
    echo   1. 打开你的安卓模拟器（推荐 MuMu 模拟器 12，x86_64）
    echo   2. 直接用鼠标把本文件夹里的「__APK_NAME__」拖进模拟器画面
    echo   3. 等待几秒提示安装完成即可！
    echo.
    pause
    exit /b 0
)

echo       找到 ADB: %ADB%
echo [2/3] 正在连接已启动的模拟器...
"%ADB%" connect 127.0.0.1:16384 >nul 2>&1
"%ADB%" connect 127.0.0.1:7555 >nul 2>&1

set "SERIAL="
for /f "skip=1 tokens=1,2" %%D in ('"%ADB%" devices') do (
    if "%%E"=="device" (
        if "!SERIAL!"=="" set "SERIAL=%%D"
    )
)

if "!SERIAL!"=="" (
    echo.
    echo [提示] 未检测到已启动的模拟器设备！
    echo 请先打开 MuMu 模拟器并等待进入桌面后，再重新运行本脚本；
    echo 或者直接用鼠标把「__APK_NAME__」拖进模拟器窗口安装。
    echo.
    pause
    exit /b 1
)

echo       已连接设备: !SERIAL!
echo [3/3] 正在安装 APK（文件约 218 MB，请耐心等待 10~30 秒）...
echo.

set "OUT_TMP=%TEMP%\nld_apk_install.txt"
"%ADB%" -s !SERIAL! install -r "%APK%" > "%OUT_TMP%" 2>&1
set "RC=%ERRORLEVEL%"
type "%OUT_TMP%"

findstr /C:"INSTALL_FAILED_UPDATE_INCOMPATIBLE" "%OUT_TMP%" >nul 2>&1
if not errorlevel 1 (
    echo.
    echo ============================================================
    echo   [需要操作] 检测到模拟器内已安装官方原版《雪松》！
    echo   由于签名不同无法直接覆盖，请先在模拟器中卸载原版游戏，
    echo   然后重新运行本脚本（或直接拖入 APK）即可成功安装。
    echo ============================================================
    del /q "%OUT_TMP%" >nul 2>&1
    echo.
    pause
    exit /b 1
)

del /q "%OUT_TMP%" >nul 2>&1
echo.
if "%RC%"=="0" (
    echo ============================================================
    echo   安装成功！
    echo   现在双击「1.启动私服.bat」，再在模拟器中打开游戏即可游玩！
    echo ============================================================
) else (
    echo [安装失败] 请检查模拟器是否正常运行，或直接将 APK 拖进模拟器安装。
)
echo.
pause
exit /b %RC%
'@).Replace('__APK_NAME__', $ApkName)

Write-CrLfUtf8 (Join-Path $PkgRoot '5.重置存档.bat') @'
@echo off
chcp 65001 >nul
setlocal EnableExtensions DisableDelayedExpansion
title 重置雪松私服存档（自动备份）

echo ============================================================
echo   雪松本地私服 - 存档重置工具
echo ============================================================
echo   此操作将：
echo   1. 自动把当前存档备份到 backup\ 文件夹（随时可还原）
echo   2. 清空玩家进度、账号与邮件记录，恢复为全新初始号
echo   3. 保留卡池、商店、养成等游戏配置不变
echo ============================================================
echo.

for /f "tokens=2 delims=," %%P in ('tasklist /FI "IMAGENAME eq NldServer.exe" /FO CSV /NH 2^>nul') do (
    if not "%%~P"=="" (
        echo [提示] 检测到私服正在运行 ^(PID=%%~P^)，请先关闭「1.启动私服.bat」后再重置存档！
        echo.
        pause
        exit /b 1
    )
)

set "CONFIRM="
set /p "CONFIRM=请输入 YES 并按回车确认重置存档（输入其他内容取消）: "
if /I not "%CONFIRM%"=="YES" (
    echo.
    echo 已取消操作，存档未做任何修改。
    pause
    exit /b 0
)

powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0bin\reset_save.ps1"
if errorlevel 1 (
    echo.
    echo [错误] 重置未完成，请查看上方错误和备份路径。
    pause
    exit /b 1
)

echo.
echo 重置完成！下次启动「1.启动私服.bat」后将自动生成全新初始存档。
echo 如需恢复旧存档，可将上方备份目录中的文件复制回 data\ 目录。
echo.
pause
exit /b 0
'@

Write-CrLfUtf8 (Join-Path $PkgRoot 'bin\reset_save.ps1') @'
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dataDir = Join-Path $root 'data'
$data = Get-Item -LiteralPath $dataDir -Force
$accountsDir = Join-Path $dataDir 'accounts'
$accounts = Get-Item -LiteralPath $accountsDir -Force -ErrorAction SilentlyContinue
foreach ($entry in @($data, $accounts)) {
    if ($entry -and (-not $entry.PSIsContainer -or ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint))) {
        throw "Expected a local directory: $($entry.FullName)"
    }
}
if ($accounts -and $accounts.FullName -ne $accountsDir) {
    throw "Unexpected accounts directory: $($accounts.FullName)"
}

$files = @(Get-ChildItem -LiteralPath $dataDir -File -Force | Where-Object {
    $_.Name -like 'savestate.json*' -or $_.Name -like 'accounts.json*' -or
    $_.Name -like 'mails.json*' -or $_.Name -like 'legions.json*'
})
$backupDir = Join-Path (Join-Path $root 'backup') ('save_' + (Get-Date -Format 'yyyyMMdd_HHmmss_fffffff'))
[IO.Directory]::CreateDirectory($backupDir) | Out-Null
Write-Host "Backup: $backupDir"
foreach ($file in $files) {
    Copy-Item -LiteralPath $file.FullName -Destination $backupDir -Force
}
if ($accounts) {
    Copy-Item -LiteralPath $accounts.FullName -Destination $backupDir -Recurse -Force
}

foreach ($file in $files) {
    Remove-Item -LiteralPath $file.FullName -Force
}
if ($accounts) {
    Remove-Item -LiteralPath $accounts.FullName -Recurse -Force
}
'@

Write-CrLfUtf8 (Join-Path $PkgRoot '使用说明.txt') (@'
====================================================================
  雪松（Cedrus deodara）本地私服 - 傻瓜式一键部署包 (v__VERSION__)
====================================================================

本包已集成独立单文件服务端（免安装 .NET / Python）与免 Root 直连客户端 APK，
无需 Root、无需 ADB 转发、无需配置代理或修改 hosts，解压即可游玩！

--------------------------------------------------------------------
【三步快速开始】
--------------------------------------------------------------------
第 1 步：完整解压压缩包
  请将整个压缩包解压到一个文件夹（例如 D:\雪松私服一键包\），
  不要在压缩软件窗口里直接双击运行。

第 2 步：安装私服客户端 APK 到模拟器
  - 推荐使用 MuMu 模拟器 12（或其他 x86_64 架构安卓模拟器，如雷电模拟器）。
  - 方式 A（最简单）：打开模拟器，直接用鼠标把本目录里的
    「__APK_NAME__」拖进模拟器画面中安装。
  - 方式 B：打开 MuMu 模拟器后，双击运行「4.一键安装APK到MuMu.bat」。
  * 注意：如果模拟器里之前安装过官方原版《雪松》，由于签名不同无法覆盖，
    请先在模拟器桌面卸载原版游戏，再安装本包内的 APK。

第 3 步：启动服务端并进入游戏
  - 双击「1.启动私服.bat」，看到日志出现
    `listening on 32011` 与 `GM panel: http://127.0.0.1:32080/gm` 即启动成功。
  - 保持这个黑框窗口处于开启状态（不要关闭），回到模拟器点开游戏即可登录！
  - 游戏内可用 B 站账号正常过 SDK 登录，服务端会自动为你创建独立本地存档。

--------------------------------------------------------------------
【网页版 GM 后台（发道具 / 抽卡 / 改等级 / 发邮件）】
--------------------------------------------------------------------
- 启动私服后，双击「2.打开GM后台.bat」，或浏览器直接访问：
  http://127.0.0.1:32080/gm
- 默认免密直进（仅监听本机 127.0.0.1，外网不可访问）。
- 如需设置 GM 后台密码，可用记事本打开 data\hotupdate.json，
  修改 `"gmPassword": "你的密码"` 并保存（支持热重载，无需重启服务端）。

--------------------------------------------------------------------
【目录说明】
--------------------------------------------------------------------
- 1.启动私服.bat          一键启动本地游戏网关（端口 32011）与 GM 后台（端口 32080）
- 2.打开GM后台.bat        浏览器打开本地 GM 管理面板
- 3.停止私服.bat          一键停止后台运行的私服进程
- 4.一键安装APK到MuMu.bat 自动查找 MuMu 模拟器并安装直连 APK
- 5.重置存档.bat          自动备份旧存档并恢复全新初始号
- __APK_NAME__  免 Root 直连客户端（仅改写 32011 端口指向 10.0.2.2）
- bin\NldServer.exe       独立单文件服务端（已内置运行环境，无需另装 .NET）
- data\                   游戏配置与全部玩家存档（迁移电脑时复制此文件夹即可）
- assets\                 只读协议初始化数据（请勿删除或修改）
- logs\                   服务端运行日志（server.log）

--------------------------------------------------------------------
【常见问题排查】
--------------------------------------------------------------------
1. 双击「1.启动私服.bat」提示 Windows 保护你的电脑 / 杀软拦截？
   - 自编译本地可执行程序无商业数字签名，可能触发 SmartScreen 提示，
     点击「更多信息 -> 仍要运行」即可。

2. 游戏内一直转圈或提示连接服务器失败？
   - 请确认「1.启动私服.bat」的黑框窗口仍处于打开状态，且没有报错。
   - 请确认安装的是本包提供的「__APK_NAME__」（仅支持 x86_64 模拟器；
     暂不支持纯 ARM 手机或纯 ARM 模拟器直接运行）。
   - 请确认模拟器网络模式为默认 NAT（不要改为桥接模式，否则 10.0.2.2 无法映射本机）。

3. 换电脑如何保留存档？
   - 直接把 data\ 文件夹复制覆盖到新电脑的同位置即可。

4. 想重开新档怎么办？
   - 先关闭服务端，再双击「5.重置存档.bat」，旧存档会自动备份在 backup\ 目录。
'@).Replace('__APK_NAME__', $ApkName).Replace('__VERSION__', $Version)

if (-not $SkipZip) {
    Write-Host "[5/5] 正在打包分发压缩包: $ZipPath ..." -ForegroundColor Cyan
    if (Test-Path $ZipPath) { Remove-Item -Force $ZipPath }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $PkgRoot,
        $ZipPath,
        [System.IO.Compression.CompressionLevel]::Fastest,
        $true
    )
    $zipInfo = Get-Item $ZipPath
    Write-Host ("打包完成！ZIP 大小: {0:N2} MB -> {1}" -f ($zipInfo.Length / 1MB), $ZipPath) -ForegroundColor Green
} else {
    Write-Host "[5/5] 已跳过 ZIP 打包。目录位置: $PkgRoot" -ForegroundColor Green
}
