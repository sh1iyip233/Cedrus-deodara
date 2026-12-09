@echo off
chcp 65001 >nul
setlocal
set "NETDIR=%~dp0"
set "NLDSRV=%NETDIR%dist\NldServer.exe"
set "ADB=D:\Program Files\Netease\MuMu\nx_main\adb.exe"
set "MUMU=D:\Program Files\Netease\MuMu\nx_main\MuMuManager.exe"
set "SERIAL=127.0.0.1:16384"
if not exist "%ADB%" set "ADB=adb.exe"

if not exist "%NLDSRV%" (
  echo 请先运行 powershell -File "%NETDIR%build.ps1"
  pause
  exit /b 1
)

echo [1/3] 检查模拟器连接 ...
"%ADB%" connect %SERIAL% >nul 2>&1
call :boot_ready
if not errorlevel 1 goto ready
echo       启动 MuMu 实例 0 ...
"%MUMU%" control -v 0 launch >nul 2>&1
if errorlevel 1 (
  echo       无法启动 MuMu，请手动启动模拟器后重试。
  pause
  exit /b 1
)
for /l %%i in (1,1,40) do (
  timeout /t 3 >nul
  "%ADB%" connect %SERIAL% >nul 2>&1
  call :boot_ready
  if not errorlevel 1 goto ready
)
echo       模拟器启动超时
pause
exit /b 1
:ready

echo [2/3] 配置重定向，启动网关与游戏 ...
powershell -NoProfile -ExecutionPolicy Bypass -File "%NETDIR%..\scripts\start_private_server.ps1" -AdbPath "%ADB%"
if errorlevel 1 (
  pause
  exit /b 1
)

echo [3/3] 等待游戏标题页 ...
timeout /t 45 >nul
"%ADB%" -s %SERIAL% shell input tap 1170 900
set "RC=%ERRORLEVEL%"
pause
exit /b %RC%

:boot_ready
"%ADB%" -s %SERIAL% shell getprop sys.boot_completed 2>nul | findstr /x "1" >nul
exit /b %ERRORLEVEL%
