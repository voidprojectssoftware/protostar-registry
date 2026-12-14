using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Projects;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Agents;

/// <summary>The custom agents API: push one agent, list my agents, download one, and rename or delete one.</summary>
/// <remarks>
/// Shaped like the skills API so a client reuses its code (ADR 0003): the push is <c>multipart/form-data</c> with the
/// same <c>project</c> and <c>baseVersion</c> fields, but exactly one file part, whose filename is the file's path
/// relative to the agents folder. The 409 problems carry the same field names as the skill ones under their own types.
/// There is no bulk push: that exists for skills only because a skill is a folder of parts. An agent is personal unless
/// it belongs to a project (ADR 0002).
/// </remarks>
public static class AgentEndpoints
{
    // The one file plus multipart framing.
    private const long UploadMaxBytes = AgentSizePolicy.MaxFileBytes + (64L * 1024);

    public static void MapAgentEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/v1/agents")
            .RequireAuthorization(SkillEndpoints.Policy)
            .DisableAntiforgery()
            .WithTags(ApiTags.Agents);

        group.MapPost("", PushAsync)
            .WithName("PushAgent")
            .WithSummary("Push one agent")
            .WithDescription(
                "Uploads one custom agent as multipart/form-data with exactly one file part, whose filename is the file's path " +
                "relative to the agents folder (`reviewer.md`, or `review/reviewer.md` in a subfolder). The agent's name is the " +
                "`name` field of its YAML front matter, not its file name; a file without front matter, `name` or `description` " +
                "is refused with 400. An optional `project` field makes it a project agent, exactly as for skills; without it the " +
                "agent is personal. Returns 201 when a new version is stored, or 200 when the file matches the current version " +
                "byte-for-byte. An optional `baseVersion` names the version the copy was last synced from (0 when never): when it " +
                $"is not current and the content differs, the answer is 409 with problem `type` `{AgentProblemTypes.StaleVersion}` " +
                "and `currentVersion`. When the name was deleted or renamed away and no agent has taken it, a `baseVersion` from 1 " +
                $"up to its last version is refused with 409 `{AgentProblemTypes.Deleted}` or `{AgentProblemTypes.Renamed}`, " +
                "carrying `lastVersion` and, for a rename, `renamedTo`. An optional `machineId` names the machine the push comes from " +
                "(for a project agent the `project` field's machine stands in when it is absent); it is kept on a new version so that " +
                "a session's agents credit a version pushed just after the session ended only when that session's machine pushed it.")
            .WithMetadata(new RequestSizeLimitAttribute(UploadMaxBytes))
            .Produces<AgentPushResponse>(StatusCodes.Status201Created)
            .Produces<AgentPushResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge);

        group.MapGet("", ListAsync)
            .AllowReadOnlyTokens()
            .WithName("ListAgents")
            .WithSummary("List my agents")
            .WithDescription(
                "Lists the caller's personal agents, each described by its current version: name, description, path, project, " +
                "version, content hash, push time, size and first version. `includeProjects=true` adds every project's agents; " +
                "`projectId` lists only that project's. `removed` lists, under the same filter, the names deleted or renamed away " +
                "that no agent has taken since: each with its project, `lastVersion`, `renamedTo` (null for a delete), `removedAt`, and " +
                "`versions`: each version the agent had under that name as `{version, contentHash}`, so a client can recognise a copy " +
                "it has no sync record of by its content hash alone (empty for a delete from before these were kept). The content hash is the uppercase hex SHA-256 of the file's bytes alone.")
            .Produces<AgentListResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapGet("/{name}/content", GetContentAsync)
            .AllowReadOnlyTokens()
            .WithName("GetAgentContent")
            .WithSummary("Download an agent version")
            .WithDescription(
                "Returns one version of the caller's agent with its file's bytes (base64 in JSON). Omit `projectId` for the " +
                "personal agent of that name, and `version` for the current version. `path` is the file's path relative to the " +
                "agents folder as it was pushed, with `/` separators, never absolute or containing `..`. `contentHash` is the " +
                "uppercase hex SHA-256 of the stored file, as the list reports it. With `redacted=true` the file is read as UTF-8 " +
                "text with known secrets replaced by markers such as `[redacted:github-token]`, `redacted` is `true`, `size` is the " +
                "redacted size and the content may no longer hash to `contentHash`; a pull uses the default, the stored bytes. " +
                $"404 with problem `type` `{AgentProblemTypes.UnknownAgent}` when the caller has no such agent or version.")
            .Produces<AgentContentResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{name}/versions", GetVersionsAsync)
            .AllowReadOnlyTokens()
            .WithName("ListAgentVersions")
            .WithSummary("List an agent's versions")
            .WithDescription(
                "Lists the versions of the caller's agent, newest first, with what each entry did in `change`: `created` (the first " +
                "version), `edited`, `renamed` (from `from` to `to`; the agent keeps its versions, so `version` is the one current then) or " +
                "`deleted`. A version has `version`, `at` (its push time), `contentHash` (as the list reports it) and `machine` (`id`, and " +
                "`name` when it is one of the caller's registered machines; null when the pushing client did not say). Omit `projectId` " +
                "for the personal agent of that name. Every version with `contentAvailable` can be downloaded by its number. For a name deleted " +
                "and not taken since, `deleted` is true and the history is what the registry kept: the delete, then each version's number " +
                "and content hash with no time, machine or content. Renames are read from the names remembered in `removed`, so a name " +
                "another agent has taken since is no longer listed. 404 when the caller has no agent of that name and never deleted one.")
            .Produces<VersionHistoryResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{name}/rename", RenameAsync)
            .WithName("RenameAgent")
            .WithSummary("Rename an agent")
            .WithDescription(
                "Renames the caller's agent, keeping its id and every version. Omit `projectId` for the personal agent of that " +
                "name. The body is `{\"newName\": \"...\"}`. 409 when the caller already has an agent of that name in the same " +
                "scope. The stored files keep the name they were pushed with. The old name is remembered (see `removed`).")
            .Produces<AgentRenameResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapDelete("/{name}", DeleteAsync)
            .WithName("DeleteAgent")
            .WithSummary("Delete an agent")
            .WithDescription(
                "Deletes the caller's agent with every version. Unrecoverable. Omit `projectId` for the personal agent of that " +
                "name. Returns 204. The name is remembered (see `removed`), so a push from a copy of it is refused.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{name}/delete-preview", PreviewDeleteAsync)
            .AllowReadOnlyTokens()
            .WithName("PreviewDeleteAgent")
            .WithSummary("Say what deleting an agent removes")
            .WithDescription(
                "What `DELETE /v1/agents/{name}` would remove, changing nothing: how many versions go, the current one's size, the " +
                "clusters it leaves, that its name stays reserved, and `confirm`, its full name, which the MCP tool `delete_agent` needs. " +
                "Omit `projectId` for the personal agent of that name.")
            .Produces<AgentDeletePreview>()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    /// <summary>Says what deleting the caller's agent removes.</summary>
    private static async Task<IResult> PreviewDeleteAsync(
        string name,
        [FromQuery] Guid? projectId,
        ClaimsPrincipal user,
        AgentDeleteService deletes,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var step = await deletes.PreviewAsync(caller, name, projectId?.ToString(), personal: projectId is null, cancellationToken);
        return DeletePreviewResults.From(
            step, find => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: find.Message, type: AgentProblemTypes.UnknownAgent),
            AgentProblemTypes.UnknownAgent);
    }

    private static async Task<IResult> PushAsync(
        IFormFileCollection files,
        [FromForm] string? project,
        [FromForm] string? baseVersion,
        [FromForm] string? machineId,
        ClaimsPrincipal user,
        AgentPushService pushService,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var uploads = new List<AgentFileUpload>(files.Count);
        foreach (var file in files)
        {
            using var buffer = new MemoryStream();
            await using (var stream = file.OpenReadStream())
                await stream.CopyToAsync(buffer, cancellationToken);
            uploads.Add(new AgentFileUpload(!string.IsNullOrWhiteSpace(file.FileName) ? file.FileName : file.Name, buffer.ToArray()));
        }

        var result = await pushService.PushAsync(caller, new PushFields(project, baseVersion, machineId), uploads, cancellationToken);
        return result.Status switch
        {
            AgentPushStatus.Created => Results.Created($"/v1/agents/{Uri.EscapeDataString(result.Name!)}", ToResponse(result)),
            AgentPushStatus.Unchanged => Results.Ok(ToResponse(result)),
            _ => Failure(result),
        };
    }

    private static async Task<IResult> ListAsync(
        [FromQuery] bool? includeProjects,
        [FromQuery] Guid? projectId,
        ClaimsPrincipal user,
        AgentQueryService queries,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var filter = new AgentListFilter(includeProjects ?? false, projectId);
        var agents = await queries.ListAsync(caller, filter, cancellationToken);
        var removed = await queries.ListRemovedAsync(caller, filter, cancellationToken);
        return Results.Ok(new AgentListResponse(
            agents.Select(a => new AgentListItem(
                a.Name, a.Description, a.Path, a.Version, a.ContentHash, a.UpdatedAt, a.Size, a.ProjectId, a.ProjectName, a.FirstVersion)).ToArray(),
            removed.Select(r => new AgentRemovedItem(
                r.Name, r.ProjectId, r.LastVersion, r.RenamedTo, r.RemovedAt, r.Versions.Select(v => new AgentRemovedVersionItem(v.Number, v.ContentHash)).ToArray())).ToArray()));
    }

    private static async Task<IResult> GetContentAsync(
        string name,
        [FromQuery] int? version,
        [FromQuery] Guid? projectId,
        [FromQuery] bool? redacted,
        ClaimsPrincipal user,
        AgentQueryService queries,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var content = await queries.GetContentAsync(caller, projectId, name, version, redacted ?? false, cancellationToken);
        if (content is null)
        {
            var agent = projectId is { } p ? $"agent '{name}' in project {p}" : $"personal agent '{name}'";
            var what = version is { } v ? $"version {v} of {agent}" : agent;
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: $"You have no {what}.", type: AgentProblemTypes.UnknownAgent);
        }

        return Results.Ok(new AgentContentResponse(
            content.Name, content.ProjectId, content.Version, content.Description, content.Path, content.ContentHash, content.PushedAt,
            content.Redacted, content.Size, content.Content));
    }

    private static async Task<IResult> GetVersionsAsync(
        string name, [FromQuery] Guid? projectId, ClaimsPrincipal user, AgentQueryService queries, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var history = await queries.GetHistoryAsync(caller, projectId, name, cancellationToken);
        if (history is null)
        {
            var agent = projectId is { } p ? $"agent '{name}' in project {p}" : $"personal agent '{name}'";
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: $"You have no {agent}.", type: AgentProblemTypes.UnknownAgent);
        }

        return Results.Ok(VersionHistoryResponse.From(history));
    }

    private static async Task<IResult> RenameAsync(
        string name, [FromQuery] Guid? projectId, AgentRenameRequest request, ClaimsPrincipal user, AgentChangeService changes, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await changes.RenameAsync(caller, projectId, name, request.NewName ?? "", cancellationToken);
        return result.Error is null ? Results.Ok(new AgentRenameResponse(name, result.Name!, projectId)) : ChangeFailure(result);
    }

    private static async Task<IResult> DeleteAsync(
        string name, [FromQuery] Guid? projectId, ClaimsPrincipal user, AgentChangeService changes, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await changes.DeleteAsync(caller, projectId, name, cancellationToken);
        return result.Error is null ? Results.NoContent() : ChangeFailure(result);
    }

    private static IResult ChangeFailure(AgentChangeResult result) => Results.Problem(
        statusCode: result.Error switch
        {
            AgentChangeError.NotFound => StatusCodes.Status404NotFound,
            AgentChangeError.NameTaken => StatusCodes.Status409Conflict,
            _ => StatusCodes.Status400BadRequest,
        },
        title: result.Message);

    private static IResult Failure(AgentPushResult result)
    {
        if (result.Error == AgentPushError.StaleVersion)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: result.Message,
                type: AgentProblemTypes.StaleVersion,
                extensions: new Dictionary<string, object?> { ["currentVersion"] = result.CurrentVersion, ["projectId"] = result.Project?.ProjectId });
        }

        if (result.Error == AgentPushError.Removed)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: result.Message,
                type: result.RenamedTo is null ? AgentProblemTypes.Deleted : AgentProblemTypes.Renamed,
                extensions: new Dictionary<string, object?>
                {
                    ["lastVersion"] = result.LastVersion,
                    ["renamedTo"] = result.RenamedTo,
                    ["projectId"] = result.Project?.ProjectId,
                });
        }

        var status = result.Error switch
        {
            AgentPushError.UnknownCreator => StatusCodes.Status401Unauthorized,
            AgentPushError.NotCreator => StatusCodes.Status403Forbidden,
            AgentPushError.TooLarge => StatusCodes.Status413PayloadTooLarge,
            _ => StatusCodes.Status400BadRequest,
        };
        return Results.Problem(statusCode: status, title: result.Message);
    }

    private static AgentPushResponse ToResponse(AgentPushResult result) => new(
        result.Status.ToString().ToLowerInvariant(), result.Name, result.Version, result.AgentId, result.VersionId, result.Path,
        result.Project?.ProjectId, result.Project?.Name);
}

/// <summary>Problem <c>type</c> URIs that identify an agent push refusal; clients branch on these, never on the title.</summary>
public static class AgentProblemTypes
{
    /// <summary>A push named a base version that is not the agent's current version (409); carries <c>currentVersion</c> and <c>projectId</c>.</summary>
    public const string StaleVersion = "https://protostar.dev/problems/stale-agent-version";

    /// <summary>A push came from a copy of an agent deleted since it synced (409); carries <c>lastVersion</c> and <c>projectId</c>.</summary>
    public const string Deleted = "https://protostar.dev/problems/agent-deleted";

    /// <summary>A push came from a copy of an agent renamed since it synced (409); carries <c>lastVersion</c>, <c>renamedTo</c> and <c>projectId</c>.</summary>
    public const string Renamed = "https://protostar.dev/problems/agent-renamed";

    /// <summary>A download named an agent, or a version of one, the caller does not have (404).</summary>
    /// <remarks>Tells a missing agent apart from a registry without the route, which answers a bare 404.</remarks>
    public const string UnknownAgent = "https://protostar.dev/problems/unknown-agent";

    /// <summary>A name is both a personal and a project agent, or in several projects, and nothing said which (status <c>409</c>); carries <c>agents</c>.</summary>
    public const string AmbiguousAgent = "https://protostar.dev/problems/ambiguous-agent";

    /// <summary>A create or rename named an agent that exists in that scope (status <c>409</c>).</summary>
    public const string NameTaken = "https://protostar.dev/problems/agent-name-taken";
}

/// <summary>The JSON shape returned for a pushed agent.</summary>
/// <remarks><c>ProjectId</c> and <c>ProjectName</c> are null for a personal agent. <c>Path</c> is the current version's.</remarks>
public sealed record AgentPushResponse(
    string Status, string? Name, int? Version, Guid? AgentId, Guid? VersionId, string? Path, Guid? ProjectId, string? ProjectName);

/// <summary>The JSON shape returned by the list endpoint.</summary>
public sealed record AgentListResponse(IReadOnlyList<AgentListItem> Agents, IReadOnlyList<AgentRemovedItem> Removed);

/// <summary>One agent in <see cref="AgentListResponse"/>, described by its current version.</summary>
public sealed record AgentListItem(
    string Name, string Description, string Path, int Version, string ContentHash, DateTimeOffset UpdatedAt, long Size,
    Guid? ProjectId, string? ProjectName, int FirstVersion);

/// <summary>One name in <see cref="AgentListResponse.Removed"/>: deleted, or renamed to <c>RenamedTo</c>.</summary>
/// <remarks><c>Versions</c> lists each version's content hash under this name; clients from before it ignore it.</remarks>
public sealed record AgentRemovedItem(
    string Name, Guid? ProjectId, int LastVersion, string? RenamedTo, DateTimeOffset RemovedAt, IReadOnlyList<AgentRemovedVersionItem> Versions);

/// <summary>One version in <see cref="AgentRemovedItem.Versions"/>: its number and content hash, as the list reports an agent's.</summary>
public sealed record AgentRemovedVersionItem(int Version, string ContentHash);

/// <summary>The JSON shape returned when downloading an agent version; <c>Content</c> is base64 in JSON.</summary>
/// <remarks><c>ProjectId</c> is null for a personal agent. See <see cref="AgentVersionContent"/> for each field.</remarks>
public sealed record AgentContentResponse(
    string Name, Guid? ProjectId, int Version, string Description, string Path, string ContentHash, DateTimeOffset PushedAt,
    bool Redacted, long Size, byte[] Content);

/// <summary>The JSON body of a rename.</summary>
public sealed record AgentRenameRequest(string? NewName);

/// <summary>The JSON shape returned by a rename: the name before and after, and the project.</summary>
public sealed record AgentRenameResponse(string OldName, string Name, Guid? ProjectId);
