using Microsoft.Data.Sqlite;
using SharpAccess.Identity;

namespace SharpAccess.Sqlite.Admission;

// Resolve only under an exclusive independent claim and an immediate writer reservation on the
// commissioned file. A receipt never confers permission to reconstruct a bearer or replay a spend.
internal static class SqliteBindingRecovery
{
    // No absence proof exists in the file. Keep work pending until a trustworthy resolution is available.
    internal static AdmissionResolution Reconcile(SqliteTransaction tx, RecoveryFence fence,
        (AdmissionIntent Intent, Guid Nonce, Guid Subject, long Host) claim, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var intent = claim.Intent;
        if (!intent.IsValid() || intent.Required != (AdmissionEvents.Bound | AdmissionEvents.Issued))
        {
            return AdmissionResolution.Quarantine;
        }

        using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("@i", intent.Installation.ToByteArray(true));
        cmd.Parameters.AddWithValue("@epoch", intent.Epoch);
        cmd.CommandText = "SELECT 1 FROM main.deployment WHERE i=@i AND epoch=@epoch AND enabled=1 AND spent=1";
        if (!fence.Covers(intent.Installation, intent.Epoch) || cmd.ExecuteScalar() is not 1L)
        {
            return AdmissionResolution.Hold;
        }

        cmd.Parameters.AddWithValue("@op", intent.Operation.ToByteArray(true));
        cmd.Parameters.AddWithValue("@s", claim.Subject.ToByteArray(true));
        cmd.Parameters.AddWithValue("@h", claim.Host);
        cmd.Parameters.AddWithValue("@nonce", claim.Nonce.ToByteArray(true));
        cmd.Parameters.AddWithValue("@binding", intent.Binding.ToByteArray(true));
        var decision = intent.Resolve(fence, ReadReceipt(cmd, intent), abortProven: false);
        if (decision != AdmissionResolution.InvalidateSubject)
        {
            return decision;
        }

        cmd.CommandText = """
            UPDATE main.sa_subject SET v=v+1 WHERE s=@s AND v<9223372036854775807;
            UPDATE main.sa_receipt SET invalidated=(SELECT v FROM main.sa_subject WHERE s=@s)
                WHERE op=@op AND s=@s AND invalidated IS NULL AND changes()=1;
            INSERT INTO main.sa_audit(op,slot) SELECT @op,16 WHERE changes()=1;
            """;
        if (cmd.ExecuteNonQuery() != 3)
        {
            throw new InvalidOperationException("Incomplete compensation.");
        }
        token.ThrowIfCancellationRequested();
        return AdmissionResolution.AlreadyInvalidated;
    }

    // Each slot is a distinct power of two by schema. The bounded sum is the exact observed set.
    private static AdmissionReceipt? ReadReceipt(SqliteCommand cmd, AdmissionIntent intent)
    {
        cmd.CommandText = """
            SELECT r.v,r.invalidated,r.s=@s AND r.binding=@binding AND r.nonce=@nonce AND r.epoch=@epoch
                AND r.h=@h AND r.required=3 AND r.v=0 AND b.retired IS NULL AND b.v>=coalesce(r.invalidated,r.v)
                AND EXISTS(SELECT 1 FROM main.sa_access c WHERE c.op=r.op)
                AND EXISTS(SELECT 1 FROM main.sa_current p WHERE p.k=b.k),
                (SELECT coalesce(sum(slot),0) FROM main.sa_audit WHERE op=r.op),
                (SELECT count(*) FROM main.sa_audit WHERE op=r.op)
            FROM main.sa_receipt r LEFT JOIN main.sa_subject b ON b.s=r.s WHERE r.op=@op
            """;
        using var row = cmd.ExecuteReader();
        if (!row.Read())
        {
            return null;
        }
        return new AdmissionReceipt(intent, (AdmissionEvents)row.GetInt32(3), row.GetInt32(4),
            !row.IsDBNull(2) && row.GetBoolean(2), row.GetInt64(0), row.IsDBNull(1) ? null : row.GetInt64(1));
    }
}
