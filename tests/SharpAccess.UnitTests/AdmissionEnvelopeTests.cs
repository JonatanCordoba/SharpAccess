using System.Security.Cryptography;
using SharpAccess.Identity;
using Xunit;

namespace SharpAccess.UnitTests;

// Independent operator and effect vectors. A valid MAC authenticates bytes only, never a successful login.
public sealed class AdmissionEnvelopeTests
{
    private static readonly Guid Installation = new("00000000-0000-0000-0000-000000000001");
    private static readonly Guid Realm = new("00000000-0000-0000-0000-000000000002");
    private static readonly Guid Incarnation = new("00000000-0000-0000-0000-000000000003");
    private static readonly Guid Subject = new("00000000-0000-0000-0000-000000000004");
    private static readonly Guid Tenant = new("00000000-0000-0000-0000-000000000005");
    private static readonly Guid Nonce = new("00000000-0000-0000-0000-000000000006");
    private static readonly Guid Operation = new("00000000-0000-0000-0000-000000000007");
    private static readonly Guid Binding = new("00000000-0000-0000-0000-000000000008");
    private static readonly AdmissionDomain Domain = new(Installation, Realm, "AB", "C");
    private static readonly HostIdentityKey Key = HostIdentityKey.Create(Realm, null, 7, Incarnation);
    private static readonly TenantRevisions Scope = new(Tenant, 6, 7, 8);
    private static readonly AdmissionState State = new(Domain, Key, Subject, 1, 2, 3, 4, 5, Scope);
    private static readonly DateTimeOffset Issued = DateTimeOffset.UnixEpoch;
    private static readonly DateTimeOffset End = Issued.AddSeconds(90);
    private static readonly AdmissionChallenge Challenge = new(State, AdmissionPurpose.SignIn, Subject, Nonce, Operation, Issued);
    private static readonly AdmissionIntent Intent = new(Installation, 1, Operation, Binding, AdmissionEvents.Issued);
    private static readonly byte[] Request = Enumerable.Repeat((byte)0x11, 32).ToArray();
    private static readonly byte[] Effect = Enumerable.Repeat((byte)0x22, 32).ToArray();

    // Hand-encoded wire vector includes key length, network UUIDs, tenant presence, proof expiry and effect.
    [Fact]
    [Trait("MutationInvariant", "EnvelopeWire")]
    public void MatchCanonicalInput()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        byte[] canonical =
            [83, 104, 97, 114, 112, 65, 99, 99, 101, 115, 115, 47, 97, 100, 109, 105, 115, 115, 105, 111, 110, 47, 114, 101, 113, 117, 101, 115, 116, 45, 101, 102, 102, 101, 99, 116, 1,
             0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 2, 65, 66, 1, 67, 1, 0, 0, 0, 0, 0, 0, 0,
             42, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 0, 2, 0, 4, 0, 0, 0, 7, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3,
             0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 4, 2, 0, 0, 0, 0, 0, 0, 0, 3, 0, 0, 0, 0, 0, 0, 0, 4, 0, 0, 0, 0, 0, 0, 0, 5, 0, 0, 0, 0, 0, 0, 0,
             1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 5, 6, 0, 0, 0, 0, 0, 0, 0, 7, 0, 0, 0, 0, 0, 0, 0, 8, 0, 0, 0, 0, 0, 0, 0,
             0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 4, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 6,
             0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 7, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 8, 0, 128, 181, 247, 245, 127, 159, 8, 0, 198, 120, 27, 246, 127, 159, 8,
             17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 17, 2, 0, 0, 0,
             34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 34, 0, 105, 90, 45, 246, 127, 159, 8];
        var expected = HMACSHA256.HashData(key, canonical);
        var record = new AdmissionEnvelope(Intent, Challenge, Request, Effect, End);
        Assert.Equal(expected, record.Protect(key)[1..]);
        Assert.Equal(1, record.Protect(key)[0]);
    }

    // Reconstruct valid alternate inputs, including tuple-preserving domain and subject changes.
    [Fact]
    [Trait("MutationInvariant", "EnvelopeScope")]
    public void BindAllCoordinates()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var tag = new AdmissionEnvelope(Intent, Challenge, Request, Effect, End).Protect(key);
        var alternatives = new[]
        {
            State with { Scope = Scope with { Membership = 1 } },
            State with { Scope = Scope with { Catalog = 1 } },
            State with { Scope = Scope with { Grants = 1 } },
            State with { Scope = Scope with { Tenant = Operation } },
            State with { Scope = null },
            State with { Host = 1 },
            State with { Security = 1 },
            State with { Grants = 1 },
            State with { Catalog = 1 },
            State with { Key = HostIdentityKey.Create(Realm, null, 7L, Incarnation) },
            State with { Key = HostIdentityKey.Create(Realm, null, 7, Tenant) },
            State with { Subject = Tenant },
            State with { Domain = Domain with { Issuer = "A", Audience = "BC" } },
            State with { Domain = Domain with { Issuer = "A" } },
            State with { Domain = Domain with { Audience = "c" } },
            State with { Domain = Domain with { Installation = Subject } },
            State with { Domain = Domain with { Realm = Tenant }, Key = HostIdentityKey.Create(Tenant, null, 7, Incarnation) },
            State with { Epoch = 0 }
        };
        foreach (var state in alternatives)
        {
            var changed = Challenge with { State = state, Actor = state.Subject };
            var intent = Intent with { Epoch = state.Epoch, Installation = state.Domain.Installation };
            Assert.False(new AdmissionEnvelope(intent, changed, Request, Effect, End).Verifies(key, tag));
        }
    }

    // A reference cannot stand in for a matching nonce, valid authority, purpose or exact version.
    [Fact]
    [Trait("MutationInvariant", "EnvelopeIdentity")]
    public void RequireConsistentReferences()
    {
        Assert.Throws<ArgumentException>(() => new AdmissionEnvelope(Intent with { Epoch = 2 }, Challenge, Request, Effect, End));
        Assert.Throws<ArgumentException>(() => new AdmissionEnvelope(Intent with { Installation = Tenant }, Challenge, Request, Effect, End));
        Assert.Throws<ArgumentException>(() => new AdmissionEnvelope(Intent with { Operation = Tenant }, Challenge, Request, Effect, End));
        Assert.Throws<ArgumentException>(() => new AdmissionEnvelope(Intent with { Binding = Nonce }, Challenge, Request, Effect, End));
        Assert.Throws<ArgumentException>(() => new AdmissionEnvelope(Intent with { Binding = Operation }, Challenge, Request, Effect, End));
        Assert.Throws<ArgumentException>(() => new AdmissionEnvelope(Intent, Challenge with { Actor = Tenant }, Request, Effect, End));
        Assert.Throws<ArgumentException>(() => new AdmissionEnvelope(Intent, Challenge with { Purpose = 0 }, Request, Effect, End));
        Assert.Throws<ArgumentException>(() => new AdmissionEnvelope(Intent, Challenge with { Issued = default }, Request, Effect, End));
        Assert.Throws<ArgumentException>(() => new AdmissionEnvelope(Intent, Challenge, Request.AsSpan(0, 31), Effect, End));
        Assert.Throws<ArgumentException>(() => new AdmissionEnvelope(Intent, Challenge, Request, new byte[33], End));
        Assert.Throws<ArgumentException>(() => new AdmissionEnvelope(Intent, Challenge, Request, Effect, Issued));
        Assert.Throws<ArgumentException>(() => new AdmissionEnvelope(Intent with { Required = AdmissionEvents.Rotated }, Challenge, Request, Effect, End));
    }

    // Initial access uses no pre-existing role. A self-link binds a different effect with no access expiry.
    [Fact]
    [Trait("MutationInvariant", "EnvelopePurpose")]
    public void SeparateEffects()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var signIn = new AdmissionEnvelope(Intent, Challenge, Request, Effect, End).Protect(key);
        var link = Intent with { Required = AdmissionEvents.Linked };
        var self = Challenge with { Purpose = AdmissionPurpose.SelfLink };
        Assert.Throws<ArgumentException>(() => new AdmissionEnvelope(link, self, Request, Effect, End));
        Assert.Throws<ArgumentException>(() => new AdmissionEnvelope(Intent, self, Request, Effect, default));
        Assert.False(new AdmissionEnvelope(link, self, Request, Effect, default).Verifies(key, signIn));
        var initial = State with { Security = 0, Grants = 0, Catalog = 0, Scope = null };
        var bind = Intent with { Required = AdmissionEvents.Issued | AdmissionEvents.Bound };
        var first = Challenge with { Purpose = AdmissionPurpose.FirstBinding, State = initial, Actor = Guid.Empty };
        var expiry = Issued.AddSeconds(60);
        Assert.Throws<ArgumentException>(() => new AdmissionEnvelope(bind, first, Request, Effect, End));
        Assert.Throws<ArgumentException>(() => new AdmissionEnvelope(bind, first with { State = State }, Request, Effect, expiry));
        Assert.False(new AdmissionEnvelope(bind, first, Request, Effect, expiry).Verifies(key, signIn));
    }

    // Sealing owns a snapshot and rejects absent key material. Repeated seals return independent tags.
    [Fact]
    [Trait("MutationInvariant", "EnvelopeKey")]
    public void RejectMissingAuthority()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var request = Request.ToArray();
        var effect = Effect.ToArray();
        var envelope = new AdmissionEnvelope(Intent, Challenge, request, effect, End);
        Assert.Throws<ArgumentException>(() => envelope.Protect(new byte[32]));
        Assert.Throws<ArgumentException>(() => envelope.Protect(key.AsSpan(0, 31)));
        Assert.Throws<ArgumentException>(() => envelope.Protect(new byte[33]));
        var original = envelope.Protect(key);
        request[0]++;
        effect[0]++;
        var copy = envelope.Protect(key);
        copy[0]++;
        Assert.Equal(original, envelope.Protect(key));
        Assert.False(new AdmissionEnvelope(Intent, Challenge, request, Effect, End).Verifies(key, original));
        Assert.False(new AdmissionEnvelope(Intent, Challenge, Request, effect, End).Verifies(key, original));
    }

    // Any tag byte, key, context lifetime or proof difference is a denial, including unknown versions.
    [Fact]
    [Trait("MutationInvariant", "EnvelopeTag")]
    public void RejectSubstitution()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var envelope = new AdmissionEnvelope(Intent, Challenge, Request, Effect, End);
        var tag = envelope.Protect(key);
        Assert.True(envelope.Verifies(key, tag));
        for (int i = 0; i < tag.Length; i++)
        {
            var copy = tag.ToArray();
            copy[i] ^= 1;
            Assert.False(envelope.Verifies(key, copy));
        }
        Assert.False(envelope.Verifies(RandomNumberGenerator.GetBytes(32), tag));
        Assert.False(envelope.Verifies(key, tag.AsSpan(0, 32)));
        Assert.False(envelope.Verifies(key, new byte[34]));
        Assert.False(new AdmissionEnvelope(Intent, Challenge, Request, Effect, End.AddTicks(1)).Verifies(key, tag));
        Assert.False(new AdmissionEnvelope(Intent, Challenge with { Nonce = Subject }, Request, Effect, End).Verifies(key, tag));
        Assert.False(new AdmissionEnvelope(Intent, Challenge with { Issued = Issued.AddTicks(1) }, Request, Effect, End).Verifies(key, tag));
        Assert.False(new AdmissionEnvelope(Intent with { Binding = Tenant }, Challenge, Request, Effect, End).Verifies(key, tag));
        var changed = Challenge with { Correlation = Subject };
        Assert.False(new AdmissionEnvelope(Intent with { Operation = Subject }, changed, Request, Effect, End).Verifies(key, tag));
    }

    // Initial readback distinguishes the only two meaningful versions and requires a complete digest.
    [Fact]
    [Trait("MutationInvariant", "FirstReadback")]
    public void RestrictReceiptReadback()
    {
        var initial = State with { Security = 0, Grants = 0, Catalog = 0, Scope = null };
        var bind = Intent with { Required = AdmissionEvents.Issued | AdmissionEvents.Bound };
        var first = Challenge with { Purpose = AdmissionPurpose.FirstBinding, State = initial, Actor = Guid.Empty };
        Assert.True(FirstBinding.CanVerify(bind, first, Effect, 0));
        Assert.True(FirstBinding.CanVerify(bind, first, Effect, 1));
        Assert.False(FirstBinding.CanVerify(bind, first, Effect, 2));
        Assert.False(FirstBinding.CanVerify(bind, first, Effect, -1));
        Assert.False(FirstBinding.CanVerify(bind, first, Effect.AsSpan(0, 31), 1));
        Assert.False(FirstBinding.CanVerify(bind, first, new byte[33], 1));
        Assert.False(FirstBinding.CanVerify(bind, first with { Actor = Subject }, Effect, 1));
        Assert.False(FirstBinding.CanVerify(Intent, first, Effect, 1));
    }
}
