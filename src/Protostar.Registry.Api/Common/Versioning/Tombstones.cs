namespace Protostar.Registry.Api.Common;

/// <summary>What the registry remembers of a name that was deleted or renamed away, as the tombstone rules need it.</summary>
/// <remarks>
/// Each module keeps its own tombstone entity and table (<c>SkillTombstone</c>, <c>AgentTombstone</c>); this is the
/// part <see cref="Tombstones"/> reads and changes. A tombstone exists only while its name has no live item in its scope.
/// </remarks>
public interface ITombstone
{
    /// <summary>The name that was removed.</summary>
    string Name { get; }

    /// <summary>The removed item's current version when it was removed under this name.</summary>
    int LastVersion { get; }

    /// <summary>The item's name now, when it was renamed; <c>null</c> when it was deleted.</summary>
    string? RenamedTo { get; }

    /// <summary>The item this name was renamed to has been renamed again, to <paramref name="newName"/>.</summary>
    void FollowRename(string newName);

    /// <summary>The item this name was renamed to has been deleted, so the name now reads as deleted.</summary>
    void TargetDeleted();
}

/// <summary>The tombstone rules shared by every module that renames and deletes versioned items by name.</summary>
/// <remarks>
/// Extracted from Skills and Agents when named configurations became the third module to need them (ADR 0004). Without a
/// tombstone a push cannot tell "the registry never had this" from "someone deliberately removed it", so a machine that
/// still has an unedited copy would put the item back (registry#58).
/// </remarks>
public static class Tombstones
{
    /// <summary>True when a push of a removed name, based on <paramref name="baseVersion"/>, came from a copy of the removed item.</summary>
    /// <param name="lastVersion">The removed item's last version under that name (<see cref="ITombstone.LastVersion"/>).</param>
    /// <param name="baseVersion">The version the pushed copy last synced; 0 when it never synced one, <c>null</c> when the pusher does not say.</param>
    /// <remarks>
    /// A push with base 0 (a copy that never synced a version) or no base (a client from before base versions) is not
    /// refused: it creates a new item of that name, numbered after the removed one (<see cref="FirstNumberAfter"/>).
    /// </remarks>
    public static bool Refuses(int lastVersion, int? baseVersion) => baseVersion is { } based && based >= 1 && based <= lastVersion;

    /// <summary>The number the first version of a new item takes, given the tombstone of the removed item whose name it reuses.</summary>
    /// <param name="replacedLastVersion">That tombstone's <see cref="ITombstone.LastVersion"/>; <c>null</c> when the name was never removed.</param>
    /// <remarks>
    /// Numbering after the removed item means a copy of it can never pass for a copy of the new one: its base is never the
    /// new item's current version, so such a push is refused as stale (<see cref="VersionLine.Decide"/>).
    /// </remarks>
    public static int FirstNumberAfter(int? replacedLastVersion) => (replacedLastVersion ?? 0) + 1;

    /// <summary>Applies a rename from <paramref name="oldName"/> to <paramref name="newName"/> to the tombstones in its scope.</summary>
    /// <param name="inScope">Every tombstone of the item's creator and scope.</param>
    /// <param name="oldName">The name the item had.</param>
    /// <param name="newName">The name it takes.</param>
    /// <returns>The tombstones to drop: the new name is live again, so it is no longer a removed name.</returns>
    /// <remarks>
    /// Names that were renamed to <paramref name="oldName"/> follow it to <paramref name="newName"/>, so a rename chain
    /// always names the live item. The caller adds the tombstone for <paramref name="oldName"/> itself.
    /// </remarks>
    public static IReadOnlyList<T> Renamed<T>(IReadOnlyCollection<T> inScope, string oldName, string newName) where T : ITombstone
    {
        foreach (var renamedHere in inScope.Where(t => t.RenamedTo == oldName && t.Name != newName))
            renamedHere.FollowRename(newName);
        return inScope.Where(t => t.Name == newName).ToList();
    }

    /// <summary>Applies the delete of the item named <paramref name="name"/> to the tombstones in its scope.</summary>
    /// <param name="inScope">Every tombstone of the item's creator and scope.</param>
    /// <param name="name">The deleted item's name.</param>
    /// <remarks>Names that were renamed to it now read as deleted. The caller adds the tombstone for <paramref name="name"/> itself.</remarks>
    public static void Deleted<T>(IEnumerable<T> inScope, string name) where T : ITombstone
    {
        foreach (var renamedHere in inScope.Where(t => t.RenamedTo == name))
            renamedHere.TargetDeleted();
    }
}
