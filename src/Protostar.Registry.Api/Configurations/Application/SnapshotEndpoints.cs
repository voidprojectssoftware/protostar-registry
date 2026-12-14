using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Sessions;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Configurations;

/// <summary>The machine snapshots API: back up one machine's harness setup, list them, read one, delete one (ADR 0004).</summary>
/// <remarks>Every endpoint acts on the caller's own data only. The handlers stay thin; <see cref="SnapshotService"/> does the work.</remarks>
public static class SnapshotEndpoints
{
    private const string DefaultHarness = SnapshotService.DefaultHarness;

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

    private static readonly string DiffDescription =
        $$"""
        Compares two configuration documents entry by entry and stores nothing. Each of `left` and `right` is a `machineId` of the
        caller's, with either an optional `version` (that machine's stored snapshot, the current version when left out) or a
        `document` sent as a push sends it (that machine's setup as it is now), with `operatingSystem` for a machine that is not
        registered, such as a read-only token's; or a `configuration`, one of the caller's named configurations by name, with an
        optional `version` (capability `configurations`). A configuration side answers with `configuration` and no `machineId`;
        its `operatingSystem` is that of the machine it was copied from, or `unknown`. A sent document is checked as a push is,
        refused the same way (400 `{{ConfigurationProblemTypes.Secret}}`, 413), and never stored. `harness` defaults to
        `{{DefaultHarness}}`.

        `equal` counts the entries both sides have with the same value; they are not listed. `entries` lists the rest by key,
        each with `change` `{{EntryChange.OnlyLeft}}`, `{{EntryChange.OnlyRight}}` or `{{EntryChange.Changed}}` and the `left` and
        `right` entry (redacted, without file bytes; `null` on the side that lacks it). Home folders are stored as `~`, so they
        never differ. A held-back value compares by name only. A file that is UTF-8 text of at most
        {{ConfigurationDiff.MaxTextDiffBytes / 1024}} KiB on both sides carries a unified `textDiff`. `machineSpecific` lists, per
        `side`, what in that side's value is tied to its machine compared with the other: a path outside the home folder, a
        Windows drive path, a shell script against a Windows machine, a PowerShell script against any other.

        404 `{{ConfigurationProblemTypes.UnknownSnapshot}}` when a side names a snapshot or version the caller does not have, 404
        `{{ConfigurationProblemTypes.UnknownConfiguration}}` when it names such a configuration; 400
        `{{SessionProblemTypes.UnknownMachine}}` when a sent document's machine is not registered and no `operatingSystem` is sent.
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

        group.MapPost("/diff", DiffAsync)
            .AllowReadOnlyTokens()
            .WithName("DiffSnapshots")
            .WithSummary("Compare two machines' setups")
            .WithDescription(DiffDescription)
            .WithMetadata(new RequestSizeLimitAttribute(UploadMaxBytes))
            .Produces<ConfigurationDiffResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge);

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
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await snapshots.PushAsync(caller, request.MachineId, request.Harness, request.Document, cancellationToken);
        if (result.Pushed is { } pushed)
        {
            var response = new SnapshotPushResponse(result.Created ? "created" : "unchanged", pushed.MachineId, pushed.Harness, pushed.Version, pushed.DocumentHash, pushed.Entries);
            return result.Created ? Results.Created($"/v1/snapshots/{pushed.MachineId}/content", response) : Results.Ok(response);
        }

        return result switch
        {
            { Error: SnapshotPushError.MissingMachine } => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message),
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
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var list = await snapshots.ListAsync(caller, cancellationToken);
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
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var found = await snapshots.GetContentAsync(caller, machineId, harness, version, redacted ?? false, cancellationToken);
        if (found.Value is not { } content)
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: found.Missing, type: ConfigurationProblemTypes.UnknownSnapshot);

        return Results.Ok(new SnapshotContentResponse(
            content.MachineId, content.MachineName, content.OperatingSystem, content.Harness, content.Version, content.DocumentHash, content.PushedAt,
            content.Redacted, content.Document));
    }

    private static async Task<IResult> DiffAsync(
        ConfigurationDiffRequest request, ClaimsPrincipal user, ConfigurationDiffService diffs, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await diffs.DiffAsync(caller, request.Harness, Side(request.Left), Side(request.Right), cancellationToken);
        if (result.Value is { } outcome)
        {
            return Results.Ok(new ConfigurationDiffResponse(
                outcome.Harness, SideResponse(outcome.Left), SideResponse(outcome.Right), outcome.Diff.Equal,
                outcome.Diff.Entries.Select(e => new EntryDifferenceResponse(
                    e.Key, e.Kind, e.Change, e.Left, e.Right, e.TextDiff,
                    e.MachineSpecific.Select(m => new MachineSpecificResponse(m.Side, m.Reason)).ToArray())).ToArray()));
        }

        return result.Error switch
        {
            ConfigurationDiffError.UnknownSnapshot =>
                Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Message, type: ConfigurationProblemTypes.UnknownSnapshot),
            ConfigurationDiffError.UnknownConfiguration =>
                Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Message, type: ConfigurationProblemTypes.UnknownConfiguration),
            ConfigurationDiffError.UnknownMachine =>
                Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message, type: SessionProblemTypes.UnknownMachine),
            ConfigurationDiffError.Secret => Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: result.Message,
                type: ConfigurationProblemTypes.Secret,
                extensions: new Dictionary<string, object?> { ["secrets"] = result.Secrets.Select(s => new { key = s.Key, type = s.Type }).ToArray() }),
            ConfigurationDiffError.TooLarge =>
                Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: result.Message, type: ConfigurationProblemTypes.TooLarge),
            _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message, type: ConfigurationProblemTypes.Invalid),
        };

        static ConfigurationDiffRequestSide? Side(ConfigurationDiffSideRequest? side) =>
            side is null ? null : new ConfigurationDiffRequestSide(side.MachineId, side.Version, side.Document, side.OperatingSystem, side.Configuration);

        static ConfigurationDiffSideResponse SideResponse(ConfigurationDiffSideDescription side) =>
            new(side.MachineId, side.MachineName, side.OperatingSystem, side.Version, side.Configuration);
    }

    private static async Task<IResult> DeleteAsync(
        Guid machineId, [FromQuery] string? harness, ClaimsPrincipal user, SnapshotService snapshots, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var deleted = await snapshots.DeleteAsync(caller, machineId, harness, cancellationToken);
        return deleted.Missing is null
            ? Results.NoContent()
            : Results.Problem(statusCode: StatusCodes.Status404NotFound, title: deleted.Missing, type: ConfigurationProblemTypes.UnknownSnapshot);
    }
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

    /// <summary>A read, rename, delete or diff named a configuration, or a version of one, the caller does not have (404).</summary>
    public const string UnknownConfiguration = "https://protostar.dev/problems/unknown-configuration";

    /// <summary>A configuration push named a base version that is not the current one (409); carries <c>currentVersion</c>.</summary>
    public const string StaleVersion = "https://protostar.dev/problems/stale-configuration-version";

    /// <summary>A configuration push was based on a version of a configuration deleted since (409); carries <c>lastVersion</c>.</summary>
    public const string Deleted = "https://protostar.dev/problems/configuration-deleted";

    /// <summary>A configuration push was based on a version of a configuration renamed since (409); carries <c>lastVersion</c> and <c>renamedTo</c>.</summary>
    public const string Renamed = "https://protostar.dev/problems/configuration-renamed";

    /// <summary>A machine was named by a name several of the caller's machines with a snapshot have (409); carries <c>snapshots</c> to choose from by id.</summary>
    public const string AmbiguousMachine = "https://protostar.dev/problems/ambiguous-machine";

    /// <summary>A rename named a configuration the caller already has (409).</summary>
    public const string NameTaken = "https://protostar.dev/problems/configuration-name-taken";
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

/// <summary>The JSON body of a diff: two sides and the harness.</summary>
public sealed record ConfigurationDiffRequest(string? Harness, ConfigurationDiffSideRequest? Left, ConfigurationDiffSideRequest? Right);

/// <summary>One side of a diff: a machine, with a stored <c>version</c> or a <c>document</c> as it is now; or a named <c>configuration</c> with an optional <c>version</c>.</summary>
public sealed record ConfigurationDiffSideRequest(Guid? MachineId, int? Version, JsonNode? Document, string? OperatingSystem, string? Configuration = null);

/// <summary>The JSON shape returned by a diff.</summary>
public sealed record ConfigurationDiffResponse(
    string Harness, ConfigurationDiffSideResponse Left, ConfigurationDiffSideResponse Right, int Equal, IReadOnlyList<EntryDifferenceResponse> Entries);

/// <summary>A side of a diff; <c>version</c> is <c>null</c> for a document sent as it is now.</summary>
/// <remarks><c>MachineId</c> and <c>MachineName</c> are null for a named configuration, which <c>Configuration</c> names.</remarks>
public sealed record ConfigurationDiffSideResponse(Guid? MachineId, string? MachineName, string OperatingSystem, int? Version, string? Configuration);

/// <summary>One entry that is on one side only, or differs.</summary>
public sealed record EntryDifferenceResponse(
    string Key, string Kind, string Change, JsonObject? Left, JsonObject? Right, string? TextDiff, IReadOnlyList<MachineSpecificResponse> MachineSpecific);

/// <summary>What in one side's value is tied to its machine.</summary>
public sealed record MachineSpecificResponse(string Side, string Reason);
