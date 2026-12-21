using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace SharpAccess.Identity;

// Isolate G2 references from every legacy token shape and from host authentication schemes.
internal static class CandidateBearer
{
    internal const string Scheme = "SharpAccess.Candidate";

    // The host supplies one pinned public RSA key. No issuer discovery or fallback key selection.
    internal static void Configure(JwtBearerOptions options, CandidateProfile profile, CandidateInstallation selected)
    {
        options.MapInboundClaims = false;
        options.SaveToken = false;
        options.IncludeErrorDetails = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = profile.Domain.Issuer,
            ValidAudience = profile.Domain.Audience,
            ValidTypes = ["sa-first+jwt"],
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
            IssuerSigningKey = profile.VerificationKey,
            ValidateIssuerSigningKey = true,
            TryAllIssuerSigningKeys = false,
            IgnoreTrailingSlashWhenValidatingAudience = false,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            RequireSignedTokens = true,
            RequireExpirationTime = true,
            ClockSkew = TimeSpan.Zero
        };
        options.TokenHandlers.Clear();
        options.TokenHandlers.Add(new JsonWebTokenHandler { MaximumTokenSizeInBytes = 8192, MapInboundClaims = false });
        options.Events.OnTokenValidated = context => CheckAsync(context, profile, selected);
    }

    // Reject incompatible token headers and ambiguous issuer-scoped subjects before looking up a handle.
    private static bool HasSubject(JsonWebToken jwt, CandidateProfile profile, out Guid subject)
    {
        subject = Guid.Empty;
        return !(jwt.EncodedToken.Length > 8192 || jwt.Kid != profile.VerificationKey.KeyId
            || jwt.Audiences.Count() != 1 || !Guid.TryParseExact(jwt.Subject, "D", out subject) || subject == Guid.Empty);
    }

    // Require a fresh authoritative lookup even for a valid signature. Only the internal subject
    // survives authentication. No token-supplied tenant, role or permission becomes an authority.
    private static async Task CheckAsync(TokenValidatedContext context,
        CandidateProfile profile, CandidateInstallation selected)
    {
        if (context.SecurityToken is not JsonWebToken jwt || !HasSubject(jwt, profile, out var subject)
            || !jwt.TryGetPayloadValue<string>("ctx", out var reference) || !AccessContext.IsCanonical(reference))
        {
            context.Fail("Invalid candidate token.");
            return;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(context.HttpContext.RequestAborted);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        bool current;
        try
        {
            current = await selected.CheckCurrent(subject, reference, budget.Token).WaitAsync(budget.Token).ConfigureAwait(false);
        }
        catch (Exception) when (!context.HttpContext.RequestAborted.IsCancellationRequested)
        {
            context.Fail("Authority unavailable.");
            return;
        }
        if (!current || jwt.ValidTo <= DateTime.UtcNow)
        {
            context.Fail("Inactive candidate context.");
            return;
        }

        var identity = new System.Security.Claims.ClaimsIdentity(Scheme);
        identity.AddClaim(new System.Security.Claims.Claim("sub", subject.ToString("D")));
        context.Principal = new System.Security.Claims.ClaimsPrincipal(identity);
    }
}
