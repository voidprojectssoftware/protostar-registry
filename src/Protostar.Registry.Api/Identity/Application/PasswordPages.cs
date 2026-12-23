using static Protostar.Registry.Api.Identity.BrowserPage;

namespace Protostar.Registry.Api.Identity;

/// <summary>The HTML of the password the registry makes: the sign-in form, and the page that shows a new password once (ADR 0017 sections 2 and 9).</summary>
/// <remarks>
/// <para>
/// Plain forms, so they work without JavaScript. The sign-in form has a password field and no user name: the password alone names the account,
/// so there is no name to try. It is tied to the browser that was shown it (<see cref="FormCheck"/>), because it signs that browser in.
/// </para>
/// <para>
/// For password managers: the sign-in field says <c>autocomplete="current-password"</c>, which is what they fill. The page that shows a new
/// password holds it in a sign-in form with <c>autocomplete="new-password"</c> beside a hidden field with the account's name and
/// <c>autocomplete="username"</c>, the form Chromium's and other managers' documentation asks for when no user name is typed, so that submitting
/// it offers to save the password under the account's name. Posting that form signs in with the new password, as signing in does later.
/// </para>
/// <para>A password is only ever in a page's form and in the body of a post, never in an address.</para>
/// </remarks>
public static class PasswordPages
{
    /// <summary>The form field with the password.</summary>
    public const string PasswordField = "password";

    /// <summary>The hidden form field with the account's name, for password managers only. The registry does not read it.</summary>
    public const string UsernameField = "username";

    /// <summary>The sign-in page's password form.</summary>
    /// <param name="context">The request. The answer ties the form to this browser.</param>
    /// <param name="returnUrl">Where to go on afterwards, a path on this registry.</param>
    /// <param name="problem">Why the last password did not sign in, or <c>null</c>.</param>
    public static string SignInForm(HttpContext context, string returnUrl, string? problem = null) => $"""
        <form class="stacked" method="post" action="{PasswordEndpoints.SignInPath}">
          <input type="hidden" name="{JoinPages.ReturnUrlField}" value="{H(returnUrl)}">
          <input type="hidden" name="{FormCheck.Field}" value="{H(FormCheck.Issue(context))}">
          <label for="password">Password</label>
          <input type="password" id="password" name="{PasswordField}" required autocomplete="current-password" autocapitalize="characters" spellcheck="false"
            aria-describedby="password-help{(problem is null ? "" : " password-error")}"{(problem is null ? "" : " aria-invalid=\"true\"")}>
          {(problem is null ? "" : $"<p class=\"error\" id=\"password-error\" role=\"alert\">{H(problem)}</p>")}
          <p class="help" id="password-help">The password this registry made for you when you joined. Your password manager fills it in. Typed, it works with or without the dashes.</p>
          <button type="submit" class="provider primary">Sign in</button>
        </form>
        """;

    /// <summary>What the sign-in page says about a password that signed nobody in.</summary>
    public static string Explain(PasswordRefusal refusal, string? typed) => string.IsNullOrWhiteSpace(typed)
        ? "Type or paste your password first."
        : refusal == PasswordRefusal.AccountClosed ? ClosedAccount.Explanation
        : "That is not a password of this registry's, or it was replaced by a newer one. Check that you copied all of it.";

    /// <summary>A new password, shown in this answer and never again, in a form that signs in with it.</summary>
    /// <param name="context">The request, whose answer is not stored (<see cref="BrowserPage"/>). The answer ties the form to this browser.</param>
    /// <param name="login">The name of the account, for the password manager to save the password under.</param>
    /// <param name="password">The password.</param>
    /// <param name="codes">The recovery codes of an account made just now, to show beside it; <c>null</c> for a password that replaced another.</param>
    /// <param name="returnUrl">Where to go on after signing in, a path on this registry.</param>
    public static IResult Shown(HttpContext context, string login, GeneratedPassword password, IReadOnlyList<RecoverySecret>? codes, string returnUrl)
    {
        var joined = codes is not null;
        var codesPart = codes is null ? "" : $"""
            <h2>Your recovery codes</h2>
            <p>If you lose your password, each of these {codes.Count} codes signs you in once, so you can get a new one. Keep them somewhere other than this
            device: in your password manager's notes, or on paper.</p>
            <label for="codes">Your recovery codes</label>
            <textarea id="codes" class="codes" rows="{codes.Count}" cols="36" wrap="off" readonly spellcheck="false" autocomplete="off">{string.Join("\n", codes.Select(code => H(code.Grouped)))}</textarea>
            <button type="button" data-copies="codes" hidden>Copy the codes</button>
            <span id="codes-copied" role="status"></span>
            """;
        return Render(context, "Save your password", $"""
            <h1>Save your password</h1>
            <p>{(joined
                ? $"Your account <strong>{H(login)}</strong> is made. This registry made its password, which nobody chooses and nobody can guess."
                : $"This is the new password of <strong>{H(login)}</strong>. The one you had no longer signs in.")}</p>
            <p class="warn">It is shown only now. Save it in your password manager. Signing in with the form below lets most password managers save it for you.</p>
            <label for="password-shown">Your password</label>
            <input type="text" id="password-shown" class="secret" value="{H(password.Grouped)}" readonly spellcheck="false" autocomplete="off">
            <button type="button" data-copies="password-shown" hidden>Copy the password</button>
            <span id="password-shown-copied" role="status"></span>
            {codesPart}
            <h2>Sign in with it</h2>
            <form class="stacked" method="post" action="{PasswordEndpoints.SignInPath}">
              <input type="hidden" name="{JoinPages.ReturnUrlField}" value="{H(returnUrl)}">
              <input type="hidden" name="{FormCheck.Field}" value="{H(FormCheck.Issue(context))}">
              <input type="text" name="{UsernameField}" value="{H(login)}" autocomplete="username" hidden>
              <label for="password">Password, as your password manager saves it</label>
              <input type="password" id="password" name="{PasswordField}" value="{H(password.Grouped)}" required autocomplete="new-password" spellcheck="false">
              <button type="submit" class="provider primary">I have saved {(joined ? "them" : "it")}. Sign in</button>
            </form>
            {Script}
            """);
    }
}
