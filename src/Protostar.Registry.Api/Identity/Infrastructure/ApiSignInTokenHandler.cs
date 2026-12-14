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
/// when the API used its scheme directly.
/// </remarks>
public sealed class ApiSignInTokenHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "ApiSignIn";

    public ApiSignInTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    private bool _issuedForAnotherResource;

    /// <summary>Sends refusals to OpenIddict's validation scheme.</summary>
    public static void Configure(AuthenticationSchemeOptions options) =>
        options.ForwardForbid = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var result = await Context.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        if (!result.Succeeded)
            return result;

        if (result.Principal.GetAudiences().IsEmpty)
            return AuthenticateResult.Success(new AuthenticationTicket(result.Principal, Scheme.Name));

        _issuedForAnotherResource = true;
        return AuthenticateResult.Fail("The token was issued for another resource.");
    }

    // OpenIddict validated the token, so its own challenge would not say what is wrong with it.
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (!_issuedForAnotherResource)
            return Context.ChallengeAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme, properties);

        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate =
            "Bearer error=\"invalid_token\", error_description=\"The token was issued for another resource, such as the MCP endpoint.\"";
        return Task.CompletedTask;
    }
}
