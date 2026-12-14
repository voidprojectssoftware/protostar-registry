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

    /// <summary>A named configuration, applied by <c>protostar sync</c> after a preview; a cluster carries at most one (ADR 0004).</summary>
    Configuration,
}

/// <summary>Something the user has that can be a member of a cluster, under its current name.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Id">The skill's, agent's or project's id.</param>
/// <param name="Name">Its name now.</param>
/// <param name="Origin">A project's origin (ADR 0010): where it was seen from. <c>null</c> for a skill, an agent or a configuration.</param>
public sealed record ClusterItem(ClusterItemKind Kind, Guid Id, string Name, string? Origin = null);

/// <summary>How a request names an item: a name, and a kind when the name alone is not enough.</summary>
public sealed record ClusterItemReference(ClusterItemKind? Kind, string Name)
{
    /// <summary>Whether this could mean <paramref name="item"/>.</summary>
    /// <remarks>
    /// Skills, agents and configurations by their exact name. A project by its id or its name ignoring case, as <c>projects link</c>
    /// takes it. A configuration by its id too, since two harnesses can each have one of the same name.
    /// </remarks>
    public bool Matches(ClusterItem item) =>
        (Kind is null || Kind == item.Kind) &&
        (item.Kind == ClusterItemKind.Project
            ? string.Equals(Name, item.Name, StringComparison.OrdinalIgnoreCase) || IsId(item)
            : Name == item.Name || item.Kind == ClusterItemKind.Configuration && IsId(item));

    /// <summary>The items among <paramref name="items"/> this means: those it <see cref="Matches"/>, else the projects whose whole origin it is.</summary>
    /// <remarks>
    /// The origin is how a project was typed before it had a name (ADR 0010), so it still works, but only when nothing answers
    /// to the text by name: a name is never shadowed by another project's origin.
    /// </remarks>
    public IReadOnlyList<ClusterItem> Pick(IEnumerable<ClusterItem> items)
    {
        var all = items.ToList();
        var matches = all.Where(Matches).ToList();
        return matches.Count > 0 || Kind is not (null or ClusterItemKind.Project)
            ? matches
            : all.Where(i => i.Kind == ClusterItemKind.Project && string.Equals(Name, i.Origin, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private bool IsId(ClusterItem item) => Guid.TryParse(Name, out var id) && id == item.Id;
}
