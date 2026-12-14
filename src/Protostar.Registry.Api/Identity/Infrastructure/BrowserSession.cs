using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Protostar.Registry.Api.Identity;

/// <summary>Ties the registry's own browser forms (the consent page, the consent list) to one sign-in of one browser.</summary>
/// <remarks>
/// <para>
/// Every cookie sign-in gets a random session id claim. ASP.NET Core's antiforgery token already names the signed-in user;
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

    /// <summary>Adds a new session id to every cookie sign-in.</summary>
    public static void Configure(CookieAuthenticationOptions options)
    {
        options.Events.OnSigningIn = context =>
        {
            if (context.Principal?.Identity is ClaimsIdentity identity)
            {
                foreach (var old in identity.FindAll(Claim).ToList())
                    identity.RemoveClaim(old);
                identity.AddClaim(new Claim(Claim, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))));
            }

            return Task.CompletedTask;
        };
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
