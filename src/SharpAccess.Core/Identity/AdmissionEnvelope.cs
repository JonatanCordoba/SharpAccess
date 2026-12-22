using System.Security.Cryptography;
using System.Text;

namespace SharpAccess.Identity;

// Canonical synthetic witness input, never a bearer capability. Only trusted composition may seal
// a verified request. Recovery rebuilds the same bytes from independent observations of the effects.
internal sealed class AdmissionEnvelope
{
    private const byte Version = 1;
    private readonly byte[] canonical;

    // Snapshot bounded, non-secret request and effect digests. Access uses the handle digest and
    // expiry, link uses the intended link digest with no context. No raw token or password belongs here.
    internal AdmissionEnvelope(AdmissionIntent intent, AdmissionChallenge challenge,
        ReadOnlySpan<byte> request, ReadOnlySpan<byte> effect, DateTimeOffset expires)
    {
        if (request.Length != 32 || effect.Length != 32 || challenge.Issued == default
            || !ExpectedEffect(intent, challenge, expires) || !Matches(intent, challenge))
        {
            throw new ArgumentException("Inconsistent admission envelope.");
        }

        // BinaryWriter uses little-endian integers and 7-bit byte lengths for strict UTF-8 strings.
        // UUIDs and the embedded ADR 0022 key retain their network byte order. Times are UTC ticks.
        using var stream = new MemoryStream(2304);
        using var writer = new BinaryWriter(stream, new UTF8Encoding(false, true));
        writer.Write("SharpAccess/admission/request-effect"u8);
        writer.Write(Version);
        WriteState(writer, challenge.State);
        writer.Write(challenge.Actor.ToByteArray(true));
        writer.Write((int)challenge.Purpose);
        writer.Write(challenge.Nonce.ToByteArray(true));
        writer.Write(challenge.Correlation.ToByteArray(true));
        writer.Write(intent.Binding.ToByteArray(true));
        writer.Write(challenge.Issued.UtcTicks);
        writer.Write(challenge.Issued.AddSeconds(60).UtcTicks);
        writer.Write(request);
        writer.Write((int)intent.Required);
        writer.Write(effect);
        writer.Write(expires.UtcTicks);
        canonical = stream.ToArray();
    }

    // A structurally valid discovery reference still has to describe exactly this challenge.
    private static bool Matches(AdmissionIntent intent, AdmissionChallenge challenge) =>
        intent.IsValid() && challenge.IsBound() && intent.Installation == challenge.State.Domain.Installation
        && intent.Epoch == challenge.State.Epoch && intent.Operation == challenge.Correlation
        && intent.Binding != challenge.Nonce;

    // This version supports access-only issuance and a separate self-link, never refresh or grants.
    // The first-binding profile has a fixed lifetime and must not generalize its zero revisions.
    private static bool ExpectedEffect(AdmissionIntent intent, AdmissionChallenge challenge, DateTimeOffset expires) =>
        challenge.Purpose switch
        {
            AdmissionPurpose.FirstBinding => challenge.IsBound() && FirstBinding.Matches(intent, challenge)
                && expires == challenge.Issued.AddSeconds(60),
            AdmissionPurpose.SignIn => intent.Required == AdmissionEvents.Issued && expires > challenge.Issued,
            AdmissionPurpose.SelfLink => intent.Required == AdmissionEvents.Linked && expires == default,
            _ => false
        };

    // Include every authority coordinate, with an explicit presence byte for the complete tenant tuple.
    private static void WriteState(BinaryWriter writer, AdmissionState state)
    {
        writer.Write(state.Domain.Installation.ToByteArray(true));
        writer.Write(state.Domain.Realm.ToByteArray(true));
        writer.Write(state.Domain.Issuer);
        writer.Write(state.Domain.Audience);
        writer.Write(state.Epoch);
        var key = state.Key.Encode();
        writer.Write((ushort)key.Length);
        writer.Write(key);
        writer.Write(state.Subject.ToByteArray(true));
        writer.Write(state.Host);
        writer.Write(state.Security);
        writer.Write(state.Grants);
        writer.Write(state.Catalog);
        writer.Write(state.Scope.HasValue);
        if (state.Scope is { } tenant)
        {
            writer.Write(tenant.Tenant.ToByteArray(true));
            writer.Write(tenant.Membership);
            writer.Write(tenant.Grants);
            writer.Write(tenant.Catalog);
        }
    }

    // Only the synthetic operator supplies a dedicated, independently retained random 256-bit key.
    // Tag format is a version byte followed by the complete MAC. Never retain the key on the envelope.
    internal byte[] Protect(ReadOnlySpan<byte> witnessKey)
    {
        if (witnessKey.Length != 32 || !witnessKey.ContainsAnyExcept((byte)0))
        {
            throw new ArgumentException("Missing witness key.");
        }

        var tag = new byte[33];
        tag[0] = Version;
        HMACSHA256.HashData(witnessKey, canonical, tag.AsSpan(1));
        return tag;
    }

    // Reject malformed formats and compare the complete tag, including the commissioned format.
    internal bool Verifies(ReadOnlySpan<byte> witnessKey, ReadOnlySpan<byte> tag) =>
        tag.Length == 33 && CryptographicOperations.FixedTimeEquals(Protect(witnessKey), tag);
}
