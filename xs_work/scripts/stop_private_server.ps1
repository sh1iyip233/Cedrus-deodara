# 停止雪松本地网关：撤 DNAT / adb reverse / 按端口结束网关进程
param([string]$AdbPath = 'D:\Program Files\Netease\MuMu\nx_main\adb.exe')

$ErrorActionPreference = "Continue"
$adb = Get-Command $AdbPath -CommandType Application -ErrorAction SilentlyContinue
if (-not $adb -and -not $PSBoundParameters.ContainsKey('AdbPath')) {
    $adb = Get-Command adb.exe -CommandType Application -ErrorAction SilentlyContinue
}
$serial = '127.0.0.1:16384'

Write-Host "[1/2] 撤设备 DNAT 与 adb reverse ..."
$deviceState = if ($adb) { & $adb.Source -s $serial get-state 2>$null }
$failed = $false
if ($deviceState -eq 'device') {
    $rule = '-p tcp -d 121.196.0.0/16 --dport 32011 -j DNAT --to-destination 127.0.0.1:32011'
    & $adb.Source -s $serial shell "su -c 'iptables -t nat -S OUTPUT >/dev/null || exit 1; if iptables -t nat -C OUTPUT $rule 2>/dev/null; then iptables -t nat -D OUTPUT $rule; fi'"
    if ($LASTEXITCODE -ne 0) { Write-Warning '设备端 DNAT 清理失败。'; $failed = $true }
    $reverses = & $adb.Source -s $serial reverse --list
    if ($LASTEXITCODE -ne 0) { Write-Warning '无法读取设备端 adb reverse 转发。'; $failed = $true }
    elseif ($reverses -match '\s+tcp:32011\s+tcp:32011\s*$') {
        & $adb.Source -s $serial reverse --remove tcp:32011
        if ($LASTEXITCODE -ne 0) { Write-Warning '设备端 adb reverse 清理失败。'; $failed = $true }
    }
} else {
    Write-Warning "未连接模拟器 $serial，无法确认设备端重定向已撤销。"
}

Write-Host "[2/2] 结束本地网关进程 ..."
$conns = Get-NetTCPConnection -LocalPort 32011 -State Listen -ErrorAction SilentlyContinue
foreach ($c in $conns) {
    $proc = Get-Process -Id $c.OwningProcess -ErrorAction SilentlyContinue
    if ($proc -and $proc.ProcessName -eq 'NldServer') {
        try {
            Stop-Process -Id $c.OwningProcess -Force -ErrorAction Stop
            Write-Host "      killed NldServer pid $($c.OwningProcess)"
        } catch {
            Write-Error $_
            $failed = $true
        }
    } else {
        Write-Host "      skip non-NldServer pid $($c.OwningProcess) ($($proc.ProcessName))"
    }
}

if ($failed) { exit 1 }
Write-Host '本地网关已停止。'
