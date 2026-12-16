using SharpAccess.Identity;
using Xunit;

namespace SharpAccess.UnitTests;

// ADR 0022 vectors are written independently of the codec. Each rejection targets a distinct wire rule.
public sealed class HostIdentityKeyTests
{
    private static readonly Guid Realm = new("00112233-4455-6677-8899-aabbccddeeff");
    private static readonly Guid Tenant = new("10213243-5465-7687-98a9-bacbdcedfe0f");
    private static readonly Guid Lifetime = new("fedcba98-7654-3210-0123-456789abcdef");
    private const string Header = "01" + "00112233" + "4455" + "6677" + "8899" + "aabbccddeeff";
    private const string Suffix = "01" + "fedcba98" + "7654" + "3210" + "0123" + "456789abcdef";

    // Pin UUID network order independently for the realm, identifier and incarnation.
    [Fact]
    [Trait("MutationInvariant", "HostUuid")]
    public void GuidVector()
    {
        var id = new Guid("11223344-5566-7788-99aa-bbccddeeff00");
        var key = HostIdentityKey.Create(Realm, null, id, Lifetime);
        Assert.Equal(Convert.FromHexString(Header + "00" + "01" + "0010" + "11223344" + "5566" + "7788" + "99aa" + "bbccddeeff00" + Suffix), key.Encode());
    }

    // Check signed big-endian Int32 payloads with explicit permanent non-reuse.
    [Fact]
    [Trait("MutationInvariant", "HostInt32")]
    public void Int32Vectors()
    {
        foreach (var (value, hex) in new[] { (-2, "fffffffe"), (0, "00000000"), (int.MinValue, "80000000"), (int.MaxValue, "7fffffff") })
        {
            var key = HostIdentityKey.Create(Realm, null, value, null, permanentNonReuse: true);
            Assert.Equal(Convert.FromHexString(Header + "00020004" + hex + "00"), key.Encode());
        }
    }

    // Check signed big-endian Int64 payloads independently of Int32 encoding.
    [Fact]
    [Trait("MutationInvariant", "HostInt64")]
    public void Int64Vectors()
    {
        foreach (var (value, hex) in new[] { (long.MinValue, "8000000000000000"), (-2L, "fffffffffffffffe"),
            (0L, "0000000000000000"), (long.MaxValue, "7fffffffffffffff") })
        {
            var key = HostIdentityKey.Create(Realm, null, value, Lifetime);
            Assert.Equal(Convert.FromHexString(Header + "00030008" + hex + Suffix), key.Encode());
        }
    }

    // Tenant scope contributes its own UUID and text length counts bytes.
    [Fact]
    [Trait("MutationInvariant", "HostTenant")]
    public void TenantVector()
    {
        var key = HostIdentityKey.Create(Realm, Tenant, "é", Lifetime);
        Assert.Equal(Convert.FromHexString(Header + "01" + "10213243" + "5465" + "7687" + "98a9" + "bacbdcedfe0f" + "04" + "0002" + "c3a9" + Suffix), key.Encode());
    }

    // Unknown tags must fail even when the remainder has a valid layout.
    [Fact]
    [Trait("MutationInvariant", "HostHeader")]
    public void HeaderTags()
    {
        foreach (int offset in new[] { 0, 17, 18, 22 })
        {
            var bytes = Convert.FromHexString(Header + "0004000141" + Suffix);
            bytes[offset] = 0xff;
            Assert.ThrowsAny<ArgumentException>(() => HostIdentityKey.Decode(bytes));
        }
    }

    // A mode byte cannot establish the authority to omit incarnation.
    [Fact]
    [Trait("MutationInvariant", "HostPolicy")]
    public void RejectImplicitExemption()
    {
        byte[] bytes = Convert.FromHexString(Header + "000400014100");
        Assert.ThrowsAny<ArgumentException>(() => HostIdentityKey.Decode(bytes));
    }

    // Check every omission and malformed width without relying on round trips.
    [Fact]
    public void RejectInvalidLengths()
    {
        var bytes = HostIdentityKey.Create(Realm, Tenant, "a", Lifetime).Encode();
        for (int i = 0; i < bytes.Length; i++)
        {
            Assert.ThrowsAny<ArgumentException>(() => HostIdentityKey.Decode(bytes.AsSpan(0, i)));
        }

        Assert.ThrowsAny<ArgumentException>(() => HostIdentityKey.Decode([.. bytes, 0]));
        Assert.ThrowsAny<ArgumentException>(() => HostIdentityKey.Decode(new byte[311]));
        foreach (string fields in new[] { "01000101", "02000101", "03000400000000", "040000", "04ffff41", "04000241",
            "040101" + new string('4', 514) })
        {
            var bad = Convert.FromHexString(Header + "00" + fields + Suffix);
            Assert.ThrowsAny<ArgumentException>(() => HostIdentityKey.Decode(bad));
        }
    }

    // Reject zero realm, tenant, identifier and incarnation both on creation and on the wire.
    [Fact]
    [Trait("MutationInvariant", "HostZero")]
    public void RejectZeroUuids()
    {
        foreach (int offset in new[] { 1, 18, 37, 54 })
        {
            byte[] bytes = HostIdentityKey.Create(Realm, Tenant, Realm, Lifetime).Encode();
            Array.Clear(bytes, offset, 16);
            Assert.ThrowsAny<ArgumentException>(() => HostIdentityKey.Decode(bytes));
        }

        Assert.ThrowsAny<ArgumentException>(() => HostIdentityKey.Create(Guid.Empty, null, 1, Lifetime));
        Assert.ThrowsAny<ArgumentException>(() => HostIdentityKey.Create(Realm, Guid.Empty, 1, Lifetime));
        Assert.ThrowsAny<ArgumentException>(() => HostIdentityKey.Create(Realm, null, Guid.Empty, Lifetime));
        Assert.ThrowsAny<ArgumentException>(() => HostIdentityKey.Create(Realm, null, 1, Guid.Empty));
    }

    // Disallow overlong sequences, surrogates, out-of-range scalars, stray continuations and embedded NUL.
    [Fact]
    [Trait("MutationInvariant", "HostUtf8")]
    public void RejectInvalidText()
    {
        foreach (string data in new[] { "0002c080", "0003eda080", "0004f4908080", "000180", "0002e282", "0003410042" })
        {
            var malformed = Convert.FromHexString(Header + "0004" + data + Suffix);
            Assert.ThrowsAny<ArgumentException>(() => HostIdentityKey.Decode(malformed));
        }
    }

    // No coercion or fallback replacement is permitted at the typed boundary.
    [Fact]
    public void RejectInvalidValues()
    {
        foreach (object value in new object[] { null!, 1u, (short)1, "", "a\0b", "\ud800", "\udc00", new string('x', 257), new string('é', 129) })
        {
            Assert.ThrowsAny<ArgumentException>(() => HostIdentityKey.Create(Realm, null, value, Lifetime));
        }

        Assert.ThrowsAny<ArgumentException>(() => HostIdentityKey.Create(Realm, null, 0, null));
        Assert.ThrowsAny<ArgumentException>(() => HostIdentityKey.Create(Realm, null, 0, Lifetime, permanentNonReuse: true));
        var key = HostIdentityKey.Create(Realm, null, 1, Lifetime);
        Assert.ThrowsAny<ArgumentException>(() => HostIdentityKey.Decode(key.Encode(), permanentNonReuse: true));
    }

    // Exercise both size limits, literal BOM, whitespace and distinct Unicode spellings.
    [Fact]
    public void BoundariesAndTextAreExact()
    {
        var min = HostIdentityKey.Create(Realm, null, " ", null, permanentNonReuse: true);
        Assert.Equal(23, min.Encode().Length);
        Assert.Equal(min, HostIdentityKey.Decode(min.Encode(), permanentNonReuse: true));
        var max = HostIdentityKey.Create(Realm, Tenant, new string('é', 128), Lifetime);
        Assert.Equal(310, max.Encode().Length);
        Assert.Equal(new byte[] { 1, 0 }, max.Encode()[35..37]);
        Assert.Equal(max, HostIdentityKey.Decode(max.Encode()));
        foreach (var (text, hex) in new[] { (" A ", "204120"), (" a ", "206120"), ("é", "c3a9"), ("e\u0301", "65cc81"),
            ("\ufeff", "efbbbf"), ("\U0001f600", "f09f9880") })
        {
            var key = HostIdentityKey.Create(Realm, null, text, Lifetime);
            Assert.Equal(Convert.FromHexString(hex), key.Encode()[21..^17]);
            Assert.Equal(key.Encode(), HostIdentityKey.Decode(key.Encode()).Encode());
        }
    }

    // Equal-looking values in different realms, scopes, types or lifetimes remain distinct.
    [Fact]
    [Trait("MutationInvariant", "HostEquality")]
    public void CompareAllFields()
    {
        var key = HostIdentityKey.Create(Realm, null, 1, Lifetime);
        foreach (var other in new[] { HostIdentityKey.Create(Tenant, null, 1, Lifetime),
            HostIdentityKey.Create(Realm, Tenant, 1, Lifetime), HostIdentityKey.Create(Realm, null, 1L, Lifetime),
            HostIdentityKey.Create(Realm, null, "1", Lifetime), HostIdentityKey.Create(Realm, null, 2, Lifetime),
            HostIdentityKey.Create(Realm, null, 1, Tenant), HostIdentityKey.Create(Realm, null, 1, null, true) })
        {
            Assert.False(key.Equals(other));
        }
    }

    // Object equality must dispatch through full value equality and reject other types.
    [Fact]
    [Trait("MutationInvariant", "HostObject")]
    public void ObjectComparison()
    {
        var key = HostIdentityKey.Create(Realm, Tenant, "A", Lifetime);
        Assert.False(key.Equals((object)HostIdentityKey.Create(Realm, Tenant, "a", Lifetime)));
        Assert.True(key.Equals((object)HostIdentityKey.Decode(key.Encode())));
        Assert.False(key.Equals((object)"A"));
        Assert.False(key.Equals(null));
    }

    // Pin the entire hash input without assuming a stable hash across processes or collision freedom.
    [Fact]
    [Trait("MutationInvariant", "HostHash")]
    public void EqualHashInput()
    {
        byte[] input = Convert.FromHexString(Header + "00020004fffffffe00");
        var key = HostIdentityKey.Decode(input, true);
        HashCode reference = new();
        reference.AddBytes(input);
        Assert.Equal(reference.ToHashCode(), key.GetHashCode());
        Assert.Equal(key.GetHashCode(), HostIdentityKey.Create(Realm, null, -2, null, true).GetHashCode());
    }

    // Neither the input array nor returned bytes may mutate an existing identity.
    [Fact]
    [Trait("MutationInvariant", "HostOwnership")]
    public void NoWritableAliases()
    {
        byte[] expected = Convert.FromHexString(Header + "0004000141" + Suffix);
        byte[] buffer = expected.ToArray();
        var key = HostIdentityKey.Decode(buffer);
        Array.Clear(buffer);
        Array.Clear(key.Encode());
        Assert.Equal(expected, key.Encode());
    }
}
