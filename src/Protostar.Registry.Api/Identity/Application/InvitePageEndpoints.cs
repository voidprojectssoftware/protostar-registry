using System.ComponentModel;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>The page in the browser where administrators make, list and revoke invites (ADR 0017 section 3).</summary>
/// <remarks>
/// It works from the registry's sign-in cookie, as the consent list does, so no access token can invite. Every change is a <c>POST</c> with an
/// antiforgery token bound to the sign-in (<see cref="BrowserSession"/>), and <see cref="InviteService"/> asks each time whether the person is an
/// administrator.
/// </remarks>
public static class InvitePageEndpoints
{
    public const string Path = "/invites";

    public static void MapInvitePageEndpoints(this WebApplication app)
    {
        var page = app.MapGroup(Path).WithTags(ApiTags.SignIn);

        page.MapGet("", ShowAsync)
            .WithName("ShowInvites")
            .WithSummary("Show the registry's invites, in the browser")
            .WithDescription("An HTML page for administrators, with a form to make an invite and the invites there are. A browser that is not signed in " +
                "is sent to sign in first.")
            .Produces<string>(StatusCodes.Status200OK, "text/html")
            .Produces<string>(StatusCodes.Status403Forbidden, "text/html");

        page.MapPost("", MakeAsync)
            .DisableAntiforgery()
            .WithName("MakeInviteFromPage")
            .WithSummary("Make an invite, from the page")
            .WithDescription("The page's form. Needs the page's antiforgery token and the same sign-in. Answers the page with the new invite's link, which " +
                "is not shown again.")
            .Produces<string>(StatusCodes.Status200OK, "text/html")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/html")
            .Produces<string>(StatusCodes.Status403Forbidden, "text/html");

        page.MapPost("/{id:guid}/revoke", RevokeAsync)
            .DisableAntiforgery()
            .WithName("RevokeInviteFromPage")
            .WithSummary("Revoke an invite, from the page")
            .WithDescription("The page's Revoke button. Needs the page's antiforgery token and the same sign-in; then back to the page.")
            .ProducesRedirect("Back to the page.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/html")
            .Produces<string>(StatusCodes.Status403Forbidden, "text/html");
    }

    private static async Task<IResult> ShowAsync(
        HttpContext context, AuthProviders providers, AccountService accounts, InviteService invites, SignInSettings settings, IAntiforgery antiforgery,
        bool? revoked, CancellationToken cancellationToken)
    {
        if (await SignedInAsync(context, accounts, cancellationToken) is not { } account)
        {
            return providers.Sole is { } provider
                ? Results.Challenge(new AuthenticationProperties { RedirectUri = Path }, [provider.Scheme])
                : Results.Redirect($"/login?returnUrl={Uri.EscapeDataString(Path)}");
        }

        return await invites.ListAsync(CallerOf(account), cancellationToken) is { } list
            ? InvitePages.List(context, antiforgery, account, settings, list, notice: revoked switch
            {
                true => "Revoked. Nobody can join with that invite.",
                false => "That invite could not be revoked: it had already been used or revoked.",
                null => null,
            })
            : InvitePages.NotAnAdministrator(context);
    }

    private static async Task<IResult> MakeAsync(
        HttpContext context, AccountService accounts, InviteService invites, SignInSettings settings, IAntiforgery antiforgery, CancellationToken cancellationToken)
    {
        if (!await antiforgery.IsRequestValidAsync(context) || await SignedInAsync(context, accounts, cancellationToken) is not { } account)
            return InvitePages.Expired(context);

        var caller = CallerOf(account);
        var forAdministrator = (await context.Request.ReadFormAsync(cancellationToken))[InvitePages.AdministratorField] == "true";
        if (await invites.MakeAsync(caller, forAdministrator, cancellationToken) is not { } made || await invites.ListAsync(caller, cancellationToken) is not { } list)
            return InvitePages.NotAnAdministrator(context);

        var link = InviteLink.Of(new Uri($"{context.Request.Scheme}://{context.Request.Host}"), made.Code);
        return InvitePages.List(context, antiforgery, account, settings, list, (link, made.Invite.ExpiresAt, made.Invite.ForAdministrator));
    }

    private static async Task<IResult> RevokeAsync(
        [Description("The invite's id, as the page shows it.")] Guid id,
        HttpContext context, AccountService accounts, InviteService invites, IAntiforgery antiforgery, CancellationToken cancellationToken)
    {
        if (!await antiforgery.IsRequestValidAsync(context) || await SignedInAsync(context, accounts, cancellationToken) is not { } account)
            return InvitePages.Expired(context);
        if (!account.IsAdministrator)
            return InvitePages.NotAnAdministrator(context);

        var revoked = await invites.RevokeAsync(CallerOf(account), id, cancellationToken) == InviteRevocation.Revoked;
        return Results.Redirect($"{Path}?revoked={(revoked ? "true" : "false")}");
    }

    // Null when the browser is not signed in, or signed in before session ids, which its forms are bound to.
    private static async Task<BrowserAccount?> SignedInAsync(HttpContext context, AccountService accounts, CancellationToken cancellationToken)
    {
        var browser = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return browser.Succeeded && BrowserSession.Of(browser.Principal) is not null
            ? await accounts.DescribeAsync(BrowserSignIn.From(browser.Principal), cancellationToken)
            : null;
    }

    private static RegistryCaller CallerOf(BrowserAccount account) => new(account.Id, null, ReadOnly: false, AccessTokenId: null);
}
