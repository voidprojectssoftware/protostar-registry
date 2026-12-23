using System.Diagnostics;
using System.Text;
using Protostar.Registry.Api.Infrastructure;
using static Protostar.Registry.Api.Identity.BrowserPage;

namespace Protostar.Registry.Api.Identity;

/// <summary>The HTML of joining with an invite: the page that takes the code, the one afterwards, and the one for someone who was given no account.</summary>
/// <remarks>
/// A code is only ever in a page's form and in the body of its post, never in an address the registry makes. An invite link has it after the
/// <c>#</c>, which a browser does not send; the pages' script puts it in the form and takes it out of the address.
/// </remarks>
public static class JoinPages
{
    /// <summary>The form field with the invite's code.</summary>
    public const string CodeField = "code";

    /// <summary>The form field with where to go on afterwards.</summary>
    public const string ReturnUrlField = "returnUrl";

    /// <summary>The form field, on the buttons, with the hint of the provider to sign in with.</summary>
    public const string ProviderField = "provider";

    /// <summary>The page an invite link opens.</summary>
    /// <param name="context">The request.</param>
    /// <param name="providers">The ways to sign in, one button each.</param>
    /// <param name="returnUrl">Where to go on afterwards, a path on this registry.</param>
    /// <param name="typed">What the person sent, to correct; <c>null</c> on the first visit.</param>
    /// <param name="refusal">Why that does not work, or <c>null</c>.</param>
    /// <param name="first">Whether the registry has no account yet and its first needs no invite: then the page makes that account (ADR 0020).</param>
    public static IResult Join(
        HttpContext context, AuthProviders providers, string returnUrl, string? typed = null, JoinRefusal? refusal = null, bool first = false)
    {
        if (first)
            return First(context, providers, returnUrl);

        var problem = refusal is null ? null
            : refusal == JoinRefusal.InviteRequired ? "Another account was made first, a moment ago, so joining this registry needs an invite now. Paste its code."
            : string.IsNullOrWhiteSpace(typed) ? "Paste the code of your invite first."
            : Explain(refusal.Value);
        var error = problem is null ? "" : $"<p class=\"error\" id=\"code-error\" role=\"alert\">{H(problem)}</p>";
        var signIn = providers.Sole is { } sole
            ? $"/login/challenge?provider={Uri.EscapeDataString(sole.Hint)}&returnUrl={Uri.EscapeDataString(returnUrl)}"
            : $"/login?returnUrl={Uri.EscapeDataString(returnUrl)}";

        return Render(context, "Join this registry", $"""
            <h1>Join this registry</h1>
            <p>An invite makes you an account. It works once.</p>
            <form class="stacked" method="post" action="{JoinPageEndpoints.Path}">
              <input type="hidden" name="{ReturnUrlField}" value="{H(returnUrl)}">
              <label for="code">Invite code</label>
              <input type="text" id="code" name="{CodeField}" value="{H(typed)}" required autocomplete="off" autocapitalize="characters" spellcheck="false"
                aria-describedby="code-help{(problem is null ? "" : " code-error")}"{(problem is null ? "" : " aria-invalid=\"true\"")}>
              {error}
              <p class="help" id="code-help">Your invite link fills this in. You can also paste the link or its code here, with or without dashes.</p>
              {ProviderButtons(providers, "Join with")}
            </form>
            <noscript><p class="note">This browser does not run JavaScript, so your link did not fill in the code. Copy the link you were sent and paste it above.</p></noscript>
            <p class="note">Already have an account here? <a href="{H(signIn)}">Sign in</a>. You do not need an invite.</p>
            {Script}
            """, refusal is null ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest, centered: true);
    }

    // The join page of a registry that has no account yet: the first needs no invite, and is its administrator's (ADR 0020). The form posts no code.
    private static IResult First(HttpContext context, AuthProviders providers, string returnUrl) => Render(context, "Make the first account", $"""
        <h1>Make the first account</h1>
        <p>This registry has no accounts yet. The first account needs no invite, and is its administrator: it can invite everyone else.</p>
        <form class="stacked" method="post" action="{JoinPageEndpoints.Path}">
          <input type="hidden" name="{ReturnUrlField}" value="{H(returnUrl)}">
          <input type="hidden" name="{CodeField}" value="">
          {ProviderButtons(providers, "Make it with")}
        </form>
        <p class="note">If you did not set this registry up, tell whoever did: it is waiting for them.</p>
        """, centered: true);

    /// <summary>The page after joining, when no app or terminal was waiting for the sign-in.</summary>
    public static IResult Joined(HttpContext context, BrowserAccount account)
    {
        var origin = $"{context.Request.Scheme}://{context.Request.Host}";
        var invites = account.IsAdministrator
            ? $"<p>You are an administrator. <a href=\"{InvitePageEndpoints.Path}\">Invite someone</a>.</p>"
            : "";
        var providers = context.RequestServices.GetRequiredService<AuthProviders>();
        var page = providers.OffersRecovery
            ? $"<p><a href=\"{AccountPageEndpoints.Path}\">Your {RecoveryPages.WaysIn(providers)} and recovery codes</a></p>"
            : "";
        return Render(context, "You have an account", $"""
            <h1>You have an account</h1>
            <p>You are signed in to this registry as <strong>{H(account.Login)}</strong>. If you came with an invite and signed in with a GitHub
            account that was here before, your invite was not used, and someone else can still join with it.</p>
            <h2>Connect the protostar CLI</h2>
            <p>On a computer with the CLI, run:</p>
            <p><code>protostar auth login --registry {H(origin)}</code></p>
            {invites}
            {page}
            """);
    }

    /// <summary>The answer to someone who signed in, has no account and was not given one.</summary>
    /// <param name="context">The request.</param>
    /// <param name="login">The GitHub account that signed in.</param>
    /// <param name="refusal">Why it got no account.</param>
    /// <param name="returnUrl">What was waiting for the sign-in, to go on with once they have an invite.</param>
    public static IResult Refused(HttpContext context, string login, JoinRefusal refusal, string? returnUrl)
    {
        Activity.Current?.Refused(refusal);
        context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(JoinPages).FullName!).SignInGivenNoAccount(refusal);

        var goOn = Uri.EscapeDataString(LoginPageEndpoints.LocalReturnUrl(returnUrl));
        if (refusal == JoinRefusal.AccountClosed)
        {
            return Render(context, ClosedAccount.Title, $"""
                <h1>{H(ClosedAccount.Title)}</h1>
                <p>The GitHub account <strong>{H(login)}</strong> signs in to an account on this registry that is closed. {H(ClosedAccount.Explanation)}</p>
                <a class="provider" href="{H($"/login?returnUrl={goOn}")}">Sign in with another account</a>
                """, StatusCodes.Status403Forbidden, centered: true);
        }

        var (title, reason) = refusal == JoinRefusal.InviteRequired
            ? ("You need an invite", "Joining this registry needs an invite.")
            : ("This invite does not work", Explain(refusal));
        return Render(context, title, $"""
            <h1>{H(title)}</h1>
            <p>The GitHub account <strong>{H(login)}</strong> has no account on this registry. {H(reason)}
            No account was made, and nothing was stored.</p>
            <a class="provider" href="{H($"{JoinPageEndpoints.Path}?returnUrl={goOn}")}">I have an invite</a>
            <a class="provider" href="{H($"/login?returnUrl={goOn}")}">Sign in with another account</a>
            <p class="note">An administrator of this registry can invite you. GitHub goes on with the account you are signed in to there:
            to use another, sign out of GitHub first.</p>
            """, StatusCodes.Status403Forbidden, centered: true);
    }

    /// <summary>A form that goes on with an invite after GitHub did not finish the sign-in, so its code is in no address.</summary>
    /// <param name="providers">The ways to sign in.</param>
    /// <param name="code">The invite's code.</param>
    /// <param name="returnUrl">Where to go on afterwards, a path on this registry.</param>
    public static string TryAgainForm(AuthProviders providers, string code, string returnUrl) => $"""
        <form class="stacked" method="post" action="{JoinPageEndpoints.Path}">
          <input type="hidden" name="{CodeField}" value="{H(code)}">
          <input type="hidden" name="{ReturnUrlField}" value="{H(returnUrl)}">
          {ProviderButtons(providers, "Try again with")}
        </form>
        """;

    private static string ProviderButtons(AuthProviders providers, string label)
    {
        var buttons = new StringBuilder();
        foreach (var provider in providers.All)
            buttons.Append($"<button type=\"submit\" class=\"provider\" name=\"{ProviderField}\" value=\"{H(provider.Hint)}\">{H(label)} {H(provider.DisplayName)}</button>");
        return buttons.ToString();
    }

    private static string Explain(JoinRefusal refusal) => refusal switch
    {
        JoinRefusal.InviteUsed => "This invite was already used. Each invite makes one account, so ask for a new one.",
        JoinRefusal.InviteRevoked => "This invite was revoked. Ask for a new one.",
        JoinRefusal.InviteExpired => "This invite has expired. Ask for a new one.",
        _ => "This is not an invite this registry made. Check that you copied all of it.",
    };
}
