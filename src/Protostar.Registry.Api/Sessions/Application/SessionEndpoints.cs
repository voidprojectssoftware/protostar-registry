using System.ComponentModel;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Search;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Sessions;

/// <summary>The machine and transcript API: register machines, back up transcripts chunk by chunk, list and read them.</summary>
/// <remarks>Every endpoint acts on the caller's own data only. The handlers stay thin; <see cref="TranscriptService"/> does the work.</remarks>
public static class SessionEndpoints
{
    private const string AppendDescription =
        $$"""
        Appends the next chunk of a transcript. Transcripts are append-only, so each chunk must start exactly
        where the stored content ends: pass the current `revision` and the `offset` equal to its `length`.
        To start over because the local file was rewritten rather than appended, send `revision` + 1 with
        `offset` 0; earlier revisions are kept.

        The body is the raw bytes, at most 16 MiB uncompressed. It may end in the middle of a line (capability
        `mid-line-chunks`, ADR 0024): the registry parses that line once the chunk that ends it arrives. Send `Content-Encoding: gzip` or `Content-Encoding: zstd` to upload it compressed, and `X-Content-SHA256`
        (hex SHA-256 of the uncompressed bytes) to have the registry verify it. Send
        `Protostar-Session-Ended: true` on the last chunk of a session that ended, so the registry compacts its storage now.

        A `409` means the chunk was not at the current position, usually because an earlier upload partly
        succeeded or another process got there first. Its body carries the position to resume from.

        A `404` with problem `type` `{{SessionProblemTypes.UnknownTranscript}}` means the registry does
        not know the transcript: register it with `PUT` first. A `400` with problem `type`
        `{{SessionProblemTypes.UnknownMachine}}` means `machineId` is not registered: register it with
        `PUT /v1/machines/{machineId}` and retry.
        """;

    private static readonly string LookupDescription =
        $"""
        Answers, for up to {TranscriptService.MaxLookup} transcripts at once, whether the registry holds each one and
        where its stored content ends, so a client can check its backups without one request per transcript.

        The answer has one entry per requested transcript, in request order. A transcript the caller does not own, or
        whose harness or key is not valid, is reported as not `known`, the same as one that was never registered.

        A transcript whose session its owner deleted is not `known` and is `deleted`: do not send it again. Give a
        subagent's `parentKey` to have it answered for the subagent too.
        """;

    private const string DownloadDescription =
        """
        Streams the current revision's content, in order.

        By default the content is exactly as stored: the original JSONL bytes, which backups, restores and
        verification rely on. Pass `redacted=true` to read it as a person or an agent should: each line has
        known secrets (tokens, keys, passwords) replaced by a marker such as `[redacted:github-token]`, the
        same redaction search applies. Secrets are redacted inside JSON string values, so every line that was
        JSON is still JSON; a line with nothing to redact is unchanged, byte for byte. A value under a name that
        says it is secret (`password`, `api_key`, ...) is replaced whole, and a string the redactor cannot finish
        scanning in time is replaced whole by `[redacted:unscannable]` rather than served as it was.
        """;

    private const string UnknownMachineResponse =
        $"Invalid request. When the machine is not registered, the problem `type` is `{SessionProblemTypes.UnknownMachine}`; register it with `PUT /v1/machines/{{machineId}}` and retry.";

    private const string ListDescription =
        """
        Lists sessions (or subagents) from every machine, most recently active first. Page with `before`, passing the
        last item's `lastActivityAt`.

        To find a session from the start of its id, pass `keyPrefix`: the result is every match, up to `limit`, so a
        client that asks for one more than it will show can tell a unique prefix from an ambiguous one in one request.
        """;

    private const string SkillsDescription =
        """
        Lists the skills the transcript invoked, earliest first used first: through the Skill tool, or by the user typing
        the skill's slash command. A session's list includes what its subagents invoked.

        Each name is matched to your skills in the registry: your personal skills first, then the session's project,
        as Claude Code loads them.
        A transcript records only the name, so `version` is inferred: the newest version pushed no later than two
        minutes after the session last used the skill (`versionInferred` is then `true`). The two minutes allow for the
        CLI's capture hook, which backs a skill up just after it is used, so a skill edited and then used reports the
        edited version. With no version pushed by then, `version` is absent. A plugin skill (`plugin:skill`) matches nothing. A skill since deleted is reported with `deleted: true`.
        Only names, counts and times are kept, never the arguments a skill was invoked with.
        """;

    private const string AgentsDescription =
        """
        Lists the custom agents the transcript delegated to (Agent or Task tool calls, by `subagent_type`), earliest
        first used first. A session's list includes what its subagents delegated to.

        Only your own agents are listed: a name is matched to your agents in the registry, the session's project first,
        then your personal agents, as Claude Code loads them (the reverse of skills). Built-in agent types
        (`general-purpose`, `Explore`, `Plan`, ...) and plugin agents (`plugin:agent`) match nothing and are left out.
        `projectId` is the project of the agent matched, absent for a personal agent.
        A transcript records only the name, so `version` is inferred: the newest version pushed no later than two
        minutes after the session ended (`versionInferred` is then `true`). The CLI backs agents up when a session ends,
        and Claude Code loads them when it starts, so the end, not the use, is when the version used reaches the
        registry. With no version pushed by then, `version` is absent. An agent since deleted is reported with
        `deleted: true`. Only names, counts and times are kept, never the prompt an agent was given.
        """;

    private const string DeleteDescription =
        $$"""
        Deletes one of your sessions for good: the session, its subagents, their search entries and their stored content.
        It cannot be undone, except from a backup of the registry made before.

        The registry keeps only the session's key, so that nothing backs it up again: registering the session or one of
        its subagents is then refused with `410` and problem `type` `{{SessionProblemTypes.DeletedTranscript}}`, as is a
        chunk sent for the session, and a lookup answers `deleted: true`. A subagent cannot be deleted on its own.
        """;

    private const string DeletedTranscriptResponse =
        $"The session was deleted by its owner. The problem `type` is `{SessionProblemTypes.DeletedTranscript}`; do not send it again.";

    private const string ByKeyDeprecation =
        "One transcript is addressed by its id (ADR 0009): `GET /v1/transcripts/{id}`, `.../content`, `.../skills`, `.../agents`, " +
        "`.../delete-preview` and `DELETE /v1/transcripts/{id}`; the list, a lookup and every answer here give its `id`. This route keeps " +
        "working until a new API major.";

    private const string UnknownTranscriptByIdResponse =
        $"No transcript of yours has that id. The problem `type` is `{SessionProblemTypes.UnknownTranscript}`.";

    private const string UnknownTranscriptResponse =
        $"No transcript with that harness and key. The problem `type` is `{SessionProblemTypes.UnknownTranscript}`.";

    public static void MapSessionEndpoints(this WebApplication app)
    {
        var limits = app.UploadLimits();
        var v1 = app.MapGroup("/v1").RequireAuthorization(SkillEndpoints.Policy).DisableAntiforgery();

        var machines = v1.MapGroup("/machines").WithTags(ApiTags.Machines);
        machines.MapPut("/{machineId:guid}", RegisterMachineAsync)
            .WithName("RegisterMachine")
            .WithSummary("Register this machine")
            .WithDescription("Registers a machine under an id the client generated, or updates its name and OS. Idempotent, including under concurrency: when several requests register the same new id at once, one gets `201` and the rest get `200`, all naming the one machine.")
            .Produces<MachineResponse>(StatusCodes.Status201Created)
            .Produces<MachineResponse>()
            .WithResponseDescription(StatusCodes.Status201Created, "The machine was registered.")
            .WithResponseDescription(StatusCodes.Status200OK, "The machine was already registered; its details were updated.")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .WithResponseDescription(StatusCodes.Status400BadRequest, "The id is all zeros. Generate a random id once and keep it.");
        machines.MapGet("", ListMachinesAsync)
            .AllowReadOnlyTokens()
            .WithName("ListMachines")
            .WithSummary("List my machines")
            .Produces<MachineResponse[]>();

        // The harness-and-key routes predate ADR 0009, under which one resource is /v1/<resources>/{id}. The reads and the delete have id
        // routes and are deprecated; they keep working. Registering and appending are not: the harness's key is what a machine knows of a
        // transcript before the registry has given it an id, so the capture path stays on it.
        var transcripts = v1.MapGroup("/transcripts/{harness}/{key}").WithTags(ApiTags.Transcripts);
        var byId = v1.MapGroup("/transcripts/{id:guid}").WithTags(ApiTags.Transcripts);
        byId.MapGet("", GetByIdAsync)
            .AllowReadOnlyTokens()
            .WithName("GetTranscriptById")
            .WithSummary("Get a transcript's summary by its id")
            .WithDescription(
                "As `GET /v1/transcripts/{harness}/{key}`, for the transcript the id names. Every transcript has an id the registry gives it, " +
                "apart from the harness's own key (ADR 0009): a registration from another machine and a move of its folder to another project " +
                "keep it. A deleted session's id finds nothing.")
            .Produces<TranscriptDetailResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithResponseDescription(StatusCodes.Status404NotFound, UnknownTranscriptByIdResponse);
        byId.MapGet("/content", DownloadByIdAsync)
            .AllowReadOnlyTokens()
            .WithName("DownloadTranscriptContentById")
            .WithSummary("Download a transcript by its id")
            .WithDescription("As `GET /v1/transcripts/{harness}/{key}/content`, for the transcript the id names.")
            .Produces<string>(StatusCodes.Status200OK, "application/x-ndjson")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithResponseDescription(StatusCodes.Status404NotFound, UnknownTranscriptByIdResponse);
        byId.MapGet("/skills", GetSkillsByIdAsync)
            .AllowReadOnlyTokens()
            .WithName("GetTranscriptSkillsById")
            .WithSummary("List the skills a session used, by its id")
            .WithDescription("As `GET /v1/transcripts/{harness}/{key}/skills`, for the transcript the id names.")
            .Produces<TranscriptSkillsResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithResponseDescription(StatusCodes.Status404NotFound, UnknownTranscriptByIdResponse);
        byId.MapGet("/agents", GetAgentsByIdAsync)
            .AllowReadOnlyTokens()
            .WithName("GetTranscriptAgentsById")
            .WithSummary("List the custom agents a session used, by its id")
            .WithDescription("As `GET /v1/transcripts/{harness}/{key}/agents`, for the transcript the id names.")
            .Produces<TranscriptAgentsResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithResponseDescription(StatusCodes.Status404NotFound, UnknownTranscriptByIdResponse);
        byId.MapGet("/delete-preview", PreviewDeleteByIdAsync)
            .AllowReadOnlyTokens()
            .WithName("PreviewDeleteSessionById")
            .WithSummary("Say what deleting a session removes, by its id")
            .WithDescription(
                "As `GET /v1/transcripts/{harness}/{key}/delete-preview`, for the session the id names: what `DELETE /v1/transcripts/{id}` " +
                "would remove, changing nothing. `id` is the session's id, `key` its harness key, and `confirm` that whole key.")
            .Produces<SessionDeletePreview>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithResponseDescription(StatusCodes.Status404NotFound, UnknownTranscriptByIdResponse);
        byId.MapDelete("", DeleteByIdAsync)
            .WithName("DeleteSessionById")
            .WithSummary("Delete a session for good, by its id")
            .WithDescription("As `DELETE /v1/transcripts/{harness}/{key}`, for the session the id names. A subagent's id is refused with `400`.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithResponseDescription(StatusCodes.Status404NotFound, UnknownTranscriptByIdResponse);

        transcripts.MapPut("", RegisterTranscriptAsync)
            .WithName("RegisterTranscript")
            .WithSummary("Register a transcript")
            .WithDescription("Registers a transcript before its first chunk, or refreshes where it lives. Returns the position the next chunk must start at.")
            .Produces<TranscriptPositionResponse>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .WithResponseDescription(StatusCodes.Status400BadRequest, UnknownMachineResponse)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .WithResponseDescription(StatusCodes.Status409Conflict, "Already registered as a different kind (session versus subagent).")
            .ProducesProblem(StatusCodes.Status410Gone)
            .WithResponseDescription(StatusCodes.Status410Gone, DeletedTranscriptResponse);
        transcripts.MapPost("/content", AppendAsync)
            .WithName("AppendTranscriptContent")
            .WithSummary("Append a chunk to a transcript")
            .WithDescription(AppendDescription)
            // The chunk as sent (UploadLimits:TranscriptChunkBytes); the server allows 1 MiB past it so a chunked body over the limit
            // gets the service's own refusal.
            .WithUploadLimit(limits.TranscriptChunkBytes, problemType: null, "a transcript chunk", slack: 1024 * 1024)
            .Accepts<byte[]>("application/octet-stream")
            .Produces<TranscriptPositionResponse>()
            .WithResponseDescription(StatusCodes.Status200OK, "The chunk was stored. The body is the new position.")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .WithResponseDescription(StatusCodes.Status400BadRequest, UnknownMachineResponse)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithResponseDescription(StatusCodes.Status404NotFound, UnknownTranscriptResponse)
            .Produces<TranscriptPositionProblem>(StatusCodes.Status409Conflict, "application/problem+json")
            .WithResponseDescription(StatusCodes.Status409Conflict, "The chunk was not at the current position; `revision` and `length` say where to resume.")
            .ProducesProblem(StatusCodes.Status410Gone)
            .WithResponseDescription(StatusCodes.Status410Gone, DeletedTranscriptResponse)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge);
        transcripts.MapPost("/ended", EndedAsync)
            .WithName("TranscriptEnded")
            .WithSummary("Say a transcript's session ended")
            .WithDescription(
                "Says the session ended when there is no chunk left to carry `Protostar-Session-Ended: true`, usually because the " +
                "last turn's push already sent everything. The registry compacts the transcript's storage straight after, off the " +
                "request, as it does for the header. Send it for the session and for each subagent. It changes no data, so it is " +
                "idempotent; a repeat, or a transcript with nothing to compact, is harmless. Capability `session-ended-endpoint`.")
            .Produces(StatusCodes.Status204NoContent)
            .WithResponseDescription(StatusCodes.Status204NoContent, "The transcript is queued for compaction.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithResponseDescription(StatusCodes.Status404NotFound, UnknownTranscriptResponse);
        transcripts.MapDelete("", DeleteAsync)
            .Deprecated(ByKeyDeprecation)
            .WithName("DeleteSession")
            .WithSummary("Delete a session for good")
            .WithDescription(DeleteDescription)
            .Produces(StatusCodes.Status204NoContent)
            .WithResponseDescription(StatusCodes.Status204NoContent, "The session, its subagents and their content are gone.")
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .WithResponseDescription(StatusCodes.Status400BadRequest, "The key names a subagent. A subagent is deleted with its session.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithResponseDescription(StatusCodes.Status404NotFound, UnknownTranscriptResponse);
        transcripts.MapGet("/delete-preview", PreviewDeleteAsync)
            .Deprecated(ByKeyDeprecation)
            .AllowReadOnlyTokens()
            .WithName("PreviewDeleteSession")
            .WithSummary("Say what deleting a session removes")
            .WithDescription(
                "What `DELETE /v1/transcripts/{harness}/{key}` would remove, changing nothing: the session's title, project, machine, " +
                "dates, stored size with its subagents', how many subagent transcripts go with it, its `id` and `key`, and `confirm`, its whole key, which the " +
                "MCP tool `delete_session` needs.")
            .Produces<SessionDeletePreview>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .WithResponseDescription(StatusCodes.Status400BadRequest, "The key names a subagent. A subagent is deleted with its session.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithResponseDescription(StatusCodes.Status404NotFound, UnknownTranscriptResponse);
        transcripts.MapGet("/content", DownloadAsync)
            .Deprecated(ByKeyDeprecation)
            .AllowReadOnlyTokens()
            .WithName("DownloadTranscriptContent")
            .WithSummary("Download a transcript")
            .WithDescription(DownloadDescription)
            .Produces<string>(StatusCodes.Status200OK, "application/x-ndjson")
            .WithResponseDescription(StatusCodes.Status200OK, "The transcript's JSONL: as stored, or with secrets redacted when `redacted=true`.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithResponseDescription(StatusCodes.Status404NotFound, UnknownTranscriptResponse);
        transcripts.MapGet("", GetAsync)
            .Deprecated(ByKeyDeprecation)
            .AllowReadOnlyTokens()
            .WithName("GetTranscript")
            .WithSummary("Get a transcript's summary")
            .WithDescription("Returns what the registry parsed from the transcript, and for a session, its subagents.")
            .Produces<TranscriptDetailResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithResponseDescription(StatusCodes.Status404NotFound, UnknownTranscriptResponse);

        transcripts.MapGet("/skills", GetSkillsAsync)
            .Deprecated(ByKeyDeprecation)
            .AllowReadOnlyTokens()
            .WithName("GetTranscriptSkills")
            .WithSummary("List the skills a session used")
            .WithDescription(SkillsDescription)
            .Produces<TranscriptSkillsResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithResponseDescription(StatusCodes.Status404NotFound, UnknownTranscriptResponse);

        transcripts.MapGet("/agents", GetAgentsAsync)
            .Deprecated(ByKeyDeprecation)
            .AllowReadOnlyTokens()
            .WithName("GetTranscriptAgents")
            .WithSummary("List the custom agents a session used")
            .WithDescription(AgentsDescription)
            .Produces<TranscriptAgentsResponse>()
            .ProducesProblem(StatusCodes.Status404NotFound)
            .WithResponseDescription(StatusCodes.Status404NotFound, UnknownTranscriptResponse);

        v1.MapPost("/transcripts/lookup", LookupAsync)
            .WithTags(ApiTags.Transcripts)
            .AllowReadOnlyTokens()
            .WithName("LookUpTranscripts")
            .WithSummary("Look up many transcripts' positions at once")
            .WithDescription(LookupDescription)
            .Produces<TranscriptLookupResponse[]>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .WithResponseDescription(StatusCodes.Status400BadRequest, $"More than {TranscriptService.MaxLookup} transcripts in one request.");

        v1.MapGet("/transcripts", ListAsync)
            .WithTags(ApiTags.Transcripts)
            .AllowReadOnlyTokens()
            .WithName("ListTranscripts")
            .WithSummary("List my transcripts")
            .WithDescription(ListDescription)
            .Produces<TranscriptResponse[]>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .WithResponseDescription(StatusCodes.Status400BadRequest, "`since` or `before` is not a time, or `keyPrefix` is too short or holds a character no key can.")
            .WithDateTimeQueryParameters("since", "before");
    }

    private static async Task<IResult> RegisterMachineAsync(
        [Description("The machine's id, generated by the client once and kept.")] Guid machineId,
        RegisterMachineRequest request, ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.RegisterMachineAsync(caller, machineId, request.Name, request.OperatingSystem, cancellationToken);
        if (result.Failure != TranscriptFailure.None)
            return Failure(result);

        var (machine, created) = result.Value;
        var response = MachineResponse.From(machine);
        return created ? Results.Created($"/v1/machines/{machine.Id}", response) : Results.Ok(response);
    }

    private static async Task<IResult> ListMachinesAsync(ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var machines = await service.ListMachinesAsync(caller, cancellationToken);
        return Results.Ok(machines.Select(MachineResponse.From).ToArray());
    }

    private static async Task<IResult> RegisterTranscriptAsync(
        [Description("The harness that wrote the transcript, for example `claude-code`.")] string harness,
        [Description("The transcript's id within the harness: a session id, or `<session id>.<agent id>` for a subagent.")] string key,
        RegisterTranscriptRequest request,
        [FromHeader(Name = ReportedProvenance.Header), Description(ReportedProvenance.HeaderDescription)] string? provenance,
        ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user, provenance) is not { } caller)
            return Results.Unauthorized();

        var result = await service.RegisterTranscriptAsync(caller, harness, key, request, cancellationToken);
        return result.Failure == TranscriptFailure.None ? Results.Ok(TranscriptPositionResponse.From(result.Value!)) : Failure(result);
    }

    private static async Task<IResult> AppendAsync(
        [Description("The harness that wrote the transcript.")] string harness,
        [Description("The transcript's key.")] string key,
        [Description("The revision the chunk belongs to: the current one, or the current one + 1 to start over.")] int revision,
        [Description("Where the chunk starts: the current `length`, or 0 when starting a new revision.")] long offset,
        [Description("The registered machine sending the chunk.")] Guid machineId,
        [FromHeader(Name = "Content-Encoding"), Description("`gzip` or `zstd` when the body is compressed; any other encoding is refused.")] string? contentEncoding,
        [FromHeader(Name = "X-Content-SHA256"), Description("Hex SHA-256 of the uncompressed chunk, to verify it arrived intact.")] string? contentSha256,
        [FromHeader(Name = "Protostar-Session-Ended"), Description("`true` when the session ended with this chunk, so the registry compacts it now.")] string? sessionEnded,
        HttpRequest request, ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.AppendAsync(caller, harness, key, revision, offset, machineId, request.Body, contentEncoding, contentSha256, sessionEnded, cancellationToken);
        return result.Failure == TranscriptFailure.None ? Results.Ok(TranscriptPositionResponse.From(result.Value!)) : Failure(result);
    }

    private static async Task<IResult> EndedAsync(
        [Description("The harness that wrote the transcript.")] string harness,
        [Description("The transcript's key: a session's or a subagent's.")] string key,
        ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.EndedAsync(caller, harness, key, cancellationToken);
        return result.Failure == TranscriptFailure.None ? Results.NoContent() : Failure(result);
    }

    private static async Task<IResult> DeleteAsync(
        [Description("The harness that wrote the session.")] string harness,
        [Description("The session's key. A subagent's key is refused.")] string key,
        ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.DeleteAsync(caller, harness, key, cancellationToken);
        return result.Failure == TranscriptFailure.None ? Results.NoContent() : Failure(result);
    }

    private static async Task<IResult> PreviewDeleteAsync(
        [Description("The harness that wrote the session.")] string harness,
        [Description("The session's key. A subagent's key is refused.")] string key,
        ClaimsPrincipal user, SessionDeleteService deletes, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var step = await deletes.PreviewAsync(caller, harness, key, cancellationToken);
        return DeletePreviewResults.From(step, _ => Failure(TranscriptResult<Transcript>.NotFound()), SessionProblemTypes.UnknownTranscript);
    }

    private static async Task<IResult> PreviewDeleteByIdAsync(
        [Description("The session's id, as the list gives it.")] Guid id,
        ClaimsPrincipal user, SessionDeleteService deletes, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var step = await deletes.PreviewAsync(caller, id, cancellationToken);
        return DeletePreviewResults.From(step, _ => Failure(TranscriptResult<Transcript>.NotFound(id)), SessionProblemTypes.UnknownTranscript);
    }

    private static async Task<IResult> DownloadAsync(
        [Description("The harness that wrote the transcript.")] string harness,
        [Description("The transcript's key.")] string key,
        [Description("`true` to redact secrets from the content before it is sent; `false` (the default) for the stored bytes.")] bool? redacted,
        ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var opened = await service.OpenAsync(caller, harness, key, cancellationToken);
        if (opened is not { } found)
            return Failure(TranscriptResult<Transcript>.NotFound());

        return Results.Stream(
            stream => service.CopyContentAsync(found.Chunks, redacted ?? false, stream, cancellationToken),
            "application/x-ndjson",
            fileDownloadName: $"{found.Transcript.Key.Value}.jsonl");
    }

    private static async Task<IResult> GetAsync(
        [Description("The harness that wrote the transcript.")] string harness,
        [Description("The transcript's key.")] string key,
        ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.GetAsync(caller, harness, key, cancellationToken);
        if (result.Failure != TranscriptFailure.None)
            return Failure(result);

        var (view, subagents) = result.Value;
        return Results.Ok(TranscriptDetailResponse.From(view, subagents));
    }

    private static async Task<IResult> GetSkillsAsync(
        [Description("The harness that wrote the transcript.")] string harness,
        [Description("The transcript's key.")] string key,
        ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.GetSkillsAsync(caller, harness, key, cancellationToken);
        if (result.Failure != TranscriptFailure.None)
            return Failure(result);

        var (transcript, skills) = result.Value;
        return Results.Ok(TranscriptSkillsResponse.From(transcript, skills));
    }

    private static async Task<IResult> GetAgentsAsync(
        [Description("The harness that wrote the transcript.")] string harness,
        [Description("The transcript's key.")] string key,
        ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.GetAgentsAsync(caller, harness, key, cancellationToken);
        if (result.Failure != TranscriptFailure.None)
            return Failure(result);

        var (transcript, agents) = result.Value;
        return Results.Ok(TranscriptAgentsResponse.From(transcript, agents));
    }

    private static async Task<IResult> GetByIdAsync(
        [Description("The transcript's id, as the list, a lookup or a registration gives it.")] Guid id,
        ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.GetByIdAsync(caller, id, cancellationToken);
        if (result.Failure != TranscriptFailure.None)
            return Failure(result);

        var (view, subagents) = result.Value;
        return Results.Ok(TranscriptDetailResponse.From(view, subagents));
    }

    private static async Task<IResult> DownloadByIdAsync(
        [Description("The transcript's id.")] Guid id,
        [Description("`true` to redact secrets from the content before it is sent; `false` (the default) for the stored bytes.")] bool? redacted,
        ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        if (await service.OpenByIdAsync(caller, id, cancellationToken) is not { } found)
            return Failure(TranscriptResult<Transcript>.NotFound(id));

        return Results.Stream(
            stream => service.CopyContentAsync(found.Chunks, redacted ?? false, stream, cancellationToken),
            "application/x-ndjson",
            fileDownloadName: $"{found.Transcript.Key.Value}.jsonl");
    }

    private static async Task<IResult> GetSkillsByIdAsync(
        [Description("The transcript's id.")] Guid id, ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.GetSkillsByIdAsync(caller, id, cancellationToken);
        if (result.Failure != TranscriptFailure.None)
            return Failure(result);

        var (transcript, skills) = result.Value;
        return Results.Ok(TranscriptSkillsResponse.From(transcript, skills));
    }

    private static async Task<IResult> GetAgentsByIdAsync(
        [Description("The transcript's id.")] Guid id, ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.GetAgentsByIdAsync(caller, id, cancellationToken);
        if (result.Failure != TranscriptFailure.None)
            return Failure(result);

        var (transcript, agents) = result.Value;
        return Results.Ok(TranscriptAgentsResponse.From(transcript, agents));
    }

    private static async Task<IResult> DeleteByIdAsync(
        [Description("The session's id. A subagent's id is refused.")] Guid id, ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.DeleteByIdAsync(caller, id, cancellationToken);
        return result.Failure == TranscriptFailure.None ? Results.NoContent() : Failure(result);
    }

    private static async Task<IResult> LookupAsync(
        TranscriptLookupRequest request, ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.LookupAsync(caller, request.Transcripts ?? [], cancellationToken);
        return result.Failure == TranscriptFailure.None ? Results.Ok(result.Value) : Failure(result);
    }

    private static async Task<IResult> ListAsync(
        ClaimsPrincipal user, TranscriptService service, CancellationToken cancellationToken,
        [Description("`session` (default) or `subagent`.")] TranscriptKind kind = TranscriptKind.Session,
        [Description("Only this harness, for example `claude-code`.")] string? harness = null,
        [Description("Only transcripts from this machine.")] Guid? machine = null,
        [Description("Only sessions in this project: its name or id, or text its name or origin contains, for example `protostar`.")] string? project = null,
        [Description("Only transcripts active at or after this time, with any offset; one without an offset is UTC.")] string? since = null,
        [Description("Only transcripts last active before this time; pass the previous page's last `lastActivityAt`.")] string? before = null,
        [Description("Page size, 1 to 200.")] int limit = 50,
        [Description("Only transcripts whose key starts with this, ignoring case: at least 4 characters. Ask for one more than you will show to know whether there are more.")] string? keyPrefix = null)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.ListAsync(caller, new TranscriptListRequest(kind, harness, machine, project, since, before, limit, keyPrefix), cancellationToken);
        return result.Failure == TranscriptFailure.None ? Results.Ok(result.Value!.Select(TranscriptResponse.From).ToArray()) : Failure(result);
    }

    private static IResult Failure<T>(TranscriptResult<T> result) => result.Failure switch
    {
        TranscriptFailure.UnknownMachine => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message, type: SessionProblemTypes.UnknownMachine),
        TranscriptFailure.NotFound => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Message, type: SessionProblemTypes.UnknownTranscript),
        TranscriptFailure.Deleted => Results.Problem(statusCode: StatusCodes.Status410Gone, title: result.Message, type: SessionProblemTypes.DeletedTranscript),
        TranscriptFailure.Conflict => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: result.Message),
        TranscriptFailure.TooLarge => Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: result.Message),
        TranscriptFailure.Mismatch => Results.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: result.Message,
            extensions: new Dictionary<string, object?>
            {
                ["revision"] = result.Current!.Revision,
                ["length"] = result.Current.Length,
            }),
        _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message),
    };

}

/// <summary>Problem <c>type</c> URIs that identify a refusal independently of its title.</summary>
/// <remarks>
/// Clients branch on these, not on the title text, which is for people. The titles stay as they were because
/// released clients match them. The URIs are identifiers and need not resolve.
/// </remarks>
public static class SessionProblemTypes
{
    /// <summary>The request named a machine the caller has not registered (status <c>400</c>).</summary>
    public const string UnknownMachine = "https://protostar.dev/problems/unknown-machine";

    /// <summary>No transcript with that harness and key (status <c>404</c>).</summary>
    public const string UnknownTranscript = "https://protostar.dev/problems/unknown-transcript";

    /// <summary>The transcript's session was deleted by its owner, so it is not taken again (status <c>410</c>).</summary>
    public const string DeletedTranscript = "https://protostar.dev/problems/deleted-transcript";

    /// <summary>The start of an id given for a session matches more than one session (status <c>409</c>); carries <c>candidates</c>.</summary>
    public const string AmbiguousSession = "https://protostar.dev/problems/ambiguous-session";
}

/// <summary>A machine's details as sent when registering it.</summary>
/// <param name="Name">A display name, usually the host name.</param>
/// <param name="OperatingSystem">For example <c>linux</c>, <c>windows</c> or <c>macos</c>.</param>
public sealed record RegisterMachineRequest(string Name, string OperatingSystem);

/// <summary>A registered machine.</summary>
/// <param name="Id">The client-generated id.</param>
/// <param name="Name">The display name.</param>
/// <param name="OperatingSystem">The operating system.</param>
/// <param name="RegisteredAt">When it first registered.</param>
/// <param name="LastSeenAt">When it first registered or last sent content; a rename does not move it.</param>
public sealed record MachineResponse(Guid Id, string Name, string OperatingSystem, DateTimeOffset RegisteredAt, DateTimeOffset LastSeenAt)
{
    internal static MachineResponse From(Machine m) => new(m.Id, m.Name, m.OperatingSystem, m.RegisteredAt, m.LastSeenAt);
}

/// <summary>Where a transcript's stored content ends: the position the next chunk must start at.</summary>
/// <param name="Harness">The harness id.</param>
/// <param name="Key">The transcript key.</param>
/// <param name="Revision">The current revision.</param>
/// <param name="Length">Bytes stored for the current revision; the next chunk's offset.</param>
/// <param name="ChunkCount">Chunks stored, across all revisions.</param>
/// <param name="Id">The transcript's id (ADR 0009).</param>
public sealed record TranscriptPositionResponse(string Harness, string Key, int Revision, long Length, int ChunkCount, Guid Id)
{
    internal static TranscriptPositionResponse From(Transcript t) => new(t.Harness.Value, t.Key.Value, t.Revision, t.Length, t.ChunkCount, t.Id);
}

/// <summary>The transcripts to look up.</summary>
/// <param name="Transcripts">Each one's harness and key; at most <see cref="TranscriptService.MaxLookup"/>.</param>
public sealed record TranscriptLookupRequest(IReadOnlyList<TranscriptReference>? Transcripts);

/// <summary>A transcript named by its harness and key.</summary>
/// <param name="Harness">The harness id, for example <c>claude-code</c>.</param>
/// <param name="Key">The transcript's key within the harness.</param>
/// <param name="ParentKey">For a subagent, its session's key, so the answer can say the session was deleted; optional.</param>
public sealed record TranscriptReference(string Harness, string Key, string? ParentKey = null);

/// <summary>What the registry holds of one looked-up transcript.</summary>
/// <param name="Harness">The harness id, as requested.</param>
/// <param name="Key">The key, as requested.</param>
/// <param name="Known">Whether the registry holds the transcript; when false, <paramref name="Revision"/> and <paramref name="Length"/> are <c>null</c>.</param>
/// <param name="Revision">The current revision.</param>
/// <param name="Length">Bytes stored for the current revision; the next chunk's offset.</param>
/// <param name="Deleted">Whether its session was deleted by its owner, so it must not be sent again; always false when <paramref name="Known"/>.</param>
/// <param name="Id">The transcript's id (ADR 0009) when <paramref name="Known"/>; <c>null</c> otherwise.</param>
public sealed record TranscriptLookupResponse(string Harness, string Key, bool Known, int? Revision, long? Length, bool Deleted = false, Guid? Id = null);

/// <summary>A <c>409</c> problem for a chunk that was not at the current position.</summary>
/// <param name="Title">What went wrong.</param>
/// <param name="Status">Always 409.</param>
/// <param name="Revision">The current revision.</param>
/// <param name="Length">Where the next chunk must start.</param>
public sealed record TranscriptPositionProblem(string Title, int Status, int Revision, long Length);

/// <summary>A transcript as listings show it: what the registry parsed from it, and where it came from.</summary>
/// <param name="Harness">The harness that wrote it.</param>
/// <param name="Key">Its key within the harness.</param>
/// <param name="Kind">Session or subagent.</param>
/// <param name="ParentKey">For a subagent, the session it ran in.</param>
/// <param name="Title">The harness's title for the session, or the first prompt when it has none; known secrets redacted.</param>
/// <param name="FirstPrompt">The first thing the user asked, shortened; known secrets redacted.</param>
/// <param name="ProjectId">The project the session belongs to, the same on every machine; <c>null</c> until its working directory is known.</param>
/// <param name="Project">The project's short name (ADR 0010).</param>
/// <param name="ProjectSubpath">The working directory's path within its repo, when it is a subfolder.</param>
/// <param name="WorkingDirectory">The working directory on the machine it ran on.</param>
/// <param name="GitBranch">The branch it was on.</param>
/// <param name="HarnessVersion">The harness version that last wrote to it.</param>
/// <param name="MachineId">The machine it came from.</param>
/// <param name="MachineName">That machine's name.</param>
/// <param name="SourcePath">The file's path on that machine.</param>
/// <param name="StartedAt">Its first timestamp.</param>
/// <param name="LastActivityAt">Its latest timestamp.</param>
/// <param name="UserMessages">Prompts the user typed.</param>
/// <param name="AssistantMessages">Replies from the model.</param>
/// <param name="Lines">Lines stored.</param>
/// <param name="Length">Bytes stored for the current revision.</param>
/// <param name="Revision">The current revision.</param>
/// <param name="SubagentCount">Subagent transcripts backed up for this session.</param>
/// <param name="Id">
/// The transcript's id (ADR 0009): the registry's, never the harness's. A registration from another machine and a move of its folder to
/// another project keep it.
/// </param>
/// <param name="Provenance">
/// Where the transcript was last registered from (ADR 0012): the machine's name and operating system then, the CLI and harness
/// versions. It has no source: <paramref name="SourcePath"/> is the file's. Only the machine id is known for one registered before.
/// </param>
/// <param name="StoredBytes">
/// What the current revision takes in the registry's object store, compressed; beside <paramref name="Length"/>, the raw bytes, it shows
/// the saving (registry#201).
/// </param>
public sealed record TranscriptResponse(
    string Harness, string Key, TranscriptKind Kind, string? ParentKey, string? Title, string? FirstPrompt, Guid? ProjectId,
    string? Project, string? ProjectSubpath, string? WorkingDirectory, string? GitBranch, string? HarnessVersion, Guid MachineId, string? MachineName, string SourcePath,
    DateTimeOffset? StartedAt, DateTimeOffset? LastActivityAt, int UserMessages, int AssistantMessages, int Lines, long Length,
    int Revision, int SubagentCount, Guid Id, Provenance? Provenance, long StoredBytes)
{
    internal static TranscriptResponse From(TranscriptView view)
    {
        var t = view.Transcript;
        var s = t.Summary;
        return new TranscriptResponse(
            t.Harness.Value, t.Key.Value, t.Kind, t.ParentKey?.Value, view.Title, view.FirstPrompt, t.ProjectId,
            view.ProjectName, t.ProjectSubpath, s.WorkingDirectory, s.GitBranch, s.HarnessVersion, t.MachineId, view.Machine?.Name, t.SourcePath, s.StartedAt, s.LastActivityAt,
            s.UserMessages, s.AssistantMessages, s.Lines, t.Length, t.Revision, view.SubagentCount, t.Id,
            Common.Provenance.OrMachine(t.Provenance, t.MachineId), view.StoredBytes);
    }
}

/// <summary>A transcript with its harness metadata and, for a session, its subagents.</summary>
/// <param name="Transcript">The transcript.</param>
/// <param name="Metadata">Harness-specific metadata, such as a Claude Code subagent's type and description.</param>
/// <param name="Subagents">The session's subagent transcripts, earliest first; empty for a subagent.</param>
public sealed record TranscriptDetailResponse(TranscriptResponse Transcript, JsonElement? Metadata, IReadOnlyList<TranscriptResponse> Subagents)
{
    internal static TranscriptDetailResponse From(TranscriptView view, IReadOnlyList<TranscriptView> subagents) => new(
        TranscriptResponse.From(view),
        view.Transcript.MetadataJson is { } json ? JsonDocument.Parse(json).RootElement.Clone() : null,
        subagents.Select(TranscriptResponse.From).ToList());
}

/// <summary>The skills a transcript used.</summary>
/// <param name="Harness">The harness that wrote it.</param>
/// <param name="Key">Its key.</param>
/// <param name="Skills">Each skill it (and, for a session, its subagents) invoked, earliest first used first.</param>
/// <param name="Id">The transcript's id (ADR 0009).</param>
public sealed record TranscriptSkillsResponse(string Harness, string Key, IReadOnlyList<TranscriptSkillResponse> Skills, Guid Id)
{
    internal static TranscriptSkillsResponse From(Transcript transcript, IReadOnlyList<SessionSkill> skills) =>
        new(transcript.Harness.Value, transcript.Key.Value, skills.Select(TranscriptSkillResponse.From).ToList(), transcript.Id);
}

/// <summary>One skill a transcript used, and the registry skill and version it was.</summary>
/// <param name="Name">The name as invoked; a plugin skill keeps its <c>plugin:skill</c> form.</param>
/// <param name="Uses">How many times it was invoked.</param>
/// <param name="FirstUsedAt">The first invocation's time; absent when none was recorded.</param>
/// <param name="LastUsedAt">The last invocation's time; absent when none was recorded.</param>
/// <param name="SkillId">The registry skill it matched; absent when it matched none or was deleted.</param>
/// <param name="Version">The version inferred to have been used; absent when none had been pushed by then.</param>
/// <param name="VersionInferred">True when <paramref name="Version"/> is present: it is inferred from push times, never read from the transcript.</param>
/// <param name="Deleted">True when the skill has since been deleted from the registry, or the name was taken over after the use by another skill and the one used can no longer be traced.</param>
/// <param name="CurrentName">The matched skill's name now; differs from <paramref name="Name"/> when it was renamed since, and absent when it matched none.</param>
public sealed record TranscriptSkillResponse(
    string Name, int Uses, DateTimeOffset? FirstUsedAt, DateTimeOffset? LastUsedAt, Guid? SkillId, int? Version, bool VersionInferred, bool Deleted,
    string? CurrentName)
{
    internal static TranscriptSkillResponse From(SessionSkill s) =>
        new(s.Name, s.Uses, s.FirstUsedAt, s.LastUsedAt, s.SkillId, s.Version, s.Version is not null, s.Deleted, s.CurrentName);
}

/// <summary>The custom agents a transcript used.</summary>
/// <param name="Harness">The harness that wrote it.</param>
/// <param name="Key">Its key.</param>
/// <param name="Agents">Each of the caller's agents it (and, for a session, its subagents) delegated to, earliest first used first.</param>
/// <param name="Id">The transcript's id (ADR 0009).</param>
public sealed record TranscriptAgentsResponse(string Harness, string Key, IReadOnlyList<TranscriptAgentResponse> Agents, Guid Id)
{
    internal static TranscriptAgentsResponse From(Transcript transcript, IReadOnlyList<SessionAgent> agents) =>
        new(transcript.Harness.Value, transcript.Key.Value, agents.Select(TranscriptAgentResponse.From).ToList(), transcript.Id);
}

/// <summary>One custom agent a transcript delegated to, and the registry agent and version it was.</summary>
/// <param name="Name">The agent type as the session named it.</param>
/// <param name="Uses">How many times it was delegated to.</param>
/// <param name="FirstUsedAt">The first delegation's time; absent when none was recorded.</param>
/// <param name="LastUsedAt">The last delegation's time; absent when none was recorded.</param>
/// <param name="AgentId">The registry agent it matched; absent when it was deleted.</param>
/// <param name="ProjectId">That agent's project; absent for a personal agent.</param>
/// <param name="Version">The version inferred to have been used; absent when none had been pushed by the end of the session.</param>
/// <param name="VersionInferred">True when <paramref name="Version"/> is present: it is inferred from push times, never read from the transcript.</param>
/// <param name="Deleted">True when the agent has since been deleted from the registry, or the name was taken over after the session by another agent and the one used can no longer be traced.</param>
/// <param name="CurrentName">The matched agent's name now; differs from <paramref name="Name"/> when it was renamed since, and absent when deleted.</param>
public sealed record TranscriptAgentResponse(
    string Name, int Uses, DateTimeOffset? FirstUsedAt, DateTimeOffset? LastUsedAt, Guid? AgentId, Guid? ProjectId, int? Version,
    bool VersionInferred, bool Deleted, string? CurrentName)
{
    internal static TranscriptAgentResponse From(SessionAgent a) =>
        new(a.Name, a.Uses, a.FirstUsedAt, a.LastUsedAt, a.AgentId, a.ProjectId, a.Version, a.Version is not null, a.Deleted, a.CurrentName);
}
