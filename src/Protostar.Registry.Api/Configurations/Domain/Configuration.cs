using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Configurations;

/// <summary>A named configuration: a harness setup that belongs to no machine, kept as a line of versions (ADR 0004).</summary>
/// <remarks>
/// <para>
/// Identified by (creator, harness, name), such as <c>global</c>. It is written by <c>config create</c> and <c>config edit</c>,
/// from a copy of a machine's snapshot or from a document a person or an agent wrote, and applied to any machine by
/// <c>config pull NAME</c>. Unlike a <see cref="MachineSnapshot"/>, which only its machine writes, anyone holding the
/// creator's credentials may write it from anywhere, so every push names the version it was edited from and a push from an
/// older one is refused as stale (<see cref="VersionLine"/>). A rename or delete leaves a <see cref="ConfigurationTombstone"/>,
/// so an edit started before it is refused, not stored under a name that is gone (<see cref="Tombstones"/>).
/// </para>
/// <para>
/// The row carries the current version's number and hash rather than a pointer to the version row, as a snapshot's does, so
/// a new configuration and its first version save in one statement.
/// </para>
/// </remarks>
public sealed class Configuration : AggregateRoot
{
    /// <summary>The longest name, in characters.</summary>
    public const int MaxNameLength = 128;

    private readonly List<ConfigurationVersion> _versions = [];

    private Configuration()
    {
    }

    public Guid Id { get; private set; }

    /// <summary>The user who created it; it is namespaced to them. Provenance, not a permissions grant.</summary>
    public Guid CreatorId { get; private set; }

    /// <summary>The harness whose setup this is, such as <c>claude-code</c>.</summary>
    public string Harness { get; private set; } = default!;

    /// <summary>The name, unique per creator and harness.</summary>
    public string Name { get; private set; } = default!;

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>The number its first version took: above 1 only when it reused a removed configuration's name.</summary>
    public int FirstVersionNumber { get; private set; } = 1;

    /// <summary>The newest version's number; 0 before the first push.</summary>
    public int CurrentVersionNumber { get; private set; }

    /// <summary>The newest version's document hash; <c>null</c> before the first push.</summary>
    public Sha256Hash? CurrentDocumentHash { get; private set; }

    /// <summary>The versions added since this instance was loaded or created.</summary>
    /// <remarks>Earlier versions are not loaded to push a new one: the number and hash on the row are all a push needs.</remarks>
    public IReadOnlyCollection<ConfigurationVersion> Versions => _versions;

    /// <summary>True when <paramref name="name"/> can name a configuration: 1 to <see cref="MaxNameLength"/> characters, no <c>/</c> or <c>\</c>, no control characters, no space at either end.</summary>
    /// <remarks>A configuration is addressed by name in URLs and on the command line, so a separator would make it unreachable.</remarks>
    public static bool IsValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= MaxNameLength && name.Trim() == name
        && name.IndexOfAny(['/', '\\']) < 0 && !name.Any(char.IsControl);

    /// <summary>Starts a configuration owned by <paramref name="creatorId"/>. Its first version is added by a push.</summary>
    /// <param name="creatorId">The user creating it.</param>
    /// <param name="harness">The harness its setup is for.</param>
    /// <param name="name">Its name.</param>
    /// <param name="now">When it is created.</param>
    /// <param name="replacing">The tombstone of a removed configuration whose name this one takes; versions number after it.</param>
    /// <exception cref="ArgumentException">The name or harness is invalid, or <paramref name="replacing"/> is another name's.</exception>
    public static Configuration Create(Guid creatorId, string harness, string name, DateTimeOffset now, ConfigurationTombstone? replacing = null)
    {
        if (!IsValidName(name))
            throw new ArgumentException(InvalidName, nameof(name));
        if (!ConfigurationDocument.IsValidHarness(harness))
            throw new ArgumentException("A configuration's harness must be a lowercase kebab-case name.", nameof(harness));
        if (replacing is not null && (replacing.CreatorId != creatorId || replacing.Harness != harness || replacing.Name != name))
            throw new ArgumentException("A configuration only replaces the tombstone of its own name.", nameof(replacing));

        return new Configuration
        {
            Id = Guid.NewGuid(),
            CreatorId = creatorId,
            Harness = harness,
            Name = name,
            CreatedAt = now,
            FirstVersionNumber = Tombstones.FirstNumberAfter(replacing?.LastVersion),
        };
    }

    /// <summary>What <see cref="IsValidName"/> refuses, in words.</summary>
    public const string InvalidName = "A configuration name must be 1 to 128 characters, with no '/' or '\\', no control characters and no space at either end.";

    /// <summary>Records <paramref name="document"/> as the next version, unless it is the current one, or was edited from an older one.</summary>
    /// <param name="pushedBy">The user pushing; must be the creator.</param>
    /// <param name="document">The validated document.</param>
    /// <param name="files">Its files' bytes by entry key.</param>
    /// <param name="baseVersion">The version the document was edited from: 0 for a new configuration.</param>
    /// <param name="source">The snapshot it was copied from, when it was; <c>null</c> for a document sent as it is.</param>
    /// <param name="now">When it is pushed.</param>
    /// <exception cref="ConfigurationCreatorViolationException"><paramref name="pushedBy"/> is not the creator.</exception>
    /// <exception cref="ConfigurationVersionStaleException"><paramref name="baseVersion"/> is not the current version and the document differs from it.</exception>
    /// <exception cref="InvalidOperationException">The document is for another harness.</exception>
    public ConfigurationPushOutcome Push(
        Guid pushedBy, ConfigurationDocument document, IReadOnlyDictionary<string, byte[]> files, int baseVersion, ConfigurationSource? source, DateTimeOffset now)
    {
        if (pushedBy != CreatorId)
            throw new ConfigurationCreatorViolationException(Id, pushedBy);
        if (document.Harness != Harness)
            throw new InvalidOperationException($"A {document.Harness} document cannot be pushed to a {Harness} configuration.");

        var current = CurrentVersionNumber > 0 ? CurrentVersionNumber : (int?)null;
        var decision = VersionLine.Decide(current, CurrentDocumentHash, document.Hash, baseVersion, FirstVersionNumber);
        if (decision.Outcome == VersionOutcome.Unchanged)
            return new ConfigurationPushOutcome(false, decision.Number);
        if (decision.Outcome == VersionOutcome.Stale)
            throw new ConfigurationVersionStaleException(Name, baseVersion, decision.Number);

        var version = ConfigurationVersion.Create(Id, decision.Number, document, files, pushedBy, source, now);
        _versions.Add(version);
        CurrentVersionNumber = version.VersionNumber;
        CurrentDocumentHash = document.Hash;
        return new ConfigurationPushOutcome(true, version.VersionNumber);
    }

    /// <summary>Renames this configuration, keeping its identity and every version.</summary>
    /// <param name="renamedBy">The user renaming it.</param>
    /// <param name="newName">The name it takes.</param>
    /// <param name="namesInScope">The names of every configuration of the same creator and harness.</param>
    /// <returns><c>false</c> when <paramref name="newName"/> is already its name, so nothing changed.</returns>
    /// <exception cref="ConfigurationCreatorViolationException"><paramref name="renamedBy"/> is not the creator.</exception>
    /// <exception cref="ArgumentException"><paramref name="newName"/> fails <see cref="IsValidName"/>.</exception>
    /// <exception cref="ConfigurationNameTakenException">Another configuration already has <paramref name="newName"/>.</exception>
    public bool Rename(Guid renamedBy, string newName, IEnumerable<string> namesInScope)
    {
        EnsureCreator(renamedBy);
        if (!IsValidName(newName))
            throw new ArgumentException(InvalidName, nameof(newName));
        if (newName == Name)
            return false;
        if (namesInScope.Contains(newName, StringComparer.Ordinal))
            throw new ConfigurationNameTakenException(newName);

        Name = newName;
        return true;
    }

    /// <summary>Checks that <paramref name="deletedBy"/> may delete this configuration with every version.</summary>
    /// <exception cref="ConfigurationCreatorViolationException"><paramref name="deletedBy"/> is not the creator.</exception>
    public void EnsureCanDelete(Guid deletedBy) => EnsureCreator(deletedBy);

    private void EnsureCreator(Guid userId)
    {
        if (CreatorId != userId)
            throw new ConfigurationCreatorViolationException(Id, userId);
    }
}

/// <summary>What a push did: stored a new version or found the document unchanged, and the version that is now current.</summary>
public sealed record ConfigurationPushOutcome(bool Created, int Version);

/// <summary>The machine snapshot a configuration version was copied from.</summary>
/// <param name="MachineId">The machine.</param>
/// <param name="MachineName">Its name when it was copied.</param>
/// <param name="OperatingSystem">The system it runs, so a diff or an apply can point out what is tied to it.</param>
/// <param name="Version">The snapshot version copied.</param>
public sealed record ConfigurationSource(Guid MachineId, string MachineName, string OperatingSystem, int Version);

/// <summary>A push named a version that is no longer the configuration's current one.</summary>
public sealed class ConfigurationVersionStaleException(string name, int baseVersion, int currentVersion)
    : Exception($"This edit of '{name}' was based on version {baseVersion}, but the registry is at version {currentVersion}. Nothing was stored.")
{
    /// <summary>The configuration's current version.</summary>
    public int CurrentVersion { get; } = currentVersion;
}

/// <summary>A rename named a configuration that exists.</summary>
public sealed class ConfigurationNameTakenException(string name) : Exception($"You already have a configuration called '{name}'.");

/// <summary>Someone other than the creator tried to change a configuration; it should never be loaded for them.</summary>
public sealed class ConfigurationCreatorViolationException(Guid configurationId, Guid userId)
    : Exception($"User {userId} did not create configuration {configurationId}.");
