using System.Data;
using System.Security.Cryptography;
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

// A committed reservation outlives the caller. No host key, credential or bearer is recoverable
// from this journal. The separate writable authority owns the installation and epoch barrier.
internal static class PostgresBindingJournal
{
    // Only commissioned synthetic composition supplies the independent key. The request is fixed:
    // first binding, access only, no grants or refresh. Keep its MAC immutable across resolution.
    private static void Bind(NpgsqlCommand command, AdmissionIntent intent,
        (AdmissionChallenge Challenge, ReadOnlyMemory<byte> HandleDigest) expected,
        ReadOnlyMemory<byte> witnessKey, BindingOutcome outcome)
    {
        var challenge = expected.Challenge;
        if (challenge.Purpose != AdmissionPurpose.FirstBinding || command.Transaction?.IsolationLevel != IsolationLevel.ReadCommitted)
        {
            throw new InvalidOperationException("Unqualified binding.");
        }
        var request = SHA256.HashData("SharpAccess/first-binding/access-only/v1"u8);
        var envelope = new AdmissionEnvelope(intent, challenge, request, expected.HandleDigest.Span,
            challenge.Issued.AddSeconds(60));
        var tag = envelope.Protect(witnessKey.Span);
        command.Parameters.AddWithValue("tag", tag);
        command.Parameters.AddWithValue("ticks", challenge.Issued.UtcTicks);
        command.Parameters.AddWithValue("nonce", challenge.Nonce);
        command.Parameters.AddWithValue("s", challenge.State.Subject);
        command.Parameters.AddWithValue("h", challenge.State.Host);
        command.Parameters.AddWithValue("realm", challenge.State.Domain.Realm);
        command.Parameters.AddWithValue("issuer", challenge.State.Domain.Issuer);
        command.Parameters.AddWithValue("audience", challenge.State.Domain.Audience);
        if (outcome != BindingOutcome.Pending)
        {
            // A stored outcome alone cannot turn a quarantine into an acknowledgement.
            byte[] message = [.. "SharpAccess/first-binding/outcome/v1"u8, (byte)outcome, .. tag];
            command.Parameters.AddWithValue("resolution", HMACSHA256.HashData(witnessKey.Span, message));
        }
    }

    // Register an immutable first-use operation. Commit on the independent primary before local dispatch.
    internal static async Task<AdmissionIntent> ReserveAsync(NpgsqlTransaction tx,
        CredentialAuthority.Proof proof, SecuritySubject subject,
        ReadOnlyMemory<byte> handleDigest, ReadOnlyMemory<byte> witnessKey, CancellationToken token)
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
            INSERT INTO sa_witness.work(operation, binding, nonce, s, h, installation, epoch, required, issued, tag)
            SELECT @op,@binding,@nonce,@s,@h,installation,epoch,3,@ticks,@tag FROM sa_witness.generation
            WHERE installation=@i AND epoch=@epoch AND realm=@realm AND issuer=@issuer AND audience=@audience
                AND enabled AND NOT pg_catalog.pg_is_in_recovery() FOR SHARE
            """;
        await using var command = new NpgsqlCommand(sql, tx.Connection, tx) { CommandTimeout = 5 };
        command.Parameters.AddWithValue("op", intent.Operation);
        command.Parameters.AddWithValue("binding", intent.Binding);
        command.Parameters.AddWithValue("i", intent.Installation);
        command.Parameters.AddWithValue("epoch", intent.Epoch);
        Bind(command, intent, (challenge, handleDigest), witnessKey, BindingOutcome.Pending);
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
        NpgsqlTransaction tx, AdmissionIntent intent,
        (AdmissionChallenge Challenge, ReadOnlyMemory<byte> HandleDigest) expected,
        ReadOnlyMemory<byte> witnessKey, CancellationToken token)
    {
        const string sql = """
            WITH locked AS (
            SELECT w.operation FROM sa_witness.work w
            JOIN sa_witness.generation g USING(installation,epoch)
            WHERE installation=$1 AND operation=$2 AND outcome=0 AND g.enabled
              AND w.binding=$3 AND w.epoch=$4 AND w.nonce=$7 AND w.s=$8 AND w.h=$9
              AND g.realm=$10 AND g.issuer=$11 AND g.audience=$12
              AND w.claimant IS DISTINCT FROM pg_catalog.pg_current_xact_id()
              AND w.tag=$5 AND w.issued=$6 AND w.required=3 AND w.resolution IS NULL
              AND NOT pg_catalog.pg_is_in_recovery()
            FOR SHARE OF g FOR UPDATE OF w SKIP LOCKED
            )
            UPDATE sa_witness.work a SET claimant=pg_catalog.pg_current_xact_id()
            FROM locked WHERE a.operation=locked.operation RETURNING a.nonce,a.s,a.h
            """;
        await using var command = new NpgsqlCommand(sql, tx.Connection, tx) { CommandTimeout = 5 };
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = intent.Installation });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = intent.Operation });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = intent.Binding });
        command.Parameters.Add(new NpgsqlParameter<long> { TypedValue = intent.Epoch });
        Bind(command, intent, expected, witnessKey, BindingOutcome.Pending);
        // Claim uses positional placeholders in Bind order after the four routing parameters.
        foreach (NpgsqlParameter parameter in command.Parameters)
        {
            parameter.ParameterName = string.Empty;
        }
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false))
        {
            return null;
        }
        return (intent, reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2));
    }

    // Terminal transition under the claimant's existing lock. Failure leaves the discovery row open.
    internal static async Task CompleteAsync(NpgsqlTransaction tx, AdmissionIntent intent,
        BindingOutcome resolution, (AdmissionChallenge Challenge, ReadOnlyMemory<byte> HandleDigest) expected,
        ReadOnlyMemory<byte> witnessKey, CancellationToken token)
    {
        var outcome = resolution switch
        {
            BindingOutcome.Acknowledged => 1,
            BindingOutcome.Compensated => 2,
            BindingOutcome.Quarantined => 3,
            _ => throw new InvalidOperationException("Unresolved admission.")
        };
        const string sql = """
            UPDATE sa_witness.work SET outcome=@outcome,resolution=@resolution
            WHERE operation=@op AND installation=@i AND epoch=@epoch AND binding=@binding AND outcome=0
              AND claimant=pg_catalog.pg_current_xact_id() AND tag=@tag AND resolution IS NULL
              AND nonce=@nonce AND s=@s AND h=@h AND issued=@ticks AND required=3
              AND EXISTS (SELECT FROM sa_witness.generation g WHERE g.installation=@i AND g.epoch=@epoch
                AND g.enabled AND g.realm=@realm AND g.issuer=@issuer AND g.audience=@audience
                AND NOT pg_catalog.pg_is_in_recovery() FOR SHARE)
            """;
        await using var command = new NpgsqlCommand(sql, tx.Connection, tx) { CommandTimeout = 5 };
        Bind(command, intent, expected, witnessKey, resolution);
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
    internal static async Task<bool> AcknowledgedAsync(NpgsqlTransaction tx, AdmissionIntent intent,
        (AdmissionChallenge Challenge, ReadOnlyMemory<byte> HandleDigest) expected,
        ReadOnlyMemory<byte> witnessKey, CancellationToken token)
    {
        var domain = expected.Challenge.State.Domain;
        if (!intent.IsValid() || intent.Installation != domain.Installation
            || intent.Required != (AdmissionEvents.Bound | AdmissionEvents.Issued))
        {
            return false;
        }
        const string sql = """
            SELECT true FROM sa_witness.work w JOIN sa_witness.generation g USING(installation,epoch)
            WHERE installation=@i AND epoch=@e AND g.realm=@realm AND g.issuer=@issuer AND g.audience=@audience
              AND g.enabled AND NOT pg_catalog.pg_is_in_recovery()
              AND w.operation=@op AND w.binding=@b AND w.nonce=@nonce AND w.s=@s AND w.h=@h AND w.outcome=1
              AND w.tag=@tag AND w.resolution=@resolution AND w.issued=@ticks AND w.required=3
            FOR SHARE OF g
            """;
        await using var cmd = new NpgsqlCommand(sql, tx.Connection, tx) { CommandTimeout = 5 };
        cmd.Parameters.AddWithValue("i", intent.Installation);
        cmd.Parameters.AddWithValue("e", intent.Epoch);
        cmd.Parameters.AddWithValue("op", intent.Operation);
        cmd.Parameters.AddWithValue("b", intent.Binding);
        Bind(cmd, intent, expected, witnessKey, BindingOutcome.Acknowledged);
        return await cmd.ExecuteScalarAsync(token).ConfigureAwait(false) is true;
    }

    // Restart from an untrusted indexed projection, without retaining K or the handle in discovery.
    // Only a fresh authenticated claim against the full observed key and context digest gives this
    // tuple meaning. Absence, corruption and a losing claim never release work for another dispatch.
    internal static async Task<(AdmissionIntent Intent, AdmissionChallenge Challenge)?> ReclaimAsync(
        NpgsqlTransaction tx, AdmissionDomain domain, Guid operation, HostIdentityKey key,
        ReadOnlyMemory<byte> handleDigest, ReadOnlyMemory<byte> witnessKey, CancellationToken token)
    {
        const string sql = """
            SELECT binding,epoch,s,h,nonce,issued,required FROM sa_witness.work
            WHERE operation=$1 AND installation=$2 AND outcome=0
            """;
        await using var cmd = new NpgsqlCommand(sql, tx.Connection, tx) { CommandTimeout = 5 };
        cmd.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = operation });
        cmd.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = domain.Installation });
        AdmissionIntent intent;
        AdmissionChallenge challenge;
        await using (var row = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false))
        {
            if (!await row.ReadAsync(token).ConfigureAwait(false) || !key.HasIncarnation)
            {
                return null;
            }

            var encoded = key.Encode();
            TenantRevisions? scope = encoded[17] == 1
                ? new TenantRevisions(new Guid(encoded.AsSpan(18, 16), true), 0, 0, 0) : null;
            var state = new AdmissionState(domain, key, row.GetGuid(2), row.GetInt64(1), row.GetInt64(3), 0, 0, 0, scope);
            intent = new AdmissionIntent(domain.Installation, state.Epoch, operation,
                row.GetGuid(0), (AdmissionEvents)row.GetInt32(6));
            challenge = new AdmissionChallenge(state, AdmissionPurpose.FirstBinding, Guid.Empty,
                row.GetGuid(4), operation, new DateTimeOffset(row.GetInt64(5), TimeSpan.Zero));
        }

        var claim = await ClaimAsync(tx, intent, (challenge, handleDigest), witnessKey, token).ConfigureAwait(false);
        return claim.HasValue ? (intent, challenge) : null;
    }
}
