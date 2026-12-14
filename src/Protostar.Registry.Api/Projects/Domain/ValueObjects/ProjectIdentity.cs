namespace Protostar.Registry.Api.Projects;

/// <summary>The keys and display name a working directory on one machine is resolved by, derived from its <see cref="ProjectFacts"/>.</summary>
/// <remarks>
/// <para>
/// This is where ADR 0002's rule lives on the registry side. A git checkout is identified by its root commit
/// (<see cref="RootCommit"/>), unless it is a shallow clone, which can only be matched by a remote some full
/// clone already attached (<see cref="Remotes"/>). Anything else is identified by its machine and folder
/// (<see cref="FolderKey"/>). For a git checkout the folder is the main worktree, so every worktree of a repo
/// on a machine has the same folder; for any other directory it is the nearest existing folder.
/// </para>
/// <para>
/// The origin (<see cref="Name"/>) is the normalised remote (<c>origin</c> first), or else the folder's last segment; a project's short name starts from it (<see cref="DefaultName"/>, ADR 0010).
/// </para>
/// </remarks>
public sealed record ProjectIdentity
{
    private ProjectIdentity()
    {
    }

    /// <summary>The first-parent root commit of the default branch; <c>null</c> for a shallow clone or a non-git folder.</summary>
    public string? RootCommit { get; private init; }

    /// <summary>Every root reachable from <c>HEAD</c>, for keeping a checkout on its project when its first-parent root moves.</summary>
    public IReadOnlyList<string> Roots { get; private init; } = [];

    /// <summary>Normalised remotes, <c>origin</c> first, without duplicates.</summary>
    public IReadOnlyList<string> Remotes { get; private init; } = [];

    /// <summary>Whether this is a git checkout whose root commit cannot be trusted, so only <see cref="Remotes"/> can match it.</summary>
    public bool Shallow { get; private init; }

    /// <summary>The folder the directory belongs to on its machine: the main worktree for git, else the directory itself.</summary>
    public string Folder { get; private init; } = "";

    /// <summary><c>&lt;machine id&gt;:&lt;folder&gt;</c>, the key for a project that has no better one.</summary>
    public string FolderKey { get; private init; } = "";

    /// <summary>The path within the repo, or <c>null</c> at its top or outside git.</summary>
    public string? Subpath { get; private init; }

    /// <summary>Where a project found or created from this identity is seen from: its <see cref="Project.Origin"/>.</summary>
    public string Name { get; private init; } = "";

    /// <summary>The short name a project created from this identity starts from, before it is made unique (ADR 0010).</summary>
    public ProjectName DefaultName => HarnessFolderKey is null ? ProjectName.DefaultFor(Name) : ProjectName.DefaultForStandIn(Folder);

    /// <summary>The identity of a directory a client described with git facts.</summary>
    public static ProjectIdentity From(Guid machineId, ProjectFacts facts)
    {
        var folder = facts.IsGit ? facts.MainWorktree ?? facts.TopLevel ?? facts.Directory : facts.Directory;
        var remotes = facts.IsGit
            ? facts.Remotes
                .OrderBy(r => r.Name == "origin" ? 0 : 1)
                .Select(r => RemoteUrl.Normalise(r.Url))
                .Where(r => r.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList()
            : [];

        return new ProjectIdentity
        {
            RootCommit = facts.TrustedRootCommit,
            Roots = facts.Shallow ? [] : facts.Roots,
            Remotes = remotes,
            Shallow = facts.IsGit && facts.TrustedRootCommit is null,
            Folder = folder,
            FolderKey = FolderKeyFor(machineId, folder),
            Subpath = string.IsNullOrEmpty(facts.Subpath) ? null : facts.Subpath.TrimEnd('/', '\\'),
            Name = remotes.FirstOrDefault() ?? LastSegment(folder),
        };
    }

    /// <summary>The key of a harness memory folder nobody can place, for its stand-in project (ADR 0008); <c>null</c> for any directory.</summary>
    /// <remarks>An identity with it matches by it alone: no link, root commit or folder key can apply to a folder with no known path.</remarks>
    public string? HarnessFolderKey { get; private init; }

    /// <summary>The identity of a harness memory folder on <paramref name="machineId"/> whose checkout nobody can place (ADR 0008).</summary>
    /// <remarks>
    /// <see cref="Folder"/> is the folder's name as the harness wrote it, which is what a memory copy is filed by until the
    /// folder is placed. <see cref="FolderKey"/> is empty: there is no directory to link.
    /// </remarks>
    public static ProjectIdentity ForHarnessFolder(Guid machineId, HarnessFolder folder) => new()
    {
        HarnessFolderKey = folder.KeyOn(machineId),
        Folder = folder.Name,
        Name = folder.DisplayName,
    };

    /// <summary>The identity of a working directory known only by its path, as for transcripts backed up before clients sent facts.</summary>
    public static ProjectIdentity FromFolder(Guid machineId, string folder) => new()
    {
        Folder = folder,
        FolderKey = FolderKeyFor(machineId, folder),
        Name = LastSegment(folder),
    };

    /// <summary>The folder key for <paramref name="folder"/> on <paramref name="machineId"/>.</summary>
    /// <remarks>Paths are compared exactly as recorded, case included.</remarks>
    public static string FolderKeyFor(Guid machineId, string folder) => $"{machineId}:{folder}";

    /// <summary>Splits a key made by <see cref="FolderKeyFor"/> back into its machine and folder.</summary>
    public static bool TryParseFolderKey(string key, out Guid machineId, out string folder)
    {
        folder = "";
        var colon = key.IndexOf(':');
        if (colon < 0 || !Guid.TryParse(key.AsSpan(0, colon), out machineId))
        {
            machineId = Guid.Empty;
            return false;
        }

        folder = key[(colon + 1)..];
        return true;
    }

    /// <summary>The last segment of a path, for names and suggestions.</summary>
    internal static string LastSegmentOf(string path) => LastSegment(path);

    private static string LastSegment(string path) =>
        path.TrimEnd('/', '\\').Split('/', '\\').LastOrDefault(s => s.Length > 0) ?? path;
}
