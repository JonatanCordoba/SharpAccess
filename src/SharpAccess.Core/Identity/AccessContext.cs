using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;

namespace SharpAccess.Identity;

// A purpose-specific reference for access contexts only. Keep the complete immutable tuple server-side.
internal sealed class AccessContext
{
    private static readonly SearchValues<char> Alphabet =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_");
    private readonly string reference;
    private readonly AdmissionState state;
    private readonly DateTimeOffset expires;

    // Bind a fresh 256-bit handle to one valid state. Never store a caller-selected handle.
    internal AccessContext(AdmissionState state, DateTimeOffset expires)
    {
        if (!state.IsValid() || expires == default)
        {
            throw new ArgumentException("Invalid access context.");
        }

        this.state = state;
        this.expires = expires;
        reference = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    }

    // A signer may include only the opaque handle in addition to the mandatory scoped subject claims.
    internal string Reference => reference;

    // Commit only the digest of this server-generated reference. A prepared context cannot be
    // redirected to another authority tuple or stored with a different expiry.
    internal byte[] DigestFor(AdmissionState expected, DateTimeOffset until)
    {
        if (expected != state || until != expires)
        {
            throw new InvalidOperationException("Context binding changed.");
        }

        return SHA256.HashData(Base64Url.DecodeFromChars(reference));
    }

    // Reject padding, alternate encodings and overlong inputs before an indexed lookup.
    internal static bool IsCanonical(string value)
    {
        // With 256 bits the last sextet has exactly two unused low bits.
        return value is { Length: 43 }
            && !value.AsSpan().ContainsAnyExcept(Alphabet)
            && "AEIMQUYcgkosw048".Contains(value[^1]);
    }

    // The authoritative state must come from a new protected read on each use, including tenant policy.
    internal bool Matches(string value, DateTimeOffset now, AdmissionState current, SecuritySubject subject) =>
        now < expires && value == reference && state.MatchesCurrent(current, subject);
}
