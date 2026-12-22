using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>Joining and signing in with the password the registry makes, from the registry's pages (ADR 0017 sections 2 and 6).</summary>
/// <remarks>
/// <para>
/// Both are plain form posts. Joining is the invite (the join page, as for every way in), then a name, then the page that shows the new
/// password and the recovery codes once, in a form that signs in with the password. Signing in takes the password alone.
/// </para>
/// <para>
/// A registry that does not offer a password answers each of them <c>404</c>. The sign-in form is tied to the browser it was shown in
/// (<see cref="FormCheck"/>), so another site cannot sign a visitor in to an account of its choosing. The join form needs no check: it makes an
/// account and signs nobody in.
/// </para>
/// </remarks>
public static class PasswordEndpoints
{
    public const string SignInPath = "/login/password";
    public const string JoinPath = JoinPageEndpoints.Path + "/password";

    public static void MapPasswordEndpoints(this WebApplication app)
    {
        var passwords = app.MapGroup("").WithTags(ApiTags.SignIn)
            .AddEndpointFilter((context, next) => context.HttpContext.RequestServices.GetRequiredService<AuthProviders>().OffersPassword
                ? next(context)
                : ValueTask.FromResult<object?>(Results.NotFound()));

        passwords.MapPost(SignInPath, SignInAsync)
            .DisableAntiforgery()
            .WithName("SignInWithPassword")
            .WithSummary("Sign in with the password the registry made")
            .WithDescription("Takes the sign-in page's form: `password`, `check` and `returnUrl`. A password the registry has signs the browser in to " +
                "its account. Needs the cookie the page set, which ties the form to it. `404` when the registry does not offer a password.")
            .ProducesRedirect("To `returnUrl`, signed in.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/html")
            .WithResponseDescription(StatusCodes.Status400BadRequest, "The sign-in page again, saying the password does not sign in, or that the form was not this browser's.");

        passwords.MapPost(JoinPath, JoinAsync)
            .DisableAntiforgery()
            .WithName("JoinWithPassword")
            .WithSummary("Join with a password the registry makes")
            .WithDescription("Takes the form `code`, `name` and `returnUrl`. Makes the account, its password and its eight recovery codes, and uses up " +
                "the invite, in one save. `404` when the registry does not offer a password.")
            .Produces<string>(StatusCodes.Status200OK, "text/html")
            .WithResponseDescription(StatusCodes.Status200OK, "A page with the password and the recovery codes, shown this once, in a form that signs in with the password.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/html")
            .WithResponseDescription(StatusCodes.Status400BadRequest, "The join page or the name page again, saying why no account was made.");
    }

    private static async Task<IResult> SignInAsync(
        HttpContext context, PasswordService passwords, AuthProviders providers, SignInSettings settings, CancellationToken cancellationToken)
    {
        var form = await FormAsync(context, cancellationToken);
        var returnUrl = LoginPageEndpoints.LocalReturnUrl(form[JoinPages.ReturnUrlField]);
        if (!FormCheck.Holds(context, form[FormCheck.Field]))
            return LoginPageEndpoints.Chooser(context, providers, settings, returnUrl, "This form did not come from the page this browser was shown, " +
                "or that page is more than an hour old. Nobody was signed in. Type your password again.");

        var typed = form[PasswordPages.PasswordField].ToString();
        var (account, refusal) = await passwords.SignInAsync(typed, cancellationToken);
        if (account is null)
            return LoginPageEndpoints.Chooser(context, providers, settings, returnUrl, PasswordPages.Explain(refusal!.Value, typed));

        await BrowserSession.SignInAsync(context, account, passkeyId: null);
        return Results.Redirect(GoOn(returnUrl));
    }

    private static async Task<IResult> JoinAsync(HttpContext context, AccountService accounts, AuthProviders providers, CancellationToken cancellationToken)
    {
        var form = await FormAsync(context, cancellationToken);
        var (code, name, returnUrl) = (form[JoinPages.CodeField].ToString(), form[PasskeyPages.NameField].ToString(), GoOn(form[JoinPages.ReturnUrlField]));
        var joined = await accounts.JoinWithPasswordAsync(name, code, cancellationToken);
        return joined switch
        {
            { User: { } account, Password: { } password } => PasswordPages.Shown(context, account.Login, password, joined.RecoveryCodes, returnUrl),
            { Refusal: JoinRefusal.NameTaken } => PasskeyPages.ChooseName(context, code, returnUrl, name, "Another account here has that name. Choose another.", JoinPath),
            { Refusal: JoinRefusal.NameInvalid } => PasskeyPages.ChooseName(context, code, returnUrl, name,
                "That name cannot be used here. Check it against the rule under it.", JoinPath),
            _ => JoinPages.Join(context, providers, returnUrl, code, joined.Refusal),
        };
    }

    private static async Task<IFormCollection> FormAsync(HttpContext context, CancellationToken cancellationToken) =>
        context.Request.HasFormContentType ? await context.Request.ReadFormAsync(cancellationToken) : FormCollection.Empty;

    // Where signing in ends when nothing was waiting for it: the page that says who the browser is signed in as.
    private static string GoOn(string? returnUrl) => LoginPageEndpoints.LocalReturnUrl(returnUrl) is not "/" and var local ? local : JoinPageEndpoints.DonePath;
}
