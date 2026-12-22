using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;

namespace Protostar.Registry.Api.Identity;

/// <summary>
/// A Development-only sign-in provider that signs the browser in as a local user, with no upstream identity provider: the
/// fixed user <c>dev</c>, or a named one (<c>/login/challenge?provider=dev&amp;user=priya</c>).
/// </summary>
/// <remarks>
/// It stands in for the GitHub leg only: the rest of the flow (the chooser, <c>/connect/authorize</c>,
/// PKCE, the CLI's loopback callback, token issue and refresh, user creation) runs exactly as it does
/// with GitHub. That lets the stack be exercised end to end on a machine without GitHub OAuth app
/// credentials, by people and by agents. A named user lets several people share one Development registry, each with an
/// account of their own (registry#215, for the usability council). It is registered only when the host environment is
/// Development; see Program.cs.
/// </remarks>
public sealed partial class DevelopmentSignInHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    /// <summary>The authentication scheme name.</summary>
    public const string SchemeName = "DevLocal";

    /// <summary>The stable external id of the local user, stored where a GitHub id would be.</summary>
    public const string UserId = "dev-local";

    /// <summary>The local user's login.</summary>
    public const string Login = "dev";

    /// <summary>The key of the challenge property that carries a named user, set by <c>/login/challenge</c>.</summary>
    public const string UserItem = "dev_user";

    /// <summary>The longest name a named dev user may have.</summary>
    public const int MaxUserLength = 32;

    public DevelopmentSignInHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    /// <summary>Why <paramref name="user"/> cannot name a dev user; <c>null</c> when it can.</summary>
    /// <remarks>
    /// Lower-case letters, digits and <c>-</c>, at most <see cref="MaxUserLength"/>. <c>local</c> is refused because its external
    /// id, <c>dev-local</c>, is the fixed user's.
    /// </remarks>
    public static string? UserProblem(string user) =>
        !UserName().IsMatch(user) ? $"A dev user's name is lower-case letters, digits and '-', at most {MaxUserLength} characters."
        : user == "local" ? "'local' is the fixed dev user's id; leave out the user to sign in as dev."
        : null;

    /// <summary>The claims the local user signs in with: the fixed <c>dev</c> user for <c>null</c>, else the named one.</summary>
    /// <param name="user">A name <see cref="UserProblem"/> accepts, or <c>null</c>.</param>
    /// <remarks>The claims mirror what the GitHub handler produces, so user creation treats both the same, and keys a user by its external id.</remarks>
    public static IReadOnlyList<Claim> ClaimsFor(string? user) => user is null
        ?
        [
            new Claim(ClaimTypes.NameIdentifier, UserId),
            new Claim(ClaimTypes.Name, Login),
            new Claim("urn:github:name", "Local dev user"),
        ]
        :
        [
            new Claim(ClaimTypes.NameIdentifier, $"dev-{user}"),
            new Claim(ClaimTypes.Name, user),
            new Claim("urn:github:name", $"{user} (dev)"),
        ];

    /// <inheritdoc />
    /// <remarks>This scheme never authenticates a request on its own; the cookie carries the sign-in.</remarks>
    protected override Task<AuthenticateResult> HandleAuthenticateAsync() => Task.FromResult(AuthenticateResult.NoResult());

    /// <summary>Signs the local user into the cookie and returns to the challenge's redirect URI.</summary>
    /// <remarks>A named user comes from <see cref="UserItem"/>, which <c>/login/challenge</c> checked; a name that fails the check here signs in no one.</remarks>
    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var user = properties.Items.TryGetValue(UserItem, out var named) && !string.IsNullOrEmpty(named) ? named : null;
        if (user is not null && UserProblem(user) is not null)
        {
            Context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        // It stands in for GitHub's answer, which is what lets a sign-in look up its account (ADR 0017 section 8). Development only.
        Infrastructure.RequestProof.Establish(Context);
        var identity = new ClaimsIdentity(ClaimsFor(user), SchemeName);
        // As GitHub's state does, so joining with an invite works, and is refused, the same way.
        var signIn = new AuthenticationProperties { Items = { [JoinRefusals.ReturnUrlItem] = properties.RedirectUri } };
        if (properties.Items.TryGetValue(JoinRefusals.InviteItem, out var invite))
            signIn.Items[JoinRefusals.InviteItem] = invite;
        await Context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity), signIn);
        Context.Response.Redirect(LoginPageEndpoints.LocalReturnUrl(properties.RedirectUri));
    }

    [GeneratedRegex("^[a-z0-9-]{1,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex UserName();
}
