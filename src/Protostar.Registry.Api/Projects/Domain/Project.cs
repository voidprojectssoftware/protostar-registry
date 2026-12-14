using System.Security.Cryptography;
using System.Text;
using Protostar.Registry.Api.Common;

namespace Protostar.Registry.Api.Projects;

/// <summary>What a key attached to a project identifies.</summary>
public enum ProjectKeyKind
{
    /// <summary>A git repo, by the first-parent root commit of its default branch. Same on every machine and path.</summary>
    RootCommit,

    /// <summary>A normalised remote URL, attached by full clones so a shallow clone of the same repo can be matched.</summary>
    Remote,

    /// <summary>A folder on one machine (<c>&lt;machine id&gt;:&lt;path&gt;</c>), for directories with no better key.</summary>
    Folder,

    /// <summary>A folder on one machine the user linked to this project. Wins over every other key.</summary>
    Link,

    /// <summary>A harness's memory folder on one machine whose checkout nobody can place (<c>&lt;machine id&gt;:&lt;harness&gt;:&lt;folder name&gt;</c>), ADR 0008.</summary>
    /// <remarks>Only a stand-in carries one, and only until a push resolves the folder to its real project.</remarks>
    HarnessFolder,
}

/// <summary>A project: the one identity sessions, memory and search share for "the same project", on every machine.</summary>
/// <remarks>
/// <para>
/// A project has an opaque id, a short name a person chose (<see cref="Name"/>, ADR 0010), an origin it was seen by
/// (<see cref="Origin"/>, ADR 0002's display name), and owns the keys that resolve to it (<see cref="ProjectKey"/>). Each key
/// belongs to at most one of an owner's projects, and so does each name; the database enforces both across aggregates.
/// Transcripts reference a project by id. See ADR 0002.
/// </para>
/// </remarks>
public sealed class Project : AggregateRoot
{
    /// <summary>The longest origin kept.</summary>
    public const int MaxOriginLength = 500;

    private readonly List<ProjectKey> _keys = [];

    private Project()
    {
    }

    public Guid Id { get; private set; }

    public Guid OwnerId { get; private set; }

    /// <summary>The short name a person types for this project, unique among the owner's projects (ADR 0010).</summary>
    /// <remarks>
    /// A <see cref="ProjectName"/>'s value, so always lowercase. Only <see cref="Rename"/> changes it: a push never does. Matched
    /// only when a person types it, never to resolve a folder.
    /// </remarks>
    public string Name { get; private set; } = default!;

    /// <summary>Where the project was seen from: a normalised remote URL, or a folder name. Display only; latest seen wins (ADR 0002).</summary>
    public string Origin { get; private set; } = default!;

    public IReadOnlyList<ProjectKey> Keys => _keys;

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Creates a project named <paramref name="name"/>, seen from <paramref name="origin"/>.</summary>
    /// <remarks>The caller picks a name no other project of the owner's has (<see cref="ProjectName.FirstFree"/>).</remarks>
    public static Project Create(Guid ownerId, ProjectName name, string origin, DateTimeOffset now)
    {
        var project = new Project { Id = Guid.NewGuid(), OwnerId = ownerId, Name = name.Value, CreatedAt = now };
        project.SeeOrigin(origin, now);
        return project;
    }

    /// <summary>Attaches <paramref name="key"/> to this project, unless it already is. Returns whether it was added.</summary>
    /// <remarks>
    /// The caller checks the key is not attached to another of the owner's projects. Attaching a remote raises
    /// <see cref="ProjectRemoteAttached"/>, because shallow clones that were filed by folder can now be matched;
    /// attaching a link raises <see cref="FolderLinkChanged"/>, because the folder's transcripts move with it.
    /// </remarks>
    public bool Attach(ProjectKeyKind kind, string key, DateTimeOffset now)
    {
        if (_keys.Any(k => k.Kind == kind && k.Key == key))
            return false;

        _keys.Add(ProjectKey.Create(Id, OwnerId, kind, key, now));
        UpdatedAt = now;
        if (kind == ProjectKeyKind.Remote)
            RaiseDomainEvent(new ProjectRemoteAttached(OwnerId, Id, key));
        if (kind == ProjectKeyKind.Link)
            RaiseDomainEvent(new FolderLinkChanged(OwnerId, key));
        return true;
    }

    /// <summary>Records that <paramref name="replacementId"/> took over everything this stand-in held, before it is deleted.</summary>
    /// <remarks>Raises <see cref="ProjectReplaced"/>, so what refers to this project can follow it.</remarks>
    /// <exception cref="InvalidOperationException">This project is not a stand-in (<see cref="StandsOnlyForFolders"/>), or <paramref name="replacementId"/> is this project.</exception>
    public void ReplaceWith(Guid replacementId)
    {
        if (!StandsOnlyForFolders || replacementId == Id)
            throw new InvalidOperationException($"Project {Id} is not a stand-in that {replacementId} can replace.");
        RaiseDomainEvent(new ProjectReplaced(OwnerId, Id, replacementId));
    }

    /// <summary>Whether every key is a folder key or a harness folder key: nothing a git repo or the user attached, so an empty one can go.</summary>
    /// <remarks>A harness folder's stand-in (ADR 0008) counts, so its memory follows it to the project that replaces it.</remarks>
    public bool StandsOnlyForFolders => _keys.All(k => k.Kind is ProjectKeyKind.Folder or ProjectKeyKind.HarnessFolder);

    /// <summary>Whether every key is the folder <paramref name="folderKey"/>'s own (its machine-and-folder key or its link), so the project is that folder's alone.</summary>
    /// <remarks>
    /// True for a folder outside git that was never linked elsewhere, and for the project a fork is given when it
    /// is kept apart. False as soon as a root commit, a remote or another folder resolves to it. A project with no
    /// keys left counts as the folder's: nothing else can reach it.
    /// </remarks>
    public bool StandsOnlyFor(string folderKey) =>
        _keys.All(k => k.Key == folderKey && k.Kind is ProjectKeyKind.Folder or ProjectKeyKind.Link);

    /// <summary>Links the folder with key <paramref name="folderKey"/> to this project. Returns whether it changed.</summary>
    /// <remarks>The caller removes any link the folder has to another project first (<see cref="Unlink"/>).</remarks>
    public bool Link(string folderKey, DateTimeOffset now) => Attach(ProjectKeyKind.Link, folderKey, now);

    /// <summary>Removes the link from the folder with key <paramref name="folderKey"/>. Returns whether there was one.</summary>
    public bool Unlink(string folderKey, DateTimeOffset now)
    {
        var removed = _keys.RemoveAll(k => k.Kind == ProjectKeyKind.Link && k.Key == folderKey) > 0;
        if (removed)
        {
            UpdatedAt = now;
            RaiseDomainEvent(new FolderLinkChanged(OwnerId, folderKey));
        }

        return removed;
    }

    /// <summary>Records where the project was seen from now. Latest seen wins (ADR 0002); the name stays.</summary>
    public void SeeOrigin(string origin, DateTimeOffset now)
    {
        var trimmed = string.IsNullOrWhiteSpace(origin) ? "unnamed" : origin.Trim();
        trimmed = trimmed.Length <= MaxOriginLength ? trimmed : trimmed[..MaxOriginLength];
        if (trimmed == Origin)
            return;
        Origin = trimmed;
        UpdatedAt = now;
    }

    /// <summary>Gives the project the name <paramref name="name"/>. Returns whether it changed.</summary>
    /// <remarks>The caller checks no other project of the owner's has it; the unique index refuses it if one does meanwhile.</remarks>
    public bool Rename(ProjectName name, DateTimeOffset now)
    {
        if (name.Value == Name)
            return false;
        Name = name.Value;
        UpdatedAt = now;
        return true;
    }
}

/// <summary>One key that resolves to a project.</summary>
public sealed class ProjectKey
{
    /// <summary>The longest key: a machine id, a colon and a 2000-character path, with room to spare.</summary>
    public const int MaxLength = 2100;

    private ProjectKey()
    {
    }

    public Guid Id { get; private set; }

    public Guid ProjectId { get; private set; }

    /// <summary>The project's owner, carried so a key can be unique per owner.</summary>
    public Guid OwnerId { get; private set; }

    public ProjectKeyKind Kind { get; private set; }

    /// <summary>A commit hash, a normalised remote, <c>&lt;machine id&gt;:&lt;path&gt;</c> or <c>&lt;machine id&gt;:&lt;harness&gt;:&lt;folder name&gt;</c>, by <see cref="Kind"/>.</summary>
    public string Key { get; private set; } = default!;

    public DateTimeOffset CreatedAt { get; private set; }

    internal static ProjectKey Create(Guid projectId, Guid ownerId, ProjectKeyKind kind, string key, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(key) || key.Length > MaxLength)
            throw new ArgumentException($"A project key must be 1 to {MaxLength} characters.", nameof(key));
        return new ProjectKey { Id = NewId(kind, key), ProjectId = projectId, OwnerId = ownerId, Kind = kind, Key = key, CreatedAt = now };
    }

    /// <summary>A new id whose sort order is fixed by <paramref name="kind"/> and <paramref name="key"/>: a hash of them, then random bytes.</summary>
    /// <remarks>
    /// EF inserts the rows of one table in primary key order. With wholly random ids, two requests attaching the
    /// same keys to a new project inserted them in different orders, each held one key's unique index entry and
    /// waited for the other's, and Postgres broke the deadlock (registry#48). With the hash first, every request
    /// inserts the same keys in the same order, so the later one waits for the first and then loses the race
    /// on the unique index, which <see cref="ProjectService.ResolveAsync"/> handles. The random half keeps ids
    /// unique when a key is detached and attached again, possibly in one save.
    /// </remarks>
    private static Guid NewId(ProjectKeyKind kind, string key)
    {
        Span<byte> id = stackalloc byte[16];
        SHA256.HashData(Encoding.UTF8.GetBytes($"{kind}:{key}")).AsSpan(0, 8).CopyTo(id);
        RandomNumberGenerator.Fill(id[8..]);
        return new Guid(id);
    }
}
