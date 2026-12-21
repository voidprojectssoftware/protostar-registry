using System.Security.Claims;

namespace Protostar.Registry.Api.Identity;

/// <summary>Whose sign-in a browser's cookie carries.</summary>
/// <remarks>
/// <para>
/// The cookie names the account by the registry's own id (<see cref="AccountClaim"/>, ADR 0017 section 5). A cookie from a
/// release before that names only a GitHub account, and still counts.
/// </para>
/// <para>
/// A GitHub sign-in's cookie keeps its GitHub claims beside the account id, and <see cref="ClaimTypes.NameIdentifier"/> stays the
/// GitHub id. Never put the account id there: the release before this one reads that claim as a GitHub id, so an instance of it,
/// still serving during a deploy or put back after one, would make a second account for the same person. The antiforgery tokens
/// of the registry's forms name the user by that claim too.
/// </para>
/// <para>
/// A cookie is trusted only through <see cref="AccountService"/>, which refuses one from before the account's sessions were ended
/// (<see cref="User.SessionsEndedAt"/>) in the same query that finds the account. Nothing else turns a cookie into an account.
/// </para>
/// </remarks>
/// <param name="AccountId">The registry account, or <c>null</c> in a cookie from before.</param>
/// <param name="GitHub">The GitHub account that signed in, or <c>null</c> when another way in was used.</param>
/// <param name="SignedInAt">When the browser signed in, or <c>null</c> in a cookie from before cookies said so.</param>
/// <param name="PasskeyId">The passkey it signed in with, or <c>null</c> when it was another way in.</param>
public sealed record BrowserSignIn(Guid? AccountId, GitHubProfile? GitHub, DateTimeOffset? SignedInAt = null, Guid? PasskeyId = null)
{
    /// <summary>The claim the registry's own user id travels in, inside the sign-in cookie only.</summary>
    /// <remarks>A sign-in that knows the account (one that is not GitHub's) sets it itself; <see cref="BrowserSession"/> sets it for the rest.</remarks>
    public const string AccountClaim = "registry_account";

    /// <summary>Reads the sign-in from the cookie's principal, or from the one a provider is about to put in it.</summary>
    public static BrowserSignIn From(ClaimsPrincipal browser)
    {
        Guid? accountId = Guid.TryParse(browser.FindFirstValue(AccountClaim), out var id) ? id : null;
        var gitHub = browser.FindFirstValue(ClaimTypes.NameIdentifier) is { Length: > 0 } gitHubId
            ? new GitHubProfile(
                gitHubId,
                browser.FindFirstValue(ClaimTypes.Name) ?? gitHubId,
                browser.FindFirstValue("urn:github:name"),
                browser.FindFirstValue("urn:github:avatar"))
            : null;
        DateTimeOffset? signedInAt = long.TryParse(browser.FindFirstValue(BrowserSession.SignedInAtClaim), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var milliseconds) ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : null;
        Guid? passkeyId = Guid.TryParse(browser.FindFirstValue(BrowserSession.PasskeyClaim), out var passkey) ? passkey : null;
        return new BrowserSignIn(accountId, gitHub, signedInAt, passkeyId);
    }
}
