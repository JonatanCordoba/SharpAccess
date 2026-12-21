using System.Data;
using Npgsql;
using SharpAccess.Identity;

namespace SharpAccess.Postgres.Admission;

// Recover an independently claimed first use. No branch reconstructs a credential or access reference.
internal static class PostgresBindingRecovery
{
    // Serialize with the primary writer even after it loses its journal connection. A missing
    // receipt may still mean the original writer has not reached dispatch, so it stays pending.
    internal static async Task<AdmissionResolution> ReconcileAsync(NpgsqlTransaction tx, RecoveryFence witness,
        (AdmissionIntent Intent, Guid Nonce, Guid Subject, long Host) claim, CancellationToken token)
    {
        var intent = claim.Intent;
        if (!intent.IsValid() || tx.IsolationLevel != IsolationLevel.ReadCommitted
            || intent.Required != (AdmissionEvents.Bound | AdmissionEvents.Issued))
        {
            return AdmissionResolution.Quarantine;
        }

        if (!witness.Covers(intent.Installation, intent.Epoch)
            || !await FenceAsync(tx, intent, token).ConfigureAwait(false))
        {
            return AdmissionResolution.Hold;
        }
        var receipt = await ReadReceiptAsync(tx, claim, token).ConfigureAwait(false);
        var decision = intent.Resolve(witness, receipt, abortProven: false);
        if (decision != AdmissionResolution.InvalidateSubject)
        {
            return decision;
        }

        const string sql = """
            WITH bumped AS (
                UPDATE sa_candidate.subject SET v=v+1
                WHERE s=@s AND v<9223372036854775807 RETURNING v
            ), marked AS (
                UPDATE sa_candidate.receipt r SET invalidated=bumped.v FROM bumped
                WHERE r.operation=@op AND r.s=@s AND r.invalidated IS NULL
                RETURNING r.operation
            )
            INSERT INTO sa_candidate.audit(operation,slot) SELECT operation,16 FROM marked
            """;
        await using var command = new NpgsqlCommand(sql, tx.Connection, tx) { CommandTimeout = 5 };
        command.Parameters.AddWithValue("s", claim.Subject);
        command.Parameters.AddWithValue("op", intent.Operation);
        if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("Could not atomically invalidate the subject.");
        }
        return AdmissionResolution.AlreadyInvalidated;
    }

    // Both dispatch and recovery take this transaction-scoped lock before touching security state.
    // Hash collisions only serialize unrelated work. Equality always uses the complete operation ID.
    internal static async Task<bool> FenceAsync(NpgsqlTransaction tx, AdmissionIntent intent, CancellationToken token)
    {
        const string sql = """
            SELECT pg_catalog.pg_advisory_xact_lock(pg_catalog.hashtextextended(@op::text, 13));
            SELECT coalesce(sa_deployment.current_epoch(@i)=@epoch,false) AND NOT pg_catalog.pg_is_in_recovery()
            """;
        await using var command = new NpgsqlCommand(sql, tx.Connection, tx) { CommandTimeout = 5 };
        command.Parameters.AddWithValue("op", intent.Operation);
        command.Parameters.AddWithValue("i", intent.Installation);
        command.Parameters.AddWithValue("epoch", intent.Epoch);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        return await reader.NextResultAsync(token).ConfigureAwait(false)
            && await reader.ReadAsync(token).ConfigureAwait(false)
            && await reader.GetFieldValueAsync<bool>(0, token).ConfigureAwait(false);
    }

    // Compare the independent immutable binding and every local effect, not just the operation ID.
    // A primary key on (operation,slot) bounds the audit aggregate and prevents duplicate slots.
    private static async Task<AdmissionReceipt?> ReadReceiptAsync(NpgsqlTransaction tx,
        (AdmissionIntent Intent, Guid Nonce, Guid Subject, long Host) claim, CancellationToken token)
    {
        const string sql = """
            SELECT r.binding,r.epoch,r.required,r.v,r.invalidated,
                   r.nonce=@n AND r.s=@s AND r.h=@h AND r.v=0 AND b.v>=coalesce(r.invalidated,r.v)
                   AND EXISTS(SELECT FROM sa_candidate.access_context c WHERE c.operation=r.operation)
                   AND EXISTS(SELECT FROM sa_candidate.current_slot l WHERE l.k=b.k)
                   AND b.retired IS NULL,
                   (SELECT coalesce(bit_or(slot),0)::integer FROM sa_candidate.audit WHERE operation=r.operation),
                   (SELECT count(*)::integer FROM sa_candidate.audit WHERE operation=r.operation)
            FROM sa_candidate.receipt r JOIN sa_candidate.subject b ON b.s=r.s
            WHERE r.operation=@op FOR UPDATE OF r,b
            """;
        await using var command = new NpgsqlCommand(sql, tx.Connection, tx) { CommandTimeout = 5 };
        command.Parameters.AddWithValue("op", claim.Intent.Operation);
        command.Parameters.AddWithValue("n", claim.Nonce);
        command.Parameters.AddWithValue("s", claim.Subject);
        command.Parameters.AddWithValue("h", claim.Host);
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await reader.ReadAsync(token).ConfigureAwait(false))
        {
            return null;
        }
        var actual = claim.Intent with
        {
            Binding = reader.GetGuid(0),
            Epoch = reader.GetInt64(1),
            Required = (AdmissionEvents)reader.GetInt32(2)
        };
        return new AdmissionReceipt(actual, (AdmissionEvents)reader.GetInt32(6), reader.GetInt32(7),
            reader.GetBoolean(5), reader.GetInt64(3), reader.IsDBNull(4) ? null : reader.GetInt64(4));
    }
}
