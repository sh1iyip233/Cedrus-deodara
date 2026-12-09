# 停止雪松本地网关：撤 DNAT / adb reverse / 按端口结束网关进程
$ErrorActionPreference = "Continue"
$adb = "D:\Program Files\Netease\MuMu\nx_main\adb.exe"
$serial = '127.0.0.1:16384'

Write-Host "[1/3] 撤设备 DNAT ..."
& $adb -s $serial shell "su -c 'iptables -t nat -D OUTPUT -p tcp -d 121.196.0.0/16 --dport 32011 -j DNAT --to-destination 127.0.0.1:32011'" 2>$null

Write-Host "[2/3] 撤 adb reverse ..."
& $adb -s $serial reverse --remove tcp:32011 2>$null

Write-Host "[3/3] 结束本地网关进程 ..."
$conns = Get-NetTCPConnection -LocalPort 32011 -State Listen -ErrorAction SilentlyContinue
foreach ($c in $conns) {
    $proc = Get-Process -Id $c.OwningProcess -ErrorAction SilentlyContinue
    if ($proc -and $proc.ProcessName -eq 'NldServer') {
        Stop-Process -Id $c.OwningProcess -Force -ErrorAction SilentlyContinue
        Write-Host "      killed NldServer pid $($c.OwningProcess)"
    } else {
        Write-Host "      skip non-NldServer pid $($c.OwningProcess) ($($proc.ProcessName))"
    }
}

Write-Host "本地网关已停止，设备端重定向与 adb reverse 已撤销。"
