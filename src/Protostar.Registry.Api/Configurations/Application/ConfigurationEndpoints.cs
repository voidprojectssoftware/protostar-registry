using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Configurations;

/// <summary>The named configurations API: push a version, list them, read one, rename and delete one (ADR 0004).</summary>
/// <remarks>Every endpoint acts on the caller's own configurations only. The handlers stay thin; <see cref="ConfigurationService"/> does the work.</remarks>
public static class ConfigurationEndpoints
{
    private const string DefaultHarness = SnapshotService.DefaultHarness;

    private static readonly string PushDescription =
        $$"""
        Stores a version of the caller's named configuration `name`: a harness setup that belongs to no machine. Send either
        `document`, a configuration document as a snapshot push sends it (`format` {{ConfigurationDocument.CurrentFormat}},
        `harness`, `entries`; files as base64 `content`, held-back values as `{"heldBack": true}`), or `fromMachine`
        (`machineId`, and `version` or the current one) to copy one of the caller's stored snapshots, which the registry copies
        as stored and records as the version's `source`.

        `baseVersion` is required: 0 creates the configuration, otherwise the version the document was edited from. Returns 201
        with the new `version`, or 200 `unchanged` when the entries are the current version's. A base that is not the current
        version is refused with 409 `{{ConfigurationProblemTypes.StaleVersion}}` and `currentVersion`. When the name was deleted
        or renamed away, a base from 1 to its last version is refused with 409 `{{ConfigurationProblemTypes.Deleted}}` or
        `{{ConfigurationProblemTypes.Renamed}}`, carrying `lastVersion` and `renamedTo`; base 0 creates a new configuration of
        that name, numbered after the old one.

        Secrets are refused as for a snapshot: 400 `{{ConfigurationProblemTypes.Secret}}` naming each entry and pattern type,
        never the value. 413 `{{ConfigurationProblemTypes.TooLarge}}` over the size limits; 404
        `{{ConfigurationProblemTypes.UnknownSnapshot}}` when `fromMachine` names no snapshot of the caller's.
        """;

    public static void MapConfigurationEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/v1/configurations")
            .RequireAuthorization(SkillEndpoints.Policy)
            .WithTags(ApiTags.Configurations);

        // The largest document, its files as base64 (4/3 of their bytes), and the JSON around them (UploadLimits, registry#254).
        var limits = app.UploadLimits();

        group.MapPost("", PushAsync)
            .WithName("PushConfiguration")
            .WithSummary("Create or version a named configuration")
            .WithDescription(PushDescription)
            .WithUploadLimit(limits.ConfigurationRequestBytes, ConfigurationProblemTypes.TooLarge, "a configuration document")
            .Produces<ConfigurationPushResponse>(StatusCodes.Status201Created)
            .Produces<ConfigurationPushResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge);

        group.MapGet("", ListAsync)
            .AllowReadOnlyTokens()
            .WithName("ListConfigurations")
            .WithSummary("List my named configurations")
            .WithDescription(
                $"Lists the caller's named configurations for `harness` (default `{DefaultHarness}`), each with its `id`, `name`, current " +
                "`version`, `firstVersion`, `documentHash`, `entries`, `size` in bytes with files, and `pushedAt`. `removed` lists the names " +
                "deleted or renamed away that no configuration has taken since, each with `lastVersion`, `renamedTo` (null for a delete) " +
                "and `removedAt`.")
            .Produces<ConfigurationListResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized);

        group.MapGet("/{name}/content", GetContentAsync)
            .AllowReadOnlyTokens()
            .WithName("GetConfigurationContent")
            .WithSummary("Read a named configuration")
            .WithDescription(
                $"Returns one version of the caller's configuration, `harness` defaulting to `{DefaultHarness}` and `version` to the " +
                "current one, as a snapshot's content is returned: `document` with entries sorted by key and files as base64 `content`. " +
                "`source` names the snapshot it was copied from (`machineId`, `machineName`, `operatingSystem`, `version`), or is null. " +
                "With `redacted=true` every string value and file is passed through the secret patterns. 404 with problem `type` " +
                $"`{ConfigurationProblemTypes.UnknownConfiguration}` when the caller has no such configuration or version.")
            .Produces<ConfigurationContentResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/{name}/rename", RenameAsync)
            .WithName("RenameConfiguration")
            .WithSummary("Rename a named configuration")
            .WithDescription(
                "Renames the caller's configuration, keeping its id and every version. The body is `{\"newName\": \"...\"}`. 409 " +
                $"`{ConfigurationProblemTypes.NameTaken}` when the caller already has one of that name. The old name is remembered " +
                "(see `removed`), so an edit based on it is refused and told the new name.")
            .Produces<ConfigurationRenameResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict);

        group.MapDelete("/{name}", DeleteAsync)
            .WithName("DeleteConfiguration")
            .WithSummary("Delete a named configuration")
            .WithDescription(
                "Deletes the caller's configuration with every version. Unrecoverable. No machine's files change. Returns 204. The " +
                "name is remembered (see `removed`), so an edit based on it is refused.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> PushAsync(
        ConfigurationPushRequest request, ClaimsPrincipal user, ConfigurationService configurations, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var from = request.FromMachine is { } f ? new SnapshotReference(f.MachineId, f.Version) : null;
        var result = await configurations.PushAsync(caller, new ConfigurationPush(request.Name, request.Harness, request.BaseVersion, request.Document, from), cancellationToken);
        if (result.Pushed is { } pushed)
        {
            var response = new ConfigurationPushResponse(result.Created ? "created" : "unchanged", pushed.Id, pushed.Name, pushed.Harness, pushed.Version, pushed.DocumentHash, pushed.Entries);
            return result.Created
                ? Results.Created($"/v1/configurations/{Uri.EscapeDataString(pushed.Name)}/content", response)
                : Results.Ok(response);
        }

        return result.Error switch
        {
            ConfigurationPushError.Stale => Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: result.Message,
                type: ConfigurationProblemTypes.StaleVersion,
                extensions: new Dictionary<string, object?> { ["currentVersion"] = result.CurrentVersion }),
            ConfigurationPushError.Removed => Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: result.Message,
                type: result.RenamedTo is null ? ConfigurationProblemTypes.Deleted : ConfigurationProblemTypes.Renamed,
                extensions: new Dictionary<string, object?> { ["lastVersion"] = result.LastVersion, ["renamedTo"] = result.RenamedTo }),
            ConfigurationPushError.Secret => Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: result.Message,
                type: ConfigurationProblemTypes.Secret,
                extensions: new Dictionary<string, object?> { ["secrets"] = result.Secrets.Select(s => new { key = s.Key, type = s.Type }).ToArray() }),
            ConfigurationPushError.TooLarge =>
                Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: result.Message, type: ConfigurationProblemTypes.TooLarge),
            ConfigurationPushError.UnknownSnapshot =>
                Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Message, type: ConfigurationProblemTypes.UnknownSnapshot),
            ConfigurationPushError.UnknownCreator => Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: result.Message),
            _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message, type: ConfigurationProblemTypes.Invalid),
        };
    }

    private static async Task<IResult> ListAsync(
        [FromQuery] string? harness, ClaimsPrincipal user, ConfigurationService configurations, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var list = await configurations.ListAsync(caller, harness, cancellationToken);
        var removed = await configurations.ListRemovedAsync(caller, harness, cancellationToken);
        return Results.Ok(new ConfigurationListResponse(
            list.Select(c => new ConfigurationListItem(c.Id, c.Name, c.Harness, c.Version, c.FirstVersion, c.DocumentHash, c.Entries, c.Size, c.PushedAt)).ToArray(),
            removed.Select(r => new ConfigurationRemovedItem(r.Name, r.Harness, r.LastVersion, r.RenamedTo, r.RemovedAt)).ToArray()));
    }

    private static async Task<IResult> GetContentAsync(
        string name,
        [FromQuery] string? harness,
        [FromQuery] int? version,
        [FromQuery] bool? redacted,
        ClaimsPrincipal user,
        ConfigurationService configurations,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var found = await configurations.GetContentAsync(caller, name, harness, version, redacted ?? false, cancellationToken);
        if (found.Value is not { } content)
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: found.Missing, type: ConfigurationProblemTypes.UnknownConfiguration);

        return Results.Ok(new ConfigurationContentResponse(
            content.Id, content.Name, content.Harness, content.Version, content.DocumentHash, content.PushedAt,
            content.Source is { } s ? new ConfigurationSourceResponse(s.MachineId, s.MachineName, s.OperatingSystem, s.Version) : null,
            content.Redacted, content.Document));
    }

    private static async Task<IResult> RenameAsync(
        string name, [FromQuery] string? harness, ConfigurationRenameRequest request, ClaimsPrincipal user, ConfigurationService configurations,
        CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await configurations.RenameAsync(caller, name, harness, request.NewName ?? "", cancellationToken);
        return result.Error is null ? Results.Ok(new ConfigurationRenameResponse(result.Id!.Value, name, result.Name!)) : ChangeFailure(result);
    }

    private static async Task<IResult> DeleteAsync(
        string name, [FromQuery] string? harness, ClaimsPrincipal user, ConfigurationService configurations, CancellationToken cancellationToken)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await configurations.DeleteAsync(caller, name, harness, cancellationToken);
        return result.Error is null ? Results.NoContent() : ChangeFailure(result);
    }

    private static IResult ChangeFailure(ConfigurationChangeResult result) => result.Error switch
    {
        ConfigurationChangeError.NotFound =>
            Results.Problem(statusCode: StatusCodes.Status404NotFound, title: result.Message, type: ConfigurationProblemTypes.UnknownConfiguration),
        ConfigurationChangeError.NameTaken =>
            Results.Problem(statusCode: StatusCodes.Status409Conflict, title: result.Message, type: ConfigurationProblemTypes.NameTaken),
        _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Message, type: ConfigurationProblemTypes.Invalid),
    };
}

/// <summary>The JSON body of a configuration push.</summary>
public sealed record ConfigurationPushRequest(string? Name, string? Harness, int? BaseVersion, JsonNode? Document, SnapshotReferenceRequest? FromMachine);

/// <summary>A stored snapshot to copy: the machine, and a version or the current one.</summary>
public sealed record SnapshotReferenceRequest(Guid? MachineId, int? Version);

/// <summary>The JSON shape returned for a push: <c>created</c> or <c>unchanged</c>, and the version now current.</summary>
public sealed record ConfigurationPushResponse(string Status, Guid Id, string Name, string Harness, int Version, string DocumentHash, int Entries);

/// <summary>The JSON shape returned by the list endpoint.</summary>
public sealed record ConfigurationListResponse(IReadOnlyList<ConfigurationListItem> Configurations, IReadOnlyList<ConfigurationRemovedItem> Removed);

/// <summary>One configuration in <see cref="ConfigurationListResponse"/>, described by its current version.</summary>
public sealed record ConfigurationListItem(
    Guid Id, string Name, string Harness, int Version, int FirstVersion, string DocumentHash, int Entries, long Size, DateTimeOffset PushedAt);

/// <summary>One name in <see cref="ConfigurationListResponse.Removed"/>: deleted, or renamed to <c>RenamedTo</c>.</summary>
public sealed record ConfigurationRemovedItem(string Name, string Harness, int LastVersion, string? RenamedTo, DateTimeOffset RemovedAt);

/// <summary>The JSON shape returned when reading a configuration version.</summary>
public sealed record ConfigurationContentResponse(
    Guid Id, string Name, string Harness, int Version, string DocumentHash, DateTimeOffset PushedAt, ConfigurationSourceResponse? Source,
    bool Redacted, JsonObject Document);

/// <summary>The snapshot a configuration version was copied from.</summary>
public sealed record ConfigurationSourceResponse(Guid MachineId, string MachineName, string OperatingSystem, int Version);

/// <summary>The JSON body of a rename.</summary>
public sealed record ConfigurationRenameRequest(string? NewName);

/// <summary>The JSON shape returned by a rename: the configuration's id (ADR 0009), which a rename keeps, and its name before and after.</summary>
public sealed record ConfigurationRenameResponse(Guid Id, string OldName, string Name);
