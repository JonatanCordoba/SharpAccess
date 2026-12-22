using Microsoft.Extensions.Options;
using SharpAccess.Identity;
using SharpAccess.Security;
using Xunit;
using Proof = SharpAccess.Identity.CredentialAuthority.Proof;

namespace SharpAccess.UnitTests;

// Independent synthetic observations for the internal candidate. No registry or host behavior is assumed.
public sealed class AdmissionTests
{
    private static readonly Guid Installation = new("13452233-4455-6677-8899-aabbccddeeff");
    private static readonly Guid Realm = new("fd776655-4433-2211-1234-001100110011");
    private static readonly Guid Tenant = new("ab001122-3344-5566-7788-990011223344");
    private static readonly Guid Incarnation = new("02020202-0101-0101-1111-222222222222");
    private static readonly AdmissionDomain Domain = new(Installation, Realm, "https://host.invalid", "test-client");
    private static readonly HostIdentityKey Key = HostIdentityKey.Create(Realm, Tenant, 7, Incarnation);
    private static readonly SecuritySubject Subject = new(Key);
    private static readonly TenantRevisions TenantState = new(Tenant, 6, 7, 8);
    private static readonly AdmissionState State = new(Domain, Key, Subject.Id, 1, 2, 3, 4, 5, TenantState);
    private static readonly HostIdentitySnapshot Live = new(Key, 2, true, true, true, false);
    private static readonly DateTimeOffset Instant = DateTimeOffset.FromUnixTimeSeconds(1900000000);

    // Pinned identities and bounded authority names are mandatory even on default-constructed values.
    [Fact]
    [Trait("MutationInvariant", "AdmissionDomain")]
    public void RequireDomain()
    {
        Assert.False((State with { Domain = Domain with { Installation = Guid.Empty } }).IsValid());
        Assert.False((State with { Subject = Guid.Empty }).IsValid());
        Assert.False((State with { Domain = Domain with { Issuer = " " } }).IsValid());
        Assert.False((State with { Domain = Domain with { Audience = null! } }).IsValid());
        Assert.False((State with { Domain = Domain with { Audience = new string('x', 257) } }).IsValid());
        Assert.False((State with { Domain = Domain with { Issuer = new string('x', 257) } }).IsValid());
        Assert.False((State with { Domain = Domain with { Audience = " " } }).IsValid());
        Assert.False(default(AdmissionState).IsValid());
        Assert.True(State.IsValid());
    }

    // Each signed generation is checked independently. Zero remains valid.
    [Fact]
    [Trait("MutationInvariant", "AdmissionRevisions")]
    public void RejectNegativeCounters()
    {
        Assert.False((State with { Scope = TenantState with { Grants = -1 } }).IsValid());
        Assert.False((State with { Scope = TenantState with { Catalog = -1 } }).IsValid());
        Assert.False((State with { Scope = TenantState with { Membership = -1 } }).IsValid());
        Assert.False((State with { Epoch = -1 }).IsValid());
        Assert.False((State with { Security = -1 }).IsValid());
        Assert.False((State with { Host = -1 }).IsValid());
        Assert.False((State with { Grants = -1 }).IsValid());
        Assert.False((State with { Catalog = -1 }).IsValid());
        Assert.True((State with { Host = 0, Security = 0, Epoch = 0, Catalog = 0, Grants = 0 }).IsValid());
    }

    // An account in a tenant cannot escape into a different scope, even in the same realm.
    [Fact]
    [Trait("MutationInvariant", "AdmissionScope")]
    public void RequireExactScope()
    {
        Assert.False((State with { Scope = TenantState with { Tenant = Realm } }).IsValid());
        Assert.False((State with { Scope = null }).IsValid());
        Assert.False((State with { Scope = TenantState with { Tenant = Guid.Empty } }).IsValid());
        Assert.False((State with { Domain = Domain with { Realm = Tenant } }).IsValid());
        Assert.False((State with { Key = null! }).IsValid());
        Assert.False((State with { Key = HostIdentityKey.Create(Realm, Tenant, 7, null, true) }).IsValid());
        var global = State with { Key = HostIdentityKey.Create(Realm, null, 7, Incarnation) };
        Assert.True(global.IsValid());
        Assert.True((global with { Scope = null }).IsValid());
    }

    // Only a current pair and exact full tuple may match, including all policy generations.
    [Fact]
    [Trait("MutationInvariant", "AdmissionCurrent")]
    public void RejectChangedAuthority()
    {
        Assert.False(State.MatchesCurrent(State with { Epoch = 2 }, Subject));
        Assert.False(State.MatchesCurrent(State with { Security = 4 }, Subject));
        Assert.False(State.MatchesCurrent(State with { Host = 3 }, Subject));
        Assert.False(State.MatchesCurrent(State with { Host = 1 }, Subject));
        Assert.False(State.MatchesCurrent(State with { Grants = 5 }, Subject));
        Assert.False(State.MatchesCurrent(State with { Catalog = 6 }, Subject));
        Assert.False(State.MatchesCurrent(State with { Scope = TenantState with { Catalog = 9 } }, Subject));
        Assert.False(State.MatchesCurrent(State with { Scope = TenantState with { Membership = 7 } }, Subject));
        Assert.False(State.MatchesCurrent(State with { Scope = TenantState with { Grants = 8 } }, Subject));
        Assert.False(State.MatchesCurrent(State with { Domain = Domain with { Audience = "another" } }, Subject));
        Assert.False(State.MatchesCurrent(State with { Domain = Domain with { Issuer = "another" } }, Subject));
        Assert.False(State.MatchesCurrent(State, null!));
        Assert.False(State.MatchesCurrent(State, Subject.Retire(Subject.Id, Key)));
        Assert.False(State.MatchesCurrent(State, new SecuritySubject(Key)));
        Assert.False(default(AdmissionState).MatchesCurrent(default, Subject));
        Assert.True(State.MatchesCurrent(State, Subject));
    }

    // Advancement has a last legal increment and no rollover.
    [Fact]
    [Trait("MutationInvariant", "AdmissionOverflow")]
    public void RejectOverflow()
    {
        Assert.Throws<OverflowException>(() => AdmissionState.Advance(long.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => AdmissionState.Advance(-1));
        Assert.Equal(long.MaxValue, AdmissionState.Advance(long.MaxValue - 1));
        Assert.Equal(1, AdmissionState.Advance(0));
    }

    // Only the exact existing actor can request a step-up. First use has no existing actor.
    [Fact]
    [Trait("MutationInvariant", "AdmissionPurpose")]
    public void RejectActorSubstitution()
    {
        var link = new AdmissionChallenge(State, AdmissionPurpose.SelfLink, Subject.Id, Realm, Tenant, Instant);
        Assert.False((link with { Actor = Tenant }).IsBound());
        Assert.False((link with { Nonce = Tenant }).IsBound());
        Assert.False((link with { Nonce = Guid.Empty }).IsBound());
        Assert.False((link with { Correlation = Guid.Empty }).IsBound());
        Assert.False((link with { Purpose = 0 }).IsBound());
        Assert.False((link with { Purpose = AdmissionPurpose.FirstBinding }).IsBound());
        Assert.False((link with { State = default }).IsBound());
        Assert.True((link with { Purpose = AdmissionPurpose.FirstBinding, Actor = Guid.Empty }).IsBound());
        Assert.True(link.IsBound());
    }

    // Use explicit UTC instants. Even a valid proof must leave reserve for commit.
    [Fact]
    [Trait("MutationInvariant", "AdmissionFresh")]
    public void RequireCommitReserve()
    {
        var challenge = new AdmissionChallenge(State, AdmissionPurpose.SignIn, Subject.Id, Realm, Tenant, Instant);
        var budget = TimeSpan.FromSeconds(2);
        Assert.False(challenge.IsFresh(Instant.AddSeconds(58), budget));
        Assert.False(challenge.IsFresh(Instant.AddSeconds(60), budget));
        Assert.False(challenge.IsFresh(Instant.AddSeconds(-5).AddTicks(-1), budget));
        Assert.False(challenge.IsFresh(Instant, budget - TimeSpan.FromTicks(1)));
        Assert.False(default(AdmissionChallenge).IsFresh(Instant, budget));
        Assert.True(challenge.IsFresh(Instant.AddSeconds(-5), budget));
        Assert.True(challenge.IsFresh(Instant.AddSeconds(58).AddTicks(-1), budget));
    }

    // A terminal event needs an advancing ordered revision and the current exact pair.
    [Fact]
    [Trait("MutationInvariant", "AdmissionTerminal")]
    public void RequireFinality()
    {
        var deletion = new TerminalObservation(Installation, Guid.NewGuid(), Subject.Id, Key, 3, true);
        Assert.False((deletion with { Revision = 2 }).CanRetire(State, Subject));
        Assert.False((deletion with { Final = false }).CanRetire(State, Subject));
        Assert.False((deletion with { Event = Guid.Empty }).CanRetire(State, Subject));
        Assert.False((deletion with { Installation = Realm }).CanRetire(State, Subject));
        Assert.False((deletion with { Subject = Tenant }).CanRetire(State, Subject));
        Assert.False((deletion with { Key = null! }).CanRetire(State, Subject));
        Assert.False(deletion.CanRetire(State with { Key = null! }, Subject));
        Assert.False(deletion.CanRetire(State, Subject.Retire(Subject.Id, Key)));
        Assert.True(deletion.CanRetire(State, Subject));
    }

    // Independent canonical and malformed inputs exercise the fixed-width access handle parser.
    [Fact]
    [Trait("MutationInvariant", "AdmissionEncoding")]
    public void RejectAlias()
    {
        string text = new('A', 43);
        Assert.False(AccessContext.IsCanonical(text[..42] + "B"));
        Assert.False(AccessContext.IsCanonical(text + "="));
        Assert.False(AccessContext.IsCanonical(null!));
        Assert.False(AccessContext.IsCanonical(new string('*', 43)));
        Assert.True(AccessContext.IsCanonical(text));
    }

    // An access handle is independent of both subject and other sessions.
    [Fact]
    [Trait("MutationInvariant", "AdmissionHandle")]
    public void UniqueHandles()
    {
        var first = new AccessContext(State, Instant);
        var second = new AccessContext(State, Instant);
        Assert.NotEqual(first.Reference, second.Reference);
        Assert.True(AccessContext.IsCanonical(first.Reference));
        Assert.Throws<ArgumentException>(() => new AccessContext(default, Instant));
        Assert.Throws<ArgumentException>(() => new AccessContext(State, default));
    }

    // Matching requires a fresh online observation. Expiry is exclusive.
    [Fact]
    [Trait("MutationInvariant", "AdmissionExpiry")]
    public void DenyExpiredContext()
    {
        var access = new AccessContext(State, Instant);
        var handle = access.Reference;
        Assert.False(access.Matches(handle, Instant, State, Subject));
        Assert.False(access.Matches(handle, Instant.AddTicks(-1), State with { Security = 4 }, Subject));
        Assert.False(access.Matches("other", Instant.AddTicks(-1), State, Subject));
        Assert.True(access.Matches(handle, Instant.AddTicks(-1), State, Subject));
    }

    // A wrong password must not return the real observation. The source hash remains host-owned.
    [Fact]
    [Trait("MutationInvariant", "AdmissionArgon")]
    public async Task RequireCredential()
    {
        var options = TestOptions.Create();
        var hasher = new Argon2idPasswordHasher(Options.Create(options));
        var encoded = await hasher.HashAsync("Correct-Test-Word-913!");
        var mapped = new HostPasswordObservation(Live, encoded);
        Assert.Null(await mapped.VerifyAsync(hasher, "Wrong-Test-Word-911!", default));
        Assert.Same(Live, await mapped.VerifyAsync(hasher, "Correct-Test-Word-913!", default));
        options.Passwords.Peppers.Remove(options.Passwords.CurrentPepperVersion);
        Assert.Null(await mapped.VerifyAsync(hasher, "Correct-Test-Word-913!", default));
    }

    // Mapped mode checks the actual credential and never authorizes a missing account.
    [Fact]
    [Trait("MutationInvariant", "AdmissionMapped")]
    public async Task MappedRequiresPassword()
    {
        var hasher = new Argon2idPasswordHasher(Options.Create(TestOptions.Create()));
        var dummy = new DummyPasswordHashProvider(hasher);
        await dummy.InitializeAsync();
        var encoded = await hasher.HashAsync("Mapped-Example-Secret-57!");
        HostPasswordObservation? mapped = new(Live, encoded);
        var challenge = new AdmissionChallenge(State, AdmissionPurpose.SignIn, Subject.Id,
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var gate = CredentialAuthority.Mapped(Domain, hasher, dummy,
            (_, _) => ValueTask.FromResult<HostPasswordObservation?>(mapped), (_, _) => ValueTask.FromResult(true), TimeProvider.System);
        Assert.Null(await Proof.AuthenticateAsync(gate, challenge, "invalid", default));
        Assert.NotNull(await Proof.AuthenticateAsync(gate, challenge, "Mapped-Example-Secret-57!", default));
        mapped = null;
        Assert.Null(await Proof.AuthenticateAsync(gate, challenge, "Mapped-Example-Secret-57!", default));
    }

    // A credential cannot switch installation before invoking the trusted server verifier.
    [Fact]
    [Trait("MutationInvariant", "AdmissionRouting")]
    public async Task RequirePinnedAuthority()
    {
        int attempts = 0;
        var gate = new CredentialAuthority(Domain, (_, _, _) => ValueTask.FromResult<HostIdentitySnapshot?>(Live),
            (_, _) => ValueTask.FromResult(++attempts > 0), TimeProvider.System);
        var challenge = new AdmissionChallenge(State, AdmissionPurpose.SignIn, Subject.Id,
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var foreign = challenge with { State = State with { Domain = Domain with { Installation = Realm } } };
        Assert.Null(await Proof.AuthenticateAsync(gate, foreign, "example", default));
        Assert.Null(await Proof.AuthenticateAsync(gate, challenge with { Purpose = 0 }, "example", default));
        Assert.Null(await Proof.AuthenticateAsync(gate, challenge, "", default));
        Assert.Null(await Proof.AuthenticateAsync(gate, challenge, new string('q', 257), default));
        Assert.Null(await Proof.AuthenticateAsync(gate, challenge with { Issued = Instant.AddYears(-40) }, "example", default));
        Assert.Equal(0, attempts);
    }

    // Rejection by the shared limiter prevents verifier dispatch. Loss of the limiter also denies.
    [Fact]
    [Trait("MutationInvariant", "AdmissionThrottle")]
    public async Task DenyThrottled()
    {
        int calls = 0;
        var challenge = new AdmissionChallenge(State, AdmissionPurpose.SignIn, Subject.Id,
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var gate = new CredentialAuthority(Domain,
            (_, _, _) => ValueTask.FromResult<HostIdentitySnapshot?>(++calls > 0 ? Live : null),
            (_, _) => ValueTask.FromResult(false), TimeProvider.System);
        Assert.Null(await Proof.AuthenticateAsync(gate, challenge, "example", default));
        Assert.Equal(0, calls);
        var failed = new CredentialAuthority(Domain, (_, _, _) => ValueTask.FromResult<HostIdentitySnapshot?>(Live),
            (_, _) => throw new InvalidOperationException(), TimeProvider.System);
        Assert.Null(await Proof.AuthenticateAsync(failed, challenge, "example", default));
    }

    // The server verifier must attest the exact revision, identity and eligible state or reject.
    [Fact]
    [Trait("MutationInvariant", "AdmissionVerified")]
    public async Task RejectUnverified()
    {
        HostIdentitySnapshot? observed = null;
        var challenge = new AdmissionChallenge(State, AdmissionPurpose.SignIn, Subject.Id,
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var gate = new CredentialAuthority(Domain, (_, _, _) => ValueTask.FromResult(observed),
            (_, _) => ValueTask.FromResult(true), TimeProvider.System);
        Assert.Null(await Proof.AuthenticateAsync(gate, challenge, "example", default));
        observed = new HostIdentitySnapshot(Key, 1, true, true, true, false);
        Assert.Null(await Proof.AuthenticateAsync(gate, challenge, "example", default));
        observed = new HostIdentitySnapshot(Key, 2, true, false, true, false);
        Assert.Null(await Proof.AuthenticateAsync(gate, challenge, "example", default));
        var failed = new CredentialAuthority(Domain, (_, _, _) => throw new InvalidOperationException(),
            (_, _) => ValueTask.FromResult(true), TimeProvider.System);
        Assert.Null(await Proof.AuthenticateAsync(failed, challenge, "example", default));
    }

    // A valid observation remains bound to the interaction and cannot be upgraded to a step-up.
    [Fact]
    [Trait("MutationInvariant", "AdmissionChallengeBinding")]
    public async Task DenyRepurposedProof()
    {
        var challenge = new AdmissionChallenge(State, AdmissionPurpose.SignIn, Subject.Id,
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var gate = new CredentialAuthority(Domain, (_, _, _) => ValueTask.FromResult<HostIdentitySnapshot?>(Live),
            (_, _) => ValueTask.FromResult(true), TimeProvider.System);
        var proof = await Proof.AuthenticateAsync(gate, challenge, "example", default);
        Assert.NotNull(proof);
        Assert.False(proof.Matches(challenge with { Purpose = AdmissionPurpose.SelfLink }, State, Subject));
        Assert.False(proof.Matches(challenge with { Actor = Realm }, State, Subject));
        Assert.False(proof.Matches(challenge with { Nonce = Realm }, State, Subject));
        Assert.False(proof.Matches(challenge with { Correlation = Guid.NewGuid() }, State, Subject));
        Assert.False(proof.Matches(challenge, State with { Host = 3 }, Subject));
        Assert.Equal(challenge, proof.Challenge);
        Assert.True(proof.Matches(challenge, State, Subject));
    }

    // Preserve caller cancellation even when an in-process verifier returns success after cancellation.
    [Fact]
    [Trait("MutationInvariant", "AdmissionCancel")]
    public async Task HonorCancellation()
    {
        using var canceled = new CancellationTokenSource();
        var gate = new CredentialAuthority(Domain, (_, _, _) =>
        {
            canceled.Cancel();
            return ValueTask.FromResult<HostIdentitySnapshot?>(Live);
        }, (_, _) => ValueTask.FromResult(true), TimeProvider.System);
        var challenge = new AdmissionChallenge(State, AdmissionPurpose.SignIn, Subject.Id,
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await Proof.AuthenticateAsync(gate, challenge, "example", canceled.Token));
        Assert.Equal(canceled.Token, ex.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await Proof.AuthenticateAsync(gate, challenge, "example", canceled.Token));
    }

    // Required authority dependencies have no fallback or default construction.
    [Fact]
    [Trait("MutationInvariant", "AdmissionDependencies")]
    public void RejectMissingAuthority()
    {
        Assert.Throws<ArgumentNullException>(() => new CredentialAuthority(Domain, null!, (_, _) => default, TimeProvider.System));
        Assert.Throws<ArgumentNullException>(() => new CredentialAuthority(Domain, (_, _, _) => default, null!, null!));
        Assert.Throws<ArgumentNullException>(() => new CredentialAuthority(Domain, (_, _, _) => default, (_, _) => default, null!));
    }

    // A correctly scoped credential still needs bounded, nonblank issuer and audience values.
    [Fact]
    [Trait("MutationInvariant", "AdmissionNames")]
    public void DenyBlankIssuer()
    {
        var empty = State with { Domain = Domain with { Issuer = "  " } };
        Assert.False(empty.IsValid());
        Assert.True((State with { Domain = Domain with { Audience = new string('a', 256) } }).IsValid());
    }

    // Host revision validation must be independent of tenant-local counters.
    [Fact]
    [Trait("MutationInvariant", "AdmissionHostFloor")]
    public void DenyNegativeHostRevision()
    {
        var negative = State with { Host = -1 };
        Assert.False(negative.IsValid());
    }

    // The preparation digest commits to a single reference under its original tuple and lifetime.
    [Fact]
    [Trait("MutationInvariant", "ContextDigest")]
    public void PreventContextRetargeting()
    {
        var context = new AccessContext(State, Instant);
        var bytes = System.Buffers.Text.Base64Url.DecodeFromChars(context.Reference);
        var digest = System.Security.Cryptography.SHA256.HashData(bytes);
        Assert.Equal(digest, context.DigestFor(State, Instant));
        Assert.Throws<InvalidOperationException>(() => context.DigestFor(State, Instant.AddTicks(1)));
        Assert.Throws<InvalidOperationException>(() => context.DigestFor(State with { Host = 3 }, Instant));
        Assert.Throws<InvalidOperationException>(() => context.DigestFor(State with { Scope = null }, Instant));
    }
}
