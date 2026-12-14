namespace Protostar.Registry.Api.Common;

/// <summary>What the registry holds of one version line, as the sync state rule reads it: a live skill or agent in one scope.</summary>
/// <param name="Id">The item's id (ADR 0009).</param>
/// <param name="ProjectId">The item's project; <c>null</c> for a global skill or personal agent.</param>
/// <param name="ProjectName">That project's display name; <c>null</c> for a global or personal item.</param>
/// <param name="Name">The item's exact name.</param>
/// <param name="FirstVersion">Its first version: 1, or above it when it reused a removed item's name.</param>
/// <param name="CurrentVersion">Its current (highest) version.</param>
/// <param name="CurrentHash">The current version's content hash, uppercase hex.</param>
/// <param name="Versions">Every version's content hashes, by number.</param>
public sealed record SyncLine(
    Guid Id, Guid? ProjectId, string? ProjectName, string Name, int FirstVersion, int CurrentVersion, string CurrentHash,
    IReadOnlyDictionary<int, SyncVersion> Versions)
{
    /// <summary>True when a copy hashing to <paramref name="hash"/> is version <paramref name="version"/> of this line, unedited.</summary>
    /// <remarks>
    /// Unedited means the version's bytes, or the version with its manifest's <c>name</c> set to the item's current name
    /// (<see cref="SyncVersion.NamedHash"/>): what a client writes when it installs a renamed item, since the stored files
    /// keep the name they were pushed with.
    /// </remarks>
    public bool Holds(int version, string hash) =>
        Versions.TryGetValue(version, out var stored) &&
        (SyncHash.Same(stored.Hash, hash) || (stored.NamedHash is { } named && SyncHash.Same(named, hash)));
}

/// <summary>One stored version's content hashes, as the sync state rule compares them.</summary>
/// <param name="Hash">The version's content hash, uppercase hex.</param>
/// <param name="NamedHash">
/// The content hash of the version with its manifest's <c>name</c> set to the item's current name; <c>null</c> when that
/// is the same content (the name already matches, or there is no <c>name</c> line to set), or it was not worked out.
/// </param>
public sealed record SyncVersion(string Hash, string? NamedHash = null);

/// <summary>What the registry remembers of a removed name in the copy's scope (<see cref="ITombstone"/>), as the sync state rule reads it.</summary>
/// <param name="LastVersion">The removed item's last version under that name.</param>
/// <param name="RenamedTo">Its name now, when it was renamed; <c>null</c> when it was deleted.</param>
/// <param name="VersionHashes">Each version's content hash under that name, by number; empty for a delete from before they were kept.</param>
public sealed record SyncRemoval(int LastVersion, string? RenamedTo, IReadOnlyDictionary<int, string> VersionHashes);

/// <summary>A local copy of a skill or agent, as a client describes it to ask its sync state.</summary>
/// <param name="ProjectId">The scope the copy last synced in (or belongs to): a project, or <c>null</c> for global or personal.</param>
/// <param name="Name">The name the copy last synced as (or carries).</param>
/// <param name="BaseVersion">The version it last synced; 0 or <c>null</c> when it never synced one.</param>
/// <param name="Hash">The copy's content hash as the registry computes it, any case.</param>
/// <param name="FolderProjectId">
/// The project the copy's folder belongs to now, when that may differ from <paramref name="ProjectId"/> (a link or unlink
/// since it synced); <c>null</c> when not asked.
/// </param>
public sealed record SyncCopy(Guid? ProjectId, string Name, int? BaseVersion, string Hash, Guid? FolderProjectId = null);

/// <summary>What the registry knows that bears on one copy, gathered by the caller's module.</summary>
/// <param name="Live">The caller's item of the copy's exact name in the copy's scope; <c>null</c> when there is none.</param>
/// <param name="Removal">The tombstone of that name in that scope; <c>null</c> when there is none.</param>
/// <param name="Elsewhere">The caller's items of the copy's exact name in every other project (a link may have moved it).</param>
/// <param name="FolderHasOwn">True when the folder's project (<see cref="SyncCopy.FolderProjectId"/>) has an item of that name, compared ignoring case.</param>
public sealed record SyncFacts(SyncLine? Live, SyncRemoval? Removal, IReadOnlyList<SyncLine> Elsewhere, bool FolderHasOwn);

/// <summary>The relation of a local copy to the registry.</summary>
public enum SyncStateKind
{
    /// <summary>The copy is the item's current version.</summary>
    UpToDate,

    /// <summary>The copy is an earlier version, unedited since it synced; the registry has a newer one.</summary>
    UpdateAvailable,

    /// <summary>The copy changed since the version it synced, which is still current (or it never synced, so it cannot be ruled out).</summary>
    Edited,

    /// <summary>The copy changed since the version it synced, and the registry moved past that version: changed in both places.</summary>
    Stale,

    /// <summary>The item the copy synced from was deleted, or renamed (<see cref="SyncAnswer.RenamedTo"/>), since.</summary>
    Removed,

    /// <summary>The item the copy synced from was removed, and a new, unrelated item has taken its name since.</summary>
    Replaced,

    /// <summary>A link or unlink moved the item the copy synced from to another project (the answer's <see cref="SyncAnswer.Line"/>).</summary>
    MovedToProject,

    /// <summary>The copy never synced, but its content is a version of an item removed from its scope (<see cref="SyncAnswer.CopyOfVersion"/>).</summary>
    CopyOfRemoved,

    /// <summary>The registry has nothing of that name in the copy's scope, and no memory of removing one.</summary>
    NotInRegistry,
}

/// <summary>What becomes of a project copy that a link or unlink left in a folder whose project is now another.</summary>
public enum LeftBehindFate
{
    /// <summary>Unedited and still in the project it synced from, which the folder's project does not shadow: it stays that project's.</summary>
    StillLinked,

    /// <summary>Changed since it synced, so it is the folder's project's now, never synced there.</summary>
    ChangedHere,

    /// <summary>The folder's project has its own item of that name (ignoring case), so the copy counts as that one's.</summary>
    FolderHasOwn,

    /// <summary>The project it synced from no longer has it, and the registry has no memory of removing it.</summary>
    GoneFromProject,

    /// <summary>Deleted, renamed or replaced since it synced.</summary>
    Removed,
}

/// <summary>The registry's answer for one copy.</summary>
/// <param name="State">The relation.</param>
/// <param name="Edited">
/// True when the copy differs from the version it synced, false when it is that version unedited; <c>null</c> when it
/// never synced one or the registry no longer has that version's hash.
/// </param>
/// <param name="Line">The item the answer is about: the live item in the copy's scope, or where it moved; <c>null</c> when there is none.</param>
/// <param name="LastVersion">For <see cref="SyncStateKind.Removed"/>, <see cref="SyncStateKind.CopyOfRemoved"/>: the removed item's last version.</param>
/// <param name="RenamedTo">For those two: the removed item's name now, when it was renamed.</param>
/// <param name="CopyOfVersion">For <see cref="SyncStateKind.CopyOfRemoved"/>: the removed version the copy's content is.</param>
/// <param name="LeftBehind">When a folder project was given and differs from the copy's: what becomes of the copy there.</param>
public sealed record SyncAnswer(
    SyncStateKind State, bool? Edited, SyncLine? Line = null, int? LastVersion = null, string? RenamedTo = null, int? CopyOfVersion = null,
    LeftBehindFate? LeftBehind = null);

/// <summary>Content hashes as the sync state rule compares them.</summary>
public static class SyncHash
{
    /// <summary>True when two hex hashes are the same, ignoring case.</summary>
    public static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>The one rule for how a local copy of a skill or agent stands against the registry (ADR 0007, registry#132).</summary>
/// <remarks>
/// <para>
/// Shared by skills and agents, which differed in the CLI (ADR 0007's inventory: <c>Classify</c>, <c>RemovalOf</c>,
/// <c>CopiesOf</c>, <c>StillInRegistry</c>, move following and linked-copy fate). A client sends what its ledger knows of a
/// copy (scope, name, base version) and the copy's content hash as the registry computes it; the registry answers from
/// its own versions and tombstones, so no client keeps a second hash or a copy of these rules.
/// </para>
/// <para>
/// The order follows the push rules it predicts (<see cref="VersionLine"/>, <see cref="Tombstones"/>): a copy whose
/// content is the current version is up to date whatever its base; a base below the live item's first version is a copy
/// of an earlier item of that name (replaced); a base within a tombstone is a copy of the removed item; a project item
/// gone from its scope without a tombstone was moved by a link.
/// </para>
/// </remarks>
public static class SyncState
{
    /// <summary>The state of <paramref name="copy"/> given what the registry holds (<paramref name="facts"/>).</summary>
    public static SyncAnswer Decide(SyncCopy copy, SyncFacts facts)
    {
        var answer = Relation(copy, facts);
        return copy.FolderProjectId is { } folder && folder != copy.ProjectId && copy.ProjectId is not null &&
               !(answer.State == SyncStateKind.MovedToProject && answer.Line?.ProjectId == folder)
            ? answer with { LeftBehind = FateOf(answer, facts) }
            : answer;
    }

    private static SyncAnswer Relation(SyncCopy copy, SyncFacts facts)
    {
        var synced = copy.BaseVersion is { } b && b >= 1 ? b : (int?)null;

        if (facts.Live is { } live)
        {
            if (SyncHash.Same(copy.Hash, live.CurrentHash))
                return new SyncAnswer(SyncStateKind.UpToDate, synced is { } at ? !live.Holds(at, copy.Hash) : null, live);
            if (synced is not { } version)
                return new SyncAnswer(SyncStateKind.Edited, null, live);
            if (version < live.FirstVersion)
                return new SyncAnswer(SyncStateKind.Replaced, null, live, LastVersion: live.FirstVersion - 1);
            if (version > live.CurrentVersion)
                return new SyncAnswer(SyncStateKind.Edited, null, live);

            var unedited = live.Holds(version, copy.Hash);
            return unedited
                ? new SyncAnswer(version < live.CurrentVersion ? SyncStateKind.UpdateAvailable : SyncStateKind.UpToDate, false, live)
                : new SyncAnswer(version < live.CurrentVersion ? SyncStateKind.Stale : SyncStateKind.Edited, true, live);
        }

        if (facts.Removal is { } removal)
        {
            if (synced is { } version && Tombstones.Refuses(removal.LastVersion, version))
            {
                bool? edited = removal.VersionHashes.TryGetValue(version, out var hash) ? !SyncHash.Same(hash, copy.Hash) : null;
                return new SyncAnswer(SyncStateKind.Removed, edited, LastVersion: removal.LastVersion, RenamedTo: removal.RenamedTo);
            }

            if (synced is null && CopyOf(removal, copy.Hash) is { } of)
                return new SyncAnswer(SyncStateKind.CopyOfRemoved, false, LastVersion: removal.LastVersion, RenamedTo: removal.RenamedTo, CopyOfVersion: of);
        }

        if (synced is { } based && copy.ProjectId is not null && MovedTo(facts.Elsewhere, based, copy.Hash) is { } moved)
            return new SyncAnswer(SyncStateKind.MovedToProject, moved.Edited, moved.Line);

        return new SyncAnswer(SyncStateKind.NotInRegistry, null);
    }

    // The latest removed version whose content is the copy's (a change undone shares a hash with an earlier version).
    private static int? CopyOf(SyncRemoval removal, string hash) =>
        removal.VersionHashes.Where(v => v.Key >= 1 && v.Key <= removal.LastVersion && SyncHash.Same(v.Value, hash))
            .Select(v => (int?)v.Key).Max();

    // Where a link took the copy's item: the one project item of that name whose versions cover the copy's base. An unedited
    // copy proves it by content when several could; an edited one is followed only when exactly one project could hold it,
    // so the registry never picks between candidates (ADR 0005).
    private static (SyncLine Line, bool Edited)? MovedTo(IReadOnlyList<SyncLine> elsewhere, int based, string hash)
    {
        var covering = elsewhere.Where(l => l.ProjectId is not null && based >= l.FirstVersion && based <= l.CurrentVersion).ToList();
        var proven = covering.Where(l => l.Holds(based, hash)).ToList();
        if (proven.Count == 1)
            return (proven[0], false);
        return proven.Count == 0 && covering.Count == 1 ? (covering[0], true) : null;
    }

    // The CLI's LinkedSkillCopy.FateOf order: a removal first, then still linked, then the folder's own item, then an edit.
    private static LeftBehindFate FateOf(SyncAnswer answer, SyncFacts facts)
    {
        if (answer.State is SyncStateKind.Removed or SyncStateKind.Replaced)
            return LeftBehindFate.Removed;
        if (answer.Line is not null && answer.Edited == false && !facts.FolderHasOwn)
            return LeftBehindFate.StillLinked;
        if (facts.FolderHasOwn)
            return LeftBehindFate.FolderHasOwn;
        return answer.Edited == true || (answer.Line is not null && answer.Edited is null) ? LeftBehindFate.ChangedHere : LeftBehindFate.GoneFromProject;
    }
}
