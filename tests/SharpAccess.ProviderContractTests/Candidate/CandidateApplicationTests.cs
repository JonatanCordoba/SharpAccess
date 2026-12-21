using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using SharpAccess.Configuration;
using SharpAccess.Identity;
using SharpAccess.Security;
using Xunit;
using Microsoft.AspNetCore.DataProtection;
namespace SharpAccess.ProviderContractTests;

// Real HTTP smoke with a signed synthetic reference. Native database controls remain separate.
public sealed class CandidateApplicationTests
{
    // Deny authority mismatch and dispose the partially configured host before any route can listen.
    [Fact]
    [Trait("MutationInvariant", "CandidateReadiness")]
    [Trait("MutationInvariant", "CandidateSelection")]
    [Trait("MutationInvariant", "CandidateMode")]
    [Trait("MutationInvariant", "CandidateDomain")]
    public async Task RejectAmbiguousCommissioning()
    {
        using var rsa = RSA.Create(3072);
        var key = new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "fixture" };
        var domain = new AdmissionDomain(Guid.NewGuid(), Guid.NewGuid(), "fixture", "consumer");
        var profile = new CandidateProfile(domain, CandidateStore.Sqlite, CandidateCredential.Trusted, key);
        var authority = new CredentialAuthority(domain, (_, _, _) => ValueTask.FromResult<HostIdentitySnapshot?>(null),
            (_, _) => ValueTask.FromResult(false), TimeProvider.System);
        var installed = new CandidateInstallation(profile.Store, (_, _) => Task.FromResult(domain),
            (_, _, _) => Task.FromResult(false));
        Assert.False(authority.IsFor(domain, true));
        Assert.True(authority.IsFor(domain, false));
        foreach (var wrong in new[] { domain with { Realm = Guid.Empty }, domain with { Installation = Guid.Empty },
            domain with { Issuer = "" }, domain with { Audience = "" }, domain with { Issuer = " " },
            domain with { Audience = " " }, domain with { Issuer = new string('x', 257) }, domain with { Audience = new string('x', 257) } })
        {
            var invalid = new CredentialAuthority(wrong, (_, _, _) => ValueTask.FromResult<HostIdentitySnapshot?>(null),
                (_, _) => ValueTask.FromResult(false), TimeProvider.System);
            Assert.False(invalid.IsFor(wrong, false));
        }
        using var weak = RSA.Create(2048);
        foreach (var bad in new[] { profile with { Credential = CandidateCredential.Mapped },
            profile with { Store = 0 }, profile with { Credential = 0 },
            profile with { Domain = domain with { Realm = Guid.NewGuid() } },
            profile with { VerificationKey = new RsaSecurityKey(weak) { KeyId = "short" } },
            profile with { VerificationKey = new RsaSecurityKey(rsa) } })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => Builder().ConfigureSharpAccessAsync(bad, authority,
                [installed], _ => { }, _ => { }, default));
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => Builder().ConfigureSharpAccessAsync(profile, authority,
            [installed, installed], _ => { }, _ => { }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Builder().ConfigureSharpAccessAsync(profile, authority,
            [installed], services => services.AddSingleton(profile), _ => { }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Builder().ConfigureSharpAccessAsync(profile, authority,
            [installed], services => services.AddSingleton(authority), _ => { }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Builder().ConfigureSharpAccessAsync(profile, authority,
            [installed], services => services.AddSingleton(installed), _ => { }, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Builder().ConfigureSharpAccessAsync(profile, authority,
            [installed], services => services.AddAuthentication().AddJwtBearer("other", _ => { }), _ => { }, default));
        IServiceProvider? captured = null;
        var foreign = installed with { Prepare = (provider, _) =>
        {
            captured = provider;
            return Task.FromResult(domain with { Installation = Guid.NewGuid() });
        } };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Builder().ConfigureSharpAccessAsync(profile, authority,
            [foreign], _ => { }, _ => { }, default));
        Assert.NotNull(captured);
        Assert.Throws<ObjectDisposedException>(() => captured.GetRequiredService<CandidateProfile>());
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Builder().ConfigureSharpAccessAsync(profile,
            authority, [installed], _ => { }, _ => { }, cancelled.Token));
    }

    // The unselected adapter must never initialize. Online checks must run even on repeated valid JWTs.
    [Fact]
    [Trait("MutationInvariant", "CandidateType")]
    [Trait("MutationInvariant", "CandidateOnline")]
    [Trait("MutationInvariant", "CandidateSubject")]
    public async Task CheckEachProtectedUse()
    {
        using var rsa = RSA.Create(3072);
        var verification = new RsaSecurityKey(rsa.ExportParameters(false)) { KeyId = "fixture" };
        var signing = new SigningCredentials(new RsaSecurityKey(rsa) { KeyId = "fixture" }, SecurityAlgorithms.RsaSha256);
        var domain = new AdmissionDomain(Guid.NewGuid(), Guid.NewGuid(), "fixture", "consumer");
        var options = new AuthOptions();
        options.Passwords.Peppers[options.Passwords.CurrentPepperVersion] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var hasher = new Argon2idPasswordHasher(Options.Create(options));
        var dummy = new DummyPasswordHashProvider(hasher);
        await dummy.InitializeAsync();
        var mapped = CredentialAuthority.Mapped(domain, hasher, dummy, (_, _) => ValueTask.FromResult<HostPasswordObservation?>(null),
            (_, _) => ValueTask.FromResult(false), TimeProvider.System);
        var trusted = new CredentialAuthority(domain, (_, _, _) => ValueTask.FromResult<HostIdentitySnapshot?>(null),
            (_, _) => ValueTask.FromResult(false), TimeProvider.System);
        foreach (var store in new[] { CandidateStore.Postgres, CandidateStore.Sqlite })
        {
            var useMapped = store == CandidateStore.Postgres;
            var profile = new CandidateProfile(domain, store, useMapped ? CandidateCredential.Mapped : CandidateCredential.Trusted, verification);
            var subject = Guid.NewGuid();
            var handle = System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            var preparations = 0;
            var checks = 0;
            var active = true;
            var outage = false;
            var selected = new CandidateInstallation(store, (sp, _) =>
            {
                Assert.Same(profile, sp.GetRequiredService<CandidateProfile>());
                preparations++;
                return Task.FromResult(domain);
            }, (id, reference, _) =>
            {
                checks++;
                if (outage) throw new InvalidOperationException();
                return Task.FromResult(active && id == subject && reference == handle);
            });
            var other = selected with { Store = useMapped ? CandidateStore.Sqlite : CandidateStore.Postgres,
                Prepare = (_, _) => throw new InvalidOperationException() };
            await using var app = await Builder().ConfigureSharpAccessAsync(profile, useMapped ? mapped : trusted,
                [other, selected], _ => { }, host => host.Use(async (request, next) =>
                {
                    Assert.True(request.User.Identity!.IsAuthenticated);
                    Assert.False(request.User.IsInRole("administrator"));
                    await next(request);
                }), default);
            Assert.Equal(1, preparations);
            Assert.Same(selected, app.Services.GetRequiredService<CandidateInstallation>());
            Assert.DoesNotContain(app.Urls, url => !url.EndsWith(":0", StringComparison.Ordinal));
            await app.StartAsync();
            using var transport = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false };
            using var client = new HttpClient(transport) { BaseAddress = new Uri(Assert.Single(app.Urls)) };
            var descriptor = new SecurityTokenDescriptor
            {
                SigningCredentials = signing, TokenType = "sa-first+jwt", Issuer = domain.Issuer,
                Audience = domain.Audience, Expires = DateTime.UtcNow.AddMinutes(1),
                Claims = new Dictionary<string, object> { ["ctx"] = handle, ["sub"] = subject.ToString("D"), ["role"] = "administrator" }
            };
            var signer = new JsonWebTokenHandler();
            var token = signer.CreateToken(descriptor);
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            Assert.Equal(subject.ToString("D"), await client.GetStringAsync(new Uri("/candidate/subject", UriKind.Relative)));
            Assert.Equal(1, checks);
            active = false;
            Assert.Equal(HttpStatusCode.Unauthorized, await Status(client));
            Assert.Equal(2, checks);
            outage = true;
            Assert.Equal(HttpStatusCode.Unauthorized, await Status(client));
            outage = false;
            active = true;
            descriptor.TokenType = "JWT";
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", signer.CreateToken(descriptor));
            Assert.Equal(HttpStatusCode.Unauthorized, await Status(client));
            descriptor.TokenType = "sa-first+jwt";
            descriptor.Claims["sub"] = Guid.Empty.ToString("D");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", signer.CreateToken(descriptor));
            Assert.Equal(HttpStatusCode.Unauthorized, await Status(client));
            Assert.Equal(3, checks);
            descriptor.Claims["sub"] = "invalid";
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", signer.CreateToken(descriptor));
            Assert.Equal(HttpStatusCode.Unauthorized, await Status(client));
            descriptor.Claims["sub"] = subject.ToString("D");
            descriptor.Claims.Remove("ctx");
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", signer.CreateToken(descriptor));
            Assert.Equal(HttpStatusCode.Unauthorized, await Status(client));
            descriptor.Claims["ctx"] = "legacy";
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", signer.CreateToken(descriptor));
            Assert.Equal(HttpStatusCode.Unauthorized, await Status(client));
            Assert.Equal(3, checks);
            await app.StopAsync();
        }
    }

    // Listen only on an ephemeral loopback port with no application logs or outbound dependencies.
    private static WebApplicationBuilder Builder()
    {
        var builder = WebApplication.CreateBuilder(Array.Empty<string>());
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        return builder;
    }

    // Dispose each response and inspect only the status. Bearer material never enters the evidence.
    private static async Task<HttpStatusCode> Status(HttpClient client)
    {
        using var response = await client.GetAsync(new Uri("/candidate/subject", UriKind.Relative));
        return response.StatusCode;
    }
}
