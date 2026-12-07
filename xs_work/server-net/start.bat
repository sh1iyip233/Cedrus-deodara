@echo off
chcp 65001 >nul
setlocal
set "SVDIR=D:\Cedrus deodara\xs_work\server"
set "NETDIR=D:\Cedrus deodara\xs_work\server-net"
set "NLDSRV=%NETDIR%\dist\NldServer.exe"
set "ADB=D:\Program Files\Netease\MuMu\nx_main\adb.exe"
set "MUMU=D:\Program Files\Netease\MuMu\nx_main\MuMuManager.exe"
set "SERIAL=127.0.0.1:16384"

if not exist "%NLDSRV%" (
  echo 请先运行 powershell -File "%NETDIR%\build.ps1"
  pause
  exit /b 1
)

echo [1/6] 释放端口 32011 ...
for /f "tokens=5" %%p in ('netstat -ano ^| findstr ":32011 " ^| findstr "LISTENING"') do taskkill /f /pid %%p >nul 2>&1

echo [2/6] 检查模拟器连接 ...
"%ADB%" connect %SERIAL% >nul 2>&1
"%ADB%" -s %SERIAL% shell getprop sys.boot_completed >nul 2>&1
if errorlevel 1 (
  echo       启动 MuMu 实例 0 ...
  "%MUMU%" control -v 0 launch >nul 2>&1
  for /l %%i in (1,1,40) do (
    timeout /t 3 >nul
    "%ADB%" connect %SERIAL% >nul 2>&1
    for /f "delims=" %%v in ('"%ADB%" -s %SERIAL% shell getprop sys.boot_completed 2^>nul') do (
      if "%%v"=="1" goto ready
    )
  )
  echo       模拟器启动超时
  pause
  exit /b 1
)
:ready

echo [3/6] adb reverse ...
"%ADB%" -s %SERIAL% reverse tcp:32011 tcp:32011

echo [4/6] iptables DNAT ...
"%ADB%" -s %SERIAL% shell "su -c 'iptables -t nat -D OUTPUT -p tcp -d 121.196.0.0/16 --dport 32011 -j DNAT --to-destination 127.0.0.1:32011'" >nul 2>&1
"%ADB%" -s %SERIAL% shell "su -c 'iptables -t nat -I OUTPUT -p tcp -d 121.196.0.0/16 --dport 32011 -j DNAT --to-destination 127.0.0.1:32011'"

echo [5/6] 启动服务端 ...
start "雪松本地网关" /D "%NETDIR%" "%NLDSRV%" --hold 5400 --variant 3 --node0 300001 --avatar-mode op+base --exit-mode op,level --battle-mids 120-220 --save 1 --mail-mode 1 --raffle-mode 1

echo [6/6] 启动游戏 ...
timeout /t 3 >nul
"%ADB%" -s %SERIAL% shell am force-stop com.phxh.nlddev.bilibili
"%ADB%" -s %SERIAL% shell monkey -p com.phxh.nlddev.bilibili -c android.intent.category.LAUNCHER 1 >nul 2>&1
timeout /t 45 >nul
"%ADB%" -s %SERIAL% shell input tap 1170 900

echo.
echo 本地网关日志: %NETDIR%\srvnet.log
echo GM 网页后台:  http://127.0.0.1:32080/gm
pause
