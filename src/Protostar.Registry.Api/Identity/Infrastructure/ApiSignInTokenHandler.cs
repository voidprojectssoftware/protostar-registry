using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;

namespace Protostar.Registry.Api.Identity;

/// <summary>Authenticates a signed-in client's OpenIddict access token for the HTTP API, refusing one issued for a resource.</summary>
/// <remarks>
/// OpenIddict validates the token; this adds one rule. A token issued with a <c>resource</c> (RFC 8707) has that resource as its
/// audience, and today the only one is the MCP endpoint (ADR 0007), so a token held by an MCP client is good at <c>/mcp</c> and
/// nowhere else. A sign-in without a resource, which is every CLI sign-in, has no audience and is accepted as before.
/// A token with an audience is answered <c>401 invalid_token</c> (RFC 6750); other challenges and refusals go to OpenIddict, as they did
/// when the API used its scheme directly. On a registry that offers recovery, a token whose sign-in was revoked is answered the same way, and on every
/// registry a token whose account is closed (ADR 0022).
/// </remarks>
public sealed class ApiSignInTokenHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "ApiSignIn";

    public ApiSignInTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    private string? _refusal;

    /// <summary>Sends refusals to OpenIddict's validation scheme.</summary>
    public static void Configure(AuthenticationSchemeOptions options) =>
        options.ForwardForbid = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var result = await Context.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        if (!result.Succeeded)
            return result;

        if (!result.Principal.GetAudiences().IsEmpty)
        {
            _refusal = "The token was issued for another resource, such as the MCP endpoint.";
            return AuthenticateResult.Fail("The token was issued for another resource.");
        }

        // The account is looked up on every request, whatever the registry offers: a closed account's token is refused from its next request, not
        // when it runs out (ADR 0022). The token has proved itself above, so with a sign-in key the request may open a connection for this.
        if (!await ClosedAccount.IsOpenAsync(
            Context.RequestServices.GetRequiredService<Infrastructure.RegistryDbContext>(), result.Principal.GetClaim(OpenIddictConstants.Claims.Subject), Context.RequestAborted))
        {
            _refusal = ClosedAccount.TokenRefusal;
            return AuthenticateResult.Fail(_refusal);
        }

        // An access token is a signed JWT, good until it expires unless something is looked up. Where the operator can end every sign-in of an
        // account (create-recovery-link --sign-out-everywhere), the sign-in it came from is looked up, so a token from before that is refused
        // from its next request, not an hour later. A registry without recovery has no such command, and looks nothing up, as before.
        if (Context.RequestServices.GetRequiredService<AuthProviders>().OffersRecovery && result.Principal.GetAuthorizationId() is { } authorizationId)
        {
            var authorizations = Context.RequestServices.GetRequiredService<IOpenIddictAuthorizationManager>();
            if (await authorizations.FindByIdAsync(authorizationId, Context.RequestAborted) is not { } authorization ||
                !await authorizations.HasStatusAsync(authorization, OpenIddictConstants.Statuses.Valid, Context.RequestAborted))
            {
                _refusal = "The sign-in this token came from was ended.";
                return AuthenticateResult.Fail(_refusal);
            }
        }

        return AuthenticateResult.Success(new AuthenticationTicket(result.Principal, Scheme.Name));
    }

    // OpenIddict validated the token, so its own challenge would not say what is wrong with it.
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (_refusal is null)
            return Context.ChallengeAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme, properties);

        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = $"Bearer error=\"invalid_token\", error_description=\"{_refusal}\"";
        return Task.CompletedTask;
    }
}
