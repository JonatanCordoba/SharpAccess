using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace SharpAccess.Sqlite.Admission;

// Validate the exact commissioned text, including constraints, before permitting candidate use.
// Only the deployment owner installs the anchor and permit. The permit alone cannot detect restore.
internal static class SqliteAdmissionSchema
{
    // Compare against existing declarations only. Never execute these host or permit contracts.
    private const string Host = "CREATE TABLE host_anchor(locator BLOB PRIMARY KEY,life BLOB NOT NULL,h INTEGER NOT NULL CHECK(h>=0),eligible INTEGER NOT NULL,terminal INTEGER NOT NULL,encoded TEXT NOT NULL) STRICT";
    private const string Permit = "CREATE TABLE deployment(i BLOB PRIMARY KEY,realm BLOB NOT NULL,epoch INTEGER NOT NULL CHECK(epoch>=0),enabled INTEGER NOT NULL,spent INTEGER NOT NULL) STRICT";

    // These are the only statements permitted to create objects in an initialized, selected file.
    internal const string Migration = """
        CREATE TABLE sa_ledger(id INTEGER PRIMARY KEY CHECK(id=1),digest BLOB NOT NULL) STRICT;
        CREATE TABLE sa_subject(k BLOB PRIMARY KEY CHECK(length(k) BETWEEN 39 AND 310 AND substr(k,1,1)=x'01'
            AND substr(k,-17,1)=x'01' AND substr(k,-16)<>zeroblob(16)),
            s BLOB NOT NULL UNIQUE CHECK(length(s)=16 AND s<>zeroblob(16)),v INTEGER NOT NULL DEFAULT 0 CHECK(v>=0),
            retired INTEGER CHECK(retired>=0),event BLOB UNIQUE,CHECK((retired IS NULL)=(event IS NULL))) STRICT;
        CREATE TABLE sa_current(locator BLOB PRIMARY KEY,k BLOB NOT NULL UNIQUE REFERENCES sa_subject(k),
            CHECK(locator=substr(k,1,length(k)-17))) STRICT;
        CREATE TABLE sa_receipt(op BLOB PRIMARY KEY,binding BLOB NOT NULL UNIQUE,nonce BLOB NOT NULL UNIQUE,
            s BLOB NOT NULL REFERENCES sa_subject(s),epoch INTEGER NOT NULL CHECK(epoch>=0),
            h INTEGER NOT NULL CHECK(h>=0),v INTEGER NOT NULL CHECK(v>=0),required INTEGER NOT NULL CHECK(required IN (2,3,4,8)),
            invalidated INTEGER CHECK(invalidated>v)) STRICT;
        CREATE TABLE sa_audit(op BLOB NOT NULL REFERENCES sa_receipt(op),slot INTEGER NOT NULL CHECK(slot IN (1,2,4,8,16)),
            observed INTEGER NOT NULL DEFAULT(unixepoch()),PRIMARY KEY(op,slot)) STRICT;
        CREATE TABLE sa_access(handle BLOB PRIMARY KEY CHECK(length(handle)=32),
            op BLOB NOT NULL UNIQUE REFERENCES sa_receipt(op),expires INTEGER NOT NULL) STRICT;
        """;

    // The deployment owner must independently authorize initialization. Never infer it from absence.
    // Keep the reservation until the permit, ledger and verified schema commit in one transaction.
    internal static void Prepare(SqliteTransaction tx, Guid installation, Guid realm, long epoch,
        bool ensure, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (installation == Guid.Empty || realm == Guid.Empty || epoch < 0)
        {
            throw new ArgumentException("Unbound installation.");
        }
        using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        var script = Migration.ReplaceLineEndings("\n");
        var expected = script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(script));
        var shape = ApplyPermit(cmd, installation, realm, epoch, ensure, script, digest);
        if (!shape.SetEquals(expected))
        {
            throw new InvalidOperationException("Incorrect owned schema.");
        }
        cmd.CommandText = "SELECT 1 FROM main.sa_ledger WHERE id=1 AND digest=@d";
        if (cmd.ExecuteScalar() is not 1L)
        {
            throw new InvalidOperationException("Missing or mismatched ledger.");
        }
        token.ThrowIfCancellationRequested();
    }

    // Read and consume the exact one-use deployment permit under the same reservation as the migration.
    private static HashSet<string> ApplyPermit(SqliteCommand cmd, Guid installation, Guid realm, long epoch,
        bool ensure, string script, byte[] digest)
    {
        var shape = ReadShape(cmd);
        cmd.Parameters.AddWithValue("@i", installation.ToByteArray(true));
        cmd.Parameters.AddWithValue("@r", realm.ToByteArray(true));
        cmd.Parameters.AddWithValue("@e", epoch);
        cmd.Parameters.AddWithValue("@d", digest);
        cmd.CommandText = "SELECT spent FROM main.deployment WHERE i=@i AND realm=@r AND epoch=@e AND enabled=1";
        var spent = cmd.ExecuteScalar();
        if (spent is 0L && ensure && shape.Count == 0)
        {
            cmd.CommandText = script;
            cmd.ExecuteNonQuery();
            cmd.CommandText = "INSERT INTO main.sa_ledger VALUES(1,@d)";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "UPDATE main.deployment SET spent=1 WHERE i=@i AND realm=@r AND epoch=@e AND enabled=1 AND spent=0";
            if (cmd.ExecuteNonQuery() != 1)
            {
                throw new InvalidOperationException("Permit lost.");
            }
            shape = ReadShape(cmd);
        }
        else if (spent is not 1L)
        {
            throw new InvalidOperationException("Initialization denied.");
        }
        return shape;
    }

    // Only a fixed host fixture is admitted. Reject extra triggers, views and indexes on protected
    // tables. Automatic indexes have no SQL text and are derived from the checked declarations.
    private static HashSet<string> ReadShape(SqliteCommand command)
    {
        command.CommandText = """
            SELECT sql FROM main.sqlite_schema WHERE sql IS NOT NULL AND
                (lower(tbl_name) GLOB 'sa_*'
                 OR lower(name) GLOB 'sa_*' OR lower(tbl_name) IN ('host_anchor','deployment'))
            LIMIT 9
            """;
        using var rows = command.ExecuteReader();
        var declarations = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read())
        {
            declarations.Add(rows.GetString(0).ReplaceLineEndings("\n"));
        }
        if (!declarations.Remove(Host) || !declarations.Remove(Permit))
        {
            throw new InvalidOperationException("Host or deployment contract unavailable.");
        }
        return declarations;
    }
}
