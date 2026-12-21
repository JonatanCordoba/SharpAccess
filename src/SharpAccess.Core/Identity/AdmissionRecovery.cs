namespace SharpAccess.Identity;

// Only these outcomes may be considered for an interrupted admission. None permits bearer delivery.
internal enum AdmissionResolution
{
    Hold,
    Quarantine,
    Aborted,
    InvalidateSubject,
    AlreadyInvalidated
}

// Stable operation slots are distinct from the mutable security effects they attest.
[Flags]
internal enum AdmissionEvents
{
    None = 0,
    Bound = 1,
    Issued = 2,
    Rotated = 4,
    Linked = 8,
    Invalidated = 16
}

// Independent evidence about the selected primary. Absence alone never establishes noncommit.
internal readonly record struct RecoveryFence(
    Guid Installation, long Epoch, bool CurrentPrimary, bool WriterExcluded, bool HistoryIntact)
{
    // A previous epoch or an unavailable witness cannot authorize a decision on a restored copy.
    internal bool Covers(Guid installation, long epoch) =>
        CurrentPrimary && WriterExcluded && HistoryIntact
        && Installation != Guid.Empty && Installation == installation && Epoch >= 0 && Epoch == epoch;

    // Require drained writers and loss reconciliation before selecting a new generation.
    internal long NextEpoch(Guid installation, long expectedEpoch, bool reconciled)
    {
        if (!reconciled || !Covers(installation, expectedEpoch))
        {
            throw new InvalidOperationException("Recovery barrier incomplete.");
        }

        return AdmissionState.Advance(expectedEpoch);
    }
}

// Only the immutable reference belongs in independent discovery storage. The protected binding must
// identify the complete original operation, including subject, nonce, scope, request and generations.
internal readonly record struct AdmissionIntent(
    Guid Installation, long Epoch, Guid Operation, Guid Binding, AdmissionEvents Required)
{
    // Whitelist the exact event sets for issuance, first binding, rotation and a credential step-up link.
    internal bool IsValid() =>
        Installation != Guid.Empty && Epoch >= 0 && Operation != Guid.Empty && Binding != Guid.Empty
        && Operation != Binding && ValidEvents(Required);

    // Additional slot combinations require separate review before they can be interpreted as complete.
    private static bool ValidEvents(AdmissionEvents events) =>
        events is AdmissionEvents.Issued or AdmissionEvents.Rotated or AdmissionEvents.Linked
        || events == (AdmissionEvents.Bound | AdmissionEvents.Issued);

    // Classify protected readback after a recovery claimant has serialized against the old writer.
    // Only a proven abort may release an attempt for separate reauthorization. Never return old tokens.
    internal AdmissionResolution Resolve(RecoveryFence fence, AdmissionReceipt? receipt, bool abortProven)
    {
        if (!IsValid())
        {
            return AdmissionResolution.Quarantine;
        }

        if (!fence.Covers(Installation, Epoch))
        {
            return AdmissionResolution.Hold;
        }

        if (receipt is not { } applied)
        {
            return abortProven ? AdmissionResolution.Aborted : AdmissionResolution.Hold;
        }

        return abortProven || applied.Intent != this
            ? AdmissionResolution.Quarantine : applied.Classify();
    }
}

// Readback must be produced from the exact receipt, counted canonical audit rows and subject state
// in one protected observation. Duplicate slots or missing effect evidence invalidate the receipt.
internal readonly record struct AdmissionReceipt(
    AdmissionIntent Intent, AdmissionEvents Observed, int EventCount, bool EffectsVerified,
    long SecurityAtCommit, long? InvalidatedAt)
{
    // Detect incomplete or contradictory history. A lost link decision always requires adjudication.
    internal AdmissionResolution Classify()
    {
        if (!Intent.IsValid() || !EffectsVerified || SecurityAtCommit < 0 || Intent.Required == AdmissionEvents.Linked)
        {
            return AdmissionResolution.Quarantine;
        }

        var expected = Intent.Required;
        if (InvalidatedAt.HasValue)
        {
            expected |= AdmissionEvents.Invalidated;
        }

        if (Observed != expected || EventCount != System.Numerics.BitOperations.PopCount((uint)expected))
        {
            return AdmissionResolution.Quarantine;
        }

        return InvalidationStatus();
    }

    // Never schedule a second compensation or treat unrelated version equality as revocation.
    private AdmissionResolution InvalidationStatus()
    {
        if (InvalidatedAt is long version)
        {
            return version > SecurityAtCommit
                ? AdmissionResolution.AlreadyInvalidated : AdmissionResolution.Quarantine;
        }

        return SecurityAtCommit == long.MaxValue
            ? AdmissionResolution.Quarantine : AdmissionResolution.InvalidateSubject;
    }
}
