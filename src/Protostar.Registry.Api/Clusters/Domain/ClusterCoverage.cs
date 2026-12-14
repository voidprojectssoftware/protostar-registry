namespace Protostar.Registry.Api.Clusters;

/// <summary>A skill or agent of the owner's, as a cluster's coverage is worked out over it.</summary>
/// <param name="Kind"><see cref="ClusterItemKind.Skill"/> or <see cref="ClusterItemKind.Agent"/>.</param>
/// <param name="Id">The item's id.</param>
/// <param name="Name">Its current name.</param>
/// <param name="ProjectId">Its project; <c>null</c> for a personal (global) one.</param>
public sealed record CoverableItem(ClusterItemKind Kind, Guid Id, string Name, Guid? ProjectId);

/// <summary>Why a cluster covers an item.</summary>
public enum CoverageReason
{
    /// <summary>The item is a member itself: a personal skill or agent added by name.</summary>
    Member,

    /// <summary>The item belongs to a project that is a member.</summary>
    Project,
}

/// <summary>One item a cluster covers, and why.</summary>
public sealed record CoveredItem(CoverableItem Item, CoverageReason Via);

/// <summary>Decides which skills and agents a cluster covers (registry#133, ADR 0005).</summary>
/// <remarks>
/// <para>
/// A cluster covers its personal skills and agents, each a member by id, and every skill and agent of each member project,
/// whatever it is called and including ones made after the project joined. A project's skill or agent is never a member on
/// its own (<c>cluster-item-in-project</c>), so it is covered only through its project. Memory and sessions are a project's
/// too, so <see cref="Cluster.Members"/>' projects cover them; the configuration is the one a cluster carries.
/// </para>
/// <para>
/// It was the CLI's (<c>ClusterFilter</c>), matched to local items by name because cluster lists carried no ids; the registry
/// answers by id so every client covers the same items. Which local copies a machine leaves alone stays the machine's choice.
/// </para>
/// </remarks>
public static class ClusterCoverage
{
    /// <summary>The items of <paramref name="items"/> that <paramref name="cluster"/> covers, in the order given.</summary>
    public static IReadOnlyList<CoveredItem> Of(Cluster cluster, IEnumerable<CoverableItem> items)
    {
        var projects = cluster.Members.Where(m => m.ProjectId is not null).Select(m => m.ProjectId!.Value).ToHashSet();
        var covered = new List<CoveredItem>();
        foreach (var item in items)
        {
            if (item.ProjectId is { } project)
            {
                if (projects.Contains(project))
                    covered.Add(new CoveredItem(item, CoverageReason.Project));
            }
            else if (cluster.Contains(item.Id))
            {
                covered.Add(new CoveredItem(item, CoverageReason.Member));
            }
        }

        return covered;
    }
}
