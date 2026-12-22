using System.Data;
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
        CredentialAuthority.Proof proof, SecuritySubject subject, AccessContext context, CancellationToken cancellationToken)
    {
        var challenge = proof.Challenge;
        var state = challenge.State;
        if (!FirstBinding.Matches(intent, challenge)
            || !await PostgresHostFence.MatchesAsync(transaction, proof, challenge, subject, cancellationToken)
                .ConfigureAwait(false))
        {
            return null;
        }

        var expires = challenge.Issued.AddSeconds(60);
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
        command.Parameters.AddWithValue("handle", context.DigestFor(state, expires));
        command.Parameters.AddWithValue("expires", expires.UtcDateTime);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1
            && proof.Matches(challenge, state, subject) ? context : null;
    }

    // Compare the complete first-use receipt while holding the provider reservation. Only an exact
    // initial observation (V=0) may attest issuance. V=1 checks its single audited compensation
    // during restart only. Absence never proves an abort. Operation and slot keys bound all counts.
    internal static async Task<bool> VerifyAsync(NpgsqlTransaction tx, AdmissionIntent intent,
        AdmissionChallenge challenge, byte[] handleDigest, CancellationToken token, long expectedVersion = 0)
    {
        token.ThrowIfCancellationRequested();
        if (tx.IsolationLevel != IsolationLevel.ReadCommitted || !FirstBinding.CanVerify(intent, challenge, handleDigest, expectedVersion))
        {
            return false;
        }

        // The application has no UPDATE rights. The commissioned deployment routine takes row
        // locks by operation before a fresh Read Committed snapshot validates every field below.
        await using var guard = new NpgsqlCommand("SELECT sa_deployment.hold_first_effect($1,$2)",
            tx.Connection, tx) { CommandTimeout = 5 };
        guard.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = intent.Installation });
        guard.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = intent.Operation });
        if (await guard.ExecuteScalarAsync(token).ConfigureAwait(false) is not true)
        {
            return false;
        }

        var key = challenge.State.Key.Encode();
        const string sql = """
            SELECT 1 FROM sa_candidate.receipt r
            JOIN sa_candidate.subject b ON b.s=r.s
            JOIN sa_candidate.current_slot p ON p.k=b.k
            JOIN sa_candidate.access_context x ON x.operation=r.operation
            JOIN sa_candidate.audit q ON q.operation=r.operation AND q.slot=1
            JOIN sa_candidate.audit u ON u.operation=r.operation AND u.slot=2
            WHERE r.operation=@op AND r.binding=@binding AND r.nonce=@nonce AND r.s=@s
              AND r.epoch=@epoch AND r.h=@h AND r.v=0 AND r.required=3 AND coalesce(r.invalidated,0)=@v
              AND b.k=@k AND b.v=@v AND b.retired IS NULL AND p.locator=@locator
              AND x.handle=@handle AND x.expires=@expires
              AND sa_deployment.current_epoch(@i)=@epoch AND NOT pg_catalog.pg_is_in_recovery()
              AND (SELECT count(*) FROM sa_candidate.audit WHERE operation=r.operation)=2+@v
              AND (SELECT count(*) FROM sa_candidate.audit WHERE operation=r.operation AND slot=16)=@v
            LIMIT 2
            """;
        await using var cmd = new NpgsqlCommand(sql, tx.Connection, tx) { CommandTimeout = 5 };
        cmd.Parameters.AddWithValue("@op", intent.Operation);
        cmd.Parameters.AddWithValue("@binding", intent.Binding);
        cmd.Parameters.AddWithValue("@nonce", challenge.Nonce);
        cmd.Parameters.AddWithValue("@s", challenge.State.Subject);
        cmd.Parameters.AddWithValue("@i", intent.Installation);
        cmd.Parameters.AddWithValue("@epoch", intent.Epoch);
        cmd.Parameters.AddWithValue("@h", challenge.State.Host);
        cmd.Parameters.AddWithValue("@k", key);
        cmd.Parameters.AddWithValue("@locator", key[..^17]);
        cmd.Parameters.AddWithValue("@v", expectedVersion);
        cmd.Parameters.AddWithValue("@handle", handleDigest);
        cmd.Parameters.AddWithValue("@expires", challenge.Issued.AddSeconds(60).UtcDateTime);
        await using var row = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        return await row.ReadAsync(token).ConfigureAwait(false) && !await row.ReadAsync(token).ConfigureAwait(false);
    }
}
