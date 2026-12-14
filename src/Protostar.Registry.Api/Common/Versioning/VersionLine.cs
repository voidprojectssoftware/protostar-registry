using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Common;

/// <summary>The rules for a numbered line of versions pushed with a base version: unchanged, stale, or the next number.</summary>
/// <remarks>
/// <para>
/// Shared by every module whose items are pushed with a base version and refused when stale (skills, agents, and named
/// configurations next), extracted when the third came (ADR 0003, ADR 0004). Each module keeps its own aggregate, tables
/// and exceptions and asks this for the decision, so the one place that decides "stale" is <see cref="Decide"/>.
/// </para>
/// <para>
/// The current version is always the highest-numbered one, so the next number is the current one plus 1. Memory is the
/// exception (its numbers are content-addressed and a revert points back at an older number), so it takes only the
/// unchanged and stale outcomes from here and numbers its versions itself.
/// </para>
/// </remarks>
public static class VersionLine
{
    /// <summary>Decides what a push of content hashing to <paramref name="newHash"/>, edited from <paramref name="baseVersion"/>, does.</summary>
    /// <param name="currentNumber">The current version's number; <c>null</c> when there is no version yet.</param>
    /// <param name="currentHash">
    /// The current version's content hash; <c>null</c> when there is no version yet, or when the current content must not
    /// count as unchanged (a memory file deleted everywhere, which a write brings back).
    /// </param>
    /// <param name="newHash">The pushed content's hash.</param>
    /// <param name="baseVersion">
    /// The version the pushed copy was edited from (0 when it never synced one), or <c>null</c> when the pusher does not
    /// say, as clients from before base versions do.
    /// </param>
    /// <param name="firstNumber">The number the first version takes: 1, or after a removed name's last (<see cref="Tombstones.FirstNumberAfter"/>).</param>
    /// <remarks>
    /// The unchanged check comes first: content identical to the current version is never a conflict, whatever its base.
    /// A push that names a base must be based on the current version, or it would stack an edit made from an older
    /// version on top of a newer one and hide the newer one in history. A line with no version yet accepts any base,
    /// since there is nothing to overwrite. Two pushes racing from the same base both pass here in memory; the unique
    /// (item, version) index then saves only one, and <see cref="AfterLostRace"/> decides the other.
    /// </remarks>
    public static VersionDecision Decide(int? currentNumber, Sha256Hash? currentHash, Sha256Hash newHash, int? baseVersion, int firstNumber)
    {
        if (currentNumber is not { } current)
            return VersionDecision.Next(firstNumber);
        if (currentHash is not null && currentHash == newHash)
            return VersionDecision.Unchanged(current);
        if (baseVersion is { } based && based != current)
            return VersionDecision.Stale(current);
        return VersionDecision.Next(current + 1);
    }

    /// <summary>Decides a push whose save lost a race: another push saved first, and is now current.</summary>
    /// <param name="winnerNumber">The number of the version the other push saved.</param>
    /// <param name="winnerHash">Its content hash.</param>
    /// <param name="lostHash">The content hash of the version this push could not save.</param>
    /// <remarks>
    /// Identical content is the same edit arriving twice (a hook and a manual push, say), so it is unchanged. Anything
    /// else is stale, exactly as if this push had arrived a moment later, whether or not it named a base: its version
    /// was never stored, so there is no next number to give it.
    /// </remarks>
    public static VersionDecision AfterLostRace(int winnerNumber, Sha256Hash winnerHash, Sha256Hash lostHash) =>
        winnerHash == lostHash ? VersionDecision.Unchanged(winnerNumber) : VersionDecision.Stale(winnerNumber);
}

/// <summary>What a push does, as <see cref="VersionLine"/> decides it.</summary>
/// <param name="Outcome">Unchanged, stale, or a new version.</param>
/// <param name="Number">
/// For <see cref="VersionOutcome.Unchanged"/> and <see cref="VersionOutcome.Stale"/>, the current version's number; for
/// <see cref="VersionOutcome.Next"/>, the number the new version takes.
/// </param>
public readonly record struct VersionDecision(VersionOutcome Outcome, int Number)
{
    /// <summary>The content is the current version's: nothing is stored.</summary>
    public static VersionDecision Unchanged(int current) => new(VersionOutcome.Unchanged, current);

    /// <summary>The push was edited from a version that is no longer current: it is refused, naming <paramref name="current"/>.</summary>
    public static VersionDecision Stale(int current) => new(VersionOutcome.Stale, current);

    /// <summary>The push becomes version <paramref name="number"/>.</summary>
    public static VersionDecision Next(int number) => new(VersionOutcome.Next, number);
}

/// <summary>The three things a push can do to a version line.</summary>
public enum VersionOutcome
{
    /// <summary>Same content as the current version.</summary>
    Unchanged,

    /// <summary>Based on a version that is no longer current.</summary>
    Stale,

    /// <summary>A new version.</summary>
    Next,
}
