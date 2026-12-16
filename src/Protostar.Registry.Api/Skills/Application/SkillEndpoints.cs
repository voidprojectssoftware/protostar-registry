using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using System.Security.Claims;
using Protostar.Registry.Api.Projects;
using Microsoft.AspNetCore.Mvc;
using System.ComponentModel;

namespace Protostar.Registry.Api.Skills;

/// <summary>
/// The skills API: push (a single-skill upload and a bulk upload), read (list my skills, download a
/// version so another machine can install it), and rename or delete a skill.
/// </summary>
/// <remarks>
/// The pushes take a <c>multipart/form-data</c> body with one file part per file (each part's filename is
/// the path relative to the skill directory root). The creator is the authenticated caller; the body never
/// names it, and reads only ever return the caller's own skills. The endpoints stay thin and hand the work
/// to <see cref="SkillPushService"/> and <see cref="SkillQueryService"/>.
/// The push handlers bind the upload as parameters (<see cref="IFormFileCollection"/> plus a <c>name</c> field)
/// rather than reading the request directly, so the framework describes the multipart body in the OpenAPI
/// document. Antiforgery is disabled because callers authenticate with a bearer token, not a browser form.
/// A skill is global unless it belongs to a project (ADR 0002): a push names the project by sending the
/// project folder's facts in a <c>project</c> field, and reads name it by <c>projectId</c>. Without either,
/// every endpoint behaves exactly as it did before project skills, so older clients keep working on global
/// skills.
/// </remarks>
public static class SkillEndpoints
{
    /// <summary>The authorization policy these endpoints require: a valid registry access token.</summary>
    public const string Policy = "registry-api";

    // Coarse request-body ceilings, set as endpoint metadata so Kestrel rejects an over-limit body before
    // buffering: a guard in front of the per-skill SkillSizePolicy. The single upload holds one skill plus
    // multipart framing; the bulk upload holds several and is raised above Kestrel's 30 MB default. Both
    // stay under the ~128 MB multipart length limit, so this body-size limit is the binding constraint.
    private const long SingleUploadMaxBytes = SkillSizePolicy.MaxVersionBytes + (1L * 1024 * 1024);
    private const long BulkUploadMaxBytes = 100L * 1024 * 1024;

    // The routes that name one skill by name predate ADR 0009, under which one resource is /v1/<resources>/{id}.
    private const string ByNameDeprecation =
        "One skill is addressed by its id (ADR 0009): `GET /v1/skills/{id}` (with `content=true` for its files), " +
        "`POST /v1/skills/{id}/rename` and `DELETE /v1/skills/{id}`; the list gives every skill's `id`. This route keeps working until a new API major.";

    // registry#181: a rename that also sets the SKILL.md name: line, asked for per request so an older client keeps its answer.
    private const string RewriteNameHelp =
        "With `\"rewriteName\": true` (capability `rename-rewrites-name`) the registry also stores the current version with its SKILL.md " +
        "`name:` line set to the new name, as the next version, in the same transaction, and the answer adds `version` (the current " +
        "version after) and `nameRewritten` (whether that version was stored: false when SKILL.md declares no name or already says it). " +
        "With it, renaming to the current name still sets a `name:` line that says another. A push landing during it is `409` " +
        "`stale-skill-version` and nothing changes. Without it the answer is as before, `{oldName, name, projectId, id}`.";

    public static void MapSkillEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/v1/skills")
            .RequireAuthorization(Policy)
            .DisableAntiforgery()
            .WithTags(ApiTags.Skills);

        group.MapPost("", PushOneAsync)
            .WithName("PushSkill")
            .WithSummary("Push one skill")
            .WithDescription(
                "Uploads one skill as multipart/form-data: one file part per file, where each part's " +
                "filename is the path relative to the skill root (so SKILL.md sits at the root). An optional " +
                "`name` field names the skill when its SKILL.md omits one. An optional `project` field makes it " +
                "a project skill: JSON `{\"machineId\": ..., \"facts\": {...}}`, the same folder description " +
                "`POST /v1/projects/resolve` takes, resolved to a project the way sessions are filed. Without it " +
                "the skill is global. A skill is identified by creator, project and name, so a global skill and " +
                "a project skill of the same name never share versions. The creator is the authenticated " +
                "caller. Returns 201 when a new version is stored, or 200 when the push matches the current " +
                "version byte-for-byte. An optional `baseVersion` field names the version the pushed copy was " +
                "last synced from (0 when it never synced one). When it is given and is not the current version, " +
                "and the content differs from the current version, nothing is stored and the answer is 409 with " +
                $"problem `type` `{SkillProblemTypes.StaleVersion}` and the current version in `currentVersion`: " +
                "the skill changed elsewhere since this copy was synced. A push without `baseVersion` is accepted " +
                "on top of whatever is current, as before. A skill with no version yet accepts any base. When the registry has no " +
                "skill of this name but the name was deleted or renamed away, a `baseVersion` from 1 up to that skill's last " +
                "version means the copy came from the removed skill: nothing is stored and the answer is 409 with problem `type` " +
                $"`{SkillProblemTypes.Deleted}` or `{SkillProblemTypes.Renamed}`, carrying `lastVersion` and, for a rename, " +
                "`renamedTo`. A base of 0, or none, creates a new skill of that name; its versions are numbered after the " +
                "removed skill's, so no copy of the removed skill matches it. An optional `machineId` field names the machine the " +
                "push comes from (for a project skill the `project` field's machine stands in when it is absent); it is kept on a " +
                "new version so that a session's skills credit a version pushed just after a use only when that session's machine pushed it.")
            .WithMetadata(new RequestSizeLimitAttribute(SingleUploadMaxBytes))
            .Produces<SkillPushResponse>(StatusCodes.Status201Created)
            .Produces<SkillPushResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge);

        group.MapPost("/bulk", PushManyAsync)
            .WithName("PushSkills")
            .WithSummary("Push many skills")
            .WithDescription(
                "Uploads several skills at once as multipart/form-data. Each file part's filename is prefixed " +
                "with its skill's directory segment (`<skill>/<relative path>`); files are grouped by that " +
                "first segment, which also names the skill when its SKILL.md omits one. Every skill is pushed " +
                "as a global skill, with no base version. An optional `machineId` field names the machine the push comes from, as for " +
                "a single push. Returns one result per skill; one bad skill does not fail the others.")
            .WithMetadata(new RequestSizeLimitAttribute(BulkUploadMaxBytes))
            .Produces<SkillBulkPushResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge);

        group.MapGet("", ListAsync)
            .AllowReadOnlyTokens()
            .WithName("ListSkills")
            .WithSummary("List my skills")
            .WithDescription(
                "Lists the caller's global skills, each described by its current version: name, project, " +
                "description, version number, content hash, push time, file count, and total size. Sorted " +
                "by name. `includeProjects=true` adds every project's skills; `projectId` lists only that " +
                "project's. A global skill has no `projectId`. `removed` lists, under the same filter, the names deleted or renamed " +
                "away that no skill has taken since: each with its project, `lastVersion`, `renamedTo` (the skill's name now; null " +
                "for a delete), `removedAt`, and `versions`: each version the skill had under that name as `{version, contentHash}`, so a " +
                "client can recognise a copy it has no sync record of by its content hash alone (empty for a delete from before " +
                "these were kept). Each skill's `firstVersion` is 1, or above it for a skill that reused a removed " +
                "skill's name: a copy synced at a lower version is a copy of the removed skill. The content hash is SHA-256 over each file's `<path>\\n<UPPERCASE hex sha256>\\n`, " +
                "files ordered by path (ordinal), as uppercase hex, so a client can tell whether its local " +
                "copy matches without downloading it.")
            .Produces<SkillListResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapGet("/lookup", LookupAsync)
            .AllowReadOnlyTokens()
            .WithName("LookupSkill")
            .WithSummary("Find one skill by name, refusing a name that means more than one")
            .WithDescription(
                "Which of the caller's skills `name` means, by the registry's one rule for skills and agents (registry#181), the rule the MCP " +
                "tools use. The name matches exactly. `global=true` considers the global skill of that name, `project` (a project, named as " +
                "`POST /v1/projects/lookup` takes it) that project's skill, both together just those two, and neither every skill of that name. Exactly one: `200` " +
                "with the skill as `GET /v1/skills/{id}` describes it. More than one: `409` with problem `type` " +
                $"`{SkillProblemTypes.AmbiguousSkill}` and `candidates`, each `{{id, name, projectId, project, version}}`; the registry never " +
                $"picks one (ADR 0005), so ask again by id. None: `404` with `type` `{SkillProblemTypes.UnknownSkill}` and `candidates`, the " +
                "skills of that name in the scopes not asked (empty when there are none). The MCP tools refuse with the same `type` and " +
                "`candidates`. A `project` that names none of the caller's projects is `404` `unknown-project`, one that matches several and " +
                "names none `409` `ambiguous-project`, each with `candidates` `{id, name, origin}` as the project lookup refuses (registry#200). " +
                "Capabilities `name-lookup` and `name-lookup-project-rule`.")
            .Produces<SkillResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapGet("/template", Template)
            .AllowReadOnlyTokens()
            .WithName("GetSkillTemplate")
            .WithSummary("The files a new skill starts from")
            .WithDescription(
                "The smallest valid skill named `name`, which a client's `create` starts from (registry#181): `SKILL.md` with front matter " +
                "naming it and an empty `description`, as text. Where the files go on a machine is the client's. A name that cannot name a " +
                "skill (blank, or holding `/` or `\\`) is `400`. A name in use or reserved is refused by the create itself, not here. " +
                "Capability `create-templates`.")
            .Produces<SkillTemplateResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapGet("/{id:guid}", GetByIdAsync)
            .AllowReadOnlyTokens()
            .WithName("GetSkill")
            .WithSummary("Read one skill by its id")
            .WithDescription(
                "One of the caller's skills by its id, described by its current version as the list describes it. With `content=true`, " +
                "also `content`: the current version's files, as `GET /v1/skills/{name}/files` returns them; with `version`, that " +
                "version's; with `redacted=true`, redacted. Every skill has an id that never changes while it exists (ADR 0009): a rename " +
                "and a move to another project (a folder linked or unlinked) keep it. A deleted skill's id finds nothing, and a new skill " +
                "that takes a removed name gets an id of its own. A `404` with problem `type` " +
                $"`{SkillProblemTypes.UnknownSkill}` means no skill of yours has that id, or it has no such version.")
            .Produces<SkillResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{id:guid}/rename", RenameByIdAsync)
            .WithName("RenameSkillById")
            .WithSummary("Rename a skill by its id")
            .WithDescription(
                "As `POST /v1/skills/{name}/rename`, for the skill the id names, wherever it is: no `projectId`. The skill keeps its id. " +
                "A value that is not one of your skills' ids is taken as a name, so a skill named like an id is still renamed by its name.")
            .Produces<SkillRenameResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapDelete("/{id:guid}", DeleteByIdAsync)
            .WithName("DeleteSkillById")
            .WithSummary("Delete a skill by its id")
            .WithDescription(
                "As `DELETE /v1/skills/{name}`, for the skill the id names. Returns 204. A value that is not one of your skills' ids is " +
                "taken as a name, so a skill named like an id is still deleted by its name.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{name}/files", GetFilesAsync)
            .Deprecated(ByNameDeprecation)
            .AllowReadOnlyTokens()
            .WithName("GetSkillFiles")
            .WithSummary("Download a skill version")
            .WithDescription(
                "Returns one version of the caller's skill with every file's bytes (base64 in JSON). " +
                "Omit `projectId` for the global skill of that name, and `version` for the current version. Paths are relative to the skill root with `/` " +
                "separators and never absolute or containing `..`. With `redacted=true` each file is read as UTF-8 text with known secrets " +
                "replaced by markers such as `[redacted:github-token]`, `redacted` is `true`, each file's `size` and `sha256` describe the " +
                "redacted bytes, and the files may no longer hash to `contentHash`; a file that is not UTF-8 text has `binary: true` and " +
                "empty content. A pull uses the default, the stored bytes.")
            .Produces<SkillFilesResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{name}/versions", GetVersionsAsync)
            .AllowReadOnlyTokens()
            .WithName("ListSkillVersions")
            .WithSummary("List a skill's versions")
            .WithDescription(
                "Lists the versions of the caller's skill, newest first, one entry per version, with what each version did in `change`: " +
                "`created` (the first), `edited`, or `renamed` (the version a rename stored to set the skill's own `name:` line, from " +
                "`from` to `to`). A rename that stored no version, and a delete, are in `events` of the version that was current then, " +
                "each with `change` (`renamed` or `deleted`), `at`, and a rename's `from` and `to`. A version has `version`, `at` (its push " +
                "time), `contentHash` (as the list reports it) and `machine` (`id`, and `name` when it is one of the caller's registered " +
                "machines; null when the pushing client did not say). Omit `projectId` for the global skill of that name. Every version " +
                "with `contentAvailable` can be downloaded by its number. For a name deleted and not taken since, `deleted` is true, " +
                "`deletedAt` says when, and the versions are what the registry kept: each version's number and content hash with no " +
                "time, machine or content. Renames are read from the names remembered in `removed`, so a name another skill has taken " +
                "since is no longer listed. An old name of a skill renamed and then deleted answers that skill's history, with `name` " +
                "the name it was deleted under (registry#226); an old name of a live skill answers 404. 404 when the caller has no " +
                "skill of that name and never deleted one.")
            .Produces<VersionHistoryResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{name}/rename", RenameAsync)
            .Deprecated(ByNameDeprecation)
            .WithName("RenameSkill")
            .WithSummary("Rename a skill")
            .WithDescription(
                "Renames the caller's skill, keeping its id and every version: nothing is copied. Omit `projectId` " +
                "for the global skill of that name. The body is `{\"newName\": \"...\"}`; the new name must not be " +
                "blank or contain `/` or `\\`. 409 when the caller already has a skill of that name in the same " +
                "project (or among global skills); then nothing changes. Renaming to the current name is a no-op. The old name " +
                "is remembered (see `removed` in the list), so a push from a copy of it is refused rather than recreating it. " + RewriteNameHelp)
            .Produces<SkillRenameResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapDelete("/{name}", DeleteAsync)
            .Deprecated(ByNameDeprecation)
            .WithName("DeleteSkill")
            .WithSummary("Delete a skill")
            .WithDescription(
                "Deletes the caller's skill with every version and file it holds. Unrecoverable. Omit `projectId` " +
                "for the global skill of that name. Returns 204. The name is remembered (see `removed` in the list), so a push " +
                "from a copy of the deleted skill is refused rather than recreating it.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{id:guid}/delete-preview", PreviewDeleteByIdAsync)
            .AllowReadOnlyTokens()
            .WithName("PreviewDeleteSkillById")
            .WithSummary("Say what deleting a skill removes, by its id")
            .WithDescription(
                "As `GET /v1/skills/{name}/delete-preview`, for the skill the id names, wherever it is: what `DELETE /v1/skills/{id}` " +
                "would remove, changing nothing. The answer carries the skill's `id`.")
            .Produces<SkillDeletePreview>()
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapGet("/{name}/delete-preview", PreviewDeleteAsync)
            .Deprecated(ByNameDeprecation)
            .AllowReadOnlyTokens()
            .WithName("PreviewDeleteSkill")
            .WithSummary("Say what deleting a skill removes")
            .WithDescription(
                "What `DELETE /v1/skills/{name}` would remove, changing nothing: how many versions go, the current one's files and size, " +
                "the clusters it leaves, that its name stays reserved, and `confirm`, its full name, which the MCP tool `delete_skill` " +
                "needs. Omit `projectId` for the global skill of that name.")
            .Produces<SkillDeletePreview>()
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    /// <summary>Says what deleting the caller's skill with this id removes.</summary>
    private static async Task<IResult> PreviewDeleteByIdAsync(
        [Description("The skill's id, as the list gives it.")] Guid id,
        ClaimsPrincipal user,
        SkillDeleteService deletes,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var step = await deletes.PreviewAsync(caller, id.ToString(), null, null, false, cancellationToken);
        return DeletePreviewResults.From(
            step, find => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: find.Message, type: SkillProblemTypes.UnknownSkill),
            SkillProblemTypes.UnknownSkill);
    }

    /// <summary>Says what deleting the caller's skill removes.</summary>
    private static async Task<IResult> PreviewDeleteAsync(
        string name,
        [FromQuery] Guid? projectId,
        ClaimsPrincipal user,
        SkillDeleteService deletes,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var step = await deletes.PreviewAsync(caller, null, name, projectId?.ToString(), global: projectId is null, cancellationToken);
        return DeletePreviewResults.From(
            step, find => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: find.Message, type: SkillProblemTypes.UnknownSkill),
            SkillProblemTypes.UnknownSkill);
    }

    /// <summary>Returns the caller's skill by its id, with one version's files when asked.</summary>
    private static async Task<IResult> GetByIdAsync(
        [Description("The skill's id, as the list, a push or a rename gives it.")] Guid id,
        [Description("`true` to include the current version's files.")] bool? content,
        [Description("This version's files instead; implies `content`.")] int? version,
        [Description("`true` to redact known secrets from the files.")] bool? redacted,
        ClaimsPrincipal user,
        SkillQueryService queries,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var found = await queries.GetByIdAsync(caller, id, content ?? false, version, redacted ?? false, cancellationToken);
        return found.Skill is { } skill
            ? Results.Ok(SkillResponse.From(skill, found.Content is { } files ? FilesResponse(files) : null))
            : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: found.Missing, type: SkillProblemTypes.UnknownSkill);
    }

    /// <summary>Finds the one skill a name means, or refuses with the candidates.</summary>
    private static async Task<IResult> LookupAsync(
        [Description("The skill's exact name.")] string? name,
        [Description("A project's name or id, or text in its name or origin, by the project rule of `POST /v1/projects/lookup`: consider that project's skill.")] string? project,
        [Description("`true` to consider the global skill of that name.")] bool? global,
        ClaimsPrincipal user,
        SkillQueryService queries,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var find = await queries.FindAsync(caller, null, name, project, global ?? false, cancellationToken);
        return find.Outcome switch
        {
            SkillFindOutcome.Found => Results.Ok(SkillResponse.From(find.Skill!, null)),
            SkillFindOutcome.Invalid => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: find.Message),
            SkillFindOutcome.UnknownProject or SkillFindOutcome.AmbiguousProject => ProjectProblems.From(find.Project!),
            SkillFindOutcome.Ambiguous => Results.Problem(
                statusCode: StatusCodes.Status409Conflict, title: find.Message, type: SkillProblemTypes.AmbiguousSkill,
                extensions: new Dictionary<string, object?> { ["candidates"] = NameCandidate.Json(find.NameCandidates) }),
            _ => Results.Problem(
                statusCode: StatusCodes.Status404NotFound, title: find.Message, type: SkillProblemTypes.UnknownSkill,
                extensions: new Dictionary<string, object?> { ["candidates"] = NameCandidate.Json(find.NameCandidates) }),
        };
    }

    /// <summary>The files a new skill starts from.</summary>
    private static IResult Template([Description("The new skill's name.")] string? name, ClaimsPrincipal user, SkillQueryService queries)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var template = queries.Template(caller, name);
        return template.Files is { } files
            ? Results.Ok(new SkillTemplateResponse(template.Name!, [.. files.Select(f => new SkillTemplateFile(f.Path!, f.Text!))]))
            : Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: template.Problem);
    }

    /// <summary>Renames the caller's skill named by its id.</summary>
    private static async Task<IResult> RenameByIdAsync(
        [Description("The skill's id.")] string id,
        [FromQuery] Guid? projectId,
        SkillRenameRequest request,
        [FromHeader(Name = ReportedProvenance.Header), Description(ReportedProvenance.HeaderDescription)] string? provenance,
        ClaimsPrincipal user,
        SkillChangeService changes,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user, provenance) is not { } caller)
            return Results.Unauthorized();

        var result = await changes.RenameByIdAsync(caller, id, projectId, request.NewName ?? "", cancellationToken, request.RewriteName == true, request.MachineId);
        return result.Error is null ? Results.Ok(RenameResponse(result)) : ChangeFailure(result);
    }

    /// <summary>Deletes the caller's skill named by its id.</summary>
    private static async Task<IResult> DeleteByIdAsync(
        [Description("The skill's id.")] string id,
        [FromQuery] Guid? projectId,
        ClaimsPrincipal user,
        SkillChangeService changes,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await changes.DeleteByIdAsync(caller, id, projectId, cancellationToken);
        return result.Error is null ? Results.NoContent() : ChangeFailure(result);
    }

    // Version and NameRewritten are null, and so left out, unless the rename was asked to rewrite the name: an older client reads the bytes it always did.
    private static SkillRenameResponse RenameResponse(SkillChangeResult result) =>
        new(result.OldName!, result.Name!, result.ProjectId, result.Id!.Value) { Version = result.Version, NameRewritten = result.NameRewritten };

    /// <summary>Renames the caller's skill.</summary>
    private static async Task<IResult> RenameAsync(
        string name,
        [FromQuery] Guid? projectId,
        SkillRenameRequest request,
        [FromHeader(Name = ReportedProvenance.Header), Description(ReportedProvenance.HeaderDescription)] string? provenance,
        ClaimsPrincipal user,
        SkillChangeService changes,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user, provenance) is not { } caller)
            return Results.Unauthorized();

        var result = await changes.RenameAsync(caller, projectId, name, request.NewName ?? "", cancellationToken, request.RewriteName == true, request.MachineId);
        return result.Error is null ? Results.Ok(RenameResponse(result)) : ChangeFailure(result);
    }

    /// <summary>Deletes the caller's skill and its versions.</summary>
    private static async Task<IResult> DeleteAsync(
        string name,
        [FromQuery] Guid? projectId,
        ClaimsPrincipal user,
        SkillChangeService changes,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await changes.DeleteAsync(caller, projectId, name, cancellationToken);
        return result.Error is null ? Results.NoContent() : ChangeFailure(result);
    }

    private static IResult ChangeFailure(SkillChangeResult result) => Results.Problem(
        statusCode: result.Error switch
        {
            SkillChangeError.NotFound => StatusCodes.Status404NotFound,
            SkillChangeError.NameTaken or SkillChangeError.Raced => StatusCodes.Status409Conflict,
            SkillChangeError.TooLarge => StatusCodes.Status413PayloadTooLarge,
            _ => StatusCodes.Status400BadRequest,
        },
        title: result.Message,
        type: result.Error == SkillChangeError.Raced ? SkillProblemTypes.StaleVersion : null);

    /// <summary>Lists the caller's skills.</summary>
    private static async Task<IResult> ListAsync(
        [FromQuery] bool? includeProjects,
        [FromQuery] Guid? projectId,
        ClaimsPrincipal user,
        SkillQueryService queries,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var filter = new SkillListFilter(includeProjects ?? false, projectId);
        var skills = await queries.ListAsync(caller, filter, cancellationToken);
        var removed = await queries.ListRemovedAsync(caller, filter, cancellationToken);
        return Results.Ok(new SkillListResponse(
            skills.Select(s => new SkillListItem(
                s.Name, s.Description, s.Version, s.ContentHash, s.UpdatedAt, s.FileCount, s.TotalBytes, s.ProjectId, s.ProjectName, s.FirstVersion, s.Id,
                s.Provenance)).ToArray(),
            removed.Select(r => new SkillRemovedItem(
                r.Name, r.ProjectId, r.LastVersion, r.RenamedTo, r.RemovedAt, r.Versions.Select(v => new SkillRemovedVersionItem(v.Number, v.ContentHash)).ToArray())).ToArray()));
    }

    /// <summary>Returns one version of the caller's skill, files included.</summary>
    private static async Task<IResult> GetFilesAsync(
        string name,
        [FromQuery] int? version,
        [FromQuery] Guid? projectId,
        [FromQuery] bool? redacted,
        ClaimsPrincipal user,
        SkillQueryService queries,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var content = await queries.GetContentAsync(caller, projectId, name, version, redacted ?? false, cancellationToken);
        if (content is null)
        {
            var skill = projectId is { } p ? $"skill '{name}' in project {p}" : $"global skill '{name}'";
            var what = version is { } v ? $"version {v} of {skill}" : skill;
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: $"You have no {what}.");
        }

        return Results.Ok(FilesResponse(content));
    }

    /// <summary>Lists the versions of the caller's skill, or of the one deleted under that name.</summary>
    private static async Task<IResult> GetVersionsAsync(
        string name,
        [FromQuery] Guid? projectId,
        ClaimsPrincipal user,
        SkillQueryService queries,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var history = await queries.GetHistoryAsync(caller, projectId, name, cancellationToken);
        if (history is null)
        {
            var skill = projectId is { } p ? $"skill '{name}' in project {p}" : $"global skill '{name}'";
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: $"You have no {skill}.", type: SkillProblemTypes.UnknownSkill);
        }

        return Results.Ok(VersionHistoryResponse.From(history));
    }

    private static SkillFilesResponse FilesResponse(SkillVersionContent content) => new(
        content.Name,
        content.ProjectId,
        content.Version,
        content.Description,
        content.ContentHash,
        content.PushedAt,
        content.Files.Select(f => new SkillFileResponse(f.Path, f.Size, f.Sha256, f.Content, f.Binary)).ToArray(),
        content.Redacted,
        content.Id,
        content.Provenance);

    /// <summary>
    /// Pushes one skill. The file parts are relative to the skill root (so <c>SKILL.md</c> is at the
    /// root); an optional <c>name</c> form field names the skill when its SKILL.md omits a name, and an
    /// optional <c>project</c> form field (a JSON <see cref="ProjectFolderRequest"/>) makes it a project skill.
    /// </summary>
    private static async Task<IResult> PushOneAsync(
        IFormFileCollection files,
        [FromForm] string? name,
        [FromForm] string? project,
        [FromForm] string? baseVersion,
        [FromForm] string? machineId,
        [FromHeader(Name = ReportedProvenance.Header), Description(ReportedProvenance.HeaderDescription)] string? provenance,
        ClaimsPrincipal user,
        SkillPushService pushService,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user, provenance) is not { } caller)
            return Results.Unauthorized();

        var uploads = await ReadUploadsAsync(files, cancellationToken);
        var result = await pushService.PushAsync(caller, new PushFields(project, baseVersion, machineId), name, uploads, cancellationToken);

        return result.Status switch
        {
            SkillPushStatus.Created => Results.Created($"/v1/skills/{Uri.EscapeDataString(result.Name!)}", ToResponse(result)),
            SkillPushStatus.Unchanged => Results.Ok(ToResponse(result)),
            _ => Failure(result),
        };
    }

    /// <summary>
    /// Pushes many skills at once. Each file part's path is prefixed with its skill's directory segment
    /// (<c>&lt;skill&gt;/&lt;relative path&gt;</c>); files are grouped by that first segment, which also
    /// names the skill when its SKILL.md omits a name. Returns a per-skill result; one bad skill does not
    /// fail the others.
    /// </summary>
    private static async Task<IResult> PushManyAsync(
        IFormFileCollection files,
        [FromForm] string? machineId,
        [FromHeader(Name = ReportedProvenance.Header), Description(ReportedProvenance.HeaderDescription)] string? provenance,
        ClaimsPrincipal user,
        SkillPushService pushService,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user, provenance) is not { } caller)
            return Results.Unauthorized();

        var result = await pushService.PushManyAsync(caller, machineId, await ReadUploadsAsync(files, cancellationToken), cancellationToken);
        return result.Problem is null
            ? Results.Ok(new SkillBulkPushResponse(result.Skills.Select(ToResponse).ToArray()))
            : Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Problem);
    }

    private static async Task<List<SkillFileUpload>> ReadUploadsAsync(
        IFormFileCollection files, CancellationToken cancellationToken)
    {
        var uploads = new List<SkillFileUpload>(files.Count);
        foreach (var file in files)
        {
            // The relative path travels as the part's filename; fall back to the field name.
            var path = !string.IsNullOrWhiteSpace(file.FileName) ? file.FileName : file.Name;

            using var buffer = new MemoryStream();
            await using var stream = file.OpenReadStream();
            await stream.CopyToAsync(buffer, cancellationToken);

            uploads.Add(new SkillFileUpload(path, buffer.ToArray()));
        }

        return uploads;
    }

    private static IResult Failure(SkillPushResult result)
    {
        if (result.Error == SkillPushError.StaleVersion)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: result.Message,
                type: SkillProblemTypes.StaleVersion,
                extensions: new Dictionary<string, object?>
                {
                    ["currentVersion"] = result.CurrentVersion,
                    ["projectId"] = result.Project?.ProjectId,
                });
        }

        if (result.Error == SkillPushError.Removed)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: result.Message,
                type: result.RenamedTo is null ? SkillProblemTypes.Deleted : SkillProblemTypes.Renamed,
                extensions: new Dictionary<string, object?>
                {
                    ["lastVersion"] = result.LastVersion,
                    ["renamedTo"] = result.RenamedTo,
                    ["projectId"] = result.Project?.ProjectId,
                });
        }

        var status = result.Error switch
        {
            SkillPushError.UnknownCreator => StatusCodes.Status401Unauthorized,
            SkillPushError.NotCreator => StatusCodes.Status403Forbidden,
            SkillPushError.TooLarge => StatusCodes.Status413PayloadTooLarge,
            _ => StatusCodes.Status400BadRequest,
        };

        return Results.Problem(statusCode: status, title: result.Message);
    }

    private static SkillPushResponse ToResponse(SkillPushResult result) => new(
        Status: result.Status.ToString().ToLowerInvariant(),
        Name: result.Name,
        Version: result.Version,
        SkillId: result.SkillId,
        VersionId: result.VersionId,
        FileCount: result.FileCount,
        Message: result.Message,
        ProjectId: result.Project?.ProjectId,
        ProjectName: result.Project?.Name,
        Id: result.SkillId);

}

/// <summary>Problem <c>type</c> URIs that identify a skills refusal independently of its title.</summary>
/// <remarks>As <see cref="Sessions.SessionProblemTypes"/>: clients branch on these, never on the title. The URIs need not resolve.</remarks>
public static class SkillProblemTypes
{
    /// <summary>
    /// A push named a base version that is not the skill's current version (status <c>409</c>). The problem carries
    /// <c>currentVersion</c>, and <c>projectId</c> for a project skill.
    /// </summary>
    public const string StaleVersion = "https://protostar.dev/problems/stale-skill-version";

    /// <summary>
    /// A push came from a copy of a skill deleted from the registry since that copy synced (status <c>409</c>). The
    /// problem carries <c>lastVersion</c> (the deleted skill's last version), and <c>projectId</c> for a project skill.
    /// </summary>
    public const string Deleted = "https://protostar.dev/problems/skill-deleted";

    /// <summary>
    /// A push came from a copy of a skill renamed in the registry since that copy synced (status <c>409</c>). The problem
    /// carries <c>lastVersion</c> (its last version under the old name), <c>renamedTo</c> (its name now), and
    /// <c>projectId</c> for a project skill.
    /// </summary>
    public const string Renamed = "https://protostar.dev/problems/skill-renamed";

    /// <summary>The caller has no skill of that name in that scope, or it has no such version or file (status <c>404</c>).</summary>
    public const string UnknownSkill = "https://protostar.dev/problems/unknown-skill";

    /// <summary>A skill named without a scope is a skill in more than one (status <c>409</c>); the problem carries <c>skills</c>, the candidates.</summary>
    public const string AmbiguousSkill = "https://protostar.dev/problems/ambiguous-skill";

    /// <summary>A create or rename named a skill that exists in that scope (status <c>409</c>).</summary>
    public const string NameTaken = "https://protostar.dev/problems/skill-name-taken";
}

/// <summary>The JSON shape returned for a single pushed skill (and each entry in a bulk push).</summary>
/// <remarks>
/// <c>ProjectId</c> and <c>ProjectName</c> say which project a project skill was filed under; both are null for a global skill. <c>Id</c> is
/// the skill's id (ADR 0009), the same as <c>SkillId</c>, which it keeps for older clients; both are null when the push failed.
/// </remarks>
public sealed record SkillPushResponse(
    string Status, string? Name, int? Version, Guid? SkillId, Guid? VersionId, int FileCount, string? Message,
    Guid? ProjectId = null, string? ProjectName = null, Guid? Id = null);

/// <summary>The JSON shape returned by the bulk endpoint: one <see cref="SkillPushResponse"/> per skill.</summary>
public sealed record SkillBulkPushResponse(IReadOnlyList<SkillPushResponse> Skills);

/// <summary>The JSON shape returned by the list endpoint.</summary>
/// <remarks><c>Removed</c> holds the names deleted or renamed away under the same filter; clients from before it ignore it.</remarks>
public sealed record SkillListResponse(IReadOnlyList<SkillListItem> Skills, IReadOnlyList<SkillRemovedItem> Removed);

/// <summary>One name in <see cref="SkillListResponse.Removed"/>: deleted, or renamed to <c>RenamedTo</c>.</summary>
/// <remarks>
/// <c>ProjectId</c> is null for a global skill; <c>RenamedTo</c> is null for a delete. <c>Versions</c> lists each version's
/// content hash under this name; clients from before it ignore it.
/// </remarks>
public sealed record SkillRemovedItem(
    string Name, Guid? ProjectId, int LastVersion, string? RenamedTo, DateTimeOffset RemovedAt, IReadOnlyList<SkillRemovedVersionItem> Versions);

/// <summary>One version in <see cref="SkillRemovedItem.Versions"/>: its number and content hash, as the list reports a skill's.</summary>
public sealed record SkillRemovedVersionItem(int Version, string ContentHash);

/// <summary>One skill in <see cref="SkillListResponse"/>, described by its current version.</summary>
/// <remarks>
/// <c>ProjectId</c> and <c>ProjectName</c> are null for a global skill. <c>FirstVersion</c> is above 1 for a skill that
/// reused a removed skill's name: a copy synced at a version below it is a copy of that removed skill, not of this one. <c>Id</c> is the
/// skill's id (ADR 0009), which a rename and a move to another project keep. <c>Provenance</c> is where the current version
/// came from (ADR 0012), as <see cref="VersionHistoryItem.Provenance"/> describes it.
/// </remarks>
public sealed record SkillListItem(
    string Name, string? Description, int Version, string ContentHash, DateTimeOffset UpdatedAt, int FileCount, long TotalBytes,
    Guid? ProjectId, string? ProjectName, int FirstVersion, Guid Id, Provenance? Provenance);

/// <summary>One skill read by its id: as the list describes it, and one version's files when they were asked for.</summary>
/// <remarks><c>Content</c> is null unless <c>content=true</c> or a <c>version</c> was asked for.</remarks>
public sealed record SkillResponse(
    Guid Id, string Name, Guid? ProjectId, string? ProjectName, string? Description, int Version, string ContentHash, DateTimeOffset UpdatedAt,
    int FileCount, long TotalBytes, int FirstVersion, SkillFilesResponse? Content, Provenance? Provenance)
{
    internal static SkillResponse From(SkillSummary s, SkillFilesResponse? content) => new(
        s.Id, s.Name, s.ProjectId, s.ProjectName, s.Description, s.Version, s.ContentHash, s.UpdatedAt, s.FileCount, s.TotalBytes, s.FirstVersion, content,
        s.Provenance);
}

/// <summary>The JSON body of a rename.</summary>
/// <param name="NewName">The name the skill takes.</param>
/// <param name="RewriteName">
/// <c>true</c> to have the registry also store the skill's SKILL.md with its <c>name:</c> set to the new name, as the next version, in the
/// same transaction (capability <c>rename-rewrites-name</c>). Left out, the rename changes the name alone, as before.
/// </param>
/// <param name="MachineId">
/// The machine the rename comes from, kept on the version a rewritten name stores, as a push's <c>machineId</c> is (capability
/// <c>version-events</c>, registry#215); a credential that names its machine wins. Left out, that version names the credential's machine or none.
/// </param>
public sealed record SkillRenameRequest(string? NewName, bool? RewriteName = null, Guid? MachineId = null);

/// <summary>The JSON shape returned by a rename: the skill's name before and after, its project, and its id, which the rename kept.</summary>
/// <remarks><c>ProjectId</c> is null for a global skill. <c>Name</c> equals <c>OldName</c> when the rename was a no-op.</remarks>
public sealed record SkillRenameResponse(string OldName, string Name, Guid? ProjectId, Guid Id)
{
    /// <summary>With <c>rewriteName</c>, the skill's current version after the rename; absent otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Version { get; init; }

    /// <summary>With <c>rewriteName</c>, whether the rename stored that version to set the <c>name:</c> line; absent otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public bool? NameRewritten { get; init; }
}

/// <summary>The JSON shape returned when downloading a skill version.</summary>
/// <remarks>
/// <c>ProjectId</c> is null for a global skill. <c>Id</c> is the skill's id (ADR 0009). <c>Provenance</c> is where this version
/// came from (ADR 0012), as <see cref="VersionHistoryItem.Provenance"/> describes it.
/// </remarks>
public sealed record SkillFilesResponse(
    string Name, Guid? ProjectId, int Version, string? Description, string ContentHash, DateTimeOffset PushedAt, IReadOnlyList<SkillFileResponse> Files,
    bool Redacted, Guid Id, Provenance? Provenance);

/// <summary>One file in <see cref="SkillFilesResponse"/>; <c>Content</c> is base64 in JSON.</summary>
/// <remarks><c>Binary</c> is true only in a redacted read, for a file that is not UTF-8 text and whose content is left out.</remarks>
public sealed record SkillFileResponse(string Path, long Size, string Sha256, byte[] Content, bool Binary);

/// <summary>What a new skill starts from (registry#181): its name and its files as text.</summary>
public sealed record SkillTemplateResponse(string Name, IReadOnlyList<SkillTemplateFile> Files);

/// <summary>One file of <see cref="SkillTemplateResponse"/>: its path from the skill's root and its text.</summary>
public sealed record SkillTemplateFile(string Path, string Text);
