using Microsoft.Data.Sqlite;
using SharpAccess.Identity;

namespace SharpAccess.Sqlite.Admission;

// The caller holds the independent intent and the immediate SQLite reservation. A null result or any
// exception requires whole transaction rollback. Never return a prepared reference to a caller.
internal static class SqliteFirstBinding
{
    // Check the commissioned generation and the exact current eligible lifetime before dispatch.
    internal static AccessContext? Write(SqliteTransaction tx, AdmissionIntent intent,
        CredentialAuthority.Proof proof, SecuritySubject subject, AccessContext prepared, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var challenge = proof.Challenge;
        var state = challenge.State;
        if (!FirstBinding.Matches(intent, challenge) || !proof.Matches(challenge, state, subject))
        {
            return null;
        }
        using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        var key = state.Key.Encode();
        cmd.Parameters.AddWithValue("@i", intent.Installation.ToByteArray(true));
        cmd.Parameters.AddWithValue("@realm", state.Domain.Realm.ToByteArray(true));
        cmd.Parameters.AddWithValue("@epoch", state.Epoch);
        cmd.Parameters.AddWithValue("@h", state.Host);
        cmd.Parameters.AddWithValue("@locator", key[..^17]);
        cmd.Parameters.AddWithValue("@life", key[^16..]);
        cmd.CommandText = """
            SELECT 1 FROM main.host_anchor a CROSS JOIN main.deployment d
            WHERE a.locator=@locator AND a.life=@life AND a.h=@h AND a.eligible=1 AND a.terminal=0
              AND d.i=@i AND d.realm=@realm AND d.epoch=@epoch AND d.spent=1 AND d.enabled=1
            """;
        if (cmd.ExecuteScalar() is not 1L)
        {
            return null;
        }

        var expires = challenge.Issued.AddSeconds(60);
        cmd.Parameters.AddWithValue("@k", key);
        cmd.Parameters.AddWithValue("@s", subject.Id.ToByteArray(true));
        cmd.Parameters.AddWithValue("@op", intent.Operation.ToByteArray(true));
        cmd.Parameters.AddWithValue("@binding", intent.Binding.ToByteArray(true));
        cmd.Parameters.AddWithValue("@n", challenge.Nonce.ToByteArray(true));
        cmd.Parameters.AddWithValue("@handle", prepared.DigestFor(state, expires));
        cmd.Parameters.AddWithValue("@expires", expires.ToUnixTimeMilliseconds());
        cmd.CommandText = """
            INSERT INTO main.sa_subject(k,s) VALUES(@k,@s);
            INSERT INTO main.sa_current(locator,k) VALUES(@locator,@k);
            INSERT INTO main.sa_receipt(op,binding,nonce,s,epoch,h,v,required) VALUES(@op,@binding,@n,@s,@epoch,@h,0,3);
            INSERT INTO main.sa_audit(op,slot) VALUES(@op,1),(@op,2);
            INSERT INTO main.sa_access(handle,op,expires) VALUES(@handle,@op,@expires);
            """;
        var count = cmd.ExecuteNonQuery();
        token.ThrowIfCancellationRequested();
        return count == 6 && proof.Matches(challenge, state, subject) ? prepared : null;
    }

    // Compare the complete first-use receipt while holding the provider reservation. Only an exact
    // initial observation (V=0) may attest issuance. V=1 checks its single audited compensation
    // during restart only. Absence never proves an abort. Operation and slot keys bound all counts.
    internal static bool Verify(SqliteTransaction tx, AdmissionIntent intent,
        AdmissionChallenge challenge, byte[] handleDigest, CancellationToken token, long expectedVersion = 0)
    {
        token.ThrowIfCancellationRequested();
        if (!FirstBinding.CanVerify(intent, challenge, handleDigest, expectedVersion))
        {
            return false;
        }

        var key = challenge.State.Key.Encode();
        using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandTimeout = 1;
        cmd.CommandText = """
            SELECT 1 FROM main.sa_receipt r
            JOIN main.sa_subject b ON b.s=r.s
            JOIN main.sa_current p ON p.k=b.k
            JOIN main.sa_access x ON x.op=r.op
            WHERE r.op=@op AND r.binding=@binding AND r.nonce=@nonce AND r.s=@s
              AND r.epoch=@epoch AND r.h=@h AND r.v=0 AND r.required=3 AND coalesce(r.invalidated,0)=@v
              AND b.k=@k AND b.v=@v AND b.retired IS NULL AND p.locator=@locator
              AND x.handle=@handle AND x.expires=@expires
              AND EXISTS (SELECT 1 FROM main.deployment WHERE i=@i AND epoch=@epoch
                          AND realm=@realm AND enabled=1 AND spent=1)
              AND (SELECT count(*) FROM main.sa_audit WHERE op=r.op)=2+@v
              AND (SELECT count(*) FROM main.sa_audit WHERE op=r.op AND slot=16)=@v
              AND EXISTS (SELECT 1 FROM main.sa_audit WHERE op=r.op AND slot=1)
              AND EXISTS (SELECT 1 FROM main.sa_audit WHERE op=r.op AND slot=2)
            LIMIT 2
            """;
        cmd.Parameters.AddWithValue("@realm", challenge.State.Domain.Realm.ToByteArray(true));
        cmd.Parameters.AddWithValue("@op", intent.Operation.ToByteArray(true));
        cmd.Parameters.AddWithValue("@binding", intent.Binding.ToByteArray(true));
        cmd.Parameters.AddWithValue("@nonce", challenge.Nonce.ToByteArray(true));
        cmd.Parameters.AddWithValue("@s", challenge.State.Subject.ToByteArray(true));
        cmd.Parameters.AddWithValue("@i", intent.Installation.ToByteArray(true));
        cmd.Parameters.AddWithValue("@epoch", intent.Epoch);
        cmd.Parameters.AddWithValue("@h", challenge.State.Host);
        cmd.Parameters.AddWithValue("@k", key);
        cmd.Parameters.AddWithValue("@locator", key[..^17]);
        cmd.Parameters.AddWithValue("@v", expectedVersion);
        cmd.Parameters.AddWithValue("@handle", handleDigest);
        cmd.Parameters.AddWithValue("@expires", challenge.Issued.AddSeconds(60).ToUnixTimeMilliseconds());
        using var row = cmd.ExecuteReader();
        var exact = row.Read() && !row.Read();
        token.ThrowIfCancellationRequested();
        return exact;
    }
}
