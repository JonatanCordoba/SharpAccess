using SharpAccess.Identity;
using Xunit;

namespace SharpAccess.UnitTests;

// Pure association checks. No candidate in these vectors is registered or authenticated.
public sealed class SecuritySubjectTests
{
    private static readonly Guid Realm = new("00112233-4455-6677-8899-aabbccddeeff");
    private static readonly Guid Tenant = new("ffeeddcc-bbaa-9988-7766-554433221100");
    private static readonly Guid First = new("00000000-0000-0000-0000-000000000100");
    private static readonly Guid Next = new("00000000-0000-0000-0000-000000000200");
    private static readonly HostIdentityKey Account = HostIdentityKey.Create(Realm, Tenant, 7, First);
    private static readonly HostIdentityKey Successor = HostIdentityKey.Create(Realm, Tenant, 7, Next);

    // Candidate creation cannot substitute a caller's account UUID or repeat a deterministic derivation.
    [Fact]
    [Trait("MutationInvariant", "SubjectGeneration")]
    public void IndependentCandidates()
    {
        var key = HostIdentityKey.Create(Realm, null, Tenant, First);
        var first = new SecuritySubject(key);
        var second = new SecuritySubject(key);
        Assert.NotEqual(Guid.Empty, first.Id);
        Assert.NotEqual(Tenant, first.Id);
        Assert.NotEqual(first.Id, second.Id);
        Assert.True(first.Matches(first.Id, key));
    }

    // A missing identity fails at construction, including when nullable annotations are bypassed.
    [Fact]
    [Trait("MutationInvariant", "SubjectMissing")]
    public void RejectMissingKey()
    {
        Assert.Throws<ArgumentException>(() => new SecuritySubject(null!));
    }

    // The decoder's explicit permanent non-reuse mode remains ineligible for a subject.
    [Fact]
    [Trait("MutationInvariant", "SubjectLifetime")]
    public void RejectMissingIncarnation()
    {
        var legacy = HostIdentityKey.Create(Realm, Tenant, 7, null, permanentNonReuse: true);
        Assert.Throws<ArgumentException>(() => new SecuritySubject(legacy));
    }

    // Compare with independent RFC-order bytes and preserve the trailing zero in the incarnation.
    [Fact]
    public void MatchExactWireIdentity()
    {
        var bytes = Convert.FromHexString("01" + "00112233" + "4455" + "6677" + "8899" + "aabbccddeeff" + "01"
            + "ffeeddcc" + "bbaa" + "9988" + "7766" + "554433221100" + "02" + "0004" + "00000007" + "01" + "00000000" + "0000" + "0000" + "0000" + "000000000100");
        var subject = new SecuritySubject(HostIdentityKey.Decode(bytes));
        Array.Clear(bytes);
        Array.Clear(subject.Key.Encode());
        Assert.Equal(Account, subject.Key);
        Assert.True(subject.Matches(subject.Id, Account));
        Assert.False(subject.IsRetired);
    }

    // Check the shortest and longest eligible encodings and opaque payloads without coercion.
    [Fact]
    public void PreserveTypedPayloads()
    {
        foreach (var value in new object[] { "x", new string('z', 256), "é", int.MinValue, long.MinValue, long.MaxValue, Tenant })
        {
            Guid? tenant = value is "x" ? null : Tenant;
            var key = HostIdentityKey.Create(Realm, tenant, value, First);
            var subject = new SecuritySubject(key);
            Assert.True(subject.Matches(subject.Id, HostIdentityKey.Decode(key.Encode())));
        }

        var composed = new SecuritySubject(HostIdentityKey.Create(Realm, Tenant, "é", First));
        Assert.False(composed.Matches(composed.Id, HostIdentityKey.Create(Realm, Tenant, "e\u0301", First)));
    }

    // A forward identity lookup cannot excuse a missing or contradictory reverse subject reference.
    [Fact]
    [Trait("MutationInvariant", "SubjectReverse")]
    public void RejectDifferentSubject()
    {
        var subject = new SecuritySubject(Account);
        Assert.False(subject.Matches(Guid.Empty, Account));
        Assert.False(subject.Matches(new SecuritySubject(Account).Id, Account));
    }

    // Vary every coordinate independently and then recover the original pair without a state transition.
    [Fact]
    [Trait("MutationInvariant", "SubjectBinding")]
    public void RejectDifferentIdentity()
    {
        var subject = new SecuritySubject(Account);
        Assert.False(subject.Matches(subject.Id, Successor));
        Assert.False(subject.Matches(subject.Id, null!));
        Assert.False(subject.Matches(subject.Id, HostIdentityKey.Create(Next, Tenant, 7, First)));
        Assert.False(subject.Matches(subject.Id, HostIdentityKey.Create(Realm, null, 7, First)));
        Assert.False(subject.Matches(subject.Id, HostIdentityKey.Create(Realm, Next, 7, First)));
        Assert.False(subject.Matches(subject.Id, HostIdentityKey.Create(Realm, Tenant, 7L, First)));
        Assert.False(subject.Matches(subject.Id, HostIdentityKey.Create(Realm, Tenant, 8, First)));
        Assert.False(subject.Matches(subject.Id, HostIdentityKey.Create(Realm, Tenant, 7, null, true)));
        Assert.True(subject.Matches(subject.Id, Account));
    }

    // The prior value is immutable. The terminal value retains its identity even on repeated delivery.
    [Fact]
    [Trait("MutationInvariant", "SubjectTerminal")]
    public void PreserveTombstone()
    {
        var subject = new SecuritySubject(Account);
        var retired = subject.Retire(subject.Id, HostIdentityKey.Decode(Account.Encode()));
        Assert.Equal(subject.Id, retired.Id);
        Assert.Equal(Account, retired.Key);
        Assert.False(retired.Matches(subject.Id, Account));
        Assert.True(retired.IsRetired);
        Assert.Same(retired, retired.Retire(subject.Id, Account));
        Assert.True(subject.Matches(subject.Id, Account));
    }

    // The first retirement cannot issue a replacement identifier, even for the same host key.
    [Fact]
    [Trait("MutationInvariant", "SubjectContinuity")]
    public void RetainSubjectIdentifier()
    {
        var subject = new SecuritySubject(Successor);
        var retired = subject.Retire(subject.Id, Successor);
        Assert.Equal(subject.Id, retired.Id);
    }

    // Re-presenting the complete old pair cannot match a tombstone.
    [Fact]
    [Trait("MutationInvariant", "SubjectRevival")]
    public void RejectRetiredPair()
    {
        var subject = new SecuritySubject(Account);
        var retired = subject.Retire(subject.Id, Account);
        Assert.False(retired.Matches(subject.Id, Account));
        Assert.False(retired.Matches(subject.Id, Successor));
    }

    // A delayed deletion, mismatched pointer or absent target cannot retire a replacement account.
    [Fact]
    [Trait("MutationInvariant", "SubjectTarget")]
    public void RejectStaleRetirement()
    {
        var old = new SecuritySubject(Account);
        var retired = old.Retire(old.Id, Account);
        var current = new SecuritySubject(Successor);
        Assert.Throws<InvalidOperationException>(() => current.Retire(old.Id, Account));
        Assert.Throws<InvalidOperationException>(() => current.Retire(current.Id, Account));
        Assert.Throws<InvalidOperationException>(() => current.Retire(old.Id, Successor));
        Assert.Throws<InvalidOperationException>(() => current.Retire(Guid.Empty, Successor));
        Assert.Throws<InvalidOperationException>(() => current.Retire(current.Id, null!));
        Assert.Throws<InvalidOperationException>(() => retired.Retire(old.Id, Successor));
        Assert.NotEqual(old.Id, current.Id);
        Assert.False(current.Matches(old.Id, Successor));
        Assert.True(current.Matches(current.Id, Successor));
    }
}
