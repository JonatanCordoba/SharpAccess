using System.Buffers.Text;
using System.Security.Cryptography;
using Npgsql;
using SharpAccess.Identity;

namespace SharpAccess.Postgres.Admission;

// A first binding has no pre-existing authority. Persist its initial access-only context without
// creating a host identity, granting membership, or returning any bearer material to a client.
internal static class PostgresFirstBinding
{
    // The coordinator owns the transaction, independent intent lease and final commit decision.
    // Do not expose prepared output until both receipt and journal acknowledgement are durable.
    internal static async Task<AccessContext?> WriteAsync(NpgsqlTransaction transaction, AdmissionIntent intent,
        CredentialAuthority.Proof proof, SecuritySubject subject, CancellationToken cancellationToken)
    {
        var challenge = proof.Challenge;
        var state = challenge.State;
        if (!Matches(intent, challenge)
            || !await PostgresHostFence.MatchesAsync(transaction, proof, challenge, subject, cancellationToken)
                .ConfigureAwait(false))
        {
            return null;
        }

        var expires = challenge.Issued.AddSeconds(60);
        var context = new AccessContext(state, expires);
        var key = state.Key.Encode();
        const string sql = """
            WITH pair AS (
                INSERT INTO sa_candidate.subject(k,s)
                SELECT @k,@s FROM sa_deployment.current_epoch(@i) AS e
                WHERE e=@epoch
                RETURNING k,s
            ), pointer AS (
                INSERT INTO sa_candidate.current_slot(locator,k)
                SELECT @l,k FROM pair RETURNING k
            ), applied AS (
                INSERT INTO sa_candidate.receipt(operation,binding,nonce,s,epoch,h,v,required)
                SELECT @op,@binding,@nonce,pair.s,@epoch,@h,0,3
                FROM pair JOIN pointer USING(k) RETURNING operation
            ), slots AS (
                INSERT INTO sa_candidate.audit(operation,slot)
                SELECT operation,event FROM applied CROSS JOIN (VALUES(1),(2)) AS events(event)
                RETURNING operation
            )
            INSERT INTO sa_candidate.access_context(handle,operation,expires)
            SELECT @handle,operation,@expires FROM slots GROUP BY operation HAVING count(*)=2
            """;
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction) { CommandTimeout = 5 };
        command.Parameters.AddWithValue("k", key);
        command.Parameters.AddWithValue("s", subject.Id);
        command.Parameters.AddWithValue("l", key[..^17]);
        command.Parameters.AddWithValue("i", intent.Installation);
        command.Parameters.AddWithValue("epoch", intent.Epoch);
        command.Parameters.AddWithValue("op", intent.Operation);
        command.Parameters.AddWithValue("binding", intent.Binding);
        command.Parameters.AddWithValue("nonce", challenge.Nonce);
        command.Parameters.AddWithValue("h", state.Host);
        command.Parameters.AddWithValue("handle", SHA256.HashData(Base64Url.DecodeFromChars(context.Reference)));
        command.Parameters.AddWithValue("expires", expires.UtcDateTime);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1
            && proof.Matches(challenge, state, subject) ? context : null;
    }

    // Bind independent discovery to one challenge and the initial authority tuple only.
    private static bool Matches(AdmissionIntent intent, AdmissionChallenge challenge)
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
            && state.Scope is null or { Membership: 0, Grants: 0, Catalog: 0 };
    }
}
