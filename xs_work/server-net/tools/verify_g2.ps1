#Requires -Version 7.0
param([switch]$RegenerateGolden)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$workspaceRoot = [IO.Path]::GetFullPath((Join-Path $projectRoot '../..'))
$evidenceRoot = Join-Path $projectRoot 'evidence/g2'
$goldenRoot = Join-Path $projectRoot 'tests/golden/g2'
New-Item -ItemType Directory -Path $evidenceRoot -Force | Out-Null
Push-Location $projectRoot
try {
    if ($RegenerateGolden) {
        $pythonExe = Join-Path $workspaceRoot 'xs_work/capture/.venv/Scripts/python.exe'
        & $pythonExe -B tools/legacy/gen_domain_golden.py 2>&1 | Tee-Object -FilePath (Join-Path $evidenceRoot 'generate.txt')
        if ($LASTEXITCODE -ne 0) { throw "Golden generator failed: exit $LASTEXITCODE" }
    }
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    $env:DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
    $env:MSBUILDDISABLENODEREUSE = '1'
    $env:HTTP_PROXY = 'http://127.0.0.1:9'
    $env:HTTPS_PROXY = 'http://127.0.0.1:9'
    $env:ALL_PROXY = 'http://127.0.0.1:9'
    $env:NO_PROXY = ''
    $env:NUGET_PACKAGES = Join-Path $evidenceRoot 'empty-package-cache'
    New-Item -ItemType Directory -Path $env:NUGET_PACKAGES -Force | Out-Null
    & dotnet build .\NldServer.sln --configfile .\NuGet.Config --disable-build-servers -v minimal -bl:evidence/g2/build.binlog 2>&1 |
        Tee-Object -FilePath (Join-Path $evidenceRoot 'build.txt')
    if ($LASTEXITCODE -ne 0) { throw "Build failed: exit $LASTEXITCODE" }
    & .\tests\NldServer.Tests\bin\Debug\net10.0\NldServer.Tests.exe 2>&1 |
        Tee-Object -FilePath (Join-Path $evidenceRoot 'tests.txt')
    if ($LASTEXITCODE -ne 0) { throw "Golden checks failed: exit $LASTEXITCODE" }

    $fcExe = Join-Path $env:SystemRoot 'System32/fc.exe'
    $comparisons = @(
        @{ Name = 'savestate'; Oracle = 'savestate.golden.json'; Actual = 'real-cs-savestate.json' },
        @{ Name = 'savestate_live'; Oracle = 'savestate-live.golden.json'; Actual = 'live_snapshot-cs-savestate.json' },
        @{ Name = 'mails'; Oracle = 'mails.golden.json'; Actual = 'real-cs-mails.json' }
    )
    $fcResults = foreach ($comparison in $comparisons) {
        $expected = Join-Path $goldenRoot $comparison.Oracle
        $actual = Join-Path $evidenceRoot $comparison.Actual
        $fcOutput = & $fcExe /b $expected $actual 2>&1
        $fcExit = $LASTEXITCODE
        @(("command=fc.exe /b `"$expected`" `"$actual`"")) + @($fcOutput) + @(("exit_code=$fcExit")) |
            Set-Content -LiteralPath (Join-Path $evidenceRoot ('fc-' + $comparison.Name + '.txt')) -Encoding utf8
        if ($fcExit -ne 0) { throw "fc /b failed: $($comparison.Name), exit $fcExit" }
        Write-Host "FC_$($comparison.Name)=PASS exit=$fcExit"
        [ordered]@{ name = $comparison.Name; exitCode = $fcExit; bytes = (Get-Item -LiteralPath $actual).Length;
            sha256 = (Get-FileHash -LiteralPath $actual -Algorithm SHA256).Hash }
    }

    $offline = [Collections.Generic.List[string]]::new()
    foreach ($assetsPath in @('src/NldServer/obj/project.assets.json', 'tests/NldServer.Tests/obj/project.assets.json')) {
        $assets = Get-Content -LiteralPath $assetsPath -Raw | ConvertFrom-Json -AsHashtable
        $packages = @($assets.libraries.Values | Where-Object { $_.type -eq 'package' })
        if ($packages.Count -ne 0 -or $assets.project.restore.sources.Count -ne 0) { throw "Unexpected NuGet dependency: $assetsPath" }
        $offline.Add("$assetsPath packages=0 sources=0")
    }
    $references = 0
    foreach ($projectPath in @('src/NldServer/NldServer.csproj', 'tests/NldServer.Tests/NldServer.Tests.csproj')) {
        [xml]$project = Get-Content -LiteralPath $projectPath -Raw
        $references += $project.SelectNodes('//PackageReference').Count
    }
    if ($references -ne 0) { throw 'PackageReference must stay zero' }
    if (@(Get-ChildItem -LiteralPath $env:NUGET_PACKAGES -Recurse -Force).Count -ne 0) { throw 'Package cache must stay empty' }
    $offline.Add('PackageReference=0; package_cache_entries=0')
    $offline.Add('Network boundary: no package sources + invalid process proxies; host adapters remain enabled.')
    $offline | Set-Content -LiteralPath (Join-Path $evidenceRoot 'offline.txt') -Encoding utf8

    $originalBefore = Join-Path $evidenceRoot 'original-before.csv'
    if (-not (Test-Path -LiteralPath $originalBefore)) { throw 'Missing original source/document hash checkpoint' }
    $unchanged = 0
    $externalDrift = [Collections.Generic.List[string]]::new()
    foreach ($entry in (Import-Csv -LiteralPath $originalBefore)) {
        $source = Join-Path $workspaceRoot $entry.path
        $hash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
        if ($hash -eq $entry.sha256) { $unchanged++; continue }
        if ($entry.path.Replace('\', '/') -eq 'xs_work/server/savestate.json') { $externalDrift.Add($entry.path); continue }
        throw "Original source/document/data changed: $($entry.path)"
    }
    @(("unchanged_original_files=$unchanged"), ("external_live_state_drift=" + ($externalDrift -join ',')),
        'agent_writes_to_original_server=0', 'existing_markdown_edits=0', 'oracle_execution=temporary isolated copy; bytecode writes disabled') |
        Set-Content -LiteralPath (Join-Path $evidenceRoot 'integrity.txt') -Encoding utf8

    $provenance = Get-Content -LiteralPath (Join-Path $goldenRoot 'provenance.json') -Raw | ConvertFrom-Json -AsHashtable
    $testLines = Get-Content -LiteralPath (Join-Path $evidenceRoot 'tests.txt')
    $g1Passes = @($testLines | Where-Object { $_ -match '^PASS G1 ' }).Count
    $g0Passes = @($testLines | Where-Object { $_ -match '^PASS G0 ' }).Count
    $g2Passes = @($testLines | Where-Object { $_ -match '^PASS G2 ' }).Count
    if ($g2Passes -ne 11 -or $g1Passes -ne 15 -or $g0Passes -ne 4) { throw 'Unexpected test-group coverage' }
    if ($provenance.counts.businessCases -ne 333 -or $provenance.counts.businessSteps -ne 668) { throw 'Incomplete domain business coverage' }
    $result = [ordered]@{
        status = 'PASS'; gate = 'G2'; baseline = $provenance.baseline; python = 'specified venv CPython oracle'
        goldenCounts = $provenance.counts; g2GroupsPassed = $g2Passes; g1GroupsPassed = $g1Passes; g0GroupsPassed = $g0Passes
        buildExit = 0; testExit = 0; fileComparisons = @($fcResults)
        packageReferences = 0; packageSources = 0; packageCacheEntries = 0
        unchangedOriginalFiles = $unchanged; externalLiveStateDrift = @($externalDrift)
        sourceAndDocumentsEdited = 0; sessionServerStarted = $false; phase2Passed = $true; phase3Started = $false
        reproduction = 'pwsh -NoProfile -ExecutionPolicy Bypass -File .\tools\verify_g2.ps1 -RegenerateGolden'
    }
    $result | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $evidenceRoot 'result.json') -Encoding utf8
    Write-Host "G2=PASS groups=$g2Passes/11; G1=$g1Passes/15; G0=$g0Passes/4; business=333/333 cases,668/668 steps; fc/b=3/3; original_files_unchanged=$unchanged"
}
catch {
    [ordered]@{ status = 'FAIL'; gate = 'G2'; error = $_.Exception.Message } | ConvertTo-Json |
        Set-Content -LiteralPath (Join-Path $evidenceRoot 'result.json') -Encoding utf8
    Write-Error $_
    exit 1
}
finally { Pop-Location }
