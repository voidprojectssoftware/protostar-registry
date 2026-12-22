using System.ComponentModel;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>Where someone with an invite makes their account (ADR 0017 section 3), and the registry's first account, which needs none (ADR 0020).</summary>
/// <remarks>
/// An invite link is <c>/join#CODE</c>. The code is posted here, checked, and sealed into the sign-in's state with the request to go on
/// with; <see cref="AccountService"/> uses it when the person comes back. The form needs no antiforgery token: it signs nobody in, and
/// posting it from elsewhere does no more than starting a sign-in with a link does.
/// </remarks>
public static class JoinPageEndpoints
{
    public const string Path = "/join";

    /// <summary>Where joining ends when nothing was waiting for it.</summary>
    public const string DonePath = Path + "/done";

    public static void MapJoinPageEndpoints(this WebApplication app)
    {
        var join = app.MapGroup(Path).WithTags(ApiTags.SignIn);

        join.MapGet("", async (
            [Description("Where to continue after joining. Must be a path on this registry; anything else is ignored.")] string? returnUrl,
            HttpContext context, AuthProviders providers, AccountService accounts, CancellationToken cancellationToken) =>
                JoinPages.Join(context, providers, GoOn(returnUrl), first: await accounts.AwaitsFirstAccountAsync(cancellationToken)))
            .WithName("ShowJoinPage")
            .WithSummary("Show the page that takes an invite")
            .WithDescription("An HTML page with a form for an invite's code. An invite link is this address with the code after `#`, which the " +
                "browser does not send and the page's script puts in the form. While the registry has no account, and its first account is an " +
                "administrator's (`SignIn__FirstAccountIsAdministrator`, without `SignIn__Key`), the page makes that account instead, with no invite.")
            .Produces<string>(StatusCodes.Status200OK, "text/html");

        join.MapPost("", JoinAsync)
            .DisableAntiforgery()
            .WithName("JoinWithInvite")
            .WithSummary("Sign in with an invite, from the page")
            .WithDescription("Takes the page's form: `code`, `provider` and `returnUrl`. An invite that works goes with the browser through the " +
                "provider's sign-in, and makes the account when it comes back. An empty `code` does the same for the registry's first account, " +
                "while it has none and that needs no invite.")
            .ProducesRedirect("To the identity provider's sign-in page.")
            .Produces<string>(StatusCodes.Status200OK, "text/html")
            .WithResponseDescription(StatusCodes.Status200OK, "With `provider=passkey` or `provider=password`, the page that takes a name.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/html")
            .WithResponseDescription(StatusCodes.Status400BadRequest, "The page again, saying why the invite does not work.");

        join.MapGet("/done", DoneAsync)
            .WithName("ShowJoined")
            .WithSummary("Show that the browser has an account")
            .WithDescription("An HTML page naming the account the browser is signed in to and how to connect the CLI. A browser that is not signed in " +
                "is sent to the join page.")
            .Produces<string>(StatusCodes.Status200OK, "text/html");
    }

    private static async Task<IResult> JoinAsync(
        HttpContext context, AuthProviders providers, InviteService invites, AccountService accounts, CancellationToken cancellationToken)
    {
        var form = context.Request.HasFormContentType ? await context.Request.ReadFormAsync(cancellationToken) : FormCollection.Empty;
        var (typed, returnUrl) = (form[JoinPages.CodeField].ToString(), GoOn(form[JoinPages.ReturnUrlField]));
        // No code at all, on a registry that has no account yet, is its first account, which needs none (ADR 0020). The save decides.
        var first = accounts.MayJoinWithoutInvite(typed) && await accounts.AwaitsFirstAccountAsync(cancellationToken);
        var (code, refusal) = first ? (null, null) : await invites.CheckAsync(typed, cancellationToken);
        if (code is null && !first)
            return JoinPages.Join(context, providers, returnUrl, typed, refusal);

        var value = code?.Value ?? "";
        var provider = providers.ByHint(form[JoinPages.ProviderField]) ?? providers.All[0];
        // A passkey is made on the registry's own pages, after the person chooses a name.
        if (provider.Hint == SignInSettings.Passkey)
            return PasskeyPages.ChooseName(context, value, returnUrl);
        // So is an account with a password, which the registry makes once the name is chosen.
        if (provider.Hint == SignInSettings.Password)
            return PasskeyPages.ChooseName(context, value, returnUrl, action: PasswordEndpoints.JoinPath);
        var properties = new AuthenticationProperties { RedirectUri = returnUrl };
        if (code is not null)
            properties.Items[JoinRefusals.InviteItem] = code.Value;
        return Results.Challenge(properties, [provider.Scheme]);
    }

    private static async Task<IResult> DoneAsync(HttpContext context, AccountService accounts, CancellationToken cancellationToken)
    {
        var browser = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return browser.Succeeded && await accounts.DescribeAsync(BrowserSignIn.From(browser.Principal), cancellationToken) is { } account
            ? JoinPages.Joined(context, account)
            : Results.Redirect(Path);
    }

    private static string GoOn(string? returnUrl) => LoginPageEndpoints.LocalReturnUrl(returnUrl) is not "/" and var local ? local : DonePath;
}
