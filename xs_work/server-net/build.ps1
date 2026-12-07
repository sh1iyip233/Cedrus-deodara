$ErrorActionPreference = 'Stop'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
Push-Location $PSScriptRoot
try {
    & dotnet publish 'src/NldServer/NldServer.csproj' -c Release -o 'dist' --configfile 'NuGet.Config' -p:NuGetAudit=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed: exit $LASTEXITCODE" }
}
finally {
    Pop-Location
}
