using System.Data;
using Npgsql;
using SharpAccess.Identity;

namespace SharpAccess.Postgres.Admission;

// The provider owns this transaction. The caller must retain it through spend, audit and commit.
// A host routine is supplied by the deployment, never installed by this reader.
internal static class PostgresHostFence
{
    // Read the exact current incarnation on the writable primary under a lasting share lock.
    // The proof carries the original monotonic start. Recheck it after any lock wait.
    internal static async Task<bool> MatchesAsync(
        NpgsqlTransaction transaction, CredentialAuthority.Proof proof, AdmissionChallenge expected,
        SecuritySubject candidate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (transaction.IsolationLevel != IsolationLevel.ReadCommitted
            || !expected.IsBound() || !proof.Matches(expected, expected.State, candidate))
        {
            return false;
        }

        var key = expected.State.Key.Encode();
        const string sql = """
            SELECT lifetime, revision, eligible, terminal
            FROM sa_host.current_state($1, $2)
            WHERE NOT pg_catalog.pg_is_in_recovery()
              AND pg_catalog.current_setting('transaction_read_only') = 'off'
            LIMIT 2
            """;
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction) { CommandTimeout = 5 };
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = expected.State.Domain.Installation });
        command.Parameters.Add(new NpgsqlParameter<byte[]> { TypedValue = key[..^17] });
        await using var rows = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await rows.ReadAsync(cancellationToken).ConfigureAwait(false)
            || Rejected(rows, key, expected))
        {
            return false;
        }

        return !await rows.ReadAsync(cancellationToken).ConfigureAwait(false)
            && proof.Matches(expected, expected.State, candidate);
    }

    // A matching revision is valid only for the exact incarnation while it is eligible and nonterminal.
    private static bool Rejected(NpgsqlDataReader rows, byte[] key, AdmissionChallenge expected)
    {
        return rows.GetGuid(0) != new Guid(key.AsSpan(^16), bigEndian: true)
            || rows.GetInt64(1) != expected.State.Host
            || !rows.GetBoolean(2) || rows.GetBoolean(3);
    }
}
