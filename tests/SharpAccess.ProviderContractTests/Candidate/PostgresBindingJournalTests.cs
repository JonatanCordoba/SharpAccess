using System.Data;
using System.Security.Cryptography;
using Npgsql;
using SharpAccess.Identity;
using SharpAccess.Postgres.Admission;
using Xunit;

namespace SharpAccess.ProviderContractTests;

// These rollback-only tests isolate journal behavior. The independent server schedule covers failure domains.
[Trait("Provider", "Postgres")]
public sealed class PostgresBindingJournalTests
{
    // Missing witnesses cannot admit and a stale, foreign, or resolved claim cannot clear an intent.
    [Trait("MutationInvariant", "JournalLease")]
    [Trait("MutationInvariant", "JournalEffect")]
    [Trait("MutationInvariant", "JournalStatus")]
    [Trait("MutationInvariant", "JournalEpoch")]
    [PostgresFact] [Trait("MutationInvariant", "JournalRestart")] [Trait("MutationInvariant", "AccessAcknowledgement")]
    [Trait("MutationInvariant", "JournalReserve")]
    [Trait("MutationInvariant", "JournalClaim")]
    [Trait("MutationInvariant", "JournalComplete")]
    [Trait("MutationInvariant", "JournalDiscovery")]
    public async Task RequireIndependentGeneration()
    {
        var domain = new AdmissionDomain(Guid.NewGuid(), Guid.NewGuid(), "synthetic", "consumer");
        var key = HostIdentityKey.Create(domain.Realm, null, 24, Guid.NewGuid());
        var subject = new SecuritySubject(key);
        var state = new AdmissionState(domain, key, subject.Id, 1, 19, 0, 0, 0, null);
        var challenge = new AdmissionChallenge(state, AdmissionPurpose.FirstBinding, Guid.Empty,
            Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var snapshot = new HostIdentitySnapshot(key, 19, true, true, true, false);
        var authority = new CredentialAuthority(domain,
            (_, value, _) => ValueTask.FromResult(value == secret ? snapshot : null),
            (_, _) => ValueTask.FromResult(true), TimeProvider.System);
        var proof = await CredentialAuthority.Proof.AuthenticateAsync(authority, challenge, secret, default);
        Assert.NotNull(proof);
        var witness = RandomNumberGenerator.GetBytes(32);
        var digest = RandomNumberGenerator.GetBytes(32);
        var expected = (challenge, (ReadOnlyMemory<byte>)digest);
        await using var db = new NpgsqlConnection(PostgresProviderContractTestSupport.RequireConnectionString());
        await db.OpenAsync();
        await using var tx = await db.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await using var setup = db.CreateCommand();
        setup.Transaction = tx;
        setup.CommandText = """
            CREATE SCHEMA sa_witness;
            CREATE TABLE sa_witness.generation(
                installation uuid PRIMARY KEY,
                realm uuid NOT NULL,
                issuer text COLLATE "C" NOT NULL,
                audience text COLLATE "C" NOT NULL,
                epoch bigint NOT NULL CHECK(epoch>=0),
                enabled boolean NOT NULL
            );
            CREATE TABLE sa_witness.work(
                operation uuid PRIMARY KEY, binding uuid NOT NULL UNIQUE, nonce uuid NOT NULL UNIQUE,
                s uuid NOT NULL, h bigint NOT NULL CHECK(h>=0),
                installation uuid NOT NULL REFERENCES sa_witness.generation(installation),
                epoch bigint NOT NULL CHECK(epoch>=0),
                outcome integer NOT NULL DEFAULT 0 CHECK(outcome BETWEEN 0 AND 3),
                issued bigint NOT NULL, required integer NOT NULL CHECK(required=3),
                tag bytea NOT NULL CHECK(octet_length(tag)=33), claimant xid8,
                resolution bytea CHECK(octet_length(resolution)=32),
                created timestamptz NOT NULL DEFAULT clock_timestamp()
            );
            CREATE INDEX open_work ON sa_witness.work(installation,created,operation) WHERE outcome=0;
            INSERT INTO sa_witness.generation VALUES(@i,@realm,@issuer,@audience,1,false);
            """;
        setup.Parameters.AddWithValue("i", domain.Installation);
        setup.Parameters.AddWithValue("realm", domain.Realm);
        setup.Parameters.AddWithValue("issuer", domain.Issuer);
        setup.Parameters.AddWithValue("audience", domain.Audience);
        await setup.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresBindingJournal.ReserveAsync(tx, proof, subject, digest, witness, default));
        setup.CommandText = "UPDATE sa_witness.generation SET enabled=true";
        await setup.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresBindingJournal.ReserveAsync(tx, proof, new SecuritySubject(key), digest, witness, default));
        var intent = await PostgresBindingJournal.ReserveAsync(tx, proof, subject, digest, witness, default);
        Assert.Equal(challenge.Correlation, intent.Operation);
        Assert.True(intent.IsValid());
        Assert.Equal(intent.Operation, Assert.Single(await PostgresBindingJournal.DiscoverAsync(tx, domain.Installation, default)));
        setup.CommandText = "UPDATE sa_witness.generation SET epoch=2";
        await setup.ExecuteNonQueryAsync();
        Assert.Null(await PostgresBindingJournal.ClaimAsync(tx, intent, expected, witness, default));
        setup.CommandText = "UPDATE sa_witness.generation SET epoch=1";
        await setup.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresBindingJournal.CompleteAsync(tx, intent, BindingOutcome.Acknowledged, expected, witness, default));
        var swapped = (challenge, (ReadOnlyMemory<byte>)RandomNumberGenerator.GetBytes(32));
        Assert.Null(await PostgresBindingJournal.ClaimAsync(tx, intent, swapped, witness, default));
        Assert.Null(await PostgresBindingJournal.ClaimAsync(tx, intent, expected, RandomNumberGenerator.GetBytes(32), default));
        var reused = state with { Key = HostIdentityKey.Create(domain.Realm, null, 24, Guid.NewGuid()) };
        Assert.Null(await PostgresBindingJournal.ClaimAsync(tx, intent, (challenge with { State = reused }, digest), witness, default));
        Assert.Null(await PostgresBindingJournal.ClaimAsync(tx, intent, (challenge with { Issued = challenge.Issued.AddTicks(1) }, digest), witness, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => PostgresBindingJournal.ClaimAsync(tx, intent,
            (challenge with { Purpose = AdmissionPurpose.SignIn }, digest), witness, default));
        await tx.SaveAsync("damaged");
        foreach (var damage in new[]
        {
            "UPDATE sa_witness.work SET s=gen_random_uuid()",
            "UPDATE sa_witness.work SET nonce=gen_random_uuid()",
            "UPDATE sa_witness.work SET h=h+1",
            "UPDATE sa_witness.work SET issued=issued+1",
            "UPDATE sa_witness.work SET binding=gen_random_uuid()",
            "UPDATE sa_witness.work SET tag=set_byte(tag,0,0)"
        })
        {
            setup.CommandText = damage;
            await setup.ExecuteNonQueryAsync();
            Assert.Null(await PostgresBindingJournal.ClaimAsync(tx, intent, expected, witness, default));
            await tx.RollbackAsync("damaged");
        }
        var claim = await PostgresBindingJournal.ClaimAsync(tx, intent, expected, witness, default);
        Assert.NotNull(claim);
        Assert.Equal((intent, challenge.Nonce, subject.Id, 19L), claim.Value);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresBindingJournal.CompleteAsync(tx, intent, BindingOutcome.Pending, expected, witness, default));
        Assert.Null(await PostgresBindingJournal.ClaimAsync(tx, intent, expected, witness, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresBindingJournal.CompleteAsync(tx, intent with { Binding = Guid.NewGuid() }, BindingOutcome.Acknowledged, expected, witness, default));
        await tx.SaveAsync("claimed");
        setup.CommandText = "UPDATE sa_witness.work SET binding=gen_random_uuid()";
        await setup.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresBindingJournal.CompleteAsync(tx, intent, BindingOutcome.Acknowledged, expected, witness, default));
        await tx.RollbackAsync("claimed");
        setup.CommandText = "UPDATE sa_witness.generation SET enabled=false";
        await setup.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PostgresBindingJournal.CompleteAsync(tx, intent, BindingOutcome.Acknowledged, expected, witness, default));
        await tx.RollbackAsync("claimed");
        foreach (var outcome in new[] { BindingOutcome.Acknowledged, BindingOutcome.Compensated, BindingOutcome.Quarantined })
        {
            await tx.SaveAsync("pending");
            await PostgresBindingJournal.CompleteAsync(tx, intent, outcome, expected, witness, default);
            Assert.Empty(await PostgresBindingJournal.DiscoverAsync(tx, domain.Installation, default));
            Assert.Null(await PostgresBindingJournal.ClaimAsync(tx, intent, expected, witness, default));
            setup.CommandText = "SELECT outcome FROM sa_witness.work";
            Assert.Equal((int)outcome, await setup.ExecuteScalarAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                PostgresBindingJournal.CompleteAsync(tx, intent, outcome, expected, witness, default));
            Assert.Equal(outcome == BindingOutcome.Acknowledged, await PostgresBindingJournal.AcknowledgedAsync(
                tx, intent, expected, witness, default));
            Assert.False(await PostgresBindingJournal.AcknowledgedAsync(tx, intent, swapped, witness, default));
            if (outcome == BindingOutcome.Acknowledged)
            {
                setup.CommandText = "UPDATE sa_witness.work SET outcome=2";
                await setup.ExecuteNonQueryAsync();
                Assert.False(await PostgresBindingJournal.AcknowledgedAsync(tx, intent, expected, witness, default));
            }
            else
            {
                setup.CommandText = "UPDATE sa_witness.work SET outcome=1";
                await setup.ExecuteNonQueryAsync();
                Assert.False(await PostgresBindingJournal.AcknowledgedAsync(tx, intent, expected, witness, default));
            }
            await tx.RollbackAsync("pending");
        }
        foreach (var invalid in new[] { intent, intent with { Installation = Guid.NewGuid() },
            intent with { Operation = Guid.Empty }, intent with { Required = AdmissionEvents.Rotated } })
        {
            Assert.False(await PostgresBindingJournal.AcknowledgedAsync(tx, invalid, expected, witness, default));
        }
        await tx.RollbackAsync("damaged");
        var other = HostIdentityKey.Create(domain.Realm, null, 24, Guid.NewGuid());
        Assert.Null(await PostgresBindingJournal.ReclaimAsync(tx, domain, intent.Operation, other, digest, witness, default));
        Assert.Null(await PostgresBindingJournal.ReclaimAsync(tx, domain, intent.Operation, key, swapped.Item2, witness, default));
        Assert.Null(await PostgresBindingJournal.ReclaimAsync(tx, domain, intent.Operation, key, digest,
            RandomNumberGenerator.GetBytes(32), default));
        Assert.Null(await PostgresBindingJournal.ReclaimAsync(tx, domain, Guid.NewGuid(), key, digest, witness, default));
        var missing = HostIdentityKey.Create(domain.Realm, null, 24, null, permanentNonReuse: true);
        Assert.Null(await PostgresBindingJournal.ReclaimAsync(tx, domain, intent.Operation, missing, digest, witness, default));
        Assert.Equal((intent, challenge), await PostgresBindingJournal.ReclaimAsync(
            tx, domain, intent.Operation, key, digest, witness, default));
        Assert.Null(await PostgresBindingJournal.ReclaimAsync(tx, domain, intent.Operation, key, digest, witness, default));
        await tx.RollbackAsync();
    }
}
