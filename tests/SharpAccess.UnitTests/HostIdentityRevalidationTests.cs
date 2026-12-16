using SharpAccess.Identity;
using Xunit;

namespace SharpAccess.UnitTests;

// Synthetic host observations. No fixture here proves a host transaction or confers a principal.
public sealed class HostIdentityRevalidationTests
{
    private static readonly Guid Realm = new("00112233-4455-6677-8899-aabbccddeeff");
    private static readonly Guid Tenant = new("10213243-5465-7687-98a9-bacbdcedfe0f");
    private static readonly Guid Lifetime = new("fedcba98-7654-3210-0123-456789abcdef");
    private static readonly HostIdentityKey Key = HostIdentityKey.Create(Realm, Tenant, 7, Lifetime);

    // Match equal, independently constructed keys through a genuinely asynchronous resolver.
    [Theory]
    [InlineData(0L)]
    [InlineData(42L)]
    [InlineData(long.MaxValue)]
    public async Task ExactIdentity(long revision)
    {
        var bytes = Key.Encode();
        var observed = HostIdentityKey.Decode(bytes);
        var snapshot = new HostIdentitySnapshot(observed, revision, true, true, true, false);
        Array.Clear(bytes);
        Array.Clear(observed.Encode());

        bool matches = await HostIdentitySnapshot.MatchesAsync(Key, revision, async (_, _) =>
        {
            await Task.Yield();
            return snapshot;
        }, CancellationToken.None);

        Assert.True(matches);
        Assert.NotSame(Key, observed);
        Assert.Equal(Key, observed);
    }

    // A changed realm, scope, tenant, type, value or reused identifier must invalidate the old proof.
    [Fact]
    [Trait("MutationInvariant", "LifecycleKey")]
    public async Task RejectDifferentIdentity()
    {
        HostIdentityKey[] others =
        [
            HostIdentityKey.Create(Tenant, Tenant, 7, Lifetime),
            HostIdentityKey.Create(Realm, null, 7, Lifetime),
            HostIdentityKey.Create(Realm, Realm, 7, Lifetime),
            HostIdentityKey.Create(Realm, Tenant, 7L, Lifetime),
            HostIdentityKey.Create(Realm, Tenant, 8, Lifetime),
            HostIdentityKey.Create(Realm, Tenant, 7, Realm),
            HostIdentityKey.Create(Realm, Tenant, 7, null, permanentNonReuse: true),
            null!
        ];
        foreach (var other in others)
        {
            var answer = new HostIdentitySnapshot(other, 2, true, true, true, false);
            bool match = await HostIdentitySnapshot.MatchesAsync(Key, 2, (_, _) => new(answer), CancellationToken.None);
            Assert.False(match);
        }
    }

    // A valid codec mode without an incarnation is never an approved host integration.
    [Fact]
    [Trait("MutationInvariant", "LifecycleIncarnation")]
    public async Task RequireIncarnation()
    {
        var key = HostIdentityKey.Create(Realm, Tenant, 7, null, permanentNonReuse: true);
        var answer = new HostIdentitySnapshot(key, 0, true, true, true, false);
        bool match = await HostIdentitySnapshot.MatchesAsync(key, 0, (_, _) => new(answer), CancellationToken.None);
        Assert.False(match);
        Assert.False(key.HasIncarnation);
        Assert.True(Key.HasIncarnation);
    }

    // Each unsafe flag alone suffices, including the contradictory active and deleted pair.
    [Fact]
    [Trait("MutationInvariant", "LifecycleState")]
    public async Task RejectUnsafeState()
    {
        HostIdentitySnapshot[] answers =
        [
            new(Key, 2, false, true, true, false),
            new(Key, 2, true, false, true, false),
            new(Key, 2, true, true, false, false),
            new(Key, 2, true, true, true, true),
            new(Key, 2, true, false, false, true)
        ];
        foreach (var answer in answers)
        {
            bool match = await HostIdentitySnapshot.MatchesAsync(Key, 2, (_, _) => new(answer), CancellationToken.None);
            Assert.False(match);
        }
    }

    // The green flags can all recover after credential rotation or disable and reactivation.
    // Neither those advances nor a host rollback may match the earlier revision.
    [Fact]
    [Trait("MutationInvariant", "LifecycleRevision")]
    public async Task RejectChangedRevision()
    {
        foreach (long actual in new[] { 3L, 4L, 1L, -1L, long.MinValue, long.MaxValue })
        {
            var answer = new HostIdentitySnapshot(Key, actual, true, true, true, false);
            bool match = await HostIdentitySnapshot.MatchesAsync(Key, 2, (_, _) => new(answer), CancellationToken.None);
            Assert.False(match);
        }
    }

    // Even two equal negative revisions are invalid. Never consult the host for invalid expectations.
    [Fact]
    [Trait("MutationInvariant", "LifecycleNegative")]
    public async Task RejectNegativeExpectation()
    {
        foreach (long revision in new[] { -1L, long.MinValue })
        {
            bool called = false;
            bool match = await HostIdentitySnapshot.MatchesAsync(Key, revision, (_, _) =>
            {
                called = true;
                return new(new HostIdentitySnapshot(Key, revision, true, true, true, false));
            }, CancellationToken.None);
            Assert.False(match);
            Assert.False(called);
        }
    }

    // A resolver cannot supply the missing expected identity. No implicit resolver may be selected.
    [Fact]
    public async Task RequireExplicitInputs()
    {
        bool called = false;
        Assert.False(await HostIdentitySnapshot.MatchesAsync(null!, 1, (_, _) =>
        {
            called = true;
            return default;
        }, CancellationToken.None));
        Assert.False(called);
        Assert.False(await HostIdentitySnapshot.MatchesAsync(Key, 1, null!, CancellationToken.None));
    }

    // An absent account yields no snapshot, including after deletion.
    [Fact]
    [Trait("MutationInvariant", "LifecycleMissing")]
    public async Task RejectMissing()
    {
        bool match = await HostIdentitySnapshot.MatchesAsync(Key, 0, (_, _) => default, CancellationToken.None);
        Assert.False(match);
    }

    // Exception details, even a foreign cancellation, cannot become caller-facing data.
    [Fact]
    [Trait("MutationInvariant", "LifecycleFailure")]
    public async Task RejectFaults()
    {
        foreach (Exception failure in new Exception[]
        {
            new InvalidOperationException("private synthetic detail"),
            new TimeoutException(),
            new OperationCanceledException(new CancellationToken(true))
        })
        {
            bool match = await HostIdentitySnapshot.MatchesAsync(Key, 1,
                (_, _) => ValueTask.FromException<HostIdentitySnapshot?>(failure), CancellationToken.None);
            Assert.False(match);
        }

        Assert.False(await HostIdentitySnapshot.MatchesAsync(Key, 1,
            (_, _) => throw new InvalidOperationException(), CancellationToken.None));
    }

    // No dispatch after cancellation, even if the resolver would otherwise return a valid identity.
    [Fact]
    [Trait("MutationInvariant", "LifecyclePreCancel")]
    public async Task CancelBeforeDispatch()
    {
        var token = new CancellationToken(true);
        bool called = false;
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            HostIdentitySnapshot.MatchesAsync(Key, 2, (_, _) =>
            {
                called = true;
                return default;
            }, token).AsTask());
        Assert.False(called);
        Assert.Equal(token, error.CancellationToken);
    }

    // Observe the actual lookup arguments outside the exception-sanitizing boundary.
    [Fact]
    [Trait("MutationInvariant", "LifecycleToken")]
    public async Task ForwardLookup()
    {
        using var source = new CancellationTokenSource();
        CancellationToken forwarded = default;
        HostIdentityKey? requested = null;
        var answer = new HostIdentitySnapshot(Key, 2, true, true, true, false);
        bool match = await HostIdentitySnapshot.MatchesAsync(Key, 2, (key, token) =>
        {
            forwarded = token;
            requested = key;
            return new(answer);
        }, source.Token);
        Assert.Equal(source.Token, forwarded);
        Assert.Same(Key, requested);
        Assert.True(match);
    }

    // A resolver ignoring cancellation cannot convert it into either a match or ordinary denial.
    [Fact]
    [Trait("MutationInvariant", "LifecyclePostCancel")]
    public async Task CancelDuringDispatch()
    {
        using var source = new CancellationTokenSource();
        var answer = new HostIdentitySnapshot(Key, 2, true, true, true, false);
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            HostIdentitySnapshot.MatchesAsync(Key, 2, (_, _) =>
            {
                source.Cancel();
                return new(answer);
            }, source.Token).AsTask());
        Assert.Equal(source.Token, error.CancellationToken);
    }

    // Caller cancellation wins even if the resolver throws a different exception containing private data.
    [Fact]
    public async Task CancelDuringFault()
    {
        using var source = new CancellationTokenSource();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            HostIdentitySnapshot.MatchesAsync(Key, 2, (_, _) =>
            {
                source.Cancel();
                throw new InvalidOperationException("private synthetic detail");
            }, source.Token).AsTask());
        Assert.Equal(source.Token, error.CancellationToken);
        Assert.Null(error.InnerException);
    }

    // An earlier match produces only a boolean. The next call must consult the host again.
    [Fact]
    public async Task MatchGrantsNoReusableAuthority()
    {
        var answer = new HostIdentitySnapshot(Key, 2, true, true, true, false);
        Assert.True(await HostIdentitySnapshot.MatchesAsync(Key, 2, (_, _) => new(answer), CancellationToken.None));
        Assert.False(await HostIdentitySnapshot.MatchesAsync(Key, 2, (_, _) => default, CancellationToken.None));
        Assert.Equal(typeof(HostIdentitySnapshot).FullName, answer.ToString());
        Assert.All(typeof(HostIdentitySnapshot).GetFields(
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance),
            field => Assert.True(field.IsInitOnly));
    }
}
