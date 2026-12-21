using Npgsql;
using SharpAccess.Identity;

namespace SharpAccess.Postgres.Admission;

// Zero and unrecognized statuses have no authority to remove work from discovery.
internal enum BindingOutcome
{
    Pending,
    Acknowledged,
    Compensated,
    Quarantined
}

// A committed reservation outlives the caller. No key bytes, credential, hash or bearer are recoverable
// from this journal. The separate writable authority owns the installation and epoch barrier.
internal static class PostgresBindingJournal
{
    // Register an immutable first-use operation. Commit on the independent primary before local dispatch.
    internal static async Task<AdmissionIntent> ReserveAsync(NpgsqlTransaction tx,
        CredentialAuthority.Proof proof, SecuritySubject subject, CancellationToken token)
    {
        var challenge = proof.Challenge;
        var state = challenge.State;
        if (challenge.Purpose != AdmissionPurpose.FirstBinding || !proof.Matches(challenge, state, subject))
        {
            throw new InvalidOperationException("Unverified first binding.");
        }

        var intent = new AdmissionIntent(state.Domain.Installation, state.Epoch, challenge.Correlation,
            Guid.NewGuid(), AdmissionEvents.Bound | AdmissionEvents.Issued);
        const string sql = """
            INSERT INTO sa_witness.work(operation, binding, nonce, s, h, installation, epoch)
            SELECT @op,@binding,@nonce,@s,@h,installation,epoch FROM sa_witness.generation
            WHERE installation=@i AND epoch=@epoch AND realm=@realm AND issuer=@issuer AND audience=@audience
                AND enabled AND NOT pg_catalog.pg_is_in_recovery() FOR SHARE
            """;
        await using var command = new NpgsqlCommand(sql, tx.Connection, tx) { CommandTimeout = 5 };
        command.Parameters.AddWithValue("op", intent.Operation);
        command.Parameters.AddWithValue("binding", intent.Binding);
        command.Parameters.AddWithValue("nonce", challenge.Nonce);
        command.Parameters.AddWithValue("s", subject.Id);
        command.Parameters.AddWithValue("h", state.Host);
        command.Parameters.AddWithValue("i", intent.Installation);
        command.Parameters.AddWithValue("epoch", intent.Epoch);
        command.Parameters.AddWithValue("realm", state.Domain.Realm);
        command.Parameters.AddWithValue("issuer", state.Domain.Issuer);
        command.Parameters.AddWithValue("audience", state.Domain.Audience);
        if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("Witness did not authorize this generation.");
        }
        return intent;
    }

    // Discover outstanding work in bounded order, even when the original application has disappeared.
    internal static async Task<IReadOnlyList<Guid>> DiscoverAsync(
        NpgsqlTransaction tx, Guid installation, CancellationToken token)
    {
        await using var command = new NpgsqlCommand("""
            SELECT operation FROM sa_witness.work
            WHERE installation=$1 AND outcome=0 ORDER BY created,operation LIMIT 100
            """, tx.Connection, tx);
        command.CommandTimeout = 5;
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = installation });
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var pending = new List<Guid>();
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            pending.Add(reader.GetGuid(0));
        }
        return pending;
    }

    // Lock the authority before work. SKIP LOCKED applies only to the operation, never to stale epochs.
    // A contender has no permission to infer an abort or to repeat a spend.
    internal static async Task<(AdmissionIntent Intent, Guid Nonce, Guid Subject, long Host)?> ClaimAsync(
        NpgsqlTransaction tx, Guid installation, Guid operation, CancellationToken token)
    {
        const string sql = """
            SELECT w.binding,w.epoch,w.nonce,w.s,w.h FROM sa_witness.work w
            JOIN sa_witness.generation g USING(installation,epoch)
            WHERE installation=$1 AND operation=$2 AND outcome=0 AND g.enabled
              AND NOT pg_catalog.pg_is_in_recovery()
            FOR SHARE OF g FOR UPDATE OF w SKIP LOCKED
            """;
        await using var command = new NpgsqlCommand(sql, tx.Connection, tx) { CommandTimeout = 5 };
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = installation });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = operation });
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false))
        {
            return null;
        }
        var intent = new AdmissionIntent(installation, reader.GetInt64(1), operation, reader.GetGuid(0),
            AdmissionEvents.Bound | AdmissionEvents.Issued);
        return (intent, reader.GetGuid(2), reader.GetGuid(3), reader.GetInt64(4));
    }

    // Terminal transition under the claimant's existing lock. Failure leaves the discovery row open.
    internal static async Task CompleteAsync(NpgsqlTransaction tx, AdmissionIntent intent,
        BindingOutcome resolution, CancellationToken token)
    {
        var outcome = resolution switch
        {
            BindingOutcome.Acknowledged => 1,
            BindingOutcome.Compensated => 2,
            BindingOutcome.Quarantined => 3,
            _ => throw new InvalidOperationException("Unresolved admission.")
        };
        const string sql = """
            UPDATE sa_witness.work SET outcome=@outcome
            WHERE operation=@op AND installation=@i AND epoch=@epoch AND binding=@binding AND outcome=0
            """;
        await using var command = new NpgsqlCommand(sql, tx.Connection, tx) { CommandTimeout = 5 };
        command.Parameters.AddWithValue("outcome", outcome);
        command.Parameters.AddWithValue("op", intent.Operation);
        command.Parameters.AddWithValue("i", intent.Installation);
        command.Parameters.AddWithValue("epoch", intent.Epoch);
        command.Parameters.AddWithValue("binding", intent.Binding);
        if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("Lost recovery claim.");
        }
    }

    // Require positive delivery acknowledgement and an unchanged independent generation. Recovered,
    // pending or quarantined work cannot be used even if the restored local tuple appears current.
    internal static async Task<bool> AcknowledgedAsync(NpgsqlTransaction tx, AdmissionDomain domain, Guid subject,
        (AdmissionIntent Intent, Guid Nonce, long Host) observed, CancellationToken token)
    {
        var intent = observed.Intent;
        if (!intent.IsValid() || intent.Installation != domain.Installation
            || intent.Required != (AdmissionEvents.Bound | AdmissionEvents.Issued))
        {
            return false;
        }
        const string sql = """
            SELECT true FROM sa_witness.work w JOIN sa_witness.generation g USING(installation,epoch)
            WHERE installation=@i AND epoch=@e AND g.realm=@realm AND g.issuer=@issuer AND g.audience=@audience
              AND g.enabled AND NOT pg_catalog.pg_is_in_recovery()
              AND w.operation=@op AND w.binding=@b AND w.nonce=@n AND w.s=@s AND w.h=@h AND w.outcome=1
            FOR SHARE OF g
            """;
        await using var cmd = new NpgsqlCommand(sql, tx.Connection, tx) { CommandTimeout = 5 };
        cmd.Parameters.AddWithValue("i", intent.Installation);
        cmd.Parameters.AddWithValue("e", intent.Epoch);
        cmd.Parameters.AddWithValue("realm", domain.Realm);
        cmd.Parameters.AddWithValue("issuer", domain.Issuer);
        cmd.Parameters.AddWithValue("audience", domain.Audience);
        cmd.Parameters.AddWithValue("op", intent.Operation);
        cmd.Parameters.AddWithValue("b", intent.Binding);
        cmd.Parameters.AddWithValue("n", observed.Nonce);
        cmd.Parameters.AddWithValue("s", subject);
        cmd.Parameters.AddWithValue("h", observed.Host);
        return await cmd.ExecuteScalarAsync(token).ConfigureAwait(false) is true;
    }
}
