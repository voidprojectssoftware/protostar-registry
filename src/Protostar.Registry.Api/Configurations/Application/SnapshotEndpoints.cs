using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using OpenIddict.Abstractions;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Sessions;
using Protostar.Registry.Api.Skills;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Protostar.Registry.Api.Configurations;

/// <summary>The machine snapshots API: back up one machine's harness setup, list them, read one, delete one (ADR 0004).</summary>
/// <remarks>Every endpoint acts on the caller's own data only. The handlers stay thin; <see cref="SnapshotService"/> does the work.</remarks>
public static class SnapshotEndpoints
{
    /// <summary>The harness a read or delete means when it names none.</summary>
    public const string DefaultHarness = "claude-code";

    // The largest document, its files as base64 (4/3 of their bytes), and the JSON around them.
    private const long UploadMaxBytes = (ConfigurationSizePolicy.MaxDocumentBytes * 4 / 3) + (1024 * 1024);

    private static readonly string PushDescription =
        $$"""
        Records `document` as the snapshot of the caller's registered machine `machineId`: what that machine's harness setup is
        now. The document is `format` {{ConfigurationDocument.CurrentFormat}}, a `harness` and `entries`, each a `key`, a `kind`
        (one of {{string.Join(", ", ConfigurationDocument.KindPrefixes.Select(k => $"`{k.Key}` keyed `{k.Value}...`"))}}) and a
        `value`; a file entry carries its bytes as base64 `content` and may say `executable`. A value the client held back is
        `{"heldBack": true}` in place of the value, so its name survives.

        Returns 201 with the new `version` when the document differs from the current one, or 200 `unchanged` when the entries
        are the same (the order they are sent in does not matter). There is no base version: only this machine writes its snapshot.

        Never stored: an `env` entry's value, an MCP server's `env` or `headers` values, and any string or file the registry's
        secret patterns flag. Each is refused with 400 and problem `type` `{{ConfigurationProblemTypes.Secret}}`, whose
        `secrets` name each entry `key` and pattern `type`, never the value. A file over
        {{ConfigurationSizePolicy.MaxFileBytes / 1024}} KiB or a document over {{ConfigurationSizePolicy.MaxDocumentBytes / (1024 * 1024)}} MiB
        is refused with 413. A 400 with problem `type` `{{SessionProblemTypes.UnknownMachine}}` means `machineId` is not registered.
        """;

    public static void MapSnapshotEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/v1/snapshots")
            .RequireAuthorization(SkillEndpoints.Policy)
            .WithTags(ApiTags.Configurations);

        group.MapPost("", PushAsync)
            .WithName("PushSnapshot")
            .WithSummary("Back up this machine's harness setup")
            .WithDescription(PushDescription)
            .WithMetadata(new RequestSizeLimitAttribute(UploadMaxBytes))
            .Produces<SnapshotPushResponse>(StatusCodes.Status201Created)
            .Produces<SnapshotPushResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge);

        group.MapGet("", ListAsync)
            .AllowReadOnlyTokens()
            .WithName("ListSnapshots")
            .WithSummary("List my machines' snapshots")
            .WithDescription(
                "Lists the caller's snapshots, one per machine and harness, each with the machine's name and operating system and " +
                "its current `version`, `documentHash` (uppercase hex SHA-256 of the canonical document), `entries`, `size` in bytes " +
                "with files, and `pushedAt`.")
            .Produces<SnapshotListResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapGet("/{machineId:guid}/content", GetContentAsync)
            .AllowReadOnlyTokens()
            .WithName("GetSnapshotContent")
            .WithSummary("Read a machine's snapshot")
            .WithDescription(
                $"Returns one version of the caller's snapshot of the machine, `harness` defaulting to `{DefaultHarness}` and " +
                "`version` to the current one. `document` has its entries sorted by key, and each file entry carries its bytes as " +
                "base64 `content`, besides `sha256` and `size`. Held-back values are `{\"heldBack\": true}`. With `redacted=true` every " +
                "string value and file is passed through the secret patterns, so a value matching a pattern added since it was " +
                "pushed reads as a marker such as `[redacted:github-token]`; agents and people read it so. 404 with problem `type` " +
                $"`{ConfigurationProblemTypes.UnknownSnapshot}` when the caller has no such snapshot or version.")
            .Produces<SnapshotContentResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapDelete("/{machineId:guid}", DeleteAsync)
            .WithName("DeleteSnapshot")
            .WithSummary("Delete a machine's snapshot")
            .WithDescription(
                $"Deletes the caller's snapshot of the machine for `harness` (default `{DefaultHarness}`) with every version. " +
                "Unrecoverable. The machine stays registered, and its next push starts again at version 1. Returns 204, or 404 " +
                $"with problem `type` `{ConfigurationProblemTypes.UnknownSnapshot}`.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> PushAsync(SnapshotPushRequest request, ClaimsPrincipal user, SnapshotService snapshots, CancellationToken cancellationToken)
    {
        if (!TryGetOwner(user, out var ownerId))
            return Results.Unauthorized();
        if (request.MachineId is not { } machineId || machineId == Guid.Empty)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "machineId must be the pushing machine's id, a GUID.");

        var result = await snapshots.PushAsync(ownerId, machineId, request.Harness, request.Document, cancellationToken);
        if (result.Error is null)
        {
            var response = new SnapshotPushResponse(
                result.Created ? "created" : "unchanged", machineId, result.Document!.Harness, result.Version!.Value, result.Document.Hash.Value,
                result.Document.EntryCount);
            return result.Created ? Results.Created($"/v1/snapshots/{machineId}/content", response) : Results.Ok(response);
        }

        return result switch
        {
            { Error: SnapshotPushError.UnknownMachine } =>
                Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message, type: SessionProblemTypes.UnknownMachine),
            { Refusal: ConfigurationDocumentRefusal.Secret } => Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: result.Message,
                type: ConfigurationProblemTypes.Secret,
                extensions: new Dictionary<string, object?> { ["secrets"] = result.Secrets.Select(s => new { key = s.Key, type = s.Type }).ToArray() }),
            { Refusal: ConfigurationDocumentRefusal.TooLarge } =>
                Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: result.Message, type: ConfigurationProblemTypes.TooLarge),
            _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message, type: ConfigurationProblemTypes.Invalid),
        };
    }

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, SnapshotService snapshots, CancellationToken cancellationToken)
    {
        if (!TryGetOwner(user, out var ownerId))
            return Results.Unauthorized();

        var list = await snapshots.ListAsync(ownerId, cancellationToken);
        return Results.Ok(new SnapshotListResponse(list
            .Select(s => new SnapshotListItem(s.MachineId, s.MachineName, s.OperatingSystem, s.Harness, s.Version, s.DocumentHash, s.Entries, s.Size, s.PushedAt))
            .ToArray()));
    }

    private static async Task<IResult> GetContentAsync(
        Guid machineId,
        [FromQuery] string? harness,
        [FromQuery] int? version,
        [FromQuery] bool? redacted,
        ClaimsPrincipal user,
        SnapshotService snapshots,
        CancellationToken cancellationToken)
    {
        if (!TryGetOwner(user, out var ownerId))
            return Results.Unauthorized();

        var content = await snapshots.GetContentAsync(ownerId, machineId, harness ?? DefaultHarness, version, redacted ?? false, cancellationToken);
        if (content is null)
        {
            var what = version is { } v ? $"version {v} of a snapshot" : "snapshot";
            return Results.Problem(
                statusCode: StatusCodes.Status404NotFound, title: $"You have no {what} of machine {machineId} for {harness ?? DefaultHarness}.",
                type: ConfigurationProblemTypes.UnknownSnapshot);
        }

        return Results.Ok(new SnapshotContentResponse(
            content.MachineId, content.MachineName, content.OperatingSystem, content.Harness, content.Version, content.DocumentHash, content.PushedAt,
            content.Redacted, content.Document));
    }

    private static async Task<IResult> DeleteAsync(
        Guid machineId, [FromQuery] string? harness, ClaimsPrincipal user, SnapshotService snapshots, CancellationToken cancellationToken)
    {
        if (!TryGetOwner(user, out var ownerId))
            return Results.Unauthorized();

        return await snapshots.DeleteAsync(ownerId, machineId, harness ?? DefaultHarness, cancellationToken)
            ? Results.NoContent()
            : Results.Problem(
                statusCode: StatusCodes.Status404NotFound, title: $"You have no snapshot of machine {machineId} for {harness ?? DefaultHarness}.",
                type: ConfigurationProblemTypes.UnknownSnapshot);
    }

    private static bool TryGetOwner(ClaimsPrincipal user, out Guid ownerId) =>
        Guid.TryParse(user.GetClaim(Claims.Subject), out ownerId);
}

/// <summary>Problem <c>type</c> URIs for configuration refusals; clients branch on these, never on the title.</summary>
public static class ConfigurationProblemTypes
{
    /// <summary>A document held a value that is never stored (400); <c>secrets</c> lists each entry <c>key</c> and pattern <c>type</c>.</summary>
    public const string Secret = "https://protostar.dev/problems/configuration-secret";

    /// <summary>A document does not follow its format (400).</summary>
    public const string Invalid = "https://protostar.dev/problems/invalid-configuration";

    /// <summary>A file or the whole document is over the size limits (413).</summary>
    public const string TooLarge = "https://protostar.dev/problems/configuration-too-large";

    /// <summary>A read or delete named a snapshot, or a version of one, the caller does not have (404).</summary>
    public const string UnknownSnapshot = "https://protostar.dev/problems/unknown-snapshot";
}

/// <summary>The JSON body of a snapshot push.</summary>
/// <param name="MachineId">The pushing machine, registered with <c>PUT /v1/machines/{machineId}</c>.</param>
/// <param name="Harness">The harness; optional, and when given it must match the document's.</param>
/// <param name="Document">The configuration document.</param>
public sealed record SnapshotPushRequest(Guid? MachineId, string? Harness, JsonNode? Document);

/// <summary>The JSON shape returned for a push: <c>created</c> or <c>unchanged</c>, and the version now current.</summary>
public sealed record SnapshotPushResponse(string Status, Guid MachineId, string Harness, int Version, string DocumentHash, int Entries);

/// <summary>The JSON shape returned by the list endpoint.</summary>
public sealed record SnapshotListResponse(IReadOnlyList<SnapshotListItem> Snapshots);

/// <summary>One snapshot in <see cref="SnapshotListResponse"/>, described by its current version.</summary>
public sealed record SnapshotListItem(
    Guid MachineId, string MachineName, string OperatingSystem, string Harness, int Version, string DocumentHash, int Entries, long Size, DateTimeOffset PushedAt);

/// <summary>The JSON shape returned when reading a snapshot version.</summary>
public sealed record SnapshotContentResponse(
    Guid MachineId, string MachineName, string OperatingSystem, string Harness, int Version, string DocumentHash, DateTimeOffset PushedAt, bool Redacted,
    JsonObject Document);
