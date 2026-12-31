using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SharpAccess.Identity;

namespace SharpAccess.Sqlite.Admission;

// Read the local half of the first-use validation under a writer reservation. The independent
// witness must still confirm the exact acknowledged operation before any protected use.
internal static class SqliteFirstAccess
{
    // One indexed handle lookup pins the current subject, incarnation and eligible host revision.
    internal static (AdmissionIntent Intent, Guid Nonce, long Host)? Read(SqliteTransaction tx,
        AdmissionDomain domain, long epoch, Guid subject, string reference, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!AccessContext.IsCanonical(reference))
        {
            return null;
        }
        using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT r.op,r.binding,r.nonce,r.h FROM main.sa_access x
            JOIN main.sa_receipt r USING(op) JOIN main.sa_subject b USING(s)
            JOIN main.sa_current p USING(k) JOIN main.host_anchor a USING(locator)
            JOIN main.deployment d ON d.i=@i AND d.epoch=@e AND d.realm=@realm AND d.spent=1 AND d.enabled=1
            WHERE x.handle=@handle AND x.expires>unixepoch('subsec')*1000
              AND r.required=3 AND r.s=@s AND r.epoch=@e AND r.v=0 AND b.v=r.v
              AND b.retired IS NULL AND r.invalidated IS NULL
              AND substr(b.k,2,16)=@realm AND substr(b.k,-16)=a.life
              AND a.h=r.h AND a.eligible=1 AND a.terminal=0
              AND (SELECT sum(slot) FROM main.sa_audit WHERE op=r.op)=3
            """;
        cmd.Parameters.AddWithValue("@i", domain.Installation.ToByteArray(true));
        cmd.Parameters.AddWithValue("@realm", domain.Realm.ToByteArray(true));
        cmd.Parameters.AddWithValue("@e", epoch);
        cmd.Parameters.AddWithValue("@s", subject.ToByteArray(true));
        cmd.Parameters.AddWithValue("@handle", SHA256.HashData(Base64Url.DecodeFromChars(reference)));
        using var row = cmd.ExecuteReader();
        if (!row.Read())
        {
            return null;
        }
        token.ThrowIfCancellationRequested();
        var intent = new AdmissionIntent(domain.Installation, epoch, new Guid((byte[])row[0], true),
            new Guid((byte[])row[1], true), AdmissionEvents.Bound | AdmissionEvents.Issued);
        return (intent, new Guid((byte[])row[2], true), row.GetInt64(3));
    }
}
