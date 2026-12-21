using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SharpAccess.Identity;

namespace SharpAccess.Sqlite.Admission;

// The caller holds the independent intent and the immediate SQLite reservation. A null result or any
// exception requires whole transaction rollback. Never return a prepared reference to a caller.
internal static class SqliteFirstBinding
{
    // Check the commissioned generation and the exact current eligible lifetime before dispatch.
    internal static AccessContext? Write(SqliteTransaction tx, AdmissionIntent intent,
        CredentialAuthority.Proof proof, SecuritySubject subject, CancellationToken token)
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
        var prepared = new AccessContext(state, expires);
        cmd.Parameters.AddWithValue("@k", key);
        cmd.Parameters.AddWithValue("@s", subject.Id.ToByteArray(true));
        cmd.Parameters.AddWithValue("@op", intent.Operation.ToByteArray(true));
        cmd.Parameters.AddWithValue("@binding", intent.Binding.ToByteArray(true));
        cmd.Parameters.AddWithValue("@n", challenge.Nonce.ToByteArray(true));
        cmd.Parameters.AddWithValue("@handle", SHA256.HashData(Base64Url.DecodeFromChars(prepared.Reference)));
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
}
