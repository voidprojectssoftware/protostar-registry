using System.Security.Claims;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Sync;

/// <summary>The sync state API: how local copies of skills and agents stand against the registry (registry#132, ADR 0007).</summary>
public static class SyncStateEndpoints
{
    private static readonly string Description =
        $"""
        Answers, for each local copy named in `items` (up to {SyncStateService.MaxItems}, skills and agents mixed), how it stands against the
        caller's registry, so a client keeps no copy of the rules. A copy is its `kind` (`skill` or `agent`), the `name` and `projectId` (none for a
        global skill or personal agent) it last synced as, `baseVersion` (the version it last synced; 0 or none when it never synced one), and
        `contentHash`: SHA-256 as uppercase or lowercase hex, for an agent over the file's bytes, for a skill over each file's
        `<path>\n<UPPERCASE hex sha256>\n`, files ordered by path (ordinal), as `GET /v1/skills` lists it. `folderProjectId` is the project the
        copy's folder belongs to now, when a link or unlink may have moved it since it synced.

        Each answer repeats the copy and gives `state`: `upToDate`, `updateAvailable` (unedited since `baseVersion`, which is no longer
        current), `edited` (changed since a version that is still current, or never synced), `stale` (changed here and in the registry since
        `baseVersion`; a push would be refused), `removed` (deleted, or renamed to `renamedTo`, at `lastVersion`), `replaced` (a new item took the
        name after the one it synced from was removed), `movedToProject` (a link took it to `movedTo`), `copyOfRemoved` (never synced, but its
        content is `copyOfVersion` of a removed item) or `notInRegistry`. `edited` says whether the copy differs from the version it synced (null
        when unknown). A copy that is the version it synced with its manifest's `name` set to the item's current name counts as unedited.
        `current` describes the item the answer is about (the item in the copy's scope, or where it moved). With `folderProjectId`, `leftBehind`
        says what becomes of the copy in that folder: `stillLinked`, `changedHere`, `folderHasOwn` (the folder's project has an item of that name,
        ignoring case), `goneFromProject` or `removed`.

        Only the caller's own items are consulted: a copy naming anything else is `notInRegistry`. Read-only tokens may ask.
        """;

    public static void MapSyncStateEndpoints(this WebApplication app)
    {
        app.MapPost("/v1/sync-state", StateAsync)
            .RequireAuthorization(SkillEndpoints.Policy)
            .DisableAntiforgery()
            .AllowReadOnlyTokens()
            .WithTags(ApiTags.Sync)
            .WithName("GetSyncState")
            .WithSummary("Ask how local copies stand against the registry")
            .WithDescription(Description)
            .Produces<SyncStateResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized);
    }

    private static async Task<IResult> StateAsync(SyncStateRequest? request, ClaimsPrincipal user, SyncStateService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();
        var result = await service.StateAsync(caller, request, cancellationToken);
        return result.Answers is { } answers
            ? Results.Ok(new SyncStateResponse(answers))
            : Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Error);
    }
}

/// <summary>The kind of item a copy is.</summary>
public enum SyncItemKind
{
    /// <summary>A skill.</summary>
    Skill,

    /// <summary>A custom agent.</summary>
    Agent,
}

/// <summary>The local copies to ask about.</summary>
/// <param name="Items">At least one.</param>
public sealed record SyncStateRequest(IReadOnlyList<SyncStateCopyRequest?>? Items);

/// <summary>One local copy, as the client's records describe it.</summary>
/// <param name="Kind">`skill` or `agent`.</param>
/// <param name="Name">The name it last synced as.</param>
/// <param name="ProjectId">The project it last synced in; none for a global skill or personal agent.</param>
/// <param name="BaseVersion">The version it last synced; 0 or none when it never synced one.</param>
/// <param name="ContentHash">Its content hash as the registry computes it, 64 hex digits.</param>
/// <param name="FolderProjectId">The project its folder belongs to now, when that may differ from <paramref name="ProjectId"/>.</param>
public sealed record SyncStateCopyRequest(
    SyncItemKind? Kind, string? Name, Guid? ProjectId, int? BaseVersion, string? ContentHash, Guid? FolderProjectId = null);

/// <summary>The answers, one per copy asked about, in the order asked.</summary>
public sealed record SyncStateResponse(IReadOnlyList<SyncStateAnswer> Items);

/// <summary>How one copy stands against the registry.</summary>
/// <param name="Kind">The copy's kind, as asked.</param>
/// <param name="Name">The copy's name, as asked.</param>
/// <param name="ProjectId">The copy's project, as asked.</param>
/// <param name="BaseVersion">The copy's base version, as asked.</param>
/// <param name="State">The relation.</param>
/// <param name="Edited">Whether the copy differs from the version it synced; null when unknown.</param>
/// <param name="Current">The item the answer is about; null when there is none.</param>
/// <param name="MovedTo">For `movedToProject`: the project the item is in now.</param>
/// <param name="LastVersion">For `removed`, `replaced` and `copyOfRemoved`: the removed item's last version.</param>
/// <param name="RenamedTo">For `removed` and `copyOfRemoved`: the removed item's name now, when it was renamed.</param>
/// <param name="CopyOfVersion">For `copyOfRemoved`: the removed version the copy's content is.</param>
/// <param name="LeftBehind">With `folderProjectId`: what becomes of the copy in that folder.</param>
public sealed record SyncStateAnswer(
    SyncItemKind Kind, string Name, Guid? ProjectId, int? BaseVersion, SyncStateKind State, bool? Edited, SyncItemCurrent? Current,
    SyncProjectRef? MovedTo, int? LastVersion, string? RenamedTo, int? CopyOfVersion, LeftBehindFate? LeftBehind)
{
    /// <summary>The answer for <paramref name="copy"/> from the domain's <paramref name="answer"/>.</summary>
    public static SyncStateAnswer From(SyncItemKind kind, SyncCopy copy, SyncAnswer answer) => new(
        kind, copy.Name, copy.ProjectId, copy.BaseVersion, answer.State, answer.Edited,
        answer.Line is { } line ? new SyncItemCurrent(line.Id, line.Name, line.ProjectId, line.CurrentVersion, line.CurrentHash, line.FirstVersion) : null,
        answer.State == SyncStateKind.MovedToProject && answer.Line is { ProjectId: { } moved } to ? new SyncProjectRef(moved, to.ProjectName) : null,
        answer.LastVersion, answer.RenamedTo, answer.CopyOfVersion, answer.LeftBehind);
}

/// <summary>The registry's item an answer is about.</summary>
/// <param name="Id">Its id (ADR 0009).</param>
/// <param name="Name">Its name.</param>
/// <param name="ProjectId">Its project; none for a global skill or personal agent.</param>
/// <param name="Version">Its current version.</param>
/// <param name="ContentHash">That version's content hash, uppercase hex.</param>
/// <param name="FirstVersion">Its first version: 1, or above it when it reused a removed item's name.</param>
public sealed record SyncItemCurrent(Guid Id, string Name, Guid? ProjectId, int Version, string ContentHash, int FirstVersion);

/// <summary>A project, by id and display name.</summary>
public sealed record SyncProjectRef(Guid Id, string? Name);
