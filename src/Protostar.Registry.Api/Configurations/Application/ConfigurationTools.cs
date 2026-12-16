using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Mcp;

namespace Protostar.Registry.Api.Configurations;

/// <summary>The configuration tools of the MCP endpoint (ADR 0007, registry#131): machines' snapshots and named configurations, read, compared, written and deleted.</summary>
/// <remarks>
/// Each tool maps its arguments to one call of <see cref="ConfigurationService"/>, <see cref="ConfigurationWriteService"/>,
/// <see cref="ConfigurationDiffService"/> or <see cref="ConfigurationDeleteService"/> and shapes the answer. Nothing here acts
/// on a machine: applying a configuration and filling in held-back values stay in the CLI.
/// </remarks>
[McpServerToolType]
public sealed class ConfigurationTools
{
    private const string HarnessHelp = "The harness; claude-code when left out.";

    private const string TargetHelp =
        "Name either a configuration with name, or a machine's snapshot with machine: the machine's id, or its name when only one " +
        "of your machines with a snapshot has it (list_config shows both).";

    private const string DocumentHelp =
        "A configuration document: { format: 1, harness, entries }, each entry { key, kind, value }, as get_config shows them. A file " +
        "entry carries its bytes as base64 content. A value held back on its machine is { \"heldBack\": true }; keep it so. Values " +
        "that are never stored are refused with nothing stored: an env entry's value, an MCP server's env or headers values, and " +
        "anything the secret patterns flag.";

    private readonly ConfigurationService _configurations;
    private readonly ConfigurationWriteService _writes;
    private readonly ConfigurationDiffService _diffs;
    private readonly ConfigurationDeleteService _deletes;
    private readonly SnapshotService _snapshots;

    public ConfigurationTools(
        ConfigurationService configurations, ConfigurationWriteService writes, ConfigurationDiffService diffs, ConfigurationDeleteService deletes,
        SnapshotService snapshots)
    {
        _configurations = configurations;
        _writes = writes;
        _diffs = diffs;
        _deletes = deletes;
        _snapshots = snapshots;
    }

    [McpServerTool(Name = "list_config", Title = "List machines' setups and named configurations", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("List the developer's harness setups in the registry: snapshots, one per machine (machineId, machineName, operatingSystem, " +
        "harness, version, documentHash, entries, size, pushedAt), and named configurations that belong to no machine, such as global " +
        "(name, harness, version, firstVersion, documentHash, entries, size, pushedAt). removed lists configuration names deleted or " +
        "renamed away (lastVersion, renamedTo). Read one with get_config; compare two with diff_config.")]
    public async Task<CallToolResult> ListConfigAsync(
        RequestContext<CallToolRequestParams> context,
        [Description(HarnessHelp + " Filters the named configurations; snapshots of every harness are listed.")] string? harness = null,
        CancellationToken cancellationToken = default)
    {
        var caller = McpEndpoint.Caller(context);
        var snapshots = await _snapshots.ListAsync(caller, cancellationToken);
        var configurations = await _configurations.ListAsync(caller, harness, cancellationToken);
        var removed = await _configurations.ListRemovedAsync(caller, harness, cancellationToken);
        var answer = ToolResult.Fitted("snapshots", [.. snapshots.Select(s => ToolResult.Node(s))]);
        answer["configurations"] = new JsonArray([.. configurations.Select(c => ToolResult.Node(c))]);
        answer["removed"] = new JsonArray([.. removed.Select(r => ToolResult.Node(r))]);
        return ToolResult.Ok(answer);
    }

    [McpServerTool(Name = "get_config", Title = "Read a setup or a named configuration", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Read one version of a named configuration or of a machine's snapshot, as the registry has it: the configuration (with " +
        "source, the snapshot it was copied from) or the machine, version, documentHash, pushedAt, redacted, and document, whose entries " +
        "are sorted by key. Held-back values read as { \"heldBack\": true }. Read redacted by default. A long document comes in pages: " +
        "when nextOffset is present, call again with offset set to it. To change a configuration, give this version to edit_config as " +
        "base_version and copy old_text from the document exactly as shown here. " + TargetHelp)]
    public async Task<CallToolResult> GetConfigAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The named configuration, such as global.")] string? name = null,
        [Description("The machine whose snapshot to read: its id, or its name.")] string? machine = null,
        [Description("The version to read. The current one when left out.")] int? version = null,
        [Description("Pass every value and file through the secret patterns. Defaults to true.")] bool redacted = true,
        [Description("The index of the first entry to return, from a previous page's nextOffset. Defaults to 0.")] int offset = 0,
        [Description(HarnessHelp)] string? harness = null,
        CancellationToken cancellationToken = default)
    {
        var read = await _configurations.ReadAsync(McpEndpoint.Caller(context), name, machine, harness, version, redacted, cancellationToken);
        JsonObject answer;
        JsonObject document;
        if (read.Configuration is { } configuration)
        {
            answer = new JsonObject
            {
                ["name"] = configuration.Name, ["harness"] = configuration.Harness, ["version"] = configuration.Version,
                ["documentHash"] = configuration.DocumentHash, ["pushedAt"] = configuration.PushedAt,
                ["source"] = configuration.Source is null ? null : ToolResult.Node(configuration.Source), ["redacted"] = configuration.Redacted,
            };
            document = configuration.Document;
        }
        else if (read.Snapshot is { } snapshot)
        {
            answer = new JsonObject
            {
                ["machineId"] = snapshot.MachineId, ["machineName"] = snapshot.MachineName, ["operatingSystem"] = snapshot.OperatingSystem,
                ["harness"] = snapshot.Harness, ["version"] = snapshot.Version, ["documentHash"] = snapshot.DocumentHash, ["pushedAt"] = snapshot.PushedAt,
                ["redacted"] = snapshot.Redacted,
            };
            document = snapshot.Document;
        }
        else
        {
            return TargetRefusal(read.Target);
        }

        var entries = document["entries"]?.AsArray() ?? [];
        var page = await ToolResult.PageAsync(
            Entries(entries, offset), (_, entry) => entry.DeepClone().AsObject(), ToolResult.MaxChars - ToolResult.EnvelopeChars, cancellationToken);
        answer["entryCount"] = entries.Count;
        answer["offset"] = offset;
        answer["document"] = new JsonObject { ["format"] = document["format"]?.DeepClone(), ["harness"] = document["harness"]?.DeepClone(), ["entries"] = page.Items };
        if (page.NextOffset is { } next)
            answer["nextOffset"] = next;
        return ToolResult.Ok(answer);
    }

    [McpServerTool(Name = "diff_config", Title = "Compare two setups", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Compare two stored setups entry by entry, each a named configuration or a machine's snapshot, with the registry's one " +
        "diff: the classification protostar configs diff --json prints. equal counts the entries both have with the same value; entries " +
        "lists the rest by key, each with change only-left, only-right or changed, the left and right entry (redacted, without file bytes), " +
        "a textDiff for a small text file, and machineSpecific: what in a side's value is tied to its machine (a path outside home, a " +
        "Windows drive, a script for another system). A held-back value compares by name only. Each side: name, or machine (id or name).")]
    public async Task<CallToolResult> DiffConfigAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The left side's configuration name.")] string? left_name = null,
        [Description("The left side's machine: its id, or its name.")] string? left_machine = null,
        [Description("The left side's version. The current one when left out.")] int? left_version = null,
        [Description("The right side's configuration name.")] string? right_name = null,
        [Description("The right side's machine: its id, or its name.")] string? right_machine = null,
        [Description("The right side's version. The current one when left out.")] int? right_version = null,
        [Description(HarnessHelp)] string? harness = null,
        CancellationToken cancellationToken = default)
    {
        var result = await _diffs.DiffTargetsAsync(
            McpEndpoint.Caller(context), harness, new ConfigurationDiffTarget(left_name, left_machine, left_version),
            new ConfigurationDiffTarget(right_name, right_machine, right_version), cancellationToken);
        if (result.Refused is { } refused)
            return TargetRefusal(refused);

        var diff = result.Diff!;
        if (diff.Value is not { } outcome)
        {
            return diff.Error switch
            {
                ConfigurationDiffError.UnknownSnapshot => ToolResult.Problem(ConfigurationProblemTypes.UnknownSnapshot, diff.Message!, StatusCodes.Status404NotFound),
                ConfigurationDiffError.UnknownConfiguration => ToolResult.Problem(ConfigurationProblemTypes.UnknownConfiguration, diff.Message!, StatusCodes.Status404NotFound),
                _ => ToolResult.Problem(ConfigurationProblemTypes.Invalid, diff.Message!, StatusCodes.Status400BadRequest),
            };
        }

        var answer = ToolResult.Fitted("entries", [.. outcome.Diff.Entries.Select(e => ToolResult.Node(new EntryDifferenceResponse(
            e.Key, e.Kind, e.Change, e.Left, e.Right, e.TextDiff, e.MachineSpecific.Select(m => new MachineSpecificResponse(m.Side, m.Reason)).ToArray())))]);
        answer["harness"] = outcome.Harness;
        answer["left"] = Side(outcome.Left);
        answer["right"] = Side(outcome.Right);
        answer["equal"] = outcome.Diff.Equal;
        return ToolResult.Ok(answer);
    }

    [McpServerTool(Name = "create_config", Title = "Create a named configuration", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Create a named configuration, such as global, as version 1: a harness setup that belongs to no machine, which the " +
        "developer can apply to any machine with the CLI. Give either document, one you wrote (for example merged from several machines' " +
        "setups read with get_config), or from_machine to copy a machine's stored snapshot as the registry holds it. " + DocumentHelp +
        " Text holding [redacted: is refused: it comes only from a redacted read. Refused when the name is in use; a name deleted or " +
        "renamed away may be created again. Nothing is applied to any machine.")]
    public async Task<CallToolResult> CreateConfigAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The configuration's name, such as global.")] string name,
        [Description("The document. Not given with from_machine.")] JsonObject? document = null,
        [Description("Copy this machine's snapshot instead: its id, or its name. Not given with document.")] string? from_machine = null,
        [Description("With from_machine, the snapshot's version. The current one when left out.")] int? from_version = null,
        [Description(HarnessHelp)] string? harness = null,
        CancellationToken cancellationToken = default) =>
        Written(await _writes.CreateAsync(McpEndpoint.Caller(context), name, harness, document, from_machine, from_version, cancellationToken));

    [McpServerTool(Name = "edit_config", Title = "Edit a named configuration", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Edit one of the developer's named configurations, making a new version. Give base_version (the version get_config " +
        "showed) and edits: replacements, each old_text found exactly once in the document as get_config showed it (one line of JSON, " +
        "for example \"value\":\"opus\" with enough of its entry around it). An old_text may not cover a [redacted:...] marker, and new " +
        "text may not contain [redacted:. document replaces the whole document instead, only when nothing in it is redacted. The result " +
        "is checked as create_config's document is: giving a held-back value a value is refused, with nothing stored. Refused as stale " +
        "when the configuration changed since base_version: read it again.")]
    public async Task<CallToolResult> EditConfigAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The configuration's name.")] string name,
        [Description("The version the edit was made on, from get_config.")] int base_version,
        [Description("Replacements, each { old_text, new_text }, all matched in the document as read. Not given with document.")] IReadOnlyList<EditArgument>? edits = null,
        [Description("The whole new document. Only when nothing in it is redacted. Not given with edits.")] JsonObject? document = null,
        [Description(HarnessHelp)] string? harness = null,
        CancellationToken cancellationToken = default) =>
        Written(await _writes.EditAsync(McpEndpoint.Caller(context), name, harness, base_version, WriteResult.Replacements(edits), document, cancellationToken));

    [McpServerTool(Name = "rename_config", Title = "Rename a named configuration", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Rename one of the developer's named configurations, keeping its versions. The old name is remembered, so an edit " +
        "begun from it is refused and told the new name. Refused when the new name is in use.")]
    public async Task<CallToolResult> RenameConfigAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The configuration's name now.")] string name,
        [Description("The name it takes.")] string new_name,
        [Description(HarnessHelp)] string? harness = null,
        CancellationToken cancellationToken = default)
    {
        var result = await _configurations.RenameAsync(McpEndpoint.Caller(context), name, harness, new_name, cancellationToken);
        return result.Error switch
        {
            null => ToolResult.Ok(new JsonObject { ["id"] = result.Id, ["oldName"] = name, ["name"] = result.Name, ["change"] = result.Name == name ? "unchanged" : "renamed" }),
            ConfigurationChangeError.NotFound => ToolResult.Problem(ConfigurationProblemTypes.UnknownConfiguration, result.Message!, StatusCodes.Status404NotFound),
            ConfigurationChangeError.NameTaken => ToolResult.Problem(ConfigurationProblemTypes.NameTaken, result.Message!, StatusCodes.Status409Conflict),
            _ => ToolResult.Problem(ConfigurationProblemTypes.Invalid, result.Message!, StatusCodes.Status400BadRequest),
        };
    }

    [McpServerTool(Name = "preview_delete_config", Title = "Preview deleting a configuration or a snapshot", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Say what delete_config would remove, changing nothing: kind (configuration or snapshot), name or machineId and " +
        "machineName, harness, versions (how many go), currentVersion, entries, bytes, nameStaysReserved, goes and stays (in words), and " +
        "confirm, the value delete_config needs. Show it to the developer before deleting. " + TargetHelp)]
    public async Task<CallToolResult> PreviewDeleteConfigAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("The named configuration.")] string? name = null,
        [Description("The machine whose snapshot it is: its id, or its name.")] string? machine = null,
        [Description(HarnessHelp)] string? harness = null,
        CancellationToken cancellationToken = default) =>
        DeleteResult.Preview(
            await _deletes.PreviewAsync(McpEndpoint.Caller(context), name, machine, harness, cancellationToken), TargetRefusal, ConfigurationProblemTypes.UnknownConfiguration);

    [McpServerTool(Name = "delete_config", Title = "Delete a configuration or a snapshot", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description("Delete a named configuration, or a machine's snapshot, from the registry with every version. It cannot be undone. " +
        "No machine's files change. A configuration's name stays reserved against edits begun from its versions; a machine stays " +
        "registered and its next push starts a new snapshot. Call preview_delete_config first and show the developer what goes. " +
        "Refused, with nothing changed, unless confirm is the configuration's name or the machine's whole id. Answers deleted: true " +
        "with what went. " + TargetHelp)]
    public async Task<CallToolResult> DeleteConfigAsync(
        RequestContext<CallToolRequestParams> context,
        [Description("Exactly as preview_delete_config's confirm gives it: the configuration's name, or the machine's whole id. A prefix or any other value is refused.")] string confirm,
        [Description("The named configuration.")] string? name = null,
        [Description("The machine whose snapshot it is: its id, or its name.")] string? machine = null,
        [Description(HarnessHelp)] string? harness = null,
        CancellationToken cancellationToken = default) =>
        DeleteResult.Deleted(
            await _deletes.DeleteAsync(McpEndpoint.Caller(context), name, machine, harness, confirm, cancellationToken), TargetRefusal,
            ConfigurationProblemTypes.UnknownConfiguration);

    private static async IAsyncEnumerable<(int Index, JsonObject Entry)> Entries(JsonArray entries, int offset)
    {
        await Task.CompletedTask;
        for (var i = Math.Max(0, offset); i < entries.Count; i++)
            yield return (i, entries[i]!.AsObject());
    }

    private static JsonObject Side(ConfigurationDiffSideDescription side) => ToolResult.Node(
        new ConfigurationDiffSideResponse(side.MachineId, side.MachineName, side.OperatingSystem, side.Version, side.Configuration, side.SnapshotId)).AsObject();

    private static CallToolResult TargetRefusal(ConfigurationTarget target) => target.Outcome switch
    {
        ConfigurationTargetOutcome.UnknownConfiguration =>
            ToolResult.Problem(ConfigurationProblemTypes.UnknownConfiguration, target.Message!, StatusCodes.Status404NotFound),
        ConfigurationTargetOutcome.UnknownSnapshot =>
            ToolResult.Problem(ConfigurationProblemTypes.UnknownSnapshot, target.Message!, StatusCodes.Status404NotFound, Snapshots(target)),
        ConfigurationTargetOutcome.AmbiguousMachine =>
            ToolResult.Problem(ConfigurationProblemTypes.AmbiguousMachine, target.Message!, StatusCodes.Status409Conflict, Snapshots(target)),
        _ => ToolResult.Invalid(target.Message!),
    };

    private static JsonObject Snapshots(ConfigurationTarget target) => new()
    {
        ["snapshots"] = new JsonArray([.. target.Candidates.Select(s => (JsonNode)new JsonObject
        {
            ["machineId"] = s.MachineId, ["machineName"] = s.MachineName, ["operatingSystem"] = s.OperatingSystem, ["version"] = s.Version,
        })]),
    };

    private static CallToolResult Written(ConfigurationWrite write)
    {
        if (write.Refusal == ConfigurationWriteRefusal.NotFound)
            return TargetRefusal(write.Target!);
        if (write.Refusal == ConfigurationWriteRefusal.Edit)
            return EditRefusal(write.Edit!);

        var push = write.Push!;
        if (push.Pushed is { } pushed)
        {
            return ToolResult.Ok(new JsonObject
            {
                ["name"] = pushed.Name, ["harness"] = pushed.Harness, ["version"] = pushed.Version, ["documentHash"] = pushed.DocumentHash,
                ["entries"] = pushed.Entries, ["change"] = push.Created ? "created" : "unchanged",
            });
        }

        var message = push.Message!;
        return push.Error switch
        {
            ConfigurationPushError.Stale => ToolResult.Problem(
                ConfigurationProblemTypes.StaleVersion, message, StatusCodes.Status409Conflict, new JsonObject { ["currentVersion"] = push.CurrentVersion }),
            ConfigurationPushError.Removed => ToolResult.Problem(
                push.RenamedTo is null ? ConfigurationProblemTypes.Deleted : ConfigurationProblemTypes.Renamed, message, StatusCodes.Status409Conflict,
                new JsonObject { ["lastVersion"] = push.LastVersion, ["renamedTo"] = push.RenamedTo }),
            ConfigurationPushError.Secret => ToolResult.Problem(
                ConfigurationProblemTypes.Secret, message, StatusCodes.Status400BadRequest,
                new JsonObject { ["secrets"] = new JsonArray([.. push.Secrets.Select(s => (JsonNode)new JsonObject { ["key"] = s.Key, ["type"] = s.Type })]) }),
            ConfigurationPushError.TooLarge => ToolResult.Problem(ConfigurationProblemTypes.TooLarge, message, StatusCodes.Status413PayloadTooLarge),
            ConfigurationPushError.UnknownSnapshot => ToolResult.Problem(ConfigurationProblemTypes.UnknownSnapshot, message, StatusCodes.Status404NotFound),
            ConfigurationPushError.UnknownCreator => ToolResult.Problem(McpProblemTypes.InvalidArgument, message, StatusCodes.Status401Unauthorized),
            _ => ToolResult.Problem(ConfigurationProblemTypes.Invalid, message, StatusCodes.Status400BadRequest),
        };
    }

    private static CallToolResult EditRefusal(RedactedEditResult edit) => edit.Refusal switch
    {
        RedactedEditRefusal.NotFound => ToolResult.Problem(RedactedEditProblemTypes.TextNotFound, edit.Message!, StatusCodes.Status409Conflict),
        RedactedEditRefusal.Ambiguous => ToolResult.Problem(RedactedEditProblemTypes.TextAmbiguous, edit.Message!, StatusCodes.Status409Conflict),
        RedactedEditRefusal.TouchesSecret => ToolResult.Problem(RedactedEditProblemTypes.TouchesSecret, edit.Message!, StatusCodes.Status409Conflict),
        RedactedEditRefusal.Placeholder => ToolResult.Problem(RedactedEditProblemTypes.Placeholder, edit.Message!, StatusCodes.Status400BadRequest),
        RedactedEditRefusal.WholeContentOverSecret => ToolResult.Problem(RedactedEditProblemTypes.WholeContentOverSecret, edit.Message!, StatusCodes.Status409Conflict),
        _ => ToolResult.Invalid(edit.Message!),
    };
}
