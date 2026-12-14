using System.Text;
using System.Text.Encodings.Web;
using System.ComponentModel;
using Microsoft.AspNetCore.Authentication;
using Protostar.Registry.Api.Infrastructure;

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

        login.MapGet("", (
            [Description("Where to continue after sign-in. Must be a path on this registry; anything else falls back to `/`.")] string? returnUrl,
            AuthProviders providers) =>
            Results.Content(RenderLoginPage(providers, LocalReturnUrl(returnUrl)), "text/html; charset=utf-8"))
            .WithName("ShowSignInChooser")
            .WithSummary("Show the sign-in chooser")
            .WithDescription("An HTML page with one button per identity provider. The authorize endpoint sends a browser " +
                "here when it has no registry session.")
            .Produces<string>(StatusCodes.Status200OK, "text/html")
            .WithResponseDescription(StatusCodes.Status200OK, "The chooser page.");

        login.MapGet("/challenge", (
            [Description("The provider's hint (for example `github`) or scheme name.")] string provider,
            [Description("Where to continue after sign-in. Must be a path on this registry; anything else falls back to `/`.")] string? returnUrl,
            [Description("Development only, with `provider=dev`: sign in as this dev user (`priya` signs in as `priya`, external id " +
                "`dev-priya`) instead of `dev`. Lower-case letters, digits and `-`, at most 32 characters.")] string? user,
            AuthProviders providers) =>
        {
            var target = providers.ByHint(provider)
                ?? providers.All.FirstOrDefault(p =>
                    string.Equals(p.Scheme, provider, StringComparison.OrdinalIgnoreCase));

            if (target is null)
                return Results.Text($"Unknown identity provider '{provider}'.", "text/plain", statusCode: StatusCodes.Status400BadRequest);

            var properties = new AuthenticationProperties { RedirectUri = LocalReturnUrl(returnUrl) };
            if (!string.IsNullOrEmpty(user))
            {
                if (target.Scheme != DevelopmentSignInHandler.SchemeName)
                    return Results.Text("Only the dev provider takes a user.", "text/plain", statusCode: StatusCodes.Status400BadRequest);
                if (DevelopmentSignInHandler.UserProblem(user) is { } problem)
                    return Results.Text(problem, "text/plain", statusCode: StatusCodes.Status400BadRequest);
                properties.Items[DevelopmentSignInHandler.UserItem] = user;
            }

            return Results.Challenge(properties, [target.Scheme]);
        })
            .WithName("ChallengeProvider")
            .WithSummary("Sign in with one provider")
            .WithDescription("Sends the browser to the chosen identity provider, then back to `returnUrl`. In Development, " +
                "`provider=dev&user=NAME` signs in as the dev user NAME, so several people can share one development registry.")
            .ProducesRedirect("To the identity provider's sign-in page.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/plain")
            .WithResponseDescription(StatusCodes.Status400BadRequest,
                "No provider has that hint or scheme name, or `user` was given to a provider other than dev or is not a dev user's name.");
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

    private static string RenderLoginPage(AuthProviders providers, string returnUrl)
    {
        var encodedReturn = UrlEncoder.Default.Encode(returnUrl);

        var buttons = new StringBuilder();
        foreach (var provider in providers.All)
        {
            var href = $"/login/challenge?provider={UrlEncoder.Default.Encode(provider.Hint)}&returnUrl={encodedReturn}";
            buttons.Append(
                $"<a class=\"provider\" href=\"{href}\">Continue with {HtmlEncoder.Default.Encode(provider.DisplayName)}</a>");
        }

        // The dev link signs in as `dev`; a named dev user is the same link with `&user=NAME` (registry#215).
        var devNote = providers.OffersDevelopmentSignIn
            ? "<p class=\"note\">Development: add <code>&amp;user=NAME</code> to the dev link to sign in as another dev user.</p>"
            : "";

        return $$"""
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>Sign in to protostar</title>
              <style>
                :root { color-scheme: light dark; }
                body { font-family: system-ui, sans-serif; display: grid; place-items: center;
                       min-height: 100vh; margin: 0; background: #0d1117; color: #e6edf3; }
                main { width: min(22rem, 90vw); padding: 2rem; text-align: center; }
                h1 { margin: 0 0 .25rem; font-size: 1.5rem; }
                p { margin: 0 0 1.5rem; color: #9da7b3; }
                .provider { display: block; padding: .75rem 1rem; margin: .5rem 0; border-radius: .5rem;
                            background: #21262d; color: #e6edf3; text-decoration: none;
                            border: 1px solid #30363d; }
                .provider:hover { background: #30363d; }
                .note { margin-top: 1rem; font-size: .85rem; }
              </style>
            </head>
            <body>
              <main>
                <h1>protostar</h1>
                <p>Choose how to sign in.</p>
                {{buttons}}
                {{devNote}}
              </main>
            </body>
            </html>
            """;
    }
}
