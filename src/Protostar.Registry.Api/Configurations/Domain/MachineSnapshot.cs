using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Configurations;

/// <summary>One machine's harness setup as it is, kept as a line of versions (ADR 0004).</summary>
/// <remarks>
/// <para>
/// Identified by (owner, machine, harness). Only that machine writes it, so a push carries no base version and is never
/// stale: every change is the next version, and a push whose document hashes as the current one stores nothing. It has
/// no name to rename and no tombstone: deleting it drops its history, and a later push starts again at version 1.
/// </para>
/// <para>
/// The snapshot row carries the current version's number and hash rather than a pointer to the version row, so a new
/// snapshot and its first version save in one statement with no foreign-key cycle to order.
/// </para>
/// </remarks>
public sealed class MachineSnapshot : AggregateRoot
{
    private readonly List<MachineSnapshotVersion> _versions = [];

    private MachineSnapshot()
    {
    }

    public Guid Id { get; private set; }

    /// <summary>The user whose machine this is.</summary>
    public Guid OwnerId { get; private set; }

    /// <summary>The registered machine (<see cref="Sessions.Machine"/>) the snapshot is of.</summary>
    public Guid MachineId { get; private set; }

    /// <summary>The harness whose setup this is, such as <c>claude-code</c>.</summary>
    public string Harness { get; private set; } = default!;

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>The newest version's number; 0 before the first push.</summary>
    public int CurrentVersionNumber { get; private set; }

    /// <summary>The newest version's document hash; <c>null</c> before the first push.</summary>
    public Sha256Hash? CurrentDocumentHash { get; private set; }

    /// <summary>The versions added since this instance was loaded or created.</summary>
    /// <remarks>Earlier versions are not loaded to push a new one: the number and hash on the row are all a push needs.</remarks>
    public IReadOnlyCollection<MachineSnapshotVersion> Versions => _versions;

    /// <summary>Starts the snapshot of <paramref name="machineId"/>'s <paramref name="harness"/> setup. Its first version is added by a push.</summary>
    /// <exception cref="ArgumentException"><paramref name="machineId"/> is empty or <paramref name="harness"/> fails <see cref="ConfigurationDocument.IsValidHarness"/>.</exception>
    public static MachineSnapshot Create(Guid ownerId, Guid machineId, string harness, DateTimeOffset now)
    {
        if (machineId == Guid.Empty)
            throw new ArgumentException("A snapshot is of a registered machine.", nameof(machineId));
        if (!ConfigurationDocument.IsValidHarness(harness))
            throw new ArgumentException("A snapshot's harness must be a lowercase kebab-case name.", nameof(harness));

        return new MachineSnapshot { Id = Guid.NewGuid(), OwnerId = ownerId, MachineId = machineId, Harness = harness, CreatedAt = now };
    }

    /// <summary>Records <paramref name="document"/> as this machine's setup: unchanged when it hashes as the current version, otherwise the next version.</summary>
    /// <param name="pushedBy">The user pushing; must be the owner.</param>
    /// <param name="document">The validated document.</param>
    /// <param name="files">Its files' bytes by entry key, as <see cref="ConfigurationDocument.Parse"/> returned them.</param>
    /// <param name="now">When it is pushed.</param>
    /// <param name="provenance">Where the push came from (ADR 0012), kept on a new version.</param>
    /// <exception cref="InvalidOperationException"><paramref name="pushedBy"/> is not the owner, or the document is for another harness.</exception>
    public MachineSnapshotPushOutcome Push(
        Guid pushedBy, ConfigurationDocument document, IReadOnlyDictionary<string, byte[]> files, DateTimeOffset now, Provenance? provenance = null)
    {
        // A snapshot is always loaded by its owner, so either of these is a programming error, not input.
        if (pushedBy != OwnerId)
            throw new InvalidOperationException($"User {pushedBy} does not own snapshot {Id}.");
        if (document.Harness != Harness)
            throw new InvalidOperationException($"A {document.Harness} document cannot be pushed to a {Harness} snapshot.");

        if (CurrentDocumentHash == document.Hash)
            return new MachineSnapshotPushOutcome(false, CurrentVersionNumber);

        var version = MachineSnapshotVersion.Create(Id, CurrentVersionNumber + 1, document, files, now, provenance);
        _versions.Add(version);
        CurrentVersionNumber = version.VersionNumber;
        CurrentDocumentHash = document.Hash;
        return new MachineSnapshotPushOutcome(true, version.VersionNumber);
    }
}

/// <summary>What a push did: stored a new version or found the document unchanged, and the version that is now current.</summary>
public sealed record MachineSnapshotPushOutcome(bool Created, int Version);
