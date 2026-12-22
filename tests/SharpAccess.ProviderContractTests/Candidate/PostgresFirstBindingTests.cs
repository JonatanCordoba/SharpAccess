using System.Buffers.Text;
using System.Data;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Npgsql;
using SharpAccess.Configuration;
using SharpAccess.Identity;
using SharpAccess.Postgres.Admission;
using SharpAccess.Security;
using Xunit;

namespace SharpAccess.ProviderContractTests;

// Real PostgreSQL effect tests with a rollback-only fixture. Separate restart tests cover durability.
[Trait("Provider", "Postgres")]
public sealed class PostgresFirstBindingTests
{
    // Both credential modes must bind the exact lifetime once, with a receipt and both audit rows.
    [PostgresFact] [Trait("MutationInvariant", "PostgresReceiptLock")] [Trait("MutationInvariant", "PostgresAccessRevision")]
    [Trait("MutationInvariant", "PostgresBinding")]
    [Trait("MutationInvariant", "PostgresInitialScope")]
    [Trait("MutationInvariant", "PostgresBindingSlots")]
    [Trait("MutationInvariant", "PostgresBindingEpoch")]
    [Trait("MutationInvariant", "PostgresEffectExpiry")]
    [Trait("MutationInvariant", "PostgresPrepared")] [Trait("MutationInvariant", "PostgresRevocation")]
    public async Task RequireAtomicFirstUse()
    {
        var domain = new AdmissionDomain(Guid.NewGuid(), Guid.NewGuid(), "synthetic", "consumer");
        var options = new AuthOptions();
        options.Passwords.Peppers[options.Passwords.CurrentPepperVersion] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var hasher = new Argon2idPasswordHasher(Options.Create(options));
        var dummy = new DummyPasswordHashProvider(hasher);
        await dummy.InitializeAsync();
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var hash = await hasher.HashAsync(secret);
        await using var database = new NpgsqlConnection(PostgresProviderContractTestSupport.RequireConnectionString());
        await database.OpenAsync();
        await using var tx = await database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using var cmd = database.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE SCHEMA sa_host;
            CREATE SCHEMA sa_candidate;
            CREATE SCHEMA sa_deployment;
            CREATE TABLE sa_deployment.epoch(i uuid PRIMARY KEY, e bigint);
            INSERT INTO sa_deployment.epoch VALUES(@i,1);
            CREATE FUNCTION sa_deployment.current_epoch(uuid) RETURNS bigint LANGUAGE sql VOLATILE AS $epoch$
                SELECT e FROM sa_deployment.epoch WHERE i=$1 FOR SHARE
            $epoch$;
            CREATE TABLE sa_host.account(i uuid,l bytea PRIMARY KEY,life uuid,h bigint,encoded text);
            CREATE FUNCTION sa_host.current_state(uuid,bytea)
            RETURNS TABLE(lifetime uuid, revision bigint, eligible boolean, terminal boolean)
            LANGUAGE sql VOLATILE AS $host$
                SELECT life,h,true,false FROM sa_host.account WHERE i=$1 AND l=$2 FOR SHARE
            $host$;
            """ + PostgresAdmissionSchema.Migration + HoldEffect;
        cmd.Parameters.AddWithValue("i", domain.Installation);
        await cmd.ExecuteNonQueryAsync();
        var count = 0;
        foreach (bool mapped in new[] { true, false })
        {
            var life = Guid.NewGuid();
            Guid? tenant = mapped ? null : Guid.NewGuid();
            var key = HostIdentityKey.Create(domain.Realm, tenant, ++count, life);
            var candidate = new SecuritySubject(key);
            var state = new AdmissionState(domain, key, candidate.Id, 1, 17, 0, 0, 0,
                tenant is Guid owner ? new TenantRevisions(owner, 0, 0, 0) : null);
            cmd.Parameters.Clear();
            cmd.Parameters.AddWithValue("i", domain.Installation);
            cmd.Parameters.AddWithValue("l", key.Encode()[..^17]);
            cmd.Parameters.AddWithValue("life", life);
            cmd.Parameters.AddWithValue("hash", hash);
            cmd.CommandText = "INSERT INTO sa_host.account VALUES(@i,@l,@life,17,@hash)";
            await cmd.ExecuteNonQueryAsync();
            cmd.CommandText = "SELECT encoded FROM sa_host.account WHERE i=@i AND l=@l AND life=@life AND h=17";
            var encoded = Assert.IsType<string>(await cmd.ExecuteScalarAsync());
            var snapshot = new HostIdentitySnapshot(key, 17, true, true, true, false);
            var observation = new HostPasswordObservation(snapshot, encoded);
            var authority = mapped
                ? CredentialAuthority.Mapped(domain, hasher, dummy,
                    (_, _) => ValueTask.FromResult<HostPasswordObservation?>(observation),
                    (_, _) => ValueTask.FromResult(true), TimeProvider.System)
                : new CredentialAuthority(domain, (_, password, token) => observation.VerifyAsync(hasher, password, token),
                    (_, _) => ValueTask.FromResult(true), TimeProvider.System);
            var challenge = new AdmissionChallenge(state, AdmissionPurpose.FirstBinding, Guid.Empty,
                Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
            var intent = new AdmissionIntent(domain.Installation, 1, challenge.Correlation, Guid.NewGuid(),
                AdmissionEvents.Bound | AdmissionEvents.Issued);
            Assert.Null(await CredentialAuthority.Proof.AuthenticateAsync(authority, challenge, "wrong", default));
            var proof = await CredentialAuthority.Proof.AuthenticateAsync(authority, challenge, secret, default);
            Assert.NotNull(proof);
            var prepared = new AccessContext(state, challenge.Issued.AddSeconds(60));
            var other = intent with { Operation = Guid.NewGuid() };
            Assert.Null(await PostgresFirstBinding.WriteAsync(tx, other, proof, candidate, prepared, default));
            var local = new TenantRevisions(tenant ?? Guid.NewGuid(), 0, 0, 0);
            foreach (var invalid in new[] { state with { Grants = 1 }, state with { Catalog = 1 }, state with { Security = 1 },
                state with { Scope = local with { Grants = 1 } }, state with { Scope = local with { Membership = 1 } },
                state with { Scope = local with { Catalog = 1 } } })
            {
                var untrusted = await CredentialAuthority.Proof.AuthenticateAsync(authority,
                    challenge with { State = invalid }, secret, default);
                Assert.NotNull(untrusted);
                Assert.Null(await PostgresFirstBinding.WriteAsync(tx, intent, untrusted, candidate, new AccessContext(invalid, challenge.Issued.AddSeconds(60)), default));
            }
            await tx.SaveAsync("original");
            cmd.CommandText = "UPDATE sa_deployment.epoch SET e=2";
            await cmd.ExecuteNonQueryAsync();
            Assert.Null(await PostgresFirstBinding.WriteAsync(tx, intent, proof, candidate, prepared, default));
            await tx.RollbackAsync("original");

            cmd.CommandText = "ALTER TABLE sa_candidate.audit ADD CONSTRAINT fail_issue CHECK (slot<>2) NOT VALID";
            await cmd.ExecuteNonQueryAsync();
            var failed = await Assert.ThrowsAsync<PostgresException>(() =>
                PostgresFirstBinding.WriteAsync(tx, intent, proof, candidate, prepared, default));
            Assert.Equal("23514", failed.SqlState);
            await tx.RollbackAsync("original");
            cmd.CommandText = "SELECT count(*) FROM sa_candidate.subject";
            Assert.Equal(count - 1L, await cmd.ExecuteScalarAsync());
            var context = await PostgresFirstBinding.WriteAsync(tx, intent, proof, candidate, prepared, default);
            Assert.NotNull(context);
            Assert.False(prepared.Reference != context.Reference);
            cmd.Parameters.AddWithValue("s", candidate.Id);
            cmd.Parameters.AddWithValue("op", challenge.Correlation);
            cmd.Parameters.AddWithValue("n", challenge.Nonce);
            cmd.Parameters.AddWithValue("k", key.Encode());
            cmd.Parameters.AddWithValue("handle", SHA256.HashData(Base64Url.DecodeFromChars(context.Reference)));
            cmd.CommandText = """
                SELECT sum(a.slot) FROM sa_candidate.audit a JOIN sa_candidate.receipt r USING(operation)
                JOIN sa_candidate.subject b USING(s) JOIN sa_candidate.current_slot c USING(k)
                JOIN sa_candidate.access_context x USING(operation)
                WHERE b.k=@k AND c.locator=@l AND b.s=@s AND r.operation=@op AND r.nonce=@n
                  AND r.h=17 AND r.v=0 AND b.v=0 AND r.epoch=1 AND x.handle=@handle
                """;
            Assert.Equal(3L, await cmd.ExecuteScalarAsync());
            cmd.CommandText = "SELECT encoded FROM sa_host.account WHERE l=@l";
            Assert.Equal(hash, await cmd.ExecuteScalarAsync());
            var access = context.Reference;
            var observed = await PostgresFirstAccess.ReadAsync(tx, domain, 1, candidate.Id, access, default);
            Assert.Equal((intent, challenge.Nonce, 17L), observed);
            Assert.Null(await PostgresFirstAccess.ReadAsync(tx, domain, 1, candidate.Id, "legacy", default));
            Assert.Null(await PostgresFirstAccess.ReadAsync(tx, domain, 1, Guid.NewGuid(), access, default));
            Assert.Null(await PostgresFirstAccess.ReadAsync(tx, domain, 2, candidate.Id, access, default));
            await tx.SaveAsync("bound");
            foreach (var alter in new[] { "UPDATE sa_host.account SET h=h+1", "UPDATE sa_host.account SET life=gen_random_uuid()",
                "UPDATE sa_candidate.subject SET v=1", "DELETE FROM sa_candidate.audit WHERE slot=1",
                "UPDATE sa_candidate.access_context SET expires=now()-interval '1 minute'" })
            {
                cmd.CommandText = alter;
                await cmd.ExecuteNonQueryAsync();
                Assert.Null(await PostgresFirstAccess.ReadAsync(tx, domain, 1, candidate.Id, access, default));
                await tx.RollbackAsync("bound");
            }
            var digest = prepared.DigestFor(state, challenge.Issued.AddSeconds(60));
            Assert.True(await PostgresFirstBinding.VerifyAsync(tx, intent, challenge, digest, default));
            Assert.False(await PostgresFirstBinding.VerifyAsync(tx, intent, challenge, new byte[31], default));
            Assert.False(await PostgresFirstBinding.VerifyAsync(tx, intent, challenge with { Nonce = Guid.NewGuid() }, digest, default));
            Assert.False(await PostgresFirstBinding.VerifyAsync(tx, intent with { Binding = Guid.NewGuid() }, challenge, digest, default));
            Assert.False(await PostgresFirstBinding.VerifyAsync(tx, intent, challenge, RandomNumberGenerator.GetBytes(32), default));
            await tx.SaveAsync("integrity");
            foreach (var damage in new[]
            {
                "UPDATE sa_candidate.access_context SET expires=expires+interval '1 second'",
                "UPDATE sa_candidate.access_context SET handle=sha256(operation::text::bytea)",
                "UPDATE sa_candidate.receipt SET h=h+1",
                "UPDATE sa_candidate.subject SET v=1",
                "DELETE FROM sa_candidate.current_slot",
                "DELETE FROM sa_candidate.audit WHERE slot=1",
                "INSERT INTO sa_candidate.audit(operation,slot) SELECT operation,16 FROM sa_candidate.receipt",
                "DELETE FROM sa_candidate.access_context"
            })
            {
                cmd.CommandText = damage;
                await cmd.ExecuteNonQueryAsync();
                Assert.False(await PostgresFirstBinding.VerifyAsync(tx, intent, challenge, digest, default));
                await tx.RollbackAsync("integrity");
            }
            cmd.CommandText = """
                CREATE OR REPLACE FUNCTION sa_deployment.hold_first_effect(uuid,uuid)
                RETURNS boolean LANGUAGE sql AS 'SELECT false'
                """;
            await cmd.ExecuteNonQueryAsync();
            Assert.False(await PostgresFirstBinding.VerifyAsync(tx, intent, challenge, digest, default));
            await tx.RollbackAsync("integrity");
            cmd.CommandText = """
                UPDATE sa_candidate.subject SET v=1 WHERE s=@s;
                UPDATE sa_candidate.receipt SET invalidated=1 WHERE operation=@op;
                INSERT INTO sa_candidate.audit(operation,slot) VALUES(@op,16);
                """;
            await cmd.ExecuteNonQueryAsync();
            Assert.False(await PostgresFirstBinding.VerifyAsync(tx, intent, challenge, digest, default));
            Assert.False(await PostgresFirstBinding.VerifyAsync(tx, intent, challenge, digest, default, 2));
            Assert.True(await PostgresFirstBinding.VerifyAsync(tx, intent, challenge, digest, default, 1));
            cmd.CommandText = "UPDATE sa_candidate.receipt SET invalidated=2 WHERE operation=@op";
            await cmd.ExecuteNonQueryAsync();
            Assert.False(await PostgresFirstBinding.VerifyAsync(tx, intent, challenge, digest, default, 1));
            await tx.RollbackAsync("integrity");
            var duplicate = await Assert.ThrowsAsync<PostgresException>(() =>
                PostgresFirstBinding.WriteAsync(tx, intent, proof, candidate, prepared, default));
            Assert.Equal("23505", duplicate.SqlState);
            await tx.RollbackAsync("bound");
            foreach (var mismatch in new[] { intent with { Binding = challenge.Nonce }, intent with { Binding = Guid.Empty },
                intent with { Epoch = 2 }, intent with { Installation = Guid.NewGuid() }, intent with { Required = AdmissionEvents.Issued } })
            {
                Assert.Null(await PostgresFirstBinding.WriteAsync(tx, mismatch, proof, candidate, prepared, default));
            }
        }
        await tx.RollbackAsync();
        await using var wrong = await database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        Assert.Null(await PostgresFirstAccess.ReadAsync(wrong, domain, 1, Guid.NewGuid(), new string('A', 43), default));
        await wrong.RollbackAsync();
    }

    // Synthetic deployment only. The application may execute this lock but cannot update the rows.
    private const string HoldEffect = """
        CREATE FUNCTION sa_deployment.hold_first_effect(uuid,uuid) RETURNS boolean
        LANGUAGE sql SECURITY DEFINER VOLATILE SET search_path=pg_catalog,pg_temp AS $hold$
            SELECT true FROM sa_candidate.receipt r
            JOIN sa_candidate.subject b ON b.s=r.s
            JOIN sa_candidate.current_slot p ON p.k=b.k
            JOIN sa_candidate.access_context x ON x.operation=r.operation
            JOIN sa_candidate.audit q ON q.operation=r.operation AND q.slot=1
            JOIN sa_candidate.audit u ON u.operation=r.operation AND u.slot=2
            WHERE r.operation=$2 AND r.epoch=sa_deployment.current_epoch($1)
            FOR UPDATE OF r FOR SHARE OF b,p,x,q,u
        $hold$;
        REVOKE ALL ON FUNCTION sa_deployment.hold_first_effect(uuid,uuid) FROM PUBLIC;
        """;
}
