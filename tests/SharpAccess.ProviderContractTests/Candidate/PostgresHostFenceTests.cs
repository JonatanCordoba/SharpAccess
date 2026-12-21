using System.Data;
using System.Security.Cryptography;
using Npgsql;
using SharpAccess.Identity;
using SharpAccess.Postgres.Admission;
using Xunit;

namespace SharpAccess.ProviderContractTests;

// Exercise the provider fence in a guarded scratch transaction. All host DDL is fixture-owned.
// Separate nonowner session tests establish privileges and waiting behavior, not this transaction.
[Trait("Provider", "Postgres")]
public sealed class PostgresHostFenceTests
{
    // Keep the proof fixed while changing each protected coordinate independently.
    [PostgresFact] [Trait("MutationInvariant", "FenceCardinality")]
    [Trait("MutationInvariant", "PostgresHostFence")]
    public async Task CompareCurrentHost()
    {
        var realm = Guid.NewGuid();
        var lifetime = Guid.NewGuid();
        var key = HostIdentityKey.Create(realm, null, 42, lifetime);
        var subject = new SecuritySubject(key);
        var domain = new AdmissionDomain(Guid.NewGuid(), realm, "synthetic", "server");
        var state = new AdmissionState(domain, key, subject.Id, 1, 17, 0, 0, 0, null);
        var challenge = new AdmissionChallenge(state, AdmissionPurpose.FirstBinding, Guid.Empty,
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var expected = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var authority = new CredentialAuthority(domain,
            (_, password, _) => ValueTask.FromResult(password == expected
                ? new HostIdentitySnapshot(key, 17, true, true, true, false) : null),
            (_, _) => ValueTask.FromResult(true), TimeProvider.System);
        var proof = await CredentialAuthority.Proof.AuthenticateAsync(authority, challenge, expected, default);
        Assert.NotNull(proof);

        await using var database = new NpgsqlConnection(PostgresProviderContractTestSupport.RequireConnectionString());
        await database.OpenAsync();
        await using var tx = await database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using var fixture = database.CreateCommand();
        fixture.Transaction = tx;
        fixture.CommandText = """
            CREATE SCHEMA sa_host;
            CREATE TABLE sa_host.fixture (i uuid, l bytea, incarnation uuid, h bigint, eligible boolean, terminal boolean);
            CREATE FUNCTION sa_host.current_state(uuid, bytea)
            RETURNS TABLE(lifetime uuid, revision bigint, eligible boolean, terminal boolean)
            LANGUAGE sql VOLATILE SET search_path = pg_catalog, pg_temp AS $$
                SELECT f.incarnation, f.h, f.eligible, f.terminal FROM sa_host.fixture f
                WHERE f.i=$1 AND f.l=$2 FOR SHARE
            $$;
            INSERT INTO sa_host.fixture VALUES (@i, @l, @id, 17, true, false);
            """;
        fixture.Parameters.AddWithValue("i", domain.Installation);
        fixture.Parameters.AddWithValue("l", key.Encode()[..^17]);
        fixture.Parameters.AddWithValue("id", lifetime);
        await fixture.ExecuteNonQueryAsync();
        Assert.True(await PostgresHostFence.MatchesAsync(tx, proof, challenge, subject, default));
        Assert.False(await PostgresHostFence.MatchesAsync(tx, proof, challenge with { Nonce = Guid.NewGuid() }, subject, default));
        Assert.False(await PostgresHostFence.MatchesAsync(tx, proof, challenge, new SecuritySubject(key), default));
        fixture.CommandText = "UPDATE sa_host.fixture SET h=18";
        await fixture.ExecuteNonQueryAsync();
        Assert.False(await PostgresHostFence.MatchesAsync(tx, proof, challenge, subject, default));
        fixture.CommandText = "UPDATE sa_host.fixture SET h=17, incarnation=gen_random_uuid()";
        await fixture.ExecuteNonQueryAsync();
        Assert.False(await PostgresHostFence.MatchesAsync(tx, proof, challenge, subject, default));
        fixture.CommandText = "UPDATE sa_host.fixture SET incarnation=@id, eligible=false";
        await fixture.ExecuteNonQueryAsync();
        Assert.False(await PostgresHostFence.MatchesAsync(tx, proof, challenge, subject, default));
        fixture.CommandText = "UPDATE sa_host.fixture SET eligible=true, terminal=true";
        await fixture.ExecuteNonQueryAsync();
        Assert.False(await PostgresHostFence.MatchesAsync(tx, proof, challenge, subject, default));
        fixture.CommandText = "UPDATE sa_host.fixture SET terminal=false; INSERT INTO sa_host.fixture SELECT * FROM sa_host.fixture";
        await fixture.ExecuteNonQueryAsync();
        Assert.False(await PostgresHostFence.MatchesAsync(tx, proof, challenge, subject, default));
        fixture.CommandText = "DELETE FROM sa_host.fixture";
        await fixture.ExecuteNonQueryAsync();
        Assert.False(await PostgresHostFence.MatchesAsync(tx, proof, challenge, subject, default));
        await tx.RollbackAsync();

        await using var wrong = await database.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        Assert.False(await PostgresHostFence.MatchesAsync(wrong, proof, challenge, subject, default));
        await wrong.RollbackAsync();
    }
}
