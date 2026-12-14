using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Configurations;

/// <summary>One immutable push of a <see cref="MachineSnapshot"/>: its document, and the bytes of its file entries.</summary>
public sealed class MachineSnapshotVersion
{
    private readonly List<ConfigurationFile> _files = [];

    private MachineSnapshotVersion()
    {
    }

    public Guid Id { get; private set; }

    public Guid SnapshotId { get; private set; }

    /// <summary>1 for the first push, then one more for each push that changed something.</summary>
    public int VersionNumber { get; private set; }

    /// <summary>The harness, as on the document.</summary>
    public string Harness { get; private set; } = default!;

    /// <summary>The document's canonical JSON, file bytes excluded; stored as <c>jsonb</c>, which the registry does not query into.</summary>
    public string Document { get; private set; } = default!;

    /// <summary>The document's hash, taken over its canonical JSON before storage reorders it.</summary>
    public Sha256Hash DocumentHash { get; private set; } = default!;

    /// <summary>How many entries the document has.</summary>
    public int EntryCount { get; private set; }

    /// <summary>The document's size in bytes, files included.</summary>
    public long Size { get; private set; }

    public DateTimeOffset PushedAt { get; private set; }

    /// <summary>Where this version came from, captured when it was pushed (ADR 0012); <c>null</c> for a version stored before that.</summary>
    public Common.Provenance? Provenance { get; private set; }

    /// <summary>The bytes of every file entry that was not held back.</summary>
    public IReadOnlyCollection<ConfigurationFile> Files => _files;

    /// <summary>The stored document, as the value object.</summary>
    /// <remarks>Rebuilt from the stored hash, not by hashing <see cref="Document"/> again: <c>jsonb</c> keeps its own key order.</remarks>
    public ConfigurationDocument ToDocument() => ConfigurationDocument.FromTrusted(Harness, EntryCount, Document, DocumentHash.Value, Size);

    internal static MachineSnapshotVersion Create(
        Guid snapshotId, int versionNumber, ConfigurationDocument document, IReadOnlyDictionary<string, byte[]> files, DateTimeOffset now,
        Common.Provenance? provenance = null)
    {
        var version = new MachineSnapshotVersion
        {
            Id = Guid.NewGuid(),
            SnapshotId = snapshotId,
            VersionNumber = versionNumber,
            Harness = document.Harness,
            Document = document.Json,
            DocumentHash = document.Hash,
            EntryCount = document.EntryCount,
            Size = document.Size,
            PushedAt = now,
            Provenance = provenance,
        };
        version._files.AddRange(files.Select(f => new ConfigurationFile(version.Id, f.Key, (byte[])f.Value.Clone())));
        return version;
    }
}

/// <summary>The bytes of one file entry of a stored configuration document, keyed by its version and entry key.</summary>
/// <param name="VersionId">The version the file belongs to.</param>
/// <param name="Key">The entry key, such as <c>file/CLAUDE.md</c>.</param>
/// <param name="Content">The file's bytes; its hash, size and executable bit are on the entry.</param>
public sealed record ConfigurationFile(Guid VersionId, string Key, byte[] Content);
