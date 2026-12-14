using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Configurations;

/// <summary>One immutable push of a named <see cref="Configuration"/>: its document, the bytes of its file entries, and where it came from.</summary>
public sealed class ConfigurationVersion
{
    private readonly List<ConfigurationVersionFile> _files = [];

    private ConfigurationVersion()
    {
    }

    public Guid Id { get; private set; }

    public Guid ConfigurationId { get; private set; }

    /// <summary>The version's number: the first is 1, or after a removed name's last version; each push that changed something adds 1.</summary>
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

    /// <summary>The user who pushed this version.</summary>
    public Guid PushedById { get; private set; }

    public DateTimeOffset PushedAt { get; private set; }

    /// <summary>The machine whose snapshot this version is a copy of; <c>null</c> for a document sent as it is.</summary>
    /// <remarks>Not a reference: the machine and its snapshot may be deleted, and the copy stays as it was.</remarks>
    public Guid? SourceMachineId { get; private set; }

    /// <summary>That machine's name when it was copied.</summary>
    public string? SourceMachineName { get; private set; }

    /// <summary>The system that machine runs, so a diff or an apply can point out what is tied to it; <c>null</c> when not copied from one.</summary>
    public string? SourceOperatingSystem { get; private set; }

    /// <summary>The snapshot version copied.</summary>
    public int? SourceVersion { get; private set; }

    /// <summary>The bytes of every file entry that was not held back.</summary>
    public IReadOnlyCollection<ConfigurationVersionFile> Files => _files;

    /// <summary>The snapshot this version was copied from, or <c>null</c>.</summary>
    public ConfigurationSource? Source => SourceMachineId is { } machine
        ? new ConfigurationSource(machine, SourceMachineName!, SourceOperatingSystem!, SourceVersion!.Value)
        : null;

    /// <summary>The stored document, as the value object.</summary>
    /// <remarks>Rebuilt from the stored hash, not by hashing <see cref="Document"/> again: <c>jsonb</c> keeps its own key order.</remarks>
    public ConfigurationDocument ToDocument() => ConfigurationDocument.FromTrusted(Harness, EntryCount, Document, DocumentHash.Value, Size);

    internal static ConfigurationVersion Create(
        Guid configurationId, int versionNumber, ConfigurationDocument document, IReadOnlyDictionary<string, byte[]> files, Guid pushedBy,
        ConfigurationSource? source, DateTimeOffset now)
    {
        var version = new ConfigurationVersion
        {
            Id = Guid.NewGuid(),
            ConfigurationId = configurationId,
            VersionNumber = versionNumber,
            Harness = document.Harness,
            Document = document.Json,
            DocumentHash = document.Hash,
            EntryCount = document.EntryCount,
            Size = document.Size,
            PushedById = pushedBy,
            PushedAt = now,
            SourceMachineId = source?.MachineId,
            SourceMachineName = source?.MachineName,
            SourceOperatingSystem = source?.OperatingSystem,
            SourceVersion = source?.Version,
        };
        version._files.AddRange(files.Select(f => new ConfigurationVersionFile(version.Id, f.Key, (byte[])f.Value.Clone())));
        return version;
    }
}

/// <summary>The bytes of one file entry of a named configuration's version, keyed by its version and entry key.</summary>
/// <param name="VersionId">The version the file belongs to.</param>
/// <param name="Key">The entry key, such as <c>file/CLAUDE.md</c>.</param>
/// <param name="Content">The file's bytes; its hash, size and executable bit are on the entry.</param>
/// <remarks>A table of its own beside <see cref="ConfigurationFile"/>, which belongs to snapshot versions: each cascades from its own parent.</remarks>
public sealed record ConfigurationVersionFile(Guid VersionId, string Key, byte[] Content);
