#Requires -Version 7.0
[CmdletBinding()]
param([string]$RepositoryRoot)
Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# Reject ambiguous roots before reading repository-controlled files through a link.
function Resolve-RepositoryRoot([string]$Candidate) {
    if (!$Candidate) { $Candidate = Join-Path $PSScriptRoot '..' }
    $root = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($Candidate,$PWD.Path))
    for ($dir = [IO.DirectoryInfo]::new($root); $null -ne $dir; $dir = $dir.Parent) {
        if (!$dir.Exists -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Invalid repository path.' }
    }
    $top = & git -C $root rev-parse --show-toplevel
    if ($LASTEXITCODE -ne 0 -or [IO.Path]::GetFullPath($top) -cne $root) { throw 'Expected the Git repository root.' }
    return $root
}

# Check every component with exact case, including on case-insensitive filesystems.
function Assert-File([string]$Root, [string]$RelativePath) {
    if ($RelativePath -match '[\\:"\x00-\x1f*?<>|]' -or [IO.Path]::IsPathRooted($RelativePath)) { throw 'Unsafe relative path.' }
    $cursor = $Root
    foreach ($part in $RelativePath.Split('/')) {
        if (!$part -or $part -match '[. ]$') { throw 'Unsafe path component.' }
        $item = [IO.DirectoryInfo]::new($cursor).GetFileSystemInfos($part)
        if ($item.Count -ne 1 -or $item[0].Name -cne $part -or ($item[0].Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Missing, linked or mis-cased input: $RelativePath"
        }
        $cursor = $item[0].FullName
    }
    if (![IO.File]::Exists($cursor)) { throw "Expected file: $RelativePath" }
}

# Git quotes embedded line breaks and backslashes. Reject those entries and case collisions before any scan.
function Get-ActiveRepositoryFiles([string]$Root) {
    $files = @(& git -C $Root -c core.quotepath=false ls-files --cached --others --exclude-standard)
    if ($LASTEXITCODE -ne 0 -or !$files.Count) { throw 'Cannot enumerate repository.' }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $files) {
        if (!$seen.Add($file)) { throw "Ambiguous file name: $file" }
        Assert-File $Root $file
    }
    return $files
}

# Check the central version owners, actual CLI, package metadata and project overrides together.
function Assert-BuildOwners([string]$Root,[string[]]$Files) {
    $sdk = (Get-Content "$Root/global.json" -Raw | ConvertFrom-Json).sdk
    [xml]$supply = Get-Content "$Root/eng/SupplyChain.props" -Raw
    $policy = $supply.Project.PropertyGroup
    if ($policy.CanonicalRepositoryUrl -cne 'https://github.com/JonatanCordoba/SharpAccess' -or
        $policy.DevelopmentRepositoryUrl -cne $policy.CanonicalRepositoryUrl) { throw 'Incorrect repository identity.' }
    Push-Location -LiteralPath $Root
    try {
        $actual = & dotnet --version
        if ($LASTEXITCODE -ne 0 -or $sdk.version -cnotmatch '^10\.0\.\d{3}$' -or $actual -cne $sdk.version -or
            $sdk.version -cne $policy.AcceptedDotNetSdkVersion -or $sdk.rollForward -cne 'disable' -or
            $sdk.rollForward -cne $policy.AcceptedDotNetSdkRollForward -or $sdk.allowPrerelease -isnot [bool] -or
            $sdk.allowPrerelease) { throw 'SDK pin mismatch.' }
    } finally { Pop-Location }
    [xml]$version = Get-Content "$Root/eng/Version.props" -Raw
    if ($version.Project.PropertyGroup.Version -cne '$(SharpAccessVersion)' -or
        $version.Project.PropertyGroup.SharpAccessVersion -cnotmatch '^\d+\.\d+\.\d+(-[0-9a-z.-]+)?$') { throw 'Invalid version owner.' }
    [xml]$central = Get-Content "$Root/Directory.Packages.props" -Raw
    if ($central.Project.PropertyGroup.ManagePackageVersionsCentrally -cne 'true' -or
        @($Files -match '(?i)(^|/)Directory\.Packages\.props$').Count -ne 1) { throw 'Expected a single central package owner.' }
    $owners = @{}
    foreach ($pin in $central.SelectNodes('//PackageVersion')) {
        if ($owners.ContainsKey($pin.Include) -or $pin.Version -cnotmatch '^\d+\.\d+\.\d+(\.\d+)?$') { throw 'Invalid central version.' }
        $owners[$pin.Include] = $pin.Version
    }
    foreach ($file in $Files -match '\.csproj$') {
        [xml]$project = Get-Content -LiteralPath (Join-Path $Root $file) -Raw
        if ($project.SelectSingleNode('//PackageVersion|//ManagePackageVersionsCentrally|//PackageReference/@Version|//PackageReference/@VersionOverride|//PackageReference/Version|//PackageReference/VersionOverride')) {
            throw "Project overrides central ownership: $file"
        }
        foreach ($ref in $project.SelectNodes('//PackageReference[@Include]')) {
            if (!$owners.ContainsKey($ref.Include)) { throw "Missing central dependency: $file" }
        }
    }
}

# Match the high-confidence credential families in the tracked secret workflow without echoing values.
function Assert-NoSecrets([string]$Root,[string[]]$Files) {
    $pattern = '-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----|\bgh[pousr]_[A-Za-z0-9]{36,}\b|\bgithub_pat_[A-Za-z0-9_]{50,}\b|\bAKIA[0-9A-Z]{16}\b|\bxox[baprs]-[A-Za-z0-9-]{20,}\b'
    foreach ($file in $Files) {
        if ($file -match '(^|/)\.env($|\.)' -and $file -notmatch '\.example$') { throw "Forbidden environment file: $file" }
        if ($file -match '(^|/)packages\.lock\.json$|\.(db|png|jpg|jpeg|gif|ico|zip|nupkg|snupkg)$') { continue }
        if ([IO.File]::ReadAllText((Join-Path $Root $file)) -match $pattern) { throw "Potential credential in $file" }
    }
}

# Reject retired providers, unsupported automation and stray root outputs.
function Assert-NoForbiddenTopology([string[]]$Files) {
    $forbidden = @($Files | Where-Object {
        $_ -match "(?i)\.sh$" -or
        $_ -match "(?i)^eng/containers/" -or
        $_ -match "(?i)(?:^|/)Dockerfile(?:\.|$)" -or
        $_ -match "(?i)(?:^|/)(?:docker-)?compose(?:\.[^.]+)?\.ya?ml$" -or
        $_ -match "(?i)^providers/SharpAccess\.(?:SqlServer|MySql)/" -or
        $_ -match "(?i)^eng/public-api/SharpAccess\.(?:SqlServer|MySql)\.txt$" -or
        $_ -match "(?i)^scripts/(?:sqlserver|mysql|live-test)" -or
        $_ -match "(?i)^docs/(?:SQLSERVER|MYSQL|LOCAL-LIVE-TESTING)" -or
        $_ -match "(?i)^tests/.+(?:SqlServer|MySql|LocalLiveEnvironment).+\.cs$" -or
        $_ -match "(?i)\.py$" -or
        ($_ -notmatch "/" -and $_ -match "(?i)\.(?:patch|log|binlog|tmp|bak|orig|rej)$")
    })
    if ($forbidden.Count -ne 0) { throw "Forbidden repository artifacts were found: $($forbidden -join ', ')" }
}
# Require the PowerShell 7 header and an executable strict-mode statement.
function Assert-PowerShellPolicy([string]$Root, [string[]]$Files) {
    $scripts = @($Files | Where-Object { $_ -match "(?i)^scripts/.+\.ps1$" })
    foreach ($script in $scripts) {
        $content = Get-Content -LiteralPath (Join-Path $Root $script) -Raw
        $firstLine = Get-Content -LiteralPath (Join-Path $Root $script) -TotalCount 1
        if ($firstLine -cne "#Requires -Version 7.0") { throw "$script must require PowerShell 7." }
        if ($content -notmatch '(?m)^Set-StrictMode -Version Latest\s*$') { throw "$script must enable strict mode." }
    }
}
# Retain the approved hosted runner policy even on a local Ubuntu host.
function Assert-WindowsWorkflows([string]$Root, [string[]]$Files) {
    foreach ($workflow in @($Files | Where-Object { $_ -match "(?i)^\.github/workflows/.+\.ya?ml$" })) {
        $content = Get-Content -LiteralPath (Join-Path $Root $workflow) -Raw
        if ($content -match "(?i)ubuntu-latest|macos-latest|shell:\s*bash|\bbash\s+\.??/?scripts/|\bdocker\b|(?m)^\s*services:\s*$") {
            throw "$workflow violates the Windows-only, container-free workflow policy."
        }
        if ($content -match "(?m)^\s*runs-on:\s*" -and $content -notmatch "(?m)^\s*runs-on:\s*windows-latest\s*$") {
            throw "$workflow must use windows-latest."
        }
    }
}
# Require exactly one correctly named lock for every project directory.
function Assert-LockFileOwnership([string[]]$Files) {
    $projects = @($Files | Where-Object { $_ -match "(?i)\.csproj$" })
    $locks = @($Files | Where-Object { $_ -match "(?i)(?:^|/)packages\.lock\.json$" })
    $projectDirectories = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($project in $projects) {
        $directory = [IO.Path]::GetDirectoryName($project).Replace("\", "/")
        if (!$projectDirectories.Add($directory)) { throw "Multiple projects share a lock: $directory" }
        if ($locks -cnotcontains "$directory/packages.lock.json") { throw "Active project is missing packages.lock.json: $project" }
    }
    foreach ($lock in $locks) {
        $directory = [IO.Path]::GetDirectoryName($lock).Replace("\", "/")
        if (-not $projectDirectories.Contains($directory)) { throw "Lock file is not beneath an active project: $lock" }
    }
}
# Compare project membership with exact case across operating systems.
function Assert-SolutionAgreement([string]$Root, [string[]]$Files) {
    $solution = Get-Content -LiteralPath (Join-Path $Root "SharpAccess.sln") -Raw
    $solutionProjects = @([regex]::Matches($solution, '"([^"\r\n]+\.csproj)"') | ForEach-Object { $_.Groups[1].Value.Replace("\", "/") } | Sort-Object -Unique)
    $activeProjects = @($Files | Where-Object { $_ -match "(?i)\.csproj$" } | Sort-Object -Unique)
    $differences = @(Compare-Object -ReferenceObject $activeProjects -DifferenceObject $solutionProjects -CaseSensitive)
    if ($differences.Count -ne 0) { throw "SharpAccess.sln and the active project tree disagree: $($differences | Out-String)" }
}
# Keep the supported provider metadata and directories in agreement.
function Assert-ProviderCatalog([string]$Root) {
    [xml]$status = Get-Content -LiteralPath (Join-Path $Root "eng/ProviderStatus.props") -Raw
    $expected = @{
        SharpAccessCoreStatus = "Supported"
        SharpAccessSqliteStatus = "Supported"
        SharpAccessPostgresStatus = "Supported"
    }
    foreach ($name in $expected.Keys) {
        $node = $status.SelectSingleNode("//PropertyGroup/$name")
        if ($null -eq $node -or $node.InnerText.Trim() -cne $expected[$name]) { throw "Provider status $name is missing or inaccurate." }
    }
    foreach ($retired in "SharpAccessSqlServerStatus", "SharpAccessMySqlStatus") {
        if ($null -ne $status.SelectSingleNode("//PropertyGroup/$retired")) { throw "$retired must not exist in the active provider catalog." }
    }
    $providerProjects = @(Get-ChildItem -LiteralPath (Join-Path $Root "providers") -Directory -Filter "SharpAccess.*" | Select-Object -ExpandProperty Name | Sort-Object)
    if (($providerProjects -join "|") -cne "SharpAccess.Postgres|SharpAccess.Sqlite") { throw "Active provider projects must be exactly SharpAccess.Sqlite and SharpAccess.Postgres." }
}
# Reject production references to retired provider APIs.
function Assert-NoRetiredPublicSurface([string]$Root, [string[]]$Files) {
    $candidateFiles = @($Files | Where-Object {
        $_ -match "(?i)^(?:src|providers|samples|tools|scripts)/.*\.(?:cs|csproj|ps1)$" -and
        $_ -cne "scripts/verify-structure.ps1"
    })
    $violations = @($candidateFiles | Where-Object {
        $content = Get-Content -LiteralPath (Join-Path $Root $_) -Raw
        $content -match "AddSqlServerAccess|AddMySqlAccess|SharpAccess\.SqlServer|SharpAccess\.MySql"
    })
    if ($violations.Count -ne 0) { throw "Retired provider surface remains active: $($violations -join ', ')" }
}
# Keep package evidence generation in the appropriate release branch.
function Assert-SbomOrchestration([string]$Root) {
    $localCi = Get-Content -LiteralPath (Join-Path $Root "scripts/local-ci.ps1") -Raw
    $releaseDryRun = Get-Content -LiteralPath (Join-Path $Root "scripts/release-dry-run.ps1") -Raw

    if ($localCi -notmatch '\[switch\]\$SkipSbom') {
        throw "local-ci.ps1 must expose -SkipSbom for release orchestration."
    }
    if ($localCi -notmatch '\[switch\]\$RequirePostgres') {
        throw "local-ci.ps1 must expose -RequirePostgres for supported PostgreSQL release orchestration."
    }
    if ($localCi -notmatch '(?s)if \(-not \$SkipSbom\)\s*\{\s*Invoke-LocalCiStage "Package inventory and SBOM"') {
        throw "local-ci.ps1 must keep standalone SBOM generation behind -SkipSbom."
    }
    if ($releaseDryRun -notmatch '(?m)scripts/local-ci\.ps1"\) -RepositoryRoot \$root -RepositoryUrl \$RepositoryUrl -SkipSbom -RequirePostgres\s*$') {
        throw "release-dry-run.ps1 must invoke local-ci.ps1 with -SkipSbom -RequirePostgres."
    }
    if ($releaseDryRun -notmatch '-RequiredPackageArchive \$supportedPackageIds') {
        throw "release-dry-run.ps1 must require every supported prerelease package archive."
    }
    $formalSbomCalls = [regex]::Matches($releaseDryRun, 'scripts/sbom\.ps1').Count
    if ($formalSbomCalls -ne 2) {
        throw "release-dry-run.ps1 must retain exactly the prerelease and stable formal SBOM branches."
    }
}
# Preserve historical platform documentation and deferred provider boundaries.
function Assert-RoadmapAwareness([string]$Root) {
    $roadmap = Get-Content -LiteralPath (Join-Path $Root "docs/ROADMAP.md") -Raw
    foreach ($provider in "SQL Server", "MySQL") {
        if ($roadmap -notmatch [regex]::Escape($provider) -or $roadmap -notmatch "(?i)roadmap") { throw "$provider must remain documented as future roadmap work." }
    }
    if ($roadmap -notmatch "(?i)Windows-only" -or $roadmap -notmatch "(?i)PowerShell 7") { throw "The roadmap must record the Windows-only PowerShell policy." }
}

if ($MyInvocation.InvocationName -eq '.') { return }
& (Join-Path $PSScriptRoot 'engineering-platform.ps1')
$root = Resolve-RepositoryRoot $RepositoryRoot
$files = @(Get-ActiveRepositoryFiles $root)
Assert-NoForbiddenTopology $files
Assert-NoSecrets $root $files
Assert-BuildOwners $root $files
& (Join-Path $PSScriptRoot 'verify-action-pins.ps1') -RepositoryRoot $root
Assert-PowerShellPolicy $root $files
Assert-WindowsWorkflows $root $files
Assert-LockFileOwnership $files
Assert-SolutionAgreement $root $files
Assert-ProviderCatalog $root
Assert-NoRetiredPublicSurface $root $files
Assert-SbomOrchestration $root
Assert-RoadmapAwareness $root
$requiredFiles = @(
    ".editorconfig", ".gitignore", ".config/dotnet-tools.json", "SharpAccess.sln",
    "Directory.Build.props", "Directory.Packages.props", "eng/ProviderStatus.props",
    "eng/CoveragePolicy.props", "eng/ProviderCoverage.props", "eng/ComplexityPolicy.props", "eng/QualityReportPolicy.props",
    "eng/ComplexityBaseline.json", "eng/PerformanceBaseline.json", "PROJECT_MANIFEST.md",
    "README.md", "SECURITY.md", "docs/README.md", "docs/ROADMAP.md", "docs/PROVIDER-STATUS.md",
    "docs/PROVIDER-CONTRACT-TESTING.md", "docs/RELEASE-CHECKLIST.md",
    "docs/RELEASE-CANDIDATE.md", "docs/RELEASE-REPOSITORY-BOOTSTRAP.md", "docs/QUALITY-REPORT.md",
    "scripts/verify-local.ps1", "scripts/verify-structure.ps1", "scripts/setup-test.ps1", "scripts/quality-report.ps1",
    "scripts/local-ci.ps1", "scripts/provider-contracts.ps1", "scripts/provider-coverage.ps1",
    "scripts/postgres-recovery-drill.ps1", "scripts/postgres-promotion.ps1",
    "scripts/release-candidate.ps1", "docs/POSTGRES-PROMOTION.md",
    "docs/adr/0021-postgresql-support-promotion.md",
    "scripts/export-dry-run.ps1", "scripts/pack.ps1", "scripts/package-smoke.ps1",
    "scripts/sbom.ps1", ".github/workflows/ci.yml", ".github/workflows/provider-contracts.yml",
    ".github/workflows/release-candidate.yml", ".github/required-checks.json")
foreach ($file in $requiredFiles) { Assert-File $root $file }
foreach ($provider in "SharpAccess.Sqlite", "SharpAccess.Postgres") {
    $rootSources = @(Get-ChildItem -LiteralPath (Join-Path $root "providers/$provider") -Filter "*.cs" -File)
    if ($rootSources.Count -ne 0) { throw "$provider source files must use responsibility-bearing directories." }
}
Write-Host "Repository structure passed: native PowerShell checks and Windows workflow policy with supported Core, SQLite, and PostgreSQL packages."
