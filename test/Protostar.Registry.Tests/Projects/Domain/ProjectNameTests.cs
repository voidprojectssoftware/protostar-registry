using Protostar.Registry.Api.Projects;
using Xunit;

namespace Protostar.Registry.Tests.Projects.Domain;

/// <summary>Contract tests for <see cref="ProjectName"/>: the rule, the defaults and how a taken name is made unique (ADR 0010).</summary>
public sealed class ProjectNameTests
{
    [Theory]
    [InlineData("protostar-cli", "protostar-cli")]
    [InlineData("  Protostar-CLI ", "protostar-cli")]
    [InlineData("a", "a")]
    [InlineData("v1.2_rc-3", "v1.2_rc-3")]
    [InlineData("0day", "0day")]
    public void A_name_that_follows_the_rule_is_kept_in_lowercase(string typed, string stored)
    {
        Assert.True(ProjectName.TryCreate(typed, out var name));
        Assert.Equal(stored, name.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-flag")]
    [InlineData(".hidden")]
    [InlineData("_x")]
    [InlineData("has space")]
    [InlineData("a/b")]
    [InlineData("café")]
    [InlineData("3f2504e0-4f89-11d3-9a0c-0305e82c3301")]
    [InlineData("3F2504E04F8911D39A0C0305E82C3301")]
    public void A_name_that_breaks_the_rule_or_reads_as_an_id_is_refused(string? typed)
    {
        Assert.False(ProjectName.TryCreate(typed, out _));
    }

    [Fact]
    public void Sixty_four_characters_is_the_longest_name()
    {
        Assert.True(ProjectName.TryCreate(new string('a', 64), out _));
        Assert.False(ProjectName.TryCreate(new string('a', 65), out _));
    }

    [Theory]
    [InlineData("github.com/voidprojectssoftware/protostar-cli", "protostar-cli")]
    [InlineData("/home/blake/source/repos/void-projects/protostar", "protostar")]
    [InlineData(@"C:\Users\Blake\source\repos\Protostar\", "protostar")]
    [InlineData("protostar", "protostar")]
    [InlineData("github.com/acme/widget (/home/me/widget-fork)", "widget-fork")]
    [InlineData("/srv/My Project (old)", "my-project-old")]
    [InlineData("/srv/__init__", "init")]
    [InlineData("/srv/café", "caf")]
    [InlineData("/srv/!!!", "project")]
    [InlineData("///", "project")]
    [InlineData("/tmp/3f2504e0-4f89-11d3-9a0c-0305e82c3301", "project-3f2504e0-4f89-11d3-9a0c-0305e82c3301")]
    public void A_default_is_the_last_segment_of_the_origin_made_a_name(string origin, string expected)
    {
        Assert.Equal(expected, ProjectName.DefaultFor(origin).Value);
    }

    [Fact]
    public void A_long_default_is_cut_to_the_limit_without_a_trailing_separator()
    {
        var name = ProjectName.DefaultFor("/srv/" + new string('a', 63) + "-tail").Value;

        Assert.Equal(new string('a', 63), name);
    }

    [Theory]
    [InlineData("-home-me-src-zoe", "zoe-unplaced")]
    [InlineData("-home-me-src-my-repo", "repo-unplaced")]
    [InlineData("C--Users-Blake-Notes-", "notes-unplaced")]
    [InlineData("---", "project-unplaced")]
    public void A_stand_in_default_is_the_part_after_the_last_dash_marked_unplaced(string folder, string expected)
    {
        Assert.Equal(expected, ProjectName.DefaultForStandIn(folder).Value);
    }

    [Fact]
    public void Every_default_follows_the_rule()
    {
        foreach (var origin in new[] { "/srv/" + new string('x', 200), "/a/B-C", "/tmp/0123456789abcdef0123456789abcdef", "" })
            Assert.True(ProjectName.TryCreate(ProjectName.DefaultFor(origin).Value, out _), origin);
        Assert.True(ProjectName.TryCreate(ProjectName.DefaultForStandIn("-" + new string('z', 200)).Value, out _));
    }

    [Fact]
    public void A_taken_name_gets_the_first_free_number_from_two()
    {
        var name = ProjectName.DefaultFor("protostar");

        Assert.Equal("protostar", name.FirstFree(new HashSet<string>()).Value);
        Assert.Equal("protostar-2", name.FirstFree(new HashSet<string> { "protostar" }).Value);
        Assert.Equal("protostar-4", name.FirstFree(new HashSet<string> { "protostar", "protostar-2", "protostar-3" }).Value);
    }

    [Fact]
    public void A_number_on_a_full_length_name_shortens_the_name_not_the_number()
    {
        var name = ProjectName.DefaultFor("/srv/" + new string('a', 62) + "-b");
        Assert.Equal(64, name.Value.Length);

        var free = name.FirstFree(new HashSet<string> { name.Value }).Value;

        Assert.Equal(new string('a', 62) + "-2", free);
        Assert.Equal(64, free.Length);
    }

    [Theory]
    [InlineData("tools", true)]
    [InlineData("tools-2", true)]
    [InlineData("tools-17", true)]
    [InlineData("tools-1", false)]
    [InlineData("tools-02", false)]
    [InlineData("tools-x", false)]
    [InlineData("my-tools", false)]
    [InlineData("tools-2-2", false)]
    public void A_name_is_known_as_the_default_or_one_of_its_numbered_forms(string name, bool expected)
    {
        Assert.Equal(expected, ProjectName.DefaultFor("github.com/acme/tools").IsOrNumbers(name));
    }
}
