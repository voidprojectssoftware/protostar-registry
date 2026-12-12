using System.ComponentModel;
using System.Security.Claims;
using OpenIddict.Abstractions;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Skills;
using static OpenIddict.Abstractions.OpenIddictConstants;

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
        if (!TryGetOwner(user, out var ownerId) || !await service.OwnerExistsAsync(ownerId, cancellationToken))
            return Results.Unauthorized();

        // Bounded before it becomes a TimeSpan, which overflows on a large number of seconds.
        var lifetime = request.ExpiresInSeconds is { } seconds
            ? TimeSpan.FromSeconds(Math.Clamp(seconds, 0, (long)AccessToken.MaxLifetime.TotalSeconds + 1))
            : AccessToken.DefaultLifetime;
        if ((AccessToken.NameProblem(request.Name) ?? AccessToken.LifetimeProblem(lifetime)) is { } problem)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: problem);

        if (await service.CreateAsync(ownerId, request.Name!, request.ReadOnly, lifetime, cancellationToken) is not { } created)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                type: AccessTokenProblemTypes.NameTaken,
                title: $"You already have an access token named '{request.Name}'. Revoke it first, or choose another name.");
        }

        response.Headers.CacheControl = "no-store";
        return Results.Created((string?)null, new CreatedAccessTokenResponse(AccessTokenResponse.From(created.Token), created.Secret.Value));
    }

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, AccessTokenService service, CancellationToken cancellationToken)
    {
        if (!TryGetOwner(user, out var ownerId))
            return Results.Unauthorized();
        return Results.Ok((await service.ListAsync(ownerId, cancellationToken)).Select(AccessTokenResponse.From).ToArray());
    }

    private static async Task<IResult> RevokeAsync(
        [Description("The token's id, as the list shows it.")] Guid id,
        ClaimsPrincipal user, AccessTokenService service, CancellationToken cancellationToken)
    {
        if (!TryGetOwner(user, out var ownerId))
            return Results.Unauthorized();
        return await service.RevokeAsync(ownerId, id, cancellationToken)
            ? Results.NoContent()
            : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "You have no such access token.");
    }

    private static async Task<IResult> DescribeAsync(ClaimsPrincipal user, AccessTokenService service, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(user.GetClaim(AccessTokenHandler.TokenIdClaim), out var id))
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "This request was not sent with an access token.");
        var (token, login) = await service.DescribeAsync(id, cancellationToken);
        return Results.Ok(new CurrentAccessTokenResponse(AccessTokenResponse.From(token), login));
    }

    private static bool TryGetOwner(ClaimsPrincipal user, out Guid ownerId) =>
        Guid.TryParse(user.GetClaim(Claims.Subject), out ownerId);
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
