#Requires -Version 7.0
[CmdletBinding()]
param([string]$RepositoryRoot = (Join-Path $PSScriptRoot '../..'))
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Verify the positive route and inject faults exclusively into a private fixture.
$root = (Resolve-Path -LiteralPath $RepositoryRoot).Path
$entry = "$root/scripts/verify-structure.ps1"
& $entry -RepositoryRoot $root
. $entry
$work = [IO.Directory]::CreateTempSubdirectory('structure-').FullName

# A different exception is an infrastructure failure, never evidence for the requested rejection.
function Reject([string]$Id,[scriptblock]$Action,[string]$Reason) {
    try { & $Action | Out-Null }
    catch {
        if ($_.Exception.Message -notmatch $Reason) { throw }
        Write-Output "verified $Id"
        return
    }
    throw "Accepted $Id"
}

try {
    foreach ($folder in 'scripts','eng','src','.github/workflows') {
        [void][IO.Directory]::CreateDirectory("$work/$folder")
    }
    foreach ($file in 'global.json','Directory.Packages.props','eng/SupplyChain.props','eng/Version.props','SharpAccess.sln') {
        [IO.File]::Copy("$root/$file","$work/$file")
    }
    $project = 'src/one.csproj'
    $files = @($project,'Directory.Packages.props')
    '<Project><ItemGroup><PackageReference Include="Npgsql" /></ItemGroup></Project>' | Set-Content "$work/$project"
    Assert-BuildOwners $work $files
    Reject 'root' { Resolve-RepositoryRoot "$root/tests" } 'Git repository root'
    Reject 'path' { Assert-File $work '../test' } 'Unsafe path'
    $null = & git -C $work init -q
    if ($LASTEXITCODE) { throw 'Fixture Git initialization failed.' }
    if ($IsLinux) {
        'collision' | Set-Content "$work/Global.json"
        Reject 'collision' { Get-ActiveRepositoryFiles $work } 'Ambiguous'
        [IO.File]::Delete("$work/Global.json")
    }
    Reject 'case' { Assert-File $work 'Global.json' } 'mis-cased'
    $kind = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
    $null = New-Item -ItemType $kind -Path "$work/link" -Target "$work/src"
    Reject 'link' { Assert-File $work 'link/one.csproj' } 'linked'
    Reject 'shell' { Assert-NoForbiddenTopology @('scripts/demo.sh') } 'Forbidden'
    Reject 'lock' { Assert-LockFileOwnership @($project,'src/Packages.lock.json') } 'missing'
    Reject 'shared' { Assert-LockFileOwnership @($project,'src/two.csproj','src/packages.lock.json') } 'share'
    # Use the same Git inventory as the structure gate. Never silently drop tracked governance.
    $active = @(Get-ActiveRepositoryFiles $root)
    if ($active -cmatch '^SharpAccess-governance/') { throw 'Governance must be ignored and untracked.' }
    $projectNames = @($active -match '\.csproj$')
    Assert-SolutionAgreement $root $projectNames
    $projectNames[0] = $projectNames[0].ToUpperInvariant()
    Reject 'solution' { Assert-SolutionAgreement $work $projectNames } 'disagree'
    Reject 'environment' { Assert-NoSecrets $work @('.env') } 'environment'
    ('gh' + 'p_' + ('x' * 36)) | Set-Content "$work/token.txt"
    Reject 'secret' { Assert-NoSecrets $work @('token.txt') } 'credential'
    $scriptFile = 'scripts/sample.ps1'
    'Set-StrictMode -Version Latest' | Set-Content "$work/$scriptFile"
    Reject 'header' { Assert-PowerShellPolicy $work @($scriptFile) } 'require PowerShell'
    '#Requires -Version 7.0','# Set-StrictMode -Version Latest' | Set-Content "$work/$scriptFile"
    Reject 'strict' { Assert-PowerShellPolicy $work @($scriptFile) } 'strict mode'
    'runs-on: ubuntu-latest' | Set-Content "$work/.github/workflows/sample.yml"
    Reject 'workflow' { Assert-WindowsWorkflows $work @('.github/workflows/sample.yml') } 'workflow policy'
    '<Project><ItemGroup><PackageReference Include="Npgsql" Version="1.0.0" /></ItemGroup></Project>' | Set-Content "$work/$project"
    Reject 'override' { Assert-BuildOwners $work $files } 'overrides'
    '<Project />' | Set-Content "$work/$project"
    foreach ($fault in @(
        @('identity','eng/SupplyChain.props','JonatanCordoba','other','identity'),
        @('sdk','eng/SupplyChain.props','AcceptedDotNetSdkVersion>10','AcceptedDotNetSdkVersion>11','SDK pin'),
        @('version','eng/Version.props','$(SharpAccessVersion)','other','version owner'),
        @('central','Directory.Packages.props','>true<','>false<','central package owner')
    )) {
        $file = "$work/$($fault[1])"
        $original = [IO.File]::ReadAllText($file)
        [IO.File]::WriteAllText($file,$original.Replace($fault[2],$fault[3]))
        Reject $fault[0] { Assert-BuildOwners $work $files } $fault[4]
        [IO.File]::WriteAllText($file,$original)
    }
    'uses: actions/checkout@main' | Set-Content "$work/.github/workflows/sample.yml"
    Reject 'action' { & "$root/scripts/verify-action-pins.ps1" -RepositoryRoot $work } 'differs'
    '<Project><PropertyGroup><SharpAccessCoreStatus>Unknown</SharpAccessCoreStatus></PropertyGroup></Project>' | Set-Content "$work/eng/ProviderStatus.props"
    Reject 'provider' { Assert-ProviderCatalog $work } 'Provider status'
}
finally { [IO.Directory]::Delete($work,$true) }
