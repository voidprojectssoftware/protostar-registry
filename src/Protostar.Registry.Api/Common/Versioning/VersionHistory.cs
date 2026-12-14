namespace Protostar.Registry.Api.Common;

/// <summary>The history of one versioned item by name, newest first: its pushed versions, the renames that brought it its name, and its delete.</summary>
/// <remarks>
/// <para>
/// Shared by every module whose items are versioned and renamed or deleted by name (skills and agents), so the rules for
/// reading a history out of versions and tombstones live in one place, beside <see cref="VersionLine"/> and
/// <see cref="Tombstones"/>. A module loads its rows and asks this for the entries.
/// </para>
/// <para>
/// A rename keeps every version, so it is not a version of its own: it is an entry between two, read from the tombstones of
/// the names the item had (<see cref="ITombstone.RenamedTo"/> follows the item through every later rename, so all of its old
/// names name it). A delete removes the versions and their content, so a deleted item's history is what its tombstone kept:
/// each version's number and content hash, with no push time, machine or content. What tombstones do not keep is not
/// listed: a name taken again by another item forgets its tombstone, and with it that step of the rename chain, and the
/// names a deleted item was renamed from no longer name it (<see cref="ITombstone.TargetDeleted"/>).
/// </para>
/// </remarks>
public static class VersionHistory
{
    /// <summary>The history of a live item named <paramref name="name"/>, newest first.</summary>
    /// <param name="name">The item's name now.</param>
    /// <param name="versions">Every version it has.</param>
    /// <param name="renamedFrom">The tombstones of the names it was renamed from: those whose <see cref="ITombstone.RenamedTo"/> is <paramref name="name"/>.</param>
    /// <remarks>
    /// The lowest-numbered version is <see cref="VersionChange.Created"/> and the rest <see cref="VersionChange.Edited"/>. The
    /// renames are ordered by when they happened; each one is from its tombstone's name to the next old name, or to
    /// <paramref name="name"/> for the latest. A rename at the same instant as a push is listed as newer, since a rename
    /// carries the version that was current when it happened.
    /// </remarks>
    public static IReadOnlyList<VersionHistoryEntry> OfLive(string name, IEnumerable<PushedVersion> versions, IEnumerable<RemovedName> renamedFrom)
    {
        var pushed = versions.OrderBy(v => v.Number).ToList();
        var entries = pushed.Select((v, i) => new VersionHistoryEntry(
            i == 0 ? VersionChange.Created : VersionChange.Edited, v.Number, v.CreatedAt, v.ContentHash, v.MachineId, null, null, ContentKept: true,
            Provenance.OrMachine(v.Provenance, v.MachineId))).ToList();

        var renames = renamedFrom.OrderBy(r => r.RemovedAt).ToList();
        for (var i = 0; i < renames.Count; i++)
        {
            var to = i + 1 < renames.Count ? renames[i + 1].Name : name;
            entries.Add(new VersionHistoryEntry(
                VersionChange.Renamed, renames[i].LastVersion, renames[i].RemovedAt, null, null, renames[i].Name, to, ContentKept: true));
        }

        return entries
            .OrderByDescending(e => e.At)
            .ThenByDescending(e => e.Change == VersionChange.Renamed)
            .ThenByDescending(e => e.Version)
            .ToList();
    }

    /// <summary>The history of an item that was deleted under <paramref name="deleted"/>'s name, newest first.</summary>
    /// <param name="deleted">The tombstone the delete left.</param>
    /// <param name="versions">The versions that tombstone kept, as number and content hash; empty for a delete from before they were kept.</param>
    /// <remarks>The delete comes first; its <see cref="VersionHistoryEntry.Version"/> is the last version. The versions follow, newest first, with no content.</remarks>
    public static IReadOnlyList<VersionHistoryEntry> OfDeleted(RemovedName deleted, IEnumerable<(int Number, string ContentHash)> versions)
    {
        var kept = versions.OrderBy(v => v.Number).ToList();
        var entries = new List<VersionHistoryEntry>
        {
            new(VersionChange.Deleted, deleted.LastVersion, deleted.RemovedAt, null, null, null, null, ContentKept: false),
        };
        entries.AddRange(kept
            .Select((v, i) => new VersionHistoryEntry(
                i == 0 ? VersionChange.Created : VersionChange.Edited, v.Number, null, v.ContentHash, null, null, null, ContentKept: false))
            .Reverse());
        return entries;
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
public sealed record RemovedName(string Name, int LastVersion, DateTimeOffset RemovedAt);

/// <summary>What one entry of a history did.</summary>
public enum VersionChange
{
    /// <summary>The item's first version.</summary>
    Created,

    /// <summary>A later version.</summary>
    Edited,

    /// <summary>The item took a new name, keeping its versions.</summary>
    Renamed,

    /// <summary>The item was deleted with its versions.</summary>
    Deleted,
}

/// <summary>One entry of a <see cref="VersionHistory"/>.</summary>
/// <param name="Change">What happened.</param>
/// <param name="Version">
/// For <see cref="VersionChange.Created"/> and <see cref="VersionChange.Edited"/>, the version's number; for
/// <see cref="VersionChange.Renamed"/> and <see cref="VersionChange.Deleted"/>, the version that was current then.
/// </param>
/// <param name="At">When it happened; <c>null</c> for a version of a deleted item, whose push time was not kept.</param>
/// <param name="ContentHash">A version's content hash; <c>null</c> for a rename or delete.</param>
/// <param name="MachineId">The machine that pushed a version; <c>null</c> when unknown, and for a rename or delete.</param>
/// <param name="From">A rename's old name.</param>
/// <param name="To">A rename's new name.</param>
/// <param name="ContentKept">True when the version's content can still be downloaded by its number: false for a deleted item.</param>
/// <param name="Provenance">Where a version came from (ADR 0012), its machine id filled in for a version stored before; <c>null</c> when nothing is known, and for a rename or delete.</param>
public sealed record VersionHistoryEntry(
    VersionChange Change, int Version, DateTimeOffset? At, string? ContentHash, Guid? MachineId, string? From, string? To, bool ContentKept,
    Provenance? Provenance = null);
