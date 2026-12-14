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
    [InlineData(ClusterItemKind.Configuration)]
    public void A_member_references_one_item_of_its_kind(ClusterItemKind kind)
    {
        var (cluster, item) = (Create(), Guid.NewGuid());

        cluster.Add(kind, item);

        var member = Assert.Single(cluster.Members);
        Assert.Equal(item, member.ItemId);
        Assert.Equal(kind == ClusterItemKind.Skill ? item : null, member.SkillId);
        Assert.Equal(kind == ClusterItemKind.Agent ? item : null, member.AgentId);
        Assert.Equal(kind == ClusterItemKind.Project ? item : null, member.ProjectId);
        Assert.Equal(kind == ClusterItemKind.Configuration ? item : null, member.ConfigurationId);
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

public sealed class ClusterConfigurationTests
{
    private static Cluster Create() => Cluster.Create(Guid.NewGuid(), "containers", DateTimeOffset.UnixEpoch);

    [Fact]
    public void An_empty_cluster_carries_no_configuration_and_takes_one()
    {
        var (cluster, global) = (Create(), Guid.NewGuid());

        Assert.Null(cluster.ConfigurationId);
        Assert.Null(cluster.ConfigurationTaken(ClusterItemKind.Configuration, global));
        Assert.True(cluster.Add(ClusterItemKind.Configuration, global));
        Assert.Equal(global, cluster.ConfigurationId);
    }

    [Fact]
    public void A_second_configuration_is_kept_out_naming_the_one_it_carries()
    {
        var (cluster, global, work) = (Create(), Guid.NewGuid(), Guid.NewGuid());
        cluster.Add(ClusterItemKind.Configuration, global);

        Assert.Equal(global, cluster.ConfigurationTaken(ClusterItemKind.Configuration, work));
        Assert.Throws<ClusterConfigurationTakenException>(() => cluster.Add(ClusterItemKind.Configuration, work));
        Assert.Equal(global, Assert.Single(cluster.Members).ItemId);
    }

    [Fact]
    public void Adding_the_configuration_it_carries_again_changes_nothing()
    {
        var (cluster, global) = (Create(), Guid.NewGuid());
        cluster.Add(ClusterItemKind.Configuration, global);

        Assert.Null(cluster.ConfigurationTaken(ClusterItemKind.Configuration, global));
        Assert.False(cluster.Add(ClusterItemKind.Configuration, global));
    }

    [Theory]
    [InlineData(ClusterItemKind.Skill)]
    [InlineData(ClusterItemKind.Agent)]
    [InlineData(ClusterItemKind.Project)]
    public void Other_kinds_join_a_cluster_that_carries_a_configuration(ClusterItemKind kind)
    {
        var cluster = Create();
        cluster.Add(ClusterItemKind.Configuration, Guid.NewGuid());

        Assert.True(cluster.Add(kind, Guid.NewGuid()));
    }

    [Fact]
    public void Removing_the_configuration_makes_room_for_another()
    {
        var (cluster, global, work) = (Create(), Guid.NewGuid(), Guid.NewGuid());
        cluster.Add(ClusterItemKind.Configuration, global);

        cluster.Remove(global);

        Assert.Null(cluster.ConfigurationId);
        Assert.True(cluster.Add(ClusterItemKind.Configuration, work));
    }
}
