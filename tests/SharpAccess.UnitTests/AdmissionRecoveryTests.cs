using SharpAccess.Identity;
using Xunit;

namespace SharpAccess.UnitTests;

// Evidence vectors for interrupted candidate operations. No synthetic value establishes durability.
public sealed class AdmissionRecoveryTests
{
    private static readonly Guid Installation = new("47e81e81-a325-414d-99be-5aeeca9950a0");
    private static readonly Guid Operation = new("2e110c9f-d9c1-40c0-98cd-dc4b9132dba3");
    private static readonly Guid Binding = new("c16ef730-825e-4977-a680-cc7ce2517636");
    private static readonly AdmissionIntent Intent = new(Installation, 7, Operation, Binding, AdmissionEvents.Issued);
    private static readonly RecoveryFence Fence = new(Installation, 7, true, true, true);
    private static readonly AdmissionReceipt Applied = new(Intent, AdmissionEvents.Issued, 1, true, 12, null);

    // The old writer may still commit even when the currently visible result is empty.
    [Fact]
    [Trait("MutationInvariant", "RecoveryFence")]
    public void HoldOnUnfencedSource()
    {
        Assert.Equal(AdmissionResolution.Hold, Intent.Resolve(Fence with { WriterExcluded = false }, null, true));
        Assert.Equal(AdmissionResolution.Hold, Intent.Resolve(Fence with { HistoryIntact = false }, Applied, false));
        Assert.Equal(AdmissionResolution.Hold, Intent.Resolve(Fence with { CurrentPrimary = false }, Applied, false));
        Assert.Equal(AdmissionResolution.Hold, Intent.Resolve(Fence with { Installation = Binding }, Applied, false));
        Assert.Equal(AdmissionResolution.Hold, Intent.Resolve(Fence with { Epoch = 6 }, Applied, false));
        Assert.Equal(AdmissionResolution.Hold, Intent.Resolve(Fence with { Epoch = 8 }, Applied, false));
        Assert.False((Fence with { Installation = Guid.Empty }).Covers(Guid.Empty, 7));
        Assert.False((Fence with { Epoch = -1 }).Covers(Installation, -1));
    }

    // No epoch increase can replace loss reconciliation or rescue a stale generation.
    [Fact]
    [Trait("MutationInvariant", "RecoveryEpoch")]
    public void RequireReconciledHistory()
    {
        Assert.Throws<InvalidOperationException>(() => Fence.NextEpoch(Installation, 7, false));
        Assert.Throws<InvalidOperationException>(() => Fence.NextEpoch(Installation, 6, true));
        Assert.Throws<OverflowException>(() => (Fence with { Epoch = long.MaxValue }).NextEpoch(Installation, long.MaxValue, true));
        Assert.Equal(8, Fence.NextEpoch(Installation, 7, true));
    }

    // Discovery references and operation identities have separate uniqueness domains.
    [Fact]
    [Trait("MutationInvariant", "RecoveryReference")]
    public void RejectMalformedIntent()
    {
        Assert.False((Intent with { Binding = Operation }).IsValid());
        Assert.False((Intent with { Installation = Guid.Empty }).IsValid());
        Assert.False((Intent with { Operation = Guid.Empty }).IsValid());
        Assert.False((Intent with { Binding = Guid.Empty }).IsValid());
        Assert.False((Intent with { Epoch = -1 }).IsValid());
        Assert.Equal(AdmissionResolution.Quarantine, default(AdmissionIntent).Resolve(Fence, null, true));
    }

    // Require exactly the event slots of the declared operation, including first binding plus issue.
    [Fact]
    [Trait("MutationInvariant", "RecoverySlots")]
    public void DenyUndeclaredEventCombinations()
    {
        Assert.False((Intent with { Required = AdmissionEvents.Bound }).IsValid());
        Assert.False((Intent with { Required = AdmissionEvents.None }).IsValid());
        Assert.False((Intent with { Required = (AdmissionEvents)64 }).IsValid());
        Assert.False((Intent with { Required = AdmissionEvents.Rotated | AdmissionEvents.Linked }).IsValid());
        Assert.True((Intent with { Required = AdmissionEvents.Rotated }).IsValid());
        var first = Intent with { Required = AdmissionEvents.Issued | AdmissionEvents.Bound };
        var receipt = Applied with { Intent = first, Observed = first.Required, EventCount = 2 };
        Assert.Equal(AdmissionResolution.InvalidateSubject, first.Resolve(Fence, receipt, false));
        var link = Intent with { Required = AdmissionEvents.Linked };
        Assert.Equal(AdmissionResolution.Quarantine, link.Resolve(Fence, Applied with
        {
            Intent = link, Observed = AdmissionEvents.Linked
        }, false));
    }

    // Matching operation ID is insufficient evidence. An abort and a receipt are contradictory.
    [Fact]
    [Trait("MutationInvariant", "RecoveryIntent")]
    public void RequireExactBinding()
    {
        var different = Intent with { Binding = Installation };
        Assert.Equal(AdmissionResolution.Quarantine, Intent.Resolve(Fence, Applied with { Intent = different }, false));
        Assert.Equal(AdmissionResolution.Quarantine, Intent.Resolve(Fence, Applied, true));
        Assert.Equal(AdmissionResolution.InvalidateSubject, Intent.Resolve(Fence, Applied, false));
    }

    // An authoritative negative receipt read still requires proof of abort.
    [Fact]
    [Trait("MutationInvariant", "RecoveryAbsent")]
    public void NeverRetryOnAbsence()
    {
        Assert.Equal(AdmissionResolution.Hold, Intent.Resolve(Fence, null, false));
        Assert.Equal(AdmissionResolution.Aborted, Intent.Resolve(Fence, null, true));
    }

    // Neither an incomplete event set nor a duplicate event is a valid receipt.
    [Fact]
    [Trait("MutationInvariant", "RecoveryAudit")]
    public void CheckExactAudit()
    {
        Assert.Equal(AdmissionResolution.Quarantine, (Applied with { EventCount = 2 }).Classify());
        Assert.Equal(AdmissionResolution.Quarantine, (Applied with { Observed = AdmissionEvents.Rotated }).Classify());
        Assert.Equal(AdmissionResolution.Quarantine, (Applied with { Observed = AdmissionEvents.None }).Classify());
        Assert.Equal(AdmissionResolution.Quarantine, (Applied with { SecurityAtCommit = -1 }).Classify());
        Assert.Equal(AdmissionResolution.Quarantine, (Applied with { SecurityAtCommit = long.MaxValue }).Classify());
        Assert.Equal(AdmissionResolution.Quarantine, (Applied with { EffectsVerified = false }).Classify());
        Assert.Equal(AdmissionResolution.Quarantine, default(AdmissionReceipt).Classify());
    }

    // Compensation is complete only with an independent event and strictly advanced security revision.
    [Fact]
    [Trait("MutationInvariant", "RecoveryCompensation")]
    public void RequireAuditedInvalidation()
    {
        var receipt = Applied with { InvalidatedAt = 12, Observed = AdmissionEvents.Issued | AdmissionEvents.Invalidated, EventCount = 2 };
        Assert.Equal(AdmissionResolution.Quarantine, Intent.Resolve(Fence, receipt, false));
        Assert.Equal(AdmissionResolution.Quarantine, Intent.Resolve(Fence, Applied with { InvalidatedAt = 13 }, false));
        Assert.Equal(AdmissionResolution.AlreadyInvalidated, Intent.Resolve(Fence, receipt with { InvalidatedAt = 13 }, false));
    }
}
