using System.Security.Cryptography;
using static Protostar.Registry.Api.Identity.BrowserPage;

namespace Protostar.Registry.Api.Identity;

/// <summary>The HTML of getting back in: the page that takes a recovery code, and the page that shows a new set of codes once (ADR 0017 sections 4 and 9).</summary>
/// <remarks>
/// <para>
/// A code is only ever in a page's form and in the body of its post, never in an address the registry makes. An operator's link is
/// <c>/recover#CODE</c>: a browser does not send what follows <c>#</c>, and the pages' script puts it in the form and takes it out of the address.
/// Without JavaScript the person pastes the link or the code. It works without JavaScript.
/// </para>
/// <para>
/// The form is tied to the browser that was shown it (<see cref="FormCheck"/>), so a page of another site cannot post someone's own code into
/// a visitor's browser and sign that browser in to the wrong account.
/// </para>
/// </remarks>
public static class RecoveryPages
{
    /// <summary>The form field with the code.</summary>
    public const string CodeField = "code";

    /// <summary>The page that takes a recovery code or an operator's link.</summary>
    /// <param name="context">The request. The answer ties the form to this browser.</param>
    /// <param name="returnUrl">What was waiting for a sign-in, to go on with afterwards.</param>
    /// <param name="typed">What the person sent, or <c>null</c> on the first visit. Only whether it was empty is shown: a code is not written back into a page.</param>
    /// <param name="refusal">Why that does not work, or <c>null</c>.</param>
    public static IResult Form(HttpContext context, string returnUrl, string? typed = null, RecoveryRefusal? refusal = null)
    {
        var problem = refusal is null ? null
            : string.IsNullOrWhiteSpace(typed) ? "Type or paste one of your recovery codes first."
            : Explain(refusal.Value);
        var error = problem is null ? "" : $"<p class=\"error\" id=\"code-error\" role=\"alert\">{H(problem)}</p>";
        return Render(context, "Use a recovery code", $"""
            <h1>Use a recovery code</h1>
            <p>Lost your {H(WaysIn(Providers(context)))}? Each of the recovery codes you saved signs you in once.</p>
            <form class="stacked" method="post" action="{RecoveryEndpoints.Path}">
              <input type="hidden" name="{JoinPages.ReturnUrlField}" value="{H(returnUrl)}">
              <input type="hidden" name="{FormCheck.Field}" value="{H(FormCheck.Issue(context))}">
              <label for="code">Recovery code</label>
              <input type="text" id="code" name="{CodeField}" required autocomplete="off" autocapitalize="characters" spellcheck="false"
                aria-describedby="code-help{(problem is null ? "" : " code-error")}"{(problem is null ? "" : " aria-invalid=\"true\"")}>
              {error}
              <p class="help" id="code-help">With or without the dashes. A recovery link from the person who runs this registry fills this in, or paste it here.</p>
              <button type="submit" class="provider primary">Sign in</button>
            </form>
            <p class="note">{H(Then(Providers(context)))}</p>
            <p class="note">No codes left? The person who runs this registry can make you a recovery link. <a href="{H($"/login?returnUrl={Uri.EscapeDataString(returnUrl)}")}">Back to signing in</a></p>
            {Script}
            """, refusal is null ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest, centered: true);
    }

    /// <summary>The answer to a form that this browser was not shown, or was shown too long ago.</summary>
    public static IResult FormExpired(HttpContext context, string returnUrl) => Render(context, "Start again", $"""
        <h1>Start again</h1>
        <p>This form did not come from the page this browser was shown, or that page is more than an hour old. Nobody was signed in, and no code was used.</p>
        <a class="provider" href="{H($"{RecoveryEndpoints.Path}?returnUrl={Uri.EscapeDataString(returnUrl)}")}">Use a recovery code</a>
        """, StatusCodes.Status400BadRequest, centered: true);

    /// <summary>A new set of recovery codes, shown in this answer and never again.</summary>
    /// <param name="context">The request, whose answer is not stored (<see cref="BrowserPage"/>).</param>
    /// <param name="codes">The codes.</param>
    /// <param name="continueTo">Where to go on afterwards, a path on this registry.</param>
    /// <param name="joined">Whether the account was made just now.</param>
    public static IResult Codes(HttpContext context, IReadOnlyList<RecoverySecret> codes, string continueTo, bool joined)
    {
        var lines = string.Join("\n", codes.Select(code => H(code.Grouped)));
        return Render(context, "Save your recovery codes", $"""
            <h1>Save your recovery codes</h1>
            <p>{(joined ? "Your account is made, and you are signed in. " : "Your new codes replace the old ones, which no longer work. ")}If you lose your
            {H(WaysIn(Providers(context)))}, each of these {codes.Count} codes signs you in once, so you can {H(MakeNew(Providers(context)))}.</p>
            <p class="warn">They are shown only now. Keep them somewhere other than this device: in a password manager, or on paper.</p>
            <label for="codes">Your recovery codes</label>
            <textarea id="codes" class="codes" rows="{codes.Count}" cols="36" wrap="off" readonly spellcheck="false" autocomplete="off">{lines}</textarea>
            <button type="button" data-copies="codes" hidden>Copy the codes</button>
            <span id="codes-copied" role="status"></span>
            <p><a class="provider" href="{H(continueTo)}">I have saved them. Continue</a></p>
            {Script}
            """);
    }

    /// <summary>What a person signs in with, in words: "passkeys", "password", or both.</summary>
    public static string WaysIn(AuthProviders providers) => (providers.OffersPasskeys, providers.OffersPassword) switch
    {
        (true, true) => "passkeys or password",
        (false, true) => "password",
        _ => "passkeys",
    };

    private static string MakeNew(AuthProviders providers) => providers.OffersPasskeys ? "make a new passkey" : "get a new password";

    private static string Then(AuthProviders providers) => providers.OffersPasskeys
        ? "You then make a new passkey. Your old ones keep working until you remove them."
        : "You then get a new password, and the one you lost stops working.";

    private static AuthProviders Providers(HttpContext context) => context.RequestServices.GetRequiredService<AuthProviders>();

    private static string Explain(RecoveryRefusal refusal) => refusal switch
    {
        RecoveryRefusal.Used => "This code was used already. Each code signs in once: use another.",
        RecoveryRefusal.Expired => "This recovery link is more than 24 hours old. Ask the person who runs this registry for a new one.",
        RecoveryRefusal.AccountClosed => ClosedAccount.Explanation,
        _ => "This is not a recovery code of this registry's, or it was replaced by a newer one. Check that you copied all of it.",
    };
}

/// <summary>Ties a form to the browser that was shown it, with a random value in a cookie only this site can set and the same value in the form.</summary>
/// <remarks>
/// For forms that sign a browser in (<see cref="RecoveryPages"/>), where the antiforgery tokens, which are bound to a sign-in, do not apply. The
/// cookie is <c>__Host-</c> prefixed, <c>HttpOnly</c> and <c>SameSite=Strict</c>, so another site can neither read it nor send it with a post
/// of its own. Nothing is kept on the server, and checking it reads no database.
/// </remarks>
public static class FormCheck
{
    /// <summary>The form field with the value.</summary>
    public const string Field = "check";

    /// <summary>The cookie with the value.</summary>
    public const string CookieName = "__Host-protostar.form-check";

    // Long enough to read a code from paper; the form says to start again after it.
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(1);

    /// <summary>The value for a form on the page being made: the browser's own, kept for another hour, or a new one it is given now.</summary>
    /// <remarks>The browser's own, so that a form in another tab still works.</remarks>
    public static string Issue(HttpContext context)
    {
        var value = context.Request.Cookies[CookieName] is { Length: 32 } known && IsHex(known)
            ? known
            : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        context.Response.Cookies.Append(CookieName, value, new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", IsEssential = true, MaxAge = Lifetime,
        });
        return value;
    }

    /// <summary>Whether <paramref name="posted"/> is the value this browser was given.</summary>
    public static bool Holds(HttpContext context, string? posted) =>
        context.Request.Cookies[CookieName] is { Length: 32 } expected && posted is { Length: 32 } &&
        CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(expected), System.Text.Encoding.ASCII.GetBytes(posted));

    private static bool IsHex(string value) => value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
}
