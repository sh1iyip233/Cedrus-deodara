#Requires -Version 7.0
$ErrorActionPreference='Stop'
$projectRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$workspaceRoot=[IO.Path]::GetFullPath((Join-Path $projectRoot '../..'))
$evidence=Join-Path $projectRoot 'evidence/g5'
$run=Join-Path $evidence ([DateTime]::UtcNow.ToString('yyyyMMdd_HHmmss_fff'))
$baseline=Join-Path $workspaceRoot 'xs_work/backup/pre-migration-20261111_174249'
New-Item -ItemType Directory -Path $run -Force | Out-Null
function Check([bool]$Condition,[string]$Message){if(-not $Condition){throw $Message};Write-Host "PASS $Message"}
function Child([string]$Exe,[string[]]$Arguments,[string]$Directory){
    $info=[Diagnostics.ProcessStartInfo]::new($Exe);$info.WorkingDirectory=$Directory;$info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true
    $info.Environment.Remove('NLD_TEST_CLOCK_FILE') | Out-Null
    foreach($argument in $Arguments){$info.ArgumentList.Add($argument)}
    $process=[Diagnostics.Process]::new();$process.StartInfo=$info
    if(-not $process.Start()){throw 'Cannot start child process'}
    return @{Process=$process;Out=$process.StandardOutput.ReadToEndAsync();Err=$process.StandardError.ReadToEndAsync()}
}
function Finish($Child,[string]$Prefix){
    if(-not $Child.Process.HasExited){$Child.Process.Kill($true);$Child.Process.WaitForExit()}
    $Child.Out.GetAwaiter().GetResult() | Set-Content -LiteralPath ($Prefix+'.stdout.txt') -Encoding utf8
    $Child.Err.GetAwaiter().GetResult() | Set-Content -LiteralPath ($Prefix+'.stderr.txt') -Encoding utf8
    $Child.Process.Dispose()
}
function Copy-TestData([string]$Directory){
    New-Item -ItemType Directory -Path $Directory -Force | Out-Null
    foreach($file in @('savestate.json','mails.json','gacha.json','battle_mids.txt','raffle_variant.txt')){Copy-Item -LiteralPath (Join-Path $baseline ('server/'+$file)) -Destination (Join-Path $Directory $file) -Force}
}
Push-Location $projectRoot
try {
    $g4=Get-Content -LiteralPath 'evidence/g4/result.json' -Raw | ConvertFrom-Json
    Check ($g4.status -eq 'PASS' -and $g4.passed -eq 8) 'G4 prerequisite 8/8'
    $beforeBat=Get-Content -LiteralPath (Join-Path $evidence 'backup/xs_work/server/start.bat') -Raw
    if($beforeBat -notmatch 'srv26\.py (?<flags>--hold [^"\r\n]+)'){throw 'Cannot read original srv26 arguments'}
    $flags=$Matches.flags
    $bat=Get-Content -LiteralPath (Join-Path $workspaceRoot 'xs_work/server/start.bat') -Raw
    $helper=Get-Content -LiteralPath (Join-Path $workspaceRoot 'xs_work/server/helper.sh') -Raw
    Check ($bat.Contains('"%NLDSRV%" '+$flags)) 'bat original srv26 argument list retained'
    Check ($helper.Contains('exec "$NLDSRV" '+$flags)) 'helper original srv26 argument list retained'
    $beforeHelper=Get-Content -LiteralPath (Join-Path $evidence 'backup/xs_work/server/helper.sh') -Raw
    foreach($name in @('PYTHON','DSH_PYTHON')){
        $pattern='(?m)^'+$name+'=[^\r\n]+'
        Check ([regex]::Match($helper,$pattern).Value -eq [regex]::Match($beforeHelper,$pattern).Value) "$name retained byte-for-byte"
    }
    Check (-not $helper.Contains('taskkill /f /im python.exe')) 'helper no longer terminates unrelated Python processes'
    foreach($name in @('start_private_server.ps1','stop_private_server.ps1')){
        $tokens=$null;$errors=$null;$path=Join-Path $workspaceRoot ('xs_work/scripts/'+$name)
        $ast=[Management.Automation.Language.Parser]::ParseFile($path,[ref]$tokens,[ref]$errors)
        Check ($errors.Count -eq 0) "PowerShell syntax $name"
        if($name -eq 'start_private_server.ps1'){
            Check (($ast.ParamBlock.Parameters.Name.VariablePath.UserPath -join ',') -eq 'NoApp,Announce') 'PowerShell NoApp/Announce entry points retained'
        }
        else {
            $previous=Get-Content -LiteralPath (Join-Path $evidence ('backup/xs_work/scripts/'+$name))
            $current=Get-Content -LiteralPath $path
            $oldLogic=($previous | Where-Object {$_.Trim() -and -not $_.Trim().StartsWith('#') -and -not $_.Trim().StartsWith('Write-Host')}) -join "`n"
            $newLogic=($current | Where-Object {$_.Trim() -and -not $_.Trim().StartsWith('#') -and -not $_.Trim().StartsWith('Write-Host')}) -join "`n"
            Check ($oldLogic -ceq $newLogic) 'stop script port-owner logic unchanged'
        }
    }
    & 'C:/Program Files/Git/bin/bash.exe' -n (Join-Path $workspaceRoot 'xs_work/server/helper.sh')
    Check ($LASTEXITCODE -eq 0) 'Bash syntax helper.sh'
    $flags | Set-Content -LiteralPath (Join-Path $run 'retained-server-arguments.txt') -Encoding utf8
    $env:DOTNET_CLI_TELEMETRY_OPTOUT='1';$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1';$env:MSBUILDDISABLENODEREUSE='1'
    $env:HTTP_PROXY='http://127.0.0.1:9';$env:HTTPS_PROXY='http://127.0.0.1:9';$env:ALL_PROXY='http://127.0.0.1:9';$env:NO_PROXY=''
    $env:NUGET_PACKAGES=Join-Path $evidence 'empty-package-cache';New-Item -ItemType Directory -Path $env:NUGET_PACKAGES -Force | Out-Null
    & ./build.ps1 2>&1 | Tee-Object -FilePath (Join-Path $run 'publish.txt')
    & dotnet build ./NldServer.sln --configfile ./NuGet.Config --disable-build-servers -v minimal 2>&1 | Tee-Object -FilePath (Join-Path $run 'build.txt')
    Check ($LASTEXITCODE -eq 0) 'zero-source solution build'
    & ./tests/NldServer.Tests/bin/Debug/net10.0/NldServer.Tests.exe 2>&1 | Tee-Object -FilePath (Join-Path $run 'regression.txt')
    Check ($LASTEXITCODE -eq 0) 'G0-G3 regression 35/35'
    $exe=Join-Path $projectRoot 'dist/NldServer.exe'
    $cold=Join-Path $run 'cold';$coldCwd=Join-Path $cold 'server-net';New-Item -ItemType Directory -Path $coldCwd -Force | Out-Null
    Copy-TestData (Join-Path $cold 'server')
    Copy-Item -LiteralPath (Join-Path $baseline 'context/xs_work/capture') -Destination (Join-Path $cold 'capture') -Recurse -Force
    $watch=[Diagnostics.Stopwatch]::StartNew();$child=Child $exe @('--hold','60') $coldCwd
    Write-Host "COLD_START pid=$($child.Process.Id) command=dist/NldServer.exe --hold 60 cwd=$coldCwd"
    try {
        Start-Sleep -Seconds 2
        Check (-not $child.Process.HasExited) 'published executable survived cold startup'
        Check ((Get-Content -LiteralPath (Join-Path $coldCwd 'srvnet.log') -Raw).Contains('listening on 32011')) 'cold default paths and port 32011 ready'
        while(-not $child.Process.WaitForExit(5000)){if($watch.Elapsed.TotalSeconds -gt 80){throw 'Cold --hold 60 did not exit'}}
        $watch.Stop();$coldExit=$child.Process.ExitCode
        Check ($coldExit -eq 0 -and $watch.Elapsed.TotalSeconds -ge 59 -and $watch.Elapsed.TotalSeconds -lt 80) 'cold --hold 60 exited naturally with code 0'
        [ordered]@{command=@($exe,'--hold','60');cwd=$coldCwd;exitCode=$coldExit;elapsedSeconds=$watch.Elapsed.TotalSeconds;naturalExit=$true} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'cold-start.json') -Encoding utf8
    }finally{Finish $child (Join-Path $run 'cold')}
    $cli=Join-Path $projectRoot 'tools/NldCli/bin/Debug/net10.0/NldCli.exe'
    $diff=Join-Path $projectRoot 'tools/diff/bin/Debug/net10.0/NldDiff.exe'
    $capture=Join-Path $baseline 'context/xs_work/capture'
    $rows=[Collections.Generic.List[object]]::new()
    $scenarios=@(@{Name='sweep';Level=100101},@{Name='stars';Level=100301},@{Name='raffle';Level=440962},@{Name='exchange';Level=440962},@{Name='raffle_log';Level=51012},@{Name='all_pools';Level=100101},@{Name='guide';Level=3},@{Name='name';Level=100101})
    foreach($scenario in $scenarios){
        $case=Join-Path $run ('network/'+$scenario.Name);$data=Join-Path $case 'server';Copy-TestData $data
        & $diff prepare --source (Join-Path $baseline 'server/savestate.json') --output (Join-Path $data 'savestate.json')
        Check ($LASTEXITCODE -eq 0) ('isolated pristine '+$scenario.Name)
        '120-220' | Set-Content -LiteralPath (Join-Path $data 'battle_mids.txt') -Encoding utf8NoBOM
        'il=all,dupil=0' | Set-Content -LiteralPath (Join-Path $data 'raffle_variant.txt') -Encoding utf8NoBOM
        $log=Join-Path $case 'server.log'
        $serverArgs=@($flags -split ' ')+@('--port','32012','--hold','90','--data-dir',$data,'--capture-dir',$capture,'--log',$log,'--rng-seed','20261111')
        $child=Child $exe $serverArgs $projectRoot
        try {
            $ready=$false
            for($attempt=0;$attempt -lt 150;$attempt++){
                if($child.Process.HasExited){throw 'Published server exited before readiness'}
                if((Test-Path -LiteralPath $log) -and (Get-Content -LiteralPath $log -Raw).Contains('listening on 32012')){$ready=$true;break}
                Start-Sleep -Milliseconds 100
            }
            Check $ready ('published gateway readiness '+$scenario.Name)
            $cliArgs=@('--port','32012','--scenario',$scenario.Name,'--level',[string]$scenario.Level,'--capture-dir',$capture,'--trace',(Join-Path $case 'trace.jsonl'),'--guid-time-ms','1794400000123')
            [ordered]@{exe=$exe;server=$serverArgs;cli=$cli;client=$cliArgs} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $case 'commands.json') -Encoding utf8
            & $cli @cliArgs 2>&1 | Set-Content -LiteralPath (Join-Path $case 'cli.txt') -Encoding utf8;$cliExit=$LASTEXITCODE
            Check ($cliExit -eq 0) ('published NldCli '+$scenario.Name)
            $saved=Get-Content -LiteralPath (Join-Path $data 'savestate.json') -Raw | ConvertFrom-Json -AsHashtable
            switch($scenario.Name){
                'sweep'{Check ($saved.levels['100101'][0] -eq 1 -and ($saved.levels['100101'][1] -join ',') -eq '1,1,1' -and -not $saved.levels.Contains('100201')) 'sweep/retreat saved invariants'}
                'stars'{Check (($saved.levels['100301'][1] -join ',') -eq '1,1,1') 'star max-merge saved invariant'}
                'raffle'{Check ($saved.raffleLogs.Count -eq 11) 'raffle 11 saved records'}
                'all_pools'{Check ($saved.rafflePity['60001'].totalDraws -eq 10 -and $saved.raffleLogs.Count -eq 17) 'all-pools saved accounting'}
                'guide'{Check ($saved.logic['25'] -eq 4 -and $saved.guide -eq 4) 'guide relogin persistence'}
                'name'{Check ($saved.sprops['2'] -eq '十一月kito') 'Chinese nickname persistence'}
            }
            $rows.Add([pscustomobject]@{scenario=$scenario.Name;status='PASS';exitCode=$cliExit;port=32012;server=$exe;evidence=$case})
            Write-Host "PASS G5 scenario=$($scenario.Name) published_dist=True exit=$cliExit"
        }finally{Finish $child (Join-Path $case 'server')}
    }
    $rows | Export-Csv -LiteralPath (Join-Path $run 'scenarios.csv') -NoTypeInformation -Encoding utf8
    $integrity=foreach($entry in (Import-Csv -LiteralPath (Join-Path $evidence 'protected-before.csv'))){
        $actual=(Get-FileHash -LiteralPath (Join-Path $workspaceRoot $entry.path)).Hash
        if($actual -ne $entry.sha256){throw "Protected file changed: $($entry.path)"}
        [pscustomobject]@{path=$entry.path;sha256=$actual;unchanged=$true}
    }
    $integrity | Export-Csv -LiteralPath (Join-Path $run 'protected-after.csv') -NoTypeInformation -Encoding utf8
    Check (@(Get-ChildItem -LiteralPath $env:NUGET_PACKAGES -Recurse -File -Force).Count -eq 0) 'NuGet package cache remains empty'
    Get-ChildItem -LiteralPath (Join-Path $projectRoot 'dist') -File | Get-FileHash -Algorithm SHA256 | Select-Object Path,Hash | Export-Csv -LiteralPath (Join-Path $run 'dist-hashes.csv') -NoTypeInformation -Encoding utf8
    $result=[ordered]@{status='PASS';scope='G5 automated checks; live MuMu lobby evidence is recorded separately';evidence=$run;coldExit=$coldExit;coldSeconds=$watch.Elapsed.TotalSeconds;regressionGroups=35;scenarios=@($rows);protectedOriginalFiles=$integrity.Count;pythonOracleEdited=$false;existingDocumentsEdited=$false;serverArgsRetained=$flags;g6Started=$false}
    $result | ConvertTo-Json -Depth 9 | Set-Content -LiteralPath (Join-Path $run 'automated.json') -Encoding utf8
    Copy-Item -LiteralPath (Join-Path $run 'automated.json') -Destination (Join-Path $evidence 'automated.json') -Force
    Write-Host "G5_AUTOMATED=PASS cold_exit=$coldExit scenarios=8/8; evidence=$run"
}catch{[ordered]@{status='FAIL';error=$_.Exception.Message;evidence=$run;g6Started=$false} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidence 'automated.json') -Encoding utf8;Write-Error $_;exit 1}
finally{Pop-Location}
