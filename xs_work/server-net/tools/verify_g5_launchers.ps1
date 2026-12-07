#Requires -Version 7.0
$ErrorActionPreference='Stop'
$project=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$workspace=[IO.Path]::GetFullPath((Join-Path $project '../..'))
$evidence=Join-Path $project 'evidence/g5/launchers'
New-Item -ItemType Directory -Path $evidence -Force | Out-Null
function Owner {Get-NetTCPConnection -LocalPort 32011 -State Listen -ErrorAction SilentlyContinue | Select-Object -ExpandProperty OwningProcess -Unique}
function Require([bool]$Condition,[string]$Message){if(-not $Condition){throw $Message};Write-Host "PASS $Message"}
Require (-not (Owner)) 'port 32011 free before launcher verification'
$pythonIds=@(Get-Process python -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Id)
$start=Join-Path $workspace 'xs_work/scripts/start_private_server.ps1'
$stop=Join-Path $workspace 'xs_work/scripts/stop_private_server.ps1'
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File $start -NoApp -Announce 'G5 compatibility probe' 2>&1 | Tee-Object -FilePath (Join-Path $evidence 'powershell-start.txt')
Require ($LASTEXITCODE -eq 0) 'Windows PowerShell launcher NoApp/Announce exit 0'
$first=Owner
Require ($null -ne $first -and @( $first ).Count -eq 1) 'PowerShell launcher bound 32011'
$firstProcess=Get-CimInstance Win32_Process -Filter "ProcessId=$first"
Require ($firstProcess.ExecutablePath -eq (Join-Path $project 'dist/NldServer.exe')) 'PowerShell launcher uses published dist executable'
$info=[Diagnostics.ProcessStartInfo]::new('C:/Program Files/Git/bin/bash.exe');$info.WorkingDirectory=$workspace;$info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true
$info.ArgumentList.Add((Join-Path $workspace 'xs_work/server/helper.sh'));$info.ArgumentList.Add('restart_srv')
$child=[Diagnostics.Process]::new();$child.StartInfo=$info
if(-not $child.Start()){throw 'Cannot start helper restart_srv'}
$out=$child.StandardOutput.ReadToEndAsync();$err=$child.StandardError.ReadToEndAsync()
try {
    $second=$null
    for($attempt=0;$attempt -lt 50;$attempt++){
        if($child.HasExited){throw "helper exited $($child.ExitCode): $($err.GetAwaiter().GetResult())"}
        $candidate=Owner
        if($candidate -and $candidate -ne $first){$second=$candidate;break}
        Start-Sleep -Milliseconds 200
    }
    Require ($null -ne $second) 'helper restart_srv replaced the port owner'
    $secondProcess=Get-CimInstance Win32_Process -Filter "ProcessId=$second"
    Require ($secondProcess.ExecutablePath -eq (Join-Path $project 'dist/NldServer.exe')) 'helper uses published dist executable from another working directory'
    foreach($pythonId in $pythonIds){Require ($null -ne (Get-Process -Id $pythonId -ErrorAction SilentlyContinue)) "unrelated Python pid=$pythonId remains running"}
    $capture=Join-Path $workspace 'xs_work/capture'
    & (Join-Path $project 'tools/NldCli/bin/Debug/net10.0/NldCli.exe') --port 32011 --scenario raffle_log --level 51012 --capture-dir $capture --trace (Join-Path $evidence 'helper.trace.jsonl') 2>&1 | Tee-Object -FilePath (Join-Path $evidence 'helper-cli.txt')
    Require ($LASTEXITCODE -eq 0) 'helper real protocol login and raffle_log exit 0'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $stop 2>&1 | Tee-Object -FilePath (Join-Path $evidence 'powershell-stop.txt')
    Require ($LASTEXITCODE -eq 0 -and -not (Owner)) 'stop script removed the 32011 listener'
    [ordered]@{status='PASS';powershellStartPid=$first;helperServerPid=$second;firstCommand=$firstProcess.CommandLine;secondCommand=$secondProcess.CommandLine;unchangedPythonPids=$pythonIds;helperCliExit=0;stopPortReleased=$true} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $evidence 'result.json') -Encoding utf8
}finally{
    if(-not $child.HasExited){$child.Kill($true);$child.WaitForExit()}
    $out.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $evidence 'helper.stdout.txt') -Encoding utf8
    $err.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $evidence 'helper.stderr.txt') -Encoding utf8
    $child.Dispose()
}
Write-Host 'G5_LAUNCHERS=PASS powershell_start=True helper_restart=True stop_port_released=True'
