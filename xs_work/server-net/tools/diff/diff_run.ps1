#Requires -Version 7.0
param([string]$OnlyScenario)

$ErrorActionPreference='Stop'
$projectRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$workspaceRoot=[IO.Path]::GetFullPath((Join-Path $projectRoot '../..'))
$evidenceRoot=Join-Path $projectRoot 'evidence/g4'
$oracleRoot=Join-Path $workspaceRoot 'xs_work/server'
$baseline=Join-Path $workspaceRoot 'xs_work/backup/pre-migration-20261111_174249'
$pythonExe=Join-Path $workspaceRoot 'xs_work/capture/.venv/Scripts/python.exe'
$originalTemp=$env:TEMP;$originalTmp=$env:TMP
$processTemp=Join-Path $evidenceRoot 'tmp'
New-Item -ItemType Directory -Path $processTemp -Force | Out-Null
# This host denies child .NET writes to the system TEMP. Keep this process's
# scratch space within the already writable workspace; system settings stay intact.
$env:TEMP=$processTemp;$env:TMP=$processTemp
$runId=[DateTime]::UtcNow.ToString('yyyyMMdd_HHmmss_fff')
$tempBase=[IO.Path]::GetFullPath((Join-Path ([IO.Path]::GetTempPath()) 'nld-diff'))
$runRoot=[IO.Path]::GetFullPath((Join-Path $tempBase $runId))
if(-not $runRoot.StartsWith($tempBase+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)){throw 'Differential root escaped the intended TEMP/nld-diff directory'}
New-Item -ItemType Directory -Path $evidenceRoot,$runRoot -Force | Out-Null
$runEvidence=Join-Path $evidenceRoot $runId
New-Item -ItemType Directory -Path $runEvidence -Force | Out-Null
$rows=[Collections.Generic.List[object]]::new()

function Start-Isolated([string]$Exe,[string[]]$Arguments,[string]$WorkingDirectory,[hashtable]$EnvironmentValues) {
    $info=[Diagnostics.ProcessStartInfo]::new($Exe);$info.WorkingDirectory=$WorkingDirectory;$info.UseShellExecute=$false;$info.CreateNoWindow=$true;$info.RedirectStandardOutput=$true;$info.RedirectStandardError=$true
    foreach($argument in $Arguments){$info.ArgumentList.Add($argument)}
    $info.Environment['PYTHONUTF8']='1';$info.Environment['PYTHONDONTWRITEBYTECODE']='1'
    foreach($name in $EnvironmentValues.Keys){$info.Environment[$name]=[string]$EnvironmentValues[$name]}
    $process=[Diagnostics.Process]::new();$process.StartInfo=$info
    if(-not $process.Start()){throw "Cannot start $Exe"}
    return @{Process=$process;Out=$process.StandardOutput.ReadToEndAsync();Err=$process.StandardError.ReadToEndAsync()}
}
function Stop-Isolated($Child,[string]$Prefix) {
    if($null -eq $Child){return}
    if(-not $Child.Process.HasExited){$Child.Process.Kill($true);$Child.Process.WaitForExit()}
    $Child.Out.GetAwaiter().GetResult() | Set-Content -LiteralPath ($Prefix+'.stdout.txt') -Encoding utf8
    $Child.Err.GetAwaiter().GetResult() | Set-Content -LiteralPath ($Prefix+'.stderr.txt') -Encoding utf8
    $Child.Process.Dispose()
}
function Wait-Ready($Child,[string]$Log,[int]$Port) {
    for($attempt=0;$attempt -lt 150;$attempt++) {
        if($Child.Process.HasExited){throw "Isolated server on $Port exited: $($Child.Process.ExitCode)"}
        if((Test-Path -LiteralPath $Log) -and (Get-Content -LiteralPath $Log -Raw -Encoding utf8).Contains("listening on $Port")){return}
        Start-Sleep -Milliseconds 100
    }
    throw "Readiness timeout on $Port"
}
function Wait-Close([string]$Log,[int]$Expected) {
    for($attempt=0;$attempt -lt 100;$attempt++) {
        if(@(Select-String -LiteralPath $Log -Pattern '\[close\]' -Encoding utf8).Count -ge $Expected){return}
        Start-Sleep -Milliseconds 50
    }
    throw "Client-close log did not arrive: $Log"
}

Push-Location $projectRoot
try {
    foreach($port in @(32011,32012)) {
        $probe=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Any,$port)
        try{$probe.Start()}finally{$probe.Stop()}
    }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT='1';$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1';$env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE='1';$env:MSBUILDDISABLENODEREUSE='1'
    $env:HTTP_PROXY='http://127.0.0.1:9';$env:HTTPS_PROXY='http://127.0.0.1:9';$env:ALL_PROXY='http://127.0.0.1:9';$env:NO_PROXY=''
    $env:NUGET_PACKAGES=Join-Path $evidenceRoot 'empty-package-cache';New-Item -ItemType Directory -Path $env:NUGET_PACKAGES -Force | Out-Null
    & dotnet build .\NldServer.sln --configfile .\NuGet.Config --disable-build-servers -v minimal -bl:evidence/g4/build.binlog 2>&1 | Tee-Object -FilePath (Join-Path $runEvidence 'build.txt')
    if($LASTEXITCODE -ne 0){throw "Build failed: $LASTEXITCODE"}
    & .\tests\NldServer.Tests\bin\Debug\net10.0\NldServer.Tests.exe 2>&1 | Tee-Object -FilePath (Join-Path $runEvidence 'regression.txt')
    if($LASTEXITCODE -ne 0){throw "G0-G3 regression failed: $LASTEXITCODE"}
    $diffExe=Join-Path $projectRoot 'tools/diff/bin/Debug/net10.0/NldDiff.exe'
    $serverExe=Join-Path $projectRoot 'src/NldServer/bin/Debug/net10.0/NldServer.exe'
    $cliExe=Join-Path $projectRoot 'tools/NldCli/bin/Debug/net10.0/NldCli.exe'
    & $diffExe self-test 2>&1 | Tee-Object -FilePath (Join-Path $runEvidence 'comparator-self-tests.txt')
    if($LASTEXITCODE -ne 0){throw 'Comparator self-tests failed'}
    $cliHash=(Get-FileHash -LiteralPath $cliExe -Algorithm SHA256).Hash
    $pyRoot=Join-Path $runRoot 'py';$csRoot=Join-Path $runRoot 'cs'
    New-Item -ItemType Directory -Path $pyRoot,$csRoot -Force | Out-Null
    Copy-Item -LiteralPath $oracleRoot -Destination (Join-Path $pyRoot 'server') -Recurse -Force
    New-Item -ItemType Directory -Path (Join-Path $csRoot 'server') -Force | Out-Null
    foreach($root in @($pyRoot,$csRoot)) {
        $capture=Join-Path $root 'capture';New-Item -ItemType Directory -Path $capture -Force | Out-Null
        foreach($file in @('sbox_init.json','frames_login.txt','level_ids.txt')){Copy-Item -LiteralPath (Join-Path $baseline ('context/xs_work/capture/'+$file)) -Destination (Join-Path $capture $file) -Force}
    }
    $oracleManifest=foreach($source in (Get-ChildItem -LiteralPath $oracleRoot -Filter '*.py' -File -Recurse)) {
        $relative=[IO.Path]::GetRelativePath($oracleRoot,$source.FullName);$copy=Join-Path $pyRoot ('server/'+$relative)
        $hash=(Get-FileHash -LiteralPath $source.FullName).Hash
        if((Get-FileHash -LiteralPath $copy).Hash -ne $hash){throw "Oracle copy differs: $relative"}
        [pscustomobject]@{file=$relative;sha256=$hash}
    }
    $oracleManifest | Export-Csv -LiteralPath (Join-Path $runEvidence 'oracle-copy-hashes.csv') -NoTypeInformation -Encoding utf8
    $pristine=Join-Path $runRoot 'savestate.pristine.json'
    & $diffExe prepare --source (Join-Path $baseline 'server/savestate.json') --output $pristine
    if($LASTEXITCODE -ne 0){throw 'Cannot prepare pristine state'}
    Copy-Item -LiteralPath $pristine -Destination (Join-Path $runEvidence 'savestate.pristine.json')
    $scenarios=@(@{Name='sweep';Level=100101},@{Name='stars';Level=100301},@{Name='raffle';Level=440962},@{Name='exchange';Level=440962},@{Name='raffle_log';Level=51012},@{Name='all_pools';Level=100101},@{Name='guide';Level=3},@{Name='name';Level=100101})
    if($OnlyScenario){$scenarios=@($scenarios | Where-Object {$_.Name -eq $OnlyScenario});if($scenarios.Count -eq 0){throw 'Unknown selected scenario'}}
    foreach($scenario in $scenarios) {
        $case=Join-Path $runEvidence $scenario.Name;New-Item -ItemType Directory -Path $case -Force | Out-Null
        foreach($root in @($pyRoot,$csRoot)) {
            Copy-Item -LiteralPath $pristine -Destination (Join-Path $root 'server/savestate.json') -Force
            foreach($file in @('mails.json','gacha.json')){Copy-Item -LiteralPath (Join-Path $baseline ('server/'+$file)) -Destination (Join-Path $root ('server/'+$file)) -Force}
            '120-220' | Set-Content -LiteralPath (Join-Path $root 'server/battle_mids.txt') -Encoding utf8NoBOM
            'il=all,dupil=0' | Set-Content -LiteralPath (Join-Path $root 'server/raffle_variant.txt') -Encoding utf8NoBOM
        }
        $pyLog=Join-Path $pyRoot 'server/srv26.log';$csLog=Join-Path $csRoot 'server/srvnet.log'
        foreach($file in @($pyLog,$csLog)){if(Test-Path -LiteralPath $file){Remove-Item -LiteralPath $file}}
        $clock=Join-Path $case 'clock.json';'{}' | Set-Content -LiteralPath $clock -Encoding utf8NoBOM
        $pyChild=$null;$csChild=$null;$errorText=$null;$compare=$null;$fcExit=-1;$pyExit=-1;$csExit=-1
        try {
            $pyArgs=@('-B',(Join-Path $PSScriptRoot 'oracle_run.py'),'--seed','20261111',(Join-Path $pyRoot 'server/srv26.py'),'--port','32011','--hold','120')
            $csArgs=@('--port','32012','--hold','120','--data-dir',(Join-Path $csRoot 'server'),'--capture-dir',(Join-Path $csRoot 'capture'),'--log',$csLog,'--rng-seed','20261111')
            $pyChild=Start-Isolated $pythonExe $pyArgs (Join-Path $pyRoot 'server') @{}
            $csChild=Start-Isolated $serverExe $csArgs $projectRoot @{NLD_TEST_CLOCK_FILE=$clock}
            Wait-Ready $pyChild $pyLog 32011;Wait-Ready $csChild $csLog 32012
            $baseArgs=@('--scenario',$scenario.Name,'--level',[string]$scenario.Level,'--guid-time-ms','1794400000123')
            $pyTrace=Join-Path $case 'py.trace.jsonl';$csTrace=Join-Path $case 'cs.trace.jsonl'
            $pyCliArgs=@('--port','32011','--capture-dir',(Join-Path $pyRoot 'capture'),'--trace',$pyTrace)+$baseArgs
            $csCliArgs=@('--port','32012','--capture-dir',(Join-Path $csRoot 'capture'),'--trace',$csTrace)+$baseArgs
            [ordered]@{python=@($pythonExe)+$pyArgs;csharp=@($serverExe)+$csArgs;clientExe=$cliExe;clientSha256=$cliHash;pythonClient=$pyCliArgs;csharpClient=$csCliArgs;clockInjection='C# only; Python time is not replaced'} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $case 'commands.json') -Encoding utf8
            & $cliExe @pyCliArgs 2>&1 | Set-Content -LiteralPath (Join-Path $case 'py.cli.txt') -Encoding utf8;$pyExit=$LASTEXITCODE
            if($pyExit -ne 0){throw "Oracle client exit $pyExit"}
            $connections=if($scenario.Name -eq 'guide'){2}else{1}
            Wait-Close $pyLog $connections
            & $diffExe clock --trace $pyTrace --state (Join-Path $pyRoot 'server/savestate.json') --output $clock
            if($LASTEXITCODE -ne 0){throw 'Cannot create C# request clock plan'}
            if((Get-FileHash -LiteralPath $cliExe).Hash -ne $cliHash){throw 'NldCli binary changed between ports'}
            & $cliExe @csCliArgs 2>&1 | Set-Content -LiteralPath (Join-Path $case 'cs.cli.txt') -Encoding utf8;$csExit=$LASTEXITCODE
            if($csExit -ne 0){throw "C# client exit $csExit"}
            Wait-Close $csLog $connections
            Copy-Item -LiteralPath $pyLog -Destination (Join-Path $case 'py.raw.log') -Force
            Copy-Item -LiteralPath $csLog -Destination (Join-Path $case 'cs.raw.log') -Force
            Copy-Item -LiteralPath (Join-Path $pyRoot 'server/savestate.json') -Destination (Join-Path $case 'py.savestate.json') -Force
            Copy-Item -LiteralPath (Join-Path $csRoot 'server/savestate.json') -Destination (Join-Path $case 'cs.savestate.json') -Force
            & $diffExe compare --pytrace $pyTrace --cstrace $csTrace --pylog (Join-Path $case 'py.raw.log') --cslog (Join-Path $case 'cs.raw.log') --output $case 2>&1 | Set-Content -LiteralPath (Join-Path $case 'compare.txt') -Encoding utf8
            $compareExit=$LASTEXITCODE
            $fcArgs=@('/b',(Join-Path $case 'py.savestate.json'),(Join-Path $case 'cs.savestate.json'))
            $fcOutput=& (Join-Path $env:SystemRoot 'System32/fc.exe') @fcArgs 2>&1;$fcExit=$LASTEXITCODE
            @(("command=fc.exe "+($fcArgs | ConvertTo-Json -Compress)))+@($fcOutput)+@(("exit_code=$fcExit")) | Set-Content -LiteralPath (Join-Path $case 'fc-savestate.txt') -Encoding utf8
            if(Test-Path -LiteralPath (Join-Path $case 'compare.json')){$compare=Get-Content -LiteralPath (Join-Path $case 'compare.json') -Raw | ConvertFrom-Json -AsHashtable}
            if($compareExit -ne 0 -or $fcExit -ne 0){throw "Comparison failed: frames/logs=$compareExit, fc/b=$fcExit; $($compare.failures -join '; ')"}
        }
        catch {$errorText=$_.Exception.Message}
        finally {Stop-Isolated $pyChild (Join-Path $case 'py');Stop-Isolated $csChild (Join-Path $case 'cs')}
        $status=if($null -eq $errorText){'PASS'}else{'FAIL'}
        $rows.Add([pscustomobject]@{scenario=$scenario.Name;status=$status;pythonClientExit=$pyExit;csharpClientExit=$csExit;upFrames=$compare.upFrames;downFrames=$compare.downFrames;logsEqual=$compare.logsEqual;fcExit=$fcExit;error=$errorText;evidence=$case})
        $rows | Export-Csv -LiteralPath (Join-Path $runEvidence 'results.csv') -NoTypeInformation -Encoding utf8
        Write-Host "$status G4 scenario=$($scenario.Name) py_exit=$pyExit cs_exit=$csExit up=$($compare.upFrames) down=$($compare.downFrames) logs=$($compare.logsEqual) fc/b=$fcExit"
        if($errorText){Write-Host $errorText}
    }
    $unchanged=0;$drift=[Collections.Generic.List[string]]::new();$authorized=[Collections.Generic.List[string]]::new()
    $ledgerPath=Join-Path $workspaceRoot 'xs_work/server-net/evidence/g6.5/authorized-changes.json'
    $ledger=@{}
    if(Test-Path -LiteralPath $ledgerPath){
        foreach($entry in (Get-Content -LiteralPath $ledgerPath -Raw -Encoding UTF8 | ConvertFrom-Json).entries){
            $ledger[([string]$entry.path).Replace('\','/')]=[pscustomobject]@{before=$entry.before;after=$entry.after;kind=$entry.kind;archivedTo=$entry.archivedTo;reason=$entry.reason}
        }
    }
    foreach($entry in (Import-Csv -LiteralPath (Join-Path $evidenceRoot 'original-before.csv'))) {
        $key=$entry.path.Replace('\','/')
        $live=Join-Path $workspaceRoot $entry.path
        if(-not (Test-Path -LiteralPath $live)){
            # Only a G6 C-class archive may relocate a tracked file, and the moved copy must be byte-identical.
            if($ledger.ContainsKey($key) -and $ledger[$key].kind -eq 'moved' -and $ledger[$key].before -eq $entry.sha256){
                $dest=Join-Path $workspaceRoot $ledger[$key].archivedTo
                if((Test-Path -LiteralPath $dest) -and (Get-FileHash -LiteralPath $dest).Hash -eq $ledger[$key].after){$authorized.Add($key);continue}
            }
            throw "Tracked file missing without an authorized byte-identical archive: $($entry.path)"
        }
        $actual=(Get-FileHash -LiteralPath $live).Hash
        if($actual -eq $entry.sha256){$unchanged++;continue}
        if($key -eq 'xs_work/server/savestate.json'){$drift.Add($entry.path);continue}
        # An authorized edit must match the recorded transition exactly: same checkpoint hash and same current hash.
        if($ledger.ContainsKey($key) -and $ledger[$key].before -eq $entry.sha256 -and $ledger[$key].after -eq $actual){$authorized.Add($key);continue}
        throw "Original source/document/data changed without authorization: $($entry.path)"
    }
    foreach($entry in $oracleManifest){if((Get-FileHash -LiteralPath (Join-Path $pyRoot ('server/'+$entry.file))).Hash -ne $entry.sha256){throw 'Isolated oracle source was modified'}}
    $passed=@($rows | Where-Object {$_.status -eq 'PASS'}).Count
    $status=if($passed -eq 8 -and $rows.Count -eq 8){'PASS'}else{'FAIL'}
    $result=[ordered]@{gate='G4';status=$status;passed=$passed;total=$rows.Count;runRoot=$runRoot;evidence=$runEvidence;scenarios=@($rows);clientExe=$cliExe;clientSha256=$cliHash;
        timePolicy='Only contract time fields are masked in S->C frames. C->S wire and savestate bytes are exact. Python clock is real; C# IClock replays observed draw request times.';
        logPolicy='Strip HH:mm:ss.mmm; normalize only listening port and loopback peer port; validate outbound log prefixes against full trace and apply the same time masks. No business lines dropped.';
        unchangedOriginalFiles=$unchanged;authorizedChanges=@($authorized);authorizationLedger=(Join-Path $workspaceRoot 'xs_work/server-net/evidence/g6.5/authorized-changes.json');externalLiveStateDrift=@($drift);oracleSourcesUnchanged=$true;existingDocumentsEdited=@($authorized).Count;g5Started=$false;processTemp=$processTemp;systemTemp=$originalTemp;tempPolicy='TEMP/TMP overridden only for this verifier and its children because child .NET writes to system TEMP are denied';testProcessCleanup='only child server trees created by this run';reproduction='pwsh -NoProfile -ExecutionPolicy Bypass -File .\tools\diff\diff_run.ps1'}
    $result | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $runEvidence 'result.json') -Encoding utf8
    Copy-Item -LiteralPath (Join-Path $runEvidence 'result.json') -Destination (Join-Path $evidenceRoot 'result.json') -Force
    Copy-Item -LiteralPath (Join-Path $runEvidence 'results.csv') -Destination (Join-Path $evidenceRoot 'results.csv') -Force
    Write-Host "G4=$status scenarios=$passed/$($rows.Count); evidence=$runEvidence"
    if($status -ne 'PASS'){exit 1}
}
catch {
    [ordered]@{gate='G4';status='FAIL';error=$_.Exception.Message;runRoot=$runRoot;evidence=$runEvidence;g5Started=$false} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidenceRoot 'result.json') -Encoding utf8
    Write-Error $_;exit 1
}
finally {Pop-Location;$env:TEMP=$originalTemp;$env:TMP=$originalTmp}
