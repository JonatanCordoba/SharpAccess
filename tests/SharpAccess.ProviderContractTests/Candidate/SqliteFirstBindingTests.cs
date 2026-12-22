using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using SharpAccess.Configuration;
using SharpAccess.Identity;
using SharpAccess.Security;
using SharpAccess.Sqlite.Admission;
using Xunit;

namespace SharpAccess.ProviderContractTests;

// Real-file vectors for both credential modes. Journal process restart is a separate schedule.
[Trait("Provider", "Sqlite")]
public sealed class SqliteFirstBindingTests
{
    // Prove native transaction atomicity before and after reopening a committed binding.
    [Fact] [Trait("MutationInvariant", "SqliteAccessRevision")]
    [Trait("MutationInvariant", "SqliteRevision")]
    [Trait("MutationInvariant", "SqliteSlots")]
    [Trait("MutationInvariant", "SqliteClaim")]
    [Trait("MutationInvariant", "SqliteCompensation")]
    [Trait("MutationInvariant", "SqliteEffectExpiry")]
    [Trait("MutationInvariant", "SqlitePrepared")] [Trait("MutationInvariant", "SqliteRevocation")]
    public async Task RequireAtomicBinding()
    {
        var options = new AuthOptions();
        options.Passwords.Peppers[options.Passwords.CurrentPepperVersion] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var hasher = new Argon2idPasswordHasher(Options.Create(options));
        var dummy = new DummyPasswordHashProvider(hasher);
        await dummy.InitializeAsync();
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var encoded = await hasher.HashAsync(password);
        foreach (var mode in new[] { "wal", "delete" })
        {
            foreach (var mapped in new[] { true, false })
            {
                var directory = Directory.CreateTempSubdirectory();
                try
                {
                    var path = Path.Combine(directory.FullName, "security.db");
                    var domain = new AdmissionDomain(Guid.NewGuid(), Guid.NewGuid(), "fixture", "local");
                    var life = Guid.NewGuid();
                    var key = HostIdentityKey.Create(domain.Realm, null, "someone", life);
                    var subject = new SecuritySubject(key);
                    var state = new AdmissionState(domain, key, subject.Id, 1, 37, 0, 0, 0, null);
                    SqliteAdmissionTests.Commission(path, mode, domain.Installation, domain.Realm);
                    using var db = SqliteAdmissionFile.Open(path, null, default);
                    using var command = db.CreateCommand();
                    using (var install = SqliteAdmissionFile.Reserve(db, default))
                    {
                        command.Transaction = install;
                        SqliteAdmissionSchema.Prepare(install, domain.Installation, domain.Realm, 1, true, default);
                        command.Parameters.AddWithValue("@l", key.Encode()[..^17]);
                        command.Parameters.AddWithValue("@life", life.ToByteArray(true));
                        command.Parameters.AddWithValue("@hash", encoded);
                        command.CommandText = "INSERT INTO host_anchor VALUES(@l,@life,37,1,0,@hash)";
                        command.ExecuteNonQuery();
                        install.Commit();
                    }
                    command.Transaction = null;
                    command.CommandText = "SELECT encoded FROM host_anchor WHERE locator=@l AND life=@life AND h=37 AND eligible=1";
                    var before = Assert.IsType<string>(command.ExecuteScalar());
                    var snapshot = new HostIdentitySnapshot(key, 37, true, true, true, false);
                    var observed = new HostPasswordObservation(snapshot, before);
                    var authority = mapped
                        ? CredentialAuthority.Mapped(domain, hasher, dummy, (_, _) => ValueTask.FromResult<HostPasswordObservation?>(observed),
                            (_, _) => ValueTask.FromResult(true), TimeProvider.System)
                        : new CredentialAuthority(domain, (_, supplied, ct) => observed.VerifyAsync(hasher, supplied, ct),
                            (_, _) => ValueTask.FromResult(true), TimeProvider.System);
                    var challenge = new AdmissionChallenge(state, AdmissionPurpose.FirstBinding, Guid.Empty,
                        Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
                    var intent = new AdmissionIntent(domain.Installation, 1, challenge.Correlation, Guid.NewGuid(),
                        AdmissionEvents.Bound | AdmissionEvents.Issued);
                    var fence = new RecoveryFence(domain.Installation, 1, true, true, true);
                    var claim = (intent, challenge.Nonce, subject.Id, 37L);
                    Assert.Null(await CredentialAuthority.Proof.AuthenticateAsync(authority, challenge, "wrong", default));
                    var proof = await CredentialAuthority.Proof.AuthenticateAsync(authority, challenge, password, default);
                    Assert.NotNull(proof);
                    var prepared = new AccessContext(state, challenge.Issued.AddSeconds(60));
                    using (var tx = SqliteAdmissionFile.Reserve(db, default))
                    {
                        command.Transaction = tx;
                        Assert.Equal(AdmissionResolution.Hold, SqliteBindingRecovery.Reconcile(tx, fence, claim, default));
                        Assert.Null(SqliteFirstBinding.Write(tx, intent with { Epoch = 2 }, proof, subject, prepared, default));
                        Assert.Null(SqliteFirstBinding.Write(tx, intent, proof, new SecuritySubject(key), prepared, default));
                        tx.Save("original");
                        foreach (var change in new[] { "UPDATE host_anchor SET h=38", "UPDATE host_anchor SET eligible=0",
                            "UPDATE host_anchor SET terminal=1", "UPDATE host_anchor SET life=randomblob(16)",
                            "UPDATE deployment SET epoch=2", "UPDATE deployment SET enabled=0", "DELETE FROM host_anchor" })
                        {
                            command.CommandText = change;
                            command.ExecuteNonQuery();
                            Assert.Null(SqliteFirstBinding.Write(tx, intent, proof, subject, prepared, default));
                            tx.Rollback("original");
                        }
                        command.CommandText = "CREATE TEMP TRIGGER fail BEFORE INSERT ON main.sa_audit BEGIN SELECT raise(ABORT,'audit'); END";
                        command.ExecuteNonQuery();
                        var failure = Assert.Throws<SqliteException>(() => SqliteFirstBinding.Write(tx, intent, proof, subject, prepared, default));
                        Assert.Equal(19, failure.SqliteErrorCode);
                        tx.Rollback();
                    }
                    using (var apply = SqliteAdmissionFile.Reserve(db, default))
                    {
                        command.Transaction = apply;
                        command.CommandText = "SELECT count(*) FROM sa_subject";
                        Assert.Equal(0L, command.ExecuteScalar());
                        var context = SqliteFirstBinding.Write(apply, intent, proof, subject, prepared, default);
                        Assert.NotNull(context);
                        Assert.False(prepared.Reference != context.Reference);
                        command.Parameters.AddWithValue("@handle", SHA256.HashData(Base64Url.DecodeFromChars(context.Reference)));
                        command.Parameters.AddWithValue("@k", key.Encode());
                        command.Parameters.AddWithValue("@s", subject.Id.ToByteArray(true));
                        command.Parameters.AddWithValue("@n", challenge.Nonce.ToByteArray(true));
                        command.CommandText = """
                            SELECT sum(a.slot) FROM sa_subject b JOIN sa_current p USING(k)
                            JOIN sa_receipt r USING(s) JOIN sa_audit a USING(op) JOIN sa_access c USING(op)
                            WHERE b.k=@k AND b.s=@s AND r.nonce=@n AND c.handle=@handle AND p.locator=@l
                            """;
                        Assert.Equal(3L, command.ExecuteScalar());
                        var access = context.Reference;
                        var current = SqliteFirstAccess.Read(apply, domain, 1, subject.Id, access, default);
                        Assert.Equal((intent, challenge.Nonce, 37L), current);
                        Assert.Null(SqliteFirstAccess.Read(apply, domain, 1, subject.Id, "legacy", default));
                        Assert.Null(SqliteFirstAccess.Read(apply, domain, 1, Guid.NewGuid(), access, default));
                        Assert.Null(SqliteFirstAccess.Read(apply, domain, 2, subject.Id, access, default));
                        apply.Save("live");
                        foreach (var alter in new[] { "UPDATE host_anchor SET h=h+1", "UPDATE host_anchor SET life=randomblob(16)",
                            "UPDATE sa_subject SET v=1", "DELETE FROM sa_audit WHERE slot=1", "UPDATE sa_access SET expires=0" })
                        {
                            command.CommandText = alter;
                            command.ExecuteNonQuery();
                            Assert.Null(SqliteFirstAccess.Read(apply, domain, 1, subject.Id, access, default));
                            apply.Rollback("live");
                        }
                        apply.Commit();
                    }

                    using var fresh = SqliteAdmissionFile.Open(path, null, default);
                    using var recovery = SqliteAdmissionFile.Reserve(fresh, default);
                    using var check = fresh.CreateCommand();
                    check.Transaction = recovery;
                    var digest = prepared.DigestFor(state, challenge.Issued.AddSeconds(60));
                    Assert.True(SqliteFirstBinding.Verify(recovery, intent, challenge, digest, default));
                    Assert.False(SqliteFirstBinding.Verify(recovery, intent, challenge, new byte[31], default));
                    Assert.False(SqliteFirstBinding.Verify(recovery, intent, challenge with { Nonce = Guid.NewGuid() }, digest, default));
                    Assert.False(SqliteFirstBinding.Verify(recovery, intent with { Binding = Guid.NewGuid() }, challenge, digest, default));
                    Assert.False(SqliteFirstBinding.Verify(recovery, intent, challenge, RandomNumberGenerator.GetBytes(32), default));
                    recovery.Save("integrity");
                    foreach (var damage in new[]
                    {
                        "UPDATE sa_access SET expires=expires+1",
                        "UPDATE sa_access SET handle=randomblob(32)",
                        "UPDATE sa_receipt SET h=h+1",
                        "UPDATE sa_subject SET v=1",
                        "DELETE FROM sa_current",
                        "DELETE FROM sa_audit WHERE slot=1",
                        "INSERT INTO sa_audit(op,slot) SELECT op,16 FROM sa_receipt",
                        "DELETE FROM sa_access"
                    })
                    {
                        check.CommandText = damage;
                        check.ExecuteNonQuery();
                        Assert.False(SqliteFirstBinding.Verify(recovery, intent, challenge, digest, default));
                        recovery.Rollback("integrity");
                    }
                    Assert.Equal(19, Assert.Throws<SqliteException>(() => SqliteFirstBinding.Write(recovery, intent, proof, subject, prepared, default)).SqliteErrorCode);
                    Assert.Equal(AdmissionResolution.Quarantine, SqliteBindingRecovery.Reconcile(recovery, fence,
                        (intent, Guid.NewGuid(), subject.Id, 37), default));
                    Assert.Equal(AdmissionResolution.Quarantine, SqliteBindingRecovery.Reconcile(recovery, fence,
                        (intent with { Required = AdmissionEvents.Linked }, challenge.Nonce, subject.Id, 37), default));
                    Assert.Equal(AdmissionResolution.Quarantine, SqliteBindingRecovery.Reconcile(recovery, fence,
                        (intent with { Operation = Guid.Empty }, challenge.Nonce, subject.Id, 37), default));
                    Assert.Equal(AdmissionResolution.Hold, SqliteBindingRecovery.Reconcile(recovery, fence with { Epoch = 2 }, claim, default));
                    recovery.Save("live");
                    check.CommandText = "UPDATE deployment SET epoch=2";
                    check.ExecuteNonQuery();
                    Assert.Equal(AdmissionResolution.Hold, SqliteBindingRecovery.Reconcile(recovery, fence, claim, default));
                    recovery.Rollback("live");
                    check.CommandText = "UPDATE sa_subject SET v=9223372036854775807";
                    check.ExecuteNonQuery();
                    Assert.Throws<InvalidOperationException>(() => SqliteBindingRecovery.Reconcile(recovery, fence, claim, default));
                    recovery.Rollback("live");
                    check.CommandText = "CREATE TEMP TRIGGER fail BEFORE INSERT ON main.sa_audit BEGIN SELECT raise(ABORT,'audit'); END";
                    check.ExecuteNonQuery();
                    Assert.Throws<SqliteException>(() => SqliteBindingRecovery.Reconcile(recovery, fence, claim, default));
                    recovery.Rollback("live");
                    check.CommandText = "SELECT v FROM sa_subject";
                    Assert.Equal(0L, check.ExecuteScalar());
                    Assert.Equal(AdmissionResolution.AlreadyInvalidated, SqliteBindingRecovery.Reconcile(recovery, fence, claim, default));
                    Assert.Equal(1L, check.ExecuteScalar());
                    Assert.Equal(AdmissionResolution.AlreadyInvalidated, SqliteBindingRecovery.Reconcile(recovery, fence, claim, default));
                    Assert.Equal(1L, check.ExecuteScalar());
                    check.CommandText = "SELECT sum(slot) FROM sa_audit";
                    Assert.Equal(19L, check.ExecuteScalar());
                    check.CommandText = "SELECT encoded FROM host_anchor";
                    Assert.Equal(encoded, check.ExecuteScalar());
                    Assert.False(SqliteFirstBinding.Verify(recovery, intent, challenge, digest, default));
                    Assert.False(SqliteFirstBinding.Verify(recovery, intent, challenge, digest, default, 2));
                    Assert.True(SqliteFirstBinding.Verify(recovery, intent, challenge, digest, default, 1));
                    check.CommandText = "UPDATE sa_receipt SET invalidated=2";
                    check.ExecuteNonQuery();
                    Assert.False(SqliteFirstBinding.Verify(recovery, intent, challenge, digest, default, 1));
                    recovery.Commit();
                }
                finally
                {
                    directory.Delete(recursive: true);
                }
            }
        }
    }
}
