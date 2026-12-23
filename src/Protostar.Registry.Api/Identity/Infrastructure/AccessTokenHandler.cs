using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using Protostar.Registry.Api.Infrastructure;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Protostar.Registry.Api.Identity;

/// <summary>Authenticates an <see cref="AccessToken"/> sent as <c>Authorization: Bearer protostar_pat_...</c>.</summary>
/// <remarks>
/// Looks the token up on every request, with its owner's account, so a revocation or a closed account applies to the next one. A revoked, an expired and an unknown token
/// fail the same way. The value is never logged or put into a message. With a <see cref="SignInKey"/>, one without this registry's tag is
/// refused before that, and is told so: that says how it was made, not whether it exists.
/// </remarks>
public sealed class AccessTokenHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "AccessToken";

    /// <summary>The claim holding the token's id; only a principal made from an access token has it.</summary>
    public const string TokenIdClaim = "access_token_id";

    private const string BearerPrefix = "Bearer ";

    private readonly RegistryDbContext _db;
    private readonly ProofTags _tags;
    private bool _closed;

    public AccessTokenHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, RegistryDbContext db, ProofTags tags)
        : base(options, logger, encoder) => (_db, _tags) = (db, tags);

    /// <summary>The access token <paramref name="request"/> presents, or <c>null</c> when it presents none or another kind of credential.</summary>
    /// <remarks>Reads the header only: a query string ends up in logs.</remarks>
    public static string? Presented(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var value = header[BearerPrefix.Length..].Trim();
        return value.StartsWith(AccessTokenSecret.Prefix, StringComparison.Ordinal) ? value : null;
    }

    /// <summary>What a caller is told whose access token, <paramref name="presented"/>, was refused.</summary>
    public static string RefusedTitle(string? presented, ProofTags tags) => presented is null || AccessTokenSecret.IsProven(presented, tags)
        ? "The registry refused the access token: it was revoked, has expired, or is not one of this registry's."
        : "The registry refused the access token: it was not made with the sign-in key this registry has now. If it was made before that key was set or replaced, make a new one.";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (Presented(Request) is not { } presented)
            return AuthenticateResult.NoResult();
        if (!AccessTokenSecret.IsProven(presented, _tags))
            return AuthenticateResult.Fail("The access token was not made with this registry's sign-in key.");

        var hash = AccessTokenSecret.HashOf(presented);
        // The owner's account is asked in the same query, on every request: a closed account's token is refused from then on (ADR 0022).
        var found = await _db.AccessTokens.AsNoTracking()
            .Where(t => t.Hash == hash)
            .Select(t => new { Token = t, Open = _db.Users.Any(u => u.Id == t.OwnerId && u.ClosedAt == null) })
            .SingleOrDefaultAsync(Context.RequestAborted);
        if (found is not { Token: var token } || !token.IsUsable(DateTimeOffset.UtcNow))
            return AuthenticateResult.Fail("The access token is not usable.");
        if (!found.Open)
        {
            _closed = true;
            return AuthenticateResult.Fail(ClosedAccount.TokenRefusal);
        }

        var identity = new ClaimsIdentity(SchemeName, Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Subject, token.OwnerId.ToString())
            .SetClaim(TokenIdClaim, token.Id.ToString())
            .SetClaim(RegistryCaller.MachineIdClaim, token.MachineId.ToString())
            .SetScopes(token.ReadOnly ? RegistryAuthorization.ReadScope : RegistryAuthorization.FullScope);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer error=\"invalid_token\"";
        return Results.Problem(
            statusCode: StatusCodes.Status401Unauthorized,
            type: AccessTokenProblemTypes.Refused,
            title: _closed ? ClosedAccount.TokenRefusal : RefusedTitle(Presented(Request), _tags)).ExecuteAsync(Context);
    }

    // Only a read-only token is refused where the API policy applies; everywhere else it is for being a token at all.
    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        (Context.User.HasScope(RegistryAuthorization.ReadScope)
            ? Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                type: AccessTokenProblemTypes.ReadOnly,
                title: "This access token is read-only, so it cannot do this.")
            : Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                type: AccessTokenProblemTypes.SignInRequired,
                title: "An access token cannot do this. Sign in instead.")).ExecuteAsync(Context);
}

/// <summary>Problem <c>type</c> URIs for what an access token is refused; clients branch on these, not on titles.</summary>
public static class AccessTokenProblemTypes
{
    /// <summary>The token was revoked, has expired or is unknown; the registry does not say which (status <c>401</c>).</summary>
    public const string Refused = "https://protostar.dev/problems/access-token-refused";

    /// <summary>A read-only token was used on an endpoint that may change something (status <c>403</c>).</summary>
    public const string ReadOnly = "https://protostar.dev/problems/read-only-access-token";

    /// <summary>An access token was used where only a signed-in user is accepted (status <c>403</c>).</summary>
    public const string SignInRequired = "https://protostar.dev/problems/sign-in-required";

    /// <summary>The user already has a working token of that name (status <c>409</c>).</summary>
    public const string NameTaken = "https://protostar.dev/problems/access-token-name-taken";
}
