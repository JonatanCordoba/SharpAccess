using System.Buffers.Text;
using System.Data;
using System.Security.Cryptography;
using Npgsql;
using SharpAccess.Identity;

namespace SharpAccess.Postgres.Admission;

// Online validation for a first-use reference only. A matching receipt additionally requires
// independent positive acknowledgement. Never use a local match alone to authorize traffic.
internal static class PostgresFirstAccess
{
    // Restrict to the initial, unprivileged version. The host reader must lock the same primary
    // anchor as issuance. Neither caller-supplied host identifiers nor positive caches are used.
    internal static async Task<(AdmissionIntent Intent, Guid Nonce, long Host)?> ReadAsync(
        NpgsqlTransaction tx, AdmissionDomain domain, long epoch, Guid subject, string reference,
        CancellationToken token)
    {
        if (!AccessContext.IsCanonical(reference) || tx.IsolationLevel != IsolationLevel.ReadCommitted)
        {
            return null;
        }
        const string sql = """
            SELECT r.operation,r.binding,r.nonce,r.h FROM sa_candidate.access_context x
            JOIN sa_candidate.receipt r USING(operation)
            JOIN sa_candidate.subject b USING(s)
            JOIN sa_candidate.current_slot l USING(k)
            CROSS JOIN LATERAL sa_host.current_state(@i,l.locator) a
            WHERE x.handle=@handle AND x.expires>pg_catalog.clock_timestamp()
              AND r.required=3 AND r.s=@s AND r.epoch=@e AND r.v=0 AND b.v=r.v
              AND b.retired IS NULL AND r.invalidated IS NULL
              AND substring(b.k FROM 2 FOR 16)=@realm AND substring(b.k FROM octet_length(b.k)-15)=pg_catalog.uuid_send(a.lifetime)
              AND a.revision=r.h AND a.eligible AND NOT a.terminal
              AND NOT pg_catalog.pg_is_in_recovery() AND sa_deployment.current_epoch(@i)=@e
              AND (SELECT sum(slot) FROM sa_candidate.audit WHERE operation=r.operation)=3
            LIMIT 2
            """;
        await using var cmd = new NpgsqlCommand(sql, tx.Connection, tx) { CommandTimeout = 5 };
        cmd.Parameters.AddWithValue("i", domain.Installation);
        cmd.Parameters.AddWithValue("realm", domain.Realm.ToByteArray(true));
        cmd.Parameters.AddWithValue("s", subject);
        cmd.Parameters.AddWithValue("e", epoch);
        cmd.Parameters.AddWithValue("handle", SHA256.HashData(Base64Url.DecodeFromChars(reference)));
        await using var row = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        if (!await row.ReadAsync(token).ConfigureAwait(false))
        {
            return null;
        }
        var intent = new AdmissionIntent(domain.Installation, epoch, row.GetGuid(0), row.GetGuid(1),
            AdmissionEvents.Bound | AdmissionEvents.Issued);
        var result = (intent, row.GetGuid(2), row.GetInt64(3));
        return await row.ReadAsync(token).ConfigureAwait(false) ? null : result;
    }
}
