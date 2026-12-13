using System.Text;
using Protostar.Registry.Api.Agents;
using Protostar.Registry.Api.Sessions;
using Protostar.Registry.Api.Skills;
using Xunit;

namespace Protostar.Registry.Tests.Sessions.Domain;

/// <summary>Contract tests for <see cref="SessionAgents.Match"/>: which agent types were custom agents, and which version each was.</summary>
public sealed class SessionAgentsTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Project = Guid.NewGuid();
    private static readonly Guid ThisMachine = Guid.NewGuid();
    private static readonly Guid OtherMachine = Guid.NewGuid();
    private static readonly DateTimeOffset Monday = new(2026, 11, 16, 9, 0, 0, TimeSpan.Zero);

    private static Agent AgentWithVersionsAt(string name, Guid? projectId, params DateTimeOffset[] pushedAt)
    {
        var agent = Agent.Create(Owner, name, pushedAt.FirstOrDefault(Monday), projectId);
        foreach (var at in pushedAt)
        {
            var manifest = new AgentManifest { Name = name, Description = "Test agent." };
            agent.PushVersion(Owner, manifest, RelativePath.FromTrusted($"{name}.md"), Encoding.UTF8.GetBytes($"---\nname: {name}\n---\nat {at:O}"), at);
        }
        return agent;
    }

    private static IReadOnlyList<SessionAgent> Match(
        IReadOnlyList<NamedUse> uses, Guid? projectId, DateTimeOffset? endedAt, Agent[] agents, AgentTombstone[]? tombstones = null) =>
        SessionAgents.Match(
            uses, projectId, ThisMachine, endedAt, agents,
            [.. agents.SelectMany(a => a.Versions.Select(v => new AgentVersionStamp(a.Id, v.VersionNumber, v.CreatedAt, v.PushedFromMachineId)))],
            tombstones ?? []);

    [Fact]
    public void Only_the_owners_agents_are_listed_so_built_in_types_are_dropped()
    {
        var reviewer = AgentWithVersionsAt("reviewer", null, Monday);
        NamedUse[] uses = [NamedUse.Once("general-purpose", Monday), NamedUse.Once("Explore", Monday), NamedUse.Once("reviewer", Monday), NamedUse.Once("Plan", Monday)];

        var used = Assert.Single(Match(uses, null, Monday.AddHours(1), [reviewer]));

        Assert.Equal("reviewer", used.Name);
        Assert.Equal(reviewer.Id, used.AgentId);
        Assert.Null(used.ProjectId);
        Assert.Equal(1, used.Version);
    }

    [Fact]
    public void A_plugin_agent_never_matches_even_when_an_agent_has_that_name()
    {
        // Agent names may hold a colon, but plugins' agents are never pushed, so the plugin form is never one of them.
        var sameName = AgentWithVersionsAt("superpowers:reviewer", null, Monday);

        Assert.Empty(Match([NamedUse.Once("superpowers:reviewer", Monday)], null, Monday.AddHours(1), [sameName]));
    }

    [Fact]
    public void A_project_agent_wins_over_a_personal_agent_of_the_same_name()
    {
        var personal = AgentWithVersionsAt("reviewer", null, Monday);
        var inProject = AgentWithVersionsAt("reviewer", Project, Monday, Monday.AddMinutes(5));

        var used = Assert.Single(Match([NamedUse.Once("reviewer", Monday.AddHours(1))], Project, Monday.AddHours(1), [personal, inProject]));

        Assert.Equal(inProject.Id, used.AgentId);
        Assert.Equal(Project, used.ProjectId);
        Assert.Equal(2, used.Version);
    }

    [Fact]
    public void A_session_in_no_project_matches_the_personal_agent()
    {
        var personal = AgentWithVersionsAt("reviewer", null, Monday);
        var inProject = AgentWithVersionsAt("reviewer", Project, Monday);

        Assert.Equal(personal.Id, Assert.Single(Match([NamedUse.Once("reviewer", Monday)], null, Monday, [personal, inProject])).AgentId);
    }

    [Fact]
    public void A_name_the_project_does_not_have_falls_back_to_the_personal_agent()
    {
        var personal = AgentWithVersionsAt("reviewer", null, Monday);

        Assert.Equal(personal.Id, Assert.Single(Match([NamedUse.Once("reviewer", Monday)], Project, Monday, [personal])).AgentId);
    }

    [Fact]
    public void The_version_is_the_newest_pushed_by_the_end_of_the_session_allowing_the_grace()
    {
        // Created and used in one session: the SessionEnd hook pushes it after the session's last line.
        var end = Monday.AddHours(3);
        var reviewer = AgentWithVersionsAt("reviewer", null, end + SessionAgents.PushGrace - TimeSpan.FromSeconds(1), end.AddHours(1));

        var used = Assert.Single(Match([NamedUse.Once("reviewer", Monday.AddHours(1))], null, end, [reviewer]));

        Assert.Equal(1, used.Version);
    }

    [Fact]
    public void An_agent_first_pushed_after_the_session_has_no_version()
    {
        var reviewer = AgentWithVersionsAt("reviewer", null, Monday.AddDays(1));

        var used = Assert.Single(Match([NamedUse.Once("reviewer", Monday)], null, Monday, [reviewer]));

        Assert.Equal(reviewer.Id, used.AgentId);
        Assert.Null(used.Version);
    }

    [Fact]
    public void Without_an_end_time_the_version_is_unknown()
    {
        var reviewer = AgentWithVersionsAt("reviewer", null, Monday);

        Assert.Null(Assert.Single(Match([new NamedUse("reviewer", 1, null, null)], null, null, [reviewer])).Version);
    }

    [Fact]
    public void A_deleted_agent_is_listed_as_deleted_with_no_agent_or_version()
    {
        var gone = AgentWithVersionsAt("reviewer", null, Monday);
        var tombstone = AgentTombstone.Deleted(gone, 1, Monday.AddDays(1));

        var used = Assert.Single(Match([NamedUse.Once("reviewer", Monday)], null, Monday, [], [tombstone]));

        Assert.True(used.Deleted);
        Assert.Null(used.AgentId);
        Assert.Null(used.Version);
    }

    [Fact]
    public void A_renamed_agent_matches_under_its_new_name()
    {
        var agent = AgentWithVersionsAt("reviewer", null, Monday);
        agent.Rename(Owner, "code-reviewer", []);
        var tombstone = AgentTombstone.Renamed(agent, "reviewer", 1, Monday.AddDays(1));

        var used = Assert.Single(Match([NamedUse.Once("reviewer", Monday)], null, Monday, [agent], [tombstone]));

        Assert.Equal("reviewer", used.Name);
        Assert.Equal(agent.Id, used.AgentId);
        Assert.Equal(1, used.Version);
        Assert.False(used.Deleted);
    }

    [Fact]
    public void A_live_project_agent_wins_over_a_deleted_personal_name_and_a_project_tombstone_over_a_live_personal_agent()
    {
        var inProject = AgentWithVersionsAt("reviewer", Project, Monday);
        var personalGone = AgentTombstone.Deleted(AgentWithVersionsAt("reviewer", null, Monday), 1, Monday);
        Assert.Equal(inProject.Id, Assert.Single(Match([NamedUse.Once("reviewer", Monday)], Project, Monday, [inProject], [personalGone])).AgentId);

        var personal = AgentWithVersionsAt("reviewer", null, Monday);
        var projectGone = AgentTombstone.Deleted(AgentWithVersionsAt("reviewer", Project, Monday), 1, Monday);
        Assert.True(Assert.Single(Match([NamedUse.Once("reviewer", Monday)], Project, Monday, [personal], [projectGone])).Deleted);
    }

    [Fact]
    public void A_renamed_agent_carries_its_current_name()
    {
        var agent = AgentWithVersionsAt("migrator", null, Monday);
        agent.Rename(Owner, "ef-migrator", []);
        var tombstone = AgentTombstone.Renamed(agent, "migrator", 1, Monday.AddDays(1));

        var used = Assert.Single(Match([NamedUse.Once("migrator", Monday)], null, Monday, [agent], [tombstone]));

        Assert.Equal("migrator", used.Name);
        Assert.Equal("ef-migrator", used.CurrentName);
    }

    [Fact]
    public void A_live_agent_carries_its_name_as_the_current_name()
    {
        var reviewer = AgentWithVersionsAt("reviewer", null, Monday);

        Assert.Equal("reviewer", Assert.Single(Match([NamedUse.Once("reviewer", Monday)], null, Monday, [reviewer])).CurrentName);
    }

    [Fact]
    public void A_deleted_name_taken_over_after_the_session_by_an_unrelated_agent_still_reads_as_deleted()
    {
        // registry#90 finding 1: S6 used tester, tester was deleted, and another machine later pushed a new tester.
        var old = AgentWithVersionsAt("tester", null, Monday);
        var tombstone = AgentTombstone.Deleted(old, 1, Monday.AddDays(1));
        var replacement = Agent.Create(Owner, "tester", Monday.AddDays(2), replacing: tombstone);
        PushAt(replacement, Monday.AddDays(2));

        // Pushing the new agent drops the tombstone, so it is not passed.
        var used = Assert.Single(Match([NamedUse.Once("tester", Monday)], null, Monday, [replacement]));

        Assert.True(used.Deleted);
        Assert.Null(used.AgentId);
        Assert.Null(used.CurrentName);
    }

    [Fact]
    public void A_renamed_away_name_taken_over_after_the_session_does_not_point_at_the_new_agent()
    {
        // S1 used deployer, since renamed to ops-deployer; an unrelated deployer was pushed later and dropped the rename
        // tombstone, so the registry no longer links deployer to ops-deployer and the use reads as deleted.
        var renamed = AgentWithVersionsAt("deployer", null, Monday);
        renamed.Rename(Owner, "ops-deployer", []);
        var tombstone = AgentTombstone.Renamed(renamed, "deployer", 1, Monday.AddDays(1));
        var replacement = Agent.Create(Owner, "deployer", Monday.AddDays(2), replacing: tombstone);
        PushAt(replacement, Monday.AddDays(2));

        var used = Assert.Single(Match([NamedUse.Once("deployer", Monday)], null, Monday, [renamed, replacement]));

        Assert.NotEqual(replacement.Id, used.AgentId);
        Assert.True(used.Deleted);
    }

    [Fact]
    public void An_agent_that_took_over_a_removed_name_before_the_session_matches()
    {
        var old = AgentWithVersionsAt("tester", null, Monday);
        var tombstone = AgentTombstone.Deleted(old, 1, Monday.AddHours(1));
        var replacement = Agent.Create(Owner, "tester", Monday.AddHours(2), replacing: tombstone);
        PushAt(replacement, Monday.AddHours(2));

        var used = Assert.Single(Match([NamedUse.Once("tester", Monday.AddHours(3))], null, Monday.AddHours(3), [replacement]));

        Assert.Equal(replacement.Id, used.AgentId);
        Assert.Equal(2, used.Version);
    }

    [Fact]
    public void An_agent_that_took_over_a_removed_name_at_the_sessions_end_matches_within_the_grace()
    {
        // The session's own SessionEnd push of a recreated agent: the replacement is first pushed seconds after the end.
        var end = Monday.AddHours(3);
        var old = AgentWithVersionsAt("tester", null, Monday);
        var tombstone = AgentTombstone.Deleted(old, 1, Monday.AddHours(1));
        var replacement = Agent.Create(Owner, "tester", end.AddSeconds(5), replacing: tombstone);
        PushAt(replacement, end.AddSeconds(5));

        Assert.Equal(replacement.Id, Assert.Single(Match([NamedUse.Once("tester", end)], null, end, [replacement])).AgentId);
    }

    [Fact]
    public void An_agent_first_pushed_after_the_session_that_took_over_no_name_still_matches()
    {
        // Versions starting at 1: no registry agent had the name before, so it is most likely the session's own agent.
        var reviewer = AgentWithVersionsAt("reviewer", null, Monday.AddDays(3));

        Assert.Equal(reviewer.Id, Assert.Single(Match([NamedUse.Once("reviewer", Monday)], null, Monday, [reviewer])).AgentId);
    }

    [Fact]
    public void An_agent_renamed_into_the_name_after_the_session_does_not_match()
    {
        // helper existed during the session under the name "assist", and took the name "reviewer" only later.
        var other = AgentWithVersionsAt("assist", null, Monday);
        other.Rename(Owner, "reviewer", []);
        var renamedInto = AgentTombstone.Renamed(other, "assist", 1, Monday.AddDays(1));

        Assert.Empty(Match([NamedUse.Once("reviewer", Monday)], null, Monday, [other], [renamedInto]));
    }

    [Fact]
    public void An_agent_renamed_into_the_name_before_the_session_matches()
    {
        var other = AgentWithVersionsAt("assist", null, Monday);
        other.Rename(Owner, "reviewer", []);
        var renamedInto = AgentTombstone.Renamed(other, "assist", 1, Monday.AddHours(1));

        Assert.Equal(other.Id, Assert.Single(Match([NamedUse.Once("reviewer", Monday.AddHours(2))], null, Monday.AddHours(2), [other], [renamedInto])).AgentId);
    }

    [Fact]
    public void A_rename_tombstone_never_leads_to_an_agent_that_took_over_the_name_after_the_session()
    {
        // tester was deleted, a new tester was pushed after the session (dropping that tombstone) and renamed to load-tester.
        var old = AgentWithVersionsAt("tester", null, Monday);
        var deleted = AgentTombstone.Deleted(old, 1, Monday.AddDays(1));
        var replacement = Agent.Create(Owner, "tester", Monday.AddDays(2), replacing: deleted);
        PushAt(replacement, Monday.AddDays(2));
        replacement.Rename(Owner, "load-tester", []);
        var renamed = AgentTombstone.Renamed(replacement, "tester", 2, Monday.AddDays(3));

        var used = Assert.Single(Match([NamedUse.Once("tester", Monday)], null, Monday, [replacement], [renamed]));

        Assert.True(used.Deleted);
        Assert.Null(used.AgentId);
    }

    [Fact]
    public void A_project_agent_that_took_over_after_the_session_reads_as_deleted_rather_than_falling_back_to_the_personal_agent()
    {
        // The project had its own tester when the session ran, which Claude Code used over the personal one.
        var personal = AgentWithVersionsAt("tester", null, Monday);
        var oldProject = AgentWithVersionsAt("tester", Project, Monday);
        var tombstone = AgentTombstone.Deleted(oldProject, 1, Monday.AddDays(1));
        var replacement = Agent.Create(Owner, "tester", Monday.AddDays(2), Project, tombstone);
        PushAt(replacement, Monday.AddDays(2));

        Assert.True(Assert.Single(Match([NamedUse.Once("tester", Monday)], Project, Monday, [personal, replacement])).Deleted);
    }

    // registry#90 finding 3, narrowed by registry#96: a version records the machine it was pushed from.
    [Fact]
    public void A_version_another_machine_pushed_within_the_grace_does_not_count()
    {
        var reviewer = AgentWithVersionsAt("reviewer", null, Monday);
        PushAt(reviewer, Monday.AddHours(1).AddSeconds(45), OtherMachine);

        Assert.Equal(1, Assert.Single(Match([NamedUse.Once("reviewer", Monday.AddHours(1))], null, Monday.AddHours(1), [reviewer])).Version);
    }

    [Fact]
    public void A_version_the_sessions_own_machine_pushed_within_the_grace_counts()
    {
        var reviewer = AgentWithVersionsAt("reviewer", null, Monday);
        PushAt(reviewer, Monday.AddHours(1).AddSeconds(45), ThisMachine);

        Assert.Equal(2, Assert.Single(Match([NamedUse.Once("reviewer", Monday.AddHours(1))], null, Monday.AddHours(1), [reviewer])).Version);
    }

    // An older client sends no machine, which keeps the behaviour from before registry#96.
    [Fact]
    public void A_version_that_names_no_machine_pushed_within_the_grace_still_counts()
    {
        var reviewer = AgentWithVersionsAt("reviewer", null, Monday, Monday.AddHours(1).AddSeconds(45));

        Assert.Equal(2, Assert.Single(Match([NamedUse.Once("reviewer", Monday.AddHours(1))], null, Monday.AddHours(1), [reviewer])).Version);
    }

    [Fact]
    public void A_version_another_machine_pushed_before_the_session_ended_counts()
    {
        var reviewer = AgentWithVersionsAt("reviewer", null, Monday);
        PushAt(reviewer, Monday.AddMinutes(30), OtherMachine);

        Assert.Equal(2, Assert.Single(Match([NamedUse.Once("reviewer", Monday)], null, Monday.AddHours(1), [reviewer])).Version);
    }

    private static void PushAt(Agent agent, DateTimeOffset at, Guid? from = null)
    {
        var manifest = new AgentManifest { Name = agent.Name, Description = "Test agent." };
        agent.PushVersion(
            Owner, manifest, RelativePath.FromTrusted($"{agent.Name}.md"), Encoding.UTF8.GetBytes($"---\nname: {agent.Name}\n---\nat {at:O}"), at, pushedFrom: from);
    }

    [Fact]
    public void Agents_are_returned_earliest_first_used_first_then_by_name()
    {
        var agents = new[] { AgentWithVersionsAt("b", null, Monday), AgentWithVersionsAt("a", null, Monday), AgentWithVersionsAt("c", null, Monday) };
        NamedUse[] uses = [NamedUse.Once("c", Monday.AddHours(2)), NamedUse.Once("b", Monday.AddHours(1)), NamedUse.Once("a", Monday.AddHours(1))];

        Assert.Equal(["a", "b", "c"], Match(uses, null, Monday.AddHours(3), agents).Select(a => a.Name));
    }
}
