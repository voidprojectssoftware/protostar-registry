using System.ComponentModel;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Sessions;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Memory;

/// <summary>The memory API: back up a project's agent memory files, and list what is kept.</summary>
/// <remarks>Every endpoint acts on the caller's own data only. The handlers stay thin; <see cref="MemoryService"/> does the work.</remarks>
public static class MemoryEndpoints
{
    private static readonly string PushDescription =
        $$"""
        Backs up the changed and deleted memory files of one project folder on one machine. `project` carries the
        folder's facts, resolved to a project exactly as a session's are, so memory and sessions share a project.

        Send only what changed. A file whose content the registry already holds as one of its versions stores
        nothing new (`unchanged`); new content becomes the next version, and earlier versions are kept. A path
        under `deleted` is marked deleted on this machine's copy; the file and its versions stay. A file may carry
        `baseVersion`, the version this machine last synced and edited; a new version keeps it as its base.

        At most {{MemoryLimits.MaxFilesPerPush}} files per push, sent and deleted together, each at most
        {{MemoryFileSizePolicy.MaxBytes / 1024}} KiB (problem `type` `{{MemoryProblemTypes.FileTooLarge}}`, status 413).
        A `400` with problem `type` `{{SessionProblemTypes.UnknownMachine}}` means `machineId` is not registered:
        register it with `PUT /v1/machines/{machineId}` and retry.

        Memory whose checkout the client cannot place is sent with `harnessFolder` (`harness` and `name`, the harness's own
        name for the memory folder) instead of `project`, and is filed under that folder's stand-in project on this machine,
        named `<name> (folder not found)`. Sent with both, the folder is placed: the stand-in's files move to the project
        the facts resolve to (a path that project already has keeps every version of both in one file), this machine's
        copies are filed under the checkout, and the stand-in is deleted (ADR 0008).
        """;

    private static readonly string ContentDescription =
        $$"""
        Every memory file of the project with the bytes of its current version (base64 in JSON), in one response. With
        `path`, only that file; with `path` and `version`, that version of it.

        The current version is the one the most recently changed copy that still has the file holds, so a note one
        machine reverted is served as reverted. `deletedOn` lists the copies that deleted the file; `deletedEverywhere`
        is set when no copy still has it, and then the content is what the last copy held. A client bringing memory to
        a new machine decides what a deletion means for it; the registry never drops the file. With `redacted=true`,
        each file's content is read as UTF-8 text with known secrets replaced by markers such as `[redacted:github-token]`,
        and `sha256` and `size` describe the redacted bytes; a pull uses the default, the stored bytes. `machineId` and
        `machineName` name the machine that first sent the version served, so a client can say where a version it
        did not take came from. `history` lists every version of the file with `base`, the version its sender had
        last synced, so a client can tell a version that builds on the one it has from a parallel edit.

        A `404` with problem `type` `{{MemoryProblemTypes.UnknownProject}}` means the project is not yours or does not
        exist; `{{MemoryProblemTypes.UnknownFile}}` means it has no such file or version.
        """;

    private static readonly string WriteDescription =
        $$"""
        Creates or edits one memory file of the project, from no machine's folder: what `protostar memory create` and
        `memory edit` send, so the project need not be checked out where they run. The body carries `machineId` (a
        registered machine), `path`, `content` (base64) and `baseVersion`.

        Without `baseVersion` the file is created. A path in use is refused with `409` and problem `type`
        `{{MemoryProblemTypes.FileExists}}`; a file deleted on every machine is created again and continues its
        version numbers. With `baseVersion` the file is edited, and the base must be its current version, as the
        content download serves it: otherwise `409` with problem `type` `{{MemoryProblemTypes.StaleVersion}}`,
        carrying `currentVersion`, and the writer should pull and edit again. Content that is already the current
        version's changes nothing (`unchanged`). Editing a path the project has no file for is `404` with
        `{{MemoryProblemTypes.UnknownFile}}`.

        The written version becomes current and stays current until a machine's copy changes after it. It records its
        base, so a machine that holds that base fast-forwards to it on its next pull. A file is at most
        {{MemoryFileSizePolicy.MaxBytes / 1024}} KiB (`{{MemoryProblemTypes.FileTooLarge}}`, status 413).
        """;

    private static readonly string DeleteDescription =
        $$"""
        Deletes one memory file of the project from the registry, for every machine: what `protostar memory delete` sends.
        No machine's file is touched.

        By default the versions are kept. The file is then `deletedEverywhere`, so a pull stops writing it and search stops
        finding it, while `GET .../content?path=&version=` still reads every version. A push of content the file already
        had, from any machine and with or without a base, does not bring it back; new content does, as does an edit or a
        create (`PUT .../files`). The answer's `change` is `deleted`, or `unchanged` when it already was.

        With `allVersions=true` every version is erased: its content, its search entries and the machines' copies are
        removed, and only the path, the numbers used and the SHA-256 of each erased content stay as a marker. This
        cannot be undone. Every push of the path is then refused per file with `change` `erased`, and a push of any erased
        content is refused even after the file is created again. A create starts it again, numbered after the erased
        versions; an edit is `404` with `{{MemoryProblemTypes.UnknownFile}}`. The answer's `change` is `erased` with
        `versions` the number erased, or `unchanged`.

        A `404` with problem `type` `{{MemoryProblemTypes.UnknownProject}}` means the project is not yours;
        `{{MemoryProblemTypes.UnknownFile}}` means it has no such file. A read-only access token is refused.
        """;

    private static readonly string PulledDescription =
        $$"""
        Records which memory files one checkout took in a pull, so the file listing names every machine that holds a
        file, not only those that sent it. The body carries `machineId` (a registered machine), `project` (the
        checkout's facts, as for a push, which name the folder its copy is filed by) and `files`, each a `path` with
        the `version` the pull downloaded and the checkout now holds: the files it wrote, fast-forwarded or found
        already equal. Report nothing for a file the checkout kept its own version of.

        Each file's `change` is `recorded` (the checkout's copy now holds that version), `unchanged` (it already did),
        `notCurrent` (another machine sent a newer version since the download, so nothing is recorded and the next
        pull reports again) or `unknown` (the project has no such file). Only the current version is recorded, so a
        late report never sends the file back to an older version.

        This is a write, so a read-only access token is refused. At most {{MemoryLimits.MaxFilesPerPush}} files per
        report. A `404` with problem `type` `{{MemoryProblemTypes.UnknownProject}}` means the project is not yours;
        a `400` with `{{SessionProblemTypes.UnknownMachine}}` means `machineId` is not registered.
        """;

    private static readonly string GetFileDescription =
        $$"""
        One memory file by its id: its project, path, versions and each machine's copy, as `GET /v1/memory/{projectId}`
        lists them. With `content=true`, also `content`: the current version's bytes, as `GET .../content?path=` serves
        them; with `version`, that version's; with `redacted=true`, redacted. An erased file is answered with no content.

        Every memory file has an id that never changes while it exists (ADR 0009): a rename of its project, a move from a
        stand-in to the real project, an erase and a create again all keep it. When a stand-in is replaced and its file is
        taken into the real project's file at the same path, the absorbed file's id keeps finding the file it was taken
        into. The answer's `id` is then that file's own id, not the one asked for, so a client can tell it was redirected
        and record the new one.

        A `404` with problem `type` `{{MemoryProblemTypes.UnknownFile}}` means no file of yours has that id, or it has no
        such version.
        """;

    public static void MapMemoryEndpoints(this WebApplication app)
    {
        var limits = app.UploadLimits();
        // The singular routes predate the plural naming rule (ADR 0009). They stay, unchanged, for clients that use them,
        // and are marked deprecated; new routes go under /v1/memories.
        var memory = app.MapGroup("/v1/memory").RequireAuthorization(SkillEndpoints.Policy).DisableAntiforgery().WithTags(ApiTags.Memory)
            .Deprecated("Memory routes are moving to the plural `/v1/memories` (ADR 0009). A project's files are at `GET /v1/memories?projectId=` and one file at `/v1/memories/{id}`; this route keeps working until a new API major, and gets a plural replacement when it next changes.");
        var memories = app.MapGroup("/v1/memories").RequireAuthorization(SkillEndpoints.Policy).DisableAntiforgery().WithTags(ApiTags.Memory);

        memory.MapPost("", PushAsync)
            .WithName("PushMemory")
            .WithSummary("Back up a project's memory files")
            .WithDescription(PushDescription)
            .WithUploadLimit(limits.MemoryRequestBytes, problemType: null, "a memory push")
            .Produces<MemoryPushResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge);
        memory.MapPut("/{projectId:guid}/files", WriteAsync)
            .WithName("WriteMemoryFile")
            .WithSummary("Create or edit one memory file")
            .WithDescription(WriteDescription)
            .WithMetadata(new RequestSizeLimitAttribute((MemoryFileSizePolicy.MaxBytes * 4 / 3) + (64 * 1024)))
            .Produces<MemoryWriteResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge);
        memory.MapDelete("/{projectId:guid}/files", DeleteAsync)
            .WithName("DeleteMemoryFile")
            .WithSummary("Delete one memory file, keeping or erasing its versions")
            .WithDescription(DeleteDescription)
            .Produces<MemoryDeleteResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);
        memory.MapGet("/{projectId:guid}/files/delete-preview", PreviewDeleteAsync)
            .AllowReadOnlyTokens()
            .WithName("PreviewDeleteMemoryFile")
            .WithSummary("Say what deleting or erasing one memory file removes")
            .WithDescription(
                "What `DELETE /v1/memory/{projectId}/files` with the same `path` and `allVersions` would do, changing nothing: `outcome` " +
                "(`deleted`, `erased` or `unchanged`), how many versions the registry holds (kept by a delete, removed by an erase), " +
                "which machines hold a copy (none is deleted), and `confirm`, the path, which the MCP tool `delete_memory` needs.")
            .Produces<MemoryDeletePreview>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);
        memory.MapPost("/{projectId:guid}/pulled", RecordPulledAsync)
            .WithName("RecordPulledMemory")
            .WithSummary("Record the memory files a pull took")
            .WithDescription(PulledDescription)
            .Produces<MemoryPulledResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);
        memories.MapGet("", ListFilesByQueryAsync)
            .AllowReadOnlyTokens()
            .WithName("ListMemories")
            .WithSummary("List a project's memory files")
            .WithDescription($"As `GET /v1/memory/{{projectId}}`: every memory file of the project, each with its `id`, versions and copies. `projectId` is required. A `404` with problem `type` `{MemoryProblemTypes.UnknownProject}` means the project is not yours or does not exist.")
            .Produces<MemoryProjectFilesResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);
        memories.MapGet("/{id:guid}", GetFileAsync)
            .AllowReadOnlyTokens()
            .WithName("GetMemoryFile")
            .WithSummary("Read one memory file by its id")
            .WithDescription(GetFileDescription)
            .Produces<MemoryFileResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);
        memories.MapPut("/{id:guid}", WriteByIdAsync)
            .WithName("WriteMemoryFileById")
            .WithSummary("Create again or edit one memory file by its id")
            .WithDescription("As `PUT /v1/memory/{projectId}/files`, for the file the id names, at its project and path; the body has no `path`. " +
                $"An id no file of yours has, its own or absorbed, is `404` with `{MemoryProblemTypes.UnknownFile}`.")
            .WithMetadata(new RequestSizeLimitAttribute((MemoryFileSizePolicy.MaxBytes * 4 / 3) + (64 * 1024)))
            .Produces<MemoryWriteResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge);
        memories.MapDelete("/{id:guid}", DeleteByIdAsync)
            .WithName("DeleteMemoryFileById")
            .WithSummary("Delete one memory file by its id, keeping or erasing its versions")
            .WithDescription("As `DELETE /v1/memory/{projectId}/files`, for the file the id names. An erased file keeps its id. " +
                $"An id no file of yours has is `404` with `{MemoryProblemTypes.UnknownFile}`. A read-only access token is refused.")
            .Produces<MemoryDeleteResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);
        memories.MapPost("/{id:guid}/move", MoveAsync)
            .WithName("MoveMemoryFile")
            .WithSummary("Move one memory file to another project, by its id")
            .WithDescription(MoveDescription)
            .Produces<MemoryMoveResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);
        memories.MapPost("/relations", RelationsAsync)
            .AllowReadOnlyTokens()
            .WithName("GetMemoryRelations")
            .WithSummary("Ask how local copies of memory files stand against their base")
            .WithDescription(RelationsDescription)
            .Produces<MemoryRelations>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);
        memories.MapGet("/template", Template)
            .AllowReadOnlyTokens()
            .WithName("GetMemoryTemplate")
            .WithSummary("The text a new memory note starts from")
            .WithDescription(
                "The text a new memory note at `path` starts from (capability `memory-template`): `path` normalised and `text`, today an " +
                "empty note. Reads nothing: a path in use is refused by the create itself. A path that cannot name a memory file is `400`.")
            .Produces<MemoryTemplateResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest);
        memory.MapGet("", ListProjectsAsync)
            .AllowReadOnlyTokens()
            .WithName("ListMemoryProjects")
            .WithSummary("List my projects that have memory")
            .WithDescription("One row per project with backed-up memory, most recently changed first. `standIn` marks the stand-in for a memory folder nobody could place (ADR 0008), which has no checkout to pull into.")
            .Produces<MemoryProjectResponse[]>();
        memory.MapGet("/{projectId:guid}", ListFilesAsync)
            .AllowReadOnlyTokens()
            .WithName("ListProjectMemory")
            .WithSummary("List a project's memory files")
            .WithDescription($"Every memory file of the project, with its versions and each machine's copy (the version it last sent or took in a pull, and when it was deleted there). No content. A `404` with problem `type` `{MemoryProblemTypes.UnknownProject}` means the project is not yours or does not exist.")
            .Produces<MemoryProjectFilesResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound);
        memory.MapGet("/{projectId:guid}/content", GetContentAsync)
            .AllowReadOnlyTokens()
            .WithName("GetProjectMemoryContent")
            .WithSummary("Download a project's memory files")
            .WithDescription(ContentDescription)
            .Produces<MemoryProjectContentResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> GetFileAsync(
        [Description("The file's id, as a listing, a download or a push answer gives it.")] Guid id,
        [Description("`true` to include the content of the current version.")] bool? content,
        [Description("This version's content instead; implies `content`.")] int? version,
        [Description("`true` to redact known secrets from the content.")] bool? redacted,
        ClaimsPrincipal user, MemoryService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.GetFileAsync(caller, id, content ?? false, version, redacted ?? false, cancellationToken);
        return result.Failure switch
        {
            MemoryFailure.None => Results.Ok(MemoryFileResponse.From(result.Value!)),
            MemoryFailure.UnknownFile => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Message, type: MemoryProblemTypes.UnknownFile),
            _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message),
        };
    }

    private static async Task<IResult> WriteByIdAsync(
        [Description("The file's id.")] Guid id, MemoryFileWriteRequest request, [FromHeader(Name = ReportedProvenance.Header), Description(ReportedProvenance.HeaderDescription)] string? provenance,
        ClaimsPrincipal user, MemoryService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user, provenance) is not { } caller)
            return Results.Unauthorized();

        return WriteOutcome(await service.WriteByIdAsync(caller, id, request, cancellationToken));
    }

    private static readonly string RelationsDescription =
        $"""
        Answers, for each local copy of a memory file named in `files` (up to {MemoryAnswerService.MaxRelationFiles}) of the project `projectId`,
        how the file's current version relates to the copy's base (capability `memory-base-relations`, registry#133), so a client keeps no
        copy of the rule. A copy is its `path`, `baseVersion` (the version it last synced; 0 or none when it never synced one) and optionally
        `id`, the file it synced as: a different id means its base numbers another file (one merged into this since).

        Each answer, in the order asked, repeats `path` and `baseVersion` and gives the file's `id`, `currentVersion`, `deletedEverywhere`
        (a pull does not write it) and `relation`: `unchanged` (the current version is the base), `buildsOn` (edited from the base, directly
        or through later versions: a copy still equal to its base may take it), `older` (the base was edited from it), `parallel` (made
        without the base, or no base), `notInRegistry` (the project has no file at the path; `id` is null) or `erased`. Each version's base
        is followed back, so a parallel edit with a higher number is still `parallel`. A `404` with problem `type`
        `{MemoryProblemTypes.UnknownProject}` means the project is not yours. Read-only tokens may ask.
        """;

    private static async Task<IResult> RelationsAsync(MemoryRelationsRequest? request, ClaimsPrincipal user, MemoryAnswerService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.RelationsAsync(caller, request, cancellationToken);
        return result.Failure switch
        {
            MemoryFailure.None => Results.Ok(result.Value),
            MemoryFailure.UnknownProject => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Message, type: MemoryProblemTypes.UnknownProject),
            _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message),
        };
    }

    private static IResult Template([Description("The new note's path in its project's memory folder, with / separators.")] string? path, ClaimsPrincipal user, MemoryAnswerService service)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var template = service.Template(caller, path);
        return template.Text is { } text
            ? Results.Ok(new MemoryTemplateResponse(template.Path!, text))
            : Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: template.Problem);
    }

    private const string MoveDescription =
        "Moves the file to `project` (its id, its name, or its whole origin, ignoring case, as ADR 0010 names a project), optionally to another `path`, keeping its id, versions and " +
        "numbers (capability `memory-move`). One transaction: the file is in one project afterwards, never both or neither. The machines " +
        "that held it stay in the old project, so their copies are dropped and the version that was current becomes the written one: " +
        "the new project's checkouts pull it, and the old project's stop seeing it there (`GET /v1/memories/{id}` says where it went). " +
        $"When the destination already has a file at the path, the move is refused, `409` with problem `type` `{MemoryProblemTypes.PathTaken}` " +
        "and `id` naming that file, unless `merge` is `true`: then that file takes this one in by the stand-in rules of ADR 0008 (every " +
        "version of both kept, erased content stays erased), keeps its own id, and this id reads it. A file erased there takes nothing in " +
        $"and is refused even with `merge`. `404` with `{MemoryProblemTypes.UnknownFile}` for an id you have no file by or an erased file, " +
        $"`{MemoryProblemTypes.UnknownProject}` for a project you have none by; `409` `{MemoryProblemTypes.AmbiguousProject}` when an " +
        "origin fits several. A read-only access token is refused.";

    private static async Task<IResult> MoveAsync(
        [Description("The file's id, or one it absorbed.")] Guid id,
        MemoryMoveRequest request, ClaimsPrincipal user, MemoryService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.MoveAsync(caller, id, request, cancellationToken);
        return result.Failure switch
        {
            MemoryFailure.None => Results.Ok(MemoryMoveResponse.Of(result.Value!)),
            MemoryFailure.UnknownProject => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Message, type: MemoryProblemTypes.UnknownProject),
            MemoryFailure.UnknownFile => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Message, type: MemoryProblemTypes.UnknownFile),
            MemoryFailure.AmbiguousProject => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: result.Message, type: MemoryProblemTypes.AmbiguousProject),
            MemoryFailure.PathTaken => Results.Problem(
                statusCode: StatusCodes.Status409Conflict, title: result.Message, type: MemoryProblemTypes.PathTaken,
                extensions: new Dictionary<string, object?> { ["id"] = result.TakenBy }),
            _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message),
        };
    }

    private static async Task<IResult> DeleteByIdAsync(
        [Description("The file's id.")] Guid id,
        [Description("`true` to erase every version for good; `false` (the default) to keep them.")] bool? allVersions,
        ClaimsPrincipal user, MemoryService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        return DeleteOutcome(await service.DeleteByIdAsync(caller, id, allVersions ?? false, cancellationToken));
    }

    private static async Task<IResult> WriteAsync(
        [Description("The project, as `GET /v1/memory` or `POST /v1/projects/resolve` gives it.")] Guid projectId,
        MemoryWriteRequest request, [FromHeader(Name = ReportedProvenance.Header), Description(ReportedProvenance.HeaderDescription)] string? provenance,
        ClaimsPrincipal user, MemoryService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user, provenance) is not { } caller)
            return Results.Unauthorized();

        return WriteOutcome(await service.WriteAsync(caller, projectId, request, cancellationToken));
    }

    private static IResult WriteOutcome(MemoryResult<MemoryWriteResult> result) =>
        result.Failure switch
        {
            MemoryFailure.None => Results.Ok(MemoryWriteResponse.From(result.Value!)),
            MemoryFailure.UnknownMachine => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message, type: SessionProblemTypes.UnknownMachine),
            MemoryFailure.TooLarge => Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: result.Message, type: MemoryProblemTypes.FileTooLarge),
            MemoryFailure.UnknownProject => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Message, type: MemoryProblemTypes.UnknownProject),
            MemoryFailure.UnknownFile => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Message, type: MemoryProblemTypes.UnknownFile),
            MemoryFailure.Stale or MemoryFailure.Exists => Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: result.Message,
                type: result.Failure == MemoryFailure.Stale ? MemoryProblemTypes.StaleVersion : MemoryProblemTypes.FileExists,
                extensions: new Dictionary<string, object?> { ["currentVersion"] = result.CurrentVersion }),
            _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message),
        };

    private static async Task<IResult> PreviewDeleteAsync(
        [Description("The project, as `GET /v1/memory` or `POST /v1/projects/resolve` gives it.")] Guid projectId,
        [Description("The file's path in the memory folder.")] string? path,
        [Description("`true` for the erase of every version; `false` (the default) for the delete that keeps them.")] bool? allVersions,
        ClaimsPrincipal user, MemoryDeleteService deletes, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var step = await deletes.PreviewAsync(caller, projectId.ToString(), path, allVersions ?? false, cancellationToken);
        return DeletePreviewResults.From(
            step, find => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: find.Message, type: MemoryProblemTypes.UnknownProject),
            MemoryProblemTypes.UnknownFile);
    }

    private static async Task<IResult> DeleteAsync(
        [Description("The project, as `GET /v1/memory` or `POST /v1/projects/resolve` gives it.")] Guid projectId,
        [Description("The file's path in the memory folder.")] string? path,
        [Description("`true` to erase every version for good; `false` (the default) to keep them.")] bool? allVersions,
        ClaimsPrincipal user, MemoryService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        return DeleteOutcome(await service.DeleteAsync(caller, projectId, path, allVersions ?? false, cancellationToken));
    }

    private static IResult DeleteOutcome(MemoryResult<MemoryDeleteResult> result) =>
        result.Failure switch
        {
            MemoryFailure.None => Results.Ok(MemoryDeleteResponse.From(result.Value!)),
            MemoryFailure.UnknownProject => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Message, type: MemoryProblemTypes.UnknownProject),
            MemoryFailure.UnknownFile => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Message, type: MemoryProblemTypes.UnknownFile),
            _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message),
        };

    private static async Task<IResult> PushAsync(
        MemoryPushRequest request, [FromHeader(Name = ReportedProvenance.Header), Description(ReportedProvenance.HeaderDescription)] string? provenance,
        ClaimsPrincipal user, MemoryService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user, provenance) is not { } caller)
            return Results.Unauthorized();

        var result = await service.PushAsync(caller, request, cancellationToken);
        return result.Failure switch
        {
            MemoryFailure.None => Results.Ok(MemoryPushResponse.From(result.Value!)),
            MemoryFailure.UnknownMachine => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message, type: SessionProblemTypes.UnknownMachine),
            MemoryFailure.TooLarge => Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: result.Message, type: MemoryProblemTypes.FileTooLarge),
            _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message),
        };
    }

    private static async Task<IResult> RecordPulledAsync(
        [Description("The project, as `POST /v1/projects/resolve` gave it for the checkout.")] Guid projectId,
        MemoryPulledRequest request, ClaimsPrincipal user, MemoryService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.RecordPulledAsync(caller, projectId, request, cancellationToken);
        return result.Failure switch
        {
            MemoryFailure.None => Results.Ok(MemoryPulledResponse.From(result.Value!)),
            MemoryFailure.UnknownMachine => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message, type: SessionProblemTypes.UnknownMachine),
            MemoryFailure.UnknownProject => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Message, type: MemoryProblemTypes.UnknownProject),
            _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message),
        };
    }

    private static async Task<IResult> ListProjectsAsync(ClaimsPrincipal user, MemoryService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var projects = await service.ListProjectsAsync(caller, cancellationToken);
        return Results.Ok(projects.Select(MemoryProjectResponse.From).ToArray());
    }

    private static Task<IResult> ListFilesByQueryAsync(
        [Description("The project, as `GET /v1/memory` or `protostar project` shows it. Required.")] Guid? projectId,
        ClaimsPrincipal user, MemoryService service, CancellationToken cancellationToken) =>
        projectId is { } project
            ? ListFilesAsync(project, user, service, cancellationToken)
            : Task.FromResult(Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "projectId is required: the project whose memory files to list."));

    private static async Task<IResult> ListFilesAsync(
        [Description("The project, as `GET /v1/memory` or `protostar project` shows it.")] Guid projectId,
        ClaimsPrincipal user, MemoryService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var files = await service.ListFilesAsync(caller, projectId, cancellationToken);
        return files is null
            ? Results.Problem(statusCode: StatusCodes.Status404NotFound, title: $"No project {projectId}.", type: MemoryProblemTypes.UnknownProject)
            : Results.Ok(MemoryProjectFilesResponse.From(files));
    }

    private static async Task<IResult> GetContentAsync(
        [Description("The project, as `GET /v1/memory` shows it.")] Guid projectId,
        [Description("Only this file, by its path in the memory folder.")] string? path,
        [Description("This version of `path` instead of its current one.")] int? version,
        [Description("`true` to redact known secrets from each file's content, as search does; `false` (the default) for the stored bytes.")] bool? redacted,
        ClaimsPrincipal user, MemoryService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.GetContentAsync(caller, projectId, path, version, redacted ?? false, cancellationToken);
        return result.Failure switch
        {
            MemoryFailure.None => Results.Ok(MemoryProjectContentResponse.From(result.Value!)),
            MemoryFailure.UnknownProject => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Message, type: MemoryProblemTypes.UnknownProject),
            MemoryFailure.UnknownFile => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Message, type: MemoryProblemTypes.UnknownFile),
            _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message),
        };
    }
}

/// <summary>Problem <c>type</c> URIs of the memory API (the registry#41 convention: clients branch on these, not on titles).</summary>
public static class MemoryProblemTypes
{
    /// <summary>A pushed file is over the size limit (status <c>413</c>).</summary>
    public const string FileTooLarge = "https://protostar.dev/problems/memory-file-too-large";

    /// <summary>No project with that id among the caller's (status <c>404</c>).</summary>
    public const string UnknownProject = "https://protostar.dev/problems/unknown-project";

    /// <summary>The project has no memory file at that path, or the file has no such version (status <c>404</c>).</summary>
    public const string UnknownFile = "https://protostar.dev/problems/unknown-memory-file";

    /// <summary>Text given for a project matches more than one project with memory and is none's whole name (status <c>409</c>); carries <c>projects</c>.</summary>
    public const string AmbiguousProject = "https://protostar.dev/problems/ambiguous-project";

    /// <summary>A write's base is no longer the file's current version (status <c>409</c>); carries <c>currentVersion</c>.</summary>
    public const string StaleVersion = "https://protostar.dev/problems/stale-memory-version";

    /// <summary>A create named a memory file that is present on some machine or written (status <c>409</c>); carries <c>currentVersion</c>.</summary>
    public const string FileExists = "https://protostar.dev/problems/memory-file-exists";

    /// <summary>A move's destination already has a memory file at the path, and no merge was asked for (status <c>409</c>); carries <c>id</c>, that file's.</summary>
    public const string PathTaken = "https://protostar.dev/problems/memory-path-taken";
}

/// <summary>What a memory move did.</summary>
/// <param name="Id">The file's id now: its own, or for a merge the id of the file it was merged into, which its own id now reads.</param>
/// <param name="From">Where it was: project id, project name and path.</param>
/// <param name="ProjectId">The project it is in now.</param>
/// <param name="ProjectName">Its display name.</param>
/// <param name="Path">Its path now.</param>
/// <param name="Merged">Whether it was merged into a file already at the path.</param>
public sealed record MemoryMoveResponse(Guid Id, MemoryMoveOrigin From, Guid ProjectId, string ProjectName, string Path, bool Merged)
{
    internal static MemoryMoveResponse Of(MemoryMoveResult r) =>
        new(r.Id, new MemoryMoveOrigin(r.FromProjectId, r.FromProjectName, r.FromPath), r.ProjectId, r.ProjectName, r.Path, r.Merged);
}

/// <summary>Where a moved memory file was.</summary>
public sealed record MemoryMoveOrigin(Guid ProjectId, string ProjectName, string Path);

/// <summary>What a memory write did.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="ProjectName">Its short name (ADR 0010).</param>
/// <param name="Path">The file's path.</param>
/// <param name="Change">`created`, `versioned`, or `unchanged`.</param>
/// <param name="Version">The file's current version after the write.</param>
/// <param name="Id">The file's id (ADR 0009).</param>
public sealed record MemoryWriteResponse(Guid ProjectId, string ProjectName, string Path, MemoryFileChange Change, int Version, Guid Id)
{
    internal static MemoryWriteResponse From(MemoryWriteResult r) => new(r.ProjectId, r.ProjectName, r.Path, r.Change, r.Version, r.Id);
}

/// <summary>What a memory delete did.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="ProjectName">Its short name (ADR 0010).</param>
/// <param name="Path">The file's path.</param>
/// <param name="Change">`deleted` (versions kept), `erased` (every version removed), or `unchanged` (it already was).</param>
/// <param name="Versions">How many versions the file keeps after a delete, or how many were erased.</param>
/// <param name="Id">The file's id, which an erased file keeps (ADR 0009).</param>
public sealed record MemoryDeleteResponse(Guid ProjectId, string ProjectName, string Path, MemoryFileChange Change, int Versions, Guid Id)
{
    internal static MemoryDeleteResponse From(MemoryDeleteResult r) => new(r.ProjectId, r.ProjectName, r.Path, r.Change, r.Versions, r.Id);
}

/// <summary>What a memory push did.</summary>
/// <param name="ProjectId">The project the memory was filed under.</param>
/// <param name="ProjectName">Its short name (ADR 0010).</param>
/// <param name="Folder">The folder this machine's copy is filed by: the main worktree for git.</param>
/// <param name="Files">Each file's outcome, sent files first, then deletions, in request order.</param>
public sealed record MemoryPushResponse(Guid ProjectId, string ProjectName, string Folder, IReadOnlyList<MemoryFileOutcomeResponse> Files)
{
    internal static MemoryPushResponse From(MemoryPushResult r) =>
        new(r.ProjectId, r.ProjectName, r.Folder, r.Files.Select(f => new MemoryFileOutcomeResponse(f.Path, f.Change, f.Version, f.Id)).ToList());
}

/// <summary>One file's outcome.</summary>
/// <param name="Path">The file's path.</param>
/// <param name="Change">`created`, `versioned`, `unchanged`, `markedDeleted`, `unknown` (a deletion of a path the registry has no file for), or `erased` (the file or this content was erased; nothing recorded).</param>
/// <param name="Version">The version this machine's copy now points at; absent for `unknown` and `erased`.</param>
/// <param name="Id">The file's id (ADR 0009); absent for `unknown`.</param>
public sealed record MemoryFileOutcomeResponse(string Path, MemoryFileChange Change, int? Version, Guid? Id);

/// <summary>What recording a pull did.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="ProjectName">Its short name (ADR 0010).</param>
/// <param name="Folder">The folder the checkout's copies are filed by: the main worktree for git.</param>
/// <param name="Files">Each reported file's outcome, in request order.</param>
public sealed record MemoryPulledResponse(Guid ProjectId, string ProjectName, string Folder, IReadOnlyList<MemoryPulledOutcomeResponse> Files)
{
    internal static MemoryPulledResponse From(MemoryPulledResult r) =>
        new(r.ProjectId, r.ProjectName, r.Folder, r.Files.Select(f => new MemoryPulledOutcomeResponse(f.Path, f.Change, f.Version, f.Id)).ToList());
}

/// <summary>One reported file's outcome.</summary>
/// <param name="Path">The file's path.</param>
/// <param name="Change">`recorded`, `unchanged`, `notCurrent` or `unknown`.</param>
/// <param name="Version">The version reported.</param>
/// <param name="Id">The file's id (ADR 0009); absent for `unknown`.</param>
public sealed record MemoryPulledOutcomeResponse(string Path, MemoryPulledChange Change, int Version, Guid? Id);

/// <summary>A project that has memory.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="ProjectName">Its short name (ADR 0010).</param>
/// <param name="Files">How many memory files it has, deleted ones included.</param>
/// <param name="Versions">How many versions across them.</param>
/// <param name="Machines">How many machines hold or held memory for it: those that backed it up, and those that recorded a pull.</param>
/// <param name="UpdatedAt">When any of its files last changed.</param>
/// <param name="StandIn">Whether it is the stand-in for a memory folder nobody could place (ADR 0008), so no machine has a checkout to pull it into.</param>
/// <param name="ProjectOrigin">Where the project was seen from: a remote or a folder (ADR 0010). Display only.</param>
public sealed record MemoryProjectResponse(Guid ProjectId, string ProjectName, int Files, int Versions, int Machines, DateTimeOffset UpdatedAt, bool StandIn, string ProjectOrigin)
{
    internal static MemoryProjectResponse From(MemoryProjectSummary s) => new(s.ProjectId, s.ProjectName, s.Files, s.Versions, s.Machines, s.UpdatedAt, s.StandIn, s.ProjectOrigin);
}

/// <summary>A project's memory files, by path.</summary>
public sealed record MemoryProjectFilesResponse(Guid ProjectId, string ProjectName, IReadOnlyList<MemoryFileView> Files)
{
    internal static MemoryProjectFilesResponse From(MemoryProjectFiles f) => new(f.ProjectId, f.ProjectName, f.Files);
}

/// <summary>A project's memory files with their content.</summary>
public sealed record MemoryProjectContentResponse(Guid ProjectId, string ProjectName, IReadOnlyList<MemoryFileContent> Files)
{
    internal static MemoryProjectContentResponse From(MemoryProjectContent c) => new(c.ProjectId, c.ProjectName, c.Files);
}

/// <summary>One memory file found by id: where it is filed, its versions and copies, and the content asked for.</summary>
/// <param name="Id">The file's own id. It differs from the id in the request when that one was absorbed into this file (ADR 0009).</param>
/// <param name="ProjectId">The project the file is filed under now.</param>
/// <param name="ProjectName">Its short name (ADR 0010).</param>
/// <param name="Path">The file's path in the memory folder.</param>
/// <param name="Versions">Every version, oldest first, without content.</param>
/// <param name="Copies">Each machine's copy: the version it holds, and when it was deleted there.</param>
/// <param name="UpdatedAt">When a version was added or a copy changed.</param>
/// <param name="DeletedAt">When the file was deleted for every machine; absent while it is not.</param>
/// <param name="Erased">Whether every version was erased.</param>
/// <param name="Content">The version read, with <c>content=true</c> or <c>version</c>; absent otherwise, and for an erased file.</param>
public sealed record MemoryFileResponse(
    Guid Id, Guid ProjectId, string ProjectName, string Path, IReadOnlyList<MemoryVersionView> Versions, IReadOnlyList<MemoryCopyView> Copies,
    DateTimeOffset UpdatedAt, DateTimeOffset? DeletedAt, bool Erased, MemoryFileContent? Content)
{
    internal static MemoryFileResponse From(MemoryFileDetail d) =>
        new(d.File.Id, d.ProjectId, d.ProjectName, d.File.Path, d.File.Versions, d.File.Copies, d.File.UpdatedAt, d.File.DeletedAt, d.File.Erased, d.Content);
}

/// <summary>What a new memory note starts from: its path and its text.</summary>
public sealed record MemoryTemplateResponse(string Path, string Text);
