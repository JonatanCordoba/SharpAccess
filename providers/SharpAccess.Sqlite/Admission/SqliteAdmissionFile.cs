using System.Data;
using Microsoft.Data.Sqlite;

namespace SharpAccess.Sqlite.Admission;

// Only a commissioned, owner-controlled directory may be supplied. The deployment owner must
// exclude hard links, renames, foreign processes and ACL changes for the lifetime of the file.
internal static class SqliteAdmissionFile
{
    // Rebuild options from the one approved path. Never invoke a connection factory, copy
    // arbitrary connection options, create a directory or join a shared connection cache.
    internal static SqliteConnection Open(string approvedPath, SqliteConnectionStringBuilder? supplied,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var file = Select(approvedPath, supplied);
        CheckBoundary(file);
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = approvedPath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
            DefaultTimeout = 1,
            ForeignKeys = true
        };
        var db = new SqliteConnection(options.ConnectionString);
        try
        {
            db.Open();
            CheckBoundary(new FileInfo(approvedPath));
            using var command = db.CreateCommand();
            command.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA synchronous=FULL; PRAGMA main.journal_mode";
            if (command.ExecuteScalar() is not ("wal" or "delete"))
            {
                throw new InvalidOperationException("Unsupported journal.");
            }
            token.ThrowIfCancellationRequested();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    // The caller must keep this reservation through the final authoritative read and local commit.
    // Busy waits are synchronous in this driver. Observe cancellation again after acquisition.
    internal static SqliteTransaction Reserve(SqliteConnection db, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var tx = db.BeginTransaction(IsolationLevel.Serializable, deferred: false);
        if (token.IsCancellationRequested)
        {
            tx.Dispose();
            token.ThrowIfCancellationRequested();
        }
        return tx;
    }

    // Pin both host-supplied and default paths to one absolute, canonical file without redirected parents.
    private static FileInfo Select(string approvedPath, SqliteConnectionStringBuilder? supplied)
    {
        if (!Path.IsPathFullyQualified(approvedPath) || Path.GetFullPath(approvedPath) != approvedPath
            || supplied is not null && (supplied.DataSource != approvedPath || supplied.Mode != SqliteOpenMode.ReadWrite))
        {
            throw new ArgumentException("Unapproved file selection.");
        }

        var file = new FileInfo(approvedPath);
        for (var directory = file.Directory; directory is not null; directory = directory.Parent)
        {
            if (directory.LinkTarget is not null)
            {
                throw new InvalidOperationException("Redirected directory.");
            }
        }
        return file;
    }

    // Reject missing, empty and redirected paths. Symlinked sidecars can redirect SQLite writes.
    // ACLs and device/inode pinning remain commissioning obligations of the trusted file owner.
    private static void CheckBoundary(FileInfo file)
    {
        if (!file.Exists || file.Length < 100 || file.LinkTarget is not null)
        {
            throw new InvalidDataException("Existing database required.");
        }

        if (!OperatingSystem.IsWindows()
            && (((int)file.UnixFileMode | (int)file.Directory!.UnixFileMode) & 63) != 0)
        {
            throw new InvalidOperationException("Private deployment required.");
        }
        foreach (var suffix in new[] { "-journal", "-wal", "-shm" })
        {
            if (new FileInfo(file.FullName + suffix).LinkTarget is not null)
            {
                throw new InvalidOperationException("Redirected sidecar.");
            }
        }
    }
}
