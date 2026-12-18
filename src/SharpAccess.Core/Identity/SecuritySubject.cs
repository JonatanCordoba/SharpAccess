namespace SharpAccess.Identity;

// One immutable candidate binding. Neither a matching pair nor a new candidate establishes authority.
internal sealed class SecuritySubject
{
    // Generate the subject independently of the account. Admission still requires proof and history checks.
    internal SecuritySubject(HostIdentityKey key)
    {
        if (key is null || !key.HasIncarnation)
        {
            throw new ArgumentException("An incarnation-bearing host identity is required.", nameof(key));
        }

        Id = Guid.NewGuid();
        Key = key;
    }

    // A tombstone preserves both identifiers and cannot be constructed for a different lifetime.
    private SecuritySubject(SecuritySubject original)
    {
        Id = original.Id;
        Key = original.Key;
        IsRetired = true;
    }

    // The independent subject identifier survives retirement.
    internal Guid Id { get; }

    // Keep the immutable, complete ADR 0022 value including its incarnation.
    internal HostIdentityKey Key { get; }

    // Terminal state for this binding, independent of host availability.
    internal bool IsRetired { get; }

    // Check consistency only. ADR 0023 revalidation remains a separate requirement.
    internal bool Matches(Guid expectedId, HostIdentityKey expectedKey) =>
        !IsRetired && Identifies(expectedId, expectedKey);

    // Apply an already verified terminal fact to its exact target. Repeated delivery is harmless.
    internal SecuritySubject Retire(Guid expectedId, HostIdentityKey expectedKey)
    {
        if (!Identifies(expectedId, expectedKey))
        {
            throw new InvalidOperationException("Retirement target does not match the subject binding.");
        }

        return IsRetired ? this : new SecuritySubject(this);
    }

    // Neither the locator alone nor a matching security identifier can substitute for the full pair.
    private bool Identifies(Guid expectedId, HostIdentityKey expectedKey) =>
        Id == expectedId && Key.Equals(expectedKey);
}
