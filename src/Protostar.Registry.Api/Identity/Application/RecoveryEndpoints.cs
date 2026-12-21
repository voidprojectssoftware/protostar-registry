using System.ComponentModel;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>Where a person signs in with a recovery code or an operator's recovery link (ADR 0017 section 4).</summary>
/// <remarks>
/// A link is <c>/recover#CODE</c>; the code is posted here from the page's form. A registry without recovery (<see cref="AuthProviders.OffersRecovery"/>)
/// answers <c>404</c>, as it did before. The form is tied to the browser it was shown in (<see cref="FormCheck"/>), because it signs that browser in.
/// </remarks>
public static class RecoveryEndpoints
{
    public const string Path = "/recover";

    public static void MapRecoveryEndpoints(this WebApplication app)
    {
        var recover = app.MapGroup(Path).WithTags(ApiTags.SignIn)
            .AddEndpointFilter((context, next) => context.HttpContext.RequestServices.GetRequiredService<AuthProviders>().OffersRecovery
                ? next(context)
                : ValueTask.FromResult<object?>(Results.NotFound()));

        recover.MapGet("", (
            [Description("What was waiting for a sign-in, to go on with afterwards. Must be a path on this registry; anything else is ignored.")] string? returnUrl,
            HttpContext context) => RecoveryPages.Form(context, LoginPageEndpoints.LocalReturnUrl(returnUrl)))
            .WithName("ShowRecoveryPage")
            .WithSummary("Show the page that takes a recovery code")
            .WithDescription("An HTML page with a form for a recovery code. An operator's recovery link is this address with the code after `#`, which " +
                "the browser does not send and the page's script puts in the form. `404` when the registry has no way in of its own to recover.")
            .Produces<string>(StatusCodes.Status200OK, "text/html");

        recover.MapPost("", SignInAsync)
            .DisableAntiforgery()
            .WithName("SignInWithRecoveryCode")
            .WithSummary("Sign in with a recovery code, from the page")
            .WithDescription("Takes the page's form: `code`, `check` and `returnUrl`. A code that works signs the browser in once and is used up; " +
                "the browser goes on to the account page, which asks for a new passkey. Needs the cookie the page set, which ties the form to it.")
            .ProducesRedirect("To the account page, signed in.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/html")
            .WithResponseDescription(StatusCodes.Status400BadRequest, "The page again, saying why the code does not work, or that the form was not this browser's.");
    }

    private static async Task<IResult> SignInAsync(HttpContext context, RecoveryService recovery, CancellationToken cancellationToken)
    {
        var form = context.Request.HasFormContentType ? await context.Request.ReadFormAsync(cancellationToken) : FormCollection.Empty;
        var returnUrl = LoginPageEndpoints.LocalReturnUrl(form[JoinPages.ReturnUrlField]);
        if (!FormCheck.Holds(context, form[FormCheck.Field]))
            return RecoveryPages.FormExpired(context, returnUrl);

        var typed = form[RecoveryPages.CodeField].ToString();
        var (account, refusal) = await recovery.SignInAsync(typed, cancellationToken);
        if (account is null)
            return RecoveryPages.Form(context, returnUrl, typed, refusal);

        await BrowserSession.SignInAsync(context, account, passkeyId: null);
        return Results.Redirect(AccountPages.Self(returnUrl is "/" ? null : returnUrl, "recovered"));
    }
}
