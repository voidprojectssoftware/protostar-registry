using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using static Protostar.Registry.Api.Identity.BrowserPage;

namespace Protostar.Registry.Api.Identity;

/// <summary>The HTML of the account page: the account's passkeys or password, its recovery codes, and what to do after signing in with a recovery code.</summary>
/// <remarks>
/// Every form posts with an antiforgery token bound to the sign-in (<see cref="BrowserSession"/>), as the invites' do, and every change needs a
/// recent sign-in (<see cref="RecentSignIn"/>). Adding a passkey is the pages' script's (<c>data-passkey="create"</c>); without JavaScript a
/// <c>&lt;noscript&gt;</c> says so, and everything else works.
/// </remarks>
public static class AccountPages
{
    /// <summary>The form field with a passkey's name.</summary>
    public const string NameField = "name";

    /// <summary>The page.</summary>
    /// <param name="context">The request.</param>
    /// <param name="antiforgery">Makes the forms' token.</param>
    /// <param name="site">Where the registry's passkeys belong; <c>null</c> when it offers none, and the page then has nothing about passkeys.</param>
    /// <param name="account">What to show.</param>
    /// <param name="returnUrl">What was waiting for a sign-in, to go on with; <c>null</c> for nothing.</param>
    /// <param name="notice">What just happened, or <c>null</c>.</param>
    /// <param name="problem">Why the last change was not made, or <c>null</c>.</param>
    /// <param name="status">The status to answer with.</param>
    public static IResult Show(
        HttpContext context, IAntiforgery antiforgery, PasskeySite? site, AccountView account, string? returnUrl, string? notice = null, string? problem = null,
        int status = StatusCodes.Status200OK)
    {
        var tokens = antiforgery.GetAndStoreTokens(context);
        var token = $"<input type=\"hidden\" name=\"{H(tokens.FormFieldName)}\" value=\"{H(tokens.RequestToken)}\">";
        var back = returnUrl is null ? "" : $"<input type=\"hidden\" name=\"{JoinPages.ReturnUrlField}\" value=\"{H(returnUrl)}\">";
        var hidden = token + back;
        var signInAgain = H($"/login?returnUrl={Uri.EscapeDataString(Self(returnUrl))}");

        var passkeys = new StringBuilder();
        foreach (var passkey in account.Passkeys)
        {
            var name = NameOf(passkey);
            var remove = passkey.IsLastWayIn
                ? "<p class=\"muted\">This is your only way in, so it cannot be removed. Add another first.</p>"
                : $"""
                  <form method="post" action="{AccountPageEndpoints.Path}/passkeys/{passkey.Id}/remove">
                    {hidden}
                    <button type="submit" aria-label="Remove the passkey {H(name)}">Remove</button>
                  </form>
                  """;
            passkeys.Append($"""
                <li class="client">
                  <strong>{H(name)}</strong><br>
                  <span class="muted">Made {When(passkey.CreatedAt)}. Last used {When(passkey.LastUsedAt)}.</span>
                  <form method="post" action="{AccountPageEndpoints.Path}/passkeys/{passkey.Id}/rename">
                    {hidden}
                    <label for="name-{passkey.Id}" class="visually-hidden">New name for {H(name)}</label>
                    <input type="text" id="name-{passkey.Id}" name="{NameField}" value="{H(passkey.Name)}" maxlength="{PasskeyName.MaxLength}" required
                      autocomplete="off" placeholder="A name, such as the device it is on">
                    <button type="submit" aria-label="Rename the passkey {H(name)}">Rename</button>
                  </form>
                  {remove}
                </li>
                """);
        }

        var others = account.Passkeys.Count(p => !p.KeptByRemoveOthers);
        var kept = account.Passkeys.Count - others;
        var removeOthers = others == 0 || (kept == 0 && account.GitHubLogin is null && account.PasswordMadeAt is null) ? "" : $"""
            <h3>Lost a device?</h3>
            <p>Remove every passkey but {(kept == 1 ? "the one you signed in with or added since" : $"the {kept} you signed in with or added since")}: {others} of them.</p>
            <form method="post" action="{AccountPageEndpoints.Path}/passkeys/remove-others">
              {hidden}
              <button type="submit">Remove every other passkey</button>
            </form>
            """;

        var add = site is null ? "" : account.CanAddPasskey ? $"""
            <form class="stacked" method="post" action="{AccountPageEndpoints.Path}/passkeys" data-passkey="create" data-adding
              data-options="{AccountPageEndpoints.Path}/passkeys/options" data-origin="{H(site.Origin)}">
              {hidden}
              <input type="hidden" name="{PasskeyPages.CredentialField}" value="">
              <label for="new-name">Name of the new passkey (you can leave it empty)</label>
              <input type="text" id="new-name" name="{NameField}" maxlength="{PasskeyName.MaxLength}" autocomplete="off" placeholder="Such as the device it is on">
              <p class="error" role="alert" data-problem></p>
              <button type="submit" class="provider primary" hidden>Add a passkey</button>
            </form>
            <noscript><p class="note">Adding a passkey needs JavaScript, which this browser does not run. Turn it on, or open this page in another browser.</p></noscript>
            """
            : $"<p class=\"muted\">An account can have {AccountWaysIn.MaxPasskeys} passkeys. Remove one to add another.</p>";

        var password = !context.RequestServices.GetRequiredService<AuthProviders>().OffersPassword ? "" : $"""
            <h2>Password</h2>
            <p>{(account.PasswordMadeAt is { } passwordMade
                ? $"Your password was made {When(passwordMade)}. This registry made it; nobody chooses one."
                : "This account has no password.")}</p>
            <form method="post" action="{AccountPageEndpoints.Path}/password">
              {hidden}
              <button type="submit">{(account.PasswordMadeAt is null ? "Make a password" : "Make a new password")}</button>
            </form>
            <p class="muted">You are shown the new password once. {(account.PasswordMadeAt is null ? "" : "The password you have now stops working.")}</p>
            """;

        var codes = account.Passkeys.Count == 0 && account.RecoveryCodesMadeAt is null && account.PasswordMadeAt is null
            ? $"<p>This account signs in with GitHub{(account.GitHubLogin is { } gitHub ? $" (<strong>{H(gitHub)}</strong>)" : "")}. If you lose that, " +
              "GitHub's own account recovery gets you back in, or the person who runs this registry can make you a recovery link.</p>"
            : $"""
              <p>{(account.RecoveryCodesMadeAt is { } made
                  ? $"{account.RecoveryCodesLeft} of your {RecoveryCode.SetSize} codes are not used yet. They were made {When(made)}."
                  : "You have no recovery codes.")}
              Each signs you in once if you lose your {H(RecoveryPages.WaysIn(context.RequestServices.GetRequiredService<AuthProviders>()))}.</p>
              <form method="post" action="{AccountPageEndpoints.Path}/recovery-codes">
                {hidden}
                <button type="submit">Make new recovery codes</button>
              </form>
              <p class="muted">You are shown the new codes once. The codes you have now stop working.</p>
              """;

        var recent = account.SignedInRecently ? "" : $"""
            <p class="warn" role="status">You signed in more than {RecentSignIn.Window.TotalMinutes:0} minutes ago. To change how you sign in or your recovery codes,
            <a href="{signInAgain}">sign in again</a> first.</p>
            """;

        return Render(context, "Your account", $"""
            <h1>Your account</h1>
            <p>You are signed in as <strong>{H(account.Login)}</strong>.</p>
            {(notice is null ? "" : $"<p class=\"notice\" role=\"status\">{H(notice)}</p>")}
            {(problem is null ? "" : $"<p class=\"warn\" role=\"alert\">{H(problem)}</p>")}
            {recent}
            {(returnUrl is null ? "" : $"<p><a class=\"provider\" href=\"{H(returnUrl)}\">Continue to what you were signing in to</a></p>")}
            {(site is null && account.Passkeys.Count == 0 ? "" : $"""
                <h2>Passkeys</h2>
                {(account.Passkeys.Count == 0 ? "<p>This account has no passkey.</p>" : $"<ul class=\"clients\">{passkeys}</ul>")}
                """)}
            {add}
            {removeOthers}
            {password}
            <h2>Recovery codes</h2>
            {codes}
            {Script}
            """, status);
    }

    /// <summary>What a browser that signed in with a recovery code is told on the page, above everything else.</summary>
    public const string Recovered =
        "You signed in with a recovery code, which is now used up. Make a new passkey below. Your old passkeys still work: if you lost a device, remove its passkey.";

    /// <summary>What a browser that signed in with a recovery code is told, on a registry that offers a password and no passkeys.</summary>
    public const string RecoveredWithPassword =
        "You signed in with a recovery code, which is now used up. Make a new password below: the one you lost stops working.";

    /// <summary>What the page says about a change that was made, by the name the address gives it; <c>null</c> for a name it does not know.</summary>
    /// <param name="done">The name.</param>
    /// <param name="passkeys">Whether the registry offers passkeys, which decides what someone who used a recovery code is asked for.</param>
    public static string? Notice(string? done, bool passkeys = true) => done switch
    {
        "recovered" => passkeys ? Recovered : RecoveredWithPassword,
        "added" => "Your new passkey is added.",
        "renamed" => "Renamed.",
        "removed" => "Removed. That passkey no longer signs in to your account.",
        "removed-others" => "Removed. Only the passkeys you kept sign in to your account now.",
        _ => null,
    };

    /// <summary>Why a change was not made.</summary>
    public static string Explain(WaysInRefusal refusal) => refusal switch
    {
        WaysInRefusal.NotRecent => $"Nothing was changed. You signed in more than {RecentSignIn.Window.TotalMinutes:0} minutes ago: sign in again first.",
        WaysInRefusal.LastWayIn => "Nothing was removed: it would leave your account with no way in. Add another passkey first.",
        WaysInRefusal.TooManyPasskeys => $"Nothing was added: an account can have {AccountWaysIn.MaxPasskeys} passkeys. Remove one first.",
        WaysInRefusal.NothingToRemove => "Nothing was removed: every passkey is one you signed in with or added since.",
        WaysInRefusal.NameInvalid => PasskeyName.Rule,
        WaysInRefusal.NotOffered => "Nothing was changed: this registry does not offer that way to sign in.",
        WaysInRefusal.Changed => "Nothing was changed: your passkeys or codes changed in another tab or browser just now. Look at them again below.",
        WaysInRefusal.CeremonyOver => "No passkey was added: making it took more than five minutes, or was started in another tab or browser. Try again.",
        WaysInRefusal.NotVerified => "No passkey was added: the registry could not verify the passkey your device made. If your device saved one just now, delete it there.",
        WaysInRefusal.PasskeyKnown => "No passkey was added: that passkey is one this registry has already.",
        _ => "That passkey is not one of your account's.",
    };

    /// <summary>The answer to a form that did not come from this browser's current sign-in.</summary>
    public static IResult Expired(HttpContext context) => Render(context, "Start again", $"""
        <h1>Start again</h1>
        <p>This form did not come from your current sign-in to the registry, or it has expired. Nothing was changed.</p>
        <p><a href="{AccountPageEndpoints.Path}">Open your account again</a></p>
        """, StatusCodes.Status400BadRequest);

    /// <summary>The address of the page, with what was waiting for a sign-in.</summary>
    public static string Self(string? returnUrl, string? done = null)
    {
        var query = new List<string>();
        if (done is not null)
            query.Add($"done={Uri.EscapeDataString(done)}");
        if (returnUrl is not null)
            query.Add($"returnUrl={Uri.EscapeDataString(returnUrl)}");
        return query.Count == 0 ? AccountPageEndpoints.Path : $"{AccountPageEndpoints.Path}?{string.Join('&', query)}";
    }

    private static string NameOf(PasskeyView passkey) => passkey.Name ?? $"Passkey made {passkey.CreatedAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";

    private static string When(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
