using System.ComponentModel;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Identity;

/// <summary>The administrator's API, which the CLI calls: who am I, invites, accounts, administrators, recovery links and closing accounts (ADR 0021, ADR 0022).</summary>
/// <remarks>
/// Everything but <c>GET /v1/account</c> needs a signed-in client's token with <see cref="RegistryAuthorization.AdminScope"/>
/// (<see cref="RegistryAuthorization.AdministratorPolicy"/>), and an account that is an administrator's when the request is made, which the
/// services ask. An invite's link and a recovery link are in the response only, with <c>Cache-Control: no-store</c>, and in no log.
/// </remarks>
public static class AdministrationEndpoints
{
    private const string AdminOnly =
        " Needs a signed-in client's token with the `registry:admin` scope, from an account that is an administrator's. `403` with problem `type` " +
        "`" + AdministrationProblemTypes.AdminScopeRequired + "` and `WWW-Authenticate: Bearer error=\"insufficient_scope\", scope=\"registry:admin\"` " +
        "when the token lacks the scope (sign in again asking for it); `" + AdministrationProblemTypes.NotAnAdministrator + "` when the account is " +
        "not an administrator's; `" + AccessTokenProblemTypes.SignInRequired + "` for an access token, which can never administer.";

    public static void MapAdministrationEndpoints(this WebApplication app)
    {
        app.MapGet("/v1/account", DescribeCallerAsync)
            .RequireAuthorization(SkillEndpoints.Policy)
            .AllowReadOnlyTokens()
            .WithTags(ApiTags.Administration)
            .WithName("GetMyAccount")
            .WithSummary("Who am I")
            .WithDescription("The account the token acts as, and whether it is an administrator's. Any token may ask, a read-only access token too.")
            .Produces<AccountResponse>();

        var accounts = app.MapGroup("/v1/accounts")
            .DisableAntiforgery()
            .WithTags(ApiTags.Administration)
            .RequireAuthorization(RegistryAuthorization.AdministratorPolicy)
            .WithMetadata(new RequiresAccessTokenAttribute(RegistryAuthorization.AdminScope));

        accounts.MapGet("", ListAccountsAsync)
            .WithName("ListAccounts")
            .WithSummary("List the accounts")
            .WithDescription("Every account of the registry, oldest first." + AdminOnly)
            .Produces<AccountListResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden);

        accounts.MapPut("/{id:guid}/administrator", MakeAdministratorAsync)
            .WithName("MakeAdministrator")
            .WithSummary("Make an account an administrator's")
            .WithDescription("Lets the account administer the registry. Changes nothing when it already does. `404` `" +
                AdministrationProblemTypes.UnknownAccount + "` when no account has the id." + AdminOnly)
            .Produces<AccountResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        accounts.MapDelete("/{id:guid}/administrator", RemoveAdministratorAsync)
            .WithName("RemoveAdministrator")
            .WithSummary("Stop an account being an administrator's")
            .WithDescription("Takes administering away from the account, the caller's own included. A registry always keeps one administrator: `409` `" +
                AdministrationProblemTypes.LastAdministrator + "` for the last one. `404` `" + AdministrationProblemTypes.UnknownAccount +
                "` when no account has the id." + AdminOnly)
            .Produces<AccountResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        accounts.MapPost("/{id:guid}/recovery-link", MakeRecoveryLinkAsync)
            .WithName("CreateRecoveryLink")
            .WithSummary("Make a recovery link for an account")
            .WithDescription("A link that signs in to the account once, within 24 hours, and asks for a new passkey or password; the account's earlier link " +
                "stops working. **This is the only time the link is shown.** With `signOutEverywhere`, every browser, client sign-in and access token of " +
                "the account is ended too. `409` `" + AdministrationProblemTypes.RecoveryNotOffered + "` on a registry that offers neither passkeys " +
                "nor a password, `409` `" + AdministrationProblemTypes.AccountClosed + "` for a closed account. `404` `" + AdministrationProblemTypes.UnknownAccount +
                "` when no account has the id." + AdminOnly)
            .Produces<CreatedRecoveryLinkResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        accounts.MapPut("/{id:guid}/closed", CloseAccountAsync)
            .WithName("CloseAccount")
            .WithSummary("Close an account")
            .WithDescription("For when somebody leaves. Nothing signs in to the account from now on, by any way in, and everything it already holds stops " +
                "working at once: its browsers' sign-ins, its access tokens, its clients' sign-ins and their refresh and access tokens, MCP clients' too. " +
                "Its data stays, and so do its ways in, for when it is opened again; closing is not a delete. Changes nothing when it is closed already. " +
                "A registry always keeps one open administrator: `409` `" + AdministrationProblemTypes.LastAdministrator + "` for the last one. `404` `" +
                AdministrationProblemTypes.UnknownAccount + "` when no account has the id." + AdminOnly)
            .Produces<AccountResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        accounts.MapDelete("/{id:guid}/closed", ReopenAccountAsync)
            .WithName("ReopenAccount")
            .WithSummary("Open a closed account again")
            .WithDescription("Its ways in sign in to it again, and it has everything it had. What it held before it was closed stays ended: its owner signs in " +
                "again, and makes new access tokens. Changes nothing when it is open. `404` `" + AdministrationProblemTypes.UnknownAccount +
                "` when no account has the id." + AdminOnly)
            .Produces<AccountResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);

        var invites = app.MapGroup("/v1/invites")
            .DisableAntiforgery()
            .WithTags(ApiTags.Administration)
            .RequireAuthorization(RegistryAuthorization.AdministratorPolicy)
            .WithMetadata(new RequiresAccessTokenAttribute(RegistryAuthorization.AdminScope));

        invites.MapGet("", ListInvitesAsync)
            .WithName("ListInvites")
            .WithSummary("List the invites")
            .WithDescription("Every invite that can still be used, whoever made it, and those of the last 30 days that cannot, newest first. Never a code." +
                AdminOnly)
            .Produces<InviteListResponse>()
            .ProducesProblem(StatusCodes.Status403Forbidden);

        invites.MapPost("", MakeInviteAsync)
            .WithName("CreateInvite")
            .WithSummary("Make an invite")
            .WithDescription("An invite that makes one account, an administrator's with `forAdministrator`, within 7 days. **This is the only time its link is " +
                "shown:** the registry keeps a hash of the code. The body may be left out." + AdminOnly)
            .Produces<CreatedInviteResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status403Forbidden);

        invites.MapDelete("/{id:guid}", RevokeInviteAsync)
            .WithName("RevokeInvite")
            .WithSummary("Revoke an invite")
            .WithDescription("Nobody can join with it from now on. `404` `" + AdministrationProblemTypes.UnknownInvite + "` when no invite has the id, `409` `" +
                AdministrationProblemTypes.InviteOver + "` when it was used or revoked already." + AdminOnly)
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> DescribeCallerAsync(ClaimsPrincipal user, AdministrationService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller || await service.DescribeCallerAsync(caller, cancellationToken) is not { } account)
            return Results.Unauthorized();
        return Results.Ok(AccountResponse.From(account));
    }

    private static async Task<IResult> ListAccountsAsync(ClaimsPrincipal user, AdministrationService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        return await service.ListAccountsAsync(caller, cancellationToken) is { } accounts
            ? Results.Ok(new AccountListResponse(accounts.Select(AccountResponse.From).ToList()))
            : Problem(AdministrationRefusal.NotAnAdministrator);
    }

    private static async Task<IResult> MakeAdministratorAsync(
        [Description("The account's id.")] Guid id, ClaimsPrincipal user, AdministrationService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        var result = await service.MakeAdministratorAsync(caller, id, cancellationToken);
        return result.Account is { } account ? Results.Ok(AccountResponse.From(account)) : Problem(result.Refusal!.Value);
    }

    private static async Task<IResult> RemoveAdministratorAsync(
        [Description("The account's id.")] Guid id, ClaimsPrincipal user, AdministrationService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        var result = await service.RemoveAdministratorAsync(caller, id, cancellationToken);
        return result.Account is { } account ? Results.Ok(AccountResponse.From(account)) : Problem(result.Refusal!.Value);
    }

    private static async Task<IResult> CloseAccountAsync(
        [Description("The account's id.")] Guid id, ClaimsPrincipal user, AdministrationService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        var result = await service.CloseAccountAsync(caller, id, cancellationToken);
        return result.Account is { } account ? Results.Ok(AccountResponse.From(account)) : Problem(result.Refusal!.Value);
    }

    private static async Task<IResult> ReopenAccountAsync(
        [Description("The account's id.")] Guid id, ClaimsPrincipal user, AdministrationService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        var result = await service.ReopenAccountAsync(caller, id, cancellationToken);
        return result.Account is { } account ? Results.Ok(AccountResponse.From(account)) : Problem(result.Refusal!.Value);
    }

    private static async Task<IResult> MakeRecoveryLinkAsync(
        [Description("The account's id.")] Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CreateRecoveryLinkRequest? request,
        ClaimsPrincipal user, HttpContext context, AdministrationService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        var (link, refusal) = await service.MakeRecoveryLinkAsync(caller, id, request?.SignOutEverywhere ?? false, cancellationToken);
        if (link is not { Secret: { } secret, ExpiresAt: { } expiresAt })
            return Problem(refusal!.Value);

        context.Response.Headers.CacheControl = "no-store";
        return Results.Json(
            new CreatedRecoveryLinkResponse(
                id, $"{OriginOf(context)}{RecoveryEndpoints.Path}#{secret.Value}", expiresAt,
                link.SignedOut is { } ended ? new SignedOutResponse(ended.AccessTokens, ended.ClientSignIns, ended.ClientTokens) : null),
            statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> ListInvitesAsync(ClaimsPrincipal user, InviteService invites, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        return await invites.ListAsync(caller, cancellationToken) is { } list
            ? Results.Ok(new InviteListResponse(list.Select(InviteResponse.From).ToList()))
            : Problem(AdministrationRefusal.NotAnAdministrator);
    }

    private static async Task<IResult> MakeInviteAsync(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CreateInviteRequest? request,
        ClaimsPrincipal user, HttpContext context, InviteService invites, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        if (await invites.MakeAsync(caller, request?.ForAdministrator ?? false, cancellationToken) is not { } made)
            return Problem(AdministrationRefusal.NotAnAdministrator);

        var (invite, code) = made;

        context.Response.Headers.CacheControl = "no-store";
        return Results.Json(
            new CreatedInviteResponse(invite.Id, invite.ForAdministrator, invite.ExpiresAt, InviteLink.Of(new Uri(OriginOf(context)), code)),
            statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> RevokeInviteAsync(
        [Description("The invite's id.")] Guid id, ClaimsPrincipal user, InviteService invites, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        return await invites.RevokeAsync(caller, id, cancellationToken) switch
        {
            InviteRevocation.Revoked => Results.NoContent(),
            InviteRevocation.NotFound => Problem(AdministrationRefusal.NotFound, AdministrationProblemTypes.UnknownInvite),
            InviteRevocation.Over => Problem(AdministrationRefusal.InviteOver),
            _ => Problem(AdministrationRefusal.NotAnAdministrator),
        };
    }

    // The registry's public origin: the request's, once forwarded headers apply, as the page of invites makes its links.
    private static string OriginOf(HttpContext context) => $"{context.Request.Scheme}://{context.Request.Host}";

    private static IResult Problem(AdministrationRefusal refusal, string? type = null) => refusal switch
    {
        AdministrationRefusal.NotAnAdministrator => Results.Problem(statusCode: StatusCodes.Status403Forbidden,
            type: AdministrationProblemTypes.NotAnAdministrator, title: "Your account is not an administrator of this registry."),
        AdministrationRefusal.NotFound => Results.Problem(statusCode: StatusCodes.Status404NotFound,
            type: type ?? AdministrationProblemTypes.UnknownAccount, title: type is null ? "No account has that id." : "No invite has that id."),
        AdministrationRefusal.LastAdministrator => Results.Problem(statusCode: StatusCodes.Status409Conflict,
            type: AdministrationProblemTypes.LastAdministrator, title: "This is the registry's last administrator. Make another account an administrator first."),
        AdministrationRefusal.AccountClosed => Results.Problem(statusCode: StatusCodes.Status409Conflict,
            type: AdministrationProblemTypes.AccountClosed, title: "That account is closed, so nothing signs in to it. Open it again first."),
        AdministrationRefusal.RecoveryNotOffered => Results.Problem(statusCode: StatusCodes.Status409Conflict,
            type: AdministrationProblemTypes.RecoveryNotOffered,
            title: "This registry offers neither passkeys nor a password, so a recovery link would sign in to nothing that lasts. " +
                "An account that signs in with GitHub gets back in with GitHub's own account recovery."),
        _ => Results.Problem(statusCode: StatusCodes.Status409Conflict,
            type: AdministrationProblemTypes.InviteOver, title: "That invite was already used or revoked."),
    };
}

/// <summary>Problem <c>type</c> URIs of the administrator's API; clients branch on these, not on titles.</summary>
public static class AdministrationProblemTypes
{
    /// <summary>The token lacks <c>registry:admin</c>: sign in again asking for it (status <c>403</c>).</summary>
    public const string AdminScopeRequired = "https://protostar.dev/problems/admin-scope-required";

    /// <summary>The caller's account is not an administrator's (status <c>403</c>).</summary>
    public const string NotAnAdministrator = "https://protostar.dev/problems/not-an-administrator";

    /// <summary>No account has the id (status <c>404</c>).</summary>
    public const string UnknownAccount = "https://protostar.dev/problems/unknown-account";

    /// <summary>No invite has the id (status <c>404</c>).</summary>
    public const string UnknownInvite = "https://protostar.dev/problems/unknown-invite";

    /// <summary>The invite was used or revoked already (status <c>409</c>).</summary>
    public const string InviteOver = "https://protostar.dev/problems/invite-over";

    /// <summary>The account is the last administrator's (status <c>409</c>).</summary>
    public const string LastAdministrator = "https://protostar.dev/problems/last-administrator";

    /// <summary>The account is closed, so a recovery link would sign in to nothing (status <c>409</c>).</summary>
    public const string AccountClosed = "https://protostar.dev/problems/account-closed";

    /// <summary>The registry offers no way in that a recovery link could lead to (status <c>409</c>).</summary>
    public const string RecoveryNotOffered = "https://protostar.dev/problems/recovery-not-offered";
}

/// <summary>An account.</summary>
/// <param name="Id">Its id, which never changes.</param>
/// <param name="Name">The name it is known by.</param>
/// <param name="GitHubLogin">Its GitHub login, or <c>null</c> for an account without GitHub.</param>
/// <param name="IsAdministrator">Whether it administers the registry.</param>
/// <param name="JoinedAt">When it was made.</param>
/// <param name="ClosedAt">When an administrator closed it, or <c>null</c> while it is open. Only an administrator sees a closed account.</param>
public sealed record AccountResponse(Guid Id, string Name, string? GitHubLogin, bool IsAdministrator, DateTimeOffset JoinedAt, DateTimeOffset? ClosedAt)
{
    internal static AccountResponse From(AdministeredAccount view) =>
        new(view.Id, view.Name, view.GitHubLogin, view.IsAdministrator, view.JoinedAt, view.ClosedAt);
}

/// <summary>The registry's accounts.</summary>
/// <param name="Accounts">Oldest first.</param>
public sealed record AccountListResponse(IReadOnlyList<AccountResponse> Accounts);

/// <summary>An invite, without its code.</summary>
/// <param name="Id">Its id.</param>
/// <param name="ForAdministrator">Whether it makes an administrator's account.</param>
/// <param name="CreatedAt">When it was made.</param>
/// <param name="CreatedBy">The name of the administrator who made it, or <c>null</c> when an operator's command did.</param>
/// <param name="ExpiresAt">Until when it can be used.</param>
/// <param name="State"><c>open</c>, <c>used</c>, <c>revoked</c> or <c>expired</c>.</param>
/// <param name="UsedBy">The name of the account made with it, or <c>null</c>.</param>
public sealed record InviteResponse(
    Guid Id, bool ForAdministrator, DateTimeOffset CreatedAt, string? CreatedBy, DateTimeOffset ExpiresAt, string State, string? UsedBy)
{
    internal static InviteResponse From(InviteView view) => new(view.Id, view.ForAdministrator, view.CreatedAt, view.CreatedBy, view.ExpiresAt,
        view.Over switch
        {
            null => "open",
            JoinRefusal.InviteUsed => "used",
            JoinRefusal.InviteRevoked => "revoked",
            _ => "expired",
        },
        view.UsedBy);
}

/// <summary>The registry's invites.</summary>
/// <param name="Invites">Newest first.</param>
public sealed record InviteListResponse(IReadOnlyList<InviteResponse> Invites);

/// <summary>What to make an invite for.</summary>
/// <param name="ForAdministrator">Whether the account it makes is an administrator's; <c>false</c> when left out.</param>
public sealed record CreateInviteRequest(bool? ForAdministrator);

/// <summary>A new invite, with its link, shown this once.</summary>
/// <param name="Id">Its id, to revoke it by.</param>
/// <param name="ForAdministrator">Whether it makes an administrator's account.</param>
/// <param name="ExpiresAt">Until when it can be used.</param>
/// <param name="Link"><c>https://REGISTRY/join#CODE</c>. Whoever has it can join once.</param>
public sealed record CreatedInviteResponse(Guid Id, bool ForAdministrator, DateTimeOffset ExpiresAt, string Link);

/// <summary>How to make a recovery link.</summary>
/// <param name="SignOutEverywhere">Whether to end every sign-in of the account too; <c>false</c> when left out.</param>
public sealed record CreateRecoveryLinkRequest(bool? SignOutEverywhere);

/// <summary>A new recovery link, shown this once.</summary>
/// <param name="AccountId">The account it signs in to.</param>
/// <param name="Link"><c>https://REGISTRY/recover#CODE</c>. Whoever has it can sign in to the account once.</param>
/// <param name="ExpiresAt">When it stops working.</param>
/// <param name="SignedOut">What <c>signOutEverywhere</c> ended, or <c>null</c> without it.</param>
public sealed record CreatedRecoveryLinkResponse(Guid AccountId, string Link, DateTimeOffset ExpiresAt, SignedOutResponse? SignedOut);

/// <summary>What ending every sign-in of an account ended, besides its browsers'.</summary>
/// <param name="AccessTokens">Access tokens revoked.</param>
/// <param name="ClientSignIns">Clients' sign-ins revoked.</param>
/// <param name="ClientTokens">Codes, refresh tokens and access tokens issued to clients that were revoked.</param>
public sealed record SignedOutResponse(int AccessTokens, long ClientSignIns, long ClientTokens);
