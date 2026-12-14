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
/// Challenges and refusals go to OpenIddict, as they did when the API used its scheme directly.
/// </remarks>
public sealed class ApiSignInTokenHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public const string SchemeName = "ApiSignIn";

    public ApiSignInTokenHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    /// <summary>Sends challenges and refusals to OpenIddict's validation scheme.</summary>
    public static void Configure(AuthenticationSchemeOptions options)
    {
        options.ForwardChallenge = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
        options.ForwardForbid = OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var result = await Context.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        if (!result.Succeeded)
            return result;

        return result.Principal.GetAudiences().IsEmpty
            ? AuthenticateResult.Success(new AuthenticationTicket(result.Principal, Scheme.Name))
            : AuthenticateResult.Fail("The token was issued for another resource.");
    }
}
