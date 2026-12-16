namespace Protostar.Registry.Api.Common;

/// <summary>The history of one versioned item by name, newest first: one entry per version, with the renames and the delete that happened at each.</summary>
/// <remarks>
/// <para>
/// Shared by every module whose items are versioned and renamed or deleted by name (skills and agents), so the rules for
/// reading a history out of versions and tombstones live in one place, beside <see cref="VersionLine"/> and
/// <see cref="Tombstones"/>. A module loads its rows and asks this for the entries.
/// </para>
/// <para>
/// Every entry is a version, so a history has as many entries as the item has versions (registry#215). A rename keeps every
/// version, so it is not a version of its own: it is an event on the version it happened at, read from the tombstones of the
/// names the item had (<see cref="ITombstone.RenamedTo"/> follows the item through every later rename, so all of its old
/// names name it). A rename that set the item's own <c>name:</c> line (registry#181) stored the next version to do it, and that
/// version is the rename: its change is <see cref="VersionChange.Renamed"/>. A delete removes the versions and their content,
/// so a deleted item's history is what its tombstones kept: each version's number and content hash, with no push time, machine
/// or content, the renames read from the tombstones of its old names (which keep its id), and the delete as an event on the
/// last. An old name of an item renamed and then deleted reads as that item's history, under the name it was deleted under
/// (registry#226). What tombstones do not keep is not listed: a name taken again by another item forgets its tombstone, and with
/// it that step of the rename chain.
/// </para>
/// </remarks>
public static class VersionHistory
{
    /// <summary>The history of a live item named <paramref name="name"/>, newest first.</summary>
    /// <param name="name">The item's name now.</param>
    /// <param name="versions">Every version it has.</param>
    /// <param name="renamedFrom">The tombstones of the names it was renamed from: those whose <see cref="ITombstone.RenamedTo"/> is <paramref name="name"/>.</param>
    /// <remarks>
    /// <para>
    /// The lowest-numbered version is <see cref="VersionChange.Created"/> and the rest <see cref="VersionChange.Edited"/>, unless
    /// a rename stored it. The renames are ordered by when they happened; each one is from its tombstone's name to the next old
    /// name, or to <paramref name="name"/> for the latest.
    /// </para>
    /// <para>
    /// The version a rename stored is the one its tombstone says (<see cref="RemovedName.StoredVersion"/>). A tombstone from before
    /// that was kept recorded only the version current when the transaction read it, before the rename stored its own, so there the
    /// version a rename stored is the next one, pushed no later than the rename: any other push of the next version came after the
    /// rename, since the rename read its version as current. That version becomes the rename. A rename that stored none (its file
    /// already said the new name, or a client that did not ask) is an event on the version it recorded.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<VersionHistoryEntry> OfLive(string name, IEnumerable<PushedVersion> versions, IEnumerable<RemovedName> renamedFrom)
    {
        var pushed = versions.OrderBy(v => v.Number).ToList();
        var entries = pushed.Select((v, i) => new VersionHistoryEntry(
            i == 0 ? VersionChange.Created : VersionChange.Edited, v.Number, v.CreatedAt, v.ContentHash, v.MachineId, null, null, ContentKept: true,
            Provenance.OrMachine(v.Provenance, v.MachineId))).ToList();
        ApplyRenames(entries, renamedFrom, name);
        return entries.OrderByDescending(e => e.Version).ToList();
    }

    /// <summary>The history of an item that was deleted under <paramref name="deleted"/>'s name, newest first.</summary>
    /// <param name="deleted">The tombstone the delete left.</param>
    /// <param name="versions">The versions that tombstone kept, as number and content hash; empty for a delete from before they were kept.</param>
    /// <param name="renamedFrom">
    /// The tombstones of the names the item was renamed from before it was deleted: those that keep its id and were removed before
    /// <paramref name="deleted"/>. The delete cleared their <see cref="ITombstone.RenamedTo"/>, so the id is what still ties them to it.
    /// </param>
    /// <remarks>
    /// The versions, newest first, with no time, machine or content. A rename is read as for <see cref="OfLive"/>, except that with
    /// no push times left only the version its tombstone says it stored can be the rename's: a rename from before that was kept is
    /// an event on the version it recorded (registry#224). The delete is an event on the last version it recorded. A delete from
    /// before the versions were kept leaves no entries: the history's <see cref="ItemHistory.DeletedAt"/> still says when.
    /// </remarks>
    public static IReadOnlyList<VersionHistoryEntry> OfDeleted(
        RemovedName deleted, IEnumerable<(int Number, string ContentHash)> versions, IEnumerable<RemovedName> renamedFrom)
    {
        var entries = versions.OrderBy(v => v.Number)
            .Select((v, i) => new VersionHistoryEntry(
                i == 0 ? VersionChange.Created : VersionChange.Edited, v.Number, null, v.ContentHash, null, null, null, ContentKept: false))
            .ToList();
        ApplyRenames(entries, renamedFrom, deleted.Name);
        var at = AtOrBefore(entries, deleted.LastVersion);
        if (at >= 0)
            entries[at] = entries[at].WithEvent(new VersionEvent(VersionChange.Deleted, deleted.RemovedAt, null, null));
        return entries.OrderByDescending(e => e.Version).ToList();
    }

    // Marks each rename on the version it stored, or adds it as an event on the version current then. Each is from its tombstone's
    // name to the next old name, or to `name` for the latest. Entries are ordered by number.
    private static void ApplyRenames(List<VersionHistoryEntry> entries, IEnumerable<RemovedName> renamedFrom, string name)
    {
        var renames = renamedFrom.OrderBy(r => r.RemovedAt).ToList();
        for (var i = 0; i < renames.Count; i++)
        {
            var rename = renames[i];
            var to = i + 1 < renames.Count ? renames[i + 1].Name : name;
            var stored = rename.StoredVersion is { } number
                ? entries.FindIndex(e => e.Version == number && e.Change == VersionChange.Edited)
                : entries.FindIndex(e => e.Version == rename.LastVersion + 1 && e.Change == VersionChange.Edited && e.At <= rename.RemovedAt);
            if (stored >= 0)
            {
                entries[stored] = entries[stored] with { Change = VersionChange.Renamed, From = rename.Name, To = to };
                continue;
            }

            var at = AtOrBefore(entries, rename.LastVersion);
            if (at >= 0)
                entries[at] = entries[at].WithEvent(new VersionEvent(VersionChange.Renamed, rename.RemovedAt, rename.Name, to));
        }
    }

    // The entry for version `number`, or the newest before it when that one is not listed; -1 when none is. Entries are ordered
    // by number.
    private static int AtOrBefore(List<VersionHistoryEntry> entries, int number)
    {
        var index = entries.FindLastIndex(e => e.Version <= number);
        return index >= 0 ? index : entries.Count > 0 ? 0 : -1;
    }
}

/// <summary>One stored version of an item, as <see cref="VersionHistory"/> reads it.</summary>
/// <param name="Number">The version number.</param>
/// <param name="CreatedAt">When it was pushed.</param>
/// <param name="ContentHash">Its content hash, uppercase hex.</param>
/// <param name="MachineId">The machine that pushed it; <c>null</c> when the client did not say.</param>
/// <param name="Provenance">Where it came from (ADR 0012); <c>null</c> for a version stored before that.</param>
public sealed record PushedVersion(int Number, DateTimeOffset CreatedAt, string ContentHash, Guid? MachineId, Provenance? Provenance = null);

/// <summary>A name an item no longer has, as <see cref="VersionHistory"/> reads its tombstone.</summary>
/// <param name="Name">The removed name.</param>
/// <param name="LastVersion">The item's current version when the name was removed.</param>
/// <param name="RemovedAt">When it was removed.</param>
/// <param name="StoredVersion">
/// For a rename, the version it stored to set the item's own <c>name:</c> line; <c>null</c> when it stored none, for a delete, and
/// for a rename from before the registry kept this (registry#224).
/// </param>
public sealed record RemovedName(string Name, int LastVersion, DateTimeOffset RemovedAt, int? StoredVersion = null);

/// <summary>What one version of a history did, or what an event on it did.</summary>
public enum VersionChange
{
    /// <summary>The item's first version.</summary>
    Created,

    /// <summary>A later version.</summary>
    Edited,

    /// <summary>
    /// The item took a new name, keeping its versions. As a version's change, the version the rename stored to set the item's
    /// own <c>name:</c> line (registry#181), which changed nothing else; as an event, a rename that stored no version.
    /// </summary>
    Renamed,

    /// <summary>The item was deleted with its versions; only ever an event, on the last version.</summary>
    Deleted,
}

/// <summary>A rename or delete that happened at one version, as <see cref="VersionHistoryEntry.Events"/> carries it.</summary>
/// <param name="Change"><see cref="VersionChange.Renamed"/> or <see cref="VersionChange.Deleted"/>.</param>
/// <param name="At">When it happened.</param>
/// <param name="From">A rename's old name.</param>
/// <param name="To">A rename's new name.</param>
public sealed record VersionEvent(VersionChange Change, DateTimeOffset At, string? From, string? To);

/// <summary>One version in a <see cref="VersionHistory"/>.</summary>
/// <param name="Change">What the version did: <see cref="VersionChange.Created"/>, <see cref="VersionChange.Edited"/>, or <see cref="VersionChange.Renamed"/> for the version a rename stored.</param>
/// <param name="Version">The version's number.</param>
/// <param name="At">When it was pushed; <c>null</c> for a version of a deleted item, whose push time was not kept.</param>
/// <param name="ContentHash">Its content hash.</param>
/// <param name="MachineId">The machine that pushed it; <c>null</c> when unknown.</param>
/// <param name="From">For a version a rename stored, the old name.</param>
/// <param name="To">For a version a rename stored, the new name.</param>
/// <param name="ContentKept">True when the version's content can still be downloaded by its number: false for a deleted item.</param>
/// <param name="Provenance">Where it came from (ADR 0012), its machine id filled in for a version stored before; <c>null</c> when nothing is known.</param>
/// <param name="Events">The renames that stored no version and the delete that happened while this was the current version, oldest first; <c>null</c> for none.</param>
public sealed record VersionHistoryEntry(
    VersionChange Change, int Version, DateTimeOffset? At, string? ContentHash, Guid? MachineId, string? From, string? To, bool ContentKept,
    Provenance? Provenance = null, IReadOnlyList<VersionEvent>? Events = null)
{
    /// <summary>This entry with <paramref name="happened"/> added to its events.</summary>
    public VersionHistoryEntry WithEvent(VersionEvent happened) => this with { Events = [.. Events ?? [], happened] };
}
