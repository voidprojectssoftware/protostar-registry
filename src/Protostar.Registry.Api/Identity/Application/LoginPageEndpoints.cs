using System.Text;
using System.ComponentModel;
using Microsoft.AspNetCore.Authentication;
using Protostar.Registry.Api.Infrastructure;
using static Protostar.Registry.Api.Identity.BrowserPage;

namespace Protostar.Registry.Api.Identity;

/// <summary>
/// The registry's own sign-in chooser. Rather than slamming the user straight into one provider,
/// <c>/connect/authorize</c> sends unauthenticated users here to pick how they want to sign in;
/// <c>/login/challenge</c> then forwards them through the chosen provider and back to the original
/// authorize request.
/// </summary>
public static class LoginPageEndpoints
{
    public static void MapLoginEndpoints(this WebApplication app)
    {
        var login = app.MapGroup("/login").WithTags(ApiTags.SignIn);

        login.MapGet("", async (
            [Description("Where to continue after sign-in. Must be a path on this registry; anything else falls back to `/`.")] string? returnUrl,
            HttpContext context, AuthProviders providers, SignInSettings settings, AccountService accounts, CancellationToken cancellationToken) =>
                Chooser(context, providers, settings, LocalReturnUrl(returnUrl), first: await accounts.AwaitsFirstAccountAsync(cancellationToken)))
            .WithName("ShowSignInChooser")
            .WithSummary("Show the sign-in chooser")
            .WithDescription("An HTML page with one button per identity provider. The authorize endpoint sends a browser " +
                "here when it has no registry session. While the registry has no account and its first needs no invite, it links to making it.")
            .Produces<string>(StatusCodes.Status200OK, "text/html")
            .WithResponseDescription(StatusCodes.Status200OK, "The chooser page.");

        login.MapGet("/challenge", (
            [Description("The provider's hint (for example `github`) or scheme name.")] string provider,
            [Description("Where to continue after sign-in. Must be a path on this registry; anything else falls back to `/`.")] string? returnUrl,
            [Description("Development only, with `provider=dev`: sign in as this dev user (`priya` signs in as `priya`, external id " +
                "`dev-priya`) instead of `dev`. Lower-case letters, digits and `-`, at most 32 characters.")] string? user,
            HttpContext context, AuthProviders providers) =>
        {
            var target = providers.ByHint(provider)
                ?? providers.All.FirstOrDefault(p =>
                    string.Equals(p.Scheme, provider, StringComparison.OrdinalIgnoreCase));

            if (target is null)
                return Refused(context, "This registry does not offer the way to sign in that this address asks for.", returnUrl);

            var properties = new AuthenticationProperties { RedirectUri = LocalReturnUrl(returnUrl) };
            if (!string.IsNullOrEmpty(user))
            {
                if (target.Scheme != DevelopmentSignInHandler.SchemeName)
                    return Refused(context, "Only the dev provider takes a user.", returnUrl);
                if (DevelopmentSignInHandler.UserProblem(user) is { } problem)
                    return Refused(context, problem, returnUrl);
                properties.Items[DevelopmentSignInHandler.UserItem] = user;
            }

            return Results.Challenge(properties, [target.Scheme]);
        })
            .WithName("ChallengeProvider")
            .WithSummary("Sign in with one provider")
            .WithDescription("Sends the browser to the chosen identity provider, then back to `returnUrl`. In Development, " +
                "`provider=dev&user=NAME` signs in as the dev user NAME, so several people can share one development registry.")
            .ProducesRedirect("To the identity provider's sign-in page.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/html")
            .WithResponseDescription(StatusCodes.Status400BadRequest,
                "A page saying so: no provider has that hint or scheme name, or `user` was given to a provider other than dev or is not a dev user's name.");
    }

    /// <summary>
    /// Only permit local return URLs, so the chooser can never be used as an open redirect. Falls
    /// back to the app root.
    /// </summary>
    internal static string LocalReturnUrl(string? returnUrl) =>
        !string.IsNullOrEmpty(returnUrl)
        && Uri.IsWellFormedUriString(returnUrl, UriKind.Relative)
        && returnUrl.StartsWith('/')
        && !returnUrl.StartsWith("//")
            ? returnUrl
            : "/";

    /// <summary>The sign-in page: one button for each way in, and the password's form itself.</summary>
    /// <param name="context">The request.</param>
    /// <param name="providers">The ways in, in the configured order.</param>
    /// <param name="settings">The sign-in settings.</param>
    /// <param name="returnUrl">Where to go on afterwards, a path on this registry.</param>
    /// <param name="passwordProblem">Why the last password signed nobody in, said beside its field; or <c>null</c>.</param>
    /// <param name="first">Whether the registry has no account yet and its first needs no invite (ADR 0020).</param>
    internal static IResult Chooser(
        HttpContext context, AuthProviders providers, SignInSettings settings, string returnUrl, string? passwordProblem = null, bool first = false)
    {
        var buttons = new StringBuilder();
        foreach (var provider in providers.All)
        {
            // The password is typed on this page, in a plain form that works without JavaScript.
            if (provider.Hint == SignInSettings.Password)
            {
                buttons.Append(PasswordPages.SignInForm(context, returnUrl, passwordProblem));
                if (!providers.OffersPasskeys)
                    buttons.Append($"<p class=\"note\">Lost your password? <a href=\"{H($"{RecoveryEndpoints.Path}?returnUrl={Uri.EscapeDataString(returnUrl)}")}\">Use a recovery code</a>.</p>");
                continue;
            }

            // A passkey prompt has to start from a click on the registry's page, so its button is a form the script runs.
            if (provider.Hint == SignInSettings.Passkey)
            {
                buttons.Append(PasskeyPages.SignInButton(settings.Passkeys!, returnUrl, others: providers.All.Count > 1));
                buttons.Append($"<p class=\"note\">Lost your {(providers.OffersPassword ? "passkey or password" : "passkey")}? <a href=\"{H($"{RecoveryEndpoints.Path}?returnUrl={Uri.EscapeDataString(returnUrl)}")}\">Use a recovery code</a>.</p>");
                continue;
            }

            var href = $"/login/challenge?provider={Uri.EscapeDataString(provider.Hint)}&returnUrl={Uri.EscapeDataString(returnUrl)}";
            buttons.Append($"<a class=\"provider\" href=\"{H(href)}\">Continue with {H(provider.DisplayName)}</a>");
        }

        // The dev link signs in as `dev`; a named dev user is the same link with `&user=NAME` (registry#215).
        var devNote = providers.OffersDevelopmentSignIn
            ? "<p class=\"note\">Development: add <code>&amp;user=NAME</code> to the dev link to sign in as another dev user.</p>"
            : "";

        var join = H($"{JoinPageEndpoints.Path}?returnUrl={Uri.EscapeDataString(returnUrl)}");
        var invite = first
            ? $"<p class=\"note\">This registry has no accounts yet. <a href=\"{join}\">Make the first account</a>: it needs no invite, and is the administrator's.</p>"
            : settings.InviteOnly || settings.Passkeys is not null || providers.OffersPassword
            ? $"<p class=\"note\">New here? <a href=\"{join}\">Join with an invite</a>.</p>"
            : "";

        var choose = providers.All.Count == 1 && providers.OffersPassword ? "Sign in with the password this registry made for you." : "Choose how to sign in.";
        return Render(context, "Sign in to protostar", $"<h1>protostar</h1><p>{choose}</p>{buttons}{invite}{devNote}",
            passwordProblem is null ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest, centered: true);
    }

    // The answer to an address that names a way to sign in the registry does not have. Never what it named.
    private static IResult Refused(HttpContext context, string explanation, string? returnUrl) =>
        Render(context, "Choose another way to sign in", $"""
            <h1>Choose another way to sign in</h1>
            <p>{H(explanation)}</p>
            <a class="provider" href="{H($"/login?returnUrl={Uri.EscapeDataString(LocalReturnUrl(returnUrl))}")}">See the ways to sign in</a>
            """, StatusCodes.Status400BadRequest, centered: true);
}
