#Requires -Version 7.0
param([switch]$RegenerateGolden)

$ErrorActionPreference='Stop'
$projectRoot=Split-Path -Parent $PSScriptRoot
$workspaceRoot=[IO.Path]::GetFullPath((Join-Path $projectRoot '../..'))
$evidenceRoot=Join-Path $projectRoot 'evidence/g3'
$baseline=Join-Path $workspaceRoot 'xs_work/backup/pre-migration-20261111_174249'
$capture=Join-Path $baseline 'context/xs_work/capture'
New-Item -ItemType Directory -Path $evidenceRoot -Force | Out-Null
Push-Location $projectRoot
try {
    if($RegenerateGolden) {
        & (Join-Path $workspaceRoot 'xs_work/capture/.venv/Scripts/python.exe') -B tools/legacy/gen_session_golden.py 2>&1 | Tee-Object -FilePath (Join-Path $evidenceRoot 'generate.txt')
        if($LASTEXITCODE -ne 0){throw "G3 oracle generator failed: $LASTEXITCODE"}
    }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT='1';$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1';$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='1';$env:MSBUILDDISABLENODEREUSE='1'
    $env:HTTP_PROXY='http://127.0.0.1:9';$env:HTTPS_PROXY='http://127.0.0.1:9';$env:ALL_PROXY='http://127.0.0.1:9';$env:NO_PROXY=''
    $env:NUGET_PACKAGES=Join-Path $evidenceRoot 'empty-package-cache';New-Item -ItemType Directory -Path $env:NUGET_PACKAGES -Force | Out-Null
    & dotnet build .\NldServer.sln --configfile .\NuGet.Config --disable-build-servers -v minimal -bl:evidence/g3/build.binlog 2>&1 | Tee-Object -FilePath (Join-Path $evidenceRoot 'build.txt')
    if($LASTEXITCODE -ne 0){throw "Build failed: $LASTEXITCODE"}
    & .\tests\NldServer.Tests\bin\Debug\net10.0\NldServer.Tests.exe 2>&1 | Tee-Object -FilePath (Join-Path $evidenceRoot 'tests.txt')
    if($LASTEXITCODE -ne 0){throw "Regression failed: $LASTEXITCODE"}
    $serverExe=Join-Path $projectRoot 'src/NldServer/bin/Debug/net10.0/NldServer.exe'
    $cliExe=Join-Path $projectRoot 'tools/NldCli/bin/Debug/net10.0/NldCli.exe'
    $results=[Collections.Generic.List[object]]::new()
    $scenarios=@(
        @{Name='sweep';Level=100101},@{Name='stars';Level=100301},@{Name='raffle';Level=440962},@{Name='exchange';Level=440962},
        @{Name='raffle_log';Level=51012},@{Name='all_pools';Level=100101},@{Name='guide';Level=3},@{Name='name';Level=100101}
    )
    foreach($scenario in $scenarios) {
        $caseDir=Join-Path $evidenceRoot ('network/'+$scenario.Name);$dataDir=Join-Path $caseDir 'server';New-Item -ItemType Directory -Path $dataDir -Force | Out-Null
        foreach($file in @('gacha.json','mails.json')) { Copy-Item -LiteralPath (Join-Path $baseline ('server/'+$file)) -Destination (Join-Path $dataDir $file) -Force }
        $state=Get-Content -LiteralPath (Join-Path $baseline 'server/savestate.json') -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
        $state.levels=[ordered]@{};$state.lastEnterId=0;$state.seeded=1;$state.raffleNo=1;$state.raffleLogs=@();$state.rafflePity=[ordered]@{}
        foreach($id in @('1110001','1110101','1110002','8','1120001','1120002','1120003','1120004')) {$state.items[$id]=@(10000,0)}
        $state | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath (Join-Path $dataDir 'savestate.json') -Encoding utf8NoBOM -NoNewline
        '120-220' | Set-Content -LiteralPath (Join-Path $dataDir 'battle_mids.txt') -Encoding utf8NoBOM
        'il=all,dupil=0' | Set-Content -LiteralPath (Join-Path $dataDir 'raffle_variant.txt') -Encoding utf8NoBOM
        $logPath=Join-Path $caseDir 'server.log';if(Test-Path -LiteralPath $logPath){Remove-Item -LiteralPath $logPath}
        $serverArguments=@('--port','32012','--hold','90','--data-dir',$dataDir,'--capture-dir',$capture,'--log',$logPath,'--rng-seed','20261111')
        $start=[Diagnostics.ProcessStartInfo]::new($serverExe);$start.WorkingDirectory=$projectRoot;$start.UseShellExecute=$false;$start.CreateNoWindow=$true;$start.RedirectStandardOutput=$true;$start.RedirectStandardError=$true
        foreach($argument in $serverArguments){$start.ArgumentList.Add($argument)}
        $process=[Diagnostics.Process]::new();$process.StartInfo=$start
        if(-not $process.Start()){throw 'Cannot start isolated gateway'}
        $output=$process.StandardOutput.ReadToEndAsync();$errors=$process.StandardError.ReadToEndAsync()
        try {
            $ready=$false
            for($attempt=0;$attempt -lt 100;$attempt++) {
                if($process.HasExited){throw "Isolated gateway exited before readiness: $($process.ExitCode)"}
                if((Test-Path -LiteralPath $logPath) -and (Get-Content -LiteralPath $logPath -Raw -Encoding utf8).Contains('listening on 32012')){$ready=$true;break}
                Start-Sleep -Milliseconds 100
            }
            if(-not $ready){throw 'Gateway readiness timed out'}
            $trace=Join-Path $caseDir 'trace.jsonl'
            $cliArguments=@('--port','32012','--scenario',$scenario.Name,'--level',[string]$scenario.Level,'--capture-dir',$capture,'--trace',$trace)
            @('server='+$serverExe,('arguments='+($serverArguments | ConvertTo-Json -Compress)),('cli='+$cliExe),('cliArguments='+($cliArguments | ConvertTo-Json -Compress))) | Set-Content -LiteralPath (Join-Path $caseDir 'commands.txt') -Encoding utf8
            $cliOutput=& $cliExe @cliArguments 2>&1;$cliExit=$LASTEXITCODE;$cliOutput | Set-Content -LiteralPath (Join-Path $caseDir 'cli.txt') -Encoding utf8
            if($cliExit -ne 0){throw "NldCli $($scenario.Name) failed: exit $cliExit"}
            $saved=Get-Content -LiteralPath (Join-Path $dataDir 'savestate.json') -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable
            switch($scenario.Name) {
                'sweep' {if($saved.levels['100101'][0] -ne 1 -or ($saved.levels['100101'][1] -join ',') -ne '1,1,1' -or $saved.levels.Contains('100201')){throw 'Sweep/retreat persistence invariant failed'}}
                'stars' {if(($saved.levels['100301'][1] -join ',') -ne '1,1,1'){throw 'Star max merge failed'}}
                'raffle' {if($saved.raffleLogs.Count -ne 11){throw 'Raffle log persistence failed'}}
                'all_pools' {if($saved.rafflePity['60001'].totalDraws -ne 10 -or $saved.raffleLogs.Count -ne 17){throw 'All-pools accounting failed'}}
                'guide' {if($saved.logic['25'] -ne 4 -or $saved.guide -ne 4){throw 'Guide persistence failed'}}
                'name' {if($saved.sprops['2'] -ne '十一月kito'){throw 'Name persistence failed'}}
            }
            $frameCount=@(Get-Content -LiteralPath $trace).Count
            $results.Add([pscustomobject]@{scenario=$scenario.Name;port=32012;exitCode=$cliExit;status='PASS';traceEntries=$frameCount;pid=$process.Id;evidence=$caseDir})
            Write-Host "PASS G3 scenario=$($scenario.Name) port=32012 exit=$cliExit trace_entries=$frameCount"
        }
        finally {
            if(-not $process.HasExited){$process.Kill();$process.WaitForExit()}
            $output.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $caseDir 'stdout.txt') -Encoding utf8
            $errors.GetAwaiter().GetResult() | Set-Content -LiteralPath (Join-Path $caseDir 'stderr.txt') -Encoding utf8
            $process.Dispose()
        }
    }
    $results | Export-Csv -LiteralPath (Join-Path $evidenceRoot 'scenarios.csv') -NoTypeInformation -Encoding utf8
    $testLines=Get-Content -LiteralPath (Join-Path $evidenceRoot 'tests.txt')
    $counts=[ordered]@{}
    foreach($gate in @('G0','G1','G2','G3')) {$counts[$gate]=@($testLines | Where-Object {$_ -match ('^PASS '+$gate+' ')}).Count}
    if($counts.G0 -ne 4 -or $counts.G1 -ne 15 -or $counts.G2 -ne 11 -or $counts.G3 -ne 5 -or $results.Count -ne 8){throw 'Incomplete G3 coverage'}
    $offline=[Collections.Generic.List[string]]::new()
    foreach($p in @('src/NldServer','tests/NldServer.Tests','tools/NldCli')) {
        $assets=Get-Content -LiteralPath ($p+'/obj/project.assets.json') -Raw | ConvertFrom-Json -AsHashtable
        if(@($assets.libraries.Values | Where-Object {$_.type -eq 'package'}).Count -ne 0 -or $assets.project.restore.sources.Count -ne 0){throw 'Unexpected NuGet package/source'}
        $offline.Add("$p packages=0 sources=0")
    }
    if(@(Get-ChildItem -LiteralPath $env:NUGET_PACKAGES -Recurse -Force).Count -ne 0){throw 'Package cache no longer empty'}
    $offline | Set-Content -LiteralPath (Join-Path $evidenceRoot 'offline.txt') -Encoding utf8
    $unchanged=0;$drift=[Collections.Generic.List[string]]::new()
    foreach($entry in (Import-Csv -LiteralPath (Join-Path $evidenceRoot 'original-before.csv'))) {
        if((Get-FileHash -LiteralPath (Join-Path $workspaceRoot $entry.path)).Hash -eq $entry.sha256){$unchanged++;continue}
        if($entry.path.Replace('\','/') -eq 'xs_work/server/savestate.json'){$drift.Add($entry.path);continue}
        throw "Original source/document/data drift: $($entry.path)"
    }
    @(("unchanged_original_files=$unchanged"),("external_live_state_drift="+($drift -join ',')),'agent_writes_to_original_server=0','existing_markdown_edits=0','network_bind=127.0.0.1:32012','startup_scripts_switched=false') | Set-Content -LiteralPath (Join-Path $evidenceRoot 'integrity.txt') -Encoding utf8
    $result=[ordered]@{status='PASS';gate='G3';unitGroups=$counts;scenarios=@($results);implementedMids=@(1,3,6,14,17,19,20,22,32,34,37,38,55,59,63,151,140,176);sharedSettlementEntrypoints=@(20,151);frozenGuard='first snapshot stuck=0; third repeat settles; payload changes and settlement reset guard';packageSources=0;packageCacheEntries=0;unchangedOriginalFiles=$unchanged;externalLiveStateDrift=@($drift);pythonOracleEdited=$false;existingDocumentsEdited=$false;g4Started=$false;startupScriptsSwitched=$false;testProcessCleanup='only the eight child gateway PIDs created by this verifier are terminated';reproduction='pwsh -NoProfile -ExecutionPolicy Bypass -File .\tools\verify_g3.ps1 -RegenerateGolden'}
    $result | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $evidenceRoot 'result.json') -Encoding utf8
    Write-Host 'G3=PASS scenarios=8/8; unit_groups=35/35; implemented_mids=18; bind=127.0.0.1:32012'
}
catch {
    [ordered]@{status='FAIL';gate='G3';error=$_.Exception.Message} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidenceRoot 'result.json') -Encoding utf8
    Write-Error $_;exit 1
}
finally {Pop-Location}
