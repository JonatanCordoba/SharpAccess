namespace SharpAccess.Identity;

// Purpose is part of the authenticated operation. Default values have no authority.
internal enum AdmissionPurpose
{
    FirstBinding = 1,
    SignIn,
    SelfLink
}

// A tenant scope is present as a complete tuple or absent as a unit.
internal readonly record struct TenantRevisions(Guid Tenant, long Membership, long Grants, long Catalog)
{
    // Validate every tenant-local revision before this scope is used in a grant decision.
    internal bool IsValid() =>
        Tenant != Guid.Empty && Membership >= 0 && Grants >= 0 && Catalog >= 0;
}

// Trusted composition pins all routing coordinates before a credential can be verified.
internal readonly record struct AdmissionDomain(Guid Installation, Guid Realm, string Issuer, string Audience);

// A protected observation. E, H, V and the authorization generations never substitute for one another.
internal readonly record struct AdmissionState(
    AdmissionDomain Domain, HostIdentityKey Key, Guid Subject,
    long Epoch, long Host, long Security, long Grants, long Catalog, TenantRevisions? Scope)
{
    // Reject incomplete or unbounded authority names, including values introduced by default construction.
    internal bool IsValid() =>
        Domain.Installation != Guid.Empty && Subject != Guid.Empty
        && ValidName(Domain.Issuer) && ValidName(Domain.Audience)
        && ValidRevisions() && MatchesScope();

    // Limit both server-configured identifiers before comparing an incoming context.
    internal static bool ValidName(string name) =>
        name is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(name);

    // A zero generation is valid. Negative values, including partially invalid tenant tuples, are not.
    private bool ValidRevisions() =>
        Epoch >= 0 && Host >= 0 && Security >= 0 && Grants >= 0 && Catalog >= 0
        && (Scope?.IsValid() ?? true);

    // Validate the host realm and any local tenant against the already validated ADR 0022 bytes.
    // A global account still requires independent authorization for a requested tenant.
    private bool MatchesScope()
    {
        if (Key is not { HasIncarnation: true })
        {
            return false;
        }

        var encoded = Key.Encode();
        return new Guid(encoded.AsSpan(1, 16), bigEndian: true) == Domain.Realm
            && (encoded[17] == 0 || new Guid(encoded.AsSpan(18, 16), bigEndian: true) == Scope?.Tenant);
    }

    // Only an exact, live pair and unchanged authoritative tuple can pass a protected recheck.
    internal bool MatchesCurrent(AdmissionState current, SecuritySubject subject) =>
        IsValid() && this == current && subject is not null && subject.Matches(Subject, Key);

    // Overflow must abort the owning operation. No wrap or reset is a valid invalidation.
    internal static long Advance(long previous)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(previous);
        return checked(previous + 1);
    }
}

// Server challenge. Nonce identifies one spend, correlation binds the interaction, not the retry.
internal readonly record struct AdmissionChallenge(
    AdmissionState State, AdmissionPurpose Purpose, Guid Actor, Guid Nonce, Guid Correlation, DateTimeOffset Issued)
{
    // Bind the only allowed actor to the target. First use cannot imply an existing privileged actor.
    internal bool IsBound() =>
        State.IsValid() && Nonce != Guid.Empty && Correlation != Guid.Empty && Nonce != Correlation
        && Purpose switch
        {
            AdmissionPurpose.FirstBinding => Actor == Guid.Empty,
            AdmissionPurpose.SignIn or AdmissionPurpose.SelfLink => Actor == State.Subject,
            _ => false
        };

    // Subtraction avoids overflowing at extreme UTC instants. Equality at expiry is a denial.
    internal bool IsFresh(DateTimeOffset now, TimeSpan remaining)
    {
        var age = now - Issued;
        var reserve = TimeSpan.FromSeconds(2);
        return Issued != default && age >= TimeSpan.FromSeconds(-5)
            && age < TimeSpan.FromSeconds(60) - reserve && remaining >= reserve;
    }
}

// A terminal fact is meaningful only after a trusted host read under the active writer fence.
internal readonly record struct TerminalObservation(
    Guid Installation, Guid Event, Guid Subject, HostIdentityKey Key, long Revision, bool Final)
{
    // Require authoritative ordering for the exact pair. Durable event deduplication belongs to storage.
    internal bool CanRetire(AdmissionState current, SecuritySubject subject) =>
        Final && Event != Guid.Empty && current.Domain.Installation == Installation
        && current.Subject == Subject && current.Key is not null && current.Key.Equals(Key)
        && Revision > current.Host && current.MatchesCurrent(current, subject);
}
