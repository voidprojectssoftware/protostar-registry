using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Protostar.Registry.Api.Identity;

/// <summary>Ties the registry's own browser forms (the consent page, the consent list) to one sign-in of one browser.</summary>
/// <remarks>
/// <para>
/// Every cookie sign-in gets a random session id claim, and the registry account it is for (<see cref="BrowserSignIn"/>). ASP.NET Core's antiforgery token already names the signed-in user;
/// <see cref="AntiforgeryData"/> adds this id to it, so a token from one sign-in is refused after signing out and in again, and a
/// token copied from another browser of the same user is refused too. A form that approves a client or revokes one is accepted
/// only with such a token, as a <c>POST</c>.
/// </para>
/// <para>
/// A cookie made before this change has no session id. It is not good enough to approve or revoke with: the forms ask such a
/// browser to sign in again.
/// </para>
/// </remarks>
public static class BrowserSession
{
    /// <summary>The claim the session id travels in, inside the sign-in cookie only.</summary>
    public const string Claim = "registry_session";

    /// <summary>The claim with when the browser signed in, in Unix milliseconds, inside the sign-in cookie only.</summary>
    /// <remarks>
    /// Set as the sign-in completes and kept as the cookie is renewed, unlike the cookie's issued time. It says whether the sign-in is recent
    /// (<see cref="RecentSignIn"/>) and whether the operator ended it (<see cref="User.SessionsEndedAt"/>).
    /// </remarks>
    public const string SignedInAtClaim = "registry_signed_in_at";

    /// <summary>The claim with the id of the passkey a browser signed in with, inside the sign-in cookie only.</summary>
    /// <remarks>So the account page can keep that passkey when it removes every other.</remarks>
    public const string PasskeyClaim = "registry_passkey";

    /// <summary>Adds a new session id to every cookie sign-in, and the registry account when the provider did not name it.</summary>
    /// <remarks>
    /// So every provider that signs in with a GitHub identity gets its account here, once, as the sign-in completes, and the cookie
    /// names it. A cookie that is only renewed does not come through here: one from an earlier release stays as it is.
    /// Someone who may not join gets no cookie: <see cref="JoinRefusedException"/>, which <see cref="JoinRefusals"/> answers with a page.
    /// The invite they brought is in the sign-in's properties (<see cref="JoinRefusals.InviteItem"/>), and is taken out here, because
    /// what is left in them is kept in the cookie.
    /// </remarks>
    public static void Configure(CookieAuthenticationOptions options)
    {
        // The cookie opened, so the registry sealed it: the request may look up the account it names (ADR 0017 section 8).
        options.Events.OnValidatePrincipal = context =>
        {
            Infrastructure.RequestProof.Establish(context.HttpContext);
            return Task.CompletedTask;
        };

        options.Events.OnSigningIn = async context =>
        {
            context.Properties.Items.Remove(JoinRefusals.InviteItem, out var invite);
            context.Properties.Items.Remove(JoinRefusals.ReturnUrlItem, out var returnUrl);
            if (context.Principal?.Identity is ClaimsIdentity identity)
            {
                foreach (var old in identity.FindAll(Claim).Concat(identity.FindAll(SignedInAtClaim)).ToList())
                    identity.RemoveClaim(old);
                identity.AddClaim(new Claim(Claim, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))));
                var now = (context.HttpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow();
                identity.AddClaim(new Claim(SignedInAtClaim, now.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture)));

                var signIn = BrowserSignIn.From(context.Principal);
                if (signIn.AccountId is null)
                {
                    var profile = signIn.GitHub ?? throw new InvalidOperationException("GitHub did not return a user id.");
                    var account = await context.HttpContext.RequestServices.GetRequiredService<AccountService>()
                        .SignInWithGitHubAsync(profile, invite, context.HttpContext.RequestAborted);
                    if (account.User is null)
                        throw new JoinRefusedException(profile.Login, account.Refusal!.Value, returnUrl);
                    identity.AddClaim(new Claim(BrowserSignIn.AccountClaim, account.User.Id.ToString()));
                }
            }
        };
    }

    /// <summary>Signs the browser in to <paramref name="account"/>, after a way in that names the account itself: a passkey, a password or a recovery code.</summary>
    /// <remarks>
    /// The cookie names the account and its name, and has no <see cref="ClaimTypes.NameIdentifier"/>, which the release before reads as a
    /// GitHub id (<see cref="BrowserSignIn"/>): an instance of that release, still serving during a deploy, fails that request and makes no
    /// account from it.
    /// <see cref="Configure"/> adds the session id and the time.
    /// </remarks>
    /// <param name="context">The request.</param>
    /// <param name="account">The account.</param>
    /// <param name="passkeyId">The passkey it signed in with, or <c>null</c> for a password or a recovery code.</param>
    public static Task SignInAsync(HttpContext context, User account, Guid? passkeyId)
    {
        List<Claim> claims = [new(BrowserSignIn.AccountClaim, account.Id.ToString()), new(ClaimTypes.Name, account.Login)];
        if (passkeyId is { } passkey)
            claims.Add(new Claim(PasskeyClaim, passkey.ToString()));
        return context.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(new ClaimsIdentity(claims, PasskeySignInHandler.SchemeName)));
    }

    /// <summary>The session id of the browser's sign-in, or <c>null</c> when it is not signed in or signed in before session ids.</summary>
    public static string? Of(ClaimsPrincipal user) =>
        user.Identity?.AuthenticationType is not null && user.FindFirst(Claim)?.Value is { Length: > 0 } id ? id : null;

    /// <summary>Puts the session id into every antiforgery token and refuses a token made in another session.</summary>
    public sealed class AntiforgeryData : IAntiforgeryAdditionalDataProvider
    {
        public string GetAdditionalData(HttpContext context) => Of(context.User) ?? "";

        public bool ValidateAdditionalData(HttpContext context, string additionalData) =>
            Of(context.User) is { } session && CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(session), System.Text.Encoding.UTF8.GetBytes(additionalData));
    }
}
