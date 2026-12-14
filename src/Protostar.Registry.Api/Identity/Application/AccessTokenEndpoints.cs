using System.ComponentModel;
using System.Security.Claims;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Identity;

/// <summary>The access token API: create, list and revoke one's tokens, and what a token may ask about itself (ADR 0006).</summary>
public static class AccessTokenEndpoints
{
    private static readonly string CreateDescription =
        $"""
        Creates a token for a machine without a browser, such as a container, and returns its value. **This is the only
        time the value is shown:** the registry keeps a hash of it. Send it as `Authorization: Bearer <value>`.

        A `readOnly` token is refused with `403` by every endpoint that can change something. `expiresInSeconds` is at
        most {AccessToken.MaxLifetime.TotalDays:0} days, and {AccessToken.DefaultLifetime.TotalDays:0} days when left out.

        Clients using the token report as one machine, `machineId`, named after it. A new token with the name of a
        revoked or expired one takes over its machine. `409` when a working token already has the name.
        """;

    public static void MapAccessTokenEndpoints(this WebApplication app)
    {
        var tokens = app.MapGroup("/v1/access-tokens").DisableAntiforgery().WithTags(ApiTags.AccessTokens);

        tokens.MapPost("", CreateAsync)
            .RequireAuthorization(RegistryAuthorization.SignedInPolicy)
            .WithName("CreateAccessToken")
            .WithSummary("Create an access token")
            .WithDescription(CreateDescription)
            .Produces<CreatedAccessTokenResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict);
        tokens.MapGet("", ListAsync)
            .RequireAuthorization(RegistryAuthorization.SignedInPolicy)
            .WithName("ListAccessTokens")
            .WithSummary("List my access tokens")
            .WithDescription("Your tokens that have not been revoked, by name, expired ones included. Never their values.")
            .Produces<AccessTokenResponse[]>()
            .ProducesProblem(StatusCodes.Status403Forbidden);
        tokens.MapDelete("/{id:guid}", RevokeAsync)
            .RequireAuthorization(RegistryAuthorization.SignedInPolicy)
            .WithName("RevokeAccessToken")
            .WithSummary("Revoke an access token")
            .WithDescription("The token is refused from the next request on.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);
        tokens.MapGet("/current", DescribeAsync)
            .RequireAuthorization(SkillEndpoints.Policy)
            .AllowReadOnlyTokens()
            .WithName("GetCurrentAccessToken")
            .WithSummary("What the access token in use is")
            .WithDescription("Describes the token this request is sent with, and whose it is. `404` for a request from a signed-in client.")
            .Produces<CurrentAccessTokenResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> CreateAsync(
        CreateAccessTokenRequest request, ClaimsPrincipal user, AccessTokenService service, HttpResponse response, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.CreateAsync(caller, request, cancellationToken);
        switch (result.Failure)
        {
            case AccessTokenCreateFailure.UnknownOwner:
                return Results.Unauthorized();
            case AccessTokenCreateFailure.Invalid:
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Problem);
            case AccessTokenCreateFailure.NameTaken:
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, type: AccessTokenProblemTypes.NameTaken, title: result.Problem);
        }

        var (token, secret) = result.Created!.Value;
        response.Headers.CacheControl = "no-store";
        return Results.Created((string?)null, new CreatedAccessTokenResponse(AccessTokenResponse.From(token), secret.Value));
    }

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, AccessTokenService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        return Results.Ok((await service.ListAsync(caller, cancellationToken)).Select(AccessTokenResponse.From).ToArray());
    }

    private static async Task<IResult> RevokeAsync(
        [Description("The token's id, as the list shows it.")] Guid id,
        ClaimsPrincipal user, AccessTokenService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        return await service.RevokeAsync(caller, id, cancellationToken)
            ? Results.NoContent()
            : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "You have no such access token.");
    }

    private static async Task<IResult> DescribeAsync(ClaimsPrincipal user, AccessTokenService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        if (await service.DescribeAsync(caller, cancellationToken) is not var (token, login))
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "This request was not sent with an access token.");
        return Results.Ok(new CurrentAccessTokenResponse(AccessTokenResponse.From(token), login));
    }
}

/// <summary>The token to create.</summary>
/// <param name="Name">1 to 64 letters, digits, `.`, `_` or `-`, starting with a letter or digit. Also the machine's name.</param>
/// <param name="ReadOnly">Whether every endpoint that can change something refuses it.</param>
/// <param name="ExpiresInSeconds">How long it lives; 90 days when left out.</param>
public sealed record CreateAccessTokenRequest(string? Name, bool ReadOnly = false, long? ExpiresInSeconds = null);

/// <summary>An access token, without its value.</summary>
/// <param name="Id">Its id, to revoke it by.</param>
/// <param name="Name">Its name.</param>
/// <param name="ReadOnly">Whether it can only read.</param>
/// <param name="MachineId">The machine its clients report as.</param>
/// <param name="CreatedAt">When it was created.</param>
/// <param name="ExpiresAt">When it stops being accepted.</param>
public sealed record AccessTokenResponse(Guid Id, string Name, bool ReadOnly, Guid MachineId, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt)
{
    internal static AccessTokenResponse From(AccessToken t) => new(t.Id, t.Name, t.ReadOnly, t.MachineId, t.CreatedAt, t.ExpiresAt);
}

/// <summary>A token just created.</summary>
/// <param name="AccessToken">The token.</param>
/// <param name="Value">What to send as the bearer token. Not shown again.</param>
public sealed record CreatedAccessTokenResponse(AccessTokenResponse AccessToken, string Value);

/// <summary>The token a request was sent with.</summary>
/// <param name="AccessToken">The token.</param>
/// <param name="Login">The login of the user it acts as.</param>
public sealed record CurrentAccessTokenResponse(AccessTokenResponse AccessToken, string Login);
