using static Protostar.Registry.Api.Identity.BrowserPage;

namespace Protostar.Registry.Api.Identity;

/// <summary>The HTML of passkeys: the sign-in button, the pages of joining with one, and what a browser is shown when a ceremony did not finish.</summary>
/// <remarks>
/// <para>
/// A ceremony is the pages' script's, <c>Identity/Assets/pages.js</c>, which a form marks with <c>data-passkey</c>. It asks the registry for the
/// options, asks the browser for the passkey, puts the answer in the form's <c>credential</c> field and posts the form, so the end of a
/// sign-in is a form post and a redirect, as for every provider. Its buttons are hidden until the script shows them; without JavaScript a
/// <c>&lt;noscript&gt;</c> says what works instead. What goes wrong in the browser (a closed prompt, a browser without passkeys, another
/// address) the script says beside the button; what goes wrong at the registry comes back as one of these pages.
/// </para>
/// <para>Nothing typed is in an address: the invite and the name travel in forms, then in the ceremony's sealed state.</para>
/// <para>The name page (<see cref="ChooseName"/>) serves joining with a password too.</para>
/// </remarks>
public static class PasskeyPages
{
    /// <summary>The form field with the browser's answer.</summary>
    public const string CredentialField = "credential";

    /// <summary>The form field with the chosen name.</summary>
    public const string NameField = "name";

    /// <summary>The sign-in page's passkey button, in a form the script fills in and posts.</summary>
    /// <param name="site">Where the registry's passkeys belong.</param>
    /// <param name="returnUrl">Where to go on afterwards, a path on this registry.</param>
    /// <param name="others">Whether the page offers other ways to sign in, which work without JavaScript.</param>
    public static string SignInButton(PasskeySite site, string returnUrl, bool others) => $"""
        <form class="passkey" method="post" action="{PasskeyEndpoints.SignInPath}" data-passkey="get" data-options="{PasskeyEndpoints.SignInOptionsPath}" data-origin="{H(site.Origin)}">
          <input type="hidden" name="{JoinPages.ReturnUrlField}" value="{H(returnUrl)}">
          <input type="hidden" name="{CredentialField}" value="">
          <button type="submit" class="provider" hidden>Continue with a passkey</button>
          <p class="error" role="alert" data-problem></p>
        </form>
        <noscript><p class="note">Signing in with a passkey needs JavaScript, which this browser does not run. {(others
            ? "Choose another way on this page, or turn JavaScript on."
            : "Turn it on, or open this page in another browser.")}</p></noscript>
        {Script}
        """;

    /// <summary>The second page of joining with a passkey: the invite works, so choose a name.</summary>
    /// <param name="context">The request.</param>
    /// <param name="code">The invite's code, or empty for the registry's first account, which needs none.</param>
    /// <param name="returnUrl">Where to go on afterwards, a path on this registry.</param>
    /// <param name="typed">What the person typed before, to correct; <c>null</c> the first time.</param>
    /// <param name="problem">What is wrong with it, or <c>null</c>.</param>
    /// <param name="action">Where the form goes: the passkey's next page, or <see cref="PasswordEndpoints.JoinPath"/>, which makes the account and its password.</param>
    public static IResult ChooseName(
        HttpContext context, string code, string returnUrl, string? typed = null, string? problem = null, string action = PasskeyEndpoints.NamePath)
    {
        var password = action == PasswordEndpoints.JoinPath;
        var error = problem is null ? "" : $"<p class=\"error\" id=\"name-error\" role=\"alert\">{H(problem)}</p>";
        return Render(context, "Choose your name", $"""
            <h1>Choose your name</h1>
            <p>{(code.Length == 0 ? "Yours is this registry's first account, and its administrator's." : "Your invite works.")} Choose the name this registry knows you by. Administrators see it, and the protostar CLI shows it.</p>
            <form class="stacked" method="post" action="{H(action)}">
              <input type="hidden" name="{JoinPages.CodeField}" value="{H(code)}">
              <input type="hidden" name="{JoinPages.ReturnUrlField}" value="{H(returnUrl)}">
              <label for="name">Name</label>
              <input type="text" id="name" name="{NameField}" value="{H(typed)}" required maxlength="{AccountName.MaxLength}" autocomplete="username"
                autocapitalize="none" spellcheck="false" aria-describedby="name-help{(problem is null ? "" : " name-error")}"{(problem is null ? "" : " aria-invalid=\"true\"")}>
              {error}
              <p class="help" id="name-help">{H(AccountName.Rules)} It cannot be changed later.</p>
              {(password ? "<p class=\"help\">This registry then makes your password and shows it to you once, for your password manager.</p>" : "")}
              <button type="submit" class="provider">{(password ? "Make my account" : "Continue")}</button>
            </form>
            <p class="note">This makes a new account. Already have one here? <a href="{H($"/login?returnUrl={Uri.EscapeDataString(returnUrl)}")}">Sign in</a> instead.</p>
            """, problem is null ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest, centered: true);
    }

    /// <summary>The last page of joining with a passkey: one button, because a browser wants a click before it makes one.</summary>
    /// <param name="context">The request.</param>
    /// <param name="providers">The ways in, to offer GitHub to a browser without JavaScript.</param>
    /// <param name="site">Where the registry's passkeys belong.</param>
    /// <param name="code">The invite's code.</param>
    /// <param name="name">The name chosen.</param>
    /// <param name="returnUrl">Where to go on afterwards, a path on this registry.</param>
    /// <param name="problem">Why the last try made no account, or <c>null</c>.</param>
    public static IResult Create(
        HttpContext context, AuthProviders providers, PasskeySite site, string code, string name, string returnUrl, string? problem = null)
    {
        var gitHub = providers.ByHint(SignInSettings.GitHub) is null ? "" : $"""
             You can join with GitHub instead:</p>
            <form class="stacked" method="post" action="{JoinPageEndpoints.Path}">
              <input type="hidden" name="{JoinPages.CodeField}" value="{H(code)}">
              <input type="hidden" name="{JoinPages.ReturnUrlField}" value="{H(returnUrl)}">
              <button type="submit" class="provider" name="{JoinPages.ProviderField}" value="{SignInSettings.GitHub}">Join with GitHub</button>
            </form><p class="note">
            """;
        return Render(context, "Make your passkey", $"""
            <h1>Make your passkey</h1>
            <p>You are joining as <strong>{H(name)}</strong>. Your device or password manager makes a passkey for <strong>{H(site.RpId)}</strong>
            and asks for your fingerprint, face, PIN or screen lock. That is how you sign in here from now on.</p>
            <form class="stacked" method="post" action="{PasskeyEndpoints.JoinPath}" data-passkey="create" data-options="{PasskeyEndpoints.JoinOptionsPath}" data-origin="{H(site.Origin)}">
              <input type="hidden" name="{JoinPages.CodeField}" value="{H(code)}">
              <input type="hidden" name="{NameField}" value="{H(name)}">
              <input type="hidden" name="{JoinPages.ReturnUrlField}" value="{H(returnUrl)}">
              <input type="hidden" name="{CredentialField}" value="">
              <p class="error" role="alert" data-problem>{H(problem)}</p>
              <button type="submit" class="provider primary" hidden>Make a passkey</button>
            </form>
            <noscript><p class="note">Making a passkey needs JavaScript, which this browser does not run. Turn it on, or open your invite in another
            browser.{gitHub}</p></noscript>
            {Script}
            """, problem is null ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest, centered: true);
    }

    /// <summary>What a browser is shown when a passkey sign-in signed nobody in.</summary>
    /// <param name="context">The request.</param>
    /// <param name="refusal">Why.</param>
    /// <param name="returnUrl">What was waiting for the sign-in, to go on with.</param>
    /// <param name="inviteOnly">Whether a new account needs an invite, so the page offers one.</param>
    public static IResult SignInRefused(HttpContext context, PasskeyRefusal refusal, string returnUrl, bool inviteOnly)
    {
        var (title, explanation) = refusal switch
        {
            PasskeyRefusal.Unknown => ("This registry does not know that passkey",
                "The passkey you chose is not one of this registry's. It may be for another registry, or for an account that is gone. " +
                "Try again and choose another passkey, or sign in another way."),
            PasskeyRefusal.AccountClosed => (ClosedAccount.Title, ClosedAccount.Explanation),
            PasskeyRefusal.NotVerified => ("That passkey could not be checked",
                "The registry could not verify what your passkey signed, so you were not signed in. Try again. If it keeps happening, " +
                "sign in another way and tell the person who runs this registry: its log has the reason."),
            _ => ("Start the sign-in again",
                "This sign-in took more than five minutes, was finished already, or was started in another browser or tab. Nobody was signed in."),
        };
        var goOn = Uri.EscapeDataString(returnUrl);
        var join = inviteOnly ? $"<p class=\"note\">New here? <a href=\"{H($"{JoinPageEndpoints.Path}?returnUrl={goOn}")}\">Join with an invite</a>.</p>" : "";
        return Render(context, title, $"""
            <h1>{H(title)}</h1>
            <p>{H(explanation)}</p>
            <a class="provider" href="{H($"/login?returnUrl={goOn}")}">Try again</a>
            {join}
            <p class="note">Trying again goes on with what you were signing in to. If an app or a terminal has stopped waiting, start again there.</p>
            """, refusal is PasskeyRefusal.Unknown or PasskeyRefusal.AccountClosed ? StatusCodes.Status403Forbidden : StatusCodes.Status400BadRequest, centered: true);
    }

    /// <summary>What a browser is shown when the state of its join ceremony did not open: there is no invite to go on with.</summary>
    public static IResult JoinOver(HttpContext context, string returnUrl) => Render(context, "Start joining again", $"""
        <h1>Start joining again</h1>
        <p>Making your passkey took more than five minutes, was finished already, or was started in another browser or tab. No account was made,
        and your invite was not used.</p>
        <a class="provider" href="{H($"{JoinPageEndpoints.Path}?returnUrl={Uri.EscapeDataString(returnUrl)}")}">Open the join page</a>
        <p class="note">Paste your invite link there, or open the link again. If your device saved a passkey for this registry just now, it does
        not work: delete it in your device's or password manager's list of passkeys.</p>
        """, StatusCodes.Status400BadRequest, centered: true);

    /// <summary>Why a passkey made no account, for the page that tries again, or <c>null</c> when the invite does not work, which the join page says.</summary>
    public static string? Explain(PasskeyJoin refused) => refused switch
    {
        { Refusal: PasskeyRefusal.NotVerified } => "The registry could not verify the passkey your device made, so no account was made. Try again. " +
            "If your device saved a passkey for this registry just now, it does not work: delete it in your device's or password manager's list of passkeys.",
        { JoinRefusal: JoinRefusal.PasskeyKnown } => "That passkey already signs in to an account here, so no new account was made. Sign in with it " +
            "instead, or make another: choose another device or password manager when your browser asks.",
        _ => null,
    };
}
