using System.Diagnostics;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OAuth;
using Protostar.Registry.Api.Infrastructure;
using static Protostar.Registry.Api.Identity.BrowserPage;

namespace Protostar.Registry.Api.Identity;

/// <summary>What a browser is shown when it comes back from GitHub and is not signed in by it (ADR 0017 section 9).</summary>
/// <remarks>
/// <para>
/// Without this the GitHub handler throws, which answers <c>500</c>, or, when the person pressed Cancel, goes on to a <c>404</c>.
/// </para>
/// <para>
/// The sign-in's sealed state holds the request that was waiting for it, such as the CLI's authorize request with its PKCE
/// challenge. Whenever that state opens, the page offers to try again with the same request, so the CLI need not start over. It
/// does so for a sign-in this browser did not begin too: the link does nothing that opening the authorize request itself would not.
/// </para>
/// <para>
/// A sign-in that carries an invite (<see cref="JoinRefusals.InviteItem"/>) goes on with it, in a form, so that its code is in no address. Not
/// when this browser did not begin the sign-in or has finished it: a callback's address is in access logs, and whoever reads one there must not
/// get the invite out of it.
/// </para>
/// <para>
/// Nothing from the callback's query string and no exception message is on the page. The log gets GitHub's error code only when it is
/// one GitHub documents, and the exception only when it is not made of the query string, which can hold anything.
/// </para>
/// </remarks>
public static class GitHubCallback
{
    /// <summary>Where GitHub sends the browser back to, as GitHub's OAuth app has it registered.</summary>
    public const string Path = "/signin-github";

    // What the framework says when the state is good and this browser has no cookie for it: used already, expired, or another browser's.
    private const string NotThisBrowsers = "Correlation failed.";

    // https://docs.github.com/en/apps/oauth-apps/maintaining-oauth-apps/troubleshooting-authorization-request-errors, and the same for access token requests.
    private static readonly string[] KnownErrors =
        ["application_suspended", "bad_verification_code", "incorrect_client_credentials", "redirect_uri_mismatch", "unverified_user_email"];

    /// <summary>Answers a failed or refused sign-in with a page.</summary>
    public static void AnswerFailuresWithPages(OAuthOptions options)
    {
        options.CallbackPath = Path;

        options.Events.OnAccessDenied = context => AnswerAsync(context, "cancelled", StatusCodes.Status400BadRequest, context.Properties,
            "Sign-in cancelled",
            "GitHub did not share your account with this registry, so you were not signed in.");

        options.Events.OnRemoteFailure = context =>
        {
            // The registry could not read its keys, so nothing is known about this sign-in. The handler throws and StartupGate answers.
            if (context.HttpContext.Features.Get<StartupRefusal>() is not null)
                return Task.CompletedTask;

            // The handler leaves the state out when what failed was its call to GitHub.
            var state = context.Properties ?? options.StateDataFormat.Unprotect(context.Request.Query["state"]);
            if (state is null)
                return AnswerAsync(context, "unknown-state", StatusCodes.Status400BadRequest, null,
                    "Start the sign-in again",
                    "This address does not belong to a sign-in that the registry can go on with, so you were not signed in.");

            if (context.Failure?.Message == NotThisBrowsers)
                return AnswerAsync(context, "not-this-browsers", StatusCodes.Status400BadRequest, state,
                    "This sign-in cannot be finished",
                    "It took too long, was already used, or was started in another browser.",
                    joinAgain: state.Items.Remove(JoinRefusals.InviteItem));

            // With an error in the address, the exception's message is that error, its description and its address: text anyone who
            // starts a sign-in can write. Without one, the exception is about the registry's own call to GitHub, and says what went wrong.
            var sent = context.Request.Query["error"].ToString();
            var error = sent.Length > 0 ? sent : context.Failure?.Data["error"] as string;
            Log(context).GitHubSignInFailed(sent.Length > 0 ? null : context.Failure, KnownErrors.Contains(error) ? error! : "none that is known");
            // 503 and not 502, which some front doors replace with a page of their own.
            return AnswerAsync(context, "github-failed", StatusCodes.Status503ServiceUnavailable, state,
                "GitHub did not finish the sign-in",
                "You were not signed in. Wait a moment, then try again. If it keeps happening, tell the person who runs this registry: its log has the reason.");
        };
    }

    private static async Task AnswerAsync(
        HandleRequestContext<RemoteAuthenticationOptions> context, string reason, int status, AuthenticationProperties? state, string title, string explanation,
        bool joinAgain = false)
    {
        Activity.Current?.Refused($"github-callback-{reason}");
        if (status < StatusCodes.Status500InternalServerError)
            Log(context).GitHubSignInNotCompleted(reason);

        string next;
        if (state is null)
        {
            next = "<p>Go back to the app or the terminal you were signing in from, and start again there.</p>";
        }
        else
        {
            var providers = context.HttpContext.RequestServices.GetRequiredService<AuthProviders>();
            var goOn = LoginPageEndpoints.LocalReturnUrl(state.RedirectUri);
            var returnUrl = Uri.EscapeDataString(goOn);
            var otherWays = providers.Sole is null
                ? $"<a class=\"provider\" href=\"{H($"/login?returnUrl={returnUrl}")}\">Choose another way to sign in</a>"
                : "";
            var again = joinAgain
                ? $"<a class=\"provider\" href=\"{H($"{JoinPageEndpoints.Path}?returnUrl={returnUrl}")}\">Use your invite again</a>"
                : state.Items.TryGetValue(JoinRefusals.InviteItem, out var invite) && invite is not null
                    ? JoinPages.TryAgainForm(providers, invite, goOn)
                    : $"<a class=\"provider\" href=\"{H($"/login/challenge?provider={SignInSettings.GitHub}&returnUrl={returnUrl}")}\">Try again with GitHub</a>{otherWays}";
            next = $"""
                {again}
                <p class="note">Trying again goes on with what you were signing in to. If an app or a terminal has stopped waiting, start again there.</p>
                """;
        }

        await Render(context.HttpContext, title, $"<h1>{H(title)}</h1><p>{H(explanation)}</p>{next}", status, centered: true)
            .ExecuteAsync(context.HttpContext);
        context.HandleResponse();
    }

    private static ILogger Log(HandleRequestContext<RemoteAuthenticationOptions> context) =>
        context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(GitHubCallback).FullName!);
}
