#Requires -Version 7.0
$ErrorActionPreference='Stop'
$project=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$workspace=[IO.Path]::GetFullPath((Join-Path $project '../..'))
$evidence=Join-Path $project 'evidence/g6'
$run=Join-Path $evidence ([DateTime]::UtcNow.ToString('yyyyMMdd_HHmmss_fff'))
New-Item -ItemType Directory -Path $run -Force | Out-Null
function Need([bool]$Condition,[string]$Message){if(-not $Condition){throw $Message};Write-Host "PASS $Message"}
function Bytes([string]$Path){[IO.File]::ReadAllBytes($Path)}
function Same([byte[]]$A,[byte[]]$B){[Convert]::ToHexString($A) -ceq [Convert]::ToHexString($B)}
function Section([string]$Text,[string]$Start,[string]$End){$a=$Text.IndexOf($Start);$b=$Text.IndexOf($End,$a+$Start.Length);if($a -lt 0 -or $b -lt 0){throw 'Missing section anchor'};$Text.Substring($a,$b-$a).Trim()}
Push-Location $project
try {
    $backup=Join-Path $evidence 'backup'
    $old=Bytes (Join-Path $backup 'xs_work/server/guide_fix_log.md');$new=Bytes (Join-Path $workspace 'xs_work/server/guide_fix_log.md')
    Need (Same $old $new[0..($old.Length-1)]) 'guide ledger original three entries byte-exact prefix'
    foreach($path in @('xs_work/raffle_experiments.md','xs_work/protocol/C2S加密进展.md')){
        $old=Bytes (Join-Path $backup $path);$new=Bytes (Join-Path $workspace $path)
        Need (Same $old $new[($new.Length-$old.Length)..($new.Length-1)]) "historical body byte-exact suffix $path"
    }
    $old=[IO.File]::ReadAllText((Join-Path $backup 'xs_work/protocol/剧情表.md')).Replace("`r`n","`n")
    $new=[IO.File]::ReadAllText((Join-Path $workspace 'xs_work/protocol/剧情表.md')).Replace("`r`n","`n")
    Need ((Section $old '## 第0章' '## 剧情推进协议') -ceq (Section $new '## 第0章' '## 剧情推进协议')) '61 story resource rows unchanged'
    $path='xs_work/protocol/C2S加密已破译.md';$old=[IO.File]::ReadAllText((Join-Path $backup $path)).Replace("`r`n","`n");$new=[IO.File]::ReadAllText((Join-Path $workspace $path)).Replace("`r`n","`n")
    Need ((Section $old '# ' '### 5.1 启动') -ceq (Section $new '# ' '### 5.1 启动')) 'crypto facts and evidence before 5.1 unchanged'
    Need ((Section $old '### 5.2 注意' '## 10. 当前可用服务端') -ceq (Section $new '### 5.2 注意' '## 10. 当前可用服务端')) 'crypto sections 5.2 through 9 unchanged'
    Need ($old.Substring($old.IndexOf('## §11')) -ceq $new.Substring($new.IndexOf('## §11'))) 'crypto historical section 11 unchanged'
    $oracleEntries=@(Import-Csv -LiteralPath (Join-Path $evidence 'oracle-before.csv'))
    foreach($entry in $oracleEntries){if((Get-FileHash -LiteralPath (Join-Path $workspace $entry.path)).Hash -ne $entry.sha256){throw ('Oracle changed: '+$entry.path)}}
    Write-Host "PASS Python oracle source hashes $($oracleEntries.Count)/$($oracleEntries.Count) unchanged"
    $readme=Get-Content -LiteralPath (Join-Path $workspace 'xs_work/server/README.md') -Raw
    Need ($readme -notmatch '不需要应答|没有配套下行') 'obsolete mid151 claims removed'
    Need ($readme.Contains('第三次重复') -and $readme.Contains('LevelSettler.SettleAsync')) 'frozen guard and shared settlement documented'
    Need ($readme.Contains('mid=10 {msgId: 17}` + `mid=11')) 'nickname reply documentation matches implementation'
    $manual=[regex]::Match($readme,'(?m)^\.\\run\.ps1 (?<args>--hold[^\r\n]+)').Groups['args'].Value
    Need ($manual.Length -gt 0) 'README production launch arguments extracted'
    $g5=Get-Content -LiteralPath 'evidence/g5/automated.json' -Raw | ConvertFrom-Json
    Need ($manual -ceq $g5.serverArgsRetained) 'README production argv equals G5 tested argv'
    $env:HTTP_PROXY='http://127.0.0.1:9';$env:HTTPS_PROXY='http://127.0.0.1:9';$env:ALL_PROXY='http://127.0.0.1:9';$env:NO_PROXY=''
    $env:NUGET_PACKAGES=Join-Path $evidence 'empty-package-cache';New-Item -ItemType Directory -Path $env:NUGET_PACKAGES -Force | Out-Null
    & ./build.ps1 2>&1 | Tee-Object -FilePath (Join-Path $run 'readme-build.txt')
    & ./dist/NldServer.exe --help 2>&1 | Set-Content -LiteralPath (Join-Path $run 'server-help.txt') -Encoding utf8
    Need ($LASTEXITCODE -eq 0) 'README published executable help'
    & ./run.ps1 --help 2>&1 | Set-Content -LiteralPath (Join-Path $run 'wrapper-help.txt') -Encoding utf8
    Need ($LASTEXITCODE -eq 0) 'migration run wrapper help'
    & dotnet build ./tools/NldCli/NldCli.csproj --configfile ./NuGet.Config --disable-build-servers -v minimal 2>&1 | Tee-Object -FilePath (Join-Path $run 'readme-cli-build.txt')
    Need ($LASTEXITCODE -eq 0) 'README NldCli build'
    $cli=Join-Path $project 'tools/NldCli/bin/Debug/net10.0/NldCli.exe'
    & $cli --help 2>&1 | Set-Content -LiteralPath (Join-Path $run 'cli-help.txt') -Encoding utf8
    Need ($LASTEXITCODE -eq 0) 'README NldCli help'
    $baseline=Join-Path $workspace 'xs_work/backup/pre-migration-20261111_174249';$capture=Join-Path $baseline 'context/xs_work/capture'
    $rows=[Collections.Generic.List[object]]::new()
    $cases=@(@{Name='sweep';Level=100101},@{Name='stars';Level=100301},@{Name='raffle';Level=440962},@{Name='exchange';Level=440962},@{Name='raffle_log';Level=51012},@{Name='all_pools';Level=100101},@{Name='guide';Level=3},@{Name='name';Level=100101})
    foreach($case in $cases){
        $dir=Join-Path $run $case.Name;$data=Join-Path $dir 'server';New-Item -ItemType Directory -Path $data -Force | Out-Null
        foreach($file in @('gacha.json','mails.json','battle_mids.txt','raffle_variant.txt')){Copy-Item -LiteralPath (Join-Path $baseline ('server/'+$file)) -Destination (Join-Path $data $file)}
        & ./tools/diff/bin/Debug/net10.0/NldDiff.exe prepare --source (Join-Path $baseline 'server/savestate.json') --output (Join-Path $data 'savestate.json')
        Need ($LASTEXITCODE -eq 0) ('isolated fixture '+$case.Name)
        '120-220' | Set-Content (Join-Path $data 'battle_mids.txt') -Encoding utf8NoBOM
        'il=all,dupil=0' | Set-Content (Join-Path $data 'raffle_variant.txt') -Encoding utf8NoBOM
        $log=Join-Path $dir 'gateway.log'
        # Retain documented argv, then explicitly override port/time/data for a safe smoke run.
        $args=@('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $project 'run.ps1'))+@($manual -split ' ')+@('--port','32012','--hold','45','--data-dir',$data,'--capture-dir',$capture,'--log',$log,'--rng-seed','20261111')
        $info=[Diagnostics.ProcessStartInfo]::new('powershell.exe');$info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.WorkingDirectory=$workspace;$info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true;$info.Environment.Remove('NLD_TEST_CLOCK_FILE') | Out-Null
        foreach($arg in $args){$info.ArgumentList.Add($arg)}
        $process=[Diagnostics.Process]::new();$process.StartInfo=$info;if(-not $process.Start()){throw 'Cannot start run wrapper'}
        $output=$process.StandardOutput.ReadToEndAsync();$errors=$process.StandardError.ReadToEndAsync()
        try {
            $ready=$false
            for($i=0;$i -lt 150;$i++){if($process.HasExited){throw 'run wrapper exited before readiness'};if((Test-Path -LiteralPath $log) -and (Get-Content -LiteralPath $log -Raw).Contains('listening on 32012')){$ready=$true;break};Start-Sleep -Milliseconds 100}
            Need $ready ('README run wrapper ready '+$case.Name)
            $cliArgs=@('--port','32012','--scenario',$case.Name,'--level',[string]$case.Level,'--capture-dir',$capture,'--trace',(Join-Path $dir 'trace.jsonl'),'--guid-time-ms','1794400000123')
            [ordered]@{readmeOriginal=$manual;actualWrapperCommand=@('powershell.exe')+$args;client=@($cli)+$cliArgs;productionArgvEvidence='evidence/g5/automated.json';controlledOverrides='32012, hold 45, isolated data/capture/log, test seed'} | ConvertTo-Json -Depth 6 | Set-Content (Join-Path $dir 'commands.json') -Encoding utf8
            & $cli @cliArgs 2>&1 | Set-Content (Join-Path $dir 'cli.txt') -Encoding utf8;$clientExit=$LASTEXITCODE
            Need ($clientExit -eq 0) ('G6 README isolated scenario '+$case.Name)
            $rows.Add([pscustomobject]@{scenario=$case.Name;status='PASS';clientExit=$clientExit;port=32012;evidence=$dir})
        }finally{if(-not $process.HasExited){$process.Kill($true);$process.WaitForExit()};$output.GetAwaiter().GetResult() | Set-Content (Join-Path $dir 'stdout.txt') -Encoding utf8;$errors.GetAwaiter().GetResult() | Set-Content (Join-Path $dir 'stderr.txt') -Encoding utf8;$process.Dispose()}
    }
    $rows | Export-Csv (Join-Path $run 'readme-scenarios.csv') -NoTypeInformation -Encoding utf8
    $result=[ordered]@{status='PASS';scope='README commands and document preservation; strict docs scanner remains a separate gate';evidence=$run;scenarios=@($rows);historicalBodiesByteExact=$true;cryptoSectionsPreserved=$true;pythonOracleEdited=$false;productionArgvMatchesG5=$true;g65Started=$false;g7Started=$false}
    $result | ConvertTo-Json -Depth 9 | Set-Content (Join-Path $run 'content-verification.json') -Encoding utf8
    Copy-Item -LiteralPath (Join-Path $run 'content-verification.json') -Destination (Join-Path $evidence 'content-verification.json') -Force
    Write-Host "G6_CONTENT=PASS readme_scenarios=8/8; evidence=$run; scanner_gate=separate"
}catch{[ordered]@{status='FAIL';error=$_.Exception.Message;evidence=$run} | ConvertTo-Json | Set-Content (Join-Path $evidence 'content-verification.json') -Encoding utf8;Write-Error $_;exit 1}
finally{Pop-Location}
