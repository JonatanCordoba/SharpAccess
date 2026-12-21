using SharpAccess.Security;

namespace SharpAccess.Identity;

// A trusted server reads the hash and the exact corresponding host state together.
// Keep hash material out of diagnostic formatting and never accept this object from a request.
internal sealed class HostPasswordObservation(HostIdentitySnapshot snapshot, string encodedHash)
{
    // Bind successful Argon2id verification to this observation only. The host owns rehash and peppers.
    internal async ValueTask<HostIdentitySnapshot?> VerifyAsync(
        Argon2idPasswordHasher hasher, string password, CancellationToken cancellationToken)
    {
        var result = await hasher.VerifyAsync(password, encodedHash, cancellationToken).ConfigureAwait(false);
        return result is PasswordVerificationStatus.Success or PasswordVerificationStatus.SuccessNeedsRehash
            ? snapshot : null;
    }
}

// Only trusted in-process composition supplies these dependencies. A host verifier returns the snapshot
// it authenticated or null. It must perform equivalent bounded dummy work for an unknown account.
internal sealed class CredentialAuthority
{
    private readonly AdmissionDomain domain;
    private readonly Func<AdmissionChallenge, string, CancellationToken, ValueTask<HostIdentitySnapshot?>> verify;
    private readonly Func<AdmissionChallenge, CancellationToken, ValueTask<bool>> allow;
    private readonly TimeProvider clock;

    // Bind one verifier and a mandatory shared attempt limiter for the realm. Never choose from caller input.
    internal CredentialAuthority(
        AdmissionDomain domain,
        Func<AdmissionChallenge, string, CancellationToken, ValueTask<HostIdentitySnapshot?>> verifier,
        Func<AdmissionChallenge, CancellationToken, ValueTask<bool>> limiter,
        TimeProvider timeProvider)
    {
        this.domain = domain;
        verify = verifier ?? throw new ArgumentNullException(nameof(verifier));
        allow = limiter ?? throw new ArgumentNullException(nameof(limiter));
        clock = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
    }

    // Commissioned mode is assigned by construction. A host cannot relabel a trusted callback as mapped.
    private bool UsesMappedHash { get; init; }

    // Compare the complete configured realm and verification mode at startup.
    internal bool IsFor(AdmissionDomain expected, bool mapped) =>
        expected == domain && mapped == UsesMappedHash && domain.Installation != Guid.Empty && domain.Realm != Guid.Empty
        && domain.Issuer is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(domain.Issuer)
        && domain.Audience is { Length: > 0 and <= 256 } && !string.IsNullOrWhiteSpace(domain.Audience);

    // For mapped Argon2id mode the server injects validated host pepper options and a warmed dummy hash.
    // A missing account must never succeed, even when the dummy password is guessed.
    internal static CredentialAuthority Mapped(
        AdmissionDomain domain, Argon2idPasswordHasher hasher, IDummyPasswordHashProvider dummy,
        Func<HostIdentityKey, CancellationToken, ValueTask<HostPasswordObservation?>> read,
        Func<AdmissionChallenge, CancellationToken, ValueTask<bool>> limiter, TimeProvider timeProvider) =>
        new(domain, async (challenge, password, token) =>
        {
            var observation = await read(challenge.State.Key, token).ConfigureAwait(false);
            if (observation is null)
            {
                var placeholder = await dummy.GetAsync(token).ConfigureAwait(false);
                await hasher.VerifyAsync(password, placeholder, token).ConfigureAwait(false);
                return null;
            }

            return await observation.VerifyAsync(hasher, password, token).ConfigureAwait(false);
        }, limiter, timeProvider) { UsesMappedHash = true };

    // Reject foreign challenges and malformed input before dispatching the configured verifier.
    private bool Accepts(AdmissionChallenge challenge, string password) =>
        challenge.State.Domain == domain && challenge.IsBound()
        && !string.IsNullOrEmpty(password) && password.Length <= 256;

    // Only successful authentication can construct this capability. The durable spend still belongs
    // to the provider transaction. A matching comparison alone never consumes a challenge.
    internal sealed class Proof
    {
        private readonly TimeProvider clock;
        private readonly long started;

        // Keep both the original trusted challenge and the monotonic deadline across transaction waits.
        private Proof(AdmissionChallenge challenge, TimeProvider timeProvider, long start)
        {
            Challenge = challenge;
            clock = timeProvider;
            started = start;
        }

        // The consumer claims this exact nonce under the issuing installation in its security transaction.
        internal AdmissionChallenge Challenge { get; }

        // Recheck the operation, actual authoritative tuple and remaining commit budget under the fence.
        internal bool Matches(AdmissionChallenge expected, AdmissionState current, SecuritySubject subject) =>
            Challenge == expected && expected.State.MatchesCurrent(current, subject)
            && Challenge.IsFresh(clock.GetUtcNow(), TimeSpan.FromSeconds(15) - clock.GetElapsedTime(started));

        // Apply admission limits before verification. Neither a failed lookup nor a cancellation creates a proof.
        internal static async ValueTask<Proof?> AuthenticateAsync(
            CredentialAuthority authority, AdmissionChallenge challenge, string password, CancellationToken cancellationToken)
        {
            var clock = authority.clock;
            cancellationToken.ThrowIfCancellationRequested();
            if (!authority.Accepts(challenge, password))
            {
                return null;
            }

            var start = clock.GetTimestamp();
            var budget = TimeSpan.FromSeconds(15);
            using var deadline = new CancellationTokenSource(budget, clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            var token = linked.Token;
            bool confirmed;
            try
            {
                confirmed = challenge.IsFresh(clock.GetUtcNow(), budget)
                    && await authority.allow(challenge, token).AsTask().WaitAsync(token).ConfigureAwait(false)
                    && await HostIdentitySnapshot.MatchesAsync(challenge.State.Key, challenge.State.Host,
                        (_, ct) => authority.verify(challenge, password, ct), token).AsTask().WaitAsync(token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Never expose verifier diagnostics. Caller cancellation is distinguished below.
                confirmed = false;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var remaining = budget - clock.GetElapsedTime(start);
            return confirmed && !token.IsCancellationRequested && challenge.IsFresh(clock.GetUtcNow(), remaining)
                ? new Proof(challenge, clock, start) : null;
        }
    }
}
