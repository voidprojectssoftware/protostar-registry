using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Sessions;

namespace Protostar.Registry.Api.Configurations;

/// <summary>Application service that compares two configuration documents for a caller: stored snapshots, or one sent as it is now.</summary>
/// <remarks>
/// The one diff every client uses (ADR 0007): <c>config diff</c> over HTTP, the apply preview, and the MCP <c>diff_config</c>
/// tool. A side is a stored snapshot (a machine, and a version or the current one), or a document the client sends for its
/// machine as it is now. A sent document is checked as a push is, secrets refused, and never stored. Changes nothing.
/// </remarks>
public sealed class ConfigurationDiffService
{
    /// <summary>The name a sent document's side is shown with when its machine is not registered.</summary>
    public const string UnregisteredName = "this machine";

    private readonly RegistryDbContext _db;
    private readonly SnapshotService _snapshots;

    public ConfigurationDiffService(RegistryDbContext db, SnapshotService snapshots)
    {
        _db = db;
        _snapshots = snapshots;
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
        harness ??= SnapshotService.DefaultHarness;
        if (left is null || right is null)
            return ConfigurationDiffResult.Fail(ConfigurationDiffError.Invalid, "Name both sides, left and right.");

        var l = await SideAsync(caller, harness, DiffSideName.Left, left, cancellationToken);
        if (l.Error is not null)
            return l.Error;
        var r = await SideAsync(caller, harness, DiffSideName.Right, right, cancellationToken);
        if (r.Error is not null)
            return r.Error;

        var diff = ConfigurationDiff.Compare(l.Side!, r.Side!);
        return new ConfigurationDiffResult(new ConfigurationDiffOutcome(harness, l.Described!, r.Described!, diff), null, null, []);
    }

    private sealed record ResolvedSide(ConfigurationDiffSide? Side, ConfigurationDiffSideDescription? Described, ConfigurationDiffResult? Error);

    private async Task<ResolvedSide> SideAsync(
        RegistryCaller caller, string harness, string name, ConfigurationDiffRequestSide side, CancellationToken cancellationToken)
    {
        if (side.MachineId is not { } machineId || machineId == Guid.Empty)
            return Failed(ConfigurationDiffError.Invalid, $"The {name} side needs machineId, a GUID.");

        if (side.Document is null)
        {
            var found = await _snapshots.FindVersionAsync(caller, machineId, harness, side.Version, cancellationToken);
            if (found.Value is not { } stored)
                return Failed(ConfigurationDiffError.UnknownSnapshot, found.Missing!);
            return new ResolvedSide(
                new ConfigurationDiffSide(stored.Document, stored.Files, stored.OperatingSystem),
                new ConfigurationDiffSideDescription(machineId, stored.MachineName, stored.OperatingSystem, stored.Version),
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

/// <summary>One side of a diff as a client names it: a machine's stored snapshot, or a document sent for that machine as it is now.</summary>
/// <param name="MachineId">The caller's machine.</param>
/// <param name="Version">For a stored snapshot, the version; <c>null</c> for the current one. Never given with <paramref name="Document"/>.</param>
/// <param name="Document">A document as a push sends it, for the machine as it is now; <c>null</c> to read the stored snapshot.</param>
/// <param name="OperatingSystem">With <paramref name="Document"/>, the system the machine runs, used when the machine is not registered.</param>
public sealed record ConfigurationDiffRequestSide(Guid? MachineId, int? Version, JsonNode? Document, string? OperatingSystem = null);

/// <summary>Which machine a side is, and which stored version; <see cref="Version"/> is <c>null</c> for a document sent as it is now.</summary>
public sealed record ConfigurationDiffSideDescription(Guid MachineId, string MachineName, string OperatingSystem, int? Version);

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
}

/// <summary>The outcome of a diff: the diff, or why there is none.</summary>
public sealed record ConfigurationDiffResult(
    ConfigurationDiffOutcome? Value, ConfigurationDiffError? Error, string? Message, IReadOnlyList<ConfigurationSecret> Secrets)
{
    public static ConfigurationDiffResult Fail(ConfigurationDiffError error, string message, IReadOnlyList<ConfigurationSecret>? secrets = null) =>
        new(null, error, message, secrets ?? []);
}
