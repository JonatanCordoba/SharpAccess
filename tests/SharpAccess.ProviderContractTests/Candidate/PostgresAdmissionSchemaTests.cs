using System.Data;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using SharpAccess.Postgres.Admission;
using Xunit;

namespace SharpAccess.ProviderContractTests;

// Only the opt-in scratch fixture provides deployment controls. No customer or runtime setup.
[Trait("Provider", "Postgres")]
public sealed class PostgresAdmissionSchemaTests
{
    // A schema, independent permit, exact approved digest and complete postcondition must agree.
    [PostgresFact]
    [Trait("MutationInvariant", "PostgresPermit")]
    [Trait("MutationInvariant", "PostgresShape")]
    [Trait("MutationInvariant", "PostgresDigest")]
    [Trait("MutationInvariant", "PostgresInstall")]
    public async Task RequireIntactInstallation()
    {
        var id = Guid.NewGuid();
        await using var db = new NpgsqlConnection(PostgresProviderContractTestSupport.RequireConnectionString());
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using var setup = db.CreateCommand();
        setup.Transaction = tx;
        setup.CommandText = """
            CREATE SCHEMA sa_candidate;
            CREATE SCHEMA sa_deployment;
            CREATE SCHEMA sa_host;
            CREATE TABLE sa_deployment.permit(installation uuid PRIMARY KEY,db name,enabled boolean,shape bytea,
                host_anchor regclass,host_reader regprocedure,reader_digest bytea);
            INSERT INTO sa_deployment.permit VALUES(@id,current_database(),true,NULL,NULL,NULL,NULL);
            """;
        setup.Parameters.AddWithValue("id", id);
        await setup.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => PostgresAdmissionSchema.PrepareAsync(tx, Guid.Empty, true, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresAdmissionSchema.PrepareAsync(tx, id, true, default));
        setup.CommandText = """
            CREATE TABLE sa_host.anchor(locator bytea PRIMARY KEY, installation uuid, incarnation uuid,
                h bigint, hash text, active boolean, verified boolean, deleted boolean, policy boolean);
            CREATE FUNCTION sa_host.current_state(uuid,bytea)
            RETURNS TABLE(lifetime uuid, revision bigint, eligible boolean, terminal boolean)
            LANGUAGE sql SECURITY DEFINER VOLATILE SET search_path=pg_catalog, pg_temp AS $fixture$
                SELECT incarnation,h,active AND verified AND policy AND NOT deleted,deleted
                FROM sa_host.anchor WHERE installation=$1 AND locator=$2 FOR SHARE
            $fixture$;
            SET LOCAL search_path=pg_catalog,pg_temp;
            UPDATE sa_deployment.permit SET host_anchor='sa_host.anchor'::regclass,
                host_reader='sa_host.current_state(uuid,bytea)'::regprocedure,
                reader_digest=sha256(convert_to(pg_get_functiondef('sa_host.current_state(uuid,bytea)'::regprocedure),'UTF8'));
            """;
        await setup.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresAdmissionSchema.PrepareAsync(tx, id, false, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresAdmissionSchema.PrepareAsync(tx, Guid.NewGuid(), true, default));
        await tx.SaveAsync("empty");
        setup.CommandText = "CREATE TABLE sa_candidate.unexpected(value integer)";
        await setup.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresAdmissionSchema.PrepareAsync(tx, id, true, default));
        await tx.RollbackAsync("empty");
        await PostgresAdmissionSchema.PrepareAsync(tx, id, true, default);
        setup.CommandText = "SELECT digest FROM sa_candidate.ledger WHERE ordinal=1";
        byte[] expected = SHA256.HashData(Encoding.UTF8.GetBytes(PostgresAdmissionSchema.Migration.ReplaceLineEndings("\n")));
        Assert.Equal(expected, Assert.IsType<byte[]>(await setup.ExecuteScalarAsync()));
        await tx.RollbackAsync("empty");
        setup.CommandText = "SELECT shape IS NULL AND to_regclass('sa_candidate.ledger') IS NULL FROM sa_deployment.permit";
        Assert.True(Assert.IsType<bool>(await setup.ExecuteScalarAsync()));
        await PostgresAdmissionSchema.PrepareAsync(tx, id, true, default);
        await PostgresAdmissionSchema.PrepareAsync(tx, id, false, default);
        await PostgresAdmissionSchema.PrepareAsync(tx, id, true, default);
        await tx.SaveAsync("complete");
        setup.CommandText = "ALTER TABLE sa_candidate.audit ADD COLUMN injected integer";
        await setup.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresAdmissionSchema.PrepareAsync(tx, id, true, default));
        await tx.RollbackAsync("complete");
        setup.CommandText = "UPDATE sa_candidate.ledger SET digest=sha256('altered'::bytea)";
        await setup.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresAdmissionSchema.PrepareAsync(tx, id, false, default));
        await tx.RollbackAsync("complete");
        setup.CommandText = "DROP TABLE sa_candidate.ledger";
        await setup.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresAdmissionSchema.PrepareAsync(tx, id, true, default));
        await tx.RollbackAsync("complete");
        setup.CommandText = "UPDATE sa_deployment.permit SET enabled=false";
        await setup.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresAdmissionSchema.PrepareAsync(tx, id, true, default));
        await tx.RollbackAsync("empty");
        setup.CommandText = "CREATE RULE lost_permit AS ON UPDATE TO sa_deployment.permit DO INSTEAD NOTHING";
        await setup.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresAdmissionSchema.PrepareAsync(tx, id, true, default));
        await tx.RollbackAsync();
    }
}
