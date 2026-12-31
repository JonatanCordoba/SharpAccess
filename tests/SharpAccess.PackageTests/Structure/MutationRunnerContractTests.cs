using System.Diagnostics;
using System.Text;

namespace SharpAccess.PackageTests;

// Exercise the shipped PowerShell functions with real subprocesses and isolated, deterministic test data.
// The fixture never invokes a tier, mutates a real project, or requires a database.
public sealed class MutationRunnerContractTests
{
    // One fresh PowerShell process per boundary prevents doubles, strict mode and cancellation from leaking.
    [Theory]
    [InlineData("paths")]
    [InlineData("catalog")]
    [InlineData("snapshot")]
    [InlineData("process")]
    [InlineData("orphan")]
    [InlineData("cleanup")]
    [InlineData("mapping")]
    [InlineData("trx")]
    [InlineData("cycle")]
    public async Task EnforceRunnerContract(string scenario)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "SharpAccess.sln")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("sharpaccess-runner-tests-");
        Exception? primary = null;
        try
        {
            string fixture = Path.Combine(scratch.FullName, "contract.ps1");
            await File.WriteAllTextAsync(fixture, Fixture, new UTF8Encoding(false));
            ProcessStartInfo start = new("pwsh")
            {
                WorkingDirectory = root.FullName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string argument in new[] { "-NoProfile", "-NonInteractive", "-File", fixture, scenario })
            {
                start.ArgumentList.Add(argument);
            }

            using Process process = Process.Start(start) ?? throw new InvalidOperationException("Cannot run pwsh.");
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> errors = process.StandardError.ReadToEndAsync();
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(60));
            string[] streams;
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                streams = await Task.WhenAll(errors, output).WaitAsync(TimeSpan.FromSeconds(5), timeout.Token);
            }
            catch (Exception failure)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                        using CancellationTokenSource cleanup = new(TimeSpan.FromSeconds(5));
                        await process.WaitForExitAsync(cleanup.Token);
                    }
                }
                catch (Exception cleanupFailure)
                {
                    failure.Data["process cleanup"] = cleanupFailure;
                }

                throw;
            }

            string detail = streams[0];
            string result = streams[1];
            Assert.True(process.ExitCode == 0, detail + result);
            Assert.Contains("verified " + scenario, result, StringComparison.Ordinal);
        }
        catch (Exception failure)
        {
            primary = failure;
            throw;
        }
        finally
        {
            DeleteFixture(scratch, scenario == "paths", primary);
        }
    }

    // A directory substituted for the link must survive. Cleanup errors cannot replace a failed assertion.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RefuseReplacedLink(bool withPrimary)
    {
        DirectoryInfo scratch = Directory.CreateTempSubdirectory("sharpaccess-runner-tests-");
        DirectoryInfo target = scratch.CreateSubdirectory(Guid.NewGuid().ToString("N"));
        DirectoryInfo owner = scratch.CreateSubdirectory(Guid.NewGuid().ToString("N"));
        DirectoryInfo replacement = owner.CreateSubdirectory("link");
        try
        {
            if (withPrimary)
            {
                InvalidOperationException primary = new("Original assertion");
                DeleteFixture(scratch, true, primary);
                Assert.IsType<InvalidDataException>(primary.Data["fixture cleanup"]);
            }
            else
            {
                Assert.Throws<InvalidDataException>(() => DeleteFixture(scratch, true, null));
            }

            Assert.True(Directory.Exists(replacement.FullName));
            Assert.True(Directory.Exists(target.FullName));
        }
        finally
        {
            foreach (DirectoryInfo item in new[] { replacement, owner, target, scratch })
            {
                if (Directory.Exists(item.FullName))
                {
                    item.Delete();
                }
            }
        }
    }

    // Preserve the original assertion on double failure and surface any independent cleanup failure.
    private static void DeleteFixture(DirectoryInfo scratch, bool paths, Exception? primary)
    {
        try
        {
            scratch.Refresh();
            if (!scratch.Exists || scratch.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new InvalidDataException("Expected the original fixture directory.");
            }

            if (paths)
            {
                RemoveRunLink(scratch);
            }

            scratch.Delete(recursive: true);
        }
        catch (Exception cleanupFailure) when (primary is not null)
        {
            primary.Data["fixture cleanup"] = cleanupFailure;
        }
    }

    // Only unlink the paths fixture's direct junction or symlink between its two private run directories.
    // Resolve one hop only. Never recurse into an unverified parent, a replacement, or a foreign target.
    private static void RemoveRunLink(DirectoryInfo scratch)
    {
        DirectoryInfo[] runs = scratch.GetDirectories();
        if (runs.Length != 2 || runs.Any(run => !Guid.TryParseExact(run.Name, "N", out _) ||
            run.Attributes.HasFlag(FileAttributes.ReparsePoint)))
        {
            throw new InvalidDataException("Unexpected fixture run directories.");
        }

        FileSystemInfo[] entries = runs.SelectMany(run => run.GetFileSystemInfos("link")).ToArray();
        if (entries is not [DirectoryInfo link] || !link.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new InvalidDataException("Expected a fixture directory link.");
        }

        DirectoryInfo target = runs.Single(run => run.FullName != link.Parent!.FullName);
        if (link.ResolveLinkTarget(returnFinalTarget: false)?.FullName != target.FullName)
        {
            throw new InvalidDataException("Unexpected fixture link target.");
        }

        string evidence = Path.Combine(target.FullName, "result.json");
        if (OperatingSystem.IsWindows())
        {
            link.Delete(recursive: false);
        }
        else
        {
            File.Delete(link.FullName);
        }

        Assert.False(Directory.Exists(link.FullName));
        Assert.True(File.Exists(evidence));
    }

    // Supply controlled native results only at the process boundary of the three-phase test.
    private const string Fixture = """
        param([string]$Scenario)
        $scratch = $PSScriptRoot
        $repo = $PWD.Path
        . ./scripts/mutation-test.ps1
        $catalog = Get-Content eng/mutations.json -Raw | ConvertFrom-Json
        $mutation = $catalog.mutations[0]

        # Require an actual rejection with a diagnostic specific to the injected fault.
        function Reject([scriptblock]$Action, [string]$Pattern) {
            try { $null = & $Action }
            catch {
                if ($_.Exception.ToString() -notmatch $Pattern) { throw }
                return
            }
            throw "Accepted invalid condition: $Pattern"
        }

        if ($Scenario -eq 'paths') {
            foreach ($bad in '../escape','/absolute','a//b','x\y','x/./z','CON','C:relative','a/b.') {
                Reject { Resolve-IsolatedPath $scratch $bad } 'path'
            }
            $one = New-RunDirectory $scratch
            $two = New-RunDirectory $scratch
            if ((Split-Path $one -Parent) -ne $scratch -or (Split-Path $one -Leaf) -cnotmatch '^[a-f0-9]{32}$') {
                throw 'Run ownership.'
            }
            $canonical = Join-Path $scratch 'tier.json'
            Publish-MutationEvidence @{succeeded=$true} $one $canonical
            Publish-MutationEvidence @{succeeded=$false} $two $canonical
            if ($one -eq $two -or !(Test-Path "$one/result.json") -or
                !(Get-Content "$two/previous.json" -Raw | ConvertFrom-Json).succeeded -or
                (Get-Content $canonical -Raw | ConvertFrom-Json).succeeded) { throw 'Lost earlier evidence.' }
            $kind = if ($IsWindows) { 'Junction' } else { 'SymbolicLink' }
            $null = New-Item -ItemType $kind -Path "$two/link" -Target $one
            Reject { Resolve-IsolatedPath $two 'link/result.json' } 'Link'
        }

        if ($Scenario -eq 'catalog') {
            $expected = @{PullRequest=83; Weekly=83; ProviderPromotion=66; Release=135}
            foreach ($tierName in $expected.Keys) {
                if (@(Select-Mutations $catalog $tierName @() '' $repo).Count -ne $expected[$tierName]) { throw 'Tier membership.' }
            }
            $subset = @(Select-Mutations $catalog PullRequest @($mutation.path) '' $repo)
            if ($subset.Count -ne 1 -or $subset[0].id -cne $mutation.id) { throw 'PR intersection.' }
            $pilot = @(Select-Mutations $catalog Release @() $mutation.id $repo)
            if ($pilot.Count -ne 1 -or $pilot[0].id -cne $mutation.id) { throw 'Pilot selection.' }
            Reject { Select-Mutations $catalog Release @() 'absent' $repo } 'Empty'
            $kill = [pscustomobject]@{id=$mutation.id; status='Killed'}
            Assert-CompleteSet $pilot @($kill)
            Reject { Assert-CompleteSet @() @() } 'Incomplete'
            Reject { Assert-CompleteSet $catalog.mutations @($kill) } 'Incomplete'
            $kill.status = 'Survived'
            Reject { Assert-CompleteSet $pilot @($kill) } 'Incomplete'
            $kill.status = 'Killed'
            $kill.id = 'other'
            Reject { Assert-CompleteSet $pilot @($kill) } 'Incomplete'
            $mutation.critical = $false
            Reject { Select-Mutations $catalog Release @() $mutation.id $repo } 'Pilot mapping'
            $mutation.critical = $true
            $catalog.mutations[1].id = $mutation.id
            Reject { Select-Mutations $catalog Weekly @() '' $repo } 'duplicate'
            $catalog.mutations[1].id = 'other'
            $mutation.invariant = '../other'
            Reject { Select-Mutations $catalog Weekly @() '' $repo } 'Invalid'
        }

        if ($Scenario -eq 'snapshot') {
            Reject { Invoke-Git $repo @('rev-parse','--verify','HEAD^{tree}^{commit}') } 'Git failed'
            $before = Get-RepositoryState $repo
            $copy = New-RunDirectory $scratch
            $inputs = Copy-RepositorySnapshot $repo $copy $before.Head
            if (!$inputs.Contains($mutation.path) -or !$inputs.Contains($mutation.testProject) -or
                (Test-Path "$copy/.git") -or (Test-Path "$copy/.env.example")) { throw 'Snapshot scope.' }
            Assert-SnapshotInputs $inputs $catalog.mutations
            foreach ($missing in 'providers/Shared/AuthStoreServiceRegistration.cs','tests/SharpAccess.UnitTests/packages.lock.json',
                'tests/SharpAccess.ProviderContractTests/AuthProviderContractTestBase.cs') {
                $saved = $inputs[$missing]
                $inputs.Remove($missing)
                Reject { Assert-SnapshotInputs $inputs $catalog.mutations } 'Missing'
                $inputs[$missing] = $saved
            }
            $sample = Join-Path $copy $mutation.path
            [IO.File]::WriteAllText($sample,'fixture')
            Reject { Assert-InputHashes $copy $inputs } 'Changed input'
            $after = Get-RepositoryState $repo
            if (!$before.Index -or !$before.Head -or $before.Index -ne $after.Index -or
                $before.Fingerprint -ne $after.Fingerprint) { throw 'Primary state drift.' }
        }

        if ($Scenario -eq 'cleanup') {
            # Inject an error only after real cleanup, so no failing scenario leaves a child behind.
            $stop = ${function:Stop-OwnedProcess}
            function Stop-OwnedProcess($Process,$JobHandle) {
                & $stop $Process $JobHandle
                throw 'Secondary cleanup failure.'
            }
            Reject { Invoke-NativeProcess pwsh @('-NoProfile','-Command','exit 0') $scratch } 'Secondary cleanup failure'
            try {
                $null = Invoke-NativeProcess pwsh @('-NoProfile','-Command','Start-Sleep 15') $scratch 2
                throw 'Missing timeout.'
            }
            catch {
                if ($_.Exception -isnot [TimeoutException] -or $_.Exception.Data['cleanup'] -cne 'Secondary cleanup failure.') {
                    throw 'Lost primary or cleanup error.'
                }
            }
        }

        if ($Scenario -eq 'orphan') {
            # A short-lived leader leaves a grandchild holding both pipes. The harness owns the fallback cleanup.
            $command = @'
        $start = [Diagnostics.ProcessStartInfo]::new('pwsh')
        foreach ($arg in '-NoProfile','-NonInteractive','-Command','Start-Sleep 25') { $start.ArgumentList.Add($arg) }
        $start.UseShellExecute = $false
        $child = [Diagnostics.Process]::Start($start)
        $child.Id | Set-Content inherited.pid
        '@
            $clock = [Diagnostics.Stopwatch]::StartNew()
            try {
                Reject { Invoke-NativeProcess pwsh @('-NoProfile','-NonInteractive','-Command',$command) $scratch 15 } 'pipes did not close'
                if ($clock.Elapsed.TotalSeconds -gt 15) { throw 'Unbounded pipe drain.' }
            }
            finally {
                $childId = [int](Get-Content "$scratch/inherited.pid")
                $child = Get-Process -Id $childId -ErrorAction SilentlyContinue
                if ($child -and !$child.WaitForExit(2000) -and
                    (!$IsLinux -or (Get-Content "/proc/$childId/status" -Raw) -notmatch 'State:\s+Z')) {
                    $child.Kill($true)
                    [void]$child.WaitForExit(2000)
                    throw 'Orphan still active.'
                }
            }
        }

        if ($Scenario -eq 'mapping') {
            # Derive expected names independently from the trait declarations and theory data in this checkout.
            foreach ($entry in $catalog.mutations) {
                $folder = Split-Path $entry.testProject
                $project = [IO.Path]::GetFileNameWithoutExtension($entry.testProject)
                $expected = @(foreach ($file in Get-ChildItem $folder -Filter '*.cs' -Recurse -File) {
                    if ($file.FullName -match '[\\/](bin|obj)[\\/]') { continue }
                    $text = Get-Content -LiteralPath $file.FullName -Raw
                    $trait = [regex]::Escape('[Trait("MutationInvariant", "' + $entry.invariant + '")]')
                    foreach ($match in [regex]::Matches($text,$trait + '(?<attrs>(?:\s*\[[^\]]+\])*)\s*public (?:async )?(?:Task|void) (\w+)\(')) {
                        $method = "$project.$($file.BaseName).$($match.Groups[1].Value)"
                        $rows = [regex]::Matches($match.Groups['attrs'].Value,'InlineData\(IdentityClaimFailure\.(\w+)\)')
                        if (!$rows.Count) { $method }
                        foreach ($row in $rows) { "$method(failure: $($row.Groups[1].Value))" }
                    }
                })
                if (!$expected.Count) { throw "Fixture discovery failed for $($entry.invariant)." }
                $cases = @($expected | ForEach-Object { [pscustomobject]@{ Name=$_ } })
                Assert-BaselineSelection $entry $cases
                if ($cases.Count -gt 1) {
                    Reject { Assert-BaselineSelection $entry @($cases | Select-Object -Skip 1) } 'Unexpected baseline'
                }
                $cases[0].Name += 'Other'
                Reject { Assert-BaselineSelection $entry $cases } 'Unexpected baseline'
            }
        }

        if ($Scenario -eq 'process') {
            $ok = Invoke-NativeProcess pwsh @('-NoProfile','-Command','Write-Output ready') $scratch
            if ($ok.ExitCode -or $ok.StandardOutput.Trim() -cne 'ready') { throw 'Missing output.' }
            foreach ($mode in 'timeout','cancel') {
                $source = [Threading.CancellationTokenSource]::new()
                $seconds = 3
                $pattern = 'timed out'
                if ($mode -eq 'cancel') {
                    $seconds = 20
                    $pattern = 'canceled|cancelled'
                    $source.CancelAfter(3000)
                }
                try {
                    $command = '$child = Start-Process pwsh -ArgumentList "-NoProfile -Command Start-Sleep 45" -PassThru; $child.Id | Set-Content child.pid; Start-Sleep 45'
                    Reject { Invoke-NativeProcess pwsh @('-NoProfile','-Command',$command) $scratch $seconds $source.Token } $pattern
                    $childId = [int](Get-Content "$scratch/child.pid")
                    $child = Get-Process -Id $childId -ErrorAction SilentlyContinue
                    if ($child -and !$child.WaitForExit(2000)) {
                        if (!$IsLinux -or (Get-Content "/proc/$childId/status" -Raw) -notmatch 'State:\s+Z') {
                            throw 'Child still active.'
                        }
                    }
                    Remove-Item -LiteralPath "$scratch/child.pid"
                }
                finally { $source.Dispose() }
            }
        }

        if ($Scenario -in 'trx','cycle') {
            $caseName = 'SharpAccess.UnitTests.CryptographyAndTokenTests.Argon2idHashesVerifyAndWrongPasswordsFail'
            $method = $caseName.Split('.')[-1]
            $type = $caseName.Substring(0, $caseName.LastIndexOf('.'))
            $id = [guid]::NewGuid().ToString()
            $exec = [guid]::NewGuid().ToString()
            $counters = '<Counters total="1" executed="1" passed="1" failed="0" error="0" timeout="0" aborted="0" notExecuted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" disconnected="0" warning="0" completed="0" inProgress="0" pending="0"/>'
            $green = @"
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
        <Results><UnitTestResult testName="$caseName" executionId="$exec" testId="$id" outcome="Passed"></UnitTestResult></Results>
        <TestDefinitions><UnitTest id="$id" name="$caseName"><Execution id="$exec"/><TestMethod className="$type" name="$method"/></UnitTest></TestDefinitions>
        <TestEntries><TestEntry testId="$id" executionId="$exec"/></TestEntries>
        <ResultSummary outcome="Completed">$counters</ResultSummary></TestRun>
        "@
            $failure = @"
        <Output><ErrorInfo><Message>Assert.Equal() Failure: Values differ
        Expected: Success
        Actual:   Failed</Message><StackTrace>   at $caseName() in /fixture/CryptographyAndTokenTests.cs:line 39</StackTrace></ErrorInfo></Output>
        "@
            $red = $green.Replace('Passed','Failed').Replace('Completed','Failed').Replace('passed="1" failed="0"','passed="0" failed="1"').Replace('</UnitTestResult>',"$failure</UnitTestResult>")
            $notice = '<RunInfo outcome="Error"><Text>[xUnit.net 00:00:00.63]     ' + $caseName + ' [FAIL]</Text></RunInfo>'
            $red = $red.Replace('</ResultSummary>',"<RunInfos>$notice</RunInfos></ResultSummary>")
            $trx = "$scratch/result.trx"
        }

        if ($Scenario -eq 'trx') {
            Reject { Read-TrxSummary $trx 0 } 'find|found|exist'
            $green.Replace('TeamTest/2010','TeamTest/2011') | Set-Content $trx
            Reject { Read-TrxSummary $trx 0 } 'Unexpected TRX namespace'
            foreach ($wrong in @('<broken', $green.Replace($counters,''), $green.Replace($counters,$counters+$counters),
                $green.Replace('total="1"','total="0"'), $green.Replace('total="1"','total="xyz"'),
                $green.Replace('notExecuted="0"','notExecuted="1"'), $green.Replace('executed="1"','executed="0"'),
                $green.Replace('error="0"',''), $green.Replace('pending="0"',''), $green.Replace('Passed','NotExecuted'), $green.Replace('passed="1"','passed="0"'),
                $green.Replace('<Results>','<Results><UnitTestResult/>'), $green.Replace(('id="' + $id + '"'),'id="mismatch"'))) {
                $wrong | Set-Content $trx
                Reject { Read-TrxSummary $trx 0 } 'TRX|result|counter|method|identity|outcome|Load'
            }
            $green | Set-Content $trx
            $pass = Read-TrxSummary $trx 0
            Reject { Read-TrxSummary $trx 1 } 'disagree'
            foreach ($badNotice in @($notice.Replace($method,'OtherTest'), ($notice+$notice), $notice.Replace('[FAIL]','host crashed'))) {
                $red.Replace($notice,$badNotice) | Set-Content $trx
                Reject { Read-TrxSummary $trx 1 } 'TRX failure notice|TRX run diagnostic'
            }
            $red | Set-Content $trx
            $fail = Read-TrxSummary $trx 1
            if ((Get-MutationOutcome $mutation $pass $pass $pass) -cne 'Survived') { throw 'False kill.' }
            if ((Get-MutationOutcome $mutation $pass $fail $pass) -cne 'Killed') { throw 'Missed assertion.' }
            $oidc = $catalog.mutations | Where-Object invariant -eq 'OidcIdentityClaims'
            $oidcMethod = 'SharpAccess.UnitTests.OpenIdConnectOAuthSecurityTests.InvalidIdentityClaimBoundariesAreRejected'
            foreach ($row in 'MismatchedNonce','MissingEmail') {
                $case = "$oidcMethod(failure: $row)"
                $passed = [pscustomobject]@{ Summary=$pass.Summary; Cases=@([pscustomobject]@{ Name=$case; Id=$id; Outcome='Passed' }) }
                $failed = [pscustomobject]@{ Summary=$fail.Summary; Cases=@([pscustomobject]@{
                    Name=$case; Id=$id; Outcome='Failed'; Message='Assert.Null() Failure: Value is not null'
                    Stack="   at $oidcMethod(IdentityClaimFailure failure) in /fixture/OpenIdConnectOAuthSecurityTests.cs:line 54"
                }) }
                if ($row -eq 'MismatchedNonce') {
                    if ((Get-MutationOutcome $oidc $passed $failed $passed) -cne 'Killed') { throw 'Missed nonce.' }
                }
                else { Reject { Get-MutationOutcome $oidc $passed $failed $passed } 'Unrelated OIDC' }
            }
            # The replay result can remain Reused. Only persisting the forbidden replacement proves the fault.
            foreach ($provider in 'Sqlite','Postgres') {
                $invariant = if ($provider -eq 'Sqlite') { 'RefreshReplay' } else { 'PostgresRefreshReplay' }
                $replay = $catalog.mutations | Where-Object invariant -eq $invariant
                $case = "SharpAccess.ProviderContractTests.$($provider)ProviderContractTests.ReusedRefreshTokenRevokesActiveFamilyMembers"
                $passed.Cases[0].Name = $failed.Cases[0].Name = $case
                $frame = 'SharpAccess.ProviderContractTests.AuthProviderContractTestBase.ReusedRefreshTokenRevokesActiveFamilyMembersCore'
                $failed.Cases[0].Stack = "   at $frame() in /fixture/AuthProviderContractTestBase.cs:line 154"
                $failed.Cases[0].Message = 'Assert.Null() Failure: Value is not null'
                if ((Get-MutationOutcome $replay $passed $failed $passed) -cne 'Killed') { throw 'Missed replay assertion.' }
                $failed.Cases[0].Stack = $failed.Cases[0].Stack.Replace('154','145')
                $failed.Cases[0].Message = 'Assert.Equal() Failure: Values differ'
                Reject { Get-MutationOutcome $replay $passed $failed $passed } 'Unexpected assertion'
            }
            $cross = $catalog.mutations | Where-Object invariant -eq 'AuthorizationFailClosed'
            $owner = 'SharpAccess.UnitTests.AttributedEndpointAuthorizationTests.TenantOwnerClaimMustMatchActiveAndRouteTenant'
            $passed.Cases[0].Name = $failed.Cases[0].Name = $owner
            $failed.Cases[0].Message = "Assert.False() Failure`nExpected: False`nActual:   True"
            $failed.Cases[0].Stack = "   at $owner() in /fixture/AttributedEndpointAuthorizationTests.cs:line 132"
            Reject { Get-MutationOutcome $cross $passed $failed $passed } 'Unexpected assertion'
            $permission = 'SharpAccess.UnitTests.AttributedEndpointAuthorizationTests.CrossScopeTenantPermissionIsBoundToRouteTenant'
            $passed.Cases[0].Name = $failed.Cases[0].Name = $permission
            $failed.Cases[0].Stack = "   at $permission() in /fixture/AttributedEndpointAuthorizationTests.cs:line 89"
            if ((Get-MutationOutcome $cross $passed $failed $passed) -cne 'Killed') { throw 'Missed Boolean assertion.' }
            $failed.Cases[0].Message = 'Assert.False() Failure: Other diagnostic'
            Reject { Get-MutationOutcome $cross $passed $failed $passed } 'Unexpected assertion'
            Reject { Get-MutationOutcome $mutation $fail $pass $pass } 'Baseline'
            Reject { Get-MutationOutcome $mutation $pass $fail $fail } 'repeat'
            foreach ($wrong in @($red.Replace('Assert.Equal()', 'System.Exception'), $red.Replace('line 39','line 40'),
                $red.Replace('Actual:   Failed','Actual:   Invalid'), $red.Replace($id,[guid]::NewGuid().ToString()),
                $red.Replace($method,'OtherTest'))) {
                $wrong | Set-Content $trx
                $unexpected = Read-TrxSummary $trx 1
                Reject { Get-MutationOutcome $mutation $pass $unexpected $pass } 'Unexpected|selection'
            }
        }

        if ($Scenario -eq 'cycle') {
            $source = Join-Path $scratch $mutation.path
            $null = New-Item -ItemType Directory -Path (Split-Path $source)
            $utf8 = [Text.UTF8Encoding]::new($true)
            $original = "first`r`n$($mutation.oldText)`r`nlast`r`n"
            [IO.File]::WriteAllText($source,$original,$utf8)
            $hash = (Get-FileHash $source).Hash
            $inputs = @{}
            $inputs[$mutation.path] = $hash
            $extra = "$scratch/duplicate.cs"
            [IO.File]::WriteAllText($extra,$original+$original)
            Reject { Set-Mutation $extra $mutation } 'anchor'
            [IO.File]::WriteAllText($extra,'missing')
            Reject { Set-Mutation $extra $mutation } 'anchor'

            # A native boundary double produces exactly one TRX per test phase and no recursive test runs.
            function Invoke-NativeProcess($FileName,$Arguments,$WorkingDirectory) {
                $changed = (Get-FileHash $source).Hash -ne $hash
                $script:calls.Add($Arguments[0])
                $code = 0
                if ($Arguments[0] -eq 'build') {
                    if ($changed -and $mode -eq 'buildFailure') { $code = 1 }
                }
                else {
                    if ('--no-build' -notin $Arguments) { throw 'Implicit build.' }
                    if ('MutationInvariant=PasswordVerification' -notin $Arguments) { throw 'Wrong filter.' }
                    $file = ($Arguments | Where-Object { $_ -like 'trx;*' }).Split('=')[-1]
                    $body = $green
                    if ($mode -eq 'wrongCase') { $body = $green.Replace($method,'OtherTest') }
                    if ($changed) {
                        if ([IO.File]::ReadAllText($source) -cne $original.Replace($mutation.oldText,$mutation.newText)) {
                            throw 'Incorrect mutation.'
                        }
                        if ($mode -ne 'survive') { $body = $red; $code = 1 }
                    }
                    $body | Set-Content (Join-Path $ctx.Directory $file)
                }
                return [pscustomobject]@{ ExitCode=$code; StandardOutput='fixture'; StandardError='' }
            }
            foreach ($mode in 'buildFailure','kill','survive','wrongCase') {
                $script:calls = [Collections.Generic.List[string]]::new()
                $ctx = @{ Snapshot=$scratch; Root=$scratch; Directory=(New-RunDirectory $scratch); Exits=@{} }
                $detail = @{}
                if ($mode -eq 'wrongCase') {
                    Reject { Invoke-OneMutation $ctx $mutation $inputs $detail } 'Unexpected baseline selection'
                    if ($calls.Count -ne 2) { throw 'Mutated after invalid baseline.' }
                    continue
                }
                if ($mode -eq 'buildFailure') {
                    Reject { Invoke-OneMutation $ctx $mutation $inputs $detail } 'mutated-build failed'
                    if ($ctx.Exits['mutated-build'] -ne 1) { throw 'Lost compiler failure.' }
                    if ($calls.Count -ne 3) { throw 'Ran test after build failure.' }
                }
                else {
                    $status = Invoke-OneMutation $ctx $mutation $inputs $detail
                    $want = if ($mode -eq 'kill') { 'Killed' } else { 'Survived' }
                    if ($status -cne $want -or ($calls -join ',') -ne 'build,test,build,test,build,test') { throw 'Phase ordering.' }
                }
                if ((Get-FileHash $source).Hash -ne $hash -or $detail.restored -ne $hash) { throw 'Lost original bytes.' }
            }
        }
        Write-Output "verified $Scenario"
        """;
}
