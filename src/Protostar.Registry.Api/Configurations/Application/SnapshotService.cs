using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Configurations;

/// <summary>Application service for machine snapshots: push one, list the caller's, read one version, delete one.</summary>
/// <remarks>Every query is scoped to the caller as owner; another user's machine or snapshot answers as missing.</remarks>
public sealed class SnapshotService
{
    private readonly RegistryDbContext _db;

    public SnapshotService(RegistryDbContext db) => _db = db;

    /// <summary>The harness a read or delete means when it names none.</summary>
    public const string DefaultHarness = "claude-code";

    /// <summary>Validates <paramref name="document"/> and records it as <paramref name="machineId"/>'s snapshot for its harness.</summary>
    /// <param name="caller">Who pushes; the snapshot is theirs.</param>
    /// <param name="machineId">One of the caller's registered machines, as the request names it; <c>null</c> or empty is refused.</param>
    /// <param name="harness">The harness the request names; <c>null</c> to take the document's. Must match it.</param>
    /// <param name="document">The document as sent.</param>
    /// <param name="cancellationToken">Cancels the push.</param>
    /// <remarks>
    /// Two pushes of one machine racing for the same version number, or for its first snapshot, are decided by the unique
    /// indexes. The loser tries once more over what the winner saved, which turns an identical document into unchanged.
    /// </remarks>
    public async Task<SnapshotPushResult> PushAsync(
        RegistryCaller caller, Guid? requestedMachineId, string? harness, JsonNode? document, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SnapshotService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Snapshot).Caller(caller).Machine(requestedMachineId);
        try
        {
            return Record(activity, await PushCoreAsync(caller, requestedMachineId, harness, document, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // The push itself, inside PushAsync's span.
    private async Task<SnapshotPushResult> PushCoreAsync(
        RegistryCaller caller, Guid? requestedMachineId, string? harness, JsonNode? document, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        if (requestedMachineId is not { } machineId || machineId == Guid.Empty)
            return SnapshotPushResult.MissingMachine("machineId must be the pushing machine's id, a GUID.");

        var parsed = ConfigurationDocument.Parse(document);
        if (parsed.Document is not { } parsedDocument)
            return SnapshotPushResult.Refused(parsed.Refusal!.Value, parsed.Problem!, parsed.Secrets);
        if (harness is not null && harness != parsedDocument.Harness)
            return SnapshotPushResult.Refused(ConfigurationDocumentRefusal.Invalid, $"The request names harness '{harness}' but the document is for '{parsedDocument.Harness}'.", []);

        var machine = await _db.Machines.FirstOrDefaultAsync(m => m.OwnerId == ownerId && m.Id == machineId, cancellationToken);
        if (machine is null)
            return SnapshotPushResult.UnknownMachine($"Machine {machineId} is not registered. Register it with PUT /v1/machines/{{machineId}} first.");

        var provenance = await PushProvenance.CaptureAsync(_db, caller, machineId, cancellationToken, parsedDocument.Harness);
        for (var attempt = 1; ; attempt++)
        {
            var now = DateTimeOffset.UtcNow;
            var snapshot = await _db.MachineSnapshots
                .FirstOrDefaultAsync(s => s.OwnerId == ownerId && s.MachineId == machineId && s.Harness == parsedDocument.Harness, cancellationToken);
            if (snapshot is null)
            {
                snapshot = MachineSnapshot.Create(ownerId, machineId, parsedDocument.Harness, now);
                _db.MachineSnapshots.Add(snapshot);
            }

            var outcome = snapshot.Push(ownerId, parsedDocument, parsed.Files, now, provenance);
            if (!outcome.Created)
                return SnapshotPushResult.Stored(false, machineId, outcome.Version, parsedDocument, snapshot.Id);

            _db.Add(snapshot.Versions.Single());
            machine.Seen(now);
            try
            {
                await _db.SaveChangesRacingAsync(cancellationToken);
                return SnapshotPushResult.Stored(true, machineId, outcome.Version, parsedDocument, snapshot.Id);
            }
            catch (DbUpdateException ex) when (attempt == 1 && ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                _db.ChangeTracker.Clear();
                machine = await _db.Machines.FirstAsync(m => m.OwnerId == ownerId && m.Id == machineId, cancellationToken);
            }
        }
    }

    /// <summary>The caller's snapshots, each with its machine and current version, ordered by machine name.</summary>
    public async Task<IReadOnlyList<SnapshotSummary>> ListAsync(RegistryCaller caller, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SnapshotService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Snapshot).Caller(caller);
        try
        {
            var snapshots = await ListSnapshotsAsync(caller, null, cancellationToken);
            activity.Items(snapshots.Count).Outcome(ProtostarOutcome.Ok);
            return snapshots;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // The caller's snapshots, or only the one with this id.
    private async Task<IReadOnlyList<SnapshotSummary>> ListSnapshotsAsync(RegistryCaller caller, Guid? id, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        var rows = await _db.MachineSnapshots.AsNoTracking()
            .Where(s => s.OwnerId == ownerId && s.CurrentVersionNumber > 0 && (id == null || s.Id == id))
            .Join(_db.Machines, s => new { s.OwnerId, Id = s.MachineId }, m => new { m.OwnerId, m.Id }, (s, m) => new { Snapshot = s, Machine = m })
            .Select(r => new
            {
                r.Snapshot.Id,
                r.Snapshot.MachineId,
                MachineName = r.Machine.Name,
                r.Machine.OperatingSystem,
                r.Snapshot.Harness,
                Version = _db.MachineSnapshotVersions
                    .Where(v => v.SnapshotId == r.Snapshot.Id && v.VersionNumber == r.Snapshot.CurrentVersionNumber)
                    .Select(v => new { v.VersionNumber, v.DocumentHash, v.EntryCount, v.Size, v.PushedAt, v.Provenance })
                    .First(),
            })
            .ToListAsync(cancellationToken);

        return rows
            .Select(r => new SnapshotSummary(
                r.MachineId, r.MachineName, r.OperatingSystem, r.Harness, r.Version.VersionNumber, r.Version.DocumentHash.Value, r.Version.EntryCount,
                r.Version.Size, r.Version.PushedAt, r.Id, Provenance.OrMachine(r.Version.Provenance, r.MachineId)))
            .OrderBy(s => s.MachineName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Harness, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>One version of the caller's snapshot of <paramref name="machineId"/>, with its files, or why there is none.</summary>
    /// <param name="caller">Who reads; only their own snapshots are found.</param>
    /// <param name="machineId">The machine.</param>
    /// <param name="harness">The harness; <c>null</c> for <see cref="DefaultHarness"/>.</param>
    /// <param name="version">The version number; <c>null</c> for the current version.</param>
    /// <param name="redacted">Pass every value and file through the secret patterns, as <see cref="ConfigurationDocument.ToJson"/> describes.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public async Task<SnapshotLookup<SnapshotContent>> GetContentAsync(
        RegistryCaller caller, Guid machineId, string? harness, int? version, bool redacted, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SnapshotService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Snapshot, version: version).Caller(caller).Machine(machineId);
        try
        {
            var found = await FindVersionAsync(caller, machineId, harness, version, cancellationToken);
            if (found.Value is not { } stored)
                return Record(activity, SnapshotLookup<SnapshotContent>.NotFound(found.Missing!));

            activity.ResourceVersion(stored.Version);
            return Record(activity, SnapshotLookup<SnapshotContent>.Found(new SnapshotContent(
                machineId, stored.MachineName, stored.OperatingSystem, stored.Document.Harness, stored.Version, stored.Document.Hash.Value, stored.PushedAt,
                redacted, stored.Document.ToJson(stored.Files, redacted), stored.SnapshotId, stored.Provenance)));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>One version of the caller's snapshot of <paramref name="machineId"/> with its files and machine, or why there is none.</summary>
    /// <param name="caller">Who reads; only their own snapshots are found.</param>
    /// <param name="machineId">The machine.</param>
    /// <param name="harness">The harness; <c>null</c> for <see cref="DefaultHarness"/>.</param>
    /// <param name="version">The version number; <c>null</c> for the current version.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public async Task<SnapshotLookup<StoredSnapshotVersion>> FindVersionAsync(
        RegistryCaller caller, Guid machineId, string? harness, int? version, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        harness ??= DefaultHarness;
        var what = version is { } v ? $"version {v} of a snapshot" : "snapshot";
        var missing = SnapshotLookup<StoredSnapshotVersion>.NotFound($"You have no {what} of machine {machineId} for {harness}.");

        var snapshot = await _db.MachineSnapshots.AsNoTracking()
            .Where(s => s.OwnerId == ownerId && s.MachineId == machineId && s.Harness == harness && s.CurrentVersionNumber > 0)
            .Join(_db.Machines, s => new { s.OwnerId, Id = s.MachineId }, m => new { m.OwnerId, m.Id }, (s, m) => new { s.Id, s.CurrentVersionNumber, m.Name, m.OperatingSystem })
            .FirstOrDefaultAsync(cancellationToken);
        if (snapshot is null)
            return missing;

        var number = version ?? snapshot.CurrentVersionNumber;
        var found = await _db.MachineSnapshotVersions.AsNoTracking()
            .Include(v => v.Files)
            .FirstOrDefaultAsync(v => v.SnapshotId == snapshot.Id && v.VersionNumber == number, cancellationToken);
        if (found is null)
            return missing;

        var files = found.Files.ToDictionary(f => f.Key, f => f.Content, StringComparer.Ordinal);
        return SnapshotLookup<StoredSnapshotVersion>.Found(
            new StoredSnapshotVersion(
                machineId, snapshot.Name, snapshot.OperatingSystem, found.VersionNumber, found.PushedAt, found.ToDocument(), files, snapshot.Id,
                Provenance.OrMachine(found.Provenance, machineId)));
    }

    /// <summary>The caller's snapshot with id <paramref name="id"/> (ADR 0009), described by its current version, and one version's document when asked.</summary>
    /// <param name="caller">The caller; only their snapshots are found.</param>
    /// <param name="id">The snapshot's id.</param>
    /// <param name="content">Also return the current version's document, or <paramref name="version"/>'s.</param>
    /// <param name="version">The version whose document to return; implies <paramref name="content"/>.</param>
    /// <param name="redacted">Read the document redacted, as <see cref="GetContentAsync"/> does.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public async Task<SnapshotLookup<(SnapshotSummary Snapshot, SnapshotContent? Content)>> GetByIdAsync(
        RegistryCaller caller, Guid id, bool content, int? version, bool redacted, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SnapshotService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Snapshot, id, version: version).Caller(caller);
        try
        {
            if ((await ListSnapshotsAsync(caller, id, cancellationToken)).FirstOrDefault() is not { } snapshot)
                return Record(activity, SnapshotLookup<(SnapshotSummary, SnapshotContent?)>.NotFound($"You have no snapshot {id}."));
            activity.Machine(snapshot.MachineId);
            if (!content && version is null)
                return Record(activity, SnapshotLookup<(SnapshotSummary, SnapshotContent?)>.Found((snapshot, null)));

            var read = await GetContentAsync(caller, snapshot.MachineId, snapshot.Harness, version, redacted, cancellationToken);
            if (read.Value is not { } document)
                return Record(activity, SnapshotLookup<(SnapshotSummary, SnapshotContent?)>.NotFound($"Your snapshot {id} has no version {version}."));
            activity.ResourceVersion(document.Version);
            return Record(activity, SnapshotLookup<(SnapshotSummary, SnapshotContent?)>.Found((snapshot, document)));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Deletes the caller's snapshot with id <paramref name="id"/>, or, for the route from before ids, the machine's snapshot.</summary>
    /// <param name="caller">The caller.</param>
    /// <param name="id">The snapshot's id (ADR 0009); or, as before ids, the id of the machine whose snapshot to delete.</param>
    /// <param name="harness">Only with a machine id: the harness, <see cref="DefaultHarness"/> when <c>null</c>.</param>
    /// <param name="cancellationToken">Cancels the delete.</param>
    /// <remarks>
    /// <c>DELETE /v1/snapshots/{id}</c> took a machine id before snapshots had their own, and the two are one path to the router. A
    /// <paramref name="harness"/> says the value is a machine id; without one, a value that is one of the caller's snapshot ids deletes that
    /// snapshot, and any other is taken as a machine id. Snapshot ids are the registry's and machine ids the client's, both random, so a
    /// value is never both.
    /// </remarks>
    public async Task<SnapshotLookup<bool>> DeleteByIdAsync(RegistryCaller caller, Guid id, string? harness, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SnapshotService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Snapshot, harness is null ? id : null).Caller(caller);
        try
        {
            if (harness is null)
            {
                var deleted = await _db.MachineSnapshots.Where(s => s.OwnerId == caller.UserId && s.Id == id).ExecuteDeleteAsync(cancellationToken) > 0;
                if (deleted)
                    return Record(activity, SnapshotLookup<bool>.Found(true));
            }

            activity.Machine(id);
            return Record(activity, await DeleteAsync(caller, id, harness, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Deletes the caller's snapshot of <paramref name="machineId"/> for <paramref name="harness"/> with every version, or says there is none.</summary>
    /// <remarks>
    /// <paramref name="harness"/> <c>null</c> means <see cref="DefaultHarness"/>. The machine stays registered. The versions and
    /// their files cascade from the snapshot row.
    /// </remarks>
    public async Task<SnapshotLookup<bool>> DeleteAsync(RegistryCaller caller, Guid machineId, string? harness, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<SnapshotService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Snapshot).Caller(caller).Machine(machineId);
        try
        {
            harness ??= DefaultHarness;
            var deleted = await _db.MachineSnapshots
                .Where(s => s.OwnerId == caller.UserId && s.MachineId == machineId && s.Harness == harness)
                .ExecuteDeleteAsync(cancellationToken) > 0;
            return Record(activity, deleted ? SnapshotLookup<bool>.Found(true) : SnapshotLookup<bool>.NotFound($"You have no snapshot of machine {machineId} for {harness}."));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // Tags the span with the version a push left current and how it ended; a refused document by why.
    private static SnapshotPushResult Record(Activity? activity, SnapshotPushResult result)
    {
        if (result.Refusal is { } refusal)
            activity.Refused(refusal);
        else if (result.Error is { } error)
            activity.Refused(error);
        else if (result.Pushed is { } pushed)
            activity.ResourceVersion(pushed.Version).Outcome(result.Created ? ProtostarOutcome.Created : ProtostarOutcome.Unchanged);
        return result;
    }

    // Tags the span with whether a read or delete found what it asked for; a miss answers 404.
    private static SnapshotLookup<T> Record<T>(Activity? activity, SnapshotLookup<T> lookup)
    {
        if (lookup.Missing is not null)
            activity.Refused("not-found");
        else
            activity.Outcome(ProtostarOutcome.Ok);
        return lookup;
    }
}

/// <summary>Why a snapshot push stored nothing.</summary>
public enum SnapshotPushError
{
    /// <summary>The request names no machine, or not as a GUID.</summary>
    MissingMachine,

    /// <summary>The machine is not one of the caller's registered machines.</summary>
    UnknownMachine,

    /// <summary>The document was refused; see <see cref="SnapshotPushResult.Refusal"/>.</summary>
    Document,
}

/// <summary>The outcome of a snapshot push: what is stored now, or why nothing was.</summary>
/// <remarks>The stored document is described by plain values, so whatever shapes a response decides nothing about it.</remarks>
public sealed record SnapshotPushResult(
    bool Created, SnapshotPushed? Pushed, SnapshotPushError? Error, ConfigurationDocumentRefusal? Refusal, string? Message,
    IReadOnlyList<ConfigurationSecret> Secrets)
{
    public static SnapshotPushResult Stored(bool created, Guid machineId, int version, ConfigurationDocument document, Guid id) =>
        new(created, new SnapshotPushed(machineId, document.Harness, version, document.Hash.Value, document.EntryCount, id), null, null, null, []);

    public static SnapshotPushResult MissingMachine(string message) => new(false, null, SnapshotPushError.MissingMachine, null, message, []);

    public static SnapshotPushResult UnknownMachine(string message) => new(false, null, SnapshotPushError.UnknownMachine, null, message, []);

    public static SnapshotPushResult Refused(ConfigurationDocumentRefusal refusal, string message, IReadOnlyList<ConfigurationSecret> secrets) =>
        new(false, null, SnapshotPushError.Document, refusal, message, secrets);
}

/// <summary>The version a push left current: new when <see cref="SnapshotPushResult.Created"/>, otherwise the one it matched.</summary>
public sealed record SnapshotPushed(Guid MachineId, string Harness, int Version, string DocumentHash, int Entries, Guid Id);

/// <summary>A snapshot read or delete: the value, or the message saying the caller has no such snapshot or version.</summary>
public sealed record SnapshotLookup<T>(T? Value, string? Missing)
{
    public static SnapshotLookup<T> Found(T value) => new(value, null);

    public static SnapshotLookup<T> NotFound(string message) => new(default, message);
}

/// <summary>One snapshot in the caller's list, described by its current version.</summary>
/// <remarks>
/// <c>MachineName</c> and <c>OperatingSystem</c> are the machine's now; <c>Provenance</c> is where the current version came
/// from when it was pushed (ADR 0012).
/// </remarks>
public sealed record SnapshotSummary(
    Guid MachineId, string MachineName, string OperatingSystem, string Harness, int Version, string DocumentHash, int Entries, long Size, DateTimeOffset PushedAt,
    Guid Id, Provenance? Provenance = null);

/// <summary>One stored version of a snapshot: its machine, its document and its files' bytes by entry key.</summary>
/// <remarks><c>Provenance</c> is where this version came from when it was pushed (ADR 0012); the machine's name and system are its now.</remarks>
public sealed record StoredSnapshotVersion(
    Guid MachineId, string MachineName, string OperatingSystem, int Version, DateTimeOffset PushedAt, ConfigurationDocument Document,
    IReadOnlyDictionary<string, byte[]> Files, Guid SnapshotId, Provenance? Provenance = null);

/// <summary>One version of a snapshot with its document; file entries carry their bytes as base64 <c>content</c>.</summary>
/// <remarks><c>Provenance</c> is where this version came from when it was pushed (ADR 0012); <c>MachineName</c> and <c>OperatingSystem</c> are the machine's now.</remarks>
public sealed record SnapshotContent(
    Guid MachineId, string MachineName, string OperatingSystem, string Harness, int Version, string DocumentHash, DateTimeOffset PushedAt, bool Redacted,
    JsonObject Document, Guid Id, Provenance? Provenance = null);
