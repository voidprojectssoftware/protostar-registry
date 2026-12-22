using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>Signing in and joining with a passkey, from the registry's pages (ADR 0017 sections 6 and 7).</summary>
/// <remarks>
/// <para>
/// Each ceremony is two requests from the pages' script: the options, which seal the ceremony's state into the browser, and the answer, a
/// form post that signs the browser in and goes on with what was waiting, such as the CLI's authorize request. Joining has one more page
/// before them, which checks the invite and the name before a device makes a passkey.
/// </para>
/// <para>
/// A registry that does not offer passkeys answers every one of them <c>404</c>, as it did before they existed. The forms need no antiforgery
/// token: the answer counts only with the state sealed into this browser, in a cookie a page of another site cannot send.
/// </para>
/// </remarks>
public static class PasskeyEndpoints
{
    public const string SignInOptionsPath = "/login/passkey/options";
    public const string SignInPath = "/login/passkey";
    public const string NamePath = JoinPageEndpoints.Path + "/name";
    public const string JoinOptionsPath = JoinPageEndpoints.Path + "/passkey/options";
    public const string JoinPath = JoinPageEndpoints.Path + "/passkey";

    public static void MapPasskeyEndpoints(this WebApplication app)
    {
        var passkeys = app.MapGroup("").WithTags(ApiTags.SignIn)
            .AddEndpointFilter((context, next) => context.HttpContext.RequestServices.GetRequiredService<AuthProviders>().OffersPasskeys
                ? next(context)
                : ValueTask.FromResult<object?>(Results.NotFound()));

        passkeys.MapPost(SignInOptionsPath, BeginSignInAsync)
            .DisableAntiforgery()
            .WithName("BeginPasskeySignIn")
            .WithSummary("Begin a sign-in with a passkey")
            .WithDescription("The options for the browser's `navigator.credentials.get`, as JSON. The ceremony's state is sealed into a cookie " +
                "that lasts five minutes. Reads no database. `404` when the registry does not offer passkeys.")
            .Produces<string>(StatusCodes.Status200OK, "application/json");

        passkeys.MapPost(SignInPath, SignInAsync)
            .DisableAntiforgery()
            .WithName("SignInWithPasskey")
            .WithSummary("Sign in with a passkey")
            .WithDescription("Takes the sign-in page's form: `credential`, the browser's answer as JSON, and `returnUrl`. Needs the cookie the " +
                "options set, which it removes.")
            .ProducesRedirect("To `returnUrl`, signed in.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/html")
            .Produces<string>(StatusCodes.Status403Forbidden, "text/html")
            .WithResponseDescription(StatusCodes.Status403Forbidden, "A page saying the registry does not know that passkey.");

        passkeys.MapPost(NamePath, CheckNameAsync)
            .DisableAntiforgery()
            .WithName("ChooseNameToJoin")
            .WithSummary("Choose a name, to join with a passkey")
            .WithDescription("Takes the form `code`, `name` and `returnUrl`. With an invite that works and a name nobody has, the page that makes " +
                "the passkey; otherwise the page again, saying why.")
            .Produces<string>(StatusCodes.Status200OK, "text/html")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/html");

        passkeys.MapPost(JoinOptionsPath, BeginJoinAsync)
            .DisableAntiforgery()
            .WithName("BeginPasskeyJoin")
            .WithSummary("Begin making a passkey, to join")
            .WithDescription("Takes the form `code` and `name`. The options for the browser's `navigator.credentials.create`, as JSON; the " +
                "ceremony's state, the invite and the name are sealed into a cookie that lasts five minutes. Reads no database.")
            .Produces<string>(StatusCodes.Status200OK, "application/json")
            .Produces<string>(StatusCodes.Status400BadRequest, "application/json");

        passkeys.MapPost(JoinPath, JoinAsync)
            .DisableAntiforgery()
            .WithName("JoinWithPasskey")
            .WithSummary("Join with a passkey")
            .WithDescription("Takes the form `credential`, the browser's answer as JSON, and `returnUrl`. Makes the account, its passkey and its " +
                "eight recovery codes, and uses up the invite, in one save; then signs the browser in.")
            .Produces<string>(StatusCodes.Status200OK, "text/html")
            .WithResponseDescription(StatusCodes.Status200OK, "A page with the account's recovery codes, shown this once, and a link on to `returnUrl`.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/html")
            .Produces<string>(StatusCodes.Status403Forbidden, "text/html");
    }

    private static async Task<IResult> BeginSignInAsync(HttpContext context, PasskeyService passkeys) =>
        Results.Text(await passkeys.BeginSignInAsync(context), "application/json");

    private static async Task<IResult> SignInAsync(HttpContext context, PasskeyService passkeys, SignInSettings settings, CancellationToken cancellationToken)
    {
        var form = await FormAsync(context, cancellationToken);
        var returnUrl = LoginPageEndpoints.LocalReturnUrl(form[JoinPages.ReturnUrlField]);
        var (account, passkeyId, refusal) = await passkeys.FinishSignInAsync(context, form[PasskeyPages.CredentialField]);
        if (account is null)
            return PasskeyPages.SignInRefused(context, refusal!.Value, returnUrl, settings.InviteOnly);

        await BrowserSession.SignInAsync(context, account, passkeyId);
        return Results.Redirect(GoOn(returnUrl));
    }

    private static async Task<IResult> CheckNameAsync(
        HttpContext context, PasskeyService passkeys, AuthProviders providers, SignInSettings settings, CancellationToken cancellationToken)
    {
        var form = await FormAsync(context, cancellationToken);
        var (typed, name, returnUrl) = (form[JoinPages.CodeField].ToString(), form[PasskeyPages.NameField].ToString(), GoOn(form[JoinPages.ReturnUrlField]));
        var (invite, chosen, refusal) = await passkeys.CheckJoinAsync(typed, name, cancellationToken);
        // No invite and no refusal: the registry's first account, which needs none (ADR 0020).
        var code = invite?.Value ?? "";
        return (chosen, refusal) switch
        {
            ({ } ok, null) => PasskeyPages.Create(context, providers, settings.Passkeys!, code, ok.Value, returnUrl),
            (_, JoinRefusal.NameTaken) => PasskeyPages.ChooseName(context, code, returnUrl, name,
                "Another account here has that name. Choose another."),
            (_, JoinRefusal.NameInvalid) => PasskeyPages.ChooseName(context, code, returnUrl, name,
                "That name cannot be used here. Check it against the rule under it."),
            _ => JoinPages.Join(context, providers, returnUrl, typed, refusal),
        };
    }

    private static async Task<IResult> BeginJoinAsync(HttpContext context, PasskeyService passkeys, CancellationToken cancellationToken)
    {
        var form = await FormAsync(context, cancellationToken);
        var (options, refusal) = await passkeys.BeginJoinAsync(context, form[JoinPages.CodeField], form[PasskeyPages.NameField]);
        return options is not null
            ? Results.Text(options, "application/json")
            : Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "The invite or the name cannot be used. Open your invite link again.",
                extensions: new Dictionary<string, object?> { ["refusal"] = ProtostarTelemetry.Slug(refusal!.Value.ToString()) });
    }

    private static async Task<IResult> JoinAsync(
        HttpContext context, PasskeyService passkeys, AuthProviders providers, SignInSettings settings, CancellationToken cancellationToken)
    {
        var form = await FormAsync(context, cancellationToken);
        var returnUrl = GoOn(form[JoinPages.ReturnUrlField]);
        var joined = await passkeys.FinishJoinAsync(context, form[PasskeyPages.CredentialField]);
        switch (joined)
        {
            case { Account: { } account, RecoveryCodes: { } codes }:
                // The account's recovery codes are shown in this answer and never again: it is not stored, and posting the form again makes no account.
                await BrowserSession.SignInAsync(context, account, joined.PasskeyId);
                return RecoveryPages.Codes(context, codes, returnUrl, joined: true);
            case { Invite: null }:
                return PasskeyPages.JoinOver(context, returnUrl);
            case { JoinRefusal: JoinRefusal.NameTaken }:
                return PasskeyPages.ChooseName(context, joined.Invite, returnUrl, joined.Name,
                    "Someone took that name while your passkey was made. Choose another, and make a passkey again: the one your device just saved does not work, so delete it.");
            case { JoinRefusal: { } refusal and not JoinRefusal.PasskeyKnown }:
                return JoinPages.Join(context, providers, returnUrl, joined.Invite, refusal);
            default:
                return PasskeyPages.Create(context, providers, settings.Passkeys!, joined.Invite, joined.Name!, returnUrl, PasskeyPages.Explain(joined));
        }
    }

    private static async Task<IFormCollection> FormAsync(HttpContext context, CancellationToken cancellationToken) =>
        context.Request.HasFormContentType ? await context.Request.ReadFormAsync(cancellationToken) : FormCollection.Empty;

    // Where joining or signing in ends when nothing was waiting for it: the page that says who the browser is signed in as.
    private static string GoOn(string? returnUrl) => LoginPageEndpoints.LocalReturnUrl(returnUrl) is not "/" and var local ? local : JoinPageEndpoints.DonePath;
}
