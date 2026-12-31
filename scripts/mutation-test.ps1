#Requires -Version 7.0
[CmdletBinding()]
param(
    [string]$RepositoryRoot = (Join-Path $PSScriptRoot '..'),
    [ValidateSet('PullRequest', 'Weekly', 'ProviderPromotion', 'Release')]
    [string]$Tier = 'PullRequest',
    [string]$BaseRef = 'HEAD^',
    [string]$CatalogPath,
    [ValidateSet('password-fixed-time-comparison')]
    [string]$PilotId,
    [string]$PilotOutput,
    [ValidateRange(1, 3600)][int]$TimeoutSeconds = 600,
    [Threading.CancellationToken]$CancellationToken = [Threading.CancellationToken]::None
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Native declarations only. A dedicated Unix process group or Windows job outlives its leader.
# Do not depend on Process.Kill(true) finding a child that has already been reparented.
if (!('SharpAccess.Mutation.ProcessGroup' -as [type])) {
    Add-Type -Namespace SharpAccess.Mutation -Name ProcessGroup -MemberDefinition @'
        // Signal only the session created for this command. ESRCH means it is already empty.
        [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
        public static extern int killpg(int group, int signal);

        // An unnamed job keeps command descendants reachable after their parent exits.
        [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW")]
        public static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateJob(IntPtr attributes, IntPtr name);

        // Attach the waiting launcher before it can start the requested executable.
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        public static extern bool AssignProcessToJobObject(Microsoft.Win32.SafeHandles.SafeFileHandle job, IntPtr process);

        // Terminate all members on completion, timeout, cancellation or failed drain.
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        public static extern bool TerminateJobObject(Microsoft.Win32.SafeHandles.SafeFileHandle job, uint code);
'@
}

# Terminate the inherited group even if the leader exited. Bound the fallback wait for the direct child.
function Stop-OwnedProcess($Process, $JobHandle) {
    $groupError = $null
    if ($IsLinux) {
        if ([SharpAccess.Mutation.ProcessGroup]::killpg($process.Id,9) -ne 0) {
            $errno = [Runtime.InteropServices.Marshal]::GetLastPInvokeError()
            if ($errno -ne 3) { $groupError = "Process group cleanup failed ($errno)." }
        }
    }
    elseif (![SharpAccess.Mutation.ProcessGroup]::TerminateJobObject($jobHandle,1)) {
        $groupError = 'Process job cleanup failed.'
    }
    if (!$process.WaitForExit(500)) {
        $process.Kill($true)
        if (!$process.WaitForExit(5000)) { throw 'Child process did not terminate.' }
    }
    if ($groupError) { throw $groupError }
}

# Drain both pipes concurrently. Always clean up the owned group, including on normal parent exit.
# The caller owns ordinary inherited descendants only. This is not a sandbox for detached sessions.
function Invoke-NativeProcess([string]$FileName, [string[]]$Arguments, [string]$WorkingDirectory,
    [int]$Seconds = $TimeoutSeconds, [Threading.CancellationToken]$Token = $CancellationToken) {
    $Token.ThrowIfCancellationRequested()
    $info = [Diagnostics.ProcessStartInfo]::new($FileName)
    $info.WorkingDirectory = $WorkingDirectory
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false, $true)
    $info.Environment['GIT_OPTIONAL_LOCKS'] = '0'
    $info.Environment['MSBUILDDISABLENODEREUSE'] = '1'
    $info.Environment['DOTNET_CLI_USE_MSBUILD_SERVER'] = '0'
    $jobHandle = $null
    if ($IsLinux) {
        $info.FileName = '/usr/bin/setsid'
        $info.ArgumentList.Add('--')
        $info.ArgumentList.Add($FileName)
        foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    }
    elseif ($IsWindows) {
        # Use an input gate to close the job-assignment race. No command text is interpolated.
        $info.FileName = Join-Path $PSHOME 'pwsh.exe'
        $info.RedirectStandardInput = $true
        $info.Environment['SHARPACCESS_NATIVE_REQUEST'] = ConvertTo-Json -Compress -InputObject @{
            File=$FileName; Arguments=$Arguments
        }
        $gate = @'
$ErrorActionPreference = 'Stop'
if ([Console]::ReadLine() -cne 'go') { exit 125 }
$request = $env:SHARPACCESS_NATIVE_REQUEST | ConvertFrom-Json
Remove-Item Env:SHARPACCESS_NATIVE_REQUEST
$start = [Diagnostics.ProcessStartInfo]::new($request.File)
$start.UseShellExecute = $false
foreach ($argument in $request.Arguments) { $start.ArgumentList.Add($argument) }
$child = [Diagnostics.Process]::Start($start)
while (!$child.WaitForExit(200)) { }
exit $child.ExitCode
'@
        foreach ($arg in '-NoProfile','-NonInteractive','-Command',$gate) { $info.ArgumentList.Add($arg) }
    }
    else { throw 'Unsupported mutation platform.' }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $info
    $started = $false
    $primary = $null
    try {
        if ($IsWindows) {
            $jobHandle = [SharpAccess.Mutation.ProcessGroup]::CreateJob([IntPtr]::Zero,[IntPtr]::Zero)
            if ($jobHandle.IsInvalid) { throw 'Cannot create process job.' }
        }
        $started = $process.Start()
        if (!$started) { throw "Could not start $FileName" }
        if ($IsWindows) {
            if (![SharpAccess.Mutation.ProcessGroup]::AssignProcessToJobObject($jobHandle,$process.Handle)) {
                throw 'Cannot assign process job.'
            }
            $process.StandardInput.WriteLine('go')
            $process.StandardInput.Close()
        }
        $out = $process.StandardOutput.ReadToEndAsync()
        $err = $process.StandardError.ReadToEndAsync()
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while (!$process.WaitForExit(200)) {
            $Token.ThrowIfCancellationRequested()
            if ($clock.Elapsed.TotalSeconds -ge $Seconds) { throw [TimeoutException]::new("$FileName timed out.") }
        }
        $Token.ThrowIfCancellationRequested()
        if (![Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($out, $err), 5000, $Token)) {
            throw 'Process pipes did not close.'
        }
        return [pscustomobject]@{ ExitCode = $process.ExitCode; StandardOutput = $out.Result; StandardError = $err.Result }
    }
    catch { $primary = $_.Exception; throw }
    finally {
        try {
            if ($started) { Stop-OwnedProcess $process $jobHandle }
        }
        catch {
            if (!$primary) { throw }
            $primary.Data['cleanup'] = $_.Exception.Message
            Write-Warning "Cleanup after $($primary.Message) also failed: $_" -WarningAction Continue
        }
        finally {
            $process.Dispose()
            if ($null -ne $jobHandle) { $jobHandle.Dispose() }
        }
    }
}

# Treat Git failures as evidence failures, including optional state reads.
function Invoke-Git([string]$Root, [string[]]$Arguments) {
    $result = Invoke-NativeProcess git $Arguments $Root
    if ($result.ExitCode -ne 0) { throw "Git failed: $($result.StandardError)" }
    return $result.StandardOutput.TrimEnd([char[]]"`r`n")
}

# Resolve individual components, including the ancestors of the root. Never follow a reparse point.
function Resolve-IsolatedPath([string]$Root, [string]$RelativePath) {
    if (!$RelativePath -or $RelativePath -match '[\\:\x00-\x1f*?"<>|]' -or [IO.Path]::IsPathRooted($RelativePath)) {
        throw 'Expected a portable relative path.'
    }
    $full = [IO.Path]::GetFullPath($Root)
    $current = [IO.Path]::GetPathRoot($full)
    $parts = $full.Substring($current.Length).TrimEnd([IO.Path]::DirectorySeparatorChar)
    $segments = @($parts.Split([IO.Path]::DirectorySeparatorChar, [StringSplitOptions]::RemoveEmptyEntries)) + $RelativePath.Split('/')
    foreach ($part in $segments) {
        if (!$part -or $part -match '[. ]$|^(con|prn|aux|nul|com[1-9]|lpt[1-9])(\.|$)') { throw 'Unsafe path component.' }
        $current = [IO.Path]::Combine($current, $part)
        $attributes = [IO.FileInfo]::new($current).Attributes
        if ([int]$attributes -ne -1 -and ($attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Link in path: $RelativePath"
        }
    }
    return $current
}

# Reserve an exclusive evidence directory. Only its owner can publish this run.
function New-RunDirectory([string]$Parent) {
    $path = Resolve-IsolatedPath $Parent ([guid]::NewGuid().ToString('N'))
    return (New-Item -ItemType Directory -Path $path -ErrorAction Stop).FullName
}

# Bind the primary tree, revision and raw index bytes without exporting diffs or user file contents.
function Get-RepositoryState([string]$Root) {
    $head = Invoke-Git $Root @('rev-parse','HEAD')
    $index = Invoke-Git $Root @('rev-parse','--path-format=absolute','--git-path','index')
    $indexHash = (Get-FileHash -LiteralPath $index).Hash
    $status = Invoke-Git $Root @('status','--porcelain=v1','-z','--untracked-files=all')
    $diff = Invoke-Git $Root @('diff','--no-ext-diff','--no-textconv','--binary','HEAD','--')
    $data = [Text.StringBuilder]::new("$head|$indexHash|$status|$diff")
    foreach ($path in (Invoke-Git $Root @('ls-files','-z','--others','--exclude-standard')).Split([char]0)) {
        if ($path) { [void]$data.Append((Get-FileHash -LiteralPath (Resolve-IsolatedPath $Root $path)).Hash) }
    }
    $hash = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($data.ToString()))
    return [pscustomobject]@{ Head=$head; Index=$indexHash; Dirty=[bool]$status; Fingerprint=[Convert]::ToHexString($hash).ToLowerInvariant() }
}

# Use the committed file list, never untracked files. Verify byte equality before invoking any build.
function Copy-RepositorySnapshot([string]$Root, [string]$Destination, [string]$Revision) {
    $inputs = [ordered]@{}
    $paths = Invoke-Git $Root @('ls-tree','-r','-z','--name-only',$Revision)
    foreach ($path in $paths.Split([char]0, [StringSplitOptions]::RemoveEmptyEntries)) {
        if ($path -cnotmatch '^(SharpAccess\.sln|global\.json|Directory\.(Build\.props|Build\.targets|Packages\.props)|\.editorconfig|README\.md|NuGet\.Config|(?:src|providers|tests|tools|samples|eng)/.+\.(?:cs|csproj|props|targets|json|sql|resx|editorconfig))$') { continue }
        $source = Resolve-IsolatedPath $Root $path
        $target = [IO.Path]::Combine($Destination, $path)
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        [IO.File]::Copy($source,$target,$false)
        $inputs[$path] = (Get-FileHash -LiteralPath $source).Hash
    }
    Assert-InputHashes $Destination $inputs
    return $inputs
}

# Fail before restore if a referenced project, linked source, assertion fixture or build control is absent.
# The reviewed test graph has no external test data. Revisit the allowlist when its project inputs change.
function Assert-SnapshotInputs($Inputs, $Selected) {
    $required = @('SharpAccess.sln','global.json','Directory.Build.props','Directory.Build.targets',
        'Directory.Packages.props','README.md','eng/ProviderStatus.props','eng/Version.props','eng/mutations.json',
        'src/SharpAccess.Core/SharpAccess.Core.csproj','src/SharpAccess.Core/packages.lock.json')
    foreach ($m in $Selected) {
        $folder = $m.testProject.Substring(0,$m.testProject.LastIndexOf('/'))
        $required += $m.path,$m.testProject,"$folder/packages.lock.json"
        if ($folder -ceq 'tests/SharpAccess.ProviderContractTests') {
            $required += 'providers/Shared/AuthStoreServiceRegistration.cs'
            foreach ($provider in 'Sqlite','Postgres') {
                $required += "providers/SharpAccess.$provider/SharpAccess.$provider.csproj",
                    "providers/SharpAccess.$provider/packages.lock.json"
            }
        }
        foreach ($site in $script:assertionSites[$m.invariant]) {
            $parts = $site.Split(' ')
            $source = $parts[0].Split('.')[0]
            foreach ($type in @($source) + @($parts | Select-Object -Skip 3)) {
                $matchesInProject = @($Inputs.Keys | Where-Object {
                    $_.StartsWith("$folder/",[StringComparison]::Ordinal) -and $_.EndsWith("/$type.cs",[StringComparison]::Ordinal)
                })
                if ($matchesInProject.Count -ne 1) { throw "Missing or ambiguous fixture: $type" }
            }
        }
    }
    foreach ($file in $required) {
        if (!$Inputs.Contains($file)) { throw "Missing snapshot input: $file" }
    }
}

# Detect build or fixture changes to any approved input, allowing only the active mutant's exact digest.
function Assert-InputHashes([string]$Root, $Inputs) {
    foreach ($path in $Inputs.Keys) {
        if ((Get-FileHash -LiteralPath (Resolve-IsolatedPath $Root $path)).Hash -cne $Inputs[$path]) {
            throw "Changed input: $path"
        }
    }
}

# Validate all entries before tier filtering. Keep the existing PR intersection with full-tier fallback.
function Select-Mutations($Catalog, [string]$TierName, [string[]]$Changed, [string]$Pilot, [string]$Root) {
    if ($Catalog.version -ne 2 -or $Catalog.mutations -isnot [array]) { throw 'Invalid catalog version or entries.' }
    $ids = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($m in $Catalog.mutations) {
        foreach ($field in 'id','invariant','path','testProject','oldText','newText') {
            if ($m.$field -isnot [string]) { throw 'Invalid catalog field.' }
        }
        if ($m.id -cnotmatch '\A[a-z][a-z0-9-]{0,99}\z' -or !$ids.Add($m.id) -or
            $m.invariant -cnotmatch '\A[A-Za-z][A-Za-z0-9]{0,99}\z' -or $m.critical -isnot [bool] -or
            $m.path -cnotmatch '^(src|providers)/.+\.cs$' -or $m.testProject -cnotmatch '^tests/.+\.csproj$' -or
            !$m.oldText -or !$m.newText -or $m.oldText -ceq $m.newText -or $m.tier -isnot [array] -or !$m.tier.Count) {
            throw 'Invalid or duplicate mutation entry.'
        }
        foreach ($tierValue in $m.tier) {
            if ($tierValue -cnotin 'PullRequest','Weekly','ProviderPromotion','Release') { throw 'Invalid tier.' }
        }
        foreach ($name in $m.id,$m.invariant,$m.path,$m.testProject) { [void](Resolve-IsolatedPath $Root $name) }
    }
    $result = @($Catalog.mutations | Where-Object { $_.tier -contains $TierName })
    if ($Pilot) {
        $result = @($Catalog.mutations | Where-Object id -CEQ $Pilot)
        if ($result.Count -and (!$result[0].critical -or $result[0].invariant -cne 'PasswordVerification' -or
            $result[0].path -cne 'src/SharpAccess.Core/Security/PasswordHasher.cs' -or
            $result[0].testProject -cne 'tests/SharpAccess.UnitTests/SharpAccess.UnitTests.csproj')) {
            throw 'Pilot mapping changed.'
        }
    }
    elseif ($TierName -eq 'PullRequest') {
        $subset = @($result | Where-Object { $_.path -cin $Changed })
        if ($subset.Count) { $result = $subset }
    }
    if (!$result.Count) { throw 'Empty mutation selection.' }
    return $result
}

# Require one kill for each selected ID, even if selection was reduced by a PR diff.
function Assert-CompleteSet($Selected, $Outcomes) {
    if (!$Selected.Count -or $Outcomes.Count -ne $Selected.Count -or
        @($Outcomes | Where-Object status -cne 'Killed').Count -or
        (Compare-Object $Selected $Outcomes -Property id -CaseSensitive)) {
        throw 'Incomplete or surviving required mutation set.'
    }
}

# Change exactly one ordinal anchor in valid UTF-8, retaining the BOM and the file's newline convention.
function Set-Mutation([string]$Path, $Mutation) {
    $utf8 = [Text.UTF8Encoding]::new($false,$true)
    $text = $utf8.GetString([IO.File]::ReadAllBytes($Path))
    $newline = if ($text.Contains("`r`n")) { "`r`n" } else { "`n" }
    $old = $Mutation.oldText.Replace("`r`n","`n").Replace("`n",$newline)
    $new = $Mutation.newText.Replace("`r`n","`n").Replace("`n",$newline)
    $at = $text.IndexOf($old,[StringComparison]::Ordinal)
    if ($at -lt 0 -or $at -ne $text.LastIndexOf($old,[StringComparison]::Ordinal) -or $old -ceq $new) {
        throw 'Expected one non-equivalent anchor.'
    }
    [IO.File]::WriteAllBytes($Path,$utf8.GetBytes($text.Remove($at,$old.Length).Insert($at,$new)))
}

# Accept only a complete VSTest run with unique, consistent definitions, results and counters.
function Read-TrxSummary([string]$Path, [int]$ExitCode) {
    $doc = [xml]::new()
    $doc.XmlResolver = $null
    $reader = [Xml.XmlReader]::Create($Path, [Xml.XmlReaderSettings]::new())
    try { $doc.Load($reader) } finally { $reader.Dispose() }
    $ns = [Xml.XmlNamespaceManager]::new($doc.NameTable)
    # This is an XML namespace identifier only. Match the exact VSTest schema without resolving it.
    $schema = [UriBuilder]::new([Uri]::UriSchemeHttp,'microsoft.com',-1,'/schemas/VisualStudio/TeamTest/2010')
    if ($doc.DocumentElement.NamespaceURI -cne $schema.Uri.AbsoluteUri) { throw 'Unexpected TRX namespace.' }
    $ns.AddNamespace('t',$doc.DocumentElement.NamespaceURI)
    $run = $doc.SelectSingleNode('/t:TestRun',$ns)
    foreach ($node in 'Results','TestDefinitions','TestEntries','ResultSummary','ResultSummary/t:Counters') {
        if ($run.SelectNodes("t:$node",$ns).Count -ne 1) { throw "Missing or duplicate TRX $node" }
    }
    $summary = $run.SelectSingleNode('t:ResultSummary',$ns)
    $counts = $summary.SelectSingleNode('t:Counters',$ns)
    $values = [ordered]@{}
    foreach ($field in 'Total','Executed','Passed','Failed','Error','Timeout','Aborted','NotExecuted') {
        $name = [char]::ToLowerInvariant($field[0]) + $field.Substring(1)
        $value = $counts.GetAttribute($name)
        if ($value -cnotmatch '\A(0|[1-9][0-9]*)\z') { throw "Invalid TRX counter $name" }
        $values[$field] = [int]$value
    }
    foreach ($name in 'inconclusive','passedButRunAborted','notRunnable','disconnected','warning','completed','inProgress','pending') {
        if (!$counts.HasAttribute($name)) { throw "Missing TRX counter $name" }
    }
    foreach ($attr in $counts.Attributes) {
        if ($attr.Name -cnotin 'total','executed','passed','failed' -and $attr.Value -cne '0') { throw 'Non-test outcome in TRX.' }
    }
    $results = $run.SelectNodes('t:Results/*',$ns)
    $total = $values.Total
    if (!$total -or $values.Executed -ne $total -or $values.Passed + $values.Failed -ne $total -or
        $results.Count -ne $total -or $run.SelectNodes('t:TestDefinitions/*',$ns).Count -ne $total -or
        $run.SelectNodes('t:TestEntries/*',$ns).Count -ne $total) {
        throw 'Incomplete or contradictory TRX.'
    }
    $expected = if ($values.Failed) { 'Failed' } else { 'Completed' }
    if ($summary.GetAttribute('outcome') -cne $expected -or $ExitCode -ne [int][bool]$values.Failed) {
        throw 'Exit code and TRX disagree.'
    }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $failed = 0
    $cases = foreach ($r in $results) {
        $id = $r.GetAttribute('testId')
        $execution = $r.GetAttribute('executionId')
        $name = $r.GetAttribute('testName')
        $outcome = $r.GetAttribute('outcome')
        if ($r.LocalName -cne 'UnitTestResult' -or $r.NamespaceURI -cne $run.NamespaceURI -or
            !$name -or $outcome -cnotin 'Passed','Failed' -or !$seen.Add($name) -or
            ([guid]$id).ToString() -cne $id -or ([guid]$execution).ToString() -cne $execution -or
            !$seen.Add($id) -or !$seen.Add($execution)) { throw 'Invalid or duplicate result.' }
        $def = $run.SelectNodes("t:TestDefinitions/t:UnitTest[@id='$id' and t:Execution/@id='$execution']",$ns)
        $entries = $run.SelectNodes("t:TestEntries/t:TestEntry[@testId='$id' and @executionId='$execution']",$ns)
        if ($def.Count -ne 1 -or $entries.Count -ne 1 -or $def[0].GetAttribute('name') -cne $name -or
            $def[0].SelectNodes('t:Execution',$ns).Count -ne 1 -or
            $def[0].SelectNodes('t:TestMethod',$ns).Count -ne 1) { throw 'TRX identity mismatch.' }
        $method = $def[0].SelectSingleNode('t:TestMethod',$ns)
        if (($method.className + '.' + $method.name.Split('(')[0]) -cne $name.Split('(')[0]) { throw 'Unexpected method.' }
        $message = $stack = ''
        $errors = $r.SelectNodes('.//t:ErrorInfo',$ns)
        if ($errors.Count -ne [int]($outcome -ceq 'Failed')) { throw 'Contradictory TRX failure details.' }
        if ($errors.Count) {
            $failed++
            foreach ($part in 'Message','StackTrace') {
                if ($errors[0].SelectNodes("t:$part",$ns).Count -ne 1) { throw "Missing TRX $part" }
            }
            $message = $errors[0].Message
            $stack = $errors[0].StackTrace
        }
        [pscustomobject]@{ Id=$id; Name=$name; Outcome=$outcome; Message=$message; Stack=$stack }
    }
    if ($failed -ne $values.Failed) { throw 'Result counts disagree.' }
    # VSTest also records xUnit's single-line failure notice as a run-level Error.
    # Accept it only once per failed case. Reject unrelated adapter and infrastructure diagnostics.
    $notices = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($info in $summary.SelectNodes('.//t:RunInfo',$ns)) {
        if ($info.GetAttribute('outcome') -cne 'Error' -or $info.SelectNodes('t:Text',$ns).Count -ne 1 -or
            $info.InnerText -cnotmatch '\A\[xUnit\.net [0-9:.]+\] +([^\r\n]+) \[FAIL\]\z') {
            throw 'Unexpected TRX run diagnostic.'
        }
        $name = $Matches[1]
        if (!$notices.Add($name) -or !($cases | Where-Object { $_.Name -ceq $name -and $_.Outcome -ceq 'Failed' })) {
            throw 'Unmatched TRX failure notice.'
        }
    }
    return [pscustomobject]@{ Summary=[pscustomobject]$values; Cases=@($cases) }
}

# Bind each invariant to its reviewed xUnit assertion site. Test movement requires re-review.
$script:assertionSites = @{
    FirstReadback = 'AdmissionEnvelopeTests.RestrictReceiptReadback False 185'
    JournalRestart = 'PostgresBindingJournalTests.RequireIndependentGeneration Null 170'
    PostgresRevocation = 'PostgresFirstBindingTests.RequireAtomicFirstUse False 195'
    SqliteRevocation = 'SqliteFirstBindingTests.RequireAtomicBinding False 203'
    PostgresReceiptLock = 'PostgresFirstBindingTests.RequireAtomicFirstUse False 182'
    PostgresEffectExpiry = 'PostgresFirstBindingTests.RequireAtomicFirstUse False 174'
    PostgresPrepared = 'PostgresFirstBindingTests.RequireAtomicFirstUse False 121'
    SqliteEffectExpiry = 'SqliteFirstBindingTests.RequireAtomicBinding False 164'
    SqlitePrepared = 'SqliteFirstBindingTests.RequireAtomicBinding False 110'
    ContextDigest = 'AdmissionTests.PreventContextRetargeting Throws 365'
    JournalLease = 'PostgresBindingJournalTests.RequireIndependentGeneration Throws 91'
    JournalEffect = 'PostgresBindingJournalTests.RequireIndependentGeneration Null 94'
    JournalStatus = 'PostgresBindingJournalTests.RequireIndependentGeneration False 159'
    JournalEpoch = 'PostgresBindingJournalTests.RequireIndependentGeneration Throws 133'
    EnvelopeWire = 'AdmissionEnvelopeTests.MatchCanonicalInput Equal 47'
    EnvelopeScope = 'AdmissionEnvelopeTests.BindAllCoordinates False 83'
    EnvelopeIdentity = 'AdmissionEnvelopeTests.RequireConsistentReferences Throws 92'
    EnvelopePurpose = 'AdmissionEnvelopeTests.SeparateEffects Throws 115'
    EnvelopeKey = 'AdmissionEnvelopeTests.RejectMissingAuthority Throws 136'
    EnvelopeTag = 'AdmissionEnvelopeTests.RejectSubstitution False 162'
    FenceCardinality = 'PostgresHostFenceTests.CompareCurrentHost False 73'
    FileTimeout = 'SqliteAdmissionTests.RequireExistingFile Equal 69'
    CandidateReadiness = 'CandidateApplicationTests.RejectAmbiguousCommissioning Throws 74'
    CandidateSelection = 'CandidateApplicationTests.RejectAmbiguousCommissioning Throws 58'
    CandidateMode = 'CandidateApplicationTests.RejectAmbiguousCommissioning Throws 55'
    CandidateDomain = 'CandidateApplicationTests.RejectAmbiguousCommissioning False 38'
    CandidateType = 'CandidateApplicationTests.CheckEachProtectedUse Equal 160'
    CandidateOnline = 'CandidateApplicationTests.CheckEachProtectedUse Equal 152'
    CandidateSubject = 'CandidateApplicationTests.CheckEachProtectedUse Equal 165'
    PostgresAccessRevision = 'PostgresFirstBindingTests.RequireAtomicFirstUse Null 150'
    SqliteAccessRevision = 'SqliteFirstBindingTests.RequireAtomicBinding Null 133'
    AccessAcknowledgement = 'PostgresBindingJournalTests.RequireIndependentGeneration False 153'
    SqliteRevision = 'SqliteFirstBindingTests.RequireAtomicBinding Null 94'
    SqliteSlots = 'SqliteFirstBindingTests.RequireAtomicBinding Equal 120'
    SqliteClaim = 'SqliteFirstBindingTests.RequireAtomicBinding Equal 168'
    SqliteCompensation = 'SqliteFirstBindingTests.RequireAtomicBinding Equal 191'
    ExistingSelection = 'SqliteAdmissionTests.RequireExistingFile Throws 45'
    FileBoundary = 'SqliteAdmissionTests.RequireExistingFile Throws 29'
    ImmediateReservation = 'SqliteAdmissionTests.RequireExistingFile Throws 76'
    SqliteInitialization = 'SqliteAdmissionTests.RequireExistingFile Throws 79'
    SqliteLedger = 'SqliteAdmissionTests.RequireExistingFile Throws 104'
    SqliteShape = 'SqliteAdmissionTests.RequireExistingFile Throws 108'
    RecoverGeneration = 'PostgresBindingRecoveryTests.InvalidateOnce False 43'
    RecoverIdentity = 'PostgresBindingRecoveryTests.InvalidateOnce Equal 64'
    RecoverCompensate = 'PostgresBindingRecoveryTests.InvalidateOnce Equal 80'
    JournalReserve = 'PostgresBindingJournalTests.RequireIndependentGeneration Throws 76'
    JournalClaim = 'PostgresBindingJournalTests.RequireIndependentGeneration Null 88'
    JournalComplete = 'PostgresBindingJournalTests.RequireIndependentGeneration Throws 128'
    JournalDiscovery = 'PostgresBindingJournalTests.RequireIndependentGeneration Empty 140'
    PostgresInitialScope = 'PostgresFirstBindingTests.RequireAtomicFirstUse Null 103'
    PostgresBinding = 'PostgresFirstBindingTests.RequireAtomicFirstUse Null 94'
    PostgresBindingSlots = 'PostgresFirstBindingTests.RequireAtomicFirstUse Equal 134'
    PostgresBindingEpoch = 'PostgresFirstBindingTests.RequireAtomicFirstUse Null 108'
    PostgresPermit = 'PostgresAdmissionSchemaTests.RequireIntactInstallation Throws 87'
    PostgresShape = 'PostgresAdmissionSchemaTests.RequireIntactInstallation Throws 75'
    PostgresDigest = 'PostgresAdmissionSchemaTests.RequireIntactInstallation Equal 65'
    PostgresInstall = 'PostgresAdmissionSchemaTests.RequireIntactInstallation Throws 55'
    PostgresHostFence = 'PostgresHostFenceTests.CompareCurrentHost False 61'
    RecoveryFence = 'AdmissionRecoveryTests.HoldOnUnfencedSource Equal 21'
    RecoveryEpoch = 'AdmissionRecoveryTests.RequireReconciledHistory Throws 36'
    RecoveryReference = 'AdmissionRecoveryTests.RejectMalformedIntent False 47'
    RecoverySlots = 'AdmissionRecoveryTests.DenyUndeclaredEventCombinations False 60'
    RecoveryIntent = 'AdmissionRecoveryTests.RequireExactBinding Equal 81'
    RecoveryAbsent = 'AdmissionRecoveryTests.NeverRetryOnAbsence Equal 91'
    RecoveryAudit = 'AdmissionRecoveryTests.CheckExactAudit Equal 100'
    RecoveryCompensation = 'AdmissionRecoveryTests.RequireAuditedInvalidation Equal 115'
    AdmissionDomain = 'AdmissionTests.RequireDomain False 29'
    AdmissionRevisions = 'AdmissionTests.RejectNegativeCounters False 45'
    AdmissionScope = 'AdmissionTests.RequireExactScope False 61'
    AdmissionCurrent = 'AdmissionTests.RejectChangedAuthority False 77'
    AdmissionOverflow = 'AdmissionTests.RejectOverflow Throws 100'
    AdmissionPurpose = 'AdmissionTests.RejectActorSubstitution False 112'
    AdmissionFresh = 'AdmissionTests.RequireCommitReserve False 130'
    AdmissionTerminal = 'AdmissionTests.RequireFinality False 145'
    AdmissionEncoding = 'AdmissionTests.RejectAlias False 162'
    AdmissionHandle = 'AdmissionTests.UniqueHandles NotEqual 176'
    AdmissionExpiry = 'AdmissionTests.DenyExpiredContext False 189'
    AdmissionArgon = 'AdmissionTests.RequireCredential Null 204'
    AdmissionMapped = 'AdmissionTests.MappedRequiresPassword Null 224'
    AdmissionRouting = 'AdmissionTests.RequirePinnedAuthority Null 241'
    AdmissionThrottle = 'AdmissionTests.DenyThrottled Null 260'
    AdmissionVerified = 'AdmissionTests.RejectUnverified Null 277'
    AdmissionChallengeBinding = 'AdmissionTests.DenyRepurposedProof False 298'
    AdmissionCancel = 'AdmissionTests.HonorCancellation ThrowsAny 320'
    AdmissionDependencies = 'AdmissionTests.RejectMissingAuthority Throws 332'
    AdmissionNames = 'AdmissionTests.DenyBlankIssuer False 343'
    AdmissionHostFloor = 'AdmissionTests.DenyNegativeHostRevision False 353'
    SubjectGeneration = 'SecuritySubjectTests.IndependentCandidates NotEqual 26'
    SubjectMissing = 'SecuritySubjectTests.RejectMissingKey Throws 35'
    SubjectLifetime = 'SecuritySubjectTests.RejectMissingIncarnation Throws 44'
    SubjectReverse = 'SecuritySubjectTests.RejectDifferentSubject False 83'
    SubjectBinding = 'SecuritySubjectTests.RejectDifferentIdentity False 93'
    SubjectTerminal = 'SecuritySubjectTests.PreserveTombstone False 113'
    SubjectContinuity = 'SecuritySubjectTests.RetainSubjectIdentifier Equal 126'
    SubjectRevival = 'SecuritySubjectTests.RejectRetiredPair False 136'
    SubjectTarget = 'SecuritySubjectTests.RejectStaleRetirement Throws 148'
    LifecycleKey = 'HostIdentityRevalidationTests.RejectDifferentIdentity False 58'
    LifecycleIncarnation = 'HostIdentityRevalidationTests.RequireIncarnation False 70'
    LifecycleState = 'HostIdentityRevalidationTests.RejectUnsafeState False 91'
    LifecycleRevision = 'HostIdentityRevalidationTests.RejectChangedRevision False 105'
    LifecycleNegative = 'HostIdentityRevalidationTests.RejectNegativeExpectation False 122'
    LifecycleMissing = 'HostIdentityRevalidationTests.RejectMissing False 147'
    LifecycleFailure = 'HostIdentityRevalidationTests.RejectFaults False 164'
    LifecyclePreCancel = 'HostIdentityRevalidationTests.CancelBeforeDispatch False 184'
    LifecycleToken = 'HostIdentityRevalidationTests.ForwardLookup Equal 203'
    LifecyclePostCancel = 'HostIdentityRevalidationTests.CancelDuringDispatch ThrowsAny 215'
    HostUuid = 'HostIdentityKeyTests.GuidVector Equal 22'
    HostInt32 = 'HostIdentityKeyTests.Int32Vectors Equal 33'
    HostInt64 = 'HostIdentityKeyTests.Int64Vectors Equal 46'
    HostTenant = 'HostIdentityKeyTests.TenantVector Equal 56'
    HostHeader = 'HostIdentityKeyTests.HeaderTags ThrowsAny 68'
    HostPolicy = 'HostIdentityKeyTests.RejectImplicitExemption ThrowsAny 78'
    HostZero = 'HostIdentityKeyTests.RejectZeroUuids ThrowsAny 110'
    HostUtf8 = 'HostIdentityKeyTests.RejectInvalidText ThrowsAny 127'
    HostEquality = 'HostIdentityKeyTests.CompareAllFields False 177'
    HostObject = 'HostIdentityKeyTests.ObjectComparison False 187'
    HostHash = 'HostIdentityKeyTests.EqualHashInput Equal 202'
    HostOwnership = 'HostIdentityKeyTests.NoWritableAliases Equal 216'
    PasswordVerification = 'CryptographyAndTokenTests.Argon2idHashesVerifyAndWrongPasswordsFail Equal 39'
    JwtKeySelection = 'JwtSigningKeyResolverInvariantTests.JwtSigningKeyResolverRejectsMissingAndUnknownKeyIdentifiers Empty 22'
    AccountState = 'CoreServiceRegistrationAndJwtValidationTests.TokenValidationRejectsMissingInactiveUnverifiedOrVersionChangedUsers NotNull 167'
    TenantIsolation = 'CoreServiceRegistrationAndJwtValidationTests.TokenValidationChecksTenantMembershipWhenTenantClaimIsPresent NotNull 195'
    RefreshRotation = 'RefreshSessionUseCaseTests.RefreshAsyncPreparesTheResponseBeforeRotation False 37'
    AuthorizationFailClosed = 'AttributedEndpointAuthorizationTests.CrossScopeTenantPermissionIsBoundToRouteTenant False 89'
    OidcIdentityClaims = 'OpenIdConnectOAuthSecurityTests.InvalidIdentityClaimBoundariesAreRejected Null 54'
    # Both providers can still report Reused after a failed conditional update.
    # The observable violation is the persisted second replacement in the inherited contract.
    RefreshReplay = 'SqliteProviderContractTests.ReusedRefreshTokenRevokesActiveFamilyMembers Null 154 AuthProviderContractTestBase'
    PostgresRefreshReplay = 'PostgresProviderContractTests.ReusedRefreshTokenRevokesActiveFamilyMembers Null 154 AuthProviderContractTestBase'
    TransactionAtomicity = 'SqliteInfrastructureTests.TransactionManagerCommitsSuccessAndRollsBackFailures Equal 225'
    PostgresErrorClassification = 'ProviderInfrastructureContractTests.ActiveProvidersClassifyDatabaseFailuresConsistently Equal 74'
}

# Require every reviewed fact or theory row, including green companion cases that cannot earn a kill.
function Assert-BaselineSelection($Mutation, $Cases) {
    $project = [IO.Path]::GetFileNameWithoutExtension($Mutation.testProject)
    $methods = @($script:assertionSites[$Mutation.invariant] | ForEach-Object { "$project.$($_.Split(' ')[0])" })
    if ($Mutation.invariant -ceq 'AuthorizationFailClosed') {
        $methods += "$project.AttributedEndpointAuthorizationTests.TenantOwnerClaimMustMatchActiveAndRouteTenant"
    }
    if ($Mutation.invariant -ceq 'RefreshRotation') {
        $methods += "$project.RefreshSessionUseCaseTests.RefreshAsyncDoesNotRotateWhenContextConstructionFails"
        $methods += "$project.RefreshSessionUseCaseTests.RefreshAsyncDoesNotRotateWhenAccessTokenConstructionFails"
    }
    if ($Mutation.invariant -ceq 'OidcIdentityClaims') {
        $rows = @(
            'MissingSubject','WhitespaceSubject','OversizedSubject','ControlSubject',
            'MissingEmail','WhitespaceEmail','OversizedEmail','PaddedEmail',
            'ControlEmail','MissingEmailVerified','FalseEmailVerified','OversizedEmailVerified',
            'MissingNonce','MismatchedNonce','OversizedNonce','MissingAudience',
            'WhitespaceAudience','PaddedAudience','ControlAudience','MissingClientAudience',
            'OversizedAuthorizedParty','OversizedDisplayName','ControlDisplayName','NegativeIssuedAt',
            'IssuedAtBeyondDateTimeRange'
        )
        $methods = @($rows | ForEach-Object { "$($methods[0])(failure: $_)" })
    }
    if ($Cases.Count -ne $methods.Count -or (Compare-Object $methods $Cases.Name -CaseSensitive)) {
        throw "Unexpected baseline selection for $($Mutation.invariant)."
    }
}

# Credit only independently reviewed assertion frames after identical case IDs pass on both original builds.
function Get-MutationOutcome($Mutation, $Baseline, $Mutated, $Restored) {
    if (!$Baseline.Cases.Count -or $Baseline.Summary.Failed -or $Restored.Summary.Failed) { throw 'Baseline or repeat failed.' }
    foreach ($other in $Mutated,$Restored) {
        if (Compare-Object $Baseline.Cases $other.Cases -Property Id,Name -CaseSensitive) { throw 'Changed test selection.' }
    }
    if (!$Mutated.Summary.Failed) { return 'Survived' }
    $prefix = [IO.Path]::GetFileNameWithoutExtension($Mutation.testProject)
    foreach ($case in $Mutated.Cases) {
        if ($case.Outcome -ceq 'Passed') { continue }
        $matched = $false
        foreach ($site in $script:assertionSites[$Mutation.invariant]) {
            $parts = $site.Split(' ')
            $type = if ($parts.Count -eq 4) { $parts[3] } else { $parts[0].Split('.')[0] }
            $method = "$prefix.$($parts[0])"
            $frame = if ($parts.Count -eq 4) { "$prefix.$type.ReusedRefreshTokenRevokesActiveFamilyMembersCore" } else { $method }
            # xUnit 2.9.3 emits a multiline Boolean comparison without a colon after Failure.
            $assertion = if ($parts[1] -ceq 'False') {
                '\AAssert\.False\(\) Failure\r?\nExpected: False\r?\nActual: +True\s*\z'
            } else { "^Assert\.$($parts[1])\(\) Failure:" }
            if ($case.Name.Split('(')[0] -ceq $method -and
                $case.Message -cmatch $assertion -and
                $case.Stack -cmatch "(?m)^\s*at $([regex]::Escape($frame))\(.*?\) in .*[\\/]$type\.cs:line ($($parts[2]))\s*$") {
                $matched = $true
            }
        }
        if (!$matched) { throw 'Unexpected assertion or unrelated failure.' }
        if ($Mutation.invariant -ceq 'PasswordVerification' -and
            $case.Message -cnotmatch '(?s)Expected:\s+Success\s+Actual:\s+Failed\s*$') { throw 'Unexpected password result.' }
        if ($Mutation.invariant -ceq 'OidcIdentityClaims' -and
            !$case.Name.EndsWith('(failure: MismatchedNonce)',[StringComparison]::Ordinal)) {
            throw 'Unrelated OIDC failure.'
        }
    }
    return 'Killed'
}

# Retain process diagnostics before evaluating the exit code. Only test runs may return a failing assertion.
function Invoke-RecordedDotnet($Context, [string]$Name, [string[]]$Arguments, [switch]$Test) {
    $path = Join-Path $Context.Directory $Name
    $Context.Exits[$Name] = $null
    try { $run = Invoke-NativeProcess dotnet $Arguments $Context.Snapshot }
    catch {
        [IO.File]::WriteAllText("$path.stderr.log",$_.Exception.Message)
        throw
    }
    [IO.File]::WriteAllText("$path.stdout.log",$run.StandardOutput)
    [IO.File]::WriteAllText("$path.stderr.log",$run.StandardError)
    $Context.Exits[$Name] = $run.ExitCode
    if (!$Test -and $run.ExitCode -ne 0) { throw "$Name failed with exit $($run.ExitCode)." }
    return $run
}

# Build the selected project and its dependencies before running an identical, non-building test command.
function Invoke-TestPhase($Context, $Mutation, [string]$Name) {
    $argsBuild = @('build',$Mutation.testProject,'--configuration','Release','--no-restore','--no-incremental',
        '-warnaserror','-p:UseSharedCompilation=false','-m:2','-nr:false')
    $null = Invoke-RecordedDotnet $Context "$Name-build" $argsBuild
    $path = Join-Path $Context.Directory $Name
    $argsTest = @('test',$Mutation.testProject,'--configuration','Release','--no-restore','--no-build',
        '--filter',"MutationInvariant=$($Mutation.invariant)",'--logger',"trx;LogFileName=$Name.trx",'--results-directory',$Context.Directory)
    $run = Invoke-RecordedDotnet $Context $Name $argsTest -Test
    $result = Read-TrxSummary "$path.trx" $run.ExitCode
    $relative = [IO.Path]::GetRelativePath($Context.Root,$path).Replace('\','/')
    $result | Add-Member -NotePropertyName Evidence -NotePropertyValue ([ordered]@{
        exitCode=$run.ExitCode; trxPath="$relative.trx"; standardOutputPath="$relative.stdout.log"
        standardErrorPath="$relative.stderr.log"; summary=$result.Summary
    })
    return $result
}

# Restore even after a failed compilation. No kill is credited until the original selection passes again.
function Invoke-OneMutation($Context, $Mutation, $Inputs, $Detail) {
    $source = Resolve-IsolatedPath $Context.Snapshot $Mutation.path
    $bytes = [IO.File]::ReadAllBytes($source)
    $Detail.before = $Inputs[$Mutation.path]
    $baseline = Invoke-TestPhase $Context $Mutation 'baseline'
    if ($baseline.Summary.Failed) { throw 'Baseline failed.' }
    Assert-BaselineSelection $Mutation $baseline.Cases
    $Detail.baseline = $baseline
    Assert-InputHashes $Context.Snapshot $Inputs
    try {
        Set-Mutation $source $Mutation
        $Detail.anchorCount = 1
        $Detail.changed = (Get-FileHash -LiteralPath $source).Hash
        if ($Detail.changed -ceq $Detail.before) { throw 'Source unchanged.' }
        $mutated = Invoke-TestPhase $Context $Mutation 'mutated'
        $Detail.mutated = $mutated
        if ((Get-FileHash -LiteralPath $source).Hash -cne $Detail.changed) { throw 'Mutant drift.' }
    }
    finally {
        $source = Resolve-IsolatedPath $Context.Snapshot $Mutation.path
        [IO.File]::WriteAllBytes($source,$bytes)
        $Detail.restored = (Get-FileHash -LiteralPath $source).Hash
        Assert-InputHashes $Context.Snapshot $Inputs
    }
    $repeat = Invoke-TestPhase $Context $Mutation 'restored'
    $Detail.repeat = $repeat
    Assert-InputHashes $Context.Snapshot $Inputs
    return Get-MutationOutcome $Mutation $baseline $mutated $repeat
}

# Preserve the v2 tier contract and retain every run, including the preceding canonical evidence.
function Publish-MutationEvidence($Evidence, [string]$Directory, [string]$Canonical) {
    $file = Join-Path $Directory 'result.json'
    $Evidence | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $file -Encoding utf8NoBOM
    if ($Canonical) {
        $temporary = Join-Path $Directory 'publish.tmp'
        [IO.File]::Copy($file,$temporary)
        if ([IO.File]::Exists($Canonical)) {
            [IO.File]::Replace($temporary,$Canonical,(Join-Path $Directory 'previous.json'))
        }
        else { [IO.File]::Move($temporary,$Canonical) }
    }
}

# Dot sourcing exposes the same implementation to the bounded contract fixtures without starting a tier.
if ($MyInvocation.InvocationName -eq '.') { return }
$root = [IO.Path]::GetFullPath($RepositoryRoot).TrimEnd([IO.Path]::DirectorySeparatorChar)
$top = Invoke-Git $root @('rev-parse','--show-toplevel')
if ([IO.Path]::GetFullPath($top) -cne $root) { throw 'Expected exact repository root.' }
$catalogFile = Resolve-IsolatedPath $root 'eng/mutations.json'
if ($CatalogPath -and [IO.Path]::GetFullPath($CatalogPath) -cne $catalogFile) { throw 'Only the canonical catalog is accepted.' }
$before = Get-RepositoryState $root
$catalogHash = (Get-FileHash -LiteralPath $catalogFile).Hash.ToLowerInvariant()
$catalog = Get-Content -LiteralPath $catalogFile -Raw | ConvertFrom-Json -Depth 20
$changed = @()
if ($PilotId) {
    if (!$PilotOutput -or $PSBoundParameters.ContainsKey('Tier')) { throw 'A pilot requires separate output and no tier.' }
    $parent = [IO.Path]::GetFullPath($PilotOutput)
    if ($parent -eq $root -or $parent.StartsWith($root+[IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) {
        throw 'Pilot evidence must be outside the repository.'
    }
    $label = 'Pilot'
    $canonical = $null
}
else {
    if ($PilotOutput) { throw 'Pilot output requires a pilot.' }
    $label = $Tier
    $canonical = Resolve-IsolatedPath $root "artifacts/mutation/$($Tier.ToLowerInvariant()).json"
    $parent = Resolve-IsolatedPath $root "artifacts/mutation/runs/$($Tier.ToLowerInvariant())"
    if ($Tier -eq 'PullRequest') {
        $base = Invoke-Git $root @('rev-parse','--verify','--end-of-options',"$BaseRef^{commit}")
        $changed = (Invoke-Git $root @('diff','--name-only','-z',$base,'--','src','providers')).Split([char]0)
    }
}
$directory = New-RunDirectory $parent
$started = [DateTimeOffset]::UtcNow
$selected = @()
$baselines = [Collections.Generic.List[object]]::new()
$outcomes = [Collections.Generic.List[object]]::new()
$failure = $null
$after = $null
$snapshot = $null
try {
    $null = Invoke-Git $root @('diff','--quiet','HEAD','--','eng/mutations.json')
    $selected = @(Select-Mutations $catalog $Tier $changed $PilotId $root)
    $null = Resolve-IsolatedPath ([IO.Path]::GetTempPath()) 'sharpaccess-mutation'
    $snapshot = [IO.Directory]::CreateTempSubdirectory('sharpaccess-mutation-').FullName
    $null = Resolve-IsolatedPath $snapshot 'eng/mutations.json'
    $inputs = Copy-RepositorySnapshot $root $snapshot $before.Head
    Assert-SnapshotInputs $inputs $selected
    $context = @{ Root=$root; Snapshot=$snapshot; Directory=$directory; Exits=[ordered]@{} }
    $sdk = (Get-Content -LiteralPath (Join-Path $snapshot 'global.json') -Raw | ConvertFrom-Json).sdk
    $version = (Invoke-RecordedDotnet $context 'sdk' @('--version')).StandardOutput.Trim()
    if ($sdk.version -cne $version -or $sdk.rollForward -cne 'disable' -or $sdk.allowPrerelease -ne $false -or
        $inputs['eng/mutations.json'] -ne $catalogHash) { throw 'SDK or catalog mismatch.' }
    $null = Invoke-RecordedDotnet $context 'restore' @('restore','SharpAccess.sln','--locked-mode','-m:2','-nr:false')
    Assert-InputHashes $snapshot $inputs
    [ordered]@{ sdk=$version; revision=$before.Head; index=$before.Index; inputs=$inputs; exits=$context.Exits
        runner=(Get-FileHash -LiteralPath $PSCommandPath).Hash; catalog=$catalogHash
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $directory 'inputs.json')
    foreach ($mutation in $selected) {
        $CancellationToken.ThrowIfCancellationRequested()
        $status = 'InfrastructureFailure'
        $reason = $null
        $context.Directory = Resolve-IsolatedPath $directory $mutation.id
        [void][IO.Directory]::CreateDirectory($context.Directory)
        $context.Exits = [ordered]@{}
        $detail = [ordered]@{ exits=$context.Exits; baseline=$null; mutated=$null; repeat=$null }
        try {
            if (!$inputs.Contains($mutation.path) -or !$inputs.Contains($mutation.testProject)) { throw 'Untracked input.' }
            $status = Invoke-OneMutation $context $mutation $inputs $detail
            $reason = if ($status -eq 'Killed') { 'Reviewed assertion failed and the restored selection passed.' } else { 'Mutation survived.' }
        }
        catch { $reason = $_.Exception.Message }
        $detail | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $context.Directory 'detail.json')
        $filter = "MutationInvariant=$($mutation.invariant)"
        $baselines.Add([pscustomobject]@{
            invariant=$mutation.invariant; testProject=$mutation.testProject; filter=$filter
            passed=($null -ne $detail.baseline -and !$detail.baseline.Summary.Failed)
            reason=$(if (!$detail.baseline -or $detail.baseline.Summary.Failed) { $reason })
            run=$(if ($detail.baseline) { $detail.baseline.Evidence })
        })
        $outcomes.Add([pscustomobject]@{
            id=$mutation.id; tier=$label; critical=$mutation.critical; path=$mutation.path
            invariant=$mutation.invariant; testProject=$mutation.testProject; filter=$filter
            status=$status; reason=$reason
            mutated=$(if ($detail.mutated) { $detail.mutated.Evidence })
        })
        Write-Host "$($mutation.id) $status $reason"
        if ($status -eq 'InfrastructureFailure') { throw $reason }
    }
}
catch { $failure = $_.Exception.Message }
finally {
    try {
        if ($snapshot) { [IO.Directory]::Delete($snapshot,$true) }
    }
    catch { $failure = "$failure Cleanup failed: $($_.Exception.Message)" }
    try {
        $after = Get-RepositoryState $root
        if ($after.Fingerprint -cne $before.Fingerprint -or (Get-FileHash -LiteralPath $catalogFile).Hash -ne $catalogHash) {
            throw 'Primary repository or catalog changed.'
        }
    }
    catch { $failure = "$failure $($_.Exception.Message)" }
    if (!$failure) {
        try { Assert-CompleteSet $selected $outcomes }
        catch { $failure = $_.Exception.Message }
    }
    $evidence = [ordered]@{
        schemaVersion=2; revision=$before.Head; tier=$label; catalogSha256=$catalogHash
        startedUtc=$started; completedUtc=[DateTimeOffset]::UtcNow
        isolation=[ordered]@{
            mode='copied-working-tree'; primaryDirty=$before.Dirty
            primaryFingerprintBefore=$before.Fingerprint
            primaryFingerprintAfter=$(if ($after) { $after.Fingerprint })
            primaryTreeUnchanged=($null -ne $after -and $after.Fingerprint -ceq $before.Fingerprint)
            temporaryTreeRemoved=(!$snapshot -or ![IO.Directory]::Exists($snapshot))
        }
        selectedMutationCount=$selected.Count; baselines=@($baselines); mutations=@($outcomes)
        succeeded=(!$failure); failure=$failure
    }
    Publish-MutationEvidence $evidence $directory $canonical
}
if ($failure) { throw "$failure Evidence: $directory" }
Write-Host "$label passed. Evidence: $directory"
