using System.ComponentModel;
using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>The page in the browser that lists the clients a user approved and revokes one, with no CLI and no token (#135).</summary>
/// <remarks>
/// It works from the registry's sign-in cookie, as the consent page does, so it sits with the sign-in plumbing rather than the
/// API: a user who approved claude.ai in a browser can take the approval back in the same browser. Revoking is a <c>POST</c>
/// with an antiforgery token bound to the sign-in (<see cref="BrowserSession"/>).
/// </remarks>
public static class ConsentPageEndpoints
{
    public const string Path = "/client-consents";

    public static void MapConsentPageEndpoints(this WebApplication app)
    {
        var page = app.MapGroup(Path).WithTags(ApiTags.SignIn);

        page.MapGet("", ShowAsync)
            .WithName("ShowClientConsents")
            .WithSummary("Show the clients I approved, in the browser")
            .WithDescription("An HTML page listing the clients approved on the consent page, each with a Revoke button. A browser " +
                "that is not signed in is sent to sign in first.")
            .Produces<string>(StatusCodes.Status200OK, "text/html");

        page.MapPost("/{id}/revoke", RevokeAsync)
            .DisableAntiforgery()
            .WithName("RevokeClientConsentFromPage")
            .WithSummary("Revoke a client I approved, from the page")
            .WithDescription("The page's Revoke button. Needs the page's antiforgery token and the same sign-in; then back to the page.")
            .ProducesRedirect("Back to the page.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/html");
    }

    private static async Task<IResult> ShowAsync(
        HttpContext context, AuthProviders providers, ClientConsentService service, IAntiforgery antiforgery, bool? revoked, CancellationToken cancellationToken)
    {
        var browser = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (!browser.Succeeded || BrowserSession.Of(browser.Principal) is null)
        {
            return providers.Sole is { } provider
                ? Results.Challenge(new AuthenticationProperties { RedirectUri = Path }, [provider.Scheme])
                : Results.Redirect($"/login?returnUrl={Uri.EscapeDataString(Path)}");
        }

        var login = browser.Principal.FindFirstValue(ClaimTypes.Name) ?? "";
        var consents = await CallerOf(browser.Principal, service, cancellationToken) is { } caller
            ? await service.ListAsync(caller, cancellationToken)
            : [];
        return ConsentPages.List(context, antiforgery, login, consents, revoked == true ? "Revoked. That client is signed out." : null);
    }

    private static async Task<IResult> RevokeAsync(
        [Description("The client's id, as the page shows it.")] string id,
        HttpContext context, ClientConsentService service, IAntiforgery antiforgery, CancellationToken cancellationToken)
    {
        var browser = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (!browser.Succeeded || BrowserSession.Of(browser.Principal) is null || !await antiforgery.IsRequestValidAsync(context) ||
            await CallerOf(browser.Principal, service, cancellationToken) is not { } caller)
            return ConsentPages.Expired(context);

        await service.RevokeAsync(caller, id, cancellationToken);
        return Results.Redirect($"{Path}?revoked=true");
    }

    // The browser's sign-in carries the GitHub identity, not the registry user; the user is the one that identity signed in as.
    private static async Task<RegistryCaller?> CallerOf(ClaimsPrincipal browser, ClientConsentService service, CancellationToken cancellationToken) =>
        browser.FindFirstValue(ClaimTypes.NameIdentifier) is { } gitHubId && await service.UserForBrowserAsync(gitHubId, cancellationToken) is { } userId
            ? new RegistryCaller(userId, null, ReadOnly: false, AccessTokenId: null)
            : null;
}
