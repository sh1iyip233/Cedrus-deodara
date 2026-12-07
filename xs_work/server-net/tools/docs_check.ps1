#Requires -Version 7.0
<#
    G6 硬闸门：扫描全部 md / bat / sh / ps1，命中旧运行时标记即非 0 退出。

    两种作用域：
      LegacyRuntime  —— python.exe / srvNN.py / cli_test.py / .venv（任务书 G6 的定义）
      Terminology    —— 私有服务端（迁移计划 §7-F、任务书 G6.5 的定义；模式按码位构造）
      All            —— 两者

    例外登记表（默认 tools/docs_exceptions.json）只放行「路径 + 行号 + 该行 UTF-8 的
    SHA-256」完全一致的命中。因此：
      * 同一文件新增一行旧标记      -> 未登记命中 -> FAIL
      * 修改了已登记行的内容         -> 登记项失效 -> FAIL（必须重判该行）
      * 删掉已登记行                 -> 登记项失效 -> FAIL（必须清理登记表）
      * archive/ backup/ evidence/   -> 直接排除（任务书允许）

    例外登记不是"整文件白名单"：任何一行都要单独登记、单独复核。
#>
param(
    [string]$Root = ([IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))),
    [ValidateSet('LegacyRuntime', 'Terminology', 'All')][string]$Scope = 'LegacyRuntime',
    [string]$Registry = (Join-Path $PSScriptRoot 'docs_exceptions.json'),
    [string]$Report,
    [switch]$SelfTest
)

$ErrorActionPreference = 'Stop'

$ExcludedPathPattern = '(^|/)(archive|backup|evidence|[.]venv|node_modules|bin|obj)/'
$ScopePatterns = [ordered]@{
    LegacyRuntime = '(?i)' + (@('python[.]exe', 'srv[0-9]+[.]py', 'cli_test[.]py', '[.]venv') -join '|')
    Terminology   = ([string][char]0x79C1 + [char]0x670D)
}

function Get-LineDigest([string]$Text) {
    $normalized = $Text.TrimEnd("`r")
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($normalized))).ToLowerInvariant()
}

function Get-RelativePath([string]$Base, [string]$Full) {
    return [IO.Path]::GetRelativePath($Base, $Full).Replace('\', '/')
}

function Get-ScopeList([string]$Value) {
    if ($Value -eq 'All') { return @('LegacyRuntime', 'Terminology') }
    return @($Value)
}

function Read-Registry([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) {
        return [pscustomobject]@{ Entries = @(); Loaded = $false; Path = $Path }
    }
    $data = Get-Content -LiteralPath $Path -Raw -Encoding UTF8 | ConvertFrom-Json
    $entries = @()
    foreach ($entry in @($data.entries)) {
        $entries += [pscustomobject]@{
            Path = ([string]$entry.path).Replace('\', '/')
            Line = [int]$entry.line
            Sha256 = ([string]$entry.sha256).ToLowerInvariant()
            Scope = [string]$entry.scope
            Category = [string]$entry.category
            Reason = [string]$entry.reason
        }
    }
    return [pscustomobject]@{ Entries = $entries; Loaded = $true; Path = $Path; Policy = [string]$data.policy }
}

function Invoke-DocsScan {
    param([string]$RootPath, [string]$ScanScope, [string]$RegistryPath)

    $rootPath = [IO.Path]::GetFullPath($RootPath)
    $registry = Read-Registry $RegistryPath
    $lookup = @{}
    foreach ($entry in $registry.Entries) { $lookup["$($entry.Path)|$($entry.Line)|$($entry.Sha256)"] = $entry }

    $files = @(Get-ChildItem -LiteralPath $rootPath -Recurse -File -ErrorAction SilentlyContinue | Where-Object {
            $_.Extension -in @('.md', '.bat', '.sh', '.ps1') -and
            (Get-RelativePath $rootPath $_.FullName) -notmatch $ExcludedPathPattern
        })

    $findings = [Collections.Generic.List[object]]::new()
    $used = [Collections.Generic.HashSet[string]]::new()
    foreach ($name in (Get-ScopeList $ScanScope)) {
        $pattern = $ScopePatterns[$name]
        foreach ($match in @($files | Select-String -Pattern $pattern -ErrorAction SilentlyContinue)) {
            $path = Get-RelativePath $rootPath $match.Path
            $key = "$path|$($match.LineNumber)|$(Get-LineDigest $match.Line)"
            $allowed = $lookup.ContainsKey($key)
            if ($allowed) { [void]$used.Add($key) }
            $findings.Add([pscustomobject]@{
                    scope      = $name
                    path       = $path
                    line       = $match.LineNumber
                    sha256     = Get-LineDigest $match.Line
                    status     = $(if ($allowed) { 'ALLOWED' } else { 'DENIED' })
                    category   = $(if ($allowed) { $lookup[$key].Category } else { '' })
                    reason     = $(if ($allowed) { $lookup[$key].Reason } else { '' })
                    text       = $match.Line.Trim()
                })
        }
    }

    # Staleness is scoped: an entry registered under LegacyRuntime is neither used nor judged by a Terminology run.
    $scopes = Get-ScopeList $ScanScope
    $stale = [Collections.Generic.List[object]]::new()
    $judged = 0
    foreach ($entry in $registry.Entries) {
        if ($scopes -notcontains $entry.Scope) { continue }
        $judged++
        if (-not $used.Contains("$($entry.Path)|$($entry.Line)|$($entry.Sha256)")) {
            $stale.Add($entry)
        }
    }

    $denied = @($findings | Where-Object { $_.status -eq 'DENIED' })
    return [pscustomobject]@{
        Root       = $rootPath
        Scope      = $ScanScope
        Registry   = $registry
        Files      = $files.Count
        Findings   = $findings
        Allowed    = @($findings | Where-Object { $_.status -eq 'ALLOWED' }).Count
        Denied     = $denied
        Judged     = $judged
        Stale      = $stale
        Pass       = ($denied.Count -eq 0 -and $stale.Count -eq 0)
    }
}

function Format-Scan([object]$Result) {
    foreach ($finding in $Result.Findings) {
        Write-Host ('[{0}] {1}:{2}: {3} | {4}' -f $finding.status, $finding.path, $finding.line, $finding.scope, $finding.text)
        if ($finding.status -eq 'ALLOWED') { Write-Host ('          reason: {0} — {1}' -f $finding.category, $finding.reason) }
    }
    foreach ($entry in $Result.Stale) {
        Write-Host ('[STALE] {0}:{1}: 登记项不再匹配（该行被改写或已删除），必须重新裁定 | {2}' -f $entry.Path, $entry.Line, $entry.Category)
    }
    Write-Host ('DOCS_CHECK={0} scope={1} files={2} allowed={3} denied={4} stale={5} registry={6}' -f `
        $(if ($Result.Pass) { 'PASS' } else { 'FAIL' }), $Result.Scope, $Result.Files, $Result.Allowed, $Result.Denied.Count, $Result.Stale.Count, $Result.Registry.Path)
    if ($Result.Registry.Loaded) { Write-Host ('REGISTRY_POLICY={0}' -f $Result.Registry.Policy) }
}

if ($SelfTest) {
    $fixtureRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../evidence/g6/scanner-selftest'))
    if (Test-Path -LiteralPath $fixtureRoot) { Remove-Item -LiteralPath $fixtureRoot -Recurse -Force }
    New-Item -ItemType Directory -Path $fixtureRoot -Force | Out-Null
    $checks = [Collections.Generic.List[object]]::new()

    function Add-Check([string]$Name, [bool]$Ok, [string]$Detail) {
        $checks.Add([pscustomobject]@{ name = $Name; status = $(if ($Ok) { 'PASS' } else { 'FAIL' }); detail = $Detail })
        Write-Host ('SELFTEST {0} {1} — {2}' -f $(if ($Ok) { 'PASS' } else { 'FAIL' }), $Name, $Detail)
    }

    $entry = Join-Path $fixtureRoot 'entry.md'
    $clean = '.\dist\NldServer.exe --hold 60'
    $dirty = 'python srv26.py --hold 60'
    $emptyRegistry = Join-Path $fixtureRoot 'registry-empty.json'
    '{"version":1,"policy":"selftest","entries":[]}' | Set-Content -LiteralPath $emptyRegistry -Encoding utf8

    # 1) 干净文本 + 空登记表 -> PASS
    $clean | Set-Content -LiteralPath $entry -Encoding utf8
    $r = Invoke-DocsScan $fixtureRoot 'LegacyRuntime' $emptyRegistry
    Add-Check 'clean-text-passes' $r.Pass ("denied={0} stale={1}" -f $r.Denied.Count, $r.Stale.Count)

    # 2) 旧运行时命令 + 空登记表 -> FAIL（证明闸门确实咬合）
    $dirty | Set-Content -LiteralPath $entry -Encoding utf8
    $r = Invoke-DocsScan $fixtureRoot 'LegacyRuntime' $emptyRegistry
    Add-Check 'old-runtime-command-fails' (-not $r.Pass -and $r.Denied.Count -eq 1) ("denied={0}" -f $r.Denied.Count)

    # 3) 同一行登记后 -> PASS（证明登记表按行精确放行）
    $registered = [ordered]@{ version = 1; policy = 'selftest'; entries = @([ordered]@{ path = 'entry.md'; line = 1; sha256 = (Get-LineDigest $dirty); scope = 'LegacyRuntime'; category = 'selftest'; reason = 'fixture' }) }
    $registered | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $fixtureRoot 'registry-line.json') -Encoding utf8
    $r = Invoke-DocsScan $fixtureRoot 'LegacyRuntime' (Join-Path $fixtureRoot 'registry-line.json')
    Add-Check 'registered-line-passes' $r.Pass ("allowed={0} denied={1}" -f $r.Allowed, $r.Denied.Count)

    # 4) 已登记行被改写 -> FAIL（登记项失效必须暴露，不能静默放行别的内容）
    'python srv27.py --hold 60' | Set-Content -LiteralPath $entry -Encoding utf8
    $r = Invoke-DocsScan $fixtureRoot 'LegacyRuntime' (Join-Path $fixtureRoot 'registry-line.json')
    Add-Check 'stale-registry-fails' (-not $r.Pass -and $r.Stale.Count -eq 1 -and $r.Denied.Count -eq 1) ("stale={0} denied={1}" -f $r.Stale.Count, $r.Denied.Count)

    # 5) 已登记行被删除 -> FAIL（登记表必须跟着收敛）
    '.\dist\NldServer.exe --hold 60' | Set-Content -LiteralPath $entry -Encoding utf8
    $r = Invoke-DocsScan $fixtureRoot 'LegacyRuntime' (Join-Path $fixtureRoot 'registry-line.json')
    Add-Check 'orphan-registry-fails' (-not $r.Pass -and $r.Stale.Count -eq 1 -and $r.Denied.Count -eq 0) ("stale={0} denied={1}" -f $r.Stale.Count, $r.Denied.Count)

    $failed = @($checks | Where-Object { $_.status -eq 'FAIL' })
    if ($Report) {
        [ordered]@{ scope = 'selftest'; fixtureRoot = $fixtureRoot; checks = @($checks); status = $(if ($failed.Count) { 'FAIL' } else { 'PASS' }) } |
            ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $Report -Encoding utf8
    }
    Write-Host ('DOCS_CHECK_SELFTEST={0} checks={1}/{1}' -f $(if ($failed.Count) { 'FAIL' } else { 'PASS' }), $checks.Count)
    if ($failed.Count) { exit 1 }
    exit 0
}

$result = Invoke-DocsScan $Root $Scope $Registry
Format-Scan $result
if ($Report) {
    $payload = [ordered]@{
        scope       = $result.Scope
        root        = $result.Root
        files       = $result.Files
        allowed     = $result.Allowed
        denied      = $result.Denied.Count
        stale       = $result.Stale.Count
        status      = $(if ($result.Pass) { 'PASS' } else { 'FAIL' })
        registry    = $result.Registry.Path
        findings    = @($result.Findings)
        staleEntries = @($result.Stale)
    }
    $payload | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $Report -Encoding utf8
}
if (-not $result.Pass) { exit 1 }
exit 0
