using Protostar.Registry.Api.Agents;

namespace Protostar.Registry.Api.Sessions;

/// <summary>A custom agent a session delegated to, matched against the owner's agents in the registry.</summary>
/// <param name="Name">The agent type as the session named it.</param>
/// <param name="Uses">How many times the session delegated to it.</param>
/// <param name="FirstUsedAt">The earliest delegation's timestamp, when one was recorded.</param>
/// <param name="LastUsedAt">The latest delegation's timestamp, when one was recorded.</param>
/// <param name="AgentId">The registry agent the name matched; <c>null</c> when the agent was deleted.</param>
/// <param name="ProjectId">The project of the agent matched; <c>null</c> for a personal agent, or one deleted.</param>
/// <param name="CurrentName">The matched agent's name now, which differs from <paramref name="Name"/> once it was renamed; <c>null</c> when deleted.</param>
/// <param name="Version">The version inferred to be the one used; <c>null</c> when none had been pushed by the end of the session (allowing <see cref="SessionAgents.PushGrace"/>).</param>
/// <param name="Deleted">True when the name was a registry agent that has since been deleted, or that another agent took the name over from after the session.</param>
public sealed record SessionAgent(
    string Name, int Uses, DateTimeOffset? FirstUsedAt, DateTimeOffset? LastUsedAt, Guid? AgentId, Guid? ProjectId, string? CurrentName, int? Version,
    bool Deleted);

/// <summary>When, and from which machine, one version of an agent was pushed: all the version inference needs, without the version's bytes.</summary>
/// <remarks><c>PushedFromMachineId</c> is <c>null</c> when the pushing client did not say (<see cref="AgentVersion.PushedFromMachineId"/>).</remarks>
public sealed record AgentVersionStamp(Guid AgentId, int VersionNumber, DateTimeOffset CreatedAt, Guid? PushedFromMachineId);

/// <summary>Picks the custom agents out of the agent types a session delegated to, and infers which version of each was used.</summary>
/// <remarks>
/// <para>
/// A transcript records every agent type a session delegated to, built-in (<c>general-purpose</c>, <c>Explore</c>,
/// <c>Plan</c>, ...) and plugin (<c>plugin:agent</c>) ones included. Only a name that matches one of the owner's agents,
/// or one of their removed agent names, is a custom agent, so only those are returned: the rest are dropped rather than
/// listed as unmatched, which is where this differs from <see cref="SessionSkills"/>. A plugin's agent never matches,
/// since plugins' agents are not pushed to the registry.
/// </para>
/// <para>
/// A name is looked up in the session's project first, then among the owner's personal agents, and the first scope
/// that knows the name decides: a project agent wins over a personal agent of the same name. That is Claude Code's
/// order for agents (project <c>.claude/agents/</c> before <c>~/.claude/agents/</c>), the reverse of its order for skills
/// (ADR 0003). Within a scope a live agent of that name matches if it held the name when the session ran; otherwise a
/// removed name does: one renamed away matches the agent under its new name (<see cref="SessionAgent.CurrentName"/>), and
/// one deleted is reported as deleted, with no agent or version.
/// </para>
/// <para>
/// "Held the name when the session ran" is judged against the end of the session plus <see cref="PushGrace"/> (the
/// cutoff) from what the registry keeps, since names are reused (registry#90). A live agent did not hold it when it was
/// renamed into the name after the cutoff (the rename's tombstone dates it), or when it took the name over from a removed
/// agent and was first pushed after the cutoff (its versions then start above 1). In the second case the session used the
/// removed agent, so the use reads as deleted: pushing a new agent of a removed name drops the name's tombstone, so the
/// registry no longer knows whether that agent was deleted or renamed away. An agent whose versions start at 1 and that
/// was never renamed into its name is taken to have held it, even when first pushed after the session: it is most likely
/// the session's own agent, backed up later. The same check keeps a rename tombstone from leading to an agent that took
/// the name over after the session.
/// </para>
/// <para>
/// The version is inferred, never known: it is the newest version pushed no later than <paramref name="endedAt"/> of
/// <see cref="Match"/> plus <see cref="PushGrace"/>. That is the end of the session, not the last use, unlike skills:
/// Claude Code loads agent files when a session starts, and the CLI backs agents up at <c>SessionEnd</c>, so an agent
/// created or edited before a session and used in it is pushed only when that session ends. Measuring from the last use
/// would report no version for an agent's first session, and the previous version for one edited outside a session. The
/// cost is the other way round: an agent edited during a session (which that session did not load) counts as the edited
/// version.
/// </para>
/// <para>
/// Matching happens when the agents are read, not when the transcript is parsed, so an agent pushed, renamed or deleted
/// later, or a session filed under its project later, is always reflected.
/// </para>
/// </remarks>
public static class SessionAgents
{
    /// <summary>How long after a session ends a pushed version still counts as the one it used.</summary>
    /// <remarks>
    /// The capture hook pushes changed agents at <c>SessionEnd</c>, in a detached process, a few seconds after the
    /// session's last line; the session's end is stamped by the client's clock and the version by the registry's. As
    /// <see cref="SessionSkills.PushGrace"/>, two minutes covers both. A version that records it was pushed from another machine
    /// than the session's is not taken within the grace (<see cref="AgentVersion.PushedFromMachineId"/>, registry#96); one that
    /// does not say, from a client older than that, still is (registry#90).
    /// </remarks>
    public static readonly TimeSpan PushGrace = TimeSpan.FromMinutes(2);

    /// <summary>The custom agents among <paramref name="uses"/>, earliest first used first, then by name.</summary>
    /// <param name="uses">The agent types the session delegated to.</param>
    /// <param name="projectId">The session's project; <c>null</c> when it is not filed under one.</param>
    /// <param name="machineId">The machine the session ran on: only its pushes count within <see cref="PushGrace"/>.</param>
    /// <param name="endedAt">When the session last did anything; <c>null</c> when no line carried a timestamp, which leaves every version unknown and takes each agent to have held its name.</param>
    /// <param name="agents">The owner's agents that may match.</param>
    /// <param name="versions">When each version of those agents was pushed: every version, since the first one tells whether an agent took over a removed name.</param>
    /// <param name="tombstones">The owner's removed agent names that may match, and those renamed to a name used (they date renames into it).</param>
    public static IReadOnlyList<SessionAgent> Match(
        IReadOnlyList<NamedUse> uses, Guid? projectId, Guid machineId, DateTimeOffset? endedAt, IReadOnlyList<Agent> agents,
        IReadOnlyList<AgentVersionStamp> versions, IReadOnlyList<AgentTombstone> tombstones)
    {
        Guid?[] scopes = projectId is { } project ? [project, null] : [null];
        return uses
            .Where(use => !IsPluginAgent(use.Name))
            .Select(use => Match(use, scopes, machineId, endedAt, agents, versions, tombstones))
            .OfType<SessionAgent>()
            .OrderBy(a => a.FirstUsedAt ?? DateTimeOffset.MaxValue)
            .ThenBy(a => a.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>True when <paramref name="name"/> is a plugin's agent, which no registry agent can be.</summary>
    public static bool IsPluginAgent(string name) => name.Contains(':');

    private static SessionAgent? Match(
        NamedUse use, Guid?[] scopes, Guid machineId, DateTimeOffset? endedAt, IReadOnlyList<Agent> agents, IReadOnlyList<AgentVersionStamp> versions,
        IReadOnlyList<AgentTombstone> tombstones)
    {
        var cutoff = endedAt + PushGrace;
        foreach (var scope in scopes)
        {
            var live = Find(agents, scope, use.Name);
            if (live is not null && !RenamedIntoAfter(live, cutoff, tombstones) && !ReplacedAfter(live, cutoff, versions))
                return Matched(use, live, machineId, endedAt, versions);

            if (tombstones.FirstOrDefault(t => t.ProjectId == scope && t.Name == use.Name) is { } removed)
            {
                return removed.RenamedTo is { } renamedTo && Find(agents, scope, renamedTo) is { } renamed && !ReplacedAfter(renamed, cutoff, versions)
                    ? Matched(use, renamed, machineId, endedAt, versions)
                    : Deleted(use);
            }

            // The agent holding the name now took it over from a removed agent after the session, so the session used that one.
            if (live is not null && ReplacedAfter(live, cutoff, versions))
                return Deleted(use);
        }

        return null;
    }

    private static Agent? Find(IReadOnlyList<Agent> agents, Guid? scope, string name) =>
        agents.FirstOrDefault(a => a.ProjectId == scope && a.Name == name);

    private static SessionAgent Deleted(NamedUse use) =>
        new(use.Name, use.Uses, use.FirstUsedAt, use.LastUsedAt, null, null, null, null, Deleted: true);

    // True when the agent took its name from a removed agent (its versions number on from that agent's, see
    // Agent.Create) and was first pushed after the cutoff: it did not exist when the session ran, and the name was another
    // agent's then. An agent whose versions start at 1 never took over a name, so it may be a session's agent pushed later.
    private static bool ReplacedAfter(Agent agent, DateTimeOffset? cutoff, IReadOnlyList<AgentVersionStamp> versions) =>
        cutoff is { } at && versions.Where(v => v.AgentId == agent.Id).MinBy(v => v.VersionNumber) is { VersionNumber: > 1 } first && first.CreatedAt > at;

    // True when the agent was renamed into its current name after the cutoff, so it had another name when the session
    // ran. A rename leaves a tombstone for the old name whose RenamedTo follows the agent, so the newest one naming the
    // agent's current name dates the rename into it.
    private static bool RenamedIntoAfter(Agent agent, DateTimeOffset? cutoff, IReadOnlyList<AgentTombstone> tombstones) =>
        cutoff is { } at && tombstones.Any(t => t.ProjectId == agent.ProjectId && t.RenamedTo == agent.Name && t.RemovedAt > at);

    private static SessionAgent Matched(NamedUse use, Agent agent, Guid machineId, DateTimeOffset? endedAt, IReadOnlyList<AgentVersionStamp> versions)
    {
        var version = endedAt is { } at
            ? versions.Where(v => v.AgentId == agent.Id && InForceAt(v, at, machineId)).MaxBy(v => v.VersionNumber)
            : null;
        return new SessionAgent(use.Name, use.Uses, use.FirstUsedAt, use.LastUsedAt, agent.Id, agent.ProjectId, agent.Name, version?.VersionNumber, Deleted: false);
    }

    // Pushed by the end of the session, or within the grace after it from the session's machine (or a client that does not
    // say which machine it is). As SessionSkills.InForceAt, copied rather than shared (ADR 0003).
    private static bool InForceAt(AgentVersionStamp version, DateTimeOffset at, Guid machineId) =>
        version.CreatedAt <= at ||
        version.CreatedAt <= at + PushGrace && (version.PushedFromMachineId is null || version.PushedFromMachineId == machineId);
}
