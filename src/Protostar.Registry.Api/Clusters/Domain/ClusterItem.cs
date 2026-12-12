namespace Protostar.Registry.Api.Clusters;

/// <summary>What a member of a cluster can be.</summary>
public enum ClusterItemKind
{
    /// <summary>A personal skill.</summary>
    Skill,

    /// <summary>A personal agent.</summary>
    Agent,

    /// <summary>A project, which brings its skills, agents and memory.</summary>
    Project,
}

/// <summary>Something the user has that can be a member of a cluster, under its current name.</summary>
public sealed record ClusterItem(ClusterItemKind Kind, Guid Id, string Name);

/// <summary>How a request names an item: a name, and a kind when the name alone is not enough.</summary>
public sealed record ClusterItemReference(ClusterItemKind? Kind, string Name)
{
    /// <summary>Whether this could mean <paramref name="item"/>.</summary>
    /// <remarks>
    /// Skills and agents by their exact name. A project by its id or its name ignoring case, as <c>project link</c> takes it.
    /// </remarks>
    public bool Matches(ClusterItem item) =>
        (Kind is null || Kind == item.Kind) &&
        (item.Kind == ClusterItemKind.Project
            ? string.Equals(Name, item.Name, StringComparison.OrdinalIgnoreCase) || Guid.TryParse(Name, out var id) && id == item.Id
            : Name == item.Name);
}
