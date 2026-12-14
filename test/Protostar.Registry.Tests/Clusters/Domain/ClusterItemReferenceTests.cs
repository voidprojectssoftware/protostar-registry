using Protostar.Registry.Api.Clusters;

namespace Protostar.Registry.Tests.Clusters.Domain;

public sealed class ClusterItemReferenceTests
{
    private static ClusterItem Item(ClusterItemKind kind, string name) => new(kind, Guid.NewGuid(), name);

    [Fact]
    public void A_name_without_a_kind_fits_every_kind_of_that_name()
    {
        var reference = new ClusterItemReference(null, "reviewer");

        Assert.All(Enum.GetValues<ClusterItemKind>(), kind => Assert.True(reference.Matches(Item(kind, "reviewer"))));
        Assert.False(reference.Matches(Item(ClusterItemKind.Skill, "reviewer-2")));
    }

    [Fact]
    public void A_kind_fits_only_that_kind()
    {
        var reference = new ClusterItemReference(ClusterItemKind.Agent, "reviewer");

        Assert.True(reference.Matches(Item(ClusterItemKind.Agent, "reviewer")));
        Assert.False(reference.Matches(Item(ClusterItemKind.Skill, "reviewer")));
    }

    [Fact]
    public void Case_matters_for_skills_and_agents_and_not_for_projects()
    {
        var reference = new ClusterItemReference(null, "Demo");

        Assert.False(reference.Matches(Item(ClusterItemKind.Skill, "demo")));
        Assert.False(reference.Matches(Item(ClusterItemKind.Agent, "demo")));
        Assert.False(reference.Matches(Item(ClusterItemKind.Configuration, "demo")));
        Assert.True(reference.Matches(Item(ClusterItemKind.Project, "demo")));
    }

    [Fact]
    public void Only_a_project_and_a_configuration_answer_to_their_id()
    {
        var (project, skill) = (Item(ClusterItemKind.Project, "demo"), Item(ClusterItemKind.Skill, "demo"));
        var (configuration, agent) = (Item(ClusterItemKind.Configuration, "demo"), Item(ClusterItemKind.Agent, "demo"));

        Assert.True(new ClusterItemReference(null, project.Id.ToString()).Matches(project));
        Assert.True(new ClusterItemReference(null, configuration.Id.ToString()).Matches(configuration));
        Assert.False(new ClusterItemReference(null, agent.Id.ToString()).Matches(agent));
        Assert.False(new ClusterItemReference(null, skill.Id.ToString()).Matches(skill));
    }
}
