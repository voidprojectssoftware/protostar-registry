using Protostar.Registry.Api.Clusters;

namespace Protostar.Registry.Tests.Clusters.Domain;

public sealed class ClusterTests
{
    private static Cluster Create(string name = "laptop") => Cluster.Create(Guid.NewGuid(), name, DateTimeOffset.UnixEpoch);

    [Theory]
    [InlineData("laptop")]
    [InlineData("9-lives_v1.2")]
    [InlineData("allow")]
    public void A_plain_name_is_allowed(string name) => Assert.Equal(name, Create(name).Name);

    [Theory]
    [InlineData("")]
    [InlineData("--all")]
    [InlineData("-y")]
    [InlineData(".hidden")]
    [InlineData("two words")]
    [InlineData("a/b")]
    [InlineData("skill:x")]
    [InlineData("all")]
    [InlineData("All")]
    public void A_name_that_needs_quoting_or_looks_like_an_option_is_refused(string name)
    {
        Assert.NotNull(Cluster.NameProblem(name));
        Assert.Throws<ArgumentException>(() => Create(name));
        Assert.Throws<ArgumentException>(() => Create().Rename(name));
    }

    [Fact]
    public void A_name_is_at_most_64_characters()
    {
        Assert.Null(Cluster.NameProblem(new string('a', 64)));
        Assert.NotNull(Cluster.NameProblem(new string('a', 65)));
    }

    [Fact]
    public void Adding_and_removing_say_whether_anything_changed()
    {
        var (cluster, item) = (Create(), Guid.NewGuid());

        Assert.False(cluster.Remove(item));
        Assert.True(cluster.Add(ClusterItemKind.Skill, item));
        Assert.False(cluster.Add(ClusterItemKind.Skill, item));
        Assert.True(cluster.Contains(item));
        Assert.True(cluster.Remove(item));
        Assert.Empty(cluster.Members);
    }

    [Theory]
    [InlineData(ClusterItemKind.Skill)]
    [InlineData(ClusterItemKind.Agent)]
    [InlineData(ClusterItemKind.Project)]
    public void A_member_references_one_item_of_its_kind(ClusterItemKind kind)
    {
        var (cluster, item) = (Create(), Guid.NewGuid());

        cluster.Add(kind, item);

        var member = Assert.Single(cluster.Members);
        Assert.Equal(item, member.ItemId);
        Assert.Equal(kind == ClusterItemKind.Skill ? item : null, member.SkillId);
        Assert.Equal(kind == ClusterItemKind.Agent ? item : null, member.AgentId);
        Assert.Equal(kind == ClusterItemKind.Project ? item : null, member.ProjectId);
    }

    [Fact]
    public void Renaming_keeps_the_id_and_the_members()
    {
        var cluster = Create();
        var id = cluster.Id;
        cluster.Add(ClusterItemKind.Agent, Guid.NewGuid());

        cluster.Rename("desktop");

        Assert.Equal(("desktop", id, 1), (cluster.Name, cluster.Id, cluster.Members.Count));
    }
}
