using Protostar.Registry.Api.Common;

namespace Protostar.Registry.Api.Configurations;

/// <summary>What the registry remembers of a configuration name that was deleted or renamed away: its last version and new name.</summary>
/// <remarks>
/// <para>
/// A configuration has no copies on machines to push it back, but an edit can be started before a rename or delete and
/// finished after it. An edit based on a version from 1 to <see cref="LastVersion"/> of a removed name came from the removed
/// configuration and is refused (<see cref="Refuses"/>), naming where it went. Base 0 creates a new configuration of that
/// name, numbered after <see cref="LastVersion"/>, so an older edit can never pass for an edit of the new one.
/// </para>
/// <para>
/// It exists only while its name has no live configuration of the same creator and harness: creating or renaming into the
/// name drops it (<see cref="Tombstones.Renamed"/>).
/// </para>
/// </remarks>
public sealed class ConfigurationTombstone : ITombstone
{
    private ConfigurationTombstone()
    {
    }

    public Guid Id { get; private set; }

    /// <summary>The removed configuration's creator.</summary>
    public Guid CreatorId { get; private set; }

    /// <summary>The removed configuration's harness.</summary>
    public string Harness { get; private set; } = default!;

    /// <inheritdoc />
    public string Name { get; private set; } = default!;

    /// <inheritdoc />
    public int LastVersion { get; private set; }

    /// <inheritdoc />
    /// <remarks>Follows the configuration through later renames, and becomes <c>null</c> when it is deleted under its new name.</remarks>
    public string? RenamedTo { get; private set; }

    /// <summary>When the name was removed.</summary>
    public DateTimeOffset RemovedAt { get; private set; }

    /// <summary>The tombstone for <paramref name="configuration"/>, which is about to be deleted.</summary>
    public static ConfigurationTombstone Deleted(Configuration configuration, DateTimeOffset now) =>
        For(configuration, configuration.Name, renamedTo: null, now);

    /// <summary>The tombstone for <paramref name="oldName"/>, which <paramref name="configuration"/> has just been renamed from.</summary>
    /// <exception cref="ArgumentException"><paramref name="oldName"/> is its name, so nothing was renamed.</exception>
    public static ConfigurationTombstone Renamed(Configuration configuration, string oldName, DateTimeOffset now)
    {
        if (oldName == configuration.Name)
            throw new ArgumentException("A rename tombstone is for the name the configuration no longer has.", nameof(oldName));
        return For(configuration, oldName, configuration.Name, now);
    }

    private static ConfigurationTombstone For(Configuration configuration, string name, string? renamedTo, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        CreatorId = configuration.CreatorId,
        Harness = configuration.Harness,
        Name = name,
        LastVersion = configuration.CurrentVersionNumber,
        RenamedTo = renamedTo,
        RemovedAt = now,
    };

    /// <summary>True when a push of this name based on <paramref name="baseVersion"/> came from the removed configuration.</summary>
    public bool Refuses(int baseVersion) => Tombstones.Refuses(LastVersion, baseVersion);

    /// <inheritdoc />
    public void FollowRename(string newName) => RenamedTo = newName;

    /// <inheritdoc />
    public void TargetDeleted() => RenamedTo = null;
}
