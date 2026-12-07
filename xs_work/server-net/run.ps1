$ErrorActionPreference = 'Stop'
$serverExe = Join-Path $PSScriptRoot 'dist/NldServer.exe'
if (-not (Test-Path -LiteralPath $serverExe)) {
    throw 'Run .\build.ps1 from server-net first to produce dist/NldServer.exe.'
}
Push-Location $PSScriptRoot
try {
    & $serverExe @args
    $serverExitCode = $LASTEXITCODE
}
finally {
    Pop-Location
}
exit $serverExitCode
