namespace Protostar.Registry.Api.Memory;

/// <summary>How a memory file's current version relates to the version a copy last synced, its base.</summary>
public enum MemoryBaseRelationKind
{
    /// <summary>The current version is the base.</summary>
    Unchanged,

    /// <summary>The current version was edited from the base, directly or through later versions: taking it loses nothing of the copy's base.</summary>
    BuildsOn,

    /// <summary>The base was edited from the current version: the current version is older than what the copy synced. Never taken.</summary>
    Older,

    /// <summary>The current version was made without the base, in parallel, or the copy has no base in this file.</summary>
    Parallel,
}

/// <summary>Decides how a memory file's current version relates to a copy's base, from each version's own base (registry#133).</summary>
/// <remarks>
/// <para>
/// Each version records the version it was edited from (<see cref="MemoryFileVersion.BaseNumber"/>), so a file's versions form a
/// tree. The number alone would take a parallel edit for a newer one: a machine that never saw version 1 still sends version 2.
/// So the base is followed back from the current version and from the copy's base. Then the current version builds on the base
/// when the base is among its ancestors, is older when it is among the base's ancestors, and is parallel otherwise.
/// </para>
/// <para>
/// It was the CLI's rule (<c>MemorySyncService.Pull.cs</c>, <c>Since</c>), moved here so every client decides it the same way. A
/// copy with no base, or a base recorded for another file (one merged into this one since, whose numbers were renumbered) is
/// parallel: the caller says so with <c>sameFile</c>.
/// </para>
/// </remarks>
public static class MemoryBaseRelation
{
    /// <summary>The relation of version <paramref name="current"/> to <paramref name="baseVersion"/>.</summary>
    /// <param name="current">The file's current version.</param>
    /// <param name="bases">Every version of the file by number, with the version it was edited from (<c>null</c> for none).</param>
    /// <param name="baseVersion">The version the copy last synced; <c>null</c> or below 1 for none.</param>
    /// <param name="sameFile">False when the copy synced as another file than this one; its base then numbers nothing here.</param>
    public static MemoryBaseRelationKind Of(int current, IReadOnlyDictionary<int, int?> bases, int? baseVersion, bool sameFile = true)
    {
        if (!sameFile || baseVersion is not { } synced || synced < 1)
            return MemoryBaseRelationKind.Parallel;
        if (current == synced)
            return MemoryBaseRelationKind.Unchanged;
        if (Ancestors(current, bases).Contains(synced))
            return MemoryBaseRelationKind.BuildsOn;
        return Ancestors(synced, bases).Contains(current) ? MemoryBaseRelationKind.Older : MemoryBaseRelationKind.Parallel;
    }

    // Every version `version` was edited from, back to the first; a cycle (which no write makes) stops the walk.
    private static HashSet<int> Ancestors(int version, IReadOnlyDictionary<int, int?> bases)
    {
        var found = new HashSet<int>();
        while (bases.GetValueOrDefault(version) is { } parent && found.Add(parent))
            version = parent;
        return found;
    }
}
