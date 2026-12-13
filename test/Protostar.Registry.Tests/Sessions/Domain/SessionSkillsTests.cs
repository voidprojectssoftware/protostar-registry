using System.Text;
using Protostar.Registry.Api.Sessions;
using Protostar.Registry.Api.Skills;
using Xunit;

namespace Protostar.Registry.Tests.Sessions.Domain;

/// <summary>Contract tests for <see cref="SessionSkills.Match"/>: which registry skill and version a used name was.</summary>
public sealed class SessionSkillsTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Project = Guid.NewGuid();
    private static readonly Guid ThisMachine = Guid.NewGuid();
    private static readonly Guid OtherMachine = Guid.NewGuid();
    private static readonly DateTimeOffset Monday = new(2026, 11, 16, 9, 0, 0, TimeSpan.Zero);

    private static Skill SkillWithVersionsAt(string name, Guid? projectId, params DateTimeOffset[] pushedAt)
    {
        var skill = Skill.Create(Owner, name, pushedAt.FirstOrDefault(Monday), projectId);
        foreach (var at in pushedAt)
        {
            var file = SkillFileContent.Create(RelativePath.FromTrusted("SKILL.md"), Encoding.UTF8.GetBytes($"# {name} at {at:O}"));
            skill.PushVersion(Owner, SkillManifest.Empty, [file], at);
        }
        return skill;
    }

    private static SessionSkill MatchOne(NamedUse use, Guid? projectId, Skill[] skills, SkillTombstone[]? tombstones = null) =>
        Assert.Single(SessionSkills.Match([use], projectId, ThisMachine, skills, tombstones ?? []));

    [Fact]
    public void The_version_is_the_newest_pushed_at_or_before_the_last_use()
    {
        var deploy = SkillWithVersionsAt("deploy", null, Monday, Monday.AddHours(2), Monday.AddHours(4));

        var used = MatchOne(new NamedUse("deploy", 2, Monday.AddHours(1), Monday.AddHours(2)), null, [deploy]);

        Assert.Equal(deploy.Id, used.SkillId);
        Assert.Equal(2, used.Version);
        Assert.False(used.Deleted);
    }

    [Fact]
    public void A_skill_edited_then_used_is_the_version_the_capture_hook_pushed_just_after_the_use()
    {
        // The hook runs on PostToolUse, so the edited content is pushed seconds after the Skill tool_use line.
        var use = Monday.AddHours(3);
        var deploy = SkillWithVersionsAt("deploy", null, Monday, use.AddSeconds(2));

        Assert.Equal(2, MatchOne(NamedUse.Once("deploy", use), null, [deploy]).Version);
    }

    [Fact]
    public void A_skill_first_used_then_pushed_by_the_capture_hook_is_version_1()
    {
        var use = Monday.AddHours(3);
        var deploy = SkillWithVersionsAt("deploy", null, use.AddSeconds(2));

        Assert.Equal(1, MatchOne(NamedUse.Once("deploy", use), null, [deploy]).Version);
    }

    [Fact]
    public void A_version_pushed_at_the_end_of_the_grace_counts()
    {
        var use = Monday.AddHours(3);
        var deploy = SkillWithVersionsAt("deploy", null, Monday, use + SessionSkills.PushGrace);

        Assert.Equal(2, MatchOne(NamedUse.Once("deploy", use), null, [deploy]).Version);
    }

    [Fact]
    public void A_later_edit_pushed_after_the_grace_keeps_the_version_in_force_at_the_use()
    {
        var use = Monday.AddHours(3);
        var deploy = SkillWithVersionsAt("deploy", null, Monday, use + SessionSkills.PushGrace + TimeSpan.FromSeconds(1));

        Assert.Equal(1, MatchOne(NamedUse.Once("deploy", use), null, [deploy]).Version);
    }

    [Fact]
    public void A_skill_first_pushed_after_the_grace_matches_with_no_version()
    {
        var use = Monday.AddHours(3);
        var deploy = SkillWithVersionsAt("deploy", null, use + SessionSkills.PushGrace + TimeSpan.FromSeconds(1));

        Assert.Null(MatchOne(NamedUse.Once("deploy", use), null, [deploy]).Version);
    }

    [Fact]
    public void A_skill_first_pushed_after_the_session_matches_with_no_version()
    {
        var deploy = SkillWithVersionsAt("deploy", null, Monday.AddDays(1));

        var used = MatchOne(NamedUse.Once("deploy", Monday), null, [deploy]);

        Assert.Equal(deploy.Id, used.SkillId);
        Assert.Null(used.Version);
    }

    [Fact]
    public void A_use_with_no_timestamp_matches_with_no_version()
    {
        var deploy = SkillWithVersionsAt("deploy", null, Monday);

        Assert.Null(MatchOne(NamedUse.Once("deploy", null), null, [deploy]).Version);
    }

    [Fact]
    public void A_plugin_skill_matches_nothing_even_when_a_skill_has_its_short_name()
    {
        var brainstorm = SkillWithVersionsAt("brainstorm", null, Monday);

        var used = MatchOne(NamedUse.Once("superpowers:brainstorm", Monday.AddHours(1)), null, [brainstorm]);

        Assert.Null(used.SkillId);
        Assert.False(used.Deleted);
    }

    [Fact]
    public void A_personal_skill_wins_over_a_project_skill_of_the_same_name()
    {
        var personal = SkillWithVersionsAt("deploy", null, Monday);
        var inProject = SkillWithVersionsAt("deploy", Project, Monday);

        Assert.Equal(personal.Id, MatchOne(NamedUse.Once("deploy", Monday.AddHours(1)), Project, [personal, inProject]).SkillId);
    }

    [Fact]
    public void A_project_skill_matches_when_there_is_no_personal_skill_of_that_name()
    {
        var inProject = SkillWithVersionsAt("deploy", Project, Monday);

        Assert.Equal(inProject.Id, MatchOne(NamedUse.Once("deploy", Monday.AddHours(1)), Project, [inProject]).SkillId);
    }

    [Fact]
    public void Another_projects_skill_never_matches()
    {
        var elsewhere = SkillWithVersionsAt("deploy", Guid.NewGuid(), Monday);

        Assert.Null(MatchOne(NamedUse.Once("deploy", Monday.AddHours(1)), Project, [elsewhere]).SkillId);
    }

    [Fact]
    public void A_deleted_skill_is_marked_deleted_with_no_skill_or_version()
    {
        var gone = SkillWithVersionsAt("deploy", null, Monday);
        var tombstone = SkillTombstone.Deleted(gone, 1, Monday.AddDays(1));

        var used = MatchOne(NamedUse.Once("deploy", Monday.AddHours(1)), null, [], [tombstone]);

        Assert.True(used.Deleted);
        Assert.Null(used.SkillId);
        Assert.Null(used.Version);
    }

    [Fact]
    public void A_skill_renamed_since_matches_under_its_new_name_with_its_versions()
    {
        var skill = SkillWithVersionsAt("deploy", null, Monday);
        skill.Rename(Owner, "ship", ["deploy"]);
        var tombstone = SkillTombstone.Renamed(skill, "deploy", 1, Monday.AddDays(1));

        var used = MatchOne(NamedUse.Once("deploy", Monday.AddHours(1)), null, [skill], [tombstone]);

        Assert.Equal(skill.Id, used.SkillId);
        Assert.Equal(1, used.Version);
        Assert.Equal("deploy", used.Name);
    }

    [Fact]
    public void A_deleted_personal_skill_is_reported_deleted_rather_than_falling_back_to_a_project_skill()
    {
        var inProject = SkillWithVersionsAt("deploy", Project, Monday);
        var tombstone = SkillTombstone.Deleted(SkillWithVersionsAt("deploy", null, Monday), 1, Monday.AddDays(1));

        Assert.True(MatchOne(NamedUse.Once("deploy", Monday.AddHours(1)), Project, [inProject], [tombstone]).Deleted);
    }

    [Fact]
    public void A_renamed_skill_carries_its_current_name()
    {
        // registry#90: after `skills rename lint lint-js`, the session's lint is lint-js, which is what is installed.
        var skill = SkillWithVersionsAt("lint", null, Monday);
        skill.Rename(Owner, "lint-js", []);
        var tombstone = SkillTombstone.Renamed(skill, "lint", 1, Monday.AddDays(1));

        var used = MatchOne(NamedUse.Once("lint", Monday.AddHours(1)), null, [skill], [tombstone]);

        Assert.Equal("lint", used.Name);
        Assert.Equal("lint-js", used.CurrentName);
    }

    [Fact]
    public void An_unmatched_skill_has_no_current_name()
    {
        Assert.Null(MatchOne(NamedUse.Once("lint", Monday), null, []).CurrentName);
    }

    [Fact]
    public void A_deleted_name_taken_over_after_the_use_by_an_unrelated_skill_still_reads_as_deleted()
    {
        var old = SkillWithVersionsAt("brew", null, Monday);
        var tombstone = SkillTombstone.Deleted(old, 1, Monday.AddDays(1));
        var replacement = Skill.Create(Owner, "brew", Monday.AddDays(2), replacing: tombstone);
        PushAt(replacement, Monday.AddDays(2));

        // Pushing the new skill drops the tombstone, so it is not passed.
        var used = MatchOne(NamedUse.Once("brew", Monday.AddHours(1)), null, [replacement]);

        Assert.True(used.Deleted);
        Assert.Null(used.SkillId);
    }

    [Fact]
    public void A_skill_that_took_over_a_removed_name_before_the_use_matches()
    {
        var old = SkillWithVersionsAt("brew", null, Monday);
        var tombstone = SkillTombstone.Deleted(old, 1, Monday.AddHours(1));
        var replacement = Skill.Create(Owner, "brew", Monday.AddHours(2), replacing: tombstone);
        PushAt(replacement, Monday.AddHours(2));

        var used = MatchOne(NamedUse.Once("brew", Monday.AddHours(3)), null, [replacement]);

        Assert.Equal(replacement.Id, used.SkillId);
        Assert.Equal(2, used.Version);
    }

    [Fact]
    public void A_skill_renamed_into_the_name_after_the_use_does_not_match()
    {
        var other = SkillWithVersionsAt("format", null, Monday);
        other.Rename(Owner, "lint", []);
        var renamedInto = SkillTombstone.Renamed(other, "format", 1, Monday.AddDays(1));

        var used = MatchOne(NamedUse.Once("lint", Monday.AddHours(1)), null, [other], [renamedInto]);

        Assert.Null(used.SkillId);
        Assert.False(used.Deleted);
    }

    private static void PushAt(Skill skill, DateTimeOffset at, Guid? from = null)
    {
        var file = SkillFileContent.Create(RelativePath.FromTrusted("SKILL.md"), Encoding.UTF8.GetBytes($"# {skill.Name} at {at:O}"));
        skill.PushVersion(Owner, SkillManifest.Empty, [file], at, pushedFrom: from);
    }

    // registry#96: a version records the machine it was pushed from, so the grace is the session's machine's alone.
    [Fact]
    public void A_version_another_machine_pushed_within_the_grace_does_not_count()
    {
        var use = Monday.AddHours(1);
        var deploy = SkillWithVersionsAt("deploy", null, Monday);
        PushAt(deploy, use.AddSeconds(30), OtherMachine);

        Assert.Equal(1, MatchOne(NamedUse.Once("deploy", use), null, [deploy]).Version);
    }

    [Fact]
    public void A_version_the_sessions_own_machine_pushed_within_the_grace_counts()
    {
        var use = Monday.AddHours(1);
        var deploy = SkillWithVersionsAt("deploy", null, Monday);
        PushAt(deploy, use.AddSeconds(30), ThisMachine);

        Assert.Equal(2, MatchOne(NamedUse.Once("deploy", use), null, [deploy]).Version);
    }

    // An older client sends no machine, which keeps the behaviour from before registry#96.
    [Fact]
    public void A_version_that_names_no_machine_pushed_within_the_grace_still_counts()
    {
        var use = Monday.AddHours(1);
        var deploy = SkillWithVersionsAt("deploy", null, Monday, use.AddSeconds(30));

        Assert.Equal(2, MatchOne(NamedUse.Once("deploy", use), null, [deploy]).Version);
    }

    [Fact]
    public void A_version_another_machine_pushed_before_the_use_counts()
    {
        var use = Monday.AddHours(1);
        var deploy = SkillWithVersionsAt("deploy", null, Monday);
        PushAt(deploy, use.AddMinutes(-5), OtherMachine);

        Assert.Equal(2, MatchOne(NamedUse.Once("deploy", use), null, [deploy]).Version);
    }

    [Fact]
    public void Results_are_earliest_first_used_first()
    {
        var matched = SessionSkills.Match(
            [NamedUse.Once("late", Monday.AddHours(2)), NamedUse.Once("untimed", null), NamedUse.Once("early", Monday)], null, ThisMachine, [], []);

        Assert.Equal(["early", "late", "untimed"], matched.Select(m => m.Name));
    }
}
