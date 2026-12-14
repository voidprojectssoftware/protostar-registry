using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Sessions;

/// <summary>A skill a session used, matched against the owner's skills in the registry.</summary>
/// <param name="Name">The name as invoked; a plugin skill keeps its <c>plugin:skill</c> form.</param>
/// <param name="Uses">How many times it was invoked.</param>
/// <param name="FirstUsedAt">The earliest invocation's timestamp, when one was recorded.</param>
/// <param name="LastUsedAt">The latest invocation's timestamp, when one was recorded.</param>
/// <param name="SkillId">The registry skill the name matched; <c>null</c> when it matched none, or the skill was deleted.</param>
/// <param name="CurrentName">The matched skill's name now, which differs from <paramref name="Name"/> once it was renamed; <c>null</c> when it matched none.</param>
/// <param name="Version">The version inferred to be the one used; <c>null</c> when no version had been pushed by then (allowing <see cref="SessionSkills.PushGrace"/>).</param>
/// <param name="Deleted">True when the name was a registry skill that has since been deleted, or that another skill took the name over from after the use.</param>
public sealed record SessionSkill(
    string Name, int Uses, DateTimeOffset? FirstUsedAt, DateTimeOffset? LastUsedAt, Guid? SkillId, string? CurrentName, int? Version, bool Deleted);

/// <summary>Matches the skills a session invoked to the registry skills they were, and infers which version was used.</summary>
/// <remarks>
/// <para>
/// A transcript records only the name the agent invoked, not the skill's content, so a skill is matched by name and its
/// version is inferred, never known: it is the newest version created at or before the session's last invocation of it
/// plus <see cref="PushGrace"/> (the one in force the last time it was used). With no such version (the skill was first
/// pushed after the session, or no invocation had a timestamp) the skill is reported with no version.
/// </para>
/// <para>
/// The grace exists because the CLI backs a skill up after it is used, not before: its capture hook runs on Claude
/// Code's <c>PostToolUse</c> event for the <c>Skill</c> tool, so a skill edited and then used is pushed as a new version
/// a few seconds after the <c>tool_use</c> line that records the use. Without the grace that common case reports the
/// version from before the edit, and a skill used for the first time reports none.
/// </para>
/// <para>
/// A name is looked up among the owner's personal (global) skills first, then in the session's project, and the first
/// scope that knows the name decides: a personal skill wins over a project skill of the same name. That is Claude Code's
/// loading rule (enterprise, then personal, then project), so it is the skill the session actually ran. Within a scope a live
/// skill of that name matches; otherwise a removed name does: one renamed away matches the skill under its new name
/// (renaming keeps the skill and its versions), and one deleted is reported as deleted, with no skill or version, since
/// both went with it. A plugin skill (<c>plugin:skill</c>) never matches: plugins' skills are not pushed to the registry.
/// </para>
/// <para>
/// A live skill matches only if it held the name when it was used, judged against the last use plus
/// <see cref="PushGrace"/> (the cutoff), since names are reused (registry#90). It did not when it was renamed into the
/// name after the cutoff (the rename's tombstone dates it), or when it took the name over from a removed skill and was
/// first pushed after the cutoff (its versions then start above 1). In the second case the session used the removed
/// skill, so the use reads as deleted: pushing a new skill of a removed name drops the name's tombstone, so the registry
/// no longer knows whether that skill was deleted or renamed away. A skill whose versions start at 1 and that was never
/// renamed into its name is taken to have held it, even when first pushed after the session. These are
/// <see cref="SessionAgents"/>' rules, copied rather than shared (ADR 0003).
/// </para>
/// <para>
/// Matching happens when the skills are read, not when the transcript is parsed, so a skill pushed, renamed or deleted
/// later, or a session filed under its project later, is always reflected.
/// </para>
/// </remarks>
public static class SessionSkills
{
    /// <summary>How long after a skill's last use a pushed version still counts as the one that was used.</summary>
    /// <remarks>
    /// The capture hook pushes on <c>PostToolUse</c>, unthrottled (only the <c>Stop</c> transcript backup is throttled),
    /// and gives up after 15 seconds; process start adds about a second. The use is stamped by the client's clock and
    /// the version by the registry's, so the window also absorbs a modest skew between them. Two minutes covers both
    /// with room to spare while staying far shorter than the gap before a deliberate later edit is pushed, which is
    /// the error the other way: a version pushed within the grace by other means (a manual push) is taken as the one
    /// used. A version that records it was pushed from another machine than the session's is not
    /// (<see cref="SkillVersion.PushedFromMachineId"/>, registry#96); one that does not say, from a client older than that, still is.
    /// </remarks>
    public static readonly TimeSpan PushGrace = TimeSpan.FromMinutes(2);

    /// <summary>Matches each of <paramref name="uses"/>, returned earliest first used first, then by name.</summary>
    /// <param name="uses">The skills the session invoked.</param>
    /// <param name="projectId">The session's project; <c>null</c> when it is not filed under one.</param>
    /// <param name="machineId">The machine the session ran on: only its pushes count within <see cref="PushGrace"/>.</param>
    /// <param name="skills">The owner's skills that may match, with their versions loaded.</param>
    /// <param name="tombstones">The owner's removed skill names that may match, and those renamed to a name used (they date renames into it).</param>
    public static IReadOnlyList<SessionSkill> Match(
        IReadOnlyList<NamedUse> uses, Guid? projectId, Guid machineId, IReadOnlyList<Skill> skills, IReadOnlyList<SkillTombstone> tombstones)
    {
        Guid?[] scopes = projectId is { } project ? [null, project] : [null];
        return uses
            .Select(use => Match(use, scopes, machineId, skills, tombstones))
            .OrderBy(s => s.FirstUsedAt ?? DateTimeOffset.MaxValue)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>True when <paramref name="name"/> is a plugin's skill, which no registry skill can be.</summary>
    public static bool IsPluginSkill(string name) => name.Contains(':');

    private static SessionSkill Match(NamedUse use, Guid?[] scopes, Guid machineId, IReadOnlyList<Skill> skills, IReadOnlyList<SkillTombstone> tombstones)
    {
        var unmatched = new SessionSkill(use.Name, use.Uses, use.FirstUsedAt, use.LastUsedAt, null, null, null, false);
        if (IsPluginSkill(use.Name))
            return unmatched;

        var cutoff = use.LastUsedAt + PushGrace;
        foreach (var scope in scopes)
        {
            var live = Find(skills, scope, use.Name);
            if (live is not null && !RenamedIntoAfter(live, cutoff, tombstones) && !ReplacedAfter(live, cutoff))
                return Matched(unmatched, live, machineId);

            if (tombstones.FirstOrDefault(t => t.ProjectId == scope && t.Name == use.Name) is { } removed)
            {
                return removed.RenamedTo is { } renamedTo && Find(skills, scope, renamedTo) is { } renamed && !ReplacedAfter(renamed, cutoff)
                    ? Matched(unmatched, renamed, machineId)
                    : unmatched with { Deleted = true };
            }

            // The skill holding the name now took it over from a removed skill after the use, so the session used that one.
            if (live is not null && ReplacedAfter(live, cutoff))
                return unmatched with { Deleted = true };
        }

        return unmatched;
    }

    // As SessionAgents: the skill took its name from a removed skill (its versions number on from that skill's) and was
    // first pushed after the cutoff.
    private static bool ReplacedAfter(Skill skill, DateTimeOffset? cutoff) =>
        cutoff is { } at && skill.Versions.MinBy(v => v.VersionNumber) is { VersionNumber: > 1 } first && first.CreatedAt > at;

    // As SessionAgents: the skill was renamed into its current name after the cutoff, dated by the old name's tombstone.
    private static bool RenamedIntoAfter(Skill skill, DateTimeOffset? cutoff, IReadOnlyList<SkillTombstone> tombstones) =>
        cutoff is { } at && tombstones.Any(t => t.ProjectId == skill.ProjectId && t.RenamedTo == skill.Name && t.RemovedAt > at);

    private static Skill? Find(IReadOnlyList<Skill> skills, Guid? scope, string name) =>
        skills.FirstOrDefault(s => s.ProjectId == scope && s.Name == name);

    private static SessionSkill Matched(SessionSkill use, Skill skill, Guid machineId)
    {
        var version = use.LastUsedAt is { } at
            ? skill.Versions.Where(v => InForceAt(v, at, machineId)).MaxBy(v => v.VersionNumber)
            : null;
        return use with { SkillId = skill.Id, CurrentName = skill.Name, Version = version?.VersionNumber };
    }

    // Pushed by the time of the use, or within the grace after it from the session's machine (or a client that does not say
    // which machine it is). As SessionAgents.InForceAt, copied rather than shared (ADR 0003).
    private static bool InForceAt(SkillVersion version, DateTimeOffset at, Guid machineId) =>
        version.CreatedAt <= at ||
        version.CreatedAt <= at + PushGrace && (version.PushedFromMachineId is null || version.PushedFromMachineId == machineId);
}
