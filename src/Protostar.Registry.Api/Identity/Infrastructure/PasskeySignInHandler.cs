using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Protostar.Registry.Api.Identity;

/// <summary>The passkey provider as an authentication scheme, so that whatever sends a browser to sign in with "the only provider" can send it here.</summary>
/// <remarks>
/// A browser wants a click before it shows a passkey prompt, so a challenge cannot start one. It goes to the sign-in page instead, which has the
/// button (ADR 0017 section 6). The sign-in itself is <see cref="PasskeyService"/>'s, and the cookie carries it, as for every provider.
/// </remarks>
public sealed class PasskeySignInHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    /// <summary>The authentication scheme name.</summary>
    public const string SchemeName = "Passkey";

    public PasskeySignInHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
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
