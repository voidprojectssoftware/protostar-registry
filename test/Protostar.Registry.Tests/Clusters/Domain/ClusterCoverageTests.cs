using Protostar.Registry.Api.Clusters;

namespace Protostar.Registry.Tests.Clusters.Domain;

/// <summary>Contract tests for <see cref="ClusterCoverage"/>: which skills and agents a cluster covers (registry#133).</summary>
public sealed class ClusterCoverageTests
{
    private static readonly Guid Web = Guid.NewGuid();
    private static readonly Guid Api = Guid.NewGuid();

    private static CoverableItem Personal(ClusterItemKind kind, string name) => new(kind, Guid.NewGuid(), name, null);

    private static CoverableItem OfProject(ClusterItemKind kind, string name, Guid project) => new(kind, Guid.NewGuid(), name, project);

    [Fact]
    public void A_personal_skill_or_agent_is_covered_only_when_it_is_a_member_itself()
    {
        var tidy = Personal(ClusterItemKind.Skill, "tidy");
        var reviewer = Personal(ClusterItemKind.Agent, "reviewer");
        var other = Personal(ClusterItemKind.Skill, "other");
        var cluster = Cluster.Create(Guid.NewGuid(), "work", DateTimeOffset.UtcNow);
        cluster.Add(ClusterItemKind.Skill, tidy.Id);
        cluster.Add(ClusterItemKind.Agent, reviewer.Id);

        var covered = ClusterCoverage.Of(cluster, [tidy, other, reviewer]);

        Assert.Equal([new CoveredItem(tidy, CoverageReason.Member), new CoveredItem(reviewer, CoverageReason.Member)], covered);
    }

    [Fact]
    public void Every_skill_and_agent_of_a_member_project_is_covered_through_it()
    {
        var webSkill = OfProject(ClusterItemKind.Skill, "deploy", Web);
        var webAgent = OfProject(ClusterItemKind.Agent, "tester", Web);
        var apiSkill = OfProject(ClusterItemKind.Skill, "deploy", Api);
        var cluster = Cluster.Create(Guid.NewGuid(), "work", DateTimeOffset.UtcNow);
        cluster.Add(ClusterItemKind.Project, Web);

        var covered = ClusterCoverage.Of(cluster, [webSkill, apiSkill, webAgent]);

        Assert.Equal([new CoveredItem(webSkill, CoverageReason.Project), new CoveredItem(webAgent, CoverageReason.Project)], covered);
    }

    [Fact]
    public void A_project_s_item_is_not_covered_by_its_own_id_being_in_the_cluster()
    {
        var apiSkill = OfProject(ClusterItemKind.Skill, "deploy", Api);
        var cluster = Cluster.Create(Guid.NewGuid(), "work", DateTimeOffset.UtcNow);
        cluster.Add(ClusterItemKind.Skill, apiSkill.Id);

        Assert.Empty(ClusterCoverage.Of(cluster, [apiSkill]));
    }

    [Fact]
    public void An_empty_cluster_covers_nothing() =>
        Assert.Empty(ClusterCoverage.Of(Cluster.Create(Guid.NewGuid(), "empty", DateTimeOffset.UtcNow), [Personal(ClusterItemKind.Skill, "tidy")]));
}
