using System.ComponentModel;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>The account page in the browser: the account's passkeys and recovery codes (ADR 0017 sections 4 and 5).</summary>
/// <remarks>
/// <para>
/// It works from the registry's sign-in cookie, as the invites page does, so no access token can change how anyone signs in. Every change is a
/// <c>POST</c> with an antiforgery token bound to the sign-in (<see cref="BrowserSession"/>), and needs a sign-in less than ten minutes old
/// (<see cref="RecentSignIn"/>), which <see cref="AccountWaysInService"/> checks.
/// </para>
/// <para>A registry without recovery (<see cref="AuthProviders.OffersRecovery"/>) answers every address here <c>404</c>, as it did before.</para>
/// </remarks>
public static class AccountPageEndpoints
{
    public const string Path = "/account";

    public static void MapAccountPageEndpoints(this WebApplication app)
    {
        var page = app.MapGroup(Path).WithTags(ApiTags.SignIn)
            .AddEndpointFilter((context, next) => context.HttpContext.RequestServices.GetRequiredService<AuthProviders>().OffersRecovery
                ? next(context)
                : ValueTask.FromResult<object?>(Results.NotFound()));

        page.MapGet("", ShowAsync)
            .WithName("ShowAccount")
            .WithSummary("Show the account's passkeys and recovery codes, in the browser")
            .WithDescription("An HTML page with the signed-in account's passkeys (name, when made, when last used) and its recovery codes, with forms to " +
                "change them. A browser that is not signed in is sent to sign in first.")
            .Produces<string>(StatusCodes.Status200OK, "text/html")
            .ProducesRedirect("To the sign-in page, when the browser is not signed in.");

        page.MapPost("/passkeys/options", BeginAddAsync)
            .DisableAntiforgery()
            .WithName("BeginAddingPasskey")
            .WithSummary("Begin adding a passkey to the account")
            .WithDescription("Takes the page's form, with its antiforgery token. The options for the browser's `navigator.credentials.create`, as JSON; " +
                "the ceremony's state is sealed into a cookie that lasts five minutes. Needs a sign-in less than ten minutes old.")
            .Produces<string>(StatusCodes.Status200OK, "application/json")
            .Produces<string>(StatusCodes.Status400BadRequest, "application/json");

        page.MapPost("/passkeys", AddAsync)
            .DisableAntiforgery()
            .WithName("AddPasskey")
            .WithSummary("Add a passkey to the account")
            .WithDescription("Takes the page's form: `credential`, the browser's answer as JSON, `name` and the antiforgery token. Needs the cookie the " +
                "options set, which it removes, and a sign-in less than ten minutes old. An account has at most 20 passkeys.")
            .ProducesRedirect("Back to the page.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/html")
            .Produces<string>(StatusCodes.Status409Conflict, "text/html");

        page.MapPost("/passkeys/{id:guid}/rename", RenameAsync)
            .DisableAntiforgery()
            .WithName("RenamePasskey")
            .WithSummary("Rename one of the account's passkeys")
            .WithDescription("Takes the page's form: `name` and the antiforgery token. Needs a sign-in less than ten minutes old.")
            .ProducesRedirect("Back to the page.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/html");

        page.MapPost("/passkeys/{id:guid}/remove", RemoveAsync)
            .DisableAntiforgery()
            .WithName("RemovePasskey")
            .WithSummary("Remove one of the account's passkeys")
            .WithDescription("Takes the page's form, with its antiforgery token. Needs a sign-in less than ten minutes old. The account's last way in " +
                "is never removed.")
            .ProducesRedirect("Back to the page.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/html")
            .Produces<string>(StatusCodes.Status409Conflict, "text/html");

        page.MapPost("/passkeys/remove-others", RemoveOthersAsync)
            .DisableAntiforgery()
            .WithName("RemoveOtherPasskeys")
            .WithSummary("Remove every passkey but the ones this browser signed in with or added since")
            .WithDescription("Takes the page's form, with its antiforgery token. Needs a sign-in less than ten minutes old. After signing in with a " +
                "recovery code it removes every passkey made before then; it never removes the account's last way in.")
            .ProducesRedirect("Back to the page.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/html")
            .Produces<string>(StatusCodes.Status409Conflict, "text/html");

        page.MapPost("/recovery-codes", ReplaceCodesAsync)
            .DisableAntiforgery()
            .WithName("MakeRecoveryCodes")
            .WithSummary("Make a new set of recovery codes")
            .WithDescription("Takes the page's form, with its antiforgery token. Needs a sign-in less than ten minutes old. The set the account had stops " +
                "working, in the same save that stores the new one.")
            .Produces<string>(StatusCodes.Status200OK, "text/html")
            .WithResponseDescription(StatusCodes.Status200OK, "A page with the new codes, shown this once.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/html")
            .Produces<string>(StatusCodes.Status409Conflict, "text/html");
    }

    private static async Task<IResult> ShowAsync(
        [Description("What was waiting for a sign-in, to go on with. Must be a path on this registry; anything else is ignored.")] string? returnUrl,
        [Description("What was just done, for the page to say: `recovered`, `added`, `renamed`, `removed` or `removed-others`.")] string? done,
        HttpContext context, AccountWaysInService waysIn, SignInSettings settings, IAntiforgery antiforgery, CancellationToken cancellationToken)
    {
        var goOn = GoOn(returnUrl);
        if (await waysIn.ViewAsync(await BrowserAsync(context), cancellationToken) is not { } account)
            return Results.Redirect($"/login?returnUrl={Uri.EscapeDataString(AccountPages.Self(goOn))}");
        return AccountPages.Show(context, antiforgery, settings.Passkeys!, account, goOn, AccountPages.Notice(done));
    }

    private static async Task<IResult> BeginAddAsync(HttpContext context, AccountWaysInService waysIn, IAntiforgery antiforgery)
    {
        if (!await antiforgery.IsRequestValidAsync(context))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "This page is out of date. Open your account again.",
                extensions: new Dictionary<string, object?> { ["refusal"] = "form-expired" });
        var (options, refusal) = await waysIn.BeginAddAsync(context, await BrowserAsync(context));
        return options is not null
            ? Results.Text(options, "application/json")
            : Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: AccountPages.Explain(refusal!.Value),
                extensions: new Dictionary<string, object?> { ["refusal"] = ProtostarTelemetry.Slug(refusal.Value.ToString()) });
    }

    private static Task<IResult> AddAsync(HttpContext context, AccountWaysInService waysIn, SignInSettings settings, IAntiforgery antiforgery) =>
        ChangeAsync(context, waysIn, settings, antiforgery, "added",
            async (browser, form) => await waysIn.FinishAddAsync(context, browser, form[PasskeyPages.CredentialField], form[AccountPages.NameField]));

    private static Task<IResult> RenameAsync(
        [Description("The passkey's id, as the page shows it.")] Guid id, HttpContext context, AccountWaysInService waysIn, SignInSettings settings,
        IAntiforgery antiforgery) =>
        ChangeAsync(context, waysIn, settings, antiforgery, "renamed",
            async (browser, form) => await waysIn.RenameAsync(browser, id, form[AccountPages.NameField], context.RequestAborted));

    private static Task<IResult> RemoveAsync(
        [Description("The passkey's id, as the page shows it.")] Guid id, HttpContext context, AccountWaysInService waysIn, SignInSettings settings,
        IAntiforgery antiforgery) =>
        ChangeAsync(context, waysIn, settings, antiforgery, "removed",
            async (browser, _) => await waysIn.RemoveAsync(browser, id, context.RequestAborted));

    private static Task<IResult> RemoveOthersAsync(HttpContext context, AccountWaysInService waysIn, SignInSettings settings, IAntiforgery antiforgery) =>
        ChangeAsync(context, waysIn, settings, antiforgery, "removed-others",
            async (browser, _) => (await waysIn.RemoveOthersAsync(browser, context.RequestAborted)).Refusal);

    private static async Task<IResult> ReplaceCodesAsync(
        HttpContext context, AccountWaysInService waysIn, SignInSettings settings, IAntiforgery antiforgery, CancellationToken cancellationToken)
    {
        if (!await antiforgery.IsRequestValidAsync(context))
            return AccountPages.Expired(context);
        var form = await context.Request.ReadFormAsync(cancellationToken);
        var goOn = GoOn(form[JoinPages.ReturnUrlField]);
        var browser = await BrowserAsync(context);
        var (codes, refusal) = await waysIn.ReplaceRecoveryCodesAsync(browser, cancellationToken);
        return codes is not null
            ? RecoveryPages.Codes(context, codes, AccountPages.Self(goOn), joined: false)
            : await RefusedAsync(context, waysIn, settings, antiforgery, browser, goOn, refusal!.Value);
    }

    // A change from the page's form: back to the page saying it was done, or the page again saying why not.
    private static async Task<IResult> ChangeAsync(
        HttpContext context, AccountWaysInService waysIn, SignInSettings settings, IAntiforgery antiforgery, string done,
        Func<BrowserSignIn, IFormCollection, Task<WaysInRefusal?>> change)
    {
        if (!await antiforgery.IsRequestValidAsync(context))
            return AccountPages.Expired(context);
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        var goOn = GoOn(form[JoinPages.ReturnUrlField]);
        var browser = await BrowserAsync(context);
        return await change(browser, form) is { } refusal
            ? await RefusedAsync(context, waysIn, settings, antiforgery, browser, goOn, refusal)
            : Results.Redirect(AccountPages.Self(goOn, done));
    }

    private static async Task<IResult> RefusedAsync(
        HttpContext context, AccountWaysInService waysIn, SignInSettings settings, IAntiforgery antiforgery, BrowserSignIn browser, string? goOn,
        WaysInRefusal refusal)
    {
        if (await waysIn.ViewAsync(browser, context.RequestAborted) is not { } account)
            return AccountPages.Expired(context);
        var status = refusal is WaysInRefusal.Changed or WaysInRefusal.LastWayIn or WaysInRefusal.TooManyPasskeys or WaysInRefusal.PasskeyKnown
            ? StatusCodes.Status409Conflict
            : StatusCodes.Status400BadRequest;
        return AccountPages.Show(context, antiforgery, settings.Passkeys!, account, goOn, problem: AccountPages.Explain(refusal), status: status);
    }

    // The browser's sign-in, as its cookie has it; AccountWaysInService decides whether it still counts.
    private static async Task<BrowserSignIn> BrowserAsync(HttpContext context)
    {
        var browser = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return browser.Succeeded && BrowserSession.Of(browser.Principal) is not null ? BrowserSignIn.From(browser.Principal) : new BrowserSignIn(null, null);
    }

    private static string? GoOn(string? returnUrl) => LoginPageEndpoints.LocalReturnUrl(returnUrl) is not "/" and var local ? local : null;
}
