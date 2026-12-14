using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Configurations;

/// <summary>Application service for an agent's writes to a named configuration: create one from a document it wrote, or edit one it read redacted (ADR 0007).</summary>
/// <remarks>
/// <para>
/// Both end in <see cref="ConfigurationService.PushAsync"/>, so a document is checked as any push is: format, size, and every
/// value that is never stored (an <c>env</c> value, an MCP server's <c>env</c> or <c>headers</c> values, anything the secret
/// patterns flag) refused with nothing stored. A held-back value given a value is one of those.
/// </para>
/// <para>
/// An edit is a list of replacements matched in the text of the version the agent read, the document as
/// <see cref="EditText"/> writes it, which is how a tool shows it. As for skills, agents and memory, an <c>old_text</c>
/// may not cover a <c>[redacted:...]</c> marker, and no new text, nor any file in the result, may hold <c>[redacted:</c>:
/// that text only comes from a redacted read.
/// </para>
/// </remarks>
public sealed class ConfigurationWriteService
{
    private static readonly JsonSerializerOptions EditJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly ConfigurationService _configurations;

    public ConfigurationWriteService(ConfigurationService configurations) => _configurations = configurations;

    /// <summary>A document as one line of JSON, as a tool shows it: the text an edit's <c>old_text</c> is found in.</summary>
    /// <remarks>Characters are written as themselves (<c>+</c>, <c>&lt;</c>, non-ASCII), as the MCP endpoint writes its answers.</remarks>
    public static string EditText(JsonNode document) => document.ToJsonString(EditJson);

    /// <summary>Creates the caller's configuration <paramref name="name"/> as version 1, from <paramref name="document"/> or a copy of a machine's stored snapshot.</summary>
    /// <param name="caller">Who creates it; its creator.</param>
    /// <param name="name">The configuration's name.</param>
    /// <param name="harness">The harness; <c>null</c> for the document's, or <see cref="SnapshotService.DefaultHarness"/> for a copy.</param>
    /// <param name="document">The document the agent wrote; <c>null</c> with <paramref name="fromMachine"/>.</param>
    /// <param name="fromMachine">The machine whose stored snapshot it copies, by id or name; <c>null</c> with <paramref name="document"/>.</param>
    /// <param name="fromVersion">With <paramref name="fromMachine"/>, the snapshot's version; <c>null</c> for the current one.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    public async Task<ConfigurationWrite> CreateAsync(
        RegistryCaller caller, string? name, string? harness, JsonNode? document, string? fromMachine, int? fromVersion, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ConfigurationWriteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Configuration, name: name).Caller(caller);
        try
        {
            if ((document is null) == (fromMachine is null))
                return Record(activity, ConfigurationWrite.Pushed(ConfigurationPushResult.Fail(ConfigurationPushError.Invalid, "Give either document or from_machine, not both.")));
            if (fromMachine is null && fromVersion is not null)
                return Record(activity, ConfigurationWrite.Pushed(ConfigurationPushResult.Fail(ConfigurationPushError.Invalid, "from_version goes with from_machine.")));

            SnapshotReference? from = null;
            if (fromMachine is not null)
            {
                var target = await _configurations.FindTargetAsync(caller, null, fromMachine, harness, cancellationToken);
                if (target.Snapshot is not { } snapshot)
                    return Record(activity, ConfigurationWrite.NotFound(target));
                from = new SnapshotReference(snapshot.MachineId, fromVersion);
            }
            else if (PlaceholderIn(document!, $"The document for '{name}'") is { } placeholder)
            {
                return Record(activity, ConfigurationWrite.Edited(placeholder));
            }

            return Record(activity, ConfigurationWrite.Pushed(await _configurations.PushAsync(caller, new ConfigurationPush(name, harness, 0, document, from), cancellationToken)));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Makes a new version of the caller's configuration <paramref name="name"/> from the version <paramref name="baseVersion"/> the agent read, changed by <paramref name="edits"/> or replaced by <paramref name="document"/>.</summary>
    /// <param name="caller">Who edits; only their own configurations are found.</param>
    /// <param name="name">The configuration's name.</param>
    /// <param name="harness">The harness; <c>null</c> for <see cref="SnapshotService.DefaultHarness"/>.</param>
    /// <param name="baseVersion">The version the agent read; refused as stale when it is not the current one.</param>
    /// <param name="edits">Replacements matched in that version's <see cref="EditText"/>; <c>null</c> with <paramref name="document"/>.</param>
    /// <param name="document">The whole new document, allowed only when nothing in the version is redacted; <c>null</c> with <paramref name="edits"/>.</param>
    /// <param name="cancellationToken">Cancels the write.</param>
    public async Task<ConfigurationWrite> EditAsync(
        RegistryCaller caller, string name, string? harness, int baseVersion, IReadOnlyList<TextReplacement>? edits, JsonNode? document,
        CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ConfigurationWriteService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Configuration, name: name, version: baseVersion).Caller(caller);
        try
        {
            if ((edits is null) == (document is null))
                return Record(activity, ConfigurationWrite.Pushed(ConfigurationPushResult.Fail(ConfigurationPushError.Invalid, "Give either edits or document, not both.")));

            var current = await _configurations.FindVersionAsync(caller, name, harness, null, cancellationToken);
            if (current.Value is not { } stored)
            {
                var removed = (await _configurations.ListRemovedAsync(caller, harness, cancellationToken)).FirstOrDefault(r => r.Name == name);
                if (removed is not null && baseVersion >= 1 && baseVersion <= removed.LastVersion)
                    return Record(activity, ConfigurationWrite.Pushed(ConfigurationPushResult.Removed(removed.Name, removed.LastVersion, removed.RenamedTo, baseVersion)));
                return Record(activity, ConfigurationWrite.NotFound(ConfigurationTarget.Unknown(ConfigurationTargetOutcome.UnknownConfiguration, current.Missing!)));
            }

            if (stored.Version != baseVersion)
            {
                return Record(activity, ConfigurationWrite.Pushed(ConfigurationPushResult.Stale(
                    name, stored.Version, new ConfigurationVersionStaleException(name, baseVersion, stored.Version).Message)));
            }

            var what = $"the configuration '{name}'";
            var text = EditText(stored.Document.ToJson(stored.Files, redacted: false));
            var edited = document is null ? RedactedEdit.Apply(text, edits, what) : RedactedEdit.Replace(text, EditText(document), what);
            if (edited.Refusal != RedactedEditRefusal.None)
                return Record(activity, ConfigurationWrite.Edited(edited));

            JsonNode? result;
            try
            {
                result = JsonNode.Parse(edited.Text!);
            }
            catch (JsonException ex)
            {
                return Record(activity, ConfigurationWrite.Pushed(ConfigurationPushResult.Fail(
                    ConfigurationPushError.Invalid, $"After the edits, {what} is not JSON ({ex.Message}). Nothing was stored.")));
            }

            if (result is not null && PlaceholderIn(result, what) is { } placeholder)
                return Record(activity, ConfigurationWrite.Edited(placeholder));

            return Record(activity, ConfigurationWrite.Pushed(
                await _configurations.PushAsync(caller, new ConfigurationPush(name, harness, baseVersion, result, null), cancellationToken)));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // Tags the span with how a write ended: the push's outcome, or why it stopped before one.
    private static ConfigurationWrite Record(Activity? activity, ConfigurationWrite write)
    {
        if (write.Push is { } push)
        {
            if (push.Error is { } error)
                activity.Refused(error);
            else if (push.Pushed is { } pushed)
                activity.ResourceId(pushed.Id).ResourceVersion(pushed.Version).Outcome(push.Created ? ProtostarOutcome.Created : ProtostarOutcome.Unchanged);
        }
        else if (write.Edit is { } edit)
            activity.Refused(edit.Refusal);
        else if (write.Target is { } target)
            activity.Refused(target.Outcome);
        return write;
    }

    // The refusal of a document holding [redacted: in its text or in any file's text; null when it holds none.
    private static RedactedEditResult? PlaceholderIn(JsonNode document, string what)
    {
        if (RedactedEdit.PlaceholderProblem(EditText(document), what) is { } inText)
            return inText;

        foreach (var (key, bytes) in ConfigurationDocument.Parse(document).Files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (RedactedEdit.Text(bytes) is { } file && RedactedEdit.PlaceholderProblem(file, $"{what}, file {key},") is { } inFile)
                return inFile;
        }

        return null;
    }
}

/// <summary>Why an agent's configuration write stopped before the push, beyond the push's own refusals.</summary>
public enum ConfigurationWriteRefusal
{
    None,

    /// <summary>The configuration, or the machine to copy, is not the caller's; <see cref="ConfigurationWrite.Target"/> says why.</summary>
    NotFound,

    /// <summary>The edit could not be applied; <see cref="ConfigurationWrite.Edit"/> says why.</summary>
    Edit,
}

/// <summary>The outcome of an agent's configuration write: the push's result, or why it stopped before one.</summary>
/// <param name="Push">The push's result, stored or refused; <c>null</c> when it stopped before.</param>
/// <param name="Refusal">Why it stopped before a push.</param>
/// <param name="Target">For <see cref="ConfigurationWriteRefusal.NotFound"/>, the lookup that found nothing.</param>
/// <param name="Edit">For <see cref="ConfigurationWriteRefusal.Edit"/>, the edit's refusal.</param>
public sealed record ConfigurationWrite(ConfigurationPushResult? Push, ConfigurationWriteRefusal Refusal, ConfigurationTarget? Target, RedactedEditResult? Edit)
{
    public static ConfigurationWrite Pushed(ConfigurationPushResult push) => new(push, ConfigurationWriteRefusal.None, null, null);

    public static ConfigurationWrite NotFound(ConfigurationTarget target) => new(null, ConfigurationWriteRefusal.NotFound, target, null);

    public static ConfigurationWrite Edited(RedactedEditResult refusal) => new(null, ConfigurationWriteRefusal.Edit, null, refusal);
}
