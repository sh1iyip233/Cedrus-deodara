# 启动雪松本地网关：起网关 + adb reverse + 设备 DNAT + 启动游戏
param(
    [switch]$NoApp,
    [string]$Announce = "雪松私人服务器 · 测试中"
)

$ErrorActionPreference = "Stop"
$adb = "D:\Program Files\Netease\MuMu\nx_main\adb.exe"
$srv = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../server-net'))
$gatewayExe = Join-Path $srv 'dist/NldServer.exe'
$serial = '127.0.0.1:16384'
$pkg = "com.phxh.nlddev.bilibili"
$act = "com.phxh.nlddev.GSCDemoPlayerActivity"

Write-Host "[1/4] 启动网关 ..."
if (-not (Test-Path -LiteralPath $gatewayExe)) {
    throw "请先运行 powershell -File `"$srv\build.ps1`""
}
# 保留旧脚本的 -Announce 调用入口；srv26 的邮件由 mails.json 管理。
# MVP 的 --delay / --ack-id 不属于 srv26 的兼容参数，不传给 NldServer。
if ($PSBoundParameters.ContainsKey('Announce')) {
    Write-Warning '-Announce 为旧 MVP 脚本兼容参数；当前邮件内容请在 server/mails.json 中配置。'
}
$existing = Get-NetTCPConnection -LocalPort 32011 -State Listen -ErrorAction SilentlyContinue
foreach ($c in $existing) {
    $proc = Get-Process -Id $c.OwningProcess -ErrorAction SilentlyContinue
    if ($proc -and $proc.ProcessName -eq 'NldServer') {
        Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 500
    }
}
$serverArgs = @('--hold', '5400', '--variant', '3', '--node0', '300001',
    '--avatar-mode', 'op+base', '--exit-mode', 'op,level', '--battle-mids', '120-220',
    '--save', '1', '--mail-mode', '1', '--raffle-mode', '1')
$gateway = Start-Process -FilePath $gatewayExe -ArgumentList $serverArgs `
    -WorkingDirectory $srv -WindowStyle Hidden -PassThru
Start-Sleep -Seconds 2
if ($gateway.HasExited) { throw "本地网关启动失败，exit=$($gateway.ExitCode)，请查看 $srv\srvnet.log" }

Write-Host "[2/4] 连接模拟器 ..."
& $adb connect $serial | Out-Null
& $adb -s $serial reverse tcp:32011 tcp:32011 | Out-Null

Write-Host "[3/4] 设备重定向 121.196.0.0/16:32011 -> 本机 ..."
& $adb -s $serial shell "su -c 'iptables -t nat -D OUTPUT -p tcp -d 121.196.0.0/16 --dport 32011 -j DNAT --to-destination 127.0.0.1:32011'" 2>$null
& $adb -s $serial shell "su -c 'iptables -t nat -I OUTPUT -p tcp -d 121.196.0.0/16 --dport 32011 -j DNAT --to-destination 127.0.0.1:32011'"

if (-not $NoApp) {
    Write-Host "[4/4] 重启游戏 ..."
    & $adb -s $serial shell "am force-stop $pkg"
    Start-Sleep -Seconds 1
    & $adb -s $serial shell "am start -n $pkg/$act" | Out-Null
    Write-Host "      等 30 秒后在模拟器里点一下标题页即可（B 站 token 会静默登录）"
} else {
    Write-Host "[4/4] 跳过启动游戏"
}

Write-Host ""
Write-Host "日志：$srv\srvnet.log"
Write-Host "GM 后台：http://127.0.0.1:32080/gm"
Write-Host "收工：powershell -File `"D:\Cedrus deodara\xs_work\scripts\stop_private_server.ps1`""
