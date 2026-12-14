using System.ComponentModel;
using System.Security.Claims;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>The clients a user approved on the consent page: list them and revoke one, over the API (#135).</summary>
/// <remarks>Like access tokens, these are the account's own business: a signed-in client may manage them, an access token may not.</remarks>
public static class ClientConsentEndpoints
{
    public static void MapClientConsentEndpoints(this WebApplication app)
    {
        var consents = app.MapGroup("/v1/client-consents").DisableAntiforgery().WithTags(ApiTags.AccessTokens);

        consents.MapGet("", ListAsync)
            .RequireAuthorization(RegistryAuthorization.SignedInPolicy)
            .WithName("ListClientConsents")
            .WithSummary("List the clients I approved")
            .WithDescription(
                "The clients the registry did not seed (such as claude.ai) that you approved on the consent page and have not " +
                "revoked, newest first, with every scope approved. The same list is a page at `/client-consents`.")
            .Produces<ClientConsentResponse[]>()
            .ProducesProblem(StatusCodes.Status403Forbidden);
        consents.MapDelete("/{id}", RevokeAsync)
            .RequireAuthorization(RegistryAuthorization.SignedInPolicy)
            .WithName("RevokeClientConsent")
            .WithSummary("Revoke a client I approved")
            .WithDescription(
                "Revokes your approval and every token issued under it: the client's next request to `/mcp` is refused, it cannot " +
                "refresh, and its next sign-in shows the consent page again.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, ClientConsentService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        return Results.Ok((await service.ListAsync(caller, cancellationToken)).Select(ClientConsentResponse.From).ToArray());
    }

    private static async Task<IResult> RevokeAsync(
        [Description("The client's id, as the list shows it.")] string id,
        ClaimsPrincipal user, ClientConsentService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        return await service.RevokeAsync(caller, id, cancellationToken)
            ? Results.NoContent()
            : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "You have not approved such a client.");
    }
}

/// <summary>A client you approved.</summary>
/// <param name="Id">Its id here, to revoke it by.</param>
/// <param name="ClientId">Its client id: the URL of its metadata document.</param>
/// <param name="Name">The name it gives itself. Its own claim, not checked.</param>
/// <param name="Host">The host of its client id: who it is, as far as anyone can check.</param>
/// <param name="Scopes">Every scope you approved for it.</param>
/// <param name="ApprovedAt">When you last approved it.</param>
public sealed record ClientConsentResponse(string Id, string ClientId, string Name, string Host, IReadOnlyList<string> Scopes, DateTimeOffset? ApprovedAt)
{
    internal static ClientConsentResponse From(ClientConsentView v) => new(v.Id, v.ClientId, v.Name, v.Host, v.Scopes, v.ApprovedAt);
}
