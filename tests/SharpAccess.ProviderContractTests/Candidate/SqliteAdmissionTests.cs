using System.Data;
using Microsoft.Data.Sqlite;
using SharpAccess.Sqlite.Admission;
using Xunit;

namespace SharpAccess.ProviderContractTests;

// Explicit real-file commissioning. Only this fixture creates the database and host-owned tables.
[Trait("Provider", "Sqlite")]
public sealed class SqliteAdmissionTests
{
    // Exercise both real SQLite journal modes on separate files and independent physical handles.
    [Fact] [Trait("MutationInvariant", "FileTimeout")]
    [Trait("MutationInvariant", "ExistingSelection")]
    [Trait("MutationInvariant", "FileBoundary")]
    [Trait("MutationInvariant", "ImmediateReservation")]
    [Trait("MutationInvariant", "SqliteInitialization")]
    [Trait("MutationInvariant", "SqliteLedger")]
    [Trait("MutationInvariant", "SqliteShape")]
    public void RequireExistingFile()
    {
        foreach (var journal in new[] { "wal", "delete" })
        {
            var folder = Directory.CreateTempSubdirectory();
            try
            {
                var path = Path.Combine(folder.FullName, "controlled.db");
                var supplied = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite };
                Assert.Throws<InvalidDataException>(() => SqliteAdmissionFile.Open(path, null, default));
                Assert.Throws<InvalidDataException>(() => SqliteAdmissionFile.Open(path, supplied, default));
                Assert.False(File.Exists(path));
                Assert.Throws<ArgumentException>(() => SqliteAdmissionFile.Open("relative", null, default));
                Assert.Throws<ArgumentException>(() => SqliteAdmissionFile.Open(Path.Combine(folder.FullName, ".", "x"), null, default));
                var damaged = path + ".damaged";
                File.WriteAllBytes(damaged, Enumerable.Repeat((byte)42, 1024).ToArray());
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(damaged, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                Assert.Throws<SqliteException>(() => SqliteAdmissionFile.Open(damaged, null, default));
                var installation = Guid.NewGuid();
                var realm = Guid.NewGuid();
                Commission(path, journal, installation, realm);
                supplied.Mode = SqliteOpenMode.ReadWriteCreate;
                Assert.Throws<ArgumentException>(() => SqliteAdmissionFile.Open(path, supplied, default));
                supplied.Mode = SqliteOpenMode.ReadWrite;
                supplied.DataSource = path + ".other";
                Assert.Throws<ArgumentException>(() => SqliteAdmissionFile.Open(path, supplied, default));
                supplied.DataSource = path;
                if (!OperatingSystem.IsWindows())
                {
                    var link = File.CreateSymbolicLink(path + ".link", path);
                    Assert.Throws<InvalidDataException>(() => SqliteAdmissionFile.Open(link.FullName, null, default));
                    var alias = Directory.CreateSymbolicLink(path + ".alias", folder.FullName);
                    Assert.Throws<InvalidOperationException>(() => SqliteAdmissionFile.Open(Path.Combine(alias.FullName, "controlled.db"), null, default));
                    alias.Delete();
                    var sidecar = File.CreateSymbolicLink(path + "-journal", path + ".other");
                    Assert.Throws<InvalidOperationException>(() => SqliteAdmissionFile.Open(path, null, default));
                    sidecar.Delete();
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);
                    Assert.Throws<InvalidOperationException>(() => SqliteAdmissionFile.Open(path, null, default));
                    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                using var first = SqliteAdmissionFile.Open(path, supplied, default);
                using var second = SqliteAdmissionFile.Open(path, null, default);
                var actual = new SqliteConnectionStringBuilder(first.ConnectionString);
                Assert.Equal(SqliteOpenMode.ReadWrite, actual.Mode);
                Assert.False(actual.Pooling);
                Assert.Equal(1, actual.DefaultTimeout);
                using var cancelled = new CancellationTokenSource();
                cancelled.Cancel();
                Assert.Throws<OperationCanceledException>(() => SqliteAdmissionFile.Open(path, null, cancelled.Token));
                Assert.Throws<OperationCanceledException>(() => SqliteAdmissionFile.Reserve(first, cancelled.Token));
                using (var held = SqliteAdmissionFile.Reserve(first, default))
                {
                    var busy = Assert.Throws<SqliteException>(() => second.BeginTransaction(IsolationLevel.Serializable, deferred: false));
                    Assert.Equal(5, busy.SqliteErrorCode);
                    Assert.Throws<OperationCanceledException>(() => SqliteAdmissionSchema.Prepare(held, installation, realm, 1, true, cancelled.Token));
                    Assert.Throws<InvalidOperationException>(() => SqliteAdmissionSchema.Prepare(held, installation, realm, 1, false, default));
                    SqliteAdmissionSchema.Prepare(held, installation, realm, 1, true, default);
                    held.Rollback();
                }
                using (var retry = SqliteAdmissionFile.Reserve(second, default))
                {
                    SqliteAdmissionSchema.Prepare(retry, installation, realm, 1, true, default);
                    retry.Commit();
                }
                using var tx = SqliteAdmissionFile.Reserve(first, default);
                SqliteAdmissionSchema.Prepare(tx, installation, realm, 1, false, default);
                SqliteAdmissionSchema.Prepare(tx, installation, realm, 1, true, default);
                Assert.Throws<ArgumentException>(() => SqliteAdmissionSchema.Prepare(tx, Guid.Empty, realm, 1, true, default));
                Assert.Throws<ArgumentException>(() => SqliteAdmissionSchema.Prepare(tx, installation, Guid.Empty, 1, true, default));
                Assert.Throws<ArgumentException>(() => SqliteAdmissionSchema.Prepare(tx, installation, realm, -1, true, default));
                Assert.Throws<InvalidOperationException>(() => SqliteAdmissionSchema.Prepare(tx, installation, realm, 2, true, default));
                Assert.Throws<InvalidOperationException>(() => SqliteAdmissionSchema.Prepare(tx, Guid.NewGuid(), realm, 1, true, default));
                Assert.Throws<InvalidOperationException>(() => SqliteAdmissionSchema.Prepare(tx, installation, Guid.NewGuid(), 1, true, default));
                using var cmd = first.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT count(*) FROM host_anchor";
                Assert.Equal(0L, cmd.ExecuteScalar());
                tx.Save("valid");
                cmd.CommandText = "UPDATE sa_ledger SET digest=zeroblob(32)";
                cmd.ExecuteNonQuery();
                Assert.Throws<InvalidOperationException>(() => SqliteAdmissionSchema.Prepare(tx, installation, realm, 1, false, default));
                tx.Rollback("valid");
                cmd.CommandText = "DROP TABLE sa_access";
                cmd.ExecuteNonQuery();
                Assert.Throws<InvalidOperationException>(() => SqliteAdmissionSchema.Prepare(tx, installation, realm, 1, true, default));
                tx.Rollback("valid");
                foreach (var damage in new[] { "DROP TABLE host_anchor", "DROP TABLE deployment",
                    "DROP TABLE sa_ledger", "DELETE FROM sa_ledger", "UPDATE deployment SET spent=0",
                    "ALTER TABLE sa_subject ADD extras TEXT", "CREATE INDEX rogue ON sa_subject(v)" })
                {
                    cmd.CommandText = damage;
                    cmd.ExecuteNonQuery();
                    Assert.Throws<InvalidOperationException>(() => SqliteAdmissionSchema.Prepare(tx, installation, realm, 1, true, default));
                    tx.Rollback("valid");
                }
                tx.Rollback();
                if (journal == "delete")
                {
                    using var read = second.BeginTransaction(IsolationLevel.Serializable, deferred: true);
                    using var observation = second.CreateCommand();
                    observation.Transaction = read;
                    observation.CommandText = "SELECT epoch FROM deployment";
                    Assert.Equal(1L, observation.ExecuteScalar());
                    using var busy = SqliteAdmissionFile.Reserve(first, default);
                    cmd.Transaction = busy;
                    cmd.CommandText = "DELETE FROM sa_ledger";
                    cmd.ExecuteNonQuery();
                    Assert.Equal(5, Assert.Throws<SqliteException>(busy.Commit).SqliteErrorCode);
                    busy.Rollback();
                    read.Rollback();
                }
                using var fresh = SqliteAdmissionFile.Reserve(second, default);
                SqliteAdmissionSchema.Prepare(fresh, installation, realm, 1, false, default);
                fresh.Commit();
            }
            finally
            {
                folder.Delete(recursive: true);
            }
        }
    }

    // Only a fresh private test path is allowed. Host DDL is intentionally independent of product SQL.
    internal static void Commission(string path, string journal, Guid installation, Guid realm)
    {
        var fixture = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
        using var db = new SqliteConnection(fixture.ConnectionString);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = journal == "wal" ? "PRAGMA journal_mode=wal" : "PRAGMA journal_mode=delete";
        Assert.Equal(journal, command.ExecuteScalar());
        command.CommandText = """
            CREATE TABLE host_anchor(locator BLOB PRIMARY KEY,life BLOB NOT NULL,h INTEGER NOT NULL CHECK(h>=0),eligible INTEGER NOT NULL,terminal INTEGER NOT NULL,encoded TEXT NOT NULL) STRICT;
            CREATE TABLE deployment(i BLOB PRIMARY KEY,realm BLOB NOT NULL,epoch INTEGER NOT NULL CHECK(epoch>=0),enabled INTEGER NOT NULL,spent INTEGER NOT NULL) STRICT;
            INSERT INTO deployment VALUES(@i,@realm,1,1,0);
            """;
        command.Parameters.AddWithValue("@i", installation.ToByteArray(true));
        command.Parameters.AddWithValue("@realm", realm.ToByteArray(true));
        command.ExecuteNonQuery();
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
