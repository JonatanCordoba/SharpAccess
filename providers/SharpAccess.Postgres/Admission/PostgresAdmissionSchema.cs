using System.Data;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace SharpAccess.Postgres.Admission;

// The deployment owner supplies the database, namespaces, policies and independent installation record.
// A spent permit cannot authorize reconstruction even if every candidate object disappeared.
internal static class PostgresAdmissionSchema
{
    // Deterministic initial migration for external review. No host objects, repair or grants to PUBLIC.
    internal const string Migration = """
        CREATE TABLE sa_candidate.ledger(
            ordinal integer PRIMARY KEY CHECK(ordinal = 1),
            digest bytea NOT NULL CHECK(octet_length(digest) = 32));
        CREATE TABLE sa_candidate.subject(
            k bytea PRIMARY KEY CHECK(octet_length(k) BETWEEN 39 AND 310
                AND get_byte(k,0)=1 AND get_byte(k,octet_length(k)-17)=1
                AND right(encode(k,'hex'),32) <> repeat('0',32)),
            s uuid UNIQUE NOT NULL CHECK(s <> '00000000-0000-0000-0000-000000000000'),
            v bigint NOT NULL DEFAULT 0 CHECK(v >= 0),
            retired bigint CHECK(retired >= 0),
            event_id uuid UNIQUE,
            CHECK((retired IS NULL) = (event_id IS NULL)));
        CREATE TABLE sa_candidate.current_slot(
            locator bytea PRIMARY KEY CHECK(octet_length(locator) BETWEEN 22 AND 293),
            k bytea NOT NULL UNIQUE REFERENCES sa_candidate.subject(k),
            CHECK(locator = substring(k FROM 1 FOR octet_length(k)-17)));
        CREATE TABLE sa_candidate.receipt(
            operation uuid PRIMARY KEY, binding uuid UNIQUE NOT NULL, nonce uuid UNIQUE NOT NULL,
            s uuid NOT NULL REFERENCES sa_candidate.subject(s),
            epoch bigint NOT NULL CHECK(epoch >= 0), h bigint NOT NULL CHECK(h >= 0),
            v bigint NOT NULL CHECK(v >= 0), required integer NOT NULL CHECK(required IN (2,3,4,8)),
            invalidated bigint CHECK(invalidated > v));
        CREATE TABLE sa_candidate.audit(
            operation uuid NOT NULL REFERENCES sa_candidate.receipt(operation),
            slot integer NOT NULL CHECK(slot IN (1,2,4,8,16)),
            observed timestamptz NOT NULL DEFAULT clock_timestamp(),
            PRIMARY KEY(operation,slot));
        CREATE TABLE sa_candidate.access_context(
            handle bytea PRIMARY KEY CHECK(octet_length(handle) = 32),
            operation uuid UNIQUE NOT NULL REFERENCES sa_candidate.receipt(operation),
            expires timestamptz NOT NULL);
        """;

    // Fingerprint the reserved namespace, column definitions, constraints and indexes at installation.
    // Unexpected rules, functions, partitions, user triggers or policies disqualify this deployment.
    private const string Shape = """
        WITH ns AS (SELECT oid FROM pg_catalog.pg_namespace WHERE nspname='sa_candidate'),
        relations AS (
            SELECT c.oid,c.relname,c.relkind,c.relowner,c.relpersistence,c.relrowsecurity
            FROM pg_catalog.pg_class c JOIN ns ON c.relnamespace=ns.oid
        ), details AS (
            SELECT jsonb_build_array('r',relname,relkind,pg_get_userbyid(relowner),
                relpersistence,relrowsecurity)::text AS part FROM relations
            UNION ALL
            SELECT jsonb_build_array('a',r.relname,a.attnum,a.attname,a.atttypid,a.atttypmod,
                a.attnotnull,a.attisdropped,a.attidentity,a.attgenerated,
                pg_get_expr(d.adbin,d.adrelid))::text
            FROM relations r JOIN pg_catalog.pg_attribute a ON a.attrelid=r.oid
            LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid=r.oid AND d.adnum=a.attnum
            WHERE a.attnum>0
            UNION ALL
            SELECT jsonb_build_array('c',r.relname,c.conname,pg_get_constraintdef(c.oid),c.convalidated)::text
            FROM relations r JOIN pg_catalog.pg_constraint c ON c.conrelid=r.oid
            UNION ALL
            SELECT jsonb_build_array('i',r.relname,pg_get_indexdef(r.oid),i.indisvalid,i.indisready)::text
            FROM relations r JOIN pg_catalog.pg_index i ON i.indexrelid=r.oid
        )
        SELECT sha256(convert_to(string_agg(part, E'\n' ORDER BY part COLLATE "C"),'UTF8'))
        FROM details
        HAVING (SELECT count(*) FROM relations WHERE relkind='r')=6
          AND NOT EXISTS (SELECT FROM pg_proc p JOIN ns ON ns.oid=p.pronamespace)
          AND NOT EXISTS (SELECT FROM relations r JOIN pg_trigger t ON t.tgrelid=r.oid WHERE NOT t.tgisinternal)
          AND NOT EXISTS (SELECT FROM relations r JOIN pg_rewrite w ON w.ev_class=r.oid)
          AND NOT EXISTS (SELECT FROM relations r JOIN pg_policy p ON p.polrelid=r.oid)
          AND NOT EXISTS (SELECT FROM relations r JOIN pg_inherits h ON h.inhparent=r.oid OR h.inhrelid=r.oid);
        """;

    // Serialize independent bootstrap and validation attempts in the existing selected database.
    // Read Committed gives the waiter a new snapshot after the advisory lock has been granted.
    internal static async Task PrepareAsync(NpgsqlTransaction tx, Guid installation, bool ensure,
        CancellationToken cancellationToken)
    {
        if (installation == Guid.Empty || tx.IsolationLevel != IsolationLevel.ReadCommitted)
        {
            throw new ArgumentException("Invalid bootstrap scope.");
        }

        const string guard = """
            SET LOCAL search_path = pg_catalog, pg_temp;
            SET LOCAL lock_timeout = '1500ms';
            SET LOCAL statement_timeout = '5s';
            SELECT pg_advisory_xact_lock(1380012081, 1);
            """;
        await using var command = new NpgsqlCommand(guard, tx.Connection, tx) { CommandTimeout = 5 };
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        command.CommandText = """
            SELECT shape FROM sa_deployment.permit
            WHERE installation=$1 AND db=current_database() AND enabled AND NOT pg_is_in_recovery()
              AND to_regnamespace('sa_candidate') IS NOT NULL
              AND host_anchor=to_regclass('sa_host.anchor')
              AND host_reader=to_regprocedure('sa_host.current_state(uuid,bytea)')
              AND reader_digest=sha256(convert_to(pg_get_functiondef(host_reader),'UTF8'))
              AND EXISTS (SELECT FROM pg_proc WHERE oid=host_reader AND prosecdef
                  AND provolatile='v' AND proconfig @> ARRAY['search_path=pg_catalog, pg_temp'])
              AND (SELECT array_agg(attname::text ORDER BY attnum) FROM pg_attribute
                   WHERE attrelid=host_anchor AND attnum>0 AND NOT attisdropped)
                    = ARRAY['locator','installation','incarnation','h','hash','active','verified','deleted','policy']
            """;
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = installation });
        var recorded = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (recorded is DBNull && ensure)
        {
            await InitializeAsync(command, installation, cancellationToken).ConfigureAwait(false);
        }
        else if (recorded is not byte[] expected
            || !(await ReadShapeAsync(command, cancellationToken).ConfigureAwait(false)).SequenceEqual(expected))
        {
            throw new InvalidOperationException("Installation or schema is not admitted.");
        }

        command.Parameters.Clear();
        command.CommandText = "SELECT digest FROM sa_candidate.ledger WHERE ordinal=1";
        if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not byte[] digest
            || !digest.SequenceEqual(Checksum()))
        {
            throw new InvalidOperationException("Migration ledger mismatch.");
        }
    }

    // Hash a single canonical byte sequence independent of the source checkout's line endings.
    private static byte[] Checksum() =>
        SHA256.HashData(Encoding.UTF8.GetBytes(Migration.ReplaceLineEndings("\n")));

    // No creation until a positive permit and completely empty reserved namespace are both established.
    private static async Task InitializeAsync(NpgsqlCommand command, Guid installation, CancellationToken token)
    {
        command.Parameters.Clear();
        command.CommandText = """
            SELECT NOT EXISTS (SELECT FROM pg_class WHERE relnamespace='sa_candidate'::regnamespace)
              AND NOT EXISTS (SELECT FROM pg_type WHERE typnamespace='sa_candidate'::regnamespace)
              AND NOT EXISTS (SELECT FROM pg_proc WHERE pronamespace='sa_candidate'::regnamespace)
            """;
        if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is not true)
        {
            throw new InvalidOperationException("Reserved namespace collision.");
        }

        command.CommandText = Migration;
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        command.CommandText = "INSERT INTO sa_candidate.ledger VALUES(1,$1)";
        command.Parameters.Add(new NpgsqlParameter<byte[]> { TypedValue = Checksum() });
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        var shape = await ReadShapeAsync(command, token).ConfigureAwait(false);
        command.CommandText = """
            UPDATE sa_deployment.permit SET shape=$1
            WHERE installation=$2 AND shape IS NULL AND enabled AND db=current_database()
            """;
        command.Parameters.Add(new NpgsqlParameter<byte[]> { TypedValue = shape });
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = installation });
        if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
        {
            throw new InvalidOperationException("Bootstrap permit lost.");
        }
    }

    // Restrict metadata reads to the owned schema and verify at least the expected table set.
    private static async Task<byte[]> ReadShapeAsync(NpgsqlCommand command, CancellationToken token)
    {
        command.Parameters.Clear();
        command.CommandText = Shape;
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) as byte[]
            ?? throw new InvalidOperationException("Unexpected installation shape.");
    }
}
