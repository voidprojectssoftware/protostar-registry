using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Sessions;

namespace Protostar.Registry.Api.Configurations;

/// <summary>Application service that compares two configuration documents for a caller: stored snapshots, named configurations, or one sent as it is now.</summary>
/// <remarks>
/// The one diff every client uses (ADR 0007): <c>config diff</c> over HTTP, the apply preview, and the MCP <c>diff_config</c>
/// tool. A side is a stored snapshot (a machine, and a version or the current one), a named configuration (a name, and a
/// version or the current one), or a document the client sends for its machine as it is now. A sent document is checked as a
/// push is, secrets refused, and never stored. Changes nothing.
/// </remarks>
public sealed class ConfigurationDiffService
{
    /// <summary>The name a sent document's side is shown with when its machine is not registered.</summary>
    public const string UnregisteredName = "this machine";

    private readonly RegistryDbContext _db;
    private readonly SnapshotService _snapshots;
    private readonly ConfigurationService _configurations;

    public ConfigurationDiffService(RegistryDbContext db, SnapshotService snapshots, ConfigurationService configurations)
    {
        _db = db;
        _snapshots = snapshots;
        _configurations = configurations;
    }

    /// <summary>Compares <paramref name="left"/> with <paramref name="right"/> for <paramref name="caller"/>.</summary>
    /// <param name="caller">Whose snapshots and machines the sides name.</param>
    /// <param name="harness">The harness both sides are for; <c>null</c> for <see cref="SnapshotService.DefaultHarness"/>.</param>
    /// <param name="left">The first side.</param>
    /// <param name="right">The second side.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    public async Task<ConfigurationDiffResult> DiffAsync(
        RegistryCaller caller, string? harness, ConfigurationDiffRequestSide? left, ConfigurationDiffRequestSide? right, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ConfigurationDiffService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Configuration).Caller(caller);
        try
        {
            harness ??= SnapshotService.DefaultHarness;
            if (left is null || right is null)
                return Record(activity, ConfigurationDiffResult.Fail(ConfigurationDiffError.Invalid, "Name both sides, left and right."));

            var l = await SideAsync(caller, harness, DiffSideName.Left, left, cancellationToken);
            if (l.Error is not null)
                return Record(activity, l.Error);
            var r = await SideAsync(caller, harness, DiffSideName.Right, right, cancellationToken);
            if (r.Error is not null)
                return Record(activity, r.Error);

            var diff = ConfigurationDiff.Compare(l.Side!, r.Side!);
            return Record(activity, new ConfigurationDiffResult(new ConfigurationDiffOutcome(harness, l.Described!, r.Described!, diff), null, null, []));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Compares two stored sides named as an agent names them, a configuration by name or a machine by id or name, with <see cref="DiffAsync"/>.</summary>
    /// <param name="caller">Whose configurations and snapshots the sides name.</param>
    /// <param name="harness">The harness both sides are for; <c>null</c> for <see cref="SnapshotService.DefaultHarness"/>.</param>
    /// <param name="left">The first side.</param>
    /// <param name="right">The second side.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <remarks>Each side is found with <see cref="ConfigurationService.FindTargetAsync"/>, then the comparison is the one every client gets.</remarks>
    public async Task<ConfigurationTargetDiff> DiffTargetsAsync(
        RegistryCaller caller, string? harness, ConfigurationDiffTarget left, ConfigurationDiffTarget right, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<ConfigurationDiffService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Configuration).Caller(caller);
        try
        {
            var l = await _configurations.FindTargetAsync(caller, left.Configuration, left.Machine, harness, cancellationToken);
            if (l.Outcome != ConfigurationTargetOutcome.Found)
                return Record(activity, new ConfigurationTargetDiff(l with { Message = $"The {DiffSideName.Left} side: {l.Message}" }, null));
            var r = await _configurations.FindTargetAsync(caller, right.Configuration, right.Machine, harness, cancellationToken);
            if (r.Outcome != ConfigurationTargetOutcome.Found)
                return Record(activity, new ConfigurationTargetDiff(r with { Message = $"The {DiffSideName.Right} side: {r.Message}" }, null));

            return Record(activity, new ConfigurationTargetDiff(null, await DiffAsync(caller, harness, Side(l, left.Version), Side(r, right.Version), cancellationToken)));

            static ConfigurationDiffRequestSide Side(ConfigurationTarget target, int? version) => target.Name is { } name
                ? new ConfigurationDiffRequestSide(null, version, null, null, name)
                : new ConfigurationDiffRequestSide(target.Snapshot!.MachineId, version, null);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // Tags the span with how a diff ended: refused by its error, or made.
    private static ConfigurationDiffResult Record(Activity? activity, ConfigurationDiffResult result)
    {
        if (result.Error is { } error)
            activity.Refused(error);
        else
            activity.Outcome(ProtostarOutcome.Ok);
        return result;
    }

    // Tags the span with a side that was not found, or the diff's own outcome.
    private static ConfigurationTargetDiff Record(Activity? activity, ConfigurationTargetDiff result)
    {
        if (result.Refused is { } refused)
            activity.Refused(refused.Outcome);
        else if (result.Diff is { } diff)
            Record(activity, diff);
        return result;
    }

    private sealed record ResolvedSide(ConfigurationDiffSide? Side, ConfigurationDiffSideDescription? Described, ConfigurationDiffResult? Error);

    private async Task<ResolvedSide> SideAsync(
        RegistryCaller caller, string harness, string name, ConfigurationDiffRequestSide side, CancellationToken cancellationToken)
    {
        if (side.Configuration is { } configurationName)
        {
            if (side.MachineId is not null || side.Document is not null)
                return Failed(ConfigurationDiffError.Invalid, $"The {name} side names a configuration, so it has no machineId or document.");
            var stored = await _configurations.FindVersionAsync(caller, configurationName, harness, side.Version, cancellationToken);
            if (stored.Value is not { } configuration)
                return Failed(ConfigurationDiffError.UnknownConfiguration, stored.Missing!);

            // A configuration belongs to no machine; when it is a copy of a snapshot, that machine's system is the one its
            // values may be tied to.
            var origin = configuration.Source?.OperatingSystem ?? "unknown";
            return new ResolvedSide(
                new ConfigurationDiffSide(configuration.Document, configuration.Files, origin),
                new ConfigurationDiffSideDescription(null, null, origin, configuration.Version, configuration.Name),
                null);
        }

        if (side.MachineId is not { } machineId || machineId == Guid.Empty)
            return Failed(ConfigurationDiffError.Invalid, $"The {name} side needs machineId, a GUID, or configuration, a name.");

        if (side.Document is null)
        {
            var found = await _snapshots.FindVersionAsync(caller, machineId, harness, side.Version, cancellationToken);
            if (found.Value is not { } stored)
                return Failed(ConfigurationDiffError.UnknownSnapshot, found.Missing!);
            return new ResolvedSide(
                new ConfigurationDiffSide(stored.Document, stored.Files, stored.OperatingSystem),
                new ConfigurationDiffSideDescription(machineId, stored.MachineName, stored.OperatingSystem, stored.Version, SnapshotId: stored.SnapshotId),
                null);
        }

        if (side.Version is not null)
            return Failed(ConfigurationDiffError.Invalid, $"The {name} side sends a document, so it has no version.");

        var parsed = ConfigurationDocument.Parse(side.Document);
        if (parsed.Document is not { } document)
        {
            var error = parsed.Refusal == ConfigurationDocumentRefusal.Secret ? ConfigurationDiffError.Secret
                : parsed.Refusal == ConfigurationDocumentRefusal.TooLarge ? ConfigurationDiffError.TooLarge
                : ConfigurationDiffError.Invalid;
            return new ResolvedSide(null, null, ConfigurationDiffResult.Fail(error, parsed.Problem!, parsed.Secrets));
        }

        if (document.Harness != harness)
            return Failed(ConfigurationDiffError.Invalid, $"The {name} side's document is for '{document.Harness}', not '{harness}'.");

        var machine = await _db.Machines.AsNoTracking()
            .Where(m => m.OwnerId == caller.UserId && m.Id == machineId)
            .Select(m => new { m.Name, m.OperatingSystem })
            .FirstOrDefaultAsync(cancellationToken);
        // A machine that has never written anything (a read-only token's) is not registered, and a diff registers nothing:
        // the client says what system it runs instead.
        if (machine is null && Machine.NormaliseOperatingSystem(side.OperatingSystem) is not { } sentSystem)
        {
            return Failed(ConfigurationDiffError.UnknownMachine,
                $"Machine {machineId} is not registered. Register it with PUT /v1/machines/{{machineId}}, or send its operatingSystem.");
        }

        var system = machine?.OperatingSystem ?? Machine.NormaliseOperatingSystem(side.OperatingSystem)!;
        return new ResolvedSide(
            new ConfigurationDiffSide(document, parsed.Files, system),
            new ConfigurationDiffSideDescription(machineId, machine?.Name ?? UnregisteredName, system, null),
            null);
    }

    private static ResolvedSide Failed(ConfigurationDiffError error, string message) => new(null, null, ConfigurationDiffResult.Fail(error, message));
}

/// <summary>One side of a diff as a client names it: a machine's stored snapshot, a named configuration, or a document sent for a machine as it is now.</summary>
/// <param name="MachineId">The caller's machine; <c>null</c> with <paramref name="Configuration"/>.</param>
/// <param name="Version">For a stored snapshot or configuration, the version; <c>null</c> for the current one. Never given with <paramref name="Document"/>.</param>
/// <param name="Document">A document as a push sends it, for the machine as it is now; <c>null</c> to read what is stored.</param>
/// <param name="OperatingSystem">With <paramref name="Document"/>, the system the machine runs, used when the machine is not registered.</param>
/// <param name="Configuration">The name of one of the caller's configurations; never given with a machine or a document.</param>
public sealed record ConfigurationDiffRequestSide(Guid? MachineId, int? Version, JsonNode? Document, string? OperatingSystem = null, string? Configuration = null);

/// <summary>Which machine or configuration a side is, and which stored version; <see cref="Version"/> is <c>null</c> for a document sent as it is now.</summary>
/// <param name="MachineId">The machine; <c>null</c> for a configuration.</param>
/// <param name="MachineName">Its name; <c>null</c> for a configuration.</param>
/// <param name="OperatingSystem">The machine's system; for a configuration, the system of the machine it was copied from, or <c>unknown</c>.</param>
/// <param name="Version">The stored version compared.</param>
/// <param name="Configuration">The configuration's name; <c>null</c> for a machine.</param>
/// <param name="SnapshotId">The stored snapshot read for a machine's side (ADR 0009); <c>null</c> for a document sent as it is now, and for a configuration.</param>
public sealed record ConfigurationDiffSideDescription(
    Guid? MachineId, string? MachineName, string OperatingSystem, int? Version, string? Configuration = null, Guid? SnapshotId = null);

/// <summary>A diff and the two sides it compared.</summary>
public sealed record ConfigurationDiffOutcome(string Harness, ConfigurationDiffSideDescription Left, ConfigurationDiffSideDescription Right, ConfigurationDiff Diff);

/// <summary>Why a diff was not made.</summary>
public enum ConfigurationDiffError
{
    /// <summary>A side is missing or malformed, or a sent document does not follow the format.</summary>
    Invalid,

    /// <summary>A sent document holds a value that is never sent; see <see cref="ConfigurationDiffResult.Secrets"/>.</summary>
    Secret,

    /// <summary>A sent document is over the size limits.</summary>
    TooLarge,

    /// <summary>A side names a snapshot or version the caller does not have.</summary>
    UnknownSnapshot,

    /// <summary>A sent document's machine is not one of the caller's registered machines.</summary>
    UnknownMachine,

    /// <summary>A side names a configuration or version the caller does not have.</summary>
    UnknownConfiguration,
}

/// <summary>The outcome of a diff: the diff, or why there is none.</summary>
public sealed record ConfigurationDiffResult(
    ConfigurationDiffOutcome? Value, ConfigurationDiffError? Error, string? Message, IReadOnlyList<ConfigurationSecret> Secrets)
{
    public static ConfigurationDiffResult Fail(ConfigurationDiffError error, string message, IReadOnlyList<ConfigurationSecret>? secrets = null) =>
        new(null, error, message, secrets ?? []);
}
