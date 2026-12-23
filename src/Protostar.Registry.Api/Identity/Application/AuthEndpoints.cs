using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using OpenIddict.Server.AspNetCore;
using Protostar.Registry.Api.Infrastructure;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Protostar.Registry.Api.Identity;

/// <summary>
/// The OAuth2/OIDC endpoints exposed to the CLI. OpenIddict handles protocol mechanics; these
/// handlers bridge the upstream GitHub login to a registry <see cref="User"/> and decide what
/// goes into the issued tokens.
/// </summary>
public static class AuthEndpoints
{
    public const string GitHubScheme = "GitHub";

    // The authorize request's parameters (RFC 6749 section 4.1.1, RFC 7636, OpenID Connect Core 3.1.2.1), plus
    // the registry's identity_provider shortcut. Documented once, for both the query and the form variant.
    private static readonly ProtocolParameter[] AuthorizeParameters =
    [
        new("response_type", true, "Must be `code`.", "code"),
        new("client_id", true, "The registered client, for example `protostar-cli`."),
        new("redirect_uri", true, "Where to send the browser with the code. Must match a URI registered for the client; " +
            "loopback clients may use any port (RFC 8252)."),
        new("scope", false, "Space-separated scopes. Request `openid profile email registry offline_access` to call the API " +
            "and receive a refresh token."),
        new("state", false, "An opaque value returned unchanged on the redirect, to tie the response to the request."),
        new("code_challenge", true, "The PKCE challenge: base64url(SHA-256(code_verifier))."),
        new("code_challenge_method", true, "Must be `S256`.", "S256"),
        new("resource", false, "The resource the token is for (RFC 8707). The only one is the MCP endpoint, `<registry>/mcp`; a token " +
            "issued for it is accepted there and nowhere else. Leave it out for a token for the HTTP API."),
        new("identity_provider", false, "Skip the sign-in chooser and go straight to this provider, for example `github`. " +
            "Specific to this registry."),
    ];

    private static readonly ProtocolParameter[] LogoutParameters =
    [
        new("id_token_hint", false, "The ID token of the session being ended."),
        new("post_logout_redirect_uri", false, "Where to send the browser afterwards. Must be registered for the client."),
        new("state", false, "An opaque value returned unchanged on that redirect."),
    ];

    private const string AuthorizeDescription =
        """
        Starts sign-in in the user's browser. If the browser has no registry session, it is sent to the sign-in
        chooser, or straight to a provider when `identity_provider` names one or the registry offers only one (GitHub,
        outside Development); after sign-in it comes back here.
        With a session, the browser is redirected to `redirect_uri` with `code` and `state`, and the client
        exchanges the code at the token endpoint.

        A request the registry rejects (unknown client, unregistered redirect URI, unsupported scope, missing PKCE)
        is answered with `400` and a plain-text body of `error`, `error_description` and `error_uri` lines.
        """;

    private const string AuthorizeError =
        "The request was rejected. The body is plain text, one `name:value` line each for `error` (for example " +
        "`invalid_request` or `invalid_scope`), `error_description` and `error_uri`.";

    public static void MapAuthEndpoints(this WebApplication app)
    {
        var connect = app.MapGroup("/connect").WithTags(ApiTags.OAuth);

        connect.MapGet("/authorize", AuthorizeAsync)
            .WithName("Authorize")
            .WithSummary("Start sign-in (authorization code with PKCE)")
            .WithDescription(AuthorizeDescription)
            .WithQueryParameters(AuthorizeParameters)
            .ProducesRedirect("To the sign-in chooser or provider when the browser has no session; otherwise to " +
                "`redirect_uri` with `code` and `state`.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/plain")
            .WithResponseDescription(StatusCodes.Status400BadRequest, AuthorizeError);

        connect.MapPost("/authorize", AuthorizeAsync)
            .WithName("AuthorizeWithForm")
            .WithSummary("Start sign-in, with the parameters in a form body")
            .WithDescription("The same request as `GET /connect/authorize`, sent as a form post (OpenID Connect Core 3.1.2.1).")
            .WithFormParameters(AuthorizeParameters)
            .ProducesRedirect("As for `GET /connect/authorize`.")
            .Produces<string>(StatusCodes.Status400BadRequest, "text/plain")
            .WithResponseDescription(StatusCodes.Status400BadRequest, AuthorizeError);

        connect.MapPost("/token", ExchangeAsync)
            .WithName("GetToken")
            .WithSummary("Exchange a code, or renew a session")
            .WithDescription(
                """
                With `grant_type=authorization_code`, exchanges the code from the authorize redirect, plus the PKCE
                `code_verifier`, for tokens. With `grant_type=refresh_token`, renews them from a refresh token.
                Each refresh returns a new refresh token; keep the latest one.
                """)
            .Accepts<TokenRequest>("application/x-www-form-urlencoded")
            .Produces<TokenResponse>()
            .WithResponseDescription(StatusCodes.Status200OK, "The tokens.")
            .Produces<OAuthError>(StatusCodes.Status400BadRequest)
            .WithResponseDescription(StatusCodes.Status400BadRequest,
                "The request was rejected: for example `invalid_grant` for a used, expired, or mismatched code or " +
                "refresh token, or `invalid_request` for a missing parameter.");

        connect.MapGet("/userinfo", UserInfoAsync)
            .WithName("GetUserInfo")
            .WithSummary("Get the signed-in user")
            .WithDescription("Returns the registry user the access token was issued to.")
            .WithMetadata(new RequiresAccessTokenAttribute("openid"))
            .Produces<UserInfoResponse>()
            .WithResponseDescription(StatusCodes.Status200OK, "The user.");

        connect.MapPost("/userinfo", UserInfoAsync)
            .WithName("GetUserInfoWithPost")
            .WithSummary("Get the signed-in user, with POST")
            .WithDescription("The same as `GET /connect/userinfo` (OpenID Connect Core 5.3.1).")
            .WithMetadata(new RequiresAccessTokenAttribute("openid"))
            .Produces<UserInfoResponse>()
            .WithResponseDescription(StatusCodes.Status200OK, "The user.");

        connect.MapGet("/logout", LogoutAsync)
            .WithName("Logout")
            .WithSummary("End the browser's registry session")
            .WithDescription(
                "Signs the browser out of the registry. Tokens already issued stay valid until they expire; a client " +
                "signs out locally by deleting them.")
            .WithQueryParameters(LogoutParameters)
            .ProducesRedirect("To `post_logout_redirect_uri` when given and registered, otherwise to the registry root.");

        connect.MapPost("/logout", LogoutAsync)
            .WithName("LogoutWithForm")
            .WithSummary("End the browser's registry session, with a form body")
            .WithDescription("The same as `GET /connect/logout`, sent as a form post.")
            .WithFormParameters(LogoutParameters)
            .ProducesRedirect("As for `GET /connect/logout`.");
    }

    /// <summary>Where an authorize request goes when its browser is not signed in: to the provider it named or the only one offered, else the sign-in page.</summary>
    /// <remarks>The sign-in comes back to the same request, so its PKCE challenge and state survive. Needs nothing from the database.</remarks>
    internal static IResult SignInFirst(HttpContext context, AuthProviders providers)
    {
        var returnUrl = context.Request.PathBase + context.Request.Path + context.Request.QueryString;
        if ((providers.ByHint(context.Request.Query["identity_provider"].ToString()) ?? providers.Sole) is { } provider)
            return Results.Challenge(new AuthenticationProperties { RedirectUri = returnUrl }, [provider.Scheme]);
        return Results.Redirect($"/login?returnUrl={Uri.EscapeDataString(returnUrl)}");
    }

    private static OpenIddictRequest GetServerRequest(HttpContext context) =>
        context.Features.Get<OpenIddictServerAspNetCoreFeature>()?.Transaction?.Request
            ?? throw new InvalidOperationException("The OpenID Connect request cannot be retrieved.");

    private static async Task<IResult> AuthorizeAsync(
        HttpContext context, AccountService accounts, AuthProviders providers, IConfiguration configuration, Sessions.TranscriptService transcripts,
        ClientConsentService consents, IAntiforgery antiforgery)
    {
        var request = GetServerRequest(context);

        // Checked before the browser is sent to sign in, so a request that cannot succeed fails at once.
        if (UnknownResource(request.GetResources(), context, configuration) is { } unknown)
            return unknown;

        // The login step is delegated to an external provider and carried back by the cookie. If the
        // user isn't signed in yet, or the cookie's account is gone, auto-forward to a provider they explicitly named (the identity_provider
        // hint) or to the only provider offered, else send them to the registry's sign-in chooser to pick one.
        // The challenge returns to this same authorize request, so its PKCE challenge and state survive.
        var login = await context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        var returnUrl = context.Request.PathBase + context.Request.Path + context.Request.QueryString;
        var account = login.Succeeded && login.Principal?.Identity?.IsAuthenticated == true
            ? await accounts.OfBrowserAsync(BrowserSignIn.From(login.Principal), context.RequestAborted)
            : new AccountResult(null, null);
        if (account.Refusal is { } refusal)
            return JoinPages.Refused(context, BrowserSignIn.From(login.Principal!).GitHub!.Login, refusal, returnUrl);

        if (account.User is not { } user)
            return SignInFirst(context, providers);

        // Administering is given only to an administrator's account, which it is now (ADR 0021). The services ask again on every request.
        if (request.HasScope(RegistryAuthorization.AdminScope) && !user.IsAdministrator)
            return Refuse(Errors.AccessDenied, $"This account is not an administrator of the registry, so it cannot be given the {RegistryAuthorization.AdminScope} scope.");

        var identity = new ClaimsIdentity(
            authenticationType: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme,
            nameType: Claims.Name,
            roleType: Claims.Role);

        identity.SetClaim(Claims.Subject, user.Id.ToString())
            .SetClaim(Claims.Name, user.Name ?? user.Login)
            .SetClaim(Claims.PreferredUsername, user.Login)
            .SetClaim("github_login", user.GitHubName);

        identity.SetScopes(request.GetScopes());
        // OpenIddict makes the access token's audience from these; it does not copy the request's resource on its own.
        identity.SetResources(request.GetResources());

        // A client the registry did not seed (one named by its metadata document URL, such as claude.ai) gets nothing until the
        // user approves it on the consent page, and only for /mcp. An approval is remembered; the sign-in is tied to it, so
        // revoking it signs the client out.
        var client = await consents.ClientNeedingConsentAsync(request.ClientId!, context.RequestAborted);
        if (client is not null)
        {
            if (await ConsentAsync(context, antiforgery, consents, client, user, login.Principal!, request, identity, configuration) is { } answer)
                return answer;
        }

        // A sign-in for /mcp that may write acts as a machine named after its client, so what it writes (memory versions) is
        // attributed like a CLI's or an access token's writes. A read-only one registers none, as a read-only access token
        // does not (ADR 0006): registering is a write.
        if (!request.GetResources().IsEmpty && request.HasScope(RegistryAuthorization.FullScope) && request.ClientId is { } clientId)
        {
            var machineId = Sessions.Machine.IdForClient(user.Id, clientId);
            var caller = new RegistryCaller(user.Id, null, ReadOnly: false, AccessTokenId: null);
            var machineName = client is null ? clientId : $"{client.Name} ({client.Host})";
            await transcripts.RegisterMachineAsync(caller, machineId, machineName, "mcp-client", context.RequestAborted);
            identity.SetClaim(RegistryCaller.MachineIdClaim, machineId.ToString());
        }
        identity.SetDestinations(GetDestinations);

        return Results.SignIn(
            new ClaimsPrincipal(identity),
            new AuthenticationProperties(),
            OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    // The CancellationToken parameter also keeps this handler from matching the bare RequestDelegate
    // overload (which would silently discard the returned IResult).
    private static async Task<IResult> ExchangeAsync(HttpContext context, RegistryDbContext db, CancellationToken cancellationToken)
    {
        var request = GetServerRequest(context);

        if (!request.IsAuthorizationCodeGrantType() && !request.IsRefreshTokenGrantType())
        {
            return Results.BadRequest(new OAuthError
            {
                Error = Errors.UnsupportedGrantType,
                ErrorDescription = "The specified grant type is not supported.",
            });
        }

        // Re-materialize the principal stored in the authorization code / refresh token and
        // re-issue tokens from it. Destinations are re-applied so refreshed claims land correctly.
        var result = await context.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        if (!result.Succeeded || result.Principal is null)
        {
            return Results.Forbid(
                authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme],
                properties: new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidGrant,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] =
                        "The token is no longer valid.",
                }));
        }

        // A code or a refresh token of a closed account gets nothing, whether or not closing it revoked them (ADR 0022). The code or token proved
        // itself above, so with a sign-in key the request may look the account up.
        if (!await ClosedAccount.IsOpenAsync(db, result.Principal.GetClaim(Claims.Subject), cancellationToken))
        {
            return Results.Forbid(
                authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme],
                properties: new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidGrant,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = ClosedAccount.TokenRefusal,
                }));
        }

        // RFC 8707: a token request may name the resource again, but only one the sign-in was for. The token keeps the sign-in's.
        var granted = result.Principal.GetResources();
        if (request.GetResources().Except(granted, StringComparer.Ordinal).Any())
        {
            return Results.Forbid(
                authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme],
                properties: new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidTarget,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] =
                        "The resource was not part of the sign-in this code or refresh token came from.",
                }));
        }

        var identity = new ClaimsIdentity(
            result.Principal.Claims,
            authenticationType: OpenIddictServerAspNetCoreDefaults.AuthenticationScheme,
            nameType: Claims.Name,
            roleType: Claims.Role);

        identity.SetDestinations(GetDestinations);

        return Results.SignIn(
            new ClaimsPrincipal(identity),
            new AuthenticationProperties(),
            OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
    }

    // The consent step for a client the registry did not seed. Null to go on and issue the code, tied to the consent; otherwise the
    // answer: the consent page, a refusal sent back to the client, or a page saying the form was not this browser's.
    private static async Task<IResult?> ConsentAsync(
        HttpContext context, IAntiforgery antiforgery, ClientConsentService consents, ConsentClient client, User user, ClaimsPrincipal browser,
        OpenIddictRequest request, ClaimsIdentity identity, IConfiguration configuration)
    {
        if (request.GetResources().IsEmpty)
            return Refuse(Errors.InvalidTarget,
                $"A client the registry did not seed signs in for the MCP endpoint only: send resource={Mcp.McpResource.Of(context.Request, configuration)}.");

        var scopes = request.GetScopes();
        var decision = HttpMethods.IsPost(context.Request.Method) && context.Request.HasFormContentType
            ? (await context.Request.ReadFormAsync(context.RequestAborted))[ConsentPages.DecisionField].ToString()
            : "";

        string? consent;
        if (decision is "approve" or "deny")
        {
            // Only a form this browser's current sign-in was shown counts as an answer (BrowserSession).
            if (BrowserSession.Of(browser) is null || !await antiforgery.IsRequestValidAsync(context))
                return ConsentPages.Expired(context);
            if (decision == "deny")
                return Refuse(Errors.AccessDenied, "The user did not allow this client to use the registry.");
            consent = await consents.ApproveAsync(user.Id, client, scopes, identity, context.RequestAborted);
        }
        else
        {
            consent = await consents.CoveringConsentAsync(user.Id, client, scopes, request.HasPromptValue(PromptValues.Consent), context.RequestAborted);
            if (consent is null)
            {
                if (request.HasPromptValue(PromptValues.None))
                    return Refuse(Errors.ConsentRequired, "The user has not approved this client.");

                // A sign-in from before session ids cannot answer the page (BrowserSession): sign in again, then come back here.
                if (BrowserSession.Of(browser) is null)
                {
                    await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                    return Results.Redirect(context.Request.PathBase + context.Request.Path + context.Request.QueryString);
                }

                var parameters = context.Request.HasFormContentType
                    ? (IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>>)await context.Request.ReadFormAsync(context.RequestAborted)
                    : context.Request.Query;
                return ConsentPages.Consent(context, antiforgery, client, user.Login, scopes, request.RedirectUri!,
                    Mcp.McpResource.Of(context.Request, configuration), parameters);
            }
        }

        identity.SetAuthorizationId(consent);
        return null;
    }

    private static IResult Refuse(string error, string description) =>
        Results.Forbid(
            authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme],
            properties: new AuthenticationProperties(new Dictionary<string, string?>
            {
                [OpenIddictServerAspNetCoreConstants.Properties.Error] = error,
                [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] = description,
            }));

    // The MCP endpoint is the only resource a token can be issued for (ADR 0007); its identifier is the registry's own origin.
    private static IResult? UnknownResource(IEnumerable<string> resources, HttpContext context, IConfiguration configuration) =>
        resources.All(resource => Mcp.McpResource.IsMcp(resource, context.Request, configuration))
            ? null
            : Results.Forbid(
                authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme],
                properties: new AuthenticationProperties(new Dictionary<string, string?>
                {
                    [OpenIddictServerAspNetCoreConstants.Properties.Error] = Errors.InvalidTarget,
                    [OpenIddictServerAspNetCoreConstants.Properties.ErrorDescription] =
                        $"The only resource this registry issues tokens for is {Mcp.McpResource.Of(context.Request, configuration)}.",
                }));

    private static async Task<IResult> UserInfoAsync(HttpContext context, RegistryDbContext db)
    {
        var result = await context.AuthenticateAsync(OpenIddictServerAspNetCoreDefaults.AuthenticationScheme);
        if (!result.Succeeded || result.Principal is null)
        {
            return Results.Challenge(
                authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
        }

        var subject = result.Principal.GetClaim(Claims.Subject)!;
        if (!Guid.TryParse(subject, out var id) || await db.Users.FindAsync(id) is not { } user)
            return Results.Ok(new UserInfoResponse { Subject = subject });
        // A closed account's token is refused here too, as everywhere else (ADR 0022).
        if (user.IsClosed)
            return Results.Challenge(authenticationSchemes: [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);

        return Results.Ok(new UserInfoResponse
        {
            Subject = subject,
            PreferredUsername = user.Login,
            Name = user.Name,
            GitHubLogin = user.GitHubName,
            AvatarUrl = user.AvatarUrl,
            IsAdministrator = user.IsAdministrator,
        });
    }

    private static async Task<IResult> LogoutAsync(HttpContext context, CancellationToken cancellationToken)
    {
        await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.SignOut(
            new AuthenticationProperties { RedirectUri = "/" },
            [OpenIddictServerAspNetCoreDefaults.AuthenticationScheme]);
    }

    /// <summary>Decides which token(s) each claim is emitted into.</summary>
    private static IEnumerable<string> GetDestinations(Claim claim)
    {
        switch (claim.Type)
        {
            case Claims.Name or Claims.PreferredUsername:
                yield return Destinations.AccessToken;
                if (claim.Subject!.HasScope(Scopes.Profile))
                    yield return Destinations.IdentityToken;
                yield break;

            case Claims.Subject:
                yield return Destinations.AccessToken;
                yield return Destinations.IdentityToken;
                yield break;

            default:
                yield return Destinations.AccessToken;
                yield break;
        }
    }
}
