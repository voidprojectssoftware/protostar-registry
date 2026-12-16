using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Common;

/// <summary>A skill's or agent's history as its query service reads it: the entries, and the names of the machines that pushed them.</summary>
/// <param name="Id">
/// The item's id (ADR 0009). For a deleted item, the id it had, as its tombstone kept it; <c>null</c> for one deleted before
/// tombstones kept it.
/// </param>
/// <param name="Name">
/// The item's name now, or the name it was deleted under. Asked for by an old name of an item renamed and then deleted, it is the
/// name the item was deleted under, so the history says what the old name became (registry#226).
/// </param>
/// <param name="ProjectId">Its project; <c>null</c> for a global skill or personal agent.</param>
/// <param name="Deleted">True when no item has the name and it was deleted under it, so the entries are what its tombstone kept.</param>
/// <param name="Entries">The history, newest first (<see cref="VersionHistory"/>).</param>
/// <param name="MachineNames">The caller's registered machines among the entries' machines, by id; a machine not registered has no name.</param>
/// <param name="DeletedAt">When it was deleted, for a deleted item; <c>null</c> for a live one.</param>
public sealed record ItemHistory(
    Guid? Id, string Name, Guid? ProjectId, bool Deleted, IReadOnlyList<VersionHistoryEntry> Entries, IReadOnlyDictionary<Guid, string> MachineNames,
    DateTimeOffset? DeletedAt = null)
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
/// <para>
/// <c>Versions</c> is newest first, one entry per version (registry#215); see <see cref="VersionHistoryItem"/> for what each
/// carries. A rename or delete is an event on the version it happened at, in that version's <c>events</c>.
/// </para>
/// <para>
/// <c>Id</c> is the skill's or agent's id (ADR 0009). A deleted one keeps the id it had, so a client that recorded it can match
/// the history to it; it is <c>null</c> only for an item deleted before the registry kept that. <c>DeletedAt</c> is when a
/// deleted one was deleted, and <c>null</c> for a live one.
/// </para>
/// </remarks>
public sealed record VersionHistoryResponse(
    Guid? Id, string Name, Guid? ProjectId, bool Deleted, IReadOnlyList<VersionHistoryItem> Versions, DateTimeOffset? DeletedAt)
{
    /// <summary>Shapes <paramref name="history"/> for the wire.</summary>
    public static VersionHistoryResponse From(ItemHistory history) => new(
        history.Id,
        history.Name,
        history.ProjectId,
        history.Deleted,
        history.Entries.Select(e => new VersionHistoryItem(
            Wire(e.Change),
            e.Version,
            e.At,
            e.ContentHash,
            e.MachineId is { } id ? new VersionMachineItem(id, history.MachineNames.GetValueOrDefault(id)) : null,
            e.From,
            e.To,
            e.ContentKept,
            e.Provenance,
            (e.Events ?? []).Select(v => new VersionEventItem(Wire(v.Change), v.At, v.From, v.To)).ToArray())).ToArray(),
        history.DeletedAt);

    private static string Wire(VersionChange change) => change.ToString().ToLowerInvariant();
}

/// <summary>One version in <see cref="VersionHistoryResponse.Versions"/>.</summary>
/// <param name="Change">
/// What the version did: <c>created</c> (the first), <c>edited</c>, or <c>renamed</c> for the version a rename stored to set the
/// item's own <c>name:</c> line, which changed nothing else (<c>from</c> and <c>to</c> say the names). Before registry#215 a rename
/// and a delete were entries of their own, <c>renamed</c> and <c>deleted</c> with no <c>contentHash</c>; they are now in <c>events</c>.
/// </param>
/// <param name="Version">The version's number.</param>
/// <param name="At">When it was pushed; <c>null</c> for a version of a deleted item.</param>
/// <param name="ContentHash">Its content hash, as the list reports it.</param>
/// <param name="Machine">The machine that pushed it; <c>null</c> when the client did not say.</param>
/// <param name="From">For <c>renamed</c>, the old name.</param>
/// <param name="To">For <c>renamed</c>, the new name.</param>
/// <param name="ContentAvailable">True when the version can be downloaded by its number; false for a deleted item.</param>
/// <param name="Provenance">
/// Where it came from, as recorded when it was pushed (ADR 0012): the machine's name and operating system then, the CLI and
/// harness versions, the source folder. For a version stored before the registry kept this, only its machine id is known;
/// <c>null</c> when nothing is.
/// </param>
/// <param name="Events">
/// What happened while this was the current version, oldest first: a <c>renamed</c> that stored no version of its own (with
/// <c>from</c> and <c>to</c>) and, on a deleted item's last version, the <c>deleted</c>. Each has <c>at</c>. Empty for none.
/// </param>
public sealed record VersionHistoryItem(
    string Change, int Version, DateTimeOffset? At, string? ContentHash, VersionMachineItem? Machine, string? From, string? To, bool ContentAvailable,
    Provenance? Provenance, IReadOnlyList<VersionEventItem> Events);

/// <summary>A rename or delete in <see cref="VersionHistoryItem.Events"/>.</summary>
/// <param name="Change"><c>renamed</c> or <c>deleted</c>.</param>
/// <param name="At">When it happened.</param>
/// <param name="From">For <c>renamed</c>, the old name.</param>
/// <param name="To">For <c>renamed</c>, the new name.</param>
public sealed record VersionEventItem(string Change, DateTimeOffset At, string? From, string? To);

/// <summary>A pushing machine in <see cref="VersionHistoryItem"/>: its id, and its name when it is one of the caller's registered machines.</summary>
public sealed record VersionMachineItem(Guid Id, string? Name);
