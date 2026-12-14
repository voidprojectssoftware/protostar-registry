using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Configurations;

/// <summary>Application service for machine snapshots: push one, list the caller's, read one version, delete one.</summary>
/// <remarks>Every query is scoped to the caller as owner; another user's machine or snapshot answers as missing.</remarks>
public sealed class SnapshotService
{
    private readonly RegistryDbContext _db;

    public SnapshotService(RegistryDbContext db) => _db = db;

    /// <summary>Validates <paramref name="document"/> and records it as <paramref name="machineId"/>'s snapshot for its harness.</summary>
    /// <param name="ownerId">The caller.</param>
    /// <param name="machineId">One of the caller's registered machines.</param>
    /// <param name="harness">The harness the request names; <c>null</c> to take the document's. Must match it.</param>
    /// <param name="document">The document as sent.</param>
    /// <param name="cancellationToken">Cancels the push.</param>
    /// <remarks>
    /// Two pushes of one machine racing for the same version number, or for its first snapshot, are decided by the unique
    /// indexes. The loser tries once more over what the winner saved, which turns an identical document into unchanged.
    /// </remarks>
    public async Task<SnapshotPushResult> PushAsync(Guid ownerId, Guid machineId, string? harness, JsonNode? document, CancellationToken cancellationToken)
    {
        var parsed = ConfigurationDocument.Parse(document);
        if (parsed.Document is not { } parsedDocument)
            return SnapshotPushResult.Refused(parsed.Refusal!.Value, parsed.Problem!, parsed.Secrets);
        if (harness is not null && harness != parsedDocument.Harness)
            return SnapshotPushResult.Refused(ConfigurationDocumentRefusal.Invalid, $"The request names harness '{harness}' but the document is for '{parsedDocument.Harness}'.", []);

        var machine = await _db.Machines.FirstOrDefaultAsync(m => m.OwnerId == ownerId && m.Id == machineId, cancellationToken);
        if (machine is null)
            return SnapshotPushResult.UnknownMachine($"Machine {machineId} is not registered. Register it with PUT /v1/machines/{{machineId}} first.");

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

            var outcome = snapshot.Push(ownerId, parsedDocument, parsed.Files, now);
            if (!outcome.Created)
                return SnapshotPushResult.Stored(false, outcome.Version, parsedDocument);

            _db.Add(snapshot.Versions.Single());
            machine.Seen(now);
            try
            {
                await _db.SaveChangesRacingAsync(cancellationToken);
                return SnapshotPushResult.Stored(true, outcome.Version, parsedDocument);
            }
            catch (DbUpdateException ex) when (attempt == 1 && ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                _db.ChangeTracker.Clear();
                machine = await _db.Machines.FirstAsync(m => m.OwnerId == ownerId && m.Id == machineId, cancellationToken);
            }
        }
    }

    /// <summary>The caller's snapshots, each with its machine and current version, ordered by machine name.</summary>
    public async Task<IReadOnlyList<SnapshotSummary>> ListAsync(Guid ownerId, CancellationToken cancellationToken)
    {
        var rows = await _db.MachineSnapshots.AsNoTracking()
            .Where(s => s.OwnerId == ownerId && s.CurrentVersionNumber > 0)
            .Join(_db.Machines, s => new { s.OwnerId, Id = s.MachineId }, m => new { m.OwnerId, m.Id }, (s, m) => new { Snapshot = s, Machine = m })
            .Select(r => new
            {
                r.Snapshot.MachineId,
                MachineName = r.Machine.Name,
                r.Machine.OperatingSystem,
                r.Snapshot.Harness,
                Version = _db.MachineSnapshotVersions
                    .Where(v => v.SnapshotId == r.Snapshot.Id && v.VersionNumber == r.Snapshot.CurrentVersionNumber)
                    .Select(v => new { v.VersionNumber, v.DocumentHash, v.EntryCount, v.Size, v.PushedAt })
                    .First(),
            })
            .ToListAsync(cancellationToken);

        return rows
            .Select(r => new SnapshotSummary(
                r.MachineId, r.MachineName, r.OperatingSystem, r.Harness, r.Version.VersionNumber, r.Version.DocumentHash.Value, r.Version.EntryCount,
                r.Version.Size, r.Version.PushedAt))
            .OrderBy(s => s.MachineName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Harness, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>One version of the caller's snapshot of <paramref name="machineId"/>, with its files; <c>null</c> when there is none.</summary>
    /// <param name="ownerId">The caller.</param>
    /// <param name="machineId">The machine.</param>
    /// <param name="harness">The harness.</param>
    /// <param name="version">The version number; <c>null</c> for the current version.</param>
    /// <param name="redacted">Pass every value and file through the secret patterns, as <see cref="ConfigurationDocument.ToJson"/> describes.</param>
    /// <param name="cancellationToken">Cancels the query.</param>
    public async Task<SnapshotContent?> GetContentAsync(
        Guid ownerId, Guid machineId, string harness, int? version, bool redacted, CancellationToken cancellationToken)
    {
        var snapshot = await _db.MachineSnapshots.AsNoTracking()
            .Where(s => s.OwnerId == ownerId && s.MachineId == machineId && s.Harness == harness && s.CurrentVersionNumber > 0)
            .Join(_db.Machines, s => new { s.OwnerId, Id = s.MachineId }, m => new { m.OwnerId, m.Id }, (s, m) => new { s.Id, s.CurrentVersionNumber, m.Name, m.OperatingSystem })
            .FirstOrDefaultAsync(cancellationToken);
        if (snapshot is null)
            return null;

        var number = version ?? snapshot.CurrentVersionNumber;
        var found = await _db.MachineSnapshotVersions.AsNoTracking()
            .Include(v => v.Files)
            .FirstOrDefaultAsync(v => v.SnapshotId == snapshot.Id && v.VersionNumber == number, cancellationToken);
        if (found is null)
            return null;

        var files = found.Files.ToDictionary(f => f.Key, f => f.Content, StringComparer.Ordinal);
        return new SnapshotContent(
            machineId, snapshot.Name, snapshot.OperatingSystem, harness, found.VersionNumber, found.DocumentHash.Value, found.PushedAt, redacted,
            found.ToDocument().ToJson(files, redacted));
    }

    /// <summary>Deletes the caller's snapshot of <paramref name="machineId"/> with every version; <c>false</c> when there is none.</summary>
    /// <remarks>The machine stays registered. The versions and their files cascade from the snapshot row.</remarks>
    public async Task<bool> DeleteAsync(Guid ownerId, Guid machineId, string harness, CancellationToken cancellationToken) =>
        await _db.MachineSnapshots
            .Where(s => s.OwnerId == ownerId && s.MachineId == machineId && s.Harness == harness)
            .ExecuteDeleteAsync(cancellationToken) > 0;
}

/// <summary>Why a snapshot push stored nothing.</summary>
public enum SnapshotPushError
{
    /// <summary>The machine is not one of the caller's registered machines.</summary>
    UnknownMachine,

    /// <summary>The document was refused; see <see cref="SnapshotPushResult.Refusal"/>.</summary>
    Document,
}

/// <summary>The outcome of a snapshot push.</summary>
public sealed record SnapshotPushResult(
    bool Created, int? Version, ConfigurationDocument? Document, SnapshotPushError? Error, ConfigurationDocumentRefusal? Refusal, string? Message,
    IReadOnlyList<ConfigurationSecret> Secrets)
{
    public static SnapshotPushResult Stored(bool created, int version, ConfigurationDocument document) => new(created, version, document, null, null, null, []);

    public static SnapshotPushResult UnknownMachine(string message) => new(false, null, null, SnapshotPushError.UnknownMachine, null, message, []);

    public static SnapshotPushResult Refused(ConfigurationDocumentRefusal refusal, string message, IReadOnlyList<ConfigurationSecret> secrets) =>
        new(false, null, null, SnapshotPushError.Document, refusal, message, secrets);
}

/// <summary>One snapshot in the caller's list, described by its current version.</summary>
public sealed record SnapshotSummary(
    Guid MachineId, string MachineName, string OperatingSystem, string Harness, int Version, string DocumentHash, int Entries, long Size, DateTimeOffset PushedAt);

/// <summary>One version of a snapshot with its document; file entries carry their bytes as base64 <c>content</c>.</summary>
public sealed record SnapshotContent(
    Guid MachineId, string MachineName, string OperatingSystem, string Harness, int Version, string DocumentHash, DateTimeOffset PushedAt, bool Redacted,
    JsonObject Document);
