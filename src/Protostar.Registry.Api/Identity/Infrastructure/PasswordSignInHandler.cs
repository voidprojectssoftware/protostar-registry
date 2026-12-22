using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Protostar.Registry.Api.Identity;

/// <summary>The password the registry makes, as an authentication scheme, so that whatever sends a browser to sign in with "the only provider" can send it here.</summary>
/// <remarks>
/// The password is typed into the sign-in page's form, so a challenge sends the browser to that page (ADR 0017 section 6). The sign-in itself is
/// <see cref="PasswordService"/>'s, and the cookie carries it, as for every provider.
/// </remarks>
public sealed class PasswordSignInHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    /// <summary>The authentication scheme name.</summary>
    public const string SchemeName = "Password";

    public PasswordSignInHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    /// <inheritdoc />
    /// <remarks>This scheme never authenticates a request on its own; the cookie carries the sign-in.</remarks>
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());

    /// <summary>Sends the browser to the sign-in page, which goes on to <paramref name="properties"/>' redirect address afterwards.</summary>
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Context.Response.Redirect($"/login?returnUrl={Uri.EscapeDataString(LoginPageEndpoints.LocalReturnUrl(properties.RedirectUri))}");
        return Task.CompletedTask;
    }
}
