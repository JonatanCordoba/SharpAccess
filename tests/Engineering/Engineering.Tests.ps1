#Requires -Version 7.0
# Run in a dedicated Ubuntu pwsh process. No real credentials, databases or packages are used.
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsLinux) { throw 'These cases require native Ubuntu.' }
$scripts = [IO.Path]::GetFullPath("$PSScriptRoot/../../scripts")
$root = Split-Path $scripts
$guard = "$scripts/verify-scratch-postgres.ps1"
$fixture = [IO.Directory]::CreateTempSubdirectory('engineering-').FullName

# Match a specific gate so earlier setup errors cannot masquerade as rejections.
function Reject([string]$Expected, [scriptblock]$Action) {
    try { & $Action }
    catch {
        if (!$_.Exception.Message.Contains($Expected)) { throw }
        Write-Host "Rejected $Expected"
        return
    }
    throw "Missing rejection for $Expected"
}

# Supply one synthetic loopback identity without launching any network client.
function psql {
    $global:LASTEXITCODE = 0
    '123456789123456789|sharpaccess_contract_tests_g1|g1_runner|127.0.0.1|5432'
}

# Simulate a committed but dirty checkout even when the actual test tree is clean.
function git {
    $global:LASTEXITCODE = 0
    if ($args -contains 'rev-parse') { return ('a' * 40) }
    if ($args -contains 'status') { return ' M dirty' }
    throw 'Unexpected git invocation.'
}

try {
    $env:PGHOSTADDR = $env:PGSERVICE = $null
    $env:SHARPACCESS_TEST_CLUSTER_ID = '123456789123456789'
    $env:SHARPACCESS_PROVIDER_TEST_ALLOW_RESET = 'false'
    $env:SHARPACCESS_POSTGRES_TEST_CONNECTION_STRING = $null
    $dsn = "Host=127.0.0.1;Port=5432;Database=sharpaccess_contract_tests_g1;Username=g1_runner;Password=$('a' * 64);Pooling=false;Timeout=15;Command Timeout=30;Cancellation Timeout=2000"
    Reject 'explicit reset' { & $guard $dsn }
    Reject 'explicit reset' { & "$scripts/postgres-quality-coverage.ps1" }
    Reject 'explicit reset' { & "$scripts/postgres-recovery-drill.ps1" }
    Reject 'Unexpected recovery names' { & "$scripts/postgres-recovery-drill.ps1" -SourceDatabase other }
    $env:SHARPACCESS_PROVIDER_TEST_ALLOW_RESET = 'true'
    Reject 'explicit reset' { & $guard ($dsn.Replace('127.0.0.1','192.0.2.1')) }
    Reject 'explicit reset' { & $guard ($dsn.Replace('_g1','_other')) }
    Reject 'Invalid scratch port' { & $guard ($dsn.Replace('5432','65536')) }
    & $guard $dsn
    $env:SHARPACCESS_TEST_CLUSTER_ID = '987654321123456789'
    Reject 'Wrong PostgreSQL server' { & $guard $dsn }
    Reject 'Use verify-local' { & "$scripts/local-ci.ps1" }
    Reject 'requires PostgreSQL' { & "$scripts/local-ci.ps1" -Engineering }
    Reject 'requires PostgreSQL' { & "$scripts/local-ci.ps1" -Engineering -RequirePostgres -SkipSbom }
    Reject 'requires a clean checkout' { & "$scripts/verify-local.ps1" -RepositoryRoot $root -Engineering }
    Reject 'requires a clean tracked' { & "$scripts/quality-report.ps1" -RepositoryRoot $root }
    Reject 'Stable publication' { & "$scripts/sbom.ps1" -StablePublication }

    [void][IO.Directory]::CreateDirectory("$fixture/artifacts")
    [void][IO.Directory]::CreateSymbolicLink("$fixture/artifacts/link",$fixture)
    New-Item "$fixture/SharpAccess.sln" -ItemType File | Out-Null
    $options = @{ RepositoryRoot=$fixture; RepositoryUrl='https://github.com/JonatanCordoba/SharpAccess' }
    Reject 'strict children' { & "$scripts/sbom.ps1" @options -OutputDirectory "$fixture/Artifacts/sbom" }
    Reject 'Linked SBOM' { & "$scripts/sbom.ps1" @options -OutputDirectory "$fixture/artifacts/link/out" }
}
finally { [IO.Directory]::Delete($fixture,$true) }
Write-Host 'Engineering entry point and isolation checks passed.'
