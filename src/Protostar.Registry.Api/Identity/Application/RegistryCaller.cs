using System.Security.Claims;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Protostar.Registry.Api.Identity;

/// <summary>Who is calling the registry: the user, the machine when the credential names one, and whether it may only read.</summary>
/// <remarks>
/// Every face of the registry (the HTTP endpoints today, MCP tools next, ADR 0007) builds one from its principal with
/// <see cref="From"/> and hands it to an application service, so no service reads a claim and no face decides who the caller is
/// in its own way.
/// </remarks>
/// <param name="UserId">The user the request acts as: every resource a service reads or changes is this user's.</param>
/// <param name="MachineId">The machine an access token reports as (ADR 0006), or the one a browser sign-in for <c>/mcp</c> that may write acts as (<see cref="Sessions.Machine.IdForClient"/>), unless a request to <c>/mcp</c> names one of its user's machines in <c>Protostar-Machine</c> (<see cref="Mcp.McpMachine"/>); <c>null</c> for the CLI's sign-in, which names its machine per request.</param>
/// <param name="ReadOnly">Whether the credential is a read-only access token.</param>
/// <param name="AccessTokenId">The access token the request was sent with; <c>null</c> for a signed-in client.</param>
public sealed record RegistryCaller(Guid UserId, Guid? MachineId, bool ReadOnly, Guid? AccessTokenId)
{
    /// <summary>The raw <c>Protostar-Provenance</c> header a push came with (ADR 0012); <c>null</c> when it had none.</summary>
    /// <remarks>Read by the service that stores a version (<see cref="Common.PushProvenance"/>), never trusted for access.</remarks>
    public string? ProvenanceHeader { get; init; }

    /// <summary>The caller <paramref name="user"/> describes, carrying the push's <paramref name="provenanceHeader"/>; <c>null</c> when it names no user.</summary>
    public static RegistryCaller? From(ClaimsPrincipal user, string? provenanceHeader) =>
        From(user) is { } caller ? caller with { ProvenanceHeader = provenanceHeader } : null;

    /// <summary>The claim an access token's principal carries its machine id in.</summary>
    internal const string MachineIdClaim = "machine_id";

    /// <summary>The caller <paramref name="user"/> describes, or <c>null</c> when it names no user.</summary>
    public static RegistryCaller? From(ClaimsPrincipal user)
    {
        if (!Guid.TryParse(user.GetClaim(Claims.Subject), out var userId))
            return null;

        Guid? machineId = Guid.TryParse(user.GetClaim(MachineIdClaim), out var machine) ? machine : null;
        Guid? tokenId = Guid.TryParse(user.GetClaim(AccessTokenHandler.TokenIdClaim), out var token) ? token : null;
        var readOnly = !user.HasScope(RegistryAuthorization.FullScope) && user.HasScope(RegistryAuthorization.ReadScope);
        return new RegistryCaller(userId, machineId, readOnly, tokenId);
    }
}
