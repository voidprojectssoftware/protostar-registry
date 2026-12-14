using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Common;

/// <summary>A skill's or agent's history as its query service reads it: the entries, and the names of the machines that pushed them.</summary>
/// <param name="Id">
/// The item's id (ADR 0009). For a deleted item, the id it had, as its tombstone kept it; <c>null</c> for one deleted before
/// tombstones kept it.
/// </param>
/// <param name="Name">The name asked for: the item's name now, or the name it was deleted under.</param>
/// <param name="ProjectId">Its project; <c>null</c> for a global skill or personal agent.</param>
/// <param name="Deleted">True when no item has the name and it was deleted under it, so the entries are what its tombstone kept.</param>
/// <param name="Entries">The history, newest first (<see cref="VersionHistory"/>).</param>
/// <param name="MachineNames">The caller's registered machines among the entries' machines, by id; a machine not registered has no name.</param>
public sealed record ItemHistory(
    Guid? Id, string Name, Guid? ProjectId, bool Deleted, IReadOnlyList<VersionHistoryEntry> Entries, IReadOnlyDictionary<Guid, string> MachineNames)
{
    /// <summary>The names of <paramref name="ownerId"/>'s registered machines that pushed a version in <paramref name="entries"/>, by id.</summary>
    /// <remarks>A version's machine is what the client said, never checked against the registered machines, so an id may have no name.</remarks>
    public static async Task<IReadOnlyDictionary<Guid, string>> MachineNamesAsync(
        RegistryDbContext db, Guid ownerId, IReadOnlyList<VersionHistoryEntry> entries, CancellationToken cancellationToken)
    {
        var ids = entries.Where(e => e.MachineId is not null).Select(e => e.MachineId!.Value).Distinct().ToList();
        return ids.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Machines.AsNoTracking().Where(m => m.OwnerId == ownerId && ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, m => m.Name, cancellationToken);
    }
}

/// <summary>The JSON shape returned by <c>GET /v1/skills/{name}/versions</c> and <c>GET /v1/agents/{name}/versions</c>.</summary>
/// <remarks>
/// <para><c>Versions</c> is newest first; see <see cref="VersionHistoryItem"/> for what each entry carries.</para>
/// <para>
/// <c>Id</c> is the skill's or agent's id (ADR 0009). A deleted one keeps the id it had, so a client that recorded it can match
/// the history to it; it is <c>null</c> only for an item deleted before the registry kept that.
/// </para>
/// </remarks>
public sealed record VersionHistoryResponse(Guid? Id, string Name, Guid? ProjectId, bool Deleted, IReadOnlyList<VersionHistoryItem> Versions)
{
    /// <summary>Shapes <paramref name="history"/> for the wire.</summary>
    public static VersionHistoryResponse From(ItemHistory history) => new(
        history.Id,
        history.Name,
        history.ProjectId,
        history.Deleted,
        history.Entries.Select(e => new VersionHistoryItem(
            e.Change.ToString().ToLowerInvariant(),
            e.Version,
            e.At,
            e.ContentHash,
            e.MachineId is { } id ? new VersionMachineItem(id, history.MachineNames.GetValueOrDefault(id)) : null,
            e.From,
            e.To,
            e.ContentKept,
            e.Provenance)).ToArray());
}

/// <summary>One entry of <see cref="VersionHistoryResponse.Versions"/>.</summary>
/// <param name="Change"><c>created</c>, <c>edited</c>, <c>renamed</c> or <c>deleted</c>.</param>
/// <param name="Version">A version's number; for <c>renamed</c> and <c>deleted</c>, the version that was current then.</param>
/// <param name="At">When it happened; <c>null</c> for a version of a deleted item.</param>
/// <param name="ContentHash">A version's content hash, as the list reports it; <c>null</c> for <c>renamed</c> and <c>deleted</c>.</param>
/// <param name="Machine">The machine that pushed a version; <c>null</c> when the client did not say.</param>
/// <param name="From">For <c>renamed</c>, the old name.</param>
/// <param name="To">For <c>renamed</c>, the new name.</param>
/// <param name="ContentAvailable">True when the version can be downloaded by its number; false for a deleted item.</param>
/// <param name="Provenance">
/// Where a version came from, as recorded when it was pushed (ADR 0012): the machine's name and operating system then, the
/// CLI and harness versions, the source folder. For a version stored before the registry kept this, only its machine id is
/// known; <c>null</c> when nothing is, and for <c>renamed</c> and <c>deleted</c>.
/// </param>
public sealed record VersionHistoryItem(
    string Change, int Version, DateTimeOffset? At, string? ContentHash, VersionMachineItem? Machine, string? From, string? To, bool ContentAvailable,
    Provenance? Provenance);

/// <summary>A pushing machine in <see cref="VersionHistoryItem"/>: its id, and its name when it is one of the caller's registered machines.</summary>
public sealed record VersionMachineItem(Guid Id, string? Name);
