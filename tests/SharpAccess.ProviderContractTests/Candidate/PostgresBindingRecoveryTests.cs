using System.Data;
using Npgsql;
using SharpAccess.Identity;
using SharpAccess.Postgres.Admission;
using Xunit;

namespace SharpAccess.ProviderContractTests;

// Seed controlled local evidence independently of the writer. Force each compensation fault in PostgreSQL.
[Trait("Provider", "Postgres")]
public sealed class PostgresBindingRecoveryTests
{
    // A local pending decision survives absence. Conflicting evidence quarantines. Audit and V move together once.
    [PostgresFact]
    [Trait("MutationInvariant", "RecoverGeneration")]
    [Trait("MutationInvariant", "RecoverIdentity")]
    [Trait("MutationInvariant", "RecoverCompensate")]
    public async Task InvalidateOnce()
    {
        var intent = new AdmissionIntent(Guid.NewGuid(), 1, Guid.NewGuid(), Guid.NewGuid(),
            AdmissionEvents.Bound | AdmissionEvents.Issued);
        var subject = Guid.NewGuid();
        var nonce = Guid.NewGuid();
        var fence = new RecoveryFence(intent.Installation, 1, true, true, true);
        var claim = (intent, nonce, subject, 17L);
        await using var db = new NpgsqlConnection(PostgresProviderContractTestSupport.RequireConnectionString());
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE SCHEMA sa_candidate;
            CREATE SCHEMA sa_deployment;
            CREATE TABLE sa_deployment.authority(i uuid PRIMARY KEY,e bigint);
            INSERT INTO sa_deployment.authority VALUES(@i,1);
            CREATE FUNCTION sa_deployment.current_epoch(uuid) RETURNS bigint LANGUAGE sql VOLATILE AS $epoch$
                SELECT e FROM sa_deployment.authority WHERE i=$1 FOR SHARE
            $epoch$;
            """ + PostgresAdmissionSchema.Migration;
        cmd.Parameters.AddWithValue("i", intent.Installation);
        await cmd.ExecuteNonQueryAsync();
        Assert.Equal(AdmissionResolution.Hold, await PostgresBindingRecovery.ReconcileAsync(tx, fence, claim, default));
        Assert.False(await PostgresBindingRecovery.FenceAsync(tx, intent with { Epoch = 0 }, default));
        Assert.False(await PostgresBindingRecovery.FenceAsync(tx, intent with { Installation = Guid.NewGuid() }, default));
        var key = HostIdentityKey.Create(Guid.NewGuid(), null, "a", Guid.NewGuid()).Encode();
        cmd.Parameters.AddWithValue("k", key);
        cmd.Parameters.AddWithValue("l", key[..^17]);
        cmd.Parameters.AddWithValue("s", subject);
        cmd.Parameters.AddWithValue("op", intent.Operation);
        cmd.Parameters.AddWithValue("binding", intent.Binding);
        cmd.Parameters.AddWithValue("n", nonce);
        cmd.CommandText = """
            INSERT INTO sa_candidate.subject(k,s) VALUES(@k,@s);
            INSERT INTO sa_candidate.current_slot VALUES(@l,@k);
            INSERT INTO sa_candidate.receipt(operation,binding,nonce,s,epoch,h,v,required)
                VALUES(@op,@binding,@n,@s,1,17,0,3);
            INSERT INTO sa_candidate.audit(operation,slot) VALUES(@op,1);
            INSERT INTO sa_candidate.access_context VALUES(sha256('synthetic'::bytea),@op,now());
            """;
        await cmd.ExecuteNonQueryAsync();
        Assert.Equal(AdmissionResolution.Quarantine, await PostgresBindingRecovery.ReconcileAsync(tx, fence, claim, default));
        cmd.CommandText = "INSERT INTO sa_candidate.audit(operation,slot) VALUES(@op,2)";
        await cmd.ExecuteNonQueryAsync();
        Assert.Equal(AdmissionResolution.Quarantine, await PostgresBindingRecovery.ReconcileAsync(tx, fence,
            (intent, Guid.NewGuid(), subject, 17L), default));
        Assert.Equal(AdmissionResolution.Hold, await PostgresBindingRecovery.ReconcileAsync(tx,
            fence with { HistoryIntact = false }, claim, default));
        Assert.Equal(AdmissionResolution.Quarantine, await PostgresBindingRecovery.ReconcileAsync(tx, fence,
            (intent with { Binding = Guid.NewGuid() }, nonce, subject, 17L), default));
        await tx.SaveAsync("confirmed");
        cmd.CommandText = "ALTER TABLE sa_candidate.audit ADD CONSTRAINT no_compensation CHECK (slot<>16)";
        await cmd.ExecuteNonQueryAsync();
        var failure = await Assert.ThrowsAsync<PostgresException>(() =>
            PostgresBindingRecovery.ReconcileAsync(tx, fence, claim, default));
        Assert.Equal("23514", failure.SqlState);
        await tx.RollbackAsync("confirmed");
        cmd.CommandText = "SELECT v FROM sa_candidate.subject WHERE s=@s";
        Assert.Equal(0L, await cmd.ExecuteScalarAsync());
        Assert.Equal(AdmissionResolution.AlreadyInvalidated, await PostgresBindingRecovery.ReconcileAsync(tx, fence, claim, default));
        Assert.Equal(1L, await cmd.ExecuteScalarAsync());
        Assert.Equal(AdmissionResolution.AlreadyInvalidated, await PostgresBindingRecovery.ReconcileAsync(tx, fence, claim, default));
        Assert.Equal(1L, await cmd.ExecuteScalarAsync());
        cmd.CommandText = "SELECT sum(slot) FROM sa_candidate.audit WHERE operation=@op";
        Assert.Equal(19L, await cmd.ExecuteScalarAsync());
        await tx.RollbackAsync("confirmed");
        cmd.CommandText = "UPDATE sa_candidate.subject SET v=9223372036854775807 WHERE s=@s";
        await cmd.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresBindingRecovery.ReconcileAsync(tx, fence, claim, default));
        Assert.Equal(AdmissionResolution.Quarantine, await PostgresBindingRecovery.ReconcileAsync(tx, fence,
            (intent with { Binding = Guid.Empty }, nonce, subject, 17L), default));
        Assert.Equal(AdmissionResolution.Quarantine, await PostgresBindingRecovery.ReconcileAsync(tx, fence,
            (intent with { Required = AdmissionEvents.Rotated }, nonce, subject, 17L), default));
        await tx.RollbackAsync();
        await using var wrong = await db.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        Assert.Equal(AdmissionResolution.Quarantine, await PostgresBindingRecovery.ReconcileAsync(wrong, fence, claim, default));
        await wrong.RollbackAsync();
    }
}
