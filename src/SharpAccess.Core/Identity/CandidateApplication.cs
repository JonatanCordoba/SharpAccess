using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace SharpAccess.Identity;

// Explicit commissioning choices. No default enum member, legacy binder or provider discovery.
internal enum CandidateStore { Postgres = 1, Sqlite }
internal enum CandidateCredential { Mapped = 1, Trusted }

// Host owns asymmetric key distribution. The candidate accepts only first-use access contexts.
internal sealed record CandidateProfile(AdmissionDomain Domain, CandidateStore Store,
    CandidateCredential Credential, RsaSecurityKey VerificationKey);

// The selected adapter alone owns native resources. A fresh check must include the local receipt,
// independent acknowledgement and current authority. Never bind delegates from a request.
internal sealed record CandidateInstallation(CandidateStore Store,
    Func<IServiceProvider, CancellationToken, Task<AdmissionDomain>> Prepare,
    Func<Guid, string, CancellationToken, Task<bool>> CheckCurrent);

// Internal G2 composition only. The existing public setup does not register this authentication path.
internal static class CandidateApplication
{
    // Select the commissioned provider before building once. Host hooks own application-specific
    // services and post-authorization middleware. The caller owns listening and eventual disposal.
    internal static async Task<WebApplication> ConfigureSharpAccessAsync(this WebApplicationBuilder builder,
        CandidateProfile profile, CredentialAuthority authority, IReadOnlyList<CandidateInstallation> available,
        Action<IServiceCollection> services, Action<WebApplication> middleware, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Validate(profile, authority);
        var selected = available.Single(adapter => adapter.Store == profile.Store);
        services(builder.Services);
        if (builder.Services.Any(item => item.ServiceType == typeof(CandidateInstallation)
            || item.ServiceType == typeof(CredentialAuthority) || item.ServiceType == typeof(CandidateProfile)))
        {
            throw new InvalidOperationException("Duplicate commissioning.");
        }
        builder.Services.AddSingleton(profile);
        builder.Services.AddSingleton(authority);
        builder.Services.AddSingleton(selected);
        builder.Services.AddAuthentication(CandidateBearer.Scheme)
            .AddJwtBearer(CandidateBearer.Scheme, options => CandidateBearer.Configure(options, profile, selected));
        builder.Services.AddAuthorization();
        var app = builder.Build();
        try
        {
            await ReadyAsync(app.Services, selected, profile, token).ConfigureAwait(false);
            app.UseRouting();
            app.UseAuthentication();
            app.UseAuthorization();
            middleware(app);
            app.MapGet("/candidate/subject", (HttpContext context) => context.User.FindFirst("sub")!.Value)
                .RequireAuthorization(policy => policy.AddAuthenticationSchemes(CandidateBearer.Scheme).RequireAuthenticatedUser());
            return app;
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // Require an explicit mode matching the actual verifier and a bounded asymmetric trust profile.
    private static void Validate(CandidateProfile profile, CredentialAuthority authority)
    {
        if (profile.Store is not (CandidateStore.Postgres or CandidateStore.Sqlite)
            || profile.Credential is not (CandidateCredential.Mapped or CandidateCredential.Trusted)
            || !authority.IsFor(profile.Domain, profile.Credential == CandidateCredential.Mapped)
            || profile.VerificationKey.KeySize < 3072 || string.IsNullOrWhiteSpace(profile.VerificationKey.KeyId))
        {
            throw new ArgumentException("Invalid candidate profile.");
        }
    }

    // A foreign default scheme, duplicate handler or mismatched installation must fail before traffic.
    private static async Task ReadyAsync(IServiceProvider provider, CandidateInstallation selected,
        CandidateProfile profile, CancellationToken token)
    {
        var schemes = provider.GetRequiredService<IAuthenticationSchemeProvider>();
        if ((await schemes.GetAllSchemesAsync().ConfigureAwait(false)).Single().Name != CandidateBearer.Scheme
            || (await schemes.GetDefaultAuthenticateSchemeAsync().ConfigureAwait(false))?.Name != CandidateBearer.Scheme
            || (await schemes.GetDefaultChallengeSchemeAsync().ConfigureAwait(false))?.Name != CandidateBearer.Scheme)
        {
            throw new InvalidOperationException("Conflicting authentication scheme.");
        }
        var observed = await selected.Prepare(provider, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (observed != profile.Domain)
        {
            throw new InvalidOperationException("Uncommissioned authority.");
        }
    }
}
