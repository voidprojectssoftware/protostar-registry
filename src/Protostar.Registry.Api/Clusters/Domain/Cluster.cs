using Protostar.Registry.Api.Common;

namespace Protostar.Registry.Api.Clusters;

/// <summary>A named group of one user's skills, agents and projects, to deliver together (ADR 0005).</summary>
/// <remarks>
/// Holds references by id, never copies, versions or names. A member that is renamed stays, and the database removes a
/// deleted one (<see cref="ClusterMemberConfiguration"/>).
/// </remarks>
public sealed class Cluster
{
    private readonly List<ClusterMember> _members = [];

    private Cluster()
    {
    }

    public Guid Id { get; private set; }

    public Guid OwnerId { get; private set; }

    public string Name { get; private set; } = default!;

    public DateTimeOffset CreatedAt { get; private set; }

    public IReadOnlyList<ClusterMember> Members => _members;

    /// <summary>Creates an empty cluster.</summary>
    /// <exception cref="ArgumentException">The name is not allowed; see <see cref="NameProblem"/>.</exception>
    public static Cluster Create(Guid ownerId, string name, DateTimeOffset now)
    {
        var cluster = new Cluster { Id = Guid.NewGuid(), OwnerId = ownerId, CreatedAt = now };
        cluster.Rename(name);
        return cluster;
    }

    /// <summary>Changes the name. The members stay.</summary>
    /// <exception cref="ArgumentException">The name is not allowed; see <see cref="NameProblem"/>.</exception>
    public void Rename(string name)
    {
        if (NameProblem(name) is { } problem)
            throw new ArgumentException(problem, nameof(name));
        Name = name;
    }

    /// <summary>Why <paramref name="name"/> cannot name a cluster, or <c>null</c> when it can.</summary>
    /// <remarks><c>all</c> is refused because <c>protostar sync --all</c> means the opposite of one cluster.</remarks>
    public static string? NameProblem(string? name) =>
        !PlainName.IsValid(name) ? $"A cluster's name is {PlainName.Rule}."
        : string.Equals(name, "all", StringComparison.OrdinalIgnoreCase) ? "A cluster cannot be named 'all': it would be confused with everything you have."
        : null;

    /// <summary>Whether the item with that id is a member.</summary>
    public bool Contains(Guid itemId) => _members.Any(m => m.ItemId == itemId);

    /// <summary>Adds an item of the owner's. Returns whether it was not a member yet.</summary>
    /// <remarks>The caller checks that the item is the owner's, and that a skill or agent is a personal one.</remarks>
    public bool Add(ClusterItemKind kind, Guid itemId)
    {
        if (Contains(itemId))
            return false;
        _members.Add(new ClusterMember(Id, kind, itemId));
        return true;
    }

    /// <summary>Removes an item. Returns whether it was a member.</summary>
    public bool Remove(Guid itemId) => _members.RemoveAll(m => m.ItemId == itemId) > 0;
}

/// <summary>One member of a cluster: a reference to a skill, an agent or a project.</summary>
/// <remarks>Exactly one of the three references is set, and <see cref="ItemId"/> repeats it as part of the key.</remarks>
public sealed class ClusterMember
{
    private ClusterMember()
    {
    }

    internal ClusterMember(Guid clusterId, ClusterItemKind kind, Guid itemId)
    {
        ClusterId = clusterId;
        ItemId = itemId;
        switch (kind)
        {
            case ClusterItemKind.Skill:
                SkillId = itemId;
                break;
            case ClusterItemKind.Agent:
                AgentId = itemId;
                break;
            case ClusterItemKind.Project:
                ProjectId = itemId;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    public Guid ClusterId { get; private set; }

    /// <summary>The id of the skill, agent or project.</summary>
    public Guid ItemId { get; private set; }

    public Guid? SkillId { get; private set; }

    public Guid? AgentId { get; private set; }

    public Guid? ProjectId { get; private set; }
}
