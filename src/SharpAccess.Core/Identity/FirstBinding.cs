namespace SharpAccess.Identity;

// Admission has no implicit authorization. Providers must additionally recheck proof, generation,
// lifetime and host eligibility under a native transaction, then commit the unique effect and audit.
internal static class FirstBinding
{
    // Bind independent discovery to one challenge and the initial authority tuple only.
    internal static bool Matches(AdmissionIntent intent, AdmissionChallenge challenge)
    {
        var state = challenge.State;
        return intent.IsValid() && intent.Installation == state.Domain.Installation
            && intent.Epoch == state.Epoch && intent.Operation == challenge.Correlation
            && intent.Binding != challenge.Nonce && intent.Required == (AdmissionEvents.Bound | AdmissionEvents.Issued)
            && challenge.Purpose == AdmissionPurpose.FirstBinding
            && IsInitialScope(state);
    }

    // No role or membership is established by first use. Only a tenant-local key may pin a tenant.
    private static bool IsInitialScope(AdmissionState state)
    {
        return state.Security == 0 && state.Grants == 0 && state.Catalog == 0
            && state.Scope.HasValue == (state.Key.Encode()[17] == 1)
            && state.Scope == (state.Scope is { } local ? new TenantRevisions(local.Tenant, 0, 0, 0) : null);
    }

    // Accept only an original issue or its single compensation. This precheck grants no authority
    // without the independently authenticated claim and the exact native row and slot comparison.
    internal static bool CanVerify(AdmissionIntent intent, AdmissionChallenge challenge,
        ReadOnlySpan<byte> digest, long version) =>
        challenge.IsBound() && Matches(intent, challenge) && digest.Length == 32 && version is 0 or 1;
}
