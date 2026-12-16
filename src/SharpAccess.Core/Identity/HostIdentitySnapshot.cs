namespace SharpAccess.Identity;

// One host observation. Immutable data only, with no credential or permission attached.
internal sealed class HostIdentitySnapshot
{
    private readonly HostIdentityKey key;
    private readonly long hostRevision;
    private readonly bool unique;
    private readonly bool active;
    private readonly bool verified;
    private readonly bool deleted;

    // Retain the immutable key and copy the host's claims, including inconsistent answers for rejection.
    internal HostIdentitySnapshot(HostIdentityKey key, long hostRevision, bool unique, bool active, bool verified, bool deleted)
    {
        this.key = key;
        this.hostRevision = hostRevision;
        this.unique = unique;
        this.active = active;
        this.verified = verified;
        this.deleted = deleted;
    }

    // Only trusted server composition supplies the resolver. A match revalidates one prior observation,
    // never a credential or permission. The host must guarantee freshness and atomic revision updates.
    internal static async ValueTask<bool> MatchesAsync(
        HostIdentityKey expectedKey,
        long expectedHostRevision,
        Func<HostIdentityKey, CancellationToken, ValueTask<HostIdentitySnapshot?>> trustedResolver,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (expectedKey is null || !expectedKey.HasIncarnation || expectedHostRevision < 0 || trustedResolver is null)
        {
            return false;
        }

        HostIdentitySnapshot? snapshot;
        try
        {
            snapshot = await trustedResolver(expectedKey, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Resolver diagnostics may contain personal data. Only caller cancellation escapes.
            snapshot = null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return snapshot is not null && snapshot.Matches(expectedKey, expectedHostRevision);
    }

    // The expected revision is already nonnegative. Exact equality excludes both rollback and advancement.
    private bool Matches(HostIdentityKey expectedKey, long expectedHostRevision) =>
        unique && active && verified && !deleted
        && expectedKey.Equals(key) && hostRevision == expectedHostRevision;
}
