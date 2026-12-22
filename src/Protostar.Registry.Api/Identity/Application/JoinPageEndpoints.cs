using System.ComponentModel;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>Where someone with an invite makes their account (ADR 0017 section 3).</summary>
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

        join.MapGet("", (
            [Description("Where to continue after joining. Must be a path on this registry; anything else is ignored.")] string? returnUrl,
            HttpContext context, AuthProviders providers) => JoinPages.Join(context, providers, GoOn(returnUrl)))
            .WithName("ShowJoinPage")
            .WithSummary("Show the page that takes an invite")
            .WithDescription("An HTML page with a form for an invite's code. An invite link is this address with the code after `#`, which the " +
                "browser does not send and the page's script puts in the form.")
            .Produces<string>(StatusCodes.Status200OK, "text/html");

        join.MapPost("", JoinAsync)
            .DisableAntiforgery()
            .WithName("JoinWithInvite")
            .WithSummary("Sign in with an invite, from the page")
            .WithDescription("Takes the page's form: `code`, `provider` and `returnUrl`. An invite that works goes with the browser through the " +
                "provider's sign-in, and makes the account when it comes back.")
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

    private static async Task<IResult> JoinAsync(HttpContext context, AuthProviders providers, InviteService invites, CancellationToken cancellationToken)
    {
        var form = context.Request.HasFormContentType ? await context.Request.ReadFormAsync(cancellationToken) : FormCollection.Empty;
        var (typed, returnUrl) = (form[JoinPages.CodeField].ToString(), GoOn(form[JoinPages.ReturnUrlField]));
        var (code, refusal) = await invites.CheckAsync(typed, cancellationToken);
        if (code is null)
            return JoinPages.Join(context, providers, returnUrl, typed, refusal);

        var provider = providers.ByHint(form[JoinPages.ProviderField]) ?? providers.All[0];
        // A passkey is made on the registry's own pages, after the person chooses a name.
        if (provider.Hint == SignInSettings.Passkey)
            return PasskeyPages.ChooseName(context, code.Value, returnUrl);
        // So is an account with a password, which the registry makes once the name is chosen.
        if (provider.Hint == SignInSettings.Password)
            return PasskeyPages.ChooseName(context, code.Value, returnUrl, action: PasswordEndpoints.JoinPath);
        return Results.Challenge(
            new AuthenticationProperties { RedirectUri = returnUrl, Items = { [JoinRefusals.InviteItem] = code.Value } }, [provider.Scheme]);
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
