using System.ComponentModel;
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

    // The routes that name one agent by name predate ADR 0009, under which one resource is /v1/<resources>/{id}.
    private const string ByNameDeprecation =
        "One agent is addressed by its id (ADR 0009): `GET /v1/agents/{id}` (with `content=true` for its file), " +
        "`POST /v1/agents/{id}/rename` and `DELETE /v1/agents/{id}`; the list gives every agent's `id`. This route keeps working until a new API major.";

    // registry#181: a rename that also sets the file's name: line, asked for per request so an older client keeps its answer.
    private const string RewriteNameHelp =
        "With `\"rewriteName\": true` (capability `rename-rewrites-name`) the registry also stores the current version with its " +
        "`name:` line set to the new name, as the next version, in the same transaction, and the answer adds `version` (the current " +
        "version after) and `nameRewritten` (whether that version was stored: false when the file has no `name:` line or already says it). " +
        "The version keeps its `path`. With it, renaming to the current name still sets a `name:` line that says another. A push landing " +
        "during it is `409` `stale-agent-version` and nothing changes. Without it the answer is as before, `{oldName, name, projectId, id}`.";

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

        group.MapGet("/lookup", LookupAsync)
            .AllowReadOnlyTokens()
            .WithName("LookupAgent")
            .WithSummary("Find one agent by name, refusing a name that means more than one")
            .WithDescription(
                "Which of the caller's agents `name` means, by the registry's one rule for skills and agents (registry#181), the rule the MCP " +
                "tools use. The name matches exactly. `personal=true` considers the personal agent of that name, `project` (a project, named as " +
                "`POST /v1/projects/lookup` takes it) that project's agent, both together just those two, and neither every agent of that name. Exactly one: " +
                "`200` with the agent as `GET /v1/agents/{id}` describes it. More than one: `409` with problem `type` " +
                $"`{AgentProblemTypes.AmbiguousAgent}` and `candidates`, each `{{id, name, projectId, project, version}}`; the registry never " +
                $"picks one (ADR 0005), so ask again by id. None: `404` with `type` `{AgentProblemTypes.UnknownAgent}` and `candidates`, the " +
                "agents of that name in the scopes not asked (empty when there are none). The MCP tools refuse with the same `type` and " +
                "`candidates`. A `project` that names none of the caller's projects is `404` `unknown-project`, one that matches several and " +
                "names none `409` `ambiguous-project`, each with `candidates` `{id, name, origin}` as the project lookup refuses (registry#200). " +
                "Capabilities `name-lookup` and `name-lookup-project-rule`.")
            .Produces<AgentResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/template", Template)
            .AllowReadOnlyTokens()
            .WithName("GetAgentTemplate")
            .WithSummary("The file a new custom agent starts from")
            .WithDescription(
                "The smallest valid custom agent named `name`, which a client's `create` starts from (registry#181): front matter naming it " +
                "and an empty `description`, as `content`. Where the file goes on a machine, and its file name, are the client's. A name " +
                "that cannot name an agent (blank, or holding `/` or `\\`) is `400`. A name in use or reserved is refused by the create " +
                "itself, not here. Capability `create-templates`.")
            .Produces<AgentTemplateResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapGet("/{id:guid}", GetByIdAsync)
            .AllowReadOnlyTokens()
            .WithName("GetAgent")
            .WithSummary("Read one agent by its id")
            .WithDescription(
                "One of the caller's agents by its id, described by its current version as the list describes it. With `content=true`, " +
                "also `content`: the current version's file, as `GET /v1/agents/{name}/content` returns it; with `version`, that " +
                "version's; with `redacted=true`, redacted. Every agent has an id that never changes while it exists (ADR 0009): a rename " +
                "and a move to another project (a folder linked or unlinked) keep it. A deleted agent's id finds nothing, and a new agent " +
                "that takes a removed name gets an id of its own. A `404` with problem `type` " +
                $"`{AgentProblemTypes.UnknownAgent}` means no agent of yours has that id, or it has no such version.")
            .Produces<AgentResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/rename", RenameByIdAsync)
            .WithName("RenameAgentById")
            .WithSummary("Rename an agent by its id")
            .WithDescription(
                "As `POST /v1/agents/{name}/rename`, for the agent the id names, wherever it is: no `projectId`. The agent keeps its id. " +
                "A value that is not one of your agents' ids is taken as a name, so an agent named like an id is still renamed by its name.")
            .Produces<AgentRenameResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapDelete("/{id:guid}", DeleteByIdAsync)
            .WithName("DeleteAgentById")
            .WithSummary("Delete an agent by its id")
            .WithDescription(
                "As `DELETE /v1/agents/{name}`, for the agent the id names. Returns 204. A value that is not one of your agents' ids is " +
                "taken as a name, so an agent named like an id is still deleted by its name.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{name}/content", GetContentAsync)
            .Deprecated(ByNameDeprecation)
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
                "Lists the versions of the caller's agent, newest first, one entry per version, with what each version did in `change`: " +
                "`created` (the first), `edited`, or `renamed` (the version a rename stored to set the agent's own `name:` line, from " +
                "`from` to `to`). A rename that stored no version, and a delete, are in `events` of the version that was current then, " +
                "each with `change` (`renamed` or `deleted`), `at`, and a rename's `from` and `to`. A version has `version`, `at` (its push " +
                "time), `contentHash` (as the list reports it) and `machine` (`id`, and `name` when it is one of the caller's registered " +
                "machines; null when the pushing client did not say). Omit `projectId` for the personal agent of that name. Every version " +
                "with `contentAvailable` can be downloaded by its number. For a name deleted and not taken since, `deleted` is true, " +
                "`deletedAt` says when, and the versions are what the registry kept: each version's number and content hash with no " +
                "time, machine or content. Renames are read from the names remembered in `removed`, so a name another agent has taken " +
                "since is no longer listed. An old name of a agent renamed and then deleted answers that agent's history, with `name` " +
                "the name it was deleted under (registry#226); an old name of a live agent answers 404. 404 when the caller has no " +
                "agent of that name and never deleted one.")
            .Produces<VersionHistoryResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{name}/rename", RenameAsync)
            .Deprecated(ByNameDeprecation)
            .WithName("RenameAgent")
            .WithSummary("Rename an agent")
            .WithDescription(
                "Renames the caller's agent, keeping its id and every version. Omit `projectId` for the personal agent of that " +
                "name. The body is `{\"newName\": \"...\"}`. 409 when the caller already has an agent of that name in the same " +
                "scope. Without `rewriteName` the stored files keep the name they were pushed with. The old name is remembered (see `removed`). " + RewriteNameHelp)
            .Produces<AgentRenameResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapDelete("/{name}", DeleteAsync)
            .Deprecated(ByNameDeprecation)
            .WithName("DeleteAgent")
            .WithSummary("Delete an agent")
            .WithDescription(
                "Deletes the caller's agent with every version. Unrecoverable. Omit `projectId` for the personal agent of that " +
                "name. Returns 204. The name is remembered (see `removed`), so a push from a copy of it is refused.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}/delete-preview", PreviewDeleteByIdAsync)
            .AllowReadOnlyTokens()
            .WithName("PreviewDeleteAgentById")
            .WithSummary("Say what deleting a agent removes, by its id")
            .WithDescription(
                "As `GET /v1/agents/{name}/delete-preview`, for the agent the id names, wherever it is: what `DELETE /v1/agents/{id}` " +
                "would remove, changing nothing. The answer carries the agent's `id`.")
            .Produces<AgentDeletePreview>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{name}/delete-preview", PreviewDeleteAsync)
            .Deprecated(ByNameDeprecation)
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

    /// <summary>Says what deleting the caller's agent with this id removes.</summary>
    private static async Task<IResult> PreviewDeleteByIdAsync(
        [Description("The agent's id, as the list gives it.")] Guid id,
        ClaimsPrincipal user,
        AgentDeleteService deletes,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var step = await deletes.PreviewAsync(caller, id.ToString(), null, null, false, cancellationToken);
        return DeletePreviewResults.From(
            step, find => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: find.Message, type: AgentProblemTypes.UnknownAgent),
            AgentProblemTypes.UnknownAgent);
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

        var step = await deletes.PreviewAsync(caller, null, name, projectId?.ToString(), personal: projectId is null, cancellationToken);
        return DeletePreviewResults.From(
            step, find => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: find.Message, type: AgentProblemTypes.UnknownAgent),
            AgentProblemTypes.UnknownAgent);
    }

    private static async Task<IResult> PushAsync(
        IFormFileCollection files,
        [FromForm] string? project,
        [FromForm] string? baseVersion,
        [FromForm] string? machineId,
        [FromHeader(Name = ReportedProvenance.Header), Description(ReportedProvenance.HeaderDescription)] string? provenance,
        ClaimsPrincipal user,
        AgentPushService pushService,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user, provenance) is not { } caller)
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
                a.Name, a.Description, a.Path, a.Version, a.ContentHash, a.UpdatedAt, a.Size, a.ProjectId, a.ProjectName, a.FirstVersion, a.Id,
                a.Provenance)).ToArray(),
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

        return Results.Ok(ContentResponse(content));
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

    private static AgentContentResponse ContentResponse(AgentVersionContent content) => new(
        content.Name, content.ProjectId, content.Version, content.Description, content.Path, content.ContentHash, content.PushedAt,
        content.Redacted, content.Size, content.Content, content.Id, content.Provenance);

    private static async Task<IResult> GetByIdAsync(
        [Description("The agent's id, as the list, a push or a rename gives it.")] Guid id,
        [Description("`true` to include the current version's file.")] bool? content,
        [Description("This version's file instead; implies `content`.")] int? version,
        [Description("`true` to redact known secrets from the file.")] bool? redacted,
        ClaimsPrincipal user,
        AgentQueryService queries,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var found = await queries.GetByIdAsync(caller, id, content ?? false, version, redacted ?? false, cancellationToken);
        return found.Agent is { } agent
            ? Results.Ok(AgentResponse.From(agent, found.Content is { } file ? ContentResponse(file) : null))
            : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: found.Missing, type: AgentProblemTypes.UnknownAgent);
    }

    private static async Task<IResult> RenameByIdAsync(
        [Description("The agent's id.")] string id, [FromQuery] Guid? projectId, AgentRenameRequest request,
        [FromHeader(Name = ReportedProvenance.Header), Description(ReportedProvenance.HeaderDescription)] string? provenance,
        ClaimsPrincipal user, AgentChangeService changes,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user, provenance) is not { } caller)
            return Results.Unauthorized();

        var result = await changes.RenameByIdAsync(caller, id, projectId, request.NewName ?? "", cancellationToken, request.RewriteName == true, request.MachineId);
        return result.Error is null ? Results.Ok(RenameResponse(result)) : ChangeFailure(result);
    }

    private static async Task<IResult> DeleteByIdAsync(
        [Description("The agent's id.")] string id, [FromQuery] Guid? projectId, ClaimsPrincipal user, AgentChangeService changes, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await changes.DeleteByIdAsync(caller, id, projectId, cancellationToken);
        return result.Error is null ? Results.NoContent() : ChangeFailure(result);
    }

    // Version and NameRewritten are null, and so left out, unless the rename was asked to rewrite the name: an older client reads the bytes it always did.
    private static AgentRenameResponse RenameResponse(AgentChangeResult result) =>
        new(result.OldName!, result.Name!, result.ProjectId, result.Id!.Value) { Version = result.Version, NameRewritten = result.NameRewritten };

    private static async Task<IResult> RenameAsync(
        string name, [FromQuery] Guid? projectId, AgentRenameRequest request,
        [FromHeader(Name = ReportedProvenance.Header), Description(ReportedProvenance.HeaderDescription)] string? provenance,
        ClaimsPrincipal user, AgentChangeService changes, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user, provenance) is not { } caller)
            return Results.Unauthorized();

        var result = await changes.RenameAsync(caller, projectId, name, request.NewName ?? "", cancellationToken, request.RewriteName == true, request.MachineId);
        return result.Error is null ? Results.Ok(RenameResponse(result)) : ChangeFailure(result);
    }

    private static async Task<IResult> DeleteAsync(
        string name, [FromQuery] Guid? projectId, ClaimsPrincipal user, AgentChangeService changes, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await changes.DeleteAsync(caller, projectId, name, cancellationToken);
        return result.Error is null ? Results.NoContent() : ChangeFailure(result);
    }

    /// <summary>Finds the one agent a name means, or refuses with the candidates.</summary>
    private static async Task<IResult> LookupAsync(
        [Description("The agent's exact name.")] string? name,
        [Description("A project's name or id, or text in its name or origin, by the project rule of `POST /v1/projects/lookup`: consider that project's agent.")] string? project,
        [Description("`true` to consider the personal agent of that name.")] bool? personal,
        ClaimsPrincipal user,
        AgentQueryService queries,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var find = await queries.FindAsync(caller, null, name, project, personal ?? false, cancellationToken);
        return find.Outcome switch
        {
            AgentReadOutcome.Found => Results.Ok(AgentResponse.From(find.Agent!, null)),
            AgentReadOutcome.Invalid => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: find.Message),
            AgentReadOutcome.UnknownProject or AgentReadOutcome.AmbiguousProject => ProjectProblems.From(find.Project!),
            AgentReadOutcome.Ambiguous => Results.Problem(
                statusCode: StatusCodes.Status409Conflict, title: find.Message, type: AgentProblemTypes.AmbiguousAgent,
                extensions: new Dictionary<string, object?> { ["candidates"] = NameCandidate.Json(find.NameCandidates) }),
            _ => Results.Problem(
                statusCode: StatusCodes.Status404NotFound, title: find.Message, type: AgentProblemTypes.UnknownAgent,
                extensions: new Dictionary<string, object?> { ["candidates"] = NameCandidate.Json(find.NameCandidates) }),
        };
    }

    /// <summary>The file a new custom agent starts from.</summary>
    private static IResult Template([Description("The new agent's name.")] string? name, ClaimsPrincipal user, AgentQueryService queries)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var template = queries.Template(caller, name);
        return template.Content is { } content
            ? Results.Ok(new AgentTemplateResponse(template.Name!, content))
            : Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: template.Problem);
    }

    private static IResult ChangeFailure(AgentChangeResult result) => Results.Problem(
        statusCode: result.Error switch
        {
            AgentChangeError.NotFound => StatusCodes.Status404NotFound,
            AgentChangeError.NameTaken or AgentChangeError.Raced => StatusCodes.Status409Conflict,
            AgentChangeError.TooLarge => StatusCodes.Status413PayloadTooLarge,
            _ => StatusCodes.Status400BadRequest,
        },
        title: result.Message,
        type: result.Error == AgentChangeError.Raced ? AgentProblemTypes.StaleVersion : null);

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
        result.Project?.ProjectId, result.Project?.Name, result.AgentId);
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
/// <remarks>
/// <c>ProjectId</c> and <c>ProjectName</c> are null for a personal agent. <c>Path</c> is the current version's. <c>Id</c> is the agent's id
/// (ADR 0009), the same as <c>AgentId</c>, which it keeps for older clients.
/// </remarks>
public sealed record AgentPushResponse(
    string Status, string? Name, int? Version, Guid? AgentId, Guid? VersionId, string? Path, Guid? ProjectId, string? ProjectName, Guid? Id = null);

/// <summary>The JSON shape returned by the list endpoint.</summary>
public sealed record AgentListResponse(IReadOnlyList<AgentListItem> Agents, IReadOnlyList<AgentRemovedItem> Removed);

/// <summary>One agent in <see cref="AgentListResponse"/>, described by its current version.</summary>
/// <remarks>
/// <c>Id</c> is the agent's id (ADR 0009), which a rename and a move to another project keep. <c>Provenance</c> is where the
/// current version came from (ADR 0012), as <see cref="VersionHistoryItem.Provenance"/> describes it.
/// </remarks>
public sealed record AgentListItem(
    string Name, string Description, string Path, int Version, string ContentHash, DateTimeOffset UpdatedAt, long Size,
    Guid? ProjectId, string? ProjectName, int FirstVersion, Guid Id, Provenance? Provenance);

/// <summary>One agent read by its id: as the list describes it, and one version's file when it was asked for.</summary>
/// <remarks><c>Content</c> is null unless <c>content=true</c> or a <c>version</c> was asked for.</remarks>
public sealed record AgentResponse(
    Guid Id, string Name, Guid? ProjectId, string? ProjectName, string Description, string Path, int Version, string ContentHash,
    DateTimeOffset UpdatedAt, long Size, int FirstVersion, AgentContentResponse? Content, Provenance? Provenance)
{
    internal static AgentResponse From(AgentSummary a, AgentContentResponse? content) => new(
        a.Id, a.Name, a.ProjectId, a.ProjectName, a.Description, a.Path, a.Version, a.ContentHash, a.UpdatedAt, a.Size, a.FirstVersion, content,
        a.Provenance);
}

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
    bool Redacted, long Size, byte[] Content, Guid Id, Provenance? Provenance);

/// <summary>The JSON body of a rename.</summary>
/// <param name="NewName">The name the agent takes.</param>
/// <param name="RewriteName">
/// <c>true</c> to have the registry also store the agent's file with its <c>name:</c> set to the new name, as the next version, in the same
/// transaction (capability <c>rename-rewrites-name</c>). Left out, the rename changes the name alone, as before.
/// </param>
/// <param name="MachineId">
/// The machine the rename comes from, kept on the version a rewritten name stores, as a push's <c>machineId</c> is (capability
/// <c>version-events</c>, registry#215); a credential that names its machine wins. Left out, that version names the credential's machine or none.
/// </param>
public sealed record AgentRenameRequest(string? NewName, bool? RewriteName = null, Guid? MachineId = null);

/// <summary>The JSON shape returned by a rename: the name before and after, the project, and the agent's id, which the rename kept.</summary>
public sealed record AgentRenameResponse(string OldName, string Name, Guid? ProjectId, Guid Id)
{
    /// <summary>With <c>rewriteName</c>, the agent's current version after the rename; absent otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Version { get; init; }

    /// <summary>With <c>rewriteName</c>, whether the rename stored that version to set the <c>name:</c> line; absent otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? NameRewritten { get; init; }
}

/// <summary>What a new custom agent starts from (registry#181): its name and its file's text.</summary>
/// <remarks>No path: where the file goes on a machine is the client's.</remarks>
public sealed record AgentTemplateResponse(string Name, string Content);
